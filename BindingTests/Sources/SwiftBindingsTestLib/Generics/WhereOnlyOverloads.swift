// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Overloads that differ only in their generic parameter's constraint
// Pattern: two methods with the same labels and the same generic parameter type, told apart only
// by the protocol that parameter is constrained to, in a where clause or inline
// (`signature<D>(for data: D) where D: DataProtocol` beside
// `signature<D>(for digest: D) where D: Digest`), the shape of a signing key's API.
// The interface facts keyed by labels and parameter types could not tell the two apart, so each
// overload lost its own internal parameter name and took the shared argument label (`@for`).
// The facts are now keyed by each overload's own generic requirements as well.

/// The constraint the digest overloads take. Its conformers are resilient, as digest types are,
/// so the digest overloads are specialized to one C# overload per conformer.
public protocol WhereOnlyDigest {
    var digestWord: Int64 { get }
}

public struct WhereOnlyHash: WhereOnlyDigest {
    public let digestWord: Int64
    public init(digestWord: Int64) { self.digestWord = digestWord }
}

public struct WhereOnlyLongHash: WhereOnlyDigest {
    public let high: Int64
    public let low: Int64
    public init(high: Int64, low: Int64) {
        self.high = high
        self.low = low
    }
    public var digestWord: Int64 { high &* 10 &+ low }
}

@frozen
public struct WhereOnlySignature {
    public let value: Int64
    public init(value: Int64) { self.value = value }
}

/// Signs and checks either message bytes or a digest, through overloads whose labels and
/// parameter types are spelled the same. Resilient, as a signing key type is, so both families
/// are specialized per conformer (`Data` and `byte[]` for the data overloads) and project to
/// distinct C# signatures. Their unspecialized generic forms collide in C#, and only the first
/// is emitted.
public struct WhereOnlySigningKey {
    public let seed: Int64
    public init(seed: Int64) { self.seed = seed }

    public func signature<D>(for data: D) throws -> WhereOnlySignature where D: DataProtocol {
        var sum: Int64 = 0
        for region in data.regions {
            for byte in region { sum &+= Int64(byte) }
        }
        return WhereOnlySignature(value: seed &* 1000 &+ sum)
    }

    public func signature<D>(for digest: D) throws -> WhereOnlySignature where D: WhereOnlyDigest {
        WhereOnlySignature(value: seed &* 100_000 &+ digest.digestWord)
    }

    public func isValidSignature<D: DataProtocol>(_ signature: WhereOnlySignature, for data: D) -> Bool {
        (try? self.signature(for: data))?.value == signature.value
    }

    public func isValidSignature<D: WhereOnlyDigest>(_ signature: WhereOnlySignature, for digest: D) -> Bool {
        (try? self.signature(for: digest))?.value == signature.value
    }
}
