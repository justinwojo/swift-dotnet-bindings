// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - A proxy that owns its value releases it once
//
// A Swift-vended `any ProxyDisposeReentryChild` arrives as a proxy that owns its existential
// container and releases it on Dispose. Setting the inherited `generation` runs on a copy, and the
// child then writes the result back: it takes the new value and destroys the old one. Destroying
// the old value runs the old sentinel's deinit, and that deinit calls back into C#, which disposes
// the very proxy whose write-back is running. The proxy used to destroy the old value while it was
// still the proxy's own, so the Dispose it triggered destroyed the same bytes a second time.
//
// The proxy's own setter and mutating methods hand Swift the container to store the result into.
// Swift's store destroys the old value in place before it writes the new one, and the old
// sentinel's deinit then disposes the proxy mid-store; a mutating witness that calls back into C#
// disposes it before the store even starts. Either way the Dispose released the old value, and the
// store released it again.
//
// Every value also holds one shared `ProxyDisposeReentryKept`, which a test reads the retain count
// of: a value released twice shows as a count below the starting one, and a value never released
// as one above it. Thousands of extra references keep that object alive through a double release,
// so the test reads a wrong count instead of crashing.

nonisolated(unsafe) private var proxyDisposeReentryHook: (() -> Void)?
nonisolated(unsafe) private var proxyDisposeReentrySentinelDeinits: Int32 = 0

/// A reference whose deinit runs the hook C# installed.
final class ProxyDisposeReentrySentinel {
    let id: Int32
    init(id: Int32) { self.id = id }
    deinit {
        proxyDisposeReentrySentinelDeinits += 1
        proxyDisposeReentryHook?()
    }
}

/// The reference every value shares; see the file comment.
final class ProxyDisposeReentryKept {
    init() {}
}

private let proxyDisposeReentryKept = ProxyDisposeReentryKept()
private let proxyDisposeReentryKeptGuard = [ProxyDisposeReentryKept](repeating: proxyDisposeReentryKept, count: 4096)

private func keptInstance() -> ProxyDisposeReentryKept {
    precondition(proxyDisposeReentryKeptGuard.count == 4096)
    return proxyDisposeReentryKept
}

public protocol ProxyDisposeReentryBase {
    /// Setting it replaces the value's sentinel, so the old sentinel's deinit runs once the old
    /// value is destroyed.
    var generation: Int32 { get set }
    /// Replaces the sentinel, then calls the hook directly, before Swift stores the value back.
    mutating func replace(generation: Int32)
}

public protocol ProxyDisposeReentryChild: ProxyDisposeReentryBase {
    func childTag() -> Int32
}

/// Two references: inline in the existential's buffer.
struct ProxyDisposeReentryInline: ProxyDisposeReentryChild {
    var sentinel: ProxyDisposeReentrySentinel
    let kept: ProxyDisposeReentryKept
    init(generation: Int32) {
        sentinel = ProxyDisposeReentrySentinel(id: generation)
        kept = keptInstance()
    }
    public var generation: Int32 {
        get { sentinel.id }
        set { sentinel = ProxyDisposeReentrySentinel(id: newValue) }
    }
    public mutating func replace(generation: Int32) {
        sentinel = ProxyDisposeReentrySentinel(id: generation)
        proxyDisposeReentryHook?()
    }
    public func childTag() -> Int32 { 1 }
}

/// Four words: boxed out of line.
struct ProxyDisposeReentryBoxed: ProxyDisposeReentryChild {
    var sentinel: ProxyDisposeReentrySentinel
    let kept: ProxyDisposeReentryKept
    let padding0: Int64
    let padding1: Int64
    init(generation: Int32) {
        sentinel = ProxyDisposeReentrySentinel(id: generation)
        kept = keptInstance()
        padding0 = 0x0101; padding1 = 0x0202
    }
    public var generation: Int32 {
        get { sentinel.id + Int32(truncatingIfNeeded: padding1 - 0x0202) }
        set { sentinel = ProxyDisposeReentrySentinel(id: newValue) }
    }
    public mutating func replace(generation: Int32) {
        sentinel = ProxyDisposeReentrySentinel(id: generation)
        proxyDisposeReentryHook?()
    }
    public func childTag() -> Int32 { 2 }
}

/// A class instance: the copy the setter runs on shares it.
final class ProxyDisposeReentryObject: ProxyDisposeReentryChild {
    var sentinel: ProxyDisposeReentrySentinel
    let kept: ProxyDisposeReentryKept
    init(generation: Int32) {
        sentinel = ProxyDisposeReentrySentinel(id: generation)
        kept = keptInstance()
    }
    public var generation: Int32 {
        get { sentinel.id }
        set { sentinel = ProxyDisposeReentrySentinel(id: newValue) }
    }
    public func replace(generation: Int32) {
        sentinel = ProxyDisposeReentrySentinel(id: generation)
        proxyDisposeReentryHook?()
    }
    public func childTag() -> Int32 { 3 }
}

/// A class-bound protocol: its proxy holds the instance, which a setter cannot replace, so the copy
/// Swift's setter forwarder stores back holds a reference of its own to the same instance.
public protocol ProxyDisposeReentryClassBound: AnyObject {
    /// Replaces the instance's sentinel, then calls the hook directly.
    var generation: Int32 { get set }
}

final class ProxyDisposeReentryClassBoundObject: ProxyDisposeReentryClassBound {
    var sentinel: ProxyDisposeReentrySentinel
    let kept: ProxyDisposeReentryKept
    init(generation: Int32) {
        sentinel = ProxyDisposeReentrySentinel(id: generation)
        kept = keptInstance()
    }
    var generation: Int32 {
        get { sentinel.id }
        set {
            sentinel = ProxyDisposeReentrySentinel(id: newValue)
            proxyDisposeReentryHook?()
        }
    }
}

public func makeProxyDisposeReentryClassBound(generation: Int32) -> any ProxyDisposeReentryClassBound {
    ProxyDisposeReentryClassBoundObject(generation: generation)
}

/// kind 0: inline value, 1: boxed value, otherwise a class instance.
public func makeProxyDisposeReentryChild(kind: Int32, generation: Int32) -> any ProxyDisposeReentryChild {
    switch kind {
    case 0: return ProxyDisposeReentryInline(generation: generation)
    case 1: return ProxyDisposeReentryBoxed(generation: generation)
    default: return ProxyDisposeReentryObject(generation: generation)
    }
}

/// The same values typed as the base, whose proxy holds them directly.
public func makeProxyDisposeReentryBase(kind: Int32, generation: Int32) -> any ProxyDisposeReentryBase {
    switch kind {
    case 0: return ProxyDisposeReentryInline(generation: generation)
    case 1: return ProxyDisposeReentryBoxed(generation: generation)
    default: return ProxyDisposeReentryObject(generation: generation)
    }
}

/// Every sentinel deinit from now on calls `hook`.
public func installProxyDisposeReentryHook(_ hook: @escaping () -> Void) {
    proxyDisposeReentryHook = hook
}

public func removeProxyDisposeReentryHook() {
    proxyDisposeReentryHook = nil
}

public func proxyDisposeReentrySentinelDeinitCount() -> Int32 { proxyDisposeReentrySentinelDeinits }

/// The shared reference's retain count; see the file comment.
public func proxyDisposeReentryKeptRetains() -> Int { Int(_getRetainCount(keptInstance())) }
