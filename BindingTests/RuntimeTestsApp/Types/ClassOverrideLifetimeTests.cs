// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using Swift.Runtime.InteropServices;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Types;

/// <summary>
/// The lifetime contract of C# overrides Swift reaches: an override is reached while its C# object
/// is reachable; Swift calling it after the object was collected without Dispose is reported
/// (terminating the process outside tests) instead of silently running Swift's implementation;
/// after Dispose Swift's calls run Swift's implementation; and KeepAliveUntilDisposed keeps the
/// object until Dispose. Also the hierarchy shapes around the bridge: a bound descendant, a hidden
/// library subclass, an initializer that calls a hook and escapes the instance, and a C# constructor
/// that throws after the bridge was activated.
/// </summary>
public class ClassOverrideLifetimeTests : TestBase
{
    public ClassOverrideLifetimeTests(TestResults results) : base(results) { }

    // Swift's template on seed 3 and x 5 without overrides: (5 + 10) * 2 + 3.
    private const int SwiftResult = 33;
    // ConstantHost's transform returns 1000: 1000 + 3.
    private const int OverrideResult = 1003;

    /// <summary>Overrides transform with a constant, so concurrent calls need no shared state.</summary>
    private sealed class ConstantHost : OverrideHost
    {
        public ConstantHost(int seed) : base(seed) { }

        public ConstantHost(int seed, bool registering) : base(seed, registering) { }

        public override int Transform(int x) => 1000;
    }

    /// <summary>A stateless override, for calls from many threads.</summary>
    private sealed class ConstantCounter : OverrideCounter
    {
        public override int Value(int x) => 1000;
    }

    /// <summary>Collects garbage inside the override, after its last use of the object.</summary>
    private sealed class CollectingHost : OverrideHost
    {
        public CollectingHost(int seed) : base(seed) { }

        public override int Adjust(int x)
        {
            ForceCollection();
            return x + 1000;
        }
    }

    /// <summary>Overrides the hook the Swift deinitializer calls.</summary>
    private sealed class FarewellOverride : OverrideFarewell
    {
        public int Calls { get; private set; }

        public override int GetFarewell()
        {
            Calls++;
            return 1000;
        }
    }

    /// <summary>Disposes itself from inside the override Swift calls.</summary>
    private sealed class SelfDisposingHost : OverrideHost
    {
        public SelfDisposingHost(int seed) : base(seed) { }

        public int Calls { get; private set; }

        public override int Transform(int x)
        {
            Calls++;
            Dispose();
            return 1000;
        }
    }

    /// <summary>Disposes itself from inside the override, then calls its base implementation.</summary>
    private sealed class SelfDisposingBaseHost : OverrideHost
    {
        public SelfDisposingBaseHost(int seed) : base(seed) { }

        public int Calls { get; private set; }

        public override int Transform(int x)
        {
            Calls++;
            Dispose();
            return base.Transform(x) + 1000;
        }
    }

    /// <summary>
    /// Blocks inside the first call Swift makes until released, then calls its base implementation.
    /// </summary>
    private sealed class BlockingHost : OverrideHost
    {
        public BlockingHost(int seed) : base(seed) { }

        public readonly ManualResetEventSlim Entered = new();
        public readonly ManualResetEventSlim Proceed = new();
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        /// <summary>True when the test never released the override, which then went on by itself.</summary>
        public bool TimedOut { get; private set; }

