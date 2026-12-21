<div align="center">

<img src="docs/logo.svg" width="96" alt="MegaGlass logo">

# MegaGlass

**Open-source MEGA cloud client for the Mac.**<br>
Native, fast and private, with a Liquid Glass interface. No telemetry in the app.

[![macOS 26+](https://img.shields.io/badge/macOS%2026%2B-Apple%20Silicon-000000?logo=apple&logoColor=white)](#install)
[![MEGA SDK](https://img.shields.io/badge/MEGA%20SDK-10.21.0-D21F24)](https://github.com/meganz/sdk)
[![Release](https://img.shields.io/github/v/release/Turtlecute33/MegaGlass?filter=macos-v*&include_prereleases&color=D21F24)](https://github.com/Turtlecute33/MegaGlass/releases)
[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-blue)](LICENSE)

<img src="docs/banner.png" width="100%" alt="MegaGlass for Mac: Cloud Drive window, menu bar status and video preview">

</div>

## About

MegaGlass is an unofficial client for [MEGA](https://mega.io) cloud storage on macOS 26 and
later. It uses the official MEGA C++ SDK, the same engine as the MEGA desktop and mobile apps,
with desktop transfer settings. The interface is SwiftUI. Chat and meetings are not included.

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

<details>
<summary><b>Uninstall</b></summary>

1. Log out in MegaGlass. An uninstall does not end the session on the MEGA server.
2. Run `brew uninstall --zap --cask megaglass`. This also deletes the session token and the
   Bypass API keys from the login Keychain. With the app lock on, they are in
   `~/Library/Application Support/MegaGlass`, which the command deletes too.

Without Homebrew, delete the app and the folder `~/Library/Application Support/MegaGlass`.
Then, in Keychain Access, delete the items `app.megaglass.session`, `app.megaglass.bypass` and
`app.megaglass.lock` (the sign that the app lock is on; it holds no secret).

</details>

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

<details>
<summary><b>Privacy and security details</b></summary>

- **Bypass**: it opens each protector link and its result pages from your internet address. It
  sends the link, and each link that a locker gives back (not the MEGA links), to the enabled
  third-party services, and loads their pages. These services have their own privacy policies.
  The rip.linkvertise.lol service uses the API host trw.lat. Links from the clipboard watch and
  the browser router go to Bypass with no other step. An API key goes only to its own API host,
  never on a redirect to another host. The izen.lol page gets your izen.lol key in its address.
- **Local network**: Bypass blocks addresses on this Mac and on the local network, by number or
  by local name (such as `.local`), also for the requests of a web page. It cannot block a public
  name that points to them.
- **Clipboard watch**: the app reads a copy only when macOS finds a web address in it. macOS
  gives that answer without the text.
- **App lock**: it is off until you turn it on. It protects the data when somebody has your Mac
  or a copy of its disk, and the app is locked or not running.
  - What it encrypts: the session token, the API keys, the settings, the list of open links,
    the engine databases (they contain your file names) and the thumbnail cache.
  - How: your password makes a key with Argon2id (256 MiB of memory, 4 passes, a random salt).
    That key wraps a random 256-bit master key with AES-256-GCM. Files are sealed with
    AES-256-GCM, each with its own key (HKDF-SHA256), and padded to hide their exact size. The
    databases use ChaCha20-Poly1305 for each page (SQLite3 Multiple Ciphers), also in the
    write-ahead log. The password and the keys are never written to disk.
  - To lock, the app starts again: the keys, the file names and the images leave the memory.
    Transfers and syncs stop while the app is locked.
  - There is no way to get a forgotten app password back. "Forgot the Password" erases the data
    of MegaGlass on this Mac, also the setup of your syncs; then you log in to MEGA again.
  - A change of the password keeps the same keys. If another person knows the old password and
    can have an old copy of the files, turn the app lock off and on: this makes new keys.
  - If somebody removes or changes the key file of the app lock, the app does not start with
    no lock: it stays locked and tells you. A sign in the Keychain (it holds no secret) says
    that the lock is on. A sealed file that was changed is removed, with a message.
  - What it does not encrypt: your downloaded and synced files (they are your files, in your
    folders). These preferences stay readable, because the locked app needs them: the menu bar
    item, the number of encryption threads, the browsers for other links, the number of wrong
    passwords, and the mark that a saved login must not start. Window positions stay, too.
  - Clear text for a short time: a file that you preview with Quick Look, the parts of a video
    or audio file that you play, and a thumbnail while the engine writes it. They are in the
    private folders of the app. The app removes them when you close the preview, and at each
    start (also while it is locked), lock and quit. After a crash or a loss of power they stay
    until the next start of the app.
  - What the app removes outside its folders at each start, lock and quit: the last folders of
    the file dialogs in the preferences, and its HTTP storage. It does not let macOS keep the
    state of its windows (their titles are names of folders and files). The app writes no log.
    macOS can keep a list of download times (the quarantine list, with no file names), and a
    crash report of the app has no file content.
  - When you turn the app lock on or off, the app removes the engine databases and the
    thumbnails of the other kind, and the engine loads the account again from MEGA. Data that
    was on the disk in clear text before that can stay in free disk space, in local snapshots
    and in backups made before.
  - The strength depends on your password: use a long one. Keep FileVault on, too: it encrypts
    the full disk, also the data that the app lock does not cover. The app lock does not
    protect against a person who can change the app or the system on your Mac, and it does not
    protect the data while the app is unlocked.
- **Backups**: the list of open links (with their keys) is not in backups.
- **No App Sandbox**: the MEGA SDK opens sync, backup and download folders by their plain path,
  at any time and after a restart. A sandboxed app needs a security-scoped bookmark for each of
  these folders, and the SDK does not use them. The app has the hardened runtime and runs with
  the rights of your user.
- **Logout without network**: the app logs out on this Mac and deletes the local cache. The
  session stays active on the MEGA server until it expires, or until you close it in MEGA on the
  web.
- **Caches**: thumbnails and previews use private cache folders. A preview becomes viewable only
  after the SDK completes it. The app removes preview files when you close the preview, and
  removes leftovers from a crash at the next start. At logout, the app removes the account
  thumbnails after the pending SDK writes finish. The engine keeps the parts of the media that
  you play in a cache in its data folder, in clear text. Without the app lock, it removes the
  parts that you did not play for 3 days, and **Clear Cache** in Settings > Privacy removes them
  at once; with the app lock, the app removes them at each start, lock and quit.
- **Dependencies**: built from source at pinned versions, not from MEGA's prebuilt binaries
  (those have curl 8.1.2 and libsodium 1.0.16). curl 8.23.0 uses OpenSSL 3.6.5 for TLS and has
  only the HTTP and WebSocket protocols. The SDK authenticates the MEGA API by its pinned public
  key (`CURLOPT_PINNEDPUBLICKEY`). Transfer connections carry end-to-end encrypted data and do
  not check certificates. The pins do not update automatically: see
  [scripts/ports](scripts/ports/README.md).

</details>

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

<details>
<summary><b>Tests and benchmark</b></summary>

```zsh
./scripts/test.sh
```

The tests use Swift Testing, mock authentication and credentials, and fixed callback and file
system fixtures. They do not read a saved account, change the cloud, or change a real Keychain
item. In a restricted build environment, pass `--disable-sandbox -j 4` to SwiftPM.

Engine check without the UI (crypto speed, 100 MB public test download, folder link):

```zsh
SDKROOT=/Library/Developer/CommandLineTools/SDKs/MacOSX26.5.sdk swift run -c release megaglass-bench
```

With `--lock`, the bench first checks the database encryption of the app lock: it loads MEGA's
public test folder without a key and with a key, and looks for the file names in the files
that the engine wrote. Then it runs the other checks with the key.

The [stabilization report](docs/MACOS_ALPHA_STABILIZATION_REPORT.md) has the build evidence,
the open risks and the manual beta gates. The screenshot driver is a separate tool and uses a
saved account.

App lock check with the real app and no account, in a data folder of its own. The app starts
five times: unlock and change of password, lock off, lock on (with a key in the Keychain, settings
and clear cache files to move), lock, and "Forgot the Password". It uses Keychain items of its
own (`app.megaglass.locktest.*`) and removes them. The log has one PASS or FAIL line for each check:

```zsh
swift build --product MegaGlass -Xswiftc -DMEGAGLASS_TESTS
MEGAGLASS_TEST_DATA=/tmp/megaglass-lock/data MEGAGLASS_TEST_OUTPUT=/tmp/megaglass-lock/out \
  MEGAGLASS_TEST_LOCK_PASSWORD="a test password" .build/out/Products/Debug/MegaGlass
```

Make the two folders first. The log and the window images are in the output folder.

</details>

<details>
<summary><b>Performance</b></summary>

- **Desktop engine settings**: the SDK Swift package uses the iOS `config.h`, with 3 upload and
  4 download connections and 2 MB requests. MegaGlass uses the desktop values: 8 and 8
  connections, 16 MB requests.
- **Hardware AES on all Apple Silicon chips**: stock Crypto++ 8.9 uses the ARMv8 AES unit only
  for the "Apple M1" CPU name. MegaGlass builds Crypto++ with MEGA's patch. On an M5:
  AES-128-CTR 12.7 GB/s, CBC-MAC 1.3 GB/s.
- **More worker threads** for chunk encryption and MAC (a setting, default 4).
- **Responsive UI**: the UI reads the engine only on background queues and keeps copies of the
  nodes. The engine sorts folders in C++. The app merges transfer callbacks and shows them about
  6 times each second. It decodes thumbnails off the main thread and keeps them in a cache.

</details>

<details>
<summary><b>Releases and signing</b></summary>

- **Release**: set the version in `Resources/Info.plist` and commit. Then run
  `./scripts/release.zsh <version>`. It builds the signed app and the disk image and publishes
  the GitHub release. `scripts/update-tap.zsh` then points the cask in
  [homebrew-tap](https://github.com/Turtlecute33/homebrew-tap) to it.
- **Signing identity**: run `scripts/make-signing-identity.zsh` one time. It makes the stable
  self-signed identity that `build-app.sh` uses. Back up
  `~/.config/megaglass/macos-signing.keychain-db`. macOS asks before `build-app.sh` reads the
  keychain password: click **Allow**, not **Always Allow**. The signing keychain locks again
  after the build.
- **Older signing keychain**: if an older `make-signing-identity.zsh` made it, do this one time.
  In Keychain Access (login keychain), open the item "MegaGlass macOS signing keychain" (Where:
  `megaglass-macos-signing`). Select Access Control, then "Confirm before allowing access".
  Remove `security` from the list and click Save Changes.
- **Notarized app**: set `MEGAGLASS_SIGN_IDENTITY` (a Developer ID Application identity) and
  `MEGAGLASS_NOTARY_PROFILE` (a `notarytool store-credentials` profile).
- **No identity**: the app is signed ad hoc. After each rebuild, macOS can ask one time for
  Keychain access to the saved session. Select **Always Allow**.

</details>

<details>
<summary><b>Project layout</b></summary>

| Path | Contents |
|---|---|
| `Package.swift` | SDK targets (desktop settings, sync on), bridge, app, bench |
| `Sources/MEGABridge` | Objective-C++: sync and backup API, thumbnail processor, engine tuning, Argon2id and the database key of the app lock |
| `Sources/MegaGlass/Engine` | SDK wrapper, async requests, node snapshots, thumbnails, the vault of the app lock |
| `Sources/MegaGlass/Features` | Browser, transfers, sync, links, contacts, account, settings, preview, app lock |
| `patches/` | SDK patches: logout signature with sync on; sync safety (failed folder listings, changed volumes); local names in folder downloads; no diagnostic events, journey ID or analytics tag; a new key for a resumed upload of a changed file; no CORS header on the local stream server; a fast start of a stream after a jump; engines deleted on a background queue, never on their own thread |
| `scripts/` | Bootstrap, dependency build, app build, icon, signing identity, release, tap |

Not included: Finder integration (it needs Xcode and a paid developer account), chat and
meetings.

</details>

## License

MegaGlass is free software under the [GNU General Public License v3.0](LICENSE). It includes the
MEGA SDK (BSD 2-Clause) and other open-source libraries. Their licenses are in
[Resources/ThirdPartyNotices.txt](Resources/ThirdPartyNotices.txt). The app (Settings > General)
and the disk image include this file.

---

<sub>MegaGlass is an independent project. It is not affiliated with or endorsed by MEGA.</sub>
