<div align="center">

<img src="docs/logo.svg" width="96" alt="MegaGlass logo">

# MegaGlass

**Open-source MEGA cloud client for Windows.**<br>
Native, fast and private, with a Fluent (WinUI 3) interface. No telemetry in the app.

[![Windows 10 2004+ and 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?logo=windows&logoColor=white)](#install)
[![MEGA SDK](https://img.shields.io/badge/MEGA%20SDK-10.21.0-D21F24)](https://github.com/meganz/sdk)
[![Release](https://img.shields.io/github/v/release/Turtlecute33/MegaGlass-Windows?include_prereleases&color=D21F24)](https://github.com/Turtlecute33/MegaGlass-Windows/releases)
[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-blue)](LICENSE)

<img src="docs/banner.png" width="100%" alt="MegaGlass for Windows: an open folder link in the grid view, and a photo in a preview window">

</div>

## About

MegaGlass is an unofficial client for [MEGA](https://mega.io) cloud storage on Windows 10 (2004)
and Windows 11, x64. It uses the official MEGA C++ SDK, the same engine as the MEGA desktop and
mobile apps, with desktop transfer settings. The interface is WinUI 3 with Mica, in C# on .NET 10.
Chat and meetings are not included.

Also on macOS: [MegaGlass-macOS](https://github.com/Turtlecute33/MegaGlass-macOS), and on Android:
[MegaGlass-Android](https://github.com/Turtlecute33/MegaGlass-Android).

## Features

- **Cloud Drive**: list and grid views, thumbnails, search, sort, labels, favourites, Recents,
  Backups, Rubbish Bin and file versions, with a details pane as in File Explorer.
- **Clean Up**: find the files in a folder and its subfolders by type, size, video or audio
  length, date and name (for example, videos shorter than 30 seconds), or find duplicate files.
  Check the list, then move the files to the Rubbish Bin.
- **Fast transfers**: 8 connections in each direction and hardware AES (AES-NI). Pause, resume,
  retry and move to top. Drag files and folders from File Explorer to upload them.
- **Previews**: images, video and audio streaming, PDF and text, in their own windows.
- **MEGA links**: open many file and folder links at the same time, with or without an account.
  Download them or import them to your Cloud Drive. Password-protected links work too.
- **Links from other apps**: `mega://` links, drag and drop, an opt-in clipboard watch and an
  optional browser router (choose MegaGlass as the default browser: MEGA and protector links open
  here, all other links go to your browser).
- **Bypass**: opens links behind link protectors and shorteners. It asks you only when all
  services fail.
- **Sync and backup**: two-way sync and one-way backup, with issue reports.
- **Sharing**: public links (expiry date and password on Pro), shared folders and contacts.
- **Account**: storage and transfer quota, two-factor authentication and password change.
- **Notification area**: transfer and sync status. Transfers and syncs continue when you close
  the window.
- **App lock**: an app password encrypts all the data that MegaGlass keeps on this PC. The app
  asks for it at each start, and it can lock when the PC sleeps or the session locks.

## Install

Download `MegaGlass-windows-<version>-setup.exe` from
[Releases](https://github.com/Turtlecute33/MegaGlass-Windows/releases) and run it. It installs
MegaGlass for your user into `%LOCALAPPDATA%\Programs\MegaGlass`, with no administrator rights and
no runtime to install, and adds it to the Start menu and to Settings > Apps. To update, run the
setup of the new version; your login and settings stay.

**Portable**: `MegaGlass-windows-<version>.exe` is the app in one exe, with no setup. The first
time, it unpacks the app for your user into `%LOCALAPPDATA%\Programs\MegaGlass` (less than a
second), then starts it; after that it only starts it. Keep the exe where you like, or pin
MegaGlass to Start or the taskbar once it runs. To update, quit MegaGlass and run the exe of the
new version. If you run the setup later, the installed app takes the place of the unpacked one.

MegaGlass is alpha software. Keep a copy of important files.

Before you run a download, check it. Its SHA-256 is in `SHA256SUMS` on the release page; compare it
with the output of `Get-FileHash <file>` in PowerShell.

The setup and the app are not signed with a code-signing certificate. On the first start,
Microsoft Defender SmartScreen can show "Windows protected your PC": click **More info**, then
**Run anyway**.

<details>
<summary><b>Uninstall</b></summary>

1. Log out in MegaGlass. Deleting the app does not end the session on the MEGA server.
2. If MegaGlass is your default web browser, choose another one in Settings > Apps > Default apps.
3. Settings > Apps > Installed apps > MegaGlass > Uninstall. It removes the app and its link
   registrations, and asks whether to delete your data too: the engine data, the caches and the
   items in Credential Manager.

With the portable exe, do step 3 by hand:

- Quit MegaGlass (right-click the icon in the notification area > Quit). Delete
  `%LOCALAPPDATA%\Programs\MegaGlass` (the app) and the exe that you downloaded.
- Delete `%LOCALAPPDATA%\MegaGlass` (the engine data and caches).
- In Credential Manager (Windows credentials), remove the items that start with
  `app.megaglass.session` and `app.megaglass.bypass`. With the app lock on, the token and the keys
  are in `%LOCALAPPDATA%\MegaGlass`, which you deleted in the step before.
- If you turned them on: Settings > Apps > Default apps no longer lists MegaGlass once you delete
  `HKEY_CURRENT_USER\Software\Clients\StartMenuInternet\MegaGlass`; the `mega` link handler is
  `HKEY_CURRENT_USER\Software\Classes\mega`.

</details>

## Privacy

- No telemetry or analytics in the app.
- No diagnostic events or error reports go to MEGA. By default, the MEGA SDK sends them, with no
  setting to turn them off, and some contain file keys, fingerprints and MACs. A local patch stops
  them. The SDK also does not keep the journey ID that the server can send, so the API requests
  do not include it. New files and folders go without the analytics tag that tells MEGA how the
  operation started (upload, import or copy).
- Your files are encrypted on your PC before upload.
- The session token and the API keys are in the Windows Credential Manager, for this PC only (they
  do not roam with your profile). The app never stores your password.
- With the app lock on (Settings > Security), the data of MegaGlass on this PC is encrypted with a
  key from your app password, and the Credential Manager has no copy of the token and the keys.
- Copied MEGA links stay on this PC: they are kept out of the clipboard history, the cloud
  clipboard and clipboard managers.
- Bypass sends protector links only to the services that you enable. It never sends your MEGA
  links.

<details>
<summary><b>Privacy and security details</b></summary>

- **Bypass**: it opens each protector link and its result pages from your internet address, in
  private WebView2 pages with no stored cookies, no pop-ups and no downloads. It sends the link,
  and each link that a locker gives back (not the MEGA links), to the enabled third-party
  services. These services have their own privacy policies. An API key goes only to its own API
  host, never on a redirect to another host.
- **Local network**: Bypass blocks addresses on this PC and on the local network, by number or by
  local name, also for the requests of a web page.
- **Clipboard watch**: off by default. It reads a copy only when it contains a web address, and
  never a copy that a password manager marks as secret.
- **Downloads** get the Mark of the Web, as browser downloads do: SmartScreen and Office check
  them before they run or open.
- **No logs, no crash dumps**: the app writes no log file, and it turns off the crash dumps of
  Windows Error Reporting for its process (a dump is a copy of the memory, with the session and
  the file names). At each start it removes the crash dumps and error reports that Windows kept
  of older versions. The preview files, the streamed parts of videos and the Bypass web view data
  are removed at each start and quit, also without the app lock.
- **App lock**: it is off until you turn it on. It protects the data when somebody has your PC or
  a copy of its disk, and the app is locked or not running.
  - What it encrypts: the session token, the API keys, the settings, the list of open links, the
    engine databases (they contain your file names) and the thumbnail cache.
  - How: your password makes a key with Argon2id (256 MiB of memory, 4 passes, a random salt).
    That key wraps a random 256-bit master key with AES-256-GCM. Files are sealed with
    AES-256-GCM, each with its own key (HKDF-SHA256), and padded to hide their exact size. The
    databases use SQLite3 Multiple Ciphers (ChaCha20-Poly1305 for each page), also in the
    write-ahead log. The password and the keys are never written to disk by the app. The format
    is the same as in MegaGlass for macOS.
  - To lock, the app starts again: the keys, the file names and the images leave the memory.
    Transfers and syncs stop while the app is locked. A lock does not wait for an open dialog:
    when the quit does not end in 10 seconds, the process ends itself.
  - Sleep and hibernation: with "Lock when the PC sleeps or the session locks" on (the default),
    the app locks at once, before the PC sleeps, so that the keys are not in the memory of a
    sleeping PC and not in the hibernation file. The master key is kept out of the page file.
  - A removed or changed key file does not turn the lock off: the app stays locked and says so.
  - There is no way to get a forgotten app password back. "Forgot the Password" erases the data
    of MegaGlass on this PC; then you log in to MEGA again.
  - What it does not encrypt: your downloaded and synced files (they are your files, in your
    folders), and some preferences that the locked app must read: the notification-area icon,
    the start at sign-in, the encryption threads, the browser for other links, and the count of
    wrong passwords. Windows keeps the last folders of the file dialogs in its own records.
  - Clear text for a short time: a file that you preview, the parts of a video or audio file that
    you play, the data of the Bypass web views, and a thumbnail while the engine writes it. They
    are in the private folders of the app. The app removes them when you close the preview, at
    each start (also while it is locked), lock and quit, and when you sign out of Windows or
    shut the PC down. After a crash or a loss of power they stay until the next start.
  - When you turn the app lock on or off, the app removes the engine databases of the other kind,
    and the engine loads the account again from MEGA. Data that was on the disk in clear text
    before that can stay in free disk space.
  - The strength depends on your password: use a long one. Keep BitLocker (or Device encryption)
    on, too: it encrypts the full disk, also the data that the app lock does not cover, and the
    page file and the hibernation file, where Windows can write the memory of the app.
  - What the app lock cannot stop: a person who uses the PC while the app is unlocked, and a
    person who changes the program files of MegaGlass (or Windows) to record your password the
    next time you type it. Lock Windows when you leave the PC, and use BitLocker with a PIN.
- **Logout without network**: the app logs out on this PC and deletes the local cache. The session
  stays active on the MEGA server until it expires, or until you close it in MEGA on the web.
- **Caches**: thumbnails and previews are in `%LOCALAPPDATA%\MegaGlass\Cache`. A preview becomes
  viewable only after the SDK completes it. The app removes preview files when you close the
  preview, and removes leftovers from a crash at the next start. The engine keeps the parts of the
  media that you play in a cache in its data folder, in clear text. The app removes them at each
  start and quit, also without the app lock. While the app runs, the engine removes the parts that
  you did not play for 3 days, and **Clear cache** in Settings > Privacy removes them at once.
- **Dependencies**: built from source at pinned versions with vcpkg (curl with OpenSSL for TLS,
  HTTP and WebSocket only). The SDK authenticates the MEGA API by its pinned public key
  (`CURLOPT_PINNEDPUBLICKEY`). Transfer connections carry end-to-end encrypted data. The pins do
  not update automatically: see [scripts/ports](scripts/ports/README.md).

</details>

## Build

Requirements: Windows 10 or 11 x64, Visual Studio 2022 or its Build Tools with the
**Desktop development with C++** workload (MSVC, CMake, Ninja and the Windows SDK), the .NET 10
SDK, and git. The setup also needs Inno Setup 6 (`winget install JRSoftware.InnoSetup`).

```powershell
.\scripts\bootstrap.ps1      # MEGA SDK (pinned) with patches\, and SQLite3 Multiple Ciphers (pinned)
.\scripts\build-deps.ps1     # curl, OpenSSL, Crypto++, libsodium, libuv, ICU from source (long, once)
.\scripts\build-native.ps1   # build\native\MegaGlass.Native.dll: the SDK and the C interface for the app
.\scripts\build-app.ps1      # dist\win-x64\MegaGlass.exe, Native AOT, self-contained (-Setup builds the setup, -Exe the portable exe, -Run starts it)
```

`build-app.ps1` runs the first three scripts again. They do nothing when `Vendor\` already has the
pinned versions. The first dependency build takes about 45 minutes (ICU is most of it); `Vendor\`
then uses about 2 GB. For development, build and run the app with
`dotnet build src\MegaGlass -c Debug` once `build-native.ps1` has run.

`scripts\make-icon.py` draws the icons from `docs\logo.svg` (needs Pillow), and
`scripts\make-notices.py` writes `THIRD-PARTY-NOTICES.txt` from the license files of the
dependencies.

<details>
<summary><b>Tests and benchmark</b></summary>

```powershell
dotnet test tests\MegaGlass.Tests
```

The tests use xUnit, fake authentication and credentials, and fixed callback and file system
fixtures. They do not read a saved account, change the cloud, or change a real Credential Manager
item. Tests that start a real engine are in the `Engine` category (filter them out with
`--filter "Category!=Engine"`).

Engine check without the UI (crypto speed, 100 MB public test download, folder link):

```powershell
dotnet run -c Release --project tools\MegaGlass.Bench
```

The [Windows port notes](docs/WINDOWS_PORT_NOTES.md) map the macOS app to this one, list the
differences on purpose, and what is not checked yet.

</details>

<details>
<summary><b>Releases</b></summary>

Set `<Version>` in `src\MegaGlass\MegaGlass.csproj` and commit. Then run
`.\scripts\release.ps1 <version>`. It builds the app, the setup
`MegaGlass-windows-<version>-setup.exe` (`installer\MegaGlass.iss`, Inno Setup) and the portable
`MegaGlass-windows-<version>.exe` (`src\MegaGlass.Launcher`: the app folder, zipped, with its
SHA-256, unpacked on first run), writes `SHA256SUMS`, tags `v<version>` and publishes the GitHub
release (a pre-release while MegaGlass is alpha).

</details>

<details>
<summary><b>Performance</b></summary>

- **Desktop engine settings**: 8 download and 8 upload connections, 16 MB requests (the SDK's
  desktop values), more worker threads for chunk encryption and MAC (a setting, default 4).
- **Hardware AES**: Crypto++ uses AES-NI on every x64 CPU that has it (Ryzen 7 5800X3D:
  AES-128-CTR 2.3 GB/s; MEGA's 100 MB test file downloads in about 2.5 s on a fast line).
- **Native code**: the app is compiled ahead of time (Native AOT): no JIT at start. The engine
  is one native DLL with the static C runtime, so no Visual C++ Redistributable is needed.
- **Responsive UI**: the UI reads the engine only on background threads and keeps value copies of
  the nodes. The engine sorts folders in C++. Transfer callbacks are merged and shown about 6
  times each second. Lists are virtualized and thumbnails are decoded off the UI thread.
- **No background throttling while busy**: while transfers or syncs run, Windows power throttling
  (EcoQoS) is off for MegaGlass; the PC can still go to sleep.

</details>

<details>
<summary><b>Project layout</b></summary>

| Path | Contents |
|---|---|
| `native/` | MegaGlass.Native.dll: the flat C interface (`include/megaglass.h`), thumbnails with WIC, Media Foundation and Windows.Data.Pdf, Argon2id and the database key of the app lock |
| `src/MegaGlass/Engine` | P/Invoke layer, engine wrapper, async requests, node snapshots, thumbnails, Credential Manager, the vault of the app lock |
| `src/MegaGlass/Features` | Browser, transfers, sync, links, bypass, contacts, account, settings, preview, tray, security (app lock) |
| `src/MegaGlass/UI` | Window shell (sidebar), styles, platform helpers |
| `patches/` | SDK patches: local names in folder downloads; faster stream jumps; UTF-8 paths for the thumbnail processor (the SDK gives UTF-16 bytes on Windows); the toolset for Ninja and Visual Studio 2022 builds; no diagnostic events, journey ID or analytics tag; a new key for a resumed upload of a changed file; no CORS header on the local stream server |
| `scripts/` | Bootstrap, dependency build, native build, app build, icon, notices |
| `installer/` | The setup (Inno Setup): installs for the user with no administrator rights; its uninstaller also removes the link registrations and, on request, the data |
| `src/MegaGlass.Launcher` | The portable exe: carries the app and unpacks it on first run |
| `tests/`, `tools/` | xUnit tests; the engine benchmark |

Not included: File Explorer integration (overlay icons and context menus need a signed shell
extension), chat and meetings.

</details>

## License

MegaGlass is free software under the [GNU General Public License v3.0](LICENSE). It includes the
MEGA SDK (BSD 2-Clause) and other open-source libraries. Their licenses are in
[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt), which is next to `MegaGlass.exe` and shown in
Settings > About.

---

<sub>MegaGlass is an independent project. It is not affiliated with or endorsed by MEGA.</sub>
