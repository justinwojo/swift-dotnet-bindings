// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#if SWIFTUI_BRIDGE

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;

namespace RuntimeTestsApp.SwiftUIBridge;

/// <summary>
/// Runtime tests for SwiftUI bridge views exercising each supported parameter gate
/// end-to-end on the iOS Simulator:
///   NoParamBlurView       — zero-param init
///   PlayerStyleView       — class + string params
///   FormatActionView      — non-raw-value enum / BoundStruct param
///   FormatMenuView        — closure with BoundStruct arg
///   RichToolbarView       — dual string params
/// </summary>
public class ValidationPatternBridgeTests : TestBase
{
    public ValidationPatternBridgeTests(TestResults results) : base(results) { }

    // ────────────────────────────────────────────────────────────────
    // NoParamBlurView — zero-param init pattern
    // ────────────────────────────────────────────────────────────────

    public void TestNoParamBlurView_FreeInvalidatesHandle()
    {
        var handle = BridgeNativeMethods.NoParamBlurView_Create();
        AssertTrue(handle != IntPtr.Zero, "NoParamBlurView before free: created session");
        try
        {
            AssertTrue(BridgeNativeMethods.NoParamBlurView_GetViewController(handle) != IntPtr.Zero,
                "NoParamBlurView before free: controller is available");
        }
        finally
        {
            BridgeNativeMethods.NoParamBlurView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        }
        AssertEqual(IntPtr.Zero, BridgeNativeMethods.NoParamBlurView_GetViewController(handle),
            "NoParamBlurView after free: controller lookup rejects released session");
    }

    // ────────────────────────────────────────────────────────────────
    // PlayerStyleView — class + string params pattern
    // ────────────────────────────────────────────────────────────────

    public unsafe void TestPlayerStyleView_CreateWithClassAndString()
    {
        var modelPtr = BridgeTestHelpers.CreateSimpleModel(42);
        AssertTrue(modelPtr != IntPtr.Zero, "CreateSimpleModel != 0");

        var titleBytes = Encoding.UTF8.GetBytes("My Video");
        fixed (byte* titlePtr = titleBytes)
        {
            var handle = BridgeNativeMethods.PlayerStyleView_Create(modelPtr, (IntPtr)titlePtr, titleBytes.Length);
            AssertTrue(handle != IntPtr.Zero, "PlayerStyleView handle != 0");

            var vcPtr = BridgeNativeMethods.PlayerStyleView_GetViewController(handle);
            AssertTrue(vcPtr != IntPtr.Zero, "PlayerStyleView GetVC != 0");

            var playerValue = BridgeTestHelpers.PlayerStyleView_GetPlayerValue(handle);
            AssertEqual(42, playerValue, "PlayerStyleView model value round-trip");

            BridgeNativeMethods.PlayerStyleView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        }
        BridgeTestHelpers.FreeSimpleModel(modelPtr);
        TestLogger.Info("PlayerStyleView: class + string create/read/free passed");
    }

    // ────────────────────────────────────────────────────────────────
    // FormatActionView — BoundStruct param pattern
    // ────────────────────────────────────────────────────────────────

    public void TestFormatActionView_OutcomesRoundTrip()
    {
        var cases = new (string Label, int Value, int Completed, Func<int, IntPtr> CreateOutcome)[]
        {
            ("completed", 42, 1, static value => BridgeTestHelpers.CreateTransformOutcome_Completed(value)),
            ("failed", -1, 0, static value => BridgeTestHelpers.CreateTransformOutcome_Failed(value)),
        };
        foreach (var (label, value, completed, createOutcome) in cases)
        {
            var outcome = createOutcome(value);
            AssertTrue(outcome != IntPtr.Zero, $"FormatActionView {label}: created native outcome");
            try
            {
                var handle = BridgeNativeMethods.FormatActionView_Create(outcome);
                AssertTrue(handle != IntPtr.Zero, $"FormatActionView {label}: created session");
                try
                {
                    AssertTrue(BridgeNativeMethods.FormatActionView_GetViewController(handle) != IntPtr.Zero,
                        $"FormatActionView {label}: controller is available");
                    AssertEqual(value, BridgeTestHelpers.FormatActionView_GetOutcomeValue(handle),
                        $"FormatActionView {label}: outcome value");
                    AssertEqual(completed, BridgeTestHelpers.FormatActionView_IsCompleted(handle),
                        $"FormatActionView {label}: outcome case");
                }
                finally
                {
                    BridgeNativeMethods.FormatActionView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
                }
            }
            finally
            {
                BridgeTestHelpers.FreeTransformOutcome(outcome);
            }
        }
    }

