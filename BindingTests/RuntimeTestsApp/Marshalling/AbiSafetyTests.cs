// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Exercises Swift instance calls whose ABI depends on frozen layout,
/// resilient storage, class allocation, or argument register placement.
/// </summary>
public class AbiSafetyRuntimeTests : TestBase
{
    public AbiSafetyRuntimeTests(TestResults results) : base(results) { }

    public void TestVectorAnimationColorLikeConstruction()
    {
        var color = new VectorAnimationColorLike(r: 1.0, g: 0.5, b: 0.25, a: 1.0);
        AssertApproxEqual(1.0, color.R, message: "Initial color: R");
        AssertApproxEqual(0.5, color.G, message: "Initial color: G");
        AssertApproxEqual(0.25, color.B, message: "Initial color: B");
        AssertApproxEqual(1.0, color.A, message: "Initial color: A");
        AssertTrue(color.GetDescribe().Contains("1.0"), "Initial color: Swift description includes R");

        color.R = 0.9;
        color.G = 0.6;
        color.B = 0.3;
        color.A = 0.8;
        AssertApproxEqual(0.9, color.R, message: "Mutated color: R");
        AssertApproxEqual(0.6, color.G, message: "Mutated color: G");
        AssertApproxEqual(0.3, color.B, message: "Mutated color: B");
        AssertApproxEqual(0.8, color.A, message: "Mutated color: A");
        AssertApproxEqual(0.6, color.GetBrightness(), message: "Mutated color: Swift computes mean RGB");

        var transparent = color.WithAlpha(0.5);
        AssertApproxEqual(0.5, transparent.A, message: "WithAlpha result: new A");
        AssertApproxEqual(0.9, transparent.R, message: "WithAlpha result: preserved R");
        AssertApproxEqual(0.6, transparent.G, message: "WithAlpha result: preserved G");
        AssertApproxEqual(0.3, transparent.B, message: "WithAlpha result: preserved B");
    }

    public void TestFeatureFlagsConstruction()
    {
        var flags = new FeatureFlags(enableLogging: true, enableCache: false, debugMode: true);
        AssertTrue(flags.EnableLogging, "Initial flags: logging enabled");
        AssertFalse(flags.EnableCache, "Initial flags: cache disabled");
        AssertTrue(flags.DebugMode, "Initial flags: debug enabled");
        AssertEqual(2, flags.GetActiveCount(), "Initial flags: Swift counts two active flags");
        AssertFalse(flags.GetAllEnabled(), "Initial flags: cache is still disabled");

        flags.EnableLogging = false;
        AssertFalse(flags.EnableLogging, "Mutated flags: logging disabled");
        flags.EnableLogging = true;
        flags.EnableCache = true;
        AssertTrue(flags.EnableLogging, "Mutated flags: logging enabled again");
        AssertTrue(flags.EnableCache, "Mutated flags: cache enabled");
        AssertTrue(flags.GetAllEnabled(), "Mutated flags: Swift sees all three enabled");

        flags.DebugMode = false;
        AssertFalse(flags.DebugMode, "Mutated flags: debug disabled");
        AssertTrue(flags.GetDescribe().Contains("true"), "Mutated flags: Swift describes active flags");
    }

    public void TestLargeConfigConstruction()
    {
        var config = new LargeConfig(width: 10, height: 20, depth: 30);
        AssertEqual((nint)10, config.Width, "Initial LargeConfig: width");
        AssertEqual((nint)20, config.Height, "Initial LargeConfig: height");
        AssertEqual((nint)30, config.Depth, "Initial LargeConfig: depth");
        AssertEqual((nint)6000, config.GetVolume(), "Initial LargeConfig: volume");

        config.Width = 100;
        config.Height = 200;
        config.Depth = 300;
        AssertEqual((nint)100, config.Width, "Mutated LargeConfig: width");
        AssertEqual((nint)200, config.Height, "Mutated LargeConfig: height");
        AssertEqual((nint)300, config.Depth, "Mutated LargeConfig: depth");
        AssertEqual((nint)220000, config.GetSurfaceArea(), "Mutated LargeConfig: surface area");
        var description = config.GetDescribe();
        AssertTrue(description.Contains("100"), "Mutated LargeConfig: description includes width");
        AssertTrue(description.Contains("200"), "Mutated LargeConfig: description includes height");
        AssertTrue(description.Contains("300"), "Mutated LargeConfig: description includes depth");
    }

