// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Swift.Runtime;

/// <summary>
/// Mints the +1 that a callee-consumed Swift argument must carry.
///
/// <para>SILGen lowers an initializer's value parameters and every parameter of a setter as
/// <c>@owned</c>: the callee releases what it was handed. A C# caller that passes a lowered
/// buffer read out of its own long-lived wrapper is passing a borrow — the wrapper still owns
/// the value and will destroy it when disposed — so the callee's release takes a count that was
/// never transferred. The references inside the value then reach zero early and the heap is
/// corrupted; the crash lands much later, on whichever thread next touches the freed object,
/// usually as a finalizer-thread fault in an unrelated type.</para>
///
/// <para>The transfer is expressed as a value-witness <c>InitializeWithCopy</c> into scratch
/// storage which is then freed <em>raw</em>, without a value-witness destroy. A copy retains
/// whatever the value references; discarding the copy's bytes without destroying it leaves those
/// retains outstanding, so the value at the caller's own address is now carrying one extra count
/// with its bit pattern untouched. The lowered buffer the P/Invoke passes therefore arrives at +1
/// for the callee to consume, and the caller's own destroy stays armed against its own count.
/// That holds only while the callee is handed the value's bits. A callee that takes an
/// address-only value <c>@in</c> consumes the storage itself, so it must be handed the copy
/// (<see cref="BeginValueHandOver{T}"/>) and the caller's storage left alone.</para>
///
/// <para>Going through the value witness rather than a bare retain is what makes this carrier-
/// agnostic: it is correct for a frozen struct holding one class reference, for a Swift
/// <c>String</c> (whose count lives on an out-of-line storage object only when the string is
/// large enough not to fit inline), and for the collection and Optional carriers, without any of
/// them having to spell their own retain.</para>
/// </summary>
public static class OwnedArgument
{
    /// <summary>
    /// Adds the count a consuming callee will release to the value stored in
    /// <paramref name="payload"/>, leaving the value's bytes unchanged.
    /// </summary>
    /// <typeparam name="T">
    /// The wrapper type whose Swift metadata describes the value in the payload.
    /// </typeparam>
    /// <param name="payload">The wrapper's payload handle, pointing at the Swift value.</param>
    /// <remarks>
    /// Sound only when the callee is handed the value's bits (a value passed in registers). A
    /// callee that takes an address-only value <c>@in</c> consumes the storage it is handed, and a
    /// count added in place cannot give that storage back; such an argument needs
    /// <see cref="BeginValueHandOver{T}"/>, which hands the callee a copy.
    /// </remarks>
    public static void Retain<T>(SafeHandle payload) where T : ISwiftObject
        => Retain(SwiftObjectHelper<T>.GetTypeMetadata(), payload);

    /// <summary>
    /// Metadata-driven overload for carriers whose describing type is not available as a generic
    /// argument at the call site. The same restriction as <see cref="Retain{T}(SafeHandle)"/> applies.
    /// </summary>
    public static unsafe void Retain(TypeMetadata metadata, SafeHandle payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var pinned = false;
        payload.DangerousAddRef(ref pinned);
        try
        {
            var source = (void*)payload.DangerousGetHandle();
            if (source == null)
                return;

            // Stride, not Size: a value witness may write padding up to the stride, and a
            // Size-sized block would let it run past the allocation.
            nuint bytes = metadata.Stride;
            void* scratch = NativeMemory.Alloc(bytes == 0 ? 1 : bytes);
            try
            {
                metadata.ValueWitnessTable->InitializeWithCopy(scratch, source, metadata);
            }
            finally
            {
                // Deliberately no Destroy: the copy's counts are the ones being handed to the
                // callee. Destroying here would give the value back exactly what it just took
                // and restore the underflow this call exists to prevent.
                NativeMemory.Free(scratch);
            }
        }
        finally
        {
            if (pinned)
                payload.DangerousRelease();
        }
    }
    /// <summary>
    /// Begins the transfer of a consumed value for a caller that hands the callee the caller's own
    /// payload (or the value's bits read from it) rather than <see cref="ValueTransfer.Pointer"/>.
    /// Kept for bindings generated before <see cref="BeginValueHandOver{T}"/> existed.
    /// </summary>
    /// <remarks>
    /// Completing this transfer moves the provisional copy back into the caller's payload, because
    /// a callee that takes an address-only value <c>@in</c> has consumed the caller's own storage.
    /// For a value passed in registers the copy's bits equal the caller's, so the move is the
    /// same as leaving the caller untouched.
    /// </remarks>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static ValueTransfer BeginValueTransfer<T>(SafeHandle payload) where T : ISwiftObject
        => new(SwiftObjectHelper<T>.GetTypeMetadata(), payload);

