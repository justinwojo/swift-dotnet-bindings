// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Constrained extensions pinned to a standard-library type (<c>extension PrimitivePinBox where
/// T == Int</c>). The C# type closes over a keyword type (<c>PrimitivePinBox&lt;nint&gt;</c>), which
/// compiles whenever the parent's C# declaration leaves its parameter unconstrained, so the instance
/// members bind as extension methods on it. Every member computes a value from the box's own
/// <c>raw</c>, so a call that reaches the wrong specialization or a stale receiver fails.
/// </summary>
public class PrimitivePinnedExtensionTests : TestBase
{
    public PrimitivePinnedExtensionTests(TestResults results) : base(results) { }

    public void TestIntPinnedInstanceMembersReachSwift()
    {
        using var box = TestLibFunctions.MakeIntPrimitivePinBox(7);
        AssertEqual((nint)21, box.GetTripled(), "tripled reads raw * 3 on PrimitivePinBox<Int>");
        AssertEqual((nint)28, box.GetQuadrupled(), "quadrupled() returns raw * 4");
        AssertEqual((nint)0, box.ResetCount(), "resetCount() returns raw - raw (a verb keeps its name)");
        AssertEqual((nint)1, SwiftBindingsTestLib_DPrimitivePinBox_Swift_DIntExtensions.GetUnitStride(),
            "the static unitStride() still binds");
    }

    /// <summary>
    /// Control: <c>T == String</c> closes the parent over the runtime's <c>SwiftString</c> wrapper
    /// (<c>PrimitivePinBox&lt;SwiftString&gt;</c>), not a keyword type, so its instance members bound
    /// before this change too and keep binding alongside the keyword-pinned ones.
    /// </summary>
    public void TestStringPinnedInstanceMembersReachSwift()
    {
        using var box = TestLibFunctions.MakeStringPrimitivePinBox(4);
        AssertEqual("string box 4", box.GetCaption(), "caption reads the String specialization");
        AssertEqual("headline 4", box.GetHeadline(), "headline() reads the String specialization");
    }

    /// <summary>
    /// A constrained-extension method takes the name the shared method-naming rule gives it; the
    /// name it had before stays as an obsolete forwarder to the same member. An instance member of
    /// the keyword pin binds for the first time, so it has no former name to keep.
    /// </summary>
    public void TestFormerMethodNamesForwardToTheRenamedMembers()
    {
        using var stringBox = TestLibFunctions.MakeStringPrimitivePinBox(6);
        AssertTrue(typeof(SwiftBindingsTestLib_DPrimitivePinBox_Swift_DIntExtensions)
                .GetMethod("Quadrupled", BindingFlags.Public | BindingFlags.Static) == null,
            "quadrupled() on PrimitivePinBox<nint> binds only as GetQuadrupled");
#pragma warning disable CS0618 // the renamed member's forwarder is what this asserts
        AssertEqual((nint)1, SwiftBindingsTestLib_DPrimitivePinBox_Swift_DIntExtensions.UnitStride(),
            "UnitStride forwards to GetUnitStride");
        AssertEqual("headline 6", stringBox.Headline(), "Headline forwards to GetHeadline");
#pragma warning restore CS0618
    }

    /// <summary>
    /// <c>T: Equatable</c> constrains the parameter only through a witness table the binding finds by
    /// descriptor, so the C# parameter stays unconstrained and the pinned members bind on
    /// <c>PrimitivePinEquatableBox&lt;nint&gt;</c>.
    /// </summary>
    public void TestEquatableParentPinnedToIntBinds()
    {
        using var box = TestLibFunctions.MakeIntPrimitivePinEquatableBox(9);
        AssertEqual((nint)18, box.GetDoubledRaw(), "doubledRaw reads raw * 2");
        AssertEqual((nint)4, box.GetHalvedRaw(), "halvedRaw() returns raw / 2");
        AssertEqual((nint)7, SwiftBindingsTestLib_DPrimitivePinEquatableBox_Swift_DIntExtensions.GetEquatableUnit(),
            "the static equatableUnit() binds");
    }

    /// <summary>
    /// Control: <c>PrimitivePinLabeledBox&lt;T: PrimitivePinLabeled&gt;</c> keeps an interface
    /// constraint on its C# parameter that <c>nint</c> cannot satisfy, so its pinned instance members
    /// have no receiver type and stay withheld; the static, which never names the closed type, binds.
    /// </summary>
    public void TestConstrainedParentPinnedToIntWithholdsInstanceMembers()
    {
        AssertEqual((nint)11, SwiftBindingsTestLib_DPrimitivePinLabeledBox_Swift_DIntExtensions.GetLabeledUnit(),
            "the static labeledUnit() binds");
        var extensions = typeof(SwiftBindingsTestLib_DPrimitivePinLabeledBox_Swift_DIntExtensions);
        AssertTrue(extensions.GetMethod("GetLabeledRaw", BindingFlags.Public | BindingFlags.Static) == null,
            "labeledRaw has no PrimitivePinLabeledBox<nint> receiver and is withheld");
        AssertTrue(extensions.GetMethod("GetLabeledTwice", BindingFlags.Public | BindingFlags.Static) == null,
            "labeledTwice() has no PrimitivePinLabeledBox<nint> receiver and is withheld");
    }
}
