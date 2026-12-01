// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// Members generic over DataProtocol and ContiguousBytes that keep the value they are handed,
// as that value, and read it after the call has returned: a key or a sealed box built from
// bytes it holds on to. A managed byte array reaches such a member through a concrete
// specialization, so whatever Data the wrapper builds from the array is what Swift keeps. If
// that Data only borrows the array's memory, the kept bytes follow the array once the call
// returns: changed when the caller reuses the array, garbage once the collector moves or
// frees it.

/// Keeps the last DataProtocol and ContiguousBytes value it was given, uncopied.
public final class RetainedBytesKeeper {
    private var keptData: (any DataProtocol)?
    private var keptContiguous: (any ContiguousBytes)?

    public init() {}

    /// Builds a keeper that already holds `bytes`, kept as given.
    public init<D: DataProtocol>(retaining bytes: D) {
        keptData = bytes
    }

    public func keep<D: DataProtocol>(_ bytes: D) {
        keptData = bytes
    }

    public func keepContiguous<B: ContiguousBytes>(_ bytes: B) {
        keptContiguous = bytes
    }

    public var keptCount: Int {
        keptData.map { $0.count } ?? 0
    }

    /// The sum of the kept DataProtocol bytes, read now.
    public var keptChecksum: Int {
        guard let kept = keptData else { return 0 }
        return Self.checksum(of: kept)
    }

    /// The sum of the kept ContiguousBytes bytes, read now.
    public var keptContiguousChecksum: Int {
        guard let kept = keptContiguous else { return 0 }
        return kept.withUnsafeBytes { raw in raw.reduce(0) { $0 + Int($1) } }
    }

    private static func checksum<D: DataProtocol>(of bytes: D) -> Int {
        bytes.reduce(0) { $0 + Int($1) }
    }
}
