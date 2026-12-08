using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Tasks;
using BepInEx.Logging;
using BetterTogether.Bridge.Interop;
using BetterTogether.Bridge.Steam;
using BetterTogether.Bridge.Sync;
using BetterTogether.Native;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BetterTogether.Bridge
{
    /// <summary>
    /// Thin DontDestroyOnLoad runtime bridging Unity's main thread with the Rust `better_together_core`
    /// engine via at most 2 batched FFI calls per frame (`PushEvents` + `Tick`).
    /// </summary>
    public sealed class BridgeRuntime : MonoBehaviour
    {
        private bool _savedOriginalRunInBackground;
        private bool _originalRunInBackground;
        private bool _forcingRunInBackground;
        private bool _savedOriginalFramePacing;
        private int _originalVSyncCount;
        private int _originalTargetFrameRate;
        private bool _forcingUnfocusedFramePacing;
        private readonly bool _envForceRunInBackground =
            string.Equals(Environment.GetEnvironmentVariable("BT_RUN_IN_BACKGROUND"), "1", StringComparison.Ordinal);

        public static BridgeRuntime? Instance { get; private set; }

        public BridgeConfig Config { get; private set; } = null!;
        public ManualLogSource Log { get; private set; } = null!;
        public SessionModel Session { get; } = new SessionModel();
        public NativeEngine? Engine { get; private set; }
        public SteamSocketsAdapter SteamAdapter { get; private set; } = null!;

        // Effective gameplay room rules: Host uses local Config; Guest uses Host's authoritative synced rules in-memory.
        public float EffectiveBossHpMultiplier =>
            !Session.IsHost && Session.HostRoomRules.HasValue
                ? Session.HostRoomRules.Value.BossHpMultiplier
                : Config.BossHpMultiplier.Value;

        public float EffectiveEnemyHpMultiplier =>
            !Session.IsHost && Session.HostRoomRules.HasValue
                ? Session.HostRoomRules.Value.EnemyHpMultiplier
                : Config.EnemyHpMultiplier.Value;

        public int EffectiveBossHpThreshold =>
            !Session.IsHost && Session.HostRoomRules.HasValue
                ? Session.HostRoomRules.Value.BossHpThreshold
                : Config.BossHpThreshold.Value;

        public bool EffectiveSyncWorldProgress =>
            !Session.IsHost && Session.HostRoomRules.HasValue
                ? Session.HostRoomRules.Value.SyncWorldProgress
                : Config.SyncWorldProgress.Value;

        public bool EffectiveEnableSparringHitbox =>
            !Session.IsHost && Session.HostRoomRules.HasValue
                ? Session.HostRoomRules.Value.EnableSparringHitbox
                : Config.EnableSparringHitbox.Value;

        public RoomRules BuildLocalRoomRules() => new RoomRules
        {
            BossHpMultiplier = Config.BossHpMultiplier.Value,
            EnemyHpMultiplier = Config.EnemyHpMultiplier.Value,
            BossHpThreshold = Config.BossHpThreshold.Value,
            SyncWorldProgress = Config.SyncWorldProgress.Value,
            EnableSparringHitbox = Config.EnableSparringHitbox.Value,
        };

        public void SyncHostRoomRules(uint targetPlayerId = 0)
        {
            if (!Session.IsHost) return;
            EnqueueEvent(new BridgeEvent
            {
                Kind = BridgeEventKind.SyncRoomRules,
                PlayerId = targetPlayerId,
                Rules = BuildLocalRoomRules(),
            });
        }

        public void ApplyAndBroadcastCloakHue(float hueShift)
        {
            Config.CloakHueShift.Value = Mathf.Clamp(hueShift, -1f, 1f);
            PlayerSync?.ApplyLocalCloakHue();
            PlayerSync?.BroadcastLocalAppearance();
        }

        public PlayerSyncBridge PlayerSync { get; private set; } = null!;
        public VfxSyncBridge VfxSync { get; private set; } = null!;
        public EnemySyncBridge EnemySync { get; private set; } = null!;
        public WorldSaveSyncBridge WorldSaveSync { get; private set; } = null!;
        public WorldContraptionBridge Contraptions { get; private set; } = null!;
        public AudioAndMapBridge AudioAndMap { get; private set; } = null!;
        public OffscreenIndicatorOverlay OffscreenIndicators { get; private set; } = null!;

        public event Action? OnSessionChanged;
        public event Action<string>? OnIrohRoomHosted;
        public event Action<bool>? OnGameplayEntryStarting;

        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<BridgeEvent> _outboundEvents = new List<BridgeEvent>(64);
        private readonly List<BridgeCommand> _inboundCommands = new List<BridgeCommand>(64);
        private TransportBackend _engineBackend = TransportBackend.IrohP2p;

        // Lightweight 3-second performance breakdown profiler (proves exact ms spent in Rust FFI vs C# hooks)
        private float _perfWindowStart;
        private int _perfFrames;
        private double _perfCollectMs;
        private double _perfPushMs;
        private double _perfTickMs;
        private double _perfDispatchMs;
        private double _perfMaxFrameMs;
        private int _perfEventsSent;
        private int _perfCmdsRecv;
        private int _perfVfxSpawns;
        private int _perfEnemyPoses;
        private int _perfEnemyFsms;
        private int _perfPlayerPoses;
        // Link-health counters are cumulative in Rust; snapshot them at window start to report deltas.
        private ulong _perfExtrapPrev;
        private ulong _perfResyncPrev;
        private ulong _perfStalePrev;
        private ulong _perfCoalescedPrev;
        private ulong _perfDatagramsPrev;
        private int _perfCoalescedWindow;
        private int _perfDatagramsWindow;
        private int _perfExtrapWindowMs;
        private int _perfResyncWindow;
        private int _perfStaleWindow;
        // Rust `tracing` lines arrive on tokio threads; marshal them onto Unity's main thread.
        private readonly ConcurrentQueue<(RustLogLevel level, string message)> _rustLogQueue = new();

        private Task<string>? _pendingHostTask;
        private int _hostRequestSeq;
        private int _pendingHostReqId;
        private string _pendingHostRoomName = string.Empty;
        private string _pendingHostPin = string.Empty;
        private NativeEngine? _pendingHostEngine;

        public void Initialize(BridgeConfig config, ManualLogSource log)
        {
            Instance = this;
            Config = config;
            Log = log;

            // Rust core -> BepInEx log (transport fallbacks, UDP confirmation, dispatch errors).
            // The callback fires on Rust threads, so only enqueue here and drain in Update().
            NativeEngine.RustLog += (level, message) => _rustLogQueue.Enqueue((level, message));
            try
            {
                NativeEngine.SetLogSink(config.RustLogVerbosity.Value);
            }
            catch (Exception ex)
            {
                Log.LogWarning($"Rust log bridge unavailable: {ex.Message}");
            }

            SteamAdapter = new SteamSocketsAdapter(this);
            PlayerSync = new PlayerSyncBridge(this);
            VfxSync = new VfxSyncBridge(this);
            EnemySync = new EnemySyncBridge(this);
            WorldSaveSync = new WorldSaveSyncBridge(this);
            Contraptions = new WorldContraptionBridge(this);
            AudioAndMap = new AudioAndMapBridge(this);
            OffscreenIndicators = new OffscreenIndicatorOverlay(this);

            EnsureEngineCreated(config.PreferredBackend.Value);
            GameInterop.LogMissingBindings(log);
            SceneManager.sceneLoaded += OnUnitySceneLoaded;
        }

        private void OnUnitySceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (mode == LoadSceneMode.Additive && SceneMembership.IsAdditiveSubSceneOfActiveRoom(scene, out _))
            {
                Log?.LogInfo($"Indexed additive boss/room sub-scene '{scene.name}' into active room '{Session.CurrentSceneName}'");
                Contraptions?.OnAdditiveSubSceneLoaded();
                EnemySync?.OnAdditiveSubSceneLoaded(scene);
            }
        }

        public void EnqueueEvent(in BridgeEvent ev)
        {
            if (Engine == null || Engine.IsDisposed) return;
            _outboundEvents.Add(ev);
        }

        public void SetNotice(string notice)
        {
            Session.StatusNotice = notice ?? string.Empty;
            Session.StatusNoticeUpdatedAt = string.IsNullOrEmpty(Session.StatusNotice) ? 0f : Time.unscaledTime;
            OnSessionChanged?.Invoke();
        }

        internal void NotifyGameplayEntryStarting(bool unpauseIfNeeded)
        {
            OnGameplayEntryStarting?.Invoke(unpauseIfNeeded);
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
                if (Engine == null || Engine.IsDisposed)
                {
                    SetNotice("开房失败: 原生联机引擎初始化失败");
                    return false;
                }

                Session.ActiveBackend = TransportBackend.IrohP2p;
                Session.ConnectionState = ConnectionState.Connecting;
                Session.StatusNotice = "正在创建房间并连接中继...";

                int reqId = ++_hostRequestSeq;
                NativeEngine engineRef = Engine;
                _pendingHostReqId = reqId;
                _pendingHostRoomName = roomName;
                _pendingHostPin = roomPin;
                _pendingHostEngine = engineRef;
                _pendingHostTask = Task.Run(() => engineRef.HostRoom(roomName, roomPin, hostName));

                OnSessionChanged?.Invoke();
                return true;
            }
            catch (Exception ex)
            {
                Log.LogError($"HostIrohRoom failed: {ex.Message}");
                Session.ConnectionState = ConnectionState.Idle;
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

        public bool HostDirectLanRoom(string roomName, string roomPin, string hostName)
        {
            try
            {
                Disconnect("starting direct lan host");
                EnsureEngineCreated(TransportBackend.DirectLan);
                if (Engine == null || Engine.IsDisposed)
                {
                    SetNotice("开房失败: 原生联机引擎初始化失败");
                    return false;
                }

                Session.ActiveBackend = TransportBackend.DirectLan;
                string addr = Engine.HostRoom(roomName, roomPin, hostName);
                Session.ActiveTicket = addr;
                Session.ActiveRoomPin = roomPin;
                Session.ConnectionState = ConnectionState.Hosting;
                Session.LocalPlayerId = 1;
                Session.HostPlayerId = 1;
                Session.StatusNotice = string.Empty;
                PlayerSync.ForceSendCurrentScene();
                Log.LogInfo($"Hosting Direct LAN room '{roomName}' at {addr}");
                OnIrohRoomHosted?.Invoke(addr);
                OnSessionChanged?.Invoke();
                return true;
            }
            catch (Exception ex)
            {
                Log.LogError($"HostDirectLanRoom failed: {ex.Message}");
                Session.ConnectionState = ConnectionState.Idle;
                SetNotice($"局域网开房失败: {ex.Message}");
                return false;
            }
        }

        public bool JoinDirectLanRoom(string ipOrAddr, string? roomPinOverride, string playerName)
        {
            try
            {
                string trimmed = (ipOrAddr ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    SetNotice("请先输入主机局域网 IP（如 192.168.1.23）");
                    return false;
                }

                Config.LastDirectIp.Value = trimmed;
                Disconnect("joining direct lan room");
                EnsureEngineCreated(TransportBackend.DirectLan);
                if (Engine == null || Engine.IsDisposed)
                {
                    SetNotice("加入失败: 原生联机引擎初始化失败");
                    return false;
                }

                Session.ActiveBackend = TransportBackend.DirectLan;
                Session.ConnectionState = ConnectionState.Connecting;
                Session.StatusNotice = $"正在直连 {trimmed}...";
                Engine.JoinRoom(trimmed, roomPinOverride, playerName);
                OnSessionChanged?.Invoke();
                return true;
            }
            catch (Exception ex)
            {
                Log.LogError($"JoinDirectLanRoom failed: {ex.Message}");
                Session.ConnectionState = ConnectionState.Idle;
                SetNotice($"局域网加入失败: {ex.Message}");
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
            // Flush Guest's personal profile delta BEFORE tearing down the transport so their latest
            // crests, tool equips, rosaries, and shards are persisted on Host!
            if (Session.IsActive && !Session.IsHost && Engine != null && !Engine.IsDisposed)
            {
                try
                {
                    if (WorldSaveSync.TriggerGuestProfileUpload("disconnect", force: true) && _outboundEvents.Count > 0)
                    {
                        Engine.PushEvents(_outboundEvents);
                        _outboundEvents.Clear();
                        Engine.Tick((ulong)_clock.ElapsedMilliseconds, _inboundCommands);
                        SteamAdapter.Tick(Engine);
                        _inboundCommands.Clear();
                    }
                }
                catch { }
            }

            // Invalidate any in-flight async HostIrohRoom task without blocking Unity's main thread.
            _hostRequestSeq++;
            bool hostBusy = _pendingHostTask != null && !_pendingHostTask.IsCompleted;

            if (!hostBusy && Engine != null && !Engine.IsDisposed)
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
                UseRelay = backend == TransportBackend.IrohP2p && Config.UseRelay.Value,
                EnableLanDiscovery = backend != TransportBackend.SteamSockets && Config.EnableLanDiscovery.Value,
                AutoReconnect = backend != TransportBackend.SteamSockets && Config.AutoReconnect.Value,
                InterpolationDelayMs = (uint)Mathf.Clamp(Config.InterpolationDelayMs.Value, 20, 500),
                AdaptiveInterpolation = Config.AdaptiveInterpolation.Value,
                InterpolationDelayMaxMs = (uint)Mathf.Clamp(Config.InterpolationDelayMaxMs.Value, Config.InterpolationDelayMs.Value, 600),
                MaxExtrapolationMs = 120,
                MaxPlayers = (byte)Mathf.Clamp(Config.MaxPlayers.Value, 2, 16),
                DirectLanPort = (ushort)Mathf.Clamp(Config.DirectLanPort.Value, 1024, 65535),
                LanDiscoveryPort = (ushort)Mathf.Clamp(Config.LanDiscoveryPort.Value, 1024, 65535),
                PeerTimeoutMs = (uint)Mathf.Clamp(Config.PeerTimeoutMs.Value, 3000, 120000),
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
            Contraptions.Reset();
            AudioAndMap.Reset();
            OffscreenIndicators.Reset();
        }

        private void ResetTransientSyncSubsystems()
        {
            VfxSync.Reset();
            EnemySync.Reset();
            Contraptions.Reset();
            AudioAndMap.Reset();
            OffscreenIndicators.Reset();
        }

        private void Update()
        {
            // Keep Silksong running at full tick rate when unfocused during active multiplayer
            // (prevents unfocused SceneOwner dropping to ~1.0 FPS under XWayland VSync when alt-tabbed or running two local instances!)
            bool wantBackground = Session.IsActive || _envForceRunInBackground;
            if (wantBackground)
            {
                if (!_savedOriginalRunInBackground)
                {
                    _originalRunInBackground = Application.runInBackground;
                    _savedOriginalRunInBackground = true;
                }
                if (!Application.runInBackground)
                    Application.runInBackground = true;
                _forcingRunInBackground = true;
            }
            else if (_forcingRunInBackground)
            {
                _forcingRunInBackground = false;
                if (_savedOriginalRunInBackground)
                    Application.runInBackground = _originalRunInBackground;
            }

            bool wantUnfocusedNoVsync = wantBackground && !Application.isFocused;
            if (wantUnfocusedNoVsync)
            {
                if (!_forcingUnfocusedFramePacing)
                {
                    if (!_savedOriginalFramePacing)
                    {
                        _originalVSyncCount = QualitySettings.vSyncCount;
                        _originalTargetFrameRate = Application.targetFrameRate;
                        _savedOriginalFramePacing = true;
                    }
                    else
                    {
                        _originalVSyncCount = QualitySettings.vSyncCount;
                        _originalTargetFrameRate = Application.targetFrameRate;
                    }
                    _forcingUnfocusedFramePacing = true;
                }
                if (QualitySettings.vSyncCount != 0)
                    QualitySettings.vSyncCount = 0;
                if (Application.targetFrameRate != 60)
                    Application.targetFrameRate = 60;
            }
            else if (_forcingUnfocusedFramePacing)
            {
                _forcingUnfocusedFramePacing = false;
                if (_savedOriginalFramePacing)
                {
                    QualitySettings.vSyncCount = _originalVSyncCount;
                    Application.targetFrameRate = _originalTargetFrameRate;
                }
            }

            // -1. Flush Rust-side log lines that arrived since the last frame (thread hand-off)
            int drained = 0;
            while (drained < 64 && _rustLogQueue.TryDequeue(out var entry))
            {
                drained++;
                string line = $"[bt_core] {entry.message}";
                switch (entry.level)
                {
                    case RustLogLevel.Error: Log.LogError(line); break;
                    case RustLogLevel.Warn: Log.LogWarning(line); break;
                    case RustLogLevel.Debug:
                    case RustLogLevel.Trace: Log.LogDebug(line); break;
                    default: Log.LogInfo(line); break;
                }
            }

            // 0. Poll non-blocking HostIrohRoom task without ever blocking Unity's main thread
            if (_pendingHostTask != null)
            {
                if (!_pendingHostTask.IsCompleted)
                {
                    SteamAdapter.Tick(null);
                    return;
                }

                Task<string> completed = _pendingHostTask;
                NativeEngine? hostEng = _pendingHostEngine;
                int completedReqId = _pendingHostReqId;
                _pendingHostTask = null;
                _pendingHostEngine = null;

                bool cancelled = completedReqId != _hostRequestSeq || hostEng == null || hostEng != Engine || hostEng.IsDisposed;
                if (cancelled)
                {
                    if (!completed.IsFaulted && hostEng != null && !hostEng.IsDisposed)
                    {
                        try { hostEng.Disconnect("cancelled host"); } catch { }
                    }
                    else
                    {
                        _ = completed.Exception;
                    }
                    return;
                }

                if (completed.IsFaulted)
                {
                    string err = completed.Exception?.GetBaseException().Message ?? "unknown error";
                    Log.LogError($"HostIrohRoom async failed: {err}");
                    Session.ConnectionState = ConnectionState.Idle;
                    SetNotice($"开房失败: {err}");
                    return;
                }

                string ticket = completed.Result;
                Session.ActiveTicket = ticket;
                Session.ActiveRoomPin = _pendingHostPin;
                Session.ConnectionState = ConnectionState.Hosting;
                Session.LocalPlayerId = 1;
                Session.HostPlayerId = 1;
                Session.StatusNotice = string.Empty;
                PlayerSync.ForceSendCurrentScene();
                Log.LogInfo($"Hosting iroh room '{_pendingHostRoomName}' (ticket len={ticket.Length})");
                OnIrohRoomHosted?.Invoke(ticket);
                OnSessionChanged?.Invoke();
            }

            if (Engine == null || Engine.IsDisposed)
            {
                SteamAdapter.Tick(null);
                return;
            }

            long t0 = Stopwatch.GetTimestamp();

            // 1. Collect local game events from thin C# bridge controllers
            PlayerSync.TickCollect();
            VfxSync.TickCollect();
            EnemySync.TickCollect();
            WorldSaveSync.Tick();
            Contraptions.Tick();
            AudioAndMap.TickCollect();
            long t1 = Stopwatch.GetTimestamp();

            // 2. FFI Call #1: Push all local events in a single batched buffer
            int pushedCount = _outboundEvents.Count;
            if (pushedCount > 0)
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
            long t2 = Stopwatch.GetTimestamp();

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
            long t3 = Stopwatch.GetTimestamp();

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
            if (st.State == ConnectionState.Connected || st.State == ConnectionState.Hosting)
                Session.RttMs = st.RttMs;
            Session.JitterMs = st.JitterMs;
            Session.InterpDelayMs = st.InterpDelayMs;
            Session.Datagram = st.Datagram;
            Session.CoalescedPackets = st.CoalescedPackets;
            Session.DatagramsSent = st.DatagramsSent;

            // 6. Dispatch inbound Rust commands onto Unity objects
            bool sessionDirty = false;
            int recvCount = _inboundCommands.Count;
            try
            {
                for (int i = 0; i < recvCount; i++)
                {
                    BridgeCommandKind k = _inboundCommands[i].Kind;
                    if (k == BridgeCommandKind.RemotePlayerPose) _perfPlayerPoses++;
                    else if (k == BridgeCommandKind.RemoteEnemyPose) _perfEnemyPoses++;
                    else if (k == BridgeCommandKind.RemoteEnemyFsmState) _perfEnemyFsms++;
                    else if (k == BridgeCommandKind.RemoteVfxSpawn) _perfVfxSpawns++;
                    try
                    {
                        if (DispatchCommand(_inboundCommands[i]))
                            sessionDirty = true;
                    }
                    catch (Exception ex)
                    {
                        Log?.LogWarning($"DispatchCommand({k}) failed: {ex.Message}");
                    }
                }
            }
            finally
            {
                _inboundCommands.Clear();
            }

            // 7. Apply lightweight per-frame visual maintenance
            PlayerSync.TickApply();
            AudioAndMap.TickApply();
            OffscreenIndicators.TickApply();
            long t4 = Stopwatch.GetTimestamp();

            if (Session.IsActive && Session.RemotePeers.Count > 0)
            {
                double tickToMs = 1000.0 / Stopwatch.Frequency;
                double collectMs = (t1 - t0) * tickToMs;
                double pushMs = (t2 - t1) * tickToMs;
                double rustTickMs = (t3 - t2) * tickToMs;
                double dispatchMs = (t4 - t3) * tickToMs;
                double totalMs = (t4 - t0) * tickToMs;

                _perfFrames++;
                _perfCollectMs += collectMs;
                _perfPushMs += pushMs;
                _perfTickMs += rustTickMs;
                _perfDispatchMs += dispatchMs;
                if (totalMs > _perfMaxFrameMs) _perfMaxFrameMs = totalMs;
                _perfEventsSent += pushedCount;
                _perfCmdsRecv += recvCount;
                // Cumulative counters reset to 0 on reconnect; treat a drop as "from zero".
                static ulong Delta(ulong cur, ulong prev) => cur >= prev ? cur - prev : cur;
                _perfExtrapWindowMs += (int)Math.Min(Delta(st.ExtrapolatedMs, _perfExtrapPrev), int.MaxValue);
                _perfResyncWindow += (int)Math.Min(Delta(st.Resyncs, _perfResyncPrev), int.MaxValue);
                _perfStaleWindow += (int)Math.Min(Delta(st.StaleDropped, _perfStalePrev), int.MaxValue);
                _perfCoalescedWindow += (int)Math.Min(Delta(st.CoalescedPackets, _perfCoalescedPrev), int.MaxValue);
                _perfDatagramsWindow += (int)Math.Min(Delta(st.DatagramsSent, _perfDatagramsPrev), int.MaxValue);
                _perfExtrapPrev = st.ExtrapolatedMs;
                _perfResyncPrev = st.Resyncs;
                _perfStalePrev = st.StaleDropped;
                _perfCoalescedPrev = st.CoalescedPackets;
                _perfDatagramsPrev = st.DatagramsSent;

                float nowU = Time.unscaledTime;
                if (_perfWindowStart <= 0f) _perfWindowStart = nowU;
                float elapsed = nowU - _perfWindowStart;
                if (elapsed >= 3.0f && _perfFrames > 0)
                {
                    double inv = 1.0 / _perfFrames;
                    double fps = _perfFrames / elapsed;
                    // Link: what the interpolator actually sees. `jit` = p90 packet lateness (the thing that
                    // causes rubber-banding, unlike rtt), `buf` = interpolation delay in use, `extrap` = ms
                    // spent past the newest snapshot this window (should trend to 0 on a healthy link).
                    string link = Session.Datagram switch
                    {
                        DatagramState.Confirmed => "udp",
                        DatagramState.StreamOnly => "tcp",
                        _ => Session.ActiveBackend == TransportBackend.SteamSockets ? "steam" : "quic",
                    };
                    Log.LogInfo(
                        $"[PERF] {(Session.IsHost ? "Host" : "Guest")} fps={fps:F1} rtt={Session.RttMs}ms link={link} jit={Session.JitterMs}ms buf={Session.InterpDelayMs}ms | " +
                        $"mod_avg={(_perfCollectMs + _perfPushMs + _perfTickMs + _perfDispatchMs) * inv:F2}ms max={_perfMaxFrameMs:F2}ms " +
                        $"(collect={_perfCollectMs * inv:F2} rust_push={_perfPushMs * inv:F2} rust_tick={_perfTickMs * inv:F2} dispatch={_perfDispatchMs * inv:F2}) | " +
                        $"ev={_perfEventsSent} cmd={_perfCmdsRecv} (pPose={_perfPlayerPoses} ePose={_perfEnemyPoses} eFsm={_perfEnemyFsms} vfx={_perfVfxSpawns}) | " +
                        $"net(extrap={_perfExtrapWindowMs}ms resync={_perfResyncWindow} stale={_perfStaleWindow} batch={_perfCoalescedWindow}pk/{_perfDatagramsWindow}dg)");
                    _perfWindowStart = nowU;
                    _perfFrames = 0;
                    _perfCollectMs = _perfPushMs = _perfTickMs = _perfDispatchMs = _perfMaxFrameMs = 0;
                    _perfEventsSent = _perfCmdsRecv = _perfVfxSpawns = _perfEnemyPoses = _perfEnemyFsms = _perfPlayerPoses = 0;
                    _perfExtrapWindowMs = _perfResyncWindow = _perfStaleWindow = _perfCoalescedWindow = _perfDatagramsWindow = 0;
                }
            }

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
                    Session.ClearRemotePeers();
                    ResetTransientSyncSubsystems();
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
                    WorldSaveSync.SendLocalIdentity();
                    PlayerSync.BroadcastLocalAppearance();
                    Log.LogInfo($"Connected to room (local=#{Session.LocalPlayerId}, host=#{Session.HostPlayerId}, peers={Session.RemotePeers.Count})");
                    return true;

                case BridgeCommandKind.Disconnected:
                {
                    string reason = string.IsNullOrEmpty(cmd.TextA) ? "已断开连接" : cmd.TextA;
                    bool isReconnecting = reason.IndexOf("reconnecting", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (isReconnecting)
                    {
                        Session.StatusNotice = reason;
                        Session.ClearRemotePeers();
                        ResetTransientSyncSubsystems();
                        return true;
                    }

                    // Ignore stale teardown notifications if a new session is already active or connecting
                    if (Engine != null && !Engine.IsDisposed && Engine.GetStatus().State != ConnectionState.Idle)
                        return false;

                    Session.StatusNotice = reason;
                    ResetAllSyncState();
                    Session.ClearSession();
                    if (Session.ActiveBackend == TransportBackend.SteamSockets)
                        SteamAdapter.LeaveLobbyIfAny();
                    return true;
                }

                case BridgeCommandKind.ErrorNotice:
                    SetNotice(cmd.TextA ?? string.Empty);
                    WorldSaveSync.OnRemoteErrorNotice(Session.StatusNotice);
                    Log.LogWarning($"Network notice: {Session.StatusNotice}");
                    return true;

                case BridgeCommandKind.PeerJoined:
                    if (cmd.Peer.PlayerId != Session.LocalPlayerId)
                    {
                        if (Session.RemotePeers.TryGetValue(cmd.Peer.PlayerId, out RemotePeerState? oldPeer) &&
                            oldPeer.Avatar != null)
                        {
                            Destroy(oldPeer.Avatar.gameObject);
                            oldPeer.Avatar = null;
                        }
                        Session.RemotePeers[cmd.Peer.PlayerId] = new RemotePeerState
                        {
                            PlayerId = cmd.Peer.PlayerId,
                            Name = cmd.Peer.Name,
                            SceneName = cmd.Peer.SceneName,
                            SceneId = cmd.Peer.SceneId,
                        };
                        PlayerSync.RefreshAvatarVisibilities();
                        if (Session.IsHost)
                            SyncHostRoomRules(cmd.Peer.PlayerId);
                        PlayerSync.BroadcastLocalAppearance();
                        PlayerSync.BroadcastCurrentMainAnimImmediate();
                        Log.LogInfo($"Peer joined: #{cmd.Peer.PlayerId} '{cmd.Peer.Name}' (scene='{cmd.Peer.SceneName}')");
                    }
                    return true;

                case BridgeCommandKind.PeerLeft:
                    Session.HostPlayerId = cmd.SecondaryPlayerId;
                    if (Session.RemotePeers.TryGetValue(cmd.PlayerId, out RemotePeerState? peer))
                    {
                        Log.LogInfo($"Peer left: #{cmd.PlayerId} '{peer.Name}'");
                        if (peer.Avatar != null) Destroy(peer.Avatar.gameObject);
                        Session.RemotePeers.Remove(cmd.PlayerId);
                    }
                    AudioAndMap.RemovePeer(cmd.PlayerId);
                    OffscreenIndicators.RemovePeer(cmd.PlayerId);
                    return true;

                case BridgeCommandKind.PeerSceneChanged:
                    if (Session.RemotePeers.TryGetValue(cmd.PlayerId, out RemotePeerState? pState))
                    {
                        pState.SceneName = cmd.TextA ?? string.Empty;
                        pState.SceneId = cmd.SceneId;
                        PlayerSync.RefreshAvatarVisibilities();
                        if (cmd.SceneId != 0 && cmd.SceneId == Session.CurrentSceneId)
                        {
                            PlayerSync.BroadcastCurrentMainAnimImmediate();
                            EnemySync.OnPeerEnteredCurrentScene();
                        }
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
                    EnemySync.HandleRemoteDamage(cmd.PlayerId, cmd.Damage);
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

                case BridgeCommandKind.PeerIdentityUpdated:
                    WorldSaveSync.HandlePeerIdentityUpdated(cmd.PlayerId, cmd.TextA, cmd.TextB);
                    return false;

                case BridgeCommandKind.ApplyRoomRules:
                    Session.HostRoomRules = cmd.Rules;
                    Log.LogInfo(
                        $"Applied Host room rules (bossHp=+{cmd.Rules.BossHpMultiplier:F2}x, enemyHp=+{cmd.Rules.EnemyHpMultiplier:F2}x, " +
                        $"bossThresh={cmd.Rules.BossHpThreshold}, worldSync={cmd.Rules.SyncWorldProgress}, spar={cmd.Rules.EnableSparringHitbox})");
                    return true;

                case BridgeCommandKind.SaveGuestProfile:
                    WorldSaveSync.HandleSaveGuestProfile(cmd.PlayerId, cmd.TextA, cmd.Bytes);
                    return false;

                case BridgeCommandKind.PeerAppearanceUpdated:
                    PlayerSync.HandleRemoteAppearance(cmd.PlayerId, cmd.FloatA);
                    return false;

                case BridgeCommandKind.RemoteSceneObjectTrigger:
                    Contraptions.HandleRemoteSceneObjectTrigger(cmd.SceneId, cmd.TextA, cmd.ByteA);
                    return false;

                default:
                    return false;
            }
        }

        private void OnApplicationQuit()
        {
            if (Session.IsActive && !Session.IsHost)
                DisconnectEngineOnly("application quit");
            ShutdownEngine();
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnUnitySceneLoaded;
            if (Instance == this) Instance = null;
            ShutdownEngine();
        }

        private void ShutdownEngine()
        {
            OffscreenIndicators?.Destroy();
            SteamAdapter?.Dispose();
            Engine?.Dispose();
            Engine = null;
        }
    }
}
