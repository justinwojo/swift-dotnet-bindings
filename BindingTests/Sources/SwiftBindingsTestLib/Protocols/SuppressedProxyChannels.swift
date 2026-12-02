// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Suppressed-proxy reference channels (plain, non-constrained protocol)
//
// `Sealable` is a PLAIN protocol — no associated type, no generic parameter — used
// as a bare `any Sealable`. Two requirements together keep its universal proxy fully
// suppressed:
//
//   * `init()` — EveryProtocol cannot synthesize an initializer, so the conformance is
//     skipped (`ConstructorRequirements`) and C#→Swift reverse dispatch is impossible.
//     On its own that only makes a proxy FORWARD-ONLY: the class is still emitted to read
//     Swift-vended values (see `Boxable` in ForwardOnlyProxyChannels.swift).
//   * `transformed(by:)` takes a `@convention(c)` function pointer — a requirement the
//     forward proxy cannot dispatch either, so no forward-only proxy is possible and
//     `SealableProxy` is suppressed outright.
//
// Unlike the constrained-existential `LabelledContainer<Label>` fixture — whose
// `any LabelledContainer<String>` projects with a NULL proxy name for an unrelated
// (parameterized-protocol) reason and therefore never emits a proxy reference at all —
// `any Sealable` flows through the STANDARD existential marshalling path, where the
// generator would emit a reference to the suppressed `SealableProxy` unless the
// emit-time suppressed-proxy gate intervenes:
//
//   * CONSUME (parameter / array element / closure-return / enum-case / property-set):
//     the `GetOrCreate<ISealable>(value, static __v => new SealableProxy(__v))` wrap
//     fallback must DROP its lambda → `GetOrCreate<ISealable>(value)`. The member stays
//     and a Swift-vended conformer still round-trips.
//   * PRODUCE (return / property-get / enum-payload-read): a standalone
//     `new SealableProxy(...)` cannot be constructed, so the whole member is re-emitted
//     as a throw stub.
//
// This is the durable in-repo gate for the emit-time decision that replaced the
// CSharpWrapperCoGater regex post-pass (trigger #3: suppressed proxy references).

/// Plain protocol with an `init()` requirement and a `@convention(c)` function-pointer
/// requirement → EveryProtocol conformance skipped and no forward-only proxy possible →
/// `SealableProxy` suppressed. The interface `ISealable` is still emitted; only the
/// universal proxy is gone.
public protocol Sealable {
    init()
    func sealedValue() -> Int32
    func transformed(by f: @convention(c) (Int32) -> Int32) -> Int32
}

/// Concrete conformer. Its own witness table for `Sealable` is emitted, so a C# value
/// of this type can be boxed to `any Sealable` (forward dispatch) even though the
/// universal `SealableProxy` is suppressed.
public struct SealableIntCell: Sealable {
    private let v: Int32
    public init() { self.v = 0 }
    public init(value: Int32) { self.v = value }
    public func sealedValue() -> Int32 { v }
    public func transformed(by f: @convention(c) (Int32) -> Int32) -> Int32 { f(v) }
}

// MARK: CONSUME — method parameter (standard existential wrap fallback)

/// Accepts a bare `any Sealable`. The generated wrapper boxes the parameter through
/// `GetOrCreate<ISealable>(value, …)`; the suppressed-proxy gate must drop the
/// `static __v => new SealableProxy(__v)` fallback so the member compiles.
public func acceptSealable(_ value: any Sealable) -> Int32 {
    return value.sealedValue()
}

// MARK: PRODUCE — method return (standalone proxy construction)

/// Returns a bare `any Sealable`. The generated wrapper would wrap the Swift result in
/// `new SealableProxy(…)`; with the proxy suppressed the member becomes a throw stub.
public func makeSealable(_ seed: Int32) -> any Sealable {
    return SealableIntCell(value: seed)
}

// MARK: CONSUME — array element conversion (collection parameter)

/// Accepts `[any Sealable]`. Each element boxes through the per-element wrap fallback,
/// which must drop its suppressed-proxy lambda.
public func sumSealables(_ values: [any Sealable]) -> Int32 {
    return values.reduce(0) { $0 + $1.sealedValue() }
}

// MARK: PRODUCE — array element return

