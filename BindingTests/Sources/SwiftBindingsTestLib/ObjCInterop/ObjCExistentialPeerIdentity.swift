// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Object identity of an @objc protocol existential handed back to C#
//
// An `@objc` protocol existential is one Objective-C object pointer. When that object is an
// NSObject subclass the managed side already holds a peer for (a C#-constructed
// `ObjCShapeThing`, or the sender of a delegate callback), reading the existential must give
// back that same peer, so `sender is ObjCShapeThing` and reference equality hold. The generator
// used to wrap every such pointer in a fresh protocol proxy instead, so a delegate could never
// recognise the object that called it.

/// An `@objc` observer protocol. A C# class implements it and Swift calls back into it with
/// the `@objc` existential argument.
@objc public protocol ObjCShapeObserver: AnyObject {
    @objc func observe(shape: any ObjCClassBoundShape)
}

/// Calls the `@objc` observer back with `shape`.
public func notifyObjCShapeObserver(_ observer: any ObjCShapeObserver, shape: any ObjCClassBoundShape) {
    observer.observe(shape: shape)
}

/// Delivers `shape` to a pure-Swift receiver protocol implemented in C#.
public func deliverObjCShapeToReceiver(_ receiver: any ObjCShapeReceiver, shape: any ObjCClassBoundShape) {
    receiver.didReceive(shape: shape)
}

/// Hands the `@objc` existential straight back through a forward return.
public func passThroughObjCShape(_ shape: any ObjCClassBoundShape) -> any ObjCClassBoundShape {
    return shape
}

// MARK: - Optional @objc existential through reverse and witness dispatch
//
// An optional `@objc` protocol existential is a nullable object pointer. A pure-Swift protocol
// requirement taking one is implemented in C# (Swift calls in) and in Swift (C# calls through the
// witness table), and a Swift conformer's requirement returning one is read by C#.

/// Receiver protocol with optional `@objc` existential positions.
public protocol ObjCShapeOptionalReceiver: AnyObject {
    /// Swift → C#: a borrowed optional argument; answers its tag, or -1 when nil.
    func didReceiveOptional(shape: (any ObjCClassBoundShape)?) -> Int32
    /// Read by C# from a Swift conformer.
    var lastShape: (any ObjCClassBoundShape)? { get }
}

/// Calls `receiver.didReceiveOptional(shape:)`.
public func deliverOptionalObjCShape(_ receiver: any ObjCShapeOptionalReceiver, shape: (any ObjCClassBoundShape)?) -> Int32 {
    return receiver.didReceiveOptional(shape: shape)
}

/// A Swift conformer: remembers the last shape it received.
public final class SwiftObjCShapeOptionalReceiver: ObjCShapeOptionalReceiver {
    public private(set) var lastShape: (any ObjCClassBoundShape)?

    public init() {}

    public func didReceiveOptional(shape: (any ObjCClassBoundShape)?) -> Int32 {
        lastShape = shape
        return shape?.tag ?? -1
    }
}

/// Vends the Swift conformer as the protocol existential.
public func makeSwiftObjCShapeOptionalReceiver() -> any ObjCShapeOptionalReceiver {
    return SwiftObjCShapeOptionalReceiver()
}
