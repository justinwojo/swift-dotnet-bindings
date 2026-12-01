// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Unit coverage for <see cref="ConformerKeyPathInitFactoryEmitter.TryRecognizeInitShape"/>,
/// the shape recognizer that decides which dependency constructors are rescuable as
/// consumer-side EntityProperty factories.
///
/// <para>The end-to-end happy path (a real dependency <c>MiniEntityProperty&lt;Value&gt;</c>
/// with <c>init&lt;Entity: AppEntity&gt;(identifier:, getter:/getSetter:)</c>, closed against
/// the MockBook conformer) is pinned by the <c>EntityPropertyFactoryTests</c> BindingTests.
/// These tests pin the recognizer in isolation: the structural gates that admit the shape and,
/// just as importantly, the negatives that must reject it — because a false positive would
/// emit a factory + Swift trampoline that fails to type-check and gets silently stripped.</para>
/// </summary>
public class ConformerKeyPathInitFactoryEmitterTests
{
    private const string AppEntity = "AppIntents.AppEntity";

    [Theory]
    [InlineData("Swift.KeyPath", "getter", "Entity", "Value", "identifier", false)]
    [InlineData("Swift.WritableKeyPath", "getSetter", "Entity", "Value", "identifier", true)]
    [InlineData("Swift.KeyPath", "getter", "Entity", "Value", null, false)]
    [InlineData("Swift.KeyPath", "getter", "τ_1_0", "τ_0_0", "identifier", false)]
    public void RecognizesSupportedKeyPathsAndReportsTheirShape(
        string family, string label, string root, string value, string? scalar, bool writable)
    {
        var dep = BuildGenericClass("MiniEntityProperty");
        string[] scalars = scalar is null ? [] : [scalar];
        var ctor = BuildKeyPathCtor(family, label, root, AppEntity, value, scalars);
        dep.Methods.Add(ctor);

        Assert.True(ConformerKeyPathInitFactoryEmitter.TryRecognizeInitShape(dep, ctor, out var shape));
        Assert.Equal(writable, shape.KeyPathIsWritable);
        Assert.Equal(label, shape.KeyPathArgLabel);
        Assert.Equal(AppEntity, shape.ConstraintProtocolQualifiedName);
        Assert.Equal(scalars, shape.ScalarLabels);
    }

