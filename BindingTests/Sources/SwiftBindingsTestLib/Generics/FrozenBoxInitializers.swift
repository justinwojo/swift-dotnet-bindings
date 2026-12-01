// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// A @frozen struct whose one stored property is the Data it was built from, with
// initializers generic over DataProtocol: the shape of an AEAD sealed box, rebuilt
// from its combined bytes or from its parts. It projects to a C# value struct, and
// the concrete specializations of its initializers were refused for that projection
// (only a SafeHandle-backed struct was admitted), so a box could be produced by the
// call that sealed it but never rebuilt from bytes received elsewhere.

public enum SealedDataBoxError: Error {
    case tooShort
}

@frozen public struct SealedDataBox {
    public let combined: Data

    @inlinable public init<D: DataProtocol>(combined: D) throws {
        if combined.count < 4 {
            throw SealedDataBoxError.tooShort
        }
        self.combined = Data(combined)
    }

    public init<H: DataProtocol, B: DataProtocol>(header: H, body: B) throws {
        if header.count + body.count < 4 {
            throw SealedDataBoxError.tooShort
        }
        self.combined = Data(header) + Data(body)
    }

    public var length: Int { combined.count }
}
