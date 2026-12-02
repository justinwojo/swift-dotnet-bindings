// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

public class TypeHandlersOutputTests
{
    [Fact]
    public void Emit_ClassHandler_ProjectsOwnedSwiftClassHandleWithoutFinalizer()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var classDecl = new ClassDecl
        {
            Name = "Loader",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Loader"),
            MangledName = "$s10TestModule6LoaderCN",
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

        var (csOutput, _) = EmitType(classDecl, typeDatabase, new ClassHandler(new NullLogger<ClassHandler>()));

        Assert.Contains("public partial class Loader : ISwiftObject, IDisposable", csOutput);
        Assert.Contains("SwiftClassHandle<Loader> _handle", csOutput);
        Assert.Contains("public SwiftClassHandle<Loader> Payload => _handle;", csOutput);
        // Finding 56a: non-reflective borrowed-marshal finalizer suppression — class handle is the payload.
        Assert.Contains("void ISwiftObject.SuppressPayloadFinalizer() => GC.SuppressFinalize(_handle);", csOutput);
        Assert.Contains("LibraryImport(\"/tmp/TestModule.dylib\", EntryPoint = \"$s10TestModule6LoaderCNMa\")]", csOutput);

        Assert.DoesNotContain("~Loader()", csOutput);
        Assert.Contains("SwiftClassHandle<Loader>", csOutput);
        Assert.Contains("_handle.Dispose()", csOutput);
    }

    [Fact]
    public void Emit_ClassHandler_EmitsEquatableConformanceInterface()
    {
        // Only Equatable gets interface emission (has special C# implementation via SwiftEquatable.Equals)
        // Other protocols are tracked in GetProtocolConformanceDescriptor but not as interfaces
        // until protocol method emission on conforming types is implemented.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var classDecl = new ClassDecl
        {
            Name = "Loader",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Loader"),
            MangledName = "$s10TestModule6LoaderCN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>
            {
                new(
                    SwiftTypeName.FromModuleQualifiedName("TestModule.Loader"),
                    SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
                    "$s10TestModule6LoaderCSQAAMc")
            },
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };

        var (csOutput, _) = EmitType(classDecl, typeDatabase, new ClassHandler(new NullLogger<ClassHandler>()));

        Assert.Contains("public partial class Loader : ISwiftObject, IDisposable, IEquatable<Loader>", csOutput);
    }

    [Fact]
    public void Emit_ClassHandler_EmitsSameModuleProtocolConformanceInterfaces()
    {
        // Same-module protocol conformances should be emitted as interfaces
        // so that C# types implement the protocol interface
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var classDecl = new ClassDecl
        {
            Name = "Loader",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Loader"),
            MangledName = "$s10TestModule6LoaderCN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>
            {
                new(
                    SwiftTypeName.FromModuleQualifiedName("TestModule.Loader"),
                    SwiftTypeName.FromModuleQualifiedName("TestModule.AnyInterpolatable"),
                    "$s10TestModule6LoaderVAA16AnyInterpolatableAAMc")
            },
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };

        var (csOutput, _) = EmitType(classDecl, typeDatabase, new ClassHandler(new NullLogger<ClassHandler>()));

        // Same-module protocol conformance should appear in the interface list
        Assert.Contains("ISwiftObject, IDisposable, IAnyInterpolatable", csOutput);
        // And the conformance should also be in the dictionary for GetProtocolConformanceDescriptor
        Assert.Contains("{typeof(IAnyInterpolatable)", csOutput);
    }

    [Fact]
    public void Emit_ClassHandler_SkipsType_WithUnsupportedSwiftUIConstraint()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var classDecl = new ClassDecl
        {
            Name = "VectorAnimationView",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.VectorAnimationView"),
            MangledName = "$s10TestModule10VectorAnimationViewCN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>
            {
                new(
                    "τ_0_0",
                    "T",
                    new List<GenericParameterConformance>
                    {
                        new(new[] { "τ_0_0" }, SwiftTypeName.FromModuleQualifiedName("SwiftUI.View"), ConformanceKind.Protocol)
                    },
                    new List<GenericParameterConformance>())
            },
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };

        var (csOutput, _) = EmitType(classDecl, typeDatabase, new ClassHandler(new NullLogger<ClassHandler>()));

