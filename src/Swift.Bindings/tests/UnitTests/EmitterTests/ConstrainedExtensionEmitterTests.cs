// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="ConstrainedExtensionEmitter"/> — the constrained-extension
/// specialization detection and grouping logic.
/// </summary>
public class ConstrainedExtensionEmitterTests
{
    [Fact]
    public void FindConstrainedSpecializations_NoGenericType_ReturnsEmpty()
    {
        var typeDecl = CreateStructDecl("MyStruct", isGeneric: false);
        var result = ConstrainedExtensionEmitter.FindConstrainedSpecializations(typeDecl);
        Assert.Empty(result);
    }

    [Fact]
    public void FindConstrainedSpecializations_SingleSpecPerName_GroupsByConcreteType()
    {
        // Single-specialization same-type-constraint properties are
        // bound to a closed-generic mangled symbol (e.g.,
        // Forecast<MinuteWeather>.Summary), so they must be routed to the
        // closed-generic extension-method emitter even though there is no
        // sibling-name conflict.
        var typeDecl = CreateGenericStructDecl("Wrapper", "T");
        typeDecl.Properties.Add(CreatePropertyWithConstraint("propA", "TestModule.ConcreteA"));
        typeDecl.Properties.Add(CreatePropertyWithConstraint("propB", "TestModule.ConcreteB"));

        var result = ConstrainedExtensionEmitter.FindConstrainedSpecializations(typeDecl);
        Assert.Equal(2, result.Count);

        var concreteA = SwiftTypeName.FromModuleQualifiedName("TestModule.ConcreteA");
        var concreteB = SwiftTypeName.FromModuleQualifiedName("TestModule.ConcreteB");

        Assert.True(result.ContainsKey(concreteA));
        Assert.True(result.ContainsKey(concreteB));
        Assert.Single(result[concreteA]);
        Assert.Equal("propA", result[concreteA][0].Name);
        Assert.Single(result[concreteB]);
        Assert.Equal("propB", result[concreteB][0].Name);
    }

    [Fact]
    public void FindConstrainedSpecializations_NonGenericType_ReturnsEmpty()
    {
        // Non-generic types cannot have same-type-constrained extensions —
        // skip the whole walk regardless of property shape.
        var typeDecl = CreateStructDecl("Concrete", isGeneric: false);
        typeDecl.Properties.Add(CreateUnconstrainedProperty("prop"));

        var result = ConstrainedExtensionEmitter.FindConstrainedSpecializations(typeDecl);
        Assert.Empty(result);
    }

    [Fact]
    public void FindConstrainedSpecializations_TwoSpecializations_GroupsByConcreteType()
    {
        var typeDecl = CreateGenericStructDecl("Wrapper", "T");
        typeDecl.Properties.Add(CreatePropertyWithConstraint("label", "TestModule.Alpha"));
        typeDecl.Properties.Add(CreatePropertyWithConstraint("label", "TestModule.Beta"));

        var result = ConstrainedExtensionEmitter.FindConstrainedSpecializations(typeDecl);
        Assert.Equal(2, result.Count);

        var alphaKey = SwiftTypeName.FromModuleQualifiedName("TestModule.Alpha");
        var betaKey = SwiftTypeName.FromModuleQualifiedName("TestModule.Beta");

        Assert.True(result.ContainsKey(alphaKey), "Should contain Alpha specialization");
        Assert.True(result.ContainsKey(betaKey), "Should contain Beta specialization");
        Assert.Single(result[alphaKey]);
        Assert.Single(result[betaKey]);
    }

    [Fact]
    public void FindConstrainedSpecializations_MixedConstrainedAndUnconstrained_ReturnsEmpty()
    {
        var typeDecl = CreateGenericStructDecl("Wrapper", "T");
        typeDecl.Properties.Add(CreatePropertyWithConstraint("label", "TestModule.Alpha"));
        typeDecl.Properties.Add(CreateUnconstrainedProperty("label")); // no constraint

        var result = ConstrainedExtensionEmitter.FindConstrainedSpecializations(typeDecl);
        Assert.Empty(result); // not all siblings are constrained → skip all
    }

    [Fact]
    public void ExtractSameTypeConstraint_PropertyWithConcreteConstraint_ReturnsTarget()
    {
        var property = CreatePropertyWithConstraint("prop", "TestModule.ConcreteType");
        var result = ConstrainedExtensionEmitter.ExtractSameTypeConstraint(property);

        Assert.NotNull(result);
        Assert.Equal("TestModule", result!.Module);
        Assert.Equal("ConcreteType", result.Name);
    }

    // When the sugared generic signature is unavailable the parser falls back to the raw ABI
    // spelling, where a dependent-member pin reads as a placeholder-rooted path. It is dotted,
    // so it parses into a plausible-looking name whose "module" is really a generic parameter.
    // Nothing concrete was ever substituted, so it cannot close the parent: rendering it spells
    // Parent<τ_0_0.Bridge.T> into Swift and into the @_cdecl symbol, which cannot compile.
    [Theory]
    [InlineData("τ_0_0.Bridge.T")]
    [InlineData("τ_0_0.Element")]
    [InlineData("τ_1_0.Wrapped")]
    public void ExtractSameTypeConstraint_PlaceholderRootedPin_ReturnsNull(string pin)
    {
        var property = CreatePropertyWithConstraint("prop", pin);
        Assert.Null(ConstrainedExtensionEmitter.ExtractSameTypeConstraint(property));
    }

    // The root segment is what disqualifies a pin. A type genuinely named T in type position is
    // a real, specializable target — rejecting it would drop bindable constrained members.
    [Theory]
    [InlineData("TestModule.T")]
    [InlineData("TestModule.Outer.T")]
    public void ExtractSameTypeConstraint_ConcretePinWithShortLeafName_ReturnsTarget(string pin)
    {
        var property = CreatePropertyWithConstraint("prop", pin);
        var result = ConstrainedExtensionEmitter.ExtractSameTypeConstraint(property);

        Assert.NotNull(result);
        Assert.Equal("TestModule", result!.Module);
        Assert.Equal("T", result.Name);
    }

    [Fact]
    public void ExtractSameTypeConstraint_PropertyWithProtocolConstraint_ReturnsNull()
    {
        var property = CreatePropertyWithProtocolConstraint("prop", "TestModule.SomeProtocol");
        var result = ConstrainedExtensionEmitter.ExtractSameTypeConstraint(property);
        Assert.Null(result); // Protocol constraints are not same-type
    }

    [Fact]
    public void ExtractSameTypeConstraint_PropertyWithNoConstraint_ReturnsNull()
    {
        var property = CreateUnconstrainedProperty("prop");
        var result = ConstrainedExtensionEmitter.ExtractSameTypeConstraint(property);
        Assert.Null(result);
    }

    // ==================== Pins on a multi-parameter parent ====================
    //
    // The closed parent is spelled Parent<Concrete>, which names an instantiation only when the
    // pinned parameter is the member's sole generic parameter. On `struct Span<Lo, Hi>` both a
    // partial pin (`where Lo: Fine, Hi == Era`) and a full pin (`where Lo == Year, Hi == Era`)
    // would render Span<Era> — "specialized with too few type parameters" in the wrapper.

    [Fact]
    public void ExtractSameTypeConstraint_PinWithSecondParentParameterOpen_ReturnsNull()
    {
        var property = CreatePropertyWithConstraint("eras", "TestModule.Era");
        var getter = property.Accessors.OfType<GetAccessorDecl>().Single().Method;
        getter.GenericParameters.Insert(0, new GenericArgumentDecl("τ_0_0", "Lo",
            new List<GenericParameterConformance>
            {
                new(new[] { "τ_0_0" }, SwiftTypeName.FromModuleQualifiedName("TestModule.Fine"), ConformanceKind.Protocol)
            }, new()));
        getter.GenericParameters[1] = RepinAs(getter.GenericParameters[1], "τ_0_1", "Hi");

        Assert.Null(ConstrainedExtensionEmitter.ExtractSameTypeConstraint(property));
        Assert.True(ConstrainedExtensionEmitter.HasUnclosableDirectParentPin(property));
        Assert.True(ConstrainedExtensionEmitter.HasParentExtensionSameTypeConstraint(property));
    }

    [Fact]
    public void ExtractSameTypeConstraint_EveryParentParameterPinned_ReturnsNull()
    {
        var property = CreatePropertyWithConstraint("yearsPerEra", "TestModule.Year");
        var getter = property.Accessors.OfType<GetAccessorDecl>().Single().Method;
        getter.GenericParameters.Add(new GenericArgumentDecl("τ_0_1", "Hi",
            new List<GenericParameterConformance>
            {
                new(new[] { "τ_0_1" }, SwiftTypeName.FromModuleQualifiedName("TestModule.Era"), ConformanceKind.ConcreteType)
            }, new()));

        Assert.Null(ConstrainedExtensionEmitter.ExtractSameTypeConstraint(property));
        Assert.True(ConstrainedExtensionEmitter.HasUnclosableDirectParentPin(property));
    }

    [Fact]
    public void HasUnclosableDirectParentPin_SingleParameterPin_ReturnsFalse()
    {
        // The closable shape is routed to ConstrainedExtensionEmitter, not skipped.
        var property = CreatePropertyWithConstraint("doubled", "TestModule.Era");
        Assert.False(ConstrainedExtensionEmitter.HasUnclosableDirectParentPin(property));
    }

    [Fact]
    public void FindConstrainedSpecializations_MultiParameterParentPins_AreNotGrouped()
    {
        var typeDecl = CreateGenericStructDecl("Span", "Lo");
        typeDecl.GenericParameters.Add(new GenericArgumentDecl("τ_0_1", "Hi", new(), new()));
        var property = CreatePropertyWithConstraint("yearsPerEra", "TestModule.Year");
        property.Accessors.OfType<GetAccessorDecl>().Single().Method.GenericParameters.Add(
            new GenericArgumentDecl("τ_0_1", "Hi",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_1" }, SwiftTypeName.FromModuleQualifiedName("TestModule.Era"), ConformanceKind.ConcreteType)
                }, new()));
        typeDecl.Properties.Add(property);

