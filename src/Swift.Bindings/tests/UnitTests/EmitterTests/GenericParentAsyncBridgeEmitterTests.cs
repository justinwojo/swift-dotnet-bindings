// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Which async members of generic types the generic-parent async bridge owns, which of those it
/// binds, and the reason it gives for the ones it refuses. The validation pipeline defers to the
/// same verdict, so the pipeline cases below assert the two agree.
/// </summary>
public class GenericParentAsyncBridgeEmitterTests
{
    private const string Generic = "τ_0_0";

    [Theory]
    [InlineData("Swift.Int32")]
    [InlineData("Swift.Int")]
    [InlineData("Swift.Bool")]
    [InlineData("Swift.Double")]
    public void Evaluate_PrimitiveResult_AcceptsAsValue(string swiftType)
    {
        var (method, db) = CreateAsyncMember(new NamedTypeSpec(swiftType));

        var verdict = GenericParentAsyncBridgeEmitter.Evaluate(method, db);

        Assert.True(verdict.IsCandidate);
        Assert.Null(verdict.Refusal);
        Assert.Equal(GenericParentAsyncBridgeEmitter.ResultKind.Value, verdict.Plan!.Kind);
        Assert.False(string.IsNullOrEmpty(verdict.Plan.CSharpResultType));
    }

    [Fact]
    public void Evaluate_ParentGenericResult_AcceptsAsTheClassTypeParameter()
    {
        var (method, db) = CreateAsyncMember(new NamedTypeSpec(Generic));

        var plan = GenericParentAsyncBridgeEmitter.Evaluate(method, db).Plan;

        Assert.NotNull(plan);
        Assert.Equal(GenericParentAsyncBridgeEmitter.ResultKind.Value, plan!.Kind);
        Assert.True(GenericContext.FromType(plan.Parent).TryResolve(Generic, out var cs));
        Assert.Equal(cs, plan.CSharpResultType);
    }

    [Fact]
    public void Evaluate_OptionalOfParentGeneric_AcceptsAsNilCapable()
    {
        // `Optional<Value>` is the shape whose nil a value-type T? cannot carry; the bridge reads a
        // nil slot as nil and the nil-capable Try…Async companion reports it.
        var (method, db) = CreateAsyncMember(new NamedTypeSpec("Swift.Optional", new NamedTypeSpec(Generic)));

        var plan = GenericParentAsyncBridgeEmitter.Evaluate(method, db).Plan;

        Assert.NotNull(plan);
        Assert.Equal(GenericParentAsyncBridgeEmitter.ResultKind.OptionalGenericParameter, plan!.Kind);
    }

    [Fact]
    public void SpellResultType_NamesTheClassGenericByItsDeclaredName()
    {
        // The annotation sits in an extension of the class, where `Value` is in scope and the ABI's
        // `τ_0_0` names nothing.
        var (method, db) = CreateAsyncMember(new NamedTypeSpec(Generic));
        var parent = GenericParentAsyncBridgeEmitter.Evaluate(method, db).Plan!.Parent;

        Assert.Equal("Value", GenericParentAsyncBridgeEmitter.SpellResultType(new NamedTypeSpec(Generic), parent, "TestModule"));
        var optional = GenericParentAsyncBridgeEmitter.SpellResultType(
            new NamedTypeSpec("Swift.Optional", new NamedTypeSpec(Generic)), parent, "TestModule");
        Assert.Contains("Value", optional);
        Assert.DoesNotContain("τ", optional);
    }

    [Fact]
    public void Evaluate_VoidResult_AcceptsAsVoid()
    {
        var (method, db) = CreateAsyncMember(TupleTypeSpec.Empty);

        var plan = GenericParentAsyncBridgeEmitter.Evaluate(method, db).Plan;

        Assert.NotNull(plan);
        Assert.Equal(GenericParentAsyncBridgeEmitter.ResultKind.Void, plan!.Kind);
        Assert.Null(plan.CSharpResultType);
    }

