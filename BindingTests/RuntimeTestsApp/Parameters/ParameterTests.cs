// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using RuntimeTestsApp.Infrastructure;
using Swift;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Parameters;

public class ParameterTests : TestBase
{
    public ParameterTests(TestResults results) : base(results) { }
    #region Inout Parameters

    public void TestClassInoutRefusalPreservesClassAndNeighbors()
    {
        AssertTrue(typeof(TestLibFunctions).GetMethod("ReplaceInoutReferenceItem") is null,
            "Class inout replacement must refuse an object handle as mutable reference storage");
        AssertTrue(typeof(TestLibFunctions).GetMethod("InspectInoutReferenceItem") is null,
            "Read-only class inout still requires the reference-cell ABI");

        using var item = new InoutReferenceItem(31);
        AssertEqual(31, TestLibFunctions.ReadInoutReferenceItem(item),
            "The class constructor and ordinary by-value parameter remain supported");

        AssertTrue(typeof(TestLibFunctions).GetMethod("ReplaceInoutResilientItem") is not null,
            "Resilient value storage must not inherit the class inout refusal");
        using var value = new InoutResilientItem(23);
        AssertEqual(23, TestLibFunctions.ReadInoutResilientItem(value),
            "The resilient value constructor and ordinary by-value parameter remain supported");

        const string text = "String storage larger than the inline small-string representation";
        AssertEqual(text, TestLibFunctions.EchoInoutNeighborText(text),
            "Ordinary String parameters and results remain supported beside class inout refusal");
    }

    public void TestStringInoutSmallAndLargeReplacement()
    {
        string text = "original";
        TestLibFunctions.ExpandInoutText(ref text);
        AssertEqual("replacement text larger than the inline small-string representation", text,
            "String mutation must reach the managed ref parameter");
        TestLibFunctions.ShrinkInoutText(ref text);
        AssertEqual("small", text, "Replacing heap String storage with inline storage must write back");
    }

    public void TestOptionalStringInoutSomeAndNoneTransitions()
    {
        string? text = null;
        TestLibFunctions.ExpandOptionalInoutText(ref text);
        AssertEqual("optional replacement larger than the inline String representation", text,
            "Optional None to Some must write back the managed string");
        text = "small";
        TestLibFunctions.ExpandOptionalInoutText(ref text);
        AssertEqual("optional replacement larger than the inline String representation", text,
            "Replacing an existing Some must write back the new string");
        TestLibFunctions.ClearOptionalInoutText(ref text);
        AssertTrue(text is null, "Optional Some to None must write back null");
        TestLibFunctions.ClearOptionalInoutText(ref text);
        AssertTrue(text is null, "Optional None to None must remain null");
    }

    public void TestOptionalStringInoutMutationSurvivesSwiftThrow()
    {
        string? text = null;
        AssertThrows<SwiftException>(() => TestLibFunctions.ReplaceOptionalInoutTextThenThrow(ref text),
            "Optional String inout propagates the Swift exception");
        AssertEqual("optional mutation survives the Swift error", text,
            "Optional String writeback must run while the Swift exception propagates");
    }

    public void TestStringInoutMultipleParameters()
    {
        string first = "first";
        string second = "initial second String larger than the inline representation";
        TestLibFunctions.ReplaceTwoInoutTexts(ref first, ref second);
        AssertEqual("first replacement larger than the inline String representation", first,
            "The first ref must receive its replacement");
        AssertEqual("second", second, "The second ref must receive its own replacement");
    }

    public void TestStringInoutMutationSurvivesSwiftThrow()
    {
        string text = "original";
        AssertThrows<SwiftException>(() => TestLibFunctions.ReplaceInoutTextThenThrow(ref text),
            "String inout propagates the Swift exception");
        AssertEqual("mutation survives the Swift error", text,
            "String writeback must run while the Swift exception propagates");
    }

    public void TestStringInoutAlongsideOwnedClassResult()
    {
        string text = "original";
        using var item = TestLibFunctions.ReplaceInoutTextAndReturnItem(ref text);
        AssertEqual(61, item.Number, "The native class result must be adopted");
        AssertEqual("mutation alongside an owned class result", text,
            "String writeback must complete before the managed method returns");
    }

