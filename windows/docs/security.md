# Privacy and security details

This page has the details behind the [Privacy](../README.md#privacy) section of the README of
MegaGlass for Windows.

- **Bypass**: it opens each protector link and its result pages from your internet address, in
  private WebView2 pages with no stored cookies, no pop-ups and no downloads. It sends the link,
  and each link that a locker gives back (not the MEGA links), to the enabled third-party
  services. These services have their own privacy policies. An API key goes only to its own API
  host, never on a redirect to another host.
- **Local network**: Bypass blocks addresses on this PC and on the local network, by number or by
  local name, also for the requests of a web page.
- **Clipboard watch**: off by default. It reads a copy only when it contains a web address, and
  never a copy that a password manager marks as secret.
- **Downloads** get the Mark of the Web, as browser downloads do: SmartScreen and Office check
  them before they run or open.
- **No logs, no crash dumps**: the app writes no log file, and it turns off the crash dumps of
  Windows Error Reporting for its process (a dump is a copy of the memory, with the session and
  the file names). At each start it removes the crash dumps and error reports that Windows kept
  of older versions. The preview files, the streamed parts of videos and the Bypass web view data
  are removed at each start and quit, also without the app lock.
- **App lock**: it is off until you turn it on. It protects the data when somebody has your PC or
  a copy of its disk, and the app is locked or not running.
  - What it encrypts: the session token, the API keys, the settings, the list of open links, the
    engine databases (they contain your file names) and the thumbnail cache.
  - How: your password makes a key with Argon2id (256 MiB of memory, 4 passes, a random salt).
    That key wraps a random 256-bit master key with AES-256-GCM. Files are sealed with
    AES-256-GCM, each with its own key (HKDF-SHA256), and padded to hide their exact size. The
    databases use SQLite3 Multiple Ciphers (ChaCha20-Poly1305 for each page), also in the
    write-ahead log. The password and the keys are never written to disk by the app. The format
    is the same as in MegaGlass for macOS.
  - To lock, the app starts again: the keys, the file names and the images leave the memory.
    Transfers and syncs stop while the app is locked. A lock does not wait for an open dialog:
    when the quit does not end in 10 seconds, the process ends itself.
  - Sleep and hibernation: with "Lock when the PC sleeps or the session locks" on (the default),
    the app locks at once, before the PC sleeps, so that the keys are not in the memory of a
    sleeping PC and not in the hibernation file. The master key is kept out of the page file.
  - A removed or changed key file does not turn the lock off: the app stays locked and says so.
  - There is no way to get a forgotten app password back. "Forgot the Password" erases the data
    of MegaGlass on this PC; then you log in to MEGA again.
  - What it does not encrypt: your downloaded and synced files (they are your files, in your
    folders), and some preferences that the locked app must read: the notification-area icon,
    the start at sign-in, the encryption threads, the browser for other links, and the count of
    wrong passwords. Windows keeps the last folders of the file dialogs in its own records.
  - Clear text for a short time: a file that you preview, the parts of a video or audio file that
    you play, the data of the Bypass web views, and a thumbnail while the engine writes it. They
    are in the private folders of the app. The app removes them when you close the preview, at
    each start (also while it is locked), lock and quit, and when you sign out of Windows or
    shut the PC down. After a crash or a loss of power they stay until the next start.
  - When you turn the app lock on or off, the app removes the engine databases of the other kind,
    and the engine loads the account again from MEGA. Data that was on the disk in clear text
    before that can stay in free disk space.
  - The strength depends on your password: use a long one. Keep BitLocker (or Device encryption)
    on, too: it encrypts the full disk, also the data that the app lock does not cover, and the
    page file and the hibernation file, where Windows can write the memory of the app.
  - What the app lock cannot stop: a person who uses the PC while the app is unlocked, and a
    person who changes the program files of MegaGlass (or Windows) to record your password the
    next time you type it. Lock Windows when you leave the PC, and use BitLocker with a PIN.
- **Logout without network**: the app logs out on this PC and deletes the local cache. The session
  stays active on the MEGA server until it expires, or until you close it in MEGA on the web.
- **Caches**: thumbnails and previews are in `%LOCALAPPDATA%\MegaGlass\Cache`. A preview becomes
  viewable only after the SDK completes it. The app removes preview files when you close the
  preview, and removes leftovers from a crash at the next start. The engine keeps the parts of the
  media that you play in a cache in its data folder, in clear text. The app removes them at each
  start and quit, also without the app lock. While the app runs, the engine removes the parts that
  you did not play for 3 days, and **Clear cache** in Settings > Privacy removes them at once.
- **Dependencies**: built from source at pinned versions with vcpkg (curl with OpenSSL for TLS,
  HTTP and WebSocket only). The SDK authenticates the MEGA API by its pinned public key
  (`CURLOPT_PINNEDPUBLICKEY`). Transfer connections carry end-to-end encrypted data. The pins do
  not update automatically: see [scripts/ports](../scripts/ports/README.md).
