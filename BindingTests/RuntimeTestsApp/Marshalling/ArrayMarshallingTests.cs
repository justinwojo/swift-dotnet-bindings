// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Tests for SwiftArray marshalling: create, index, iterate, empty, round-trip, class arrays.
/// Array parameters accept IEnumerable&lt;T&gt;, returns are IReadOnlyList&lt;T&gt;.
/// </summary>
public class ArrayMarshallingTests : TestBase
{
    public ArrayMarshallingTests(TestResults results) : base(results) { }

    public void TestArrayParameterCount()
    {
        var many = new[] { 1, 2, 3, 4, 5 };
        AssertEqual(5, TestLibFunctions.ArrayCount(many), "ArrayCount(multiple elements)");
        AssertEqual(15, TestLibFunctions.SumArray(many), "SumArray(multiple elements)");

        var one = new[] { 99 };
        AssertEqual(1, TestLibFunctions.ArrayCount(one), "ArrayCount(single element)");
        AssertEqual(99, TestLibFunctions.SumArray(one), "SumArray(single element)");
        AssertFalse(TestLibFunctions.IsEmptyArray(one), "IsEmptyArray(single element)");

        var empty = Array.Empty<int>();
        AssertEqual(0, TestLibFunctions.ArrayCount(empty), "ArrayCount(empty)");
        AssertTrue(TestLibFunctions.IsEmptyArray(empty), "IsEmptyArray(empty)");
    }

    public void TestArrayReturn()
    {
        var result = TestLibFunctions.CreateIntArray(4, 7);
        AssertEqual(4, result.Count, "CreateIntArray(4, 7): count");
        for (int i = 0; i < result.Count; i++)
            AssertEqual(7, result[i], $"CreateIntArray(4, 7): element {i}");
    }

    public void TestFilterPositive()
    {
        var reversed = TestLibFunctions.ReverseIntArray(new[] { 1, 2, 3 });
        AssertEqual(3, reversed.Count, "Reversed count");
        AssertEqual(3, reversed[0], "Reversed[0]");
        AssertEqual(2, reversed[1], "Reversed[1]");
        AssertEqual(1, reversed[2], "Reversed[2]");

        var filtered = TestLibFunctions.FilterPositive(new[] { -2, -1, 0, 1, 2, 3 });
        AssertEqual(3, filtered.Count, "FilterPositive(mixed signs): count");
        AssertEqual(1, filtered[0], "FilterPositive(mixed signs): element 0");
        AssertEqual(2, filtered[1], "FilterPositive(mixed signs): element 1");
        AssertEqual(3, filtered[2], "FilterPositive(mixed signs): element 2");

        var empty = TestLibFunctions.FilterPositive(new[] { -3, -2, -1 });
        AssertEqual(0, empty.Count, "FilterPositive(all negative): empty result");
    }

    public void TestCreateStringArray()
    {
        var result = TestLibFunctions.CreateStringArray("hello", "world");
        AssertEqual(2, result.Count, "String array count");
        AssertEqual("hello", result[0].ToString(), "String array[0]");
        AssertEqual("world", result[1].ToString(), "String array[1]");
        TestLogger.Info("CreateStringArray passed");
    }

    public void TestArrayOfClasses()
    {
        var cat = TestLibFunctions.CreateAnimal("Cat", "Meow");
        var dog = TestLibFunctions.CreateAnimal("Dog", "Woof");
        var descriptions = TestLibFunctions.DescribeAnimals(new[] { cat, dog });
        AssertEqual(2, descriptions.Count, "Descriptions count");
        AssertTrue(descriptions[0].ToString().Contains("Cat"), "First is Cat");
        AssertTrue(descriptions[1].ToString().Contains("Dog"), "Second is Dog");
        TestLogger.Info("DescribeAnimals passed");
    }

    #region IEnumerable<NonFrozenStruct> sync round-trip
    // Regression coverage for IEnumerable<NonFrozenStruct> raw-IntPtr packing defect A.
    // Pre-fix the generator emitted SwiftArray<IntPtr>.FromEnumerable(seq.Select(e =>
    // e.Payload.DangerousGetHandle())), which packed 1-word handles where Swift expected
    // contiguous Array<NonFrozenPoint> payload bytes — guaranteed wrong-bytes reads on
    // every call. Post-fix the projection emits SwiftArray<NonFrozenPoint>.FromEnumerable(seq)
    // and ISwiftObject.MarshalToSwift copies struct payloads by value via VWT.
    // The same flip applies to dictionary/set/optional containers of NonFrozenStruct
    // elements; the array shape is the canonical regression carrier.

    public void TestSumPointMagnitudesPayloadByValue()
    {
        AssertEqual(0.0, TestLibFunctions.SumPointMagnitudes(Array.Empty<NonFrozenPoint>()),
            "SumPointMagnitudes(empty): zero");

        // Each point's distance-from-origin must equal sqrt(x² + y²) — pre-fix this
        // produced garbage because Swift dereferenced uninitialized payload bytes.
        var points = new[]
        {
            new NonFrozenPoint(3.0, 4.0),    // |p| = 5
            new NonFrozenPoint(0.0, 0.0),    // |p| = 0
            new NonFrozenPoint(6.0, 8.0),    // |p| = 10
        };
        var sum = TestLibFunctions.SumPointMagnitudes(points);
        AssertEqual(15.0, sum, "Sum of point magnitudes = 5 + 0 + 10");
        TestLogger.Info($"SumPointMagnitudes([(3,4),(0,0),(6,8)]) = {sum}");
    }

    public void TestScalePointsRoundTrip()
    {
        // Round-trip: SwiftArray<NonFrozenPoint> as parameter AND return.
        var points = new[]
        {
            new NonFrozenPoint(1.0, 2.0),
            new NonFrozenPoint(-3.0, 4.5),
        };
        var scaled = TestLibFunctions.ScalePoints(points, 2.0);
        AssertEqual(2, scaled.Count, "Scaled count = 2");
        AssertEqual(2.0, scaled[0].X, "scaled[0].X = 2.0");
        AssertEqual(4.0, scaled[0].Y, "scaled[0].Y = 4.0");
        AssertEqual(-6.0, scaled[1].X, "scaled[1].X = -6.0");
        AssertEqual(9.0, scaled[1].Y, "scaled[1].Y = 9.0");
        TestLogger.Info("ScalePoints round-trip preserved per-element values");
    }

    #endregion

    public void TestTeamRosterCreation()
    {
        using var dog = new Animal("Rex", "Bark");
        using var cat = new Animal("Kitty", "Meow");
        using var bird = new Animal("Birdy", "Tweet");
        using var roster = new TeamRoster(new[] { dog, cat, bird });
        AssertNotNull(roster, "TeamRoster(three animals): result");
        AssertEqual(3, roster.GetSize(), "TeamRoster(three animals): Swift size");

        var members = roster.Members;
        AssertEqual(3, members.Count, "TeamRoster.Members: projected count");
        AssertEqual("Rex", members[0].Name.ToString(), "TeamRoster.Members: first name");
        AssertEqual("Kitty", members[1].Name.ToString(), "TeamRoster.Members: second name");
        AssertEqual("Birdy", members[2].Name.ToString(), "TeamRoster.Members: third name");
    }
}
