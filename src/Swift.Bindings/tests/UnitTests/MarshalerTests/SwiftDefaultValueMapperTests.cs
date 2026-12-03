#nullable enable
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using Xunit;

namespace BindingsGeneration.Tests;

public class SwiftDefaultValueMapperTests
{
    #region Nil mapping

    [Fact]
    public void Nil_OptionalType_ReturnsNull()
    {
        var typeSpec = MakeOptionalType("Swift.Int");
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("nil", typeSpec, new EmptyTypeDatabase());
        Assert.Equal("null", result);
    }

    [Fact]
    public void Nil_ClassType_ReturnsNull()
    {
        var typeSpec = MakeNamedType("TestModule.MyClass");
        var db = new SimpleTypeDatabase(("TestModule.MyClass", TypeRecordKind.Class, TypeRecordFlags.RequiresMemoryManagement, "TestModule", "MyClass"));
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("nil", typeSpec, db);
        Assert.Equal("null", result);
    }

    [Fact]
    public void Nil_ValueType_ReturnsDefault()
    {
        var typeSpec = MakeNamedType("Swift.Int");
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("nil", typeSpec, new EmptyTypeDatabase());
        Assert.Equal("default", result);
    }

    // CS1750: `T value = null` is illegal for an unconstrained type parameter — even when
    // the call-site type is a reference type, the compiler can't prove it from the decl.
    // `default` is the universal escape hatch (gives null for reference T, default(T) for
    // value T). RealityFoundation `FromToByAction.init(from:to:timing:isAdditive:)` triggers
    // this with `from: Value? = nil` where Value is a generic param. swift-api-digester
    // emits the ABI-canonical `τ_0_0` form for kGenericTypeParam, so that's the shape
    // SwiftDefaultValueMapper actually sees in the parsed TypeSpec — these inline data sets
    // mirror the names IsGenericTypeParameter recognizes today.
    [Theory]
    [InlineData("T")]
    [InlineData("U")]
    [InlineData("τ_0_0")]
    [InlineData("τ_1_2")]
    public void Nil_BareUnconstrainedGenericParam_ReturnsDefault(string genericName)
    {
        var typeSpec = MakeNamedType(genericName);
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("nil", typeSpec, new EmptyTypeDatabase());
        Assert.Equal("default", result);
    }

    [Theory]
    [InlineData("T")]
    [InlineData("τ_0_0")]
    [InlineData("τ_0_1")]
    public void Nil_OptionalUnconstrainedGenericParam_ReturnsDefault(string genericName)
    {
        var typeSpec = MakeOptionalType(genericName);
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("nil", typeSpec, new EmptyTypeDatabase());
        Assert.Equal("default", result);
    }

    // Sugared (source-level) generic parameter names — `Value`, `Element`, `Wrapped` etc. are
    // emitted by swift-api-digester for compiled .swiftmodule decls. The heuristic
    // IsGenericTypeParameter recogniser does not match multi-character source names, so the
    // mapper relies on the caller-supplied `visibleGenericNames` set (collected via
    // BaseHandler.CollectVisibleGenericParamNames at the call site). Without it we'd fall
    // through to `null` and hit CS1750 at compile time. RealityFoundation's BindableValue<T>
    // happens to use the canonical `T` name, but other libraries (and FromToByAction's `Value`
    // generic param visible in `[OriginalSwiftType("Value")]` attributes) use sugared names.
    [Theory]
    [InlineData("Value")]
    [InlineData("Element")]
    [InlineData("Wrapped")]
    public void Nil_BareSugaredGenericParam_WithVisibleNames_ReturnsDefault(string sugaredName)
    {
        var typeSpec = MakeNamedType(sugaredName);
        var visible = new HashSet<string> { sugaredName };
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("nil", typeSpec, new EmptyTypeDatabase(), visible);
        Assert.Equal("default", result);
    }

    [Theory]
    [InlineData("Value")]
    [InlineData("Element")]
    public void Nil_OptionalSugaredGenericParam_WithVisibleNames_ReturnsDefault(string sugaredName)
    {
        var typeSpec = MakeOptionalType(sugaredName);
        var visible = new HashSet<string> { sugaredName };
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("nil", typeSpec, new EmptyTypeDatabase(), visible);
        Assert.Equal("default", result);
    }

