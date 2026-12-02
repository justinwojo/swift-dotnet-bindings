// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Swift.Runtime;

/// <summary>
/// One call from Swift into a C# implementation of an <c>async</c> Swift protocol requirement.
/// </summary>
/// <remarks>
/// <para>The generated Swift witness suspends on a continuation and calls the C# receiver with a
/// retained pointer to its per-call state and the addresses of two Swift functions: one that resumes
/// the call with a result and one that resumes it with an error. The receiver reads its arguments,
/// starts the implementation's <see cref="Task"/> and returns at once, so no Swift thread waits on C#.
/// When the task settles this object resumes the Swift call exactly once:</para>
/// <list type="bullet">
/// <item>a result is marshalled into a native buffer the Swift side reads and frees;</item>
/// <item>an <see cref="OperationCanceledException"/> resumes the call with Swift's
/// <c>CancellationError</c>;</item>
/// <item>any other exception resumes it with a Swift error carrying the exception's message.</item>
/// </list>
/// <para>A witness declared without <c>throws</c> passes no error function and has no error to resume
/// with, so an exception from the implementation terminates the process with a message naming the
/// requirement, as an exception escaping a synchronous non-throwing requirement does. That is also
/// the case for a throwing requirement whose Swift witness is non-throwing because another protocol
/// of its module declares the same requirement without <c>throws</c>.</para>
/// <para>For a throwing witness Swift's task cancellation reaches the implementation through the
/// <see cref="CancellationToken"/> it receives: the receiver registers a cancellation source in a
/// four-word slot the Swift witness provides, the witness cancels it from its cancellation handler,
/// and releases it once the call has settled. A task cancelled before the call hands the
/// implementation a token that is already cancelled. Cancellation only requests: the call still
/// settles from whatever the implementation's task does.</para>
/// </remarks>
public sealed class ReverseAsyncWitnessCall
{
    private readonly IntPtr _callState;
    private readonly IntPtr _succeedFunction;
    private readonly IntPtr _failFunction;
    private readonly string _member;
    private readonly bool _declaredThrows;
    private readonly bool _throws;
    private int _settled;

    /// <summary>Creates the completion for one call.</summary>
    /// <param name="callState">The Swift call state, retained once for this object to consume.</param>
    /// <param name="succeedFunction">The Swift <c>(state, resultBuffer)</c> resume function.</param>
    /// <param name="failFunction">The Swift <c>(state, utf8Message?)</c> resume function, a null message
    /// meaning cancellation; <see cref="IntPtr.Zero"/> from a witness that cannot throw.</param>
    /// <param name="member">The protocol requirement, for diagnostics.</param>
    /// <param name="throws">Whether the requirement is declared <c>throws</c>.</param>
    public ReverseAsyncWitnessCall(IntPtr callState, IntPtr succeedFunction, IntPtr failFunction, string member, bool throws)
    {
        _callState = callState;
        _succeedFunction = succeedFunction;
        _failFunction = failFunction;
        _member = member;
        _declaredThrows = throws;
        _throws = throws && failFunction != IntPtr.Zero;
    }

