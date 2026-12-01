// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Properties;

/// <summary>
/// Tests Optional property getters/setters through different generator code paths.
/// Exercises both the IsDecomposedOptionalType and GetCdeclParamMapping branches
/// in PropertyWrapperEmitter.EmitSetterWrapper/EmitGetterWrapper.
///
/// Coverage gaps addressed:
/// - Non-decomposed Optional&lt;Double&gt; setter (PropertyWrapperEmitter:471-496)
/// - Decomposed Optional&lt;ComplexEnum&gt; setter (PropertyWrapperEmitter:461-469)
/// - Optional&lt;Class&gt; property (IsDecomposedOptionalType:250 → false)
/// - Optional&lt;BlittablePrimitive&gt; tag-byte fixup (PropertyWrapperEmitter:349-372)
/// - Static Optional setter (PropertyWrapperEmitter:564)
/// </summary>
public class OptionalPropertyPathTests : TestBase
{
    public OptionalPropertyPathTests(TestResults results) : base(results) { }

    #region CacheConfig — Non-decomposed Optional<Double> (GetCdeclParamMapping path)

    public void TestCacheConfigOptionalTtlLifecycle()
    {
        var present = new CacheConfig(ttl: 60.0, maxSize: 100);
        AssertEqual(100, present.MaxSize, "CacheConfig some constructor: MaxSize");
        AssertEqual((double?)60.0, present.Ttl, "CacheConfig some constructor: Ttl");
        present.Ttl = null;
        AssertFalse(present.Ttl.HasValue, "CacheConfig clear from some: Ttl");

        var absent = new CacheConfig(ttl: null, maxSize: 100);
        AssertFalse(absent.Ttl.HasValue, "CacheConfig nil constructor: Ttl");
        AssertApproxEqual(300.0, absent.GetEffectiveTtl(), message: "CacheConfig nil constructor: Swift default");
        absent.Ttl = 120.0;
        AssertEqual((double?)120.0, absent.Ttl, "CacheConfig some setter: Ttl");
        AssertApproxEqual(120.0, absent.GetEffectiveTtl(), message: "CacheConfig some setter: Swift reads assigned TTL");
    }

    #endregion

    #region ShapeHolder — Decomposed Optional<ComplexEnum> (IsDecomposedOptionalType path)

    public void TestShapeHolderOptionalEnumLifecycle()
    {
        using var circle = Shape.Circle(radius: 5.0);
        var present = new ShapeHolder(shape: circle);
        using var initialShape = present.CurrentShape;
        AssertNotNull(initialShape, "ShapeHolder some constructor: CurrentShape");
        AssertTrue(present.GetDescribeShape().Contains("Circle"), "ShapeHolder some constructor: Swift sees Circle");

        var absent = new ShapeHolder(shape: null);
        AssertNull(absent.CurrentShape, "ShapeHolder nil constructor: CurrentShape");
        using var rect = Shape.Rectangle(width: 3.0, height: 4.0);
        absent.CurrentShape = rect;
        using var assignedShape = absent.CurrentShape;
        AssertNotNull(assignedShape, "ShapeHolder some setter: CurrentShape");
        AssertTrue(absent.GetDescribeShape().Contains("Rectangle"), "ShapeHolder some setter: Swift sees Rectangle");
    }

    #endregion

    #region NodeWithParent — Optional<Class> Property

    public void TestNodeOptionalClassParentLifecycle()
    {
        using var animal = new Animal(name: "Rex", sound: "Woof");
        var withParent = new NodeWithParent(label: "child", parent: animal);
        AssertEqual("Rex", withParent.GetParentName(), "Node some constructor: Swift parent name");
        using (var parent = withParent.Parent)
            AssertNotNull(parent, "Node some constructor: Parent");
        withParent.Parent = null;
        AssertNull(withParent.Parent, "Node nil setter: Parent");

        var withoutParent = new NodeWithParent(label: "orphan", parent: null);
        AssertEqual("none", withoutParent.GetParentName(), "Node nil constructor: Swift parent name");
        AssertNull(withoutParent.Parent, "Node nil constructor: Parent");
        withoutParent.Parent = animal;
        using var readBack = withoutParent.Parent;
        AssertNotNull(readBack, "Node some setter: Parent");
        AssertEqual("Rex", readBack!.Name, "Node some setter: Name survives round trip");
        AssertEqual("Woof", readBack.Sound, "Node some setter: Sound survives round trip");
    }

    #endregion

    #region TaggedCounter — Optional<Int32> on Frozen Struct (tag-byte fixup)

    public void TestTaggedCounterSomeAndNil()
    {
        // TaggedCounterGetterWithValue
        {
            var counter = new TaggedCounter(count: 42, name: "hits");
            var count = counter.Count;
            AssertTrue(count.HasValue, "TaggedCounter some: Count has a value");
            AssertEqual(42, count!.Value, "TaggedCounter some: Count value");
        }

        // TaggedCounterGetterNil
        {
            var counter = new TaggedCounter(count: null, name: "empty");
            var count = counter.Count;
            AssertFalse(count.HasValue, "TaggedCounter nil: Count is null");
        }
    }

    #endregion

    #region GlobalSettings — Static Optional Property

    public void TestStaticOptionalTimeoutLifecycle()
    {
        var original = GlobalSettings.DefaultTimeout;
        try
        {
            GlobalSettings.DefaultTimeout = 60.0;
            AssertEqual((double?)60.0, GlobalSettings.DefaultTimeout, "GlobalSettings some setter: DefaultTimeout");
            GlobalSettings.DefaultTimeout = null;
            AssertFalse(GlobalSettings.DefaultTimeout.HasValue, "GlobalSettings clear: DefaultTimeout");
            AssertApproxEqual(30.0, GlobalSettings.GetEffectiveTimeout(), message: "GlobalSettings clear: Swift default");
        }
        finally
        {
            GlobalSettings.DefaultTimeout = original;
        }
    }

    #endregion
}