    [Fact]
    public void Evaluate_PrimitiveParameters_AreCarried()
    {
        var (method, db) = CreateAsyncMember(new NamedTypeSpec("Swift.Int32"),
            ("returnNil", new NamedTypeSpec("Swift.Bool")), ("count", new NamedTypeSpec("Swift.Int")));

        var plan = GenericParentAsyncBridgeEmitter.Evaluate(method, db).Plan;

        Assert.NotNull(plan);
        Assert.Equal(new[] { "returnNil", "count" }, plan!.Arguments.Select(a => a.Name));
    }

    [Fact]
    public void Evaluate_NonPrimitiveParameter_RefusesNamingTheParameter()
    {
        var (method, db) = CreateAsyncMember(new NamedTypeSpec("Swift.Int32"),
            ("label", new NamedTypeSpec("Swift.String")));

        var verdict = GenericParentAsyncBridgeEmitter.Evaluate(method, db);

        Assert.True(verdict.IsCandidate);
        Assert.Null(verdict.Plan);
        Assert.Contains("'label'", verdict.Refusal);
    }

    [Theory]
    [InlineData("CoreFoundation.CGFloat")]
    [InlineData("CoreFoundation.CGPoint")]
    [InlineData("CoreFoundation.CGSize")]
    [InlineData("CoreFoundation.CGRect")]
    public void Evaluate_GeometryStructParameterOrResult_Refuses(string swiftType)
    {
        // A Swift primitive to the closure bridges, but not one the bridge's primitive mapping
        // carries the way Swift passes it.
        var (byParameter, db) = CreateAsyncMember(new NamedTypeSpec("Swift.Int32"), ("origin", new NamedTypeSpec(swiftType)));
        var parameterVerdict = GenericParentAsyncBridgeEmitter.Evaluate(byParameter, db);
        Assert.Null(parameterVerdict.Plan);
        Assert.Contains("'origin'", parameterVerdict.Refusal);

        var (byResult, db2) = CreateAsyncMember(new NamedTypeSpec(swiftType));
        var resultVerdict = GenericParentAsyncBridgeEmitter.Evaluate(byResult, db2);
        Assert.True(resultVerdict.IsCandidate);
        Assert.Null(resultVerdict.Plan);
    }

    [Fact]
    public void Evaluate_GenericParameterArgument_Refuses()
    {
        var (method, db) = CreateAsyncMember(TupleTypeSpec.Empty, ("value", new NamedTypeSpec(Generic)));

        var verdict = GenericParentAsyncBridgeEmitter.Evaluate(method, db);

        Assert.Null(verdict.Plan);
        Assert.Contains("'value'", verdict.Refusal);
    }

    [Fact]
    public void Evaluate_StdlibContainerResult_RefusesNamingTheResult()
    {
        var resultSpec = new NamedTypeSpec("Swift.Array", new NamedTypeSpec(Generic));
        var (method, db) = CreateAsyncMember(resultSpec);

        var verdict = GenericParentAsyncBridgeEmitter.Evaluate(method, db);

        Assert.Null(verdict.Plan);
        Assert.Contains(resultSpec.ToString(), verdict.Refusal);
    }

    [Fact]
    public void Evaluate_ConstrainedGenericParameter_Refuses()
    {
        // The bridge passes the class's metadata only; a constrained parameter also needs its
        // witness table, which the metadata accessor would read from an argument nobody passes.
        var (method, db) = CreateAsyncMember(new NamedTypeSpec("Swift.Int32"),
            constrainParent: true);

        var verdict = GenericParentAsyncBridgeEmitter.Evaluate(method, db);

        Assert.Null(verdict.Plan);
        Assert.Contains("witness tables", verdict.Refusal);
    }

