// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Closures;

/// <summary>
/// Tests for closure marshalling: @convention(c), escaping with primitives/struct,
/// closure returns, and struct closure methods.
/// </summary>
public class ClosureTests : TestBase
{
    public ClosureTests(TestResults results) : base(results) { }

    #region Tier 2 — Escaping closures with Cdecl wrappers (Strategy B)
    // These escaping closure tests use CallConvCdecl callbacks + Swift _cdecl wrapper
    // functions, bypassing the Mono JIT CallConvSwift crash.

    public void TestEscapingWithInt32()
    {
        var result = TestLibFunctions.CallWithInt32(x => x * 2);
        AssertEqual(84, result, "CallWithInt32(x => x * 2) with 42");
        TestLogger.Info($"CallWithInt32(x => x * 2) = {result}");
    }

    public void TestVoidCallback()
    {
        var called = false;
        TestLibFunctions.CallVoidCallback(() => { called = true; });
        AssertTrue(called, "Void callback was called");
        TestLogger.Info("CallVoidCallback passed");
    }

    public void TestMultiArgClosure()
    {
        var result = TestLibFunctions.CallMultiArg((a, b) => a + b);
        AssertEqual(30, result, "CallMultiArg(10 + 20)");
        TestLogger.Info($"CallMultiArg((a,b) => a+b) = {result}");
    }

    public void TestBoolCallback()
    {
        var result = TestLibFunctions.CallBoolCallback(b => !b);
        AssertFalse(result, "CallBoolCallback(!true) = false");
        TestLogger.Info("CallBoolCallback passed");
    }

    public void TestCallMultipleTimes()
    {
        var result = TestLibFunctions.CallMultipleTimes(x => x * x, 3);
        // 1*1 + 2*2 + 3*3 = 1 + 4 + 9 = 14
        AssertEqual(14, result, "CallMultipleTimes(x^2, 3) = 14");
        TestLogger.Info($"CallMultipleTimes(x => x*x, 3) = {result}");
    }

    // Struct instance method with Cdecl closure wrapper + _selfFixed

    public void TestClosureConsumer()
    {
        var consumer = new ClosureConsumer(3);
        var result = consumer.ApplyToValue(5, x => x + 1);
        // multiplier=3, value=5, so 5*3=15, then transform: 15+1=16
        AssertEqual(16, result, "ClosureConsumer.ApplyToValue(5, x+1) with multiplier 3");
        TestLogger.Info($"ClosureConsumer.ApplyToValue = {result}");
    }

    #endregion

    #region Tier 3 — @convention(c) closures + closure returns
    // @convention(c) closures: the C# callback is a C-convention thunk whose address the @_cdecl
    // wrapper hands to Swift unchanged. ConventionCWrapperTests covers the wrapper's other shapes.
    // Closure returns: invoking returned closures uses delegate* unmanaged[Swift]

    public void TestConventionCFunction()
    {
        AssertEqual(50, TestLibFunctions.CallCFunction(x => x + 8), "CallCFunction(42): 42 + 8");
        AssertEqual(200, TestLibFunctions.CallCBinaryFunction((a, b) => a * b), "CallCBinaryFunction(10, 20): product");
        AssertTrue(TestLibFunctions.CallCPredicate(x => x > 5, 10), "CallCPredicate(10): above threshold");
        AssertFalse(TestLibFunctions.CallCPredicate(x => x > 5, 3), "CallCPredicate(3): below threshold");
    }

    // A NON-optional @convention(c) closure marshals through a per-(method+parameter) [ThreadStatic]
    // delegate slot plus a static [UnmanagedCallersOnly] thunk whose stable function pointer is
    // passed to Swift. The slot is wrapped in a save/restore discipline: a local captures the slot's
    // prior occupant before the try, setup installs this call's delegate, and the finally restores
    // the prior occupant. This keeps nested synchronous reentrancy sound without a JIT trampoline
    // (Marshal.GetFunctionPointerForDelegate), which crashes on Mono iOS-sim AOT-only mode.

