// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Subscripts that differ only by argument label, <c>subscript(_ key: Int)</c> beside
/// <c>subscript(attributes key: Int)</c>. A C# indexer carries no labels, so both project to one
/// <c>this[nint]</c> and the later one was dropped. The unlabeled subscript, the one Swift spells
/// <c>value[key]</c>, keeps the indexer; a labeled sibling is reached through methods named from its
/// labels, <c>GetAttributes(nint)</c> and <c>SetAttributes(nint, value)</c>.
/// </summary>
[Collection("ReportCollector")]
public class SubscriptLabelCollisionTests
{
    [Fact]
    public void LabeledSibling_BecomesNamedAccessors_UnlabeledKeepsTheIndexer()
    {
        var (cs, report) = Emit(type =>
        {
            type.Subscripts.Add(Subscript(type, "attributes", "labeled", withSetter: true));
            type.Subscripts.Add(Subscript(type, null, "plain", withSetter: true));
        });

        Assert.Single(Regex.Matches(cs, @"public\s+nint\s+this\s*\[\s*nint\b"));
        Assert.Contains("public nint GetAttributes(nint ", cs);
        Assert.Contains("public void SetAttributes(nint ", cs);
        Assert.DoesNotContain(report.SkippedItems, i => i.Reason == SkipReason.DuplicateSignature);
        Assert.Contains(report.OverloadRenames, r => r.EmittedName == "GetAttributes");
        Assert.Contains(report.OverloadRenames, r => r.EmittedName == "SetAttributes");
    }

    [Fact]
    public void UnlabeledSubscript_TakesTheIndexer_WhateverTheDeclarationOrder()
    {
        // The labeled subscript is declared first; the indexer still reads through the unlabeled one.
        var (cs, _) = Emit(type =>
        {
            type.Subscripts.Add(Subscript(type, "attributes", "labeled", withSetter: false));
            type.Subscripts.Add(Subscript(type, null, "plain", withSetter: false));
        });

        var indexer = cs[cs.IndexOf("this[nint", StringComparison.Ordinal)..];
        indexer = indexer[..indexer.IndexOf("\n\n", StringComparison.Ordinal)];
        Assert.DoesNotContain("Attributes", indexer);
        var named = cs[cs.IndexOf("GetAttributes(nint", StringComparison.Ordinal)..];
        named = named[..named.IndexOf("\n\n", StringComparison.Ordinal)];
        Assert.Contains("Attributes", named);
    }

    [Fact]
    public void BackingAccessors_TakeANameOfTheirOwn_BesideASibling()
    {
        // Every subscript's private backing methods start as subscript_Get / subscript_Set; two
        // siblings would declare the same private method twice.
        var (cs, _) = Emit(type =>
        {
            type.Subscripts.Add(Subscript(type, "attributes", "labeled", withSetter: true));
            type.Subscripts.Add(Subscript(type, null, "plain", withSetter: true));
        });

        Assert.DoesNotContain(" subscript_Get(", cs);
        Assert.DoesNotContain(" subscript_Set(", cs);
        Assert.Contains("subscript_AttributesNint_Get", cs);
        Assert.Contains("subscript_Nint_Get", cs);
    }

    [Fact]
    public void NamedAccessorTakenByAMethod_RefusesTheLabeledSubscript_InsteadOfNumberingIt()
    {
        var (cs, report) = Emit(type =>
        {
            type.Subscripts.Add(Subscript(type, null, "plain", withSetter: false));
            type.Subscripts.Add(Subscript(type, "attributes", "labeled", withSetter: false));
            type.Methods.Add(Method(type, "getAttributes"));
        });

        Assert.Single(Regex.Matches(cs, @"public\s+nint\s+this\s*\[\s*nint\b"));
        Assert.DoesNotMatch(@"GetAttributes\d", cs);
        Assert.Contains(report.SkippedItems, i => i.Reason == SkipReason.DuplicateSignature
            && i.Details != null && i.Details.Contains("GetAttributes", StringComparison.Ordinal));
    }

    [Fact]
    public void NamedAccessorSpellingTheTypesOwnName_RefusesTheLabeledSubscript()
    {
        // A member cannot take its type's name (CS0542): on a type named GetAttributes the labeled
        // sibling has no accessor name, and is refused rather than breaking the type.
        var (cs, report) = Emit(type =>
        {
            type.Subscripts.Add(Subscript(type, null, "plain", withSetter: false));
            type.Subscripts.Add(Subscript(type, "attributes", "labeled", withSetter: false));
        }, typeName: "GetAttributes");

        Assert.Single(Regex.Matches(cs, @"public\s+nint\s+this\s*\[\s*nint\b"));
        Assert.DoesNotMatch(@"nint\s+GetAttributes\s*\(", cs);
        Assert.Contains(report.SkippedItems, i => i.Reason == SkipReason.DuplicateSignature
            && i.Details != null && i.Details.Contains("GetAttributes", StringComparison.Ordinal));
    }

