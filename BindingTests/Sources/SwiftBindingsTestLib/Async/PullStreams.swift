// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// Stream properties the managed side enumerates by pulling. Each property records when Swift
// reads it, how many elements it has produced and how many of its streams are still live, so a
// test can see what the managed getter and enumerator made Swift do: a property read and never
// enumerated must not reach Swift at all, an element must not be produced before it is asked for,
// and a slow consumer must leave the buffering to the sequence's own policy.

final class PullStreamLedger: @unchecked Sendable {
    private let lock = NSLock()
    private var _reads: Int32 = 0
    private var _produced: Int32 = 0
    private var _live: Int32 = 0
    private var _continuation: AsyncStream<Int32>.Continuation?

    func didRead() { lock.lock(); _reads += 1; lock.unlock() }
    func didProduce() { lock.lock(); _produced += 1; lock.unlock() }
    func didOpen() { lock.lock(); _live += 1; lock.unlock() }
    func didTerminate() { lock.lock(); _live -= 1; lock.unlock() }

    var reads: Int32 { lock.lock(); defer { lock.unlock() }; return _reads }
    var produced: Int32 { lock.lock(); defer { lock.unlock() }; return _produced }
    var live: Int32 { lock.lock(); defer { lock.unlock() }; return _live }

    func store(_ continuation: AsyncStream<Int32>.Continuation) {
        lock.lock(); _continuation = continuation; lock.unlock()
    }

    func stored() -> AsyncStream<Int32>.Continuation? {
        lock.lock(); defer { lock.unlock() }; return _continuation
    }
}

/// One `counted` stream's position. The unfolding closure is the only caller, one call at a time.
final class PullStreamCursor: @unchecked Sendable {
    private var last: Int32 = 0

    func advance(below limit: Int32) -> Int32? {
        guard last < limit else { return nil }
        last += 1
        return last
    }
}

public final class PullStreamSource {
    private let ledger = PullStreamLedger()
    private let sharedContinuation: AsyncStream<Int32>.Continuation

    public init() {
        var continuation: AsyncStream<Int32>.Continuation?
        shared = AsyncStream { continuation = $0 }
        sharedContinuation = continuation!
    }

    /// A stored stream: every read returns this one sequence, which Swift lets only one task wait
    /// on at a time.
    public let shared: AsyncStream<Int32>

    /// Yields `value` into `shared`.
    public func pushShared(_ value: Int32) {
        sharedContinuation.yield(value)
    }

    /// Finishes `shared`.
    public func finishShared() {
        sharedContinuation.finish()
    }

    /// Times Swift has read a stream property of this source.
    public var reads: Int32 { ledger.reads }

    /// Elements the unfolding stream has produced.
    public var produced: Int32 { ledger.produced }

    /// Streams created and not yet terminated.
    public var liveStreams: Int32 { ledger.live }

    /// Whether a `newestOnly` stream exists for `burst` to yield into.
    public var bufferedStreamReady: Bool { ledger.stored() != nil }

    /// 1, 2, 3, produced one at a time as the consumer asks.
    public var counted: AsyncStream<Int32> {
        let ledger = self.ledger
        ledger.didRead()
        let cursor = PullStreamCursor()
        return AsyncStream(unfolding: {
            guard let value = cursor.advance(below: 3) else { return nil }
            ledger.didProduce()
            return value
        })
    }

    /// A stream that yields only what `burst` and `finishBuffered` push, keeping only the newest
    /// element a consumer has not taken yet.
    public var newestOnly: AsyncStream<Int32> {
        let ledger = self.ledger
        ledger.didRead()
        ledger.didOpen()
        return AsyncStream(bufferingPolicy: .bufferingNewest(1)) { continuation in
            continuation.onTermination = { _ in ledger.didTerminate() }
            ledger.store(continuation)
        }
    }

    /// A stream that never yields, until its consumer stops waiting.
    public var silent: AsyncStream<Int32> {
        let ledger = self.ledger
        ledger.didRead()
        ledger.didOpen()
        return AsyncStream { continuation in
            continuation.onTermination = { _ in ledger.didTerminate() }
        }
    }

    /// Yields 1 through `count` into the most recent `newestOnly` stream, synchronously.
    public func burst(_ count: Int32) {
        guard let continuation = ledger.stored(), count > 0 else { return }
        for value in 1...count {
            continuation.yield(value)
        }
    }

    /// Finishes the most recent `newestOnly` stream.
    public func finishBuffered() {
        ledger.stored()?.finish()
    }
}
