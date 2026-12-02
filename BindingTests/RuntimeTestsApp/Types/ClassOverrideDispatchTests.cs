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

    /// <summary>Overrides the middle's members, whose result type the bridge does not carry.</summary>
#pragma warning disable SB1004 // Swift does not reach these overrides; the tests pin that.
    private sealed class ShadowMiddleOverride : OverrideShadowMiddle
    {
        public override string Tally(int x) => "csharp-Tally";

        public override string Level => "csharp-Level";
    }
#pragma warning restore SB1004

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

    public void TestOverrideOfAMemberTheBridgeDoesNotCarry_KeepsSwiftsImplementation()
    {
        using var middle = new ShadowMiddleOverride();

        AssertEqual("middle-Tally:5", OverrideShadowDriver.MiddleTally(middle, 5),
            "Swift's call of a member the bridge does not carry must run Swift's implementation");
        AssertEqual("middle-Level", OverrideShadowDriver.MiddleLevel(middle),
            "Swift's read of a property the bridge does not carry must run Swift's implementation");
        AssertEqual(6, OverrideShadowDriver.TallyAsRoot(middle, 5),
            "the root's method, which the middle's C# override does not override, must keep Swift's implementation");
        AssertEqual(1, OverrideShadowDriver.LevelAsRoot(middle),
            "the root's property must keep Swift's implementation");
        AssertEqual("csharp-Tally", middle.Tally(5), "a C# call must reach the override");
    }

    public void TestOverrideOfTheRootOfAShadowedChain_IsReachedFromSwift()
    {
        using var root = new ShadowRootOverride();

        AssertEqual(1006, OverrideShadowDriver.TallyAsRoot(root, 5), "Swift's call must reach the root's override");
        AssertEqual(1001, OverrideShadowDriver.LevelAsRoot(root), "Swift's read must reach the root's property override");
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
