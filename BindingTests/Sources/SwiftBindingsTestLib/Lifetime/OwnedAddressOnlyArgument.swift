// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// Consumed address-only struct arguments.
//
// A non-frozen struct crosses a library-evolution boundary indirectly, and a struct holding a
// `weak` reference is address-only even when frozen. When the callee consumes such an argument
// (`@in`: an initializer's value, a setter's new value, an explicit `consuming` parameter) it owns
// the memory it is handed: it may destroy it, move out of it, or mutate it in place. The caller
// therefore has to hand over memory it no longer needs — a copy — and keep its own value intact.
//
// A weak field makes a wrong hand-over observable without any optimisation: destroying or moving
// a weak reference clears the slot it lived in, so a callee that was handed the caller's own
// buffer leaves the caller's value reading nil. An Objective-C referent goes through the
// Objective-C weak table, which also registers the slot's address, so its copy, move and destroy
// are not bitwise and a copy freed without its destroy leaves a stale table entry behind.
//
// The targets are kept alive on the Swift side until a test releases them, so a nil read is the
// slot, never the referent.

/// A native Swift referent.
public final class OwnedWeakNativeTarget {
    public let id: Int32
    init(_ id: Int32) { self.id = id }
}

/// An Objective-C referent: weak references to it go through the Objective-C weak table.
public final class OwnedWeakObjCTarget: NSObject {
    public let id: Int32
    init(_ id: Int32) { self.id = id }
}

private nonisolated(unsafe) var ownedWeakNativeTargets: [OwnedWeakNativeTarget] = []
private nonisolated(unsafe) var ownedWeakObjCTargets: [OwnedWeakObjCTarget] = []

/// Drops the Swift-side owners of every target, so weak slots that still name one clear.
public func releaseOwnedWeakTargets() {
    ownedWeakNativeTargets.removeAll()
    ownedWeakObjCTargets.removeAll()
}

/// Non-frozen and address-only, with a weak field to a native referent.
public struct OwnedWeakNativeValue {
    private weak var target: OwnedWeakNativeTarget?
    public var number: Int32

    public init(targetId: Int32, number: Int32) {
        let target = OwnedWeakNativeTarget(targetId)
        ownedWeakNativeTargets.append(target)
        self.target = target
        self.number = number
    }

    /// The referent's id, or -1 when the weak slot reads nil.
    public var targetId: Int32 { target?.id ?? -1 }
}

/// Non-frozen and address-only, with a weak field to an Objective-C referent.
public struct OwnedWeakObjCValue {
    private weak var target: OwnedWeakObjCTarget?
    public var number: Int32

    public init(targetId: Int32, number: Int32) {
        let target = OwnedWeakObjCTarget(targetId)
        ownedWeakObjCTargets.append(target)
        self.target = target
        self.number = number
    }

    /// The referent's id, or -1 when the weak slot reads nil.
    public var targetId: Int32 { target?.id ?? -1 }
}

/// Frozen, but address-only all the same: the weak field is what makes it so.
@frozen
public struct OwnedWeakFrozenValue {
    public weak var target: OwnedWeakNativeTarget?
    public var number: Int32

    public init(targetId: Int32, number: Int32) {
        let target = OwnedWeakNativeTarget(targetId)
        ownedWeakNativeTargets.append(target)
        self.target = target
        self.number = number
    }

    /// A value whose weak slot starts out nil.
    public init(number: Int32) {
        self.target = nil
        self.number = number
    }

    /// The referent's id, or -1 when the weak slot reads nil.
    public var targetId: Int32 { target?.id ?? -1 }
}

/// A class whose initializer and stored-property setters consume the values.
public final class OwnedWeakValueHolder {
    public var native: OwnedWeakNativeValue
    public var objc: OwnedWeakObjCValue
    public var frozen: OwnedWeakFrozenValue

    public init(native: OwnedWeakNativeValue, objc: OwnedWeakObjCValue) {
        self.native = native
        self.objc = objc
        self.frozen = OwnedWeakFrozenValue(number: 0)
    }

    public var storedNativeTargetId: Int32 { native.targetId }
    public var storedObjCTargetId: Int32 { objc.targetId }
    public var storedFrozenTargetId: Int32 { frozen.targetId }
}

/// A class whose initializer mutates the consumed value before storing it.
public final class OwnedMutatingValueHolder {
    public let value: OwnedWeakNativeValue

    public init(_ value: consuming OwnedWeakNativeValue) {
        value.number += 100
        self.value = value
    }

    public var storedNumber: Int32 { value.number }
    public var storedTargetId: Int32 { value.targetId }
}

/// A non-frozen struct whose initializer consumes the value.
public struct OwnedWeakValueBox {
    private var value: OwnedWeakObjCValue

    public init(value: OwnedWeakObjCValue) {
        self.value = value
    }

    public var storedTargetId: Int32 { value.targetId }
}

/// Explicit `consuming` parameters on ordinary functions.
public enum OwnedWeakValueSink {
    @inline(never)
    public static func consume(_ value: consuming OwnedWeakNativeValue) -> Int32 {
        value.targetId
    }

    @inline(never)
    public static func consumeObjC(_ value: consuming OwnedWeakObjCValue) -> Int32 {
        value.targetId
    }

    @inline(never)
    public static func consumeAndMutate(_ value: consuming OwnedWeakNativeValue) -> Int32 {
        value.number += 100
        return value.number
    }

    @inline(never)
    public static func consumeFrozen(_ value: consuming OwnedWeakFrozenValue) -> Int32 {
        value.targetId
    }
}
