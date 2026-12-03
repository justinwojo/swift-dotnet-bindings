// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Unit tests for DefaultParameterOverloadEmitter.
/// Validates CountTrailingDefaults, BuildOverloadDecl, and TryEmitOverloads skip guards.
/// </summary>
public class DefaultParameterOverloadEmitterTests
{
    #region CountTrailingDefaults Tests

    [Fact]
    public void CountTrailingDefaults_ZeroParams_ReturnsZero()
    {
        var method = CreateMethodWithArgs();
        Assert.Equal(0, DefaultParameterOverloadEmitter.CountTrailingDefaults(method));
    }

    [Fact]
    public void CountTrailingDefaults_AllDefaults_ReturnsAll()
    {
        var method = CreateMethodWithArgs(
            CreateArg("limit", hasDefault: true),
            CreateArg("offset", hasDefault: true),
            CreateArg("page", hasDefault: true));
        Assert.Equal(3, DefaultParameterOverloadEmitter.CountTrailingDefaults(method));
    }

    [Fact]
    public void CountTrailingDefaults_NonTrailingOnly_ReturnsZero()
    {
        // (query: String = "", page: Int) — default is NOT trailing
        var method = CreateMethodWithArgs(
            CreateArg("query", hasDefault: true),
            CreateArg("page", hasDefault: false));
        Assert.Equal(0, DefaultParameterOverloadEmitter.CountTrailingDefaults(method));
    }

    [Fact]
    public void CountTrailingDefaults_Mixed_ReturnsTrailingCount()
    {
        // (query: String, limit: Int = 10, offset: Int = 0) — 2 trailing defaults
        var method = CreateMethodWithArgs(
            CreateArg("query", hasDefault: false),
            CreateArg("limit", hasDefault: true),
            CreateArg("offset", hasDefault: true));
        Assert.Equal(2, DefaultParameterOverloadEmitter.CountTrailingDefaults(method));
    }

    [Fact]
    public void CountTrailingDefaults_OneTrailing_ReturnsOne()
    {
        var method = CreateMethodWithArgs(
            CreateArg("name", hasDefault: false),
            CreateArg("verbose", hasDefault: true));
        Assert.Equal(1, DefaultParameterOverloadEmitter.CountTrailingDefaults(method));
    }

    #endregion

    #region BuildOverloadDecl Tests

    [Fact]
    public void BuildOverloadDecl_UsesTheWrapperLibraryAndMarksTheShimCall()
    {
        // The reduced-arity overload calls the _dbw_ shim, which takes widened parameters by
        // address. The gate-reduced clone calls the declaration by name, so it is not marked.
        var method = CreateMethodWithArgs(
            CreateArg("a", hasDefault: false),
            CreateArg("b", hasDefault: true));

        method.UsesWrapperLibrary = false;
        var overload = DefaultParameterOverloadEmitter.BuildOverloadDecl(method, trimCount: 1);
        var gateReduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.False(method.CallsDefaultArgumentShim);
        Assert.True(overload.UsesWrapperLibrary);
        Assert.True(overload.CallsDefaultArgumentShim);
        Assert.False(gateReduced.CallsDefaultArgumentShim);
    }

