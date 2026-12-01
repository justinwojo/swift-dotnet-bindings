// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Concrete specializations of a generic method whose type parameter the C# parameter list cannot
/// see: <c>decode&lt;T: Cell&gt;(_ type: T.Type = T.self, atIndex: Int) -&gt; T</c>. Every
/// specialization leaves the defaulted metatype out, so under the Swift name alone each projects to
/// <c>Decode(nint)</c> and C# cannot overload on the result. Driven through a real emission pass on
/// a non-generic parent.
/// </summary>
[Collection("ReportCollector")]
public class CsmResultOnlySpecializationTests
{
    private const string Module = "TestLib";
    private const string Cell = "TestLib.Cell";
    private const string Stamp = "TestLib.Stamp";   // non-frozen struct
    private const string Box = "TestLib.Box";       // class
    private const string Shade = "TestLib.Shade";   // enum with payload cases

    [Fact]
    public void EverySpecialization_IsBound_UnderAConformerName()
    {
        var (db, engine, row) = CreateFixture();

        var cs = Emit(db, engine, row, out var report);

        // Every specialization gets its own Swift wrapper: none is dropped.
        Assert.Contains("SBW_CSM_TestLib_Row_TestLib_Stamp_decode_", SwiftOutput);
        Assert.Contains("SBW_CSM_TestLib_Row_TestLib_Box_decode_", SwiftOutput);
        Assert.Contains("SBW_CSM_TestLib_Row_TestLib_Shade_decode_", SwiftOutput);

        // One member per conformer, each named by the type it returns.
        Assert.Matches(@"public (global::)?TestLib\.Stamp DecodeTestLibStamp\(\w+ atIndex\)", cs);
        Assert.Matches(@"public (global::)?TestLib\.Box DecodeTestLibBox\(\w+ atIndex\)", cs);
        Assert.Matches(@"public (global::)?TestLib\.Shade DecodeTestLibShade\(\w+ atIndex\)", cs);
        // No member under the bare Swift name: it would be one conformer picked at random.
        Assert.DoesNotMatch(@" Decode\(\w+ atIndex\)", cs);

        // The names are on the ledger the overload-name gate reads, derived from the conformer.
        var renames = report!.OverloadRenames.Where(r => r.DeclaringName == "Row").ToList();
        Assert.Contains(renames, r => r.EmittedName == "DecodeTestLibStamp" && r.NaturalName == "Decode");
        Assert.Contains(renames, r => r.EmittedName == "DecodeTestLibBox" && r.NaturalName == "Decode");
        Assert.Contains(renames, r => r.EmittedName == "DecodeTestLibShade" && r.NaturalName == "Decode");

        // Nothing was dropped, so no specialization has a skip row.
        Assert.DoesNotContain(report.SkippedItems, r => r.Reason == SkipReason.DuplicateSignature);
    }

    [Fact]
    public void ASingleSpecialization_IsNamedTheSameWay()
    {
        // The name must not depend on how many conformers a module declares: a second conformer
        // added in a later version of the library would otherwise rename the first.
        var (db, engine, row) = CreateFixture(conformers: [Stamp]);

        var cs = Emit(db, engine, row, out _);

        Assert.Matches(@"public (global::)?TestLib\.Stamp DecodeTestLibStamp\(\w+ atIndex\)", cs);
        Assert.DoesNotMatch(@" Decode\(\w+ atIndex\)", cs);
    }

    [Fact]
    public void ASpecializationWhoseNameIsAlreadyDeclared_IsReported_NotSilentlyDropped()
    {
        // Row also declares a plain `decodeTestLibBox(atIndex:) -> Box`, which holds the name the Box
        // specialization would take.
        // The Box specialization cannot take that signature; it is withheld with a skip row, and
        // the other conformers still bind.
        var (db, engine, row) = CreateFixture(plainDecodeBox: true);

        var cs = Emit(db, engine, row, out var report);

        Assert.Matches(@"public (global::)?TestLib\.Stamp DecodeTestLibStamp\(\w+ atIndex\)", cs);
        Assert.Matches(@"public (global::)?TestLib\.Shade DecodeTestLibShade\(\w+ atIndex\)", cs);
        Assert.DoesNotContain("SBW_CSM_TestLib_Row_TestLib_Box_decode_", SwiftOutput);

        var decode = row.Methods.Single(m => m.Name == "decode");
        var row_ = Assert.Single(report!.SkippedItems, r => r.Reason == SkipReason.DuplicateSignature);
        Assert.Equal(
            DeclIdFactory.ForSpecialization(DeclIdFactory.ForMethod(decode), $"τ_0_0={Box}").Canonical,
            row_.DeclId);
        Assert.Contains("DecodeTestLibBox", row_.Details);
    }