/// Returns `[any Sealable]`. Each element would be wrapped in `new SealableProxy(…)`;
/// with the proxy suppressed the member becomes a throw stub.
public func makeSealables(_ seeds: [Int32]) -> [any Sealable] {
    return seeds.map { SealableIntCell(value: $0) }
}

// MARK: CONSUME — closure return marshalling

/// Invokes a C#-supplied factory closure returning `any Sealable`. The C#-side callback
/// thunk wraps the managed result into an owned existential container via the
/// `CreateOwnedExistential1<ISealable>(result, static __v => new SealableProxy(__v))`
/// wrap fallback, which must drop its suppressed-proxy lambda.
public func applySealableFactory(_ make: () -> any Sealable) -> Int32 {
    return make().sealedValue()
}

// MARK: CONSUME (set) + PRODUCE (get) — property channel

/// Property of existential type. The getter PRODUCEs `any Sealable` (→ throw stub once
/// the proxy is suppressed); the setter CONSUMEs `any Sealable` (→ drop wrap fallback).
/// `currentValue()` is a non-existential read-back so the setter round-trip is
/// observable without touching the throw-stub getter.
public final class SealableHolder {
    private var stored: any Sealable
    public init() { stored = SealableIntCell(value: 0) }
    public var sealable: any Sealable {
        get { stored }
        set { stored = newValue }
    }
    public func currentValue() -> Int32 { stored.sealedValue() }
}

// MARK: CONSUME (case construction) + PRODUCE (payload read) — enum channel

/// Enum with an existential-payload case. Constructing `.boxed(any Sealable)` from C#
/// CONSUMEs the value (→ drop wrap fallback); `payloadValue()` reads it Swift-side so
/// the construction round-trip is observable.
public enum SealableCarrier {
    case empty
    case boxed(any Sealable)
    public func payloadValue() -> Int32 {
        switch self {
        case .empty: return -1
        case .boxed(let b): return b.sealedValue()
        }
    }
}

// MARK: ============================================================
// MARK: Gap-shape channels (change-8 completion, 2026-06-19)
//
// The channels above exercise only bare `any Sealable` through the wrapper
// method body + enum + property-setter paths. The channels below exercise the
// PRODUCE/CONSUME sites that live OUTSIDE the wrapper-method-body checkpoint
// (async completion callback, closure invoke-thunk + callback helper classes,
// bound-generic enum payload projection, container-wrapped property getter) —
// each a path the first change-8 pass left ungated and the CoGater still masks.
// One channel per emit site so a CoGater-disabled regen surfaces exactly which
// site emits a dangling `new SealableProxy(` reference.
// MARK: ============================================================

// MARK: PRODUCE — async existential return (AsyncHarnessEmitter completion callback)

/// Async method returning a bare `any Sealable`. The async completion callback (an
/// `[UnmanagedCallersOnly]` thunk) would wrap the Swift result in `new SealableProxy(…)`;
/// with the proxy suppressed that callback must become a no-op stub (CoGater no-ops
/// `[UnmanagedCallersOnly]` bodies rather than throwing across the native boundary).
public func makeSealableAsync(_ seed: Int32) async -> any Sealable {
    return SealableIntCell(value: seed)
}

// MARK: PRODUCE — async COLLECTION existential return ([any Sealable])

/// Async method returning `[any Sealable]`. The async completion callback marshals the
/// collection return via AsyncHarnessEmitter's collection-return projection, which would
/// construct `new SealableProxy(…)` per element — distinct from the scalar async return above
/// (gated via the completion callback). Exercises the async-collection projection path.
public func makeManySealablesAsync(_ seed: Int32) async -> [any Sealable] {
    return [SealableIntCell(value: seed), SealableIntCell(value: seed + 1)]
}

// MARK: PRODUCE — bound-generic enum payload ([any Sealable] / Optional<any Sealable>)

/// Enum whose payloads wrap the existential in a bound generic (`[any Sealable]`,
/// `Optional<any Sealable>`). The payload-read projection would construct
/// `new SealableProxy(…)` per element; the bound-generic projection must thread
/// EmissionContext so the suppressed-proxy throw fires and the reader is restubbed.
public enum SealableBoundCarrier {
    case none
    case many([any Sealable])
    case maybe((any Sealable)?)
    public func count() -> Int32 {
        switch self {
        case .none: return 0
        case .many(let xs): return Int32(xs.count)
        case .maybe(let x): return x == nil ? 0 : 1
        }
    }
}

