// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - A child proxy forwards the members it inherits
//
// `InheritedForwardChild: InheritedForwardBase` projects to `IInheritedForwardChild :
// IInheritedForwardBase`. A Swift-vended `any InheritedForwardChild` is wrapped by the child's
// proxy, so a C# caller holding it calls the base's members on that proxy. The child proxy used to
// implement every inherited member with a stub that threw NotSupportedException ("dispatch via
// parent protocol proxy"), though the value conforms to the base and Swift can answer.
//
// The base covers each member shape a proxy dispatches: a method, a String round trip, a get-only
// and a settable property, a mutating method, a throwing method and an async one. The conformers
// cover the three existential layouts: a value inline in the buffer, a value boxed out of line, and
// a class instance; a class-bound pair covers the two-word layout. A grandchild checks the chain.
// The mutation checks read the value back through Swift, so a write that landed on a copy fails.

public enum InheritedForwardError: Error {
    case refused(Int32)
}

public protocol InheritedForwardBase {
    func baseValue() -> Int32
    func describe(_ prefix: String) -> String
    var fixedCount: Int32 { get }
    var counter: Int32 { get set }
    mutating func bump(_ amount: Int32)
    func checked(_ value: Int32) throws -> Int32
    func delayed(_ value: Int32) async -> Int32
}

public protocol InheritedForwardChild: InheritedForwardBase {
    func childValue() -> Int32
}

public protocol InheritedForwardGrandchild: InheritedForwardChild {
    var tag: String { get }
}

public struct InheritedForwardInline: InheritedForwardGrandchild {
    public var counter: Int32
    public init(counter: Int32) { self.counter = counter }
    public func baseValue() -> Int32 { counter * 2 + 1 }
    public func describe(_ prefix: String) -> String { "\(prefix)-inline-\(counter)" }
    public var fixedCount: Int32 { 3 }
    public mutating func bump(_ amount: Int32) { counter += amount }
    public func checked(_ value: Int32) throws -> Int32 {
        if value < 0 { throw InheritedForwardError.refused(value) }
        return value + counter
    }
    public func delayed(_ value: Int32) async -> Int32 { value * 10 + counter }
    public func childValue() -> Int32 { counter + 1000 }
    public var tag: String { "inline" }
}

/// Four words of stored properties: too big for the existential's inline buffer, so boxed.
public struct InheritedForwardBoxed: InheritedForwardGrandchild {
    public var counter: Int32
    public let padding0: Int64
    public let padding1: Int64
    public let padding2: Int64
    public init(counter: Int32) {
        self.counter = counter
        padding0 = 0x0101; padding1 = 0x0202; padding2 = 0x0303
    }
    public func baseValue() -> Int32 { counter * 2 + 1 + Int32(truncatingIfNeeded: padding2 - 0x0303) }
    public func describe(_ prefix: String) -> String { "\(prefix)-boxed-\(counter)" }
    public var fixedCount: Int32 { 4 }
    public mutating func bump(_ amount: Int32) { counter += amount }
    public func checked(_ value: Int32) throws -> Int32 {
        if value < 0 { throw InheritedForwardError.refused(value) }
        return value + counter
    }
    public func delayed(_ value: Int32) async -> Int32 { value * 10 + counter }
    public func childValue() -> Int32 { counter + 1000 }
    public var tag: String { "boxed" }
}

public final class InheritedForwardObject: InheritedForwardGrandchild {
    public var counter: Int32
    public init(counter: Int32) { self.counter = counter }
    public func baseValue() -> Int32 { counter * 2 + 1 }
    public func describe(_ prefix: String) -> String { "\(prefix)-object-\(counter)" }
    public var fixedCount: Int32 { 5 }
    public func bump(_ amount: Int32) { counter += amount }
    public func checked(_ value: Int32) throws -> Int32 {
        if value < 0 { throw InheritedForwardError.refused(value) }
        return value + counter
    }
    public func delayed(_ value: Int32) async -> Int32 { value * 10 + counter }
    public func childValue() -> Int32 { counter + 1000 }
    public var tag: String { "object" }
}

public func makeInheritedForwardChild(kind: Int32, counter: Int32) -> any InheritedForwardChild {
    switch kind {
    case 0: return InheritedForwardInline(counter: counter)
    case 1: return InheritedForwardBoxed(counter: counter)
    default: return InheritedForwardObject(counter: counter)
    }
}

