# Development

Notes for people who build or change MegaGlass for Windows. The build steps are in the
[README](../README.md#build).

## Tests and benchmark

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

The [Windows port notes](WINDOWS_PORT_NOTES.md) map the macOS app to this one, list the
differences on purpose, and what is not checked yet.

## Releases

Set `<Version>` in `src\MegaGlass\MegaGlass.csproj` and commit. Then run
`.\scripts\release.ps1 <version>`. It builds the app, the setup
`MegaGlass-windows-<version>-setup.exe` (`installer\MegaGlass.iss`, Inno Setup) and the portable
`MegaGlass-windows-<version>.exe` (`src\MegaGlass.Launcher`: the app folder, zipped, with its
SHA-256, unpacked on first run), writes `SHA256SUMS`, tags `v<version>` and publishes the GitHub
release (a pre-release while MegaGlass is alpha).

## Performance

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

## Project layout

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