    public void TestEscapingConventionCRoundTrip()
    {
        // Basic round trip: Swift invokes the slot's thunk twice via the passed function pointer.
        var result = TestLibFunctions.ApplyConventionCTwice(x => x + 1, 5);
        AssertEqual(12, result, "ApplyConventionCTwice(x+1, 5) = 6+6");
        TestLogger.Info($"ApplyConventionCTwice(x+1, 5) = {result}");
    }

    public void TestEscapingConventionCSlotNotCorruptedByReentrancy()
    {
        // The outer (identity) closure reenters ApplyConventionCTwice with a DIFFERENT (doubling)
        // closure on its first invocation. Without save/restore the reentrant call would overwrite
        // the shared [ThreadStatic] slot, so the outer call's SECOND invocation would run the
        // doubling closure instead of identity -> 10 + 20 = 30. The inner call's finally restores
        // the outer delegate, so both outer invocations stay identity -> 10 + 10 = 20.
        bool reentered = false;
        int Identity(int x)
        {
            if (!reentered)
            {
                reentered = true;
                // Reentrant call with a different closure on the same method+param.
                var inner = TestLibFunctions.ApplyConventionCTwice(y => y * 2, 7);
                AssertEqual(28, inner, "reentrant ApplyConventionCTwice(y*2, 7) = 14+14");
            }
            return x; // identity
        }

        var result = TestLibFunctions.ApplyConventionCTwice(Identity, 10);
        AssertEqual(20, result, "ApplyConventionCTwice(identity, 10) slot survives reentrancy");
        TestLogger.Info($"Escaping @convention(c) reentrancy: result={result}");
    }

    // Signatures with more than one closure: each @convention(c) parameter is a one-word function
    // pointer and each Swift closure a two-word (function, context) pair. Reading the convention per
    // parameter is what keeps every later argument in its register.

    public void TestTwoConventionCClosures()
    {
        var result = TestLibFunctions.CombineCFunctions(x => x + 1, x => x * 2, 7);
        AssertEqual(814, result,"CombineCFunctions(x+1, x*2, 7) = 8*100 + 14");
    }

    public void TestSwiftClosureThenConventionCClosure()
    {
        var result = TestLibFunctions.CombineSwiftAndCClosures(x => x - 1, x => x * 3, 5);
        AssertEqual(415, result, "CombineSwiftAndCClosures(x-1, x*3, 5) = 4*100 + 15");
    }

    public void TestTwoConventionCClosuresWithPointerParameters()
    {
        int reportedValue = -1;
        int reportedLength = -1;
        var result = TestLibFunctions.MeasureThroughCFunctions(
            text => global::System.Runtime.InteropServices.Marshal.PtrToStringUTF8(text)!.Length,
            (value, length) =>
            {
                reportedValue = global::System.Runtime.InteropServices.Marshal.ReadInt32(value);
                reportedLength = length;
            },
            "hello");
        AssertEqual(5, result, "measure read the C string through its pointer");
        AssertEqual(10, reportedValue, "report read length * 2 through its raw pointer");
        AssertEqual(5, reportedLength, "report's second argument");
    }

    // Failable initializers that take a non-optional @convention(c) closure reach Swift through the
    // constructor wrapper, which keeps the allocating metatype and the Optional<Self> result on the
    // Swift side. Each is called with a seed the callback accepts and one it rejects, so both the
    // value and the nil arm of the result are read back.

    public void TestConventionCValidatedLoader()
    {
        AssertTrue(ConventionCValidatedLoader.TryCreate(x => x * 3, 7, out var loader), "a non-negative mapped seed constructs");
        using (loader)
            AssertEqual(21, loader.Value, "the initializer stores the callback's result");
        AssertFalse(ConventionCValidatedLoader.TryCreate(x => -x, 7, out _), "a negative mapped seed returns nil");
    }

    public void TestConventionCDebugParamLoader()
    {
        // The trailing #fileID parameter takes its default inside the wrapper; the binding exposes
        // only the callback and the seed.
        AssertTrue(ConventionCDebugParamLoader.TryCreate(x => x + 4, 6, out var loader), "a non-negative mapped seed constructs");
        using (loader)
            AssertEqual(10, loader.Value, "the initializer stores the callback's result");
        AssertFalse(ConventionCDebugParamLoader.TryCreate(x => x - 100, 6, out _), "a negative mapped seed returns nil");
    }

