// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Typed throws of an error type introduced after the deployment target
//
// A `throws(E)` member gets a shared per-error-type extractor in the wrapper, which names `E`
// (`as? E`, `MemoryLayout<E>`). When `E` is newer than the deployment target, that extractor must
// carry `E`'s floor like every wrapper that names it; without it the wrapper does not compile and
// the whole module is refused. Two shapes: an error type with its own floor, and one that is
// unannotated but nested in a floored type, so the floor comes only from the enclosing chain.

@available(iOS 17.0, macOS 14.0, tvOS 17.0, macCatalyst 17.0, *)
public enum FlooredTypedError: Error {
    case rejected(code: Int32)
    case empty
}

@available(iOS 17.0, macOS 14.0, tvOS 17.0, macCatalyst 17.0, *)
public struct FlooredTypedChecker {
    public init() {}

    /// The value back, or `.empty` for zero and `.rejected(code:)` for a negative value.
    public func check(_ value: Int32) throws(FlooredTypedError) -> Int32 {
        if value == 0 { throw .empty }
        if value < 0 { throw .rejected(code: value) }
        return value
    }
}

@available(iOS 17.0, macOS 14.0, tvOS 17.0, macCatalyst 17.0, *)
public enum FlooredTypedErrorHost {
    /// Unannotated: its floor is the enclosing type's.
    public enum Failure: Error {
        case denied(reason: Int32)
    }

    /// The value back, or `.denied(reason:)` for a negative value.
    public static func admit(_ value: Int32) throws(Failure) -> Int32 {
        if value < 0 { throw .denied(reason: value) }
        return value
    }
}
