// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - One name for every C# form of a declaration
// Pattern: a method whose trailing parameters default to a value the binding cannot write as a C#
// constant gets one C# overload per callable arity. Each overload used to decide its own `Get` prefix
// from its own parameter list, so the zero-argument form of `serializingData(flag:count:)` emitted as
// `GetSerializingData()` beside `SerializingData(bool, nint)`. Every form now takes the name the full
// declaration decides; the old spelling stays as an obsolete forwarder unless another member owns it.

/// A default the binding cannot write as a C# constant, so trailing-default overloads are emitted.
public let reducedArityDefaultSeed = 7

public final class ReducedArityNaming {
    public init() {}

    /// Three C# forms: (flag, count), (flag) and ().
    public func serializingData(flag: Bool = true, count: Int = reducedArityDefaultSeed) -> Int {
        flag ? count : -count
    }

    /// The zero-argument form's old spelling, `GetReport`, belongs to the method declared below it.
    public func report(detail: Int = reducedArityDefaultSeed) -> Int {
        detail
    }

    public func getReport() -> Int {
        99
    }
}

/// A free function's zero-argument form, on the module-level type.
public func reducedArityTotal(extra: Int = reducedArityDefaultSeed) -> Int {
    extra + 1
}
