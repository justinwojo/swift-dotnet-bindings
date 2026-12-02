// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Threading;
using Microsoft.Win32.SafeHandles;

#nullable enable

namespace Swift.Runtime;

/// <summary>
/// Lightweight ARC-bridged SafeHandle for Swift class instances.
/// The handle IS the Swift object pointer (no buffer indirection).
///
/// Unlike <see cref="SwiftSafeHandle{T}"/> which owns an intermediate buffer,
/// <c>SwiftClassHandle&lt;T&gt;</c> directly holds the retained Swift object pointer.
/// ReleaseHandle calls <see cref="Arc.Release"/> to decrement the ARC reference count.
///
/// Finalizer-safe: the finalizer path calls <see cref="SwiftReleaseTrampoline.Release"/>
/// — a non-generic helper with a direct <c>[DllImport]</c> for <c>swift_release</c> —
/// instead of going through <see cref="Arc.Release"/>. This avoids triggering lazy
/// JIT compilation of <c>Arc.Release</c>'s managed body on the finalizer thread,
/// which empirically crashes Mono with the <c>jit-info.c:918 `!ji->async'</c>
/// assertion after CallConvSwift JIT state contamination. Explicit Dispose still
/// goes through <c>Arc.Release</c> on a user thread, where the defensive
/// double-release check is useful.
///
/// Process exit safety: During process exit, finalizer-triggered Arc.Release calls are
/// skipped to avoid crashes from Swift deinitializers running against a partially torn-down
/// runtime. Explicit Dispose() on a user thread still releases — Swift deinit may have
/// side effects (flushing, closing, persisting) that should run during graceful shutdown.
/// On NativeAOT/iOS, GC finalization can start before AppDomain.ProcessExit fires,
/// so the guard also checks Environment.HasShutdownStarted.
/// </summary>
[DebuggerDisplay("{DebugDisplay}")]
public sealed class SwiftClassHandle<T> : SafeHandleZeroOrMinusOneIsInvalid, ISwiftClassHandle where T : ISwiftObject
{
    /// <summary>
    /// Returns a SwiftClassHandle with a zero (invalid) value.
    /// </summary>
    public static readonly SwiftClassHandle<T> Zero = new SwiftClassHandle<T>(IntPtr.Zero);

    /// <summary>
    /// Tracks whether Dispose() was explicitly called (vs finalizer).
    /// Explicit Dispose always releases, even during process exit — Swift deinit
    /// may have side effects that should run during graceful shutdown.
    /// </summary>
    private volatile bool _explicitDispose;

    /// <summary>
    /// Null until the constructor starts override dispatch on a Swift bridge instance, then its
    /// <see cref="OverrideDispatch"/>. An explicit close that comes first stores
    /// <see cref="OverrideDispatch.Ended"/> instead, and dispatch then never starts.
    /// </summary>
    private OverrideDispatch? _overrideDispatch;

    /// <summary>
    /// Set by the first explicit close. The handle itself stays open while any reference on it is
    /// held (a member call in progress, or a call from Swift running a C# override), so this is
    /// what tells such a call's later arrivals that the object is disposed.
    /// </summary>
    private volatile bool _disposeRequested;

    /// <summary>
    /// Constructs a SwiftClassHandle from a retained Swift object pointer.
    /// The pointer must carry a +1 ARC retain that this handle takes ownership of.
    /// </summary>
    /// <param name="swiftObjectPointer">A retained Swift class object pointer.</param>
    public SwiftClassHandle(IntPtr swiftObjectPointer)
        : base(ownsHandle: true)
    {
        SetHandle(swiftObjectPointer);
        if (swiftObjectPointer != IntPtr.Zero)
            ReleasePathDiagnostics.OnOwningHandleCreated(this);
    }

    private string DebugDisplay => IsClosed || IsInvalid
        ? $"SwiftClassHandle<{typeof(T).Name}> [DISPOSED]"
        : $"SwiftClassHandle<{typeof(T).Name}> (0x{handle:X})";

    /// <summary>
    /// Disposes the handle, deterministically releasing the Swift ARC reference.
    /// Suppresses finalization since cleanup is already handled.
    ///
    /// Unlike struct handles, explicit Dispose is NOT required for correctness —
    /// the finalizer also calls Arc.Release safely. Use Dispose for deterministic
    /// cleanup of scarce resources (same pattern as FileStream).
    ///
    /// During process exit, finalizer-triggered Arc.Release is skipped, but
    /// explicit Dispose still releases — Swift deinit may have side effects.
    ///
    /// When Swift is running a C# override on the object at the time, Swift's later calls run
    /// Swift's implementation at once, but the handle stays open until the last such override
    /// returns, so the override can still call the object, its base implementation included.
    /// </summary>
    public new void Dispose()
    {
        _explicitDispose = true;
        GC.SuppressFinalize(this);
        base.Dispose();
    }

