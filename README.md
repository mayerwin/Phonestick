<p align="center">
  <img src="docs/assets/logo.svg" width="104" height="104" alt="Phonestick logo">
</p>

<h1 align="center">Phonestick</h1>

<p align="center">
  <strong>Your Android phone as a USB stick. Over Wi-Fi.</strong><br>
  Only your PC can reach it, and only while the tile is on.
</p>

<p align="center">
  <a href="https://github.com/mayerwin/Phonestick/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/mayerwin/Phonestick?style=flat-square&color=6D28D9&label=release"></a>
  <a href="LICENSE"><img alt="MIT licence" src="https://img.shields.io/badge/licence-MIT-6D28D9?style=flat-square"></a>
  <img alt="Windows 10 and 11" src="https://img.shields.io/badge/Windows-10%20%7C%2011-6D28D9?style=flat-square">
  <img alt="Android 11 or newer" src="https://img.shields.io/badge/Android-11%2B-6D28D9?style=flat-square">
  <img alt="No root" src="https://img.shields.io/badge/root-not%20needed-22C55E?style=flat-square">
</p>

<p align="center">
  <a href="https://github.com/mayerwin/Phonestick/releases/latest/download/Phonestick.exe"><b>⬇️ Download for Windows</b></a>
  &nbsp;·&nbsp;
  <a href="https://mayerwin.github.io/Phonestick/">Website</a>
  &nbsp;·&nbsp;
  <a href="#-get-started">Get started</a>
  &nbsp;·&nbsp;
  <a href="#%EF%B8%8F-security-model">Security</a>
</p>

<p align="center">
  <a href="https://mayerwin.github.io/Phonestick/"><img src="docs/screenshots/hero.png" width="560" alt="Flip the Phonestick tile on the phone and drive P: appears in Windows Explorer"></a>
</p>

Phonestick puts your phone's storage in Windows Explorer as drive **P:**, over your home Wi-Fi. Photos, downloads, documents, WhatsApp media: open them, copy them, drop files back. No cable, no cloud, no account, and nothing running on the phone while the tile is off.

It also gives your computer a proper link to the phone: mirror its screen with one click, or use `adb` to install apps, read logs and fix settings.

**One `Phonestick.exe`, no installer.** A tile on the phone, a small panel in the tray, and that's it.

## ✨ Why Phonestick

<table>
  <tr>
    <td width="33%" valign="top">
      <h3>🔐 Only your computer</h3>
      The link is encrypted and needs a key only your paired PC holds. USB debugging stays locked off, so another computer or a public charging port gets nothing.
    </td>
    <td width="33%" valign="top">
      <h3>🎚️ Only when you want</h3>
      One Quick Settings tile. On: your PC can connect, on the Wi-Fi networks you approved. Off: nothing on the phone is listening.
    </td>
    <td width="33%" valign="top">
      <h3>🔋 Near-zero battery cost</h3>
      The phone app is 98 KB and has no internet or location permission. While the tile is on, a tiny listener sleeps until Wi-Fi or the debugging switch changes: no polling, no timers. With the tile off nothing runs.
    </td>
  </tr>
  <tr>
    <td width="33%" valign="top">
      <h3>💾 A real drive letter</h3>
      Not a "media device" with half the features: a drive that every app can open and save to, like a USB stick.
    </td>
    <td width="33%" valign="top">
      <h3>🏠 Stays on your network</h3>
      Files go straight from phone to PC over your own Wi-Fi. No relay, no upload, no mobile data.
    </td>
    <td width="33%" valign="top">
      <h3>🪶 Out of your way</h3>
      The tray app does nothing until you click it, and disconnects by itself after an hour unused (or whatever you choose).
    </td>
  </tr>
</table>

## 🖼️ Screens

<table>
  <tr>
    <td width="36%" align="center"><img src="docs/screenshots/panel-connected-light.png" alt="Tray panel with the phone's files open on P:"></td>
    <td width="36%" align="center"><img src="docs/screenshots/panel-settings-light.png" alt="Tray panel settings: auto-disconnect, drive letter, start with Windows"></td>
    <td width="28%" align="center"><img src="docs/screenshots/phone-light.png" alt="Phonestick Android app"></td>
  </tr>
  <tr>
    <td align="center"><b>The tray panel.</b> Open files, show the screen, disconnect.</td>
    <td align="center"><b>Settings, in the same panel.</b> Idle time, drive letter, startup.</td>
    <td align="center"><b>On the phone.</b> One screen, light and dark.</td>
  </tr>
</table>

## 🚀 Get started

Quick to set up, nothing to maintain.

**On Windows**

