using System;
using System.Collections.Generic;
using System.IO;

namespace BetterTogether.Native
{
    public enum TransportBackend : byte
    {
        IrohP2p = 0,
        SteamSockets = 1,
        DirectLan = 2,
    }

    public enum ConnectionState : byte
    {
        Idle = 0,
        Hosting = 1,
        Connecting = 2,
        Connected = 3,
    }

    public enum ConnectionPathKind : byte
    {
        Unknown = 0,
        Direct = 1,
        Relay = 2,
        Mixed = 3,
    }

    public enum ToolCrestId : byte
    {
        Unknown = 0,
        HunterV3 = 1,
        Reaper = 2,
        Wanderer = 3,
        Warrior = 4,
        Witch = 5,
        Toolmaster = 6,
        Spell = 7,
        Hunter = 8,
        HunterV2 = 9,
        Cursed = 10,
        Cloakless = 11,
    }

    public enum HostSaveSyncMode : byte
    {
        FullHostSave = 0,
        HostWorldOnly = 1,
    }

    public struct MotionSnapshot
    {
        public uint Seq;
        public uint TimestampMs;
        public float X;
        public float Y;
        public float Vx;
        public float Vy;
        public float ScaleX;
    }

    public struct InterpolatedPose
    {
        public float X;
        public float Y;
        public float ScaleX;
    }

    public struct RoomRules
    {
        public float BossHpMultiplier;
        public float EnemyHpMultiplier;
        public int BossHpThreshold;
        public bool SyncWorldProgress;
        public bool EnableSparringHitbox;

        public static RoomRules Default => new RoomRules
        {
            BossHpMultiplier = 1.0f,
            EnemyHpMultiplier = 0.5f,
            BossHpThreshold = 160,
            SyncWorldProgress = true,
            EnableSparringHitbox = true,
        };
    }

    public struct PeerSummary
    {
        public uint PlayerId;
        public string Name;
        public string SceneName;
        public uint SceneId;
    }

    public struct EnemyDamageInfo
    {
        public uint SceneId;
        public uint EntityId;
        public int DamageDealt;
        public float Multiplier;
        public byte AttackType;
        public float Direction;
        public float MagnitudeMultiplier;
        public byte SpecialType;
    }

    public enum WorldFlagKind : uint
    {
        PersistentBool = 0,
        PersistentInt = 1,
        PlayerDataBool = 2,
        PlayerDataInt = 3,
    }

    public struct WorldFlagValue
    {
        public WorldFlagKind Kind;
        public string SceneName;
        public string Key;
        public bool BoolValue;
        public int IntValue;
    }

    public struct LanAnnouncement
    {
        public ushort ProtocolVersion;
        public string RoomName;
        public string HostName;
        public byte PlayerCount;
        public byte MaxPlayers;
        public bool HasPin;
        public string Ticket;
    }

    /// <summary>
    /// Discriminants MUST match Rust `bt_protocol::BridgeEvent` variant order 1:1.
    /// </summary>
    public enum BridgeEventKind : uint
    {
        LocalSceneChanged = 0,
        LocalPlayerMotion = 1,
        LocalPlayerAnim = 2,
        LocalPlayerSubAnim = 3,
        LocalPlayerParticle = 4,
        LocalVfxSpawn = 5,
        LocalVfxMove = 6,
        LocalVfxDespawn = 7,
        LocalEnemyMotion = 8,
        LocalEnemyFsmState = 9,
        LocalEnemyTarget = 10,
        LocalEnemyDamage = 11,
        LocalEnemyHp = 12,
        LocalEnemyDie = 13,
        LocalBattleWave = 14,
        LocalWorldFlag = 15,
        RequestHostSave = 16,
        ProvideHostSave = 17,
        RequestTeleport = 18,
        ProvideTeleport = 19,
        LocalPlayerSparHit = 20,
        LocalPlayerAudio = 21,
        LocalPlayerMapPos = 22,
        SendPeerNotice = 23,
        SetLocalIdentity = 24,
        SyncRoomRules = 25,
        UploadPlayerProfile = 26,
        SetLocalAppearance = 27,
        LocalSceneObjectTrigger = 28,
    }

