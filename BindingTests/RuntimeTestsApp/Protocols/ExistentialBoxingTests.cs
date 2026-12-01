// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using SwiftBindingsTestLib.SwiftInterop;
using Swift;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Existential boxing tests — verifies concrete types conforming to a protocol
/// can be passed as existential parameters (any Protocol) to Swift functions
/// and class constructors.
///
/// Covers concrete values, Swift conformers boxed into existentials, and managed proxies.
/// </summary>
public class ExistentialBoxingTests : TestBase
{
    public ExistentialBoxingTests(TestResults results) : base(results) { }

    public void TestSimpleModeConstruction()
    {
        using var mode = new SimpleMode();
        AssertEqual("simple", mode.ModeName, "Direct SimpleMode name");
        AssertTrue(mode.Validate(1), "Direct SimpleMode accepts 1");
        AssertTrue(mode.Validate(100), "Direct SimpleMode accepts 100");
        AssertTrue(mode.Validate(0), "Direct SimpleMode accepts zero");
        AssertFalse(mode.Validate(-1), "Direct SimpleMode rejects -1");
    }

    public void TestStrictModeConstruction()
    {
        using var mode = new StrictMode();
        AssertEqual("strict", mode.ModeName, "Direct StrictMode name");
        AssertTrue(mode.Validate(1), "Direct StrictMode accepts 1");
        AssertTrue(mode.Validate(50), "Direct StrictMode accepts 50");
        AssertFalse(mode.Validate(0), "Direct StrictMode rejects zero");
        AssertFalse(mode.Validate(-1), "Direct StrictMode rejects -1");
        AssertTrue(mode.Validate(999), "Direct StrictMode accepts 999");
        AssertFalse(mode.Validate(1000), "Direct StrictMode rejects 1000");
    }

    public void TestModeProcessorWithSimpleImpl()
    {
        {
            var impl = new TestSimpleProcessingMode();
            using var proxy = new ProcessingModeProxy(impl);
            using var processor = new ModeProcessor(proxy);
            AssertTrue(processor.Process(42), "Managed simple proxy accepts 42");
            AssertEqual("simple", processor.GetModeName(), "Managed simple proxy returns its name");
            GC.KeepAlive(impl);
        }

        {
            var impl = new TestStrictProcessingMode();
            using var proxy = new ProcessingModeProxy(impl);
            using var processor = new ModeProcessor(proxy);
            AssertTrue(processor.Process(1), "Managed strict proxy accepts 1");
            AssertFalse(processor.Process(-1), "Managed strict proxy rejects -1");
            GC.KeepAlive(impl);
        }
    }

    // The direct controls distinguish a conformer's field-storage failure from existential boxing failures.
    public void TestRichModeDirectConstruction()
    {
        var mode = new RichMode();
        AssertEqual("rich", mode.ModeName.ToString(), "RichMode.ModeName direct");
        AssertTrue(mode.Validate(50), "RichMode.Validate(50) direct within [10,100]");
        AssertFalse(mode.Validate(5), "RichMode.Validate(5) direct below threshold");
        AssertFalse(mode.Validate(150), "RichMode.Validate(150) direct above ceiling");
        TestLogger.Info("RichMode direct construction + validate passed");
    }

    public void TestOpenModeDirectConstruction()
    {
        var mode = new OpenMode();
        AssertEqual("open", mode.ModeName.ToString(), "OpenMode.ModeName direct");
        AssertTrue(mode.Validate(10), "OpenMode.Validate(10) direct at threshold");
        AssertTrue(mode.Validate(9999), "OpenMode.Validate(9999) direct (nil ceiling)");
        AssertFalse(mode.Validate(9), "OpenMode.Validate(9) direct below threshold");
        TestLogger.Info("OpenMode direct construction + validate passed");
    }

    public void TestClassModeDirectConstruction()
    {
        var mode = new ClassMode();
        AssertEqual("cls", mode.ModeName.ToString(), "ClassMode.ModeName direct");
        AssertTrue(mode.Validate(5), "ClassMode.Validate(5) direct");
        AssertFalse(mode.Validate(4), "ClassMode.Validate(4) direct");
        TestLogger.Info("ClassMode direct construction + validate passed");
    }

    // A boxed Swift value owns its existential payload. Managed proxies borrow theirs.
    // Keep each layout independently observable through the constructor and Swift witness calls.
    public void TestModeProcessorBoxedSimpleModeCtor()
    {
        // Trivial resilient struct — inline existential payload (<= 24B), owns=true.
        var processor = new ModeProcessor(new SimpleMode());
        AssertTrue(processor.Process(42), "ModeProcessor(boxed SimpleMode).Process(42)");
        AssertFalse(processor.Process(-1), "ModeProcessor(boxed SimpleMode).Process(-1)");
        AssertEqual("simple", processor.GetModeName(), "ModeProcessor(boxed SimpleMode).GetModeName()");
        TestLogger.Info("ModeProcessor with boxed SimpleMode struct passed");
    }

