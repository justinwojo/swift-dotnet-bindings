// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// A nested type whose C# leaf equals its container's (<c>struct Outer { final class outer {} }</c>)
/// is CS0542 in every class-projected container, so the nested-type pre-pass renames the nested
/// type with the kind-aware suffix. The rule must give the same name in every SDK copy: it reads
/// the container's leaf, the nested type's kind, its sibling nested types and its own members, and
/// never the container's members, which yield to the renamed type instead.
/// </summary>
public class NestedTypeEnclosingNameTests
{
    [Theory]
    [InlineData("struct", "outer", "struct", "Outer.OuterInfo")]
    [InlineData("struct", "Outer", "class", "Outer.OuterInfo")]
    [InlineData("class", "outer", "enum", "Outer.OuterKind")]
    [InlineData("namespace", "outer", "struct", "Outer.OuterInfo")]
    [InlineData("payload", "Outer", "struct", "Outer.OuterInfo")]
    [InlineData("facade", "Outer", "struct", "Outer.OuterInfo")]
    public void PrecomputeNestedTypeRenames_NestedTypeNamedLikeItsContainer_TakesTheKindSuffix(
        string containerKind, string nestedSwiftName, string nestedKind, string expected)
    {
        var fixture = new Fixture(containerKind);
        var nested = fixture.AddNested(nestedSwiftName, nestedKind);

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);

