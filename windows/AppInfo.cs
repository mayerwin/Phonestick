using System;

namespace Phonestick
{
    /// <summary>Names in one place, so a rename is a quick search and replace.</summary>
    internal static class AppInfo
    {
        public const string Name = "Phonestick";
        /// <summary>Android applicationId of the phone app.</summary>
        public const string PhonePackage = "io.github.mayerwin.phonestick";
        /// <summary>versionCode of the phone app built into this exe. Keep equal to android/app/build.gradle.</summary>
        public const int PhoneAppVersion = 14;
        /// <summary>Folder on the phone (adb shell side) holding the file server.</summary>
        public const string PhoneDir = "/data/local/tmp/phonestick";
        /// <summary>
        /// Version of the phone's file server (phone-server/, embedded in this exe). Raise it with
        /// any change there: the PC then empties the phone's folder and copies the server again.
        /// </summary>
        public const string PhoneServerVersion = "12";
        /// <summary>
        /// Set by the test runner (tests/run-emulators.ps1) through PHONESTICK_INSTANCE: a second
        /// Phonestick that runs beside the user's own, with its own tray mutex, adb server and
        /// mount name, and that never opens Explorer, a message box or an update check.
        /// </summary>
        public static readonly string Instance = Environment.GetEnvironmentVariable("PHONESTICK_INSTANCE") ?? "";
        public static bool IsTest => Instance != "";
        /// <summary>Name of the tray mutex, the open signal and the mount (fstypename).</summary>
        public static string Id => IsTest ? Name + "-" + Instance : Name;
        /// <summary>Test copies only: delay added to everything sent to the phone (PHONESTICK_TEST_DELAY_MS).</summary>
        public static readonly int TestDelayMs = IsTest && int.TryParse(Environment.GetEnvironmentVariable("PHONESTICK_TEST_DELAY_MS"), out var ms) ? ms : 0;
        /// <summary>Private adb server port, so this app never disturbs other adb users and can
        /// shut its own server down (closing every connection to the phone) when done.
        /// Declared after Instance, which it reads.</summary>
        public static readonly int AdbPort = IsTest ? 5039 : 5038;
        public const string RepoUrl = "https://github.com/mayerwin/Phonestick";
    }
}
