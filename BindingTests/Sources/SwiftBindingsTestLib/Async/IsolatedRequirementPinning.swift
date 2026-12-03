// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Isolated protocol requirements beside async protocol-extension members
//
// A protocol isolated to the global actor makes its requirements isolated, so a binding awaits them.
// An extension of the protocol declares same-named async members that accept the same calls through a
// defaulted `extra`; from an async body Swift prefers those. The requirements' implementations return
// `value + 1` (or 1), the extension's `value + extra` (or `extra`), with `extra` defaulting to 100.
// `seed()` is nonisolated and has an extension default, so the binding writes a forwarding type that
// conforms to the protocol, shares its actor, and forwards the isolated requirements synchronously.

@BindingsTestGlobalActor
public protocol IsolatedPinCounter: AnyObject {
    func bump(_ value: Int32) -> Int32
    func ping() -> Int32
    nonisolated func seed() -> Int32
}

extension IsolatedPinCounter {
    public func bump(_ value: Int32, extra: Int32 = 100) async -> Int32 {
        value + extra
    }

    public func ping(extra: Int32 = 100) async -> Int32 {
        extra
    }

    public nonisolated func seed() -> Int32 {
        7
    }
}

@BindingsTestGlobalActor
public final class IsolatedPinCounterImpl: IsolatedPinCounter {
    nonisolated public init() {}

    public func bump(_ value: Int32) -> Int32 {
        value + 1
    }

    public func ping() -> Int32 {
        1
    }
}

// MARK: - A generic isolated member beside a concrete async one
//
// `measure(_:)` is generic over `IsolatedPinShape` and binds through one specialization per
// conformer; `measure(_:) async` takes an `Int32`, which no conformer is, so no specialized call can
// reach it. The generic member returns `shapeValue + 1`, the async one `value + 100`.

public protocol IsolatedPinShape {
    var shapeValue: Int32 { get }
}

public struct IsolatedPinSquare: IsolatedPinShape {
    public let side: Int32
    public init(side: Int32) { self.side = side }
    public var shapeValue: Int32 { side * side }
}

public struct IsolatedPinLine: IsolatedPinShape {
    public let length: Int32
    public init(length: Int32) { self.length = length }
    public var shapeValue: Int32 { length }
}

public actor IsolatedPinMeasurer {
    public init() {}

    public func measure<S: IsolatedPinShape>(_ shape: S) -> Int32 {
        shape.shapeValue + 1
    }

    public func measure(_ value: Int32) async -> Int32 {
        value + 100
    }
}
