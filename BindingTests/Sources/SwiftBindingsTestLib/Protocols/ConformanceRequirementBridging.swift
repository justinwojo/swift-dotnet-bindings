// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Conformances whose witnesses the conforming type names differently from the interface
//
// A protocol's interface and a conforming type name their C# members on separate paths. The interface
// carries the protocol's resolved names; the type carries its own. Each shape below makes the two
// disagree for a requirement the type genuinely witnesses in Swift:
//
//   * an overload family the protocol folds onto label-derived names (two requirements that differ only
//     by an argument label, beside a third sharing the base name with a different parameter type);
//   * a witness method that shares its base name with one of the type's own properties;
//   * a witness method that shares its name with the conforming type;
//   * a synchronous witness for an async requirement (Swift accepts one; the C# method carries no
//     Async suffix and returns no Task).
//
// The conformance must still be declared, and a call through the interface must reach the type's own
// Swift witness. A fifth shape — a witness returning a non-optional reference type for a requirement
// returning an optional one — differs only in nullability, which C# accepts on a read-only position.

/// Two requirements sharing a base name and parameter types, and a third sharing the base name with a
/// different parameter type. The protocol names the whole family from the labels.
public protocol BridgedStageObserver {
    func stage(_ id: Int32, didBegin value: Int32) -> Int32
    func stage(_ id: Int32, didEnd value: Int32) -> Int32
    func stage(_ id: Int32, didFail reason: String) -> Int32
}

public final class BridgedStageRecorder: BridgedStageObserver {
    public init() {}
    public func stage(_ id: Int32, didBegin value: Int32) -> Int32 { id * 100 + value }
    public func stage(_ id: Int32, didEnd value: Int32) -> Int32 { id * 1000 + value }
    public func stage(_ id: Int32, didFail reason: String) -> Int32 { id * 10 + Int32(reason.count) }
}

/// A requirement whose base name the conforming type also uses for a stored property. The type also
/// declares, ahead of the witness, a method already named like the witness's collision rename, so the
/// witness is emitted under yet another name.
public protocol BridgedMeasuring {
    func reading(scaledBy factor: Int32) -> Int32
}

public final class BridgedGauge: BridgedMeasuring {
    public var reading: Int32
    public init(reading: Int32) { self.reading = reading }
    public func readingMethod(_ n: Int32) -> Int32 { -n }
    public func reading(scaledBy factor: Int32) -> Int32 { reading * factor }
}

/// A requirement the conforming type witnesses with a method named like the type itself.
public protocol BridgedTallying {
    func bridgedTally(adding amount: Int32) -> Int32
}

public struct BridgedTally: BridgedTallying {
    public var total: Int32
    public init(total: Int32) { self.total = total }
    public func bridgedTally(adding amount: Int32) -> Int32 { total + amount }
}

public enum BridgedRenderError: Error {
    case negativeInput
}

/// Async requirements a conforming type witnesses with synchronous methods.
public protocol BridgedAsyncRendering {
    func render(_ input: Int32) async -> Int32
    func validate(_ input: Int32) async throws -> Int32
    func reset() async
}

/// An async default for `render`: Swift still takes the conforming type's synchronous method as the
/// witness, over this extension's.
extension BridgedAsyncRendering {
    public func render(_ input: Int32) async -> Int32 { -1 }
}

public final class BridgedSyncRenderer: BridgedAsyncRendering {
    public private(set) var resetCount: Int32 = 0
    public init() {}
    public func render(_ input: Int32) -> Int32 { input * 2 }
    public func validate(_ input: Int32) throws -> Int32 {
        if input < 0 { throw BridgedRenderError.negativeInput }
        return input + 1
    }
    public func reset() { resetCount += 1 }
}

/// An @objc requirement returning an optional reference type. Swift takes a method returning the type
/// non-optional as its witness (with a warning), so the conformance holds on nullability alone.
@objc public protocol BridgedObjCCaptionProviding {
    func caption(for key: String) -> String?
}

public final class BridgedObjCFixedCaptions: NSObject, BridgedObjCCaptionProviding {
    public override init() { super.init() }
    public func caption(for key: String) -> String { "caption:" + key }
}

/// The pure-Swift counterpart: here the witness's optionality must match, so a conforming type's
/// same-named method returning the type non-optional is an overload, not the witness. Swift dispatches
/// the requirement to the protocol-extension default a refining protocol supplies.
public protocol BridgedCaptionProviding: AnyObject {
    func caption(for key: String) -> String?
}

public protocol BridgedLegacyCaptionProviding: BridgedCaptionProviding {
    func legacyCaption(named name: String) -> String
}

extension BridgedLegacyCaptionProviding {
    public func caption(for key: String) -> String? { legacyCaption(named: key) }
}

public final class BridgedLegacyCaptions: BridgedLegacyCaptionProviding {
    public init() {}
    public func legacyCaption(named name: String) -> String { "legacy:" + name }
    /// An overload of the requirement's base name, not its witness.
    public func caption(for key: String) -> String { "own:" + key }
}

/// What Swift returns for `caption(for:)` called through the protocol, for comparison with the
/// overload the type exposes directly.
public func bridgedCaptionThroughProtocol(_ provider: BridgedLegacyCaptions, key: String) -> String? {
    let existential: any BridgedCaptionProviding = provider
    return existential.caption(for: key)
}
