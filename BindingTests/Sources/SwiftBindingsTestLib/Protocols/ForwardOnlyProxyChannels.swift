// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Forward-only proxy reference channels (plain, non-constrained protocol)
//
// `Boxable` is a PLAIN protocol — no associated type, no generic parameter — used as a
// bare `any Boxable`. Its `init()` requirement makes EveryProtocol unable to conform (a
// universal proxy cannot synthesize an initializer), so C#→Swift reverse dispatch is
// impossible. Every other requirement is forward-dispatchable, so the generator still
// emits `BoxableProxy` as a FORWARD-ONLY (read-only) proxy:
//
//   * PRODUCE (return / property-get / subscript-get / enum-payload-read / async result /
//     closure argument / closure return): Swift hands C# an `any Boxable`, wrapped in a
//     container-backed `BoxableProxy` whose members forward-dispatch to the Swift value.
//     Every channel below returns the value Swift put there.
//   * CONSUME (parameter / array element / closure-return / enum-case / property-set):
//     a Swift-vended conformer round-trips. A C#-authored conformer cannot — the proxy's
//     `BoxableProxy(IBoxable)` constructor throws NotSupportedException — so each
//     consuming member carries the SB0008 consume-degrade warning (property and
//     subscript setters, which cannot carry an attribute, record a report row instead).
//
// The suppressed-proxy twin of every channel lives in SuppressedProxyChannels.swift on
// `Sealable`, whose extra `@convention(c)` requirement rules out the forward proxy too.

/// Plain protocol with an `init()` requirement → EveryProtocol conformance skipped →
/// `BoxableProxy` forward-only. The interface `IBoxable` and the proxy class are both
/// emitted; only the reverse (C#-implements) direction is gone.
public protocol Boxable {
    init()
    func boxedValue() -> Int32
}

/// Concrete conformer. Its own witness table for `Boxable` is emitted, so a C# value of
/// this type can be boxed to `any Boxable` directly.
public struct BoxableIntCell: Boxable {
    private let v: Int32
    public init() { self.v = 0 }
    public init(value: Int32) { self.v = value }
    public func boxedValue() -> Int32 { v }
}

// MARK: CONSUME — method parameter

public func acceptBoxable(_ value: any Boxable) -> Int32 {
    return value.boxedValue()
}

// MARK: PRODUCE — method return

public func makeBoxable(_ seed: Int32) -> any Boxable {
    return BoxableIntCell(value: seed)
}

// MARK: CONSUME — array element conversion (collection parameter)

public func sumBoxables(_ values: [any Boxable]) -> Int32 {
    return values.reduce(0) { $0 + $1.boxedValue() }
}

// MARK: PRODUCE — array element return

public func makeBoxables(_ seeds: [Int32]) -> [any Boxable] {
    return seeds.map { BoxableIntCell(value: $0) }
}

// MARK: CONSUME — closure return marshalling

/// Invokes a C#-supplied factory closure returning `any Boxable`. A Swift-vended value
/// returned from the closure round-trips.
public func applyBoxableFactory(_ make: () -> any Boxable) -> Int32 {
    return make().boxedValue()
}

// MARK: CONSUME (set) + PRODUCE (get) — property channel

/// Existential property. `currentValue()` is a non-existential read-back for the setter.
public final class BoxableHolder {
    private var stored: any Boxable
    public init() { stored = BoxableIntCell(value: 0) }
    public var boxable: any Boxable {
        get { stored }
        set { stored = newValue }
    }
    public func currentValue() -> Int32 { stored.boxedValue() }
}

// MARK: CONSUME (case construction) + PRODUCE (payload read) — enum channel

public enum BoxableCarrier {
    case empty
    case boxed(any Boxable)
    public func payloadValue() -> Int32 {
        switch self {
        case .empty: return -1
        case .boxed(let b): return b.boxedValue()
        }
    }
}

// MARK: PRODUCE — async existential return (scalar)

public func makeBoxableAsync(_ seed: Int32) async -> any Boxable {
    return BoxableIntCell(value: seed)
}

// MARK: PRODUCE — async COLLECTION existential return

public func makeManyBoxablesAsync(_ seed: Int32) async -> [any Boxable] {
    return [BoxableIntCell(value: seed), BoxableIntCell(value: seed + 1)]
}

// MARK: PRODUCE — bound-generic enum payload ([any Boxable] / Optional<any Boxable>)

public enum BoxableBoundCarrier {
    case none
    case many([any Boxable])
    case maybe((any Boxable)?)
    public func count() -> Int32 {
        switch self {
        case .none: return 0
        case .many(let xs): return Int32(xs.count)
        case .maybe(let x): return x == nil ? 0 : 1
        }
    }
}

// MARK: CONSUME (set) + PRODUCE (get) — container-wrapped existential property

public final class OptionalBoxableHolder {
    private var stored: (any Boxable)?
    public init() { stored = nil }
    public var maybeBoxable: (any Boxable)? {
        get { stored }
        set { stored = newValue }
    }
    public func hasValue() -> Bool { stored != nil }
}

