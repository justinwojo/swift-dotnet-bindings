// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#if SWIFTUI_BRIDGE

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using RuntimeTestsApp.Infrastructure;

namespace RuntimeTestsApp.SwiftUIBridge;

/// <summary>
/// Tests for universal modifiers, lifecycle callbacks, view modifier chains,
/// generic views, and class param updates — cross-cutting patterns that
/// affect all bridge views but had zero test coverage.
/// </summary>
public class BridgeModifierAndLifecycleTests : TestBase
{
    public BridgeModifierAndLifecycleTests(TestResults results) : base(results) { }

    // --- Universal Modifiers (using EnumParamView as test vehicle) ---

    public void TestUniversalModifierTransitions()
    {
        var handle = BridgeNativeMethods.EnumParamView_Create(0);
        AssertTrue(handle != IntPtr.Zero, "Universal modifier transitions: created info session");
        try
        {
            var controller = BridgeNativeMethods.EnumParamView_GetViewController(handle);
            AssertTrue(controller != IntPtr.Zero, "Universal modifier transitions: initial controller");

            // These setters have no readback API. Check session and controller usability after each transition.
            void CheckSession(string modifier)
            {
                DrainBridgeUpdates();
                AssertEqual(controller, BridgeNativeMethods.EnumParamView_GetViewController(handle),
                    $"{modifier}: controller remains stable");
                AssertEqual(0, BridgeTestHelpers.EnumParamView_GetStyle(handle), $"{modifier}: info style is preserved");
            }

            BridgeNativeMethods.EnumParamView_SetFrame(handle, 1, 200.0, 1, 100.0);
            CheckSession("Frame with width and height");
            BridgeNativeMethods.EnumParamView_SetFrame(handle, 0, 0.0, 0, 0.0);
            CheckSession("Frame with two dimensions reset to nil");
            BridgeNativeMethods.EnumParamView_SetFrame(handle, 1, 150.0, 0, 0.0);
            CheckSession("Frame with width only");

            BridgeNativeMethods.EnumParamView_SetPadding(handle, 1, 16.0);
            CheckSession("Padding set to 16");
            BridgeNativeMethods.EnumParamView_SetPadding(handle, 0, 0.0);
            CheckSession("Padding reset to nil");

            BridgeNativeMethods.EnumParamView_SetBackground(handle, 1, 1.0, 0.0, 0.0, 1.0);
            CheckSession("Background set to red");
            BridgeNativeMethods.EnumParamView_SetBackground(handle, 0, 0.0, 0.0, 0.0, 0.0);
            CheckSession("Background reset to nil");

            BridgeNativeMethods.EnumParamView_SetForegroundColor(handle, 1, 0.0, 0.0, 1.0, 1.0);
            CheckSession("Foreground set to blue");
            BridgeNativeMethods.EnumParamView_SetCornerRadius(handle, 1, 8.0);
            CheckSession("Corner radius set to 8");
            BridgeNativeMethods.EnumParamView_SetOpacity(handle, 1, 0.5);
            CheckSession("Opacity set to 0.5");
            BridgeNativeMethods.EnumParamView_SetFont(handle, 1, 24.0);
            CheckSession("Font set to 24");
        }
        finally
        {
            BridgeNativeMethods.EnumParamView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        }
    }

    private static void DrainBridgeUpdates() =>
        Foundation.NSRunLoop.Current.RunUntil(Foundation.NSDate.FromTimeIntervalSinceNow(0.1));

    public void TestAllModifiers_Combined()
    {
        var handle = BridgeNativeMethods.EnumParamView_Create(1);
        AssertTrue(handle != IntPtr.Zero, "Combined universal modifiers: created warning session");
        try
        {
            var controller = BridgeNativeMethods.EnumParamView_GetViewController(handle);
            AssertTrue(controller != IntPtr.Zero, "Combined universal modifiers: initial controller");

            BridgeNativeMethods.EnumParamView_SetFrame(handle, 1, 300.0, 1, 200.0);
            BridgeNativeMethods.EnumParamView_SetPadding(handle, 1, 16.0);
            BridgeNativeMethods.EnumParamView_SetBackground(handle, 1, 0.2, 0.4, 0.6, 1.0);
            BridgeNativeMethods.EnumParamView_SetForegroundColor(handle, 1, 1.0, 1.0, 1.0, 1.0);
            BridgeNativeMethods.EnumParamView_SetCornerRadius(handle, 1, 12.0);
            BridgeNativeMethods.EnumParamView_SetOpacity(handle, 1, 0.8);
            BridgeNativeMethods.EnumParamView_SetFont(handle, 1, 18.0);
            DrainBridgeUpdates();
            AssertEqual(controller, BridgeNativeMethods.EnumParamView_GetViewController(handle),
                "Combined universal modifiers: controller remains stable");
            AssertEqual(1, BridgeTestHelpers.EnumParamView_GetStyle(handle),
                "Combined universal modifiers: warning style is preserved");
        }
        finally
        {
            BridgeNativeMethods.EnumParamView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        }
    }

