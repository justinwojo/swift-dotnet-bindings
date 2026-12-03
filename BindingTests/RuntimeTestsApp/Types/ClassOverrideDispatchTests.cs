// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Types;

/// <summary>
/// A C# subclass of a bound open class overrides open members. Swift code holding the instance
/// through the base type must reach the C# override through its own dynamic dispatch; the override's
/// base call must reach Swift's implementation exactly once; and that implementation's own calls to
/// other open members must dispatch again. A slot the C# subclass does not override keeps Swift's
/// implementation, and an instance of the bound class itself never leaves Swift.
/// </summary>
public class ClassOverrideDispatchTests : TestBase
{
    public ClassOverrideDispatchTests(TestResults results) : base(results) { }

    /// <summary>Overrides both hooks; each records itself and calls the Swift base.</summary>
    private sealed class TracingHost : OverrideHost
    {
        public TracingHost(int seed) : base(seed) { }

        public string Log { get; private set; } = "";
        public int TransformCalls { get; private set; }
        public int AdjustCalls { get; private set; }

        public override int Transform(int x)
        {
            Log += "C";
            TransformCalls++;
            var baseResult = base.Transform(x);
            Log += "c";
            return baseResult + 100;
        }

        public override int Adjust(int x)
        {
            Log += "D";
            AdjustCalls++;
            return base.Adjust(x) + 1000;
        }
    }

    /// <summary>Overrides only the first hook.</summary>
    private sealed class TransformOnlyHost : OverrideHost
    {
        public TransformOnlyHost(int seed) : base(seed) { }

        public int TransformCalls { get; private set; }

        public override int Transform(int x)
        {
            TransformCalls++;
            return base.Transform(x) + 100;
        }
    }

    public void TestSwiftTemplateReachesCSharpOverrides()
    {
        using var host = new TracingHost(seed: 3);

        // T → C# Transform → Swift transform (S) → C# Adjust → Swift adjust (A): 5+10=15, +1000,
        // ×2 = 2030, +100 = 2130, + seed 3.
        var result = OverrideHostDriver.Run(host, 5);

        AssertEqual(2133, result, "the template must combine both C# overrides and both Swift bases");
        AssertEqual("TSA", host.SwiftTrace, "each Swift implementation must run exactly once, in order");
        AssertEqual("CDc", host.Log, "the nested hook must reach C# from inside Swift's base of the first");
        AssertEqual(1, host.TransformCalls, "Transform must be reached exactly once");
        AssertEqual(1, host.AdjustCalls, "Adjust must be reached exactly once");
    }

    public void TestManagedCallOfFinalTemplateReachesCSharpOverrides()
    {
        using var host = new TracingHost(seed: 3);

        var result = host.RunTemplate(5);

        AssertEqual(2133, result, "a C# call of the final template must still reach both overrides from Swift");
        AssertEqual("TSA", host.SwiftTrace, "each Swift implementation must run exactly once");
        AssertEqual("CDc", host.Log, "both overrides must run");
    }

    public void TestSwiftDirectHookCallReachesCSharpOverride()
    {
        using var host = new TracingHost(seed: 0);

        var result = OverrideHostDriver.CallAdjust(host, 5);

        AssertEqual(1015, result, "Swift's call of the hook must return the C# override's value");
        AssertEqual("A", host.SwiftTrace, "the override's base call must reach Swift once");
        AssertEqual("D", host.Log, "only the called hook must run");
    }

    public void TestUnoverriddenSlotRunsSwift()
    {
        using var host = new TransformOnlyHost(seed: 3);

        // T → C# Transform → Swift transform (S) → Swift adjust (A): 15 ×2 = 30, +100, +3.
        var result = OverrideHostDriver.Run(host, 5);

        AssertEqual(133, result, "the slot the subclass does not override must keep Swift's implementation");
        AssertEqual("TSA", host.SwiftTrace, "every Swift implementation must run once");
        AssertEqual(1, host.TransformCalls, "the overridden hook must be reached once");
        AssertEqual(15, OverrideHostDriver.CallAdjust(host, 5), "a direct Swift call of the unoverridden hook must run Swift");
    }

