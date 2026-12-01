// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Text.Json;
using BindingsGeneration.ObjC;
using Xunit;
using static BindingsGeneration.Tests.ObjCTests.ObjCTestHelpers;

namespace BindingsGeneration.Tests.ObjCTests;

public class ObjCTypeRefParserTests
{
    private static Dictionary<string, ObjCTypeRef> ParseFields(IEnumerable<(string Name, string Spelling)> inputs)
    {
        var fields = string.Join(",\n", inputs.Select(field => $$"""
            { "kind": "FieldDecl", "name": "{{JsonEncodedText.Encode(field.Name)}}", "type": { "qualType": "{{JsonEncodedText.Encode(field.Spelling)}}" } }
            """));
        var json = WrapInTranslationUnit($$"""
            {
                "kind": "RecordDecl",
                "name": "Declarators",
                {{MakeLoc()}},
                "inner": [{{fields}}]
            }
            """);

        var record = Assert.Single(ClangAstParser.Parse(json, "TestLib", DefaultHeadersPath).Structs);
        return record.Fields.ToDictionary(field => field.Name, field => field.Type);
    }

    [Fact]
    public void ParseFields_PreservesScalarAndReferenceTypesAfterAnnotationCleaning()
    {
        const ObjCNullability unspecified = ObjCNullability.Unspecified;
        const ObjCNullability nullable = ObjCNullability.Nullable;
        const ObjCNullability nonnull = ObjCNullability.Nonnull;
        var inputs = new (string Field, string Spelling, string Type, bool Pointer, ObjCNullability Nullability)[]
        {
            ("Text", "NSString *", "NSString", true, unspecified),
            ("NullableText", "NSString * _Nullable", "NSString", true, nullable),
            ("NonnullText", "NSString * _Nonnull", "NSString", true, nonnull),
            ("UnspecifiedText", "NSString * _Null_unspecified", "NSString", true, unspecified),
            ("LegacyNullableText", "NSString * __nullable", "NSString", true, nullable),
            ("LegacyNonnullText", "NSString * __nonnull", "NSString", true, nonnull),
            ("NullableResult", "MKLookAroundScene * _Nullable_result", "MKLookAroundScene", true, nullable),
            ("Boolean", "BOOL", "BOOL", false, unspecified),
            ("Int", "int", "int", false, unspecified),
            ("Void", "void", "void", false, unspecified),
            ("Enum", "enum PrinterModel", "PrinterModel", false, unspecified),
            ("Rectangle", "struct CGRect", "CGRect", false, unspecified),
            ("Refined", "NS_REFINED_FOR_SWIFT ManagedSchema *", "ManagedSchema", true, unspecified),
            ("SwiftName", "NS_SWIFT_NAME(identifier) NSString *", "NSString", true, unspecified),
            ("SwiftAttribute", """MigrationBlock __attribute__((swift_attr("@nonSendable")))""", "MigrationBlock", false, unspecified),
            ("AvailableText", "NS_AVAILABLE NSString *", "NSString", true, unspecified),
            ("DeprecatedNumber", "NS_DEPRECATED NSNumber *", "NSNumber", true, unspecified),
            ("AvailableNumber", "API_AVAILABLE NSNumber *", "NSNumber", true, unspecified),
            ("ReplacementArray", "API_DEPRECATED_WITH_REPLACEMENT NSArray *", "NSArray", true, unspecified),
            ("AvailableUuid", "NS_AVAILABLE NSUUID *", "NSUUID", true, unspecified),
            ("VersionedText", "API_AVAILABLE(ios(14.0)) NSString *", "NSString", true, unspecified),
            ("VersionedDeprecatedText", "NS_DEPRECATED_IOS(8_0, 13_0) NSString *", "NSString", true, unspecified),
            ("AvailableConstText", "NS_AVAILABLE NSString *const", "NSString", true, unspecified),
            ("KindofCondition", "__kindof CLCondition *", "CLCondition", true, unspecified),
            ("Appearance", "UI_APPEARANCE_SELECTOR UIColor *", "UIColor", true, unspecified),
            ("NoTv", "__TVOS_PROHIBITED NSString *", "NSString", true, unspecified),
            ("RetainedOs", "OS_OBJECT_RETURNS_RETAINED os_log_t", "os_log_t", false, unspecified),
            ("NoThrowOs", "OS_NOTHROW os_log_t", "os_log_t", false, unspecified),
            ("RetainedCf", "CF_RETURNS_RETAINED CGImageRef", "CGImageRef", false, unspecified),
            ("BorrowedCf", "CF_RETURNS_NOT_RETAINED NSString *", "NSString", true, unspecified),
        };
        var fields = ParseFields(inputs.Select(input => (input.Field, input.Spelling)));
        Assert.Equal(inputs.Length, fields.Count);
        Assert.All(inputs, input =>
        {
            var (field, spelling, type, pointer, nullability) = input;
            var actual = fields[field];
            Assert.Equal((field, spelling, type, pointer, nullability, false),
                (field, actual.RawQualType, actual.Name, actual.IsPointer, actual.Nullability, actual.IsBlock));
        });
    }

