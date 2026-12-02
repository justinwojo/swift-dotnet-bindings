// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices.Swift;
using System.Threading.Tasks;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using Swift.Runtime;
// The test library exports a public `Type` on purpose, to prove the generator qualifies the
// BCL names it emits. That makes a bare `Type` ambiguous here, where the reflection type is meant.
using Type = System.Type;

#pragma warning disable SB0001 // CallConvSwift P/Invoke warning

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Runtime gate for the emit-time suppressed-proxy reference decision that replaced the
/// <c>CSharpWrapperCoGater</c> regex post-pass (trigger #3). The Swift fixture lives in
/// <c>BindingTests/Sources/SwiftBindingsTestLib/Protocols/SuppressedProxyChannels.swift</c>.
///
/// <para>
/// <c>Sealable</c> is a plain protocol with an <c>init()</c> requirement (EveryProtocol
/// cannot conform) and a <c>@convention(c)</c> function-pointer requirement (no forward-only
/// proxy can dispatch it), so <c>SealableProxy</c> is suppressed. (The forward-only twin of
/// every channel, on <c>Boxable</c>, is pinned by <c>ForwardOnlyProxyChannelTests</c>.) The interface <c>ISealable</c> is
/// still emitted, and the concrete conformer <c>SealableIntCell</c> keeps its own witness
/// table — so a Swift-vended conformer round-trips through every CONSUME channel even with
/// the universal proxy gone, while every PRODUCE channel (where a standalone
/// <c>new SealableProxy(...)</c> would be required) is re-emitted as a throw stub.
/// </para>
///
/// <list type="bullet">
///   <item><b>CONSUME</b> (parameter / array element / closure return / property set /
///   enum-case construction): the proxy wrap-fallback lambda is dropped, the member stays,
///   and a <c>SealableIntCell</c> still boxes and round-trips.</item>
///   <item><b>PRODUCE</b> (return / array return / property get / enum-payload read): the
///   member body is replaced with <c>throw new NotSupportedException(...)</c>.</item>
/// </list>
/// </summary>
public class SuppressedProxyChannelTests : TestBase
{
    public SuppressedProxyChannelTests(TestResults results) : base(results) { }

    // ============================================================
    // PRODUCE-surface policy assertions (throwing-getter surface policy).
    //
    // The throwing-getter surface policy compile-poisons every suppressed-proxy PRODUCE-throw member:
    // the public read path (method return, property getter, subscript getter — sync AND async) carries
    // [Obsolete("…", error: true, DiagnosticId = "SB0006")], so a consumer's read is a COMPILE error,
    // not a silent runtime NotSupportedException trap. Because a direct read no longer compiles, these
    // channels are asserted structurally via reflection over the member's ObsoleteAttribute rather than
    // by AssertThrows. The [DynamicallyAccessedMembers] annotation roots the reflected members for
    // NativeAOT so the device leg reads real attributes instead of trimmed nulls.
    //
    // Interface-typed and Swift-vended reads (ISealableVending / ISealableSink / … obtained from a factory)
    // are NOT poisoned — an interface member cannot carry error:true without breaking its implementers,
    // and those reads throw the pre-existing "Swift-backed existential container" forward-dispatch
    // limitation, a distinct (out-of-scope) channel. Those tests keep their runtime AssertThrows.
    // ============================================================

    private void AssertObsoleteError(MemberInfo? member, string memberDesc, string context)
    {
        AssertNotNull(member, $"{memberDesc} must exist (the degraded member's surface is kept): {context}");
        var obs = member!.GetCustomAttribute<ObsoleteAttribute>();
        AssertNotNull(obs, $"{memberDesc} must carry an [Obsolete] poison so the read fails at compile time: {context}");
        AssertTrue(obs!.IsError,
            $"{memberDesc} [Obsolete] must be error:true — a compile-visible failure, never a silent runtime trap: {context}");
        AssertEqual("SB0006", obs.DiagnosticId,
            $"{memberDesc} poison DiagnosticId must be SB0006 (the suppressed-proxy read policy id): {context}");
    }

