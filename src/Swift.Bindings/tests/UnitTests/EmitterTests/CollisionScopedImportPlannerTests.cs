// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Unit tests for <see cref="CollisionScopedImportPlanner"/>.
///
/// When a module's name is shadowed by a type of the same name, the wrapper strips
/// <c>Module.</c> qualifiers and relies on scoped imports
/// (<c>import class M.Type</c>) so bare names resolve to the bound module's types.
/// These tests lock the planner's membership, kind keywords, and spelling rules.
/// </summary>
public class CollisionScopedImportPlannerTests
{
    [Fact]
    public void Plan_EmitsExactSortedImportsForAllKindsUnderTheCompileImportName()
    {
        var module = CreateModule("InternalName",
            types: [CreateClass("Zebra"), CreateStruct("Apple"), CreateEnum("Middle"), CreateClass("Alpha")],
            protocols: [CreateProtocol("Signal")]);

        Assert.Equal(new[]
        {
            "import class UmbrellaKit.Alpha",
            "import class UmbrellaKit.Zebra",
            "import enum UmbrellaKit.Middle",
            "import protocol UmbrellaKit.Signal",
            "import struct UmbrellaKit.Apple",
        }, CollisionScopedImportPlanner.Plan(module, compileImport: "UmbrellaKit"));
    }

    [Fact]
    public void Plan_ImportsSwiftKeywordSpellingsAndOmitsInvisibleAndShadowingTypes()
    {
        var hidden = CreateClass("InternalHelper");
        hidden.IsModuleInternal = true;
        var module = CreateModule("Catalog", types:
        [
            hidden, CreateClass("Catalog"), CreateStruct("_Hidden"), CreateStruct("_event", swiftName: "event"),
            CreateClass("_class", swiftName: "class"), CreateStruct("Visible"),
        ]);

        Assert.Equal(new[] { "import class Catalog.`class`", "import struct Catalog.Visible", "import struct Catalog.event" },
            CollisionScopedImportPlanner.Plan(module, compileImport: "Catalog"));
    }

    [Fact]
    public void Plan_EmptyCompileImport_ReturnsEmptyList()
    {
        var module = CreateModule("Mod", types: [CreateClass("Foo")]);

        Assert.Empty(CollisionScopedImportPlanner.Plan(module, compileImport: ""));
        Assert.Empty(CollisionScopedImportPlanner.Plan(module, compileImport: null!));
    }

    [Fact]
    public void Plan_EmptyModule_ReturnsEmptyList()
    {
        var module = CreateModule("Mod");

        Assert.Empty(CollisionScopedImportPlanner.Plan(module, compileImport: "Mod"));
    }

    #region Helpers

    private static ModuleDecl CreateModule(
        string name,
        TypeDecl[]? types = null,
        ProtocolDecl[]? protocols = null)
    {
        return new ModuleDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Types = (types ?? Array.Empty<TypeDecl>()).ToList(),
            Dependencies = new List<string>(),
            Protocols = (protocols ?? Array.Empty<ProtocolDecl>()).ToList(),
        };
    }

    private static ClassDecl CreateClass(string name, string? swiftName = null) => new()
    {
        Name = name,
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"Mod.{swiftName ?? name}"),
        MangledName = $"$s3Mod{name.Length}{name}C",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        Conformances = new List<TypeConformance>(),
        ParentDecl = null,
        ModuleDecl = null,
    };

    private static StructDecl CreateStruct(string name, string? swiftName = null) => new()
    {
        Name = name,
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"Mod.{swiftName ?? name}"),
        MangledName = $"$s3Mod{name.Length}{name}V",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        Conformances = new List<TypeConformance>(),
        ParentDecl = null,
        ModuleDecl = null,
        IsFrozen = true,
        MetadataAccessor = $"$s3Mod{name.Length}{name}VMa",
    };

    private static EnumDecl CreateEnum(string name) => new()
    {
        Name = name,
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"Mod.{name}"),
        MangledName = $"$s3Mod{name.Length}{name}O",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        Conformances = new List<TypeConformance>(),
        ParentDecl = null,
        ModuleDecl = null,
        IsFrozen = true,
        MetadataAccessor = $"$s3Mod{name.Length}{name}OMa",
    };

    private static ProtocolDecl CreateProtocol(string name) => new()
    {
        Name = name,
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"Mod.{name}"),
        MangledName = $"$s3Mod{name.Length}{name}P",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        ParentDecl = null,
        ModuleDecl = null,
    };

    #endregion
}
