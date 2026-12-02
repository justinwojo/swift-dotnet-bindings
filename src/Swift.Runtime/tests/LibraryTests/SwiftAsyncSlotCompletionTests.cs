// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// <see cref="SwiftAsyncSlotCompletion{TResult}"/> is the completion an async member of a generic Swift
/// class awaits: the non-generic [UnmanagedCallersOnly] callback knows only the call's context, so the
/// reader captured where the call started turns the slot Swift hands back into the result. These tests
/// drive the two native entry points the way the generated callbacks do, with a context made the way the
/// generated member makes it (a GCHandle of a <see cref="SwiftAsyncCallHolder"/>).
/// </summary>
public class SwiftAsyncSlotCompletionTests
{
    private sealed class CountingDisposable : IDisposable
    {
        public int DisposeCount;
        public void Dispose() => DisposeCount++;
    }

    private static (long Context, SwiftAsyncCallHolder Holder, CountingDisposable Resource) StartCall(object completion)
    {
        var resource = new CountingDisposable();
        var list = new AsyncDeferredDisposeList();
        list.Items.Add(resource);
        var holder = new SwiftAsyncCallHolder { Tcs = completion, DeferredDisposes = list };
        return ((long)GCHandle.ToIntPtr(GCHandle.Alloc(holder)), holder, resource);
    }

    [Fact]
    public async Task CompleteFromNative_ReadsSlot_ReleasesHolderBeforeCompleting()
    {
        CountingDisposable? resource = null;
        int disposedWhenRead = -1;
        var completion = new SwiftAsyncSlotCompletion<long>(slot =>
        {
            disposedWhenRead = resource!.DisposeCount;
            return Marshal.ReadInt64(slot);
        });
        (long context, _, resource) = StartCall(completion);

        IntPtr slot = Marshal.AllocHGlobal(sizeof(long));
        try
        {
            Marshal.WriteInt64(slot, 0x0123_4567_89AB_CDEF);
            SwiftAsyncSlotCompletion.CompleteFromNative(context, slot);
        }
        finally
        {
            Marshal.FreeHGlobal(slot);
        }

        Assert.Equal(0x0123_4567_89AB_CDEF, await completion.Task);
        Assert.Equal(0, disposedWhenRead); // the value is read while the call's resources are still held
        Assert.Equal(1, resource.DisposeCount); // and they are released once, before the task completes
    }

    [Fact]
    public async Task CompleteFromNative_ZeroSlot_ReaderSeesNoValue()
    {
        IntPtr seen = (IntPtr)1;
        var completion = new SwiftAsyncSlotCompletion<bool>(slot =>
        {
            seen = slot;
            return slot != IntPtr.Zero;
        });
        var (context, _, _) = StartCall(completion);

        SwiftAsyncSlotCompletion.CompleteFromNative(context, IntPtr.Zero);

        Assert.False(await completion.Task);
        Assert.Equal(IntPtr.Zero, seen);
    }

    [Fact]
    public async Task CompleteFromNative_ReaderThrows_FaultsTaskAndReleasesHolder()
    {
        var completion = new SwiftAsyncSlotCompletion<int>(_ => throw new InvalidOperationException("bad slot"));
        var (context, _, resource) = StartCall(completion);

        SwiftAsyncSlotCompletion.CompleteFromNative(context, (IntPtr)0x10); // must not throw into "Swift"

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => completion.Task);
        Assert.Equal("bad slot", ex.Message);
        Assert.Equal(1, resource.DisposeCount);
    }

    [Fact]
    public async Task FailFromNative_WithException_FaultsTask()
    {
        var completion = new SwiftAsyncSlotCompletion<string>(_ => "unused");
        var (context, _, resource) = StartCall(completion);

        SwiftAsyncSlotCompletion.FailFromNative(context, new SwiftException("swift error"));

        await Assert.ThrowsAsync<SwiftException>(() => completion.Task);
        Assert.Equal(1, resource.DisposeCount);
    }

    [Fact]
    public async Task FailFromNative_WithoutException_CancelsTask()
    {
        var completion = new SwiftAsyncSlotCompletion<string>(_ => "unused");
        var (context, _, resource) = StartCall(completion);

        SwiftAsyncSlotCompletion.FailFromNative(context, null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion.Task);
        Assert.True(completion.Task.IsCanceled);
        Assert.Equal(1, resource.DisposeCount);
    }

    [Fact]
    public void TrySetCanceled_IsFinal_LaterCompletionIsIgnored()
    {
        int reads = 0;
        var completion = new SwiftAsyncSlotCompletion<int>(_ => ++reads);
        var (context, _, resource) = StartCall(completion);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.True(completion.TrySetCanceled(cts.Token));
        SwiftAsyncSlotCompletion.CompleteFromNative(context, IntPtr.Zero);

        Assert.True(completion.Task.IsCanceled);
        Assert.Equal(1, resource.DisposeCount); // the late completion still frees the call
        Assert.Equal(0, reads); // and reads nothing nobody would receive
    }

    [Fact]
    public async Task CancellationDuringTheRead_LosesToTheValueBeingRead()
    {
        // The token fires while the result is being read: the read value, which may hold references
        // only its owner releases, is delivered rather than dropped by a task already cancelled.
        using var cts = new CancellationTokenSource();
        SwiftAsyncSlotCompletion<int>? completion = null;
        bool canceledDuringRead = true;
        completion = new SwiftAsyncSlotCompletion<int>(_ =>
        {
            cts.Cancel();
            canceledDuringRead = completion!.TrySetCanceled(cts.Token);
            return 7;
        });
        var (context, _, resource) = StartCall(completion);

        SwiftAsyncSlotCompletion.CompleteFromNative(context, IntPtr.Zero);

        Assert.False(canceledDuringRead);
        Assert.Equal(7, await completion.Task);
        Assert.Equal(1, resource.DisposeCount);
    }

    [Fact]
    public void Constructor_NullReader_Throws()
        => Assert.Throws<ArgumentNullException>(() => new SwiftAsyncSlotCompletion<int>(null!));
}
