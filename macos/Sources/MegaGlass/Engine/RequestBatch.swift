import Foundation

/// Runs one piece of work for each item, many at a time. The engine puts the requests that
/// wait into one message to the server: one request at a time is a server round trip for
/// each item, and a list of thousands then takes many minutes.
nonisolated enum RequestBatch {
    /// The engine sends a maximum of 10 000 commands in one message. A move to the Rubbish
    /// Bin is two commands.
    static let limit = 256

    /// - Parameters:
    ///   - mayStart: Asked before each new item. False starts no more items: those that run
    ///     finish. A throw stops the wait for those that run.
    ///   - finished: Gets the number of items done, after each one.
    static func run<Item: Sendable>(_ items: [Item], limit: Int = limit,
                                    mayStart: () throws -> Bool = { true },
                                    finished: (Int) -> Void = { _ in },
                                    _ work: @escaping @Sendable (Item) async throws -> Void) async throws {
        try await withThrowingTaskGroup(of: Void.self) { group in
            var waiting = items.makeIterator()
            var running = 0
            var done = 0
            while true {
                while running < max(1, limit), try mayStart(), let item = waiting.next() {
                    group.addTask { try await work(item) }
                    running += 1
                }
                guard try await group.next() != nil else { break }
                running -= 1
                done += 1
                finished(done)
            }
        }
    }
}