    // ────────────────────────────────────────────────────────────────
    // FormatMenuView — closure with BoundStruct arg pattern
    // ────────────────────────────────────────────────────────────────

    public unsafe void TestFormatMenuView_ClosureFiresWithBoundStruct()
    {
        FormatMenuCallbackState.Reset();

        delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> callbackPtr = &FormatMenuCallbackState.OnFormatCallback;
        var handle = BridgeNativeMethods.FormatMenuView_Create((IntPtr)callbackPtr, IntPtr.Zero);
        AssertTrue(handle != IntPtr.Zero, "FormatMenuView handle != 0");

        var vcPtr = BridgeNativeMethods.FormatMenuView_GetViewController(handle);
        AssertTrue(vcPtr != IntPtr.Zero, "FormatMenuView GetVC != 0");

        // Invoke the closure from Swift side with .completed(result: 99)
        var invokeResult = BridgeTestHelpers.FormatMenuView_InvokeOnFormat(handle, 1, 99);
        AssertEqual(1, invokeResult, "FormatMenuView invoke succeeded");
        AssertEqual(1, FormatMenuCallbackState.CallCount, "FormatMenuView callback fired once");
        AssertTrue(FormatMenuCallbackState.LastOutcomePtr != IntPtr.Zero, "FormatMenuView outcome ptr != 0");

        // Free the heap-allocated BoundStruct received from the closure callback
        BridgeTestHelpers.FreeTransformOutcome(FormatMenuCallbackState.LastOutcomePtr);

        BridgeNativeMethods.FormatMenuView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
        TestLogger.Info("FormatMenuView: BoundStruct closure fire passed");
    }

    // ────────────────────────────────────────────────────────────────
    // RichToolbarView — dual string params pattern
    // ────────────────────────────────────────────────────────────────

    public unsafe void TestRichToolbarView_DualStringParams()
    {
        foreach (var (label, title, subtitle) in new[]
        {
            ("filled", "Bold", "Toggle bold formatting"),
            ("empty", "", ""),
        })
        {
            var titleBytes = Encoding.UTF8.GetBytes(title);
            var subtitleBytes = Encoding.UTF8.GetBytes(subtitle);
            fixed (byte* titlePtr = titleBytes)
            fixed (byte* subtitlePtr = subtitleBytes)
            {
                var handle = BridgeNativeMethods.RichToolbarView_Create(
                    (IntPtr)titlePtr, titleBytes.Length, (IntPtr)subtitlePtr, subtitleBytes.Length);
                AssertTrue(handle != IntPtr.Zero, $"RichToolbarView {label}: created session");
                try
                {
                    AssertTrue(BridgeNativeMethods.RichToolbarView_GetViewController(handle) != IntPtr.Zero,
                        $"RichToolbarView {label}: controller is available");
                    AssertEqual(titleBytes.Length, BridgeTestHelpers.RichToolbarView_GetTitleLength(handle),
                        $"RichToolbarView {label}: title length");
                    AssertEqual(subtitleBytes.Length, BridgeTestHelpers.RichToolbarView_GetSubtitleLength(handle),
                        $"RichToolbarView {label}: subtitle length");
                }
                finally
                {
                    BridgeNativeMethods.RichToolbarView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
                }
            }
        }
    }

    // ────────────────────────────────────────────────────────────────
    // BindingToggleView — Binding<Bool> gate
    // Tests $state.isOn Binding projection at runtime.
    // ────────────────────────────────────────────────────────────────

