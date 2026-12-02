// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Foundation;
using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;
using TaskStatus = System.Threading.Tasks.TaskStatus;

namespace RuntimeTestsApp.Closures;

/// <summary>
/// A Swift completion handler that reports an error — <c>(Error?) -&gt; Void</c>,
/// <c>(T?, Error?) -&gt; Void</c>, <c>(Result&lt;T, Error&gt;) -&gt; Void</c> — gets a Task overload, and
/// that overload settles as Swift's importer reads the same handler:
/// <list type="bullet">
/// <item>a non-nil error faults the Task with the exception a throwing member raises for the same
/// Swift error (<see cref="SwiftException{TError}"/> for a registered error type, carrying the
/// error's case and its live <see cref="SwiftException.ErrorHandle"/>), whatever else was delivered
/// (a value delivered beside it is not the overload's to release: it can be the caller's own
/// object);</item>
/// <item>otherwise the value completes the Task;</item>
/// <item>nil value and nil error complete it with null (with nothing, for the error-only shape).</item>
/// </list>
/// Cancellation is the completion-handler contract: the token is checked before the call, and after
/// that only the completion handler settles the Task. Each fixture method calls back with the
/// outcome its argument selects (0 value, 1 error, 2 neither, 3 both).
/// </summary>
public class CompletionErrorShapesTests : TestBase
{
    public CompletionErrorShapesTests(TestResults results) : base(results) { }

    private const int Value = 0;
    private const int Error = 1;
    private const int Neither = 2;
    private const int Both = 3;

    private static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AfterCancelGrace = TimeSpan.FromMilliseconds(100);

    // MARK: (Error?) -> Void

    public async Task TestErrorOnly_NoError_Completes()
    {
        using var shapes = new CompletionErrorShapes();
        var save = shapes.SaveAsync(Value);
        var commit = shapes.CommitAsync(Neither);
        await WithTimeout(save, DefaultAsyncTimeout);
        await WithTimeout(commit, DefaultAsyncTimeout);
        AssertEqual(TaskStatus.RanToCompletion, save.Status, "no error completes the Task");
        AssertEqual(TaskStatus.RanToCompletion, commit.Status, "the Swift.Error? spelling completes the same way");
        AssertEqual(2, shapes.Callbacks, "each completion handler ran once");
    }

    public async Task TestErrorOnly_Error_FaultsWithSwiftMessage()
    {
        using var shapes = new CompletionErrorShapes();
        await AssertFaultsWith(shapes.SaveAsync(Error), "completion refused: 11", "(Error?)");
        await AssertFaultsWith(shapes.CommitAsync(Error), "completion refused: 12", "(Swift.Error?)");
    }

    // MARK: (T?, Error?) -> Void

    public async Task TestResultWithError_Value_CompletesWithIt()
    {
        using var shapes = new CompletionErrorShapes();
        AssertEqual((nint)41, await WithTimeout(shapes.LoadCountAsync(Value), DefaultAsyncTimeout), "(Int?, Error?) value");
        AssertEqual("swift-name", await WithTimeout(shapes.LoadNameAsync(Value), DefaultAsyncTimeout), "(String?, (any Error)?) value");
    }

    public async Task TestResultWithError_Error_FaultsWithSwiftMessage()
    {
        using var shapes = new CompletionErrorShapes();
        await AssertFaultsWith(shapes.LoadCountAsync(Error), "completion refused: 21", "(Int?, Error?)");
        await AssertFaultsWith(shapes.LoadNameAsync(Error), "completion refused: 31", "(String?, (any Error)?)");
    }

    public async Task TestResultWithError_Neither_CompletesWithNull()
    {
        using var shapes = new CompletionErrorShapes();
        AssertTrue(await WithTimeout(shapes.LoadCountAsync(Neither), DefaultAsyncTimeout) is null,
            "nil value and nil error complete Task<nint?> with null");
        AssertTrue(await WithTimeout(shapes.LoadNameAsync(Neither), DefaultAsyncTimeout) is null,
            "nil value and nil error complete Task<string?> with null");
    }

    public async Task TestResultWithError_Both_ErrorWins()
    {
        using var shapes = new CompletionErrorShapes();
        await AssertFaultsWith(shapes.LoadCountAsync(Both), "completion refused: 23", "(Int?, Error?) value and error");
        await AssertFaultsWith(shapes.LoadNameAsync(Both), "completion refused: 33", "(String?, (any Error)?) value and error");
    }

