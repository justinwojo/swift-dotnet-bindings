// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// Raw-value enums bound in direct mode: generated from the device slice with no Swift wrapper
// library, so every call goes straight to this module's own symbols and no `SBW_` @_cdecl helper
// exists. Their raw values are deliberately not their case ordinals, so a case accessor that builds
// its case from `FromRawValue(ordinal)` misses (or lands on the wrong case) instead of passing by
// coincidence. The resilient and text enums' Swift-side readers report what Swift sees in a value
// built in C#; the frozen enum crosses only through its own initializer, since a frozen enum passed
// or returned by value travels in registers, which this mode does not lower.

/// Frozen: clients see its one-byte layout, and `init(rawValue:)` returns `Optional<Self>` in one byte.
@frozen public enum DirectFrozenScale: Double {
    case half = 0.5
    case whole = 1.0
    case twice = 2.0
}

/// Resilient: `init(rawValue:)` returns `Optional<Self>` indirectly.
public enum DirectResilientScale: Double {
    case quarter = 0.25
    case triple = 3.0
    case tenth = 0.1
}

/// A text raw value, whose conversion would need a wrapper direct mode does not have.
public enum DirectTextLabel: String {
    case first = "first-raw"
    case second = "second-raw"
}

public func directResilientScaleValue(_ scale: DirectResilientScale) -> Double { scale.rawValue }
public func directTextLabelCode(_ label: DirectTextLabel) -> Int {
    switch label {
    case .first: return 1
    case .second: return 2
    }
}

public func makeDirectResilientScaleTenth() -> DirectResilientScale { .tenth }
public func makeDirectTextLabelSecond() -> DirectTextLabel { .second }