    public void TestBindingToggleView_UpdateToggle()
    {
        var initiallyOn = BridgeNativeMethods.BindingToggleView_Create(1);
        AssertTrue(initiallyOn != IntPtr.Zero, "BindingToggleView initially on: created session");
        try
        {
            AssertTrue(BridgeNativeMethods.BindingToggleView_GetViewController(initiallyOn) != IntPtr.Zero,
                "BindingToggleView initially on: controller is available");
            AssertEqual(1, BridgeTestHelpers.BindingToggleView_GetIsOn(initiallyOn), "BindingToggleView initially on: isOn is true");
        }
        finally
        {
            BridgeNativeMethods.BindingToggleView_Free(initiallyOn, IntPtr.Zero, 0, IntPtr.Zero);
        }

        var initiallyOff = BridgeNativeMethods.BindingToggleView_Create(0);
        AssertTrue(initiallyOff != IntPtr.Zero, "BindingToggleView initially off: created session");
        try
        {
            AssertEqual(0, BridgeTestHelpers.BindingToggleView_GetIsOn(initiallyOff), "BindingToggleView initially off: isOn is false");

            BridgeNativeMethods.BindingToggleView_UpdateIsOn(initiallyOff, 1);
            AssertEqual(1, BridgeTestHelpers.BindingToggleView_GetIsOn(initiallyOff), "BindingToggleView toggled on: isOn is true");

            BridgeNativeMethods.BindingToggleView_UpdateIsOn(initiallyOff, 0);
            AssertEqual(0, BridgeTestHelpers.BindingToggleView_GetIsOn(initiallyOff), "BindingToggleView toggled off: isOn is false");
        }
        finally
        {
            BridgeNativeMethods.BindingToggleView_Free(initiallyOff, IntPtr.Zero, 0, IntPtr.Zero);
        }
    }

    // ────────────────────────────────────────────────────────────────
    // NumberListView — Array<Int> gate
    // Tests pointer+count ABI and UnsafeBufferPointer.map reconstruction.
    // ────────────────────────────────────────────────────────────────

    public unsafe void TestNumberListView_CreateWithArray()
    {
        foreach (var (label, numbers) in new[]
        {
            ("filled", new[] { 10, 20, 30, 40, 50 }),
            ("empty", Array.Empty<int>()),
        })
        {
            fixed (int* ptr = numbers)
            {
                var handle = BridgeNativeMethods.NumberListView_Create((IntPtr)ptr, numbers.Length);
                AssertTrue(handle != IntPtr.Zero, $"NumberListView {label}: created session");
                try
                {
                    AssertTrue(BridgeNativeMethods.NumberListView_GetViewController(handle) != IntPtr.Zero,
                        $"NumberListView {label}: controller is available");
                    AssertEqual(numbers.Length, BridgeTestHelpers.NumberListView_GetCount(handle),
                        $"NumberListView {label}: element count");
                    for (var index = 0; index < numbers.Length; index++)
                    {
                        AssertEqual(numbers[index], BridgeTestHelpers.NumberListView_GetElement(handle, index),
                            $"NumberListView {label}: element at {index}");
                    }
                }
                finally
                {
                    BridgeNativeMethods.NumberListView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
                }
            }
        }
    }

    // ────────────────────────────────────────────────────────────────
    // SymbolIconView — SwiftUI.Image gate
    // Tests Image(systemName:) construction from bridged String.
    // ────────────────────────────────────────────────────────────────

    public unsafe void TestSymbolIconView_CreateWithSFSymbol()
    {
        foreach (var symbol in new[] { "star.fill", "heart.circle.fill" })
        {
            var bytes = Encoding.UTF8.GetBytes(symbol);
            fixed (byte* ptr = bytes)
            {
                var handle = BridgeNativeMethods.SymbolIconView_Create((IntPtr)ptr, bytes.Length);
                AssertTrue(handle != IntPtr.Zero, $"SymbolIconView {symbol}: created session");
                try
                {
                    AssertTrue(BridgeNativeMethods.SymbolIconView_GetViewController(handle) != IntPtr.Zero,
                        $"SymbolIconView {symbol}: controller is available");
                    AssertEqual(bytes.Length, BridgeTestHelpers.SymbolIconView_GetIconLength(handle),
                        $"SymbolIconView {symbol}: image name length");
                }
                finally
                {
                    BridgeNativeMethods.SymbolIconView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
                }
            }
        }
    }

