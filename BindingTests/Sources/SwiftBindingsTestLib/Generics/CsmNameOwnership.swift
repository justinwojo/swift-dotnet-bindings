// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Which member owns a name when a concrete specialization takes the shared method name
// (`dispose` becomes `DisposeSwift`, a name a property holds moves to `…Method`) and keeps the
// name it had as an obsolete forwarder. Reuses the keys of CsmCrossConstraintSiblings.swift and the
// `AttributeKind` conformers of Existentials.swift.
//
// - CsmDisposeOverloads: `dispose(by:)` and `dispose(from:)` over `AttributeKind`, a protocol with
//   an associated type, so the specializations are their only surface. Both close to one signature
//   per conformer, so the second is named by its labels (`DisposeFrom`). The first moves to
//   `DisposeSwift` and keeps `Dispose` as its forwarder: its sibling declares `DisposeFrom`, not
//   `Dispose`.
// - CsmDisposeBesideConcrete: a non-generic `dispose(with:)` declares `DisposeSwift(CsmCrossNameKey)`,
//   so the specialization of `dispose(by:)` for that key keeps `Dispose`; for the other key it moves
//   to `DisposeSwift` with a forwarder.
// - CsmLaneSiblings: an async `pick(from:)` declared before a synchronous `pick(by:)` under another
//   constraint never contends for the synchronous name, so `pick(by:)` stays `Pick`.
// - CsmAsyncFormerNameStore: a `load` property moves the async specialization of `load(_:)` to
//   `LoadMethodAsync`; an ordinary `loadAsync(_:other:)` declares `LoadAsync` with two parameters
//   and leaves the one-parameter `LoadAsync` forwarder alone.
//
// Each method returns its own base plus a value read from its argument, so a call that reaches the
// wrong member fails.

public final class CsmDisposeOverloads {
    public init() {}

    public func dispose<A: AttributeKind>(by attribute: A) -> Int32 {
        return 5000 + Int32(attribute.label.count)
    }

    public func dispose<A: AttributeKind>(from attribute: A) -> Int32 {
        return 6000 + Int32(attribute.label.count)
    }
}

public final class CsmDisposeBesideConcrete {
    public init() {}

    public func dispose(with key: CsmCrossNameKey) -> Int32 {
        return 7000 + key.crossName
    }

    public func dispose<K: CsmCrossByName>(by key: K) -> Int32 {
        return 8000 + key.crossName
    }
}

public final class CsmLaneSiblings {
    public init() {}

    public func pick<K: CsmCrossByIndex>(from key: K) async -> Int32 {
        await Task.yield()
        return 1100 + key.crossIndex
    }

    public func pick<K: CsmCrossByName>(by key: K) -> Int32 {
        return 1200 + key.crossName
    }
}

public final class CsmAsyncFormerNameStore {
    public init() {}

    public var load: Int32 { 9 }

    public func load<K: CsmCrossByName>(_ key: K) async -> Int32 {
        await Task.yield()
        return 1300 + key.crossName
    }

    public func loadAsync(_ first: Int32, other: Int32) async -> Int32 {
        await Task.yield()
        return 1400 + first + other
    }
}
