import Foundation
import Testing
import MEGABridgeTestSupport

@Suite struct EngineLifetimeTests {
    /// 2026-12-21: a closed link released its engine in a callback on the engine thread. The
    /// engine then waited for its own thread (std::terminate) and the app stopped.
    @Test(.timeLimit(.minutes(1)))
    func lastReleaseOnTheEngineThreadDeletesTheEngineSafely() async throws {
        let base = FileManager.default.temporaryDirectory.appending(path: "megaglass-engine-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: base) }
        let wasLast = await withCheckedContinuation { continuation in
            MGReleaseEngineOnItsThread(base.path) { continuation.resume(returning: $0) }
        }
        #expect(wasLast)
    }
}
