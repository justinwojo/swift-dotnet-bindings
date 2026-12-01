// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - A generic type bound to the parent's parameter, as a collection element
// Pattern: a generic struct's property whose type is a collection of another generic struct bound
// to the parent's type parameter (`[GceElement<T>]`, `[GceElement<T>]?`, `[String: GceElement<T>]`).
// A collection element slot once projected without the parent's generic context, so the element
// had no projection, the property's type became an untyped placeholder and the member was skipped.
// The same element inside a bare Optional (`GceElement<T>?`) always projected.

/// The reference type the holder is bound to.
public final class GceRef {
    public let identifier: Int32

    public init(identifier: Int32) {
        self.identifier = identifier
    }
}

/// The element type, generic over the holder's parameter.
public struct GceElement<T> {
    public let value: T
    public let rank: Int32

    public init(value: T, rank: Int32) {
        self.value = value
        self.rank = rank
    }
}

/// A generic holder whose collection properties carry `GceElement<T>`.
public struct GceHolder<T> {
    private let stored: [GceElement<T>]

    public init(first: T, second: T) {
        stored = [GceElement(value: first, rank: 1), GceElement(value: second, rank: 2)]
    }

    /// The control: one level of nesting, which always projected.
    public var firstElement: GceElement<T>? { stored.first }
    public var elements: [GceElement<T>] { stored }
    public var maybeElements: [GceElement<T>]? { stored.isEmpty ? nil : stored }
    public var elementsByRank: [String: GceElement<T>] {
        Dictionary(uniqueKeysWithValues: stored.map { ("\($0.rank)", $0) })
    }
}

public func makeGceHolder(first: GceRef, second: GceRef) -> GceHolder<GceRef> {
    GceHolder(first: first, second: second)
}
