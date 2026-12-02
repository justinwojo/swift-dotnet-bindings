// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - A completion-handler Task overload settles from the completion handler
//
// The generator gives a Swift method that reports through a trailing `@escaping` completion
// handler (and returns nothing) a C# `…Async(…, CancellationToken)` overload. Such a method hands
// back nothing that could cancel it, so once it has been called a C# token has no way to reach
// Swift: the operation runs on and calls back whenever it finishes. The returned Task must report
// exactly what the completion handler delivers — a value delivered after the token fired completes
// the Task — rather than reporting `Canceled` while Swift committed and then dropping the late value.
//
// Each method below parks its completion handler instead of calling it, and the test delivers the
// outcome explicitly through a `deliver…` method after it has cancelled the token. The order
// "token fired, then Swift called back" is therefore fixed by the test, never by a timer.

/// Holds at most one parked completion handler per shape and counts what happened to them, so a
/// test can prove the Swift method was (or was not) called and that it called back exactly once.
public final class CompletionCancellationProbe {
    private let lock = NSLock()
    private var _started: Int32 = 0
    private var _callbacks: Int32 = 0
    private var pendingValue: ((Int32) -> Void)?
    private var pendingTracked: ((TrackedRef) -> Void)?
    private var pendingVoid: (() -> Void)?

    public init() {}

    /// Swift methods that were called (a parked completion handler each).
    public var started: Int32 { locked { _started } }

    /// Completion handlers that were called.
    public var callbacks: Int32 { locked { _callbacks } }

    /// Whether a `(Int32) -> Void` handler is parked.
    public var hasPendingValue: Bool { locked { pendingValue != nil } }

    /// Whether a `() -> Void` handler is parked.
    public var hasPendingVoid: Bool { locked { pendingVoid != nil } }

    // MARK: Methods the generator projects to Task overloads

    /// `(Int32) -> Void`: parks the handler until `deliverValue`.
    public func loadValue(completion: @escaping (Int32) -> Void) {
        park { pendingValue = completion }
    }

    /// `(TrackedRef) -> Void`: parks the handler until `deliverTracked`. The class result is
    /// counted by the allocation tracker, so a value dropped behind a settled Task shows as a leak.
    public func loadTracked(completion: @escaping (TrackedRef) -> Void) {
        park { pendingTracked = completion }
    }

    /// `() -> Void`: parks the handler until `deliverVoid`. A caller that never delivers models a
    /// Swift method that never calls back.
    public func waitForSignal(completion: @escaping () -> Void) {
        park { pendingVoid = completion }
    }

    // MARK: Delivery (each calls the parked handler once, then forgets it)

    public func deliverValue(_ value: Int32) {
        if let handler = take({ let h = pendingValue; pendingValue = nil; return h }) { handler(value) }
    }

    public func deliverTracked(tag: Int32) {
        if let handler = take({ let h = pendingTracked; pendingTracked = nil; return h }) {
            handler(TrackedRef(tag: tag, category: "CompletionCancellation"))
        }
    }

    public func deliverVoid() {
        if let handler = take({ let h = pendingVoid; pendingVoid = nil; return h }) { handler() }
    }

    // MARK: Helpers

    private func park(_ body: () -> Void) {
        lock.lock(); _started += 1; body(); lock.unlock()
    }

    /// Takes a parked handler under the lock and counts the callback; the handler itself is called
    /// outside the lock, so a continuation that runs inline cannot re-enter it.
    private func take<T>(_ body: () -> T?) -> T? {
        lock.lock(); defer { lock.unlock() }
        let handler = body()
        if handler != nil { _callbacks += 1 }
        return handler
    }

    private func locked<T>(_ body: () -> T) -> T {
        lock.lock(); defer { lock.unlock() }
        return body()
    }
}
