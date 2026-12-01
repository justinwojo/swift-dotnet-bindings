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
}

/// Bound subclass.
open class SubtypeCircle: SubtypeShape {
    public let radius: Int32

    public init(radius: Int32) {
        self.radius = radius
        super.init(name: "circle")
    }

    override open func kind() -> String { "circle" }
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