    // Without the visibleGenericNames set, a sugared name is indistinguishable from a regular
    // type identifier — the mapper falls through and (since the type isn't in the database)
    // returns the value-type fallback `default`. The behavioral guarantee here is "the caller
    // must provide visibleGenericNames to disambiguate"; this test pins the no-context shape
    // so a future refactor doesn't accidentally start guessing.
    [Fact]
    public void Nil_BareSugaredGenericParam_WithoutVisibleNames_FallsThroughToValueDefault()
    {
        var typeSpec = MakeNamedType("Value");
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("nil", typeSpec, new EmptyTypeDatabase());
        // No type record + no generic-name match → value-type default fallback.
        Assert.Equal("default", result);
    }

    #endregion

    [Fact]
    public void BoolLiteral_KeepsItsSpelling()
    {
        AssertLiteralMappings("Swift.Bool", ("true", "true"), ("false", "false"));
    }

    [Fact]
    public void IntegerLiteral_PreservesSignAndRemovesSeparators()
    {
        AssertLiteralMappings("Swift.Int", ("10", "10"), ("0", "0"), ("-1", "-1"), ("1_000_000", "1000000"));
    }

    [Fact]
    public void FloatingPointLiteral_AddsTheFloatSuffixAndRemovesSeparators()
    {
        AssertLiteralMappings("Swift.Double", ("0.02", "0.02"), ("1_000.5", "1000.5"));
        AssertLiteralMappings("Swift.Float", ("0.8", "0.8f"));
    }

    [Fact]
    public void StringLiteral_KeepsTheQuotedValue()
    {
        AssertLiteralMappings("Swift.String", ("\"Hello\"", "\"Hello\""), ("\"\"", "\"\""),
            ("\"tab\\there \\\"q\\\" \\\\ \\0\"", "\"tab\\there \\\"q\\\" \\\\ \\0\""));
    }

    /// <summary>
    /// A string literal whose escapes C# would read differently, or would reject, is left to Swift:
    /// pasted into a C# default it would change the value or fail to compile.
    /// </summary>
    [Theory]
    [InlineData("\"prefix \\(3)\"")]
    [InlineData("\"\\u{1F600}\"")]
    [InlineData("\"a\\$b\"")]
    [InlineData("\"\"\"\nmulti\n\"\"\"")]
    [InlineData("\"line\u2028separator\"")]
    public void StringLiteral_WithSwiftOnlyEscapes_IsUnmapped(string literal)
    {
        Assert.Null(SwiftDefaultValueMapper.TryMapToCSharpDefault(literal, MakeNamedType("Swift.String"), new EmptyTypeDatabase()));
    }

    #region Enum dot syntax

    [Fact]
    public void DotCase_SimpleEnum_ReturnsMapped()
    {
        var db = new SimpleTypeDatabase(
            ("TestModule.Level", TypeRecordKind.Enum, TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, "TestModule", "Level"));
        var typeSpec = MakeNamedType("TestModule.Level");
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault(".mid", typeSpec, db);
        Assert.Equal("TestModule.Level.Mid", result);
    }

    [Fact]
    public void DotCase_OptionalEnum_UnwrapsOptional()
    {
        var db = new SimpleTypeDatabase(
            ("TestModule.Level", TypeRecordKind.Enum, TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, "TestModule", "Level"));
        var typeSpec = MakeOptionalType("TestModule.Level");
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault(".high", typeSpec, db);
        Assert.Equal("TestModule.Level.High", result);
    }

    [Fact]
    public void DotCase_NotSimpleEnum_ReturnsNull()
    {
        var db = new SimpleTypeDatabase(
            ("TestModule.Shape", TypeRecordKind.Enum, TypeRecordFlags.Frozen, "TestModule", "Shape"));
        var typeSpec = MakeNamedType("TestModule.Shape");
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault(".circle", typeSpec, db);
        Assert.Null(result);
    }