    [Fact]
    public void ParseFields_ConstAppliesToThePointeeAndRespectsTokenBoundaries()
    {
        var inputs = new (string Field, string Spelling, string Name, bool Pointer, bool Const)[]
        {
            ("MapPoint", "const MKMapPoint *", "MKMapPoint", true, true),
            ("Coordinate", "const CLLocationCoordinate2D *", "CLLocationCoordinate2D", true, true),
            ("PointPrefix", "const CGPoint *", "CGPoint", true, true),
            ("PointSuffix", "CGPoint const *", "CGPoint", true, true),
            ("NonnullPoint", "const CGPoint * _Nonnull", "CGPoint", true, true),
            ("ConstPointerJoined", "CGPoint *const", "CGPoint", true, false),
            ("ConstPointerSpaced", "CGPoint * const", "CGPoint", true, false),
            ("TextPointerJoined", "NSString *const", "NSString", true, false),
            ("TextPointerSpaced", "NSString * const", "NSString", true, false),
            ("MutablePoint", "CGPoint *", "CGPoint", true, false),
            ("MutableWord", "NSInteger *", "NSInteger", true, false),
            ("MutableText", "NSString *", "NSString", true, false),
            ("LowercaseInfix", "pb_const_t *", "pb_const_t", true, false),
            ("UppercaseInfix", "MyConstants *", "MyConstants", true, false),
            ("PrefixInName", "constant_t *", "constant_t", true, false),
            ("ScalarInt", "const int", "int", false, true),
            ("ScalarWord", "const NSInteger", "NSInteger", false, true),
        };
        var fields = ParseFields(inputs.Select(input => (input.Field, input.Spelling)));
        Assert.All(inputs, input =>
        {
            var (field, spelling, name, pointer, isConst) = input;
            var actual = fields[field];
            Assert.Equal((field, spelling, name, pointer, isConst),
                (field, actual.RawQualType, actual.Name, actual.IsPointer, actual.IsConst));
        });
        Assert.Equal(ObjCNullability.Nonnull, fields["NonnullPoint"].Nullability);
    }

    [Fact]
    public void ParseFields_SeparatesDoublePointerLevelsAndRetainsRecordTags()
    {
        var inputs = new (string Field, string Spelling, string Type, bool Record, bool DoublePointer)[]
        {
            ("Error", "NSError **", "NSError", false, true),
            ("ErrorSpaced", "NSError * *", "NSError", false, true),
            ("InnerNullable", "NSError * _Nullable *", "NSError", false, true),
            ("DifferentNullability", "NSError * _Nonnull * _Nullable", "NSError", false, true),
            ("NamedStruct", "struct OUTally *", "OUTally", true, false),
            ("ConstStruct", "const struct OUNodeList *", "OUNodeList", true, false),
            ("NamedUnion", "union OUValue *", "OUValue", true, false),
            ("DoubleRecord", "struct OUNode **", "OUNode", true, true),
        };
        var fields = ParseFields(inputs.Select(input => (input.Field, input.Spelling)));
        Assert.All(inputs, input =>
        {
            var (field, spelling, type, record, doublePointer) = input;
            var actual = fields[field];
            Assert.Equal((field, spelling, type, true, record, doublePointer),
                (field, actual.RawQualType, actual.Name, actual.IsPointer, actual.IsRecord, actual.PointeeType is not null));
            if (doublePointer)
                Assert.Equal((field, type, true, record),
                    (field, actual.PointeeType!.Name, actual.PointeeType.IsPointer, actual.PointeeType.IsRecord));
        });
        Assert.Equal(ObjCNullability.Nullable, fields["DifferentNullability"].Nullability);
    }

