<div align="center">

<img src="docs/logo.svg" width="96" alt="MegaGlass logo">

# MegaGlass

**Open-source MEGA client for Android, macOS and Windows.**<br>
An unofficial alternative to the MEGA apps: the official MEGA SDK with a native interface on each
system. No ads, no analytics, no diagnostics to MEGA.

[![Android 15+](https://img.shields.io/badge/Android-15%2B-3DDC84?logo=android&logoColor=white)](#android)
[![macOS 26+](https://img.shields.io/badge/macOS%2026%2B-Apple%20Silicon-000000?logo=apple&logoColor=white)](#macos)
[![Windows 10 and 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?logo=windows&logoColor=white)](#windows)
[![MEGA SDK](https://img.shields.io/badge/MEGA%20SDK-10.21.0-D21F24)](https://github.com/meganz/sdk)
[![Release](https://img.shields.io/github/v/release/Turtlecute33/MegaGlass?include_prereleases&color=D21F24)](https://github.com/Turtlecute33/MegaGlass/releases)
[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-blue)](LICENSE)

<img src="docs/banner.png" width="100%" alt="MegaGlass on macOS, Windows and Android: the Cloud Drive window, an open folder link, and the drive list on a phone. Synthetic data.">

[Download](#download) · [Features](#features) · [Security](#security) · [Privacy](#privacy) ·
[Limits](#limits) · [Build](#build)

</div>

## Why MegaGlass

[MEGA](https://mega.io) encrypts your files on your device before the upload. But by default, its SDK
also sends diagnostic events and error reports to MEGA, with no setting to turn them off. MegaGlass
gives you the same storage in an app that is:

- **Quiet**: a local patch stops the diagnostic events and the error reports.
- **Native**: Jetpack Compose with Material 3 Expressive on Android, SwiftUI with Liquid Glass on
  macOS, and WinUI 3 on Windows.
- **Compatible**: the official MEGA C++ SDK does the encryption and the transfers, as in the MEGA
  apps.
- **Focused**: files, sync and sharing. Chat and meetings are not included.

**Keep a copy of important files.**

## Features

- **Cloud drive**: browse, search, sort, label, move, copy and rename files and folders.
- **Clean up**: find files by type, size, video length, date and name, or find duplicate files. Then
  move them to the rubbish bin.
- **Fast transfers**: 8 connections in each direction.
- **Sync**: two-way folder sync. One-way backup on macOS and Windows.
- **Photos and offline files** on Android: a timeline, albums and camera uploads.
- **Sharing**: public links, shared folders and contacts. MEGA links open in the app.
- **App lock** on all three systems.
- **On the desktop**: open many MEGA links at the same time, and see the transfers in the menu bar or
  the notification area. Bypass finds the MEGA links behind link protectors.

The full lists: [Android](android/README.md#features), [macOS](macos/README.md#features),
[Windows](windows/README.md#features).

## Security

| Risk | What MegaGlass does |
| --- | --- |
| A person who reads your cloud files | The MEGA SDK encrypts the files on your device before the upload. |
| A stolen session | On Android, a key in the Android Keystore encrypts the session. On macOS and Windows, the session is in the Keychain or the Credential Manager. The desktop apps never store your password. |
| Another person at your device | An app lock. On macOS and Windows, it also encrypts the data that the app keeps. |
| A false MEGA server | The SDK checks the pinned key of the MEGA API servers. |
| Old native libraries | Each app builds the MEGA SDK and its dependencies from source, at pinned versions. |

One limit comes from the design of the MEGA SDK: the transfer connections do not check TLS
certificates, because the data is encrypted end to end. An attacker on your network cannot read your
files, but can change data on the way. A full download checks the file MAC and fails. Streamed video
and audio, thumbnails and previews have no MAC check.

## Privacy

- **No ads, no analytics, no telemetry** in the apps. The Android app has no Google Play Services.
- **Hosts**: the Android app connects only to MEGA. On macOS and Windows, Bypass also connects to the
  link services that you enable. It never sends them your MEGA links.
- **No diagnostics to MEGA**: no diagnostic events and no error reports.

The full details are in the README of each app: [Android](android/README.md#privacy),
[macOS](macos/README.md#privacy), [Windows](windows/README.md#privacy).

## Limits

- On Android, two-way sync is not tested with a real account yet. A two-way sync also deletes files:
  try it first with a folder that you have a copy of.
- Apple did not notarize the macOS app, and the Windows app has no code-signing certificate.

## Download

Each app has its own version and its own releases. Report problems in
[Issues](https://github.com/Turtlecute33/MegaGlass/issues).

### Android

<a href="https://fonte.turtlecute.org/add/#https://github.com/Turtlecute33/MegaGlass"><img src="https://fonte.turtlecute.org/badge/get-it-on-fonte.svg" alt="Get MegaGlass on Fonte" height="80"></a>

[Fonte](https://github.com/Turtlecute33/Fonte) installs MegaGlass from this repository and keeps it up
to date. You can also get the APK from [Releases](https://github.com/Turtlecute33/MegaGlass/releases)
or from [Zapstore](https://zapstore.dev/apps/app.megaglass.android). The app needs Android 15 or later
and an arm64 phone.

Before you install, check the signing certificate. Its SHA-256 fingerprint is:

```text
84c7ed6935e18d6e6aebc6e3c490e3aa5468974ee856baf1df979bda3c7b5241
```

Compare it with the output of `apksigner verify --print-certs <file>.apk`, or use AppVerifier.
Do not install an APK with a different certificate.

### macOS

macOS 26 or later, on Apple Silicon:

```zsh
brew install --cask turtlecute33/tap/megaglass
```

Or download the disk image from [Releases](https://github.com/Turtlecute33/MegaGlass/releases). On the
first start, go to **System Settings → Privacy & Security** and click **Open Anyway**
([details](macos/README.md#install)).

### Windows

Windows 10 (2004) and 11, x64: get the setup or the portable exe from
[Releases](https://github.com/Turtlecute33/MegaGlass/releases). If SmartScreen shows "Windows
protected your PC", click **More info**, then **Run anyway** ([details](windows/README.md#install)).

## Build

Each app builds on its own system, from its own folder:

| App | Needs | Build |
|---|---|---|
| [Android](android/README.md#build) | Android SDK (platform 37, NDK 28), JDK 21 | `scripts/bootstrap-sdk.sh`, `scripts/build-sdk.sh`, `./gradlew :app:assembleDebug` |
| [macOS](macos/README.md#build) | Apple Silicon, macOS 26, Command Line Tools | `./scripts/build-app.sh` |
| [Windows](windows/README.md#build) | Visual Studio 2022 C++ tools, .NET 10 SDK | `.\scripts\build-app.ps1` |

The patches to the MEGA SDK are in the `patches/` folder of each app. The project layout and the
release steps are in [docs/development.md](docs/development.md).

## License

MegaGlass is free software under the [GNU General Public License v3.0](LICENSE). Each app ships the
notices of the third-party code that it uses.

---

<sub>MegaGlass is an independent project. It is not made by, affiliated with or endorsed by MEGA. More
open-source apps by Turtlecute: <a href="https://apps.turtlecute.org">apps.turtlecute.org</a>.</sub>
