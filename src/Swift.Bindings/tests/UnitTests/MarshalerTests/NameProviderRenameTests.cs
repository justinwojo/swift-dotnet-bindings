// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Regression tests for NameProvider property rename logic.
/// Validates that ComputePropertyRenames correctly computes member renames
/// without modifying TypeDatabase records.
/// </summary>
public class NameProviderRenameTests
{
    #region ComputePropertyRenamesForNestedTypeCollisions Tests

    [Fact]
    public void ComputePropertyRenamesForNestedTypeCollisions_NoCollision_ReturnsEmpty()
    {
        var memberNames = new[] { "Name", "Value" };
        var nestedTypeNames = new[] { "Settings", "Options" };

        var renames = NameProvider.ComputePropertyRenamesForNestedTypeCollisions(memberNames, nestedTypeNames);

        Assert.Empty(renames);
    }

    [Fact]
    public void ComputePropertyRenamesForNestedTypeCollisions_ValueSuffixAlreadyExists_UsesIncrementingSuffix()
    {
        // Member "Cache" collides with nested type "Cache", but "CacheValue" already exists as a member.
        // The rename should fall back to "CacheValue2" to avoid a duplicate.
        var memberNames = new[] { "Cache", "CacheValue" };
        var nestedTypeNames = new[] { "Cache" };

        var renames = NameProvider.ComputePropertyRenamesForNestedTypeCollisions(memberNames, nestedTypeNames);

        Assert.Single(renames);
        Assert.Equal("CacheValue2", renames["Cache"]);
    }

    [Fact]
    public void ComputePropertyRenamesForNestedTypeCollisions_ValueSuffixIsNestedType_UsesIncrementingSuffix()
    {
        // Member "Foo" collides with nested type "Foo", and "FooValue" also exists as a nested type.
        var memberNames = new[] { "Foo" };
        var nestedTypeNames = new[] { "Foo", "FooValue" };

        var renames = NameProvider.ComputePropertyRenamesForNestedTypeCollisions(memberNames, nestedTypeNames);

        Assert.Single(renames);
        Assert.Equal("FooValue2", renames["Foo"]);
    }

    [Fact]
    public void ComputePropertyRenamesForNestedTypeCollisions_TwoCollisions_RenamesBothIndependently()
    {
        var memberNames = new[] { "Cache", "Name" };
        var nestedTypeNames = new[] { "Cache", "Name" };

        var renames = NameProvider.ComputePropertyRenamesForNestedTypeCollisions(memberNames, nestedTypeNames);

        Assert.Equal(2, renames.Count);
        Assert.Equal("CacheValue", renames["Cache"]);
        Assert.Equal("NameValue", renames["Name"]);
    }

    [Fact]
    public void ComputePropertyRenamesForNestedTypeCollisions_MixedTypeRenameAndNon_RenamesOnlyUnresolved()
    {
        // "Configuration" was type-renamed, but "Cache" was not → "Cache" still needs property rename.
        var memberNames = new[] { "Configuration", "Cache" };
        var nestedTypeNames = new[] { "Configuration", "Cache" };
        var typeRenameNames = new HashSet<string> { "Configuration" };

        var renames = NameProvider.ComputePropertyRenamesForNestedTypeCollisions(
            memberNames, nestedTypeNames, typeRenameNames);

        Assert.Single(renames);
        Assert.Equal("CacheValue", renames["Cache"]);
        Assert.False(renames.ContainsKey("Configuration"));
    }

    [Fact]
    public void ComputePropertyRenamesForNestedTypeCollisions_CaseAndPropertySharingAName_TakeOneRename()
    {
        // `case payload` beside `var payload`: the name appears twice, and both members read the
        // one rename, so the second visit must not push it to a numeric suffix.
        var renames = NameProvider.ComputePropertyRenamesForNestedTypeCollisions(
            new[] { "Payload", "Data", "Payload" }, Array.Empty<string>(),
            synthesizedMemberNames: new[] { "Payload", "Tag" });

        Assert.Single(renames);
        Assert.Equal("PayloadValue", renames["Payload"]);
    }