    public void TestBoundClassInstanceStaysInSwift()
    {
        using var host = new OverrideHost(seed: 3);

        var result = OverrideHostDriver.Run(host, 5);

        AssertEqual(33, result, "an instance of the bound class must run Swift's implementations");
        AssertEqual("TSA", host.SwiftTrace, "every Swift implementation must run once");
    }

    public void TestStoredHostReachesCSharpOverride()
    {
        using var host = new TracingHost(seed: 3);
        using var driver = new OverrideHostDriver();

        driver.Store(host);
        var result = driver.RunStored(5);
        driver.Clear();

        AssertEqual(2133, result, "a host Swift stored must reach the C# overrides when Swift calls it later");
        AssertEqual("CDc", host.Log, "both overrides must run");
    }

    // ==================== Properties ====================

    /// <summary>Overrides both accessors of a stored property; each calls Swift's own accessor.</summary>
    private sealed class ScaledGauge : OverrideGauge
    {
        public ScaledGauge(int level) : base(level) { }

        public override int Level
        {
            get => base.Level * 10;
            set => base.Level = value + 1;
        }
    }

    /// <summary>Overrides only the getter: Swift keeps its own setter.</summary>
    private sealed class OffsetGauge : OverrideGauge
    {
        public OffsetGauge(int level) : base(level) { }

        public override int Level => base.Level + 1;
    }

    private sealed class LowCeilingGauge : OverrideGauge
    {
        public LowCeilingGauge() : base(0) { }

        public override int Ceiling => 7;
    }

    public void TestStoredPropertyOverride_ReachesBothAccessorsFromSwift()
    {
        using var gauge = new ScaledGauge(2);

        AssertEqual(20, gauge.ReadLevel(), "Swift's read of the property must reach the C# getter");
        // level += 3: the C# getter reads 20, the C# setter stores 23 + 1 in Swift's storage.
        gauge.Raise(3);
        AssertEqual(240, gauge.ReadLevel(), "Swift's write of the property must reach the C# setter");
        AssertEqual(240, gauge.Level, "a C# read must agree with Swift's");
    }

    public void TestGetterOnlyOverride_LeavesTheSetterToSwift()
    {
        using var gauge = new OffsetGauge(5);

        // level += 1: the C# getter reads 6, Swift's own setter stores 7.
        gauge.Raise(1);

        AssertEqual(8, gauge.ReadLevel(), "the getter must reach C# and the setter must stay Swift's");
    }

    public void TestReadOnlyPropertyOverride_ReachedFromSwift()
    {
        using var gauge = new LowCeilingGauge();
        using var plain = new OverrideGauge(level: 0);

        AssertEqual(7, gauge.ReadCeiling(), "Swift's read of a read-only property must reach the C# override");
        AssertEqual(100, plain.ReadCeiling(), "the bound class itself must keep Swift's implementation");
    }

    /// <summary>Overrides a property Swift declares as <c>Int</c>, which C# projects as <c>int</c>.</summary>
    private sealed class SpanGauge : OverrideGauge
    {
        public SpanGauge() : base(0) { }

        public override int Span
        {
            get => base.Span * 10;
            set => base.Span = value + 1;
        }
    }

    public void TestNativeIntegerPropertyOverride_ReachesBothAccessorsFromSwift()
    {
        using var gauge = new SpanGauge();

        // span += 2: the C# getter reads 0, the C# setter stores 2 + 1 in Swift's storage.
        gauge.Stretch(2);
        AssertEqual(30L, (long)gauge.ReadSpan(), "Swift's read and write of an Int property must reach the C# accessors");
        AssertEqual(30, gauge.Span, "a C# read must agree with Swift's");
    }

    // ==================== Class references ====================

    /// <summary>Takes a gauge from Swift and returns gauges to it.</summary>
    private sealed class FactoryGauge : OverrideGauge
    {
        public FactoryGauge(bool callBase) : base(0) => _callBase = callBase;

        private readonly bool _callBase;

        public WeakReference? LastMade { get; private set; }

        public override int Partner(OverrideGauge other) => other.Level + 1000;

