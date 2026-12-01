// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Async;

/// <summary>
/// Ownership regression coverage for <c>SwiftPullAsyncStream&lt;T&gt;.DeliverElement</c>. The Swift
/// pull step passes each element through <c>withUnsafePointer(to: element)</c> — a BORROWED pointer
/// valid only for the callback — and drops its own <c>+1</c> on the element when the step returns.
/// The element escapes into <c>Current</c>, so <c>DeliverElement</c> must copy out an INDEPENDENT
/// reference during the callback (via <c>SwiftMarshal.ExtractCopiedValue</c>), not alias or
/// bitwise-move the borrowed slot. The last four tests cover the native state each enumeration
/// holds: one handle per pending step and one Swift iterator per open enumerator.
///
/// Each fixture drives one of the three ownership shapes the borrowed-slot escape used to break:
/// <list type="bullet">
///   <item><b>class element</b> (<c>TrackedRef</c>): the payload word IS the object pointer; the fix
///   dereferences and <c>Arc.Retain</c>s it. The pre-fix bare marshal stored the soon-dead slot address
///   as the handle, so reading <c>.Tag</c> returned garbage / faulted and the wrapper dangled.</item>
///   <item><b>non-frozen struct</b> (<c>TrackedRefStruct</c>, ADOPT/SafeHandle): the fix copies into an
///   independent buffer the wrapper adopts. The pre-fix marshal adopted the borrowed slot the Swift
///   closure frees on return → use-after-free / double-free.</item>
///   <item><b>large heap String</b> (move-on-construction): the fix takes a value-witness <c>+1</c>
///   before the bitwise move. The pre-fix marshal moved a borrowed <c>+0</c> as if it were a
///   transferred <c>+1</c> → double-release of the shared storage.</item>
/// </list>
///
/// For the tracked element types the probe is a hard count: after a full drain plus disposal of the
/// extracted wrappers, the tracked live-count must return to zero (every element allocated by the
/// stream released exactly once). For the String stream the round-tripped value plus survival of the
/// extract+dispose cycle is the signal (an over-release surfaces as a crash).
/// </summary>
public class AsyncStreamOwnershipTests : TestBase
{
    public AsyncStreamOwnershipTests(TestResults results) : base(results) { }

    private static void DrainFinalizers()
    {
        for (int i = 0; i < 4; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        GC.Collect();
    }

    /// <summary>
    /// Class element: <c>DeliverElement</c> must dereference the borrowed slot to the object pointer and take
    /// an independent <c>Arc.Retain</c>. Reading <c>.Tag</c> off each drained wrapper asserts the handle
    /// is the real object (not the slot address); the post-drain live-count of zero asserts the retain is
    /// balanced by the wrapper's dispose with no leak and no over-release.
    /// </summary>
    public void TestAsyncStreamClassElement_DerefsAndRetains()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        using (var source = new TrackedRefStreamSource())
        {
            // Drained on an isolated thread that exits before the leak assertion, so a stale stack
            // slot of the draining thread cannot pin a dead element wrapper.
            var tags = LifetimeTracker.RunIsolated(() =>
                WithTimeout(DrainTrackedRefTagsAsync(source), DefaultAsyncTimeout));

            AssertEqual(3, tags.Count, "AsyncStream<TrackedRef> must yield 3 class elements");
            AssertTrue(tags[0] == 1 && tags[1] == 2 && tags[2] == 3,
                $"AsyncStream<TrackedRef> tags must round-trip [1,2,3]; got [{string.Join(",", tags)}]");
        }

        DrainFinalizers();
        LifetimeTracker.AssertLiveCount(0,
            "AsyncStream<TrackedRef> drain must deref+retain each class element and release it exactly once");
        TestLogger.Info("AsyncStream<class>: 3 elements deref+retained, tags correct, ARC balanced to 0");
    }

    /// <summary>
    /// Non-frozen struct element (ADOPT/SafeHandle): <c>DeliverElement</c> must copy into an independent
    /// buffer the wrapper adopts, never the borrowed slot the Swift closure frees on return. Reading
    /// <c>.Value</c> exercises the adopted buffer; the post-drain live-count of zero asserts the embedded
    /// <c>TrackedRef</c> is released exactly once (a borrowed-slot adopt would UAF or double-free).
    /// </summary>
    public void TestAsyncStreamNonFrozenStructElement_DoesNotAdoptBorrowedSlot()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        using (var source = new TrackedRefStreamSource())
        {
            // Drained on an isolated thread that exits before the leak assertion (see the class-element test).
            var values = LifetimeTracker.RunIsolated(() =>
                WithTimeout(DrainTrackedStructValuesAsync(source), DefaultAsyncTimeout));

            AssertEqual(3, values.Count, "AsyncStream<TrackedRefStruct> must yield 3 struct elements");
            AssertTrue(values[0] == 1 && values[1] == 2 && values[2] == 3,
                $"AsyncStream<TrackedRefStruct> values must round-trip [1,2,3]; got [{string.Join(",", values)}]");
        }

