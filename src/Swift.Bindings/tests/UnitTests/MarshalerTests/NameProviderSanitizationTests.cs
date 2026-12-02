// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for identifier sanitization: backtick stripping, emoji/non-ASCII character handling,
/// and SanitizeIdentifierChars.
/// </summary>
public class NameProviderSanitizationTests
{
    [Theory]
    [InlineData("`subscript`", "Subscript")]
    [InlineData("🚫", "__")]
    [InlineData("no🚫Access", "No__Access")]
    [InlineData("test🚫🔶end", "Test____end")]
    public void ToPascalCase_StripsBackticksAndReplacesInvalidCodeUnits(string name, string expected)
    {
        Assert.Equal(expected, NameProvider.ToPascalCase(name));
    }

    [Fact]
    public void SanitizeIdentifierChars_PreservesLegalCharactersAndReplacesInvalidCodeUnits()
    {
        foreach (var (name, expected) in new[]
        {
            ("valid_name123", "valid_name123"),
            ("emoji🚫here", "emoji__here"),
            ("a!b@c#d", "a_b_c_d"),
            ("!123abc", "_123abc"),
            ("123abc", "123abc"),
            ("名前", "名前"),
            ("$projected", "_projected")
        })
        {
            Assert.Equal((name, expected), (name, NameProvider.SanitizeIdentifierChars(name)));
        }
    }

    private static MethodDecl MakeMethodDecl(string name, string? originalSwiftName = null) =>
        new MethodDecl
        {
            Name = name,
            OriginalSwiftName = originalSwiftName,
            MangledName = "$s_test",
            CSSignature = new List<ArgumentDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsSynthesizedAccessor = false,
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false
        };

    [Theory]
    [InlineData("_default", "default", "`default`")]
    [InlineData("_class", null, "_class")]
    [InlineData("_class", "class", "`class`")]
    [InlineData("subscript", null, "`subscript`")]
    [InlineData("_value", "value", "value")]
    public void ParserNameToSwift_UsesDeclarationProvenance(
        string name, string? originalSwiftName, string expected)
    {
        var declaration = MakeMethodDecl(name, originalSwiftName);
        Assert.Equal(expected, NameProvider.ParserNameToSwift(declaration));
    }

    [Theory]
    [InlineData("_default", "`default`")]
    [InlineData("normalName", "normalName")]
    [InlineData("subscript", "`subscript`")]
    public void ParserNameToSwift_StringFallbackAppliesKeywordHeuristic(string name, string expected)
    {
#pragma warning disable CS0618 // Exercise the fallback for accessor-derived names without provenance.
        Assert.Equal(expected, NameProvider.ParserNameToSwift(name));
#pragma warning restore CS0618
    }

    /// <summary>
    /// A method name the generator synthesizes is stored as the parser stores a declared one: a C#
    /// keyword under an underscore with its Swift name kept, backticks dropped, anything else as is.
    /// </summary>
    [Theory]
    [InlineData("lock", "_lock", "lock")]
    [InlineData("`default`", "_default", "default")]
    [InlineData("default", "_default", "default")]
    [InlineData("`repeat`", "repeat", null)]
    [InlineData("shutdown", "shutdown", null)]
    public void ToParserMethodName_MatchesTheParserSpelling(string swiftName, string expectedName, string? expectedOriginal)
    {
        var (name, original) = NameProvider.ToParserMethodName(swiftName);
        Assert.Equal(expectedName, name);
        Assert.Equal(expectedOriginal, original);
    }

    [Theory]
    [InlineData("_default")]
    [InlineData("_class")]
    public void EscapeSwiftKeyword_PreservesGenuineUnderscores(string name)
    {
        Assert.Equal(name, NameProvider.EscapeSwiftKeyword(name));
    }

    private static List<EnumCaseDecl> MakeCases(params string[] names)
        => names.Select(n => new EnumCaseDecl { Name = n, MangledName = $"$s_mangled_{n}", ParentDecl = null, ModuleDecl = null }).ToList();

    private static EnumCaseDecl Case(List<EnumCaseDecl> cases, string name) => cases.Single(c => c.Name == name);

    [Fact]
    public void ComputeCaseNameMap_EmojiSanitizedCollision_Deduplicates()
    {
        // Two different emoji both sanitize to "__" → PascalCase produces same name → collision
        // error🚫 → "error__" → "Error__", error🔶 → "error__" → "Error__"
        // The collision map should append numeric suffix to the second occurrence
        var cases = MakeCases("error\U0001F6AB", "error\U0001F536");
        var map = NameProvider.ComputeCaseNameMap(cases);
        Assert.NotNull(map);
        // First gets Error__, second gets Error__2
        var firstName = map[Case(cases, "error\U0001F6AB")];
        var secondName = map[Case(cases, "error\U0001F536")];
        Assert.NotEqual(firstName, secondName);
        Assert.Equal("Error__", firstName);
        Assert.Equal("Error__2", secondName);
    }

