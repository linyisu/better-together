using System;
using System.Collections.Generic;
using BetterTogether.Native;
using Steamworks;
using UnityEngine;

namespace BetterTogether.Bridge.Steam
{
    /// <summary>
    /// Bridges Silksong's process-owned Steamworks.NET (`SteamNetworkingMessages` / Valve SDR +
    /// `SteamMatchmaking` Lobbies + `SteamFriends` invite overlay & Rich Presence) directly into Rust's
    /// `SteamBridgeTransport`, avoiding duplicate `SteamAPI_Init` calls.
    /// </summary>
    public sealed class SteamSocketsAdapter : IDisposable
    {
        private const int SteamChannelReliable = 0;
        private const int SteamChannelUnreliable = 1;

        private const int SendFlagReliable =
            Steamworks.Constants.k_nSteamNetworkingSend_Reliable | Steamworks.Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession;
        private const int SendFlagUnreliableNoDelay =
            Steamworks.Constants.k_nSteamNetworkingSend_UnreliableNoDelay | Steamworks.Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession;

        private const string MetaPinKey = "bt_pin";
        private const string MetaRoomKey = "bt_room";
        private const string MetaHostIdKey = "bt_host";

        private readonly BridgeRuntime _runtime;
        private readonly List<SteamOutboundFrame> _outboundScratch = new List<SteamOutboundFrame>(32);
        private readonly IntPtr[] _recvPtrs = new IntPtr[32];
        private readonly HashSet<ulong> _connectedSteamPeers = new HashSet<ulong>();
        private readonly List<SteamFriendLobbyInfo> _friendLobbyScratch = new List<SteamFriendLobbyInfo>(8);

        private bool _callbacksRegistered;
        private bool _checkedCommandLine;
        private float _nextProbeTime;
        private float _nextFriendScanTime;
        private float _lastSendWarnTime = -10f;

        private CSteamID _currentLobby = CSteamID.Nil;
        private bool _isHostLobby;
        private ulong _activeHostSteamId;
        private string _pendingHostRoomName = string.Empty;
        private string _pendingHostPin = string.Empty;

        private Callback<SteamNetworkingMessagesSessionRequest_t>? _cbSessionRequest;
        private Callback<SteamNetworkingMessagesSessionFailed_t>? _cbSessionFailed;
        private Callback<LobbyCreated_t>? _cbLobbyCreated;
        private Callback<LobbyEnter_t>? _cbLobbyEntered;
        private Callback<GameLobbyJoinRequested_t>? _cbJoinRequested;
        private Callback<LobbyChatUpdate_t>? _cbLobbyChatUpdate;

        public bool IsSteamAvailable { get; private set; }
        public ulong LocalSteamId { get; private set; }
        public string LocalPersonaName { get; private set; } = string.Empty;
        public bool HasActiveLobby => _currentLobby.IsValid() && _currentLobby != CSteamID.Nil;

        public SteamSocketsAdapter(BridgeRuntime runtime)
        {
            _runtime = runtime;
            ProbeSteamAvailability();
        }

        public void ProbeSteamAvailability()
        {
            try
            {
                if (string.Equals(Environment.GetEnvironmentVariable("BT_DISABLE_STEAM"), "1", StringComparison.Ordinal))
                {
                    IsSteamAvailable = false;
                    return;
                }

                if (!SteamAPI.IsSteamRunning())
                {
                    IsSteamAvailable = false;
                    return;
                }

                CSteamID self = SteamUser.GetSteamID();
                if (!self.IsValid() || self.m_SteamID == 0)
                {
                    IsSteamAvailable = false;
                    return;
                }

                bool wasAvailable = IsSteamAvailable;
                LocalSteamId = self.m_SteamID;
                LocalPersonaName = SteamFriends.GetPersonaName() ?? string.Empty;
                IsSteamAvailable = true;

                if (!_callbacksRegistered)
                {
                    RegisterCallbacks();
                    SteamNetworkingUtils.InitRelayNetworkAccess();
                }

                if (!wasAvailable)
                {
                    uint appId = SteamUtils.GetAppID().m_AppId;
                    _runtime.Log.LogInfo(
                        $"Steamworks.NET ready as '{LocalPersonaName}' ({LocalSteamId}), AppID={appId}");
                }

                if (!_checkedCommandLine)
                {
                    _checkedCommandLine = true;
                    CheckCommandLineLobbyJoin();
                }
            }
            catch
            {
                IsSteamAvailable = false;
            }
        }

