// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Swift;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Each runtime disposer that releases a Swift or native resource releases it once: when Dispose is
/// re-entered from the release itself (a Swift deinit that calls back into C#), when two threads
/// dispose the same instance, and when Dispose and the finalizer both run.
/// </summary>
/// <remarks>
/// The escaping-closure tests use the runtime's real <c>_SBClosureCtx</c> box as the closure
/// context: its deinit calls back into C# (<see cref="SwiftClosureContext.ContextDestroyed"/>), which
/// is the re-entry a Swift deinit that reaches managed code produces.
/// </remarks>
[Collection(ReverseContextCollection.Name)]
public sealed class DisposeClaimTests
{
    private const int RaceInstances = 2000;

    // ---------------------------------------------------------------- SwiftEscapingClosure

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ClosureEntry() { }

    private static unsafe IntPtr ClosureFunction => (IntPtr)(delegate* unmanaged[Cdecl]<void>)&ClosureEntry;

    /// <summary>
    /// A closure received from Swift whose context is a fresh box: the closure holds the box's only
    /// reference, so its Dispose runs the box's deinit. <paramref name="payload"/> is the value the
    /// deinit hands to <see cref="SwiftClosureContext.ContextDestroyed"/>.
    /// </summary>
    private static SwiftEscapingClosure<Action> NewSwiftClosure(out IntPtr payload)
    {
        payload = GCHandle.ToIntPtr(GCHandle.Alloc(new object()));
        var box = SwiftClosureContext.TryAllocateBox(payload);
        Assert.True(box != IntPtr.Zero, SwiftClosureContext.RegistrationDiagnostic ?? "Native owner factory unavailable");
        var closure = SwiftEscapingClosure<Action>.FromSwift(ClosureFunction, box);
        SwiftClosureContext.ReleaseBox(box); // The closure's retain is now the only one.
        Assert.Equal(1, (int)Arc.RetainCount(box));
        return closure;
    }

    [Fact]
    public void EscapingClosure_DisposeReenteredFromTheContextDeinit_ReleasesOnce()
    {
        var closure = NewSwiftClosure(out var payload);
        int destroys = 0;
        Exception? reentered = null;
        bool validDuringRelease = true;
        void OnDestroyed(IntPtr ctx)
        {
            if (ctx != payload)
                return;
            destroys++;
            validDuringRelease = closure.IsValid;
            // The deinit calls back into C#, which disposes the same closure again.
            try { closure.Dispose(); }
            catch (Exception ex) { reentered = ex; }
        }

        SwiftClosureContext.ContextDestroyed += OnDestroyed;
        try
        {
            closure.Dispose();
        }
        finally
        {
            SwiftClosureContext.ContextDestroyed -= OnDestroyed;
        }

        Assert.Null(reentered);
        Assert.Equal(1, destroys);
        Assert.False(validDuringRelease, "The closure still reported itself valid while its context was being released.");
        Assert.False(closure.IsValid);
    }

    [Fact]
    public void EscapingClosure_RepeatedDispose_ReleasesOnce()
    {
        var closure = NewSwiftClosure(out var payload);
        int destroys = 0;
        void OnDestroyed(IntPtr ctx) { if (ctx == payload) destroys++; }
        SwiftClosureContext.ContextDestroyed += OnDestroyed;
        try
        {
            closure.Dispose();
            closure.Dispose();
            closure.Dispose();
        }
        finally
        {
            SwiftClosureContext.ContextDestroyed -= OnDestroyed;
        }
        Assert.Equal(1, destroys);
    }

    [Fact]
    public void EscapingClosure_ConcurrentDispose_ReleasesEachContextOnce()
    {
        var closures = new SwiftEscapingClosure<Action>[RaceInstances];
        var counts = new Dictionary<IntPtr, StrongBox<int>>();
        for (int i = 0; i < closures.Length; i++)
        {
            closures[i] = NewSwiftClosure(out var payload);
            counts[payload] = new StrongBox<int>();
        }
        void OnDestroyed(IntPtr ctx)
        {
            if (counts.TryGetValue(ctx, out var count))
                Interlocked.Increment(ref count.Value);
        }

        SwiftClosureContext.ContextDestroyed += OnDestroyed;
        try
        {
            RaceTwoThreads(i => closures[i].Dispose(), closures.Length);
        }
        finally
        {
            SwiftClosureContext.ContextDestroyed -= OnDestroyed;
        }
        Assert.All(counts.Values, count => Assert.Equal(1, count.Value));
    }

