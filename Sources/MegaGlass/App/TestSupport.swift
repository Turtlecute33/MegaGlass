#if MEGAGLASS_TESTS
// Test builds only (swift build -Xswiftc -DMEGAGLASS_TESTS). Never part of the app.
// Opens one folder of the account, previews one file of each kind, saves window
// images and a log, then quits. Read-only: nothing in the account changes.
import AppKit
import MEGABridge
@preconcurrency import MEGASdk
import SwiftUI

enum TestRun {
    private static let environment = ProcessInfo.processInfo.environment
    static let folder = environment["MEGAGLASS_TEST_FOLDER"]
    static let output = environment["MEGAGLASS_TEST_OUTPUT"].map { URL(filePath: $0) }

    static func log(_ text: String) {
        guard let output else { return }
        let line = "\(Date().formatted(date: .omitted, time: .standard)) \(text)\n"
        let file = output.appending(path: "test.log")
        if let handle = try? FileHandle(forWritingTo: file) {
            handle.seekToEndOfFile()
            handle.write(Data(line.utf8))
            try? handle.close()
        } else {
            try? Data(line.utf8).write(to: file)
        }
    }

    /// Finds the test folder. Names are compared in code; the log shows only
    /// which method found it, never any names.
    static func resolveFolder(_ sdk: MEGASdk) async -> UInt64? {
        guard let path = folder else { return nil }
        let name = (path as NSString).lastPathComponent
        for attempt in 1...10 {
            let result = await EngineQueue.run { () -> (UInt64?, String) in
                if let node = sdk.node(forPath: path) { return (node.handle, "found by path") }
                guard let root = sdk.rootNode else { return (nil, "no root node") }
                let children = sdk.nodes(sdk.children(forParent: root))
                if let match = children.first(where: { $0.isFolder() && $0.name == name }) {
                    return (match.handle, "found by child scan (path lookup failed)")
                }
                let near = children.contains {
                    $0.name?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() == name.lowercased()
                }
                return (nil, near ? "near match only (case or spaces differ)" : "no match")
            }
            log("lookup \(attempt): \(result.1)")
            if let handle = result.0 { return handle }
            try? await Task.sleep(for: .seconds(3))
        }
        return nil
    }

    /// Logs the table views of the main window (the sidebar is one), with their row counts.
    static func describeTables() {
        guard let window = NSApp.windows.first(where: { $0.isVisible && $0.frame.width > 600 }),
              let root = window.contentView?.superview else { return }
        var tables: [NSTableView] = []
        func walk(_ view: NSView) {
            if let table = view as? NSTableView { tables.append(table) }
            view.subviews.forEach(walk)
        }
        walk(root)
        for table in tables {
            let frame = table.convert(table.bounds, to: nil)
            log("table \(String(describing: type(of: table))): rows \(table.numberOfRows), x \(Int(frame.minX)), width \(Int(frame.width)), hidden \(table.isHiddenOrHasHiddenAncestor)")
        }
    }

    /// The app lock check, with no account and in a data folder of its own. The app starts
    /// six times; a file in the output folder keeps the step:
    ///  1. locked start, a wrong password, unlock, change of password, lock off
    ///  2. start with no lock: seed the Keychain, the settings and clear cache files; lock on
    ///  3. locked start: the clear data is gone before the unlock; unlock; the data moved; lock
    ///  4. locked start: "Forgot the Password" (erase)
    ///  5. start with no lock: nothing is left
    /// Only with a test data folder: the check must never run on the data of the real app.
    nonisolated static let lockPassword = ProcessInfo.processInfo.environment["MEGAGLASS_TEST_DATA"]?.isEmpty == false
        ? ProcessInfo.processInfo.environment["MEGAGLASS_TEST_LOCK_PASSWORD"] : nil
    private static var stepFile: URL? { output?.appending(path: "lock-step") }
    private static var step: Int {
        get { stepFile.flatMap { try? String(contentsOf: $0, encoding: .utf8) }.flatMap(Int.init) ?? 0 }
        set { if let stepFile { try? Data(String(newValue).utf8).write(to: stepFile) } }
    }
    private static let secondPassword = "a second test password"
    private static let seededKey = "locktest-api-key-123"
    private static var seededFolder: URL { AppPaths.caches.deletingLastPathComponent().appending(path: "seeded downloads") }
    private static var seededThumbnail: URL { AppPaths.caches.appending(path: "thumbnails/link-closed/GEN/t1.jpg") }
    private static var provider: String { BypassProvider.all[0].id }

    private static func check(_ name: String, _ passed: Bool) {
        log("\(passed ? "PASS" : "FAIL") \(name)")
    }