    public void TestFlexibleConfigShouldRetry()
    {
        using var retry = new FlexibleConfig(name: "api", retryCount: 3);
        AssertTrue(retry.GetShouldRetry(), "FlexibleConfig(3 retries): retries enabled");
        var description = retry.GetDescribe();
        AssertTrue(description.Contains("api"), "FlexibleConfig(3 retries): description includes name");
        AssertTrue(description.Contains("3"), "FlexibleConfig(3 retries): description includes count");

        using var noRetry = new FlexibleConfig(name: "api", retryCount: 0);
        AssertFalse(noRetry.GetShouldRetry(), "FlexibleConfig(0 retries): retries disabled");
    }

    public void TestMultiInitClassParameterless()
    {
        // Calling the allocating constructor from C# exercises the hidden metatype route.
        using var direct = new MultiInitClass();
        AssertEqual("default", direct.Label.ToString(), "MultiInitClass(): label");
        AssertEqual(0, direct.Value, "MultiInitClass(): value");
        AssertFalse(direct.Enabled, "MultiInitClass(): enabled flag");

        using var fromSwift = TestLibFunctions.CreateMultiInitDefault();
        AssertEqual("default", fromSwift.Label.ToString(), "CreateMultiInitDefault(): label");
        AssertEqual(0, fromSwift.Value, "CreateMultiInitDefault(): value");
    }

    public void TestMultiInitClassBoolParam()
    {
        foreach (var (enabled, label, value) in new[] { (true, "enabled", 1), (false, "disabled", 0) })
        {
            using var instance = new MultiInitClass(enabled: enabled);
            AssertEqual(label, instance.Label.ToString(), $"MultiInitClass(enabled: {enabled}): label");
            AssertEqual(value, instance.Value, $"MultiInitClass(enabled: {enabled}): value");
            AssertEqual(enabled, instance.Enabled, $"MultiInitClass(enabled: {enabled}): enabled flag");
            if (enabled)
            {
                var description = instance.GetDescribe();
                AssertTrue(description.Contains("enabled"), "MultiInitClass(true): description includes label");
                AssertTrue(description.Contains("1"), "MultiInitClass(true): description includes value");
                AssertTrue(description.Contains("true"), "MultiInitClass(true): description includes enabled flag");
            }
        }

        using var custom = new MultiInitClass(label: "custom", value: 42);
        AssertEqual("custom", custom.Label.ToString(), "MultiInitClass(custom, 42): label");
        AssertEqual(42, custom.Value, "MultiInitClass(custom, 42): value");
        AssertTrue(custom.Enabled, "MultiInitClass(custom, 42): enabled flag");
    }

    public void TestFrozenRectConstruction()
    {
        // The allocating constructor returns a 32-byte frozen aggregate.
        var rect = new FrozenRect(x: 10.0, y: 20.0, width: 100.0, height: 50.0);
        AssertApproxEqual(10.0, rect.X, message: "FrozenRect constructor: X");
        AssertApproxEqual(20.0, rect.Y, message: "FrozenRect constructor: Y");
        AssertApproxEqual(100.0, rect.Width, message: "FrozenRect constructor: width");
        AssertApproxEqual(50.0, rect.Height, message: "FrozenRect constructor: height");
        AssertApproxEqual(5000.0, rect.Area, message: "FrozenRect computed area");

        var moved = rect.Offset(dx: 5.0, dy: -3.0);
        AssertApproxEqual(15.0, moved.X, message: "FrozenRect.Offset result: X");
        AssertApproxEqual(17.0, moved.Y, message: "FrozenRect.Offset result: Y");
        AssertApproxEqual(100.0, moved.Width, message: "FrozenRect.Offset result: width");
        AssertApproxEqual(50.0, moved.Height, message: "FrozenRect.Offset result: height");

        var fractional = new FrozenRect(x: 1.5, y: 2.5, width: 3.0, height: 4.0);
        var description = TestLibFunctions.DescribeFrozenRect(fractional);
        AssertTrue(description.Contains("1.5") || description.Contains("1,5"), "DescribeFrozenRect: fractional X");
        AssertTrue(description.Contains("2.5") || description.Contains("2,5"), "DescribeFrozenRect: fractional Y");
    }

    public void TestArrayInitHolderArrayConstructor()
    {
        using var simple = new ArrayInitHolder(count: 42);
        AssertEqual(42, simple.Count, "ArrayInitHolder(count: 42): count");
        AssertEqual("count-only", simple.Label.ToString(), "ArrayInitHolder(count: 42): label");
        var description = simple.GetDescribe();
        AssertTrue(description.Contains("42"), "ArrayInitHolder(count: 42): description includes count");
        AssertTrue(description.Contains("count-only"), "ArrayInitHolder(count: 42): description includes label");

        // BUG-3: the non-blittable array argument needs its own safe native route.
        using var fromArray = new ArrayInitHolder(items: new[] { "hello", "world" });
        AssertEqual(2, fromArray.Count, "ArrayInitHolder(items:): count");
        var label = fromArray.Label.ToString();
        AssertTrue(label.Contains("hello"), "ArrayInitHolder(items:): first item");
        AssertTrue(label.Contains("world"), "ArrayInitHolder(items:): second item");
    }