    /// <summary>
    /// Discriminants MUST match Rust `bt_protocol::BridgeCommand` variant order 1:1.
    /// </summary>
    public enum BridgeCommandKind : uint
    {
        RoomHosted = 0,
        Connected = 1,
        Disconnected = 2,
        ErrorNotice = 3,
        PeerJoined = 4,
        PeerLeft = 5,
        PeerSceneChanged = 6,
        SceneOwnerUpdated = 7,
        LanRoomsUpdated = 8,
        RttUpdated = 9,
        RemotePlayerPose = 10,
        RemotePlayerAnim = 11,
        RemotePlayerSubAnim = 12,
        RemotePlayerParticle = 13,
        RemoteVfxSpawn = 14,
        RemoteVfxMove = 15,
        RemoteVfxDespawn = 16,
        RemoteEnemyPose = 17,
        RemoteEnemyFsmState = 18,
        RemoteEnemyTarget = 19,
        ApplyEnemyDamage = 20,
        RemoteEnemyHp = 21,
        RemoteEnemyDie = 22,
        RemoteBattleWave = 23,
        ApplyWorldFlag = 24,
        ServeHostSaveRequest = 25,
        ApplyHostSave = 26,
        ServeTeleportRequest = 27,
        ExecuteTeleport = 28,
        RemotePlayerSparHit = 29,
        RemotePlayerAudio = 30,
        RemotePlayerMapPos = 31,
        PeerIdentityUpdated = 32,
        ApplyRoomRules = 33,
        SaveGuestProfile = 34,
        PeerAppearanceUpdated = 35,
        RemoteSceneObjectTrigger = 36,
    }

    public struct SteamOutboundFrame
    {
        public ulong PeerSteamId;
        public bool Reliable;
        public byte[] Payload;
    }

    public struct BridgeEvent
    {
        public BridgeEventKind Kind;
        public uint SceneId;
        public uint EntityId;
        public uint PlayerId;
        public uint InstanceId;
        public string TextA;
        public string TextB;
        public MotionSnapshot Snapshot;
        public ToolCrestId Crest;
        public HostSaveSyncMode SaveMode;
        public EnemyDamageInfo Damage;
        public WorldFlagValue WorldFlag;
        public RoomRules Rules;
        public int IntA;
        public float FloatA;
        public float FloatB;
        public float FloatC;
        public float FloatD;
        public float FloatE;
        public bool BoolA;
        public byte ByteA;
        public byte[]? Bytes;
    }

    public struct BridgeCommand
    {
        public BridgeCommandKind Kind;
        public uint PlayerId;
        public uint SecondaryPlayerId;
        public uint SceneId;
        public uint EntityId;
        public uint InstanceId;
        public string TextA;
        public string TextB;
        public InterpolatedPose Pose;
        public ToolCrestId Crest;
        public HostSaveSyncMode SaveMode;
        public EnemyDamageInfo Damage;
        public WorldFlagValue WorldFlag;
        public RoomRules Rules;
        public PeerSummary Peer;
        public List<PeerSummary>? Peers;
        public List<(uint SceneId, uint OwnerId)>? SceneOwners;
        public List<uint>? DeadEntities;
        public List<(string BattleObjectName, int WaveIndex)>? BattleWaves;
        public List<LanAnnouncement>? LanRooms;
        public int IntA;
        public uint UIntA;
        public float FloatA;
        public float FloatB;
        public float FloatC;
        public float FloatD;
        public float FloatE;
        public bool BoolA;
        public byte ByteA;
        public byte[]? Bytes;
    }

    public static class BridgeCodec
    {
        public static void WriteEventBatch(PostcardWriter w, IReadOnlyList<BridgeEvent> events)
        {
            w.Reset();
            w.WriteVarUInt32((uint)events.Count);
            for (int i = 0; i < events.Count; i++)
            {
                WriteEvent(w, events[i]);
            }
        }

        public static void ReadCommandBatch(ReadOnlySpan<byte> data, List<BridgeCommand> destination)
        {
            destination.Clear();
            var r = new PostcardReader(data);
            int count = checked((int)r.ReadVarUInt32());
            for (int i = 0; i < count; i++)
            {
                destination.Add(ReadCommand(ref r));
            }
        }