    [Fact]
    public void Evaluate_DirectMode_RefusesBecauseThereIsNoWrapper()
    {
        var (method, db) = CreateAsyncMember(new NamedTypeSpec("Swift.Int32"), wrapperLibrary: null);

        var verdict = GenericParentAsyncBridgeEmitter.Evaluate(method, db);

        Assert.True(verdict.IsCandidate);
        Assert.Contains("wrapper", verdict.Refusal);
    }

    [Fact]
    public void Evaluate_ObjCRootedParent_Refuses()
    {
        var (method, db) = CreateAsyncMember(new NamedTypeSpec("Swift.Int32"));
        ((ClassDecl)method.ParentDecl!).IsObjCRooted = true;

        var verdict = GenericParentAsyncBridgeEmitter.Evaluate(method, db);

        Assert.Null(verdict.Plan);
        Assert.Contains("Objective-C", verdict.Refusal);
    }

    [Fact]
    public void Evaluate_AsyncPropertyGetter_NamesItAsAProperty()
    {
        var (method, db) = CreateAsyncMember(new NamedTypeSpec("Swift.Array", new NamedTypeSpec(Generic)));
        method.AsyncPropertyName = "items";

        Assert.StartsWith("Async property", GenericParentAsyncBridgeEmitter.Evaluate(method, db).Refusal);
    }

    [Fact]
    public void Evaluate_NotOwnedShapes_AreNotCandidates()
    {
        // Sync members, constructors and members of non-generic or struct parents keep the gates
        // that already decide them.
        var (sync, db) = CreateAsyncMember(new NamedTypeSpec("Swift.Int32"));
        sync.IsAsync = false;
        Assert.False(GenericParentAsyncBridgeEmitter.Evaluate(sync, db).IsCandidate);

        var (constructor, db2) = CreateAsyncMember(new NamedTypeSpec("Swift.Int32"));
        constructor.IsConstructor = true;
        Assert.False(GenericParentAsyncBridgeEmitter.Evaluate(constructor, db2).IsCandidate);

        var (nonGeneric, db3) = CreateAsyncMember(new NamedTypeSpec("Swift.Int32"), genericParent: false);
        Assert.False(GenericParentAsyncBridgeEmitter.Evaluate(nonGeneric, db3).IsCandidate);

        var (structMember, db4) = CreateAsyncMember(new NamedTypeSpec("Swift.Int32"), structParent: true);
        Assert.False(GenericParentAsyncBridgeEmitter.Evaluate(structMember, db4).IsCandidate);
    }

    /// <summary>
    /// A static member of a generic class takes the class's generic metadata in Swift's implicit
    /// registers just as an instance member does, and has no receiver. The bridge carries it with the
    /// metadata alone: an async static (declared async, or lifted by its global actor) binds like an
    /// instance member and is refused for the same shapes.
    /// </summary>
    [Theory]
    [InlineData("Swift.Int32")]
    [InlineData(Generic)]
    public void Evaluate_StaticMember_IsBridgedWithoutAReceiver(string resultType)
    {
        var (method, db) = CreateAsyncMember(new NamedTypeSpec(resultType), ("count", new NamedTypeSpec("Swift.Int32")));
        method.MethodType = MethodType.Static;

        var verdict = GenericParentAsyncBridgeEmitter.Evaluate(method, db);

        Assert.True(verdict.IsCandidate);
        Assert.Null(verdict.Refusal);
        Assert.Equal(GenericParentAsyncBridgeEmitter.ResultKind.Value, verdict.Plan!.Kind);
        Assert.True(Validate(method, db).ShouldEmit);

        var (refused, db2) = CreateAsyncMember(new NamedTypeSpec(resultType), ("label", new NamedTypeSpec("Swift.String")));
        refused.MethodType = MethodType.Static;
        var result = Validate(refused, db2);
        Assert.False(result.ShouldEmit);
        Assert.Contains("'label'", result.Details);
    }