// MARK: CONSUME (set) + PRODUCE (get) — container-wrapped existential property

/// Optional-existential property. The getter PRODUCEs `(any Sealable)?` through the
/// container-wrapped projection (→ throw stub); the setter CONSUMEs it (→ drop wrap
/// fallback). `hasValue()` is a non-existential read-back for the setter round-trip.
public final class OptionalSealableHolder {
    private var stored: (any Sealable)?
    public init() { stored = nil }
    public var maybeSealable: (any Sealable)? {
        get { stored }
        set { stored = newValue }
    }
    public func hasValue() -> Bool { stored != nil }
}

// MARK: PRODUCE — closure ARG any Sealable (Swift→C# callback deserialization)

/// Invokes a C#-supplied callback, handing it a Swift-vended `any Sealable`. The C#
/// callback thunk receives the existential and would deserialize it via
/// `new SealableProxy(…)`; with the proxy suppressed that callback body must stub.
public func runSealableConsumer(_ cb: (any Sealable) -> Void) {
    cb(SealableIntCell(value: 7))
}

// MARK: PRODUCE — THROWING closure ARG any Sealable (Swift→C# callback deserialization)

/// Throwing twin of `runSealableConsumer`: invokes a C#-supplied THROWING callback, handing it a
/// Swift-vended `any Sealable`. The throwing closure ARG routes through the throwing-closure callback
/// emitter (ClosureEmitter.Throwing.cs), whose arg-deserialization would construct
/// `new SealableProxy(…)`. With the proxy suppressed that helper-emitted `[UnmanagedCallersOnly]`
/// trampoline reports through the throwing channel (*errorOut) instead of the non-throwing twin's
/// no-op — and, like every UCO body, must do so inside the try/catch envelope
/// (CatchFreeUcoValidatorTests). This is the only fixture that exercises the throwing-closure
/// suppressed-arg arm.
public func runThrowingSealableConsumer(_ cb: (any Sealable) throws -> Void) throws {
    try cb(SealableIntCell(value: 15))
}

// MARK: PRODUCE — closure RETURN any Sealable (Swift-closure-as-delegate invoke thunk)

/// Returns a Swift closure that produces `any Sealable`. C# wraps the closure as a
/// delegate; its invoke-thunk helper would construct `new SealableProxy(…)` on each
/// invocation. With the proxy suppressed the invoke thunk must stub.
public func sealableProducer() -> () -> any Sealable {
    return { SealableIntCell(value: 9) }
}

// NOTE: the CONTAINER closure-return twin (`() -> [any Sealable]`) is intentionally NOT a
// fixture. A closure whose RETURN is a container is rejected upstream by the closure-support
// gate (the invoke thunk has no marshalling for a container result) BEFORE it ever reaches the
// proxy-suppression decision — so it is a closure-support limitation, not an ungated
// trigger-#3 site. Verified
// empirically: a CoGater-disabled regen of such a method emits an "Unsupported: method …
// closure signature not yet supported" stub, never a dangling `new SealableProxy(`.

// MARK: PRODUCE — closure RETURN any Sealable with a struct parameter

/// Like `sealableProducer` but the returned closure takes a frozen-struct parameter, which the
/// invoke thunk passes by address.
public struct SealableTag {
    public let n: Int32
    public init(n: Int32) { self.n = n }
}
public func sealableProducerWithParam() -> (SealableTag) -> any Sealable {
    return { tag in SealableIntCell(value: tag.n) }
}

// MARK: PRODUCE — throwing closure RETURN any Sealable

/// Returns a throwing Swift closure producing `any Sealable`, routing through the
/// throwing-closure invoke-thunk emitter's success-payload path.
public func throwingSealableProducer() -> () throws -> any Sealable {
    return { SealableIntCell(value: 11) }
}