    public void TestFinalPropertyHolderConstruction()
    {
        using var holder = new FinalPropertyHolder(intValue: 42, floatValue: 3.14, stringValue: "hello", boolValue: true);
        AssertEqual(42, holder.IntValue, "Initial FinalPropertyHolder: IntValue");
        AssertApproxEqual(3.14, holder.FloatValue, message: "Initial FinalPropertyHolder: FloatValue");
        AssertEqual("hello", holder.StringValue.ToString(), "Initial FinalPropertyHolder: StringValue");
        AssertTrue(holder.BoolValue, "Initial FinalPropertyHolder: BoolValue");

        holder.IntValue = 99;
        holder.FloatValue = 2.718;
        using var newName = new SwiftString("new");
        holder.StringValue = newName;
        AssertEqual(99, holder.IntValue, "Mutated FinalPropertyHolder: IntValue");
        AssertApproxEqual(2.718, holder.FloatValue, message: "Mutated FinalPropertyHolder: FloatValue");
        AssertEqual("new", holder.StringValue.ToString(), "Mutated FinalPropertyHolder: StringValue");
        holder.BoolValue = false;
        AssertFalse(holder.BoolValue, "FinalPropertyHolder: BoolValue after setting false");
        holder.BoolValue = true;
        AssertTrue(holder.BoolValue, "FinalPropertyHolder: BoolValue after setting true again");

        var summary = holder.Summary.ToString();
        AssertTrue(summary.Contains("99"), "Mutated FinalPropertyHolder: Swift summary includes int");
        AssertTrue(summary.Contains("new"), "Mutated FinalPropertyHolder: Swift summary includes string");
        AssertTrue(summary.Contains("true"), "Mutated FinalPropertyHolder: Swift summary includes bool");
    }

    #region sumSevenInts — Register-Spill Thunk Symmetry (@_cdecl Fallback)

    public void TestSumSevenIntsRegisterSpillFallback()
    {
        // Seven Int args fit arm64's eight integer argument registers but spill past x86_64 SysV's
        // six, so the x86_64 thunk declines. The generator must fall the whole method back to the
        // @_cdecl wrapper rather than emit an arm64-only thunk the architecture-neutral C# would then
        // import on x86_64 — that would throw EntryPointNotFound on the Rosetta slice. A correct sum
        // proves the wrapper symbol resolves and is wired on both architectures.
        var sum = TestLibFunctions.SumSevenInts(1, 2, 3, 4, 5, 6, 7);
        AssertEqual((nint)28, sum, "sumSevenInts(1..7) = 28");
        TestLogger.Info($"SumSevenInts(1..7) = {sum}");
    }

    #endregion

    public void TestHashHolderByValueRoundTrip()
    {
        // AnyHashable?'s five-word slot must keep the following tag at its Swift offset.
        using var direct = new HashHolder(tag: 123);
        AssertEqual((nint)123, direct.ReadTag(), "HashHolder constructor: Swift reads tag");
        AssertEqual((nint)123, direct.Tag, "HashHolder constructor: projected tag");
        AssertEqual((nint)123, TestLibFunctions.HashHolderRoundTripTag(direct), "HashHolder passed by value: Swift reads tag");

        using var fromSwift = TestLibFunctions.MakeHashHolder(99);
        AssertEqual((nint)99, fromSwift.ReadTag(), "MakeHashHolder: Swift reads tag from returned buffer");
        AssertEqual((nint)99, fromSwift.Tag, "MakeHashHolder: projected tag");
    }

    public void TestPrimitiveOptionalHolderByValueRoundTrip()
    {
        // The optional Int takes two words. The trailing tag must survive both tag-byte states.
        using var some = TestLibFunctions.MakePrimitiveOptionalHolder(7, 100);
        AssertEqual((nint)100, some.ReadTag(), "Factory result with some: trailing tag");
        AssertEqual((nint)107, TestLibFunctions.PrimitiveOptionalHolderRoundTrip(some),
            "By-value holder with some: tag plus payload");

        using var nil = TestLibFunctions.MakePrimitiveOptionalHolderNil(77);
        AssertEqual((nint)77, TestLibFunctions.PrimitiveOptionalHolderRoundTrip(nil),
            "By-value holder with nil: tag only");
    }
}