    private void AssertMethodPoisoned(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] Type type,
        string methodName, string context)
    {
        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance)
            .Where(m => m.Name == methodName).ToArray();
        AssertTrue(methods.Length > 0, $"Method '{methodName}' must exist on {type.Name}: {context}");
        foreach (var m in methods)
            AssertObsoleteError(m, $"{type.Name}.{methodName}", context);
    }

    private void AssertGetterPoisoned(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type type,
        string propertyName, string context)
    {
        var p = type.GetProperty(propertyName);
        AssertNotNull(p, $"Property '{propertyName}' must exist on {type.Name}: {context}");
        AssertObsoleteError(p!.GetGetMethod(), $"{type.Name}.{propertyName}.get", context);
    }

    private void AssertIndexerGetterPoisoned(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type type,
        string context)
    {
        var indexer = type.GetProperties().FirstOrDefault(p => p.GetIndexParameters().Length > 0);
        AssertNotNull(indexer, $"{type.Name} must expose an indexer (the subscript surface is kept): {context}");
        AssertObsoleteError(indexer!.GetGetMethod(), $"{type.Name}.this[].get", context);
    }

    // ---- CONSUME: member stays, Swift-vended conformer round-trips ----

    /// <summary>
    /// CONSUME — method parameter. <c>AcceptSealable(any Sealable)</c> boxes its argument
    /// through <c>GetOrCreate&lt;ISealable&gt;(value)</c> (wrap-fallback lambda dropped) and
    /// dispatches <c>sealedValue()</c> on the concrete conformer.
    /// </summary>
    public void TestAcceptSealableParameterRoundTrips()
    {
        using var cell = new SealableIntCell(7);
        var result = TestLibFunctions.AcceptSealable(cell);
        TestLogger.Info($"AcceptSealable(SealableIntCell(7)) = {result}");
        AssertEqual(7, result,
            "AcceptSealable must box the SealableIntCell parameter and dispatch sealedValue() " +
            "to it. If this throws EntryPointNotFoundException the CONSUME wrap-fallback drop " +
            "broke the existential boxing; a wrong value means the wrong witness table was used.");
    }

    /// <summary>
    /// CONSUME — array element conversion. <c>SumSealables([any Sealable])</c> boxes each
    /// element through the per-element wrap fallback (lambda dropped).
    /// </summary>
    public void TestSumSealablesArrayElementsRoundTrip()
    {
        var cells = new List<SealableIntCell>
        {
            new SealableIntCell(2), new SealableIntCell(3), new SealableIntCell(5),
        };
        try
        {
            var values = new List<ISealable>(cells);
            var sum = TestLibFunctions.SumSealables(values);
            TestLogger.Info($"SumSealables([2,3,5]) = {sum}");
            AssertEqual(10, sum,
                "SumSealables must box each [any Sealable] element via the per-element CONSUME " +
                "path and dispatch sealedValue() on each concrete conformer.");
        }
        finally
        {
            foreach (var c in cells) c.Dispose();
        }
    }

    /// <summary>
    /// CONSUME — closure return marshalling. <c>ApplySealableFactory(() -&gt; any Sealable)</c>
    /// wraps the managed factory result into an owned existential via
    /// <c>CreateOwnedExistential1&lt;ISealable&gt;(result)</c> (lambda dropped).
    /// </summary>
    public void TestApplySealableFactoryClosureReturnRoundTrips()
    {
        var result = TestLibFunctions.ApplySealableFactory(() => new SealableIntCell(42));
        TestLogger.Info($"ApplySealableFactory(() => SealableIntCell(42)) = {result}");
        AssertEqual(42, result,
            "ApplySealableFactory must wrap the closure's SealableIntCell result into an owned " +
            "existential container and dispatch sealedValue() Swift-side.");
    }

    /// <summary>
    /// CONSUME — property setter. <c>SealableHolder.sealable</c> set boxes the value
    /// (wrap fallback dropped); the non-existential <c>currentValue()</c> read-back observes
    /// the round-trip without touching the throw-stub getter.
    /// </summary>
    public void TestSealableHolderSetterRoundTrips()
    {
        using var holder = new SealableHolder();
        using var cell = new SealableIntCell(9);
        holder.Sealable = cell;
        var stored = holder.GetCurrentValue();
        TestLogger.Info($"SealableHolder.Sealable = SealableIntCell(9); GetCurrentValue() = {stored}");
        AssertEqual(9, stored,
            "SealableHolder.Sealable setter must box and store the conformer; GetCurrentValue() " +
            "reads sealedValue() back Swift-side, proving the CONSUME setter round-trip.");
    }

    /// <summary>
    /// CONSUME — enum-case construction. <c>SealableCarrier.Boxed(any Sealable)</c> boxes the
    /// payload (wrap fallback dropped); <c>payloadValue()</c> reads it Swift-side.
    /// </summary>
    public void TestSealableCarrierConstructionRoundTrips()
    {
        using var cell = new SealableIntCell(4);
        using var carrier = SealableCarrier.Boxed(cell);
        var payload = carrier.GetPayloadValue();
        TestLogger.Info($"SealableCarrier.Boxed(SealableIntCell(4)).GetPayloadValue() = {payload}");
        AssertEqual(4, payload,
            "SealableCarrier.Boxed must box the existential payload via the CONSUME case " +
            "construction path; payloadValue() reads sealedValue() back Swift-side.");
    }

    // ---- PRODUCE: member re-emitted as a throw stub ----

    /// <summary>
    /// PRODUCE — method return. <c>MakeSealable(Int32) -&gt; any Sealable</c> would require a
    /// standalone <c>new SealableProxy(...)</c>; with the proxy suppressed the member is a stub.
    /// </summary>
    public void TestMakeSealableReturnThrows()
    {
        AssertMethodPoisoned(typeof(TestLibFunctions), "MakeSealable",
            "MakeSealable returns `any Sealable`, which would need a suppressed SealableProxy. The PRODUCE " +
            "arm keeps the member but poisons the read path with [Obsolete(error:true) SB0006].");
    }

    /// <summary>
    /// PRODUCE — array return. <c>MakeSealables([Int32]) -&gt; [any Sealable]</c> stub.
    /// </summary>
    public void TestMakeSealablesArrayReturnThrows()
    {
        AssertMethodPoisoned(typeof(TestLibFunctions), "MakeSealables",
            "MakeSealables returns [any Sealable]; each element would wrap in a suppressed SealableProxy, " +
            "so the PRODUCE arm keeps the member but poisons the read path (SB0006).");
    }

    /// <summary>
    /// PRODUCE — property getter. <c>SealableHolder.sealable</c> get returns <c>any Sealable</c>,
    /// so the getter is a throw stub while the setter (CONSUME) stays usable.
    /// </summary>
    public void TestSealableHolderGetterThrows()
    {
        AssertGetterPoisoned(typeof(SealableHolder), "Sealable",
            "SealableHolder.Sealable getter returns `any Sealable` (PRODUCE) and must be compile-poisoned " +
            "(SB0006) even though the setter on the same property stays usable (CONSUME).");
    }

    /// <summary>
    /// PRODUCE — enum-payload read. <c>SealableCarrier.TryGetBoxed(out ISealable)</c> reads the
    /// existential payload, which would materialize a suppressed proxy, so the whole TryGet
    /// member body is a throw stub.
    /// </summary>
    public void TestSealableCarrierTryGetThrows()
    {
        AssertMethodPoisoned(typeof(SealableCarrier), "TryGetBoxed",
            "SealableCarrier.TryGetBoxed reads the `any Sealable` payload, which would build a suppressed " +
            "SealableProxy; the whole TryGet read member must be compile-poisoned (SB0006).");
    }

    // ============================================================
    // Gap-shape channels (change-8 completion): PRODUCE/CONSUME sites that live OUTSIDE
    // the wrapper-method-body checkpoint — async completion callback, closure invoke-thunk +
    // callback helper classes, bound-generic enum payload projection, container-wrapped
    // property getter, reverse-dispatch proxy bodies, subscripts, existential-bypass adapter.
    // Each is the SAME trigger #3 (suppressed proxy references) at a distinct emit site.
    // ============================================================

    // ---- PRODUCE: async existential return (AsyncHarnessEmitter completion callback) ----

    /// <summary>
    /// PRODUCE — async scalar return. <c>MakeSealableAsync(Int32) -&gt; any Sealable</c>: the async
    /// completion callback would wrap the Swift result in a suppressed <c>SealableProxy</c>. The
    /// suppressed arm throws inside the callback's try, which faults the awaiting Task (never
    /// unwinding into native Swift) — so the await observes a <c>NotSupportedException</c>, not a hang.
    /// </summary>
    public void TestMakeSealableAsyncReturnFaults()
    {
        AssertMethodPoisoned(typeof(TestLibFunctions), "MakeSealableAsync",
            "MakeSealableAsync returns Task<any Sealable>; the completion callback cannot marshal the result " +
            "with SealableProxy suppressed. An always-faulting Task is a runtime-only trap for a failure the " +
            "generator knows is total, so the async producer is compile-poisoned (SB0006) uniformly with the " +
            "sync produce-throw members. The faulting Task body is retained as a leak-correct backstop and is " +
            "exercised via reflection by SuppressedProxyAsyncCarrierLeakProbeTests.");
    }

    /// <summary>
    /// PRODUCE — async COLLECTION return. <c>MakeManySealablesAsync(Int32) -&gt; [any Sealable]</c>: the
    /// async completion callback marshals the collection return per element via the suppressed
    /// proxy, faulting the Task. Distinct emit path from the scalar async return above.
    /// </summary>
    public void TestMakeManySealablesAsyncReturnFaults()
    {
        AssertMethodPoisoned(typeof(TestLibFunctions), "MakeManySealablesAsync",
            "MakeManySealablesAsync returns Task<[any Sealable]>; the async collection return projection needs " +
            "the suppressed SealableProxy per element, so the async producer is compile-poisoned (SB0006) " +
            "uniformly with the scalar async arm. Distinct emit path from the scalar async return.");
    }

    // ---- CONSUME: bound-generic enum payload construction round-trips ----

    /// <summary>
    /// CONSUME — bound-generic enum case construction. <c>SealableBoundCarrier.Many([any Sealable])</c>
    /// boxes each element through the bound-generic CONSUME projection (wrap fallback dropped);
    /// the non-existential <c>GetCount()</c> read-back observes the round-trip without touching the
    /// throw-stub <c>TryGetMany</c> reader.
    /// </summary>
    public void TestSealableBoundCarrierManyConstructionRoundTrips()
    {
        var cells = new List<SealableIntCell>
        {
            new SealableIntCell(2), new SealableIntCell(3), new SealableIntCell(5),
        };
        try
        {
            using var carrier = SealableBoundCarrier.Many(new List<ISealable>(cells));
            var count = carrier.GetCount();
            TestLogger.Info($"SealableBoundCarrier.Many([3 cells]).GetCount() = {count}");
            AssertEqual(3, count,
                "SealableBoundCarrier.Many must box each [any Sealable] element via the bound-generic " +
                "CONSUME projection; GetCount() reads the count back Swift-side.");
        }
        finally
        {
            foreach (var c in cells) c.Dispose();
        }
    }

    /// <summary>
    /// CONSUME — bound-generic Optional case construction. <c>SealableBoundCarrier.Maybe((any Sealable)?)</c>
    /// boxes the Optional existential payload; <c>None</c> and a nil payload read back as 0.
    /// </summary>
    public void TestSealableBoundCarrierMaybeConstructionRoundTrips()
    {
        using (var cell = new SealableIntCell(7))
        using (var present = SealableBoundCarrier.Maybe(cell))
        {
            AssertEqual(1, present.GetCount(),
                "SealableBoundCarrier.Maybe(cell) must box the Optional existential payload; GetCount() == 1.");
        }
        using (var absent = SealableBoundCarrier.Maybe(null))
        {
            AssertEqual(0, absent.GetCount(),
                "SealableBoundCarrier.Maybe(null) carries no payload; GetCount() == 0.");
        }
        using (var none = SealableBoundCarrier.None)
        {
            AssertEqual(0, none.GetCount(),
                "SealableBoundCarrier.None carries no payload; GetCount() == 0.");
        }
    }

    /// <summary>
    /// PRODUCE — bound-generic enum payload read. <c>SealableBoundCarrier.TryGetMany(out [any Sealable])</c>
    /// would materialize a suppressed proxy per element, so the whole reader body is a throw stub.
    /// </summary>
    public void TestSealableBoundCarrierTryGetManyThrows()
    {
        AssertMethodPoisoned(typeof(SealableBoundCarrier), "TryGetMany",
            "SealableBoundCarrier.TryGetMany reads [any Sealable], which would build a suppressed " +
            "SealableProxy per element; the whole reader must be compile-poisoned (SB0006).");
    }

    /// <summary>
    /// PRODUCE — bound-generic Optional payload read. <c>SealableBoundCarrier.TryGetMaybe(out (any Sealable)?)</c>
    /// is a throw stub for the same reason.
    /// </summary>
    public void TestSealableBoundCarrierTryGetMaybeThrows()
    {
        AssertMethodPoisoned(typeof(SealableBoundCarrier), "TryGetMaybe",
            "SealableBoundCarrier.TryGetMaybe reads (any Sealable)?, which would build a suppressed " +
            "SealableProxy; the whole reader must be compile-poisoned (SB0006).");
    }

    // ---- CONSUME (set) + PRODUCE (get) — container-wrapped Optional existential property ----

    /// <summary>
    /// CONSUME — container-wrapped Optional property setter. <c>OptionalSealableHolder.MaybeSealable</c>
    /// set boxes the value through the container-wrapped projection (wrap fallback dropped); the
    /// non-existential <c>HasValue()</c> read-back observes the round-trip.
    /// </summary>
    public void TestOptionalSealableHolderSetterRoundTrips()
    {
        using var holder = new OptionalSealableHolder();
        AssertFalse(holder.HasValue(), "Freshly-constructed OptionalSealableHolder has no value.");
        using (var cell = new SealableIntCell(11))
        {
            holder.MaybeSealable = cell;
            AssertTrue(holder.HasValue(),
                "OptionalSealableHolder.MaybeSealable setter must box and store the conformer; " +
                "HasValue() reads true back Swift-side, proving the CONSUME setter round-trip.");
        }
        holder.MaybeSealable = null;
        AssertFalse(holder.HasValue(),
            "Setting MaybeSealable = null must clear the stored value; HasValue() reads false.");
    }

    /// <summary>
    /// PRODUCE — container-wrapped Optional property getter. <c>OptionalSealableHolder.MaybeSealable</c>
    /// get returns <c>(any Sealable)?</c> through the container-wrapped projection, so the getter is a
    /// throw stub while the setter (CONSUME) stays usable.
    /// </summary>
    public void TestOptionalSealableHolderGetterThrows()
    {
        AssertGetterPoisoned(typeof(OptionalSealableHolder), "MaybeSealable",
            "OptionalSealableHolder.MaybeSealable getter returns (any Sealable)? (PRODUCE) and must be " +
            "compile-poisoned (SB0006) even though the setter on the same property stays usable (CONSUME).");
    }

    // ---- PRODUCE: closure ARG any Sealable (Swift→C# callback deserialization) ----

    /// <summary>
    /// PRODUCE — non-throwing closure ARG. <c>RunSealableConsumer((any Sealable) -&gt; Void)</c> hands the
    /// C# callback a Swift-vended <c>any Sealable</c> it would deserialize via a suppressed proxy. The
    /// suppressed-arm <c>[UnmanagedCallersOnly]</c> callback must be a guarded no-op: the user delegate
    /// never fires and the call completes without throwing. Validates the ClosureEmitter escaping-consume
    /// no-op-stub-routed-through-the-UCO-guard fix.
    /// </summary>
    public void TestRunSealableConsumerCallbackIsNoOp()
    {
        bool fired = false;
        TestLibFunctions.RunSealableConsumer(_ => fired = true);
        AssertFalse(fired,
            "RunSealableConsumer's [UnmanagedCallersOnly] callback must be a guarded no-op when " +
            "SealableProxy is suppressed — the user delegate must never fire (the Swift-vended " +
            "existential cannot be deserialized), and the call must still complete without throwing.");
    }

    /// <summary>
    /// PRODUCE — throwing closure ARG. <c>RunThrowingSealableConsumer((any Sealable) throws -&gt; Void)</c>:
    /// the suppressed-arm <c>[UnmanagedCallersOnly]</c> callback reports through the throwing channel
    /// (<c>*errorOut</c>) instead of a no-op; Swift rethrows it and C# surfaces a <c>SwiftException</c>.
    /// The user delegate never fires. Validates the ClosureEmitter throwing-consume cooperative-report fix.
    /// </summary>
    public void TestRunThrowingSealableConsumerReportsThroughThrowingChannel()
    {
        bool fired = false;
        // The convenience Action<ISealable> overload is emitted as an instance method (a pre-existing
        // throwing-closure-convenience-overload quirk in ThrowingClosureSimplificationEmitter,
        // orthogonal to proxy suppression), so it is not reachable via the static `Functions` type
        // alias. Call the canonical SwiftResult-returning static overload directly — either overload
        // routes through the same suppressed-arm UCO callback (the throwing channel under test).
        Func<ISealable, Swift.SwiftResult<Swift.SwiftVoid, SwiftError>> cb =
            _ => { fired = true; return Swift.SwiftResult<Swift.SwiftVoid, SwiftError>.FromSuccess(Swift.SwiftVoid.Value); };
        AssertThrows<SwiftException>(
            () => TestLibFunctions.RunThrowingSealableConsumer(cb),
            "RunThrowingSealableConsumer's throwing [UnmanagedCallersOnly] callback must report the " +
            "suppressed proxy through *errorOut; Swift rethrows it and C# surfaces a SwiftException.");
        AssertFalse(fired,
            "The throwing consumer's user delegate must never fire — the callback reports through " +
            "*errorOut before any existential deserialization.");
    }

    // ---- PRODUCE: closure RETURN any Sealable (Swift-closure-as-delegate invoke thunk) ----

    /// <summary>
    /// PRODUCE — closure return. <c>GetSealableProducer() -&gt; () -&gt; any Sealable</c>: the invoke-thunk
    /// helper would build a suppressed proxy per invocation, so the member is a throw stub.
    /// </summary>
    public void TestGetSealableProducerThrows()
    {
        AssertMethodPoisoned(typeof(TestLibFunctions), "GetSealableProducer",
            "GetSealableProducer returns a closure producing `any Sealable`; its invoke thunk would " +
            "build a suppressed SealableProxy, so the member must be compile-poisoned (SB0006).");
    }

    /// <summary>
    /// PRODUCE — closure return with a struct parameter, which the invoke thunk takes by address;
    /// still a throw stub.
    /// </summary>
    public void TestGetSealableProducerWithParamThrows()
    {
        AssertMethodPoisoned(typeof(TestLibFunctions), "GetSealableProducerWithParam",
            "GetSealableProducerWithParam returns a (SealableTag) -> any Sealable closure; its invoke thunk " +
            "would build a suppressed SealableProxy, so the member must be compile-poisoned (SB0006).");
    }

    /// <summary>
    /// PRODUCE — throwing closure return. Routes through the throwing-closure invoke-thunk emitter's
    /// success-payload path; still a throw stub.
    /// </summary>
    public void TestGetThrowingSealableProducerThrows()
    {
        AssertMethodPoisoned(typeof(TestLibFunctions), "GetThrowingSealableProducer",
            "GetThrowingSealableProducer returns a () throws -> any Sealable closure; the throwing invoke " +
            "thunk's success-payload path would build a suppressed SealableProxy, so the member must be poisoned (SB0006).");
    }

    // ---- PRODUCE: indirect-return closure ARG (Category A) — not invocation-tested ----

    /// <summary>
    /// PRODUCE — indirect-return closure ARG (Category A). <c>RunIndirectSealableConsumer((any Sealable)
    /// -&gt; Int32?)</c> forces the indirect-return callback emitter (the bound-generic <c>Int32?</c>
    /// return). With the proxy suppressed the helper <c>[UnmanagedCallersOnly]</c> callback cannot
    /// checkpoint-throw (Hazard D) and cannot leave the Swift-allocated indirect-result buffer
    /// uninitialized, so it FailFasts — which aborts the process by design. There is no observable
    /// managed exception to assert, so this channel is covered structurally (the generated callback
    /// routes through FailFast inside the UCO guard, asserted by CatchFreeUcoValidatorTests) rather
    /// than by invocation.
    /// </summary>
    [Skip("Category A indirect-return suppressed-arg callback FailFasts (process abort) by design — " +
          "not invocation-testable; covered structurally by CatchFreeUcoValidatorTests.")]
    public void TestRunIndirectSealableConsumerFailFastsByDesign()
    {
        // Intentionally not invoked: RunIndirectSealableConsumer would abort the process via FailFast.
        // See the doc comment above for why this is a structural-only gate.
    }

    // ---- PRODUCE: reverse-dispatch existential return proxy bodies (Category B) ----

    /// <summary>
    /// PRODUCE — reverse-dispatch existential return. <c>MakeSealableVending(Int32) -&gt; any
    /// SealableVending</c> returns a usable <c>SealableVendingProxy</c> (SealableVending has no init()
    /// requirement). Each of its existential-returning members — scalar method/property and the
    /// COLLECTION method/property — reverse-dispatches into Swift and would build a suppressed
    /// <c>SealableProxy</c>, so every member body throws while the interface members stay.
    /// </summary>
    public void TestSealableVendingProxyMembersThrow()
    {
        var vending = TestLibFunctions.MakeSealableVending(3);
        try
        {
            AssertThrows<NotSupportedException>(
                () => vending.GetVendSealable(),
                "SealableVendingProxy.GetVendSealable() returns `any Sealable` via reverse dispatch; " +
                "the proxy method body must throw NotSupportedException.");
            AssertThrows<NotSupportedException>(
                () => { var _ = vending.CurrentSealable; },
                "SealableVendingProxy.CurrentSealable getter returns `any Sealable`; must throw.");
            AssertThrows<NotSupportedException>(
                () => vending.GetVendManySealables(),
                "SealableVendingProxy.GetVendManySealables() returns [any Sealable] via the collection " +
                "reverse-dispatch path; must throw.");
            AssertThrows<NotSupportedException>(
                () => { var _ = vending.AllSealables; },
                "SealableVendingProxy.AllSealables getter returns [any Sealable] via the collection " +
                "reverse-dispatch getter path; must throw.");
        }
        finally
        {
            (vending as IDisposable)?.Dispose();
        }
    }

    // ---- PRODUCE: concrete-type subscript existential return (Category B-collection + scalar) ----

    /// <summary>
    /// PRODUCE — concrete subscript returning a COLLECTION. <c>SealableShelf[Int32] -&gt; [any Sealable]</c>:
    /// the indexer getter projects each element via a suppressed proxy, so the getter is a throw stub
    /// while the indexer member stays.
    /// </summary>
    public void TestSealableShelfSubscriptThrows()
    {
        AssertIndexerGetterPoisoned(typeof(SealableShelf),
            "SealableShelf's subscript returns [any Sealable]; the indexer getter would project each " +
            "element via a suppressed SealableProxy, so it must be compile-poisoned (SB0006).");
    }

    /// <summary>
    /// PRODUCE — concrete subscript returning a SCALAR. <c>SealableRack[Int32] -&gt; any Sealable</c>:
    /// the scalar-existential indexer getter delegates to the wrapper cdecl accessor, whose existential
    /// PRODUCE is gated, so the getter is a throw stub.
    /// </summary>
    public void TestSealableRackSubscriptThrows()
    {
        AssertIndexerGetterPoisoned(typeof(SealableRack),
            "SealableRack's subscript returns a scalar `any Sealable`; the indexer getter delegates to a " +
            "wrapper accessor that restubs to a produce-throw, so the public getter must be compile-poisoned (SB0006).");
    }

    // ---- PRODUCE: existential-bypass adapter existential return (Category C) ----

    /// <summary>
    /// PRODUCE — existential-bypass adapter. <c>SealableBypassHost.produceSealable(tag: any Sealable =
    /// SealableIntCell()) -&gt; any Sealable</c>: the bypass adapter fires (HasExistentialArg) and owns
    /// the whole emission; its existential-return wrap would build a suppressed proxy, so both the
    /// defaulted and explicit overloads keep the public member but throw.
    /// </summary>
    public void TestSealableBypassHostProduceThrows()
    {
        AssertMethodPoisoned(typeof(SealableBypassHost), "ProduceSealable",
            "Both SealableBypassHost.ProduceSealable overloads return `any Sealable` via the bypass adapter; " +
            "the existential-return wrap would build a suppressed SealableProxy, so every overload must be " +
            "compile-poisoned (SB0006).");
    }

    // ============================================================
    // Change-8f gap-shape channels: the four ungated trigger-#3 sites the r2 reviews surfaced
    // (container property setter, container subscript setter, optional-collection async return,
    // container closure arg). Each is the SAME suppressed-proxy-reference decision at an emit site
    // the first change-8 passes missed and the CoGater still masked textually.
    // ============================================================

    // ---- CONSUME (set) + PRODUCE (get) — collection-valued existential PROPERTY ----

    /// <summary>
    /// CONSUME — collection property setter. <c>SealableCollectionHolder.Sealables</c> set boxes each
    /// element through the general (container) projection path whose <c>ProjectionContext</c> now carries
    /// EmissionContext, so the per-element <c>CreateOwnedExistential1&lt;ISealable&gt;(e)</c> drops its wrap
    /// lambda; the non-existential <c>GetCount()</c> read-back observes the round-trip.
    /// </summary>
    public void TestSealableCollectionHolderSetterRoundTrips()
    {
        var cells = new List<SealableIntCell> { new SealableIntCell(2), new SealableIntCell(3), new SealableIntCell(5) };
        try
        {
            using var holder = new SealableCollectionHolder();
            holder.Sealables = new List<ISealable>(cells);
            var count = holder.GetCount();
            TestLogger.Info($"SealableCollectionHolder.Sealables = [3 cells]; GetCount() = {count}");
            AssertEqual(3, count,
                "SealableCollectionHolder.Sealables collection setter must box each element via the " +
                "EmissionContext-armed container projection (wrap lambda dropped) and store them; " +
                "GetCount() reads the stored count back Swift-side.");
        }
        finally
        {
            foreach (var c in cells) c.Dispose();
        }
    }

    /// <summary>
    /// PRODUCE — collection property getter. <c>SealableCollectionHolder.Sealables</c> get returns
    /// <c>[any Sealable]</c>, so the getter is a throw stub while the setter (CONSUME) stays usable.
    /// </summary>
    public void TestSealableCollectionHolderGetterThrows()
    {
        AssertGetterPoisoned(typeof(SealableCollectionHolder), "Sealables",
            "SealableCollectionHolder.Sealables getter returns [any Sealable] (PRODUCE) and must be " +
            "compile-poisoned (SB0006) even though the collection setter on the same property stays usable (CONSUME).");
    }

    // ---- CONSUME (set) + PRODUCE (get) — collection-valued existential SUBSCRIPT ----

    /// <summary>
    /// CONSUME — collection subscript setter. <c>SealableSettableRack[Int32] = [any Sealable]</c> boxes each
    /// element through <c>SubscriptHandler.EmitIndexerSetter</c>'s now-EmissionContext-armed projection
    /// (wrap lambda dropped); the non-existential <c>Count(Int32)</c> read-back observes the round-trip
    /// without touching the throw-stub collection getter.
    /// </summary>
    public void TestSealableSettableRackSubscriptSetterRoundTrips()
    {
        var cells = new List<SealableIntCell> { new SealableIntCell(1), new SealableIntCell(2) };
        try
        {
            using var rack = new SealableSettableRack();
            rack[0] = new List<ISealable>(cells);
            var count = rack.Count(0);
            TestLogger.Info($"SealableSettableRack[0] = [2 cells]; Count(0) = {count}");
            AssertEqual(2, count,
                "SealableSettableRack collection subscript setter must box each element via the " +
                "EmissionContext-armed SubscriptHandler projection (wrap lambda dropped) and store them; " +
                "Count(0) reads the stored count back Swift-side.");
        }
        finally
        {
            foreach (var c in cells) c.Dispose();
        }
    }

    /// <summary>
    /// PRODUCE — collection subscript getter. <c>SealableSettableRack[Int32] -&gt; [any Sealable]</c> get is a
    /// throw stub (the indexer getter probe restubs it) while the setter (CONSUME) stays usable.
    /// </summary>
    public void TestSealableSettableRackSubscriptGetterThrows()
    {
        AssertIndexerGetterPoisoned(typeof(SealableSettableRack),
            "SealableSettableRack's subscript returns [any Sealable]; the indexer getter would project each " +
            "element via a suppressed SealableProxy, so it must be compile-poisoned (SB0006) even though " +
            "the collection subscript setter stays usable.");
    }

    // ---- PRODUCE: async OPTIONAL-of-COLLECTION existential return ----

    /// <summary>
    /// PRODUCE — async optional-collection return. <c>MakeManySealablesAsyncOptional(Int32) -&gt;
    /// [any Sealable]?</c>: the optional projection is built by <c>AsyncHarnessEmitter.ProjectReturn</c>,
    /// whose inner container per-element PRODUCE now throws <c>SuppressedProxyReferenceException</c>
    /// (caught in <c>TryGetOptionalMarshalType</c>, surfaced as <c>proxySuppressed</c>); the completion
    /// callback faults the awaiting Task with <c>NotSupportedException</c> rather than referencing the
    /// absent proxy. Distinct emit path from the non-optional async collection return.
    /// </summary>
    public void TestMakeManySealablesAsyncOptionalReturnFaults()
    {
        AssertMethodPoisoned(typeof(TestLibFunctions), "MakeManySealablesAsyncOptionalAsync",
            "MakeManySealablesAsyncOptional returns Task<[any Sealable]?>; the async optional-collection " +
            "ProjectReturn path needs the suppressed SealableProxy per element, so the async producer is " +
            "compile-poisoned (SB0006). Distinct emit path from the non-optional async collection return.");
    }

    // ---- PRODUCE: container closure ARG ([any Sealable]) -> Void ----

    /// <summary>
    /// PRODUCE — container closure ARG. <c>RunSealableListConsumer(([any Sealable]) -&gt; Void)</c> hands the
    /// C# callback a Swift-vended array of existentials it would deserialize per element via a suppressed
    /// proxy. <c>IsProxyReferenceSuppressed</c> now recurses into the container element, so the
    /// suppressed-arm <c>[UnmanagedCallersOnly]</c> callback is a guarded no-op: the user delegate never
    /// fires and the call completes without throwing (matching the scalar <c>RunSealableConsumer</c> twin).
    /// </summary>
    public void TestRunSealableListConsumerCallbackIsNoOp()
    {
        bool fired = false;
        TestLibFunctions.RunSealableListConsumer(_ => fired = true);
        AssertFalse(fired,
            "RunSealableListConsumer's [UnmanagedCallersOnly] callback must be a guarded no-op when " +
            "SealableProxy is suppressed — the container element existential cannot be deserialized, so " +
            "the user delegate must never fire and the call must still complete without throwing.");
    }

    // ============================================================
    // REVERSE-DISPATCH RECEIVER channels (B3, 2026-06-29)
    //
    // SealableSink / SealableAccepting / SealableSubscriptSink have NO init() requirement, so their
    // OWN proxies (SealableSinkProxy / SealableAcceptingProxy / SealableSubscriptSinkProxy) ARE emitted.
    // The suppressed proxy is the inner `any Sealable` payload's SealableProxy. The proxy's
    // reverse-dispatch receiver trampolines — Receive_sealable_set (a settable existential property's
    // setter receiver), Receive_consume_* (an existential method param's receiver), and
    // Receive_subscript_*_set (a settable existential subscript's setter receiver) — would CONSUME a
    // Swift `any Sealable` into a C# ISealable via `new SealableProxy(...)`, which throws
    // SuppressedProxyReferenceException during string projection. BEFORE the B3 fix that
    // exception propagated uncaught to StringEmitter.EmitModule and aborted the WHOLE module
    // (no .cs produced) — the failure a third-party delegate-content protocol hit. The fix degrades
    // just those receivers to a fail-fast stub (keeping the &Receive_* static-init address-take
    // valid) so the rest of the module ships.
    //
    // The reverse-dispatch FailFast itself is unreachable from these fixtures (no Swift entry
    // point hands a C# ISealableSink/ISealableAccepting back to Swift to call its setter/method),
    // and a degraded receiver aborts the process if ever invoked — so it is covered STRUCTURALLY
    // (compile gate: the receiver symbol stays defined, 0 CS errors; emission report:
    // degradedReverseDispatchReceivers lists both members; SWIFTBIND061 warns per member). What
    // these runtime tests prove is the GRACEFUL-DEGRADATION outcome the fix exists for: the module
    // emitted at all, and the FORWARD-dispatch surface on the proxy-emitted protocols still works.
    // ============================================================

    /// <summary>
    /// B3 graceful degradation — settable existential property. <c>SealableSink</c> is the
    /// receiver-setter shape a third-party delegate-content protocol hit (a settable <c>any Sealable</c> property on a
    /// proxy-emitted protocol). Before the fix the suppressed-proxy reference on the
    /// <c>Receive_sealable_set</c> receiver aborted the whole module. Now the module ships:
    /// <c>SealableSinkImpl</c> constructs, the forward setter (CONSUME) round-trips through
    /// <c>GetCurrentValue()</c>, and the forward getter (PRODUCE) throws as a normal degraded member.
    /// </summary>
    public void TestSealableSinkForwardRoundTripsModuleEmitted()
    {
        using var sink = new SealableSinkImpl(3);
        AssertEqual(3, sink.GetCurrentValue(),
            "SealableSinkImpl(3) must construct and read back sealedValue() == 3. If the module had " +
            "aborted on the suppressed-proxy Receive_sealable_set receiver (the pre-B3 behaviour), none " +
            "of these types would exist — this is the graceful-degradation headline assertion.");

        using var cell = new SealableIntCell(9);
        sink.Sealable = cell;
        AssertEqual(9, sink.GetCurrentValue(),
            "SealableSink.Sealable forward setter (CONSUME) must box and store the conformer; " +
            "GetCurrentValue() reads sealedValue() back Swift-side, proving the forward setter round-trip " +
            "survives even though the reverse-dispatch Receive_sealable_set receiver degraded.");

        AssertGetterPoisoned(typeof(SealableSinkImpl), "Sealable",
            "SealableSinkImpl.Sealable forward getter returns `any Sealable` (PRODUCE) and is a normal degraded " +
            "member, compile-poisoned (SB0006); the settable property still emits a usable setter.");
    }

    /// <summary>
    /// B3 graceful degradation — Swift-vended settable existential. <c>MakeSealableSink(7)</c> returns a
    /// non-null <c>ISealableSink</c> (the <c>SealableSinkProxy</c>/factory emitted, not aborted on the
    /// suppressed <c>Receive_sealable_set</c> receiver) — that non-null return IS the graceful-degradation
    /// headline. The returned value is a Swift-VENDED existential, so a forward <c>Sealable</c> getter on it
    /// throws the PRE-EXISTING "Swift-backed existential container" limitation (forward member access is
    /// only supported when the proxy wraps a C# implementation — see ProtocolProxyEmitter.InterfaceImpl.cs),
    /// NOT a B3 abort.
    /// </summary>
    public void TestMakeSealableSinkReturnsSwiftVendedExistential()
    {
        var sink = TestLibFunctions.MakeSealableSink(7);
        try
        {
            AssertNotNull(sink,
                "MakeSealableSink(7) must return a non-null ISealableSink — proving the module emitted " +
                "(factory + SealableSinkProxy present) instead of aborting on the suppressed " +
                "Receive_sealable_set receiver. This is the graceful-degradation headline assertion.");

            AssertThrows<NotSupportedException>(
#pragma warning disable SB0003 // deliberately calling the member the generator marked non-dispatchable
                () => { var _ = sink.Sealable; },
#pragma warning restore SB0003
                "The `any Sealable` getter on a SWIFT-VENDED existential hits the pre-existing 'Swift-backed " +
                "existential container' forward-dispatch limitation (only supported when the proxy wraps a " +
                "C# impl) — unrelated to B3.");
        }
        finally
        {
            (sink as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// B3 graceful degradation — existential method parameter. <c>SealableAccepting.consume(any Sealable)</c>
    /// is a proxy-emitted protocol whose <c>Receive_consume_*</c> receiver would CONSUME a Swift
    /// existential via the suppressed proxy. The forward <c>Consume(ISealable)</c> (CONSUME) round-trips:
    /// boxing a <c>SealableIntCell(13)</c> and dispatching <c>sealedValue()</c> Swift-side returns 13.
    /// </summary>
    public void TestSealableAcceptingForwardConsumeRoundTrips()
    {
        using var accepting = new SealableAcceptingImpl();
        using var cell = new SealableIntCell(13);
        var result = accepting.Consume(cell);
        TestLogger.Info($"SealableAcceptingImpl().Consume(SealableIntCell(13)) = {result}");
        AssertEqual(13, result,
            "SealableAccepting.Consume forward method (CONSUME) must box the ISealable arg and dispatch " +
            "sealedValue() Swift-side, returning 13 — proving the forward param channel survives even " +
            "though the reverse-dispatch Receive_consume_* receiver degraded to a fail-fast stub.");
    }

    /// <summary>
    /// B3 graceful degradation — Swift-vended method-param existential. <c>MakeSealableAccepting()</c>
    /// returns a non-null <c>ISealableAccepting</c> (the <c>SealableAcceptingProxy</c>/factory emitted,
    /// not aborted on the suppressed <c>Receive_consume_*</c> receiver) — that non-null return IS the
    /// graceful-degradation headline. The returned value is a Swift-VENDED existential, so a forward
    /// <c>Consume</c> call on it throws the PRE-EXISTING "Swift-backed existential container" limitation
    /// (forward C#→Swift method dispatch is only supported when the proxy wraps a C# implementation —
    /// see ProtocolProxyEmitter.InterfaceImpl.cs), NOT a B3 abort. Contrast the sibling
    /// <see cref="TestSealableAcceptingForwardConsumeRoundTrips"/>, which forward-calls <c>Consume</c> on a
    /// CONCRETE <c>SealableAcceptingImpl</c> (not an existential) and round-trips.
    /// </summary>
    public void TestMakeSealableAcceptingReturnsSwiftVendedExistential()
    {
        var accepting = TestLibFunctions.MakeSealableAccepting();
        try
        {
            AssertNotNull(accepting,
                "MakeSealableAccepting() must return a non-null ISealableAccepting — proving the module " +
                "emitted (factory + SealableAcceptingProxy present) instead of aborting on the suppressed " +
                "Receive_consume_* receiver. This is the graceful-degradation headline assertion.");

            using var cell = new SealableIntCell(21);
            AssertThrows<NotSupportedException>(
#pragma warning disable SB0003 // deliberately calling the member the generator marked non-dispatchable
                () => { var _ = accepting.Consume(cell); },
#pragma warning restore SB0003
                "Consume on a SWIFT-VENDED any SealableAccepting hits the pre-existing 'Swift-backed " +
                "existential container' forward-dispatch limitation (only supported when the proxy wraps a " +
                "C# impl) — unrelated to B3. The concrete-class path round-trips in " +
                "TestSealableAcceptingForwardConsumeRoundTrips.");
        }
        finally
        {
            (accepting as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// B3 graceful degradation — settable existential SUBSCRIPT. <c>SealableSubscriptSink</c> is the
    /// subscript analogue of <c>SealableSink</c> (a settable <c>any Sealable</c> subscript on a
    /// proxy-emitted protocol), exercising the <c>Receive_subscript_*_set</c> receiver channel that the
    /// other reverse-dispatch fixtures don't reach. Before the fix the suppressed-proxy reference on that
    /// receiver aborted the whole module. Now the module ships: <c>SealableSubscriptSinkImpl</c>
    /// constructs, the forward subscript setter (CONSUME) round-trips through <c>ValueAt(int)</c>, and the
    /// forward subscript getter (PRODUCE) throws as a normal degraded member.
    /// </summary>
    public void TestSealableSubscriptSinkForwardRoundTripsModuleEmitted()
    {
        using var sink = new SealableSubscriptSinkImpl(5);
        AssertEqual(5, sink.ValueAt(0),
            "SealableSubscriptSinkImpl(5) must construct and read back sealedValue() == 5 at index 0. If the " +
            "module had aborted on the suppressed-proxy Receive_subscript_*_set receiver (the pre-B3 " +
            "behaviour), none of these types would exist — the graceful-degradation headline assertion.");

        using var cell = new SealableIntCell(8);
        sink[1] = cell;
        AssertEqual(8, sink.ValueAt(1),
            "SealableSubscriptSink subscript forward setter (CONSUME) must box and store the conformer; " +
            "ValueAt(1) reads sealedValue() back Swift-side, proving the forward subscript setter round-trip " +
            "survives even though the reverse-dispatch Receive_subscript_*_set receiver degraded.");

        AssertIndexerGetterPoisoned(typeof(SealableSubscriptSinkImpl),
            "SealableSubscriptSinkImpl subscript forward getter returns `any Sealable` (PRODUCE) and is a normal " +
            "degraded member, compile-poisoned (SB0006); the settable subscript still emits a usable setter.");
    }

    /// <summary>
    /// B3 graceful degradation — Swift-vended settable existential subscript.
    /// <c>MakeSealableSubscriptSink(7)</c> returns a non-null <c>ISealableSubscriptSink</c> (the
    /// <c>SealableSubscriptSinkProxy</c>/factory emitted, not aborted on the suppressed
    /// <c>Receive_subscript_*_set</c> receiver) — that non-null return IS the graceful-degradation
    /// headline. The returned value is a Swift-VENDED existential, so a forward subscript getter on it
    /// throws the PRE-EXISTING "Swift-backed existential container" limitation (forward member access is
    /// only supported when the proxy wraps a C# implementation — see
    /// ProtocolProxyEmitter.InterfaceImpl.cs), NOT a B3 abort.
    /// </summary>
    public void TestMakeSealableSubscriptSinkReturnsSwiftVendedExistential()
    {
        var sink = TestLibFunctions.MakeSealableSubscriptSink(7);
        try
        {
            AssertNotNull(sink,
                "MakeSealableSubscriptSink(7) must return a non-null ISealableSubscriptSink — proving the " +
                "module emitted (factory + SealableSubscriptSinkProxy present) instead of aborting on the " +
                "suppressed Receive_subscript_*_set receiver. This is the graceful-degradation headline.");

            AssertThrows<NotSupportedException>(
#pragma warning disable SB0003 // deliberately calling the member the generator marked non-dispatchable
                () => { var _ = sink[0]; },
#pragma warning restore SB0003
                "The `any Sealable` subscript getter on a SWIFT-VENDED existential hits the pre-existing " +
                "'Swift-backed existential container' forward-dispatch limitation (only supported when the " +
                "proxy wraps a C# impl) — unrelated to B3.");
        }
        finally
        {
            (sink as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// PRODUCE — CS0542-renamed explicit-interface bridge. <c>SealableCollider</c>'s property
    /// <c>sealableCollider</c> projects to the SAME C# name as its enclosing type, so the generator
    /// CS0542-renames the public property to <c>SealableColliderValue</c> and emits an explicit-interface
    /// bridge <c>ISealableColliderProtocol.SealableCollider</c>. Because the property is <c>any Sealable</c>
    /// (SealableProxy suppressed) the public renamed getter is compile-poisoned (SB0006). The bridge getter
    /// must NOT read the poisoned public property, which would be a CS0619 compile error that fails the whole
    /// binding build — instead it emits a direct throw (routed on the property-level getter-poison flag, the
    /// same uniform path as the collection twin below). That the fixture compiles at all is the primary gate;
    /// this test additionally locks (a) the public renamed getter is poisoned, and (b) the interface-bridge
    /// read stays a *runtime* throw (interface-contract reads stay runtime-throws, never compile-poisoned).
    /// </summary>
    public void TestSealableColliderRenamedBridgeStaysCompileSafe()
    {
        using var collider = TestLibFunctions.MakeSealableCollider(9);

        // Forward-dispatch construction is observable without touching the suppressed-proxy read.
        AssertEqual(9, collider.GetColliderValue(),
            "MakeSealableCollider(9).GetColliderValue() must round-trip the seed via forward dispatch — " +
            "if this throws, the fixture didn't construct the collider (SealableIntCell not boxed in).");

        // (a) The CS0542-renamed PUBLIC getter is compile-poisoned. Read via reflection — a direct
        // `collider.SealableColliderValue` read would itself be a CS0619 compile error.
        AssertGetterPoisoned(typeof(SealableCollider), "SealableColliderValue",
            "SealableCollider.SealableColliderValue reads `any Sealable` with SealableProxy suppressed, so its " +
            "public getter must carry [Obsolete(error:true, DiagnosticId=SB0006)].");

        // (b) The explicit-interface bridge is NOT poisoned (interface contracts stay runtime-throws), so
        // reading it compiles and throws NotSupportedException at runtime via a direct throw — NOT by reading
        // the poisoned public property.
        var asProtocol = (ISealableColliderProtocol)collider;
        AssertThrows<NotSupportedException>(
            () => { var _ = asProtocol.SealableCollider; },
            "The ISealableColliderProtocol.SealableCollider bridge read must throw NotSupportedException at " +
            "runtime (a direct throw). If the bridge instead read the poisoned public property, the " +
            "generated binding would have failed to compile (CS0619).");
    }

    /// <summary>
    /// PRODUCE — CS0542-renamed explicit-interface bridge, COLLECTION-element poison twin of
    /// <see cref="TestSealableColliderRenamedBridgeStaysCompileSafe"/>. <c>SealableColliderList</c>'s
    /// <c>[any Sealable]</c> property collides with its type name → CS0542 rename → poisoned public getter +
    /// explicit-interface bridge. Unlike the scalar twin, this getter is poisoned by the collection-element
    /// projection catch (no accessor side-table entry; the private accessor returns the raw Swift array), so
    /// the bridge must route on the property-level getter-poison flag and emit a DIRECT throw — it cannot
    /// delegate to the raw accessor. Compilation is the primary gate; this test locks the poison + runtime
    /// throw.
    /// </summary>
    public void TestSealableColliderListRenamedBridgeStaysCompileSafe()
    {
        using var list = TestLibFunctions.MakeSealableColliderList(4);

        AssertEqual(2, list.GetListCount(),
            "MakeSealableColliderList(4).GetListCount() must be 2 (the fixture boxes two SealableIntCells) — " +
            "if this throws, forward-dispatch construction of the collection collider failed.");

        AssertGetterPoisoned(typeof(SealableColliderList), "SealableColliderListValue",
            "SealableColliderList.SealableColliderListValue reads `[any Sealable]` with SealableProxy suppressed, " +
            "so its public getter must carry [Obsolete(error:true, DiagnosticId=SB0006)].");

        var asProtocol = (ISealableColliderListProtocol)list;
        AssertThrows<NotSupportedException>(
            () => { var _ = asProtocol.SealableColliderList; },
            "The ISealableColliderListProtocol.SealableColliderList bridge read must throw NotSupportedException " +
            "at runtime (direct throw). If the bridge read the poisoned public property, the generated binding " +
            "would have failed to compile (CS0619) — the collection-element poison path.");
    }
}