    // MARK: (TrackedRef?, Error?) -> Void — the class-result path

    public async Task TestClassResult_EveryOutcome_ReleasesEveryObject()
    {
        LifetimeTracker.Reset();
        using (var shapes = new CompletionErrorShapes())
        {
            using (var tracked = await WithTimeout(shapes.LoadTrackedAsync(Value, 61), DefaultAsyncTimeout))
            {
                AssertTrue(tracked is not null, "a class value completes the Task");
                AssertEqual(61, tracked!.Tag, "the class value round-trips");
            }

            await AssertFaultsWith(shapes.LoadTrackedAsync(Error, 62), "completion refused: 41", "(TrackedRef?, Error?) error");
            AssertTrue(await WithTimeout(shapes.LoadTrackedAsync(Neither, 63), DefaultAsyncTimeout) is null,
                "nil value and nil error complete the class Task with null");

            // Swift hands over a TrackedRef AND an error: the error wins and the value reaches no
            // caller. The wrapper made for it is reclaimed like any unreferenced wrapper.
            await AssertFaultsWith(shapes.LoadTrackedAsync(Both, 64), "completion refused: 43", "(TrackedRef?, Error?) value and error");
            AssertEqual(4, shapes.Callbacks, "each completion handler ran once");
        }
        LifetimeTracker.AssertNoLeaks("the class value an error displaced, and the one delivered, are each released exactly once (the displaced one by its finalizer)");
    }

    public async Task TestCallersOwnObject_ErrorBesideIt_StaysUsable()
    {
        using var shapes = new CompletionErrorShapes();
        using var mine = new NSString("mine");

        var echoed = await WithTimeout(shapes.EchoAsync(mine, Value), DefaultAsyncTimeout);
        AssertTrue(ReferenceEquals(mine, echoed), "Swift hands back the caller's own object, as the same managed peer");

        // Swift hands the same object back beside an error. The overload faults the Task and must
        // leave the object alone: it is still the caller's. Delivered on this thread, so the whole
        // callback (anything it would do after faulting the Task included) has run before the checks.
        shapes.ParkNext = true;
        var faulted = shapes.EchoAsync(mine, Both);
        shapes.DeliverParked();
        await AssertFaultsWith(faulted, "completion refused: 81", "(NSObject?, Error?) the caller's object and an error");
        AssertTrue((IntPtr)mine.Handle != IntPtr.Zero, "the caller's object was not disposed by the overload");
        AssertEqual("mine", mine.ToString(), "the caller's object still reads through to its native value");
    }

    // MARK: (Result<Int, Error>) -> Void

    public async Task TestResultOfError_Success_CompletesWithValue()
    {
        using var shapes = new CompletionErrorShapes();
        AssertEqual((nint)51, await WithTimeout(shapes.LoadResultAsync(Value), DefaultAsyncTimeout),
            "a .success completes the Task with the success value");
    }

    public async Task TestResultOfError_Failure_FaultsWithSwiftMessage()
    {
        using var shapes = new CompletionErrorShapes();
        await AssertFaultsWith(shapes.LoadResultAsync(Error), "completion refused: 52", "(Result<Int, Error>)");
    }

    // MARK: (Result<T?, Error>) -> Void

    public async Task TestResultOfOptional_ValueNilAndFailure()
    {
        using var shapes = new CompletionErrorShapes();
        AssertEqual((nint?)53, await WithTimeout(shapes.LoadOptionalResultAsync(Value), DefaultAsyncTimeout),
            "a .success(value) completes Task<nint?> with the value");
        AssertTrue(await WithTimeout(shapes.LoadOptionalResultAsync(Neither), DefaultAsyncTimeout) is null,
            "a .success(nil) completes Task<nint?> with null, not zero");
        await AssertFaultsWith(shapes.LoadOptionalResultAsync(Error), "completion refused: 54", "(Result<Int?, Error>)");

        AssertEqual("optional-name", await WithTimeout(shapes.LoadOptionalNameResultAsync(Value), DefaultAsyncTimeout),
            "a .success(string) completes Task<string?> with it");
        AssertTrue(await WithTimeout(shapes.LoadOptionalNameResultAsync(Neither), DefaultAsyncTimeout) is null,
            "a .success(nil) completes Task<string?> with null");
        await AssertFaultsWith(shapes.LoadOptionalNameResultAsync(Error), "completion refused: 55", "(Result<String?, Error>)");
    }

