// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Protocol-extension members bound onto concrete conformers
//
// Four protocol-extension shapes that a library's fluent or reactive surface is often built from,
// each bound onto a class conformer and a non-frozen struct conformer so both receiver layouts are
// exercised:
//   1. static members of an unconstrained extension (a factory or a type-level helper reached
//      through the conformer's type);
//   2. members of an extension constrained `where Self == X`, the "static member lookup" sugar that
//      gives one conformer its named presets (`.bold`, `.plain`) — they belong to X alone;
//   3. settable computed properties, whose setter writes back through the conformer;
//   4. members that name an associated type (`Self.Element`), which a concrete conformer's
//      witness pins to one concrete type.
// Every value derives from the receiver or the conformer's own requirement, so a round trip proves
// the call reached the right conformer rather than returning a constant.

// MARK: 1. Static extension members

/// A protocol whose extension adds type-level helpers. `baseValue` differs per conformer, so a
/// static helper's result names the conformer it was called on.
public protocol PextScaledSource {
    static var baseValue: Int32 { get }
    init(tag: Int32)
    var tag: Int32 { get }
}

extension PextScaledSource {
    /// Static method reading a static requirement through `Self`.
    public static func scaled(by factor: Int32) -> Int32 {
        return baseValue * factor
    }

    /// Static read-only property.
    public static var doubledBase: Int32 {
        return baseValue * 2
    }

    /// Static factory returning the conformer itself.
    public static func make(tag: Int32) -> Self {
        return Self(tag: tag + baseValue)
    }

    /// Static method taking an array, which crosses the boundary as a container value.
    public static func scaledTotal(of values: [Int32]) -> Int32 {
        return values.reduce(0, +) * baseValue
    }

    /// Instance method taking an array.
    public func taggedTotal(of values: [Int32]) -> Int32 {
        return values.reduce(tag, +)
    }

    /// Static member returning a geometry value, which a C-convention call returns through a
    /// result buffer.
    public static var corner: CGPoint {
        return CGPoint(x: Double(baseValue), y: Double(baseValue) * 2)
    }

    /// Instance member returning a geometry value.
    public func offsetCorner(by delta: Double) -> CGPoint {
        return CGPoint(x: Double(tag) + delta, y: -Double(tag))
    }

    /// Static method taking an array whose element bridges to Objective-C, which crosses the
    /// boundary as the bridged collection.
    public static func hostLetters(in links: [URL]) -> Int32 {
        return Int32(links.reduce(0) { $0 + ($1.host?.count ?? 0) }) * baseValue
    }
}

public final class PextScaledClass: PextScaledSource {
    public static var baseValue: Int32 { 10 }
    public let tag: Int32
    public init(tag: Int32) { self.tag = tag }
}

public struct PextScaledStruct: PextScaledSource {
    public static var baseValue: Int32 { 20 }
    public let tag: Int32
    public init(tag: Int32) { self.tag = tag }
}

// MARK: 2. `where Self == X` extensions

/// A style protocol with one preset per concrete style, declared in `Self == X` extensions so
/// each preset is reachable only from the style it names.
public protocol PextStyle {
    var weight: Int32 { get }
}

public final class PextBoldStyle: PextStyle {
    public let weight: Int32
    public init(weight: Int32) { self.weight = weight }
}

public struct PextPlainStyle: PextStyle {
    public let weight: Int32
    public init(weight: Int32) { self.weight = weight }
}

extension PextStyle where Self == PextBoldStyle {
    /// Preset of the class style.
    public static var bold: PextBoldStyle { PextBoldStyle(weight: 700) }

    /// Parameterised preset of the class style.
    public static func bold(offset: Int32) -> PextBoldStyle { PextBoldStyle(weight: 700 + offset) }

    /// Instance member that only the class style carries.
    public var boldness: Int32 { weight / 100 }
}

extension PextStyle where Self == PextPlainStyle {
    /// Preset of the struct style.
    public static var plain: PextPlainStyle { PextPlainStyle(weight: 400) }
}

// MARK: 3. Settable extension properties

/// A protocol with one stored-backed requirement and a settable extension property derived from it.
public protocol PextLevelHolder {
    var pextLevel: Int32 { get set }
}

extension PextLevelHolder {
    /// Settable computed property: reading doubles `pextLevel`, writing halves into it.
    public var doubledLevel: Int32 {
        get { pextLevel * 2 }
        set { pextLevel = newValue / 2 }
    }
}

public final class PextLevelClass: PextLevelHolder {
    public var pextLevel: Int32
    public init(pextLevel: Int32) { self.pextLevel = pextLevel }
}

public struct PextLevelStruct: PextLevelHolder {
    public var pextLevel: Int32
    public init(pextLevel: Int32) { self.pextLevel = pextLevel }
}

/// A settable extension property whose conformer declares a read-only property of the same name:
/// reading goes to the conformer's own, assigning to the extension's setter.
public protocol PextReadoutHolder {
    var raw: Int32 { get set }
}

