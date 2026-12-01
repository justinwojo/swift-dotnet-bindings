// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="ClosedStaticFactoryGate"/> — the predicate that admits
/// the WeatherKit-shape static accessor where a generic parent
/// <c>Foo&lt;T&gt;</c> exposes <c>static var preset: Foo&lt;ConcreteT&gt;</c>.
/// The 5 gating conditions live in the gate; this suite pins each one.
/// </summary>
public class ClosedStaticFactoryGateTests
{
    private const string TestModule = "TestModule";

    [Theory]
    [InlineData("closed generic getter", true)] // The parser copies the parent's generic parameters onto the closed accessor.
    [InlineData("instance getter", false)] // An instance getter requires receiver handling.
    [InlineData("nongeneric parent", false)] // An ordinary static getter uses the usual emission path.
    [InlineData("value parameter", false)] // A setter can carry the open parent parameter in its value.
    public void IsClosedStaticFactoryAccessor_RequiresAStaticGenericGetter(string shape, bool expected)
    {
        var parent = shape == "nongeneric parent"
            ? CreateNonGenericStructDecl("Query")
            : CreateGenericStructDecl("Query", "T");
        var returnSpec = MakeBoundReturn(TestModule, "Query", innerName: $"{TestModule}.StatA");
        var accessor = CreateStaticAccessor("presetA", parent, returnSpec);
        if (shape == "instance getter")
            accessor.MethodType = MethodType.Instance;
        if (shape == "value parameter")
            accessor.CSSignature.Add(CreateSetterValueParameter());

        if (expected)
            Assert.True(accessor.IsGeneric);

        Assert.Equal(expected, ClosedStaticFactoryGate.IsClosedStaticFactoryAccessor(accessor));
    }

    [Theory]
    [InlineData("bare parameter", false)] // Returning T directly exposes the open parent parameter.
    [InlineData("different nominal", false)] // The factory must return the parent's nominal type.
    [InlineData("open parameter", false)] // Query<T> still needs generic metadata.
    [InlineData("nested open parameter", false)] // Query<Box<T>> still needs metadata for the nested T.
    [InlineData("unqualified closed nominal", true)] // The parser can supply a short nominal name.
    public void IsClosedStaticFactoryAccessor_RequiresTheParentsNominalTypeWithClosedArguments(
        string shape, bool expected)
    {
        var parent = CreateGenericStructDecl("Query", "T");
        var returnSpec = shape switch
        {
            "bare parameter" => new NamedTypeSpec("τ_0_0"),
            "different nominal" => MakeBoundReturn(TestModule, "OtherType", $"{TestModule}.StatA"),
            "open parameter" => new NamedTypeSpec($"{TestModule}.Query", new NamedTypeSpec("τ_0_0")),
            "nested open parameter" => new NamedTypeSpec($"{TestModule}.Query",
                new NamedTypeSpec($"{TestModule}.Box", new NamedTypeSpec("τ_0_0"))),
            "unqualified closed nominal" => new NamedTypeSpec("Query", new NamedTypeSpec("StatA")),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        var accessor = CreateStaticAccessor("preset", parent, returnSpec);

        Assert.Equal(expected, ClosedStaticFactoryGate.IsClosedStaticFactoryAccessor(accessor));
    }

    [Theory]
    [InlineData(false)] // A static MethodDecl cannot make an instance property eligible.
    [InlineData(true)] // Both the property and the accessor are static.
    public void IsClosedStaticFactoryAccessor_WithAccessor_ReadsThePropertyStaticFlag(bool isStatic)
    {
        var parent = CreateGenericStructDecl("Query", "T");
        var returnSpec = MakeBoundReturn(TestModule, "Query", innerName: $"{TestModule}.StatA");
        var accessor = CreateStaticAccessor("presetA", parent, returnSpec);
        var property = CreatePropertyDecl("presetA", isStatic, returnSpec);

        Assert.Equal(isStatic, ClosedStaticFactoryGate.IsClosedStaticFactoryAccessor(property, accessor));
    }

    [Theory]
    [InlineData(true)] // A setter still needs the wrapper's generic eligibility gates.
    [InlineData(false)] // A closed getter needs no setter value parameter.
    public void IsClosedStaticFactoryAccessor_PropertyOnly_RequiresGetterWithoutSetter(bool withSetter)
    {
        var parent = CreateGenericStructDecl("Query", "T");
        var returnSpec = MakeBoundReturn(TestModule, "Query", innerName: $"{TestModule}.StatA");
        var getterMethod = CreateStaticAccessor("presetA", parent, returnSpec);
        var accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } };
        if (withSetter)
        {
            var setterMethod = CreateStaticAccessor("presetA", parent, returnSpec);
            setterMethod.CSSignature.Add(CreateSetterValueParameter());
            accessors.Add(new SetAccessorDecl { Method = setterMethod });
        }
        var property = CreatePropertyDeclWithAccessors("presetA", isStatic: true, returnSpec, accessors);

