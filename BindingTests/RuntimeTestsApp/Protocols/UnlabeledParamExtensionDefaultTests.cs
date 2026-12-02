// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

#pragma warning disable SB0001 // CallConvSwift P/Invoke warning

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// A protocol requirement whose FIRST parameter is unlabeled (<c>_</c>) and which is satisfied
/// for most conformers by an unconstrained protocol-extension default. Conformers that lean on
/// the default used to lose their ENTIRE <c>: IFrameStage</c> conformance, while a sibling that
/// spelled the member out kept its own — so the surface below (existential dispatch through the
/// interface for <c>DoublingStage</c>/<c>OffsetStage</c>) only exists once the defaults index is
/// keyed the way the swiftinterface prints the requirement.
/// </summary>
public class UnlabeledParamExtensionDefaultTests : TestBase
{
    public UnlabeledParamExtensionDefaultTests(TestResults results) : base(results) { }

    // ─── The recovered conformance is real: default-relying conformers reach Swift's
    //     existential-taking free functions, which is only possible through IFrameStage. ───

    public void TestDefaultRelyingConformerFlowsThroughInterface()
    {
        using var stage = SwiftBindingsTestLib.Functions.MakeDoublingStage();
        IFrameStage asInterface = stage;
        AssertEqual("doubling", asInterface.StageIdentifier, "DoublingStage.StageIdentifier via IFrameStage");
        AssertEqual(42, asInterface.Apply(21), "DoublingStage.Apply(int) via IFrameStage");
        AssertEqual("doubling", SwiftBindingsTestLib.Functions.DescribeStage(asInterface),
            "DoublingStage identifier via Swift existential");
        AssertEqual(14, SwiftBindingsTestLib.Functions.ApplyStage(asInterface, 7),
            "DoublingStage apply via Swift existential");
    }

    public void TestSecondDefaultRelyingConformerDispatches()
    {
        // A second recovered conformer, so the recovery is not a single-type coincidence.
        using var stage = SwiftBindingsTestLib.Functions.MakeOffsetStage(5);

        AssertEqual("offset", SwiftBindingsTestLib.Functions.DescribeStage(stage), "DescribeStage(OffsetStage)");
        AssertEqual(12, SwiftBindingsTestLib.Functions.ApplyStage(stage, 7), "ApplyStage(OffsetStage, 7)");
    }

    // ─── Control: the conformer that implements the defaulted requirements explicitly keeps
    //     working, and its own members override the interface defaults. ───

    public void TestExplicitConformerOverridesInterfaceDefault()
    {
        using var stage = SwiftBindingsTestLib.Functions.MakeExplicitStage();
        using var outcome = new StageOutcome(10);
        using var context = new StageContext(3);

        IFrameStage asInterface = stage;
        using var applied = asInterface.Apply(outcome, context);
        AssertEqual(13, applied.Width, "ExplicitStage.Apply(StageOutcome, StageContext) override via IFrameStage");
        AssertEqual(7, asInterface.Measure(outcome, context), "ExplicitStage.Measure override via IFrameStage");
        AssertEqual("explicit", SwiftBindingsTestLib.Functions.DescribeStage(asInterface),
            "ExplicitStage identifier via Swift existential");
        AssertEqual(8, SwiftBindingsTestLib.Functions.ApplyStage(asInterface, 7),
            "ExplicitStage apply via Swift existential");
    }

    // ─── A default-relying conformer carries Swift's extension default as a member of its own, so
    //     the interface call reaches Swift rather than the interface's default body. ───

    public void TestDefaultRelyingConformerRunsSwiftsExtensionDefault()
    {
        using var outcome = new StageOutcome(10);
        using var context = new StageContext(3);

        using var doubling = SwiftBindingsTestLib.Functions.MakeDoublingStage();
        IFrameStage asInterface = doubling;
        using (var applied = asInterface.Apply(outcome, context))
            AssertEqual(60, applied.Width, "DoublingStage: Swift's default, apply(10) * 3, via IFrameStage");
        AssertEqual(23, asInterface.Measure(outcome, context), "DoublingStage: Swift's default, apply(10) + 3, via IFrameStage");
        AssertEqual(20, asInterface.Apply(10), "the explicit requirement still dispatches to DoublingStage's own witness");

        using var offset = SwiftBindingsTestLib.Functions.MakeOffsetStage(5);
        using (var applied = offset.Apply(outcome, context))
            AssertEqual(45, applied.Width, "OffsetStage: Swift's default, apply(10) * 3, on the concrete type");
        AssertEqual(18, offset.Measure(outcome, context), "OffsetStage: Swift's default, apply(10) + 3, on the concrete type");
    }

    // ─── A conformer with no member for the defaulted requirement lands on the interface default
    //     body, which says so plainly rather than mis-dispatching. ───

    private sealed class ManagedStage : IFrameStage
    {
        public string StageIdentifier => "managed";
        public int Apply(int value) => value;
    }

    public void TestConformerWithoutTheMemberReportsUnsupportedOnInterfaceDefault()
    {
        using var outcome = new StageOutcome(10);
        using var context = new StageContext(3);
        IFrameStage asInterface = new ManagedStage();

        AssertThrows<NotSupportedException>(() => asInterface.Apply(outcome, context),
            "the interface default of Apply(StageOutcome, StageContext) throws NotSupportedException");
        AssertThrows<NotSupportedException>(() => asInterface.Measure(outcome, context),
            "the interface default of Measure throws NotSupportedException");
    }
}
