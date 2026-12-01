// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Reverse dispatch into a C# delegate that omits defaulted requirements
//
// A delegate protocol whose requirements Swift gives protocol-extension defaults. A C# type that
// implements the interface and leaves a defaulted member out inherits the interface's default
// body, which cannot run Swift's default. Before the fix the Swift witness called every C# slot
// unconditionally, the inherited default threw, and the process failed fast on the first
// callback Swift treats as optional.
//
// The fixture pins the behaviour a Swift conformer gets: an omitted requirement runs Swift's own
// default, an implemented one runs the C# member, and a default that calls ANOTHER requirement
// reaches the C# member when C# implements that one (`label(for:)` reads `scale()`).

/// Records what the Swift defaults did, so a test can tell "Swift's default ran" from "nothing ran".
public enum DefaultedCallbackLog {
    nonisolated(unsafe) private static var entries: [String] = []

    public static func record(_ entry: String) {
        entries.append(entry)
    }

    /// Returns every recorded entry joined by `;` and clears the log.
    public static func drain() -> String {
        let joined = entries.joined(separator: ";")
        entries.removeAll()
        return joined
    }
}

public protocol DefaultedCallbackDelegate: AnyObject {
    /// No default: every conformer implements it.
    func didBeginDefaultedRun(_ tag: Int32)

    /// Void, defaulted: the default logs, so the test can see it ran.
    func defaultedRunDidProgress(_ value: Int32)

    /// Value-returning, defaulted.
    func defaultedRunShouldContinue(_ value: Int32) -> Bool

    /// Value-returning, defaulted; the default calls `defaultedRunScale()`, another defaulted
    /// requirement.
    func defaultedRunLabel(for value: Int32) -> String

    /// Value-returning, defaulted.
    func defaultedRunScale() -> Int32

    /// Defaulted get-only property.
    var defaultedRunPriority: Int32 { get }
}

extension DefaultedCallbackDelegate {
    public func defaultedRunDidProgress(_ value: Int32) {
        DefaultedCallbackLog.record("default-progress:\(value)")
    }

    public func defaultedRunShouldContinue(_ value: Int32) -> Bool {
        value > 0
    }

    public func defaultedRunLabel(for value: Int32) -> String {
        "default-\(value * defaultedRunScale())"
    }

    public func defaultedRunScale() -> Int32 {
        10
    }

    public var defaultedRunPriority: Int32 {
        7
    }
}

/// Holds a delegate and drives every requirement, the way a framework view controller calls its
/// delegate. The result string spells what each requirement returned.
public final class DefaultedCallbackHost {
    public var delegate: (any DefaultedCallbackDelegate)?

    public init() {}

    public func run(_ value: Int32) -> String {
        guard let delegate else { return "no-delegate" }
        delegate.didBeginDefaultedRun(value)
        delegate.defaultedRunDidProgress(value)
        let proceed = delegate.defaultedRunShouldContinue(value)
        return "\(proceed)|\(delegate.defaultedRunLabel(for: value))|\(delegate.defaultedRunPriority)"
    }
}

/// Swift conformer relying on every default: the oracle the C# results are compared with.
public final class SwiftDefaultedCallbackDelegate: DefaultedCallbackDelegate {
    public init() {}

    public func didBeginDefaultedRun(_ tag: Int32) {
        DefaultedCallbackLog.record("swift-start:\(tag)")
    }
}

/// Runs the host against the Swift oracle conformer.
public func runDefaultedCallbackOracle(_ value: Int32) -> String {
    let host = DefaultedCallbackHost()
    host.delegate = SwiftDefaultedCallbackDelegate()
    return host.run(value)
}

// MARK: - NSObjectProtocol-rooted Swift delegate (the session-delegate shape)
//
// A Swift protocol refining NSObjectProtocol routes to the NSObject-rooted carrier, so the Swift
// default has to be reached from an NSObject-based forwarding type.

public protocol DefaultedSessionDelegate: NSObjectProtocol {
    func defaultedSession(didEnd code: Int32)
    func defaultedSession(didUpdate progress: Int32)
    func defaultedSessionShouldRetry(_ attempt: Int32) -> Int32
}

extension DefaultedSessionDelegate {
    public func defaultedSession(didUpdate progress: Int32) {
        DefaultedCallbackLog.record("default-session-update:\(progress)")
    }

    public func defaultedSessionShouldRetry(_ attempt: Int32) -> Int32 {
        attempt + 100
    }
}

public final class DefaultedSessionHost {
    public weak var delegate: (any DefaultedSessionDelegate)?

    public init() {}

    public func drive(_ value: Int32) -> Int32 {
        guard let delegate else { return -1 }
        delegate.defaultedSession(didUpdate: value)
        let retry = delegate.defaultedSessionShouldRetry(value)
        delegate.defaultedSession(didEnd: value)
        return retry
    }
}

// MARK: - A global-actor-isolated delegate
//
// Delegate protocols of UI frameworks are commonly @MainActor; the forwarding type that reaches the
// Swift default has to conform to one.

@MainActor
public protocol MainActorDefaultedDelegate: AnyObject {
    func mainActorDefaultedDidFinish(_ code: Int32)
    func mainActorDefaultedScale() -> Int32
}

extension MainActorDefaultedDelegate {
    public func mainActorDefaultedScale() -> Int32 {
        4
    }
}

@MainActor
public final class MainActorDefaultedHost {
    public var delegate: (any MainActorDefaultedDelegate)?

    public init() {}

    public func finish(_ code: Int32) -> Int32 {
        guard let delegate else { return -1 }
        delegate.mainActorDefaultedDidFinish(code)
        return code * delegate.mainActorDefaultedScale()
    }
}

// MARK: - A protocol the forwarding type cannot be built for
//
// The forwarding type that reaches a Swift default forwards every other requirement of the
// protocol, and it does not forward subscripts. A defaulted requirement of such a protocol cannot
// reach Swift's default from a C# conformer, so the binding refuses it safely: an omitted void
// callback does nothing, and an omitted value-returning requirement is refused when the C# object
// is handed to Swift, with a managed exception the caller can catch.

public protocol UnreachableDefaultDelegate: AnyObject {
    func unreachableRequired(_ value: Int32) -> Int32
    func unreachableNotified(_ value: Int32)
    func unreachableComputed(_ value: Int32) -> Int32
    subscript(unreachableSlot index: Int32) -> Int32 { get }
}

extension UnreachableDefaultDelegate {
    public func unreachableNotified(_ value: Int32) {
        DefaultedCallbackLog.record("default-notified:\(value)")
    }

    public func unreachableComputed(_ value: Int32) -> Int32 {
        value * 3
    }
}

public final class UnreachableDefaultHost {
    public var delegate: (any UnreachableDefaultDelegate)?

    public init() {}

    public func notifyAndRequire(_ value: Int32) -> Int32 {
        guard let delegate else { return -1 }
        delegate.unreachableNotified(value)
        return delegate.unreachableRequired(value) + delegate[unreachableSlot: value]
    }

    public func compute(_ value: Int32) -> Int32 {
        guard let delegate else { return -1 }
        return delegate.unreachableComputed(value)
    }
}