        private static void WriteEvent(PostcardWriter w, in BridgeEvent ev)
        {
            w.WriteVarUInt32((uint)ev.Kind);
            switch (ev.Kind)
            {
                case BridgeEventKind.LocalSceneChanged:
                    w.WriteString(ev.TextA);
                    break;
                case BridgeEventKind.LocalPlayerMotion:
                    w.WriteVarUInt32(ev.SceneId);
                    WriteMotion(w, ev.Snapshot);
                    break;
                case BridgeEventKind.LocalPlayerAnim:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteString(ev.TextA);
                    w.WriteVarUInt32((uint)ev.Crest);
                    w.WriteVarInt32(ev.IntA);
                    w.WriteF32(ev.FloatA);
                    break;
                case BridgeEventKind.LocalPlayerSubAnim:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteString(ev.TextA);
                    w.WriteString(ev.TextB);
                    w.WriteBool(ev.BoolA);
                    w.WriteF32(ev.FloatA);
                    break;
                case BridgeEventKind.LocalPlayerParticle:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteString(ev.TextA);
                    w.WriteBool(ev.BoolA);
                    break;
                case BridgeEventKind.LocalVfxSpawn:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteVarUInt32(ev.InstanceId);
                    w.WriteString(ev.TextA);
                    w.WriteF32(ev.FloatA);
                    w.WriteF32(ev.FloatB);
                    w.WriteF32(ev.FloatC);
                    w.WriteF32(ev.FloatD);
                    w.WriteF32(ev.FloatE);
                    break;
                case BridgeEventKind.LocalVfxMove:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteVarUInt32(ev.InstanceId);
                    w.WriteF32(ev.FloatA);
                    w.WriteF32(ev.FloatB);
                    w.WriteF32(ev.FloatC);
                    w.WriteF32(ev.FloatD);
                    break;
                case BridgeEventKind.LocalVfxDespawn:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteVarUInt32(ev.InstanceId);
                    break;
                case BridgeEventKind.LocalEnemyMotion:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteVarUInt32(ev.EntityId);
                    WriteMotion(w, ev.Snapshot);
                    break;
                case BridgeEventKind.LocalEnemyFsmState:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteVarUInt32(ev.EntityId);
                    w.WriteString(ev.TextA);
                    w.WriteString(ev.TextB);
                    break;
                case BridgeEventKind.LocalEnemyTarget:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteVarUInt32(ev.EntityId);
                    w.WriteVarUInt32(ev.PlayerId);
                    break;
                case BridgeEventKind.LocalEnemyDamage:
                    WriteEnemyDamage(w, ev.Damage);
                    break;
                case BridgeEventKind.LocalEnemyHp:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteVarUInt32(ev.EntityId);
                    w.WriteVarInt32(ev.IntA);
                    break;
                case BridgeEventKind.LocalEnemyDie:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteVarUInt32(ev.EntityId);
                    break;
                case BridgeEventKind.LocalBattleWave:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteString(ev.TextA);
                    w.WriteVarInt32(ev.IntA);
                    w.WriteBool(ev.BoolA);
                    break;
                case BridgeEventKind.LocalWorldFlag:
                    WriteWorldFlag(w, ev.WorldFlag);
                    break;
                case BridgeEventKind.RequestHostSave:
                    w.WriteVarUInt32((uint)ev.SaveMode);
                    break;
                case BridgeEventKind.ProvideHostSave:
                    w.WriteVarUInt32(ev.PlayerId);
                    w.WriteVarUInt32((uint)ev.SaveMode);
                    w.WriteString(ev.TextA);
                    w.WriteF32(ev.FloatA);
                    w.WriteF32(ev.FloatB);
                    w.WriteBytes(ev.Bytes);
                    break;
                case BridgeEventKind.RequestTeleport:
                    w.WriteVarUInt32(ev.PlayerId);
                    break;
                case BridgeEventKind.ProvideTeleport:
                    w.WriteVarUInt32(ev.PlayerId);
                    w.WriteString(ev.TextA);
                    w.WriteF32(ev.FloatA);
                    w.WriteF32(ev.FloatB);
                    break;
                case BridgeEventKind.LocalPlayerSparHit:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteVarUInt32(ev.PlayerId);
                    w.WriteF32(ev.FloatA);
                    w.WriteF32(ev.FloatB);
                    w.WriteF32(ev.FloatC);
                    w.WriteU8((byte)ev.IntA);
                    break;
                case BridgeEventKind.LocalPlayerAudio:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteString(ev.TextA);
                    w.WriteF32(ev.FloatA);
                    w.WriteF32(ev.FloatB);
                    w.WriteF32(ev.FloatC);
                    w.WriteF32(ev.FloatD);
                    break;
                case BridgeEventKind.LocalPlayerMapPos:
                    w.WriteF32(ev.FloatA);
                    w.WriteF32(ev.FloatB);
                    break;
                case BridgeEventKind.SendPeerNotice:
                    w.WriteVarUInt32(ev.PlayerId);
                    w.WriteString(ev.TextA);
                    break;
                case BridgeEventKind.SetLocalIdentity:
                    w.WriteString(ev.TextA);
                    w.WriteString(ev.TextB);
                    break;
                case BridgeEventKind.SyncRoomRules:
                    w.WriteVarUInt32(ev.PlayerId);
                    WriteRoomRules(w, ev.Rules);
                    break;
                case BridgeEventKind.UploadPlayerProfile:
                    w.WriteString(ev.TextA);
                    w.WriteBytes(ev.Bytes);
                    break;
                case BridgeEventKind.SetLocalAppearance:
                    w.WriteF32(ev.FloatA);
                    break;
                case BridgeEventKind.LocalSceneObjectTrigger:
                    w.WriteVarUInt32(ev.SceneId);
                    w.WriteString(ev.TextA);
                    w.WriteU8(ev.ByteA);
                    break;
                default:
                    throw new InvalidDataException($"Unknown BridgeEventKind: {ev.Kind}");
            }
        }

