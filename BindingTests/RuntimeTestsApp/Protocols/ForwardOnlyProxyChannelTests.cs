// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices.Swift;
using System.Threading.Tasks;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using SwiftBindingsTestLib.SwiftInterop;
using Swift.Runtime;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Runtime gate for the forward-only (read-only) proxy. The Swift fixture lives in
/// <c>BindingTests/Sources/SwiftBindingsTestLib/Protocols/ForwardOnlyProxyChannels.swift</c>.
///
/// <para>
/// <c>Boxable</c> has an <c>init()</c> requirement, so EveryProtocol cannot conform and a C# type
/// cannot conform back to it. Every other requirement forward-dispatches, so <c>BoxableProxy</c> is
/// emitted forward-only: it wraps a Swift-vended <c>any Boxable</c> and dispatches to the Swift value.
/// </para>
///
/// <list type="bullet">
///   <item><b>PRODUCE</b> (return, property and subscript get, enum payload read, async result,
///   closure argument, closure return): every channel hands C# a usable proxy whose
///   <c>GetBoxedValue()</c> returns the value Swift put there.</item>
///   <item><b>CONSUME</b> (parameter, array element, closure return, enum case, property and subscript
///   set): a Swift-vended conformer — a concrete Swift-type binding or a value read back from Swift —
///   round-trips. A C#-authored conformer cannot reach Swift; it fails fast with
///   <see cref="NotSupportedException"/> from the proxy's C#-implementation constructor, and the
///   consuming methods carry the SB0008 warning (see <c>ReverseDispatchHonestyTests</c>).</item>
/// </list>
///
/// The suppressed-proxy twin of every channel, on <c>Sealable</c>, is pinned by
/// <c>SuppressedProxyChannelTests</c>.
/// </summary>
public class ForwardOnlyProxyChannelTests : TestBase
{
    public ForwardOnlyProxyChannelTests(TestResults results) : base(results) { }

    /// <summary>A C#-authored conformer: forward-only means it can never be marshalled into Swift.</summary>
    private sealed class ManagedBoxable : IBoxable
    {
        public int GetBoxedValue() => 99;
    }

    private static void DisposeAll(IEnumerable<object?>? values)
    {
        if (values == null)
            return;
        foreach (var v in values)
            (v as IDisposable)?.Dispose();
    }

    private void AssertValues(IReadOnlyList<IBoxable>? actual, int[] expected, string context)
    {
        AssertNotNull(actual, $"{context}: the collection must be materialized, not null.");
        var values = actual!.Select(b =>
        {
            AssertNotNull(b, $"{context}: every element must be a usable forward proxy.");
            return b.GetBoxedValue();
        }).ToArray();
        AssertEqual(string.Join(",", expected), string.Join(",", values),
            $"{context}: each element must read back the value Swift stored in it, in order.");
    }

    private void AssertForwardProxy(IBoxable? value, int expected, string context)
    {
        AssertNotNull(value, $"{context}: a Swift-vended any Boxable must arrive as a usable forward proxy.");
        AssertEqual(expected, value!.GetBoxedValue(),
            $"{context}: the forward proxy must dispatch boxedValue() to the Swift value and return what Swift put there.");
    }

    // ---- PRODUCE: sync returns ----

    public void TestMakeBoxableReturnsSwiftValue()
    {
        var b = TestLibFunctions.MakeBoxable(5);
        try { AssertForwardProxy(b, 5, "MakeBoxable(5)"); }
        finally { (b as IDisposable)?.Dispose(); }
    }

    public void TestMakeBoxablesArrayReturnsSwiftValues()
    {
        var list = TestLibFunctions.MakeBoxables(new[] { 2, 3, 5 });
        try { AssertValues(list, new[] { 2, 3, 5 }, "MakeBoxables([2,3,5])"); }
        finally { DisposeAll(list); }
    }

    // ---- PRODUCE: property, enum payload, subscripts ----