// MARK: ============================================================
// MARK: Change-8 completion: the three remaining ungated emit sites (2026-06-19)
//
// The audit of every proxy-construction site found three that the first change-8
// passes (8a–8c) left ungated and the CoGater still masks. Each is the SAME
// trigger #3 (suppressed proxy references) at a different emit site, not a fourth
// CoGater responsibility. One fixture per site so a CoGater-disabled regen
// surfaces exactly which site would otherwise emit a dangling `new SealableProxy(`.
//
//   * A — indirect-return closure callback ARG deserialization
//     (ClosureEmitter.IndirectReturn.cs, GetInvokeArgExpression's third caller)
//   * B — reverse-dispatch existential-return proxy method/property body
//     (ProtocolProxyEmitter.InterfaceImpl.cs)
//   * C — existential-bypass adapter existential-return wrap
//     (ExistentialBypassEmitter.cs)
// MARK: ============================================================

// MARK: PRODUCE — closure ARG any Sealable on an INDIRECT-return callback (Category A)

/// Invokes a C#-supplied closure that takes a Swift-vended `any Sealable` AND returns a
/// bound generic (`Int32?` → `Optional<Int32>`). The bound-generic return forces the
/// indirect-return callback emitter (RequiresIndirectReturnMarshalling), whose
/// arg-deserialization loop would construct `new SealableProxy(…)` for the `any Sealable`
/// parameter. With the proxy suppressed that helper-emitted `[UnmanagedCallersOnly]`
/// callback must stub through its own failure channel (FailFast) — it cannot
/// checkpoint-throw (Hazard D), and a silent empty body would leave the Swift-allocated
/// indirect-result buffer uninitialized for the adapter to `.move()`.
public func runIndirectSealableConsumer(_ cb: (any Sealable) -> Int32?) -> Int32 {
    return cb(SealableIntCell(value: 13)) ?? -1
}

// MARK: PRODUCE — reverse-dispatch existential return (proxy method + property) (Category B)

/// A protocol whose method AND property RETURN a bare `any Sealable`. `SealableVending`
/// itself has NO `init()` requirement, so its own `SealableVendingProxy` is emitted
/// normally; but that proxy's `VendSealable()` / `CurrentSealable` reverse-dispatch into
/// the Swift value, read back the existential, and would construct `new SealableProxy(…)`.
/// With the proxy suppressed, the proxy-class method body + property getter must throw
/// NotSupportedException while KEEPING the interface member (the caller owns the braces,
/// so the gate is a local throw-statement, not a body checkpoint).
///
/// The `…ManySealables` members extend Category B to the COLLECTION-return reverse-dispatch
/// paths: `[any Sealable]` routes the proxy method through `EmitCollectionReturnMethodBody`
/// and the proxy property through the `isCollectionReturnGetter` block, where the per-element
/// PRODUCE projection (`GetCollectionMarshalExpression`) would construct `new SealableProxy(…)`.
/// With the proxy suppressed, the projection throws `SuppressedProxyReferenceException` during
/// string building (no body written yet), and the gate catches it to emit a throw stub —
/// distinct from the scalar gate's predictive local check.
public protocol SealableVending {
    func vendSealable() -> any Sealable
    var currentSealable: any Sealable { get }
    func vendManySealables() -> [any Sealable]
    var allSealables: [any Sealable] { get }
}

/// Concrete conformer + a vendor function that hands C# an `any SealableVending`, forcing
/// the `SealableVendingProxy` class (and thus its existential-return reverse-dispatch
/// bodies) to be emitted.
public struct SealableVendingImpl: SealableVending {
    private let seed: Int32
    public init(seed: Int32) { self.seed = seed }
    public func vendSealable() -> any Sealable { SealableIntCell(value: seed) }
    public var currentSealable: any Sealable { SealableIntCell(value: seed) }
    public func vendManySealables() -> [any Sealable] { [SealableIntCell(value: seed), SealableIntCell(value: seed + 1)] }
    public var allSealables: [any Sealable] { [SealableIntCell(value: seed)] }
}

public func makeSealableVending(_ seed: Int32) -> any SealableVending {
    return SealableVendingImpl(seed: seed)
}

// MARK: PRODUCE — concrete-type subscript returning [any Sealable] (Category B-collection)