        private static BridgeCommand ReadCommand(ref PostcardReader r)
        {
            var kind = (BridgeCommandKind)r.ReadVarUInt32();
            var cmd = new BridgeCommand { Kind = kind };
            switch (kind)
            {
                case BridgeCommandKind.RoomHosted:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.TextA = r.ReadString();
                    cmd.TextB = r.ReadString();
                    break;
                case BridgeCommandKind.Connected:
                {
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.SecondaryPlayerId = r.ReadVarUInt32();
                    int peerCount = checked((int)r.ReadVarUInt32());
                    var peers = new List<PeerSummary>(peerCount);
                    for (int i = 0; i < peerCount; i++) peers.Add(ReadPeerSummary(ref r));
                    cmd.Peers = peers;

                    int ownerCount = checked((int)r.ReadVarUInt32());
                    var owners = new List<(uint, uint)>(ownerCount);
                    for (int i = 0; i < ownerCount; i++)
                    {
                        uint sid = r.ReadVarUInt32();
                        uint oid = r.ReadVarUInt32();
                        owners.Add((sid, oid));
                    }
                    cmd.SceneOwners = owners;
                    break;
                }
                case BridgeCommandKind.Disconnected:
                case BridgeCommandKind.ErrorNotice:
                    cmd.TextA = r.ReadString();
                    break;
                case BridgeCommandKind.PeerJoined:
                    cmd.Peer = ReadPeerSummary(ref r);
                    break;
                case BridgeCommandKind.PeerLeft:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.SecondaryPlayerId = r.ReadVarUInt32();
                    break;
                case BridgeCommandKind.PeerSceneChanged:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.TextA = r.ReadString();
                    cmd.SceneId = r.ReadVarUInt32();
                    break;
                case BridgeCommandKind.SceneOwnerUpdated:
                {
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.PlayerId = r.ReadVarUInt32();
                    int deadCount = checked((int)r.ReadVarUInt32());
                    var dead = new List<uint>(deadCount);
                    for (int i = 0; i < deadCount; i++) dead.Add(r.ReadVarUInt32());
                    cmd.DeadEntities = dead;

                    int waveCount = checked((int)r.ReadVarUInt32());
                    var waves = new List<(string, int)>(waveCount);
                    for (int i = 0; i < waveCount; i++)
                    {
                        string obj = r.ReadString();
                        int idx = r.ReadVarInt32();
                        waves.Add((obj, idx));
                    }
                    cmd.BattleWaves = waves;
                    break;
                }
                case BridgeCommandKind.LanRoomsUpdated:
                {
                    int roomCount = checked((int)r.ReadVarUInt32());
                    var rooms = new List<LanAnnouncement>(roomCount);
                    for (int i = 0; i < roomCount; i++)
                    {
                        rooms.Add(new LanAnnouncement
                        {
                            ProtocolVersion = r.ReadVarUInt16(),
                            RoomName = r.ReadString(),
                            HostName = r.ReadString(),
                            PlayerCount = r.ReadU8(),
                            MaxPlayers = r.ReadU8(),
                            HasPin = r.ReadBool(),
                            Ticket = r.ReadString(),
                        });
                    }
                    cmd.LanRooms = rooms;
                    break;
                }
                case BridgeCommandKind.RttUpdated:
                    cmd.UIntA = r.ReadVarUInt32();
                    break;
                case BridgeCommandKind.RemotePlayerPose:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.Pose = ReadPose(ref r);
                    break;
                case BridgeCommandKind.RemotePlayerAnim:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.TextA = r.ReadString();
                    cmd.Crest = (ToolCrestId)r.ReadVarUInt32();
                    cmd.IntA = r.ReadVarInt32();
                    cmd.FloatA = r.ReadF32();
                    break;
                case BridgeCommandKind.RemotePlayerSubAnim:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.TextA = r.ReadString();
                    cmd.TextB = r.ReadString();
                    cmd.BoolA = r.ReadBool();
                    cmd.FloatA = r.ReadF32();
                    break;
                case BridgeCommandKind.RemotePlayerParticle:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.TextA = r.ReadString();
                    cmd.BoolA = r.ReadBool();
                    break;
                case BridgeCommandKind.RemoteVfxSpawn:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.InstanceId = r.ReadVarUInt32();
                    cmd.TextA = r.ReadString();
                    cmd.FloatA = r.ReadF32();
                    cmd.FloatB = r.ReadF32();
                    cmd.FloatC = r.ReadF32();
                    cmd.FloatD = r.ReadF32();
                    cmd.FloatE = r.ReadF32();
                    break;
                case BridgeCommandKind.RemoteVfxMove:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.InstanceId = r.ReadVarUInt32();
                    cmd.FloatA = r.ReadF32();
                    cmd.FloatB = r.ReadF32();
                    cmd.FloatC = r.ReadF32();
                    cmd.FloatD = r.ReadF32();
                    break;
                case BridgeCommandKind.RemoteVfxDespawn:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.InstanceId = r.ReadVarUInt32();
                    break;
                case BridgeCommandKind.RemoteEnemyPose:
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.EntityId = r.ReadVarUInt32();
                    cmd.Pose = ReadPose(ref r);
                    break;
                case BridgeCommandKind.RemoteEnemyFsmState:
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.EntityId = r.ReadVarUInt32();
                    cmd.TextA = r.ReadString();
                    cmd.TextB = r.ReadString();
                    break;
                case BridgeCommandKind.RemoteEnemyTarget:
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.EntityId = r.ReadVarUInt32();
                    cmd.PlayerId = r.ReadVarUInt32();
                    break;
                case BridgeCommandKind.ApplyEnemyDamage:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.Damage = ReadEnemyDamage(ref r);
                    break;
                case BridgeCommandKind.RemoteEnemyHp:
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.EntityId = r.ReadVarUInt32();
                    cmd.IntA = r.ReadVarInt32();
                    break;
                case BridgeCommandKind.RemoteEnemyDie:
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.EntityId = r.ReadVarUInt32();
                    break;
                case BridgeCommandKind.RemoteBattleWave:
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.TextA = r.ReadString();
                    cmd.IntA = r.ReadVarInt32();
                    cmd.BoolA = r.ReadBool();
                    break;
                case BridgeCommandKind.ApplyWorldFlag:
                    cmd.WorldFlag = ReadWorldFlag(ref r);
                    break;
                case BridgeCommandKind.ServeHostSaveRequest:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.SaveMode = (HostSaveSyncMode)r.ReadVarUInt32();
                    break;
                case BridgeCommandKind.ApplyHostSave:
                    cmd.SaveMode = (HostSaveSyncMode)r.ReadVarUInt32();
                    cmd.TextA = r.ReadString();
                    cmd.FloatA = r.ReadF32();
                    cmd.FloatB = r.ReadF32();
                    cmd.Bytes = r.ReadBytes();
                    break;
                case BridgeCommandKind.ServeTeleportRequest:
                    cmd.PlayerId = r.ReadVarUInt32();
                    break;
                case BridgeCommandKind.ExecuteTeleport:
                    cmd.TextA = r.ReadString();
                    cmd.FloatA = r.ReadF32();
                    cmd.FloatB = r.ReadF32();
                    break;
                case BridgeCommandKind.RemotePlayerSparHit:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.SecondaryPlayerId = r.ReadVarUInt32();
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.FloatA = r.ReadF32();
                    cmd.FloatB = r.ReadF32();
                    cmd.FloatC = r.ReadF32();
                    cmd.IntA = r.ReadU8();
                    break;
                case BridgeCommandKind.RemotePlayerAudio:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.TextA = r.ReadString();
                    cmd.FloatA = r.ReadF32();
                    cmd.FloatB = r.ReadF32();
                    cmd.FloatC = r.ReadF32();
                    cmd.FloatD = r.ReadF32();
                    break;
                case BridgeCommandKind.RemotePlayerMapPos:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.FloatA = r.ReadF32();
                    cmd.FloatB = r.ReadF32();
                    break;
                case BridgeCommandKind.PeerIdentityUpdated:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.TextA = r.ReadString();
                    cmd.TextB = r.ReadString();
                    break;
                case BridgeCommandKind.ApplyRoomRules:
                    cmd.Rules = ReadRoomRules(ref r);
                    break;
                case BridgeCommandKind.SaveGuestProfile:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.TextA = r.ReadString();
                    cmd.Bytes = r.ReadBytes();
                    break;
                case BridgeCommandKind.PeerAppearanceUpdated:
                    cmd.PlayerId = r.ReadVarUInt32();
                    cmd.FloatA = r.ReadF32();
                    break;
                case BridgeCommandKind.RemoteSceneObjectTrigger:
                    cmd.SceneId = r.ReadVarUInt32();
                    cmd.TextA = r.ReadString();
                    cmd.ByteA = r.ReadU8();
                    break;
                default:
                    throw new InvalidDataException($"Unknown BridgeCommandKind: {kind}");
            }
            return cmd;
        }

