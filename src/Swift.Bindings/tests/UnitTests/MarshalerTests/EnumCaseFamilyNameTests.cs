// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Enum cases that share a Swift base name (<c>case circle(radius: Double)</c> beside
/// <c>case circle(diameter: Double)</c>). A name-keyed case map gave every member of such a family
/// the same C# name, so the enum emitted duplicate members and the module was refused.
/// </summary>
public class EnumCaseFamilyNameTests
{
    private static EnumCaseDecl Case(string name, params (string? Label, string Type)[] payload)
    {
        var c = new EnumCaseDecl { Name = name, MangledName = $"$s_{name}_{payload.Length}", ParentDecl = null, ModuleDecl = null };
        foreach (var (label, type) in payload)
            c.AssociatedValues.Add(new NamedTypeSpec(type) { TypeLabel = label });
        return c;
    }

    private static Dictionary<string, string> Names(params EnumCaseDecl[] cases)
    {
        var map = NameProvider.ComputeCaseNameMap(cases);
        return cases.ToDictionary(c => c.FullSwiftName, c => NameProvider.GetCaseName(c, map));
    }

    [Fact]
    public void LabeledSiblings_AreNamedByTheirLabels()
    {
        var names = Names(
            Case("circle", ("radius", "Swift.Double")),
            Case("circle", ("diameter", "Swift.Double")),
            Case("square", ("side", "Swift.Double")));

        Assert.Equal("CircleRadius", names["circle(radius:)"]);
        Assert.Equal("CircleDiameter", names["circle(diameter:)"]);
        Assert.Equal("Square", names["square(side:)"]);
    }

    [Fact]
    public void EveryLabelOfAMultiValuePayloadTakesPart()
    {
        var names = Names(
            Case("move", ("x", "Swift.Int"), ("y", "Swift.Int")),
            Case("move", ("dx", "Swift.Int"), ("dy", "Swift.Int")));

        Assert.Equal("MoveXY", names["move(x:y:)"]);
        Assert.Equal("MoveDxDy", names["move(dx:dy:)"]);
    }

    [Fact]
    public void APayloadFreeMember_KeepsTheBareName()
    {
        var names = Names(Case("tone"), Case("tone", ("level", "Swift.Int")));

        Assert.Equal("Tone", names["tone"]);
        Assert.Equal("ToneLevel", names["tone(level:)"]);
    }

    [Fact]
    public void TheOneUnlabeledMember_KeepsTheBareName()
    {
        var names = Names(Case("rect", (null, "Swift.Int")), Case("rect", ("width", "Swift.Int")));

        Assert.Equal("Rect", names["rect(_:)"]);
        Assert.Equal("RectWidth", names["rect(width:)"]);
    }

    [Fact]
    public void ALabelDerivedNameTakenByALiteralCase_FallsToThePayloadTypes()
    {
        // `case circleRadius` holds `CircleRadius` under its own name, so the labeled family member
        // cannot take it; it is named by its payload types instead, never by a number.
        var names = Names(
            Case("circleRadius"),
            Case("circle", ("radius", "Swift.Double")),
            Case("circle", ("diameter", "Swift.Double")));

        Assert.Equal("CircleRadius", names["circleRadius"]);
        Assert.Equal("CircleRadiusWithDouble", names["circle(radius:)"]);
        Assert.Equal("CircleDiameterWithDouble", names["circle(diameter:)"]);
    }

    [Fact]
    public void UnlabeledMembersOfDifferentArity_AreNamedByTheirPayloadShape()
    {
        // `pair(Int, Int)` and `pair((Int, Int))` differ only in parenthesization; Swift accepts
        // both (`pair(_:_:)`, `pair(_:)`). The flattened payload is the same, so the tuple shape
        // has to carry the difference.
        var tuple = Case("pair", (null, "Swift.Int"), (null, "Swift.Int"));
        tuple.IsSingleTuplePayload = true;
        var names = Names(Case("pair", (null, "Swift.Int"), (null, "Swift.Int")), tuple);

        Assert.Equal("PairWithIntAndInt", names["pair(_:_:)"]);
        Assert.Equal("PairWithTupleIntInt", names["pair(_:)"]);
    }

    [Theory]
    [InlineData("row", false, "IndexedWithRowAndInt", "IndexedWithIntAndRow")]
    [InlineData("row", true, "IndexedWithRowAndInt", "IndexedWithIntAndRow")]
    // A label that spells its position's type names that position by both.
    [InlineData("int", false, "IndexedWithIntIntAndInt", "IndexedWithIntAndIntInt")]
    [InlineData("int", true, "IndexedWithIntIntAndInt", "IndexedWithIntAndIntInt")]
    public void TheSameLabelInAnotherPosition_IsNamedPositionByPosition(string label, bool reversed, string labelFirstName, string labelSecondName)
    {
        // `indexed(row: Int, Int)` and `indexed(Int, row: Int)` share their labels and their types, so
        // neither rung separates them; each position is named in order, whatever the declaration order.
        var labelFirst = Case("indexed", (label, "Swift.Int"), (null, "Swift.Int"));
        var labelSecond = Case("indexed", (null, "Swift.Int"), (label, "Swift.Int"));
        var names = reversed ? Names(labelSecond, labelFirst) : Names(labelFirst, labelSecond);

        Assert.Equal(labelFirstName, names[$"indexed({label}:_:)"]);
        Assert.Equal(labelSecondName, names[$"indexed(_:{label}:)"]);
    }

