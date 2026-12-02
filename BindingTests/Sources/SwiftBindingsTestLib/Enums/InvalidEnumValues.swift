// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - A value of an enum with cases that names no case
//
// A C# enum value is a bare integer: `default`, a cast or a deserializer can produce one that names no
// Swift case. Handed to Swift as a receiver or a parameter it is refused with an exception before it
// crosses. `InvalidValueMode` is a resilient enum, whose C# constants are keyed by case name, so no
// case is 0; `InvalidValueFrozenMode` is frozen, whose constants are its declaration indices.

public enum InvalidValueMode {
    case alpha
    case beta

    public func code() -> Int32 {
        self == .alpha ? 1 : 2
    }

    public func slowCode() async -> Int32 {
        await Task.yield()
        return self == .alpha ? 1 : 2
    }

    public static func describe(_ mode: InvalidValueMode) -> Int32 {
        mode.code() * 10
    }
}

@frozen
public enum InvalidValueFrozenMode {
    case first
    case second

    public func code() -> Int32 {
        self == .first ? 1 : 2
    }
}

public final class InvalidValueModeConsumer {
    public init() {}

    public func take(_ mode: InvalidValueMode) -> Int32 {
        mode.code()
    }

    public func takeFrozen(_ mode: InvalidValueFrozenMode) -> Int32 {
        mode.code()
    }

    public func takeAll(_ modes: [InvalidValueMode]) -> Int32 {
        modes.reduce(0) { $0 + $1.code() }
    }
}
