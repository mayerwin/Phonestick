using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace Phonestick
{
    /// <summary>
    /// Keeps the phone trusting this computer whatever happens to its adb key. adb signs in with
    /// %USERPROFILE%\.android\adbkey and makes a new one whenever that file is missing, so a
    /// tool or cleanup that deletes it (seen 2026-12) leaves the phone refusing the computer,
    /// although the phone still lists it under the same name.
    ///
    /// Each key the phone accepted is kept in .android\phonestick-keys (beside the key, out of
    /// any synced folder, protected like the key itself). When adbkey goes missing or becomes a
    /// key the phone never accepted, Phonestick puts the last accepted key back (the other one
    /// is kept in phonestick-keys\replaced). It checks at start, before each connect, and when
    /// the file changes. Kept keys are also handed to adb as vendor keys, so even before a
    /// repair adb offers whichever key the phone knows during the Wi-Fi handshake.
    /// </summary>
    internal static class AdbKey
    {
        private const int Kept = 4;
        private static string AndroidDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".android");
        private static string UserKey => Path.Combine(AndroidDir, "adbkey");
        private static string UserPub => UserKey + ".pub";
        private static string Dir => Path.Combine(AndroidDir, "phonestick-keys");
        private static readonly object Gate = new object();
        private static FileSystemWatcher _watcher;
        private static Timer _debounce;

        /// <summary>Kept keys for ADB_VENDOR_KEYS (";"-separated on Windows), or null if none.</summary>
        public static string VendorKeys()
        {
            try
            {
                if (!Directory.Exists(Dir)) return null;
                var files = Directory.GetFiles(Dir, "*.adb_key");
                return files.Length == 0 ? null : string.Join(";", files);
            }
            catch { return null; }
        }

        /// <summary>Content stamp of a key file, or null if there is none.</summary>
        private static string Stamp(string file)
        {
            try
            {
                if (!File.Exists(file)) return null;
                using (var sha = SHA256.Create())
                    return string.Concat(sha.ComputeHash(File.ReadAllBytes(file)).Take(8).Select(b => b.ToString("x2")));
            }
            catch { return null; }
        }

        private static FileInfo[] KeptKeys() =>
            Directory.Exists(Dir) ? new DirectoryInfo(Dir).GetFiles("*.adb_key").OrderByDescending(f => f.LastWriteTimeUtc).ToArray() : new FileInfo[0];

        /// <summary>Writes a file whole or not at all (temp file, then moved over).</summary>
        private static void CopyAtomic(string from, string to)
        {
            var tmp = to + ".phonestick.tmp";
            File.Copy(from, tmp, true);
            if (File.Exists(to)) File.Replace(tmp, to, null);
            else File.Move(tmp, to);
        }

        /// <summary>
        /// Called once the phone let this computer in: keeps a copy of the current key (and its
        /// .pub), and marks it as the last accepted one. Only the newest few are kept.
        /// </summary>
        public static void Remember()
        {
            lock (Gate)
            {
                try
                {
                    var stamp = Stamp(UserKey);
                    if (stamp == null) return;
                    Directory.CreateDirectory(Dir);
                    var target = Path.Combine(Dir, stamp + ".adb_key");
                    if (!File.Exists(target))
                    {
                        CopyAtomic(UserKey, target);
                        if (File.Exists(UserPub)) CopyAtomic(UserPub, Path.Combine(Dir, stamp + ".pub"));
                        Log.Write("kept a copy of this computer's adb key (" + stamp + ")");
                    }
                    File.SetLastWriteTimeUtc(target, DateTime.UtcNow); // the last accepted key is the newest
                    foreach (var old in KeptKeys().Skip(Kept))
                    {
                        try { old.Delete(); } catch { }
                        try { File.Delete(Path.ChangeExtension(old.FullName, ".pub")); } catch { }
                    }
                }
                catch (Exception ex) { Log.Write("adb key copy failed: " + ex.Message); }
            }
        }

        /// <summary>
        /// Puts the last accepted key back when adbkey is missing or is a key the phone never
        /// accepted. The key found there is kept in phonestick-keys\replaced, never lost.
        /// Returns true when it repaired something.
        /// </summary>
        public static bool Repair()
        {
            lock (Gate)
            {
                try
                {
                    var kept = KeptKeys();
                    if (kept.Length == 0) return false;
                    var stamp = Stamp(UserKey);
                    if (stamp != null && kept.Any(f => Path.GetFileNameWithoutExtension(f.Name) == stamp)) return false;

                    var good = kept[0];
                    var goodStamp = Path.GetFileNameWithoutExtension(good.Name);
                    Directory.CreateDirectory(AndroidDir);
                    if (stamp != null)
                    {
                        var aside = Path.Combine(Dir, "replaced");
                        Directory.CreateDirectory(aside);
                        CopyAtomic(UserKey, Path.Combine(aside, stamp + ".adbkey"));
                        if (File.Exists(UserPub)) CopyAtomic(UserPub, Path.Combine(aside, stamp + ".adbkey.pub"));
                    }
                    CopyAtomic(good.FullName, UserKey);
                    var pub = Path.Combine(Dir, goodStamp + ".pub");
                    if (File.Exists(pub)) CopyAtomic(pub, UserPub);
                    else if (File.Exists(UserPub)) File.Delete(UserPub); // a .pub of another key would mislead adb's pairing
                    Log.Write(stamp == null
                        ? "this computer's adb key was gone: put the paired key (" + goodStamp + ") back"
                        : "this computer's adb key was replaced by another (" + stamp + ", kept in phonestick-keys\\replaced): put the paired key (" + goodStamp + ") back");
                    return true;
                }
                catch (Exception ex)
                {
                    Log.Write("adb key repair failed: " + ex.Message);
                    return false;
                }
            }
        }

        /// <summary>Repairs now, then whenever adbkey changes (a short pause lets a writer finish).</summary>
        public static void Watch()
        {
            Repair();
            try
            {
                Directory.CreateDirectory(AndroidDir);
                _debounce = new Timer(_ => Repair(), null, Timeout.Infinite, Timeout.Infinite);
                _watcher = new FileSystemWatcher(AndroidDir, "adbkey*") { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
                FileSystemEventHandler poke = (s, e) =>
                {
                    if (e.Name.EndsWith(".phonestick.tmp", StringComparison.OrdinalIgnoreCase)) return;
                    _debounce.Change(2000, Timeout.Infinite);
                };
                _watcher.Changed += poke;
                _watcher.Created += poke;
                _watcher.Deleted += poke;
                _watcher.Renamed += (s, e) => _debounce.Change(2000, Timeout.Infinite);
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) { Log.Write("adb key watch not possible: " + ex.Message); }
        }

        /// <summary>
        /// When the current adbkey is not one the phone ever accepted but earlier keys were kept
        /// (and a repair did not work): the time the key file was replaced. Otherwise null.
        /// </summary>
        public static DateTime? ReplacedSince()
        {
            try
            {
                var stamp = Stamp(UserKey);
                if (stamp == null) return null;
                var kept = KeptKeys();
                if (kept.Length == 0 || kept.Any(f => Path.GetFileNameWithoutExtension(f.Name) == stamp)) return null;
                return File.GetLastWriteTime(UserKey);
            }
            catch { return null; }
        }
    }
}
