import CoreGraphics
import Foundation
import ImageIO
import SQLite3MC
import Testing
import UniformTypeIdentifiers
@testable import MegaGlass
import MEGABridge

/// A low cost: the tests check the logic, not the strength of the password check.
private let testCost = VaultCost(operations: 1, memoryBytes: 8 * 1024 * 1024)
private let password = "correct horse battery staple"

private func temporaryFolder() throws -> URL {
    let folder = FileManager.default.temporaryDirectory.appending(path: "megaglass-tests-" + UUID().uuidString)
    try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
    return folder
}

private func openVault(in folder: URL) throws -> Vault {
    let vault = Vault(directory: folder, cost: testCost)
    try vault.create(password: password)
    return vault
}

/// Preferences in memory: the tests leave no file in ~/Library/Preferences.
private final class MemoryStore: SettingsStore {
    private var values: [String: Any] = [:]
    func object(forKey key: String) -> Any? { values[key] }
    func set(_ value: Any?, forKey key: String) { values[key] = value }
    func removeObject(forKey key: String) { values[key] = nil }
}

nonisolated private final class MarkerBox: @unchecked Sendable {
    private let lock = NSLock()
    private var stored = false
    var value: Bool {
        get { lock.withLock { stored } }
        set { lock.withLock { stored = newValue } }
    }
}

private func contains(_ file: URL, _ text: String) -> Bool {
    (try? Data(contentsOf: file))?.range(of: Data(text.utf8)) != nil
}

struct VaultTests {
    @Test func argon2idGivesTheSameKeyAsOpenSSL() {
        // openssl kdf -keylen 32 -kdfopt pass:"correct horse battery staple"
        //   -kdfopt hexsalt:000102030405060708090a0b0c0d0e0f -kdfopt iter:2 -kdfopt memcost:8192
        //   -kdfopt lanes:1 ARGON2ID (OpenSSL 4.1.0)
        let expected = "a891dd91a3d123add6ea78ceedcc94a7f1dc1e4ca480e57e6f240a113662ea2f"
        var key = [UInt8](repeating: 0, count: 32)
        let text = Array(password.utf8)
        let done = MGVault.argon2id(key: &key, length: 32, password: text, passwordLength: UInt(text.count),
                                    salt: Data(0..<16), operations: 2, memoryBytes: 8192 * 1024)
        #expect(done)
        #expect(key.map { String(format: "%02x", $0) }.joined() == expected)
    }