    public void TestBoxableHolderGetterReturnsSwiftValue()
    {
        using var holder = new BoxableHolder();
        var initial = holder.Boxable;
        try { AssertForwardProxy(initial, 0, "BoxableHolder.Boxable (initial)"); }
        finally { (initial as IDisposable)?.Dispose(); }

        using var cell = new BoxableIntCell(9);
        holder.Boxable = cell;
        AssertEqual(9, holder.GetCurrentValue(), "BoxableHolder.Boxable setter must store the conformer Swift-side.");
        var updated = holder.Boxable;
        try { AssertForwardProxy(updated, 9, "BoxableHolder.Boxable (after set)"); }
        finally { (updated as IDisposable)?.Dispose(); }
    }

    public void TestOptionalBoxableHolderRoundTrips()
    {
        using var holder = new OptionalBoxableHolder();
        AssertNull(holder.MaybeBoxable, "OptionalBoxableHolder.MaybeBoxable starts nil and must read back null.");

        using var cell = new BoxableIntCell(6);
        holder.MaybeBoxable = cell;
        AssertTrue(holder.HasValue(), "OptionalBoxableHolder.MaybeBoxable setter must store the conformer.");
        var read = holder.MaybeBoxable;
        try { AssertForwardProxy(read, 6, "OptionalBoxableHolder.MaybeBoxable"); }
        finally { (read as IDisposable)?.Dispose(); }

        holder.MaybeBoxable = null;
        AssertFalse(holder.HasValue(), "Setting MaybeBoxable to null must clear it Swift-side.");
        AssertNull(holder.MaybeBoxable, "MaybeBoxable must read back null after being cleared.");
    }

    public void TestBoxableCarrierTryGetReturnsSwiftValue()
    {
        using var cell = new BoxableIntCell(4);
        using var carrier = BoxableCarrier.Boxed(cell);
        AssertEqual(4, carrier.GetPayloadValue(), "BoxableCarrier.Boxed must store the payload Swift-side.");
        AssertTrue(carrier.TryGetBoxed(out var payload), "TryGetBoxed must match the .boxed case.");
        try { AssertForwardProxy(payload, 4, "BoxableCarrier.TryGetBoxed"); }
        finally { (payload as IDisposable)?.Dispose(); }
    }

    public void TestBoxableBoundCarrierTryGetManyReturnsSwiftValues()
    {
        var cells = new List<BoxableIntCell> { new(2), new(3), new(5) };
        try
        {
            using var carrier = BoxableBoundCarrier.Many(new List<IBoxable>(cells));
            AssertEqual(3, carrier.GetCount(), "BoxableBoundCarrier.Many must store every element.");
            AssertTrue(carrier.TryGetMany(out var items), "TryGetMany must match the .many case.");
            try { AssertValues(items, new[] { 2, 3, 5 }, "BoxableBoundCarrier.TryGetMany"); }
            finally { DisposeAll(items); }
        }
        finally { DisposeAll(cells); }
    }

    public void TestBoxableBoundCarrierTryGetMaybeReturnsSwiftValue()
    {
        using (var cell = new BoxableIntCell(7))
        using (var present = BoxableBoundCarrier.Maybe(cell))
        {
            AssertTrue(present.TryGetMaybe(out var value), "TryGetMaybe must match the .maybe case.");
            try { AssertForwardProxy(value, 7, "BoxableBoundCarrier.Maybe(7).TryGetMaybe"); }
            finally { (value as IDisposable)?.Dispose(); }
        }
        using (var absent = BoxableBoundCarrier.Maybe(null))
        {
            AssertTrue(absent.TryGetMaybe(out var value), "TryGetMaybe must match the .maybe case even with a nil payload.");
            AssertNull(value, "BoxableBoundCarrier.Maybe(nil).TryGetMaybe must read back null.");
        }
    }

    public void TestBoxableShelfSubscriptReturnsSwiftValues()
    {
        using var shelf = new BoxableShelf(3);
        var items = shelf[0];
        try { AssertValues(items, new[] { 0, 1, 2 }, "BoxableShelf[0]"); }
        finally { DisposeAll(items); }
    }

    public void TestBoxableRackSubscriptReturnsSwiftValue()
    {
        using var rack = new BoxableRack(6);
        var b = rack[0];
        try { AssertForwardProxy(b, 6, "BoxableRack[0]"); }
        finally { (b as IDisposable)?.Dispose(); }
    }

