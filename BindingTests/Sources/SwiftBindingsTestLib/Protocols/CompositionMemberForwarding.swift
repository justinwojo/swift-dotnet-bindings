// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - A composition proxy answers its members from Swift
//
// A Swift-vended `any CompositionForwardCounter & CompositionForwardLabel` arrives as a composition
// proxy. Its members used to throw NotSupportedException; each now runs on the member protocol's
// proxy over the same value, beside that protocol's witness table. A setter or mutating method runs
// on a copy and the result is written back, so Swift reads the mutation when the value comes back.
//
// Every value holds a sentinel whose deinit runs the hook C# installed, and one shared
// `CompositionForwardKept`, whose retain count a test reads: a value released twice shows as a
// count below the starting one, a value never released as one above it. Thousands of extra
// references keep that object alive through a double release, so the test reads a wrong count
// instead of crashing.

nonisolated(unsafe) private var compositionForwardHook: (() -> Void)?

final class CompositionForwardSentinel {
    let id: Int32
    init(id: Int32) { self.id = id }
    deinit { compositionForwardHook?() }
}

final class CompositionForwardKept {
    init() {}
}

private let compositionForwardKept = CompositionForwardKept()
private let compositionForwardKeptGuard = [CompositionForwardKept](repeating: compositionForwardKept, count: 4096)

private func compositionForwardKeptInstance() -> CompositionForwardKept {
    precondition(compositionForwardKeptGuard.count == 4096)
    return compositionForwardKept
}

public protocol CompositionForwardCounter {
    /// Setting it replaces the value's sentinel, so the old sentinel's deinit runs once the old
    /// value is destroyed.
    var count: Int32 { get set }
    mutating func bump(by step: Int32)
    func doubled() -> Int32
}

public protocol CompositionForwardRoot {
    func rootTag() -> Int32
}

public protocol CompositionForwardLabel: CompositionForwardRoot {
    var label: String { get }
    func labelLength() -> Int32
}

/// Two references and a tag: inline in the existential's buffer.
struct CompositionForwardInline: CompositionForwardCounter, CompositionForwardLabel {
    var sentinel: CompositionForwardSentinel
    let kept: CompositionForwardKept
    init(count: Int32) {
        sentinel = CompositionForwardSentinel(id: count)
        kept = compositionForwardKeptInstance()
    }
    var count: Int32 {
        get { sentinel.id }
        set { sentinel = CompositionForwardSentinel(id: newValue) }
    }
    mutating func bump(by step: Int32) { sentinel = CompositionForwardSentinel(id: sentinel.id + step) }
    func doubled() -> Int32 { sentinel.id * 2 }
    var label: String { "inline-\(sentinel.id)" }
    func labelLength() -> Int32 { Int32(label.count) }
    func rootTag() -> Int32 { 10 }
}

/// Four words: boxed out of line.
struct CompositionForwardBoxed: CompositionForwardCounter, CompositionForwardLabel {
    var sentinel: CompositionForwardSentinel
    let kept: CompositionForwardKept
    let padding0: Int64
    let padding1: Int64
    init(count: Int32) {
        sentinel = CompositionForwardSentinel(id: count)
        kept = compositionForwardKeptInstance()
        padding0 = 0x0101; padding1 = 0x0202
    }
    var count: Int32 {
        get { sentinel.id + Int32(truncatingIfNeeded: padding1 - 0x0202) }
        set { sentinel = CompositionForwardSentinel(id: newValue) }
    }
    mutating func bump(by step: Int32) { sentinel = CompositionForwardSentinel(id: sentinel.id + step) }
    func doubled() -> Int32 { sentinel.id * 2 }
    var label: String { "boxed-\(sentinel.id)" }
    func labelLength() -> Int32 { Int32(label.count) }
    func rootTag() -> Int32 { 20 }
}

/// A class instance: the copy a setter runs on shares it.
final class CompositionForwardObject: CompositionForwardCounter, CompositionForwardLabel {
    var sentinel: CompositionForwardSentinel
    let kept: CompositionForwardKept
    init(count: Int32) {
        sentinel = CompositionForwardSentinel(id: count)
        kept = compositionForwardKeptInstance()
    }
    var count: Int32 {
        get { sentinel.id }
        set { sentinel = CompositionForwardSentinel(id: newValue) }
    }
    func bump(by step: Int32) { sentinel = CompositionForwardSentinel(id: sentinel.id + step) }
    func doubled() -> Int32 { sentinel.id * 2 }
    var label: String { "object-\(sentinel.id)" }
    func labelLength() -> Int32 { Int32(label.count) }
    func rootTag() -> Int32 { 30 }
}

/// kind 0: inline value, 1: boxed value, otherwise a class instance.
public func makeCompositionForward(kind: Int32, count: Int32) -> any CompositionForwardCounter & CompositionForwardLabel {
    switch kind {
    case 0: return CompositionForwardInline(count: count)
    case 1: return CompositionForwardBoxed(count: count)
    default: return CompositionForwardObject(count: count)
    }
}

/// What Swift reads from the composition C# hands back: the count and the label.
public func readCompositionForward(_ value: any CompositionForwardCounter & CompositionForwardLabel) -> String {
    "\(value.count):\(value.label):\(value.rootTag())"
}

/// Every sentinel deinit from now on calls `hook`.
public func installCompositionForwardHook(_ hook: @escaping () -> Void) {
    compositionForwardHook = hook
}

public func removeCompositionForwardHook() {
    compositionForwardHook = nil
}

/// The shared reference's retain count; see the file comment.
public func compositionForwardKeptRetains() -> Int { Int(_getRetainCount(compositionForwardKeptInstance())) }

// MARK: - Two parents declare one requirement with different returns
//
// `IndependentReturnLeft.reading(at:) -> Int32` and `IndependentReturnRight.reading(at:) -> String`
// project to one C# name and parameter list. The child proxy's public member answers Left's; Right's
// interface slot used to throw (its return is not assignable to Left's). Right's own witness table
// has exactly one entry for its requirement, so the slot now reaches Right's witness.

public protocol IndependentReturnLeft {
    func reading(at index: Int32) -> Int32
}

public protocol IndependentReturnRight {
    func reading(at index: Int32) -> String
}

public protocol IndependentReturnBoth: IndependentReturnLeft, IndependentReturnRight {
    func ownTag() -> Int32
}

struct IndependentReturnValue: IndependentReturnBoth {
    let base: Int32
    func reading(at index: Int32) -> Int32 { base + index }
    func reading(at index: Int32) -> String { "right-\(base + index)" }
    func ownTag() -> Int32 { 7 }
}

public func makeIndependentReturnBoth(base: Int32) -> any IndependentReturnBoth {
    IndependentReturnValue(base: base)
}
