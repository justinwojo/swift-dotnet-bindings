// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - A synchronous isolated member beside an async overload
//
// A member isolated to an actor is synchronous in Swift but takes an `await` from another module, so
// its binding awaits it from an async body. There Swift prefers an `async` declaration over a
// synchronous one, so a same-named async sibling that accepts the call (here through a defaulted
// trailing parameter) would take it, and the C# caller would silently run the other function. Each
// pair below returns `value + 1` from the synchronous member and `value + extra` (`extra` defaults
// to 100) from the async one, so the result says which body ran.

public actor IsolatedPinActor {
    public init() {}

    public func bump(_ value: Int32) -> Int32 {
        value + 1
    }

    public func bump(_ value: Int32, extra: Int32 = 100) async -> Int32 {
        value + extra
    }

    public func bumpThrowing(_ value: Int32) throws -> Int32 {
        value + 1
    }

    public func bumpThrowing(_ value: Int32, extra: Int32 = 100) async throws -> Int32 {
        value + extra
    }
}

@BindingsTestGlobalActor
public final class IsolatedPinGlobalActorBox {
    nonisolated public init() {}

    public func bump(_ value: Int32) -> Int32 {
        value + 1
    }

    public func bump(_ value: Int32, extra: Int32 = 100) async -> Int32 {
        value + extra
    }

    public static func bumpStatic(_ value: Int32) -> Int32 {
        value + 1
    }

    public static func bumpStatic(_ value: Int32, extra: Int32 = 100) async -> Int32 {
        value + extra
    }
}

@BindingsTestGlobalActor public func isolatedPinFreeBump(_ value: Int32) -> Int32 {
    value + 1
}

public func isolatedPinFreeBump(_ value: Int32, extra: Int32 = 100) async -> Int32 {
    value + extra
}

/// Statics of a generic struct bind through the generic-parent async bridge.
@BindingsTestGlobalActor
public struct IsolatedPinGenericValue<Element> {
    nonisolated public init() {}

    public static func bump(_ value: Int32) -> Int32 {
        value + 1
    }

    public static func bump(_ value: Int32, extra: Int32 = 100) async -> Int32 {
        value + extra
    }
}

/// Instance members of a generic class bind through the generic-parent async bridge too.
@BindingsTestGlobalActor
public final class IsolatedPinGenericBox<Element> {
    nonisolated public init() {}

    public func bump(_ value: Int32) -> Int32 {
        value + 1
    }

    public func bump(_ value: Int32, extra: Int32 = 100) async -> Int32 {
        value + extra
    }
}

/// Instance members of an enum with cases bind through the enum-receiver async bridge.
public enum IsolatedPinTier: Int32 {
    case low = 1
    case high = 2

    @BindingsTestGlobalActor public func bump(_ value: Int32) -> Int32 {
        value + 1
    }

    @BindingsTestGlobalActor public func bump(_ value: Int32, extra: Int32 = 100) async -> Int32 {
        value + extra
    }
}

/// The initializers of a type isolated to a global actor bind as async factories.
@BindingsTestGlobalActor
public final class IsolatedPinCreated {
    public let origin: Int32

    public init(seed: Int32) {
        origin = seed + 1
    }

    public init(seed: Int32, extra: Int32 = 100) async {
        origin = seed + extra
    }
}

// MARK: An async twin under the same full name
//
// A synchronous isolated member and an async one with the same name, argument labels and parameter
// types: a call by its full name still reaches the async one from an async body, so the synchronous
// member is withheld and reported, and the async one binds.

public actor IsolatedPinTwinActor {
    public init() {}

    public func twin(_ value: Int32) -> Int32 {
        value + 1
    }

    public func twin(_ value: Int32) async -> Int32 {
        value + 100
    }
}

// MARK: - An isolated member taking an inout parameter
//
// The member is awaited from another module, and an `inout` argument cannot be held across that
// suspension by the binding: the member is withheld and reported.

@BindingsTestGlobalActor
public final class IsolatedInoutHolder {
    nonisolated public init() {}

    public func scale(_ value: inout Int32) {
        value *= 2
    }
}
