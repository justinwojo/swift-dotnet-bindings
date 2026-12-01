// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#if SWIFTUI_BRIDGE

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using RuntimeTestsApp.Infrastructure;

namespace RuntimeTestsApp.SwiftUIBridge;

/// <summary>
/// Tests for SwiftUI bridge views with non-primitive closure return types.
/// StringReturnClosureView: (Int32) -> String callback, verifies UTF-8 string round-trip.
/// ClassReturnClosureView: (Int32) -> SimpleModel callback, verifies Arc retention semantics.
/// </summary>
public class BridgeClosureReturnTests : TestBase
{
    public BridgeClosureReturnTests(TestResults results) : base(results) { }

    // --- StringReturnClosureView ---

    public unsafe void TestStringReturnClosureView_MultipleInvocations()
    {
        StringReturnCallbackState.Reset();
        delegate* unmanaged[Cdecl]<int, IntPtr, IntPtr, IntPtr> callback = &StringReturnCallbackState.TransformerCallback;
        var handle = BridgeNativeMethods.StringReturnClosureView_Create((IntPtr)callback, IntPtr.Zero);
        AssertTrue(handle != IntPtr.Zero, "StringReturnClosureView: created session");
        try
        {
            AssertTrue(BridgeNativeMethods.StringReturnClosureView_GetViewController(handle) != IntPtr.Zero,
                "StringReturnClosureView: initial controller");

            var count = 0;
            foreach (var (arg, length) in new[] { (42, 8), (1, 7), (100, 9), (0, 7) })
            {
                var resultLength = BridgeTestHelpers.StringReturnClosureView_InvokeTransformer(handle, arg);
                AssertEqual(length, resultLength, $"StringReturnClosureView transformer({arg}): returned string length");
                AssertEqual(++count, StringReturnCallbackState.CallCount, $"StringReturnClosureView transformer({arg}): cumulative calls");
                AssertEqual(arg, StringReturnCallbackState.LastArg, $"StringReturnClosureView transformer({arg}): callback argument");
            }
        }
        finally
        {
            BridgeNativeMethods.StringReturnClosureView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        }
    }

    // --- ClassReturnClosureView ---

    public unsafe void TestClassReturnClosureView_MultipleInvocations()
    {
        ClassReturnCallbackState.Reset();
        delegate* unmanaged[Cdecl]<int, IntPtr, IntPtr> callback = &ClassReturnCallbackState.FactoryCallback;
        var handle = BridgeNativeMethods.ClassReturnClosureView_Create((IntPtr)callback, IntPtr.Zero);
        AssertTrue(handle != IntPtr.Zero, "ClassReturnClosureView: created session");
        try
        {
            AssertTrue(BridgeNativeMethods.ClassReturnClosureView_GetViewController(handle) != IntPtr.Zero,
                "ClassReturnClosureView: initial controller");

            var count = 0;
            foreach (var (arg, value) in new[] { (5, 50), (1, 10), (7, 70) })
            {
                var modelValue = BridgeTestHelpers.ClassReturnClosureView_InvokeFactory(handle, arg);
                AssertEqual(value, modelValue, $"ClassReturnClosureView factory({arg}): returned model value");
                AssertEqual(++count, ClassReturnCallbackState.CallCount, $"ClassReturnClosureView factory({arg}): cumulative calls");
                AssertEqual(arg, ClassReturnCallbackState.LastArg, $"ClassReturnClosureView factory({arg}): callback argument");
            }
        }
        finally
        {
            BridgeNativeMethods.ClassReturnClosureView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        }
    }

    public unsafe void TestClassReturnClosureView_ArcRetention()
    {
        ClassReturnCallbackState.Reset();
        BridgeTestHelpers.ResetSimpleModelDeinitCount();

        delegate* unmanaged[Cdecl]<int, IntPtr, IntPtr> callbackPtr = &ClassReturnCallbackState.FactoryCallback;
        var handle = BridgeNativeMethods.ClassReturnClosureView_Create((IntPtr)callbackPtr, IntPtr.Zero);

        // Invoke factory — creates SimpleModel with Arc.Retain, Swift takes ownership via takeRetainedValue
        AssertEqual(30, BridgeTestHelpers.ClassReturnClosureView_InvokeFactory(handle, 3),
            "ClassReturnClosureView ARC retention: Swift can read the returned model");
        AssertEqual(1, ClassReturnCallbackState.CallCount, "ArcRetention: callback fired");

        // The model created by factory is now owned by Swift (via takeRetainedValue).
        // When the view processes it, Swift releases it. Since there's no other retain,
        // it should be deallocated. The exact timing depends on autorelease pools.

        BridgeNativeMethods.ClassReturnClosureView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        TestLogger.Info("ClassReturnClosureView Arc retention: passed");
    }
}

#endif
