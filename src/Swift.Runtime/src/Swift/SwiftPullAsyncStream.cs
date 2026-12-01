// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Swift.Runtime;
using Swift.Runtime.InteropServices;

namespace Swift;

/// <summary>
/// A Swift <c>AsyncSequence</c> property (an <c>AsyncStream</c> or <c>AsyncThrowingStream</c>)
/// enumerated by pulling: each <see cref="IAsyncEnumerator{T}.MoveNextAsync"/> asks Swift for one
/// element and nothing more.
/// </summary>
/// <remarks>
/// <para>Nothing happens until enumeration starts. Reading the property allocates only this object;
/// the first <c>MoveNextAsync</c> of an enumerator opens a Swift iterator over a fresh read of the
/// property, and disposing the enumerator releases it. A property read and never enumerated holds
/// no native state and starts nothing in Swift, and each enumeration is independent.</para>
///
/// <para>Swift keeps the elements a slow consumer has not asked for yet, under the sequence's own
/// buffering policy: an <c>AsyncStream</c> built with <c>bufferingNewest(1)</c> holds one. The
/// managed side buffers nothing.</para>
///
/// <para>The enumerators of one property read take their steps one at a time. A stored stream
/// property hands every read the same Swift sequence, and Swift traps when two tasks wait in
/// <c>next()</c> on one stream at once. Nothing on the managed side can tell a stored sequence from
/// a fresh one, so the rule holds for every read: an enumerator waiting on a sequence that does not
/// produce holds up the others of its read until it is cancelled or disposed. Read the property
/// once per enumeration to enumerate independent sequences concurrently.</para>
///
/// <para>Each step is one Swift task that runs exactly one terminal callback — an element, the end
/// of the sequence, or the error it threw — and the callback frees the step's <see cref="GCHandle"/>.
/// The Swift iterator box is released through a <see cref="SafeHandle"/>, so an enumerator that is
/// never disposed still releases it when collected.</para>
///
/// <para>This type replaces <see cref="SwiftAsyncStream{TElement}"/> in generated bindings. That push
/// type started a producer in the property getter that wrote into an unbounded channel, and it
/// remains for bindings generated before the change.</para>
/// </remarks>
/// <typeparam name="TElement">The element type as the binding stores it.</typeparam>
public sealed class SwiftPullAsyncStream<TElement> : IAsyncEnumerable<TElement>
{
    /// <summary>Opens a Swift iterator and returns the retained box that holds it.</summary>
    public delegate IntPtr OpenIterator();

    /// <summary>
    /// Starts one Swift step on <paramref name="box"/>: the generated call passes its element
    /// callback and <see cref="SwiftPullAsyncStream.EndCallback"/> /
    /// <see cref="SwiftPullAsyncStream.ErrorCallback"/>, with <paramref name="cancelKey"/> and
    /// <paramref name="context"/>.
    /// </summary>
    public delegate void PullNext(IntPtr box, long cancelKey, long context);

    private readonly OpenIterator _open;
    private readonly PullNext _next;
    private readonly Action<long> _cancel;
    private readonly Action<long> _unregister;
    private readonly Action<IntPtr> _release;

    // One step at a time across this read's enumerators: they may iterate one Swift stream.
    private readonly SemaphoreSlim _stepGate = new(1, 1);

    /// <summary>
    /// Creates the stream. Called by generated property getters; nothing crosses into Swift here.
    /// </summary>
    /// <param name="open">Opens a Swift iterator over a fresh read of the property.</param>
    /// <param name="next">Starts one pull step.</param>
    /// <param name="cancel">Cancels the Swift task registered under a cancel key.</param>
    /// <param name="unregister">
    /// Drops the registry entry under a cancel key. A cancel that lands after the step's task has
    /// already left the registry leaves an entry behind for a task that never comes; the enumerator
    /// reclaims it once its cancellation registration is gone.
    /// </param>
    public SwiftPullAsyncStream(OpenIterator open, PullNext next, Action<long> cancel, Action<long> unregister)
        : this(open, next, cancel, unregister, SwiftReleaseTrampoline.Release)
    {
    }

