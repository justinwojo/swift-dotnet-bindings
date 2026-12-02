// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Dynamic subtype of a class-typed return or callback argument
//
// Every member below is declared with the base class, while the instance behind it is often a
// subclass. The binding must hand C# the most-derived bound wrapper (`is SubtypeCircle` holds),
// fall back to the nearest bound ancestor for a subclass the binding never saw, and hand back the
// caller's own managed object when that object is what Swift returns.

/// Root of a pure-Swift hierarchy.
open class SubtypeShape {
    public let name: String

    public init(name: String) {
        self.name = name
    }

    open func kind() -> String { "shape" }

    /// `public`, not `open`: only this module may override it, and `SubtypeCircle` does.
    public func summary() -> String { "shape:\(name)" }

    /// `public` and overridden nowhere.
    public func plainTag() -> String { "plain-tag" }

    /// `open` property, overridden by `SubtypeSquare`.
    open var corners: Int32 { 0 }

    /// `public` property, overridden in this module by `SubtypeSquare`.
    public var detail: String { "shape-detail" }

    /// `public` property overridden nowhere.
    public var plainDetail: String { "plain-detail" }
}

/// Bound subclass.
open class SubtypeCircle: SubtypeShape {
    public let radius: Int32

    public init(radius: Int32) {
        self.radius = radius
        super.init(name: "circle")
    }

    override open func kind() -> String { "circle" }

    override public func summary() -> String { "circle:\(radius)" }
}

/// Bound third level.
public final class SubtypeUnitCircle: SubtypeCircle {
    public init() {
        super.init(radius: 1)
    }

    override public func kind() -> String { "unit-circle" }
}

/// Bound sibling of `SubtypeCircle`.
public final class SubtypeSquare: SubtypeShape {
    public let side: Int32

    public init(side: Int32) {
        self.side = side
        super.init(name: "square")
    }

    override public func kind() -> String { "square" }

    override public var corners: Int32 { 4 }

    override public var detail: String { "square-detail:\(side)" }
}

/// Subclass with no binding: the nearest bound ancestor is `SubtypeCircle`.
final class SubtypeHiddenCircle: SubtypeCircle {
    init() {
        super.init(radius: 7)
    }

    override func kind() -> String { "hidden-circle" }
}

/// Callback-argument shape: Swift hands the shape it holds to a C# conformer.
public protocol SubtypeShapeObserver: AnyObject {
    func observe(_ shape: SubtypeShape) -> String
}

/// Holds a base-typed shape and returns it through every class-return path.
public final class SubtypeShapeBox {
    public var current: SubtypeShape
    public var maybe: SubtypeShape?

    public init(current: SubtypeShape) {
        self.current = current
        self.maybe = nil
    }

    /// Hands the argument straight back.
    public func echo(_ shape: SubtypeShape) -> SubtypeShape { shape }

    /// Hands the argument straight back through an optional.
    public func echoOptional(_ shape: SubtypeShape?) -> SubtypeShape? { shape }

    /// Passes the held shape to a closure.
    public func visit(_ body: (SubtypeShape) -> String) -> String { body(current) }

    /// Passes the held shape, unretained, to a handler that also receives a continuation.
    public func visitNested(_ handler: (SubtypeShape, @escaping () -> Void) -> Void) { handler(current, {}) }

    /// Passes the held shape to a protocol conformer.
    public func notify(_ observer: SubtypeShapeObserver) -> String { observer.observe(current) }

    /// The held shape and a fresh square, as a base-typed array.
    public func all() -> [SubtypeShape] { [current, SubtypeSquare(side: 3)] }
}

/// Factories whose declared return type is the root.
public enum SubtypeShapeFactory {
    public static func makeCircle(radius: Int32) -> SubtypeShape { SubtypeCircle(radius: radius) }
    public static func makeUnitCircle() -> SubtypeShape { SubtypeUnitCircle() }
    public static func makeSquare(side: Int32) -> SubtypeShape { SubtypeSquare(side: side) }
    public static func makeHidden() -> SubtypeShape { SubtypeHiddenCircle() }
    public static func makePlain() -> SubtypeShape { SubtypeShape(name: "plain") }
    public static func makeUnitCircleAsCircle() -> SubtypeCircle { SubtypeUnitCircle() }
    public static func makeMaybe(_ present: Bool) -> SubtypeShape? { present ? SubtypeSquare(side: 2) : nil }
}

// MARK: - Public (non-open) hierarchy

/// A `public` class: no code outside this module can subclass it, but this module does.
public class SubtypeToken {
    public init() {}

    /// Overridden by `SubtypeSpecialToken`.
    public func value() -> Int32 { 1 }

    /// Overridden nowhere.
    public func constant() -> Int32 { 7 }
}

/// Same-module subclass of a public class.
public final class SubtypeSpecialToken: SubtypeToken {
    public override init() { super.init() }

    override public func value() -> Int32 { 2 }
}

/// Returns tokens through the base type.
public enum SubtypeTokenFactory {
    public static func makeSpecial() -> SubtypeToken { SubtypeSpecialToken() }
    public static func makePlain() -> SubtypeToken { SubtypeToken() }
}

// MARK: - C# name collisions along an override chain
//
// A middle class declares a member whose Swift name differs from the root's while its C# projection
// does not, and a leaf overrides the root's member in Swift. C# binds an `override` to the nearest
// member of that C# name, which is the middle class's, a different Swift member: the leaf's member
// must hide it rather than override it, and every call must still reach the Swift member its
// receiver's static type names.

