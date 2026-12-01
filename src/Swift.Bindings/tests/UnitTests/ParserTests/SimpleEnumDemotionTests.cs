// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for the ModuleProcessor post-scan pass that demotes simple enums
/// when they are used as generic type arguments (C# enums can't implement ISwiftObject).
/// </summary>
public class SimpleEnumDemotionTests
{
    [Fact]
    public void SimpleEnumUsedAsConstrainedGenericArg_IsDemoted()
    {
        var constraint = new GenericParameterConformance([""], SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            ConformanceKind.Protocol);
        var parameter = new GenericArgumentDecl("τ_0_1", "U", [constraint], []);
        var record = ProcessEnumInGenericPosition(parameter, ["info", "warning", "error"]);

        Assert.False(record.Flags.HasFlag(TypeRecordFlags.SimpleEnum));
    }

    [Fact]
    public void SimpleEnumAtDroppedMarkerConstrainedPosition_IsDemoted()
    {
        // The parser dropped Swift.Sendable from the conformance list. The flag must still
        // make demotion treat the second generic parameter as a constrained position.
        var parameter = new GenericArgumentDecl("τ_0_1", "U", [], [], HasDroppedNominalMarkerConstraint: true);
        var record = ProcessEnumInGenericPosition(parameter, ["info"]);

        Assert.False(record.Flags.HasFlag(TypeRecordFlags.SimpleEnum));
    }

