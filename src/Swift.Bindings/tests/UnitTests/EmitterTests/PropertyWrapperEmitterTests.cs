// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for PropertyWrapperEmitter: per-property @_cdecl wrappers that route
/// property getter/setter P/Invokes through C calling convention to avoid CallConvSwift crashes.
/// </summary>
public class PropertyWrapperEmitterTests
{
    #region ShouldEmitWrapper Guard Tests

    [Fact]
    public void ShouldEmitWrapper_NoAsyncLibraryName_ReturnsFalse()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        // AsyncLibraryName is null — not in xcframework mode

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var (propertyDecl, env) = CreatePropertyAndEnv("name", new NamedTypeSpec("Swift.Int"), parentDecl, moduleDecl, typeDb);

        Assert.False(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void EvaluateWrapperEligibility_ThrowingGetter_NonGenericParent_IsWrappable()
    {
        // A synchronous `get throws` on an ordinary parent IS wrappable: the wrapper declares an
        // errorOut pointer, wraps the read in do/catch and retains the thrown error into it, and
        // the managed side declares the matching `out IntPtr errorPtr`. Before that shape existed
        // the gate declined here and the member fell through to a direct CallConvSwift P/Invoke —
        // ABI-correct, but carrying an untyped SwiftSelf that Mono full-AOT can clobber.
        var (moduleDecl, typeDb) = CreateTestEnvironment("RiskyProp");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("RiskyProp", moduleDecl);
        var getterMethod = CreateAccessorMethod("getter:risky", isGetter: true, parentDecl, moduleDecl);
        getterMethod.Throws = true;
        var propertyDecl = new PropertyDecl
        {
            Name = "risky",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = false,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };
        var env = new MethodEnvironment(getterMethod, typeDb);

        Assert.True(PropertyWrapperEmitter.EvaluateWrapperEligibility(propertyDecl, env).IsWrappable);
        Assert.Null(PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));
    }

    [Fact]
    public void EvaluateWrapperEligibility_ThrowingGetter_GenericParent_RejectedWithSwiftbind107()
    {
        // The generic-parent getter is a different wrapper: its body lives in a conformance
        // extension behind a private protocol requirement, reached through a trampoline. The
        // throwing shape would have to be threaded through the requirement and the trampoline
        // too, and neither emits it — so this parent kind still declines. Declining is not
        // dropping: emission falls through to a direct CallConvSwift P/Invoke, which is
        // ABI-correct for a synchronous throwing getter. The rejection must keep the stable
        // SWIFTBIND107 diagnostic so the fall-through stays nameable in the emission histogram
        // and the binding report rather than landing in an anonymous bucket.
        var (moduleDecl, typeDb) = CreateTestEnvironment("RiskyBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("RiskyBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var getterMethod = CreateAccessorMethod("getter:risky", isGetter: true, parentDecl, moduleDecl);
        getterMethod.Throws = true;
        var propertyDecl = new PropertyDecl
        {
            Name = "risky",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = false,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };
        var env = new MethodEnvironment(getterMethod, typeDb);

        Assert.False(PropertyWrapperEmitter.EvaluateWrapperEligibility(propertyDecl, env).IsWrappable);
        Assert.Contains("SWIFTBIND107", PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));
    }