extension PextReadoutHolder {
    public var readout: Int32 {
        get { raw }
        set { raw = newValue * 10 }
    }
}

public struct PextReadoutStruct: PextReadoutHolder {
    public var raw: Int32
    public init(raw: Int32) { self.raw = raw }
    /// Shadows the extension's getter only.
    public var readout: Int32 { raw + 1 }
}

/// A settable extension property whose getter is `mutating`: every read advances the receiver.
public protocol PextTicking {
    var ticks: Int32 { get set }
}

extension PextTicking {
    public var nextTick: Int32 {
        mutating get {
            ticks += 1
            return ticks
        }
        set { ticks = newValue }
    }
}

public struct PextTickStruct: PextTicking {
    public var ticks: Int32
    public init(ticks: Int32) { self.ticks = ticks }
}

public final class PextTickClass: PextTicking {
    public var ticks: Int32
    public init(ticks: Int32) { self.ticks = ticks }
}

/// A class-bound protocol, whose extension setter is nonmutating.
public protocol PextClassBoundCounter: AnyObject {
    var count: Int32 { get set }
}

extension PextClassBoundCounter {
    public var countPlusOne: Int32 {
        get { count + 1 }
        set { count = newValue - 1 }
    }
}

public final class PextCounterClass: PextClassBoundCounter {
    public var count: Int32
    public init(count: Int32) { self.count = count }
}

// MARK: 4. Associated-type references

/// A protocol with an associated element type and extension members spelled with `Self.Element`.
public protocol PextContainer {
    associatedtype Element
    var size: Int32 { get }
    func element(at index: Int32) -> Element
}

extension PextContainer {
    /// Takes and returns the associated type.
    public func firstOr(_ fallback: Element) -> Element {
        return size > 0 ? element(at: 0) : fallback
    }

    /// Read-only property of the associated type.
    public var lastElement: Element {
        return element(at: size - 1)
    }
}

/// Class conformer whose element is a primitive.
public final class PextIntBag: PextContainer {
    public typealias Element = Int32
    private let values: [Int32]
    public init(first: Int32, second: Int32) { values = [first, second] }
    public init() { values = [] }
    public var size: Int32 { Int32(values.count) }
    public func element(at index: Int32) -> Int32 { values[Int(index)] }
}

/// Struct conformer whose element is a different primitive.
public struct PextDoubleBag: PextContainer {
    public typealias Element = Double
    private let values: [Double]
    public init(first: Double, second: Double) { values = [first, second] }
    public var size: Int32 { Int32(values.count) }
    public func element(at index: Int32) -> Double { values[Int(index)] }
}

/// A class element, so the substituted type is a reference.
public final class PextNode {
    public let id: Int32
    public init(id: Int32) { self.id = id }
}

/// An extension property of a class type whose conformer declares a property of the same name and
/// another type: reading the extension's must not reach the conformer's.
public protocol PextBadged {
    var badgeSeed: Int32 { get }
}

extension PextBadged {
    public var badge: PextNode { PextNode(id: badgeSeed * 2) }
}

/// Class conformer whose element is a class.
public final class PextNodeBag: PextContainer {
    public typealias Element = PextNode
    private let nodes: [PextNode]
    public init(first: PextNode, second: PextNode) { nodes = [first, second] }
    public var size: Int32 { Int32(nodes.count) }
    public func element(at index: Int32) -> PextNode { nodes[Int(index)] }
}

public final class PextBadgeHolder: PextBadged {
    public let badgeSeed: Int32
    public init(badgeSeed: Int32) { self.badgeSeed = badgeSeed }
    /// The conformer's own `badge`, of another type than the extension's.
    public var badge: String { "badge-\(badgeSeed)" }
}

// MARK: 4. `where Self == X` statics of an open class, with non-literal defaults

/// A preset whose factory's defaults are static members of the conformer. A default that is not a
/// literal is filled in by a Swift shim, which must call the factory on the conformer type: inside
/// an extension of a non-final class, `Self` is the dynamic subclass type, which does not satisfy
/// `where Self == PresetShaper`, and the shim (with every member that needs it) failed to compile.
public protocol PresetShaping {
    var budget: Int32 { get }
}

open class PresetShaper: PresetShaping {
    public static let defaultLimit: Int32 = 3
    public static let defaultScale: Int32 = 10

    public let budget: Int32
    public init(budget: Int32) { self.budget = budget }
}

extension PresetShaping where Self == PresetShaper {
    /// The default preset.
    public static var preset: PresetShaper { PresetShaper(budget: PresetShaper.defaultLimit * PresetShaper.defaultScale) }

    /// A preset of `limit * scale`.
    public static func preset(limit: Int32 = PresetShaper.defaultLimit,
                              scale: Int32 = PresetShaper.defaultScale) -> PresetShaper {
        PresetShaper(budget: limit * scale)
    }
}