/// A concrete type whose SUBSCRIPT returns `[any Sealable]`. The generated C# indexer getter
/// projects each element via `AsProjected(e => (ISealable)new SealableProxy(e))` through
/// `SubscriptHandler.EmitIndexerGetter`. With the proxy suppressed, the per-element PRODUCE
/// projection throws `SuppressedProxyReferenceException` during string building; the probe at
/// the top of `EmitIndexerGetter` catches it (before any getter body is written) and restubs
/// the indexer getter while keeping the public member — the subscript twin of the concrete
/// `SealableVendingImpl.allSealables` property getter.
public final class SealableShelf {
    private let cells: [SealableIntCell]
    public init(count: Int32) { self.cells = (0..<max(0, count)).map { SealableIntCell(value: $0) } }
    public subscript(group: Int32) -> [any Sealable] {
        return cells
    }
}

/// A concrete type whose SUBSCRIPT returns a SCALAR `any Sealable` (not a collection). The scalar
/// existential getter conversion is `(null, false)` — the C# indexer getter delegates to the
/// wrapper cdecl accessor (`get => …()`), whose existential PRODUCE is gated by WrapperEmitter's
/// EmitMethod catch (the same mechanism as a scalar existential property getter). Exercises that
/// the scalar-existential subscript wrapper accessor restubs rather than referencing the absent
/// proxy — the scalar twin of `SealableShelf`'s collection subscript.
public final class SealableRack {
    private let cell: SealableIntCell
    public init(seed: Int32) { self.cell = SealableIntCell(value: seed) }
    public subscript(index: Int32) -> any Sealable {
        return cell
    }
}

// MARK: PRODUCE — existential-bypass adapter existential return (Category C)

/// Instance method with an existential ARG that has a DEFAULT value AND an existential
/// RETURN. The existential-bypass adapter fires first (HasExistentialArg) and omits the
/// defaulted `tag`, so it owns the whole method emission; its existential-return wrap
/// would construct `new SealableProxy(…)`. With the proxy suppressed the bypass must keep
/// the public member but emit a throw body (a `return false` would drop the member, not
/// fall back).
public final class SealableBypassHost {
    public init() {}
    public func produceSealable(tag: any Sealable = SealableIntCell()) -> any Sealable {
        return tag
    }
}

// MARK: CONSUME — collection-valued existential property SETTER (PropertyHandler container setter)

/// A settable property whose value is `[any Sealable]`. The SCALAR existential setter is gated
/// (the scalar special-case path consults `IsProxyNameSuppressed` with EmissionContext), but the
/// COLLECTION setter projects through the general projection path whose `ProjectionContext` must
/// carry EmissionContext — otherwise the per-element conversion constructs `new SealableProxy(…)`.
/// With the proxy suppressed the setter must drop the element-wrap lambda (CONSUME), not reference
/// the absent proxy. The collection GETTER is the already-gated PRODUCE-throw path.
public final class SealableCollectionHolder {
    private var stored: [any Sealable] = []
    public init() {}
    public var sealables: [any Sealable] {
        get { stored }
        set { stored = newValue }
    }
    public func count() -> Int32 { Int32(stored.count) }
}

// MARK: CONSUME — settable COLLECTION existential SUBSCRIPT (SubscriptHandler setter)

/// A settable subscript whose value type is `[any Sealable]`. Like the property container setter
/// (`SealableCollectionHolder`), the SCALAR existential subscript setter is safe — it boxes through
/// `ExistentialContainerFactory.GetOrCreate`, which constructs no proxy — but the COLLECTION setter
/// projects through the general projection path in `SubscriptHandler.EmitIndexerSetter`, whose
/// `ProjectionContext` must carry EmissionContext; otherwise the per-element CONSUME conversion
/// constructs `new SealableProxy(…)`. With the proxy suppressed the setter drops the element-wrap
/// lambda. The collection GETTER is the already-gated PRODUCE-throw probe path (`EmitIndexerGetter`,
/// twin of `SealableShelf`).
public final class SealableSettableRack {
    private var stored: [Int32: [any Sealable]] = [:]
    public init() {}
    public subscript(index: Int32) -> [any Sealable] {
        get { stored[index] ?? [] }
        set { stored[index] = newValue }
    }
    /// Non-existential read-back so the CONSUME subscript-setter round-trip is observable without
    /// touching the throw-stub collection getter (mirrors `SealableCollectionHolder.count()`).
    public func count(_ index: Int32) -> Int32 { Int32(stored[index]?.count ?? 0) }
}

