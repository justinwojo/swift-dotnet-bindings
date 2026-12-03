// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// Protocols that declare the SAME identifier twice, once as a static requirement and once as an
// instance requirement. Swift keeps the two apart by staticness; a C# type has one member namespace,
// so a projection that spells both under the natural name declares the member twice. The property
// shape comes from a platform SDK: a type-level `static var kind` describing the conformer, an
// instance `var kind` reading it back through an extension default (`Self.kind`), and conformers
// that declare only the static side.
//
// The static requirement is declared FIRST on purpose. That is the real ordering, and it is the one
// that broke: with first-declared-wins arbitration the static claimed the name, the instance
// sibling dropped out of the interface, and the protocol proxy still emitted both an instance
// implementation and a static stub under it — a CS0102 the build could only attribute to the
// whole module, so the entire library failed to bind.

public protocol StaticInstanceTwinRequirement {
    static var mode: Int32 { get }
    static var tag: String { get }
    var mode: Int32 { get }
    var tag: String { get }
    var weight: Int32 { get }
}

extension StaticInstanceTwinRequirement {
    /// The instance side reads the static side back, as the platform shape does.
    public var tag: String { "instance:" + Self.tag }
}

/// Declares only the static side of `tag`; the instance `tag` comes from the extension default.
/// The conformer shape the platform's own concrete types use.
public struct TwinStaticSideConformer: StaticInstanceTwinRequirement {
    public static var mode: Int32 { 11 }
    public static var tag: String { "static-side" }
    public var mode: Int32
    public var weight: Int32

    public init(mode: Int32, weight: Int32) {
        self.mode = mode
        self.weight = weight
    }
}

/// Declares both sides of every requirement itself.
public final class TwinBothSidesConformer: StaticInstanceTwinRequirement {
    public static var mode: Int32 { 21 }
    public static var tag: String { "both-sides" }
    public let mode: Int32
    public var tag: String { "own:" + Self.tag }
    public let weight: Int32

    public init(mode: Int32, weight: Int32) {
        self.mode = mode
        self.weight = weight
    }
}

/// Swift-vended existentials, so C# reads them through the protocol proxy.
public func makeTwinStaticSide(mode: Int32, weight: Int32) -> any StaticInstanceTwinRequirement {
    TwinStaticSideConformer(mode: mode, weight: weight)
}

public func makeTwinBothSides(mode: Int32, weight: Int32) -> any StaticInstanceTwinRequirement {
    TwinBothSidesConformer(mode: mode, weight: weight)
}

/// Reads every requirement through the existential, statics via the dynamic type.
public func twinRequirementSummary(_ value: any StaticInstanceTwinRequirement) -> String {
    let type = Swift.type(of: value)
    return "\(type.mode)/\(value.mode)/\(type.tag)/\(value.tag)/\(value.weight)"
}

/// Reads only the instance requirements a managed implementation supplies.
public func twinInstanceModeWeight(_ value: any StaticInstanceTwinRequirement) -> Int32 {
    value.mode &* 100 &+ value.weight
}

// A static and an instance METHOD requirement of one signature, static first. C# cannot declare
// both (CS0111), so the instance one keeps the member and the static one is withheld from the
// interface and reported.
public protocol StaticFirstMethodTwinRequirement {
    static func describe(_ value: Int32) -> Int32
    func describe(_ value: Int32) -> Int32
}

public struct StaticFirstMethodTwinConformer: StaticFirstMethodTwinRequirement {
    public let offset: Int32

    public init(offset: Int32) {
        self.offset = offset
    }

    public static func describe(_ value: Int32) -> Int32 { value &+ 1000 }
    public func describe(_ value: Int32) -> Int32 { value &+ offset }
}

public func makeStaticFirstMethodTwin(offset: Int32) -> any StaticFirstMethodTwinRequirement {
    StaticFirstMethodTwinConformer(offset: offset)
}

public func staticFirstMethodTwinSummary(_ value: any StaticFirstMethodTwinRequirement, input: Int32) -> String {
    "\(Swift.type(of: value).describe(input))/\(value.describe(input))"
}

// The same pairs with the INSTANCE requirement declared first. The projection must not depend on
// declaration order: the instance member keeps the natural name either way. The conformer declares
// its own pair in the opposite order to its protocol.
public protocol InstanceFirstTwinRequirement {
    var level: Int32 { get }
    static var level: Int32 { get }
    func scaled(by factor: Int32) -> Int32
    static func scaled(by factor: Int32) -> Int32
}

public struct InstanceFirstTwinConformer: InstanceFirstTwinRequirement {
    public static var level: Int32 { 5 }
    public var level: Int32

    public init(level: Int32) {
        self.level = level
    }

    public func scaled(by factor: Int32) -> Int32 { level &* factor }
    public static func scaled(by factor: Int32) -> Int32 { 5 &* factor &+ 1 }
}

public func makeInstanceFirstTwin(level: Int32) -> any InstanceFirstTwinRequirement {
    InstanceFirstTwinConformer(level: level)
}

public func instanceFirstTwinSummary(_ value: any InstanceFirstTwinRequirement, factor: Int32) -> String {
    let type = Swift.type(of: value)
    return "\(type.level)/\(value.level)/\(type.scaled(by: factor))/\(value.scaled(by: factor))"
}

// The twins reached through a refinement and through a composition: the child proxy and the
// composition proxy forward the parent's members, so they have to agree with the parent's interface
// about which side owns each name.
public protocol StaticInstanceTwinRefinement: StaticInstanceTwinRequirement {
    var extra: Int32 { get }
}

public protocol TwinCompositionPartner {
    var partner: Int32 { get }
}

public struct TwinRefinementConformer: StaticInstanceTwinRefinement, TwinCompositionPartner {
    public static var mode: Int32 { 31 }
    public static var tag: String { "refined" }
    public var mode: Int32
    public var weight: Int32
    public var extra: Int32
    public var partner: Int32 { extra &* 2 }

    public init(mode: Int32, weight: Int32, extra: Int32) {
        self.mode = mode
        self.weight = weight
        self.extra = extra
    }
}

public func makeTwinRefinement(mode: Int32, weight: Int32, extra: Int32) -> any StaticInstanceTwinRefinement {
    TwinRefinementConformer(mode: mode, weight: weight, extra: extra)
}

public func makeTwinComposition(mode: Int32, weight: Int32, extra: Int32) -> any StaticInstanceTwinRequirement & TwinCompositionPartner {
    TwinRefinementConformer(mode: mode, weight: weight, extra: extra)
}

public protocol StaticFirstMethodTwinRefinement: StaticFirstMethodTwinRequirement {
    func bonus() -> Int32
}

public struct StaticFirstMethodTwinRefinementConformer: StaticFirstMethodTwinRefinement {
    public let offset: Int32

    public init(offset: Int32) {
        self.offset = offset
    }

    public static func describe(_ value: Int32) -> Int32 { value &+ 2000 }
    public func describe(_ value: Int32) -> Int32 { value &+ offset }
    public func bonus() -> Int32 { offset &* 10 }
}

public func makeStaticFirstMethodTwinRefinement(offset: Int32) -> any StaticFirstMethodTwinRefinement {
    StaticFirstMethodTwinRefinementConformer(offset: offset)
}