    public void TestBoxableBypassHostProduceReturnsSwiftValue()
    {
        using var host = new BoxableBypassHost();
        using var cell = new BoxableIntCell(8);
        var echoed = host.ProduceBoxable(cell);
        try { AssertForwardProxy(echoed, 8, "BoxableBypassHost.ProduceBoxable(cell 8)"); }
        finally { (echoed as IDisposable)?.Dispose(); }

        var defaulted = host.ProduceBoxable();
        try { AssertForwardProxy(defaulted, 0, "BoxableBypassHost.ProduceBoxable() (Swift default argument)"); }
        finally { (defaulted as IDisposable)?.Dispose(); }
    }

    public void TestBoxableCollectionHolderRoundTrips()
    {
        var cells = new List<BoxableIntCell> { new(1), new(4) };
        try
        {
            using var holder = new BoxableCollectionHolder();
            holder.Boxables = new List<IBoxable>(cells);
            AssertEqual(2, holder.GetCount(), "BoxableCollectionHolder.Boxables setter must store every element.");
            var items = holder.Boxables;
            try { AssertValues(items, new[] { 1, 4 }, "BoxableCollectionHolder.Boxables"); }
            finally { DisposeAll(items); }
        }
        finally { DisposeAll(cells); }
    }

    public void TestBoxableSettableRackSubscriptRoundTrips()
    {
        var cells = new List<BoxableIntCell> { new(3), new(8), new(13) };
        try
        {
            using var rack = new BoxableSettableRack();
            rack[2] = new List<IBoxable>(cells);
            AssertEqual(3, rack.Count(2), "BoxableSettableRack[2] setter must store every element.");
            var items = rack[2];
            try { AssertValues(items, new[] { 3, 8, 13 }, "BoxableSettableRack[2]"); }
            finally { DisposeAll(items); }
        }
        finally { DisposeAll(cells); }
    }

    public void TestBoxableColliderRenamedBridgeReturnsSwiftValue()
    {
        using var collider = TestLibFunctions.MakeBoxableCollider(9);
        var direct = collider.BoxableColliderValue;
        try { AssertForwardProxy(direct, 9, "BoxableCollider.BoxableColliderValue"); }
        finally { (direct as IDisposable)?.Dispose(); }
        var bridged = ((IBoxableColliderProtocol)collider).BoxableCollider;
        try { AssertForwardProxy(bridged, 9, "IBoxableColliderProtocol.BoxableCollider (renamed bridge)"); }
        finally { (bridged as IDisposable)?.Dispose(); }
    }

    public void TestBoxableColliderListRenamedBridgeReturnsSwiftValues()
    {
        using var list = TestLibFunctions.MakeBoxableColliderList(4);
        AssertEqual(2, list.GetListCount(), "MakeBoxableColliderList(4) holds two elements.");
        var direct = list.BoxableColliderListValue;
        try { AssertValues(direct, new[] { 4, 5 }, "BoxableColliderList.BoxableColliderListValue"); }
        finally { DisposeAll(direct); }
        var bridged = ((IBoxableColliderListProtocol)list).BoxableColliderList;
        try { AssertValues(bridged, new[] { 4, 5 }, "IBoxableColliderListProtocol.BoxableColliderList (renamed bridge)"); }
        finally { DisposeAll(bridged); }
    }

    // ---- PRODUCE: async returns ----

    public async Task TestMakeBoxableAsyncReturnsSwiftValue()
    {
        var b = await WithTimeout(TestLibFunctions.MakeBoxableAsync(5), DefaultAsyncTimeout);
        try { AssertForwardProxy(b, 5, "await MakeBoxableAsync(5)"); }
        finally { (b as IDisposable)?.Dispose(); }
    }

    public async Task TestMakeManyBoxablesAsyncReturnsSwiftValues()
    {
        var list = await WithTimeout(TestLibFunctions.MakeManyBoxablesAsync(5), DefaultAsyncTimeout);
        try { AssertValues(list, new[] { 5, 6 }, "await MakeManyBoxablesAsync(5)"); }
        finally { DisposeAll(list); }
    }

