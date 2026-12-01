// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable annotations

using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for NameProvider.GetCSharpParameterName(), IsGeneratedArgName(),
/// StripCSharpKeywordPrefix(), and SanitizeForCSharp().
/// </summary>
public class NameProviderParameterTests
{
    private static ArgumentDecl MakeArg(
        string name, string swiftType = "Swift.Int", string privateName = "",
        string? originalSwiftName = null, bool unlabeledSubscriptIndex = false) => new()
    {
        Name = name,
        PrivateName = privateName,
        OriginalSwiftName = originalSwiftName,
        SwiftTypeSpec = new NamedTypeSpec(swiftType),
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = null,
        IsUnlabeledSubscriptIndex = unlabeledSubscriptIndex
    };

    [Fact]
    public void GetCSharpParameterName_UsesPrivateNameBeforeTheExternalLabelOrDerivedName()
    {
        foreach (var (external, local, expected) in new[]
        {
            ("arg0", "photo", "photo"),
            ("arg0", "class", "@class"),
            ("arg0", "3dPoint", "_3dPoint"),
            ("_for", "range", "range"),
            ("_", "count", "count"),
            ("label", "_", "label"),
            ("_", "_", "image")
        })
        {
            var argument = MakeArg(external, "UIKit.UIImage", local);
            Assert.Equal((external, local, expected), (external, local, NameProvider.GetCSharpParameterName(argument)));
        }
    }

    [Theory]
    [InlineData("_for", "@for")]
    [InlineData("_event", "@event")]
    [InlineData("_value", "value")]
    [InlineData("request", "request")]
    public void GetCSharpParameterName_NamedArgumentUsesTheExternalLabel(string name, string expected)
    {
        Assert.Equal(expected, NameProvider.GetCSharpParameterName(MakeArg(name, "TestModule.Request")));
    }

    [Fact]
    public void GetCSharpParameterName_DerivesANameFromTypeForUnnamedArguments()
    {
        foreach (var (name, type, expected) in new[]
        {
            ("_", "Swift.Int", "value"),
            ("arg0", "Swift.Int", "value"),
            ("arg1", "Swift.Int", "value1"),
            ("arg0", "Swift.String", "value"),
            ("arg0", "Swift.Bool", "flag"),
            ("arg0", "Swift.Object", "@object"),
            ("arg0", "UIKit.UIImage", "image"),
            ("arg0", "Foundation.NSURL", "url"),
            ("arg0", "TestModule.ImageRequest", "imageRequest"),
            ("arg0", "TestModule.Outer.Middle.Inner", "inner"),
            ("_", "CGFloat", "value"),
            ("_", "TimeInterval", "value")
        })
        {
            Assert.Equal((name, type, expected), (name, type, NameProvider.GetCSharpParameterName(MakeArg(name, type))));
        }
    }

    [Fact]
    public void DeduplicateParameterNamesForParameterList_MultipleUnderscore_GeneratesUniqueNames()
    {
        var parameters = new List<ArgumentDecl>
        {
            MakeArg("_", "Swift.Int"),
            MakeArg("_", "Swift.String"),
            MakeArg("_", "Swift.Int")
        };

        NameProvider.DeduplicateParameterNamesForParameterList(parameters);

        Assert.Equal("value", parameters[0].CSharpName);
        Assert.Equal("value2", parameters[1].CSharpName);
        Assert.Equal("value3", parameters[2].CSharpName);
    }

    [Theory]
    // Apple numeric typealiases (CGFloat, TimeInterval, NSInteger, NSUInteger,
    // NSTimeInterval) are semantically primitive doubles/ints. Pre-fix, the
    // emitter's DeriveParameterNameFromType camelcased the typedef name into
    // nonsense parameter names like `cGFloat` / `nSInteger` (issue #6249,
    // SDK 0.10.0). All five aliases now use the
    // generic "value" — matching the existing `Swift.Double` / `Swift.Int` shape.
    [InlineData("CGFloat")]
    [InlineData("TimeInterval")]
    [InlineData("NSTimeInterval")]
    [InlineData("NSInteger")]
    [InlineData("NSUInteger")]
    public void Arg0_AppleNumericAlias_BecomesValue(string typeName)
    {
        var arg = MakeArg("arg0", typeName);
        Assert.Equal("value", NameProvider.GetCSharpParameterName(arg));
    }


