import CryptoKit
import Foundation
import MEGABridge

/// Why the app lock refused an action.
nonisolated enum VaultError: LocalizedError, Equatable {
    case wrongPassword
    case locked
    case damaged
    case weakPassword
    case keyDerivationFailed
    case alreadyOn
    case notOn

    var errorDescription: String? {
        switch self {
        case .wrongPassword: "The password is not correct."
        case .locked: "MegaGlass is locked. Unlock it with your app password."
        case .damaged: "The app lock is on, but its key file on this Mac is missing, damaged or not readable. Quit MegaGlass and start it again. If this message stays, the data cannot be opened: use “Forgot the Password” to erase the local data of MegaGlass, then log in again. If you did not change these files, another person or app did."
        case .weakPassword: "Use a password of \(Vault.minimumPasswordLength) characters or more."
        case .keyDerivationFailed: "There is not sufficient free memory to check the password. Close some apps and try again."
        case .alreadyOn: "The app lock is on already."
        case .notOn: "The app lock is not on."
        }
    }
}

/// The cost of the password check (Argon2id). A larger cost makes each guess slower for an attacker.
nonisolated struct VaultCost: Equatable, Sendable {
    var operations: UInt64
    var memoryBytes: UInt64

    /// About half a second on Apple Silicon, and 256 MiB of memory for each guess.
    static let standard = VaultCost(operations: 4, memoryBytes: 256 * 1024 * 1024)
    /// The header of a vault can be changed by an attacker: a cost outside these limits is refused.
    static let limits = (operations: UInt64(1)...UInt64(64), memoryBytes: UInt64(8 * 1024 * 1024)...UInt64(4096 * 1024 * 1024))
}

/// The app lock: one random master key, wrapped with a key from your password.
///
/// - Password to key: Argon2id, with a random salt.
/// - The master key is wrapped with AES-256-GCM. A wrong password fails the authentication tag.
/// - Each use has its own key from the master key (HKDF-SHA256): the databases, and one for
///   each sealed file name.
/// - The password and the keys are never written to disk. A change of password wraps the same
///   master key again, so the data stays as it is.
/// A sign outside the app folder that the app lock is on (the app uses the Keychain). A person
/// who removes the files of the app lock cannot remove it with them: the app then stays locked
/// and tells you, and does not start with no lock.
nonisolated struct VaultMarker: Sendable {
    let isSet: @Sendable () -> Bool
    let set: @Sendable (Bool) throws -> Void

    static let keychain = VaultMarker(
        isSet: { (try? Keychain.load(account: "on", service: Keychain.lockService)) != String?.none },
        set: { on in
            if on { try Keychain.save("1", account: "on", service: Keychain.lockService) }
            else { try Keychain.delete(account: "on", service: Keychain.lockService) }
        })
}

