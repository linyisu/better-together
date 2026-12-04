using System;
using System.Collections.Generic;
using System.Diagnostics;
using BepInEx.Logging;
using BetterTogether.Bridge.Steam;
using BetterTogether.Bridge.Sync;
using BetterTogether.Native;
using UnityEngine;

namespace BetterTogether.Bridge
{
    /// <summary>
    /// Thin DontDestroyOnLoad runtime bridging Unity's main thread with the Rust `better_together_core`
    /// engine via at most 2 batched FFI calls per frame (`PushEvents` + `Tick`).
    /// </summary>
    public sealed class BridgeRuntime : MonoBehaviour
    {
        public static BridgeRuntime? Instance { get; private set; }

        public BridgeConfig Config { get; private set; } = null!;
        public ManualLogSource Log { get; private set; } = null!;
        public SessionModel Session { get; } = new SessionModel();
        public NativeEngine? Engine { get; private set; }
        public SteamSocketsAdapter SteamAdapter { get; private set; } = null!;

        public PlayerSyncBridge PlayerSync { get; private set; } = null!;
        public VfxSyncBridge VfxSync { get; private set; } = null!;
        public EnemySyncBridge EnemySync { get; private set; } = null!;
        public WorldSaveSyncBridge WorldSaveSync { get; private set; } = null!;
        public AudioAndMapBridge AudioAndMap { get; private set; } = null!;

        public event Action? OnSessionChanged;

        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<BridgeEvent> _outboundEvents = new List<BridgeEvent>(64);
        private readonly List<BridgeCommand> _inboundCommands = new List<BridgeCommand>(64);
        private TransportBackend _engineBackend = TransportBackend.IrohP2p;

        public void Initialize(BridgeConfig config, ManualLogSource log)
        {
            Instance = this;
            Config = config;
            Log = log;

            SteamAdapter = new SteamSocketsAdapter(this);
            PlayerSync = new PlayerSyncBridge(this);
            VfxSync = new VfxSyncBridge(this);
            EnemySync = new EnemySyncBridge(this);
            WorldSaveSync = new WorldSaveSyncBridge(this);
            AudioAndMap = new AudioAndMapBridge(this);

            EnsureEngineCreated(config.PreferredBackend.Value);
        }

        public void EnqueueEvent(in BridgeEvent ev)
        {
            if (Engine == null || Engine.IsDisposed) return;
            _outboundEvents.Add(ev);
        }

        public void SetNotice(string notice)
        {
            Session.StatusNotice = notice;
            OnSessionChanged?.Invoke();
        }

        internal void NotifySessionChanged()
        {
            OnSessionChanged?.Invoke();
        }

        public bool HostIrohRoom(string roomName, string roomPin, string hostName)
        {
            try
            {
                Disconnect("starting iroh host");
                EnsureEngineCreated(TransportBackend.IrohP2p);
                Session.ActiveBackend = TransportBackend.IrohP2p;
                string ticket = Engine!.HostRoom(roomName, roomPin, hostName);
                Session.ActiveTicket = ticket;
                Session.ActiveRoomPin = roomPin;
                Session.ConnectionState = ConnectionState.Hosting;
                Session.LocalPlayerId = 1;
                Session.HostPlayerId = 1;
                Session.StatusNotice = string.Empty;
                PlayerSync.ForceSendCurrentScene();
                OnSessionChanged?.Invoke();
                Log.LogInfo($"Hosting iroh room '{roomName}' (ticket len={ticket.Length})");
                return true;
            }
            catch (Exception ex)
            {
                Log.LogError($"HostIrohRoom failed: {ex.Message}");
                SetNotice($"开房失败: {ex.Message}");
                return false;
            }
        }

        public bool JoinIrohRoom(string ticket, string? roomPinOverride, string playerName)
        {
            try
            {
                Disconnect("joining iroh room");
                EnsureEngineCreated(TransportBackend.IrohP2p);
                Session.ActiveBackend = TransportBackend.IrohP2p;
                Session.ConnectionState = ConnectionState.Connecting;
                Session.StatusNotice = "正在连接房主...";
                Engine!.JoinRoom(ticket.Trim(), roomPinOverride, playerName);
                OnSessionChanged?.Invoke();
                return true;
            }
            catch (Exception ex)
            {
                Log.LogError($"JoinIrohRoom failed: {ex.Message}");
                Session.ConnectionState = ConnectionState.Idle;
                SetNotice($"加入失败: {ex.Message}");
                return false;
            }
        }