    public void TestConventionCMultiClosureLoader()
    {
        // A C function pointer and a Swift closure in one initializer: the wrapper passes the first
        // through and adapts the second, and each reaches the callback the caller gave it.
        var readyValues = new global::System.Collections.Generic.List<int>();
        AssertTrue(ConventionCMultiClosureLoader.TryCreate(x => x * 2, readyValues.Add, 9, out var loader), "a non-negative mapped seed constructs");
        using (loader)
            AssertEqual(18, loader.Value, "the initializer stores the C callback's result");
        AssertEqual(1, readyValues.Count, "the Swift closure runs once on success");
        AssertEqual(18, readyValues[0], "the Swift closure receives the validated value");

        AssertFalse(ConventionCMultiClosureLoader.TryCreate(x => -1, readyValues.Add, 9, out _), "a negative mapped seed returns nil");
        AssertEqual(1, readyValues.Count, "the Swift closure does not run when the initializer fails");
    }

    public void TestMakeAdder()
    {
        var adder = TestLibFunctions.MakeAdder(10);
        AssertNotNull(adder, "MakeAdder(10): delegate");
        AssertEqual(15, adder!(5), "MakeAdder(10): invoked with 5");

        var multiplier = TestLibFunctions.MakeMultiplier(3);
        AssertNotNull(multiplier, "MakeMultiplier(3): delegate");
        AssertEqual(21, multiplier!(7), "MakeMultiplier(3): invoked with 7");
    }

    public void TestMakeGreaterThan()
    {
        var greaterThan5 = TestLibFunctions.MakeGreaterThan(5);
        AssertNotNull(greaterThan5, "MakeGreaterThan returned delegate");
        AssertTrue(greaterThan5!(10), "10 > 5");
        AssertFalse(greaterThan5!(3), "3 not > 5");
        TestLogger.Info("MakeGreaterThan passed");
    }

    public void TestClosureFactory()
    {
        var factory = new ClosureFactory(100);
        var transform = factory.MakeTransform();
        AssertNotNull(transform, "MakeTransform returned delegate");
        var result = transform!(50);
        // base=100, x=50 -> base + x = 150
        AssertEqual(150, result, "ClosureFactory.MakeTransform()(50) = 150");

        var scaler = ClosureFactory.MakeScaler(3);
        AssertNotNull(scaler, "MakeScaler returned delegate");
        var scaled = scaler!(10);
        AssertEqual(30, scaled, "ClosureFactory.MakeScaler(3)(10) = 30");
        TestLogger.Info("ClosureFactory tests passed");
    }

    // Returned closures whose args/returns are simple enums exercise the @_cdecl invoke-thunk
    // simple-enum conversion: the thunk declares the enum's integer scalar, so it must convert
    // the closure result to .rawValue (return) and reconstruct the enum from the scalar (arg).
    public void TestMakeProbeClassifierEnumReturn()
    {
        // Returned closure: (ProbePoint) -> ProbeQuadrant. The invoke thunk lowers the enum
        // return to Int64(rawValue); the C# invoker casts the scalar back to the enum.
        int logged = -1;
        var classify = TestLibFunctions.MakeProbeClassifier(x => logged = x);
        AssertNotNull(classify, "MakeProbeClassifier returned delegate");
        AssertEqual(ProbeQuadrant.One, classify!(new ProbePoint(5, 5)), "x>=0 -> .one");
        AssertEqual(5, logged, "log callback fired with p.x");
        AssertEqual(ProbeQuadrant.Two, classify!(new ProbePoint(-3, 0)), "x<0 -> .two");
        TestLogger.Info("MakeProbeClassifier enum-return round-trip passed");
    }