    [Fact]
    public void ParseFields_FlattensOnlyLiteralArrayDimensions()
    {
        var inputs = new (string Field, string Spelling, string Type, int? Count, bool Pointer, bool Record)[]
        {
            ("Bytes", "uint8_t [4]", "uint8_t", 4, false, false),
            ("UnsignedBytes", "unsigned char [3]", "unsigned char", 3, false, false),
            ("References", "NSString *[4]", "NSString", 4, true, false),
            ("Matrix", "uint32_t [3][2]", "uint32_t", 6, false, false),
            ("LargerMatrix", "uint32_t [16][2]", "uint32_t", 32, false, false),
            ("Volume", "uint8_t [2][3][4]", "uint8_t", 24, false, false),
            ("Unsized", "uint8_t []", null, null, false, false),
            ("Symbolic", "uint8_t [N]", null, null, false, false),
            ("PartlyUnsized", "uint8_t [4][]", null, null, false, false),
            ("Records", "struct OUNode [4]", "OUNode", 4, false, true),
        };
        var fields = ParseFields(inputs.Select(input => (input.Field, input.Spelling)));
        Assert.All(inputs, input =>
        {
            var (field, spelling, type, count, pointer, record) = input;
            var actual = fields[field];
            Assert.Equal((field, spelling, count), (field, actual.RawQualType, actual.FixedArraySize));
            if (type is not null)
                Assert.Equal((field, type, pointer, record), (field, actual.Name, actual.IsPointer, actual.IsRecord));
        });
    }

    [Fact]
    public void ParseFields_PreservesBlockReturnParameterAndNestedNullability()
    {
        var cases = new[]
        {
            ("TextParameter", "void (^)(NSString *)",
                "block Unspecified (NSString* Unspecified) -> void Unspecified"),
            ("NoParameters", "void (^)(void)",
                "block Unspecified () -> void Unspecified"),
            ("NestedNoParameters", "void (^)(UIViewController *, void(^)(void))",
                "block Unspecified (UIViewController* Unspecified, block Unspecified () -> void Unspecified) -> void Unspecified"),
            ("NestedWithParameters", "BOOL (^)(NSString *, void(^)(NSData *, NSError *))",
                "block Unspecified (NSString* Unspecified, block Unspecified (NSData* Unspecified, NSError* Unspecified) -> void Unspecified) -> BOOL Unspecified"),
            ("NonnullBlock", "void (^ _Nonnull)(NSString * _Nullable)",
                "block Nonnull (NSString* Nullable) -> void Unspecified"),
            ("NullableBlock", "void (^ _Nullable)(NSString * _Nonnull)",
                "block Nullable (NSString* Nonnull) -> void Unspecified"),
            ("NullableBlockAndParameter", "void (^ _Nullable)(NSString * _Nullable)",
                "block Nullable (NSString* Nullable) -> void Unspecified"),
            ("NullableReturn", "NSString * _Nullable (^ _Nonnull)(void)",
                "block Nonnull () -> NSString* Nullable"),
            ("MixedParameters", "void (^ _Nonnull)(NSString * _Nullable, NSNumber * _Nonnull)",
                "block Nonnull (NSString* Nullable, NSNumber* Nonnull) -> void Unspecified"),
            ("NestedNullableParameter", "void (^ _Nullable)(void (^ _Nonnull)(NSString * _Nullable))",
                "block Nullable (block Nonnull (NSString* Nullable) -> void Unspecified) -> void Unspecified"),
        };
        var fields = ParseFields(cases.Select(item => (item.Item1, item.Item2)));
        Assert.All(cases, item =>
        {
            var (field, spelling, expected) = item;
            var actual = fields[field];
            Assert.Equal((field, spelling, expected), (field, actual.RawQualType, DescribeBlockType(actual)));
        });
    }

    private static string DescribeBlockType(ObjCTypeRef type)
    {
        if (!type.IsBlock)
            return $"{type.Name}{(type.IsPointer ? "*" : "")} {type.Nullability}";

        var parameters = string.Join(", ", type.BlockParams.Select(DescribeBlockType));
        var result = type.BlockReturnType is { } returnType ? DescribeBlockType(returnType) : "<missing return>";
        return $"block {type.Nullability} ({parameters}) -> {result}";
    }

