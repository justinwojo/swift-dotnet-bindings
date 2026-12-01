// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Pins <see cref="PublicMethodNameContext"/> and its <see cref="PublicMethodNameContext.ForMethod"/>
/// factory (AF05 Target C). The positional <c>GetPublicMethodName(string, bool, …)</c> shim and the
/// <c>in PublicMethodNameContext</c> overload must agree, and <c>ForMethod</c> must derive the seven
/// shaping fields from a <see cref="MethodDecl"/> the same way the authoritative emitted name does —
/// so no method-derived call site can silently drop a collision-shaping arg. The parent-name
/// collision axis (step 4c) is the one most easily lost; it is isolable from the noun→"Get" prefix
/// (step 3) only when the parameter count is non-zero, so the collision cases below use a parameter.
/// </summary>
public class PublicMethodNameContextTests
{
    private static ClassDecl MakeClass(string name, ModuleDecl module) => new()
    {
        Name = name,
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{module.Name}.{name}"),
        MangledName = $"$s{module.Name.Length}{module.Name}{name.Length}{name}C",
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

    private static ArgumentDecl Arg(TypeSpec type, string name) => new()
    {
        SwiftTypeSpec = type,
        Name = name,
        PrivateName = name,
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = null,
    };

    // A #file-style implicit debug parameter: HasDefaultArg + a name/type pair IsDebugParameter accepts.
    private static ArgumentDecl DebugArg(string name) => new()
    {
        SwiftTypeSpec = new NamedTypeSpec("Swift.StaticString"),
        Name = name,
        PrivateName = name,
        IsInOut = false,
        IsGeneric = false,
        HasDefaultArg = true,
        ParentDecl = null,
        ModuleDecl = null,
    };

    #region ForMethod — derives fields from a MethodDecl

    [Fact]
    public void ForMethod_DerivesAllFieldsAndMatchesPositionalNaming()
    {
        var module = TestModelFactory.CreateModuleDecl();
        var cls = MakeClass("DatabaseRegion", module);
        // CSSignature[0] = return slot (Swift.Int), [1] = one real parameter.
        var method = TestModelFactory.CreateMethod(
            "databaseRegion",
            parent: cls,
            args: new[] { ("", "Swift.Int"), ("other", "Swift.String") });

        var ctx = PublicMethodNameContext.ForMethod(method, siblingPropertyNames: null);

        Assert.Equal("databaseRegion", ctx.MethodName);
        Assert.False(ctx.IsAsync);
        Assert.True(ctx.HasReturnValue);          // non-void return slot
        Assert.Null(ctx.PropertyNames);
        Assert.False(ctx.IsSelfReturning);
        Assert.Equal("DatabaseRegion", ctx.ParentTypeName);
        Assert.Equal(1, ctx.ParameterCount);       // Skip(1) → one real param

        Assert.Equal("GetDatabaseRegion", NameProvider.GetPublicMethodName(in ctx));
        Assert.Equal("GetDatabaseRegion", NameProvider.GetPublicMethodName(
            "databaseRegion", isAsync: false, hasReturnValue: true, parentTypeName: "DatabaseRegion", parameterCount: 1));

        var noCollision = ctx with { ParentTypeName = null };
        Assert.Equal("DatabaseRegion", NameProvider.GetPublicMethodName(in noCollision));
    }

    [Fact]
    public void ForMethod_VoidReturn_HasNoReturnValue()
    {
        var module = TestModelFactory.CreateModuleDecl();
        var cls = MakeClass("Widget", module);
        // No args → factory emits a single empty-tuple slot → void return, zero params.
        var method = TestModelFactory.CreateMethod("refresh", parent: cls);

        var ctx = PublicMethodNameContext.ForMethod(method, siblingPropertyNames: null);

        Assert.False(ctx.HasReturnValue);
        Assert.Equal(0, ctx.ParameterCount);
    }

    [Fact]
    public void ForMethod_Accessor_HasNoReturnValue_EvenWithNonVoidReturnSlot()
    {
        // The `!IsAccessor` clause in HasReturnValue is the one formula delta the three key builders
        // gained over their former inline derivation. Accessors never reach the key builders in
        // practice, but pin the clause directly so a future change can't silently flip it.
        var module = TestModelFactory.CreateModuleDecl();
        var cls = MakeClass("Widget", module);
        var method = TestModelFactory.CreateMethod(
            "value",
            parent: cls,
            args: new[] { ("", "Swift.Int") }) with { IsAccessor = true };

        var ctx = PublicMethodNameContext.ForMethod(method, siblingPropertyNames: null);

        Assert.False(ctx.HasReturnValue);   // forced false by !IsAccessor despite the Swift.Int return slot
    }

    [Fact]
    public void ForMethod_ParameterCount_ExcludesDebugAndEmptyTupleParams()
    {
        // ParameterCount = CSSignature.Skip(1).Count(!IsDebugParameter && !IsEmptyTuple). Build a
        // signature with [return, realParam, debugParam, emptyTupleParam] and assert only the real
        // parameter is counted.
        var module = TestModelFactory.CreateModuleDecl();
        var cls = MakeClass("Widget", module);
        var method = TestModelFactory.CreateMethod("doWork", parent: cls) with
        {
            CSSignature = new List<ArgumentDecl>
            {
                Arg(new NamedTypeSpec("Swift.Int"), name: ""),                 // [0] return slot
                Arg(new NamedTypeSpec("Swift.String"), name: "value"),         // real parameter
                DebugArg("_file"),                                             // #file default arg
                Arg(TupleTypeSpec.Empty, name: ""),                            // empty-tuple param
            }
        };

        var ctx = PublicMethodNameContext.ForMethod(method, siblingPropertyNames: null);

        Assert.Equal(1, ctx.ParameterCount);
    }

    [Fact]
    public void ForMethod_ProtocolParentSuppliesItsNameWithoutClassGenericParameters()
    {
        var module = TestModelFactory.CreateModuleDecl();
        var protocol = (ProtocolDecl)module.Protocols[0];   // "IThing" from the factory
        var method = TestModelFactory.CreateMethod(
            "doWork",
            parent: protocol,
            args: new[] { ("", "Swift.Int"), ("v", "Swift.String") });

        var ctx = PublicMethodNameContext.ForMethod(method, siblingPropertyNames: null);

        Assert.Equal(protocol.Name, ctx.ParentTypeName);
        Assert.Null(ctx.ParentGenericParameterNames);
    }

    #endregion

    #region Generic-parameter collision axis (CS0102: member named like a declaring-type type parameter)

    [Theory]
    [InlineData(false, false, "T", "TMethod")]
    [InlineData(false, true, "T", "WithT")]
    [InlineData(false, false, "TElement", "T")]
    [InlineData(true, false, "T", "TAsync")]
    [InlineData(true, false, "TAsync", "TAsyncMethod")]
    public void Context_GenericParamCollision_UsesTheFinalMemberName(
        bool isAsync, bool isSelfReturning, string genericParameter, string expected)
    {
        var ctx = new PublicMethodNameContext(
            MethodName: "t",
            IsAsync: isAsync,
            HasReturnValue: true,
            PropertyNames: null,
            IsSelfReturning: isSelfReturning,
            ParentTypeName: "Box",
            ParameterCount: 1,
            ParentGenericParameterNames: new HashSet<string> { genericParameter });

        Assert.Equal(expected, NameProvider.GetPublicMethodName(in ctx));
    }

    [Fact]
    public void ForMethod_DerivesParentGenericParameterNames_FromGenericClassParent()
    {
        // ForMethod derives the axis from a generic (non-protocol) TypeDecl parent using the same
        // projection the class declaration emits (GetCSharpGenericParameterName over the type's OWN
        // params), so the rename and the emitted `<T>` list can never disagree.
        var module = TestModelFactory.CreateModuleDecl();
        var cls = MakeClass("AnimationDescription", module);
        cls.GenericParameters.Add(new GenericArgumentDecl(
            "τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>()));
        var method = TestModelFactory.CreateMethod(
            "t",
            parent: cls,
            args: new[] { ("", "Swift.Int"), ("duration", "Swift.Double") });

        var ctx = PublicMethodNameContext.ForMethod(method, siblingPropertyNames: null);

        Assert.NotNull(ctx.ParentGenericParameterNames);
        Assert.Contains("T", ctx.ParentGenericParameterNames!);
        Assert.Equal("TMethod", NameProvider.GetPublicMethodName(in ctx));
    }

    #endregion

    #region Property collision still folds in (regression guard for the propertyNames axis)

    [Fact]
    public void Context_PropertyCollision_AppendsMethod()
    {
        var ctx = new PublicMethodNameContext(
            MethodName: "title",
            IsAsync: false,
            HasReturnValue: false,
            PropertyNames: new HashSet<string> { "Title" },
            IsSelfReturning: false,
            ParentTypeName: null,
            ParameterCount: 1);

        Assert.Equal("TitleMethod", NameProvider.GetPublicMethodName(in ctx));
    }

    #endregion
}