        public bool HostSteamRoom(string roomName, string roomPin)
        {
            Disconnect("starting steam host");
            Session.ActiveBackend = TransportBackend.SteamSockets;
            Session.ConnectionState = ConnectionState.Connecting;
            bool ok = SteamAdapter.HostSteamLobby(roomName, roomPin);
            if (!ok)
                Session.ConnectionState = ConnectionState.Idle;
            OnSessionChanged?.Invoke();
            return ok;
        }

        internal void CompleteSteamHostStart(string roomName, string roomPin, string hostName)
        {
            try
            {
                EnsureEngineCreated(TransportBackend.SteamSockets);
                Session.ActiveBackend = TransportBackend.SteamSockets;
                string ticket = Engine!.HostRoom(roomName, roomPin, hostName);
                Session.ActiveTicket = ticket;
                Session.ActiveRoomPin = roomPin;
                Session.ConnectionState = ConnectionState.Hosting;
                Session.LocalPlayerId = 1;
                Session.HostPlayerId = 1;
                Session.StatusNotice = "Steam 房间已创建，可邀请好友";
                PlayerSync.ForceSendCurrentScene();
                OnSessionChanged?.Invoke();
            }
            catch (Exception ex)
            {
                Log.LogError($"CompleteSteamHostStart failed: {ex.Message}");
                SetNotice($"Steam 建房失败: {ex.Message}");
            }
        }

        public bool JoinSteamLobby(ulong lobbyId)
        {
            return SteamAdapter.JoinSteamLobby(new Steamworks.CSteamID(lobbyId));
        }

        internal void PrepareForSteamLobbyJoin()
        {
            DisconnectEngineOnly("preparing steam lobby join");
            SteamAdapter.LeaveLobbyIfAny();
            Config.PreferredBackend.Value = TransportBackend.SteamSockets;
            Session.ActiveBackend = TransportBackend.SteamSockets;
            Session.ConnectionState = ConnectionState.Connecting;
            Session.StatusNotice = "正在加入 Steam 好友房间...";
            OnSessionChanged?.Invoke();
        }

        internal void CompleteSteamJoinStart(ulong hostSteamId, string roomPin, string playerName)
        {
            try
            {
                // Critical: stop any previous Rust engine session WITHOUT calling SteamAdapter.LeaveLobbyIfAny(),
                // because we have just entered `_currentLobby` via SteamMatchmaking!
                DisconnectEngineOnly("joining steam lobby");
                EnsureEngineCreated(TransportBackend.SteamSockets);
                Session.ActiveBackend = TransportBackend.SteamSockets;
                Session.ActiveRoomPin = roomPin;
                Session.ConnectionState = ConnectionState.Connecting;
                Engine!.JoinRoom($"STEAM:{hostSteamId}", roomPin, playerName);
                Engine!.SteamOnPeerConnected(hostSteamId);
                Session.StatusNotice = "正在通过 Steam SDR 握手连接房主...";
                OnSessionChanged?.Invoke();
                Log.LogInfo($"Started Steam SDR client handshake toward host SteamID {hostSteamId}");
            }
            catch (Exception ex)
            {
                Log.LogError($"CompleteSteamJoinStart failed: {ex.Message}");
                Session.ConnectionState = ConnectionState.Idle;
                SetNotice($"Steam 加入失败: {ex.Message}");
            }
        }

        private void DisconnectEngineOnly(string reason)
        {
            if (Engine != null && !Engine.IsDisposed)
            {
                Engine.Disconnect(reason);
                // Immediately drain any Disconnected command emitted by tearing down the old session
                // so it cannot clobber a newly started HostRoom / JoinRoom session on the next Update().
                try
                {
                    Engine.Tick((ulong)_clock.ElapsedMilliseconds, _inboundCommands);
                }
                catch { }
                _inboundCommands.Clear();
            }
            _outboundEvents.Clear();
            ResetAllSyncState();
            Session.ClearSession();
        }

        public void Disconnect(string reason = "user disconnect")
        {
            DisconnectEngineOnly(reason);
            SteamAdapter.LeaveLobbyIfAny();
            OnSessionChanged?.Invoke();
        }

