// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Receiver-lifetime fixture for the parent-only ASYNC CSM path. `AsyncBag` (the
// shape fixture next door) has no stored properties, so nothing about its
// receiver storage is observable: whatever the wrapper reads out of `self_`, the
// awaited body produces the same answer. The parents here carry a reference
// field, which makes two separate questions answerable at runtime.
//
//   1. Does the Swift wrapper's `let __self = self_.pointee` really take a
//      by-value copy that RETAINS the reference field? If it does, the managed
//      receiver may be disposed the instant the synchronous entry returns and the
//      awaited body still reads live memory — so the managed side needs a lease
//      over the synchronous P/Invoke only, not across the whole awaited task.
//   2. Does the receiver's native storage survive the synchronous entry when the
//      consumer disposes it from another thread at the same moment?

import Foundation

private final class AsyncSelfSuspensionGate: @unchecked Sendable {
    private let lock = NSLock()
    private var tag: Int32?
    private var continuation: CheckedContinuation<Void, Never>?

    func arm(_ tag: Int32) {
        lock.withLock {
            precondition(self.tag == nil)
            self.tag = tag
        }
    }

    func entered(_ tag: Int32) -> UInt8 {
        lock.withLock { self.tag == tag && continuation != nil ? 1 : 0 }
    }

    func suspend(_ tag: Int32) async {
        await withCheckedContinuation { waiting in
            let armed = lock.withLock {
                guard self.tag == tag else { return false }
                precondition(continuation == nil)
                continuation = waiting
                return true
            }
            // A timeout or early failure may release the gate before Swift reaches it.
            if !armed { waiting.resume() }
        }
    }

    func release(_ tag: Int32) {
        let waiting = lock.withLock { () -> CheckedContinuation<Void, Never>? in
            guard self.tag == tag else { return nil }
            defer {
                self.tag = nil
                continuation = nil
            }
            return continuation
        }
        waiting?.resume()
    }
}

private let asyncSelfSuspension = AsyncSelfSuspensionGate()

// The test harness calls these C symbols directly. SPI keeps them out of the public binding.
@_spi(RuntimeTests)
@_cdecl("SwiftBindingsTestLib_AsyncSelfSuspensionArm")
public func asyncSelfSuspensionArm(_ tag: Int32) {
    asyncSelfSuspension.arm(tag)
}

@_spi(RuntimeTests)
@_cdecl("SwiftBindingsTestLib_AsyncSelfSuspensionEntered")
public func asyncSelfSuspensionEntered(_ tag: Int32) -> UInt8 {
    asyncSelfSuspension.entered(tag)
}

@_spi(RuntimeTests)
@_cdecl("SwiftBindingsTestLib_AsyncSelfSuspensionRelease")
public func asyncSelfSuspensionRelease(_ tag: Int32) {
    asyncSelfSuspension.release(tag)
}

/// Reference payload whose lifetime is visible through the shared allocation
/// counters `LifetimeTracker` reads. Immutable and final, so the value-type
/// parents below can stay `Sendable` across the async boundary.
public final class AsyncSelfRefPayload: Sendable {
    public let tag: Int32
    private let trackedSerial: Int64

    public init(tag: Int32) {
        self.tag = tag
        self.trackedSerial = recordTrackedAllocation(
            category: "AsyncSelfRefPayload", tag: tag)
    }

    deinit {
        recordTrackedDeallocation(serial: trackedSerial)
    }
}

/// Parent-only async CSM target whose receiver carries a class reference. Same
/// constraint shape as `AsyncBag` (PAT-constrained generic value parent, async
/// instance methods with no method-own generics), so the same specialization
/// hints drive it and the same emission arm renders it.
public struct AsyncRefBag<Item: AsyncBagItem>: Sendable where Item.Response: Sendable {
    private let payload: AsyncSelfRefPayload

    public init(tag: Int32) {
        self.payload = AsyncSelfRefPayload(tag: tag)
    }

    /// Non-async read-back of the reference field, so a test can establish the
    /// receiver is intact before and after the async call.
    public func payloadTag() -> Int32 { payload.tag }

    /// Waits for the harness to dispose the original receiver before reading
    /// the captured copy's reference field.
    public func respondAfterSuspension() async -> Item.Response {
        await asyncSelfSuspension.suspend(payload.tag)
        // Touching the captured copy's reference field is what makes an
        // unretained capture observable rather than merely theoretical.
        precondition(payload.tag >= 0)
        return Item.makeResponse()
    }

    /// No-suspension sibling: the body runs to completion on the first
    /// scheduling hop, which keeps the receiver-disposal race narrow enough to
    /// exercise the synchronous entry rather than the awaited tail.
    public func respondImmediately() async -> Item.Response {
        precondition(payload.tag >= 0)
        return Item.makeResponse()
    }
}

public func makeAsyncRefBagMockStringItem(tag: Int32) -> AsyncRefBag<MockStringItem> {
    return AsyncRefBag<MockStringItem>(tag: tag)
}

public func makeAsyncRefBagMockIntItem(tag: Int32) -> AsyncRefBag<MockIntItem> {
    return AsyncRefBag<MockIntItem>(tag: tag)
}
