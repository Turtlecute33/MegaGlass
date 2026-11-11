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
- The two-factor QR code comes from the app's own encoder (`Features/Account/QrCode.cs`), checked
  against reference encoders in the tests.

## Checked on this PC

- Native engine: SDK login-free paths, folder links, a 100 MB public download with MAC check,
  thumbnails of photos and PDFs, engine shutdown (`tools/MegaGlass.Bench`, `EngineTests`,
  `GfxTests`).
- 270 automated tests (`dotnet test tests\MegaGlass.Tests`), including real WebView2 pages.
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
