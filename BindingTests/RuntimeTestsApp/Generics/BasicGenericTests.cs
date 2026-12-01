// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Tests for generic types and protocol conformance types.
/// Class name "BasicGenericTests" sorts alphabetically before "EnumMarshallingTests"
/// (the Mono JIT crash point that kills the process).
/// </summary>
public class BasicGenericTests : TestBase
{
    public BasicGenericTests(TestResults results) : base(results) { }

    #region BoundIntPair (Frozen Struct) Tests

    public void TestBoundIntPairCreation()
    {
        foreach (var (first, second, sum) in new[] { (10, 20, 30), (3, 7, 10), (0, 0, 0), (-5, 15, 10) })
        {
            var pair = new BoundIntPair(first: first, second: second);
            AssertEqual(first, pair.First, $"BoundIntPair({first}, {second}).First");
            AssertEqual(second, pair.Second, $"BoundIntPair({first}, {second}).Second");
            AssertEqual(sum, pair.Sum(), $"BoundIntPair({first}, {second}).Sum()");
        }
    }

    #endregion

    #region SummableInt32 (Frozen Struct + Protocol Conformance) Tests

    public void TestSummableInt32Creation()
    {
        var fortyTwo = new SummableInt32(value: 42);
        AssertEqual(42, fortyTwo.Value, "SummableInt32(42).Value");

        var ten = new SummableInt32(value: 10);
        var twenty = new SummableInt32(value: 20);
        AssertEqual(30, ten.Add(twenty).Value, "SummableInt32(10).Add(20).Value");

        var seven = new SummableInt32(value: 7);
        var zero = new SummableInt32(value: 0);
        AssertEqual(7, seven.Add(zero).Value, "SummableInt32(7).Add(0).Value");

        var one = new SummableInt32(value: 1);
        var two = new SummableInt32(value: 2);
        var three = new SummableInt32(value: 3);
        AssertEqual(6, one.Add(two).Add(three).Value, "SummableInt32(1).Add(2).Add(3).Value");
    }

    #endregion

    #region MutableItem (Non-Frozen Struct, Protocol Conformance) Tests

    public void TestMutableItemCreation()
    {
        var item = new MutableItem(value: 100);
        AssertEqual(100, item.Value, "MutableItem(100).Value before SetValue");
        AssertEqual(100, item.GetValue(), "MutableItem(100).GetValue() before SetValue");
        item.SetValue(42);
        AssertEqual(42, item.GetValue(), "MutableItem.GetValue() after SetValue(42)");

        var zero = new MutableItem(value: 0);
        AssertEqual(0, zero.Value, "MutableItem(0).Value before setting the property");
        zero.Value = 99;
        AssertEqual(99, zero.Value, "MutableItem.Value after setting the property to 99");
    }

    public void TestMutableItemDispose()
    {
        var item = new MutableItem(value: 5);
        item.Dispose();
        AssertThrows<ObjectDisposedException>(() => { _ = item.Value; },
            "Disposed MutableItem throws on access");
    }

    #endregion

    #region BoundStringPair (Non-Frozen Struct, String Methods) Tests

    public void TestBoundStringPairCreation()
    {
        foreach (var (first, second, joined) in new[] { ("hello", "world", "hello world"), ("", "", " ") })
        {
            var pair = new BoundStringPair(first: first, second: second);
            AssertEqual(joined, pair.GetJoined(), $"BoundStringPair(\"{first}\", \"{second}\").GetJoined()");
        }
    }

    #endregion

    #region SimpleItem (Non-Frozen Struct, Protocol Conformance with Strings) Tests

    public void TestSimpleItemDescribe()
    {
        var item = new SimpleItem(id: "test-1", label: "Widget");
        // Describe() returns idiomatic string (method, not property)
        var desc = item.GetDescribe();
        AssertTrue(desc.Contains("test-1"), "Description contains id");
        AssertTrue(desc.Contains("Widget"), "Description contains label");
        TestLogger.Info($"SimpleItem(\"test-1\", \"Widget\").GetDescribe() = \"{desc}\"");
    }

    #endregion

    #region DisplayItem (Non-Frozen Struct, Protocol Inheritance) Tests