    [Fact]
    public void IsGeneratedArgName_RequiresArgPrefixAndAtLeastOneDigit()
    {
        foreach (var name in new[] { "arg0", "arg12" })
            Assert.True(NameProvider.IsGeneratedArgName(name), $"Expected a generated name for '{name}'");

        foreach (var name in new string?[] { "arg", "value", null, "" })
            Assert.False(NameProvider.IsGeneratedArgName(name), $"Unexpected generated name for '{name ?? "<null>"}'");
    }

    [Fact]
    public void StripCSharpKeywordPrefix_StripsOnlyKeywordEscapes()
    {
        foreach (var (name, expected) in new[] { ("_for", "for"), ("_using", "using"), ("_data", "_data"), ("name", "name") })
            Assert.Equal((name, expected), (name, NameProvider.StripCSharpKeywordPrefix(name)));
    }

    [Fact]
    public void EscapeForCSharpSignature_EscapesKeywordsAndKeepsAlreadyEscapedNames()
    {
        foreach (var keyword in new[] { "event", "for", "class", "object", "string", "decimal", "char", "byte", "uint", "lock" })
            Assert.Equal($"@{keyword}", NameProvider.EscapeForCSharpSignature(keyword));

        Assert.Equal("count", NameProvider.EscapeForCSharpSignature("count"));
        Assert.Equal("value", NameProvider.EscapeForCSharpSignature("value"));
        Assert.Equal("@event", NameProvider.EscapeForCSharpSignature("@event"));

        var name = NameProvider.GetCSharpParameterName(MakeArg("_event"));
        Assert.Equal("@event", NameProvider.EscapeForCSharpSignature(name));
    }

    [Fact]
    public void SwiftKeywords_AreEscapedInDeclarationsAndOnlyInoutIsEscapedInCallLabels()
    {
        foreach (var keyword in new[]
        {
            "protocol", "class", "func", "import", "let", "var", "self", "return", "in", "where",
            "for", "operator", "default", "Self", "repeat", "subscript"
        })
        {
            Assert.True(NameProvider.IsSwiftKeyword(keyword), $"Expected a Swift keyword for '{keyword}'");
            Assert.Equal($"`{keyword}`", NameProvider.EscapeSwiftKeyword(keyword));
            Assert.Equal(keyword, NameProvider.EscapeSwiftArgumentLabel(keyword));
        }

        Assert.True(NameProvider.IsSwiftKeyword("inout"));
        Assert.Equal("`inout`", NameProvider.EscapeSwiftKeyword("inout"));
        Assert.Equal("`inout`", NameProvider.EscapeSwiftArgumentLabel("inout"));
    }

    [Theory]
    [InlineData("value")]
    [InlineData("Protocol")]
    [InlineData("classes")]
    [InlineData("")]
    public void SwiftEscapeRules_PreserveNonKeywords(string name)
    {
        Assert.False(NameProvider.IsSwiftKeyword(name));
        Assert.Equal(name, NameProvider.EscapeSwiftKeyword(name));
        Assert.Equal(name, NameProvider.EscapeSwiftArgumentLabel(name));
    }

    [Theory]
    [InlineData("for", null, "`for`", "for: ")]
    [InlineData("_default", "default", "`default`", "default: ")]
    [InlineData("inout", null, "`inout`", "`inout`: ")]
    public void SwiftLabels_UseTheDeclarationAndCallSiteGrammars(
        string name, string? originalName, string declaration, string call)
    {
        var argument = MakeArg(name, originalSwiftName: originalName);
        Assert.Equal(declaration, NameProvider.GetSubscriptExternalLabel(argument));
        Assert.Equal(call, NameProvider.GetSubscriptCallArgLabel(argument));
        Assert.Equal(call, CdeclParamMapper.BuildSwiftCallArgLabel(argument));
    }

    [Theory]
    [InlineData("_", null, false)]
    [InlineData("index0", "_", false)]
    [InlineData("index0", null, true)]
    public void SwiftLabels_UnlabeledParametersHaveNoCallSiteLabel(
        string name, string? originalName, bool unlabeledSubscriptIndex)
    {
        var argument = MakeArg(name, originalSwiftName: originalName, unlabeledSubscriptIndex: unlabeledSubscriptIndex);
        Assert.Equal("_", NameProvider.GetSubscriptExternalLabel(argument));
        Assert.Equal("", NameProvider.GetSubscriptCallArgLabel(argument));
        Assert.Equal("", CdeclParamMapper.BuildSwiftCallArgLabel(argument));
    }