    [Theory]
    [InlineData("Plain", 0)]
    [InlineData("TwoParam", 2)]
    public void RejectsAClassWithoutExactlyOneGenericParameter(string name, int genericCount)
    {
        var dep = BuildGenericClass(name, genericCount);
        var ctor = BuildKeyPathCtor("Swift.KeyPath", "getter", "Entity", AppEntity, "Value", ["identifier"]);
        dep.Methods.Add(ctor);

        Assert.False(ConformerKeyPathInitFactoryEmitter.TryRecognizeInitShape(dep, ctor, out _));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 2)]
    public void RequiresAnInitializerWithExactlyOneMethodGenericParameter(bool isConstructor, int genericCount)
    {
        var dep = BuildGenericClass("MiniEntityProperty");
        var ctor = BuildKeyPathCtor("Swift.KeyPath", "getter", "Entity", AppEntity, "Value", ["identifier"])
            with { IsConstructor = isConstructor };

        // Index 0 is the class's generic. The constructor must add exactly the key-path root.
        if (genericCount == 0)
            ctor.GenericParameters.RemoveAt(1);
        if (genericCount == 2)
            ctor.GenericParameters.Add(new GenericArgumentDecl("τ_1_1", "Other", [], []));
        dep.Methods.Add(ctor);

        Assert.False(ConformerKeyPathInitFactoryEmitter.TryRecognizeInitShape(dep, ctor, out _));
    }

    [Theory]
    [InlineData("Swift.ReferenceWritableKeyPath", "getSetter", "Entity", AppEntity, "Value", null, null)]
    [InlineData("Swift.KeyPath", "getter", "SomeModule.ConcreteRoot", AppEntity, "Value", null, null)]
    [InlineData("Swift.KeyPath", "getter", "Entity", null, "Value", null, null)]
    [InlineData("Swift.KeyPath", "getter", "Entity", AppEntity, "Value", "Swift.Identifiable", null)]
    [InlineData("Swift.KeyPath", "getter", "Entity", AppEntity, "Value", "Swift.Hashable", "ID")]
    [InlineData("Swift.KeyPath", "getter", "Entity", AppEntity, "Swift.String", null, null)]
    public void RejectsKeyPathsThatCannotCloseOverOneProtocolConformer(
        string family, string label, string root, string? protocol, string value, string? extraProtocol,
        string? associatedType)
    {
        var dep = BuildGenericClass("MiniEntityProperty");
        var ctor = BuildKeyPathCtor(family, label, root, protocol, value, ["identifier"],
            rootMatchesMethodGeneric: root != "SomeModule.ConcreteRoot");
        if (extraProtocol != null)
        {
            var methodGeneric = ctor.GenericParameters.Single(g => g.TypeName == "τ_1_0");
            var target = SwiftTypeName.FromModuleQualifiedName(extraProtocol);
            if (associatedType == null)
                methodGeneric.GenericConformances.Add(new GenericParameterConformance(
                    new[] { "τ_1_0" }, target, ConformanceKind.Protocol));
            else
                methodGeneric.AssosiatedTypeConformances.Add(new GenericParameterConformance(
                    new[] { "τ_1_0", associatedType }, target, ConformanceKind.Protocol));
        }
        dep.Methods.Add(ctor);

        Assert.False(ConformerKeyPathInitFactoryEmitter.TryRecognizeInitShape(dep, ctor, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsAnExtraUnsupportedInitializerParameter(bool secondKeyPath)
    {
        var dep = BuildGenericClass("MiniEntityProperty");
        var ctor = BuildKeyPathCtor("Swift.KeyPath", "getter", "Entity", AppEntity, "Value",
            secondKeyPath ? [] : ["identifier"]);
        if (secondKeyPath)
            ctor.CSSignature.Add(Arg("other", KeyPathSpec("Swift.KeyPath", "Entity", "Value")));
        else
            ctor.CSSignature.Insert(1, Arg("count", new NamedTypeSpec("Swift.Int")));

        Assert.False(ConformerKeyPathInitFactoryEmitter.TryRecognizeInitShape(dep, ctor, out _));
    }

    // ─── Builders ─────────────────────────────────────────────────────────

    private static ClassDecl BuildGenericClass(string name, int genericCount = 1)
    {
        var generics = new List<GenericArgumentDecl>();
        for (int i = 0; i < genericCount; i++)
        {
            // The first class generic is the "Value" slot the recognizer checks against.
            var sugared = i == 0 ? "Value" : $"T{i}";
            generics.Add(new GenericArgumentDecl(
                $"τ_0_{i}", sugared,
                new List<GenericParameterConformance>(),
                new List<GenericParameterConformance>()));
        }

        return new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"DepModule.{name}"),
            MangledName = $"$s9DepModule{name.Length}{name}C",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = generics,
            Conformances = new List<TypeConformance>(),
            IsFinal = true,
            ParentDecl = null,
            ModuleDecl = null,
        };
    }

    private static MethodDecl BuildKeyPathCtor(
        string keyPathFamily, string keyPathLabel,
        string rootName, string? rootProtocol, string valueName,
        IReadOnlyList<string> scalarLabels,
        bool rootMatchesMethodGeneric = true)
    {
        // The method-own generic `Entity`, optionally constrained `: AppEntity`.
        var conformances = new List<GenericParameterConformance>();
        if (rootProtocol is not null)
            conformances.Add(new GenericParameterConformance(
                new[] { "τ_1_0" },
                SwiftTypeName.FromModuleQualifiedName(rootProtocol),
                ConformanceKind.Protocol));
        // Sugared name is "Entity" so a rootName of "Entity" or "τ_1_0" both match — unless the
        // test wants a non-matching concrete root.
        var methodGeneric = new GenericArgumentDecl(
            "τ_1_0", rootMatchesMethodGeneric ? "Entity" : "UnrelatedSugar",
            conformances, new List<GenericParameterConformance>());

        var sig = new List<ArgumentDecl>
        {
            // Index 0 is the constructor return type; recognition starts at index 1.
            Arg("$return", new NamedTypeSpec("DepModule.MiniEntityProperty")),
        };
        foreach (var label in scalarLabels)
            sig.Add(Arg(label, new NamedTypeSpec("Swift.String")));
        sig.Add(Arg(keyPathLabel, KeyPathSpec(keyPathFamily, rootName, valueName)));

        return new MethodDecl
        {
            Name = "init",
            MangledName = "$s9DepModuleInit",
            MethodType = MethodType.Instance,
            IsConstructor = true,
            CSSignature = sig,
            // Mirror the real ABI shape: a constructor's generic list carries the enclosing
            // class's generic(s) (depth-0, τ_0_0/Value) ahead of the method-own generic
            // (depth-1, τ_1_0/Entity). The recognizer must isolate the method-own one.
            GenericParameters = new List<GenericArgumentDecl>
            {
                new GenericArgumentDecl(
                    "τ_0_0", "Value",
                    new List<GenericParameterConformance>(),
                    new List<GenericParameterConformance>()),
                methodGeneric,
            },
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            ParentDecl = null,
            ModuleDecl = null,
        };
    }

    private static NamedTypeSpec KeyPathSpec(string family, string root, string value) =>
        new NamedTypeSpec(family, new NamedTypeSpec(root), new NamedTypeSpec(value));

    private static ArgumentDecl Arg(string name, TypeSpec spec) =>
        new ArgumentDecl
        {
            Name = name,
            SwiftTypeSpec = spec,
            PrivateName = name,
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = null,
        };
}
