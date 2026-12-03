// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Foundation;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

#pragma warning disable SB0001 // CallConvSwift P/Invoke warning

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Protocol-extension members bound onto concrete conformers: static members reached through the
/// conformer's type, members of a <c>where Self == X</c> extension on X, settable extension
/// properties (getter and setter, with the struct receiver written back), and members spelled with
/// an associated type that the conformer's witness pins. Every expected value derives from the
/// receiver or the conformer's own requirement, so each round trip proves which conformer the call
/// reached.
/// </summary>
public class ProtocolExtensionConformerShapeTests : TestBase
{
    public ProtocolExtensionConformerShapeTests(TestResults results) : base(results) { }

    // ─── Static members ──────────────────────────────────────────────

    public void TestStaticMethodReadsEachConformersRequirement()
    {
        AssertEqual(30, PextScaledClass.Scaled(3), "class conformer: baseValue 10 × 3");
        AssertEqual(60, PextScaledStruct.Scaled(3), "struct conformer: baseValue 20 × 3");
    }

    public void TestStaticPropertyReadsEachConformersRequirement()
    {
        AssertEqual(20, PextScaledClass.GetDoubledBase(), "class conformer: baseValue 10 × 2");
        AssertEqual(40, PextScaledStruct.GetDoubledBase(), "struct conformer: baseValue 20 × 2");
    }

    public void TestStaticFactoryReturnsTheClassConformer()
    {
        using var made = PextScaledClass.Make(1);
        AssertEqual(11, made.Tag, "class factory: tag 1 + baseValue 10");
    }

    public void TestStaticFactoryReturnsTheStructConformer()
    {
        using var made = PextScaledStruct.Make(1);
        AssertEqual(21, made.Tag, "struct factory: tag 1 + baseValue 20");
        using var again = PextScaledStruct.Make(-5);
        AssertEqual(15, again.Tag, "a second struct result is its own value");
        AssertEqual(21, made.Tag, "the first struct result is unchanged");
    }

    public void TestStaticAndInstanceMembersTakingAnArray()
    {
        AssertEqual(60, PextScaledClass.ScaledTotal(new[] { 1, 2, 3 }), "class conformer: (1+2+3) × baseValue 10");
        AssertEqual(120, PextScaledStruct.ScaledTotal(new[] { 1, 2, 3 }), "struct conformer: (1+2+3) × baseValue 20");
        using var cls = new PextScaledClass(100);
        AssertEqual(106, cls.TaggedTotal(new[] { 1, 2, 3 }), "class receiver: tag 100 + 1+2+3");
        using var str = new PextScaledStruct(200);
        AssertEqual(204, str.TaggedTotal(new[] { 4 }), "struct receiver: tag 200 + 4");
    }

    public void TestStaticAndInstanceMembersReturningAGeometryValue()
    {
        var classCorner = PextScaledClass.GetCorner();
        AssertApproxEqual(10.0, (double)classCorner.X, message: "class conformer corner x");
        AssertApproxEqual(20.0, (double)classCorner.Y, message: "class conformer corner y");
        var structCorner = PextScaledStruct.GetCorner();
        AssertApproxEqual(20.0, (double)structCorner.X, message: "struct conformer corner x");
        AssertApproxEqual(40.0, (double)structCorner.Y, message: "struct conformer corner y");
        using var cls = new PextScaledClass(3);
        var offset = cls.OffsetCorner(0.5);
        AssertApproxEqual(3.5, (double)offset.X, message: "class receiver offset x");
        AssertApproxEqual(-3.0, (double)offset.Y, message: "class receiver offset y");
        using var str = new PextScaledStruct(4);
        var structOffset = str.OffsetCorner(1.0);
        AssertApproxEqual(5.0, (double)structOffset.X, message: "struct receiver offset x");
        AssertApproxEqual(-4.0, (double)structOffset.Y, message: "struct receiver offset y");
    }

    public void TestStaticMemberTakingAnArrayOfAnObjCBridgedElement()
    {
        var links = new[] { NSUrl.FromString("https://ab.com")!, NSUrl.FromString("https://xyz.org")! };
        AssertEqual(130, PextScaledClass.HostLetters(links), "class conformer: (6 + 7) host letters × baseValue 10");
        AssertEqual(260, PextScaledStruct.HostLetters(links), "struct conformer: (6 + 7) host letters × baseValue 20");
    }

    // ─── `where Self == X` extensions ────────────────────────────────

    public void TestSelfSameTypePresetOfTheClassConformer()
    {
        using var bold = PextBoldStyle.GetBold();
        AssertEqual(700, bold.Weight, "class preset");
        using var offset = PextBoldStyle.Bold(5);
        AssertEqual(705, offset.Weight, "parameterised class preset");
    }

    public void TestSelfSameTypeInstanceMemberOfTheClassConformer()
    {
        using var style = new PextBoldStyle(900);
        AssertEqual(9, style.GetBoldness(), "instance member of the Self == X extension");
    }

    public void TestSelfSameTypePresetOfTheStructConformer()
    {
        using var plain = PextPlainStyle.GetPlain();
        AssertEqual(400, plain.Weight, "struct preset");
    }

