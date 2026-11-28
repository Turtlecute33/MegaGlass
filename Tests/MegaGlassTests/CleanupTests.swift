import Foundation
import Testing
@testable import MegaGlass

private let now = Date(timeIntervalSince1970: 1_800_000_000)
private let day = 86_400.0

private func file(_ id: UInt64, _ name: String, size: Int64 = 0, daysOld: Double? = nil, duration: Int = 0,
                  width: Int = 0, height: Int = 0, path: String = "", depth: Int = 0,
                  uploadedDaysAgo: Double? = nil, fingerprint: String? = nil) -> CleanupFile {
    let modified = daysOld.map { now.addingTimeInterval(-$0 * day) } ?? .distantPast
    let created = uploadedDaysAgo.map { now.addingTimeInterval(-$0 * day) } ?? .distantPast
    return CleanupFile(item: NodeItem(id: id, name: name, size: size, modified: modified, duration: duration,
                                      width: width, height: height, created: created, fingerprint: fingerprint),
                       path: path, depth: depth)
}

private let megabyte: Int64 = 1_000_000

private func ids(_ files: [CleanupFile]) -> [UInt64] { files.map(\.id) }

struct CleanupFilterTests {
    @Test func aFilterWithNoRuleMatchesNoFile() {
        let files = [file(1, "a.jpg", size: 10), file(2, "b.mp4", size: 10)]
        var filter = CleanupFilter()
        #expect(!filter.hasRule)
        #expect(filter.apply(to: files, now: now).isEmpty)
        // The subfolder switch is not a rule, and a blank name is not a rule.
        filter.includeSubfolders = false
        filter.nameContains = "   "
        #expect(filter.apply(to: files, now: now).isEmpty)
        // All types selected: all files.
        filter.kinds = Set(CleanupKind.allCases)
        #expect(ids(filter.apply(to: files, now: now)) == [1, 2])
    }

    @Test(arguments: [
        ("photo.HEIC", CleanupKind.images), ("clip.mov", .videos), ("song.flac", .audio),
        ("report.pdf", .documents), ("sheet.xlsx", .documents), ("notes.txt", .documents),
        ("backup.zip", .archives), ("main.swift", .other), ("data.bin", .other),
    ])
    func fileTypesGroupTheKindsOfTheBrowser(name: String, kind: CleanupKind) {
        var filter = CleanupFilter()
        filter.kinds = [kind]
        #expect(filter.matches(file(1, name), now: now))
        filter.kinds = Set(CleanupKind.allCases).subtracting([kind])
        #expect(!filter.matches(file(1, name), now: now))
    }

    @Test func sizeLimitsUseDecimalMegabytesAndAreStrict() {
        let files = [file(1, "a", size: 999_999), file(2, "b", size: 1_000_000), file(3, "c", size: 1_000_001)]
        var filter = CleanupFilter()
        filter.largerThan = .on(1)
        #expect(ids(filter.apply(to: files, now: now)) == [3])
        filter = CleanupFilter()
        filter.smallerThan = .on(1)
        #expect(ids(filter.apply(to: files, now: now)) == [1])
        filter.largerThan = .on(0.5)
        #expect(ids(filter.apply(to: files, now: now)) == [1])
    }

    @Test func aFileWithAnUnknownLengthNeverMatchesALengthRule() {
        let files = [
            file(1, "short.mp4", duration: 12), file(2, "unknown.mp4", duration: 0),
            file(3, "long.mp4", duration: 900), file(4, "voice.m4a", duration: 5),
            file(5, "photo.jpg"),
        ]
        var filter = CleanupFilter()
        filter.shorterThan = .on(30)
        #expect(ids(filter.apply(to: files, now: now)) == [1, 4])
        filter.kinds = [.videos]
        #expect(ids(filter.apply(to: files, now: now)) == [1])
        filter = CleanupFilter()
        filter.longerThan = .on(600)
        #expect(ids(filter.apply(to: files, now: now)) == [3])
    }