    /// <summary>
    /// Begins the transfer of a consumed value as an independent copy. The callee is handed
    /// <see cref="ValueTransfer.Pointer"/> (an address-only value) or the value's bits (a value
    /// passed in registers), never the caller's own storage, which stays untouched.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static ValueTransfer BeginValueHandOver<T>(SafeHandle payload) where T : ISwiftObject
        => new(SwiftObjectHelper<T>.GetTypeMetadata(), payload, handsOverCopy: true);

    /// <summary>
    /// Holds a value-witness copy of a consumed argument until native entry succeeds. Generated
    /// callers complete the transfer immediately after the P/Invoke returns, including Swift error
    /// returns. Earlier setup or entry failures destroy the provisional copy.
    ///
    /// <para>A callee that consumes an address-only value (a non-frozen struct across a
    /// library-evolution boundary, or any struct with a <c>weak</c> field) owns the memory it is
    /// handed: it may destroy it, move out of it, or mutate it in place. A hand-over transfer
    /// (<see cref="BeginValueHandOver{T}"/>) gives it the copy at <see cref="Pointer"/>, and a
    /// completed transfer frees that storage raw because the callee consumed what it held. A
    /// transfer built by <see cref="BeginValueTransfer{T}"/> or the public constructor serves a
    /// caller that passed its own payload instead; completing it moves the copy back into that
    /// payload, which restores the caller's value whether the callee consumed the storage or only
    /// the value's bits.</para>
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public sealed unsafe class ValueTransfer : IDisposable
    {
        private SafeHandle? _payload;
        private readonly TypeMetadata _metadata;
        private readonly void* _source;
        private readonly void* _scratch;
        private readonly bool _handsOverCopy;
        private readonly Dictionary<IntPtr, SourceRestore>? _legacySources;
        private readonly SourceRestore? _restore;
        private bool _transferred;

        /// <summary>
        /// The caller payloads this thread's open legacy transfers pass to Swift. A legacy caller
        /// that passes one wrapper to two consumed slots hands Swift the same storage twice, and
        /// that storage may be re-initialized only once: the first completed transfer on it
        /// restores it, and the others release their copies instead.
        /// </summary>
        [ThreadStatic]
        private static Dictionary<IntPtr, SourceRestore>? t_legacySources;

        private sealed class SourceRestore
        {
            public int Open;
            public bool Restored;
        }

        /// <summary>
        /// Begins a transfer for a caller that passes its own payload to the callee. See
        /// <see cref="BeginValueTransfer{T}"/>.
        /// </summary>
        public ValueTransfer(TypeMetadata metadata, SafeHandle payload)
            : this(metadata, payload, handsOverCopy: false)
        {
        }

        internal ValueTransfer(TypeMetadata metadata, SafeHandle payload, bool handsOverCopy)
        {
            ArgumentNullException.ThrowIfNull(payload);
            if (!metadata.IsValid)
                throw new ArgumentException("Valid Swift type metadata is required.", nameof(metadata));
            bool pinned = false;
            void* scratch = null;
            bool copied = false;
            Dictionary<IntPtr, SourceRestore>? legacySources = null;
            SourceRestore? restore = null;
            try
            {
                payload.DangerousAddRef(ref pinned);
                var source = (void*)payload.DangerousGetHandle();
                if (source != null)
                {
                    if (!handsOverCopy)
                    {
                        legacySources = t_legacySources ??= new();
                        lock (legacySources)
                        {
                            if (!legacySources.TryGetValue((IntPtr)source, out restore))
                                legacySources[(IntPtr)source] = restore = new SourceRestore();
                            restore.Open++;
                        }
                    }
                    // Witnesses may touch stride padding; zero-sized values still need an address.
                    nuint bytes = metadata.Stride;
                    scratch = NativeMemory.Alloc(bytes == 0 ? 1 : bytes);
                    metadata.ValueWitnessTable->InitializeWithCopy(scratch, source, metadata);
                    copied = true;
                }
                _metadata = metadata;
                _source = source;
                _scratch = scratch;
                _handsOverCopy = handsOverCopy;
                _legacySources = legacySources;
                _restore = restore;
                _payload = payload;
            }
            catch
            {
                if (copied)
                    metadata.ValueWitnessTable->Destroy(scratch, metadata);
                NativeMemory.Free(scratch);
                if (restore is not null)
                    CloseRestore(legacySources!, restore, (IntPtr)payload.DangerousGetHandle());
                if (pinned)
                    payload.DangerousRelease();
                throw;
            }
        }

        private static void CloseRestore(Dictionary<IntPtr, SourceRestore> sources, SourceRestore restore, IntPtr source)
        {
            lock (sources)
            {
                if (--restore.Open == 0)
                    sources.Remove(source);
            }
        }

        /// <summary>
        /// The address of the copy the callee consumes, or <see cref="IntPtr.Zero"/> when the
        /// caller's payload was null. Only a hand-over transfer has one to give.
        /// </summary>
        /// <exception cref="InvalidOperationException">The transfer passes the caller's own payload.</exception>
        public IntPtr Pointer => _handsOverCopy
            ? (IntPtr)_scratch
            : throw new InvalidOperationException("This transfer hands the callee the caller's own payload.");

        /// <summary>Records native consumption before any managed result/error conversion.</summary>
        public void Complete() => _transferred = true;

        public void Dispose()
        {
            var payload = System.Threading.Interlocked.Exchange(ref _payload, null);
            if (payload is null)
                return;
            try
            {
                if (_scratch != null)
                {
                    if (!_transferred)
                        _metadata.ValueWitnessTable->Destroy(_scratch, _metadata);
                    else if (_restore is not null)
                        CompleteLegacy();
                    // A completed hand-over: the callee consumed the copy, so its storage is freed raw.
                }
            }
            finally
            {
                if (_restore is not null)
                    CloseRestore(_legacySources!, _restore, (IntPtr)_source);
                NativeMemory.Free(_scratch);
                payload.DangerousRelease();
            }
        }

        private void CompleteLegacy()
        {
            bool restore;
            lock (_legacySources!)
            {
                restore = !_restore!.Restored;
                _restore.Restored = true;
            }
            if (restore)
            {
                // The callee consumed the caller's storage (or bits equal to the copy's), so the
                // copy becomes the caller's value again.
                _metadata.ValueWitnessTable->InitializeWithTake(_source, _scratch, _metadata);
            }
            else if (_metadata.ValueWitnessTable->IsNonBitwiseTakable)
            {
                // Another slot of the same call was handed this storage and has restored it. A value
                // that is not bitwise-takable always crosses by address, so this slot took the
                // storage, never this copy: the copy is still its own and is destroyed.
                _metadata.ValueWitnessTable->Destroy(_scratch, _metadata);
            }
            // Otherwise this slot took the same bits again and the copy's counts back them, so its
            // storage is freed raw.
        }
    }