    public void TestStringInoutFailableInitializerBothOutcomes()
    {
        string text = "original";
        AssertTrue(InoutTextInitializer.TryCreate(ref text, true, out var value),
            "The successful failable initializer must produce its value");
        using (value)
            AssertEqual(71, value.Number, "The initialized value must remain valid");
        AssertEqual("mutation survives both failable initializer outcomes", text,
            "Successful failable initialization must write back");
        text = "original";
        AssertFalse(InoutTextInitializer.TryCreate(ref text, false, out _),
            "The nil failable initializer must report failure");
        AssertEqual("mutation survives both failable initializer outcomes", text,
            "The nil result must still write the String mutation back");
    }

    // Inout parameters use @_cdecl wrappers with UnsafeMutableRawPointer + write-back semantics.
    // The public API passes them by `ref`, so Swift's in-place mutation IS observable to the caller.
    // These tests assert the round-trip: the value Swift wrote back must reach the caller's variable.
    // Primitives propagate the readback straight through the P/Invoke `ref`; blittable frozen structs
    // marshal into a stack buffer, then re-read it (MarshalFromSwift) into the `ref` param after the call.

    public void TestIncrementValue()
    {
        // incrementValue(_ value: inout Int32) — Swift does `value += 1`.
        int value = 42;
        TestLibFunctions.IncrementValue(ref value);
        AssertEqual(43, value, "IncrementValue must write the incremented value back to the caller");
        TestLogger.Info($"IncrementValue(ref 42) → {value}");
    }

    public void TestSwapValues()
    {
        // swapValues(_ a: inout Int32, _ b: inout Int32) — two inout params, both written back.
        int a = 10, b = 20;
        TestLibFunctions.SwapValues(ref a, ref b);
        AssertEqual(20, a, "SwapValues must write the swapped value back to a");
        AssertEqual(10, b, "SwapValues must write the swapped value back to b");
        TestLogger.Info($"SwapValues(ref 10, ref 20) → a={a}, b={b}");
    }

    public void TestIncrementPoint()
    {
        // incrementPoint(_ point: inout FrozenPoint) — blittable frozen struct, Swift adds 1 to x and y.
        var point = new FrozenPoint(3.0, 4.0);
        TestLibFunctions.IncrementPoint(ref point);
        AssertEqual(4.0, point.X, "IncrementPoint must write the incremented x back to the caller");
        AssertEqual(5.0, point.Y, "IncrementPoint must write the incremented y back to the caller");
        TestLogger.Info($"IncrementPoint(ref (3,4)) → ({point.X}, {point.Y})");
    }

    public void TestDoubleInPlace()
    {
        // doubleInPlace(_ value: inout Int32) -> Int32 — doubles in-place, returns the OLD value.
        // Exercises both channels at once: the return value AND the inout writeback.
        int value = 7;
        int result = TestLibFunctions.DoubleInPlace(ref value);
        AssertEqual(7, result, "DoubleInPlace should return the original value");
        AssertEqual(14, value, "DoubleInPlace must write the doubled value back to the caller");
        TestLogger.Info($"DoubleInPlace(ref 7) returned {result}, value now {value}");
    }

    #endregion

    public void TestAdjustAndLog_InoutPreservedOnTrimmedDefaultOverload()
    {
        // The compile gate checks that the trimmed default overload builds. The full overload
        // exercises write-back with the surrounding explicit arguments.
        int count = 5;
        string adjusted = TestLibFunctions.AdjustAndLog(ref count, "count", 2);
        AssertEqual(12, count, "AdjustAndLog with explicit scale writes back (count + 1) * scale");
        AssertEqual("count: 12", adjusted, "AdjustAndLog returns the explicit tag and adjusted count");

        // A large optional return uses OptionalPointer, which must also write back the ref.
        int positive = 41;
        string? label = TestLibFunctions.StepAndLabel(ref positive);
        AssertEqual(42, positive, "StepAndLabel positive arm writes back the increment");
        AssertEqual("positive:42", label, "StepAndLabel positive arm returns a label");

        int negative = -5;
        string? none = TestLibFunctions.StepAndLabel(ref negative);
        AssertEqual(-4, negative, "StepAndLabel nil arm writes back the increment");
        AssertNull(none, "StepAndLabel nil arm returns no label");
    }

