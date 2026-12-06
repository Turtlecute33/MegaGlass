import Foundation
import Security

nonisolated enum AppPaths {
    static let bundleID = "app.megaglass.MegaGlass"

    #if MEGAGLASS_TESTS
    /// Test builds keep all engine data in their own folder.
    private static let testRoot = ProcessInfo.processInfo.environment["MEGAGLASS_TEST_DATA"].map { URL(filePath: $0) }
    #else
    private static let testRoot: URL? = nil
    #endif

    static let support = testRoot?.appending(path: "support", directoryHint: .isDirectory)
        ?? FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        .appending(path: "MegaGlass", directoryHint: .isDirectory)
    static let caches = testRoot?.appending(path: "caches", directoryHint: .isDirectory)
        ?? FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask)[0]
        .appending(path: bundleID, directoryHint: .isDirectory)

    /// Engine state of the account (node cache, transfers, syncs).
    static var accountEngine: URL { ensure(support.appending(path: "engine", directoryHint: .isDirectory)) }
    static func linkEngine(_ id: String) -> URL { ensure(caches.appending(path: "links/\(id)", directoryHint: .isDirectory)) }
    static func thumbnails(_ scope: String) -> URL { ensure(caches.appending(path: "thumbnails/\(scope)", directoryHint: .isDirectory)) }
    static var previews: URL { ensure(caches.appending(path: "previews", directoryHint: .isDirectory)) }

    /// Decrypted content lives in folders that only this user can read.
    @discardableResult
    static func ensure(_ url: URL) -> URL {
        try? FileManager.default.createDirectory(at: url, withIntermediateDirectories: true,
                                                 attributes: [.posixPermissions: 0o700])
        // Also a folder that exists from an earlier version or another tool.
        try? FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: url.path)
        return url
    }

    static func removeAll(at url: URL) {
        try? FileManager.default.removeItem(at: url)
    }

    /// Removes the clear-text files that the engines keep for a short time: the files of open
    /// previews, and the parts of media that the engines streamed. With the app lock on, they
    /// go at each start, lock and quit.
    static func removeClearCaches() {
        removeAll(at: caches.appending(path: "previews"))
        removeAll(at: support.appending(path: "engine/file-service"))
        let links = caches.appending(path: "links", directoryHint: .isDirectory)
        for link in (try? FileManager.default.contentsOfDirectory(at: links, includingPropertiesForKeys: nil)) ?? [] {
            removeAll(at: link.appending(path: "file-service"))
        }
    }

    /// With the app lock on: removes all the clear-text data of the app, also the data from
    /// before the lock was turned on (databases, thumbnails of all the caches, also of links
    /// that are not open). It needs no key: it runs when the app starts locked, too, so the
    /// clear text does not wait on disk for the next unlock.
    static func removeClearData() {
        removeClearCaches()
        sweepThumbnails(sealed: true)
        DatabaseSweep.run(in: [support.appending(path: "engine"), caches.appending(path: "links")], encrypted: true)
        removeSystemTraces()
    }

    /// The thumbnail files must agree with the app lock: sealed with it, clear without it. A
    /// thumbnail store removes the other kind only for its own cache, when it starts; this
    /// covers all the caches. Returns the number of files removed.
    @discardableResult
    static func sweepThumbnails(in root: URL? = nil, sealed: Bool) -> Int {
        let root = root ?? caches.appending(path: "thumbnails", directoryHint: .isDirectory)
        var removed = 0
        let files = FileManager.default.enumerator(at: root, includingPropertiesForKeys: [.isRegularFileKey])?.allObjects as? [URL] ?? []
        for file in files where (try? file.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile) == true {
            // "generation" names the current cache folder; it has no content of yours.
            guard file.lastPathComponent != "generation", (file.pathExtension == "sealed") != sealed else { continue }
            removeAll(at: file)
            removed += 1
        }
        return removed
    }

    /// The preference keys in which AppKit keeps the last folders of the open and save dialogs.
    static func isDialogTrace(_ key: String) -> Bool { key.hasPrefix("NSNav") || key.hasPrefix("NSOSPLast") }

    /// What macOS keeps for the app outside its folders and that can tell about you: the last
    /// folders of the file dialogs (in the preferences), and the HTTP storage (cookies and
    /// host data of web requests). With the app lock on, they go at each start, lock and quit.
    static func removeSystemTraces() {
        let defaults = UserDefaults.standard
        for key in defaults.dictionaryRepresentation().keys where isDialogTrace(key) { defaults.removeObject(forKey: key) }
        guard let bundleID = Bundle.main.bundleIdentifier, !bundleID.isEmpty else { return }
        removeAll(at: URL.libraryDirectory.appending(path: "HTTPStorages/\(bundleID)"))
        removeAll(at: URL.libraryDirectory.appending(path: "HTTPStorages/\(bundleID).binarycookies"))
        removeAll(at: URL.libraryDirectory.appending(path: "Saved Application State/\(bundleID).savedState"))
    }

    /// Empties a folder and keeps it (an engine still uses the folder).
    static func removeContents(of url: URL) {
        for item in (try? FileManager.default.contentsOfDirectory(at: url, includingPropertiesForKeys: nil)) ?? [] {
            removeAll(at: item)
        }
    }
}

/// Stores the session token. The password is never stored.
nonisolated enum Keychain {
    #if MEGAGLASS_TESTS
    /// The app lock check moves Keychain items: it uses items of its own, never the saved login.
    static let sessionService = TestRun.lockPassword == nil ? "app.megaglass.session" : "app.megaglass.locktest.session"
    static let lockService = TestRun.lockPassword == nil ? "app.megaglass.lock" : "app.megaglass.locktest.lock"
    #else
    static let sessionService = "app.megaglass.session"
    /// One item with no secret: the sign that the app lock is on (VaultMarker).
    static let lockService = "app.megaglass.lock"
    #endif

    struct Failure: LocalizedError {
        let status: OSStatus
        var errorDescription: String? { "Keychain operation failed (\(status))." }
    }

    static func save(_ value: String, account: String, service: String = sessionService) throws {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
        ]
        let status = SecItemUpdate(query as CFDictionary, [kSecValueData as String: Data(value.utf8)] as CFDictionary)
        if status == errSecSuccess { return }
        guard status == errSecItemNotFound else { throw Failure(status: status) }
        let item: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
            // No effect in the login Keychain (the item ACL controls access); it applies
            // when a Developer ID build moves to the data protection Keychain.
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
            kSecValueData as String: Data(value.utf8),
        ]
        let added = SecItemAdd(item as CFDictionary, nil)
        guard added == errSecSuccess else { throw Failure(status: added) }
    }

    static func read(account: String, service: String = sessionService) -> String? {
        try? load(account: account, service: service)
    }

    static func load(account: String, service: String = sessionService) throws -> String? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
        ]
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess else { throw Failure(status: status) }
        guard let data = result as? Data, let value = String(data: data, encoding: .utf8) else {
            throw Failure(status: errSecDecode)
        }
        return value
    }

    static func delete(account: String, service: String = sessionService) throws {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
        ]
        let status = SecItemDelete(query as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else { throw Failure(status: status) }
    }
}