/// Root of the chain.
open class SubtypeNameRoot {
    public init() {}

    /// Overridden by `SubtypeNameLeaf`; projects as `Label(int)`.
    open func label(_ n: Int32) -> String { "root-label:\(n)" }

    /// Overridden by `SubtypeNameLeaf`; projects as `Color`.
    open var color: String { "root-color" }

    /// Overridden by `SubtypeNameLeaf`; projects as `GetKind()`.
    open func kind() -> String { "root-kind" }

    /// `public`, overridden by `SubtypeNameLeaf`; projects as `Weight(int)`.
    public func weight(_ n: Int32) -> Int32 { n }

    /// Overridden by `SubtypeNameLeaf`; projects as `Mark(int)`, dropping its label.
    open func mark(for n: Int32) -> String { "root-mark-for:\(n)" }

    /// Overridden by `SubtypeNameLeaf`; projects as `Route(SubtypeNameRoot)`.
    open func route(_ other: SubtypeNameRoot) -> String { "root-route" }
}

/// Middle of the chain: each member takes the C# name of a root member it does not override.
open class SubtypeNameMiddle: SubtypeNameRoot {
    public override init() { super.init() }

    /// A different Swift method that also projects as `Label(int)`.
    open func Label(_ n: Int32) -> String { "middle-Label:\(n)" }

    /// A different Swift property that also projects as `Color`.
    public var Color: String { "middle-Color" }

    /// A property that projects as `GetKind`, the name the root's `kind()` method takes.
    public var getKind: String { "middle-getKind" }

    /// A different `public` Swift method that also projects as `Weight(int)`.
    public func Weight(_ n: Int32) -> Int32 { n * 10 }

    /// The same Swift base name and parameter types as the root's `mark(for:)` under another label:
    /// an overload beside it, named apart as `MarkAt(int)` so the inherited `Mark(int)` stays reachable.
    public func mark(at n: Int32) -> String { "middle-mark-at:\(n)" }

    /// A different Swift method whose optional class parameter projects as `SubtypeNameRoot?`, which
    /// C# reads as the same signature as the root's `Route(SubtypeNameRoot)`.
    public func Route(_ other: SubtypeNameRoot?) -> String { "middle-Route" }
}

/// Leaf: overrides the root's members, never the middle's.
public final class SubtypeNameLeaf: SubtypeNameMiddle {
    public override init() { super.init() }

    override public func label(_ n: Int32) -> String { "leaf-label:\(n)" }

    override public var color: String { "leaf-color" }

    override public func kind() -> String { "leaf-kind" }

    override public func weight(_ n: Int32) -> Int32 { n + 1 }

    override public func mark(for n: Int32) -> String { "leaf-mark-for:\(n)" }

    override public func route(_ other: SubtypeNameRoot) -> String { "leaf-route" }
}

/// Returns a leaf through the root and middle types.
public enum SubtypeNameFactory {
    public static func makeLeafAsRoot() -> SubtypeNameRoot { SubtypeNameLeaf() }
    public static func makeLeafAsMiddle() -> SubtypeNameMiddle { SubtypeNameLeaf() }
    /// Calls each member through Swift's own dispatch on a root-typed reference.
    public static func describeAsRoot(_ value: SubtypeNameRoot) -> String {
        "\(value.label(1))|\(value.color)|\(value.kind())|\(value.weight(2))|\(value.mark(for: 3))"
    }
    /// Calls each member through Swift's own dispatch on a middle-typed reference.
    public static func describeAsMiddle(_ value: SubtypeNameMiddle) -> String {
        "\(value.Label(1))|\(value.Color)|\(value.getKind)|\(value.Weight(2))|\(value.mark(at: 3))"
    }
    /// Calls `route(_:)` through a root-typed reference and `Route(_:)` through a middle-typed one.
    public static func routeThroughRootAndMiddle(_ value: SubtypeNameMiddle) -> String {
        "\((value as SubtypeNameRoot).route(value))|\(value.Route(value))"
    }
}

// MARK: - NSObject-rooted hierarchy

/// Root of an NSObject-rooted hierarchy.
open class SubtypeNSAction: NSObject {
    public let label: String

    public init(label: String) {
        self.label = label
        super.init()
    }
}

/// Bound NSObject-rooted subclass.
public final class SubtypeNSMuteAction: SubtypeNSAction {
    public let muted: Bool

    public init(muted: Bool) {
        self.muted = muted
        super.init(label: "mute")
    }
}

/// Returns NSObject-rooted subclasses through the root type.
public enum SubtypeNSActionFactory {
    public static func makeMute(_ muted: Bool) -> SubtypeNSAction { SubtypeNSMuteAction(muted: muted) }
    public static func makePlain() -> SubtypeNSAction { SubtypeNSAction(label: "plain") }
    public static func echo(_ action: SubtypeNSAction) -> SubtypeNSAction { action }
    public static func perform(_ action: SubtypeNSAction, _ body: (SubtypeNSAction) -> String) -> String { body(action) }
    /// Hands the closure an instance created on the Swift side, so no managed peer exists yet.
    public static func performOnFresh(_ body: (SubtypeNSAction) -> String) -> String { body(SubtypeNSMuteAction(muted: true)) }
}
