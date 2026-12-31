<div align="center">

<img src="docs/logo.svg" width="96" alt="MegaGlass logo">

# MegaGlass

**Open-source MEGA client for Windows 10 and 11, with a native WinUI 3 interface.**<br>
An unofficial alternative to the MEGA desktop app, on the official MEGA SDK. No telemetry, no
diagnostics to MEGA.

[![Windows 10 2004+ and 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?logo=windows&logoColor=white)](#install)
[![MEGA SDK](https://img.shields.io/badge/MEGA%20SDK-10.21.0-D21F24)](https://github.com/meganz/sdk)
[![Release](https://img.shields.io/github/v/release/Turtlecute33/MegaGlass?filter=windows-v*&include_prereleases&color=D21F24)](https://github.com/Turtlecute33/MegaGlass/releases)
[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-blue)](LICENSE)

<img src="docs/banner.png" width="100%" alt="MegaGlass for Windows: an open folder link in the grid view, and a photo in a preview window. Synthetic data.">

[Install](#install) · [Features](#features) · [Privacy](#privacy) · [Uninstall](#uninstall) ·
[Build](#build)

</div>

## Why MegaGlass

[MEGA](https://mega.io) encrypts your files on your PC before the upload. But by default, its SDK
also sends diagnostic events and error reports to MEGA. MegaGlass is an unofficial MEGA client for
Windows 10 (2004) and Windows 11, x64, that is:

- **Quiet**: a local patch stops the diagnostic events and the error reports. The app has no
  telemetry.
- **Native**: WinUI 3 with Mica, in C# on .NET 10, with a notification-area icon.
- **Fast**: the official MEGA C++ SDK, the same engine as the MEGA apps, with desktop transfer
  settings.
- **Focused**: files, sync and sharing. Chat and meetings are not included.

Also on [macOS](../macos) and [Android](../android), in this repo.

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
[Releases](https://github.com/Turtlecute33/MegaGlass/releases) and run it. It installs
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

## Uninstall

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

The details of Bypass, the app lock, the caches, the crash dumps and the dependencies are in
[docs/security.md](docs/security.md).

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

The tests, the benchmark, the release steps, the performance notes and the project layout are in
[docs/development.md](docs/development.md).

## License

MegaGlass is free software under the [GNU General Public License v3.0](LICENSE). It includes the
MEGA SDK (BSD 2-Clause) and other open-source libraries. Their licenses are in
[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt), which is next to `MegaGlass.exe` and shown in
Settings > About.

---

<sub>MegaGlass is an independent project. It is not affiliated with or endorsed by MEGA. More
open-source apps by Turtlecute: <a href="https://apps.turtlecute.org">apps.turtlecute.org</a>.</sub>
