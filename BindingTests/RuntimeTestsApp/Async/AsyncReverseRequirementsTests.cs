// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using Swift.Runtime;

namespace RuntimeTestsApp.Async;

/// <summary>
/// A C# class implementing a Swift protocol's <c>async</c> requirements, called from Swift.
/// </summary>
/// <remarks>
/// The Swift witness suspends on a continuation that the C# side resumes when the implementation's
/// task settles, so no Swift thread waits on C#. These tests drive the witness from Swift callers
/// (the fixture's <c>asyncReverse*</c> functions) and check what Swift saw:
/// <list type="bullet">
/// <item>every return lane (primitive, string, nothing, a Swift class) and both effects;</item>
/// <item>a C# exception reaches Swift as an error carrying its message;</item>
/// <item>an <see cref="OperationCanceledException"/> reaches Swift as <c>CancellationError</c>;</item>
/// <item>cancelling the Swift task cancels the token the implementation received, and an
/// implementation that ignores the token still decides the outcome;</item>
/// <item>a call made on the main actor whose implementation needs the main thread completes;</item>
/// <item>a Swift class the implementation returns is released once Swift is done with it.</item>
/// </list>
/// </remarks>
public class AsyncReverseRequirementsTests : TestBase
{
    public AsyncReverseRequirementsTests(TestResults results) : base(results) { }

    public async Task TestNonThrowingPrimitiveRequirementReturnsTheTaskValue()
    {
        var worker = new ScriptedWorker { Ping = async (n, _) => { await Task.Yield(); return n * 3; } };
        var result = await WithTimeout(Functions.ReversePingAsync(worker, 14), DefaultAsyncTimeout);
        AssertEqual(42, result, "Swift should receive the value the C# task produced");
    }

    public async Task TestThrowingPrimitiveRequirementReturnsTheTaskValue()
    {
        var worker = new ScriptedWorker { Fetch = async (n, _) => { await Task.Delay(10); return n + 1; } };
        var result = await WithTimeout(Functions.ReverseFetchAsync(worker, 41), DefaultAsyncTimeout);
        AssertEqual(42, result, "Swift should receive the value the C# task produced");
    }

    public async Task TestStringRequirementRoundTripsArgumentAndResult()
    {
        var worker = new ScriptedWorker { Label = async (name, _) => { await Task.Yield(); return $"«{name}» ✓"; } };
        var result = await WithTimeout(Functions.ReverseLabelAsync(worker, "naïve"), DefaultAsyncTimeout);
        AssertEqual("«naïve» ✓", result, "the string argument and result should cross both ways intact");
    }

    public async Task TestVoidRequirementsCompleteAfterTheTask()
    {
        var touched = 0;
        var settled = 0;
        var worker = new ScriptedWorker
        {
            Touch = async (n, _) => { await Task.Delay(10); touched = n; },
            Settle = async (n, _) => { await Task.Delay(10); settled = n; },
        };

        await WithTimeout(Functions.ReverseTouchAsync(worker, 7), DefaultAsyncTimeout);
        AssertEqual(7, touched, "Swift's throwing void call should resume only after the C# task ran");

        await WithTimeout(Functions.ReverseSettleAsync(worker, 9), DefaultAsyncTimeout);
        AssertEqual(9, settled, "Swift's non-throwing void call should resume only after the C# task ran");
    }

    public async Task TestExceptionReachesSwiftAsAnErrorWithItsMessage()
    {
        var worker = new ScriptedWorker
        {
            Fetch = async (_, _) => { await Task.Yield(); throw new InvalidOperationException("reverse-boom"); },
        };
        var outcome = await WithTimeout(Functions.ReverseFetchOutcomeAsync(worker, 1), DefaultAsyncTimeout);
        AssertEqual("error:reverse-boom", outcome, "Swift should catch an error carrying the C# message");

        // The same error, rethrown by the Swift caller, comes back to C# as a SwiftException.
        try
        {
            await WithTimeout(Functions.ReverseFetchAsync(worker, 1), DefaultAsyncTimeout);
            throw new AssertionException("Expected the Swift caller to rethrow the error");
        }
        catch (SwiftException ex)
        {
            AssertTrue(ex.Message.Contains("reverse-boom"), $"the rethrown error should keep the message, got: {ex.Message}");
        }
    }

