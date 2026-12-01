// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Non-failable-init overload-collapse dedup naming.
//
// Ordinary (non-failable) `init`s whose Swift argument labels differ but whose parameter TYPES are
// identical erase to one projected C# constructor signature. They survive the primary label-inclusive
// dedup and collide at the secondary projected-C# dedup, where a constructor used to be unrecoverable —
// a constructor's C# name is the enclosing type's — so the first claimant emitted and every colliding
// sibling was dropped as DuplicateSignature. These are different operations, not redundant overloads;
// dropping them deletes half the type's construction surface. The shape was reported on a payments SDK
// whose sheet-configuration type declares `init(paymentIntentClientSecret:configuration:)` beside
// `init(setupIntentClientSecret:configuration:)`.
//
// The recovery mirrors the failable lane: a colliding initializer is emitted as a static
// `CreateWith{Labels}` factory instead of being dropped. Which member keeps the plain constructor is
// decided by CONTENT, not declaration order — the fully positional member owns the bare slot, and only
// when exactly one member is fully positional; otherwise nobody owns it and every member of the family
// becomes a factory. A re-ordered `.swiftinterface` therefore cannot silently re-point an existing
// `new T(a, b)` call at a different Swift initializer.
//
// Distinct `dispatchMarker` values prove WHICH Swift init body each emitted constructor/factory reaches.

import Foundation

/// Three-way collision, every member labeled: no member owns the bare constructor slot, so all three
/// recover as label-named factories and the type has no plain `(string, int)` constructor at all.
public final class LabeledSessionHandle {
    public let dispatchMarker: String

    public init(paymentToken: String, retries: Int32) {
        self.dispatchMarker = "payment:\(paymentToken):\(retries)"
    }

    public init(setupToken: String, retries: Int32) {
        self.dispatchMarker = "setup:\(setupToken):\(retries)"
    }

    public init(customerToken: String, retries: Int32) {
        self.dispatchMarker = "customer:\(customerToken):\(retries)"
    }
}

/// Two-way collision with exactly one fully positional member. The positional init owns the plain
/// constructor; the labeled sibling recovers as a factory. Declared labeled-first on purpose: ownership
/// must follow the positional shape, not the order the members appear in.
public final class LabeledEndpointHandle {
    public let dispatchMarker: String

    public init(opaqueToken: String) {
        self.dispatchMarker = "opaque:\(opaqueToken)"
    }

    public init(_ raw: String) {
        self.dispatchMarker = "raw:\(raw)"
    }
}

/// The same collision on a frozen blittable struct, whose constructor terminal is a returned value
/// rather than an adopted class handle. One positional member keeps the constructor; the two labeled
/// members recover as factories.
@frozen
public struct LabeledPortDescriptor {
    public let dispatchMarker: Int32
    public let value: Int32

    public init(tcpPort: Int32) {
        self.dispatchMarker = 1
        self.value = tcpPort
    }

    public init(udpPort: Int32) {
        self.dispatchMarker = 2
        self.value = udpPort
    }

    public init(_ rawPort: Int32) {
        self.dispatchMarker = 0
        self.value = rawPort
    }
}

// MARK: Structs projected as classes
//
// A non-frozen struct and a frozen struct that needs memory management both project to C# classes
// whose constructor writes the Swift value into storage the instance owns. Their label-only init
// siblings used to keep the first claimant as the constructor and drop the rest. The first still
// keeps the constructor, and each later sibling recovers as a factory. Every value holds a counted object, so a factory that leaks the initialized value or
// releases it twice shows up as a wrong live count once the instances are disposed.

/// What the throwing siblings below throw.
public enum LabelOnlyInitError: Error {
    case empty
}

/// Counts its live instances; see the two structs below.
public final class LabelOnlyInitTracked {
    private static var live: Int32 = 0
    public let tag: String
    public init(tag: String) { self.tag = tag; Self.live += 1 }
    deinit { Self.live -= 1 }
    public static var liveCount: Int32 { live }
}

/// Non-frozen: two inits with one String parameter each, told apart only by their labels.
public struct LabelOnlyClientConfig {
    public let dispatchMarker: String
    let tracked: LabelOnlyInitTracked

    public init(clientId: String) {
        self.dispatchMarker = "client:\(clientId)"
        self.tracked = LabelOnlyInitTracked(tag: clientId)
    }

    public init(sessionSecret: String) {
        self.dispatchMarker = "session:\(sessionSecret)"
        self.tracked = LabelOnlyInitTracked(tag: sessionSecret)
    }

    /// Throws on an empty token, having initialized nothing: the result storage the factory
    /// allocated holds no value, so nothing may destroy one.
    public init(token: String) throws {
        guard !token.isEmpty else { throw LabelOnlyInitError.empty }
        self.dispatchMarker = "token:\(token)"
        self.tracked = LabelOnlyInitTracked(tag: token)
    }

    public var trackedTag: String { tracked.tag }
}

/// Frozen, with a String and a class reference stored inline, so C# holds it in a managed buffer.
@frozen
public struct LabelOnlyFrozenToken {
    public let dispatchMarker: String
    @usableFromInline let tracked: LabelOnlyInitTracked

    public init(text: String) {
        self.dispatchMarker = "text:\(text)"
        self.tracked = LabelOnlyInitTracked(tag: text)
    }

    public init(code: String) {
        self.dispatchMarker = "code:\(code)"
        self.tracked = LabelOnlyInitTracked(tag: code)
    }

    /// Throws on an empty token, having initialized nothing.
    public init(token: String) throws {
        guard !token.isEmpty else { throw LabelOnlyInitError.empty }
        self.dispatchMarker = "token:\(token)"
        self.tracked = LabelOnlyInitTracked(tag: token)
    }

    public var trackedTag: String { tracked.tag }
}