    public void TestDisplayItemDescribe()
    {
        var item = new DisplayItem(text: "Hello");
        AssertEqual("Describe: Hello", item.GetDescribe(), "DisplayItem(\"Hello\").GetDescribe()");
        AssertEqual("Display: Hello", item.GetDisplay(), "DisplayItem(\"Hello\").GetDisplay()");
    }

    #endregion

    #region IntContainer (Non-Frozen Struct with Associated Type) Tests

    public void TestIntContainerCreation()
    {
        var container = new IntContainer(items: new int[] { 100, 200, 30 });
        AssertEqual(3, container.Count, "IntContainer([100, 200, 30]).Count");
        AssertEqual(100, container.Element(index: 0), "IntContainer([100, 200, 30]).Element(0)");
        AssertEqual(200, container.Element(index: 1), "IntContainer([100, 200, 30]).Element(1)");

        var empty = new IntContainer(items: Array.Empty<int>());
        AssertEqual(0, empty.Count, "Empty IntContainer.Count");
    }

    #endregion

    #region Unbound Generic Instantiation Tests
    // Generic types use TypeMetadata resolution via SwiftObjectHelper<T>.GetTypeMetadata().
    // Class/struct allocating inits pass specialized metatype (e.g., GenericClass<T>.self).

    public void TestWrapperCreation()
    {
        var inner = new SummableInt32(value: 42);
        var wrapper = new Wrapper<SummableInt32>(wrapped: inner);
        AssertEqual(42, wrapper.Wrapped.Value, "Wrapper<SummableInt32>(42).Wrapped.Value");
        AssertEqual(42, wrapper.Unwrap().Value, "Wrapper<SummableInt32>(42).Unwrap().Value");
    }

    public void TestGenericPairCreation()
    {
        var a = new SummableInt32(value: 10);
        var b = new SummableInt32(value: 20);
        var pair = new GenericPair<SummableInt32, SummableInt32>(first: a, second: b);
        AssertEqual(10, pair.First.Value, "GenericPair.First.Value");
        AssertEqual(20, pair.Second.Value, "GenericPair.Second.Value");
        TestLogger.Info($"GenericPair(10, 20) = ({pair.First.Value}, {pair.Second.Value})");
    }

    public void TestGenericPairMixedTypes()
    {
        var s = new SummableInt32(value: 5);
        var p = new BoundIntPair(first: 1, second: 2);
        var pair = new GenericPair<SummableInt32, BoundIntPair>(first: s, second: p);
        AssertEqual(5, pair.First.Value, "GenericPair mixed First.Value");
        AssertEqual(3, pair.Second.Sum(), "GenericPair mixed Second.Sum()");
    }


    public void TestGenericClassCreation()
    {
        var instance = new GenericClass<SummableInt32>(value: new SummableInt32(value: 33));
        AssertEqual(33, instance.Value.Value, "GenericClass<SummableInt32>(33).Value.Value");
        AssertEqual(33, instance.Get().Value, "GenericClass<SummableInt32>(33).Get().Value");
        instance.Value = new SummableInt32(value: 100);
        AssertEqual(100, instance.Value.Value, "GenericClass<SummableInt32>.Value.Value after assignment to 100");
    }

    #endregion

    #region Generic Free Function Tests
    // Generic free functions pass per-param TypeMetadata directly via CallConvSwift.
    // GetConstrained, SumTwo, GetDescribeConstrained deferred —
    // proxy types (SummableProxy, etc.) satisfy constraints but require
    // wrapper library bundled in RuntimeTestsApp (same blocker as proxy dispatch).

    public void TestGetIdentity()
    {
        foreach (int value in new[] { 42, -100 })
        {
            var original = new SummableInt32(value: value);
            var result = TestLibFunctions.Identity(original);
            AssertEqual(value, result.Value, $"Identity(SummableInt32({value})).Value");
        }
    }

    public void TestGetPairSameType()
    {
        var a = new SummableInt32(value: 10);
        var b = new SummableInt32(value: 20);
#pragma warning disable CS0618 // [Obsolete] — CallConvSwift fallback for method-level generics
        var pair = TestLibFunctions.Pair(a, b);
#pragma warning restore CS0618
        AssertEqual(10, pair.Item1.Value, "GetPair Item1.Value");
        AssertEqual(20, pair.Item2.Value, "GetPair Item2.Value");
        TestLogger.Info($"GetPair(10, 20) = ({pair.Item1.Value}, {pair.Item2.Value})");
    }

