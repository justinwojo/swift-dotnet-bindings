// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// The static/instance requirement pass: a protocol declaring <c>static var mode</c> beside
/// <c>var mode</c>. Swift keeps the two apart by staticness; a C# interface and its proxy have one
/// member namespace, so both under <c>Mode</c> is a CS0102 that fails the whole module.
/// </summary>
public class StaticRequirementCollisionPassTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Protocol_StaticAndInstanceRequirementOfOneName_StaticTakesThePrefixedName(bool staticFirst)
    {
        // Order-independent: the instance requirement is what a protocol-typed value dispatches, so
        // it keeps the natural name whichever is declared first.
        var (moduleDecl, typeDatabase, protocolDecl, _) = BuildProtocolAndConformer(
            protocolProperties: staticFirst
                ? new[] { ("mode", true), ("mode", false) }
                : new[] { ("mode", false), ("mode", true) },
            conformerProperties: System.Array.Empty<(string, bool)>());

        CaseOnlyCollisionPass.Precompute(moduleDecl, typeDatabase);

        var staticReq = protocolDecl.Properties.Single(p => p.IsStatic);
        var instanceReq = protocolDecl.Properties.Single(p => !p.IsStatic);
        Assert.Equal("StaticMode", NameProvider.GetPropertyName(staticReq));
        Assert.Equal("Mode", NameProvider.GetPropertyName(instanceReq));
        Assert.Null(instanceReq.StaticRequirementDisambiguatedName);
    }

    [Fact]
    public void Protocol_StaticRequirementWithoutAnInstanceTwin_KeepsItsName()
    {
        var (moduleDecl, typeDatabase, protocolDecl, _) = BuildProtocolAndConformer(
            protocolProperties: new[] { ("mode", true), ("weight", false) },
            conformerProperties: System.Array.Empty<(string, bool)>());

        CaseOnlyCollisionPass.Precompute(moduleDecl, typeDatabase);

        Assert.All(protocolDecl.Properties, p => Assert.Null(p.StaticRequirementDisambiguatedName));
        Assert.Equal("Mode", NameProvider.GetPropertyName(protocolDecl.Properties[0]));
    }

    [Fact]
    public void Protocol_PrefixedNameAlreadyTaken_StepsOverIt()
    {
        // `staticMode` already owns `StaticMode`, so the static `mode` must not trade one collision
        // for another.
        var (moduleDecl, typeDatabase, protocolDecl, _) = BuildProtocolAndConformer(
            protocolProperties: new[] { ("mode", true), ("mode", false), ("staticMode", false) },
            conformerProperties: System.Array.Empty<(string, bool)>());

        CaseOnlyCollisionPass.Precompute(moduleDecl, typeDatabase);

        Assert.Equal("StaticMode2", NameProvider.GetPropertyName(protocolDecl.Properties[0]));
        Assert.Equal("StaticMode", NameProvider.GetPropertyName(protocolDecl.Properties[2]));
    }

    [Fact]
    public void Protocol_SpiInstanceTwin_StillRenamesTheStatic()
    {
        // Whether an @_spi requirement emits is a gate decision; the name rule is structural, so the
        // static is named the same way whether or not its twin reaches the interface.
        var (moduleDecl, typeDatabase, protocolDecl, _) = BuildProtocolAndConformer(
            protocolProperties: new[] { ("mode", true), ("mode", false) },
            conformerProperties: System.Array.Empty<(string, bool)>());
        protocolDecl.Properties[1].IsSpiProtected = true;

        CaseOnlyCollisionPass.Precompute(moduleDecl, typeDatabase);

        Assert.Equal("StaticMode", NameProvider.GetPropertyName(protocolDecl.Properties[0]));
        Assert.Equal("Mode", NameProvider.GetPropertyName(protocolDecl.Properties[1]));
    }

    [Fact]
    public void NestedProtocol_IsDecidedAndItsConformersAdopt()
    {
        // `Outer.Deformer`: a protocol nested in a type binds to its own interface and proxy, so it
        // needs the same decision as a top-level one.
        var (moduleDecl, typeDatabase, protocolDecl, conformer) = BuildProtocolAndConformer(
            protocolProperties: new[] { ("mode", true), ("mode", false) },
            conformerProperties: new[] { ("mode", true) });
        moduleDecl.Protocols.Remove(protocolDecl);
        var outer = CreateStructDecl("Outer", SwiftTypeName.FromModuleQualifiedName("TestModule.Outer"), moduleDecl);
        outer.Types.Add(protocolDecl);
        moduleDecl.Types.Insert(0, outer);

        CaseOnlyCollisionPass.Precompute(moduleDecl, typeDatabase);

        Assert.Equal("StaticMode", NameProvider.GetPropertyName(protocolDecl.Properties[0]));
        Assert.Equal("Mode", NameProvider.GetPropertyName(protocolDecl.Properties[1]));
        Assert.Equal("StaticMode", NameProvider.GetPropertyName(conformer.Properties[0]));
    }

    [Fact]
    public void AsyncStaticTwin_LoweredToAMethod_IsNamedFromThePropertyNotTheBackingAccessor()
    {
        // `static var mode: Int32 { get async }` emits as a public `GetStaticModeAsync()`: the
        // lowering renames the accessor from the property and stops it being an accessor, so the
        // private backing name stamped on it no longer applies.
        var (moduleDecl, typeDatabase, _, conformer) = BuildProtocolAndConformer(
            protocolProperties: new[] { ("mode", true), ("mode", false) },
            conformerProperties: System.Array.Empty<(string, bool)>());
        conformer.Properties.Add(TestDecls.Property("mode", isStatic: true));
        var getter = conformer.Properties[0].Accessors[0].Method;
        getter.Name = "mode_Get";
        getter.IsAccessor = true;

        CaseOnlyCollisionPass.Precompute(moduleDecl, typeDatabase);
        Assert.Equal("StaticMode_Get", PublicMethodNameContext.ForMethod(getter, null).MethodName);

        getter.Name = "get" + NameProvider.GetPropertyBaseName(conformer.Properties[0]);
        getter.IsAccessor = false;
        Assert.Equal("getStaticMode", PublicMethodNameContext.ForMethod(getter, null).MethodName);
    }

    [Fact]
    public void Precompute_RunTwice_ReachesTheSameNames()
    {
        var (moduleDecl, typeDatabase, protocolDecl, conformer) = BuildProtocolAndConformer(
            protocolProperties: new[] { ("mode", true), ("mode", false) },
            conformerProperties: new[] { ("mode", true) });

        CaseOnlyCollisionPass.Precompute(moduleDecl, typeDatabase);
        CaseOnlyCollisionPass.Precompute(moduleDecl, typeDatabase);

        Assert.Equal("StaticMode", NameProvider.GetPropertyName(protocolDecl.Properties[0]));
        Assert.Equal("StaticMode", NameProvider.GetPropertyName(conformer.Properties[0]));
    }

    [Fact]
    public void Conformer_DeclaringOnlyTheStaticSide_AdoptsTheProtocolsName()
    {
        // The real conformer shape: the static side declared, the instance side from an extension
        // default. Left alone, its static `Mode` sits under the instance requirement's C# name, which
        // a static member cannot implement (CS0736), so the conformance would be lost.
        var (moduleDecl, typeDatabase, _, conformer) = BuildProtocolAndConformer(
            protocolProperties: new[] { ("mode", true), ("mode", false) },
            conformerProperties: new[] { ("mode", true), ("weight", false) });

        CaseOnlyCollisionPass.Precompute(moduleDecl, typeDatabase);

        Assert.Equal("StaticMode", NameProvider.GetPropertyName(conformer.Properties[0]));
        Assert.Equal("Weight", NameProvider.GetPropertyName(conformer.Properties[1]));
    }

    [Fact]
    public void Conformer_EmittingBothSides_GivesEachItsOwnBackingAccessor()
    {
        // A conformer declaring both sides emits both properties, so the private backing methods
        // must not both be `Mode_Get()` (CS0111). The Swift accessor name, which the wrapper reads
        // the property name back from, stays as parsed.
        var (moduleDecl, typeDatabase, _, conformer) = BuildProtocolAndConformer(
            protocolProperties: new[] { ("mode", true), ("mode", false) },
            conformerProperties: System.Array.Empty<(string, bool)>());
        conformer.Properties.Add(TestDecls.Property("mode", isStatic: true));
        conformer.Properties.Add(TestDecls.Property("mode", isStatic: false));
        foreach (var property in conformer.Properties)
            property.Accessors[0].Method.Name = "mode_Get";

        CaseOnlyCollisionPass.Precompute(moduleDecl, typeDatabase);

        var staticGetter = conformer.Properties[0].Accessors[0].Method;
        var instanceGetter = conformer.Properties[1].Accessors[0].Method;
        Assert.Equal("StaticMode_Get", NameProvider.GetAccessorBackingName(staticGetter));
        Assert.Equal("Mode_Get", NameProvider.GetAccessorBackingName(instanceGetter));
        Assert.Equal("mode_Get", staticGetter.Name);
    }

    [Fact]
    public void Conformer_InstanceSideOfTheSameName_KeepsTheNaturalName()
    {
        var (moduleDecl, typeDatabase, _, conformer) = BuildProtocolAndConformer(
            protocolProperties: new[] { ("mode", true), ("mode", false) },
            conformerProperties: new[] { ("mode", false), ("mode", true) });

        CaseOnlyCollisionPass.Precompute(moduleDecl, typeDatabase);

        Assert.Equal("Mode", NameProvider.GetPropertyName(conformer.Properties[0]));
        Assert.Equal("StaticMode", NameProvider.GetPropertyName(conformer.Properties[1]));
    }

    [Fact]
    public void NonConformingType_WithTheSameStatic_IsUnaffected()
    {
        var (moduleDecl, typeDatabase, _, conformer) = BuildProtocolAndConformer(
            protocolProperties: new[] { ("mode", true), ("mode", false) },
            conformerProperties: new[] { ("mode", true) });
        conformer.Conformances.Clear();

        CaseOnlyCollisionPass.Precompute(moduleDecl, typeDatabase);

        Assert.Equal("Mode", NameProvider.GetPropertyName(conformer.Properties[0]));
    }

    [Fact]
    public void Conformer_OfAPublishedDependencyProtocol_AdoptsFromTheRenameLedger()
    {
        var typeDatabase = new TypeDatabase();
        var dependency = new ModuleTypeDatabase("DepModule", "/tmp/DepModule.dylib");
        var protocolName = SwiftTypeName.FromModuleQualifiedName("DepModule.Deformer");
        dependency.RegisterType(protocolName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("DepModule", "IDeformer"),
            SwiftTypeName = protocolName,
            MetadataAccessor = "$sMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Protocol,
            RenamedMembers = new[]
            {
                new RenamedMember(RenamedMemberKind.Property, "mode", true, "StaticMode",
                    nameof(NameCollisionScheme.StaticRequirementPrefix)),
                // Another scheme's entry is not this pass's decision.
                new RenamedMember(RenamedMemberKind.Property, "kind", true, "KindValue",
                    nameof(NameCollisionScheme.PropertyValueSuffix)),
            },
        });
        typeDatabase.AddModuleDatabase(dependency);

        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var conformerName = SwiftTypeName.FromModuleQualifiedName("TestModule.Shaper");
        var conformer = CreateStructDecl("Shaper", conformerName, moduleDecl);
        conformer.Properties.Add(CreateProperty("mode", isStatic: true));
        conformer.Properties.Add(CreateProperty("kind", isStatic: true));
        conformer.Conformances.Add(new TypeConformance(conformerName, protocolName, "$sWP"));
        RegisterType(module, conformerName, "Shaper", TypeRecordKind.Struct);
        moduleDecl.Types.Add(conformer);
        typeDatabase.AddModuleDatabase(module);

        CaseOnlyCollisionPass.Precompute(moduleDecl, typeDatabase);

        Assert.Equal("StaticMode", NameProvider.GetPropertyName(conformer.Properties[0]));
        Assert.Null(conformer.Properties[1].StaticRequirementDisambiguatedName);
    }

    [Fact]
    public void PublishedDependencyDecls_AdoptTheShippedStaticRequirementNames()
    {
        var typeDatabase = new TypeDatabase();
        var dependency = new ModuleTypeDatabase("DepModule", "/tmp/DepModule.dylib");
        var protocolName = SwiftTypeName.FromModuleQualifiedName("DepModule.Deformer");
        dependency.RegisterType(protocolName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("DepModule", "IDeformer"),
            SwiftTypeName = protocolName,
            MetadataAccessor = "$sMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Protocol,
            RenamedMembers = new[]
            {
                new RenamedMember(RenamedMemberKind.Property, "mode", true, "StaticMode",
                    nameof(NameCollisionScheme.StaticRequirementPrefix)),
            },
        });
        typeDatabase.AddModuleDatabase(dependency);

        var dependencyDecl = EmitterTestHelpers.CreateEmptyModule();
        var protocolDecl = CreateProtocolDecl("Deformer", protocolName, dependencyDecl);
        protocolDecl.Properties.Add(CreateProperty("mode", isStatic: true));
        protocolDecl.Properties.Add(CreateProperty("mode", isStatic: false));
        dependencyDecl.Protocols.Add(protocolDecl);

        CaseOnlyCollisionPass.AdoptPublishedDecisions(dependencyDecl, typeDatabase);

        Assert.Equal("StaticMode", protocolDecl.Properties[0].StaticRequirementDisambiguatedName);
        Assert.Null(protocolDecl.Properties[1].StaticRequirementDisambiguatedName);
    }

    [Fact]
    public void RenameLedger_RecordsTheStaticRequirementRenameUnderItsScheme()
    {
        // The ledger is what a downstream binding's conformers adopt from, so the rename has to
        // reach it under the scheme the adopter reads.
        var (moduleDecl, typeDatabase, protocolDecl, _) = BuildProtocolAndConformer(
            protocolProperties: new[] { ("mode", true), ("mode", false) },
            conformerProperties: System.Array.Empty<(string, bool)>());
        CaseOnlyCollisionPass.Precompute(moduleDecl, typeDatabase);
        foreach (var property in protocolDecl.Properties)
            property.MarkEmittedCSharpName(NameProvider.GetPropertyName(property));

        PropertyRenameLedger.Populate(moduleDecl, typeDatabase);

        Assert.True(typeDatabase.TryGetTypeRecord(protocolDecl.SwiftTypeName, out var record));
        var entry = Assert.Single(record!.RenamedMembers!);
        Assert.True(entry.IsStatic);
        Assert.Equal("mode", entry.SwiftName);
        Assert.Equal("StaticMode", entry.CSharpName);
        Assert.Equal(nameof(NameCollisionScheme.StaticRequirementPrefix), entry.Scheme);
    }

    // ---- Fixtures ----------------------------------------------------------------------------

    private static (ModuleDecl, TypeDatabase, ProtocolDecl, StructDecl) BuildProtocolAndConformer(
        (string Name, bool IsStatic)[] protocolProperties, (string Name, bool IsStatic)[] conformerProperties)
    {
        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();

        var protocolName = SwiftTypeName.FromModuleQualifiedName("TestModule.Deformer");
        var protocolDecl = CreateProtocolDecl("Deformer", protocolName, moduleDecl);
        foreach (var (name, isStatic) in protocolProperties)
            protocolDecl.Properties.Add(CreateProperty(name, isStatic));
        RegisterType(module, protocolName, "IDeformer", TypeRecordKind.Protocol);

        var conformerName = SwiftTypeName.FromModuleQualifiedName("TestModule.Shaper");
        var conformer = CreateStructDecl("Shaper", conformerName, moduleDecl);
        foreach (var (name, isStatic) in conformerProperties)
            conformer.Properties.Add(CreateProperty(name, isStatic));
        conformer.Conformances.Add(new TypeConformance(conformerName, protocolName, "$sWP"));
        RegisterType(module, conformerName, "Shaper", TypeRecordKind.Struct);

        moduleDecl.Protocols.Add(protocolDecl);
        moduleDecl.Types.Add(conformer);
        typeDatabase.AddModuleDatabase(module);
        return (moduleDecl, typeDatabase, protocolDecl, conformer);
    }

    private static void RegisterType(ModuleTypeDatabase module, SwiftTypeName swiftName, string csharpName, TypeRecordKind kind)
        => module.RegisterType(swiftName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", csharpName),
            SwiftTypeName = swiftName,
            MetadataAccessor = "$sMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = kind,
        });

    private static PropertyDecl CreateProperty(string name, bool isStatic) => new()
    {
        Name = name,
        SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
        IsStatic = isStatic,
        HasStorage = !isStatic,
        Accessors = new List<AccessorDecl>(),
        ParentDecl = null,
        ModuleDecl = null,
    };

    private static StructDecl CreateStructDecl(string name, SwiftTypeName swiftName, ModuleDecl moduleDecl) => new()
    {
        Name = name,
        SwiftTypeName = swiftName,
        MangledName = "$sN",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        Subscripts = new List<SubscriptDecl>(),
        GenericParameters = new List<GenericArgumentDecl>(),
        Conformances = new List<TypeConformance>(),
        ParentDecl = moduleDecl,
        ModuleDecl = moduleDecl,
        IsFrozen = true,
        MetadataAccessor = "$sMa",
    };

    private static ProtocolDecl CreateProtocolDecl(string name, SwiftTypeName swiftName, ModuleDecl moduleDecl) => new()
    {
        Name = name,
        SwiftTypeName = swiftName,
        MangledName = "$sN",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        Subscripts = new List<SubscriptDecl>(),
        GenericParameters = new List<GenericArgumentDecl>(),
        ParentDecl = moduleDecl,
        ModuleDecl = moduleDecl,
    };
}