    public async Task TestMakeManyBoxablesAsyncOptionalReturnsSwiftValues()
    {
        var list = await WithTimeout(TestLibFunctions.MakeManyBoxablesAsyncOptionalAsync(5), DefaultAsyncTimeout);
        try { AssertValues(list, new[] { 5 }, "await MakeManyBoxablesAsyncOptional(5)"); }
        finally { DisposeAll(list); }

        var none = await WithTimeout(TestLibFunctions.MakeManyBoxablesAsyncOptionalAsync(-1), DefaultAsyncTimeout);
        AssertNull(none, "await MakeManyBoxablesAsyncOptional(-1) is nil in Swift and must read back null.");
    }

    // ---- PRODUCE: closure arguments (Swift→C# callbacks) ----

    public void TestRunBoxableConsumerCallbackReceivesSwiftValue()
    {
        int? seen = null;
        TestLibFunctions.RunBoxableConsumer(b => seen = b?.GetBoxedValue());
        AssertEqual<int?>(7, seen,
            "RunBoxableConsumer must invoke the C# callback with a usable forward proxy over the Swift value 7.");
    }

    public void TestRunThrowingBoxableConsumerCallbackReceivesSwiftValue()
    {
        int? seen = null;
        Func<IBoxable, Swift.SwiftResult<Swift.SwiftVoid, SwiftError>> cb = b =>
        {
            seen = b?.GetBoxedValue();
            return Swift.SwiftResult<Swift.SwiftVoid, SwiftError>.FromSuccess(Swift.SwiftVoid.Value);
        };
        TestLibFunctions.RunThrowingBoxableConsumer(cb);
        AssertEqual<int?>(15, seen,
            "RunThrowingBoxableConsumer must invoke the C# throwing callback with a usable forward proxy " +
            "over the Swift value 15, and complete without throwing.");
    }

    public void TestRunIndirectBoxableConsumerCallbackReceivesSwiftValue()
    {
        int? seen = null;
        var result = TestLibFunctions.RunIndirectBoxableConsumer(b =>
        {
            seen = b?.GetBoxedValue();
            return seen + 100;
        });
        AssertEqual<int?>(13, seen,
            "RunIndirectBoxableConsumer must invoke the indirect-return callback with a usable forward proxy " +
            "over the Swift value 13.");
        AssertEqual(113, result, "The callback's Int32? result must reach Swift through the indirect-return buffer.");
    }

    public void TestRunBoxableListConsumerCallbackReceivesSwiftValues()
    {
        int[]? seen = null;
        TestLibFunctions.RunBoxableListConsumer(arr =>
        {
            var values = new int[arr.Count];
            for (int i = 0; i < arr.Count; i++)
            {
                // The indexer returns an owned copy of the element: the proxy adopts and releases it.
                using var proxy = new BoxableProxy(arr[i], ownsContainer: true);
                values[i] = proxy.GetBoxedValue();
            }
            seen = values;
        });
        AssertNotNull(seen, "RunBoxableListConsumer must invoke the C# callback.");
        AssertEqual("1,2", string.Join(",", seen!),
            "RunBoxableListConsumer's callback must receive both Swift-vended elements, each readable " +
            "through a forward proxy.");
    }

    // ---- PRODUCE: closure returns (Swift closures as C# delegates) ----

    public void TestGetBoxableProducerReturnsSwiftValue()
    {
        var produce = TestLibFunctions.GetBoxableProducer();
        var b = produce();
        try { AssertForwardProxy(b, 9, "GetBoxableProducer()()"); }
        finally { (b as IDisposable)?.Dispose(); }
    }

    public void TestGetBoxableProducerWithParamReturnsSwiftValue()
    {
        var produce = TestLibFunctions.GetBoxableProducerWithParam();
        using var tag = new BoxableTag(5);
        var b = produce(tag);
        try { AssertForwardProxy(b, 5, "GetBoxableProducerWithParam()(BoxableTag(5))"); }
        finally { (b as IDisposable)?.Dispose(); }
    }

    public void TestGetThrowingBoxableProducerReturnsSwiftValue()
    {
        var produce = TestLibFunctions.GetThrowingBoxableProducer();
        using var result = produce();
        AssertTrue(result.TryGetSuccess(out var b),
            "GetThrowingBoxableProducer's closure does not throw, so the result must be the success case.");
        try { AssertForwardProxy(b, 11, "GetThrowingBoxableProducer()()"); }
        finally { (b as IDisposable)?.Dispose(); }
    }