    private static func exists(_ url: URL) -> Bool { FileManager.default.fileExists(atPath: url.path) }

    /// True when a database of the engine folder is clear text.
    private static var hasClearDatabase: Bool {
        let files = FileManager.default.enumerator(at: AppPaths.support.appending(path: "engine"), includingPropertiesForKeys: nil)?.allObjects as? [URL] ?? []
        return files.contains { file in
            guard file.pathExtension == "db" || file.pathExtension == "db-wal" else { return false }
            return (try? Data(contentsOf: file))?.range(of: Data("SQLite format 3".utf8)) != nil
        }
    }

    /// Turns the app lock on in the test data folder, and leaves it locked (step 1).
    static func prepareLock() {
        guard let lockPassword, step == 0, Vault.shared.state == .off else { return }
        try? Vault.shared.create(password: lockPassword)
        Vault.shared.lockNow()
        step = 1
    }

    /// The steps that start locked.
    static func driveUnlock(_ shell: AppShell) async {
        guard let lockPassword, shell.model == nil else { return }
        log("lock: step \(step), locked start, database access \(MGVault.databaseAccess.rawValue)")
        switch step {
        case 1:
            try? await Task.sleep(for: .seconds(2))
            snapshot("lock-01-locked")
            do {
                try await shell.unlock(password: lockPassword + "x")
                check("a wrong password does not open the app", false)
            } catch {
                check("a wrong password does not open the app", shell.model == nil)
            }
            do { try await shell.unlock(password: lockPassword) } catch { return fail("unlock: \(error.localizedDescription)") }
            guard let app = shell.model else { return fail("no model after the unlock") }
            check("the unlock makes the model and sets the database key", MGVault.databaseAccess == .keyed)
            app.settings.gridSize = 180
            do {
                try await app.changeLockPassword(current: lockPassword, new: secondPassword)
                check("the password changes", true)
            } catch { check("the password changes", false) }
            step = 2
            do { try await app.turnOffLock(password: secondPassword) } catch { fail("lock off: \(error.localizedDescription)") }
        case 3:
            // Before the unlock: the clear data of the run that turned the lock on is gone.
            check("locked start: the clear thumbnail of a closed link is gone", !exists(seededThumbnail))
            check("locked start: no clear database", !hasClearDatabase)
            check("locked start: the Keychain has no copy of the key",
                  (try? Keychain.load(account: provider, service: BypassCenter.keychainService)) == String?.none)
            check("locked start: the settings are not in the preferences",
                  AppSettings.standardDefaults.object(forKey: "downloadFolder") == nil)
            check("locked start: the settings file has no folder name",
                  (try? Data(contentsOf: AppSettings.sealedFile.sealed))?.range(of: Data("seeded downloads".utf8)) == nil)
            do {
                try await shell.unlock(password: lockPassword)
                check("the old password does not open the app", false)
            } catch { check("the old password does not open the app", shell.model == nil) }
            do { try await shell.unlock(password: secondPassword) } catch { return fail("unlock: \(error.localizedDescription)") }
            guard let app = shell.model else { return fail("no model after the unlock") }
            check("the key moved to the sealed file", (try? Secrets.shared.load(account: provider, service: BypassCenter.keychainService)) == seededKey)
            check("the settings moved to the sealed file", app.settings.downloadFolder.path == seededFolder.path && app.settings.viewMode == .grid)
            check("the start settings stay", app.settings.workerThreads == 3)
            try? await Task.sleep(for: .seconds(2))
            check("the engine database is encrypted", !hasClearDatabase)
            check("the Keychain has the sign that the lock is on", VaultMarker.keychain.isSet())
            step = 4
            app.lockNow(activate: false)
        case 4:
            step = 5
            shell.eraseLocalData()
        default:
            fail("a locked start at step \(step)")
        }
    }