    [Fact]
    public void EvaluateWrapperEligibility_NonThrowingGetter_SameShape_IsWrappable()
    {
        // Positive control: the IDENTICAL property with a non-throwing getter IS wrappable, so the
        // rejection above is attributable specifically to `Throws`, not to some unrelated gate.
        // "Identical" has to include the parent: the rejection is narrowed to generic parents, so a
        // control on a plain class would pass for the wrong reason and stop isolating `Throws`.
        var (moduleDecl, typeDb) = CreateTestEnvironment("RiskyProp");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("RiskyProp", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var getterMethod = CreateAccessorMethod("getter:safe", isGetter: true, parentDecl, moduleDecl);
        getterMethod.Throws = false;
        var propertyDecl = new PropertyDecl
        {
            Name = "safe",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = false,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };
        var env = new MethodEnvironment(getterMethod, typeDb);

        Assert.True(PropertyWrapperEmitter.EvaluateWrapperEligibility(propertyDecl, env).IsWrappable);
        Assert.Null(PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericStructParent_ConcreteProperty_ReturnsTrue()
    {
        // Generic struct parent with a concrete property type. This used to be declined on the
        // theory that the property might come from a constrained extension whose requirements the
        // wrapper's unconditional conformance could not satisfy. That is a real hazard but a much
        // narrower one, and it is now decided by asking the question directly
        // (MemberNarrowsParentGenericSignature) instead of refusing every concrete-typed member.
        // Refusing them all left each one on a direct CallConvSwift P/Invoke, carrying the
        // untyped SwiftSelf that Mono full-AOT can clobber.
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var (propertyDecl, env) = CreatePropertyAndEnv("value", new NamedTypeSpec("Swift.Int"), parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericEnumParent_ConcreteProperty_ReturnsTrue()
    {
        // Nothing in the generic static-dispatch wrapper is struct- or class-specific: it
        // reconstructs the parent's bound metatype and calls through a private protocol
        // requirement, which an enum satisfies exactly as a struct does. The gate must not
        // silently exclude enums — an excluded generic enum keeps the direct CallConvSwift
        // path and with it the Mono full-AOT hazard the wrapper exists to remove.
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericOutcome");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateGenericEnumDecl("GenericOutcome", moduleDecl);
        var (propertyDecl, env) = CreatePropertyAndEnv("isSuccess", new NamedTypeSpec("Swift.Bool"), parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericStructParent_CollectionConformer_ArrayOfT_ReturnsTrue()
    {
        // Generic struct parent that conforms to Swift.Collection, with a property typed
        // `Array<T>` (MusicKit `MusicItemCollection<TMusicItemType>.items` shape). The
        // Collection-family widening in CanEmitGenericClassPropertyWrapper routes this
        // getter through the @_cdecl static-dispatch wrapper instead of direct
        // CallConvSwift — the latter trips Mono Issue 1 (`!ji->async`) on 2+ type-metadata
        // args and SIGSEGVs on NativeAOT's multi-type-parameter generic P/Invoke path.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MusicItemBag");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("MusicItemBag", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "Item", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        parentDecl.Conformances = new List<TypeConformance>
        {
            new(SwiftTypeName.FromModuleQualifiedName("TestModule.MusicItemBag"),
                SwiftTypeName.FromModuleQualifiedName("Swift.Collection"),
                "$s10TestModule12MusicItemBagVyxGSTAAMc")
        };
        var arrayOfT = new NamedTypeSpec("Swift.Array", new[] { new NamedTypeSpec("τ_0_0") });
        var (propertyDecl, env) = CreatePropertyAndEnv("items", arrayOfT, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericStructParent_NonCollectionConformer_ArrayOfT_ReturnsTrue()
    {
        // Same shape as the test above, but the parent struct does NOT conform to any
        // Collection-family protocol. The gate is shape-based — Array<T> on any generic
        // struct routes through the static-dispatch wrapper because the round-trip is
        // proven end-to-end (MusicItemBag<Item>.items / IndexedSeries<Element>.items),
        // and the wrapper renders identically regardless of parent conformance.
        var (moduleDecl, typeDb) = CreateTestEnvironment("CollectibleBag");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("CollectibleBag", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "Item", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var arrayOfT = new NamedTypeSpec("Swift.Array", new[] { new NamedTypeSpec("τ_0_0") });
        var (propertyDecl, env) = CreatePropertyAndEnv("items", arrayOfT, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericStructParent_CollectionConformer_OptionalOfT_ReturnsTrue()
    {
        // `Optional<T>` getter on a generic struct. The wrapper renders via
        // initializeMemory(as: Optional<Item>.self) and the C# side reconstructs through
        // SwiftOptional<TItem> with parent metadata injected at the call site
        // (PInvoke_getMetadata accessor). Proven end-to-end via OptionalGenericHolder<Value>
        // .Stored / .Peek runtime tests on Mono simulator and NativeAOT device.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MusicItemBag");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("MusicItemBag", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "Item", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        parentDecl.Conformances = new List<TypeConformance>
        {
            new(SwiftTypeName.FromModuleQualifiedName("TestModule.MusicItemBag"),
                SwiftTypeName.FromModuleQualifiedName("Swift.Collection"),
                "$s10TestModule12MusicItemBagVyxGSTAAMc")
        };
        var optionalOfT = new NamedTypeSpec("Swift.Optional", new[] { new NamedTypeSpec("τ_0_0") });
        var (propertyDecl, env) = CreatePropertyAndEnv("first", optionalOfT, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericStructParent_OptionalObjCBridgeableContainerProperty_ReturnsTrue()
    {
        // The shared transport classifier recognizes the nullable NSArray pointer, so the
        // generic static-dispatch wrapper and managed call now agree on one direct word.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "GenericBox",
            ("Foundation.URL", TypeRecordFlags.ObjCBridgeable, TypeRecordKind.Struct, null));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";
        // Extra types are registered on TestModule; TryGetTypeRecord keys by SwiftTypeName.Module,
        // so drain the queued Foundation.URL record into its owning module.
        typeDb.AddModuleDatabase(new ModuleTypeDatabase("Foundation", "/tmp/Foundation.dylib"));

        var parentDecl = CreateStructDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var optionalUrlArray = new NamedTypeSpec("Swift.Optional",
            new[] { new NamedTypeSpec("Swift.Array", new[] { new NamedTypeSpec("Foundation.URL") }) });
        var getter = CreateAccessorMethod("getter:urls", isGetter: true, parentDecl, moduleDecl);
        var setter = CreateAccessorMethod("setter:urls", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "urls",
            SwiftTypeSpec = optionalUrlArray,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = getter },
                new SetAccessorDecl { Method = setter }
            },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };
        var getterEnv = new MethodEnvironment(getter, typeDb);
        var setterEnv = new MethodEnvironment(setter, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, getterEnv));
        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, setterEnv));

        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(
            swiftWriter, propertyDecl, "SBW_Get_TestModule_GenericBox_urls", getterEnv, ctx);
        PropertyWrapperEmitter.EmitSwiftSetterWrapper(
            swiftWriter, propertyDecl, "SBW_Set_TestModule_GenericBox_urls", setterEnv, ctx);

        var output = sw.ToString();
        Assert.Contains("-> Swift.UnsafeMutableRawPointer?", output);
        Assert.Contains("Swift.Unmanaged.passRetained", output);
        Assert.Contains("_ newValue: Swift.UnsafeMutableRawPointer?", output);
        Assert.Contains(
            "Swift.Unmanaged<Swift.AnyObject>.fromOpaque($0).takeUnretainedValue() as! Swift.Array<Foundation.URL>",
            output);
        Assert.DoesNotContain("resultPtr", output);
        Assert.DoesNotContain("hasValuePtr", output);
    }

    [Fact]
    public void ShouldEmitWrapper_GenericStructParent_CollectionConformer_DictionaryOfStringT_ReturnsTrue()
    {
        // `Dictionary<String, T>` getter on a generic struct. The static-dispatch gate is
        // admits this exact dictionary composition after the generic value-property fixture
        // proved its typed initialization and replacement ownership path.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MusicItemBag");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("MusicItemBag", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "Item", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        parentDecl.Conformances = new List<TypeConformance>
        {
            new(SwiftTypeName.FromModuleQualifiedName("TestModule.MusicItemBag"),
                SwiftTypeName.FromModuleQualifiedName("Swift.Collection"),
                "$s10TestModule12MusicItemBagVyxGSTAAMc")
        };
        var dictStringT = new NamedTypeSpec("Swift.Dictionary",
            new TypeSpec[] { new NamedTypeSpec("Swift.String"), new NamedTypeSpec("τ_0_0") });
        var (propertyDecl, env) = CreatePropertyAndEnv("byId", dictStringT, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericStructParent_CollectionConformer_UserPairOfT_ReturnsFalse()
    {
        // User-defined `Pair<T>` getter on a generic struct. The static-dispatch gate is
        // narrowed to Optional<T> and Array<T> — shapes with end-to-end runtime evidence.
        // User-defined parameterized shapes render through the same emitter path but
        // aren't validated, so they stay behind the gate.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MusicItemBag");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("MusicItemBag", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "Item", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        parentDecl.Conformances = new List<TypeConformance>
        {
            new(SwiftTypeName.FromModuleQualifiedName("TestModule.MusicItemBag"),
                SwiftTypeName.FromModuleQualifiedName("Swift.Collection"),
                "$s10TestModule12MusicItemBagVyxGSTAAMc")
        };
        var pairOfT = new NamedTypeSpec("TestModule.Pair", new[] { new NamedTypeSpec("τ_0_0") });
        var (propertyDecl, env) = CreatePropertyAndEnv("paired", pairOfT, parentDecl, moduleDecl, typeDb);

        Assert.False(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericStructParent_FrozenBinaryPairOfT_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "GenericBox",
            ("TestModule.GvpPair", TypeRecordFlags.Frozen, TypeRecordKind.Struct));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var pairOfT = new NamedTypeSpec("TestModule.GvpPair", new TypeSpec[]
        {
            new NamedTypeSpec("τ_0_0"),
            new NamedTypeSpec("τ_0_0")
        });
        var (propertyDecl, env) = CreatePropertyAndEnv("pair", pairOfT, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericStructParent_UserCollectionProtocol_ArrayOfT_ReturnsTrue()
    {
        // Parent struct conforms only to a user-defined `Other.Collection`. The shape-based
        // gate doesn't consult parent conformance — Array<T> on any generic struct routes
        // through the static-dispatch wrapper.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MusicItemBag");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("MusicItemBag", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "Item", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        parentDecl.Conformances = new List<TypeConformance>
        {
            new(SwiftTypeName.FromModuleQualifiedName("TestModule.MusicItemBag"),
                SwiftTypeName.FromModuleQualifiedName("Other.Collection"),
                "$s5Other10CollectionMp")
        };
        var arrayOfT = new NamedTypeSpec("Swift.Array", new[] { new NamedTypeSpec("τ_0_0") });
        var (propertyDecl, env) = CreatePropertyAndEnv("items", arrayOfT, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_GenericProperty_ReturnsTrue()
    {
        // Property type references parent's generic param τ_0_0 — now supported via static dispatch
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var (propertyDecl, env) = CreatePropertyAndEnv("value", new NamedTypeSpec("τ_0_0"), parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_StaticProperty_ReturnsTrue()
    {
        // A static accessor on a generic class takes the thick metatype in the self
        // register, which a direct P/Invoke cannot supply — the static-aware GSM
        // getter wrapper (`Self.shared` through the metadata-rebuilt metatype) is the
        // route that carries it.
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var getterMethod = CreateAccessorMethod("getter:shared", isGetter: true, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "shared",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = true,
            IsStatic = true,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };
        var env = new MethodEnvironment(getterMethod, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    // ─────────────────────────────────────────────────────────────────────
    // Wrapper-helper-path fail-closed gates: unresolvable PWT conformances remain
    // blocked. Buffer mode is qualified for generic struct properties; generic
    // class property routing retains its independently bounded contract.
    // ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_TTypedProperty_UnresolvableConformance_ReturnsFalse()
    {
        // T-typed property on a generic class with a Self-requirement constraint.
        // T-typed properties route through EmitGenericStaticGetterWrapper, which
        // calls EmitMetadataAccessorHelperIfNeeded — exactly the path the gate
        // is meant to protect. The wrapper helper would call the dlsym'd Ma
        // symbol with one fewer PWT arg than Swift's actual signature expects,
        // shifting registers and PAC-trapping on arm64e.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "GenericBox",
            ("TestModule.AnyInterpolatable", TypeRecordFlags.HasSelfRequirement, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.AnyInterpolatable"),
                        ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };
        // Property type is τ_0_0 → routes through static dispatch → uses helper.
        var (propertyDecl, env) = CreatePropertyAndEnv(
            "value", new NamedTypeSpec("τ_0_0"), parentDecl, moduleDecl, typeDb);

        Assert.False(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
        Assert.Equal("generic_parent_unresolved_pwt_constraint",
            PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericStructParent_DescriptorBackedPat_ConcreteProperty_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "GenericBag",
            ("TestModule.BagItem", TypeRecordFlags.HasAssociatedTypes, TypeRecordKind.Protocol,
                (string?)null, "$s10TestModule7BagItemMp"));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("GenericBag", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "Item",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.BagItem"),
                        ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };
        var (propertyDecl, env) = CreatePropertyAndEnv(
            "count", new NamedTypeSpec("Swift.Int"), parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericStructParent_PatWithoutDescriptor_ConcreteProperty_ReturnsFalse()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "GenericBag",
            ("TestModule.BagItem", TypeRecordFlags.HasAssociatedTypes, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("GenericBag", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "Item",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.BagItem"),
                        ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };
        var (propertyDecl, env) = CreatePropertyAndEnv(
            "count", new NamedTypeSpec("Swift.Int"), parentDecl, moduleDecl, typeDb);

        Assert.False(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
        Assert.Equal("generic_parent_unresolved_pwt_constraint",
            PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_ConcreteProperty_UnresolvableConformance_ReturnsTrue()
    {
        // Regression: concrete (non-T-typed) properties on generic class parents
        // route through SelfReconstructionEmitter.EmitProtocolCast (instance dispatch) and
        // never call the metadata-accessor helper. The wrapper-helper gates (which guard
        // _sbw_meta_*) MUST NOT reject them, even when the parent has an unresolvable
        // conformance. Same constraint as the test above, just a Swift.Int property.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "GenericBox",
            ("TestModule.AnyInterpolatable", TypeRecordFlags.HasSelfRequirement, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.AnyInterpolatable"),
                        ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };
        var (propertyDecl, env) = CreatePropertyAndEnv(
            "count", new NamedTypeSpec("Swift.Int"), parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_TTypedProperty_AssociatedTypeConformance_ReturnsFalse()
    {
        // Same gate, but for HasAssociatedTypes — also unresolvable on the wrapper
        // side because we can't supply a runtime witness table for it yet.
        // Property type τ_0_0 routes through static dispatch → uses helper → gate fires.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "ViewBag",
            ("TestModule.ViewLike", TypeRecordFlags.HasAssociatedTypes, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("ViewBag", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "V",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.ViewLike"),
                        ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };
        var (propertyDecl, env) = CreatePropertyAndEnv(
            "view", new NamedTypeSpec("τ_0_0"), parentDecl, moduleDecl, typeDb);

        Assert.False(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_ConcreteProperty_AssociatedTypeConformance_ReturnsTrue()
    {
        // Regression: concrete properties on classes with HasAssociatedTypes
        // conformance must NOT be rejected — they use protocol-cast dispatch.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "ViewBag",
            ("TestModule.ViewLike", TypeRecordFlags.HasAssociatedTypes, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("ViewBag", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "V",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.ViewLike"),
                        ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };
        var (propertyDecl, env) = CreatePropertyAndEnv(
            "count", new NamedTypeSpec("Swift.Int"), parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_TTypedProperty_ExceedsRegisterThreshold_ReturnsFalse()
    {
        // 1 metadata + 3 resolvable PWTs = 4 args → exceeds Swift's (metadata + pwt)
        // > 3 register threshold. Generic-class T-property routing retains its independently
        // bounded contract even though generic-struct properties now qualify buffer mode.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "GenericBox",
            ("TestModule.Alpha", TypeRecordFlags.None, TypeRecordKind.Protocol),
            ("TestModule.Beta",  TypeRecordFlags.None, TypeRecordKind.Protocol),
            ("TestModule.Gamma", TypeRecordFlags.None, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.Alpha"),
                        ConformanceKind.Protocol),
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.Beta"),
                        ConformanceKind.Protocol),
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.Gamma"),
                        ConformanceKind.Protocol),
                },
                new List<GenericParameterConformance>())
        };
        var (propertyDecl, env) = CreatePropertyAndEnv(
            "value", new NamedTypeSpec("τ_0_0"), parentDecl, moduleDecl, typeDb);

        Assert.False(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
        Assert.Equal("generic_parent_metadata_buffer_mode",
            PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));
    }

    [Fact]
    public void EmitSwiftGetterWrapper_GenericStructParent_BufferMode_UsesPackedMaAndCdeclAbi()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Quad");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";
        var parentDecl = CreateStructDecl("Quad", moduleDecl);
        parentDecl.GenericParameters = Enumerable.Range(0, 4)
            .Select(i => new GenericArgumentDecl(
                $"τ_0_{i}", $"T{i}",
                new List<GenericParameterConformance>(),
                new List<GenericParameterConformance>()))
            .ToList();
        var (propertyDecl, env) = CreatePropertyAndEnv(
            "first", new NamedTypeSpec("τ_0_0"), parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));

        var output = new StringWriter();

        PropertyWrapperEmitter.EmitSwiftGetterWrapper(
            new SwiftWriter(output), propertyDecl,
            "SBW_Get_TestModule_Quad_first", env, new ModuleEmissionContext());

        var swift = output.ToString();
        Assert.Contains("let arguments: [Swift.UnsafeRawPointer] = [t0, t1, t2, t3]", swift);
        Assert.Contains("@convention(thin) (Swift.Int, Swift.UnsafeRawPointer)", swift);
        var signature = swift.Split('\n').First(line => line.Contains("public func _sbw_get_first_"));
        Assert.True(signature.IndexOf("_metadata0", StringComparison.Ordinal) < signature.IndexOf("self_", StringComparison.Ordinal));
        Assert.Contains("_metadata3: Swift.UnsafeRawPointer", signature);
    }

    [Fact]
    public void EmitSwiftGetterWrapper_GenericStructParent_TwoMetadataTwoPwts_PacksExactVector()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "Pair",
            ("TestModule.Describable", TypeRecordFlags.None, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";
        var describable = SwiftTypeName.FromModuleQualifiedName("TestModule.Describable");
        var parentDecl = CreateStructDecl("Pair", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "K",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" }, describable, ConformanceKind.Protocol),
                },
                new List<GenericParameterConformance>()),
            new("τ_0_1", "V",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_1" }, describable, ConformanceKind.Protocol),
                },
                new List<GenericParameterConformance>()),
        };
        var (propertyDecl, env) = CreatePropertyAndEnv(
            "first", new NamedTypeSpec("τ_0_0"), parentDecl, moduleDecl, typeDb);
        var output = new StringWriter();

        PropertyWrapperEmitter.EmitSwiftGetterWrapper(
            new SwiftWriter(output), propertyDecl,
            "SBW_Get_TestModule_Pair_first", env, new ModuleEmissionContext());

        var swift = output.ToString();
        Assert.Contains("let arguments: [Swift.UnsafeRawPointer] = [t0, t1, pwt0, pwt1]", swift);
        Assert.Contains("typealias _Fn = @convention(thin) (Swift.Int, Swift.UnsafeRawPointer)", swift);
        Assert.Contains(
            "_ _metadata0: Swift.UnsafeRawPointer, _ _metadata1: Swift.UnsafeRawPointer, " +
            "_ _pwt0: Swift.UnsafeRawPointer, _ _pwt1: Swift.UnsafeRawPointer, _ self_: Swift.UnsafeRawPointer",
            swift.Split('\n').Single(line => line.Contains("public func _sbw_get_first_", StringComparison.Ordinal)));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_ConcreteProperty_ExceedsRegisterThreshold_ReturnsTrue()
    {
        // Regression: concrete properties on a constrained generic class that
        // would otherwise trip the buffer-mode threshold. The instance protocol-cast
        // path doesn't use the helper, so the gate must NOT fire.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "GenericBox",
            ("TestModule.Alpha", TypeRecordFlags.None, TypeRecordKind.Protocol),
            ("TestModule.Beta",  TypeRecordFlags.None, TypeRecordKind.Protocol),
            ("TestModule.Gamma", TypeRecordFlags.None, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.Alpha"),
                        ConformanceKind.Protocol),
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.Beta"),
                        ConformanceKind.Protocol),
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.Gamma"),
                        ConformanceKind.Protocol),
                },
                new List<GenericParameterConformance>())
        };
        var (propertyDecl, env) = CreatePropertyAndEnv(
            "count", new NamedTypeSpec("Swift.Int"), parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_AtRegisterThreshold_ReturnsTrue()
    {
        // 1 metadata + 2 resolvable PWTs = 3 args → AT the threshold (not exceeding).
        // The thin Ma signature is correct here, so the wrapper-helper path is allowed.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "GenericBox",
            ("TestModule.Alpha", TypeRecordFlags.None, TypeRecordKind.Protocol),
            ("TestModule.Beta",  TypeRecordFlags.None, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.Alpha"),
                        ConformanceKind.Protocol),
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.Beta"),
                        ConformanceKind.Protocol),
                },
                new List<GenericParameterConformance>())
        };
        var (propertyDecl, env) = CreatePropertyAndEnv(
            "value", new NamedTypeSpec("τ_0_0"), parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ClosureProperty_ReadOnlyAccessorIsEligibleWithoutRejection()
    {
        // Read-only direct closure properties are supported via resultPtr + invoke thunk pattern
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int") }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var (propertyDecl, env) = CreatePropertyAndEnv("handler", closureType, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));

        Assert.Null(PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));
    }

    [Fact]
    public void ClosureProperty_WritableClassAccessorIsEligibleWithoutRejection()
    {
        // A stored direct closure on a nongeneric class uses the same func-ptr/context adapter as
        // the optional setter; only the optional form admits nil.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int") }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var getterMethod = CreateAccessorMethod("getter:handler", isGetter: true, parentDecl, moduleDecl);
        var setterMethod = CreateAccessorMethod("setter:handler", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "handler",
            SwiftTypeSpec = closureType,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = getterMethod },
                new SetAccessorDecl { Method = setterMethod }
            },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));

        Assert.Null(PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));

        Assert.True(PropertyWrapperEmitter.EvaluateWrapperEligibility(propertyDecl, env).IsWrappable);
        Assert.Null(PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));
    }

    [Fact]
    public void ClosureProperty_OptionalAccessorIsEligibleWithoutRejection()
    {
        // Optional<Closure> properties ARE allowed — getter routes through IndirectResult buffer
        // with null check via FunctionPointer == IntPtr.Zero (extra-inhabitant encoding).
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int32") }),
            new NamedTypeSpec("Swift.Bool"));
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));
        var optionalClosureType = new NamedTypeSpec("Swift.Optional");
        optionalClosureType.GenericParameters.Add(closureType);

        var (propertyDecl, env) = CreatePropertyAndEnv("onComplete", optionalClosureType, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));

        Assert.Null(PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));
    }

    [Fact]
    public void GetCdeclReturnMapping_OptionalClosure_IndirectResult()
    {
        // Optional<Closure> returns must use IndirectResult — written to resultPtr buffer
        var (_, typeDb) = CreateTestEnvironment("MyType");

        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int32") }),
            new NamedTypeSpec("Swift.Bool"));
        var optionalClosureType = new NamedTypeSpec("Swift.Optional");
        optionalClosureType.GenericParameters.Add(closureType);

        var (mapping, needsResultPtr) = CdeclReturnMapping.Classify(optionalClosureType, typeDb);

        Assert.Equal("Swift.Void", mapping.CdeclReturnType);
        Assert.Equal(CdeclReturnKind.IndirectResult, mapping.Kind);
        Assert.True(needsResultPtr);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetRejectionReason_DirectClosure_WritableStructOrGenericClass_RemainsRejected(bool genericClass)
    {
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int") }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var (_, _, propertyDecl, env, _) = CreateSetterTestSetup(
            "handler", closureType, isClass: genericClass);
        if (genericClass)
        {
            ((ClassDecl)propertyDecl.ParentDecl!).GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
            };
        }

        Assert.False(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
        Assert.Equal("direct_closure_setter", PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_AsyncProperty_ReturnsFalse()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var getterMethod = CreateAccessorMethod("getter:name", isGetter: true, parentDecl, moduleDecl);
        getterMethod.IsAsync = true;

        var propertyDecl = new PropertyDecl
        {
            Name = "name",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        Assert.False(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_ProtocolExistentialProperty_ReturnsTrue()
    {
        // Existential properties are now supported in @_cdecl wrappers via indirect result pointer
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.DataCaching", TypeRecordFlags.None, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var protocolListSpec = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.DataCaching") });
        var (propertyDecl, env) = CreatePropertyAndEnv("cache", protocolListSpec, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_NonCopyableStructParent_ReturnsTrue()
    {
        // Noncopyable types now get @_cdecl wrappers with borrowing pointer semantics
        var (moduleDecl, typeDb) = CreateTestEnvironment("MoveOnly");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("MoveOnly", moduleDecl);
        // Non-copyable: has Escapable but NOT Copyable
        parentDecl.Conformances = new List<TypeConformance>
        {
            new(SwiftTypeName.FromModuleQualifiedName("TestModule.MoveOnly"),
                SwiftTypeName.FromModuleQualifiedName("Swift.Escapable"),
                "$s10TestModule8MoveOnlyVACSWAAMc")
        };
        var (propertyDecl, env) = CreatePropertyAndEnv("value", new NamedTypeSpec("Swift.Int"), parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitPropertyWrapper_MetatypeProperty_ReturnsFalse()
    {
        // S2: Property wrapper emission also gates metatypes
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var (propertyDecl, env) = CreatePropertyAndEnv("myType", new NamedTypeSpec("Any.Type"), parentDecl, moduleDecl, typeDb);

        Assert.False(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitPropertyWrapper_OptionalMetatypeProperty_ReturnsFalse()
    {
        // Bug-2 pin: an Optional<AnyClass.Type> property used to slip past
        // the bare-metatype gate at PropertyWrapperEmitter.ShouldEmitWrapper line 62 and then
        // hit the protocol-existential branch (line 110) — IsProtocolExistentialType returned
        // true via MetatypeStrategy resolving the inner metatype to the AnyType record
        // (Kind=Protocol). The wrapper would emit "(any AnyClass.Type).self" which is invalid
        // Swift. The fix routes the gate through IsMetatypeTypeIncludingOptional so the
        // property is rejected up front and never reaches wrapper emission.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optAnyClass = new NamedTypeSpec("Swift.Optional");
        optAnyClass.GenericParameters.Add(new NamedTypeSpec("AnyClass.Type"));
        var (propertyDecl, env) = CreatePropertyAndEnv("classRef", optAnyClass, parentDecl, moduleDecl, typeDb);

        Assert.False(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitPropertyWrapper_InternalProperty_ReturnsFalse()
    {
        // S4: PropertyWrapperEmitter also gates internal properties
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var getterMethod = CreateAccessorMethod("getter:internalProp", isGetter: true, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "internalProp",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = true,
            IsStatic = false,
            IsModuleInternal = true,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        Assert.False(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    #endregion

    #region Per-Accessor Direct Closure Setter Gate

    [Fact]
    public void EvaluateWrapperEligibility_DirectClosure_GetAccessor_NotRejectedWithDirectClosureSetter()
    {
        // Gate 3a is the SETTER: CdeclParamMapper has no inbound closure reconstruction, so a
        // sibling getter is the same IndirectResult + invoke-thunk shape as a read-only closure
        // getter and is not refused for a reason that describes the setter.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int") }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var getterMethod = CreateAccessorMethod("getter:handler", isGetter: true, parentDecl, moduleDecl);
        var setterMethod = CreateAccessorMethod("setter:handler", isGetter: false, parentDecl, moduleDecl);
        var getter = new GetAccessorDecl { Method = getterMethod };
        var setter = new SetAccessorDecl { Method = setterMethod };
        var propertyDecl = new PropertyDecl
        {
            Name = "handler",
            SwiftTypeSpec = closureType,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { getter, setter },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };
        var env = new MethodEnvironment(getterMethod, typeDb);

        Assert.True(PropertyWrapperEmitter.EvaluateWrapperEligibility(propertyDecl, env, getter).IsWrappable);
        Assert.NotEqual("direct_closure_setter", PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env, getter));
        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env, getter));
    }

    [Fact]
    public void EvaluateWrapperEligibility_DirectClosure_SetAccessor_IsWrappableForNongenericClass()
    {
        // The setter of a direct closure property now reconstructs from funcPtr + context using
        // the same escaping adapter as Optional<Closure>.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int") }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var getterMethod = CreateAccessorMethod("getter:handler", isGetter: true, parentDecl, moduleDecl);
        var setterMethod = CreateAccessorMethod("setter:handler", isGetter: false, parentDecl, moduleDecl);
        var getter = new GetAccessorDecl { Method = getterMethod };
        var setter = new SetAccessorDecl { Method = setterMethod };
        var propertyDecl = new PropertyDecl
        {
            Name = "handler",
            SwiftTypeSpec = closureType,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { getter, setter },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };
        var env = new MethodEnvironment(setterMethod, typeDb);

        Assert.True(PropertyWrapperEmitter.EvaluateWrapperEligibility(propertyDecl, env, setter).IsWrappable);
        Assert.Null(PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env, setter));
        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env, setter));
    }

    [Fact]
    public void EvaluateWrapperEligibility_DirectClosure_ReadOnlyGetAccessor_NotRejectedWithDirectClosureSetter()
    {
        // A read-only closure property has no setter for gate 3a to fire on, so passing its
        // GetAccessorDecl is the same as the property-wide answer: IndirectResult + invoke thunk.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int") }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var (propertyDecl, env) = CreatePropertyAndEnv("handler", closureType, parentDecl, moduleDecl, typeDb);
        var getter = propertyDecl.Accessors.OfType<GetAccessorDecl>().Single();

        Assert.True(PropertyWrapperEmitter.EvaluateWrapperEligibility(propertyDecl, env, getter).IsWrappable);
        Assert.NotEqual("direct_closure_setter", PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env, getter));
    }

    [Fact]
    public void EvaluateWrapperEligibility_OptionalClosureTupleResult_SetterRejected_GetterStillWrappable()
    {
        // The setter's C-callable adapter cannot return a tuple, so the setter is refused the
        // wrapper. The getter builds no adapter, and the wrapper is the only route that carries the
        // invoke thunk, so the setter's limitation must not push the getter off it.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";
        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var (propertyDecl, getter, setter) = CreateSettableProperty(
            "pairMaker", OptionalOf(IntToIntPairClosure()), parentDecl, moduleDecl);

        var getterEnv = new MethodEnvironment(getter.Method, typeDb);
        var setterEnv = new MethodEnvironment(setter.Method, typeDb);

        Assert.True(PropertyWrapperEmitter.EvaluateWrapperEligibility(propertyDecl, getterEnv, getter).IsWrappable);
        Assert.Equal("optional_closure_not_cdecl_compatible",
            PropertyWrapperEmitter.GetRejectionReason(propertyDecl, setterEnv, setter));
        // Asked about the property as a whole, the stricter accessor answers.
        Assert.Equal("optional_closure_not_cdecl_compatible",
            PropertyWrapperEmitter.GetRejectionReason(propertyDecl, getterEnv));
    }

    [Fact]
    public void GetClosureGetterRefusal_WrappableGetterWithThunkShape_IsNull()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";
        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var closure = IntToIntPairClosure();
        var (propertyDecl, _, _) = CreateSettableProperty("pairMaker", OptionalOf(closure), parentDecl, moduleDecl);

        Assert.Null(PropertyWrapperEmitter.GetClosureGetterRefusal(
            propertyDecl, closure, typeDb, new ClosureHandler(typeDb)));
    }

    [Fact]
    public void GetClosureGetterRefusal_GetterWithoutWrapper_IsRefused()
    {
        // No wrapper library: the getter would fall to the direct Swift-convention route, which
        // returns the closure at its natural abstraction with no invoke thunk to call it through.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var closure = IntToIntPairClosure();
        var (propertyDecl, _, _) = CreateSettableProperty("pairMaker", OptionalOf(closure), parentDecl, moduleDecl);

        var refusal = PropertyWrapperEmitter.GetClosureGetterRefusal(
            propertyDecl, closure, typeDb, new ClosureHandler(typeDb));

        Assert.NotNull(refusal);
        Assert.Contains("no @_cdecl wrapper", refusal);
    }

    [Fact]
    public void GetClosureGetterRefusal_ShapeWithoutThunk_ReportsTheThunkRefusal()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";
        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var closure = new ClosureTypeSpec(TupleTypeSpec.Empty, new NamedTypeSpec("Swift.Int")) { IsAsync = true };
        var (propertyDecl, _, _) = CreateSettableProperty("counter", OptionalOf(closure), parentDecl, moduleDecl);
        var closureHandler = new ClosureHandler(typeDb);

        var expected = ClosureEmitter.GetInvokeThunkRefusal(closure, closureHandler);
        Assert.NotNull(expected);
        Assert.Equal(expected, PropertyWrapperEmitter.GetClosureGetterRefusal(propertyDecl, closure, typeDb, closureHandler));
    }

    private static ClosureTypeSpec IntToIntPairClosure()
        => new(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int") }),
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int"), new NamedTypeSpec("Swift.Int") }));

    private static NamedTypeSpec OptionalOf(TypeSpec inner)
        => new("Swift.Optional", inner);

    private static (PropertyDecl property, GetAccessorDecl getter, SetAccessorDecl setter) CreateSettableProperty(
        string name, TypeSpec typeSpec, TypeDecl parentDecl, ModuleDecl moduleDecl)
    {
        var getter = new GetAccessorDecl { Method = CreateAccessorMethod($"getter:{name}", isGetter: true, parentDecl, moduleDecl) };
        var setter = new SetAccessorDecl { Method = CreateAccessorMethod($"setter:{name}", isGetter: false, parentDecl, moduleDecl) };
        var property = new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = typeSpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { getter, setter },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };
        return (property, getter, setter);
    }

    #endregion

    #region Actor Isolation — Stored Immutable Properties Stay Behind The Gate

    [Fact]
    public void EvaluateWrapperEligibility_ActorIsolatedStoredInt32_RejectedWithActorIsolated()
    {
        // Swift makes a stored immutable property of a Sendable type implicitly nonisolated only
        // *within the module that declares it*. The generated @_cdecl wrapper is a separate module
        // that imports the source module, so a nonisolated synchronous read of the property is
        // refused there no matter the property's mutability or the strict-concurrency level. The
        // parent-level gate is therefore the accurate bar for every isolated stored property, and
        // narrowing it per-member costs the member entirely: the wrapper fails to compile and
        // verify-recover withdraws the accessor group rather than falling back to the direct route.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var (propertyDecl, env) = CreatePropertyAndEnv("count", new NamedTypeSpec("Swift.Int32"), parentDecl, moduleDecl, typeDb);
        propertyDecl.IsActorIsolated = true;
        propertyDecl.IsMainActorIsolated = false;

        Assert.False(PropertyWrapperEmitter.EvaluateWrapperEligibility(propertyDecl, env).IsWrappable);
        Assert.Equal("actor_isolated", PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));
    }

    [Fact]
    public void EvaluateWrapperEligibility_ActorIsolatedStoredString_RejectedWithActorIsolated()
    {
        // Same bar for a stored String: unconditional Sendability of the property's type does not
        // make the property readable from a nonisolated context in an importing module.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var (propertyDecl, env) = CreatePropertyAndEnv("name", new NamedTypeSpec("Swift.String"), parentDecl, moduleDecl, typeDb);
        propertyDecl.IsActorIsolated = true;
        propertyDecl.IsMainActorIsolated = false;

        Assert.False(PropertyWrapperEmitter.EvaluateWrapperEligibility(propertyDecl, env).IsWrappable);
        Assert.Equal("actor_isolated", PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));
    }

    #endregion

    #region Symbol Naming Tests

    [Fact]
    public void GetAccessorSymbolName_Getter_CorrectFormat()
    {
        var symbol = PropertyWrapperEmitter.GetAccessorSymbolName("ImagePipeline", "ImageService", "configuration", isGetter: true);
        Assert.Equal("SBW_Get_ImagePipeline_ImageService_configuration", symbol);
    }

    [Fact]
    public void GetAccessorSymbolName_Setter_CorrectFormat()
    {
        var symbol = PropertyWrapperEmitter.GetAccessorSymbolName("ImagePipeline", "ImageService", "configuration", isGetter: false);
        Assert.Equal("SBW_Set_ImagePipeline_ImageService_configuration", symbol);
    }

    [Fact]
    public void GetAccessorSymbolName_NestedType_DotReplacedWithUnderscore()
    {
        var symbol = PropertyWrapperEmitter.GetAccessorSymbolName("ImagePipeline", "ImageService.Configuration", "dataLoader", isGetter: true);
        Assert.Equal("SBW_Get_ImagePipeline_ImageService_Configuration_dataLoader", symbol);
    }

    [Fact]
    public void GetAccessorSymbolName_NestedTypesWithSameLeafName_ProduceDistinctSymbols()
    {
        // Regression: OrderContainer.Status and PaymentContainer.Status both produced
        // SBW_Get_Module_Status_rawValue when only the leaf name was used. The fix passes
        // the module-qualified name (minus the module prefix) so parent types are included.
        var orderSymbol = PropertyWrapperEmitter.GetAccessorSymbolName(
            "SwiftBindingsTestLib", "OrderContainer.Status", "rawValue", isGetter: true);
        var paymentSymbol = PropertyWrapperEmitter.GetAccessorSymbolName(
            "SwiftBindingsTestLib", "PaymentContainer.Status", "rawValue", isGetter: true);

        Assert.Equal("SBW_Get_SwiftBindingsTestLib_OrderContainer_Status_rawValue", orderSymbol);
        Assert.Equal("SBW_Get_SwiftBindingsTestLib_PaymentContainer_Status_rawValue", paymentSymbol);
        Assert.NotEqual(orderSymbol, paymentSymbol);
    }

    [Fact]
    public void GetAccessorSymbolName_UnderscoreSpellingsSharedInAModule_ProduceDistinctSymbols()
    {
        // `Outer.Inner.label`, `Outer_Inner.label` and `Outer.Inner_label` all joined to one
        // symbol when '.' was replaced by '_'. The properties share a type here, so the colliding
        // calls would agree on arity and register widths: only distinct symbols keep them apart.
        var module = SymbolModule(
            ("Outer", new[] { "Inner_label", "plain" }),
            ("Outer.Inner", new[] { "label" }),
            ("Outer_Inner", new[] { "label" }),
            ("Snake_Type", new[] { "user_id" }));

        string Get(string type, string prop)
        {
            var property = FindProperty(module, type, prop);
            Assert.True(property.ParentDecl is TypeDecl);
            return PropertyWrapperEmitter.GetAccessorSymbolName("Mod", type, prop, isGetter: true,
                TypeScopedWrapperSymbol.PropertyDisambiguator(property),
                TypeScopedWrapperSymbol.IsSpellingShared(property));
        }

        var colliding = new[] { Get("Outer.Inner", "label"), Get("Outer_Inner", "label"), Get("Outer", "Inner_label") };
        Assert.Equal(colliding.Length, colliding.Distinct().Count());
        // Every declaration sharing the spelling is suffixed, so the result does not depend on order.
        Assert.All(colliding, symbol => Assert.StartsWith("SBW_Get_Mod_Outer_Inner_label__", symbol));

        // Spellings nothing else in the module shares keep their existing export names, underscores
        // and all.
        Assert.Equal("SBW_Get_Mod_Outer_plain", Get("Outer", "plain"));
        Assert.Equal("SBW_Get_Mod_Snake_Type_user_id", Get("Snake_Type", "user_id"));
    }

    [Theory]
    [InlineData("Outer", "x__DEADBEEF")]
    [InlineData("Outer_", "_0123ABCD")]
    public void GetAccessorSymbolName_SpellingThatEndsLikeASuffixedOne_IsSuffixed(string type, string prop)
    {
        // Every suffixed spelling ends in `__` and eight uppercase hex digits. A kept spelling that
        // ended so could equal another declaration's suffixed one.
        var symbol = PropertyWrapperEmitter.GetAccessorSymbolName("Mod", type, prop, isGetter: true);
        Assert.NotEqual($"SBW_Get_Mod_{type}_{prop}", symbol);
        Assert.StartsWith($"SBW_Get_Mod_{type}_{prop}__", symbol);
    }

    [Theory]
    [InlineData("Outer", "_label")]
    [InlineData("Outer", "label_")]
    [InlineData("Outer", "a__b")]
    [InlineData("_Outer", "label")]
    [InlineData("Outer", "x__deadbeef")]
    public void GetAccessorSymbolName_UnsharedUnderscoreSpelling_KeepsItsExportName(string type, string prop)
    {
        var symbol = PropertyWrapperEmitter.GetAccessorSymbolName("Mod", type, prop, isGetter: true);
        Assert.Equal($"SBW_Get_Mod_{type}_{prop}", symbol);
    }

    [Fact]
    public void GetOptionalTagSymbolName_TypesSharingASpelling_AreDistinct()
    {
        // The tag helper spells a type by its own name, so nested types of the same name meet.
        var module = SymbolModule(
            ("First", Array.Empty<string>()),
            ("First.Status", Array.Empty<string>()),
            ("Second", Array.Empty<string>()),
            ("Second.Status", Array.Empty<string>()),
            ("Outer", Array.Empty<string>()),
            ("Outer.Inner", Array.Empty<string>()),
            ("Lone_Type", Array.Empty<string>()));
        string Tag(string path) => ConstructorWrapperEmitter.GetOptionalTagSymbolName(FindType(module, path));

        Assert.NotEqual(Tag("First.Status"), Tag("Second.Status"));
        Assert.StartsWith("SBW_GetOptionalTag_Mod_Status__", Tag("First.Status"));
        Assert.StartsWith("SBW_GetOptionalTag_Mod_Status__", Tag("Second.Status"));
        // Names nothing else shares keep their existing export names.
        Assert.Equal("SBW_GetOptionalTag_Mod_Inner", Tag("Outer.Inner"));
        Assert.Equal("SBW_GetOptionalTag_Mod_Lone_Type", Tag("Lone_Type"));
    }

    [Fact]
    public void ObjCOverrideAccessorSymbolName_NestedTypesSharingAName_AreDistinct()
    {
        var module = SymbolModule(
            ("First", Array.Empty<string>()),
            ("First.Status", new[] { "label" }),
            ("Second", Array.Empty<string>()),
            ("Second.Status", new[] { "label" }),
            ("Outer", Array.Empty<string>()),
            ("Outer.Inner", new[] { "label" }));
        string Get(string path)
        {
            var property = FindProperty(module, path, "label");
            var type = (TypeDecl)property.ParentDecl!;
            return ObjCOverridePropertyWrapperEmitter.GetAccessorSymbolName("Mod", type.Name, "label", isGetter: true,
                spellingShared: TypeScopedWrapperSymbol.IsSpellingShared(property, byTypeName: true),
                typePath: TypeScopedWrapperSymbol.TypePath(type));
        }

        Assert.NotEqual(Get("First.Status"), Get("Second.Status"));
        Assert.StartsWith("SBSW_Get_Mod_Status_label__", Get("First.Status"));
        Assert.Equal("SBSW_Get_Mod_Inner_label", Get("Outer.Inner"));
    }

    private static ModuleDecl SymbolModule(params (string Path, string[] Properties)[] types)
    {
        var module = new ModuleDecl
        {
            Name = "Mod",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        };
        foreach (var (path, properties) in types.OrderBy(t => t.Path.Count(c => c == '.')))
        {
            var lastDot = path.LastIndexOf('.');
            BaseDecl parent = lastDot < 0 ? module : FindType(module, path.Substring(0, lastDot));
            var type = new StructDecl
            {
                Name = path.Substring(lastDot + 1),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"Mod.{path}"),
                MangledName = "",
                Properties = new List<PropertyDecl>(),
                Methods = new List<MethodDecl>(),
                Types = new List<TypeDecl>(),
                Operators = new List<OperatorDecl>(),
                Subscripts = new List<SubscriptDecl>(),
                GenericParameters = new List<GenericArgumentDecl>(),
                Conformances = new List<TypeConformance>(),
                IsFrozen = false,
                MetadataAccessor = "",
                ParentDecl = parent,
                ModuleDecl = module,
            };
            foreach (var name in properties)
            {
                var property = TestDecls.Property(name, module: "Mod");
                property.ParentDecl = type;
                property.ModuleDecl = module;
                type.Properties.Add(property);
            }
            if (parent is TypeDecl parentType)
                parentType.Types.Add(type);
            else
                module.Types.Add(type);
        }
        return module;
    }

    private static TypeDecl FindType(ModuleDecl module, string path)
    {
        IEnumerable<TypeDecl> All(IEnumerable<TypeDecl> types) => types.SelectMany(t => All(t.Types).Prepend(t));
        return All(module.Types).Single(t => t.SwiftTypeName.ModuleQualifiedName == $"Mod.{path}");
    }

    private static PropertyDecl FindProperty(ModuleDecl module, string path, string name)
        => FindType(module, path).Properties.Single(p => p.Name == name);

    [Fact]
    public void GetAccessorSymbolName_StaticTwinOfInstanceProperty_IsDistinct()
    {
        var instance = PropertyWrapperEmitter.GetAccessorSymbolName("Mod", "Thing", "shared", isGetter: true);
        var staticTwin = PropertyWrapperEmitter.GetAccessorSymbolName("Mod", "Thing", "shared", isGetter: true, disambiguator: "static");

        Assert.Equal("SBW_Get_Mod_Thing_shared", instance);
        Assert.NotEqual(instance, staticTwin);
    }

    [Fact]
    public void GetOptionalTagSymbolName_NestedTypesSharingLeafName_AreDistinct()
    {
        var a = ConstructorWrapperEmitter.GetOptionalTagSymbolName("Mod", "First.Status");
        var b = ConstructorWrapperEmitter.GetOptionalTagSymbolName("Mod", "Second.Status");

        Assert.Equal("SBW_GetOptionalTag_Mod_First_Status", a);
        Assert.NotEqual(a, b);
        Assert.Equal("SBW_GetOptionalTag_Mod_Thing", ConstructorWrapperEmitter.GetOptionalTagSymbolName("Mod", "Thing"));
    }

    [Fact]
    public void GetAccessorSymbolName_LeafNameOnly_WouldCollide()
    {
        // Documents the bug that was fixed: using just the leaf name "Status"
        // would produce identical symbols for different nested types.
        var symbol1 = PropertyWrapperEmitter.GetAccessorSymbolName("Mod", "Status", "rawValue", isGetter: true);
        var symbol2 = PropertyWrapperEmitter.GetAccessorSymbolName("Mod", "Status", "rawValue", isGetter: true);
        Assert.Equal(symbol1, symbol2); // Same input → same output (the bug was in the CALLER)
    }

    #endregion

    #region Getter Wrapper Swift Emission Tests

    [Fact]
    public void NativeIntProperty_ReadsAndWritesThroughDirectCdecl()
    {
        var (swiftWriter, sw, propertyDecl, env, ctx) = CreateGetterTestSetup(
            "count", new NamedTypeSpec("Swift.Int"), isClass: true);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env), "getter");

        var symbol = "SBW_Get_TestModule_MyType_count";
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.Contains("@_cdecl(\"SBW_Get_TestModule_MyType_count\")", output);
        Assert.Contains("-> Swift.Int", output);
        Assert.Contains("let obj = Swift.Unmanaged<TestModule.MyType>.fromOpaque(self_).takeUnretainedValue()", output);
        Assert.Contains("return obj.count", output);

        var (setterWriter, setterText, setterProperty, setterEnv, setterContext) = CreateSetterTestSetup(
            "count", new NamedTypeSpec("Swift.Int"), isClass: true);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(setterProperty, setterEnv), "setter");

        var setterSymbol = "SBW_Set_TestModule_MyType_count";
        PropertyWrapperEmitter.EmitSwiftSetterWrapper(setterWriter, setterProperty, setterSymbol, setterEnv, setterContext);

        var setterOutput = setterText.ToString();
        Assert.Contains("@_cdecl(\"SBW_Set_TestModule_MyType_count\")", setterOutput);
        Assert.Contains("_ newValue: Swift.Int", setterOutput);
        Assert.Contains("obj.count = newValue", setterOutput);
    }

    [Fact]
    public void EmitSwiftGetterWrapper_ThrowingGetter_ClearsErrorBeforeDo()
    {
        var (swiftWriter, sw, propertyDecl, env, ctx) = CreateGetterTestSetup(
            "count", new NamedTypeSpec("Swift.Int"), isClass: true);
        env.MethodDecl.Throws = true;

        PropertyWrapperEmitter.EmitSwiftGetterWrapper(
            swiftWriter, propertyDecl, "SBW_Get_TestModule_MyType_count", env, ctx);

        var output = sw.ToString();
        var clearAt = output.IndexOf("errorOut.pointee = nil", StringComparison.Ordinal);
        var doAt = output.IndexOf("do {", StringComparison.Ordinal);
        var catchAt = output.IndexOf("} catch {", StringComparison.Ordinal);
        Assert.True(clearAt >= 0 && clearAt < doAt && doAt < catchAt,
            $"The property wrapper must clear errorOut before executing Swift code.\n{output}");
        Assert.Equal(2, output.Split("errorOut.pointee", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void BoolProperty_ReadsAndWritesThroughInt8()
    {
        var (swiftWriter, sw, propertyDecl, env, ctx) = CreateGetterTestSetup(
            "isEnabled", new NamedTypeSpec("Swift.Bool"), isClass: true);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env), "getter");

        var symbol = "SBW_Get_TestModule_MyType_isEnabled";
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.Contains("-> Swift.Int8", output);
        Assert.Contains("return obj.isEnabled ? 1 : 0", output);

        var (setterWriter, setterText, setterProperty, setterEnv, setterContext) = CreateSetterTestSetup(
            "isEnabled", new NamedTypeSpec("Swift.Bool"), isClass: true);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(setterProperty, setterEnv), "setter");

        var setterSymbol = "SBW_Set_TestModule_MyType_isEnabled";
        PropertyWrapperEmitter.EmitSwiftSetterWrapper(setterWriter, setterProperty, setterSymbol, setterEnv, setterContext);

        var setterOutput = setterText.ToString();
        Assert.Contains("_ newValue: Swift.Int8", setterOutput);
        Assert.Contains("newValueVal = newValue != 0", setterOutput);
    }

    [Fact]
    public void StringProperty_UsesUtf8SliceForReadAndPointerLengthForWrite()
    {
        var (swiftWriter, sw, propertyDecl, env, ctx) = CreateGetterTestSetup(
            "name", new NamedTypeSpec("Swift.String"), isClass: true);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env), "getter");

        var symbol = "SBW_Get_TestModule_MyType_name";
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        // String returns via resultPtr (@_cdecl can't return Swift structs)
        Assert.Contains("resultPtr: Swift.UnsafeMutableRawPointer", output);
        Assert.DoesNotContain("-> SBW_Utf8Slice", output);
        Assert.Contains("let result = obj.name", output);
        Assert.Contains("let utf8 = Swift.Array(result.utf8)", output);
        Assert.Contains("resultPtr.storeBytes(of: SBW_Utf8Slice(ptr: ptr, len: utf8.count)", output);
        // Also emits the SBW_Utf8Slice struct
        Assert.Contains("@frozen", output);
        Assert.Contains("public struct SBW_Utf8Slice", output);

        var (setterWriter, setterText, setterProperty, setterEnv, setterContext) = CreateSetterTestSetup(
            "name", new NamedTypeSpec("Swift.String"), isClass: true);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(setterProperty, setterEnv), "setter");

        var setterSymbol = "SBW_Set_TestModule_MyType_name";
        PropertyWrapperEmitter.EmitSwiftSetterWrapper(setterWriter, setterProperty, setterSymbol, setterEnv, setterContext);

        var setterOutput = setterText.ToString();
        Assert.Contains("_ utf8Ptr: Swift.UnsafePointer<Swift.UInt8>", setterOutput);
        Assert.Contains("_ utf8Len: Swift.Int", setterOutput);
        Assert.Contains("Swift.String(bytes: Swift.UnsafeBufferPointer(start: utf8Ptr, count: utf8Len), encoding: .utf8)!", setterOutput);
        Assert.Contains("obj.name = newValue", setterOutput);
    }

