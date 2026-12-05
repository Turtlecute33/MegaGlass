import SwiftUI

@main
struct MegaGlassApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var delegate

    /// The delegate owns the shell, so links that start the app arrive before any window.
    private var shell: AppShell { delegate.shell }

    var body: some Scene {
        // One main window: opening it again brings it to the front.
        Window("MegaGlass", id: "main") {
            if let app = shell.model {
                RootView()
                    .environment(app)
                    .task { await app.startOnce() }
            } else {
                UnlockView()
                    .environment(shell)
                    .frame(minWidth: 860, minHeight: 540)
                    .tint(.megaRed)
            }
        }
        .defaultSize(width: 1180, height: 760)
        .handlesExternalEvents(matching: [])
        .commands { AppCommands(shell: shell) }

        // A preview window opens only for a file: File > New Window must not open an empty one.
        WindowGroup("Preview", id: "preview", for: PreviewRequest.self) { $request in
            if let app = shell.model {
                PreviewView(request: request)
                    .environment(app)
                    .tint(.megaRed)
            } else {
                LockedPlaceholder()
            }
        }
        .defaultSize(width: 960, height: 680)
        .handlesExternalEvents(matching: [])
        .commandsRemoved()

        Settings {
            if let app = shell.model {
                SettingsView()
                    .environment(app)
            } else {
                // The preferences are in the sealed file of the app lock.
                LockedPlaceholder()
                    .frame(width: 580, height: 260)
            }
        }

        MenuBarExtra(isInserted: Binding(get: { shell.showMenuBarExtra }, set: { shell.showMenuBarExtra = $0 })) {
            if let app = shell.model {
                MenuBarView()
                    .environment(app)
            } else {
                LockedMenuBarView()
            }
        } label: {
            if let app = shell.model {
                MenuBarIcon(app: app)
            } else {
                Image(systemName: "lock.icloud")
            }
        }
        .menuBarExtraStyle(.window)
    }
}

private struct LockedPlaceholder: View {
    var body: some View {
        ContentUnavailableView("MegaGlass is locked", systemImage: "lock.fill",
                               description: Text("Unlock MegaGlass in its main window."))
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    let shell: AppShell

    override init() {
        // Before the model: it starts the engine and cleans the caches.
        InstanceLock.acquireOrQuit()
        Self.raiseFileLimit()
        shell = AppShell()
        super.init()
        Relaunch.beforeExit = { [shell] in shell.model?.shutdown() }
    }

    func application(_ application: NSApplication, open urls: [URL]) {
        shell.receive(urls)
    }

    /// The session and the saved links start with the app, also when macOS restores only a
    /// preview window or the menu bar item (the main window also calls this; it runs once).
    /// With the app lock on, they start after you unlock.
    func applicationDidFinishLaunching(_ notification: Notification) {
        Task {
            await shell.model?.startOnce()
            #if MEGAGLASS_TESTS
            await TestRun.driveUnlocked(shell)
            #endif
        }
    }

    /// Syncs and transfers go on after the last window closes.
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        false
    }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        // The app locks: it starts again with no question.
        guard !Relaunch.isRunning, let app = shell.model else { return .terminateNow }
        guard app.transfers.hasActivity || app.syncs.isSyncing else { return .terminateNow }
        let alert = NSAlert()
        alert.messageText = "Quit with active transfers or syncs?"
        alert.informativeText = "Transfers and syncs stop when MegaGlass quits. Files already transferred are kept."
        alert.addButton(withTitle: "Keep Running")
        alert.addButton(withTitle: "Quit")
        return alert.runModal() == .alertSecondButtonReturn ? .terminateNow : .terminateCancel
    }

    func applicationWillTerminate(_ notification: Notification) {
        shell.model?.shutdown()
    }

    /// Each engine (the account and each open folder link) keeps files and connections open:
    /// the soft limit of 256 is too low. The SDK waits with poll(), which has no FD_SETSIZE limit.
    private static func raiseFileLimit() {
        var limit = rlimit()
        guard getrlimit(RLIMIT_NOFILE, &limit) == 0 else { return }
        let wanted = min(limit.rlim_max, 4096)
        guard limit.rlim_cur < wanted else { return }
        limit.rlim_cur = wanted
        setrlimit(RLIMIT_NOFILE, &limit)
    }
}

/// One MegaGlass at a time. A second copy (another path, or `open -n`) would run a second
/// engine on the same account folder, databases and caches.
enum InstanceLock {
    /// Stays open while the app runs; the system releases the lock when the process ends.
    private static var descriptor: Int32 = -1

