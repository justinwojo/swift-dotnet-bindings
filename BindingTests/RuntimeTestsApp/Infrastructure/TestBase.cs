// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RuntimeTestsApp.Infrastructure;

/// <summary>
/// Base class for runtime tests with common utilities.
/// </summary>
public abstract class TestBase
{
    protected TestResults Results { get; }
    protected string TestClassName { get; }

    /// <summary>
    /// True when the current process is running as Mac Catalyst on x86_64 (Rosetta
    /// on Apple Silicon, or native Intel). Used to honor [SkipOnCatalystX64] without
    /// adding a new TestPlatform enum value or CLI flag.
    /// </summary>
    private static readonly bool IsMacCatalystX64 =
        OperatingSystem.IsMacCatalyst() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    /// <summary>
    /// True when the current process runs on Mono, including its JIT, interpreter and full-AOT
    /// modes. Used by <see cref="SkipOnMonoJitAttribute"/> independently of the platform or
    /// <c>--platform</c> flag. Catalyst and simulator RIDs can also host CoreCLR, so platform
    /// checks must not add Mono skips to the final app's authoritative engine identity.
    /// </summary>
    internal static readonly bool IsMonoJitRuntime = Swift.Runtime.SwiftRuntimeInfo.IsMonoRuntime;

    /// <summary>
    /// True when the current process runs on <b>Mono full-AOT on a physical Apple device</b> — the
    /// .NET-for-iOS default device runtime (rid <c>ios-arm64</c>/<c>tvos-arm64</c>, no
    /// <c>PublishAot</c>), reached by <c>nuke binding-tests --device --mono-aot</c>.
    ///
    /// <para>It is a third runtime, not a synonym for either neighbour:</para>
    /// <list type="bullet">
    ///   <item>It IS Mono, so <see cref="IsMonoJitRuntime"/> is also true here and every
    ///   runtime-detected Mono skip applies exactly as it does on the Simulator.</item>
    ///   <item>It is NOT the Simulator: no JIT, the app is AOT-compiled and ILLink-trimmed, so
    ///   AOT/trimming reflection behavior applies the way it does under NativeAOT.</item>
    ///   <item>It is NOT NativeAOT: the CLI-flag-keyed <c>[SkipOnDevice]</c> skips (which describe
    ///   the NativeAOT Release app) deliberately do not apply — see
    ///   <see cref="TestPlatform.DeviceMonoAot"/>.</item>
    /// </list>
    ///
    /// <para>Detected at runtime rather than from the <c>--platform</c> flag, so it stays honest if
    /// the harness ever launches the wrong bundle: it requires the live runtime to report Mono AND
    /// a non-simulator, non-Catalyst Apple RID. <c>SwiftRuntimeInfo.IsMonoRuntime</c> can only
    /// answer this correctly because each app imports the production Runtime targets and injects
    /// its resolved execution engine. The legacy .NET 10 fallback cannot reliably distinguish
    /// device Mono full-AOT from NativeAOT without build-time configuration.</para>
    /// </summary>
    internal static readonly bool IsMonoAotRuntime =
        Swift.Runtime.SwiftRuntimeInfo.IsMonoRuntime
        && !OperatingSystem.IsMacCatalyst()
        && !RuntimeInformation.RuntimeIdentifier.Contains("simulator", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// One-line runtime-flavor banner the host gate reads back out of the app's console output to
    /// confirm the lane it launched is the lane that actually ran.
    /// </summary>
    internal static string RuntimeFlavorDescription =>
        $"IsMonoRuntime={Swift.Runtime.SwiftRuntimeInfo.IsMonoRuntime}, " +
        $"IsNativeAotRuntime={Swift.Runtime.SwiftRuntimeInfo.IsNativeAotRuntime}, " +
        $"IsMonoAot={IsMonoAotRuntime}, Rid={RuntimeInformation.RuntimeIdentifier}, " +
        $"Framework={AppContext.TargetFrameworkName}, Runtime={RuntimeInformation.FrameworkDescription}";

    protected TestBase(TestResults results)
    {
        Results = results;
        TestClassName = GetType().Name;
    }

    /// <summary>
    /// Runs all test methods in this class using compile-time discovered descriptors.
    /// Class-level skip is handled by the caller (Program.cs) before instantiation.
    /// This method handles method-level skip attributes and invocation.
    /// </summary>
    public async Task RunAllTestsAsync(TestClassDescriptor descriptor, TestPlatform platform = TestPlatform.Simulator, bool flakeDetect = false)
    {
        foreach (var method in descriptor.Methods)
        {
            var testName = $"{TestClassName}.{method.Name}";

            // Check method-level [Skip] — always skipped
            if (method.Skip != null)
            {
                Results.Skip(testName, method.Skip);
                continue;
            }

            // Check method-level [SkipOnSimulator] — skipped on simulator, runs on device
            if (method.SkipOnSim != null && platform == TestPlatform.Simulator)
            {
                Results.Skip(testName, $"Simulator: {method.SkipOnSim}");
                continue;
            }

            // Check method-level [SkipOnDevice] — skipped on device, runs on simulator
            if (method.SkipOnDevice != null && platform == TestPlatform.Device)
            {
                Results.Skip(testName, $"Device: {method.SkipOnDevice}");
                continue;
            }

            // Check method-level [SkipOnMonoJit] against the actual engine, including device
            // Mono full-AOT. CoreCLR/NativeAOT do not inherit Mono skips from a platform/RID
            // or the --platform flag. See SkipOnMonoJitAttribute.
            if (method.SkipOnMonoJit != null && IsMonoJitRuntime)
            {
                Results.Skip(testName, $"MonoJit: {method.SkipOnMonoJit}");
                continue;
            }

            // Check method-level [SkipOnCatalystX64] — skipped on maccatalyst-x64 only.
            // Detected at runtime via OperatingSystem.IsMacCatalyst() +
            // RuntimeInformation.ProcessArchitecture so we don't need a separate
            // CLI flag / TestPlatform enum value. Runs everywhere else (including
            // osx-x64 under the same Rosetta layer, which passes cleanly).
            if (method.SkipOnCatalystX64 != null && IsMacCatalystX64)
            {
                Results.Skip(testName, $"MacCatalyst-x64: {method.SkipOnCatalystX64}");
                continue;
            }

            if (flakeDetect)
            {
                await RunTestWithFlakeDetectionAsync(method);
            }
            else
            {
                await RunTestMethodAsync(method);
            }

            // On a physical device (any supported engine), yield to the iOS run loop periodically.
            if (platform is TestPlatform.Device or TestPlatform.DeviceMonoAot or TestPlatform.DeviceCoreClr)
                Foundation.NSRunLoop.Current.RunUntil(Foundation.NSDate.FromTimeIntervalSinceNow(0.001));
        }
    }

    private async Task RunTestMethodAsync(TestMethodDescriptor method)
    {
        var testName = $"{TestClassName}.{method.Name}";
        TestLogger.Test($"--- {testName} ---");
        await StallIfHarnessAskedAsync(testName);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            await method.Invoker(this);
            stopwatch.Stop();
            Results.Pass(testName, stopwatch.Elapsed);
        }
        catch (TestSkippedException ex)
        {
            stopwatch.Stop();
            Results.Skip(testName, ex.Message);
        }
        catch (Exception ex) when (RefusalOf(ex) is { } refusal)
        {
            stopwatch.Stop();
            Results.Skip(testName, RefusalReason(refusal));
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            TestLogger.Exception(ex, testName);
            Results.Fail(testName, ex.Message, stopwatch.Elapsed);
        }
    }

