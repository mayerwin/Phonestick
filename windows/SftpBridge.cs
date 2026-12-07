using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Phonestick
{
    /// <summary>
    /// The phone's SFTP server, offered on a loopback port for sshfs ("-o directport"). Each
    /// connection runs the server on the phone through the adb server's shell v2 protocol and
    /// relays the SFTP packets both ways (SftpRelay).
    ///
    /// Why a port and not a pipe: sshfs talks to its "ssh" command over a Cygwin socket pair,
    /// which a Windows program cannot read. Only the sshfs process this bridge was made for
    /// may connect (checked by the connection's owning process), so the port gives no other
    /// program a way in.
    /// </summary>
    internal sealed class SftpBridge : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly string _serial, _command;
        private readonly SftpFolders _folders = new SftpFolders();
        private readonly FolderWatch _watch;
        private readonly PhoneFetch _fetch;
        private volatile bool _closed;

        /// <summary>The loopback port to give sshfs.</summary>
        public int Port { get; }

        /// <summary>The process allowed to connect (sshfs), set once it is started.</summary>
        public volatile int ClientPid;

        private long _bytes;
        /// <summary>Bytes relayed both ways so far (for the idle check).</summary>
        public long Bytes => Interlocked.Read(ref _bytes);

        /// <param name="command">Runs the file server on the phone.</param>
        /// <param name="watchCommand">Runs its folder watch (see SftpFolders).</param>
        /// <param name="fetchCommand">Runs its fetch of file parts ahead (see SftpHeads).</param>
        /// <param name="drive">The drive letter, to tell Explorer which folder changed.</param>
        public SftpBridge(string serial, string command, string watchCommand, string fetchCommand, string drive)
        {
            _fetch = new PhoneFetch(serial, fetchCommand);
            _serial = serial;
            _command = command;
            _folders.Notify = dir =>
            {
                var utf8 = Encoding.UTF8.GetString(Encoding.GetEncoding(28591).GetBytes(dir));
                ShellNotify.FolderChanged(drive + "\\" + utf8.Replace('/', '\\'));
            };
            _watch = new FolderWatch(serial, watchCommand, dir => _folders.ChangedOnPhone(dir));
            _folders.Watch = (dir, on) => _watch.Set(dir, on);
            _folders.Watching = () => _watch.Running;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            new Thread(Accept) { IsBackground = true, Name = "sftp bridge" }.Start();
        }

        private void Accept()
        {
            while (!_closed)
            {
                TcpClient c;
                try { c = _listener.AcceptTcpClient(); }
                catch { if (_closed) return; continue; }
                var remote = (IPEndPoint)c.Client.RemoteEndPoint;
                int owner = OwnerPid(remote.Port);
                // sshfs may connect before Process.Start has returned its id to us.
                for (int i = 0; i < 40 && ClientPid == 0; i++) Thread.Sleep(50);
                if (ClientPid == 0 || owner != ClientPid)
                {
                    Log.Write("sftp bridge: refused a connection from process " + owner);
                    c.Close();
                    continue;
                }
                c.NoDelay = true;
                new Thread(() =>
                {
                    using (c)
                    {
                        try { new SftpRelay(c.GetStream(), n => Interlocked.Add(ref _bytes, n), _folders, _fetch).Run(_serial, _command); }
                        catch (Exception ex) { Log.Write("sftp relay: " + ex.Message); }
                    }
                }) { IsBackground = true, Name = "sftp relay" }.Start();
            }
        }

        public void Dispose()
        {
            _closed = true;
            try { _listener.Stop(); } catch { }
            _watch.Dispose();
            _fetch.Dispose();
        }

        // ------------------------------------------------------------ who connected

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);

        /// <summary>The process owning the local TCP endpoint 127.0.0.1:port (the client side), or -1.</summary>
        private static int OwnerPid(int port)
        {
            const int AF_INET = 2, TCP_TABLE_OWNER_PID_CONNECTIONS = 4;
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS, 0);
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS, 0) != 0) return -1;
                int n = Marshal.ReadInt32(buf);
                for (int i = 0; i < n; i++)
                {
                    // MIB_TCPROW_OWNER_PID: state, localAddr, localPort, remoteAddr, remotePort, pid (6 x 4 bytes)
                    var row = buf + 4 + i * 24;
                    int localPort = (ushort)IPAddress.NetworkToHostOrder((short)Marshal.ReadInt32(row + 8));
                    uint localAddr = (uint)Marshal.ReadInt32(row + 4);
                    if (localPort == port && localAddr == 0x0100007F) return Marshal.ReadInt32(row + 20);
                }
                return -1;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    /// <summary>
    /// Relays one SFTP session between sshfs and the server on the phone, packet by packet,
    /// saving Wi-Fi round trips where it safely can. sshfs asks for exactly what Windows reads,
    /// in 32 KB pieces, and waits a round trip for each; Explorer making a thumbnail opens the
    /// same file several times and reads it in many small steps, so those waits add up.
    ///
    /// - Read ahead: when a file is read in sequence, the next pieces are asked for at once (the
    ///   window doubles while the reads keep following on, up to 1 MB). sshfs's request for a
    ///   piece is then answered from what already arrived, also when it reads it again.
    /// - Reopen: a file opened for reading and closed is kept open on the phone for a few
    ///   seconds, so opening it again is answered at once, with what was read ahead.
    ///
    /// It only ever answers a request with the phone's own answer to that same request (same
    /// file handle, offset and length), at most a few seconds old. Anything that may change a
    /// file (a write, a rename, a delete...) first drops everything read ahead and closes the
    /// files kept open, and a request waiting for a piece dropped that way goes to the phone
    /// itself. Nothing is read ahead while such a change is on its way: the phone runs reads
    /// and writes in parallel, so a read sent after a write could otherwise see the file
    /// before it.
    /// </summary>
    internal sealed partial class SftpRelay
    {
        private const byte FxpOpen = 3, FxpClose = 4, FxpRead = 5, FxpLstat = 7, FxpFstat = 8, FxpOpendir = 11,
            FxpReaddir = 12, FxpRealpath = 16, FxpStat = 17, FxpReadlink = 19, FxpExtended = 200, FxpStatus = 101, FxpHandle = 102, FxpData = 103,
            FxpAttrs = 105;
        /// <summary>How long a file closed by sshfs stays open on the phone, ready to be opened again.</summary>
        private const int KeepOpenMs = 5000;
        private const int MaxKeptOpen = 64;
        private const int Piece = 32768, FirstWindow = 64 * 1024, MaxWindow = 1024 * 1024;
        private const long MaxCached = 32L * 1024 * 1024;
        /// <summary>A piece read ahead is used only this long after it was asked for.</summary>
        private const int FreshMs = 3000;
        private const int MaxPacket = 1 << 20;

        private readonly Stream _client;
        private readonly Action<int> _moved;
        private readonly SftpFolders _folders;
        private readonly object _gate = new object(), _toClient = new object(), _toPhone = new object();
        private NetworkStream _net;

        private sealed class Chunk
        {
            public uint Id;            // our own request id
            public byte[] Answer;      // the phone's answer (whole packet), or null while on its way
            public int Asked;          // Environment.TickCount when asked
            public List<byte[]> Waiting; // sshfs's own requests waiting for this answer
        }

        private sealed class FileState
        {
            public long Next = -1;     // where the next read would follow on
            public int Window = FirstWindow;
            public readonly Dictionary<long, Chunk> Chunks = new Dictionary<long, Chunk>(); // by offset (32 KB pieces)
        }

        private readonly Dictionary<string, FileState> _files = new Dictionary<string, FileState>();
        private readonly Dictionary<uint, (FileState f, long off, Chunk c)> _ours = new Dictionary<uint, (FileState, long, Chunk)>();
        /// <summary>Requests that may change a file, sent and not answered yet.</summary>
        private readonly HashSet<uint> _changing = new HashSet<uint>();
        /// <summary>Read-only opens on their way to the phone: request id, path.</summary>
        private readonly Dictionary<uint, string> _opening = new Dictionary<uint, string>();
        /// <summary>Opens that may write, on their way to the phone (request id, path), and their handles (handle, path).</summary>
        private readonly Dictionary<uint, (string path, bool modifies)> _writeOpening = new Dictionary<uint, (string, bool)>();
        private readonly Dictionary<string, string> _writeHandles = new Dictionary<string, string>();
        /// <summary>Write handles whose file changed (created, emptied, written or resized): its folder is read again on close.</summary>
        private readonly HashSet<string> _modified = new HashSet<string>();
        /// <summary>
        /// The details of files open for writing: the phone's first answer, then kept up to date
        /// with what sshfs sends (sizes, times). sshfs asks for them after nearly every step of a
        /// copy; each answer from here saves a round trip to the phone.
        /// </summary>
        private readonly Dictionary<string, byte[]> _wattrs = new Dictionary<string, byte[]>();
        private readonly Dictionary<uint, string> _fstatAsked = new Dictionary<uint, string>();
        /// <summary>Details of a file being opened for writing asked by path (sshfs does so with the open): id, path.</summary>
        private readonly Dictionary<uint, string> _statAsked = new Dictionary<uint, string>();
        /// <summary>Write handles with a write sent: details asked by path may be older than what is on its way.</summary>
        private readonly HashSet<string> _wrote = new HashSet<string>();
        /// <summary>Deletes on their way to the phone: request id, path.</summary>
        private readonly Dictionary<uint, string> _removing = new Dictionary<uint, string>();
        /// <summary>Read-only handles sshfs holds: handle, path.</summary>
        private readonly Dictionary<string, string> _readOnly = new Dictionary<string, string>();
        /// <summary>Files sshfs closed, still open on the phone: path, (handle, when closed).</summary>
        private readonly Dictionary<string, (string handle, int at)> _kept = new Dictionary<string, (string, int)>();

        /// <summary>
        /// A file sshfs opened for reading that the phone has not opened yet. Windows often opens
        /// files only to look at their details, which the listing already has: such an open is
        /// answered at once with a handle of ours, and the phone opens the file only if it is read.
        /// </summary>
        private sealed class Lazy
        {
            public string Path, Real;
            public byte[] Open, Failed;
            public bool Opening, Closed;
            public List<byte[]> Queue = new List<byte[]>();
        }
        private readonly Dictionary<string, Lazy> _lazy = new Dictionary<string, Lazy>();       // our handle -> file
        private readonly Dictionary<uint, Lazy> _lazyOpening = new Dictionary<uint, Lazy>();    // our OPEN id -> file
        private int _nextLazy;
        private const string LazyPrefix = "\u0001F";
        private volatile bool _ended;
        private uint _nextId = 0x80000000;
        private long _cached;
        private volatile bool _raw;

        public SftpRelay(Stream client, Action<int> moved, SftpFolders folders, PhoneFetch fetch)
        {
            _fetch = fetch;
            _client = client;
            _moved = moved;
            _folders = folders;
            folders.ToPhone = p => Soon(() => SendToPhone(p)); // asked from the thread reading the phone's answers
            folders.ToClient = SendToClient;
        }

        private string _serial;

        public void Run(string serial, string command)
        {
            _serial = serial;
            _net = AdbShell.Open(serial, command);
            try
            {
                var up = new Thread(Up) { IsBackground = true, Name = "sftp to phone" };
                up.Start();
                new Thread(CloseKept) { IsBackground = true, Name = "sftp close kept" }.Start();
                Down();
            }
            finally
            {
                _ended = true;
                try { _net.Dispose(); } catch { }
                lock (_outGate) { try { _out?.CompleteAdding(); } catch { } Monitor.PulseAll(_outGate); }
                lock (_soonGate) try { _soon?.CompleteAdding(); } catch { }
            }
        }

        // ------------------------------------------------------------ sshfs to phone

        private void Up()
        {
            var buf = new byte[1 << 16];
            int len = 0;
            try
            {
                int n;
                while ((n = _client.Read(buf, len, buf.Length - len)) > 0)
                {
                    _moved(n);
                    len += n;
                    int pos = 0;
                    while (len - pos >= 4)
                    {
                        int plen = BE32(buf, pos);
                        if (plen < 1 || plen > MaxPacket) { _raw = true; break; }
                        if (len - pos < 4 + plen) break;
                        var p = new byte[4 + plen];
                        Buffer.BlockCopy(buf, pos, p, 0, p.Length);
                        pos += p.Length;
                        WaitForRoom();
                        FromClient(p);
                    }
                    if (_raw)
                    {
                        // Unexpected framing: relay the rest as it comes, untouched.
                        SendToPhone(buf, pos, len - pos);
                        while ((n = _client.Read(buf, 0, buf.Length)) > 0) { _moved(n); WaitForRoom(); SendToPhone(buf, 0, n); }
                        break;
                    }
                    Buffer.BlockCopy(buf, pos, buf, 0, len - pos);
                    len -= pos;
                    if (len == buf.Length) Array.Resize(ref buf, buf.Length * 2); // a packet bigger than the buffer
                }
                Queue(null); // the phone's input ends after what is queued
            }
            catch { try { _net.Dispose(); } catch { } }
        }

        private void FromClient(byte[] p)
        {
            if (TraceErrors && p.Length >= 13 && (p[4] == 3 || p[4] == 7 || p[4] == 14 || p[4] == 17 || p[4] == 11))
            {
                // What Windows asks about paths, and where the answer came from (phone answers are logged in FromPhone).
                lock (_errAsked) _errAsked[(uint)BE32(p, 5)] = (p[4], Str(p, 9));
                Log.Write("asked " + p[4] + " " + Str(p, 9) + " id " + (uint)BE32(p, 5));
            }
            if (_folders.FromClient(p, SendToClient)) return; // a listing or a file's details, from the kept listing
            if (TraceAll && p.Length >= 13 && p[4] == FxpRead)
            {
                int hl = BE32(p, 9);
                if (13 + hl + 12 <= p.Length)
                {
                    var rh = Str(p, 9);
                    string rp;
                    lock (_gate) { if (!_readOnly.TryGetValue(rh, out rp) && _lazy.TryGetValue(rh, out var lz)) rp = lz.Path; }
                    Log.Write("sshfs: read " + rh.Replace("\u0001", "~") + " id " + (uint)BE32(p, 5) + " at " + BE64(p, 13 + hl) + " len " + BE32(p, 13 + hl + 8) + " " + rp);
                }
            }
            if (TraceAll && p.Length >= 9 && p[4] != 5 && p[4] != 6)
                Log.Write("sshfs: type " + p[4] + " id " + (uint)BE32(p, 5) + (p.Length >= 13 ? " " + Str(p, 9, 120).Replace("\u0001", "~") : "")
                    + (p[4] == FxpOpen && p.Length >= 17 ? " flags " + BE32(p, 13 + BE32(p, 9)).ToString("x") : ""));
            byte type = p[4];
            if ((type == FxpRead || type == FxpFstat || type == FxpClose) && p.Length >= 13)
            {
                var h = Str(p, 9);
                if (h.StartsWith(LazyPrefix)) { FromClientLazy(h, p, type); return; }
            }
            if ((type == FxpLstat || type == FxpStat) && p.Length >= 13)
            {
                var path = Str(p, 9);
                byte[] known = null;
                lock (_gate)
                {
                    // A file being written from here: its details are the ones kept as it is written.
                    foreach (var kv in _writeHandles)
                        if (kv.Value == path && _wattrs.TryGetValue(kv.Key, out known)) break;
                    if (known == null && type == FxpLstat && (_writeOpening.Values.Any(w => w.path == path) || _writeHandles.ContainsValue(path)))
                        _statAsked[(uint)BE32(p, 5)] = path;
                }
                if (known != null) { SendToClient(SftpFolders.AttrsReplyFor((uint)BE32(p, 5), known)); return; }
            }
            if (type == FxpFstat && p.Length >= 13)
            {
                var h = Str(p, 9);
                byte[] known = null;
                lock (_gate)
                {
                    if (_writeHandles.ContainsKey(h))
                    {
                        if (!_wattrs.TryGetValue(h, out known)) _fstatAsked[(uint)BE32(p, 5)] = h;
                    }
                }
                if (known != null) { SendToClient(SftpFolders.AttrsReplyFor((uint)BE32(p, 5), known)); return; }
            }
            if (type == FxpRead && p.Length >= 4 + 1 + 4 + 4)
            {
                int hlen = BE32(p, 9);
                if (hlen >= 0 && 13 + hlen + 12 <= p.Length)
                {
                    var handle = Encoding.GetEncoding(28591).GetString(p, 13, hlen);
                    long off = BE64(p, 13 + hlen);
                    int want = BE32(p, 13 + hlen + 8);
                    string path;
                    lock (_gate) _readOnly.TryGetValue(handle, out path);
                    if (FromContent(path, p, off, want)) return; // read before, through any handle (SftpFolders)
                    if (Read(p, handle, off, want)) return; // answered, or waiting for a piece on its way
                }
                SendToPhone(p, 0, p.Length);
                return;
            }
            if (type == FxpOpen && ReadOnlyOpen(p))
            {
                var path = Str(p, 9);
                uint id = (uint)BE32(p, 5);
                string reuse = null;
                lock (_gate)
                {
                    if (_changing.Count == 0 && _kept.TryGetValue(path, out var k))
                    {
                        _kept.Remove(path);
                        _readOnly[k.handle] = path;
                        reuse = k.handle;
                    }
                    // (Also while something else changes: the listing is current, and a file being
                    // written from here has no details there.)
                    else if (_folders.FileAttrs(path) != null)
                    {
                        reuse = LazyPrefix + (++_nextLazy);
                        _lazy[reuse] = new Lazy { Path = path, Open = p };
                    }
                    else _opening[id] = path;
                }
                if (reuse != null) { SendToClient(HandleAnswer(id, reuse)); return; }
                SendToPhone(p, 0, p.Length);
                return;
            }
            if (type == FxpClose && p.Length >= 13)
            {
                int hlen = BE32(p, 9);
                if (hlen >= 0 && 13 + hlen <= p.Length)
                {
                    var handle = Encoding.GetEncoding(28591).GetString(p, 13, hlen);
                    bool keep = false;
                    lock (_gate)
                    {
                        if (_readOnly.TryGetValue(handle, out var path))
                        {
                            _readOnly.Remove(handle);
                            if (_changing.Count == 0 && !_kept.ContainsKey(path) && _kept.Count < MaxKeptOpen)
                            {
                                _kept[path] = (handle, Environment.TickCount);
                                keep = true;
                            }
                        }
                        if (!keep && _files.TryGetValue(handle, out var f)) { Drop(f); _files.Remove(handle); }
                        // A file written: its folder's listing has its size before the end.
                        if (_writeHandles.TryGetValue(handle, out var written))
                        {
                            _writeHandles.Remove(handle);
                            _wattrs.TryGetValue(handle, out var final);
                            _wattrs.Remove(handle);
                            _wrote.Remove(handle);
                            // Its folder's listing gets the file as written (Windows looks right
                            // after, without waiting for the close); else the folder is read again.
                            if (_modified.Remove(handle))
                            {
                                if (final != null) _folders.WrittenFromPc(written, final);
                                else _folders.ChangedFromPc(new[] { written });
                            }
                        }
                    }
                    if (keep) { SendToClient(OkAnswer((uint)BE32(p, 5))); return; }
                }
            }
            else if (!(type == FxpLstat || type == FxpFstat || type == FxpOpendir || type == FxpReaddir || type == FxpRealpath
                       || type == FxpStat || type == FxpReadlink || type == 1 /* init */ || (type == FxpOpen && ReadOnlyOpen(p))
                       || (type == FxpExtended && ReadOnlyExtension(p))))
            {
                // Anything that may change a file: nothing read ahead is used after it.
                byte[] early = null, aliasAnnounce = null;
                lock (_gate)
                {
                    // Setting only a file's times (the last step of a copy) is answered at once and
                    // sent on with an id of ours: its answer is not waited for. A time the phone
                    // could not set is not worth a round trip per file.
                    // A file deleted is answered at once too, as on a local disk: Explorer deletes one
                    // file after another. Should the phone refuse, the file is still there (nothing
                    // is lost), and its folder is read again, so it shows up again.
                    if (((type == 9 || type == 10) && TimesOnly(p)) || (type == 10 && SizeAndTimesOnly(p) && _writeHandles.ContainsKey(Str(p, 9)))
                        || type == 13)
                    {
                        early = OkAnswer((uint)BE32(p, 5));
                        p = (byte[])p.Clone();
                        PutBE32(p, 5, (int)NewId());
                    }
                    if (p.Length >= 9) _changing.Add((uint)BE32(p, 5));
                    foreach (var f in _files.Values) Drop(f);
                    bool modifies = type != FxpOpen || OpenModifies(p);
                    if (type == FxpOpen && p.Length >= 9)
                    {
                        if (Aliasable(p, _folders))
                        {
                            // Answered at once with a handle of ours; the phone puts its own in
                            // its place (alias.go), so the writes need not wait for the open.
                            uint oid = (uint)BE32(p, 5);
                            var alias = AliasPrefix + (++_nextAlias);
                            var path = Str(p, 9);
                            _aliasOpen.Add(oid);
                            _writeHandles[alias] = path;
                            if (modifies) _modified.Add(alias);
                            if (OpenEmpties(p)) _wattrs[alias] = Attrs.Empty(DateTimeOffset.UtcNow.ToUnixTimeSeconds()); // emptied, or new (exclusive)
                            early = HandleAnswer(oid, alias);
                            aliasAnnounce = AliasRequest(alias, oid);
                        }
                        else _writeOpening[(uint)BE32(p, 5)] = (Str(p, 9), modifies);
                    }
                    if ((type == 6 || type == 10) && p.Length >= 13) _modified.Add(Str(p, 9));
                    if ((type == 6 || type == 10) && p.Length >= 13) _wrote.Add(Str(p, 9));
                    if (type == 9 && p.Length >= 13)
                        foreach (var kv in _writeHandles) if (kv.Value == Str(p, 9)) _wrote.Add(kv.Key);
                    KeepAttrs(p, type);
                    // A delete: its folder's listing is changed once the phone says it is done (not read again).
                    if (type == 13 && p.Length >= 13)
                    {
                        // Taken out of its folder's listing now (it is answered at once, above).
                        _removing[(uint)BE32(p, 5)] = Str(p, 9);
                        _folders.RemovedFromPc(Str(p, 9));
                    }
                    // An open that neither creates nor empties the file changes nothing yet (Explorer
                    // opens each file it moves this way): its folder stays until something is written.
                    // A file being written keeps its folder's listing (patched when it is closed).
                    else if (modifies && (type == FxpOpen || type == 6 || type == 9 || type == 10) && Touched(p, type) is IList<string> w)
                        _folders.WritingFromPc(w);
                    else if (modifies) _folders.ChangedFromPc(Touched(p, type));
                    // Files kept open could be the ones changing: closed for real first.
                    foreach (var k in _kept.Values) { _files.Remove(k.handle); SendToPhone(CloseRequest(NewId(), k.handle)); }
                    _kept.Clear();
                }
                if (early != null)
                {
                    if (aliasAnnounce != null) SendToPhone(aliasAnnounce);
                    SendToPhone(p, 0, p.Length);
                    SendToClient(early);
                    return;
                }
            }
            SendToPhone(p, 0, p.Length);
        }

        private const string AliasPrefix = "\u0001W";
        private int _nextAlias;
        private readonly HashSet<uint> _aliasOpen = new HashSet<uint>();

        /// <summary>
        /// An open for writing that creates the file: answered at once with an alias. A failure
        /// (no room, no right, the name taken) comes back on the first write, which waits for the
        /// phone as always.
        /// </summary>
        private static bool Aliasable(byte[] p, SftpFolders folders)
        {
            if (p.Length < 13) return false;
            int nlen = BE32(p, 9);
            if (nlen < 0 || 13 + nlen + 4 > p.Length) return false;
            int fl = BE32(p, 13 + nlen);
            if ((fl & 0x08) == 0 || (fl & 0x02) == 0) return false;
            // Exclusive (how Windows creates every new file): only when the folder's listing says
            // the name is free. Should the phone have one by then, the open fails there and the
            // first write reports it: nothing is overwritten.
            return (fl & 0x20) == 0 || folders.KnownAbsent(Str(p, 9));
        }

        /// <summary>An open that empties the file (truncate) or makes a new one (exclusive): its details are known, size 0.</summary>
        private static bool OpenEmpties(byte[] p)
        {
            int nlen = BE32(p, 9);
            return (BE32(p, 13 + nlen) & (0x10 | 0x20)) != 0;
        }

        /// <summary>The packet announcing an alias to the phone (alias.go): type 250, alias, open id.</summary>
        private static byte[] AliasRequest(string alias, uint openId)
        {
            var a = Encoding.GetEncoding(28591).GetBytes(alias);
            var p = new byte[4 + 1 + 4 + a.Length + 4];
            PutBE32(p, 0, p.Length - 4);
            p[4] = 250;
            PutBE32(p, 5, a.Length);
            Buffer.BlockCopy(a, 0, p, 9, a.Length);
            PutBE32(p, 9 + a.Length, (int)openId);
            return p;
        }

        /// <summary>An FSETSTAT setting only the size (and maybe the times): what Windows does before copying into a file.</summary>
        private static bool SizeAndTimesOnly(byte[] p)
        {
            int o = AttrsAt(p);
            if (o < 0) return false;
            int fl = BE32(p, o);
            return (fl & 0x1) != 0 && (fl & ~0x9) == 0;
        }

        /// <summary>An OPEN that creates or empties the file (or may: create or truncate flag).</summary>
        private static bool OpenModifies(byte[] p)
        {
            if (p.Length < 13) return true;
            int nlen = BE32(p, 9);
            if (nlen < 0 || 13 + nlen + 4 > p.Length) return true;
            return (BE32(p, 13 + nlen) & (0x08 | 0x10)) != 0;
        }

        /// <summary>Where a SETSTAT (path) or FSETSTAT (handle) packet's attributes start, or -1.</summary>
        private static int AttrsAt(byte[] p)
        {
            if (p.Length < 13) return -1;
            int o = 13 + BE32(p, 9);
            return o >= 13 && o + 4 <= p.Length ? o : -1;
        }

        /// <summary>A SETSTAT or FSETSTAT that sets only the access and modification times.</summary>
        private static bool TimesOnly(byte[] p)
        {
            int o = AttrsAt(p);
            return o > 0 && BE32(p, o) == 0x8 && o + 12 <= p.Length;
        }

        /// <summary>Keeps the details of files open for writing current with what sshfs sends. Under _gate.</summary>
        private void KeepAttrs(byte[] p, byte type)
        {
            try
            {
                if (type == 6 && p.Length >= 13) // write: the size grows to its end, the time is now
                {
                    var h = Str(p, 9);
                    if (!_wattrs.TryGetValue(h, out var a)) return;
                    int o = 13 + BE32(p, 9);
                    long end = BE64(p, o) + (uint)BE32(p, o + 8);
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    _wattrs[h] = Attrs.Change(a, sz => Math.Max(sz, end), now, now);
                }
                else if (type == 10 || type == 9)
                {
                    int o = AttrsAt(p);
                    if (o < 0) return;
                    uint flags = (uint)BE32(p, o);
                    int q = o + 4;
                    long? size = null; long? at = null, mt = null;
                    if ((flags & 0x1) != 0) { size = BE64(p, q); q += 8; }
                    if ((flags & 0x2) != 0) q += 8;
                    if ((flags & 0x4) != 0) q += 4;
                    if ((flags & 0x8) != 0) { at = (uint)BE32(p, q); mt = (uint)BE32(p, q + 4); }
                    var key = Str(p, 9);
                    foreach (var h in new List<string>(_wattrs.Keys))
                    {
                        if (type == 10 ? h != key : _writeHandles[h] != key) continue;
                        _wattrs[h] = Attrs.Change(_wattrs[h], sz => size ?? sz, at, mt);
                    }
                }
            }
            catch (IndexOutOfRangeException) { }
        }

        /// <summary>The paths a changing request touches, or null when not known (then every listing goes). Under _gate.</summary>
        private IList<string> Touched(byte[] p, byte type)
        {
            try
            {
                switch (type)
                {
                    case FxpOpen:
                    case 9:  // setstat
                    case 13: // remove
                    case 14: // mkdir
                    case 15: // rmdir
                        return new[] { Str(p, 9) };
                    case 18: // rename
                    case 20: // symlink
                    {
                        int next = 9 + 4 + BE32(p, 9);
                        return new[] { Str(p, 9), Str(p, next) };
                    }
                    case 6:  // write
                    case 10: // fsetstat
                        return _writeHandles.TryGetValue(Str(p, 9), out var path) ? new[] { path } : null;
                    case FxpExtended:
                    {
                        var name = Str(p, 9);
                        int o = 9 + 4 + BE32(p, 9);
                        if (name == "posix-rename@openssh.com" || name == "hardlink@openssh.com")
                            return new[] { Str(p, o), Str(p, o + 4 + BE32(p, o)) };
                        if (name == "fsync@openssh.com")
                            return _writeHandles.TryGetValue(Str(p, o), out var synced) ? new[] { synced } : null;
                        return null;
                    }
                }
            }
            catch (IndexOutOfRangeException) { }
            return null;
        }

        /// <summary>A request on a handle of ours (Lazy): answered here, or passed on once the phone opened the file.</summary>
        private void FromClientLazy(string h, byte[] p, byte type)
        {
            uint id = (uint)BE32(p, 5);
            Lazy z;
            lock (_gate) _lazy.TryGetValue(h, out z);
            if (z == null) { SendToClient(StatusAnswer(id, 4)); return; } // not ours (any more): failure
            if (type == FxpFstat)
            {
                var attrs = _folders.FileAttrs(z.Path);
                if (attrs != null) { SendToClient(SftpFolders.AttrsReplyFor(id, attrs)); return; }
            }
            if (type == FxpClose)
            {
                string real;
                lock (_gate)
                {
                    _lazy.Remove(h);
                    real = z.Real;
                    if (real == null) z.Closed = true; // an open on its way is closed when it arrives
                }
                if (real == null) SendToClient(OkAnswer(id));
                else FromClient(WithHandle(p, real));
                return;
            }
            if (type == FxpRead && ReadFromHead(h, z, p)) return;
            if (type == FxpRead && p.Length >= 13)
            {
                int hl = BE32(p, 9);
                if (13 + hl + 12 <= p.Length && FromContent(z.Path, p, BE64(p, 13 + hl), BE32(p, 13 + hl + 8))) return;
            }
            byte[] send = null;
            string ready = null;
            lock (_gate)
            {
                if (z.Failed != null) { SendToClient(WithId(z.Failed, (int)id)); return; }
                if (z.Real != null) ready = z.Real;
                else
                {
                    z.Queue.Add(p);
                    if (!z.Opening)
                    {
                        z.Opening = true;
                        var oid = NewId();
                        _lazyOpening[oid] = z;
                        send = (byte[])z.Open.Clone();
                        PutBE32(send, 5, (int)oid);
                    }
                }
            }
            if (send != null) SendToPhone(send);
            if (ready != null) FromClient(WithHandle(p, ready));
        }

        /// <summary>The phone opened (or failed to open) a file for a handle of ours: what waited for it goes on.</summary>
        private void Opened(Lazy z, byte[] buf, int pos, int n)
        {
            byte type = buf[pos + 4];
            List<byte[]> queue;
            bool closed;
            lock (_gate)
            {
                queue = z.Queue;
                z.Queue = new List<byte[]>();
                closed = z.Closed;
                if (type == FxpHandle)
                {
                    z.Real = Str(buf, pos + 9, n - 9);
                    _readOnly[z.Real] = z.Path;
                }
                else
                {
                    z.Failed = new byte[n];
                    Buffer.BlockCopy(buf, pos, z.Failed, 0, n);
                }
            }
            if (type != FxpHandle)
            {
                foreach (var q in queue) SendToClient(WithId(z.Failed, BE32(q, 5)));
                return;
            }
            // Not on this thread, which reads the phone's answers: see Soon.
            var real = z.Real;
            Soon(() =>
            {
                foreach (var q in queue) FromClient(WithHandle(q, real));
                if (closed) CloseOurs(real);
            });
        }

        /// <summary>Closes a handle sshfs no longer holds (kept open a while, like a close from sshfs).</summary>
        private void CloseOurs(string real)
        {
            lock (_gate)
            {
                if (_readOnly.TryGetValue(real, out var path))
                {
                    _readOnly.Remove(real);
                    if (_changing.Count == 0 && !_kept.ContainsKey(path) && _kept.Count < MaxKeptOpen)
                    {
                        _kept[path] = (real, Environment.TickCount);
                        return;
                    }
                }
                if (_files.TryGetValue(real, out var f)) { Drop(f); _files.Remove(real); }
                SendToPhone(CloseRequest(NewId(), real));
            }
        }

        /// <summary>The same request on another handle: type, id, handle, then the rest unchanged.</summary>
        private static byte[] WithHandle(byte[] p, string handle)
        {
            int oldLen = BE32(p, 9);
            var h = Encoding.GetEncoding(28591).GetBytes(handle);
            int rest = p.Length - (13 + oldLen);
            var q = new byte[13 + h.Length + rest];
            PutBE32(q, 0, q.Length - 4);
            q[4] = p[4];
            Buffer.BlockCopy(p, 5, q, 5, 4);
            PutBE32(q, 9, h.Length);
            Buffer.BlockCopy(h, 0, q, 13, h.Length);
            Buffer.BlockCopy(p, 13 + oldLen, q, 13 + h.Length, rest);
            return q;
        }

        private static byte[] StatusAnswer(uint id, int code)
        {
            var p = OkAnswer(id);
            PutBE32(p, 9, code);
            return p;
        }

        /// <summary>An extension request that only asks (free space, asked often by Windows).</summary>
        private static bool ReadOnlyExtension(byte[] p)
        {
            var name = Str(p, 9);
            return name == "statvfs@openssh.com" || name == "fstatvfs@openssh.com" || name == "limits@openssh.com";
        }

        /// <summary>An OPEN that cannot change the file (no write, append, create or truncate flag).</summary>
        private static bool ReadOnlyOpen(byte[] p)
        {
            if (p.Length < 13) return false;
            int nlen = BE32(p, 9);
            if (nlen < 0 || 13 + nlen + 4 > p.Length) return false;
            int pflags = BE32(p, 13 + nlen);
            return (pflags & (0x02 | 0x04 | 0x08 | 0x10)) == 0;
        }

        /// <summary>A read from sshfs: true if answered here (or set to be once the piece arrives).</summary>
        private bool Read(byte[] request, string handle, long off, int want)
        {
            var ahead = new List<byte[]>();
            bool served = false;
            byte[] answer = null;
            lock (_gate)
            {
                if (!_files.TryGetValue(handle, out var f)) _files[handle] = f = new FileState();
                if (want == Piece && f.Chunks.TryGetValue(off, out var c) && unchecked(Environment.TickCount - c.Asked) < FreshMs)
                {
                    served = true;
                    if (c.Answer != null) answer = c.Answer; // kept: the same piece is often read again
                    else (c.Waiting ?? (c.Waiting = new List<byte[]>())).Add(request);
                }
                // Follows on from the last read: widen the window; a jump starts it again.
                if (off == f.Next) f.Window = Math.Min(f.Window * 2, MaxWindow);
                else if (f.Next >= 0) f.Window = FirstWindow;
                f.Next = off + want;
                // Pieces too old to be used are let go.
                if (f.Chunks.Count > 0)
                    foreach (var k in new List<long>(f.Chunks.Keys))
                    {
                        var x = f.Chunks[k];
                        if (x.Answer != null && unchecked(Environment.TickCount - x.Asked) >= FreshMs) { _cached -= x.Answer.Length; f.Chunks.Remove(k); }
                    }
                if (want == Piece && _cached < MaxCached && _changing.Count == 0)
                    for (long o = off + want; o < off + want + f.Window; o += Piece)
                    {
                        if (f.Chunks.ContainsKey(o)) continue;
                        var id = NewId();
                        var chunk = new Chunk { Id = id, Asked = Environment.TickCount };
                        f.Chunks[o] = chunk;
                        _ours[id] = (f, o, chunk);
                        ahead.Add(ReadRequest(id, handle, o, Piece));
                    }
            }
            if (answer != null) SendToClient(WithId(answer, BE32(request, 5)));
            if (ahead.Count > 0)
            {
                var all = new byte[ahead.Sum(a => a.Length)];
                int o = 0;
                foreach (var a in ahead) { Buffer.BlockCopy(a, 0, all, o, a.Length); o += a.Length; }
                if (!served) SendToPhone(Concat(request, all), 0, request.Length + all.Length);
                else SendToPhone(all, 0, all.Length);
                return true;
            }
            return served;
        }

        /// <summary>Forgets what was read ahead for a file; requests waiting on a piece go to the phone. Under _gate.</summary>
        private void Drop(FileState f)
        {
            foreach (var c in f.Chunks.Values)
            {
                if (c.Answer != null) _cached -= c.Answer.Length;
                else
                {
                    _ours.Remove(c.Id); // its answer, when it comes, is thrown away
                    // Sent later, off the lock: Drop also runs on the thread reading the phone's answers (see Soon).
                    if (c.Waiting != null) { var ws = c.Waiting; Soon(() => { foreach (var w in ws) SendToPhone(w, 0, w.Length); }); }
                }
            }
            f.Chunks.Clear();
            f.Next = -1;
            f.Window = FirstWindow;
        }

        // ------------------------------------------------------------ phone to sshfs

        private void Down()
        {
            var buf = new byte[1 << 17];
            int len = 0;
            foreach (var (data, n) in AdbShell.ReadOutput(_net))
            {
                _moved(n);
                _lastFromPhone = Environment.TickCount;
                if (_raw && len == 0) { SendToClient(data, 0, n); continue; }
                if (len + n > buf.Length) Array.Resize(ref buf, Math.Max(buf.Length * 2, len + n));
                Buffer.BlockCopy(data, 0, buf, len, n);
                len += n;
                int pos = 0;
                while (len - pos >= 4)
                {
                    int plen = BE32(buf, pos);
                    if (plen < 1 || plen > MaxPacket) { _raw = true; break; }
                    if (len - pos < 4 + plen) break;
                    FromPhone(buf, pos, 4 + plen);
                    pos += 4 + plen;
                }
                if (_raw) { SendToClient(buf, pos, len - pos); len = 0; continue; }
                Buffer.BlockCopy(buf, pos, buf, 0, len - pos);
                len -= pos;
            }
            try { _client.Close(); } catch { }
        }

        private void FromPhone(byte[] buf, int pos, int n)
        {
            if (buf[pos + 4] == TypePing) return; // the phone's answer to Watchdog's question
            if (TraceAll && n >= 9) Log.Write("phone: type " + buf[pos + 4] + " id " + (uint)BE32(buf, pos + 5));
            if (TraceErrors && n >= 13)
            {
                (byte t, string p) asked;
                bool had;
                lock (_errAsked) { had = _errAsked.TryGetValue((uint)BE32(buf, pos + 5), out asked); _errAsked.Remove((uint)BE32(buf, pos + 5)); }
                if (had) Log.Write("answer to " + asked.t + " " + asked.p + ": type " + buf[pos + 4] + (buf[pos + 4] == FxpStatus ? " status " + BE32(buf, pos + 9) : ""));
            }
            if (_folders.FromPhone(buf, pos, n)) return; // a listing page asked for ahead
            byte type = buf[pos + 4];
            if (n >= 9 && type != 2 /* version */)
            {
                uint rid = (uint)BE32(buf, pos + 5);
                lock (_gate)
                {
                    if (_changing.Remove(rid)) foreach (var f in _files.Values) Drop(f);
                    if (_removing.TryGetValue(rid, out var rpath))
                    {
                        _removing.Remove(rid);
                        if (!(type == FxpStatus && n >= 13 && BE32(buf, pos + 9) == 0))
                        {
                            Log.Write("the phone did not delete " + rpath + ": its folder is read again");
                            _folders.ChangedFromPc(new[] { rpath });
                        }
                    }
                    if (_aliasOpen.Remove(rid)) return; // answered already (alias); a failure reaches the requests that follow
                    if (_writeOpening.TryGetValue(rid, out var wopen))
                    {
                        _writeOpening.Remove(rid);
                        if (type == FxpHandle)
                        {
                            var wh = Str(buf, pos + 9, n - 9);
                            _writeHandles[wh] = wopen.path;
                            if (wopen.modifies) _modified.Add(wh);
                        }
                    }
                    if (_statAsked.TryGetValue(rid, out var spath))
                    {
                        // Asked right after the open, before any write: the new file's details.
                        _statAsked.Remove(rid);
                        if (type == FxpAttrs)
                            foreach (var kv in _writeHandles)
                                if (kv.Value == spath && !_wattrs.ContainsKey(kv.Key) && !_wrote.Contains(kv.Key))
                                {
                                    var a = new byte[n - 9];
                                    Buffer.BlockCopy(buf, pos + 9, a, 0, a.Length);
                                    _wattrs[kv.Key] = a;
                                }
                    }
                    if (_fstatAsked.TryGetValue(rid, out var fh))
                    {
                        _fstatAsked.Remove(rid);
                        // Only before anything was sent that changes the file: the phone runs writes
                        // alongside other requests, so a later answer could miss some on their way.
                        if (type == FxpAttrs && _writeHandles.ContainsKey(fh) && !_wrote.Contains(fh))
                        {
                            var a = new byte[n - 9];
                            Buffer.BlockCopy(buf, pos + 9, a, 0, a.Length);
                            _wattrs[fh] = a;
                        }
                    }
                }
            }
            if ((type == FxpHandle || type == FxpStatus) && n >= 9)
            {
                Lazy z;
                lock (_gate)
                {
                    uint oid = (uint)BE32(buf, pos + 5);
                    if (_lazyOpening.TryGetValue(oid, out z)) _lazyOpening.Remove(oid);
                }
                if (z != null) { Opened(z, buf, pos, n); return; }
            }
            if ((type == FxpData || type == FxpStatus) && n >= 9)
            {
                uint id = (uint)BE32(buf, pos + 5);
                if ((id & 0x80000000) != 0)
                {
                    List<byte[]> waiting = null;
                    byte[] answer = null;
                    lock (_gate)
                    {
                        if (!_ours.TryGetValue(id, out var x)) return; // dropped meanwhile
                        _ours.Remove(id);
                        answer = new byte[n];
                        Buffer.BlockCopy(buf, pos, answer, 0, n);
                        if (x.c.Waiting != null && x.c.Waiting.Count > 0) { waiting = x.c.Waiting; x.c.Waiting = null; }
                        x.c.Answer = answer;
                        _cached += n;
                    }
                    if (waiting != null) foreach (var w in waiting) SendToClient(WithId(answer, BE32(w, 5)));
                    return;
                }
            }
            if (n >= 9 && (type == FxpHandle || type == FxpStatus))
            {
                uint id = (uint)BE32(buf, pos + 5);
                lock (_gate)
                    if (_opening.TryGetValue(id, out var path))
                    {
                        _opening.Remove(id);
                        if (type == FxpHandle) _readOnly[Str(buf, pos + 9, n - 9)] = path;
                    }
            }
            SendToClient(buf, pos, n);
        }

        /// <summary>Closes for real, on the phone, the files sshfs closed a while ago.</summary>
        private void CloseKept()
        {
            while (!_ended)
            {
                Thread.Sleep(1000);
                Watchdog();
                lock (_gate)
                {
                    if (_kept.Count == 0) continue;
                    foreach (var path in new List<string>(_kept.Keys))
                    {
                        var k = _kept[path];
                        if (unchecked(Environment.TickCount - k.at) < KeepOpenMs) continue;
                        _kept.Remove(path);
                        if (_files.TryGetValue(k.handle, out var f)) { Drop(f); _files.Remove(k.handle); }
                        try { SendToPhone(CloseRequest(NewId(), k.handle)); } catch { return; }
                    }
                }
            }
        }

        // ------------------------------------------------------------ plumbing

        /// <summary>An id for a request of ours (high bit set: sshfs counts up from 1). Under _gate.</summary>
        private uint NewId()
        {
            var id = _nextId++;
            if (_nextId == 0) _nextId = 0x80000000;
            return id;
        }

        /// <summary>The SFTP string at <paramref name="o"/> (length, then bytes), one char per byte.</summary>
        private static string Str(byte[] b, int o, int max = int.MaxValue)
        {
            int len = BE32(b, o);
            if (len < 0 || o + 4 + len > b.Length || 4 + len > max) return "";
            return Encoding.GetEncoding(28591).GetString(b, o + 4, len);
        }

        private static byte[] HandleAnswer(uint id, string handle)
        {
            var h = Encoding.GetEncoding(28591).GetBytes(handle);
            var p = new byte[4 + 1 + 4 + 4 + h.Length];
            PutBE32(p, 0, p.Length - 4);
            p[4] = FxpHandle;
            PutBE32(p, 5, (int)id);
            PutBE32(p, 9, h.Length);
            Buffer.BlockCopy(h, 0, p, 13, h.Length);
            return p;
        }

        /// <summary>SSH_FXP_STATUS, SSH_FX_OK, empty message and language.</summary>
        private static byte[] OkAnswer(uint id)
        {
            var p = new byte[4 + 17];
            PutBE32(p, 0, 17);
            p[4] = FxpStatus;
            PutBE32(p, 5, (int)id);
            return p;
        }

        private static byte[] CloseRequest(uint id, string handle)
        {
            var h = Encoding.GetEncoding(28591).GetBytes(handle);
            var p = new byte[4 + 1 + 4 + 4 + h.Length];
            PutBE32(p, 0, p.Length - 4);
            p[4] = FxpClose;
            PutBE32(p, 5, (int)id);
            PutBE32(p, 9, h.Length);
            Buffer.BlockCopy(h, 0, p, 13, h.Length);
            return p;
        }

        private void SendToPhone(byte[] p) => SendToPhone(p, 0, p.Length);

        private void SendToClient(byte[] p) => SendToClient(p, 0, p.Length);

        private void SendToClient(byte[] b, int off, int n)
        {
            if (n >= 13 && (b[off + 4] == FxpData || b[off + 4] == FxpStatus)) Answered(b, off, n);
            lock (_toClient) { _client.Write(b, off, n); _client.Flush(); }
        }

        // ------------------------------------------------------------ file content kept across opens

        /// <summary>Reads of sshfs's that the phone is to answer: id, (file, offset, length, generation).</summary>
        private readonly Dictionary<uint, (string path, long off, int len, int gen)> _readAsked = new Dictionary<uint, (string, long, int, int)>();
        private readonly object _askLock = new object();

        /// <summary>
        /// A read answered from what the phone sent before for the same file, through any handle
        /// (Windows opens a photo many times to show its details and thumbnail). Else noted, so
        /// that the phone's answer is kept. True if answered.
        /// </summary>
        private bool FromContent(string path, byte[] p, long off, int want)
        {
            if (path == null) return false;
            uint id = (uint)BE32(p, 5);
            var answer = _folders.ContentRead(path, off, want, id);
            if (answer != null) { SendToClient(answer); return true; }
            if (want > 0 && want <= 2 * SftpFolders.Block)
                lock (_askLock) _readAsked[id] = (path, off, want, _folders.Generation);
            return false;
        }

        /// <summary>An answer to sshfs: the phone's bytes for a read noted by FromContent are kept.</summary>
        private void Answered(byte[] b, int off, int n)
        {
            uint id = (uint)BE32(b, off + 5);
            (string path, long at, int len, int gen) ask;
            lock (_askLock)
            {
                if (_readAsked.Count == 0 || !_readAsked.TryGetValue(id, out ask)) return;
                _readAsked.Remove(id);
            }
            if (b[off + 4] != FxpData) return;
            int dlen = BE32(b, off + 9);
            if (dlen < 0 || dlen > ask.len || 13 + dlen > n) return;
            _folders.ContentKeep(ask.path, ask.at, b, off + 13, dlen, ask.gen);
            var attrs = _folders.FileAttrs(ask.path);
            if (attrs != null) Learn(ask.path, ask.at, SizeOf(attrs)); // for files of that kind (SftpHeads)
        }

        /// <summary>
        /// Queues bytes for the phone; one thread writes them, in order. A sender never waits for
        /// the phone, whatever lock it holds: the phone reads more only once its answers are read,
        /// and the thread reading them takes those locks too. Only sshfs's own requests wait
        /// (WaitForRoom, in Up, holding no lock) while too much is queued, as with a big copy.
        /// </summary>
        private void SendToPhone(byte[] b, int off, int n)
        {
            if (Trace) Count(b, off, n);
            var copy = new byte[n];
            Buffer.BlockCopy(b, off, copy, 0, n);
            Queue(copy);
        }

        private void Queue(byte[] data)
        {
            lock (_outGate)
            {
                if (_out == null)
                {
                    _out = new System.Collections.Concurrent.BlockingCollection<(int due, byte[] data)>();
                    new Thread(Writer) { IsBackground = true, Name = "sftp to phone, writer" }.Start();
                }
                if (data != null) _outBytes += data.Length;
                // Test copies only (PHONESTICK_TEST_DELAY_MS): everything waits that long first, like
                // a phone whose Wi-Fi dozes. Times then count round trips.
                if (!_out.IsAddingCompleted) _out.Add((Environment.TickCount + AppInfo.TestDelayMs, data));
            }
        }

        private void Writer()
        {
            try
            {
                foreach (var (due, data) in _out.GetConsumingEnumerable())
                {
                    if (AppInfo.TestDelayMs > 0) { int wait = unchecked(due - Environment.TickCount); if (wait > 0) Thread.Sleep(wait); }
                    if (data == null) { lock (_toPhone) AdbShell.CloseInput(_net); continue; } // sshfs is done
                    lock (_toPhone) AdbShell.Write(_net, data, 0, data.Length);
                    _lastToPhone = Environment.TickCount;
                    lock (_outGate) { _outBytes -= data.Length; Monitor.PulseAll(_outGate); }
                }
            }
            catch { try { _net.Dispose(); } catch { } lock (_outGate) { _outBytes = 0; Monitor.PulseAll(_outGate); } }
        }

        /// <summary>sshfs's requests wait here while more than MaxQueued bytes are on their way. Holds no lock.</summary>
        private void WaitForRoom()
        {
            lock (_outGate) while (_outBytes > MaxQueued && !_ended) Monitor.Wait(_outGate, 1000);
        }

        private const long MaxQueued = 4 << 20;

        // ------------------------------------------------------------ a link that stalls
        //
        // Wi-Fi can stop carrying the link without ending it (the connection stays open, nothing
        // comes): sshfs would then wait for ever, and the drive hang. While an answer is awaited
        // and nothing came from the phone for PingAfterMs, a ping goes out, which the phone
        // answers at once, past everything else (alias.go). Nothing for DeadAfterMs: the link is
        // closed, the drive ends, and Phonestick connects again by itself.
        private const byte TypePing = 251;
        private const int PingAfterMs = 5000, DeadAfterMs = 20000;
        private volatile int _lastFromPhone = Environment.TickCount, _lastToPhone = Environment.TickCount;
        private int _pingedAt;
        private bool _pinged;

        private void Watchdog()
        {
            int now = Environment.TickCount;
            int quiet = unchecked(now - _lastFromPhone);
            bool waiting = unchecked(_lastToPhone - _lastFromPhone) > 0; // sent something since the last answer
            if (!waiting || quiet < PingAfterMs) { _pinged = false; return; }
            if (!_pinged || unchecked(now - _pingedAt) >= PingAfterMs)
            {
                _pinged = true;
                _pingedAt = now;
                var p = new byte[9];
                PutBE32(p, 0, 5);
                p[4] = TypePing;
                PutBE32(p, 5, (int)NewIdLocked());
                Queue(p);
            }
            if (quiet >= DeadAfterMs)
            {
                Log.Write("the phone stopped answering for " + quiet / 1000 + " s: closing the link");
                try { _net.Dispose(); } catch { }
                // The connection to the phone itself is stuck too: dropped, so that connecting
                // again makes a new one (a Wi-Fi link; a USB link is left alone).
                var serial = _serial;
                if (serial != null && serial.Contains(":"))
                    System.Threading.Tasks.Task.Run(() => { try { Phone.Adb("disconnect " + serial, 10000); } catch { } });
            }
        }

        private uint NewIdLocked() { lock (_gate) return NewId(); }
        private System.Collections.Concurrent.BlockingCollection<(int due, byte[] data)> _out;
        private readonly object _outGate = new object();
        private long _outBytes;

        /// <summary>
        /// Work that sends to the phone, started by an answer from the phone, runs here, in order,
        /// not on the thread reading the phone's answers. That thread must never wait to send:
        /// while a big copy fills the way to the phone, the phone itself waits for its answers
        /// to be read before it reads more, and both would wait for ever.
        /// </summary>
        private void Soon(Action a)
        {
            lock (_soonGate)
            {
                if (_soon == null)
                {
                    _soon = new System.Collections.Concurrent.BlockingCollection<Action>();
                    new Thread(() =>
                    {
                        foreach (var x in _soon.GetConsumingEnumerable())
                        {
                            if (_ended) continue;
                            try { x(); } catch { }
                        }
                    }) { IsBackground = true, Name = "sftp to phone, later" }.Start();
                }
            }
            lock (_soonGate) if (!_soon.IsAddingCompleted) _soon.Add(a);
        }
        private System.Collections.Concurrent.BlockingCollection<Action> _soon;
        private readonly object _soonGate = new object();

        /// <summary>"trace" file in the settings folder: what goes to the phone is counted by kind, logged every 2 s.</summary>
        private static readonly bool Trace = System.IO.File.Exists(System.IO.Path.Combine(Config.Dir, "trace"));
        /// <summary>"trace-all" file: every request from sshfs is logged (type, id, path), to see which wait on which.</summary>
        private static readonly bool TraceAll = System.IO.File.Exists(System.IO.Path.Combine(Config.Dir, "trace-all"));
        /// <summary>"trace-paths" file: questions about paths and the phone's answers to them only (cheap).</summary>
        private static readonly bool TraceErrors = System.IO.File.Exists(System.IO.Path.Combine(Config.Dir, "trace-paths"));
        private readonly Dictionary<uint, (byte, string)> _errAsked = new Dictionary<uint, (byte, string)>();
        private readonly Dictionary<int, int> _counts = new Dictionary<int, int>();
        private int _countsAt = Environment.TickCount;
        private void Count(byte[] b, int off, int n)
        {
            lock (_counts)
            {
                int o = off;
                while (o + 5 <= off + n)
                {
                    int len = BE32(b, o);
                    if (len < 1) break;
                    int t = b[o + 4];
                    _counts[t] = _counts.TryGetValue(t, out var c) ? c + 1 : 1;
                    o += 4 + len;
                }
                if (unchecked(Environment.TickCount - _countsAt) >= 2000)
                {
                    Log.Write("to phone: " + string.Join(" ", _counts.Select(kv => kv.Key + "x" + kv.Value)));
                    _counts.Clear();
                    _countsAt = Environment.TickCount;
                }
            }
        }

        private static byte[] ReadRequest(uint id, string handle, long off, int len)
        {
            var h = Encoding.GetEncoding(28591).GetBytes(handle);
            var p = new byte[4 + 1 + 4 + 4 + h.Length + 8 + 4];
            PutBE32(p, 0, p.Length - 4);
            p[4] = FxpRead;
            PutBE32(p, 5, (int)id);
            PutBE32(p, 9, h.Length);
            Buffer.BlockCopy(h, 0, p, 13, h.Length);
            PutBE32(p, 13 + h.Length, (int)(off >> 32));
            PutBE32(p, 17 + h.Length, (int)off);
            PutBE32(p, 21 + h.Length, len);
            return p;
        }

        private static byte[] WithId(byte[] answer, int id)
        {
            var p = (byte[])answer.Clone();
            PutBE32(p, 5, id);
            return p;
        }

        private static byte[] Concat(byte[] a, byte[] b)
        {
            var r = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, r, 0, a.Length);
            Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
            return r;
        }

        private static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
        private static long BE64(byte[] b, int o) => ((long)(uint)BE32(b, o) << 32) | (uint)BE32(b, o + 4);

        private static void PutBE32(byte[] b, int o, int v)
        {
            b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
        }
    }

    /// <summary>
    /// Runs a command on the phone through the adb server's shell v2 protocol: its stdin and
    /// stdout byte for byte, stderr dropped.
    ///
    /// Why not "adb shell -T": on Windows the adb client writes stdout in text mode and turns
    /// every LF byte into CR LF, which corrupts binary data. And "adb exec-out" is binary safe
    /// but does not forward stdin.
    /// </summary>
    internal static class AdbShell
    {
        private const byte IdStdin = 0, IdStdout = 1, IdExit = 3, IdCloseStdin = 4;
        private const int MaxData = 65536;

        /// <summary>A connection to the adb server running <paramref name="command"/> on the phone.</summary>
        public static NetworkStream Open(string serial, string command)
        {
            var tcp = new TcpClient("127.0.0.1", AppInfo.AdbPort) { NoDelay = true };
            var net = tcp.GetStream();
            try
            {
                Request(net, "host:transport:" + serial);
                Request(net, "shell,v2,raw:" + command);
                return net;
            }
            catch { net.Dispose(); tcp.Close(); throw; }
        }

        /// <summary>Sends bytes to the command's stdin, in shell packets of at most 64 KB. One write per packet.</summary>
        public static void Write(NetworkStream s, byte[] b, int off, int n)
        {
            while (n > 0)
            {
                int k = Math.Min(n, MaxData);
                var p = new byte[5 + k];
                p[0] = IdStdin;
                p[1] = (byte)k; p[2] = (byte)(k >> 8); p[3] = (byte)(k >> 16); p[4] = (byte)(k >> 24);
                Buffer.BlockCopy(b, off, p, 5, k);
                s.Write(p, 0, p.Length);
                off += k;
                n -= k;
            }
        }

        public static void CloseInput(NetworkStream s) => s.Write(new byte[] { IdCloseStdin, 0, 0, 0, 0 }, 0, 5);

        /// <summary>The command's stdout, as it comes, until it exits or the link drops.</summary>
        public static IEnumerable<(byte[] data, int n)> ReadOutput(NetworkStream s)
        {
            var header = new byte[5];
            var data = new byte[MaxData];
            while (true)
            {
                bool ok;
                try { ok = ReadExact(s, header, 5); } catch { ok = false; }
                if (!ok) yield break;
                int len = BitConverter.ToInt32(header, 1);
                if (len > data.Length) data = new byte[len];
                try { ok = len == 0 || ReadExact(s, data, len); } catch { ok = false; }
                if (!ok) yield break;
                if (header[0] == IdStdout && len > 0) yield return (data, len);
                else if (header[0] == IdExit) yield break;
                // stderr (2) is dropped: it must never mix into the data stream.
            }
        }

        private static void Request(NetworkStream s, string msg)
        {
            var body = Encoding.UTF8.GetBytes(msg);
            var head = Encoding.ASCII.GetBytes(body.Length.ToString("x4"));
            s.Write(head, 0, 4);
            s.Write(body, 0, body.Length);
            var status = new byte[4];
            if (!ReadExact(s, status, 4)) throw new IOException("adb server closed the connection");
            var st = Encoding.ASCII.GetString(status);
            if (st == "OKAY") return;
            var lenBuf = new byte[4];
            string reason = "";
            if (ReadExact(s, lenBuf, 4))
            {
                int n = Convert.ToInt32(Encoding.ASCII.GetString(lenBuf), 16);
                var r = new byte[n];
                if (ReadExact(s, r, n)) reason = Encoding.UTF8.GetString(r);
            }
            throw new IOException("adb: " + st + " " + reason);
        }

        private static bool ReadExact(Stream s, byte[] buf, int n)
        {
            int off = 0;
            while (off < n)
            {
                int r = s.Read(buf, off, n - off);
                if (r <= 0) return false;
                off += r;
            }
            return true;
        }
    }
}

