// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#if SWIFTUI_BRIDGE

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
// The test library exports a public `CallConvCdecl` on purpose, to prove the generator qualifies
// the BCL names it emits. That makes a bare `CallConvCdecl` ambiguous here, where the calling
// convention is meant.
using CallConvCdecl = System.Runtime.CompilerServices.CallConvCdecl;

namespace RuntimeTestsApp.SwiftUIBridge;

/// <summary>
/// Tests for simple (non-async) SwiftUI bridge Views.
/// Validates BoundEnum, BoundType, TypedClosure, optional variants, and mixed params.
/// </summary>
public class BridgeSimpleViewTests : TestBase
{
    public BridgeSimpleViewTests(TestResults results) : base(results) { }

    public void TestEnumParamView()
    {
        var handle = BridgeNativeMethods.EnumParamView_Create(1); // AlertStyle.warning
        AssertTrue(handle != IntPtr.Zero, "EnumParamView handle != 0");

        var style = BridgeTestHelpers.EnumParamView_GetStyle(handle);
        AssertEqual(1, style, "EnumParamView style round-trip");

        var vcPtr = BridgeNativeMethods.EnumParamView_GetViewController(handle);
        AssertTrue(vcPtr != IntPtr.Zero, "EnumParamView GetVC != 0");

        BridgeNativeMethods.EnumParamView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        TestLogger.Info("EnumParamView: create/read/free cycle passed");
    }

    public void TestClassParamView()
    {
        var modelPtr = BridgeTestHelpers.CreateSimpleModel(99);
        AssertTrue(modelPtr != IntPtr.Zero, "CreateSimpleModel != 0");

        var handle = BridgeNativeMethods.ClassParamView_Create(modelPtr);
        AssertTrue(handle != IntPtr.Zero, "ClassParamView handle != 0");

        var value = BridgeTestHelpers.ClassParamView_GetModelValue(handle);
        AssertEqual(99, value, "ClassParamView model value round-trip");

        BridgeNativeMethods.ClassParamView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        BridgeTestHelpers.FreeSimpleModel(modelPtr);
        TestLogger.Info("ClassParamView: create/read/free cycle passed");
    }

    /// <summary>
    /// The typed <c>Session.ViewController</c> accessor must hand back a real, live
    /// <c>UIKit.UIViewController</c> managed peer for the native <c>UIHostingController</c> —
    /// the seam a .NET MAUI / UIKit consumer uses to embed the hosted SwiftUI view. This is the
    /// first test that crosses from the raw <c>IntPtr</c> handle into a typed UIKit object: it
    /// asserts the peer is non-null and that its native handle is the *same* controller the raw
    /// <c>GetViewController()</c> returns (proving <c>Runtime.GetNSObject</c> wrapped the actual
    /// hosting controller, not a placeholder or a copy).
    /// </summary>
    public void TestSessionViewControllerIsTypedUIViewController()
    {
        var model = new SimpleModel(value: 314);
        var session = ClassParamViewSession.Create(model);

        var rawVc = session.GetViewController();
        AssertTrue(rawVc != IntPtr.Zero, "raw GetViewController() != 0");

        var vc = session.ViewController;
        AssertTrue(vc != null, "typed ViewController is a non-null UIViewController peer");
        AssertTrue((IntPtr)vc!.Handle == rawVc,
            "typed ViewController.Handle must equal the raw GetViewController() pointer — " +
            "the managed peer wraps the actual native UIHostingController.");

        session.Dispose();
        TestLogger.Info("Session.ViewController: typed UIViewController peer wraps native hosting controller");
    }

