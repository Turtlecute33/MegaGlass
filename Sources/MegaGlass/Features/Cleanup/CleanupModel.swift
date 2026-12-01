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
    /// Only the extra copies of files that are in the folder more than one time.
    var duplicatesOnly = false

    static let megabyte = 1_000_000.0

    private var nameTerm: String { nameContains.trimmingCharacters(in: .whitespacesAndNewlines) }

    /// A filter with no rule matches no file: one click must not select the whole folder.
    var hasRule: Bool {
        !kinds.isEmpty || largerThan.isOn || smallerThan.isOn || shorterThan.isOn || longerThan.isOn
            || unchangedFor.isOn || !nameTerm.isEmpty || duplicatesOnly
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
            guard let seconds = file.length else { return false }
            let length = Double(seconds)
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
        result(for: files, now: now).matches
    }

    /// The matches, and for each duplicate the copy that stays. `matches(_:now:)` checks the rules
    /// of one file; the duplicate rule needs all files, so it is applied here.
    func result(for files: [CleanupFile], now: Date) -> CleanupResult {
        guard hasRule else { return CleanupResult() }
        guard duplicatesOnly else { return CleanupResult(matches: files.filter { matches($0, now: now) }) }
        let originals = Self.originals(of: files.filter { includeSubfolders || $0.depth == 0 })
        return CleanupResult(matches: files.filter { originals[$0.id] != nil && matches($0, now: now) },
                             originals: originals)
    }

    /// Files with the same MEGA fingerprint are the same file: the engine also uses it to copy a
    /// file instead of a new upload. In each group the oldest copy in MEGA stays. The result maps
    /// each other copy to the one that stays.
    static func originals(of files: [CleanupFile]) -> [UInt64: CleanupFile] {
        var groups: [String: [CleanupFile]] = [:]
        for file in files {
            guard let fingerprint = file.item.fingerprint else { continue }
            groups[fingerprint, default: []].append(file)
        }
        var originals: [UInt64: CleanupFile] = [:]
        for group in groups.values where group.count > 1 {
            guard let kept = group.min(by: CleanupFile.keptFirst) else { continue }
            for file in group where file.id != kept.id { originals[file.id] = kept }
        }
        return originals
    }
}

nonisolated struct CleanupResult: Sendable {
    var matches: [CleanupFile] = []
    /// For each match that is a duplicate: the copy that stays.
    var originals: [UInt64: CleanupFile] = [:]
}