    [Fact]
    public void EscapingClosure_FinalizerAfterDispose_DoesNotReleaseAgain()
    {
        // Attached before the closure exists, so a finalizer that runs early is still counted.
        var destroyed = new System.Collections.Concurrent.ConcurrentQueue<IntPtr>();
        void OnDestroyed(IntPtr ctx) => destroyed.Enqueue(ctx);
        SwiftClosureContext.ContextDestroyed += OnDestroyed;
        IntPtr payload;
        try
        {
            payload = DisposeAndResurrectFinalizer();
            CollectThoroughly();
        }
        finally
        {
            SwiftClosureContext.ContextDestroyed -= OnDestroyed;
        }
        // Dispose destroyed the context; the finalizer the test re-registered must find the release
        // claimed and do nothing.
        Assert.Equal(1, destroyed.Count(ctx => ctx == payload));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IntPtr DisposeAndResurrectFinalizer()
    {
        var closure = NewSwiftClosure(out var payload);
        closure.Dispose();
        // Dispose suppressed the finalizer; put it back so it runs on a disposed instance.
        GC.ReRegisterForFinalize(closure);
        return payload;
    }

    [Fact]
    public void EscapingClosure_FinalizerOfAnUndisposedClosure_ReleasesOnce()
    {
        // Attached before the closure exists, so a finalizer that runs before CollectThoroughly is
        // still counted.
        var destroyed = new System.Collections.Concurrent.ConcurrentQueue<IntPtr>();
        void OnDestroyed(IntPtr ctx) => destroyed.Enqueue(ctx);
        SwiftClosureContext.ContextDestroyed += OnDestroyed;
        IntPtr payload;
        try
        {
            payload = DropUndisposedClosure();
            CollectThoroughly();
        }
        finally
        {
            SwiftClosureContext.ContextDestroyed -= OnDestroyed;
        }
        Assert.Equal(1, destroyed.Count(ctx => ctx == payload));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IntPtr DropUndisposedClosure()
    {
        NewSwiftClosure(out var payload);
        return payload;
    }

    // ---------------------------------------------------------------- ClosureHandle

    [Fact]
    public void ClosureHandle_ConcurrentDispose_FreesEachHandleOnce()
    {
        foreach (var policy in new[] { ClosureHandlePolicy.NonEscaping, ClosureHandlePolicy.Escaping })
        {
            var handles = new ClosureHandle[RaceInstances];
            for (int i = 0; i < handles.Length; i++)
                handles[i] = new ClosureHandle(new object(), policy);

            // ClosureHandle is a struct: both threads dispose the one array element in place.
            RaceTwoThreads(i => handles[i].Dispose(), handles.Length);

            Assert.All(handles, handle => Assert.False(handle.IsAllocated));
        }
    }

    // ---------------------------------------------------------------- existential argument leases

    [Fact]
    public void OpaqueExistentialArgument_ConcurrentDispose_FreesEachBoxOnce()
    {
        var leases = new OpaqueExistentialArgument[RaceInstances];
        for (int i = 0; i < leases.Length; i++)
            leases[i] = OpaqueExistentialArgument.Begin(i);

        // A second free of the same native box corrupts the heap; the claim lets one Dispose free it.
        RaceTwoThreads(i => leases[i].Dispose(), leases.Length);

        Assert.All(leases, lease => Assert.Throws<ObjectDisposedException>(() => lease.Pointer));
    }

    [Fact]
    public void OwnedExistentialArgument_ConcurrentDispose_ReleasesTheMintOnce()
    {
        // The rolled-back mint is a class reference: a box whose deinit reports its payload, with a
        // second reference the test keeps, so an extra release shows as a destroy before the test's.
        var leases = new OwnedExistentialArgument<ExistentialContainer1>[RaceInstances];
        var boxes = new IntPtr[RaceInstances];
        var counts = new Dictionary<IntPtr, StrongBox<int>>();
        for (int i = 0; i < leases.Length; i++)
        {
            var payload = GCHandle.ToIntPtr(GCHandle.Alloc(new object()));
            counts[payload] = new StrongBox<int>();
            boxes[i] = SwiftClosureContext.TryAllocateBox(payload);
            Assert.True(boxes[i] != IntPtr.Zero, SwiftClosureContext.RegistrationDiagnostic ?? "Native owner factory unavailable");
            Arc.Retain(boxes[i]); // The lease's mint.
            var container = new ExistentialContainer1 { Payload0 = boxes[i] };
            leases[i] = new OwnedExistentialArgument<ExistentialContainer1>(container, OwnedExistentialRollback.ReleaseClassReference);
        }
        void OnDestroyed(IntPtr ctx)
        {
            if (counts.TryGetValue(ctx, out var count))
                Interlocked.Increment(ref count.Value);
        }

        SwiftClosureContext.ContextDestroyed += OnDestroyed;
        try
        {
            RaceTwoThreads(i => leases[i].Dispose(), leases.Length);
            Assert.All(counts.Values, count => Assert.Equal(0, count.Value));

            foreach (var box in boxes)
                SwiftClosureContext.ReleaseBox(box);
        }
        finally
        {
            SwiftClosureContext.ContextDestroyed -= OnDestroyed;
        }
        Assert.All(counts.Values, count => Assert.Equal(1, count.Value));
    }

    // ---------------------------------------------------------------- KvoToken

    [Fact]
    public void KvoToken_ConcurrentDispose_InvalidatesAndFreesOnce()
    {
        var invalidations = new int[RaceInstances];
        var tokens = new KvoToken[RaceInstances];
        for (int i = 0; i < tokens.Length; i++)
        {
            int index = i;
            tokens[i] = new KvoToken(new IntPtr(0x1000 + i), GCHandle.Alloc(new object()),
                _ => Interlocked.Increment(ref invalidations[index]));
        }

        RaceTwoThreads(i => tokens[i].Dispose(), tokens.Length);

        Assert.All(invalidations, count => Assert.Equal(1, count));
    }

    [Fact]
    public void KvoToken_DisposeReenteredFromTheInvalidation_InvalidatesOnce()
    {
        int invalidations = 0;
        KvoToken? token = null;
        Exception? reentered = null;
        token = new KvoToken(new IntPtr(0x1000), GCHandle.Alloc(new object()), _ =>
        {
            invalidations++;
            // Invalidating the observation can run the observed object's code, which may drop
            // the token.
            try { token!.Dispose(); }
            catch (Exception ex) { reentered = ex; }
        });

        token.Dispose();
        token.Dispose();

        Assert.Null(reentered);
        Assert.Equal(1, invalidations);
    }

    [Fact]
    public void KvoToken_DisposeOnAnotherThreadDuringInvalidation_KeepsTheHandlerUntilItEnds()
    {
        using var invalidating = new ManualResetEventSlim();
        using var finishInvalidation = new ManualResetEventSlim();
        var (token, weak) = NewBlockingToken(invalidating, finishInvalidation);

        var first = new Thread(() => token.Dispose());
        first.Start();
        Assert.True(invalidating.Wait(TimeSpan.FromSeconds(30)));

        // Swift may still deliver a change while the observation is being invalidated, so the
        // handler must stay rooted until the invalidation returns.
        token.Dispose();
        CollectThoroughly();
        bool aliveDuringInvalidation = weak.IsAlive;

        finishInvalidation.Set();
        first.Join();
        Assert.True(aliveDuringInvalidation, "A second Dispose freed the change handler while the first was still invalidating.");
        CollectThoroughly();
        Assert.False(weak.IsAlive, "The change handler is still rooted after Dispose.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (KvoToken Token, WeakReference Handler) NewBlockingToken(
        ManualResetEventSlim invalidating, ManualResetEventSlim finishInvalidation)
    {
        var handler = new object();
        var token = new KvoToken(new IntPtr(0x1000), GCHandle.Alloc(handler), _ =>
        {
            invalidating.Set();
            // Bounded: a second Dispose that waits for this one fails the test instead of hanging it.
            finishInvalidation.Wait(TimeSpan.FromSeconds(30));
        });
        return (token, new WeakReference(handler));
    }

    [Fact]
    public void KvoToken_InvalidatorThrows_StillFreesTheHandler_AndDoesNotRetry()
    {
        var invalidations = new StrongBox<int>();
        var (token, weak) = NewThrowingToken(invalidations);

        Assert.Throws<InvalidOperationException>(() => token.Dispose());
        token.Dispose();

        Assert.Equal(1, invalidations.Value);
        CollectThoroughly();
        Assert.False(weak.IsAlive, "The change handler is still rooted after Dispose.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (KvoToken Token, WeakReference Handler) NewThrowingToken(StrongBox<int> invalidations)
    {
        var handler = new object();
        var token = new KvoToken(new IntPtr(0x1000), GCHandle.Alloc(handler), _ =>
        {
            invalidations.Value++;
            throw new InvalidOperationException("invalidate failed");
        });
        return (token, new WeakReference(handler));
    }

    // ---------------------------------------------------------------- SwiftOptional

    [Fact]
    public void SwiftOptional_ConcurrentDispose_ReleasesOnce()
    {
        var optionals = new SwiftOptional<SwiftString>[RaceInstances];
        for (int i = 0; i < optionals.Length; i++)
        {
            using var value = new SwiftString("value " + i);
            optionals[i] = SwiftOptional<SwiftString>.NewSome(value);
        }

        RaceTwoThreads(i => optionals[i].Dispose(), optionals.Length);

        Assert.All(optionals, optional => Assert.Throws<ObjectDisposedException>(() => optional.Payload));
    }

    [Fact]
    public void SwiftOptional_DisposeRacingDisposeAfterConsumption_FreesOnce()
    {
        var optionals = new SwiftOptional<int>[RaceInstances];
        for (int i = 0; i < optionals.Length; i++)
            optionals[i] = SwiftOptional<int>.NewSome(i);

        // A trivially destroyable payload, so whichever claim wins only frees the buffer, and a
        // second free is the failure this test looks for.
        RaceTwoThreads(i =>
        {
            if ((i & 1) == 0)
                optionals[i].Dispose();
            else
                optionals[i].DisposeAfterConsumption();
        }, optionals.Length, secondThread: i =>
        {
            if ((i & 1) == 0)
                optionals[i].DisposeAfterConsumption();
            else
                optionals[i].Dispose();
        });

        Assert.All(optionals, optional => Assert.Throws<ObjectDisposedException>(() => optional.Payload));
    }

    [Fact]
    public void SwiftOptional_DisposeAfterConsumption_ThenDispose_DoesNothingMore()
    {
        var optional = SwiftOptional<int>.NewSome(7);
        optional.DisposeAfterConsumption();
        optional.Dispose();
        optional.DisposeAfterConsumption();
        Assert.Throws<ObjectDisposedException>(() => optional.Payload);
    }

    // ---------------------------------------------------------------- SafeHandle-backed values

    /// <summary>
    /// The value types whose Dispose checks a flag and then disposes their payload release only
    /// through that <see cref="SwiftSafeHandle{T}"/>, whose own release is claimed atomically: two
    /// threads disposing one value release its payload once.
    /// </summary>
    [Fact]
    public void SafeHandleBackedValues_ConcurrentDispose_ReleaseOnce()
    {
        var strings = new SwiftString[RaceInstances];
        var arrays = new SwiftArray<SwiftString>[RaceInstances];
        for (int i = 0; i < RaceInstances; i++)
        {
            strings[i] = new SwiftString("a string long enough to live on the Swift heap " + i);
            arrays[i] = new SwiftArray<SwiftString>();
            arrays[i].Append(strings[i]);
        }

        RaceTwoThreads(i =>
        {
            arrays[i].Dispose();
            strings[i].Dispose();
        }, RaceInstances);

        Assert.All(strings, s => Assert.Throws<ObjectDisposedException>(() => s.Payload));
        Assert.All(arrays, a => Assert.Throws<ObjectDisposedException>(() => a.Payload));
    }

    // ---------------------------------------------------------------- SwiftAsyncStream

    [Fact]
    public void AsyncStream_ConcurrentDispose_CancelsTheProducerOnce()
    {
        var cancels = new int[RaceInstances];
        var streams = new SwiftAsyncStream<int>[RaceInstances];
        for (int i = 0; i < streams.Length; i++)
        {
            int index = i;
            streams[i] = new SwiftAsyncStream<int>();
            streams[i].SetProducerCancellation(i + 1, _ => Interlocked.Increment(ref cancels[index]));
        }

        RaceTwoThreads(i => streams[i].Dispose(), streams.Length);

        Assert.All(cancels, count => Assert.Equal(1, count));
        Assert.All(streams, stream => Assert.Throws<ObjectDisposedException>(() => stream.Cancel()));
    }

    [Fact]
    public void AsyncStream_DisposeReenteredFromTheProducerCancel_CancelsOnce()
    {
        int cancels = 0;
        Exception? reentered = null;
        var stream = new SwiftAsyncStream<int>();
        stream.SetProducerCancellation(1, _ =>
        {
            cancels++;
            // Cancelling the producer runs Swift cancellation handlers, which may call back in.
            try { stream.Dispose(); }
            catch (Exception ex) { reentered = ex; }
        });

        stream.Dispose();
        stream.Dispose();

        Assert.Null(reentered);
        Assert.Equal(1, cancels);
    }

    // ---------------------------------------------------------------- SwiftDisposeScope

    private sealed class CountingDisposable : IDisposable
    {
        public int Disposals;
        public void Dispose() => Interlocked.Increment(ref Disposals);
    }

    private sealed class ReenteringDisposable(Action onDispose) : IDisposable
    {
        public int Disposals;
        public void Dispose()
        {
            Disposals++;
            onDispose();
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/> on its own thread, so the ambient scope it opens stays in that
    /// thread's execution context and never becomes the test thread's.
    /// </summary>
    private static T OnOwnThread<T>(Func<T> body)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = body(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.Start();
        thread.Join();
        if (failure != null)
            throw new Xunit.Sdk.XunitException($"The scope thread threw: {failure}");
        return result;
    }

    [Fact]
    public void DisposeScope_ConcurrentDispose_DisposesEachTrackedObjectOnce()
    {
        for (int round = 0; round < 200; round++)
        {
            var (scope, tracked) = OnOwnThread(() =>
            {
                var s = new SwiftDisposeScope();
                var t = new CountingDisposable[64];
                for (int i = 0; i < t.Length; i++)
                {
                    t[i] = new CountingDisposable();
                    SwiftDisposeScope.TryRegister(t[i]);
                }
                return (s, t);
            });

            RaceTwoThreads(_ => scope.Dispose(), 1);

            Assert.All(tracked, t => Assert.Equal(1, t.Disposals));
        }
    }

    [Fact]
    public void DisposeScope_DisposeReenteredFromATrackedObject_DisposesEachOnce()
    {
        var first = new CountingDisposable();
        var last = new CountingDisposable();
        SwiftDisposeScope? scope = null;
        var reentrant = new ReenteringDisposable(() => scope!.Dispose());
        var currentAfter = OnOwnThread(() =>
        {
            scope = new SwiftDisposeScope();
            SwiftDisposeScope.TryRegister(first);
            SwiftDisposeScope.TryRegister(reentrant);
            SwiftDisposeScope.TryRegister(last);
            scope.Dispose();
            return SwiftDisposeScope.Current;
        });

        Assert.Equal(1, first.Disposals);
        Assert.Equal(1, last.Disposals);
        Assert.Equal(1, reentrant.Disposals);
        Assert.Null(currentAfter);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// Runs <paramref name="action"/> for each index on two threads released together, the second
    /// running <paramref name="secondThread"/> when given, and rethrows the first failure of either.
    /// </summary>
    private static void RaceTwoThreads(Action<int> action, int count, Action<int>? secondThread = null)
    {
        var other = secondThread ?? action;
        using var start = new Barrier(2);
        Exception? failure = null;
        void Run(Action<int> body)
        {
            try
            {
                start.SignalAndWait();
                for (int i = 0; i < count; i++)
                    body(i);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref failure, ex, null);
            }
        }
        var a = new Thread(() => Run(action));
        var b = new Thread(() => Run(other));
        a.Start();
        b.Start();
        a.Join();
        b.Join();
        if (failure != null)
            throw new Xunit.Sdk.XunitException($"A concurrent Dispose threw: {failure}");
    }

    private static void CollectThoroughly()
    {
        for (int i = 0; i < 4; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }
}

/// <summary>
/// <see cref="SwiftPullAsyncStream{TElement}"/>'s enumerator releases its Swift iterator once under
/// concurrent and re-entered disposal. In the pull-stream collection, whose tests count live steps
/// and iterators process-wide.
/// </summary>
[Collection("SwiftPullAsyncStream")]
public sealed class PullAsyncStreamDisposeClaimTests
{
    [Fact]
    public async Task PullStream_ConcurrentDisposeAsync_ReleasesTheIteratorOnce()
    {
        for (int round = 0; round < 200; round++)
        {
            int releases = 0;
            int cancels = 0;
            long stepContext = 0;
            var stream = new SwiftPullAsyncStream<int>(
                () => new IntPtr(0x1000),
                (_, _, context) => Volatile.Write(ref stepContext, context),
                _ => Interlocked.Increment(ref cancels),
                _ => { },
                _ => Interlocked.Increment(ref releases));
            var enumerator = stream.GetAsyncEnumerator();
            // A step now waits in Swift, holding the iterator box.
            var pending = enumerator.MoveNextAsync();

            using var start = new ManualResetEventSlim();
            var first = Task.Run(() => { start.Wait(); return enumerator.DisposeAsync().AsTask(); });
            var second = Task.Run(() => { start.Wait(); return enumerator.DisposeAsync().AsTask(); });
            start.Set();
            await Task.WhenAll(first, second);

            Assert.Equal(1, Volatile.Read(ref releases));
            Assert.Equal(1, Volatile.Read(ref cancels));

            // The cancelled Swift step ends, as its task does, and frees its handle.
            SwiftPullAsyncStreamTestEnd(Volatile.Read(ref stepContext));
            Assert.False(await pending);
        }
    }

    [Fact]
    public async Task PullStream_DisposeReenteredFromTheIteratorRelease_ReleasesOnce()
    {
        int releases = 0;
        IAsyncEnumerator<int>? enumerator = null;
        Exception? reentered = null;
        var stream = new SwiftPullAsyncStream<int>(
            () => new IntPtr(0x1000),
            (_, _, context) => SwiftPullAsyncStreamTestEnd(context),
            _ => { },
            _ => { },
            _ =>
            {
                releases++;
                // Releasing the box deinitializes the Swift iterator, whose termination handler
                // may call back into C# and dispose the enumerator again.
                try { enumerator!.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                catch (Exception ex) { reentered = ex; }
            });
        enumerator = stream.GetAsyncEnumerator();
        Assert.False(await enumerator.MoveNextAsync());

        await enumerator.DisposeAsync();
        await enumerator.DisposeAsync();

        Assert.Null(reentered);
        Assert.Equal(1, releases);
    }

    private static unsafe void SwiftPullAsyncStreamTestEnd(long context)
    {
        var end = SwiftPullAsyncStream.EndCallback;
        end(context);
    }

}
