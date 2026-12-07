# Tests

Scripts that check a mounted Phonestick drive behaves like a USB stick, or better. They run on Windows PowerShell 5.1 and need adb (Android SDK platform-tools) to look at the phone side.

| Script | What it checks |
|---|---|
| `safety.ps1` | Copies and edits, and what happens when the link is cut midway, the phone's server is killed outright, or the link stalls: no damaged file, no temporary file left, an edit cut off leaves the file as it was (including files over 256 MB and files also open for reading), the drive comes back by itself. |
| `integrity.ps1` | Reads (read-ahead, files kept open, quick opens) against known bytes. |
| `stress.ps1` | A multi-GB copy both ways, thousands of small files, unusual names (accents, emoji, other scripts, long names), deep folders, folders moved and deleted whole. |
| `speed.ps1` | Times everyday operations: big folder listings, thumbnails, copies, deletes, an Explorer move out of a big folder. Also checks the move loses nothing. |
| `run.ps1` | Runs the suites above against a mounted drive. |
| `run-emulators.ps1` | Runs everything on Android emulators, one after another, with a test copy of Phonestick, plus the phone server's Go unit tests. |

Every script works in `Download\phonestick-test` on the phone and removes it at the end.

## On your phone

Open the phone in Phonestick (drive P:), then:

```powershell
tests\run.ps1                         # all suites, 2 GB copy in the stress test
tests\run.ps1 -Suites safety,speed    # some of them
tests\run.ps1 -BigMB 512              # a smaller big copy
```

`safety.ps1` cuts the phone's server several times on purpose; Phonestick reconnects by itself each time.

## On emulators

```powershell
cd windows; dotnet build -c Release -o D:\Temp\phonestick-test\app; cd ..
tests\run-emulators.ps1 -App D:\Temp\phonestick-test\app
```

- `-Avds api30,api33,api34,api36` (the default) creates AVDs named `phonestick_apiNN` from the Google APIs x86_64 system images, which must be installed: `sdkmanager "system-images;android-30;google_apis;x86_64"`. Images can sit in another SDK folder (`-SdkRoot`, with `-AvdHome` for the AVDs), for example on a bigger drive.
- The test copy runs beside your own Phonestick, which keeps working: `PHONESTICK_INSTANCE=test` gives it its own tray mutex, adb server (port 5039), mount name and drive letter (`O:`), and it opens no Explorer window, message box or update check.
- `-Trace` logs every request and answer in the test copy's `Phonestick.config\phonestick.log`; `-TracePaths` only questions about paths and their answers (barely changes timings); `-DelayMs 130` adds a delay to everything sent to the phone, like a phone whose Wi-Fi dozes.
- Results: a table at the end, and `%TEMP%\phonestick-tests\emulators.json` with the timings.

Run both before a release.