    [Fact]
    public void ComputeCaseNameMap_NoCaseCollisions_ReturnsNull()
    {
        var cases = MakeCases("north", "south", "east", "west");
        var map = NameProvider.ComputeCaseNameMap(cases);
        Assert.Null(map);
    }

    [Fact]
    public void ComputeCaseNameMap_CaseSensitiveCollision_AppendsNumericSuffix()
    {
        // SVG path segment pattern: M (absolute) vs m (relative)
        var cases = MakeCases("M", "m");
        var map = NameProvider.ComputeCaseNameMap(cases);
        Assert.NotNull(map);
        Assert.Equal("M", map[Case(cases, "M")]);
        Assert.Equal("M2", map[Case(cases, "m")]);
    }

    [Fact]
    public void ComputeCaseNameMap_MultipleCollisions_IncrementsSuffix()
    {
        // Three cases that all collapse to "Foo"
        var cases = MakeCases("Foo", "foo", "FOO");
        var map = NameProvider.ComputeCaseNameMap(cases);
        Assert.NotNull(map);
        Assert.Equal("Foo", map[Case(cases, "Foo")]);
        Assert.Equal("Foo2", map[Case(cases, "foo")]);
        Assert.Equal("Foo3", map[Case(cases, "FOO")]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ComputeCaseNameMap_SpiCaseDeclaredFirst_PublicCasesClaimTheirNamesFirst(bool spiFirst)
    {
        // `@_spi case AudioKind` ahead of public `case audioKind`: the public case keeps the name it
        // has without the SPI case, whatever the declaration order, and the SPI case takes the next.
        var spi = new EnumCaseDecl { Name = "AudioKind", MangledName = "$s_spi", ParentDecl = null, ModuleDecl = null, IsSpiProtected = true };
        var cases = MakeCases("audioKind", "off");
        cases.Insert(spiFirst ? 0 : cases.Count, spi);
        var map = NameProvider.ComputeCaseNameMap(cases);
        Assert.NotNull(map);
        Assert.Equal("AudioKind", map[Case(cases, "audioKind")]);
        Assert.Equal("AudioKind2", map[Case(cases, "AudioKind")]);
        Assert.Equal("Off", NameProvider.GetCaseName(Case(cases, "off"), map));
    }

    [Fact]
    public void ComputeCaseNameMap_SVGPathSegmentPattern_AllCasesUnique()
    {
        // Full SVG path segment type: uppercase (absolute) and lowercase (relative)
        var cases = MakeCases("M", "L", "C", "Q", "A", "Z", "H", "V", "S", "T",
                              "m", "l", "c", "q", "a", "h", "v", "s", "t", "e", "E");
        var map = NameProvider.ComputeCaseNameMap(cases);
        Assert.NotNull(map);

        // Verify all mapped names are unique (case-insensitive)
        var allNames = map.Values.ToList();
        var uniqueNames = new HashSet<string>(allNames, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(allNames.Count, uniqueNames.Count);

        // First occurrences keep their original PascalCase name
        Assert.Equal("M", map[Case(cases, "M")]);
        Assert.Equal("L", map[Case(cases, "L")]);
        // Lowercase variants get numeric suffixes
        Assert.Equal("M2", map[Case(cases, "m")]);
        Assert.Equal("L2", map[Case(cases, "l")]);
    }

    [Fact]
    public void GetCaseName_WithNullMap_FallsBackToToPascalCase()
    {
        var result = NameProvider.GetCaseName(MakeCases("north")[0], null);
        Assert.Equal("North", result);
    }

    [Fact]
    public void GetCaseName_WithMap_ReturnsMappedName()
    {
        var cases = MakeCases("M", "m");
        var map = NameProvider.ComputeCaseNameMap(cases);
        Assert.Equal("M", NameProvider.GetCaseName(Case(cases, "M"), map));
        Assert.Equal("M2", NameProvider.GetCaseName(Case(cases, "m"), map));
    }

    [Fact]
    public void ComputeCaseNameMap_MixedCollisionsAndNonCollisions_HandlesCorrectly()
    {
        // Only some cases collide
        var cases = MakeCases("open", "Open", "close", "reset");
        var map = NameProvider.ComputeCaseNameMap(cases);
        Assert.NotNull(map);
        Assert.Equal("Open", map[Case(cases, "open")]);
        Assert.Equal("Open2", map[Case(cases, "Open")]);
        Assert.Equal("Close", map[Case(cases, "close")]);
        Assert.Equal("Reset", map[Case(cases, "reset")]);
    }
}
