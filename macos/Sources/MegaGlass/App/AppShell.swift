import AppKit
import Observation

/// The part of the app that runs before you unlock it. With the app lock on, the model (the
/// engine, the session, the settings) does not exist until the password is correct: the
/// engine opens databases as soon as it is made.
@Observable
final class AppShell {
    let lock: AppLock
    private(set) var model: AppModel?
    /// Opens the main window, or brings it to the front (set by the app menus).
    @ObservationIgnored var openMainWindow: (() -> Void)? {
        didSet { model?.openMainWindow = openMainWindow }
    }
    /// Links from other apps that came while the app was locked.
    @ObservationIgnored private var waiting: [URL] = []

    init() {
        #if MEGAGLASS_TESTS
        TestRun.prepareLock()
        #endif
        lock = AppLock(defaults: AppSettings.standardDefaults)
        if lock.phase == .locked {
            WindowState.disable()
            // The removal of clear text needs no key: it does not wait for the unlock.
            AppPaths.removeClearData()
        } else {
            model = AppModel(lock: lock)
        }
    }

    /// Checks the app password, then makes the model and starts the session.
    func unlock(password: String) async throws {
        try await lock.unlock(password: password)
        // Not a model for a vault that is still locked: it would take the path of no lock.
        guard lock.phase == .unlocked else { throw VaultError.locked }
        guard model == nil else { return }
        let model = AppModel(lock: lock)
        model.openMainWindow = openMainWindow
        self.model = model
        await model.startOnce()
        let urls = waiting
        waiting = []
        if !urls.isEmpty { receive(urls) }
    }

    /// The menu bar item shows before you unlock: its preference stays in UserDefaults.
    var showMenuBarExtra: Bool {
        get { model?.settings.showMenuBarExtra ?? startSettings.showMenuBarExtra }
        set { model?.settings.showMenuBarExtra = newValue }
    }

    /// The preferences that the locked app can read (the start keys); the others are defaults.
    @ObservationIgnored private lazy var startSettings =
        AppSettings(store: LockedSettings(start: AppSettings.standardDefaults, startKeys: AppSettings.startKeys))

    /// Links from other apps and the browser router:
    /// - mega://… (like magnet links for a torrent app)
    /// - http(s) links when MegaGlass is the default browser: MEGA and protector links
    ///   stay here, every other link goes on to the real browser.
    func receive(_ urls: [URL]) {
        guard let app = model else { return receiveLocked(urls) }
        var forward: [URL] = []
        // All the links of one event together: many links ask first.
        var incoming = LinkSorter.Result()
        var empty = false
        for url in urls {
            let sorted = LinkSorter.incoming(url, protectorHosts: Set(app.settings.protectorHosts))
            switch url.scheme?.lowercased() {
            case "mega":
                if sorted.isEmpty { empty = true }
                incoming.add(sorted)
            case "http", "https":
                if sorted.isEmpty {
                    forward.append(url)
                } else {
                    incoming.add(sorted)
                }
            default:
                // Web pages and files: the real browser opens them.
                forward.append(url)
            }
        }
        if !incoming.isEmpty || empty { app.receiveFromOtherApp(incoming) }
        BrowserRouter.forward(forward, settings: app.settings)
    }

    /// Locked: your list of protector hosts is sealed, so the default list decides. Links for
    /// MegaGlass wait for the password; all other links go on to the real browser now.
    private func receiveLocked(_ urls: [URL]) {
        let hosts = Set(LinkSorter.defaultProtectorHosts)
        var forward: [URL] = []
        var kept = false
        for url in urls {
            let scheme = url.scheme?.lowercased()
            if scheme == "mega" || ((scheme == "http" || scheme == "https") && !LinkSorter.incoming(url, protectorHosts: hosts).isEmpty) {
                waiting.append(url)
                kept = true
            } else {
                forward.append(url)
            }
        }
        BrowserRouter.forward(forward, settings: startSettings)
        if kept {
            openMainWindow?()
            NSApp.activate()
        }
    }

    /// For a forgotten app password: removes the app lock and all the data of MegaGlass on
    /// this Mac (the session, the keys, the settings, the caches). Your files in MEGA and the
    /// files that you downloaded stay.
    func eraseLocalData() {
        guard model == nil else { return }
        // The sealed files go before the vault (it also removes the sign in the Keychain): an
        // erase that stops in the middle leaves the app locked, and you can do it again.
        Secrets.shared.file.remove()
        AppSettings.sealedFile.remove()
        LinkCenter.savedFile.remove()
        AppPaths.removeContents(of: AppPaths.accountEngine)
        AppPaths.removeContents(of: AppPaths.caches)
        for item in AppModel.secretItems { try? Keychain.delete(account: item.account, service: item.service) }
        let defaults = AppSettings.standardDefaults
        for key in AppSettings.sealedKeys + [AppLock.failuresKey] { defaults.removeObject(forKey: key) }
        do {
            try lock.vault.erase()
        } catch {
            // The data is gone, but the lock stays on: say how to remove it before the restart.
            let alert = NSAlert()
            alert.messageText = "The app lock was not removed"
            alert.informativeText = "The Keychain did not remove the sign that the app lock is on. Remove the item “\(Keychain.lockService)” in Keychain Access, then erase again. \(error.localizedDescription)"
            alert.runModal()
        }
        Relaunch.run(activate: true)
    }
}

/// With the app lock on, macOS must not keep the state of the windows for the next start:
/// that state has the window titles, which are names of folders, files and links.
enum WindowState {
    static func disable() {
        // The system setting "Close windows when quitting an application", for this app only.
        UserDefaults.standard.set(false, forKey: "NSQuitAlwaysKeepsWindows")
        for window in NSApp?.windows ?? [] { window.isRestorable = false }
        guard observer == nil else { return }
        observer = NotificationCenter.default.addObserver(forName: NSWindow.didBecomeKeyNotification, object: nil, queue: .main) { _ in
            MainActor.assumeIsolated { for window in NSApp.windows { window.isRestorable = false } }
        }
    }

    /// The app lock is off: the system setting applies again.
    static func restore() {
        UserDefaults.standard.removeObject(forKey: "NSQuitAlwaysKeepsWindows")
    }

    private static var observer: (any NSObjectProtocol)?
}