    [Fact]
    public void NamedAccessorSpellingAnEnumCase_RefusesTheLabeledSubscript()
    {
        // A payload-free case emits as a static property of its own name, so `case getAttributes`
        // holds the name the labeled sibling's accessor would take.
        var (cs, report) = Emit(type =>
        {
            var enumDecl = (EnumDecl)type;
            enumDecl.Cases.Add(new EnumCaseDecl { Name = "getAttributes", MangledName = "$s10TestModule4ModeO13getAttributesyA2CmF", ParentDecl = enumDecl, ModuleDecl = enumDecl.ModuleDecl });
            enumDecl.Cases.Add(new EnumCaseDecl { Name = "other", MangledName = "$s10TestModule4ModeO5otheryA2CmF", ParentDecl = enumDecl, ModuleDecl = enumDecl.ModuleDecl });
            type.Subscripts.Add(Subscript(type, null, "plain", withSetter: false));
            type.Subscripts.Add(Subscript(type, "attributes", "labeled", withSetter: false));
        }, typeName: "Mode", asEnum: true);

        Assert.Single(Regex.Matches(cs, @"public\s+nint\s+this\s*\[\s*nint\b"));
        Assert.DoesNotMatch(@"nint\s+GetAttributes\s*\(", cs);
        Assert.Contains(report.SkippedItems, i => i.Reason == SkipReason.DuplicateSignature
            && i.Details != null && i.Details.Contains("GetAttributes", StringComparison.Ordinal));
    }

    [Fact]
    public void ARefusedEnumCase_LeavesItsNameToTheLabeledSubscript()
    {
        // `case get(index: Int)` and `case get(attributes: Int)` of a non-frozen enum share one symbol,
        // so the binding emits neither; `GetAttributes` is free for the labeled subscript's accessor.
        var (cs, _) = Emit(type =>
        {
            var enumDecl = (EnumDecl)type;
            foreach (var label in new[] { "index", "attributes" })
            {
                var caseDecl = new EnumCaseDecl { Name = "get", MangledName = "$s10TestModule4ModeO3getyACSicACmF", ParentDecl = enumDecl, ModuleDecl = enumDecl.ModuleDecl };
                caseDecl.AssociatedValues.Add(new NamedTypeSpec("Swift.Int") { TypeLabel = label });
                enumDecl.Cases.Add(caseDecl);
            }
            enumDecl.Cases.Add(new EnumCaseDecl { Name = "other", MangledName = "$s10TestModule4ModeO5otheryA2CmF", ParentDecl = enumDecl, ModuleDecl = enumDecl.ModuleDecl });
            type.Subscripts.Add(Subscript(type, null, "plain", withSetter: false));
            type.Subscripts.Add(Subscript(type, "attributes", "labeled", withSetter: false));
        }, typeName: "Mode", asEnum: true, frozen: false);

        Assert.Single(Regex.Matches(cs, @"public\s+nint\s+this\s*\[\s*nint\b"));
        Assert.Matches(@"nint\s+GetAttributes\s*\(", cs);
    }

    [Fact]
    public void LoneLabeledSubscript_KeepsTheIndexer()
    {
        var (cs, report) = Emit(type => type.Subscripts.Add(Subscript(type, "attributes", "labeled", withSetter: false)));

        Assert.Single(Regex.Matches(cs, @"public\s+nint\s+this\s*\[\s*nint\b"));
        Assert.DoesNotContain("GetAttributes", cs);
        Assert.DoesNotContain(report.OverloadRenames, r => r.EmittedName == "GetAttributes");
    }

    #region Helpers

    private static ArgumentDecl Arg(string name, TypeSpec type, bool unlabeled = false) => new()
    {
        Name = name,
        PrivateName = name,
        SwiftTypeSpec = type,
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = null,
        IsUnlabeledSubscriptIndex = unlabeled,
    };

    /// <summary>
    /// <c>subscript(label key: Int) -&gt; Int</c>, or <c>subscript(_ key: Int) -&gt; Int</c> when
    /// <paramref name="label"/> is null, with the accessor methods the parser builds.
    /// </summary>
    private static SubscriptDecl Subscript(TypeDecl parent, string? label, string symbol, bool withSetter)
    {
        var intSpec = new NamedTypeSpec("Swift.Int");
        ArgumentDecl Index() => Arg(label ?? "key", intSpec, unlabeled: label == null);
        var accessors = new List<AccessorDecl>
        {
            new GetAccessorDecl { Method = AccessorMethod(parent, "subscript_Get", $"{symbol}ig",
                new List<ArgumentDecl> { Arg(string.Empty, intSpec), Index() }) },
        };
        if (withSetter)
            accessors.Add(new SetAccessorDecl { Method = AccessorMethod(parent, "subscript_Set", $"{symbol}is",
                new List<ArgumentDecl> { Arg(string.Empty, TupleTypeSpec.Empty), Arg("newValue", intSpec), Index() }) });

        return new SubscriptDecl
        {
            Name = "subscript",
            ReturnTypeSpec = intSpec,
            IndexParameters = new List<ArgumentDecl> { Index() },
            IsStatic = false,
            Accessors = accessors,
            MangledName = $"$s10TestModule6LoaderV_{symbol}cip",
            ParentDecl = parent,
            ModuleDecl = parent.ModuleDecl,
        };
    }

