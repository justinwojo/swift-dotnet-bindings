// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
using System;
using System.Runtime.InteropServices;
using Swift.Runtime;
using Swift.Runtime.InteropServices;
using Xunit;

namespace BindingsGeneration.Tests;

public unsafe class OwnedValueTransferTests
{
    // Each test owns its counters through source storage; no shared test-order dependency.
    private struct Counters { public int Copies; public int Destroys; public int Takes; public IntPtr LastTakeDestination; public IntPtr LastTakeSource; }

    [UnmanagedCallersOnly]
    private static void* Copy(void* destination, void* source, TypeMetadata metadata)
    {
        var counters = *(Counters**)source;
        counters->Copies++;
        System.Buffer.MemoryCopy(source, destination, (long)metadata.Stride, (long)metadata.Stride);
        return destination;
    }

    [UnmanagedCallersOnly]
    private static void Destroy(void* value, TypeMetadata metadata) => (*(Counters**)value)->Destroys++;

    [UnmanagedCallersOnly]
    private static void* Take(void* destination, void* source, TypeMetadata metadata)
    {
        var counters = *(Counters**)source;
        counters->Takes++;
        counters->LastTakeDestination = (IntPtr)destination;
        counters->LastTakeSource = (IntPtr)source;
        System.Buffer.MemoryCopy(source, destination, (long)metadata.Stride, (long)metadata.Stride);
        return destination;
    }

    [UnmanagedCallersOnly]
    private static void* CopyEmpty(void* destination, void* source, TypeMetadata metadata) => destination;

    [UnmanagedCallersOnly]
    private static void DestroyEmpty(void* value, TypeMetadata metadata) { }

    private sealed class Fixture : IDisposable
    {
        private readonly IntPtr* _metadata;
        private readonly ValueWitnessTable* _witnesses;
        public readonly Counters* Counts = (Counters*)NativeMemory.AllocZeroed((nuint)sizeof(Counters));
        public readonly CountingHandle Handle;
        public TypeMetadata Metadata => TypeMetadata.FromHandle((IntPtr)(_metadata + 1));

        public Fixture(bool empty = false, bool nonBitwiseTakable = false)
        {
            _witnesses = (ValueWitnessTable*)NativeMemory.AllocZeroed(512);
            _witnesses->InitializeWithCopy = empty ? &CopyEmpty : &Copy;
            _witnesses->Destroy = empty ? &DestroyEmpty : &Destroy;
            _witnesses->InitializeWithTake = empty ? &CopyEmpty : &Take;
            _witnesses->Size = empty ? 0u : (nuint)sizeof(IntPtr);
            // Copy writes the full stride: allocating only Size is insufficient.
            _witnesses->Stride = empty ? 0u : 32u;
            _witnesses->Flags = empty ? 0 : ValueWitnessFlags.IsNonPOD;
            if (nonBitwiseTakable)
                _witnesses->Flags |= ValueWitnessFlags.IsNonBitwiseTakable;
            _metadata = (IntPtr*)NativeMemory.AllocZeroed((nuint)(2 * sizeof(IntPtr)));
            _metadata[0] = (IntPtr)_witnesses;
            _metadata[1] = (IntPtr)0x200;
            var source = (Counters**)NativeMemory.AllocZeroed(32);
            *source = Counts;
            Source = (IntPtr)source;
            Handle = new CountingHandle((IntPtr)source);
        }

        /// <summary>The caller's own storage, which the payload handle points at.</summary>
        public readonly IntPtr Source;

        public void Dispose()
        {
            Handle.Dispose();
            NativeMemory.Free(_metadata);
            NativeMemory.Free(_witnesses);
            NativeMemory.Free(Counts);
        }
    }