    public void TestGetPairHeterogeneousStructs()
    {
        var a = new SummableInt32(value: 7);
        var b = new SimpleItem("id-99", "hello");
#pragma warning disable CS0618
        var pair = TestLibFunctions.Pair(a, b);
#pragma warning restore CS0618
        AssertEqual(7, pair.Item1.Value, "GetPair heterogeneous Item1.Value");
        AssertEqual("id-99", pair.Item2.Id.ToString(), "GetPair heterogeneous Item2.Id");
        AssertEqual("hello", pair.Item2.Label.ToString(), "GetPair heterogeneous Item2.Label");
    }

    public void TestGetPairTwoClasses()
    {
        var coord = new CoordinateRef(x: 3, y: 4);
        var label = new LabelRef(text: "origin");
#pragma warning disable CS0618
        var pair = TestLibFunctions.Pair(coord, label);
#pragma warning restore CS0618
        AssertEqual(3, pair.Item1.X, "GetPair class Item1.X");
        AssertEqual(4, pair.Item1.Y, "GetPair class Item1.Y");
        AssertEqual("origin", pair.Item2.Text.ToString(), "GetPair class Item2.Text");
    }

    #endregion

    #region Generic Constructor with PWT (ConstrainedBox)

    public void TestConstrainedBoxCreation()
    {
        var item = new SimpleItem("id1", "hello");
        var box = new ConstrainedBox<SimpleItem>(item);
        AssertNotNull(box, "ConstrainedBox<SimpleItem> created for id1");
        AssertTrue(box.GetDescription().Contains("hello"), "ConstrainedBox<SimpleItem>(id1) description contains hello");
    }

    #endregion

    #region Generic Class Implementing Protocol (GenericNamedBox)

    public void TestGenericNamedBoxCreation()
    {
        var item = new SummableInt32(value: 10);
        var box = new GenericNamedBox<SummableInt32>(value: item, name: "hello");
        AssertNotNull(box, "GenericNamedBox<SummableInt32>(10, hello) created");
        AssertEqual("hello", box.Name, "GenericNamedBox<SummableInt32>(10, hello).Name");
    }

    #endregion

    #region Q2: Generic Class Inheriting Non-Generic Class (TypedEntity)

    public void TestBaseEntityCreation()
    {
        var entity = new BaseEntity(entityId: 42);
        AssertEqual(42, entity.GetEntityId(), "BaseEntity(42).GetEntityId()");
        AssertEqual(42, entity.EntityId, "BaseEntity(42).EntityId");
    }

    public void TestBaseEntityDispose()
    {
        var entity = new BaseEntity(entityId: 5);
        entity.Dispose();
        AssertThrows<ObjectDisposedException>(() => { _ = entity.GetEntityId(); },
            "Disposed BaseEntity throws on access");
    }

    public void TestTypedEntityCreation()
    {
        var item = new SummableInt32(value: 99);
        var entity = new TypedEntity<SummableInt32>(entityId: 5, content: item);
        AssertNotNull(entity, "TypedEntity created");
        AssertEqual(5, entity.GetEntityId(), "Inherited GetEntityId()");
        TestLogger.Info("TypedEntity creation + inherited method passed");
    }

    #endregion

    #region Constrained-generic type-metadata accessor (PWT) coverage
    // Guards the constrained-generic metadata witness-table accessor fix.
    // The type-level metadata accessor for a constrained-generic type must pass
    // a witness-table pointer for each conformance, in declaration-grouped /
    // lex-sorted order. Before the fix the C# call site only passed type
    // metadata, leaving uninitialized register state where Swift's
    // __swift_instantiateGenericMetadata expected a PWT — on arm64e that
    // produced a PAC trap inside MetadataCacheKey::operator==.
    //
    // The simplest valid test is to invoke the metadata accessor itself via
    // SwiftObjectHelper<T>.GetTypeMetadata() and assert a non-zero handle and
    // non-zero size are returned. Both prove that:
    //   1. The PInvoke signature now declares the PWT parameter, and
    //   2. The runtime call to __swift_instantiateGenericMetadata received a
    //      valid (non-uninitialized) witness-table pointer.
    //
    // Constrained generic *class* coverage is already provided by the existing
    // ConstrainedBox<T> test (TestConstrainedBoxCreation). Its constructor SBW
    // wrapper calls PInvoke_getMetadata with the PWT, which would fail closed if
    // the fix were missing. The tests below add equivalent coverage for the
    // *enum* and *non-frozen struct* code paths.