    /// <summary>
    /// The refusal a test ran into, if it stopped because a generated member refused on this
    /// runtime: the member's only route into Swift is a direct transition this runtime mishandles,
    /// and it threw before any native work. That is the binding's designed behavior here, not a
    /// test failure, so the test is reported as a skip whose reason names the member and the
    /// runtime. Skips are part of each platform's runtime-identity baseline, so a test that starts
    /// refusing (a route that regressed, or a guard that now covers it) is a new identity and fails
    /// the lane until the baseline records it deliberately.
    /// </summary>
    private static Swift.Runtime.SwiftTransitionUnsupportedException? RefusalOf(Exception ex)
    {
        for (var current = ex; current is not null;)
        {
            switch (current)
            {
                case Swift.Runtime.SwiftTransitionUnsupportedException refusal:
                    return refusal;
                case System.Reflection.TargetInvocationException { InnerException: { } inner }:
                    current = inner;
                    break;
                case AggregateException { InnerExceptions.Count: 1 } aggregate:
                    current = aggregate.InnerExceptions[0];
                    break;
                default:
                    return null;
            }
        }
        return null;
    }

    /// <summary>
    /// The harness's deliberate stall (<see cref="TestRunFlags.HarnessStall"/>): blocks this test's
    /// thread for good, inside a started test, as a real hang would. The launcher then runs out of
    /// budget with the app alive and must capture its stacks before the kill. It first gives the
    /// thread back to the run loop for a few seconds, so an iOS app has finished launching before
    /// its main thread blocks: the system kills an app whose launch does not finish, which would
    /// end the stall before the launcher's capture.
    /// </summary>
    private static async Task StallIfHarnessAskedAsync(string testName)
    {
        if (!TestRunFlags.HarnessStall)
            return;
        TestLogger.Warning($"HARNESS STALL: --harness-stall blocks {testName} forever, by request");
        await Task.Delay(TimeSpan.FromSeconds(3));
        HarnessStallForever();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void HarnessStallForever()
    {
        while (true)
            System.Threading.Thread.Sleep(1000);
    }

    private static string RefusalReason(Swift.Runtime.SwiftTransitionUnsupportedException refusal) =>
        $"refused on {refusal.Runtime}: {refusal.Member} ({refusal.RefusedFacts})";

    /// <summary>
    /// Runs a test method 3 times for flake detection. If results are inconsistent
    /// (some runs pass, some fail), the test is reported as FLAKY and fails the suite.
    /// </summary>
    private async Task RunTestWithFlakeDetectionAsync(TestMethodDescriptor method)
    {
        const int runs = 3;
        var testName = $"{TestClassName}.{method.Name}";
        var passCount = 0;
        var failCount = 0;
        var skipCount = 0;
        string? skipReason = null;
        string? lastError = null;
        var totalElapsed = TimeSpan.Zero;

        TestLogger.Test($"--- {testName} (flake detect: {runs}x) ---");
        await StallIfHarnessAskedAsync(testName);

        for (int i = 0; i < runs; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                await method.Invoker(this);
                stopwatch.Stop();
                totalElapsed += stopwatch.Elapsed;
                passCount++;
                TestLogger.Debug($"  Run {i + 1}/{runs}: PASS ({stopwatch.Elapsed.TotalMilliseconds:F0}ms)");
            }
            catch (TestSkippedException ex)
            {
                stopwatch.Stop();
                totalElapsed += stopwatch.Elapsed;
                skipCount++;
                skipReason = ex.Message;
                TestLogger.Debug($"  Run {i + 1}/{runs}: SKIP - {skipReason}");
            }
            catch (Exception ex) when (RefusalOf(ex) is { } refusal)
            {
                stopwatch.Stop();
                totalElapsed += stopwatch.Elapsed;
                skipCount++;
                skipReason = RefusalReason(refusal);
                TestLogger.Debug($"  Run {i + 1}/{runs}: SKIP - {skipReason}");
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                totalElapsed += stopwatch.Elapsed;
                failCount++;
                lastError = ex.Message;
                TestLogger.Debug($"  Run {i + 1}/{runs}: FAIL ({stopwatch.Elapsed.TotalMilliseconds:F0}ms) - {lastError}");
            }
        }

        if (skipCount == runs)
        {
            Results.Skip(testName, skipReason ?? "Test prerequisite not enabled");
        }
        else if (passCount == runs)
        {
            // All runs passed — stable pass
            Results.Pass(testName, totalElapsed);
        }
        else if (failCount == runs)
        {
            // All runs failed — stable failure
            Results.Fail(testName, lastError ?? "Unknown error", totalElapsed);
        }
        else
        {
            // Inconsistent results — flaky test
            Results.Fail(testName, $"FLAKY: passed {passCount}/{runs}, failed {failCount}/{runs}, skipped {skipCount}/{runs} - {lastError ?? skipReason}", totalElapsed);
        }
    }