    /// <summary>
    /// The typed <c>ViewController</c> property documents an embedding-ownership contract: the peer is
    /// non-owning, so the hosted controller lives as long as the session <em>until</em> it is embedded in
    /// a UIKit hierarchy, at which point the parent retains it and it stays valid past session disposal.
    /// This exercises that contract end to end (not just at creation): it embeds the controller as a child
    /// of a parent <c>UIViewController</c>, disposes the session — dropping the only Swift-side strong
    /// reference — and asserts the controller is still the same live, message-able native object the parent
    /// now owns. A freed object would crash on the post-dispose read, so reaching the end is the proof.
    /// </summary>
    public void TestEmbeddedViewControllerSurvivesSessionDispose()
    {
        var model = new SimpleModel(value: 271);
        var session = ClassParamViewSession.Create(model);

        var vc = session.ViewController;
        AssertTrue(vc != null, "typed ViewController is non-null before embedding");

        // Embed the hosted controller in a parent — the parent-retain a MAUI/UIKit consumer relies on
        // is what must keep the controller alive after the originating session is disposed.
        var parent = new UIKit.UIViewController();
        parent.AddChildViewController(vc!);
        parent.View!.AddSubview(vc!.View!);
        vc.DidMoveToParentViewController(parent);

        var handleBeforeDispose = (IntPtr)vc.Handle;

        session.Dispose();

        AssertTrue((IntPtr)vc.Handle == handleBeforeDispose,
            "embedded controller's native handle is unchanged after session dispose");
        AssertEqual(1, parent.ChildViewControllers.Length,
            "parent still retains the embedded child after session dispose");
        AssertTrue((IntPtr)parent.ChildViewControllers[0].Handle == handleBeforeDispose,
            "the retained child is the same native controller the session handed back");

        // Message the controller after disposal — a freed object would crash here.
        var title = vc.Title;
        TestLogger.Info($"Embedded ViewController survived session dispose (title='{title ?? "<null>"}')");

        parent.Dispose();
    }

    public unsafe void TestTypedClosureView()
    {
        TypedClosureState.Reset();

        delegate* unmanaged[Cdecl]<int, IntPtr, int> callbackPtr = &TypedClosureState.OnValueCallback;
        var handle = BridgeNativeMethods.TypedClosureView_Create((IntPtr)callbackPtr, IntPtr.Zero);
        AssertTrue(handle != IntPtr.Zero, "TypedClosureView handle != 0");

        var result = BridgeTestHelpers.TypedClosureView_InvokeClosure(handle, 42);
        AssertEqual(1, TypedClosureState.CallCount, "TypedClosureView callback fired");
        AssertEqual(42, TypedClosureState.LastArgValue, "TypedClosureView arg round-trip");
        AssertEqual(1, result, "TypedClosureView: 42 -> true -> 1");

        BridgeNativeMethods.TypedClosureView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        TestLogger.Info("TypedClosureView: create/invoke/free cycle passed");
    }

    public unsafe void TestMultiArgClosureView()
    {
        MultiArgClosureState.Reset();

        delegate* unmanaged[Cdecl]<int, int, IntPtr, void> callbackPtr = &MultiArgClosureState.OnEventCallback;
        var handle = BridgeNativeMethods.MultiArgClosureView_Create((IntPtr)callbackPtr, IntPtr.Zero);
        AssertTrue(handle != IntPtr.Zero, "MultiArgClosureView handle != 0");

        var result = BridgeTestHelpers.MultiArgClosureView_InvokeClosure(handle, 7, 1);
        AssertEqual(1, MultiArgClosureState.CallCount, "MultiArgClosureView callback fired");
        AssertEqual(7, MultiArgClosureState.LastVal, "MultiArgClosureView val round-trip");
        AssertTrue(MultiArgClosureState.LastFlag, "MultiArgClosureView flag round-trip");
        AssertEqual(1, result, "MultiArgClosureView invoke success");

        BridgeNativeMethods.MultiArgClosureView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        TestLogger.Info("MultiArgClosureView: create/invoke/free cycle passed");
    }