        private static void WriteMotion(PostcardWriter w, in MotionSnapshot s)
        {
            w.WriteVarUInt32(s.Seq);
            w.WriteVarUInt32(s.TimestampMs);
            w.WriteF32(s.X);
            w.WriteF32(s.Y);
            w.WriteF32(s.Vx);
            w.WriteF32(s.Vy);
            w.WriteF32(s.ScaleX);
        }

        private static void WriteRoomRules(PostcardWriter w, in RoomRules rules)
        {
            w.WriteF32(rules.BossHpMultiplier);
            w.WriteF32(rules.EnemyHpMultiplier);
            w.WriteVarInt32(rules.BossHpThreshold);
            w.WriteBool(rules.SyncWorldProgress);
            w.WriteBool(rules.EnableSparringHitbox);
        }

        private static RoomRules ReadRoomRules(ref PostcardReader r) => new RoomRules
        {
            BossHpMultiplier = r.ReadF32(),
            EnemyHpMultiplier = r.ReadF32(),
            BossHpThreshold = r.ReadVarInt32(),
            SyncWorldProgress = r.ReadBool(),
            EnableSparringHitbox = r.ReadBool(),
        };

        private static InterpolatedPose ReadPose(ref PostcardReader r) => new InterpolatedPose
        {
            X = r.ReadF32(),
            Y = r.ReadF32(),
            ScaleX = r.ReadF32(),
        };