    public void TestModeProcessorBoxedRichModeCtor()
    {
        // Non-trivial resilient struct (String + Optional<Int32>) — forces the existential
        // payload out of line via swift_allocBox, the primary NativeAOT crash reproduction. RichMode's ceiling is 100.
        var processor = new ModeProcessor(new RichMode());
        AssertTrue(processor.Process(50), "ModeProcessor(boxed RichMode).Process(50) within [10,100]");
        AssertFalse(processor.Process(5), "ModeProcessor(boxed RichMode).Process(5) below threshold");
        AssertFalse(processor.Process(150), "ModeProcessor(boxed RichMode).Process(150) above ceiling");
        AssertEqual("rich", processor.GetModeName(), "ModeProcessor(boxed RichMode).GetModeName()");
        TestLogger.Info("ModeProcessor with boxed RichMode (non-inline allocBox) struct passed");
    }

    public void TestModeProcessorBoxedOpenModeCtor()
    {
        // Same non-inline struct shape, but the Optional<Int32> field is nil — exercises the
        // other Optional-payload branch through the boxed existential.
        var processor = new ModeProcessor(new OpenMode());
        AssertTrue(processor.Process(10), "ModeProcessor(boxed OpenMode).Process(10)");
        AssertTrue(processor.Process(9999), "ModeProcessor(boxed OpenMode).Process(9999) nil ceiling");
        AssertFalse(processor.Process(9), "ModeProcessor(boxed OpenMode).Process(9)");
        AssertEqual("open", processor.GetModeName(), "ModeProcessor(boxed OpenMode).GetModeName()");
        TestLogger.Info("ModeProcessor with boxed OpenMode (nil ceiling) passed");
    }

    public void TestModeProcessorBoxedClassModeCtor()
    {
        // Reference-type conformer control — bridges through ARC, not an inline/allocBox copy.
        var processor = new ModeProcessor(new ClassMode());
        AssertTrue(processor.Process(5), "ModeProcessor(boxed ClassMode).Process(5)");
        AssertFalse(processor.Process(4), "ModeProcessor(boxed ClassMode).Process(4)");
        AssertEqual("cls", processor.GetModeName(), "ModeProcessor(boxed ClassMode).GetModeName()");
        TestLogger.Info("ModeProcessor with boxed ClassMode reference conformer passed");
    }

    public void TestModeProcessorMatchesBoxedStructArg()
    {
        // Sibling *method* (not ctor) that boxes an existential argument — same owns=true
        // packing path at a method call site. The processor itself is built from a boxed
        // struct too, so both the ctor box and the method-arg box are live at once.
        var processor = new ModeProcessor(new RichMode());
        // RichMode[10,100].Validate(50)=true; SimpleMode.Validate(50)=true → agree.
        AssertTrue(processor.Matches(new SimpleMode(), 50), "Matches(boxed SimpleMode, 50) agree");
        // RichMode[10,100].Validate(150)=false; SimpleMode.Validate(150)=true → disagree.
        AssertFalse(processor.Matches(new SimpleMode(), 150), "Matches(boxed SimpleMode, 150) disagree");
        // Method-arg box of the non-inline OpenMode as well (nil-ceiling branch).
        AssertTrue(processor.Matches(new OpenMode(), 50), "Matches(boxed OpenMode, 50) agree");
        TestLogger.Info("ModeProcessor.Matches with boxed struct arguments passed");
    }

    public void TestPipelineBoxedRichModeCtor()
    {
        // Collection + boxed non-inline existential in one constructor (owns=true box coexists
        // with an array-marshalling temporary).
        var pipeline = new Pipeline(new[] { 1, 2, 3 }, new RichMode());
        AssertEqual(3, pipeline.GetStepCount(), "Pipeline(boxed RichMode).GetStepCount()");
        AssertEqual("rich", pipeline.GetModeName(), "Pipeline(boxed RichMode).GetModeName()");
        TestLogger.Info("Pipeline with boxed RichMode struct passed");
    }

    public void TestRunWithModeBoxedRichMode()
    {
        // Free-function argument boxing of the non-inline struct.
        AssertTrue(TestLibFunctions.RunWithMode(new RichMode(), 50), "RunWithMode(boxed RichMode, 50)");
        AssertFalse(TestLibFunctions.RunWithMode(new RichMode(), 150), "RunWithMode(boxed RichMode, 150)");
        TestLogger.Info("RunWithMode with boxed RichMode struct passed");
    }