    // --- Lifecycle Callbacks ---

    public unsafe void TestLifecycle_SetCallbacks()
    {
        DrainBridgeUpdates();
        LifecycleCallbackState.Reset();

        var titleBytes = Encoding.UTF8.GetBytes("lifecycle");
        fixed (byte* titlePtr = titleBytes)
        {
            var handle = BridgeNativeMethods.LifecycleTestView_Create((IntPtr)titlePtr, titleBytes.Length);
            AssertTrue(handle != IntPtr.Zero, "LifecycleTestView: created session");
            try
            {
                AssertEqual(0, BridgeTestHelpers.LifecycleTestView_FireOnAppear(handle),
                    "LifecycleTestView before registration: no onAppear callback");
                AssertEqual(0, LifecycleCallbackState.AppearCount, "LifecycleTestView before registration: zero onAppear calls");

                delegate* unmanaged[Cdecl]<IntPtr, void> onAppear = &LifecycleCallbackState.OnAppearCallback;
                delegate* unmanaged[Cdecl]<IntPtr, void> onDisappear = &LifecycleCallbackState.OnDisappearCallback;
                BridgeNativeMethods.LifecycleTestView_SetLifecycle(
                    handle, (IntPtr)onAppear, IntPtr.Zero, (IntPtr)onDisappear, IntPtr.Zero);

                for (var fire = 1; fire <= 3; fire++)
                {
                    AssertEqual(1, BridgeTestHelpers.LifecycleTestView_FireOnAppear(handle),
                        $"LifecycleTestView onAppear #{fire}: Swift invoked callback");
                    AssertEqual(fire, LifecycleCallbackState.AppearCount, $"LifecycleTestView onAppear #{fire}: cumulative calls");
                }
                AssertEqual(1, BridgeTestHelpers.LifecycleTestView_FireOnDisappear(handle),
                    "LifecycleTestView onDisappear: Swift invoked callback");
                AssertEqual(1, LifecycleCallbackState.DisappearCount, "LifecycleTestView onDisappear: one call");
            }
            finally
            {
                BridgeNativeMethods.LifecycleTestView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
                DrainBridgeUpdates();
            }
        }
    }

    public unsafe void TestLifecycle_OnExistingView()
    {
        // Verify lifecycle works on EnumParamView (universal, not just LifecycleTestView)
        LifecycleCallbackState.Reset();

        var handle = BridgeNativeMethods.EnumParamView_Create(0);
        AssertTrue(handle != IntPtr.Zero, "EnumParamView lifecycle: handle != 0");

        delegate* unmanaged[Cdecl]<IntPtr, void> onAppearPtr = &LifecycleCallbackState.OnAppearCallback;
        delegate* unmanaged[Cdecl]<IntPtr, void> onDisappearPtr = &LifecycleCallbackState.OnDisappearCallback;
        BridgeNativeMethods.EnumParamView_SetLifecycle(
            handle,
            (IntPtr)onAppearPtr, IntPtr.Zero,
            (IntPtr)onDisappearPtr, IntPtr.Zero);

        // Lifecycle is set but we can't fire it on EnumParamView without a test helper.
        // Verify SetLifecycle doesn't crash and view is still functional.
        var vcPtr = BridgeNativeMethods.EnumParamView_GetViewController(handle);
        AssertTrue(vcPtr != IntPtr.Zero, "EnumParamView lifecycle: GetVC != 0");
        var style = BridgeTestHelpers.EnumParamView_GetStyle(handle);
        AssertEqual(0, style, "EnumParamView lifecycle: style preserved");

        BridgeNativeMethods.EnumParamView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        TestLogger.Info("Lifecycle on existing view (EnumParamView): passed");
    }

    // --- View Modifier Chains (ModifiableView) ---