    /// <summary>
    /// Ends override dispatch on every explicit close (<see cref="Dispose()"/>,
    /// <see cref="System.Runtime.InteropServices.SafeHandle.Close"/>, or the
    /// <see cref="IDisposable"/> interface) before the release; finalization leaves it. A close
    /// while Swift is running a C# override on the object does not wait for it: the reference the
    /// call holds (<see cref="ISwiftClassHandle.TryEnterOverrideCall"/>) defers the release until it
    /// returns, as any reference on a <see cref="System.Runtime.InteropServices.SafeHandle"/> does.
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposeRequested = true;
            EndOverrideDispatch();
        }
        base.Dispose(disposing);
    }

    /// <inheritdoc/>
    bool ISwiftClassHandle.IsDisposeRequested => _disposeRequested;

    /// <inheritdoc/>
    bool ISwiftClassHandle.TryEnterOverrideCall()
    {
        if (_disposeRequested)
            return false;
        var added = false;
        try
        {
            DangerousAddRef(ref added);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        // A close that ran before the reference was taken: the call runs Swift's implementation.
        if (!_disposeRequested)
            return true;
        DangerousRelease();
        return false;
    }

    /// <inheritdoc/>
    void ISwiftClassHandle.ExitOverrideCall() => DangerousRelease();

    /// <summary>
    /// True when the Swift instance is a bridge subclass that dispatches overridden members to the
    /// C# object owning this handle. A generated member then reaches Swift's own implementation
    /// through the bridge's <c>super</c>, since a call through Swift's dynamic dispatch would land
    /// back in the C# override. Generated bindings read this; it is not meant for application code.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public bool IsOverrideBridged => Volatile.Read(ref _overrideDispatch) is { IsStarted: true };

    /// <summary>
    /// Registers <paramref name="peer"/> and activates <paramref name="mask"/> on the Swift bridge
    /// instance, unless an explicit close already ran. Holds a reference on the handle and the
    /// dispatch's lock throughout, so a close waits for activation and then undoes it.
    /// </summary>
    internal unsafe void StartOverrideDispatch(object peer, ulong mask,
        delegate*<IntPtr, long, ulong, void> activate, delegate*<IntPtr, void> deactivate)
    {
        var dispatch = new OverrideDispatch(peer, deactivate);
        // Locked before it is published: a close that finds it waits until activation is done.
        lock (dispatch)
        {
            if (Interlocked.CompareExchange(ref _overrideDispatch, dispatch, null) is not null)
                return;
            var added = false;
            try
            {
                DangerousAddRef(ref added);
                var id = InteropServices.SwiftOverrideRegistry.Register(peer, this);
                dispatch.Id = id;
                // The registration must be visible to any thread before Swift can hand it the id.
                Interlocked.MemoryBarrier();
                activate(handle, id, mask);
            }
            catch (ObjectDisposedException)
            {
                // Closed by a path that does not end dispatch first: nothing to activate.
                dispatch.Peer = null;
            }
            finally
            {
                if (added)
                    DangerousRelease();
            }
        }
    }

    /// <summary>
    /// Ends override dispatch on an explicit close: Swift's later calls of the overridden members
    /// run Swift's implementation. The Swift instance stops carrying the registration before the
    /// registration is revoked, so a call racing the close either still reaches the C# object or
    /// runs Swift's implementation, and is never taken for a call after garbage collection.
    /// Finalization deliberately does not end it: a collected object Swift still calls is a
    /// lifetime error the registry reports.
    /// </summary>
    /// <remarks>
    /// Every close takes the dispatch's lock, so none returns while another is still ending
    /// dispatch, and a close that comes before activation prevents it. No user code runs under
    /// the lock: an override that disposes its own object takes it on its own.
    /// </remarks>
    private unsafe void EndOverrideDispatch()
    {
        var dispatch = Interlocked.CompareExchange(ref _overrideDispatch, OverrideDispatch.Ended, null);
        if (dispatch is null || !dispatch.IsStarted)
            return;
        lock (dispatch)
        {
            var id = dispatch.Id;
            if (id == 0)
                return;
            var added = false;
            try
            {
                DangerousAddRef(ref added);
                dispatch.Deactivate(handle);
            }
            catch (ObjectDisposedException)
            {
                // Already released: the Swift instance is gone with its registration.
            }
            finally
            {
                if (added)
                    DangerousRelease();
            }
            InteropServices.SwiftOverrideRegistry.Revoke(id);
            dispatch.Id = 0;
            dispatch.Peer = null;
        }
    }

    /// <summary>
    /// Releases the Swift ARC reference. Called by both explicit Dispose and finalizer.
    /// Thread-safe: swift_release is an atomic decrement. Swift deinit may run but
    /// has no thread affinity requirement (same as ObjC dealloc in Xamarin).
    ///
    /// During process exit, finalizer-triggered releases are skipped to avoid crashes
    /// from Swift deinitializers running against a partially torn-down Swift runtime.
    /// Explicit Dispose() still releases — the caller is on a user thread where Swift
    /// deinit side effects (flushing, closing) should still run during graceful shutdown.
    /// On NativeAOT/iOS, GC finalization can start before AppDomain.ProcessExit fires,
    /// so the guard also checks Environment.HasShutdownStarted.
    /// </summary>
    protected override bool ReleaseHandle()
    {
        if (handle == IntPtr.Zero)
            return true;

        // During process exit, skip Arc.Release for finalizer-triggered cleanup only.
        // Explicit Dispose() still releases — Swift deinit may flush/close/persist.
        // On NativeAOT/iOS, GC finalization can start before ProcessExit fires,
        // and the Swift runtime may already be partially torn down.
        if (SwiftExitGuard.IsProcessExiting && !_explicitDispose)
        {
            handle = IntPtr.Zero;
            return true;
        }

        try
        {
            if (_explicitDispose)
            {
                // Explicit Dispose runs on a user thread — safe to take the
                // defensive Arc.Release path (with the swift_isDeallocating check).
                Arc.Release(handle);
            }
            else
            {
                // GC finalizer thread: skip Arc.Release's managed wrapper to
                // avoid Mono's `jit-info.c:918 !ji->async` crash. Call swift_release
                // directly via the non-generic SwiftReleaseTrampoline. SafeHandle
                // already guarantees ReleaseHandle is invoked at most once, so the
                // defensive double-release check from Arc.Release is unnecessary
                // here. See the SwiftReleaseTrampoline doc comment for details.
                SwiftReleaseTrampoline.Release(handle);
            }
        }
        catch
        {
            // Swallow — ReleaseHandle must not throw per SafeHandle contract.
        }

        handle = IntPtr.Zero;
        return true;
    }
}

