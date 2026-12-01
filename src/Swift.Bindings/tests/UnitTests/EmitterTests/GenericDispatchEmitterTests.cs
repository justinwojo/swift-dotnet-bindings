// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for GenericDispatchEmitter internal helpers — categorical guards that
/// determine whether a generic member is eligible for the GSF / static-dispatch
/// render path.
/// </summary>
public class GenericDispatchEmitterTests
{
    private static StructDecl CreateStruct(
        string name,
        ModuleDecl moduleDecl,
        BaseDecl parent,
        bool isGeneric)
    {
        var genericParameters = new List<GenericArgumentDecl>();
        if (isGeneric)
        {
            genericParameters.Add(new GenericArgumentDecl(
                "τ_0_0",
                "T",
                new List<GenericParameterConformance>(),
                new List<GenericParameterConformance>()));
        }
        return new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
            MangledName = $"$s{moduleDecl.Name.Length}{moduleDecl.Name}{name.Length}{name}VN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = genericParameters,
            Conformances = new List<TypeConformance>(),
            ParentDecl = parent,
            ModuleDecl = moduleDecl,
            IsFrozen = true,
            MetadataAccessor = "$sMa"
        };
    }

    // --- OuterMatchesParent ---

    [Theory]
    [InlineData("Builder", true)]
    [InlineData("TestModule.Builder", true)]
    [InlineData("OtherModule.Builder", false)]
    [InlineData("Container", false)]
    public void OuterMatchesParent_UsesExactQualificationWhenPresent(string outerName, bool expected)
    {
        var module = EmitterTestHelpers.CreateEmptyModule();
        var parent = CreateStruct("Builder", module, module, isGeneric: true);

        Assert.Equal(expected, GenericDispatchEmitter.OuterMatchesParent(new NamedTypeSpec(outerName), parent));
    }
}
