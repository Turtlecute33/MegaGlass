# Windows port notes

MegaGlass for Windows is a port of MegaGlass for macOS (Swift, SwiftUI) to C# 14, .NET 10 and
WinUI 3 (Windows App SDK 2.x, unpackaged, self-contained, Native AOT), on the same MEGA SDK
10.21.0. This file records how the port maps the macOS app, what changed on purpose, and what has
not been checked on a running app yet.

## Architecture

| macOS | Windows |
|---|---|
| MEGA SDK through the Objective-C bindings and `MEGABridge.mm` | `native/`: MegaGlass.Native.dll, a flat C interface (`include/megaglass.h`) over the SDK C++ API |
| `MGGfxProcessor` (ImageIO, AVFoundation, Core Graphics) | `native/src/gfx_windows.cpp` (WIC, Media Foundation, Windows.Data.Pdf) |
| Swift async/await over SDK delegates | `MegaEngine.Request`: function-pointer callbacks (`UnmanagedCallersOnly`) to `Task` |
| SwiftUI + Liquid Glass | WinUI 3 + Mica, Fluent controls, Segoe Fluent Icons, `x:Bind` only |
| `@Observable` | CommunityToolkit.Mvvm `ObservableObject` with partial properties |
| Keychain | Windows Credential Manager (generic credentials, this PC only) |
| UserDefaults | `%LOCALAPPDATA%\MegaGlass\settings.json` (source-generated JSON) |
| Menu bar extra | Notification-area icon and status flyout |
| Quick Look | Preview windows (pictures, media streaming, PDF, text) |
| Quarantine attribute | Mark of the Web (`Zone.Identifier`, ZoneId=3) |
| WKWebView (Bypass) | WebView2, InPrivate profiles |
| `mega://` and default-browser routing (Launch Services) | `ActivationRegistrationManager` for `mega:`, HKCU browser registration for Default apps |
| App Nap prevention while busy | Power throttling (EcoQoS) off while transfers or syncs run |
| `flock` single instance | `AppInstance` key with activation redirection, plus a named mutex |
| App lock: `Vault`, `SealedFile`, `Secrets`, `DatabaseSweep` (CryptoKit) | `Engine/Vault.cs` (`AesGcm`, `HKDF`, `RandomNumberGenerator`); the same `vault.json` and `MGS1` formats |
| `MGVault` (Argon2id of libsodium, SQLite3 Multiple Ciphers key) | `mg_vault_argon2id`, `mg_vault_set_database_access` in MegaGlass.Native.dll (`native/src/vault.cpp`) |
| Keychain items with the app lock on: `secrets.sealed` | Credential Manager items with the app lock on: `secrets.sealed` |
| UserDefaults start keys + `SealedSettings` (binary plist) | `settings.json` with the start fields only + `settings.sealed` (JSON of `SettingsData`) |
| `AppShell` + `UnlockView` (no model before the unlock) | `App.OnLaunched` + `Features/Security/UnlockWindow` (no model, main window or tray icon before the unlock) |
| Lock on sleep, screen lock, user switch (NSWorkspace); idle time (`CGEventSource`) | `WM_POWERBROADCAST` (`PBT_APMSUSPEND`), `WTSRegisterSessionNotification` (lock, disconnect) on a hidden window; `GetLastInputInfo` every 30 s |
| `Relaunch` (`NSWorkspace.openApplication`, `--relaunch`) | `Process.Start(<exe>, --relaunch)`; the new copy waits up to 15 s of run time for the old one to release the instance key and the mutex |
| `Relaunch.beforeExit` + `exit(0)` after 6 s | `Relaunch.BeforeEnd` + `TerminateProcess` after 10 s (the usual quit gives the engines 5 s) |
| `finishLockMigration`, removal of a changed sealed file | `AppModel.FinishLockMigration`, `AppModel.RemoveChangedSealedData`, before the settings and the engine exist |

## SDK patches (patches/)

- `mega-sdk-folder-download-names.patch`, `mega-sdk-stream-jump-start.patch`: as on macOS.
- `mega-sdk-gfx-utf8-path.patch`: on Windows the SDK gives the thumbnail processor the file path
  as UTF-16 bytes in a `char*` with a one-byte terminator; the patch gives UTF-8 as on the other
  platforms. Found by `GfxTests`.
- `mega-sdk-windows-toolset.patch`: the SDK forced the VS 2019 toolset (`v142`), which breaks
  Ninja and Visual Studio 2022 builds.

The macOS-only patches (Objective-C logout signature, POSIX `readdir` and volume fingerprint
fixes) do not apply to the Windows code of the SDK.

## Differences from macOS, on purpose

**Files and transfers**
- List columns follow File Explorer (Name, Date modified, Type, Size, Length); names sort with
  `StrCmpLogicalW` as Explorer does. Enter opens a folder or previews a file (Space selects in
  Windows lists); Shift+Delete deletes permanently after a question; Alt+Shift+P shows the
  details pane (as in Explorer).