    // ────────────────────────────────────────────────────────────────
    // ResultWithStructView — Result<BoundType, BoundStruct> closure
    // Tests the BoundStruct error branch: heap-allocate + nil guard.
    // ────────────────────────────────────────────────────────────────

    public unsafe void TestResultWithStructView_CallbacksFire()
    {
        delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> successCallback = &ResultSuccessCallbackState.OnSuccess;
        delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> errorCallback = &ResultStructErrorCallbackState.OnStructError;
        foreach (var success in new[] { true, false })
        {
            var arm = success ? "success" : "struct error";
            ResultSuccessCallbackState.Reset();
            ResultStructErrorCallbackState.Reset();
            BridgeTestHelpers.ResetSimpleModelDeinitCount();
            var handle = BridgeNativeMethods.ResultWithStructView_Create(
                (IntPtr)successCallback, IntPtr.Zero, (IntPtr)errorCallback, IntPtr.Zero);
            AssertTrue(handle != IntPtr.Zero, $"ResultWithStructView {arm}: created session");
            try
            {
                var result = success
                    ? BridgeTestHelpers.ResultWithStructView_InvokeSuccess(handle, 77)
                    : BridgeTestHelpers.ResultWithStructView_InvokeError(handle, 55);
                AssertEqual(1, result, $"ResultWithStructView {arm}: Swift invocation completed");
                AssertEqual(success ? 1 : 0, ResultSuccessCallbackState.CallCount,
                    $"ResultWithStructView {arm}: success callback count");
                AssertEqual(success ? 0 : 1, ResultStructErrorCallbackState.CallCount,
                    $"ResultWithStructView {arm}: error callback count");
                var payload = success ? ResultSuccessCallbackState.LastModelPtr : ResultStructErrorCallbackState.LastOutcomePtr;
                AssertTrue(payload != IntPtr.Zero, $"ResultWithStructView {arm}: delivered payload pointer");
                if (success)
                    AssertEqual(0, BridgeTestHelpers.GetSimpleModelDeinitCount(),
                        "ResultWithStructView success: callback still owns the model");
            }
            finally
            {
                if (ResultSuccessCallbackState.LastModelPtr != IntPtr.Zero &&
                    BridgeTestHelpers.GetSimpleModelDeinitCount() == 0)
                    BridgeTestHelpers.FreeSimpleModel(ResultSuccessCallbackState.LastModelPtr);
                // The raw struct carried by the error callback is owned by this test.
                if (ResultStructErrorCallbackState.LastOutcomePtr != IntPtr.Zero)
                    NativeMemory.Free((void*)ResultStructErrorCallbackState.LastOutcomePtr);
                BridgeNativeMethods.ResultWithStructView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
            }
            if (success)
                AssertEqual(1, BridgeTestHelpers.GetSimpleModelDeinitCount(),
                    "ResultWithStructView success: releasing the callback retain deinitializes the model once");
        }
    }

    // ────────────────────────────────────────────────────────────────
    // ResultCompletionView — barcode-scanner pattern (Result<T,E> closure)
    // Tests the Result closure decomposition: .success → onSuccess,
    // .failure → onError callback dispatch.
    // ────────────────────────────────────────────────────────────────

