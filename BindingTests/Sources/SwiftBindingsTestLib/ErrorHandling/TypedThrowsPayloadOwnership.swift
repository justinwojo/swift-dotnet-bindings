// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Typed throws whose error owns a reference
//
// A synchronous `throws(E)` member hands its error to C# through a shared per-error-type
// extractor, which copies `E` out of the Swift error box before the box is released. Each error
// here embeds a `LifetimeTracker`-counted ref, so the copy has to own what it holds: a copy that
// borrows the box's reference loses it when the box goes, and a copy that is never released keeps
// it forever. One shape per ownership arm: a class (handed over as a retained object pointer), a
// complex enum (a carrier buffer the C# wrapper adopts), a frozen struct with a reference field
// (a carrier buffer the C# wrapper copies from), and a platform Objective-C class (handed over as a
// retained object the platform binding adopts), the last both synchronously and asynchronously.

/// Class error: crosses as the object itself.
public final class TypedThrowsTrackedClassError: Error {
    public let code: Int32
    private let ref: TrackedRef

    public init(code: Int32) {
        self.code = code
        self.ref = TrackedRef(tag: code, category: "TypedThrowsTrackedClassError")
    }
}

/// Complex enum error: crosses in a carrier buffer.
public enum TypedThrowsTrackedEnumError: Error {
    case holding(code: Int32, ref: TrackedRef)

    public var code: Int32 {
        switch self {
        case .holding(let code, _): return code
        }
    }
}

/// Frozen struct error with a reference field: crosses in a carrier buffer.
@frozen
public struct TypedThrowsTrackedFrozenError: Error {
    public var ref: TrackedRef
    public var code: Int32

    public init(code: Int32) {
        self.ref = TrackedRef(tag: code, category: "TypedThrowsTrackedFrozenError")
        self.code = code
    }
}

/// Throws a class error carrying `code`.
public func typedThrowTrackedClassError(_ code: Int32) throws(TypedThrowsTrackedClassError) -> Int32 {
    throw TypedThrowsTrackedClassError(code: code)
}

/// Throws an enum error carrying `code`.
public func typedThrowTrackedEnumError(_ code: Int32) throws(TypedThrowsTrackedEnumError) -> Int32 {
    throw .holding(code: code, ref: TrackedRef(tag: code, category: "TypedThrowsTrackedEnumError"))
}

/// Throws a frozen struct error carrying `code`.
public func typedThrowTrackedFrozenError(_ code: Int32) throws(TypedThrowsTrackedFrozenError) -> Int32 {
    throw TypedThrowsTrackedFrozenError(code: code)
}

/// Throws the platform's own error class, synchronously and asynchronously.
public struct PlatformTypedErrorThrower {
    public static let domain = "SwiftBindingsTestLib.PlatformTypedError"

    public init() {}

    /// Throws an `NSError` in `domain` carrying `code`.
    public func fail(_ code: Int32) throws(NSError) -> Int32 {
        throw NSError(domain: Self.domain, code: Int(code))
    }

    /// Throws an `NSError` in `domain` carrying `code`, after a suspension.
    public func failLater(_ code: Int32) async throws(NSError) -> Int32 {
        await Task.yield()
        throw NSError(domain: Self.domain, code: Int(code))
    }
}
