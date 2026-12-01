// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// A method whose bound-generic existential parameter is defaulted is reachable without it: Swift
/// fills the default. The bypass writes only void and existential returns itself; every other
/// return has to reach the consumer through the ordinary result marshalling of a trimmed overload,
/// and a member that stays unbound has to be reported as itself, not folded into a same-named one.
/// </summary>
[Collection("ReportCollector")]
public class ExistentialBypassReturnRecoveryTests
{
    private static readonly TypeSpec EquatableArray =
        new NamedTypeSpec("Swift.Array", new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Equatable") }));

    [Theory]
    [InlineData("Swift.String")]
    [InlineData("Swift.Int")]
    [InlineData("TestModule.Payload")]
    [InlineData("TestModule.Loader")]
    public void DefaultedExistential_NonVoidReturn_BindsTheTrimmedCallWithItsReturn(string returnType)
    {
        var (db, module, loader) = CreateModel();
        var method = AddMethod(loader, module, "describe", new NamedTypeSpec(returnType),
            Arg(module, "prefix", new NamedTypeSpec("Swift.String")),
            Arg(module, "filters", EquatableArray, hasDefault: true));

        var (cs, swift, report) = Emit(module, method, db);

        // The consumer reaches the member with the defaulted existential left to Swift, and gets
        // the value back.
        Assert.Contains(" Describe(", cs);
        Assert.DoesNotContain("filters", cs);
        Assert.Contains(".describe(", swift);
        Assert.DoesNotContain("filters:", swift);
        Assert.DoesNotMatch(@"\bvoid Describe\(", cs);
        var row = Assert.Single(report.SkippedItems, i => i.Name == "describe");
        Assert.Equal(SkipReason.UnsupportedExistential, row.Reason);
        Assert.NotNull(row.RecoveredBy);
        Assert.NotEmpty(row.RecoveredBy!);
    }

    [Fact]
    public void DefaultedExistential_ThrowingNonVoidReturn_BindsTheTrimmedThrowingCall()
    {
        var (db, module, loader) = CreateModel();
        var method = AddMethod(loader, module, "load", new NamedTypeSpec("Swift.String"),
            Arg(module, "filters", EquatableArray, hasDefault: true));
        method.Throws = true;

        var (cs, swift, _) = Emit(module, method, db);

        Assert.Contains(" Load(", cs);
        Assert.Contains("try ", swift);
        Assert.Contains(".load()", swift);
    }

    [Fact]
    public void UnboundOverloads_EachKeepTheirOwnReportRow()
    {
        // Two same-named members neither of which can be reached (the existential has no default):
        // each is a loss of its own, so each keeps its own row.
        var (db, module, loader) = CreateModel();
        var first = AddMethod(loader, module, "reject", new NamedTypeSpec("Swift.Int"),
            "$s10TestModule6LoaderC6rejectySiSaySQ_pGF",
            Arg(module, "filters", EquatableArray));
        var second = AddMethod(loader, module, "reject", new NamedTypeSpec("Swift.Int"),
            "$s10TestModule6LoaderC6reject_3tagSiSaySQ_pG_SStF",
            Arg(module, "filters", EquatableArray),
            Arg(module, "tag", new NamedTypeSpec("Swift.String")));

        ReportCollector.Reset();
        ReportCollector.Start(module);
        try
        {
            EmitInSession(first, db);
            EmitInSession(second, db);
            var report = ReportCollector.Complete()!;
            var rows = report.SkippedItems.Where(i => i.Name == "reject").ToList();
            Assert.Equal(2, rows.Count);
            Assert.All(rows, r => Assert.Equal(SkipReason.UnsupportedExistential, r.Reason));
            Assert.Equal(2, rows.Select(r => r.DeclId).Distinct().Count());
            Assert.All(rows, r => Assert.NotNull(r.DeclId));
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    [Fact]
    public void RecoveredConstructor_RowIsMarkedRecovered_AndASiblingStaysALoss()
    {
        // `init(name: Int, options: [any Equatable] = [])` is reached as `init(name:)`; its row says so.
        // `init(options: [any Equatable], tag: String)` has nothing to leave to Swift and stays lost,
        // in a row of its own rather than one folded into its recovered namesake.
        var (db, module, loader) = CreateModel();
        var recovered = AddConstructor(loader, module, "$s10TestModule6LoaderC4name7optionsACSi_SaySQ_pGtcfc",
            Arg(module, "name", new NamedTypeSpec("Swift.Int")),
            Arg(module, "options", EquatableArray, hasDefault: true));
        var lost = AddConstructor(loader, module, "$s10TestModule6LoaderC7options3tagACSaySQ_pG_SStcfc",
            Arg(module, "options", EquatableArray),
            Arg(module, "tag", new NamedTypeSpec("Swift.String")));

        ReportCollector.Reset();
        ReportCollector.Start(module);
        try
        {
            var cs = EmitConstructorInSession(recovered, db);
            EmitConstructorInSession(lost, db);
            var report = ReportCollector.Complete()!;
            Assert.Contains("public Loader(", cs);
            var rows = report.SkippedItems.Where(i => i.Name == "init").ToList();
            Assert.Equal(2, rows.Count);
            Assert.Single(rows, r => r.RecoveredBy is { Count: > 0 });
            Assert.Single(rows, r => r.RecoveredBy is null || r.RecoveredBy.Count == 0);
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    [Fact]
    public void ReducedFormTakenBySibling_ShorterTrimStillRecoversTheMember()
    {
        // `count(_ n: Int)` holds `Count(nint)`, the bypass's reduced form of
        // `count(_ n: Int = 1, filters: [any Equatable] = [])`. Swift still reaches the second
        // declaration alone as `count()`, so the member is recovered as that, not dropped.
        var (db, module, loader) = CreateModel();
        var plain = AddMethod(loader, module, "count", new NamedTypeSpec("Swift.Int"),
            "$s10TestModule6LoaderC5countyS2iF",
            Arg(module, "n", new NamedTypeSpec("Swift.Int")));
        var defaulted = AddMethod(loader, module, "count", new NamedTypeSpec("Swift.Int"),
            "$s10TestModule6LoaderC5count_7filtersS2i_SaySQ_pGtF",
            Arg(module, "n", new NamedTypeSpec("Swift.Int"), hasDefault: true),
            Arg(module, "filters", EquatableArray, hasDefault: true));

        ReportCollector.Reset();
        ReportCollector.Start(module);
        try
        {
            // The type handler reserves each member's own key before the member emits.
            var signatures = new HashSet<string> { BaseHandler.GetProjectedCSharpMethodKey(plain, db) };
            EmitInSession(plain, db, signatures);
            var (cs, swift) = EmitInSession(defaulted, db, signatures);
            var report = ReportCollector.Complete()!;

            // A nullary member takes the generator's ordinary Get prefix.
            Assert.Matches(@"\bGetCount\(\s*\)", cs);
            Assert.Contains(".count()", swift);
            var row = Assert.Single(report.SkippedItems, i => i.Name == "count");
            Assert.NotNull(row.RecoveredBy);
            Assert.NotEmpty(row.RecoveredBy!);
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    [Fact]
    public void OptionalClosureReducedFormTakenBySibling_ShorterTrimStillRecoversTheMember()
    {
        // `configure(_ mode: Int)` holds `Configure(nint)`, the optional-closure bypass's reduced form
        // of `configure(_ mode: Int = 0, callback: ((Unknown) -> Void)? = nil)`. Swift still reaches
        // the second declaration alone as `configure()`, so the member is recovered as that.
        var (db, module, loader) = CreateModel();
        var callback = new NamedTypeSpec("Swift.Optional", new ClosureTypeSpec(
            new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("UnknownModule.SomeError") }),
            TupleTypeSpec.Empty));
        var plain = AddMethod(loader, module, "configure", new NamedTypeSpec("Swift.Int"),
            "$s10TestModule6LoaderC9configureyS2iF",
            Arg(module, "mode", new NamedTypeSpec("Swift.Int")));
        var defaulted = AddMethod(loader, module, "configure", new NamedTypeSpec("Swift.Int"),
            "$s10TestModule6LoaderC9configure_8callbackS2i_yAA9SomeErrorVcSgtF",
            Arg(module, "mode", new NamedTypeSpec("Swift.Int"), hasDefault: true),
            Arg(module, "callback", callback, hasDefault: true));

        ReportCollector.Reset();
        ReportCollector.Start(module);
        try
        {
            // The type handler reserves each member's own key before the member emits.
            var signatures = new HashSet<string> { BaseHandler.GetProjectedCSharpMethodKey(plain, db) };
            EmitInSession(plain, db, signatures);
            var (cs, swift) = EmitInSession(defaulted, db, signatures);
            var report = ReportCollector.Complete()!;

            Assert.Matches(@"\bConfigure\(\s*\)", cs);
            Assert.Contains(".configure()", swift);
            var row = Assert.Single(report.SkippedItems, i => i.Name == "configure");
            Assert.NotNull(row.RecoveredBy);
            Assert.NotEmpty(row.RecoveredBy!);
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    /// <summary>
    /// A collection of <c>any Error</c> binds through the error's own carrier, in either direction:
    /// the runtime array sizes its elements from the one-word boxed error, never from the five-word
    /// opaque container a collection of other existentials is carried in.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnyErrorCollection_BindsThroughTheErrorCarrier(bool asReturn)
    {
        var (db, module, loader) = CreateModel();
        var errors = new NamedTypeSpec("Swift.Array", new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Error") }));
        var method = asReturn
            ? AddMethod(loader, module, "failures", errors, Arg(module, "count", new NamedTypeSpec("Swift.Int")))
            : AddMethod(loader, module, "sum", new NamedTypeSpec("Swift.Int"), Arg(module, "errors", errors));

        var (cs, swift, report) = Emit(module, method, db);

        Assert.DoesNotContain("ExistentialContainer1", cs);
        Assert.Contains("SwiftArray<Swift.Foundation.AnyError>", cs);
        Assert.Contains("Swift.Array<any Swift.Error>", swift);
        Assert.DoesNotContain(report.SkippedItems, i => i.Name == method.Name);
        if (asReturn)
        {
            // The managed array copies the returned value out, so the returned value's own retain
            // is released through the carrier's declared copy semantics, not just freed.
            Assert.Contains("ReleaseIndirectResultValue((IntPtr)_cdeclBuf, typeof(Swift.Runtime.SwiftArray<Swift.Foundation.AnyError>)", cs);
        }
    }

    // --- helpers ---

    private static ArgumentDecl Arg(ModuleDecl module, string name, TypeSpec spec, bool hasDefault = false) => new()
    {
        SwiftTypeSpec = spec, Name = name, PrivateName = name, IsInOut = false, IsGeneric = false,
        HasDefaultArg = hasDefault, ParentDecl = null, ModuleDecl = module,
    };

    private static MethodDecl AddMethod(ClassDecl parent, ModuleDecl module, string name, TypeSpec returnType,
        params ArgumentDecl[] parameters) => AddMethod(parent, module, name, returnType, $"$s10TestModule6LoaderC{name.Length}{name}yF", parameters);

    private static MethodDecl AddMethod(ClassDecl parent, ModuleDecl module, string name, TypeSpec returnType,
        string mangledName, params ArgumentDecl[] parameters)
    {
        var method = new MethodDecl
        {
            Name = name,
            MangledName = mangledName,
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl> { Arg(module, "", returnType) }.Concat(parameters).ToList(),
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent,
            ModuleDecl = module,
            Throws = false,
            IsAsync = false,
        };
        foreach (var arg in method.CSSignature)
            arg.ParentDecl = method;
        parent.Methods.Add(method);
        return method;
    }

    private static MethodDecl AddConstructor(ClassDecl parent, ModuleDecl module, string mangledName, params ArgumentDecl[] parameters)
    {
        var ctor = new MethodDecl
        {
            Name = "init",
            MangledName = mangledName,
            MethodType = MethodType.Static,
            IsConstructor = true,
            CSSignature = new List<ArgumentDecl> { Arg(module, "", new NamedTypeSpec("TestModule.Loader")) }.Concat(parameters).ToList(),
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent,
            ModuleDecl = module,
            Throws = false,
            IsAsync = false,
        };
        foreach (var arg in ctor.CSSignature)
            arg.ParentDecl = ctor;
        parent.Methods.Add(ctor);
        return ctor;
    }

    private static string EmitConstructorInSession(MethodDecl ctor, TypeDatabase db)
    {
        var cs = new StringWriter();
        var env = new MethodEnvironment(ctor, db)
        {
            EmittedProjectedSignatures = new HashSet<string>(),
            ReservedOverloadShapes = new Dictionary<string, int>(),
        };
        var context = TypeHandlerContext.Empty with { EmissionContext = new ModuleEmissionContext() };
        new ConstructorHandler(new NullLogger<ConstructorHandler>(), new HashSet<string>()).Emit(
            new CSharpWriter(cs), new SwiftWriter(new StringWriter()), env, new Conductor(new NullLoggerFactory()), context);
        return cs.ToString();
    }

    private static (string Cs, string Swift, BindingReport Report) Emit(ModuleDecl module, MethodDecl method, TypeDatabase db)
    {
        ReportCollector.Reset();
        ReportCollector.Start(module);
        try
        {
            var (cs, swift) = EmitInSession(method, db);
            return (cs, swift, ReportCollector.Complete()!);
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    private static (string Cs, string Swift) EmitInSession(MethodDecl method, TypeDatabase db,
        HashSet<string>? emittedSignatures = null)
    {
        var cs = new StringWriter();
        var swift = new StringWriter();
        var env = new MethodEnvironment(method, db)
        {
            EmittedProjectedSignatures = emittedSignatures ?? new HashSet<string>(),
            ReservedOverloadShapes = new Dictionary<string, int>(),
        };
        var context = TypeHandlerContext.Empty with { EmissionContext = new ModuleEmissionContext() };
        new MethodHandler(new NullLogger<MethodHandler>()).Emit(
            new CSharpWriter(cs), new SwiftWriter(swift), env, new Conductor(new NullLoggerFactory()), context);
        return (cs.ToString(), swift.ToString());
    }

    private static (TypeDatabase Db, ModuleDecl Module, ClassDecl Loader) CreateModel()
    {
        var db = new TypeDatabase { AsyncLibraryName = "TestModuleSwiftBindings" };
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        void Register(ModuleTypeDatabase m, string name, CSharpTypeName cs, TypeRecordFlags flags, TypeRecordKind kind, string accessor) =>
            m.RegisterType(SwiftTypeName.FromModuleQualifiedName(name), new TypeRecord
            {
                CSharpTypeName = cs, SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(name),
                MetadataAccessor = accessor, Flags = flags, Kind = kind,
            });
        Register(swiftModule, "Swift.Int", CSharpTypeName.NIntType, TypeRecordFlags.Frozen, TypeRecordKind.Struct, "$sSiMa");
        Register(swiftModule, "Swift.String", CSharpTypeName.FromNamespaceAndName("Swift.Runtime", "SwiftString"),
            TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement, TypeRecordKind.Struct, "$sSSMa");
        // Frozen, as the shipped Swift database declares it.
        Register(swiftModule, "Swift.Array", CSharpTypeName.FromNamespaceAndName("Swift.Runtime", "SwiftArray"),
            TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement, TypeRecordKind.Struct, "$sSaMa");
        Register(swiftModule, "Swift.Optional", CSharpTypeName.FromNamespaceAndName("Swift.Runtime", "SwiftOptional"),
            TypeRecordFlags.RequiresMemoryManagement, TypeRecordKind.Struct, "$sSqMa");
        db.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        Register(testModule, "TestModule.Loader", CSharpTypeName.FromNamespaceAndName("Swift.TestModule", "Loader"),
            TypeRecordFlags.None, TypeRecordKind.Class, "$s10TestModule6LoaderCMa");
        Register(testModule, "TestModule.Payload", CSharpTypeName.FromNamespaceAndName("Swift.TestModule", "Payload"),
            TypeRecordFlags.RequiresMemoryManagement, TypeRecordKind.Struct, "$s10TestModule7PayloadVMa");
        db.AddModuleDatabase(testModule);

        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var loader = new ClassDecl
        {
            Name = "Loader",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Loader"),
            MangledName = "$s10TestModule6LoaderCN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = module,
            ModuleDecl = module,
        };
        module.Types.Add(loader);
        return (db, module, loader);
    }
}