nonisolated final class Vault: @unchecked Sendable {
    enum State: Sendable { case off, locked, unlocked }

    static let minimumPasswordLength = 8
    /// The vault of the app. It controls the key of the engine databases.
    static let shared: Vault = {
        #if DEBUG
        // Unit tests must not read or change the app lock of the real app.
        if ["swiftpm-testing-helper", "xctest"].contains(ProcessInfo.processInfo.processName) {
            let folder = FileManager.default.temporaryDirectory.appending(path: "megaglass-tests-vault-" + UUID().uuidString)
            return Vault(directory: folder, controlsDatabases: true)
        }
        #endif
        return Vault(directory: AppPaths.support, controlsDatabases: true, marker: .keychain)
    }()

    private struct Header: Codable {
        var version: Int
        var kdf: String
        var operations: UInt64
        var memoryBytes: UInt64
        var salt: Data
        var wrappedKey: Data

        static let kdfName = "argon2id13"
        var cost: VaultCost { VaultCost(operations: operations, memoryBytes: memoryBytes) }

        /// The parameters are part of the authentication: a changed header does not open.
        var authenticated: Data {
            Data("MegaGlass vault \(version) \(kdf) \(operations) \(memoryBytes) ".utf8) + salt
        }
    }

    private let headerFile: URL
    private let cost: VaultCost
    private let controlsDatabases: Bool
    private let marker: VaultMarker?
    private let lock = NSLock()
    /// Held for each change of state together with the database access that goes with it.
    private let transition = NSLock()
    private var header: Header?
    /// The header file exists but cannot be read: the data stays locked.
    private var isDamaged = false
    private var master: SymmetricKey?

    init(directory: URL, cost: VaultCost = .standard, controlsDatabases: Bool = false, marker: VaultMarker? = nil) {
        headerFile = directory.appending(path: "vault.json")
        self.cost = cost
        self.controlsDatabases = controlsDatabases
        self.marker = marker
        // A file that is there but cannot be read or used must not put the data back to clear text.
        if FileManager.default.fileExists(atPath: headerFile.path) {
            if let data = try? Data(contentsOf: headerFile),
               let header = try? JSONDecoder().decode(Header.self, from: data), Self.isValid(header) {
                self.header = header
            } else {
                isDamaged = true
            }
        } else if Self.hasSealedFiles(in: directory) || marker?.isSet() == true {
            // The key file is gone, but the lock was on: somebody removed the file. The app
            // must not start with no lock, load the account again and write it in clear text.
            isDamaged = true
        }
        _ = applyDatabaseAccess()
    }

    private static func hasSealedFiles(in directory: URL) -> Bool {
        ((try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)) ?? [])
            .contains { $0.pathExtension == "sealed" }
    }

    var state: State {
        lock.withLock { master != nil ? .unlocked : (header != nil || isDamaged) ? .locked : .off }
    }

    // MARK: Password

    /// Turns the app lock on, and leaves it unlocked.
    func create(password: String) throws {
        try transition.withLock {
            guard state == .off else { throw VaultError.alreadyOn }
            let master = SymmetricKey(size: .bits256)
            let header = try wrap(master, password: password)
            try write(header)
            lock.withLock {
                self.header = header
                self.master = master
            }
            try? marker?.set(true)
            try applyOrLock()
        }
    }

    /// Slow by design (Argon2id): do not call it on the main thread.
    func unlock(password: String) throws {
        try transition.withLock {
            let master = try unwrap(password: password)
            lock.withLock { self.master = master }
            // Also for a lock that was turned on before the app had this sign.
            if let marker, !marker.isSet() { try? marker.set(true) }
            try applyOrLock()
        }
    }

    func verify(password: String) throws {
        _ = try unwrap(password: password)
    }

    /// Wraps the same master key with the new password: the data stays as it is. A person who
    /// has an old copy of the key file and the old password can still get the master key. To
    /// get a new master key, turn the app lock off and on.
    func changePassword(current: String, new: String) throws {
        try transition.withLock {
            let master = try unwrap(password: current)
            let header = try wrap(master, password: new)
            try write(header)
            lock.withLock { self.header = header }
        }
    }

    /// Removes the key from memory. The engines cannot open a database after this.
    func lockNow() {
        transition.withLock {
            lock.withLock { master = nil }
            _ = applyDatabaseAccess()
        }
    }

    /// Turns the app lock off. Sealed files cannot be opened after this: move their data first.
    func turnOff(password: String) throws {
        _ = try unwrap(password: password)
        try erase()
    }

    /// Removes the sign that the lock is on. Do it before the sealed files go: when the
    /// Keychain refuses, the lock must stay on with all its files.
    func removeSign() throws {
        try marker?.set(false)
    }

    /// Removes the vault without the password. All sealed data is lost. The sign goes first:
    /// a sign that stays while the key file is gone locks the app as damaged. When the sign
    /// cannot go, the key file stays and the lock stays on.
    func erase() throws {
        try transition.withLock {
            try marker?.set(false)
            try? FileManager.default.removeItem(at: headerFile)
            lock.withLock {
                header = nil
                isDamaged = false
                master = nil
            }
            _ = applyDatabaseAccess()
        }
    }

    /// Unlocked only when the engines have the database key, too.
    private func applyOrLock() throws {
        guard applyDatabaseAccess() else {
            lock.withLock { master = nil }
            _ = applyDatabaseAccess()
            throw VaultError.keyDerivationFailed
        }
    }

    // MARK: Sealed data

    private static let magic = Data("MGS1".utf8)
    /// The size of sealed data is a multiple of this: it hides the exact size of the content.
    private static let block = 1024

    /// Encrypts `data` for the place `name`. The result opens only with the same name.
    func seal(_ data: Data, name: String) throws -> Data {
        let key = try fileKey(name)
        var padded = Data(capacity: (data.count + 4 + Self.block) / Self.block * Self.block)
        withUnsafeBytes(of: UInt32(data.count).littleEndian) { padded.append(contentsOf: $0) }
        padded.append(data)
        padded.append(Data(count: (Self.block - padded.count % Self.block) % Self.block))
        let box = try AES.GCM.seal(padded, using: key, authenticating: Self.magic + Data(name.utf8))
        return Self.magic + box.combined!
    }

    func open(_ sealed: Data, name: String) throws -> Data {
        let key = try fileKey(name)
        guard sealed.count > Self.magic.count, sealed.prefix(Self.magic.count) == Self.magic,
              let box = try? AES.GCM.SealedBox(combined: sealed.dropFirst(Self.magic.count)),
              let padded = try? AES.GCM.open(box, using: key, authenticating: Self.magic + Data(name.utf8)),
              padded.count >= 4 else { throw VaultError.damaged }
        let count = Int(padded.prefix(4).enumerated().reduce(UInt32(0)) { $0 | UInt32($1.element) << (8 * UInt32($1.offset)) })
        guard count <= padded.count - 4 else { throw VaultError.damaged }
        return Data(padded.dropFirst(4).prefix(count))
    }

    // MARK: Keys

    private func fileKey(_ name: String) throws -> SymmetricKey {
        guard let master = lock.withLock({ master }) else { throw VaultError.locked }
        return HKDF<SHA256>.deriveKey(inputKeyMaterial: master, info: Data("MegaGlass file \(name)".utf8), outputByteCount: 32)
    }

    /// False when the bridge did not take the key; it refuses all databases then.
    private func applyDatabaseAccess() -> Bool {
        guard controlsDatabases else { return true }
        let (master, isOn) = lock.withLock { (master, header != nil || isDamaged) }
        guard let master else {
            return MGVault.setDatabaseAccess(isOn ? .refused : .plain, key: nil, length: 0)
        }
        let key = HKDF<SHA256>.deriveKey(inputKeyMaterial: master, info: Data("MegaGlass databases".utf8), outputByteCount: 32)
        return key.withUnsafeBytes { MGVault.setDatabaseAccess(.keyed, key: $0.baseAddress, length: UInt($0.count)) }
    }

    private static func isValid(_ header: Header) -> Bool {
        header.version == 1 && header.kdf == Header.kdfName && header.salt.count == 16
            && VaultCost.limits.operations.contains(header.operations)
            && VaultCost.limits.memoryBytes.contains(header.memoryBytes)
    }

    private func wrap(_ master: SymmetricKey, password: String) throws -> Header {
        guard password.count >= Self.minimumPasswordLength else { throw VaultError.weakPassword }
        var salt = Data(count: 16)
        let status = salt.withUnsafeMutableBytes { SecRandomCopyBytes(kSecRandomDefault, 16, $0.baseAddress!) }
        guard status == errSecSuccess else { throw VaultError.keyDerivationFailed }
        var header = Header(version: 1, kdf: Header.kdfName, operations: cost.operations,
                            memoryBytes: cost.memoryBytes, salt: salt, wrappedKey: Data())
        let key = try Self.derive(password: password, salt: salt, cost: cost)
        header.wrappedKey = try master.withUnsafeBytes {
            try AES.GCM.seal($0, using: key, authenticating: header.authenticated).combined!
        }
        return header
    }

    private func unwrap(password: String) throws -> SymmetricKey {
        let (header, damaged) = lock.withLock { (header, isDamaged) }
        guard let header else { throw damaged ? VaultError.damaged : VaultError.notOn }
        let key = try Self.derive(password: password, salt: header.salt, cost: header.cost)
        guard let box = try? AES.GCM.SealedBox(combined: header.wrappedKey),
              var master = try? AES.GCM.open(box, using: key, authenticating: header.authenticated) else {
            throw VaultError.wrongPassword
        }
        defer { master.resetBytes(in: 0..<master.count) }
        guard master.count == 32 else { throw VaultError.damaged }
        return SymmetricKey(data: master)
    }

    /// The same text gives the same key with each keyboard and input method (Unicode NFC).
    /// The byte copies of the password and of the key are set to zero after use.
    private static func derive(password: String, salt: Data, cost: VaultCost) throws -> SymmetricKey {
        var text = Array(password.precomposedStringWithCanonicalMapping.utf8)
        var derived = [UInt8](repeating: 0, count: 32)
        defer {
            text.withUnsafeMutableBytes { if let start = $0.baseAddress { MGVault.zero(start, length: UInt($0.count)) } }
            derived.withUnsafeMutableBytes { if let start = $0.baseAddress { MGVault.zero(start, length: UInt($0.count)) } }
        }
        let done = text.withUnsafeBytes { password in
            derived.withUnsafeMutableBytes { key in
                MGVault.argon2id(key: key.baseAddress!, length: UInt(key.count),
                                 password: password.baseAddress ?? UnsafeRawPointer(key.baseAddress!),
                                 passwordLength: UInt(password.count), salt: salt,
                                 operations: cost.operations, memoryBytes: cost.memoryBytes)
            }
        }
        guard done else { throw VaultError.keyDerivationFailed }
        return SymmetricKey(data: derived)
    }

    private func write(_ header: Header) throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys]
        try SealedFile.writePrivate(try encoder.encode(header), to: headerFile)
    }
}

