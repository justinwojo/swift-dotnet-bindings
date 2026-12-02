// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// MARK: - Direct Swift-convention arguments and results
//
// Shapes the Swift calling convention does not pass the way their C# type suggests. Each one is
// reached both through the direct Swift-convention import (a function with its own generic
// parameters taken `inout`, which no @_cdecl wrapper or native thunk can carry) and, where a
// non-generic member can carry it, through the native thunk.
//
// - A non-frozen simple enum is resilient outside its module: Swift takes it by address and
//   returns it through the indirect-result register. Its raw values (10, 20, 30) are not its case
//   indices, so a value that crossed as a raw integer would also name the wrong case.
// - A frozen simple enum with three cases is one byte (`i8`) on both simulator architectures;
//   x86_64 leaves the upper bits of a returned `i8` unspecified.
// - A frozen one-case enum has no size: Swift passes nothing for it and returns nothing.
// - An `inout` enum, frozen or not, is an address Swift reads and writes the enum's value through.
// - A bare `Any` is the opaque existential, which Swift always takes by address and returns
//   through the indirect-result register, although its container is only four words.

/// Non-frozen (resilient) enum whose raw values are not its case indices.
public enum DirectLane: Int32 {
    case idle = 10
    case busy = 20
    case done = 30
}

/// Frozen enum whose tag is one byte.
@frozen public enum DirectByteLane: UInt8 {
    case low
    case mid
    case high
}

/// Frozen enum with no raw type: Swift's tag is one byte, the C# enum's underlying type is `int`.
@frozen public enum DirectPhase {
    case early
    case middle
    case late
}

/// Frozen one-case enum: zero size, so Swift passes and returns nothing for it.
@frozen public enum DirectUnit {
    case only
}

/// The `inout` generic argument that keeps a function on the direct Swift-convention import.
public protocol DirectLaneHolder {
    var steps: Int32 { get set }
}

public struct DirectLaneCounter: DirectLaneHolder {
    public var steps: Int32
    public init(steps: Int32) { self.steps = steps }
}

/// A class argument that follows a zero-size enum, and a class value boxed into an `Any`.
public final class DirectLaneBox {
    private static var live: Int32 = 0

    public let value: Int

    public init(value: Int) {
        self.value = value
        Self.live += 1
    }

    deinit {
        Self.live -= 1
    }

    public static var liveCount: Int32 { live }
}

private func nextLane(_ lane: DirectLane) -> DirectLane {
    switch lane {
    case .idle: return .busy
    case .busy: return .done
    case .done: return .idle
    }
}

private func nextPhase(_ phase: DirectPhase) -> DirectPhase {
    switch phase {
    case .early: return .middle
    case .middle: return .late
    case .late: return .early
    }
}

private func nextByteLane(_ lane: DirectByteLane) -> DirectByteLane {
    switch lane {
    case .low: return .mid
    case .mid: return .high
    case .high: return .low
    }
}

private func describeAnyValue(_ value: Any) -> String {
    switch value {
    case let text as String: return "String:\(text)"
    case let number as Int: return "Int:\(number)"
    case let number as Int32: return "Int32:\(number)"
    case let flag as Bool: return "Bool:\(flag)"
    case let box as DirectLaneBox: return "Box:\(box.value)"
    default: return "Other:\(type(of: value))"
    }
}

// MARK: Direct Swift-convention import

/// Takes and returns a non-frozen enum: address in, indirect result out.
public func directAdvanceLane<H: DirectLaneHolder>(_ holder: inout H, _ lane: DirectLane) -> DirectLane {
    holder.steps += 1
    return nextLane(lane)
}

/// The raw value Swift sees for a non-frozen enum argument, so a test can tell case identity from the raw integer.
public func directLaneRawValue<H: DirectLaneHolder>(_ holder: inout H, _ lane: DirectLane) -> Int32 {
    holder.steps += 1
    return lane.rawValue
}

/// Takes and returns a one-byte frozen enum.
public func directAdvanceByteLane<H: DirectLaneHolder>(_ holder: inout H, _ lane: DirectByteLane) -> DirectByteLane {
    holder.steps += 1
    return nextByteLane(lane)
}

/// Takes and returns a frozen enum with no raw type: a one-byte tag the C# side reads as `int`.
public func directAdvancePhase<H: DirectLaneHolder>(_ holder: inout H, _ phase: DirectPhase) -> DirectPhase {
    holder.steps += 1
    return nextPhase(phase)
}

/// Advances a non-frozen enum in place: an `inout` enum is an address whatever the enum.
public func directCycleLane<H: DirectLaneHolder>(_ holder: inout H, _ lane: inout DirectLane) {
    holder.steps += 1
    lane = nextLane(lane)
}

