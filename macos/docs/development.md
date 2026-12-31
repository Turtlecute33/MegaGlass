# Development

Notes for people who build or change MegaGlass for macOS. The build steps are in the
[README](../README.md#build).

## Tests and benchmark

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

The [stabilization report](MACOS_ALPHA_STABILIZATION_REPORT.md) has the build evidence,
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

## Performance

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

## Releases and signing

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

## Project layout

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
