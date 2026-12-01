// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - A cancelled call settles from the Swift function's own outcome
//
// A C# CancellationToken only *requests* cancellation of the launched Swift task. Swift
// cancellation is cooperative, so the function decides what happens next, and the returned
// .NET Task must report exactly that:
//   - it ignores the request and commits  → the Task completes with the committed value
//   - it throws CancellationError         → the Task is Canceled
//   - it throws some other error          → the Task faults with that error
// A Task that reported Canceled while the Swift side committed (a purchase, a write, a post)
// would tell the app that nothing happened when it did.
//
// Every body below waits for the cancellation request WITHOUT honouring it (an uncancellable
// continuation, polled), so the outcome it then produces is deterministically "after the
// cancel was requested" — no timing race decides which branch a test exercises. A bounded
// wait keeps a lost cancel from hanging a test: the body then commits with
// `sawCancellation == false`, which the tests assert against.

/// Failure a body throws after observing the cancellation request, standing in for a domain
/// error ("rolled back") that is not `CancellationError`.
public enum CancellationOutcomeFailure: Error {
    case rolledBack
}

/// Records what each probe body did, so a test can prove the cancel reached Swift and what
/// Swift then committed. Per-instance state, guarded by a lock taken only in synchronous helpers
/// (`NSLock` is unavailable from async contexts in the Swift 6 language mode).
public final class CancellationOutcomeProbe {
    private let lock = NSLock()
    private var _started: Int32 = 0
    private var _commits: Int32 = 0
    private var _commitsAfterCancel: Int32 = 0
    private var _throwsAfterCancel: Int32 = 0

    public init() {}

    /// Bodies that began executing.
    public var started: Int32 { get { locked { _started } } }

    /// Bodies that committed their side effect (returned a value).
    public var commits: Int32 { get { locked { _commits } } }

    /// Commits that happened after the body observed the cancellation request.
    public var commitsAfterCancel: Int32 { get { locked { _commitsAfterCancel } } }

    /// Errors thrown after the body observed the cancellation request, counted just before the
    /// throw. A Task that settles before this reads 1 was settled by something other than Swift.
    public var throwsAfterCancel: Int32 { get { locked { _throwsAfterCancel } } }

    /// Ignores cancellation and commits: waits until cancellation is requested, then records
    /// the commit and returns `value`.
    public func commitAfterCancellation(value: Int32) async -> Int32 {
        recordStarted()
        let saw = await waitForCancellationRequest()
        recordCommit(afterCancel: saw)
        return value
    }

    /// Same as `commitAfterCancellation`, returning a class instance counted by the allocation
    /// tracker — the late result must reach the caller (and be released by it), never be dropped.
    public func commitTrackedAfterCancellation(tag: Int32) async -> TrackedRef {
        recordStarted()
        let saw = await waitForCancellationRequest()
        recordCommit(afterCancel: saw)
        return TrackedRef(tag: tag, category: "CancellationOutcome")
    }

    /// Honours cancellation: waits until cancellation is requested, takes a short uncancellable
    /// pause (so the caller's Task cannot settle on Swift's outcome before it), then throws
    /// `CancellationError`. Commits and returns `value` only if no request ever arrives.
    public func throwCancellationErrorWhenCancelled(value: Int32) async throws -> Int32 {
        recordStarted()
        if await waitForCancellationRequest() {
            await Self.uncancellableSleep(milliseconds: 50)
            recordThrowAfterCancel()
            throw CancellationError()
        }
        recordCommit(afterCancel: false)
        return value
    }

    /// Reacts to cancellation with a different error: waits until cancellation is requested,
    /// pauses as above, then throws `CancellationOutcomeFailure.rolledBack`.
    public func throwOtherErrorWhenCancelled(value: Int32) async throws -> Int32 {
        recordStarted()
        if await waitForCancellationRequest() {
            await Self.uncancellableSleep(milliseconds: 50)
            recordThrowAfterCancel()
            throw CancellationOutcomeFailure.rolledBack
        }
        recordCommit(afterCancel: false)
        return value
    }

    /// Commits without waiting — the uncancelled control for the same shape.
    public func commitImmediately(value: Int32) async -> Int32 {
        recordStarted()
        recordCommit(afterCancel: false)
        return value
    }

    /// Ignores cancellation through a class-bound method-level generic (the shape of a
    /// store's `purchase(confirmIn:)`): waits until cancellation is requested, then commits
    /// and returns the presenter id's length times 10.
    public func purchaseAfterCancellation<S: AsyncGenericPresenter>(confirmIn presenter: S) async throws -> Int64 {
        recordStarted()
        let saw = await waitForCancellationRequest()
        recordCommit(afterCancel: saw)
        return Int64(presenter.presenterId.count) * 10
    }

    // MARK: Helpers

    /// Polls the current task's cancellation flag through an uncancellable sleep, so the wait
    /// itself never ends early on cancellation. Returns whether cancellation was requested
    /// within the bound (5 s).
    private func waitForCancellationRequest() async -> Bool {
        var waitedMs = 0
        while !Task.isCancelled && waitedMs < 5000 {
            await Self.uncancellableSleep(milliseconds: 5)
            waitedMs += 5
        }
        return Task.isCancelled
    }

    private static func uncancellableSleep(milliseconds: Int) async {
        await withCheckedContinuation { (continuation: CheckedContinuation<Void, Never>) in
            DispatchQueue.global().asyncAfter(deadline: .now() + .milliseconds(milliseconds)) {
                continuation.resume()
            }
        }
    }

    private func recordStarted() {
        lock.lock(); _started += 1; lock.unlock()
    }

    private func recordThrowAfterCancel() {
        lock.lock(); _throwsAfterCancel += 1; lock.unlock()
    }

    private func recordCommit(afterCancel: Bool) {
        lock.lock()
        _commits += 1
        if afterCancel { _commitsAfterCancel += 1 }
        lock.unlock()
    }

    private func locked(_ body: () -> Int32) -> Int32 {
        lock.lock(); defer { lock.unlock() }
        return body()
    }
}