// MARK: PRODUCE — async OPTIONAL-of-COLLECTION existential return (AsyncHarnessEmitter ProjectReturn)

/// Async method returning `[any Sealable]?` — the optional-of-collection async return. The optional
/// projection is built by `AsyncHarnessEmitter.ProjectReturn`, whose `ProjectionContext` must carry
/// EmissionContext so the inner container's per-element PRODUCE projection throws
/// `SuppressedProxyReferenceException` (caught in `TryGetOptionalMarshalType`, surfaced as
/// `proxySuppressed`) rather than constructing `new SealableProxy(…)` per element. With the proxy
/// suppressed the completion callback faults the awaiting Task.
///
/// NOTE: the SCALAR async-optional twin (`async -> (any Sealable)?`) is intentionally NOT a fixture
/// here. Its marshalling is a SEPARATE pre-existing gap, NOT trigger #3: the async harness's optional
/// branch blindly emits `(IFoo?)_swiftOpt.Some` with no existential proxy-wrapping at all (broken for
/// a LIVE proxy too, unlike the collection path which wraps correctly and only needs suppression
/// gating), and the CoGater never masked it (there is no `new {Proxy}(` text to rewrite). Adding
/// async-optional-scalar-existential return marshalling is a standalone follow-up, outside the
/// CoGater-retirement scope.
public func makeManySealablesAsyncOptional(_ seed: Int32) async -> [any Sealable]? {
    return seed >= 0 ? [SealableIntCell(value: seed)] : nil
}

// MARK: CONSUME — container closure ARG ([any Sealable]) -> Void

/// A closure whose ARGUMENT is `[any Sealable]` (Swift hands C# a Swift-vended array of existentials).
/// The UCO trampoline's suppression guard (`IsProxyReferenceSuppressed`) only recurses into tuples,
/// not Array/Set/Dictionary/Optional, so a container existential arg slips past the guard and the
/// element deserialization would construct `new SealableProxy(…)` per element. With the proxy
/// suppressed the trampoline must no-op (it cannot hand the delegate an unmaterializable existential).
public func runSealableListConsumer(_ cb: ([any Sealable]) -> Void) {
    cb([SealableIntCell(value: 1), SealableIntCell(value: 2)])
}

// MARK: ============================================================
// MARK: REVERSE-DISPATCH RECEIVER channels (2026-06-29)
//
// Every Category-B fixture above exercises the proxy class's FORWARD-dispatch
// (interface-impl) existential RETURN. None exercises the REVERSE-dispatch RECEIVER
// channel: when a C# class implements the protocol and Swift calls back into it, the
// proxy emits `[UnmanagedCallersOnly] Receive_*` trampolines that marshal Swift→C#. A
// settable existential PROPERTY's setter receiver and an existential METHOD PARAM's
// receiver both CONSUME a Swift existential into a C# `ISealable`, which constructs
// `new SealableProxy(...)` — and with `SealableProxy` suppressed, that string projection
// throws `SuppressedProxyReferenceException`. The receiver gate must keep the trampoline
// symbol DEFINED (the vtable static-init address-takes `&Receive_*` BEFORE the receiver
// body is emitted, so a missing symbol is CS0103) with a fail-fast body, never abort the
// whole module. None of these protocols declare `init()`, so their OWN proxies ARE emitted
// (the suppression is only of the inner `any Sealable` payload's `SealableProxy`). This is
// the in-repo durable gate for a third-party delegate-content shape that hit the receiver
// SETTER channel (`GetReceiverExistentialSetterConversion`).
// MARK: ============================================================

// MARK: CONSUME (receiver set) + PRODUCE (receiver get) — settable existential property

/// Settable existential property on a proxy-emitted protocol — the receiver-setter shape a
/// third-party delegate-content protocol hit. `SealableSink` has no `init()` requirement, so its own
/// `SealableSinkProxy` IS emitted; the proxy's reverse-dispatch `Receive_sealable_set`
/// trampoline CONSUMEs a Swift `any Sealable` into a C# `ISealable` → constructs
/// `new SealableProxy(...)` → throws during string projection. The receiver gate degrades
/// that trampoline to a fail-fast body (keeping the `&Receive_sealable_set` static-init
/// address-take valid) instead of aborting the module.
public protocol SealableSink {
    var sealable: any Sealable { get set }
}