/// <summary>
/// The runtime's view of a <see cref="SwiftClassHandle{T}"/> whatever its type argument.
/// </summary>
internal interface ISwiftClassHandle
{
    /// <summary>
    /// True once the handle was explicitly closed, even while a reference held on it keeps it open.
    /// </summary>
    bool IsDisposeRequested { get; }

    /// <summary>
    /// Takes a reference on the handle for a call from Swift that is about to run a C# override, so
    /// a close during the call releases the Swift instance only when the call returns. False once
    /// the handle was closed: the call runs Swift's implementation.
    /// </summary>
    bool TryEnterOverrideCall();

    /// <summary>Releases the reference <see cref="TryEnterOverrideCall"/> took.</summary>
    void ExitOverrideCall();
}

/// <summary>
/// Override dispatch of one Swift bridge instance: the registration id while it is active, the C#
/// object it dispatches to, and how to clear it on the Swift instance. Its own lock serializes
/// activation and every close.
/// </summary>
internal sealed unsafe class OverrideDispatch
{
    /// <summary>Stored by a close that comes before activation.</summary>
    public static readonly OverrideDispatch Ended = new(null, null);

    public OverrideDispatch(object? peer, delegate*<IntPtr, void> deactivate)
    {
        Peer = peer;
        Deactivate = deactivate;
    }

    public bool IsStarted => !ReferenceEquals(this, Ended);

    /// <summary>The registration id; zero before activation and once ended.</summary>
    public long Id;

    /// <summary>
    /// The C# object the bridge instance dispatches to, held strongly while dispatch is active.
    /// Whatever keeps the handle alive across a native call (the marshaller's reference for an
    /// argument, a member's own reference for <c>this</c>) then keeps the object alive too, so
    /// Swift's callbacks during the call find it. Cleared when dispatch ends.
    /// </summary>
    public object? Peer;

    public readonly delegate*<IntPtr, void> Deactivate;
}