    public void TestPipelineGetStepCount()
    {
        {
            var impl = new TestSimpleProcessingMode();
            using var proxy = new ProcessingModeProxy(impl);
            using var pipeline = new Pipeline(new[] { 10, 20, 30, 40 }, proxy);
            AssertEqual(4, pipeline.GetStepCount(), "Array plus simple proxy pipeline retains all four steps");
            GC.KeepAlive(impl);
        }

        {
            var impl = new TestStrictProcessingMode();
            using var proxy = new ProcessingModeProxy(impl);
            using var pipeline = new Pipeline(new[] { 1, 2 }, proxy);
            AssertEqual("strict", pipeline.GetModeName(), "Array plus strict proxy pipeline dispatches GetModeName");
            GC.KeepAlive(impl);
        }
    }

    public void TestRunWithModeSimple()
    {
        {
            var impl = new TestSimpleProcessingMode();
            using var proxy = new ProcessingModeProxy(impl);
            AssertTrue(TestLibFunctions.RunWithMode(proxy, 42), "RunWithMode accepts 42 via the simple proxy");
            GC.KeepAlive(impl);
        }

        {
            var impl = new TestStrictProcessingMode();
            using var proxy = new ProcessingModeProxy(impl);
            AssertTrue(TestLibFunctions.RunWithMode(proxy, 10), "RunWithMode accepts 10 via the strict proxy");
            AssertFalse(TestLibFunctions.RunWithMode(proxy, -5), "RunWithMode rejects -5 via the strict proxy");
            GC.KeepAlive(impl);
        }
    }

    public void TestCompareResultsSameMode()
    {
        var first = new TestSimpleProcessingMode();
        var second = new TestSimpleProcessingMode();
        var strict = new TestStrictProcessingMode();
        using var simpleA = new ProcessingModeProxy(first);
        using var simpleB = new ProcessingModeProxy(second);
        using var strictProxy = new ProcessingModeProxy(strict);
        AssertTrue(TestLibFunctions.CompareResults(simpleA, simpleB, 42), "CompareResults agrees for two simple proxies at 42");
        AssertFalse(TestLibFunctions.CompareResults(simpleA, strictProxy, 0), "CompareResults differs for simple and strict proxies at zero");
        GC.KeepAlive(first);
        GC.KeepAlive(second);
        GC.KeepAlive(strict);
    }

    public void TestConfigurableItemUsesDefault()
    {
        using var defaultItem = new ConfigurableItem("WiFi");
        AssertEqual("WiFi", defaultItem.ConfigName, "ConfigurableItem.ConfigName through the concrete wrapper");
        IConfigurable iface = defaultItem;
        AssertNotNull(iface, "ConfigurableItem with a default satisfies IConfigurable");

        using var customItem = new CustomConfigItem("WiFi");
        AssertEqual("Custom: WiFi", customItem.Configure(), "CustomConfigItem native Configure override");
    }

    public void TestRunModeConsumerWithSimpleMode()
    {
        using var consumer = new SimpleModeConsumer();
        using var simple = new SimpleMode();
        using var strict = new StrictMode();
        AssertEqual("Consumed: simple", TestLibFunctions.RunModeConsumer(consumer, simple), "RunModeConsumer with SimpleMode");
        AssertEqual("Consumed: strict", TestLibFunctions.RunModeConsumer(consumer, strict), "RunModeConsumer with StrictMode");
    }

    public void TestMultiProtocolEntityCreation()
    {
        using var entity = new MultiProtocolEntity("e1", "TestEntity");
        AssertEqual("e1", entity.Id.ToString(), "MultiProtocolEntity.Id");
        AssertEqual("TestEntity", entity.Name.ToString(), "MultiProtocolEntity.Name");
        var description = entity.GetDescribe();
        AssertTrue(description.Contains("e1"), "MultiProtocolEntity description includes id");
        AssertTrue(description.Contains("TestEntity"), "MultiProtocolEntity description includes name");
    }

    public void TestTaggedItemCreation()
    {
        var item = new TaggedItem("important");
        AssertNotNull(item, "TaggedItem created");
        AssertEqual("important", item.Tag.ToString(), "TaggedItem.Tag");
        TestLogger.Info("TaggedItem creation passed");
    }

    public void TestLengthRuleCreation()
    {
        using var rule = new LengthRule("maxlen", 2, 5);
        AssertEqual("maxlen", rule.RuleName.ToString(), "LengthRule.RuleName");
        AssertEqual(2, rule.StrictLevel, "LengthRule.StrictLevel");
        AssertTrue(rule.Validate("hi"), "LengthRule accepts a short string");
        AssertFalse(rule.Validate("toolongstring"), "LengthRule rejects a string over the limit");
    }
}

/// <summary>
/// C# implementation of IProcessingMode — simple mode (accepts non-negative).
/// </summary>
internal class TestSimpleProcessingMode : IProcessingMode
{
    public string ModeName => "simple";
    public bool Validate(int input) => input >= 0;
}

/// <summary>
/// C# implementation of IProcessingMode — strict mode (accepts 0 < x < 1000).
/// </summary>
internal class TestStrictProcessingMode : IProcessingMode
{
    public string ModeName => "strict";
    public bool Validate(int input) => input > 0 && input < 1000;
}