    public void TestGreetDefault()
    {
        AssertEqual("Hello, Alice!", TestLibFunctions.Greet("Alice"), "Greet with default greeting");
        AssertEqual("Hi, Bob!", TestLibFunctions.Greet("Bob", "Hi"), "Greet with explicit greeting");

        AssertEqual("Search 'test' limit=10 offset=0", TestLibFunctions.Search("test"), "Search with all defaults");
        AssertEqual("Search 'query' limit=5 offset=2", TestLibFunctions.Search("query", 5, 2), "Search with explicit arguments");
        AssertEqual("Search 'partial' limit=25 offset=0", TestLibFunctions.Search("partial", 25), "Search with default offset");

        AssertEqual("https://localhost:8080", TestLibFunctions.Configure("localhost"), "Configure with all defaults");
        AssertEqual("http://example.com:80", TestLibFunctions.Configure("example.com", 80, false), "Configure with explicit port and insecure connection");
        AssertEqual("https://myhost:3000", TestLibFunctions.Configure("myhost", 3000), "Configure with default secure connection");
    }

    #region Optional non-primitive value-type parameters (Issue #31)

    public void TestOptParamModel_AllDefaults()
    {
        using (var model = new OptParamModel("m1"))
        {
            AssertEqual("m1", model.Name.ToString(), "All defaults model name");
            AssertEqual(-1, model.SmallCode, "All defaults small code");
            AssertEqual("<default>", model.SmallLabel.ToString(), "All defaults small label");
            AssertEqual(-1L, model.LargeA, "All defaults large A");
            AssertEqual("<default>", model.LargeD.ToString(), "All defaults large D");
        }

        using (var model = new OptParamModel("m2", small: null, large: null))
        {
            AssertEqual("m2", model.Name.ToString(), "Explicit nil model name");
            AssertEqual(-1, model.SmallCode, "Explicit nil small code");
            AssertEqual(-1L, model.LargeA, "Explicit nil large A");
        }

        using (var small = new OptParamSmallConfig(code: 42, label: "small!"))
        using (var model = new OptParamModel("m3", small: small))
        {
            AssertEqual("m3", model.Name.ToString(), "Explicit small model name");
            AssertEqual(42, model.SmallCode, "Explicit small code");
            AssertEqual("small!", model.SmallLabel.ToString(), "Explicit small label");
            AssertEqual(-1L, model.LargeA, "Default large A beside explicit small");
        }

        using (var large = new OptParamLargeConfig(a: 7, b: 8, c: 9, d: "dee", e: "ee"))
        using (var model = new OptParamModel("m4", small: null, large: large))
        {
            AssertEqual("m4", model.Name.ToString(), "Explicit large model name");
            AssertEqual(-1, model.SmallCode, "Nil small code beside explicit large");
            AssertEqual(7L, model.LargeA, "Explicit large A");
            AssertEqual("dee", model.LargeD.ToString(), "Explicit large D");
        }

        using (var small = new OptParamSmallConfig(code: 11, label: "both"))
        using (var large = new OptParamLargeConfig(a: 101, b: 102, c: 103, d: "D", e: "E"))
        using (var model = new OptParamModel("m5", small: small, large: large))
        {
            AssertEqual(11, model.SmallCode, "Small code with both configurations set");
            AssertEqual("both", model.SmallLabel.ToString(), "Small label with both configurations set");
            AssertEqual(101L, model.LargeA, "Large A with both configurations set");
            AssertEqual("D", model.LargeD.ToString(), "Large D with both configurations set");
        }
    }

    public void TestBuildOptParamSummary_AllDefaults()
    {
        AssertEqual("t0|small=nil|large=nil|flag=q", TestLibFunctions.BuildOptParamSummary("t0"),
            "BuildOptParamSummary with all defaults");

        using var small = new OptParamSmallConfig(code: 1, label: "x");
        AssertEqual("t1|small=(1,x)|large=nil|flag=q", TestLibFunctions.BuildOptParamSummary("t1", small: small),
            "BuildOptParamSummary with only small supplied");

        using var large = new OptParamLargeConfig(a: 9, b: 0, c: 0, d: "dd", e: "");
        AssertEqual("t2|small=nil|large=(9,dd)|flag=q", TestLibFunctions.BuildOptParamSummary("t2", small: null, large: large),
            "BuildOptParamSummary with only large supplied");
    }