/// Advances a frozen enum in place: Swift writes its one-byte tag through the address.
public func directCyclePhase<H: DirectLaneHolder>(_ holder: inout H, _ phase: inout DirectPhase) {
    holder.steps += 1
    phase = nextPhase(phase)
}

// A case floored above the running OS is refused before the direct call exactly as before a
// wrapper's: each carrier below hands Swift the value without the by-value enum argument's guard.
// The enums are EdgeCases/RuntimeAvailabilityGuard.swift's and EdgeCases/FlooredEnumInOut.swift's.

/// A non-frozen enum by value is an address: the raw value Swift received.
public func directFlooredCaseModeRawValue<H: DirectLaneHolder>(_ holder: inout H, _ mode: FlooredCaseMode) -> Int32 {
    holder.steps += 1
    return mode.rawValue
}

/// An `inout` Swift enum is the address of a buffer: the raw value Swift received, after which
/// Swift writes `.standard` back.
public func directFlooredCaseModeInOutRawValue<H: DirectLaneHolder>(_ holder: inout H, _ mode: inout FlooredCaseMode) -> Int32 {
    holder.steps += 1
    let received = mode.rawValue
    mode = .standard
    return received
}

/// An `inout` `@objc` enum is a reference to the caller's own value: the raw value Swift received,
/// after which Swift writes `.mid` back.
public func directFlooredObjCLevelInOutRawValue<H: DirectLaneHolder>(_ holder: inout H, _ level: inout FlooredObjCLevel) -> Int {
    holder.steps += 1
    let received = level.rawValue
    level = .mid
    return received
}

/// A zero-size enum between two integers: Swift reads `second` from the register after `first`.
public func directUnitBetween<H: DirectLaneHolder>(_ holder: inout H, _ first: Int, _ unit: DirectUnit, _ second: Int) -> Int {
    holder.steps += 1
    return first * 100 + second
}

/// A zero-size enum before a class reference.
public func directUnitBeforeBox<H: DirectLaneHolder>(_ holder: inout H, _ unit: DirectUnit, _ box: DirectLaneBox) -> Int {
    holder.steps += 1
    return box.value
}

/// Returns a zero-size enum: Swift returns nothing.
public func directUnitResult<H: DirectLaneHolder>(_ holder: inout H, _ steps: Int32) -> DirectUnit {
    holder.steps += steps
    return .only
}

/// A bare `Any` between the holder and an integer.
public func directDescribeAny<H: DirectLaneHolder>(_ holder: inout H, _ value: Any, _ tag: Int) -> String {
    holder.steps += 1
    return "\(describeAnyValue(value))#\(tag)"
}

/// Returns a bare `Any`.
public func directMakeAny<H: DirectLaneHolder>(_ holder: inout H, _ seed: Int) -> Any {
    holder.steps += 1
    return seed * 2
}

/// A struct whose method takes a bare `Any` (and `self` in the self register).
public struct DirectAnyRecord {
    public let summary: String

    public init(value: Any) {
        summary = describeAnyValue(value)
    }

    public func hydrate<H: DirectLaneHolder>(_ holder: inout H, backup: Any) -> String {
        holder.steps += 1
        return "\(summary)|\(describeAnyValue(backup))"
    }
}

private var lastEnvelopeSummary = ""

/// The summary the last `DirectAnyEnvelope` initializer recorded.
public func directAnyEnvelopeLastSummary() -> String { lastEnvelopeSummary }

/// A generic struct the wrapper cannot specialize (one parameter is an `Error`), whose initializer
/// consumes a bare `Any` over the direct Swift-convention import.
public struct DirectAnyEnvelope<Failure: Error> {
    public let summary: String

    public init(value: Any) {
        summary = describeAnyValue(value)
        lastEnvelopeSummary = summary
    }

    public func hydrate(backup: Any) -> String {
        "\(summary)|\(describeAnyValue(backup))"
    }
}

// MARK: Native thunk

/// A zero-size enum between two integers on a non-generic function.
public func thunkUnitBetween(_ first: Int, _ unit: DirectUnit, _ second: Int) -> Int {
    first * 100 + second
}

/// A zero-size enum before a class reference on a non-generic function.
public func thunkUnitBeforeBox(_ unit: DirectUnit, _ box: DirectLaneBox) -> Int {
    box.value
}

/// Returns a zero-size enum from a non-generic function.
public func thunkUnitResult(_ value: Int) -> DirectUnit {
    _ = value
    return .only
}

/// Takes and returns a one-byte frozen enum on a non-generic function.
public func thunkAdvanceByteLane(_ lane: DirectByteLane) -> DirectByteLane {
    nextByteLane(lane)
}