1. Download **[Phonestick.exe](https://github.com/mayerwin/Phonestick/releases/latest/download/Phonestick.exe)** and run it. It sits in the tray.
2. That's it on this side. On first run it fetches the free helpers it builds on (scrcpy with adb, WinFsp and SSHFS-Win) through winget. Windows asks once to allow WinFsp, the driver behind the drive letter, and SSHFS-Win, which mounts the phone with it.

**On the phone**

1. Settings › About phone: tap **Build number** 7 times.
2. Developer options: turn on **Disable adb authorization timeout** and **Wireless debugging**, with the phone on the same Wi-Fi as your PC.
3. On the PC: click the tray icon, then **Set up your phone**. It shows a QR code. On the phone: Wireless debugging › **Pair device with QR code**, and scan it (or **Pair device with pairing code** and type the 6 digits into Phonestick). The camera app can't read this code. To pair again later, the **Pair** button in the phone app opens Wireless debugging directly.
4. Setup carries on by itself: it installs the phone app, grants its permission, adds its tile at the end of your Quick Settings, locks USB debugging off and opens your phone in Explorer. Done.

No cable needed. (USB works too: turn on USB debugging, plug in and allow the computer.)

**Every day:** flip the tile on, click the tray icon, **Open phone files**. `P:` opens in Explorer.

> [!TIP]
> **"Allow wireless debugging on this network?" a few more times: that's normal.** Android trusts each Wi-Fi access point separately, not the network name. A router and its repeater or mesh units count as different access points, and often so does each band (2.4 and 5 GHz) of the same box. So the first time the phone uses each one, Android asks once. Tick **Always allow on this network** and tap **Allow**: after a handful, it never asks again. Only Android's own dialog can approve an access point, so Phonestick cannot do it for you. If you dismiss the prompt, Phonestick doesn't keep bringing it back.

> [!NOTE]
> Phonestick is portable. Its settings and log live in a `Phonestick.config` folder next to the exe. Delete both and nothing is left behind (apart from the helpers, which you can remove from Windows Settings › Apps).

## ⚖️ Compared

| | **Phonestick** | USB cable | Cloud sync apps | Wi-Fi file server apps |
|---|---|---|---|---|
| A real drive in Explorer | ✅ | Media device only | ❌ | Usually not |
| No cable | ✅ | ❌ | ✅ | ✅ |
| Files never leave your network | ✅ | ✅ | ❌ | ✅ |
| Nothing running on the phone when idle | ✅ | ✅ | ❌ | Server keeps running |
| Only your computer can connect | ✅ Paired keys | ✅ Physically | Your account | Often just a password |
| Screen mirroring and adb included | ✅ | Separate setup | ❌ | ❌ |

## 🛡️ Security model

Phonestick adds no new server and no new protocol. It uses Android's own Wireless debugging, which is encrypted and authenticated, and narrows it down.

| | |
|---|---|
| **Paired keys only** | Wireless debugging uses TLS with mutual authentication. A device on the same Wi-Fi can see an open port but cannot connect without a trusted key. Adding a new computer needs the 6-digit code shown on the unlocked phone. |
| **USB locked off** | The app keeps USB debugging off, so someone else's computer or a charging kiosk gets nothing. You can allow it again in the app. |
| **Approved networks only** | Access comes back by itself only on Wi-Fi networks you approved. Elsewhere the app stays silent. A network that happens to use the same addresses as yours still gets Android's own "Allow wireless debugging on this network?" question first, and only your paired PC could connect anyway. |
| **Off means off** | With the tile off, Wireless debugging is off and nothing on the phone listens. The PC closes its connection whenever you disconnect. |
| **Minimal permissions** | `WRITE_SECURE_SETTINGS` (granted once over adb, only to switch debugging), `ACCESS_NETWORK_STATE`, `RECEIVE_BOOT_COMPLETED`, `REQUEST_IGNORE_BATTERY_OPTIMIZATIONS`. No internet, location, accessibility or notification access. |
| **Private apps stay private** | The drive shows shared storage (DCIM, Download, Documents, media), like a USB cable. A microSD card shows up as a second drive. Other apps' private data stays out of reach. |
| **Your computer's key** | `%USERPROFILE%\.android\adbkey`. Anyone who copies it can act as your computer, so it is protected like the rest of your Windows account. Setup disables Android's 7-day authorization timeout; revoke it any time in Developer options. Phonestick keeps a copy of each key the phone accepted in `%USERPROFILE%\.android\phonestick-keys`, and if another program deletes or replaces `adbkey`, puts the paired key back (the other key is set aside in `phonestick-keys\replaced`, never lost). |

<details>
<summary><b>⚙️ How it works, in detail</b></summary>

<br>

**Why it exists.** Wireless debugging is the cleanest way to reach a phone from a computer, but Android switches it off every time Wi-Fi drops, the phone reboots or moves to another access point. Phonestick turns it back on for you, only on networks you approved and only while the tile is on. The file drive runs over that same link, so there is no extra server app, open port or account on the phone.

**On the phone**

- The tile arms or disarms access. While armed, the app turns Wireless debugging back on whenever Android turns it off, if the phone is on an approved network.
- It learns approved networks by itself: switch the tile on at home and that network is remembered. Without location permission (Android hides Wi-Fi names from apps without it) it recognises a network by its gateway and subnet.
- The first time a new access point is used, Android itself asks "Allow wireless debugging on this network?". Tick "Always allow" once per access point: Android trusts each one separately, so a repeater, or each band of a router, asks once more. If the prompt is declined or ignored, the app does not bring it back until the phone moves to another access point or reconnects, or the tile is switched off and on.
- It reacts to events only, never to a timer. While the tile is on, a small foreground service listens for changes of the Wireless debugging setting, of the Wi-Fi connection (including moving to another access point of the same network, which sends nothing to a sleeping app) and the screen coming on, and turns Wireless debugging back on within a second or two. It never asks for the notification permission, so on Android 13 and later it shows no notification, only an entry in the "active apps" list of Quick Settings. Underneath, a network callback (Wi-Fi connected) and JobScheduler content triggers (a debugging switch changed) still work without it, and they restart it if Android ever stops it.
- A short event log on the app's screen shows what it did and why.
- Since Android 17 the usual settings read tells apps that developer options are off whatever their real state. The app reads the real value through the settings provider's direct call instead, so it writes only when Wireless debugging is really off. Should a later Android close that too, it falls back to writing "on" at each event, spaced out.

**On the computer**

- The tray app does nothing until you click it: no timers, no network, no adb.
- "Open phone files" finds the phone over mDNS, connects, and mounts it the way Linux mounts a folder over SSH: [sshfs](https://github.com/libfuse/sshfs) (from [SSHFS-Win](https://github.com/winfsp/sshfs-win), on [WinFsp](https://winfsp.dev)) on the PC, and a small SFTP server on the phone (`phone-server/`, about 3 MB, embedded in the exe and copied once to `/data/local/tmp/phonestick`). The server runs through the adb shell only while the drive is mounted, and serves the real files with the adb shell's rights. No port is opened on the phone. On the PC, sshfs reaches it through a loopback port that only that sshfs process may use.
- Each file operation is the same operation on the phone, so the drive behaves like a USB stick: apps open, edit and save files in place, Explorer's progress bar is the real transfer, and every write is acknowledged by the phone before the app's write returns. A cut and paste deletes the original only once the file is on the phone.
- Browsing is tuned for Wi-Fi, where a phone with its screen off can take a quarter of a second to answer each question. Folder listings are kept on the PC, and the phone reports changes in the folders you browse, so a new photo shows up in an open Explorer window by itself. The questions Windows asks over and over (a folder's own details, free space, whether a name is free before a copy, a file's size while it is being written) are answered on the PC from what the phone last said, kept only as long as nothing changed. Files are read ahead when read in sequence, kept open a few seconds after Explorer closes them, and opens that only look at a file's details never reach the phone. Parts of files the phone sent are kept across opens, and when Explorer goes through a folder file by file (thumbnails, sorting by date taken) the parts it reads are fetched ahead for the rest of the folder, many at once, over a separate channel. Copying a small file to the phone waits for the phone once (its write: a file created is given a handle on the PC at once, which the phone swaps for its own), instead of 12 times in 0.4.5. Deleting a file is answered at once, as on a local disk; should the phone refuse, the file shows up again. Folders of small files copied from the phone are fetched whole, many files at once.
- "Show screen" opens [scrcpy](https://github.com/Genymobile/scrcpy).
- Phonestick runs its own adb server on port 5038 and shuts it down when you disconnect, so no connection stays open and other adb tools on port 5037 are not disturbed.
- Android shows a "Wireless debugging connected" notification whose channel cannot be silenced. Phonestick snoozes it right after connecting, so it does not linger (it can still flash for a second).
- `Phonestick.exe --open` opens the files from a desktop or Start menu shortcut.

</details>

<details>
<summary><b>❓ FAQ</b></summary>

<br>

**Does it need root?** No. The phone app gets one permission, granted once from your computer over adb.

**Does it use battery or data?** No mobile data: everything stays on your Wi-Fi. While the tile is on, the phone app keeps a tiny listener that sleeps until Wi-Fi or the debugging switch changes: no polling, and at most a few seconds awake after it switches debugging back on. With the tile off it does nothing at all.

**How fast is it?** Around 10 MB/s on a typical home Wi-Fi, so a 300 MB video copies in about half a minute.

**Does it work away from home?** It is made for your home network. The computer has to be on the same network, and access only comes back by itself on networks you approved.

**iPhone? Mac? Linux?** Android 11 or newer and Windows 10 or 11 for now. Both parts are small and open source if you want to port them.

**How do updates work?** Once a month Phonestick asks GitHub whether a new version is out. If so, it says so in its panel and tray menu, never in a popup. One click installs it (downloaded, checked against its published SHA-256, swapped in place, restarted). The phone app comes with it: the PC brings it up to date the next time it connects. Turn the check off in Settings, or check any time from there.

**Can I still use adb myself?** Yes. With the tile on, `adb mdns services` and `adb connect` reach the phone as usual.

</details>

## 📋 Limits

- Your router must let devices on the Wi-Fi see each other (no client isolation), and Windows must let `adb.exe` through the firewall for discovery.
- Deleting or moving files out of a big folder (DCIM\Camera, say) keeps its listing on the PC, minus those files, instead of reading the whole folder again after each one. A big folder that must be read again comes in all at once rather than page by page.
- A VPN that routes your home network (Tailscale with subnet routes, for example) would send the drive's traffic on a detour through another machine. Phonestick notices and talks to the phone straight over the local network.
- Sorting photos by date taken (Explorer's "Date" in a pictures folder), or showing their thumbnails and details, means reading parts of every file. Phonestick keeps what the phone sent for each file across opens, and once Explorer starts going through a folder it fetches ahead, many files at once, the parts Explorer read in the first files of each kind (a photo's start, a RAW photo's preview, a video's index). Sorting a folder already shown is then about as quick as on a local disk.
- Writes are safer than on a USB stick. A file being written goes to a hidden temporary file next to it, which replaces the real one only once complete. If the Wi-Fi drops during a copy, Explorer reports an error, keeps the original, and the phone has no half-copied file. If it drops while an app saves an edit, the file on the phone stays as it was before that save. That holds for big files too: a file over 256 MB, or one also open for reading, is edited in place like on a USB stick, but the phone keeps the bytes each edit replaces and puts them back if the save never finishes.
- If the link drops by itself (the phone moves to another access point, Wi-Fi blinks, the phone answers Android's "Allow wireless debugging" prompt late), the drive comes back on its own, usually within seconds, with no window or message. A link that stalls without ending (nothing comes through any more) is noticed within about 20 seconds and handled the same way. Phonestick keeps trying for 15 minutes; after that, open it again from the tray. A disconnect you ask for, the idle timeout and sleep are not undone.
- Away from home, another network can share your router's address plan (many hand out 192.168.1.x). Android then asks "Allow wireless debugging on this network?" there too: tap Cancel, and Phonestick stops asking on that network, across all its access points, until you switch its tile off and on. You can also switch the tile off while away.
- Developer options must stay on. Turning them off disables all debugging.
- While access is on, switching Wireless debugging off in Settings does not stick: Phonestick turns it back on. Use the tile.
- Phones with aggressive battery managers may delay the app's wake-ups or stop its listener. Setup exempts it from battery optimisation, which costs nothing since the listener sleeps between events. Settings › Apps › Force stop removes everything until the app or its tile is opened again (that is how Android defines force-stop).

## 🛠️ Building from source

| Part | What it is |
|---|---|
| [`android/`](android/) | The phone app: a Quick Settings tile and one screen. About 98 KB, plain Java, no libraries. |
| [`windows/`](windows/) | The tray app. .NET Framework 4.8, built into Windows 10 and 11. The phone app and the phone's file server are embedded in the exe. |
| [`phone-server/`](phone-server/) | The file server run on the phone while a drive is mounted: SFTP on stdin and stdout, in Go ([pkg/sftp](https://github.com/pkg/sftp)). |
| [`docs/`](docs/) | The website. |

```bash
# 1. Phone app (JDK 17+ and the Android SDK)
cd android && gradlew assembleRelease

# 2. Phone file server (Go 1.25+), for every Android CPU
powershell -File ../phone-server/build.ps1

# 3. Tray app (.NET SDK 8+), embeds the APK and the servers
cd ../windows && dotnet build -c Release
```

The APK is signed with the committed `sideload.keystore` (password `sideload`). That key is public on purpose, so every build installs over the previous one. It is not a store key.

## 🙏 Credits

- [scrcpy](https://github.com/Genymobile/scrcpy), [WinFsp](https://winfsp.dev), [SSHFS-Win](https://github.com/winfsp/sshfs-win) and [pkg/sftp](https://github.com/pkg/sftp) do the heavy lifting.
- Icons follow [Lucide](https://lucide.dev) (ISC licence). Headings use [Manrope](https://github.com/sharanda/manrope) Bold (SIL Open Font License, see `windows/Assets/Manrope-OFL.txt`).

## License

MIT, see [LICENSE](LICENSE). Not affiliated with Google or Microsoft. Android is a trademark of Google LLC.