        private void EnsureEngineCreated(TransportBackend backend)
        {
            if (Engine != null && !Engine.IsDisposed && _engineBackend == backend)
                return;

            Engine?.Dispose();
            _engineBackend = backend;

            var opts = new EngineOptions
            {
                Backend = backend,
                UseRelay = Config.UseRelay.Value,
                EnableLanDiscovery = backend == TransportBackend.IrohP2p && Config.EnableLanDiscovery.Value,
                AutoReconnect = backend == TransportBackend.IrohP2p && Config.AutoReconnect.Value,
                InterpolationDelayMs = (uint)Mathf.Clamp(Config.InterpolationDelayMs.Value, 15, 250),
                MaxPlayers = 4,
            };

            try
            {
                Engine = new NativeEngine(opts);
            }
            catch (Exception ex)
            {
                Log.LogError($"Failed to create Rust NativeEngine ({backend}): {ex}");
                Engine = null;
            }
        }

        private void ResetAllSyncState()
        {
            PlayerSync.Reset();
            VfxSync.Reset();
            EnemySync.Reset();
            WorldSaveSync.ResetSessionOnly();
            AudioAndMap.Reset();
        }

        private void Update()
        {
            if (Engine == null || Engine.IsDisposed)
            {
                SteamAdapter.Tick(null);
                return;
            }

            // 1. Collect local game events from thin C# bridge controllers
            PlayerSync.TickCollect();
            VfxSync.TickCollect();
            EnemySync.TickCollect();
            WorldSaveSync.Tick();
            AudioAndMap.TickCollect();

            // 2. FFI Call #1: Push all local events in a single batched buffer
            if (_outboundEvents.Count > 0)
            {
                try
                {
                    Engine.PushEvents(_outboundEvents);
                }
                catch (Exception ex)
                {
                    Log.LogWarning($"PushEvents error: {ex.Message}");
                }
                _outboundEvents.Clear();
            }

            // 3. Pump Steam Networking Sockets adapter if active
            SteamAdapter.Tick(Engine);

            // 4. FFI Call #2: Advance Rust engine & interpolators and poll all commands
            ulong nowMs = (ulong)_clock.ElapsedMilliseconds;
            try
            {
                Engine.Tick(nowMs, _inboundCommands);
            }
            catch (Exception ex)
            {
                Log.LogWarning($"Engine.Tick error: {ex.Message}");
                _inboundCommands.Clear();
            }

            // 5. Update cached lightweight status snapshot (preserve pending Steam lobby creation state)
            EngineStatus st = Engine.GetStatus();
            if (!(Session.ActiveBackend == TransportBackend.SteamSockets
                  && Session.ConnectionState == ConnectionState.Connecting
                  && st.State == ConnectionState.Idle))
            {
                Session.ConnectionState = st.State;
            }
            Session.PathKind = st.PathKind;
            if (st.LocalPlayerId != 0) Session.LocalPlayerId = st.LocalPlayerId;
            if (st.HostPlayerId != 0) Session.HostPlayerId = st.HostPlayerId;
            if (st.RttMs > 0) Session.RttMs = st.RttMs;

            // 6. Dispatch inbound Rust commands onto Unity objects
            bool sessionDirty = false;
            for (int i = 0; i < _inboundCommands.Count; i++)
            {
                if (DispatchCommand(_inboundCommands[i]))
                    sessionDirty = true;
            }
            _inboundCommands.Clear();

            // 7. Apply lightweight per-frame visual maintenance
            PlayerSync.TickApply();
            AudioAndMap.TickApply();

            if (sessionDirty)
                OnSessionChanged?.Invoke();
        }

