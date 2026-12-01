// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Swift;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// <see cref="SwiftPullAsyncStream{TElement}"/> against a scripted Swift side: the open, step,
/// cancel, unregister and release calls are recorded, and the step's callbacks are invoked the way
/// the generated Swift step task invokes them.
/// </summary>
[Collection("SwiftPullAsyncStream")]
public class SwiftPullAsyncStreamTests
{
    private sealed class ScriptedSwift
    {
        public readonly List<string> Calls = new();
        public readonly List<(long Key, long Context)> Steps = new();
        public readonly IntPtr Box = new(0x1000);
        public Action<long>? OnStep;
        public int StepCount;

        public SwiftPullAsyncStream<int> Stream() => new(
            () => { Calls.Add("open"); return Box; },
            (box, key, context) =>
            {
                Assert.Equal(Box, box);
                lock (Steps)
                {
                    Calls.Add("next");
                    Steps.Add((key, context));
                }
                Interlocked.Increment(ref StepCount);
                OnStep?.Invoke(context);
            },
            key => Calls.Add($"cancel:{key}"),
            key => Calls.Add($"unregister:{key}"),
            box => Calls.Add($"release:{box}"));
    }

    private static void DeliverInt(long context, int value)
    {
        var handle = GCHandle.Alloc(value, GCHandleType.Pinned);
        try
        {
            SwiftPullAsyncStream<int>.DeliverElement(context, handle.AddrOfPinnedObject());
        }
        finally
        {
            handle.Free();
        }
    }

    private static unsafe void End(long context)
    {
        var end = SwiftPullAsyncStream.EndCallback;
        end(context);
    }

