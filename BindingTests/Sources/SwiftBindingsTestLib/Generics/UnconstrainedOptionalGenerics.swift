// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Unconstrained generic `Value?` members
//
// An unconstrained Swift generic parameter projects to an unconstrained C# type parameter,
// where `Value?` is only a nullable annotation: instantiated with a value type it is `Value`
// itself, so a C# `Value?` member cannot say "nil". These fixtures carry `nil` through every
// member shape that returns `Value?` (a class property, a method, a struct property, a struct
// method, an async method) so the nil-capable companion surface can be round-tripped with
// value-type (`Int`, `Bool`, a frozen struct) and reference-type instantiations alike.

/// A frozen, trivially-copyable struct used as a value-type generic argument.
@frozen
public struct NilCapablePoint: Equatable {
    public var x: Int32
    public var y: Int32

    public init(x: Int32, y: Int32) {
        self.x = x
        self.y = y
    }
}

/// A generic class whose stored value may be nil.
public final class NilCapableSlot<Value> {
    private var stored: Value?

    public init(_ initial: Value) {
        stored = initial
    }

    /// The stored value, or nil once cleared.
    public var current: Value? {
        get { stored }
        set { stored = newValue }
    }

    /// The stored value, or nil.
    public func peek() -> Value? {
        stored
    }

    /// nil when `forceNil` is set, otherwise the stored value.
    public func peek(forceNil: Bool) -> Value? {
        forceNil ? nil : stored
    }

    /// Replaces the stored value.
    public func put(_ value: Value) {
        stored = value
    }

    /// Clears the stored value to nil.
    public func clear() {
        stored = nil
    }

    /// Whether the stored value is nil.
    public var isEmpty: Bool {
        stored == nil
    }

    /// The stored value after a suspension point, or nil.
    public func peekAsync() async -> Value? {
        await Task.yield()
        return stored
    }
}

/// A generic value type whose stored value may be nil.
public struct NilCapableCell<Value> {
    private var stored: Value?
    private var tag: String

    public init(_ initial: Value, tag: String) {
        stored = initial
        self.tag = tag
    }

    /// The stored value, or nil once cleared.
    public var current: Value? {
        stored
    }

    /// The stored value, or nil when `forceNil` is set.
    public func peek(forceNil: Bool) -> Value? {
        forceNil ? nil : stored
    }

    /// Whether the stored value is nil.
    public var isEmpty: Bool {
        stored == nil
    }

    public var label: String {
        tag
    }
}