        private bool DispatchCommand(in BridgeCommand cmd)
        {
            switch (cmd.Kind)
            {
                case BridgeCommandKind.RoomHosted:
                    Session.LocalPlayerId = cmd.PlayerId;
                    Session.HostPlayerId = cmd.PlayerId;
                    Session.ActiveTicket = cmd.TextA ?? string.Empty;
                    Session.ActiveRoomPin = cmd.TextB ?? string.Empty;
                    Session.ConnectionState = ConnectionState.Hosting;
                    return true;

                case BridgeCommandKind.Connected:
                    Session.LocalPlayerId = cmd.PlayerId;
                    Session.HostPlayerId = cmd.SecondaryPlayerId;
                    Session.ConnectionState = ConnectionState.Connected;
                    Session.StatusNotice = string.Empty;
                    Session.RemotePeers.Clear();
                    if (cmd.Peers != null)
                    {
                        for (int i = 0; i < cmd.Peers.Count; i++)
                        {
                            PeerSummary p = cmd.Peers[i];
                            if (p.PlayerId == Session.LocalPlayerId) continue;
                            Session.RemotePeers[p.PlayerId] = new RemotePeerState
                            {
                                PlayerId = p.PlayerId,
                                Name = p.Name,
                                SceneName = p.SceneName,
                                SceneId = p.SceneId,
                            };
                        }
                    }
                    Session.SceneOwners.Clear();
                    if (cmd.SceneOwners != null)
                    {
                        for (int i = 0; i < cmd.SceneOwners.Count; i++)
                            Session.SceneOwners[cmd.SceneOwners[i].SceneId] = cmd.SceneOwners[i].OwnerId;
                    }
                    PlayerSync.ForceSendCurrentScene();
                    PlayerSync.RefreshAvatarVisibilities();
                    return true;

                case BridgeCommandKind.Disconnected:
                    // Ignore stale teardown notifications if a new session is already active or connecting
                    if (Engine != null && !Engine.IsDisposed && Engine.GetStatus().State != ConnectionState.Idle)
                        return false;
                    Session.StatusNotice = string.IsNullOrEmpty(cmd.TextA) ? "已断开连接" : cmd.TextA;
                    if (!Session.StatusNotice.Contains("reconnecting"))
                    {
                        ResetAllSyncState();
                        Session.ClearSession();
                    }
                    return true;

                case BridgeCommandKind.ErrorNotice:
                    Session.StatusNotice = cmd.TextA ?? string.Empty;
                    return true;

                case BridgeCommandKind.PeerJoined:
                    if (cmd.Peer.PlayerId != Session.LocalPlayerId)
                    {
                        Session.RemotePeers[cmd.Peer.PlayerId] = new RemotePeerState
                        {
                            PlayerId = cmd.Peer.PlayerId,
                            Name = cmd.Peer.Name,
                            SceneName = cmd.Peer.SceneName,
                            SceneId = cmd.Peer.SceneId,
                        };
                        PlayerSync.RefreshAvatarVisibilities();
                    }
                    return true;

                case BridgeCommandKind.PeerLeft:
                    Session.HostPlayerId = cmd.SecondaryPlayerId;
                    if (Session.RemotePeers.TryGetValue(cmd.PlayerId, out RemotePeerState? peer))
                    {
                        if (peer.Avatar != null) Destroy(peer.Avatar.gameObject);
                        Session.RemotePeers.Remove(cmd.PlayerId);
                    }
                    AudioAndMap.RemovePeer(cmd.PlayerId);
                    return true;

                case BridgeCommandKind.PeerSceneChanged:
                    if (Session.RemotePeers.TryGetValue(cmd.PlayerId, out RemotePeerState? pState))
                    {
                        pState.SceneName = cmd.TextA ?? string.Empty;
                        pState.SceneId = cmd.SceneId;
                        PlayerSync.RefreshAvatarVisibilities();
                    }
                    return true;

                case BridgeCommandKind.SceneOwnerUpdated:
                    Session.SceneOwners[cmd.SceneId] = cmd.PlayerId;
                    EnemySync.OnSceneOwnerUpdated(cmd.SceneId, cmd.DeadEntities, cmd.BattleWaves);
                    return true;

                case BridgeCommandKind.LanRoomsUpdated:
                    Session.DiscoveredLanRooms.Clear();
                    if (cmd.LanRooms != null)
                        Session.DiscoveredLanRooms.AddRange(cmd.LanRooms);
                    return true;

                case BridgeCommandKind.RttUpdated:
                    Session.RttMs = cmd.UIntA;
                    return true;

                case BridgeCommandKind.RemotePlayerPose:
                    PlayerSync.HandleRemotePose(cmd.PlayerId, cmd.SceneId, cmd.Pose);
                    return false;

                case BridgeCommandKind.RemotePlayerAnim:
                    PlayerSync.HandleRemoteAnim(cmd.PlayerId, cmd.SceneId, cmd.TextA, cmd.Crest, cmd.IntA, cmd.FloatA);
                    return false;

                case BridgeCommandKind.RemotePlayerSubAnim:
                    PlayerSync.HandleRemoteSubAnim(cmd.PlayerId, cmd.SceneId, cmd.TextA, cmd.TextB, cmd.BoolA, cmd.FloatA);
                    return false;

                case BridgeCommandKind.RemotePlayerParticle:
                    PlayerSync.HandleRemoteParticle(cmd.PlayerId, cmd.SceneId, cmd.TextA, cmd.BoolA);
                    return false;

                case BridgeCommandKind.RemoteVfxSpawn:
                    VfxSync.HandleRemoteSpawn(cmd.PlayerId, cmd.SceneId, cmd.InstanceId, cmd.TextA, cmd.FloatA, cmd.FloatB, cmd.FloatC, cmd.FloatD, cmd.FloatE);
                    return false;

                case BridgeCommandKind.RemoteVfxMove:
                    VfxSync.HandleRemoteMove(cmd.PlayerId, cmd.SceneId, cmd.InstanceId, cmd.FloatA, cmd.FloatB, cmd.FloatC, cmd.FloatD);
                    return false;

                case BridgeCommandKind.RemoteVfxDespawn:
                    VfxSync.HandleRemoteDespawn(cmd.PlayerId, cmd.InstanceId);
                    return false;

                case BridgeCommandKind.RemoteEnemyPose:
                    EnemySync.HandleRemotePose(cmd.SceneId, cmd.EntityId, cmd.Pose);
                    return false;

                case BridgeCommandKind.RemoteEnemyFsmState:
                    EnemySync.HandleRemoteFsmState(cmd.SceneId, cmd.EntityId, cmd.TextA, cmd.TextB);
                    return false;

                case BridgeCommandKind.RemoteEnemyTarget:
                    EnemySync.HandleRemoteTarget(cmd.SceneId, cmd.EntityId, cmd.PlayerId);
                    return false;

                case BridgeCommandKind.ApplyEnemyDamage:
                    EnemySync.HandleRemoteDamage(cmd.Damage);
                    return false;

                case BridgeCommandKind.RemoteEnemyHp:
                    EnemySync.HandleRemoteHp(cmd.SceneId, cmd.EntityId, cmd.IntA);
                    return false;

                case BridgeCommandKind.RemoteEnemyDie:
                    EnemySync.HandleRemoteDie(cmd.SceneId, cmd.EntityId);
                    return false;

                case BridgeCommandKind.RemoteBattleWave:
                    EnemySync.HandleRemoteBattleWave(cmd.SceneId, cmd.TextA, cmd.IntA, cmd.BoolA);
                    return false;

                case BridgeCommandKind.ApplyWorldFlag:
                    WorldSaveSync.HandleRemoteWorldFlag(cmd.WorldFlag);
                    return false;

                case BridgeCommandKind.ServeHostSaveRequest:
                    WorldSaveSync.HandleServeHostSaveRequest(cmd.PlayerId, cmd.SaveMode);
                    return false;

                case BridgeCommandKind.ApplyHostSave:
                    WorldSaveSync.HandleApplyHostSave(cmd.SaveMode, cmd.TextA, cmd.FloatA, cmd.FloatB, cmd.Bytes);
                    return true;

                case BridgeCommandKind.ServeTeleportRequest:
                    WorldSaveSync.HandleServeTeleportRequest(cmd.PlayerId);
                    return false;

                case BridgeCommandKind.ExecuteTeleport:
                    WorldSaveSync.HandleExecuteTeleport(cmd.TextA, cmd.FloatA, cmd.FloatB);
                    return true;

                case BridgeCommandKind.RemotePlayerSparHit:
                    PlayerSync.HandleRemoteSparHit(cmd.PlayerId, cmd.SecondaryPlayerId, cmd.SceneId, cmd.FloatA, cmd.FloatB, cmd.FloatC, (byte)cmd.IntA);
                    return false;

                case BridgeCommandKind.RemotePlayerAudio:
                    AudioAndMap.HandleRemoteAudio(cmd.PlayerId, cmd.SceneId, cmd.TextA, cmd.FloatA, cmd.FloatB, cmd.FloatC, cmd.FloatD);
                    return false;

                case BridgeCommandKind.RemotePlayerMapPos:
                    AudioAndMap.HandleRemoteMapPos(cmd.PlayerId, cmd.FloatA, cmd.FloatB);
                    return false;

                default:
                    return false;
            }
        }

        private void OnApplicationQuit() => ShutdownEngine();

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
            ShutdownEngine();
        }

        private void ShutdownEngine()
        {
            SteamAdapter?.Dispose();
            Engine?.Dispose();
            Engine = null;
        }
    }
}