    [Fact]
    public void Parse_IdWithProtocol_ReturnsProtocolQualification()
    {
        var result = ObjCTypeRefParser.Parse("id<NSCoding>");
        Assert.Equal("id", result.Name);
        Assert.True(result.IsPointer);
        Assert.Single(result.ProtocolQualifications);
        Assert.Equal("NSCoding", result.ProtocolQualifications[0]);
    }

    [Fact]
    public void Parse_IdWithMultipleProtocols_ReturnsAllProtocols()
    {
        var result = ObjCTypeRefParser.Parse("id<NSCoding, NSCopying>");
        Assert.Equal("id", result.Name);
        Assert.True(result.IsPointer);
        Assert.Equal(2, result.ProtocolQualifications.Count);
        Assert.Equal("NSCoding", result.ProtocolQualifications[0]);
        Assert.Equal("NSCopying", result.ProtocolQualifications[1]);
    }

    [Fact]
    public void Parse_ConcreteTypeWithProtocol_ReturnsProtocolQualification()
    {
        var result = ObjCTypeRefParser.Parse("NSObject<NSCopying> *");
        Assert.Equal("NSObject", result.Name);
        Assert.True(result.IsPointer);
        Assert.Single(result.ProtocolQualifications);
        Assert.Equal("NSCopying", result.ProtocolQualifications[0]);
        Assert.Empty(result.GenericArgs);
    }

    [Fact]
    public void Parse_ConcreteTypeWithMultipleProtocols_ReturnsAllProtocols()
    {
        var result = ObjCTypeRefParser.Parse("NSObject<NSCopying, NSSecureCoding> *");
        Assert.Equal("NSObject", result.Name);
        Assert.True(result.IsPointer);
        Assert.Equal(2, result.ProtocolQualifications.Count);
        Assert.Equal("NSCopying", result.ProtocolQualifications[0]);
        Assert.Equal("NSSecureCoding", result.ProtocolQualifications[1]);
        Assert.Empty(result.GenericArgs);
    }

    [Fact]
    public void Parse_CustomGenericContainer_WithContext_ReturnsGenericArgs()
    {
        // When ClangAstParser discovers MOSResults has ObjCTypeParamDecl children,
        // it registers it as an additional generic container. The parser then treats
        // angle-bracket args as GenericArgs instead of ProtocolQualifications.
        ObjCTypeRefParser.SetAdditionalGenericContainers(new HashSet<string> { "MOSResults", "MOSArray" });
        try
        {
            var result = ObjCTypeRefParser.Parse("MOSResults<MOSObjectType> *");
            Assert.Equal("MOSResults", result.Name);
            Assert.True(result.IsPointer);
            Assert.Single(result.GenericArgs);
            Assert.Equal("MOSObjectType", result.GenericArgs[0].Name);
            Assert.Empty(result.ProtocolQualifications);
        }
        finally
        {
            ObjCTypeRefParser.SetAdditionalGenericContainers(null);
        }
    }

    [Fact]
    public void Parse_CustomGenericContainer_WithoutContext_FallsBackToProtocolQualifications()
    {
        // Without AST context, the parser conservatively treats simple-name args
        // as protocol qualifications. ClangAstParser provides context to fix this.
        var result = ObjCTypeRefParser.Parse("MOSResults<MOSObjectType> *");
        Assert.Equal("MOSResults", result.Name);
        Assert.True(result.IsPointer);
        Assert.Single(result.ProtocolQualifications);
        Assert.Equal("MOSObjectType", result.ProtocolQualifications[0]);
        Assert.Empty(result.GenericArgs);
    }

    [Fact]
    public void Parse_NSDictionaryGeneric_ReturnsGenericArgs()
    {
        var result = ObjCTypeRefParser.Parse("NSDictionary<NSString *, NSNumber *> *");
        Assert.Equal("NSDictionary", result.Name);
        Assert.Equal(2, result.GenericArgs.Count);
        Assert.Empty(result.ProtocolQualifications);
    }

    [Fact]
    public void Parse_GenericArrayType_ReturnsGenericArgs()
    {
        var result = ObjCTypeRefParser.Parse("NSArray<NSString *> *");
        Assert.Equal("NSArray", result.Name);
        Assert.True(result.IsPointer);
        Assert.Single(result.GenericArgs);
        Assert.Equal("NSString", result.GenericArgs[0].Name);
        Assert.True(result.GenericArgs[0].IsPointer);
        Assert.Empty(result.ProtocolQualifications);
    }

