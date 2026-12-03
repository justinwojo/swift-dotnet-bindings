// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// The nil-capable companion of an unconstrained generic <c>T?</c> member. <c>T?</c> on an
/// unconstrained <c>T</c> is only a nullable annotation, so a value-type instantiation reads Swift's
/// <c>nil</c> as <c>default(T)</c>; the companion (<c>Try…(out T)</c>) returns whether Swift returned
/// a value. These tests pin which shapes get one, which names keep it out, and the return plan it reads
/// the Optional with. End-to-end round-trips: <c>UnconstrainedOptionalGenericsTests</c> in BindingTests.
/// </summary>
public class NilCapableOptionalCompanionTests
{
    private static GenericContext ContextWith(params string[] swiftNames)
    {
        var mapping = new Dictionary<string, GenericParameterCSName>();
        for (int i = 0; i < swiftNames.Length; i++)
            mapping[swiftNames[i]] = new GenericParameterCSName($"T{i}");
        return new GenericContext(mapping);
    }

    private static MethodDecl Method(string name, ModuleDecl module, bool isAsync = false) => new()
    {
        Name = name,
        MangledName = "",
        MethodType = MethodType.Instance,
        IsConstructor = false,
        CSSignature = new List<ArgumentDecl>(),
        Throws = false,
        IsAsync = isAsync,
        GenericParameters = new List<GenericArgumentDecl>(),
        ParentDecl = null,
        ModuleDecl = module,
    };

    [Fact]
    public void IsGenericParameterOptional_OnlyOptionalOfABareGenericInScope()
    {
        var ctx = ContextWith("τ_0_0");

        Assert.True(NilCapableOptionalCompanion.IsGenericParameterOptional(
            new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("τ_0_0")), ctx));