        // No binding code emitted — only unsupported comment
        Assert.DoesNotContain("public", csOutput);
        Assert.Contains("// Unsupported:", csOutput);
    }

    [Fact]
    public void Emit_ClassHandler_GenericClass_UsesTypeArgumentsInSelfReferences()
    {
        // Test exercises type-argument substitution in IEquatable<Keyframe<T>> and
        // typeof(IEquatable<Keyframe<T>>). To keep IEquatable emitted on a generic, the
        // type's Equatable conformance must be unconditional in C# terms — i.e. T must be
        // constrained to Equatable. EquatableConformanceHelper drops typed equality on
        // generic conditional Equatable so that IEquatable<Foo<T>> is not emitted when
        // the C# generic-parameter constraints do not guarantee T's witness. Register
        // Swift.Equatable as a Protocol so the constraint resolves cleanly through the
        // PWT/where-clause emitters.
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "IEquatable"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        var moduleDecl = CreateModuleDecl("TestModule");
        var classDecl = new ClassDecl
        {
            Name = "Keyframe",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Keyframe"),
            MangledName = "$s10TestModule8KeyframeCN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>
            {
                // T : Equatable so the type's Equatable conformance is unconditional in C# terms
                // (matches the Swift `extension Keyframe : Equatable where T : Equatable` shape).
                // EquatableConformanceHelper drops typed equality on generic types whose
                // Equatable witness can't be guaranteed from the C# constraint set.
                new(
                    "τ_0_0",
                    "T",
                    new List<GenericParameterConformance>
                    {
                        new(
                            new[] { "τ_0_0" },
                            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
                            ConformanceKind.Protocol)
                    },
                    new List<GenericParameterConformance>())
            },
            Conformances = new List<TypeConformance>
            {
                new(
                    SwiftTypeName.FromModuleQualifiedName("TestModule.Keyframe"),
                    SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
                    "$s10TestModule8KeyframeCSQAAMc")
            },
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };

        var (csOutput, _) = EmitType(classDecl, typeDatabase, new ClassHandler(new NullLogger<ClassHandler>()));

        Assert.Contains("public partial class Keyframe<T> : ISwiftObject, IDisposable, IEquatable<Keyframe<T>>", csOutput);
        Assert.Contains("SwiftMarshal.SwiftClassFromPayload<Keyframe<T>>(handle, static h =>", csOutput);
        Assert.Contains("var obj = new Keyframe<T>(new SwiftHandle(h));", csOutput);
        Assert.Contains("Swift.Runtime.SwiftDisposeScope.TryRegister(obj);", csOutput);
        Assert.Contains("return obj;", csOutput);
        Assert.Contains("{typeof(IEquatable<Keyframe<T>>)", csOutput);
    }

    [Fact]
    public void Emit_NonFrozenStructHandler_ProjectsClassWithDisposablePayloadAndEagerSize()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("CacheKey", moduleDecl, isFrozen: false, requiresMemoryManagement: true);

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new NonFrozenStructHandler(new NullLogger<NonFrozenStructHandler>()));

        Assert.Contains("public partial class CacheKey : ISwiftObject, ISwiftStruct, IDisposable", csOutput);
        Assert.Contains("SwiftSafeHandle<CacheKey> _payload", csOutput);
        Assert.Contains("public SwiftSafeHandle<CacheKey> Payload => _payload;", csOutput);
        // Finding 56a: non-reflective borrowed-marshal finalizer suppression — the SafeHandle payload field.
        Assert.Contains("void ISwiftObject.SuppressPayloadFinalizer() => GC.SuppressFinalize(_payload);", csOutput);
        // Finding 56b: NO wrapper ~CacheKey() finalizer — the _payload SwiftSafeHandle is itself a
        // CriticalFinalizerObject whose own finalizer releases the Swift value (Cdecl VWT-destroy
        // trampoline). A second wrapper finalizer would only re-do that release and make every
        // instance a second finalizable object. Dispose forwards to the payload and suppresses,
        // matching the class-wrapper pattern.
        Assert.DoesNotContain("~CacheKey()", csOutput);
        Assert.Contains("_payload.Dispose();", csOutput);
        Assert.Contains("GC.SuppressFinalize(this);", csOutput);

        Assert.Contains("static nuint _payloadSize = SwiftObjectHelper<CacheKey>.GetTypeMetadata().Size;", csOutput);
        Assert.DoesNotContain("_payloadSizeCache", csOutput);
    }

    [Fact]
    public void Emit_NonFrozenStruct_OsGated_EmitsLazyPayloadSizeProperty()
    {
        // An OS-gated type's eager `_payloadSize` field initializer runs in the static cctor on the
        // FIRST reference to the type — before the member-level runtime guard — so on a host OS below
        // the type's Swift @available floor that cctor resolves metadata that does not exist and
        // aborts uncatchably on Mono. The emitter must instead defer the resolution to a lazily-
        // computed property, so a below-floor touch throws a catchable PlatformNotSupportedException
        // through the member guard rather than crashing at type-load.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("CacheKey", moduleDecl, isFrozen: false, requiresMemoryManagement: true);
        structDecl.AvailabilityAnnotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "99.0", null, null, false, false, null, null)
        };

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new NonFrozenStructHandler(new NullLogger<NonFrozenStructHandler>()));

        Assert.Contains("static nuint? _payloadSizeCache;", csOutput);
        Assert.Contains(
            "static nuint _payloadSize => (nuint)(_payloadSizeCache ??= SwiftObjectHelper<CacheKey>.GetTypeMetadata().Size);",
            csOutput);
        // The eager field initializer form must be gone — it is the cctor-time crash surface.
        Assert.DoesNotContain("static nuint _payloadSize = SwiftObjectHelper<CacheKey>.GetTypeMetadata().Size;", csOutput);
    }

    [Fact]
    public void Emit_NonFrozenStruct_OsGated_Generic_ShortCircuitsHelperPInvokeAccessorBelowFloor()
    {
        // The GENERIC sibling of the gated-`_payloadSize` fix. A generic non-frozen struct routes
        // `_payloadSize` through the helper-class metadata accessor wrapped in
        // TypeMetadata.RegisterAndGetSize (SwiftObjectHelper<Foo<T>> would crash Mono's generic
        // sharing). That eager initializer still runs in the static cctor on first reference — before
        // the member guard — so for a gated generic type the native accessor must be short-circuited
        // below the floor. Unlike the non-generic case it stays EAGER (NativeAOT relies on the cctor
        // populating the metadata cache + NewFromPayloadDispatcher); only the accessor call is guarded
        // by the positive "is available" condition, with a 0 fallback that is never read because every
        // member guard throws PlatformNotSupportedException first.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("CacheKey", moduleDecl, isFrozen: false, requiresMemoryManagement: true);
        structDecl.GenericParameters.Add(new GenericArgumentDecl(
            "τ_0_0",
            "T",
            new List<GenericParameterConformance>(),
            new List<GenericParameterConformance>()));
        structDecl.AvailabilityAnnotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "99.0", null, null, false, false, null, null)
        };

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new NonFrozenStructHandler(new NullLogger<NonFrozenStructHandler>()));

        // Eager RegisterAndGetSize helper-PInvoke initializer preserved, but guarded by availability.
        Assert.Contains("? TypeMetadata.RegisterAndGetSize(typeof(CacheKey<T>),", csOutput);
        Assert.Contains(": (nuint)0;", csOutput);
        Assert.Contains("!global::System.OperatingSystem.IsOSPlatformVersionAtLeast(\"ios\", 99, 0)", csOutput);
        // The unconditional eager initializer (cctor-time crash surface) must be gone, and a generic
        // gated type must NOT degrade to the non-generic lazy property (that would change registration
        // timing NativeAOT relies on).
        Assert.DoesNotContain("static nuint _payloadSize = TypeMetadata.RegisterAndGetSize(typeof(CacheKey<T>),", csOutput);
        Assert.DoesNotContain("_payloadSizeCache", csOutput);
    }

    [Fact]
    public void Emit_FrozenStructHandler_ForValueStruct_EmitsUnsafeStruct()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Point", moduleDecl, isFrozen: true, requiresMemoryManagement: false);

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new FrozenStructHandler(new NullLogger<FrozenStructHandler>()));

        Assert.Contains("public unsafe partial struct Point : ISwiftObject, IDisposable", csOutput);
        Assert.DoesNotContain("public unsafe class Point : ISwiftObject, IDisposable", csOutput);
    }

    [Fact]
    public void Emit_FrozenStructHandler_ReferenceLikeStructProjectsDisposableClassWithBuffer()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Blob", moduleDecl, isFrozen: true, requiresMemoryManagement: true);

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new FrozenStructHandler(new NullLogger<FrozenStructHandler>()));

        Assert.Contains("public partial class Blob : ISwiftObject, ISwiftStruct, IDisposable", csOutput);
        Assert.Contains("public struct Buffer {", csOutput);
        Assert.Contains("public unsafe PayloadBuffer<Blob.Buffer> PayloadBuffer => new PayloadBuffer<Blob.Buffer>(_payload);", csOutput);
        // Finding 56b: no wrapper ~Blob() finalizer — the _payload SwiftSafeHandle's own critical
        // finalizer releases the Swift value; a second finalizer is redundant.
        Assert.DoesNotContain("~Blob()", csOutput);
        Assert.Contains("_payload.Dispose();", csOutput);
        Assert.Contains("GC.SuppressFinalize(this);", csOutput);
    }

    [Fact]
    public void Emit_FrozenStructHandler_WithPropertyNestedTypeCollision_RenamesProperty()
    {
        // Parent struct "NetworkConfig" has:
        // - property "configuration" → PascalCase "Configuration"
        // - nested frozen struct "Configuration"
        // Expected: property renamed to "ConfigurationValue" (type keeps original name)
        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");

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
        typeDatabase.AddModuleDatabase(swiftModule);

        var parentSwiftName = SwiftTypeName.FromModuleQualifiedName("TestModule.NetworkConfig");
        module.RegisterType(parentSwiftName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "NetworkConfig"),
            SwiftTypeName = parentSwiftName,
            MetadataAccessor = "$s10TestModule13NetworkConfigVMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct
        });

        var nestedSwiftName = SwiftTypeName.FromModuleQualifiedName("TestModule.NetworkConfig.Configuration");
        module.RegisterType(nestedSwiftName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "NetworkConfig.Configuration"),
            SwiftTypeName = nestedSwiftName,
            MetadataAccessor = "$s10TestModule13NetworkConfigV13ConfigurationVMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct
        });

        typeDatabase.AddModuleDatabase(module);

        var moduleDecl = CreateModuleDecl("TestModule");

        var nestedStructDecl = new StructDecl
        {
            Name = "Configuration",
            SwiftTypeName = nestedSwiftName,
            MangledName = "$s10TestModule13NetworkConfigV13ConfigurationVN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = moduleDecl,
            IsFrozen = true,
            MetadataAccessor = "$s10TestModule13NetworkConfigV13ConfigurationVMa"
        };

        var parentStructDecl = new StructDecl
        {
            Name = "NetworkConfig",
            SwiftTypeName = parentSwiftName,
            MangledName = "$s10TestModule13NetworkConfigVN",
            Properties = new List<PropertyDecl>
            {
                new()
                {
                    Name = "configuration",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsStatic = false,
                    HasStorage = true,
                    Accessors = new List<AccessorDecl>(),
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl> { nestedStructDecl },
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            IsFrozen = true,
            MetadataAccessor = "$s10TestModule13NetworkConfigVMa"
        };
        nestedStructDecl.ParentDecl = parentStructDecl;
        moduleDecl.Types.Add(parentStructDecl);

        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(swiftOutput);

        var handler = new FrozenStructHandler(new NullLogger<FrozenStructHandler>());
        var env = handler.Marshal(parentStructDecl, typeDatabase);
        var conductor = new Conductor(new NullLoggerFactory());
        handler.Emit(csWriter, swiftWriter, env, conductor, TypeHandlerContext.Empty);

        var output = csOutput.ToString();

        // Nested type should keep original name "Configuration" (no Info suffix)
        Assert.Contains("partial struct Configuration", output);
        Assert.DoesNotContain("ConfigurationInfo", output);
        // TypeDatabase should NOT be modified
        Assert.True(typeDatabase.TryGetTypeRecord(nestedSwiftName, out var updatedRecord));
        Assert.Equal("NetworkConfig.Configuration", updatedRecord!.CSharpTypeName.Name);
    }

    [Fact]
    public void Emit_FrozenStructHandler_PropertyTypeIsNestedType_RenamesTypeNotProperty()
    {
        // Property "configuration" → PascalCase "Configuration" collides with nested type "Configuration".
        // Since the property type IS the nested type, rename the nested TYPE (→ "ConfigurationInfo",
        // struct → "Info" suffix) instead of the property. This keeps the property name clean for
        // better consumer ergonomics.
        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase("ImagePipeline", "/tmp/ImagePipeline.dylib");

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
        typeDatabase.AddModuleDatabase(swiftModule);

        var parentSwiftName = SwiftTypeName.FromModuleQualifiedName("ImagePipeline.ImageService");
        module.RegisterType(parentSwiftName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ImagePipeline", "ImageService"),
            SwiftTypeName = parentSwiftName,
            MetadataAccessor = "$s13ImagePipeline12ImageServiceVMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct
        });

        var nestedSwiftName = SwiftTypeName.FromModuleQualifiedName("ImagePipeline.ImageService.Configuration");
        module.RegisterType(nestedSwiftName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ImagePipeline", "ImagePipeline.Configuration"),
            SwiftTypeName = nestedSwiftName,
            MetadataAccessor = "$s13ImagePipeline12ImageServiceV13ConfigurationVMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct
        });

        typeDatabase.AddModuleDatabase(module);

        var moduleDecl = CreateModuleDecl("ImagePipeline");

        var nestedStructDecl = new StructDecl
        {
            Name = "Configuration",
            SwiftTypeName = nestedSwiftName,
            MangledName = "$s13ImagePipeline12ImageServiceV13ConfigurationVN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = moduleDecl,
            IsFrozen = true,
            MetadataAccessor = "$s13ImagePipeline12ImageServiceV13ConfigurationVMa"
        };

        // Property "configuration" with type "ImagePipeline.ImageService.Configuration" (nested type)
        // The InnerType chain: NamedTypeSpec("ImagePipeline.ImageService") -> InnerType -> NamedTypeSpec("Configuration")
        var configTypeSpec = new NamedTypeSpec("ImagePipeline.ImageService")
        {
            InnerType = new NamedTypeSpec("Configuration")
        };

        var parentStructDecl = new StructDecl
        {
            Name = "ImageService",
            SwiftTypeName = parentSwiftName,
            MangledName = "$s13ImagePipeline12ImageServiceVN",
            Properties = new List<PropertyDecl>
            {
                new()
                {
                    Name = "configuration",
                    SwiftTypeSpec = configTypeSpec,
                    IsStatic = false,
                    HasStorage = true,
                    Accessors = new List<AccessorDecl>(),
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl> { nestedStructDecl },
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            IsFrozen = true,
            MetadataAccessor = "$s13ImagePipeline12ImageServiceVMa"
        };
        nestedStructDecl.ParentDecl = parentStructDecl;
        moduleDecl.Types.Add(parentStructDecl);

        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(swiftOutput);

        // Pre-pass: apply CSharpTypeName renames before emission
        NameProvider.PrecomputeNestedTypeRenames(moduleDecl, typeDatabase);

        var handler = new FrozenStructHandler(new NullLogger<FrozenStructHandler>());
        var env = handler.Marshal(parentStructDecl, typeDatabase);
        var conductor = new Conductor(new NullLoggerFactory());
        handler.Emit(csWriter, swiftWriter, env, conductor, TypeHandlerContext.Empty);

        var output = csOutput.ToString();

        // Property should keep original name "Configuration" (no "Value" suffix)
        Assert.DoesNotContain("ConfigurationValue", output);
        // Nested type should be renamed to "ConfigurationInfo" in C# declaration
        Assert.Contains("partial struct ConfigurationInfo", output);
    }

    [Fact]
    public void Emit_ClassHandler_RenamedNestedClass_SwiftClassHandleUsesRenamedName()
    {
        // Bug: When a nested class is renamed (Animator → AnimatorInfo to avoid property collision),
        // SwiftClassHandle<T> in the private constructor must use the renamed name.
        // This test exercises the full ClassHandler emission path, not just the helper method.
        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase("ImageLoader", "/tmp/ImageLoader.dylib");

        var parentSwiftName = SwiftTypeName.FromModuleQualifiedName("ImageLoader.ImageTransition");
        module.RegisterType(parentSwiftName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ImageLoader", "ImageTransition"),
            SwiftTypeName = parentSwiftName,
            MetadataAccessor = "$sMa",
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class
        });

        var nestedSwiftName = SwiftTypeName.FromModuleQualifiedName("ImageLoader.ImageTransition.Animator");
        module.RegisterType(nestedSwiftName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ImageLoader", "ImageTransition.Animator"),
            SwiftTypeName = nestedSwiftName,
            MetadataAccessor = "$sMa",
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class
        });

        typeDatabase.AddModuleDatabase(module);

        var moduleDecl = CreateModuleDecl("ImageLoader");

        var nestedClassDecl = new ClassDecl
        {
            Name = "Animator",
            SwiftTypeName = nestedSwiftName,
            MangledName = "$s11ImageLoader15ImageTransitionC8AnimatorCN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null!, // Set below
            ModuleDecl = moduleDecl,
        };

        // Property "animator" with type "ImageLoader.ImageTransition.Animator" (nested class)
        var animatorTypeSpec = new NamedTypeSpec("ImageLoader.ImageTransition")
        {
            InnerType = new NamedTypeSpec("Animator")
        };

        var parentClassDecl = new ClassDecl
        {
            Name = "ImageTransition",
            SwiftTypeName = parentSwiftName,
            MangledName = "$s11ImageLoader15ImageTransitionCN",
            Properties = new List<PropertyDecl>
            {
                new()
                {
                    Name = "animator",
                    SwiftTypeSpec = animatorTypeSpec,
                    IsStatic = false,
                    HasStorage = true,
                    Accessors = new List<AccessorDecl>(),
                    ParentDecl = null!, // Set implicitly
                    ModuleDecl = moduleDecl
                }
            },
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl> { nestedClassDecl },
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
        nestedClassDecl.ParentDecl = parentClassDecl;
        moduleDecl.Types.Add(parentClassDecl);

        // Pre-pass: apply CSharpTypeName renames (Animator → AnimatorInfo)
        NameProvider.PrecomputeNestedTypeRenames(moduleDecl, typeDatabase);

        // Emit the nested class through ClassHandler
        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(swiftOutput);

        var handler = new ClassHandler(new NullLogger<ClassHandler>());
        var env = handler.Marshal(nestedClassDecl, typeDatabase);
        var conductor = new Conductor(new NullLoggerFactory());
        handler.Emit(csWriter, swiftWriter, env, conductor, TypeHandlerContext.Empty);

        var output = csOutput.ToString();

        // The nested class should be renamed to AnimatorInfo
        Assert.Contains("partial class AnimatorInfo", output);
        // SwiftClassHandle<T> must use the renamed name everywhere
        Assert.Contains("SwiftClassHandle<AnimatorInfo>", output);
        // The old unrenamed name must NOT appear in SwiftClassHandle
        Assert.DoesNotContain("SwiftClassHandle<Animator>", output);
    }

    [Fact]
    public void Emit_ClassHandler_Hashable_EmitsSwiftHashableGetHashCode()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var classDecl = new ClassDecl
        {
            Name = "Point",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Point"),
            MangledName = "$s10TestModule5PointCN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>
            {
                new(
                    SwiftTypeName.FromModuleQualifiedName("TestModule.Point"),
                    SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
                    "$s10TestModule5PointCSQAAMc"),
                new(
                    SwiftTypeName.FromModuleQualifiedName("TestModule.Point"),
                    SwiftTypeName.FromModuleQualifiedName("Swift.Hashable"),
                    "$s10TestModule5PointCSHAAMc")
            },
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };

        var (csOutput, _) = EmitType(classDecl, typeDatabase, new ClassHandler(new NullLogger<ClassHandler>()));

        Assert.Contains("SwiftHashable.GetHashCode(this)", csOutput);
    }

    [Fact]
    public void Emit_FrozenStructHandler_Equatable_EmitsEquatable()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Point", moduleDecl, isFrozen: true, requiresMemoryManagement: false);
        structDecl.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Point"),
            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            "$s10TestModule5PointVSQAAMc"));

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new FrozenStructHandler(new NullLogger<FrozenStructHandler>()));

        Assert.Contains("IEquatable<Point>", csOutput);
        Assert.Contains("SwiftEquatable.Equals", csOutput);
    }

    [Fact]
    public void Emit_FrozenStructHandler_InternalEquatable_SuppressesSwiftEqualityWrapper()
    {
        // An internal Equatable struct can't be named from the separately-compiled wrapper module,
        // so emitting the @_cdecl `_eq` wrapper would reference an unspellable type, fail to compile,
        // get stripped by the reconciler, and leave a dangling C# PInvoke_eq pointing at a symbol
        // nothing defines (SWIFTBIND108). The wrapper must be suppressed and the managed
        // SwiftEquatable.Equals fallback used instead.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings"; // wire the wrapper library
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Secret", moduleDecl, isFrozen: true, requiresMemoryManagement: false);
        structDecl.IsModuleInternal = true;
        structDecl.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Secret"),
            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            "$s10TestModule6SecretVSQAAMc"));

        var (csOutput, swiftOutput) = EmitType(structDecl, typeDatabase, new FrozenStructHandler(new NullLogger<FrozenStructHandler>()));

        Assert.DoesNotContain("_eq_", swiftOutput);          // no @_cdecl equality wrapper emitted
        Assert.DoesNotContain("PInvoke_eq", csOutput);       // no dangling native equality P/Invoke
        Assert.Contains("SwiftEquatable.Equals", csOutput);  // managed fallback preserved
    }

    [Fact]
    public void Emit_FrozenStructHandler_PublicEquatable_EmitsSwiftEqualityWrapper()
    {
        // Negative control: a PUBLIC Equatable struct (same setup, not internal) DOES emit the
        // @_cdecl `_eq` wrapper — proving the suppression above is driven by the internal flag,
        // not by the harness failing to wire the wrapper library.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Visible", moduleDecl, isFrozen: true, requiresMemoryManagement: false);
        structDecl.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Visible"),
            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            "$s10TestModule7VisibleVSQAAMc"));

        var (_, swiftOutput) = EmitType(structDecl, typeDatabase, new FrozenStructHandler(new NullLogger<FrozenStructHandler>()));

        Assert.Contains("_eq_", swiftOutput);
    }

    [Fact]
    public void Emit_NonFrozenStructHandler_Equatable_EmitsEquatable()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("CacheKey", moduleDecl, isFrozen: false, requiresMemoryManagement: true);
        structDecl.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.CacheKey"),
            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            "$s10TestModule8CacheKeyVSQAAMc"));

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new NonFrozenStructHandler(new NullLogger<NonFrozenStructHandler>()));

        Assert.Contains("IEquatable<CacheKey>", csOutput);
        Assert.Contains("SwiftEquatable.Equals", csOutput);
    }

    [Fact]
    public void Emit_ClassHandler_Actor_SkipsUnownedExecutor()
    {
        var typeDatabase = CreateTypeDatabaseWithSwiftInt();
        var moduleDecl = CreateModuleDecl("TestModule");

        // Build a getter accessor for the "count" property so it gets fully emitted
        var getterMethod = new MethodDecl
        {
            Name = "count",
            MangledName = "$s10TestModule9DataStoreC5countSivg",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            IsAccessor = true,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, // set after classDecl created
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };

        var classDecl = new ClassDecl
        {
            Name = "DataStore",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.DataStore"),
            MangledName = "$s10TestModule9DataStoreCN",
            IsActor = true,
            Properties = new List<PropertyDecl>
            {
                new()
                {
                    Name = "unownedExecutor",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.UnownedSerialExecutor"),
                    IsStatic = false,
                    HasStorage = false,
                    Accessors = new List<AccessorDecl>(),
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new()
                {
                    Name = "count",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsStatic = false,
                    HasStorage = false,
                    Accessors = new List<AccessorDecl>
                    {
                        new GetAccessorDecl { Method = getterMethod }
                    },
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
        getterMethod.ParentDecl = classDecl;

        var (csOutput, _) = EmitType(classDecl, typeDatabase, new ClassHandler(new NullLogger<ClassHandler>()));

        // Actor type should still emit a class declaration
        Assert.Contains("public partial class DataStore", csOutput);
        // Non-runtime property "count" should be emitted (proves actor gate is selective)
        Assert.Contains("Count", csOutput);
        // unownedExecutor should be skipped (actor runtime property)
        Assert.DoesNotContain("UnownedExecutor", csOutput);
        Assert.DoesNotContain("unownedExecutor", csOutput);
    }

    // Swift lets a type declare `static let keySize` next to `let keySize`; C# has one name for
    // both, so exactly one of them can surface. The one that cannot be emitted at all must not
    // consume the name on its way out — otherwise BOTH are lost, and any interface requirement of
    // that name is left with no member to satisfy it (CS0535) even though a perfectly emittable
    // witness was declared. Declaration order is the tie-break only among siblings that CAN emit.
    [Fact]
    public void Emit_ClassHandler_UnemittableStaticPropertyFirst_StillEmitsInstanceSibling()
    {
        var typeDatabase = CreateTypeDatabaseWithSwiftInt();
        var moduleDecl = CreateModuleDecl("TestModule");
        var classDecl = new ClassDecl
        {
            Name = "Cipher",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Cipher"),
            MangledName = "$s10TestModule6CipherCN",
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
        // `TestModule.SecretBox` is deliberately absent from the type database, so this one and only
        // this one fails emission. It is declared FIRST, which is what used to decide the name.
        classDecl.Properties.Add(
            CreateGettableProperty("keySize", "TestModule.SecretBox", isStatic: true, classDecl, moduleDecl));
        classDecl.Properties.Add(
            CreateGettableProperty("keySize", "Swift.Int", isStatic: false, classDecl, moduleDecl));

        var (csOutput, _) = EmitType(classDecl, typeDatabase, new ClassHandler(new NullLogger<ClassHandler>()));

        var keySize = GetKeySizeDeclarationLine(csOutput);
        Assert.False(keySize.Length == 0, "the emittable instance sibling should have surfaced as a public KeySize member");
        Assert.DoesNotContain("static", keySize);
    }

    [Fact]
    public void Emit_FrozenStructHandler_UnemittableStaticPropertyFirst_StillEmitsInstanceSibling()
    {
        var typeDatabase = CreateTypeDatabaseWithSwiftInt();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Vault", moduleDecl, isFrozen: true, requiresMemoryManagement: false);
        structDecl.Properties.Add(
            CreateGettableProperty("keySize", "TestModule.SecretBox", isStatic: true, structDecl, moduleDecl));
        structDecl.Properties.Add(
            CreateGettableProperty("keySize", "Swift.Int", isStatic: false, structDecl, moduleDecl));

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new FrozenStructHandler(new NullLogger<FrozenStructHandler>()));

        var keySize = GetKeySizeDeclarationLine(csOutput);
        Assert.False(keySize.Length == 0, "the emittable instance sibling should have surfaced as a public KeySize member");
        Assert.DoesNotContain("static", keySize);
    }

    [Fact]
    public void Emit_NonFrozenStructHandler_UnemittableStaticPropertyFirst_StillEmitsInstanceSibling()
    {
        var typeDatabase = CreateTypeDatabaseWithSwiftInt();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Satchel", moduleDecl, isFrozen: false, requiresMemoryManagement: true);
        structDecl.Properties.Add(
            CreateGettableProperty("keySize", "TestModule.SecretBox", isStatic: true, structDecl, moduleDecl));
        structDecl.Properties.Add(
            CreateGettableProperty("keySize", "Swift.Int", isStatic: false, structDecl, moduleDecl));

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new NonFrozenStructHandler(new NullLogger<NonFrozenStructHandler>()));

        var keySize = GetKeySizeDeclarationLine(csOutput);
        Assert.False(keySize.Length == 0, "the emittable instance sibling should have surfaced as a public KeySize member");
        Assert.DoesNotContain("static", keySize);
    }

    // The same name loss reaches one layer deeper. A property can clear every gate the type handler
    // itself applies and still be refused inside PropertyHandler, which returns normally rather than
    // faulting. The name it claimed on the way in has to come back, or its emittable sibling is
    // dropped as a duplicate of a member that was never written.
    [Fact]
    public void Emit_ClassHandler_PropertyHandlerRefusedPropertyFirst_StillEmitsStaticSibling()
    {
        var typeDatabase = CreateTypeDatabaseWithSwiftInt();
        var moduleDecl = CreateModuleDecl("TestModule");
        var classDecl = new ClassDecl
        {
            Name = "Cipher",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Cipher"),
            MangledName = "$s10TestModule6CipherCN",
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
        classDecl.Properties.Add(
            CreateGettableProperty("keySize", CreateAsyncClosureTypeSpec(), isStatic: false, classDecl, moduleDecl));
        classDecl.Properties.Add(
            CreateGettableProperty("keySize", "Swift.Int", isStatic: true, classDecl, moduleDecl));

        var (csOutput, _) = EmitType(classDecl, typeDatabase, new ClassHandler(new NullLogger<ClassHandler>()));

        var keySize = GetKeySizeDeclarationLine(csOutput);
        Assert.False(keySize.Length == 0, "the emittable static sibling should have surfaced as a public KeySize member");
        Assert.Contains("static", keySize);
    }

    [Fact]
    public void Emit_FrozenStructHandler_PropertyHandlerRefusedPropertyFirst_StillEmitsStaticSibling()
    {
        var typeDatabase = CreateTypeDatabaseWithSwiftInt();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Vault", moduleDecl, isFrozen: true, requiresMemoryManagement: false);
        structDecl.Properties.Add(
            CreateGettableProperty("keySize", CreateAsyncClosureTypeSpec(), isStatic: false, structDecl, moduleDecl));
        structDecl.Properties.Add(
            CreateGettableProperty("keySize", "Swift.Int", isStatic: true, structDecl, moduleDecl));

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new FrozenStructHandler(new NullLogger<FrozenStructHandler>()));

        var keySize = GetKeySizeDeclarationLine(csOutput);
        Assert.False(keySize.Length == 0, "the emittable static sibling should have surfaced as a public KeySize member");
        Assert.Contains("static", keySize);
    }

    [Fact]
    public void Emit_NonFrozenStructHandler_PropertyHandlerRefusedPropertyFirst_StillEmitsStaticSibling()
    {
        var typeDatabase = CreateTypeDatabaseWithSwiftInt();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Satchel", moduleDecl, isFrozen: false, requiresMemoryManagement: true);
        structDecl.Properties.Add(
            CreateGettableProperty("keySize", CreateAsyncClosureTypeSpec(), isStatic: false, structDecl, moduleDecl));
        structDecl.Properties.Add(
            CreateGettableProperty("keySize", "Swift.Int", isStatic: true, structDecl, moduleDecl));

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new NonFrozenStructHandler(new NullLogger<NonFrozenStructHandler>()));

        var keySize = GetKeySizeDeclarationLine(csOutput);
        Assert.False(keySize.Length == 0, "the emittable static sibling should have surfaced as a public KeySize member");
        Assert.Contains("static", keySize);
    }

    // The other half of the contract: releasing a refused property's name must not turn the
    // static/instance collision into two same-named C# members (CS0102). A sibling that follows one
    // which actually emitted is still dropped.
    [Fact]
    public void Emit_ClassHandler_EmittedPropertyFirst_StillDropsOppositeStaticnessSibling()
    {
        var typeDatabase = CreateTypeDatabaseWithSwiftInt();
        var moduleDecl = CreateModuleDecl("TestModule");
        var classDecl = new ClassDecl
        {
            Name = "Cipher",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Cipher"),
            MangledName = "$s10TestModule6CipherCN",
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
        classDecl.Properties.Add(
            CreateGettableProperty("keySize", "Swift.Int", isStatic: false, classDecl, moduleDecl));
        classDecl.Properties.Add(
            CreateGettableProperty("keySize", "Swift.Int", isStatic: true, classDecl, moduleDecl));

        var (csOutput, _) = EmitType(classDecl, typeDatabase, new ClassHandler(new NullLogger<ClassHandler>()));

        var keySize = Assert.Single(GetKeySizeDeclarationLines(csOutput));
        Assert.DoesNotContain("static", keySize);
    }

    // An isolated instance property binds as the method GetKeySizeAsync, not as a property, so it
    // claims no property name: a plain static namesake binds beside it as the property KeySize.
    [Theory]
    [InlineData("class")]
    [InlineData("frozen")]
    [InlineData("nonfrozen")]
    public void Emit_AsyncGetterInstanceProperty_LeavesThePropertyNameToItsStaticNamesake(string shape)
    {
        var typeDatabase = CreateTypeDatabaseWithSwiftInt();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = CreateModuleDecl("TestModule");
        TypeDecl typeDecl;
        ITypeHandler handler;
        switch (shape)
        {
            case "class":
                typeDecl = new ClassDecl
                {
                    Name = "Cipher",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Cipher"),
                    MangledName = "$s10TestModule6CipherCN",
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
                handler = new ClassHandler(new NullLogger<ClassHandler>());
                break;
            case "frozen":
                typeDecl = CreateStructDecl("Vault", moduleDecl, isFrozen: true, requiresMemoryManagement: false);
                handler = new FrozenStructHandler(new NullLogger<FrozenStructHandler>());
                break;
            default:
                typeDecl = CreateStructDecl("Satchel", moduleDecl, isFrozen: false, requiresMemoryManagement: true);
                handler = new NonFrozenStructHandler(new NullLogger<NonFrozenStructHandler>());
                break;
        }
        var isolated = CreateGettableProperty("keySize", "Swift.Int", isStatic: false, typeDecl, moduleDecl);
        var isolatedGetter = isolated.Accessors.OfType<GetAccessorDecl>().Single().Method;
        isolatedGetter.IsAsync = true;
        isolatedGetter.IsAsyncByIsolation = true;
        isolatedGetter.IsActorIsolated = true;
        typeDecl.Properties.Add(isolated);
        typeDecl.Properties.Add(CreateGettableProperty("keySize", "Swift.Int", isStatic: true, typeDecl, moduleDecl));

        var (csOutput, _) = EmitType(typeDecl, typeDatabase, handler);

        Assert.Contains(" GetKeySizeAsync(", csOutput);
        var keySize = Assert.Single(GetKeySizeDeclarationLines(csOutput));
        Assert.Contains("static", keySize);
    }

    // An actor's stream property binds as an IAsyncEnumerable property although its isolated getter
    // is async, so it claims the property name its static namesake would also take (CS0102 otherwise).
    [Theory]
    [InlineData("_Concurrency.AsyncStream", "KeySize")]
    [InlineData("Swift.Int", "GetKeySizeAsync()")]
    public void PropertyNameClaim_FollowsTheShapeTheAsyncPropertyBindsAs(string swiftType, string expectedClaim)
    {
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Vault", moduleDecl, isFrozen: true, requiresMemoryManagement: false);
        var spec = swiftType == "_Concurrency.AsyncStream"
            ? new NamedTypeSpec(swiftType, new NamedTypeSpec("Swift.Int32"))
            : new NamedTypeSpec(swiftType);
        var property = CreateGettableProperty("keySize", spec, isStatic: false, structDecl, moduleDecl);
        property.Accessors.OfType<GetAccessorDecl>().Single().Method.IsAsync = true;

        Assert.Equal(expectedClaim, PropertyHandler.PropertyNameClaim(property, "KeySize"));
    }

    /// <summary>
    /// The emitted member declaration line for <c>KeySize</c> — the public property, not the
    /// P/Invoke or the `// Unsupported:` tombstone, so a test can ask whether the member that
    /// surfaced is the instance one.
    /// </summary>
    private static string GetKeySizeDeclarationLine(string csOutput)
    {
        foreach (var line in GetKeySizeDeclarationLines(csOutput))
            return line;
        return string.Empty;
    }

    /// <summary>
    /// Every emitted <c>KeySize</c> property declaration, so a test can assert that exactly one of a
    /// static/instance pair surfaced rather than just that some member did. The name has to end the
    /// line: the property's own accessor method (<c>public nint KeySize()</c>) is emitted alongside
    /// it and would otherwise read as a second declaration of the same member.
    /// </summary>
    private static List<string> GetKeySizeDeclarationLines(string csOutput)
    {
        var declarations = new List<string>();
        foreach (var line in csOutput.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("public") && trimmed.EndsWith(" KeySize"))
                declarations.Add(trimmed);
        }
        return declarations;
    }

    [Fact]
    public void Emit_FrozenStructHandler_StoredValueTypeProperty_EmitsTypedField()
    {
        var typeDatabase = CreateTypeDatabaseWithSwiftInt();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Counter", moduleDecl, isFrozen: true, requiresMemoryManagement: false);
        structDecl.Properties.Add(new PropertyDecl
        {
            Name = "count",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = false,
            HasStorage = true,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = structDecl,
            ModuleDecl = moduleDecl
        });

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new FrozenStructHandler(new NullLogger<FrozenStructHandler>()));

        Assert.Contains("private nint count_", csOutput);
    }

    [Fact]
    public void Emit_FrozenStructHandler_StoredRefTypeProperty_EmitsCorrectSizedFields()
    {
        var typeDatabase = CreateTypeDatabaseWithSwiftString();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Person", moduleDecl, isFrozen: true, requiresMemoryManagement: true);
        structDecl.Properties.Add(new PropertyDecl
        {
            Name = "name",
            SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
            IsStatic = false,
            HasStorage = true,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = structDecl,
            ModuleDecl = moduleDecl
        });

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new FrozenStructHandler(new NullLogger<FrozenStructHandler>()));

        // Swift.String is 16 bytes (2 words) — should emit two IntPtr fields
        Assert.Contains("private IntPtr name_0_", csOutput);
        Assert.Contains("private IntPtr name_1_", csOutput);
    }

    [Fact]
    public void Emit_FrozenStructHandler_StoredRefTypeWithoutInlineSize_EmitsSingleIntPtr()
    {
        // When InlineSize is not set (unknown size), falls back to single IntPtr
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.SomeRefType"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SomeRefType"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.SomeRefType"),
                MetadataAccessor = "$sSomeRefTypeMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct
                // No InlineSize — unknown size, should fall back to IntPtr
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Container", moduleDecl, isFrozen: true, requiresMemoryManagement: true);
        structDecl.Properties.Add(new PropertyDecl
        {
            Name = "data",
            SwiftTypeSpec = new NamedTypeSpec("Swift.SomeRefType"),
            IsStatic = false,
            HasStorage = true,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = structDecl,
            ModuleDecl = moduleDecl
        });

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new FrozenStructHandler(new NullLogger<FrozenStructHandler>()));

        // Without InlineSize, should emit single IntPtr (backward compatible)
        Assert.Contains("private IntPtr data_", csOutput);
        Assert.DoesNotContain("data_0_", csOutput);
    }

    [Fact]
    public void Emit_FrozenStructHandler_OptionalStringField_EmitsTwoIntPtrFields()
    {
        // Optional<String> should be 16 bytes (String has extra inhabitants via RequiresMemoryManagement).
        // Previously, the generic Swift.Optional TypeRecord had no InlineSize, causing fallback to 8 bytes.
        var typeDatabase = CreateTypeDatabaseWithOptionalAndString();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Config", moduleDecl, isFrozen: true, requiresMemoryManagement: true);
        structDecl.Properties.Add(new PropertyDecl
        {
            Name = "label",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.String")),
            IsStatic = false,
            HasStorage = true,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = structDecl,
            ModuleDecl = moduleDecl
        });

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new FrozenStructHandler(new NullLogger<FrozenStructHandler>()));

        // Optional<String> is 16 bytes (2 words) — should emit two IntPtr fields
        Assert.Contains("private IntPtr label_0_", csOutput);
        Assert.Contains("private IntPtr label_1_", csOutput);
    }

    [Fact]
    public void Emit_FrozenStructHandler_OptionalInt32Field_EmitsSingleIntPtrField()
    {
        // Optional<Int32> should be 5 bytes (Int32 has no extra inhabitants → size + 1).
        // 5 bytes rounds up to 1 IntPtr (8 bytes).
        var typeDatabase = CreateTypeDatabaseWithOptionalAndInt32();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Settings", moduleDecl, isFrozen: true, requiresMemoryManagement: true);
        structDecl.Properties.Add(new PropertyDecl
        {
            Name = "count",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.Int32")),
            IsStatic = false,
            HasStorage = true,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = structDecl,
            ModuleDecl = moduleDecl
        });

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new FrozenStructHandler(new NullLogger<FrozenStructHandler>()));

        // Optional<Int32> is 5 bytes — rounds to 1 IntPtr field
        Assert.Contains("private IntPtr count_", csOutput);
        Assert.DoesNotContain("count_0_", csOutput);
    }

    [Fact]
    public void Emit_FrozenStructHandler_OptionalStringField_WithoutRequiresMemoryManagement_StillEmitsTwoIntPtrFields()
    {
        // Regression: Swift.Optional can be registered as a frozen enum WITHOUT RequiresMemoryManagement
        // (see ConstructorHandlerOutputTests fixture). The Optional<T> sizing must work regardless of
        // the Optional TypeRecord's flags — the check must happen before the RequiresMemoryManagement gate.
        var typeDatabase = new TypeDatabase();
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
            SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct,
                InlineSize = 16
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftOptional"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
                MetadataAccessor = "$sSqMa",
                Flags = TypeRecordFlags.Frozen, // NO RequiresMemoryManagement — matches ConstructorHandlerOutputTests
                Kind = TypeRecordKind.Enum
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("Config", moduleDecl, isFrozen: true, requiresMemoryManagement: true);
        structDecl.Properties.Add(new PropertyDecl
        {
            Name = "label",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.String")),
            IsStatic = false,
            HasStorage = true,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = structDecl,
            ModuleDecl = moduleDecl
        });

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new FrozenStructHandler(new NullLogger<FrozenStructHandler>()));

        // Must still emit two IntPtr fields even without RequiresMemoryManagement on Optional
        Assert.Contains("private IntPtr label_0_", csOutput);
        Assert.Contains("private IntPtr label_1_", csOutput);
    }

    [Fact]
    public void Emit_FrozenStructHandler_MixedOptionalFields_EmitsCorrectLayout()
    {
        // Regression test matching OptionalConfig: Optional<String> + Optional<Int32> + String
        var typeDatabase = CreateTypeDatabaseWithOptionalStringAndInt32();
        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = CreateStructDecl("OptConfig", moduleDecl, isFrozen: true, requiresMemoryManagement: true);
        structDecl.Properties.Add(new PropertyDecl
        {
            Name = "label",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.String")),
            IsStatic = false,
            HasStorage = true,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = structDecl,
            ModuleDecl = moduleDecl
        });
        structDecl.Properties.Add(new PropertyDecl
        {
            Name = "count",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.Int32")),
            IsStatic = false,
            HasStorage = true,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = structDecl,
            ModuleDecl = moduleDecl
        });
        structDecl.Properties.Add(new PropertyDecl
        {
            Name = "fallbackLabel",
            SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
            IsStatic = false,
            HasStorage = true,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = structDecl,
            ModuleDecl = moduleDecl
        });

        var (csOutput, _) = EmitType(structDecl, typeDatabase, new FrozenStructHandler(new NullLogger<FrozenStructHandler>()));

        // label: Optional<String> = 16 bytes → 2 IntPtr fields
        Assert.Contains("private IntPtr label_0_", csOutput);
        Assert.Contains("private IntPtr label_1_", csOutput);
        // count: Optional<Int32> = 5 bytes → 1 IntPtr field
        Assert.Contains("private IntPtr count_", csOutput);
        Assert.DoesNotContain("count_0_", csOutput);
        // fallbackLabel: String = 16 bytes → 2 IntPtr fields
        Assert.Contains("private IntPtr fallbackLabel_0_", csOutput);
        Assert.Contains("private IntPtr fallbackLabel_1_", csOutput);
    }

    private static TypeDatabase CreateTypeDatabaseWithOptionalAndString()
    {
        var typeDatabase = new TypeDatabase();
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
            SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct,
                InlineSize = 16
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftOptional"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
                MetadataAccessor = "$sSqMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct
                // No InlineSize — generic type, size varies by T
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabaseWithOptionalAndInt32()
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Int32"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
                MetadataAccessor = "$ss5Int32VMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
                InlineSize = 4
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftOptional"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
                MetadataAccessor = "$sSqMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabaseWithOptionalStringAndInt32()
    {
        var typeDatabase = new TypeDatabase();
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
            SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct,
                InlineSize = 16
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Int32"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
                MetadataAccessor = "$ss5Int32VMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
                InlineSize = 4
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftOptional"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
                MetadataAccessor = "$sSqMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabase()
    {
        return new TypeDatabase();
    }

    private static TypeDatabase CreateTypeDatabaseWithSwiftInt()
    {
        var typeDatabase = new TypeDatabase();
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
        typeDatabase.AddModuleDatabase(swiftModule);
        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabaseWithSwiftString()
    {
        var typeDatabase = new TypeDatabase();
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
            SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct,
                InlineSize = 16
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        return typeDatabase;
    }

    private static ModuleDecl CreateModuleDecl(string name)
    {
        return new ModuleDecl
        {
            Name = name,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    private static StructDecl CreateStructDecl(string name, ModuleDecl moduleDecl, bool isFrozen, bool requiresMemoryManagement)
    {
        var structDecl = new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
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
            IsFrozen = isFrozen,
            MetadataAccessor = $"$s10TestModule{name.Length}{name}VMa"
        };
        moduleDecl.Types.Add(structDecl);

        return structDecl;
    }

    /// <summary>
    /// A read-only property with a real getter accessor, so the only thing that can make it
    /// unemittable is its declared type.
    /// </summary>
    private static PropertyDecl CreateGettableProperty(
        string name, string swiftTypeName, bool isStatic, TypeDecl parent, ModuleDecl moduleDecl)
        => CreateGettableProperty(name, new NamedTypeSpec(swiftTypeName), isStatic, parent, moduleDecl);

    /// <summary>
    /// A read-only property carrying an arbitrary declared type, so a test can hand a handler a
    /// shape that only the property handler's own gates reject.
    /// </summary>
    private static PropertyDecl CreateGettableProperty(
        string name, TypeSpec swiftTypeSpec, bool isStatic, TypeDecl parent, ModuleDecl moduleDecl)
    {
        var getter = new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{parent.Name.Length}{parent.Name}C{name.Length}{name}{(isStatic ? "Z" : "")}vg",
            MethodType = isStatic ? MethodType.Static : MethodType.Instance,
            IsConstructor = false,
            IsAccessor = true,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = swiftTypeSpec,
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };

        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = swiftTypeSpec,
            IsStatic = isStatic,
            HasStorage = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getter } },
            ParentDecl = parent,
            ModuleDecl = moduleDecl
        };
    }

    /// <summary>
    /// <c>() async -&gt; Int</c>. The type-level property gates admit this shape — the closure bridge
    /// supports it where a closure is passed in — but a property cannot store it, because Swift has
    /// no way to build an async closure value from a C# function pointer through a sync accessor.
    /// So it reaches the property handler and is refused there, which is the case under test.
    /// </summary>
    private static ClosureTypeSpec CreateAsyncClosureTypeSpec()
        => new ClosureTypeSpec(null, new NamedTypeSpec("Swift.Int")) { IsAsync = true };

    private static (string csOutput, string swiftOutput) EmitType(TypeDecl typeDecl, TypeDatabase typeDatabase, ITypeHandler handler)
    {
        // Re-register module records per test to keep helpers simple and isolated.
        if (typeDecl is StructDecl structDecl)
        {
            var module = new ModuleTypeDatabase(typeDecl.ModuleDecl!.Name, "/tmp/TestModule.dylib");
            module.RegisterType(
                structDecl.SwiftTypeName,
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", structDecl.Name),
                    SwiftTypeName = structDecl.SwiftTypeName,
                    MetadataAccessor = structDecl.MetadataAccessor,
                    Flags = (structDecl.IsFrozen ? TypeRecordFlags.Frozen : TypeRecordFlags.None) |
                            (structDecl.Name == "Blob" || structDecl.Name == "CacheKey" ? TypeRecordFlags.RequiresMemoryManagement : TypeRecordFlags.None),
                    Kind = TypeRecordKind.Struct
                });
            RegisterConformanceProtocols(module, structDecl.Conformances);
            typeDatabase.AddModuleDatabase(module);
        }
        else if (typeDecl is ClassDecl classDecl)
        {
            var module = new ModuleTypeDatabase(typeDecl.ModuleDecl!.Name, "/tmp/TestModule.dylib");
            module.RegisterType(
                classDecl.SwiftTypeName,
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", classDecl.Name),
                    SwiftTypeName = classDecl.SwiftTypeName,
                    MetadataAccessor = classDecl.MangledName + "Ma",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Class
                });
            RegisterConformanceProtocols(module, classDecl.Conformances);
            typeDatabase.AddModuleDatabase(module);
        }

        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(swiftOutput);

        var env = handler.Marshal(typeDecl, typeDatabase);
        var conductor = new Conductor(new NullLoggerFactory());
        handler.Emit(csWriter, swiftWriter, env, conductor, TypeHandlerContext.Empty);

        return (csOutput.ToString(), swiftOutput.ToString());
    }

    private static void RegisterConformanceProtocols(ModuleTypeDatabase module, IEnumerable<TypeConformance> conformances)
    {
        var registered = new HashSet<string>();
        foreach (var conformance in conformances.Where(c => c.Protocol.Module == module.Name))
        {
            if (!registered.Add(conformance.Protocol.ModuleQualifiedName))
                continue;

            module.RegisterType(
                conformance.Protocol,
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName(module.Name, $"I{conformance.Protocol.Name}"),
                    SwiftTypeName = conformance.Protocol,
                    MetadataAccessor = string.Empty,
                    Flags = TypeRecordFlags.None,
                    Kind = TypeRecordKind.Protocol
                });
        }
    }
}