/// Concrete conformer + a vendor that hands C# an `any SealableSink`, forcing the
/// `SealableSinkProxy` class (and thus its receiver trampolines) to be emitted.
public final class SealableSinkImpl: SealableSink {
    private var stored: any Sealable
    public init(seed: Int32) { stored = SealableIntCell(value: seed) }
    public var sealable: any Sealable {
        get { stored }
        set { stored = newValue }
    }
    /// Non-existential read-back so the forward-dispatch round-trip is observable without
    /// touching the suppressed-proxy reverse-dispatch path.
    public func currentValue() -> Int32 { stored.sealedValue() }
}

public func makeSealableSink(_ seed: Int32) -> any SealableSink {
    return SealableSinkImpl(seed: seed)
}

// MARK: CONSUME (receiver arg) — existential METHOD PARAM on a proxy-emitted protocol

/// Existential method parameter on a proxy-emitted protocol → the method-receiver
/// arg-deserialization channel. When Swift calls back into a C# impl's `consume(_:)`,
/// the `Receive_consume_*` trampoline deserializes the Swift `any Sealable` arg into a C#
/// `ISealable`, constructing `new SealableProxy(...)`. With the proxy suppressed the
/// trampoline degrades to a fail-fast body. `SealableAccepting` declares no `init()`, so
/// `SealableAcceptingProxy` IS emitted.
public protocol SealableAccepting {
    func consume(_ value: any Sealable) -> Int32
}

public final class SealableAcceptingImpl: SealableAccepting {
    public init() {}
    public func consume(_ value: any Sealable) -> Int32 { value.sealedValue() }
}

public func makeSealableAccepting() -> any SealableAccepting {
    return SealableAcceptingImpl()
}

// MARK: CONSUME (receiver subscript set) + PRODUCE (receiver subscript get) — settable existential SUBSCRIPT

/// Settable existential SUBSCRIPT on a proxy-emitted protocol — the subscript analogue of
/// `SealableSink`, exercising the `Receive_subscript_*_set` receiver channel (and the subscript
/// branch of the degraded-receiver descriptor, including its unlabeled-index rendering).
/// `SealableSubscriptSink` declares no `init()`, so its own `SealableSubscriptSinkProxy` IS emitted;
/// the proxy's reverse-dispatch subscript SETTER trampoline CONSUMEs a Swift `any Sealable` into a
/// C# `ISealable` → constructs `new SealableProxy(...)` → throws during string projection, so the
/// receiver gate degrades just that trampoline to a fail-fast body (keeping its `&Receive_*` static-init
/// address-take valid) instead of aborting the module. The subscript GETTER receiver PRODUCEs an
/// existential and does NOT degrade — it routes through the no-fallback owned-existential path, exactly
/// like the `SealableSink` property getter — so only the SETTER channel exercises the degrade path here.
public protocol SealableSubscriptSink {
    subscript(index: Int32) -> any Sealable { get set }
}

public final class SealableSubscriptSinkImpl: SealableSubscriptSink {
    private var storage: [Int32: any Sealable] = [:]
    public init(seed: Int32) { storage[0] = SealableIntCell(value: seed) }
    public subscript(index: Int32) -> any Sealable {
        get { storage[index] ?? SealableIntCell(value: -1) }
        set { storage[index] = newValue }
    }
    /// Non-existential read-back so the forward-dispatch subscript-setter round-trip is observable
    /// without touching the suppressed-proxy reverse-dispatch path.
    public func valueAt(_ index: Int32) -> Int32 { (storage[index] ?? SealableIntCell(value: -1)).sealedValue() }
}

public func makeSealableSubscriptSink(_ seed: Int32) -> any SealableSubscriptSink {
    return SealableSubscriptSinkImpl(seed: seed)
}

// MARK: PRODUCE (CS0542-renamed explicit-interface bridge) — poisoned getter reached via a name-collision rename

