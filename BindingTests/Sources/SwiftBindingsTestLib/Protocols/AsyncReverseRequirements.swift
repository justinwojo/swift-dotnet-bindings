// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Async requirements implemented in C#
//
// A Swift protocol whose `async` requirements a C# class implements. Swift calls each one through
// the reverse-dispatch witness, which suspends on a continuation that the C# side resumes when the
// implementation's Task settles. Nothing blocks a Swift thread, so a Swift caller on the main actor
// can call into C# code that itself needs the main thread.
//
// The shapes cover the witness's return lanes (a primitive, a string, nothing, a Swift class), both
// effects (`async` and `async throws`) and a string parameter. The free functions are the Swift
// callers the runtime tests drive.

/// The class a C# implementation hands back from `mint(_:)`. Its allocations feed the
/// `LifetimeTracker` counters, so a test can prove the returned instance is released.
public final class AsyncReverseToken {
    public let value: Int32

    public init(value: Int32) {
        self.value = value
        recordTrackedAllocation()
    }

    deinit {
        recordTrackedDeallocation()
    }
}

public protocol AsyncReverseWorker: AnyObject {
    /// Non-throwing, primitive return.
    func ping(_ n: Int32) async -> Int32
    /// Throwing, primitive return.
    func fetch(_ n: Int32) async throws -> Int32
    /// Throwing, string parameter and return.
    func label(_ name: String) async throws -> String
    /// Throwing, no return.
    func touch(_ n: Int32) async throws
    /// Non-throwing, no return.
    func settle(_ n: Int32) async
    /// Throwing, Swift class return.
    func mint(_ n: Int32) async throws -> AsyncReverseToken
}

public func asyncReversePing(_ worker: any AsyncReverseWorker, _ n: Int32) async -> Int32 {
    return await worker.ping(n)
}

public func asyncReverseFetch(_ worker: any AsyncReverseWorker, _ n: Int32) async throws -> Int32 {
    return try await worker.fetch(n)
}

public func asyncReverseLabel(_ worker: any AsyncReverseWorker, _ name: String) async throws -> String {
    return try await worker.label(name)
}

public func asyncReverseTouch(_ worker: any AsyncReverseWorker, _ n: Int32) async throws {
    try await worker.touch(n)
}

public func asyncReverseSettle(_ worker: any AsyncReverseWorker, _ n: Int32) async {
    await worker.settle(n)
}

/// Reads the minted token inside Swift, so the test sees the value Swift received.
public func asyncReverseMintValue(_ worker: any AsyncReverseWorker, _ n: Int32) async throws -> Int32 {
    let token = try await worker.mint(n)
    return token.value
}

/// Describes how a call settled, as Swift saw it: `value:N`, `cancelled` for a `CancellationError`,
/// or `error:<message>` for any other error.
private func describeFetch(_ worker: any AsyncReverseWorker, _ n: Int32) async -> String {
    do {
        let value = try await worker.fetch(n)
        return "value:\(value)"
    } catch is CancellationError {
        return "cancelled"
    } catch {
        return "error:\(error.localizedDescription)"
    }
}

public func asyncReverseFetchOutcome(_ worker: any AsyncReverseWorker, _ n: Int32) async -> String {
    return await describeFetch(worker, n)
}

/// Starts `fetch` in a task, cancels that task after `delayMillis`, and reports how the call
/// settled. A C# implementation that observes its token ends the call; one that ignores it
/// still decides the outcome.
public func asyncReverseFetchCancelledAfter(_ worker: any AsyncReverseWorker, _ n: Int32, delayMillis: Int32) async -> String {
    let task = Task { () -> String in
        await describeFetch(worker, n)
    }
    try? await Task.sleep(nanoseconds: UInt64(max(delayMillis, 0)) * 1_000_000)
    task.cancel()
    return await task.value
}

/// Calls `fetch` from a task that was cancelled before the call began.
public func asyncReverseFetchPreCancelled(_ worker: any AsyncReverseWorker, _ n: Int32) async -> String {
    let task = Task { () -> String in
        withUnsafeCurrentTask { $0?.cancel() }
        return await describeFetch(worker, n)
    }
    return await task.value
}

/// Calls `label` on the main actor. The C# implementation may need the main thread to finish,
/// which only works when the witness suspends instead of blocking that thread.
@MainActor
public func asyncReverseLabelOnMainActor(_ worker: any AsyncReverseWorker, _ name: String) async throws -> String {
    return try await worker.label(name)
}

// MARK: - Async requirements the witness cannot carry yet
//
// An `inout` parameter has no write-back once the call has suspended, so `adjust` keeps the
// synchronous witness: the interface member carries a consumer marker and the report names the
// reason. `echo`, beside it, gets the real witness.

public protocol AsyncReverseUncarried: AnyObject {
    func adjust(_ value: inout Int32) async
    func echo(_ n: Int32) async -> Int32
}

public func asyncReverseUncarriedEcho(_ worker: any AsyncReverseUncarried, _ n: Int32) async -> Int32 {
    return await worker.echo(n)
}
