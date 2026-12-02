// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for NameProvider.GetPublicMethodName() — verb prefix, async prefix stripping,
/// and double-async prevention.
/// </summary>
public class NameProviderMethodNamingTests
{
    [Fact]
    public void NounMethods_GetPrefixDependsOnReturnAndParameterCount()
    {
        Assert.Equal("GetCount", NameProvider.GetPublicMethodName("count", isAsync: false, hasReturnValue: true));
        Assert.Equal("Count", NameProvider.GetPublicMethodName("count", isAsync: false, hasReturnValue: false));
        Assert.Equal("Data", NameProvider.GetPublicMethodName("data", isAsync: false));

        Assert.Equal("GetWeatherAsync", NameProvider.GetPublicMethodName("weather", isAsync: true, hasReturnValue: true, parameterCount: 0));
        Assert.Equal("WeatherAsync", NameProvider.GetPublicMethodName("weather", isAsync: true, hasReturnValue: true, parameterCount: 1));
        Assert.Equal("EqualTo", NameProvider.GetPublicMethodName("equalTo", isAsync: false, hasReturnValue: true, parameterCount: 1));
        Assert.Equal("Offset", NameProvider.GetPublicMethodName("offset", isAsync: false, hasReturnValue: true, parameterCount: 2));
    }

    #region Verb names keep one name across an overload pair

    [Theory]
    [InlineData("analyze", "AnalyzeAsync")]
    [InlineData("analyse", "AnalyseAsync")]
    [InlineData("analyzeTrack", "AnalyzeTrackAsync")]
    public void AnalyzeVerb_ZeroArg_KeepsTheLabelledOverloadsName(string swiftName, string expected)
    {
        // `analyze()` and `analyze(for:)` are one action; the zero-arg form must not become
        // GetAnalyzeAsync next to the labelled AnalyzeAsync(Set<AnalysisType>).
        var zeroArg = NameProvider.GetPublicMethodName(swiftName, isAsync: true, hasReturnValue: true, parameterCount: 0);
        var labelled = NameProvider.GetPublicMethodName(swiftName, isAsync: true, hasReturnValue: true, parameterCount: 1);
        Assert.Equal(expected, zeroArg);
        Assert.Equal(expected, labelled);
    }

    [Theory]
    [InlineData("analyzer", "GetAnalyzer")]
    [InlineData("analysis", "GetAnalysis")]
    public void AnalyzeVerb_DoesNotSwallowNounsSharingItsPrefix(string swiftName, string expected)
    {
        Assert.Equal(expected, NameProvider.GetPublicMethodName(swiftName, isAsync: false, hasReturnValue: true));
    }

    #endregion

    /// <summary>
    /// An async member's name is decided with its <c>Async</c> suffix, so a sibling property that
    /// spells the suffixed name (<c>getCountAsync</c> → <c>GetCountAsync</c>) collides with it even
    /// though the unsuffixed name (<c>GetCount</c>) is free. The method yields to the property, as it
    /// does for an unsuffixed collision; before, both bound as <c>GetCountAsync</c> (CS0102) and the
    /// compile recovery withdrew one of them.
    /// </summary>
    [Theory]
    [InlineData("count", true, 0, "GetCountMethodAsync")]
    [InlineData("getCount", false, 0, "GetCountMethodAsync")]
    [InlineData("refresh", false, 1, "RefreshMethodAsync")]
    public void AsyncMember_YieldsToASiblingPropertySpellingItsSuffixedName(string swiftName, bool hasReturnValue, int parameterCount, string expected)
    {
        var properties = new HashSet<string> { "GetCountAsync", "RefreshAsync" };
        Assert.Equal(expected, NameProvider.GetPublicMethodName(swiftName, isAsync: true, hasReturnValue: hasReturnValue,
            propertyNames: properties, parameterCount: parameterCount));
        // No sibling spells the suffixed name: nothing changes.
        Assert.Equal(expected.Replace("MethodAsync", "Async"), NameProvider.GetPublicMethodName(swiftName, isAsync: true,
            hasReturnValue: hasReturnValue, propertyNames: new HashSet<string>(), parameterCount: parameterCount));
    }

