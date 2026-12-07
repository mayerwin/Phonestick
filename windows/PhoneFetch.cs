using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Phonestick
{
    /// <summary>
    /// "psftp fetch FOLDER" on the phone, through adb: reads parts of files many at once, each in
    /// one round trip (see fetch.go). Started at the first request and kept while the drive is up;
    /// if it ends, the next request starts it again.
    /// </summary>
    internal sealed class PhoneFetch : IDisposable
    {
        /// <summary>One part of a file as the phone read it (shorter, or empty, past the end).</summary>
        public struct Part { public long Offset; public byte[] Data; }

        private readonly string _serial, _command;
        private readonly object _gate = new object();
        private readonly Dictionary<uint, Action<bool, List<Part>>> _waiting = new Dictionary<uint, Action<bool, List<Part>>>();
        private NetworkStream _net;
        private uint _nextId;
        private volatile bool _closed;

        public PhoneFetch(string serial, string command)
        {
            _serial = serial;
            _command = command;
        }

        /// <summary>
        /// Asks for these parts of a file (path as sshfs gives it: raw bytes, relative to the
        /// drive's folder). <paramref name="done"/> runs on the fetch's own thread, with false if
        /// the file could not be read or the link ended.
        /// </summary>
        public void Ask(string path, IList<(long off, int len)> parts, Action<bool, List<Part>> done)
        {
            if (path.IndexOf('\n') >= 0 || parts.Count == 0) { done(false, null); return; }
            byte[] line;
            NetworkStream net;
            uint id;
            lock (_gate)
            {
                if (_closed) { done(false, null); return; }
                if (_net == null && !Start()) { done(false, null); return; }
                id = ++_nextId;
                _waiting[id] = done;
                var sb = new StringBuilder();
                sb.Append(id).Append(' ');
                for (int i = 0; i < parts.Count; i++) sb.Append(i == 0 ? "" : ",").Append(parts[i].off).Append(':').Append(parts[i].len);
                sb.Append(' ');
                line = Encoding.GetEncoding(28591).GetBytes(sb.ToString() + path + "\n");
                net = _net;
            }
            try { AdbShell.Write(net, line, 0, line.Length); }
            catch { Ended(net); }
        }

        /// <summary>Under _gate.</summary>
        private bool Start()
        {
            try { _net = AdbShell.Open(_serial, _command); }
            catch (Exception ex) { Log.Write("fetch: " + ex.Message); return false; }
            var net = _net;
            new Thread(() => Read(net)) { IsBackground = true, Name = "phone fetch" }.Start();
            return true;
        }

        private void Read(NetworkStream net)
        {
            byte[] pending = new byte[0];
            int have = 0;
            try
            {
                foreach (var (data, n) in AdbShell.ReadOutput(net))
                {
                    // Append and take every whole frame.
                    if (have + n > pending.Length) Array.Resize(ref pending, Math.Max(pending.Length * 2, have + n));
                    Buffer.BlockCopy(data, 0, pending, have, n);
                    have += n;
                    int pos = 0;
                    while (true)
                    {
                        int end = FrameEnd(pending, pos, have);
                        if (end < 0) break;
                        Deliver(pending, pos);
                        pos = end;
                    }
                    if (pos > 0) { Buffer.BlockCopy(pending, pos, pending, 0, have - pos); have -= pos; }
                }
            }
            catch { }
            Ended(net);
        }

        /// <summary>Where the frame starting at pos ends, or -1 if not all there yet.</summary>
        private static int FrameEnd(byte[] b, int pos, int have)
        {
            if (have - pos < 12) return -1;
            int count = BE32(b, pos + 8), o = pos + 12;
            for (int i = 0; i < count; i++)
            {
                if (have - o < 12) return -1;
                int len = BE32(b, o + 8);
                o += 12 + len;
                if (o > have) return -1;
            }
            return o;
        }

        private void Deliver(byte[] b, int pos)
        {
            uint id = (uint)BE32(b, pos);
            bool ok = BE32(b, pos + 4) == 1;
            int count = BE32(b, pos + 8), o = pos + 12;
            var parts = new List<Part>(count);
            for (int i = 0; i < count; i++)
            {
                long off = ((long)(uint)BE32(b, o) << 32) | (uint)BE32(b, o + 4);
                int len = BE32(b, o + 8);
                var d = new byte[len];
                Buffer.BlockCopy(b, o + 12, d, 0, len);
                parts.Add(new Part { Offset = off, Data = d });
                o += 12 + len;
            }
            Action<bool, List<Part>> done;
            lock (_gate)
            {
                if (!_waiting.TryGetValue(id, out done)) return;
                _waiting.Remove(id);
            }
            try { done(ok, parts); } catch (Exception ex) { Log.Write("fetch: " + ex.Message); }
        }

        /// <summary>The link ended: what waited gets nothing; the next request starts it again.</summary>
        private void Ended(NetworkStream net)
        {
            List<Action<bool, List<Part>>> failed;
            lock (_gate)
            {
                if (_net != net) return;
                try { _net?.Dispose(); } catch { }
                _net = null;
                failed = new List<Action<bool, List<Part>>>(_waiting.Values);
                _waiting.Clear();
            }
            foreach (var f in failed) try { f(false, null); } catch { }
        }

        public void Dispose()
        {
            NetworkStream net;
            lock (_gate) { _closed = true; net = _net; }
            if (net != null) Ended(net);
        }

        private static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
    }
}
