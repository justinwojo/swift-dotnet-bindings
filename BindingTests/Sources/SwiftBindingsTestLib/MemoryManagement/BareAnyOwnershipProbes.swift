// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// A bare `Any` crosses as an ExistentialContainer0, which C# unboxes into a plain value. The
// unbox only copies the value out, so wherever Swift hands the container over at +1 (a return,
// an enum copy, an Optional, an async result, a stored property, a tuple element) the read must
// also destroy it. Each factory below puts a `TrackedRef` in the `Any`, which reads back as its
// C# wrapper holding a reference of its own, so the leak probe checks that the container's
// reference was released once the wrapper is gone. The hidden-struct factories hold a value C#
// cannot read, so the read throws, and the probe checks that the container was released all the
// same. The string factories are the positive controls of the same shapes.

/// Enum payloads typed `Any`, alone, labeled beside another value, and wrapped in an Optional.
public enum TrackedAnyPayload {
    case single(Any)
    case labeled(name: String, value: Any)
    case optional(Any?)
}

public func makeTrackedAnyPayloadSingle(tag: Int32) -> TrackedAnyPayload {
    .single(TrackedRef(tag: tag))
}

public func makeTrackedAnyPayloadLabeled(tag: Int32) -> TrackedAnyPayload {
    .labeled(name: "n\(tag)", value: TrackedRef(tag: tag))
}

public func makeTrackedAnyPayloadOptional(tag: Int32) -> TrackedAnyPayload {
    .optional(TrackedRef(tag: tag))
}

public func makeStringAnyPayloadOptional(_ text: String) -> TrackedAnyPayload {
    .optional(text)
}

/// A bare `Any` returned directly, as an Optional, and from an async function.
public func makeTrackedAny(tag: Int32) -> Any {
    TrackedRef(tag: tag)
}

public func makeTrackedOptionalAny(tag: Int32) -> Any? {
    TrackedRef(tag: tag)
}

public func makeStringOptionalAny(_ text: String) -> Any? {
    text
}

public func makeTrackedAnyAsync(tag: Int32) async -> Any {
    TrackedRef(tag: tag)
}

public func makeTrackedOptionalAnyAsync(tag: Int32) async -> Any? {
    TrackedRef(tag: tag)
}

public func makeStringOptionalAnyAsync(_ text: String) async -> Any? {
    text
}

public func makeNoOptionalAnyAsync() async -> Any? {
    nil
}

/// A bare `Any` returned as a tuple element beside a plain value.
public func makeTrackedAnyPair(tag: Int32) -> (Any, Int32) {
    (TrackedRef(tag: tag), tag)
}

public func makeStringAnyPair(_ text: String) -> (Any, Int32) {
    (text, Int32(text.count))
}

/// A value no binding projects, holding a `TrackedRef`: an `Any` holding it cannot be read in C#.
private struct HiddenTrackedBox {
    let ref: TrackedRef
}

public func makeHiddenTrackedAny(tag: Int32) -> Any {
    HiddenTrackedBox(ref: TrackedRef(tag: tag))
}

public func makeHiddenTrackedOptionalAny(tag: Int32) -> Any? {
    HiddenTrackedBox(ref: TrackedRef(tag: tag))
}

/// `[Any]` whose elements C# cannot read: each element read hands the existential over at +1 and
/// is refused, and the leak probe checks that the element is released all the same.
public func makeHiddenTrackedAnyArray(count: Int32) -> [Any] {
    (0..<count).map { HiddenTrackedBox(ref: TrackedRef(tag: $0)) }
}

/// The `[String: Any]` counterpart of `makeHiddenTrackedAnyArray(count:)`, keyed `"k0"`, `"k1"`, ….
public func makeHiddenTrackedAnyMap(count: Int32) -> [String: Any] {
    var result: [String: Any] = [:]
    for i in 0..<count {
        result["k\(i)"] = HiddenTrackedBox(ref: TrackedRef(tag: i))
    }
    return result
}

/// Fixed-width numbers in an `Any`, one function per Swift type.
public func makeUInt8Any(_ value: UInt8) -> Any { value }
public func makeInt8Any(_ value: Int8) -> Any { value }
public func makeInt16Any(_ value: Int16) -> Any { value }
public func makeUInt16Any(_ value: UInt16) -> Any { value }
public func makeUInt32Any(_ value: UInt32) -> Any { value }
public func makeInt64Any(_ value: Int64) -> Any { value }
public func makeUInt64Any(_ value: UInt64) -> Any { value }
public func makeUIntAny(_ value: UInt) -> Any { value }
public func makeFloatAny(_ value: Float) -> Any { value }

/// A stored `Any` property read through its getter.
public final class TrackedAnyHolder {
    public var value: Any

    public init(tag: Int32) {
        value = TrackedRef(tag: tag)
    }
}