    [Fact]
    public void DotNone_Optional_ReturnsNull()
    {
        var typeSpec = MakeOptionalType("Swift.Int");
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault(".none", typeSpec, new EmptyTypeDatabase());
        Assert.Equal("null", result);
    }

    #endregion

    #region Qualified enum

    [Fact]
    public void QualifiedEnum_UnqualifiedTypeName_ResolvesViaParamType()
    {
        var db = new SimpleTypeDatabase(
            ("VectorImageView.VectorImageColor", TypeRecordKind.Enum, TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, "VectorImageView", "VectorImageColor"));
        var typeSpec = MakeNamedType("VectorImageView.VectorImageColor");
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("SVGColor.black", typeSpec, db);
        // "VectorImageColor" alone is unqualified, but the fallback resolves via paramTypeSpec
        Assert.Equal("VectorImageView.VectorImageColor.Black", result);
    }

    [Fact]
    public void QualifiedEnum_FullyQualified_ReturnsMapped()
    {
        var db = new SimpleTypeDatabase(
            ("VectorImageView.VectorImageColor", TypeRecordKind.Enum, TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, "VectorImageView", "VectorImageColor"));
        var typeSpec = MakeNamedType("VectorImageView.VectorImageColor");
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("VectorImageView.VectorImageColor.black", typeSpec, db);
        // "VectorImageView.VectorImageColor" is "VectorImageView.VectorImageColor" → splits as type="VectorImageView.VectorImageColor", case="black"
        // Wait — expr has two dots: "VectorImageView.VectorImageColor.black". LastIndexOf('.') gives "VectorImageView.VectorImageColor" + "black"
        Assert.Equal("VectorImageView.VectorImageColor.Black", result);
    }

    [Fact]
    public void QualifiedEnum_UnqualifiedOptionalParam_ResolvesViaParamType()
    {
        var db = new SimpleTypeDatabase(
            ("VectorImageView.VectorImageColor", TypeRecordKind.Enum, TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, "VectorImageView", "VectorImageColor"));
        var typeSpec = MakeOptionalType("VectorImageView.VectorImageColor");
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("SVGColor.black", typeSpec, db);
        Assert.Equal("VectorImageView.VectorImageColor.Black", result);
    }

    [Fact]
    public void QualifiedEnum_UnqualifiedNonEnum_ReturnsNull()
    {
        // When paramTypeSpec resolves to a non-enum, should return null
        var db = new SimpleTypeDatabase(
            ("TestModule.Config", TypeRecordKind.Struct, TypeRecordFlags.Frozen, "TestModule", "Config"));
        var typeSpec = MakeNamedType("TestModule.Config");
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("Config.default", typeSpec, db);
        Assert.Null(result);
    }

    [Fact]
    public void QualifiedEnum_PropertyChain_ReturnsNull()
    {
        // "VectorAnimationConfiguration.shared.decodingStrategy" is a property chain, not an enum case.
        // The fallback must not misinterpret it as an enum case via paramTypeSpec.
        var db = new SimpleTypeDatabase(
            ("VectorAnimation.DecodingStrategy", TypeRecordKind.Enum, TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, "VectorAnimation", "DecodingStrategy"));
        var typeSpec = MakeNamedType("VectorAnimation.DecodingStrategy");
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("VectorAnimationConfiguration.shared.decodingStrategy", typeSpec, db);
        Assert.Null(result);
    }

    #endregion

    #region ObjC enum cases whose declared name was prefix-stripped

    // An NS_ENUM emitted through the ObjC companion drops a shared prefix from every case, while
    // Swift's ObjC importer derives its own prefix independently — so the spelling a Swift default
    // value uses and the member the companion declared can differ. PascalCasing the Swift spelling
    // then names a member that does not exist (CS0117). These pin the reference site onto the map
    // the record carries instead.

