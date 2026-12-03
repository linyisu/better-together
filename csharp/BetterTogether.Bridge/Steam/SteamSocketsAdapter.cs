using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BetterTogether.Native;
using Steamworks;

namespace BetterTogether.Bridge.Steam
{
    /// <summary>
    /// Bridges Silksong's process-owned Steamworks.NET (`SteamNetworkingMessages` / Valve SDR +
    /// `SteamMatchmaking` Lobbies + `SteamFriends` invite overlay) directly into Rust's
    /// `SteamBridgeTransport`, avoiding duplicate `SteamAPI_Init` calls.
    /// </summary>
    public sealed class SteamSocketsAdapter : IDisposable
    {
        private const int SteamChannelReliable = 0;
        private const int SteamChannelUnreliable = 1;
        // Valve steamnetworkingtypes.h send flags (k_nSteamNetworkingSend_Reliable = 8, UnreliableNoDelay = 4)
        private const int SendFlagReliable = 8;
        private const int SendFlagUnreliableNoDelay = 4;
        private const string MetaPinKey = "bt_pin";
        private const string MetaRoomKey = "bt_room";

        private readonly BridgeRuntime _runtime;
        private readonly List<SteamOutboundFrame> _outboundScratch = new List<SteamOutboundFrame>(32);
        private readonly IntPtr[] _recvPtrs = new IntPtr[32];
        private readonly HashSet<ulong> _connectedSteamPeers = new HashSet<ulong>();

        private bool _callbacksRegistered;
        private CSteamID _currentLobby = CSteamID.Nil;
        private bool _isHostLobby;
        private string _pendingHostRoomName = "Pharloom";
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

                LocalSteamId = self.m_SteamID;
                LocalPersonaName = SteamFriends.GetPersonaName() ?? string.Empty;
                IsSteamAvailable = true;

                if (!_callbacksRegistered)
                {
                    RegisterCallbacks();
                    SteamNetworkingUtils.InitRelayNetworkAccess();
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
                _runtime.SetNotice("当前未检测到运行中的 Steam 客户端");
                return false;
            }

            LeaveLobbyIfAny();
            _pendingHostRoomName = roomName;
            _pendingHostPin = roomPin;
            _isHostLobby = true;

            SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, 4);
            _runtime.SetNotice("正在创建 Steam 好友房间...");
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
            }
            catch { }
        }

        public void Tick(NativeEngine? engine)
        {
            if (!IsSteamAvailable || engine == null) return;
            if (_runtime.Session.ActiveBackend != TransportBackend.SteamSockets) return;

            try
            {
                // 1. Drain inbound SteamNetworkingMessages -> Rust SteamBridgeTransport
                DrainChannel(engine, SteamChannelReliable, reliable: true);
                DrainChannel(engine, SteamChannelUnreliable, reliable: false);

                // 2. Drain outbound Rust frames -> SteamNetworkingMessages.SendMessageToUser
                engine.SteamPollOutbound(_outboundScratch);
                for (int i = 0; i < _outboundScratch.Count; i++)
                {
                    SteamOutboundFrame frame = _outboundScratch[i];
                    if (frame.Payload == null || frame.Payload.Length == 0) continue;

                    var identity = new SteamNetworkingIdentity();
                    identity.SetSteamID64(frame.PeerSteamId);
                    int sendFlags = frame.Reliable
                        ? SendFlagReliable
                        : SendFlagUnreliableNoDelay;
                    int channel = frame.Reliable ? SteamChannelReliable : SteamChannelUnreliable;

                    unsafe
                    {
                        fixed (byte* ptr = frame.Payload)
                        {
                            SteamNetworkingMessages.SendMessageToUser(
                                ref identity,
                                (IntPtr)ptr,
                                (uint)frame.Payload.Length,
                                sendFlags,
                                channel);
                        }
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
                    SteamNetworkingMessage_t msg = Marshal.PtrToStructure<SteamNetworkingMessage_t>(msgPtr);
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
                        _runtime.Engine?.SteamOnPeerConnected(peerId);
                }
                catch { }
            });

            _cbSessionFailed = Callback<SteamNetworkingMessagesSessionFailed_t>.Create(fail =>
            {
                ulong peerId = fail.m_info.m_identityRemote.GetSteamID64();
                if (peerId != 0 && _connectedSteamPeers.Remove(peerId))
                    _runtime.Engine?.SteamOnPeerDisconnected(peerId, "steam session failed");
            });

            _cbLobbyCreated = Callback<LobbyCreated_t>.Create(res =>
            {
                if (res.m_eResult != EResult.k_EResultOK)
                {
                    _runtime.Session.ConnectionState = ConnectionState.Idle;
                    _runtime.SetNotice($"Steam 房间创建失败: {res.m_eResult}");
                    return;
                }

                _currentLobby = new CSteamID(res.m_ulSteamIDLobby);
                SteamMatchmaking.SetLobbyData(_currentLobby, MetaRoomKey, _pendingHostRoomName);
                SteamMatchmaking.SetLobbyData(_currentLobby, MetaPinKey, _pendingHostPin);

                string playerName = string.IsNullOrEmpty(LocalPersonaName)
                    ? _runtime.Config.PlayerName.Value
                    : LocalPersonaName;
                _runtime.CompleteSteamHostStart(_pendingHostRoomName, _pendingHostPin, playerName);
            });

            _cbJoinRequested = Callback<GameLobbyJoinRequested_t>.Create(req =>
            {
                _isHostLobby = false;
                _runtime.SetNotice("正在加入 Steam 好友房间...");
                SteamMatchmaking.JoinLobby(req.m_steamIDLobby);
            });

            _cbLobbyEntered = Callback<LobbyEnter_t>.Create(res =>
            {
                _currentLobby = new CSteamID(res.m_ulSteamIDLobby);
                if (_isHostLobby) return;

                CSteamID owner = SteamMatchmaking.GetLobbyOwner(_currentLobby);
                if (!owner.IsValid() || owner.m_SteamID == LocalSteamId) return;

                string pin = SteamMatchmaking.GetLobbyData(_currentLobby, MetaPinKey) ?? string.Empty;
                string playerName = string.IsNullOrEmpty(LocalPersonaName)
                    ? _runtime.Config.PlayerName.Value
                    : LocalPersonaName;

                _connectedSteamPeers.Add(owner.m_SteamID);
                _runtime.CompleteSteamJoinStart(owner.m_SteamID, pin, playerName);
            });

            _cbLobbyChatUpdate = Callback<LobbyChatUpdate_t>.Create(upd =>
            {
                uint stateChange = upd.m_rgfChatMemberStateChange;
                bool left = (stateChange & (uint)(EChatMemberStateChange.k_EChatMemberStateChangeLeft
                    | EChatMemberStateChange.k_EChatMemberStateChangeDisconnected
                    | EChatMemberStateChange.k_EChatMemberStateChangeKicked)) != 0;
                if (left && upd.m_ulSteamIDUserChanged != 0)
                {
                    _connectedSteamPeers.Remove(upd.m_ulSteamIDUserChanged);
                    _runtime.Engine?.SteamOnPeerDisconnected(upd.m_ulSteamIDUserChanged, "left steam lobby");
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