        public override OverrideGauge Make(int level)
        {
            var made = _callBase ? base.Make(level + 1) : new OverrideGauge(level * 2);
            LastMade = new WeakReference(made);
            return made;
        }
    }

    public void TestClassArgument_ReachesTheOverrideAsABoundObject()
    {
        var live = OverrideGauge.Live;
        using (var gauge = new FactoryGauge(callBase: false))
        using (var other = new OverrideGauge(level: 4))
        {
            AssertEqual(1004, gauge.Pair(other), "Swift's call with a class argument must reach the C# override");
        }

        // The override's own object for the argument holds a reference of its own, released on collection.
        AssertTrue(WaitForGauges(live), "every Swift gauge must be deinitialized again");
    }

    public void TestClassResult_SwiftOwnsWhatTheOverrideReturns()
    {
        var live = OverrideGauge.Live;
        using (var gauge = new FactoryGauge(callBase: false))
        {
            AssertEqual(10, gauge.ProduceLevel(5), "Swift's call with a class result must reach the C# override");

            // On a thread of its own, so no stale stack slot keeps the override's object reachable.
            OnThread(() => gauge.ProduceAndKeep(6));
            AssertTrue(CollectUntilDead(gauge.LastMade!), "the override's object must be collectable once returned");
            AssertEqual(12, gauge.GetKeptLevel(), "Swift must hold its own reference to the returned instance");

            gauge.ClearKept();
        }

        AssertTrue(WaitForGauges(live), "the returned instance must be released exactly once");
    }

    public void TestClassResult_BaseCallReturnsSwiftsInstance()
    {
        var live = OverrideGauge.Live;
        using (var gauge = new FactoryGauge(callBase: true))
        {
            AssertEqual(6, gauge.ProduceLevel(5), "the override's base call must reach Swift's implementation");

            OnThread(() => gauge.ProduceAndKeep(8));
            AssertTrue(CollectUntilDead(gauge.LastMade!), "the override's object must be collectable once returned");
            AssertEqual(9, gauge.GetKeptLevel(), "Swift must hold its own reference to the instance its base call made");
            gauge.ClearKept();
        }

        AssertTrue(WaitForGauges(live), "the returned instance must be released exactly once");
    }

    // ---- An override C# declares `new` ----

    /// <summary>
    /// Overrides the leaf's members. C# declares them <c>new</c> (lookup from the leaf reaches the
    /// middle's different members first), but Swift's vtable puts them in the root's slots.
    /// </summary>
    private sealed class ShadowLeafOverride : OverrideShadowLeaf
    {
        public int TallyCalls { get; private set; }

        public override int Tally(int x)
        {
            TallyCalls++;
            return base.Tally(x) + 1000;
        }

        public override int Level => base.Level + 1000;
    }

    /// <summary>Overrides the middle's members, which share the root's C# names and parameters.</summary>
    private sealed class ShadowMiddleOverride : OverrideShadowMiddle
    {
        public override string Tally(int x) => "csharp-Tally:" + base.Tally(x);

        public override string Level => "csharp-Level:" + base.Level;
    }

    /// <summary>Overrides the root's members directly.</summary>
    private sealed class ShadowRootOverride : OverrideShadowRoot
    {
        public override int Tally(int x) => base.Tally(x) + 1000;

        public override int Level => base.Level + 1000;
    }

    public void TestOverrideOfANewMember_IsReachedThroughTheRootSlot()
    {
        using var leaf = new ShadowLeafOverride();

        AssertEqual(1105, OverrideShadowDriver.TallyAsRoot(leaf, 5),
            "Swift's call of the root's method must reach the override of the leaf's `new` member, and its base the leaf's Swift implementation");
        AssertEqual(1, leaf.TallyCalls, "the override must be reached exactly once");
        AssertEqual(1003, OverrideShadowDriver.LevelAsRoot(leaf),
            "Swift's read of the root's property must reach the override of the leaf's `new` property");
        AssertEqual(1105, leaf.Tally(5), "a C# call typed as the leaf must reach the override");
    }