    /// A 10-minute video that an uploader stored as 12 seconds (it read only the start).
    @Test func aLengthThatNoRealFileCanHaveIsNotKnown() {
        let files = [
            file(1, "recording.mkv", size: 400 * megabyte, duration: 12, width: 1920, height: 1080),
            file(2, "clip.mp4", size: 25 * megabyte, duration: 12, width: 1920, height: 1080),
            file(3, "phone-4k.mov", size: 140 * megabyte, duration: 20, width: 3840, height: 2160),
        ]
        #expect(files.map(\.length) == [nil, 12, 20])
        var filter = CleanupFilter()
        filter.shorterThan = .on(30)
        #expect(ids(filter.apply(to: files, now: now)) == [2, 3])
        filter = CleanupFilter()
        filter.longerThan = .on(5)
        #expect(ids(filter.apply(to: files, now: now)) == [2, 3])
    }

    @Test func theBitrateLimitDependsOnTheKindAndTheResolution() {
        // No resolution: the limit of 4K video.
        #expect(file(1, "a.ts", size: 400 * megabyte, duration: 12).length == 12)
        #expect(file(2, "b.ts", size: 2_000 * megabyte, duration: 12).length == nil)
        // A small video has a lower limit, but not below 4 Mbit/s.
        #expect(file(3, "c.avi", size: 2 * megabyte, duration: 5, width: 320, height: 240).length == 5)
        #expect(file(4, "d.avi", size: 40 * megabyte, duration: 5, width: 640, height: 360).length == nil)
        // Audio: 20 Mbit/s at most.
        #expect(file(5, "song.mp3", size: 8 * megabyte, duration: 180).length == 180)
        #expect(file(6, "podcast.mp3", size: 80 * megabyte, duration: 20).length == nil)
        // Other kinds have no length.
        #expect(file(7, "photo.jpg", size: 1, duration: 10).length == nil)
    }

    @Test func aFileWithNoDateNeverMatchesTheDateRule() {
        let files = [file(1, "old", daysOld: 400), file(2, "new", daysOld: 10), file(3, "unknown")]
        var filter = CleanupFilter()
        filter.unchangedFor = .on(365)
        #expect(ids(filter.apply(to: files, now: now)) == [1])
    }

    @Test func nameRuleIgnoresCaseAndAccents() {
        let files = [file(1, "Screenshot 2024.png"), file(2, "Résumé.pdf"), file(3, "holiday.jpg")]
        var filter = CleanupFilter()
        filter.nameContains = " SCREENSHOT "
        #expect(ids(filter.apply(to: files, now: now)) == [1])
        filter.nameContains = "resume"
        #expect(ids(filter.apply(to: files, now: now)) == [2])
    }

    @Test func allRulesMustMatch() {
        let files = [
            file(1, "big-old.mov", size: 200_000_000, daysOld: 500, duration: 20),
            file(2, "big-new.mov", size: 200_000_000, daysOld: 5, duration: 20),
            file(3, "small-old.mov", size: 1_000, daysOld: 500, duration: 20),
            file(4, "big-old.jpg", size: 200_000_000, daysOld: 500),
        ]
        var filter = CleanupFilter()
        filter.kinds = [.videos]
        filter.largerThan = .on(100)
        filter.unchangedFor = .on(365)
        #expect(ids(filter.apply(to: files, now: now)) == [1])
    }

    @Test func turningSubfoldersOffKeepsOnlyTheFilesOfTheFolder() {
        let files = [file(1, "top.jpg", depth: 0), file(2, "deep.jpg", path: "A/B", depth: 2)]
        var filter = CleanupFilter()
        filter.kinds = [.images]
        #expect(ids(filter.apply(to: files, now: now)) == [1, 2])
        filter.includeSubfolders = false
        #expect(ids(filter.apply(to: files, now: now)) == [1])
    }