        private static PeerSummary ReadPeerSummary(ref PostcardReader r) => new PeerSummary
        {
            PlayerId = r.ReadVarUInt32(),
            Name = r.ReadString(),
            SceneName = r.ReadString(),
            SceneId = r.ReadVarUInt32(),
        };

        private static void WriteEnemyDamage(PostcardWriter w, in EnemyDamageInfo d)
        {
            w.WriteVarUInt32(d.SceneId);
            w.WriteVarUInt32(d.EntityId);
            w.WriteVarInt32(d.DamageDealt);
            w.WriteF32(d.Multiplier);
            w.WriteU8(d.AttackType);
            w.WriteF32(d.Direction);
            w.WriteF32(d.MagnitudeMultiplier);
            w.WriteU8(d.SpecialType);
        }

        private static EnemyDamageInfo ReadEnemyDamage(ref PostcardReader r) => new EnemyDamageInfo
        {
            SceneId = r.ReadVarUInt32(),
            EntityId = r.ReadVarUInt32(),
            DamageDealt = r.ReadVarInt32(),
            Multiplier = r.ReadF32(),
            AttackType = r.ReadU8(),
            Direction = r.ReadF32(),
            MagnitudeMultiplier = r.ReadF32(),
            SpecialType = r.ReadU8(),
        };

