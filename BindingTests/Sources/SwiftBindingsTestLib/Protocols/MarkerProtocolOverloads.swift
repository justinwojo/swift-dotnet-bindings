// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Typed overloads of a marker-protocol parameter
//
// An empty protocol that only standard primitives conform to, through empty conformance
// extensions (the shape of a layout library's offset or inset target). A C# primitive cannot
// implement the protocol's interface, so the generator adds one overload per primitive conformer,
// each calling its own wrapper that takes the concrete value and lets Swift box it. Each overload
// is its own recovery unit, so a withdrawn member does not take its overloads with it.

/// The marker: no requirements, conformed to only by primitives.
public protocol LedgerAmountTarget {}

extension Int: LedgerAmountTarget {}
extension Double: LedgerAmountTarget {}
extension Float: LedgerAmountTarget {}
extension Int32: LedgerAmountTarget {}
extension Bool: LedgerAmountTarget {}

/// Describes the value an existential of the marker holds, naming its dynamic type.
func describeLedgerAmount(_ amount: any LedgerAmountTarget) -> String {
    switch amount {
    case let value as Int: return "Int:\(value)"
    case let value as Double: return "Double:\(value)"
    case let value as Float: return "Float:\(value)"
    case let value as Int32: return "Int32:\(value)"
    case let value as Bool: return "Bool:\(value)"
    default: return "unknown"
    }
}

public final class LedgerAmountSink {
    /// What the last call recorded.
    public private(set) var lastRecorded: String = ""

    public init() {}

    /// A void member taking only the marker.
    public func record(_ amount: any LedgerAmountTarget) {
        lastRecorded = describeLedgerAmount(amount)
    }

    /// A builder member returning the receiver.
    public func adding(_ amount: any LedgerAmountTarget) -> LedgerAmountSink {
        lastRecorded = "adding " + describeLedgerAmount(amount)
        return self
    }

    /// A member taking the marker and another argument. A typed overload has to pass both.
    public func recordScaled(_ amount: any LedgerAmountTarget, scale: Int32) {
        lastRecorded = describeLedgerAmount(amount) + " x\(scale)"
    }

    /// The last value a static member recorded.
    public nonisolated(unsafe) static var lastStaticRecorded: String = ""

    /// A static void member taking only the marker.
    public static func recordStatic(_ amount: any LedgerAmountTarget) {
        lastStaticRecorded = describeLedgerAmount(amount)
    }
}

// MARK: - Typed overloads for struct and Objective-C class conformers
//
// A marker conformed to retroactively by a standard-library struct and by an Objective-C class,
// alongside a primitive. Neither String nor an Objective-C class instance is something a C#
// implementation of the protocol's interface can stand in for: Swift would receive a proxy, not the
// value, and a member that casts to the concrete type would miss. Each conformer gets a typed
// overload that marshals the rest of the member normally, including a non-trivial other parameter
// and a return value.

/// The marker: no requirements, conformed to by a struct, an Objective-C class and a primitive.
public protocol LedgerNoteTarget {}

extension String: LedgerNoteTarget {}
extension NumberFormatter: LedgerNoteTarget {}
extension Int: LedgerNoteTarget {}

/// Describes the value an existential of the marker holds, naming its dynamic type.
func describeLedgerNote(_ note: any LedgerNoteTarget) -> String {
    switch note {
    case let value as String: return "String:\(value)"
    case let formatter as NumberFormatter: return "NumberFormatter:\(formatter.string(from: 42) ?? "nil")"
    case let value as Int: return "Int:\(value)"
    default: return "proxy"
    }
}

public final class LedgerNoteBook {
    /// How many notes the book has taken.
    public private(set) var noteCount: Int = 0

    public init() {}

    /// A member with a String other parameter and a String return.
    public func annotate(_ note: any LedgerNoteTarget, label: String) -> String {
        noteCount += 1
        return "\(label)=\(describeLedgerNote(note))"
    }

    /// A throwing member with an array other parameter and a value return.
    public func weigh(_ note: any LedgerNoteTarget, weights: [Int]) throws -> Int {
        guard !weights.isEmpty else { throw LedgerNoteError.noWeights }
        noteCount += 1
        return describeLedgerNote(note).count * weights.reduce(0, +)
    }

    /// A variadic member: the typed overload has to forward its values as the variadic list.
    public func tally(_ note: any LedgerNoteTarget, counts: Int...) -> Int {
        describeLedgerNote(note).count * counts.reduce(0, +)
    }

    /// A static member returning a struct.
    public static func summarize(_ note: any LedgerNoteTarget, label: String) -> LedgerNoteSummary {
        LedgerNoteSummary(label: label, text: describeLedgerNote(note))
    }
}

/// A struct return of a typed overload.
public struct LedgerNoteSummary {
    public let label: String
    public let text: String
}

/// The error a typed overload's throwing member throws.
public enum LedgerNoteError: Error {
    case noWeights
}