    @Test func argon2idRefusesParametersOutOfRange() {
        var key = [UInt8](repeating: 0, count: 32)
        let text = Array(password.utf8)
        #expect(!MGVault.argon2id(key: &key, length: 32, password: text, passwordLength: UInt(text.count),
                                  salt: Data(0..<8), operations: 2, memoryBytes: 8192 * 1024))
        #expect(!MGVault.argon2id(key: &key, length: 32, password: text, passwordLength: UInt(text.count),
                                  salt: Data(0..<16), operations: 0, memoryBytes: 8192 * 1024))
        #expect(!MGVault.argon2id(key: &key, length: 32, password: text, passwordLength: UInt(text.count),
                                  salt: Data(0..<16), operations: 2, memoryBytes: 16))
    }

    @Test func aNewVaultIsOffAndTurnsOnUnlocked() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = Vault(directory: folder, cost: testCost)
        #expect(vault.state == .off)
        try vault.create(password: password)
        #expect(vault.state == .unlocked)
        #expect(throws: VaultError.alreadyOn) { try vault.create(password: password) }
    }

    @Test func theNextStartIsLockedAndOnlyThePasswordOpensIt() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let sealed = try openVault(in: folder).seal(Data("the secret".utf8), name: "note")

        let next = Vault(directory: folder, cost: testCost)
        #expect(next.state == .locked)
        #expect(throws: VaultError.locked) { try next.open(sealed, name: "note") }
        #expect(throws: VaultError.locked) { try next.seal(Data(), name: "note") }
        #expect(throws: VaultError.wrongPassword) { try next.unlock(password: password + " ") }
        #expect(throws: VaultError.wrongPassword) { try next.unlock(password: "") }
        #expect(next.state == .locked)
        try next.unlock(password: password)
        #expect(next.state == .unlocked)
        #expect(try next.open(sealed, name: "note") == Data("the secret".utf8))
        next.lockNow()
        #expect(next.state == .locked)
        #expect(throws: VaultError.locked) { try next.open(sealed, name: "note") }
    }

    @Test func theSameTextInAnotherUnicodeFormOpensTheVault() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = Vault(directory: folder, cost: testCost)
        try vault.create(password: "caf\u{E9} in the morning")
        let next = Vault(directory: folder, cost: testCost)
        try next.unlock(password: "cafe\u{301} in the morning")
        #expect(next.state == .unlocked)
    }

    @Test func aShortPasswordIsRefused() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = Vault(directory: folder, cost: testCost)
        #expect(throws: VaultError.weakPassword) { try vault.create(password: "1234567") }
        #expect(vault.state == .off)
        #expect(!FileManager.default.fileExists(atPath: folder.appending(path: "vault.json").path))
        try vault.create(password: password)
        #expect(throws: VaultError.weakPassword) { try vault.changePassword(current: password, new: "short") }
    }

    @Test func theVaultFileIsPrivateAndHasNoPasswordAndNoKey() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        _ = try openVault(in: folder)
        let file = folder.appending(path: "vault.json")
        #expect(!contains(file, password))
        let mode = try FileManager.default.attributesOfItem(atPath: file.path)[.posixPermissions] as? Int
        #expect(mode == 0o600)
        // Two vaults with the same password have other salts and other wrapped keys.
        let other = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: other) }
        _ = try openVault(in: other)
        #expect(try Data(contentsOf: file) != Data(contentsOf: other.appending(path: "vault.json")))
    }

    @Test func aChangeOfPasswordKeepsTheDataAndEndsTheOldPassword() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = try openVault(in: folder)
        let sealed = try vault.seal(Data("kept".utf8), name: "note")
        #expect(throws: VaultError.wrongPassword) { try vault.changePassword(current: "not the password", new: "a new long password") }
        try vault.changePassword(current: password, new: "a new long password")

        let next = Vault(directory: folder, cost: testCost)
        #expect(throws: VaultError.wrongPassword) { try next.unlock(password: password) }
        try next.unlock(password: "a new long password")
        #expect(try next.open(sealed, name: "note") == Data("kept".utf8))
    }

    @Test(arguments: ["operations", "memoryBytes", "salt", "wrappedKey"])
    func aChangedVaultFileDoesNotOpen(field: String) throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        _ = try openVault(in: folder)
        let file = folder.appending(path: "vault.json")
        var header = try #require(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
        switch field {
        case "operations": header[field] = 2
        case "memoryBytes": header[field] = 16 * 1024 * 1024
        default:
            var bytes = try #require(Data(base64Encoded: header[field] as? String ?? ""))
            bytes[bytes.count - 1] ^= 1
            header[field] = bytes.base64EncodedString()
        }
        try JSONSerialization.data(withJSONObject: header).write(to: file)
        let next = Vault(directory: folder, cost: testCost)
        #expect(next.state == .locked)
        #expect(throws: VaultError.wrongPassword) { try next.unlock(password: password) }
    }

    @Test func aVaultFileThatCannotBeReadStaysLocked() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        _ = try openVault(in: folder)
        let file = folder.appending(path: "vault.json")
        // A cost that would use all the memory, and a file that is not a vault.
        var header = try #require(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
        header["memoryBytes"] = 1 << 40
        try JSONSerialization.data(withJSONObject: header).write(to: file)
        let costly = Vault(directory: folder, cost: testCost)
        #expect(costly.state == .locked)
        #expect(throws: VaultError.damaged) { try costly.unlock(password: password) }
        // A file that the app cannot read (for example after a change of its permissions).
        try FileManager.default.setAttributes([.posixPermissions: 0o000], ofItemAtPath: file.path)
        let unreadable = Vault(directory: folder, cost: testCost)
        #expect(unreadable.state == .locked)
        #expect(throws: VaultError.damaged) { try unreadable.unlock(password: password) }
        try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: file.path)
        try Data("{}".utf8).write(to: file)
        let empty = Vault(directory: folder, cost: testCost)
        // Not "off": a damaged file must not put the data back to clear text.
        #expect(empty.state == .locked)
        #expect(throws: VaultError.alreadyOn) { try empty.create(password: password) }
        try empty.erase()
        #expect(empty.state == .off)
    }

    @Test func aRemovedVaultFileDoesNotTurnTheLockOff() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = try openVault(in: folder)
        try SealedFile(plain: folder.appending(path: "secrets"), name: "secrets", vault: vault).write(Data("{}".utf8))
        // Somebody removes the key file, so that the app starts with no lock and you log in again.
        try FileManager.default.removeItem(at: folder.appending(path: "vault.json"))
        let next = Vault(directory: folder, cost: testCost)
        #expect(next.state == .locked)
        #expect(throws: VaultError.damaged) { try next.unlock(password: password) }
        #expect(throws: VaultError.alreadyOn) { try next.create(password: password) }
        // With no sealed file left, too: the sign outside the folder says that the lock was on.
        try FileManager.default.removeItem(at: folder.appending(path: "secrets.sealed"))
        #expect(Vault(directory: folder, cost: testCost).state == .off)
        let sign = MarkerBox()
        let marker = VaultMarker(isSet: { sign.value }, set: { sign.value = $0 })
        let marked = Vault(directory: folder, cost: testCost, marker: marker)
        try marked.create(password: password)
        #expect(sign.value)
        try FileManager.default.removeItem(at: folder.appending(path: "vault.json"))
        let removed = Vault(directory: folder, cost: testCost, marker: marker)
        #expect(removed.state == .locked)
        #expect(throws: VaultError.damaged) { try removed.unlock(password: password) }
        // Only the erase, which you must confirm, turns the lock off.
        try removed.erase()
        #expect(!sign.value)
        #expect(Vault(directory: folder, cost: testCost, marker: marker).state == .off)
    }

    @Test func aSignThatCannotBeRemovedKeepsTheKeyFile() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        struct Refused: Error {}
        let sign = MarkerBox()
        let marker = VaultMarker(isSet: { sign.value }, set: { if $0 { sign.value = true } else { throw Refused() } })
        let vault = Vault(directory: folder, cost: testCost, marker: marker)
        try vault.create(password: password)
        #expect(throws: Refused.self) { try vault.erase() }
        #expect(throws: Refused.self) { try vault.turnOff(password: password) }
        // Not "damaged": the next start asks for the password, and the password opens it.
        let next = Vault(directory: folder, cost: testCost, marker: marker)
        #expect(next.state == .locked)
        try next.unlock(password: password)
        #expect(next.state == .unlocked)
    }

    @Test func turningTheLockOffRemovesTheSignAndAnUnlockSetsIt() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let sign = MarkerBox()
        let marker = VaultMarker(isSet: { sign.value }, set: { sign.value = $0 })
        // A lock from before the app had this sign.
        _ = try openVault(in: folder)
        #expect(!sign.value)
        let vault = Vault(directory: folder, cost: testCost, marker: marker)
        try vault.unlock(password: password)
        #expect(sign.value)
        try vault.turnOff(password: password)
        #expect(!sign.value)
    }

    @Test func sealedDataOpensOnlyUnchangedAndWithItsName() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = try openVault(in: folder)
        let data = Data("https://mega.nz/file/abc#the-key".utf8)
        let sealed = try vault.seal(data, name: "open-links")
        #expect(sealed.range(of: Data("mega.nz".utf8)) == nil)
        #expect(try vault.open(sealed, name: "open-links") == data)
        #expect(throws: VaultError.damaged) { try vault.open(sealed, name: "settings") }
        #expect(throws: VaultError.damaged) { try vault.open(sealed.dropLast(), name: "open-links") }
        #expect(throws: VaultError.damaged) { try vault.open(Data(), name: "open-links") }
        for index in [0, 5, sealed.count / 2, sealed.count - 1] {
            var changed = sealed
            changed[index] ^= 0x80
            #expect(throws: VaultError.damaged) { try vault.open(changed, name: "open-links") }
        }
        // The same data sealed again is other bytes, and another vault cannot open it.
        #expect(try vault.seal(data, name: "open-links") != sealed)
        let other = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: other) }
        #expect(throws: VaultError.damaged) { try openVault(in: other).open(sealed, name: "open-links") }
    }

    @Test(arguments: [0, 1, 1019, 1020, 1021, 5000])
    func sealedDataHidesItsExactSize(count: Int) throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = try openVault(in: folder)
        let data = Data((0..<count).map { UInt8(truncatingIfNeeded: $0) })
        let sealed = try vault.seal(data, name: "x")
        // The mark (4), the nonce (12) and the tag (16) around blocks of 1024 bytes.
        #expect((sealed.count - 32) % 1024 == 0)
        #expect(sealed.count - 32 >= count + 4)
        #expect(try vault.open(sealed, name: "x") == data)
    }

    @Test func eraseTurnsTheVaultOffAndRemovesItsFile() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = try openVault(in: folder)
        #expect(throws: VaultError.wrongPassword) { try vault.turnOff(password: "not the password") }
        #expect(vault.state == .unlocked)
        try vault.turnOff(password: password)
        #expect(vault.state == .off)
        #expect(!FileManager.default.fileExists(atPath: folder.appending(path: "vault.json").path))
    }
}