    @Test func aRuleThatIsOffKeepsItsValueAndHasNoEffect() {
        var filter = CleanupFilter()
        filter.kinds = [.images]
        filter.largerThan = CleanupRule(isOn: false, value: 500)
        #expect(filter.matches(file(1, "tiny.jpg", size: 1), now: now))
    }

    @Test func presetsSetTheExpectedRules() {
        let files = [
            file(1, "photo.jpg", size: 2_000_000, daysOld: 30),
            file(2, "clip.mp4", size: 5_000_000, daysOld: 30, duration: 10),
            file(3, "film.mkv", size: 3_000_000_000, daysOld: 30, duration: 7_200),
            file(4, "tax.pdf", size: 100_000, daysOld: 800),
        ]
        #expect(ids(CleanupPreset.images.filter.apply(to: files, now: now)) == [1])
        #expect(ids(CleanupPreset.shortVideos.filter.apply(to: files, now: now)) == [2])
        #expect(ids(CleanupPreset.largeFiles.filter.apply(to: files, now: now)) == [3])
        #expect(ids(CleanupPreset.oldFiles.filter.apply(to: files, now: now)) == [4])
        for preset in CleanupPreset.allCases { #expect(preset.filter.includeSubfolders) }
    }
}

struct CleanupDuplicateTests {
    private func copy(_ id: UInt64, _ name: String, _ fingerprint: String?, uploadedDaysAgo: Double? = nil,
                      path: String = "", depth: Int = 0) -> CleanupFile {
        file(id, name, size: 10, path: path, depth: depth, uploadedDaysAgo: uploadedDaysAgo, fingerprint: fingerprint)
    }

    private func onlyDuplicates() -> CleanupFilter {
        var filter = CleanupFilter()
        filter.duplicatesOnly = true
        return filter
    }

    @Test func theOldestCopyStaysAndTheOtherCopiesMatch() {
        let files = [
            copy(1, "a.jpg", "X", uploadedDaysAgo: 10), copy(2, "a (1).jpg", "X", uploadedDaysAgo: 300),
            copy(3, "a (2).jpg", "X", uploadedDaysAgo: 20), copy(4, "b.jpg", "Y", uploadedDaysAgo: 5),
        ]
        let result = onlyDuplicates().result(for: files, now: now)
        #expect(Set(ids(result.matches)) == [1, 3])
        #expect(result.originals[1]?.id == 2 && result.originals[3]?.id == 2)
        #expect(result.originals[2] == nil && result.originals[4] == nil)
        #expect(CleanupPreset.duplicates.filter.hasRule)
        #expect(Set(ids(CleanupPreset.duplicates.filter.apply(to: files, now: now))) == [1, 3])
    }

    @Test func aFileWithNoFingerprintIsNeverADuplicate() {
        let files = [copy(1, "a.jpg", nil), copy(2, "a.jpg", nil), copy(3, "c.jpg", "Z")]
        #expect(onlyDuplicates().apply(to: files, now: now).isEmpty)
    }

    @Test func aTieKeepsTheKnownDateThenTheTopFolderThenThePath() {
        // An unknown upload date comes after a known one.
        var result = onlyDuplicates().result(for: [copy(1, "a", "X"), copy(2, "a", "X", uploadedDaysAgo: 1)], now: now)
        #expect(result.originals[1]?.id == 2)
        // The same date: the copy nearest to the top of the folder stays.
        result = onlyDuplicates().result(for: [copy(1, "a", "X", uploadedDaysAgo: 1, path: "Sub", depth: 1),
                                               copy(2, "a", "X", uploadedDaysAgo: 1)], now: now)
        #expect(result.originals[1]?.id == 2)
        // The same depth: the first path stays.
        result = onlyDuplicates().result(for: [copy(1, "b", "X", uploadedDaysAgo: 1), copy(2, "a", "X", uploadedDaysAgo: 1)], now: now)
        #expect(result.originals[1]?.id == 2)
        #expect(result.originals[1]?.relativePath == "a")
    }

