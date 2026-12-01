import Foundation
import Observation

enum BrowserViewMode: String, CaseIterable {
    case list, grid
}

/// The view and sort that the user chose for one place.
struct FolderView: Equatable {
    /// Nil shows the default view.
    var mode: BrowserViewMode?
    var sortKey: SortKey
    var ascending: Bool

    init(mode: BrowserViewMode?, sortKey: SortKey, ascending: Bool) {
        self.mode = mode
        self.sortKey = sortKey
        self.ascending = ascending
    }

    /// From the saved form, "grid size desc" ("default" for no view).
    init?(saved: String) {
        let parts = saved.split(separator: " ").map(String.init)
        guard parts.count == 3, let key = SortKey(rawValue: parts[1]), ["asc", "desc"].contains(parts[2]) else { return nil }
        mode = BrowserViewMode(rawValue: parts[0])
        sortKey = key
        ascending = parts[2] == "asc"
    }

    var saved: String { "\(mode?.rawValue ?? "default") \(sortKey.rawValue) \(ascending ? "asc" : "desc")" }
}

/// User preferences, saved in UserDefaults, or in a sealed file with the app lock on.
@Observable
final class AppSettings {
    private enum Key {
        static let downloadFolder = "downloadFolder"
        static let askWhereToDownload = "askWhereToDownload"
        static let downloadConnections = "downloadConnections"
        static let uploadConnections = "uploadConnections"
        static let downloadLimit = "downloadLimitKB"
        static let uploadLimit = "uploadLimitKB"
        static let workerThreads = "workerThreads"
        static let showMenuBarExtra = "showMenuBarExtra"
        static let viewMode = "viewMode"
        static let showInspector = "showInspector"
        static let gridSize = "gridSize"
        static let clipboardWatch = "clipboardWatch"
        static let forwardBrowser = "forwardBrowser"
        static let previousBrowser = "previousBrowser"
        static let bypassAutoOpen = "bypassAutoOpen"
        static let bypassOrder = "bypassOrder"
        static let bypassDisabled = "bypassDisabled"
        static let bypassBlockAds = "bypassBlockAds"
        static let bypassKeepLargest = "bypassKeepLargest"
        static let protectorHosts = "protectorHosts"
        static let folderViews = "folderViews"
        static let protectorHostsVersion = "protectorHostsVersion"
        static let lockOnSleep = "lockOnSleep"
        static let autoLockMinutes = "autoLockMinutes"
    }

    /// The keys that the app reads before you unlock it. With the app lock on, only these
    /// stay in UserDefaults.
    /// The browser paths are here so that web links go on to your browser while the app is locked.
    static let startKeys: Set<String> = [Key.showMenuBarExtra, Key.workerThreads, Key.forwardBrowser, Key.previousBrowser]
    /// The keys that go to the sealed file with the app lock on.
    static let sealedKeys: [String] = [
        Key.downloadFolder, Key.askWhereToDownload, Key.downloadConnections, Key.uploadConnections,
        Key.downloadLimit, Key.uploadLimit, Key.viewMode, Key.showInspector, Key.gridSize,
        Key.clipboardWatch, Key.bypassAutoOpen, Key.bypassOrder,
        Key.bypassDisabled, Key.bypassBlockAds, Key.bypassKeepLargest, Key.protectorHosts, Key.folderViews,
        Key.protectorHostsVersion, Key.lockOnSleep, Key.autoLockMinutes,
    ]

    static let sealedFile = SealedFile(plain: AppPaths.support.appending(path: "settings"), name: "settings")
    #if MEGAGLASS_TESTS
    static let standardDefaults = UserDefaults(suiteName: "app.megaglass.tests")!
    #else
    static let standardDefaults = UserDefaults.standard
    #endif

    @ObservationIgnored private var store: any SettingsStore
    /// True while `load` sets the properties: they must not be written back.
    @ObservationIgnored private var loading = false
    /// The saved view of each place of the account, by place key (Location.viewKey). On this
    /// Mac only, and removed at logout.
    @ObservationIgnored private var folderViews: [String: String]

