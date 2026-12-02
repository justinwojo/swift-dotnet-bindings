// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Swift.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Swift.Runtime
{
    /// <summary>
    /// The completion of an async Swift call whose result type the completion callback cannot name.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An async member of a generic Swift class completes through an
    /// <c>[UnmanagedCallersOnly]</c> callback, and such a callback can be neither generic nor declared
    /// in a generic class. The generated callback therefore lives in the type's non-generic helper
    /// class and knows the call only by its context: the <see cref="GCHandle"/> of a
    /// <see cref="SwiftAsyncCallHolder"/> whose <see cref="SwiftAsyncCallHolder.Tcs"/> is one of
    /// these. The instantiation is captured where the call starts, in
    /// <see cref="SwiftAsyncSlotCompletion{TResult}"/>, together with the reader that turns the
    /// result Swift hands back into the C# value.
    /// </para>
    /// <para>
    /// Swift hands the result over as the address of a value it still owns (a <i>slot</i>), and
    /// destroys that value once the callback returns, so the reader copies it out. A zero slot means
    /// the call produced no value: a <c>Void</c> member, or <c>nil</c> from an <c>Optional</c> one.
    /// <see cref="ReadResult{TResult}"/> is the reader for a value of the class's own type parameter.
    /// </para>
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public abstract class SwiftAsyncSlotCompletion
    {
        private protected SwiftAsyncSlotCompletion()
        {
        }

        /// <summary>Cancels the awaiting task, as a cancellation-token registration does.</summary>
        public abstract bool TrySetCanceled(CancellationToken token);

        private protected abstract void SetException(Exception exception);

        /// <summary>
        /// Completes the call whose context is <paramref name="context"/> with the value at
        /// <paramref name="slot"/>. Called from a native success callback; never throws, and frees
        /// the context.
        /// </summary>
        /// <remarks>
        /// The value is read before the holder releases what it keeps alive (the retained receiver,
        /// the cancellation registration), and the task completes after, so a continuation never
        /// observes a call whose resources are still held. A reader that throws faults the task
        /// instead of unwinding into Swift.
        /// </remarks>
        public static void CompleteFromNative(long context, IntPtr slot)
        {
            GCHandle handle = GCHandle.FromIntPtr((IntPtr)context);
            try
            {
                if (handle.Target is SwiftAsyncCallHolder { Tcs: SwiftAsyncSlotCompletion completion } holder)
                {
                    try
                    {
                        completion.SetFromSlotThenCleanup(slot, holder);
                    }
                    catch (Exception ex)
                    {
                        holder.Cleanup();
                        completion.SetException(ex);
                    }
                }
            }
            finally
            {
                handle.Free();
            }
        }

        /// <summary>
        /// Fails the call whose context is <paramref name="context"/>: with
        /// <paramref name="exception"/>, or as cancelled when it is <see langword="null"/> (Swift
        /// reported a <c>CancellationError</c>). Called from a native error callback; never throws,
        /// and frees the context.
        /// </summary>
        public static void FailFromNative(long context, Exception? exception)
        {
            GCHandle handle = GCHandle.FromIntPtr((IntPtr)context);
            try
            {
                if (handle.Target is SwiftAsyncCallHolder { Tcs: SwiftAsyncSlotCompletion completion } holder)
                {
                    if (exception is null)
                    {
                        CancellationToken token = holder.CaptureCancellationToken();
                        holder.Cleanup();
                        completion.TrySetCanceled(token);
                    }
                    else
                    {
                        holder.Cleanup();
                        completion.SetException(exception);
                    }
                }
            }
            catch
            {
                // Nothing above is expected to throw (Cleanup and the TrySet calls do not), but a
                // managed exception must never unwind into the Swift task that called back.
            }
            finally
            {
                handle.Free();
            }
        }

        /// <summary>
        /// Reads a <typeparamref name="TResult"/> out of the slot Swift hands an async completion
        /// callback, as a value that stays valid after Swift destroys the slot.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every carrier but one already reads such a slot into a value of its own
        /// (<see cref="SwiftMarshal.MarshalCallbackArgFromSlot{T}"/>): a class takes a reference, a
        /// managed wrapper copies the payload, and a blittable value holds no reference at all. The
        /// exception is an <see cref="PayloadConstructionSemantics.Inline"/> carrier whose Swift type
        /// is not POD, such as <c>Foundation.Data</c>. Such a carrier is a bitwise view of the Swift
        /// value, so a read of the slot would alias references Swift releases when the callback
        /// returns. A callback argument is used only during the call, but an async result is kept,
        /// so the read here makes its own value-witness copy first and views that copy. The view
        /// cannot release what it holds, so the copy's references stay with it: the contract a
        /// synchronous member returning such a value already has, whose indirect result is left
        /// undestroyed when the value escapes
        /// (<see cref="SwiftMarshal.ReleaseIndirectResultValue"/>, <c>Inline</c> arm).
        /// </para>
        /// </remarks>
        /// <param name="slot">The address of the initialized value Swift still owns.</param>
        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Delegates to MarshalFromSwift / metadata + semantics resolution")]
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Delegates to MarshalFromSwift / metadata + semantics resolution")]
        [UnconditionalSuppressMessage("Trimming", "IL2091", Justification = "Delegates to MarshalFromSwift / metadata + semantics resolution")]
        [UnconditionalSuppressMessage("Trimming", "IL2087", Justification = "Delegates to MarshalFromSwift / metadata + semantics resolution")]
        [UnconditionalSuppressMessage("Trimming", "IL2059", Justification = "Delegates to MarshalFromSwift / metadata + semantics resolution")]
        public static unsafe TResult ReadResult<TResult>(IntPtr slot)
        {
            if (typeof(TResult).IsValueType
                && typeof(ISwiftObject).IsAssignableFrom(typeof(TResult))
                && SwiftMarshal.GetPayloadSemantics<TResult>() == PayloadConstructionSemantics.Inline
                && TypeMetadata.TryGetTypeMetadata<TResult>(out var metadata)
                && metadata.Value.IsValid
                && metadata.Value.ValueWitnessTable->IsNonPOD)
            {
                TypeMetadata md = metadata.Value;
                void* copy = NativeMemory.Alloc(md.Size == 0 ? 1 : md.Size);
                try
                {
                    md.ValueWitnessTable->InitializeWithCopy(copy, (void*)slot, md);
                    return SwiftMarshal.MarshalFromSwift<TResult>((IntPtr)copy);
                }
                finally
                {
                    // Only the storage: the copy's references stay with the value just read.
                    NativeMemory.Free(copy);
                }
            }

            return SwiftMarshal.MarshalCallbackArgFromSlot<TResult>(slot);
        }

        /// <summary>
        /// Reads the result, releases the holder, then completes the task. The reader may throw;
        /// the caller then releases the holder (Cleanup is idempotent) and faults the task.
        /// </summary>
        private protected abstract void SetFromSlotThenCleanup(IntPtr slot, SwiftAsyncCallHolder holder);
    }

    /// <summary>
    /// The completion of an async Swift call producing a <typeparamref name="TResult"/>; see
    /// <see cref="SwiftAsyncSlotCompletion"/>.
    /// </summary>
    /// <typeparam name="TResult">The C# result of the awaited task.</typeparam>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class SwiftAsyncSlotCompletion<TResult> : SwiftAsyncSlotCompletion
    {
        private readonly TaskCompletionSource<TResult> _tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Func<IntPtr, TResult> _read;

        /// <summary>
        /// Creates the completion of one call.
        /// </summary>
        /// <param name="read">
        /// Turns the slot Swift hands back into the result. It is called with
        /// <see cref="IntPtr.Zero"/> when the call produced no value, and must copy anything it
        /// keeps: Swift destroys the slot's value once the callback returns.
        /// </param>
        public SwiftAsyncSlotCompletion(Func<IntPtr, TResult> read)
        {
            ArgumentNullException.ThrowIfNull(read);
            _read = read;
        }

        /// <summary>The task the call completes.</summary>
        public Task<TResult> Task => _tcs.Task;

        // Which of a cancellation and Swift's result decides the task: Pending until one of them
        // claims it. A claimed read always delivers its value, so a value read never goes unowned.
        private const int Pending = 0, Reading = 1, Canceled = 2;
        private int _state;

        /// <inheritdoc/>
        /// <remarks>
        /// Returns false once Swift's result has started to be read: the task then completes with
        /// that value, or faults if the read throws.
        /// </remarks>
        public override bool TrySetCanceled(CancellationToken token) =>
            Interlocked.CompareExchange(ref _state, Canceled, Pending) == Pending && _tcs.TrySetCanceled(token);

        private protected override void SetFromSlotThenCleanup(IntPtr slot, SwiftAsyncCallHolder holder)
        {
            // A call cancelled from C# has claimed its task for the cancellation: nobody would receive a
            // value read now, and a read can take references (ReadResult's copy) that nothing would release.
            if (Interlocked.CompareExchange(ref _state, Reading, Pending) != Pending)
            {
                holder.Cleanup();
                return;
            }
            TResult result = _read(slot);
            holder.Cleanup();
            _tcs.TrySetResult(result);
        }

        private protected override void SetException(Exception exception) => _tcs.TrySetException(exception);
    }
}