    [Fact]
    public void DotCase_ObjCEnumCase_NamesTheDeclaredMemberNotThePascalCasedSwiftSpelling()
    {
        // Companion declares `MapRaster` (module tag `QRN` stripped); Swift imports the case as
        // `qrnMapRaster`, which PascalCases to `QrnMapRaster` — a member that was never declared.
        var db = new SimpleTypeDatabase(
            ("MapLib.SourceKind", TypeRecordKind.Enum, TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, "MapLib.Binding", "SourceKind"))
            .WithObjCEnumCaseNames("MapLib.SourceKind", ("QRNMapRaster", "MapRaster"), ("QRNMapgrid", "Mapgrid"));
        var typeSpec = MakeNamedType("MapLib.SourceKind");

        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault(".qrnMapRaster", typeSpec, db);

        Assert.Equal("MapLib.Binding.SourceKind.MapRaster", result);
    }

    [Fact]
    public void DotCase_ObjCEnumCase_ResolvesWhenSwiftAlsoStrippedThePrefix()
    {
        // The other side of the divergence: Swift found a prefix to strip too, so the spelling is
        // already the stripped word. It must resolve to the same declared member.
        var db = new SimpleTypeDatabase(
            ("MapLib.SourceKind", TypeRecordKind.Enum, TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, "MapLib.Binding", "SourceKind"))
            .WithObjCEnumCaseNames("MapLib.SourceKind", ("QRNMapRaster", "MapRaster"), ("QRNMapgrid", "Mapgrid"));
        var typeSpec = MakeNamedType("MapLib.SourceKind");

        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault(".mapRaster", typeSpec, db);

        Assert.Equal("MapLib.Binding.SourceKind.MapRaster", result);
    }

    [Fact]
    public void QualifiedEnum_ObjCEnumCase_NamesTheDeclaredMember()
    {
        // Same resolution has to run on the qualified `Type.case` form, not just the leading-dot one.
        var db = new SimpleTypeDatabase(
            ("MapLib.SourceKind", TypeRecordKind.Enum, TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, "MapLib.Binding", "SourceKind"))
            .WithObjCEnumCaseNames("MapLib.SourceKind", ("QRNMapRaster", "MapRaster"), ("QRNMapgrid", "Mapgrid"));
        var typeSpec = MakeNamedType("MapLib.SourceKind");

        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("SourceKind.qrnMapgrid", typeSpec, db);

        Assert.Equal("MapLib.Binding.SourceKind.Mapgrid", result);
    }

    [Fact]
    public void DotCase_SwiftOwnedEnum_StillPascalCases()
    {
        // A record with no ObjC case map is a Swift-owned enum: the PascalCase transform stays the
        // answer there, so the new resolution must not change any existing mapping.
        var db = new SimpleTypeDatabase(
            ("TestModule.Level", TypeRecordKind.Enum, TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, "TestModule", "Level"));
        var typeSpec = MakeNamedType("TestModule.Level");

        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault(".mid", typeSpec, db);

        Assert.Equal("TestModule.Level.Mid", result);
    }

    [Fact]
    public void DotCase_ObjCEnumCaseNotInTheMap_FallsBackToPascalCase()
    {
        // An unrecognised spelling must not resolve to some other case: falling back to the old
        // transform yields a name the compiler will reject loudly rather than a silently wrong case.
        var db = new SimpleTypeDatabase(
            ("MapLib.SourceKind", TypeRecordKind.Enum, TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, "MapLib.Binding", "SourceKind"))
            .WithObjCEnumCaseNames("MapLib.SourceKind", ("QRNMapRaster", "MapRaster"));
        var typeSpec = MakeNamedType("MapLib.SourceKind");

        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault(".somethingElse", typeSpec, db);

        Assert.Equal("MapLib.Binding.SourceKind.SomethingElse", result);
    }

    #endregion

    #region Unmappable expressions

    [Fact]
    public void StructConstructor_ReturnsNull()
    {
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("Config()", MakeNamedType("TestModule.Config"), new EmptyTypeDatabase());
        Assert.Null(result);
    }

    [Fact]
    public void StaticProperty_ReturnsNull()
    {
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("Config.default", MakeNamedType("TestModule.Config"), new EmptyTypeDatabase());
        // "Config.default" has a dot but "Config" is unqualified → TryLookupTypeRecord fails → null
        Assert.Null(result);
    }