    public void TestMakeProbeScorerEnumArg()
    {
        // Returned closure: (ProbeQuadrant) -> Int32. The invoke thunk reconstructs the enum
        // from its incoming Int scalar via init(rawValue:) before invoking the closure.
        var score = TestLibFunctions.MakeProbeScorer(_ => { });
        AssertNotNull(score, "MakeProbeScorer returned delegate");
        AssertEqual(0, score!(ProbeQuadrant.One), "score(.one) = 0");
        AssertEqual(30, score!(ProbeQuadrant.Four), "score(.four=3) = 30");
        TestLogger.Info("MakeProbeScorer enum-arg round-trip passed");
    }

    public void TestMakeProbeModeFlipperTagOnlyEnum()
    {
        // Returned closure: (ProbeMode) -> ProbeMode over a tag-only enum (no integer rawValue).
        // Both the arg reconstruction and the return lowering copy the enum's tag bytes through
        // a zero-initialised scalar.
        var flip = TestLibFunctions.MakeProbeModeFlipper(_ => { });
        AssertNotNull(flip, "MakeProbeModeFlipper returned delegate");
        AssertEqual(ProbeMode.Slow, flip!(ProbeMode.Fast), "fast -> slow");
        AssertEqual(ProbeMode.Idle, flip!(ProbeMode.Slow), "slow -> idle");
        AssertEqual(ProbeMode.Fast, flip!(ProbeMode.Idle), "idle -> fast");
        TestLogger.Info("MakeProbeModeFlipper tag-only enum round-trip passed");
    }

    // Adversarial invoke-thunk SELECTION probes: closure-returning methods with NO closure
    // parameter, whose returned closure is invoke-thunk-compatible (struct arg + simple-enum
    // return / tag-only enum both directions). These confirm the returned closure routes through
    // the cdecl invoke thunk (with its scalar<->enum conversion) regardless of whether the outer
    // method has a closure parameter. A selection regression would emit uncompilable C# (raw
    // scalar into an enum delegate) or — if pruned — drop the member; both fail this round-trip.
    public void TestMakeQuadrantClassifierNoLog()
    {
        var classify = TestLibFunctions.MakeQuadrantClassifier();
        AssertNotNull(classify, "MakeQuadrantClassifier returned delegate");
        AssertEqual(ProbeQuadrant.One, classify!(new ProbePoint(7, 0)), "x>=0 -> .one");
        AssertEqual(ProbeQuadrant.Two, classify!(new ProbePoint(-1, 9)), "x<0 -> .two");
        TestLogger.Info("MakeQuadrantClassifier (no-closure-param) enum-return round-trip passed");
    }

    public void TestMakeModeFlipperNoLog()
    {
        var flip = TestLibFunctions.MakeModeFlipperNoLog();
        AssertNotNull(flip, "MakeModeFlipperNoLog returned delegate");
        AssertEqual(ProbeMode.Slow, flip!(ProbeMode.Fast), "fast -> slow");
        AssertEqual(ProbeMode.Idle, flip!(ProbeMode.Slow), "slow -> idle");
        AssertEqual(ProbeMode.Fast, flip!(ProbeMode.Idle), "idle -> fast");
        TestLogger.Info("MakeModeFlipperNoLog (no-closure-param) tag-only round-trip passed");
    }

    // B7 closure return tests — Optional<String> and [String] closure returns
    // These use the normal ClosureEmitter pipeline with the B7 gate lifted for String.
    // Indirect return callbacks use SwiftOptional<SwiftString>/SwiftArray<SwiftString> marshalling.

    public void TestClosureWithOptionalStringReturn()
    {
        var result = TestLibFunctions.CallWithOptionalStringReturn(n => n > 0 ? $"value_{n}" : null);
        AssertNotNull(result, "Optional<String> closure returned non-null");
        AssertEqual("value_42", result, "CallWithOptionalStringReturn returned correct value");
        TestLogger.Info($"CallWithOptionalStringReturn = {result}");
    }

    public void TestClosureWithStringArrayReturn()
    {
        var result = TestLibFunctions.CallWithStringArrayReturn(n =>
        {
            var list = new string[n];
            for (int i = 0; i < n; i++)
                list[i] = $"item_{i}";
            return list;
        });
        AssertNotNull(result, "String array closure returned non-null");
        AssertEqual(3, result!.Count, "Array has 3 elements");
        AssertEqual("item_0", result[0]?.ToString(), "First element is item_0");
        TestLogger.Info($"CallWithStringArrayReturn count = {result.Count}");
    }

