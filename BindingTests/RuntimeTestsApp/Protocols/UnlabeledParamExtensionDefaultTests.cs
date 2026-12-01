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

    // ─── The recovered requirement's interface body is honest about what it can't do. ───

    public void TestDefaultRelyingConformerReportsUnsupportedOnInterfaceDefault()
    {
        using var stage = SwiftBindingsTestLib.Functions.MakeDoublingStage();
        using var outcome = new StageOutcome(10);
        using var context = new StageContext(3);

        IFrameStage asInterface = stage;
        // DoublingStage has no C# member for the defaulted requirement, so the call lands on the
        // interface default body. That body must say so plainly rather than mis-dispatching —
        // Swift's own default is reachable on the concrete type, not through this slot.
        var threw = false;
        try
        {
            using var _ = asInterface.Apply(outcome, context);
        }
        catch (NotSupportedException)
        {
            threw = true;
        }
        AssertTrue(threw, "DoublingStage interface default throws NotSupportedException");
    }
}