        private static void WriteWorldFlag(PostcardWriter w, in WorldFlagValue f)
        {
            w.WriteVarUInt32((uint)f.Kind);
            switch (f.Kind)
            {
                case WorldFlagKind.PersistentBool:
                    w.WriteString(f.SceneName);
                    w.WriteString(f.Key);
                    w.WriteBool(f.BoolValue);
                    break;
                case WorldFlagKind.PersistentInt:
                    w.WriteString(f.SceneName);
                    w.WriteString(f.Key);
                    w.WriteVarInt32(f.IntValue);
                    break;
                case WorldFlagKind.PlayerDataBool:
                    w.WriteString(f.Key);
                    w.WriteBool(f.BoolValue);
                    break;
                case WorldFlagKind.PlayerDataInt:
                    w.WriteString(f.Key);
                    w.WriteVarInt32(f.IntValue);
                    break;
                default:
                    throw new InvalidDataException($"Unknown WorldFlagKind: {f.Kind}");
            }
        }

        private static WorldFlagValue ReadWorldFlag(ref PostcardReader r)
        {
            var kind = (WorldFlagKind)r.ReadVarUInt32();
            var f = new WorldFlagValue { Kind = kind };
            switch (kind)
            {
                case WorldFlagKind.PersistentBool:
                    f.SceneName = r.ReadString();
                    f.Key = r.ReadString();
                    f.BoolValue = r.ReadBool();
                    break;
                case WorldFlagKind.PersistentInt:
                    f.SceneName = r.ReadString();
                    f.Key = r.ReadString();
                    f.IntValue = r.ReadVarInt32();
                    break;
                case WorldFlagKind.PlayerDataBool:
                    f.Key = r.ReadString();
                    f.BoolValue = r.ReadBool();
                    break;
                case WorldFlagKind.PlayerDataInt:
                    f.Key = r.ReadString();
                    f.IntValue = r.ReadVarInt32();
                    break;
                default:
                    throw new InvalidDataException($"Unknown WorldFlagKind: {kind}");
            }
            return f;
        }

        public static void ReadSteamOutboundBatch(ReadOnlySpan<byte> data, List<SteamOutboundFrame> destination)
        {
            destination.Clear();
            var r = new PostcardReader(data);
            int count = checked((int)r.ReadVarUInt32());
            for (int i = 0; i < count; i++)
            {
                ulong steamId = r.ReadVarUInt64();
                bool reliable = r.ReadBool();
                byte[] payload = r.ReadBytes();
                destination.Add(new SteamOutboundFrame
                {
                    PeerSteamId = steamId,
                    Reliable = reliable,
                    Payload = payload,
                });
            }
        }
    }
}