    [Fact]
    public void SimpleEnumUsedAsUnconstrainedGenericArg_RetainsSimpleFlag()
    {
        var module = CreateModuleDecl("TestModule");
        var mode = MakeEnum("Mode", ["info"]);
        var holder = CreateClassDecl("Holder", module.Name);
        holder.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "T", [], []));
        AddProperty(holder, module, "value", new NamedTypeSpec("TestModule.Holder", new NamedTypeSpec("TestModule.Mode")));

        var record = Process(mode, holder);

        Assert.True(record.Flags.HasFlag(TypeRecordFlags.SimpleEnum));
    }

    [Fact]
    public void SimpleEnumInStdlibContainer_RetainsSimpleFlag()
    {
        var module = CreateModuleDecl("TestModule");
        var mode = MakeEnum("Mode", ["info"]);
        var holder = CreateClassDecl("Holder", module.Name);
        AddProperty(holder, module, "values", new NamedTypeSpec("Swift.Array", new NamedTypeSpec("TestModule.Mode")));

        var record = Process(mode, holder);

        Assert.True(record.Flags.HasFlag(TypeRecordFlags.SimpleEnum));
    }

    [Theory]
    [InlineData(false, "Int", SimpleEnumStorage.CaseTag)]
    [InlineData(true, "Int", SimpleEnumStorage.RawValue)]
    [InlineData(false, null, SimpleEnumStorage.CaseTag)]
    public void SimpleEnum_RecordsHowSwiftStoresIt(bool isObjC, string? rawValueType, SimpleEnumStorage expected)
    {
        // An @objc enum is a C enum, stored as its raw value; any other Swift enum stores its case
        // tag. The record says which for every simple enum, so a module binding against this one reads
        // a payload slot holding it at the right width without a parse of it.
        var enumDecl = CreateEnumDecl("Shade", "TestModule", isFrozen: true);
        enumDecl.RawValueTypeName = rawValueType;
        enumDecl.IsObjC = isObjC;
        enumDecl.Cases = new List<EnumCaseDecl>
        {
            new EnumCaseDecl { Name = "light", RawValue = rawValueType is null ? null : "1", MangledName = "$s_light", ParentDecl = null, ModuleDecl = null },
            new EnumCaseDecl { Name = "dark", RawValue = rawValueType is null ? null : "2", MangledName = "$s_dark", ParentDecl = null, ModuleDecl = null },
        };
        var record = Process(enumDecl);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.SimpleEnum));
        Assert.Equal(expected, record.SimpleEnumStorage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IntRawValueEnum_CrossesAsCaseTagOnlyWhileASimpleEnum(bool usedAsConstrainedGenericArg)
    {
        // A non-@objc `enum E: Int` crosses as its case tag, range-checked against its case count. Once
        // demoted to a class projection it hands Swift `.RawValue`, so its record must stop saying
        // it crosses as the tag (a SwiftUI bridge would otherwise decode the raw value as a tag).
        var moduleDecl = CreateModuleDecl("TestModule");
        var enumDecl = CreateEnumDecl("Shade", "TestModule", isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        enumDecl.Cases = new List<EnumCaseDecl>
        {
            new EnumCaseDecl { Name = "light", RawValue = "1", MangledName = "$s_light", ParentDecl = null, ModuleDecl = null },
            new EnumCaseDecl { Name = "dark", RawValue = "2", MangledName = "$s_dark", ParentDecl = null, ModuleDecl = null },
        };
        TypeRecord record;
        if (usedAsConstrainedGenericArg)
        {
            var holder = CreateClassDecl("ConstrainedBox", "TestModule");
            var constraint = new GenericParameterConformance([""], SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
                ConformanceKind.Protocol);
            holder.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "T", [constraint], []));
            AddProperty(holder, moduleDecl, "result",
                new NamedTypeSpec("TestModule.ConstrainedBox", new NamedTypeSpec("TestModule.Shade")));
            record = Process(enumDecl, holder);
        }
        else
        {
            record = Process(enumDecl);
        }

        Assert.Equal(!usedAsConstrainedGenericArg, record.Flags.HasFlag(TypeRecordFlags.SimpleEnum));
        Assert.Equal(!usedAsConstrainedGenericArg, record.RawValueCrossesAsCaseTag);
        Assert.Equal(usedAsConstrainedGenericArg ? 0 : 2, record.CaseTagCount);
        Assert.Equal(usedAsConstrainedGenericArg, SimpleEnumCrossing.CrossesAsRawValue(record));
    }

    #region Helpers

    private static TypeRecord ProcessEnumInGenericPosition(GenericArgumentDecl parameter, string[] cases)
    {
        var module = CreateModuleDecl("TestModule");
        var mode = MakeEnum("Mode", cases);
        var holder = CreateClassDecl("ConstrainedBox", module.Name);
        holder.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "T", [], []));
        holder.GenericParameters.Add(parameter);
        AddProperty(holder, module, "result", new NamedTypeSpec("TestModule.ConstrainedBox",
            new NamedTypeSpec("Swift.String"), new NamedTypeSpec("TestModule.Mode")));
        return Process(mode, holder);
    }

    private static EnumDecl MakeEnum(string name, string[] cases)
    {
        var decl = CreateEnumDecl(name, "TestModule", isFrozen: true);
        decl.Cases.AddRange(cases.Select(caseName => new EnumCaseDecl
        {
            Name = caseName,
            MangledName = "$s_" + caseName,
            ParentDecl = null,
            ModuleDecl = null
        }));
        return decl;
    }

    private static void AddProperty(ClassDecl holder, ModuleDecl module, string name, TypeSpec type)
    {
        var property = TestDecls.Property(name, type, hasGetter: false);
        property.ParentDecl = holder;
        property.ModuleDecl = module;
        property.HasStorage = true;
        holder.Properties.Add(property);
    }

    private static TypeRecord Process(EnumDecl enumDecl, params TypeDecl[] otherTypes)
    {
        var types = otherTypes.Prepend(enumDecl).ToDictionary(
            decl => new NamedTypeSpec(decl.SwiftTypeName.ModuleQualifiedName));
        var processor = new ModuleProcessor("TestModule", "/tmp/dummy.dylib", "TestModule",
            types, new TypeDatabase(), NullLogger.Instance);
        var module = processor.FinalizeTypeProcessingAndCreateModuleDatabase().ModuleDatabase;
        Assert.True(module.TryGetTypeRecord(enumDecl.SwiftTypeName, out var record));
        return record!;
    }

    private static ClassDecl CreateClassDecl(string name, string moduleName)
    {
        return new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{name}"),
            MangledName = $"$s{moduleName.Length}{moduleName}{name.Length}{name}CN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null,
            SuperclassNames = new List<string>(),
        };
    }

    private static EnumDecl CreateEnumDecl(string name, string moduleName, bool isFrozen = false)
    {
        return new EnumDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{name}"),
            MangledName = $"$s{moduleName.Length}{moduleName}{name.Length}{name}ON",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            Cases = new List<EnumCaseDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsFrozen = isFrozen,
            MetadataAccessor = "",
        };
    }

    private static ModuleDecl CreateModuleDecl(string name)
    {
        return new ModuleDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
        };
    }

    #endregion
}
