using System;
using System.Collections.Generic;
using System.Text;

namespace Phonestick
{
    /// <summary>
    /// The first bytes of the files in a folder, fetched ahead while Explorer reads them one by
    /// one. To sort photos by date taken or show their details, Explorer opens every file of the
    /// folder in turn and reads its start (where a photo keeps its date), one round trip after
    /// another: over Wi-Fi that takes minutes for a camera folder. Once Explorer has read the
    /// start of a few files of one folder in a row, the starts of the others are asked for
    /// here, many at once, and Explorer's reads are answered from them.
    ///
    /// Only the phone's own bytes are given, and only while the file's details in the kept
    /// listing are those it had when its start was fetched (same size and time). Fetching stops
    /// as soon as Explorer stops reading starts in that folder.
    /// </summary>
    internal sealed partial class SftpRelay
    {
        private const int HeadBytes = 128 * 1024, HeadsInFlight = 24, HeadBurst = 3, HeadQuietMs = 5000;
        private const long MaxHeadBytes = 256L << 20;

        private sealed class Head
        {
            public string Path;
            public byte[] Attrs;            // the file's details in the listing when fetched
            public byte[] Data;             // its first bytes (null while on its way)
            public bool Failed;
            public string Handle;
            public byte[] Buf = new byte[HeadBytes];
            public int[] Got = new int[HeadBytes / Piece];
            public int Left;                // reads not answered yet
            public List<(string lazy, byte[] request)> Waiting = new List<(string, byte[])>();
        }

        private readonly Dictionary<string, Head> _heads = new Dictionary<string, Head>(StringComparer.Ordinal);
        private readonly Dictionary<uint, (Head h, int piece)> _headOps = new Dictionary<uint, (Head, int)>(); // piece -1 open, -2 close
        private readonly Queue<string> _headQueue = new Queue<string>();
        private int _headsActive;
        private long _headBytes;
        private string _burstDir;
        private readonly HashSet<string> _burstFiles = new HashSet<string>(StringComparer.Ordinal);
        private int _burstAt;
        private string _warming;

        /// <summary>
        /// A read on a file Explorer opened for its details only (Lazy): answered from the fetched
        /// start when possible. True if answered or waiting for a start on its way.
        /// </summary>
        private bool ReadFromHead(string lazy, Lazy z, byte[] p)
        {
            int hlen = BE32(p, 9);
            if (13 + hlen + 12 > p.Length) return false;
            long off = BE64(p, 13 + hlen);
            int want = BE32(p, 13 + hlen + 8);
            uint id = (uint)BE32(p, 5);
            byte[] answer = null;
            var toPhone = new List<byte[]>();
            lock (_gate)
            {
                NoteStart(z.Path, off, toPhone);
                if (_heads.TryGetValue(z.Path, out var h) && !h.Failed)
                {
                    if (h.Data == null) { h.Waiting.Add((lazy, p)); answer = new byte[0]; }
                    else
                    {
                        var now = _folders.FileAttrs(z.Path);
                        if (now == null || !Same(now, h.Attrs)) { _headBytes -= h.Data.Length; _heads.Remove(z.Path); }
                        else answer = HeadAnswer(id, h, off, want, SizeOf(now));
                    }
                }
            }
            foreach (var x in toPhone) SendToPhone(x);
            if (answer == null) return false;
            if (answer.Length > 0) SendToClient(answer);
            return true;
        }

        /// <summary>The phone's bytes for this read from a fetched start, or null if they are not all there.</summary>
        private static byte[] HeadAnswer(uint id, Head h, long off, int want, long size)
        {
            if (off >= size && h.Data.Length == size) return StatusAnswer(id, 1); // end of file
            long end = Math.Min(off + want, size);
            if (off < 0 || end > h.Data.Length || end <= off) return null;
            int n = (int)(end - off);
            var p = new byte[13 + n];
            PutBE32(p, 0, p.Length - 4);
            p[4] = FxpData;
            PutBE32(p, 5, (int)id);
            PutBE32(p, 9, n);
            Buffer.BlockCopy(h.Data, (int)off, p, 13, n);
            return p;
        }

        /// <summary>Explorer read the start of a file: after a few in one folder, fetch the others' starts. Under _gate.</summary>
        private void NoteStart(string path, long off, List<byte[]> toPhone)
        {
            if (off != 0) return;
            int slash = path.LastIndexOf('/');
            var dir = slash < 0 ? "" : path.Substring(0, slash);
            int now = Environment.TickCount;
            if (dir != _burstDir || unchecked(now - _burstAt) > HeadQuietMs) { _burstDir = dir; _burstFiles.Clear(); }
            _burstAt = now;
            _burstFiles.Add(path);
            if (_burstFiles.Count < HeadBurst || _warming == dir) { PumpHeads(toPhone); return; }
            _warming = dir;
            _headQueue.Clear();
            foreach (var f in _folders.Files(dir)) if (!_heads.ContainsKey(f) && !_burstFiles.Contains(f)) _headQueue.Enqueue(f);
            Log.Write("fetching the start of " + _headQueue.Count + " files ahead in " + dir);
            PumpHeads(toPhone);
        }