    public unsafe void TestResultCompletionView_CallbacksFire()
    {
        delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> successCallback = &ResultSuccessCallbackState.OnSuccess;
        delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> errorCallback = &ResultErrorCallbackState.OnError;
        foreach (var success in new[] { true, false })
        {
            var arm = success ? "success" : "error";
            ResultSuccessCallbackState.Reset();
            ResultErrorCallbackState.Reset();
            BridgeTestHelpers.ResetSimpleModelDeinitCount();
            BridgeTestHelpers.ResetScanErrorDeinitCount();
            var handle = BridgeNativeMethods.ResultCompletionView_Create(
                (IntPtr)successCallback, IntPtr.Zero, (IntPtr)errorCallback, IntPtr.Zero);
            AssertTrue(handle != IntPtr.Zero, $"ResultCompletionView {arm}: created session");
            try
            {
                AssertTrue(BridgeNativeMethods.ResultCompletionView_GetViewController(handle) != IntPtr.Zero,
                    $"ResultCompletionView {arm}: controller is available");
                var result = success
                    ? BridgeTestHelpers.ResultCompletionView_InvokeSuccess(handle, 42)
                    : BridgeTestHelpers.ResultCompletionView_InvokeError(handle, -99);
                AssertEqual(1, result, $"ResultCompletionView {arm}: Swift invocation completed");
                AssertEqual(success ? 1 : 0, ResultSuccessCallbackState.CallCount,
                    $"ResultCompletionView {arm}: success callback count");
                AssertEqual(success ? 0 : 1, ResultErrorCallbackState.CallCount,
                    $"ResultCompletionView {arm}: error callback count");
                var payload = success ? ResultSuccessCallbackState.LastModelPtr : ResultErrorCallbackState.LastErrorPtr;
                AssertTrue(payload != IntPtr.Zero, $"ResultCompletionView {arm}: delivered payload pointer");
                AssertEqual(0, success ? BridgeTestHelpers.GetSimpleModelDeinitCount() : BridgeTestHelpers.GetScanErrorDeinitCount(),
                    $"ResultCompletionView {arm}: callback still owns the payload");
            }
            finally
            {
                if (ResultSuccessCallbackState.LastModelPtr != IntPtr.Zero &&
                    BridgeTestHelpers.GetSimpleModelDeinitCount() == 0)
                    BridgeTestHelpers.FreeSimpleModel(ResultSuccessCallbackState.LastModelPtr);
                if (ResultErrorCallbackState.LastErrorPtr != IntPtr.Zero &&
                    BridgeTestHelpers.GetScanErrorDeinitCount() == 0)
                    Arc.Release(ResultErrorCallbackState.LastErrorPtr);
                BridgeNativeMethods.ResultCompletionView_Free(handle, IntPtr.Zero, 0, IntPtr.Zero);
            }
            AssertEqual(1, success ? BridgeTestHelpers.GetSimpleModelDeinitCount() : BridgeTestHelpers.GetScanErrorDeinitCount(),
                $"ResultCompletionView {arm}: releasing the callback retain deinitializes the payload once");
        }
    }

    // ────────────────────────────────────────────────────────────────
    // CodableProfileEditorView — Binding<CodableStruct> gate
    // Exercises the Codable round-trip path: C# encodes via EncodeToJson,
    // Swift decodes into @Published state, Swift re-encodes on read,
    // C# decodes via DecodeFromJson. Covers Create, Update, and Read.
    // ────────────────────────────────────────────────────────────────

    public void TestCodableProfileEditorView_CreateAndUpdateRoundTrip()
    {
        var initial = new global::SwiftBindingsTestLib.CodableProfile("alpha", 7);
        using var session = global::SwiftBindingsTestLib.CodableProfileEditorViewSession.Create(initial);
        AssertTrue(session.Handle != IntPtr.Zero, "CodableProfileEditorView create: session handle");
        AssertTrue(session.GetViewController() != IntPtr.Zero, "CodableProfileEditorView create: controller is available");

        var readBack = session.ReadProfile();
        AssertEqual("alpha", readBack.Name, "CodableProfileEditorView create: initial name");
        AssertEqual(7, readBack.Count, "CodableProfileEditorView create: initial count");

        var updated = new global::SwiftBindingsTestLib.CodableProfile("updated", 42);
        session.UpdateProfile(updated);

        readBack = session.ReadProfile();
        AssertEqual("updated", readBack.Name, "CodableProfileEditorView update: replacement name");
        AssertEqual(42, readBack.Count, "CodableProfileEditorView update: replacement count");
    }

}

#endif
