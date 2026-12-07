using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Phonestick
{
    /// <summary>
    /// Parts of the files in a folder, fetched ahead while Explorer reads them one by one. To
    /// show thumbnails, sort photos by date taken or show their details, Explorer opens every
    /// file of the folder in turn and reads a few parts of each (the start, where a photo keeps
    /// its date; a RAW photo's preview further in; a video's index near its end), one round trip
    /// after another. Files of one kind are laid out alike, so the parts Explorer read in the
    /// first files of a kind (same extension) are the ones it will read in the others.
    ///
    /// Once Explorer has read the start of a few files of one folder in a row, those parts of
    /// the other files (their first 128 KB, and the parts learned for their kind) are asked for
    /// here, many at once, and kept with the folder's file content (SftpFolders), where
    /// Explorer's reads find them. Only the phone's own bytes are ever given, and only while the
    /// file is unchanged. Fetching stops as soon as Explorer stops reading in that folder.
    /// </summary>
    internal sealed partial class SftpRelay
    {
        private const int HeadPieces = 4, HeadsInFlight = 16, HeadBurst = 3, HeadQuietMs = 5000, MaxLearned = 64, MaxFetchedParts = 24, WholeFile = 1 << 20;

        private sealed class Head
        {
            public string Path;
            public int Gen;                 // SftpFolders generation when asked
            public long Size;
            public readonly List<long> Offsets = new List<long>();
            public readonly HashSet<long> Pending = new HashSet<long>();
            public List<(string lazy, byte[] request)> Waiting = new List<(string, byte[])>();
        }

        private readonly PhoneFetch _fetch;
        private readonly Dictionary<string, Head> _heads = new Dictionary<string, Head>(StringComparer.Ordinal); // on their way
        /// <summary>Parts already fetched, by file: a file is fetched again only for parts learned since.</summary>
        private readonly Dictionary<string, HashSet<long>> _fetched = new Dictionary<string, HashSet<long>>(StringComparer.Ordinal);
        private readonly Queue<string> _headQueue = new Queue<string>();
        private int _headsActive;
        private string _burstDir;
        private readonly HashSet<string> _burstFiles = new HashSet<string>(StringComparer.Ordinal);
        private int _burstAt;
        private string _warming;
        /// <summary>Parts Explorer read from the phone, by extension: offset from the start, or (negative) from the end.</summary>
        /// Kept per part: the files it was read in. Only parts read in at least two files are fetched for others.
        private readonly Dictionary<string, Dictionary<long, HashSet<string>>> _learned = new Dictionary<string, Dictionary<long, HashSet<string>>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// A read on a file Explorer opened for its details only (Lazy): waits for a part of it on
        /// its way. True if waiting (it is answered when the part arrives).
        /// </summary>
        private bool ReadFromHead(string lazy, Lazy z, byte[] p)
        {
            int hlen = BE32(p, 9);
            if (13 + hlen + 12 > p.Length) return false;
            long off = BE64(p, 13 + hlen);
            bool waiting = false;
            lock (_gate)
            {
                NoteStart(z.Path, off);
                // A read of a file whose parts are on their way does not wait for them: they come
                // with the other parts asked for at the same time, which can take longer than asking.
            }
            return waiting;
        }

        /// <summary>The phone answered a read of Explorer's: the part is learned for files of that kind.</summary>
        private void Learn(string path, long off, long size)
        {
            int dot = path.LastIndexOf('.');
            if (dot < 0 || dot < path.LastIndexOf('/')) return;
            var ext = path.Substring(dot + 1);
            long rel = off == 0 ? -1 : off >= size / 2 && size != long.MaxValue ? -(size - off) - 1 : off;
            if (rel == -1) return; // the start, always fetched
            lock (_gate)
            {
                if (!_learned.TryGetValue(ext, out var l)) _learned[ext] = l = new Dictionary<long, HashSet<string>>();
                if (!l.TryGetValue(rel, out var files))
                {
                    if (l.Count >= MaxLearned) return;
                    l[rel] = files = new HashSet<string>(StringComparer.Ordinal);
                }
                if (files.Count < 8) files.Add(path);
            }
        }

        /// <summary>Explorer read the start of a file: after a few in one folder, fetch the others' parts. Under _gate.</summary>
        private void NoteStart(string path, long off)
        {
            if (off != 0) return;
            int slash = path.LastIndexOf('/');
            var dir = slash < 0 ? "" : path.Substring(0, slash);
            int now = Environment.TickCount;
            if (dir != _burstDir || unchecked(now - _burstAt) > HeadQuietMs) { _burstDir = dir; _burstFiles.Clear(); }
            _burstAt = now;
            _burstFiles.Add(path);
            if (_burstFiles.Count < HeadBurst) { PumpHeads(); return; }
            if (_warming != dir || _headQueue.Count == 0)
            {
                // Also again when the queue ran out: the listing may have been still arriving.
                bool first = _warming != dir;
                _warming = dir;
                _headQueue.Clear();
                foreach (var f in _folders.Files(dir))
                    if (!_heads.ContainsKey(f) && !_burstFiles.Contains(f)) _headQueue.Enqueue(f);
                if (first) Log.Write("fetching parts of " + _headQueue.Count + " files ahead in " + dir);
            }
            PumpHeads();
        }

        /// <summary>
        /// Starts fetches up to HeadsInFlight, while Explorer is still reading. Under _gate: the
        /// requests themselves go out later (Soon), never while holding it.
        /// </summary>
        private void PumpHeads()
        {
            if (unchecked(Environment.TickCount - _burstAt) > HeadQuietMs) { _headQueue.Clear(); _warming = null; return; }
            var asks = new List<(Head h, List<(long, int)> parts)>();
            while (_fetch != null && _headsActive < HeadsInFlight && _headQueue.Count > 0)
            {
                var path = _headQueue.Dequeue();
                if (_heads.ContainsKey(path)) continue;
                var attrs = _folders.FileAttrs(path);
                if (attrs == null) continue;
                var h = new Head { Path = path, Gen = _folders.Generation, Size = SizeOf(attrs) };
                h.Offsets.Add(0);
                int dot = path.LastIndexOf('.');
                if (h.Size <= WholeFile) { } // fetched whole (copying a folder of small files, say)
                else if (dot > path.LastIndexOf('/') && _learned.TryGetValue(path.Substring(dot + 1), out var learned))
                    foreach (var rel in learned.Where(kv => kv.Value.Count >= 2).OrderByDescending(kv => kv.Value.Count)
                                               .Take(MaxFetchedParts).Select(kv => kv.Key))
                    {
                        long at = rel >= 0 ? rel : h.Size + rel + 1;
                        if (at >= 0 && at < h.Size && !h.Offsets.Contains(at)) h.Offsets.Add(at);
                    }
                else for (int k = 1; k < HeadPieces; k++) h.Offsets.Add((long)k * Piece); // nothing learned yet
                if (!_fetched.TryGetValue(path, out var done)) _fetched[path] = done = new HashSet<long>();
                h.Offsets.RemoveAll(o => o >= h.Size || done.Contains(o));
                if (h.Offsets.Count == 0) continue;
                foreach (var o in h.Offsets) done.Add(o);
                foreach (var o in h.Offsets) h.Pending.Add(o);
                _heads[path] = h;
                _headsActive++;
                var parts = new List<(long, int)>();
                foreach (var o in h.Offsets) parts.Add((o, h.Size <= WholeFile ? (int)Math.Max(1, h.Size) : Piece));
                asks.Add((h, parts));
            }
            if (asks.Count > 0)
                Soon(() => { foreach (var (h, parts) in asks) _fetch.Ask(h.Path, parts, (ok, got) => HeadFetched(h, ok, got)); });
        }

        /// <summary>The phone sent the parts of a file asked for ahead (on the fetch's own thread).</summary>
        private void HeadFetched(Head h, bool ok, List<PhoneFetch.Part> parts)
        {
            List<(string, byte[])> release;
            lock (_gate)
            {
                if (ok && parts != null)
                    foreach (var part in parts) _folders.ContentKeep(h.Path, part.Offset, part.Data, 0, part.Data.Length, h.Gen);
                release = Finish(h);
            }
            if (release.Count > 0) Soon(() => { foreach (var (lazy, request) in release) FromClientLazy(lazy, request, FxpRead); });
        }

        /// <summary>A fetch is over: what waited for it goes on. Under _gate.</summary>
        private List<(string, byte[])> Finish(Head h)
        {
            _headsActive--;
            _heads.Remove(h.Path);
            h.Pending.Clear();
            var w = h.Waiting;
            h.Waiting = new List<(string, byte[])>();
            PumpHeads();
            return w;
        }

        private static long SizeOf(byte[] attrs) => (BE32(attrs, 0) & 0x1) != 0 ? BE64(attrs, 4) : long.MaxValue;
    }
}