    public async Task TestSynchronousThrowReachesSwiftAsAnError()
    {
        // The implementation throws before returning a task at all.
        var worker = new ScriptedWorker { Fetch = (_, _) => throw new ArgumentException("eager-boom") };
        var outcome = await WithTimeout(Functions.ReverseFetchOutcomeAsync(worker, 1), DefaultAsyncTimeout);
        AssertEqual("error:eager-boom", outcome, "an exception thrown before the task exists still resumes Swift");
    }

    public async Task TestOperationCanceledReachesSwiftAsCancellationError()
    {
        var worker = new ScriptedWorker
        {
            Fetch = async (_, _) => { await Task.Yield(); throw new OperationCanceledException("reverse-cancelled"); },
        };
        var outcome = await WithTimeout(Functions.ReverseFetchOutcomeAsync(worker, 2), DefaultAsyncTimeout);
        AssertEqual("cancelled", outcome, "Swift should catch CancellationError for an OperationCanceledException");
    }

    public async Task TestSwiftCancellationCancelsTheImplementationsToken()
    {
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new ScriptedWorker
        {
            Fetch = async (n, token) =>
            {
                using var registration = token.Register(() => observed.TrySetResult(true));
                await Task.Delay(Timeout.Infinite, token);
                return n;
            },
        };

        var outcome = await WithTimeout(
            Functions.ReverseFetchCancelledAfterAsync(worker, 3, delayMillis: 50), DefaultAsyncTimeout);
        AssertTrue(await WithTimeout(observed.Task, DefaultAsyncTimeout), "cancelling the Swift task should cancel the token");
        AssertEqual("cancelled", outcome, "an implementation that honours its token ends the Swift call with CancellationError");
    }

    public async Task TestImplementationIgnoringCancellationStillDecidesTheOutcome()
    {
        var worker = new ScriptedWorker
        {
            Fetch = async (n, token) =>
            {
                // Wait past the Swift-side cancel, then return normally without looking at the token.
                var deadline = DateTime.UtcNow + DefaultAsyncTimeout;
                while (!token.IsCancellationRequested && DateTime.UtcNow < deadline)
                    await Task.Delay(5);
                await Task.Delay(20);
                return n * 10;
            },
        };

        var outcome = await WithTimeout(
            Functions.ReverseFetchCancelledAfterAsync(worker, 4, delayMillis: 20), DefaultAsyncTimeout);
        AssertEqual("value:40", outcome, "cancellation only requests: the implementation's value still settles the call");
    }

    public async Task TestPreCancelledSwiftTaskCancelsTheToken()
    {
        // The implementation looks at its token before doing anything: a call from a task that was
        // cancelled before it began must hand it a token that is already cancelled.
        var cancelledAtStart = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new ScriptedWorker
        {
            Fetch = (n, token) =>
            {
                cancelledAtStart.TrySetResult(token.IsCancellationRequested);
                token.ThrowIfCancellationRequested();
                return Task.FromResult(n);
            },
        };
        var outcome = await WithTimeout(Functions.ReverseFetchPreCancelledAsync(worker, 5), DefaultAsyncTimeout);
        AssertTrue(await WithTimeout(cancelledAtStart.Task, DefaultAsyncTimeout), "the token is cancelled before the implementation starts");
        AssertEqual("cancelled", outcome, "a call made from an already-cancelled Swift task ends with CancellationError");
    }

    public async Task TestMainActorCallerDoesNotBlockTheMainThread()
    {
        // The implementation can only finish on the main thread. A witness that blocked the
        // calling thread (the main thread, for this @MainActor caller) would never let it run.
        var worker = new ScriptedWorker
        {
            Label = async (name, _) =>
            {
                var onMain = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                CoreFoundation.DispatchQueue.MainQueue.DispatchAsync(() => onMain.TrySetResult($"main:{name}"));
                return await onMain.Task;
            },
        };
        var result = await WithTimeout(Functions.ReverseLabelOnMainActorAsync(worker, "hop"), DefaultAsyncTimeout);
        AssertEqual("main:hop", result, "the @MainActor call should complete once the main thread runs the implementation's work");
    }