/// One small file of the app: in clear text without the app lock, sealed with it. With the
/// app lock on, a clear-text copy is never read and never written.
nonisolated struct SealedFile: Sendable {
    let plain: URL
    let name: String
    var vault: Vault = .shared

    var sealed: URL { plain.appendingPathExtension("sealed") }

    /// Nil when there is no file. Throws when the app is locked or the file was changed.
    func read() throws -> Data? {
        switch vault.state {
        case .off: return try? Data(contentsOf: plain)
        case .locked: throw VaultError.locked
        case .unlocked:
            guard let data = try? Data(contentsOf: sealed) else { return nil }
            return try vault.open(data, name: name)
        }
    }

    func write(_ data: Data) throws {
        switch vault.state {
        case .off:
            try Self.writePrivate(data, to: plain)
            try? FileManager.default.removeItem(at: sealed)
        case .locked:
            throw VaultError.locked
        case .unlocked:
            try Self.writePrivate(try vault.seal(data, name: name), to: sealed)
            try? FileManager.default.removeItem(at: plain)
        }
    }

    func remove() {
        try? FileManager.default.removeItem(at: plain)
        try? FileManager.default.removeItem(at: sealed)
    }

    /// Atomic, readable only by this user, and not in backups (each write makes a new file).
    static func writePrivate(_ data: Data, to url: URL) throws {
        AppPaths.ensure(url.deletingLastPathComponent())
        try data.write(to: url, options: .atomic)
        try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
        var file = url
        var values = URLResourceValues()
        values.isExcludedFromBackup = true
        try? file.setResourceValues(values)
    }
}