    [Fact]
    public void AsyncPrefix_IsStrippedOnlyForAsyncMethods()
    {
        Assert.Equal("GetAsyncInstance", NameProvider.GetPublicMethodName("asyncInstance", isAsync: false, hasReturnValue: true));
        Assert.Equal("GetInstanceAsync", NameProvider.GetPublicMethodName("asyncInstance", isAsync: true, hasReturnValue: true));
        Assert.Equal("GetStringAsync", NameProvider.GetPublicMethodName("asyncGetString", isAsync: true, hasReturnValue: true));
        Assert.Equal("GetStaticStringAsync", NameProvider.GetPublicMethodName("AsyncStaticString", isAsync: true, hasReturnValue: true));
    }

    [Fact]
    public void VerbMethods_KeepTheirVerbs()
    {
        foreach (var (name, expected) in new[]
        {
            ("createImage", "CreateImage"), ("isValid", "IsValid"), ("hasData", "HasData"),
            ("acceptsParameters", "AcceptsParameters"), ("sum", "Sum"), ("passThrough", "PassThrough")
        })
        {
            Assert.Equal(expected, NameProvider.GetPublicMethodName(name, isAsync: false, hasReturnValue: true));
        }

        Assert.Equal("LoadImageAsync", NameProvider.GetPublicMethodName("loadImage", isAsync: true, hasReturnValue: true));
    }

    #region Property collision + verb prefix

    [Fact]
    public void PropertyCollision_NounGetterGetsPrefixBeforeCheckingSiblingNames()
    {
        var props = new HashSet<string> { "Data" };
        // "data" with return → "GetData" which doesn't collide with "Data" property
        var result = NameProvider.GetPublicMethodName("data", isAsync: false, hasReturnValue: true, props);
        Assert.Equal("GetData", result);
    }

    [Fact]
    public void PropertyCollision_WithVerb_MethodSuffix()
    {
        var props = new HashSet<string> { "GetData" };
        // "getData" → "GetData" → collides with property → "GetDataMethod"
        var result = NameProvider.GetPublicMethodName("getData", isAsync: false, hasReturnValue: true, props);
        Assert.Equal("GetDataMethod", result);
    }

    [Fact]
    public void PropertyCollision_Async_GetsGetPrefix_NotMethodSuffix()
    {
        // A zero-arg async getter ("status() async") colliding with a "status" property
        // resolves via the Get prefix (GetStatusAsync), NOT the StatusMethodAsync infix —
        // the Get prefix is applied before the property-collision check.
        var props = new HashSet<string> { "Status" };
        var result = NameProvider.GetPublicMethodName("status", isAsync: true, hasReturnValue: true, props);
        Assert.Equal("GetStatusAsync", result);
    }

    #endregion

    [Fact]
    public void SelfReturningMethod_SuppressesTheGetPrefixForANoun()
    {
        Assert.Equal("EqualTo", NameProvider.GetPublicMethodName("equalTo", isAsync: false, hasReturnValue: true, isSelfReturning: true));
        Assert.Equal("GetEqualTo", NameProvider.GetPublicMethodName("equalTo", isAsync: false, hasReturnValue: true, isSelfReturning: false));
        Assert.Equal("MakeConstraints", NameProvider.GetPublicMethodName("makeConstraints", isAsync: false, hasReturnValue: true, isSelfReturning: true));
    }

    #region IsSelfReturningMethod detection — fluent/builder chains (rule 2)

    [Fact]
    public void IsSelfReturningMethod_SameModuleSiblingReturn_WithFluentMember_IsFluent()
    {
        // SnapKit's `equalToSuperview()` on ConstraintMakerRelatable returns a *sibling* builder
        // type in the same module (ConstraintMakerEditable) that ITSELF chains further (its own
        // methods return same-module builder types). It's a builder continuation, not a getter —
        // detected as self-returning so the noun→Get policy does not fire.
        var editable = BuildTypeWithMemberReturns(
            "SnapKit", "ConstraintMakerEditable",
            new NamedTypeSpec("SnapKit.ConstraintMakerRelatable")); // chains onward → builder family
        var method = BuildInstanceMethodReturning(
            "SnapKit", "ConstraintMakerRelatable",
            new NamedTypeSpec("SnapKit.ConstraintMakerEditable"),
            registeredReturnTypes: new[] { editable });
        Assert.True(MethodEnvironment.IsSelfReturningMethod(method));
    }