    private sealed class CountingHandle : SafeHandle
    {
        public int Releases { get; private set; }
        public CountingHandle(IntPtr source) : base(IntPtr.Zero, true) => SetHandle(source);
        public override bool IsInvalid => false;
        protected override bool ReleaseHandle() { Releases++; NativeMemory.Free((void*)handle); return true; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValueCopy_RollsBackOnlyBeforeCompletion_AndPinsCaller(bool complete)
    {
        using var fixture = new Fixture();
        var transfer = new OwnedArgument.ValueTransfer(fixture.Metadata, fixture.Handle);
        Assert.Equal(1, fixture.Counts->Copies);
        fixture.Handle.Dispose();
        Assert.Equal(0, fixture.Handle.Releases);
        if (complete) { transfer.Complete(); transfer.Complete(); }
        transfer.Dispose();
        transfer.Dispose();
        Assert.Equal(complete ? 0 : 1, fixture.Counts->Destroys);
        Assert.Equal(1, fixture.Handle.Releases);
    }

    [Fact]
    public void LaterAcquisitionFailure_RollsBackEachEarlierValueCopy()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        using var later = new Fixture();
        later.Handle.Dispose();
        Assert.Throws<ObjectDisposedException>(() =>
        {
            using var a = new OwnedArgument.ValueTransfer(first.Metadata, first.Handle);
            using var b = new OwnedArgument.ValueTransfer(second.Metadata, second.Handle);
            using var c = new OwnedArgument.ValueTransfer(later.Metadata, later.Handle);
        });
        Assert.Equal(1, first.Counts->Copies);
        Assert.Equal(1, first.Counts->Destroys);
        Assert.Equal(1, second.Counts->Copies);
        Assert.Equal(1, second.Counts->Destroys);
        Assert.Equal(0, later.Counts->Copies);
    }

    [Fact]
    public void NullHandle_RejectsBeforeAcquisition()
        => Assert.Throws<ArgumentNullException>(() => new OwnedArgument.ValueTransfer(default, null!));

