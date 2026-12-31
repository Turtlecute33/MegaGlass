# Privacy and security details

This page has the details behind the [Privacy](../README.md#privacy) section of the README of
MegaGlass for macOS.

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
  [scripts/ports](../scripts/ports/README.md).
