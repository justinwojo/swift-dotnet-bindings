// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import SwiftBindingsTestLibDependency

// Extension members named with a Swift keyword, which their declarations spell in backticks
// (`case`, `default`, `repeat`, `switch`). The interface facts walker recorded these under the
// escaped spelling, so none of them matched its ABI declaration and every one was dropped.

/// A protocol whose extension supplies keyword-named members to every conformer.
public protocol KeywordNamedDefaults {
    var base: Int32 { get }
}

extension KeywordNamedDefaults {
    /// Returns `base` plus 1.
    public func `case`() -> Int32 { base + 1 }

    /// Returns `base` plus `offset`.
    public func `default`(for offset: Int32) -> Int32 { base + offset }

    /// `base` times 3.
    public var `repeat`: Int32 { base * 3 }
}

/// A conformer that takes every keyword-named member from the protocol extension.
public final class KeywordNamedConformer: KeywordNamedDefaults {
    public let base: Int32

    public init(base: Int32) {
        self.base = base
    }
}

extension DependencyService {
    /// Returns `value` plus 500.
    public func `switch`(_ value: Int32) -> Int32 { value + 500 }
}