    /// <summary>Test seam: <paramref name="release"/> stands in for the Swift release of a box.</summary>
    internal SwiftPullAsyncStream(OpenIterator open, PullNext next, Action<long> cancel, Action<long> unregister, Action<IntPtr> release)
    {
        _open = open ?? throw new ArgumentNullException(nameof(open));
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _cancel = cancel ?? throw new ArgumentNullException(nameof(cancel));
        _unregister = unregister ?? throw new ArgumentNullException(nameof(unregister));
        _release = release;
    }

    /// <inheritdoc/>
    public IAsyncEnumerator<TElement> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => new Enumerator(this, cancellationToken);

    /// <summary>
    /// Completes the step <paramref name="context"/> names with the element Swift lent at
    /// <paramref name="elementPtr"/>. Called by the generated element callback; never throws.
    /// </summary>
    /// <remarks>
    /// The pointer is borrowed for the duration of the callback, so the element is copied out with
    /// its own references before the callback returns, as <see cref="SwiftAsyncStream{TElement}"/>
    /// does. A copy that fails completes the step with that exception.
    /// </remarks>
    public static unsafe void DeliverElement(long context, IntPtr elementPtr)
    {
        Step? step = null;
        try
        {
            step = SwiftPullAsyncStream.TakeStep(context) as Step;
            if (step == null)
                return;
            nuint payloadSize =
                TypeMetadata.TryGetTypeMetadata<TElement>(out var elementMd) && elementMd.Value.IsValid
                    ? elementMd.Value.Size
                    : (nuint)Unsafe.SizeOf<TElement>();
            step.Element = SwiftMarshal.ExtractCopiedValue<TElement>((void*)elementPtr, payloadSize);
            step.TrySetResult(true);
        }
        catch (Exception ex)
        {
            step?.TrySetException(ex);
        }
    }

    private sealed class Step : SwiftPullAsyncStream.StepBase
    {
        public TElement Element = default!;
    }

    private sealed class Enumerator : IAsyncEnumerator<TElement>
    {
        private readonly SwiftPullAsyncStream<TElement> _owner;
        private readonly CancellationToken _cancellationToken;
        // The caller's token, or dispose: what may end a wait for another enumerator's step.
        private readonly CancellationTokenSource _gateWait;
        // Read once: the source's Token property throws once it is disposed.
        private readonly CancellationToken _gateWaitToken;
        private readonly object _sync = new();
        private SwiftPullAsyncStream.IteratorHandle? _box;
        private bool _finished;
        private volatile bool _disposed;
        // The cancel key of the step waiting in Swift, 0 when none is.
        private long _pendingCancelKey;
        private bool _cancelledByDispose;
        private bool _disposeCancelInFlight;
        private TElement _current = default!;

        public Enumerator(SwiftPullAsyncStream<TElement> owner, CancellationToken cancellationToken)
        {
            _owner = owner;
            _cancellationToken = cancellationToken;
            _gateWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _gateWaitToken = _gateWait.Token;
        }

        public TElement Current => _current;

        public async ValueTask<bool> MoveNextAsync()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_finished)
                return false;
            _cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await _owner._stepGate.WaitAsync(_gateWaitToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!_cancellationToken.IsCancellationRequested)
            {
                // Disposed while it waited for another enumerator's step.
                return false;
            }
            catch (OperationCanceledException)
            {
                throw new OperationCanceledException(_cancellationToken);
            }