        Assert.Empty(ConstrainedExtensionEmitter.FindConstrainedSpecializations(typeDecl));
    }

    private static GenericArgumentDecl RepinAs(GenericArgumentDecl source, string typeName, string sugaredName) =>
        source with
        {
            TypeName = typeName,
            SugaredTypeName = sugaredName,
            GenericConformances = source.GenericConformances
                .Select(c => new GenericParameterConformance(new[] { typeName }, c.ConformanceTarget, c.Kind))
                .ToList(),
        };

    // ==================== Dependent-member same-type constraint detection ====================
    //
    // Bug A from AppIntents 0.12.0: `extension IntentParameter where Value.ValueType == X`
    // properties land in `GenericArgumentDecl.AssosiatedTypeConformances` (note typo) rather
    // than `GenericConformances`. `ExtractSameTypeConstraint` intentionally only inspects
    // the direct-constraint list (it needs a concrete parent generic arg to re-emit a
    // closed extension), so a separate predicate is needed to gate the open-generic
    // emission. Without it, the open-generic protocol-group emission produces unsatisfiable
    // `_SBW_PG_*` conformances like
    //   extension AppIntents.IntentParameter: _SBW_PG_82163CB5 {}
    // for properties only available when `Value.ValueType == Bool`.

    [Fact]
    public void HasParentExtensionSameTypeConstraint_DirectSameTypeConstraint_ReturnsTrue()
    {
        // `where T == Concrete` shape — already handled by ExtractSameTypeConstraint
        // for the closed-extension re-emit path; the predicate must also return true
        // so the suppression-at-open-generic path stays consistent (this property is
        // not in the protocol-group-conformance surface).
        var property = CreatePropertyWithConstraint("prop", "TestModule.ConcreteA");
        Assert.True(ConstrainedExtensionEmitter.HasParentExtensionSameTypeConstraint(property));
    }

    [Fact]
    public void HasParentExtensionSameTypeConstraint_DependentMemberSameTypeConstraint_ReturnsTrue()
    {
        // `where Value.ValueType == Concrete` shape — the property is unsatisfiable
        // at the open-generic level. The closed-extension emitter cannot re-surface
        // this (no single concrete parent generic argument to bind to), so it's
        // dropped from emission entirely; the predicate must still return true so
        // the open-generic path knows to skip it.
        var property = CreatePropertyWithAssociatedTypeConstraint(
            "currencyCodes", "TestModule.IntentCurrencyAmount");
        Assert.True(ConstrainedExtensionEmitter.HasParentExtensionSameTypeConstraint(property));
    }

    [Fact]
    public void HasParentExtensionSameTypeConstraint_ProtocolConstraint_ReturnsFalse()
    {
        // `where T: Hashable` — protocol constraints are filtered/lifted by separate
        // emitter machinery; they don't make the property unsatisfiable in the way
        // same-type constraints do.
        var property = CreatePropertyWithProtocolConstraint("prop", "TestModule.SomeProtocol");
        Assert.False(ConstrainedExtensionEmitter.HasParentExtensionSameTypeConstraint(property));
    }

    [Fact]
    public void HasParentExtensionSameTypeConstraint_UnconstrainedProperty_ReturnsFalse()
    {
        var property = CreateUnconstrainedProperty("prop");
        Assert.False(ConstrainedExtensionEmitter.HasParentExtensionSameTypeConstraint(property));
    }

    /// <summary>
    /// Builds a property whose getter's generic parameter carries a dependent-member
    /// same-type constraint (e.g. <c>where Value.ValueType == X</c>) — the constraint
    /// lands in <see cref="GenericArgumentDecl.AssosiatedTypeConformances"/> with a
    /// multi-segment <c>Path</c>.
    /// </summary>
    private static PropertyDecl CreatePropertyWithAssociatedTypeConstraint(string name, string concreteType)
    {
        // Path length > 1 marks this as a dependent-member constraint
        // (`Value.ValueType` rather than just `Value`).
        var conformance = new GenericParameterConformance(
            new[] { "τ_0_0", "ValueType" },
            SwiftTypeName.FromModuleQualifiedName(concreteType),
            ConformanceKind.ConcreteType);

        var getterMethod = new MethodDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            MangledName = $"$s10TestModule7WrapperV{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "Value",
                    new List<GenericParameterConformance>(),
                    new List<GenericParameterConformance> { conformance })
            },
            CSSignature = new List<ArgumentDecl>(),
            AvailabilityAnnotations = null
        };

        return new PropertyDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
            HasStorage = false,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            AvailabilityAnnotations = null
        };
    }

    [Fact]
    public void RenderClosedCSharpParent_SpellsEachLevelByItsEmittedName()
    {
        // `Host.Entry` was renamed to `EntryInfo` (a `Host.entry` property collides with it), and
        // `Box<T>` nests inside it: the receiver must reach Box through the renamed class.
        var host = CreateStructDecl("Host", isGeneric: false);
        var entry = CreateStructDecl("Entry", isGeneric: false) with
        {
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Host.Entry"),
            ParentDecl = host,
        };
        var box = CreateGenericStructDecl("Box", "T") with
        {
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Host.Entry.Box"),
            ParentDecl = entry,
        };
        var db = BuildEmissionTypeDatabase(new[]
        {
            (entry.SwiftTypeName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Host.EntryInfo"),
                SwiftTypeName = entry.SwiftTypeName,
                MetadataAccessor = "",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
            }),
        });

        Assert.Equal("Host.EntryInfo.Box<ConcreteA>", ConstrainedExtensionEmitter.RenderClosedCSharpParent(box, "ConcreteA", db));
    }

    // ==================== Helpers ====================

    private static StructDecl CreateStructDecl(string name, bool isGeneric)
    {
        return new StructDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = "",
            IsFrozen = true,
            GenericParameters = isGeneric
                ? new List<GenericArgumentDecl> { new("τ_0_0", "T", new(), new()) }
                : new List<GenericArgumentDecl>(),
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Conformances = new List<TypeConformance>(),
            MetadataAccessor = "",
            AvailabilityAnnotations = null
        };
    }

    private static StructDecl CreateGenericStructDecl(string name, string genericParamName)
    {
        return new StructDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = "",
            IsFrozen = true,
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", genericParamName, new(), new())
            },
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Conformances = new List<TypeConformance>(),
            MetadataAccessor = "",
            AvailabilityAnnotations = null
        };
    }

    private static PropertyDecl CreatePropertyWithConstraint(string name, string concreteType)
    {
        var conformance = new GenericParameterConformance(
            new[] { "τ_0_0" },
            SwiftTypeName.FromModuleQualifiedName(concreteType),
            ConformanceKind.ConcreteType);

        var getterMethod = new MethodDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            MangledName = $"$s10TestModule7WrapperV{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "T", new List<GenericParameterConformance> { conformance }, new())
            },
            CSSignature = new List<ArgumentDecl>(),
            AvailabilityAnnotations = null
        };

        return new PropertyDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
            HasStorage = false,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            AvailabilityAnnotations = null
        };
    }

    private static PropertyDecl CreatePropertyWithProtocolConstraint(string name, string protocolType)
    {
        var conformance = new GenericParameterConformance(
            new[] { "τ_0_0" },
            SwiftTypeName.FromModuleQualifiedName(protocolType),
            ConformanceKind.Protocol);

        var getterMethod = new MethodDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            MangledName = $"$s10TestModule7WrapperV{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "T", new List<GenericParameterConformance> { conformance }, new())
            },
            CSSignature = new List<ArgumentDecl>(),
            AvailabilityAnnotations = null
        };

        return new PropertyDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
            HasStorage = false,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            AvailabilityAnnotations = null
        };
    }

    private static PropertyDecl CreateUnconstrainedProperty(string name)
    {
        var getterMethod = new MethodDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            MangledName = $"$s10TestModule7WrapperV{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "T", new(), new()) // no constraints
            },
            CSSignature = new List<ArgumentDecl>(),
            AvailabilityAnnotations = null
        };

        return new PropertyDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
            HasStorage = false,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            AvailabilityAnnotations = null
        };
    }

    // ==================== Emission tests for new return-shape coverage ====================
    //
    // Multi-specialization generic property accessor coverage:
    //   1. EnumHandler now invokes ConstrainedExtensionEmitter, so a generic enum's
    //      `where T == Concrete` extension properties can re-surface as closed-generic
    //      extension methods. (Tested separately by validating StoreKit2's
    //      VerificationResult<SignedType>.jwsRepresentation surfaces; see
    //      EnumHandler.cs comment.)
    //   2. CEReturnShape adds NonFrozenStruct so generic-enum-extension properties
    //      whose return type is a resilient Swift struct (or class) re-surface with
    //      the SwiftIndirectResult shape.
    //
    // The two emission tests below exercise the End-to-end emission for both shapes.

    [Fact]
    public void EmitConstrainedExtensions_GenericEnum_StringProperty_EmitsExtensionMethodAndUtf8Slice()
    {
        // Reproduces StoreKit2's VerificationResult<SignedType>.jwsRepresentation
        // shape: a generic enum with a `where T == Concrete` String property.
        var (csOutput, swiftOutput) = EmitForGenericEnumWithProperty(
            propertyName: "jwsRepresentation",
            returnTypeName: "Swift.String");

        // C# extension class wraps a closed-generic extension method bound to the
        // SBW_CEGet_* @_cdecl symbol. Utf8Slice marshalling reads the result.
        Assert.Contains("public static partial class TestModule_DWrapper_TestModule_DConcreteAExtensions", csOutput);
        Assert.Contains("public static string GetJwsRepresentation(this Wrapper<TestModule.ConcreteA> self)", csOutput);
        Assert.Contains("SBW_CEGet_TestModule_DWrapper_TestModule_DConcreteA_jwsRepresentation_instance", csOutput);
        Assert.Contains("SwiftMarshal.ReadUtf8Slice(resultPtr)", csOutput);
        Assert.Contains("(IntPtr resultPtr, IntPtr _self)", csOutput);
        // Finding 56c: the 2-word (SBW_Utf8Slice) scratch buffer is stackalloc'd, not heap-allocated.
        // ReadUtf8Slice copies the bytes out before return, so no per-call NativeMemory.Alloc/Free.
        Assert.Contains("stackalloc byte[nint.Size * 2]", csOutput);
        Assert.DoesNotContain("NativeMemory.Alloc", csOutput);
        Assert.DoesNotContain("NativeMemory.Free", csOutput);

        // Swift wrapper hands back via Utf8Slice; @_cdecl + indirect-buffer shape.
        Assert.Contains("@_cdecl(\"SBW_CEGet_TestModule_DWrapper_TestModule_DConcreteA_jwsRepresentation_instance\")", swiftOutput);
        Assert.Contains("_ resultPtr: Swift.UnsafeMutableRawPointer", swiftOutput);
        Assert.Contains("_ self_: Swift.UnsafeRawPointer", swiftOutput);
        Assert.Contains("obj.jwsRepresentation", swiftOutput);
    }

    [Fact]
    public void EmitConstrainedExtensions_GenericEnum_NonFrozenStructProperty_UsesIndirectResult()
    {
        // Reproduces StoreKit2's VerificationResult<SignedType>.signature shape:
        // generic enum with a `where T == Concrete` non-frozen-struct (or
        // resilient-class) return type.
        var (csOutput, swiftOutput) = EmitForGenericEnumWithProperty(
            propertyName: "signature",
            returnTypeName: "TestModule.SigBlob",
            extraTypes: new[]
            {
                (
                    SwiftTypeName.FromModuleQualifiedName("TestModule.SigBlob"),
                    new TypeRecord
                    {
                        CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "SigBlob"),
                        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.SigBlob"),
                        MetadataAccessor = "$s10TestModule7SigBlobVMa",
                        Flags = TypeRecordFlags.RequiresMemoryManagement,
                        Kind = TypeRecordKind.Struct,
                    }
                )
            });

        // C# extension method allocates a VWT-sized buffer and passes its address as the
        // @_cdecl wrapper's ordinary first argument (the resilient-struct return shape). The
        // P/Invoke is C-convention, so it must not carry SwiftIndirectResult.
        Assert.Contains("public static TestModule.SigBlob GetSignature(this Wrapper<TestModule.ConcreteA> self)", csOutput);
        Assert.Contains("SwiftObjectHelper<TestModule.SigBlob>.GetTypeMetadata()", csOutput);
        Assert.Contains("var resultPtr = (IntPtr)buffer;", csOutput);
        Assert.Contains("SwiftMarshal.MarshalFromSwift<TestModule.SigBlob>(buffer)", csOutput);
        Assert.Contains("(IntPtr resultPtr, IntPtr _self)", csOutput);
        Assert.DoesNotContain("SwiftIndirectResult", csOutput);

        // Swift wrapper writes the value into the caller-provided buffer via
        // initializeMemory(as:repeating:count:) — the resilient-struct shape.
        Assert.Contains("@_cdecl(\"SBW_CEGet_TestModule_DWrapper_TestModule_DConcreteA_signature_instance\")", swiftOutput);
        Assert.Contains("_ resultPtr: Swift.UnsafeMutableRawPointer", swiftOutput);
        // Module-qualified Swift type spec — `.initializeMemory(as:)`
        // needs the source module prefix because the wrapper file may
        // not import the type's defining module (e.g. CryptoKit's
        // `P256.Signing.ECDSASignature` only resolves as
        // `CryptoKit.P256.Signing.ECDSASignature` from a wrapper that
        // doesn't import CryptoKit).
        Assert.Contains("resultPtr.initializeMemory(as: TestModule.SigBlob.self, repeating: result, count: 1)", swiftOutput);
    }

    [Fact]
    public void EmitConstrainedExtensions_GenericEnum_FoundationDateProperty_UsesTheEpochWithoutTheAppleSupplement()
    {
        // StoreKit2 VerificationResult<SignedType>.signedDate shape: extension property
        // returning Foundation.Date (frozen value-type with timeIntervalSinceReferenceDate
        // ABI). Should emit a System.DateTimeOffset return + epoch arithmetic, with the
        // P/Invoke signature returning Double directly (no indirect-result buffer).
        AppleSupplementReferences.Reset();
        try
        {
            var (csOutput, swiftOutput) = EmitForGenericEnumWithProperty(
                propertyName: "signedDate",
                returnTypeName: "Foundation.Date");

            Assert.Contains("public static System.DateTimeOffset GetSignedDate(this Wrapper<TestModule.ConcreteA> self)", csOutput);
            // P/Invoke takes only _self and returns double — Date is NOT routed through indirect-result.
            Assert.Contains("partial double SBW_CEGet_TestModule_DWrapper_TestModule_DConcreteA_signedDate_instance(IntPtr _self)", csOutput);
            Assert.DoesNotContain("IntPtr resultPtr, IntPtr _self", csOutput.Replace("\r", "")); // sanity: not the indirect shape
            // Epoch arithmetic mirrors DateProjection.GetReturnPlan(Direct).
            Assert.Contains("AddSeconds(seconds)", csOutput);
            Assert.Contains("new System.DateTimeOffset(2001, 1, 1, 0, 0, 0, System.TimeSpan.Zero)", csOutput);

            // Swift wrapper returns Double directly via timeIntervalSinceReferenceDate.
            Assert.Contains("@_cdecl(\"SBW_CEGet_TestModule_DWrapper_TestModule_DConcreteA_signedDate_instance\")", swiftOutput);
            Assert.Contains("-> Swift.Double", swiftOutput);
            Assert.Contains("return obj.signedDate.timeIntervalSinceReferenceDate", swiftOutput);

            // Date marshals as a Double and constructs the managed epoch directly.
            Assert.DoesNotContain("Foundation.Date", AppleSupplementReferences.Current);
        }
        finally
        {
            AppleSupplementReferences.Reset();
        }
    }

    [Fact]
    public void EmitConstrainedExtensions_GenericEnum_FoundationUUIDProperty_UsesGuidWithoutTheAppleSupplement()
    {
        // StoreKit2 VerificationResult<SignedType>.deviceVerificationNonce shape:
        // extension property returning Foundation.UUID (frozen 16-byte tuple) — emit a
        // System.Guid return via indirect-result buffer + memcpy.
        AppleSupplementReferences.Reset();
        try
        {
            var (csOutput, swiftOutput) = EmitForGenericEnumWithProperty(
                propertyName: "deviceVerificationNonce",
                returnTypeName: "Foundation.UUID");

            Assert.Contains("public static System.Guid GetDeviceVerificationNonce(this Wrapper<TestModule.ConcreteA> self)", csOutput);
            Assert.Contains("(IntPtr resultPtr, IntPtr _self)", csOutput);
            Assert.DoesNotContain("SwiftIndirectResult", csOutput);
            // Finding 56c: the fixed 16-byte scratch buffer is stackalloc'd, not heap-allocated.
            // The Guid value is copied out (*(System.Guid*)buffer) before the frame exits, so the
            // former NativeMemory.Alloc(16)/Free pair (which only reclaimed the container) is gone
            // entirely — the stack reclaims the buffer identically, including the exceptional path.
            Assert.Contains("stackalloc byte[16]", csOutput);
            Assert.Contains("*(System.Guid*)buffer", csOutput);
            Assert.DoesNotContain("NativeMemory.Alloc", csOutput);
            Assert.DoesNotContain("NativeMemory.Free", csOutput);

            // Swift wrapper writes the UUID into the caller buffer.
            Assert.Contains("@_cdecl(\"SBW_CEGet_TestModule_DWrapper_TestModule_DConcreteA_deviceVerificationNonce_instance\")", swiftOutput);
            Assert.Contains("_ resultPtr: Swift.UnsafeMutableRawPointer", swiftOutput);
            Assert.Contains("resultPtr.initializeMemory(as: Foundation.UUID.self, repeating: result, count: 1)", swiftOutput);

            // UUID is read directly as managed Guid.
            Assert.DoesNotContain("Foundation.UUID", AppleSupplementReferences.Current);
        }
        finally
        {
            AppleSupplementReferences.Reset();
        }
    }

    [Fact]
    public void EmitConstrainedExtensions_GenericEnum_FoundationDataProperty_CopiesBytesAndRecordsTheAppleSupplement()
    {
        // StoreKit2 VerificationResult<SignedType>.headerData shape: extension property
        // returning Foundation.Data — emit a byte[] return via indirect-result buffer +
        // (*(Swift.Foundation.Data*)buffer).ToByteArray() + free in finally.
        AppleSupplementReferences.Reset();
        try
        {
            var (csOutput, swiftOutput) = EmitForGenericEnumWithProperty(
                propertyName: "headerData",
                returnTypeName: "Foundation.Data");

            Assert.Contains("public static byte[] GetHeaderData(this Wrapper<TestModule.ConcreteA> self)", csOutput);
            Assert.Contains("(IntPtr resultPtr, IntPtr _self)", csOutput);
            Assert.DoesNotContain("SwiftIndirectResult", csOutput);
            // Finding 56c: the 16-byte scratch buffer is stackalloc'd; ToByteArray() copies the
            // underlying bytes out before return, so the per-call heap alloc/free is removed.
            Assert.Contains("stackalloc byte[16]", csOutput);
            Assert.Contains("(*(Swift.Foundation.Data*)(void*)buffer).ToByteArray()", csOutput);
            Assert.DoesNotContain("NativeMemory.Alloc", csOutput);
            Assert.DoesNotContain("NativeMemory.Free", csOutput);

            // Swift wrapper writes the Data into the caller buffer (it's a 16-byte struct).
            Assert.Contains("@_cdecl(\"SBW_CEGet_TestModule_DWrapper_TestModule_DConcreteA_headerData_instance\")", swiftOutput);
            Assert.Contains("resultPtr.initializeMemory(as: Foundation.Data.self, repeating: result, count: 1)", swiftOutput);

            // The getter casts through Swift.Foundation.Data from the supplement.
            Assert.Contains("Foundation.Data", AppleSupplementReferences.Current);
        }
        finally
        {
            AppleSupplementReferences.Reset();
        }
    }

    [Fact]
    public void EmitConstrainedExtensions_GenericEnum_StaticConstrainedProperty_EmitsStaticPropertyWithoutReceiver()
    {
        // A constrained `static var` has no receiver: the Swift wrapper reads it through the
        // closed specialization and the C# side is a static property taking no self handle.
        var (csOutput, swiftOutput) = EmitStaticRankFor("TestModule.ConcreteA");

        Assert.DoesNotContain("constrained static property emission not yet supported", csOutput);
        Assert.Contains("public static int Rank", csOutput);
        Assert.DoesNotContain("this Wrapper<", csOutput);
        Assert.Matches(@"int SBW_CEGet_TestModule_DWrapper_TestModule_DConcreteA_rank_static\(\)", csOutput);
        Assert.Contains("TestModule.Wrapper<TestModule.ConcreteA>.rank", swiftOutput);
        Assert.DoesNotContain("self_", swiftOutput);
    }

    [Fact]
    public void EmitConstrainedExtensions_PrimitivePin_StaticPropertyStillEmits()
    {
        // `extension Wrapper where T == Int32 { static var rank }`: a primitive concrete has no
        // `this Wrapper<int> self` receiver, but a static member never spells one, so dropping
        // the whole specialization silently lost the member.
        var (csOutput, swiftOutput) = EmitStaticRankFor("Swift.Int32");

        Assert.Contains("public static int Rank", csOutput);
        Assert.Contains("TestModule.Wrapper<Swift.Int32>.rank", swiftOutput);
    }

    /// <summary>
    /// An unconstrained parent (<c>enum Wrapper&lt;T&gt;</c>) has no C# <c>where</c> clause, so
    /// <c>Wrapper&lt;int&gt;</c> is a valid receiver and a primitive pin's instance members bind on it.
    /// </summary>
    [Fact]
    public void EmitConstrainedExtensions_PrimitivePin_UnconstrainedParent_InstanceMembersBindOnTheClosedType()
    {
        var tdb = BuildEmissionTypeDatabase(extraTypes: null);
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.Properties.Add(CreatePropertyWithConstraint(
            "rank", "Swift.Int32", returnTypeSpec: new NamedTypeSpec("Swift.Int32")));
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "ping", "Swift.Int32", TupleTypeSpec.Empty, isStatic: false));
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "total", "Swift.Int32", new NamedTypeSpec("Swift.Int"), isStatic: false));

        var (csOutput, swiftOutput) = Emit(enumDecl, tdb);

        Assert.Contains("public static int GetRank(this Wrapper<int> self)", csOutput);
        Assert.Contains("public static void Ping(this Wrapper<int> self)", csOutput);
        Assert.Contains("SBW_CEGet_", swiftOutput);
        Assert.Contains("obj.ping()", swiftOutput);
        Assert.DoesNotContain("// Unsupported:", csOutput);
        // Bound for the first time, so under the shared name only: no earlier spelling to keep.
        Assert.Contains("public static nint GetTotal(this Wrapper<int> self)", csOutput);
        Assert.DoesNotContain("Obsolete", csOutput);
    }

    /// <summary>
    /// A parent whose C# parameter keeps a constraint (here the <c>ISwiftObject</c> seed an
    /// unresolved protocol conformance leaves) cannot be closed over <c>int</c>: the instance members
    /// are withheld, and the static, which never spells the closed type, still binds. Their marker
    /// and report row come from the open-generic validators
    /// (<see cref="Validators_ReportAWithheldPinnedInstanceMemberAsUnsatisfied"/>), so the
    /// extension class writes no second marker.
    /// </summary>
    [Fact]
    public void EmitConstrainedExtensions_PrimitivePin_ConstrainedParent_WithholdsInstanceMembers()
    {
        var tdb = BuildEmissionTypeDatabase(extraTypes: null);
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.GenericParameters[0] = new GenericArgumentDecl("τ_0_0", "T",
            new List<GenericParameterConformance>
            {
                new(new[] { "τ_0_0" }, SwiftTypeName.FromModuleQualifiedName("OtherModule.Labeled"), ConformanceKind.Protocol),
            },
            new());
        Assert.NotEqual("", GenericTypeEmitter.GetWhereClause(enumDecl, tdb));
        enumDecl.Properties.Add(CreatePropertyWithConstraint(
            "rank", "Swift.Int32", returnTypeSpec: new NamedTypeSpec("Swift.Int32")));
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "ping", "Swift.Int32", TupleTypeSpec.Empty, isStatic: false));
        enumDecl.Properties.Add(CreateStaticPropertyWithConstraint(
            "unit", "Swift.Int32", new NamedTypeSpec("Swift.Int32")));

        var (csOutput, swiftOutput) = Emit(enumDecl, tdb);

        Assert.DoesNotContain("this Wrapper<", csOutput);
        Assert.DoesNotContain("// Unsupported:", csOutput);
        Assert.Contains("public static int Unit", csOutput);
        Assert.DoesNotContain("obj.ping()", swiftOutput);
    }

    /// <summary>
    /// The rows the report keeps for a withheld pinned member come from the open-generic
    /// validators, which run first: they must name the withholding, not claim the member was
    /// re-surfaced as an extension method. On an unconstrained parent the same members still route.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void Validators_ReportAWithheldPinnedInstanceMemberAsUnsatisfied(bool constrainedParent, bool multiSpecialization)
    {
        var tdb = BuildEmissionTypeDatabase(extraTypes: null);
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        if (constrainedParent)
        {
            enumDecl.GenericParameters[0] = new GenericArgumentDecl("τ_0_0", "T",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" }, SwiftTypeName.FromModuleQualifiedName("OtherModule.Labeled"), ConformanceKind.Protocol),
                },
                new());
        }
        var property = CreatePropertyWithConstraint(
            "rank", "Swift.Int32", returnTypeSpec: new NamedTypeSpec("Swift.Int32"));
        var method = CreateMethodWithConcreteConstraint(
            "ping", "Swift.Int32", TupleTypeSpec.Empty, isStatic: false);
        property.ParentDecl = enumDecl;
        method.ParentDecl = enumDecl;
        enumDecl.Properties.Add(property);
        enumDecl.Methods.Add(method);
        if (multiSpecialization)
        {
            // The same property pinned to a second type the parent's constraint does not refuse.
            var sibling = CreatePropertyWithConstraint(
                "rank", "TestModule.ConcreteA", returnTypeSpec: new NamedTypeSpec("Swift.Int32"));
            sibling.ParentDecl = enumDecl;
            enumDecl.Properties.Add(sibling);
            var siblingReason = MemberEmissionValidator.CanEmitProperty(sibling, tdb, out var siblingDetails, out _);
            Assert.NotEqual(SkipReason.UnsatisfiedGenericConstraint, siblingReason);
            Assert.Contains("each specialization is emitted", siblingDetails);
        }

        var propertyReason = MemberEmissionValidator.CanEmitProperty(property, tdb, out var propertyDetails, out _);
        var methodResult = new MemberValidationPipeline(tdb).ValidateMethodEmission(method, null);

        if (constrainedParent)
        {
            Assert.Equal(SkipReason.UnsatisfiedGenericConstraint, propertyReason);
            Assert.Contains("is withheld on Wrapper<Int32>: int does not satisfy", propertyDetails);
            Assert.Equal(SkipReason.UnsatisfiedGenericConstraint, methodResult.Reason);
            Assert.Contains("is withheld on Wrapper<Int32>: int does not satisfy", methodResult.Details);
            Assert.False(methodResult.IsRoutedElsewhere);
        }
        else
        {
            Assert.NotEqual(SkipReason.UnsatisfiedGenericConstraint, propertyReason);
            Assert.Contains(multiSpecialization ? "each specialization is emitted" : "emitted as a closed-generic extension method", propertyDetails);
            Assert.True(methodResult.IsRoutedElsewhere);
        }
    }

    [Fact]
    public void ParentAcceptsUnconstrainedArgument_ReadsTheParentsWhereClause()
    {
        var tdb = BuildEmissionTypeDatabase(extraTypes: null);
        var open = CreateGenericEnumDecl("Wrapper", "T");
        var constrained = CreateGenericEnumDecl("Wrapper", "T");
        constrained.GenericParameters[0] = new GenericArgumentDecl("τ_0_0", "T",
            new List<GenericParameterConformance>
            {
                new(new[] { "τ_0_0" }, SwiftTypeName.FromModuleQualifiedName("OtherModule.Labeled"), ConformanceKind.Protocol),
            },
            new());

        Assert.True(ConstrainedExtensionEmitter.ParentAcceptsUnconstrainedArgument(open, tdb));
        Assert.False(ConstrainedExtensionEmitter.ParentAcceptsUnconstrainedArgument(constrained, tdb));
    }

    private static (string csOutput, string swiftOutput) EmitStaticRankFor(string concreteType)
    {
        var tdb = BuildEmissionTypeDatabase(extraTypes: null);
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.Properties.Add(CreateStaticPropertyWithConstraint(
            "rank", concreteType, new NamedTypeSpec("Swift.Int32")));
        return Emit(enumDecl, tdb);
    }

    private static (string csOutput, string swiftOutput) Emit(TypeDecl typeDecl, TypeDatabase tdb)
    {
        var csSw = new StringWriter();
        var swiftSw = new StringWriter();
        ConstrainedExtensionEmitter.EmitConstrainedExtensions(
            new CSharpWriter(csSw), new SwiftWriter(swiftSw), typeDecl, tdb, new ModuleEmissionContext(),
            NullLogger<ConstrainedExtensionEmitterTests>.Instance);
        return (csSw.ToString(), swiftSw.ToString());
    }

    private static PropertyDecl CreateStaticPropertyWithConstraint(string name, string concreteType, TypeSpec returnTypeSpec)
    {
        var conformance = new GenericParameterConformance(
            new[] { "τ_0_0" },
            SwiftTypeName.FromModuleQualifiedName(concreteType),
            ConformanceKind.ConcreteType);

        var getterMethod = new MethodDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            MangledName = $"$s10TestModule7WrapperV{name}Z",
            MethodType = MethodType.Static,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "T", new List<GenericParameterConformance> { conformance }, new())
            },
            CSSignature = new List<ArgumentDecl>(),
            AvailabilityAnnotations = null
        };

        return new PropertyDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeSpec = returnTypeSpec,
            HasStorage = false,
            IsStatic = true,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            AvailabilityAnnotations = null
        };
    }

    /// <summary>
    /// Emission harness: builds a generic enum (`Wrapper&lt;T&gt;`) with a single
    /// `where T == TestModule.ConcreteA` extension property, runs
    /// <see cref="ConstrainedExtensionEmitter.EmitConstrainedExtensions"/>, and
    /// returns the C# + Swift output for the test to assert against.
    /// </summary>
    /// <summary>
    /// A member of a same-type-constrained extension (<c>extension Wrapper where T == ConcreteA</c>) is
    /// its own recovery unit: its C# extension method, its deferred P/Invoke and its Swift wrapper are
    /// that member's fragments, so a swiftc error in one is withdrawn with the member instead of being
    /// charged to the generic type's whole surface. Withdrawing it leaves its sibling in place.
    /// </summary>
    [Fact]
    public void EmitConstrainedExtensions_Member_IsItsOwnRecoveryUnit_AndWithdrawsAlone()
    {
        var tdb = BuildEmissionTypeDatabase(extraTypes: null);
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        var signature = CreatePropertyWithConstraint("signature", "TestModule.ConcreteA",
            returnTypeSpec: new NamedTypeSpec("Swift.String"));
        enumDecl.Properties.Add(signature);
        enumDecl.Properties.Add(CreatePropertyWithConstraint("title", "TestModule.ConcreteA",
            returnTypeSpec: new NamedTypeSpec("Swift.String")));
        var root = FragmentOwners.ForDecl(enumDecl);

        var csSw = new StringWriter();
        var csWriter = new CSharpWriter(csSw);
        var swiftSw = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftSw);
        ConstrainedExtensionEmitter.EmitConstrainedExtensions(csWriter, swiftWriter, enumDecl, tdb,
            new ModuleEmissionContext(), NullLogger<ConstrainedExtensionEmitterTests>.Instance);
        var csharp = csSw.ToString();
        var swift = swiftSw.ToString();

        RecoveryUnitId OwnerAt(BufferedSourceWriter writer, string text, string marker, int occurrence = 0)
        {
            var offset = -1;
            for (var i = 0; i <= occurrence; i++)
                offset = text.IndexOf(marker, offset + 1, StringComparison.Ordinal);
            Assert.True(offset >= 0, $"'{marker}' #{occurrence} was not emitted");
            var tile = writer.Fragments.BuildTiling(text.Length, root).Single(t => t.Start <= offset && offset < t.End);
            return RecoveryUnitClassifier.ClassifyArtifact(tile.Owner.Artifact).Unit;
        }
        // The unit is the member's specialization for ConcreteA, not the member itself: the member's
        // own withdrawal (or another concrete type's) must not take this specialization with it.
        var expected = RecoveryUnitId.ForAccessorGroup(
            DeclIdFactory.ForSpecialization(DeclIdFactory.ForProperty(signature), "TestModule.ConcreteA"));
        const string symbol = "SBW_CEGet_TestModule_DWrapper_TestModule_DConcreteA_signature_instance";
        Assert.Equal(expected, OwnerAt(swiftWriter, swift, symbol));
        Assert.Equal(expected, OwnerAt(csWriter, csharp, "GetSignature("));
        // The P/Invoke the getter binds is emitted after every member, and is still the member's.
        Assert.Equal(expected, OwnerAt(csWriter, csharp, $"EntryPoint = \"{symbol}\""));
        Assert.NotEqual(expected, OwnerAt(csWriter, csharp, "GetTitle("));

        var withdrawnCs = new StringWriter();
        var withdrawnSwift = new StringWriter();
        using (EmissionAttempt.Begin(WrapperDenylistSeed.Build(
            new HashSet<RecoveryUnitId> { expected }, static _ => EmitterFaultOrigin.RecoveryWithdrawal)))
        {
            ConstrainedExtensionEmitter.EmitConstrainedExtensions(new CSharpWriter(withdrawnCs),
                new SwiftWriter(withdrawnSwift), enumDecl, tdb, new ModuleEmissionContext(),
                NullLogger<ConstrainedExtensionEmitterTests>.Instance);
        }

        Assert.DoesNotContain(symbol, withdrawnSwift.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("GetSignature(", withdrawnCs.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(symbol, withdrawnCs.ToString(), StringComparison.Ordinal);
        Assert.Contains("GetTitle(", withdrawnCs.ToString(), StringComparison.Ordinal);
        Assert.Contains("_title_instance", withdrawnSwift.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Withdrawing a constrained-extension member's own unit (the generic member, as recovery does
    /// when the member's open emission fails to compile) leaves its concrete specialization standing:
    /// the specialization is a separate wrapper with its own identity. Its symbol is registered under
    /// that identity too, so a symbol-anchored diagnostic withdraws the specialization, not the member.
    /// </summary>
    [Fact]
    public void EmitConstrainedExtensions_GenericMemberWithdrawn_LeavesItsSpecializationStanding()
    {
        var tdb = BuildEmissionTypeDatabase(extraTypes: null);
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        var signature = CreatePropertyWithConstraint("signature", "TestModule.ConcreteA",
            returnTypeSpec: new NamedTypeSpec("Swift.String"));
        enumDecl.Properties.Add(signature);
        const string symbol = "SBW_CEGet_TestModule_DWrapper_TestModule_DConcreteA_signature_instance";

        var context = new ModuleEmissionContext();
        var cs = new StringWriter();
        var swift = new StringWriter();
        using (EmissionAttempt.Begin(WrapperDenylistSeed.Build(
            new HashSet<RecoveryUnitId> { RecoveryUnitId.ForAccessorGroup(DeclIdFactory.ForProperty(signature)) },
            static _ => EmitterFaultOrigin.RecoveryWithdrawal)))
        {
            ConstrainedExtensionEmitter.EmitConstrainedExtensions(new CSharpWriter(cs), new SwiftWriter(swift),
                enumDecl, tdb, context, NullLogger<ConstrainedExtensionEmitterTests>.Instance);
        }

        Assert.Contains("GetSignature(", cs.ToString(), StringComparison.Ordinal);
        Assert.Contains(symbol, swift.ToString(), StringComparison.Ordinal);
        Assert.True(context.TryGetWrapperSymbolOwner(symbol, out var owner));
        Assert.Equal(
            RecoveryUnitId.ForAccessorGroup(
                DeclIdFactory.ForSpecialization(DeclIdFactory.ForProperty(signature), "TestModule.ConcreteA")),
            RecoveryUnitClassifier.ClassifyArtifact(owner).Unit);
    }

    /// <summary>
    /// A withdrawn specialization is not silent: the report gets a row of its own naming the concrete
    /// type it was written for, and the generated source a tombstone.
    /// </summary>
    [Fact]
    public void EmitConstrainedExtensions_WithdrawnSpecialization_KeepsItsOwnSkipRow()
    {
        var tdb = BuildEmissionTypeDatabase(extraTypes: null);
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        var signature = CreatePropertyWithConstraint("signature", "TestModule.ConcreteA",
            returnTypeSpec: new NamedTypeSpec("Swift.String"));
        enumDecl.Properties.Add(signature);
        var specialization = DeclIdFactory.ForSpecialization(DeclIdFactory.ForProperty(signature), "TestModule.ConcreteA");

        var cs = new StringWriter();
        BindingReport? report;
        ReportCollector.Reset();
        ReportCollector.Start(new ModuleDecl
        {
            Name = "TestModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        });
        try
        {
            using (EmissionAttempt.Begin(WrapperDenylistSeed.Build(
                new HashSet<RecoveryUnitId> { RecoveryUnitId.ForAccessorGroup(specialization) },
                static _ => EmitterFaultOrigin.RecoveryWithdrawal)))
            {
                ConstrainedExtensionEmitter.EmitConstrainedExtensions(new CSharpWriter(cs), new SwiftWriter(new StringWriter()),
                    enumDecl, tdb, new ModuleEmissionContext(), NullLogger<ConstrainedExtensionEmitterTests>.Instance);
            }
        }
        finally
        {
            report = ReportCollector.Complete();
            ReportCollector.Reset();
        }

        Assert.DoesNotContain("GetSignature(", cs.ToString(), StringComparison.Ordinal);
        Assert.Matches(@"// Unsupported: property '(Wrapper\.)?signature' — EmitterFault \(specialization for Wrapper<ConcreteA>: ", cs.ToString());
        var row = Assert.Single(report!.SkippedItems, i => i.Reason == SkipReason.EmitterFault);
        Assert.Equal("signature", row.Name);
        Assert.Contains("specialization for Wrapper<ConcreteA>", row.Details, StringComparison.Ordinal);
    }

    private static (string csOutput, string swiftOutput) EmitForGenericEnumWithProperty(
        string propertyName,
        string returnTypeName,
        IReadOnlyList<(SwiftTypeName, TypeRecord)>? extraTypes = null)
    {
        var tdb = BuildEmissionTypeDatabase(extraTypes);

        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.Properties.Add(CreatePropertyWithConstraint(propertyName, "TestModule.ConcreteA",
            returnTypeSpec: new NamedTypeSpec(returnTypeName)));

        var csSw = new StringWriter();
        var csWriter = new CSharpWriter(csSw);
        var swiftSw = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftSw);
        var emissionContext = new ModuleEmissionContext();
        ILogger logger = NullLogger<ConstrainedExtensionEmitterTests>.Instance;

        ConstrainedExtensionEmitter.EmitConstrainedExtensions(
            csWriter, swiftWriter, enumDecl, tdb, emissionContext, logger);

        return (csSw.ToString(), swiftSw.ToString());
    }

    private static TypeDatabase BuildEmissionTypeDatabase(
        IReadOnlyList<(SwiftTypeName, TypeRecord)>? extraTypes)
    {
        var tdb = new TypeDatabase();

        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "String"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
            });
        swiftModule.RegisterType(SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromKeyword("int"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
                MetadataAccessor = "$ss5Int32VMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
            });
        tdb.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(SwiftTypeName.FromModuleQualifiedName("TestModule.ConcreteA"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "ConcreteA"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.ConcreteA"),
                MetadataAccessor = "$s10TestModule9ConcreteAVMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct,
            });
        if (extraTypes != null)
        {
            foreach (var (name, rec) in extraTypes)
                testModule.RegisterType(name, rec);
        }
        tdb.AddModuleDatabase(testModule);

        return tdb;
    }

    private static EnumDecl CreateGenericEnumDecl(string name, string genericParamName)
    {
        return new EnumDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}OMa",
            IsFrozen = true,
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", genericParamName, new(), new())
            },
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Conformances = new List<TypeConformance>(),
            Cases = new List<EnumCaseDecl>(),
            MetadataAccessor = "",
            AvailabilityAnnotations = null,
        };
    }

    private static PropertyDecl CreatePropertyWithConstraint(string name, string concreteType, TypeSpec returnTypeSpec)
    {
        var conformance = new GenericParameterConformance(
            new[] { "τ_0_0" },
            SwiftTypeName.FromModuleQualifiedName(concreteType),
            ConformanceKind.ConcreteType);

        var getterMethod = new MethodDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            MangledName = $"$s10TestModule7WrapperV{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "T", new List<GenericParameterConformance> { conformance }, new())
            },
            CSSignature = new List<ArgumentDecl>(),
            AvailabilityAnnotations = null
        };

        return new PropertyDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeSpec = returnTypeSpec,
            HasStorage = false,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            AvailabilityAnnotations = null
        };
    }

    // ==================== Fix J: method specializations + open-generic returns ====================
    //
    // Coverage for the Fix J extensions in ConstrainedExtensionEmitter:
    //   - ExtractSameTypeConstraintForMethod parallels the property-side helper for
    //     MethodDecl shapes (constraints live on the method's GenericParameters
    //     rather than on a getter accessor).
    //   - FindConstrainedMethodSpecializations groups methods by (name, isStatic, paramSig)
    //     and accepts only all-constrained sibling groups, mirroring the property path.
    //   - FindOpenGenericReturnProperties surfaces the `payloadValue` shape: properties
    //     on the unconstrained base extension whose return spec references the parent's
    //     open generic param.
    //   - SubstituteParentGenericParameter rewrites the return spec for a single-param
    //     parent. Multi-param parents return null (caller drops the surface for that
    //     specialization rather than guess which name to substitute).

    [Fact]
    public void ExtractSameTypeConstraintForMethod_WithConcreteConstraint_ReturnsTarget()
    {
        var method = CreateMethodWithConcreteConstraint("temperature", "TestModule.ConcreteA",
            new NamedTypeSpec("Swift.String"));
        var result = ConstrainedExtensionEmitter.ExtractSameTypeConstraintForMethod(method);

        Assert.NotNull(result);
        Assert.Equal("TestModule", result!.Module);
        Assert.Equal("ConcreteA", result.Name);
    }

    [Fact]
    public void ExtractSameTypeConstraintForMethod_WithProtocolConstraint_ReturnsNull()
    {
        // Protocol conformances are not same-type — only ConformanceKind.ConcreteType
        // counts as a constrained-extension specialization.
        var method = CreateMethodWithProtocolConstraint("foo", "TestModule.SomeProtocol");
        var result = ConstrainedExtensionEmitter.ExtractSameTypeConstraintForMethod(method);
        Assert.Null(result);
    }

    [Fact]
    public void ExtractSameTypeConstraintForMethod_NoGenericParams_ReturnsNull()
    {
        var method = CreateUnconstrainedMethod("foo");
        var result = ConstrainedExtensionEmitter.ExtractSameTypeConstraintForMethod(method);
        Assert.Null(result);
    }

    [Fact]
    public void ExtractSameTypeConstraintForMethod_PinOnMultiParameterParent_ReturnsNull()
    {
        var method = CreateMethodWithConcreteConstraint("erasTwice", "TestModule.Era",
            new NamedTypeSpec("Swift.Int"), isStatic: false);
        method.GenericParameters.Add(new GenericArgumentDecl("τ_0_1", "Hi", new(), new()));

        Assert.Null(ConstrainedExtensionEmitter.ExtractSameTypeConstraintForMethod(method));
    }

    [Fact]
    public void HasParentExtensionSameTypeConstraint_Method_SeesPinsTheExtractorCannotClose()
    {
        // The pipeline keys its constrained-extension gate on this, so an un-closable pin
        // lands on a skip instead of falling through to open-generic wrapper emission.
        var parent = CreateGenericStructDecl("Span", "Lo");
        parent.GenericParameters.Add(new GenericArgumentDecl("τ_0_1", "Hi", new(), new()));
        var method = CreateMethodWithConcreteConstraint("erasTwice", "TestModule.Era",
            new NamedTypeSpec("Swift.Int"), isStatic: false);
        method.GenericParameters.Add(new GenericArgumentDecl("τ_0_1", "Hi", new(), new()));

        Assert.True(ConstrainedExtensionEmitter.HasParentExtensionSameTypeConstraint(method, parent));
    }

    [Fact]
    public void HasParentExtensionSameTypeConstraint_Method_ProtocolConstraintOnly_ReturnsFalse()
    {
        var parent = CreateGenericStructDecl("Wrapper", "T");
        var method = CreateMethodWithProtocolConstraint("foo", "TestModule.SomeProtocol");

        Assert.False(ConstrainedExtensionEmitter.HasParentExtensionSameTypeConstraint(method, parent));
    }

    [Fact]
    public void FindConstrainedMethodSpecializations_NoGenericType_ReturnsEmpty()
    {
        var typeDecl = CreateGenericStructDecl("Wrapper", "T");
        // No methods at all
        var result = ConstrainedExtensionEmitter.FindConstrainedMethodSpecializations(typeDecl);
        Assert.Empty(result);
    }

    [Fact]
    public void FindConstrainedMethodSpecializations_SingleSpecPerName_GroupsByConcreteType()
    {
        // Canonical WeatherKit shape: static factory `temperature()` defined on two
        // different `where T == Concrete` extensions. Each surfaces under its
        // concrete type separately.
        var typeDecl = CreateGenericStructDecl("Wrapper", "T");
        typeDecl.Methods.Add(CreateMethodWithConcreteConstraint("temperature", "TestModule.Alpha",
            new NamedTypeSpec("Swift.String"), isStatic: true));
        typeDecl.Methods.Add(CreateMethodWithConcreteConstraint("humidity", "TestModule.Beta",
            new NamedTypeSpec("Swift.String"), isStatic: true));

        var result = ConstrainedExtensionEmitter.FindConstrainedMethodSpecializations(typeDecl);
        Assert.Equal(2, result.Count);

        var alpha = SwiftTypeName.FromModuleQualifiedName("TestModule.Alpha");
        var beta = SwiftTypeName.FromModuleQualifiedName("TestModule.Beta");
        Assert.True(result.ContainsKey(alpha));
        Assert.True(result.ContainsKey(beta));
        Assert.Single(result[alpha]);
        Assert.Equal("temperature", result[alpha][0].Name);
        Assert.Single(result[beta]);
        Assert.Equal("humidity", result[beta][0].Name);
    }

    [Fact]
    public void FindConstrainedMethodSpecializations_MixedConstrainedAndUnconstrained_RejectsGroup()
    {
        // Mirrors the property-side rule: if any sibling in a (name, isStatic, paramSig)
        // group lacks a same-type constraint, the whole group is dropped to avoid
        // namespace collision with the open-generic emission of the same overload.
        var typeDecl = CreateGenericStructDecl("Wrapper", "T");
        typeDecl.Methods.Add(CreateMethodWithConcreteConstraint("foo", "TestModule.Alpha",
            new NamedTypeSpec("Swift.String"), isStatic: true));
        typeDecl.Methods.Add(CreateUnconstrainedMethod("foo", isStatic: true));

        var result = ConstrainedExtensionEmitter.FindConstrainedMethodSpecializations(typeDecl);
        Assert.Empty(result);
    }

    [Fact]
    public void FindConstrainedMethodSpecializations_AsyncMethod_Skipped()
    {
        // Async/throws are out of scope for the first method-extension pass — see
        // gates inside FindConstrainedMethodSpecializations. Sync-only siblings
        // therefore won't collide with hypothetical async overloads of the same name.
        var typeDecl = CreateGenericStructDecl("Wrapper", "T");
        var asyncMethod = CreateMethodWithConcreteConstraint("foo", "TestModule.Alpha",
            new NamedTypeSpec("Swift.String"), isStatic: true);
        asyncMethod.IsAsync = true;
        typeDecl.Methods.Add(asyncMethod);

        var result = ConstrainedExtensionEmitter.FindConstrainedMethodSpecializations(typeDecl);
        Assert.Empty(result);
    }

    [Fact]
    public void FindConstrainedMethodSpecializations_ConstructorMethod_Skipped()
    {
        // Constructors take a bespoke `From{Conformer}` factory shape that the
        // standard constrained-extension method emitter doesn't model.
        var typeDecl = CreateGenericStructDecl("Wrapper", "T");
        var ctor = CreateMethodWithConcreteConstraint("init", "TestModule.Alpha",
            new NamedTypeSpec("Swift.String"), isStatic: false);
        ctor.IsConstructor = true;
        typeDecl.Methods.Add(ctor);

        var result = ConstrainedExtensionEmitter.FindConstrainedMethodSpecializations(typeDecl);
        Assert.Empty(result);
    }

    /// <summary>
    /// A member that is not public in the module's public Swift interface is not projected as
    /// public API, on this path either: an internal method, constrained or open-return property of
    /// a same-type-constrained extension is not re-surfaced as a closed-generic extension method,
    /// so it reaches the ordinary validation path and its ModuleInternal row instead.
    /// </summary>
    [Fact]
    public void ConstrainedExtension_InternalMembers_AreNotReSurfaced()
    {
        var typeDecl = CreateGenericStructDecl("Wrapper", "T");
        var internalMethod = CreateMethodWithConcreteConstraint("audit", "TestModule.Alpha",
            new NamedTypeSpec("Swift.String"), isStatic: true);
        internalMethod.IsModuleInternal = true;
        typeDecl.Methods.Add(internalMethod);
        var internalProperty = CreatePropertyWithConstraint("tally", "TestModule.Alpha");
        internalProperty.IsModuleInternal = true;
        typeDecl.Properties.Add(internalProperty);
        var internalOpenReturn = CreateOpenGenericReturnProperty("payloadValue", new NamedTypeSpec("τ_0_0"), isStatic: false);
        internalOpenReturn.IsModuleInternal = true;
        typeDecl.Properties.Add(internalOpenReturn);
        var publicMethod = CreateMethodWithConcreteConstraint("temperature", "TestModule.Alpha",
            new NamedTypeSpec("Swift.String"), isStatic: true);
        typeDecl.Methods.Add(publicMethod);

        Assert.False(ConstrainedExtensionEmitter.IsEmittableConstrainedExtensionMethod(internalMethod));
        var methods = ConstrainedExtensionEmitter.FindConstrainedMethodSpecializations(typeDecl);
        Assert.Equal(["temperature"], methods.Values.SelectMany(m => m).Select(m => m.Name));
        Assert.Empty(ConstrainedExtensionEmitter.FindConstrainedSpecializations(typeDecl));
        Assert.Empty(ConstrainedExtensionEmitter.FindOpenGenericReturnProperties(typeDecl));
    }

    // An internal open sibling is left out of the emitter's grouping, so the public pinned property
    // is re-surfaced as a closed extension; the validator's skip row must say that, not "mixed group".
    [Fact]
    public void ConstrainedExtension_InternalOpenSibling_DoesNotMakeThePublicGroupMixed()
    {
        var typeDecl = CreateGenericStructDecl("Wrapper", "T");
        var pinned = CreatePropertyWithConstraint("label", "TestModule.Alpha") with { ParentDecl = typeDecl };
        var internalOpen = CreateUnconstrainedProperty("label") with { ParentDecl = typeDecl, IsModuleInternal = true };
        typeDecl.Properties.Add(pinned);
        typeDecl.Properties.Add(internalOpen);

        Assert.Single(ConstrainedExtensionEmitter.FindConstrainedSpecializations(typeDecl));
        var reason = MemberEmissionValidator.CanEmitProperty(pinned, BuildEmissionTypeDatabase(null), out var details, out _);
        Assert.Equal(SkipReason.UnsupportedType, reason);
        Assert.Contains("Single-specialization constrained-extension property 'label'", details);
    }

    [Fact]
    public void FindOpenGenericReturnProperties_PropertyReferencingParentParam_IsCollected()
    {
        // payloadValue shape: extension property on the unconstrained base extension
        // whose return type is the parent's open generic param itself
        // (e.g. `var payloadValue: SignedType { get }`). The parser canonicalizes
        // generic-param refs as τ_0_0; matching the parent's `TypeName` field.
        var typeDecl = CreateGenericStructDecl("Wrapper", "SignedType");
        typeDecl.Properties.Add(CreateOpenGenericReturnProperty(
            "payloadValue", new NamedTypeSpec("τ_0_0"), isStatic: false));

        var result = ConstrainedExtensionEmitter.FindOpenGenericReturnProperties(typeDecl);
        Assert.Single(result);
        Assert.Equal("payloadValue", result[0].Name);
    }

    [Fact]
    public void FindOpenGenericReturnProperties_StaticProperty_Excluded()
    {
        // The current emit shape passes `self.Payload.DangerousGetHandle()` and
        // there is no `self` for static accessors — exclude them up front.
        var typeDecl = CreateGenericStructDecl("Wrapper", "SignedType");
        typeDecl.Properties.Add(CreateOpenGenericReturnProperty(
            "payloadValue", new NamedTypeSpec("τ_0_0"), isStatic: true));

        var result = ConstrainedExtensionEmitter.FindOpenGenericReturnProperties(typeDecl);
        Assert.Empty(result);
    }

    [Fact]
    public void FindOpenGenericReturnProperties_ConstrainedProperty_NotCollected()
    {
        // Properties carrying their own `where T == Concrete` constraint already
        // surface via FindConstrainedSpecializations — they are not in the
        // open-generic-return surface.
        var typeDecl = CreateGenericStructDecl("Wrapper", "T");
        typeDecl.Properties.Add(CreatePropertyWithConstraint(
            "payloadValue", "TestModule.ConcreteA",
            returnTypeSpec: new NamedTypeSpec("τ_0_0")));

        var result = ConstrainedExtensionEmitter.FindOpenGenericReturnProperties(typeDecl);
        Assert.Empty(result);
    }

    [Fact]
    public void FindOpenGenericReturnProperties_ReturnSpecDoesNotReferenceParentParam_Excluded()
    {
        // Unconstrained property whose return type is `Swift.String` — does not
        // reference the parent param, so it surfaces via the normal property path
        // and is not in the open-generic-return surface.
        var typeDecl = CreateGenericStructDecl("Wrapper", "T");
        typeDecl.Properties.Add(CreateUnconstrainedProperty("plain"));

        var result = ConstrainedExtensionEmitter.FindOpenGenericReturnProperties(typeDecl);
        Assert.Empty(result);
    }

    [Fact]
    public void SubstituteParentGenericParameter_DirectHit_ReturnsConcreteSpec()
    {
        // payloadValue: SignedType — direct substitution of the open param. The
        // parser uses the canonical τ_0_0 form for generic-param refs, so the
        // input TypeSpec must use that spelling.
        var parent = CreateGenericStructDecl("Wrapper", "SignedType");
        var concrete = SwiftTypeName.FromModuleQualifiedName("TestModule.ConcreteA");

        var result = ConstrainedExtensionEmitter.SubstituteParentGenericParameter(
            new NamedTypeSpec("τ_0_0"), parent, concrete);

        Assert.NotNull(result);
        Assert.IsType<NamedTypeSpec>(result);
        Assert.Equal("TestModule.ConcreteA", ((NamedTypeSpec)result!).Name);
    }

    [Fact]
    public void SubstituteParentGenericParameter_MultiParamParent_ReturnsNull()
    {
        // Multi-param parents are intentionally unsupported — there's no signal in
        // the constrained-extension grouping for which open name maps to which
        // concrete name. Caller drops the open-generic-return surface for that
        // specialization rather than guess.
        var parent = CreateGenericStructDecl("Wrapper", "T");
        parent.GenericParameters.Add(new GenericArgumentDecl("τ_0_1", "U", new(), new()));

        var concrete = SwiftTypeName.FromModuleQualifiedName("TestModule.ConcreteA");

        var result = ConstrainedExtensionEmitter.SubstituteParentGenericParameter(
            new NamedTypeSpec("τ_0_0"), parent, concrete);

        Assert.Null(result);
    }

    [Fact]
    public void SubstituteParentGenericParameter_TupleSpec_ReturnsNull()
    {
        // Tuple / closure / nested-type substitutions are intentionally unsupported
        // for the initial open-generic-return surface — they expand the matrix
        // significantly without matching canonical Apple-framework shapes.
        var parent = CreateGenericStructDecl("Wrapper", "T");
        var concrete = SwiftTypeName.FromModuleQualifiedName("TestModule.ConcreteA");

        var tuple = new TupleTypeSpec(new TypeSpec[]
        {
            new NamedTypeSpec("τ_0_0"),
            new NamedTypeSpec("Swift.Int"),
        });

        var result = ConstrainedExtensionEmitter.SubstituteParentGenericParameter(
            tuple, parent, concrete);

        Assert.Null(result);
    }

    [Fact]
    public void SubstituteParentGenericParameter_GenericArgSubstitution_ReturnsRewrittenSpec()
    {
        // Nested case: `Optional<T>` should rewrite the inner `T` in place,
        // preserving the outer Optional shape so the renderer downstream still
        // produces a valid ABI signature.
        var parent = CreateGenericStructDecl("Wrapper", "T");
        var concrete = SwiftTypeName.FromModuleQualifiedName("TestModule.ConcreteA");

        var optionalT = new NamedTypeSpec("Swift.Optional", new[] { (TypeSpec)new NamedTypeSpec("τ_0_0") });

        var result = ConstrainedExtensionEmitter.SubstituteParentGenericParameter(
            optionalT, parent, concrete);

        Assert.NotNull(result);
        var named = Assert.IsType<NamedTypeSpec>(result);
        Assert.Equal("Swift.Optional", named.Name);
        Assert.Single(named.GenericParameters);
        var inner = Assert.IsType<NamedTypeSpec>(named.GenericParameters[0]);
        Assert.Equal("TestModule.ConcreteA", inner.Name);
    }

    // ==================== Method-extension emission tests ====================

    [Fact]
    public void EmitConstrainedExtensions_GenericEnum_StaticPrimitiveMethod_EmitsExtensionAndPInvoke()
    {
        // Mirrors a canonical WeatherKit-shape factory: static method on a
        // `where T == Concrete` extension returning a primitive (Int).
        var (csOutput, swiftOutput) = EmitForGenericEnumWithMethod(
            methodName: "rank",
            returnTypeSpec: new NamedTypeSpec("Swift.Int"),
            isStatic: true);

        // Method emits as a plain static (no `this`) on the extensions class — C# can't
        // dispatch static extension methods on closed generic instantiations, so static
        // factories live on the extensions class itself.
        Assert.Contains("public static partial class TestModule_DWrapper_TestModule_DConcreteAExtensions", csOutput);
        // Swift.Int -> nint (word-sized) per ExtensionMarshallingHelper.ResolveCSharpTypeName. The
        // name is the shared method name (a zero-argument noun that returns a value takes `Get`).
        Assert.Contains("public static nint GetRank()", csOutput);
        // Symbol prefix distinguishes methods from properties.
        Assert.Contains("SBW_CEMethod_TestModule_DWrapper_TestModule_DConcreteA_rank_static", csOutput);
        // Static methods omit `_self` from the P/Invoke signature entirely.
        Assert.Contains("partial nint SBW_CEMethod_TestModule_DWrapper_TestModule_DConcreteA_rank_static()", csOutput);

        // Swift wrapper calls the static factory on the closed-generic type.
        Assert.Contains("@_cdecl(\"SBW_CEMethod_TestModule_DWrapper_TestModule_DConcreteA_rank_static\")", swiftOutput);
        Assert.Contains("TestModule.Wrapper<TestModule.ConcreteA>.rank()", swiftOutput);
    }

    [Fact]
    public void EmitConstrainedExtensions_GenericEnum_InstanceVoidMethod_EmitsThisExtensionAndSelfArg()
    {
        // Instance methods emit as `this` extension methods so consumers can call them
        // directly on a closed-generic value. Void return uses the Primitive shape
        // synthesized for void, so the wrapper takes only `_self`.
        var (csOutput, swiftOutput) = EmitForGenericEnumWithMethod(
            methodName: "ping",
            returnTypeSpec: TupleTypeSpec.Empty,
            isStatic: false);

        Assert.Contains("public static void Ping(this Wrapper<TestModule.ConcreteA> self)", csOutput);
        Assert.Contains("partial void SBW_CEMethod_TestModule_DWrapper_TestModule_DConcreteA_ping_instance(IntPtr _self)", csOutput);
        // The C# call passes the SafeHandle.
        Assert.Contains("SwiftHandleGuard.GetLiveHandle((global::System.Runtime.InteropServices.SafeHandle)(self.Payload))", csOutput);

        // Swift wrapper materializes `obj` from `self_` and invokes the no-arg method.
        Assert.Contains("@_cdecl(\"SBW_CEMethod_TestModule_DWrapper_TestModule_DConcreteA_ping_instance\")", swiftOutput);
        Assert.Contains("_ self_: Swift.UnsafeRawPointer", swiftOutput);
        Assert.Contains("obj.ping()", swiftOutput);
    }

    /// <summary>
    /// An instance member reads <c>self</c>'s payload for the call, which is then its last use:
    /// <c>self</c> is held in a finally past the call, for a getter and for a method.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitConstrainedExtensions_GenericEnum_InstanceMember_HoldsTheReceiverUntilTheCallReturns(bool property)
    {
        var (csOutput, _) = property
            ? EmitForGenericEnumWithProperty(propertyName: "jwsRepresentation", returnTypeName: "Swift.String")
            : EmitForGenericEnumWithMethod(methodName: "ping", returnTypeSpec: TupleTypeSpec.Empty, isStatic: false);

        var read = "GetLiveHandle((global::System.Runtime.InteropServices.SafeHandle)(self.Payload))";
        BorrowedOwnerAssert.HeldAfter(csOutput, read, "self");
        var hold = csOutput.IndexOf("GC.KeepAlive(self);", StringComparison.Ordinal);
        Assert.True(csOutput.LastIndexOf("finally", hold, StringComparison.Ordinal) > csOutput.IndexOf(read, StringComparison.Ordinal), csOutput);
    }

    [Fact]
    public void EmitConstrainedExtensions_GenericEnum_StaticMethod_HoldsNoReceiver()
    {
        var (csOutput, _) = EmitForGenericEnumWithMethod(methodName: "ping", returnTypeSpec: TupleTypeSpec.Empty, isStatic: true);

        Assert.DoesNotContain("GC.KeepAlive(self);", csOutput);
    }

    [Fact]
    public void EmitConstrainedExtensions_GenericEnum_MethodWithParameters_NotEmitted()
    {
        // Methods with parameters are out of scope for the first method-extension
        // pass — closure / complex parameter marshalling needs the full param-projection
        // pipeline. The emitter should skip them silently (logger.LogDebug). Outputs
        // should not contain the would-be symbol.
        var typeDecl = CreateGenericEnumDecl("Wrapper", "T");
        var methodWithArgs = CreateMethodWithConcreteConstraint(
            "withArg", "TestModule.ConcreteA",
            returnTypeSpec: new NamedTypeSpec("Swift.Int"),
            isStatic: true);
        methodWithArgs.CSSignature.Add(new ArgumentDecl
        {
            Name = "x",
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            PrivateName = "x",
            IsInOut = false,
            IsGeneric = false,
        });
        typeDecl.Methods.Add(methodWithArgs);

        var (csOutput, _) = RunEmitter(typeDecl);

        Assert.DoesNotContain("SBW_CEMethod_TestModule_DWrapper_TestModule_DConcreteA_withArg", csOutput);
        Assert.DoesNotContain("WithArg(", csOutput);
    }

    [Fact]
    public void EmitConstrainedExtensions_GenericEnum_OpenGenericReturnProperty_ReSurfacesPerSpecialization()
    {
        // payloadValue shape: an open-generic-return property anchored by a
        // sibling constrained-extension property. The property re-surfaces under
        // each specialization with the open param substituted.
        var typeDecl = CreateGenericEnumDecl("Wrapper", "SignedType");

        // Anchor: a regular `where T == ConcreteA` property forces the
        // specialization class to emit. Without it, FindOpenGenericReturnProperties
        // does not run (no anchor specialization to attach to).
        typeDecl.Properties.Add(CreatePropertyWithConstraint(
            "anchor", "TestModule.ConcreteA",
            returnTypeSpec: new NamedTypeSpec("Swift.String")));
        typeDecl.Properties.Add(CreateOpenGenericReturnProperty(
            "payloadValue", new NamedTypeSpec("τ_0_0"), isStatic: false));

        // ConcreteA is registered with RequiresMemoryManagement so it routes via
        // the NonFrozenStruct shape. The substituted return spec is
        // TestModule.ConcreteA — same as if the property were declared
        // `where SignedType == ConcreteA`.
        var (csOutput, swiftOutput) = RunEmitter(typeDecl);

        Assert.Contains("public static TestModule.ConcreteA GetPayloadValue(this Wrapper<TestModule.ConcreteA> self)", csOutput);
        // The substituted concrete name flows into both the C# marshal call and
        // the Swift wrapper's initializeMemory(as:) line.
        Assert.Contains("SwiftMarshal.MarshalFromSwift<TestModule.ConcreteA>(buffer)", csOutput);
        Assert.Contains("resultPtr.initializeMemory(as: TestModule.ConcreteA.self, repeating: result, count: 1)", swiftOutput);
    }

    [Theory]
    [InlineData("TestModule.ConcreteA")]
    [InlineData("Foundation.UUID")]
    [InlineData("Foundation.Data")]
    public void EmitConstrainedExtensions_IndirectResultProperty_PInvokeCarriesNoSwiftSpecialType(string returnTypeName)
    {
        // The getter wrapper is @_cdecl, so the result buffer is its ordinary first argument. A
        // SwiftIndirectResult on the C-convention P/Invoke names a register that convention does
        // not have; the post-generation ABI check (CC-006) and the pack-time transition check
        // (rule R2) both refuse it.
        var (csOutput, _) = EmitForGenericEnumWithProperty("value", returnTypeName);

        Assert.Contains("(IntPtr resultPtr, IntPtr _self)", csOutput);
        Assert.DoesNotContain("SwiftIndirectResult", csOutput);
        var result = AbiContractChecker.Validate(csOutput, "TestModule",
            NullLogger<ConstrainedExtensionEmitterTests>.Instance);
        Assert.DoesNotContain(result.Violations, v => v.RuleId == "CC-006");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitConstrainedExtensions_IndirectResultMethod_PInvokeCarriesNoSwiftSpecialType(bool isStatic)
    {
        var (csOutput, _) = EmitForGenericEnumWithMethod(
            "make", new NamedTypeSpec("TestModule.ConcreteA"), isStatic);

        Assert.Contains("SwiftMarshal.MarshalFromSwift<TestModule.ConcreteA>(buffer)", csOutput);
        Assert.Contains(isStatic ? "(IntPtr resultPtr)" : "(IntPtr resultPtr, IntPtr _self)", csOutput);
        Assert.DoesNotContain("SwiftIndirectResult", csOutput);
        var result = AbiContractChecker.Validate(csOutput, "TestModule",
            NullLogger<ConstrainedExtensionEmitterTests>.Instance);
        Assert.DoesNotContain(result.Violations, v => v.RuleId == "CC-006");
    }

    /// <summary>
    /// A constrained-extension method the parser stored under its C#-keyword name (<c>_lock</c>,
    /// <c>_default</c>) is called by its Swift name, backticked where Swift needs it, on an instance
    /// and on the closed type.
    /// </summary>
    [Theory]
    [InlineData("lock", false, "obj.lock()")]
    [InlineData("default", false, "obj.`default`()")]
    [InlineData("lock", true, ">.lock()")]
    [InlineData("default", true, ">.`default`()")]
    public void EmitConstrainedExtensions_KeywordNamedMethod_CallsTheSwiftName(string swiftName, bool isStatic, string expectedCall)
    {
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            $"_{swiftName}", "TestModule.ConcreteA", TupleTypeSpec.Empty, isStatic) with { OriginalSwiftName = swiftName });

        var (_, swiftOutput) = RunEmitter(enumDecl);

        Assert.Contains(expectedCall, swiftOutput);
        Assert.DoesNotContain($"._{swiftName}(", swiftOutput);
    }

    /// <summary>
    /// A constrained-extension property named <c>init</c> is read as <c>obj.`init`</c>: after a dot,
    /// Swift reads a bare <c>init</c> as the initializer.
    /// </summary>
    [Fact]
    public void EmitConstrainedExtensions_PropertyNamedInit_EscapesTheAccess()
    {
        var (_, swiftOutput) = EmitForGenericEnumWithProperty(propertyName: "init", returnTypeName: "Swift.String");

        Assert.Contains("obj.`init`", swiftOutput);
        Assert.DoesNotContain("obj.init", swiftOutput);
    }

    /// <summary>
    /// A constrained-extension method takes the name the shared method-naming rule gives it, and its
    /// former plain-PascalCase name stays as an obsolete forwarder to the same member, for an
    /// instance method and for a static.
    /// </summary>
    [Theory]
    [InlineData(false, "public static nint GetRank(this Wrapper<TestModule.ConcreteA> self)", "public static nint Rank(this Wrapper<TestModule.ConcreteA> self) => GetRank(self);")]
    [InlineData(true, "public static nint GetRank()", "public static nint Rank() => GetRank();")]
    public void EmitConstrainedExtensions_RenamedMethod_KeepsItsFormerNameAsAnObsoleteForwarder(bool isStatic, string renamed, string forwarder)
    {
        var (csOutput, _) = EmitForGenericEnumWithMethod(
            methodName: "rank", returnTypeSpec: new NamedTypeSpec("Swift.Int"), isStatic: isStatic);

        Assert.Contains(renamed, csOutput);
        Assert.Contains(forwarder, csOutput);
        Assert.Contains("[Obsolete(\"Renamed to GetRank:", csOutput);
    }

    /// <summary>
    /// A closed constrained-extension member is public surface bound to its own wrapper, so the API
    /// manifest lists it against that symbol: a method, the obsolete forwarder that keeps its former
    /// name, and a static property.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitConstrainedExtensions_ClosedMembers_AreListedInTheApiManifest(bool isStatic)
    {
        var tdb = BuildEmissionTypeDatabase(extraTypes: null);
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "rank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int"), isStatic));
        enumDecl.Properties.Add(CreateStaticPropertyWithConstraint(
            "level", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int32")));
        var emissionContext = new ModuleEmissionContext();

        ConstrainedExtensionEmitter.EmitConstrainedExtensions(
            new CSharpWriter(new StringWriter()), new SwiftWriter(new StringWriter()), enumDecl, tdb, emissionContext,
            NullLogger<ConstrainedExtensionEmitterTests>.Instance);

        var self = isStatic ? "" : "this Wrapper<TestModule.ConcreteA>";
        var entries = emissionContext.ApiManifestEntries;
        Assert.Contains(entries, e => e.Key.EndsWith($".GetRank({self})", StringComparison.Ordinal)
            && e.Value.StartsWith("SBW_CEMethod_", StringComparison.Ordinal));
        Assert.Contains(entries, e => e.Key.EndsWith($".Rank({self})", StringComparison.Ordinal)
            && e.Value.StartsWith("SBW_CEMethod_", StringComparison.Ordinal));
        Assert.Contains(entries, e => e.Key.EndsWith(".Level", StringComparison.Ordinal)
            && e.Value.StartsWith("SBW_CEGet_", StringComparison.Ordinal));
    }

    /// <summary>
    /// Two methods of one name that differ only by result (<c>rank() -&gt; Int</c> and
    /// <c>rank() -&gt; Int32</c>) close to one wrapper identity, so only the first is emitted. The
    /// second holds no name: the emitted one keeps its former spelling as a forwarder rather than
    /// losing it to a member that is never declared.
    /// </summary>
    [Fact]
    public void EmitConstrainedExtensions_MethodThatLosesItsWrapperClaim_HoldsNoName()
    {
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "rank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int"), isStatic: false));
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "rank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int32"), isStatic: false));

        var (csOutput, _) = RunEmitter(enumDecl);

        Assert.Contains("public static nint GetRank(this Wrapper<TestModule.ConcreteA> self)", csOutput);
        Assert.Contains("public static nint Rank(this Wrapper<TestModule.ConcreteA> self) => GetRank(self);", csOutput);
        Assert.DoesNotContain("public static int ", csOutput);
    }

    /// <summary>
    /// A method whose name already is the shared one (a verb, or a void method) gets no forwarder,
    /// and neither does a keyword-named method: its wrapper never compiled before it took its Swift
    /// name, so its former name was never part of a binding.
    /// </summary>
    [Theory]
    [InlineData("ping", "ping")]
    [InlineData("_lock", "lock")]
    public void EmitConstrainedExtensions_MethodWithNoFormerName_GetsNoForwarder(string name, string swiftName)
    {
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        var method = name == "ping"
            ? CreateMethodWithConcreteConstraint(name, "TestModule.ConcreteA", TupleTypeSpec.Empty, isStatic: false)
            : CreateMethodWithConcreteConstraint(name, "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int"), isStatic: false);
        if (name != swiftName)
            method.OriginalSwiftName = swiftName;
        enumDecl.Methods.Add(method);

        var (csOutput, _) = RunEmitter(enumDecl);

        Assert.DoesNotContain("Obsolete", csOutput);
    }

    /// <summary>
    /// An instance property's accessor holds its name for instance methods only: a static
    /// <c>getRank()</c> beside an instance <c>rank</c> keeps <c>GetRank()</c>, which coexists with
    /// <c>GetRank(this …)</c>, and needs no forwarder from a former spelling.
    /// </summary>
    [Fact]
    public void EmitConstrainedExtensions_StaticMethodNamedLikeAnInstanceAccessor_KeepsTheSharedName()
    {
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.Properties.Add(CreatePropertyWithConstraint(
            "rank", "TestModule.ConcreteA", returnTypeSpec: new NamedTypeSpec("Swift.Int32")));
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "getRank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int32"), isStatic: true));

        var (csOutput, _) = RunEmitter(enumDecl);

        Assert.Contains("public static int GetRank(this Wrapper<TestModule.ConcreteA> self)", csOutput);
        Assert.Contains("public static int GetRank()", csOutput);
        Assert.DoesNotContain("Obsolete", csOutput);
    }

    /// <summary>
    /// A method whose shared name lands on a sibling property's accessor takes the shared collision
    /// rename instead of declaring the accessor's name twice.
    /// </summary>
    [Fact]
    public void EmitConstrainedExtensions_MethodNamedLikeAPropertyAccessor_TakesTheCollisionName()
    {
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.Properties.Add(CreatePropertyWithConstraint(
            "rank", "TestModule.ConcreteA", returnTypeSpec: new NamedTypeSpec("Swift.Int32")));
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "rank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int32"), isStatic: false));

        var (csOutput, _) = RunEmitter(enumDecl);

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(csOutput, @"public static int GetRank\(this"));
        Assert.Contains(ConstrainedExtensionEmitter.MethodName(enumDecl.Methods[0], new HashSet<string> { "GetRank" }) + "(this Wrapper<TestModule.ConcreteA> self)", csOutput);
    }

    /// <summary>
    /// Two zero-argument methods that take one shared name (<c>rank()</c> and <c>getRank()</c> are
    /// both <c>GetRank</c>) are not declared twice: the later keeps its own spelling, the name it had
    /// before, so neither loses a name a shipped binding declared. A static and an instance method
    /// may share a name, since one is an extension method and the other is not.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitConstrainedExtensions_MethodsSharingOneSharedName_KeepTheirFormerSpellings(bool nounFirst)
    {
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        var getRank = CreateMethodWithConcreteConstraint(
            "getRank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int"), isStatic: false);
        var rank = CreateMethodWithConcreteConstraint(
            "rank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int"), isStatic: false);
        enumDecl.Methods.AddRange(nounFirst ? new[] { rank, getRank } : new[] { getRank, rank });

        var names = ConstrainedExtensionEmitter.AssignMethodNames(enumDecl.Methods, new HashSet<(string, bool)>());
        Assert.Equal("GetRank", names[getRank]);
        Assert.Equal("Rank", names[rank]);

        var (csOutput, _) = RunEmitter(enumDecl);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(csOutput, @"public static nint GetRank\(this"));
        Assert.Contains("public static nint Rank(this Wrapper<TestModule.ConcreteA> self)", csOutput);
        Assert.DoesNotContain("Obsolete", csOutput);

        var mixed = new[]
        {
            CreateMethodWithConcreteConstraint("rank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int"), isStatic: true),
            CreateMethodWithConcreteConstraint("rank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int"), isStatic: false),
        };
        var mixedNames = ConstrainedExtensionEmitter.AssignMethodNames(mixed, new HashSet<(string, bool)>());
        Assert.Equal("GetRank", mixedNames[mixed[0]]);
        Assert.Equal("GetRank", mixedNames[mixed[1]]);

        // A name the other kind holds does not take a former spelling away: a void instance `rank()`
        // keeps `Rank(this …)`, and the static `rank() -> Int`, now `GetRank()`, still forwards from
        // `Rank()`, which coexists with it as it did before.
        var mixedDecl = CreateGenericEnumDecl("Wrapper", "T");
        mixedDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "rank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int"), isStatic: true));
        mixedDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "rank", "TestModule.ConcreteA", TupleTypeSpec.Empty, isStatic: false));
        var (mixedOutput, _) = RunEmitter(mixedDecl);
        Assert.Contains("public static void Rank(this Wrapper<TestModule.ConcreteA> self)", mixedOutput);
        Assert.Contains("public static nint Rank() => GetRank();", mixedOutput);
    }

    /// <summary>
    /// A static property binds as a C# property of its own name, so a static method's obsolete
    /// former spelling never declares that name a second time.
    /// </summary>
    [Fact]
    public void EmitConstrainedExtensions_StaticPropertyName_IsNotTakenByAForwarder()
    {
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.Properties.Add(CreateStaticPropertyWithConstraint(
            "Rank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int32")));
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "rank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int"), isStatic: true));

        var (csOutput, _) = RunEmitter(enumDecl);

        Assert.Contains("public static int Rank", csOutput);
        Assert.Contains("public static nint GetRank()", csOutput);
        Assert.DoesNotContain("Rank() => GetRank()", csOutput);
    }

    /// <summary>
    /// The shared rule steps a method around one property's name (<c>rank()</c> beside a
    /// <c>getRank</c> property becomes <c>GetRankMethod</c>); when a second property holds that name
    /// too, the method keeps its own spelling instead of declaring the name twice.
    /// </summary>
    [Fact]
    public void EmitConstrainedExtensions_SharedNameHeldByASecondProperty_KeepsTheMethodsOwnName()
    {
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.Properties.Add(CreateStaticPropertyWithConstraint(
            "getRank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int32")));
        enumDecl.Properties.Add(CreateStaticPropertyWithConstraint(
            "getRankMethod", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int32")));
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "rank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int"), isStatic: true));

        var (csOutput, _) = RunEmitter(enumDecl);

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(csOutput, @"\bGetRankMethod\b"));
        Assert.Contains("public static nint Rank()", csOutput);
        Assert.DoesNotContain("Obsolete", csOutput);
    }

    /// <summary>
    /// A property the extension class does not emit owns no name: an instance method beside it keeps
    /// its former spelling as a forwarder.
    /// </summary>
    [Fact]
    public void EmitConstrainedExtensions_UnemittedPropertyName_DoesNotBlockAForwarder()
    {
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.Properties.Add(CreateStaticPropertyWithConstraint(
            "rank", "TestModule.ConcreteA",
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int"), new NamedTypeSpec("Swift.Int") })));
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "rank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int"), isStatic: false));

        var (csOutput, _) = RunEmitter(enumDecl);

        Assert.Contains("public static nint GetRank(this Wrapper<TestModule.ConcreteA> self)", csOutput);
        Assert.Contains("public static nint Rank(this Wrapper<TestModule.ConcreteA> self) => GetRank(self);", csOutput);
    }

    /// <summary>
    /// An instance property's accessor holds its name for instance methods only: a static method
    /// whose shared rename (<c>GetRankMethod</c>) a static property holds falls back to its own
    /// spelling, <c>GetRank()</c>, which coexists with the accessor <c>GetRank(this …)</c>.
    /// </summary>
    [Fact]
    public void EmitConstrainedExtensions_InstanceAccessorName_DoesNotBlockAStaticMethod()
    {
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.Properties.Add(CreatePropertyWithConstraint(
            "rank", "TestModule.ConcreteA", returnTypeSpec: new NamedTypeSpec("Swift.Int32")));
        enumDecl.Properties.Add(CreateStaticPropertyWithConstraint(
            "getRankMethod", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int32")));
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "getRank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int"), isStatic: true));

        var (csOutput, _) = RunEmitter(enumDecl);

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(csOutput, @"\bGetRankMethod\b"));
        Assert.Contains("public static int GetRank(this Wrapper<TestModule.ConcreteA> self)", csOutput);
        Assert.Contains("public static nint GetRank()", csOutput);
    }

    /// <summary>
    /// A method the emitter refuses (here an unsupported tuple return) holds no name, so it does not
    /// take a former spelling away from a sibling that binds.
    /// </summary>
    [Fact]
    public void EmitConstrainedExtensions_RefusedMethod_DoesNotBlockAForwarder()
    {
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "Rank", "TestModule.ConcreteA",
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int"), new NamedTypeSpec("Swift.Int") }), isStatic: false));
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            "rank", "TestModule.ConcreteA", new NamedTypeSpec("Swift.Int"), isStatic: false));

        var (csOutput, _) = RunEmitter(enumDecl);

        Assert.Contains("// Unsupported: method 'Rank'", csOutput);
        Assert.Contains("public static nint GetRank(this Wrapper<TestModule.ConcreteA> self)", csOutput);
        Assert.Contains("public static nint Rank(this Wrapper<TestModule.ConcreteA> self) => GetRank(self);", csOutput);
    }

    // ==================== Method test helpers ====================

    private static MethodDecl CreateMethodWithConcreteConstraint(
        string name, string concreteType, TypeSpec returnTypeSpec, bool isStatic = true)
    {
        var conformance = new GenericParameterConformance(
            new[] { "τ_0_0" },
            SwiftTypeName.FromModuleQualifiedName(concreteType),
            ConformanceKind.ConcreteType);

        return new MethodDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            MangledName = $"$s10TestModule7WrapperO{name}",
            MethodType = isStatic ? MethodType.Static : MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "T", new List<GenericParameterConformance> { conformance }, new())
            },
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    Name = "",
                    ParentDecl = null,
                    ModuleDecl = null,
                    SwiftTypeSpec = returnTypeSpec,
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                },
            },
            AvailabilityAnnotations = null,
        };
    }

    private static MethodDecl CreateMethodWithProtocolConstraint(string name, string protocolType)
    {
        var conformance = new GenericParameterConformance(
            new[] { "τ_0_0" },
            SwiftTypeName.FromModuleQualifiedName(protocolType),
            ConformanceKind.Protocol);

        return new MethodDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            MangledName = $"$s10TestModule7WrapperO{name}",
            MethodType = MethodType.Static,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "T", new List<GenericParameterConformance> { conformance }, new())
            },
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    Name = "",
                    ParentDecl = null,
                    ModuleDecl = null,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                },
            },
            AvailabilityAnnotations = null,
        };
    }

    private static MethodDecl CreateUnconstrainedMethod(string name, bool isStatic = true)
    {
        return new MethodDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            MangledName = $"$s10TestModule7WrapperO{name}",
            MethodType = isStatic ? MethodType.Static : MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "T", new(), new())
            },
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    Name = "",
                    ParentDecl = null,
                    ModuleDecl = null,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                },
            },
            AvailabilityAnnotations = null,
        };
    }

    private static PropertyDecl CreateOpenGenericReturnProperty(
        string name, TypeSpec returnTypeSpec, bool isStatic)
    {
        // Open-generic-return properties live on the *unconstrained* base
        // extension — getter has no same-type constraint on its generic params.
        var getterMethod = new MethodDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            MangledName = $"$s10TestModule7WrapperO{name}",
            MethodType = isStatic ? MethodType.Static : MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "T", new(), new()) // no constraints
            },
            CSSignature = new List<ArgumentDecl>(),
            AvailabilityAnnotations = null,
        };

        return new PropertyDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeSpec = returnTypeSpec,
            HasStorage = false,
            IsStatic = isStatic,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            AvailabilityAnnotations = null,
        };
    }

    /// <summary>
    /// Run the emitter end-to-end on a pre-built generic enum and return the
    /// captured C# + Swift output. Centralizes the IO + logger plumbing for
    /// emission tests that need to add methods / open-generic-return properties
    /// rather than the single-property shape covered by <see cref="EmitForGenericEnumWithProperty"/>.
    /// </summary>
    private static (string csOutput, string swiftOutput) RunEmitter(TypeDecl typeDecl)
    {
        var tdb = BuildEmissionTypeDatabase(extraTypes: null);

        var csSw = new StringWriter();
        var csWriter = new CSharpWriter(csSw);
        var swiftSw = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftSw);
        var emissionContext = new ModuleEmissionContext();
        ILogger logger = NullLogger<ConstrainedExtensionEmitterTests>.Instance;

        ConstrainedExtensionEmitter.EmitConstrainedExtensions(
            csWriter, swiftWriter, typeDecl, tdb, emissionContext, logger);

        return (csSw.ToString(), swiftSw.ToString());
    }

    /// <summary>
    /// Emit a generic enum with a single constrained-extension *method* under
    /// `where T == TestModule.ConcreteA`. Mirrors <see cref="EmitForGenericEnumWithProperty"/>
    /// but for the method-extension surface.
    /// </summary>
    private static (string csOutput, string swiftOutput) EmitForGenericEnumWithMethod(
        string methodName,
        TypeSpec returnTypeSpec,
        bool isStatic)
    {
        var enumDecl = CreateGenericEnumDecl("Wrapper", "T");
        enumDecl.Methods.Add(CreateMethodWithConcreteConstraint(
            methodName, "TestModule.ConcreteA", returnTypeSpec, isStatic));

        return RunEmitter(enumDecl);
    }
}