    /// The steps that start with no lock.
    static func driveUnlocked(_ shell: AppShell) async {
        guard let lockPassword, let app = shell.model, shell.lock.phase == .off else { return }
        log("lock: step \(step), start with no lock, database access \(MGVault.databaseAccess.rawValue)")
        switch step {
        case 2:
            check("lock off: no vault and no sealed files", !exists(AppPaths.support.appending(path: "vault.json"))
                  && !exists(Secrets.shared.file.sealed) && !exists(AppSettings.sealedFile.sealed))
            check("lock off: the Keychain has no sign of a lock", !VaultMarker.keychain.isSet())
            check("lock off: the settings are back in the preferences", app.settings.gridSize == 180
                  && AppSettings.standardDefaults.object(forKey: "gridSize") != nil)
            // The data of a user with no lock: a key in the Keychain, settings, clear cache files.
            do { try Keychain.save(seededKey, account: provider, service: BypassCenter.keychainService) }
            catch { return fail("Keychain: \(error.localizedDescription)") }
            app.settings.downloadFolder = seededFolder
            app.settings.viewMode = .grid
            app.settings.workerThreads = 3
            AppPaths.ensure(seededThumbnail.deletingLastPathComponent())
            try? Data("clear image".utf8).write(to: seededThumbnail)
            try? await Task.sleep(for: .seconds(2))
            check("no lock: the engine database is clear text", hasClearDatabase)
            step = 3
            do { try await app.turnOnLock(password: secondPassword) } catch { fail("lock on: \(error.localizedDescription)") }
        case 5:
            check("erase: no vault, no sealed files, no saved links", !exists(AppPaths.support.appending(path: "vault.json"))
                  && !exists(Secrets.shared.file.sealed) && !exists(AppSettings.sealedFile.sealed)
                  && !exists(LinkCenter.savedFile.sealed)
                  // The new start writes its own list, with no links.
                  && ((try? Data(contentsOf: LinkCenter.savedFile.plain)) ?? Data("[]".utf8)) == Data("[]".utf8))
            check("erase: the settings are the defaults", app.settings.viewMode == .list && app.settings.downloadFolder.path != seededFolder.path)
            check("erase: the Keychain has no key", (try? Keychain.load(account: provider, service: BypassCenter.keychainService)) == String?.none)
            check("erase: the Keychain has no sign of a lock", !VaultMarker.keychain.isSet())
            try? Keychain.delete(account: provider, service: BypassCenter.keychainService)
            AppSettings.standardDefaults.removeObject(forKey: "workerThreads")
            log("lock: done")
            NSApp.terminate(nil)
        default:
            fail("a start with no lock at step \(step)")
        }
    }

    private static func fail(_ text: String) {
        log("FAIL \(text)")
        try? Keychain.delete(account: provider, service: BypassCenter.keychainService)
        try? Keychain.delete(account: "on", service: Keychain.lockService)
        NSApp.terminate(nil)
    }

    static func snapshot(_ label: String) {
        guard let output else { return }
        for (index, window) in NSApp.windows.enumerated() where window.isVisible {
            guard let view = window.contentView?.superview ?? window.contentView,
                  let rep = view.bitmapImageRepForCachingDisplay(in: view.bounds) else { continue }
            view.cacheDisplay(in: view.bounds, to: rep)
            try? rep.representation(using: .png, properties: [:])?
                .write(to: output.appending(path: "\(label)-\(index).png"))
        }
    }
}

struct TestDriver: ViewModifier {
    let browser: BrowserModel?
    @Environment(AppModel.self) private var app
    @Environment(\.openWindow) private var openWindow
    @Environment(\.dismissWindow) private var dismissWindow

    func body(content: Content) -> some View {
        content.task(id: browser?.engine.id) { await run() }
    }

    private func run() async {
        guard app.session.isSignedIn, let browser else { return }
        TestRun.log("start")
        for _ in 0..<120 where browser.isLoading {
            try? await Task.sleep(for: .milliseconds(500))
        }
        let items = browser.items
        TestRun.log("listing: \(items.count) items, kinds: \(items.map(\.kind.rawValue).joined(separator: ","))")
        try? await Task.sleep(for: .seconds(4))
        TestRun.describeTables()
        TestRun.snapshot("01-list")

        app.settings.viewMode = .grid
        try? await Task.sleep(for: .seconds(4))
        TestRun.snapshot("02-grid")
        app.settings.viewMode = .list

        if let first = items.first(where: { !$0.isFolder }) {
            browser.selection = [first.id]
            app.settings.showInspector = true
            try? await Task.sleep(for: .seconds(4))
            TestRun.snapshot("03-inspector")
            app.settings.showInspector = false
            browser.selection = []
        }

        var kinds = Set<FileKind>()
        var step = 4
        for item in items where !item.isFolder && kinds.insert(item.kind).inserted {
            let request = PreviewRequest(engineID: browser.engine.id, handle: item.id)
            TestRun.log("preview open: \(item.kind.rawValue), \(Format.bytes(item.size)), thumbnail \(item.hasThumbnail), preview \(item.hasPreview)")
            openWindow(id: "preview", value: request)
            try? await Task.sleep(for: .seconds(14))
            TestRun.snapshot(String(format: "%02d-preview-%@", step, item.kind.rawValue))
            step += 1
            dismissWindow(id: "preview", value: request)
            try? await Task.sleep(for: .seconds(2))
            TestRun.log("preview closed: \(item.kind.rawValue)")
        }
        TestRun.log("done")
        try? await Task.sleep(for: .seconds(1))
        NSApp.terminate(nil)
    }
}
#endif