    public void TestOverrideOfANewMember_LeavesTheMembersItHidesToSwift()
    {
        using var leaf = new ShadowLeafOverride();

        AssertEqual("middle-Tally:5", OverrideShadowDriver.MiddleTally(leaf, 5),
            "the middle's different Swift method must keep Swift's implementation");
        AssertEqual("middle-Level", OverrideShadowDriver.MiddleLevel(leaf),
            "the middle's different Swift property must keep Swift's implementation");
        // C# hides the root's member behind the leaf's `new` one, so a call typed as the root does
        // not reach the override of the hiding member: it runs the leaf's Swift implementation.
        AssertEqual(105, ((OverrideShadowRoot)leaf).Tally(5),
            "a C# call typed as the root must run the leaf's Swift implementation");
        AssertEqual(0, leaf.TallyCalls, "no call here may reach the override");
    }

    public void TestOverrideOfAMemberSharingTheRootsCSharpName_IsReachedFromSwift_AndTheRootsIsNot()
    {
        using var middle = new ShadowMiddleOverride();

        AssertEqual("csharp-Tally:middle-Tally:5", OverrideShadowDriver.MiddleTally(middle, 5),
            "Swift's call of the middle's method must reach its override, and its base the middle's Swift implementation");
        AssertEqual("csharp-Level:middle-Level", OverrideShadowDriver.MiddleLevel(middle),
            "Swift's read of the middle's property must reach its override");
        AssertEqual(6, OverrideShadowDriver.TallyAsRoot(middle, 5),
            "the root's method, which the middle's C# override does not override, must keep Swift's implementation");
        AssertEqual(1, OverrideShadowDriver.LevelAsRoot(middle),
            "the root's property must keep Swift's implementation");
        AssertEqual("csharp-Tally:middle-Tally:5", middle.Tally(5), "a C# call must reach the override");
    }

    public void TestOverrideOfTheRootOfAShadowedChain_IsReachedFromSwift()
    {
        using var root = new ShadowRootOverride();

        AssertEqual(1006, OverrideShadowDriver.TallyAsRoot(root, 5), "Swift's call must reach the root's override");
        AssertEqual(1001, OverrideShadowDriver.LevelAsRoot(root), "Swift's read must reach the root's property override");
    }

    // ==================== String, Optionals and default arguments ====================

    /// <summary>
    /// Overrides every text and optional hook, each through its base call, and reaches the bridge
    /// through each kind of constructor the class declares.
    /// </summary>
    private sealed class TextLabeler : OverrideLabeler
    {
        public TextLabeler() : base("cs") { }

        /// <summary>The constructor that leaves the suffix to Swift's default.</summary>
        public TextLabeler(int code) : base(code) { }

        public TextLabeler(int? code, string? note) : base(code, note) { }

        /// <summary>The convenience initializer.</summary>
        public TextLabeler(string text, int times) : base(text, times) { }

        /// <summary>The constructor that keeps an optional and leaves a default to Swift.</summary>
        public TextLabeler(long? tag) : base(tag) { }

        /// <summary>The convenience constructor that keeps an optional and leaves a default to Swift.</summary>
        public TextLabeler(string? note, bool loud) : base(note, loud) { }

        public string Log { get; private set; } = "";

        public OverrideLabeler? Spare { get; set; }

        public override string Decorate(string text)
        {
            Log += "D";
            return "[" + base.Decorate(text) + "]";
        }

        public override string Title
        {
            get => "<" + base.Title + ">";
            set => base.Title = value.ToUpperInvariant();
        }

        public override string? Subtitle
        {
            get => base.Subtitle is { } s ? "sub:" + s : null;
            set => base.Subtitle = value is null ? null : value + "!";
        }

        public override int? Badge
        {
            get => base.Badge is { } b ? b * 10 : null;
            set => base.Badge = value is { } v ? v + 1 : null;
        }

        public override string? Name(int? code)
        {
            Log += "N";
            return code switch
            {
                null => "cs-none",
                0 => null,
                -1 => base.Name(null),
                _ => "cs:" + base.Name(code),
            };
        }