    @Test func theCopyThatStaysNeverMatchesEvenWhenOtherRulesSelectIt() {
        var filter = onlyDuplicates()
        filter.nameContains = "photo"
        let files = [copy(1, "photo.jpg", "X", uploadedDaysAgo: 2), copy(2, "photo copy.jpg", "X", uploadedDaysAgo: 1)]
        #expect(ids(filter.apply(to: files, now: now)) == [2])
    }

    @Test func duplicatesCombineWithTheOtherRules() {
        var filter = onlyDuplicates()
        filter.kinds = [.videos]
        let files = [
            copy(1, "a.mp4", "V", uploadedDaysAgo: 2), copy(2, "b.mp4", "V", uploadedDaysAgo: 1),
            copy(3, "a.jpg", "I", uploadedDaysAgo: 2), copy(4, "b.jpg", "I", uploadedDaysAgo: 1),
        ]
        #expect(ids(filter.apply(to: files, now: now)) == [2])
    }

    @Test func withoutSubfoldersOnlyTheFilesOfTheFolderFormGroups() {
        var filter = onlyDuplicates()
        filter.includeSubfolders = false
        let files = [copy(1, "a.jpg", "X", uploadedDaysAgo: 2, path: "Sub", depth: 1), copy(2, "a.jpg", "X", uploadedDaysAgo: 1)]
        #expect(filter.apply(to: files, now: now).isEmpty)
        filter.includeSubfolders = true
        #expect(ids(filter.apply(to: files, now: now)) == [2])
    }
}

struct CleanupWalkTests {
    /// 1 ─┬─ 10 photo.jpg (5 B)
    ///    ├─ 2 "Trips" ─┬─ 20 beach.mp4 (50 B)
    ///    │             └─ 3 "2023" ── 30 a.png (5 B)
    ///    └─ 11 notes.txt (7 B)
    private let tree: [UInt64: [NodeItem]] = [
        1: [NodeItem(id: 10, name: "photo.jpg", size: 5), NodeItem(id: 2, name: "Trips", isFolder: true),
            NodeItem(id: 11, name: "notes.txt", size: 7)],
        2: [NodeItem(id: 20, name: "beach.mp4", size: 50), NodeItem(id: 3, name: "2023", isFolder: true)],
        3: [NodeItem(id: 30, name: "a.png", size: 5)],
    ]

    @Test func walkFindsEveryFileBelowTheFolderWithItsPathLargestFirst() throws {
        let files = try #require(CleanupFile.walk(from: 1, children: { tree[$0] ?? [] }, isCancelled: { false }, progress: { _ in }))
        #expect(ids(files) == [20, 11, 30, 10])
        let byID = Dictionary(uniqueKeysWithValues: files.map { ($0.id, $0) })
        #expect(byID[10]?.path == "" && byID[10]?.depth == 0)
        #expect(byID[20]?.path == "Trips" && byID[20]?.depth == 1)
        #expect(byID[30]?.path == "Trips/2023" && byID[30]?.depth == 2)
        #expect(!files.contains { $0.item.isFolder })
    }

    @Test func walkStopsWhenCancelled() {
        var calls = 0
        let files = CleanupFile.walk(from: 1, children: { calls += 1; return tree[$0] ?? [] },
                                     isCancelled: { calls >= 1 }, progress: { _ in })
        #expect(files == nil)
        #expect(calls == 1)
    }

    @Test func walkVisitsAFolderOnlyOnce() throws {
        // A folder that lists itself must not make the walk loop.
        let loop: [UInt64: [NodeItem]] = [1: [NodeItem(id: 1, name: "Self", isFolder: true), NodeItem(id: 5, name: "a.jpg")]]
        let files = try #require(CleanupFile.walk(from: 1, children: { loop[$0] ?? [] }, isCancelled: { false }, progress: { _ in }))
        #expect(ids(files) == [5])
    }
}