public func makeInheritedForwardGrandchild(kind: Int32, counter: Int32) -> any InheritedForwardGrandchild {
    switch kind {
    case 0: return InheritedForwardInline(counter: counter)
    case 1: return InheritedForwardBoxed(counter: counter)
    default: return InheritedForwardObject(counter: counter)
    }
}

/// The counter as Swift sees it in the value C# holds.
public func readInheritedForwardChildCounter(_ value: any InheritedForwardChild) -> Int32 { value.counter }

public func readInheritedForwardGrandchildCounter(_ value: any InheritedForwardGrandchild) -> Int32 { value.counter }

// The class-bound layout: instance and witness table in two words.

public protocol InheritedForwardBoundBase: AnyObject {
    func baseValue() -> Int32
    var counter: Int32 { get set }
}

public protocol InheritedForwardBoundChild: InheritedForwardBoundBase {
    func childValue() -> Int32
}

public final class InheritedForwardBoundObject: InheritedForwardBoundChild {
    public var counter: Int32
    public init(counter: Int32) { self.counter = counter }
    public func baseValue() -> Int32 { counter * 3 }
    public func childValue() -> Int32 { counter + 2000 }
}

public func makeInheritedForwardBoundChild(counter: Int32) -> any InheritedForwardBoundChild {
    InheritedForwardBoundObject(counter: counter)
}

public func readInheritedForwardBoundChildCounter(_ value: any InheritedForwardBoundChild) -> Int32 { value.counter }

// Two parents whose distinct requirements project to one C# signature (`Pick(int)`, and `Mark(int)`
// with a different return type in each parent). Each parent's interface must reach its own
// requirement's witness.

public protocol InheritedForwardLeft {
    func pick(left value: Int32) -> Int32
    func mark(left value: Int32) -> Int32
}

public protocol InheritedForwardRight {
    func pick(right value: Int32) -> Int32
    func mark(right value: Int32) -> String
}

public protocol InheritedForwardBoth: InheritedForwardLeft, InheritedForwardRight {
    func both() -> Int32
}

public struct InheritedForwardBothValue: InheritedForwardBoth {
    public init() {}
    public func pick(left value: Int32) -> Int32 { value + 100 }
    public func pick(right value: Int32) -> Int32 { value + 200 }
    public func mark(left value: Int32) -> Int32 { value + 1000 }
    public func mark(right value: Int32) -> String { "right-\(value)" }
    public func both() -> Int32 { 300 }
}

public func makeInheritedForwardBoth() -> any InheritedForwardBoth { InheritedForwardBothValue() }

// A class-bound child of an opaque parent: the parent's container holds the child's instance
// inline, and what its setter or mutating method stores there comes back to the child.

public protocol InheritedForwardOpaqueParent {
    var counter: Int32 { get set }
    mutating func bump(_ amount: Int32)
}

public protocol InheritedForwardClassChild: AnyObject, InheritedForwardOpaqueParent {
    func childValue() -> Int32
}

public final class InheritedForwardClassChildObject: InheritedForwardClassChild {
    public var counter: Int32
    public init(counter: Int32) { self.counter = counter }
    public func bump(_ amount: Int32) { counter += amount }
    public func childValue() -> Int32 { counter + 3000 }
}

public func makeInheritedForwardClassChild(counter: Int32) -> any InheritedForwardClassChild {
    InheritedForwardClassChildObject(counter: counter)
}

public func readInheritedForwardClassChildCounter(_ value: any InheritedForwardClassChild) -> Int32 { value.counter }

// A closure's `any InheritedForwardBase` argument is lent: C# holds the caller's bytes without a
// reference of its own. A setter or a mutating method stores the new value over the old one, which
// on the lent bytes would change the caller's value in place or release the box it still holds, so
// the mutation must land on a copy of C#'s own.

/// Lends a boxed value to `body` twice and returns the counter the caller still sees.
public func lendInheritedForwardBoxed(counter: Int32, _ body: (any InheritedForwardBase) -> Void) -> Int32 {
    let value: any InheritedForwardBase = InheritedForwardBoxed(counter: counter)
    body(value)
    body(value)
    return value.counter
}