        public bool HostSteamLobby(string roomName, string roomPin)
        {
            ProbeSteamAvailability();
            if (!IsSteamAvailable)
            {
                _runtime.SetNotice("当前未检测到已初始化的 Steam 客户端");
                return false;
            }

            LeaveLobbyIfAny();
            _pendingHostRoomName = roomName;
            _pendingHostPin = roomPin;
            _isHostLobby = true;
            _activeHostSteamId = LocalSteamId;

            int maxMembers = Mathf.Clamp(_runtime.Config.MaxPlayers.Value, 2, 16);
            SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, maxMembers);
            _runtime.SetNotice("正在创建 Steam 好友房间...");
            return true;
        }

        public bool JoinSteamLobby(CSteamID lobbyId)
        {
            ProbeSteamAvailability();
            if (!IsSteamAvailable)
            {
                _runtime.SetNotice("当前未检测到已初始化的 Steam 客户端");
                return false;
            }

            if (!lobbyId.IsValid() || lobbyId == CSteamID.Nil || lobbyId.m_SteamID == 0)
            {
                _runtime.SetNotice("无效的 Steam 房间 ID");
                return false;
            }

            if (HasActiveLobby
                && _currentLobby == lobbyId
                && (_runtime.Session.IsActive || _runtime.Session.ConnectionState == ConnectionState.Connecting))
            {
                return true;
            }

            _runtime.Log.LogInfo($"Joining Steam lobby {lobbyId.m_SteamID}...");
            _runtime.PrepareForSteamLobbyJoin();
            _isHostLobby = false;
            _activeHostSteamId = 0;

            SteamMatchmaking.JoinLobby(lobbyId);
            return true;
        }

        public bool OpenSteamInviteOverlay()
        {
            if (!IsSteamAvailable || !HasActiveLobby)
                return false;
            try
            {
                SteamFriends.ActivateGameOverlayInviteDialog(_currentLobby);
                return true;
            }
            catch (Exception ex)
            {
                _runtime.Log.LogWarning($"Steam invite overlay failed: {ex.Message}");
                return false;
            }
        }

        public void LeaveLobbyIfAny()
        {
            if (!IsSteamAvailable) return;
            try
            {
                try
                {
                    SteamFriends.SetRichPresence("connect", string.Empty);
                }
                catch { }

                if (HasActiveLobby)
                {
                    SteamMatchmaking.LeaveLobby(_currentLobby);
                    _currentLobby = CSteamID.Nil;
                }

                foreach (ulong peer in _connectedSteamPeers)
                {
                    var id = new SteamNetworkingIdentity();
                    id.SetSteamID64(peer);
                    SteamNetworkingMessages.CloseSessionWithUser(ref id);
                }
                _connectedSteamPeers.Clear();
                _activeHostSteamId = 0;
                _isHostLobby = false;
            }
            catch { }
        }