        DrainFinalizers();
        LifetimeTracker.AssertLiveCount(0,
            "AsyncStream<TrackedRefStruct> drain must copy into an independent buffer; the embedded ref releases once");
        TestLogger.Info("AsyncStream<non-frozen struct>: 3 elements copied (not borrowed-adopt), ARC balanced to 0");
    }

    /// <summary>
    /// Large heap-backed String element (move-on-construction): <c>DeliverElement</c> must take a
    /// value-witness <c>+1</c> before the bitwise move so the borrowed storage is not double-released.
    /// The strings exceed the 15-byte small-string inline limit, forcing heap storage with real ARC —
    /// small inline strings have no storage to over-release and would hide the bug. Correct round-trip
    /// values plus survival of the extract+dispose cycle is the signal.
    /// </summary>
    public async Task TestAsyncStreamLargeStringElement_DoesNotOverReleaseBorrow()
    {
        using var source = new TrackedRefStreamSource();

        var strings = await WithTimeout(Task.Run(async () =>
        {
            var collected = new List<string>();
            await foreach (var s in source.LongMessages)
            {
                collected.Add(s.ToString());
                s.Dispose();
            }
            return collected;
        }), DefaultAsyncTimeout);

        var expected = new[]
        {
            string.Concat(System.Linq.Enumerable.Repeat("alpha-", 8)) + "tail0",
            string.Concat(System.Linq.Enumerable.Repeat("bravo-", 8)) + "tail1",
            string.Concat(System.Linq.Enumerable.Repeat("charlie-", 8)) + "tail2",
        };

        AssertEqual(3, strings.Count, "AsyncStream<String> must yield 3 large-string elements");
        for (int i = 0; i < expected.Length; i++)
        {
            AssertEqual(expected[i], strings[i],
                $"AsyncStream<String> large element {i} must round-trip without over-releasing borrowed storage");
        }

        DrainFinalizers();
        TestLogger.Info("AsyncStream<large String>: 3 heap-backed elements round-tripped without over-release");
    }

    /// <summary>
    /// Native-state lifetime on a full drain. Each <c>MoveNextAsync</c> holds one step handle until its
    /// Swift callback runs, and each enumeration holds one Swift iterator box until its enumerator is
    /// disposed. <c>await foreach</c> disposes the enumerator, so after a drain both counts are back
    /// where they started: no step handle and no iterator outlives the enumeration that made it.
    /// </summary>
    public async Task TestAsyncStreamDrainReleasesEveryStepAndIterator_NoLeak()
    {
        using var source = new AsyncValueSource();
        int steps = SwiftPullAsyncStream.LiveStepCount;
        int iterators = SwiftPullAsyncStream.LiveIteratorCount;

        long sum = await WithTimeout(DrainCounts(source.Counts), DefaultAsyncTimeout);
        AssertEqual(60L, sum, "AsyncStream<Int32> Counts must drain 10+20+30 = 60");

        AssertEqual(iterators, SwiftPullAsyncStream.LiveIteratorCount,
            "await foreach disposes the enumerator, which must release its Swift iterator");
        await WaitForStepCount(steps, "every pull step of a drained stream must free its handle");
        TestLogger.Info("AsyncStream drain: every pull step and the Swift iterator released (no leak)");
    }

    /// <summary>
    /// Native-state lifetime on the producer-threw path. A throwing stream's <c>finish(throwing:)</c>
    /// reaches the step as the error callback, which faults that step and frees its handle; the
    /// enumerator disposed by the unwinding <c>await foreach</c> releases the iterator.
    /// </summary>
    public async Task TestThrowingStreamReleasesEveryStepAndIteratorAfterFault_NoLeak()
    {
        using var source = new ThrowingStreamSource();
        int steps = SwiftPullAsyncStream.LiveStepCount;
        int iterators = SwiftPullAsyncStream.LiveIteratorCount;

        var collected = new List<int>();
        bool threw = false;
        await WithTimeout(Task.Run(async () =>
        {
            try
            {
                await foreach (var v in source.ThrowingEvents)
                {
                    collected.Add(v);
                }
            }
            catch (global::Swift.Runtime.SwiftRuntimeException)
            {
                // Expected — the Swift producer threw; the fault rethrows at the boundary.
                threw = true;
            }
        }), DefaultAsyncTimeout);

        AssertEqual(3, collected.Count, "throwing stream must yield its 3 pre-fault elements");
        AssertTrue(threw, "the producer's error must rethrow at the boundary");
        AssertEqual(iterators, SwiftPullAsyncStream.LiveIteratorCount,
            "the faulted enumeration's iterator must be released");
        await WaitForStepCount(steps, "the faulted step must free its handle");
        TestLogger.Info("Throwing stream: faulted step and iterator released (no leak)");
    }

    /// <summary>
    /// Stopping the consumer stops the producer. Breaking out of the <c>await foreach</c> disposes the
    /// enumerator, which releases the Swift iterator; that terminates the stream, and the fixture's
    /// <c>onTermination</c> cancels its producer task. The proof is behavioural: <c>producedCount</c>
    /// freezes after the stop rather than climbing forever.
    /// </summary>
    public async Task TestCancellableStreamCancelStopsClimbingProducer()
    {
        using var source = new CancellableStreamSource();

        int consumed = 0;
        await WithTimeout(Task.Run(async () =>
        {
            await foreach (var v in source.ClimbingCounts)
            {
                consumed++;
                if (consumed >= 3)
                {
                    break; // disposing the enumerator releases the Swift iterator
                }
            }
        }), DefaultAsyncTimeout);

        AssertEqual(3, consumed, "must consume 3 climbing elements before stopping the producer");

        // Let the stop propagate (iterator release → onTermination → producer Task cancel), then
        // snapshot twice. A producer that ignored the stop would keep climbing across the two reads.
        await Task.Delay(200);
        int first = source.ProducedCount;
        await Task.Delay(250);
        int second = source.ProducedCount;

        AssertEqual(first, second,
            $"stopping the consumer must STOP the Swift producer (producedCount frozen), not leave it " +
            $"producing forever; was {first}, then {second} after a further 250ms");
        TestLogger.Info($"CancellableStream: producer halted at {first} after consumer stop (count frozen, not climbing)");
    }

    /// <summary>
    /// A <c>MoveNextAsync</c> parked on a producer that yields three elements and then suspends
    /// indefinitely has nothing to wake it but its token. Cancelling the token cancels the Swift step
    /// task through the cancellation registry; the step ends, its handle is freed, and the call throws
    /// <see cref="OperationCanceledException"/>. A step that only a new element could finish would hold
    /// its handle, and the enumeration's iterator, for as long as the producer stays parked.
    /// </summary>
    public async Task TestSuspendedStreamStepFreedAfterCancel_NoLeak()
    {
        using var source = new CancellableStreamSource();
        int steps = SwiftPullAsyncStream.LiveStepCount;
        int iterators = SwiftPullAsyncStream.LiveIteratorCount;
        using var cts = new CancellationTokenSource();
        var enumerator = source.SuspendingCounts.GetAsyncEnumerator(cts.Token);
        bool cancelled = false;
        try
        {
            for (int expected = 0; expected < 3; expected++)
            {
                AssertTrue(await WithTimeout(enumerator.MoveNextAsync().AsTask(), DefaultAsyncTimeout),
                    $"element {expected} of the suspending producer");
                AssertEqual(expected, enumerator.Current, $"element {expected} value");
            }

            var parked = enumerator.MoveNextAsync().AsTask();
            await Task.Delay(100);
            AssertFalse(parked.IsCompleted, "a producer parked with no next element leaves MoveNextAsync pending");
            AssertEqual(steps + 1, SwiftPullAsyncStream.LiveStepCount, "the parked step holds one handle");

            cts.Cancel();
            try
            {
                await WithTimeout(parked, DefaultAsyncTimeout);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
        }

        AssertTrue(cancelled, "cancelling the token must end the parked MoveNextAsync with OperationCanceledException");
        await WaitForStepCount(steps, "the cancelled step must free its handle");
        AssertEqual(iterators, SwiftPullAsyncStream.LiveIteratorCount, "disposing the enumerator releases its iterator");
        TestLogger.Info("Suspended stream: token cancel ended the parked step; step handle and iterator released (no leak)");
    }

    private async Task WaitForStepCount(int expected, string message)
    {
        // A step's handle is freed in the Swift callback that completes it, which can run just after
        // the awaiting consumer resumes; settle on a bounded budget.
        for (int attempt = 0; attempt < 200 && SwiftPullAsyncStream.LiveStepCount != expected; attempt++)
        {
            await Task.Delay(10);
        }
        AssertEqual(expected, SwiftPullAsyncStream.LiveStepCount, message);
    }

    private static async Task<List<int>> DrainTrackedRefTagsAsync(TrackedRefStreamSource source)
    {
        var collected = new List<int>();
        await foreach (var item in source.TrackedRefs)
        {
            collected.Add(item.Tag);
            item.Dispose();
        }
        return collected;
    }

    private static async Task<List<int>> DrainTrackedStructValuesAsync(TrackedRefStreamSource source)
    {
        var collected = new List<int>();
        await foreach (var item in source.TrackedStructs)
        {
            collected.Add(item.Value);
            item.Dispose();
        }
        return collected;
    }

    // Drains the stream via await foreach and returns the summed elements. Split out only so
    // WithTimeout can wrap the drain Task.
    private static async Task<long> DrainCounts(IAsyncEnumerable<int> stream)
    {
        long sum = 0;
        await foreach (var v in stream)
        {
            sum += v;
        }
        return sum;
    }
}
