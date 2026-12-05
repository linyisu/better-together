using System.Collections.Generic;
using BetterTogether.Native;
using BetterTogether.Bridge.Sync;

namespace BetterTogether.Bridge
{
    public struct SteamFriendLobbyInfo
    {
        public ulong LobbyId;
        public ulong FriendSteamId;
        public string FriendName;
    }

    public sealed class RemotePeerState
    {
        public uint PlayerId;
        public string Name = string.Empty;
        public string PlayerKey = string.Empty;
        public string ModVersion = string.Empty;
        public string SceneName = string.Empty;
        public uint SceneId;
        public RemotePlayerAvatar? Avatar;
        public float CloakHueShift;
        public float MapX;
        public float MapY;
        public bool HasMapPos;
    }

    /// <summary>
    /// Authoritative client-side view of the active Better-Together room, updated exclusively
    /// from Rust `BridgeCommand` batches on Unity's main thread.
    /// </summary>
    public sealed class SessionModel
    {
        public ConnectionState ConnectionState { get; set; } = ConnectionState.Idle;
        public ConnectionPathKind PathKind { get; set; } = ConnectionPathKind.Unknown;
        public TransportBackend ActiveBackend { get; set; } = TransportBackend.IrohP2p;
        public uint LocalPlayerId { get; set; }
        public uint HostPlayerId { get; set; }
        public uint RttMs { get; set; }
        /// <summary>Worst p90 packet lateness across remote streams (ms). This, not <see cref="RttMs"/>, is what causes rubber-banding.</summary>
        public uint JitterMs { get; set; }
        /// <summary>Interpolation delay currently applied to remote avatars (ms).</summary>
        public uint InterpDelayMs { get; set; }
        public DatagramState Datagram { get; set; }
        public ulong CoalescedPackets { get; set; }
        public ulong DatagramsSent { get; set; }
        public string ActiveTicket { get; set; } = string.Empty;
        public string ActiveRoomPin { get; set; } = string.Empty;
        public string CurrentSceneName { get; set; } = string.Empty;
        public uint CurrentSceneId { get; set; }
        public string StatusNotice { get; set; } = string.Empty;
        public float StatusNoticeUpdatedAt { get; set; }
        /// <summary>Authoritative room rules received from the Host (applied on Guest in-memory only).</summary>
        public RoomRules? HostRoomRules { get; set; }

        public Dictionary<uint, RemotePeerState> RemotePeers { get; } = new Dictionary<uint, RemotePeerState>();
        public Dictionary<uint, uint> SceneOwners { get; } = new Dictionary<uint, uint>();
        public List<LanAnnouncement> DiscoveredLanRooms { get; } = new List<LanAnnouncement>();
        public List<SteamFriendLobbyInfo> DiscoveredSteamLobbies { get; } = new List<SteamFriendLobbyInfo>();

        public bool IsActive =>
            ConnectionState == ConnectionState.Hosting || ConnectionState == ConnectionState.Connected;

        public bool IsHost => IsActive && LocalPlayerId != 0 && LocalPlayerId == HostPlayerId;

        public int TotalPlayerCount => IsActive ? 1 + RemotePeers.Count : 0;

        public bool IsSceneOwner(uint sceneId)
        {
            if (!IsActive || sceneId == 0) return true;
            if (SceneOwners.TryGetValue(sceneId, out uint owner))
                return owner == LocalPlayerId;
            return IsHost;
        }

        public bool IsCurrentSceneOwner() => IsSceneOwner(CurrentSceneId);

        public int CountPlayersInScene(uint sceneId)
        {
            if (!IsActive || sceneId == 0) return 1;
            int count = CurrentSceneId == sceneId ? 1 : 0;
            foreach (var kv in RemotePeers)
            {
                if (kv.Value.SceneId == sceneId) count++;
            }
            return count < 1 ? 1 : count;
        }

        public void ClearRemotePeers()
        {
            foreach (var kv in RemotePeers)
            {
                if (kv.Value.Avatar != null)
                {
                    UnityEngine.Object.Destroy(kv.Value.Avatar.gameObject);
                    kv.Value.Avatar = null;
                }
            }
            RemotePeers.Clear();
        }

        public void ClearSession()
        {
            ClearRemotePeers();
            SceneOwners.Clear();
            ConnectionState = ConnectionState.Idle;
            PathKind = ConnectionPathKind.Unknown;
            LocalPlayerId = 0;
            HostPlayerId = 0;
            RttMs = 0;
            JitterMs = 0;
            InterpDelayMs = 0;
            Datagram = DatagramState.Unknown;
            CoalescedPackets = 0;
            DatagramsSent = 0;
            ActiveTicket = string.Empty;
            ActiveRoomPin = string.Empty;
            HostRoomRules = null;
        }
    }
}