struct SealedStorageTests {
    @Test func withTheLockOnAClearFileIsNeverReadAndNeverWritten() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = Vault(directory: folder, cost: testCost)
        let file = SealedFile(plain: folder.appending(path: "open-links.json"), name: "open-links", vault: vault)
        // No app lock: a clear, private file.
        try file.write(Data("clear links".utf8))
        #expect(try file.read() == Data("clear links".utf8))
        #expect(try FileManager.default.attributesOfItem(atPath: file.plain.path)[.posixPermissions] as? Int == 0o600)

        try vault.create(password: password)
        // The clear file of before is not used.
        #expect(try file.read() == nil)
        try file.write(Data("sealed links".utf8))
        #expect(!FileManager.default.fileExists(atPath: file.plain.path))
        #expect(!contains(file.sealed, "sealed links"))
        #expect(try file.read() == Data("sealed links".utf8))
        // A clear file that somebody puts there is not read.
        try Data("planted".utf8).write(to: file.plain)
        #expect(try file.read() == Data("sealed links".utf8))

        vault.lockNow()
        #expect(throws: VaultError.locked) { try file.read() }
        #expect(throws: VaultError.locked) { try file.write(Data("x".utf8)) }
        #expect(try Data(contentsOf: file.plain) == Data("planted".utf8))
    }

    @Test func secretsAreSealedAndALockedVaultNeverFallsBackToTheKeychain() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = try openVault(in: folder)
        let secrets = Secrets(vault: vault, directory: folder)
        #expect(try secrets.load(account: "session", service: "app.megaglass.session") == nil)
        try secrets.save("the-session-token", account: "session", service: "app.megaglass.session")
        try secrets.save("an-api-key", account: "provider", service: "app.megaglass.bypass")
        #expect(try secrets.load(account: "session", service: "app.megaglass.session") == "the-session-token")
        #expect(try secrets.load(account: "provider", service: "app.megaglass.bypass") == "an-api-key")
        #expect(!contains(secrets.file.sealed, "the-session-token"))
        #expect(!contains(secrets.file.sealed, "app.megaglass"))
        try secrets.delete(account: "provider", service: "app.megaglass.bypass")
        #expect(try secrets.load(account: "provider", service: "app.megaglass.bypass") == nil)

        vault.lockNow()
        #expect(throws: VaultError.locked) { try secrets.load(account: "session", service: "app.megaglass.session") }
        #expect(throws: VaultError.locked) { try secrets.save("x", account: "session", service: "app.megaglass.session") }
        #expect(throws: VaultError.locked) { try secrets.delete(account: "session", service: "app.megaglass.session") }

        let next = Vault(directory: folder, cost: testCost)
        try next.unlock(password: password)
        #expect(try Secrets(vault: next, directory: folder).load(account: "session", service: "app.megaglass.session") == "the-session-token")
    }

    @Test func clearCopiesFromAnInterruptedChangeGoIntoTheSealedFiles() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = try openVault(in: folder)
        let secrets = Secrets(vault: vault, directory: folder)
        try secrets.save("the-sealed-token", account: "session", service: "app.megaglass.session")
        // The sealed value wins; a value that only the clear copy has is taken.
        let names = try secrets.adopt(["app.megaglass.session/session": "an-older-clear-token",
                                       "app.megaglass.bypass/provider": "a-clear-key"])
        #expect(names == ["app.megaglass.session/session", "app.megaglass.bypass/provider"])
        #expect(try secrets.load(account: "session", service: "app.megaglass.session") == "the-sealed-token")
        #expect(try secrets.load(account: "provider", service: "app.megaglass.bypass") == "a-clear-key")
        #expect(try secrets.adopt([:]).isEmpty)

        let settings = try SealedSettings(file: SealedFile(plain: folder.appending(path: "settings"), name: "settings", vault: vault))
        settings.set("grid", forKey: "viewMode")
        let clear = MemoryStore()
        clear.set("list", forKey: "viewMode")
        clear.set("/Users/somebody/Private Downloads", forKey: "downloadFolder")
        try settings.adopt(from: clear, keys: ["viewMode", "downloadFolder", "gridSize"])
        #expect(settings.object(forKey: "viewMode") as? String == "grid")
        #expect(settings.object(forKey: "downloadFolder") as? String == "/Users/somebody/Private Downloads")
        #expect(settings.object(forKey: "gridSize") == nil)
        // Locked: nothing is taken, and the caller keeps the clear copies.
        vault.lockNow()
        #expect(throws: VaultError.locked) { try secrets.adopt(["a/b": "c"]) }
    }

    @Test func aChangedSecretsFileIsAnErrorNotAnEmptyStore() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = try openVault(in: folder)
        let secrets = Secrets(vault: vault, directory: folder)
        try secrets.save("the-session-token", account: "session", service: "app.megaglass.session")
        var bytes = try Data(contentsOf: secrets.file.sealed)
        bytes[bytes.count - 1] ^= 1
        try bytes.write(to: secrets.file.sealed)
        #expect(throws: VaultError.damaged) { try secrets.load(account: "session", service: "app.megaglass.session") }
        // A save must not replace a file that it cannot read.
        #expect(throws: VaultError.damaged) { try secrets.save("x", account: "other", service: "app.megaglass.bypass") }
    }
}