    public void TestDescribeSmall_FullWrapper_Some()
    {
        // Issue #31 also affected full wrappers. A resilient optional must be read through
        // the opaque-aware helper because Swift's Optional<T> and SwiftOptional<IntPtr> differ.
        using var holder = new OptParamHolder(code: 11);
        using var small = new OptParamSmallConfig(code: 1, label: "x");
        AssertEqual("holder=11|small=(1,x)", holder.DescribeSmall(small), "DescribeSmall full wrapper with a value");
        AssertEqual("holder=11|small=nil", holder.DescribeSmall(null), "DescribeSmall full wrapper with nil");

        using var large = new OptParamLargeConfig(a: 42, b: 0, c: 0, d: "big", e: "");
        AssertEqual("holder=11|large=(42,big)", holder.DescribeLarge(large), "DescribeLarge full wrapper with a value");
        AssertEqual("holder=11|large=nil", holder.DescribeLarge(null), "DescribeLarge full wrapper with nil");

        using var standalone = new OptParamSmallConfig(code: 7, label: "yo");
        AssertEqual("free=(7,yo)", TestLibFunctions.SummarizeOptHolder(standalone), "SummarizeOptHolder full wrapper with a value");
        AssertEqual("free=nil", TestLibFunctions.SummarizeOptHolder(null), "SummarizeOptHolder full wrapper with nil");
    }

    #endregion

#pragma warning disable SB0001 // No @_cdecl wrapper — CallConvSwift direct call
    public void TestSumAll()
    {
        // Variadic arguments lower as Swift arrays, including the struct instance method.
        AssertEqual(15, TestLibFunctions.SumAll(new[] { 1, 2, 3, 4, 5 }), "SumAll with five integers");
        AssertEqual(0, TestLibFunctions.SumAll(Array.Empty<int>()), "SumAll with empty input");
        AssertEqual("hello world", TestLibFunctions.JoinStrings(new[] { "hello", "world" }), "JoinStrings with two strings");
        AssertEqual("only", TestLibFunctions.JoinStrings(new[] { "only" }), "JoinStrings with one string");

        using var consumer = new VariadicConsumer("Total: ");
        AssertEqual("Total: 60", consumer.SumWithPrefix(new[] { 10, 20, 30 }), "SumWithPrefix on a struct receiver");
    }
#pragma warning restore SB0001

    #region Underscore (`_:`) argument-label projection

    // Swift `_:` parameters lose external-label information at the
    // swiftinterface boundary. The C# emitter must invent a name; the
    // failure modes we guard against are the literal underscore `_`,
    // positional placeholders (`value0`, `value1`, …), and lowercased
    // typedef-name leakage (e.g. `cGFloat` from a typealias projection).
    // The Swift fixtures live in UnderscoreLabels.swift and exercise the
    // function, method, and enum-case shapes.

