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
/// Concrete specializations of generic initializers that differ only by argument label, and the
/// skip-report recovery of the open-generic members a specialization re-surfaces, driven through
/// a real emission pass on a non-generic parent.
/// </summary>
[Collection("ReportCollector")]
public class CsmConstructorFactoryFamilyTests
{
    private const string Module = "TestLib";
    private const string Protocol = "TestLib.Processable";
    private const string OtherProtocol = "TestLib.Unadopted";
    private const string CoarseItem = "TestLib.CoarseItem";
    private const string FineItem = "TestLib.FineItem";

    [Fact]
    public void LabelOnlySiblingInitializers_EachReachAFactory_FirstDeclaredKeepsTheConformerName()
    {
        var (db, engine, typeDecl) = CreateFixture();

        var cs = Emit(db, engine, typeDecl, out var report);

        // The first-declared initializer keeps the factory it shipped under, per conformer.
        Assert.Contains("public static KeyBox FromTestLibCoarseItem(TestLib.CoarseItem", cs);
        Assert.Contains("public static KeyBox FromTestLibFineItem(TestLib.FineItem", cs);
        // Each later sibling is reachable under its labels, per conformer.
        Assert.Contains("public static KeyBox FromRawRepresentation(TestLib.CoarseItem", cs);
        Assert.Contains("public static KeyBox FromRawRepresentation(TestLib.FineItem", cs);
        Assert.Contains("public static KeyBox FromDerRepresentation(TestLib.CoarseItem", cs);
        Assert.Contains("public static KeyBox FromDerRepresentation(TestLib.FineItem", cs);

        // Exactly one factory per name and conformer: nothing was emitted twice.
        foreach (var name in new[] { "FromTestLibCoarseItem(", "FromRawRepresentation(TestLib.CoarseItem", "FromDerRepresentation(TestLib.CoarseItem" })
            Assert.Equal(1, Count(cs, "public static KeyBox " + name));

        // Each factory calls its own Swift initializer.
        var swift = SwiftOutput;
        Assert.Contains("x963Representation:", swift);
        Assert.Contains("rawRepresentation:", swift);
        Assert.Contains("derRepresentation:", swift);

        // The renames are on the ledger the overload-name gate reads, named by labels.
        Assert.NotNull(report);
        var renames = report!.OverloadRenames.Where(r => r.DeclaringName == "KeyBox").ToList();
        Assert.Contains(renames, r => r.EmittedName == "FromRawRepresentation" && r.NaturalName == "FromTestLibCoarseItem");
        Assert.Contains(renames, r => r.EmittedName == "FromDerRepresentation" && r.NaturalName == "FromTestLibFineItem");
        Assert.DoesNotContain(renames, r => r.EmittedName == "FromTestLibCoarseItem" || r.EmittedName == "FromTestLibFineItem");
    }

    [Fact]
    public void LabelNameOnAnotherInitializersNaturalFactory_IsRefusedForThatConformerOnly()
    {
        // `init(testLibFineItem:)` would be named `FromTestLibFineItem` under its label, which under the FineItem
        // conformer is the first-declared initializer's own factory: that pairing is refused rather
        // than rebinding a shipped name, and the CoarseItem pairing still reaches it.
        var (db, engine, typeDecl) = CreateFixture(extraLabel: "testLibFineItem");

        var cs = Emit(db, engine, typeDecl, out _);

        Assert.Contains("public static KeyBox FromTestLibFineItem(TestLib.CoarseItem", cs);
        Assert.Equal(1, Count(cs, "public static KeyBox FromTestLibFineItem(TestLib.FineItem"));
        var fineInit = typeDecl.Methods.Single(m => m.CSSignature.Skip(1).Any(a => a.Name == "testLibFineItem"));
        Assert.False(ConcreteProtocolSpecializationEmitter.CanEmitConcreteOverloadForPairing(
            fineInit, typeDecl, PairingFor(engine, typeDecl, fineInit, FineItem), db, out var reason));
        Assert.Contains("label-derived factory name is taken", reason);
    }

    [Fact]
    public void AnInitializerThatNeverEmits_DoesNotTakeTheConformerName()
    {
        // The first-declared initializer is async, which no concrete specialization emits. If it
        // still counted as the family's first member it would hold `FromTestLibCoarseItem` while
        // emitting nothing, and the initializer that does emit would lose the conformer name to its
        // label (a consumer calling the shipped factory would no longer compile).
        var (db, engine, typeDecl) = CreateFixture(asyncFirst: true);

        var cs = Emit(db, engine, typeDecl, out _);

        Assert.Equal(1, Count(cs, "public static KeyBox FromTestLibCoarseItem(TestLib.CoarseItem"));
        Assert.Equal(1, Count(cs, "public static KeyBox FromTestLibFineItem(TestLib.FineItem"));
        Assert.DoesNotContain("FromX963Representation", cs);
        Assert.DoesNotContain("FromStreamRepresentation", cs);
        Assert.Contains("public static KeyBox FromRawRepresentation(TestLib.CoarseItem", cs);
    }