    /// <summary>
    /// A static member of a generic struct has no receiver either, so nothing in the bridge depends on
    /// the parent being a class: it binds with the struct's metadata alone, and is refused for the
    /// shapes a class's static is, naming the struct. Before, it was not a candidate and kept the
    /// generic-parent ABI skip.
    /// </summary>
    [Theory]
    [InlineData("Swift.Int32")]
    [InlineData(Generic)]
    public void Evaluate_GenericStructStatic_IsBridgedWithoutAReceiver(string resultType)
    {
        var (method, db) = CreateAsyncMember(new NamedTypeSpec(resultType), structParent: true,
            parameters: new[] { ("count", (TypeSpec)new NamedTypeSpec("Swift.Int32")) });
        method.MethodType = MethodType.Static;

        var verdict = GenericParentAsyncBridgeEmitter.Evaluate(method, db);

        Assert.True(verdict.IsCandidate);
        Assert.Null(verdict.Refusal);
        Assert.True(verdict.Plan!.IsStatic);
        Assert.True(Validate(method, db).ShouldEmit);

        var (constrained, db2) = CreateAsyncMember(new NamedTypeSpec(resultType), structParent: true, constrainParent: true);
        constrained.MethodType = MethodType.Static;
        Assert.Contains("on a generic struct", GenericParentAsyncBridgeEmitter.Evaluate(constrained, db2).Refusal);
    }

    [Fact]
    public void Evaluate_MethodOwnGeneric_IsNotACandidate()
    {
        var (method, db) = CreateAsyncMember(new NamedTypeSpec("Swift.Int32"));
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new(Generic, Generic, new List<GenericParameterConformance>(), new List<GenericParameterConformance>()),
            new("τ_1_0", "τ_1_0", new List<GenericParameterConformance>(), new List<GenericParameterConformance>()),
        };

