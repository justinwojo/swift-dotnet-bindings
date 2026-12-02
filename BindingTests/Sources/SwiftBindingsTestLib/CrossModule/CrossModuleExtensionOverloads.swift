// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import SwiftBindingsTestLibDependency

// Overloads this module adds to a dependency module's types that Swift tells apart by argument
// label alone. Each pair projects onto one C# extension-method signature, so the first keeps its
// own name and the second is named by its labels, as a colliding overload on a type's own body is.
// Before, the second of each pair was dropped with no row saying why.
//
// `scored(base:)` throws and `scored(bonus:)` does not. They take different native routes, but
// still declare the same C# method, so they are named apart the same way.
//
// `measure(_:)` differs only by return type. Nothing at a C# call site can tell the two apart, so
// the second is withheld with a row naming the first.

extension DependencyService {
    /// Returns `amount` plus 100.
    public func shifted(up amount: Int32) -> Int32 { amount + 100 }

    /// Returns 200 minus `amount`.
    public func shifted(down amount: Int32) -> Int32 { 200 - amount }

    /// Returns `value` plus 300, or throws when `value` is negative.
    public func scored(base value: Int32) throws -> Int32 {
        if value < 0 { throw DependencyServiceOverloadError.negative }
        return value + 300
    }

    /// Returns `value` plus 400.
    public func scored(bonus value: Int32) -> Int32 { value + 400 }

    /// Returns `value` times 2.
    public func measure(_ value: Int32) -> Int32 { value * 2 }

    /// Returns half of `value`. The same C# signature as the overload above.
    public func measure(_ value: Int32) -> Double { Double(value) / 2 }
}

/// The error `scored(base:)` throws.
public enum DependencyServiceOverloadError: Error {
    case negative
}

extension DependencyPoint {
    /// Returns `x` plus `dx`.
    public func nudged(alongX dx: Double) -> Double { x + dx }

    /// Returns `y` plus `dy`.
    public func nudged(alongY dy: Double) -> Double { y + dy }
}