    #endregion

    #region Pass 2 — P3: Optional Closure Parameter

    public void TestExecuteIfPresentWithAction()
    {
        var called = false;
        AssertEqual(1, TestLibFunctions.ExecuteIfPresent(() => { called = true; }, 99),
            "ExecuteIfPresent(some): Swift reports callback invocation");
        AssertTrue(called, "ExecuteIfPresent(some): callback ran");
        AssertEqual(42, TestLibFunctions.ExecuteIfPresent(null, 42), "ExecuteIfPresent(nil): fallback");
    }

    #endregion

    #region Frozen Struct Closure Parameters

    public void TestClosureWithFrozenStructParam()
    {
        var sum = TestLibFunctions.CallWithFrozenStruct(point => point.X + point.Y);
        AssertEqual(7.0, sum, "CallWithFrozenStruct(3, 4): sum");
        var distance = TestLibFunctions.CallWithFrozenStruct(point =>
            Math.Sqrt(point.X * point.X + point.Y * point.Y));
        AssertEqual(5.0, distance, "CallWithFrozenStruct(3, 4): distance");
    }

    public void TestClosureWithNonFrozenStructParam()
    {
        // Both the scalar and the ARC-owning String must survive the native copy to the callback.
        var result = TestLibFunctions.CallWithNonFrozenStruct(info =>
            info.Label.ToString() == "nonfrozen" ? info.Value * 3 : -1);
        AssertEqual(21, result, "CallWithNonFrozenStruct: label round-trips and value triples");
    }

    public void TestClosureWithNonFrozenStructParamEscapes()
    {
        // Escape-safety guard: the callback stores the wrapper in a field and reads it
        // after CallWithNonFrozenStruct returns. With borrowed marshalling (previous
        // behavior) the Swift-side defer would have freed the heap buffer and the
        // escaped wrapper would dangle on its next access. With owned marshalling the
        // SafeHandle keeps the buffer alive until C# disposes or finalizes it.
        NonFrozenInfo? escaped = null;
        var result = TestLibFunctions.CallWithNonFrozenStruct(info =>
        {
            escaped = info;
            return info.Value;
        });
        AssertEqual(7, result, "CallWithNonFrozenStruct: callback returned 7");
        AssertTrue(escaped is not null, "escaped wrapper is non-null");
        // Reading the ARC-owning String field after the callback returns must not UAF.
        AssertEqual("nonfrozen", escaped!.Label.ToString(), "escaped wrapper Label survives");
        AssertEqual(7, escaped.Value, "escaped wrapper Value survives");
        TestLogger.Info($"Non-frozen struct escape survived: label={escaped.Label}, value={escaped.Value}");
    }

    #endregion

    #region Pass 2 — X2: Multiple Closure Parameters

    public void TestExecuteWithCallbacks()
    {
        var started = false;
        var completedValue = 0;
        TestLibFunctions.ExecuteWithCallbacks(
            () => { started = true; },
            v => { completedValue = v; });
        AssertTrue(started, "onStart was called");
        AssertEqual(42, completedValue, "onComplete received 42");
        TestLogger.Info("ExecuteWithCallbacks passed");
    }

    #endregion

    #region Optional<Primitive/Enum> Closure Parameters

    public void TestClosureWithOptionalIntSome()
    {
        AssertEqual(84, TestLibFunctions.CallWithOptionalInt(x => x.HasValue ? x.Value * 2 : -1),
            "CallWithOptionalInt(some 42): double the payload");
        AssertEqual(-1, TestLibFunctions.CallWithNilInt(x => x ?? -1), "CallWithNilInt(nil): sentinel");
    }

    public void TestClosureWithOptionalBoolSome()
    {
        AssertTrue(TestLibFunctions.CallWithOptionalBool(x => x == true), "CallWithOptionalBool(some true): payload");
        AssertTrue(TestLibFunctions.CallWithNilBool(x => x is null), "CallWithNilBool(nil): absent");
    }

