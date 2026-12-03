// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - @autoclosure () -> Any, lowered to an eager parameter
//
// No closure bridge carries an `@autoclosure () -> Any` (its result is an existential no callback
// can return), so these members used to bind as tombstones that throw on every call. Swift wraps an
// argument expression into an autoclosure at the call site, so a wrapper that receives the value and
// passes it on is a valid call: the C# member takes the value itself, evaluated before the call.
// Each member describes what it received as `<dynamic type>:<value>`, so the C# side can check the
// value Swift saw, and the defaults that reached it.

private func autoclosureLoweringDescribe(_ value: Any) -> String {
    "\(type(of: value)):\(value)"
}

/// A log sink shaped like a logging library's: a message autoclosure followed by caller-location and
/// context defaults.
public final class AutoclosureLogSink {
    public private(set) var lastLine: String = ""

    public init() {}

    /// Returns `"<level>|<message>|<line > 0>|<context or nil>"`.
    public static func info(
        _ message: @autoclosure () -> Any,
        file: String = #file,
        line: Int = #line,
        context: Int32 = 0
    ) -> String {
        "info|\(autoclosureLoweringDescribe(message()))|\(!file.isEmpty && line > 0)|\(context)"
    }

    /// Records and returns `"<prefix>|<message>"`.
    public func warn(_ message: @autoclosure () -> Any, prefix: String = "W") -> String {
        lastLine = "\(prefix)|\(autoclosureLoweringDescribe(message()))"
        return lastLine
    }

    /// Evaluates the message only when `enabled`; returns `"skipped"` otherwise. The eager form
    /// evaluates the C# argument before the call either way.
    public func debug(_ enabled: Bool, _ message: @autoclosure () -> Any) -> String {
        enabled ? autoclosureLoweringDescribe(message()) : "skipped"
    }
}

/// A free function with an `@autoclosure () -> Any` and a trailing default.
public func autoclosureLoweringLine(_ message: @autoclosure () -> Any, level: Int32 = 1) -> String {
    "\(level)|\(autoclosureLoweringDescribe(message()))"
}

/// A closure no bridge carries and that is not an autoclosure: still a tombstone, which is reported
/// as declared but not callable.
public final class AutoclosureLoweringTombstoneHost {
    public init() {}

    public func each(_ visit: (Any) -> Any) -> Int32 {
        _ = visit(1)
        return 1
    }
}

/// An inherited overload that takes the value itself is a rival to the eager form's call: given an
/// inherited `route(_: Any)`, Swift binds `route(value)` to it rather than wrap the value into the
/// subclass's autoclosure. A generic `route<T>(_:)` is not provably outranked either, so the
/// subclass member stays a reported tombstone; `tag(_:)` has no rival and is lowered. (The rival
/// here is generic because an `Any` one would give the two C# members the same signature.)
open class AutoclosureLoweringBase {
    public init() {}

    public func route<T>(_ value: T) -> String {
        "base|\(autoclosureLoweringDescribe(value))"
    }
}

public final class AutoclosureLoweringDerived: AutoclosureLoweringBase {
    public override init() { super.init() }

    public func route(_ value: @autoclosure () -> Any) -> String {
        "derived|\(autoclosureLoweringDescribe(value()))"
    }

    public func tag(_ value: @autoclosure () -> Any) -> String {
        "tag|\(autoclosureLoweringDescribe(value()))"
    }
}

// MARK: - @autoclosure () -> some P, lowered to an eager generic parameter

/// A labelled value the recorder reads through its protocol.
public protocol RegionLabeled {
    func label() -> String
}

public struct RecordedRegion: RegionLabeled {
    public let name: String
    public init(name: String) { self.name = name }
    public func label() -> String { "region:\(name)" }
}

/// An autoclosure whose result is an opaque type: the eager form takes a generic value, which must
/// be marshalled as the generic parameter it is. It used to be marshalled as a concrete type and the
/// member was withdrawn.
public final class RegionRecorder {
    public private(set) var lastLabel: String = ""

    public init() {}

    public func record(to region: @autoclosure () -> some RegionLabeled) throws {
        lastLabel = region().label()
    }
}
