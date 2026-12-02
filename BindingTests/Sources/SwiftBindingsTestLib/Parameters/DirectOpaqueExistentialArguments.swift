// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// Opaque existential arguments on the direct Swift-convention import beyond the bare `Any` that
// `DirectSwiftConventionShapes.swift` covers: a marker-only existential (`any Sendable`, laid out
// as `Any`), an `Optional<Any>`, an `inout Any` and the new value of an `Any` property. Swift takes
// each by address. A generic `inout` argument (or an `Error`-constrained generic parent) keeps the
// member off the `@_cdecl` wrapper.

private func describeOpaque(_ value: Any?) -> String {
    switch value {
    case nil: return "nil"
    case let int as Int: return "Int:\(int)"
    case let text as String: return "String:\(text)"
    case let box as DirectLaneBox: return "Box:\(box.value)"
    default: return "other"
    }
}

/// A marker-only existential: no witness table, so it is the same four-word container as `Any`.
public func directDescribeSendable<H: DirectLaneHolder>(_ holder: inout H, _ value: any Sendable, _ tag: Int) -> String {
    holder.steps += 1
    return "\(describeOpaque(value))#\(tag)"
}

/// An `Optional<Any>`: the container plus a tag byte, which Swift also takes by address.
public func directDescribeOptionalAny<H: DirectLaneHolder>(_ holder: inout H, _ value: Any?, _ tag: Int) -> String {
    holder.steps += 1
    return "\(describeOpaque(value))#\(tag)"
}

/// An `inout Any`: Swift reads the value, then writes a String in its place.
public func directReplaceAny<H: DirectLaneHolder>(_ holder: inout H, _ value: inout Any, _ tag: Int) -> String {
    holder.steps += 1
    let seen = describeOpaque(value)
    value = "replaced-\(tag)"
    return "\(seen)#\(tag)"
}

/// A generic struct the wrapper cannot specialize (its parameter is an `Error`), whose `Any`
/// property is read and written through the direct Swift-convention accessors.
public struct DirectAnySlot<Failure: Error> {
    public var value: Any

    public init(seed: Int) { value = seed }

    public var summary: String { describeOpaque(value) }
}
