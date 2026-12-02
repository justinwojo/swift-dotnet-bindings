// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// MARK: - Unrelated protocols that clash on one carrier
//
// A C# implementation of a Swift protocol reaches Swift through a carrier class the wrapper
// conforms to the protocol. Two protocols that no type has to conform to together can still
// clash on one carrier: a property and a same-named method (`var reading` beside
// `func reading()`), or a property of the same name and another type. Swift rejects both on one
// class, so each protocol that clashes with another, unrelated, protocol gets its own carrier,
// and each one's C# implementations are called from Swift.

/// Declares the member as a property.
public protocol CarrierClashGauge {
    var carrierReading: Int32 { get }
}

/// Declares the member as a method, and is unrelated to `CarrierClashGauge`.
public protocol CarrierClashProbe {
    func carrierReading() -> Int32
}

/// Refines the method side: it shares its parent's carrier.
public protocol CarrierClashScaledProbe: CarrierClashProbe {
    func carrierScale() -> Int32
}

/// Declares `carrierValue` as `Int32`.
public protocol CarrierClashCount {
    var carrierValue: Int32 { get }
}

/// Declares `carrierValue` as `String`, and is unrelated to `CarrierClashCount`.
public protocol CarrierClashLabel {
    var carrierValue: String { get }
}

/// Declares `level` as a property, beside the module's `readonly` protocol, which declares
/// `func level()`.
public protocol CarrierClashLevelHolder {
    var level: Int { get }
}

public func carrierClashReadGauge(_ gauge: any CarrierClashGauge) -> Int32 { gauge.carrierReading }

public func carrierClashReadProbe(_ probe: any CarrierClashProbe) -> Int32 { probe.carrierReading() }

/// Reads the inherited requirement and the refinement's own one.
public func carrierClashReadScaledProbe(_ probe: any CarrierClashScaledProbe) -> Int32 {
    probe.carrierReading() * probe.carrierScale()
}

/// Reads the refinement as its parent: the parent's witness on the refinement's carrier.
public func carrierClashReadScaledAsProbe(_ probe: any CarrierClashScaledProbe) -> Int32 {
    carrierClashReadProbe(probe)
}

public func carrierClashReadCount(_ value: any CarrierClashCount) -> Int32 { value.carrierValue }

public func carrierClashReadLabel(_ value: any CarrierClashLabel) -> String { value.carrierValue }

public func carrierClashReadLevel(_ holder: any CarrierClashLevelHolder) -> Int { holder.level }

/// Swift conformers, so the forward read is covered too.
public struct CarrierClashSwiftProbe: CarrierClashScaledProbe {
    public init() {}
    public func carrierReading() -> Int32 { 6 }
    public func carrierScale() -> Int32 { 7 }
}

public func carrierClashMakeProbe() -> any CarrierClashScaledProbe { CarrierClashSwiftProbe() }