    private static MethodDecl AccessorMethod(TypeDecl parent, string name, string symbol, List<ArgumentDecl> signature) => new()
    {
        Name = name,
        MangledName = $"$s10TestModule6LoaderV_{symbol}",
        MethodType = MethodType.Instance,
        IsConstructor = false,
        IsAccessor = true,
        CSSignature = signature,
        GenericParameters = new List<GenericArgumentDecl>(),
        ParentDecl = parent,
        ModuleDecl = parent.ModuleDecl,
        Throws = false,
        IsAsync = false,
        IsSynthesizedAccessor = true,
    };

    private static MethodDecl Method(TypeDecl parent, string name) => new()
    {
        Name = name,
        MangledName = $"$s10TestModule6LoaderV{name.Length}{name}SiyF",
        MethodType = MethodType.Instance,
        IsConstructor = false,
        CSSignature = new List<ArgumentDecl> { Arg(string.Empty, new NamedTypeSpec("Swift.Int")) },
        GenericParameters = new List<GenericArgumentDecl>(),
        ParentDecl = parent,
        ModuleDecl = parent.ModuleDecl,
        Throws = false,
        IsAsync = false,
        IsSynthesizedAccessor = false,
    };

    private static (string Cs, BindingReport Report) Emit(Action<TypeDecl> addMembers, string typeName = "Loader", bool asEnum = false,
        bool frozen = true)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = "TestModule",
            Dependencies = new List<string>(),
            Types = new List<TypeDecl>(),
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        };
        var kindLetter = asEnum ? "O" : "V";
        var metadataAccessor = $"$s10TestModule{typeName.Length}{typeName}{kindLetter}Ma";
        TypeDecl typeDecl = asEnum
            ? new EnumDecl
            {
                Name = typeName,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{typeName}"),
                MangledName = $"$s10TestModule{typeName.Length}{typeName}ON",
                Properties = new List<PropertyDecl>(),
                Methods = new List<MethodDecl>(),
                Types = new List<TypeDecl>(),
                Operators = new List<OperatorDecl>(),
                Subscripts = new List<SubscriptDecl>(),
                Cases = new List<EnumCaseDecl>(),
                GenericParameters = new List<GenericArgumentDecl>(),
                Conformances = new List<TypeConformance>(),
                ParentDecl = moduleDecl,
                ModuleDecl = moduleDecl,
                IsFrozen = frozen,
                MetadataAccessor = metadataAccessor,
            }
            : new StructDecl
            {
                Name = typeName,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{typeName}"),
                MangledName = $"$s10TestModule{typeName.Length}{typeName}VN",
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
                MetadataAccessor = metadataAccessor,
            };
        moduleDecl.Types.Add(typeDecl);
        addMembers(typeDecl);

        var typeDatabase = new TypeDatabase { AsyncLibraryName = "libTestModule" };
        var module = new ModuleTypeDatabase("TestModule", "/fake/path");
        module.RegisterType(typeDecl.SwiftTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", typeName),
            SwiftTypeName = typeDecl.SwiftTypeName,
            MetadataAccessor = metadataAccessor,
            Flags = frozen ? TypeRecordFlags.Frozen : TypeRecordFlags.None,
            Kind = asEnum ? TypeRecordKind.Enum : TypeRecordKind.Struct,
        });
        typeDatabase.AddModuleDatabase(module);
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(SwiftTypeName.FromModuleQualifiedName("Swift.Int"), new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.NIntType,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            MetadataAccessor = "$sSiMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct,
        });
        typeDatabase.AddModuleDatabase(swiftModule);

        ReportCollector.Reset();
        ReportCollector.Start(moduleDecl);
        try
        {
            var cs = new StringWriter();
            var handler = new ModuleHandler(new NullLogger<ModuleHandler>(), null);
            var env = handler.Marshal(moduleDecl, typeDatabase);
            handler.Emit(new CSharpWriter(cs), new SwiftWriter(new StringWriter()), env,
                new Conductor(new NullLoggerFactory(), null),
                TypeHandlerContext.Empty with { EmissionContext = new ModuleEmissionContext() });
            var report = ReportCollector.Complete();
            Assert.NotNull(report);
            return (cs.ToString(), report!);
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    #endregion
}
