// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

/// A class-bound protocol. Its existential is two words, the instance and one witness table, which
/// Swift passes to a closure and takes back from one in two registers.
public protocol DirectLaneBadge: AnyObject {
    func code() -> Int32
}

public final class DirectLaneSwiftBadge: DirectLaneBadge {
    private let value: Int32
    public init(code: Int32) { value = code }
    public func code() -> Int32 { value }
}

/// Closures that take or return a class-bound existential.
///
/// The `@convention(c)` adapter carries the plain argument (the first closure initializer and the
/// method), handing the pair over behind a pointer of its own. The Optional argument and the
/// existential result reach the direct Swift-convention callback instead, which has no carrier for
/// the pair: it declares the five-word opaque container, which it receives and returns by address.
/// Those two initializers are refused.
public class DirectLaneBadgeHost {
    public let deliveredCode: Int32

    public init() { deliveredCode = 0 }

    public init(badgeCode: Int32, completion: @escaping (any DirectLaneBadge, [Double]) -> Void) {
        deliveredCode = badgeCode
        completion(DirectLaneSwiftBadge(code: badgeCode), [1.5])
    }

    public init(optionalBadgeCode: Int32, completion: @escaping ((any DirectLaneBadge)?, [Double]) -> Void) {
        deliveredCode = optionalBadgeCode
        completion(optionalBadgeCode == 0 ? nil : DirectLaneSwiftBadge(code: optionalBadgeCode), [1.5])
    }

    public init(makeBadge: @escaping ([Double]) -> any DirectLaneBadge) {
        deliveredCode = makeBadge([1.5]).code()
    }

    /// The adapter lane: the same class-bound argument handed to a method's closure.
    public func deliver(badgeCode: Int32, to completion: @escaping (any DirectLaneBadge) -> Void) {
        completion(DirectLaneSwiftBadge(code: badgeCode))
    }
}

/// A failable initializer on a resilient struct with the same class-bound closure argument. The
/// constructor wrapper carries an initializer of this shape when it takes a closure, so the callback
/// is the `@convention(c)` adapter's and the member is bound.
public struct DirectLaneBadgeSlip {
    public let code: Int32

    public init?(badgeCode: Int32, completion: @escaping (any DirectLaneBadge) -> Void) {
        if badgeCode < 0 { return nil }
        code = badgeCode
        completion(DirectLaneSwiftBadge(code: badgeCode))
    }
}

/// An initializer with a collection parameter and an optional closure of a shape neither the
/// `@convention(c)` adapter nor the direct callback carries. The binding strips the closure and has
/// the wrapper pass nil for it, so the initializer stays bound without it.
public class DirectLaneBadgeSink {
    public let count: Int
    public let notified: Bool

    public init(values: [Double], onBadge: (((any DirectLaneBadge)?) -> Void)? = nil) {
        count = values.count
        notified = onBadge != nil
        onBadge?(nil)
    }

    /// A `Void` parameter ahead of the collection: the wrapper forwards `()` for it, and the
    /// arguments it passes nil between must stay in their own places.
    public init(marker: Void, values: [Double], scale: Int, onBadge: (((any DirectLaneBadge)?) -> Void)? = nil) {
        count = values.count * scale
        notified = onBadge != nil
        onBadge?(nil)
    }
}

/// A namespace for a nested frozen struct. C names the nested struct through the wrapper's pointer
/// carrier, so it does not keep an initializer off the constructor wrapper.
public struct DirectLaneBadgeFrame {
    @frozen
    public struct Origin {
        public var x: Int32
        public var y: Int32

        public init(x: Int32, y: Int32) {
            self.x = x
            self.y = y
        }
    }
}

/// Initializers whose sibling parameter the constructor wrapper carries through a pointer of its own
/// (a nested frozen struct, a borrowed non-copyable value). The `@convention(c)` adapter carries
/// their class-bound closure argument, so both are bound.
public class DirectLaneBadgeFramed {
    public let total: Int32

    public init(origin: DirectLaneBadgeFrame.Origin, completion: @escaping (any DirectLaneBadge) -> Void) {
        total = origin.x + origin.y
        completion(DirectLaneSwiftBadge(code: total))
    }

    public init(resource: borrowing UniqueResource, completion: @escaping (any DirectLaneBadge) -> Void) {
        total = resource.inspect()
        completion(DirectLaneSwiftBadge(code: total))
    }

    // A `#line` parameter: the constructor wrapper leaves it to Swift's default and still carries
    // the closure on the `@convention(c)` adapter.
    public init(anchor: DirectLaneBadgeFrame.Origin, completion: @escaping (any DirectLaneBadge) -> Void, line: UInt = #line) {
        total = anchor.x * anchor.y
        completion(DirectLaneSwiftBadge(code: total))
    }
}
