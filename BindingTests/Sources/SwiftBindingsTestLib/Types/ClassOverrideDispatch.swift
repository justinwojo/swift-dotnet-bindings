// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - C# overrides of open members, reached from Swift
//
// A C# subclass of a bound open class overrides an open member. Swift code that holds the instance
// through the base type, and calls the member through its own dynamic dispatch, must reach the C#
// override. A C# override that calls its base implementation must reach Swift's implementation
// exactly once, and that implementation's own calls to other open members must dispatch again.

/// An open class whose final template method reaches two open hooks through Swift's own dispatch.
/// Swift's implementation of the first hook calls the second.
open class OverrideHost {
    nonisolated(unsafe) private static var liveCount: Int32 = 0
    private static let lock = NSLock()

    /// Every step a Swift implementation takes, in order: "T" for the template, "S" for the base
    /// `transform`, "A" for the base `adjust`.
    public private(set) var swiftTrace: String = ""
    public let seed: Int32

    /// What `transform(1)` returned when an initializer called it, or 0.
    public private(set) var initialTransform: Int32 = 0

    public init(seed: Int32) {
        self.seed = seed
        OverrideHost.lock.lock(); OverrideHost.liveCount += 1; OverrideHost.lock.unlock()
    }

    /// An initializer that calls a hook on the instance under construction and, when asked, hands
    /// the instance to code that outlives the initializer before the caller gets it back.
    public init(seed: Int32, registering: Bool) {
        self.seed = seed
        OverrideHost.lock.lock(); OverrideHost.liveCount += 1; OverrideHost.lock.unlock()
        initialTransform = transform(1)
        swiftTrace = ""
        if registering { OverrideHost.register(self) }
    }

    deinit {
        OverrideHost.lock.lock(); OverrideHost.liveCount -= 1; OverrideHost.lock.unlock()
    }

    /// How many hosts, of any subclass, are alive.
    public static var live: Int32 {
        lock.lock(); defer { lock.unlock() }
        return liveCount
    }

    /// Not overridable. Reaches `transform` through Swift's dynamic dispatch.
    public final func runTemplate(_ x: Int32) -> Int32 {
        swiftTrace += "T"
        return transform(x) + seed
    }

    /// Swift's implementation doubles `adjust(x)`, reached through dynamic dispatch.
    open func transform(_ x: Int32) -> Int32 {
        swiftTrace += "S"
        return adjust(x) * 2
    }

    /// Swift's implementation adds 10.
    open func adjust(_ x: Int32) -> Int32 {
        swiftTrace += "A"
        return x + 10
    }

    public final func clearTrace() {
        swiftTrace = ""
    }
}

/// Calls hooks through a base-typed reference, the way a framework calls a hook on an object it was
/// handed, and holds one the way a framework stores a delegate-like object.
public final class OverrideHostDriver {
    public private(set) var stored: OverrideHost?

    public init() {}

    public static func run(_ host: OverrideHost, _ x: Int32) -> Int32 { host.runTemplate(x) }

    public static func callAdjust(_ host: OverrideHost, _ x: Int32) -> Int32 { host.adjust(x) }

    /// Calls the hook twice on a host only the caller's argument keeps alive.
    public static func callAdjustTwice(_ host: OverrideHost, _ x: Int32) -> Int32 { host.adjust(host.adjust(x)) }

    /// Keeps `host` for later calls from Swift alone.
    public func store(_ host: OverrideHost) { stored = host }

    /// Runs the template on the stored host, or returns -1 when nothing is stored.
    public func runStored(_ x: Int32) -> Int32 { stored?.runTemplate(x) ?? -1 }

    public func clear() { stored = nil }
}

// MARK: - Lifetime and hierarchy shapes around override dispatch

extension OverrideHost {
    nonisolated(unsafe) private static var registeredHost: OverrideHost?

    /// Runs the template on the host an initializer registered, or returns -1.
    public static func runRegistered(_ x: Int32) -> Int32 {
        lock.lock(); let host = registeredHost; lock.unlock()
        return host?.runTemplate(x) ?? -1
    }

    public static func clearRegistered() {
        lock.lock(); registeredHost = nil; lock.unlock()
    }

    fileprivate static func register(_ host: OverrideHost) {
        lock.lock(); registeredHost = host; lock.unlock()
    }

    /// A host of a subclass the library keeps to itself.
    public static func makeHidden(seed: Int32) -> OverrideHost {
        HiddenOverrideHost(seed: seed)
    }
}

/// A subclass C# never sees: the library hands it out typed as its base.
final class HiddenOverrideHost: OverrideHost {
    override func transform(_ x: Int32) -> Int32 { 500 + x }
}

/// A bound subclass that overrides one hook in Swift and adds a hook of its own.
open class OverrideHostChild: OverrideHost {
    /// Swift's implementation adds one to the base `adjust`.
    open override func adjust(_ x: Int32) -> Int32 {
        super.adjust(x) + 1
    }

    /// A hook only the subclass declares. Swift's implementation returns the seed.
    open func extra() -> Int32 { seed }

    public final func runExtra() -> Int32 { extra() }
}

/// An open class with no mutable state, so Swift can call its hook from many threads at once.
open class OverrideCounter {
    public init() {}

    /// Swift's implementation returns `x`.
    open func value(_ x: Int32) -> Int32 { x }

    /// Not overridable. Reaches `value` through Swift's dynamic dispatch and adds one.
    public final func compute(_ x: Int32) -> Int32 { value(x) + 1 }
}

