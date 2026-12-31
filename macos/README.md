<div align="center">

<img src="docs/logo.svg" width="96" alt="MegaGlass logo">

# MegaGlass

**Open-source MEGA client for macOS, with a native Liquid Glass interface.**<br>
An unofficial alternative to the MEGA desktop app, on the official MEGA SDK. No telemetry, no
diagnostics to MEGA.

[![macOS 26+](https://img.shields.io/badge/macOS%2026%2B-Apple%20Silicon-000000?logo=apple&logoColor=white)](#install)
[![MEGA SDK](https://img.shields.io/badge/MEGA%20SDK-10.21.0-D21F24)](https://github.com/meganz/sdk)
[![Release](https://img.shields.io/github/v/release/Turtlecute33/MegaGlass?filter=macos-v*&include_prereleases&color=D21F24)](https://github.com/Turtlecute33/MegaGlass/releases)
[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-blue)](LICENSE)

<img src="docs/banner.png" width="100%" alt="MegaGlass for Mac: Cloud Drive window, menu bar status and video preview">

[Install](#install) · [Features](#features) · [Privacy](#privacy) · [Uninstall](#uninstall) ·
[Build](#build)

</div>

## Why MegaGlass

[MEGA](https://mega.io) encrypts your files on your Mac before the upload. But by default, its SDK
also sends diagnostic events and error reports to MEGA. MegaGlass is an unofficial MEGA client for
macOS 26 and later that is:

- **Quiet**: a local patch stops the diagnostic events and the error reports. The app has no
  telemetry.
- **Native**: SwiftUI with Liquid Glass, a menu bar item and Quick Look.
- **Fast**: the official MEGA C++ SDK, the same engine as the MEGA apps, with desktop transfer
  settings.
- **Focused**: files, sync and sharing. Chat and meetings are not included.

Also on [Android](../android) and [Windows](../windows), in this repo.

## Features

- **Cloud Drive**: list and grid views, thumbnails, search, sort, labels, favourites, Recents,
  Backups, Rubbish Bin and file versions.
- **Clean Up**: find the files in a folder and its subfolders by type, size, video or audio
  length, date and name (for example, videos shorter than 30 seconds), or find duplicate files.
  Check the list, then move the files to the Rubbish Bin.
- **Fast transfers**: 8 connections in each direction and hardware AES on all Apple Silicon
  chips. Pause, resume, retry and move to top.
- **Previews**: Quick Look, and video and audio streaming.
- **MEGA links**: open many file and folder links at the same time, with or without an account.
  Download them or import them to your Cloud Drive. Password-protected links work too.
- **Links from the browser**: `mega://` links, drag and drop, an opt-in clipboard watch and an
  optional browser router. MEGA and protector links open here, all other links go to your
  browser.
- **Bypass**: opens links behind link protectors and shorteners. It asks you only when all
  services fail.
- **Sync and backup**: two-way sync and one-way backup, with issue reports.
- **Sharing**: public links (expiry date and password on Pro), shared folders and contacts.
- **Account**: storage and transfer quota, two-factor authentication and password change.
- **Menu bar**: transfer and sync status. Transfers and syncs continue when you close the window.
- **App lock**: an app password encrypts the data that MegaGlass keeps on this Mac (the limits
  are in Privacy). The app asks for it at each start, and it can lock when the Mac sleeps or
  the screen locks.

## Install

```zsh
brew install --cask turtlecute33/tap/megaglass
```

Or download the disk image (`MegaGlass-macos-<version>.dmg`) from
[Releases](https://github.com/Turtlecute33/MegaGlass/releases) and drag MegaGlass to Applications. To update, run `brew upgrade`.

MegaGlass is alpha software. Keep a copy of important files.

The app is signed, but Apple did not notarize it. On the first start, macOS blocks it. Click
**Done**, then go to **System Settings → Privacy & Security** and click **Open Anyway**. All
releases have the same signing identity, so macOS keeps this approval after `brew upgrade`. If you
update from a new disk image, do this again.

## Uninstall

1. Log out in MegaGlass. An uninstall does not end the session on the MEGA server.
2. Run `brew uninstall --zap --cask megaglass`. This also deletes the session token and the
   Bypass API keys from the login Keychain. With the app lock on, they are in
   `~/Library/Application Support/MegaGlass`, which the command deletes too.

Without Homebrew, delete the app and the folder `~/Library/Application Support/MegaGlass`.
Then, in Keychain Access, delete the items `app.megaglass.session`, `app.megaglass.bypass` and
`app.megaglass.lock` (the sign that the app lock is on; it holds no secret).

## Privacy

- No telemetry or analytics in the app.
- No diagnostic events or error reports go to MEGA. By default, the MEGA SDK sends them, with no
  setting to turn them off, and some contain file keys, fingerprints and MACs. A local patch stops
  them. The SDK also does not keep the journey ID that the server can send, so the API requests
  do not include it. New files and folders go without the analytics tag that tells MEGA how the
  operation started (upload, import or copy).
- Your files are encrypted on your Mac before upload.
- The session token and the API keys are in the login Keychain. The app never stores your
  password.
- With the app lock on (Settings > Security), the data of MegaGlass on this Mac is encrypted
  with a key from your app password, and the Keychain has no copy of the token and the keys.
- Copied MEGA links stay on this Mac (no Universal Clipboard). Clipboard history apps see them
  as concealed.
- Bypass sends protector links only to the services that you enable. It never sends your MEGA
  links.

The details of Bypass, the app lock, the caches and the dependencies, and the reason for no App
Sandbox, are in [docs/security.md](docs/security.md).

## Build

Requirements: Apple Silicon, macOS 26 or later, Command Line Tools, and Homebrew packages
`cmake pkgconf autoconf automake libtool icu4c@78`.

```zsh
./scripts/bootstrap.sh    # MEGA SDK (pinned), patches, ICU headers, desktop config.h, SQLite3 Multiple Ciphers
./scripts/build-deps.sh   # curl, OpenSSL, Crypto++, libsodium, libuv from source (a few minutes)
./scripts/build-app.sh    # build/app.noindex/MegaGlass.app (--install copies it to /Applications)
```

`build-app.sh` runs the first two scripts again. They do nothing when `Vendor/` already has the
pinned versions.

The macOS 27 SDK declares SwiftUI `@State` as a macro, and its plugin ships only with Xcode.
Without Xcode, `build-app.sh` uses the macOS 26.5 SDK from the Command Line Tools.

The tests, the benchmark, the performance notes, the release steps and the project layout are in
[docs/development.md](docs/development.md).

## License

MegaGlass is free software under the [GNU General Public License v3.0](LICENSE). It includes the
MEGA SDK (BSD 2-Clause) and other open-source libraries. Their licenses are in
[Resources/ThirdPartyNotices.txt](Resources/ThirdPartyNotices.txt). The app (Settings > General)
and the disk image include this file.

---

<sub>MegaGlass is an independent project. It is not affiliated with or endorsed by MEGA. More
open-source apps by Turtlecute: <a href="https://apps.turtlecute.org">apps.turtlecute.org</a>.</sub>