        public void Tick(NativeEngine? engine)
        {
            // 1. Deferred Steam initialization check (Silksong calls SteamAPI.Init after BepInEx Awake!)
            if (!IsSteamAvailable)
            {
                if (Time.unscaledTime >= _nextProbeTime)
                {
                    _nextProbeTime = Time.unscaledTime + 1.0f;
                    ProbeSteamAvailability();
                }
                if (!IsSteamAvailable)
                    return;
            }

            // 2. Discover active Silksong Steam lobbies hosted by Steam friends when idle
            if (!_runtime.Session.IsActive
                && _runtime.Session.ConnectionState != ConnectionState.Connecting
                && Time.unscaledTime >= _nextFriendScanTime)
            {
                _nextFriendScanTime = Time.unscaledTime + 2.0f;
                RefreshFriendLobbies();
            }

            if (engine == null || engine.IsDisposed) return;
            if (_runtime.Session.ActiveBackend != TransportBackend.SteamSockets) return;

            try
            {
                // 3. Drain inbound SteamNetworkingMessages -> Rust SteamBridgeTransport
                DrainChannel(engine, SteamChannelReliable, reliable: true);
                DrainChannel(engine, SteamChannelUnreliable, reliable: false);

                // 4. Drain outbound Rust frames -> SteamNetworkingMessages.SendMessageToUser
                engine.SteamPollOutbound(_outboundScratch);
                for (int i = 0; i < _outboundScratch.Count; i++)
                {
                    SteamOutboundFrame frame = _outboundScratch[i];
                    if (frame.Payload == null || frame.Payload.Length == 0 || frame.PeerSteamId == 0)
                        continue;

                    var identity = new SteamNetworkingIdentity();
                    identity.SetSteamID64(frame.PeerSteamId);
                    int sendFlags = frame.Reliable
                        ? SendFlagReliable
                        : SendFlagUnreliableNoDelay;
                    int channel = frame.Reliable ? SteamChannelReliable : SteamChannelUnreliable;

                    EResult sendRes;
                    unsafe
                    {
                        fixed (byte* ptr = frame.Payload)
                        {
                            sendRes = SteamNetworkingMessages.SendMessageToUser(
                                ref identity,
                                (IntPtr)ptr,
                                (uint)frame.Payload.Length,
                                sendFlags,
                                channel);
                        }
                    }

                    if (sendRes != EResult.k_EResultOK
                        && frame.Reliable
                        && Time.unscaledTime - _lastSendWarnTime >= 2.0f)
                    {
                        _lastSendWarnTime = Time.unscaledTime;
                        _runtime.Log.LogWarning(
                            $"SendMessageToUser({frame.PeerSteamId}, len={frame.Payload.Length}) returned {sendRes}");
                    }
                }
            }
            catch (Exception ex)
            {
                _runtime.Log.LogWarning($"SteamSocketsAdapter tick error: {ex.Message}");
            }
        }

        private void DrainChannel(NativeEngine engine, int channel, bool reliable)
        {
            int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(channel, _recvPtrs, _recvPtrs.Length);
            for (int i = 0; i < count; i++)
            {
                IntPtr msgPtr = _recvPtrs[i];
                if (msgPtr == IntPtr.Zero) continue;

                try
                {
                    SteamNetworkingMessage_t msg = SteamNetworkingMessage_t.FromIntPtr(msgPtr);
                    ulong senderSteamId = msg.m_identityPeer.GetSteamID64();
                    if (senderSteamId != 0 && msg.m_cbSize > 0 && msg.m_pData != IntPtr.Zero)
                    {
                        if (_connectedSteamPeers.Add(senderSteamId))
                            engine.SteamOnPeerConnected(senderSteamId);

                        unsafe
                        {
                            var span = new ReadOnlySpan<byte>((void*)msg.m_pData, msg.m_cbSize);
                            engine.SteamOnPacket(senderSteamId, reliable, span);
                        }
                    }
                }
                finally
                {
                    SteamNetworkingMessage_t.Release(msgPtr);
                }
            }
        }

        private void CheckCommandLineLobbyJoin()
        {
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (string.Equals(args[i], "+connect_lobby", StringComparison.OrdinalIgnoreCase)
                        && ulong.TryParse(args[i + 1], out ulong lobbyId)
                        && lobbyId != 0)
                    {
                        _runtime.Log.LogInfo($"Detected +connect_lobby {lobbyId} on launch command line");
                        JoinSteamLobby(new CSteamID(lobbyId));
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                _runtime.Log.LogWarning($"Failed checking +connect_lobby args: {ex.Message}");
            }
        }