    public void TestSelfSameTypeStructPresetOfAStructWithAnUndispatchableRequirement()
    {
        using var reporter = _FatalTrapReporter.GetFatalError();
        AssertEqual(0, reporter.GetReportedCount(), "struct preset instance is usable");
    }

    // ─── Settable properties ─────────────────────────────────────────

    public void TestSettablePropertyOnAClassConformer()
    {
        using var holder = new PextLevelClass(3);
        AssertEqual(6, holder.GetDoubledLevel(), "getter doubles the level");
        holder.SetDoubledLevel(10);
        AssertEqual(5, holder.PextLevel, "setter halves into the level");
        AssertEqual(10, holder.GetDoubledLevel(), "getter reads the new level");
    }

    public void TestSettablePropertyOnAStructConformerWritesTheReceiverBack()
    {
        using var holder = new PextLevelStruct(3);
        AssertEqual(6, holder.GetDoubledLevel(), "getter doubles the level");
        holder.SetDoubledLevel(10);
        AssertEqual(5, holder.PextLevel, "setter's mutation reaches the C# value");
        AssertEqual(10, holder.GetDoubledLevel(), "getter reads the written-back level");
    }

    public void TestExtensionSetterBesideTheConformersReadOnlyProperty()
    {
        using var holder = new PextReadoutStruct(3);
        AssertEqual(4, holder.Readout, "the conformer's own getter: raw 3 + 1");
        holder.SetReadout(9);
        AssertEqual(90, holder.Raw, "the extension setter: 9 × 10 into raw");
        AssertEqual(91, holder.Readout, "the conformer's getter reads the new raw");
    }

    public void TestMutatingGetterAdvancesTheStructReceiver()
    {
        using var ticker = new PextTickStruct(3);
        AssertEqual(4, ticker.GetNextTick(), "first read advances 3 to 4");
        AssertEqual(5, ticker.GetNextTick(), "second read advances from the written-back 4");
        AssertEqual(5, ticker.Ticks, "the receiver keeps both advances");
        ticker.SetNextTick(10);
        AssertEqual(10, ticker.Ticks, "the setter writes the receiver back");
    }

    public void TestMutatingGetterAdvancesTheClassReceiver()
    {
        using var ticker = new PextTickClass(3);
        AssertEqual(4, ticker.GetNextTick(), "first read advances 3 to 4");
        AssertEqual(5, ticker.GetNextTick(), "second read advances to 5");
        AssertEqual(5, ticker.Ticks, "the object keeps both advances");
    }

    public void TestSettablePropertyOfAClassBoundProtocol()
    {
        using var counter = new PextCounterClass(4);
        AssertEqual(5, counter.GetCountPlusOne(), "getter adds one");
        counter.SetCountPlusOne(10);
        AssertEqual(9, counter.Count, "setter subtracts one into the count");
    }

    // ─── Associated-type references ──────────────────────────────────

    public void TestAssociatedTypeMembersOnAPrimitiveElementClassConformer()
    {
        using var empty = new PextIntBag();
        AssertEqual(5, empty.FirstOr(5), "empty bag returns the fallback");
        using var bag = new PextIntBag(3, 4);
        AssertEqual(3, bag.FirstOr(5), "non-empty bag returns its first element");
        AssertEqual(4, bag.GetLastElement(), "last element");
    }

    public void TestAssociatedTypeMembersOnAStructConformer()
    {
        using var bag = new PextDoubleBag(1.5, 2.25);
        AssertApproxEqual(1.5, bag.FirstOr(9.0), message: "first element");
        AssertApproxEqual(2.25, bag.GetLastElement(), message: "last element");
    }

    public void TestAssociatedTypeMembersWithAClassElement()
    {
        using var first = new PextNode(11);
        using var second = new PextNode(22);
        using var fallback = new PextNode(99);
        using var bag = new PextNodeBag(first, second);
        using var head = bag.FirstOr(fallback);
        AssertEqual(11, head.Id, "first element is the first node");
        using var last = bag.GetLastElement();
        AssertEqual(22, last.Id, "last element is the second node");
    }

    public void TestExtensionGetterBesideTheConformersPropertyOfAnotherType()
    {
        using var holder = new PextBadgeHolder(5);
        using var badge = holder.GetBadge();
        AssertEqual(10, badge.Id, "the extension's badge: seed 5 × 2");
        AssertEqual("badge-5", holder.Badge, "the conformer's own badge");
    }

    // ─── `where Self == X` statics of an open class, non-literal defaults ───

    /// <summary>
    /// The shorter forms of <c>preset(limit:scale:)</c> are filled in by Swift shims that must call
    /// the factory on the conformer type; inside an extension of the open class, <c>Self</c> is the
    /// dynamic subclass type and the shims failed to compile, withdrawing the members.
    /// </summary>
    public void TestSelfSameTypeStaticDefaultsOfAnOpenClassConformer()
    {
        using var preset = PresetShaper.GetPreset();
        AssertEqual(30, preset.Budget, "the parameterless preset");
        using var limited = PresetShaper.Preset(4);
        AssertEqual(40, limited.Budget, "the scale default was Swift's");
        using var both = PresetShaper.Preset(4, 2);
        AssertEqual(8, both.Budget, "both arguments reached Swift");
    }
}
