// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// Tuple results whose elements Swift hands over at +1 and whose layout is not a run of plain
// registers: a non-frozen struct (resilient outside its module, so address-only), an existential
// with a witness table, and a bare `Any`. Each crosses three ways: through the `@_cdecl` wrapper
// (a plain function), on the direct Swift-convention import (a generic `inout` argument keeps the
// function off the wrapper), and through an async bridge. Every element holds a `TrackedRef`, so a
// leak probe can tell a tuple whose elements were all released from one that orphaned one. The
// mixed tuples put a value C# cannot read (a struct no binding projects, in an `Any`) beside
// owned elements, before and after them, so the read throws with owned elements outstanding.

/// A protocol with a requirement, so its existential carries a witness table.
public protocol TupleTagged {
    var tag: Int32 { get }
}

/// A class conformer holding a `TrackedRef`: the existential's box is its reference.
public final class TupleTaggedRef: TupleTagged {
    public let ref: TrackedRef
    public var tag: Int32 { ref.tag }
    public init(tag: Int32) { ref = TrackedRef(tag: tag) }
}

/// A struct conformer holding a `TrackedRef` inline in the existential's buffer.
public struct TupleTaggedValue: TupleTagged {
    public let ref: TrackedRef
    public var tag: Int32 { ref.tag }
    public init(tag: Int32) { ref = TrackedRef(tag: tag) }
}

/// A non-frozen struct holding a `TrackedRef`.
public struct TupleTrackedLabel {
    public let ref: TrackedRef
    public let text: String
    public var tag: Int32 { ref.tag }
    public init(text: String, tag: Int32) {
        self.text = text
        ref = TrackedRef(tag: tag)
    }
}

/// A value no binding projects, holding a `TrackedRef`: an `Any` holding it cannot be read in C#.
private struct TupleHiddenBox {
    let ref: TrackedRef
}

// MARK: Non-frozen struct element

public func makeTrackedLabelPair(text: String, tag: Int32) -> (TupleTrackedLabel, Int32) {
    (TupleTrackedLabel(text: text, tag: tag), tag * 2)
}

public func directTrackedLabelPair<H>(_ holder: inout H, text: String, tag: Int32) -> (TupleTrackedLabel, Int32) {
    (TupleTrackedLabel(text: text, tag: tag), tag * 2)
}

public func makeTrackedLabelPairAsync(text: String, tag: Int32) async -> (TupleTrackedLabel, Int32) {
    (TupleTrackedLabel(text: text, tag: tag), tag * 2)
}

// MARK: Existential element with a witness table

public func makeTaggedRefPair(tag: Int32) -> (any TupleTagged, Int) {
    (TupleTaggedRef(tag: tag), Int(tag) + 1)
}

public func makeTaggedValuePair(tag: Int32) -> (any TupleTagged, Int) {
    (TupleTaggedValue(tag: tag), Int(tag) + 1)
}

public func directTaggedRefPair<H>(_ holder: inout H, tag: Int32) -> (any TupleTagged, Int) {
    (TupleTaggedRef(tag: tag), Int(tag) + 1)
}

public func makeTaggedRefPairAsync(tag: Int32) async -> (any TupleTagged, Int) {
    (TupleTaggedRef(tag: tag), Int(tag) + 1)
}

// MARK: Bare Any element

public func directTrackedAnyPair<H>(_ holder: inout H, tag: Int32) -> (Any, Int32) {
    (TrackedRef(tag: tag), tag)
}

public func makeTrackedAnyPairAsync(tag: Int32) async -> (Any, Int32) {
    (TrackedRef(tag: tag), tag)
}

public func makeStringAnyPairAsync(_ text: String) async -> (Any, Int32) {
    (text, Int32(text.count))
}

// MARK: A refused element beside owned ones

/// The unreadable `Any` first, then a class and an `Any` holding a class.
public func makeHiddenFirstTuple(tag: Int32) -> (Any, TrackedRef, Any) {
    (TupleHiddenBox(ref: TrackedRef(tag: tag)), TrackedRef(tag: tag), TrackedRef(tag: tag))
}

/// Owned elements first (a String, a non-frozen struct, an existential), then the unreadable `Any`.
public func makeHiddenLastTuple(tag: Int32) -> (String, TupleTrackedLabel, any TupleTagged, Any) {
    ("t\(tag)", TupleTrackedLabel(text: "l\(tag)", tag: tag), TupleTaggedRef(tag: tag),
     TupleHiddenBox(ref: TrackedRef(tag: tag)))
}

public func makeHiddenLastTupleAsync(tag: Int32) async -> (String, TupleTrackedLabel, Any) {
    ("t\(tag)", TupleTrackedLabel(text: "l\(tag)", tag: tag), TupleHiddenBox(ref: TrackedRef(tag: tag)))
}

/// The unreadable `Any` first, then a class the bridge hands over retained: the read of the first
/// element fails before the second's retain is adopted.
public func makeHiddenFirstTupleAsync(tag: Int32) async -> (Any, TrackedRef) {
    (TupleHiddenBox(ref: TrackedRef(tag: tag)), TrackedRef(tag: tag))
}

public func directHiddenFirstTuple<H>(_ holder: inout H, tag: Int32) -> (Any, TrackedRef) {
    (TupleHiddenBox(ref: TrackedRef(tag: tag)), TrackedRef(tag: tag))
}

// MARK: String and Data beside the shapes above

/// A Data element: its read is a view of the slot's two words, so the slot the wrapper hands over
/// at +1 is released once the bytes are out. Past the inline threshold the bytes live in storage.
public func makeDataTagPair(count: Int32) -> (Data, Int32) {
    (Data((0..<Int(count)).map { UInt8(truncatingIfNeeded: $0) }), count)
}

/// A String too long to be stored inline: the async bridge passes a copy it destroys after the
/// callback, so the read must copy the storage reference rather than take it over.
public func makeLongStringPairAsync(tag: Int32) async -> (String, Int32) {
    (String(repeating: "long-", count: 8) + "\(tag)", tag)
}
