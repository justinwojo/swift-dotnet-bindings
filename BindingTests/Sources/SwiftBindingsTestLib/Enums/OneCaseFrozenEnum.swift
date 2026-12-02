// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// A frozen enum with a single case has no size: Swift passes nothing for it and stores nothing
// for it. Its members still take `self`, and an `inout` of it is still an address. These shapes
// check that a binding calls through them without shifting the arguments that follow.

/// A one-case frozen enum with instance members.
@frozen public enum SoleCaseMarker {
    case only

    /// A computed property: `self` is the only input.
    public var code: Int32 { 41 }

    /// An instance method with two arguments, so a shifted argument shows in the result.
    public func combined(_ first: Int32, _ second: Int32) -> Int32 { first * 100 + second }

    /// A method whose parameter is named `value`, the name a generated case conversion once used
    /// for its own local.
    public func scaled(_ value: Int32) -> Int32 { value * 3 }
}

/// An `inout` one-case enum followed by an integer the result is computed from.
public func soleCaseMarkerTouch(_ marker: inout SoleCaseMarker, _ value: Int32) -> Int32 {
    marker = .only
    return value + 1
}

/// The same shape on the direct Swift-convention import: the function's own generic `inout`
/// argument keeps it off the wrapper.
public func soleCaseMarkerTouchDirect<T>(_ holder: inout T, _ marker: inout SoleCaseMarker, _ value: Int32) -> Int32 {
    marker = .only
    return value + 2
}