    [Fact]
    public void IsSelfReturningMethod_SameModuleDomainObjectReturn_NoFluentMember_IsNotFluent()
    {
        // Regression: `currentCollidable() -> BoundCollidable` and `vendBoxable() -> any Boxable`
        // are vending/getter methods. Their return type is a same-module *domain object* whose
        // own members return primitives (or it has no methods) — NOT a builder continuation. It
        // must keep its Get prefix (GetCurrentCollidable / GetVendBoxable), not be treated as
        // fluent. A same-module return alone is insufficient: the return type must itself be part
        // of a builder family.
        var domainObject = BuildTypeWithMemberReturns(
            "AppMod", "Collidable",
            new NamedTypeSpec("Swift.Int")); // member returns a primitive → not a chain
        var method = BuildInstanceMethodReturning(
            "AppMod", "RecognizerVendor",
            new NamedTypeSpec("AppMod.Collidable"),
            registeredReturnTypes: new[] { domainObject });
        Assert.False(MethodEnvironment.IsSelfReturningMethod(method));
    }

    [Fact]
    public void IsSelfReturningMethod_SameModuleReturn_TypeWithNoMethods_IsNotFluent()
    {
        // A same-module return whose type has no methods at all (a plain data protocol like
        // BoundCollidable, only a `collisionLabel` property) is a getter target, not a builder.
        var dataProtocol = BuildTypeWithMemberReturns("AppMod", "BoundCollidable");
        var method = BuildInstanceMethodReturning(
            "AppMod", "RecognizerVendor",
            new NamedTypeSpec("AppMod.BoundCollidable"),
            registeredReturnTypes: new[] { dataProtocol });
        Assert.False(MethodEnvironment.IsSelfReturningMethod(method));
    }

    [Fact]
    public void IsSelfReturningMethod_SameModuleReturn_UnresolvableType_IsNotFluent()
    {
        // If the same-module return type cannot be resolved to a declaration, the builder-family
        // test cannot confirm a chain — default to NOT fluent (keep Get), the conservative choice.
        var method = BuildInstanceMethodReturning(
            "AppMod", "RecognizerVendor",
            new NamedTypeSpec("AppMod.Unregistered"));
        Assert.False(MethodEnvironment.IsSelfReturningMethod(method));
    }

    [Fact]
    public void IsSelfReturningMethod_ExactParentReturn_IsFluent()
    {
        // Regression: the pre-existing exact-parent self-return still counts as fluent.
        var method = BuildInstanceMethodReturning(
            "SnapKit", "ConstraintMaker",
            new NamedTypeSpec("SnapKit.ConstraintMaker"));
        Assert.True(MethodEnvironment.IsSelfReturningMethod(method));
    }

    [Fact]
    public void IsSelfReturningMethod_ForeignModuleValueReturn_IsNotFluent()
    {
        // `count() -> Swift.Int` returns a foreign-module value type → still a getter (keeps Get).
        var method = BuildInstanceMethodReturning(
            "SnapKit", "ConstraintMakerRelatable",
            new NamedTypeSpec("Swift.Int"));
        Assert.False(MethodEnvironment.IsSelfReturningMethod(method));
    }

    [Fact]
    public void IsSelfReturningMethod_UnqualifiedGenericParamReturn_IsNotFluent()
    {
        // A method returning its own generic parameter (`-> T`, unqualified) is not a
        // module-qualified nominal — FromTypeSpec throws and it is treated as non-fluent.
        var method = BuildInstanceMethodReturning(
            "SnapKit", "Builder",
            new NamedTypeSpec("T"));
        Assert.False(MethodEnvironment.IsSelfReturningMethod(method));
    }

    [Fact]
    public void IsSelfReturningMethod_SameModuleGenericContainerReturn_IsNotFluent()
    {
        // `boxedHandler() -> Box<Handler>` returns a same-module *generic* container — a
        // value-producing getter, not a builder continuation. Generic returns are excluded so
        // the noun→Get policy still fires (GetBoxedHandler), unlike SnapKit's non-generic sibling.
        var box = new NamedTypeSpec("TestModule.Box");
        box.GenericParameters.Add(new NamedTypeSpec("TestModule.Handler"));
        var method = BuildInstanceMethodReturning("TestModule", "Loader", box);
        Assert.False(MethodEnvironment.IsSelfReturningMethod(method));
    }