    [Fact]
    public void BuildOverloadDecl_KeepsTheSimulatorOnlyRefusal()
    {
        // A shorter overload of a member the device slice lacks reaches the same missing symbol,
        // so it must refuse the call off the simulator exactly as the full-arity member does.
        var method = CreateMethodWithArgs(
            CreateArg("a", hasDefault: false),
            CreateArg("b", hasDefault: true));
        method.IsSimulatorOnly = true;

        Assert.True(DefaultParameterOverloadEmitter.BuildOverloadDecl(method, trimCount: 1).IsSimulatorOnly);
        Assert.True(DefaultParameterOverloadEmitter.BuildOverloadDeclDropping(method.MangledName, method, [1]).IsSimulatorOnly);
        Assert.True(DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1).IsSimulatorOnly);
        Assert.Contains(SimulatorOnlyMembers.Remark,
            DefaultParameterOverloadEmitter.BuildOverloadDecl(method, trimCount: 1).Documentation!.Remarks);
    }

    [Fact]
    public void BuildOverloadDecl_PreservesOwnershipOnKeptParam()
    {
        // Regression: Ownership is an intrinsic, position-independent property of a parameter.
        // A `consuming` (Owned) parameter that survives into a trimmed default-overload must
        // keep Ownership.Owned — otherwise it reverts to Default and routes off the
        // .move()/MarkConsumed path → double-free.
        // Repro shape: func f(_ resource: consuming TrackedResource, flags: Int = 0).
        var resource = CreateArg("resource", hasDefault: false);
        resource.Ownership = ParameterOwnership.Owned;
        var method = CreateMethodWithArgs(
            resource,
            CreateArg("flags", hasDefault: true));

        // Trim the trailing default; `resource` is kept.
        var overload = DefaultParameterOverloadEmitter.BuildOverloadDecl(method, trimCount: 1);

        Assert.Equal(2, overload.CSSignature.Count); // return + resource
        var keptResource = overload.CSSignature[1];
        Assert.Equal("resource", keptResource.Name);
        Assert.Equal(ParameterOwnership.Owned, keptResource.Ownership);
    }

    [Fact]
    public void BuildOverloadDecl_PreservesBorrowingOwnershipOnKeptParam()
    {
        // Shared (borrowing, +0) must also survive cloning — losing the distinction between
        // Owned and Shared is the exact bug the Ownership field exists to prevent.
        var resource = CreateArg("resource", hasDefault: false);
        resource.Ownership = ParameterOwnership.Shared;
        var method = CreateMethodWithArgs(
            resource,
            CreateArg("flags", hasDefault: true));

        var overload = DefaultParameterOverloadEmitter.BuildOverloadDecl(method, trimCount: 1);

        Assert.Equal(ParameterOwnership.Shared, overload.CSSignature[1].Ownership);
    }

    #endregion

    #region BuildGateReducedDecl Tests

    [Fact]
    public void BuildGateReducedDecl_DropsTrailingParametersAndKeepsOriginalSymbol()
    {
        // Unlike BuildOverloadDecl (which forces a DBW_ silgen-shim symbol), the gate-reduced
        // clone keeps the original silgen MangledName: it is routed back through the normal
        // handler as a fresh primary that calls the Swift declaration directly (Swift supplies
        // the dropped trailing default).
        var method = CreateMethodWithArgs(
            CreateArg("tip", hasDefault: false),
            CreateArg("arrowEdge", hasDefault: true));

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.Equal(method.MangledName, reduced.MangledName);
        // Contrast with BuildOverloadDecl, which forces a _dbw_ silgen-shim symbol.
        Assert.DoesNotContain("_dbw_", reduced.MangledName);

        // CSSignature[0] is the return type; one kept param remains.
        Assert.Equal(2, reduced.CSSignature.Count);
        Assert.Equal("tip", reduced.CSSignature[1].Name);
    }

    [Fact]
    public void BuildGateReducedDecl_DoesNotForceWrapperLibrary()
    {
        // BuildOverloadDecl unconditionally sets UsesWrapperLibrary=true; the gate-reduced
        // clone must carry the original's value through unchanged so the handler makes its own
        // @_cdecl wrapper decision (forcing it true would mis-trip ShouldEmitWrapper).
        var method = CreateMethodWithArgs(
            CreateArg("tip", hasDefault: false),
            CreateArg("arrowEdge", hasDefault: true));
        method.UsesWrapperLibrary = false;

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.False(reduced.UsesWrapperLibrary);
    }

    [Fact]
    public void BuildGateReducedDecl_PreservesConstructorAndFailability()
    {
        var method = CreateMethodWithArgs(
            CreateArg("tip", hasDefault: false),
            CreateArg("arrowEdge", hasDefault: true));
        method.IsConstructor = true;
        method.IsFailable = true;

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.True(reduced.IsConstructor);
        Assert.True(reduced.IsFailable);
    }

    [Fact]
    public void BuildGateReducedDecl_PreservesOwnershipOnKeptParam()
    {
        // Ownership is an intrinsic, position-independent property; a kept consuming param must
        // not silently revert to Default (same double-free hazard BuildOverloadDecl guards).
        var resource = CreateArg("resource", hasDefault: false);
        resource.Ownership = ParameterOwnership.Owned;
        var method = CreateMethodWithArgs(
            resource,
            CreateArg("flags", hasDefault: true));

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.Equal(ParameterOwnership.Owned, reduced.CSSignature[1].Ownership);
    }

    [Fact]
    public void BuildGateReducedDecl_PreservesOverrideFlag()
    {
        // The reduced decl re-enters emission as a fresh primary; a dropped IsOverride would emit
        // a name-hiding method instead of a C# override, breaking managed polymorphism.
        var method = CreateMethodWithArgs(
            CreateArg("tip", hasDefault: false),
            CreateArg("arrowEdge", hasDefault: true));
        method.IsOverride = true;

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.True(reduced.IsOverride);
    }

    [Fact]
    public void BuildOverloadDecl_PreservesActorIsolationFlags()
    {
        // The trimmed overload's own @_cdecl wrapper decides its @MainActor annotation from these
        // flags, so dropping them leaves a nonisolated wrapper calling a main-actor shim.
        var method = CreateMethodWithArgs(
            CreateArg("name", hasDefault: false),
            CreateArg("options", hasDefault: true));
        method.IsActorIsolated = true;
        method.IsMainActorIsolated = true;
        method.IsNonisolated = false;

        var overload = DefaultParameterOverloadEmitter.BuildOverloadDecl(method, trimCount: 1);

        Assert.True(overload.IsActorIsolated);
        Assert.True(overload.IsMainActorIsolated);

        var nonisolated = CreateMethodWithArgs(
            CreateArg("name", hasDefault: false),
            CreateArg("options", hasDefault: true));
        nonisolated.IsNonisolated = true;
        Assert.True(DefaultParameterOverloadEmitter.BuildOverloadDecl(nonisolated, trimCount: 1).IsNonisolated);
    }

    [Fact]
    public void BuildGateReducedDecl_PreservesActorIsolationFlags()
    {
        // A dropped @MainActor flag makes the reduced @_cdecl wrapper omit its actor annotation
        // → Swift "call to main actor-isolated ... in a synchronous nonisolated context" error.
        var method = CreateMethodWithArgs(
            CreateArg("tip", hasDefault: false),
            CreateArg("arrowEdge", hasDefault: true));
        method.IsActorIsolated = true;
        method.IsMainActorIsolated = true;

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.True(reduced.IsActorIsolated);
        Assert.True(reduced.IsMainActorIsolated);
    }

    [Fact]
    public void BuildGateReducedDecl_PreservesSpiProtectedFlag()
    {
        // A dropped @_spi flag lets a non-externally-callable member slip past the rescue's
        // re-validation (which only sees the clone), then fail to link from the wrapper module.
        var method = CreateMethodWithArgs(
            CreateArg("tip", hasDefault: false),
            CreateArg("arrowEdge", hasDefault: true));
        method.IsSpiProtected = true;

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.True(reduced.IsSpiProtected);
    }

    [Fact]
    public void BuildGateReducedDecl_PreservesFinalAndExtensionFlags()
    {
        // IsFinal / IsExtensionMethod drive dispatch (Tj thunk vs direct/static symbol); a wrong
        // value here computes the wrong entry-point symbol on any non-wrapped fallback path.
        var method = CreateMethodWithArgs(
            CreateArg("tip", hasDefault: false),
            CreateArg("arrowEdge", hasDefault: true));
        method.IsFinal = true;
        method.IsExtensionMethod = true;

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.True(reduced.IsFinal);
        Assert.True(reduced.IsExtensionMethod);
    }

    [Fact]
    public void BuildGateReducedDecl_PreservesSelfOwnership()
    {
        // consuming/borrowing self (funcSelfKind) is distinct from per-parameter Ownership; a lost
        // IsConsuming on a ~Copyable parent reverts the wrapper off the move()/MarkConsumed path.
        var method = CreateMethodWithArgs(
            CreateArg("tip", hasDefault: false),
            CreateArg("arrowEdge", hasDefault: true));
        method.IsConsuming = true;

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.True(reduced.IsConsuming);
    }

    [Fact]
    public void BuildGateReducedDecl_PreservesTypedThrows()
    {
        // Typed throws forces a @_cdecl wrapper (swifterror register carries a raw typed value);
        // dropping ThrownErrorType would mis-route error extraction.
        var method = CreateMethodWithArgs(
            CreateArg("tip", hasDefault: false),
            CreateArg("arrowEdge", hasDefault: true));
        method.Throws = true;
        method.ThrownErrorType = new NamedTypeSpec("TestModule.ParseError");

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.NotNull(reduced.ThrownErrorType);
        Assert.True(reduced.HasTypedThrows);
    }

    [Fact]
    public void BuildGateReducedDecl_ResetsEmissionMutableState()
    {
        // The clone re-enters dedup + emission as a fresh primary, so any emission-time state from
        // the source must NOT leak in (it would mis-route the P/Invoke or claim a stale name).
        var method = CreateMethodWithArgs(
            CreateArg("tip", hasDefault: false),
            CreateArg("arrowEdge", hasDefault: true));
        method.MarkEmitted();
        method.EmittedCSharpName = "StaleName";
        method.UsesCdeclMethodWrapper = true;

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.False(reduced.WasEmitted);
        Assert.Null(reduced.EmittedCSharpName);
        Assert.Equal(WrapperStrategy.None, reduced.WrapperStrategy);
    }

    [Fact]
    public void BuildGateReducedDecl_SetsGateReducedOverloadFlag()
    {
        // The clone keeps the full-ABI MangledName but emits fewer args, so it MUST be realized by
        // a @_cdecl wrapper (which fills the dropped defaults), never a native thunk (which would
        // `bl` the full symbol with the dropped param's register uninitialized). The flag forces
        // that: NativeThunkEmitter.ShouldEmitThunk returns false for any decl carrying it.
        var method = CreateMethodWithArgs(
            CreateArg("tip", hasDefault: false),
            CreateArg("arrowEdge", hasDefault: true));
        Assert.False(method.IsGateReducedOverload);

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.True(reduced.IsGateReducedOverload);
    }

    [Fact]
    public void BuildGateReducedDecl_PreservesConstLiteralOnKeptParam()
    {
        // A kept _const param must stay _const: the wrap-required gate consults IsConstLiteral via
        // the @_cdecl eligibility check, which REJECTS _const params (the boundary passes a runtime
        // value to a compile-time-literal parameter). A dropped flag would let the gate accept a
        // candidate the emitter then can't compile.
        var min = CreateArg("min", hasDefault: false);
        min.IsConstLiteral = true;
        var method = CreateMethodWithArgs(
            min,
            CreateArg("arrowEdge", hasDefault: true));

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.True(reduced.CSSignature[1].IsConstLiteral);
    }

    [Fact]
    public void BuildGateReducedDecl_PreservesSubscriptIndexAndDefaultExpressionOnKeptParam()
    {
        // IsUnlabeledSubscriptIndex selects `_` vs the real label; SwiftDefaultExpression is the
        // raw default text. Both are per-parameter parser facts the kept arg must carry over.
        var idx = CreateArg("index0", hasDefault: false);
        idx.IsUnlabeledSubscriptIndex = true;
        var kept = CreateArg("kept", hasDefault: true);
        kept.SwiftDefaultExpression = "7";
        var method = CreateMethodWithArgs(
            idx,
            kept,
            CreateArg("trailing", hasDefault: true));

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, dropCount: 1);

        Assert.True(reduced.CSSignature[1].IsUnlabeledSubscriptIndex);
        Assert.Equal("7", reduced.CSSignature[2].SwiftDefaultExpression);
    }

    #endregion

    #region TryEmitOverloads Skip Guard Tests

    [Fact]
    public void TryEmitOverloads_GenericParentType_SkipsOverloads()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericContainer");

        var parentDecl = new StructDecl
        {
            Name = "GenericContainer",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.GenericContainer"),
            MangledName = "$s10TestModule16GenericContainerVN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("T", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
            },
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            IsFrozen = true,
            MetadataAccessor = "$s10TestModule16GenericContainerVMa"
        };

        var method = new MethodDecl
        {
            Name = "process",
            MangledName = "$s10TestModule16GenericContainerV7processSiyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("value", hasDefault: true)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);

        var (csOutput, swiftOutput) = EmitOverloads(method, typeDb);

        // Generic parent type → no overloads emitted
        Assert.Empty(csOutput);
        Assert.Empty(swiftOutput);
    }

    [Fact]
    public void TryEmitOverloads_SiblingCollision_SkipsOverload()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Fetcher");

        var parentDecl = new StructDecl
        {
            Name = "Fetcher",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Fetcher"),
            MangledName = "$s10TestModule7FetcherVN",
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
            MetadataAccessor = "$s10TestModule7FetcherVMa"
        };

        // Existing sibling: fetch(query: Int) — 1 param
        var existingSibling = new MethodDecl
        {
            Name = "fetch",
            MangledName = "$s10TestModule7FetcherV5fetchySiF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("query", hasDefault: false)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(existingSibling);

        // Method with default: fetch(query: Int, limit: Int = 10) — trim=1 would produce fetch(query:)
        // which collides with the existing sibling
        var method = new MethodDecl
        {
            Name = "fetch",
            MangledName = "$s10TestModule7FetcherV5fetchySi_SitF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("query", hasDefault: false),
                CreateArg("limit", hasDefault: true)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);

        var (csOutput, swiftOutput) = EmitOverloads(method, typeDb);

        // Sibling collision → overload skipped
        Assert.Empty(csOutput);
        Assert.Empty(swiftOutput);
    }

    [Fact]
    public void TryEmitOverloads_Constructor_NoBackticksInFuncName()
    {
        // Regression: constructors (Name="init") were getting backtick-escaped
        // via ParserNameToSwift, producing `_dbw_`init`_HASH_N` — invalid Swift syntax.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Counter");

        var parentDecl = new StructDecl
        {
            Name = "Counter",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Counter"),
            MangledName = "$s10TestModule7CounterVN",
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
            MetadataAccessor = "$s10TestModule7CounterVMa"
        };

        var method = new MethodDecl
        {
            Name = "init",
            MangledName = "$s10TestModule7CounterVySiSiSitcfC",
            MethodType = MethodType.Instance,
            IsConstructor = true,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("start", hasDefault: false),
                CreateArg("step", hasDefault: false),
                CreateArg("limit", hasDefault: true)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);

        var (_, swiftOutput) = EmitOverloads(method, typeDb);

        // Must contain _dbw_init_ (no backticks)
        Assert.Contains("_dbw_init_", swiftOutput);
        // Must NOT contain backtick-escaped init
        Assert.DoesNotContain("`init`", swiftOutput);
        // Verify it's a valid static func declaration
        Assert.Contains("public static func _dbw_init_", swiftOutput);
    }

    [Fact]
    public void TryEmitOverloads_ProjectedKeyCollision_SkipsOverload()
    {
        // An explicit 1-param overload collides with the trimmed default-param overload
        // after C# projection.
        // find(query: Int, limit: Int = 10) → trimmed to find(query: Int)
        // find(query: Int) → explicit 1-param overload
        // Both produce the same projected C# key → skip the trimmed overload.
        var (moduleDecl, typeDb) = CreateTestEnvironment("SearchService");

        var parentDecl = new StructDecl
        {
            Name = "SearchService",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.SearchService"),
            MangledName = "$s10TestModule13SearchServiceVN",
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
            MetadataAccessor = "$s10TestModule13SearchServiceVMa"
        };

        // Explicit 1-param overload: find(query: Int)
        var explicitOverload = new MethodDecl
        {
            Name = "find",
            MangledName = "$s10TestModule13SearchServiceV4findySSSgSSF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("query", hasDefault: false)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(explicitOverload);

        // Method with default param: find(query: Int, limit: Int = 10)
        // Trimming limit produces find(query: Int) → collides with explicit overload
        var methodWithDefault = new MethodDecl
        {
            Name = "find",
            MangledName = "$s10TestModule13SearchServiceV4findySSSgSS_SitF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("query", hasDefault: false),
                CreateArg("limit", hasDefault: true)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(methodWithDefault);

        var (csOutput, swiftOutput) = EmitOverloads(methodWithDefault, typeDb);

        // Sibling collision with explicit overload → trimmed overload skipped
        Assert.Empty(csOutput);
        Assert.Empty(swiftOutput);
    }

    #endregion

    #region EC-5: Method-Level Generic Skip

    [Fact]
    public void TryEmitOverloads_MethodLevelGeneric_SkipsOverloads()
    {
        // EC-5: Method-level generics produce unresolved τ_0_0 type parameters
        // in wrapper code. TryEmitOverloads must skip these methods entirely.
        var (moduleDecl, typeDb) = CreateTestEnvironment("DataRequest");

        var parentDecl = new StructDecl
        {
            Name = "DataRequest",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.DataRequest"),
            MangledName = "$s10TestModule11DataRequestVN",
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
            MetadataAccessor = "$s10TestModule11DataRequestVMa"
        };

        // Method with method-level generic (τ_0_0 in parameter type)
        var method = new MethodDecl
        {
            Name = "publishResponse",
            MangledName = "$s10TestModule11DataRequestV15publishResponseyx_tF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                new ArgumentDecl
                {
                    Name = "serializer",
                    PrivateName = "serializer",
                    SwiftTypeSpec = new NamedTypeSpec("τ_0_0"),
                    HasDefaultArg = false,
                    IsInOut = false,
                    IsGeneric = true,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                CreateArg("queue", hasDefault: true)
            },
            // Method-level generic parameters — NOT class-level
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("T", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
            },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);

        var (csOutput, swiftOutput) = EmitOverloads(method, typeDb);

        // Method-level generic → no overloads emitted (would produce invalid τ_0_0 in Swift code)
        Assert.Empty(csOutput);
        Assert.Empty(swiftOutput);
    }

    [Fact]
    public void TryEmitOverloads_NonGenericMethod_EmitsOverloads()
    {
        // Verify that non-generic methods with defaults still produce overloads
        var (moduleDecl, typeDb) = CreateTestEnvironment("Processor");

        var parentDecl = new StructDecl
        {
            Name = "Processor",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Processor"),
            MangledName = "$s10TestModule9ProcessorVN",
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
            MetadataAccessor = "$s10TestModule9ProcessorVMa"
        };

        var method = new MethodDecl
        {
            Name = "process",
            MangledName = "$s10TestModule9ProcessorV7processSiyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("value", hasDefault: false),
                CreateArg("limit", hasDefault: true)
            },
            GenericParameters = new List<GenericArgumentDecl>(), // No method-level generics
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);

        var (csOutput, swiftOutput) = EmitOverloads(method, typeDb);

        // Non-generic → overloads should be emitted
        Assert.NotEmpty(swiftOutput);
        Assert.Contains("_dbw_process_", swiftOutput);
    }

    private static (TypeDecl Parent, MethodDecl Method) CreateStaticWithDefault(ModuleDecl moduleDecl, bool protocolExtension, bool? finalClass = null)
    {
        TypeDecl parentDecl = finalClass is { } isFinal
            ? new ClassDecl
            {
                Name = "Processor",
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Processor"),
                MangledName = "$s10TestModule9ProcessorCN",
                IsFinal = isFinal,
                Properties = new List<PropertyDecl>(),
                Methods = new List<MethodDecl>(),
                Types = new List<TypeDecl>(),
                Operators = new List<OperatorDecl>(),
                Subscripts = new List<SubscriptDecl>(),
                GenericParameters = new List<GenericArgumentDecl>(),
                Conformances = new List<TypeConformance>(),
                ParentDecl = moduleDecl,
                ModuleDecl = moduleDecl,
            }
            : new StructDecl
            {
                Name = "Processor",
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Processor"),
                MangledName = "$s10TestModule9ProcessorVN",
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
                MetadataAccessor = "$s10TestModule9ProcessorVMa"
            };
        var method = new MethodDecl
        {
            Name = "preset",
            MangledName = "$s10TestModule9ProcessorV6presetSiyFZ",
            MethodType = MethodType.Static,
            IsConstructor = false,
            IsProtocolExtensionMethod = protocolExtension,
            ExtendedProtocolName = protocolExtension ? "TestModule.Shaping" : null,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("value", hasDefault: false),
                CreateArg("limit", hasDefault: true)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);
        return (parentDecl, method);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryEmitOverloads_StaticProtocolExtensionMemberOfAClass_ShimCallsTheConformerType(bool finalClass)
    {
        // A `where Self == X` extension's static is reachable only on X: inside an extension of a
        // class, final or not, `Self` is the dynamic Self type, which Swift does not accept as X.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Processor");
        var (_, method) = CreateStaticWithDefault(moduleDecl, protocolExtension: true, finalClass: finalClass);

        var (_, swiftOutput) = EmitOverloads(method, typeDb);

        Assert.Contains("_dbw_preset_", swiftOutput);
        Assert.Contains("TestModule.Processor.preset(", swiftOutput);
        Assert.DoesNotContain("Self.preset(", swiftOutput);
    }

    [Fact]
    public void TryEmitOverloads_StaticProtocolExtensionMemberOfAValueType_ShimCallsSelf()
    {
        // In a value type's extension `Self` is the static type itself, so the spelling stays.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Processor");
        var (_, method) = CreateStaticWithDefault(moduleDecl, protocolExtension: true);

        var (_, swiftOutput) = EmitOverloads(method, typeDb);

        Assert.Contains("Self.preset(", swiftOutput);
    }

    [Fact]
    public void TryEmitOverloads_OrdinaryStaticMember_ShimCallsSelf()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Processor");
        var (_, method) = CreateStaticWithDefault(moduleDecl, protocolExtension: false);

        var (_, swiftOutput) = EmitOverloads(method, typeDb);

        Assert.Contains("Self.preset(", swiftOutput);
    }

    [Fact]
    public void TryEmitRecoveryOverloads_TrimKeepingAnUncarriedOptionalClosure_IsNotEmitted()
    {
        // The optional-closure bypass refused the full member, so its recovery offers only the
        // trims that leave the closure to Swift: a trim that kept it would publish the closure's
        // delegate over a P/Invoke that can only spell the closure as a placeholder type.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Processor");
        var (parentDecl, method) = CreateStaticWithDefault(moduleDecl, protocolExtension: false);
        method.MethodType = MethodType.Instance;
        var modifier = CreateArg("modifier", hasDefault: true);
        modifier.SwiftTypeSpec = TypeSpecParser.Parse("Swift.Optional<(inout Swift.Int) throws -> ()>")!;
        method.CSSignature.Add(modifier);
        var trailing = CreateArg("tail", hasDefault: true);
        method.CSSignature.Add(trailing);
        var closureHandler = new ClosureHandler(typeDb);
        Assert.False(closureHandler.IsSupportedClosure(closureHandler.GetClosureTypeSpec(modifier)!));

        var csStringWriter = new StringWriter();
        var swiftStringWriter = new StringWriter();
        DefaultParameterOverloadEmitter.TryEmitRecoveryOverloads(
            new CSharpWriter(csStringWriter), new SwiftWriter(swiftStringWriter),
            new MethodEnvironment(method, typeDb), NullLogger.Instance);
        var csOutput = csStringWriter.ToString();

        // Trims that drop the closure still bind; none keeps it.
        Assert.Contains("Preset(", csOutput);
        Assert.DoesNotContain("modifier", csOutput);
        Assert.DoesNotContain("Swift.AnyType", csOutput);
    }

    #endregion

    #region EC-11: Silgen Function Name Consistency

    [Fact]
    public void GetSilgenFuncName_ProducesConsistentName()
    {
        // EC-11: The silgen function name must be consistent between EmitSwiftWrapper
        // and the @_cdecl dispatch section. GetSilgenFuncName is the single source of truth.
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

        var method = new MethodDecl
        {
            Name = "getFormattedExampleNumber",
            MangledName = "$s14PhoneNumberLib0bC9FormatterV24getFormattedExampleNumberySSSg_tF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("countryCode", hasDefault: false),
                CreateArg("type", hasDefault: true),
                CreateArg("format", hasDefault: true)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };

        // trim=2 (remove type + format, keep countryCode)
        var silgenName_trim2 = DefaultParameterOverloadEmitter.GetSilgenFuncName(method, 2);
        Assert.Contains("_dbw_getFormattedExampleNumber_", silgenName_trim2);
        Assert.EndsWith("_2", silgenName_trim2);

        // trim=1 (remove format, keep countryCode + type)
        var silgenName_trim1 = DefaultParameterOverloadEmitter.GetSilgenFuncName(method, 1);
        Assert.Contains("_dbw_getFormattedExampleNumber_", silgenName_trim1);
        Assert.EndsWith("_1", silgenName_trim1);

        // Different trim values produce different names
        Assert.NotEqual(silgenName_trim1, silgenName_trim2);

        // Same trim value produces same name (idempotent)
        Assert.Equal(silgenName_trim2, DefaultParameterOverloadEmitter.GetSilgenFuncName(method, 2));
    }

    [Fact]
    public void TryEmitOverloads_CdeclOverload_SilgenNameMatchesBetweenWrappers()
    {
        // EC-11: Verify that the @_silgen_name function name in EmitSwiftWrapper
        // matches the silgenTarget passed to MethodWrapperEmitter.EmitSwiftMethodWrapper.
        // If they diverge, the @_cdecl wrapper calls a non-existent function → compile error.
        var typeDb = new TypeDatabase();
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDb.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.FinalFormatter"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "FinalFormatter"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.FinalFormatter"),
                MetadataAccessor = "$s10TestModule14FinalFormatterCMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class
            });
        typeDb.AddModuleDatabase(testModule);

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

        var parentDecl = new ClassDecl
        {
            Name = "FinalFormatter",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.FinalFormatter"),
            MangledName = "$s10TestModule14FinalFormatterCN",
            IsFinal = true,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
        moduleDecl.Types.Add(parentDecl);

        // Method with 3 params, 2 trailing defaults → 2 overloads
        var method = new MethodDecl
        {
            Name = "format",
            MangledName = "$s10TestModule14FinalFormatterC6formatySS_S2itF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                CreateArg("value", hasDefault: false),
                CreateArg("precision", hasDefault: true),
                CreateArg("style", hasDefault: true),
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            UsesCdeclMethodWrapper = true,
            UsesWrapperLibrary = true,
        };
        parentDecl.Methods.Add(method);

        var emissionContext = new ModuleEmissionContext();
        var csStringWriter = new StringWriter();
        var swiftStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(swiftStringWriter);
        var env = new MethodEnvironment(method, typeDb);
        var logger = NullLogger.Instance;

        DefaultParameterOverloadEmitter.TryEmitOverloads(
            csWriter, swiftWriter, env, logger, emissionContext);

        var swiftOutput = swiftStringWriter.ToString();

        // For each @_silgen_name function emitted, the @_cdecl wrapper must call it by name.
        // Extract all _dbw_ function names from @_silgen_name declarations and @_cdecl call sites.
        var silgenFuncNames = System.Text.RegularExpressions.Regex.Matches(
            swiftOutput, @"func (_dbw_\w+)\(")
            .Cast<System.Text.RegularExpressions.Match>()
            .Select(m => m.Groups[1].Value)
            .ToList();

        // Must have silgen functions for trim=2 and trim=1
        Assert.True(silgenFuncNames.Count >= 2,
            $"Expected at least 2 silgen functions, got {silgenFuncNames.Count}. Output:\n{swiftOutput}");

        // Each _dbw_ function declared must also appear as a call target
        foreach (var funcName in silgenFuncNames)
        {
            // The function should appear as a call: obj.funcName( or TypeName.funcName(
            var callPattern = $".{funcName}(";
            Assert.Contains(callPattern, swiftOutput);
        }

        // The trim suffixes should be _1 and _2 (not _3)
        Assert.Contains(silgenFuncNames, n => n.EndsWith("_1"));
        Assert.Contains(silgenFuncNames, n => n.EndsWith("_2"));
    }

    #endregion

    #region Availability Propagation Tests

    [Fact]
    public void TryEmitOverloads_ConstructorOnAvailableType_EmitsAvailabilityOnExtension()
    {
        // Regression for CryptoKit: SecureEnclave.MLDSA65.PrivateKey is iOS 26+. The
        // @_silgen_name wrapper inside `extension ... {}` must carry @available or the
        // Swift compiler rejects it as "referencing iOS 26 API from older context".
        var (moduleDecl, typeDb) = CreateTestEnvironment("Vault");

        var parentDecl = new StructDecl
        {
            Name = "Vault",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Vault"),
            MangledName = "$s10TestModule5VaultVN",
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
            MetadataAccessor = "$s10TestModule5VaultVMa",
            AvailabilityAnnotations = new List<AvailabilityAnnotation>
            {
                new("iOS", "26.0", null, null, false, false, null, null),
                new("macOS", "26.0", null, null, false, false, null, null),
            }
        };

        var method = new MethodDecl
        {
            Name = "init",
            MangledName = "$s10TestModule5VaultV4nameSSAeA5TokenVSgtcfC",
            MethodType = MethodType.Instance,
            IsConstructor = true,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("name", hasDefault: false),
                CreateArg("token", hasDefault: true)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);

        var (_, swiftOutput) = EmitOverloads(method, typeDb);

        Assert.NotEmpty(swiftOutput);
        Assert.Contains("@available(iOS 26.0, *)", swiftOutput);
        Assert.Contains("@available(macOS 26.0, *)", swiftOutput);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    public void TryEmitOverloads_MemberLevelMainActor_ShimCarriesTheIsolation(
        bool isConstructor, bool memberNonisolated, bool expectMainActor)
    {
        // `@MainActor init?(name: Int, token: Int = 0)` (or a `@MainActor` method) on an
        // unisolated type: the shim's extension inherits no isolation, so the shim has to say
        // @MainActor itself or Swift rejects its synchronous call. A plain member gets none.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Vault");
        var parentDecl = new StructDecl
        {
            Name = "Vault",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Vault"),
            MangledName = "$s10TestModule5VaultVN",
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
            MetadataAccessor = "$s10TestModule5VaultVMa",
        };

        var method = new MethodDecl
        {
            Name = isConstructor ? "init" : "open",
            MangledName = isConstructor
                ? "$s10TestModule5VaultV4name5tokenACSgSi_SitcfC"
                : "$s10TestModule5VaultV4open4name5tokenySi_SitF",
            MethodType = isConstructor ? MethodType.Static : MethodType.Instance,
            IsConstructor = isConstructor,
            IsFailable = isConstructor,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("name", hasDefault: false),
                CreateArg("token", hasDefault: true)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            IsActorIsolated = !memberNonisolated,
            IsMainActorIsolated = !memberNonisolated,
            IsNonisolated = memberNonisolated,
        };
        parentDecl.Methods.Add(method);

        var (_, swiftOutput) = EmitOverloads(method, typeDb);

        var silgen = swiftOutput.IndexOf("@_silgen_name(", StringComparison.Ordinal);
        Assert.True(silgen >= 0, swiftOutput);
        var preamble = swiftOutput.Substring(swiftOutput.LastIndexOf("extension ", silgen, StringComparison.Ordinal), silgen - swiftOutput.LastIndexOf("extension ", silgen, StringComparison.Ordinal));
        Assert.Equal(expectMainActor, preamble.Contains("@MainActor", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void TryEmitOverloads_NonisolatedMemberOfMainActorType_ShimOptsOutOfTheIsolation(
        bool isConstructor, bool memberNonisolated)
    {
        // `nonisolated init(name: Int, token: Int = 0)` (or a nonisolated method) on a
        // `@MainActor` type: the shim's extension inherits the type's isolation, while the
        // overload's own @_cdecl wrapper follows the member and is nonisolated, so the shim must
        // say `nonisolated` itself or swiftc refuses the wrapper's synchronous call to it. A
        // member that keeps the type's isolation keeps it on the shim too.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Player");
        var parentDecl = new StructDecl
        {
            Name = "Player",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Player"),
            MangledName = "$s10TestModule6PlayerVN",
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
            IsMainActorIsolated = true,
            MetadataAccessor = "$s10TestModule6PlayerVMa",
        };

        var method = new MethodDecl
        {
            Name = isConstructor ? "init" : "open",
            MangledName = isConstructor
                ? "$s10TestModule6PlayerV4name5tokenACSi_SitcfC"
                : "$s10TestModule6PlayerV4open4name5tokenySi_SitF",
            MethodType = isConstructor ? MethodType.Static : MethodType.Instance,
            IsConstructor = isConstructor,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("name", hasDefault: false),
                CreateArg("token", hasDefault: true)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            IsNonisolated = memberNonisolated,
        };
        parentDecl.Methods.Add(method);

        var (_, swiftOutput) = EmitOverloads(method, typeDb);

        var silgen = swiftOutput.IndexOf("@_silgen_name(", StringComparison.Ordinal);
        Assert.True(silgen >= 0, swiftOutput);
        var extensionStart = swiftOutput.LastIndexOf("extension ", silgen, StringComparison.Ordinal);
        var shimLineEnd = swiftOutput.IndexOf('\n', swiftOutput.IndexOf("func ", silgen, StringComparison.Ordinal));
        var shim = swiftOutput.Substring(extensionStart, shimLineEnd - extensionStart);
        Assert.Equal(memberNonisolated, shim.Contains("nonisolated public ", StringComparison.Ordinal));
        Assert.Equal(!memberNonisolated, shim.Contains("@MainActor", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryEmitOverloads_NonisolatedInitializerOfCustomActorType_EmitsItsTrims(bool memberNonisolated)
    {
        // `nonisolated init(name: Int, token: Int = 0)` on a `@SomeGlobalActor` type: the primary
        // emits synchronously because the member carries no isolation, so its trimmed overload is
        // as reachable as the primary and its shim is declared `nonisolated`. An isolated
        // synchronous initializer still has no entry into the actor and stays declined.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Pipeline");
        var parentDecl = new StructDecl
        {
            Name = "Pipeline",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Pipeline"),
            MangledName = "$s10TestModule8PipelineVN",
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
            IsCustomActorIsolated = true,
            CustomActorIsolatorName = "PipelineActor",
            MetadataAccessor = "$s10TestModule8PipelineVMa",
        };

        var method = new MethodDecl
        {
            Name = "init",
            MangledName = "$s10TestModule8PipelineV4name5tokenACSi_SitcfC",
            MethodType = MethodType.Static,
            IsConstructor = true,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("name", hasDefault: false),
                CreateArg("token", hasDefault: true)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            IsActorIsolated = !memberNonisolated,
            IsNonisolated = memberNonisolated,
        };
        parentDecl.Methods.Add(method);

        var (_, swiftOutput) = EmitOverloads(method, typeDb);

        Assert.Equal(memberNonisolated, swiftOutput.Contains("@_silgen_name(", StringComparison.Ordinal));
        if (memberNonisolated)
            Assert.Contains("nonisolated public ", swiftOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void TryEmitOverloads_MethodOnAvailableType_EmitsAvailabilityOnExtension()
    {
        // Non-constructor methods also go inside extensions. The @available annotation
        // must precede the @_silgen_name attribute inside the extension block.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Hasher");

        var parentDecl = new StructDecl
        {
            Name = "Hasher",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Hasher"),
            MangledName = "$s10TestModule6HasherVN",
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
            MetadataAccessor = "$s10TestModule6HasherVMa",
            AvailabilityAnnotations = new List<AvailabilityAnnotation>
            {
                new("iOS", "17.0", null, null, false, false, null, null),
            }
        };

        var method = new MethodDecl
        {
            Name = "update",
            MangledName = "$s10TestModule6HasherV6updateySiSi_SitF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("length", hasDefault: false),
                CreateArg("padding", hasDefault: true)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);

        var (_, swiftOutput) = EmitOverloads(method, typeDb);

        Assert.NotEmpty(swiftOutput);
        Assert.Contains("@available(iOS 17.0, *)", swiftOutput);
        // The availability attribute must precede the `extension` keyword — the
        // extended type name itself is gated by availability, so an inner-function
        // @available arrives too late for the Swift compiler.
        var availIdx = swiftOutput.IndexOf("@available(iOS 17.0, *)");
        var extensionIdx = swiftOutput.IndexOf("extension TestModule.Hasher");
        Assert.True(availIdx >= 0 && extensionIdx >= 0 && availIdx < extensionIdx,
            $"@available must precede the extension line. Output:\n{swiftOutput}");
    }

    [Fact]
    public void TryEmitOverloads_MemberLevelAvailability_OverridesParentInherit()
    {
        // If the method itself has a stricter availability annotation, the strictest
        // floor per platform wins — the looser parent annotation is redundant and gets
        // collapsed. Previously we emitted both lines; that was confusing and masked
        // availability bugs in stacked CSM wrappers (SHA3 conformers losing iOS 26).
        var (moduleDecl, typeDb) = CreateTestEnvironment("Lightweight");

        var parentDecl = new StructDecl
        {
            Name = "Lightweight",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Lightweight"),
            MangledName = "$s10TestModule11LightweightVN",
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
            MetadataAccessor = "$s10TestModule11LightweightVMa",
            AvailabilityAnnotations = new List<AvailabilityAnnotation>
            {
                new("iOS", "15.0", null, null, false, false, null, null),
            }
        };

        var method = new MethodDecl
        {
            Name = "configure",
            MangledName = "$s10TestModule11LightweightV9configureySi_SitF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("value", hasDefault: false),
                CreateArg("fallback", hasDefault: true)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            AvailabilityAnnotations = new List<AvailabilityAnnotation>
            {
                new("iOS", "18.0", null, null, false, false, null, null),
            }
        };
        parentDecl.Methods.Add(method);

        var (_, swiftOutput) = EmitOverloads(method, typeDb);

        Assert.NotEmpty(swiftOutput);
        // Strictest wins: iOS 18.0 (member) is emitted; iOS 15.0 (parent) is redundant and
        // deliberately dropped so stacked annotations don't under-guard the call site.
        Assert.Contains("@available(iOS 18.0, *)", swiftOutput);
        Assert.DoesNotContain("@available(iOS 15.0, *)", swiftOutput);
    }

    #endregion

    #region Helpers

    private static ArgumentDecl CreateArg(string name, bool hasDefault)
    {
        return new ArgumentDecl
        {
            Name = name,
            PrivateName = name,
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasDefaultArg = hasDefault,
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    private static ArgumentDecl CreateReturnArg(ModuleDecl moduleDecl)
    {
        return new ArgumentDecl
        {
            Name = "",
            PrivateName = "",
            SwiftTypeSpec = TupleTypeSpec.Empty,
            HasDefaultArg = false,
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };
    }

    /// <summary>
    /// Creates a MethodDecl with the given args as parameters (return type auto-added as void).
    /// </summary>
    private static MethodDecl CreateMethodWithArgs(params ArgumentDecl[] args)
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

        var csSignature = new List<ArgumentDecl>
        {
            CreateReturnArg(moduleDecl)
        };
        csSignature.AddRange(args);

        return new MethodDecl
        {
            Name = "testMethod",
            MangledName = "$s10TestModule10testMethodyyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static (ModuleDecl moduleDecl, TypeDatabase typeDb) CreateTestEnvironment(string typeName)
    {
        var typeDb = new TypeDatabase();

        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        foreach (var (swiftName, csName, accessor) in new[]
                 {
                     ("Swift.Int32", "Int32", "$ss5Int32VMa"),
                     ("Swift.Int64", "Int64", "$ss5Int64VMa"),
                 })
        {
            swiftModule.RegisterType(
                SwiftTypeName.FromModuleQualifiedName(swiftName),
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", csName),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(swiftName),
                    MetadataAccessor = accessor,
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct
                });
        }
        typeDb.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName($"TestModule.{typeName}"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", typeName),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{typeName}"),
                MetadataAccessor = $"$s10TestModule{typeName.Length}{typeName}VMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDb.AddModuleDatabase(testModule);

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

        return (moduleDecl, typeDb);
    }

    private static (string csOutput, string swiftOutput) EmitOverloads(MethodDecl methodDecl, TypeDatabase typeDatabase)
    {
        var csStringWriter = new StringWriter();
        var swiftStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(swiftStringWriter);

        var env = new MethodEnvironment(methodDecl, typeDatabase);
        var logger = NullLogger.Instance;

        DefaultParameterOverloadEmitter.TryEmitOverloads(csWriter, swiftWriter, env, logger);

        return (csStringWriter.ToString(), swiftStringWriter.ToString());
    }

    #endregion

    #region EmitDebugParamWrapper Autoclosure Tests

    [Fact]
    public void EmitDebugParamWrapper_AutoclosureParam_InvokedWithParens()
    {
        // Issue N: @autoclosure params in _dbg_* wrappers must be invoked with ()
        // when forwarded to the original method. Without this, Swift complains about
        // "add () to forward '@autoclosure' parameter".
        var (moduleDecl, typeDb) = CreateTestEnvironment("VectorAnimationLogger");
        var parentDecl = new StructDecl
        {
            Name = "VectorAnimationLogger",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.VectorAnimationLogger"),
            MangledName = "$s10TestModule21VectorAnimationLoggerVN",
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
            MetadataAccessor = "$s10TestModule21VectorAnimationLoggerVMa"
        };

        // Create @autoclosure () -> Bool parameter
        var autoclosureType = new ClosureTypeSpec(TupleTypeSpec.Empty, new NamedTypeSpec("Swift.Bool"));
        autoclosureType.Attributes.Add(new TypeSpecAttribute("autoclosure"));
        autoclosureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        // Create debug parameter (file: StaticString = #file)
        var debugParam = new ArgumentDecl
        {
            Name = "file",
            PrivateName = "file",
            SwiftTypeSpec = new NamedTypeSpec("Swift.StaticString"),
            HasDefaultArg = true,
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };

        var method = new MethodDecl
        {
            Name = "assert",
            MangledName = "$s10TestModule21VectorAnimationLoggerV6assertyyXK_SSXKSSzcFtF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                new ArgumentDecl
                {
                    Name = "arg0",
                    PrivateName = "arg0",
                    SwiftTypeSpec = autoclosureType,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                debugParam
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);

        // Emit the debug param wrapper
        var stringWriter = new StringWriter();
        var swiftWriter = new SwiftWriter(stringWriter);
        var env = new MethodEnvironment(method, typeDb);
        DefaultParameterOverloadEmitter.EmitDebugParamWrapper(swiftWriter, env);
        var output = stringWriter.ToString();

        // The autoclosure param should be invoked with () in the call
        Assert.Contains("arg0()", output);
        // The wrapper strips the debug param (file) from the emitted callable surface. The
        // provenance anchor comment names the owning member via its DeclId, which encodes the
        // `file:` label — that comment is metadata, not code, so exclude it from the check.
        foreach (var line in output.Split('\n'))
        {
            if (line.TrimStart().StartsWith("// SBW-ORIGIN:", System.StringComparison.Ordinal))
                continue;
            Assert.DoesNotContain("file:", line);
        }
    }

    #endregion

    #region AllTrailingDefaultsAreCSharpMappable Tests

    [Fact]
    public void MappableTrailingDefaults_AreAllRepresentableAndDoNotIncreaseRequiredCount()
    {
        var (_, typeDb) = CreateTestEnvironment("Config");
        var method = CreateMethodWithArgs(
            CreateArg("query", hasDefault: false),
            CreateArgWithDefault("limit", "10"),
            CreateArgWithDefault("offset", "0"));

        Assert.True(DefaultParameterOverloadEmitter.AllTrailingDefaultsAreCSharpMappable(method, typeDb));

        Assert.Equal(1, OverloadAmbiguityGuard.RequiredCountFor(method, typeDb, "Search(string,int,int)"));
    }

    [Fact]
    public void AllTrailingDefaultsAreCSharpMappable_BoolLiterals_ReturnsTrue()
    {
        var (_, typeDb) = CreateTestEnvironment("Config");
        var method = CreateMethodWithArgs(
            CreateArgWithDefault("verbose", "true"),
            CreateArgWithDefault("strict", "false"));
        Assert.True(DefaultParameterOverloadEmitter.AllTrailingDefaultsAreCSharpMappable(method, typeDb));
    }

    [Fact]
    public void AllTrailingDefaultsAreCSharpMappable_MixedWithComplex_ReturnsFalse()
    {
        var (_, typeDb) = CreateTestEnvironment("Config");
        var method = CreateMethodWithArgs(
            CreateArg("query", hasDefault: false),
            CreateArgWithDefault("config", "Config()"), // unmappable
            CreateArgWithDefault("limit", "10")); // mappable but gap before
        Assert.False(DefaultParameterOverloadEmitter.AllTrailingDefaultsAreCSharpMappable(method, typeDb));
    }

    [Fact]
    public void AllTrailingDefaultsAreCSharpMappable_NoDefaults_ReturnsFalse()
    {
        var (_, typeDb) = CreateTestEnvironment("Config");
        var method = CreateMethodWithArgs(
            CreateArg("x", hasDefault: false),
            CreateArg("y", hasDefault: false));
        Assert.False(DefaultParameterOverloadEmitter.AllTrailingDefaultsAreCSharpMappable(method, typeDb));
    }

    [Fact]
    public void AllTrailingDefaultsAreCSharpMappable_MissingExpression_ReturnsFalse()
    {
        var (_, typeDb) = CreateTestEnvironment("Config");
        // HasDefaultArg=true but no SwiftDefaultExpression (ABI-only default, no swiftinterface)
        var method = CreateMethodWithArgs(
            CreateArg("x", hasDefault: false),
            CreateArg("y", hasDefault: true));
        Assert.False(DefaultParameterOverloadEmitter.AllTrailingDefaultsAreCSharpMappable(method, typeDb));
    }

    [Fact]
    public void AllTrailingDefaultsAreCSharpMappable_NilDefault_ReturnsTrue()
    {
        var (_, typeDb) = CreateTestEnvironment("Config");
        var optionalArg = CreateArgWithDefault("value", "nil");
        optionalArg.SwiftTypeSpec = new NamedTypeSpec("Swift.Optional");
        ((NamedTypeSpec)optionalArg.SwiftTypeSpec).GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var method = CreateMethodWithArgs(optionalArg);
        Assert.True(DefaultParameterOverloadEmitter.AllTrailingDefaultsAreCSharpMappable(method, typeDb));
    }

    private static ArgumentDecl CreateArgWithDefault(string name, string swiftDefaultExpr)
    {
        return new ArgumentDecl
        {
            Name = name,
            PrivateName = name,
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasDefaultArg = true,
            SwiftDefaultExpression = swiftDefaultExpr,
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    #endregion

    #region Name of a reduced-arity overload

    /// <summary>
    /// A class <c>{typeName}</c> with one instance method <c>{methodName}</c> returning
    /// <c>Int</c> whose parameters are <paramref name="args"/>: the noun-named member with a result
    /// whose all-defaults form used to read as a getter.
    /// </summary>
    private static (MethodDecl method, MethodEnvironment env) CreateValueMethodEnvironment(
        string typeName, string methodName, params ArgumentDecl[] args)
    {
        var (method, env) = CreateClassMethodEnvironment(typeName, methodName, args);
        method.CSSignature[0] = new ArgumentDecl
        {
            Name = "",
            PrivateName = "",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = method,
            ModuleDecl = method.ModuleDecl,
        };
        return (method, env);
    }

    private static (ModuleEmissionContext Context, string CSharp) RunOverloadsCapturingCSharp(MethodEnvironment env)
    {
        var emissionContext = new ModuleEmissionContext();
        var csOutput = new StringWriter();
        DefaultParameterOverloadEmitter.TryEmitOverloads(
            new CSharpWriter(csOutput), new SwiftWriter(new StringWriter()), env, NullLogger.Instance, emissionContext);
        return (emissionContext, csOutput.ToString());
    }

    [Fact]
    public void ReducedArityOverload_TakesItsNameFromTheFullDeclaration()
    {
        var (method, _) = CreateValueMethodEnvironment("Ser", "serializingData",
            CreateArgWithDefault("flag", "Step()"), CreateArgWithDefault("count", "Step()"));

        var allDefaults = DefaultParameterOverloadEmitter.BuildOverloadDecl(method, 2);

        Assert.Same(method, allDefaults.NamingDeclaration);
        Assert.Equal("SerializingData", NameProvider.GetPublicMethodName(PublicMethodNameContext.ForMethod(allDefaults, null)));
    }

    [Fact]
    public void AllDefaultsForm_EmitsUnderTheDeclarationsName_AndKeepsTheOldSpellingAsAnObsoleteForwarder()
    {
        // serializingData(flag: Int = Step()) -> Int: the full form is SerializingData(nint), so the
        // form that leaves `flag` to Swift is SerializingData(), not the getter GetSerializingData().
        var (_, env) = CreateValueMethodEnvironment("Ser", "serializingData", CreateArgWithDefault("flag", "Step()"));

        var (context, cs) = RunOverloadsCapturingCSharp(env);

        Assert.Contains("Ser.SerializingData()", context.ApiManifestEntries.Keys);
        Assert.Contains("Ser.GetSerializingData()", context.ApiManifestEntries.Keys);
        Assert.Contains("renamed forwarder to SerializingData()", context.SwiftMemberDeclarations["Ser.GetSerializingData()"]);
        Assert.Contains("Obsolete(\"Renamed to SerializingData", cs);
        Assert.Contains("=> SerializingData();", cs[cs.IndexOf("GetSerializingData()", StringComparison.Ordinal)..]);
    }

    [Fact]
    public void AllDefaultsForm_GivesUpTheOldSpellingToASiblingThatOwnsIt()
    {
        // `getSerializingData()` beside `serializingData(flag:)` owns GetSerializingData(); the old
        // spelling of the all-defaults form displaced it, so the forwarder never takes it.
        var (method, env) = CreateValueMethodEnvironment("Ser", "serializingData", CreateArgWithDefault("flag", "Step()"));
        AddSibling(method);
        var sibling = ((TypeDecl)method.ParentDecl!).Methods[^1];
        sibling.Name = "getSerializingData";
        sibling.CSSignature[0] = method.CSSignature[0] with { ParentDecl = sibling };

        var (context, cs) = RunOverloadsCapturingCSharp(env);

        Assert.Contains("Ser.SerializingData()", context.ApiManifestEntries.Keys);
        Assert.DoesNotContain("Ser.GetSerializingData()", context.ApiManifestEntries.Keys);
        Assert.DoesNotContain("GetSerializingData", cs);
    }

    [Fact]
    public void AllDefaultsForm_KeepsTheOldSpelling_BesideAnSpiSiblingOfThatName()
    {
        // An @_spi `getSerializingData()` is never emitted, so it owns no C# name: the forwarder that
        // keeps GetSerializingData() callable still emits.
        var (method, env) = CreateValueMethodEnvironment("Ser", "serializingData", CreateArgWithDefault("flag", "Step()"));
        AddSibling(method);
        var sibling = ((TypeDecl)method.ParentDecl!).Methods[^1];
        sibling.Name = "getSerializingData";
        sibling.CSSignature[0] = method.CSSignature[0] with { ParentDecl = sibling };
        sibling.IsSpiProtected = true;

        var (context, _) = RunOverloadsCapturingCSharp(env);

        Assert.Contains("Ser.GetSerializingData()", context.ApiManifestEntries.Keys);
    }

    [Fact]
    public void GateReducedForm_TakesTheDeclarationsName_AndReportsItsOldSpelling()
    {
        // The rescue that drops an unbindable trailing default emits the reduced form as the member
        // itself; it is named from the declaration as every other form is.
        var (method, _) = CreateValueMethodEnvironment("Ser", "serializingData", CreateArgWithDefault("flag", "Step()"));
        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, 1);

        var env = new MethodEnvironment(reduced, new TypeDatabase());

        Assert.Equal("SerializingData", env.CSharpMethodName);
        Assert.Equal("GetSerializingData", env.LegacyReducedArityCSharpName);
        Assert.Null(new MethodEnvironment(method, new TypeDatabase()).LegacyReducedArityCSharpName);
    }

    [Fact]
    public void AllDefaultsForm_OfAMemberWithoutAResult_HasNoOldSpelling()
    {
        // Only a member with a result ever took the Get prefix; a void one keeps one name throughout.
        var (_, env) = CreateClassMethodEnvironment("Ser", "flush", CreateArgWithDefault("flag", "Step()"));

        var (context, cs) = RunOverloadsCapturingCSharp(env);

        Assert.Contains("Ser.Flush()", context.ApiManifestEntries.Keys);
        Assert.DoesNotContain("Obsolete", cs);
    }

    #endregion

    #region All-defaults form (interior defaults)

    [Fact]
    public void BuildOverloadDeclDropping_KeepsParametersOutsideTheDropSet()
    {
        // (a, b = _, c, d = _) with b and d dropped — the two required parameters survive in order.
        var method = CreateMethodWithArgs(
            CreateArg("a", hasDefault: false),
            CreateArg("b", hasDefault: true),
            CreateArg("c", hasDefault: false),
            CreateArg("d", hasDefault: true));

        var overload = DefaultParameterOverloadEmitter.BuildOverloadDeclDropping(
            method.MangledName, method, new[] { 1, 3 });

        var kept = overload.CSSignature.Skip(1).Select(a => a.Name).ToList();
        Assert.Equal(new[] { "a", "c" }, kept);
    }

    [Fact]
    public void BuildOverloadDeclDropping_RoutesThroughTheWrapperLibrary()
    {
        var method = CreateMethodWithArgs(
            CreateArg("a", hasDefault: true),
            CreateArg("b", hasDefault: false));
        method.UsesWrapperLibrary = false;

        var overload = DefaultParameterOverloadEmitter.BuildOverloadDeclDropping(
            method.MangledName, method, new[] { 0 });

        Assert.True(overload.UsesWrapperLibrary);
        Assert.NotEqual(method.MangledName, overload.MangledName);
    }

    [Fact]
    public void BuildOverloadDeclDropping_TrailingDropSet_MatchesTheTrailingTrimBuilder()
    {
        // The two builders must agree wherever their inputs describe the same omission, or a method
        // whose defaults happen to all be trailing would get a second shim under a different symbol.
        var method = CreateMethodWithArgs(
            CreateArg("a", hasDefault: false),
            CreateArg("b", hasDefault: true),
            CreateArg("c", hasDefault: true));

        var trimmed = DefaultParameterOverloadEmitter.BuildOverloadDecl(method.MangledName, method, 2);
        var dropped = DefaultParameterOverloadEmitter.BuildOverloadDeclDropping(
            method.MangledName, method, new[] { 1, 2 });

        Assert.Equal(trimmed.MangledName, dropped.MangledName);
        Assert.Equal(
            trimmed.CSSignature.Skip(1).Select(a => a.Name),
            dropped.CSSignature.Skip(1).Select(a => a.Name));

        var args = method.CSSignature.Skip(1).ToArray();
        Assert.Equal(new[] { 1, 2 }, DefaultParameterOverloadEmitter.TrailingTrimIndices(args, 2));
        Assert.Equal(new[] { 2 }, DefaultParameterOverloadEmitter.TrailingTrimIndices(args, 1));
        Assert.Empty(DefaultParameterOverloadEmitter.TrailingTrimIndices(args, 0));
        Assert.Equal(new[] { "a" }, trimmed.CSSignature.Skip(1).Select(a => a.Name));
        Assert.Equal(2, trimmed.CSSignature.Count);
    }

    [Fact]
    public void TrailingTrims_CountPastATrailingDebugParameter()
    {
        // (tip: Int, anchor: Int = 0, handler: Int = 0, line: UInt = #line): CountTrailingDefaults
        // says two, so the deepest trim (recovery's trailing trim and the gate reduction alike) must
        // leave out anchor and handler, and the debug parameter goes with them.
        var method = CreateMethodWithArgs(
            CreateArg("tip", hasDefault: false),
            CreateArg("anchor", hasDefault: true),
            CreateArg("handler", hasDefault: true),
            WithSwiftType(CreateArg("line", hasDefault: true), "Swift.UInt"));
        Assert.Equal(2, DefaultParameterOverloadEmitter.CountTrailingDefaults(method));

        var trimmed = DefaultParameterOverloadEmitter.BuildOverloadDecl(method.MangledName, method, 2);
        Assert.Equal(new[] { "tip" }, trimmed.CSSignature.Skip(1).Select(a => a.Name));
        var shallow = DefaultParameterOverloadEmitter.BuildOverloadDecl(method.MangledName, method, 1);
        Assert.Equal(new[] { "tip", "anchor" }, shallow.CSSignature.Skip(1).Select(a => a.Name));

        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(method, 2);
        Assert.Equal(new[] { "tip" }, reduced.CSSignature.Skip(1).Select(a => a.Name));
        Assert.Equal(method.MangledName, reduced.MangledName);
    }

    [Fact]
    public void BuildOverloadDeclDropping_PreservesOwnershipAndInOutOnKeptParameters()
    {
        // Ownership is an intrinsic property of the parameter: losing `consuming` on a surviving
        // parameter routes it off the move/MarkConsumed path and double-frees.
        var owned = CreateArg("owned", hasDefault: false);
        owned.Ownership = ParameterOwnership.Owned;
        var byRef = CreateArg("byRef", hasDefault: false);
        byRef.IsInOut = true;

        var method = CreateMethodWithArgs(
            CreateArg("skipped", hasDefault: true), owned, byRef);

        var overload = DefaultParameterOverloadEmitter.BuildOverloadDeclDropping(
            method.MangledName, method, new[] { 0 });

        var kept = overload.CSSignature.Skip(1).ToList();
        Assert.Equal(2, kept.Count);
        Assert.Equal(ParameterOwnership.Owned, kept[0].Ownership);
        Assert.True(kept[1].IsInOut);
    }

    [Fact]
    public void RequiredCountFor_InteriorDefaultIsNotOptional()
    {
        // (a = 1, b) — a C# optional must be trailing, so the interior default stays required.
        var (_, typeDb) = CreateTestEnvironment("Config");
        var method = CreateMethodWithArgs(
            CreateArgWithDefault("a", "1"),
            CreateArg("b", hasDefault: false));

        Assert.Equal(2, OverloadAmbiguityGuard.RequiredCountFor(method, typeDb, "Foo(int,int)"));
    }

    [Fact]
    public void RequiredCountFor_UnmappableDefaultEndsTheOptionalRun()
    {
        // (a, b = Config(), c = 0): `c` maps but `b` does not, so only `c` is optional.
        var (_, typeDb) = CreateTestEnvironment("Config");
        var method = CreateMethodWithArgs(
            CreateArg("a", hasDefault: false),
            CreateArgWithDefault("b", "Config()"),
            CreateArgWithDefault("c", "0"));

        Assert.Equal(2, OverloadAmbiguityGuard.RequiredCountFor(method, typeDb, "Foo(int,int,int)"));
    }

    [Fact]
    public void RequiredCountFor_AsyncAppendsTheCancellationTokenOptional()
    {
        // An async method's emitted signature ends with `CancellationToken cancellationToken = default`,
        // which is one more optional than the Swift parameter list shows.
        var (_, typeDb) = CreateTestEnvironment("Config");
        var method = CreateMethodWithArgs(CreateArg("a", hasDefault: false));
        method.IsAsync = true;

        Assert.Equal(
            1,
            OverloadAmbiguityGuard.RequiredCountFor(
                method, typeDb, "FooAsync(int,System.Threading.CancellationToken)"));
    }

    [Fact]
    public void AllDefaultsOverload_RecordsItsOwnApiManifestEntry()
    {
        // describe(a:b:c:) with `b` interior-defaulted: the primary keeps all three parameters (a C#
        // optional must be trailing), so the two-parameter all-defaults form is a member the main
        // dedup loop never sees and never records. An emitted-but-undocumented member is exactly the
        // api-surface drift the manifest gate exists to catch, so this producer records it itself.
        var (method, env) = CreateClassMethodEnvironment(
            "Formatter", "describe",
            CreateArg("a", hasDefault: false),
            CreateArg("b", hasDefault: true),
            CreateArg("c", hasDefault: false));

        var emissionContext = RunOverloads(env);

        var entry = Assert.Single(
            emissionContext.ApiManifestEntries,
            e => e.Key.StartsWith("Formatter.Describe(", StringComparison.Ordinal));
        Assert.Equal(2, OverloadAmbiguityGuard.ParseKey(entry.Key, 0).ParameterTypes.Count);
        // The manifest maps a signature to the native symbol it dispatches through. The all-defaults
        // form calls its OWN Swift shim, not the original declaration — recording the original's
        // symbol would document two distinct C# members as sharing one entry point.
        Assert.NotEqual(method.MangledName, entry.Value);
    }

    [Fact]
    public void DeclinedOverload_LeavesNoApiManifestEntry()
    {
        // find(a:b:c:) yields candidates taking (a) and (a, b). Another producer has already claimed
        // the one-parameter signature, so that candidate is declined. Every decline path — the
        // exact-signature dedup and the CS0121 set-validity guard — shares one `continue` ahead of
        // the manifest record, so a declined candidate must leave the documented surface untouched:
        // a manifest entry for a member that was never written is the same api-surface drift as an
        // emitted member with no entry.
        var (method, env) = CreateClassMethodEnvironment(
            "Search", "find",
            CreateArg("a", hasDefault: false),
            CreateArgWithDefault("b", "0"),
            CreateArgWithDefault("c", "Config()"));

        var trimmedToOne = DefaultParameterOverloadEmitter.BuildOverloadDecl(
            method.MangledName, method, trimCount: 2);
        var claimedKey = DefaultParameterOverloadEmitter.GetProjectedOverloadKey(
            trimmedToOne, env.TypeDatabase, env.SiblingPropertyNames, env.DisambiguatedNameInput);
        env.EmittedProjectedSignatures!.Add(claimedKey);
        OverloadAmbiguityGuard.RecordReservation(
            env.ReservedOverloadShapes, claimedKey,
            OverloadAmbiguityGuard.RequiredCountFor(trimmedToOne, env.TypeDatabase, claimedKey));

        var emissionContext = RunOverloads(env);

        var survivor = Assert.Single(
            emissionContext.ApiManifestEntries.Keys,
            k => k.StartsWith("Search.Find(", StringComparison.Ordinal));
        Assert.Equal(2, OverloadAmbiguityGuard.ParseKey(survivor, 0).ParameterTypes.Count);
    }

    [Fact]
    public void TrimmedOverload_CarriesNoCSharpOptionalTail()
    {
        // The trimmed clone deliberately does NOT carry the kept parameters' Swift default
        // expressions forward, and this producer's whole overload ladder depends on that: emitting
        // (a, b = 0) alongside (a) would make the one-argument call bind both equally well — CS0121
        // in a set this producer built by itself. Copying the expression into the clone would put
        // the set-validity guard in the position of silently declining one of its own rungs.
        var (_, env) = CreateClassMethodEnvironment(
            "Search", "find",
            CreateArg("a", hasDefault: false),
            CreateArgWithDefault("b", "0"),
            CreateArgWithDefault("c", "Config()"));

        var trimmed = DefaultParameterOverloadEmitter.BuildOverloadDecl(
            env.MethodDecl.MangledName, env.MethodDecl, trimCount: 1);
        var key = DefaultParameterOverloadEmitter.GetProjectedOverloadKey(
            trimmed, env.TypeDatabase, env.SiblingPropertyNames, env.DisambiguatedNameInput);

        Assert.Equal(
            OverloadAmbiguityGuard.ParseKey(key, 0).ParameterTypes.Count,
            OverloadAmbiguityGuard.RequiredCountFor(trimmed, env.TypeDatabase, key));
    }

    [Fact]
    public void AmbiguousReservation_DeclinesTheCandidateAndRecordsTheSuppression()
    {
        // The CS0121 branch at the emitter layer, as distinct from the exact-key dedup: the reserved
        // key is a DIFFERENT signature that one argument list binds just as well. Async is what makes
        // this reachable at all — a trimmed clone carries no C# optional tail, so only the appended
        // `CancellationToken = default` gives a candidate an optional parameter to tie on. The
        // candidate `ResolveAsync(nint, CT = default)` and an already-emitted sibling
        // `ResolveAsync(nint, nint = …, CT = default)` are both bound by a one-argument call with
        // neither better. The candidate must be declined AND the suppression recorded — an unreported
        // decline is a member that vanished from the surface with no audit trail.
        var (method, env) = CreateClassMethodEnvironment(
            "Lattice", "resolve",
            CreateArg("id", hasDefault: false),
            CreateArgWithDefault("tag", "Config()"));
        method.IsAsync = true;

        // Spliced from the candidate's own key rather than written out, so the test cannot drift from
        // whatever namespace, name shaping and CancellationToken spelling the key builder produces.
        var candidateDecl = DefaultParameterOverloadEmitter.BuildOverloadDecl(
            method.MangledName, method, trimCount: 1);
        var candidateKey = DefaultParameterOverloadEmitter.GetProjectedOverloadKey(
            candidateDecl, env.TypeDatabase, env.SiblingPropertyNames, env.DisambiguatedNameInput);
        var reserved = candidateKey.Replace("(", "(nint,", StringComparison.Ordinal);
        env.EmittedProjectedSignatures!.Add(reserved);
        OverloadAmbiguityGuard.RecordReservation(env.ReservedOverloadShapes, reserved, requiredCount: 1);

        var emissionContext = RunOverloads(env);

        Assert.DoesNotContain(
            emissionContext.ApiManifestEntries.Keys,
            k => k.StartsWith("Lattice.Resolve", StringComparison.Ordinal));
        var suppressed = Assert.Single(emissionContext.SuppressedAmbiguousOverloads);
        Assert.Contains(reserved, suppressed);
    }

    [Fact]
    public void AllDefaultsOverload_DeclinedWhenASiblingAcceptsTheReducedCall()
    {
        // Two declarations of `describe` differing ONLY in the type of a defaulted parameter. The
        // all-defaults form omits that parameter, and the call left behind — describe(a:c:) — fits
        // both declarations exactly, which swiftc rejects as an ambiguous use. This is not one lost
        // member: the wrapper library compiles as a unit, so the ambiguous shim takes every binding
        // in the module down with it.
        var (method, env) = CreateClassMethodEnvironment(
            "Log", "describe",
            CreateArg("a", hasDefault: false),
            CreateArgWithDefault("b", "Config()"),
            CreateArg("c", hasDefault: false));

        AddSibling(
            method,
            CreateArg("a", hasDefault: false),
            WithSwiftType(CreateArgWithDefault("b", "\"\""), "Swift.String"),
            CreateArg("c", hasDefault: false));

        var emissionContext = RunOverloads(env);

        Assert.DoesNotContain(
            emissionContext.ApiManifestEntries.Keys,
            k => k.StartsWith("Log.Describe(", StringComparison.Ordinal));
    }

    [Fact]
    public void AllDefaultsOverload_DeclinedWhenSwiftsOwnReducedCallIsAmbiguous_EvenWithASpellableDefault()
    {
        // As above, but the differing defaults are literals the shim could write out (`b: 0`, which
        // the String sibling cannot take). Swift still rejects describe(a:c:) itself as ambiguous, so
        // a C# Describe(a, c) would only stand for whichever declaration the generator picked: it is
        // declined, and the decline is reported.
        var (method, env) = CreateClassMethodEnvironment(
            "Log", "describe",
            CreateArg("a", hasDefault: false),
            WithSwiftType(CreateArgWithDefault("b", "0"), "Swift.Int32"),
            CreateArg("c", hasDefault: false));

        AddSibling(
            method,
            CreateArg("a", hasDefault: false),
            WithSwiftType(CreateArgWithDefault("b", "\"\""), "Swift.String"),
            CreateArg("c", hasDefault: false));

        var emissionContext = RunOverloads(env);

        Assert.DoesNotContain(
            emissionContext.ApiManifestEntries.Keys,
            k => k.StartsWith("Log.Describe(", StringComparison.Ordinal));
        var suppressed = Assert.Single(emissionContext.SuppressedAmbiguousOverloads);
        Assert.Contains("describe(a:b:c:)", suppressed, StringComparison.Ordinal);
    }

    [Fact]
    public void AllDefaultsOverload_DeclinedOnCSharpArityCollision_IsReported()
    {
        // The C# half of the same question, and the one decline in this emitter that used to leave no
        // trace: the reduced form `Describe(nint, nint)` is unambiguous on the SWIFT side (the sibling
        // carries different argument labels, so the shortened Swift call reaches only one
        // declaration) but would declare a C# signature the sibling already occupies. Declining it is
        // right; declining it silently is not — a member missing from the surface with no log line
        // and no report row is indistinguishable from a member the emitter never considered.
        var (method, env) = CreateClassMethodEnvironment(
            "Log", "describe",
            CreateArg("a", hasDefault: false),
            CreateArgWithDefault("b", "Config()"),
            CreateArg("c", hasDefault: false));

        AddSibling(
            method,
            CreateArg("x", hasDefault: false),
            CreateArg("y", hasDefault: false));

        var emissionContext = RunOverloads(env);

        Assert.DoesNotContain(
            emissionContext.ApiManifestEntries.Keys,
            k => k.StartsWith("Log.Describe(", StringComparison.Ordinal));

        var suppressed = Assert.Single(emissionContext.SuppressedAmbiguousOverloads);
        // Both sides are named — the row has to identify what was dropped AND what it collided with.
        var parts = suppressed.Split(" ~ ", StringSplitOptions.None);
        Assert.Equal(2, parts.Length);
        Assert.All(parts, p => Assert.Contains("Describe", p, StringComparison.Ordinal));
        // The declined form is the shorter one: the two surviving parameters of the reduced call.
        Assert.Equal(2, OverloadAmbiguityGuard.ParseKey(parts[0], 0).ParameterTypes.Count);
    }

    [Fact]
    public void AllDefaultsOverload_SurvivesWhenTheSiblingStillNeedsAnOmittedArgument()
    {
        // Same base name, but the sibling's second parameter is REQUIRED. The reduced call supplies
        // nothing for it, so only one declaration accepts the call and Swift resolves it. Declining
        // here would drop a member over a sibling that was never a candidate.
        var (method, env) = CreateClassMethodEnvironment(
            "Log", "describe",
            CreateArg("a", hasDefault: false),
            CreateArgWithDefault("b", "Config()"),
            CreateArg("c", hasDefault: false));

        AddSibling(
            method,
            CreateArg("a", hasDefault: false),
            WithSwiftType(CreateArg("b", hasDefault: false), "Swift.String"),
            CreateArg("c", hasDefault: false));

        var emissionContext = RunOverloads(env);

        var entry = Assert.Single(
            emissionContext.ApiManifestEntries.Keys,
            k => k.StartsWith("Log.Describe(", StringComparison.Ordinal));
        Assert.Equal(2, OverloadAmbiguityGuard.ParseKey(entry, 0).ParameterTypes.Count);
    }

    [Fact]
    public void AllDefaultsOverload_SurvivesWhenASiblingDiffersOnAKeptParameterType()
    {
        // The sibling defaults the same parameter, so it accepts a call of the same LENGTH — but the
        // kept argument `a` has a different type in each declaration, and that is precisely what lets
        // Swift tell them apart. Treating same-shape as ambiguous would decline on arity alone and
        // lose the member for every overloaded family in a library.
        var (method, env) = CreateClassMethodEnvironment(
            "Log", "describe",
            CreateArg("a", hasDefault: false),
            CreateArgWithDefault("b", "Config()"),
            CreateArg("c", hasDefault: false));

        AddSibling(
            method,
            WithSwiftType(CreateArg("a", hasDefault: false), "Swift.String"),
            CreateArgWithDefault("b", "Config()"),
            CreateArg("c", hasDefault: false));

        var emissionContext = RunOverloads(env);

        var entry = Assert.Single(
            emissionContext.ApiManifestEntries.Keys,
            k => k.StartsWith("Log.Describe(", StringComparison.Ordinal));
        Assert.Equal(2, OverloadAmbiguityGuard.ParseKey(entry, 0).ParameterTypes.Count);
    }

    [Fact]
    public void AllDefaultsOverload_DoesNotSpendATrimSlot()
    {
        // Six parameters, every one defaulted to an expression C# cannot spell inline. The trailing
        // run is longer than the per-method overload cap, so the trim ladder alone cannot reach the
        // shortest callable form and the all-defaults form is synthesized alongside it.
        //
        // The all-defaults form is an ADDITION to the ladder, never a substitution for part of it.
        // Charging it to the same budget removes the DEEPEST trim — the shortest arity the ladder had
        // — which is a public overload consumers already call, in exchange for an even shorter one
        // they have never seen. Removing a callable arity is a source-breaking change for every
        // consumer of the binding; adding one is not.
        var (_, env) = CreateClassMethodEnvironment(
            "Ledger", "record",
            CreateArgWithDefault("a", "Config()"),
            CreateArgWithDefault("b", "Config()"),
            CreateArgWithDefault("c", "Config()"),
            CreateArgWithDefault("d", "Config()"),
            CreateArgWithDefault("e", "Config()"),
            CreateArgWithDefault("f", "Config()"));

        var arities = EmittedArities(RunOverloads(env), "Ledger.Record");

        // The four trims the cap allows, counted down from the six-parameter primary.
        Assert.Superset(new HashSet<int> { 5, 4, 3, 2 }, arities);
        // Plus the form the trim ladder can never reach: every argument omitted, Swift's own defaults.
        Assert.Contains(0, arities);
    }

    [Fact]
    public void AllDefaultsOverload_AddsAnArity_AndRemovesNone()
    {
        // The same contract stated as the property that matters to a consumer, and measured on both
        // sides rather than written out: whatever the ladder emits without the all-defaults form, it
        // must still emit WITH it. The control suppresses the all-defaults form through the emitter's
        // own Swift-ambiguity path (a sibling declaration that accepts the fully-reduced call), so
        // both runs share one fixture and one code path and differ only in that form's presence.
        //
        // An arity vanishing while a never-before-emitted one appears is the shape of the regression
        // this pins: a consumer's existing call site stops compiling, and the replacement is a
        // signature no consumer has written yet.
        var (controlMethod, controlEnv) = CreateClassMethodEnvironment(
            "Ledger", "record",
            CreateArgWithDefault("a", "Config()"),
            CreateArgWithDefault("b", "Config()"),
            CreateArgWithDefault("c", "Config()"),
            CreateArgWithDefault("d", "Config()"),
            CreateArgWithDefault("e", "Config()"),
            CreateArgWithDefault("f", "Config()"));
        AddSibling(controlMethod, CreateArgWithDefault("z", "Config()"));

        var (_, env) = CreateClassMethodEnvironment(
            "Ledger", "record",
            CreateArgWithDefault("a", "Config()"),
            CreateArgWithDefault("b", "Config()"),
            CreateArgWithDefault("c", "Config()"),
            CreateArgWithDefault("d", "Config()"),
            CreateArgWithDefault("e", "Config()"),
            CreateArgWithDefault("f", "Config()"));

        var withoutAllDefaults = EmittedArities(RunOverloads(controlEnv), "Ledger.Record");
        var withAllDefaults = EmittedArities(RunOverloads(env), "Ledger.Record");

        // The control really is the ladder-only run — otherwise the comparison below is vacuous.
        Assert.DoesNotContain(0, withoutAllDefaults);
        Assert.Contains(0, withAllDefaults);
        Assert.Superset(withoutAllDefaults, withAllDefaults);
    }

    [Fact]
    public void TrimmedOverload_SiblingOfTheSameArityButDifferentTypes_StillEmitted()
    {
        // describe(a: Int, b = Config()) trims to Describe(nint). The sibling describe(x: String)
        // also takes one argument, but Describe(string) is a different C# signature and the Swift
        // call describe(a:) cannot reach it, so nothing about the sibling costs the overload.
        var (method, env) = CreateClassMethodEnvironment(
            "Log", "describe",
            CreateArg("a", hasDefault: false),
            CreateArgWithDefault("b", "Config()"));
        AddSibling(method, WithSwiftType(CreateArg("x", hasDefault: false), "Swift.String"));

        var emissionContext = RunOverloads(env);

        Assert.Contains(1, EmittedArities(emissionContext, "Log.Describe"));
        Assert.Empty(emissionContext.SuppressedAmbiguousOverloads);
    }

    [Fact]
    public void TrimmedOverload_SiblingDeclaringTheSameCSharpSignature_DeclinedAndReported()
    {
        // describe(x: Int) projects to Describe(nint), exactly the trim of describe(a: Int, b =
        // Config()). Swift tells them apart by label; C# cannot, so the trim is declined, and the
        // decline is reported naming both sides.
        var (method, env) = CreateClassMethodEnvironment(
            "Log", "describe",
            CreateArg("a", hasDefault: false),
            CreateArgWithDefault("b", "Config()"));
        AddSibling(method, CreateArg("x", hasDefault: false));

        var emissionContext = RunOverloads(env);

        Assert.DoesNotContain(1, EmittedArities(emissionContext, "Log.Describe"));
        var suppressed = Assert.Single(emissionContext.SuppressedAmbiguousOverloads);
        Assert.All(suppressed.Split(" ~ ", StringSplitOptions.None),
            side => Assert.Contains("Describe", side, StringComparison.Ordinal));
    }

    [Fact]
    public void TrimmedOverload_ReducedCallASiblingWouldWin_SpellsOutTheDefault()
    {
        // describe(a:flag: = 0:c: = Config()) beside describe(a:c: = Config()). The deepest trim
        // calls describe(a:), which the sibling matches with fewer defaults, so a shim that left
        // `flag` out would run the sibling. Writing `flag: 0` out keeps the call on the target with
        // the value Swift would have supplied.
        var (method, env) = CreateClassMethodEnvironment(
            "Log", "describe",
            CreateArg("a", hasDefault: false),
            CreateArgWithDefault("flag", "0"),
            CreateArgWithDefault("c", "Config()"));
        AddSibling(method, CreateArg("a", hasDefault: false), CreateArgWithDefault("c", "Config()"));

        var (emissionContext, swift) = RunOverloadsCapturingSwift(env);

        Assert.Contains(1, EmittedArities(emissionContext, "Log.Describe"));
        Assert.Matches(@"\.describe\(a: \w+, flag: 0\)", swift);
    }

    [Fact]
    public void TrimmedOverload_ReducedCallASiblingWouldWin_UnspellableDefault_DeclinedAndReported()
    {
        // The same pair, but the omitted default is an expression the shim cannot repeat. Nothing
        // steers describe(a:) back to the target, so the trim is declined and reported rather than
        // bound to the sibling.
        var (method, env) = CreateClassMethodEnvironment(
            "Log", "describe",
            CreateArg("a", hasDefault: false),
            CreateArgWithDefault("flag", "Config()"),
            CreateArgWithDefault("c", "Config()"));
        AddSibling(method, CreateArg("a", hasDefault: false), CreateArgWithDefault("c", "Config()"));

        var (emissionContext, swift) = RunOverloadsCapturingSwift(env);

        Assert.DoesNotContain(1, EmittedArities(emissionContext, "Log.Describe"));
        Assert.DoesNotMatch(@"\.describe\(a: \w+\)", swift);
        Assert.Contains(emissionContext.SuppressedAmbiguousOverloads,
            row => row.Contains("Swift describe(a:c:)", StringComparison.Ordinal));
    }

    [Theory]
    // init(start: Int, step: Int = 1, config: = Config()) trims to (nint, nint). A sibling
    // init(label: String, config: = Config()) has that arity, but (string, nint) differs at the first
    // argument, so no call binds both: the trim stays.
    [InlineData("Swift.String", "Swift.Int", true)]
    // The control: a sibling init(label: Int, config: = Config()) declares (nint, nint) itself.
    [InlineData("Swift.Int", "Swift.Int", false)]
    // Numeric siblings tie through implicit conversions: (int, long) against (nint, nint) is
    // ambiguous for two int arguments, so the trim yields, as it does to (int, nint).
    [InlineData("Swift.Int32", "Swift.Int64", false)]
    [InlineData("Swift.Int32", "Swift.Int", false)]
    public void TrimmedConstructor_SiblingOfTheSameArity_CollidesOnlyOnItsTypes(
        string siblingFirstType, string siblingSecondType, bool trimEmitted)
    {
        var emissionContext = RunCounterInitializerTrims(
            new[]
            {
                CreateArg("start", hasDefault: false),
                CreateArgWithDefault("step", "1"),
                CreateArgWithDefault("config", "Config()"),
            },
            WithSwiftType(CreateArg("label", hasDefault: false), siblingFirstType),
            WithSwiftType(CreateArgWithDefault("config", "Config()"), siblingSecondType));

        var arities = EmittedArities(emissionContext, "Counter.Counter");
        Assert.Contains(1, arities);
        Assert.Equal(trimEmitted, arities.Contains(2));
        Assert.Equal(trimEmitted, !emissionContext.SuppressedAmbiguousOverloads.Any());
    }

    [Fact]
    public void TrimmedConstructor_SiblingsNamesAreReadAsEmittedAfterDeduplication()
    {
        // init(size2: Counter, size: Int, config: = Config()) trims to (Counter size2, nint size). The
        // sibling init(y size: Int, size _: Counter) gives both parameters the C# name `size`, which
        // emission deduplicates to (nint size, Counter size2). Each position differs in type, but
        // `new Counter(size2: counter, size: 1)` binds both members, so the trim must be declined. Read
        // before deduplication, the sibling has no `size2` and the trim's first position looks
        // separating.
        var emissionContext = RunCounterInitializerTrims(
            new[]
            {
                WithSwiftType(CreateArg("size2", hasDefault: false), "TestModule.Counter"),
                CreateArg("size", hasDefault: false),
                CreateArgWithDefault("config", "Config()"),
            },
            WithPrivateName(CreateArg("y", hasDefault: false), "size"),
            WithPrivateName(WithSwiftType(CreateArg("size", hasDefault: false), "TestModule.Counter"), "_"));

        Assert.DoesNotContain(2, EmittedArities(emissionContext, "Counter.Counter"));
        Assert.NotEmpty(emissionContext.SuppressedAmbiguousOverloads);
    }

    /// <summary>
    /// Runs the default-parameter overloads of <c>Counter.init</c> with <paramref name="args"/>, beside
    /// one sibling initializer taking <paramref name="siblingArgs"/>.
    /// </summary>
    private static ModuleEmissionContext RunCounterInitializerTrims(ArgumentDecl[] args, params ArgumentDecl[] siblingArgs)
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Counter");
        var parentDecl = new StructDecl
        {
            Name = "Counter",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Counter"),
            MangledName = "$s10TestModule7CounterVN",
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
            MetadataAccessor = "$s10TestModule7CounterVMa"
        };
        moduleDecl.Types.Add(parentDecl);
        var method = new MethodDecl
        {
            Name = "init",
            MangledName = "$s10TestModule7CounterV5start6configACSi_SitcfC",
            MethodType = MethodType.Instance,
            IsConstructor = true,
            CSSignature = new List<ArgumentDecl> { CreateReturnArg(moduleDecl) }.Concat(args).ToList(),
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);
        AddSibling(method, siblingArgs);
        var env = new MethodEnvironment(method, typeDb)
        {
            EmittedProjectedSignatures = new HashSet<string>(StringComparer.Ordinal),
            ReservedOverloadShapes = new Dictionary<string, int>(StringComparer.Ordinal),
        };

        return RunOverloads(env);
    }

    [Fact]
    public void TrimLadder_DeclinedTrimsDoNotUseUpTheCap()
    {
        // tune(_:a:b:c:d:e:f:) has six trailing non-C#-expressible defaults, more than the cap, so it
        // gets trims down to one configuration argument, at most MaxOverloads of them. Its first two
        // trims collide with label-only siblings and are declined; a declined trim emits nothing, so
        // it must not use up the cap, or the one-configuration form Tune(base, a) is never tried.
        var (method, env) = CreateClassMethodEnvironment(
            "Ladder", "tune",
            CreateArg("base", hasDefault: false),
            CreateArgWithDefault("a", "Step()"),
            CreateArgWithDefault("b", "Step()"),
            CreateArgWithDefault("c", "Step()"),
            CreateArgWithDefault("d", "Step()"),
            CreateArgWithDefault("e", "Step()"),
            CreateArgWithDefault("f", "Step()"));
        AddSibling(method, CreateArg("base", false), CreateArg("p", false), CreateArg("q", false),
            CreateArg("r", false), CreateArg("s", false), CreateArg("t", false));
        AddSibling(method, CreateArg("base", false), CreateArg("p", false), CreateArg("q", false),
            CreateArg("r", false), CreateArg("s", false));

        var emissionContext = RunOverloads(env);

        Assert.Equal(new HashSet<int> { 4, 3, 2, 1 }, EmittedArities(emissionContext, "Ladder.Tune"));
        Assert.Equal(2, emissionContext.SuppressedAmbiguousOverloads.Count);
    }

    [Fact]
    public void TrimLadder_SignaturesAnotherProducerDeclaredDoNotUseUpTheCap()
    {
        // The same ladder, with its first two trims' signatures already declared by another
        // producer rather than by sibling declarations: those trims are refused as exact duplicates
        // and, like any declined trim, leave the cap to the shorter forms.
        var (method, env) = CreateClassMethodEnvironment(
            "Ladder", "tune",
            CreateArg("base", hasDefault: false),
            CreateArgWithDefault("a", "Step()"),
            CreateArgWithDefault("b", "Step()"),
            CreateArgWithDefault("c", "Step()"),
            CreateArgWithDefault("d", "Step()"),
            CreateArgWithDefault("e", "Step()"),
            CreateArgWithDefault("f", "Step()"));
        foreach (var trim in new[] { 1, 2 })
        {
            env.EmittedProjectedSignatures!.Add(DefaultParameterOverloadEmitter.GetProjectedOverloadKey(
                DefaultParameterOverloadEmitter.BuildOverloadDecl(method, trim), env.TypeDatabase));
        }

        var emissionContext = RunOverloads(env);

        Assert.Equal(new HashSet<int> { 4, 3, 2, 1 }, EmittedArities(emissionContext, "Ladder.Tune"));
    }

    [Fact]
    public void TrimLadder_TrimsProjectingToOneSignatureUseOneCapPlace()
    {
        // tune(_:a:b:c:unit:d:e:) defaults a Void parameter the projection drops, so dropping d and
        // e (trim 2), and dropping unit, d and e (trim 3), write the same C# signature. It is written
        // once, by trim 3, which leaves unit's default to Swift; the pair takes one place under the
        // cap, so Tune(base, a) is still reached.
        var unit = CreateArgWithDefault("unit", "()");
        unit.SwiftTypeSpec = TupleTypeSpec.Empty;
        var (_, env) = CreateClassMethodEnvironment(
            "Ladder", "tune",
            CreateArg("base", hasDefault: false),
            CreateArgWithDefault("a", "Step()"),
            CreateArgWithDefault("b", "Step()"),
            CreateArgWithDefault("c", "Step()"),
            unit,
            CreateArgWithDefault("d", "Step()"),
            CreateArgWithDefault("e", "Step()"));

        var (emissionContext, swift) = RunOverloadsCapturingSwift(env);

        Assert.Equal(new HashSet<int> { 5, 4, 3, 2, 1 }, EmittedArities(emissionContext, "Ladder.Tune"));
        var writtenTrims = System.Text.RegularExpressions.Regex.Matches(swift, @"DBW_Ladder_tune_\w+?_(\d+)\b")
            .Select(m => int.Parse(m.Groups[1].Value)).ToHashSet();
        Assert.Contains(3, writtenTrims);
        Assert.DoesNotContain(2, writtenTrims);
    }

    [Fact]
    public void TrimLadder_CapStillBoundsTheEmittedTrims()
    {
        // Without collisions the same declaration emits exactly MaxOverloads trims, the deepest
        // ladder rungs left untried, plus the all-defaults form.
        var (_, env) = CreateClassMethodEnvironment(
            "Ladder", "tune",
            CreateArg("base", hasDefault: false),
            CreateArgWithDefault("a", "Step()"),
            CreateArgWithDefault("b", "Step()"),
            CreateArgWithDefault("c", "Step()"),
            CreateArgWithDefault("d", "Step()"),
            CreateArgWithDefault("e", "Step()"),
            CreateArgWithDefault("f", "Step()"));

        var emissionContext = RunOverloads(env);

        Assert.Equal(new HashSet<int> { 6, 5, 4, 3, 1 }, EmittedArities(emissionContext, "Ladder.Tune"));
    }

    private static (ModuleEmissionContext Context, string Swift) RunOverloadsCapturingSwift(MethodEnvironment env)
    {
        var emissionContext = new ModuleEmissionContext();
        var swiftOutput = new StringWriter();
        DefaultParameterOverloadEmitter.TryEmitOverloads(
            new CSharpWriter(new StringWriter()), new SwiftWriter(swiftOutput), env, NullLogger.Instance, emissionContext);
        return (emissionContext, swiftOutput.ToString());
    }

    /// <summary>
    /// The parameter counts of every overload this producer actually wrote for
    /// <paramref name="memberPrefix"/>, read back from what it recorded as emitted API surface.
    /// </summary>
    private static HashSet<int> EmittedArities(ModuleEmissionContext emissionContext, string memberPrefix)
        => emissionContext.ApiManifestEntries.Keys
            .Where(k => k.StartsWith(memberPrefix + "(", StringComparison.Ordinal))
            .Select(k => OverloadAmbiguityGuard.ParseKey(k, 0).ParameterTypes.Count)
            .ToHashSet();

    /// <summary>
    /// Adds a second declaration of <paramref name="primary"/>'s Swift name to the same parent, so
    /// the emitter sees the overload family a real module would present.
    /// </summary>
    private static void AddSibling(MethodDecl primary, params ArgumentDecl[] args)
    {
        var csSignature = new List<ArgumentDecl> { CreateReturnArg(primary.ModuleDecl!) };
        csSignature.AddRange(args);

        var sibling = new MethodDecl
        {
            Name = primary.Name,
            MangledName = primary.MangledName + "_sibling",
            MethodType = primary.MethodType,
            IsConstructor = primary.IsConstructor,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = primary.ParentDecl,
            ModuleDecl = primary.ModuleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
        };

        ((TypeDecl)primary.ParentDecl!).Methods.Add(sibling);
    }

    private static ArgumentDecl WithPrivateName(ArgumentDecl arg, string privateName)
    {
        arg.PrivateName = privateName;
        return arg;
    }

    private static ArgumentDecl WithSwiftType(ArgumentDecl arg, string swiftTypeName)
    {
        arg.SwiftTypeSpec = new NamedTypeSpec(swiftTypeName);
        return arg;
    }

    /// <summary>
    /// Builds a final class <c>TestModule.{typeName}</c> carrying one instance method with
    /// <paramref name="args"/>, and returns it alongside an environment wired with the dedup and
    /// reservation tables the real emission loop threads through (without them the producer records
    /// nothing, which would make an API-manifest assertion vacuously pass).
    /// </summary>
    private static (MethodDecl method, MethodEnvironment env) CreateClassMethodEnvironment(
        string typeName, string methodName, params ArgumentDecl[] args)
    {
        var typeDb = new TypeDatabase();

        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDb.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName($"TestModule.{typeName}"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", typeName),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{typeName}"),
                MetadataAccessor = $"$s10TestModule{typeName.Length}{typeName}CMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class
            });
        typeDb.AddModuleDatabase(testModule);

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

        var parentDecl = new ClassDecl
        {
            Name = typeName,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{typeName}"),
            MangledName = $"$s10TestModule{typeName.Length}{typeName}CN",
            IsFinal = true,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
        moduleDecl.Types.Add(parentDecl);

        var csSignature = new List<ArgumentDecl> { CreateReturnArg(moduleDecl) };
        csSignature.AddRange(args);

        var method = new MethodDecl
        {
            Name = methodName,
            MangledName = $"$s10TestModule{typeName.Length}{typeName}C{methodName.Length}{methodName}yyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            UsesCdeclMethodWrapper = true,
            UsesWrapperLibrary = true,
        };
        parentDecl.Methods.Add(method);

        var env = new MethodEnvironment(method, typeDb)
        {
            EmittedProjectedSignatures = new HashSet<string>(StringComparer.Ordinal),
            ReservedOverloadShapes = new Dictionary<string, int>(StringComparer.Ordinal),
        };

        return (method, env);
    }

    private static ModuleEmissionContext RunOverloads(MethodEnvironment env)
    {
        var emissionContext = new ModuleEmissionContext();
        var csWriter = new CSharpWriter(new StringWriter());
        var swiftWriter = new SwiftWriter(new StringWriter());

        DefaultParameterOverloadEmitter.TryEmitOverloads(
            csWriter, swiftWriter, env, NullLogger.Instance, emissionContext);

        return emissionContext;
    }

    #endregion

    #region @_cdecl Method Wrapper Inheritance

    [Fact]
    public void OverloadCdeclCheck_UsesOriginalMethod_NotOverload()
    {
        // The overload emitter should check the ORIGINAL method's UsesCdeclMethodWrapper
        // flag, not the overload's. BuildOverloadDecl sets UsesWrapperLibrary=true on
        // overloads, which would cause ShouldEmitWrapper to return false if called on
        // the overload directly.
        var method = CreateMethodWithArgs(
            CreateArg("a", hasDefault: false),
            CreateArg("b", hasDefault: true));
        method.UsesCdeclMethodWrapper = true;

        var overload = DefaultParameterOverloadEmitter.BuildOverloadDecl(method, 1);

        // Overload has UsesWrapperLibrary=true, so ShouldEmitWrapper would reject it
        Assert.True(overload.UsesWrapperLibrary);
        Assert.False(overload.UsesCdeclMethodWrapper); // Not set yet (set by overload emitter)

        // But original method has the flag — the overload emitter should check this
        Assert.True(method.UsesCdeclMethodWrapper);
    }

    [Fact]
    public void TryEmitOverloads_MethodWithCdecl_EmitsBothSilgenAndCdeclWrappers()
    {
        // Full integration: a class instance method with UsesCdeclMethodWrapper=true
        // and a trailing default param should produce:
        //   1. A @_silgen_name Swift wrapper (calls original method with fewer args)
        //   2. A @_cdecl Swift wrapper on top (calls the @_silgen_name function)
        //   3. C# P/Invoke routed through the @_cdecl symbol
        // Build TypeDatabase with class type registered
        var typeDb = new TypeDatabase();
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDb.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.FinalCounter"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "FinalCounter"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.FinalCounter"),
                MetadataAccessor = "$s10TestModule12FinalCounterCMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class
            });
        typeDb.AddModuleDatabase(testModule);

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

        var parentDecl = new ClassDecl
        {
            Name = "FinalCounter",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.FinalCounter"),
            MangledName = "$s10TestModule12FinalCounterCN",
            IsFinal = true,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
        moduleDecl.Types.Add(parentDecl);

        var method = new MethodDecl
        {
            Name = "add",
            MangledName = "$s10TestModule12FinalCounterC3add6amount2bySi_SitF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                // Return: Swift.Int
                new ArgumentDecl
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                CreateArg("amount", hasDefault: false),
                CreateArg("by", hasDefault: true),
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            // Simulate that MethodHandler already set this flag on the primary method
            UsesCdeclMethodWrapper = true,
            UsesWrapperLibrary = true,
        };
        parentDecl.Methods.Add(method);

        var emissionContext = new ModuleEmissionContext();
        var csStringWriter = new StringWriter();
        var swiftStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(swiftStringWriter);
        var env = new MethodEnvironment(method, typeDb);
        var logger = NullLogger.Instance;

        DefaultParameterOverloadEmitter.TryEmitOverloads(
            csWriter, swiftWriter, env, logger, emissionContext);

        var swiftOutput = swiftStringWriter.ToString();
        var csOutput = csStringWriter.ToString();

        // 1. Must have @_silgen_name wrapper (calls original Swift method with default)
        Assert.Contains("@_silgen_name", swiftOutput);
        Assert.Contains("_dbw_add_", swiftOutput);

        // 2. Must have @_cdecl wrapper on top of the @_silgen_name function
        Assert.Contains("@_cdecl", swiftOutput);
        Assert.Contains("SBW_TestModule_FinalCounter_add_", swiftOutput);

        // 3. The @_cdecl wrapper must call the @_silgen_name function (not the original method)
        // The silgen function name follows the pattern _dbw_{methodName}_{hash}_{trimCount}
        Assert.Matches(@"_dbw_add_\w+_1", swiftOutput);

        // 4. C# output must have a P/Invoke with the @_cdecl symbol as entry point
        Assert.Contains("SBW_TestModule_FinalCounter_add_", csOutput);
        Assert.Contains("LibraryImport", csOutput);

        // 5. The @_silgen_name shim is described in the context the caller passed (the environment
        // carries none), as a member of the class it extends, forwarding to the original method.
        var shim = Assert.Single(SyntheticRegistration.AssertRegistered(
            emissionContext, swiftOutput, SwiftWrapperSynthesizer.DefaultParameterOverload));
        Assert.Equal(method.MangledName, shim.Forwards);
        Assert.Equal(SwiftCallSelfKind.Reference, shim.Self.Kind);
        Assert.Equal("TestModule.FinalCounter", shim.DeclaringType);
        Assert.Equal("Swift.Int", Assert.Single(shim.Parameters).SwiftType);
        Assert.Equal("Swift.Int", shim.ResultType);
    }

    [Fact]
    public void EmitDebugParamWrapper_DescribesTheShimAsAMemberOfTheExtendedType()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Logger");
        var parentDecl = new StructDecl
        {
            Name = "Logger",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Logger"),
            MangledName = "$s10TestModule6LoggerVN",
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
            MetadataAccessor = "$s10TestModule6LoggerVMa"
        };
        var method = new MethodDecl
        {
            Name = "log",
            MangledName = "$s10TestModule6LoggerV3log_4fileySi_s12StaticStringVtF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateReturnArg(moduleDecl),
                CreateArg("level", hasDefault: false),
                new ArgumentDecl
                {
                    Name = "file",
                    PrivateName = "file",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.StaticString"),
                    HasDefaultArg = true,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);
        var ctx = new ModuleEmissionContext();
        var output = new StringWriter();

        DefaultParameterOverloadEmitter.EmitDebugParamWrapper(
            new SwiftWriter(output), new MethodEnvironment(method, typeDb) { EmissionContext = ctx });

        var swift = output.ToString();
        var shim = Assert.Single(SyntheticRegistration.AssertRegistered(ctx, swift, SwiftWrapperSynthesizer.DebugParameterStrip));
        SyntheticRegistration.AssertEveryWrittenIsRegistered(ctx, swift, "DBG_");
        Assert.Equal("$s10TestModule6LoggerV3log_4fileySi_s12StaticStringVtF", shim.Forwards);
        Assert.Equal(SwiftCallSelfKind.Value, shim.Self.Kind);
        Assert.Equal("TestModule.Logger", shim.DeclaringType);
        // The debug parameter is stripped: the shim takes only what the caller supplies.
        Assert.Equal("Swift.Int", Assert.Single(shim.Parameters).SwiftType);
    }

    [Fact]
    public void TryEmitOverloads_AsyncMethodWithCdecl_SkipsCdeclWrapper()
    {
        // Issue O: Async methods should NOT get @_cdecl wrappers — @_cdecl functions
        // are synchronous and cannot call async _dbw_ extension methods (missing 'await').
        var typeDb = new TypeDatabase();
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDb.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.FinalCounter"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "FinalCounter"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.FinalCounter"),
                MetadataAccessor = "$s10TestModule12FinalCounterCMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class
            });
        typeDb.AddModuleDatabase(testModule);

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

        var parentDecl = new ClassDecl
        {
            Name = "FinalCounter",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.FinalCounter"),
            MangledName = "$s10TestModule12FinalCounterCN",
            IsFinal = true,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
        moduleDecl.Types.Add(parentDecl);

        var method = new MethodDecl
        {
            Name = "fetch",
            MangledName = "$s10TestModule12FinalCounterC5fetch5limitSi_SitF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                CreateArg("limit", hasDefault: false),
                CreateArg("offset", hasDefault: true),
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = true, // ASYNC method
            IsSynthesizedAccessor = false,
            UsesCdeclMethodWrapper = true,
            UsesWrapperLibrary = true,
        };
        parentDecl.Methods.Add(method);

        var emissionContext = new ModuleEmissionContext();
        var csStringWriter = new StringWriter();
        var swiftStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(swiftStringWriter);
        var env = new MethodEnvironment(method, typeDb);
        var logger = NullLogger.Instance;

        DefaultParameterOverloadEmitter.TryEmitOverloads(
            csWriter, swiftWriter, env, logger, emissionContext);

        var swiftOutput = swiftStringWriter.ToString();

        // Should still emit the @_silgen_name wrapper (synchronous factory calling with defaults)
        Assert.Contains("@_silgen_name", swiftOutput);
        Assert.Contains("_dbw_fetch_", swiftOutput);

        // Should NOT emit a synchronous @_cdecl method wrapper (Issue O).
        // The async callback @_cdecl (with _async suffix + Task { await }) IS expected —
        // it's the correct way to bridge async methods. What must NOT happen is
        // MethodWrapperEmitter emitting a synchronous @_cdecl that calls the async _dbw_
        // extension method without await.
        // The synchronous wrapper would have symbol like "SBW_TestModule_FinalCounter_fetch_..."
        // WITHOUT the _async suffix. The async wrapper correctly wraps with Task { await }.
        var cdeclMatches = System.Text.RegularExpressions.Regex.Matches(swiftOutput, @"@_cdecl\(""([^""]+)""\)");
        foreach (System.Text.RegularExpressions.Match match in cdeclMatches)
        {
            var symbol = match.Groups[1].Value;
            // Async wrapper symbols end in _async — those are fine
            Assert.True(symbol.EndsWith("_async"),
                $"Non-async @_cdecl wrapper found for async method: {symbol}. " +
                "Synchronous @_cdecl wrappers cannot call async _dbw_ extension methods.");
        }
    }

    #endregion
}