        /// <summary>Starts fetches up to HeadsInFlight, while Explorer is still reading starts. Under _gate.</summary>
        private void PumpHeads(List<byte[]> toPhone)
        {
            if (unchecked(Environment.TickCount - _burstAt) > HeadQuietMs) { _headQueue.Clear(); _warming = null; return; }
            while (_headsActive < HeadsInFlight && _headQueue.Count > 0 && _headBytes < MaxHeadBytes)
            {
                var path = _headQueue.Dequeue();
                if (_heads.ContainsKey(path)) continue;
                var attrs = _folders.FileAttrs(path);
                if (attrs == null) continue;
                var h = new Head { Path = path, Attrs = attrs };
                _heads[path] = h;
                _headsActive++;
                uint id = NewId();
                _headOps[id] = (h, -1);
                toPhone.Add(OpenRequest(id, path));
            }
        }

        /// <summary>A reply to a fetch of ours: true if it was one (then it is not for sshfs).</summary>
        private bool HeadReply(byte[] buf, int pos, int n)
        {
            if (n < 9) return false;
            uint id = (uint)BE32(buf, pos + 5);
            if ((id & 0x80000000) == 0) return false;
            byte type = buf[pos + 4];
            var toPhone = new List<byte[]>();
            List<(string, byte[])> release = null;
            lock (_gate)
            {
                if (!_headOps.TryGetValue(id, out var op)) return false;
                _headOps.Remove(id);
                var h = op.h;
                if (op.piece == -2) return true; // our close
                if (op.piece == -1)
                {
                    if (type != FxpHandle) { release = Finish(h, false, toPhone); }
                    else
                    {
                        h.Handle = Str(buf, pos + 9, n - 9);
                        h.Left = h.Got.Length;
                        for (int i = 0; i < h.Got.Length; i++)
                        {
                            uint rid = NewId();
                            _headOps[rid] = (h, i);
                            toPhone.Add(ReadRequest(rid, h.Handle, (long)i * Piece, Piece));
                        }
                    }
                }
                else
                {
                    if (type == FxpData && n >= 13)
                    {
                        int len = Math.Min(BE32(buf, pos + 9), Math.Min(Piece, n - 13));
                        Buffer.BlockCopy(buf, pos + 13, h.Buf, op.piece * Piece, len);
                        h.Got[op.piece] = len;
                    }
                    if (--h.Left == 0) release = Finish(h, true, toPhone);
                }
            }
            // Not on this thread (it reads the phone's answers): see Soon.
            if (toPhone.Count > 0 || release != null)
                Soon(() =>
                {
                    foreach (var x in toPhone) SendToPhone(x);
                    if (release != null) foreach (var (lazy, request) in release) FromClientLazy(lazy, request, FxpRead);
                });
            return true;
        }

        /// <summary>A fetch is over: keeps what came in order from the start, closes the file. Under _gate.</summary>
        private List<(string, byte[])> Finish(Head h, bool opened, List<byte[]> toPhone)
        {
            _headsActive--;
            if (opened)
            {
                int len = 0;
                foreach (var g in h.Got) { len += g; if (g < Piece) break; }
                h.Data = new byte[len];
                Buffer.BlockCopy(h.Buf, 0, h.Data, 0, len);
                _headBytes += len;
                uint cid = NewId();
                _headOps[cid] = (h, -2);
                toPhone.Add(CloseRequest(cid, h.Handle));
            }
            else
            {
                h.Failed = true;
                _heads.Remove(h.Path);
            }
            h.Buf = null;
            var w = h.Waiting;
            h.Waiting = new List<(string, byte[])>();
            PumpHeads(toPhone);
            return w;
        }

        private static byte[] OpenRequest(uint id, string path)
        {
            var b = Encoding.GetEncoding(28591).GetBytes(path);
            var p = new byte[4 + 1 + 4 + 4 + b.Length + 4 + 4];
            PutBE32(p, 0, p.Length - 4);
            p[4] = FxpOpen;
            PutBE32(p, 5, (int)id);
            PutBE32(p, 9, b.Length);
            Buffer.BlockCopy(b, 0, p, 13, b.Length);
            PutBE32(p, 13 + b.Length, 1); // read only
            PutBE32(p, 17 + b.Length, 0); // no attributes
            return p;
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static long SizeOf(byte[] attrs) => (BE32(attrs, 0) & 0x1) != 0 ? BE64(attrs, 4) : long.MaxValue;
    }
}
