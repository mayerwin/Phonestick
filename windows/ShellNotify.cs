using System;
using System.Runtime.InteropServices;

namespace Phonestick
{
    /// <summary>
    /// Tells Explorer a drive came or went, or a folder's content changed. Without it, "This PC"
    /// can keep showing the old list until something makes it look again (typing the letter in
    /// the address bar, say), and an open folder does not show a new photo until F5.
    /// </summary>
    internal static class ShellNotify
    {
        private const int SHCNE_DRIVEADD = 0x00000100, SHCNE_DRIVEREMOVED = 0x00000080, SHCNE_UPDATEDIR = 0x00001000;
        private const uint SHCNF_PATHW = 0x0005, SHCNF_FLUSHNOWAIT = 0x3000;

        public static void DriveAdded(string drive) => Notify(SHCNE_DRIVEADD, drive?.TrimEnd('\\') + "\\");
        public static void DriveRemoved(string drive) => Notify(SHCNE_DRIVEREMOVED, drive?.TrimEnd('\\') + "\\");
        /// <summary>Explorer windows showing this folder list it again.</summary>
        public static void FolderChanged(string folder) => Notify(SHCNE_UPDATEDIR, folder);

        private static void Notify(int ev, string target)
        {
            if (string.IsNullOrEmpty(target) || target == "\\") return;
            var path = Marshal.StringToHGlobalUni(target);
            try { SHChangeNotify(ev, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, path, IntPtr.Zero); }
            catch (Exception ex) { Log.Write("shell notify: " + ex.Message); }
            finally { Marshal.FreeHGlobal(path); }
        }

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
    }
}