/// CS0542 name-collision + suppressed-proxy PRODUCE. The property name `sealableCollider` projects to
/// the SAME C# name as its enclosing type `SealableCollider`, so the generator CS0542-renames the public
/// property (→ `SealableColliderValue`) and, because `SealableCollider` conforms to a protocol declaring
/// the same-named property, emits an explicit-interface bridge `ISealableColliderProtocol.SealableCollider`.
/// The property is `any Sealable` (SealableProxy suppressed) → its read is compile-poisoned (SB0006). The
/// bridge getter must NOT read the poisoned public property (which would be a CS0619 build error and fail
/// the whole binding compile) — instead it emits a direct throw, routed on the property-level getter-poison
/// flag so the same path covers the collection twin below (whose private accessor returns the raw Swift
/// array and cannot be delegated to). This is the durable compile-gate for that bridge: if the bridge ever
/// reads the poisoned public property again, the generated `SealableCollider.cs` stops compiling.
public protocol SealableColliderProtocol {
    var sealableCollider: any Sealable { get }
}

public struct SealableCollider: SealableColliderProtocol {
    public let sealableCollider: any Sealable
    public init(_ b: any Sealable) { self.sealableCollider = b }
    /// Non-existential read-back so the forward-dispatch construction is observable without the
    /// suppressed-proxy read.
    public func colliderValue() -> Int32 { sealableCollider.sealedValue() }
}

public func makeSealableCollider(_ seed: Int32) -> SealableCollider {
    return SealableCollider(SealableIntCell(value: seed))
}

// MARK: PRODUCE (CS0542-renamed bridge, COLLECTION-element poison) — the collection twin of SealableCollider

/// Same CS0542 name-collision + explicit-interface-bridge shape as `SealableCollider`, but the poisoned
/// property is a COLLECTION of existentials (`[any Sealable]`). Its public getter is poisoned by the
/// collection-element projection catch (which inlines a throw and records via `SuppressedProxyReporting`
/// — NOT the accessor side-table), so the bridge fix must route on the property-level getter-poison flag
/// (set by BOTH poison branches), not the accessor side-table alone. The private accessor here returns the
/// RAW Swift array type, so the bridge cannot delegate to it — it must emit a direct throw. If the bridge
/// ever reads the poisoned public `SealableColliderListValue` again, the generated binding stops compiling
/// (CS0619).
public protocol SealableColliderListProtocol {
    var sealableColliderList: [any Sealable] { get }
}

public struct SealableColliderList: SealableColliderListProtocol {
    public let sealableColliderList: [any Sealable]
    public init(_ items: [any Sealable]) { self.sealableColliderList = items }
    /// Non-existential read-back so the forward-dispatch construction is observable without the
    /// suppressed-proxy collection read.
    public func listCount() -> Int32 { Int32(sealableColliderList.count) }
}

public func makeSealableColliderList(_ seed: Int32) -> SealableColliderList {
    return SealableColliderList([SealableIntCell(value: seed), SealableIntCell(value: seed + 1)])
}

// MARK: CONSUME (member-kind parity) — same suppressed-proxy parameter across four member kinds

/// Every member here takes the identical `any Sealable` parameter, so every one of them CONSUME-degrades
/// the same way: `SealableProxy` is suppressed, the C#→Swift wrap fallback is dropped, and a C#-authored
/// conformer handed to any of them silently never fires. Only a Swift-vended conformer round-trips.
///
/// The point of the fixture is that the four member kinds reach the emitter through four different
/// paths — a static factory method, a plain constructor, a failable initializer (emitted as a static
/// `TryCreate` factory) and an instance method — and the warning that tells a consumer about the
/// degrade is injected after the member's body is written, once the marshalling has recorded it. A path
/// that never reads that record back emits a member whose signature invites a C# conformer it will
/// silently ignore, while an identically-typed sibling one line away carries the warning. All four must
/// agree.
public struct SealableConsumerParity {
    private let stored: Int32

    public init(_ box: any Sealable) { self.stored = box.sealedValue() }

    public init?(optional box: any Sealable) {
        let v = box.sealedValue()
        if v < 0 { return nil }
        self.stored = v
    }

    private init(raw: Int32) { self.stored = raw }

    public static func make(from box: any Sealable) -> SealableConsumerParity {
        return SealableConsumerParity(raw: box.sealedValue())
    }

    public func combined(with box: any Sealable) -> Int32 {
        return stored &+ box.sealedValue()
    }

    /// Non-existential read-back so the forward-dispatch construction is observable without touching
    /// the suppressed-proxy reverse path.
    public func storedValue() -> Int32 { stored }
}
