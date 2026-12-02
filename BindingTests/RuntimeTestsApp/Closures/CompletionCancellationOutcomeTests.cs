// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using TaskStatus = System.Threading.Tasks.TaskStatus;

namespace RuntimeTestsApp.Closures;

/// <summary>
/// The Task overload generated for a Swift completion-handler method settles from what the
/// completion handler delivers. The Swift method returns nothing that could cancel it, so once it
/// has been called the token cannot reach Swift: a value delivered after the token fired completes
/// the Task, and only a token cancelled before the call yields a Canceled Task (without calling
/// Swift). <see cref="CompletionCancellationProbe"/> parks every completion
/// handler, and each test delivers the outcome itself after cancelling, so "token fired, then Swift
/// called back" is fixed by the test rather than by timing.
/// </summary>
public class CompletionCancellationOutcomeTests : TestBase
{
    public CompletionCancellationOutcomeTests(TestResults results) : base(results) { }

    private static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(10);

    // Long enough for a wrongly-registered cancellation callback to have settled the Task.
    private static readonly TimeSpan AfterCancelGrace = TimeSpan.FromMilliseconds(100);

    public async Task TestValueDeliveredAfterCancel_TaskCompletesWithValue()
    {
        using var probe = new CompletionCancellationProbe();
        using var cts = new CancellationTokenSource();

        var task = probe.LoadValueAsync(cts.Token);
        AssertEqual(1, probe.Started, "the Swift method was called and parked its completion handler");
        cts.Cancel();
        await Task.Delay(AfterCancelGrace);
        AssertFalse(task.IsCompleted,
            $"the token cannot reach Swift, so it must not settle the Task (was {task.Status})");

        probe.DeliverValue(70);
        await SettleAsync(task);
        AssertEqual(TaskStatus.RanToCompletion, task.Status,
            "Swift delivered a value after the token fired, so the Task completes with it");
        AssertEqual(70, task.Result, "the delivered value reaches the caller");
        AssertEqual(1, probe.Callbacks, "the completion handler ran exactly once");
    }

    public async Task TestTrackedValueDeliveredAfterCancel_IsDeliveredAndReleased()
    {
        LifetimeTracker.Reset();
        using (var probe = new CompletionCancellationProbe())
        using (var cts = new CancellationTokenSource())
        {
            var task = probe.LoadTrackedAsync(cts.Token);
            cts.Cancel();
            await Task.Delay(AfterCancelGrace);
            AssertFalse(task.IsCompleted, $"the token does not settle the Task (was {task.Status})");

            probe.DeliverTracked(33);
            await SettleAsync(task);
            AssertEqual(TaskStatus.RanToCompletion, task.Status,
                "the class result delivered after the token fired completes the Task");
            using var result = task.Result;
            AssertEqual(33, result.Tag, "the late class result round-trips");
        }
        LifetimeTracker.AssertNoLeaks("a class result delivered after cancellation reaches the caller and is released exactly once");
    }

    public async Task TestPreCancelledToken_NeverCallsSwift()
    {
        using var probe = new CompletionCancellationProbe();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var task = probe.LoadValueAsync(cts.Token);
        AssertTrue(task.IsCanceled, $"an already-cancelled token returns a Canceled Task (was {task.Status})");
        AssertEqual(0, probe.Started, "the Swift method was never called, so nothing ran behind the Canceled Task");
        AssertFalse(probe.HasPendingValue, "no completion handler was parked");
        try
        {
            _ = await task;
            AssertTrue(false, "awaiting a canceled Task throws");
        }
        catch (OperationCanceledException ex)
        {
            AssertEqual(cts.Token, ex.CancellationToken, "the cancellation carries the caller's token");
        }
    }

    public async Task TestNoTokenAndUnfiredToken_Unchanged()
    {
        using var probe = new CompletionCancellationProbe();
        using var cts = new CancellationTokenSource();

        var withToken = probe.LoadValueAsync(cts.Token);
        probe.DeliverValue(9);
        AssertEqual(9, await WithTimeout(withToken, DefaultAsyncTimeout), "a token that never fires leaves the call unchanged");

        var withoutToken = probe.LoadValueAsync();
        probe.DeliverValue(4);
        AssertEqual(4, await WithTimeout(withoutToken, DefaultAsyncTimeout), "no token leaves the call unchanged");
    }

    /// <summary>
    /// A Swift method that never calls its completion handler: the Task stays pending whether or
    /// not the token fires, as an un-tokened call always did, and <c>WaitAsync(token)</c> is how a
    /// caller stops waiting. A later callback still settles the call's own Task.
    /// </summary>
    public async Task TestNeverCalledBack_TaskStaysPending_WaitAsyncStopsWaiting()
    {
        using var probe = new CompletionCancellationProbe();
        using var cts = new CancellationTokenSource();

        var call = probe.WaitForSignalAsync(cts.Token);
        var wait = call.WaitAsync(cts.Token);
        cts.Cancel();

        await SettleAsync(wait);
        AssertTrue(wait.IsCanceled, "WaitAsync(token) stops waiting as soon as the token fires");
        await Task.Delay(AfterCancelGrace);
        AssertFalse(call.IsCompleted,
            $"with no callback the call's own Task stays pending; the token cannot settle it (was {call.Status})");
        AssertTrue(probe.HasPendingVoid, "Swift still holds the completion handler");

        probe.DeliverVoid();
        await SettleAsync(call);
        AssertEqual(TaskStatus.RanToCompletion, call.Status, "the late callback still settles the call's Task");
    }

    private static async Task SettleAsync(Task task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(SettleTimeout));
        if (!ReferenceEquals(finished, task))
            throw new TimeoutException($"call did not settle within {SettleTimeout.TotalSeconds:F0}s");
    }
}