        public override int? Length(string? text)
        {
            Log += "L";
            return text switch
            {
                null => -1,
                "" => null,
                "nil" => base.Length(null),
                _ => base.Length(text) * 100,
            };
        }

        public override OverrideLabeler? Partner(OverrideLabeler? other)
        {
            Log += "P";
            return other is null ? Spare : base.Partner(other);
        }

        public override int Inspect(OverrideLabeler? other)
        {
            Log += "I";
            return other is null ? 100 + base.Inspect(null) : 10 * base.Inspect(other);
        }

        public override void Mark(int? code)
        {
            Log += "M";
            base.Mark(code is { } c ? c + 1 : null);
        }
    }

    /// <summary>Returns text of its own, never calling Swift.</summary>
    private sealed class EchoLabeler : OverrideLabeler
    {
        public EchoLabeler() : base("echo") { }

        public override string Decorate(string text) => text.Length == 0 ? "" : "→" + text + "←";
    }

    /// <summary>Overrides the hooks that have default arguments.</summary>
    private sealed class DefaultsLabeler : OverrideLabeler
    {
        public DefaultsLabeler() { }

        public string Log { get; private set; } = "";

        public override string Configure(string title, bool animated = true)
        {
            Log += "C";
            return "cs:" + base.Configure(title, animated);
        }

        public override string Stamp(string text, string suffix)
        {
            Log += "S";
            return "cs:" + base.Stamp(text, suffix);
        }
    }

    /// <summary>Overrides a bound subclass's override of a defaulted hook.</summary>
    private sealed class ChildStampLabeler : OverrideLabelerChild
    {
        public ChildStampLabeler() : base("kid") { }

        public ChildStampLabeler(int code) : base(code) { }

        public override string Stamp(string text, string suffix) => "cs:" + base.Stamp(text, suffix);
    }

    public void TestStringHook_ReachesTheOverride_AndItsBaseReachesSwift()
    {
        using var labeler = new TextLabeler();

        AssertEqual("[cs<héllo ✓ 日本>]", labeler.RunDecorate("héllo ✓ 日本"),
            "Swift's call with a String must reach the C# override, and its base call Swift's implementation");
        AssertEqual("D", labeler.Log, "the override must be reached exactly once");
        AssertEqual("D", labeler.SwiftTrace, "Swift's implementation must run exactly once");
        AssertEqual("[cs<>]", labeler.RunDecorate(""), "an empty String must cross both ways");
        AssertEqual("[cs<x>]", labeler.Decorate("x"), "a C# call must reach the override");

        using var plain = new OverrideLabeler("p");
        AssertEqual("p<x>", plain.RunDecorate("x"), "an instance of the bound class must run Swift's implementation");
    }

    public void TestStringResult_OfTheOverrideReachesSwift()
    {
        using var labeler = new EchoLabeler();

        AssertEqual("→日本←", labeler.RunDecorate("日本"), "Swift must receive the override's non-ASCII String");
        AssertEqual("", labeler.RunDecorate(""), "Swift must receive the override's empty String");
        AssertEqual("", labeler.SwiftTrace, "Swift's implementation must not run");
    }

    public void TestStringProperty_ReachesBothAccessorsFromSwift()
    {
        using var labeler = new TextLabeler();

        labeler.AppendTitle("é");
        AssertEqual("<<UNTITLED>É>", labeler.ReadTitle(),
            "Swift's read and write of a String property must reach the C# accessors, and theirs Swift's storage");
    }

    public void TestOptionalProperties_CarryNilBothWays()
    {
        using var labeler = new TextLabeler();

        AssertEqual(null, labeler.ReadSubtitle(), "a nil the override's getter returns must reach Swift");
        labeler.WriteSubtitle("a");
        AssertEqual("sub:a!", labeler.ReadSubtitle(), "Swift's write and read of a String? property must reach the C# accessors");
        labeler.WriteSubtitle(null);
        AssertEqual(null, labeler.ReadSubtitle(), "Swift's nil must reach the override's setter");

        AssertEqual(null, labeler.ReadBadge(), "a nil scalar the override's getter returns must reach Swift");
        labeler.WriteBadge(4);
        AssertEqual(50, labeler.ReadBadge(), "Swift's write and read of an Int32? property must reach the C# accessors");
        labeler.WriteBadge(null);
        AssertEqual(null, labeler.ReadBadge(), "Swift's nil scalar must reach the override's setter");
    }