struct LockedSettingsTests {
    @Test func withTheLockOnThePreferencesAreSealedAndOnlyStartKeysStayInDefaults() throws {
        let defaults = MemoryStore()
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = try openVault(in: folder)
        let file = SealedFile(plain: folder.appending(path: "settings"), name: "settings", vault: vault)

        let settings = AppSettings(store: LockedSettings(start: defaults, startKeys: AppSettings.startKeys,
                                                         sealed: try SealedSettings(file: file)))
        settings.downloadFolder = URL(filePath: "/Users/somebody/Private Downloads")
        settings.clipboardWatch = true
        settings.workerThreads = 3
        settings.showMenuBarExtra = false
        settings.setFolderView(FolderView(mode: .grid, sortKey: .size, ascending: false), for: .folder(77))

        #expect(defaults.object(forKey: "downloadFolder") == nil)
        #expect(defaults.object(forKey: "clipboardWatch") == nil)
        #expect(defaults.object(forKey: "folderViews") == nil)
        #expect(defaults.object(forKey: "protectorHosts") == nil)
        #expect(defaults.number("workerThreads") == 3)
        #expect(defaults.object(forKey: "showMenuBarExtra") as? Bool == false)
        #expect(!contains(file.sealed, "Private Downloads"))

        // The next start: locked first, then the sealed values show.
        vault.lockNow()
        let locked = AppSettings(store: LockedSettings(start: defaults, startKeys: AppSettings.startKeys))
        #expect(locked.workerThreads == 3)
        #expect(locked.showMenuBarExtra == false)
        #expect(locked.clipboardWatch == false)
        #expect(locked.downloadFolder.path != "/Users/somebody/Private Downloads")
        // A change while locked is not kept, and does not go to UserDefaults.
        locked.clipboardWatch = true
        locked.askWhereToDownload = true
        #expect(defaults.object(forKey: "clipboardWatch") == nil)
        #expect(defaults.object(forKey: "askWhereToDownload") == nil)
        #expect(throws: VaultError.locked) { _ = try SealedSettings(file: file) }

        try vault.unlock(password: password)
        locked.attach(LockedSettings(start: defaults, startKeys: AppSettings.startKeys, sealed: try SealedSettings(file: file)))
        #expect(locked.downloadFolder.path == "/Users/somebody/Private Downloads")
        #expect(locked.clipboardWatch)
        #expect(!locked.askWhereToDownload)
        #expect(locked.folderView(for: .folder(77)) == FolderView(mode: .grid, sortKey: .size, ascending: false))
    }