    public void TestClosureWithOptionalEnumSome()
    {
        AssertEqual((int)Color.Blue, TestLibFunctions.CallWithOptionalEnum(x => x.HasValue ? (int)x.Value : -1),
            "CallWithOptionalEnum(some Blue): payload");
        AssertEqual(-1, TestLibFunctions.CallWithNilEnum(x => x.HasValue ? (int)x.Value : -1),
            "CallWithNilEnum(nil): sentinel");
    }

    public void TestClosureWithOptionalDoubleSome()
    {
        AssertEqual(6.28, TestLibFunctions.CallWithOptionalDouble(x => x.HasValue ? x.Value * 2.0 : 0.0),
            "CallWithOptionalDouble(some 3.14): double the payload");
    }

    public void TestClosureWithOptionalFrozenStructSome()
    {
        AssertEqual(7.0, TestLibFunctions.CallWithOptionalFrozenStruct(p => p.HasValue ? p.Value.X + p.Value.Y : -1.0),
            "CallWithOptionalFrozenStruct(some (3, 4)): sum");
        AssertEqual(-99.0, TestLibFunctions.CallWithNilFrozenStruct(p => p.HasValue ? p.Value.X : -99.0),
            "CallWithNilFrozenStruct(nil): sentinel");
    }

    #endregion

    #region P1: Optional Closure Property Setter (ClosureHolder regression)

    public void TestClosureHolderRoundTrip()
    {
        using var holder = new ClosureHolder();
        AssertNull(holder.OnValueChanged, "ClosureHolder: initially nil");

        var first = -1;
        var second = -1;
        holder.OnValueChanged = value => first = value;
        holder.TriggerChange(10);
        AssertEqual(10, first, "ClosureHolder: first handler observes 10");

        holder.OnValueChanged = value => second = value;
        holder.TriggerChange(20);
        AssertEqual(20, second, "ClosureHolder: replacement handler observes 20");
        AssertEqual(10, first, "ClosureHolder: replaced handler stays unchanged");

        holder.OnValueChanged = null;
        holder.TriggerChange(99);
        AssertEqual(20, second, "ClosureHolder: cleared handler stays unchanged");
    }

    #endregion

    #region P2: Static Optional Closure Property (LogRouter)

    public void TestLogRouterSetHandler()
    {
        var captured = "";
        try
        {
            LogRouter.LogHandler = message => captured = message;
            LogRouter.Route("hello");
            AssertEqual("hello", captured, "LogRouter: set handler observes hello");

            LogRouter.LogHandler = null;
            AssertNull(LogRouter.LogHandler, "LogRouter: getter after clearing handler");
            LogRouter.Route("ignored");
            AssertEqual("hello", captured, "LogRouter: cleared handler ignores subsequent messages");
        }
        finally
        {
            LogRouter.LogHandler = null;
        }
    }

    #endregion

    #region Closure + Existential Array Constructor (dependency-injection-SDK NativeAOT pattern)
    // Regression test for a DI container init(behaviors: [any Behavior], registerClosure: ...) shape.
    // The ClosureWithExistentialArray class takes both an [any ProcessingMode] array and an
    // @escaping (Int32) -> Int32 closure. This triggers SwiftArray<ExistentialContainer1> type
    // init during closure construction — the pattern that caused TypeInitializationException
    // on NativeAOT before the SwiftArray.NativeAotInitialize() try-catch fix.

    public void TestClosureWithExistentialArrayInit()
    {
        using var simple = new SimpleMode();
        using var strict = new StrictMode();
        using var populated = new ClosureWithExistentialArray(new IProcessingMode[] { simple, strict }, x => x * 10);
        AssertEqual(2, populated.GetModeCount(), "Constructor with two modes: count");
        AssertEqual(20, populated.GetTransformResult(), "Constructor with two modes: transform receives count");

        using var empty = new ClosureWithExistentialArray(Array.Empty<IProcessingMode>(), x => x + 100);
        AssertEqual(0, empty.GetModeCount(), "Constructor with empty modes: count");
        AssertEqual(100, empty.GetTransformResult(), "Constructor with empty modes: transform receives zero");
    }

