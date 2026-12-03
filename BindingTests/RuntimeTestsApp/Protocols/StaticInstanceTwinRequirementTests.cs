// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using SwiftBindingsTestLib.SwiftInterop;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Protocols that declare one identifier twice, as a static and as an instance requirement
/// (<c>static var mode</c> beside <c>var mode</c>). A C# type has one member namespace, so the
/// instance requirement keeps <c>Mode</c> and the static one projects as <c>StaticMode</c> on the
/// interface, the proxy and every conformer. Before that, the proxy declared <c>Mode</c> twice and
/// the whole module failed to compile. A same-signature static METHOD requirement yields to its
/// instance twin and is withheld from the interface.
/// </summary>
public class StaticInstanceTwinRequirementTests : TestBase
{
    public StaticInstanceTwinRequirementTests(TestResults results) : base(results) { }

    public void TestProxyReachesTheInstanceRequirements()
    {
        var twin = TestLibFunctions.MakeTwinStaticSide(3, 4);
        using var owner = twin as IDisposable;

        AssertTrue(twin is StaticInstanceTwinRequirementProxy, "a Swift-vended existential arrives as the proxy");
        AssertEqual(3, twin.Mode, "instance `mode` through the proxy");
        AssertEqual(4, twin.Weight, "instance `weight` through the proxy");
        // The extension default reads the conformer's STATIC `tag` back through `Self.tag`, so this
        // value proves the two sides stayed apart all the way down.
        AssertEqual("instance:static-side", twin.Tag, "instance `tag` (extension default) through the proxy");
    }

    public void TestProxyReachesAConformersOwnInstanceTwin()
    {
        var twin = TestLibFunctions.MakeTwinBothSides(5, 6);
        using var owner = twin as IDisposable;

        AssertEqual(5, twin.Mode, "instance `mode` through the proxy");
        AssertEqual("own:both-sides", twin.Tag, "the conformer's own instance `tag` through the proxy");
        AssertEqual(6, twin.Weight, "instance `weight` through the proxy");
    }

    public void TestSwiftSeesBothSidesOfTheVendedValue()
    {
        var staticSide = TestLibFunctions.MakeTwinStaticSide(3, 4);
        using var staticSideOwner = staticSide as IDisposable;
        var bothSides = TestLibFunctions.MakeTwinBothSides(5, 6);
        using var bothSidesOwner = bothSides as IDisposable;

        // type.mode / value.mode / type.tag / value.tag / value.weight, read by Swift through the
        // existential the proxy hands back.
        AssertEqual("11/3/static-side/instance:static-side/4", TestLibFunctions.TwinRequirementSummary(staticSide),
            "both sides of every requirement through the static-side conformer");
        AssertEqual("21/5/both-sides/own:both-sides/6", TestLibFunctions.TwinRequirementSummary(bothSides),
            "both sides of every requirement through the both-sides conformer");
    }

    public void TestConformerStaticsTakeTheRequirementsName()
    {
        AssertEqual(11, TwinStaticSideConformer.StaticMode, "static `mode` on the static-side conformer");
        AssertEqual("static-side", TwinStaticSideConformer.StaticTag, "static `tag` on the static-side conformer");
        AssertEqual(21, TwinBothSidesConformer.StaticMode, "static `mode` on the both-sides conformer");
        AssertEqual("both-sides", TwinBothSidesConformer.StaticTag, "static `tag` on the both-sides conformer");
    }

    public void TestConformersKeepTheirConformanceAndInstanceMembers()
    {
        using var staticSide = new TwinStaticSideConformer(7, 8);
        using var bothSides = new TwinBothSidesConformer(9, 10);

        // A conformer's static left under `Mode` could not implement the instance requirement
        // (CS0736) and the conformance would have been withdrawn.
        IStaticInstanceTwinRequirement asStaticSide = staticSide;
        IStaticInstanceTwinRequirement asBothSides = bothSides;
        AssertEqual(7, asStaticSide.Mode, "static-side conformer's instance `mode` via the interface");
        AssertEqual(8, asStaticSide.Weight, "static-side conformer's instance `weight` via the interface");
        AssertEqual(9, asBothSides.Mode, "both-sides conformer's instance `mode` via the interface");
        AssertEqual("own:both-sides", asBothSides.Tag, "both-sides conformer's instance `tag` via the interface");
        AssertEqual("11/7/static-side/instance:static-side/8", TestLibFunctions.TwinRequirementSummary(staticSide),
            "the C# conformer value round-trips into Swift with both sides intact");
    }

