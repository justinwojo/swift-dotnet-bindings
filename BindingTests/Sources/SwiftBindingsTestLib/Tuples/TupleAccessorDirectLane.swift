// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// Tuple-typed properties and subscripts read through the direct Swift-convention getter: the parent
// is a generic struct the wrapper cannot specialize (its parameter is an `Error`). An address-only
// element (a non-frozen struct, an existential with a witness table, a bare `Any`) is returned
// through its own leading indirect-result pointer while the loadable rest comes back in registers,
// the split `directTrackedLabelPair` and its siblings in `TupleElementOwnership.swift` show for
// functions. An Optional of such a tuple is one indirect result wider than the word the direct
// getter reserves, so it is declared as a stub that throws. The all-loadable subscript is the
// control that stays bound.
//
// The direct lane returns an all-integer tuple by value, in the registers Swift lowers it to; the
// import carries it in a sequential struct of its elements, since a ValueTuple is laid out
// automatically and only Mono marshals one. A tuple of floats has no such carrier, and a tuple
// parameter none at all (Swift passes each element as its own argument), so neither is bound.

public struct DirectTupleAccessorHost<Failure: Error> {
    public init() {}

    public var trackedLabelPair: (TupleTrackedLabel, Int32) {
        (TupleTrackedLabel(text: "accessor", tag: 41), 82)
    }

    public var taggedRefPair: (any TupleTagged, Int) {
        (TupleTaggedRef(tag: 43), 44)
    }

    public var trackedAnyPair: (Any, Int32) {
        (TrackedRef(tag: 45), 45)
    }

    public var trackedLabelPairOrNil: (TupleTrackedLabel, Int32)? {
        (TupleTrackedLabel(text: "optional", tag: 46), 92)
    }

    public subscript(labelAt index: Int32) -> (TupleTrackedLabel, Int32) {
        (TupleTrackedLabel(text: "subscript", tag: index), index * 2)
    }

    public subscript(taggedAt index: Int) -> (any TupleTagged, Int) {
        (TupleTaggedRef(tag: Int32(index)), index + 1)
    }

    public subscript(anyAt index: Int32) -> (Any, Int32) {
        (TrackedRef(tag: index), index)
    }

    // `Int`, not `Int32`: C# names every subscript `this[...]`, so a second `Int32` index would push
    // the control below off the indexer.
    public subscript(optionalLabelAt index: Int) -> (TupleTrackedLabel, Int32)? {
        index < 0 ? nil : (TupleTrackedLabel(text: "optional-subscript", tag: Int32(index)), Int32(index))
    }

    public subscript(pairAt index: Int32) -> (Int32, Int32) {
        (index, index * 3)
    }

    // Padded on purpose: the Int32 after the Int64 takes a word of its own.
    public func widened(_ narrow: Int32, _ wide: Int64) -> (Int64, Int32) {
        (wide * 2, narrow + 1)
    }

    public func sum(of pair: (Int32, Int32)) -> Int32 {
        pair.0 + pair.1
    }

    public func halves(of value: Double) -> (Double, Double) {
        (value / 2, value / 4)
    }
}