    [Fact]
    public void AWithdrawnSpecialization_HandsTheConformerNameToTheNextInitializer_OnTheRetry()
    {
        // An attempt withdrew the first initializer's CoarseItem specialization (its wrapper did not
        // compile). On the retry over the same declarations it emits nothing for CoarseItem, so the
        // next initializer takes `FromTestLibCoarseItem`; FineItem keeps its names.
        var (db, engine, typeDecl) = CreateFixture();
        var first = typeDecl.Methods.First(m => m.IsConstructor);
        var withdrawn = DeclIdFactory.ForSpecialization(
            DeclIdFactory.ForMethod(first),
            ConcreteProtocolSpecializationEmitter.SpecializationKey(PairingFor(engine, typeDecl, first, CoarseItem)));

        var before = Emit(db, engine, typeDecl, out _);
        Assert.Contains("public static KeyBox FromRawRepresentation(TestLib.CoarseItem", before);

        var poison = new EmitterPoisonList();
        poison.Record(EmitterFaultRecord.ForRecoveryWithdrawal(withdrawn, RecoveryScope.LeafApi, "wrapper did not compile"));
        string cs;
        using (EmissionAttempt.Begin(poison))
            cs = Emit(db, engine, typeDecl, out _);

        Assert.Equal(1, Count(cs, "public static KeyBox FromTestLibCoarseItem(TestLib.CoarseItem"));
        Assert.DoesNotContain("FromRawRepresentation(TestLib.CoarseItem", cs);
        Assert.Contains("public static KeyBox FromDerRepresentation(TestLib.CoarseItem", cs);
        Assert.Equal(1, Count(cs, "public static KeyBox FromTestLibFineItem(TestLib.FineItem"));
        Assert.Contains("public static KeyBox FromRawRepresentation(TestLib.FineItem", cs);
    }

    [Fact]
    public void Recovery_IsRecordedPerDeclaration_NotForASameNamedOverloadThatNeverSpecialized()
    {
        // Two `verify` overloads share a name. Only the one generic over a protocol with conformers
        // specializes; the other (constrained to a protocol nothing adopts) never emits. Before the
        // recovery was keyed by declaration identity, the emitting overload's projection marked both
        // skip rows recovered, so the lost overload read as reachable.
        var (db, engine, typeDecl) = CreateFixture();
        var specialized = typeDecl.Methods.Single(m => m.Name == "verify" && UsesProtocol(m, Protocol));
        var neverSpecialized = typeDecl.Methods.Single(m => m.Name == "verify" && UsesProtocol(m, OtherProtocol));
        var initializer = typeDecl.Methods.First(m => m.IsConstructor);

        var cs = Emit(db, engine, typeDecl, out var report, before: () =>
        {
            ReportCollector.RecordMemberSkipped(specialized, SkipReason.UnsupportedSignature, "open generic");
            ReportCollector.RecordMemberSkipped(neverSpecialized, SkipReason.UnsupportedSignature, "open generic");
            ReportCollector.RecordMemberSkipped(initializer, SkipReason.UnsupportedSignature, "open generic init");
        });

        // Positive control: the overload that should recover really emitted.
        Assert.Contains("public static long Verify(TestLib.CoarseItem", cs);

        var rows = report!.SkippedItems;
        var specializedRow = Assert.Single(rows, r => r.DeclId == DeclIdFactory.ForMethod(specialized).Canonical);
        var lostRow = Assert.Single(rows, r => r.DeclId == DeclIdFactory.ForMethod(neverSpecialized).Canonical);
        var initRow = Assert.Single(rows, r => r.DeclId == DeclIdFactory.ForMethod(initializer).Canonical);

        Assert.Equal(SkipDisposition.Recovered, SkipDispositionClassifier.Classify(specializedRow));
        Assert.Contains("KeyBox.Verify", specializedRow.RecoveredBy!);
        Assert.Null(lostRow.RecoveredBy);
        Assert.NotEqual(SkipDisposition.Recovered, SkipDispositionClassifier.Classify(lostRow));

        // The open-generic initializer reads as recovered by the factories that re-surface it.
        Assert.Equal(SkipDisposition.Recovered, SkipDispositionClassifier.Classify(initRow));
        Assert.Contains("KeyBox.FromTestLibCoarseItem", initRow.RecoveredBy!);
        Assert.Contains("KeyBox.FromTestLibFineItem", initRow.RecoveredBy!);
    }

    private static string SwiftOutput = "";