    [Theory]
    [InlineData("_box_0", null, "_box_0")]
    [InlineData("_self", null, "_self")]
    [InlineData("_internalHandle", null, "_internalHandle")]
    [InlineData("_default", "_default", "_default")]
    [InlineData("_default", null, "default")]
    [InlineData("_for", null, "for")]
    public void SwiftMethodCallLabel_RecoversParserEscapesAndPreservesGenuineUnderscores(
        string name, string? originalName, string label)
    {
        var argument = MakeArg(name, originalSwiftName: originalName);
        Assert.Equal(label, NameProvider.RecoverSwiftArgumentLabel(argument));
        Assert.Equal($"{label}: ", CdeclParamMapper.BuildSwiftCallArgLabel(argument));
    }

    [Fact]
    public void StripVerbatimPrefix_ProducesBareSpellingForCompoundNames()
    {
        foreach (var keyword in new[] { "in", "for", "class", "operator", "event", "object" })
            Assert.Equal(keyword, NameProvider.StripVerbatimPrefix($"@{keyword}"));

        Assert.Equal("count", NameProvider.StripVerbatimPrefix("count"));
        var compoundName = $"__{NameProvider.StripVerbatimPrefix("@in")}";
        Assert.Equal("__in", compoundName);
        Assert.True(SyntaxFacts.IsValidIdentifier(compoundName));
    }

    [Theory]
    [InlineData("@object", "other", "@object", "object")]
    [InlineData("@event", "other", "@event", "event")]
    [InlineData("count", "other", "count", "count")]
    [InlineData("@object", "objectBuffer", "__object", "__object")]
    [InlineData("@object", "objectSwift", "__object", "__object")]
    [InlineData("count", "countBuffer", "__count", "__count")]
    public void StripAfterResolve_KeepsDerivedNamesLegalAndAvoidsSiblingCollisions(
        string parameter, string sibling, string resolvedName, string baseName)
    {
        var siblings = new[] { NameProvider.StripVerbatimPrefix(parameter), sibling };
        var resolved = NameProvider.ResolveMarshallingBaseName(parameter, siblings);
        Assert.Equal(resolvedName, resolved);

        var stripped = NameProvider.StripVerbatimPrefix(resolved);
        Assert.Equal(baseName, stripped);
        Assert.DoesNotContain(sibling, DerivedLocalNames(stripped));
        foreach (var derived in DerivedLocalNames(stripped))
            Assert.True(SyntaxFacts.IsValidIdentifier(derived), $"'{derived}' is not a legal C# identifier");
    }

    /// <summary>
    /// The scratch locals the marshalling sites mint from a parameter's base name — one prepended
    /// shape per family the emitters actually compose (raw payload temp, metadata, class pointer,
    /// heap copy, bool bridge, closure GCHandle) plus the appended container buffer.
    /// </summary>
    private static string[] DerivedLocalNames(string baseName) => new[]
    {
        $"_{baseName}_raw", $"__{baseName}_meta", $"__{baseName}_classPtr", $"__{baseName}_heap",
        $"_{baseName}_boolBridge", $"__{baseName}Handle", $"__{baseName}Bytes", $"{baseName}Buffer",
    };

    [Theory]
    [InlineData("CAMERA_DIRECTION", "CameraDirection", "CameraDirection")]
    [InlineData("MP3", "MP3", "MP3")]
    [InlineData("SHA3_256", "SHA3_256", "SHA3_256")]
    [InlineData("X9_63", "X9_63", "X9_63")]
    [InlineData("MAX_SIZE_2", "MaxSize2", "MaxSize2")]
    [InlineData("URL", "Url", "URL")]
    [InlineData("pixelFormat", "PixelFormat", "PixelFormat")]
    [InlineData("ImageRequest", "ImageRequest", "ImageRequest")]
    [InlineData("A", "A", "A")]
    [InlineData("", "", "")]
    public void PascalCase_MemberAndTypeNamesHonorTheirCasingRules(
        string name, string memberName, string typeName)
    {
        Assert.Equal(memberName, NameProvider.ToPascalCase(name));
        Assert.Equal(typeName, NameProvider.ToPascalCaseForTypeName(name));
    }

    [Theory]
    [InlineData("F0_S1")]
    [InlineData("F10_S4")]
    [InlineData("F2_S2_S0_S0")]
    [InlineData("NF3_S0")]
    [InlineData("F9S1")]
    public void ToPascalCaseForTypeName_PreservesDigitBearingAbbreviations(string name)
    {
        Assert.Equal(name, NameProvider.ToPascalCaseForTypeName(name));
    }
}
