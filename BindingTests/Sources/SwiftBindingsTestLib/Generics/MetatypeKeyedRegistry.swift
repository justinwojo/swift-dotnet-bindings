// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Generic metatype (`T.Type`) parameters
//
// A container keyed by the type itself: `register(_:instance:)` stores a value under its
// type and `resolve(_:)` looks it up again. The `T.Type` argument carries no value beyond
// the generic's own type metadata, so the binding drops it from the C# signature and passes
// `T`'s metadata in its place (`Register<T>(T instance)`, `Resolve<T>()`).

/// A registry that stores one value per type.
public final class MetatypeKeyedRegistry {
    private var entries: [ObjectIdentifier: Any] = [:]

    public init() {}

    /// Stores `instance` under its type, replacing any earlier value.
    public func register<Service>(_ type: Service.Type, instance: Service) {
        entries[ObjectIdentifier(type)] = instance
    }

    /// The value stored under `type`, or nil.
    public func resolve<Service>(_ type: Service.Type) -> Service? {
        entries[ObjectIdentifier(type)] as? Service
    }

    /// Whether a value is stored under `type`.
    public func isRegistered<Service>(_ type: Service.Type) -> Bool {
        entries[ObjectIdentifier(type)] != nil
    }

    /// Removes the value stored under `type`; returns whether one was stored.
    @discardableResult
    public func remove<Service>(_ type: Service.Type) -> Bool {
        entries.removeValue(forKey: ObjectIdentifier(type)) != nil
    }

    /// Swift's name for `type`.
    public func typeName<Service>(of type: Service.Type) -> String {
        String(describing: type)
    }

    /// The number of stored values.
    public var count: Int {
        entries.count
    }
}

/// The size in bytes Swift lays out for `T`.
public func metatypeKeyedSize<T>(of type: T.Type) -> Int {
    MemoryLayout<T>.size
}