// MARK: PRODUCE — closure ARG any Boxable (Swift→C# callback)

/// Hands a C#-supplied callback a Swift-vended `any Boxable` holding 7.
public func runBoxableConsumer(_ cb: (any Boxable) -> Void) {
    cb(BoxableIntCell(value: 7))
}

// MARK: PRODUCE — THROWING closure ARG any Boxable

/// Hands a C#-supplied throwing callback a Swift-vended `any Boxable` holding 15.
public func runThrowingBoxableConsumer(_ cb: (any Boxable) throws -> Void) throws {
    try cb(BoxableIntCell(value: 15))
}

// MARK: PRODUCE — closure RETURN any Boxable (Swift closure as a C# delegate)

public func boxableProducer() -> () -> any Boxable {
    return { BoxableIntCell(value: 9) }
}

// MARK: PRODUCE — closure RETURN any Boxable with a struct parameter

public struct BoxableTag {
    public let n: Int32
    public init(n: Int32) { self.n = n }
}
public func boxableProducerWithParam() -> (BoxableTag) -> any Boxable {
    return { tag in BoxableIntCell(value: tag.n) }
}

// MARK: PRODUCE — throwing closure RETURN any Boxable

public func throwingBoxableProducer() -> () throws -> any Boxable {
    return { BoxableIntCell(value: 11) }
}

// MARK: PRODUCE — closure ARG any Boxable on an INDIRECT-return callback

/// The `Int32?` return forces the indirect-return callback emitter; the C# callback
/// receives a Swift-vended `any Boxable` holding 13.
public func runIndirectBoxableConsumer(_ cb: (any Boxable) -> Int32?) -> Int32 {
    return cb(BoxableIntCell(value: 13)) ?? -1
}

// MARK: PRODUCE — reverse-dispatch-capable protocol vending `any Boxable` (proxy method + property)

/// `BoxableVending` has no `init()` requirement, so its own proxy is a full proxy. Its
/// forward-dispatch bodies read back an `any Boxable` (scalar and collection) and wrap it
/// in the forward-only `BoxableProxy`.
public protocol BoxableVending {
    func vendBoxable() -> any Boxable
    var currentBoxable: any Boxable { get }
    func vendManyBoxables() -> [any Boxable]
    var allBoxables: [any Boxable] { get }
}

public struct BoxableVendingImpl: BoxableVending {
    private let seed: Int32
    public init(seed: Int32) { self.seed = seed }
    public func vendBoxable() -> any Boxable { BoxableIntCell(value: seed) }
    public var currentBoxable: any Boxable { BoxableIntCell(value: seed) }
    public func vendManyBoxables() -> [any Boxable] { [BoxableIntCell(value: seed), BoxableIntCell(value: seed + 1)] }
    public var allBoxables: [any Boxable] { [BoxableIntCell(value: seed)] }
}

public func makeBoxableVending(_ seed: Int32) -> any BoxableVending {
    return BoxableVendingImpl(seed: seed)
}

// MARK: PRODUCE — subscripts returning [any Boxable] and any Boxable

/// Collection-valued subscript: every element holds its index.
public final class BoxableShelf {
    private let cells: [BoxableIntCell]
    public init(count: Int32) { self.cells = (0..<max(0, count)).map { BoxableIntCell(value: $0) } }
    public subscript(group: Int32) -> [any Boxable] {
        return cells
    }
}

/// Scalar existential subscript returning the seeded cell.
public final class BoxableRack {
    private let cell: BoxableIntCell
    public init(seed: Int32) { self.cell = BoxableIntCell(value: seed) }
    public subscript(index: Int32) -> any Boxable {
        return cell
    }
}

// MARK: PRODUCE — existential-bypass adapter existential return

/// Existential ARG with a DEFAULT value plus an existential RETURN routes through the
/// existential-bypass adapter. Returns its argument (default: a cell holding 0).
public final class BoxableBypassHost {
    public init() {}
    public func produceBoxable(tag: any Boxable = BoxableIntCell()) -> any Boxable {
        return tag
    }
}

// MARK: CONSUME (set) + PRODUCE (get) — collection-valued existential property

public final class BoxableCollectionHolder {
    private var stored: [any Boxable] = []
    public init() {}
    public var boxables: [any Boxable] {
        get { stored }
        set { stored = newValue }
    }
    public func count() -> Int32 { Int32(stored.count) }
}

// MARK: CONSUME (set) + PRODUCE (get) — settable COLLECTION existential subscript

public final class BoxableSettableRack {
    private var stored: [Int32: [any Boxable]] = [:]
    public init() {}
    public subscript(index: Int32) -> [any Boxable] {
        get { stored[index] ?? [] }
        set { stored[index] = newValue }
    }
    public func count(_ index: Int32) -> Int32 { Int32(stored[index]?.count ?? 0) }
}

// MARK: PRODUCE — async OPTIONAL-of-COLLECTION existential return

public func makeManyBoxablesAsyncOptional(_ seed: Int32) async -> [any Boxable]? {
    return seed >= 0 ? [BoxableIntCell(value: seed)] : nil
}

