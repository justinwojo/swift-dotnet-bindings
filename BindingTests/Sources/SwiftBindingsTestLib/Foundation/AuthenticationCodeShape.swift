// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// The shape of a message authentication code and its authenticator: a code generic over its hash
// function whose equality, hashing and bytes come from a protocol refining `Hashable` and
// `ContiguousBytes`, with `==` supplied by that protocol's extension rather than by the code type;
// and an authenticator generic over the same hash function whose static members make a code, check
// a code of its own type, and check any `ContiguousBytes` as a code.

import Foundation

public protocol SealCode: ContiguousBytes, Hashable {
    var byteCount: Int { get }
}

extension SealCode {
    /// Equal when the bytes are equal.
    public static func == (lhs: Self, rhs: Self) -> Bool {
        lhs.withUnsafeBytes { left in rhs.withUnsafeBytes { right in Array(left) == Array(right) } }
    }
}

public struct SealedCode<H: ByteHasher>: SealCode {
    private let storage: [UInt8]

    init(storage: [UInt8]) {
        self.storage = storage
    }

    public var byteCount: Int { storage.count }

    public func withUnsafeBytes<R>(_ body: (UnsafeRawBufferPointer) throws -> R) rethrows -> R {
        try storage.withUnsafeBytes(body)
    }

    public func hash(into hasher: inout Hasher) {
        storage.hash(into: &hasher)
    }
}

public struct CodeSealer<H: ByteHasher> {
    /// Each byte XOR the hash function's marker, then the marker itself as a trailer.
    public static func code<D: DataProtocol>(for data: D) -> SealedCode<H> {
        SealedCode(storage: data.map { $0 ^ H.marker } + [H.marker])
    }

    /// Whether `code` is the code of `data`, taking a code of this authenticator's own type.
    public static func isValidCode<D: DataProtocol>(_ code: SealedCode<H>, authenticating data: D) -> Bool {
        code == Self.code(for: data)
    }

    /// Whether `code`'s bytes are the code of `data`, taking any byte source.
    public static func isValidCode<C: ContiguousBytes, D: DataProtocol>(_ code: C, authenticating data: D) -> Bool {
        code.withUnsafeBytes { Array($0) } == Self.code(for: data).withUnsafeBytes { Array($0) }
    }
}
