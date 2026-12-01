// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Async;

/// <summary>
/// Sister fixture to <see cref="AsyncNonFrozenStructArrayParamTests"/> and
/// <see cref="Marshalling.SetParameterDefaultTests"/> SetMembershipCountAsync
/// — locks down the third <see cref="System.IDisposable"/> serialization
/// container (<c>SwiftDictionary&lt;K,V&gt;</c>) on the async hand-off path.
/// Without the deferred-dispose hand-off the SwiftDictionary's
/// <c>using var</c> would dispose the buffer the moment the foreground
/// wrapper returns <c>tcs.Task</c>.
/// </summary>
public class AsyncNonFrozenStructDictionaryParamTests : TestBase
{
    public AsyncNonFrozenStructDictionaryParamTests(TestResults results) : base(results) { }

    public async Task TestCountPointsWithMagnitudeAsyncManyEntries()
    {
        var empty = await WithTimeout(
            Functions.CountPointsWithMagnitudeAsync(new Dictionary<string, NonFrozenPoint>(), threshold: 1.0),
            DefaultAsyncTimeout);
        AssertEqual((nint)0, empty, "CountPointsWithMagnitudeAsync on an empty dictionary");

        var small = new Dictionary<string, NonFrozenPoint>
        {
            ["origin"] = new NonFrozenPoint(0.0, 0.0),
            ["near"] = new NonFrozenPoint(3.0, 4.0),
            ["far"] = new NonFrozenPoint(6.0, 8.0),
            ["very-far"] = new NonFrozenPoint(30.0, 40.0),
        };
        var smallCount = await WithTimeout(
            Functions.CountPointsWithMagnitudeAsync(small, threshold: 5.0),
            DefaultAsyncTimeout);
        AssertEqual((nint)3, smallCount, "CountPointsWithMagnitudeAsync on four entries includes magnitude 5");

        // A larger payload widens the window for detecting a buffer released before Swift resumes.
        var points = new Dictionary<string, NonFrozenPoint>();
        for (int i = 0; i < 64; i++)
        {
            points[$"k{i}"] = new NonFrozenPoint(i, i);
        }
        // The magnitude is sqrt(2) * i, so indices 10 through 63 reach the threshold.
        var count = await WithTimeout(
            Functions.CountPointsWithMagnitudeAsync(points, threshold: 14.14),
            DefaultAsyncTimeout);
        AssertEqual((nint)54, count, "CountPointsWithMagnitudeAsync on 64 entries at threshold 14.14");
    }
}
