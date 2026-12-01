// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#if SWIFTUI_BRIDGE

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using RuntimeTestsApp.Infrastructure;

namespace RuntimeTestsApp.SwiftUIBridge;

/// <summary>
/// Tests for two-way state binding: Update* functions that dynamically change
/// view state after creation via the ObservableObject pattern.
/// </summary>
public class BridgeStateUpdateTests : TestBase
{
    public BridgeStateUpdateTests(TestResults results) : base(results) { }

    // --- UpdatableCounterView: primitive + string updates ---

    public unsafe void TestUpdatableCounterView_CreateAndUpdate()
    {
        var labelBytes = Encoding.UTF8.GetBytes("Score");
        var updatedBytes = Encoding.UTF8.GetBytes("new label");
        fixed (byte* labelPtr = labelBytes)
        fixed (byte* updatedPtr = updatedBytes)
        {
            var handle = BridgeNativeMethods.UpdatableCounterView_Create(10, (IntPtr)labelPtr, labelBytes.Length);
            AssertTrue(handle != IntPtr.Zero, "UpdatableCounterView: created session");
            try
            {
                AssertEqual(10, BridgeTestHelpers.UpdatableCounterView_GetCount(handle), "UpdatableCounterView initial count");
                AssertEqual(5, BridgeTestHelpers.UpdatableCounterView_GetLabelLength(handle), "UpdatableCounterView initial label length");
                AssertTrue(BridgeNativeMethods.UpdatableCounterView_GetViewController(handle) != IntPtr.Zero,
                    "UpdatableCounterView initial controller");

                BridgeNativeMethods.UpdatableCounterView_UpdateCount(handle, 42);
                DrainBridgeUpdates();
                AssertEqual(42, BridgeTestHelpers.UpdatableCounterView_GetCount(handle), "UpdatableCounterView updated count");
                AssertEqual(5, BridgeTestHelpers.UpdatableCounterView_GetLabelLength(handle), "UpdatableCounterView count update preserves label");

                BridgeNativeMethods.UpdatableCounterView_UpdateLabel(handle, (IntPtr)updatedPtr, updatedBytes.Length);
                DrainBridgeUpdates();
                AssertEqual(9, BridgeTestHelpers.UpdatableCounterView_GetLabelLength(handle), "UpdatableCounterView updated label length");
                AssertEqual(42, BridgeTestHelpers.UpdatableCounterView_GetCount(handle), "UpdatableCounterView label update preserves count");
            }
            finally
            {
                BridgeNativeMethods.UpdatableCounterView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
            }
        }
    }

    private static void DrainBridgeUpdates(double seconds = 0.1) =>
        Foundation.NSRunLoop.Current.RunUntil(Foundation.NSDate.FromTimeIntervalSinceNow(seconds));

    // --- UpdatableMixedView: string + bool updates + closure ---

    public unsafe void TestUpdatableMixedView_ClosureStillWorks()
    {
        DrainBridgeUpdates();
        MixedActionState.Reset();
        delegate* unmanaged[Cdecl]<IntPtr, void> callback = &MixedActionState.OnActionCallback;
        var titleBytes = Encoding.UTF8.GetBytes("Hello");
        var updatedBytes = Encoding.UTF8.GetBytes("updated title");
        fixed (byte* titlePtr = titleBytes)
        fixed (byte* updatedPtr = updatedBytes)
        {
            var handle = BridgeNativeMethods.UpdatableMixedView_Create(
                (IntPtr)titlePtr, titleBytes.Length, 1, (IntPtr)callback, IntPtr.Zero);
            AssertTrue(handle != IntPtr.Zero, "UpdatableMixedView: created session");
            try
            {
                AssertEqual(5, BridgeTestHelpers.UpdatableMixedView_GetTitleLength(handle), "UpdatableMixedView initial title length");
                AssertEqual(1, BridgeTestHelpers.UpdatableMixedView_GetIsEnabled(handle), "UpdatableMixedView initially enabled");

                BridgeNativeMethods.UpdatableMixedView_UpdateTitle(handle, (IntPtr)updatedPtr, updatedBytes.Length);
                DrainBridgeUpdates();
                AssertEqual(13, BridgeTestHelpers.UpdatableMixedView_GetTitleLength(handle), "UpdatableMixedView updated title length");

                BridgeNativeMethods.UpdatableMixedView_UpdateIsEnabled(handle, 0);
                DrainBridgeUpdates();
                AssertEqual(0, BridgeTestHelpers.UpdatableMixedView_GetIsEnabled(handle), "UpdatableMixedView turns disabled");
                AssertEqual(0, MixedActionState.CallCount, "UpdatableMixedView state updates alone do not fire onTap");
                AssertEqual(1, BridgeTestHelpers.UpdatableMixedView_FireOnTap(handle), "UpdatableMixedView invokes onTap after mutation");
                DrainBridgeUpdates(0.5);
                AssertEqual(1, MixedActionState.CallCount, "UpdatableMixedView onTap callback fires once after mutation");

                BridgeNativeMethods.UpdatableMixedView_UpdateIsEnabled(handle, 1);
                DrainBridgeUpdates();
                AssertEqual(1, BridgeTestHelpers.UpdatableMixedView_GetIsEnabled(handle), "UpdatableMixedView turns enabled again");
            }
            finally
            {
                BridgeNativeMethods.UpdatableMixedView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
                DrainBridgeUpdates();
            }
        }
    }