    [Fact]
    public void EmitSwiftGetterWrapper_SimpleEnum_ReturnsRawValue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.ContentMode", TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, TypeRecordKind.Enum, "Swift.Int"));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var propertySpec = new NamedTypeSpec("TestModule.ContentMode");
        var getterMethod = CreateAccessorMethod("getter:mode", isGetter: true, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "mode",
            SwiftTypeSpec = propertySpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        var symbol = "SBW_Get_TestModule_MyType_mode";
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.Contains("-> Swift.Int", output);
        Assert.Contains("rawValue", output);
    }

    [Fact]
    public void EmitSwiftGetterWrapper_Class_ReturnsUnmanagedPointer()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.ChildObj", TypeRecordFlags.None, TypeRecordKind.Class));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var propertySpec = new NamedTypeSpec("TestModule.ChildObj");
        var getterMethod = CreateAccessorMethod("getter:child", isGetter: true, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "child",
            SwiftTypeSpec = propertySpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        var symbol = "SBW_Get_TestModule_MyType_child";
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.Contains("-> Swift.UnsafeMutableRawPointer", output);
        Assert.Contains("Swift.Unmanaged.passRetained(obj.child as Swift.AnyObject).toOpaque()", output);
    }

    [Fact]
    public void EmitSwiftGetterWrapper_NonFrozenStruct_UsesResultPtr()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Config", TypeRecordFlags.None, TypeRecordKind.Struct));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var propertySpec = new NamedTypeSpec("TestModule.Config");
        var getterMethod = CreateAccessorMethod("getter:config", isGetter: true, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "config",
            SwiftTypeSpec = propertySpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        var symbol = "SBW_Get_TestModule_MyType_config";
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ resultPtr: Swift.UnsafeMutableRawPointer", output);
        Assert.Contains("initializeMemory", output);
        Assert.DoesNotContain("->", output); // void return
    }