/// An open class whose deinitializer calls one of its own open hooks, the way a class reports its
/// teardown to a subclass.
open class OverrideFarewell {
    nonisolated(unsafe) private static var last: Int32 = 0
    nonisolated(unsafe) private static var count: Int32 = 0
    private static let lock = NSLock()

    public init() {}

    deinit {
        let value = farewell()
        OverrideFarewell.lock.lock()
        OverrideFarewell.last = value
        OverrideFarewell.count += 1
        OverrideFarewell.lock.unlock()
    }

    /// What the last deinitialized instance's `farewell()` returned.
    public static var lastFarewell: Int32 {
        lock.lock(); defer { lock.unlock() }
        return last
    }

    /// How many instances, of any subclass, were deinitialized.
    public static var deinitialized: Int32 {
        lock.lock(); defer { lock.unlock() }
        return count
    }

    /// Swift's implementation returns 7.
    open func farewell() -> Int32 { 7 }
}

/// Holds a counter for Swift-only calls from any thread.
public final class OverrideCounterBox {
    public let counter: OverrideCounter

    public init(_ counter: OverrideCounter) { self.counter = counter }

    public func run(_ x: Int32) -> Int32 { counter.compute(x) }
}

/// An open class whose overridable surface is properties, and methods that take or return an
/// instance of a bound class. Its final members reach each of them through Swift's own dispatch.
open class OverrideGauge {
    nonisolated(unsafe) private static var liveCount: Int32 = 0
    private static let lock = NSLock()

    /// A stored property Swift's own code reads and writes through dynamic dispatch.
    open var level: Int32

    /// What `produceAndKeep(_:)` made, held by Swift alone.
    private var kept: OverrideGauge?

    public init(level: Int32) {
        self.level = level
        OverrideGauge.lock.lock(); OverrideGauge.liveCount += 1; OverrideGauge.lock.unlock()
    }

    deinit {
        OverrideGauge.lock.lock(); OverrideGauge.liveCount -= 1; OverrideGauge.lock.unlock()
    }

    /// How many gauges, of any subclass, are alive.
    public static var live: Int32 {
        lock.lock(); defer { lock.unlock() }
        return liveCount
    }

    /// A computed read-only property. Swift's implementation returns 100.
    open var ceiling: Int32 { 100 }

    /// A stored `Int` property, which C# projects as `int`.
    open var span: Int = 0

    /// Reads and writes `span` through dynamic dispatch.
    public final func stretch(by amount: Int) { span += amount }

    public final func readSpan() -> Int { span }

    /// Swift's implementation returns the other gauge's level.
    open func partner(_ other: OverrideGauge) -> Int32 { other.level }

    /// Swift's implementation makes a plain gauge at `level`.
    open func make(level: Int32) -> OverrideGauge { OverrideGauge(level: level) }

    public final func readLevel() -> Int32 { level }

    /// Reads and writes `level` through dynamic dispatch.
    public final func raise(by amount: Int32) { level += amount }

    public final func readCeiling() -> Int32 { ceiling }

    public final func pair(with other: OverrideGauge) -> Int32 { partner(other) }

    /// The level of what `make(level:)` returns.
    public final func produceLevel(_ level: Int32) -> Int32 { make(level: level).level }

    /// Keeps what `make(level:)` returns, with no other owner than this gauge.
    public final func produceAndKeep(_ level: Int32) { kept = make(level: level) }

    /// The level of the gauge `produceAndKeep(_:)` kept, or -1.
    public final func keptLevel() -> Int32 { kept?.level ?? -1 }

    public final func clearKept() { kept = nil }
}

// MARK: - An override C# declares `new`
//
// The middle class declares a different Swift member under each C# name of the root's members, so
// C# lookup from the leaf reaches the middle's member first and the leaf's Swift override of the
// root's member projects as a `new` member. Swift's vtable still puts the leaf's override in the
// root's slot, so a C# override of the leaf's `new` member is what Swift's calls of the root's
// member must reach, while the middle's members stay Swift's own.

/// Root of a chain whose middle class reuses every C# name of the root's hooks.
open class OverrideShadowRoot {
    public init() {}

    /// Projects as `Tally(int)`. Swift's implementation adds 1.
    open func tally(_ x: Int32) -> Int32 { x + 1 }

    /// Projects as `Level`. Swift's implementation returns 1.
    open var level: Int32 { 1 }
}

/// Declares a different Swift member under each of the root's C# names, with a result type the
/// override bridge does not carry.
open class OverrideShadowMiddle: OverrideShadowRoot {
    public override init() { super.init() }

    /// A different Swift method that also projects as `Tally(int)`.
    open func Tally(_ x: Int32) -> String { "middle-Tally:\(x)" }

    /// A different Swift property that also projects as `Level`.
    open var Level: String { "middle-Level" }
}

/// Overrides the root's members, never the middle's: C# declares each override `new`.
open class OverrideShadowLeaf: OverrideShadowMiddle {
    public override init() { super.init() }

    /// Swift's implementation adds 100.
    open override func tally(_ x: Int32) -> Int32 { x + 100 }

    /// Swift's implementation returns 3.
    open override var level: Int32 { 3 }
}

/// Calls each member through Swift's own dispatch, typed as the class that declares it.
public enum OverrideShadowDriver {
    public static func tallyAsRoot(_ value: OverrideShadowRoot, _ x: Int32) -> Int32 { value.tally(x) }
    public static func levelAsRoot(_ value: OverrideShadowRoot) -> Int32 { value.level }
    public static func middleTally(_ value: OverrideShadowMiddle, _ x: Int32) -> String { value.Tally(x) }
    public static func middleLevel(_ value: OverrideShadowMiddle) -> String { value.Level }
}