/// The session token and the API keys. Without the app lock they are in the Keychain. With
/// it, they are in one sealed file, and the Keychain has no copy.
nonisolated struct Secrets: Sendable {
    static let shared = Secrets(vault: .shared, directory: AppPaths.support)
    private static let guardLock = NSLock()

    let vault: Vault
    let file: SealedFile

    init(vault: Vault, directory: URL) {
        self.vault = vault
        file = SealedFile(plain: directory.appending(path: "secrets"), name: "secrets", vault: vault)
    }

    func load(account: String, service: String) throws -> String? {
        switch vault.state {
        case .off: try Keychain.load(account: account, service: service)
        case .locked: throw VaultError.locked
        case .unlocked: try Self.guardLock.withLock { try sealedValues()[service + "/" + account] }
        }
    }

    func save(_ value: String, account: String, service: String) throws {
        switch vault.state {
        case .off: try Keychain.save(value, account: account, service: service)
        case .locked: throw VaultError.locked
        case .unlocked: try update { $0[service + "/" + account] = value }
        }
    }

    func delete(account: String, service: String) throws {
        switch vault.state {
        case .off: try Keychain.delete(account: account, service: service)
        case .locked: throw VaultError.locked
        case .unlocked: try update { $0[service + "/" + account] = nil }
        }
    }

    /// All the sealed secrets, by "service/account".
    func sealedValues() throws -> [String: String] {
        guard let data = try file.read() else { return [:] }
        guard let values = try? JSONDecoder().decode([String: String].self, from: data) else { throw VaultError.damaged }
        return values
    }

    /// Takes clear copies that an interrupted change of the app lock left behind: a value that
    /// the sealed file does not have yet is added. Returns the names that the sealed file has
    /// now, so that the caller can remove the clear copies.
    @discardableResult
    func adopt(_ leftovers: [String: String]) throws -> Set<String> {
        guard !leftovers.isEmpty else { return [] }
        try update { values in
            for (name, value) in leftovers where values[name] == nil { values[name] = value }
        }
        return Set(leftovers.keys)
    }

    func update(_ change: (inout [String: String]) -> Void) throws {
        try Self.guardLock.withLock {
            var values = try sealedValues()
            change(&values)
            try file.write(try JSONEncoder().encode(values))
        }
    }
}

