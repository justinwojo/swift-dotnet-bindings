// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - A child of a protocol C# cannot implement reads Swift-vended values like its parent
//
// `InheritedFactoryBase` carries a static requirement and `InheritedInitBase` an initializer
// requirement, so the reverse carrier can witness neither and C# can implement neither: each gets a
// forward-only proxy that reads values Swift hands out. A child protocol inherits that requirement.
// Before the fix only the declaring protocol was recognised as forward-only, so the child's proxy
// was suppressed and every `any Child` Swift returned became an SB0006 stub.

public protocol InheritedFactoryBase {
    var baseValue: Int32 { get }
    static func makeDefault() -> Self
}

public protocol InheritedFactoryChild: InheritedFactoryBase {
    var childValue: Int32 { get }
    func combined(_ extra: Int32) -> Int32
}

/// Two levels down, with nothing type-level of its own.
public protocol InheritedFactoryGrandchild: InheritedFactoryChild {
    var label: String { get }
}

public protocol InheritedInitBase {
    init(seed: Int32)
    var seed: Int32 { get }
}

public protocol InheritedInitChild: InheritedInitBase {
    func doubled() -> Int32
}

/// The parent has nothing to read at all, only a factory; the child adds what there is to read.
public protocol TypeOnlyFactoryBase {
    static func make() -> Self
}

public protocol TypeOnlyFactoryChild: TypeOnlyFactoryBase {
    var reading: Int32 { get }
}

public struct InheritedFactoryValue: InheritedFactoryGrandchild, InheritedInitChild, TypeOnlyFactoryChild {
    public let baseValue: Int32
    public let childValue: Int32
    public let seed: Int32

    public init(baseValue: Int32, childValue: Int32) {
        self.baseValue = baseValue
        self.childValue = childValue
        self.seed = baseValue
    }

    public init(seed: Int32) {
        self.init(baseValue: seed, childValue: seed)
    }

    public static func makeDefault() -> InheritedFactoryValue { InheritedFactoryValue(baseValue: 1, childValue: 2) }
    public static func make() -> InheritedFactoryValue { makeDefault() }

    public func combined(_ extra: Int32) -> Int32 { baseValue * 100 + childValue * 10 + extra }
    public var label: String { "value \(baseValue)/\(childValue)" }
    public func doubled() -> Int32 { seed * 2 }
    public var reading: Int32 { baseValue + childValue }
}

public func makeInheritedFactoryChild(_ base: Int32, _ child: Int32) -> any InheritedFactoryChild {
    InheritedFactoryValue(baseValue: base, childValue: child)
}

public func makeInheritedFactoryGrandchild(_ base: Int32, _ child: Int32) -> any InheritedFactoryGrandchild {
    InheritedFactoryValue(baseValue: base, childValue: child)
}

public func makeInheritedInitChild(_ seed: Int32) -> any InheritedInitChild {
    InheritedFactoryValue(seed: seed)
}

public func makeTypeOnlyFactoryChild(_ base: Int32, _ child: Int32) -> any TypeOnlyFactoryChild {
    InheritedFactoryValue(baseValue: base, childValue: child)
}

/// Hands a Swift-vended value back to Swift: the forward-only proxy passes its own existential.
public func readInheritedFactoryChild(_ value: any InheritedFactoryChild) -> Int32 {
    value.combined(3)
}

// MARK: - A defaulted delegate a C# conformer cannot satisfy, on a top-level and a nested protocol
//
// `ForwardOnlyTracker` and `ForwardOnlyTrackerHost.Tracker` both carry an initializer requirement, so
// a C# conformer cannot reach Swift and every member taking one is marked SB0008. The marker belongs
// to that parameter: the overload that leaves the defaulted tracker out never touches it and must be
// unmarked, for the nested protocol exactly as for the top-level one.

public protocol ForwardOnlyTracker {
    init()
    var tag: Int32 { get }
}

public struct SwiftForwardOnlyTracker: ForwardOnlyTracker, ForwardOnlyTrackerHost.Tracker {
    public init() { tag = 7 }
    public let tag: Int32
}

public final class ForwardOnlyTopTrackerHost {
    public let name: String
    public let tracker: (any ForwardOnlyTracker)?

    public init(name: String, tracker: (any ForwardOnlyTracker)? = nil) {
        self.name = name
        self.tracker = tracker
    }

    public func run(_ value: Int32, tracker: (any ForwardOnlyTracker)? = nil) async -> Int32 {
        value + (tracker?.tag ?? 0)
    }

    public func measure(_ value: Int32, tracker: (any ForwardOnlyTracker)? = nil) -> Int32 {
        value + (tracker?.tag ?? 0)
    }
}

public final class ForwardOnlyTrackerHost {
    public protocol Tracker {
        init()
        var tag: Int32 { get }
    }

    public let name: String
    public let tracker: (any ForwardOnlyTrackerHost.Tracker)?

    public init(name: String, tracker: (any ForwardOnlyTrackerHost.Tracker)? = nil) {
        self.name = name
        self.tracker = tracker
    }

    public func run(_ value: Int32, tracker: (any ForwardOnlyTrackerHost.Tracker)? = nil) async -> Int32 {
        value + (tracker?.tag ?? 0)
    }

    public func measure(_ value: Int32, tracker: (any ForwardOnlyTrackerHost.Tracker)? = nil) -> Int32 {
        value + (tracker?.tag ?? 0)
    }
}

public func makeSwiftForwardOnlyTracker() -> any ForwardOnlyTracker { SwiftForwardOnlyTracker() }
public func makeSwiftNestedForwardOnlyTracker() -> any ForwardOnlyTrackerHost.Tracker { SwiftForwardOnlyTracker() }

// MARK: - Protocols whose names differ only by case
//
// Swift tells `CaseNamedProbe` and `caseNamedProbe` apart. The carrier's vtable globals are named
// from the protocol's name with its first letter lowered, so both protocols named the same global
// and the wrapper failed to compile.

public protocol CaseNamedProbe {
    func upperValue() -> Int32
}

// swiftlint:disable:next type_name
public protocol caseNamedProbe {
    func lowerValue() -> Int32
}

public func readCaseNamedProbe(_ probe: any CaseNamedProbe) -> Int32 { probe.upperValue() }
public func readLowerCaseNamedProbe(_ probe: any caseNamedProbe) -> Int32 { probe.lowerValue() }

// MARK: - A renamed subclass overload beside an inherited property of its new name
//
// `scale(times:)` under an inherited `scale(by:)` is named by its label, `ScaleTimes`. The base
// class also has a `scaleTimes` property, which the C# property `ScaleTimes` projects, so the renamed
// method hid it: a read of `ScaleTimes` on the subclass named the method group.

open class RenamedOverloadPropertyBase {
    public init() {}
    public var scaleTimes: Int32 { 41 }
    open func scale(by factor: Int32) -> Int32 { factor * 10 }
}

public final class RenamedOverloadPropertyChild: RenamedOverloadPropertyBase {
    public func scale(times count: Int32) -> Int32 { count * 2 }
}
