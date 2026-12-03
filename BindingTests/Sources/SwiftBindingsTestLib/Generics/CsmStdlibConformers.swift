// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Standard-library types the module extends to its own protocol. `Int`, `Double`, `Bool` and
// `String` conform to `CsmStdlibMeasurable` here, so a generic method constrained to the protocol
// has a concrete specialization for each of them, exactly as it has for the module's own
// conformer: a C# caller passes an `nint`, a `double`, a `bool` or a `string` and must reach
// Swift's generic method with that conformer. `String` is not a trivial value, so the members its
// extension adds are not bound, but its conformance is the module's own and specializes like the
// scalars'.
//
// Each method returns a distinct base plus the measure Swift computes for the argument, so a call
// that binds the wrong conformer, or loses the argument on the way, fails. `echo(_:)` returns its
// argument, so each conformer's specialization must also bring a generic result back as itself.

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

extension Bool: CsmStdlibMeasurable {
    public var csmMeasure: Int32 { self ? 7 : 1 }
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

    public func echo<M: CsmStdlibMeasurable>(_ value: M) -> M {
        return value
    }
}