    public unsafe void TestMixedParamView()
    {
        MixedActionState.Reset();

        delegate* unmanaged[Cdecl]<IntPtr, void> callbackPtr = &MixedActionState.OnActionCallback;
        var handle = BridgeNativeMethods.MixedParamView_Create(1, (IntPtr)callbackPtr, IntPtr.Zero, 42);
        AssertTrue(handle != IntPtr.Zero, "MixedParamView handle != 0");

        var style = BridgeTestHelpers.MixedParamView_GetStyle(handle);
        AssertEqual(1, style, "MixedParamView style round-trip");

        var count = BridgeTestHelpers.MixedParamView_GetCount(handle);
        AssertEqual(42, count, "MixedParamView count round-trip");

        BridgeTestHelpers.MixedParamView_FireAction(handle);
        // onAction is dispatched async on main queue — pump the run loop to process it
        // (Thread.Sleep blocks the main thread, preventing dispatch processing)
        Foundation.NSRunLoop.Current.RunUntil((Foundation.NSDate)Foundation.NSDate.Now.AddSeconds(0.5));
        AssertTrue(MixedActionState.CallCount >= 1, "MixedParamView action callback fired");

        BridgeNativeMethods.MixedParamView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        TestLogger.Info("MixedParamView: create/read/callback/free cycle passed");
    }

    public void TestOptionalEnumWithValueAndNil()
    {
        foreach (var (label, hasValue, style) in new[] { ("some", 1, 2), ("nil", 0, 0) })
        {
            var handle = BridgeNativeMethods.OptionalEnumView_Create(hasValue, style);
            AssertTrue(handle != IntPtr.Zero, $"OptionalEnumView {label}: created session");
            try
            {
                AssertEqual(hasValue, BridgeTestHelpers.OptionalEnumView_HasValue(handle), $"OptionalEnumView {label}: presence");
                if (hasValue != 0)
                    AssertEqual(style, BridgeTestHelpers.OptionalEnumView_GetStyle(handle), $"OptionalEnumView {label}: style round-trip");
            }
            finally
            {
                BridgeNativeMethods.OptionalEnumView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
            }
        }
    }

    public void TestOptionalClassWithValueAndNil()
    {
        var model = BridgeTestHelpers.CreateSimpleModel(77);
        AssertTrue(model != IntPtr.Zero, "OptionalClassView some: created native model");
        try
        {
            CheckSession(model, "some", 1);
        }
        finally
        {
            BridgeTestHelpers.FreeSimpleModel(model);
        }
        CheckSession(IntPtr.Zero, "nil", 0);

        void CheckSession(IntPtr modelPtr, string label, int expectedPresence)
        {
            var handle = BridgeNativeMethods.OptionalClassView_Create(modelPtr);
            AssertTrue(handle != IntPtr.Zero, $"OptionalClassView {label}: created session");
            try
            {
                AssertEqual(expectedPresence, BridgeTestHelpers.OptionalClassView_HasValue(handle),
                    $"OptionalClassView {label}: presence");
                if (expectedPresence != 0)
                    AssertEqual(77, BridgeTestHelpers.OptionalClassView_GetModelValue(handle), $"OptionalClassView {label}: model value");
            }
            finally
            {
                BridgeNativeMethods.OptionalClassView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
            }
        }
    }

    public void TestClassParamLifetime()
    {
        BridgeTestHelpers.ResetSimpleModelDeinitCount();

        var modelPtr = BridgeTestHelpers.CreateSimpleModel(42);
        var sessionHandle = BridgeNativeMethods.ClassParamView_Create(modelPtr);
        AssertTrue(sessionHandle != IntPtr.Zero, "Lifetime: session created");

        // Free original model pointer — session should retain model
        BridgeTestHelpers.FreeSimpleModel(modelPtr);
        var afterModelFree = BridgeTestHelpers.GetSimpleModelDeinitCount();
        AssertEqual(0, afterModelFree, "Model alive while session holds it");

        // Free session — model should dealloc
        BridgeNativeMethods.ClassParamView_Free(sessionHandle, IntPtr.Zero, 0, IntPtr.Zero);
        var afterSessionFree = BridgeTestHelpers.GetSimpleModelDeinitCount();
        AssertEqual(1, afterSessionFree, "Model deallocated after session free");

        TestLogger.Info("ClassParamView lifetime: passed");
    }

