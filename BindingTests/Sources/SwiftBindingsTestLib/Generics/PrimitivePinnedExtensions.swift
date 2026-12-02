// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Constrained extensions pinned to a standard-library type
//
// `extension PrimitivePinBox where T == Int { … }` closes the generic parent over a type C#
// spells with a keyword (`nint`). The closed-extension route used to keep only the statics for
// such a type, on the reasoning that `PrimitivePinBox<nint>` cannot satisfy the parent's
// constraints. An unconstrained parent has none, so the instance members are reachable as
// extension methods on `PrimitivePinBox<nint>` like any other closed instantiation. The
// `T == String` extension is a control: it closes over the runtime's `SwiftString` wrapper, not a
// keyword type, and bound before.
//
// `PrimitivePinEquatableBox<T: Equatable>` constrains its parameter only through a protocol the C#
// declaration leaves out of its `where` clause (its witness table is found by descriptor), so it
// closes over `nint` too.
//
// `PrimitivePinLabeledBox<T: PrimitivePinLabeled>` is the control: its C# type parameter keeps an
// interface constraint `nint` cannot satisfy, so its pinned instance members stay withheld and are
// reported, while its static still binds.
//
// The zero-argument methods are named the way the rest of the binding names them (a noun-like
// name that returns a value takes `Get`). A member that bound before keeps the spelling it had as
// an obsolete forwarder; a keyword-pinned instance member, bound for the first time, has none.

public struct PrimitivePinBox<T> {
    public let raw: Int
    public init(raw: Int) { self.raw = raw }
}

extension PrimitivePinBox where T == Int {
    public var tripled: Int { raw * 3 }
    public func quadrupled() -> Int { raw * 4 }
    public func resetCount() -> Int { raw - raw }
    public static func unitStride() -> Int { 1 }
}

extension PrimitivePinBox where T == String {
    public var caption: String { "string box \(raw)" }
    public func headline() -> String { "headline \(raw)" }
}

public func makeIntPrimitivePinBox(_ raw: Int) -> PrimitivePinBox<Int> {
    PrimitivePinBox(raw: raw)
}

public func makeStringPrimitivePinBox(_ raw: Int) -> PrimitivePinBox<String> {
    PrimitivePinBox(raw: raw)
}

public struct PrimitivePinEquatableBox<T: Equatable> {
    public let raw: Int
    public init(raw: Int) { self.raw = raw }
}

extension PrimitivePinEquatableBox where T == Int {
    public var doubledRaw: Int { raw * 2 }
    public func halvedRaw() -> Int { raw / 2 }
    public static func equatableUnit() -> Int { 7 }
}

public func makeIntPrimitivePinEquatableBox(_ raw: Int) -> PrimitivePinEquatableBox<Int> {
    PrimitivePinEquatableBox(raw: raw)
}

public protocol PrimitivePinLabeled {
    var pinLabel: Int { get }
}

extension Int: PrimitivePinLabeled {
    public var pinLabel: Int { self + 1000 }
}

public struct PrimitivePinLabeledBox<T: PrimitivePinLabeled> {
    public let raw: Int
    public init(raw: Int) { self.raw = raw }
}

extension PrimitivePinLabeledBox where T == Int {
    public var labeledRaw: Int { raw + 1 }
    public func labeledTwice() -> Int { raw * 2 }
    public static func labeledUnit() -> Int { 11 }
}