    #region Assertion Helpers

    protected void AssertEqual<T>(T expected, T actual, string message = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            var msg = string.IsNullOrEmpty(message)
                ? $"Expected {expected}, got {actual}"
                : $"{message}: Expected {expected}, got {actual}";
            throw new AssertionException(msg);
        }
    }

    protected void AssertTrue(bool condition, string message = "")
    {
        if (!condition)
        {
            throw new AssertionException(message.Length > 0 ? message : "Condition was false");
        }
    }

    protected void AssertFalse(bool condition, string message = "")
    {
        if (condition)
        {
            throw new AssertionException(message.Length > 0 ? message : "Condition was true");
        }
    }

    protected void AssertNotNull<T>(T? value, string message = "") where T : class
    {
        if (value == null)
        {
            throw new AssertionException(message.Length > 0 ? message : "Value was null");
        }
    }

    protected void AssertNull<T>(T? value, string message = "") where T : class
    {
        if (value != null)
        {
            throw new AssertionException(message.Length > 0 ? message : $"Value was not null: {value}");
        }
    }

    protected void AssertApproxEqual(double expected, double actual, double tolerance = 0.001, string message = "")
    {
        if (Math.Abs(expected - actual) > tolerance)
        {
            var msg = string.IsNullOrEmpty(message)
                ? $"Expected ~{expected}, got {actual} (tolerance: {tolerance})"
                : $"{message}: Expected ~{expected}, got {actual} (tolerance: {tolerance})";
            throw new AssertionException(msg);
        }
    }

    protected void AssertThrows<TException>(Action action, string message = "") where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new AssertionException(message.Length > 0 ? message : $"Expected {typeof(TException).Name} but no exception was thrown");
    }

    #endregion

    #region GC Helpers

    /// <summary>
    /// Forces a full GC collection and waits for finalizers.
    /// Use this to deterministically test cleanup behavior.
    /// </summary>
    protected static void ForceGC()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>
    /// Runs allocation and closure work on a thread that has exited before returning.
    /// For collectability tests, allocate targets inside <paramref name="work"/> and
    /// return only weak references or other observations that do not root the targets.
    /// This removes the allocating thread's conservative stack roots; a leaked
    /// GCHandle or a live native owner still roots the target and fails collection.
    /// The work must finish all asynchronous operations before returning.
    /// </summary>
    protected static T RunOnFinishedThread<T>(Func<T> work) => LifetimeTracker.RunIsolated(work);

    protected static void RunOnFinishedThread(Action work)
        => RunOnFinishedThread(() => { work(); return true; });

    /// <summary>
    /// Runs several blocking, compacting collections with a finalizer drain between
    /// each on a collector thread. This does not remove conservative roots from any
    /// other live thread. Collectability tests can use <see cref="RunOnFinishedThread{T}"/>
    /// to finish their allocating thread before collecting.
    /// </summary>
    protected static void ForceGCThorough(int cycles = 6)
    {
        var worker = new System.Threading.Thread(() =>
        {
            // Apply allocation pressure on the collector's stack. This does not
            // overwrite stale slots on the calling thread's stack.
            var scratch = new object[256];
            for (int i = 0; i < scratch.Length; i++)
                scratch[i] = new object();
            GC.KeepAlive(scratch);

            for (int i = 0; i < cycles; i++)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }
        })
        { IsBackground = true };
        worker.Start();
        worker.Join();
    }

    /// <summary>
    /// Runs a synchronous batch on the caller's thread while a dedicated collector applies
    /// pressure. The requested number of full collections and finalizer drains must finish
    /// within the active batch.
    /// </summary>
    protected void RunWithConcurrentGCPressure(
        Action workload, int collectionIntervalMs = 10, int minimumOverlappingCollections = 1)
        => RunWithConcurrentGCPressureCore(_ => workload(), collectionIntervalMs, minimumOverlappingCollections);

    /// <summary>
    /// Runs <paramref name="iteration"/> at least <paramref name="minimumIterations"/> times on the
    /// caller's thread while a dedicated collector applies pressure, and keeps running further
    /// iterations until the collector has finished <paramref name="minimumOverlappingCollections"/>
    /// full collections and finalizer drains inside the batch. A fixed-length batch can finish before
    /// a slow collection does; extending the batch until the overlap is observed keeps the
    /// requirement whole without depending on timing. The extension is bounded by
    /// <see cref="DefaultAsyncTimeout"/>; a collector that cannot overlap the batch in that time
    /// still fails the overlap assertion.
    /// </summary>
    protected void RunWithConcurrentGCPressure(
        Action<int> iteration, int minimumIterations, int collectionIntervalMs = 10,
        int minimumOverlappingCollections = 1)
        => RunWithConcurrentGCPressureCore(overlapping =>
        {
            var budget = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0;
                 i < minimumIterations
                 || (overlapping() < minimumOverlappingCollections && budget.Elapsed < DefaultAsyncTimeout);
                 i++)
            {
                iteration(i);
            }
        }, collectionIntervalMs, minimumOverlappingCollections);

    private void RunWithConcurrentGCPressureCore(
        Action<Func<int>> workload, int collectionIntervalMs, int minimumOverlappingCollections)
    {
        var ready = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var stopped = new TaskCompletionSource();
        int overlappingCollections = 0;
        var collector = Task.Factory.StartNew(() =>
        {
            ready.SetResult();
            started.Task.GetAwaiter().GetResult();
            int generation = GC.MaxGeneration;
            while (!stopped.Task.IsCompleted)
            {
                int before = GC.CollectionCount(generation);
                GC.Collect(generation, GCCollectionMode.Forced, blocking: true);
                GC.WaitForPendingFinalizers();
                if (!stopped.Task.IsCompleted && GC.CollectionCount(generation) != before)
                    Interlocked.Increment(ref overlappingCollections);
                if (stopped.Task.Wait(collectionIntervalMs))
                    break;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Exception? workloadFailure = null;
        try
        {
            ready.Task.WaitAsync(DefaultAsyncTimeout).GetAwaiter().GetResult();
            started.SetResult();
            workload(() => Volatile.Read(ref overlappingCollections));
        }
        catch (Exception ex)
        {
            workloadFailure = ex;
            throw;
        }
        finally
        {
            stopped.SetResult();
            // Release the collector if startup timed out before the workload began.
            started.TrySetResult();
            try
            {
                collector.WaitAsync(DefaultAsyncTimeout).GetAwaiter().GetResult();
            }
            catch (Exception collectorFailure) when (workloadFailure is not null)
            {
                workloadFailure.Data["Concurrent GC collector failure"] = collectorFailure;
                TestLogger.Warning($"Concurrent GC collector also failed: {collectorFailure.Message}");
            }
        }

        AssertTrue(Volatile.Read(ref overlappingCollections) >= minimumOverlappingCollections,
            $"Concurrent GC pressure: required {minimumOverlappingCollections} full collections and finalizer drains during the workload, observed {overlappingCollections}");
    }

    /// <summary>
    /// Creates GC pressure by allocating temporary objects.
    /// Useful for testing that handles survive GC correctly.
    /// </summary>
    protected static void CreateGCPressure(int iterations = 1000)
    {
        for (int i = 0; i < iterations; i++)
        {
            _ = new byte[1024];
        }
        ForceGC();
    }

    #endregion

    #region Timeout Helpers

    /// <summary>
    /// Runs an async operation with a timeout.
    /// </summary>
    protected static async Task<T> WithTimeout<T>(Task<T> task, TimeSpan timeout)
    {
        // The delay is cancelled as soon as the operation wins the race. An uncancelled
        // Task.Delay stays on the timer queue for the whole timeout and its WhenAny continuation
        // keeps `task` reachable until the timer fires — so anything the finished task's result
        // or exception owns natively is released when the timer expires rather than when the
        // caller drops it, which lands those releases inside whatever runs next.
        using var timeoutCancellation = new CancellationTokenSource();
        var timeoutTask = Task.Delay(timeout, timeoutCancellation.Token);
        var completedTask = await Task.WhenAny(task, timeoutTask);

        if (completedTask == timeoutTask)
        {
            throw new TimeoutException($"Operation timed out after {timeout.TotalSeconds:F1}s");
        }

        timeoutCancellation.Cancel();
        return await task;
    }

    /// <summary>
    /// Runs an async operation with a timeout.
    /// </summary>
    protected static async Task WithTimeout(Task task, TimeSpan timeout)
    {
        // Cancelled on the winning path for the same reason as the generic overload above.
        using var timeoutCancellation = new CancellationTokenSource();
        var timeoutTask = Task.Delay(timeout, timeoutCancellation.Token);
        var completedTask = await Task.WhenAny(task, timeoutTask);

        if (completedTask == timeoutTask)
        {
            throw new TimeoutException($"Operation timed out after {timeout.TotalSeconds:F1}s");
        }

        timeoutCancellation.Cancel();
        await task;
    }

    /// <summary>
    /// Default async operation timeout (5 seconds per the enhancement plan).
    /// </summary>
    protected static readonly TimeSpan DefaultAsyncTimeout = TimeSpan.FromSeconds(5);

    #endregion

    #region Memory Tracking

    /// <summary>
    /// Gets current managed memory usage.
    /// </summary>
    protected static long GetManagedMemory()
    {
        ForceGC();
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    /// <summary>
    /// Tracks memory before and after an action to detect leaks.
    /// </summary>
    protected static (long before, long after, long delta) TrackMemory(Action action)
    {
        var before = GetManagedMemory();
        action();
        var after = GetManagedMemory();
        return (before, after, after - before);
    }

    #endregion
}

/// <summary>
/// Exception thrown by assertion helpers.
/// </summary>
public class AssertionException : Exception
{
    public AssertionException(string message) : base(message) { }

    /// <summary>
    /// Wraps a failed assertion in a wider message — evidence a probe can only gather once the
    /// assertion has already failed. The original is kept as the inner exception so the throw site
    /// of the assertion that actually failed is still in the report.
    /// </summary>
    public AssertionException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>Reports a test prerequisite that was not enabled for this run.</summary>
internal sealed class TestSkippedException : Exception
{
    public TestSkippedException(string reason) : base(reason) { }
}