    public void TestConstrainedDescribableEnumMetadata()
    {
        // Exercises EnumHandler.cs's metadata-accessor PInvoke and the eager
        // _payloadSize field initializer for a constrained generic enum
        // (DescribableBox<T> where T: Describable). Calling GetTypeMetadata()
        // hits the PInvoke_getMetadata call site that must now include the
        // Describable PWT arg.
        var metadata = SwiftObjectHelper<DescribableBox<SimpleItem>>.GetTypeMetadata();
        AssertTrue(metadata.Handle != IntPtr.Zero, "DescribableBox<SimpleItem> metadata handle is non-zero");
        AssertTrue(metadata.Size > 0, "DescribableBox<SimpleItem> metadata size is non-zero");
        TestLogger.Info($"DescribableBox<SimpleItem> metadata: handle=0x{metadata.Handle:X}, size={metadata.Size}");
    }

    public void TestConstrainedDescribableHolderMetadata()
    {
        // Exercises NonFrozenStructHandler.cs's metadata-accessor PInvoke and
        // the eager _payloadSize field initializer for a constrained generic
        // non-frozen struct (DescribableHolder<T> where T: Describable). This
        // is the precise code path that originally PAC-trapped on
        // NativeAOT/arm64e before the PWT arg was threaded through.
        var metadata = SwiftObjectHelper<DescribableHolder<SimpleItem>>.GetTypeMetadata();
        AssertTrue(metadata.Handle != IntPtr.Zero, "DescribableHolder<SimpleItem> metadata handle is non-zero");
        AssertTrue(metadata.Size > 0, "DescribableHolder<SimpleItem> metadata size is non-zero");
        TestLogger.Info($"DescribableHolder<SimpleItem> metadata: handle=0x{metadata.Handle:X}, size={metadata.Size}");
    }

    #endregion

    #region Bug #2 Regression — Constrained Extension Conflict Skip
    // ConstrainedExtensionWitness<Marker> has two `where Marker == Concrete`
    // extensions, both declaring `var markerLabel: String`. Pre-fix, the C#
    // emit produced duplicate `MarkerLabel` properties on the merged class and
    // failed compilation with CS0102/CS0111.
    //
    // The fix detects multi-specialization conflicts in
    // MemberEmissionValidator.CanEmitProperty (and the symmetric check in
    // MemberValidationPipeline.ValidatePropertyEmission) and skips ALL
    // conflicting copies. We do not pick a "winner" because each specialization
    // has its own per-monomorphization mangled accessor symbol — keeping one
    // would make `<DedupMarkerBeta>.MarkerLabel` silently dispatch to the
    // alpha specialization's symbol, returning wrong data. C# generics cannot
    // discriminate between closed instantiations at the dispatch site, so the
    // only correct behavior is to drop the property entirely.
    //
    // The structural assertion is that this test compiles (no CS0102/CS0111)
    // and that the unconstrained `Value` property still round-trips. We also
    // assert via reflection that `MarkerLabel` is NOT a public property on
    // either specialization — the constrained-extension members must be
    // genuinely absent, not silently emitted as a stub.

    public void TestConstrainedExtensionConflict_TypeCompilesAndUnconstrainedAccessorWorks()
    {
        var alpha = new ConstrainedExtensionWitness<DedupMarkerAlpha>(value: 7);
        AssertEqual(7, alpha.Value, "Alpha specialization stored value");

        var beta = new ConstrainedExtensionWitness<DedupMarkerBeta>(value: 11);
        AssertEqual(11, beta.Value, "Beta specialization stored value");

        TestLogger.Info(
            "ConstrainedExtensionWitness compiled cleanly across both specializations and Value round-trips.");
    }

