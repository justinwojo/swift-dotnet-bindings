// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Unit coverage for <see cref="AppEntityKeyPathSingletonEmitter.IsEligibleConformerType"/>,
/// the gate that decides which closed <c>AppIntents.AppEntity</c> conformers get a
/// <c>{Conformer}AppEntityKeyPaths</c> singleton container.
///
/// <para>The end-to-end happy path (a concrete, public, local conformer with three
/// <c>var</c> properties) is pinned by the MockBook BindingTests
/// (<c>MockAppEntityTests</c>). These tests pin the NEGATIVE gates that BindingTests
/// can't cheaply express without a fixture per case: generic / SPI / module-internal
/// conformers must be rejected, because the Root of <c>KeyPath&lt;Root, V&gt;</c> must be a
/// single closed type referenceable from the public container and the wrapper TU.</para>
/// </summary>
public class AppEntityKeyPathSingletonEmitterTests
{
    [Theory]
    [InlineData("concrete", false, true)]
    [InlineData("frozen", true, true)]
    [InlineData("generic", false, false)]
    [InlineData("spi", false, false)]
    [InlineData("internal", false, false)]
    public void ConformerEligibility_RequiresAClosedPublicKeyPathRoot(string shape, bool frozen, bool expected)
    {
        var conformer = BuildStruct("Book", frozen);
        conformer.IsSpiProtected = shape == "spi";
        conformer.IsModuleInternal = shape == "internal";
        if (shape == "generic")
        {
            conformer.GenericParameters.Add(new GenericArgumentDecl(
                "τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>()));
            Assert.True(conformer.IsGeneric);
        }

        Assert.Equal(expected, AppEntityKeyPathSingletonEmitter.IsEligibleConformerType(conformer));
    }

    // ─── Computed-property admission (allowComputed gate) ─────────────────
    //
    // The AppEntity emitter calls KeyPathBagWalker.IsEmittableProperty with
    // allowComputed: true, because a concrete root forms valid KeyPaths for computed
    // properties (`\Root.getOnly` → KeyPath, `\Root.getSet` → WritableKeyPath). The
    // nested-bag path keeps the default (allowComputed: false) so only stored
    // bag fields are KeyPath leaves. These pin both sides of that switch.

    [Fact]
    public void StoredProperty_IsEmittable_RegardlessOfAllowComputed()
    {
        var stored = BuildProperty("title", hasStorage: true, hasSetter: true);
        Assert.True(KeyPathBagWalker.IsEmittableProperty(stored, allowAbstract: false, allowComputed: false));
        Assert.True(KeyPathBagWalker.IsEmittableProperty(stored, allowAbstract: false, allowComputed: true));
    }

    [Fact]
    public void ComputedProperty_RejectedByDefault_AdmittedWithAllowComputed()
    {
        var computed = BuildProperty("summary", hasStorage: false, hasSetter: false);
        // Nested-bag default: computed property is rejected as a non-stored leaf.
        Assert.Equal("!HasStorage",
            KeyPathBagWalker.WhyPropertyNotEmittable(computed, allowAbstract: false, allowComputed: false));
        // AppEntity-direct-root path: admitted.
        Assert.True(KeyPathBagWalker.IsEmittableProperty(computed, allowAbstract: false, allowComputed: true));
    }

    [Theory]
    [InlineData("shared", true, false, false, "IsStatic")]
    [InlineData("riskyValue", false, true, false, "EffectfulGetter")]
    [InlineData("loadedValue", false, false, true, "EffectfulGetter")]
    public void ComputedProperty_RequiresAnInstanceGetterWithoutEffects(
        string name, bool isStatic, bool throws, bool isAsync, string refusal)
    {
        var property = BuildProperty(name, hasStorage: false, hasSetter: false,
            isStatic: isStatic, getterThrows: throws, getterAsync: isAsync);
        Assert.Equal(refusal, KeyPathBagWalker.WhyPropertyNotEmittable(property, allowAbstract: false, allowComputed: true));
    }

    // ─── Helpers ──────────────────────────────────────────────────────────

    private static PropertyDecl BuildProperty(
        string name, bool hasStorage, bool hasSetter,
        bool isStatic = false, bool getterThrows = false, bool getterAsync = false)
    {
        var typeSpec = new NamedTypeSpec("Swift.String");
        var accessors = new List<AccessorDecl>
        {
            new GetAccessorDecl { Method = BuildAccessorMethod($"{name}_get", typeSpec, getterThrows, getterAsync) }
        };
        if (hasSetter)
            accessors.Add(new SetAccessorDecl { Method = BuildAccessorMethod($"{name}_set", typeSpec) });

        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = typeSpec,
            IsStatic = isStatic,
            HasStorage = hasStorage,
            Accessors = accessors,
            ParentDecl = null,
            ModuleDecl = null,
        };
    }

    private static MethodDecl BuildAccessorMethod(string name, TypeSpec typeSpec, bool throws = false, bool isAsync = false) =>
        new MethodDecl
        {
            Name = name,
            MangledName = $"$s{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Throws = throws,
            IsAsync = isAsync,
            IsSynthesizedAccessor = false,
            ParentDecl = null,
            ModuleDecl = null,
        };

    private static StructDecl BuildStruct(string name, bool frozen) =>
        new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}V",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            IsFrozen = frozen,
            MetadataAccessor = $"$s10TestModule{name.Length}{name}VMa",
            ParentDecl = null,
            ModuleDecl = null,
        };
}