    static func acquireOrQuit() {
        let file = AppPaths.ensure(AppPaths.support).appending(path: ".instance.lock")
        let fd = open(file.path, O_RDWR | O_CREAT | O_CLOEXEC, 0o600)
        guard fd >= 0 else { return }
        // The copy that started this one (to lock the app) needs a moment to end: up to 15 s
        // of run time. Not clock time: the Mac can sleep in the middle of a lock.
        var tries = CommandLine.arguments.contains(Relaunch.argument) ? 300 : 0
        var locked = flock(fd, LOCK_EX | LOCK_NB) == 0
        while !locked, errno == EWOULDBLOCK, tries > 0 {
            usleep(50_000)
            tries -= 1
            locked = flock(fd, LOCK_EX | LOCK_NB) == 0
        }
        if locked {
            descriptor = fd
            return
        }
        let held = errno == EWOULDBLOCK
        close(fd)
        guard held else { return }
        // The copy that runs comes to the front, and this one quits before it touches any
        // data. Links that started this copy are lost: they arrive only after the launch.
        let pid = ProcessInfo.processInfo.processIdentifier
        if let other = NSRunningApplication.runningApplications(withBundleIdentifier: AppPaths.bundleID)
            .first(where: { $0.processIdentifier != pid }) {
            if let bundle = other.bundleURL, bundle != Bundle.main.bundleURL {
                // As a click on its Dock icon: it also opens its main window.
                NSWorkspace.shared.open(bundle)
            } else {
                other.activate()
            }
        }
        exit(0)
    }
}

struct AppCommands: Commands {
    let shell: AppShell
    @FocusedValue(\.browser) private var browser
    @Environment(\.openWindow) private var openWindow

    /// Nil while the app is locked: the commands that need the account are off.
    private var app: AppModel? { shell.model }

    var body: some Commands {
        // The menus live as long as the app: links that arrive with no window open it with this.
        let _ = shell.openMainWindow = { [openWindow] in openWindow(id: "main") }
        CommandGroup(after: .appSettings) {
            Button("Lock MegaGlass") { app?.lockNow() }
                .keyboardShortcut("l", modifiers: [.command, .control])
                .disabled(shell.lock.phase != .unlocked)
        }
        CommandGroup(after: .newItem) {
            Divider()
            Button("New Folder…") { browser?.newFolderRequested = true }
                .keyboardShortcut("n", modifiers: [.command, .shift])
                .disabled(browser?.canUpload != true)
            Button("Upload Files…") { upload(folders: false) }
                .keyboardShortcut("u")
                .disabled(browser?.canUpload != true)
            Button("Upload Folder…") { upload(folders: true) }
                .keyboardShortcut("u", modifiers: [.command, .shift])
                .disabled(browser?.canUpload != true)
            Divider()
            Button("Download") { download() }
                .keyboardShortcut("d", modifiers: [.command, .shift])
                .disabled(browser?.selection.isEmpty != false)
            // No shortcut: one stray key chord must not make public links.
            Button("Copy Link") { copyLinks() }
                .disabled(!canCopyLinks)
            Button("Clean Up This Folder…") { browser?.cleanupRequested = true }
                .keyboardShortcut("k", modifiers: [.command, .shift])
                .disabled(browser?.canCleanUp != true)
            Divider()
            Button("Open Links…") { app?.showOpenLinks = true }
                .keyboardShortcut("l")
                .disabled(app == nil)
            Button("Open Links from Clipboard") { app?.openLinksFromClipboard() }
                .keyboardShortcut("v", modifiers: [.command, .shift])
                .disabled(app == nil)
        }

        CommandMenu("Go") {
            Button("Back") { browser?.goBack() }
                .keyboardShortcut("[")
                .disabled(browser?.canGoBack != true)
            Button("Forward") { browser?.goForward() }
                .keyboardShortcut("]")
                .disabled(browser?.canGoForward != true)
            Button("Enclosing Folder") { browser?.goUp() }
                .keyboardShortcut(.upArrow)
                .disabled(browser?.canGoUp != true)
            Divider()
            Button("Reload") { browser?.reload() }
                .keyboardShortcut("r")
                .disabled(browser == nil)
        }

        CommandGroup(before: .toolbar) {
            Button("as List") { app?.settings.setViewMode(.list, of: browser) }
                .keyboardShortcut("1")
                .disabled(app == nil)
            Button("as Grid") { app?.settings.setViewMode(.grid, of: browser) }
                .keyboardShortcut("2")
                .disabled(app == nil)
            Button(app?.settings.showInspector == true ? "Hide Inspector" : "Show Inspector") { app?.settings.showInspector.toggle() }
                .keyboardShortcut("i", modifiers: [.command, .option])
                .disabled(app == nil)
            Divider()
        }

        CommandGroup(after: .windowArrangement) {
            Button(app?.transfers.isPaused == true ? "Resume All Transfers" : "Pause All Transfers") { app?.transfers.togglePauseAll() }
                .disabled(app == nil)
        }
    }

    private func upload(folders: Bool) {
        guard let app, let browser, browser.canUpload, let folder = browser.currentFolder else { return }
        app.chooseAndUpload(to: folder, folders: folders)
    }

    private func download() {
        guard let app, let browser else { return }
        app.download(browser.selectedItems.map(\.id), from: browser.engine)
    }

    /// The same guard as Copy Link in the browser context menu.
    private var canCopyLinks: Bool {
        browser.map { !$0.selection.isEmpty && $0.canMakeLinks(for: $0.selectedItems) } ?? false
    }

    private func copyLinks() {
        guard let app, let browser, canCopyLinks else { return }
        let handles = browser.selectedItems.map(\.id)
        Task { await app.copyLinks(handles) }
    }
}