        public override int Transform(int x)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                Entered.Set();
                // Never throws: an exception escaping an override Swift called ends the process.
                TimedOut = !Proceed.Wait(30_000);
            }
            return base.Transform(x) + 1000;
        }
    }

    // A host overriding transform with Swift's own plus 1000, on seed 3 and x 5: (5 + 10) * 2 + 1000 + 3.
    private const int BaseCallingOverrideResult = 1033;

    /// <summary>Throws from its own constructor body, after the base constructor activated dispatch.</summary>
    private sealed class ThrowingHost : OverrideHost
    {
        public ThrowingHost(int seed) : base(seed) => throw new InvalidOperationException("constructor body failed");

        public override int Transform(int x) => 1000;
    }

    /// <summary>A C# subclass of a bound subclass: overrides an inherited hook and the subclass's own.</summary>
    private sealed class ChildOverride : OverrideHostChild
    {
        public ChildOverride(int seed) : base(seed) { }

        public override int Adjust(int x) => base.Adjust(x) + 100;

        public override int GetExtra() => base.GetExtra() * 10;
    }

    public void TestReferenceHeldAcrossCollection_KeepsReachingTheOverride()
    {
        var live = OverrideHost.Live;
        using (var driver = new OverrideHostDriver())
        {
            var host = new ConstantHost(seed: 3);
            driver.Store(host);
            ForceCollection();

            AssertEqual(OverrideResult, driver.RunStored(5), "a held object must keep reaching its override after collections");
            GC.KeepAlive(host);
            host.Dispose();
            driver.Clear();
        }
        AssertEqual(live, OverrideHost.Live, "every Swift host must be deinitialized again");
    }

    public void TestCollectedWithoutDispose_IsReportedNamingTheMember()
    {
        var live = OverrideHost.Live;
        string? report = null;
        SwiftOverrideRegistry.CollectedPeerDiagnosticForTesting = message => report = message;
        try
        {
            using var driver = new OverrideHostDriver();
            var weak = StoreUnreferencedHost(driver, keepAlive: false);
            AssertTrue(CollectUntilDead(weak), "the unreferenced C# object must be collectable");

            var result = driver.RunStored(5);

            AssertNotNull(report, "Swift's call of a collected object's override must be reported");
            AssertContains("transform(", report!, "the report must name the member");
            AssertContains(nameof(ConstantHost), report!, "the report must name the C# subclass");
            AssertContains("KeepAliveUntilDisposed", report!, "the report must name the remedy");
            AssertEqual(SwiftResult, result, "past the test seam, the call runs Swift's implementation");
            driver.Clear();
        }
        finally
        {
            SwiftOverrideRegistry.CollectedPeerDiagnosticForTesting = null;
        }
        AssertTrue(WaitForLive(live), "every Swift host must be deinitialized again");
    }

    public void TestArgumentOfASwiftCall_StaysReachableAcrossItsCallbacks()
    {
        var live = OverrideHost.Live;
        string? report = null;
        SwiftOverrideRegistry.CollectedPeerDiagnosticForTesting = message => report = message;
        try
        {
            // Only the call's argument references the object while Swift calls its override twice.
            var result = 0;
            OnThread(() => result = OverrideHostDriver.CallAdjustTwice(new CollectingHost(seed: 3), 5));

            AssertTrue(report == null, $"an argument of a running call must not be taken for collected: {report}");
            AssertEqual(2005, result, "both of Swift's calls must reach the override");
        }
        finally
        {
            SwiftOverrideRegistry.CollectedPeerDiagnosticForTesting = null;
        }
        AssertTrue(WaitForLive(live), "every Swift host must be deinitialized again");
    }

    public void TestClosingTheHandleDirectly_EndsDispatchLikeDispose()
    {
        var live = OverrideHost.Live;
        using (var driver = new OverrideHostDriver())
        {
            var host = new ConstantHost(seed: 3);
            driver.Store(host);
            AssertEqual(OverrideResult, driver.RunStored(5), "before the handle closes, Swift reaches the override");

            // The handle is public: closing it is a dispose path that bypasses the object's Dispose.
            host.Payload.Close();
            AssertEqual(SwiftResult, driver.RunStored(5), "after the handle closes, Swift's calls run Swift's implementation");
            host.Dispose();
            AssertEqual(SwiftResult, driver.RunStored(5), "a second dispose leaves Swift's implementation in place");
            GC.KeepAlive(host);
            driver.Clear();
        }
        AssertTrue(WaitForLive(live), "every Swift host must be deinitialized again");
    }

    public void TestDeinitializerCallingAHook_RunsSwiftsImplementationAfterDispose()
    {
        var host = new FarewellOverride();
        AssertEqual(1000, host.GetFarewell(), "a managed call reaches the override");

        // Dispose releases the only reference: Swift's deinitializer calls the hook on the bridge
        // instance while it is torn down, after dispatch ended.
        host.Dispose();

        AssertEqual(7, OverrideFarewell.LastFarewell, "the deinitializer's call must run Swift's implementation");
        AssertEqual(1, host.Calls, "the override must not be reached after Dispose");
    }

    public void TestDeinitializerCallingAHook_RunsSwiftsImplementationAfterCollection()
    {
        string? report = null;
        SwiftOverrideRegistry.CollectedPeerDiagnosticForTesting = message => report = message;
        try
        {
            var deinitialized = OverrideFarewell.Deinitialized;
            // The C# object is the only owner: finalizing it releases the Swift instance, whose
            // deinitializer calls the hook while nothing is left to dispatch it to.
            var weak = DropFarewell();
            AssertTrue(CollectUntilDead(weak), "the unreferenced C# object must be collectable");
            for (var i = 0; i < 10 && OverrideFarewell.Deinitialized == deinitialized; i++)
                ForceCollection();

            AssertTrue(OverrideFarewell.Deinitialized > deinitialized, "finalizing the only owner must deinitialize the Swift instance");
            AssertTrue(report == null, $"a deinitializer's call must not be taken for a call of a collected object's override: {report}");
            AssertEqual(7, OverrideFarewell.LastFarewell, "the deinitializer's call must run Swift's implementation");
        }
        finally
        {
            SwiftOverrideRegistry.CollectedPeerDiagnosticForTesting = null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference DropFarewell()
    {
        var host = new FarewellOverride();
        AssertEqual(1000, host.GetFarewell(), "a managed call reaches the override");
        return new WeakReference(host);
    }

    public void TestKeepAliveUntilDisposed_KeepsAnUnreferencedObjectUntilDispose()
    {
        var live = OverrideHost.Live;
        using var driver = new OverrideHostDriver();
        var weak = StoreUnreferencedHost(driver, keepAlive: true);
        AssertFalse(CollectUntilDead(weak), "KeepAliveUntilDisposed must keep the object alive");

        AssertEqual(OverrideResult, driver.RunStored(5), "the kept object must keep reaching its override");

        // Swift hands back the same C# object, which is how code that kept no reference disposes it.
        AssertTrue(DisposeStored(driver), "Swift must hand back the C# object it holds");
        AssertEqual(SwiftResult, driver.RunStored(5), "after Dispose, Swift's calls run Swift's implementation");
        AssertTrue(CollectUntilDead(weak), "after Dispose the object must be collectable again");

        driver.Clear();
        AssertTrue(WaitForLive(live), "every Swift host must be deinitialized again");
    }

    public void TestKeepAliveUntilDisposed_IsFalseWhenNothingIsDispatched()
    {
        using var plain = new OverrideHost(seed: 1);
        AssertFalse(SwiftOverrides.KeepAliveUntilDisposed(plain), "an object with no dispatched override has nothing to keep");

        var host = new ConstantHost(seed: 1);
        host.Dispose();
        AssertFalse(SwiftOverrides.KeepAliveUntilDisposed(host), "a disposed object must not be kept");
    }

    public void TestDisposeInsideTheOverride_EndsDispatchWithoutDeadlock()
    {
        var live = OverrideHost.Live;
        using (var driver = new OverrideHostDriver())
        {
            var host = new SelfDisposingHost(seed: 3);
            driver.Store(host);

            AssertEqual(OverrideResult, driver.RunStored(5), "the override that disposes must still return its value");
            AssertEqual(SwiftResult, driver.RunStored(5), "the next Swift call must run Swift's implementation");
            AssertEqual(1, host.Calls, "the disposed override must not be reached again");
            driver.Clear();
        }
        AssertEqual(live, OverrideHost.Live, "every Swift host must be deinitialized again");
    }

    public void TestDisposeInsideTheOverride_ThenItsBaseCall_StillReachesSwift()
    {
        var live = OverrideHost.Live;
        using (var driver = new OverrideHostDriver())
        {
            var host = new SelfDisposingBaseHost(seed: 3);
            driver.Store(host);
            var self = host.Payload.DangerousGetHandle();
            var retained = Arc.RetainCount(self);

            AssertEqual(BaseCallingOverrideResult, driver.RunStored(5),
                "the override that disposed its own object must still reach Swift's implementation through base");
            AssertEqual(retained - 1, Arc.RetainCount(self), "the C# reference must be released exactly once, when the override returns");
            AssertEqual(SwiftResult, driver.RunStored(5), "the next Swift call must run Swift's implementation");
            AssertEqual(1, host.Calls, "the disposed override must not be reached again");
            AssertThrows<ObjectDisposedException>(() => host.RunTemplate(5), "once the override returned, the object is disposed");
            driver.Clear();
        }
        AssertTrue(WaitForLive(live), "every Swift host must be deinitialized again");
    }

    public void TestDisposeFromAnotherThreadDuringTheOverride_ReleasesOnceItReturns()
    {
        var live = OverrideHost.Live;
        using (var driver = new OverrideHostDriver())
        {
            var host = new BlockingHost(seed: 3);
            driver.Store(host);
            var self = host.Payload.DangerousGetHandle();
            var retained = Arc.RetainCount(self);

            // Swift calls the override on another thread, which blocks inside it.
            var call = Task.Run(() => driver.RunStored(5));
            OverrideHost? fetched = null;
            try
            {
                AssertTrue(host.Entered.Wait(30_000), "Swift must reach the override");

                host.Dispose();

                AssertEqual(SwiftResult, driver.RunStored(5),
                    "a call Swift makes after Dispose runs Swift's implementation, while the earlier override still runs");
                fetched = driver.Stored;
                AssertTrue(fetched is not null && !ReferenceEquals(host, fetched),
                    "Swift handing the instance back after Dispose must get a new wrapper, not the disposed one");
            }
            finally
            {
                // Released whatever happened, so the blocked override never outlives the test.
                host.Proceed.Set();
            }
            AssertTrue(call.Wait(30_000), "the blocked override must return");
            AssertFalse(host.TimedOut, "the override must have been released by the test");
            AssertEqual(BaseCallingOverrideResult, call.Result,
                "the running override's base call must reach Swift after another thread disposed the object");
            AssertEqual(SwiftResult, fetched!.RunTemplate(5), "the new wrapper stays usable once the override returned");
            fetched.Dispose();
            AssertEqual(retained - 1, Arc.RetainCount(self), "the C# reference must be released exactly once, when the override returns");
            AssertEqual(1, host.Calls, "the disposed override must not be reached again");
            AssertThrows<ObjectDisposedException>(() => host.RunTemplate(5), "once the override returned, the object is disposed");
            driver.Clear();
        }
        AssertTrue(WaitForLive(live), "every Swift host must be deinitialized again");
    }

    public void TestConcurrentCallsAndDispose_EachCallRunsOneImplementation()
    {
        var counter = new ConstantCounter();
        using var box = new OverrideCounterBox(counter);
        var unexpected = 0;
        var overrides = 0;
        var disposed = 0;
        var callers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            // Keep calling until well past the Dispose, so calls straddle it on every thread.
            for (var after = 0; after < 200; )
            {
                var r = box.Run(5);
                if (r == 1001)
                    Interlocked.Increment(ref overrides);
                else if (r != 6)
                    Interlocked.Increment(ref unexpected);
                if (Volatile.Read(ref disposed) != 0)
                    after++;
            }
        })).ToArray();
        AssertTrue(SpinWait.SpinUntil(() => Volatile.Read(ref overrides) > 0, 10_000), "Swift must reach the override before the Dispose");
        counter.Dispose();
        Volatile.Write(ref disposed, 1);
        AssertTrue(Task.WaitAll(callers, 30_000), "no call may hang across the Dispose");

        AssertEqual(0, unexpected, "every call must run either the override or Swift's implementation");
        AssertEqual(6, box.Run(5), "after Dispose, Swift's calls run Swift's implementation");
    }

    public void TestThrowingConstructor_LeavesNoHostBehind()
    {
        var live = OverrideHost.Live;
        var threw = false;
        // On a thread that then ends, so no stack slot keeps the half-constructed object alive.
        var thread = new Thread(() =>
        {
            try
            {
                _ = new ThrowingHost(seed: 3);
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }
        });
        thread.Start();
        thread.Join();
        AssertTrue(threw, "the constructor's exception must reach the caller");
        AssertTrue(WaitForLive(live), "the half-constructed object's Swift host must be released");
    }

    public void TestInitializerCallsAHookAndEscapes_RunsSwiftUntilConstructed()
    {
        var live = OverrideHost.Live;
        using (var host = new ConstantHost(seed: 3, registering: true))
        {
            AssertEqual(22, host.InitialTransform, "a hook called during Swift's initializer must run Swift's implementation");
            AssertEqual(OverrideResult, OverrideHost.RunRegistered(5), "once constructed, the escaped instance must reach the override");
            OverrideHost.ClearRegistered();
        }
        AssertEqual(live, OverrideHost.Live, "every Swift host must be deinitialized again");
    }

    public void TestBoundDescendant_DispatchesInheritedAndOwnHooks()
    {
        var live = OverrideHost.Live;
        using (var host = new ChildOverride(seed: 3))
        {
            // T → Swift transform (S) → C# Adjust → Swift child adjust → Swift base adjust (A):
            // (5 + 10 + 1 + 100) * 2 + 3.
            AssertEqual(235, OverrideHostDriver.Run(host, 5), "Swift must reach the override of the hook the bound subclass overrides");
            AssertEqual("TSA", host.SwiftTrace, "each Swift implementation must run exactly once");
            AssertEqual(30, host.RunExtra(), "Swift must reach the override of the subclass's own hook");
        }
        using (var plainChild = new OverrideHostChild(seed: 3))
            AssertEqual(35, OverrideHostDriver.Run(plainChild, 5), "an instance of the bound subclass itself runs Swift");
        AssertEqual(live, OverrideHost.Live, "every Swift host must be deinitialized again");
    }

    public void TestHiddenLibrarySubclass_StaysInSwift()
    {
        using var hidden = OverrideHost.MakeHidden(seed: 3);

        AssertEqual(508, OverrideHostDriver.Run(hidden, 5), "the library's own subclass must run its Swift override");
        AssertEqual(505, hidden.Transform(5), "a C# call must reach the library subclass's override too");
    }

    public void TestTwoSubclassesLiveTogether_EachReachesItsOwnOverrides()
    {
        using var constant = new ConstantHost(seed: 3);
        using var child = new ChildOverride(seed: 3);
        using var plain = new OverrideHost(seed: 3);

        for (var i = 0; i < 3; i++)
        {
            AssertEqual(OverrideResult, OverrideHostDriver.Run(constant, 5), "the first subclass must reach its override");
            AssertEqual(235, OverrideHostDriver.Run(child, 5), "the second subclass must reach its own overrides");
            AssertEqual(SwiftResult, OverrideHostDriver.Run(plain, 5), "the bound class must stay in Swift");
            child.ClearTrace();
            plain.ClearTrace();
        }
    }

    // ==================== String crossings ====================

    /// <summary>Calls Swift's implementation and returns text of its own.</summary>
    private sealed class SuffixLabeler : OverrideLabeler
    {
        public SuffixLabeler() : base("leak") { }

        public override string Decorate(string text) => base.Decorate(text) + "é";
    }

    /// <summary>
    /// Each of Swift's calls of a String hook copies the argument to the override, which passes it
    /// back to Swift's implementation, takes Swift's result and returns a String of its own for
    /// Swift to take. None of those copies may outlive its call: with one leaked, every measured
    /// batch grows the native footprint by at least the batch's text. The text is longer than the
    /// small-string form, so each crossing allocates.
    /// </summary>
    [Slow]
    public void TestStringHookCrossings_LeaveNothingBehind()
    {
        const int WarmupCount = 50_000;
        const int MeasuredCount = 200_000;
        const int MeasuredBatches = 3;
        // A leak of any one crossing is at least 40 bytes a call, 8 MB a batch.
        const long GrowthBoundBytes = 4 * 1024 * 1024;

        var live = OverrideLabeler.Live;
        var text = string.Concat(Enumerable.Repeat("crossing-ü-", 4));
        var expected = "leak<" + text + ">é";
        using (var labeler = new SuffixLabeler())
        {
            AssertEqual(WarmupCount, labeler.DecorateRepeatedly(text, WarmupCount, expected),
                "warmup: every call must reach the override and round-trip the text");
            ForceCollection();

            var growths = new List<long>(MeasuredBatches);
            for (var batch = 0; batch < MeasuredBatches; batch++)
            {
                labeler.ClearTrace();
                var before = MemoryManagement.BorrowedCallbackArgLeakProbeTests.NativeFootprint.TryGetPhysFootprintBytes();
                var matches = labeler.DecorateRepeatedly(text, MeasuredCount, expected);
                ForceCollection();
                var after = MemoryManagement.BorrowedCallbackArgLeakProbeTests.NativeFootprint.TryGetPhysFootprintBytes();
                AssertEqual(MeasuredCount, matches, $"batch {batch + 1}: every call must round-trip the text");
                if (before <= 0 || after <= 0)
                    break;
                growths.Add(after - before);
                if (after - before < GrowthBoundBytes && !TestRunFlags.Lifetime)
                    break;
            }

            if (growths.Count > 0)
            {
                TestLogger.Info($"String hook crossings: footprint growth per {MeasuredCount}-call batch [{string.Join(", ", growths.Select(g => $"{g / 1024} KiB"))}]");
                AssertTrue(growths.Min() < GrowthBoundBytes,
                    $"no String crossing may leak: the footprint grew at least {growths.Min() / 1024} KiB in each batch of {MeasuredCount} calls");
            }
            else
            {
                TestLogger.Info("String hook crossings: phys_footprint unavailable; the leak bound was skipped");
            }
        }

        AssertTrue(WaitForLabelers(live), "the labeler must be deinitialized once disposed");
    }

    private static bool WaitForLabelers(int expected)
    {
        for (var i = 0; i < 10 && OverrideLabeler.Live != expected; i++)
            ForceCollection();
        return OverrideLabeler.Live == expected;
    }

    /// <summary>
    /// Creates a host on a thread that then ends, hands it to Swift, and keeps no reference, so no
    /// stack slot can keep it alive.
    /// </summary>
    private static WeakReference StoreUnreferencedHost(OverrideHostDriver driver, bool keepAlive)
    {
        WeakReference? weak = null;
        var thread = new Thread(() =>
        {
            var host = new ConstantHost(seed: 3);
            if (keepAlive && !SwiftOverrides.KeepAliveUntilDisposed(host))
                throw new InvalidOperationException("KeepAliveUntilDisposed refused a dispatched object");
            driver.Store(host);
            weak = new WeakReference(host);
        });
        thread.Start();
        thread.Join();
        return weak!;
    }

    private void AssertContains(string expected, string actual, string message) =>
        AssertTrue(actual.Contains(expected, StringComparison.Ordinal), $"{message}: \"{actual}\" lacks \"{expected}\"");

    /// <summary>Runs on another thread, so no slot of the caller's frame holds what it creates.</summary>
    private static void OnThread(Action action)
    {
        var thread = new Thread(() => action());
        thread.Start();
        thread.Join();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool DisposeStored(OverrideHostDriver driver)
    {
        if (driver.Stored is not ConstantHost stored)
            return false;
        stored.Dispose();
        return true;
    }

    private static bool WaitForLive(int expected)
    {
        for (var i = 0; i < 10 && OverrideHost.Live != expected; i++)
            ForceCollection();
        return OverrideHost.Live == expected;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CollectUntilDead(WeakReference weak)
    {
        for (var i = 0; i < 10 && weak.IsAlive; i++)
            ForceCollection();
        return !weak.IsAlive;
    }

    private static void ForceCollection()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
