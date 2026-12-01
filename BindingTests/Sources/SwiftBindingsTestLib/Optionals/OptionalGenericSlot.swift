// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// A generic class whose methods return `Value?`, called straight through the Swift convention
// with the Optional written to a caller-allocated result buffer. In C#, `Value?` on an
// unconstrained parameter is spelled plain `TValue`, and the buffer used to be sized from that
// spelling: TValue's size, where Swift writes Optional<Value>, one tag byte longer when Value
// has no spare bits (Int64, a struct of Int64s). Swift then stored the tag past the allocation.

public final class OptionalGenericSlot<Value> {
    private let held: Value

    public init(_ value: Value) {
        held = value
    }

    /// Some(held), or nil when `empty`: both tag states, written past a payload with no spare bits.
    public func peek(empty: Bool) -> Value? {
        empty ? nil : held
    }
}

/// 16 bytes with no spare bits: Optional of it is 17 bytes, past a 16-byte allocation bucket.
@frozen
public struct OptionalSlotPair {
    public var first: Int64
    public var second: Int64

    public init(first: Int64, second: Int64) {
        self.first = first
        self.second = second
    }
}
