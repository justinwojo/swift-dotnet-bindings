// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Defaulted parameters on closure-bridged members

/// Each member's `(any Error)?` completion routes it through the method-closure bridge. Every member
/// returns a value computed from the arguments it received, so a C# call that reached Swift with a
/// default instead of the value it passed shows in the result.
public final class ClosureBridgeArityHost {
    public private(set) var stored: String = ""
    public private(set) var completions: Int32 = 0

    public init() {}

    /// Returns `key.count * scale`, plus 1000 when `cached`. Completes with nil when `cached` and
    /// with an error otherwise.
    public func fetch(
        key: String,
        scale: Int32 = 2,
        cached: Bool = true,
        completion: ((any Error)?) -> Void
    ) -> Int32 {
        completion(cached ? nil : MathError.divisionByZero)
        return Int32(key.count) * scale + (cached ? 1000 : 0)
    }

    /// Stores `"account:value"` and returns its length. The completion defaults to one that counts
    /// nothing, so a caller can leave it out and Swift runs its own.
    public func store(
        _ value: String,
        account: String,
        completion: @escaping ((any Error)?) -> Void = { _ in }
    ) -> Int32 {
        stored = "\(account):\(value)"
        completion(nil)
        return Int32(stored.count)
    }

    /// The same shape with the default the library supplies doing visible work: it counts the
    /// completion on the host.
    public func remove(_ account: String, completion: (((any Error)?) -> Void)? = nil) -> Int32 {
        stored = ""
        if let completion {
            completion(nil)
        } else {
            completions += 1
        }
        return Int32(account.count)
    }

    /// A defaulted parameter the bridge cannot carry: only the form that leaves it to Swift binds.
    public func lookup(
        key: String,
        weights: [Int32] = [3],
        completion: ((any Error)?) -> Void
    ) -> Int32 {
        completion(nil)
        return weights.reduce(0, +) + Int32(key.count)
    }

    /// A static member with a defaulted parameter: returns `base + bonus`.
    public static func total(
        base: Int32,
        bonus: Int32 = 5,
        completion: ((any Error)?) -> Void
    ) -> Int32 {
        completion(nil)
        return base + bonus
    }
}

/// A free function with a defaulted parameter: returns `base * factor`.
public func closureBridgeArityScale(
    base: Int32,
    factor: Int32 = 3,
    completion: ((any Error)?) -> Void
) -> Int32 {
    completion(nil)
    return base * factor
}

/// A constructor taking a collection and an optional async closure with no default. The collection
/// needs the constructor wrapper and the wrapper cannot carry an Optional async closure, so the
/// binding's constructor leaves the closure out, Swift receives nil for it, and the report records
/// the closure as withheld.
public final class ClosureBridgeArityInitHost {
    public let total: Int32
    public let hasTransform: Bool

    public init(values: [Int32], transform: ((Int32) async -> Int32)?) {
        total = values.reduce(0, +)
        hasTransform = transform != nil
    }
}