    /// <summary>
    /// Creates the token handed to the implementation and registers its source with the Swift
    /// witness through <paramref name="cancelSlot"/> (four pointer words: the source handle, its
    /// cancel function and its release function, which this writes, then a word the witness sets
    /// when the Swift task was cancelled before the call, which cancels the source at once). A
    /// non-throwing witness has no way to report cancellation, so the implementation gets
    /// <see cref="CancellationToken.None"/> and nothing is registered.
    /// </summary>
    public unsafe CancellationToken RegisterCancellation(IntPtr cancelSlot)
    {
        if (!_throws || cancelSlot == IntPtr.Zero)
            return CancellationToken.None;

        var source = new CancellationTokenSource();
        var slot = (IntPtr*)cancelSlot;
        // Cancelled before anything observes the token, so the implementation starts cancelled and
        // no callback runs on this Swift thread.
        if (slot[3] != IntPtr.Zero)
            source.Cancel();
        var handle = GCHandle.Alloc(source);
        slot[1] = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, void>)&CancelSource;
        slot[2] = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, void>)&ReleaseSource;
        slot[0] = GCHandle.ToIntPtr(handle);
        return source.Token;
    }

    /// <summary>
    /// Runs <paramref name="start"/> on the thread pool and resumes the Swift call with its result,
    /// marshalled by <paramref name="marshal"/> into the buffer the Swift witness reads.
    /// </summary>
    public void Start<T>(Func<Task<T>> start, Func<T, IntPtr> marshal)
    {
        _ = Task.Run(async () =>
        {
            T result;
            try
            {
                result = await start().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fail(ex);
                return;
            }

            IntPtr buffer;
            try
            {
                buffer = marshal(result);
            }
            catch (Exception ex)
            {
                Fail(ex);
                return;
            }
            Succeed(buffer);
        });
    }

    /// <summary>Runs <paramref name="start"/> on the thread pool and resumes the Swift call when it completes.</summary>
    public void StartVoid(Func<Task> start)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await start().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fail(ex);
                return;
            }
            Succeed(IntPtr.Zero);
        });
    }

    /// <summary>
    /// Resumes the Swift call with <paramref name="resultBuffer"/> (<see cref="IntPtr.Zero"/> for a
    /// requirement with no result). Only the first settlement reaches Swift.
    /// </summary>
    public unsafe void Succeed(IntPtr resultBuffer)
    {
        if (Interlocked.Exchange(ref _settled, 1) != 0)
            return;
        ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)_succeedFunction)(_callState, resultBuffer);
    }

    /// <summary>
    /// Resumes the Swift call with the error <paramref name="exception"/> maps to. Only the first
    /// settlement reaches Swift. On a non-throwing requirement this terminates the process.
    /// </summary>
    public unsafe void Fail(Exception exception)
    {
        if (Interlocked.Exchange(ref _settled, 1) != 0)
            return;

        if (!_throws)
        {
            var why = _declaredThrows
                ? "Swift reaches it through a witness without 'throws' (another protocol of its module declares the same requirement without 'throws')"
                : "Swift declares it without 'throws'";
            var fatal = $"[SwiftBindings] An exception escaped the C# implementation of the async requirement '{_member}'. " +
                why + ", so the call has no error to resume with: ";
            // The settlement is claimed, so nothing may throw before the process ends: an exception
            // whose ToString throws is named by its type and not handed to FailFast.
            string detail;
            try
            {
                detail = exception.ToString();
            }
            catch
            {
                Environment.FailFast(fatal + exception.GetType().FullName);
                return;
            }
            Environment.FailFast(fatal + detail, exception);
            return;
        }

        var fail = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)_failFunction;
        if (exception is OperationCanceledException)
        {
            fail(_callState, IntPtr.Zero);
            return;
        }

        // The settlement is already claimed, so nothing here may throw: a Message getter that does
        // falls back to the type name. Swift reads the text up to its first NUL.
        string? text;
        try
        {
            text = exception.Message;
        }
        catch
        {
            text = null;
        }
        text ??= exception.GetType().FullName ?? "error";
        var message = System.Text.Encoding.UTF8.GetBytes(text.Replace('\0', '\uFFFD') + "\0");
        fixed (byte* utf8 = message)
        {
            fail(_callState, (IntPtr)utf8);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void CancelSource(IntPtr handle)
    {
        try
        {
            // Called from Swift's cancellation handler: mark the token cancelled now and run its
            // callbacks on the pool, never on the Swift thread that requested the cancellation.
            if (GCHandle.FromIntPtr(handle).Target is CancellationTokenSource source)
                _ = source.CancelAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SwiftBindings] Ignoring a failed cancellation request: {ex}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void ReleaseSource(IntPtr handle)
    {
        // The source is never disposed: a cancellation still running its callbacks keeps using it,
        // and a source without a timer holds nothing that needs disposal.
        GCHandle.FromIntPtr(handle).Free();
    }
}