- The mouse and typing also follow Explorer: the back and forward buttons of the mouse go back
  and forward (in a preview, to the previous and next file); a drag in the list or the grid
  selects with a rectangle (Ctrl or Shift keeps the selection; Shift + click and Shift + arrows
  go on from where the drag started) and a click on empty space clears it; Ctrl + wheel goes from the list to small, medium and large icons; typing selects
  the next name that starts with the letters; files dropped on a folder upload into it.
- Dialogs cannot open other dialogs in WinUI: the folder picker's "New folder" and some
  confirmations use flyouts; the add-sync dialog closes while the MEGA folder picker is open.
- Link expiry ends at the end of the chosen day (macOS: the current time of that day, so choosing
  today could expire the link at once).
- Transfers have All / Downloads / Uploads filters, each with Active and Finished sections. A
  retry of a transfer that the engine no longer keeps says so (macOS did nothing).
- Sync folder rules are Windows rules: drive and share roots, the user folder, `%WINDIR%`,
  Program Files, ProgramData, AppData, `$Recycle.Bin`, the app's folders and overlapping syncs are
  refused; junctions and links are resolved. The sync engine's own refusal texts are shown.

**Window**
- The first size of the main window is 1180 × 880 (macOS: 1180 × 760), and never larger than the
  work area of the display: the rows of the sidebar are higher on Windows, and at 760 the
  Activity places were below its edge. The preview window stays inside the work area too.
- The Bypass page gives its two columns a share of the width (macOS: 340 fixed): with the wider
  sidebar of Windows, a fixed column left the panel too narrow in the smallest window. In a
  narrow panel its three buttons show as icons with tooltips.

**Links, clipboard and Bypass**
- The clipboard watch gets Windows clipboard events (no polling). Windows cannot detect web
  addresses without reading, so it reads plain text up to 100 000 characters off the UI thread,
  and skips copies marked secret (`ExcludeClipboardContentFromMonitorProcessing`,
  `CanIncludeInClipboardHistory = 0`, `Clipboard Viewer Ignore`). Windows has no clipboard
  permission prompt.
- Copies of links carry the same markers: no clipboard history, no cloud clipboard.
- The browser router registers under HKCU only; the user chooses MegaGlass in Settings > Apps >
  Default apps. Other links go to the chosen browser, the previous default, the current default,
  Microsoft Edge, or the first browser — never back to MegaGlass.
- Bypass web views keep the Edge user agent (a Safari one fails bot checks on Chromium); each job
  has its own InPrivate profile. Ad blocking checks each request; local-network blocking covers
  requests, navigations, new windows and WebSockets of pages, and also the app's own HTTP client
  (which refuses names that resolve to local addresses).

**Preview**
- No Quick Look: pictures, media, PDF and text show in the window; other files offer "Open in
  <default app>", "Open with…" and Download. Programs, installers and shortcuts never open from a
  preview; scripts show as text.
- Media plays with Media Foundation; when a codec is missing (HEVC, AV1 without the Store
  extensions) the window says so and offers another player.

