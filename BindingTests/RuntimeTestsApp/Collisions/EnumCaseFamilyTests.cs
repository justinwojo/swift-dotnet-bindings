// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Collisions;

/// <summary>
/// Enum cases sharing a base name (<c>case rect(Int)</c>, <c>case rect(width: Int)</c>,
/// <c>case rect(height: Int)</c>). Every member of such a family took the bare case name, so the
/// generated enum did not compile; each is now named from its labels, and the one unlabeled member
/// keeps the bare name. Swift's own description spells the payload labels, so each test reads it
/// back to show which Swift case a C# member built or recognised.
/// </summary>
public class EnumCaseFamilyTests : TestBase
{
    public EnumCaseFamilyTests(TestResults results) : base(results) { }

    public void TestFrozenFamilyCasesEachBuildTheirOwnSwiftCase()
    {
        using var bare = CaseFamilyFrozenRect.Rect(4);
        using var width = CaseFamilyFrozenRect.RectWidth(3);
        using var height = CaseFamilyFrozenRect.RectHeight(5);

        AssertEqual("rect(4)", bare.Summary, "Rect builds the unlabeled case");
        AssertEqual("rect(width: 3)", width.Summary, "RectWidth builds rect(width:)");
        AssertEqual("rect(height: 5)", height.Summary, "RectHeight builds rect(height:)");
        AssertEqual("none", CaseFamilyFrozenRect.None.Summary, "the payload-free case is unaffected");
    }

    public void TestFrozenFamilyCasesAreEachRecognised()
    {
        using var width = CaseFamilyFrozenRect.RectWidth(3);

        AssertEqual(CaseFamilyFrozenRect.CaseTag.RectWidth, width.Tag, "Tag names the labeled case");
        AssertTrue(width.TryGetRectWidth(out var value) && value == 3, "TryGetRectWidth reads the payload");
        AssertFalse(width.TryGetRect(out _), "TryGetRect does not match a labeled sibling");
        AssertFalse(width.TryGetRectHeight(out _), "TryGetRectHeight does not match a labeled sibling");

        using var bare = CaseFamilyFrozenRect.Rect(4);
        AssertEqual(CaseFamilyFrozenRect.CaseTag.Rect, bare.Tag, "Tag names the unlabeled case");
        AssertTrue(bare.TryGetRect(out var bareValue) && bareValue == 4, "TryGetRect reads the unlabeled payload");
    }

    public void TestFrozenFamilyCasesWithBridgedPayloadsBuildAndTag()
    {
        // No Swift pattern can read one of two same-named cases, so neither has a TryGet reader; the
        // factories and the tag still tell them apart.
        using var bare = CaseFamilyFrozenLink.Link(new Foundation.NSUrl("https://bare.example.com"));
        using var primary = CaseFamilyFrozenLink.LinkPrimary(new Foundation.NSUrl("https://primary.example.com"));

        AssertEqual("link(https://bare.example.com)", bare.Summary, "Link builds the unlabeled case");
        AssertEqual("link(primary: https://primary.example.com)", primary.Summary, "LinkPrimary builds link(primary:)");
        AssertEqual(CaseFamilyFrozenLink.CaseTag.Link, bare.Tag, "Tag names the unlabeled case");
        AssertEqual(CaseFamilyFrozenLink.CaseTag.LinkPrimary, primary.Tag, "Tag names the labeled case");
    }

    public void TestResilientFamilyCasesWithDistinctSymbolsBothBind()
    {
        using var level = CaseFamilySetting.ToneLevel(3);
        using var gain = CaseFamilySetting.ToneGain(1.5);

        AssertEqual("tone(level: 3)", level.Summary, "ToneLevel builds tone(level:)");
        AssertEqual("tone(gain: 1.5)", gain.Summary, "ToneGain builds tone(gain:)");
        AssertEqual(CaseFamilySetting.CaseTag.ToneLevel, level.Tag, "Tag recognises tone(level:)");
        AssertEqual(CaseFamilySetting.CaseTag.ToneGain, gain.Tag, "Tag recognises tone(gain:)");
        AssertTrue(gain.TryGetToneGain(out var value) && value == 1.5, "TryGetToneGain reads the payload");
        AssertFalse(gain.TryGetToneLevel(out _), "TryGetToneLevel does not match tone(gain:)");
    }

    public void TestResilientFamilyCasesSharingASymbolReadAsUnknown()
    {
        // circle(radius:) and circle(diameter:) share one case symbol, so the binding names neither;
        // a value of one, built inside the library, reads as a case the binding does not know.
        using var circle = TestLibFunctions.MakeCaseFamilyCircle(2);

        AssertEqual("circle(radius: 2.0)", circle.Summary, "the library built circle(radius:)");
        AssertEqual(SwiftEnumCaseMap.UnknownCase, (uint)circle.Tag, "Tag reads the unnamed case as unknown");
        AssertFalse(circle.TryGetToneLevel(out _), "no named reader matches it");
        AssertFalse(circle.TryGetToneGain(out _), "no named reader matches it");
    }
}
