<div align="center">

<img src="macos/docs/logo.svg" width="96" alt="MegaGlass logo">

# MegaGlass

**Open-source MEGA cloud client for Android, macOS and Windows.**<br>
Native on each system, fast and private. No telemetry in the apps.

[![Android 15+](https://img.shields.io/badge/Android-15%2B-3DDC84?logo=android&logoColor=white)](android)
[![macOS 26+](https://img.shields.io/badge/macOS%2026%2B-Apple%20Silicon-000000?logo=apple&logoColor=white)](macos)
[![Windows 10 and 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?logo=windows&logoColor=white)](windows)
[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-blue)](LICENSE)

<img src="macos/docs/banner.png" width="100%" alt="MegaGlass for Mac: Cloud Drive window, menu bar status and video preview. Synthetic data.">

</div>

## About

MegaGlass is an unofficial client for [MEGA](https://mega.io) cloud storage. Each app uses the
official MEGA C++ SDK, the same engine as the MEGA apps, with desktop transfer settings. Each app
has a native interface: Jetpack Compose on Android, SwiftUI on macOS and WinUI 3 on Windows. Chat
and meetings are not included.

MegaGlass is alpha software. Keep a copy of important files.

## Apps

| Folder | Runs on | Install |
|---|---|---|
| [android](android) | Android 15+, arm64 | The APK from [Releases](https://github.com/Turtlecute33/MegaGlass/releases), or [Zapstore](https://zapstore.dev/apps/app.megaglass.android) |
| [macos](macos) | macOS 26+, Apple Silicon | `brew install --cask turtlecute33/tap/megaglass`, or the disk image from Releases |
| [windows](windows) | Windows 10 (2004) and 11, x64 | The setup or the portable exe from Releases |

Each folder has its own README: features, privacy, build and tests.

## Releases

Each app has its own version and its own tags: `android-v<version>`, `macos-v<version>` and
`windows-v<version>`.

- Android: build the signed APK (see [android/README.md](android/README.md)), then
  `gh release create android-v<version> <apk> --title "MegaGlass for Android <version>" --latest`.
- macOS: `macos/scripts/release.zsh <version>`. It also updates the Homebrew cask.
- Windows: `windows\scripts\release.ps1 <version>`.

The latest release of the repo is always an Android release, because Zapstore and APK updaters
(Obtainium, Fonte) read the latest release. The macOS and Windows scripts make releases that are
not "latest". A release script stops if any folder has changes that are not committed.

The tags `v0.1.0` to `v0.2.11` are the macOS releases from before the merge. The older Android
releases stay in the archived repo
[MegaGlass-Android](https://github.com/Turtlecute33/MegaGlass-Android).

## History

This repo was MegaGlass-macOS. In December 2026 the Android and Windows apps moved in, with their
history, to `android/` and `windows/`.

## License

[GPL-3.0](LICENSE). Each app ships the notices of the third-party code that it uses.

---

<sub>MegaGlass is an independent project. It is not made or endorsed by MEGA.</sub>
