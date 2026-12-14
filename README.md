<div align="center">

<img src="docs/logo.svg" width="96" alt="MegaGlass logo">

# MegaGlass

**Open-source MEGA cloud client for Android, macOS and Windows.**<br>
The official MEGA SDK with a native interface on each system. No ads, no analytics, no
diagnostics to MEGA.

[![Android 15+](https://img.shields.io/badge/Android-15%2B-3DDC84?logo=android&logoColor=white)](#download)
[![macOS 26+](https://img.shields.io/badge/macOS%2026%2B-Apple%20Silicon-000000?logo=apple&logoColor=white)](#download)
[![Windows 10 and 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?logo=windows&logoColor=white)](#download)
[![MEGA SDK](https://img.shields.io/badge/MEGA%20SDK-10.21.0-D21F24)](https://github.com/meganz/sdk)
[![Release](https://img.shields.io/github/v/release/Turtlecute33/MegaGlass?include_prereleases&color=D21F24)](https://github.com/Turtlecute33/MegaGlass/releases)
[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-blue)](LICENSE)

<img src="docs/banner.png" width="100%" alt="MegaGlass on macOS, Windows and Android: the Cloud Drive window, an open folder link, and the drive list on a phone. Synthetic data.">

</div>

## About

MegaGlass is an unofficial client for [MEGA](https://mega.io) cloud storage. The three apps use
the official MEGA C++ SDK, the same engine as the MEGA apps, with desktop transfer settings. Each
app has a native interface: Jetpack Compose with Material 3 Expressive on Android, SwiftUI with
Liquid Glass on macOS, and WinUI 3 on Windows. Chat and meetings are not included.

MegaGlass is alpha software. Keep a copy of important files.

## Features

- **Cloud drive**: browse, search, sort, label, move, copy and rename files and folders.
- **Clean up**: find files by type, size, video length, date and name, or find duplicate files,
  then move them to the rubbish bin.
- **Fast transfers**: 8 connections in each direction.
- **Sync**: two-way folder sync. One-way backup on macOS and Windows; camera uploads and offline
  files on Android.
- **Sharing**: public links, shared folders and contacts. MEGA links open in the app.
- **App lock**: on all three systems.
- **On the desktop**: open many MEGA links at the same time, `mega://` links, Bypass for links
  behind link protectors, and transfer status in the menu bar or the notification area.

Each app has the full list in its README: [Android](android/README.md#features),
[macOS](macos/README.md#features), [Windows](windows/README.md#features).

## Privacy

- No ads, no analytics and no telemetry in the apps. The Android app has no Google Play Services
  and connects only to MEGA.
- No diagnostic events or error reports go to MEGA. By default, the MEGA SDK sends them, with no
  setting to turn them off. A local patch stops them.
- Your files are encrypted on your device before upload.
- On Android, the session is encrypted with a key in the Android Keystore. On macOS and Windows,
  it is in the Keychain or the Credential Manager, and the app never stores your password.
- On macOS and Windows, Bypass sends protector links only to the services that you enable. It
  never sends your MEGA links.

The full details and the limits are in the README of each app:
[Android](android/README.md#privacy), [macOS](macos/README.md#privacy),
[Windows](windows/README.md#privacy).

## Download

**Android 15+ (arm64)**: the APK from
[Releases](https://github.com/Turtlecute33/MegaGlass/releases), or from
[Zapstore](https://zapstore.dev/apps/app.megaglass.android). Before you install, check
the signing certificate: its SHA-256 fingerprint is
`84c7ed6935e18d6e6aebc6e3c490e3aa5468974ee856baf1df979bda3c7b5241`
([how](android/README.md#download)).

**macOS 26+ (Apple Silicon)**:

```zsh
brew install --cask turtlecute33/tap/megaglass
```

Or download the disk image from [Releases](https://github.com/Turtlecute33/MegaGlass/releases).
Apple did not notarize the app: on the first start, go to **System Settings → Privacy &
Security** and click **Open Anyway** ([details](macos/README.md#install)).

**Windows 10 (2004) and 11 (x64)**: the setup or the portable exe from
[Releases](https://github.com/Turtlecute33/MegaGlass/releases). The app is not signed with a
code-signing certificate: if SmartScreen shows "Windows protected your PC", click **More info**,
then **Run anyway** ([details](windows/README.md#install)).

## Build

Each app builds on its own system, from its own folder:

| App | Needs | Build |
|---|---|---|
| [Android](android/README.md#build) | Android SDK (platform 37, NDK 28), JDK 21 | `scripts/bootstrap-sdk.sh`, `scripts/build-sdk.sh`, `./gradlew :app:assembleDebug` |
| [macOS](macos/README.md#build) | Apple Silicon, macOS 26, Command Line Tools | `./scripts/build-app.sh` |
| [Windows](windows/README.md#build) | Visual Studio 2022 C++ tools, .NET 10 SDK | `.\scripts\build-app.ps1` |

Each app builds the MEGA SDK and its dependencies from source, at pinned versions, with the
patches in its `patches/` folder.

<details>
<summary><b>Project layout</b></summary>

| Path | What it is |
|---|---|
| `android/` | The Android app: Kotlin, Jetpack Compose, the MEGA SDK through its Java bindings |
| `macos/` | The macOS app: Swift, SwiftUI, Swift Package Manager |
| `windows/` | The Windows app: C#, WinUI 3, .NET 10, and a native library (C++) around the MEGA SDK |
| `docs/` | The logo and the banner of this README |
| `zapstore.yaml` | The Zapstore listing of the Android app |

</details>

<details>
<summary><b>Releases</b> (maintainer)</summary>

Each app has its own version and its own tags: `android-v<version>`, `macos-v<version>` and
`windows-v<version>`.

- Android: build the signed APK (see [android/README.md](android/README.md#build)), then
  `gh release create android-v<version> <apk> --title "MegaGlass for Android <version>" --latest`.
  Then run `zsp publish` in the root folder to publish it on Zapstore.
- macOS: `macos/scripts/release.zsh <version>`. It also updates the Homebrew cask.
- Windows: `windows\scripts\release.ps1 <version>`.

The latest release of the repo is always an Android release, because APK updaters (Obtainium,
Fonte) read the latest release. Zapstore reads only the `android-v` releases (`release_filter` in
`zapstore.yaml`). The macOS and Windows scripts make releases that are not "latest". A release
script stops if any folder has changes that are not committed.

All releases of the three apps are in this repo, also the releases from before the merge.

</details>

## Known limitations

- Alpha software: keep a copy of important files.
- The macOS app is not notarized, and the Windows app is not code-signed.
- The MEGA SDK checks the pinned key of the MEGA API servers, but the transfer connections do not
  check TLS certificates, because the data is encrypted end to end. A full download checks the
  file MAC; streamed video and audio, thumbnails and previews have no MAC check.
- Chat and meetings are not included.

## License

[GPL-3.0](LICENSE). Each app ships the notices of the third-party code that it uses.

This repo was MegaGlass-macOS. In December 2026 the Android and Windows apps moved in, with their
history, to `android/` and `windows/`.

---

<sub>MegaGlass is an independent project. It is not made or endorsed by MEGA.</sub>
