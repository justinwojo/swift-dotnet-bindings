// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Conformances to the stdlib coding protocols
//
// Encodable and Decodable have neither associated types nor a Self requirement. Their only
// requirements take the encoder and decoder existentials, which C# cannot represent, so their C#
// interfaces are members-free markers; a conforming type can still declare them, and a generic
// member constrained by them still has a runtime conformance to check. Each shape is covered on a
// struct and on a class: both coding protocols, Encodable alone, Decodable alone, and a protocol
// that refines Codable.

public struct CodingPoint: Codable, Hashable {
    public var x: Int32
    public var y: Int32
    public init(x: Int32, y: Int32) {
        self.x = x
        self.y = y
    }
}

public final class CodingLabel: Codable {
    public var text: String
    public init(text: String) { self.text = text }
}

public struct EncodeOnlyStamp: Encodable {
    public var value: Int32
    public init(value: Int32) { self.value = value }
}

public final class EncodeOnlyTag: Encodable {
    public var name: String
    public init(name: String) { self.name = name }
}

public struct DecodeOnlyStamp: Decodable {
    public var value: Int32
    public init(value: Int32) { self.value = value }
}

public final class DecodeOnlyTag: Decodable {
    public var name: String
    public init(name: String) { self.name = name }
}

/// A protocol refining Codable: its interface carries its own requirement beside the coding pair.
public protocol CodingIdentified: Codable {
    var codingID: Int32 { get }
}

public struct CodingIdentifiedRecord: CodingIdentified {
    public var codingID: Int32
    public var note: String
    public init(codingID: Int32, note: String) {
        self.codingID = codingID
        self.note = note
    }
}

public final class CodingIdentifiedBox: CodingIdentified {
    public var codingID: Int32
    public init(codingID: Int32) { self.codingID = codingID }
}

// MARK: - Members constrained by the coding protocols

private func codingSortedJSON<T: Encodable>(_ value: T) -> String {
    let encoder = JSONEncoder()
    encoder.outputFormatting = [.sortedKeys]
    guard let data = try? encoder.encode(value) else { return "<encode failed>" }
    return String(decoding: data, as: UTF8.self)
}

/// JSON of a Codable value, through its own Encodable witness.
public func codingEncodedJSON<T: Codable>(_ value: T) -> String {
    codingSortedJSON(value)
}

/// Encodes a value and decodes it back through its Decodable witness.
public func codingRoundTrip<T: Codable>(_ value: T) -> T {
    let encoded = try! JSONEncoder().encode(value)
    return try! JSONDecoder().decode(T.self, from: encoded)
}

/// Constrained by Encodable and Hashable together: the coding constraint and the Self-requirement one.
public func codingHashableJSON<T: Encodable & Hashable>(_ value: T, repeatedAs other: T) -> String {
    (value == other ? "same:" : "different:") + codingSortedJSON(value)
}

/// An Encodable existential parameter.
public func codingEncodedExistentialJSON(_ value: any Encodable) -> String {
    codingSortedJSON(value)
}

/// An Encodable existential result.
public func codingMakeEncodable(_ value: Int32) -> any Encodable {
    CodingPoint(x: value, y: value + 1)
}

/// A Codable-refining protocol's requirement, read through the protocol.
public func codingIdentifiedID(_ value: any CodingIdentified) -> Int32 {
    value.codingID
}

/// A Swift-vended Codable-refining existential, so C# can hand back a value Swift itself conformed.
public func codingIdentifiedMake(_ codingID: Int32) -> any CodingIdentified {
    CodingIdentifiedRecord(codingID: codingID, note: "made")
}

/// Encodes a Codable-refining existential the way a library persisting it would.
public func codingIdentifiedJSON(_ value: any CodingIdentified) -> String {
    codingSortedJSON(value)
}

// MARK: - Requirements and same-named methods whose argument labels differ

/// The requirement has a protocol-extension default. The conforming type declares a method with the
/// same base name and types but a different argument label: in Swift that is an overload, and the
/// requirement is witnessed by the extension's default.
public protocol LabelledWitnessScaling {
    func scale(by factor: Int32) -> Int32
}

extension LabelledWitnessScaling {
    public func scale(by factor: Int32) -> Int32 { factor * 10 }
}

public final class LabelledWitnessScaler: LabelledWitnessScaling {
    public init() {}
    public func scale(times factor: Int32) -> Int32 { factor * 2 }
}

/// The same overload on a frozen value type, whose C# projection is a struct.
@frozen public struct LabelledWitnessFrozenScaler: LabelledWitnessScaling {
    public var offset: Int32
    public init(offset: Int32) { self.offset = offset }
    public func scale(times factor: Int32) -> Int32 { factor * 2 + offset }
}

/// What Swift returns for `scale(by:)` called through the protocol.
public func labelledWitnessScaleThroughProtocol(_ scaler: any LabelledWitnessScaling, factor: Int32) -> Int32 {
    scaler.scale(by: factor)
}

/// Two same-typed methods differing only by label, the non-witness declared first.
public protocol LabelledWitnessPicking {
    func pick(first value: Int32) -> Int32
}

public struct LabelledWitnessPicker: LabelledWitnessPicking {
    public init() {}
    public func pick(second value: Int32) -> Int32 { value * 2 }
    public func pick(first value: Int32) -> Int32 { value + 1 }
}

// MARK: - A requirement witnessed only by its protocol-extension default

public protocol DefaultedGreeting {
    func greeting(for name: String) -> String
    var greetingCount: Int32 { get }
}

extension DefaultedGreeting {
    public func greeting(for name: String) -> String { "hello " + name }
}

public final class PlainGreeter: DefaultedGreeting {
    public init() {}
    public var greetingCount: Int32 { 1 }
}

public struct CustomGreeter: DefaultedGreeting {
    public init() {}
    public func greeting(for name: String) -> String { "hi " + name }
    public var greetingCount: Int32 { 2 }
}

// MARK: - A settable property requirement witnessed only by its protocol-extension default

private var defaultedTallyStorage: Int32 = 7

public protocol DefaultedTally {
    var tally: Int32 { get nonmutating set }
    var tallyLabel: String { get }
}

extension DefaultedTally {
    public var tally: Int32 {
        get { defaultedTallyStorage }
        nonmutating set { defaultedTallyStorage = newValue }
    }
}

public final class PlainTally: DefaultedTally {
    public init() {}
    public var tallyLabel: String { "plain" }
}

/// What Swift reads for `tally` through the protocol.
public func defaultedTallyRead(_ value: any DefaultedTally) -> Int32 {
    value.tally
}

/// A settable requirement whose default setter is mutating: it writes through `self`, so on a value
/// conformer the write lands on whatever copy the call ran on.
public protocol DefaultedCounter {
    var raw: Int32 { get set }
    var doubled: Int32 { get set }
}

extension DefaultedCounter {
    public var doubled: Int32 {
        get { raw * 2 }
        set { raw = newValue / 2 }
    }
}

public struct PlainCounter: DefaultedCounter {
    public var raw: Int32
    public init(raw: Int32) { self.raw = raw }
}
