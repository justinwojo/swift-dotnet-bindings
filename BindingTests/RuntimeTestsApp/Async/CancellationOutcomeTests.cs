// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;
using TaskStatus = System.Threading.Tasks.TaskStatus;

namespace RuntimeTestsApp.Async;

/// <summary>
/// A cancelled async call settles from the Swift function's own outcome. The token only requests
/// cancellation of the launched Swift task; the returned Task then reports what Swift actually
/// did — the committed value, <c>Canceled</c> for a <c>CancellationError</c>, or the other error
/// it threw. Every fixture body waits for the cancel request without honouring it, so each test
/// observes its branch deterministically, and <see cref="CancellationOutcomeProbe"/> proves the
/// request reached Swift before Swift settled.
/// </summary>
public class CancellationOutcomeTests : TestBase
{
    public CancellationOutcomeTests(TestResults results) : base(results) { }

    // The Swift body polls for the cancel request for up to 5s before giving up; settle waits
    // outlast that so a lost cancel shows up as a wrong outcome, not as a timeout.
    private static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(10);

    public async Task TestCommitAfterCancel_TaskCompletesWithCommittedValue()
    {
        using var probe = new CancellationOutcomeProbe();
        using var cts = new CancellationTokenSource();

        var task = probe.CommitAfterCancellationAsync(70, cts.Token);
        AssertFalse(task.IsCompleted, "the call is still in flight before the cancel");
        cts.Cancel();

        await SettleAsync(task);
        AssertEqual(TaskStatus.RanToCompletion, task.Status,
            "Swift ignored the cancel and committed, so the Task must complete rather than report Canceled");
        AssertEqual(70, task.Result, "the committed value reaches the caller");
        AssertEqual(1, probe.CommitsAfterCancel, "Swift observed the cancel request and still committed");
        AssertEqual(1, probe.Commits, "exactly one commit");
    }

    public async Task TestCancellationError_TaskIsCanceledWithCallerToken()
    {
        using var probe = new CancellationOutcomeProbe();
        using var cts = new CancellationTokenSource();

        var task = probe.ThrowCancellationErrorWhenCancelledAsync(5, cts.Token);
        cts.Cancel();

        await SettleAsync(task);
        AssertTrue(task.IsCanceled, $"Swift threw CancellationError, so the Task is Canceled (was {task.Status})");
        AssertEqual(1, probe.ThrowsAfterCancel, "the Task settled on Swift's CancellationError, not on the token");
        AssertEqual(0, probe.Commits, "the Swift body did not commit");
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

    public async Task TestOtherErrorAfterCancel_TaskFaultsWithThatError()
    {
        using var probe = new CancellationOutcomeProbe();
        using var cts = new CancellationTokenSource();

        var task = probe.ThrowOtherErrorWhenCancelledAsync(5, cts.Token);
        cts.Cancel();

        await SettleAsync(task);
        AssertTrue(task.IsFaulted,
            $"Swift threw a non-cancellation error after the cancel, so the Task faults with it (was {task.Status})");
        AssertEqual(1, probe.ThrowsAfterCancel, "the Task settled on Swift's error, not on the token");
        var error = task.Exception!.InnerException;
        AssertTrue(error is SwiftException<CancellationOutcomeFailure>,
            $"the fault is the Swift error, not a cancellation (got {error?.GetType().FullName})");
        AssertEqual(CancellationOutcomeFailure.RolledBack, ((SwiftException<CancellationOutcomeFailure>)error!).Error,
            "the error Swift threw reaches the caller");
        AssertEqual(0, probe.Commits, "the Swift body did not commit");
    }

    public async Task TestLateTrackedResult_IsDeliveredAndReleased()
    {
        LifetimeTracker.Reset();
        using (var probe = new CancellationOutcomeProbe())
        using (var cts = new CancellationTokenSource())
        {
            var task = probe.CommitTrackedAfterCancellationAsync(33, cts.Token);
            cts.Cancel();

            await SettleAsync(task);
            AssertEqual(TaskStatus.RanToCompletion, task.Status,
                "the class result Swift committed after the cancel completes the Task");
            using var result = task.Result;
            AssertEqual(33, result.Tag, "the late class result round-trips");
            AssertEqual(1, probe.CommitsAfterCancel, "Swift observed the cancel request and still committed");
        }
        LifetimeTracker.AssertNoLeaks("a class result committed after cancellation is delivered and released exactly once");
    }

    public async Task TestPreCancelledToken_NeverStartsSwiftBody()
    {
        using var probe = new CancellationOutcomeProbe();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var task = probe.CommitAfterCancellationAsync(70, cts.Token);
        AssertTrue(task.IsCanceled, "an already-cancelled token returns a Canceled Task without calling Swift");

        // Give a wrongly-launched body time to start before reading the counter.
        await Task.Delay(100);
        AssertEqual(0, probe.Started, "the Swift body never ran, so nothing was committed behind the Canceled Task");
    }

    public async Task TestTokenThatNeverFires_CompletesNormally()
    {
        using var probe = new CancellationOutcomeProbe();
        using var cts = new CancellationTokenSource();

        AssertEqual(9, await WithTimeout(probe.CommitImmediatelyAsync(9, cts.Token), DefaultAsyncTimeout),
            "a token that never fires leaves the call unchanged");
        AssertEqual(4, await WithTimeout(probe.CommitImmediatelyAsync(4), DefaultAsyncTimeout),
            "no token leaves the call unchanged");
        AssertEqual(2, probe.Commits, "both calls committed");
    }

    public async Task TestWaitAsyncAbandonsTheWaitButNotTheOutcome()
    {
        // The documented way to stop waiting regardless of Swift's outcome.
        using var probe = new CancellationOutcomeProbe();
        using var cts = new CancellationTokenSource();

        var call = probe.CommitAfterCancellationAsync(70, cts.Token);
        var wait = call.WaitAsync(cts.Token);
        cts.Cancel();

        await SettleAsync(wait);
        AssertTrue(wait.IsCanceled, "WaitAsync(token) stops waiting as soon as the token fires");
        await SettleAsync(call);
        AssertEqual(TaskStatus.RanToCompletion, call.Status, "the call itself still reports Swift's commit");
        AssertEqual(70, call.Result, "the committed value is still observable on the call's Task");
    }

    public async Task TestGenericPurchaseCommitAfterCancel_TaskCompletesWithCommittedValue()
    {
        // Class-bound method-level generic: emitted through the async generic bridge.
        using var probe = new CancellationOutcomeProbe();
        using var presenter = new AsyncGenericPresenterImpl(presenterId: "ABCDEFG");
        using var cts = new CancellationTokenSource();

        var task = probe.PurchaseAfterCancellationAsync(presenter, cts.Token);
        AssertFalse(task.IsCompleted, "the purchase is still in flight before the cancel");
        cts.Cancel();

        await SettleAsync(task);
        AssertEqual(TaskStatus.RanToCompletion, task.Status,
            "the purchase committed after the cancel, so the Task must complete rather than report Canceled");
        AssertEqual(70L, task.Result, "the committed purchase value reaches the caller");
        AssertEqual(1, probe.CommitsAfterCancel, "Swift observed the cancel request and still committed");
    }

    /// <summary>
    /// Waits for <paramref name="task"/> to finish in any state without observing its outcome
    /// (no rethrow), failing on timeout.
    /// </summary>
    private static async Task SettleAsync(Task task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(SettleTimeout));
        if (!ReferenceEquals(finished, task))
            throw new TimeoutException($"call did not settle within {SettleTimeout.TotalSeconds:F0}s");
    }
}