    var downloadFolder: URL {
        didSet { save(downloadFolder.path, Key.downloadFolder) }
    }
    var askWhereToDownload: Bool {
        didSet { save(askWhereToDownload, Key.askWhereToDownload) }
    }
    /// Parallel connections per transfer. The engine's desktop default is 8.
    var downloadConnections: Int {
        didSet { save(downloadConnections, Key.downloadConnections) }
    }
    var uploadConnections: Int {
        didSet { save(uploadConnections, Key.uploadConnections) }
    }
    /// KB/s, 0 means no limit.
    var downloadLimitKB: Int {
        didSet { save(downloadLimitKB, Key.downloadLimit) }
    }
    var uploadLimitKB: Int {
        didSet { save(uploadLimitKB, Key.uploadLimit) }
    }
    /// Threads for chunk encryption and MAC. Applies at next launch.
    var workerThreads: Int {
        didSet { save(workerThreads, Key.workerThreads) }
    }
    var showMenuBarExtra: Bool {
        didSet { save(showMenuBarExtra, Key.showMenuBarExtra) }
    }
    var viewMode: BrowserViewMode {
        didSet { save(viewMode.rawValue, Key.viewMode) }
    }
    var showInspector: Bool {
        didSet { save(showInspector, Key.showInspector) }
    }
    var gridSize: Double {
        didSet { save(gridSize, Key.gridSize) }
    }
    /// Opt-in: copied MEGA and protector links open in the app.
    var clipboardWatch: Bool {
        didSet { save(clipboardWatch, Key.clipboardWatch) }
    }
    /// Browser for non-MEGA links when MegaGlass is the default browser (app path).
    var forwardBrowser: String {
        didSet { save(forwardBrowser, Key.forwardBrowser) }
    }
    /// The default browser before MegaGlass took its place (app path).
    var previousBrowser: String {
        didSet { save(previousBrowser, Key.previousBrowser) }
    }
    var bypassAutoOpen: Bool {
        didSet { save(bypassAutoOpen, Key.bypassAutoOpen) }
    }
    var bypassOrder: [String] {
        didSet { save(bypassOrder, Key.bypassOrder) }
    }
    var bypassDisabled: [String] {
        didSet { save(bypassDisabled, Key.bypassDisabled) }
    }
    /// Blocks ad and pop-up networks in the Bypass web views.
    var bypassBlockAds: Bool {
        didSet { save(bypassBlockAds, Key.bypassBlockAds) }
    }
    /// A Bypass result with more MEGA links opens only this number of the largest; 0 opens all.
    var bypassKeepLargest: Int {
        didSet { save(bypassKeepLargest, Key.bypassKeepLargest) }
    }
    var protectorHosts: [String] {
        didSet { save(protectorHosts, Key.protectorHosts) }
    }
    /// App lock: lock when the Mac sleeps, the screen locks, or another user takes the screen.
    var lockOnSleep: Bool {
        didSet { save(lockOnSleep, Key.lockOnSleep) }
    }
    /// App lock: lock after this time with no use of the Mac; 0 means never.
    var autoLockMinutes: Int {
        didSet { save(autoLockMinutes, Key.autoLockMinutes) }
    }

    /// `store`: where the preferences are; nil uses `defaults`, or the standard UserDefaults.
    init(defaults: UserDefaults? = nil, store: (any SettingsStore)? = nil) {
        self.store = store ?? defaults ?? Self.standardDefaults
        let values = Values(self.store)
        downloadFolder = values.downloadFolder
        askWhereToDownload = values.askWhereToDownload
        downloadConnections = values.downloadConnections
        uploadConnections = values.uploadConnections
        downloadLimitKB = values.downloadLimitKB
        uploadLimitKB = values.uploadLimitKB
        workerThreads = values.workerThreads
        showMenuBarExtra = values.showMenuBarExtra
        viewMode = values.viewMode
        showInspector = values.showInspector
        gridSize = values.gridSize
        clipboardWatch = values.clipboardWatch
        forwardBrowser = values.forwardBrowser
        previousBrowser = values.previousBrowser
        bypassAutoOpen = values.bypassAutoOpen
        bypassOrder = values.bypassOrder
        bypassDisabled = values.bypassDisabled
        bypassBlockAds = values.bypassBlockAds
        bypassKeepLargest = values.bypassKeepLargest
        protectorHosts = values.protectorHosts
        lockOnSleep = values.lockOnSleep
        autoLockMinutes = values.autoLockMinutes
        folderViews = values.folderViews
    }

    /// Uses another store from now on, and shows its values (the app lock, after you unlock).
    func attach(_ store: any SettingsStore) {
        self.store = store
        let values = Values(store)
        loading = true
        defer { loading = false }
        downloadFolder = values.downloadFolder
        askWhereToDownload = values.askWhereToDownload
        downloadConnections = values.downloadConnections
        uploadConnections = values.uploadConnections
        downloadLimitKB = values.downloadLimitKB
        uploadLimitKB = values.uploadLimitKB
        workerThreads = values.workerThreads
        showMenuBarExtra = values.showMenuBarExtra
        viewMode = values.viewMode
        showInspector = values.showInspector
        gridSize = values.gridSize
        clipboardWatch = values.clipboardWatch
        forwardBrowser = values.forwardBrowser
        previousBrowser = values.previousBrowser
        bypassAutoOpen = values.bypassAutoOpen
        bypassOrder = values.bypassOrder
        bypassDisabled = values.bypassDisabled
        bypassBlockAds = values.bypassBlockAds
        bypassKeepLargest = values.bypassKeepLargest
        protectorHosts = values.protectorHosts
        lockOnSleep = values.lockOnSleep
        autoLockMinutes = values.autoLockMinutes
        folderViews = values.folderViews
    }

