// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Enum cases that share a base name
// Pattern: Swift lets an enum declare `case rect(width: Int)` beside `case rect(height: Int)`. The
// binding named cases by base name alone, so every member of such a family took the same C# name and
// the generated enum did not compile, which cost the whole module. Each case is now named from its
// labels: `RectWidth`, `RectHeight`; the one unlabeled member keeps the bare `Rect`.

/// Frozen: tags follow declaration order and values are built inline, so every case is bindable.
@frozen
public enum CaseFamilyFrozenRect {
    case rect(Int)
    case rect(width: Int)
    case rect(height: Int)
    case none

    /// Swift's own description, which spells the case's payload labels: a pattern match cannot tell
    /// same-named cases apart, so this is how the tests see which case a value holds.
    public var summary: String { String(describing: self) }
}

/// Frozen, with a URL payload. The binding reads a URL back through a Swift case pattern, and no
/// pattern can name one of two cases that share a base name (`.link` is ambiguous whatever labels
/// follow), so neither case has a reader; both factories and the tag bind.
@frozen
public enum CaseFamilyFrozenLink {
    case link(URL)
    case link(primary: URL)

    public var summary: String { String(describing: self) }
}

/// Non-frozen. `tone(level:)` and `tone(gain:)` have different payload types and so different case
/// symbols; both bind. `circle(radius:)` and `circle(diameter:)` share the payload type `Double`, and
/// Swift does not mangle case labels, so the library exports one case symbol for the two: neither
/// can be built or recognised from outside the module, and the binding names neither.
public enum CaseFamilySetting {
    case tone(level: Int)
    case tone(gain: Double)
    case circle(radius: Double)
    case circle(diameter: Double)

    /// Swift's own description, which spells the case's payload labels: a pattern match cannot tell
    /// same-named cases apart, so this is how the tests see which case a value holds.
    public var summary: String { String(describing: self) }
}

/// A value of one of the two unnamed cases, built inside the library.
public func makeCaseFamilyCircle(radius: Double) -> CaseFamilySetting {
    .circle(radius: radius)
}
