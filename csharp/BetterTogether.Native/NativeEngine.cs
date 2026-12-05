using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace BetterTogether.Native
{
    public struct EngineStatus
    {
        public ConnectionState State;
        public ConnectionPathKind PathKind;
        public uint LocalPlayerId;
        public uint HostPlayerId;
        public byte PeerCount;
        public uint RttMs;

        // Remote-stream health (see Rust `LinkStats`). Instantaneous: JitterMs / InterpDelayMs.
        // Cumulative since connect: ExtrapolatedMs / Resyncs / StaleDropped / Coalesced* /
        // DatagramsSent (difference them per reporting window).
        /// <summary>Worst p90 packet lateness over the last ~2 s across remote streams.</summary>
        public uint JitterMs;
        /// <summary>Largest interpolation delay currently in use.</summary>
        public uint InterpDelayMs;
        public ulong ExtrapolatedMs;
        public uint Resyncs;
        public uint StaleDropped;
        /// <summary>0 = unknown, 1 = best-effort datagrams confirmed, 2 = reliable stream only.</summary>
        public DatagramState Datagram;
        public ulong CoalescedPackets;
        public ulong DatagramsSent;
    }

    public enum DatagramState : byte
    {
        Unknown = 0,
        Confirmed = 1,
        StreamOnly = 2,
    }

    /// <summary>Log levels forwarded from the Rust core (matches `tracing::Level`).</summary>
    public enum RustLogLevel : byte
    {
        Error = 1,
        Warn = 2,
        Info = 3,
        Debug = 4,
        Trace = 5,
    }

    public struct EngineOptions
    {
        public TransportBackend Backend;
        public bool UseRelay;
        public bool EnableLanDiscovery;
        public bool AutoReconnect;
        /// <summary>Base interpolation delay in ms (floor; must cover one send interval).</summary>
        public uint InterpolationDelayMs;
        /// <summary>Grow the delay with measured jitter up to <see cref="InterpolationDelayMaxMs"/>.</summary>
        public bool AdaptiveInterpolation;
        public uint InterpolationDelayMaxMs;
        /// <summary>Longest extrapolation past the newest snapshot before the avatar freezes.</summary>
        public uint MaxExtrapolationMs;
        public byte MaxPlayers;
        public ushort DirectLanPort;
        public ushort LanDiscoveryPort;
        public uint PeerTimeoutMs;

        public static EngineOptions Default => new EngineOptions
        {
            Backend = TransportBackend.IrohP2p,
            UseRelay = true,
            EnableLanDiscovery = true,
            AutoReconnect = true,
            InterpolationDelayMs = 60,
            AdaptiveInterpolation = true,
            InterpolationDelayMaxMs = 250,
            MaxExtrapolationMs = 120,
            MaxPlayers = 4,
            DirectLanPort = 27102,
            LanDiscoveryPort = 27101,
            PeerTimeoutMs = 15000,
        };
    }

    /// <summary>
    /// Safe, IDisposable wrapper over the Rust `better_together_core` C ABI.
    /// Keeps all unsafe pointers and native buffer lifetimes strictly encapsulated.
    /// </summary>
    public sealed unsafe class NativeEngine : IDisposable
    {
        private BtEngine* _handle;
        private readonly PostcardWriter _eventWriter = new PostcardWriter(2048);

        public NativeEngine(EngineOptions options)
        {
            var cfg = new BtEngineConfig
            {
                backend = (byte)options.Backend,
                use_relay = options.UseRelay,
                enable_lan_discovery = options.EnableLanDiscovery,
                auto_reconnect = options.AutoReconnect,
                interpolation_delay_ms = options.InterpolationDelayMs,
                adaptive_interpolation = options.AdaptiveInterpolation,
                interpolation_delay_max_ms = options.InterpolationDelayMaxMs,
                max_extrapolation_ms = options.MaxExtrapolationMs,
                max_players = options.MaxPlayers,
                direct_lan_port = options.DirectLanPort,
                lan_discovery_port = options.LanDiscoveryPort,
                peer_timeout_ms = options.PeerTimeoutMs,
            };
            _handle = NativeMethods.bt_engine_create(cfg);
            if (_handle == null)
            {
                throw new InvalidOperationException("Failed to initialize Rust better_together_core engine.");
            }
        }

        public bool IsDisposed => _handle == null;

        public string HostRoom(string roomName, string roomPin, string hostName)
        {
            ThrowIfDisposed();
            byte[] roomBytes = Encoding.UTF8.GetBytes(roomName ?? string.Empty);
            byte[] pinBytes = Encoding.UTF8.GetBytes(roomPin ?? string.Empty);
            byte[] hostBytes = Encoding.UTF8.GetBytes(hostName ?? string.Empty);

            fixed (byte* rPtr = roomBytes)
            fixed (byte* pPtr = pinBytes)
            fixed (byte* hPtr = hostBytes)
            {
                BtBuffer buf = NativeMethods.bt_engine_host_room(
                    _handle,
                    rPtr, (UIntPtr)roomBytes.Length,
                    pPtr, (UIntPtr)pinBytes.Length,
                    hPtr, (UIntPtr)hostBytes.Length);
                string ticket = ConsumeUtf8Buffer(buf);
                if (string.IsNullOrEmpty(ticket))
                {
                    throw new InvalidOperationException(GetLastError());
                }
                return ticket;
            }
        }

        public void JoinRoom(string ticket, string? roomPinOverride, string playerName)
        {
            ThrowIfDisposed();
            byte[] ticketBytes = Encoding.UTF8.GetBytes(ticket ?? string.Empty);
            byte[] pinBytes = Encoding.UTF8.GetBytes(roomPinOverride ?? string.Empty);
            byte[] nameBytes = Encoding.UTF8.GetBytes(playerName ?? string.Empty);

            fixed (byte* tPtr = ticketBytes)
            fixed (byte* pPtr = pinBytes)
            fixed (byte* nPtr = nameBytes)
            {
                int rc = NativeMethods.bt_engine_join_room(
                    _handle,
                    tPtr, (UIntPtr)ticketBytes.Length,
                    pPtr, (UIntPtr)pinBytes.Length,
                    nPtr, (UIntPtr)nameBytes.Length);
                if (rc != 0)
                {
                    throw new InvalidOperationException(GetLastError());
                }
            }
        }

        public void Disconnect(string reason = "user disconnect")
        {
            if (_handle == null) return;
            byte[] reasonBytes = Encoding.UTF8.GetBytes(reason ?? string.Empty);
            fixed (byte* rPtr = reasonBytes)
            {
                NativeMethods.bt_engine_disconnect(_handle, rPtr, (UIntPtr)reasonBytes.Length);
            }
        }

        /// <summary>
        /// Serializes and pushes a frame's worth of local game events in a single FFI call.
        /// </summary>
        public void PushEvents(IReadOnlyList<BridgeEvent> events)
        {
            ThrowIfDisposed();
            if (events.Count == 0) return;

            BridgeCodec.WriteEventBatch(_eventWriter, events);
            byte[] raw = _eventWriter.RawBuffer;
            int len = _eventWriter.Length;

            fixed (byte* ptr = raw)
            {
                int rc = NativeMethods.bt_engine_push_events(_handle, ptr, (UIntPtr)len);
                if (rc != 0)
                {
                    throw new InvalidOperationException(GetLastError());
                }
            }
        }

        /// <summary>
        /// Advances networking and interpolators once per Unity frame and decodes inbound commands.
        /// </summary>
        public void Tick(ulong nowMs, List<BridgeCommand> destination)
        {
            ThrowIfDisposed();
            destination.Clear();
            BtBuffer buf = NativeMethods.bt_engine_tick(_handle, nowMs);
            if (buf.ptr == null || buf.len == UIntPtr.Zero)
            {
                return;
            }
            try
            {
                var span = new ReadOnlySpan<byte>(buf.ptr, checked((int)buf.len.ToUInt64()));
                BridgeCodec.ReadCommandBatch(span, destination);
            }
            finally
            {
                NativeMethods.bt_free_buffer(buf);
            }
        }

        public EngineStatus GetStatus()
        {
            ThrowIfDisposed();
            BtStatus s = NativeMethods.bt_engine_get_status(_handle);
            return new EngineStatus
            {
                State = (ConnectionState)s.state,
                PathKind = (ConnectionPathKind)s.path_kind,
                LocalPlayerId = s.local_player_id,
                HostPlayerId = s.host_player_id,
                PeerCount = s.peer_count,
                RttMs = s.rtt_ms,
                JitterMs = s.jitter_ms,
                InterpDelayMs = s.interp_delay_ms,
                ExtrapolatedMs = s.extrapolated_ms,
                Resyncs = s.resyncs,
                StaleDropped = s.stale_dropped,
                Datagram = (DatagramState)s.datagram,
                CoalescedPackets = s.coalesced_packets,
                DatagramsSent = s.datagrams_sent,
            };
        }

        public string GetLastError()
        {
            if (_handle == null) return string.Empty;
            return ConsumeUtf8Buffer(NativeMethods.bt_engine_last_error(_handle));
        }

        public void SteamOnPeerConnected(ulong peerSteamId)
        {
            if (_handle == null) return;
            NativeMethods.bt_engine_steam_on_peer_connected(_handle, peerSteamId);
        }

        public void SteamOnPeerDisconnected(ulong peerSteamId, string reason = "steam disconnect")
        {
            if (_handle == null) return;
            byte[] bytes = Encoding.UTF8.GetBytes(reason ?? string.Empty);
            fixed (byte* ptr = bytes)
            {
                NativeMethods.bt_engine_steam_on_peer_disconnected(_handle, peerSteamId, ptr, (UIntPtr)bytes.Length);
            }
        }

        public void SteamOnPacket(ulong peerSteamId, bool reliable, ReadOnlySpan<byte> payload)
        {
            if (_handle == null || payload.IsEmpty) return;
            fixed (byte* ptr = payload)
            {
                NativeMethods.bt_engine_steam_on_packet(_handle, peerSteamId, reliable, ptr, (UIntPtr)payload.Length);
            }
        }

        public void SteamPollOutbound(List<SteamOutboundFrame> destination)
        {
            destination.Clear();
            if (_handle == null) return;
            BtBuffer buf = NativeMethods.bt_engine_steam_poll_outbound(_handle);
            if (buf.ptr == null || buf.len == UIntPtr.Zero) return;
            try
            {
                var span = new ReadOnlySpan<byte>(buf.ptr, checked((int)buf.len.ToUInt64()));
                BridgeCodec.ReadSteamOutboundBatch(span, destination);
            }
            finally
            {
                NativeMethods.bt_free_buffer(buf);
            }
        }

        public static uint ComputeSceneId(string sceneName)
        {
            if (string.IsNullOrEmpty(sceneName)) return 0;
            byte[] bytes = Encoding.UTF8.GetBytes(sceneName);
            fixed (byte* ptr = bytes)
            {
                return NativeMethods.bt_compute_scene_id(ptr, (UIntPtr)bytes.Length);
            }
        }

        public static uint ComputeEntityId(string sceneName, string kindName, float spawnX, float spawnY, ushort ordinal = 0)
        {
            byte[] sBytes = Encoding.UTF8.GetBytes(sceneName ?? string.Empty);
            byte[] kBytes = Encoding.UTF8.GetBytes(kindName ?? string.Empty);
            fixed (byte* sPtr = sBytes)
            fixed (byte* kPtr = kBytes)
            {
                return NativeMethods.bt_compute_entity_id(
                    sPtr, (UIntPtr)sBytes.Length,
                    kPtr, (UIntPtr)kBytes.Length,
                    spawnX, spawnY, ordinal);
            }
        }

        public void Dispose()
        {
            if (_handle != null)
            {
                NativeMethods.bt_engine_destroy(_handle);
                _handle = null;
            }
            GC.SuppressFinalize(this);
        }

        ~NativeEngine()
        {
            Dispose();
        }

        private void ThrowIfDisposed()
        {
            if (_handle == null) throw new ObjectDisposedException(nameof(NativeEngine));
        }

        // ---- Rust -> BepInEx log bridge -------------------------------------------------------

        /// <summary>Raised on an arbitrary Rust thread with `(level, message)`; must be thread-safe.</summary>
        public static event Action<RustLogLevel, string>? RustLog;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void LogThunkDelegate(byte level, byte* msgPtr, UIntPtr msgLen);

        private static LogThunkDelegate? s_logThunk;
        private static IntPtr s_logThunkPtr = IntPtr.Zero;

        /// <summary>
        /// Routes `tracing` events from the Rust core (transport decisions, fallbacks, dispatch
        /// failures) into <see cref="RustLog"/>. Idempotent; keep the process alive as long as the
        /// native library is loaded.
        /// </summary>
        public static void SetLogSink(RustLogLevel maxLevel = RustLogLevel.Info)
        {
            s_logThunk ??= LogThunk;
            if (s_logThunkPtr == IntPtr.Zero)
            {
                s_logThunkPtr = Marshal.GetFunctionPointerForDelegate(s_logThunk);
            }
            unsafe
            {
                var fp = (delegate* unmanaged[Cdecl]<byte, byte*, UIntPtr, void>)s_logThunkPtr.ToPointer();
                NativeMethods.bt_set_log_callback(fp);
            }
            NativeMethods.bt_set_log_level((byte)maxLevel);
        }

        public static void SetLogLevel(RustLogLevel maxLevel)
        {
            NativeMethods.bt_set_log_level((byte)maxLevel);
        }

        public static void ClearLogSink()
        {
            NativeMethods.bt_clear_log_callback();
        }

        private static void LogThunk(byte level, byte* msgPtr, UIntPtr msgLen)
        {
            try
            {
                string message = msgPtr == null || msgLen == UIntPtr.Zero
                    ? string.Empty
                    : Encoding.UTF8.GetString(new ReadOnlySpan<byte>(msgPtr, checked((int)msgLen)));
                RustLog?.Invoke((RustLogLevel)level, message);
            }
            catch
            {
                // Never let a logging fault escape into native code.
            }
        }

        private static string ConsumeUtf8Buffer(BtBuffer buf)
        {
            if (buf.ptr == null || buf.len == UIntPtr.Zero) return string.Empty;
            try
            {
                var span = new ReadOnlySpan<byte>(buf.ptr, checked((int)buf.len.ToUInt64()));
                return Encoding.UTF8.GetString(span);
            }
            finally
            {
                NativeMethods.bt_free_buffer(buf);
            }
        }
    }
}
