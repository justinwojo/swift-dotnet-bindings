// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Overlapping defaults across one overload set (CS0121)
//
// Two Swift declarations that share a name can each project to a valid C# member and still leave
// a consumer unable to compile a call that reaches both: when both carry a C# optional tail over
// the same leading parameters, a call that stops inside that run binds the two equally well,
// because neither has every parameter supplied. An async member's trailing
// `CancellationToken cancellationToken = default` is such a tail even when the Swift declaration
// has no default at all.
//
// Swift resolves the same call to the declaration that needs FEWER defaults. The binding keeps that
// meaning: the longer declaration's defaults that overlap the shorter one become required in C#
// (their values stay in Swift), so the short call binds the short member and the long member is
// reached by passing its extra argument.

public final class OverlapPicker {
    public init() {}

    /// The shorter declaration: `pick(1)` and `pick(1, scale: 3)` resolve here in Swift.
    public func pick(_ value: Int32, scale: Int32 = 2) -> String {
        return "short v=\(value) scale=\(scale)"
    }

    /// The longer declaration: reached only by passing `offset`.
    public func pick(_ value: Int32, scale: Int32 = 2, offset: Int32 = 5) -> String {
        return "long v=\(value) scale=\(scale) offset=\(offset)"
    }

    /// No Swift default, but the async projection appends an optional CancellationToken.
    public func read(_ id: Int32) async -> String {
        return "plain id=\(id)"
    }

    public func read(_ id: Int32, retries: Int32 = 3) async -> String {
        return "retries id=\(id) retries=\(retries)"
    }

    /// The same pair with an optional closure as the defaulted parameter: a request-and-handler
    /// reader shape.
    public func observe(_ id: Int32) async -> String {
        return "plain id=\(id)"
    }

    public func observe(_ id: Int32, onEvent: ((Int32) -> Void)? = nil) async -> String {
        onEvent?(id)
        return "handler id=\(id) handled=\(onEvent != nil)"
    }

    /// Equal arity, diverging at the defaulted position: Swift rejects `blend(1)` as ambiguous, so
    /// C# requires both second arguments.
    public static func blend(_ a: Int32, weight: Int32 = 1) -> String {
        return "weight a=\(a) weight=\(weight)"
    }

    public static func blend(_ a: Int32, label: String = "x") -> String {
        return "label a=\(a) label=\(label)"
    }
}

/// Two initializers that overlap the same way.
public final class OverlapCounter {
    public let seed: Int32
    public let step: Int32
    public let limit: Int32

    public init(seed: Int32, step: Int32 = 1) {
        self.seed = seed
        self.step = step
        self.limit = -1
    }

    public init(seed: Int32, step: Int32 = 1, limit: Int32 = 10) {
        self.seed = seed
        self.step = step
        self.limit = limit
    }
}

/// Two free functions that overlap the same way.
public func overlapJoin(_ head: String, separator: String = "-") -> String {
    return "short \(head)\(separator)"
}

public func overlapJoin(_ head: String, separator: String = "-", tail: String = "end") -> String {
    return "long \(head)\(separator)\(tail)"
}

// MARK: - Trimmed initializers beside an unrelated same-arity initializer
//
// A trimmed initializer that omits a non-C#-expressible default is checked against every sibling
// initializer of the same arity. `OverlapCanvas(model)` and `OverlapCanvas(frame)` take a class and
// a struct that no argument converts to both, so the trimmed form is a distinct overload and must
// be emitted; a check that only reads the projected type NAMES cannot tell two named types apart
// and would withhold it.

public struct OverlapFrame {
    public var width: Int32
    public init(width: Int32) { self.width = width }
}

public final class OverlapModel {
    public let name: String
    public init(name: String) { self.name = name }
}

public struct OverlapOptions {
    public var level: Int32
    public init(level: Int32 = 4) { self.level = level }
}

public enum OverlapTone: Hashable {
    case warm
    case cool
}

public final class OverlapCanvas {
    public let summary: String

    public init(frame: OverlapFrame) {
        summary = "frame w=\(frame.width)"
    }

    public init(model: OverlapModel, options: OverlapOptions = OverlapOptions()) {
        summary = "model \(model.name) level=\(options.level)"
    }

    /// A set of enum cases against an array of strings: a collection of one element type is no
    /// argument for a collection of an unrelated one.
    public init(tones: Set<OverlapTone>, options: OverlapOptions = OverlapOptions()) {
        summary = "tones \(tones.count) level=\(options.level)"
    }

    public init(names: [String]) {
        summary = "names \(names.joined(separator: ","))"
    }
}

// MARK: - Overload cap counts only what is emitted
//
// A declaration with more trailing non-C#-expressible defaults than the per-member overload cap
// gets one trimmed overload per omitted trailing default, up to the cap. Trims a sibling already
// occupies are declined; they must not use up the cap, or the shorter forms behind them are never
// tried. `tune(_:a:b:c:d:e:f:)`'s first two trims collide with the two label-only siblings below, so
// its one-configuration form `Tune(base, a)` must still be emitted.

public struct OverlapStep {
    public var value: Int32
    public init(value: Int32 = 0) { self.value = value }
}

public final class OverlapLadder {
    public init() {}

    public func tune(
        _ base: Int32,
        a: OverlapStep = OverlapStep(),
        b: OverlapStep = OverlapStep(),
        c: OverlapStep = OverlapStep(),
        d: OverlapStep = OverlapStep(),
        e: OverlapStep = OverlapStep(),
        f: OverlapStep = OverlapStep()
    ) -> String {
        return "tune \(base) \(a.value) \(b.value) \(c.value) \(d.value) \(e.value) \(f.value)"
    }