    public void TestUnderscoreLabel_FreeFunctionParamHasSaneName()
    {
        {
            // Generator preserves the Swift function's lowerCamelCase name on emit
            // (`UnderscoreLabel_progressValue`), so the reflection lookup is case-sensitive.
            // If a future generator change PascalCases it, fall back to a case-insensitive
            // lookup so this acceptance test fails for the right reason — the parameter
            // name — rather than the method name.
            var method = typeof(TestLibFunctions).GetMethod("UnderscoreLabel_progressValue")
                ?? typeof(TestLibFunctions).GetMethod(
                    "UnderscoreLabel_progressValue",
                    BindingFlags.Public | BindingFlags.Static | BindingFlags.IgnoreCase)
                ?? throw new InvalidOperationException(
                    "UnderscoreLabel_progressValue method missing — fixture regressed or " +
                    "function-emission pipeline dropped the `_:` overload.");
            var parameters = method.GetParameters();
            AssertEqual(1, parameters.Length, "UnderscoreLabel_progressValue must take exactly one parameter");
            AssertParameterNameIsSane(parameters[0].Name, $"{method.Name}.<param 0>");
            // Pin the exact role-derived name: `Double` → `value` via
            // NameProvider.DeriveParameterNameFromType. A bare-shape regression
            // (e.g. `param`, `arg0`) would pass the sanity helper while losing
            // the role-based derived name.
            AssertEqual("value", parameters[0].Name,
                $"{method.Name}.<param 0>: Double `_:` parameter must derive to `value`");
        }

        {
            var target = typeof(UnderscoreLabelTarget);
            var method = target.GetMethod("ContentsGravity")
                ?? throw new InvalidOperationException(
                    "UnderscoreLabelTarget.ContentsGravity missing — method-emission " +
                    "pipeline dropped the `_:` second parameter.");
            var parameters = method.GetParameters();
            AssertEqual(1, parameters.Length, "UnderscoreLabelTarget.ContentsGravity must take exactly one parameter");
            AssertParameterNameIsSane(parameters[0].Name, "UnderscoreLabelTarget.ContentsGravity.<param 0>");
            // Pin the lifted external label: `func contentsGravity(for _: Int32)`
            // → external label `for` lifted onto the C# parameter. Generator emits
            // `@for` to escape the C# keyword; reflection reports the unescaped name.
            AssertEqual("for", parameters[0].Name,
                "UnderscoreLabelTarget.ContentsGravity.<param 0>: external label `for` must lift onto the parameter name");
        }

        {
            // Enum-case-with-`_:`-payload projects as a static factory method on
            // the C# enum mirror class. Locate the factory and check its
            // first parameter name.
            var enumType = typeof(UnderscoreLabelPlaybackMode)
                ?? throw new InvalidOperationException(
                    "UnderscoreLabelPlaybackMode type missing — enum emission regressed.");
            var progressFactory =
                enumType.GetMethod("Progress")
                ?? enumType.GetMethod("Progress",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            AssertTrue(progressFactory is not null,
                "UnderscoreLabelPlaybackMode.Progress factory must exist (enum case " +
                "`progress(_: Double)` projects as static factory method).");
            var parameters = progressFactory!.GetParameters();
            AssertTrue(parameters.Length >= 1,
                "UnderscoreLabelPlaybackMode.Progress factory must take at least one parameter.");
            AssertParameterNameIsSane(parameters[0].Name, "UnderscoreLabelPlaybackMode.Progress.<param 0>");
            // Pin the single-payload role-derived name: enum case `progress(_: Double)`
            // → `value` (single payload drops the `{i}` suffix; multi-payload cases
            // like `marker(_: String, playEndMarker: Bool)` retain `value0`).
            AssertEqual("value", parameters[0].Name,
                "UnderscoreLabelPlaybackMode.Progress.<param 0>: single-payload `_:` case must derive to `value`");
        }
    }

    // Helper: rejects the three documented failure modes. Permits any other
    // identifier so the assertion stays robust against future renaming.
    private void AssertParameterNameIsSane(string? name, string context)
    {
        AssertTrue(!string.IsNullOrEmpty(name),
            $"{context}: parameter must have a name (null/empty fails C# naming requirements).");

        // Mode 3: literal underscore. Legal C# but collides with the
        // discard-pattern symbol and trips static analyzers.
        AssertTrue(name != "_",
            $"{context}: parameter name `_` is the literal-underscore failure mode " +
            "(collides with C# discard pattern). Expected a synthesized identifier.");

        // Mode 2: positional placeholder `value0`, `value1`, …
        AssertTrue(!(name!.StartsWith("value") && name.Length > 5 && char.IsDigit(name[5])),
            $"{context}: parameter name `{name}` looks like the positional-placeholder " +
            "failure mode (`value0`, `value1`, …). Expected a meaningful synthesized identifier.");

        // Mode 1: lowercased typedef-name leakage. The original regression shape was
        // `cGFloat` from `AnimationProgressTime = CGFloat`. The
        // analog here is the typealias `UnderscoreLabelAnimationProgress`
        // — the lowercased-leak shape would project as
        // `underscoreLabelAnimationProgress`.
        AssertTrue(name != "underscoreLabelAnimationProgress" && name != "uNderscoreLabelAnimationProgress",
            $"{context}: parameter name `{name}` looks like the lowercased-typealias-leak " +
            "failure mode. Expected a synthesized identifier based on the parameter role.");
    }

    #endregion
}