namespace Phonestick
{
    /// <summary>SFTP file attributes (version 3): read, changed, written back.</summary>
    internal static class Attrs
    {
        /// <summary>
        /// A copy of these attributes with the size passed through <paramref name="size"/> (when
        /// they carry one) and the times set (when given and they carry them). Extended pairs are
        /// kept as they are.
        /// </summary>
        public static byte[] Change(byte[] a, Func<long, long> size, long? atime, long? mtime)
        {
            var b = (byte[])a.Clone();
            uint flags = (uint)Get32(b, 0);
            int o = 4;
            if ((flags & 0x1) != 0) { Put64(b, o, size(Get64(b, o))); o += 8; }
            if ((flags & 0x2) != 0) o += 8;
            if ((flags & 0x4) != 0) o += 4;
            if ((flags & 0x8) != 0)
            {
                if (atime.HasValue) Put32(b, o, (int)atime.Value);
                if (mtime.HasValue) Put32(b, o + 4, (int)mtime.Value);
            }
            return b;
        }

        /// <summary>The details of a file just created empty: size 0, rw for all (as the phone shows shared storage), times now.</summary>
        public static byte[] Empty(long now)
        {
            var b = new byte[4 + 8 + 4 + 8];
            Put32(b, 0, 0x1 | 0x4 | 0x8);
            Put32(b, 12, 0x8000 | 0x1B6);
            Put32(b, 16, (int)now);
            Put32(b, 20, (int)now);
            return b;
        }

        private static int Get32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
        private static long Get64(byte[] b, int o) => ((long)(uint)Get32(b, o) << 32) | (uint)Get32(b, o + 4);
        private static void Put32(byte[] b, int o, int v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
        private static void Put64(byte[] b, int o, long v) { Put32(b, o, (int)(v >> 32)); Put32(b, o + 4, (int)v); }
    }
}