    /// <summary>
    /// Generated SwiftUI bridge session classes (<c>ClassParamViewSession</c> et al.)
    /// own a native handle obtained via <c>Unmanaged.passRetained</c>. If a consumer
    /// constructs a session and forgets to <c>Dispose</c>, the GC-driven cleanup path
    /// must release the native session and any pinned <c>GCHandle</c>s rather than
    /// leaking them for the process lifetime.
    ///
    /// This test exercises that fallback: it allocates a <c>SimpleModel</c> and a
    /// <c>ClassParamViewSession</c> wrapping it inside a helper, lets the locals fall
    /// out of scope without calling <c>Dispose</c>, then forces a GC loop. The session
    /// finalizer should run <c>Dispose(false)</c> → native <c>Free</c> → Swift session
    /// <c>deinit</c> → drop the retained <c>SimpleModel</c>. Once the C# wrapper's
    /// SafeHandle finalizer also runs, the Swift <c>SimpleModel</c> reaches refcount
    /// zero and increments <c>deinitCount</c>.
    /// </summary>
    public void TestClassParamViewSessionFinalizerReleasesNativeHandle()
    {
        // Drain any SimpleModel instances orphaned by earlier tests before we
        // snapshot the counter. Without this, a straggler from a prior test
        // can finalize after our reset and false-pass the assertion below
        // even if this session's handle leaked.
        PumpFinalizersAndMainRunLoop(rounds: 3);

        BridgeTestHelpers.ResetSimpleModelDeinitCount();
        var baseline = BridgeTestHelpers.GetSimpleModelDeinitCount();
        AssertEqual(0, baseline,
            "deinitCount must be zero after pre-flush + reset — a non-zero baseline " +
            "means a SimpleModel is finalizing between Reset and the Get below, which " +
            "would defeat the per-test correlation.");

        CreateOrphanedSession(); // session+model locals fall out of scope here

        // Two-stage chain: first GC finalizes the session (which calls native Free
        // and drops the +1 retain on SimpleModel); second GC finalizes the C#
        // SimpleModel SafeHandle, which drops the last refcount and lets the Swift
        // SimpleModel reach deinit. Pump the main run loop between GC rounds so
        // the bridge's `_Free` async-dispatched cleanup actually executes — the
        // off-main async dispatch keeps the finalizer thread from deadlocking
        // against a main parked inside GC.WaitForPendingFinalizers, but the
        // resulting block sits queued on main until something spins the loop.
        int deinitCount = 0;
        for (int i = 0; i < 6; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Foundation.NSRunLoop.Current.RunUntil(Foundation.NSDate.FromTimeIntervalSinceNow(0.1));
            deinitCount = BridgeTestHelpers.GetSimpleModelDeinitCount();
            if (deinitCount >= 1) break;
        }

        AssertTrue(deinitCount >= 1,
            $"SimpleModel.deinitCount must be >= 1 after GC-only session teardown; " +
            $"observed {deinitCount}. A zero count means the session finalizer " +
            $"failed to release the native handle (the regression shape).");

        TestLogger.Info($"ClassParamViewSession finalizer released native handle (deinitCount={deinitCount})");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CreateOrphanedSession()
    {
        var model = new SimpleModel(value: 1234);
        var session = ClassParamViewSession.Create(model);
        AssertOrphanInvariants(session);
        // Deliberately no Dispose / using — exercises the finalizer path.
    }

    /// <summary>
    /// Pins the architectural fix where Swift owns GCHandle disposal: a session
    /// constructed with onAppear/onDisappear lifecycle callbacks carries pinned
    /// GCHandle pointers inside Swift state. Pre-fix, C# Dispose freed those
    /// handles immediately after invoking the (async-dispatched) native Free,
    /// leaving Swift state holding freed pointers until the queued release
    /// block ran — a UAF window that would crash if any callback fired. Post-fix
    /// the GCHandle disposal is routed through a Swift callback that runs only
    /// after <c>Unmanaged.release</c> completes inside the dispatched block.
    /// This test exercises the orphaned-finalize path with lifecycle handles
    /// attached and asserts no crash plus the same <c>SimpleModel.deinit</c>
    /// invariant the no-callback test enforces.
    /// </summary>
    public void TestClassParamViewSessionWithLifecycleHandlesSurvivesAsyncFreeOrdering()
    {
        PumpFinalizersAndMainRunLoop(rounds: 3);
        BridgeTestHelpers.ResetSimpleModelDeinitCount();
        var baseline = BridgeTestHelpers.GetSimpleModelDeinitCount();
        AssertEqual(0, baseline, "deinitCount must be zero after pre-flush + reset.");

        CreateOrphanedSessionWithLifecycle();

        int deinitCount = 0;
        for (int i = 0; i < 6; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Foundation.NSRunLoop.Current.RunUntil(Foundation.NSDate.FromTimeIntervalSinceNow(0.1));
            deinitCount = BridgeTestHelpers.GetSimpleModelDeinitCount();
            if (deinitCount >= 1) break;
        }

        AssertTrue(deinitCount >= 1,
            $"SimpleModel.deinitCount must be >= 1 after GC-only teardown of a " +
            $"session with lifecycle handles; observed {deinitCount}. A zero count " +
            $"means the GCHandle-aware Free path leaked the native handle or " +
            $"the Swift-side disposal callback never fired.");

        TestLogger.Info(
            $"ClassParamViewSession with lifecycle handles survived async-Free ordering " +
            $"(deinitCount={deinitCount})");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CreateOrphanedSessionWithLifecycle()
    {
        var model = new SimpleModel(value: 4321);
        Action onAppear = () => { /* never invoked under GC-only teardown */ };
        Action onDisappear = () => { /* never invoked under GC-only teardown */ };
        var session = ClassParamViewSession.Create(model, onAppear, onDisappear);
        AssertOrphanInvariants(session);
        // Deliberately no Dispose / using — exercises the finalizer + Swift-owned
        // GCHandle disposal path.
    }

    /// <summary>
    /// Direct contract test for the architectural fix. Drives the Swift _Free
    /// wrapper from a BACKGROUND thread (exercises the off-main DispatchQueue.main.async
    /// path) with a sentinel GCHandle in a NativeMemory buffer plus a test-controlled
    /// post-release trampoline. Asserts:
    ///   1. The trampoline fired.
    ///   2. The sentinel GCHandle was still allocated when the trampoline ran
    ///      (the caller did not free it before _Free completed).
    ///   3. <c>GetViewController(sessionHandle)</c> returns <c>IntPtr.Zero</c> from
    ///      inside the trampoline — proving the release block (which removes the
    ///      handle from liveHandles AND calls <c>Unmanaged.release</c>) executed
    ///      BEFORE the trampoline, i.e. ordering is post-release.
    ///   4. The trampoline observed itself running on the main thread (queued
    ///      release block, not the caller's background thread).
    /// </summary>
    public unsafe void TestClassParamViewFreeRunsPostReleaseTrampolineWithLiveHandle()
    {
        OrderedFreeTrampolineState.Reset();

        var sentinel = new object();
        var sentinelHandle = GCHandle.Alloc(sentinel);
        var sentinelPtr = GCHandle.ToIntPtr(sentinelHandle);

        var buffer = (IntPtr*)NativeMemory.Alloc((nuint)sizeof(IntPtr));
        buffer[0] = sentinelPtr;

        var modelPtr = BridgeTestHelpers.CreateSimpleModel(7777);
        AssertTrue(modelPtr != IntPtr.Zero, "CreateSimpleModel != 0");
        var handle = BridgeNativeMethods.ClassParamView_Create(modelPtr);
        AssertTrue(handle != IntPtr.Zero, "ClassParamView handle != 0");

        // Stash the session handle so the trampoline can probe liveHandles via
        // GetViewController(handle) — returns IntPtr.Zero iff the release block
        // already removed this handle from the live set.
        OrderedFreeTrampolineState.SessionHandle = handle;

        delegate* unmanaged[Cdecl]<IntPtr, int, void> trampolinePtr = &OrderedFreeTrampolineState.OnPostRelease;
        var bufPtr = (IntPtr)buffer;
        var trampolineIntPtr = (IntPtr)trampolinePtr;

        // Call _Free from a background thread to force the off-main DispatchQueue.main.async
        // path. The Swift release block then runs on the main run loop, which we pump below.
        var freeTask = Task.Run(() =>
        {
            BridgeNativeMethods.ClassParamView_Free(handle, bufPtr, 1, trampolineIntPtr);
        });

        for (int i = 0; i < 20; i++)
        {
            Foundation.NSRunLoop.Current.RunUntil(Foundation.NSDate.FromTimeIntervalSinceNow(0.1));
            if (OrderedFreeTrampolineState.Ran) break;
        }
        freeTask.Wait(TimeSpan.FromSeconds(2));

        BridgeTestHelpers.FreeSimpleModel(modelPtr);

        AssertTrue(OrderedFreeTrampolineState.Ran,
            "Post-release trampoline must fire after _Free's release block runs.");
        AssertTrue(OrderedFreeTrampolineState.SentinelWasAllocatedAtTrampoline,
            "Sentinel GCHandle must still be allocated when the post-release " +
            "trampoline runs — proves C# Dispose did NOT free it locally before " +
            "_Free invoked the post-release callback.");
        AssertTrue(OrderedFreeTrampolineState.RanOnMainThread,
            "Trampoline must run on the main thread — proves the off-main " +
            "DispatchQueue.main.async path queued the release block onto main " +
            "(rather than running it inline on the background caller thread).");
        AssertTrue(OrderedFreeTrampolineState.SessionRemovedFromLiveHandlesBeforeTrampoline,
            "GetViewController(sessionHandle) must return IntPtr.Zero from inside " +
            "the trampoline — proves the release block ran (removing handle from " +
            "liveHandles and calling Unmanaged.release) BEFORE the post-release " +
            "trampoline fired. A non-zero observation means trampoline-before-release " +
            "ordering has regressed.");

        TestLogger.Info("ClassParamView _Free post-release trampoline runs post-release on main (architectural ordering pinned)");
    }

    private static unsafe class OrderedFreeTrampolineState
    {
        public static IntPtr SessionHandle;
        public static volatile bool Ran;
        public static volatile bool SentinelWasAllocatedAtTrampoline;
        public static volatile bool RanOnMainThread;
        public static volatile bool SessionRemovedFromLiveHandlesBeforeTrampoline;

        public static void Reset()
        {
            SessionHandle = IntPtr.Zero;
            Ran = false;
            SentinelWasAllocatedAtTrampoline = false;
            RanOnMainThread = false;
            SessionRemovedFromLiveHandlesBeforeTrampoline = false;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void OnPostRelease(IntPtr buffer, int count)
        {
            RanOnMainThread = Foundation.NSThread.IsMain;
            if (SessionHandle != IntPtr.Zero)
            {
                var vc = BridgeNativeMethods.ClassParamView_GetViewController(SessionHandle);
                SessionRemovedFromLiveHandlesBeforeTrampoline = (vc == IntPtr.Zero);
            }
            if (buffer != IntPtr.Zero && count > 0)
            {
                var slots = (IntPtr*)buffer;
                var raw = slots[0];
                if (raw != IntPtr.Zero)
                {
                    var h = GCHandle.FromIntPtr(raw);
                    SentinelWasAllocatedAtTrampoline = h.IsAllocated;
                    if (h.IsAllocated) h.Free();
                }
                NativeMemory.Free((void*)buffer);
            }
            Ran = true;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AssertOrphanInvariants(ClassParamViewSession session)
    {
        if (session.Handle == IntPtr.Zero)
            throw new InvalidOperationException("Session handle must be non-zero before finalization");
    }

    private static void PumpFinalizersAndMainRunLoop(int rounds)
    {
        for (int i = 0; i < rounds; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Foundation.NSRunLoop.Current.RunUntil(Foundation.NSDate.FromTimeIntervalSinceNow(0.05));
        }
    }

    public unsafe void TestStringClosureView()
    {
        StringClosureState.Reset();

        delegate* unmanaged[Cdecl]<IntPtr, nint, IntPtr, void> callbackPtr = &StringClosureState.OnResultCallback;
        var handle = BridgeNativeMethods.StringClosureView_Create((IntPtr)callbackPtr, IntPtr.Zero);
        AssertTrue(handle != IntPtr.Zero, "StringClosureView handle != 0");

        // Invoke the closure via test helper with "hello"
        var testBytes = Encoding.UTF8.GetBytes("hello");
        fixed (byte* testPtr = testBytes)
        {
            var result = BridgeTestHelpers.StringClosureView_InvokeClosure(handle, (IntPtr)testPtr, testBytes.Length);
            AssertEqual(1, result, "StringClosureView invoke success");
        }

        AssertEqual(1, StringClosureState.CallCount, "StringClosureView callback fired");
        AssertEqual("hello", StringClosureState.LastValue!, "StringClosureView string round-trip");

        BridgeNativeMethods.StringClosureView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        TestLogger.Info("StringClosureView: create/invoke/free cycle passed");
    }

    public unsafe void TestClassClosureView()
    {
        ClassClosureState.Reset();
        BridgeTestHelpers.ResetSimpleModelDeinitCount();

        delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> callbackPtr = &ClassClosureState.OnModelCallback;
        var handle = BridgeNativeMethods.ClassClosureView_Create((IntPtr)callbackPtr, IntPtr.Zero);
        AssertTrue(handle != IntPtr.Zero, "ClassClosureView handle != 0");

        IntPtr modelPtr = IntPtr.Zero;
        int deinitsBeforeCallbackRelease = 0;
        try
        {
            modelPtr = BridgeTestHelpers.CreateSimpleModel(55);
            var result = BridgeTestHelpers.ClassClosureView_InvokeClosure(handle, modelPtr);
            AssertEqual(1, result, "ClassClosureView: Swift invocation completed");
            AssertEqual(1, ClassClosureState.CallCount, "ClassClosureView: callback fired once");
            AssertEqual(modelPtr, ClassClosureState.LastModelPtr, "ClassClosureView: callback received the original model");
        }
        finally
        {
            if (modelPtr != IntPtr.Zero)
                BridgeTestHelpers.FreeSimpleModel(modelPtr);
            deinitsBeforeCallbackRelease = BridgeTestHelpers.GetSimpleModelDeinitCount();
            if (ClassClosureState.LastModelPtr != IntPtr.Zero && deinitsBeforeCallbackRelease == 0)
                BridgeTestHelpers.FreeSimpleModel(ClassClosureState.LastModelPtr);
            BridgeNativeMethods.ClassClosureView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        }
        AssertEqual(0, deinitsBeforeCallbackRelease, "ClassClosureView: callback owns the model after the original owner releases it");
        AssertEqual(1, BridgeTestHelpers.GetSimpleModelDeinitCount(),
            "ClassClosureView: releasing the callback retain deinitializes the model once");
    }

    public unsafe void TestOptionalStringWithValueNilAndEmpty()
    {
        foreach (var (label, bytes, length, expectedPresence) in new[]
        {
            ("filled", Encoding.UTF8.GetBytes("test title"), 10, 1),
            ("nil", Array.Empty<byte>(), 0, 0),
            ("empty", new byte[1], 0, 1), // Non-null pointer with zero length encodes an empty string.
        })
        {
            fixed (byte* ptr = bytes)
            {
                var handle = BridgeNativeMethods.OptionalStringView_Create((IntPtr)ptr, length);
                AssertTrue(handle != IntPtr.Zero, $"OptionalStringView {label}: created session");
                try
                {
                    AssertEqual(expectedPresence, BridgeTestHelpers.OptionalStringView_HasValue(handle),
                        $"OptionalStringView {label}: presence");
                    if (expectedPresence != 0)
                        AssertEqual(length, BridgeTestHelpers.OptionalStringView_GetTitleLength(handle),
                            $"OptionalStringView {label}: title length");
                }
                finally
                {
                    BridgeNativeMethods.OptionalStringView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
                }
            }
        }
    }

    public unsafe void TestOptionalClosureWithCallbackAndNil()
    {
        delegate* unmanaged[Cdecl]<int, IntPtr, void> callback = &OptionalClosureState.OnCallback;
        foreach (var (label, callbackPtr, argument, expectedCalls) in new[]
        {
            ("callback", (IntPtr)callback, 99, 1),
            ("nil", IntPtr.Zero, 42, 0),
        })
        {
            OptionalClosureState.Reset();
            var handle = BridgeNativeMethods.OptionalClosureView_Create(callbackPtr, IntPtr.Zero);
            AssertTrue(handle != IntPtr.Zero, $"OptionalClosureView {label}: created session");
            try
            {
                // The Swift wrapper closure is present in both cases. A nil C callback makes it a no-op.
                AssertEqual(1, BridgeTestHelpers.OptionalClosureView_InvokeClosure(handle, argument),
                    $"OptionalClosureView {label}: wrapper closure exists");
                AssertEqual(expectedCalls, OptionalClosureState.CallCount, $"OptionalClosureView {label}: C callback count");
                if (expectedCalls != 0)
                    AssertEqual(argument, OptionalClosureState.LastValue, $"OptionalClosureView {label}: callback argument");
            }
            finally
            {
                BridgeNativeMethods.OptionalClosureView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
            }
        }
    }

    public unsafe void TestMixedStringView()
    {
        StringClosureState.Reset();

        delegate* unmanaged[Cdecl]<IntPtr, nint, IntPtr, void> callbackPtr = &StringClosureState.OnResultCallback;
        var titleBytes = Encoding.UTF8.GetBytes("mixed title");
        fixed (byte* titlePtr = titleBytes)
        {
            var handle = BridgeNativeMethods.MixedStringView_Create(
                (IntPtr)titlePtr, titleBytes.Length,
                (IntPtr)callbackPtr, IntPtr.Zero);
            AssertTrue(handle != IntPtr.Zero, "MixedStringView handle != 0");

            var titleLen = BridgeTestHelpers.MixedStringView_GetTitleLength(handle);
            AssertEqual(11, titleLen, "MixedStringView title length");

            // Invoke closure
            var resultBytes = Encoding.UTF8.GetBytes("result");
            fixed (byte* resultPtr = resultBytes)
            {
                var result = BridgeTestHelpers.MixedStringView_InvokeClosure(handle, (IntPtr)resultPtr, resultBytes.Length);
                AssertEqual(1, result, "MixedStringView invoke success");
            }

            AssertEqual(1, StringClosureState.CallCount, "MixedStringView callback fired");
            AssertEqual("result", StringClosureState.LastValue!, "MixedStringView result round-trip");

            BridgeNativeMethods.MixedStringView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        }
        TestLogger.Info("MixedStringView: create/read/invoke/free cycle passed");
    }
}

#endif
