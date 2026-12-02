// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// The C# half of an async Swift requirement implemented in C#: how one call object hands the
/// implementation its token and resumes the Swift witness. The Swift side is stood in for by
/// unmanaged entries that record what they were called with.
/// </summary>
[Collection(nameof(ReverseAsyncWitnessCallTests))]
public unsafe class ReverseAsyncWitnessCallTests
{
    private static int s_failCalls;
    private static string? s_failMessage;
    private static int s_succeedCalls;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void RecordFail(IntPtr state, IntPtr message)
    {
        s_failCalls++;
        s_failMessage = message == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(message);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void RecordSucceed(IntPtr state, IntPtr result) => s_succeedCalls++;

    private static ReverseAsyncWitnessCall NewCall(bool throws, bool witnessThrows = true)
    {
        s_failCalls = 0;
        s_failMessage = null;
        s_succeedCalls = 0;
        return new ReverseAsyncWitnessCall(
            IntPtr.Zero,
            (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&RecordSucceed,
            witnessThrows ? (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&RecordFail : IntPtr.Zero,
            "Proto.member", throws);
    }

    private static void ReleaseRegisteredSource(IntPtr* slot)
    {
        if (slot[0] != IntPtr.Zero)
            ((delegate* unmanaged[Cdecl]<IntPtr, void>)slot[2])(slot[0]);
    }

    [Fact]
    public void RegisterCancellation_TaskCancelledBeforeTheCall_TokenIsAlreadyCancelled()
    {
        var slot = stackalloc IntPtr[4];
        slot[3] = (IntPtr)1; // the witness saw the cancellation before calling C#
        var token = NewCall(throws: true).RegisterCancellation((IntPtr)slot);
        try
        {
            Assert.True(token.IsCancellationRequested);
        }
        finally
        {
            ReleaseRegisteredSource(slot);
        }
    }

    [Fact]
    public void RegisterCancellation_LiveTask_TokenCancelsThroughTheSlot()
    {
        var slot = stackalloc IntPtr[4];
        var token = NewCall(throws: true).RegisterCancellation((IntPtr)slot);
        try
        {
            Assert.False(token.IsCancellationRequested);
            Assert.NotEqual(IntPtr.Zero, slot[0]);
            using var cancelled = new ManualResetEventSlim();
            using var registration = token.Register(cancelled.Set);
            ((delegate* unmanaged[Cdecl]<IntPtr, void>)slot[1])(slot[0]);
            Assert.True(cancelled.Wait(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            ReleaseRegisteredSource(slot);
        }
    }

    [Fact]
    public void RegisterCancellation_WitnessWithoutAnErrorEntry_RegistersNothing()
    {
        // A throwing requirement whose Swift witness cannot throw (a non-throwing sibling owns it)
        // has no way to report cancellation.
        var slot = stackalloc IntPtr[4];
        var token = NewCall(throws: true, witnessThrows: false).RegisterCancellation((IntPtr)slot);
        Assert.False(token.CanBeCanceled);
        Assert.Equal(IntPtr.Zero, slot[0]);
    }

    [Fact]
    public void Fail_MessageGetterThrows_StillResumesSwiftOnce()
    {
        var call = NewCall(throws: true);
        call.Fail(new MessageThrowsException());
        Assert.Equal(1, s_failCalls);
        Assert.Equal(typeof(MessageThrowsException).FullName, s_failMessage);

        call.Succeed(IntPtr.Zero);
        Assert.Equal(0, s_succeedCalls);
    }

    [Fact]
    public void Fail_MessageWithANul_KeepsTheTextAfterIt()
    {
        NewCall(throws: true).Fail(new InvalidOperationException("a\0b"));
        Assert.Equal("a�b", s_failMessage);
    }

    [Fact]
    public void Fail_OperationCanceled_ResumesWithCancellation()
    {
        NewCall(throws: true).Fail(new OperationCanceledException("stop"));
        Assert.Equal(1, s_failCalls);
        Assert.Null(s_failMessage);
    }

    private sealed class MessageThrowsException : Exception
    {
        public override string Message => throw new InvalidOperationException("no message");
    }
}
