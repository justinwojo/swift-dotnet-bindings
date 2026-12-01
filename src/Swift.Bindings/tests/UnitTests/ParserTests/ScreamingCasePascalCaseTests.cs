// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging.Abstractions;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests that ModuleProcessor converts SCREAMING_CASE type names to PascalCase
/// in the CSharpTypeName for structs, enums, and classes.
/// </summary>
public class ScreamingCasePascalCaseTests
{
    [Theory]
    [InlineData(TypeRecordKind.Struct, "CAMERA_DIRECTION", "CameraDirection")]
    [InlineData(TypeRecordKind.Enum, "PIXEL_FORMAT", "PixelFormat")]
    [InlineData(TypeRecordKind.Class, "HTTP_CLIENT", "HttpClient")]
    [InlineData(TypeRecordKind.Struct, "ImageRequest", "ImageRequest")]
    [InlineData(TypeRecordKind.Enum, "pixelFormat", "PixelFormat")]
    [InlineData(TypeRecordKind.Struct, "URL", "URL")]
    public void RegisterType_UsesExpectedManagedName(TypeRecordKind kind, string swiftName, string expected)
    {
        var typeSpec = new NamedTypeSpec($"TestModule.{swiftName}");
        TypeDecl declaration = kind switch
        {
            TypeRecordKind.Struct => CreateStructDecl(swiftName, typeSpec),
            TypeRecordKind.Enum => CreateEnumDecl(swiftName, typeSpec),
            TypeRecordKind.Class => CreateClassDecl(swiftName, typeSpec),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        var result = ProcessSingleType(typeSpec, declaration);

        Assert.True(result.ModuleDatabase.TryGetTypeRecord(
            SwiftTypeName.FromModuleQualifiedName($"TestModule.{swiftName}"), out var record));
        Assert.Equal(expected, record.CSharpTypeName.Name);
    }

    [Fact]
    public void RegisterStructType_NestedScreamingCase_ConvertsToPascalCasePerSegment()
    {
        // Nested type: Outer.SCREAMING_NAME should become Outer.ScreamingName
        var typeSpec = new NamedTypeSpec("TestModule.Outer");
        typeSpec.InnerType = new NamedTypeSpec("SCREAMING_NAME");
        var structDecl = CreateStructDecl("SCREAMING_NAME", typeSpec);

        var result = ProcessSingleType(typeSpec, structDecl);

        var swiftTypeName = SwiftTypeName.FromTypeSpec(typeSpec);
        Assert.True(result.ModuleDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("Outer.ScreamingName", record.CSharpTypeName.Name);
    }

    #region Helper Methods

    private static ModuleProcessingResult ProcessSingleType(NamedTypeSpec typeSpec, TypeDecl typeDecl)
    {
        var typeDecls = new Dictionary<NamedTypeSpec, TypeDecl>
        {
            { typeSpec, typeDecl },
        };

        var typeDatabase = new TypeDatabase();
        var processor = new ModuleProcessor(
            "TestModule",
            "/tmp/TestModule.dylib",
            "TestModule",
            typeDecls,
            typeDatabase,
            NullLogger.Instance);

        return processor.FinalizeTypeProcessingAndCreateModuleDatabase();
    }

    private static StructDecl CreateStructDecl(string name, NamedTypeSpec typeSpec)
    {
        return new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromTypeSpec(typeSpec),
            MangledName = $"$s10TestModule{name.Length}{name}VN",
            IsFrozen = true,
            MetadataAccessor = string.Empty,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    private static EnumDecl CreateEnumDecl(string name, NamedTypeSpec typeSpec)
    {
        return new EnumDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromTypeSpec(typeSpec),
            MangledName = $"$s10TestModule{name.Length}{name}O",
            IsFrozen = true,
            MetadataAccessor = string.Empty,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Cases = new List<EnumCaseDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    private static ClassDecl CreateClassDecl(string name, NamedTypeSpec typeSpec)
    {
        return new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromTypeSpec(typeSpec),
            MangledName = $"$s10TestModule{name.Length}{name}C",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    #endregion
}
