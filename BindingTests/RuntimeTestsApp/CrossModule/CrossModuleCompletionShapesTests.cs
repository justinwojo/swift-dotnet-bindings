// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;
using DependencyService = SwiftBindingsTestLibDependency.DependencyService;
using TaskStatus = System.Threading.Tasks.TaskStatus;

namespace RuntimeTestsApp.CrossModule;

/// <summary>
/// Completion handlers this module adds to a dependency module's class are bound as extension
/// methods, and each gets the Task overload a member of the class's own body gets: a value
/// completes the Task, an error faults it with the exception a throwing member raises for the same
/// Swift error (here <c>refuseSync(code:)</c>, added by the same extension), and a value delivered
/// beside an error loses to it. Each handler is called on a background queue. Outcomes: 0 value,
/// 1 error, 2 neither, 3 both.
/// </summary>
public class CrossModuleCompletionShapesTests : TestBase
{
    public CrossModuleCompletionShapesTests(TestResults results) : base(results) { }

    private const int Value = 0;
    private const int Error = 1;
    private const int Neither = 2;
    private const int Both = 3;

    public async Task TestValueAndError_SettleTheTask()
    {
        using var service = new DependencyService("Completion", true);

        using (var token = await WithTimeout(service.FetchTokenAsync(Value), DefaultAsyncTimeout))
        {
            AssertTrue(token is not null, "(DependencyToken?, Error?) value completes the Task");
            AssertEqual(71, token!.Value, "the class value round-trips");
        }
        AssertTrue(await WithTimeout(service.FetchTokenAsync(Neither), DefaultAsyncTimeout) is null,
            "nil value and nil error complete the Task with null");
        await AssertFaultsLikeSyncThrow(service, service.FetchTokenAsync(Error), 72, "(DependencyToken?, Error?) error");
        await AssertFaultsLikeSyncThrow(service, service.FetchTokenAsync(Both), 74, "(DependencyToken?, Error?) value and error");
    }

    public async Task TestErrorOnly_SettlesTheTask()
    {
        using var service = new DependencyService("Completion", true);
        var done = service.ConfirmAsync(Value);
        await WithTimeout(done, DefaultAsyncTimeout);
        AssertEqual(TaskStatus.RanToCompletion, done.Status, "no error completes the Task");
        await AssertFaultsLikeSyncThrow(service, service.ConfirmAsync(Error), 75, "((any Error)?)");
    }

    public async Task TestScalarAndVoid_CompleteTheTask()
    {
        using var service = new DependencyService("Completion", true);
        AssertEqual(5, await WithTimeout(service.CountLaterAsync(4), DefaultAsyncTimeout), "(Int32) completes with the value");
        var ping = service.PingLaterAsync();
        await WithTimeout(ping, DefaultAsyncTimeout);
        AssertEqual(TaskStatus.RanToCompletion, ping.Status, "() completes the Task");
    }

    public async Task TestExistingCompletionExtension_GainsItsTaskOverload()
    {
        // `produceToken(activate:completion:)` predates the overload; it fails with an NSError, so
        // the fault is the exception a throw of that error would be.
        using var active = new DependencyService("Worker", true);
        using (var token = await WithTimeout(active.ProduceTokenAsync(true), DefaultAsyncTimeout))
            AssertEqual(42, token!.Value, "the success path completes with the token");

        using var idle = new DependencyService("Worker", false);
        var failed = idle.ProduceTokenAsync(false);
        try
        {
            await WithTimeout(failed, DefaultAsyncTimeout);
            AssertTrue(false, "the failure path faults the Task");
        }
        catch (SwiftException ex)
        {
            AssertTrue(ex.Message.Contains("inactive"), $"the fault carries the error's description (was '{ex.Message}')");
            AssertTrue(ex.ErrorHandle != IntPtr.Zero, "the fault holds the error box");
        }
    }

    public void TestPreCancelledToken_CancelsWithoutCalling()
    {
        using var service = new DependencyService("Completion", true);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        AssertTrue(service.FetchTokenAsync(Value, cts.Token).IsCanceled, "an already-cancelled token returns a Canceled Task");
        AssertTrue(service.ConfirmAsync(Value, cts.Token).IsCanceled, "for the error-only shape too");
    }

    /// <summary>
    /// The Task faults with the exception <c>refuseSync(code:)</c> throws for the same Swift error:
    /// the same type, message and case payload, with a live error handle of its own.
    /// </summary>
    private async Task AssertFaultsLikeSyncThrow(DependencyService service, Task task, int code, string context)
    {
        Exception? sync = null;
        try { service.RefuseSync(code); }
        catch (Exception ex) { sync = ex; }
        AssertTrue(sync is SwiftException<CompletionShapeError>,
            $"{context}: the synchronous twin throws the typed exception (was {sync?.GetType().FullName ?? "nothing"})");

        var finished = await Task.WhenAny(task, Task.Delay(DefaultAsyncTimeout));
        AssertTrue(ReferenceEquals(finished, task), $"{context}: the Task settled");
        AssertEqual(TaskStatus.Faulted, task.Status, $"{context}: a Swift error faults the Task");
        var fault = task.Exception!.InnerException!;
        AssertEqual(sync!.GetType(), fault.GetType(), $"{context}: the Task faults with the synchronous throw's exception type");
        AssertEqual(sync.Message, fault.Message, $"{context}: and its message");
        var typed = (SwiftException<CompletionShapeError>)fault;
        AssertTrue(typed.Error is { } error && error.TryGetRefused(out var payload) && payload == code,
            $"{context}: the fault carries the Swift error's case and payload");
        AssertTrue(typed.ErrorHandle != IntPtr.Zero, $"{context}: the fault holds the Swift error box");
    }
}