    public func tune(_ base: Int32, p: OverlapStep, q: OverlapStep, r: OverlapStep, s: OverlapStep, t: OverlapStep) -> String {
        return "five \(base)"
    }

    public func tune(_ base: Int32, p: OverlapStep, q: OverlapStep, r: OverlapStep, s: OverlapStep) -> String {
        return "four \(base)"
    }
}

// MARK: - A shorter call that only one overlapping declaration takes
//
// Two initializers that start with the same byte-array parameter: the first defaults everything
// after it, the second requires a second byte array before its own defaults. Their second positions
// (an optional byte array and a byte array) are one C# overload identity, so a two-argument call
// reaches both, and both make the defaults that would let a caller stop there required. A
// one-argument call reaches only the first initializer, in Swift and in C#, so it must stay
// callable and receive Swift's defaults; a three-argument call parts the two at its third argument.
// The same shape is repeated as instance methods, an async method and a free function.

public enum OverlapSealMode: Int32 {
    case combined
    case detached
}

public final class OverlapSealer {
    public let summary: String

    public init(nonce: [UInt8], extra: [UInt8]? = nil, size: Int = 16, mode: OverlapSealMode = .detached) {
        summary = "plain nonce=\(nonce.count) extra=\(extra.map { String($0.count) } ?? "nil") size=\(size) mode=\(mode)"
    }

    public convenience init(nonce: [UInt8], tag: [UInt8], extra: [UInt8]? = nil, mode: OverlapSealMode = .detached) {
        self.init(tagged: "tagged nonce=\(nonce.count) tag=\(tag.count) extra=\(extra.map { String($0.count) } ?? "nil") mode=\(mode)")
    }

    private init(tagged summary: String) {
        self.summary = summary
    }

    public func seal(_ nonce: [UInt8], extra: [UInt8]? = nil, size: Int = 16, mode: OverlapSealMode = .detached) -> String {
        return "plain nonce=\(nonce.count) extra=\(extra.map { String($0.count) } ?? "nil") size=\(size) mode=\(mode)"
    }

    public func seal(_ nonce: [UInt8], tag: [UInt8], extra: [UInt8]? = nil, mode: OverlapSealMode = .detached) -> String {
        return "tagged nonce=\(nonce.count) tag=\(tag.count) extra=\(extra.map { String($0.count) } ?? "nil") mode=\(mode)"
    }

    public func unseal(_ nonce: [UInt8], extra: [UInt8]? = nil, size: Int = 16) async -> String {
        return "plain nonce=\(nonce.count) extra=\(extra.map { String($0.count) } ?? "nil") size=\(size)"
    }

    public func unseal(_ nonce: [UInt8], tag: [UInt8], extra: [UInt8]? = nil) async -> String {
        return "tagged nonce=\(nonce.count) tag=\(tag.count) extra=\(extra.map { String($0.count) } ?? "nil")"
    }
}

public func overlapSeal(_ nonce: [UInt8], extra: [UInt8]? = nil, size: Int = 16) -> String {
    return "plain nonce=\(nonce.count) extra=\(extra.map { String($0.count) } ?? "nil") size=\(size)"
}

public func overlapSeal(_ nonce: [UInt8], tag: [UInt8], extra: [UInt8]? = nil) -> String {
    return "tagged nonce=\(nonce.count) tag=\(tag.count) extra=\(extra.map { String($0.count) } ?? "nil")"
}

// MARK: - A newer overload gives up its defaults, never an older one's
//
// RealityFoundation's `DirectionalLightComponent.Shadow` shape: `init(maximumDistance:depthBias:)`
// with every parameter defaulted, and an `init(layers:)` added in a later OS whose one parameter is
// also defaulted. An empty call reaches both. The newer initializer gives up its C# default, so the
// older one keeps the defaults its callers (and a package copy built with an SDK that lacked the
// newer initializer) already compiled in. `OverlapSpotShadow` is the full shape, with `init()`, which
// takes the empty call; the older defaulted initializer still keeps every default.

public struct OverlapLayerSet {
    public var mask: UInt32
    public init(mask: UInt32) { self.mask = mask }
}

public struct OverlapLightShadow {
    public var maximumDistance: Float
    public var depthBias: Float
    public var layerMask: Int64
    public var origin: String

    public init(maximumDistance: Float = 5.0, depthBias: Float = 1.0) {
        self.maximumDistance = maximumDistance
        self.depthBias = depthBias
        self.layerMask = -1
        self.origin = "distance"
    }
}

@available(iOS 16.0, macOS 13.0, tvOS 16.0, *)
extension OverlapLightShadow {
    public init(layers: OverlapLayerSet? = nil) {
        self.maximumDistance = 5.0
        self.depthBias = 1.0
        self.layerMask = layers.map { Int64($0.mask) } ?? -1
        self.origin = "layers"
    }
}

public struct OverlapSpotShadow {
    public var maximumDistance: Float
    public var depthBias: Float
    public var layerMask: Int64
    public var origin: String

    public init() {
        self.maximumDistance = 0
        self.depthBias = 0
        self.layerMask = -1
        self.origin = "empty"
    }

    public init(maximumDistance: Float = 5.0, depthBias: Float = 1.0) {
        self.maximumDistance = maximumDistance
        self.depthBias = depthBias
        self.layerMask = -1
        self.origin = "distance"
    }
}

@available(iOS 16.0, macOS 13.0, tvOS 16.0, *)
extension OverlapSpotShadow {
    public init(layers: OverlapLayerSet? = nil) {
        self.maximumDistance = 5.0
        self.depthBias = 1.0
        self.layerMask = layers.map { Int64($0.mask) } ?? -1
        self.origin = "layers"
    }
}
