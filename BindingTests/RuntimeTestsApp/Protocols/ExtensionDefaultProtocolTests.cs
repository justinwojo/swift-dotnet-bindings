// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

#pragma warning disable SB0001 // CallConvSwift P/Invoke warning

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Tests the TipKit.Tip-like protocol pattern:
/// - Protocol with required properties (protocolReq=true)
/// - Extension default methods (protocolReq=false)
/// - Verifies MissingRequirements fix: extension defaults that fail ABI parsing
///   should not block proxy generation
/// </summary>
public class ExtensionDefaultProtocolTests : TestBase
{
    public ExtensionDefaultProtocolTests(TestResults results) : base(results) { }

    public void TestWelcomeTipCreation()
    {
        using var tip = Functions.CreateWelcomeTip();
        AssertEqual("welcome", tip.TipId, "WelcomeTip.TipId");
        AssertEqual("Welcome!", tip.TipTitle, "WelcomeTip.TipTitle");
        AssertEqual("Get started with our app.", tip.TipMessage, "WelcomeTip.TipMessage");
        AssertEqual("Welcome!", Functions.GetTipTitle(tip), "WelcomeTip title via Swift existential dispatch");
        AssertEqual("Get started with our app.", Functions.GetTipMessage(tip),
            "WelcomeTip message via Swift existential dispatch");

        // Extension properties project as synthetic getters on the conformer.
        AssertTrue(tip.GetShouldDisplayTip(), "WelcomeTip non-empty id enables display");
        AssertEqual(7, tip.GetTipPriorityScore(), "WelcomeTip score equals id length");
    }

    public void TestEmptyTipShouldNotDisplay()
    {
        using var tip = Functions.CreateEmptyTip();
        AssertFalse(tip.GetShouldDisplayTip(), "EmptyTip empty id disables display");
        AssertEqual(0, tip.GetTipPriorityScore(), "EmptyTip score equals id length");
    }

    public void TestJointActionIsReversibleTrue()
    {
        // The specialization used to emit method calls for extension-default properties.
        // These inputs prove both getters read the underlying step count.
        using (var odd = Functions.MakeJointAction(3))
        {
            AssertTrue(odd.IsReversible(), "Joint action with 3 steps is reversible");
            AssertFalse(odd.IsAdditive(), "Joint action with 3 steps is not additive");
        }

        using (var zero = Functions.MakeJointAction(0))
            AssertFalse(zero.IsReversible(), "Joint action with 0 steps is not reversible");

        using (var even = Functions.MakeJointAction(4))
        {
            AssertTrue(even.IsAdditive(), "Joint action with 4 steps is additive");
            AssertTrue(even.IsReversible(), "Joint action with 4 steps is reversible");
        }
    }
}