        Assert.False(GenericParentAsyncBridgeEmitter.Evaluate(method, db).IsCandidate);
    }

    // ── Pipeline agreement ────────────────────────────────────────────────

    [Theory]
    [InlineData("Swift.Int32")]
    [InlineData(Generic)]
    public void ValidateMethodEmission_AcceptedMember_PassesTheGenericParentGates(string resultType)
    {
        // Before the bridge, both shapes were refused: a plain result by the generic-parent ABI
        // gate (Gate 4a), a T result by the callback gate (Gate 3).
        var (method, db) = CreateAsyncMember(new NamedTypeSpec(resultType));

        var result = Validate(method, db);

        Assert.True(result.ShouldEmit, result.Details);
    }

    [Theory]
    [InlineData("Swift.Int32")]
    [InlineData(Generic)]
    public void ValidateMethodEmission_RefusedMember_ReportsTheBridgeReason(string resultType)
    {
        var (method, db) = CreateAsyncMember(new NamedTypeSpec(resultType),
            ("label", new NamedTypeSpec("Swift.String")));

        var result = Validate(method, db);

        Assert.False(result.ShouldEmit);
        Assert.Equal(SkipReason.GenericTypeCallback, result.Reason);
        Assert.Contains("'label'", result.Details);
    }

    [Fact]
    public void ValidateMethodEmission_StructParent_KeepsTheAbiSkip()
    {
        var (method, db) = CreateAsyncMember(new NamedTypeSpec("Swift.Int32"), structParent: true);

        var result = Validate(method, db);

        Assert.False(result.ShouldEmit);
        Assert.Equal(SkipReason.GenericTypeCallback, result.Reason);
        Assert.Contains("generic parent", result.Details);
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static ValidationResult Validate(MethodDecl method, TypeDatabase db)
    {
        var pipeline = new MemberValidationPipeline(db);
        var pinvokeCtx = new PInvokeHelperContext("Source_PInvoke", new[] { "TValue" });
        var validationCtx = new ValidationContext(db, pinvokeCtx, new ModuleEmissionContext(), null, null, null, null);
        return pipeline.ValidateMethodEmission(method, validationCtx);
    }

    private static (MethodDecl Method, TypeDatabase Db) CreateAsyncMember(
        TypeSpec returnType,
        params (string Name, TypeSpec Type)[] parameters) =>
        CreateAsyncMember(returnType, wrapperLibrary: "TestModuleSwiftBindings", parameters: parameters);

    private static (MethodDecl Method, TypeDatabase Db) CreateAsyncMember(
        TypeSpec returnType,
        string? wrapperLibrary = "TestModuleSwiftBindings",
        bool genericParent = true,
        bool structParent = false,
        bool constrainParent = false,
        (string Name, TypeSpec Type)[]? parameters = null)
    {
        var db = new TypeDatabase { AsyncLibraryName = wrapperLibrary };
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        foreach (var (name, cs) in new[] { ("Int", CSharpTypeName.NIntType), ("Int32", CSharpTypeName.FromNamespaceAndName("System", "Int32")) })
        {
            swiftModule.RegisterType(SwiftTypeName.FromModuleQualifiedName($"Swift.{name}"), new TypeRecord
            {
                CSharpTypeName = cs,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"Swift.{name}"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
            });
        }
        db.AddModuleDatabase(swiftModule);

        var moduleDecl = new ModuleDecl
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
        var conformances = constrainParent
            ? new List<GenericParameterConformance> { new GenericParameterConformance(new[] { Generic }, SwiftTypeName.FromModuleQualifiedName("Swift.Hashable"), ConformanceKind.Protocol) }
            : new List<GenericParameterConformance>();
        var genericParameters = genericParent
            ? new List<GenericArgumentDecl> { new(Generic, "Value", conformances, new List<GenericParameterConformance>()) }
            : new List<GenericArgumentDecl>();

        TypeDecl parent = structParent
            ? new StructDecl
            {
                Name = "Source",
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Source"),
                MangledName = "$s10TestModule6SourceVN",
                IsFrozen = false,
                MetadataAccessor = "$s10TestModule6SourceVMa",
                Properties = new List<PropertyDecl>(),
                Methods = new List<MethodDecl>(),
                Types = new List<TypeDecl>(),
                Operators = new List<OperatorDecl>(),
                Subscripts = new List<SubscriptDecl>(),
                GenericParameters = genericParameters,
                Conformances = new List<TypeConformance>(),
                ParentDecl = moduleDecl,
                ModuleDecl = moduleDecl,
            }
            : new ClassDecl
            {
                Name = "Source",
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Source"),
                MangledName = "$s10TestModule6SourceCN",
                Properties = new List<PropertyDecl>(),
                Methods = new List<MethodDecl>(),
                Types = new List<TypeDecl>(),
                Operators = new List<OperatorDecl>(),
                Subscripts = new List<SubscriptDecl>(),
                GenericParameters = genericParameters,
                Conformances = new List<TypeConformance>(),
                ParentDecl = moduleDecl,
                ModuleDecl = moduleDecl,
            };
        moduleDecl.Types.Add(parent);

        var signature = new List<ArgumentDecl> { Argument("", returnType, moduleDecl) };
        foreach (var (name, type) in parameters ?? Array.Empty<(string, TypeSpec)>())
            signature.Add(Argument(name, type, moduleDecl));

        var method = new MethodDecl
        {
            Name = "load",
            MangledName = "$s10TestModule6SourceC4loadyxyYaF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = signature,
            GenericParameters = genericParent
                ? new List<GenericArgumentDecl> { new(Generic, Generic, new List<GenericParameterConformance>(), new List<GenericParameterConformance>()) }
                : new List<GenericArgumentDecl>(),
            ParentDecl = parent,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = true,
            IsSynthesizedAccessor = false,
        };
        return (method, db);
    }

    private static ArgumentDecl Argument(string name, TypeSpec type, ModuleDecl moduleDecl) => new()
    {
        SwiftTypeSpec = type,
        Name = name,
        PrivateName = name,
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = moduleDecl,
    };
}