    [Fact]
    public void EmptyArray_ReturnsNull()
    {
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("[]", MakeNamedType("Swift.Array"), new EmptyTypeDatabase());
        Assert.Null(result);
    }

    [Fact]
    public void DictLiteral_ReturnsNull()
    {
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("[:]", MakeNamedType("Swift.Dictionary"), new EmptyTypeDatabase());
        Assert.Null(result);
    }

    [Fact]
    public void FunctionCall_ReturnsNull()
    {
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("makeDefault()", MakeNamedType("TestModule.Config"), new EmptyTypeDatabase());
        Assert.Null(result);
    }

    [Fact]
    public void EmptyString_Expression_ReturnsNull()
    {
        var result = SwiftDefaultValueMapper.TryMapToCSharpDefault("", MakeNamedType("Swift.Int"), new EmptyTypeDatabase());
        Assert.Null(result);
    }

    #endregion

    #region Helpers

    private static void AssertLiteralMappings(string type, params (string Literal, string Expected)[] cases)
    {
        var db = new EmptyTypeDatabase();
        var spec = MakeNamedType(type);
        foreach (var (literal, expected) in cases)
        {
            var result = SwiftDefaultValueMapper.TryMapToCSharpDefault(literal, spec, db);
            Assert.True(result == expected, $"{type} literal '{literal}' should map to '{expected}', got '{result}'");
        }
    }

    private static NamedTypeSpec MakeNamedType(string name)
    {
        return new NamedTypeSpec(name);
    }

    private static NamedTypeSpec MakeOptionalType(string innerName)
    {
        var inner = new NamedTypeSpec(innerName);
        var optional = new NamedTypeSpec("Swift.Optional");
        optional.GenericParameters.Add(inner);
        return optional;
    }

    private class EmptyTypeDatabase : ITypeDatabase
    {
        public string? AsyncLibraryName => null;
        public bool IsTypeProcessed(SwiftTypeName swiftTypeName) => false;
        public bool TryGetTypeRecord(SwiftTypeName swiftTypeName, [NotNullWhen(returnValue: true)] out TypeRecord? record)
        {
            record = null;
            return false;
        }
        public string GetLibraryPath(string moduleName) => "";
        public void UpdateTypeRecord(SwiftTypeName name, TypeRecord record) { }
    }

    private class SimpleTypeDatabase : ITypeDatabase
    {
        private readonly Dictionary<string, TypeRecord> _types = new();
        public string? AsyncLibraryName => null;

        public SimpleTypeDatabase(params (string SwiftName, TypeRecordKind Kind, TypeRecordFlags Flags, string CSharpNs, string CSharpName)[] types)
        {
            foreach (var (swiftName, kind, flags, csNs, csName) in types)
            {
                _types[swiftName] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName(csNs, csName),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(swiftName),
                    MetadataAccessor = "",
                    Flags = flags,
                    Kind = kind
                };
            }
        }

        /// <summary>
        /// Attaches the <c>raw ObjC case name → emitted C# member name</c> map an NS_ENUM bridge
        /// record carries, so a test can exercise the reference-site resolution that map exists for.
        /// </summary>
        public SimpleTypeDatabase WithObjCEnumCaseNames(
            string swiftName, params (string Raw, string Emitted)[] caseNames)
        {
            _types[swiftName] = _types[swiftName] with
            {
                ObjCEnumCaseNames = caseNames.ToDictionary(c => c.Raw, c => c.Emitted, StringComparer.Ordinal),
            };
            return this;
        }

        public bool IsTypeProcessed(SwiftTypeName swiftTypeName) => _types.ContainsKey(swiftTypeName.ModuleQualifiedName);
        public bool TryGetTypeRecord(SwiftTypeName swiftTypeName, [NotNullWhen(returnValue: true)] out TypeRecord? record)
            => _types.TryGetValue(swiftTypeName.ModuleQualifiedName, out record);
        public string GetLibraryPath(string moduleName) => "";
        public void UpdateTypeRecord(SwiftTypeName name, TypeRecord record) { }
    }

    #endregion
}