nonisolated enum CleanupPreset: CaseIterable, Sendable {
    case images, shortVideos, largeFiles, oldFiles, duplicates

    var title: String {
        switch self {
        case .images: "Images"
        case .shortVideos: "Short Videos"
        case .largeFiles: "Large Files"
        case .oldFiles: "Old Files"
        case .duplicates: "Duplicates"
        }
    }

    var symbol: String {
        switch self {
        case .images: "photo"
        case .shortVideos: "film"
        case .largeFiles: "externaldrive"
        case .oldFiles: "clock"
        case .duplicates: "doc.on.doc"
        }
    }

    var help: String {
        switch self {
        case .images: "All images"
        case .shortVideos: "Videos shorter than 30 seconds"
        case .largeFiles: "Files larger than 100 MB"
        case .oldFiles: "Files not changed in one year"
        case .duplicates: "Extra copies of the same file. The oldest copy stays."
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
        case .duplicates: filter.duplicatesOnly = true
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

    /// "Photos/2023/IMG_1.jpg": the place of the file in the cleaned folder.
    var relativePath: String { path.isEmpty ? item.name : path + "/" + item.name }

    /// The copy of a duplicate that stays: the oldest in MEGA (an unknown date last), then the
    /// one nearest to the top of the folder, then by path.
    static func keptFirst(_ a: CleanupFile, _ b: CleanupFile) -> Bool {
        let aKnown = a.item.created != .distantPast, bKnown = b.item.created != .distantPast
        if aKnown != bKnown { return aKnown }
        if a.item.created != b.item.created { return a.item.created < b.item.created }
        if a.depth != b.depth { return a.depth < b.depth }
        let paths = a.relativePath.localizedStandardCompare(b.relativePath)
        if paths != .orderedSame { return paths == .orderedAscending }
        return a.id < b.id
    }

    /// The length of a video or audio file in seconds, when it can be correct; nil when not known.
    var length: Int? { Self.plausibleLength(of: item) }

    /// The app that uploads a file stores its length. Some uploaders read only the start of a large
    /// video (MEGA reads 10 MB at most), so for some formats the stored length is the length of that
    /// start: a 10-minute video can show 12 seconds. Such a length gives a bitrate that no real file
    /// has. Then the length is not known: no length rule can select the file.
    static func plausibleLength(of item: NodeItem) -> Int? {
        guard item.kind.isStreamable, item.duration > 0 else { return nil }
        let bitrate = Double(item.size) * 8 / Double(item.duration)
        return bitrate <= maxBitrate(of: item) ? item.duration : nil
    }

    /// Bits per second. Video: 60 bits for each pixel of a frame, each second (2 bits a pixel at
    /// 30 frames a second), more than the H.264, HEVC, VP9 and AV1 video of cameras and phones.
    static func maxBitrate(of item: NodeItem) -> Double {
        if item.kind == .audio { return 20_000_000 }
        let pixels = item.width > 0 && item.height > 0 ? item.width * item.height : 3840 * 2160
        return max(4_000_000, Double(pixels) * 60)
    }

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
    /// For each duplicate in `matches`: the copy that stays.
    private(set) var originals: [UInt64: CleanupFile] = [:]
    var checked: Set<UInt64> = []
    /// A new match list is on its way: the list on screen is for the previous filter.
    private(set) var isFiltering = false
    /// Stop was pressed: the move ends after the requests already sent, so the count is exact.
    private(set) var isStopping = false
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

    /// - Parameter unchecked: files that stay unchecked in the new list (after a stopped or failed move).
    func read(keepingUnchecked unchecked: Set<UInt64> = []) {
        stop()
        phase = .reading(0)
        files = []
        matches = []
        originals = [:]
        checked = []
        isFiltering = false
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
                    return sdk.nodes(sdk.children(forParent: node, order: 0)).map { NodeItem($0, withFingerprint: true) }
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
            refresh(unchecked: unchecked)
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

    /// Filters off the main thread. A new match list checks all its files again, except `unchecked`.
    private func refresh(unchecked: Set<UInt64> = []) {
        filterTask?.cancel()
        isFiltering = true
        let files = files
        let filter = filter
        filterTask = Task { [weak self] in
            // The name field changes the filter at each key: a full scan waits for a pause.
            try? await Task.sleep(for: .milliseconds(150))
            guard !Task.isCancelled else { return }
            let found = await Self.match(files, filter: filter, now: Date())
            guard let self, !Task.isCancelled else { return }
            matches = found.matches
            originals = found.originals
            checked = Set(found.matches.map(\.id)).subtracting(unchecked)
            isFiltering = false
        }
    }

    @concurrent private nonisolated static func match(_ files: [CleanupFile], filter: CleanupFilter, now: Date) async -> CleanupResult {
        filter.result(for: files, now: now)
    }

    /// Moves the checked files to the Rubbish Bin. `done` gets the number of files moved, an
    /// error message (nil when all went well or the user stopped), and whether the user stopped.
    func moveToRubbish(app: AppModel, done: @escaping (_ moved: Int, _ failure: String?, _ stopped: Bool) -> Void) {
        let handles = checkedFiles.map(\.id)
        guard !handles.isEmpty, !isMoving, !isFiltering else { return }
        // The files that you unchecked stay unchecked in the list that is read again after a stop or an error.
        let unchecked = Set(matches.map(\.id)).subtracting(checked)
        isStopping = false
        phase = .moving(done: 0, total: handles.count)
        moveTask = Task { [weak self] in
            let result = await app.moveFilesToRubbish(handles, shouldStop: { self?.isStopping ?? true },
                                                      progress: { moved, total in self?.phase = .moving(done: moved, total: total) })
            guard let self else { return }
            let stopped = isStopping || Task.isCancelled
            isStopping = false
            if result.failure != nil || stopped {
                // Show the files that are left: the moved ones are no longer in the folder.
                read(keepingUnchecked: unchecked)
            }
            done(result.moved, result.failure, stopped)
        }
    }

    /// First press: no new requests, and the move ends when those already sent finish.
    /// Second press: it stops waiting at once (for a request with no answer).
    func stopMoving() {
        if isStopping { moveTask?.cancel() } else { isStopping = true }
    }
}