    [Fact]
    public void AGenericTheParametersShow_KeepsTheSwiftName()
    {
        // `store<T: Cell>(_ value: T)`: the parameter type tells the overloads apart, so they keep
        // the Swift name as before.
        var (db, engine, row) = CreateFixture(withStore: true);

        var cs = Emit(db, engine, row, out var report);

        Assert.Matches(@"public void Store\((global::)?TestLib\.Stamp value\)", cs);
        Assert.Matches(@"public void Store\((global::)?TestLib\.Box value\)", cs);
        Assert.DoesNotContain(report!.OverloadRenames, r => r.NaturalName == "Store");
    }

    // ─── Harness ─────────────────────────────────────────────────────────────

    private static string SwiftOutput = "";

    private static string Emit(
        ResolvingTypeDatabase db, ConcreteSpecializationEngine engine, TypeDecl typeDecl, out BindingReport? report)
    {
        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        ReportCollector.Reset();
        try
        {
            ReportCollector.Start(CreateModule(Conformers));
            ConcreteProtocolSpecializationEmitter.EmitConcreteSpecializations(
                new CSharpWriter(csOutput), new SwiftWriter(swiftOutput), typeDecl, db,
                new ModuleEmissionContext(), engine, NullLogger.Instance);
            report = ReportCollector.Complete();
        }
        finally
        {
            ReportCollector.Reset();
        }
        SwiftOutput = swiftOutput.ToString();
        return csOutput.ToString();
    }

    private static string[] Conformers = [];

    private static (ResolvingTypeDatabase Db, ConcreteSpecializationEngine Engine, ClassDecl Row) CreateFixture(
        string[]? conformers = null, bool plainDecodeBox = false, bool withStore = false)
    {
        Conformers = conformers ?? [Stamp, Box, Shade];
        var db = new ResolvingTypeDatabase { AsyncLibraryName = "SwiftBindings" };
        db.Register(SwiftTypeName.FromModuleQualifiedName(Stamp), Module, "Stamp", TypeRecordKind.Struct);
        db.Register(SwiftTypeName.FromModuleQualifiedName(Box), Module, "Box", TypeRecordKind.Class);
        db.Register(SwiftTypeName.FromModuleQualifiedName(Shade), Module, "Shade", TypeRecordKind.Enum);
        db.Register(SwiftTypeName.FromModuleQualifiedName("TestLib.Row"), Module, "Row", TypeRecordKind.Class);
        db.Register(SwiftTypeName.FromModuleQualifiedName("Swift.Int"), "System", "Int64");

        var engine = new ConcreteSpecializationEngine(db);
        engine.IndexModuleConformances(CreateModule(Conformers));
        return (db, engine, CreateRow(plainDecodeBox, withStore));
    }

