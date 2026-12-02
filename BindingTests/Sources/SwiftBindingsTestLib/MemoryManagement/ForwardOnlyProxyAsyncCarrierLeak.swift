// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// MARK: - Forward-only proxy async success-path carrier leak probe fixtures
//
// `Boxable` (Protocols/ForwardOnlyProxyChannels.swift) has an `init()` requirement, so
// EveryProtocol cannot conform, but its proxy is still emitted forward-only. An async
// function returning a bare `any Boxable` (or a container of them) therefore SUCCEEDS:
// the Swift async wrapper writes the result into the carrier (a value-witness +1 on the
// payload), and the completion callback adopts it into C# — a scalar as an owning
// `BoxableProxy`, a collection as an owned `SwiftArray`/`SwiftDictionary` — before
// `SBW_Free` reclaims the raw allocation. Ownership must transfer exactly once: if the
// callback copies instead of adopting, the carrier's +1 is orphaned; if it adopts and
// ALSO destroys, the payload is over-released.
//
// The conformers embed a `LifetimeTracker`-counted `TrackedRef` (LeakDetection.swift), so a
// leaked carrier shows up as a non-zero live count once the C# results are disposed and the
// GC drains. (The suppressed-proxy twin, whose async returns fault, is in
// SuppressedProxyAsyncCarrierLeak.swift.)
//
// Arms covered (one fixture each):
//   * scalar OPAQUE existential `any Boxable`            → ExistentialContainer1
//   * collection `[any Boxable]`                          → SwiftArray<ExistentialContainer1>
//   * dictionary `[Int32: any Boxable]`                   → SwiftDictionary<…>
//   * optional-collection `[any Boxable]?`
//   * scalar CLASS-BOUND existential `any …: AnyObject`  → ClassExistentialContainer1

// MARK: Tracked conformer for the OPAQUE `any Boxable` arms

/// A `final class` conformer of `Boxable` that embeds a `LifetimeTracker`-counted `TrackedRef`.
/// Its `boxedValue()` returns the tag it was built with, so a successful read proves the value
/// arrived intact.
public final class BoxableTrackedCell: Boxable {
    private let ref: TrackedRef

    public init() { self.ref = TrackedRef(tag: 0) }
    public init(value: Int32) { self.ref = TrackedRef(tag: value) }

    public func boxedValue() -> Int32 { ref.tag }
}

/// Async scalar OPAQUE existential return holding `seed`.
public func fetchTrackedBoxableScalar(_ seed: Int32) async -> any Boxable {
    try? await Task.sleep(nanoseconds: 1_000_000)
    return BoxableTrackedCell(value: seed)
}

/// Async COLLECTION existential return; element `i` holds `i`.
public func fetchTrackedBoxableArray(_ count: Int32) async -> [any Boxable] {
    try? await Task.sleep(nanoseconds: 1_000_000)
    var result: [any Boxable] = []
    for i in 0..<count {
        result.append(BoxableTrackedCell(value: i))
    }
    return result
}

/// Async DICTIONARY existential return; key `i` maps to a cell holding `i`.
public func fetchTrackedBoxableDictionary(_ count: Int32) async -> [Int32: any Boxable] {
    try? await Task.sleep(nanoseconds: 1_000_000)
    var result: [Int32: any Boxable] = [:]
    for i in 0..<count {
        result[i] = BoxableTrackedCell(value: i)
    }
    return result
}

/// Async OPTIONAL-of-COLLECTION existential return; nil for a negative count.
public func fetchTrackedBoxableArrayOptional(_ count: Int32) async -> [any Boxable]? {
    try? await Task.sleep(nanoseconds: 1_000_000)
    if count < 0 { return nil }
    var result: [any Boxable] = []
    for i in 0..<count {
        result.append(BoxableTrackedCell(value: i))
    }
    return result
}

// MARK: Tracked conformer for the CLASS-BOUND `any …: AnyObject` arm

/// Class-bound (`AnyObject`) protocol with an `init()` requirement: forward-only like
/// `Boxable`, but `any TrackedClassBoxable` is a 16-byte class existential
/// (`ClassExistentialContainer1`) whose carrier word 0 is a bare class reference.
public protocol TrackedClassBoxable: AnyObject {
    init()
    func trackedTag() -> Int32
}

public final class TrackedClassBoxableCell: TrackedClassBoxable {
    private let ref: TrackedRef

    public init() { self.ref = TrackedRef(tag: 0) }
    public init(value: Int32) { self.ref = TrackedRef(tag: value) }

    public func trackedTag() -> Int32 { ref.tag }
}

/// Async scalar CLASS-BOUND existential return holding `seed`.
public func fetchTrackedClassBoxableScalar(_ seed: Int32) async -> any TrackedClassBoxable {
    try? await Task.sleep(nanoseconds: 1_000_000)
    return TrackedClassBoxableCell(value: seed)
}