    [Theory]
    // Macro prefix at a real token boundary (start-of-string or after a non-identifier
    // char) is an availability/annotation macro and IS stripped.
    [InlineData("NS_AVAILABLE NSString *", "NSString")]
    [InlineData("API_AVAILABLE(ios(14.0)) NSNumber *", "NSNumber")]
    // Macro prefix appearing MID-identifier (preceded by a letter/digit/underscore) is part
    // of a real type name and must NOT be stripped. Regression: StripPrefixedMacros used a
    // bare IndexOf that matched a prefix substring anywhere in the token, corrupting names
    // like "MacOS_Settings" → "Mac" (the "OS_" sub-match was stripped to end-of-token).
    [InlineData("MacOS_Settings *", "MacOS_Settings")]
    [InlineData("FooUI_Widget *", "FooUI_Widget")]
    [InlineData("MyAPI_Client *", "MyAPI_Client")]
    public void Parse_MacroPrefix_StrippedOnlyAtTokenBoundary(string qualType, string expectedName)
    {
        var result = ObjCTypeRefParser.Parse(qualType);
        Assert.Equal(expectedName, result.Name);
        Assert.True(result.IsPointer);
    }

    [Theory]
    [InlineData("void (*)(int, float)")]
    [InlineData("BOOL (*)(NSError *)")]
    [InlineData("void (* _Nullable)(int)")]
    [InlineData("BOOL (* __nullable)(int, float)")]
    [InlineData("void (*_Nonnull)(void)")]
    public void Parse_FunctionPointer_AllSpellings_Detected(string qualType)
    {
        var result = ObjCTypeRefParser.Parse(qualType);
        Assert.True(result.IsFunctionPointer, $"Expected function pointer for: {qualType}");
        Assert.Equal("FunctionPointer", result.Name);
    }

    // A typedef can name a C function TYPE rather than a pointer to one
    // (`typedef void Free(void *);`, used as `Free *`). Clang spells its underlying type without the
    // `(*)`, and such a type is only ever reachable through a pointer, so it must parse to the same
    // function-pointer shape instead of leaking the C declarator text as a type name.
    [Theory]
    [InlineData("int (int, int)")]
    [InlineData("void (void)")]
    [InlineData("void (void *, void *, CRYPTO_EX_DATA *, int, long, void *)")]
    [InlineData("int (CRYPTO_EX_DATA *, const CRYPTO_EX_DATA *, void **, int, long, void *)")]
    public void Parse_FunctionType_ParsesAsFunctionPointerShape(string qualType)
    {
        var result = ObjCTypeRefParser.Parse(qualType);
        Assert.True(result.IsFunctionPointer, $"Expected function-pointer shape for: {qualType}");
        Assert.False(result.IsBlock);
    }

    [Theory]
    [InlineData("void (^)(int)")]
    [InlineData("NSString *")]
    [InlineData("uint8_t [4]")]
    public void Parse_NonFunctionTypes_NotFunctionPointerShape(string qualType)
    {
        Assert.False(ObjCTypeRefParser.Parse(qualType).IsFunctionPointer);
    }

    // --- ARC ownership qualifiers ---
    // clang prints block parameter qualTypes with the pointer's ARC ownership
    // qualifier as a trailing token (e.g. "NSData * __strong"). These have no C#
    // binding meaning and must be stripped so the pointer is recognized and mapped.

    [Theory]
    [InlineData("NSData * __strong")]
    [InlineData("NSData * __weak")]
    [InlineData("NSData * __unsafe_unretained")]
    [InlineData("NSData * __autoreleasing")]
    public void Parse_ArcOwnershipQualifier_StrippedToPointer(string qualType)
    {
        var result = ObjCTypeRefParser.Parse(qualType);
        Assert.Equal("NSData", result.Name);
        Assert.True(result.IsPointer);
    }

    [Fact]
    public void Parse_ArcQualifier_WithNullability_BothStripped()
    {
        var result = ObjCTypeRefParser.Parse("NSData * _Nullable __strong");
        Assert.Equal("NSData", result.Name);
        Assert.True(result.IsPointer);
        Assert.Equal(ObjCNullability.Nullable, result.Nullability);
    }