/// Engine databases must agree with the app lock: encrypted with it, clear without it. A
/// database of the other kind cannot be used, and a clear one must not stay on disk. The
/// engine loads the data again from MEGA.
nonisolated enum DatabaseSweep {
    private static let clearHeader = Data("SQLite format 3\0".utf8)

    /// True for a clear-text database, false for an encrypted one, nil for one with no content.
    /// A new database can have all its content in the write-ahead log: its first page is there.
    private static func isClear(_ file: URL) -> Bool? {
        guard let handle = try? FileHandle(forReadingFrom: file) else { return nil }
        defer { try? handle.close() }
        let start = (try? handle.read(upToCount: clearHeader.count)) ?? Data()
        if !start.isEmpty { return start == clearHeader }
        guard let log = try? FileHandle(forReadingFrom: URL(filePath: file.path + "-wal")) else { return nil }
        defer { try? log.close() }
        let frames = (try? log.read(upToCount: 16 * 1024 * 1024)) ?? Data()
        return frames.isEmpty ? nil : frames.range(of: clearHeader) != nil
    }

    /// Returns the number of databases removed.
    @discardableResult
    static func run(in folders: [URL], encrypted: Bool) -> Int {
        var removed = 0
        for folder in folders {
            guard let files = FileManager.default.enumerator(at: folder, includingPropertiesForKeys: nil) else { continue }
            // "metadata" is the index of the streaming cache of the engine.
            for case let file as URL in files where file.pathExtension == "db" || file.lastPathComponent == "metadata" {
                guard let isClear = isClear(file), isClear == encrypted else { continue }
                for suffix in ["", "-wal", "-shm", "-journal"] {
                    try? FileManager.default.removeItem(at: URL(filePath: file.path + suffix))
                }
                removed += 1
            }
        }
        return removed
    }
}