    [Fact]
    public void ComputePropertyRenamesForNestedTypeCollisions_SynthesizedMember_RenamesEvenWhenTheNestedTypeWasRenamed()
    {
        // `struct Payload` renamed to PayloadInfo for `var payload: Payload` clears the nested
        // type, but the synthesized `Payload` handle still holds the name and never yields.
        var renames = NameProvider.ComputePropertyRenamesForNestedTypeCollisions(
            new[] { "Payload", "Configuration" }, new[] { "Payload", "Configuration" },
            typeRenameNames: new HashSet<string> { "Payload", "Configuration" },
            synthesizedMemberNames: new[] { "Payload" });

        Assert.Single(renames);
        Assert.Equal("PayloadValue", renames["Payload"]);
    }

    #endregion

    #region GetTypeSpecLeafName Tests

    [Theory]
    [InlineData("Configuration", "Configuration")]
    [InlineData("TestModule.Service", "Service")]
    public void GetTypeSpecLeafName_NamedType_ReturnsLeaf(string type, string leaf)
    {
        Assert.Equal(leaf, NameProvider.GetTypeSpecLeafName(new NamedTypeSpec(type)));
    }

    [Fact]
    public void GetTypeSpecLeafName_UnwrapsOptionalAndFollowsInnerTypeChain()
    {
        var nested = new NamedTypeSpec("TestModule.Service") { InnerType = new NamedTypeSpec("Configuration") };
        Assert.Equal("Configuration", NameProvider.GetTypeSpecLeafName(nested));
        Assert.Equal("Configuration", NameProvider.GetTypeSpecLeafName(new NamedTypeSpec("Swift.Optional", nested)));
    }

    [Fact]
    public void GetTypeSpecLeafName_NonNamedType_ReturnsNull()
    {
        var typeSpec = new TupleTypeSpec();
        Assert.Null(NameProvider.GetTypeSpecLeafName(typeSpec));
    }

    #endregion

    #region Generated infrastructure members (Payload, PayloadBuffer, Buffer, Dispose)

    /// <summary>
    /// A projected type carries members of its own beside the Swift ones, by its projection shape.
    /// A Swift property spelled like one of them took the same C# name (CS0102), and the C# verify
    /// loop then withdrew it, or the type. The property takes the "Value" rename instead; a name the
    /// shape does not synthesize keeps its spelling.
    /// </summary>
    [Theory]
    [InlineData("buffer-struct", "payload,payloadBuffer,buffer,dispose,swiftHandle", "Payload,PayloadBuffer,Buffer,Dispose")]
    [InlineData("opaque-struct", "payload,buffer,dispose", "Payload,Dispose")]
    [InlineData("value-struct", "payload,dispose", "Dispose")]
    [InlineData("class", "payload,buffer,dispose", "Payload,Dispose")]
    [InlineData("objc-class", "payload,dispose", "")]
    public void ComputePropertyRenames_InfrastructureMemberName_TakesTheValueRename(string shape, string properties, string renamed)
    {
        var (decl, db) = CreateInfrastructureShape(shape, properties.Split(','));

        var renames = NameProvider.ComputePropertyRenames(decl, db);

        var expected = renamed.Length == 0 ? Array.Empty<string>() : renamed.Split(',');
        foreach (var property in properties.Split(','))
        {
            var pascal = char.ToUpperInvariant(property[0]) + property[1..];
            if (expected.Contains(pascal))
                Assert.Equal(pascal + "Value", renames.GetValueOrDefault(pascal));
            else
                Assert.False(renames.ContainsKey(pascal), $"{shape}: '{pascal}' is not synthesized on this shape and keeps its name");
        }
    }

    /// <summary>
    /// A method projecting onto a synthesized member (<c>payload(prefix:)</c> beside the
    /// <c>Payload</c> handle) has to see it among its siblings to take the method rename.
    /// <c>Dispose</c> stays out: a method projecting onto it already takes the inherited-method rename.
    /// </summary>
    [Theory]
    [InlineData("buffer-struct", "Payload,PayloadBuffer,Buffer")]
    [InlineData("opaque-struct", "Payload")]
    [InlineData("class", "Payload")]
    public void BuildSiblingMemberNames_IncludesTheSynthesizedMembers(string shape, string synthesized)
    {
        var (decl, db) = CreateInfrastructureShape(shape, Array.Empty<string>());

        var siblings = NameProvider.BuildSiblingMemberNames(decl, db);

        foreach (var name in synthesized.Split(','))
            Assert.Contains(name, siblings);
        Assert.DoesNotContain("Dispose", siblings);
    }