    // ---- PRODUCE: full-proxy protocols carrying any Boxable ----

    public void TestBoxableVendingProxyMembersReturnSwiftValues()
    {
        var vending = TestLibFunctions.MakeBoxableVending(3);
        var vended = vending.GetVendBoxable();
        var current = vending.CurrentBoxable;
        var many = vending.GetVendManyBoxables();
        var all = vending.AllBoxables;
        try
        {
            AssertForwardProxy(vended, 3, "IBoxableVending.GetVendBoxable()");
            AssertForwardProxy(current, 3, "IBoxableVending.CurrentBoxable");
            AssertValues(many, new[] { 3, 4 }, "IBoxableVending.GetVendManyBoxables()");
            AssertValues(all, new[] { 3 }, "IBoxableVending.AllBoxables");
        }
        finally
        {
            DisposeAll(new object?[] { vended, current });
            DisposeAll(many);
            DisposeAll(all);
            (vending as IDisposable)?.Dispose();
        }
    }

    public void TestBoxableVendingImplMembersReturnSwiftValues()
    {
        using var vending = new BoxableVendingImpl(4);
        var vended = vending.GetVendBoxable();
        var many = vending.GetVendManyBoxables();
        try
        {
            AssertForwardProxy(vended, 4, "BoxableVendingImpl.GetVendBoxable()");
            AssertValues(many, new[] { 4, 5 }, "BoxableVendingImpl.GetVendManyBoxables()");
        }
        finally
        {
            (vended as IDisposable)?.Dispose();
            DisposeAll(many);
        }
    }

    /// <summary>
    /// A Swift-vended <c>any BoxableSink</c>: its getter reads the <c>any Boxable</c> through the sink's
    /// own witness table, which the forward-only <c>Boxable</c> proxy now makes usable. Its setter is a
    /// separate, pre-existing limitation of every Swift-backed protocol proxy (forward setters are only
    /// dispatched to a C# implementation, hence the property's SB0003), so it still refuses.
    /// </summary>
    public void TestMakeBoxableSinkReadsSwiftValue()
    {
        var sink = TestLibFunctions.MakeBoxableSink(3);
        try
        {
#pragma warning disable SB0003 // the getter dispatches; the property-level marker is for the setter
            var initial = sink.Boxable;
            try { AssertForwardProxy(initial, 3, "IBoxableSink.Boxable (Swift-vended sink)"); }
            finally { (initial as IDisposable)?.Dispose(); }

            using var cell = new BoxableIntCell(12);
            AssertThrows<NotSupportedException>(() => sink.Boxable = cell,
                "Setting a property on a Swift-backed protocol proxy is not dispatched (SB0003).");
#pragma warning restore SB0003
        }
        finally { (sink as IDisposable)?.Dispose(); }
    }

    public void TestBoxableSinkImplRoundTripsSwiftValues()
    {
        using var sink = new BoxableSinkImpl(3);
        var initial = sink.Boxable;
        try { AssertForwardProxy(initial, 3, "BoxableSinkImpl.Boxable"); }
        finally { (initial as IDisposable)?.Dispose(); }

        using var cell = new BoxableIntCell(9);
        sink.Boxable = cell;
        AssertEqual(9, sink.GetCurrentValue(), "BoxableSinkImpl.Boxable setter must store the conformer Swift-side.");
        var updated = sink.Boxable;
        try { AssertForwardProxy(updated, 9, "BoxableSinkImpl.Boxable after set"); }
        finally { (updated as IDisposable)?.Dispose(); }
    }