// MARK: PRODUCE — container closure ARG ([any Boxable]) -> Void

/// Hands a C#-supplied callback a Swift-vended array holding 1 and 2.
public func runBoxableListConsumer(_ cb: ([any Boxable]) -> Void) {
    cb([BoxableIntCell(value: 1), BoxableIntCell(value: 2)])
}

// MARK: REVERSE-DISPATCH RECEIVER channels on full-proxy protocols carrying `any Boxable`
//
// None of these protocols declares `init()`, so each has a full proxy. Forward dispatch
// on a Swift-vended conformer reads and writes the `any Boxable` member normally.

public protocol BoxableSink {
    var boxable: any Boxable { get set }
}

public final class BoxableSinkImpl: BoxableSink {
    private var stored: any Boxable
    public init(seed: Int32) { stored = BoxableIntCell(value: seed) }
    public var boxable: any Boxable {
        get { stored }
        set { stored = newValue }
    }
    public func currentValue() -> Int32 { stored.boxedValue() }
}

public func makeBoxableSink(_ seed: Int32) -> any BoxableSink {
    return BoxableSinkImpl(seed: seed)
}

public protocol BoxableAccepting {
    func consume(_ value: any Boxable) -> Int32
}

public final class BoxableAcceptingImpl: BoxableAccepting {
    public init() {}
    public func consume(_ value: any Boxable) -> Int32 { value.boxedValue() }
}

public func makeBoxableAccepting() -> any BoxableAccepting {
    return BoxableAcceptingImpl()
}

public protocol BoxableSubscriptSink {
    subscript(index: Int32) -> any Boxable { get set }
}

public final class BoxableSubscriptSinkImpl: BoxableSubscriptSink {
    private var storage: [Int32: any Boxable] = [:]
    public init(seed: Int32) { storage[0] = BoxableIntCell(value: seed) }
    public subscript(index: Int32) -> any Boxable {
        get { storage[index] ?? BoxableIntCell(value: -1) }
        set { storage[index] = newValue }
    }
    public func valueAt(_ index: Int32) -> Int32 { (storage[index] ?? BoxableIntCell(value: -1)).boxedValue() }
}

public func makeBoxableSubscriptSink(_ seed: Int32) -> any BoxableSubscriptSink {
    return BoxableSubscriptSinkImpl(seed: seed)
}

// MARK: PRODUCE — CS0542-renamed explicit-interface bridges

/// The property name projects to the same C# name as its enclosing type, so the public
/// property is renamed (`BoxableColliderValue`) and the protocol requirement is satisfied
/// by an explicit-interface bridge. Both the renamed property and the bridge read the value.
public protocol BoxableColliderProtocol {
    var boxableCollider: any Boxable { get }
}

public struct BoxableCollider: BoxableColliderProtocol {
    public let boxableCollider: any Boxable
    public init(_ b: any Boxable) { self.boxableCollider = b }
    public func colliderValue() -> Int32 { boxableCollider.boxedValue() }
}

public func makeBoxableCollider(_ seed: Int32) -> BoxableCollider {
    return BoxableCollider(BoxableIntCell(value: seed))
}

/// Collection twin of `BoxableCollider`.
public protocol BoxableColliderListProtocol {
    var boxableColliderList: [any Boxable] { get }
}

public struct BoxableColliderList: BoxableColliderListProtocol {
    public let boxableColliderList: [any Boxable]
    public init(_ items: [any Boxable]) { self.boxableColliderList = items }
    public func listCount() -> Int32 { Int32(boxableColliderList.count) }
}

public func makeBoxableColliderList(_ seed: Int32) -> BoxableColliderList {
    return BoxableColliderList([BoxableIntCell(value: seed), BoxableIntCell(value: seed + 1)])
}

// MARK: CONSUME (member-kind parity) — same forward-only parameter across four member kinds

/// Every member here takes the identical `any Boxable` parameter, so every one of them
/// CONSUME-degrades the same way: `BoxableProxy` has no reverse carrier, so a C#-authored
/// conformer cannot be marshalled in and only a Swift-vended conformer round-trips.
///
/// The four member kinds reach the emitter through four different paths — a static factory
/// method, a plain constructor, a failable initializer (emitted as a static `TryCreate`
/// factory) and an instance method — and the SB0008 warning is injected after each body is
/// written, once the marshalling has recorded the degrade. All four must agree.
public struct BoxableConsumerParity {
    private let stored: Int32

    public init(_ box: any Boxable) { self.stored = box.boxedValue() }

    public init?(optional box: any Boxable) {
        let v = box.boxedValue()
        if v < 0 { return nil }
        self.stored = v
    }

    private init(raw: Int32) { self.stored = raw }

    public static func make(from box: any Boxable) -> BoxableConsumerParity {
        return BoxableConsumerParity(raw: box.boxedValue())
    }

    public func combined(with box: any Boxable) -> Int32 {
        return stored &+ box.boxedValue()
    }

    public func storedValue() -> Int32 { stored }
}
