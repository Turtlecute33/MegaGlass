import AppKit
import Foundation

/// The actions of the app lock that move data between clear and sealed storage.
extension AppModel {
    /// The Keychain items that the app lock moves to its sealed file.
    static var secretItems: [(service: String, account: String)] {
        [(Keychain.sessionService, "session")] + BypassProvider.all.map { (BypassCenter.keychainService, $0.id) }
    }

    /// Turns the app lock on, moves the saved data into it and starts the app again. The
    /// engine databases are clear text until then: the new start removes them, and the engine
    /// loads the account again into encrypted databases.
    func turnOnLock(password: String) async throws {
        let vault = lock.vault
        guard vault.state == .off, !lock.isBusy else { throw VaultError.alreadyOn }
        lock.isBusy = true
        defer { lock.isBusy = false }
        // A Keychain that refuses a read stops the change before it starts.
        var secrets: [String: String] = [:]
        for item in Self.secretItems {
            if let value = try Keychain.load(account: item.account, service: item.service) {
                secrets[item.service + "/" + item.account] = value
            }
        }
        let links = try LinkCenter.savedFile.read()
        let defaults = AppSettings.standardDefaults
        try await AppLock.offMain { try vault.create(password: password) }
        let sealed: SealedSettings
        do {
            try Secrets.shared.update { $0 = secrets }
            sealed = try SealedSettings(file: AppSettings.sealedFile)
            var values: [String: Any] = [:]
            for key in AppSettings.sealedKeys { values[key] = defaults.object(forKey: key) }
            try sealed.replaceAll(values)
            // Last: this write removes the clear file.
            if let links { try LinkCenter.savedFile.write(links) }
        } catch {
            // No clear copy is removed yet: go back to no app lock.
            vault.erase()
            Secrets.shared.file.remove()
            AppSettings.sealedFile.remove()
            try? FileManager.default.removeItem(at: LinkCenter.savedFile.sealed)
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
            let alert = NSAlert()
            alert.messageText = "A Keychain item was not removed"
            alert.informativeText = "The app lock is on, but the Keychain still has a copy of the session token or of an API key. Remove the items “app.megaglass.session” and “app.megaglass.bypass” in Keychain Access. \(keychainError.localizedDescription)"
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
        for (name, value) in secrets {
            let parts = name.split(separator: "/", maxSplits: 1).map(String.init)
            guard parts.count == 2 else { continue }
            try Keychain.save(value, account: parts[1], service: parts[0])
        }
        let defaults = AppSettings.standardDefaults
        if let sealedSettings {
            for key in AppSettings.sealedKeys {
                if let value = sealedSettings.object(forKey: key) { defaults.set(value, forKey: key) }
            }
        }
        vault.erase()
        settings.attach(defaults)
        if let links { try? LinkCenter.savedFile.write(links) }
        Secrets.shared.file.remove()
        AppSettings.sealedFile.remove()
        lock.refresh()
        Relaunch.run(activate: true)
    }

    func changeLockPassword(current: String, new: String) async throws {
        let vault = lock.vault
        guard !lock.isBusy else { return }
        lock.isBusy = true
        defer { lock.isBusy = false }
        try await AppLock.offMain { try vault.changePassword(current: current, new: new) }
    }

    /// Locks the app: it starts again, locked.
    func lockNow(activate: Bool = true) {
        guard lock.phase == .unlocked else { return }
        Relaunch.run(activate: activate)
    }
}
