import AppKit
import Observation

/// The app lock for the views: its state, the password check, and the automatic lock.
@Observable
final class AppLock {
    enum Phase: Equatable { case off, locked, unlocked }

    private(set) var phase: Phase
    /// A password check or a change of the app lock runs.
    var isBusy = false

    @ObservationIgnored let vault: Vault
    /// Keeps the count of wrong passwords.
    @ObservationIgnored private let defaults: any SettingsStore
    /// The app locks itself (`activate` false: with no user action, so it stays in the background).
    @ObservationIgnored var onLockRequested: ((_ activate: Bool) -> Void)?
    @ObservationIgnored private var observers: [(NotificationCenter, any NSObjectProtocol)] = []
    @ObservationIgnored private var idleTimer: Timer?

    static let failuresKey = "unlockFailures"

    init(vault: Vault = .shared, defaults: any SettingsStore = UserDefaults.standard) {
        self.vault = vault
        self.defaults = defaults
        phase = Self.phase(of: vault)
    }

    private static func phase(of vault: Vault) -> Phase {
        switch vault.state {
        case .off: .off
        case .locked: .locked
        case .unlocked: .unlocked
        }
    }

    /// After a change of the vault that did not go through `unlock`.
    func refresh() { phase = Self.phase(of: vault) }

    /// The password check is slow by design: it runs off the main thread.
    nonisolated static func offMain<T: Sendable>(_ work: @escaping @Sendable () throws -> T) async throws -> T {
        try await Task.detached(priority: .userInitiated) { try work() }.value
    }

    /// The time to wait before the next password check, from the wrong passwords so far.
    /// The count stays across launches. It slows a person at the keyboard; an attacker with
    /// a copy of the disk is slowed only by the cost of the password check itself.
    var retryDelay: Duration {
        let failures = defaults.number(Self.failuresKey)
        return failures < 5 ? .zero : .seconds(min(60, 1 << min(6, failures - 5)))
    }

    func unlock(password: String) async throws {
        guard phase == .locked, !isBusy else { return }
        isBusy = true
        defer { isBusy = false }
        let delay = retryDelay
        if delay > .zero { try await Task.sleep(for: delay) }
        let vault = vault
        do {
            try await Self.offMain { try vault.unlock(password: password) }
        } catch VaultError.wrongPassword {
            defaults.set(defaults.number(Self.failuresKey) + 1, forKey: Self.failuresKey)
            throw VaultError.wrongPassword
        }
        defaults.removeObject(forKey: Self.failuresKey)
        phase = .unlocked
    }

    // MARK: Automatic lock

    /// Locks when the Mac sleeps, the screen locks or another user takes the screen, and
    /// after a time with no use of the Mac. Both follow the settings.
    func startAutoLock(settings: AppSettings) {
        guard phase == .unlocked, observers.isEmpty else { return }
        let lockOnSleep: @Sendable (Notification) -> Void = { [weak self] _ in
            Task { @MainActor in
                guard let self, self.phase == .unlocked, settings.lockOnSleep else { return }
                self.onLockRequested?(false)
            }
        }
        let workspace = NSWorkspace.shared.notificationCenter
        for name in [NSWorkspace.willSleepNotification, NSWorkspace.sessionDidResignActiveNotification] {
            observers.append((workspace, workspace.addObserver(forName: name, object: nil, queue: .main, using: lockOnSleep)))
        }
        let distributed = DistributedNotificationCenter.default()
        observers.append((distributed, distributed.addObserver(forName: Notification.Name("com.apple.screenIsLocked"),
                                                                object: nil, queue: .main, using: lockOnSleep)))
        let timer = Timer(timeInterval: 30, repeats: true) { [weak self] _ in
            Task { @MainActor in
                guard let self, self.phase == .unlocked, settings.autoLockMinutes > 0 else { return }
                // All input events of this login session, not only those of this app.
                let idle = CGEventSource.secondsSinceLastEventType(.combinedSessionState, eventType: CGEventType(rawValue: ~0)!)
                if idle >= Double(settings.autoLockMinutes) * 60 { self.onLockRequested?(false) }
            }
        }
        timer.tolerance = 10
        RunLoop.main.add(timer, forMode: .common)
        idleTimer = timer
    }
}

/// Starts the app again and ends this process. This is how the app locks: when the process
/// ends, the keys, the file names and the images leave the memory, also those inside the engine.
enum Relaunch {
    static let argument = "--relaunch"
    /// True from the request until the process ends: the app quits with no question.
    private(set) static var isRunning = false
    /// Runs before a forced end of the process (the engines stop, the clear files go).
    static var beforeExit: (() -> Void)?

    static func run(activate: Bool) {
        guard !isRunning else { return }
        isRunning = true
        // A file dialog or an alert that is open must not keep the app unlocked: the quit
        // does not wait for it, and if AppKit still refuses the quit, the process ends itself.
        DispatchQueue.main.asyncAfter(deadline: .now() + 6) {
            beforeExit?()
            exit(0)
        }
        let bundle = Bundle.main.bundleURL
        if bundle.pathExtension == "app" {
            let configuration = NSWorkspace.OpenConfiguration()
            configuration.createsNewApplicationInstance = true
            configuration.arguments = [argument]
            configuration.activates = activate
            #if MEGAGLASS_TESTS
            // The new copy must use the test data folder, not the data of the real app.
            configuration.environment = ProcessInfo.processInfo.environment
            #endif
            // If the new copy does not start, the app still quits: it is locked then, too.
            NSWorkspace.shared.openApplication(at: bundle, configuration: configuration) { _, _ in
                Task { @MainActor in quit() }
            }
        } else {
            // A build that runs from the terminal has no bundle.
            if let executable = Bundle.main.executableURL {
                let process = Process()
                process.executableURL = executable
                process.arguments = [argument]
                try? process.run()
            }
            quit()
        }
    }

    private static func quit() {
        if NSApp.modalWindow != nil { NSApp.abortModal() }
        NSApp.terminate(nil)
    }
}
