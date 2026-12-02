// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// MARK: - Parameters named like the wrapper's receiver binding
//
// A generated Swift wrapper rebuilds the receiver from its raw pointer into a local (`obj` on the
// ordinary member lanes, `__sbwSelf` on the protocol-extension lane) and then forwards the
// arguments by their Swift names. A parameter spelled like that local is shadowed by it: when the
// types differ the wrapper fails to compile and the member is withdrawn, and when they agree the
// receiver is silently passed for the argument. Each member below answers a value that differs
// between the two readings.

/// A value type whose methods take another of its kind under the receiver's local name.
public struct ObjNamedPoint {
    public let x: Int32
    public init(x: Int32) { self.x = x }

    /// The argument's coordinate minus the receiver's: zero if the receiver is passed for `obj`.
    public func offset(obj: ObjNamedPoint) -> Int32 { obj.x - x }

    /// The same through a subscript.
    public subscript(obj: ObjNamedPoint) -> Int32 { obj.x - x }

    /// Throwing, so the call goes through a wrapper that rebuilds the receiver.
    public func checkedOffset(obj: ObjNamedPoint) throws -> Int32 { obj.x - x }

    /// A String argument under the receiver's local name.
    public func labeled(obj: String) -> String { "\(obj):\(x)" }
}

/// A class whose methods take another of its kind under the receiver's local name.
public final class ObjNamedCounter {
    public var count: Int32
    public init(count: Int32) { self.count = count }

    /// The argument's count minus the receiver's: zero if the receiver is passed for `obj`.
    public func offset(obj: ObjNamedCounter) -> Int32 { obj.count - count }

    /// The same through a subscript.
    public subscript(obj: ObjNamedCounter) -> Int32 { obj.count - count }

    /// Throwing, so the call goes through a wrapper that rebuilds the receiver.
    public func checkedOffset(obj: ObjNamedCounter) throws -> Int32 { obj.count - count }

    /// A String argument under the receiver's local name.
    public func labeled(obj: String) -> String { "\(obj):\(count)" }
}

/// A protocol whose extension members take parameters named like either receiver local.
public protocol ObjNamedScaled {
    var factor: Int32 { get }
}

extension ObjNamedScaled {
    /// `factor * obj`.
    public func scaled(obj: Int32) -> Int32 { factor * obj }

    /// `factor * 100 + __sbwSelf`.
    public func blended(__sbwSelf: Int32) -> Int32 { factor * 100 + __sbwSelf }
}

public struct ObjNamedScaledBox: ObjNamedScaled {
    public let factor: Int32
    public init(factor: Int32) { self.factor = factor }
}
