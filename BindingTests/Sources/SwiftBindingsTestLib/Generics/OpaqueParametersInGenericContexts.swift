// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// MARK: - Opaque parameters inside a generic signature, and tuple where-clauses
//
// A `some P` parameter adds an unnamed generic parameter to the declaration's canonical generic
// signature. In a context that already has a generic signature (a generic type's extension, or a
// method with its own generic parameters) the ABI descriptor's sugared signature names only the
// explicit parameters, so the two counts differ. The generator used to throw on that mismatch and
// drop the whole declaration at ingestion, recorded nowhere a consumer looks. A where-clause that
// pins an associated type to a tuple (`S.Pair == (Int32, Int32)`) was dropped too, because the
// constraint splitter cut the clause at the tuple's comma.

/// Single-requirement protocol the opaque parameters below are constrained to.
public protocol OpaqueWeighable {
    var weight: Int32 { get }
}

public struct OpaqueWeight: OpaqueWeighable {
    public let weight: Int32

    public init(weight: Int32) {
        self.weight = weight
    }
}

/// Generic type whose extension members take opaque parameters: their canonical signature is
/// `<Unit, τ_1_0>` while the sugared one names only `Unit`.
public struct OpaqueScale<Unit> {
    public var unit: Unit

    public init(unit: Unit) {
        self.unit = unit
    }
}

extension OpaqueScale {
    /// `some P` directly.
    public func weigh(_ item: some OpaqueWeighable) -> Int32 {
        item.weight
    }

    /// `some P` inside an array.
    public func weighAll(_ items: [some OpaqueWeighable]) -> Int32 {
        items.reduce(0) { $0 + $1.weight }
    }

    /// `some P` inside an optional.
    public func weighIfPresent(_ item: (some OpaqueWeighable)?) -> Int32 {
        item?.weight ?? -1
    }

    /// An explicit method generic beside an opaque one: canonical `<Unit, τ_1_0, τ_1_1>`,
    /// sugared `<Unit, Other>`.
    public func weighPair<Other: OpaqueWeighable>(_ other: Other, _ item: some OpaqueWeighable) -> Int32 {
        other.weight * 100 + item.weight
    }
}

/// A free function with an explicit generic parameter and an opaque one.
public func opaqueWeighDifference<Reference: OpaqueWeighable>(_ reference: Reference, _ item: some OpaqueWeighable) -> Int32 {
    reference.weight - item.weight
}

// MARK: Tuple where-clause

/// A protocol whose associated type a where-clause pins to a tuple.
public protocol PairedSource {
    associatedtype Pair
    var pair: Pair { get }
}

public struct TuplePairedSource: PairedSource {
    public let first: Int32
    public let second: Int32

    public init(first: Int32, second: Int32) {
        self.first = first
        self.second = second
    }

    public var pair: (Int32, Int32) { (first, second) }
}

public struct TuplePinnedReader {
    public init() {}

    /// `where S.Pair == (Int32, Int32)`: only a conformer whose pair is that tuple can be passed.
    public func sum<S: PairedSource>(_ source: S) -> Int32 where S.Pair == (Int32, Int32) {
        source.pair.0 + source.pair.1
    }
}