    @Test func attachingAStoreDoesNotWriteTheValuesBack() throws {
        let defaults = MemoryStore()
        let empty = MemoryStore()
        defaults.set(12, forKey: "downloadConnections")
        let settings = AppSettings(store: defaults)
        #expect(settings.downloadConnections == 12)
        settings.attach(empty)
        #expect(settings.downloadConnections == 8)
        // A default value stays "not set".
        #expect(empty.object(forKey: "downloadConnections") == nil)
        #expect(empty.object(forKey: "gridSize") == nil)
        settings.downloadConnections = 4
        #expect(empty.number("downloadConnections") == 4)
        #expect(defaults.number("downloadConnections") == 12)
    }

    @Test func aChangedSettingsFileIsAnError() throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = try openVault(in: folder)
        let file = SealedFile(plain: folder.appending(path: "settings"), name: "settings", vault: vault)
        try SealedSettings(file: file).replaceAll(["viewMode": "grid"])
        #expect(try SealedSettings(file: file).object(forKey: "viewMode") as? String == "grid")
        try Data("not sealed".utf8).write(to: file.sealed)
        #expect(throws: VaultError.damaged) { _ = try SealedSettings(file: file) }
    }
}

struct AppLockTests {
    @Test func wrongPasswordsAreCountedAndSlowTheNextCheck() async throws {
        let defaults = MemoryStore()
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        _ = try openVault(in: folder)

        let lock = AppLock(vault: Vault(directory: folder, cost: testCost), defaults: defaults)
        #expect(lock.phase == .locked)
        for _ in 0..<4 {
            await #expect(throws: VaultError.wrongPassword) { try await lock.unlock(password: "not the password") }
        }
        #expect(lock.phase == .locked)
        #expect(lock.retryDelay == .zero)
        await #expect(throws: VaultError.wrongPassword) { try await lock.unlock(password: "not the password") }
        #expect(lock.retryDelay == .seconds(1))
        // The count stays for the next start of the app.
        let next = AppLock(vault: Vault(directory: folder, cost: testCost), defaults: defaults)
        #expect(next.retryDelay == .seconds(1))
        defaults.set(40, forKey: "unlockFailures")
        #expect(next.retryDelay == .seconds(60))
        defaults.set(4, forKey: "unlockFailures")
        try await next.unlock(password: password)
        #expect(next.phase == .unlocked)
        #expect(next.retryDelay == .zero)
        #expect(defaults.object(forKey: "unlockFailures") == nil)
    }
}

/// These tests set the database key of the process: they run one after the other.
@Suite(.serialized)
struct DatabaseKeyTests {
    private static let marker = "PLAINTEXTMARKER-holiday.jpg"

    /// Opens a database the way the engine does, and writes or reads one name.
    private static func database(_ file: URL, write: Bool) -> String? {
        var db: OpaquePointer?
        defer { sqlite3_close(db) }
        guard sqlite3_open_v2(file.path, &db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX, nil) == SQLITE_OK,
              sqlite3_exec(db, "PRAGMA journal_mode=WAL;", nil, nil, nil) == SQLITE_OK else { return nil }
        if write {
            let sql = "CREATE TABLE IF NOT EXISTS nodes (name text); INSERT INTO nodes VALUES ('\(marker)');"
            guard sqlite3_exec(db, sql, nil, nil, nil) == SQLITE_OK else { return nil }
        }
        var statement: OpaquePointer?
        defer { sqlite3_finalize(statement) }
        guard sqlite3_prepare_v2(db, "SELECT name FROM nodes LIMIT 1", -1, &statement, nil) == SQLITE_OK,
              sqlite3_step(statement) == SQLITE_ROW, let text = sqlite3_column_text(statement, 0) else { return nil }
        return String(cString: text)
    }

    private static func restoreSharedAccess() {
        _ = MGVault.setDatabaseAccess(.plain, key: nil, length: 0)
    }