    public unsafe void TestModifiableView_AllModifiersCombined()
    {
        var titleBytes = Encoding.UTF8.GetBytes("combined");
        fixed (byte* titlePtr = titleBytes)
        {
            var handle = BridgeNativeMethods.ModifiableView_Create((IntPtr)titlePtr, titleBytes.Length);
            AssertTrue(handle != IntPtr.Zero, "ModifiableView: created session");
            try
            {
                AssertEqual(0, BridgeTestHelpers.ModifiableView_GetHighlighted(handle), "ModifiableView initial highlight is false");
                AssertEqual(-1, BridgeTestHelpers.ModifiableView_GetModEnabled(handle), "ModifiableView initial enabled is nil");

                BridgeNativeMethods.ModifiableView_SetHighlighted(handle, 1);
                DrainBridgeUpdates();
                AssertEqual(1, BridgeTestHelpers.ModifiableView_GetHighlighted(handle), "ModifiableView highlight turns true");

                BridgeNativeMethods.ModifiableView_SetOpacity(handle, 1, 0.5);
                DrainBridgeUpdates();
                AssertTrue(BridgeNativeMethods.ModifiableView_GetViewController(handle) != IntPtr.Zero,
                    "ModifiableView opacity 0.5: controller remains usable");

                BridgeNativeMethods.ModifiableView_SetEnabled(handle, 1, 1);
                DrainBridgeUpdates();
                AssertEqual(1, BridgeTestHelpers.ModifiableView_GetModEnabled(handle), "ModifiableView enabled turns true");
                AssertEqual(1, BridgeTestHelpers.ModifiableView_GetHighlighted(handle), "ModifiableView combined: highlight stays true");

                BridgeNativeMethods.ModifiableView_SetEnabled(handle, 1, 0);
                DrainBridgeUpdates();
                AssertEqual(0, BridgeTestHelpers.ModifiableView_GetModEnabled(handle), "ModifiableView enabled turns false");

                BridgeNativeMethods.ModifiableView_SetEnabled(handle, 0, 0);
                BridgeNativeMethods.ModifiableView_SetHighlighted(handle, 0);
                DrainBridgeUpdates();
                AssertEqual(-1, BridgeTestHelpers.ModifiableView_GetModEnabled(handle), "ModifiableView enabled resets to nil");
                AssertEqual(0, BridgeTestHelpers.ModifiableView_GetHighlighted(handle), "ModifiableView highlight resets to false");
            }
            finally
            {
                BridgeNativeMethods.ModifiableView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
            }
        }
    }

    // --- Generic Views ---

    public unsafe void TestGenericPlaceholderView()
    {
        var titleBytes = Encoding.UTF8.GetBytes("generic test");
        fixed (byte* titlePtr = titleBytes)
        {
            var handle = BridgeNativeMethods.GenericPlaceholderView_Create((IntPtr)titlePtr, titleBytes.Length);
            AssertTrue(handle != IntPtr.Zero, "GenericPlaceholderView handle != 0");

            var titleLen = BridgeTestHelpers.GenericPlaceholderView_GetTitleLength(handle);
            AssertEqual(12, titleLen, "GenericPlaceholderView title length");

            var vcPtr = BridgeNativeMethods.GenericPlaceholderView_GetViewController(handle);
            AssertTrue(vcPtr != IntPtr.Zero, "GenericPlaceholderView GetVC != 0");

            BridgeNativeMethods.GenericPlaceholderView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        }
        TestLogger.Info("GenericPlaceholderView: passed");
    }

    public void TestPlaceholderOnlyView()
    {
        // Zero C# params — bridge synthesizes the @ViewBuilder closure
        var handle = BridgeNativeMethods.PlaceholderOnlyView_Create();
        AssertTrue(handle != IntPtr.Zero, "PlaceholderOnlyView handle != 0");

        var alive = BridgeTestHelpers.PlaceholderOnlyView_IsAlive(handle);
        AssertEqual(1, alive, "PlaceholderOnlyView is alive");

        var vcPtr = BridgeNativeMethods.PlaceholderOnlyView_GetViewController(handle);
        AssertTrue(vcPtr != IntPtr.Zero, "PlaceholderOnlyView GetVC != 0");

        BridgeNativeMethods.PlaceholderOnlyView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        TestLogger.Info("PlaceholderOnlyView: passed");
    }

    // --- ClassParamView UpdateModel ---

    public void TestClassParamView_UpdateModel()
    {
        var modelPtr = BridgeTestHelpers.CreateSimpleModel(10);
        var handle = BridgeNativeMethods.ClassParamView_Create(modelPtr);
        AssertTrue(handle != IntPtr.Zero, "ClassParamView UpdateModel: handle != 0");

        var value = BridgeTestHelpers.ClassParamView_GetModelValue(handle);
        AssertEqual(10, value, "ClassParamView initial model value");

        // Create new model and update
        var newModelPtr = BridgeTestHelpers.CreateSimpleModel(99);
        BridgeNativeMethods.ClassParamView_UpdateModel(handle, newModelPtr);
        Foundation.NSRunLoop.Current.RunUntil((Foundation.NSDate)Foundation.NSDate.Now.AddSeconds(0.1));

        value = BridgeTestHelpers.ClassParamView_GetModelValue(handle);
        AssertEqual(99, value, "ClassParamView model value after update");

        BridgeNativeMethods.ClassParamView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        BridgeTestHelpers.FreeSimpleModel(modelPtr);
        BridgeTestHelpers.FreeSimpleModel(newModelPtr);
        TestLogger.Info("ClassParamView UpdateModel: passed");
    }
}

#endif
