import Foundation
import Synchronization
import Testing
@testable import MegaGlass

private struct Refused: Error {}

@Suite struct RequestBatchTests {
    @Test func theItemsRunTogetherUpToTheLimit() async throws {
        let state = Mutex((running: 0, peak: 0, started: 0))
        var counts: [Int] = []
        try await RequestBatch.run(Array(0..<40), limit: 4, finished: { counts.append($0) }) { _ in
            state.withLock { $0.running += 1; $0.started += 1; $0.peak = max($0.peak, $0.running) }
            // Each of the first items waits for the others: one at a time would not get to 4.
            let deadline = ContinuousClock.now.advanced(by: .seconds(3))
            while state.withLock({ $0.started }) < 4, ContinuousClock.now < deadline { await Task.yield() }
            state.withLock { $0.running -= 1 }
        }
        #expect(state.withLock { $0.peak } == 4)
        #expect(counts == Array(1...40))
    }

    @Test func aStopLetsTheStartedItemsFinishAndStartsNoMore() async throws {
        let started = Mutex(0)
        var done = 0
        try await RequestBatch.run(Array(0..<100), limit: 4, mayStart: { done < 8 }, finished: { done = $0 }) { _ in
            started.withLock { $0 += 1 }
        }
        #expect(done == started.withLock { $0 })
        #expect((8...11).contains(done))
    }

    @Test func anErrorStopsTheBatch() async {
        let started = Mutex(0)
        await #expect(throws: Refused.self) {
            try await RequestBatch.run(Array(0..<100), limit: 4) { item in
                started.withLock { $0 += 1 }
                if item == 5 { throw Refused() }
            }
        }
        #expect(started.withLock { $0 } < 100)
    }

    @Test func aThrowBeforeAnItemStartsNoMoreItems() async {
        let started = Mutex(0)
        var asked = 0
        var refused = false
        // Not in #expect(throws:): its closure does not run on the main actor, as the app does.
        do {
            try await RequestBatch.run(Array(0..<100), limit: 4, mayStart: {
                asked += 1
                if asked > 4 { throw Refused() }
                return true
            }) { _ in started.withLock { $0 += 1 } }
        } catch is Refused {
            refused = true
        } catch {}
        #expect(refused)
        #expect(started.withLock { $0 } == 4)
    }
}