    public async Task TestReturnedSwiftClassIsReleasedAfterTheCall()
    {
        LifetimeTracker.Reset();
        AsyncReverseToken? minted = null;
        var worker = new ScriptedWorker
        {
            Mint = async (n, _) =>
            {
                await Task.Yield();
                minted = new AsyncReverseToken(n);
                return minted;
            },
        };

        var value = await WithTimeout(Functions.ReverseMintValueAsync(worker, 17), DefaultAsyncTimeout);
        AssertEqual(17, value, "Swift should read the token the C# implementation returned");
        AssertNotNull(minted, "the implementation ran");

        // Swift has dropped its copy; only the C# wrapper still holds the token.
        LifetimeTracker.AssertLiveCount(1, "the C# wrapper keeps the token alive after Swift releases its copy");
        minted!.Dispose();
        LifetimeTracker.AssertLiveCount(0, "no reference leaks through the witness");
    }

    public async Task TestRepeatedCallsSettleEachContinuationOnce()
    {
        var worker = new ScriptedWorker { Fetch = (n, _) => Task.FromResult(n) };
        var sum = 0;
        for (var i = 0; i < 64; i++)
            sum += await WithTimeout(Functions.ReverseFetchAsync(worker, i), DefaultAsyncTimeout);
        AssertEqual(63 * 64 / 2, sum, "every call resumes with its own value exactly once");
    }

    public async Task TestCarriedRequirementBesideAnUncarriedOneSuspends()
    {
        // `adjust(inout)` keeps the synchronous witness; its sibling `echo` still gets the real one.
        var worker = new HalfCarriedWorker();
        var result = await WithTimeout(Functions.ReverseUncarriedEchoAsync(worker, 6), DefaultAsyncTimeout);
        AssertEqual(36, result, "a requirement beside an uncarried one still resumes Swift with the task's value");
    }
}

/// <summary>A C# conformer of <c>AsyncReverseUncarried</c>.</summary>
internal sealed class HalfCarriedWorker : IAsyncReverseUncarried
{
    public Task AdjustAsync(ref int value, CancellationToken cancellationToken = default)
    {
        value += 1;
        return Task.CompletedTask;
    }

    public async Task<int> EchoAsync(int n, CancellationToken cancellationToken = default)
    {
        await Task.Delay(5, cancellationToken);
        return n * n;
    }
}

/// <summary>A C# conformer of <c>AsyncReverseWorker</c> whose behaviour each test supplies.</summary>
internal sealed class ScriptedWorker : IAsyncReverseWorker
{
    public Func<int, CancellationToken, Task<int>> Ping { get; init; } = (n, _) => Task.FromResult(n);
    public Func<int, CancellationToken, Task<int>> Fetch { get; init; } = (n, _) => Task.FromResult(n);
    public Func<string, CancellationToken, Task<string>> Label { get; init; } = (s, _) => Task.FromResult(s);
    public Func<int, CancellationToken, Task> Touch { get; init; } = (_, _) => Task.CompletedTask;
    public Func<int, CancellationToken, Task> Settle { get; init; } = (_, _) => Task.CompletedTask;
    public Func<int, CancellationToken, Task<AsyncReverseToken>> Mint { get; init; } = (n, _) => Task.FromResult(new AsyncReverseToken(n));

    public Task<int> PingAsync(int n, CancellationToken cancellationToken = default) => Ping(n, cancellationToken);
    public Task<int> FetchAsync(int n, CancellationToken cancellationToken = default) => Fetch(n, cancellationToken);
    public Task<string> LabelAsync(string name, CancellationToken cancellationToken = default) => Label(name, cancellationToken);
    public Task TouchAsync(int n, CancellationToken cancellationToken = default) => Touch(n, cancellationToken);
    public Task SettleAsync(int n, CancellationToken cancellationToken = default) => Settle(n, cancellationToken);
    public Task<AsyncReverseToken> MintAsync(int n, CancellationToken cancellationToken = default) => Mint(n, cancellationToken);
}