        Assert.Equal(expected, fixture.CSharpName(nested));
    }

    [Fact]
    public void PrecomputeNestedTypeRenames_NestedTypeNotNamedLikeItsContainer_KeepsItsName()
    {
        var fixture = new Fixture("struct");
        var nested = fixture.AddNested("Inner", "struct");

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);

        Assert.Equal("Outer.Inner", fixture.CSharpName(nested));
    }

    [Fact]
    public void PrecomputeNestedTypeRenames_RenamedNestedType_CarriesItsDescendants()
    {
        var fixture = new Fixture("struct");
        var nested = fixture.AddNested("outer", "class");
        var deep = fixture.AddNested("Deep", "struct", parent: nested);

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);

        Assert.Equal("Outer.OuterInfo.Deep", fixture.CSharpName(deep));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrecomputeNestedTypeRenames_ContainerGainingAMemberOnTheNewLeaf_TheMemberYields(bool withMember)
    {
        // A newer SDK adding `var outerInfo: Int` to `Outer` must not move `Outer.OuterInfo`, which
        // every older copy's consumer was compiled against: the added property yields instead.
        var fixture = new Fixture("struct");
        var nested = fixture.AddNested("outer", "class");
        if (withMember)
            fixture.AddProperty(fixture.Container, "outerInfo");

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);

        Assert.Equal("Outer.OuterInfo", fixture.CSharpName(nested));
        if (withMember)
            Assert.Equal($"OuterInfo{NameCollisionPolicy.MemberValueSuffix}",
                NameProvider.ComputePropertyRenames(fixture.Container, fixture.Database)["OuterInfo"]);
    }

    [Fact]
    public void PrecomputeNestedTypeRenames_SiblingNestedTypeOnTheNewLeaf_StepsOverIt()
    {
        var fixture = new Fixture("struct");
        var nested = fixture.AddNested("outer", "class");
        var sibling = fixture.AddNested("outerInfo", "struct");

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);

        Assert.Equal("Outer.OuterInfo2", fixture.CSharpName(nested));
        Assert.Equal("Outer.OuterInfo", fixture.CSharpName(sibling));
    }

    [Fact]
    public void PrecomputeNestedTypeRenames_OwnMemberOnTheNewLeaf_StepsOverIt()
    {
        // `Outer.outer` declaring `var outerInfo` cannot become `OuterInfo` (CS0542 on its member).
        var fixture = new Fixture("struct");
        var nested = fixture.AddNested("outer", "class");
        fixture.AddProperty(nested, "outerInfo");

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);

        Assert.Equal("Outer.OuterInfo2", fixture.CSharpName(nested));
    }

    [Fact]
    public void PrecomputeNestedTypeRenames_SpiNestedTypeNamedLikeItsContainer_IsLeftAlone()
    {
        var fixture = new Fixture("struct");
        var nested = fixture.AddNested("outer", "class", spi: true);

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);

        Assert.Equal("Outer.Outer", fixture.CSharpName(nested));
    }

    [Fact]
    public void CaseOnlyRenameOfTheContainer_StepsOverItsRenamedNestedType()
    {
        // `struct Outer` loses a case-only tie to the caseless enum `OUTER` and moves to
        // `OuterInfo`, the leaf its own nested `outer` already took: it steps to `OuterInfo2`.
        var fixture = new Fixture("struct");
        var nested = fixture.AddNested("outer", "class");
        var upper = fixture.AddTopLevel("OUTER", "namespace");
        fixture.AddNested("Mode", "struct", parent: upper);

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);
        CaseOnlyCollisionPass.Precompute(fixture.Module, fixture.Database);

        Assert.Equal("OuterInfo2", fixture.CSharpName(fixture.Container));
        Assert.Equal("OuterInfo2.OuterInfo", fixture.CSharpName(nested));
    }

    [Fact]
    public void CaseNamedLikeTheEnum_KeepsItsRenameWhenANestedTypeOfThatNameIsRenamed()
    {
        // `enum Outer { case outer(Int32); struct Outer }`: the nested type moves to `OuterInfo`,
        // and the case's factory still may not be `Outer` inside class `Outer` (CS0542).
        var fixture = new Fixture("payload");
        fixture.AddCase((EnumDecl)fixture.Container, "outer", payload: true);
        var nested = fixture.AddNested("Outer", "struct");

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);

        Assert.Equal("Outer.OuterInfo", fixture.CSharpName(nested));
        Assert.Equal($"Outer{NameCollisionPolicy.MemberValueSuffix}",
            NameProvider.ComputePropertyRenames(fixture.Container, fixture.Database)["Outer"]);
    }

    [Theory]
    [InlineData(false, "Outer.OuterInfo")]
    [InlineData(true, "Outer.OuterInfo2")]
    public void CaseOnlyPropertyPair_OnTheRenamedLeaf_EveryNameStaysDistinct(bool withSibling, string expected)
    {
        // `outerInfo` and `OuterInfo` both project onto the leaf the nested `outer` takes. The
        // type keeps it (container members yield), and the two properties land on two other names;
        // with a sibling `outerInfo` type the nested type takes `OuterInfo2`, the name the
        // case-only loser would otherwise be stamped with.
        var fixture = new Fixture("struct");
        var nested = fixture.AddNested("outer", "class");
        if (withSibling)
            fixture.AddNested("outerInfo", "struct");
        fixture.AddProperty(fixture.Container, "outerInfo");
        fixture.AddProperty(fixture.Container, "OuterInfo");

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);
        CaseOnlyCollisionPass.Precompute(fixture.Module, fixture.Database);

        Assert.Equal(expected, fixture.CSharpName(nested));
        var renames = NameProvider.ComputePropertyRenames(fixture.Container, fixture.Database);
        var names = fixture.Container.Properties
            .Select(p => NameProvider.GetFinalMemberName(NameProvider.GetPropertyName(p, fixture.Container), renames))
            .Concat(fixture.Container.Types.Select(t => fixture.CSharpName(t)["Outer.".Length..]))
            .ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void CaseOnlyPropertyPairOfTheRenamedType_StepsOverItsNewName()
    {
        // `Outer.outer` declaring `outerInfo` and `OuterInfo` takes `OuterInfo2`; the case-only
        // loser of its two properties may not be stamped `OuterInfo2` inside it (CS0542).
        var fixture = new Fixture("struct");
        var nested = fixture.AddNested("outer", "struct");
        fixture.AddProperty(nested, "outerInfo");
        fixture.AddProperty(nested, "OuterInfo");

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);
        CaseOnlyCollisionPass.Precompute(fixture.Module, fixture.Database);

        Assert.Equal("Outer.OuterInfo2", fixture.CSharpName(nested));
        var renames = NameProvider.ComputePropertyRenames(nested, fixture.Database);
        Assert.DoesNotContain("OuterInfo2", nested.Properties
            .Select(p => NameProvider.GetFinalMemberName(NameProvider.GetPropertyName(p, nested), renames)));
    }

    [Fact]
    public void CaseOnlyPropertyPairOfAnUnrenamedType_KeepsTheShippedStamp()
    {
        // `Outer2` declaring `outer` and `Outer`: the loser has always been stamped `Outer2`,
        // which the enclosing-type rule then emits as `Outer2Value`. The renamed-type guard above
        // must not move it.
        var fixture = new Fixture("struct");
        var meter = fixture.AddTopLevel("Outer2", "struct");
        fixture.AddProperty(meter, "outer");
        fixture.AddProperty(meter, "Outer");

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);
        CaseOnlyCollisionPass.Precompute(fixture.Module, fixture.Database);

        Assert.Equal("Outer2", Assert.Single(meter.Properties.Select(p => p.CaseDisambiguatedName).OfType<string>()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SkippedSpiCase_DoesNotMoveAPublicCaseYieldingToTheRenamedNestedType(bool withSpiCase)
    {
        // A RawRepresentable enum's `@_spi` payload-free case emits no member, so a newer SDK
        // adding `@_spi case outerKindValue` must not push the public `outerKind`, which yields to
        // the nested `Outer` renamed `OuterKind`, off `OuterKindValue`.
        var fixture = new Fixture("enum");
        var container = (EnumDecl)fixture.Container;
        container.RawValueTypeName = "Swift.Int32";
        fixture.AddNested("Outer", "enum");
        fixture.AddCase(container, "outerKind");
        if (withSpiCase)
            fixture.AddCase(container, "outerKindValue", spi: true);

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);

        Assert.Equal($"OuterKind{NameCollisionPolicy.MemberValueSuffix}",
            NameProvider.ComputePropertyRenames(fixture.Container, fixture.Database)["OuterKind"]);
    }

    [Fact]
    public void SwiftDeclarationRecord_NamesTheSwiftTypeBehindTheRenamedLeaf_InEachSdkShape()
    {
        // The older SDK's `Outer.outer` is `Outer.OuterInfo`; a newer SDK adding the sibling
        // `outerInfo` gives that C# name to the sibling and moves `outer` to `OuterInfo2`. The two
        // copies agree on every C# name and differ only in the Swift declaration behind one of
        // them, which the record names, so the package merge can refuse to combine them.
        string? Behind(bool newer, string csharpPath, out string? member)
        {
            var fixture = new Fixture("struct");
            var nested = fixture.AddNested("outer", "class");
            fixture.AddProperty(nested, "ping");
            // The sibling has no member: only the walk over every emitted type records it.
            if (newer)
                fixture.AddNested("outerInfo", "class");
            NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);
            var context = new ModuleEmissionContext();
            foreach (var type in fixture.Container.Types)
            {
                if (type.Properties.SingleOrDefault(p => p.Name == "ping") is not { } ping)
                    continue;
                context.RecordApiManifestEntry(
                    ModuleEmissionContext.BuildPropertyApiManifestKey(type, "Ping", fixture.Database), "sym", ping, fixture.Database);
            }
            SwiftDeclarationMapEmitter.RecordTypes(fixture.Module, context, fixture.Database);
            context.SwiftMemberDeclarations.TryGetValue(csharpPath + ".Ping", out member);
            return context.SwiftTypeDeclarations.GetValueOrDefault(csharpPath);
        }

        Assert.Equal("type TestModule.Outer.outer", Behind(newer: false, "Outer.OuterInfo", out var olderPing));
        Assert.Equal("var TestModule.Outer.outer.ping", olderPing);
        Assert.Equal("type TestModule.Outer.outerInfo", Behind(newer: true, "Outer.OuterInfo", out var newerPing));
        Assert.Null(newerPing);
        Assert.Equal("type TestModule.Outer.outer", Behind(newer: true, "Outer.OuterInfo2", out var movedPing));
        Assert.Equal("var TestModule.Outer.outer.ping", movedPing);
        Assert.Equal("type TestModule.Outer", Behind(newer: true, "Outer", out _));
    }

    [Fact]
    public void SwiftDeclarationRecord_LeavesOutAForeignTypeThisModuleOnlyConformsToAProtocol()
    {
        // `extension String: P {}` brings the foreign String into the module's types, and its
        // handler counts it emitted, but the binding declares no C# type at its path, nor does a
        // member the extension adds, which is declared in an extensions class and records its Swift
        // parent along with itself. A foreign type whose extension nests a type is the host of that
        // type and keeps its entry.
        var fixture = new Fixture("struct");
        var foreignTypes = new ModuleTypeDatabase("Foreign", "/tmp/Foreign.dylib");
        TypeDecl AddForeign(string name)
        {
            var decl = fixture.CreateForeign("Foreign", name);
            decl.ParentDecl = fixture.Module;
            fixture.Module.Types.Add(decl);
            foreignTypes.RegisterType(decl.SwiftTypeName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Foreign", name),
                SwiftTypeName = decl.SwiftTypeName,
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
            });
            return decl;
        }
        var conformedOnly = AddForeign("Conformed");
        var host = AddForeign("Host");
        var hosted = fixture.CreateForeign("Foreign", "Hosted");
        hosted.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foreign.Host.Hosted");
        hosted.ParentDecl = host;
        host.Types.Add(hosted);
        foreignTypes.RegisterType(hosted.SwiftTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Foreign", "Host.Hosted"),
            SwiftTypeName = hosted.SwiftTypeName,
            MetadataAccessor = "$sMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct,
        });
        fixture.Database.AddModuleDatabase(foreignTypes);

        var context = new ModuleEmissionContext();
        fixture.AddProperty(conformedOnly, "ping");
        context.RecordSwiftDeclarationAt("ConformedTestModuleExtensions", "Ping", null, conformedOnly.Properties[0], fixture.Database);
        ReportCollector.Start(fixture.Module);
        try
        {
            ReportCollector.RecordTypeEmitted(fixture.Container);
            ReportCollector.RecordTypeEmitted(conformedOnly);
            ReportCollector.RecordTypeEmitted(host);
            ReportCollector.RecordTypeEmitted(hosted);
            SwiftDeclarationMapEmitter.RecordTypes(fixture.Module, context, fixture.Database);
        }
        finally
        {
            ReportCollector.Reset();
        }

        Assert.DoesNotContain(context.SwiftTypeDeclarations, t => t.Value == "type Foreign.Conformed");
        Assert.Contains(context.SwiftMemberDeclarations, m => m.Key == "ConformedTestModuleExtensions.Ping");
        Assert.Contains(context.SwiftTypeDeclarations, t => t.Value == "type Foreign.Host");
        Assert.Contains(context.SwiftTypeDeclarations, t => t.Value == "type Foreign.Host.Hosted");
        Assert.Contains(context.SwiftTypeDeclarations, t => t.Value == "type TestModule.Outer");
    }

    [Fact]
    public void SwiftDeclarationRecord_KeysANestedProtocolByItsEmittedNesting_ApartFromATopLevelOneOfTheSameName()
    {
        // `Outer.Listener` emits as the nested interface `Outer.IListener`, while the type database
        // names every protocol's interface by its leaf (`IListener`). Keyed by that leaf, a module
        // with a top-level `Listener` too would write one key for both (last write wins), and the
        // merge would compare the wrong declarations.
        var fixture = new Fixture("class");
        ProtocolDecl Protocol(TypeDecl? container)
        {
            var swiftName = SwiftTypeName.FromModuleQualifiedName(container is null ? "TestModule.Listener" : $"{container.SwiftTypeName}.Listener");
            var protocol = TestDecls.Protocol("TestModule", "Listener") with { SwiftTypeName = swiftName };
            protocol.ParentDecl = (BaseDecl?)container ?? fixture.Module;
            protocol.ModuleDecl = fixture.Module;
            if (container is null) fixture.Module.Protocols.Add(protocol); else container.Types.Add(protocol);
            fixture.RegisterInterface(protocol, "IListener");
            var method = TestDecls.Method("onEvent", parameters: [TestDecls.Param("value", new NamedTypeSpec("Swift.Int32"))], module: "TestModule");
            method.ParentDecl = protocol;
            method.ModuleDecl = fixture.Module;
            protocol.Methods.Add(method);
            return protocol;
        }
        var nested = Protocol(fixture.Container);
        var topLevel = Protocol(null);

        var context = new ModuleEmissionContext();
        foreach (var protocol in new[] { nested, topLevel })
            context.RecordSwiftDeclaration(ModuleEmissionContext.BuildApiManifestKey(protocol, "OnEvent", "OnEvent(int)", fixture.Database),
                protocol.Methods[0], fixture.Database);

        Assert.Equal("func TestModule.Outer.Listener.onEvent(value:)", context.SwiftMemberDeclarations["Outer.IListener.OnEvent(int)"]);
        Assert.Equal("func TestModule.Listener.onEvent(value:)", context.SwiftMemberDeclarations["IListener.OnEvent(int)"]);
        Assert.Equal("type TestModule.Outer.Listener", context.SwiftTypeDeclarations["Outer.IListener"]);
        Assert.Equal("type TestModule.Listener", context.SwiftTypeDeclarations["IListener"]);
    }

    [Fact]
    public void SwiftDeclarationRecord_KeepsOnlyItsOwnModulesTypes_WhenAMemberStandsForAnotherModulesDeclaration()
    {
        // A key-path factory this module emits stands for a dependency's initializer, and recording
        // a member records its Swift parents: the dependency's type would be written into this
        // module's record under a C# path this module's assembly does not declare.
        var fixture = new Fixture("class");
        var foreign = fixture.CreateForeign("OtherModule", "EntityProperty");
        var init = TestDecls.Method("init", module: "OtherModule");
        init.ParentDecl = foreign;
        foreign.Methods.Add(init);

        var context = new ModuleEmissionContext();
        context.RecordSwiftTypeDeclaration(fixture.Container, fixture.Database);
        context.RecordSwiftDeclarationAt("OuterEntityPropertyFactory", "Create", new[] { "string" }, init, fixture.Database);
        Assert.Contains(context.SwiftTypeDeclarations, t => t.Value == "type OtherModule.EntityProperty");

        context.DropForeignTypeDeclarations("TestModule");

        Assert.Equal("type TestModule.Outer", Assert.Single(context.SwiftTypeDeclarations).Value);
        Assert.True(context.SwiftMemberDeclarations.ContainsKey("OuterEntityPropertyFactory.Create(string)"));
    }

    // A Swift type named like a member the generator adds to its C# type (the payload handle,
    // Dispose(), a class-projected enum's CaseTag and Tag, a buffer-backed struct's Buffer and
    // PayloadBuffer) was CS0102 against its container or CS0542 against itself, and the module was
    // refused. Those members never yield, so the type takes the kind-aware suffix.
    [Theory]
    [InlineData("payload", "Payload", "struct", "Outer.PayloadInfo")]
    [InlineData("payload", "Tag", "enum", "Outer.TagKind")]
    [InlineData("payload", "CaseTag", "struct", "Outer.CaseTagInfo")]
    [InlineData("payload", "Dispose", "struct", "Outer.DisposeInfo")]
    [InlineData("class", "Payload", "struct", "Outer.PayloadInfo")]
    [InlineData("class", "Dispose", "struct", "Outer.DisposeInfo")]
    [InlineData("struct", "Dispose", "struct", "Outer.DisposeInfo")]
    [InlineData("managed", "Buffer", "struct", "Outer.BufferInfo")]
    [InlineData("managed", "PayloadBuffer", "struct", "Outer.PayloadBufferInfo")]
    // A class-projected type named like its own handle collides whatever holds it.
    [InlineData("namespace", "Payload", "class", "Outer.PayloadInfo")]
    [InlineData("namespace", "Dispose", "class", "Outer.DisposeInfo")]
    public void PrecomputeNestedTypeRenames_NestedTypeNamedLikeASynthesizedMember_TakesTheKindSuffix(
        string containerKind, string nestedSwiftName, string nestedKind, string expected)
    {
        var fixture = new Fixture(containerKind);
        var nested = fixture.AddNested(nestedSwiftName, nestedKind);

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);

        Assert.Equal(expected, fixture.CSharpName(nested));
    }

    [Theory]
    // A value struct carries only Dispose, so a Payload in it or of its own shape is free.
    [InlineData("struct", "Payload", "struct")]
    [InlineData("namespace", "Payload", "struct")]
    // Buffer and Tag belong to other projections.
    [InlineData("class", "Buffer", "struct")]
    // An enum named Tag keeps its name; its discriminator is the member that dodges (TagValue).
    [InlineData("struct", "Tag", "enum")]
    [InlineData("namespace", "Tag", "payload")]
    public void PrecomputeNestedTypeRenames_NameNoSynthesizedMemberTakes_IsKept(string containerKind, string nestedSwiftName, string nestedKind)
    {
        var fixture = new Fixture(containerKind);
        var nested = fixture.AddNested(nestedSwiftName, nestedKind);

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);

        Assert.Equal($"Outer.{nestedSwiftName}", fixture.CSharpName(nested));
    }

    [Theory]
    [InlineData("class", "Payload", "PayloadInfo")]
    [InlineData("class", "Dispose", "DisposeInfo")]
    [InlineData("managed", "Buffer", "BufferInfo")]
    [InlineData("payload", "Payload", "PayloadKind")]
    [InlineData("payload", "CaseTag", "CaseTagKind")]
    [InlineData("struct", "Payload", "Payload")]
    public void PrecomputeNestedTypeRenames_TopLevelTypeNamedLikeItsOwnSynthesizedMember_TakesTheKindSuffix(
        string kind, string swiftName, string expected)
    {
        var fixture = new Fixture("struct");
        var type = fixture.AddTopLevel(swiftName, kind);

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);

        Assert.Equal(expected, fixture.CSharpName(type));
    }

    [Fact]
    public void PrecomputeNestedTypeRenames_SynthesizedMemberRename_StepsOverASiblingAndCarriesDescendants()
    {
        var fixture = new Fixture("payload");
        var payload = fixture.AddNested("Payload", "struct");
        var deep = fixture.AddNested("Deep", "struct", parent: payload);
        fixture.AddNested("PayloadInfo", "struct");

        NameProvider.PrecomputeNestedTypeRenames(fixture.Module, fixture.Database);

        Assert.NotEqual("Outer.PayloadInfo", fixture.CSharpName(payload));
        Assert.StartsWith("Outer.PayloadInfo", fixture.CSharpName(payload));
        Assert.Equal($"{fixture.CSharpName(payload)}.Deep", fixture.CSharpName(deep));
    }

    private sealed class Fixture
    {
        public TypeDatabase Database { get; } = new();
        public ModuleDecl Module { get; }
        public TypeDecl Container { get; }
        private readonly ModuleTypeDatabase _types = new("TestModule", "/tmp/TestModule.dylib");
        private bool _added;

        public Fixture(string containerKind)
        {
            Module = new ModuleDecl
            {
                Name = "TestModule",
                Properties = new List<PropertyDecl>(),
                Methods = new List<MethodDecl>(),
                Types = new List<TypeDecl>(),
                Dependencies = new List<string>(),
                Protocols = new List<ProtocolDecl>(),
                ParentDecl = null,
                ModuleDecl = null,
            };
            Container = AddTopLevel("Outer", containerKind);
        }

        public TypeDecl AddTopLevel(string swiftName, string kind)
        {
            var decl = Create(kind, swiftName, SwiftTypeName.FromModuleQualifiedName($"TestModule.{swiftName}"));
            decl.ParentDecl = Module;
            Module.Types.Add(decl);
            Register(decl, NameProvider.GetNaturalTypeLeafName(decl), kind == "managed");
            return decl;
        }

        public TypeDecl AddNested(string swiftName, string kind, TypeDecl? parent = null, bool spi = false)
        {
            parent ??= Container;
            var decl = Create(kind, swiftName, SwiftTypeName.FromModuleQualifiedName($"{parent.SwiftTypeName}.{swiftName}"));
            decl.ParentDecl = parent;
            decl.IsSpiProtected = spi;
            parent.Types.Add(decl);
            Database.TryGetTypeRecord(parent.SwiftTypeName, out var parentRecord);
            Register(decl, $"{parentRecord!.CSharpTypeName.Name}.{NameProvider.GetNaturalTypeLeafName(decl)}", kind == "managed");
            return decl;
        }

        public void AddProperty(TypeDecl owner, string name) => owner.Properties.Add(new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = owner is EnumDecl { Cases.Count: 0 },
            HasStorage = true,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = owner,
            ModuleDecl = Module,
        });

        public void AddCase(EnumDecl owner, string name, bool payload = false, bool spi = false)
            => owner.Cases.Add(new EnumCaseDecl
            {
                Name = name, MangledName = "$sN", ParentDecl = owner, ModuleDecl = Module, IsSpiProtected = spi,
                AssociatedValues = payload ? new List<TypeSpec> { new NamedTypeSpec("Swift.Int32") } : new List<TypeSpec>(),
            });

        public string CSharpName(TypeDecl decl)
        {
            Assert.True(Database.TryGetTypeRecord(decl.SwiftTypeName, out var record));
            return record!.CSharpTypeName.Name;
        }

        /// <summary>Registers <paramref name="protocol"/> as the type database does: by its interface's leaf.</summary>
        public void RegisterInterface(ProtocolDecl protocol, string interfaceName) => Register(protocol, interfaceName);

        // A "managed" struct is a frozen struct holding a reference, projected as a class over a Buffer.
        private void Register(TypeDecl decl, string csharpName, bool managed = false)
        {
            _types.RegisterType(decl.SwiftTypeName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", csharpName),
                SwiftTypeName = decl.SwiftTypeName,
                MetadataAccessor = "$sMa",
                Flags = managed ? TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement : TypeRecordFlags.Frozen,
                Kind = decl switch { ProtocolDecl => TypeRecordKind.Protocol, EnumDecl => TypeRecordKind.Enum, ClassDecl => TypeRecordKind.Class, _ => TypeRecordKind.Struct },
            });
            if (!_added)
            {
                Database.AddModuleDatabase(_types);
                _added = true;
            }
        }

        /// <summary>A struct of another module, as a dependency's declaration this module's members can stand for.</summary>
        public TypeDecl CreateForeign(string module, string name)
        {
            var decl = Create("struct", name, SwiftTypeName.FromModuleQualifiedName($"{module}.{name}"));
            decl.ModuleDecl = new ModuleDecl
            {
                Name = module, Properties = new List<PropertyDecl>(), Methods = new List<MethodDecl>(), Types = new List<TypeDecl>(),
                Dependencies = new List<string>(), Protocols = new List<ProtocolDecl>(), ParentDecl = null, ModuleDecl = null,
            };
            return decl;
        }

        private TypeDecl Create(string kind, string name, SwiftTypeName swiftName)
        {
            TypeDecl decl = kind switch
            {
                "class" => new ClassDecl
                {
                    Name = name, SwiftTypeName = swiftName, MangledName = "$sN", ParentDecl = null, ModuleDecl = Module,
                    Properties = new List<PropertyDecl>(), Methods = new List<MethodDecl>(), Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(), Subscripts = new List<SubscriptDecl>(),
                    GenericParameters = new List<GenericArgumentDecl>(), Conformances = new List<TypeConformance>(),
                },
                "enum" or "namespace" or "payload" => new EnumDecl
                {
                    Name = name, SwiftTypeName = swiftName, MangledName = "$sN", ParentDecl = null, ModuleDecl = Module,
                    Properties = new List<PropertyDecl>(), Methods = new List<MethodDecl>(), Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(), Subscripts = new List<SubscriptDecl>(),
                    GenericParameters = new List<GenericArgumentDecl>(), Conformances = new List<TypeConformance>(),
                    Cases = new List<EnumCaseDecl>(), IsFrozen = true, MetadataAccessor = "$sMa",
                },
                _ => new StructDecl
                {
                    Name = name, SwiftTypeName = swiftName, MangledName = "$sN", ParentDecl = null, ModuleDecl = Module,
                    Properties = new List<PropertyDecl>(), Methods = new List<MethodDecl>(), Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(), Subscripts = new List<SubscriptDecl>(),
                    GenericParameters = new List<GenericArgumentDecl>(), Conformances = new List<TypeConformance>(),
                    IsFrozen = true, MetadataAccessor = "$sMa",
                },
            };
            if (kind is "enum" or "payload")
            {
                var enumDecl = (EnumDecl)decl;
                enumDecl.Cases.Add(new EnumCaseDecl { Name = "a", MangledName = "$sN", ParentDecl = enumDecl, ModuleDecl = Module,
                    AssociatedValues = kind == "payload" ? new List<TypeSpec> { new NamedTypeSpec("Swift.Int") } : new List<TypeSpec>() });
                enumDecl.Cases.Add(new EnumCaseDecl { Name = "b", MangledName = "$sN", ParentDecl = enumDecl, ModuleDecl = Module });
            }
            if (kind == "struct")
                ((StructDecl)decl).Properties.Add(new PropertyDecl
                {
                    Name = "x", SwiftTypeSpec = new NamedTypeSpec("Swift.Int"), IsStatic = false, HasStorage = true,
                    Accessors = new List<AccessorDecl>(), ParentDecl = decl, ModuleDecl = Module,
                });
            return decl;
        }
    }
}
