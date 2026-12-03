using System;
using System.IO;
using System.Text;

namespace BetterTogether.Native
{
    /// <summary>
    /// Reusable, allocation-free Postcard v1 binary writer matching Rust's `postcard` crate.
    /// Encoding rules:
    /// - bool: 1 byte (0 or 1)
    /// - u8: 1 byte
    /// - u16/u32/u64/usize/enum-tag: unsigned LEB128 varint
    /// - i32/i64: ZigZag + unsigned LEB128 varint
    /// - f32/f64: IEEE 754 little-endian (4 / 8 bytes)
    /// - String / Vec&lt;u8&gt;: varint byte length followed by raw bytes
    /// </summary>
    public sealed class PostcardWriter
    {
        private byte[] _buffer;
        private int _pos;

        public PostcardWriter(int initialCapacity = 1024)
        {
            _buffer = new byte[Math.Max(64, initialCapacity)];
        }

        public int Length => _pos;
        public byte[] RawBuffer => _buffer;
        public ReadOnlySpan<byte> WrittenSpan => new ReadOnlySpan<byte>(_buffer, 0, _pos);

        public void Reset() => _pos = 0;

        public void WriteBool(bool value) => WriteU8(value ? (byte)1 : (byte)0);

        public void WriteU8(byte value)
        {
            EnsureCapacity(1);
            _buffer[_pos++] = value;
        }

        public void WriteVarUInt32(uint value)
        {
            EnsureCapacity(5);
            while (value >= 0x80u)
            {
                _buffer[_pos++] = (byte)((value & 0x7Fu) | 0x80u);
                value >>= 7;
            }
            _buffer[_pos++] = (byte)value;
        }

        public void WriteVarUInt64(ulong value)
        {
            EnsureCapacity(10);
            while (value >= 0x80ul)
            {
                _buffer[_pos++] = (byte)((value & 0x7Ful) | 0x80ul);
                value >>= 7;
            }
            _buffer[_pos++] = (byte)value;
        }

        public void WriteVarUInt16(ushort value) => WriteVarUInt32(value);

        public void WriteVarInt32(int value)
        {
            // ZigZag encoding: (n << 1) ^ (n >> 31)
            uint zigzag = (uint)((value << 1) ^ (value >> 31));
            WriteVarUInt32(zigzag);
        }

        public void WriteVarInt64(long value)
        {
            ulong zigzag = (ulong)((value << 1) ^ (value >> 63));
            WriteVarUInt64(zigzag);
        }

        public void WriteF32(float value)
        {
            EnsureCapacity(4);
            int bits = BitConverter.SingleToInt32Bits(value);
            _buffer[_pos++] = (byte)(bits & 0xFF);
            _buffer[_pos++] = (byte)((bits >> 8) & 0xFF);
            _buffer[_pos++] = (byte)((bits >> 16) & 0xFF);
            _buffer[_pos++] = (byte)((bits >> 24) & 0xFF);
        }

        public void WriteString(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                WriteVarUInt32(0);
                return;
            }
            int byteCount = Encoding.UTF8.GetByteCount(value);
            WriteVarUInt32((uint)byteCount);
            EnsureCapacity(byteCount);
            Encoding.UTF8.GetBytes(value, 0, value.Length, _buffer, _pos);
            _pos += byteCount;
        }

        public void WriteBytes(byte[]? data)
        {
            if (data == null || data.Length == 0)
            {
                WriteVarUInt32(0);
                return;
            }
            WriteVarUInt32((uint)data.Length);
            EnsureCapacity(data.Length);
            Buffer.BlockCopy(data, 0, _buffer, _pos, data.Length);
            _pos += data.Length;
        }

        private void EnsureCapacity(int extra)
        {
            int needed = _pos + extra;
            if (needed <= _buffer.Length) return;
            int newCap = _buffer.Length * 2;
            while (newCap < needed) newCap *= 2;
            Array.Resize(ref _buffer, newCap);
        }
    }

    /// <summary>
    /// Zero-allocation Postcard v1 binary reader operating directly over a ReadOnlySpan&lt;byte&gt;.
    /// </summary>
    public ref struct PostcardReader
    {
        private readonly ReadOnlySpan<byte> _span;
        private int _pos;

        public PostcardReader(ReadOnlySpan<byte> span)
        {
            _span = span;
            _pos = 0;
        }

        public int Remaining => _span.Length - _pos;

        public byte ReadU8()
        {
            Ensure(1);
            return _span[_pos++];
        }

        public bool ReadBool()
        {
            byte b = ReadU8();
            if (b > 1) throw new InvalidDataException($"Invalid postcard bool byte: {b}");
            return b == 1;
        }

        public uint ReadVarUInt32()
        {
            uint result = 0;
            int shift = 0;
            for (int i = 0; i < 5; i++)
            {
                byte b = ReadU8();
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
            }
            throw new InvalidDataException("Postcard varint u32 overflow");
        }

        public ushort ReadVarUInt16()
        {
            uint v = ReadVarUInt32();
            if (v > ushort.MaxValue) throw new InvalidDataException($"Postcard u16 overflow: {v}");
            return (ushort)v;
        }

        public ulong ReadVarUInt64()
        {
            ulong result = 0;
            int shift = 0;
            for (int i = 0; i < 10; i++)
            {
                byte b = ReadU8();
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
            }
            throw new InvalidDataException("Postcard varint u64 overflow");
        }

        public int ReadVarInt32()
        {
            uint zigzag = ReadVarUInt32();
            return (int)((zigzag >> 1) ^ (uint)(-(int)(zigzag & 1u)));
        }

        public float ReadF32()
        {
            Ensure(4);
            int bits = _span[_pos]
                | (_span[_pos + 1] << 8)
                | (_span[_pos + 2] << 16)
                | (_span[_pos + 3] << 24);
            _pos += 4;
            return BitConverter.Int32BitsToSingle(bits);
        }

        public string ReadString()
        {
            int len = checked((int)ReadVarUInt32());
            if (len == 0) return string.Empty;
            Ensure(len);
            string s = Encoding.UTF8.GetString(_span.Slice(_pos, len));
            _pos += len;
            return s;
        }

        public byte[] ReadBytes()
        {
            int len = checked((int)ReadVarUInt32());
            if (len == 0) return Array.Empty<byte>();
            Ensure(len);
            byte[] arr = _span.Slice(_pos, len).ToArray();
            _pos += len;
            return arr;
        }

        private void Ensure(int count)
        {
            if (_pos + count > _span.Length)
            {
                throw new EndOfStreamException($"Postcard underflow: need {count}, remaining {Remaining}");
            }
        }
    }
}