    private static int Count(string haystack, string needle)
    {
        int count = 0, index = 0;
        while ((index = haystack.IndexOf(needle, index, System.StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    private static bool UsesProtocol(MethodDecl method, string protocol)
        => method.GenericParameters.Any(g => g.GenericConformances.Any(c => c.ConformanceTarget.ToString() == protocol));

    private static (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] PairingFor(
        ConcreteSpecializationEngine engine, TypeDecl typeDecl, MethodDecl method, string conformer)
    {
        var spec = engine.FindSpecializableMethods(typeDecl).Single(s => ReferenceEquals(s.Method, method));
        var param = Assert.Single(spec.SpecializableParams);
        return new[] { (param, param.Conformers.Single(c => c.SwiftQualifiedName == conformer)) };
    }

    private static string Emit(
        ResolvingTypeDatabase db, ConcreteSpecializationEngine engine, TypeDecl typeDecl,
        out BindingReport? report, System.Action? before = null)
    {
        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        ReportCollector.Reset();
        try
        {
            ReportCollector.Start(CreateModuleWithConformers());
            before?.Invoke();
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

    private static (ResolvingTypeDatabase Db, ConcreteSpecializationEngine Engine, ClassDecl TypeDecl) CreateFixture(string? extraLabel = null, bool asyncFirst = false)
    {
        var db = new ResolvingTypeDatabase { AsyncLibraryName = "SwiftBindings" };
        db.Register(SwiftTypeName.FromModuleQualifiedName(CoarseItem), Module, "CoarseItem");
        db.Register(SwiftTypeName.FromModuleQualifiedName(FineItem), Module, "FineItem");
        db.Register(SwiftTypeName.FromModuleQualifiedName("TestLib.KeyBox"), Module, "KeyBox", TypeRecordKind.Class);
        db.Register(SwiftTypeName.FromModuleQualifiedName("Swift.Int"), "System", "Int64");

        var engine = new ConcreteSpecializationEngine(db);
        engine.IndexModuleConformances(CreateModuleWithConformers());
        var typeDecl = CreateKeyBox(extraLabel, asyncFirst);
        return (db, engine, typeDecl);
    }

    private static ModuleDecl CreateModuleWithConformers()
    {
        var protocolTypeName = SwiftTypeName.FromModuleQualifiedName(Protocol);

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
                IsFrozen = true,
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
            Types = new List<TypeDecl> { Conformer(CoarseItem), Conformer(FineItem) },
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            AvailabilityAnnotations = null
        };
    }

    /// <summary>
    /// <c>final class KeyBox</c> with label-only sibling initializers generic over
    /// <c>Processable</c> (`x963Representation:`, `rawRepresentation:`, `derRepresentation:`, and
    /// optionally one more), plus two static `verify` overloads, one generic over a protocol
    /// nothing adopts.
    /// </summary>
    private static ClassDecl CreateKeyBox(string? extraLabel, bool asyncFirst)
    {
        GenericArgumentDecl Param(string protocol) => new(
            "τ_0_0", "Bytes",
            new List<GenericParameterConformance>
            {
                new(new[] { "τ_0_0" }, SwiftTypeName.FromModuleQualifiedName(protocol), ConformanceKind.Protocol)
            },
            new List<GenericParameterConformance>());

        ArgumentDecl Arg(string name, string type, bool isGeneric = false) => new()
        {
            Name = name, PrivateName = name, IsInOut = false, ParentDecl = null, ModuleDecl = null,
            SwiftTypeSpec = new NamedTypeSpec(type), IsGeneric = isGeneric
        };

        MethodDecl Init(string label, int index) => new()
        {
            Name = "init",
            ParentDecl = null,
            ModuleDecl = null,
            MangledName = $"$sTestLib6KeyBoxC4init{label}{index}",
            MethodType = MethodType.Static,
            IsConstructor = true,
            Throws = true,
            IsAsync = false,
            IsMutating = false,
            IsSynthesizedAccessor = false,
            UsesWrapperLibrary = true,
            GenericParameters = new List<GenericArgumentDecl> { Param(Protocol) },
            CSSignature = new List<ArgumentDecl> { Arg("", "TestLib.KeyBox"), Arg(label, "τ_0_0", isGeneric: true) },
            AvailabilityAnnotations = null
        };

        MethodDecl Verify(string protocol, string mangled) => new()
        {
            Name = "verify",
            ParentDecl = null,
            ModuleDecl = null,
            MangledName = mangled,
            MethodType = MethodType.Static,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            IsMutating = false,
            IsSynthesizedAccessor = false,
            UsesWrapperLibrary = true,
            GenericParameters = new List<GenericArgumentDecl> { Param(protocol) },
            CSSignature = new List<ArgumentDecl> { Arg("", "Swift.Int"), Arg("value", "τ_0_0", isGeneric: true) },
            AvailabilityAnnotations = null
        };

        var methods = new List<MethodDecl>();
        if (asyncFirst)
            methods.Add(Init("streamRepresentation", 9) with { IsAsync = true });
        methods.AddRange(new[]
        {
            Init("x963Representation", 0),
            Init("rawRepresentation", 1),
            Init("derRepresentation", 2),
        });
        if (extraLabel != null)
            methods.Add(Init(extraLabel, 3));
        methods.Add(Verify(Protocol, "$sTestLib6KeyBoxC6verifyA"));
        methods.Add(Verify(OtherProtocol, "$sTestLib6KeyBoxC6verifyB"));

        var classDecl = new ClassDecl
        {
            Name = "KeyBox",
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestLib.KeyBox"),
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