    @Test func withTheLockOnADatabaseAndItsLogAreEncrypted() throws {
        _ = Vault.shared // Its first use sets the access of the process; not in the middle of this test.
        defer { Self.restoreSharedAccess() }
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let file = folder.appending(path: "megaclient_statecache.db")

        let vault = Vault(directory: folder, cost: testCost, controlsDatabases: true)
        #expect(MGVault.databaseAccess == .plain)
        try vault.create(password: password)
        #expect(MGVault.databaseAccess == .keyed)

        // The write-ahead log has the content while the connection is open.
        var db: OpaquePointer?
        #expect(sqlite3_open_v2(file.path, &db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE, nil) == SQLITE_OK)
        #expect(sqlite3_exec(db, "PRAGMA journal_mode=WAL; CREATE TABLE nodes (name text); INSERT INTO nodes VALUES ('\(Self.marker)');", nil, nil, nil) == SQLITE_OK)
        #expect((try? Data(contentsOf: URL(filePath: file.path + "-wal")))?.isEmpty == false)
        #expect(!contains(URL(filePath: file.path + "-wal"), Self.marker))
        sqlite3_close(db)

        #expect(!contains(file, Self.marker))
        #expect(!contains(file, "SQLite format 3"))
        #expect(!contains(file, "CREATE TABLE"))
        #expect(Self.database(file, write: false) == Self.marker)

        // Locked: no database opens, and no new one is made.
        vault.lockNow()
        #expect(MGVault.databaseAccess == .refused)
        #expect(Self.database(file, write: false) == nil)
        let fresh = folder.appending(path: "new.db")
        #expect(Self.database(fresh, write: true) == nil)
        #expect(((try? Data(contentsOf: fresh)) ?? Data()).isEmpty)

        // The next start: refused until the password is correct.
        let next = Vault(directory: folder, cost: testCost, controlsDatabases: true)
        #expect(MGVault.databaseAccess == .refused)
        #expect(throws: VaultError.wrongPassword) { try next.unlock(password: "not the password") }
        #expect(Self.database(file, write: false) == nil)
        try next.unlock(password: password)
        #expect(Self.database(file, write: false) == Self.marker)

        // Without the key (no app lock), and with the key of another vault, it does not open.
        Self.restoreSharedAccess()
        #expect(Self.database(file, write: false) == nil)
        let otherFolder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: otherFolder) }
        let other = Vault(directory: otherFolder, cost: testCost, controlsDatabases: true)
        try other.create(password: password)
        #expect(Self.database(file, write: false) == nil)
    }

    @Test func aWrongKeyLengthRefusesAllDatabases() {
        _ = Vault.shared
        defer { Self.restoreSharedAccess() }
        let short = [UInt8](repeating: 7, count: 16)
        #expect(!MGVault.setDatabaseAccess(.keyed, key: short, length: 16))
        #expect(MGVault.databaseAccess == .refused)
        #expect(!MGVault.setDatabaseAccess(.keyed, key: nil, length: 0))
        #expect(MGVault.databaseAccess == .refused)
    }

    @Test func theSweepRemovesDatabasesOfTheOtherKind() throws {
        _ = Vault.shared
        defer { Self.restoreSharedAccess() }
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let nested = folder.appending(path: "links/one")
        try FileManager.default.createDirectory(at: nested, withIntermediateDirectories: true)
        let clear = folder.appending(path: "clear.db")
        let encrypted = nested.appending(path: "encrypted.db")
        let other = folder.appending(path: "megaclient_syncconfig_x.0")
        let emptyWithLog = folder.appending(path: "empty.db")

        Self.restoreSharedAccess()
        #expect(Self.database(clear, write: true) == Self.marker)
        #expect(contains(clear, "SQLite format 3"))
        let vault = Vault(directory: folder, cost: testCost, controlsDatabases: true)
        try vault.create(password: password)
        #expect(Self.database(encrypted, write: true) == Self.marker)
        try Data("not a database".utf8).write(to: other)

        // A new clear database with all its content still in the write-ahead log.
        func prepareEmpty() throws {
            try Data().write(to: emptyWithLog)
            try (Data(count: 56) + Data("SQLite format 3\0".utf8) + Data(count: 100)).write(to: URL(filePath: emptyWithLog.path + "-wal"))
        }

        // With the app lock on: the clear database goes, with its log files.
        try prepareEmpty()
        try Data("x".utf8).write(to: URL(filePath: clear.path + "-wal"))
        #expect(DatabaseSweep.run(in: [folder], encrypted: true) == 2)
        #expect(!FileManager.default.fileExists(atPath: clear.path))
        #expect(!FileManager.default.fileExists(atPath: clear.path + "-wal"))
        #expect(!FileManager.default.fileExists(atPath: emptyWithLog.path + "-wal"))
        #expect(FileManager.default.fileExists(atPath: encrypted.path))
        #expect(FileManager.default.fileExists(atPath: other.path))
        #expect(Self.database(encrypted, write: false) == Self.marker)

        // With the app lock off: the encrypted database goes; a clear one stays.
        Self.restoreSharedAccess()
        #expect(Self.database(clear, write: true) == Self.marker)
        #expect(DatabaseSweep.run(in: [folder], encrypted: false) == 1)
        #expect(!FileManager.default.fileExists(atPath: encrypted.path))
        #expect(FileManager.default.fileExists(atPath: clear.path))
        #expect(FileManager.default.fileExists(atPath: other.path))
        #expect(DatabaseSweep.run(in: [folder], encrypted: false) == 0)
    }

    /// The databases that the engine made ("*.db", and "metadata" of its streaming cache),
    /// each with its bytes on disk: the file and its write-ahead log.
    private static func engineDatabases(in folder: URL) -> [(file: URL, bytes: Data)] {
        (FileManager.default.enumerator(at: folder, includingPropertiesForKeys: nil)?.allObjects as? [URL] ?? [])
            .filter { $0.pathExtension == "db" || $0.lastPathComponent == "metadata" }
            .map { ($0, ((try? Data(contentsOf: $0)) ?? Data()) + ((try? Data(contentsOf: URL(filePath: $0.path + "-wal"))) ?? Data())) }
            .filter { !$0.bytes.isEmpty }
    }

    private static let clearMark = Data("SQLite format 3".utf8)

    @Test func theDatabasesThatARealEngineMakesAreEncryptedWithTheLockOn() async throws {
        // The engine opens databases as soon as it is made (its preferences, and the index of
        // its streaming cache). So the app makes no engine before you unlock it, and this test
        // checks the real engine, not only SQLite.
        _ = Vault.shared
        defer { Self.restoreSharedAccess() }
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let vault = Vault(directory: folder, cost: testCost, controlsDatabases: true)
        try vault.create(password: password)

        let keyed = AppPaths.ensure(folder.appending(path: "keyed"))
        let engine = MegaEngine(kind: .account, id: UUID().uuidString, basePath: keyed, workerThreads: 1,
                                thumbnailDirectory: folder.appending(path: "thumbnails-1"))
        defer { engine.shutdown() }
        #expect(await eventually { Self.engineDatabases(in: keyed).contains { $0.file.pathExtension == "db" } })
        for database in Self.engineDatabases(in: keyed) {
            #expect(database.bytes.range(of: Self.clearMark) == nil, "\(database.file.lastPathComponent) is clear text")
            #expect(database.bytes.range(of: Data("CREATE TABLE".utf8)) == nil, "\(database.file.lastPathComponent) is clear text")
        }
        // The sweep keeps them with the app lock on.
        #expect(DatabaseSweep.run(in: [keyed], encrypted: true) == 0)

        // Without the app lock, the same engine makes clear databases: the check above is real.
        Self.restoreSharedAccess()
        let plain = AppPaths.ensure(folder.appending(path: "plain"))
        let other = MegaEngine(kind: .account, id: UUID().uuidString, basePath: plain, workerThreads: 1,
                               thumbnailDirectory: folder.appending(path: "thumbnails-2"))
        defer { other.shutdown() }
        #expect(await eventually { Self.engineDatabases(in: plain).contains { $0.file.pathExtension == "db" } })
        let clear = Self.engineDatabases(in: plain)
        #expect(clear.allSatisfy { $0.bytes.range(of: Self.clearMark) != nil })
        // When the app lock comes on, the sweep removes each of them.
        #expect(DatabaseSweep.run(in: [plain], encrypted: true) == clear.count)
        #expect(Self.engineDatabases(in: plain).isEmpty)
    }
}

