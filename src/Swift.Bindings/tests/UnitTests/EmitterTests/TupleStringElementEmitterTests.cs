// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

public class TupleMarshallingEmitterTests
{
    [Fact]
    public void TupleParam_ClassAndPrimitive_WritesHandleAndKeepsAlive()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var parentDecl = CreateClassDecl("Holder", moduleDecl);

        // static func use(_ pair: (Widget, Int)) -> Int  — tuple param forces a @_cdecl wrapper.
        var tupleParam = new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("TestModule.Widget"),
            new NamedTypeSpec("Swift.Int")
        });
        var method = CreateMethodWithTupleParam("use", parentDecl, moduleDecl, tupleParam, "pair");

        var (csOutput, _) = EmitMethod(method, typeDatabase);

        // The buffer is built from runtime tuple metadata and each element written at its offset.
        Assert.Contains("GetTupleTypeMetadataFromElements", csOutput);
        Assert.Contains("GetElementOffset(0)", csOutput);
        // The class element (Item1) is written as its borrowed object handle, NOT by value.
        Assert.Contains(".Item1.Payload.DangerousGetHandle()", csOutput);
        // The primitive element (Item2) is written by value.
        Assert.Contains("pair.Item2", csOutput);
        // The owning ValueTuple is pinned past the native call to prevent a mid-call finalize → UAF.
        Assert.Contains("global::System.GC.KeepAlive(pair);", csOutput);
        // The P/Invoke receives the buffer as a single IntPtr, not a by-value ValueTuple.
        Assert.Contains("pairPtr", csOutput);
    }

    [Fact]
    public void TupleParam_StringAndPrimitive_WritesBorrowedValueAndKeepsAlive()
    {
        // A Swift.String element occupies a 16-byte value slot written as a borrowed bit-copy of the
        // element's existing SwiftString storage (Unsafe.Read<SwiftString.Buffer> through the payload
        // handle) — NOT a fresh mint and NOT the @_cdecl utf8 ptr+len fast path. The owning ValueTuple
        // is pinned past the call (same source keep-alive as the class slot).
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var parentDecl = CreateClassDecl("Holder", moduleDecl);

        var tupleParam = new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.String"),
            new NamedTypeSpec("Swift.Int")
        });
        var method = CreateMethodWithTupleParam("use", parentDecl, moduleDecl, tupleParam, "pair");

        var (csOutput, _) = EmitMethod(method, typeDatabase);

        Assert.Contains("GetTupleTypeMetadataFromElements", csOutput);
        // The String slot is sized by the SwiftString runtime metadata, not a Swift class metadata.
        Assert.Contains("GetTypeMetadataOrThrow<global::Swift.SwiftString>()", csOutput);
        // Item1 is written as a borrowed 16-byte value read through the SwiftString payload handle.
        Assert.Contains("Unsafe.Read<global::Swift.SwiftString.Buffer>", csOutput);
        Assert.Contains(".Item1.Payload.DangerousGetHandle()", csOutput);
        // No fresh SwiftString materialization and no Dispose — it is a borrow, not a mint.
        Assert.DoesNotContain("new Swift.SwiftString", csOutput);
        // The owning ValueTuple is pinned past the native call.
        Assert.Contains("global::System.GC.KeepAlive(pair);", csOutput);
        Assert.Contains("pairPtr", csOutput);
    }

    [Fact]
    public void TupleParam_AllPrimitives_NoKeepAlive()
    {
        // Control: the original all-primitive buffer path is unchanged — every element is written by
        // value and there is NO keep-alive (no borrowed handle to protect).
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var parentDecl = CreateClassDecl("Holder", moduleDecl);

        var tupleParam = new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.Int"),
            new NamedTypeSpec("Swift.Bool")
        });
        var method = CreateMethodWithTupleParam("use", parentDecl, moduleDecl, tupleParam, "pair");

        var (csOutput, _) = EmitMethod(method, typeDatabase);

        Assert.Contains("GetTupleTypeMetadataFromElements", csOutput);
        Assert.Contains("pair.Item1", csOutput);
        Assert.DoesNotContain("DangerousGetHandle", csOutput);
        Assert.DoesNotContain("GC.KeepAlive(pair)", csOutput);
    }

    /// <summary>
    /// The wrapper writes the whole tuple into the buffer, so a bare Any element's slot holds its
    /// 32-byte container at +1 and the buffer is then freed raw. The slot is read by address and the
    /// container consumed: reading its first word as a pointer treats the payload as an address, and
    /// a borrowing unbox leaves the payload's reference behind.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OwnedInlineSlot_BareAny_UnboxesTheSlotAndDestroysIt(bool asProtocolList)
    {
        var emitter = CreateWrapperEmitter();
        TypeSpec any = asProtocolList ? new ProtocolListTypeSpec() : new NamedTypeSpec("Swift.Any");

        Assert.True(emitter.IsTupleElementInlineValue(any));
        var code = emitter.GetTupleElementMarshalCode(any, "_raw0", "_te0", "object", ownedInlineSlot: true);

        Assert.NotNull(code);
        Assert.Contains("ExistentialContainer0.UnboxOwned(*(global::Swift.Runtime.ExistentialContainer0*)_raw0)", code!);
        Assert.DoesNotContain("MarshalFromSwift", code);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static (string csOutput, string swiftOutput) EmitMethod(MethodDecl methodDecl, TypeDatabase typeDatabase)
    {
        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(swiftOutput);

        var handler = new MethodHandler(new NullLogger<MethodHandler>());
        var env = new MethodEnvironment(methodDecl, typeDatabase);
        var conductor = new Conductor(new NullLoggerFactory());
        handler.Emit(csWriter, swiftWriter, env, conductor, TypeHandlerContext.Empty);

        return (csOutput.ToString(), swiftOutput.ToString());
    }

    private static MethodDecl CreateMethodWithTupleParam(
        string name, TypeDecl parentDecl, ModuleDecl moduleDecl, TupleTypeSpec tupleParam, string paramName)
    {
        var method = new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule6HolderC3use4pairSi_tFZ",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                // index 0 — return slot (Swift.Int)
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                // index 1 — the tuple parameter
                new ArgumentDecl
                {
                    SwiftTypeSpec = tupleParam,
                    Name = paramName,
                    PrivateName = paramName,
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
            IsSynthesizedAccessor = false
        };
        // Pin the @_cdecl method-wrapper strategy up front. The minimal MethodEnvironment+Emit harness
        // does not reproduce the full pipeline's wrapper-strategy decision for a tuple PARAMETER (it
        // would otherwise emit an unsupported stub), but a tuple param ALWAYS forces a @_cdecl wrapper
        // in the real pipeline (WrapperValidation.IsParamTypeCdeclRequired). Pre-setting the flags makes
        // Emit keep this strategy (its primary/thunk paths are guarded on !UsesCdeclMethodWrapper), so
        // the wrapper-buffer marshalling under test actually runs.
        method.WrapperStrategy = WrapperStrategy.CdeclMethod;
        method.UsesCdeclMethodWrapper = true;
        method.UsesWrapperLibrary = true;
        if (parentDecl is ClassDecl cd)
            cd.Methods.Add(method);
        return method;
    }

    private static ModuleDecl CreateModuleDecl(string name) => new ModuleDecl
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

    private static ClassDecl CreateClassDecl(string name, ModuleDecl moduleDecl)
    {
        var classDecl = new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
            MangledName = $"$s{moduleDecl.Name.Length}{moduleDecl.Name}{name.Length}{name}CN",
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
        moduleDecl.Types.Add(classDecl);
        return classDecl;
    }

    private static TypeDatabase CreateTypeDatabase()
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
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Widget"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Widget"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Widget"),
                MetadataAccessor = "$s10TestModule6WidgetCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Holder"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Holder"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Holder"),
                MetadataAccessor = "$s10TestModule6HolderCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        typeDatabase.AddModuleDatabase(module);

        return typeDatabase;
    }

    [Fact]
    public void WrapperSignature_TupleParamWithFoundationData_EmitsSupplementTypeAndRecords()
    {
        var signatureHandler = CreateSignatureHandler(
            new TupleTypeSpec(new TypeSpec[]
            {
                new NamedTypeSpec("Foundation.Data"),
                new NamedTypeSpec("Swift.Int")
            }));

        AppleSupplementReferences.Reset();
        try
        {
            var wrapperParams = signatureHandler.GetWrapperSignature().ParametersString();
            var pinvokeParams = signatureHandler.GetPInvokeSignature().ParametersString();

            // The tuple arms did surface the supplement type — this is what makes the
            // recorded reference load-bearing.
            Assert.Contains("Swift.Foundation.Data", wrapperParams);
            Assert.Contains("Swift.Foundation.Data", pinvokeParams);
            // The supplement dependency must be recorded so the consumer csproj
            // references SwiftBindings.Apple.
            Assert.Contains("Foundation.Data", AppleSupplementReferences.Current);
        }
        finally
        {
            // The collector is [ThreadStatic]; leave the xunit worker thread clean so a
            // later test on the same thread doesn't observe this test's recorded state.
            AppleSupplementReferences.Reset();
        }
    }

    [Fact]
    public void WrapperSignature_TupleParamWithoutSupplementTypes_RecordsNothing()
    {
        // Guard against over-recording: a tuple of non-supplement elements must not pull
        // in the SwiftBindings.Apple PackageReference.
        var signatureHandler = CreateSignatureHandler(
            new TupleTypeSpec(new TypeSpec[]
            {
                new NamedTypeSpec("Swift.Int"),
                new NamedTypeSpec("Swift.Int")
            }));

        AppleSupplementReferences.Reset();
        try
        {
            signatureHandler.GetWrapperSignature();
            signatureHandler.GetPInvokeSignature();

            Assert.Empty(AppleSupplementReferences.Current);
        }
        finally
        {
            AppleSupplementReferences.Reset();
        }
    }

    /// <summary>
    /// Builds a <see cref="SignatureHandler"/> over a void free function taking a single
    /// tuple parameter of the given spec — the exact shape whose signature construction
    /// runs the tuple-parameter fallback arms in MethodSignature and PInvokeEmitter.
    /// </summary>
    private static SignatureHandler CreateSignatureHandler(TupleTypeSpec tupleParam)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = "TestModule",
            Dependencies = new List<string>(),
            Types = new List<TypeDecl>(),
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var csSignature = new List<ArgumentDecl>
        {
            // Return type: void
            new ArgumentDecl
            {
                SwiftTypeSpec = TupleTypeSpec.Empty,
                Name = string.Empty,
                PrivateName = string.Empty,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = moduleDecl,
                ModuleDecl = moduleDecl
            },
            new ArgumentDecl
            {
                SwiftTypeSpec = tupleParam,
                Name = "payload",
                PrivateName = "payload",
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = moduleDecl,
                ModuleDecl = moduleDecl
            }
        };

        var methodDecl = new MethodDecl
        {
            Name = "send",
            MangledName = "$s10TestModule4sendyyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };

        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase("TestModule", "/fake/path");
        typeDatabase.AddModuleDatabase(module);

        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        var intTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int");
        swiftModule.RegisterType(intTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Int64"),
            SwiftTypeName = intTypeName,
            MetadataAccessor = "$sSiMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct
        });
        typeDatabase.AddModuleDatabase(swiftModule);

        // Foundation.Data as the shipped FoundationDatabase.xml registers it: a frozen
        // struct whose managed projection is Swift.Foundation.Data (the Apple supplement).
        var foundationModule = new ModuleTypeDatabase(
            "Foundation", "/System/Library/Frameworks/Foundation.framework/Foundation");
        var dataTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.Data");
        foundationModule.RegisterType(dataTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift.Foundation", "Data"),
            SwiftTypeName = dataTypeName,
            MetadataAccessor = "$s10Foundation4DataVMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct
        });
        typeDatabase.AddModuleDatabase(foundationModule);

        var handler = new MethodHandler(new NullLogger<MethodHandler>());
        var env = (MethodEnvironment)handler.Marshal(methodDecl, typeDatabase);
        return new SignatureHandler(env);
    }

    [Fact]
    public void TupleElementMarshal_FoundationDate_ProjectsToDateTimeOffsetUsingSwiftEpoch()
    {
        var emitter = CreateWrapperEmitter();
        var date = new NamedTypeSpec("Foundation.Date");

        Assert.NotEqual("System.DateTimeOffset",
            emitter.GetCSharpTypeForTupleElement(date, applyIdiomaticConversion: false));

        var managedType = emitter.GetCSharpTypeForTupleElement(date);
        Assert.Equal("System.DateTimeOffset", managedType);
        var code = emitter.GetTupleElementMarshalCode(date, "item0", "elem0", managedType);

        Assert.NotNull(code);
        // Reads the raw 2001-epoch Double and applies the same epoch offset as the scalar path.
        Assert.Contains("SwiftMarshal.MarshalFromSwift<double>(item0)", code);
        Assert.Contains(DateProjection.SwiftEpoch, code);
        Assert.Contains(".AddSeconds(", code);
        // Must NOT surface the bare double — that was the divergence.
        Assert.DoesNotContain("MarshalFromSwift<System.DateTimeOffset>", code);
    }

    private static NamedTypeSpec Existential(string protocol) => new(protocol) { IsAny = true };

    /// <summary>
    /// A tuple element is laid out by its existential kind: <c>Any</c> and <c>any P</c> are opaque
    /// containers (the second with a witness table, which sizes its metadata), and the rest have
    /// layouts no tuple read models, so a member returning one is refused.
    /// </summary>
    [Fact]
    public void ClassifyTupleExistentialElement_ByLayout()
    {
        CreateWrapperEmitter(out var env);

        Assert.Equal(WrapperEmitter.TupleExistentialLayout.Opaque,
            WrapperEmitter.ClassifyTupleExistentialElement(new ProtocolListTypeSpec(), env.ExistentialHandler, env.TypeDatabase, out var anyTables));
        Assert.Equal(0, anyTables);
        Assert.Equal(WrapperEmitter.TupleExistentialLayout.Opaque,
            WrapperEmitter.ClassifyTupleExistentialElement(Existential("TestModule.Tagged"), env.ExistentialHandler, env.TypeDatabase, out var taggedTables));
        Assert.Equal(1, taggedTables);
        Assert.Equal(WrapperEmitter.TupleExistentialLayout.Unsupported,
            WrapperEmitter.ClassifyTupleExistentialElement(Existential("TestModule.ClassTagged"), env.ExistentialHandler, env.TypeDatabase, out _));
        Assert.Equal(WrapperEmitter.TupleExistentialLayout.Unsupported,
            WrapperEmitter.ClassifyTupleExistentialElement(Existential("Swift.Error"), env.ExistentialHandler, env.TypeDatabase, out _));
        Assert.Equal(WrapperEmitter.TupleExistentialLayout.NotExistential,
            WrapperEmitter.ClassifyTupleExistentialElement(new NamedTypeSpec("Swift.Int"), env.ExistentialHandler, env.TypeDatabase, out _));

        var tuple = new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int"), Existential("TestModule.ClassTagged") });
        Assert.NotNull(WrapperEmitter.FindUnreadableTupleExistentialElement(tuple, env.ExistentialHandler, env.TypeDatabase));
        var readable = new TupleTypeSpec(new List<TypeSpec> { new ProtocolListTypeSpec(), Existential("TestModule.Tagged") });
        Assert.Null(WrapperEmitter.FindUnreadableTupleExistentialElement(readable, env.ExistentialHandler, env.TypeDatabase));
    }

    /// <summary>
    /// The @_cdecl wrapper stores an <c>any P</c> element as its whole container at +1. It is read
    /// by the slot's address into the container type and adopted by an owning carrier, never read
    /// as a pointer through the <c>AnyType</c> placeholder.
    /// </summary>
    [Fact]
    public void OwnedInlineSlot_OpaqueExistential_MovesTheContainerIntoAnOwningCarrier()
    {
        var emitter = CreateWrapperEmitter();
        var tagged = Existential("TestModule.Tagged");

        Assert.True(emitter.IsTupleElementInlineValue(tagged));
        var code = emitter.GetTupleElementMarshalCode(tagged, "_raw0", "_te0", "TestModule.ITagged", ownedInlineSlot: true);

        Assert.NotNull(code);
        Assert.Contains("MarshalFromSwift<Swift.Runtime.ExistentialContainer1>(_raw0)", code!);
        Assert.Contains("ownsContainer: true", code);
        Assert.DoesNotContain("AnyType", code);
        Assert.DoesNotContain("CopyWireBufferRetains", code);
    }

    /// <summary>
    /// The async bridge passes an <c>any P</c> element as a copy it destroys after the callback, so
    /// the carrier takes a container of its own through the existential's value witness.
    /// </summary>
    [Fact]
    public void BorrowedSlot_OpaqueExistential_CopiesTheContainer()
    {
        var emitter = CreateWrapperEmitter();
        var tagged = Existential("TestModule.Tagged");

        var code = emitter.GetTupleElementMarshalCode(tagged, "rawItem0", "item0", "TestModule.ITagged", borrowedSlot: true);

        Assert.NotNull(code);
        Assert.Contains("CopyWireBufferRetains((IntPtr)(&_ecitem0), rawItem0, TypeMetadata.GetExistentialTypeMetadata(1))", code!);
        Assert.Contains("ownsContainer: true", code);
        Assert.DoesNotContain("MarshalFromSwift<", code);
    }

    /// <summary>
    /// A borrowed <c>Any</c> is unboxed into a value of C#'s own and the container left to Swift:
    /// destroying it as well would release Swift's reference twice.
    /// </summary>
    [Fact]
    public void BorrowedSlot_BareAny_UnboxesWithoutDestroying()
    {
        var emitter = CreateWrapperEmitter();

        var code = emitter.GetTupleElementMarshalCode(new ProtocolListTypeSpec(), "rawItem0", "item0", "object", borrowedSlot: true);

        Assert.NotNull(code);
        Assert.Contains("ExistentialContainer0.Unbox(*(global::Swift.Runtime.ExistentialContainer0*)rawItem0)", code!);
        Assert.DoesNotContain("UnboxOwned", code);
    }

    /// <summary>
    /// A non-frozen struct's carrier adopts the storage it is given. The async bridge deallocates
    /// its copy once the callback returns, so the element is copied out of it instead.
    /// </summary>
    [Fact]
    public void BorrowedSlot_NonFrozenStruct_CopiesOutOfTheSlot()
    {
        var emitter = CreateWrapperEmitter();
        var label = new NamedTypeSpec("TestModule.Label");

        Assert.True(emitter.IsAsyncTupleElementHeapCopied(label));
        var code = emitter.GetTupleElementMarshalCode(label, "rawItem0", "item0", "TestModule.Label", borrowedSlot: true);

        Assert.NotNull(code);
        Assert.Contains("MarshalBorrowedValueFromSlot<TestModule.Label>((void*)rawItem0", code!);
        Assert.DoesNotContain("MarshalFromSwift<TestModule.Label>(rawItem0)", code);
    }

    /// <summary>
    /// The async bridge heap-copies a String and deinitializes the copy after the callback, so the
    /// read copies the string out. A moving read would hand the copy's storage reference to a
    /// <c>SwiftString</c> that releases it a second time.
    /// </summary>
    [Fact]
    public void BorrowedSlot_String_CopiesOutOfTheSlot()
    {
        var emitter = CreateWrapperEmitter();
        var str = new NamedTypeSpec("Swift.String");

        Assert.True(emitter.IsAsyncTupleElementHeapCopied(str));
        var code = emitter.GetTupleElementMarshalCode(str, "rawItem0", "item0", "string", borrowedSlot: true);

        Assert.NotNull(code);
        Assert.Contains("MarshalBorrowedValueFromSlot<SwiftString>((void*)rawItem0", code!);
        Assert.DoesNotContain("MarshalFromSwiftObject<SwiftString>(rawItem0)", code);
    }

    /// <summary>
    /// A Data read is a view of the slot's two words that takes no retain: from a borrowed slot that
    /// is the whole read, and from a slot the caller owns the slot is destroyed once the bytes are
    /// copied out, or the storage the result held at +1 is never released.
    /// </summary>
    [Fact]
    public void Data_ReleasesAnOwnedSlotAndLeavesABorrowedOne()
    {
        var emitter = CreateWrapperEmitter();
        var data = new NamedTypeSpec("Foundation.Data");

        var owned = emitter.GetTupleElementMarshalCode(data, "_raw0", "_te0", "byte[]", ownedInlineSlot: true);
        var borrowed = emitter.GetTupleElementMarshalCode(data, "rawItem0", "item0", "byte[]", borrowedSlot: true);

        Assert.NotNull(owned);
        Assert.Contains("ToByteArray()", owned!);
        Assert.Contains("DestroyWireBufferRetains<global::Swift.Foundation.Data>(_raw0)", owned);
        Assert.NotNull(borrowed);
        Assert.Contains("ToByteArray()", borrowed!);
        Assert.DoesNotContain("DestroyWireBufferRetains", borrowed);
    }

    /// <summary>
    /// The bridge heap-copies an existential element (Any included) like any other value, and passes a
    /// primitive by value; the C# read decides from the same predicate.
    /// </summary>
    [Fact]
    public void AsyncTupleElementHeapCopied_ExistentialsAndValues()
    {
        var emitter = CreateWrapperEmitter();

        Assert.True(emitter.IsAsyncTupleElementHeapCopied(new ProtocolListTypeSpec()));
        Assert.True(emitter.IsAsyncTupleElementHeapCopied(Existential("TestModule.Tagged")));
        Assert.False(emitter.IsAsyncTupleElementHeapCopied(new NamedTypeSpec("Swift.Int")));
    }

    [Fact]
    public void OwnedInlineSlot_NonFrozenStruct_MovesOutOfSlot()
    {
        var emitter = CreateWrapperEmitter();
        var label = new NamedTypeSpec("TestModule.Label");

        var code = emitter.GetTupleElementMarshalCode(label, "_raw0", "_te0", "TestModule.Label", ownedInlineSlot: true);

        Assert.NotNull(code);
        Assert.Contains("MarshalMovedValueFromSlot<TestModule.Label>((void*)_raw0", code!);
        Assert.Contains("GetTypeMetadataOrThrow<TestModule.Label>()", code);
        Assert.DoesNotContain("MarshalFromSwift<TestModule.Label>(_raw0)", code);
    }

    [Fact]
    public void SeparateAllocation_NonFrozenStruct_KeepsPlainRead()
    {
        var emitter = CreateWrapperEmitter();
        var label = new NamedTypeSpec("TestModule.Label");

        var code = emitter.GetTupleElementMarshalCode(label, "rawItem0", "item0", "TestModule.Label");

        Assert.NotNull(code);
        Assert.Contains("MarshalFromSwift<TestModule.Label>(rawItem0)", code!);
        Assert.DoesNotContain("MarshalMovedValueFromSlot", code);
    }

    [Fact]
    public void OwnedInlineSlot_BlittablePrimitive_ReadByValue()
    {
        var emitter = CreateWrapperEmitter();
        var intSpec = new NamedTypeSpec("Swift.Int");

        var code = emitter.GetTupleElementMarshalCode(intSpec, "_raw1", "_te1", "long", ownedInlineSlot: true);

        Assert.NotNull(code);
        Assert.DoesNotContain("MarshalMovedValueFromSlot", code!);
        Assert.DoesNotContain("MarshalFromSwift", code);
    }

    [Fact]
    public void TupleElementMarshal_SwiftString_MaterializesManagedStringFromTheSlotAddress()
    {
        var emitter = CreateWrapperEmitter();
        var str = new NamedTypeSpec("Swift.String");

        // The reader passes the address of the inline value, which the materializer consumes.
        var managedType = emitter.GetCSharpTypeForTupleElement(str);
        Assert.Equal("string", managedType);
        Assert.Equal("IntPtr", emitter.GetPInvokeTypeForTupleElement(str));
        var code = emitter.GetTupleElementMarshalCode(str, "_raw0", "elem0", managedType);

        Assert.NotNull(code);
        // Reads the inline value from the buffer address and projects to a managed string.
        Assert.Contains("MarshalFromSwiftObject<SwiftString>(_raw0)", code!);
        Assert.Contains(".ToString()", code);
        // Must NOT touch the blittable Buffer form nor assign a bare SwiftString.Buffer — the
        // CS0029 shape the deleted fixture surfaced.
        Assert.DoesNotContain(".Buffer", code);
    }

    [Fact]
    public void TuplePInvokeType_FoundationData_IsIntPtrNotBuffer()
    {
        // Sibling buffer-backed element family: Foundation.Data is a 16-byte inline value read the
        // same address-of way, never as a ".Buffer" value form.
        var emitter = CreateWrapperEmitter();
        var data = new NamedTypeSpec("Foundation.Data");

        var pinvoke = emitter.GetPInvokeTypeForTupleElement(data);
        Assert.Equal("IntPtr", pinvoke);
        Assert.DoesNotContain(".Buffer", pinvoke);
    }

    [Fact]
    public void TupleElementMarshal_BlittablePrimitive_Unaffected()
    {
        // Guard: the buffer-backed handling is specific to inline value types. A frozen blittable
        // Int element is read by value and passed straight through — no MarshalFromSwiftObject.
        var emitter = CreateWrapperEmitter();
        var intSpec = new NamedTypeSpec("Swift.Int");

        Assert.Equal("long", emitter.GetCSharpTypeForTupleElement(intSpec));
        var code = emitter.GetTupleElementMarshalCode(intSpec, "_raw0", "elem0", "long");
        Assert.NotNull(code);
        Assert.DoesNotContain("MarshalFromSwiftObject", code!);
        Assert.DoesNotContain(".Buffer", code);
    }

    /// <summary>
    /// Builds a minimal <see cref="WrapperEmitter"/> over a free function returning Swift.Int, with
    /// Swift.String and Foundation.Data registered as frozen, memory-managed value types (the flags
    /// that drive the buffer-backed element handling). The tuple-element helpers under test operate
    /// on a supplied <see cref="TypeSpec"/>, so the host method's own return shape is irrelevant.
    /// </summary>
    private static WrapperEmitter CreateWrapperEmitter() => CreateWrapperEmitter(out _);

    private static WrapperEmitter CreateWrapperEmitter(out MethodEnvironment environment)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = "TestModule",
            Dependencies = new List<string>(),
            Types = new List<TypeDecl>(),
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var csSignature = new List<ArgumentDecl>
        {
            new ArgumentDecl
            {
                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                Name = string.Empty,
                PrivateName = string.Empty,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = moduleDecl,
                ModuleDecl = moduleDecl
            }
        };

        var methodDecl = new MethodDecl
        {
            Name = "now",
            MangledName = "$s10TestModule3nowSiyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };

        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase("TestModule", "/fake/path");
        var labelName = SwiftTypeName.FromModuleQualifiedName("TestModule.Label");
        module.RegisterType(labelName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Label"),
            SwiftTypeName = labelName,
            MetadataAccessor = "$s10TestModule5LabelVMa",
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Struct
        });
        // An existential of Tagged has the opaque container with one witness table; ClassTagged is
        // class-bound, so its existential is a reference and a witness table, not that container.
        foreach (var (name, flags) in new[] { ("Tagged", TypeRecordFlags.None), ("ClassTagged", TypeRecordFlags.ClassBound) })
        {
            var protocolName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}");
            module.RegisterType(protocolName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", $"I{name}"),
                SwiftTypeName = protocolName,
                MetadataAccessor = string.Empty,
                Flags = flags,
                Kind = TypeRecordKind.Protocol
            });
        }
        typeDatabase.AddModuleDatabase(module);

        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        var intTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int");
        swiftModule.RegisterType(intTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Int64"),
            SwiftTypeName = intTypeName,
            MetadataAccessor = "$sSiMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct
        });
        var stringTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String");
        swiftModule.RegisterType(stringTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
            SwiftTypeName = stringTypeName,
            MetadataAccessor = "$sSSMa",
            Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Struct
        });
        typeDatabase.AddModuleDatabase(swiftModule);

        var foundationModule = new ModuleTypeDatabase("Foundation", "/fake/foundation");
        var dataTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.Data");
        foundationModule.RegisterType(dataTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift.Foundation", "Data"),
            SwiftTypeName = dataTypeName,
            MetadataAccessor = "$s10Foundation4DataVMa",
            Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Struct
        });
        typeDatabase.AddModuleDatabase(foundationModule);

        var handler = new MethodHandler(new NullLogger<MethodHandler>());
        var env = (MethodEnvironment)handler.Marshal(methodDecl, typeDatabase);
        var signatureHandler = new SignatureHandler(env);
        environment = env;
        return new WrapperEmitter(env, signatureHandler);
    }
}
