// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// MARK: - A subclass overload beside an inherited witness
//
// The base class witnesses the requirement `scale(by:)`. The subclass adds `scale(times:)`, which
// has the same base name and types but another argument label: in Swift it is an overload, and the
// subclass's witness for the requirement is still the base class's `scale(by:)`. Both project to
// the same C# name and signature, so the subclass's C# member must not take the requirement.

public protocol DerivedOverloadScaling {
    func scale(by factor: Int32) -> Int32
}

public class DerivedOverloadBase: DerivedOverloadScaling {
    public init() {}
    public func scale(by factor: Int32) -> Int32 { factor * 10 }
}

public final class DerivedOverloadChild: DerivedOverloadBase {
    public override init() { super.init() }
    public func scale(times factor: Int32) -> Int32 { factor * 2 }
}

/// What Swift returns for `scale(by:)` called through the protocol.
public func derivedOverloadScaleThroughProtocol(_ scaler: any DerivedOverloadScaling, factor: Int32) -> Int32 {
    scaler.scale(by: factor)
}

/// The same shape with a protocol-extension default for the requirement, which a subclass of a
/// conformer relying on the default also relies on.
public protocol DerivedOverloadDefaulted {
    func shift(by amount: Int32) -> Int32
}

extension DerivedOverloadDefaulted {
    public func shift(by amount: Int32) -> Int32 { amount + 100 }
}

public class DerivedOverloadDefaultedBase: DerivedOverloadDefaulted {
    public init() {}
}

public final class DerivedOverloadDefaultedChild: DerivedOverloadDefaultedBase {
    public override init() { super.init() }
    public func shift(times amount: Int32) -> Int32 { amount * 3 }
}

/// What Swift returns for `shift(by:)` called through the protocol.
public func derivedOverloadShiftThroughProtocol(_ value: any DerivedOverloadDefaulted, amount: Int32) -> Int32 {
    value.shift(by: amount)
}