**Account and settings**
- Start at sign-in uses the HKCU Run key and shows what Windows will do (also "turned off in Task
  Manager"); the entry follows the app if its folder moves.

**App lock**
- The start fields in clear text are the notification-area icon, the encryption threads, the start
  at sign-in, the two browsers, the session-restore guard and the count of wrong passwords (macOS:
  the menu bar item, the threads, the two browsers; the count is in UserDefaults too).
- While the app is locked there is no notification-area icon (macOS shows a locked menu bar
  icon); only the unlock window shows, also at a start with `--background`. Closing it quits.
- The views get thumbnails as file paths. With the app lock on, these are sealed files, and the
  views open them through `ThumbnailStore.OpenImage` (in memory); macOS decodes in the store.
- The data folder of the Bypass web views is also removed at each start, lock and quit.
- Automatic lock: also when the session disconnects (another user takes the screen), as macOS.
  The lock asks nothing about running transfers: they continue after the unlock.
- `Vault` does not set the database access when it is made (macOS does it in `init`): the app sets
  it in the `AppModel` constructor, before the first engine. So the tests that do not need the
  native library can use the vault. The native default refuses all databases.
- Sleep and hibernation (`PBT_APMSUSPEND`): the app locks on the thread of the message and does
  not return (`App.LockAtOnce`). Windows gives an app about 2 seconds before the PC sleeps, and a
  hibernation writes the memory to the disk: the usual quit (up to 5 s for the engines) is too
  slow. The engines get 1.2 s, the clear files go, the process ends; the new copy starts locked.
- The end of the Windows session (`WM_ENDSESSION`: sign-out, restart, shutdown) ends the app with
  no quit. The same hidden window removes the decrypted files of the run first, also without the
  app lock (`App.OnSessionEnd`). macOS quits the app in the usual way there.
- The master key is in a pinned array that `VirtualLock` keeps out of the page file. (The engine
  has its database key in `sodium_malloc` memory, as on macOS.)
- A locked start removes the clear files one more time after 4 s: a WebView2 process of the last
  copy can end late and hold a file.
- A test profile (`MEGAGLASS_TEST_DATA`) has its own items in the Credential Manager and its own
  one-copy rule (`AppPaths.ProfileTag`): it can run next to the app, and it cannot read, move or
  remove the saved login of the app.
- The clear settings that a turn-on or turn-off left when it stopped in the middle are not taken
  back at the next unlock (macOS takes the clear preferences back): the locked start writes
  `settings.json` again with the start fields only, so the clear copy does not wait for the
  unlock. The session token and the API keys in the Credential Manager are taken back, as on
  macOS.
- The JSON text of `vault.json` can differ in its escapes (macOS writes `\/`); the values are the
  same.
- The two-factor QR code comes from the app's own encoder (`Features/Account/QrCode.cs`), checked
  against reference encoders in the tests.

## Checked on this PC

- Native engine: SDK login-free paths, folder links, a 100 MB public download with MAC check,
  thumbnails of photos and PDFs, engine shutdown (`tools/MegaGlass.Bench`, `EngineTests`,
  `GfxTests`).
- 358 automated tests (`dotnet test tests\MegaGlass.Tests`), including real WebView2 pages, the
  Argon2id vector, the database access and the databases of a real engine with the app lock on.
- The app lock (Native AOT build, a profile of its own next to a running copy of the app, the
  vault made by a test program with the code of the app):
  - A locked start shows only the unlock window, removes planted clear files (preview, web view,
    streaming cache) and the old crash dumps; a wrong password, then the right one.
  - At the unlock, a Credential Manager item that a stopped turn-on left goes into
    `secrets.sealed` and leaves the Credential Manager.
  - Sleep (`WM_POWERBROADCAST`, `PBT_APMSUSPEND`, sent to the hidden window): the process ended
    in 0.07 s with the clear files removed; the new copy showed the unlock window after 0.34 s.
  - Session lock (`WM_WTSSESSION_CHANGE`, `WTS_SESSION_LOCK`): the usual quit, 0.13 s; also with
    a dialog of the app open (0.13 s) and with the folder dialog of Windows open (0.24 s).
  - A quit that cannot end (the UI thread frozen 12 ms after the lock message): the process
    ended itself after 10.1 s with the clear files removed, and the new copy started locked.
- The app (Debug and Native AOT builds): guest mode with a folder link from the command line,
  browsing with thumbnails, video streaming in the preview window, a download with the Mark of
  the Web, the Transfers, Settings, Bypass and Open links pages, the login screen.
- Drag selection with an account (Debug and Native AOT, mouse input sent with `SendInput`): from
  empty space and from a row or cell, with Ctrl, Shift + click and Shift + Down after it, in the
  grid, scrolling past the bottom edge of a list of 500; Ctrl + wheel to the grid and back.

- With an account (Debug and Native AOT; the window off the screen, driven with UI Automation
  and key messages): the command bar after a selection change in a narrow window; the keyboard
  in the list after Enter, Back and Backspace, and at the start with no click; the grid at its
  first show; Escape in the search box; the open links in the sidebar after a restart; the page
  of Settings when a link closes; the keys of the folder picker; the menu of a row on Contacts
  (with test rows, not real contacts).
- Without an account, in a profile of its own (`MEGAGLASS_TEST_DATA`): the login page, guest
  mode, a link from another launch while the login page shows, and quit with no tray icon.

## Not checked yet (needs an account or manual use)

- App lock, not checked on a running app: the turn on and off and the change of password from the
  Settings page, Lock Now and the tray item, the idle time, a real Win+L, sleep and hibernation
  (the messages were sent to the app; the PC did not sleep), a real sign-out or shutdown
  (`WM_ENDSESSION`), the message after a changed sealed file, "Forgot the Password", links that
  come while the app is locked, and sealed thumbnails in the list, the details pane and the
  preview window (they need an account).
- That the crash dumps of Windows Error Reporting stay off in the Native AOT build: `SetErrorMode`
  was measured with a .NET test program (FailFast, unhandled exception, access violation), not
  with a crash of the app itself.

- Login, two-factor login, account load and logout; the Account and Contacts pages with data;
  uploads (and their thumbnails from video files); sync and backup end to end.
- The notification-area icon and flyout: clicks, Explorer restart, badges at 150–200 % scaling,
  taskbar positions.
- Bypass with the live services.
- MegaGlass as default browser on Windows 11 24H2 (`UserChoiceLatest`), and the Default apps page.
- Drag and drop from File Explorer (also onto a folder); very large folders.
- The buttons and the menu of a sync or backup card with a real sync (they use the same fix as
  the rows of Contacts), and the rows of Contacts with real contacts and requests.
- The preview window after the last changes: the zoom of the next picture, a file that is gone,
  quit with previews open. Errors that show inside the Share, link and versions dialogs.
- A Windows N edition without the Media Feature Pack (the app must start; videos get no
  thumbnail).
- The mouse back and forward buttons; drag selection with a real mouse and past the top edge;
  typing to find a name.
- Media edge cases: the "loading keeps up" nudge, HEVC without the extension, external players.