    // --- Existing view Update functions (two-way state binding retrofit) ---

    public void TestEnumParamView_UpdateStyle()
    {
        var handle = BridgeNativeMethods.EnumParamView_Create(0); // AlertStyle.info
        AssertTrue(handle != IntPtr.Zero, "EnumParamView handle != 0");

        var style = BridgeTestHelpers.EnumParamView_GetStyle(handle);
        AssertEqual(0, style, "EnumParamView initial style = 0");

        // Update style from info(0) → warning(1)
        BridgeNativeMethods.EnumParamView_UpdateStyle(handle, 1);
        Foundation.NSRunLoop.Current.RunUntil((Foundation.NSDate)Foundation.NSDate.Now.AddSeconds(0.1));

        style = BridgeTestHelpers.EnumParamView_GetStyle(handle);
        AssertEqual(1, style, "EnumParamView style after update to warning");

        // Update style to error(2)
        BridgeNativeMethods.EnumParamView_UpdateStyle(handle, 2);
        Foundation.NSRunLoop.Current.RunUntil((Foundation.NSDate)Foundation.NSDate.Now.AddSeconds(0.1));

        style = BridgeTestHelpers.EnumParamView_GetStyle(handle);
        AssertEqual(2, style, "EnumParamView style after update to error");

        BridgeNativeMethods.EnumParamView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        TestLogger.Info("EnumParamView UpdateStyle: passed");
    }

    public unsafe void TestMixedParamView_UpdateStyleAndCount()
    {
        MixedActionState.Reset();
        delegate* unmanaged[Cdecl]<IntPtr, void> callbackPtr = &MixedActionState.OnActionCallback;
        var handle = BridgeNativeMethods.MixedParamView_Create(0, (IntPtr)callbackPtr, IntPtr.Zero, 10);

        var style = BridgeTestHelpers.MixedParamView_GetStyle(handle);
        AssertEqual(0, style, "MixedParamView initial style");
        var count = BridgeTestHelpers.MixedParamView_GetCount(handle);
        AssertEqual(10, count, "MixedParamView initial count");

        // Update both
        BridgeNativeMethods.MixedParamView_UpdateStyle(handle, 2);
        BridgeNativeMethods.MixedParamView_UpdateCount(handle, 99);
        Foundation.NSRunLoop.Current.RunUntil((Foundation.NSDate)Foundation.NSDate.Now.AddSeconds(0.1));

        style = BridgeTestHelpers.MixedParamView_GetStyle(handle);
        AssertEqual(2, style, "MixedParamView style after update");
        count = BridgeTestHelpers.MixedParamView_GetCount(handle);
        AssertEqual(99, count, "MixedParamView count after update");

        BridgeNativeMethods.MixedParamView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        TestLogger.Info("MixedParamView UpdateStyle+UpdateCount: passed");
    }
}

#endif
