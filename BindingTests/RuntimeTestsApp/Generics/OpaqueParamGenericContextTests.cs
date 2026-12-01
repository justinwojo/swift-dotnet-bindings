// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Members whose <c>some P</c> parameter sits inside a generic signature (a generic type's
/// extension, or beside the method's own generic parameters), and a member whose where-clause pins
/// an associated type to a tuple. The generator used to drop each at ingestion: the opaque
/// parameter made the canonical and sugared generic signatures disagree in length, and the tuple's
/// comma split the where-clause. Each test calls the member and checks Swift's answer, so the
/// opaque parameter's conformer and the pinned tuple both reach the Swift body.
/// </summary>
public class OpaqueParamGenericContextTests : TestBase
{
    public OpaqueParamGenericContextTests(TestResults results) : base(results) { }

    public void TestOpaqueParameterInGenericExtension()
    {
        using var unit = new OpaqueWeight(weight: 1);
        using var scale = new OpaqueScale<OpaqueWeight>(unit: unit);
        using var item = new OpaqueWeight(weight: 7);

        AssertEqual(7, scale.Weigh(item), "weigh(_: some OpaqueWeighable) reads the conformer's weight");
    }

    public void TestOpaqueParameterInArray()
    {
        using var unit = new OpaqueWeight(weight: 1);
        using var scale = new OpaqueScale<OpaqueWeight>(unit: unit);
        using var five = new OpaqueWeight(weight: 5);
        using var seven = new OpaqueWeight(weight: 7);

        AssertEqual(12, scale.WeighAll(new[] { five, seven }),
            "weighAll(_: [some OpaqueWeighable]) sums every element's weight");
    }

    public void TestOpaqueParameterInOptional()
    {
        using var unit = new OpaqueWeight(weight: 1);
        using var scale = new OpaqueScale<OpaqueWeight>(unit: unit);
        using var nine = new OpaqueWeight(weight: 9);

        AssertEqual(9, scale.WeighIfPresent(nine), "weighIfPresent(_: (some OpaqueWeighable)?) reads a present value");
        AssertEqual(-1, scale.WeighIfPresent<OpaqueWeight>(null), "weighIfPresent(_:) sees nil as absent");
    }

    public void TestOpaqueParameterBesideExplicitMethodGeneric()
    {
        using var unit = new OpaqueWeight(weight: 1);
        using var scale = new OpaqueScale<OpaqueWeight>(unit: unit);
        using var three = new OpaqueWeight(weight: 3);
        using var four = new OpaqueWeight(weight: 4);

        // other * 100 + item: a swapped argument order reads 403.
        AssertEqual(304, scale.WeighPair(three, four),
            "weighPair(_:_:) passes the explicit generic and the opaque parameter in order");
    }

    public void TestOpaqueParameterBesideExplicitFunctionGeneric()
    {
        using var reference = new OpaqueWeight(weight: 10);
        using var item = new OpaqueWeight(weight: 4);

        AssertEqual(6, TestLibFunctions.OpaqueWeighDifference(reference, item),
            "opaqueWeighDifference(_:_:) passes the explicit generic and the opaque parameter in order");
    }

    public void TestTupleWhereClause()
    {
        using var reader = new TuplePinnedReader();
        using var source = new TuplePairedSource(first: 3, second: 4);

        AssertEqual(7, reader.Sum(source),
            "sum(_:) where S.Pair == (Int32, Int32) reads both tuple elements of the conformer's pair");
    }
}
