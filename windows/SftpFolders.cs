using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace Phonestick
{
    /// <summary>
    /// Folder listings kept on the PC and told about changes on the phone, so browsing is
    /// instant and still current.
    ///
    /// sshfs runs without its own listing cache ("dir_cache=no"): it asks for a folder's
    /// listing and for each file's details every time Windows does. Those requests are answered
    /// here from the phone's last listing of that folder, while the phone watches the folder
    /// (FolderWatch). When something changes in it, on the phone (a new photo) or from the PC,
    /// the listing is dropped, and Explorer windows showing it are told to look again.
    ///
    /// Only answers the phone gave are replayed: a listing is the phone's own reply packets,
    /// a file's details the attributes the phone sent in that listing.
    /// </summary>
    internal sealed class SftpFolders
    {
        private const byte FxpClose = 4, FxpLstat = 7, FxpOpendir = 11, FxpReaddir = 12, FxpStat = 17,
            FxpStatus = 101, FxpHandle = 102, FxpName = 104, FxpAttrs = 105;
        private const int MaxFolders = 256;
        /// <summary>How long a listing is used when the phone cannot tell us about changes.</summary>
        private const int UnwatchedMs = 30000;
        private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

        private sealed class Listing
        {
            public readonly List<byte[]> Packets = new List<byte[]>(); // the phone's NAME replies
            public readonly Dictionary<string, byte[]> Attrs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            public int At;
            public bool Watched;
        }

        private sealed class Filling
        {
            public string Dir;
            public Listing Listing = new Listing();
            public int Generation;
        }

        private readonly object _gate = new object();
        private readonly Dictionary<string, Listing> _folders = new Dictionary<string, Listing>(StringComparer.Ordinal);
        private readonly LinkedList<string> _order = new LinkedList<string>(); // oldest first
        private readonly Dictionary<uint, string> _opening = new Dictionary<uint, string>();     // OPENDIR id -> folder
        private readonly Dictionary<string, Filling> _filling = new Dictionary<string, Filling>(); // real handle -> listing being read
        private readonly Dictionary<uint, Filling> _reading = new Dictionary<uint, Filling>();    // READDIR id -> listing
        private readonly Dictionary<string, (Listing l, int next)> _replaying = new Dictionary<string, (Listing, int)>(); // our handles
        private int _generation, _nextHandle;

        /// <summary>Start (true) or stop (false) watching a folder on the phone.</summary>
        public Action<string, bool> Watch = (dir, on) => { };
        /// <summary>Whether the phone reports changes (else listings are kept only briefly).</summary>
        public Func<bool> Watching = () => false;

        /// <summary>A request from sshfs: true if answered here (sent with <paramref name="reply"/>).</summary>
        public bool FromClient(byte[] p, Action<byte[]> reply)
        {
            byte type = p[4];
            if (p.Length < 13) return false;
            uint id = (uint)BE32(p, 5);
            lock (_gate)
            {
                switch (type)
                {
                    case FxpOpendir:
                    {
                        var dir = Norm(Str(p, 9));
                        var l = Fresh(dir);
                        if (l == null) { _opening[id] = dir; return false; }
                        var h = "\u0001D" + (++_nextHandle);
                        _replaying[h] = (l, 0);
                        reply(HandleReply(id, h));
                        return true;
                    }
                    case FxpReaddir:
                    {
                        var h = Str(p, 9);
                        if (_replaying.TryGetValue(h, out var r))
                        {
                            if (r.next < r.l.Packets.Count)
                            {
                                _replaying[h] = (r.l, r.next + 1);
                                reply(WithId(r.l.Packets[r.next], id));
                            }
                            else reply(Status(id, 1)); // end of listing
                            return true;
                        }
                        if (_filling.TryGetValue(h, out var f)) _reading[id] = f;
                        return false;
                    }
                    case FxpClose:
                    {
                        var h = Str(p, 9);
                        if (_replaying.Remove(h)) { reply(Status(id, 0)); return true; }
                        _filling.Remove(h);
                        return false;
                    }
                    case FxpStat:
                    case FxpLstat:
                    {
                        var path = Norm(Str(p, 9));
                        int slash = path.LastIndexOf('/');
                        var dir = slash < 0 ? "" : path.Substring(0, slash);
                        var name = slash < 0 ? path : path.Substring(slash + 1);
                        if (name.Length == 0) return false;
                        var l = Fresh(dir);
                        if (l == null || !l.Attrs.TryGetValue(name, out var attrs)) return false;
                        // A listing holds a link's own details: what it points to is the phone's to say.
                        if (type == FxpStat && IsLink(attrs)) return false;
                        reply(AttrsReply(id, attrs));
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>A regular file's attributes from a current listing, else null.</summary>
        public byte[] FileAttrs(string rawPath)
        {
            var path = Norm(rawPath);
            int slash = path.LastIndexOf('/');
            var dir = slash < 0 ? "" : path.Substring(0, slash);
            var name = slash < 0 ? path : path.Substring(slash + 1);
            lock (_gate)
            {
                var l = Fresh(dir);
                if (l == null || !l.Attrs.TryGetValue(name, out var attrs)) return null;
                uint flags = (uint)BE32(attrs, 0);
                if ((flags & 0x4) == 0) return null;
                int o = 4 + ((flags & 0x1) != 0 ? 8 : 0) + ((flags & 0x2) != 0 ? 8 : 0);
                return (BE32(attrs, o) & 0xF000) == 0x8000 ? attrs : null;
            }
        }

        public static byte[] AttrsReplyFor(uint id, byte[] attrs) => AttrsReply(id, attrs);

        /// <summary>A reply from the phone, looked at (never held back) to fill listings.</summary>
        public void FromPhone(byte[] buf, int pos, int n)
        {
            if (n < 9) return;
            byte type = buf[pos + 4];
            uint id = (uint)BE32(buf, pos + 5);
            lock (_gate)
            {
                if (type == FxpHandle && _opening.TryGetValue(id, out var dir))
                {
                    _opening.Remove(id);
                    _filling[Str(buf, pos + 9)] = new Filling { Dir = dir, Generation = _generation };
                }
                else if (type == FxpStatus && _opening.Remove(id)) { }
                else if (_reading.TryGetValue(id, out var f))
                {
                    _reading.Remove(id);
                    if (type == FxpName)
                    {
                        var packet = new byte[n];
                        Buffer.BlockCopy(buf, pos, packet, 0, n);
                        f.Listing.Packets.Add(packet);
                        ReadNames(packet, f.Listing.Attrs);
                    }
                    else if (type == FxpStatus && n >= 13 && BE32(buf, pos + 9) == 1 && f.Generation == _generation)
                        Keep(f.Dir, f.Listing); // complete, and nothing changed meanwhile
                }
            }
        }

        /// <summary>Something may have changed (a write, a rename...): every listing goes.</summary>
        public void ChangedFromPc()
        {
            lock (_gate)
            {
                _generation++;
                foreach (var dir in _folders.Keys) Watch(dir, false);
                _folders.Clear();
                _order.Clear();
            }
        }

        /// <summary>The phone reported a change in this folder.</summary>
        public void ChangedOnPhone(string dir)
        {
            lock (_gate)
            {
                _generation++;
                if (_folders.Remove(dir)) _order.Remove(dir);
            }
        }

        // ------------------------------------------------------------ keeping

        /// <summary>The listing of a folder if it can still be used. Under _gate.</summary>
        private Listing Fresh(string dir)
        {
            if (!_folders.TryGetValue(dir, out var l)) return null;
            if (!(l.Watched && Watching()) && unchecked(Environment.TickCount - l.At) > UnwatchedMs)
            {
                _folders.Remove(dir);
                _order.Remove(dir);
                Watch(dir, false);
                return null;
            }
            return l;
        }

        private void Keep(string dir, Listing l)
        {
            l.At = Environment.TickCount;
            if (_folders.ContainsKey(dir)) _order.Remove(dir);
            _folders[dir] = l;
            _order.AddLast(dir);
            l.Watched = Watching();
            Watch(dir, true);
            while (_folders.Count > MaxFolders)
            {
                var oldest = _order.First.Value;
                _order.RemoveFirst();
                _folders.Remove(oldest);
                Watch(oldest, false);
            }
        }

        // ------------------------------------------------------------ packets

        /// <summary>Folder paths as sshfs sends them ("DCIM/Camera", "." or "" for the top), one form.</summary>
        private static string Norm(string p)
        {
            while (p.StartsWith("./")) p = p.Substring(2);
            p = p.TrimEnd('/');
            return p == "." ? "" : p;
        }

        /// <summary>Each entry's attributes from a NAME reply: name, then the raw attribute bytes.</summary>
        private static void ReadNames(byte[] p, Dictionary<string, byte[]> into)
        {
            try
            {
                int count = BE32(p, 9), o = 13;
                for (int i = 0; i < count; i++)
                {
                    int nlen = BE32(p, o);
                    var name = Latin1.GetString(p, o + 4, nlen);
                    o += 4 + nlen;
                    o += 4 + BE32(p, o); // long name
                    int start = o;
                    o = SkipAttrs(p, o);
                    var attrs = new byte[o - start];
                    Buffer.BlockCopy(p, start, attrs, 0, attrs.Length);
                    into[name] = attrs;
                }
            }
            catch (IndexOutOfRangeException) { } // not the shape expected: those entries are simply not kept
            catch (ArgumentException) { }
        }

        private static int SkipAttrs(byte[] p, int o)
        {
            uint flags = (uint)BE32(p, o);
            o += 4;
            if ((flags & 0x1) != 0) o += 8;            // size
            if ((flags & 0x2) != 0) o += 8;            // uid, gid
            if ((flags & 0x4) != 0) o += 4;            // permissions
            if ((flags & 0x8) != 0) o += 8;            // atime, mtime
            if ((flags & 0x80000000) != 0)             // extended pairs
            {
                int n = BE32(p, o);
                o += 4;
                for (int i = 0; i < n; i++) { o += 4 + BE32(p, o); o += 4 + BE32(p, o); }
            }
            if (o > p.Length) throw new IndexOutOfRangeException();
            return o;
        }

        private static bool IsLink(byte[] attrs)
        {
            uint flags = (uint)BE32(attrs, 0);
            if ((flags & 0x4) == 0) return false;
            int o = 4 + ((flags & 0x1) != 0 ? 8 : 0) + ((flags & 0x2) != 0 ? 8 : 0);
            return (BE32(attrs, o) & 0xF000) == 0xA000;
        }

        private static byte[] AttrsReply(uint id, byte[] attrs)
        {
            var p = new byte[9 + attrs.Length];
            PutBE32(p, 0, p.Length - 4);
            p[4] = FxpAttrs;
            PutBE32(p, 5, (int)id);
            Buffer.BlockCopy(attrs, 0, p, 9, attrs.Length);
            return p;
        }

        private static byte[] HandleReply(uint id, string handle)
        {
            var h = Latin1.GetBytes(handle);
            var p = new byte[13 + h.Length];
            PutBE32(p, 0, p.Length - 4);
            p[4] = FxpHandle;
            PutBE32(p, 5, (int)id);
            PutBE32(p, 9, h.Length);
            Buffer.BlockCopy(h, 0, p, 13, h.Length);
            return p;
        }

        /// <summary>SSH_FXP_STATUS with this code (0 OK, 1 end of file), empty message and language.</summary>
        private static byte[] Status(uint id, int code)
        {
            var p = new byte[4 + 17];
            PutBE32(p, 0, 17);
            p[4] = FxpStatus;
            PutBE32(p, 5, (int)id);
            PutBE32(p, 9, code);
            return p;
        }

        private static byte[] WithId(byte[] packet, uint id)
        {
            var p = (byte[])packet.Clone();
            PutBE32(p, 5, (int)id);
            return p;
        }

        private static string Str(byte[] b, int o)
        {
            int len = BE32(b, o);
            if (len < 0 || o + 4 + len > b.Length) return "";
            return Latin1.GetString(b, o + 4, len);
        }

        private static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];

        private static void PutBE32(byte[] b, int o, int v)
        {
            b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
        }
    }

    /// <summary>
    /// "psftp watch FOLDER" on the phone, through adb: tells it which folders to watch, and
    /// passes on the folders it reports changed. Restarted if it ends while the drive is up.
    /// </summary>
    internal sealed class FolderWatch : IDisposable
    {
        private readonly string _serial, _command;
        private readonly Action<string> _changed;
        private readonly object _gate = new object();
        private readonly HashSet<string> _dirs = new HashSet<string>(StringComparer.Ordinal);
        private System.Net.Sockets.NetworkStream _net;
        private volatile bool _closed;

        /// <summary>True while the phone side runs and can report changes.</summary>
        public bool Running => _net != null;

        public FolderWatch(string serial, string command, Action<string> changed)
        {
            _serial = serial;
            _command = command;
            _changed = changed;
            new Thread(Loop) { IsBackground = true, Name = "folder watch" }.Start();
        }

        public void Set(string dir, bool on)
        {
            lock (_gate)
            {
                if (on ? !_dirs.Add(dir) : !_dirs.Remove(dir)) return;
                Send((on ? "+" : "-") + dir + "\n");
            }
        }

        private void Send(string line)
        {
            var net = _net;
            if (net == null) return;
            var b = Encoding.GetEncoding(28591).GetBytes(line); // paths are carried as raw bytes
            try { AdbShell.Write(net, b, 0, b.Length); } catch { }
        }

        private void Loop()
        {
            while (!_closed)
            {
                try
                {
                    var net = AdbShell.Open(_serial, _command);
                    lock (_gate)
                    {
                        _net = net;
                        foreach (var d in _dirs) Send("+" + d + "\n"); // after a restart
                    }
                    var line = new StringBuilder();
                    foreach (var (data, n) in AdbShell.ReadOutput(net))
                        for (int i = 0; i < n; i++)
                        {
                            if (data[i] != '\n') { line.Append((char)data[i]); continue; }
                            var dir = line.ToString(); // raw bytes, as the listings keep them
                            line.Clear();
                            try { _changed(dir); } catch { }
                        }
                }
                catch (Exception ex) { if (!_closed) Log.Write("folder watch: " + ex.Message); }
                lock (_gate) { try { _net?.Dispose(); } catch { } _net = null; }
                for (int i = 0; i < 30 && !_closed; i++) Thread.Sleep(1000);
            }
        }

        public void Dispose()
        {
            _closed = true;
            lock (_gate) { try { _net?.Dispose(); } catch { } _net = null; }
        }
    }
}