    public void TestConstrainedExtensionConflict_MarkerLabelIsNotEmittedAsProperty()
    {
        // The constrained-extension `markerLabel` is emitted as extension methods,
        // NOT as a property on the generic class. Verify via reflection that the
        // property is absent from both closed-generic types (the extension method
        // is a static method on a separate class, not a member of the type itself).
        var alphaType = typeof(ConstrainedExtensionWitness<DedupMarkerAlpha>);
        var betaType = typeof(ConstrainedExtensionWitness<DedupMarkerBeta>);

        var alphaMarker = alphaType.GetProperty(
            "MarkerLabel",
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Static);
        var betaMarker = betaType.GetProperty(
            "MarkerLabel",
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Static);

        AssertTrue(alphaMarker is null,
            "MarkerLabel must NOT be emitted as a property on ConstrainedExtensionWitness<DedupMarkerAlpha>.");
        AssertTrue(betaMarker is null,
            "MarkerLabel must NOT be emitted as a property on ConstrainedExtensionWitness<DedupMarkerBeta>.");

        TestLogger.Info("ConstrainedExtensionWitness.MarkerLabel correctly absent as property on both specializations.");
    }

    public void TestConstrainedExtensionSpecialization_AlphaExtensionMethod()
    {
        // Verify the constrained-extension property is accessible via the extension method
        // on the closed generic type ConstrainedExtensionWitness<DedupMarkerAlpha>.
        var alpha = new ConstrainedExtensionWitness<DedupMarkerAlpha>(value: 42);

        // The extension method GetMarkerLabel() should return "alpha"
        var label = alpha.GetMarkerLabel();
        AssertEqual("alpha", label, "Alpha specialization markerLabel via extension method");

        TestLogger.Info($"ConstrainedExtensionWitness<DedupMarkerAlpha>.GetMarkerLabel() = {label}");
    }

    public void TestConstrainedExtensionSpecialization_BetaExtensionMethod()
    {
        // Verify the beta specialization returns "beta"
        var beta = new ConstrainedExtensionWitness<DedupMarkerBeta>(value: 99);

        var label = beta.GetMarkerLabel();
        AssertEqual("beta", label, "Beta specialization markerLabel via extension method");

        TestLogger.Info($"ConstrainedExtensionWitness<DedupMarkerBeta>.GetMarkerLabel() = {label}");
    }

    #endregion

    #region IndexedSeries<T> (Collection-with-Metadata Projection) Tests

    public void TestIndexedSeriesCount()
    {
        using var series = Functions.MakeIndexedSeriesString();
        AssertEqual(4, series.Count, "IndexedSeries<String> factory result Count");
        AssertEqual("alpha", series[0].ToString(), "IndexedSeries<String> factory result [0]");
        AssertEqual("beta", series[1].ToString(), "IndexedSeries<String> factory result [1]");
        AssertEqual("gamma", series[2].ToString(), "IndexedSeries<String> factory result [2]");
        AssertEqual("delta", series[3].ToString(), "IndexedSeries<String> factory result [3]");
        AssertEqual("four-strings", series.Metadata, "IndexedSeries<String> factory result Metadata");

        global::System.Collections.Generic.IReadOnlyList<Swift.SwiftString> asList = series;
        AssertEqual(4, asList.Count, "Factory result IReadOnlyList<SwiftString>.Count");
        AssertEqual("alpha", asList[0].ToString(), "Factory result IReadOnlyList<SwiftString>[0]");

        var seen = new List<string>();
        foreach (var element in series)
            seen.Add(element.ToString());
        AssertEqual(4, seen.Count, "IndexedSeries<String> factory result enumeration count");
        AssertEqual("alpha", seen[0], "IndexedSeries<String> factory result enumeration [0]");
        AssertEqual("beta", seen[1], "IndexedSeries<String> factory result enumeration [1]");
        AssertEqual("gamma", seen[2], "IndexedSeries<String> factory result enumeration [2]");
        AssertEqual("delta", seen[3], "IndexedSeries<String> factory result enumeration [3]");
    }

    public void TestIndexedSeries_DirectCtor_RoundTripsItemsAndMetadata()
    {
        using var a = new Swift.SwiftString("first");
        using var b = new Swift.SwiftString("second");
        using var c = new Swift.SwiftString("third");
        using var series = new IndexedSeries<Swift.SwiftString>(
            items: new[] { a, b, c },
            metadata: "direct-ctor");

        AssertEqual(3, series.Count, "direct ctor: Count");
        AssertEqual("first", series[0].ToString(), "direct ctor: [0]");
        AssertEqual("second", series[1].ToString(), "direct ctor: [1]");
        AssertEqual("third", series[2].ToString(), "direct ctor: [2]");
        AssertEqual("direct-ctor", series.Metadata, "direct ctor: Metadata");
    }

    #endregion
}
