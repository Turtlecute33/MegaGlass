# Development

## Native SDK changes

- `patches/mega-sdk-android-request-size.patch`: the SDK limits each transfer request to 2 MB on
  Android. The patch scales the limit with device RAM (up to 16 MB, the desktop value). This
  decreases the overhead of each request on fast connections.
- `patches/mega-sdk-android-copy-errors.patch`: a copy through the Android file wrapper fails
  when a read, write or truncate fails. A rename that falls back to copy and delete then keeps the
  source.
- `patches/mega-sdk-android-path-sync.patch`: the SDK accepts a real path as the folder of a sync.
  Without it, the SDK on Android accepts only `content://` folders, which this app does not use.
- `patches/mega-sdk-android-scan-size.patch`: the sync scan gives each file its own size, not
  the size of its folder. Before, the scan could not reuse a fingerprint and read each file again
  at each scan.
- `patches/mega-sdk-device-id.patch`: adds `MegaApi::setStatsId`, so that the app can give the
  SDK a random device ID. The SDK does not read the Android ID.
- `patches/mega-sdk-folder-download-names.patch`: the files inside a downloaded folder get the
  same safe names as a single download (no direction marks, at most 240 bytes).
- `patches/mega-sdk-java-factory-ownership.patch`: marks allocating JNI factories and album
  getters as owners of their native results, so that Java can release them safely.
- `patches/mega-sdk-no-events.patch`: the SDK does not send its diagnostic events and reports
  to MEGA, it does not keep the journey ID, and it does not tag new nodes for analytics.
- `patches/mega-sdk-stream-no-cors.patch`: the local stream server does not send
  `Access-Control-Allow-Origin: *`, so a web page cannot read the decrypted stream.
- `patches/mega-sdk-upload-new-key.patch`: when a cached upload resumes and the local file has
  changed, the SDK makes a new key and IV, so the two contents are not encrypted with one
  keystream.
- `patches/mega-sdk-user-agent.patch`: the SDK puts only "Android" in the user agent, and not
  the kernel release and the CPU architecture.
- libmega.so exports only its JNI functions (`scripts/libmega.map`), and its relative
  relocations are packed (RELR). The linker can then remove unused code: the library is about
  25 MB and not 33 MB (estimate).
- `scripts/ports/`: pinned native dependency updates, with upstream provenance and licenses.
  The native build records versions and a binary digest. Gradle rejects artifacts that do not
  match.
- The app sets 8 parallel connections in each direction (SDK mobile default: 4 down, 3 up). This
  is the "Fast transfers" setting.
- Crypto++ and OpenSSL are built with the ARMv8 AES, PMULL and SHA instructions. The libraries
  select them at run time.
- All native code is built with BTI and PAC branch protection. libmega.so has the BTI note, so
  Android enforces BTI for it on devices that support it. The link stops if an object has no
  BTI note.

## Project layout

- `sdk/`: SDK bindings (`src/main/java` is generated, `src/main/glue` is hand-written).
- `app/src/main/kotlin/app/megaglass/android/core`: SDK wrapper, session, transfers, storage.
- `app/src/main/kotlin/app/megaglass/android/ui`: theme, shared components, navigation.
- `app/src/main/kotlin/app/megaglass/android/feature`: one package for each feature.
- `scripts/fetch-icons.py`: makes the Material Symbols drawables again.

## Tests

After you build the native SDK, run the JVM regression tests, lint and the two application
builds:

```sh
./gradlew :app:testDebugUnitTest :app:lintDebug :sdk:lintDebug \
  :app:assembleDebug :app:assembleRelease
```

With an Android 15 or later arm64 emulator connected, run
`./gradlew :app:connectedDebugAndroidTest`. These tests use isolated fixture data and do not
need a MEGA account. Workflows that need a login still need a dedicated test account.

The [alpha audit](ALPHA_AUDIT.md) lists the fixes and the remaining test gaps. The
[validation record](ALPHA_AUDIT_VALIDATION.md) is a snapshot of the 2026-10-15 run. Each
native build records its versions and digests in `sdk/src/main/assets/mega-build.properties`.
