// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Async;

/// <summary>
/// Async methods taking <c>Array&lt;TStruct&gt;</c> (where <c>TStruct</c> is
/// a non-frozen Swift struct, surfaced in C# as a SafeHandle-backed
/// reference type) must hold the <c>SwiftArray</c> serialization buffer
/// alive across the foreground-frame suspension — the Swift continuation
/// reads its payload after the C# foreground frame has unwound.
/// </summary>
public class AsyncNonFrozenStructArrayParamTests : TestBase
{
    public AsyncNonFrozenStructArrayParamTests(TestResults results) : base(results) { }

    public async Task TestSumPointMagnitudesAsyncManyPoints()
    {
        var empty = await WithTimeout(
            Functions.SumPointMagnitudesAsync(Array.Empty<NonFrozenPoint>()),
            DefaultAsyncTimeout);
        AssertEqual(0.0, empty, "SumPointMagnitudesAsync on an empty array");

        var small = new[]
        {
            new NonFrozenPoint(3.0, 4.0),
            new NonFrozenPoint(0.0, 0.0),
            new NonFrozenPoint(6.0, 8.0),
        };
        var smallSum = await WithTimeout(Functions.SumPointMagnitudesAsync(small), DefaultAsyncTimeout);
        AssertEqual(15.0, smallSum, "SumPointMagnitudesAsync on three points with magnitudes 5, 0 and 10");

        // A larger payload widens the window for detecting a buffer released before Swift resumes.
        var points = new NonFrozenPoint[64];
        var expected = 0.0;
        for (int i = 0; i < points.Length; i++)
        {
            points[i] = new NonFrozenPoint(i, i);
            expected += points[i].GetDistanceFromOrigin();
        }
        var sum = await WithTimeout(Functions.SumPointMagnitudesAsync(points), DefaultAsyncTimeout);
        AssertTrue(Math.Abs(sum - expected) < 0.001,
            $"SumPointMagnitudesAsync on 64 points should give {expected}, got {sum}");
    }

    public async Task TestScalePointsAsyncRoundTrip()
    {
        var points = new[]
        {
            new NonFrozenPoint(1.0, 2.0),
            new NonFrozenPoint(3.0, 4.0),
            new NonFrozenPoint(5.0, 6.0),
        };
        var scaled = await WithTimeout(
            Functions.ScalePointsAsync(points, 2.5),
            DefaultAsyncTimeout);
        AssertEqual(3, scaled.Count, "Scaled array length");
        AssertEqual(2.5, scaled[0].X, "scaled[0].x");
        AssertEqual(5.0, scaled[0].Y, "scaled[0].y");
        AssertEqual(7.5, scaled[1].X, "scaled[1].x");
        AssertEqual(10.0, scaled[1].Y, "scaled[1].y");
        AssertEqual(12.5, scaled[2].X, "scaled[2].x");
        AssertEqual(15.0, scaled[2].Y, "scaled[2].y");
        TestLogger.Info($"ScalePointsAsync round-trip [{scaled.Count}]");
    }
}