    /// <summary>
    /// Pins a class argument and provisionally acquires the +1 a consuming callee will release.
    /// A generated caller must use a using declaration and call Complete immediately after the
    /// P/Invoke returns, including a Swift error return. If later argument preparation or native
    /// entry resolution throws first, Dispose rolls the provisional retain back.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public sealed class ClassTransfer : IDisposable
    {
        private SafeHandle? _payload;
        private readonly IntPtr _objectPointer;
        private bool _transferred;

        public ClassTransfer(SafeHandle payload)
        {
            ArgumentNullException.ThrowIfNull(payload);
            bool pinned = false;
            try
            {
                payload.DangerousAddRef(ref pinned);
                _objectPointer = payload.DangerousGetHandle();
                Arc.UnknownObjectRetain(_objectPointer);
                _payload = payload;
            }
            catch
            {
                if (pinned)
                    payload.DangerousRelease();
                throw;
            }
        }

        /// <summary>Records native consumption before any managed result/error conversion.</summary>
        public void Complete() => _transferred = true;

        public void Dispose()
        {
            var payload = System.Threading.Interlocked.Exchange(ref _payload, null);
            if (payload is null)
                return;
            try
            {
                if (!_transferred)
                    Arc.UnknownObjectRelease(_objectPointer);
            }
            finally
            {
                payload.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// Provisionally acquires the +1 a consuming callee will release on an object reference read out
    /// of a managed owner: the box of an <c>any Error</c>, or the handle of an ObjC-rooted object.
    /// The <see cref="ClassTransfer"/> counterpart for a reference no <see cref="SafeHandle"/> holds.
    /// A generated caller declares it with a using declaration, passes <see cref="Pointer"/>, and
    /// calls <see cref="Complete"/> immediately after the P/Invoke returns, including a Swift error
    /// return. If a later argument's preparation or native entry resolution throws first, Dispose
    /// rolls the retain back. The owner is kept alive until then, so the reference cannot be
    /// released by its owner's finalizer while the call is being prepared.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public sealed class ObjectTransfer : IDisposable
    {
        private readonly IntPtr _objectPointer;
        private object? _owner;
        private bool _transferred;
        private int _disposed;

        /// <param name="objectPointer">The Swift or ObjC object to retain, or null (no count).</param>
        /// <param name="owner">The managed object that owns <paramref name="objectPointer"/>'s own count.</param>
        public ObjectTransfer(IntPtr objectPointer, object? owner)
        {
            // Isa-dispatched and null-tolerant: an NSObject-rooted object needs objc_retain.
            _objectPointer = Arc.UnknownObjectRetain(objectPointer);
            _owner = owner;
        }

        /// <summary>The retained reference the call passes.</summary>
        public IntPtr Pointer => _objectPointer;

        /// <summary>Records native consumption before any managed result/error conversion.</summary>
        public void Complete() => _transferred = true;

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            var owner = _owner;
            _owner = null;
            if (!_transferred)
                Arc.UnknownObjectRelease(_objectPointer);
            GC.KeepAlive(owner);
        }
    }

}