    public void TestManagedImplementationDispatchesTheInstanceRequirements()
    {
        // A C# implementation supplies the instance side (including `tag`, whose Swift extension
        // default cannot run for it); the static side keeps its throwing interface default, which no
        // instance call reaches.
        AssertEqual(1204, TestLibFunctions.TwinInstanceModeWeight(new ManagedTwin()),
            "Swift dispatched the instance `mode` and `weight` into C#");
    }

    public void TestInstanceFirstOrderProjectsTheSameWay()
    {
        var twin = TestLibFunctions.MakeInstanceFirstTwin(4);
        using var owner = twin as IDisposable;

        AssertEqual(4, twin.Level, "instance `level` through the proxy");
        AssertEqual(12, twin.Scaled(3), "instance `scaled(by:)` through the proxy");
        AssertEqual(5, InstanceFirstTwinConformer.StaticLevel, "static `level` on the conformer");
        // type.level / value.level / type.scaled / value.scaled
        AssertEqual("5/4/16/12", TestLibFunctions.InstanceFirstTwinSummary(twin, 3),
            "Swift reads both sides of each pair through the existential");
    }

    public void TestStaticFirstMethodPairKeepsTheInstanceRequirement()
    {
        var twin = TestLibFunctions.MakeStaticFirstMethodTwin(7);
        using var owner = twin as IDisposable;

        AssertEqual(8, twin.Describe(1), "the instance `describe(_:)` is the interface member, through the proxy");
        AssertEqual("1001/8", TestLibFunctions.StaticFirstMethodTwinSummary(twin, 1),
            "Swift still dispatches both sides; the static one is only withheld from C#");
    }

    public void TestRefinementProxyForwardsTheParentsTwins()
    {
        var twin = TestLibFunctions.MakeTwinRefinement(2, 3, 4);
        using var owner = twin as IDisposable;

        AssertEqual(2, twin.Mode, "inherited instance `mode` through the child proxy");
        AssertEqual("instance:refined", twin.Tag, "inherited instance `tag` through the child proxy");
        AssertEqual(3, twin.Weight, "inherited instance `weight` through the child proxy");
        AssertEqual(4, twin.Extra, "the refinement's own requirement");
        IStaticInstanceTwinRequirement asParent = twin;
        AssertEqual(2, asParent.Mode, "instance `mode` through the parent interface of the child proxy");
    }

    public void TestCompositionProxyForwardsTheTwins()
    {
        var twin = TestLibFunctions.MakeTwinComposition(5, 6, 7);
        using var owner = twin as IDisposable;

        IStaticInstanceTwinRequirement asTwin = twin;
        ITwinCompositionPartner asPartner = twin;
        AssertEqual(5, asTwin.Mode, "instance `mode` through the composition proxy");
        AssertEqual("instance:refined", asTwin.Tag, "instance `tag` through the composition proxy");
        AssertEqual(6, asTwin.Weight, "instance `weight` through the composition proxy");
        AssertEqual(14, asPartner.Partner, "the other member's requirement through the composition proxy");
    }

    public void TestRefinementOfAStaticFirstMethodPairForwardsTheInstanceMethod()
    {
        var twin = TestLibFunctions.MakeStaticFirstMethodTwinRefinement(9);
        using var owner = twin as IDisposable;

        AssertEqual(10, twin.Describe(1), "inherited instance `describe(_:)` through the child proxy");
        AssertEqual(90, twin.GetBonus(), "the refinement's own requirement");
    }

    private sealed class ManagedTwin : IStaticInstanceTwinRequirement
    {
        public int Mode => 12;
        public string Tag => "managed";
        public int Weight => 4;
    }
}