    /// <summary>
    /// A Swift-vended <c>any BoxableSubscriptSink</c> is returned, but subscript dispatch on a
    /// Swift-backed protocol proxy is a separate, pre-existing limitation (SB0003): both accessors refuse.
    /// The concrete <see cref="BoxableSubscriptSinkImpl"/> round-trips below.
    /// </summary>
    public void TestMakeBoxableSubscriptSinkReturnsSwiftVendedExistential()
    {
        var sink = TestLibFunctions.MakeBoxableSubscriptSink(5);
        try
        {
            AssertNotNull(sink, "MakeBoxableSubscriptSink must return the Swift-vended sink.");
            using var cell = new BoxableIntCell(17);
#pragma warning disable SB0003 // deliberately calling the member the generator marked non-dispatchable
            AssertThrows<NotSupportedException>(() => { var _ = sink[0]; },
                "Subscript get on a Swift-backed protocol proxy is not dispatched (SB0003).");
            AssertThrows<NotSupportedException>(() => sink[1] = cell,
                "Subscript set on a Swift-backed protocol proxy is not dispatched (SB0003).");
#pragma warning restore SB0003
        }
        finally { (sink as IDisposable)?.Dispose(); }
    }

    public void TestBoxableSubscriptSinkImplRoundTripsSwiftValues()
    {
        using var sink = new BoxableSubscriptSinkImpl(5);
        var initial = sink[0];
        try { AssertForwardProxy(initial, 5, "BoxableSubscriptSinkImpl[0]"); }
        finally { (initial as IDisposable)?.Dispose(); }

        using var cell = new BoxableIntCell(8);
        sink[2] = cell;
        AssertEqual(8, sink.ValueAt(2), "BoxableSubscriptSinkImpl[2] setter must store the conformer Swift-side.");
        var updated = sink[2];
        try { AssertForwardProxy(updated, 8, "BoxableSubscriptSinkImpl[2] after set"); }
        finally { (updated as IDisposable)?.Dispose(); }
    }

    // ---- CONSUME: Swift-vended conformers round-trip ----

    public void TestAcceptBoxableParameterRoundTrips()
    {
        using var cell = new BoxableIntCell(7);
        AssertEqual(7, TestLibFunctions.AcceptBoxable(cell),
            "AcceptBoxable must box a concrete Swift-type conformer and dispatch boxedValue() to it.");
    }

    /// <summary>
    /// A value Swift vended through the forward proxy goes back in through a consuming parameter: the
    /// proxy carries its Swift container, so it needs no reverse carrier.
    /// </summary>
    public void TestSwiftVendedForwardProxyRoundTripsThroughConsumeParameter()
    {
        var b = TestLibFunctions.MakeBoxable(31);
        try
        {
            AssertEqual(31, TestLibFunctions.AcceptBoxable(b),
                "A Swift-vended forward proxy passed back to AcceptBoxable must reach Swift as the original value.");
            using var parity = new BoxableConsumerParity(b);
            AssertEqual(31, parity.GetStoredValue(), "BoxableConsumerParity(IBoxable) must accept the Swift-vended proxy.");
            AssertEqual(62, parity.Combined(b), "BoxableConsumerParity.Combined must accept the Swift-vended proxy.");
            AssertTrue(BoxableConsumerParity.TryCreateWithOptional(b, out var made),
                "TryCreateWithOptional must accept the Swift-vended proxy (value 31 is non-negative).");
            using (made)
                AssertEqual(31, made.GetStoredValue(), "TryCreateWithOptional must store the Swift-vended value.");
            using var fromFactory = BoxableConsumerParity.Make(b);
            AssertEqual(31, fromFactory.GetStoredValue(), "BoxableConsumerParity.Make must accept the Swift-vended proxy.");
        }
        finally { (b as IDisposable)?.Dispose(); }
    }

    public void TestSumBoxablesArrayElementsRoundTrip()
    {
        var cells = new List<BoxableIntCell> { new(2), new(3), new(5) };
        try { AssertEqual(10, TestLibFunctions.SumBoxables(new List<IBoxable>(cells)), "SumBoxables([2,3,5])"); }
        finally { DisposeAll(cells); }
    }

    public void TestApplyBoxableFactoryClosureReturnRoundTrips()
    {
        AssertEqual(42, TestLibFunctions.ApplyBoxableFactory(() => new BoxableIntCell(42)),
            "ApplyBoxableFactory must marshal the closure's Swift-type conformer back to Swift.");
    }

    public void TestBoxableAcceptingImplConsumeRoundTrips()
    {
        using var accepting = new BoxableAcceptingImpl();
        using var cell = new BoxableIntCell(13);
        AssertEqual(13, accepting.Consume(cell),
            "BoxableAcceptingImpl.Consume must forward the any Boxable argument to Swift.");
    }