            try
            {
                if (_disposed || _finished)
                    return false;
                return await StepAsync().ConfigureAwait(false);
            }
            finally
            {
                _owner._stepGate.Release();
            }
        }

        private async Task<bool> StepAsync()
        {
            _box ??= new SwiftPullAsyncStream.IteratorHandle(_owner._open(), _owner._release);

            var step = new Step();
            long cancelKey = SwiftAsyncCancellation.NextCancelKey();
            bool added = false;
            lock (_sync)
            {
                // Disposed while the iterator was opening: dispose saw no box and no step to cancel.
                if (_disposed)
                {
                    _finished = true;
                    _box.Dispose();
                    return false;
                }
                _pendingCancelKey = cancelKey;
                // Under the lock, so dispose cannot close the box before the step holds it.
                _box.DangerousAddRef(ref added);
            }
            long context = SwiftPullAsyncStream.RegisterStep(step);
            try
            {
                // The Swift step task holds its own reference to the box, so the managed reference
                // only has to last until the call returns.
                _owner._next(_box.DangerousGetHandle(), cancelKey, context);
            }
            catch
            {
                // No Swift task was started, so no callback will free the step.
                SwiftPullAsyncStream.TakeStep(context);
                Settle(cancelKey);
                _finished = true;
                throw;
            }
            finally
            {
                if (added)
                    _box.DangerousRelease();
            }

            bool hasElement;
            var registration = _cancellationToken.CanBeCanceled
                ? _cancellationToken.UnsafeRegister(static (state, _) =>
                {
                    var (cancel, key) = ((Action<long>, long))state!;
                    cancel(key);
                }, (_owner._cancel, cancelKey))
                : default;
            try
            {
                hasElement = await step.Task.ConfigureAwait(false);
            }
            catch when (_cancellationToken.IsCancellationRequested)
            {
                _finished = true;
                throw new OperationCanceledException(_cancellationToken);
            }
            catch
            {
                _finished = true;
                throw;
            }
            finally
            {
                // Dispose waits out a cancel callback already running, so after it no cancel for this
                // key can arrive from the token.
                registration.Dispose();
                Settle(cancelKey);
            }

            if (!hasElement)
            {
                _finished = true;
                // A cancelled Swift step ends its sequence; report the cancellation, not an end.
                _cancellationToken.ThrowIfCancellationRequested();
                return false;
            }

            _current = step.Element;
            return true;
        }

        // The step is over. A cancel that arrived after the Swift task left the registry left an
        // entry for a task that never comes: drop it, unless dispose's cancel is still running, in
        // which case dispose drops it once that cancel returns.
        private void Settle(long cancelKey)
        {
            bool unregister;
            lock (_sync)
            {
                _pendingCancelKey = 0;
                unregister = _cancelledByDispose && !_disposeCancelInFlight;
            }
            if (_cancellationToken.IsCancellationRequested || unregister)
                _owner._unregister(cancelKey);
        }

        public ValueTask DisposeAsync()
        {
            long cancelKey;
            lock (_sync)
            {
                if (_disposed)
                    return default;
                _disposed = true;
                cancelKey = _pendingCancelKey;
                if (cancelKey != 0)
                {
                    _cancelledByDispose = true;
                    _disposeCancelInFlight = true;
                }
            }

            // A wait for another enumerator's step ends now.
            _gateWait.Cancel();

            if (cancelKey != 0)
            {
                // A step still waiting in Swift would keep its task, the iterator and the step's
                // handle alive until the sequence produces again: cancel it as a cancelled token
                // would. Not under the lock: cancelling runs the sequence's cancellation handlers,
                // which may run arbitrary code synchronously.
                _owner._cancel(cancelKey);
                bool settled;
                lock (_sync)
                {
                    _disposeCancelInFlight = false;
                    settled = _pendingCancelKey == 0;
                }
                // The step settled while the cancel ran and left the entry to this side.
                if (settled)
                    _owner._unregister(cancelKey);
            }

            _gateWait.Dispose();
            _finished = true;
            // Releasing the box deinitializes the Swift iterator, which terminates the stream
            // (an AsyncStream runs its onTermination handler). A step in flight holds its own
            // reference.
            _box?.Dispose();
            _current = default!;
            return default;
        }
    }
}