        // Not Optional, not a generic in scope, a composite, and no context at all.
        Assert.False(NilCapableOptionalCompanion.IsGenericParameterOptional(new NamedTypeSpec("τ_0_0"), ctx));
        Assert.False(NilCapableOptionalCompanion.IsGenericParameterOptional(
            new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("τ_1_0")), ctx));
        Assert.False(NilCapableOptionalCompanion.IsGenericParameterOptional(
            new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.Int")), ctx));
        Assert.False(NilCapableOptionalCompanion.IsGenericParameterOptional(
            new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.Array", new NamedTypeSpec("τ_0_0"))), ctx));
        Assert.False(NilCapableOptionalCompanion.IsGenericParameterOptional(
            new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("τ_0_0")), null));
    }

    [Theory]
    [InlineData("TryPeek", true)]       // a Swift method `tryPeek`
    [InlineData("TRYPEEK", true)]       // compared case-insensitively
    [InlineData("TryLoadAsync", true)]  // a Swift method `tryLoad` projects to TryLoadAsync when async
    [InlineData("TryCurrent", true)]    // a property
    [InlineData("TryNested", true)]     // a nested type
    [InlineData("TryGetPeek", false)]
    public void IsNameTaken_ChecksSiblingMethodsPropertiesAndTypes(string companion, bool expected)
    {
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parent = new ClassDecl
        {
            Name = "Slot",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Slot"),
            MangledName = "$s10TestModule4SlotCN",
            Properties = new List<PropertyDecl>
            {
                new()
                {
                    Name = "tryCurrent",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    HasStorage = true,
                    IsStatic = false,
                    Accessors = new List<AccessorDecl>(),
                    ParentDecl = null,
                    ModuleDecl = module,
                },
            },
            Methods = new List<MethodDecl> { Method("tryPeek", module), Method("tryLoad", module, isAsync: true) },
            Types = new List<TypeDecl>
            {
                new StructDecl
                {
                    Name = "TryNested",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Slot.TryNested"),
                    MangledName = "",
                    Properties = new List<PropertyDecl>(),
                    Methods = new List<MethodDecl>(),
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    IsFrozen = false,
                    Conformances = new List<TypeConformance>(),
                    MetadataAccessor = "",
                    ParentDecl = module,
                    ModuleDecl = module,
                },
            },
            Operators = new List<OperatorDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = module,
            ModuleDecl = module,
        };

        Assert.Equal(expected, NilCapableOptionalCompanion.IsNameTaken(parent, companion));
    }

    [Theory]
    [InlineData("current", "TryGetCurrent", true)]        // `current: T?` gets TryGetCurrent: the property keeps it
    [InlineData("current", "TryGetCurrentValue", true)]   // nor may a method take its renamed form's name
    [InlineData("current", "TryGetCurrentValue2", true)]
    [InlineData("current", "TryGetCurrentAsync", false)]  // an async companion's name is not the property's
    [InlineData("current", "TryGetCurrentCount", false)]
    [InlineData("current", "TryCurrent", false)]
    [InlineData("current", "TryGetLatest", false)]
    [InlineData("count", "TryGetCount", false)]           // `count: Int` gets no companion
    [InlineData("current", "TryPeek", true)]              // still everything IsNameTaken reports
    public void IsMethodCompanionNameTaken_YieldsToPropertyCompanions(string property, string companion, bool expected)
    {
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var type = property == "current"
            ? new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("τ_0_0"))
            : new NamedTypeSpec("Swift.Int");
        var parent = new ClassDecl
        {
            Name = "Slot",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Slot"),
            MangledName = "$s10TestModule4SlotCN",
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "Value", new List<GenericParameterConformance>(), new List<GenericParameterConformance>()),
            },
            Properties = new List<PropertyDecl>
            {
                new()
                {
                    Name = property,
                    SwiftTypeSpec = type,
                    HasStorage = true,
                    IsStatic = false,
                    Accessors = new List<AccessorDecl>(),
                    ParentDecl = null,
                    ModuleDecl = module,
                },
            },
            Methods = new List<MethodDecl> { Method("tryPeek", module) },
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = module,
            ModuleDecl = module,
        };

        Assert.Equal(expected, NilCapableOptionalCompanion.IsMethodCompanionNameTaken(parent, companion));
        Assert.False(NilCapableOptionalCompanion.IsNameTaken(parent, "TryGetCurrent"), "the property's own companion is not vetoed");
    }

    [Fact]
    public void ValueParameterName_AvoidsExistingParameters()
    {
        Assert.Equal("value", NilCapableOptionalCompanion.ValueParameterName(new[] { "forceNil" }));
        Assert.Equal("value1", NilCapableOptionalCompanion.ValueParameterName(new[] { "value" }));
        Assert.Equal("value2", NilCapableOptionalCompanion.ValueParameterName(new[] { "value", "value1" }));
    }

    [Theory]
    [InlineData(ReturnStrategy.Direct, "MarshalFromSwiftObjectConsuming<SwiftOptional<T0>>(&result)")]
    [InlineData(ReturnStrategy.IndirectResult, "MarshalFromSwiftObject<SwiftOptional<T0>>(result)")]
    public void OptionalProjection_NilCapableReturnPlan_ReadsTheOptionalAndReportsHasValue(
        ReturnStrategy strategy, string read)
    {
        var projection = new OptionalProjection(new BlittableProjection("T0", isGenericParameter: true));
        Assert.True(projection.IsGenericParameterOptional);

        var plan = projection.GetNilCapableReturnPlan("result", strategy, "value");

        Assert.NotNull(plan);
        Assert.Equal("_swiftOpt.HasValue", plan!.PInvokeExpression);
        var lines = plan.SetupStatements.OfType<MarshalStatement.Line>().Select(l => l.Code).ToList();
        Assert.Contains(lines, l => l.Contains(read) && l.StartsWith("using var _swiftOpt", StringComparison.Ordinal));
        Assert.Contains("value = _swiftOpt.HasValue ? _swiftOpt.Some : default!;", lines);
    }

    [Fact]
    public void OptionalProjection_NilCapableReturnPlan_OnlyForAGenericParameterPayload()
    {
        // `Int?` already projects to a nullable C# value type (it carries nil): no companion.
        var concrete = new OptionalProjection(new BlittableProjection("long"));
        Assert.False(concrete.IsGenericParameterOptional);
        Assert.Null(concrete.GetNilCapableReturnPlan("result", ReturnStrategy.Direct, "value"));
    }

    [Theory]
    [InlineData("TryGetValue", true)]    // `case value(Value)` is read by TryGetValue(out …), which keeps it
    [InlineData("TRYGETVALUE", true)]    // compared case-insensitively
    [InlineData("TryGetFailure", true)]  // every payload case's reader
    [InlineData("SetEmpty", false)]      // no reader for a case without a payload…
    [InlineData("Empty", true)]          // …but its own name is taken
    [InlineData("TryGetEmpty", false)]
    [InlineData("TryGetLatest", false)]
    [InlineData("TryGetValueCase", true)] // the reader takes the case's C# name (`VALUE_CASE` → ValueCase)
    [InlineData("TryGetRetired", false)]  // an unavailable case emits no reader…
    [InlineData("Retired", false)]        // …and no member of its own name
    public void IsNameTaken_YieldsToAnEnumCaseReader(string companion, bool expected)
    {
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parent = new EnumDecl
        {
            Name = "Outcome",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Outcome"),
            MangledName = "$s10TestModule7OutcomeO",
            IsFrozen = false,
            GenericParameters = new List<GenericArgumentDecl> { new("τ_0_0", "Value", new(), new()) },
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Conformances = new List<TypeConformance>(),
            Cases = new List<EnumCaseDecl>(),
            MetadataAccessor = "",
            ParentDecl = module,
            ModuleDecl = module,
        };
        parent.Cases.Add(new EnumCaseDecl
        {
            Name = "value", MangledName = "$sCase1", ParentDecl = parent, ModuleDecl = module,
            AssociatedValues = new List<TypeSpec> { new NamedTypeSpec("τ_0_0") },
        });
        parent.Cases.Add(new EnumCaseDecl
        {
            Name = "failure", MangledName = "$sCase2", ParentDecl = parent, ModuleDecl = module,
            AssociatedValues = new List<TypeSpec> { new NamedTypeSpec("Swift.Int") },
        });
        parent.Cases.Add(new EnumCaseDecl { Name = "empty", MangledName = "$sCase3", ParentDecl = parent, ModuleDecl = module });
        parent.Cases.Add(new EnumCaseDecl
        {
            Name = "VALUE_CASE", MangledName = "$sCase4", ParentDecl = parent, ModuleDecl = module,
            AssociatedValues = new List<TypeSpec> { new NamedTypeSpec("τ_0_0") },
        });
        parent.Cases.Add(new EnumCaseDecl
        {
            Name = "retired", MangledName = "$sCase5", ParentDecl = parent, ModuleDecl = module,
            AssociatedValues = new List<TypeSpec> { new NamedTypeSpec("τ_0_0") },
            Unavailability = "unavailable on iOS",
        });

        Assert.Equal(expected, NilCapableOptionalCompanion.IsNameTaken(parent, companion));
    }
}