    public void TestOptionalHooks_CarryNilBothWays()
    {
        using var labeler = new TextLabeler();

        AssertEqual("cs-none", labeler.RunName(null), "Swift's nil argument must reach the override as null");
        AssertEqual(null, labeler.RunName(0), "the override's null result must reach Swift as nil");
        AssertEqual("cs:code-7", labeler.RunName(7), "an Int32? and a String? must cross both ways");
        AssertEqual(null, labeler.RunName(-1), "the override's base call must pass nil to Swift and return its nil");

        AssertEqual(-1, labeler.RunLength(null), "Swift's nil String must reach the override as null");
        AssertEqual(null, labeler.RunLength(""), "the override's null scalar must reach Swift as nil");
        AssertEqual(600, labeler.RunLength("héllo"), "a String? and an Int32? must cross both ways");
        AssertEqual(null, labeler.RunLength("nil"), "the override's base call must pass nil to Swift and return its nil");

        AssertEqual("NNNNLLLL", labeler.Log, "each call must reach the override exactly once");
        AssertEqual("NNLL", labeler.SwiftTrace, "each base call must run Swift's implementation exactly once");
    }

    public void TestOptionalClassHook_CarriesInstancesAndNil()
    {
        var live = OverrideLabeler.Live;
        using (var labeler = new TextLabeler())
        using (var other = new OverrideLabeler("other"))
        {
            AssertEqual(null, labeler.RunPartner(null), "the override's null instance must reach Swift as nil");

            using (var returned = labeler.RunPartner(other))
                AssertEqual("other", returned?.Prefix, "the override's base call must pass and return the instance");

            labeler.Spare = new OverrideLabeler("spare");
            using (var spare = labeler.RunPartner(null))
                AssertEqual("spare", spare?.Prefix, "Swift must take the instance the override returns");
            labeler.Spare.Dispose();
            labeler.Spare = null;
            AssertEqual("PPP", labeler.Log, "each call must reach the override exactly once");
        }

        AssertTrue(WaitForLabelers(live), "every labeler must be deinitialized again");
    }

    public void TestOptionalArgumentOfAScalarOrVoidHook_ReachesTheOverride()
    {
        using var labeler = new TextLabeler();
        using var other = new OverrideLabeler("abc");

        AssertEqual(99, labeler.RunInspect(null), "Swift's nil instance must reach the override, and its base call pass nil to Swift");
        AssertEqual(30, labeler.RunInspect(other), "Swift's instance must reach the override, and its base call pass it to Swift");
        labeler.RunMark(null);
        labeler.RunMark(4);
        AssertEqual("IIMM", labeler.Log, "each call must reach the override exactly once");
        AssertEqual("IIM-M5", labeler.SwiftTrace, "each base call must pass its optional to Swift's implementation");
    }

    public void TestDefaultedHook_SwiftOmittingTheArgument_ReachesTheOverride()
    {
        using var labeler = new DefaultsLabeler();

        AssertEqual("cs:a!", labeler.RunStamp("a"), "Swift's call that leaves the suffix to its default must reach the override");
        AssertEqual("cs:a?", labeler.RunStamp("a", "?"), "Swift's call that passes the suffix must reach the override");
        AssertEqual("cs:a!", labeler.Stamp("a"), "the shorter C# overload must reach the override with Swift's default");
        AssertEqual("cs:t:true", labeler.RunConfigure("t"), "Swift's call that leaves a C#-spelled default must reach the override");
        AssertEqual("cs:t:false", labeler.RunConfigure("t", false), "Swift's call that passes it must reach the override");
        AssertEqual("cs:t:true", labeler.Configure("t"), "a C# call that leaves the default must reach the override");
        AssertEqual("SSSCCC", labeler.Log, "each call must reach the override exactly once");
        AssertEqual("SSSCCC", labeler.SwiftTrace, "each base call must run Swift's implementation exactly once");

        using var plain = new OverrideLabeler();
        AssertEqual("a!", plain.Stamp("a"), "the shorter overload on the bound class must run Swift's implementation");
        AssertEqual("swift<x>", plain.RunDecorate("x"), "the C#-spelled default must reach Swift's initializer");
    }

