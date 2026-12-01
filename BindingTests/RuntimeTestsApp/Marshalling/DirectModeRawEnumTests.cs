// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#if DIRECT_MODE_FIXTURE
using RuntimeTestsApp.Infrastructure;
using DirectModeFixture;
using DirectFunctions = global::DirectModeFixture.Functions;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Raw-value enums bound in direct mode, with no Swift wrapper library. The fixture's raw values are
/// not their case ordinals, so a case accessor has to build its own case rather than look one up by
/// ordinal, and <c>FromRawValue</c> has to read <c>Optional&lt;Self&gt;</c> the way the initializer
/// returns it: one byte for the frozen enum, an indirect result for the resilient one. A text raw
/// value needs a wrapper this mode does not have, so only its case accessors and Swift round trip
/// are bound. A resilient or text value built in C# is handed back to Swift, which reports what it
/// sees; the frozen enum is checked through its own initializer and tags.
/// </summary>
public class DirectModeRawEnumTests : TestBase
{
    public DirectModeRawEnumTests(TestResults results) : base(results) { }

    public void TestFrozenCaseAccessorsBuildTheirOwnCase()
    {
        AssertEqual(DirectFrozenScale.CaseTag.Half, DirectFrozenScale.Half.Tag, "Half.Tag");
        AssertEqual(DirectFrozenScale.CaseTag.Whole, DirectFrozenScale.Whole.Tag, "Whole.Tag");
        AssertEqual(DirectFrozenScale.CaseTag.Twice, DirectFrozenScale.Twice.Tag, "Twice.Tag");
    }

    public void TestFrozenFromRawValueReadsTheOneByteOptional()
    {
        using (var half = DirectFrozenScale.FromRawValue(0.5))
        {
            AssertTrue(half is not null, "FromRawValue(0.5) finds the first case");
            AssertEqual(DirectFrozenScale.CaseTag.Half, half!.Tag, "FromRawValue(0.5) is Half");
        }
        using (var twice = DirectFrozenScale.FromRawValue(2.0))
        {
            AssertTrue(twice is not null, "FromRawValue(2.0) finds a case");
            AssertEqual(DirectFrozenScale.CaseTag.Twice, twice!.Tag, "FromRawValue(2.0) is Twice");
        }
        AssertTrue(DirectFrozenScale.FromRawValue(0.75) is null, "an unknown raw value yields no case");
        AssertTrue(DirectFrozenScale.FromRawValue(0.0) is null, "an ordinal is not a raw value");
    }

    public void TestResilientCaseAccessorsBuildTheirOwnCase()
    {
        AssertEqual(DirectResilientScale.CaseTag.Quarter, DirectResilientScale.Quarter.Tag, "Quarter.Tag");
        AssertEqual(DirectResilientScale.CaseTag.Triple, DirectResilientScale.Triple.Tag, "Triple.Tag");
        AssertEqual(DirectResilientScale.CaseTag.Tenth, DirectResilientScale.Tenth.Tag, "Tenth.Tag");
        AssertApproxEqual(0.25, DirectFunctions.DirectResilientScaleValue(DirectResilientScale.Quarter), 1e-12, "Swift reads Quarter");
        AssertApproxEqual(3.0, DirectFunctions.DirectResilientScaleValue(DirectResilientScale.Triple), 1e-12, "Swift reads Triple");
        AssertApproxEqual(0.1, DirectFunctions.DirectResilientScaleValue(DirectResilientScale.Tenth), 1e-12, "Swift reads Tenth");
    }

    public void TestResilientFromRawValueReadsTheIndirectOptional()
    {
        using (var triple = DirectResilientScale.FromRawValue(3.0))
        {
            AssertTrue(triple is not null, "FromRawValue(3.0) finds a case");
            AssertEqual(DirectResilientScale.CaseTag.Triple, triple!.Tag, "FromRawValue(3.0) is Triple");
        }
        AssertTrue(DirectResilientScale.FromRawValue(1.0) is null, "an ordinal is not a raw value");

        using var made = DirectFunctions.MakeDirectResilientScaleTenth();
        AssertEqual(DirectResilientScale.CaseTag.Tenth, made.Tag, "a Swift-returned case keeps its tag");
    }

    public void TestTextCaseAccessorsNeedNoWrapper()
    {
        AssertEqual(DirectTextLabel.CaseTag.First, DirectTextLabel.First.Tag, "First.Tag");
        AssertEqual(DirectTextLabel.CaseTag.Second, DirectTextLabel.Second.Tag, "Second.Tag");
        AssertEqual(1L, (long)DirectFunctions.DirectTextLabelCode(DirectTextLabel.First), "Swift reads First");
        AssertEqual(2L, (long)DirectFunctions.DirectTextLabelCode(DirectTextLabel.Second), "Swift reads Second");

        using var made = DirectFunctions.MakeDirectTextLabelSecond();
        AssertEqual(DirectTextLabel.CaseTag.Second, made.Tag, "a Swift-returned case keeps its tag");
    }
}
#endif
