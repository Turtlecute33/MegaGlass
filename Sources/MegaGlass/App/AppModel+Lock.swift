import AppKit
import Foundation

/// The actions of the app lock that move data between clear and sealed storage.
extension AppModel {
    /// The Keychain items that the app lock moves to its sealed file.
    static var secretItems: [(service: String, account: String)] {
        [(Keychain.sessionService, "session")] + BypassProvider.all.map { (BypassCenter.keychainService, $0.id) }
    }

    /// Turns the app lock on, moves the saved data into it and starts the app again. The
    /// engine databases are clear text until then: the quit removes them, and the engine
    /// loads the account again into encrypted databases.
    func turnOnLock(password: String) async throws {
        let vault = lock.vault
        guard vault.state == .off, !lock.isBusy else { throw VaultError.alreadyOn }
        lock.isBusy = true
        defer { lock.isBusy = false }
        let defaults = AppSettings.standardDefaults
        try await AppLock.offMain { try vault.create(password: password) }
        let sealed: SealedSettings
        do {
            // After the slow password step: a login or a link from that time is not lost. A
            // Keychain that refuses a read stops the change.
            var secrets: [String: String] = [:]
            for item in Self.secretItems {
                if let value = try Keychain.load(account: item.account, service: item.service) {
                    secrets[item.service + "/" + item.account] = value
                }
            }
            try Secrets.shared.update { $0 = secrets }
            sealed = try SealedSettings(file: AppSettings.sealedFile)
            var values: [String: Any] = [:]
            for key in AppSettings.sealedKeys { values[key] = defaults.object(forKey: key) }
            try sealed.replaceAll(values)
            // Last: this write removes the clear file.
            if let links = try? Data(contentsOf: LinkCenter.savedFile.plain) { try LinkCenter.savedFile.write(links) }
        } catch {
            // No clear copy is removed yet: go back to no app lock. The sealed files first: a
            // vault that is gone while they stay looks like a removed key file.
            Secrets.shared.file.remove()
            AppSettings.sealedFile.remove()
            try? FileManager.default.removeItem(at: LinkCenter.savedFile.sealed)
            vault.erase()
            lock.refresh()
            throw error
        }
        // The sealed copies exist: remove the clear ones.
        settings.attach(LockedSettings(start: defaults, startKeys: AppSettings.startKeys, sealed: sealed))
        for key in AppSettings.sealedKeys { defaults.removeObject(forKey: key) }
        var keychainError: (any Error)?
        for item in Self.secretItems {
            do { try Keychain.delete(account: item.account, service: item.service) } catch { keychainError = error }
        }
        lock.refresh()
        if let keychainError {
            // The app lock is on, but a copy stays in the Keychain: say so before the restart.
            // Each later unlock tries again to remove it.
            let alert = NSAlert()
            alert.messageText = "A Keychain item was not removed"
            alert.informativeText = "The app lock is on, but the Keychain still has a copy of the session token or of an API key. MegaGlass tries again at each unlock. You can also remove the items “app.megaglass.session” and “app.megaglass.bypass” in Keychain Access. \(keychainError.localizedDescription)"
            alert.runModal()
        }
        Relaunch.run(activate: true)
    }

    /// Turns the app lock off: the saved data goes back to the Keychain and to clear files,
    /// and the app starts again. The encrypted engine databases are removed at that start.
    func turnOffLock(password: String) async throws {
        let vault = lock.vault
        guard vault.state == .unlocked, !lock.isBusy else { throw VaultError.locked }
        lock.isBusy = true
        defer { lock.isBusy = false }
        try await AppLock.offMain { try vault.verify(password: password) }
        let secrets = try Secrets.shared.sealedValues()
        let links = try LinkCenter.savedFile.read()
        var saved: [(service: String, account: String)] = []
        do {
            for (name, value) in secrets {
                let parts = name.split(separator: "/", maxSplits: 1).map(String.init)
                guard parts.count == 2 else { continue }
                try Keychain.save(value, account: parts[1], service: parts[0])
                saved.append((parts[0], parts[1]))
            }
        } catch {
            // The lock stays on: no clear copy stays in the Keychain.
            for item in saved { try? Keychain.delete(account: item.account, service: item.service) }
            throw error
        }
        let defaults = AppSettings.standardDefaults
        if let sealedSettings {
            for key in AppSettings.sealedKeys {
                if let value = sealedSettings.object(forKey: key) { defaults.set(value, forKey: key) }
            }
        }
        settings.attach(defaults)
        if let links { try? SealedFile.writePrivate(links, to: LinkCenter.savedFile.plain) }
        // The sealed files go before the vault: a vault that is gone while they stay looks
        // like a removed key file. (An interrupted turn-off leaves the lock on; the next
        // unlock takes the clear copies back into the sealed files.)
        Secrets.shared.file.remove()
        AppSettings.sealedFile.remove()
        try? FileManager.default.removeItem(at: LinkCenter.savedFile.sealed)
        vault.erase()
        lock.refresh()
        Relaunch.run(activate: true)
    }

    func changeLockPassword(current: String, new: String) async throws {
        let vault = lock.vault
        guard !lock.isBusy else { throw VaultError.locked }
        lock.isBusy = true
        defer { lock.isBusy = false }
        try await AppLock.offMain { try vault.changePassword(current: current, new: new) }
    }

    /// At each unlock: takes back what an interrupted change of the app lock left in clear
    /// text (Keychain items, preferences), and removes the clear copies. In the usual case
    /// there is nothing to do.
    static func finishLockMigration(into sealed: SealedSettings?) {
        var leftovers: [String: String] = [:]
        for item in secretItems {
            if let value = try? Keychain.load(account: item.account, service: item.service) {
                leftovers[item.service + "/" + item.account] = value
            }
        }
        if !leftovers.isEmpty, (try? Secrets.shared.adopt(leftovers)) != nil {
            for item in secretItems { try? Keychain.delete(account: item.account, service: item.service) }
        }
        let defaults = AppSettings.standardDefaults
        let present = AppSettings.sealedKeys.filter { defaults.object(forKey: $0) != nil }
        if let sealed, !present.isEmpty, (try? sealed.adopt(from: defaults, keys: present)) != nil {
            for key in present { defaults.removeObject(forKey: key) }
        }
        try? FileManager.default.removeItem(at: LinkCenter.savedFile.plain)
    }

    /// Locks the app: it starts again, locked.
    func lockNow(activate: Bool = true) {
        // Not in the middle of a change of the password or of the lock.
        guard lock.phase == .unlocked, !lock.isBusy else { return }
        Relaunch.run(activate: activate)
    }
}
