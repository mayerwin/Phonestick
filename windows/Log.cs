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
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + msg + Environment.NewLine);
                }
            }
            catch { }
        }
    }
}
