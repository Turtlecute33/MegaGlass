import Foundation
import Observation
@preconcurrency import MEGASdk

/// The groups of file types that Clean Up filters by.
nonisolated enum CleanupKind: String, CaseIterable, Sendable {
    case images, videos, audio, documents, archives, other

    init(_ kind: FileKind) {
        switch kind {
        case .image: self = .images
        case .video: self = .videos
        case .audio: self = .audio
        case .pdf, .document, .spreadsheet, .presentation, .text: self = .documents
        case .archive: self = .archives
        case .code, .other, .folder: self = .other
        }
    }

    var title: String {
        switch self {
        case .images: "Images"
        case .videos: "Videos"
        case .audio: "Audio"
        case .documents: "Documents"
        case .archives: "Archives"
        case .other: "Other"
        }
    }

    var symbol: String {
        switch self {
        case .images: "photo"
        case .videos: "film"
        case .audio: "music.note"
        case .documents: "doc.text"
        case .archives: "archivebox"
        case .other: "doc"
        }
    }
}

/// One optional limit. The value stays when the rule is off, so that it comes back when
/// the user turns the rule on again.
nonisolated struct CleanupRule: Equatable, Sendable {
    var isOn = false
    var value: Double

    static func on(_ value: Double) -> CleanupRule { CleanupRule(isOn: true, value: value) }
}

nonisolated struct CleanupFilter: Equatable, Sendable {
    /// Empty: all types.
    var kinds: Set<CleanupKind> = []
    var includeSubfolders = true
    /// Megabytes, with the decimal unit of `Format.bytes`.
    var largerThan = CleanupRule(value: 100)
    var smallerThan = CleanupRule(value: 1)
    /// Seconds.
    var shorterThan = CleanupRule(value: 30)
    var longerThan = CleanupRule(value: 600)
    /// Days.
    var unchangedFor = CleanupRule(value: 365)
    var nameContains = ""

    static let megabyte = 1_000_000.0

    private var nameTerm: String { nameContains.trimmingCharacters(in: .whitespacesAndNewlines) }

    /// A filter with no rule matches no file: one click must not select the whole folder.
    var hasRule: Bool {
        !kinds.isEmpty || largerThan.isOn || smallerThan.isOn || shorterThan.isOn || longerThan.isOn
            || unchangedFor.isOn || !nameTerm.isEmpty
    }

    func matches(_ file: CleanupFile, now: Date) -> Bool {
        guard hasRule else { return false }
        let item = file.item
        if !includeSubfolders, file.depth > 0 { return false }
        if !kinds.isEmpty, !kinds.contains(CleanupKind(item.kind)) { return false }
        let size = Double(item.size)
        if largerThan.isOn, !(size > max(0, largerThan.value) * Self.megabyte) { return false }
        if smallerThan.isOn, !(size < max(0, smallerThan.value) * Self.megabyte) { return false }
        if shorterThan.isOn || longerThan.isOn {
            // An unknown length is not "short": the file stays.
            guard item.kind.isStreamable, item.duration > 0 else { return false }
            let length = Double(item.duration)
            if shorterThan.isOn, !(length < shorterThan.value) { return false }
            if longerThan.isOn, !(length > longerThan.value) { return false }
        }
        if unchangedFor.isOn {
            guard item.modified != .distantPast, item.modified.timeIntervalSince1970 > 0 else { return false }
            let limit = now.addingTimeInterval(-max(0, unchangedFor.value) * 86_400)
            if !(item.modified < limit) { return false }
        }
        let term = nameTerm
        if !term.isEmpty, item.name.range(of: term, options: [.caseInsensitive, .diacriticInsensitive]) == nil {
            return false
        }
        return true
    }

    /// The files in `files` that match, in the order of `files`.
    func apply(to files: [CleanupFile], now: Date) -> [CleanupFile] {
        guard hasRule else { return [] }
        return files.filter { matches($0, now: now) }
    }
}

nonisolated enum CleanupPreset: CaseIterable, Sendable {
    case images, shortVideos, largeFiles, oldFiles

    var title: String {
        switch self {
        case .images: "Images"
        case .shortVideos: "Short Videos"
        case .largeFiles: "Large Files"
        case .oldFiles: "Old Files"
        }
    }

    var symbol: String {
        switch self {
        case .images: "photo"
        case .shortVideos: "film"
        case .largeFiles: "externaldrive"
        case .oldFiles: "clock"
        }
    }

    var help: String {
        switch self {
        case .images: "All images"
        case .shortVideos: "Videos shorter than 30 seconds"
        case .largeFiles: "Files larger than 100 MB"
        case .oldFiles: "Files not changed in one year"
        }
    }

    var filter: CleanupFilter {
        var filter = CleanupFilter()
        switch self {
        case .images: filter.kinds = [.images]
        case .shortVideos:
            filter.kinds = [.videos]
            filter.shorterThan = .on(30)
        case .largeFiles: filter.largerThan = .on(100)
        case .oldFiles: filter.unchangedFor = .on(365)
        }
        return filter
    }
}

