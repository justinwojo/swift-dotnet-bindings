// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Value types whose bytes are reachable only through `ContiguousBytes.withUnsafeBytes`, the shape
// of a digest, an authentication code, a key or a nonce. The member takes a generic closure, which
// has no C# projection, so a consumer had no way to read the bytes; each type here gets a
// `byte[] ToArray()` built on its own `withUnsafeBytes`.
//
// - `ByteBlock`: a resilient (non-frozen) struct, projected over an opaque payload.
// - `SealedTag<Hasher>`: generic over a protocol, like an authentication code generic over its
//   hash function, and only ever handed out closed (`SealedTag<XorByteHasher>`).
// - `FrozenByteBox`: a frozen struct with a reference-counted field, projected as a class over a
//   buffer.

import Foundation

public struct ByteBlock: ContiguousBytes {
    private let storage: [UInt8]

    /// `count` bytes counting up from `seed`, wrapping at 256.
    public init(count: Int, seed: UInt8) {
        storage = (0..<count).map { UInt8(truncatingIfNeeded: Int(seed) &+ $0) }
    }

    public var count: Int { storage.count }

    public func withUnsafeBytes<R>(_ body: (UnsafeRawBufferPointer) throws -> R) rethrows -> R {
        try storage.withUnsafeBytes(body)
    }
}

public protocol ByteHasher {
    static var marker: UInt8 { get }
}

public struct XorByteHasher: ByteHasher {
    public init() {}
    public static var marker: UInt8 { 0x5A }
}

public struct SealedTag<Hasher: ByteHasher>: ContiguousBytes {
    private let storage: [UInt8]

    init(storage: [UInt8]) {
        self.storage = storage
    }

    public var count: Int { storage.count }

    public func withUnsafeBytes<R>(_ body: (UnsafeRawBufferPointer) throws -> R) rethrows -> R {
        try storage.withUnsafeBytes(body)
    }
}

public enum ByteSealer {
    /// Each byte XOR the hasher's marker, then the marker itself as a trailer.
    public static func sealXor(_ bytes: [UInt8]) -> SealedTag<XorByteHasher> {
        SealedTag(storage: bytes.map { $0 ^ XorByteHasher.marker } + [XorByteHasher.marker])
    }

    /// Whether `tag` holds the seal of `bytes`. Generic over the tag's byte source and the input,
    /// the way a verifier offers an overload for any `ContiguousBytes` beside one taking its own tag
    /// type; a C# caller passes a tag's `ToArray()` here.
    public static func verifyXor<C: ContiguousBytes, D: DataProtocol>(_ tag: C, matches bytes: D) -> Bool {
        let expected = bytes.map { $0 ^ XorByteHasher.marker } + [XorByteHasher.marker]
        return tag.withUnsafeBytes { Array($0) } == expected
    }
}

@frozen
public struct FrozenByteBox: ContiguousBytes {
    public var payload: [UInt8]

    public init(payload: [UInt8]) {
        self.payload = payload
    }

    public func withUnsafeBytes<R>(_ body: (UnsafeRawBufferPointer) throws -> R) rethrows -> R {
        try payload.withUnsafeBytes(body)
    }
}
