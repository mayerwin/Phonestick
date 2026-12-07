using System;
using System.IO;

namespace Phonestick
{
    /// <summary>A small text log in Phonestick.config\phonestick.log, for troubleshooting.</summary>
    internal static class Log
    {
        private static readonly object Gate = new object();
        /// <summary>A "trace-all" file in the settings folder logs every request: keep far more then.</summary>
        private static readonly bool Tracing = File.Exists(Path.Combine(Config.Dir, "trace-all"));

        public static void Write(string msg)
        {
            if (Tracing)
            {
                // Every request is logged then: written in batches, so tracing barely slows the drive.
                lock (Pending)
                {
                    Pending.Add(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + msg);
                    if (_flusher == null) _flusher = new System.Threading.Timer(_ => Flush(), null, 200, 200);
                }
                return;
            }
            Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + msg + Environment.NewLine);
        }

        private static readonly System.Collections.Generic.List<string> Pending = new System.Collections.Generic.List<string>();
        private static System.Threading.Timer _flusher;

        private static void Flush()
        {
            string text;
            lock (Pending)
            {
                if (Pending.Count == 0) return;
                text = string.Join(Environment.NewLine, Pending) + Environment.NewLine;
                Pending.Clear();
            }
            Append(text);
        }

        private static void Append(string text)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Config.Dir);
                    var path = Path.Combine(Config.Dir, "phonestick.log");
                    if (File.Exists(path) && new FileInfo(path).Length > (Tracing ? 200_000_000 : 1_000_000))
                    {
                        // The previous megabyte stays in phonestick.old.log.
                        var old = Path.Combine(Config.Dir, "phonestick.old.log");
                        File.Delete(old);
                        File.Move(path, old);
                    }
                    File.AppendAllText(path, text);
                }
            }
            catch { }
        }
    }
}