        Assert.Equal(!withSetter, ClosedStaticFactoryGate.IsClosedStaticFactoryAccessor(property));
    }

    [Fact]
    public void IsClosedStaticFactoryAccessor_ClassParent_ReturnsFalse()
    {
        // The wrapper emits the IndirectResult (resultPtr) shape, so the P/Invoke must
        // also classify as IndirectResult. CdeclReturnMapping returns ClassPointer
        // (needsResultPtr=false, direct IntPtr return) for class returns, which would
        // produce an ABI-mismatched P/Invoke against the resultPtr-shaped wrapper.
        // SameNominalAsParent forces return-kind == parent-kind, so guarding parent on
        // StructDecl keeps the two sides in lockstep.
        var parent = CreateGenericClassDecl("Query", "T");
        var returnSpec = MakeBoundReturn(TestModule, "Query", innerName: $"{TestModule}.StatA");
        var accessor = CreateStaticAccessor("presetA", parent, returnSpec);

        Assert.False(ClosedStaticFactoryGate.IsClosedStaticFactoryAccessor(accessor));
    }

    #region Helpers

    private static StructDecl CreateGenericStructDecl(string name, string genericParamFriendlyName)
    {
        return new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{TestModule}.{name}"),
            MangledName = $"$s10{TestModule.Length}{TestModule}{name.Length}{name}V",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsFrozen = true,
            MetadataAccessor = $"$s10{TestModule.Length}{TestModule}{name.Length}{name}VMa",
            GenericParameters = new List<GenericArgumentDecl>
            {
                new GenericArgumentDecl(
                    "τ_0_0",
                    genericParamFriendlyName,
                    new List<GenericParameterConformance>(),
                    new List<GenericParameterConformance>())
            }
        };
    }

    private static ClassDecl CreateGenericClassDecl(string name, string genericParamFriendlyName)
    {
        return new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{TestModule}.{name}"),
            MangledName = $"$s10{TestModule.Length}{TestModule}{name.Length}{name}C",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsFinal = true,
            GenericParameters = new List<GenericArgumentDecl>
            {
                new GenericArgumentDecl(
                    "τ_0_0",
                    genericParamFriendlyName,
                    new List<GenericParameterConformance>(),
                    new List<GenericParameterConformance>())
            }
        };
    }

    private static StructDecl CreateNonGenericStructDecl(string name)
    {
        return new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{TestModule}.{name}"),
            MangledName = $"$s10{TestModule.Length}{TestModule}{name.Length}{name}V",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsFrozen = true,
            MetadataAccessor = $"$s10{TestModule.Length}{TestModule}{name.Length}{name}VMa",
        };
    }

    private static MethodDecl CreateStaticAccessor(string name, TypeDecl parent, TypeSpec returnSpec)
    {
        // Mirror SwiftABIParser behavior: an accessor without its own GenericSig
        // (true for the closed-static-factory shape) receives a copy of the parent
        // TypeDecl.GenericParameters (the τ_0_X entries). The gate itself does not
        // inspect GenericParameters, but downstream PInvokeEmitter /
        // MethodMarshalPlanBuilder paths iterate this list, so fixtures must match
        // production state for the test surface to be faithful.
        var accessor = new MethodDecl
        {
            Name = name,
            MangledName = $"$s10{TestModule.Length}{TestModule}{name.Length}{name}vgZ",
            MethodType = MethodType.Static,
            IsConstructor = false,
            IsAccessor = true,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = returnSpec,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null,
                }
            },
            GenericParameters = parent.GenericParameters.ToList(),
            ParentDecl = parent,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
        };
        return accessor;
    }

    private static ArgumentDecl CreateSetterValueParameter() => new()
    {
        Name = "newValue",
        PrivateName = "newValue",
        SwiftTypeSpec = new NamedTypeSpec($"{TestModule}.StatA"),
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = null,
    };

    private static PropertyDecl CreatePropertyDecl(string name, bool isStatic, TypeSpec returnSpec)
    {
        return CreatePropertyDeclWithAccessors(name, isStatic, returnSpec, new List<AccessorDecl>());
    }

    private static PropertyDecl CreatePropertyDeclWithAccessors(string name, bool isStatic, TypeSpec returnSpec, List<AccessorDecl> accessors)
    {
        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = returnSpec,
            IsStatic = isStatic,
            HasStorage = false,
            Accessors = accessors,
            ParentDecl = null,
            ModuleDecl = null,
        };
    }

    private static NamedTypeSpec MakeBoundReturn(string module, string nominal, string innerName)
    {
        var spec = new NamedTypeSpec($"{module}.{nominal}");
        spec.GenericParameters.Add(new NamedTypeSpec(innerName));
        return spec;
    }

    #endregion
}