    [Fact]
    public void EmitSwiftGetterWrapper_StaticProperty_NoSelfParam()
    {
        var (swiftWriter, sw, propertyDecl, env, ctx) = CreateGetterTestSetup(
            "shared", new NamedTypeSpec("Swift.Int"), isClass: true, isStatic: true);

        var symbol = "SBW_Get_TestModule_MyType_shared";
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.DoesNotContain("self_", output);
        Assert.Contains("TestModule.MyType.shared", output);
    }

    [Fact]
    public void EmitSwiftGetterWrapper_StructProperty_UsesUnsafeRawPointerSelf()
    {
        var (swiftWriter, sw, propertyDecl, env, ctx) = CreateGetterTestSetup(
            "value", new NamedTypeSpec("Swift.Int"), isClass: false);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));

        var symbol = "SBW_Get_TestModule_MyType_value";
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ self_: Swift.UnsafeRawPointer", output);
        Assert.Contains("self_.assumingMemoryBound(to: TestModule.MyType.self).pointee", output);
    }

    [Fact]
    public void EmitSwiftGetterWrapper_MainActorIsolated_HasAnnotationOnCdecl()
    {
        // @MainActor IS propagated to @_cdecl wrappers — Swift 6 requires the caller
        // to share isolation context. @MainActor on @_cdecl is compile-time only.
        var (swiftWriter, sw, propertyDecl, env, ctx) = CreateGetterTestSetup(
            "count", new NamedTypeSpec("Swift.Int"), isClass: true, isMainActorIsolated: true);

        var symbol = "SBW_Get_TestModule_MyType_count";
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.Contains("@MainActor", output);
        Assert.Contains("@_cdecl", output);
    }

    [Fact]
    public void EmitSwiftGetterWrapper_GenericClassParent_EmitsProtocolErasure()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var getterMethod = CreateAccessorMethod("getter:count", isGetter: true, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "count",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));

        var symbol = "SBW_Get_TestModule_GenericBox_count";

        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        // Protocol-based type erasure: protocol with getter
        Assert.Contains("private protocol _SBW_PG_", output);
        Assert.Contains("var count: Swift.Int { get }", output);
        Assert.Contains("extension TestModule.GenericBox:", output);
        // Metadata parameter (accepted but unused)
        Assert.Contains("_ _metadata0: Swift.UnsafeRawPointer", output);
        // Self reconstruction via AnyObject
        Assert.Contains("Swift.Unmanaged<Swift.AnyObject>.fromOpaque(self_).takeUnretainedValue() as! any _SBW_PG_", output);
        // Should NOT use concrete type for self
        Assert.DoesNotContain("Unmanaged<TestModule.GenericBox>", output);
    }

    [Fact]
    public void EmitSwiftGetterWrapper_ConstrainedGenericClassParent_ConcreteProperty_EmitsPwtAfterMetadata()
    {
        // Regression for the property-getter SIGSEGV on constrained-generic classes:
        // when the parent class carries a resolvable protocol conformance (e.g.,
        // `class Box<T: Marker>`), the C# P/Invoke side passes both _metadata0 AND
        // _pwt0 in the Metadata phase. The Swift wrapper signature must absorb both,
        // otherwise the PWT pointer slides into the self_ slot and the wrapper's
        // `Unmanaged.fromOpaque(self_)` cast walks garbage.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "ConstrainedBox",
            ("TestModule.Marker", TypeRecordFlags.None, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("ConstrainedBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.Marker"),
                        ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };
        var getterMethod = CreateAccessorMethod("getter:label", isGetter: true, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "label",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        var symbol = "SBW_Get_TestModule_ConstrainedBox_label";

        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ _metadata0: Swift.UnsafeRawPointer", output);
        Assert.Contains("_ _pwt0: Swift.UnsafeRawPointer", output);
        // PWT must come AFTER metadata and BEFORE self in @_cdecl signature
        var cdeclLine = output.Split('\n').First(l => l.Contains("@_cdecl") || l.Contains("public func _sbw_"));
        // Pick the func signature line specifically — the @_cdecl attribute is on the line above.
        cdeclLine = output.Split('\n').First(l => l.Contains("public func _sbw_get_label_"));
        var metaIdx = cdeclLine.IndexOf("_metadata0");
        var pwtIdx = cdeclLine.IndexOf("_pwt0");
        var selfIdx = cdeclLine.IndexOf("self_");
        Assert.True(metaIdx >= 0 && pwtIdx >= 0 && selfIdx >= 0, $"Expected all three params on the wrapper signature; got: {cdeclLine}");
        Assert.True(metaIdx < pwtIdx, "Metadata must come before PWT");
        Assert.True(pwtIdx < selfIdx, "PWT must come before self_");
    }

    [Fact]
    public void EmitSwiftGetterWrapper_GenericClassParent_TTypedProperty_UsesMetadataAccessorAndCorrectParamOrder()
    {
        // Property type references generic param T — triggers generic static dispatch path.
        // Verifies: (1) _sbw_meta_ helper emitted, (2) metadata params come BEFORE self in @_cdecl.
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericClass");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericClass", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var getterMethod = CreateAccessorMethod("getter:value", isGetter: true, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "value",
            SwiftTypeSpec = new NamedTypeSpec("τ_0_0"),
            HasStorage = true,
            IsStatic = false,
            AvailabilityAnnotations = new List<AvailabilityAnnotation>
            {
                new("iOS", "16.0", null, null, false, false, null, null)
            },
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        var symbol = "SBW_Get_TestModule_GenericClass_value";

        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        // Metadata accessor helper emitted at module scope
        Assert.Contains("_sbw_meta_", output);
        Assert.Contains("dlsym(dlopen(nil, RTLD_LAZY)", output);
        Assert.Contains("Ma", output); // metadata accessor suffix

        // Metatype dispatch uses helper result
        Assert.Contains("unsafeBitCast(parentMeta, to: Any.Type.self)", output);
        Assert.Contains("as! any _SBW_GSPG_", output);
        Assert.Contains("@available(iOS 16.0, *)\nprivate protocol _SBW_GSPG_", output);

        // Parameter ordering: metadata BEFORE self in @_cdecl signature
        var cdeclLine = output.Split('\n').First(l => l.Contains("public func _sbw_get_value_"));
        var metaIdx = cdeclLine.IndexOf("_metadata0");
        var selfIdx = cdeclLine.IndexOf("self_");
        Assert.True(metaIdx < selfIdx, "Metadata param must come before self in @_cdecl signature");
    }

    [Fact]
    public void EmitSwiftGetterWrapper_DecomposedOptionalComplexEnum_EmitsHasValuePattern()
    {
        // Optional<ComplexEnum> getter should use decomposed pattern:
        // separate resultPtr for payload and hasValuePtr for the hasValue flag.
        // This exercises the isDecomposedOptionalGetter branch (PropertyWrapperEmitter line ~220).
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Shape", TypeRecordFlags.None, TypeRecordKind.Enum));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalShapeSpec = MakeOptionalSpec("TestModule.Shape");
        var getterMethod = CreateAccessorMethod("getter:currentShape", isGetter: true, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "currentShape",
            SwiftTypeSpec = optionalShapeSpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        var symbol = "SBW_Get_TestModule_MyType_currentShape";
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        // Decomposed pattern: resultPtr + hasValuePtr parameters
        Assert.Contains("_ resultPtr: Swift.UnsafeMutableRawPointer", output);
        Assert.Contains("_ hasValuePtr: Swift.UnsafeMutableRawPointer", output);
        // Void return (no -> in signature)
        Assert.DoesNotContain("->", output);
        // Some case: writes payload to resultPtr and hasValue=1 to hasValuePtr
        Assert.Contains("if let value = result", output);
        Assert.Contains("resultPtr.initializeMemory(as: TestModule.Shape.self, repeating: value, count: 1)", output);
        Assert.Contains("hasValuePtr.storeBytes(of: Swift.Int8(1), as: Swift.Int8.self)", output);
        // None case: writes hasValue=0 to hasValuePtr
        Assert.Contains("hasValuePtr.storeBytes(of: Swift.Int8(0), as: Swift.Int8.self)", output);
    }

    [Fact]
    public void EmitSwiftGetterWrapper_DecomposedOptionalNonFrozenStruct_EmitsHasValuePattern()
    {
        // Optional<NonFrozenStruct> getter should also use decomposed pattern.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Config", TypeRecordFlags.None, TypeRecordKind.Struct));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalConfigSpec = MakeOptionalSpec("TestModule.Config");
        var getterMethod = CreateAccessorMethod("getter:config", isGetter: true, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "config",
            SwiftTypeSpec = optionalConfigSpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        var symbol = "SBW_Get_TestModule_MyType_config";
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ resultPtr: Swift.UnsafeMutableRawPointer", output);
        Assert.Contains("_ hasValuePtr: Swift.UnsafeMutableRawPointer", output);
        Assert.Contains("if let value = result", output);
        Assert.Contains("resultPtr.initializeMemory(as: TestModule.Config.self, repeating: value, count: 1)", output);
        Assert.Contains("hasValuePtr.storeBytes(of: Swift.Int8(1), as: Swift.Int8.self)", output);
        Assert.Contains("hasValuePtr.storeBytes(of: Swift.Int8(0), as: Swift.Int8.self)", output);
    }

    [Fact]
    public void EmitSwiftGetterWrapper_OptionalAnyError_UsesOwnedPointerReturnNotDecomposedBuffers()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";
        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var anyError = new NamedTypeSpec("Swift.Error") { IsAny = true };
        var optionalError = new NamedTypeSpec("Swift.Optional");
        optionalError.GenericParameters.Add(anyError);
        var (propertyDecl, env) = CreatePropertyAndEnv(
            "lastError", optionalError, parentDecl, moduleDecl, typeDb);
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        PropertyWrapperEmitter.EmitSwiftGetterWrapper(
            swiftWriter, propertyDecl, "SBW_Get_TestModule_MyType_lastError", env,
            new ModuleEmissionContext());

        var output = sw.ToString();
        Assert.Contains(") -> Swift.UnsafeMutableRawPointer? {", output);
        Assert.DoesNotContain("_ resultPtr:", output);
        Assert.DoesNotContain("_ hasValuePtr:", output);
        Assert.Contains("guard let _sbwError = obj.lastError else { return nil }", output);
        Assert.Contains("initializeMemory(as: (any Swift.Error).self", output);
        Assert.Contains("return _sbwErrorBox", output);
    }

    [Fact]
    public void EmitSwiftGetterWrapper_OptionalClass_DoesNotUseDecomposedPattern()
    {
        // Optional<Class> should NOT use decomposed pattern — classes use nullable pointer ABI.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.ChildObj", TypeRecordFlags.None, TypeRecordKind.Class));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalClassSpec = MakeOptionalSpec("TestModule.ChildObj");
        var getterMethod = CreateAccessorMethod("getter:child", isGetter: true, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "child",
            SwiftTypeSpec = optionalClassSpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));

        var symbol = "SBW_Get_TestModule_MyType_child";
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        // Should NOT have hasValuePtr parameter (nullable pointer ABI, not decomposed)
        Assert.DoesNotContain("hasValuePtr", output);
    }

    #endregion

    #region Setter Wrapper Swift Emission Tests

    [Fact]
    public void EmitSwiftSetterWrapper_ClassProperty_SetOnReconstructedObj()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.ChildObj", TypeRecordFlags.None, TypeRecordKind.Class));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var propertySpec = new NamedTypeSpec("TestModule.ChildObj");
        var setterMethod = CreateAccessorMethod("setter:child", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "child",
            SwiftTypeSpec = propertySpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new SetAccessorDecl { Method = setterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(setterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        var symbol = "SBW_Set_TestModule_MyType_child";
        PropertyWrapperEmitter.EmitSwiftSetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ newValue: Swift.UnsafeMutableRawPointer", output);
        Assert.Contains("Swift.Unmanaged<TestModule.ChildObj>.fromOpaque(newValue).takeUnretainedValue()", output);
    }

    [Fact]
    public void EmitSwiftSetterWrapper_StructParent_MutatesThroughPointer()
    {
        var (swiftWriter, sw, propertyDecl, env, ctx) = CreateSetterTestSetup(
            "value", new NamedTypeSpec("Swift.Int"), isClass: false);

        var symbol = "SBW_Set_TestModule_MyType_value";
        PropertyWrapperEmitter.EmitSwiftSetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ self_: Swift.UnsafeMutableRawPointer", output);
        Assert.Contains("self_.assumingMemoryBound(to: TestModule.MyType.self).pointee.value = newValue", output);
    }

    [Fact]
    public void EmitSwiftSetterWrapper_StaticProperty_NoSelfParam()
    {
        var (swiftWriter, sw, propertyDecl, env, ctx) = CreateSetterTestSetup(
            "shared", new NamedTypeSpec("Swift.Int"), isClass: true, isStatic: true);

        var symbol = "SBW_Set_TestModule_MyType_shared";
        PropertyWrapperEmitter.EmitSwiftSetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.DoesNotContain("self_", output);
        Assert.Contains("TestModule.MyType.shared = newValue", output);
    }

    /// <summary>
    /// A generic class's property is read and written through dispatch protocols that redeclare it,
    /// and Swift refuses a keyword as a declared name: the redeclaration and every access spell the
    /// Swift name, backticked (<c>init</c> needs it even after a dot).
    /// </summary>
    [Theory]
    [InlineData("default")]
    [InlineData("repeat")]
    [InlineData("init")]
    [InlineData("associatedtype")]
    [InlineData("deinit")]
    [InlineData("fileprivate")]
    public void EmitSwiftWrappers_GenericClassParent_KeywordName_SpellsTheSwiftName(string name)
    {
        var swiftSpelling = $"`{name}`";
        foreach (var isGetter in new[] { true, false })
        {
            var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
            typeDb.AsyncLibraryName = "TestModuleSwiftBindings";
            var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
            parentDecl.GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
            };
            var accessor = CreateAccessorMethod($"{(isGetter ? "getter" : "setter")}:{name}", isGetter, parentDecl, moduleDecl);
            var propertyDecl = new PropertyDecl
            {
                Name = name,
                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                HasStorage = true,
                IsStatic = false,
                Accessors = new List<AccessorDecl>
                {
                    isGetter ? new GetAccessorDecl { Method = accessor } : new SetAccessorDecl { Method = accessor },
                },
                ParentDecl = parentDecl,
                ModuleDecl = moduleDecl,
            };
            var env = new MethodEnvironment(accessor, typeDb);
            var sw = new StringWriter();
            if (isGetter)
                PropertyWrapperEmitter.EmitSwiftGetterWrapper(new SwiftWriter(sw), propertyDecl, $"SBW_Get_TestModule_GenericBox_{name}", env, new ModuleEmissionContext());
            else
                PropertyWrapperEmitter.EmitSwiftSetterWrapper(new SwiftWriter(sw), propertyDecl, $"SBW_Set_TestModule_GenericBox_{name}", env, new ModuleEmissionContext());

            var output = sw.ToString();
            Assert.Contains($"var {swiftSpelling}: Swift.Int {{ get{(isGetter ? "" : " set")} }}", output);
            Assert.Contains(isGetter ? $"obj.{swiftSpelling}" : $"obj.{swiftSpelling} = newValue", output);
            Assert.DoesNotContain($"var {name}:", output);
            Assert.DoesNotContain($"obj.{name}", output);
        }
    }

    /// <summary>
    /// A class property is read and written by its Swift name: one named <c>init</c> as
    /// <c>obj.`init`</c> (after a dot, Swift reads a bare <c>init</c> as the initializer), and a
    /// projected value the parser stores as <c>projectedCount</c> as <c>obj.$count</c>.
    /// </summary>
    [Theory]
    [InlineData("init", null, "`init`", true)]
    [InlineData("init", null, "`init`", false)]
    [InlineData("projectedCount", "$count", "$count", true)]
    [InlineData("projectedCount", "$count", "$count", false)]
    public void EmitSwiftWrappers_ClassParent_KeywordOrProjectedName_SpellsTheSwiftName(
        string name, string? originalSwiftName, string swiftSpelling, bool isGetter)
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Holder");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";
        var parentDecl = CreateClassDecl("Holder", moduleDecl);
        var accessor = CreateAccessorMethod($"{(isGetter ? "getter" : "setter")}:{name}", isGetter, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = name,
            OriginalSwiftName = originalSwiftName,
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl>
            {
                isGetter ? new GetAccessorDecl { Method = accessor } : new SetAccessorDecl { Method = accessor },
            },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
        };
        var env = new MethodEnvironment(accessor, typeDb);
        var sw = new StringWriter();
        if (isGetter)
            PropertyWrapperEmitter.EmitSwiftGetterWrapper(new SwiftWriter(sw), propertyDecl, $"SBW_Get_TestModule_Holder_{name}", env, new ModuleEmissionContext());
        else
            PropertyWrapperEmitter.EmitSwiftSetterWrapper(new SwiftWriter(sw), propertyDecl, $"SBW_Set_TestModule_Holder_{name}", env, new ModuleEmissionContext());

        var output = sw.ToString();
        Assert.Contains(isGetter ? $"obj.{swiftSpelling}" : $"obj.{swiftSpelling} = newValue", output);
        Assert.DoesNotContain($"obj.{name}", output);
    }

    [Fact]
    public void EmitSwiftSetterWrapper_GenericClassParent_EmitsProtocolErasure()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var setterMethod = CreateAccessorMethod("setter:count", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "count",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = true,
            IsStatic = false,
            AvailabilityAnnotations = new List<AvailabilityAnnotation>
            {
                new("iOS", "16.0", null, null, false, false, null, null)
            },
            Accessors = new List<AccessorDecl> { new SetAccessorDecl { Method = setterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(setterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        var symbol = "SBW_Set_TestModule_GenericBox_count";

        PropertyWrapperEmitter.EmitSwiftSetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        // Protocol-based type erasure: protocol with getter + setter
        Assert.Contains("private protocol _SBW_PS_", output);
        Assert.Contains("var count: Swift.Int { get set }", output);
        Assert.Contains("extension TestModule.GenericBox:", output);
        // Metadata parameter
        Assert.Contains("_ _metadata0: Swift.UnsafeRawPointer", output);
        // Mutable self via AnyObject cast
        Assert.Contains("var obj = Swift.Unmanaged<Swift.AnyObject>.fromOpaque(self_).takeUnretainedValue() as! any _SBW_PS_", output);
        Assert.Contains("obj.count = newValue", output);
        // Should NOT use concrete type for self
        Assert.DoesNotContain("Unmanaged<TestModule.GenericBox>", output);
    }

    [Fact]
    public void EmitSwiftSetterWrapper_ConstrainedGenericClassParent_ConcreteProperty_EmitsPwtAfterMetadata()
    {
        // Setter counterpart of the constrained-generic getter regression — the
        // wrapper must absorb both _metadata0 and _pwt0 in the Metadata phase so
        // the PWT pointer does not slide into the self_ slot.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "ConstrainedBox",
            ("TestModule.Marker", TypeRecordFlags.None, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("ConstrainedBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.Marker"),
                        ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };
        var setterMethod = CreateAccessorMethod("setter:label", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "label",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new SetAccessorDecl { Method = setterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(setterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        var symbol = "SBW_Set_TestModule_ConstrainedBox_label";

        PropertyWrapperEmitter.EmitSwiftSetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ _metadata0: Swift.UnsafeRawPointer", output);
        Assert.Contains("_ _pwt0: Swift.UnsafeRawPointer", output);
        var cdeclLine = output.Split('\n').First(l => l.Contains("public func _sbw_set_label_"));
        var metaIdx = cdeclLine.IndexOf("_metadata0");
        var pwtIdx = cdeclLine.IndexOf("_pwt0");
        var selfIdx = cdeclLine.IndexOf("self_");
        Assert.True(metaIdx >= 0 && pwtIdx >= 0 && selfIdx >= 0, $"Expected all three params on the wrapper signature; got: {cdeclLine}");
        Assert.True(metaIdx < pwtIdx, "Metadata must come before PWT");
        Assert.True(pwtIdx < selfIdx, "PWT must come before self_");
    }

    [Fact]
    public void EmitSwiftSetterWrapper_GenericStructScalarProperty_UsesDeclaredValueExpression()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var setterMethod = CreateAccessorMethod("setter:count", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "count",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new SetAccessorDecl { Method = setterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var sw = new StringWriter();
        PropertyWrapperEmitter.EmitSwiftSetterWrapper(
            new SwiftWriter(sw), propertyDecl, "SBW_Set_TestModule_GenericBox_count",
            new MethodEnvironment(setterMethod, typeDb), new ModuleEmissionContext());

        var output = sw.ToString();
        Assert.Contains("(newValue: newValue, selfPtr: self_)", output);
        Assert.DoesNotContain("newValueVal", output);
    }

    [Fact]
    public void EmitSwiftSetterWrapper_GenericClassParent_TTypedProperty_UsesMetadataAccessorAndCorrectParamOrder()
    {
        // Property type references generic param T — triggers generic static dispatch path.
        // Verifies: (1) _sbw_meta_ helper emitted, (2) metadata params come BEFORE self in @_cdecl.
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericClass");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericClass", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var setterMethod = CreateAccessorMethod("setter:value", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "value",
            SwiftTypeSpec = new NamedTypeSpec("τ_0_0"),
            HasStorage = true,
            IsStatic = false,
            AvailabilityAnnotations = new List<AvailabilityAnnotation>
            {
                new("iOS", "16.0", null, null, false, false, null, null)
            },
            Accessors = new List<AccessorDecl> { new SetAccessorDecl { Method = setterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(setterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        var symbol = "SBW_Set_TestModule_GenericClass_value";

        PropertyWrapperEmitter.EmitSwiftSetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        // Metadata accessor helper emitted at module scope
        Assert.Contains("_sbw_meta_", output);
        Assert.Contains("dlsym(dlopen(nil, RTLD_LAZY)", output);

        // Metatype dispatch uses helper result
        Assert.Contains("unsafeBitCast(parentMeta, to: Any.Type.self)", output);
        Assert.Contains("as! any _SBW_GSPS_", output);
        Assert.Contains("@available(iOS 16.0, *)\nprivate protocol _SBW_GSPS_", output);

        // Parameter ordering: metadata BEFORE self in @_cdecl signature
        var cdeclLine = output.Split('\n').First(l => l.Contains("public func _sbw_set_value_"));
        var metaIdx = cdeclLine.IndexOf("_metadata0");
        var selfIdx = cdeclLine.IndexOf("self_");
        Assert.True(metaIdx < selfIdx, "Metadata param must come before self in @_cdecl signature");
    }

    [Fact]
    public void EmitSwiftSetterWrapper_DecomposedOptionalComplexEnum_EmitsHasValuePattern()
    {
        // Optional<ComplexEnum> setter should use decomposed pattern:
        // UnsafeRawPointer payload + Int8 hasValue, with Swift-side Optional reconstruction.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Shape", TypeRecordFlags.None, TypeRecordKind.Enum));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalShapeSpec = MakeOptionalSpec("TestModule.Shape");
        var setterMethod = CreateAccessorMethod("setter:currentShape", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "currentShape",
            SwiftTypeSpec = optionalShapeSpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new SetAccessorDecl { Method = setterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(setterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        var symbol = "SBW_Set_TestModule_MyType_currentShape";
        PropertyWrapperEmitter.EmitSwiftSetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        // Decomposed setter: UnsafeRawPointer payload + Int8 hasValue
        Assert.Contains("_ newValue: Swift.UnsafeRawPointer", output);
        Assert.Contains("_ hasValue: Swift.Int8", output);
        // Swift-side reconstruction of Optional from decomposed parts
        Assert.Contains("let newValueVal: TestModule.Shape?", output);
        Assert.Contains("hasValue != 0", output);
        Assert.Contains("newValue.assumingMemoryBound(to: TestModule.Shape.self).pointee", output);
        // Nil case: when hasValue == 0, reconstructed optional is nil
        Assert.Contains(": nil", output);
        Assert.Contains("obj.currentShape = newValueVal", output);
    }

    [Fact]
    public void EmitSwiftSetterWrapper_DecomposedOptionalNonFrozenStruct_EmitsHasValuePattern()
    {
        // Optional<NonFrozenStruct> setter should also use decomposed pattern.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Config", TypeRecordFlags.None, TypeRecordKind.Struct));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalConfigSpec = MakeOptionalSpec("TestModule.Config");
        var setterMethod = CreateAccessorMethod("setter:config", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "config",
            SwiftTypeSpec = optionalConfigSpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new SetAccessorDecl { Method = setterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(setterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        var symbol = "SBW_Set_TestModule_MyType_config";
        PropertyWrapperEmitter.EmitSwiftSetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ newValue: Swift.UnsafeRawPointer", output);
        Assert.Contains("_ hasValue: Swift.Int8", output);
        Assert.Contains("let newValueVal: TestModule.Config?", output);
        Assert.Contains("hasValue != 0", output);
        // Nil case: when hasValue == 0, reconstructed optional is nil
        Assert.Contains(": nil", output);
        Assert.Contains("obj.config = newValueVal", output);
    }

    #endregion

    #region Dedup Tests

    [Fact]
    public void EmitSwiftGetterWrapper_SameSymbolTwice_OnlyEmitsOnce()
    {
        var (swiftWriter, sw, propertyDecl, env, ctx) = CreateGetterTestSetup(
            "count", new NamedTypeSpec("Swift.Int"), isClass: true);

        var symbol = "SBW_Get_TestModule_MyType_count";
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);
        PropertyWrapperEmitter.EmitSwiftGetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        // Only one @_cdecl annotation
        var cdeclCount = output.Split("@_cdecl(\"").Length - 1;
        Assert.Equal(1, cdeclCount);
    }

    [Fact]
    public void EmitSwiftSetterWrapper_SameSymbolTwice_OnlyEmitsOnce()
    {
        var (swiftWriter, sw, propertyDecl, env, ctx) = CreateSetterTestSetup(
            "count", new NamedTypeSpec("Swift.Int"), isClass: true);

        var symbol = "SBW_Set_TestModule_MyType_count";
        PropertyWrapperEmitter.EmitSwiftSetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);
        PropertyWrapperEmitter.EmitSwiftSetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        var cdeclCount = output.Split("@_cdecl(\"").Length - 1;
        Assert.Equal(1, cdeclCount);
    }

    #endregion

    #region GetCdeclReturnMapping Tests

    [Fact]
    public void GetCdeclReturnMapping_Int_DirectReturn()
    {
        var (_, typeDb) = CreateTestEnvironment("MyType");
        var (mapping, needsPtr) = CdeclReturnMapping.Classify(
            new NamedTypeSpec("Swift.Int"), typeDb);

        Assert.False(needsPtr);
        Assert.Equal("Swift.Int", mapping.CdeclReturnType);
        Assert.Equal(CdeclReturnKind.Direct, mapping.Kind);
    }

    [Fact]
    public void GetCdeclReturnMapping_Bool_Int8()
    {
        var (_, typeDb) = CreateTestEnvironment("MyType");
        var (mapping, needsPtr) = CdeclReturnMapping.Classify(
            new NamedTypeSpec("Swift.Bool"), typeDb);

        Assert.False(needsPtr);
        Assert.Equal("Swift.Int8", mapping.CdeclReturnType);
        Assert.Equal(CdeclReturnKind.Bool, mapping.Kind);
    }

    [Fact]
    public void GetCdeclReturnMapping_String_SBWUtf8Slice()
    {
        var (_, typeDb) = CreateTestEnvironment("MyType");
        var (mapping, needsPtr) = CdeclReturnMapping.Classify(
            new NamedTypeSpec("Swift.String"), typeDb);

        Assert.True(needsPtr); // String returns via resultPtr (@_cdecl can't return Swift structs)
        Assert.Equal("SBW_Utf8Slice", mapping.CdeclReturnType);
        Assert.Equal(CdeclReturnKind.String, mapping.Kind);
    }

    [Fact]
    public void GetCdeclReturnMapping_Class_Pointer()
    {
        var (_, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.ChildObj", TypeRecordFlags.None, TypeRecordKind.Class));
        var (mapping, needsPtr) = CdeclReturnMapping.Classify(
            new NamedTypeSpec("TestModule.ChildObj"), typeDb);

        Assert.False(needsPtr);
        Assert.Equal("Swift.UnsafeMutableRawPointer", mapping.CdeclReturnType);
        Assert.Equal(CdeclReturnKind.ClassPointer, mapping.Kind);
    }

    [Fact]
    public void GetCdeclReturnMapping_SimpleEnum_RawValueType()
    {
        var (_, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.ContentMode", TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, TypeRecordKind.Enum, "Swift.Int"));
        var (mapping, needsPtr) = CdeclReturnMapping.Classify(
            new NamedTypeSpec("TestModule.ContentMode"), typeDb);

        Assert.False(needsPtr);
        Assert.Equal("Swift.Int", mapping.CdeclReturnType);
        Assert.Equal(CdeclReturnKind.SimpleEnum, mapping.Kind);
    }

    [Fact]
    public void GetCdeclReturnMapping_NonFrozenStruct_NeedsResultPtr()
    {
        var (_, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Config", TypeRecordFlags.None, TypeRecordKind.Struct));
        var (mapping, needsPtr) = CdeclReturnMapping.Classify(
            new NamedTypeSpec("TestModule.Config"), typeDb);

        Assert.True(needsPtr);
        Assert.Equal(CdeclReturnKind.IndirectResult, mapping.Kind);
    }

    [Fact]
    public void GetCdeclReturnMapping_ProtocolExistential_NeedsResultPtr()
    {
        // Protocol existentials are not C-representable in @_cdecl — must use indirect result
        var (_, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Cacheable", TypeRecordFlags.None, TypeRecordKind.Protocol));
        var protocolListSpec = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Cacheable") });
        var (mapping, needsPtr) = CdeclReturnMapping.Classify(protocolListSpec, typeDb);

        Assert.True(needsPtr);
        Assert.Equal("Swift.Void", mapping.CdeclReturnType);
        Assert.Equal(CdeclReturnKind.IndirectResult, mapping.Kind);
    }

    [Fact]
    public void GetCdeclReturnMapping_ComplexEnum_NeedsResultPtr()
    {
        var (_, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.ResultType", TypeRecordFlags.None, TypeRecordKind.Enum));
        var (mapping, needsPtr) = CdeclReturnMapping.Classify(
            new NamedTypeSpec("TestModule.ResultType"), typeDb);

        Assert.True(needsPtr);
        Assert.Equal(CdeclReturnKind.IndirectResult, mapping.Kind);
    }

    [Fact]
    public void GetCdeclReturnMapping_GenericOptional_NeedsResultPtr()
    {
        var (_, typeDb) = CreateTestEnvironment("MyType");
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        var (mapping, needsPtr) = CdeclReturnMapping.Classify(optionalSpec, typeDb);

        Assert.True(needsPtr);
        Assert.Equal(CdeclReturnKind.IndirectResult, mapping.Kind);
    }

    [Fact]
    public void GetCdeclReturnMapping_OptionalAnyError_IsOwnedPointerReturn()
    {
        var (_, typeDb) = CreateTestEnvironment("MyType");
        var errorExistential = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Error") });
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(errorExistential);

        var (mapping, needsPtr) = CdeclReturnMapping.Classify(optionalSpec, typeDb);

        Assert.False(needsPtr);
        Assert.Equal("Swift.UnsafeMutableRawPointer?", mapping.CdeclReturnType);
        Assert.Equal(CdeclReturnKind.OptionalErrorPointer, mapping.Kind);
        Assert.False(MarshallingHelpers.CdeclOptionalReturnNeedsIndirectResult(optionalSpec, typeDb));
    }

    [Fact]
    public void GetCdeclReturnMapping_BareErrorNames_DoNotSelectErrorBoxAbi()
    {
        var (_, typeDb) = CreateTestEnvironment("MyType");

        foreach (var name in new[] { "Swift.Error", "Error", "Foundation.AnyError", "AnyError" })
        {
            var optionalSpec = new NamedTypeSpec("Swift.Optional");
            optionalSpec.GenericParameters.Add(new NamedTypeSpec(name));

            var (mapping, _) = CdeclReturnMapping.Classify(optionalSpec, typeDb);
            Assert.NotEqual(CdeclReturnKind.OptionalErrorPointer, mapping.Kind);
        }
    }

    [Fact]
    public void GetCdeclReturnMapping_FrozenBlittableStruct_NeedsResultPtr()
    {
        // @_cdecl can't return Swift structs (even @frozen ones), so all structs use resultPtr
        var (_, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Point", TypeRecordFlags.Frozen, TypeRecordKind.Struct));
        var (mapping, needsPtr) = CdeclReturnMapping.Classify(
            new NamedTypeSpec("TestModule.Point"), typeDb);

        Assert.True(needsPtr);
        Assert.Equal("Swift.Void", mapping.CdeclReturnType);
        Assert.Equal(CdeclReturnKind.IndirectResult, mapping.Kind);
    }

    [Fact]
    public void GetCdeclReturnMapping_NSStringTypedef_IndirectResult_NotClassPointer()
    {
        // NSString typedef structs (e.g., CALayerContentsGravity) are registered as kind="class"
        // with ObjCBridged in the XML database, but they are Swift structs wrapping NSString.
        // Unmanaged.passRetained() is invalid for these — must route through IndirectResult.
        var typeDb = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        typeDb.AddModuleDatabase(swiftModule);

        var quartzModule = new ModuleTypeDatabase("QuartzCore", "/usr/lib/QuartzCore.dylib");
        quartzModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("QuartzCore.CALayerContentsGravity"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("CoreAnimation", "CALayerContentsGravity"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("QuartzCore.CALayerContentsGravity"),
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.ObjCBridged,
                Kind = TypeRecordKind.Class  // XML says kind="class" but it's really a struct typedef
            });
        typeDb.AddModuleDatabase(quartzModule);

        var (mapping, needsPtr) = CdeclReturnMapping.Classify(
            new NamedTypeSpec("QuartzCore.CALayerContentsGravity"), typeDb);

        // Must NOT be ClassPointer (would emit Unmanaged.passRetained which crashes on a struct)
        Assert.True(needsPtr);
        Assert.Equal("Swift.Void", mapping.CdeclReturnType);
        Assert.Equal(CdeclReturnKind.IndirectResult, mapping.Kind);
    }

    [Fact]
    public void MethodRequiresIndirectResult_NSStringTypedef_CdeclPropertyWrapper_ReturnsTrue()
    {
        // Verifies that MethodRequiresIndirectResult agrees with GetCdeclReturnMapping
        // for NSString typedef types (kind="class" + ObjCBridged in XML database).
        // Without this check, the class check at line 162 would return false (no indirect result),
        // while the Swift side expects resultPtr — ABI mismatch.
        var typeDb = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        typeDb.AddModuleDatabase(swiftModule);

        var quartzModule = new ModuleTypeDatabase("QuartzCore", "/usr/lib/QuartzCore.dylib");
        quartzModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("QuartzCore.CALayerContentsGravity"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("CoreAnimation", "CALayerContentsGravity"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("QuartzCore.CALayerContentsGravity"),
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.ObjCBridged,
                Kind = TypeRecordKind.Class
            });
        typeDb.AddModuleDatabase(quartzModule);

        var moduleDecl = new ModuleDecl
        {
            Name = "QuartzCore",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var parentDecl = CreateClassDecl("CALayer", moduleDecl);
        parentDecl.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("QuartzCore.CALayer");

        var method = new MethodDecl
        {
            Name = "getter:contentsGravity",
            MangledName = "$s_test_getter",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            IsAccessor = true,
            UsesCdeclPropertyWrapper = true,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("QuartzCore.CALayerContentsGravity"),
                    Name = "_result",
                    PrivateName = "_result",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };

        var env = new MethodEnvironment(method, typeDb);
        Assert.True(MarshallingHelpers.MethodRequiresIndirectResult(env));
    }

    [Fact]
    public void MethodRequiresIndirectResult_ExistentialReturn_CdeclPropertyWrapper_ReturnsTrue()
    {
        // Protocol existential returns must use indirect result in @_cdecl wrappers
        // because existential containers are not C-representable.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Cacheable", TypeRecordFlags.None, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var protocolListSpec = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Cacheable") });

        var method = new MethodDecl
        {
            Name = "getter:cache",
            MangledName = "$s_test_getter_cache",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            IsAccessor = true,
            UsesCdeclPropertyWrapper = true,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = protocolListSpec,
                    Name = "_result",
                    PrivateName = "_result",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };

        var env = new MethodEnvironment(method, typeDb);
        Assert.True(MarshallingHelpers.MethodRequiresIndirectResult(env));
    }

    [Fact]
    public void GetCdeclReturnMapping_ObjCBridgedStruct_IndirectResult_NotClassPointer()
    {
        // S10: ObjC-bridged/rooted struct types (e.g., PHPickerResult) were incorrectly
        // routed through the ClassPointer path (Unmanaged.passRetained), which crashes
        // because Unmanaged requires a class type. Fix: guard with Kind != Struct.
        var typeDb = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        typeDb.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.PHPickerResult"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "PHPickerResult"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.PHPickerResult"),
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.ObjCRooted,
                Kind = TypeRecordKind.Struct  // Struct despite being ObjC-rooted
            });
        typeDb.AddModuleDatabase(testModule);

        var (mapping, needsPtr) = CdeclReturnMapping.Classify(
            new NamedTypeSpec("TestModule.PHPickerResult"), typeDb);

        // Must use IndirectResult, NOT ClassPointer
        Assert.True(needsPtr);
        Assert.Equal(CdeclReturnKind.IndirectResult, mapping.Kind);
    }

    [Fact]
    public void GetCdeclReturnMapping_ObjCBridgedClass_StillUsesClassPointer()
    {
        // Non-struct ObjC-bridged types should still use ClassPointer
        var typeDb = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        typeDb.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.UIImage"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "UIImage"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.UIImage"),
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.ObjCBridged,
                Kind = TypeRecordKind.Class
            });
        typeDb.AddModuleDatabase(testModule);

        var (mapping, needsPtr) = CdeclReturnMapping.Classify(
            new NamedTypeSpec("TestModule.UIImage"), typeDb);

        Assert.False(needsPtr);
        Assert.Equal(CdeclReturnKind.ClassPointer, mapping.Kind);
    }

    #endregion

    #region MethodDecl Flag Tests

    [Fact]
    public void UsesCdeclWrapper_PropertyWrapperSet_ReturnsTrue()
    {
        var method = new MethodDecl
        {
            Name = "getter:count",
            MangledName = "$test",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            UsesCdeclPropertyWrapper = true
        };

        Assert.True(method.UsesCdeclWrapper);
        Assert.False(method.UsesCdeclConstructorWrapper);
    }

    [Fact]
    public void UsesCdeclWrapper_ConstructorWrapperSet_ReturnsTrue()
    {
        var method = new MethodDecl
        {
            Name = "init",
            MangledName = "$test",
            MethodType = MethodType.Instance,
            IsConstructor = true,
            CSSignature = new List<ArgumentDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            UsesCdeclConstructorWrapper = true
        };

        Assert.True(method.UsesCdeclWrapper);
        Assert.False(method.UsesCdeclPropertyWrapper);
    }

    [Fact]
    public void UsesCdeclWrapper_NeitherSet_ReturnsFalse()
    {
        var method = new MethodDecl
        {
            Name = "doSomething",
            MangledName = "$test",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };

        Assert.False(method.UsesCdeclWrapper);
    }

    #endregion

    #region Helper Methods

    private static NamedTypeSpec MakeOptionalSpec(string innerTypeName)
    {
        var optSpec = new NamedTypeSpec("Swift.Optional");
        optSpec.GenericParameters.Add(new NamedTypeSpec(innerTypeName));
        return optSpec;
    }

    private static (SwiftWriter swiftWriter, StringWriter sw, PropertyDecl propertyDecl, MethodEnvironment env, ModuleEmissionContext ctx) CreateGetterTestSetup(
        string propertyName, TypeSpec typeSpec, bool isClass, bool isStatic = false, bool isMainActorIsolated = false)
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        TypeDecl parentDecl = isClass
            ? CreateClassDecl("MyType", moduleDecl)
            : CreateStructDecl("MyType", moduleDecl);
        if (isMainActorIsolated)
            parentDecl.IsMainActorIsolated = true;

        var getterMethod = CreateAccessorMethod($"getter:{propertyName}", isGetter: true, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = propertyName,
            SwiftTypeSpec = typeSpec,
            HasStorage = true,
            IsStatic = isStatic,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        return (swiftWriter, sw, propertyDecl, env, ctx);
    }

    private static (SwiftWriter swiftWriter, StringWriter sw, PropertyDecl propertyDecl, MethodEnvironment env, ModuleEmissionContext ctx) CreateSetterTestSetup(
        string propertyName, TypeSpec typeSpec, bool isClass, bool isStatic = false, bool isMainActorIsolated = false)
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        TypeDecl parentDecl = isClass
            ? CreateClassDecl("MyType", moduleDecl)
            : CreateStructDecl("MyType", moduleDecl);
        if (isMainActorIsolated)
            parentDecl.IsMainActorIsolated = true;

        var setterMethod = CreateAccessorMethod($"setter:{propertyName}", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = propertyName,
            SwiftTypeSpec = typeSpec,
            HasStorage = true,
            IsStatic = isStatic,
            Accessors = new List<AccessorDecl> { new SetAccessorDecl { Method = setterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(setterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        return (swiftWriter, sw, propertyDecl, env, ctx);
    }

    private static (PropertyDecl propertyDecl, MethodEnvironment env) CreatePropertyAndEnv(
        string propertyName, TypeSpec typeSpec, TypeDecl parentDecl, ModuleDecl moduleDecl, TypeDatabase typeDb)
    {
        var getterMethod = CreateAccessorMethod($"getter:{propertyName}", isGetter: true, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = propertyName,
            SwiftTypeSpec = typeSpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        return (propertyDecl, env);
    }

    private static MethodDecl CreateAccessorMethod(string name, bool isGetter, TypeDecl parentDecl, ModuleDecl moduleDecl)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule_accessor_{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            IsAccessor = true,
            CSSignature = new List<ArgumentDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static StructDecl CreateStructDecl(string name, ModuleDecl moduleDecl)
    {
        var decl = new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}VN",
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
            MetadataAccessor = "$sMa"
        };
        moduleDecl.Types.Add(decl);
        return decl;
    }

    private static EnumDecl CreateGenericEnumDecl(string name, ModuleDecl moduleDecl)
    {
        var decl = new EnumDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}ON",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
            },
            Conformances = new List<TypeConformance>(),
            Cases = new List<EnumCaseDecl>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            IsFrozen = false,
            MetadataAccessor = $"$s10TestModule{name.Length}{name}OMa"
        };
        moduleDecl.Types.Add(decl);
        return decl;
    }

    private static ClassDecl CreateClassDecl(string name, ModuleDecl moduleDecl)
    {
        var decl = new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}CN",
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
        moduleDecl.Types.Add(decl);
        return decl;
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
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Boolean"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
                MetadataAccessor = "$sSbMa",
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

    private static (ModuleDecl moduleDecl, TypeDatabase typeDb) CreateTestEnvironmentWithExtraTypes(
        string typeName,
        params (string qualifiedName, TypeRecordFlags flags, TypeRecordKind kind, string? rawValueTypeName, string? descriptorSymbol)[] extraTypes)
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
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Boolean"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
                MetadataAccessor = "$sSbMa",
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
                MetadataAccessor = $"$s10TestModule{typeName.Length}{typeName}VMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });

        foreach (var (qualifiedName, flags, kind, rawValue, descriptorSymbol) in extraTypes)
        {
            var swiftTypeName = SwiftTypeName.FromModuleQualifiedName(qualifiedName);
            testModule.RegisterType(
                swiftTypeName,
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", swiftTypeName.Name),
                    SwiftTypeName = swiftTypeName,
                    MetadataAccessor = $"$s{swiftTypeName.Name}Ma",
                    Flags = flags,
                    Kind = kind,
                    RawValueTypeName = rawValue,
                    ProtocolDescriptorSymbol = descriptorSymbol
                });
        }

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

    /// <summary>
    /// Overload without descriptorSymbol for convenience.
    /// </summary>
    private static (ModuleDecl moduleDecl, TypeDatabase typeDb) CreateTestEnvironmentWithExtraTypes(
        string typeName,
        params (string qualifiedName, TypeRecordFlags flags, TypeRecordKind kind, string? rawValueTypeName)[] extraTypes)
    {
        return CreateTestEnvironmentWithExtraTypes(
            typeName,
            extraTypes.Select(t => (t.qualifiedName, t.flags, t.kind, t.rawValueTypeName, (string?)null)).ToArray());
    }

    /// <summary>
    /// Overload without rawValueTypeName for convenience.
    /// </summary>
    private static (ModuleDecl moduleDecl, TypeDatabase typeDb) CreateTestEnvironmentWithExtraTypes(
        string typeName,
        params (string qualifiedName, TypeRecordFlags flags, TypeRecordKind kind)[] extraTypes)
    {
        return CreateTestEnvironmentWithExtraTypes(
            typeName,
            extraTypes.Select(t => (t.qualifiedName, t.flags, t.kind, (string?)null, (string?)null)).ToArray());
    }

    #endregion

    #region Optional<reference-type> Guard Tests

    [Fact]
    public void ShouldEmitWrapper_OptionalObjCBridgedReadOnlyProperty_ReturnsTrue()
    {
        // Getter-only ObjC optional passes — getter side is calling-convention agnostic
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.UIImage", TypeRecordFlags.ObjCBridged, TypeRecordKind.Struct));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("TestModule.UIImage"));
        // getter-only property
        var (propertyDecl, env) = CreatePropertyAndEnv("image", optionalSpec, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalObjCBridgedStructReadWriteProperty_ReturnsTrue()
    {
        // ObjC-bridged structs (e.g., IndexPath) use nullable pointer ABI via
        // Unmanaged<AnyObject> bridge — setter reconstructs via
        // Unmanaged<AnyObject>.fromOpaque($0).takeUnretainedValue() as! T
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.IndexPath", TypeRecordFlags.ObjCBridged, TypeRecordKind.Struct));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("TestModule.IndexPath"));

        var getterMethod = CreateAccessorMethod("getter:indexPath", isGetter: true, parentDecl, moduleDecl);
        var setterMethod = CreateAccessorMethod("setter:indexPath", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "indexPath",
            SwiftTypeSpec = optionalSpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = getterMethod },
                new SetAccessorDecl { Method = setterMethod }
            },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalValueTypeProperty_ReturnsTrue()
    {
        // Optional<value-type> properties now handled via @_cdecl IndirectResult
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var (propertyDecl, env) = CreatePropertyAndEnv("count", optionalSpec, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalDoubleProperty_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Double"));
        var (propertyDecl, env) = CreatePropertyAndEnv("rate", optionalSpec, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_ArrayProperty_ReturnsTrue()
    {
        // Array properties now handled via @_cdecl UnsafeRawPointer transport
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var arraySpec = new NamedTypeSpec("Swift.Array");
        arraySpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var (propertyDecl, env) = CreatePropertyAndEnv("items", arraySpec, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_DictionaryProperty_ReturnsTrue()
    {
        // Dictionary properties now handled via @_cdecl UnsafeRawPointer transport
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var dictSpec = new NamedTypeSpec("Swift.Dictionary");
        dictSpec.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        dictSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var (propertyDecl, env) = CreatePropertyAndEnv("mapping", dictSpec, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_SetProperty_ReturnsTrue()
    {
        // Set properties now handled via @_cdecl UnsafeRawPointer transport
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var setSpec = new NamedTypeSpec("Swift.Set");
        setSpec.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        var (propertyDecl, env) = CreatePropertyAndEnv("tags", setSpec, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalExistentialProperty_ReturnsTrue()
    {
        // Optional<protocol existential> now allowed — getter needs @_cdecl wrapper because
        // Optional<ExistentialContainer> is too large for CallConvSwift register return.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var protocolList = new ProtocolListTypeSpec(new List<NamedTypeSpec> { new NamedTypeSpec("Swift.Error") });
        var optionalExistential = new NamedTypeSpec("Swift.Optional");
        optionalExistential.GenericParameters.Add(protocolList);
        var (propertyDecl, env) = CreatePropertyAndEnv("error", optionalExistential, parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void EmitSwiftSetterWrapper_OptionalClass_NullablePointerABI()
    {
        // Regression test: Optional<ClassType> setter must use nullable pointer ABI
        // (UnsafeMutableRawPointer?) — the inner class is reconstructed via Unmanaged.fromOpaque.
        // C# must pass the actual object pointer or nil, NOT the buffer address.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Animation", TypeRecordFlags.None, TypeRecordKind.Class));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("TestModule.Animation"));
        var setterMethod = CreateAccessorMethod("setter:animation", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "animation",
            SwiftTypeSpec = optionalSpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new SetAccessorDecl { Method = setterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(setterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        var symbol = "SBW_Set_TestModule_MyType_animation";
        PropertyWrapperEmitter.EmitSwiftSetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        // Parameter must be nullable pointer (UnsafeMutableRawPointer?)
        Assert.Contains("_ newValue: Swift.UnsafeMutableRawPointer?", output);
        // Must reconstruct via Unmanaged map — not .load(as:)
        Assert.Contains("newValue.map { Swift.Unmanaged<TestModule.Animation>.fromOpaque($0).takeUnretainedValue() }", output);
        // Self must still be reconstructed
        Assert.Contains("Swift.Unmanaged<TestModule.MyType>.fromOpaque(self_).takeUnretainedValue()", output);
        Assert.Contains("obj.animation = newValueVal", output);
    }

    [Fact]
    public void GetCdeclReturnMapping_OptionalClass_OptionalClassPointer()
    {
        // Regression test: Optional<ClassType> returns must use OptionalClassPointer
        // (UnsafeMutableRawPointer?) — NOT IndirectResult.
        var (_, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Animation", TypeRecordFlags.None, TypeRecordKind.Class));

        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("TestModule.Animation"));

        var (mapping, needsResultPtr) = CdeclReturnMapping.Classify(optionalSpec, typeDb);

        Assert.Equal("Swift.UnsafeMutableRawPointer?", mapping.CdeclReturnType);
        Assert.Equal(CdeclReturnKind.OptionalClassPointer, mapping.Kind);
        Assert.False(needsResultPtr);
    }

    [Fact]
    public void ShouldEmitWrapper_PerMemberMainActorProperty_ReturnsTrue()
    {
        // Per-member @MainActor on non-actor class is now allowed — synchronous gate lift
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var (propertyDecl, env) = CreatePropertyAndEnv("state", new NamedTypeSpec("Swift.Int"), parentDecl, moduleDecl, typeDb);
        propertyDecl.IsActorIsolated = true;
        propertyDecl.IsMainActorIsolated = true;

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_PerMemberCustomActorProperty_ReturnsFalse()
    {
        // Custom global actor (e.g., @ProcessingActor) on property is still blocked
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var (propertyDecl, env) = CreatePropertyAndEnv("state", new NamedTypeSpec("Swift.Int"), parentDecl, moduleDecl, typeDb);
        propertyDecl.IsActorIsolated = true;
        // IsMainActorIsolated stays false — this is a custom actor

        Assert.False(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_MainActorParent_ReturnsTrue()
    {
        // @MainActor parent types are now allowed — synchronous gate lift
        var (moduleDecl, typeDb) = CreateTestEnvironment("ViewModel");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("ViewModel", moduleDecl);
        parentDecl.IsMainActorIsolated = true;
        var (propertyDecl, env) = CreatePropertyAndEnv("count", new NamedTypeSpec("Swift.Int"), parentDecl, moduleDecl, typeDb);

        Assert.True(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_CustomActorProperty_ReturnsFalse()
    {
        // Custom actor types still blocked — require async dispatch
        var (moduleDecl, typeDb) = CreateTestEnvironment("Counter");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Counter", moduleDecl);
        parentDecl.IsActor = true;
        var (propertyDecl, env) = CreatePropertyAndEnv("count", new NamedTypeSpec("Swift.Int"), parentDecl, moduleDecl, typeDb);

        Assert.False(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void ShouldEmitWrapper_SpiProtectedProperty_ReturnsFalse()
    {
        // Regression test (Issue K): @_spi protected properties — wrapper can't access
        // them without @_spi import
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var (propertyDecl, env) = CreatePropertyAndEnv("errorCode", new NamedTypeSpec("Swift.Int"), parentDecl, moduleDecl, typeDb);
        propertyDecl.IsSpiProtected = true;

        Assert.False(PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env));
    }

    [Fact]
    public void GetRejectionReason_OptionalObjCBridgedStructWithSetter_ReturnsNull()
    {
        // ObjC-bridged struct Optional with setter is NOT rejected — nullable pointer ABI
        // uses Unmanaged<AnyObject> bridge for both getter and setter.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.UIFontWeight", TypeRecordFlags.ObjCBridged, TypeRecordKind.Struct));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("TestModule.UIFontWeight"));

        var getterMethod = CreateAccessorMethod("getter:weight", isGetter: true, parentDecl, moduleDecl);
        var setterMethod = CreateAccessorMethod("setter:weight", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "weight",
            SwiftTypeSpec = optionalSpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = getterMethod },
                new SetAccessorDecl { Method = setterMethod }
            },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        Assert.Null(PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));
    }

    [Fact]
    public void GetRejectionReason_OptionalObjCBridgedClassWithSetter_ReturnsNull()
    {
        // ObjC-bridged class Optional with setter is NOT rejected —
        // CdeclParamMapper handles via nullable pointer ABI (UnsafeMutableRawPointer? + Unmanaged).
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.UIImage", TypeRecordFlags.ObjCBridged, TypeRecordKind.Class));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("TestModule.UIImage"));

        var getterMethod = CreateAccessorMethod("getter:image", isGetter: true, parentDecl, moduleDecl);
        var setterMethod = CreateAccessorMethod("setter:image", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "image",
            SwiftTypeSpec = optionalSpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = getterMethod },
                new SetAccessorDecl { Method = setterMethod }
            },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(getterMethod, typeDb);
        Assert.Null(PropertyWrapperEmitter.GetRejectionReason(propertyDecl, env));
    }

    [Fact]
    public void EmitSwiftSetterWrapper_OptionalObjCBridged_NullablePointerABI()
    {
        // ObjC-bridged class Optional setter uses UnsafeMutableRawPointer? with Unmanaged reconstruction
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.UIImage", TypeRecordFlags.ObjCBridged, TypeRecordKind.Class));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("TestModule.UIImage"));
        var setterMethod = CreateAccessorMethod("setter:image", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "image",
            SwiftTypeSpec = optionalSpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new SetAccessorDecl { Method = setterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(setterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        var symbol = "SBW_Set_TestModule_MyType_image";

        PropertyWrapperEmitter.EmitSwiftSetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ newValue: Swift.UnsafeMutableRawPointer?", output);
        Assert.Contains("Swift.Unmanaged<Swift.AnyObject>.fromOpaque($0).takeUnretainedValue() as! TestModule.UIImage", output);
        Assert.Contains("obj.image = newValueVal", output);
    }

    [Fact]
    public void EmitSwiftSetterWrapper_OptionalClosure_FuncPtrAndContext()
    {
        // Optional<closure> setter uses funcPtr + context params with closure adapter
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int32") }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));
        var optionalClosureType = new NamedTypeSpec("Swift.Optional");
        optionalClosureType.GenericParameters.Add(closureType);

        var setterMethod = CreateAccessorMethod("setter:onAction", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "onAction",
            SwiftTypeSpec = optionalClosureType,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new SetAccessorDecl { Method = setterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(setterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        var symbol = "SBW_Set_TestModule_MyType_onAction";

        PropertyWrapperEmitter.EmitSwiftSetterWrapper(swiftWriter, propertyDecl, symbol, env, ctx);

        var output = sw.ToString();
        // Must have funcPtr + context params
        Assert.Contains("_ newValueFuncPtr: Swift.UnsafeMutableRawPointer?", output);
        Assert.Contains("_ newValueContext: Swift.UnsafeMutableRawPointer?", output);
        // Must have optional closure adapter
        Assert.Contains("_adapted_newValue", output);
        Assert.Contains("@convention(c)", output);
        // Must assign adapter to property
        Assert.Contains("obj.onAction = _adapted_newValue", output);
    }

    [Fact]
    public void EmitSwiftSetterWrapper_DirectClosure_FuncPtrContextAndEscapingOwner()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int32") }),
            TupleTypeSpec.Empty);
        var setterMethod = CreateAccessorMethod("setter:onAction", isGetter: false, parentDecl, moduleDecl);
        var propertyDecl = new PropertyDecl
        {
            Name = "onAction",
            SwiftTypeSpec = closureType,
            HasStorage = true,
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new SetAccessorDecl { Method = setterMethod } },
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var env = new MethodEnvironment(setterMethod, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        PropertyWrapperEmitter.EmitSwiftSetterWrapper(
            swiftWriter, propertyDecl, "SBW_Set_TestModule_MyType_onAction", env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ newValueFuncPtr: Swift.UnsafeMutableRawPointer?", output);
        Assert.Contains("_ newValueContext: Swift.UnsafeMutableRawPointer?", output);
        Assert.Contains("let _box_newValue: Swift.AnyObject = _sbWrapClosureContext(newValueContext!)", output);
        Assert.Contains("let _adapted_newValue", output);
        Assert.Contains("obj.onAction = _adapted_newValue", output);
    }

    #endregion
}
