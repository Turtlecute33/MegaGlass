import Foundation

/// Where the preferences are kept: UserDefaults, or the sealed file of the app lock.
protocol SettingsStore: AnyObject {
    func object(forKey key: String) -> Any?
    func set(_ value: Any?, forKey key: String)
    func removeObject(forKey key: String)
}

extension UserDefaults: SettingsStore {}

extension SettingsStore {
    func text(_ key: String) -> String? { object(forKey: key) as? String }
    func flag(_ key: String) -> Bool { object(forKey: key) as? Bool ?? false }
    func number(_ key: String) -> Int { object(forKey: key) as? Int ?? 0 }
    func texts(_ key: String) -> [String]? { object(forKey: key) as? [String] }
}

/// The preferences in one sealed file. Each change writes the file again.
final class SealedSettings: SettingsStore {
    private var values: [String: Any]
    private let file: SealedFile
    var onError: ((any Error) -> Void)?

    /// Throws when the app is locked or the file was changed.
    init(file: SealedFile) throws {
        self.file = file
        guard let data = try file.read() else {
            values = [:]
            return
        }
        guard let saved = try? PropertyListSerialization.propertyList(from: data, format: nil) as? [String: Any] else {
            throw VaultError.damaged
        }
        values = saved
    }

    func object(forKey key: String) -> Any? { values[key] }

    func set(_ value: Any?, forKey key: String) {
        guard let value else { return removeObject(forKey: key) }
        // A load reads each value and sets it again: only a real change writes the file.
        if let old = values[key] as? NSObject, old.isEqual(value) { return }
        values[key] = value
        save()
    }

    func removeObject(forKey key: String) {
        guard values.removeValue(forKey: key) != nil else { return }
        save()
    }

    /// Takes clear values that an interrupted change of the app lock left in another store: a
    /// key that the sealed file does not have yet is added. Throws when the file cannot be written.
    func adopt(from store: any SettingsStore, keys: [String]) throws {
        var merged = values
        for key in keys where merged[key] == nil {
            if let value = store.object(forKey: key) { merged[key] = value }
        }
        guard merged.count != values.count else { return }
        try replaceAll(merged)
    }

    /// Replaces all the values in one write. Throws when the file cannot be written.
    func replaceAll(_ values: [String: Any]) throws {
        try file.write(try PropertyListSerialization.data(fromPropertyList: values, format: .binary, options: 0))
        self.values = values
    }

    private func save() {
        do {
            try file.write(try PropertyListSerialization.data(fromPropertyList: values, format: .binary, options: 0))
        } catch {
            onError?(error)
        }
    }
}

/// The preferences with the app lock on. The keys that the app needs before you unlock it
/// stay in UserDefaults; they tell nothing about you. All other keys are in the sealed file.
/// While the app is locked, they read as not set, and a change of them is not kept.
final class LockedSettings: SettingsStore {
    private let start: any SettingsStore
    private let startKeys: Set<String>
    var sealed: SealedSettings?

    init(start: any SettingsStore, startKeys: Set<String>, sealed: SealedSettings? = nil) {
        self.start = start
        self.startKeys = startKeys
        self.sealed = sealed
    }

    func object(forKey key: String) -> Any? {
        startKeys.contains(key) ? start.object(forKey: key) : sealed?.object(forKey: key)
    }

    func set(_ value: Any?, forKey key: String) {
        if startKeys.contains(key) { start.set(value, forKey: key) } else { sealed?.set(value, forKey: key) }
    }

    func removeObject(forKey key: String) {
        if startKeys.contains(key) { start.removeObject(forKey: key) } else { sealed?.removeObject(forKey: key) }
    }
}