    [Fact]
    public void InvalidMetadata_WithLivePayload_RejectsWithoutCopyingOrLeakingPin()
    {
        using var fixture = new Fixture();
        var error = Assert.Throws<ArgumentException>(() =>
            new OwnedArgument.ValueTransfer(default, fixture.Handle));
        Assert.Equal("metadata", error.ParamName);
        Assert.Equal(0, fixture.Counts->Copies);
        Assert.Equal(0, fixture.Counts->Destroys);
        fixture.Handle.Dispose();
        Assert.Equal(1, fixture.Handle.Releases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyPod_HasValidStorageAndBalancedPin(bool complete)
    {
        using var fixture = new Fixture(empty: true);
        var transfer = new OwnedArgument.ValueTransfer(fixture.Metadata, fixture.Handle);
        if (complete) transfer.Complete();
        transfer.Dispose();
        fixture.Handle.Dispose();
        Assert.Equal(1, fixture.Handle.Releases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HandOver_PassesTheCopy_AndNeverTouchesTheCallerStorage(bool complete)
    {
        using var fixture = new Fixture();
        var transfer = new OwnedArgument.ValueTransfer(fixture.Metadata, fixture.Handle, handsOverCopy: true);
        Assert.Equal(1, fixture.Counts->Copies);
        Assert.NotEqual(IntPtr.Zero, transfer.Pointer);
        Assert.NotEqual(fixture.Source, transfer.Pointer);
        Assert.Equal((IntPtr)fixture.Counts, *(IntPtr*)transfer.Pointer);
        if (complete) transfer.Complete();
        transfer.Dispose();
        // A completed hand-over was consumed by the callee: the copy is freed raw. An abandoned
        // one is destroyed. The caller's storage is never written either way.
        Assert.Equal(complete ? 0 : 1, fixture.Counts->Destroys);
        Assert.Equal(0, fixture.Counts->Takes);
        fixture.Handle.Dispose();
        Assert.Equal(1, fixture.Handle.Releases);
    }

    [Fact]
    public void LegacyTransfer_CompletedMovesTheCopyBackIntoTheCallerStorage()
    {
        // A caller that passed its own payload: an @in callee consumed that storage, so completing
        // the transfer has to re-initialize it from the copy.
        using var fixture = new Fixture();
        var transfer = new OwnedArgument.ValueTransfer(fixture.Metadata, fixture.Handle);
        Assert.Throws<InvalidOperationException>(() => transfer.Pointer);
        transfer.Complete();
        transfer.Dispose();
        Assert.Equal(1, fixture.Counts->Takes);
        Assert.Equal(fixture.Source, fixture.Counts->LastTakeDestination);
        Assert.NotEqual(fixture.Source, fixture.Counts->LastTakeSource);
        Assert.Equal(0, fixture.Counts->Destroys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyTransfers_OnOnePayload_RestoreItExactlyOnce(bool nonBitwiseTakable)
    {
        // One wrapper passed to two consumed slots: Swift was handed the same storage twice, so
        // only one copy may be moved back into it. A bitwise-takable value's second slot took the
        // same bits again, which the other copy's counts back (freed raw); a value that is not
        // bitwise-takable crossed by address both times, so the other copy is still its own.
        using var fixture = new Fixture(nonBitwiseTakable: nonBitwiseTakable);
        var first = new OwnedArgument.ValueTransfer(fixture.Metadata, fixture.Handle);
        var second = new OwnedArgument.ValueTransfer(fixture.Metadata, fixture.Handle);
        first.Complete();
        second.Complete();
        second.Dispose();
        first.Dispose();
        Assert.Equal(2, fixture.Counts->Copies);
        Assert.Equal(1, fixture.Counts->Takes);
        Assert.Equal(fixture.Source, fixture.Counts->LastTakeDestination);
        Assert.Equal(nonBitwiseTakable ? 1 : 0, fixture.Counts->Destroys);

        // The registration ends with the transfers: the next call on the payload restores again.
        var next = new OwnedArgument.ValueTransfer(fixture.Metadata, fixture.Handle);
        next.Complete();
        next.Dispose();
        Assert.Equal(2, fixture.Counts->Takes);
    }

    [Fact]
    public void LegacyTransfers_AnAbandonedLeaseDoesNotTakeTheRestoreFromACompletedOne()
    {
        using var fixture = new Fixture();
        var abandoned = new OwnedArgument.ValueTransfer(fixture.Metadata, fixture.Handle);
        var completed = new OwnedArgument.ValueTransfer(fixture.Metadata, fixture.Handle);
        completed.Complete();
        abandoned.Dispose();
        completed.Dispose();
        Assert.Equal(1, fixture.Counts->Takes);
        Assert.Equal(1, fixture.Counts->Destroys);
    }

    [Fact]
    public void LegacyTransfer_DisposedOnAnotherThread_EndsItsRegistration()
    {
        using var fixture = new Fixture();
        var transfer = new OwnedArgument.ValueTransfer(fixture.Metadata, fixture.Handle);
        transfer.Complete();
        var thread = new System.Threading.Thread(transfer.Dispose);
        thread.Start();
        thread.Join();
        Assert.Equal(1, fixture.Counts->Takes);

        var next = new OwnedArgument.ValueTransfer(fixture.Metadata, fixture.Handle);
        next.Complete();
        next.Dispose();
        Assert.Equal(2, fixture.Counts->Takes);
    }

    [Fact]
    public void LegacyTransfer_AbandonedDestroysTheCopyAndLeavesTheCallerAlone()
    {
        using var fixture = new Fixture();
        var transfer = new OwnedArgument.ValueTransfer(fixture.Metadata, fixture.Handle);
        transfer.Dispose();
        Assert.Equal(0, fixture.Counts->Takes);
        Assert.Equal(1, fixture.Counts->Destroys);
    }

    [Fact]
    public void HandOver_NullPayload_HasNoCopyToPass()
    {
        var handle = new NullHandle();
        using var fixture = new Fixture();
        var transfer = new OwnedArgument.ValueTransfer(fixture.Metadata, handle, handsOverCopy: true);
        Assert.Equal(IntPtr.Zero, transfer.Pointer);
        transfer.Complete();
        transfer.Dispose();
        Assert.Equal(0, fixture.Counts->Copies);
        Assert.Equal(0, fixture.Counts->Takes);
    }

    private sealed class NullHandle : SafeHandle
    {
        public NullHandle() : base(IntPtr.Zero, true) { }
        public override bool IsInvalid => false;
        protected override bool ReleaseHandle() => true;
    }
}