    #endregion

    #region Closure Properties With an Existential Parameter (event-monitor pattern)
    // The setter routes through the @_cdecl property wrapper (funcPtr + context, CallConvCdecl);
    // the Swift adapter heap-allocates the existential per invocation and the C# callback rewraps
    // it in the protocol proxy — same bridge as existential closure params. The getter hands the
    // stored closure back through the invoke thunk.

    public void TestSetterOnlyCallbackHolder_GetterInvokesStoredCallback()
    {
        using var holder = new SetterOnlyCallbackHolder();
        AssertNull(holder.OnConfigChanged, "OnConfigChanged: unset getter");

        var recorder = new ModeNameRecorder();
        holder.OnConfigChanged = recorder.Record;
        holder.NotifyConfigChanged();
        AssertEqual(1, recorder.Count, "OnConfigChanged: Swift invoked the stored handler");

        var callback = holder.OnConfigChanged;
        AssertNotNull(callback, "OnConfigChanged: getter returns the stored handler");
        using var mode = new SimpleMode();
        callback!(mode);
        AssertEqual("simple", recorder.Name, "OnConfigChanged: returned handler forwards its argument");
        AssertEqual(2, recorder.Count, "OnConfigChanged: returned handler invoked the stored callback");

        holder.OnConfigChanged = null;
        holder.NotifyConfigChanged();
        AssertEqual(2, recorder.Count, "OnConfigChanged: cleared handler is no longer invoked");
    }

    private sealed class ModeNameRecorder
    {
        public string? Name { get; private set; }
        public int Count { get; private set; }

        public void Record(IProcessingMode mode)
        {
            Count++;
            Name = mode.ModeName;
        }
    }

    #endregion

    #region Existential Closure Parameters (Fix 11A / Fix 11C)
    // (any ProcessingMode) -> Void closure params route through the Cdecl wrapper path.
    // The Swift adapter heap-allocates an ExistentialContainer for the existential arg and
    // the C# callback dereferences the void* back into a ProcessingModeProxy wrapper.
    // Unblocks ~25 closure items blocked by existential closure parameter support.

    public void TestExistentialClosureParam_InvokesWithSimpleMode()
    {
        var capturedModeName = string.Empty;
        var result = TestLibFunctions.CallWithExistentialCallback(mode =>
        {
            capturedModeName = mode.ModeName.ToString();
            return mode.Validate(5);
        });
        AssertTrue(result, "callback returned true for SimpleMode.validate(5)");
        AssertEqual("simple", capturedModeName, "closure received SimpleMode via proxy");
        TestLogger.Info($"CallWithExistentialCallback modeName={capturedModeName}, result={result}");
    }

    public void TestExistentialClosureParam_InvokedTwice()
    {
        var names = new List<string>();
        var result = TestLibFunctions.CallExistentialCallbackTwice(mode =>
        {
            names.Add(mode.ModeName.ToString());
            return mode.Validate(1);
        });
        AssertTrue(result, "both invocations returned true");
        AssertEqual(2, names.Count, "closure invoked twice");
        AssertEqual("simple", names[0], "first invocation got SimpleMode");
        AssertEqual("strict", names[1], "second invocation got StrictMode");
        TestLogger.Info($"CallExistentialCallbackTwice names=[{string.Join(",", names)}]");
    }

    public void TestMixedClosures_ExistentialAndPrimitive()
    {
        // Fix 11C: multi-closure method where one param is existential, the other is primitive.
        // Both must be individually Cdecl-compatible for the method to take the Cdecl path.
        var result = TestLibFunctions.CallWithMixedCallbacks(
            onMode: mode => mode.Validate(10),
            onValue: v => v + 1);
        // SimpleMode.validate(10) = true -> 1, onValue(41) = 42, sum = 43.
        AssertEqual(43, result, "mixed closures returned expected sum");
        TestLogger.Info($"CallWithMixedCallbacks = {result}");
    }

    #endregion
}