    private func save(_ value: Any?, _ key: String) {
        guard !loading else { return }
        store.set(value, forKey: key)
    }

    /// The saved preferences, with the default for each one that is not set or not valid.
    private struct Values {
        let downloadFolder: URL
        let askWhereToDownload: Bool
        let downloadConnections: Int
        let uploadConnections: Int
        let downloadLimitKB: Int
        let uploadLimitKB: Int
        let workerThreads: Int
        let showMenuBarExtra: Bool
        let viewMode: BrowserViewMode
        let showInspector: Bool
        let gridSize: Double
        let clipboardWatch: Bool
        let forwardBrowser: String
        let previousBrowser: String
        let bypassAutoOpen: Bool
        let bypassOrder: [String]
        let bypassDisabled: [String]
        let bypassBlockAds: Bool
        let bypassKeepLargest: Int
        let protectorHosts: [String]
        let lockOnSleep: Bool
        let autoLockMinutes: Int
        let folderViews: [String: String]

        init(_ store: any SettingsStore) {
            let downloads = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask)[0]
            downloadFolder = store.text(Key.downloadFolder).map { URL(filePath: $0) } ?? downloads
            askWhereToDownload = store.flag(Key.askWhereToDownload)
            downloadConnections = min(32, max(1, store.object(forKey: Key.downloadConnections) as? Int ?? 8))
            uploadConnections = min(32, max(1, store.object(forKey: Key.uploadConnections) as? Int ?? 8))
            downloadLimitKB = max(0, store.number(Key.downloadLimit))
            uploadLimitKB = max(0, store.number(Key.uploadLimit))
            let cores = ProcessInfo.processInfo.activeProcessorCount
            workerThreads = min(8, max(1, store.object(forKey: Key.workerThreads) as? Int ?? min(4, max(2, cores / 2))))
            showMenuBarExtra = store.object(forKey: Key.showMenuBarExtra) as? Bool ?? true
            viewMode = BrowserViewMode(rawValue: store.text(Key.viewMode) ?? "") ?? .list
            showInspector = store.flag(Key.showInspector)
            let savedGridSize = store.object(forKey: Key.gridSize) as? Double ?? 132
            gridSize = savedGridSize.isFinite ? min(220, max(96, savedGridSize)) : 132
            clipboardWatch = store.flag(Key.clipboardWatch)
            forwardBrowser = store.text(Key.forwardBrowser) ?? ""
            previousBrowser = store.text(Key.previousBrowser) ?? ""
            bypassAutoOpen = store.object(forKey: Key.bypassAutoOpen) as? Bool ?? true
            bypassDisabled = store.texts(Key.bypassDisabled) ?? []
            bypassBlockAds = store.object(forKey: Key.bypassBlockAds) as? Bool ?? true
            bypassKeepLargest = min(5, max(0, store.object(forKey: Key.bypassKeepLargest) as? Int ?? 2))
            var hosts = store.texts(Key.protectorHosts) ?? LinkSorter.defaultProtectorHosts
            // Version 2 added the Admaven domains, version 3 more mirror domains; add them once
            // to an older saved list.
            if store.number(Key.protectorHostsVersion) < 3 {
                hosts += LinkSorter.defaultProtectorHosts.filter { !hosts.contains($0) }
                store.set(3, forKey: Key.protectorHostsVersion)
                store.set(hosts, forKey: Key.protectorHosts)
            }
            protectorHosts = hosts
            // New services go to their place in the default order.
            let order = store.texts(Key.bypassOrder) ?? []
            bypassOrder = order + BypassProvider.all.map(\.id).filter { !order.contains($0) }
            lockOnSleep = store.object(forKey: Key.lockOnSleep) as? Bool ?? true
            autoLockMinutes = [0, 5, 15, 60].contains(store.number(Key.autoLockMinutes)) ? store.number(Key.autoLockMinutes) : 0
            folderViews = store.object(forKey: Key.folderViews) as? [String: String] ?? [:]
        }
    }

    func folderView(for place: Location) -> FolderView? {
        folderViews[place.viewKey].flatMap(FolderView.init(saved:))
    }

    func setFolderView(_ view: FolderView, for place: Location) {
        folderViews[place.viewKey] = view.saved
        store.set(folderViews, forKey: Key.folderViews)
    }

    func clearFolderViews() {
        folderViews = [:]
        store.removeObject(forKey: Key.folderViews)
    }

    /// The view of [browser]: the view saved for its place, or the default view.
    func viewMode(of browser: BrowserModel?) -> BrowserViewMode {
        browser?.viewMode ?? viewMode
    }

    /// Keeps [mode] for the place that [browser] shows. A browser that keeps no views (a
    /// folder link) changes the default view.
    func setViewMode(_ mode: BrowserViewMode, of browser: BrowserModel?) {
        if let browser, browser.remembersViews { browser.setViewMode(mode) } else { viewMode = mode }
    }
}
