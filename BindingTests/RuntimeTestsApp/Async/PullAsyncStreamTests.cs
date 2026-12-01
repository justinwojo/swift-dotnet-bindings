// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Async;

/// <summary>
/// Stream properties enumerate by pulling. The getter reaches nothing in Swift, each enumeration
/// reads the property afresh, each <c>MoveNextAsync</c> asks Swift for one element, and a slow
/// consumer leaves buffering to the Swift sequence's own policy instead of a managed channel.
/// </summary>
public class PullAsyncStreamTests : TestBase
{
    public PullAsyncStreamTests(TestResults results) : base(results) { }

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        for (int attempt = 0; attempt < 500 && !condition(); attempt++)
            await Task.Delay(10);
        if (!condition())
            throw new AssertionException($"timed out waiting until {what}");
    }

    /// <summary>
    /// Reading a stream property many times and enumerating none of the results must not reach
    /// Swift: no property read, no stream, no iterator, no step. A getter that started a producer
    /// held one task and one unbounded channel per read.
    /// </summary>
    public void TestNeverEnumeratedReadsReachNothing()
    {
        using var source = new PullStreamSource();
        int iterators = SwiftPullAsyncStream.LiveIteratorCount;
        int steps = SwiftPullAsyncStream.LiveStepCount;

        for (int i = 0; i < 500; i++)
        {
            _ = source.Counted;
            _ = source.NewestOnly;
            _ = source.Silent;
        }

        AssertEqual(0, source.Reads, "a stream property read and never enumerated must not read the Swift property");
        AssertEqual(0, source.LiveStreams, "a stream property read and never enumerated must not create a Swift stream");
        AssertEqual(iterators, SwiftPullAsyncStream.LiveIteratorCount, "no Swift iterator may be opened");
        AssertEqual(steps, SwiftPullAsyncStream.LiveStepCount, "no pull step may be started");
    }

    /// <summary>
    /// An unfolding stream produces an element only when it is asked for, so after each
    /// <c>MoveNextAsync</c> Swift has produced exactly as many elements as the consumer took.
    /// </summary>
    public async Task TestEachMoveNextProducesOneElement()
    {
        using var source = new PullStreamSource();
        var enumerator = source.Counted.GetAsyncEnumerator();
        try
        {
            AssertEqual(0, source.Produced, "nothing is produced before the first MoveNextAsync");
            AssertTrue(await WithTimeout(enumerator.MoveNextAsync().AsTask(), DefaultAsyncTimeout), "first element");
            AssertEqual(1, enumerator.Current, "first element value");
            AssertEqual(1, source.Produced, "one MoveNextAsync must produce one element, not drain the sequence");
            AssertTrue(await WithTimeout(enumerator.MoveNextAsync().AsTask(), DefaultAsyncTimeout), "second element");
            AssertEqual(2, enumerator.Current, "second element value");
            AssertEqual(2, source.Produced, "two MoveNextAsync calls must produce two elements");
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
        AssertEqual(1, source.Reads, "one enumeration reads the property once");
    }

    /// <summary>
    /// The property value is a description of the sequence, not a one-shot channel: enumerating
    /// the same value twice reads the property twice and yields the whole sequence each time.
    /// </summary>
    public async Task TestSameValueEnumeratedTwiceYieldsTheSequenceTwice()
    {
        using var source = new PullStreamSource();
        var stream = source.Counted;

        var first = await WithTimeout(Collect(stream), DefaultAsyncTimeout);
        var second = await WithTimeout(Collect(stream), DefaultAsyncTimeout);

        AssertEqual("1,2,3", string.Join(",", first), "first enumeration");
        AssertEqual("1,2,3", string.Join(",", second), "second enumeration of the same value");
        AssertEqual(2, source.Reads, "each enumeration reads the property afresh");
    }

    /// <summary>
    /// Two reads enumerated in lockstep are independent Swift streams: each sees the whole sequence.
    /// </summary>
    public async Task TestTwoReadsEnumerateIndependently()
    {
        using var source = new PullStreamSource();
        var a = source.Counted.GetAsyncEnumerator();
        var b = source.Counted.GetAsyncEnumerator();
        var seenA = new List<int>();
        var seenB = new List<int>();
        try
        {
            while (true)
            {
                bool movedA = await WithTimeout(a.MoveNextAsync().AsTask(), DefaultAsyncTimeout);
                bool movedB = await WithTimeout(b.MoveNextAsync().AsTask(), DefaultAsyncTimeout);
                AssertEqual(movedA, movedB, "both reads must end together");
                if (!movedA)
                    break;
                seenA.Add(a.Current);
                seenB.Add(b.Current);
            }
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }

        AssertEqual("1,2,3", string.Join(",", seenA), "first read");
        AssertEqual("1,2,3", string.Join(",", seenB), "second read");
        AssertEqual(2, source.Reads, "two enumerations, two reads");
        AssertEqual(6, source.Produced, "each read produced its own three elements");
    }

    /// <summary>
    /// A stored stream property hands every read the same Swift sequence, and Swift traps when two
    /// tasks wait in its <c>next()</c> at once. Two enumerators of one read therefore take turns:
    /// the second's step starts only once the first's has an element.
    /// </summary>
    public async Task TestTwoEnumeratorsOfAStoredStreamTakeTurns()
    {
        using var source = new PullStreamSource();
        var stream = source.Shared;
        var first = stream.GetAsyncEnumerator();
        var second = stream.GetAsyncEnumerator();
        try
        {
            var firstStep = first.MoveNextAsync().AsTask();
            var secondStep = second.MoveNextAsync().AsTask();
            source.PushShared(1);
            source.PushShared(2);
            AssertTrue(await WithTimeout(firstStep, DefaultAsyncTimeout), "first enumerator's element");
            AssertTrue(await WithTimeout(secondStep, DefaultAsyncTimeout), "second enumerator's element");
            AssertEqual("1,2", string.Join(",", new[] { first.Current, second.Current }.Order()),
                "the two enumerators share the stored sequence's elements");

            var firstEnd = first.MoveNextAsync().AsTask();
            var secondEnd = second.MoveNextAsync().AsTask();
            source.FinishShared();
            AssertFalse(await WithTimeout(firstEnd, DefaultAsyncTimeout), "first enumerator sees the end");
            AssertFalse(await WithTimeout(secondEnd, DefaultAsyncTimeout), "second enumerator sees the end");
        }
        finally
        {
            await first.DisposeAsync();
            await second.DisposeAsync();
        }
    }

    /// <summary>
    /// A consumer slower than its producer gets what the Swift sequence's buffering policy keeps.
    /// The stream keeps only its newest element, so after a burst of 100 the consumer sees at most
    /// the element that met its pending request and then 100. A managed channel that drained the
    /// sequence as fast as Swift produced would hand the consumer all 100.
    /// </summary>
    public async Task TestSlowConsumerGetsTheSwiftBufferingPolicy()
    {
        using var source = new PullStreamSource();
        int steps = SwiftPullAsyncStream.LiveStepCount;
        var enumerator = source.NewestOnly.GetAsyncEnumerator();
        var collected = new List<int>();
        try
        {
            var first = enumerator.MoveNextAsync().AsTask();
            await WaitUntil(() => source.BufferedStreamReady, "the Swift stream exists");

            source.Burst(100);
            source.FinishBuffered();

            if (await WithTimeout(first, DefaultAsyncTimeout))
                collected.Add(enumerator.Current);
            while (await WithTimeout(enumerator.MoveNextAsync().AsTask(), DefaultAsyncTimeout))
                collected.Add(enumerator.Current);
        }
        finally
        {
            await enumerator.DisposeAsync();
        }

        AssertTrue(collected.Count is >= 1 and <= 2,
            $"bufferingNewest(1) must drop the burst the consumer did not ask for; got {collected.Count} elements: [{string.Join(",", collected)}]");
        AssertEqual(100, collected[^1], "the newest element survives");
        await WaitUntil(() => SwiftPullAsyncStream.LiveStepCount == steps, "every pull step completed");
    }

    /// <summary>
    /// Cancelling the token of a <c>MoveNextAsync</c> that waits on a stream that never yields
    /// cancels the Swift step, which ends the Swift stream (its termination handler runs) and
    /// surfaces as <see cref="OperationCanceledException"/>.
    /// </summary>
    public async Task TestCancellingAPendingMoveNextEndsTheSwiftStream()
    {
        using var source = new PullStreamSource();
        int steps = SwiftPullAsyncStream.LiveStepCount;
        using var cts = new CancellationTokenSource();
        var enumerator = source.Silent.GetAsyncEnumerator(cts.Token);
        bool cancelled = false;
        try
        {
            var pending = enumerator.MoveNextAsync().AsTask();
            await WaitUntil(() => source.LiveStreams == 1, "the Swift stream exists");
            AssertFalse(pending.IsCompleted, "a stream that never yields leaves MoveNextAsync pending");

            cts.Cancel();
            try
            {
                await WithTimeout(pending, DefaultAsyncTimeout);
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

        AssertTrue(cancelled, "a cancelled MoveNextAsync must throw OperationCanceledException");
        await WaitUntil(() => source.LiveStreams == 0, "the Swift stream terminated");
        await WaitUntil(() => SwiftPullAsyncStream.LiveStepCount == steps, "the cancelled step completed");
    }

    /// <summary>
    /// Disposing an enumerator mid-sequence releases the Swift iterator, which ends the Swift
    /// stream even though the producer still holds its continuation.
    /// </summary>
    public async Task TestDisposingTheEnumeratorEndsTheSwiftStream()
    {
        using var source = new PullStreamSource();
        int iterators = SwiftPullAsyncStream.LiveIteratorCount;
        var enumerator = source.NewestOnly.GetAsyncEnumerator();

        var first = enumerator.MoveNextAsync().AsTask();
        await WaitUntil(() => source.BufferedStreamReady, "the Swift stream exists");
        source.Burst(1);
        AssertTrue(await WithTimeout(first, DefaultAsyncTimeout), "first element");
        AssertEqual(1, enumerator.Current, "first element value");
        AssertEqual(1, source.LiveStreams, "the stream is live while enumerated");

        await enumerator.DisposeAsync();

        AssertEqual(iterators, SwiftPullAsyncStream.LiveIteratorCount, "disposing the enumerator releases its Swift iterator");
        await WaitUntil(() => source.LiveStreams == 0, "the Swift stream terminated");
    }

    /// <summary>
    /// Disposing an enumerator while its step still waits in Swift, with no token to cancel it,
    /// cancels that step: otherwise its task, the iterator it holds and the step's handle stay
    /// alive until a stream that never yields yields.
    /// </summary>
    public async Task TestDisposingDuringAPendingMoveNextEndsTheSwiftStream()
    {
        using var source = new PullStreamSource();
        int steps = SwiftPullAsyncStream.LiveStepCount;
        var enumerator = source.Silent.GetAsyncEnumerator();

        var pending = enumerator.MoveNextAsync().AsTask();
        await WaitUntil(() => source.LiveStreams == 1, "the Swift stream exists");
        AssertFalse(pending.IsCompleted, "a stream that never yields leaves MoveNextAsync pending");

        await enumerator.DisposeAsync();

        AssertFalse(await WithTimeout(pending, DefaultAsyncTimeout), "the cancelled step ends the enumeration");
        await WaitUntil(() => SwiftPullAsyncStream.LiveStepCount == steps, "the pending step completed");
        await WaitUntil(() => source.LiveStreams == 0, "the Swift stream terminated");
    }

    private static async Task<List<int>> Collect(IAsyncEnumerable<int> stream)
    {
        var collected = new List<int>();
        await foreach (var value in stream)
            collected.Add(value);
        return collected;
    }
}
