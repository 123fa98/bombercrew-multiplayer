using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Coop.Net
{
    /// <summary>Wire protocol: [1 byte type][4 bytes little-endian payload length][payload]</summary>
    internal static class NetIo
    {
        public const byte MSG_HELLO = 1;   // guest -> host: name (utf8)
        public const byte MSG_WELCOME = 2; // host -> guest: name (utf8)
        public const byte MSG_CMD = 3;     // both ways: semantic player command
        public const byte MSG_STATE = 4;   // host -> guest: world snapshot
        public const byte MSG_BYE = 5;     // host -> guest: rejection reason (utf8)
        public const byte MSG_PING = 6;    // host -> guest: keepalive (no payload)
        public const byte MSG_PONG = 7;    // guest -> host: keepalive reply (no payload)
        public const byte MSG_SESSION = 8; // host -> guest: lobby/session state (phase, slot, save json)

        /// <summary>
        /// Bumped to 2 for the 4-player build. Handshake payloads now start with this
        /// byte, so a v1 client/host refuses a mismatched peer instead of silently
        /// misinterpreting multi-client broadcasts.
        ///
        ///   MSG_HELLO   guest -> host: [byte protocol][utf8 name]
        ///   MSG_WELCOME host  -> guest: [byte protocol][byte clientId][utf8 hostName]
        /// </summary>
        public const byte PROTOCOL_VERSION = 2;

        public static byte[] Build(byte type, byte[] payload)
        {
            if (payload == null) payload = new byte[0];
            byte[] msg = new byte[5 + payload.Length];
            msg[0] = type;
            int len = payload.Length;
            msg[1] = (byte)(len & 0xFF);
            msg[2] = (byte)((len >> 8) & 0xFF);
            msg[3] = (byte)((len >> 16) & 0xFF);
            msg[4] = (byte)((len >> 24) & 0xFF);
            Buffer.BlockCopy(payload, 0, msg, 5, len);
            return msg;
        }

        public static bool ReadExact(Stream s, byte[] buf, int count)
        {
            int off = 0;
            while (off < count)
            {
                int n;
                try { n = s.Read(buf, off, count - off); }
                catch { return false; }
                if (n <= 0) return false;
                off += n;
            }
            return true;
        }

        public static bool ReadMessage(Stream s, out byte type, out byte[] payload)
        {
            type = 0;
            payload = null;
            byte[] head = new byte[5];
            if (!ReadExact(s, head, 5)) return false;
            int len = head[1] | (head[2] << 8) | (head[3] << 16) | (head[4] << 24);
            if (len < 0 || len > 32 * 1024 * 1024) return false;
            byte[] body = new byte[len];
            if (len > 0 && !ReadExact(s, body, len)) return false;
            type = head[0];
            payload = body;
            return true;
        }
    }

    /// <summary>Tiny binary writer for payloads (.NET 3.5 compatible).</summary>
    internal class PayloadWriter
    {
        private readonly MemoryStream _ms = new MemoryStream();
        private readonly BinaryWriter _w;

        public PayloadWriter()
        {
            _w = new BinaryWriter(_ms, Encoding.UTF8);
        }

        public void Byte(byte v) { _w.Write(v); }
        public void UShort(ushort v) { _w.Write(v); }
        public void UInt(uint v) { _w.Write(v); }
        public void Int(int v) { _w.Write(v); }
        public void Float(float v) { _w.Write(v); }
        public void Double(double v) { _w.Write(v); }
        public void Str(string v) { _w.Write(v ?? string.Empty); }

        public byte[] ToArray()
        {
            _w.Flush();
            return _ms.ToArray();
        }
    }

    /// <summary>Tiny binary reader for payloads. All reads are defensive.</summary>
    internal class PayloadReader
    {
        private readonly BinaryReader _r;

        public PayloadReader(byte[] data)
        {
            _r = new BinaryReader(new MemoryStream(data ?? new byte[0]), Encoding.UTF8);
        }

        public bool HasMore
        {
            get { return _r.BaseStream.Position < _r.BaseStream.Length; }
        }

        public byte Byte() { return _r.ReadByte(); }
        public ushort UShort() { return _r.ReadUInt16(); }
        public uint UInt() { return _r.ReadUInt32(); }
        public int Int() { return _r.ReadInt32(); }
        public float Float() { return _r.ReadSingle(); }
        public double Double() { return _r.ReadDouble(); }
        public string Str() { return _r.ReadString(); }
    }

    internal class LockedQueue<T>
    {
        private readonly Queue<T> _q = new Queue<T>();
        private readonly object _lock = new object();

        public void Enqueue(T item) { lock (_lock) { _q.Enqueue(item); } }

        public bool TryDequeue(out T item)
        {
            lock (_lock)
            {
                if (_q.Count == 0) { item = default(T); return false; }
                item = _q.Dequeue();
                return true;
            }
        }

        public int Count { get { lock (_lock) { return _q.Count; } } }

        public void Clear() { lock (_lock) { _q.Clear(); } }
    }
}