    /// <summary>
    /// Calling a method whose parameter is <c>any Boxable</c> on a Swift-backed protocol proxy is a
    /// separate, pre-existing limitation (SB0003), unchanged by the forward-only proxy.
    /// </summary>
    public void TestMakeBoxableAcceptingReturnsSwiftVendedExistential()
    {
        var accepting = TestLibFunctions.MakeBoxableAccepting();
        try
        {
            AssertNotNull(accepting, "MakeBoxableAccepting must return the Swift-vended conformer.");
            using var cell = new BoxableIntCell(21);
#pragma warning disable SB0003 // deliberately calling the member the generator marked non-dispatchable
            AssertThrows<NotSupportedException>(() => { var _ = accepting.Consume(cell); },
                "Consume on a Swift-backed protocol proxy is not dispatched (SB0003).");
#pragma warning restore SB0003
        }
        finally { (accepting as IDisposable)?.Dispose(); }
    }

    // ---- CONSUME: a C#-authored conformer fails fast ----

    /// <summary>
    /// A C#-authored <see cref="IBoxable"/> has no reverse carrier. Each consuming member keeps its wrap
    /// fallback, so the attempt fails fast with the forward-only proxy's clear NotSupportedException
    /// rather than silently passing nothing. The method-shaped members also carry SB0008 at compile time;
    /// property and subscript setters cannot carry an attribute, so this runtime failure (plus a
    /// binding-report row) is their only signal — an accepted limitation pinned here.
    /// A closure RETURNING a C#-authored conformer (<c>ApplyBoxableFactory(() =&gt; managed)</c>) is not
    /// exercised: the refusal happens inside a non-throwing Swift callback, which has no error channel
    /// and fail-fasts the process by design. Its compile-time SB0008 is asserted instead.
    /// </summary>
    public void TestManagedConformerFailsFastOnEveryConsumeChannel()
    {
        var managed = new ManagedBoxable();
        AssertThrows<NotSupportedException>(() => TestLibFunctions.AcceptBoxable(managed),
            "AcceptBoxable(C# conformer) must fail fast: Boxable is forward-only.");
        AssertThrows<NotSupportedException>(() => TestLibFunctions.SumBoxables(new IBoxable[] { managed }),
            "SumBoxables([C# conformer]) must fail fast per element.");

        using var holder = new BoxableHolder();
        AssertThrows<NotSupportedException>(() => holder.Boxable = managed,
            "BoxableHolder.Boxable = C# conformer must fail fast (a setter cannot carry SB0008).");
        AssertEqual(0, holder.GetCurrentValue(), "A refused setter must leave the Swift-side value unchanged.");

        using var rack = new BoxableSettableRack();
        AssertThrows<NotSupportedException>(() => rack[0] = new IBoxable[] { managed },
            "BoxableSettableRack[0] = [C# conformer] must fail fast (a subscript setter cannot carry SB0008).");
        AssertEqual(0, rack.Count(0), "A refused subscript setter must leave the Swift-side value unchanged.");
    }

    /// <summary>The consuming free functions carry the warning-level consume-degrade marker.</summary>
    public void TestConsumeDegradeMarkerOnConsumingFunctions()
    {
        foreach (var name in new[] { nameof(TestLibFunctions.AcceptBoxable), nameof(TestLibFunctions.SumBoxables), nameof(TestLibFunctions.ApplyBoxableFactory) })
        {
            var method = typeof(TestLibFunctions).GetMethod(name, BindingFlags.Public | BindingFlags.Static);
            AssertNotNull(method, $"{name} must be emitted.");
            var obs = method!.GetCustomAttribute<ObsoleteAttribute>();
            AssertNotNull(obs, $"{name} consumes any Boxable, whose proxy is forward-only: it must carry SB0008.");
            AssertEqual("SB0008", obs!.DiagnosticId, $"{name} marker must be the consume-degrade diagnostic.");
            AssertFalse(obs.IsError, $"{name} marker must be warning-level: Swift-vended conformers still round-trip.");
        }
    }
}