        private void RefreshFriendLobbies()
        {
            try
            {
                _friendLobbyScratch.Clear();
                AppId_t myAppId = SteamUtils.GetAppID();
                int friendCount = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);

                for (int i = 0; i < friendCount; i++)
                {
                    CSteamID friendId = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
                    if (!friendId.IsValid() || friendId.m_SteamID == LocalSteamId)
                        continue;

                    if (SteamFriends.GetFriendGamePlayed(friendId, out FriendGameInfo_t gameInfo)
                        && gameInfo.m_gameID.AppID() == myAppId
                        && gameInfo.m_steamIDLobby.IsValid()
                        && gameInfo.m_steamIDLobby.m_SteamID != 0)
                    {
                        string friendName = SteamFriends.GetFriendPersonaName(friendId);
                        if (string.IsNullOrWhiteSpace(friendName))
                            friendName = friendId.m_SteamID.ToString();

                        _friendLobbyScratch.Add(new SteamFriendLobbyInfo
                        {
                            LobbyId = gameInfo.m_steamIDLobby.m_SteamID,
                            FriendSteamId = friendId.m_SteamID,
                            FriendName = friendName,
                        });
                    }
                }

                var target = _runtime.Session.DiscoveredSteamLobbies;
                bool changed = target.Count != _friendLobbyScratch.Count;
                if (!changed)
                {
                    for (int i = 0; i < target.Count; i++)
                    {
                        if (target[i].LobbyId != _friendLobbyScratch[i].LobbyId
                            || target[i].FriendSteamId != _friendLobbyScratch[i].FriendSteamId
                            || !string.Equals(target[i].FriendName, _friendLobbyScratch[i].FriendName, StringComparison.Ordinal))
                        {
                            changed = true;
                            break;
                        }
                    }
                }

                if (changed)
                {
                    target.Clear();
                    target.AddRange(_friendLobbyScratch);
                    _runtime.NotifySessionChanged();
                }
            }
            catch { }
        }

        private void RegisterCallbacks()
        {
            _callbacksRegistered = true;

            _cbSessionRequest = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(req =>
            {
                try
                {
                    var id = req.m_identityRemote;
                    SteamNetworkingMessages.AcceptSessionWithUser(ref id);
                    ulong peerId = id.GetSteamID64();
                    if (peerId != 0 && _connectedSteamPeers.Add(peerId))
                    {
                        _runtime.Log.LogInfo($"Accepted Steam SDR session request from {peerId}");
                        _runtime.Engine?.SteamOnPeerConnected(peerId);
                    }
                }
                catch { }
            });

            _cbSessionFailed = Callback<SteamNetworkingMessagesSessionFailed_t>.Create(fail =>
            {
                ulong peerId = fail.m_info.m_identityRemote.GetSteamID64();
                _runtime.Log.LogWarning(
                    $"Steam SDR session failed with {peerId}: reason={fail.m_info.m_eEndReason} ({fail.m_info.m_szEndDebug})");
                if (peerId != 0 && _connectedSteamPeers.Remove(peerId))
                {
                    var id = fail.m_info.m_identityRemote;
                    SteamNetworkingMessages.CloseSessionWithUser(ref id);
                    _runtime.Engine?.SteamOnPeerDisconnected(peerId, "steam session failed");
                }
            });

            _cbLobbyCreated = Callback<LobbyCreated_t>.Create(res =>
            {
                if (res.m_eResult != EResult.k_EResultOK)
                {
                    _isHostLobby = false;
                    _runtime.Session.ConnectionState = ConnectionState.Idle;
                    _runtime.SetNotice($"Steam 房间创建失败: {res.m_eResult}");
                    return;
                }

                _currentLobby = new CSteamID(res.m_ulSteamIDLobby);
                _activeHostSteamId = LocalSteamId;
                SteamMatchmaking.SetLobbyData(_currentLobby, MetaRoomKey, _pendingHostRoomName);
                SteamMatchmaking.SetLobbyData(_currentLobby, MetaPinKey, _pendingHostPin);
                SteamMatchmaking.SetLobbyData(_currentLobby, MetaHostIdKey, LocalSteamId.ToString());

                try
                {
                    SteamFriends.SetRichPresence("connect", $"+connect_lobby {_currentLobby.m_SteamID}");
                }
                catch { }

                string playerName = string.IsNullOrEmpty(LocalPersonaName)
                    ? _runtime.Config.PlayerName.Value
                    : LocalPersonaName;
                _runtime.Log.LogInfo($"Created Steam lobby {_currentLobby.m_SteamID}");
                _runtime.CompleteSteamHostStart(_pendingHostRoomName, _pendingHostPin, playerName);
            });

            _cbJoinRequested = Callback<GameLobbyJoinRequested_t>.Create(req =>
            {
                _runtime.Log.LogInfo(
                    $"Received Steam invite join request for lobby {req.m_steamIDLobby.m_SteamID} from friend {req.m_steamIDFriend.m_SteamID}");
                JoinSteamLobby(req.m_steamIDLobby);
            });

            _cbLobbyEntered = Callback<LobbyEnter_t>.Create(res =>
            {
                if (res.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
                {
                    _currentLobby = CSteamID.Nil;
                    _runtime.Session.ConnectionState = ConnectionState.Idle;
                    _runtime.SetNotice($"无法进入 Steam 房间 (代码 {res.m_EChatRoomEnterResponse})");
                    _runtime.Log.LogWarning(
                        $"LobbyEnter failed for {res.m_ulSteamIDLobby}: response={res.m_EChatRoomEnterResponse}");
                    return;
                }

                _currentLobby = new CSteamID(res.m_ulSteamIDLobby);
                if (_isHostLobby) return;

                CSteamID owner = SteamMatchmaking.GetLobbyOwner(_currentLobby);
                ulong hostSteamId = owner.IsValid() ? owner.m_SteamID : 0;
                if (hostSteamId == 0)
                {
                    string metaHost = SteamMatchmaking.GetLobbyData(_currentLobby, MetaHostIdKey) ?? string.Empty;
                    ulong.TryParse(metaHost, out hostSteamId);
                }

                if (hostSteamId == 0 || hostSteamId == LocalSteamId)
                {
                    _runtime.Log.LogWarning(
                        $"Entered Steam lobby {_currentLobby.m_SteamID}, but owner ({hostSteamId}) is invalid or local self ({LocalSteamId}).");
                    LeaveLobbyIfAny();
                    _runtime.Session.ConnectionState = ConnectionState.Idle;
                    _runtime.SetNotice("目标 Steam 房间已失效或房主已离开");
                    return;
                }

                _activeHostSteamId = hostSteamId;
                try
                {
                    SteamFriends.SetRichPresence("connect", $"+connect_lobby {_currentLobby.m_SteamID}");
                }
                catch { }

                var hostIdentity = new SteamNetworkingIdentity();
                hostIdentity.SetSteamID64(hostSteamId);
                SteamNetworkingMessages.AcceptSessionWithUser(ref hostIdentity);
                _connectedSteamPeers.Add(hostSteamId);

                string pin = SteamMatchmaking.GetLobbyData(_currentLobby, MetaPinKey) ?? string.Empty;
                string playerName = string.IsNullOrEmpty(LocalPersonaName)
                    ? _runtime.Config.PlayerName.Value
                    : LocalPersonaName;

                _runtime.Log.LogInfo(
                    $"Entered Steam lobby {_currentLobby.m_SteamID} (host={hostSteamId}, hasPin={!string.IsNullOrEmpty(pin)})");
                _runtime.CompleteSteamJoinStart(hostSteamId, pin, playerName);
            });

            _cbLobbyChatUpdate = Callback<LobbyChatUpdate_t>.Create(upd =>
            {
                ulong changedUser = upd.m_ulSteamIDUserChanged;
                if (changedUser == 0 || changedUser == LocalSteamId)
                    return;

                uint stateChange = upd.m_rgfChatMemberStateChange;
                bool entered = (stateChange & (uint)EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0;
                if (entered)
                {
                    var peerIdentity = new SteamNetworkingIdentity();
                    peerIdentity.SetSteamID64(changedUser);
                    SteamNetworkingMessages.AcceptSessionWithUser(ref peerIdentity);
                    _connectedSteamPeers.Add(changedUser);
                    _runtime.Engine?.SteamOnPeerConnected(changedUser);
                    _runtime.Log.LogInfo($"Steam peer {changedUser} entered lobby {_currentLobby.m_SteamID}");
                }

                bool left = (stateChange & (uint)(EChatMemberStateChange.k_EChatMemberStateChangeLeft
                    | EChatMemberStateChange.k_EChatMemberStateChangeDisconnected
                    | EChatMemberStateChange.k_EChatMemberStateChangeKicked
                    | EChatMemberStateChange.k_EChatMemberStateChangeBanned)) != 0;
                if (left)
                {
                    _connectedSteamPeers.Remove(changedUser);
                    var peerIdentity = new SteamNetworkingIdentity();
                    peerIdentity.SetSteamID64(changedUser);
                    SteamNetworkingMessages.CloseSessionWithUser(ref peerIdentity);
                    _runtime.Engine?.SteamOnPeerDisconnected(changedUser, "left steam lobby");

                    if (!_isHostLobby && _activeHostSteamId != 0 && changedUser == _activeHostSteamId)
                    {
                        _runtime.Disconnect("房主已关闭 Steam 房间");
                        _runtime.SetNotice("房主已离开 Steam 房间");
                    }
                }
            });
        }

        public void Dispose()
        {
            LeaveLobbyIfAny();
            _cbSessionRequest?.Dispose();
            _cbSessionFailed?.Dispose();
            _cbLobbyCreated?.Dispose();
            _cbLobbyEntered?.Dispose();
            _cbJoinRequested?.Dispose();
            _cbLobbyChatUpdate?.Dispose();
        }
    }
}