private func eventually(_ condition: () async -> Bool) async -> Bool {
    for _ in 0..<100 {
        if await condition() { return true }
        try? await Task.sleep(for: .milliseconds(50))
    }
    return await condition()
}

struct ClearDataTests {
    @Test func theThumbnailSweepCoversAllTheCachesAlsoOfLinksThatAreNotOpen() throws {
        let root = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: root) }
        // The caches of the account and of two saved links, from before the lock was on.
        for scope in ["account", "link-A", "link-B"] {
            let generation = root.appending(path: "\(scope)/GEN")
            try FileManager.default.createDirectory(at: generation, withIntermediateDirectories: true)
            try Data("GEN".utf8).write(to: root.appending(path: "\(scope)/generation"))
            try Data("clear image".utf8).write(to: generation.appending(path: "t1.jpg"))
            try Data("unfinished".utf8).write(to: generation.appending(path: "x.partial"))
            try Data("sealed image".utf8).write(to: generation.appending(path: "t2.sealed"))
        }
        func names() -> [String] {
            (FileManager.default.enumerator(at: root, includingPropertiesForKeys: nil)?.allObjects as? [URL] ?? [])
                .filter { !$0.hasDirectoryPath }.map(\.lastPathComponent).sorted()
        }
        // With the app lock on: only sealed files stay, in each cache.
        #expect(AppPaths.sweepThumbnails(in: root, sealed: true) == 6)
        #expect(names() == ["generation", "generation", "generation", "t2.sealed", "t2.sealed", "t2.sealed"])
        #expect(AppPaths.sweepThumbnails(in: root, sealed: true) == 0)
        // With the app lock off: the sealed files cannot be opened, so they go.
        #expect(AppPaths.sweepThumbnails(in: root, sealed: false) == 3)
        #expect(names() == ["generation", "generation", "generation"])
    }

    @Test(arguments: [("NSNavLastRootDirectory", true), ("NSNavPanelExpandedSizeForOpenMode", true),
                      ("NSOSPLastRootDirectory", true), ("NSWindow Frame main", false),
                      ("showMenuBarExtra", false), ("previousBrowser", false)])
    func onlyThePreferenceKeysOfFileDialogsAreSystemTraces(key: String, isTrace: Bool) {
        #expect(AppPaths.isDialogTrace(key) == isTrace)
    }
}