/// A file below the folder to clean up.
nonisolated struct CleanupFile: Identifiable, Hashable, Sendable {
    let item: NodeItem
    /// The folders between the cleaned folder and the file, as "Photos/2023". Empty for a
    /// file directly in the folder.
    let path: String
    /// 0 for a file directly in the folder.
    let depth: Int

    var id: UInt64 { item.id }

    /// Largest first: these free the most space.
    static func largestFirst(_ a: CleanupFile, _ b: CleanupFile) -> Bool {
        if a.item.size != b.item.size { return a.item.size > b.item.size }
        let names = a.item.name.localizedStandardCompare(b.item.name)
        if names != .orderedSame { return names == .orderedAscending }
        return a.id < b.id
    }

    /// All files below `root`, largest first. Folders are never in the result. Nil when
    /// `isCancelled` becomes true.
    static func walk(from root: UInt64, children: (UInt64) -> [NodeItem], isCancelled: () -> Bool,
                     progress: (Int) -> Void) -> [CleanupFile]? {
        var files: [CleanupFile] = []
        var pending: [(handle: UInt64, path: String, depth: Int)] = [(root, "", 0)]
        var visited: Set<UInt64> = [root]
        while let folder = pending.popLast() {
            if isCancelled() { return nil }
            for item in children(folder.handle) {
                if item.isFolder {
                    guard visited.insert(item.id).inserted else { continue }
                    let path = folder.path.isEmpty ? item.name : folder.path + "/" + item.name
                    pending.append((item.id, path, folder.depth + 1))
                } else {
                    files.append(CleanupFile(item: item, path: folder.path, depth: folder.depth))
                }
            }
            progress(files.count)
        }
        return files.sorted(by: largestFirst)
    }
}

/// The state of one Clean Up sheet: it reads the folder one time, then filters in memory.
@Observable
final class CleanupModel {
    enum Phase: Equatable {
        case reading(Int)
        case ready
        case failed(String)
        case moving(done: Int, total: Int)
    }

    let folder: UInt64
    let title: String
    private(set) var phase: Phase = .reading(0)
    private(set) var files: [CleanupFile] = []
    private(set) var matches: [CleanupFile] = []
    var checked: Set<UInt64> = []
    var filter = CleanupFilter() {
        didSet { if filter != oldValue { refresh() } }
    }

    let engine: MegaEngine
    @ObservationIgnored private var scanToken: MEGACancelToken?
    @ObservationIgnored private var scanTask: Task<Void, Never>?
    @ObservationIgnored private var filterTask: Task<Void, Never>?
    @ObservationIgnored private var moveTask: Task<Void, Never>?

    init(engine: MegaEngine, folder: UInt64, title: String) {
        self.engine = engine
        self.folder = folder
        self.title = title
    }

    var checkedFiles: [CleanupFile] { matches.filter { checked.contains($0.id) } }
    var checkedSize: Int64 { checkedFiles.reduce(0) { $0 + $1.item.size } }
    var isMoving: Bool { if case .moving = phase { true } else { false } }

    func read() {
        stop()
        phase = .reading(0)
        files = []
        matches = []
        checked = []
        let token = MEGACancelToken()
        scanToken = token
        let sdk = engine.sdk
        let root = folder
        let report: @Sendable (Int) -> Void = { [weak self] count in
            Task { @MainActor in
                guard let self, !token.isCancelled, case .reading = self.phase else { return }
                self.phase = .reading(count)
            }
        }
        scanTask = Task { [weak self] in
            let found = await EngineQueue.run { () -> [CleanupFile]? in
                guard sdk.node(forHandle: root) != nil else { return nil }
                var reported = 0
                return CleanupFile.walk(from: root, children: { handle in
                    guard let node = sdk.node(forHandle: handle) else { return [] }
                    return sdk.nodes(sdk.children(forParent: node, order: 0)).map { NodeItem($0) }
                }, isCancelled: { token.isCancelled }, progress: { count in
                    // Not one update for each folder: a large tree has thousands.
                    guard count - reported >= 500 else { return }
                    reported = count
                    report(count)
                })
            }
            guard let self, !Task.isCancelled, !token.isCancelled else { return }
            guard let found else {
                phase = .failed("The folder is no longer available. Close this window and try again.")
                return
            }
            files = found
            phase = .ready
            refresh()
        }
    }

    func stop() {
        scanToken?.cancel()
        scanTask?.cancel()
        filterTask?.cancel()
    }

    func apply(_ preset: CleanupPreset) {
        filter = preset.filter
    }

    func checkAll() { checked = Set(matches.map(\.id)) }
    func checkNone() { checked = [] }

    func toggle(_ ids: Set<UInt64>) {
        if ids.isSubset(of: checked) { checked.subtract(ids) } else { checked.formUnion(ids) }
    }

    /// Filters off the main thread. A new match list checks all its files again.
    private func refresh() {
        filterTask?.cancel()
        let files = files
        let filter = filter
        filterTask = Task { [weak self] in
            let found = await Self.match(files, filter: filter, now: Date())
            guard let self, !Task.isCancelled else { return }
            matches = found
            checked = Set(found.map(\.id))
        }
    }

    @concurrent private nonisolated static func match(_ files: [CleanupFile], filter: CleanupFilter, now: Date) async -> [CleanupFile] {
        filter.apply(to: files, now: now)
    }

    /// Moves the checked files to the Rubbish Bin. `done` gets the number of files moved
    /// and an error message, or nil when all went well or the user stopped.
    func moveToRubbish(app: AppModel, done: @escaping (Int, String?) -> Void) {
        let handles = checkedFiles.map(\.id)
        guard !handles.isEmpty, !isMoving else { return }
        phase = .moving(done: 0, total: handles.count)
        moveTask = Task { [weak self] in
            let result = await app.moveFilesToRubbish(handles) { moved, total in
                self?.phase = .moving(done: moved, total: total)
            }
            guard let self else { return }
            if result.failure != nil {
                // Show the files that are left: the moved ones are no longer in the folder.
                read()
            }
            done(result.moved, result.failure)
        }
    }

    func stopMoving() {
        moveTask?.cancel()
    }
}