/// <summary>
/// The non-generic half of <see cref="SwiftPullAsyncStream{TElement}"/>: the end and error callbacks
/// every generated pull step passes, and the step registry.
/// </summary>
public static class SwiftPullAsyncStream
{
    private static int s_liveSteps;
    private static int s_liveIterators;

    /// <summary>
    /// The callback a pull step runs when the sequence has ended (<c>next()</c> returned nil).
    /// </summary>
    public static unsafe delegate* unmanaged[Cdecl]<long, void> EndCallback => &OnEnd;

    /// <summary>
    /// The callback a pull step runs when <c>next()</c> threw, with the error's description.
    /// </summary>
    public static unsafe delegate* unmanaged[Cdecl]<long, byte*, void> ErrorCallback => &OnError;

    /// <summary>
    /// Test probe: steps started and not yet completed by a callback, across all streams.
    /// </summary>
    internal static int LiveStepCount => Volatile.Read(ref s_liveSteps);

    /// <summary>
    /// Test probe: Swift iterator boxes opened and not yet released, across all streams.
    /// </summary>
    internal static int LiveIteratorCount => Volatile.Read(ref s_liveIterators);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnEnd(long context)
    {
        try
        {
            TakeStep(context)?.TrySetResult(false);
        }
        catch
        {
            // Nothing may unwind into Swift.
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static unsafe void OnError(long context, byte* messagePtr)
    {
        try
        {
            if (TakeStep(context) is not { } step)
                return;
            var message = messagePtr == null
                ? null
                : Marshal.PtrToStringUTF8((IntPtr)messagePtr);
            step.TrySetException(new SwiftRuntimeException(message ?? "Swift async sequence threw"));
        }
        catch
        {
            // Nothing may unwind into Swift.
        }
    }

    internal static long RegisterStep(StepBase step)
    {
        var handle = GCHandle.Alloc(step);
        Interlocked.Increment(ref s_liveSteps);
        return GCHandle.ToIntPtr(handle).ToInt64();
    }

    /// <summary>
    /// Resolves the step <paramref name="context"/> names and frees its handle. Each step's handle
    /// is taken exactly once: by the one terminal callback Swift runs, or by the caller when the
    /// step never reached Swift.
    /// </summary>
    internal static StepBase? TakeStep(long context)
    {
        if (context == 0)
            return null;
        var handle = GCHandle.FromIntPtr(new IntPtr(context));
        if (!handle.IsAllocated)
            return null;
        var step = handle.Target as StepBase;
        handle.Free();
        Interlocked.Decrement(ref s_liveSteps);
        return step;
    }

    /// <summary>One pull step's outcome: an element, the end, or a fault.</summary>
    internal abstract class StepBase : TaskCompletionSource<bool>
    {
        // Continuations run off the Swift thread that completes the step, so consumer code never
        // runs inside a Swift callback.
        protected StepBase() : base(TaskCreationOptions.RunContinuationsAsynchronously) { }
    }

    /// <summary>Owns the +1 on a Swift iterator box; releases it at most once.</summary>
    internal sealed class IteratorHandle : SafeHandle
    {
        private readonly Action<IntPtr> _release;

        public IteratorHandle(IntPtr box, Action<IntPtr> release) : base(IntPtr.Zero, ownsHandle: true)
        {
            _release = release;
            if (box == IntPtr.Zero)
                throw new InvalidOperationException("Swift returned no iterator for the async sequence.");
            SetHandle(box);
            Interlocked.Increment(ref s_liveIterators);
        }

        public override bool IsInvalid => handle == IntPtr.Zero;

        protected override bool ReleaseHandle()
        {
            _release(handle);
            Interlocked.Decrement(ref s_liveIterators);
            return true;
        }
    }
}
