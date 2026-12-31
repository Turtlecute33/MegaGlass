# Development

## Project layout

| Path | What it is |
|---|---|
| `android/` | The Android app: Kotlin, Jetpack Compose, the MEGA SDK through its Java bindings |
| `macos/` | The macOS app: Swift, SwiftUI, Swift Package Manager |
| `windows/` | The Windows app: C#, WinUI 3, .NET 10, and a native library (C++) around the MEGA SDK |
| `docs/` | The logo and the banner of the README, and this file |
| `zapstore.yaml` | The Zapstore listing of the Android app |

This repo was MegaGlass-macOS. In December 2026 the Android and Windows apps moved in, with their
history, to `android/` and `windows/`.

The notes for the Android app are in [android/docs/development.md](../android/docs/development.md).

## Releases

These steps are for the maintainer. Each app has its own version and its own tags:
`android-v<version>`, `macos-v<version>` and `windows-v<version>`.

- Android: build the signed APK (see [android/README.md](../android/README.md#build)), then
  `gh release create android-v<version> <apk> --title "MegaGlass for Android <version>" --latest`.
  Then run `zsp publish` in the root folder to publish it on Zapstore.
- macOS: `macos/scripts/release.zsh <version>`. It also updates the Homebrew cask.
- Windows: `windows\scripts\release.ps1 <version>`.

The latest release of the repo is always an Android release, because APK updaters (Obtainium,
Fonte) read the latest release. Zapstore reads only the `android-v` releases (`release_filter` in
`zapstore.yaml`). The macOS and Windows scripts make releases that are not "latest". A release
script stops if any folder has changes that are not committed.

All releases of the three apps are in this repo, also the releases from before the merge.
