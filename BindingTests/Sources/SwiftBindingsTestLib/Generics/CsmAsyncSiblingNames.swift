// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Async generic methods whose concrete specializations close to one C# signature per conformer:
// `load(by:)` beside `load(from:)` differ only by an argument label, and `fetch(_:)` beside
// `fetchAsync(_:)` differ only by the `Async` suffix C# adds to an async member. An async generic
// member binds only through its concrete specializations (the open-generic form is routed to them),
// so each specialization is the member's only surface, and each must bind under a name of its own
// (from its labels, then its parameter types), never a numeric suffix.
//
// `CsmAsyncSiblingBox` is the same collision on a generic parent's async methods, which specialize
// per parent conformer rather than per method generic.
//
// Every method returns a distinct base plus the key's value, so a C# call that binds the wrong
// sibling or the wrong conformer fails.

public protocol CsmAsyncSiblingKey {
    var siblingValue: Int32 { get }
}

public struct CsmAsyncAlphaKey: CsmAsyncSiblingKey {
    public let value: Int32
    public var siblingValue: Int32 { value }
    public init(value: Int32) { self.value = value }
}

public struct CsmAsyncBetaKey: CsmAsyncSiblingKey {
    public let value: Int32
    public var siblingValue: Int32 { value * 10 }
    public init(value: Int32) { self.value = value }
}

public final class CsmAsyncSiblingStore {
    public init() {}

    public func load<K: CsmAsyncSiblingKey>(by key: K) async -> Int32 {
        await Task.yield()
        return 1000 + key.siblingValue
    }

    public func load<K: CsmAsyncSiblingKey>(from key: K) async -> Int32 {
        await Task.yield()
        return 2000 + key.siblingValue
    }

    public func fetch<K: CsmAsyncSiblingKey>(_ key: K) async -> Int32 {
        await Task.yield()
        return 3000 + key.siblingValue
    }

    public func fetchAsync<K: CsmAsyncSiblingKey>(_ key: K) async -> Int32 {
        await Task.yield()
        return 4000 + key.siblingValue
    }
}

/// A second type declaring `load(by:)` over the same conformers: its specializations close to the
/// same C# signature as `CsmAsyncSiblingStore`'s, on another type, so neither may keep the other's out.
public final class CsmAsyncSiblingMirror {
    public init() {}

    public func load<K: CsmAsyncSiblingKey>(by key: K) async -> Int32 {
        await Task.yield()
        return 5000 + key.siblingValue
    }
}

/// An ordinary async method that shares its name with a property: C# moves the method off the
/// property's name (`LoadFromMethodAsync`). `load(from:)`, named `LoadFrom` apart from `load(by:)` by
/// its label, steps around the property the same way, as its open-generic form does, so over Beta it
/// declares `LoadFromMethodAsync`; over Alpha that signature is the ordinary method's, and the
/// specialization is named by its parameter (`LoadFromWithKAsync`), never refused.
public final class CsmAsyncPropertyNameStore {
    public init() {}

    public var loadFrom: Int32 { 9 }

    public func loadFrom(_ key: CsmAsyncAlphaKey) async -> Int32 {
        await Task.yield()
        return 6000 + key.siblingValue
    }

    public func load<K: CsmAsyncSiblingKey>(by key: K) async -> Int32 {
        await Task.yield()
        return 7000 + key.siblingValue
    }

    public func load<K: CsmAsyncSiblingKey>(from key: K) async -> Int32 {
        await Task.yield()
        return 8000 + key.siblingValue
    }
}

/// A generic parent's async methods, specialized per parent conformer into one extension class
/// (`DonationItem` and its hinted conformers come from PatParentAsyncVoidMethods.swift): every
/// method takes one `String`, so `describe(by:)`, `describe(from:)` and `describe(_:)` all close to
/// `DescribeAsync(string)` and must be named apart. `describeAsync(_:)` closes there too: the
/// shared method name drops its `Async` before adding one, so it is named `DescribeAsyncWithStringAsync`
/// (it was `DescribeAsyncAsync`, kept as an obsolete forwarder).
public struct CsmAsyncSiblingBox<Item: DonationItem> {
    public let base: Int32
    public init(base: Int32) { self.base = base }

    public func describe(by key: String) async -> Int32 {
        await Task.yield()
        return base + 1000 + Int32(key.utf8.count)
    }

    public func describe(from key: String) async -> Int32 {
        await Task.yield()
        return base + 2000 + Int32(key.utf8.count)
    }

    public func describeAsync(_ key: String) async -> Int32 {
        await Task.yield()
        return base + 3000 + Int32(key.utf8.count)
    }

    public func describe(_ key: String) async -> Int32 {
        await Task.yield()
        return base + 4000 + Int32(key.utf8.count)
    }
}

public func makeStringCsmAsyncSiblingBox(base: Int32) -> CsmAsyncSiblingBox<StringDonationItem> {
    CsmAsyncSiblingBox<StringDonationItem>(base: base)
}

public func makeIntCsmAsyncSiblingBox(base: Int32) -> CsmAsyncSiblingBox<IntDonationItem> {
    CsmAsyncSiblingBox<IntDonationItem>(base: base)
}