    private static unsafe void Fail(long context, string message)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(message + "\0");
        var error = SwiftPullAsyncStream.ErrorCallback;
        fixed (byte* p = bytes)
            error(context, p);
    }

    [Fact]
    public void CreatingAndEnumeratorCreation_CallNothing()
    {
        var swift = new ScriptedSwift();
        var stream = swift.Stream();
        var enumerator = stream.GetAsyncEnumerator();
        Assert.Empty(swift.Calls);
        _ = enumerator;
    }

    [Fact]
    public async Task EachMoveNext_RunsOneStep_AndTheSequenceEndsOnTheEndCallback()
    {
        var swift = new ScriptedSwift();
        int steps = SwiftPullAsyncStream.LiveStepCount;
        int next = 0;
        swift.OnStep = context =>
        {
            if (++next <= 2)
                DeliverInt(context, next * 10);
            else
                End(context);
        };

        var seen = new List<int>();
        await foreach (var value in swift.Stream())
            seen.Add(value);

        Assert.Equal(new[] { 10, 20 }, seen);
        Assert.Equal(new[] { "open", "next", "next", "next", $"release:{swift.Box}" }, swift.Calls);
        Assert.Equal(steps, SwiftPullAsyncStream.LiveStepCount);
    }

    [Fact]
    public async Task EachEnumeration_OpensItsOwnIterator()
    {
        var swift = new ScriptedSwift { OnStep = End };
        var stream = swift.Stream();
        await foreach (var _ in stream) { }
        await foreach (var _ in stream) { }
        Assert.Equal(2, swift.Calls.FindAll(c => c == "open").Count);
        Assert.Equal(2, swift.Calls.FindAll(c => c.StartsWith("release:")).Count);
    }

    [Fact]
    public async Task ErrorCallback_FaultsTheStep_WithTheSwiftMessage()
    {
        var swift = new ScriptedSwift { OnStep = context => Fail(context, "producer failed") };
        int steps = SwiftPullAsyncStream.LiveStepCount;
        var enumerator = swift.Stream().GetAsyncEnumerator();

        var ex = await Assert.ThrowsAsync<SwiftRuntimeException>(async () => await enumerator.MoveNextAsync());
        Assert.Contains("producer failed", ex.Message);
        Assert.False(await enumerator.MoveNextAsync());
        Assert.Single(swift.Calls, c => c == "next");
        await enumerator.DisposeAsync();
        Assert.Equal(steps, SwiftPullAsyncStream.LiveStepCount);
    }

    [Fact]
    public async Task CancellingAPendingStep_CancelsItsSwiftTask_AndReclaimsTheRegistryEntry()
    {
        var swift = new ScriptedSwift();
        int steps = SwiftPullAsyncStream.LiveStepCount;
        using var cts = new CancellationTokenSource();
        var enumerator = swift.Stream().GetAsyncEnumerator(cts.Token);

        var pending = enumerator.MoveNextAsync().AsTask();
        Assert.False(pending.IsCompleted);
        var (key, context) = Assert.Single(swift.Steps);

        cts.Cancel();
        Assert.Contains($"cancel:{key}", swift.Calls);
        // The cancelled Swift step ends the sequence and still runs its one callback.
        End(context);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Contains($"unregister:{key}", swift.Calls);
        Assert.False(await enumerator.MoveNextAsync());
        await enumerator.DisposeAsync();
        Assert.Equal(steps, SwiftPullAsyncStream.LiveStepCount);
    }

    [Fact]
    public async Task AStepThatThrowsBeforeReachingSwift_FreesItsHandle()
    {
        int steps = SwiftPullAsyncStream.LiveStepCount;
        int releases = 0;
        var stream = new SwiftPullAsyncStream<int>(
            () => new IntPtr(0x2000),
            (_, _, _) => throw new InvalidOperationException("no step"),
            _ => { },
            _ => { },
            _ => releases++);
        var enumerator = stream.GetAsyncEnumerator();

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await enumerator.MoveNextAsync());
        Assert.Equal(steps, SwiftPullAsyncStream.LiveStepCount);
        Assert.False(await enumerator.MoveNextAsync());
        await enumerator.DisposeAsync();
        await enumerator.DisposeAsync();
        Assert.Equal(1, releases);
    }

    [Fact]
    public async Task DisposingWithoutEnumerating_ReleasesNothing()
    {
        var swift = new ScriptedSwift();
        var enumerator = swift.Stream().GetAsyncEnumerator();
        await enumerator.DisposeAsync();
        Assert.Empty(swift.Calls);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await enumerator.MoveNextAsync());
    }

    [Fact]
    public async Task AnAlreadyCancelledToken_StartsNothing()
    {
        var swift = new ScriptedSwift();
        var enumerator = swift.Stream().GetAsyncEnumerator(new CancellationToken(canceled: true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
        Assert.Empty(swift.Calls);
    }

    [Fact]
    public async Task TwoEnumeratorsOfOneRead_TakeTheirStepsOneAtATime()
    {
        // A stored stream hands both enumerators the same Swift sequence, and Swift traps when two
        // tasks wait in next() on it at once.
        var swift = new ScriptedSwift();
        var stream = swift.Stream();
        var first = stream.GetAsyncEnumerator();
        var second = stream.GetAsyncEnumerator();

        var firstStep = first.MoveNextAsync().AsTask();
        var secondStep = second.MoveNextAsync().AsTask();
        var (_, firstContext) = Assert.Single(swift.Steps);
        Assert.False(secondStep.IsCompleted);

        DeliverInt(firstContext, 1);
        Assert.True(await firstStep);
        Assert.Equal(1, first.Current);

        var secondContext = await WaitForStep(swift, 2);
        DeliverInt(secondContext, 2);
        Assert.True(await secondStep);
        Assert.Equal(2, second.Current);

        await first.DisposeAsync();
        await second.DisposeAsync();
    }

    [Fact]
    public async Task AnEnumeratorDisposedWhileItWaitsForAnotherStep_StartsNothing()
    {
        var swift = new ScriptedSwift();
        var stream = swift.Stream();
        var first = stream.GetAsyncEnumerator();
        var second = stream.GetAsyncEnumerator();

        var firstStep = first.MoveNextAsync().AsTask();
        var secondStep = second.MoveNextAsync().AsTask();
        await second.DisposeAsync();
        var (_, context) = Assert.Single(swift.Steps);

        // The disposed enumerator stops waiting at once, not when the other step settles.
        Assert.False(await secondStep.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(firstStep.IsCompleted);
        End(context);
        Assert.False(await firstStep);
        Assert.Single(swift.Steps);
        Assert.Single(swift.Calls, c => c == "open");
        await first.DisposeAsync();
    }

    [Fact]
    public async Task DisposingDuringAPendingStep_CancelsItsSwiftTask_AndReclaimsTheRegistryEntry()
    {
        var swift = new ScriptedSwift();
        int steps = SwiftPullAsyncStream.LiveStepCount;
        var enumerator = swift.Stream().GetAsyncEnumerator();

        var pending = enumerator.MoveNextAsync().AsTask();
        var (key, context) = Assert.Single(swift.Steps);

        await enumerator.DisposeAsync();
        Assert.Contains($"cancel:{key}", swift.Calls);
        Assert.Contains($"release:{swift.Box}", swift.Calls);
        Assert.DoesNotContain($"unregister:{key}", swift.Calls);

        // The cancelled Swift step ends its sequence and still runs its one callback.
        End(context);
        Assert.False(await pending);
        Assert.Contains($"unregister:{key}", swift.Calls);
        Assert.Equal(steps, SwiftPullAsyncStream.LiveStepCount);
    }

    [Fact]
    public async Task DisposingAfterTheStepSettled_CancelsNothing()
    {
        var swift = new ScriptedSwift { OnStep = context => DeliverInt(context, 7) };
        var enumerator = swift.Stream().GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        await enumerator.DisposeAsync();
        Assert.DoesNotContain(swift.Calls, c => c.StartsWith("cancel:") || c.StartsWith("unregister:"));
    }

    [Fact]
    public async Task DisposingWhileTheIteratorOpens_StartsNoStep_AndReleasesTheIterator()
    {
        using var opening = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var calls = new List<string>();
        var stream = new SwiftPullAsyncStream<int>(
            () => { opening.Set(); proceed.Wait(); lock (calls) calls.Add("open"); return new IntPtr(0x3000); },
            (_, _, _) => { lock (calls) calls.Add("next"); },
            key => { lock (calls) calls.Add("cancel"); },
            key => { lock (calls) calls.Add("unregister"); },
            box => { lock (calls) calls.Add($"release:{box}"); });
        var enumerator = stream.GetAsyncEnumerator();

        var move = Task.Run(async () => await enumerator.MoveNextAsync());
        Assert.True(opening.Wait(TimeSpan.FromSeconds(10)));
        await enumerator.DisposeAsync();
        proceed.Set();

        Assert.False(await move.WaitAsync(TimeSpan.FromSeconds(10)));
        lock (calls)
            Assert.Equal(new[] { "open", $"release:{new IntPtr(0x3000)}" }, calls);
    }

    [Fact]
    public async Task DisposeCancelsAPendingStepWithoutHoldingItsLock()
    {
        // Cancelling a Swift task runs the sequence's cancellation handlers synchronously. One that
        // waits on another thread which disposes the same enumerator must not deadlock.
        IAsyncEnumerator<int>? enumerator = null;
        bool reentered = false;
        long context = 0;
        var stream = new SwiftPullAsyncStream<int>(
            () => new IntPtr(0x4000),
            (_, _, c) => context = c,
            key => reentered = Task.Run(async () => await enumerator!.DisposeAsync()).Wait(TimeSpan.FromSeconds(10)),
            key => { },
            box => { });
        enumerator = stream.GetAsyncEnumerator();
        var pending = enumerator.MoveNextAsync().AsTask();

        await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(reentered);
        End(context);
        Assert.False(await pending);
    }

    private static async Task<long> WaitForStep(ScriptedSwift swift, int count)
    {
        for (int i = 0; i < 500 && Volatile.Read(ref swift.StepCount) < count; i++)
            await Task.Delay(10);
        lock (swift.Steps)
        {
            Assert.Equal(count, swift.Steps.Count);
            return swift.Steps[count - 1].Context;
        }
    }
}
