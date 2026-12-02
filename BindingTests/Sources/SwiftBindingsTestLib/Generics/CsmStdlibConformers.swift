// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Standard-library types the module extends to its own protocol. `Int`, `Double` and `String`
// conform to `CsmStdlibMeasurable` here, so a generic method constrained to the protocol has a
// concrete specialization for each scalar, exactly as it has for the module's own conformer: a C#
// caller passes an `nint` or a `double` and must reach Swift's generic method with that conformer.
// `String`'s conformance is declared but not specialized, since the model keeps no host for a
// non-trivial standard-library type's extension; it stays here so that limit is visible.
//
// Each method returns a distinct base plus the measure Swift computes for the argument, so a call
// that binds the wrong conformer, or loses the argument on the way, fails.

public protocol CsmStdlibMeasurable {
    var csmMeasure: Int32 { get }
}

extension Int: CsmStdlibMeasurable {
    public var csmMeasure: Int32 { Int32(truncatingIfNeeded: self) * 2 }
}

extension Double: CsmStdlibMeasurable {
    public var csmMeasure: Int32 { Int32(self * 4) }
}

extension String: CsmStdlibMeasurable {
    public var csmMeasure: Int32 { Int32(utf8.count) * 3 }
}

public struct CsmStdlibOwnMeasurable: CsmStdlibMeasurable {
    public let raw: Int32
    public var csmMeasure: Int32 { raw * 5 }
    public init(raw: Int32) { self.raw = raw }
}

public final class CsmStdlibMeter {
    public init() {}

    public func measure<M: CsmStdlibMeasurable>(_ value: M) -> Int32 {
        return 100 + value.csmMeasure
    }

    public static func describe<M: CsmStdlibMeasurable>(_ value: M) -> String {
        return "measure=\(value.csmMeasure)"
    }
}
