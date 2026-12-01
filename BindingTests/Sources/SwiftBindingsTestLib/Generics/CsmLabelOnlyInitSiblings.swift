// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Generic initializers that differ only by their argument label, on a key type nested two levels
// deep: the shape of a signing key that can be rebuilt from several byte encodings
// (`init<Bytes: ContiguousBytes>(x963Representation:)`, `init<Bytes: ContiguousBytes>(rawRepresentation:)`,
// `init<Bytes: RandomAccessCollection>(derRepresentation:) where Bytes.Element == UInt8`). Every one
// of them closes to the same `From<Conformer>(bytes)` factory per byte conformer, so all but the
// first used to be dropped: a caller holding raw key bytes reached the x963 decoder and got a
// decoding error. The first-declared initializer keeps the conformer-named factory it shipped under;
// each later one is reachable under a factory named by its labels. Every initializer records which
// one ran, so a factory bound to the wrong Swift initializer fails the test.
//
// The raw initializer is `@inlinable` and delegates to a `@usableFromInline internal` initializer,
// the way a resilient library exposes it; the interface facts must still read it as public.

import Foundation

public enum LabeledKeyCurve {
    public enum Signing {
        public enum KeyEncodingError: Error {
            case wrongLength(Int)
        }

        public struct LabeledSigningKey {
            /// Which initializer built the key: 1 x963, 2 raw, 3 DER, 4 PEM, 5 labelled data.
            public let encoding: Int
            /// The sum of the bytes the key was built from.
            public let checksum: Int

            @usableFromInline
            internal init(encoding: Int, bytes: [UInt8]) {
                self.encoding = encoding
                self.checksum = bytes.reduce(0) { $0 + Int($1) }
            }

            public init<Bytes: ContiguousBytes>(x963Representation: Bytes) throws {
                let bytes = x963Representation.withUnsafeBytes { Array($0) }
                guard bytes.count == 3 else { throw KeyEncodingError.wrongLength(bytes.count) }
                self.init(encoding: 1, bytes: bytes)
            }

            @inlinable
            public init<Bytes: ContiguousBytes>(rawRepresentation: Bytes) throws {
                let bytes = rawRepresentation.withUnsafeBytes { Array($0) }
                guard bytes.count == 2 else { throw KeyEncodingError.wrongLength(bytes.count) }
                self.init(encoding: 2, bytes: bytes)
            }

            public init<Bytes: RandomAccessCollection>(derRepresentation: Bytes) throws where Bytes.Element == UInt8 {
                self.init(encoding: 3, bytes: Array(derRepresentation))
            }

            public init(pemRepresentation: String) {
                self.init(encoding: 4, bytes: Array(pemRepresentation.utf8))
            }

            // A label that spells a conformer's own factory token: its label-derived factory
            // (`FromData(Data)`) would be the `Data` pairing's conformer-named factory, which the
            // first-declared initializer owns, so for that pairing it is refused rather than
            // rebinding a shipped name; the `[UInt8]` pairing still reaches it.
            public init<Bytes: ContiguousBytes>(data: Bytes) {
                self.init(encoding: 5, bytes: data.withUnsafeBytes { Array($0) })
            }
        }
    }
}
