// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using Swift.Runtime;

namespace RuntimeTestsApp.Closures;

/// <summary>
/// Async closures carried by initializers, and the Bool and Objective-C class arguments the
/// async closure bridge carries. Every initializer here stores its closure and runs it later from
/// an async method, after the constructor wrapper has returned, so each test also proves the
/// stored adapter kept its C# context alive.
/// </summary>
public class AsyncClosureConstructorTests : TestBase
{
    public AsyncClosureConstructorTests(TestResults results) : base(results) { }

    public async Task TestClassInitStoresAClosureThatTakesABool()
    {
        var seen = new List<(int, bool)>();
        using var host = new AsyncClosureConstructorHost(new[] { 1, 2, 3 }, async (weight, negate) =>
        {
            await Task.Yield();
            lock (seen) seen.Add((weight, negate));
            return negate ? -weight * 10 : weight * 10;
        });

        AssertEqual(60, await WithTimeout(host.RunAsync(false), DefaultAsyncTimeout),
            "Stored closure sums weight * 10");
        AssertEqual(-60, await WithTimeout(host.RunAsync(true), DefaultAsyncTimeout),
            "The Bool argument arrives as true");
        AssertEqual(6, seen.Count, "The closure ran once per weight per run");
        AssertTrue(seen.Take(3).All(s => !s.Item2) && seen.Skip(3).All(s => s.Item2),
            "Each call saw the Bool it was given");
    }

    public async Task TestClassInitClosureErrorReachesTheCaller()
    {
        using var host = new AsyncClosureConstructorHost(new[] { 4 }, async (weight, negate) =>
        {
            await Task.Yield();
            throw new InvalidOperationException($"ctor-boom-{weight}");
        });

        try
        {
            await WithTimeout(host.RunAsync(false), DefaultAsyncTimeout);
            throw new AssertionException("Expected SwiftException but no exception was thrown");
        }
        catch (SwiftException ex)
        {
            AssertTrue(ex.Message.Contains("ctor-boom-4"), $"Error message carried through, got: {ex.Message}");
        }
    }

    public async Task TestStructInitStoresANonThrowingClosure()
    {
        using var value = new AsyncClosureConstructorValue(20, async x =>
        {
            await Task.Yield();
            return x + 1;
        });

        AssertEqual(20, value.Seed, "Seed stored");
        AssertEqual(21, await WithTimeout(value.RunNextAsync(), DefaultAsyncTimeout), "First run");
        AssertEqual(21, await WithTimeout(value.RunNextAsync(), DefaultAsyncTimeout),
            "The stored closure runs again after its first completion");
    }

    public async Task TestObjCClassArgumentIsReadThroughTheObjCReader()
    {
        var host = new AsyncClosureObjCArgumentHost();
        var result = await WithTimeout(host.RenderAsync("probe-label", async probe =>
        {
            await Task.Yield();
            return probe.Label.Length * 100 + (probe.Label == "probe-label" ? 1 : 0);
        }), DefaultAsyncTimeout);
        AssertEqual(1101, result, "The closure read the probe Swift made");
    }

    public async Task TestBaselineInitHostsStoreAndRunTheirProviders()
    {
        using var throwingStruct = new BaselineAsyncThrowingClosureStructInit(1, async () =>
        {
            await Task.Yield();
            return "struct-throwing";
        });
        using var nonThrowingStruct = new BaselineAsyncNonThrowingClosureStructInit(2, () => Task.FromResult(22));
        using var throwingClass = new BaselineAsyncThrowingClosureClassInit(3, () => Task.FromResult("class-throwing"));
        using var nonThrowingClass = new BaselineAsyncNonThrowingClosureClassInit(4, async () =>
        {
            await Task.Yield();
            return 44;
        });

        AssertEqual(1, throwingStruct.Tag, "Tag stored");
        AssertEqual(4, nonThrowingClass.Tag, "Tag stored");
        AssertEqual("struct-throwing", await WithTimeout(throwingStruct.RunAsync(), DefaultAsyncTimeout), "Struct, throwing");
        AssertEqual(22, await WithTimeout(nonThrowingStruct.RunAsync(), DefaultAsyncTimeout), "Struct, non-throwing");
        AssertEqual("class-throwing", await WithTimeout(throwingClass.RunAsync(), DefaultAsyncTimeout), "Class, throwing");
        AssertEqual(44, await WithTimeout(nonThrowingClass.RunAsync(), DefaultAsyncTimeout), "Class, non-throwing");
    }

    public async Task TestAsyncInitializerAwaitsItsClosure()
    {
        using var host = await WithTimeout(AsyncClosureAsyncInitHost.CreateAsync(async () =>
        {
            await Task.Yield();
            return 41;
        }), DefaultAsyncTimeout);
        AssertEqual(41, host.Value, "The initializer stored what its closure returned");
    }

    /// <summary>
    /// Constructs and drops many hosts whose closures never run, then runs a fresh one. A context
    /// freed too early, or freed twice when Swift releases an unused adapter, would crash or
    /// misroute here.
    /// </summary>
    public async Task TestUnrunClosuresAreReleasedWithTheirHost()
    {
        for (int i = 0; i < 32; i++)
        {
            int local = i;
            using var dropped = new AsyncClosureConstructorValue(local, x => Task.FromResult(x * 2));
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();

        using var live = new AsyncClosureConstructorValue(7, x => Task.FromResult(x * 3));
        AssertEqual(21, await WithTimeout(live.RunNextAsync(), DefaultAsyncTimeout), "Fresh host still runs");
    }
}