    public async Task TestResultOfOptionalClass_ReleasesEveryObject()
    {
        LifetimeTracker.Reset();
        using (var shapes = new CompletionErrorShapes())
        {
            using (var tracked = await WithTimeout(shapes.LoadOptionalTrackedResultAsync(Value, 66), DefaultAsyncTimeout))
            {
                AssertTrue(tracked is not null, "a .success(object) completes the Task with it");
                AssertEqual(66, tracked!.Tag, "the class value round-trips");
            }
            AssertTrue(await WithTimeout(shapes.LoadOptionalTrackedResultAsync(Neither, 67), DefaultAsyncTimeout) is null,
                "a .success(nil) completes the class Task with null");
            await AssertFaultsWith(shapes.LoadOptionalTrackedResultAsync(Error, 68), "completion refused: 56",
                "(Result<TrackedRef?, Error>)");
        }
        LifetimeTracker.AssertNoLeaks("the class value a Result delivered is released exactly once, by its caller");
    }

    // MARK: The fault is the exception a throwing member raises

    public async Task TestFault_IsTheExceptionSyncThrowsRaises()
    {
        using var shapes = new CompletionErrorShapes();
        await AssertFaultsLikeSyncThrow(shapes, shapes.SaveAsync(Error), 11, "(Error?)");
        await AssertFaultsLikeSyncThrow(shapes, shapes.CommitAsync(Error), 12, "(Swift.Error?)");
        await AssertFaultsLikeSyncThrow(shapes, shapes.LoadCountAsync(Error), 21, "(Int?, Error?)");
        await AssertFaultsLikeSyncThrow(shapes, shapes.LoadNameAsync(Both), 33, "(String?, (any Error)?) value and error");
        await AssertFaultsLikeSyncThrow(shapes, shapes.LoadResultAsync(Error), 52, "(Result<Int, Error>)");
        await AssertFaultsLikeSyncThrow(shapes, shapes.LoadOptionalResultAsync(Error), 54, "(Result<Int?, Error>)");
    }

    public async Task TestFault_CatchableByErrorTypeAndCase()
    {
        // What a caller writes around a throwing member catches the Task's fault the same way.
        using var shapes = new CompletionErrorShapes();
        int? caught = null;
        try
        {
            await WithTimeout(shapes.LoadResultAsync(Error), DefaultAsyncTimeout);
        }
        catch (SwiftException<CompletionShapeError> ex) when (ex.Error is { } error && error.TryGetRefused(out var code))
        {
            caught = code;
        }
        AssertEqual((int?)52, caught, "catch (SwiftException<CompletionShapeError>) matched the fault and read its case payload");
    }

    // MARK: Members the closure bridge declines (the ordinary emission path)

    public async Task TestOrdinaryPath_ErrorShapes_FaultLikeSyncThrows()
    {
        using var shapes = new CompletionOrdinaryShapes();
        using var twin = new CompletionErrorShapes();
        await WithTimeout(shapes.SaveAsync(null), DefaultAsyncTimeout);
        AssertEqual((nint?)93, await WithTimeout(shapes.LoadAsync(null), DefaultAsyncTimeout), "no error completes with the value");
        await AssertFaultsLikeSyncThrow(twin, shapes.SaveAsync(94), 94, "ordinary (Error?)");
        await AssertFaultsLikeSyncThrow(twin, shapes.LoadAsync(95), 95, "ordinary (Int?, Error?)");
    }

    // MARK: Cancellation (the completion-handler token contract)

    public async Task TestPreCancelledToken_NeverCallsSwift()
    {
        using var shapes = new CompletionErrorShapes();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var tasks = new Task[]
        {
            shapes.SaveAsync(Value, cts.Token),
            shapes.LoadCountAsync(Value, cts.Token),
            shapes.LoadTrackedAsync(Value, 70, cts.Token),
            shapes.LoadResultAsync(Value, cts.Token),
        };
        foreach (var task in tasks)
            AssertTrue(task.IsCanceled, $"an already-cancelled token returns a Canceled Task (was {task.Status})");
        AssertEqual(0, shapes.Calls, "no Swift method was called behind a Canceled Task");
        try
        {
            await tasks[0];
            AssertTrue(false, "awaiting a canceled Task throws");
        }
        catch (OperationCanceledException ex)
        {
            AssertEqual(cts.Token, ex.CancellationToken, "the cancellation carries the caller's token");
        }
    }