    public void TestOverrideOfABoundOverrideOfADefaultedHook_IsReachedFromSwift()
    {
        using var child = new ChildStampLabeler();

        AssertEqual("cs:child:a!", child.RunStamp("a"),
            "Swift's call that omits the default must reach the override, and its base call the bound subclass's Swift override");
        AssertEqual("cs:child:a?", child.RunStamp("a", "?"), "Swift's call that passes the suffix must reach the override");
        AssertEqual("cs:child:a!", child.Stamp("a"), "the shorter C# overload inherited from the superclass must reach the override");

        using var coded = new ChildStampLabeler(4);
        AssertEqual("code4!", coded.Prefix, "the constructor that leaves the suffix to Swift must build the subclass's instance");
        AssertEqual("cs:child:a!", coded.RunStamp("a"), "that instance must reach the override");
    }

    public void TestDefaultedAndOptionalInitializers_BuildTheBridge()
    {
        using (var coded = new TextLabeler(5))
        {
            AssertEqual("code5!", coded.Prefix, "the constructor that leaves the suffix to Swift must use Swift's default");
            AssertEqual("[code5!<x>]", coded.RunDecorate("x"), "an instance it builds must reach the override");
        }

        using (var noted = new TextLabeler(null, "n"))
        {
            AssertEqual("nil/n", noted.Prefix, "an optional initializer argument must cross as nil and as a value");
            AssertEqual("[nil/n<x>]", noted.RunDecorate("x"), "an instance it builds must reach the override");
        }

        using (var repeated = new TextLabeler("ab", 3))
        {
            AssertEqual("ababab", repeated.Prefix, "the convenience initializer must run");
            AssertEqual("[ababab<x>]", repeated.RunDecorate("x"), "an instance it builds must reach the override");
        }

        using (var tagged = new TextLabeler(7L))
        {
            AssertEqual("7x2", tagged.Prefix, "the constructor that keeps an optional must pass it and leave the default to Swift");
            AssertEqual("[7x2<x>]", tagged.RunDecorate("x"), "an instance it builds must reach the override");
        }

        using (var untagged = new TextLabeler((long?)null))
            AssertEqual("[nilx2<x>]", untagged.RunDecorate("x"), "a nil it keeps must reach Swift and the instance the override");

        using (var noted = new TextLabeler("é", true))
        {
            AssertEqual("ÉÉ", noted.Prefix, "the shorter convenience constructor must pass its optional and leave the default to Swift");
            AssertEqual("[ÉÉ<x>]", noted.RunDecorate("x"), "an instance it builds must reach the override");
        }

        using (var unnoted = new TextLabeler(null, false))
            AssertEqual("[nilnil<x>]", unnoted.RunDecorate("x"), "a nil String it keeps must reach Swift and the instance the override");

        using (var defaults = new DefaultsLabeler())
            AssertEqual("cs:x!", defaults.RunStamp("x"), "the constructor taking the C#-spelled default must build the bridge");
    }

    private static bool WaitForLabelers(int expected)
    {
        for (var i = 0; i < 10 && OverrideLabeler.Live != expected; i++)
            ForceCollection();
        return OverrideLabeler.Live == expected;
    }

    private static void OnThread(Action action)
    {
        var thread = new Thread(() => action());
        thread.Start();
        thread.Join();
    }

    private static bool WaitForGauges(int expected)
    {
        for (var i = 0; i < 10 && OverrideGauge.Live != expected; i++)
            ForceCollection();
        return OverrideGauge.Live == expected;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool CollectUntilDead(WeakReference weak)
    {
        for (var i = 0; i < 10 && weak.IsAlive; i++)
            ForceCollection();
        return !weak.IsAlive;
    }

    private static void ForceCollection()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