    [Fact]
    public void BuildSiblingMemberNames_ValueStructAndObjCClass_AddNothing()
    {
        var (valueStruct, valueDb) = CreateInfrastructureShape("value-struct", Array.Empty<string>());
        var (objcClass, objcDb) = CreateInfrastructureShape("objc-class", Array.Empty<string>());

        Assert.DoesNotContain("Payload", NameProvider.BuildSiblingMemberNames(valueStruct, valueDb));
        Assert.DoesNotContain("Payload", NameProvider.BuildSiblingMemberNames(objcClass, objcDb));
    }

    private static (TypeDecl Decl, TypeDatabase Db) CreateInfrastructureShape(string shape, string[] propertyNames)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = "TestModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };
        var swiftName = SwiftTypeName.FromModuleQualifiedName("TestModule.Envelope");
        var properties = propertyNames.Select(name => new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = false,
            HasStorage = true,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = null,
            ModuleDecl = moduleDecl,
        }).ToList();

        TypeDecl decl;
        TypeRecordFlags flags;
        TypeRecordKind kind;
        switch (shape)
        {
            case "class":
            case "objc-class":
                decl = new ClassDecl
                {
                    Name = "Envelope",
                    SwiftTypeName = swiftName,
                    MangledName = "$sN",
                    Properties = properties,
                    Methods = new List<MethodDecl>(),
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    GenericParameters = new List<GenericArgumentDecl>(),
                    Conformances = new List<TypeConformance>(),
                    ParentDecl = moduleDecl,
                    ModuleDecl = moduleDecl,
                    IsObjCRooted = shape == "objc-class",
                };
                flags = TypeRecordFlags.RequiresMemoryManagement;
                kind = TypeRecordKind.Class;
                break;
            default:
                var structDecl = CreateStructDecl("Envelope", swiftName, moduleDecl);
                structDecl.Properties.AddRange(properties);
                structDecl.ParentDecl = moduleDecl;
                structDecl.IsFrozen = shape != "opaque-struct";
                decl = structDecl;
                flags = shape switch
                {
                    "buffer-struct" => TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                    "value-struct" => TypeRecordFlags.Frozen,
                    _ => TypeRecordFlags.RequiresMemoryManagement,
                };
                kind = TypeRecordKind.Struct;
                break;
        }
        foreach (var property in properties)
            property.ParentDecl = decl;

        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        module.RegisterType(swiftName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Envelope"),
            SwiftTypeName = swiftName,
            MetadataAccessor = "$sMa",
            Flags = flags,
            Kind = kind,
        });
        var db = new TypeDatabase();
        db.AddModuleDatabase(module);
        return (decl, db);
    }

    #endregion

    #region ComputePropertyRenames Tests

    [Fact]
    public void ComputePropertyRenames_PropertyTypeIsNestedType_CascadesRenameToChildren()
    {
        var module = CreateModule();
        var parent = AddStruct(module, "Host");
        var cache = AddStruct(module, "Cache", parent);
        var entry = AddStruct(module, "Entry", cache);
        AddProperty(parent, "cache", NestedTypeSpec(parent, cache));
        var database = CreateDatabase(module, parent, cache, entry);

        NameProvider.PrecomputeNestedTypeRenames(module, database);

        Assert.Empty(NameProvider.ComputePropertyRenames(parent, database));
        Assert.Equal("Host.CacheInfo", RegisteredName(database, cache));
        Assert.Equal("Host.CacheInfo.Entry", RegisteredName(database, entry));
    }

    [Fact]
    public void ComputePropertyRenames_TwoCollisions_AvoidsSecondaryRenameClash()
    {
        // StoreKit's Transaction has properties named for its Offer struct and OfferType enum.
        var module = CreateModule();
        var transaction = AddStruct(module, "Transaction");
        var offer = AddStruct(module, "Offer", transaction);
        var offerType = AddEnum(module, "OfferType", transaction);
        AddProperty(transaction, "offer", NestedTypeSpec(transaction, offer));
        AddProperty(transaction, "offerType", NestedTypeSpec(transaction, offerType));
        var database = CreateDatabase(module, transaction, offer, offerType);

        NameProvider.PrecomputeNestedTypeRenames(module, database);

        Assert.Equal("Transaction.OfferInfo", RegisteredName(database, offer));
        Assert.Equal("Transaction.OfferTypeKind", RegisteredName(database, offerType));
    }

    [Fact]
    public void ComputePropertyRenames_NestedEnumLeafAlreadyEndsInSuffix_DoesNotStutter()
    {
        var module = CreateModule();
        var parent = AddStruct(module, "Container");
        var kind = AddEnum(module, "Kind", parent);
        AddProperty(parent, "kind", NestedTypeSpec(parent, kind));
        var database = CreateDatabase(module, parent, kind);

        NameProvider.PrecomputeNestedTypeRenames(module, database);

        Assert.Equal("Container.Kind2", RegisteredName(database, kind));
    }

    [Fact]
    public void ComputePropertyRenames_CollidingProperty_ReturnsRename_DoesNotModifyTypeDatabase()
    {
        var module = CreateModule();
        var parent = AddStruct(module, "Host");
        var cache = AddStruct(module, "Cache", parent);
        var entry = AddStruct(module, "Entry", cache);
        AddProperty(parent, "cache", new NamedTypeSpec("Swift.Int"));
        var database = CreateDatabase(module, parent, cache, entry);

        var renames = NameProvider.ComputePropertyRenames(parent, database);

        Assert.Single(renames);
        Assert.Equal("CacheValue", renames["Cache"]);
        Assert.Equal("Host.Cache", RegisteredName(database, cache));
        Assert.Equal("Host.Cache.Entry", RegisteredName(database, entry));
    }

    [Fact]
    public void ComputePropertyRenames_NoCollision_ReturnsEmpty_LeavesTypeDatabaseUnchanged()
    {
        var module = CreateModule();
        var parent = AddStruct(module, "Host");
        var settings = AddStruct(module, "Settings", parent);
        AddProperty(parent, "name", new NamedTypeSpec("Swift.String"));
        var database = CreateDatabase(module, parent, settings);

        Assert.Empty(NameProvider.ComputePropertyRenames(parent, database));
        Assert.Equal("Host.Settings", RegisteredName(database, settings));
    }

    #endregion

    #region GetFinalMemberName Tests

    [Fact]
    public void GetFinalMemberName_UsesTheOriginalWhenNoRenameApplies()
    {
        var renames = new Dictionary<string, string> { ["Cache"] = "CacheValue" };
        Assert.Equal("CacheValue", NameProvider.GetFinalMemberName("Cache", renames));
        Assert.Equal("Name", NameProvider.GetFinalMemberName("Name", renames));
        Assert.Equal("Cache", NameProvider.GetFinalMemberName("Cache", null));
    }

    #endregion

    #region GetPropertyName CS0542 Tests

    [Fact]
    public void GetPropertyName_CS0542_PascalCaseMatch_AppendsSuffix()
    {
        // Swift: class Config { var config: String }
        // PascalCase "config" → "Config" collides with containing type "Config" → CS0542
        var result = NameProvider.GetPropertyName("config", containingTypeName: "Config");
        Assert.Equal("ConfigValue", result);
    }

    [Fact]
    public void GetPropertyName_CS0542_ExactMatch_AppendsSuffix()
    {
        // Swift: class Animation { var Animation: Animation? }
        // Already PascalCase, exact match with containing type
        var result = NameProvider.GetPropertyName("Animation", containingTypeName: "Animation");
        Assert.Equal("AnimationValue", result);
    }

    [Fact]
    public void GetPropertyName_NoCS0542_DifferentName_NoSuffix()
    {
        // Swift: class MyType { var data: Data }
        // PascalCase "data" → "Data" does NOT match "MyType" → no suffix
        var result = NameProvider.GetPropertyName("data", containingTypeName: "MyType");
        Assert.Equal("Data", result);
    }

    [Fact]
    public void GetPropertyName_NullContainingType_NoSuffix()
    {
        // Module-level property — no containing type, no CS0542 possible
        var result = NameProvider.GetPropertyName("config", containingTypeName: null);
        Assert.Equal("Config", result);
    }

    #endregion

    #region GetPropertyName PropertyNameMappings deletion regression Tests

    [Fact]
    public void GetPropertyName_DeletedPropertyNameMappings_StatusNoLongerOverridden()
    {
        // Regression check for the deleted PropertyNameMappings override ("status" → "StatusProperty").
        // With no nested-type context, "status" should now pascal-case to plain "Status",
        // not the historical "StatusProperty".
        var result = NameProvider.GetPropertyName("status");
        Assert.Equal("Status", result);
    }

    [Fact]
    public void GetPropertyName_DeletedPropertyNameMappings_IsEligibleForIntroOfferNoLongerOverridden()
    {
        var result = NameProvider.GetPropertyName("isEligibleForIntroOffer");
        Assert.Equal("IsEligibleForIntroOffer", result);
    }

    #endregion

    #region Helpers

    private static ModuleDecl CreateModule() => new()
    {
        Name = "TestModule",
        Properties = [],
        Methods = [],
        Types = [],
        Dependencies = [],
        Protocols = [],
        ParentDecl = null,
        ModuleDecl = null
    };

    private static StructDecl AddStruct(ModuleDecl module, string name, StructDecl parent = null)
    {
        var swiftName = SwiftTypeName.FromModuleQualifiedName(
            parent == null ? $"{module.Name}.{name}" : $"{parent.SwiftTypeName}.{name}");
        var decl = CreateStructDecl(name, swiftName, module);
        decl.ParentDecl = parent is null ? module : parent;
        (parent?.Types ?? module.Types).Add(decl);
        return decl;
    }

    private static StructDecl CreateStructDecl(string name, SwiftTypeName swiftName, ModuleDecl module) => new()
    {
        Name = name,
        SwiftTypeName = swiftName,
        MangledName = "$sN",
        Properties = [],
        Methods = [],
        Types = [],
        Operators = [],
        Subscripts = [],
        GenericParameters = [],
        Conformances = [],
        ParentDecl = null,
        ModuleDecl = module,
        IsFrozen = true,
        MetadataAccessor = "$sMa"
    };

    private static EnumDecl AddEnum(ModuleDecl module, string name, StructDecl parent)
    {
        var decl = new EnumDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{parent.SwiftTypeName}.{name}"),
            MangledName = "$sN",
            Properties = [],
            Methods = [],
            Types = [],
            Operators = [],
            Subscripts = [],
            GenericParameters = [],
            Conformances = [],
            Cases = [],
            ParentDecl = parent,
            ModuleDecl = module,
            IsFrozen = true,
            MetadataAccessor = "$sMa"
        };
        parent.Types.Add(decl);
        return decl;
    }

    private static void AddProperty(StructDecl parent, string name, TypeSpec type)
    {
        var property = TestDecls.Property(name, type, hasGetter: false);
        property.HasStorage = true;
        property.ModuleDecl = parent.ModuleDecl;
        parent.Properties.Add(property);
    }

    private static NamedTypeSpec NestedTypeSpec(StructDecl parent, TypeDecl child) =>
        new(parent.SwiftTypeName.ModuleQualifiedName) { InnerType = new NamedTypeSpec(child.Name) };

    private static TypeDatabase CreateDatabase(ModuleDecl module, params TypeDecl[] declarations)
    {
        var moduleDatabase = new ModuleTypeDatabase(module.Name, $"/tmp/{module.Name}.dylib");
        foreach (var decl in declarations)
        {
            var swiftName = decl.SwiftTypeName;
            moduleDatabase.RegisterType(swiftName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(
                    module.Name, swiftName.ModuleQualifiedName[(module.Name.Length + 1)..]),
                SwiftTypeName = swiftName,
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = decl is EnumDecl ? TypeRecordKind.Enum : TypeRecordKind.Struct
            });
        }

        var database = new TypeDatabase();
        database.AddModuleDatabase(moduleDatabase);
        return database;
    }

    private static string RegisteredName(TypeDatabase database, TypeDecl declaration)
    {
        Assert.True(database.TryGetTypeRecord(declaration.SwiftTypeName, out var record),
            $"Expected a record for {declaration.SwiftTypeName}");
        return record!.CSharpTypeName.Name;
    }

    #endregion
}
