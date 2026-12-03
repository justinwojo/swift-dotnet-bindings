// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Generic siblings constrained to different protocols: `pick<K: CsmCrossByName>(by:)` beside
// `pick<K: CsmCrossByIndex>(from:)`. A key conforming to both protocols closes both to one C#
// signature, `Pick(CsmCrossBothKey)`, so the second must bind under a name of its own (its labels,
// `PickFrom`) rather than lose its specialization to the first. A key conforming to only one
// protocol closes only that sibling and keeps the plain name. The async pair is the same collision
// on the async lane.
//
// Each method returns a distinct base plus the value its protocol reads, and the two protocols read
// different values of the same key, so a call that binds the wrong sibling fails.

public protocol CsmCrossByName {
    var crossName: Int32 { get }
}

public protocol CsmCrossByIndex {
    var crossIndex: Int32 { get }
}

public struct CsmCrossBothKey: CsmCrossByName, CsmCrossByIndex {
    public let value: Int32
    public var crossName: Int32 { value }
    public var crossIndex: Int32 { value * 10 }
    public init(value: Int32) { self.value = value }
}

public struct CsmCrossNameKey: CsmCrossByName {
    public let value: Int32
    public var crossName: Int32 { value }
    public init(value: Int32) { self.value = value }
}

public struct CsmCrossIndexKey: CsmCrossByIndex {
    public let value: Int32
    public var crossIndex: Int32 { value * 10 }
    public init(value: Int32) { self.value = value }
}

public final class CsmCrossConstraintStore {
    public init() {}

    public func pick<K: CsmCrossByName>(by key: K) -> Int32 {
        return 1000 + key.crossName
    }

    public func pick<K: CsmCrossByIndex>(from key: K) -> Int32 {
        return 2000 + key.crossIndex
    }

    public func load<K: CsmCrossByName>(by key: K) async -> Int32 {
        await Task.yield()
        return 3000 + key.crossName
    }

    public func load<K: CsmCrossByIndex>(from key: K) async -> Int32 {
        await Task.yield()
        return 4000 + key.crossIndex
    }
}