    [Fact]
    public void ACaseLiterallyNamedLikeTheLastRung_KeepsItsName_AndTheFamilyFallsBackToTheCollisionPolicy()
    {
        // Accepted limitation: `indexed(int: Int, Int)` and `indexed(Int, int: Int)` are named on the
        // label-and-type rung, and a case literally called `indexedWithIntAndIntInt` holds one of those
        // spellings. No rung is left to name the family by, so the literal case keeps its own name and
        // the family member it displaces takes the ordinary case-name collision suffix.
        var labelFirst = Case("indexed", ("int", "Swift.Int"), (null, "Swift.Int"));
        var labelSecond = Case("indexed", (null, "Swift.Int"), ("int", "Swift.Int"));
        var literal = Case("indexedWithIntAndIntInt");

        var names = Names(labelFirst, labelSecond, literal);

        Assert.Equal("IndexedWithIntAndIntInt", names["indexedWithIntAndIntInt"]);
        Assert.Equal("IndexedWithIntIntAndInt", names["indexed(int:_:)"]);
        Assert.Equal(3, names.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void TheMapIsKeyedByTheCase_SoSameNamedCasesNeverShareAnEntry()
    {
        var radius = Case("circle", ("radius", "Swift.Double"));
        var diameter = Case("circle", ("diameter", "Swift.Double"));
        var map = NameProvider.ComputeCaseNameMap([radius, diameter]);

        Assert.NotNull(map);
        Assert.Equal("CircleRadius", map[radius]);
        Assert.Equal("CircleDiameter", map[diameter]);
    }

    [Fact]
    public void ACaseFamilyAddedUpstream_LeavesUnrelatedCaseNamesAlone()
    {
        var before = Names(Case("square", ("side", "Swift.Double")), Case("Square"));
        var after = Names(
            Case("square", ("side", "Swift.Double")), Case("Square"),
            Case("circle", ("radius", "Swift.Double")), Case("circle", ("diameter", "Swift.Double")));

        Assert.Equal(before["square(side:)"], after["square(side:)"]);
        Assert.Equal(before["Square"], after["Square"]);
    }

    private static EnumCaseDecl Unavailable(EnumCaseDecl caseDecl)
    {
        caseDecl.Unavailability = "unavailable on iOS";
        return caseDecl;
    }

    private static EnumCaseDecl Spi(EnumCaseDecl caseDecl)
    {
        caseDecl.IsSpiProtected = true;
        return caseDecl;
    }

    // A case unavailable on the binding's platform emits no member, so it does not make a family of
    // an available case it shares a base name with: `circle(radius:)` is `Circle` with or without an
    // unavailable `circle(diameter:)` beside it, and the unavailable case takes a name of its own.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnavailableSibling_DoesNotRenameAnAvailableCase(bool spi)
    {
        var alone = Names(Case("circle", ("radius", "Swift.Double")), Case("square"));
        var hidden = Case("circle", ("diameter", "Swift.Double"));
        var beside = Names(Case("circle", ("radius", "Swift.Double")), spi ? Spi(hidden) : Unavailable(hidden), Case("square"));

        Assert.Equal("Circle", alone["circle(radius:)"]);
        Assert.Equal(alone["circle(radius:)"], beside["circle(radius:)"]);
        Assert.Equal(alone["square"], beside["square"]);
        Assert.Equal(3, beside.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    // An unavailable case spelled like an available case's label-derived name does not hold that
    // name: the family is still named by its labels, and the unavailable case steps aside.
    [Fact]
    public void AnUnavailableCaseSpelledLikeADerivedName_DoesNotPushTheFamilyToItsTypes()
    {
        var names = Names(
            Unavailable(Case("circleRadius")),
            Case("circle", ("radius", "Swift.Double")),
            Case("circle", ("diameter", "Swift.Double")));

        Assert.Equal("CircleRadius", names["circle(radius:)"]);
        Assert.Equal("CircleDiameter", names["circle(diameter:)"]);
        Assert.NotEqual("CircleRadius", names["circleRadius"]);
    }

    // An @_spi case still emits its factory, so an unavailable case renames it no more than it
    // renames a public one: the SPI family keeps its label-derived names, and the unavailable case,
    // named last, steps aside.
    [Fact]
    public void AnUnavailableCase_DoesNotRenameAnSpiCase()
    {
        var names = Names(
            Unavailable(Case("circleRadius")),
            Spi(Case("circle", ("radius", "Swift.Double"))),
            Spi(Case("circle", ("diameter", "Swift.Double"))),
            Case("square"));

        Assert.Equal("CircleRadius", names["circle(radius:)"]);
        Assert.Equal("CircleDiameter", names["circle(diameter:)"]);
        Assert.NotEqual("CircleRadius", names["circleRadius"]);
    }

    // An unavailable case declared ahead of an available one with the same C# spelling does not take
    // it first: `Mode` stays the available case's name.
    [Fact]
    public void AnUnavailableCaseDeclaredFirst_LeavesTheSharedSpellingToTheAvailableCase()
    {
        var names = Names(Unavailable(Case("mode")), Case("Mode"));

        Assert.Equal("Mode", names["Mode"]);
        Assert.NotEqual("Mode", names["mode"]);
    }

    [Theory]
    [InlineData("circle(radius:)")]
    [InlineData("pair(_:_:)")]
    public void FullSwiftName_SpellsTheLabels(string expected)
    {
        var c = expected.StartsWith("circle", StringComparison.Ordinal)
            ? Case("circle", ("radius", "Swift.Double"))
            : Case("pair", (null, "Swift.Int"), (null, "Swift.Int"));
        Assert.Equal(expected, c.FullSwiftName);
    }
}
