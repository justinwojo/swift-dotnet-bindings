// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Collections;

/// <summary>
/// Exercises managed construction and Swift returns of <c>SwiftClosedRange&lt;Bound&gt;</c>,
/// including the optional tag and optional array elements. The returned bounds cover four
/// closed types, including a string bound whose payload uses value-witness copy and destroy.
/// </summary>
public class ClosedRangeTests : TestBase
{
    public ClosedRangeTests(TestResults results) : base(results) { }

    public void TestClosedRangeIntLowerBoundReadBySwift()
    {
        using var range = new SwiftClosedRange<nint>((nint)5, (nint)15);
        AssertEqual((nint)5, TestLibFunctions.ClosedRangeLowerInt(range), "Swift reads the lower bound of 5...15");
        AssertEqual((nint)15, TestLibFunctions.ClosedRangeUpperInt(range), "Swift reads the upper bound of 5...15");
        AssertEqual((nint)11, TestLibFunctions.ClosedRangeCountInt(range), "Swift counts 11 values in 5...15");
        AssertEqual((nint)110, TestLibFunctions.ClosedRangeSumInt(range), "Swift sums all values in 5...15 to 110");
        AssertTrue(TestLibFunctions.ClosedRangeContainsInt(range, (nint)10), "5...15 contains the midpoint 10");
        AssertTrue(TestLibFunctions.ClosedRangeContainsInt(range, (nint)5), "5...15 includes its lower endpoint");
        AssertTrue(TestLibFunctions.ClosedRangeContainsInt(range, (nint)15), "5...15 includes its upper endpoint");
        AssertFalse(TestLibFunctions.ClosedRangeContainsInt(range, (nint)4), "5...15 excludes 4 below the lower endpoint");
        AssertFalse(TestLibFunctions.ClosedRangeContainsInt(range, (nint)16), "5...15 excludes 16 above the upper endpoint");
    }

    public void TestClosedRangeIntReturnedFromSwift()
    {
        {
            using var range = TestLibFunctions.MakeClosedRangeInt(lower: (nint)100, upper: (nint)200);
            AssertEqual((nint)100, range.LowerBound, "Swift-built ClosedRange<nint>.LowerBound");
            AssertEqual((nint)200, range.UpperBound, "Swift-built ClosedRange<nint>.UpperBound");
        }

        {
            using var range = TestLibFunctions.MakeClosedRangeInt64(lower: -1_000_000L, upper: 1_000_000L);
            AssertEqual(-1_000_000L, range.LowerBound, "Swift-built ClosedRange<Int64>.LowerBound");
            AssertEqual(1_000_000L, range.UpperBound, "Swift-built ClosedRange<Int64>.UpperBound");
        }

        {
            using var range = TestLibFunctions.MakeClosedRangeDouble(lower: 1.5, upper: 9.75);
            AssertEqual(1.5, range.LowerBound, "Swift-built ClosedRange<Double>.LowerBound");
            AssertEqual(9.75, range.UpperBound, "Swift-built ClosedRange<Double>.UpperBound");
        }

        {
            // Each bound is copied out of the range's stride-offset payload.
            using var alpha = new SwiftString("alpha");
            using var omega = new SwiftString("omega");
            using var range = TestLibFunctions.MakeClosedRangeString(lower: alpha, upper: omega);
            using var lower = range.LowerBound;
            using var upper = range.UpperBound;
            AssertEqual("alpha", lower.ToString(), "Swift-built ClosedRange<String>.LowerBound");
            AssertEqual("omega", upper.ToString(), "Swift-built ClosedRange<String>.UpperBound");
        }
    }

    public void TestClosedRangeIntRoundTripShifted()
    {
        // Build managed-side, pass to Swift, Swift returns a new range with both
        // endpoints shifted by +5. Exercises the full bidirectional cycle in one call:
        // marshal-in (C# wrapper → Swift ClosedRange), Swift-side read of both bounds,
        // Swift-side construct, marshal-out (Swift ClosedRange → C# wrapper).
        using var input = new SwiftClosedRange<nint>((nint)10, (nint)20);
        using var shifted = TestLibFunctions.ShiftedClosedRangeInt(input, delta: (nint)5);
        AssertEqual((nint)15, shifted.LowerBound, "Round-tripped + shifted ClosedRange<nint>.LowerBound");
        AssertEqual((nint)25, shifted.UpperBound, "Round-tripped + shifted ClosedRange<nint>.UpperBound");
    }

    public void TestOptionalClosedRangeFloatSomeLowerBound()
    {
        // The optional packs a handle-backed range into its metadata-driven payload and tag.
        using var range = new SwiftClosedRange<float>(2.5f, 8.0f);
        AssertEqual(2.5f, TestLibFunctions.OptionalClosedRangeLowerFloat(range), "Swift reads lower bound of Some(2.5...8)");
        AssertEqual(5.5f, TestLibFunctions.OptionalClosedRangeSpanFloat(range), "Swift reads span of Some(2.5...8)");

        AssertEqual(-1f, TestLibFunctions.OptionalClosedRangeLowerFloat(null), "Swift returns the nil sentinel for None");
        AssertTrue(TestLibFunctions.OptionalClosedRangeIsNilFloat(null), "Swift recognizes None as nil");

        using var zero = new SwiftClosedRange<float>(0.0f, 0.0f);
        AssertFalse(TestLibFunctions.OptionalClosedRangeIsNilFloat(zero), "Swift distinguishes Some(0...0) from nil");
    }

    public void TestOptionalClosedRangeFloatReturnedSome()
    {
        using var range = TestLibFunctions.MakeOptionalClosedRangeFloat(lower: 1.25f, upper: 4.75f, shouldReturn: true);
        AssertTrue(range != null, "Swift-returned Optional<ClosedRange<float>> is Some");
        AssertEqual(1.25f, range!.LowerBound, "Returned Some(ClosedRange<float>).LowerBound");
        AssertEqual(4.75f, range.UpperBound, "Returned Some(ClosedRange<float>).UpperBound");

        var none = TestLibFunctions.MakeOptionalClosedRangeFloat(lower: 1.25f, upper: 4.75f, shouldReturn: false);
        AssertTrue(none == null, "Swift-returned Optional<ClosedRange<float>> is None");
    }

    public void TestOptionalClosedRangeFloatArraySpanSum()
    {
        // Each array element uses the same handle-backed Optional<ClosedRange<Float>> projection.
        using var first = new SwiftClosedRange<float>(1.0f, 3.0f);
        using var second = new SwiftClosedRange<float>(0.0f, 5.0f);
        var mixed = new SwiftClosedRange<float>?[] { first, null, second, null };
        AssertEqual(7.0f, TestLibFunctions.SumOptionalClosedRangeSpansFloat(mixed), "Mixed array spans total 2 + 5");
        AssertEqual((nint)2, TestLibFunctions.CountNilClosedRangesFloat(mixed), "Mixed array has two nil elements");

        using var r1 = new SwiftClosedRange<float>(0.0f, 1.0f);
        using var r2 = new SwiftClosedRange<float>(1.0f, 4.0f);
        var allSome = new SwiftClosedRange<float>?[] { r1, r2 };
        AssertEqual(4.0f, TestLibFunctions.SumOptionalClosedRangeSpansFloat(allSome), "All-Some array spans total 1 + 3");
        AssertEqual((nint)0, TestLibFunctions.CountNilClosedRangesFloat(allSome), "All-Some array has zero nil elements");
    }
}