    [Fact]
    public void Parse_Block_ArcQualifiedParams_AllMappedToPointers()
    {
        var result = ObjCTypeRefParser.Parse(
            "void (^)(NSData * __strong, NSURLResponse * __strong, NSError * __strong)");
        Assert.True(result.IsBlock);
        Assert.Equal(3, result.BlockParams.Count);
        Assert.Equal("NSData", result.BlockParams[0].Name);
        Assert.True(result.BlockParams[0].IsPointer);
        Assert.Equal("NSURLResponse", result.BlockParams[1].Name);
        Assert.True(result.BlockParams[1].IsPointer);
        Assert.Equal("NSError", result.BlockParams[2].Name);
        Assert.True(result.BlockParams[2].IsPointer);
    }

    // ARC-qualifier stripping must be whole-token, not a bare substring: a tag or typedef whose
    // name merely BEGINS with one of the ownership tokens (e.g. "__strongBox") must survive intact.
    // Only a standalone " __strong" ownership qualifier is stripped.
    [Theory]
    [InlineData("struct __strongBox *", "__strongBox")]
    [InlineData("struct __weakRef *", "__weakRef")]
    public void Parse_TagNameBeginningWithArcQualifier_NotMangled(string qualType, string expectedName)
    {
        var result = ObjCTypeRefParser.Parse(qualType);
        Assert.Equal(expectedName, result.Name);
        Assert.True(result.IsPointer);
    }

    // --- 7b: Generic arg nested nullability ---

    [Fact]
    public void Parse_Generic_NonnullOuter_NullableArg()
    {
        var result = ObjCTypeRefParser.Parse("NSArray<NSString * _Nullable> * _Nonnull");
        Assert.Equal("NSArray", result.Name);
        Assert.Equal(ObjCNullability.Nonnull, result.Nullability);
        Assert.Single(result.GenericArgs);
        Assert.Equal(ObjCNullability.Nullable, result.GenericArgs[0].Nullability);
    }

    [Fact]
    public void Parse_Generic_NullableOuter_NonnullArg()
    {
        var result = ObjCTypeRefParser.Parse("NSArray<NSString * _Nonnull> * _Nullable");
        Assert.Equal("NSArray", result.Name);
        Assert.Equal(ObjCNullability.Nullable, result.Nullability);
        Assert.Single(result.GenericArgs);
        Assert.Equal(ObjCNullability.Nonnull, result.GenericArgs[0].Nullability);
    }

    [Fact]
    public void Parse_Generic_SameAnnotation_BothNullable()
    {
        var result = ObjCTypeRefParser.Parse("NSArray<NSString * _Nullable> * _Nullable");
        Assert.Equal("NSArray", result.Name);
        Assert.Equal(ObjCNullability.Nullable, result.Nullability);
        Assert.Single(result.GenericArgs);
        Assert.Equal(ObjCNullability.Nullable, result.GenericArgs[0].Nullability);
    }

    [Fact]
    public void Parse_Generic_NSDictionary_MixedKeyValueNullability()
    {
        var result = ObjCTypeRefParser.Parse("NSDictionary<NSString * _Nonnull, NSNumber * _Nullable> *");
        Assert.Equal("NSDictionary", result.Name);
        Assert.Equal(2, result.GenericArgs.Count);
        Assert.Equal(ObjCNullability.Nonnull, result.GenericArgs[0].Nullability);
        Assert.Equal(ObjCNullability.Nullable, result.GenericArgs[1].Nullability);
    }

    // Clang spells a record reached through its typedef as the bare name, so record-ness comes from
    // the names the translation unit declares — and only while that set is installed.
    [Fact]
    public void Parse_RecordTypedefName_FlagsIsRecordOnlyWhileNamesAreSet()
    {
        ObjCTypeRefParser.SetRecordTypeNames(["FILE", "OUNode"]);
        try
        {
            Assert.True(ObjCTypeRefParser.Parse("FILE *").IsRecord);
            Assert.True(ObjCTypeRefParser.Parse("const OUNode *").IsRecord);
            Assert.False(ObjCTypeRefParser.Parse("NSString *").IsRecord);
            Assert.False(ObjCTypeRefParser.Parse("int32_t *").IsRecord);
        }
        finally
        {
            ObjCTypeRefParser.SetRecordTypeNames(null);
        }
        Assert.False(ObjCTypeRefParser.Parse("FILE *").IsRecord);
    }

}