    private static ModuleDecl CreateModule(string[] conformers)
    {
        var protocolTypeName = SwiftTypeName.FromModuleQualifiedName(Cell);

        StructDecl Conformer(string qualifiedName)
        {
            var typeName = SwiftTypeName.FromModuleQualifiedName(qualifiedName);
            return new StructDecl
            {
                Name = typeName.Name,
                ParentDecl = null,
                ModuleDecl = null,
                SwiftTypeName = typeName,
                MangledName = "",
                IsFrozen = false,
                GenericParameters = new List<GenericArgumentDecl>(),
                Properties = new List<PropertyDecl>(),
                Methods = new List<MethodDecl>(),
                Types = new List<TypeDecl>(),
                Operators = new List<OperatorDecl>(),
                Conformances = new List<TypeConformance> { new(typeName, protocolTypeName, "") },
                MetadataAccessor = "",
                AvailabilityAnnotations = null
            };
        }

        return new ModuleDecl
        {
            Name = Module,
            ParentDecl = null,
            ModuleDecl = null,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = conformers.Select(c => (TypeDecl)Conformer(c)).ToList(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            AvailabilityAnnotations = null
        };
    }

    /// <summary>
    /// <c>final class Row</c> with <c>decode&lt;T: Cell&gt;(_ type: T.Type = T.self, atIndex: Int) -&gt; T</c>,
    /// optionally a plain <c>decodeTestLibBox(atIndex: Int) -&gt; Box</c> and a
    /// <c>store&lt;T: Cell&gt;(_ value: T)</c>.
    /// </summary>
    private static ClassDecl CreateRow(bool plainDecodeBox, bool withStore)
    {
        GenericArgumentDecl T() => new(
            "τ_0_0", "T",
            new List<GenericParameterConformance>
            {
                new(new[] { "τ_0_0" }, SwiftTypeName.FromModuleQualifiedName(Cell), ConformanceKind.Protocol)
            },
            new List<GenericParameterConformance>());

        ArgumentDecl Arg(string name, string type, bool isGeneric = false) => new()
        {
            Name = name, PrivateName = name, IsInOut = false, ParentDecl = null, ModuleDecl = null,
            SwiftTypeSpec = TypeSpecParser.Parse(type)!, IsGeneric = isGeneric
        };

        MethodDecl Method(string name, string mangled, bool generic, params ArgumentDecl[] signature) => new()
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            MangledName = mangled,
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            IsMutating = false,
            IsSynthesizedAccessor = false,
            UsesWrapperLibrary = true,
            GenericParameters = generic ? new List<GenericArgumentDecl> { T() } : new List<GenericArgumentDecl>(),
            RawGenericSig = generic ? $"<τ_0_0 where τ_0_0 : {Cell}>" : null,
            CSSignature = signature.ToList(),
            AvailabilityAnnotations = null
        };

        var methods = new List<MethodDecl>
        {
            Method("decode", "$sTestLib3RowC6decodeA", generic: true,
                Arg("", "τ_0_0", isGeneric: true),
                Arg("", "τ_0_0.Type", isGeneric: true) with { HasDefaultArg = true, SwiftDefaultExpression = "T.self" },
                Arg("atIndex", "Swift.Int")),
        };
        if (plainDecodeBox)
            methods.Add(Method("decodeTestLibBox", "$sTestLib3RowC16decodeTestLibBoxA", generic: false,
                Arg("", Box), Arg("atIndex", "Swift.Int")));
        if (withStore)
            methods.Add(Method("store", "$sTestLib3RowC5storeA", generic: true,
                Arg("", "()"), Arg("value", "τ_0_0", isGeneric: true)));

        var classDecl = new ClassDecl
        {
            Name = "Row",
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestLib.Row"),
            MangledName = "",
            GenericParameters = new List<GenericArgumentDecl>(),
            Properties = new List<PropertyDecl>(),
            Methods = methods,
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Conformances = new List<TypeConformance>(),
            AvailabilityAnnotations = null,
            IsFinal = true,
        };
        foreach (var m in methods)
            m.ParentDecl = classDecl;
        return classDecl;
    }

    private class ResolvingTypeDatabase : ITypeDatabase
    {
        private readonly Dictionary<string, TypeRecord> _records = new();

        public string? AsyncLibraryName { get; set; }
        public bool IsTypeProcessed(SwiftTypeName swiftTypeName) => _records.ContainsKey(swiftTypeName.ToString());
        public bool TryGetTypeRecord(SwiftTypeName swiftTypeName, [NotNullWhen(returnValue: true)] out TypeRecord? record)
            => _records.TryGetValue(swiftTypeName.ToString(), out record);
        public string GetLibraryPath(string moduleName) => "";
        public void UpdateTypeRecord(SwiftTypeName name, TypeRecord record) { }

        public void Register(SwiftTypeName swiftTypeName, string csNamespace, string csName, TypeRecordKind kind = TypeRecordKind.Struct)
        {
            _records[swiftTypeName.ToString()] = new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(csNamespace, csName),
                SwiftTypeName = swiftTypeName,
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = kind,
            };
        }
    }
}