struct SealedThumbnailTests {
    private static func png() throws -> Data {
        let context = try #require(CGContext(data: nil, width: 8, height: 8, bitsPerComponent: 8, bytesPerRow: 0,
                                             space: CGColorSpaceCreateDeviceRGB(),
                                             bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue))
        context.setFillColor(CGColor(red: 1, green: 0, blue: 0, alpha: 1))
        context.fill(CGRect(x: 0, y: 0, width: 8, height: 8))
        let image = try #require(context.makeImage())
        let data = NSMutableData()
        let destination = try #require(CGImageDestinationCreateWithData(data, UTType.png.identifier as CFString, 1, nil))
        CGImageDestinationAddImage(destination, image, nil)
        #expect(CGImageDestinationFinalize(destination))
        return data as Data
    }

    private actor Counter {
        var count = 0
        func add() { count += 1 }
    }

    @Test func withTheLockOnTheDiskCacheHasOnlySealedImages() async throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let engine = MegaEngine(kind: .folderLink, id: UUID().uuidString, basePath: folder.appending(path: "engine"),
                                workerThreads: 1, thumbnailDirectory: folder.appending(path: "engine-thumbnails"))
        defer { engine.shutdown() }
        let vault = try openVault(in: folder)
        let cache = folder.appending(path: "cache")
        let image = try Self.png()
        let fetches = Counter()
        let fetch: @Sendable (UInt64, MEGANode?, Bool, URL) async throws -> Void = { _, _, _, url in
            await fetches.add()
            try image.write(to: url)
        }
        func files() -> [URL] {
            (FileManager.default.enumerator(at: cache, includingPropertiesForKeys: [.isRegularFileKey])?.allObjects as? [URL] ?? [])
                .filter { (try? $0.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile) == true && $0.lastPathComponent != "generation" }
        }

        var store: ThumbnailStore? = ThumbnailStore(sdk: engine.sdk, directory: cache, vault: vault, fetchAttribute: fetch)
        #expect(await store?.thumbnail(42) != nil)
        #expect(files().map(\.pathExtension) == ["sealed"])
        let sealed = try Data(contentsOf: try #require(files().first))
        // No image in clear text: not the PNG signature, not the PNG data.
        #expect(sealed.range(of: image.prefix(8)) == nil)
        #expect(sealed.range(of: image.suffix(12)) == nil)

        // A new store reads the sealed file, with no download.
        store = nil
        let restored = ThumbnailStore(sdk: engine.sdk, directory: cache, vault: vault, fetchAttribute: fetch)
        #expect(await restored.thumbnail(42) != nil)
        #expect(await fetches.count == 1)

        // A sealed image does not open as the image of another file.
        let source = try #require(files().first)
        try FileManager.default.copyItem(at: source, to: source.deletingLastPathComponent().appending(path: "t2b.sealed"))
        #expect(await restored.thumbnail(0x2b) != nil)
        #expect(await fetches.count == 2)

        // Locked: nothing shows, and the engine file does not stay on disk in clear text.
        vault.lockNow()
        #expect(await restored.thumbnail(99) == nil)
        #expect(files().allSatisfy { $0.pathExtension == "sealed" })
    }

    @Test func imagesOfTheOtherKindAreRemovedWhenTheStoreStarts() async throws {
        let folder = try temporaryFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let engine = MegaEngine(kind: .folderLink, id: UUID().uuidString, basePath: folder.appending(path: "engine"),
                                workerThreads: 1, thumbnailDirectory: folder.appending(path: "engine-thumbnails"))
        defer { engine.shutdown() }
        let off = Vault(directory: folder.appending(path: "no-vault"), cost: testCost)
        let cache = folder.appending(path: "cache")
        let image = try Self.png()
        let fetch: @Sendable (UInt64, MEGANode?, Bool, URL) async throws -> Void = { _, _, _, url in try image.write(to: url) }
        var store: ThumbnailStore? = ThumbnailStore(sdk: engine.sdk, directory: cache, vault: off, fetchAttribute: fetch)
        #expect(await store?.thumbnail(42) != nil)
        store = nil
        func extensions() -> Set<String> {
            Set((FileManager.default.enumerator(at: cache, includingPropertiesForKeys: nil)?.allObjects as? [URL] ?? [])
                .map(\.pathExtension).filter { !$0.isEmpty })
        }
        #expect(extensions() == ["jpg"])
        // The app lock is on at the next start, and still locked: the clear images go.
        let vault = try openVault(in: folder)
        vault.lockNow()
        _ = ThumbnailStore(sdk: engine.sdk, directory: cache, vault: vault, fetchAttribute: fetch)
        #expect(extensions().isEmpty)
    }
}