    [Fact]
    public void GetPublicMethodName_FluentSiblingReturn_CollidingWithProperty_UsesWithPrefix()
    {
        // Collision-safety fixture: a fluent zero-arg method whose bare name (EqualToSuperview)
        // collides with a same-type property of the same name. Self-returning routes the collision
        // to the builder `With…` prefix — never a `Get…` prefix and never a CS0102/CS0111 dup.
        var props = new HashSet<string> { "EqualToSuperview" };
        var result = NameProvider.GetPublicMethodName(
            "equalToSuperview", isAsync: false, hasReturnValue: true,
            propertyNames: props, isSelfReturning: true, parameterCount: 0);
        Assert.Equal("WithEqualToSuperview", result);
    }

    private static MethodDecl BuildInstanceMethodReturning(
        string parentModule, string parentName, TypeSpec returnType,
        IReadOnlyList<TypeDecl> registeredReturnTypes = null)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = parentModule,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = registeredReturnTypes is null ? new List<TypeDecl>() : new List<TypeDecl>(registeredReturnTypes),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        };
        if (registeredReturnTypes is not null)
        {
            foreach (var t in registeredReturnTypes)
            {
                t.ModuleDecl = moduleDecl;
            }
        }
        var parentDecl = new StructDecl
        {
            Name = parentName,
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{parentModule}.{parentName}"),
            MangledName = "$sN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            IsFrozen = true,
            Conformances = new List<TypeConformance>(),
            MetadataAccessor = "",
        };
        return new MethodDecl
        {
            Name = "equalToSuperview",
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            MangledName = "$sM",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = returnType,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = parentDecl,
                    ModuleDecl = moduleDecl,
                }
            },
            Throws = false,
            IsAsync = false,
            GenericParameters = new List<GenericArgumentDecl>(),
            IsSynthesizedAccessor = false,
        };
    }

    /// <summary>
    /// Builds a same-module type declaration whose instance methods return the given specs.
    /// Register it via <see cref="BuildInstanceMethodReturning"/>'s <c>registeredReturnTypes</c>
    /// to control whether the builder-family test sees a chain continuation. Passing no member
    /// returns produces a type with no methods (a plain data type / getter target).
    /// </summary>
    private static TypeDecl BuildTypeWithMemberReturns(
        string module, string typeName, params TypeSpec[] memberReturns)
    {
        var typeDecl = new StructDecl
        {
            Name = typeName,
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{module}.{typeName}"),
            MangledName = $"$s{typeName}",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            IsFrozen = true,
            Conformances = new List<TypeConformance>(),
            MetadataAccessor = "",
        };
        int i = 0;
        foreach (var memberReturn in memberReturns)
        {
            typeDecl.Methods.Add(new MethodDecl
            {
                Name = $"member{i++}",
                ParentDecl = typeDecl,
                ModuleDecl = null,
                MangledName = $"$sMember{i}",
                MethodType = MethodType.Instance,
                IsConstructor = false,
                CSSignature = new List<ArgumentDecl>
                {
                    new()
                    {
                        SwiftTypeSpec = memberReturn,
                        Name = "",
                        PrivateName = "",
                        IsInOut = false,
                        IsGeneric = false,
                        ParentDecl = typeDecl,
                        ModuleDecl = null,
                    }
                },
                Throws = false,
                IsAsync = false,
                GenericParameters = new List<GenericArgumentDecl>(),
                IsSynthesizedAccessor = false,
            });
        }
        return typeDecl;
    }

    #endregion

    #region Mutating methods are not getters (skip the Get prefix)

    [Fact]
    public void Mutating_Async_NounGetter_StaysBareAsync_NoGetPrefix()
    {
        // A mutating method advances/changes state — it is not a getter. AsyncIteratorProtocol.next()
        // must stay NextAsync (the async-sequence bridge dispatches the iterator advance via that fixed
        // name), not GetNextAsync.
        var result = NameProvider.GetPublicMethodName("next", isAsync: true, hasReturnValue: true, parameterCount: 0, isMutating: true);
        Assert.Equal("NextAsync", result);
    }

    [Fact]
    public void Mutating_Sync_NounGetter_SkipsGetPrefix()
    {
        var result = NameProvider.GetPublicMethodName("next", isAsync: false, hasReturnValue: true, parameterCount: 0, isMutating: true);
        Assert.Equal("Next", result);
    }

    #endregion
}