    public async Task TestErrorDeliveredAfterCancel_FaultsWithIt()
    {
        using var shapes = new CompletionErrorShapes();
        using var cts = new CancellationTokenSource();
        shapes.ParkNext = true;

        var task = shapes.LoadCountAsync(Error, cts.Token);
        AssertTrue(shapes.HasParked, "the Swift method was called and parked its completion handler");
        cts.Cancel();
        await Task.Delay(AfterCancelGrace);
        AssertFalse(task.IsCompleted, $"the token cannot reach Swift, so it must not settle the Task (was {task.Status})");

        shapes.DeliverParked();
        await AssertFaultsWith(task, "completion refused: 21", "an error delivered after the token fired");
    }

    public async Task TestValueDeliveredAfterCancel_CompletesWithIt()
    {
        LifetimeTracker.Reset();
        using (var shapes = new CompletionErrorShapes())
        using (var cts = new CancellationTokenSource())
        {
            shapes.ParkNext = true;
            var task = shapes.LoadTrackedAsync(Value, 71, cts.Token);
            cts.Cancel();
            await Task.Delay(AfterCancelGrace);
            AssertFalse(task.IsCompleted, $"the token does not settle the Task (was {task.Status})");

            shapes.DeliverParked();
            await SettleAsync(task);
            AssertEqual(TaskStatus.RanToCompletion, task.Status, "a value delivered after the token fired completes the Task");
            using var tracked = task.Result;
            AssertEqual(71, tracked!.Tag, "the late class value round-trips");
        }
        LifetimeTracker.AssertNoLeaks("a class value delivered after cancellation reaches the caller and is released exactly once");
    }

    // MARK: Helpers

    /// <summary>
    /// The Task faults with the exception <c>failSync(code:)</c> throws for the same Swift error:
    /// the same type, message and case payload, with a live error handle of its own.
    /// </summary>
    private async Task AssertFaultsLikeSyncThrow(CompletionErrorShapes twin, Task task, int code, string context)
    {
        Exception? sync = null;
        try { twin.FailSync(code); }
        catch (Exception ex) { sync = ex; }
        AssertTrue(sync is SwiftException<CompletionShapeError>,
            $"{context}: the synchronous twin throws the typed exception (was {sync?.GetType().FullName ?? "nothing"})");

        await SettleAsync(task);
        AssertEqual(TaskStatus.Faulted, task.Status, $"{context}: a Swift error faults the Task");
        var fault = task.Exception!.InnerException!;
        AssertEqual(sync!.GetType(), fault.GetType(), $"{context}: the Task faults with the synchronous throw's exception type");
        AssertEqual(sync.Message, fault.Message, $"{context}: and its message");
        var typed = (SwiftException<CompletionShapeError>)fault;
        AssertTrue(typed.Error is { } error && error.Tag == CompletionShapeError.CaseTag.Refused
            && error.TryGetRefused(out var payload) && payload == code,
            $"{context}: the fault carries the Swift error's case and payload");
        AssertTrue(typed.ErrorHandle != IntPtr.Zero, $"{context}: the fault holds the Swift error box, as a synchronous throw does");
        AssertTrue(((SwiftException)sync).ErrorHandle != IntPtr.Zero, $"{context}: (the synchronous throw holds its box)");
    }

    private async Task AssertFaultsWith(Task task, string expectedMessage, string context)
    {
        await SettleAsync(task);
        AssertEqual(TaskStatus.Faulted, task.Status, $"{context}: a Swift error faults the Task");
        try
        {
            await task;
            AssertTrue(false, $"{context}: awaiting a faulted Task throws");
        }
        catch (SwiftException ex)
        {
            AssertEqual(expectedMessage, ex.Message, $"{context}: the exception carries what the Swift error describes");
        }
    }

    private static async Task SettleAsync(Task task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(SettleTimeout));
        if (!ReferenceEquals(finished, task))
            throw new TimeoutException($"call did not settle within {SettleTimeout.TotalSeconds:F0}s");
    }
}
