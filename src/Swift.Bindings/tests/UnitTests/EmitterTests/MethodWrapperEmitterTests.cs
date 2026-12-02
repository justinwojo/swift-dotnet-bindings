// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for MethodWrapperEmitter: per-method @_cdecl wrappers that route
/// instance/static method P/Invokes through C calling convention to avoid CallConvSwift crashes.
/// </summary>
public class MethodWrapperEmitterTests
{
    #region ShouldEmitWrapper Guard Tests

    [Fact]
    public void ShouldEmitWrapper_Constructor_ReturnsFalse()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("init", parentDecl, moduleDecl);
        method.IsConstructor = true;
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_Accessor_ReturnsFalse()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("getter:name", parentDecl, moduleDecl);
        method.IsAccessor = true;
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_NoAsyncLibraryName_ReturnsFalse()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        // AsyncLibraryName is null — not in xcframework mode

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("doWork", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void GenericClass_ConcreteMethodWrapsWithoutStaticDispatch()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var method = CreateMethod("doWork", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));

        Assert.False(MethodWrapperEmitter.NeedsGenericStaticDispatch(env, parentDecl));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_ConcreteMethod_UnresolvableConformance_ReturnsTrue()
    {
        // Regression: a concrete-signature instance method on a generic
        // class with a Self-requirement constraint must NOT be rejected by the
        // wrapper-helper gates. Path 1 (concrete-signature instance dispatch) goes
        // through SelfReconstructionEmitter.EmitProtocolCast and never calls
        // EmitMetadataAccessorHelperIfNeeded — there's nothing for the gate to protect.
        // The previous (over-broad) gate placement at the top of CanEmitGenericDispatch
        // would have rejected this incorrectly.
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
        var method = CreateMethod("doWork", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_ConcreteMethod_ExceedsRegisterThreshold_ReturnsTrue()
    {
        // Regression: a concrete-signature instance method on a generic
        // class with enough conformances to trip the register threshold (1 metadata
        // + 3 PWTs > 3) must NOT be rejected. The instance protocol-cast path doesn't
        // touch the dlsym'd Ma symbol, so buffer-mode mismatch can't fire here.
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
        var method = CreateMethod("doWork", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_TTypedReturn_UnresolvableConformance_ReturnsFalse()
    {
        // Method return references τ_0_0 → routes through EmitGenericStaticDispatchMethod →
        // calls EmitMetadataAccessorHelperIfNeeded. The Self-requirement protocol makes the
        // wrapper helper undercount PWTs, so the gate must reject.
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
        var method = CreateMethod("getValue", parentDecl, moduleDecl);
        method.CSSignature = new List<ArgumentDecl>
        {
            new ArgumentDecl
            {
                SwiftTypeSpec = new NamedTypeSpec("τ_0_0"),
                Name = "_result",
                PrivateName = "_result",
                IsInOut = false,
                IsGeneric = true,
                ParentDecl = null,
                ModuleDecl = null
            }
        };
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericStructParent_ConcreteSignature_ReturnsTrue()
    {
        // Generic struct parent with a concrete-only method signature. This used to be refused
        // on the theory that the method might come from a constrained extension the wrapper's
        // unconditional conformance could not satisfy. That question is now asked directly
        // (MemberNarrowsParentGenericSignature), and this method does not narrow T — so it takes
        // the static-dispatch @_cdecl wrapper instead of a direct CallConvSwift P/Invoke and its
        // untyped SwiftSelf.
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var method = CreateMethod("doWork", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericStructParent_CollectionConformance_NintOnlyMethod_ReturnsTrue()
    {
        // Regression: generic struct conforming to Swift.Collection with pure nint-arithmetic
        // methods (e.g. `index(_:offsetBy:) -> Int`) whose signatures never reference the parent
        // generic. Pre-fix: rejected at the signatureReferencesT hard-gate with skip reason
        // generic_parent — matching the shape that left MusicKit's MusicItemCollection<TMusicItemType>
        // with four SB0001s. Post-fix: the Collection-family relaxation in
        // GenericDispatchEmitter.CanEmitStaticDispatch accepts.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MusicItemCollection");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("MusicItemCollection", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "TMusicItemType", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        parentDecl.Conformances.Add(new TypeConformance(
            ConformingType: parentDecl.SwiftTypeName!,
            Protocol: SwiftTypeName.FromModuleQualifiedName("Swift.Collection"),
            ProtocolConformanceDescriptor: "$sTestMusicItemCollectionVSKAAMc"));

        // index(_ i: Int, offsetBy distance: Int) -> Int  — return + two Int params
        var intSpec = new NamedTypeSpec("Swift.Int");
        var method = new MethodDecl
        {
            Name = "index",
            MangledName = "$s10TestModule19MusicItemCollectionV5index_8offsetByS2i_SitF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl { SwiftTypeSpec = intSpec, Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new ArgumentDecl { SwiftTypeSpec = intSpec, Name = "i", PrivateName = "i", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new ArgumentDecl { SwiftTypeSpec = intSpec, Name = "offsetBy", PrivateName = "distance", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericStructParent_NoCollectionConformance_NintOnlyMethod_ReturnsTrue()
    {
        // Companion to the Collection-conformer case above: same shape (generic struct,
        // nint-arithmetic method, no T in signature) but NO Collection conformance, and the
        // answer is the same. The conformance was never what made the wrapper sound — it was a
        // proxy for "this member is declared on the type, not in a constrained extension", and
        // that is now asked directly. A member that does not narrow the parent's signature is
        // wrappable whatever its parent conforms to.
        var (moduleDecl, typeDb) = CreateTestEnvironment("PlainBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("PlainBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };

        var intSpec = new NamedTypeSpec("Swift.Int");
        var method = new MethodDecl
        {
            Name = "index",
            MangledName = "$s10TestModule8PlainBoxV5index_8offsetByS2i_SitF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl { SwiftTypeSpec = intSpec, Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new ArgumentDecl { SwiftTypeSpec = intSpec, Name = "i", PrivateName = "i", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new ArgumentDecl { SwiftTypeSpec = intSpec, Name = "offsetBy", PrivateName = "distance", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_MethodReferencingT_ReturnsTrue()
    {
        // Method return type references parent's generic param — now supported via static dispatch
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var method = CreateMethod("getValue", parentDecl, moduleDecl);
        method.CSSignature = new List<ArgumentDecl>
        {
            new ArgumentDecl
            {
                SwiftTypeSpec = new NamedTypeSpec("τ_0_0"),
                Name = "_result",
                PrivateName = "_result",
                IsInOut = false,
                IsGeneric = true,
                ParentDecl = null,
                ModuleDecl = null
            }
        };
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void NeedsGenericStaticDispatch_GenericStructMethod_ReturnsTrue()
    {
        // Generic struct instance methods always need static dispatch
        var (moduleDecl, typeDb) = CreateTestEnvironment("Wrapper");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("Wrapper", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var method = CreateMethod("doWork", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.NeedsGenericStaticDispatch(env, parentDecl));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_AssociatedTypeParam_ReturnsFalse()
    {
        // Associated type reference τ_0_0.Element references parent's generic param → can't erase
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var method = CreateMethod("getValue", parentDecl, moduleDecl);
        method.CSSignature = new List<ArgumentDecl>
        {
            new ArgumentDecl
            {
                SwiftTypeSpec = TupleTypeSpec.Empty,
                Name = "_result",
                PrivateName = "_result",
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null
            },
            new ArgumentDecl
            {
                SwiftTypeSpec = new AssociatedTypeReferenceSpec("τ_0_0", "Element"),
                Name = "element",
                PrivateName = "element",
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null
            }
        };
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClassParent_StaticMethod_ReturnsTrue()
    {
        // A static on a generic class takes its metatype as self, which the direct P/Invoke has
        // no slot for. The static-dispatch wrapper rebuilds the metatype from the caller's
        // metadata and calls the member from Swift, so the wrapper is the route, not a decline.
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var method = CreateMethod("create", parentDecl, moduleDecl);
        method.MethodType = MethodType.Static;
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OpenableGenericMethod_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("doWork", parentDecl, moduleDecl);
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("T", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var env = new MethodEnvironment(method, typeDb);

        // An unconstrained method-own generic parameter is reconstructed by opening its metadata
        // pointer inside the wrapper, so the member routes through a wrapper rather than a direct
        // CallConvSwift P/Invoke that would have to pass an untyped self.
        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericMethodReturningItsOwnParameter_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethodWithReturn("doWork", new NamedTypeSpec("T"), parentDecl, moduleDecl);
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("T", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var env = new MethodEnvironment(method, typeDb);

        // The managed side sizes the indirect result from T metadata, while the Swift opening
        // body writes it using the local opened type.
        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_AsyncMethod_ReturnsFalse()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("doWork", parentDecl, moduleDecl);
        method.IsAsync = true;
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_AlreadyUsesWrapperLibrary_ReturnsFalse()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("doWork", parentDecl, moduleDecl);
        method.UsesWrapperLibrary = true;
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_HasCdeclPropertyWrapper_ReturnsFalse()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("doWork", parentDecl, moduleDecl);
        method.UsesCdeclPropertyWrapper = true;
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_CdeclCompatibleClosureParameter_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int") }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodWithParam("doWork", closureType, "callback", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_FrozenStructClosureParameter_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        // String (frozen struct) is now Cdecl-compatible via heap allocation in closure adapter
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.String") }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodWithParam("doWork", closureType, "callback", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_ProtocolExistentialParam_ReturnsTrue()
    {
        // Existential params are now supported in @_cdecl wrappers via UnsafeRawPointer + .load(as:)
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Cacheable", TypeRecordFlags.None, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var protocolSpec = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Cacheable") });
        var method = CreateMethodWithParam("doWork", protocolSpec, "cache", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_ProtocolExistentialReturn_ReturnsTrue()
    {
        // Existential returns are now supported in @_cdecl wrappers via indirect result pointer
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Cacheable", TypeRecordFlags.None, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var protocolSpec = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Cacheable") });
        var method = CreateMethodWithReturn("doWork", protocolSpec, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_AcceptsResultParameter()
    {
        // Result<T,E> now supported — passes through via UnsafeRawPointer transport
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var resultSpec = new NamedTypeSpec("Swift.Result");
        resultSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        resultSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Error"));
        var method = CreateMethodWithParam("doWork", resultSpec, "result", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_ResultReturn_NowSupported()
    {
        // Result<T,E> return now supported via IndirectResult
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var resultSpec = new NamedTypeSpec("Swift.Result");
        resultSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        resultSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Error"));
        var method = CreateMethodWithReturn("doWork", resultSpec, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OpaqueReturn_ReturnsTrue()
    {
        // Opaque returns (some Protocol) are now supported — @_cdecl wrapper boxes into existential.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var opaqueReturn = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Equatable") })
        {
            IsOpaque = true
        };
        var method = CreateMethodWithReturn("doWork", opaqueReturn, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_ActorType_ReturnsFalse()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Counter");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Counter", moduleDecl);
        parentDecl.IsActor = true;
        var method = CreateMethod("increment", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_SimpleInstanceMethod_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("doWork", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_StaticMethod_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("doWork", parentDecl, moduleDecl);
        method.MethodType = MethodType.Static;
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_ThrowingMethod_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("doWork", parentDecl, moduleDecl);
        method.Throws = true;
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_MutatingMethod_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("MyType", moduleDecl);
        var method = CreateMethod("mutate", parentDecl, moduleDecl);
        method.IsMutating = true;
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_FreeFunction_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Dummy");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var method = CreateFreeFunction("globalHelper", moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_FreeFunction_NoAsyncLibrary_ReturnsFalse()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Dummy");
        // AsyncLibraryName is null — not in xcframework mode

        var method = CreateFreeFunction("globalHelper", moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_FreeFunction_OpenableGenericMethod_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Dummy");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var method = CreateFreeFunction("globalHelper", moduleDecl);
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("T", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var env = new MethodEnvironment(method, typeDb);

        // A free function is already at module scope, which is where the opening wrapper has to
        // live, so its own generic parameters open exactly as an instance method's do.
        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_FreeFunction_GenericMethodReturningItsOwnParameter_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Dummy");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var method = CreateFreeFunctionWithReturn("globalHelper", new NamedTypeSpec("T"), moduleDecl);
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("T", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_PerMemberMainActor_ReturnsTrue()
    {
        // @MainActor on individual methods is now allowed — synchronous gate lift
        var (moduleDecl, typeDb) = CreateTestEnvironment("Session");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Session", moduleDecl);
        var method = CreateMethod("process", parentDecl, moduleDecl);
        method.IsActorIsolated = true;
        method.IsMainActorIsolated = true;
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_PerMemberCustomActor_ReturnsFalse()
    {
        // Custom global actor (e.g., @ProcessingActor) on individual methods is still blocked
        var (moduleDecl, typeDb) = CreateTestEnvironment("Session");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Session", moduleDecl);
        var method = CreateMethod("process", parentDecl, moduleDecl);
        method.IsActorIsolated = true;
        // IsMainActorIsolated stays false — this is a custom actor
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_MainActorParent_ReturnsTrue()
    {
        // @MainActor parent types are now allowed — synchronous gate lift
        var (moduleDecl, typeDb) = CreateTestEnvironment("ViewModel");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("ViewModel", moduleDecl);
        parentDecl.IsMainActorIsolated = true;
        var method = CreateMethod("refresh", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_SpiProtectedMethod_ReturnsFalse()
    {
        // Regression test (Issue K): @_spi protected methods — wrapper can't access
        // them without @_spi import
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("errorCode", parentDecl, moduleDecl);
        method.IsSpiProtected = true;
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_MetatypeParameter_ReturnsFalse()
    {
        // S2: Methods with Any.Type parameters generate bare "Type" in Swift which
        // doesn't exist as a type name, causing compilation errors.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethodWithParam("doWork", new NamedTypeSpec("Any.Type"), "metaType", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_QualifiedMetatypeParameter_ReturnsFalse()
    {
        // Module.SomeType.Type pattern
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethodWithParam("doWork", new NamedTypeSpec("TestModule.Config.Type"), "configType", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_MetatypeReturn_ReturnsFalse()
    {
        // S2: Metatype return types also not C-representable
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethodWithReturn("getType", new NamedTypeSpec("Any.Type"), parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalMetatypeParameter_ReturnsFalse()
    {
        // Optional<AnyClass.Type> collapses to AnyType in MetatypeStrategy and emits a bare
        // "Type" token in C# unless we filter Optional-wrapped metatypes here too.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalMetatype = new NamedTypeSpec("Swift.Optional");
        optionalMetatype.GenericParameters.Add(new NamedTypeSpec("AnyClass.Type"));
        var method = CreateMethodWithParam("doWork", optionalMetatype, "metaType", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalMetatypeReturn_ReturnsFalse()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalMetatype = new NamedTypeSpec("Swift.Optional");
        optionalMetatype.GenericParameters.Add(new NamedTypeSpec("Any.Type"));
        var method = CreateMethodWithReturn("getType", optionalMetatype, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_NonMetatypeParameter_ReturnsTrue()
    {
        // Normal types should still pass
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethodWithParam("doWork", new NamedTypeSpec("Swift.Int"), "count", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void IsMetatypeType_BareType_ReturnsTrue()
    {
        Assert.True(MethodWrapperEmitter.IsMetatypeType(new NamedTypeSpec("Type")));
    }

    [Fact]
    public void IsMetatypeType_AnyType_ReturnsTrue()
    {
        Assert.True(MethodWrapperEmitter.IsMetatypeType(new NamedTypeSpec("Any.Type")));
    }

    [Fact]
    public void IsMetatypeType_QualifiedType_ReturnsTrue()
    {
        Assert.True(MethodWrapperEmitter.IsMetatypeType(new NamedTypeSpec("TestModule.Foo.Type")));
    }

    [Fact]
    public void IsMetatypeType_NormalType_ReturnsFalse()
    {
        Assert.False(MethodWrapperEmitter.IsMetatypeType(new NamedTypeSpec("Swift.Int")));
    }

    [Fact]
    public void ShouldEmitWrapper_InoutStringParam_ReturnsTrue()
    {
        // Ordinary synchronous method wrappers use one initialized owning String address.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);

        var method = new MethodDecl
        {
            Name = "mutate",
            MangledName = "$s10TestModule_mutate",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                    Name = "value",
                    PrivateName = "value",
                    IsInOut = true,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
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
        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_InoutPrimitiveParam_ReturnsTrue()
    {
        // Primitive inout uses UnsafeMutableRawPointer + var binding + &ref + write-back.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);

        var method = new MethodDecl
        {
            Name = "increment",
            MangledName = "$s10TestModule_increment",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    Name = "count",
                    PrivateName = "count",
                    IsInOut = true,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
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
        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_VariadicSupportedShape_ReturnsTrue()
    {
        // Variadic params (T...) appear as Array<T> in ABI JSON. The supported shape
        // (static, non-generic parent, no method generics, no throws/async, no closures,
        // exactly one Array<T>-shaped param) routes through the unsafeBitCast bridge in
        // MethodWrapperEmitter so the wrapper assigns the variadic Swift method to a
        // function reference of type `(T...) -> R`, then bitCasts to `([T]) -> R`.
        // Covers AppShortcutsBuilder.buildBlock and friends.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);

        var method = new MethodDecl
        {
            Name = "startsWith",
            MangledName = "$s10TestModule_startsWith",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    // ABI JSON represents String... as Array<String>
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Array") { GenericParameters = { new NamedTypeSpec("Swift.String") } },
                    Name = "prefixes",
                    PrivateName = "prefixes",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Bool"),
                    Name = "caseSensitive",
                    PrivateName = "caseSensitive",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            HasVariadicParameter = true // Set by demangler during parsing
        };

        var env = new MethodEnvironment(method, typeDb);
        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
        Assert.True(MethodWrapperEmitter.IsSupportedVariadicShape(env));
    }

    [Fact]
    public void ShouldEmitWrapper_VariadicInstanceMethod_ReturnsTrue()
    {
        // The variadic bitCast bridge operates on a function VALUE: `obj.method` of an instance
        // is the same `(T...) -> R` as `Type.method` of a static, and the wrapper already
        // reconstructs `obj` for every other instance member.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);

        var method = new MethodDecl
        {
            Name = "appendAll",
            MangledName = "$s10TestModule_appendAll",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Array") { GenericParameters = { new NamedTypeSpec("Swift.String") } },
                    Name = "items",
                    PrivateName = "items",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            HasVariadicParameter = true
        };

        var env = new MethodEnvironment(method, typeDb);
        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
        Assert.True(MethodWrapperEmitter.IsSupportedVariadicShape(env));
    }

    [Fact]
    public void ShouldEmitWrapper_VariadicThrowingMethod_ReturnsFalse()
    {
        // Throwing variadic falls outside the supported shape — the bitCast bridge can't
        // round-trip the throws-aware function type cleanly. The fallback path still emits
        // the [Obsolete(SB0001)] direct-CallConvSwift declaration.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);

        var method = new MethodDecl
        {
            Name = "tryAll",
            MangledName = "$s10TestModule_tryAll",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Array") { GenericParameters = { new NamedTypeSpec("Swift.String") } },
                    Name = "items",
                    PrivateName = "items",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = true,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            HasVariadicParameter = true
        };

        var env = new MethodEnvironment(method, typeDb);
        Assert.False(MethodWrapperEmitter.IsSupportedVariadicShape(env));
    }

    [Fact]
    public void ShouldEmitWrapper_NonVariadicArrayParameter_ReturnsTrue()
    {
        // Regular Array<T> parameter (not variadic) should NOT be blocked.
        // Only variadic params (T...) that demangler marks with IsVariadic should be blocked.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);

        var method = new MethodDecl
        {
            Name = "process",
            MangledName = "$s10TestModule_process",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    // Regular Array<String> parameter — not variadic
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Array") { GenericParameters = { new NamedTypeSpec("Swift.String") } },
                    Name = "items",
                    PrivateName = "items",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            HasVariadicParameter = false // Regular array, NOT variadic
        };

        var env = new MethodEnvironment(method, typeDb);
        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void HasCdeclCompatibleFunctionShape_InoutParam_ReturnsTrue()
    {
        // Inout params have a cdecl-compatible shape (UnsafeMutableRawPointer + write-back).
        // Async is blocked separately by CanEmitMember, not by shape check.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);

        var method = new MethodDecl
        {
            Name = "mutateSync",
            MangledName = "$s10TestModule_mutateSync",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    Name = "value",
                    PrivateName = "value",
                    IsInOut = true,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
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
        Assert.True(MethodWrapperEmitter.HasCdeclCompatibleFunctionShape(env));
    }

    [Fact]
    public void HasCdeclCompatibleFunctionShape_ConcreteInoutOnGenericParent_ReturnsTrue()
    {
        // Guard 5c (relaxed): concrete-typed inout on a generic parent is now allowed —
        // the raw pointer is threaded through the protocol boundary as
        // UnsafeMutableRawPointer, with load/call/writeback inside the extension body.
        // Only T-referencing inout is still rejected (see companion test below).
        var (moduleDecl, typeDb) = CreateTestEnvironment("Container");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Container", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };

        var method = new MethodDecl
        {
            Name = "mutate",
            MangledName = "$s10TestModule_mutate",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    Name = "value",
                    PrivateName = "value",
                    IsInOut = true,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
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
        Assert.True(MethodWrapperEmitter.HasCdeclCompatibleFunctionShape(env));
    }

    [Fact]
    public void HasCdeclCompatibleFunctionShape_TReferencingInoutOnGenericParent_ReturnsFalse()
    {
        // Guard 5c (kept): inout whose type references a parent generic parameter still
        // can't use the protocol static-dispatch path — the typed pointer inside the
        // extension body has no concrete type to bind against at the protocol signature
        // level. Falls back to CallConvSwift.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Container");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Container", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };

        var method = new MethodDecl
        {
            Name = "swap",
            MangledName = "$s10TestModule_swap",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("τ_0_0"),
                    Name = "value",
                    PrivateName = "value",
                    IsInOut = true,
                    IsGeneric = true,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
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
        Assert.False(MethodWrapperEmitter.HasCdeclCompatibleFunctionShape(env));
    }

    [Fact]
    public void HasCdeclCompatibleFunctionShape_InoutString_ReturnsFalse()
    {
        // Secondary producers have not qualified initialized String storage/writeback.
        // The shared function-shape gate must retain its default-off capability.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);

        var method = new MethodDecl
        {
            Name = "updateName",
            MangledName = "$s10TestModule_updateName",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                    Name = "name",
                    PrivateName = "name",
                    IsInOut = true,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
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
        Assert.False(MethodWrapperEmitter.HasCdeclCompatibleFunctionShape(env));
    }

    #endregion

    #region Nested Frozen Struct Parameter Eligibility

    [Fact]
    public void EvaluateWrapperEligibility_NestedFrozenStructParameter_NotRejectedWithNestedFrozenStructParameter()
    {
        // Non-primitive frozen structs (nested or not) are transported as UnsafeRawPointer and
        // reconstructed in the wrapper body with `load(as: Outer.Inner.self)`, so nesting is
        // no longer a distinguishing parameter refusal.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Outer.Inner", TypeRecordFlags.Frozen, TypeRecordKind.Struct));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethodWithParam(
            "useInner", new NamedTypeSpec("TestModule.Outer.Inner"), "inner", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        var eligibility = MethodWrapperEmitter.EvaluateWrapperEligibility(env);
        Assert.NotEqual("nested_frozen_struct_parameter", eligibility.Reason);
        Assert.True(eligibility.IsWrappable);
    }

    #endregion

    #region Default-Argument Shim Eligibility

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EvaluateWrapperEligibility_OptionalExistentialParam_WrappableExactlyWhenCallingTheShim(bool callsShim)
    {
        // An Optional<non-@objc protocol> parameter needs a proxy conversion the method wrapper
        // does not do, so a method that calls the Swift declaration has no @_cdecl wrapper. A
        // default-argument overload calls a shim that takes that parameter by address, which the
        // wrapper forwards unchanged. Refusing it left the overload on a CallConvSwift call with
        // a SwiftSelf argument, which Mono JIT does not place in x20.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("Session",
            ("TestModule.Adjuster", TypeRecordFlags.None, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var optionalAdjuster = new NamedTypeSpec("Swift.Optional");
        optionalAdjuster.GenericParameters.Add(new NamedTypeSpec("TestModule.Adjuster"));
        var parentDecl = CreateClassDecl("Session", moduleDecl);
        var method = CreateMethodWithParam("apply", optionalAdjuster, "adjuster", parentDecl, moduleDecl)
            with { CallsDefaultArgumentShim = callsShim };
        var env = new MethodEnvironment(method, typeDb);
        Assert.True(OptionalPointerWrapperEmitter.ShouldWidenParam(method.CSSignature[1], env.BoundGenericsHandler));

        var eligibility = MethodWrapperEmitter.EvaluateWrapperEligibility(env);

        Assert.Equal(callsShim, eligibility.IsWrappable);
        if (!callsShim)
            Assert.Equal("unsupported_generic_container", eligibility.Reason);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_DefaultArgumentShim_ForwardsOptionalExistentialAddress()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("Session",
            ("TestModule.Adjuster", TypeRecordFlags.None, TypeRecordKind.Protocol));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var optionalAdjuster = new NamedTypeSpec("Swift.Optional");
        optionalAdjuster.GenericParameters.Add(new NamedTypeSpec("TestModule.Adjuster"));
        var parentDecl = CreateClassDecl("Session", moduleDecl);
        var method = CreateMethodWithParam("apply", optionalAdjuster, "adjuster", parentDecl, moduleDecl)
            with { CallsDefaultArgumentShim = true };
        method.UsesCdeclMethodWrapper = true;
        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol(MethodWrapperEmitter.GetMethodSymbolName("TestModule", "Session", "apply", method.MangledName));

        var sw = new StringWriter();
        MethodWrapperEmitter.EmitSwiftMethodWrapper(
            new SwiftWriter(sw), env, new ModuleEmissionContext(), silgenTarget: "_dbw_apply_Session_1");
        var output = sw.ToString();

        Assert.Contains("_ adjuster: Swift.UnsafeRawPointer", output);
        Assert.Contains("_dbw_apply_Session_1(adjuster)", output);
        // The shim reads the existential from the address; the wrapper never loads it.
        Assert.DoesNotContain("assumingMemoryBound", output);
    }

    #endregion

    #region Variadic Instance Shape

    [Fact]
    public void IsSupportedVariadicShape_InstanceNonMutatingOnNonGenericStruct_ReturnsTrue()
    {
        // The variadic bitCast bridge operates on a function VALUE: `obj.method` of an instance
        // is the same `(T...) -> R` as `Type.method` of a static, and the wrapper already
        // reconstructs `obj` for every other instance member.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("MyType", moduleDecl);
        var method = CreateMethodWithParam(
            "appendAll",
            new NamedTypeSpec("Swift.Array") { GenericParameters = { new NamedTypeSpec("Swift.Int32") } },
            "values",
            parentDecl, moduleDecl);
        method.HasVariadicParameter = true;

        var env = new MethodEnvironment(method, typeDb);
        Assert.True(MethodWrapperEmitter.IsSupportedVariadicShape(env));
        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void IsSupportedVariadicShape_InstanceMutatingOnNonGenericStruct_ReturnsFalse()
    {
        // A `mutating` method cannot be referenced as a function value at all, so the bridge
        // has no Swift that compiles.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("MyType", moduleDecl);
        var method = CreateMethodWithParam(
            "appendAll",
            new NamedTypeSpec("Swift.Array") { GenericParameters = { new NamedTypeSpec("Swift.Int32") } },
            "values",
            parentDecl, moduleDecl);
        method.HasVariadicParameter = true;
        method.IsMutating = true;

        var env = new MethodEnvironment(method, typeDb);
        Assert.False(MethodWrapperEmitter.IsSupportedVariadicShape(env));
    }

    [Fact]
    public void IsSupportedVariadicShape_StaticOnNonGenericStruct_ReturnsTrue()
    {
        // A static variadic on a non-generic parent remains the original supported shape:
        // `Type.method` is already `(T...) -> R`, which the bitCast bridge assigns and recasts.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("MyType", moduleDecl);
        var method = CreateMethodWithParam(
            "startsWith",
            new NamedTypeSpec("Swift.Array") { GenericParameters = { new NamedTypeSpec("Swift.Int32") } },
            "values",
            parentDecl, moduleDecl);
        method.MethodType = MethodType.Static;
        method.HasVariadicParameter = true;

        var env = new MethodEnvironment(method, typeDb);
        Assert.True(MethodWrapperEmitter.IsSupportedVariadicShape(env));
        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void IsSupportedVariadicShape_InstanceOnGenericParent_ReturnsFalse()
    {
        // Generic parents still fall outside the bridge: forming the function value would
        // require reconstructing the bound metatype, which this shape does not do.
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var method = CreateMethodWithParam(
            "appendAll",
            new NamedTypeSpec("Swift.Array") { GenericParameters = { new NamedTypeSpec("Swift.Int32") } },
            "values",
            parentDecl, moduleDecl);
        method.HasVariadicParameter = true;

        var env = new MethodEnvironment(method, typeDb);
        Assert.False(MethodWrapperEmitter.IsSupportedVariadicShape(env));
    }

    #endregion

    #region Symbol Name Tests

    [Fact]
    public void GetMethodSymbolName_Format()
    {
        var symbol = MethodWrapperEmitter.GetMethodSymbolName("ImagePipeline", "ImageService", "loadImage", "$s13ImagePipeline12ImageServiceC9loadImageyyF");
        Assert.StartsWith("SBW_ImagePipeline_ImageService_loadImage_", symbol);
    }

    [Fact]
    public void GetMethodSymbolName_NestedTypeDotReplaced()
    {
        var symbol = MethodWrapperEmitter.GetMethodSymbolName("ImagePipeline", "Outer.Inner", "doWork", "$s_mangled");
        Assert.Contains("Outer_Inner", symbol);
        Assert.DoesNotContain("Outer.Inner", symbol);
    }

    [Fact]
    public void GetMethodSymbolName_UniqueAcrossOverloads()
    {
        var sym1 = MethodWrapperEmitter.GetMethodSymbolName("Mod", "Type", "method", "$s_mangled1");
        var sym2 = MethodWrapperEmitter.GetMethodSymbolName("Mod", "Type", "method", "$s_mangled2");
        Assert.NotEqual(sym1, sym2);
    }

    [Fact]
    public void GetMethodSymbolName_FreeFunction_UsesFreeSegment()
    {
        var symbol = MethodWrapperEmitter.GetMethodSymbolName("TestModule", "Free", "globalHelper", "$s_mangled_free");
        Assert.StartsWith("SBW_TestModule_Free_globalHelper_", symbol);
    }

    [Fact]
    public void ShouldEmitWrapper_TupleReturn_ReturnsTrue()
    {
        // Tuple returns are now routed through IndirectResult (resultPtr buffer)
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var tupleReturn = new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int"), new NamedTypeSpec("Swift.Int") });
        var method = CreateMethodWithReturn("getPair", tupleReturn, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_DynamicSelfReturn_StructParent_ReturnsFalse()
    {
        // DynamicSelf (Self) on struct parents blocked — Unmanaged requires class type
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyStruct");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("MyStruct", moduleDecl);
        var selfReturn = new NamedTypeSpec("Self");
        var method = CreateMethodWithReturn("create", selfReturn, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    #endregion

    #region Emission Tests

    [Fact]
    public void EmitSwiftMethodWrapper_TupleReturn_UsesResultPtr()
    {
        // Tuple returns use resultPtr.initializeMemory(as: (T1, T2).self)
        var (swiftWriter, sw, method, env, ctx) = CreateMethodTestSetup(
            "getPair",
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int"), new NamedTypeSpec("Swift.Int") }),
            isClass: true);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        // Must have resultPtr parameter
        Assert.Contains("_ resultPtr: Swift.UnsafeMutableRawPointer", output);
        // Must use initializeMemory for tuple
        Assert.Contains("initializeMemory(as: (Swift.Int, Swift.Int).self", output);
        // Function signature must not have a return clause (indirect result — Void return)
        Assert.Matches(@"public func _sbw_.*\) \{", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_DynamicSelfReturn_ReturnsClassPointer()
    {
        // DynamicSelf returns use Unmanaged.passRetained().toOpaque()
        var (swiftWriter, sw, method, env, ctx) = CreateMethodTestSetup(
            "configure",
            new NamedTypeSpec("Self"),
            isClass: true);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        // Must have UnsafeMutableRawPointer return type
        Assert.Contains("-> Swift.UnsafeMutableRawPointer", output);
        // Must use Unmanaged.passRetained for class pointer return
        Assert.Contains("Swift.Unmanaged.passRetained(", output);
        Assert.Contains(".toOpaque()", output);
        // Must NOT have resultPtr parameter
        Assert.DoesNotContain("resultPtr", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_ClassInstance_UnmanagedSelf()
    {
        var (swiftWriter, sw, method, env, ctx) = CreateMethodTestSetup(
            "doWork", TupleTypeSpec.Empty, isClass: true);
        env.PromoteSymbol("SBW_TestModule_MyType_doWork_abc12345");
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        Assert.Contains("@_cdecl(\"SBW_TestModule_MyType_doWork_abc12345\")", output);
        Assert.Contains("_ self_: Swift.UnsafeMutableRawPointer", output);
        Assert.Contains("Swift.Unmanaged<TestModule.MyType>.fromOpaque(self_).takeUnretainedValue()", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_StructNonMutating_LoadSelf()
    {
        var (swiftWriter, sw, method, env, ctx) = CreateMethodTestSetup(
            "getValue", new NamedTypeSpec("Swift.Int"), isClass: false);
        env.PromoteSymbol("SBW_TestModule_MyType_getValue_abc12345");
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ self_: Swift.UnsafeRawPointer", output);
        Assert.Contains("self_.assumingMemoryBound(to: TestModule.MyType.self).pointee", output);
        Assert.Contains("-> Swift.Int", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_StructMutating_PointerAccess()
    {
        var (swiftWriter, sw, method, env, ctx) = CreateMethodTestSetup(
            "mutate", TupleTypeSpec.Empty, isClass: false);
        env.PromoteSymbol("SBW_TestModule_MyType_mutate_abc12345");
        method.IsMutating = true;
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ self_: Swift.UnsafeMutableRawPointer", output);
        Assert.Contains("self_.assumingMemoryBound(to: TestModule.MyType.self).pointee", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_StaticMethod_NoSelfParam()
    {
        var (swiftWriter, sw, method, env, ctx) = CreateMethodTestSetup(
            "create", new NamedTypeSpec("Swift.Int"), isClass: true);
        env.PromoteSymbol("SBW_TestModule_MyType_create_abc12345");
        method.MethodType = MethodType.Static;
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        Assert.DoesNotContain("self_", output);
        Assert.Contains("TestModule.MyType.create", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_ThrowingMethod_ErrorOut()
    {
        var (swiftWriter, sw, method, env, ctx) = CreateMethodTestSetup(
            "doWork", TupleTypeSpec.Empty, isClass: true);
        env.PromoteSymbol("SBW_TestModule_MyType_doWork_abc12345");
        method.Throws = true;
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ errorOut: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>", output);
        Assert.Contains("do {", output);
        Assert.Contains("try obj.doWork()", output);
        Assert.Contains("errorOut.pointee = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()", output);
        var clearAt = output.IndexOf("errorOut.pointee = nil", StringComparison.Ordinal);
        Assert.True(clearAt >= 0 && clearAt < output.IndexOf("do {", StringComparison.Ordinal),
            $"The method wrapper must clear errorOut before executing Swift code.\n{output}");
    }

    [Fact]
    public void EmitSwiftMethodWrapper_StringReturn_Utf8SlicePattern()
    {
        var (swiftWriter, sw, method, env, ctx) = CreateMethodTestSetup(
            "getName", new NamedTypeSpec("Swift.String"), isClass: true);
        env.PromoteSymbol("SBW_TestModule_MyType_getName_abc12345");
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ resultPtr: Swift.UnsafeMutableRawPointer", output);
        Assert.Contains("SBW_Utf8Slice", output);
        Assert.Contains("utf8", output);
        Assert.Contains("Swift.UnsafeMutablePointer<Swift.UInt8>.allocate", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_ClassReturn_PassRetained()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.OtherClass", TypeRecordFlags.None, TypeRecordKind.Class));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethodWithReturn("getOther", new NamedTypeSpec("TestModule.OtherClass"), parentDecl, moduleDecl);

        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol("SBW_TestModule_MyType_getOther_abc12345");
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        Assert.Contains("-> Swift.UnsafeMutableRawPointer", output);
        Assert.Contains("Swift.Unmanaged.passRetained(", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_BoolReturn_Int8Conversion()
    {
        var (swiftWriter, sw, method, env, ctx) = CreateMethodTestSetup(
            "isValid", new NamedTypeSpec("Swift.Bool"), isClass: true);
        env.PromoteSymbol("SBW_TestModule_MyType_isValid_abc12345");
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        Assert.Contains("-> Swift.Int8", output);
        Assert.Contains("? 1 : 0", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_SimpleEnumReturn_RawValue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.Status", TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, TypeRecordKind.Enum, "Swift.Int"));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethodWithReturn("getStatus", new NamedTypeSpec("TestModule.Status"), parentDecl, moduleDecl);

        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol("SBW_TestModule_MyType_getStatus_abc12345");
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        Assert.Contains("-> Swift.Int", output);
        Assert.Contains(".rawValue)", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_InitializesIndirectResultWithConcreteType()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.BigStruct", TypeRecordFlags.None, TypeRecordKind.Struct));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethodWithReturn("getBigStruct", new NamedTypeSpec("TestModule.BigStruct"), parentDecl, moduleDecl);

        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol("SBW_TestModule_MyType_getBigStruct_abc12345");
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();

        Assert.Contains("_ resultPtr: Swift.UnsafeMutableRawPointer", output);
        Assert.Contains("initializeMemory", output);

        Assert.Contains("TestModule.BigStruct.self", output);
        Assert.DoesNotContain("(TestModule.BigStruct).self", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_MainActor_PropagatedToCdecl()
    {
        // @MainActor IS propagated to @_cdecl wrappers — Swift 6 requires the caller
        // to share isolation context. @MainActor on @_cdecl is compile-time only (no ABI change).
        var (swiftWriter, sw, method, env, ctx) = CreateMethodTestSetup(
            "doWork", TupleTypeSpec.Empty, isClass: true, isMainActorIsolated: true);
        env.PromoteSymbol("SBW_TestModule_MyType_doWork_abc12345");
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        Assert.Contains("@MainActor", output);
        Assert.Contains("@_cdecl", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_Dedup_PreventsDuplicate()
    {
        var (swiftWriter, sw, method, env, ctx) = CreateMethodTestSetup(
            "doWork", TupleTypeSpec.Empty, isClass: true);
        env.PromoteSymbol("SBW_TestModule_MyType_doWork_abc12345");
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        // First emission
        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var firstOutput = sw.ToString();

        // Second emission with same symbol — should be no-op
        var sw2 = new StringWriter();
        var swiftWriter2 = new SwiftWriter(sw2);
        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter2, env, ctx);
        var secondOutput = sw2.ToString();

        Assert.Contains("@_cdecl", firstOutput);
        Assert.DoesNotContain("@_cdecl", secondOutput);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_WithIntParam()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethodWithParam("setCount", new NamedTypeSpec("Swift.Int"), "count", parentDecl, moduleDecl);

        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol("SBW_TestModule_MyType_setCount_abc12345");
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        Assert.Contains("_ count: Swift.Int", output);
        Assert.Contains("count: count", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_ThrowingWithReturn_HasSentinel()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.OtherClass", TypeRecordFlags.None, TypeRecordKind.Class));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethodWithReturn("getOther", new NamedTypeSpec("TestModule.OtherClass"), parentDecl, moduleDecl);
        method.Throws = true;
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol("SBW_TestModule_MyType_getOther_abc12345");
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        Assert.Contains("errorOut", output);
        Assert.Contains("do {", output);
        Assert.Contains("} catch {", output);
        // Should have sentinel return in catch block for class pointer return
        Assert.Contains("UnsafeMutableRawPointer(bitPattern: 1)!", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_FreeFunction_NoSelfParam()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Dummy");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var method = CreateFreeFunction("globalHelper", moduleDecl);
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol("SBW_TestModule_Free_globalHelper_abc12345");
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        Assert.Contains("@_cdecl(\"SBW_TestModule_Free_globalHelper_abc12345\")", output);
        Assert.DoesNotContain("self_", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_FreeFunction_CallExpression_NoTypePrefix()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Dummy");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var method = CreateFreeFunctionWithReturn("computeValue", new NamedTypeSpec("Swift.Int"), moduleDecl);
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol("SBW_TestModule_Free_computeValue_abc12345");
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        // Free function call should NOT have a type prefix like "TestModule.MyType.computeValue"
        Assert.DoesNotContain("TestModule.", output.Split("@_cdecl")[1]); // After @_cdecl line, no module prefix in call
        Assert.Contains("computeValue()", output);
    }

    // A gate-reduced overload drops trailing defaulted parameters and lets Swift supply them at the
    // call. On a generic class the dispatch protocol used to declare the REDUCED signature as its
    // requirement, which the class's full declaration cannot witness (Swift never uses default
    // arguments to satisfy a requirement), so the conformance failed and withdrew the wrapper. The
    // requirement must be one the conformance itself implements, calling the declaration with the
    // kept arguments.
    [Fact]
    public void EmitSwiftMethodWrapper_GenericClassGateReducedOverload_ForwardsThroughItsOwnWitness()
    {
        var (output, _) = EmitGenericBoxPurge(gateReduced: true);

        var requirement = System.Text.RegularExpressions.Regex.Match(
            output, @"private protocol _SBW_P_\w+ \{\s*func (\w+)\(animatingDifferences: Swift.Bool\)");
        Assert.True(requirement.Success, output);
        var requirementName = requirement.Groups[1].Value;
        Assert.NotEqual("purge", requirementName);
        // The conformance implements the requirement by calling the declaration with the kept
        // arguments, so the dropped defaults are filled in by Swift.
        Assert.Matches(@"extension TestModule\.GenericBox: _SBW_P_\w+ \{\s*func " + requirementName
            + @"\(animatingDifferences: Swift.Bool\) \{\s*return self\.purge\(animatingDifferences: animatingDifferences\)", output);
        Assert.Contains($"obj.{requirementName}(animatingDifferences: ", output);
        Assert.DoesNotContain("obj.purge(", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_GenericClassFullOverload_RequirementIsTheDeclarationItself()
    {
        var (output, _) = EmitGenericBoxPurge(gateReduced: false);

        Assert.Contains("func purge(animatingDifferences: Swift.Bool)", output);
        Assert.Matches(@"extension TestModule\.GenericBox: _SBW_P_\w+ \{\}", output);
        Assert.Contains("obj.purge(animatingDifferences: ", output);
    }

    private (string output, MethodDecl method) EmitGenericBoxPurge(bool gateReduced)
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var method = CreateMethod("purge", parentDecl, moduleDecl);
        method.CSSignature.Add(new ArgumentDecl
        {
            SwiftTypeSpec = new NamedTypeSpec("Swift.Bool"),
            Name = "animatingDifferences",
            PrivateName = "animatingDifferences",
            IsInOut = false,
            IsGeneric = false,
            HasDefaultArg = true,
            ParentDecl = method,
            ModuleDecl = moduleDecl
        });
        method.IsGateReducedOverload = gateReduced;
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;
        method.UsesFreeFunctionWrapper = true;
        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol("SBW_TestModule_GenericBox_purge");
        var sw = new StringWriter();

        MethodWrapperEmitter.EmitSwiftMethodWrapper(new SwiftWriter(sw), env, new ModuleEmissionContext());
        return (sw.ToString(), method);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_GenericClassParent_EmitsProtocolErasure()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var method = CreateMethod("reset", parentDecl, moduleDecl);
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;
        method.UsesFreeFunctionWrapper = true;
        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol("SBW_TestModule_GenericBox_reset");
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        // Protocol-based type erasure
        Assert.Contains("private protocol _SBW_P_", output);
        Assert.Contains("func reset()", output);
        Assert.Contains("extension TestModule.GenericBox:", output);
        // Metadata parameter
        Assert.Contains("_ _metadata0: Swift.UnsafeRawPointer", output);
        // Self reconstruction via AnyObject
        Assert.Contains("Swift.Unmanaged<Swift.AnyObject>.fromOpaque(self_).takeUnretainedValue() as! any _SBW_P_", output);
        // Should NOT use concrete type
        Assert.DoesNotContain("Swift.Unmanaged<TestModule.GenericBox>", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_GenericClassParent_TReturnType_UsesMetadataAccessorHelper()
    {
        // Method with T return type on generic class — triggers generic static dispatch path.
        // Verifies _sbw_meta_ helper is emitted and used for metatype reconstruction.
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        // Method returning T (generic param) — needs static dispatch
        var method = CreateMethodWithReturn("getValue", new NamedTypeSpec("τ_0_0"), parentDecl, moduleDecl);
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;
        method.UsesFreeFunctionWrapper = true;
        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol("SBW_TestModule_GenericBox_getValue");
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        // Metadata accessor helper emitted at module scope
        Assert.Contains("_sbw_meta_", output);
        Assert.Contains("dlsym(dlopen(nil, RTLD_LAZY)", output);

        // Metatype dispatch uses helper result, not raw _metadata0
        Assert.Contains("unsafeBitCast(parentMeta, to: Any.Type.self)", output);
        Assert.Contains("as! any _SBW_GSM_", output);

        // Should NOT have the old pattern of directly casting _metadata0
        Assert.DoesNotContain("unsafeBitCast(_metadata0, to: Any.Type.self)", output);
    }

    // Pins the @_cdecl parameter phase order for generic static dispatch wrappers:
    // [result pointer] [arguments] [metadata] [self] [error-out]. This is the ABI ordering
    // the shared parameter-order contract defines; the generic-static-dispatch emitter must
    // keep producing exactly this sequence. Asserted semantically (relative parameter
    // positions in the emitted @_cdecl signature), not via a brittle full-string match.
    [Fact]
    public void EmitSwiftMethodWrapper_GenericStaticDispatch_CdeclPhaseOrder_AllPhases()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        // Instance method `transform(value: T) throws -> T` on a generic class parent —
        // exercises every phase: T return (result ptr), a T-referencing argument, generic
        // metadata, self, and the throwing error-out.
        var method = CreateMethodWithReturn("transform", new NamedTypeSpec("τ_0_0"), parentDecl, moduleDecl);
        method.CSSignature.Add(new ArgumentDecl
        {
            SwiftTypeSpec = new NamedTypeSpec("τ_0_0"),
            Name = "value",
            PrivateName = "value",
            IsInOut = false,
            IsGeneric = true,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        });
        method.Throws = true;
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;
        method.UsesFreeFunctionWrapper = true;
        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol("SBW_TestModule_GenericBox_transform");
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var cdeclParams = ExtractCdeclMethodParamList(sw.ToString());

        int resultPtr = cdeclParams.IndexOf("_ resultPtr:");
        int argument = cdeclParams.IndexOf("_ value:");
        int metadata = cdeclParams.IndexOf("_ _metadata0:");
        int self = cdeclParams.IndexOf("_ self_:");
        int errorOut = cdeclParams.IndexOf("_ errorOut:");

        Assert.True(resultPtr >= 0, $"result pointer missing: {cdeclParams}");
        Assert.True(argument >= 0, $"argument missing: {cdeclParams}");
        Assert.True(metadata >= 0, $"metadata missing: {cdeclParams}");
        Assert.True(self >= 0, $"self missing: {cdeclParams}");
        Assert.True(errorOut >= 0, $"error-out missing: {cdeclParams}");

        // [ResultPtr] [Arguments] [Metadata] [Self] [ErrorOut]
        Assert.True(resultPtr < argument, $"result ptr must precede argument: {cdeclParams}");
        Assert.True(argument < metadata, $"argument must precede metadata: {cdeclParams}");
        Assert.True(metadata < self, $"metadata must precede self: {cdeclParams}");
        Assert.True(self < errorOut, $"self must precede error-out: {cdeclParams}");
    }

    [Fact]
    public void EmitSwiftMethodWrapper_GenericStaticDispatch_CdeclPhaseOrder_ResultMetadataSelf()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        // Generic struct parent, non-throwing `getValue() -> T` with no arguments —
        // pins that metadata sits between the (absent) arguments and self even when only
        // the result pointer, metadata, and self phases are present.
        var parentDecl = CreateStructDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var method = CreateMethodWithReturn("getValue", new NamedTypeSpec("τ_0_0"), parentDecl, moduleDecl);
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;
        method.UsesFreeFunctionWrapper = true;
        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol("SBW_TestModule_GenericBox_getValue");
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var cdeclParams = ExtractCdeclMethodParamList(sw.ToString());

        int resultPtr = cdeclParams.IndexOf("_ resultPtr:");
        int metadata = cdeclParams.IndexOf("_ _metadata0:");
        int self = cdeclParams.IndexOf("_ self_:");

        Assert.True(resultPtr >= 0, $"result pointer missing: {cdeclParams}");
        Assert.True(metadata >= 0, $"metadata missing: {cdeclParams}");
        Assert.True(self >= 0, $"self missing: {cdeclParams}");

        Assert.True(resultPtr < metadata, $"result ptr must precede metadata: {cdeclParams}");
        Assert.True(metadata < self, $"metadata must precede self: {cdeclParams}");
        Assert.DoesNotContain("_ errorOut:", cdeclParams);
    }

    /// <summary>
    /// Extracts the parameter list of the emitted generic-static-dispatch @_cdecl wrapper
    /// (<c>public func _sbw_method_&lt;hash&gt;(...)</c>) so parameter ordering can be asserted
    /// independently of the protocol/extension signatures, which use labeled (order-independent)
    /// parameters and omit the metadata phase.
    /// </summary>
    private static string ExtractCdeclMethodParamList(string output)
    {
        const string marker = "public func _sbw_method_";
        int start = output.IndexOf(marker, System.StringComparison.Ordinal);
        Assert.True(start >= 0, "no generic-static-dispatch @_cdecl wrapper emitted");
        int open = output.IndexOf('(', start);
        int close = output.IndexOf(')', open);
        Assert.True(open >= 0 && close > open, "malformed @_cdecl signature");
        return output.Substring(open + 1, close - open - 1);
    }

    #endregion

    #region UsesCdeclWrapper Computed Property

    [Fact]
    public void UsesCdeclWrapper_MethodWrapper_ReturnsTrue()
    {
        var method = new MethodDecl
        {
            Name = "test",
            MangledName = "test",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            UsesCdeclMethodWrapper = true
        };

        Assert.True(method.UsesCdeclWrapper);
    }

    [Fact]
    public void UsesCdeclWrapper_NoWrapper_ReturnsFalse()
    {
        var method = new MethodDecl
        {
            Name = "test",
            MangledName = "test",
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

    #region BuildProtocolMethodDeclaration Tests

    [Fact]
    public void BuildProtocolMethodDeclaration_UnlabeledParam_EmitsUnderscore()
    {
        // Swift `append(_ element: Int)` — external label is "_", internal name is "element".
        // The parser converts "_" to "arg0" for Name, but if Name is literally "_" (e.g., from
        // a non-ABI-JSON path), it must not produce an empty external label.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";
        var parentDecl = CreateClassDecl("MyType", moduleDecl);

        var method = new MethodDecl
        {
            Name = "append",
            MangledName = "$s10TestModule_append",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    Name = "_",
                    PrivateName = "element",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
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

        var result = MethodWrapperEmitter.BuildProtocolMethodDeclaration(method, env);

        // Must produce valid Swift: `func append(_ element: Int)`, NOT `func append( element: Int)`
        Assert.Contains("_ element: Swift.Int", result);
        Assert.DoesNotContain("( ", result); // no empty external label
    }

    [Fact]
    public void BuildProtocolMethodDeclaration_RepeatedArgumentLabel_IntroducesEachParameterUnderItsOwnName()
    {
        // Swift allows one declaration to repeat an external label as long as the internal names
        // differ — `moveItem(inSection source:, toItem:, inSection destination:)`. The ABI JSON
        // carries only the label, so both parameters arrive under one name; declaring the
        // requirement that way is an invalid redeclaration and the whole wrapper fails to compile.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";
        var parentDecl = CreateClassDecl("MyType", moduleDecl);

        var signature = new List<ArgumentDecl>
        {
            new ArgumentDecl
            {
                SwiftTypeSpec = TupleTypeSpec.Empty,
                Name = "",
                PrivateName = "",
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = moduleDecl
            }
        };
        foreach (var label in new[] { "inSection", "toItem", "inSection" })
        {
            signature.Add(new ArgumentDecl
            {
                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                Name = label,
                PrivateName = "",
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = moduleDecl
            });
        }

        var method = new MethodDecl
        {
            Name = "moveItem",
            MangledName = "$s10TestModule_moveItem",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        var env = new MethodEnvironment(method, typeDb);

        var result = MethodWrapperEmitter.BuildProtocolMethodDeclaration(method, env);

        // Both labels stay — they are what the declaration is matched on. Only the repeat's
        // internal name moves aside, in the short `label:` / explicit `label name:` pair.
        Assert.Contains("inSection: Swift.Int", result);
        Assert.Contains("inSection inSection2: Swift.Int", result);
    }

    #endregion

    #region Noncopyable consuming/borrowing self-reconstruction

    // A ~Copyable parent is detected via an Escapable conformance WITHOUT a Copyable conformance —
    // exactly what IsNonCopyableStructParent checks. Mirrors the ABI JSON shape Swift 6 emits.
    private static StructDecl CreateNonCopyableStructDecl(string name, ModuleDecl moduleDecl)
    {
        var decl = CreateStructDecl(name, moduleDecl);
        decl.IsFrozen = false;
        decl.Conformances.Add(new TypeConformance(
            ConformingType: decl.SwiftTypeName!,
            Protocol: SwiftTypeName.FromModuleQualifiedName("Swift.Escapable"),
            ProtocolConformanceDescriptor: $"$s10TestModule{name.Length}{name}Vs9EscapableAAMc"));
        return decl;
    }

    [Fact]
    public void EmitWrapper_ConsumingSelf_NonCopyable_MovesSelfThroughMutablePointer()
    {
        // `consuming func` on a ~Copyable struct takes ownership of self. The wrapper must move()
        // the value out of the caller-owned buffer — a `.pointee` borrow cannot be consumed
        // (swiftc: "is borrowed and cannot be consumed"). move() needs a MUTABLE raw pointer.
        var (moduleDecl, typeDb) = CreateTestEnvironment("UniqueResource");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateNonCopyableStructDecl("UniqueResource", moduleDecl);
        var method = CreateMethodWithReturn("consumeSelf", new NamedTypeSpec("Swift.Int32"), parentDecl, moduleDecl);
        method.IsConsuming = true;

        var env = new MethodEnvironment(method, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var output = sw.ToString();

        Assert.Contains("_ self_: Swift.UnsafeMutableRawPointer", output);
        Assert.Contains(".move().consumeSelf()", output);
        // The consuming path must NOT borrow self through .pointee (that would fail to compile).
        Assert.DoesNotContain(".pointee.consumeSelf()", output);
        Assert.DoesNotContain("_ self_: Swift.UnsafeRawPointer", output);
    }

    [Fact]
    public void EmitWrapper_BorrowingSelf_NonCopyable_BorrowsSelfThroughPointee()
    {
        // `borrowing func` on a ~Copyable struct is read-only: a non-owning `.pointee` borrow
        // through an immutable raw pointer. It must NOT move() (that would consume the caller's
        // value and require the handle to be marked consumed).
        var (moduleDecl, typeDb) = CreateTestEnvironment("UniqueResource");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateNonCopyableStructDecl("UniqueResource", moduleDecl);
        var method = CreateMethodWithReturn("inspect", new NamedTypeSpec("Swift.Int32"), parentDecl, moduleDecl);
        method.IsBorrowing = true;

        var env = new MethodEnvironment(method, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var output = sw.ToString();

        Assert.Contains("_ self_: Swift.UnsafeRawPointer", output);
        Assert.Contains(".pointee.inspect()", output);
        // Borrowing self must NOT move() the value out of the buffer.
        Assert.DoesNotContain(".move()", output);
        Assert.DoesNotContain("_ self_: Swift.UnsafeMutableRawPointer", output);
    }

    #endregion

    #region Helper Methods

    private static (SwiftWriter swiftWriter, StringWriter sw, MethodDecl method, MethodEnvironment env, ModuleEmissionContext ctx) CreateMethodTestSetup(
        string methodName, TypeSpec returnType, bool isClass, bool isMainActorIsolated = false)
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        TypeDecl parentDecl = isClass
            ? CreateClassDecl("MyType", moduleDecl)
            : CreateStructDecl("MyType", moduleDecl);
        if (isMainActorIsolated)
            parentDecl.IsMainActorIsolated = true;

        var method = CreateMethodWithReturn(methodName, returnType, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        return (swiftWriter, sw, method, env, ctx);
    }

    private static MethodDecl CreateMethod(string name, TypeDecl parentDecl, ModuleDecl moduleDecl)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule_{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static MethodDecl CreateMethodWithReturn(string name, TypeSpec returnType, TypeDecl parentDecl, ModuleDecl moduleDecl)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule_{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = returnType,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static MethodDecl CreateMethodWithParam(string name, TypeSpec paramType, string paramName, TypeDecl parentDecl, ModuleDecl moduleDecl)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule_{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = paramType,
                    Name = paramName,
                    PrivateName = paramName,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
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
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift.Runtime", "SwiftString"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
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
        params (string qualifiedName, TypeRecordFlags flags, TypeRecordKind kind, string? rawValueTypeName)[] extraTypes)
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
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift.Runtime", "SwiftString"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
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

        foreach (var (qualifiedName, flags, kind, rawValue) in extraTypes)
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
                    RawValueTypeName = rawValue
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

    private static (ModuleDecl moduleDecl, TypeDatabase typeDb) CreateTestEnvironmentWithExtraTypes(
        string typeName,
        params (string qualifiedName, TypeRecordFlags flags, TypeRecordKind kind)[] extraTypes)
    {
        return CreateTestEnvironmentWithExtraTypes(typeName,
            extraTypes.Select(t => (t.qualifiedName, t.flags, t.kind, (string?)null)).ToArray());
    }

    private static MethodDecl CreateFreeFunction(string name, ModuleDecl moduleDecl)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule_{name}",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static MethodDecl CreateFreeFunctionWithReturn(string name, TypeSpec returnType, ModuleDecl moduleDecl)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule_{name}",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = returnType,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    #endregion

    #region Optional<reference-type> Guard Tests

    [Fact]
    public void ShouldEmitWrapper_OptionalClassParam_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.MyClass", TypeRecordFlags.None, TypeRecordKind.Class));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("TestModule.MyClass"));
        var method = CreateMethodWithParam("doWork", optionalSpec, "obj", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalObjCBridgedParam_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.UIImage", TypeRecordFlags.ObjCBridged, TypeRecordKind.Struct));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("TestModule.UIImage"));
        var method = CreateMethodWithParam("doWork", optionalSpec, "image", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalUnresolvedAppleObjCParam_ReturnsTrue()
    {
        // UIKit.UITableView: no TypeRecord, classified via fallback heuristic
        // (IsOptionalFallbackModule + HasObjCClassPrefix)
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("UIKit.UITableView"));
        var method = CreateMethodWithParam("doWork", optionalSpec, "table", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalValueTypeParam_ReturnsTrue()
    {
        // Optional<value-type> params are now handled via @_cdecl UnsafeRawPointer + .load(as:)
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var method = CreateMethodWithParam("doWork", optionalSpec, "value", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalStringParam_ReturnsTrue()
    {
        // Optional<String> params are now handled via @_cdecl UnsafeRawPointer + .load(as:)
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        var method = CreateMethodWithParam("doWork", optionalSpec, "name", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_ArrayParam_ReturnsTrue()
    {
        // Array params now handled via @_cdecl UnsafeRawPointer + .load(as:)
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var arraySpec = new NamedTypeSpec("Swift.Array");
        arraySpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var method = CreateMethodWithParam("doWork", arraySpec, "items", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_MixedOptionalRefAndValue_ReturnsTrue()
    {
        // Method with both Optional<Class> and Optional<Int> → now allowed
        // Optional<Class> uses nullable pointer ABI, Optional<Int> uses IndirectResult
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            ("TestModule.MyClass", TypeRecordFlags.None, TypeRecordKind.Class));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);

        var optionalClassSpec = new NamedTypeSpec("Swift.Optional");
        optionalClassSpec.GenericParameters.Add(new NamedTypeSpec("TestModule.MyClass"));

        var optionalIntSpec = new NamedTypeSpec("Swift.Optional");
        optionalIntSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));

        var method = new MethodDecl
        {
            Name = "doWork",
            MangledName = "$s10TestModule_doWork",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = optionalClassSpec,
                    Name = "obj",
                    PrivateName = "obj",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = optionalIntSpec,
                    Name = "count",
                    PrivateName = "count",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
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

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalDoubleReturn_ReturnsTrue()
    {
        // Optional<Double> return now handled via @_cdecl IndirectResult (resultPtr)
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Double"));
        var method = CreateMethodWithReturn("getRate", optionalSpec, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalBoolReturn_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Bool"));
        var method = CreateMethodWithReturn("isEnabled", optionalSpec, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_DictionaryParam_ReturnsTrue()
    {
        // Dictionary params now handled via @_cdecl UnsafeRawPointer + .load(as:)
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var dictSpec = new NamedTypeSpec("Swift.Dictionary");
        dictSpec.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        dictSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var method = CreateMethodWithParam("doWork", dictSpec, "dict", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_ClosureReturn_ReturnsTrue()
    {
        // Closure returns now handled via @_cdecl IndirectResult (resultPtr buffer)
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var closureReturn = new ClosureTypeSpec(
            new NamedTypeSpec("Swift.Int"),
            new NamedTypeSpec("Swift.Int"));
        closureReturn.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = CreateMethodWithReturn("getHandler", closureReturn, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalExistentialReturn_ReturnsFalse()
    {
        // Optional<protocol existential> still blocked — property/method marshalling
        // doesn't convert ExistentialContainer1 to protocol proxy
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var protocolList = new ProtocolListTypeSpec(new List<NamedTypeSpec> { new NamedTypeSpec("Swift.Error") });
        var optionalExistential = new NamedTypeSpec("Swift.Optional");
        optionalExistential.GenericParameters.Add(protocolList);
        var method = CreateMethodWithReturn("getError", optionalExistential, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    #endregion

    #region Protocol Existential Param Guard Tests

    [Fact]
    public void ShouldEmitWrapper_BareExistentialParam_ReturnsTrue()
    {
        // Bare protocol existential params (any Protocol) already handled by
        // GetCdeclParamMapping existential path — no guard blocks them
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var existentialSpec = new ProtocolListTypeSpec(new List<NamedTypeSpec> { new NamedTypeSpec("Swift.Hashable") });
        var method = CreateMethodWithParam("doWork", existentialSpec, "thing", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalExistentialParam_ReturnsFalse()
    {
        // Optional<any Protocol> params still blocked — marshalling doesn't handle
        // ExistentialContainer1 → protocol proxy conversion
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var protocolList = new ProtocolListTypeSpec(new List<NamedTypeSpec> { new NamedTypeSpec("Swift.Hashable") });
        var optionalExistential = new NamedTypeSpec("Swift.Optional");
        optionalExistential.GenericParameters.Add(protocolList);
        var method = CreateMethodWithParam("doWork", optionalExistential, "thing", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_BareExistentialReturn_ReturnsTrue()
    {
        // Bare protocol existential returns handled via @_cdecl IndirectResult
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var existentialSpec = new ProtocolListTypeSpec(new List<NamedTypeSpec> { new NamedTypeSpec("Swift.Hashable") });
        var method = CreateMethodWithReturn("getThing", existentialSpec, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalAnyParam_ReturnsTrue()
    {
        // Optional<Any> (Any?) — empty protocol list. CdeclParamMapper handles via
        // buffer-pointer ABI (UnsafeRawPointer + load(as: Optional<Any>.self)).
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var emptyProtocolList = new ProtocolListTypeSpec();  // Any = empty protocol list
        var optionalAny = new NamedTypeSpec("Swift.Optional");
        optionalAny.GenericParameters.Add(emptyProtocolList);
        var method = CreateMethodWithParam("isEqual", optionalAny, "_", parentDecl, moduleDecl);
        method.CSSignature[0] = new ArgumentDecl
        {
            SwiftTypeSpec = new NamedTypeSpec("Swift.Bool"),
            Name = "",
            PrivateName = "",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalAnyReturn_ReturnsTrue()
    {
        // Optional<Any> (Any?) return type — allowed via existential IndirectResult path
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var emptyProtocolList = new ProtocolListTypeSpec();
        var optionalAny = new NamedTypeSpec("Swift.Optional");
        optionalAny.GenericParameters.Add(emptyProtocolList);
        var method = CreateMethodWithReturn("getAny", optionalAny, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void CdeclParamMapper_OptionalAny_LoadsAsOptionalAnyFromBufferPointer()
    {
        // Optional<Any> at the @_cdecl boundary: C# packs into SwiftOptional<ExistentialContainer0>
        // and passes its 32-byte payload pointer (4-word EC: 3 payload words + 1 metadata pointer;
        // nil via null-metadata extra-inhabitant — Swift's Optional<Any> layout). The wrapper must
        // read the buffer as Optional<Any> via load(as:), not as a single AnyObject pointer — the
        // prior path crashed on value-typed payloads because the EC's first word is the inline
        // payload bytes (e.g. an Int's bit pattern), not a class reference.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var emptyProtocolList = new ProtocolListTypeSpec();
        var optionalAny = new NamedTypeSpec("Swift.Optional");
        optionalAny.GenericParameters.Add(emptyProtocolList);

        var arg = new ArgumentDecl
        {
            SwiftTypeSpec = optionalAny,
            Name = "other",
            PrivateName = "other",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("isEqual", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        var (cdeclParam, reconstruction, callArg) = CdeclParamMapper.Map(arg, "other", env);

        Assert.Contains("Swift.UnsafeRawPointer", cdeclParam);
        Assert.DoesNotContain("UnsafeMutableRawPointer?", cdeclParam);
        Assert.Contains("load(as: Swift.Optional<Any>.self)", reconstruction!);
        Assert.DoesNotContain("Swift.Unmanaged<Swift.AnyObject>", reconstruction!);
        Assert.Contains("other: otherVal", callArg);
    }

    [Fact]
    public void CdeclParamMapper_UnsafeRawBufferPointer_SplitsIntoPtrAndLen()
    {
        // Swift.UnsafeRawBufferPointer is 16 bytes (base + count) — can't flow through
        // @_cdecl as a single struct. CdeclParamMapper splits it into (UnsafeRawPointer?, Int)
        // and reconstructs the stdlib struct inside the wrapper body.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var rawBuf = new NamedTypeSpec("Swift.UnsafeRawBufferPointer");
        var arg = new ArgumentDecl
        {
            SwiftTypeSpec = rawBuf,
            Name = "buffer",
            PrivateName = "buffer",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("readBuffer", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        var (cdeclParam, reconstruction, callArg) = CdeclParamMapper.Map(arg, "buffer", env);

        Assert.Contains("bufferPtr: Swift.UnsafeRawPointer?", cdeclParam);
        Assert.Contains("bufferLen: Swift.Int", cdeclParam);
        Assert.Contains("Swift.UnsafeRawBufferPointer(start: bufferPtr, count: bufferLen)", reconstruction!);
        Assert.Contains("buffer: bufferVal", callArg);
    }

    [Fact]
    public void CdeclParamMapper_UnsafeMutableRawBufferPointer_SplitsIntoMutablePtrAndLen()
    {
        // Swift.UnsafeMutableRawBufferPointer follows the same split as the read-only variant,
        // but Swift sees an UnsafeMutableRawPointer? (mutable) and reconstructs an
        // UnsafeMutableRawBufferPointer so write-back through the buffer mutates the C# memory
        // directly. C# side projects to Span<byte> instead of ReadOnlySpan<byte>.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var mutableRawBuf = new NamedTypeSpec("Swift.UnsafeMutableRawBufferPointer");
        var arg = new ArgumentDecl
        {
            SwiftTypeSpec = mutableRawBuf,
            Name = "buffer",
            PrivateName = "buffer",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("fillBuffer", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        var (cdeclParam, reconstruction, callArg) = CdeclParamMapper.Map(arg, "buffer", env);

        Assert.Contains("bufferPtr: Swift.UnsafeMutableRawPointer?", cdeclParam);
        Assert.Contains("bufferLen: Swift.Int", cdeclParam);
        Assert.Contains("Swift.UnsafeMutableRawBufferPointer(start: bufferPtr, count: bufferLen)", reconstruction!);
        // The read-only initializer must NOT appear — that would silently demote write-back.
        Assert.DoesNotContain("= Swift.UnsafeRawBufferPointer(", reconstruction!);
        Assert.Contains("buffer: bufferVal", callArg);
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalSelfReturn_ClassParent_ReturnsTrue()
    {
        // Optional<Self> return on class parents — Self resolves to concrete class,
        // return emitted as nullable class pointer (UnsafeMutableRawPointer?).
        // Pattern for a static factory method returning Optional<Self> on a class (e.g. decodedObject(fromAPIResponse:) -> Self?).
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var selfSpec = new NamedTypeSpec("Self");
        var optionalSelf = new NamedTypeSpec("Swift.Optional");
        optionalSelf.GenericParameters.Add(selfSpec);
        var method = CreateMethodWithReturn("decodedObject", optionalSelf, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_OptionalSelfReturn_StructParent_ReturnsFalse()
    {
        // Optional<Self> on struct parents blocked — Unmanaged.passRetained requires class type.
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyStruct");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("MyStruct", moduleDecl);
        var selfSpec = new NamedTypeSpec("Self");
        var optionalSelf = new NamedTypeSpec("Swift.Optional");
        optionalSelf.GenericParameters.Add(selfSpec);
        var method = CreateMethodWithReturn("tryCreate", optionalSelf, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void CdeclReturnMapping_OptionalSelf_MapsToOptionalClassPointer()
    {
        // Verify CdeclReturnMapping.Classify produces OptionalClassPointer for Self?.
        var (_, typeDb) = CreateTestEnvironment("MyType");

        var selfSpec = new NamedTypeSpec("Self");
        var optionalSelf = new NamedTypeSpec("Swift.Optional");
        optionalSelf.GenericParameters.Add(selfSpec);

        var (mapping, needsResultPtr) = CdeclReturnMapping.Classify(optionalSelf, typeDb);

        Assert.Equal(CdeclReturnKind.OptionalClassPointer, mapping.Kind);
        Assert.Equal("Swift.UnsafeMutableRawPointer?", mapping.CdeclReturnType);
        Assert.False(needsResultPtr);
    }

    #endregion

    #region Collection Container Guard Tests

    [Fact]
    public void ShouldEmitWrapper_SetParam_ReturnsTrue()
    {
        // Set params now handled via @_cdecl UnsafeRawPointer + .load(as:)
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var setSpec = new NamedTypeSpec("Swift.Set");
        setSpec.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        var method = CreateMethodWithParam("doWork", setSpec, "items", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_ArrayReturn_ReturnsTrue()
    {
        // Array returns now handled via @_cdecl IndirectResult
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var arraySpec = new NamedTypeSpec("Swift.Array");
        arraySpec.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        var method = CreateMethodWithReturn("getItems", arraySpec, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void ShouldEmitWrapper_DictionaryReturn_ReturnsTrue()
    {
        // Dictionary returns now handled via @_cdecl IndirectResult
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var dictSpec = new NamedTypeSpec("Swift.Dictionary");
        dictSpec.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        dictSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var method = CreateMethodWithReturn("getDict", dictSpec, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void IsSupportedCollectionType_Array_ReturnsTrue()
    {
        var arraySpec = new NamedTypeSpec("Swift.Array");
        arraySpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        Assert.True(MethodWrapperEmitter.IsSupportedCollectionType(arraySpec));
    }

    [Fact]
    public void IsSupportedCollectionType_Dictionary_ReturnsTrue()
    {
        var dictSpec = new NamedTypeSpec("Swift.Dictionary");
        dictSpec.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        dictSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        Assert.True(MethodWrapperEmitter.IsSupportedCollectionType(dictSpec));
    }

    [Fact]
    public void IsSupportedCollectionType_Set_ReturnsTrue()
    {
        var setSpec = new NamedTypeSpec("Swift.Set");
        setSpec.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        Assert.True(MethodWrapperEmitter.IsSupportedCollectionType(setSpec));
    }

    [Fact]
    public void IsSupportedCollectionType_Result_ReturnsFalse()
    {
        var resultSpec = new NamedTypeSpec("Swift.Result");
        resultSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        resultSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Error"));
        Assert.False(MethodWrapperEmitter.IsSupportedCollectionType(resultSpec));
    }

    [Fact]
    public void IsSupportedCollectionType_Optional_ReturnsFalse()
    {
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        Assert.False(MethodWrapperEmitter.IsSupportedCollectionType(optionalSpec));
    }

    #endregion

    #region IsOptionalWithReferenceInner Helper Tests

    [Fact]
    public void IsOptionalWithReferenceInner_UnresolvedAppleFrameworkType_ReturnsTrue()
    {
        // UIKit.UITableView: no TypeRecord but matching fallback heuristic
        var typeDb = new TypeDatabase();
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("UIKit.UITableView"));

        Assert.True(CdeclParamMapper.IsOptionalWithReferenceInner(optionalSpec, typeDb));
    }

    [Fact]
    public void IsOptionalWithReferenceInner_UnresolvedAppleValueType_ReturnsFalse()
    {
        // UIKit.UIEdgeInsets: known Apple value type in ValueTypes exclusion set,
        // excluded by IsKnownValueType in both IsObjCModuleType and IsOptionalObjCBridged
        var typeDb = new TypeDatabase();
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("UIKit.UIEdgeInsets"));

        Assert.False(CdeclParamMapper.IsOptionalWithReferenceInner(optionalSpec, typeDb));
    }

    [Fact]
    public void IsOptionalWithReferenceInner_UnresolvedApplePointerType_ReturnsFalse()
    {
        // Swift.UnsafeMutablePointer: rejected by IsPointerType guard
        var typeDb = new TypeDatabase();
        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("Swift.UnsafeMutablePointer"));

        Assert.False(CdeclParamMapper.IsOptionalWithReferenceInner(optionalSpec, typeDb));
    }

    [Fact]
    public void IsOptionalWithReferenceInner_NonOptionalType_ReturnsFalse()
    {
        var typeDb = new TypeDatabase();
        Assert.False(CdeclParamMapper.IsOptionalWithReferenceInner(new NamedTypeSpec("Swift.Int"), typeDb));
    }

    [Fact]
    public void IsOptionalWithReferenceInner_NSStringTypedefStruct_ReturnsFalse()
    {
        // NSString typedef structs (e.g., CALayerContentsGravity) are ObjC-bridged in the type
        // database but are Swift structs wrapping NSString — not class instances.
        // Unmanaged<T>.passRetained() requires a class, so these must NOT be classified as
        // reference types. Regression test for NSString typedef carveout.
        var typeDb = new TypeDatabase();
        var quartzModule = new ModuleTypeDatabase("QuartzCore", "/usr/lib/libQuartzCore.dylib");
        quartzModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("QuartzCore.CALayerContentsGravity"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("CoreAnimation", "CALayerContentsGravity"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("QuartzCore.CALayerContentsGravity"),
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.ObjCBridged,
                Kind = TypeRecordKind.Struct
            });
        typeDb.AddModuleDatabase(quartzModule);

        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("QuartzCore.CALayerContentsGravity"));

        Assert.False(CdeclParamMapper.IsOptionalWithReferenceInner(optionalSpec, typeDb));
    }

    [Fact]
    public void IsOptionalWithReferenceInner_ObjCBridgedStruct_ReturnsTrue()
    {
        // ObjC-bridged structs use nullable pointer ABI via Unmanaged<AnyObject> bridge.
        // Getter: `as AnyObject` boxes the struct. Setter: `takeUnretainedValue() as! T` unboxes.
        var typeDb = new TypeDatabase();
        var uikitModule = new ModuleTypeDatabase("UIKit", "/usr/lib/libUIKit.dylib");
        uikitModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("UIKit.UIFont.Weight"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("UIKit", "UIFontWeight"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("UIKit.UIFont.Weight"),
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.ObjCBridged,
                Kind = TypeRecordKind.Struct
            });
        typeDb.AddModuleDatabase(uikitModule);

        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("UIKit.UIFont.Weight"));

        Assert.True(CdeclParamMapper.IsOptionalWithReferenceInner(optionalSpec, typeDb));
    }

    [Fact]
    public void IsOptionalWithReferenceInner_ObjCRootedStruct_ReturnsFalse()
    {
        // EC-4: ObjC-rooted structs (e.g., PHPickerResult) should NOT be treated as reference types.
        var typeDb = new TypeDatabase();
        var photosModule = new ModuleTypeDatabase("PhotosUI", "/usr/lib/libPhotosUI.dylib");
        photosModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("PhotosUI.PHPickerResult"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("PhotosUI", "PHPickerResult"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("PhotosUI.PHPickerResult"),
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.ObjCRooted,
                Kind = TypeRecordKind.Struct
            });
        typeDb.AddModuleDatabase(photosModule);

        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("PhotosUI.PHPickerResult"));

        Assert.False(CdeclParamMapper.IsOptionalWithReferenceInner(optionalSpec, typeDb));
    }

    [Fact]
    public void IsOptionalWithReferenceInner_ObjCBridgedClass_ReturnsTrue()
    {
        // EC-4: ObjC-bridged classes (e.g., UIImage) SHOULD still be treated as reference types.
        var typeDb = new TypeDatabase();
        var uikitModule = new ModuleTypeDatabase("UIKit", "/usr/lib/libUIKit.dylib");
        uikitModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("UIKit.UIImage"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("UIKit", "UIImage"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("UIKit.UIImage"),
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.ObjCBridged,
                Kind = TypeRecordKind.Class
            });
        typeDb.AddModuleDatabase(uikitModule);

        var optionalSpec = new NamedTypeSpec("Swift.Optional");
        optionalSpec.GenericParameters.Add(new NamedTypeSpec("UIKit.UIImage"));

        Assert.True(CdeclParamMapper.IsOptionalWithReferenceInner(optionalSpec, typeDb));
    }

    [Fact]
    public void EmitSwiftMethodWrapper_ProtocolCompositionReturn_ParenthesizesMetatype()
    {
        // EC-8: protocol compositions need parentheses before .self to prevent
        // .self from binding to only the last protocol in the composition.
        // "any P1 & P2.self" is wrong; "(any P1 & P2).self" is correct.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            Array.Empty<(string, TypeRecordFlags, TypeRecordKind)>());
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var protocolComposition = new ProtocolListTypeSpec(new[]
        {
            new NamedTypeSpec("TestModule.Cryptor"),
            new NamedTypeSpec("TestModule.Updatable")
        });
        var method = CreateMethodWithReturn("makeEncryptor", protocolComposition, parentDecl, moduleDecl);

        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol("SBW_TestModule_MyType_makeEncryptor_abc12345");
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        // Must use parenthesized form for protocol composition metatype
        Assert.Contains("(any TestModule.Cryptor & TestModule.Updatable).self", output);
        // Must NOT have the unparenthesized form
        Assert.DoesNotContain("any TestModule.Cryptor & TestModule.Updatable.self", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_SingleProtocolReturn_ParenthesizesMetatype()
    {
        // Single protocol existentials also need parenthesization for correctness.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes("MyType",
            Array.Empty<(string, TypeRecordFlags, TypeRecordKind)>());
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var protocolReturn = new ProtocolListTypeSpec(new[]
        {
            new NamedTypeSpec("TestModule.Updatable")
        });
        var method = CreateMethodWithReturn("getUpdatable", protocolReturn, parentDecl, moduleDecl);

        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;

        var env = new MethodEnvironment(method, typeDb);
        env.PromoteSymbol("SBW_TestModule_MyType_getUpdatable_abc12345");
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();
        // Single protocol existentials also use parenthesized form
        Assert.Contains("(any TestModule.Updatable).self", output);
    }

    /// <summary>
    /// Verifies that @_cdecl method wrappers emit two-Int-word parameters for Foundation.Data,
    /// not bare Foundation.Data which gets ObjC-bridged to NSData* at the ABI level.
    /// Regression test for a SIGSEGV on NativeAOT device when a @_cdecl wrapper passes Foundation.Data by value.
    /// </summary>
    [Fact]
    public void EmitSwiftMethodWrapper_FoundationDataParam_UsesTwoIntWords()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("DataCache");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("DataCache", moduleDecl);

        // Method with Foundation.Data parameter
        var method = new MethodDecl
        {
            Name = "storeData",
            MangledName = "SBW_TestModule_DataCache_storeData_abc12345",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Foundation.Data"),
                    Name = "data",
                    PrivateName = "data",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = parentDecl,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            UsesCdeclMethodWrapper = true,
            UsesWrapperLibrary = true
        };

        var env = new MethodEnvironment(method, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();

        // Data parameter must be received as two Int words (matching String pattern),
        // not Foundation.Data (which triggers ObjC bridging to NSData*)
        Assert.Contains("_dW0_data: Swift.Int", output);
        Assert.Contains("_dW1_data: Swift.Int", output);
        // Must reconstruct via unsafeBitCast to Foundation.Data.self
        Assert.Contains("Swift.unsafeBitCast", output);
        Assert.Contains("Foundation.Data.self", output);
        // Must NOT have bare "Foundation.Data" as a @_cdecl parameter type
        Assert.DoesNotContain("_ data: Data,", output);
        Assert.DoesNotContain("_ data: Foundation.Data,", output);
    }

    /// <summary>
    /// Verifies that @_cdecl method wrappers emit two-Int-word parameters for Foundation.Data
    /// on static methods.
    /// Regression test for SIGSEGV when passing Foundation.Data to a static method in xcframework mode.
    /// </summary>
    [Fact]
    public void EmitSwiftMethodWrapper_StaticFoundationDataParam_UsesTwoIntWords()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Animation");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Animation", moduleDecl);

        // Static method with Foundation.Data parameter
        var method = new MethodDecl
        {
            Name = "from",
            MangledName = "SBW_TestModule_Animation_from_abc12345",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.Animation"),
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Foundation.Data"),
                    Name = "data",
                    PrivateName = "data",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = parentDecl,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            UsesCdeclMethodWrapper = true,
            UsesWrapperLibrary = true
        };

        var env = new MethodEnvironment(method, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);

        var output = sw.ToString();

        // Data parameter must be received as two Int words
        Assert.Contains("_dW0_data: Swift.Int", output);
        Assert.Contains("_dW1_data: Swift.Int", output);
        Assert.Contains("Swift.unsafeBitCast", output);
        Assert.Contains("Foundation.Data.self", output);
    }

    #endregion

    #region Generic Static Dispatch — Return Conversion Tests

    [Fact]
    public void GenericStaticDispatch_BoolReturn_EmitsTernaryConversion()
    {
        // A generic struct method returning Bool must emit `result ? 1 : 0`
        // not a bare `return obj.method(...)` which would return Swift Bool
        // instead of the Int8 that the @_cdecl signature advertises.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Container");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("Container", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        // Method: func isEmpty() -> Bool
        var method = CreateMethodWithReturn("isEmpty", TypeSpecParser.Parse("Swift.Bool")!, parentDecl, moduleDecl);

        var env = new MethodEnvironment(method, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var output = sw.ToString();

        // Must contain ternary Bool→Int8 conversion, not bare return
        Assert.Contains("result ? 1 : 0", output);
    }

    [Fact]
    public void GenericStaticDispatch_MutatingWithDirectReturn_WriteBackBeforeReturn()
    {
        // A mutating generic struct method that returns a direct value must
        // write back `selfPtr.assumingMemoryBound(to: Self.self).pointee = obj`
        // BEFORE the `return` statement, not after (where it would be unreachable).
        var (moduleDecl, typeDb) = CreateTestEnvironment("Stack");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("Stack", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        // Method: mutating func pop() -> Int32
        var method = CreateMethodWithReturn("pop", TypeSpecParser.Parse("Swift.Int32")!, parentDecl, moduleDecl);
        method.IsMutating = true;

        var env = new MethodEnvironment(method, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var output = sw.ToString();

        // Write-back must appear in the output
        Assert.Contains("selfPtr.assumingMemoryBound(to: Self.self).pointee = obj", output);

        // Write-back must come BEFORE the return statement
        var writeBackIndex = output.IndexOf("selfPtr.assumingMemoryBound(to: Self.self).pointee = obj");
        var returnIndex = output.IndexOf("return ", writeBackIndex > 0 ? writeBackIndex : 0);
        Assert.True(writeBackIndex < returnIndex,
            "Mutating write-back must come before return statement to avoid being unreachable dead code");
    }

    [Fact]
    public void GenericStaticDispatch_TagOnlySimpleEnum_EmitsSafeCopyMemory()
    {
        // Tag-only simple enums (no RawValueTypeName) must use safe copyMemory
        // widening, not load(as: Int.self) which reads 8 bytes from a 1-byte value.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Container");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("Container", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        // Register a tag-only enum (no RawValueTypeName) in the existing TestModule
        typeDb.UpdateTypeRecord(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Status"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Status"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Status"),
                MetadataAccessor = "$s10TestModule_StatusMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
                Kind = TypeRecordKind.Enum
                // No RawValueTypeName — tag-only enum
            });
        var method = CreateMethodWithReturn("getStatus", TypeSpecParser.Parse("TestModule.Status")!, parentDecl, moduleDecl);

        var env = new MethodEnvironment(method, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var output = sw.ToString();

        // Tag-only enum must use safe copyMemory widening, NOT .rawValue or load(as: Int.self).
        // Transport scalar is 32-bit Int32 to match the C# `int` P/Invoke side (the int↔Int
        // width contract pinned by EnumAbiWidthConsistencyTests).
        Assert.Contains("let resultSize = Swift.MemoryLayout.size(ofValue: result)", output);
        Assert.Contains("var tag: Swift.Int32 = 0", output);
        Assert.Contains("copyMemory", output);
        Assert.Contains("byteCount: resultSize", output);
        Assert.DoesNotContain(".rawValue", output);
        Assert.DoesNotContain("load(as: Swift.Int.self)", output);
    }

    [Fact]
    public void GenericStaticDispatch_ConstrainedExtensionMethod_SkipsWrapper()
    {
        // Regression: `extension Mapper where N : ImmutableMappable` adds
        // `func map(JSONObject: Any) throws -> N`. The class body has an unconstrained
        // `func map(JSONObject: Any?) -> N?`. The GSM wrapper was being emitted as an
        // UNCONSTRAINED extension `extension Mapper: _SBW_GSM_<hash>`, where the constrained
        // method is invisible. Swift's overload resolution then bridged `Any` → `Any?` and
        // resolved the call to the wrong overload, yielding `'N?' must be unwrapped to a
        // value of type 'N'`. Until conditional-conformance wrapper extensions are supported,
        // we must skip GSM emission for methods whose generic constraints narrow the parent's.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Mapper");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Mapper", moduleDecl);
        var baseMappable = SwiftTypeName.FromModuleQualifiedName("TestModule.BaseMappable");
        var immutableMappable = SwiftTypeName.FromModuleQualifiedName("TestModule.ImmutableMappable");
        // Parent constraint: N : BaseMappable
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "N",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" }, baseMappable, ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };

        // Unconstrained sibling on parent: `map(JSONObject: Any?) -> N?` — class-body method
        var optionalAny = new NamedTypeSpec("Swift.Optional");
        optionalAny.GenericParameters.Add(new NamedTypeSpec("Swift.Any"));
        var optionalN = new NamedTypeSpec("Swift.Optional");
        optionalN.GenericParameters.Add(new NamedTypeSpec("τ_0_0"));
        var sibling = CreateMethodWithParam("map", optionalAny, "JSONObject", parentDecl, moduleDecl);
        sibling.CSSignature[0] = new ArgumentDecl
        {
            SwiftTypeSpec = optionalN,
            Name = "",
            PrivateName = "",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };
        sibling.IsExtensionMethod = false;
        sibling.GenericParameters = new List<GenericArgumentDecl>(parentDecl.GenericParameters);
        parentDecl.Methods.Add(sibling);

        // Constrained-extension method: `map(JSONObject: Any) throws -> N`
        // — N is narrowed to ImmutableMappable
        var bareN = new NamedTypeSpec("τ_0_0");
        var anyParam = new NamedTypeSpec("Swift.Any");
        var constrained = CreateMethodWithParam("map", anyParam, "JSONObject", parentDecl, moduleDecl);
        constrained.CSSignature[0] = new ArgumentDecl
        {
            SwiftTypeSpec = bareN,
            Name = "",
            PrivateName = "",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };
        constrained.IsExtensionMethod = true;
        constrained.Throws = true;
        constrained.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "N",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" }, immutableMappable, ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };
        parentDecl.Methods.Add(constrained);

        var env = new MethodEnvironment(constrained, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var output = sw.ToString();

        // The constrained-extension method must NOT produce a wrapper, because the wrapper's
        // unconstrained extension would mis-resolve the call. Expect a skip-comment instead.
        Assert.DoesNotContain("extension TestModule.Mapper: _SBW_GSM_", output);
        Assert.DoesNotContain("let result: ", output);
        // A skip comment must be present so the generator's downstream report records the omission.
        Assert.Contains("Generic static dispatch wrapper skipped", output);
    }

    [Fact]
    public void GenericStaticDispatch_ConstrainedExtensionMethod_SkippedAtPlanningTime_NotLateMissingWrapperSymbol()
    {
        // Agreement seam: the SAME constrained-extension GSM method the wrapper-emit test above
        // proves gets no wrapper must ALSO be rejected up front by the planning-time validation
        // pipeline — with a truthful ConstrainedExtensionWrapper reason — rather than claiming an
        // SBW_ symbol, emitting a P/Invoke, and unwinding LATE as a MissingWrapperSymbol skip with
        // a false workaround. Plan and emission must agree: the member is dropped once, honestly,
        // before any symbol is claimed.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Mapper");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Mapper", moduleDecl);
        var baseMappable = SwiftTypeName.FromModuleQualifiedName("TestModule.BaseMappable");
        var immutableMappable = SwiftTypeName.FromModuleQualifiedName("TestModule.ImmutableMappable");
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "N",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" }, baseMappable, ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };

        // Unconstrained sibling on parent: `map(JSONObject: Any?) -> N?`
        var optionalAny = new NamedTypeSpec("Swift.Optional");
        optionalAny.GenericParameters.Add(new NamedTypeSpec("Swift.Any"));
        var optionalN = new NamedTypeSpec("Swift.Optional");
        optionalN.GenericParameters.Add(new NamedTypeSpec("τ_0_0"));
        var sibling = CreateMethodWithParam("map", optionalAny, "JSONObject", parentDecl, moduleDecl);
        sibling.CSSignature[0] = new ArgumentDecl
        {
            SwiftTypeSpec = optionalN, Name = "", PrivateName = "", IsInOut = false,
            IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
        };
        sibling.IsExtensionMethod = false;
        sibling.GenericParameters = new List<GenericArgumentDecl>(parentDecl.GenericParameters);
        parentDecl.Methods.Add(sibling);

        // Constrained-extension method: `map(JSONObject: Any) throws -> N` (N narrowed to ImmutableMappable)
        var bareN = new NamedTypeSpec("τ_0_0");
        var anyParam = new NamedTypeSpec("Swift.Any");
        var constrained = CreateMethodWithParam("map", anyParam, "JSONObject", parentDecl, moduleDecl);
        constrained.CSSignature[0] = new ArgumentDecl
        {
            SwiftTypeSpec = bareN, Name = "", PrivateName = "", IsInOut = false,
            IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
        };
        constrained.IsExtensionMethod = true;
        constrained.Throws = true;
        constrained.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "N",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" }, immutableMappable, ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };
        parentDecl.Methods.Add(constrained);

        var pipeline = new MemberValidationPipeline(typeDb);
        var result = pipeline.ValidateMethodEmission(constrained, null);

        Assert.False(result.ShouldEmit);
        Assert.Equal(SkipReason.ConstrainedExtensionWrapper, result.Reason);
        Assert.NotEqual(SkipReason.MissingWrapperSymbol, result.Reason);
    }

    [Fact]
    public void GenericStaticDispatch_UnconstrainedOptionalGenericReturn_EmitsWrapper()
    {
        // Sanity check: an unconstrained extension method returning Optional<N> on a generic
        // parent should still produce a wrapper, and the wrapper must preserve the Optional
        // (else Swift can't unwrap N? to N inside the body). Guards against over-firing of the
        // constrained-extension skip introduced for the above test.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Box");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Box", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "N", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        // Method: func peek() -> N? on a generic class, no narrower constraint.
        var optionalN = new NamedTypeSpec("Swift.Optional");
        optionalN.GenericParameters.Add(new NamedTypeSpec("τ_0_0"));
        var method = CreateMethodWithReturn("peek", optionalN, parentDecl, moduleDecl);
        method.GenericParameters = new List<GenericArgumentDecl>(parentDecl.GenericParameters);

        var env = new MethodEnvironment(method, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var output = sw.ToString();

        // Wrapper must be present and Optional<N> must be preserved on both annotation and metatype.
        Assert.Contains("extension TestModule.Box: _SBW_GSM_", output);
        Assert.Contains("let result: Swift.Optional<N> = ", output);
        Assert.Contains("initializeMemory(as: Swift.Optional<N>.self,", output);
    }

    [Fact]
    public void GenericStaticDispatch_ConstrainedExtensionInstanceClassDispatch_SkipsWrapper()
    {
        // Sibling failure mode to the GSM constrained-extension case: a constrained
        // extension method on a generic CLASS whose signature does not reference the
        // parent's generic parameter (so it routes through instance-class dispatch,
        // not GSM). The previous predicate gated on NeedsGenericDispatch and missed
        // this path, leaving EmitGenericClassProtocolAndConformance to emit
        // `extension Box: _SBW_P_<hash> {}` unconditionally — swiftc rejects that
        // because the protocol requirement is only available under the where-clause.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Box");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Box", moduleDecl);
        var pProtocol = SwiftTypeName.FromModuleQualifiedName("TestModule.P");
        // Parent: class Box<T> — no constraints on T.
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T",
                new List<GenericParameterConformance>(),
                new List<GenericParameterConformance>())
        };

        // Constrained-extension method: `extension Box where T: P { func isReady() -> Bool }`.
        // Return type is Bool — does not reference T. NeedsGenericDispatch returns false
        // for this shape, so the method would route through instance-class dispatch.
        var boolReturn = TypeSpecParser.Parse("Swift.Bool")!;
        var method = CreateMethodWithReturn("isReady", boolReturn, parentDecl, moduleDecl);
        method.IsExtensionMethod = true;
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" }, pProtocol, ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };
        parentDecl.Methods.Add(method);

        var env = new MethodEnvironment(method, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var output = sw.ToString();

        // No instance-class conformance extension must be emitted.
        Assert.DoesNotContain("extension TestModule.Box: _SBW_P_", output);
        // Skip comment must be present.
        Assert.Contains("Generic static dispatch wrapper skipped", output);
    }

    [Theory]
    [InlineData("<τ_0_0 where τ_0_0 : Swift.BitwiseCopyable>")]
    [InlineData("<τ_0_0 where τ_0_0 == ()>")]
    public void GenericClassConcreteMethod_LosslessExtensionConstraint_DefersToCompilerRecovery(string signature)
    {
        // These constraints are absent from the representable conformance list: BitwiseCopyable
        // is an @_marker layout requirement and `== ()` is a concrete same-type pin. They must
        // render so swiftc can attribute an invalid unconditional conformance to this member;
        // verify/recover then withdraws the narrow leaf without maintaining a second legality model.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Box");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Box", moduleDecl);
        parentDecl.GenericParameters = GenericSignatureParser.ParseGenericSignature("<τ_0_0>", "<τ_0_0>");

        var method = CreateMethodWithReturn(
            "reviewOnly", TypeSpecParser.Parse("Swift.Int32")!, parentDecl, moduleDecl);
        method.IsExtensionMethod = true;
        method.RawGenericSig = signature;
        method.GenericParameters = GenericSignatureParser.ParseGenericSignature(signature, signature);

        var env = new MethodEnvironment(method, typeDb);
        var sw = new StringWriter();
        MethodWrapperEmitter.EmitSwiftMethodWrapper(new SwiftWriter(sw), env, new ModuleEmissionContext());

        var output = sw.ToString();
        Assert.DoesNotContain("Generic static dispatch wrapper skipped", output);
        Assert.Contains("extension TestModule.Box: _SBW_P_", output);

        var planning = new MemberValidationPipeline(typeDb).ValidateMethodEmission(method, null);
        Assert.True(planning.ShouldEmit);
        Assert.Null(planning.Reason);
    }

    [Fact]
    public void GenericClassConcreteMethod_ParentDeclaredBitwiseConstraint_EmitsWrapper()
    {
        // A parent-declared marker is inherited by every member signature but does not narrow an
        // instance receiver: Box<T> itself can only exist for a BitwiseCopyable T. Constructors
        // remain fail-closed because C# cannot express that bound, while an instance method on an
        // existing receiver may use the ordinary generic-class wrapper.
        const string signature = "<τ_0_0 where τ_0_0 : Swift.BitwiseCopyable>";
        var (moduleDecl, typeDb) = CreateTestEnvironment("Box");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Box", moduleDecl);
        parentDecl.RawGenericSig = signature;
        parentDecl.GenericParameters = GenericSignatureParser.ParseGenericSignature(signature, signature);

        var method = CreateMethodWithReturn(
            "parentControl", TypeSpecParser.Parse("Swift.Int32")!, parentDecl, moduleDecl);
        method.RawGenericSig = signature;
        method.GenericParameters = GenericSignatureParser.ParseGenericSignature(signature, signature);

        Assert.False(GenericDispatchEmitter.MemberNarrowsParentGenericSignature(method, parentDecl));

        var sw = new StringWriter();
        MethodWrapperEmitter.EmitSwiftMethodWrapper(
            new SwiftWriter(sw), new MethodEnvironment(method, typeDb), new ModuleEmissionContext());

        Assert.DoesNotContain("Generic static dispatch wrapper skipped", sw.ToString());
        Assert.Contains("extension TestModule.Box: _SBW_P_", sw.ToString());
    }

    [Fact]
    public void GenericStaticDispatch_AssociatedTypeNarrowing_SkipsWrapper()
    {
        // Associated-type narrowing: `extension Mapper where N.Element : P`. The previous
        // predicate only walked GenericConformances (Path.Length == 1) and would miss this
        // shape, leaving an unconstrained wrapper extension that swiftc rejects. The fix
        // also walks AssosiatedTypeConformances.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Mapper");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Mapper", moduleDecl);
        var pProtocol = SwiftTypeName.FromModuleQualifiedName("TestModule.P");
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "N",
                new List<GenericParameterConformance>(),
                new List<GenericParameterConformance>())
        };

        // Method narrows via N.Element: P. AssosiatedTypeConformances carries the path
        // [τ_0_0, Element] with target P.
        var bareN = new NamedTypeSpec("τ_0_0");
        var method = CreateMethodWithParam("mapElements", bareN, "container", parentDecl, moduleDecl);
        method.IsExtensionMethod = true;
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "N",
                new List<GenericParameterConformance>(),
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0", "Element" }, pProtocol, ConformanceKind.Protocol)
                })
        };
        parentDecl.Methods.Add(method);

        var env = new MethodEnvironment(method, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var output = sw.ToString();

        Assert.DoesNotContain("extension TestModule.Mapper: _SBW_GSM_", output);
        Assert.DoesNotContain("extension TestModule.Mapper: _SBW_P_", output);
        Assert.Contains("Generic static dispatch wrapper skipped", output);
    }

    [Fact]
    public void GenericStaticDispatch_MethodLocalGeneric_DoesNotMisfire()
    {
        // Regression guard for the predicate fix: a method-local generic `<U: P>` on a
        // generic-parent method must NOT trigger the constrained-extension skip. Method-local
        // generics live at depth > 0 (τ_1_X) and don't require propagation onto the parent's
        // conformance extension. Without the parent-param filter, the predicate would compare
        // method-local U's conformances against parent's empty set and falsely fire.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Box");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Box", moduleDecl);
        var pProtocol = SwiftTypeName.FromModuleQualifiedName("TestModule.P");
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T",
                new List<GenericParameterConformance>(),
                new List<GenericParameterConformance>())
        };

        // Method: `func map<U: P>(u: U) -> Bool` on Box<T>. Method-local U lives at τ_1_0.
        var bareU = new NamedTypeSpec("τ_1_0");
        var method = CreateMethodWithParam("map", bareU, "u", parentDecl, moduleDecl);
        method.IsExtensionMethod = false;
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            // Parent's T (no constraint), inherited.
            new("τ_0_0", "T",
                new List<GenericParameterConformance>(),
                new List<GenericParameterConformance>()),
            // Method-local U: P.
            new("τ_1_0", "U",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_1_0" }, pProtocol, ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };
        parentDecl.Methods.Add(method);

        var env = new MethodEnvironment(method, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var output = sw.ToString();

        // Wrapper must NOT be skipped — method-local generics are scoped to the signature.
        Assert.DoesNotContain("Generic static dispatch wrapper skipped for 'map'", output);
    }

    [Fact]
    public void GenericStaticDispatch_StaticConstrainedExtension_SkipsWrapper()
    {
        // Statics take the static-dispatch wrapper like instance members, so they meet the
        // same limit: a member declared in a constrained extension is invisible to the
        // unconditional conformance extension the wrapper calls it through, and the wrapper
        // must decline rather than emit a call swiftc rejects.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Box");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Box", moduleDecl);
        var pProtocol = SwiftTypeName.FromModuleQualifiedName("TestModule.P");
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T",
                new List<GenericParameterConformance>(),
                new List<GenericParameterConformance>())
        };

        // `extension Box where T: P { static func create() -> Bool }`.
        var boolReturn = TypeSpecParser.Parse("Swift.Bool")!;
        var method = CreateMethodWithReturn("create", boolReturn, parentDecl, moduleDecl);
        method.MethodType = MethodType.Static;
        method.IsExtensionMethod = true;
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" }, pProtocol, ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };
        parentDecl.Methods.Add(method);

        var env = new MethodEnvironment(method, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var output = sw.ToString();

        Assert.Contains("Generic static dispatch wrapper skipped for 'create'", output);
        Assert.DoesNotContain("extension TestModule.Box: _SBW_GSM_", output);
    }

    [Fact]
    public void StaticConstrainedExtension_StaysBoundOnDirectPath()
    {
        // `extension KingfisherWrapper where Base: UIImage { static func animatedImage(…) }`: the
        // wrapper cannot reach a static behind a narrowing constraint, so the static keeps the
        // direct call it had before statics took the wrapper (with the ABI floor still deciding
        // whether that call is sound). The planning gate must not drop it as if it were headed
        // for the wrapper.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Box");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("Box", moduleDecl);
        var pProtocol = SwiftTypeName.FromModuleQualifiedName("TestModule.P");
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T",
                new List<GenericParameterConformance>(),
                new List<GenericParameterConformance>())
        };

        var method = CreateMethodWithReturn("create", TypeSpecParser.Parse("Swift.Bool")!, parentDecl, moduleDecl);
        method.MethodType = MethodType.Static;
        method.IsExtensionMethod = true;
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T",
                new List<GenericParameterConformance>
                {
                    new(new[] { "τ_0_0" }, pProtocol, ConformanceKind.Protocol)
                },
                new List<GenericParameterConformance>())
        };
        parentDecl.Methods.Add(method);

        Assert.False(MethodWrapperEmitter.ShouldEmitWrapper(new MethodEnvironment(method, typeDb)));

        var result = new MemberValidationPipeline(typeDb).ValidateMethodEmission(method, null);
        Assert.NotEqual(SkipReason.ConstrainedExtensionWrapper, result.Reason);
    }

    [Fact]
    public void GenericStaticDispatch_MutatingStringReturn_WriteBackBeforeEarlyReturn()
    {
        // A mutating generic struct method returning String has an early `return`
        // in the `if utf8.isEmpty` branch. The mutating write-back must happen
        // BEFORE that early return to avoid losing the mutation on empty strings.
        var (moduleDecl, typeDb) = CreateTestEnvironment("Buffer");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("Buffer", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var method = CreateMethodWithReturn("drain", TypeSpecParser.Parse("Swift.String")!, parentDecl, moduleDecl);
        method.IsMutating = true;

        var env = new MethodEnvironment(method, typeDb);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        var output = sw.ToString();

        // Write-back must appear in the output
        Assert.Contains("selfPtr.assumingMemoryBound(to: Self.self).pointee = obj", output);

        // Write-back must come BEFORE the early return in the empty string branch
        var writeBackIndex = output.IndexOf("selfPtr.assumingMemoryBound(to: Self.self).pointee = obj");
        var earlyReturnIndex = output.IndexOf("    return", writeBackIndex > 0 ? writeBackIndex : 0);
        Assert.True(writeBackIndex < earlyReturnIndex,
            "Mutating write-back must come before the early return in the empty string branch");
    }

    #endregion

    #region HasMethodOwnGenericParameters Tests

    [Fact]
    public void HasMethodOwnGenericParameters_NonGenericMethod_ReturnsFalse()
    {
        var (moduleDecl, _) = CreateTestEnvironment("MyType");
        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("doWork", parentDecl, moduleDecl);

        Assert.False(WrapperValidation.HasMethodOwnGenericParameters(method));
    }

    [Fact]
    public void HasMethodOwnGenericParameters_MethodOnGenericType_InheritedOnly_ReturnsFalse()
    {
        // Method on generic type inherits parent's τ_0_0/T but has no own generic params.
        // ABI JSON includes parent's GenericSig on every method, making IsGeneric true.
        // HasMethodOwnGenericParameters should still return false.
        var (moduleDecl, _) = CreateTestEnvironment("Wrapper");
        var parentDecl = CreateStructDecl("Wrapper", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var method = CreateMethod("unwrap", parentDecl, moduleDecl);
        // Simulate ABI JSON including parent's generic signature
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };

        Assert.True(method.IsGeneric, "IsGeneric should be true (inherited from parent)");
        Assert.False(WrapperValidation.HasMethodOwnGenericParameters(method));
    }

    [Fact]
    public void HasMethodOwnGenericParameters_MethodWithOwnGenericParam_ReturnsTrue()
    {
        // Method func pair<U>(...) on a non-generic type — U is method's own generic param.
        var (moduleDecl, _) = CreateTestEnvironment("MyType");
        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var method = CreateMethod("pair", parentDecl, moduleDecl);
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("U", "U", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };

        Assert.True(WrapperValidation.HasMethodOwnGenericParameters(method));
    }

    [Fact]
    public void HasMethodOwnGenericParameters_MethodWithOwnAndInherited_ReturnsTrue()
    {
        // Method func pair<U>(...) on GenericType<T> — has both inherited T and own U.
        var (moduleDecl, _) = CreateTestEnvironment("GenericBox");
        var parentDecl = CreateClassDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var method = CreateMethod("pair", parentDecl, moduleDecl);
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>()),
            new("U", "U", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };

        Assert.True(WrapperValidation.HasMethodOwnGenericParameters(method));
    }

    [Fact]
    public void ShouldEmitWrapper_GenericTypeMethod_InheritedGenericsOnly_NotBlockedByGuard6()
    {
        // Regression test: methods on generic types were incorrectly blocked by guard 6
        // because MethodDecl.IsGeneric includes parent-inherited generic params.
        // Guard 6 now uses HasMethodOwnGenericParameters to only block methods with
        // their own generic params (e.g., func pair<U>(...)).
        var (moduleDecl, typeDb) = CreateTestEnvironment("ConstrainedBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("ConstrainedBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        var method = CreateMethod("getDescription", parentDecl, moduleDecl);
        // Simulate ABI JSON including parent's GenericSig
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        // Concrete return type (String) — uses instance dispatch path
        method.CSSignature = new List<ArgumentDecl>
        {
            new ArgumentDecl
            {
                SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                Name = "",
                PrivateName = "",
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = moduleDecl
            }
        };
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env),
            "Methods on generic types with only inherited generic params should not be blocked by guard 6");
    }

    #endregion

    #region Generic Static Dispatch — Selector-Aware Collision Skip

    // The wrapper-emit skip for "extension method has same-name overload on parent type"
    // was previously gated on base Swift name only. That falsely collapses sibling
    // overloads that differ in argument label (e.g. `index(before:)` vs
    // `index(after:)`), parameter type, or inout convention on a Collection-conforming
    // generic struct, dropping their @_cdecl symbols and stranding the C# P/Invoke as
    // a tombstoned comment. The refined gate compares full dispatch identities (base
    // name plus per-slot (label, type, inout) tuples), so only methods Swift truly
    // can't disambiguate from the unconstrained conformance extension trigger the
    // skip.

    [Fact]
    public void EmitSwiftMethodWrapper_GenericStruct_IndexBeforeVsAfter_DifferentLabels_EmitsBothWrappers()
    {
        // Repro for MusicKit MusicItemCollection<T>: parent has multiple extension
        // methods sharing the base name `index` but differing by external label
        // (`before:` vs `after:` vs `_:offsetBy:`). The old base-name-only gate
        // would emit `// Generic static dispatch wrapper skipped` for all of them.
        // After the selector-aware fix, every method gets a real @_cdecl wrapper.
        var (parent, moduleDecl, typeDb) = BuildCollectionParentForSelectorTest("MusicItemCollection");

        var indexBefore = BuildIntInIntOutExtensionMethod(parent, moduleDecl,
            name: "index", argLabel: "before", privateName: "i",
            mangledName: "$sTestMI19MusicItemCollectionV5index6beforeS2i_tF_BEFORE");
        var indexAfter = BuildIntInIntOutExtensionMethod(parent, moduleDecl,
            name: "index", argLabel: "after", privateName: "i",
            mangledName: "$sTestMI19MusicItemCollectionV5index5afterS2i_tF_AFTER");
        parent.Methods.Add(indexBefore);
        parent.Methods.Add(indexAfter);

        var output = EmitOne(indexBefore, typeDb);
        var afterOutput = EmitOne(indexAfter, typeDb);

        Assert.DoesNotContain("Generic static dispatch wrapper skipped", output);
        Assert.DoesNotContain("Generic static dispatch wrapper skipped", afterOutput);
        Assert.Contains($"@_cdecl(\"{indexBefore.MangledName}\")", output);
        Assert.Contains($"@_cdecl(\"{indexAfter.MangledName}\")", afterOutput);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_GenericStruct_FormIndexBeforeVsAfter_DifferentLabels_EmitsBothWrappers()
    {
        // Companion to the index(before:)/index(after:) case for inout siblings:
        // `formIndex(before: inout Int)` and `formIndex(after: inout Int)` share
        // the base name `formIndex` but resolve unambiguously by external label.
        var (parent, moduleDecl, typeDb) = BuildCollectionParentForSelectorTest("MusicItemCollection");

        var formBefore = BuildInoutIntExtensionMethod(parent, moduleDecl,
            name: "formIndex", argLabel: "before", privateName: "i",
            mangledName: "$sTestMI_formIndex_BEFORE");
        var formAfter = BuildInoutIntExtensionMethod(parent, moduleDecl,
            name: "formIndex", argLabel: "after", privateName: "i",
            mangledName: "$sTestMI_formIndex_AFTER");
        parent.Methods.Add(formBefore);
        parent.Methods.Add(formAfter);

        var beforeOutput = EmitOne(formBefore, typeDb);
        var afterOutput = EmitOne(formAfter, typeDb);

        Assert.DoesNotContain("Generic static dispatch wrapper skipped", beforeOutput);
        Assert.DoesNotContain("Generic static dispatch wrapper skipped", afterOutput);
        Assert.Contains($"@_cdecl(\"{formBefore.MangledName}\")", beforeOutput);
        Assert.Contains($"@_cdecl(\"{formAfter.MangledName}\")", afterOutput);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_GenericStruct_IndexOffsetBy_DistinctSelectorFromIndexAfter_EmitsWrapper()
    {
        // `index(_ i: Int, offsetBy distance: Int) -> Int` shares the base name
        // `index` with `index(after:)` but has a different selector (`_:offsetBy:`),
        // so the wrapper must emit and resolve unambiguously inside the protocol-
        // based static dispatch extension.
        var (parent, moduleDecl, typeDb) = BuildCollectionParentForSelectorTest("MusicItemCollection");

        var indexAfter = BuildIntInIntOutExtensionMethod(parent, moduleDecl,
            name: "index", argLabel: "after", privateName: "i",
            mangledName: "$sTestMI_index_AFTER_SIBLING");
        parent.Methods.Add(indexAfter);

        var intSpec = new NamedTypeSpec("Swift.Int");
        var indexOffsetBy = new MethodDecl
        {
            Name = "index",
            MangledName = "$sTestMI_index_OFFSETBY",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            IsExtensionMethod = true,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl { SwiftTypeSpec = intSpec, Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new ArgumentDecl { SwiftTypeSpec = intSpec, Name = "", PrivateName = "i", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new ArgumentDecl { SwiftTypeSpec = intSpec, Name = "offsetBy", PrivateName = "distance", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parent.Methods.Add(indexOffsetBy);

        var output = EmitOne(indexOffsetBy, typeDb);

        Assert.DoesNotContain("Generic static dispatch wrapper skipped", output);
        Assert.Contains($"@_cdecl(\"{indexOffsetBy.MangledName}\")", output);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_GenericStruct_IdenticalSelectorSiblings_StillSkips()
    {
        // Negative control: two extension methods sharing both base name AND full
        // selector are still genuinely ambiguous under the unconstrained dispatch
        // extension (this is the shape the skip was added to guard — typically
        // constrained extensions producing same-selector overloads). The selector-
        // aware gate must continue to skip these.
        var (parent, moduleDecl, typeDb) = BuildCollectionParentForSelectorTest("AmbigCollection");

        var first = BuildIntInIntOutExtensionMethod(parent, moduleDecl,
            name: "index", argLabel: "after", privateName: "i",
            mangledName: "$sTestAmbig_index_after_FIRST");
        var second = BuildIntInIntOutExtensionMethod(parent, moduleDecl,
            name: "index", argLabel: "after", privateName: "i",
            mangledName: "$sTestAmbig_index_after_SECOND");
        parent.Methods.Add(first);
        parent.Methods.Add(second);

        var firstOutput = EmitOne(first, typeDb);

        Assert.Contains("Generic static dispatch wrapper skipped for 'index'", firstOutput);
        Assert.DoesNotContain($"@_cdecl(\"{first.MangledName}\")", firstOutput);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_GenericStruct_SameLabelDistinctParamTypes_EmitsBothWrappers()
    {
        // Same external label but distinct parameter types — Swift resolves these at
        // the call site by argument type, so the wrapper extension can disambiguate
        // them. The selector-aware gate must treat distinct types as distinct
        // identities and emit both wrappers.
        var (parent, moduleDecl, typeDb) = BuildCollectionParentForSelectorTest("MixedCollection");

        var intOverload = BuildIntInIntOutExtensionMethod(parent, moduleDecl,
            name: "lookup", argLabel: "by", privateName: "key",
            mangledName: "$sTestMixed_lookup_by_INT");
        var stringSpec = new NamedTypeSpec("Swift.String");
        var intSpec = new NamedTypeSpec("Swift.Int");
        var stringOverload = new MethodDecl
        {
            Name = "lookup",
            MangledName = "$sTestMixed_lookup_by_STRING",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            IsExtensionMethod = true,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl { SwiftTypeSpec = intSpec, Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new ArgumentDecl { SwiftTypeSpec = stringSpec, Name = "by", PrivateName = "key", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parent.Methods.Add(intOverload);
        parent.Methods.Add(stringOverload);

        var intOutput = EmitOne(intOverload, typeDb);
        var stringOutput = EmitOne(stringOverload, typeDb);

        Assert.DoesNotContain("Generic static dispatch wrapper skipped", intOutput);
        Assert.DoesNotContain("Generic static dispatch wrapper skipped", stringOutput);
        Assert.Contains($"@_cdecl(\"{intOverload.MangledName}\")", intOutput);
        Assert.Contains($"@_cdecl(\"{stringOverload.MangledName}\")", stringOutput);
    }

    [Fact]
    public void EmitSwiftMethodWrapper_GenericStruct_SameLabelDistinctInoutness_EmitsBothWrappers()
    {
        // Same external label, same underlying type, but one is `inout`. Swift
        // resolves these unambiguously at the call site (`x` vs `&x`), so the
        // selector-aware gate must treat them as distinct dispatch identities.
        var (parent, moduleDecl, typeDb) = BuildCollectionParentForSelectorTest("InoutMixCollection");

        var byValue = BuildIntInIntOutExtensionMethod(parent, moduleDecl,
            name: "bump", argLabel: "value", privateName: "i",
            mangledName: "$sTestInout_bump_byVALUE");
        var byInout = BuildInoutIntExtensionMethod(parent, moduleDecl,
            name: "bump", argLabel: "value", privateName: "i",
            mangledName: "$sTestInout_bump_INOUT");
        parent.Methods.Add(byValue);
        parent.Methods.Add(byInout);

        var byValueOutput = EmitOne(byValue, typeDb);
        var byInoutOutput = EmitOne(byInout, typeDb);

        Assert.DoesNotContain("Generic static dispatch wrapper skipped", byValueOutput);
        Assert.DoesNotContain("Generic static dispatch wrapper skipped", byInoutOutput);
        Assert.Contains($"@_cdecl(\"{byValue.MangledName}\")", byValueOutput);
        Assert.Contains($"@_cdecl(\"{byInout.MangledName}\")", byInoutOutput);
    }

    private static (StructDecl Parent, ModuleDecl Module, TypeDatabase TypeDb) BuildCollectionParentForSelectorTest(string parentName)
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment(parentName);
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parent = CreateStructDecl(parentName, moduleDecl);
        parent.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "Element", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };
        parent.Conformances.Add(new TypeConformance(
            ConformingType: parent.SwiftTypeName!,
            Protocol: SwiftTypeName.FromModuleQualifiedName("Swift.Collection"),
            ProtocolConformanceDescriptor: $"$sTest{parentName}VSKAAMc"));

        return (parent, moduleDecl, typeDb);
    }

    private static MethodDecl BuildIntInIntOutExtensionMethod(
        TypeDecl parent, ModuleDecl moduleDecl,
        string name, string argLabel, string privateName, string mangledName)
    {
        var intSpec = new NamedTypeSpec("Swift.Int");
        return new MethodDecl
        {
            Name = name,
            MangledName = mangledName,
            MethodType = MethodType.Instance,
            IsConstructor = false,
            IsExtensionMethod = true,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl { SwiftTypeSpec = intSpec, Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new ArgumentDecl { SwiftTypeSpec = intSpec, Name = argLabel, PrivateName = privateName, IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static MethodDecl BuildInoutIntExtensionMethod(
        TypeDecl parent, ModuleDecl moduleDecl,
        string name, string argLabel, string privateName, string mangledName)
    {
        var intSpec = new NamedTypeSpec("Swift.Int");
        return new MethodDecl
        {
            Name = name,
            MangledName = mangledName,
            MethodType = MethodType.Instance,
            IsConstructor = false,
            IsExtensionMethod = true,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl { SwiftTypeSpec = TupleTypeSpec.Empty, Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new ArgumentDecl { SwiftTypeSpec = intSpec, Name = argLabel, PrivateName = privateName, IsInOut = true, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static string EmitOne(MethodDecl method, TypeDatabase typeDb, string? promotedSymbol = null)
    {
        var env = new MethodEnvironment(method, typeDb);
        if (promotedSymbol != null)
            env.PromoteSymbol(promotedSymbol);
        var ctx = new ModuleEmissionContext();
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        MethodWrapperEmitter.EmitSwiftMethodWrapper(swiftWriter, env, ctx);
        return sw.ToString();
    }

    #endregion

    #region Generic Class Optional<T> Return — Generic Static Dispatch

    // `GenericClass<N>.map(...) -> N?` shape. Pre-fix: the
    // `IsOptionalSupportedForCdecl` gate classified `Optional<τ_0_0>` as
    // `Optional<protocol existential>` (the τ-name lookup returns a Protocol-kind
    // TypeRecord), so the @_cdecl wrapper was never emitted and the C# P/Invoke
    // silently fell back to CallConvSwift. The fix carves out `Optional<generic-param>`
    // alongside the existing `Optional<Any>` / `Optional<Self>` exceptions.

    [Fact]
    public void EmitSwiftMethodWrapper_GenericClass_OptionalGenericReturn_EmitsOptionalNTyped()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Mapper");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Mapper", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "N", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };

        var optionalReturn = new NamedTypeSpec("Swift.Optional");
        optionalReturn.GenericParameters.Add(new NamedTypeSpec("τ_0_0"));
        var method = CreateMethodWithReturn("map", optionalReturn, parentDecl, moduleDecl);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(new MethodEnvironment(method, typeDb)));

        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;
        method.UsesFreeFunctionWrapper = true;

        var output = EmitOne(method, typeDb, promotedSymbol: "SBW_TestModule_Mapper_map");

        // The protocol-based static dispatch extension must declare `result` with the
        // full Optional<N> shape so Swift overload resolution picks the Optional
        // sibling (not the non-optional one).
        Assert.Contains("let result: Swift.Optional<N>", output);
        Assert.Contains("initializeMemory(as: Swift.Optional<N>.self", output);
    }

    [Fact]
    public void ShouldEmitWrapper_GenericClass_OptionalArrayGenericReturn_ReturnsTrue()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Mapper");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Mapper", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "N", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };

        // Optional<Array<N>> — covers the validated one-level nesting shape.
        var arraySpec = new NamedTypeSpec("Swift.Array");
        arraySpec.GenericParameters.Add(new NamedTypeSpec("τ_0_0"));
        var optionalReturn = new NamedTypeSpec("Swift.Optional");
        optionalReturn.GenericParameters.Add(arraySpec);
        var method = CreateMethodWithReturn("mapArrayOptional", optionalReturn, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));
    }

    [Fact]
    public void EmitSwiftMethodWrapper_GenericClass_OptionalArrayGenericReturn_EmitsOptionalArrayTyped()
    {
        var (moduleDecl, typeDb) = CreateTestEnvironment("Mapper");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("Mapper", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "N", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };

        var arraySpec = new NamedTypeSpec("Swift.Array");
        arraySpec.GenericParameters.Add(new NamedTypeSpec("τ_0_0"));
        var optionalReturn = new NamedTypeSpec("Swift.Optional");
        optionalReturn.GenericParameters.Add(arraySpec);
        var method = CreateMethodWithReturn("mapArrayOptional", optionalReturn, parentDecl, moduleDecl);
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;
        method.UsesFreeFunctionWrapper = true;

        var output = EmitOne(method, typeDb, promotedSymbol: "SBW_TestModule_Mapper_mapArrayOptional");

        Assert.Contains("let result: Swift.Optional<Swift.Array<N>>", output);
        Assert.Contains("initializeMemory(as: Swift.Optional<Swift.Array<N>>.self", output);
    }

    #endregion

    #region StripArgLabel helper

    [Theory]
    [InlineData("value", "value")]
    [InlineData("x: value", "value")]
    [InlineData("from: source", "source")]
    [InlineData("a: &local", "&local")]
    [InlineData("name: adapter()", "adapter()")]
    [InlineData("Label1: ptr", "ptr")]
    [InlineData("_underscore: v", "v")]
    [InlineData("", "")]
    [InlineData(": missingLabel", ": missingLabel")]
    [InlineData("1bad: leadingDigit", "1bad: leadingDigit")]
    [InlineData("has-dash: v", "has-dash: v")]
    [InlineData("x:   trimmed", "trimmed")]
    public void StripArgLabel_RemovesLeadingIdentifierColonSpace(string input, string expected)
    {
        Assert.Equal(expected, MethodWrapperEmitter.StripArgLabel(input));
    }

    #endregion

    #region HasReturnTypeOnlyOverloadSibling — generic parent gate

    [Fact]
    public void HasReturnTypeOnlyOverloadSibling_GenericParent_ReturnsFalse()
    {
        // The disambiguation `as` cast path only exists in the direct (non-static-dispatch)
        // EmitSwiftMethodWrapper branch. Generic-host methods route through
        // EmitGenericStaticDispatchMethod, which has no cast-call path. The predicate
        // must refuse generic parents even when a same-name return-only sibling exists.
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
        var parent = new StructDecl
        {
            Name = "Builder",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Builder"),
            MangledName = "$s10TestModule7BuilderVN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
            },
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            IsFrozen = true,
            MetadataAccessor = "$sMa"
        };

        var paramTypeSpec = new NamedTypeSpec("Swift.Int");
        ArgumentDecl MakeParam(string name) => new ArgumentDecl
        {
            Name = name, PrivateName = name, SwiftTypeSpec = paramTypeSpec,
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
        };
        ArgumentDecl MakeReturn(TypeSpec spec) => new ArgumentDecl
        {
            Name = "", PrivateName = "", SwiftTypeSpec = spec,
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
        };

        var siblingA = new MethodDecl
        {
            Name = "buildExpression",
            MangledName = "siblingA",
            MethodType = MethodType.Instance, IsConstructor = false,
            CSSignature = new List<ArgumentDecl> { MakeReturn(new NamedTypeSpec("TestModule.Item")), MakeParam("e") },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent, ModuleDecl = moduleDecl,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        };
        var siblingB = new MethodDecl
        {
            Name = "buildExpression",
            MangledName = "siblingB",
            MethodType = MethodType.Instance, IsConstructor = false,
            CSSignature = new List<ArgumentDecl> { MakeReturn(new NamedTypeSpec("Swift.Array")), MakeParam("e") },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent, ModuleDecl = moduleDecl,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        };
        parent.Methods.Add(siblingA);
        parent.Methods.Add(siblingB);

        Assert.False(MethodWrapperEmitter.HasReturnTypeOnlyOverloadSibling(siblingA, parent));
        Assert.False(MethodWrapperEmitter.HasReturnTypeOnlyOverloadSibling(siblingB, parent));
    }

    [Fact]
    public void HasReturnTypeOnlyOverloadSibling_NonGenericParent_ReturnsTrue()
    {
        // Non-generic parent with two same-name same-param siblings whose only
        // difference is the return type — the path the cast disambiguation was
        // introduced for. Predicate should still fire.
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
        var parent = new StructDecl
        {
            Name = "Builder",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Builder"),
            MangledName = "$s10TestModule7BuilderVN",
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
        var paramTypeSpec = new NamedTypeSpec("Swift.Int");
        ArgumentDecl MakeParam(string name) => new ArgumentDecl
        {
            Name = name, PrivateName = name, SwiftTypeSpec = paramTypeSpec,
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
        };
        ArgumentDecl MakeReturn(TypeSpec spec) => new ArgumentDecl
        {
            Name = "", PrivateName = "", SwiftTypeSpec = spec,
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
        };
        var siblingA = new MethodDecl
        {
            Name = "buildExpression",
            MangledName = "siblingA",
            MethodType = MethodType.Instance, IsConstructor = false,
            CSSignature = new List<ArgumentDecl> { MakeReturn(new NamedTypeSpec("TestModule.Item")), MakeParam("e") },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent, ModuleDecl = moduleDecl,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        };
        var siblingB = new MethodDecl
        {
            Name = "buildExpression",
            MangledName = "siblingB",
            MethodType = MethodType.Instance, IsConstructor = false,
            CSSignature = new List<ArgumentDecl> { MakeReturn(new NamedTypeSpec("Swift.Array")), MakeParam("e") },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent, ModuleDecl = moduleDecl,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        };
        parent.Methods.Add(siblingA);
        parent.Methods.Add(siblingB);

        Assert.True(MethodWrapperEmitter.HasReturnTypeOnlyOverloadSibling(siblingA, parent));
    }

    [Fact]
    public void HasReturnTypeOnlyOverloadSibling_SameTypeDifferentLabels_ReturnsFalse()
    {
        // Two same-name same-param-TYPE siblings that differ by argument LABEL (and return
        // type) — e.g. UITableViewDelegate's tableView(_:viewForHeaderInSection:) -> UIView?
        // vs tableView(_:numberOfRowsInSection:) -> Int. These are distinguishable by an
        // ordinary labeled call, so the predicate must NOT fire: the label-erasing `as` cast
        // would pin by type only and can match an inherited same-type sibling
        // (viewForFooterInSection), producing "ambiguous use of 'tableView'".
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
        var parent = CreateClassDecl("Picker", moduleDecl);
        var paramTypeSpec = new NamedTypeSpec("Swift.Int");
        ArgumentDecl MakeParam(string label) => new ArgumentDecl
        {
            Name = label, PrivateName = "section", SwiftTypeSpec = paramTypeSpec,
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
        };
        ArgumentDecl MakeReturn(TypeSpec spec) => new ArgumentDecl
        {
            Name = "", PrivateName = "", SwiftTypeSpec = spec,
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
        };
        var siblingA = new MethodDecl
        {
            Name = "tableView",
            MangledName = "siblingA",
            MethodType = MethodType.Instance, IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                MakeReturn(new NamedTypeSpec("UIKit.UIView")),
                MakeParam("viewForHeaderInSection")
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent, ModuleDecl = moduleDecl,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        };
        var siblingB = new MethodDecl
        {
            Name = "tableView",
            MangledName = "siblingB",
            MethodType = MethodType.Instance, IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                MakeReturn(new NamedTypeSpec("Swift.Int")),
                MakeParam("numberOfRowsInSection")
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent, ModuleDecl = moduleDecl,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        };
        parent.Methods.Add(siblingA);
        parent.Methods.Add(siblingB);

        Assert.False(MethodWrapperEmitter.HasReturnTypeOnlyOverloadSibling(siblingA, parent));
        Assert.False(MethodWrapperEmitter.HasReturnTypeOnlyOverloadSibling(siblingB, parent));
    }

    [Fact]
    public void HasReturnTypeOnlyOverloadSibling_OverloadsDifferingByInout_ReturnsFalse()
    {
        // `scale(_: Int32) -> Bool` beside `scale(_: inout Int32)`: a call passing `&x` picks the
        // inout one and a call passing `x` the other, so neither needs the disambiguation cast, and
        // a cast that pins the inout overload to `(Int32) -> ()` cannot compile.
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
        var parent = CreateClassDecl("Scaler", moduleDecl);
        ArgumentDecl MakeParam(bool inOut) => new ArgumentDecl
        {
            Name = "_", PrivateName = "value", SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
            IsInOut = inOut, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
        };
        ArgumentDecl MakeReturn(TypeSpec spec) => new ArgumentDecl
        {
            Name = "", PrivateName = "", SwiftTypeSpec = spec,
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
        };
        MethodDecl MakeMethod(string mangled, TypeSpec returns, bool inOut) => new MethodDecl
        {
            Name = "scale",
            MangledName = mangled,
            MethodType = MethodType.Instance, IsConstructor = false,
            CSSignature = new List<ArgumentDecl> { MakeReturn(returns), MakeParam(inOut) },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent, ModuleDecl = moduleDecl,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        };
        var plain = MakeMethod("plain", new NamedTypeSpec("Swift.Bool"), inOut: false);
        var inout = MakeMethod("inout", new TupleTypeSpec(), inOut: true);
        parent.Methods.Add(plain);
        parent.Methods.Add(inout);

        Assert.False(MethodWrapperEmitter.HasReturnTypeOnlyOverloadSibling(plain, parent));
        Assert.False(MethodWrapperEmitter.HasReturnTypeOnlyOverloadSibling(inout, parent));
    }

    [Fact]
    public void BuildOverloadDisambiguationSignature_InoutParameter_KeepsItsInout()
    {
        // A genuine return-type-only pair whose parameter is inout: the cast's function type must
        // say so, or the `&x` argument has no inout parameter to bind to.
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
            Name = "scale",
            MangledName = "inout",
            MethodType = MethodType.Instance, IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = "", PrivateName = "", SwiftTypeSpec = new NamedTypeSpec("Swift.Bool"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new() { Name = "_", PrivateName = "value", SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
                    IsInOut = true, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = moduleDecl,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        };

        Assert.Equal("(inout Swift.Int32) -> Swift.Bool", MethodWrapperEmitter.BuildOverloadDisambiguationSignature(method));

        // The variadic call site casts the same way, so an inout parameter beside the variadic one
        // keeps its inout in both forms.
        method.HasVariadicParameter = true;
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "_", PrivateName = "rest",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.Int")),
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
        });
        Assert.Equal("(inout Swift.Int32, Swift.Int...) -> Swift.Bool",
            MethodWrapperEmitter.BuildVariadicCastSignature(method, useArrayForm: false));
        Assert.Equal("(inout Swift.Int32, [Swift.Int]) -> Swift.Bool",
            MethodWrapperEmitter.BuildVariadicCastSignature(method, useArrayForm: true));
    }

    [Theory]
    [InlineData(true, false)]   // throws-only
    [InlineData(false, true)]   // async-only
    [InlineData(true, true)]    // throws + async
    public void HasReturnTypeOnlyOverloadSibling_EffectfulMethod_ReturnsFalse(bool throws, bool isAsync)
    {
        // BuildOverloadDisambiguationSignature emits `(P) -> R` — no `throws`, no `async`.
        // Casting an effectful function to a non-effectful function type is a Swift
        // compile error, and the throwing wrapper still wraps the call in `try`.
        // The predicate must refuse effectful methods so the wrapper falls into the
        // ambiguity-tolerant emission path.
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
        var parent = new StructDecl
        {
            Name = "Builder",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Builder"),
            MangledName = "$s10TestModule7BuilderVN",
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
        var paramTypeSpec = new NamedTypeSpec("Swift.Int");
        ArgumentDecl MakeParam(string name) => new ArgumentDecl
        {
            Name = name, PrivateName = name, SwiftTypeSpec = paramTypeSpec,
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
        };
        ArgumentDecl MakeReturn(TypeSpec spec) => new ArgumentDecl
        {
            Name = "", PrivateName = "", SwiftTypeSpec = spec,
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
        };
        var siblingA = new MethodDecl
        {
            Name = "buildExpression",
            MangledName = "siblingA",
            MethodType = MethodType.Instance, IsConstructor = false,
            CSSignature = new List<ArgumentDecl> { MakeReturn(new NamedTypeSpec("TestModule.Item")), MakeParam("e") },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent, ModuleDecl = moduleDecl,
            Throws = throws, IsAsync = isAsync, IsSynthesizedAccessor = false
        };
        var siblingB = new MethodDecl
        {
            Name = "buildExpression",
            MangledName = "siblingB",
            MethodType = MethodType.Instance, IsConstructor = false,
            CSSignature = new List<ArgumentDecl> { MakeReturn(new NamedTypeSpec("Swift.Array")), MakeParam("e") },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent, ModuleDecl = moduleDecl,
            Throws = throws, IsAsync = isAsync, IsSynthesizedAccessor = false
        };
        parent.Methods.Add(siblingA);
        parent.Methods.Add(siblingB);

        Assert.False(MethodWrapperEmitter.HasReturnTypeOnlyOverloadSibling(siblingA, parent));
        Assert.False(MethodWrapperEmitter.HasReturnTypeOnlyOverloadSibling(siblingB, parent));
    }

    #endregion

    #region IsSimdVectorType Helper Tests

    // SIMD vector/matrix types must NOT take the by-value system-frozen-struct branch
    // in CdeclParamMapper. Swift simd_floatN passes in a single NEON vector register
    // whereas System.Numerics.VectorN passes as an HFA across separate FPRs, so a
    // by-value emission would land lanes in the wrong slots. IsSimdVectorType is the
    // wedge that routes them through the indirect IntPtr (CdeclFrozenStruct) path.

    [Fact]
    public void IsSimdVectorType_SimdAliasedNames_ReturnsTrue()
    {
        // simd.simd_floatN — the canonical post-alias-resolution names that flow into
        // PInvokeEmitter for free-function parameters.
        Assert.True(CdeclParamMapper.IsSimdVectorType(new NamedTypeSpec("simd.simd_float2")));
        Assert.True(CdeclParamMapper.IsSimdVectorType(new NamedTypeSpec("simd.simd_float3")));
        Assert.True(CdeclParamMapper.IsSimdVectorType(new NamedTypeSpec("simd.simd_float4")));
        Assert.True(CdeclParamMapper.IsSimdVectorType(new NamedTypeSpec("simd.simd_float4x4")));
    }

    [Fact]
    public void IsSimdVectorType_BoundGenericSimdNFloat_ReturnsTrue()
    {
        // Swift.SIMD2/3/4<Float> — the sugar form that appears unresolved in
        // .swiftinterface output and reaches the IsBoundGeneric branch before any
        // alias resolution. This is the form that actually trips the bug in
        // generated bindings for fixtures declaring `simd_float3` params.
        foreach (var name in new[] { "Swift.SIMD2", "Swift.SIMD3", "Swift.SIMD4" })
        {
            var spec = new NamedTypeSpec(name);
            spec.GenericParameters.Add(new NamedTypeSpec("Swift.Float"));
            Assert.True(CdeclParamMapper.IsSimdVectorType(spec));
        }
    }

    [Fact]
    public void IsSimdVectorType_BoundGenericSimdNNonFloat_ReturnsFalse()
    {
        // Swift.SIMD3<Int32>, Swift.SIMD4<Double> etc. have different storage and
        // are not projected onto System.Numerics types — they must NOT be wedged.
        var simd3Int = new NamedTypeSpec("Swift.SIMD3");
        simd3Int.GenericParameters.Add(new NamedTypeSpec("Swift.Int32"));
        Assert.False(CdeclParamMapper.IsSimdVectorType(simd3Int));

        var simd4Double = new NamedTypeSpec("Swift.SIMD4");
        simd4Double.GenericParameters.Add(new NamedTypeSpec("Swift.Double"));
        Assert.False(CdeclParamMapper.IsSimdVectorType(simd4Double));
    }

    [Fact]
    public void IsSimdVectorType_NonSimdFrozenStruct_ReturnsFalse()
    {
        // Other frozen system structs (CGPoint, CGRect, Foundation.URL etc.) must
        // continue down the existing by-value path.
        Assert.False(CdeclParamMapper.IsSimdVectorType(new NamedTypeSpec("CoreGraphics.CGPoint")));
        Assert.False(CdeclParamMapper.IsSimdVectorType(new NamedTypeSpec("CoreGraphics.CGRect")));
        Assert.False(CdeclParamMapper.IsSimdVectorType(new NamedTypeSpec("Foundation.URL")));
        Assert.False(CdeclParamMapper.IsSimdVectorType(new NamedTypeSpec("Swift.Int")));
    }

    [Fact]
    public void IsSimdVectorType_BareSimdNNoGenericArg_ReturnsFalse()
    {
        // Bare Swift.SIMD3 without a generic argument is not a valid use site;
        // the predicate must not fire on it (would otherwise mis-classify
        // unresolved parser artifacts).
        Assert.False(CdeclParamMapper.IsSimdVectorType(new NamedTypeSpec("Swift.SIMD3")));
    }

    #endregion

    #region ABI-Safety Refusals — closure params and optional bridged-container returns

    [Fact]
    public void CanEmitStaticDispatch_GenericStructParent_ClosureParam_ReturnsFalse()
    {
        // A closure crosses the C boundary as two words — the function pointer and the captured
        // context — and the managed P/Invoke always writes both. The static-dispatch argument
        // loop maps every parameter to exactly ONE word, so admitting a closure would emit two
        // descriptions of the same call that disagree on how many arguments there are. The
        // control below is the same method with the closure swapped for an Int and nothing else,
        // so a future change that broadens the refusal for an unrelated reason still reds here.
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };

        var closureMethod = CreateMethodWithParam(
            "run", new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty), "handler", parentDecl, moduleDecl);
        var closureEnv = new MethodEnvironment(closureMethod, typeDb);
        Assert.False(GenericDispatchEmitter.CanEmitStaticDispatch(
            closureEnv, parentDecl, GenericDispatchKind.Method));

        var intMethod = CreateMethodWithParam(
            "run", new NamedTypeSpec("Swift.Int"), "handler", parentDecl, moduleDecl);
        var intEnv = new MethodEnvironment(intMethod, typeDb);
        Assert.True(GenericDispatchEmitter.CanEmitStaticDispatch(
            intEnv, parentDecl, GenericDispatchKind.Method));
    }

    [Fact]
    public void CanEmitStaticDispatch_GenericStructParent_OptionalClosureParam_ReturnsFalse()
    {
        // Optional<() -> ()> is still a closure on the managed side — it occupies the same two
        // slots — so the arity refusal has to see through the Optional wrapper too.
        var (moduleDecl, typeDb) = CreateTestEnvironment("GenericBox");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateStructDecl("GenericBox", moduleDecl);
        parentDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };

        var optionalClosure = new NamedTypeSpec("Swift.Optional",
            new TypeSpec[] { new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty) });
        var method = CreateMethodWithParam("run", optionalClosure, "handler", parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.False(GenericDispatchEmitter.CanEmitStaticDispatch(
            env, parentDecl, GenericDispatchKind.Method));
    }

    [Fact]
    public void EvaluateWrapperEligibility_OptionalObjCBridgeableContainerReturn_IsAccepted()
    {
        // Swift `[URL]?` and the managed binding now agree on one nullable retained collection
        // pointer, so this shape no longer needs a defensive wrapper rejection.
        var (moduleDecl, typeDb) = CreateTestEnvironmentWithExtraTypes(
            "MyType",
            ("Foundation.URL", TypeRecordFlags.ObjCBridgeable, TypeRecordKind.Struct, (string?)null));
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";
        // Extra types are queued on TestModule; TryGetTypeRecord keys by SwiftTypeName.Module,
        // so drain the queued Foundation.URL record into its owning module.
        typeDb.AddModuleDatabase(new ModuleTypeDatabase("Foundation", "/tmp/Foundation.dylib"));

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalUrlArray = new NamedTypeSpec("Swift.Optional",
            new TypeSpec[] { new NamedTypeSpec("Swift.Array", new TypeSpec[] { new NamedTypeSpec("Foundation.URL") }) });
        var method = CreateMethodWithReturn("recentUrls", optionalUrlArray, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.True(MethodWrapperEmitter.EvaluateWrapperEligibility(env).IsWrappable);
        Assert.True(MethodWrapperEmitter.ShouldEmitWrapper(env));

        var (returnMapping, needsResultPtr) = CdeclReturnMapping.Classify(optionalUrlArray, typeDb);
        Assert.Equal(CdeclReturnKind.OptionalClassPointer, returnMapping.Kind);
        Assert.False(needsResultPtr);
        Assert.False(MarshallingHelpers.CdeclOptionalReturnNeedsIndirectResult(optionalUrlArray, typeDb));

        method.UsesCdeclMethodWrapper = true;
        env.PromoteSymbol("SBW_TestModule_MyType_recentUrls_abc12345");
        var sw = new StringWriter();
        MethodWrapperEmitter.EmitSwiftMethodWrapper(
            new SwiftWriter(sw), env, new ModuleEmissionContext());

        var output = sw.ToString();
        Assert.Contains("-> Swift.UnsafeMutableRawPointer?", output);
        Assert.Contains("Swift.Unmanaged.passRetained", output);
        Assert.DoesNotContain("resultPtr", output);
        Assert.DoesNotContain("hasValuePtr", output);
    }

    [Fact]
    public void EvaluateWrapperEligibility_OptionalNonBridgeableContainerReturn_NotRejectedForBridging()
    {
        // Same Optional-of-Array shape with an element that does NOT bridge to an ObjC
        // collection. Whatever else decides this member's fate, the bridged-container refusal
        // must not be what fires — otherwise the guard is reading "Optional array" rather than
        // "Optional array of a bridged element".
        var (moduleDecl, typeDb) = CreateTestEnvironment("MyType");
        typeDb.AsyncLibraryName = "TestModuleSwiftBindings";

        var parentDecl = CreateClassDecl("MyType", moduleDecl);
        var optionalIntArray = new NamedTypeSpec("Swift.Optional",
            new TypeSpec[] { new NamedTypeSpec("Swift.Array", new TypeSpec[] { new NamedTypeSpec("Swift.Int") }) });
        var method = CreateMethodWithReturn("recentCounts", optionalIntArray, parentDecl, moduleDecl);
        var env = new MethodEnvironment(method, typeDb);

        Assert.NotEqual("optional_bridged_container_return",
            MethodWrapperEmitter.EvaluateWrapperEligibility(env).Reason);
    }

    #endregion

    [Fact]
    public void RenderIndirectResultMetatype_ClosureReturn_DropsParameterAttributes()
    {
        // `@escaping`/`@Sendable` describe how a closure is passed, not what it is: carried into
        // metatype position they emit Swift that does not compile, and a wrapper swiftc rejects is
        // stripped from the dylib rather than failing the build. Every wrapper route that writes an
        // indirect result shares this renderer so no route can miss the strip on its own.
        var closure = new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty);
        closure.Attributes.Add(new TypeSpecAttribute("escaping"));

        var metatype = MethodWrapperEmitter.RenderIndirectResultMetatype(closure);

        Assert.DoesNotContain("@escaping", metatype);
        Assert.DoesNotContain("@Sendable", metatype);
        // The parentheses are what make `.self` bind to the whole closure type.
        Assert.StartsWith("(", metatype);
        Assert.EndsWith(").self", metatype);
    }

    [Fact]
    public void RenderIndirectResultMetatype_ExistentialReturn_ParenthesizesTheComposition()
    {
        // Without the parens `.self` binds to the last protocol of the composition alone.
        var metatype = MethodWrapperEmitter.RenderIndirectResultMetatype(
            new NamedTypeSpec("any TestModule.Alpha & TestModule.Beta"));

        Assert.Equal("(any TestModule.Alpha & TestModule.Beta).self", metatype);
    }
}
