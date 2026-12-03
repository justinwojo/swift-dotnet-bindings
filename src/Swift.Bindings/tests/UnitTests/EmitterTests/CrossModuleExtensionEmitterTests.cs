// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for CrossModuleExtensionEmitter — cross-module extension type dispatch.
/// When module B extends a type from module A, this emitter generates static extension classes.
/// </summary>
public class CrossModuleExtensionEmitterTests
{
    private static readonly ILogger Logger = NullLogger.Instance;

    #region Emit: no members from current module → skips

    [Fact]
    public void Emit_NoMembersFromCurrentModule_NoOutput()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        // All methods belong to the original module, not the current module
        classDecl.Methods.Add(CreateMethodDecl("doWork", "OrigModule", classDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        Assert.DoesNotContain("class", csOutput.ToString());
    }

    #endregion

    #region Emit: extension method from current module → emits class

    [Fact]
    public void Emit_CurrentModuleExtension_GeneratesPublicAndNativeMethodsClasses()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        // Method from current module (extension method)
        classDecl.Methods.Add(CreateMethodDecl("customAction", "TestModule", classDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();

        Assert.Contains("public static partial class", result);
        Assert.Contains("TestModuleExtensions", result);
        Assert.Contains("Extension methods for", result);

        Assert.Contains("NativeMethods", result);
        Assert.Contains("LibraryImport", result);
    }

    #endregion

    #region Emit: gates — generic and mutating methods skipped; async/throws emit via trampoline

    [Fact]
    public void Emit_GenericMethod_Skipped()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        var method = CreateMethodDecl("doWork", "TestModule", classDecl);
        // Make method generic by adding a generic parameter
        method.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "T", new(), new()));
        classDecl.Methods.Add(method);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        Assert.DoesNotContain("DoWork", result);
        // The lone member was gated out, so the now-empty class shell must be rolled back —
        // no dead `public static partial class TestModuleExtensions { }` left behind.
        Assert.DoesNotContain("public static partial class", result);
        Assert.DoesNotContain("TestModuleExtensions", result);
    }

    [Fact]
    public void Emit_AsyncMethod_EmitsViaAsyncTrampoline()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        var method = CreateMethodDecl("doWork", "TestModule", classDecl);
        method.IsAsync = true;
        classDecl.Methods.Add(method);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        // Async methods on class receivers now route through the async-throws
        // trampoline path and surface as a Task-returning extension method.
        Assert.Contains("DoWorkAsync", result);
        Assert.Contains("System.Threading.Tasks.Task", result);
        // The completion callback reads an error box on any async member, so the class declares the
        // helpers it calls even when the member does not throw.
        Assert.Contains("NativeMethods.SBW_GetErrorDescription(errorPtr)", result);
        var nativeMethods = result[result.IndexOf("class NativeMethods", StringComparison.Ordinal)..];
        Assert.Contains(" SBW_GetErrorDescription(", nativeMethods);
        Assert.Contains(" SBW_ReleaseError(", nativeMethods);
    }

    [Fact]
    public void Emit_ThrowingMethod_EmitsViaAsyncTrampoline()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        var method = CreateMethodDecl("doWork", "TestModule", classDecl);
        method.Throws = true;
        classDecl.Methods.Add(method);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        // Throwing methods on class receivers now route through the async-throws
        // trampoline path and surface as a regular (synchronous) extension method.
        Assert.Contains("DoWork(this", result);
    }

    [Fact]
    public void Emit_MutatingMethod_Skipped()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        var method = CreateMethodDecl("doWork", "TestModule", classDecl);
        method.IsMutating = true;
        classDecl.Methods.Add(method);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        Assert.DoesNotContain("DoWork", result);
        // Lone member gated out → empty class shell suppressed (rolled back).
        Assert.DoesNotContain("public static partial class", result);
        Assert.DoesNotContain("TestModuleExtensions", result);
    }

    [Fact]
    public void Emit_OneSurvivorAmongSkipped_KeepsClassShell()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        // One member is gated out (mutating), one survives — the shell must be KEPT,
        // proving dead-shell suppression rolls back only when EVERY member is unemittable.
        var skipped = CreateMethodDecl("doWork", "TestModule", classDecl);
        skipped.IsMutating = true;
        classDecl.Methods.Add(skipped);
        classDecl.Methods.Add(CreateMethodDecl("customAction", "TestModule", classDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        Assert.Contains("public static partial class", result);
        Assert.Contains("TestModuleExtensions", result);
        Assert.Contains("CustomAction", result);
        Assert.DoesNotContain("DoWork", result);
    }

    #endregion

    #region Emit: property extension

    [Fact]
    public void Emit_PropertyExtension_ProjectsGetterWithSwiftConventionImport()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        var ownerModuleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var getterMethod = CreateMethodDecl("get_count", "TestModule", classDecl,
            mangledName: "$s10TestModule5count_getter");
        getterMethod.IsAccessor = true;
        var getter = new GetAccessorDecl { Method = getterMethod };

        var property = new PropertyDecl
        {
            Name = "count",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl> { getter },
            ParentDecl = classDecl,
            ModuleDecl = ownerModuleDecl
        };
        classDecl.Properties.Add(property);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();

        Assert.Contains("GetCount", result);

        // Property getter P/Invoke must use CallConvSwift (see method test comment)
        Assert.Contains("CallConvSwift", result);
        Assert.DoesNotContain("CallConvCdecl", result);
    }

    [Fact]
    public void Emit_StaticProperty_Skipped()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        var ownerModuleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var property = new PropertyDecl
        {
            Name = "shared",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = true,
            HasStorage = false,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = classDecl,
            ModuleDecl = ownerModuleDecl
        };
        classDecl.Properties.Add(property);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        Assert.DoesNotContain("GetShared", result);
    }

    #endregion

    #region Emit: NativeMethods nested class

    #endregion

    #region Emit: extension method with this parameter

    [Fact]
    public void Emit_InstanceMethod_HasThisParameter()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        classDecl.Methods.Add(CreateMethodDecl("doAction", "TestModule", classDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        Assert.Contains("this", result);
    }

    #endregion

    #region Emit: object arguments outlive the call

    // The trampoline is handed the bare pointers of the receiver and of each object argument; the
    // wrappers that own them must stay reachable until the call returns, or a precise collector
    // can finalize one, releasing its object, while Swift is still using it.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Emit_ObjectArgumentAndReceiver_AreHeldUntilTheCallReturns(bool objCRooted, bool throws)
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();
        classDecl.IsObjCRooted = objCRooted;
        var method = CreateMethodDecl("adopt", "TestModule", classDecl);
        method.Throws = throws;
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "other",
            PrivateName = "other",
            SwiftTypeSpec = new NamedTypeSpec("OrigModule.OrigType"),
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = method.ModuleDecl,
        });
        classDecl.Methods.Add(method);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        var body = result.Substring(result.IndexOf("Adopt(", StringComparison.Ordinal));
        var call = body.IndexOf("NativeMethods.", StringComparison.Ordinal);
        Assert.True(call >= 0, result);
        Assert.True(body.IndexOf("global::System.GC.KeepAlive(other);", call, StringComparison.Ordinal) > call, result);
        // A pure Swift receiver is pinned instead; an Objective-C-rooted one is held like an argument.
        Assert.Equal(objCRooted, body.IndexOf("global::System.GC.KeepAlive(self);", call, StringComparison.Ordinal) > call);
    }

    #endregion

    #region Emit: calling convention

    [Fact]
    public void Emit_MethodPInvoke_PrefersCdeclTrampolineOverUntypedSelf()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        classDecl.Methods.Add(CreateMethodDecl("doAction", "TestModule", classDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        // A method with no closure and no async/throws still takes the generated trampoline: it
        // is entered under plain C, which carries the receiver as an ordinary pointer argument.
        // The alternative is a swiftcc import whose receiver rides the untyped self register, and
        // nothing about an ordinary primitive method makes that the safer of the two.
        PInvokeConventionAssert.CConvention(result);
        Assert.DoesNotContain("SwiftSelf", result);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Emit_MethodWithConstOrInoutParam_DeclinesTheCdeclTrampolineAndKeepsTheMember(
        bool isConstLiteral, bool isInOut)
    {
        // A `_const` argument has to be a compile-time constant literal at the call site and an
        // `inout` one has to be forwarded through a mutable binding with `&`. The trampoline
        // declares ordinary immutable parameters and forwards them by value, so taking either
        // shape emits Swift that does not compile — and a wrapper that does not compile is
        // stripped, taking the member's emission with it. Both shapes belong on the route that
        // already carries them.
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        var method = CreateMethodDecl("doAction", "TestModule", classDecl);
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "value",
            PrivateName = "value",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsInOut = isInOut,
            IsConstLiteral = isConstLiteral,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        });
        classDecl.Methods.Add(method);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        Assert.DoesNotContain("CallConvCdecl", result);
        // The member must not silently vanish either — an absence assertion on its own would be
        // satisfied by dropping it entirely, and keeping it is the whole reason to decline here
        // rather than let the wrapper fail to compile.
        Assert.Contains("DoAction", result);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Emit_ThrowsOrAsyncTrampolineOnIsolatedParent_StatesIsolationOnlyWhereItIsEntered(
        bool isAsync, bool expectMainActor)
    {
        // The async arm hops through a detached task that re-enters the member's own isolation,
        // so its entry point is correctly nonisolated. The sync-throws arm calls the member
        // inline on whatever thread entered the trampoline, so the isolation has to be stated on
        // the entry point — a main-actor member called from a nonisolated context is refused, and
        // a trampoline that does not compile is withdrawn along with the member.
        var (csWriter, swiftWriter, _, swiftOutput, moduleDecl, classDecl, conductor, env) =
            CreateSetupWithSwiftCapture();
        classDecl.IsMainActorIsolated = true;

        var method = CreateMethodDecl("doAction", "TestModule", classDecl);
        method.IsAsync = isAsync;
        method.Throws = !isAsync;
        classDecl.Methods.Add(method);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var swift = swiftOutput.ToString();
        Assert.Contains("@_cdecl", swift); // sanity: the trampoline actually emitted
        Assert.Equal(expectMainActor, swift.Contains("@MainActor"));
    }

    #endregion

    #region Emit: async trampoline cancellation support

    [Fact]
    public void Emit_AsyncMethod_AppendsCancellationTokenWithPreCancelShortCircuit()
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, classDecl, conductor, env) = CreateSetupWithSwiftCapture();

        var method = CreateMethodDecl("doWork", "TestModule", classDecl);
        method.IsAsync = true;
        classDecl.Methods.Add(method);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
            ThreadContext(new ModuleEmissionContext()));

        var result = csOutput.ToString();
        // The async surface takes a trailing defaulted CancellationToken like every
        // other async marshaller, short-circuits a pre-cancelled token without
        // crossing the native boundary, and can task-cancel the Swift producer.
        Assert.Contains("System.Threading.CancellationToken cancellationToken = default", result);
        Assert.Contains("Task.FromCanceled", result);
        // The token only requests cancellation of the Swift producer; the Swift function's
        // own outcome settles the Task through the completion callback.
        CancellationRegistrationAssert.RequestsCancellationOnly(result, "cancellationToken");
        CancellationRegistrationAssert.CarriesCallerToken(result, "cancellationToken");
        Assert.Contains("TrySetCanceled", result);
        int remark = result.IndexOf(XmlDocCommentEmitter.CancellationTokenRemarksText, StringComparison.Ordinal);
        int signature = result.IndexOf("DoWorkAsync(this", StringComparison.Ordinal);
        Assert.True(remark >= 0 && (signature < 0 || remark < signature),
            "the token-taking extension documents how a cancelled call settles");
    }

    [Fact]
    public void Emit_AsyncThrowsMethod_MapsSwiftCancellationToCanceledTask()
    {
        var (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, classDecl, conductor, env) = CreateSetupWithSwiftCapture();

        var method = CreateMethodDecl("doWork", "TestModule", classDecl);
        method.IsAsync = true;
        method.Throws = true;
        classDecl.Methods.Add(method);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
            ThreadContext(new ModuleEmissionContext()));

        var swiftResult = swiftOutput.ToString();
        // The Swift trampoline registers the launched Task with the producer-cancel
        // registry and reports a caught CancellationError distinctly from an ordinary
        // error so the C# side can cancel (not fault) the Task.
        Assert.Contains("_sbwRegisterTask", swiftResult);
        Assert.Contains("CancellationError", swiftResult);
        Assert.Contains("TrySetCanceled", csOutput.ToString());
    }

    [Fact]
    public void Emit_SyncThrowsMethod_HasNoCancellationToken()
    {
        var (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, classDecl, conductor, env) = CreateSetupWithSwiftCapture();

        var method = CreateMethodDecl("doWork", "TestModule", classDecl);
        method.Throws = true;
        classDecl.Methods.Add(method);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
            ThreadContext(new ModuleEmissionContext()));

        var result = csOutput.ToString();
        // Sync-throws blocks on the synchronously-fired completion — there is no
        // suspended Swift Task to cancel, so no CancellationToken parameter and no
        // cancel-registry wiring is emitted.
        Assert.Contains("DoWork(this", result);
        Assert.DoesNotContain("CancellationToken", result);
        Assert.DoesNotContain("SBW_CancelTask", result);
        Assert.DoesNotContain("_sbwRegisterTask", swiftOutput.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Emit_ThrowingTrampoline_WithErrorRegistry_PreservesTypedErrorBoxOwnership(bool isAsync)
    {
        var (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, classDecl, conductor, env) =
            CreateSetupWithSwiftCapture();
        var method = CreateMethodDecl("doWork", "TestModule", classDecl);
        method.Throws = true;
        method.IsAsync = isAsync;
        classDecl.Methods.Add(method);

        var emissionContext = new ModuleEmissionContext
        {
            ErrorRegistryModuleName = "TestModule",
            ResolvedNamespace = "TestModule"
        };
        emissionContext.RegisterErrorTypeId("TestModule.ReviewError");

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
            ThreadContext(emissionContext));

        var cs = csOutput.ToString();
        Assert.Contains(
            "global::TestModule._SbwModuleErrorRegistry_TestModule.CreateSyncException(errorPtr, NativeMethods.SBW_GetErrorDescription(errorPtr), NativeMethods.SBW_ReleaseError)",
            cs);
        Assert.Contains("EntryPoint = \"SBW_GetErrorDescription_TestModule\"", cs);
        Assert.Contains("EntryPoint = \"SBW_ReleaseError_TestModule\"", cs);
        Assert.Contains("Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()", swiftOutput.ToString());
        Assert.DoesNotContain("GetINativeObject<global::Foundation.NSError>", cs);
        Assert.DoesNotContain("SBW_ReleaseError(errorPtr)", cs);
    }

    [Fact]
    public void Emit_ThrowingTrampoline_WithoutRegistry_KeepsLiveBoxOnUntypedException()
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, classDecl, conductor, env) =
            CreateSetupWithSwiftCapture();
        var method = CreateMethodDecl("doWork", "TestModule", classDecl);
        method.Throws = true;
        classDecl.Methods.Add(method);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
            ThreadContext(new ModuleEmissionContext()));

        var cs = csOutput.ToString();
        Assert.Contains("SwiftMarshal.ReadErrorDescription(NativeMethods.SBW_GetErrorDescription(errorPtr))", cs);
        Assert.Contains("SwiftMarshal.CreateSwiftError(__message, errorPtr, NativeMethods.SBW_ReleaseError)", cs);
        Assert.DoesNotContain("CreateSyncException", cs);
        Assert.DoesNotContain("GetINativeObject<global::Foundation.NSError>", cs);
    }

    #endregion

    #region Struct receiver: @_cdecl trampoline path

    [Fact]
    public void EmitStruct_FrozenStructReceiver_EmitsExtensionClassAndCdeclTrampoline()
    {
        var (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: false);

        structDecl.Methods.Add(CreateMethodDecl("doMath", "TestModule", structDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);

        var csResult = csOutput.ToString();
        Assert.Contains("OrigPointTestModuleExtensions", csResult);
        // Struct-receiver path emits @_cdecl trampolines: P/Invoke MUST be Cdecl, NOT Swift.
        PInvokeConventionAssert.CConvention(csResult);
        Assert.DoesNotContain("CallConvSwift", csResult);
        // Receiver is the by-value frozen struct parameter — pinned via (&self), not via fixed.
        Assert.Contains("(IntPtr)(&self)", csResult);
        Assert.DoesNotContain("fixed (OrigModule.OrigPoint*", csResult);

        var swiftResult = swiftOutput.ToString();
        Assert.Contains("@_cdecl(\"SBW_TestModule_Ext_OrigPoint_doMath_", swiftResult);
        Assert.Contains("self_.assumingMemoryBound(to: OrigModule.OrigPoint.self).pointee", swiftResult);
    }

    /// <summary>
    /// The struct-receiver trampoline is handed each object argument's bare pointer; the wrapper
    /// that owns it must stay reachable until the call returns.
    /// </summary>
    [Theory]
    [InlineData("Foundation.NSString")]
    [InlineData("OtherModule.OtherNode")]
    public void EmitStruct_ObjectArgument_IsHeldUntilTheCallReturns(string argumentType)
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: false);
        var otherModule = new ModuleTypeDatabase("OtherModule", "/tmp/OtherModule.dylib");
        otherModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("OtherModule.OtherNode"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("OtherModule", "OtherNode"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OtherModule.OtherNode"),
                MetadataAccessor = "$s11OtherModule9OtherNodeCMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class
            });
        ((TypeDatabase)env.TypeDatabase).AddModuleDatabase(otherModule);
        var method = CreateMethodDecl("adopt", "TestModule", structDecl);
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "other",
            PrivateName = "other",
            SwiftTypeSpec = new NamedTypeSpec(argumentType),
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = method.ModuleDecl,
        });
        structDecl.Methods.Add(method);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        var body = result.Substring(result.IndexOf("Adopt(", StringComparison.Ordinal));
        var call = body.IndexOf("NativeMethods.", StringComparison.Ordinal);
        Assert.True(call >= 0, result);
        Assert.True(body.IndexOf("global::System.GC.KeepAlive(other);", call, StringComparison.Ordinal) > call, result);
    }

    /// <summary>
    /// The struct-receiver trampoline calls the extension member synchronously, so a main-actor
    /// member (or a member of a main-actor receiver) needs the trampoline isolated with it, as the
    /// class-receiver trampoline already is; a nonisolated member stays unannotated.
    /// </summary>
    [Theory]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, false, false, false)]
    public void EmitStruct_FrozenStructReceiver_WrapperAndManagedSurfaceAgreeOnActorIsolation(
        bool receiverIsMainActor, bool memberIsMainActor, bool memberIsNonisolated, bool expectMainActor)
    {
        var (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: false);
        structDecl.IsMainActorIsolated = receiverIsMainActor;
        var method = CreateMethodDecl("doMath", "TestModule", structDecl);
        method.IsMainActorIsolated = memberIsMainActor;
        method.IsNonisolated = memberIsNonisolated;
        structDecl.Methods.Add(method);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);

        var swift = swiftOutput.ToString().Replace("\r\n", "\n");
        Assert.Contains("@_cdecl(\"SBW_TestModule_Ext_OrigPoint_doMath_", swift);
        Assert.Equal(expectMainActor, swift.Contains("@MainActor\n@_cdecl(\"SBW_TestModule_Ext_OrigPoint_doMath_", StringComparison.Ordinal));
        MainActorSurfaceAssertions.AssertCSharpMainActorSurface(csOutput.ToString(), "public static unsafe", expectMainActor);
    }

    [Fact]
    public void EmitStruct_NonFrozenStruct_NoExtensionClassEmitted()
    {
        var (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: false, requiresMemoryManagement: false);

        structDecl.Methods.Add(CreateMethodDecl("doMath", "TestModule", structDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);

        Assert.DoesNotContain("OrigPointTestModuleExtensions", csOutput.ToString());
        Assert.DoesNotContain("@_cdecl", swiftOutput.ToString());
    }

    [Fact]
    public void EmitStruct_FrozenWithMemoryManagement_NoExtensionClassEmitted()
    {
        // Frozen + RequiresMemoryManagement means the struct projects as a C# class with a
        // SafeHandle/Buffer payload (ClassWithBufferStruct). The by-value `&self` pattern is
        // not applicable — guard skips emission.
        var (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: true);

        structDecl.Methods.Add(CreateMethodDecl("doMath", "TestModule", structDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);

        Assert.DoesNotContain("OrigPointTestModuleExtensions", csOutput.ToString());
        Assert.DoesNotContain("@_cdecl", swiftOutput.ToString());
    }

    [Fact]
    public void EmitStruct_NoMembersFromCurrentModule_NoExtensionClassEmitted()
    {
        var (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: false);

        // Member belongs to OrigModule, not the current TestModule — should be skipped.
        structDecl.Methods.Add(CreateMethodDecl("origMember", "OrigModule", structDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);

        Assert.DoesNotContain("OrigPointTestModuleExtensions", csOutput.ToString());
        Assert.DoesNotContain("@_cdecl", swiftOutput.ToString());
    }

    [Fact]
    public void EmitStruct_MutatingMethod_Skipped()
    {
        var (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: false);

        var method = CreateMethodDecl("rotate", "TestModule", structDecl);
        method.IsMutating = true;
        structDecl.Methods.Add(method);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);

        var csResult = csOutput.ToString();
        // The lone member is gated out, so the now-empty struct-extension shell must be
        // rolled back — no dead `public static partial class OrigPointTestModuleExtensions { }`.
        Assert.DoesNotContain("Rotate(", csResult);
        Assert.DoesNotContain("OrigPointTestModuleExtensions", csResult);
        Assert.DoesNotContain("public static partial class", csResult);
    }

    [Fact]
    public void EmitStruct_OneSurvivorAmongSkipped_KeepsClassShell()
    {
        var (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: false);

        // One member is gated out (mutating), one survives — the struct-extension shell
        // must be KEPT, proving suppression rolls back only when EVERY member is unemittable.
        var skipped = CreateMethodDecl("rotate", "TestModule", structDecl);
        skipped.IsMutating = true;
        structDecl.Methods.Add(skipped);
        structDecl.Methods.Add(CreateMethodDecl("doMath", "TestModule", structDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);

        var csResult = csOutput.ToString();
        Assert.Contains("OrigPointTestModuleExtensions", csResult);
        Assert.Contains("DoMath(", csResult);
        Assert.DoesNotContain("Rotate(", csResult);
    }

    [Fact]
    public void EmitStruct_SimpleEnumParamAndReturn_LowersToInt32AtCdeclBoundary()
    {
        // Cross-module extension on a frozen struct with a simple-enum param and a
        // simple-enum return must lower both to their raw integer across the @_cdecl
        // boundary — Swift @_cdecl cannot accept or return a Swift enum directly.
        var (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, structDecl, conductor, env)
            = CreateStructSetupWithSimpleEnum(frozen: true);

        structDecl.Methods.Add(CreateMethodDeclWithEnumParamAndReturn("classify", "TestModule", structDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);

        var csResult = csOutput.ToString();
        var swiftResult = swiftOutput.ToString();

        // C# public surface still uses the enum types.
        Assert.Contains("public static unsafe OrigModule.OrigStatus Classify(this OrigModule.OrigPoint self, OrigModule.OrigStatus status)", csResult);
        // C# call site casts to the underlying int for the cdecl boundary.
        Assert.Contains("(int)status", csResult);
        // P/Invoke param declared as the underlying int (NOT as the Swift enum).
        Assert.Contains("int status", csResult);
        // C# return marshalling casts the int back to the public enum.
        Assert.Contains("return (OrigModule.OrigStatus)NativeMethods.", csResult);

        // Swift signature uses Int32 for both param and return — the @_cdecl C ABI shape.
        Assert.Contains("_ status: Swift.Int32", swiftResult);
        Assert.Contains(") -> Swift.Int32", swiftResult);
        // Swift body reconstructs the enum via guard-let (preconditionFailure on
        // invalid raw, matching CdeclParamMapper) and re-exposes rawValue on return.
        Assert.Contains("guard let statusVal = OrigModule.OrigStatus(rawValue: status)", swiftResult);
        // Emitted traps carry the [SwiftBindings] breadcrumb so a raw-value abort is attributable.
        Assert.Contains("Swift.preconditionFailure(\"[SwiftBindings] Invalid raw value", swiftResult);
        Assert.Contains(".rawValue", swiftResult);
        // The Swift trampoline must NOT declare the Swift enum type in its @_cdecl signature.
        Assert.DoesNotContain("_ status: OrigModule.OrigStatus", swiftResult);
        Assert.DoesNotContain(") -> OrigModule.OrigStatus", swiftResult);
    }

    [Fact]
    public void EmitStruct_SimpleEnumProperty_SetterLowersValueAcrossCdeclBoundary()
    {
        // The getter path lowers a SimpleEnum return through .rawValue / (Enum)cast.
        // The setter path must do the same in the opposite direction: cast the
        // C# enum to its underlying int at the call site, declare the P/Invoke
        // parameter as the underlying scalar, and reconstruct T(rawValue:)! inside
        // the Swift @_cdecl trampoline. Otherwise the trampoline's @_cdecl
        // signature references a Swift enum across the C ABI and fails to compile.
        var (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, structDecl, conductor, env)
            = CreateStructSetupWithSimpleEnum(frozen: true);

        var ownerModuleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var getterMethod = CreateMethodDecl("get_state", "TestModule", structDecl,
            mangledName: "$s10TestModule5state_getter");
        getterMethod.IsAccessor = true;
        var setterMethod = CreateMethodDecl("set_state", "TestModule", structDecl,
            mangledName: "$s10TestModule5state_setter");
        setterMethod.IsAccessor = true;

        var property = new PropertyDecl
        {
            Name = "state",
            SwiftTypeSpec = new NamedTypeSpec("OrigModule.OrigStatus"),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = getterMethod },
                new SetAccessorDecl { Method = setterMethod }
            },
            ParentDecl = structDecl,
            ModuleDecl = ownerModuleDecl
        };
        structDecl.Properties.Add(property);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);

        var csResult = csOutput.ToString();
        var swiftResult = swiftOutput.ToString();

        // C# setter signature uses the public enum type, but the call site casts to int.
        Assert.Contains("SetState(this ref OrigModule.OrigPoint self, OrigModule.OrigStatus value)", csResult);
        Assert.Contains("(int)value", csResult);
        // P/Invoke setter parameter is declared as the underlying int, NOT the enum.
        Assert.Contains("int value", csResult);
        Assert.DoesNotContain("PInvoke_SetState_", swiftResult); // sanity check the assertions below are about C#
        Assert.DoesNotContain("OrigModule.OrigStatus value, IntPtr __self", csResult);

        // Swift setter @_cdecl signature uses Int32, NOT the enum.
        Assert.Contains("_ newValue: Swift.Int32", swiftResult);
        Assert.DoesNotContain("_ newValue: OrigModule.OrigStatus", swiftResult);
        // Swift body reconstructs the enum via guard-let before assigning,
        // matching CdeclParamMapper's preconditionFailure shape.
        Assert.Contains("guard let newValueVal = OrigModule.OrigStatus(rawValue: newValue)", swiftResult);
        // Emitted traps carry the [SwiftBindings] breadcrumb so a raw-value abort is attributable.
        Assert.Contains("Swift.preconditionFailure(\"[SwiftBindings] Invalid raw value", swiftResult);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void EmitStruct_NoRawSimpleEnumParamOrReturn_SkippedCleanly(string? rawValueTypeName)
    {
        // No-raw simple enums (e.g. Swift `enum Direction { case north, south }` —
        // simpleEnum=true but no rawValueType) lack both `init(rawValue:)` and
        // `.rawValue`. Routing them through the integer-raw lowering would emit
        // Swift that fails to compile. They must be rejected at the lowering gate
        // and the surrounding method skipped from emission.
        var (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, structDecl, conductor, env)
            = CreateStructSetupWithSimpleEnum(frozen: true, rawValueTypeName: rawValueTypeName);

        structDecl.Methods.Add(CreateMethodDeclWithEnumParamAndReturn("classify", "TestModule", structDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);

        var csResult = csOutput.ToString();
        var swiftResult = swiftOutput.ToString();

        // No Classify method emitted at all — the surrounding member is skipped.
        Assert.DoesNotContain("Classify(", csResult);
        Assert.DoesNotContain("OrigStatus(rawValue:", swiftResult);
        Assert.DoesNotContain(".rawValue", swiftResult);
    }

    #endregion

    #region Entry-point promoted-symbol funnel (wrapper-lib members read the emission symbol, not raw MangledName)

    // A cross-module extension member that routes to the wrapper library (UsesWrapperLibrary) must
    // build its P/Invoke EntryPoint from the emission-scoped promoted symbol recorded on the
    // ModuleEmissionContext side table — not the decl's immutable pre-promotion silgen MangledName.
    // These three tests pin that funnel at each native-method call-site shape: instance method,
    // property getter, property setter. Before the migration these sites called the decl-only
    // ComputeEntryPoint overload, which read MangledName directly and ignored a promoted symbol.

    private const string PromotedSymbol = "$s10TestModule17promotedWrapperSymyyF";

    [Fact]
    public void Emit_WrapperLibMethod_EntryPointUsesPromotedEmissionSymbol()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        var method = CreateMethodDecl("customAction", "TestModule", classDecl,
            mangledName: "$s10TestModule12customActionyyF");
        method.UsesWrapperLibrary = true; // forces the wrapper-lib entry-point branch
        classDecl.Methods.Add(method);

        var emissionContext = new ModuleEmissionContext();
        emissionContext.RecordMethodEmissionSymbol(method, PromotedSymbol);
        var context = ThreadContext(emissionContext);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger, context);

        var result = csOutput.ToString();
        Assert.Contains($"EntryPoint = \"{PromotedSymbol}\"", result);
        Assert.DoesNotContain("EntryPoint = \"$s10TestModule12customActionyyF\"", result);
    }

    [Fact]
    public void Emit_WrapperLibPropertyGetter_EntryPointUsesPromotedEmissionSymbol()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        var ownerModuleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var getterMethod = CreateMethodDecl("get_count", "TestModule", classDecl,
            mangledName: "$s10TestModule5count_getter");
        getterMethod.IsAccessor = true;
        getterMethod.UsesWrapperLibrary = true;

        var property = new PropertyDecl
        {
            Name = "count",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = classDecl,
            ModuleDecl = ownerModuleDecl
        };
        classDecl.Properties.Add(property);

        var emissionContext = new ModuleEmissionContext();
        emissionContext.RecordMethodEmissionSymbol(getterMethod, PromotedSymbol);
        var context = ThreadContext(emissionContext);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger, context);

        var result = csOutput.ToString();
        Assert.Contains($"EntryPoint = \"{PromotedSymbol}\"", result);
        Assert.DoesNotContain("EntryPoint = \"$s10TestModule5count_getter\"", result);
    }

    [Fact]
    public void Emit_WrapperLibPropertySetter_EntryPointUsesPromotedEmissionSymbol()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        var ownerModuleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var getterMethod = CreateMethodDecl("get_count", "TestModule", classDecl,
            mangledName: "$s10TestModule5count_getter");
        getterMethod.IsAccessor = true;
        var setterMethod = CreateMethodDecl("set_count", "TestModule", classDecl,
            mangledName: "$s10TestModule5count_setter");
        setterMethod.IsAccessor = true;
        setterMethod.UsesWrapperLibrary = true;

        var property = new PropertyDecl
        {
            Name = "count",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"), // Primitive → setter native method emitted
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = getterMethod },
                new SetAccessorDecl { Method = setterMethod }
            },
            ParentDecl = classDecl,
            ModuleDecl = ownerModuleDecl
        };
        classDecl.Properties.Add(property);

        var emissionContext = new ModuleEmissionContext();
        emissionContext.RecordMethodEmissionSymbol(setterMethod, PromotedSymbol);
        var context = ThreadContext(emissionContext);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger, context);

        var result = csOutput.ToString();
        Assert.Contains($"EntryPoint = \"{PromotedSymbol}\"", result);
        Assert.DoesNotContain("EntryPoint = \"$s10TestModule5count_setter\"", result);
    }

    // An extension member is public surface like any other: the API manifest lists it against the
    // native symbol its P/Invoke calls, on whichever route it took.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Emit_ExtensionMembers_AreListedInTheApiManifest(bool structReceiver, bool throws)
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, receiver, conductor, env) = CreateReceiverSetup(structReceiver);
        receiver.Methods.Add(IntMethod("shifted", "up", receiver, "$s10TestModule7shifted2upS2i_tF") with { Throws = throws });
        var emissionContext = new ModuleEmissionContext();

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, receiver, moduleDecl, conductor, env, Logger, ThreadContext(emissionContext));

        var entry = Assert.Single(emissionContext.ApiManifestEntries);
        Assert.StartsWith($"{receiver.Name}TestModuleExtensions.Shifted(", entry.Key);
        Assert.Contains($"EntryPoint = \"{entry.Value}\"", csOutput.ToString());
    }

    // A completion handler this module adds to another module's class is bound as an extension
    // method, and gets the Task overload a member of the class's own body gets: the extension path
    // used to emit only the callback form.
    [Theory]
    [InlineData("(Swift.Optional<any Swift.Error>) -> ()", "global::System.Threading.Tasks.Task ConfirmAsync(")]
    [InlineData("(Swift.Int32) -> ()", "global::System.Threading.Tasks.Task<int> ConfirmAsync(")]
    [InlineData("() -> ()", "global::System.Threading.Tasks.Task ConfirmAsync(")]
    public void Emit_CompletionHandlerExtension_GetsTaskOverload(string printed, string declaration)
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, classDecl, conductor, env) = CreateSetupWithSwiftCapture();
        classDecl.Methods.Add(CompletionMethod("confirm", printed, moduleDecl, classDecl));
        var ctx = new ModuleEmissionContext { ResolvedNamespace = "TestModule" };

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger, ThreadContext(ctx));

        var cs = csOutput.ToString();
        var line = Assert.Single(cs.Split('\n'), l => l.Contains("ConfirmAsync(", StringComparison.Ordinal));
        Assert.Contains($"public static async {declaration}this ", line);
        Assert.EndsWith(" self, global::System.Threading.CancellationToken cancellationToken = default)", line.TrimEnd());
        Assert.Contains("cancellationToken.ThrowIfCancellationRequested();", cs);
        Assert.Contains("TaskCreationOptions.RunContinuationsAsynchronously", cs);
        // The primary is this class's own static method, called through the class's name with the
        // lambda typed as its delegate, so no member of the receiver's class, parameter or sibling
        // primary can bind instead.
        Assert.Contains("OrigTypeTestModuleExtensions.Confirm(self, (global::System.Action", cs);
        Assert.Contains(ctx.ApiManifestEntries.Keys, k => k.Contains(".ConfirmAsync(", StringComparison.Ordinal));
    }

    [Fact]
    public void Emit_CompletionHandlerExtension_ErrorFaultsWithTheModulesThrowingException()
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, classDecl, conductor, env) = CreateSetupWithSwiftCapture();
        classDecl.Methods.Add(CompletionMethod("confirm", "(Swift.Optional<any Swift.Error>) -> ()", moduleDecl, classDecl));
        var ctx = new ModuleEmissionContext { ResolvedNamespace = "TestModule" };

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger, ThreadContext(ctx));

        Assert.Contains("tcs.TrySetException(global::TestModule._SbwCompletionError_TestModule.FromBorrowed(err))", csOutput.ToString());
        Assert.Equal(CompletionErrorExceptionEmitter.ErrorCarrier.NSError, ctx.CompletionErrorHelperModules["TestModule"]);
    }

    [Theory]
    [InlineData("(Swift.Int32) -> ()")]
    [InlineData("() -> ()")]
    public void Emit_CompletionHandlerExtension_ValueOnlyShape_DoesNotAskForTheErrorHelper(string printed)
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, classDecl, conductor, env) = CreateSetupWithSwiftCapture();
        classDecl.Methods.Add(CompletionMethod("confirm", printed, moduleDecl, classDecl));
        var ctx = new ModuleEmissionContext { ResolvedNamespace = "TestModule" };

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger, ThreadContext(ctx));

        Assert.Contains("ConfirmAsync(", csOutput.ToString());
        Assert.Empty(ctx.CompletionErrorHelperModules);
    }

    [Fact]
    public void Emit_CompletionHandlerExtension_YieldsToADeclaredAsyncMemberRenamedOntoItsName()
    {
        // `foo(a:) async` keeps `FooAsync`, so `foo(b:) async` is renamed from its label onto
        // `FooBAsync(int, CancellationToken)`, which `fooB(b:completion:)`'s overload would declare.
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, classDecl, conductor, env) = CreateSetupWithSwiftCapture();
        foreach (var label in new[] { "a", "b" })
        {
            var asyncFoo = CreateMethodDecl("foo", "TestModule", classDecl, mangledName: $"$s10TestModule3foo{label}yyYaF");
            asyncFoo.IsAsync = true;
            asyncFoo.CSSignature.Add(Argument(label, "Swift.Int32", moduleDecl));
            classDecl.Methods.Add(asyncFoo);
        }
        var fooB = CompletionMethod("fooB", "() -> ()", moduleDecl, classDecl);
        fooB.CSSignature.Insert(1, Argument("b", "Swift.Int32", moduleDecl));
        classDecl.Methods.Add(fooB);

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
            ThreadContext(new ModuleEmissionContext { ResolvedNamespace = "TestModule" }));

        var cs = csOutput.ToString();
        Assert.True(cs.Contains(" FooBAsync(", StringComparison.Ordinal), cs);
        Assert.Single(cs.Split('\n'), l => l.Contains(" FooBAsync(", StringComparison.Ordinal) && l.Contains("public static", StringComparison.Ordinal));
    }

    [Fact]
    public void Emit_CompletionHandlerExtension_StaticAndInstanceOverloads_ClaimOneCSharpSignature()
    {
        // Both are static methods of the extension class: the instance `load(completion:)` is
        // `LoadAsync(this OrigType, CancellationToken)` and the static `load(target: OrigType,
        // completion:)` would be `LoadAsync(OrigType, CancellationToken)`, one C# signature.
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, classDecl, conductor, env) = CreateSetupWithSwiftCapture();
        classDecl.Methods.Add(CompletionMethod("load", "() -> ()", moduleDecl, classDecl));
        var staticLoad = CompletionMethod("load", "(Swift.Int32) -> ()", moduleDecl, classDecl);
        staticLoad.MethodType = MethodType.Static;
        staticLoad.CSSignature.Insert(1, Argument("target", "OrigModule.OrigType", moduleDecl));
        classDecl.Methods.Add(staticLoad);
        var ctx = new ModuleEmissionContext { ResolvedNamespace = "TestModule" };

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger, ThreadContext(ctx));

        var cs = csOutput.ToString();
        Assert.True(2 == cs.Split('\n').Count(l => l.Contains(" Load(", StringComparison.Ordinal) && l.Contains("public static", StringComparison.Ordinal)), cs);
        Assert.Single(cs.Split('\n'), l => l.Contains(" LoadAsync(", StringComparison.Ordinal));
    }

    [Fact]
    public void Emit_CompletionHandlerExtension_YieldsTheNameToADeclaredMember()
    {
        // `func confirmAsync(...)` declared beside the completion handler owns `ConfirmAsync`.
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, classDecl, conductor, env) = CreateSetupWithSwiftCapture();
        classDecl.Methods.Add(CompletionMethod("confirm", "() -> ()", moduleDecl, classDecl));
        classDecl.Methods.Add(CreateMethodDecl("confirmAsync", "TestModule", classDecl));
        var ctx = new ModuleEmissionContext { ResolvedNamespace = "TestModule" };

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger, ThreadContext(ctx));

        var cs = csOutput.ToString();
        Assert.Contains("void Confirm(this", cs);
        Assert.DoesNotContain("async global::System.Threading.Tasks.Task ConfirmAsync(", cs);
    }

    [Fact]
    public void Emit_NonEscapingClosureExtension_GetsNoTaskOverload()
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, classDecl, conductor, env) = CreateSetupWithSwiftCapture();
        classDecl.Methods.Add(CompletionMethod("confirm", "() -> ()", moduleDecl, classDecl, escaping: false));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
            ThreadContext(new ModuleEmissionContext()));

        Assert.DoesNotContain("ConfirmAsync(", csOutput.ToString());
    }

    private static MethodDecl CompletionMethod(string name, string printedClosure, ModuleDecl moduleDecl, ClassDecl owner,
        bool escaping = true)
    {
        var closure = Assert.IsType<ClosureTypeSpec>(TypeSpecParser.Parse(printedClosure));
        if (escaping)
            closure.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = CreateMethodDecl(name, "TestModule", owner);
        method.CSSignature.Add(Argument("outcome", "Swift.Int32", moduleDecl) with { Name = "completion", PrivateName = "completion", SwiftTypeSpec = closure });
        return method;
    }

    private static TypeHandlerContext ThreadContext(ModuleEmissionContext emissionContext) =>
        new(PInvokeHelperContext: null,
            DeferredPInvokeHelperContexts: new List<PInvokeHelperContext>(),
            PropertyRenames: null,
            EmissionContext: emissionContext);

    #endregion

    #region Emit / EmitStruct: absent-Apple surface ingress withdrawal

    // A cross-module extension whose signature references an Apple-framework type absent from the
    // .NET binding surface (e.g. a date library's `Date.dateAtStartOf(_: Calendar.Component)`, whose
    // Foundation.Calendar.Component flattens to a phantom Foundation.CalendarComponent). The coarse
    // ClassifyParameterType classifier treats any Foundation type as a marshalable ObjC-class
    // pointer, so pre-fix the emitter printed a `Foundation.CalendarComponent` parameter reference
    // that dangles as CS0234. The surface-authoritative ingress gate must withdraw the member — a
    // structured skip row AND a tombstone — rather than leak the phantom type or drop it silently.

    [Fact]
    public void EmitStruct_MethodWithAbsentAppleParam_WithdrawnAndReported()
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: false);
        RegisterAbsentAppleType(env.TypeDatabase);
        structDecl.Methods.Add(CreateMethodWithAbsentAppleParam("dateAtStartOf", "TestModule", structDecl));

        ReportCollector.Reset();
        ReportCollector.Start(moduleDecl);
        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        var result = csOutput.ToString();
        // The phantom Apple type is never referenced ...
        Assert.DoesNotContain("Foundation.CalendarComponent", result);
        // ... the lone member was withdrawn, so the empty shell rolls back ...
        Assert.DoesNotContain("public static partial class", result);
        // ... and the withdrawal is reported, not silent.
        Assert.Contains(report!.SkippedItems, s => s.Reason == SkipReason.AbsentFrameworkType);
    }

    // A receiver the cross-module path turns away, and every member it cannot bind, used to leave
    // no trace in the binding report: the module's extension members simply vanished. Each one is
    // now reported against the foreign receiver it extends.

    [Fact]
    public void EmitStruct_ReceiverNotAFrozenValueStruct_ReportsEveryMemberTheModuleAdds()
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: false, requiresMemoryManagement: false);
        structDecl.Methods.Add(CreateMethodDecl("doMath", "TestModule", structDecl));
        structDecl.Methods.Add(CreateMethodDecl("fromOrigin", "OrigModule", structDecl));

        var report = RunReported(moduleDecl, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger));

        Assert.DoesNotContain("OrigPointTestModuleExtensions", csOutput.ToString());
        var row = Assert.Single(report.SkippedItems);
        Assert.Equal("doMath", row.Name);
        Assert.Equal(SkipReason.UnsupportedSignature, row.Reason);
        Assert.Contains("OrigModule.OrigPoint", row.Details);
    }

    [Fact]
    public void EmitStruct_MemberTheGatesDecline_ReportedAndSurvivorBound()
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: false);
        var mutating = CreateMethodDecl("shift", "TestModule", structDecl);
        mutating.IsMutating = true;
        structDecl.Methods.Add(mutating);
        structDecl.Methods.Add(CreateMethodDecl("doMath", "TestModule", structDecl));

        var report = RunReported(moduleDecl, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger));

        Assert.Contains("DoMath", csOutput.ToString());
        var row = Assert.Single(report.SkippedItems);
        Assert.Equal("shift", row.Name);
        Assert.Equal(SkipReason.UnsupportedSignature, row.Reason);
    }

    [Fact]
    public void Emit_GatedMethodAndInitializerOnClassReceiver_EachReported()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();
        var generic = CreateMethodDecl("doWork", "TestModule", classDecl);
        generic.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "T", new(), new()));
        classDecl.Methods.Add(generic);
        var initializer = CreateMethodDecl("init", "TestModule", classDecl);
        initializer.IsConstructor = true;
        classDecl.Methods.Add(initializer);

        var report = RunReported(moduleDecl, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger));

        Assert.DoesNotContain("DoWork", csOutput.ToString());
        Assert.Equal(2, report.SkippedItems.Count);
        Assert.All(report.SkippedItems, r => Assert.Equal(SkipReason.UnsupportedSignature, r.Reason));
        Assert.Contains(report.SkippedItems, r => r.Name == "doWork");
        Assert.Contains(report.SkippedItems, r => r.Details!.Contains("initializers", System.StringComparison.Ordinal));
    }

    // Two members this module adds that Swift tells apart by label alone project onto one C#
    // extension signature. The first keeps the name it always had; the second is named by its
    // labels, as a colliding overload on a type's own body is, and neither is dropped.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Emit_LabelOnlyOverloads_SecondIsNamedByItsLabels(bool structReceiver)
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, receiver, conductor, env) = CreateReceiverSetup(structReceiver);
        receiver.Methods.Add(IntMethod("shifted", "up", receiver, "$s10TestModule7shifted2upS2i_tF"));
        receiver.Methods.Add(IntMethod("shifted", "down", receiver, "$s10TestModule7shifted4downS2i_tF"));

        var report = RunReported(moduleDecl, () => EmitReceiver(csWriter, swiftWriter, receiver, moduleDecl, conductor, env));

        var output = csOutput.ToString();
        Assert.Contains(" Shifted(this ", output);
        Assert.Contains(" ShiftedDown(this ", output);
        Assert.Empty(report.SkippedItems);
        var rename = Assert.Single(report.OverloadRenames);
        Assert.Equal(nameof(OverloadNameOutcome.LabelDerived), rename.Scheme);
        Assert.Equal("Shifted", rename.NaturalName);
        Assert.Equal("ShiftedDown", rename.EmittedName);
    }

    // A rename never takes the name another member of the class emits under by its own name:
    // `shiftedDown(_:)` keeps `ShiftedDown`, and `shifted(down:)` is named by its parameter types
    // instead, so a call to `ShiftedDown` keeps reaching `shiftedDown(_:)`.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Emit_LabelRename_LeavesAnotherMembersOwnNameToIt(bool structReceiver)
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, receiver, conductor, env) = CreateReceiverSetup(structReceiver);
        receiver.Methods.Add(IntMethod("shifted", "up", receiver, "$s10TestModule7shifted2upS2i_tF"));
        receiver.Methods.Add(IntMethod("shifted", "down", receiver, "$s10TestModule7shifted4downS2i_tF"));
        receiver.Methods.Add(UnlabeledIntMethod("shiftedDown", receiver, "$s10TestModule11shiftedDownyS2iF"));
        var emissionContext = new ModuleEmissionContext();

        var report = RunReported(moduleDecl, () => CrossModuleExtensionEmitter.Emit(
            csWriter, swiftWriter, receiver, moduleDecl, conductor, env, Logger, ThreadContext(emissionContext)));

        var output = csOutput.ToString();
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(output, @" ShiftedDown\(this "));
        var shiftedDown = Assert.Single(emissionContext.ApiManifestEntries, e => e.Key.Contains(".ShiftedDown(", StringComparison.Ordinal));
        Assert.Contains("shiftedDown", shiftedDown.Value, StringComparison.Ordinal);
        var rename = Assert.Single(report.OverloadRenames);
        Assert.StartsWith("shifted(down:", rename.SwiftSignature, StringComparison.Ordinal);
        Assert.Equal(nameof(OverloadNameOutcome.TypeDerived), rename.Scheme);
        Assert.Contains($" {rename.EmittedName}(this ", output, StringComparison.Ordinal);
        Assert.Empty(report.SkippedItems);
    }

    // A member spelled like a rename over different parameter types does not hold the renamed
    // signature, so the rename goes ahead: `shifted(down: Int)` is `ShiftedDown(int)` beside
    // `shiftedDown(_: Double)`'s `ShiftedDown(double)`.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Emit_LabelRename_BesideAMemberOfItsNameOverOtherTypes_GoesAhead(bool structReceiver)
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, receiver, conductor, env) = CreateReceiverSetup(structReceiver);
        receiver.Methods.Add(IntMethod("shifted", "up", receiver, "$s10TestModule7shifted2upS2i_tF"));
        receiver.Methods.Add(IntMethod("shifted", "down", receiver, "$s10TestModule7shifted4downS2i_tF"));
        var overDouble = UnlabeledIntMethod("shiftedDown", receiver, "$s10TestModule11shiftedDownySiSdF");
        overDouble.CSSignature[1].SwiftTypeSpec = new NamedTypeSpec("Swift.Double");
        receiver.Methods.Add(overDouble);

        var report = RunReported(moduleDecl, () => EmitReceiver(csWriter, swiftWriter, receiver, moduleDecl, conductor, env));

        var output = csOutput.ToString();
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(output, @" ShiftedDown\(this ").Count);
        var rename = Assert.Single(report.OverloadRenames);
        Assert.Equal(nameof(OverloadNameOutcome.LabelDerived), rename.Scheme);
        Assert.Equal("ShiftedDown", rename.EmittedName);
        Assert.Empty(report.SkippedItems);
    }

    // Optionality alone may not tell two C# signatures apart (a nullable reference annotation does
    // not), so a member over the same parameter types up to optionality still keeps its own name:
    // `shifted(down:)` over a closure taking a node does not take `ShiftedDown` from
    // `shiftedDown(_:)` over a closure taking an optional node (`Action<OtherNode>` and
    // `Action<OtherNode?>` are one C# parameter type).
    [Fact]
    public void Emit_LabelRename_LeavesTheNameOfAMemberOverOptionalTypes()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, receiver, conductor, env) = CreateReceiverSetup(structReceiver: false);
        var otherModule = new ModuleTypeDatabase("OtherModule", "/tmp/OtherModule.dylib");
        otherModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("OtherModule.OtherNode"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("OtherModule", "OtherNode"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OtherModule.OtherNode"),
                MetadataAccessor = "$s11OtherModule9OtherNodeCMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class
            });
        ((TypeDatabase)env.TypeDatabase).AddModuleDatabase(otherModule);
        MethodDecl OverNodeClosure(string name, string label, bool optional, string mangledName)
        {
            var method = IntMethod(name, label, receiver, mangledName);
            TypeSpec node = new NamedTypeSpec("OtherModule.OtherNode");
            if (optional)
                node = new NamedTypeSpec("Swift.Optional", node);
            method.CSSignature[1] = method.CSSignature[1] with
            {
                SwiftTypeSpec = new ClosureTypeSpec(new TupleTypeSpec(node), TupleTypeSpec.Empty),
            };
            return method;
        }
        receiver.Methods.Add(OverNodeClosure("shifted", "up", optional: false, "$s10TestModule7shifted2upyy05OtherB04NodeCc_tF"));
        receiver.Methods.Add(OverNodeClosure("shifted", "down", optional: false, "$s10TestModule7shifted4downyy05OtherB04NodeCc_tF"));
        var overOptional = OverNodeClosure("shiftedDown", "value", optional: true, "$s10TestModule11shiftedDownyy05OtherB04NodeCSgcF");
        overOptional.CSSignature[1] = overOptional.CSSignature[1] with { Name = string.Empty };
        receiver.Methods.Add(overOptional);
        Assert.NotNull(CrossModuleExtensionEmitter.ClaimedParameterTypes(overOptional, env.TypeDatabase));

        var report = RunReported(moduleDecl, () => EmitReceiver(csWriter, swiftWriter, receiver, moduleDecl, conductor, env));

        var rename = Assert.Single(report.OverloadRenames);
        Assert.StartsWith("shifted(down:", rename.SwiftSignature, StringComparison.Ordinal);
        Assert.NotEqual("ShiftedDown", rename.EmittedName);
    }

    // A member whose parameters have no C# projection is never emitted, so it holds no name: it
    // does not keep `shifted(down:)` from the label-derived `ShiftedDown`.
    [Fact]
    public void Emit_LabelRename_TakesTheNameOfAMemberThatCannotProject()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, receiver, conductor, env) = CreateReceiverSetup(structReceiver: false);
        receiver.Methods.Add(IntMethod("shifted", "up", receiver, "$s10TestModule7shifted2upS2i_tF"));
        receiver.Methods.Add(IntMethod("shifted", "down", receiver, "$s10TestModule7shifted4downS2i_tF"));
        var unbindable = UnlabeledIntMethod("shiftedDown", receiver, "$s10TestModule11shiftedDownyAA10UnbindableVF");
        unbindable.CSSignature[1].SwiftTypeSpec = new NamedTypeSpec("ElsewhereModule.Unbindable");
        receiver.Methods.Add(unbindable);
        Assert.Null(CrossModuleExtensionEmitter.ClaimedParameterTypes(unbindable, env.TypeDatabase));

        var report = RunReported(moduleDecl, () => EmitReceiver(csWriter, swiftWriter, receiver, moduleDecl, conductor, env));

        var rename = Assert.Single(report.OverloadRenames);
        Assert.StartsWith("shifted(down:", rename.SwiftSignature, StringComparison.Ordinal);
        Assert.Equal("ShiftedDown", rename.EmittedName);
    }

    // The reservation compares parameters as the C# signature declares them, the key the claims
    // themselves use: `@escaping` and the closure's spelling are not part of `Action<int>`, so
    // `go(with:)` over a non-escaping closure does not take `GoWith` from `goWith(_:)` over an
    // escaping one, and a call to `GoWith` keeps reaching `goWith(_:)`.
    [Fact]
    public void Emit_LabelRename_LeavesTheNameOfAMemberOverAnEscapingClosure()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, receiver, conductor, env) = CreateReceiverSetup(structReceiver: false);
        receiver.Methods.Add(ClosureMethod("go", "by", escaping: false, receiver, "$s10TestModule2go2byySiys5Int32Vc_tF"));
        receiver.Methods.Add(ClosureMethod("go", "with", escaping: false, receiver, "$s10TestModule2go4withySiys5Int32Vc_tF"));
        var goWithMethod = ClosureMethod("goWith", "body", escaping: true, receiver, "$s10TestModule6goWithySiys5Int32VcF");
        goWithMethod.CSSignature[1] = goWithMethod.CSSignature[1] with { Name = string.Empty };
        receiver.Methods.Add(goWithMethod);
        var emissionContext = new ModuleEmissionContext();

        var report = RunReported(moduleDecl, () => CrossModuleExtensionEmitter.Emit(
            csWriter, swiftWriter, receiver, moduleDecl, conductor, env, Logger, ThreadContext(emissionContext)));

        var goWith = Assert.Single(emissionContext.ApiManifestEntries, e => e.Key.Contains(".GoWith(", StringComparison.Ordinal));
        Assert.Contains("goWith", goWith.Value, StringComparison.Ordinal);
        var rename = Assert.Single(report.OverloadRenames);
        Assert.StartsWith("go(with:", rename.SwiftSignature, StringComparison.Ordinal);
        Assert.NotEqual("GoWith", rename.EmittedName);
        Assert.Contains($" {rename.EmittedName}(this ", csOutput.ToString(), StringComparison.Ordinal);
        Assert.Empty(report.SkippedItems);
    }

    // A member named with a Swift keyword reaches the model as `_switch` (its C# spelling), with
    // the Swift name kept beside it. The wrapper must call the Swift member, `switch`, escaped.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Emit_KeywordNamedMember_CallsTheSwiftName(bool structReceiver, bool isAsync)
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, receiver, conductor, env) = CreateReceiverSetup(structReceiver);
        receiver.Methods.Add(UnlabeledIntMethod("_switch", receiver, "$s10TestModule6switchyS2iF") with
        {
            OriginalSwiftName = "switch",
            IsAsync = isAsync,
        });

        var report = RunReported(moduleDecl, () => CrossModuleExtensionEmitter.Emit(
            csWriter, swiftWriter, receiver, moduleDecl, conductor, env, Logger, ThreadContext(new ModuleEmissionContext())));

        var swift = swiftWriter.WrittenText;
        Assert.Contains(".`switch`(", swift, StringComparison.Ordinal);
        Assert.DoesNotContain("._switch(", swift, StringComparison.Ordinal);
        Assert.Empty(report.SkippedItems);
    }

    /// <summary><c>{name}({label}: (Int32) -> Void) -> Int</c>, the closure escaping or not.</summary>
    private static MethodDecl ClosureMethod(string name, string label, bool escaping, TypeDecl receiver, string mangledName)
    {
        var method = IntMethod(name, label, receiver, mangledName);
        var closure = new ClosureTypeSpec(new TupleTypeSpec(new NamedTypeSpec("Swift.Int32")), TupleTypeSpec.Empty);
        if (escaping)
            closure.Attributes.Add(new TypeSpecAttribute("escaping"));
        method.CSSignature[1] = method.CSSignature[1] with { SwiftTypeSpec = closure };
        return method;
    }

    // An async member's C# method takes a trailing CancellationToken, so a synchronous
    // `fooAsync(_:)` over the same parameters declares a different method and both keep their name.
    [Fact]
    public void Emit_AsyncMemberAndSyncMemberSpelledWithItsSuffix_BothKeepTheirName()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, receiver, conductor, env) = CreateReceiverSetup(structReceiver: false);
        receiver.Methods.Add(UnlabeledIntMethod("load", receiver, "$s10TestModule4loadyS2iYaF") with { IsAsync = true });
        receiver.Methods.Add(UnlabeledIntMethod("loadAsync", receiver, "$s10TestModule9loadAsyncyS2iF"));

        var report = RunReported(moduleDecl, () => CrossModuleExtensionEmitter.Emit(
            csWriter, swiftWriter, receiver, moduleDecl, conductor, env, Logger, ThreadContext(new ModuleEmissionContext())));

        var output = csOutput.ToString();
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(output, @" LoadAsync\(this ").Count);
        Assert.Empty(report.OverloadRenames);
        Assert.Empty(report.SkippedItems);
    }

    // The overload ledger records the names this class declares. An async member spelled with an
    // `async` prefix keeps it here (`AsyncLoadAsync`), and its renamed sibling is recorded as the
    // name it was emitted under.
    [Fact]
    public void Emit_AsyncLabelRename_RecordsTheNamesTheClassDeclares()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, receiver, conductor, env) = CreateReceiverSetup(structReceiver: false);
        receiver.Methods.Add(IntMethod("asyncLoad", "from", receiver, "$s10TestModule9asyncLoad4fromS2i_tYaF") with { IsAsync = true });
        receiver.Methods.Add(IntMethod("asyncLoad", "to", receiver, "$s10TestModule9asyncLoad2toS2i_tYaF") with { IsAsync = true });

        var report = RunReported(moduleDecl, () => CrossModuleExtensionEmitter.Emit(
            csWriter, swiftWriter, receiver, moduleDecl, conductor, env, Logger, ThreadContext(new ModuleEmissionContext())));

        var output = csOutput.ToString();
        var rename = Assert.Single(report.OverloadRenames);
        Assert.Contains($" {rename.NaturalName}(this ", output, StringComparison.Ordinal);
        Assert.Contains($" {rename.EmittedName}(this ", output, StringComparison.Ordinal);
        Assert.Equal("AsyncLoadAsync", rename.NaturalName);
    }

    // A throwing member and a plain one take different native routes, but they declare the same C#
    // method when their parameters project alike, so they are named apart too.
    [Fact]
    public void Emit_ThrowingAndPlainOverloadOfOneSignature_AreNamedApart()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, receiver, conductor, env) = CreateReceiverSetup(structReceiver: false);
        receiver.Methods.Add(IntMethod("scored", "base", receiver, "$s10TestModule6scored4baseS2i_tKF") with { Throws = true });
        receiver.Methods.Add(IntMethod("scored", "bonus", receiver, "$s10TestModule6scored5bonusS2i_tF"));

        var report = RunReported(moduleDecl, () => EmitReceiver(csWriter, swiftWriter, receiver, moduleDecl, conductor, env));

        var output = csOutput.ToString();
        Assert.Contains(" Scored(this ", output);
        Assert.Contains(" ScoredBonus(this ", output);
        Assert.Empty(report.SkippedItems);
    }

    // Two members that differ only by return type cannot both be called from C#, and a name the
    // labels or parameter types do not justify would hide that they are the same call. The second is
    // withheld with a row naming the member that holds the signature.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Emit_OverloadsDifferingOnlyByReturnType_SecondWithheldWithADuplicateSignatureRow(bool structReceiver)
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, receiver, conductor, env) = CreateReceiverSetup(structReceiver);
        receiver.Methods.Add(IntMethod("measure", "value", receiver, "$s10TestModule7measure5valueS2i_tF"));
        var asDouble = IntMethod("measure", "value", receiver, "$s10TestModule7measure5valueSdSi_tF");
        asDouble.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec("Swift.Double");
        receiver.Methods.Add(asDouble);

        var report = RunReported(moduleDecl, () => EmitReceiver(csWriter, swiftWriter, receiver, moduleDecl, conductor, env));

        var output = csOutput.ToString();
        Assert.Contains(" Measure(this ", output);
        Assert.DoesNotContain("MeasureValue", output);
        var row = Assert.Single(report.SkippedItems);
        Assert.Equal("measure", row.Name);
        Assert.Equal(SkipReason.DuplicateSignature, row.Reason);
        Assert.Contains("'measure(value:) -> Swift.Double' would declare", row.Details);
        Assert.DoesNotContain("$s10TestModule7measure5valueSdSi_tF", output); // no P/Invoke nothing calls
        Assert.Contains("'measure(value:) -> Swift.Int", row.Details);
        Assert.Empty(report.OverloadRenames);
    }

    // A method spelled like a property getter this path declares lands on the getter's signature;
    // nothing about the method names it apart, so it is withheld naming the property.
    [Fact]
    public void Emit_MethodOnAPropertyGettersSignature_WithheldNamingTheProperty()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();
        var getterMethod = CreateMethodDecl("get_score", "TestModule", classDecl, mangledName: "$s10TestModule5score_getter");
        getterMethod.IsAccessor = true;
        classDecl.Properties.Add(new PropertyDecl
        {
            Name = "score",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = classDecl,
            ModuleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule"),
        });
        var getter = CreateMethodDecl("getScore", "TestModule", classDecl, "$s10TestModule8getScoreSiyF");
        getter.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec("Swift.Int");
        classDecl.Methods.Add(getter);

        var report = RunReported(moduleDecl, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger));

        Assert.DoesNotContain("$s10TestModule8getScoreSiyF", csOutput.ToString()); // no P/Invoke nothing calls
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(csOutput.ToString(), @" GetScore\(this "));
        var row = Assert.Single(report.SkippedItems);
        Assert.Equal("getScore", row.Name);
        Assert.Equal(SkipReason.DuplicateSignature, row.Reason);
        Assert.Contains("'score' already declares", row.Details);
    }

    private static (CSharpWriter csWriter, SwiftWriter swiftWriter, StringWriter csOutput, ModuleDecl moduleDecl,
        TypeDecl receiver, Conductor conductor, MethodEnvironment env) CreateReceiverSetup(bool structReceiver)
    {
        if (structReceiver)
        {
            var (csWriter, swiftWriter, csOutput, _, moduleDecl, structDecl, conductor, env)
                = CreateStructSetup(frozen: true, requiresMemoryManagement: false);
            return (csWriter, swiftWriter, csOutput, moduleDecl, structDecl, conductor, env);
        }
        var (cw, sw, co, md, cd, c, e) = CreateSetup();
        return (cw, sw, co, md, cd, c, e);
    }

    private static void EmitReceiver(CSharpWriter csWriter, SwiftWriter swiftWriter, TypeDecl receiver,
        ModuleDecl moduleDecl, Conductor conductor, MethodEnvironment env)
        => CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, receiver, moduleDecl, conductor, env, Logger);

    private static MethodDecl IntMethod(string name, string label, TypeDecl receiver, string mangledName)
        => CreateMethodDeclWithIntParam(name, "TestModule", receiver, label) with { MangledName = mangledName };

    /// <summary><c>{name}(_ value: Int) -> Int</c>.</summary>
    private static MethodDecl UnlabeledIntMethod(string name, TypeDecl receiver, string mangledName)
    {
        var method = IntMethod(name, "value", receiver, mangledName);
        method.CSSignature[1] = method.CSSignature[1] with { Name = string.Empty };
        return method;
    }

    [Fact]
    public void EmitStruct_DuplicateAbiEntryOfABoundMember_NotReported()
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: false);
        structDecl.Methods.Add(CreateMethodDecl("doMath", "TestModule", structDecl));
        structDecl.Methods.Add(CreateMethodDecl("doMath", "TestModule", structDecl));

        var report = RunReported(moduleDecl, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger));

        Assert.Contains("DoMath", csOutput.ToString());
        Assert.Empty(report.SkippedItems);
    }

    [Fact]
    public void EmitStruct_SubscriptTheModuleAdds_Reported()
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: false);
        structDecl.Methods.Add(CreateMethodDecl("doMath", "TestModule", structDecl));
        structDecl.Subscripts.Add(new SubscriptDecl
        {
            Name = "subscript",
            ReturnTypeSpec = new NamedTypeSpec("Swift.Int32"),
            IndexParameters = new List<ArgumentDecl>(),
            IsStatic = false,
            Accessors = new List<AccessorDecl>(),
            MangledName = "$s10TestModule9OrigPointVys5Int32VSicig",
            ParentDecl = structDecl,
            ModuleDecl = moduleDecl,
        });

        var report = RunReported(moduleDecl, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger));

        Assert.Contains("DoMath", csOutput.ToString());
        var row = Assert.Single(report.SkippedItems);
        Assert.Equal(BindingItemKind.Subscript, row.Kind);
        Assert.Equal(SkipReason.UnsupportedSignature, row.Reason);
    }

    [Fact]
    public void EmitStruct_NestedTypeOnATurnedAwayReceiver_ReportedAsAMemberNotASkippedType()
    {
        var (csWriter, swiftWriter, _, _, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: false, requiresMemoryManagement: false);
        var nested = new StructDecl
        {
            Name = "Tag",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigPoint.Tag"),
            MangledName = "$s10TestModule9OrigPointV3TagV",
            MetadataAccessor = "$s10TestModule9OrigPointV3TagVMa",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = structDecl,
            ModuleDecl = moduleDecl,
            IsFrozen = true,
        };
        structDecl.Types.Add(nested);

        ReportCollector.Reset();
        ReportCollector.Start(moduleDecl);
        try
        {
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);
            // The skipped-type set feeds signature validation; a member elsewhere naming Tag must not be
            // turned away because its declaring extension was.
            var report = ReportCollector.Complete()!;
            Assert.Equal(0, report.SkippedTypes);
            var row = Assert.Single(report.SkippedItems);
            Assert.Equal(BindingItemKind.Type, row.Kind);
            Assert.Equal("Tag", row.Name);
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    [Fact]
    public void Emit_MemberTheInterfacePrePassBound_NotReportedAndTheRestReported()
    {
        var (csWriter, swiftWriter, _, moduleDecl, classDecl, conductor, env) = CreateSetup();
        // Both paths decline this one (the ABI path for its mutating flag); the pre-pass bound it.
        var bound = CreateMethodDecl("doWork", "TestModule", classDecl);
        bound.IsMutating = true;
        classDecl.Methods.Add(bound);
        // Overloads of the same name the pre-pass did not bind keep their rows: a generic one of
        // the same arity, which the pre-pass never binds, and one taking a parameter.
        var generic = CreateMethodDecl("doWork", "TestModule", classDecl, mangledName: "$s10TestModule6doWorkyyxlF");
        generic.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "T", new(), new()));
        classDecl.Methods.Add(generic);
        var overload = CreateMethodDecl("doWork", "TestModule", classDecl, mangledName: "$s10TestModule6doWorkyySiF");
        overload.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "T", new(), new()));
        overload.CSSignature.Add(new ArgumentDecl
        {
            Name = "count",
            PrivateName = "count",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl,
        });
        classDecl.Methods.Add(overload);
        classDecl.Subscripts.Add(new SubscriptDecl
        {
            Name = "subscript",
            ReturnTypeSpec = new NamedTypeSpec("Swift.Int32"),
            IndexParameters = new List<ArgumentDecl>(),
            IsStatic = false,
            Accessors = new List<AccessorDecl>(),
            MangledName = "$s10TestModule8OrigTypeCys5Int32VSicig",
            ParentDecl = classDecl,
            ModuleDecl = moduleDecl,
        });
        // The interface pre-pass bound doWork() on this receiver from the interface text.
        var emissionContext = new ModuleEmissionContext();
        PrePassBound(emissionContext, "doWork", "doWork()", "public func doWork()");

        var report = RunSettled(moduleDecl, emissionContext, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
                ThreadContext(emissionContext)));

        Assert.Equal(3, report.SkippedItems.Count);
        Assert.Contains(report.SkippedItems, r => r.Kind == BindingItemKind.Subscript);
        Assert.Equal(2, report.SkippedItems.Count(r => r.Kind == BindingItemKind.Method && r.Name == "doWork"));
    }

    /// <summary>
    /// Overloads the pre-pass did not bind keep their rows when they share a name and an arity with
    /// the one it bound: other labels, other parameter types, another return type, staticness,
    /// async-ness or genericity name another member. The one it bound has no row.
    /// </summary>
    [Theory]
    [InlineData("labels", 1)]
    [InlineData("parameter type", 1)]
    [InlineData("return type", 1)]
    [InlineData("static", 1)]
    [InlineData("async", 1)]
    [InlineData("generic", 1)]
    [InlineData("same member", 0)]
    public void Emit_OverloadOfAMemberThePrePassBound_KeepsItsRow(string differsBy, int expectedRows)
    {
        var (csWriter, swiftWriter, _, moduleDecl, classDecl, conductor, env) = CreateSetup();
        moduleDecl.Types.Add(classDecl);
        // The ABI lists move(to: Swift.Int32) -> Swift.Int32 (or a variant of it), mutating, so
        // the cross-module path declines it.
        var declined = CreateMethodDecl("move", "TestModule", classDecl, mangledName: "$s10TestModule4moveys5Int32VAEF");
        declined.IsMutating = true;
        declined.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec(differsBy == "return type" ? "Swift.String" : "Swift.Int32");
        declined.CSSignature.Add(Argument(differsBy == "labels" ? "by" : "to",
            differsBy == "parameter type" ? "Swift.Double" : "Swift.Int32", moduleDecl));
        if (differsBy == "static")
            declined.MethodType = MethodType.Static;
        if (differsBy == "async")
            declined.IsAsync = true;
        if (differsBy == "generic")
            declined.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "T", new(), new()));
        classDecl.Methods.Add(declined);
        var emissionContext = new ModuleEmissionContext();
        PrePassBound(emissionContext, "move", "move(to:)", "public func move(to point: Swift.Int32) -> Swift.Int32");
        // Types decide between overloads of one shape, so the interface declares the ABI's variant too.
        if (differsBy == "parameter type")
            PrePassDeclined(emissionContext, "move", "move(to:)", "public func move(to point: Swift.Double) -> Swift.Int32");
        if (differsBy == "return type")
            PrePassDeclined(emissionContext, "move", "move(to:)", "public func move(to point: Swift.Int32) -> Swift.String");

        var report = RunSettled(moduleDecl, emissionContext, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
                ThreadContext(emissionContext)));

        Assert.Equal(expectedRows, report.SkippedItems.Count(r => r.Name == "move"));
    }

    /// <summary>
    /// The pre-pass binds a member with a defaulted parameter of an Apple type absent from the .NET
    /// surface by leaving the parameter to Swift. The cross-module path withdraws its ABI entry for
    /// that parameter, and the member, which is bound, has no row.
    /// </summary>
    [Fact]
    public void Emit_AbsentAppleWithdrawalOfAMemberThePrePassBound_HasNoRow()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();
        RegisterAbsentAppleType(env.TypeDatabase);
        classDecl.Methods.Add(CreateMethodDecl("doMath", "TestModule", classDecl));
        classDecl.Methods.Add(CreateMethodWithAbsentAppleParam("dateAtStartOf", "TestModule", classDecl));
        var emissionContext = new ModuleEmissionContext();
        PrePassBound(emissionContext, "dateAtStartOf", "dateAtStartOf(units:)",
            $"public func dateAtStartOf(units: {AbsentAppleTypeName} = .day)");

        var report = RunSettled(moduleDecl, emissionContext, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
                ThreadContext(emissionContext)));

        Assert.DoesNotContain(report.SkippedItems, r => r.Name == "dateAtStartOf");
        // The emitted code is unchanged: the ABI entry still leaves its tombstone.
        Assert.Contains("dateAtStartOf", csOutput.ToString());
    }

    /// <summary>
    /// The absent-Apple withdrawal of a member the pre-pass did not bind keeps its row.
    /// </summary>
    [Fact]
    public void Emit_AbsentAppleWithdrawalTheInterfaceDidNotBind_Reported()
    {
        var (csWriter, swiftWriter, _, moduleDecl, classDecl, conductor, env) = CreateSetup();
        RegisterAbsentAppleType(env.TypeDatabase);
        classDecl.Methods.Add(CreateMethodWithAbsentAppleParam("dateAtStartOf", "TestModule", classDecl));
        var emissionContext = new ModuleEmissionContext();

        var report = RunSettled(moduleDecl, emissionContext, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
                ThreadContext(emissionContext)));

        var row = Assert.Single(report.SkippedItems, r => r.Name == "dateAtStartOf");
        Assert.Equal(SkipReason.AbsentFrameworkType, row.Reason);
    }

    /// <summary>
    /// A member the pre-pass declined on a carried receiver is reported once both paths ran when the
    /// ABI does not list it, and left to the cross-module path when it does.
    /// </summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void Settle_MemberThePrePassDeclined_ReportedOnlyWhenTheAbiDoesNotListIt(bool abiLists, int expectedRows)
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();
        // The parser keeps a carried receiver in the module's type tree.
        moduleDecl.Types.Add(classDecl);
        if (abiLists)
        {
            var listed = CreateMethodDecl("reset", "TestModule", classDecl, mangledName: "$s10TestModule5resetyyFZ");
            listed.MethodType = MethodType.Static;
            classDecl.Methods.Add(listed);
        }
        var emissionContext = new ModuleEmissionContext();
        var member = PrePassMember("reset", "reset()", "public static func reset()");
        member.IsStatic = true;
        emissionContext.AddCarriedPrePassOutcome(new CarriedPrePassOutcome(
            "OrigModule.OrigType", CarriedReceiverRows.IdentityOf(member, env.TypeDatabase, Logger), Bound: false,
            DeclIdFactory.ForForeignExtensionMember("OrigModule.OrigType", member), member,
            SkipReason.UnsupportedSignature, "static members of a foreign extension are not bound yet."));

        var report = RunSettled(moduleDecl, emissionContext, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
                ThreadContext(emissionContext)), env.TypeDatabase);

        Assert.Equal(expectedRows, report.SkippedItems.Count(r => r.Name == "reset"));
        if (abiLists)
            Assert.Contains("Reset", csOutput.ToString());
    }

    [Fact]
    public void Emit_DeclinedMemberOfACarriedReceiver_KeepsItsPlaceInTheReport()
    {
        // The row is decided when the ABI path declines the member, so a row the report receives
        // afterwards (here an ordinary skip) still follows it, as it did before the rows had an owner.
        var (csWriter, swiftWriter, _, moduleDecl, classDecl, conductor, env) = CreateSetup();
        var declined = CreateMethodDecl("doWork", "TestModule", classDecl);
        declined.IsMutating = true;
        classDecl.Methods.Add(declined);
        var later = CreateMethodDecl("later", "TestModule", classDecl);
        var emissionContext = new ModuleEmissionContext();

        var report = RunSettled(moduleDecl, emissionContext, () =>
        {
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
                ThreadContext(emissionContext));
            ReportCollector.RecordMemberSkipped(later, SkipReason.UnsupportedType, "a later row");
        });

        Assert.Equal(new[] { "doWork", "later" }, report.SkippedItems.Select(i => i.Name).ToArray());
    }

    /// <summary>
    /// The ABI folds a generic receiver's parameters into each method's generic signature, so a
    /// method that declares none of its own is the interface's non-generic member: the pre-pass
    /// decline is left to the cross-module path, and a member the pre-pass bound has no ABI row.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Settle_MethodOfAGenericReceiver_MatchesTheInterfaceMember(bool prePassBound)
    {
        var (csWriter, swiftWriter, _, moduleDecl, classDecl, conductor, env) = CreateSetup();
        classDecl.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "Element", new(), new()));
        moduleDecl.Types.Add(classDecl);
        var listed = CreateMethodDecl("reset", "TestModule", classDecl, mangledName: "$s10TestModule5resetyyF");
        listed.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "Element", new(), new()));
        listed.IsMutating = true;
        classDecl.Methods.Add(listed);
        var emissionContext = new ModuleEmissionContext();
        var member = PrePassMember("reset", "reset()", "public func reset()");
        emissionContext.AddCarriedPrePassOutcome(new CarriedPrePassOutcome(
            "OrigModule.OrigType", CarriedReceiverRows.IdentityOf(member, env.TypeDatabase, Logger), prePassBound,
            DeclIdFactory.ForForeignExtensionMember("OrigModule.OrigType", member), member,
            SkipReason.UnsupportedSignature, "declined by the pre-pass."));

        var report = RunSettled(moduleDecl, emissionContext, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
                ThreadContext(emissionContext)), env.TypeDatabase);

        // Bound: neither row. Declined: the cross-module path's row alone.
        Assert.Equal(prePassBound ? 0 : 1, report.SkippedItems.Count(r => r.Name == "reset"));
    }

    /// <summary>
    /// A parameter of type <c>some P</c> is a generic parameter of the method in the ABI, so the
    /// interface member that spells it is generic; a parameter whose label is <c>some</c> is not.
    /// </summary>
    [Theory]
    [InlineData("public func draw(_ content: some SwiftUI.View)", true)]
    [InlineData("public func draw(_ content: Swift.Int)", false)]
    [InlineData("public func draw(some content: Swift.Int)", false)]
    public void IdentityOf_OpaqueParameter_IsGenericLikeItsAbiEntry(string signature, bool generic)
    {
        var member = PrePassMember("draw", "draw(_:)", signature);
        var identity = CarriedReceiverRows.IdentityOf(member, new TypeDatabase(), Logger);
        Assert.Equal(generic, identity.IsGeneric);

        var (_, _, _, moduleDecl, classDecl, _, _) = CreateSetup();
        var abi = CreateMethodDecl("draw", "TestModule", classDecl, mangledName: "$s10TestModule4drawyyxlF");
        abi.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "some View", new(), new()));
        abi.CSSignature.Add(Argument("_", "τ_0_0", moduleDecl));
        Assert.Equal(generic, CarriedReceiverRows.IdentityOf(abi)!.SameMember(identity));
    }

    /// <summary>
    /// Only the parameter types decide genericity: a default value, string literals included,
    /// neither hides a <c>some</c> parameter nor makes one.
    /// </summary>
    [Theory]
    [InlineData("public func render(_ prefix: Swift.String = \")\", _ content: some Swift.BinaryInteger)", true)]
    [InlineData("public func render(_ prefix: Swift.String = \"some value\")", false)]
    [InlineData("public func render(_ body: (Swift.Int) -> Swift.Int, _ content: some Swift.BinaryInteger)", true)]
    [InlineData("public func render(_ count: Swift.Int = max(1, 2), _ name: Swift.String)", false)]
    public void IdentityOf_DefaultValues_DoNotDecideGenericity(string signature, bool generic)
        => Assert.Equal(generic,
            CarriedReceiverRows.IdentityOf(PrePassMember("render", "render(_:_:)", signature), new TypeDatabase(), Logger).IsGeneric);

    /// <summary>
    /// A method of a generic receiver that takes the receiver's parameter names it as its
    /// declaration does, so a concrete overload of the same labels stays another member.
    /// </summary>
    [Theory]
    [InlineData("public func attach(_ value: Swift.Int)", false)]
    [InlineData("public func attach(_ value: Root)", true)]
    public void IdentityOf_ReceiverGenericParameter_ComparesByItsName(string signature, bool same)
    {
        var (_, _, _, moduleDecl, classDecl, _, _) = CreateSetup();
        classDecl.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "Root", new(), new()));
        var abi = CreateMethodDecl("attach", "TestModule", classDecl, mangledName: "$s10TestModule6attachyyxF");
        abi.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "Root", new(), new()));
        abi.CSSignature.Add(Argument("_", "τ_0_0", moduleDecl));

        var interfaceMember = CarriedReceiverRows.IdentityOf(
            PrePassMember("attach", "attach(_:)", signature), new TypeDatabase(), Logger);

        Assert.Equal(same, CarriedReceiverRows.IdentityOf(abi)!.SameMember(interfaceMember));
    }

    /// <summary>
    /// The interface may spell a type through a typealias the ABI resolves. A member each side
    /// declares once under one name, labels and flags is the same member whatever its types read:
    /// the pre-pass decline is left to the ABI path, and the pre-pass binding stands for the ABI's.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Settle_MemberWhoseTypesEachSideSpellsDifferently_IsOneMember(bool prePassBound)
    {
        var (csWriter, swiftWriter, _, moduleDecl, classDecl, conductor, env) = CreateSetup();
        moduleDecl.Types.Add(classDecl);
        var listed = CreateMethodDecl("generate", "TestModule", classDecl, mangledName: "$s10TestModule8generateyySo6UIFontCF");
        listed.CSSignature.Add(Argument("font", "UIKit.UIFont", moduleDecl));
        listed.IsMutating = true;
        classDecl.Methods.Add(listed);
        var emissionContext = new ModuleEmissionContext();
        var member = PrePassMember("generate", "generate(font:)", "public func generate(font: OrigModule.OrigType.Font)");
        emissionContext.AddCarriedPrePassOutcome(new CarriedPrePassOutcome(
            "OrigModule.OrigType", CarriedReceiverRows.IdentityOf(member, env.TypeDatabase, Logger), prePassBound,
            DeclIdFactory.ForForeignExtensionMember("OrigModule.OrigType", member), member,
            SkipReason.UnsupportedSignature, "declined by the pre-pass."));

        var report = RunSettled(moduleDecl, emissionContext, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
                ThreadContext(emissionContext)), env.TypeDatabase);

        // Bound: neither row. Declined: the cross-module path's row alone.
        Assert.Equal(prePassBound ? 0 : 1, report.SkippedItems.Count(r => r.Name == "generate"));
    }

    /// <summary>
    /// An internal overload the ABI lists (<c>@usableFromInline internal</c>) is not the public member the
    /// interface declares, even when each side lists one member of that shape: the cross-module path
    /// writes no row for it, so the public member's pre-pass decline is its only row.
    /// </summary>
    [Fact]
    public void Settle_PublicMemberWhoseOnlyAbiSiblingIsInternal_KeepsItsRow()
    {
        var (csWriter, swiftWriter, _, moduleDecl, classDecl, conductor, env) = CreateSetup();
        moduleDecl.Types.Add(classDecl);
        var listed = CreateMethodDecl("f", "TestModule", classDecl, mangledName: "$s10TestModule1f1xys5Int32V_ADt_tF");
        listed.CSSignature.Add(Argument("x", TypeSpecParser.Parse("(Swift.Int32, Swift.Int32)")!, moduleDecl));
        listed.IsModuleInternal = true;
        classDecl.Methods.Add(listed);
        var emissionContext = new ModuleEmissionContext();
        PrePassDeclined(emissionContext, "f", "f(x:)", "@_alwaysEmitIntoClient public func f(x: Swift.Int32)");

        var report = RunSettled(moduleDecl, emissionContext, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
                ThreadContext(emissionContext)));

        Assert.Single(report.SkippedItems, r => r.Name == "f");
    }

    /// <summary>
    /// Two public overloads of one shape, one the interface reader declined and another the ABI lists
    /// with a parameter type no typealias can explain (a tuple where the interface names a known
    /// type), are two members: each keeps its row, however many of that shape each side lists.
    /// </summary>
    [Fact]
    public void Settle_SameShapeOverloadsWhoseTypesCannotBeOneSpelling_EachKeepARow()
    {
        var (csWriter, swiftWriter, _, moduleDecl, classDecl, conductor, env) = CreateSetup();
        moduleDecl.Types.Add(classDecl);
        var listed = CreateMethodDecl("f", "TestModule", classDecl, mangledName: "$s10TestModule1f1xys5Int32V_ADt_tFZ");
        listed.CSSignature.Add(Argument("x", TypeSpecParser.Parse("(Swift.Int32, Swift.Int32)")!, moduleDecl));
        listed.MethodType = MethodType.Static;
        classDecl.Methods.Add(listed);
        var emissionContext = new ModuleEmissionContext();
        var member = PrePassMember("f", "f(x:)", "@_alwaysEmitIntoClient public static func f(x: Swift.Int32)");
        member.IsStatic = true;
        emissionContext.AddCarriedPrePassOutcome(new CarriedPrePassOutcome(
            "OrigModule.OrigType", CarriedReceiverRows.IdentityOf(member, TypeDatabaseKnowingInt32(), Logger), Bound: false,
            DeclIdFactory.ForForeignExtensionMember("OrigModule.OrigType", member), member,
            SkipReason.UnsupportedSignature, "static members of a foreign extension are not bound yet."));

        var report = RunSettled(moduleDecl, emissionContext, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
                ThreadContext(emissionContext)), TypeDatabaseKnowingInt32());

        Assert.Equal(2, report.SkippedItems.Count(r => r.Name == "f"));
    }

    /// <summary>
    /// The pre-pass bound <c>attach(_: Swift.Int)</c> and declined <c>attach(_: TestModule.Int)</c>, an
    /// overload whose type is a local type of the same name; the ABI lists neither. Types that differ
    /// only by module are two members, so the declined one keeps its row.
    /// </summary>
    [Fact]
    public void Settle_DeclinedOverloadWhoseTypeDiffersFromABoundOneOnlyByModule_KeepsItsRow()
    {
        var (csWriter, swiftWriter, _, moduleDecl, classDecl, conductor, env) = CreateSetup();
        moduleDecl.Types.Add(classDecl);
        var emissionContext = new ModuleEmissionContext();
        PrePassBound(emissionContext, "attach", "attach(_:)", "public func attach(_ value: Swift.Int)");
        PrePassDeclined(emissionContext, "attach", "attach(_:)", "public func attach(_ value: TestModule.Int)");

        var report = RunSettled(moduleDecl, emissionContext, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
                ThreadContext(emissionContext)));

        var row = Assert.Single(report.SkippedItems, r => r.Name == "attach");
        Assert.Contains("TestModule.Int", row.DeclId, StringComparison.Ordinal);
    }

    /// <summary>
    /// The ABI lists <c>attach(_: Swift.Int)</c> and an overload of another type, both mutating, so the
    /// cross-module path declines both; the pre-pass bound the <c>Swift.Int</c> one and declined the
    /// other. The other is declined by both paths and keeps one row, whether its type differs only by
    /// module (a local type named <c>Int</c>) or outright.
    /// </summary>
    [Theory]
    [InlineData("TestModule.Int")]
    [InlineData("Swift.Double")]
    public void Emit_AbiOverloadOfAMemberThePrePassBound_WhoseTypeDiffersOnlyByModule_KeepsItsRow(string otherType)
    {
        var (csWriter, swiftWriter, _, moduleDecl, classDecl, conductor, env) = CreateSetup();
        moduleDecl.Types.Add(classDecl);
        var same = CreateMethodDecl("attach", "TestModule", classDecl, mangledName: "$s10TestModule6attachyySiF");
        same.IsMutating = true;
        same.CSSignature.Add(Argument("_", "Swift.Int", moduleDecl));
        classDecl.Methods.Add(same);
        var other = CreateMethodDecl("attach", "TestModule", classDecl, mangledName: "$s10TestModule6attachyyAA3IntVF");
        other.IsMutating = true;
        other.CSSignature.Add(Argument("_", otherType, moduleDecl));
        classDecl.Methods.Add(other);
        var emissionContext = new ModuleEmissionContext();
        PrePassBound(emissionContext, "attach", "attach(_:)", "public func attach(_ value: Swift.Int)");
        PrePassDeclined(emissionContext, "attach", "attach(_:)", $"public func attach(_ value: {otherType})");

        var report = RunSettled(moduleDecl, emissionContext, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
                ThreadContext(emissionContext)));

        var row = Assert.Single(report.SkippedItems, r => r.Name == "attach");
        Assert.Contains(otherType, row.DeclId, StringComparison.Ordinal);
    }

    /// <summary>
    /// The pre-pass declined an instance <c>var preview</c> and a <c>static var preview</c> of a carried
    /// receiver; the ABI lists neither. They are two members, each with its own row.
    /// </summary>
    [Fact]
    public void Settle_StaticAndInstancePropertyOfOneName_KeepARowEach()
    {
        var (csWriter, swiftWriter, _, moduleDecl, classDecl, conductor, env) = CreateSetup();
        moduleDecl.Types.Add(classDecl);
        var emissionContext = new ModuleEmissionContext();
        foreach (var isStatic in new[] { false, true })
        {
            var member = PrePassMember("preview",
                "preview", $"public {(isStatic ? "static " : "")}var preview: Swift.Int {{ get }}");
            member.IsProperty = true;
            member.IsStatic = isStatic;
            emissionContext.AddCarriedPrePassOutcome(new CarriedPrePassOutcome(
                "OrigModule.OrigType", CarriedReceiverRows.IdentityOf(member, new TypeDatabase(), Logger), Bound: false,
                DeclIdFactory.ForForeignExtensionMember("OrigModule.OrigType", member), member,
                SkipReason.UnsupportedSignature, "declined by the pre-pass."));
        }

        var report = RunSettled(moduleDecl, emissionContext, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
                ThreadContext(emissionContext)));

        Assert.Equal(2, report.SkippedItems.Count(r => r.Name == "preview"));
    }

    /// <summary>
    /// A receiver the cross-module path turns away (a non-frozen struct) with an instance
    /// <c>var status</c> and a <c>static var status</c> in the ABI: two members, two rows.
    /// </summary>
    [Fact]
    public void Emit_TurnedAwayReceiversStaticAndInstancePropertyOfOneName_KeepARowEach()
    {
        var (csWriter, swiftWriter, _, _, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: false, requiresMemoryManagement: false);
        foreach (var isStatic in new[] { false, true })
        {
            structDecl.Properties.Add(new PropertyDecl
            {
                Name = "status",
                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                IsStatic = isStatic,
                HasStorage = false,
                Accessors = new List<AccessorDecl>(),
                ParentDecl = structDecl,
                ModuleDecl = moduleDecl,
            });
        }

        var report = RunReported(moduleDecl, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger));

        Assert.Equal(2, report.SkippedItems.Count(r => r.Name == "status"));
    }

    /// <summary>
    /// A type moved between modules (<c>@_originallyDefinedIn</c>) is named by its original module in the
    /// ABI and by its current one in the interface. The ABI's <c>attach(_: OldKit.Marker)</c>, which the
    /// cross-module path declines, is the <c>attach(_: TestModule.Marker)</c> the pre-pass bound, so it
    /// has no row.
    /// </summary>
    [Fact]
    public void Emit_AbiMemberWhoseTypeMovedModules_IsTheMemberThePrePassBound()
    {
        var (csWriter, swiftWriter, _, moduleDecl, classDecl, conductor, env) = CreateSetup();
        moduleDecl.Types.Add(classDecl);
        var listed = CreateMethodDecl("attach", "TestModule", classDecl, mangledName: "$s10TestModule6attachyy6OldKit6MarkerVF");
        listed.IsMutating = true;
        listed.CSSignature.Add(Argument("_", "OldKit.Marker", moduleDecl));
        classDecl.Methods.Add(listed);
        var emissionContext = new ModuleEmissionContext();
        PrePassBound(emissionContext, "attach", "attach(_:)", "public func attach(_ value: TestModule.Marker)");

        var report = RunSettled(moduleDecl, emissionContext, () =>
            CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger,
                ThreadContext(emissionContext)));

        Assert.DoesNotContain(report.SkippedItems, r => r.Name == "attach");
    }

    /// <summary>
    /// A named type no database holds may be a typealias the ABI spells by what it resolves to, a
    /// generic one included, and so may a name that only looks like an Objective-C class; a type a
    /// database holds under another name is another member.
    /// </summary>
    [Theory]
    [InlineData("Foundation.KitchenList<Swift.Int32>", "Swift.Array<Swift.Int32>", true)]
    [InlineData("Foundation.NSKitchenInterval", "Swift.Double", true)]
    [InlineData("Swift.Int32", "Swift.Double", false)]
    public void TypesMayBeSpellingsOf_NamesNoDatabaseHolds_MayBeTypealiases(string declaredType, string abiType, bool expected)
    {
        var (_, _, _, moduleDecl, classDecl, _, _) = CreateSetup();
        var listed = CreateMethodDecl("f", "TestModule", classDecl, mangledName: "$s10TestModule1f1xyF");
        listed.CSSignature.Add(Argument("x", TypeSpecParser.Parse(abiType)!, moduleDecl));
        var member = PrePassMember("f", "f(x:)", $"public func f(x: {declaredType})");

        var declared = CarriedReceiverRows.IdentityOf(member, TypeDatabaseKnowingInt32(), Logger);

        Assert.Equal(expected, declared.TypesMayBeSpellingsOf(CarriedReceiverRows.IdentityOf(listed)!));
    }

    /// <summary>A type database that knows <c>Swift.Int32</c> as a nominal type, as the standard library's does.</summary>
    private static TypeDatabase TypeDatabaseKnowingInt32()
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
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        return typeDatabase;
    }

    private static ProtocolExtensionMethodDecl PrePassMember(string name, string printedName, string signature) => new()
    {
        ProtocolQualifiedName = "",
        MethodName = name,
        RawSignature = signature,
        ReturnsSelf = false,
        IsMainActorIsolated = false,
        IsStatic = false,
        IsProperty = false,
        PrintedName = printedName,
        WhereConstraints = new List<string>(),
    };

    /// <summary>Records that the interface pre-pass declined a member of <c>OrigModule.OrigType</c>.</summary>
    private static void PrePassDeclined(ModuleEmissionContext ctx, string name, string printedName, string signature)
    {
        var member = PrePassMember(name, printedName, signature);
        ctx.AddCarriedPrePassOutcome(new CarriedPrePassOutcome(
            "OrigModule.OrigType",
            CarriedReceiverRows.IdentityOf(member, new TypeDatabase(), Logger),
            Bound: false,
            DeclIdFactory.ForForeignExtensionMember("OrigModule.OrigType", member), member));
    }

    /// <summary>Records that the interface pre-pass bound a member of <c>OrigModule.OrigType</c>.</summary>
    private static void PrePassBound(ModuleEmissionContext ctx, string name, string printedName, string signature)
    {
        var member = PrePassMember(name, printedName, signature);
        ctx.AddCarriedPrePassOutcome(new CarriedPrePassOutcome(
            "OrigModule.OrigType",
            CarriedReceiverRows.IdentityOf(member, new TypeDatabase(), Logger),
            Bound: true,
            DeclIdFactory.ForForeignExtensionMember("OrigModule.OrigType", member), member));
    }

    private static ArgumentDecl Argument(string label, string type, ModuleDecl moduleDecl)
        => Argument(label, new NamedTypeSpec(type), moduleDecl);

    private static ArgumentDecl Argument(string label, TypeSpec type, ModuleDecl moduleDecl) => new()
    {
        Name = label,
        PrivateName = label,
        SwiftTypeSpec = type,
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = moduleDecl,
    };

    /// <summary>Runs an emission, then settles the carried-receiver rows as the generator does.</summary>
    /// <summary>
    /// Runs <paramref name="emit"/> and settles the carried rows, after pairing the declarations the
    /// test recorded as pre-pass outcomes with the receiver's listed members, as generation pairs them
    /// before the pre-pass runs.
    /// </summary>
    private static BindingReport RunSettled(
        ModuleDecl moduleDecl, ModuleEmissionContext ctx, System.Action emit, ITypeDatabase? typeDatabase = null)
    {
        ctx.ForeignReceiverPairing ??= ForeignReceiverPairing.Compute(
            moduleDecl,
            ctx.CarriedPrePassOutcomes.GroupBy(o => o.Receiver)
                .ToDictionary(g => g.Key, g => g.Select(o => o.Declaration).Distinct().ToList()),
            System.Array.Empty<DroppedExtensionCandidate>(),
            new Dictionary<string, List<ProtocolExtensionMethodDecl>>(),
            typeDatabase ?? new TypeDatabase());
        return RunReported(moduleDecl, () =>
        {
            emit();
            ForeignTypeExtensionEmitter.RepublishWithdrawals(moduleDecl, ctx);
        });
    }

    private static BindingReport RunReported(ModuleDecl moduleDecl, System.Action emit)
    {
        ReportCollector.Reset();
        ReportCollector.Start(moduleDecl);
        try
        {
            emit();
            return ReportCollector.Complete()!;
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    [Fact]
    public void EmitStruct_AbsentAppleAmongGoodMembers_WithdrawnWithTombstoneKeepsShell()
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: false);
        RegisterAbsentAppleType(env.TypeDatabase);
        // A good sibling keeps the extension class shell alive so the withdrawn member's tombstone
        // is observable in the output (not rolled back with an all-unemittable empty shell).
        structDecl.Methods.Add(CreateMethodDecl("doMath", "TestModule", structDecl));
        structDecl.Methods.Add(CreateMethodWithAbsentAppleParam("dateAtStartOf", "TestModule", structDecl));

        ReportCollector.Reset();
        ReportCollector.Start(moduleDecl);
        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        var result = csOutput.ToString();
        // Good sibling still emits its shell ...
        Assert.Contains("OrigPointTestModuleExtensions", result);
        // ... the withdrawn member leaves an // Unsupported: tombstone ...
        Assert.Contains(result.Split('\n'), l => l.Contains("// Unsupported:") && l.Contains("dateAtStartOf"));
        // ... and the phantom type name appears ONLY in that tombstone comment, never as emitted
        // code (a leaked `Foundation.CalendarComponent units` parameter or a `.Handle` marshal).
        var phantomLines = result.Split('\n').Where(l => l.Contains("Foundation.CalendarComponent"));
        Assert.All(phantomLines, l => Assert.StartsWith("//", l.TrimStart()));
        // ... and lands a structured skip row.
        Assert.Contains(report!.SkippedItems, s => s.Reason == SkipReason.AbsentFrameworkType);
    }

    [Fact]
    public void Emit_ClassMethodWithAbsentAppleParam_WithdrawnAndReported()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();
        RegisterAbsentAppleType(env.TypeDatabase);
        classDecl.Methods.Add(CreateMethodWithAbsentAppleParam("configure", "TestModule", classDecl));

        ReportCollector.Reset();
        ReportCollector.Start(moduleDecl);
        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        var result = csOutput.ToString();
        Assert.DoesNotContain("Foundation.CalendarComponent", result);
        // The withdrawn method must not leave an orphan native P/Invoke either.
        Assert.DoesNotContain("public static partial class", result);
        Assert.Contains(report!.SkippedItems, s => s.Reason == SkipReason.AbsentFrameworkType);
    }

    [Fact]
    public void Emit_ClassPropertyWithAbsentAppleType_WithdrawnAndReported()
    {
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();
        RegisterAbsentAppleType(env.TypeDatabase);

        var ownerModuleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var getterMethod = CreateMethodDecl("get_component", "TestModule", classDecl,
            mangledName: "$s10TestModule9component_getter");
        getterMethod.IsAccessor = true;
        var property = new PropertyDecl
        {
            Name = "component",
            SwiftTypeSpec = new NamedTypeSpec(AbsentAppleTypeName),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = classDecl,
            ModuleDecl = ownerModuleDecl
        };
        classDecl.Properties.Add(property);

        ReportCollector.Reset();
        ReportCollector.Start(moduleDecl);
        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        var result = csOutput.ToString();
        Assert.DoesNotContain("Foundation.CalendarComponent", result);
        Assert.DoesNotContain("GetComponent", result);
        Assert.Contains(report!.SkippedItems, s => s.Reason == SkipReason.AbsentFrameworkType);
    }

    [Fact]
    public void EmitStruct_PrimitiveParam_StillEmitsUnderRegisteredAbsentAppleType()
    {
        // Surgical-fix guard: registering an absent Apple type must not withdraw a member whose own
        // signature is all known-good. A primitive-only sibling still emits its shell.
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: false);
        RegisterAbsentAppleType(env.TypeDatabase);
        structDecl.Methods.Add(CreateMethodDecl("doMath", "TestModule", structDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        Assert.Contains("OrigPointTestModuleExtensions", result);
    }

    // The shared detector must reach an absent Apple type carried inside a container shape (tuple
    // element, closure argument/return, protocol composition), not just a bare or generic-parameter
    // position. The classifier's own AbsentAppleProjection catch is bypassed for a registered
    // absent type (its cheap outer-name precheck short-circuits), so the direct-flag arm is the only
    // thing that can withdraw it — and it must recurse the same container shapes the classifier does.
    [Fact]
    public void ReferencesAbsentAppleType_AbsentTypeNestedInTuple_Detected()
    {
        var typeDatabase = new TypeDatabase();
        RegisterAbsentAppleType(typeDatabase);
        var tuple = new TupleTypeSpec(new TypeSpec[]
        {
            new NamedTypeSpec(AbsentAppleTypeName),
            new NamedTypeSpec("Swift.Int")
        });

        Assert.True(ExtensionMarshallingHelper.ReferencesAbsentAppleType(tuple, typeDatabase, out var offending));
        Assert.Equal(AbsentAppleTypeName, offending);
    }

    [Fact]
    public void ReferencesAbsentAppleType_AbsentTypeInClosureReturn_Detected()
    {
        var typeDatabase = new TypeDatabase();
        RegisterAbsentAppleType(typeDatabase);
        // (Int) -> Foundation.CalendarComponent — the absent type is the closure's return.
        var closure = new ClosureTypeSpec(
            arguments: new TupleTypeSpec(new NamedTypeSpec("Swift.Int")),
            returnType: new NamedTypeSpec(AbsentAppleTypeName));

        Assert.True(ExtensionMarshallingHelper.ReferencesAbsentAppleType(closure, typeDatabase, out var offending));
        Assert.Equal(AbsentAppleTypeName, offending);
    }

    #endregion


    #region Emit: receiver name is minted against the member's own parameters

    [Fact]
    public void Emit_MethodWhoseParameterIsSpelledLikeTheReceiver_KeepsTheParameterAndMovesTheReceiver()
    {
        // `self` is a legal Swift argument label, so a member can project a parameter spelled
        // exactly like the receiver the emitted extension method declares. The parameter is the
        // one a caller can name at the call site, so it is the receiver that has to move.
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        classDecl.Methods.Add(CreateMethodDeclWithIntParam("tagWith", "TestModule", classDecl, "self"));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var declaration = SingleDeclarationOf("TagWith", csOutput.ToString());
        Assert.Equal(1, CountParametersNamed(declaration, "self"));
        Assert.Contains("self)", declaration);
        Assert.DoesNotContain("this OrigModule.OrigType self,", declaration);
    }

    [Fact]
    public void Emit_MethodWithNoNameCollision_DeclaresTheReceiverAsSelf()
    {
        // The mint is idempotent when nothing collides, so the overwhelmingly common member
        // keeps declaring exactly the receiver it always did.
        var (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env) = CreateSetup();

        classDecl.Methods.Add(CreateMethodDeclWithIntParam("tagWith", "TestModule", classDecl, "amount"));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var declaration = SingleDeclarationOf("TagWith", csOutput.ToString());
        Assert.Contains("this OrigModule.OrigType self", declaration);
        Assert.Contains("amount", declaration);
    }

    [Fact]
    public void EmitStruct_MethodWhoseParameterIsSpelledLikeTheReceiver_KeepsTheParameterAndMovesTheReceiver()
    {
        // Same shape on the struct receiver, which is a separate signature builder.
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: false);

        structDecl.Methods.Add(CreateMethodDeclWithIntParam("offsetWith", "TestModule", structDecl, "self"));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);

        var declaration = SingleDeclarationOf("OffsetWith", csOutput.ToString());
        Assert.Equal(1, CountParametersNamed(declaration, "self"));
        Assert.DoesNotContain("this OrigModule.OrigPoint self,", declaration);
    }

    [Fact]
    public void EmitStruct_MethodWithNoNameCollision_DeclaresTheReceiverAsSelf()
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, structDecl, conductor, env)
            = CreateStructSetup(frozen: true, requiresMemoryManagement: false);

        structDecl.Methods.Add(CreateMethodDeclWithIntParam("offsetWith", "TestModule", structDecl, "amount"));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, Logger);

        var declaration = SingleDeclarationOf("OffsetWith", csOutput.ToString());
        Assert.Contains("this OrigModule.OrigPoint self", declaration);
    }

    #endregion

    #region Emit: class receiver returning a resilient struct

    [Fact]
    public void Emit_ClassReceiverReturningResilientStruct_BindsAndReadsTheValueBackFromAnExplicitBuffer()
    {
        // A non-@frozen struct return cannot come back in registers — the caller does not know
        // the layout — so the value only ever reaches it through a buffer it allocates and reads
        // the carrier back out of. The member binds rather than being dropped, and every P/Invoke
        // the extension declares is called by a member it emitted.
        var (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, classDecl, conductor, env)
            = CreateClassSetupWithStructReturn(frozen: false, requiresMemoryManagement: false);

        classDecl.Methods.Add(CreateMethodDeclReturningStruct("configTagged", "TestModule", classDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();

        Assert.Contains("ConfigTagged", result);
        Assert.Contains("SwiftMarshal.MarshalFromSwift<OrigModule.OrigPoint>", result);
        foreach (var declared in DeclaredPInvokeNames(result))
            Assert.Contains($"NativeMethods.{declared}(", result);

        Assert.DoesNotContain("SwiftIndirectResult", result);
        Assert.DoesNotContain("SwiftSelf", result);
        PInvokeConventionAssert.CConvention(result);

        // Copy the result into the caller's buffer through the value witness so its
        // reference fields stay retained for the caller.
        var swift = swiftOutput.ToString();
        Assert.Contains("_ resultPtr: Swift.UnsafeMutableRawPointer", swift);
        Assert.Contains("resultPtr.initializeMemory(as: OrigModule.OrigPoint.self, repeating:", swift);
    }

    [Fact]
    public void Emit_ClassReceiverReturningFrozenStructWithReferenceFields_DeclinesRatherThanBindAnUnsupportedCarrier()
    {
        // A @frozen struct that carries reference fields (Swift.String is the everyday one) has a
        // layout the caller DOES know: a direct call returns it in registers, and its C# projection
        // is not a carrier that adopts a buffer either. It shares a return classification with the
        // resilient shape above, so the arm has to separate them rather than key on that
        // classification.
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, classDecl, conductor, env)
            = CreateClassSetupWithStructReturn(frozen: true, requiresMemoryManagement: true);

        classDecl.Methods.Add(CreateMethodDeclReturningStruct("configTagged", "TestModule", classDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        Assert.DoesNotContain("ConfigTagged", result);
        Assert.Empty(DeclaredPInvokeNames(result));
    }

    [Fact]
    public void Emit_ClassReceiverReturningNoncopyableResilientStruct_DeclinesRatherThanEmitACopyItCannotMake()
    {
        // Writing the value into the caller's buffer is a value-witness COPY. A noncopyable value
        // has no copy to make, and Swift rejects that at the write rather than at the boundary —
        // so accepting the member here would produce a wrapper that does not compile.
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, classDecl, conductor, env)
            = CreateClassSetupWithStructReturn(frozen: false, requiresMemoryManagement: false, nonCopyable: true);

        classDecl.Methods.Add(CreateMethodDeclReturningStruct("configTagged", "TestModule", classDecl));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        Assert.DoesNotContain("ConfigTagged", result);
        Assert.Empty(DeclaredPInvokeNames(result));
    }

    [Fact]
    public void Emit_ClassReceiverReturningResilientStructWhoseParameterIsSpelledLikeTheResultPointer_DeclaresItOnce()
    {
        // A Swift signature is free to spell a parameter with the same name the arm synthesizes for
        // the caller's buffer. Two parameters under one identifier is a declaration the C# compiler
        // rejects outright, so the synthesized one has to be minted against the member's own names.
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, classDecl, conductor, env)
            = CreateClassSetupWithStructReturn(frozen: false, requiresMemoryManagement: false);

        classDecl.Methods.Add(CreateMethodDeclReturningStruct("configTagged", "TestModule", classDecl, "resultPtr"));

        CrossModuleExtensionEmitter.Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, Logger);

        var result = csOutput.ToString();
        Assert.Contains("ConfigTagged", result);
        var declaration = Assert.Single(
            result.Split('\n').Select(line => line.Trim()),
            line => line.StartsWith("internal static") && line.Contains(" PInvoke_ConfigTagged"));
        Assert.Equal(1, CountParametersNamed(declaration, "resultPtr"));
    }

    #endregion

    #region Helpers

    private static (CSharpWriter csWriter, SwiftWriter swiftWriter, StringWriter csOutput,
        ModuleDecl moduleDecl, ClassDecl classDecl, Conductor conductor, MethodEnvironment env) CreateSetup()
    {
        var (csWriter, swiftWriter, csOutput, _, moduleDecl, classDecl, conductor, env) = CreateSetupWithSwiftCapture();
        return (csWriter, swiftWriter, csOutput, moduleDecl, classDecl, conductor, env);
    }

    private static (CSharpWriter csWriter, SwiftWriter swiftWriter, StringWriter csOutput, StringWriter swiftOutput,
        ModuleDecl moduleDecl, ClassDecl classDecl, Conductor conductor, MethodEnvironment env) CreateSetupWithSwiftCapture()
    {
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var typeDatabase = CreateTypeDatabase();

        // ClassDecl from a different module (OrigModule) — simulates cross-module extension
        var classDecl = new ClassDecl
        {
            Name = "OrigType",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigType"),
            MangledName = "$s10OrigModule8OrigTypeCN",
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

        var conductor = new Conductor(NullLoggerFactory.Instance);
        // Create a dummy method for MethodEnvironment
        var dummyMethod = CreateMethodDecl("_dummy", "TestModule", classDecl);
        var env = new MethodEnvironment(dummyMethod, typeDatabase);

        return (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, classDecl, conductor, env);
    }

    private static MethodDecl CreateMethodDecl(string name, string ownerModule, ClassDecl parentDecl,
        string? mangledName = null)
    {
        var ownerModuleDecl = new ModuleDecl
        {
            Name = ownerModule,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        return new MethodDecl
        {
            Name = name,
            MangledName = mangledName ?? $"$s10{ownerModule}{name.Length}{name}yyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = ownerModuleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = ownerModuleDecl,
            IsSynthesizedAccessor = false
        };
    }

    private static (CSharpWriter csWriter, SwiftWriter swiftWriter, StringWriter csOutput, StringWriter swiftOutput,
        ModuleDecl moduleDecl, StructDecl structDecl, Conductor conductor, MethodEnvironment env)
        CreateStructSetup(bool frozen, bool requiresMemoryManagement)
    {
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var typeDatabase = CreateTypeDatabaseWithStruct(frozen, requiresMemoryManagement);

        var structDecl = new StructDecl
        {
            Name = "OrigPoint",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigPoint"),
            MangledName = "$s10OrigModule9OrigPointV",
            MetadataAccessor = "$s10OrigModule9OrigPointVMa",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            IsFrozen = frozen
        };

        var conductor = new Conductor(NullLoggerFactory.Instance);
        var dummyMethod = CreateMethodDecl("_dummy", "TestModule", structDecl);
        var env = new MethodEnvironment(dummyMethod, typeDatabase);

        return (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, structDecl, conductor, env);
    }

    private static MethodDecl CreateMethodDecl(string name, string ownerModule, StructDecl parentDecl,
        string? mangledName = null)
    {
        var ownerModuleDecl = new ModuleDecl
        {
            Name = ownerModule,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        return new MethodDecl
        {
            Name = name,
            MangledName = mangledName ?? $"$s10{ownerModule}{name.Length}{name}yyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = ownerModuleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = ownerModuleDecl,
            IsSynthesizedAccessor = false
        };
    }

    private static (CSharpWriter csWriter, SwiftWriter swiftWriter, StringWriter csOutput, StringWriter swiftOutput,
        ModuleDecl moduleDecl, StructDecl structDecl, Conductor conductor, MethodEnvironment env)
        CreateStructSetupWithSimpleEnum(bool frozen, string? rawValueTypeName = "Int32")
    {
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var typeDatabase = CreateTypeDatabaseWithStructAndEnum(frozen, rawValueTypeName);

        var structDecl = new StructDecl
        {
            Name = "OrigPoint",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigPoint"),
            MangledName = "$s10OrigModule9OrigPointV",
            MetadataAccessor = "$s10OrigModule9OrigPointVMa",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            IsFrozen = frozen
        };

        var conductor = new Conductor(NullLoggerFactory.Instance);
        var dummyMethod = CreateMethodDecl("_dummy", "TestModule", structDecl);
        var env = new MethodEnvironment(dummyMethod, typeDatabase);

        return (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, structDecl, conductor, env);
    }

    private static MethodDecl CreateMethodDeclWithEnumParamAndReturn(string name, string ownerModule, StructDecl parentDecl)
    {
        var ownerModuleDecl = new ModuleDecl
        {
            Name = ownerModule,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var enumSpec = new NamedTypeSpec("OrigModule.OrigStatus");

        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10{ownerModule}{name.Length}{name}AA",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                // Return type at index 0
                new ArgumentDecl
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = enumSpec,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = ownerModuleDecl
                },
                // Single enum param
                new ArgumentDecl
                {
                    Name = "status",
                    PrivateName = "status",
                    SwiftTypeSpec = enumSpec,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = ownerModuleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = ownerModuleDecl,
            IsSynthesizedAccessor = false
        };
    }

    private static TypeDatabase CreateTypeDatabaseWithStructAndEnum(bool frozen, string? rawValueTypeName = "Int32")
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "nint"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        typeDatabase.AddModuleDatabase(testModule);

        var origModule = new ModuleTypeDatabase("OrigModule", "/tmp/OrigModule.dylib");
        origModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigPoint"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("OrigModule", "OrigPoint"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigPoint"),
                MetadataAccessor = "$s10OrigModule9OrigPointVMa",
                Flags = frozen ? TypeRecordFlags.Frozen : TypeRecordFlags.None,
                Kind = TypeRecordKind.Struct
            });
        origModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigStatus"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("OrigModule", "OrigStatus"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigStatus"),
                MetadataAccessor = "$s10OrigModule10OrigStatusOMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
                Kind = TypeRecordKind.Enum,
                RawValueTypeName = rawValueTypeName
            });
        typeDatabase.AddModuleDatabase(origModule);
        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabaseWithStruct(bool frozen, bool requiresMemoryManagement)
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "nint"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        typeDatabase.AddModuleDatabase(testModule);

        var flags = TypeRecordFlags.None;
        if (frozen) flags |= TypeRecordFlags.Frozen;
        if (requiresMemoryManagement) flags |= TypeRecordFlags.RequiresMemoryManagement;
        var origModule = new ModuleTypeDatabase("OrigModule", "/tmp/OrigModule.dylib");
        origModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigPoint"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("OrigModule", "OrigPoint"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigPoint"),
                MetadataAccessor = "$s10OrigModule9OrigPointVMa",
                Flags = flags,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(origModule);
        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabase()
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "nint"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        typeDatabase.AddModuleDatabase(testModule);

        var origModule = new ModuleTypeDatabase("OrigModule", "/tmp/OrigModule.dylib");
        origModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigType"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("OrigModule", "OrigType"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigType"),
                MetadataAccessor = "$s10OrigModule8OrigTypeCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        typeDatabase.AddModuleDatabase(origModule);
        return typeDatabase;
    }

    private const string AbsentAppleTypeName = "Foundation.CalendarComponent";

    // Registers an Apple-framework type the .NET binding surface does not declare, synthesized as an
    // ObjC-bridged class record flagged AbsentAppleProjection — exactly what
    // TypeDatabaseExtensions.CreateAbsentAppleRecord produces for a surface-absent type such as
    // Foundation.Calendar.Component. Because ClassifyParameterType treats any Foundation type as a
    // marshalable ObjC-class pointer, without the ingress gate the emitter would print a reference
    // to a type Microsoft.iOS never declares (CS0234).
    private static void RegisterAbsentAppleType(ITypeDatabase typeDatabase)
    {
        var foundation = new ModuleTypeDatabase("Foundation", "/usr/lib/swift/libswiftFoundation.dylib");
        foundation.RegisterType(
            SwiftTypeName.FromModuleQualifiedName(AbsentAppleTypeName),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "CalendarComponent"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(AbsentAppleTypeName),
                MetadataAccessor = string.Empty,
                Flags = TypeRecordFlags.ObjCBridged | TypeRecordFlags.RequiresMemoryManagement | TypeRecordFlags.AbsentAppleProjection,
                Kind = TypeRecordKind.Class
            });
        ((TypeDatabase)typeDatabase).AddModuleDatabase(foundation);
    }

    // An instance method returning void with a single parameter typed as the absent Apple type.
    // Mirrors the shape of a date library's Date.dateAtStartOf(_: Calendar.Component) extension.
    private static MethodDecl CreateMethodWithAbsentAppleParam(string name, string ownerModule, TypeDecl parentDecl)
    {
        var ownerModuleDecl = EmitterTestHelpers.CreateEmptyModule(ownerModule);
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10{ownerModule}{name.Length}{name}yyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                // Return type at index 0 — void.
                new ArgumentDecl
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = ownerModuleDecl
                },
                // Single absent-Apple-typed parameter.
                new ArgumentDecl
                {
                    Name = "units",
                    PrivateName = "units",
                    SwiftTypeSpec = new NamedTypeSpec(AbsentAppleTypeName),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = ownerModuleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = ownerModuleDecl,
            IsSynthesizedAccessor = false
        };
    }


    // Returns the single emitted declaration line whose name matches, so a per-parameter
    // assertion reads one signature rather than the whole emitted file.
    private static string SingleDeclarationOf(string emittedName, string output)
    {
        var matches = output
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("public static") && line.Contains($" {emittedName}("))
            .ToList();
        Assert.Single(matches);
        return matches[0];
    }

    // Counts parameters declared under exactly this identifier in one signature. Two of them is
    // the duplicate-parameter shape the C# compiler rejects outright (CS0100).
    private static int CountParametersNamed(string declaration, string parameterName)
    {
        var open = declaration.IndexOf('(');
        var close = declaration.LastIndexOf(')');
        var parameterList = declaration.Substring(open + 1, close - open - 1);
        return parameterList
            .Split(',')
            .Count(part => part.Trim().EndsWith($" {parameterName}"));
    }

    // Every P/Invoke the extension's NativeMethods block declares.
    private static IEnumerable<string> DeclaredPInvokeNames(string output)
    {
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.Contains("partial") || !line.Contains("PInvoke_"))
                continue;
            var start = line.IndexOf("PInvoke_");
            var end = line.IndexOf('(', start);
            if (end > start)
                yield return line.Substring(start, end - start);
        }
    }

    private static MethodDecl CreateMethodDeclWithIntParam(
        string name, string ownerModule, TypeDecl parentDecl, string parameterName)
    {
        var ownerModuleDecl = EmitterTestHelpers.CreateEmptyModule(ownerModule);
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10{ownerModule}{name.Length}{name}ySiF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = ownerModuleDecl
                },
                new ArgumentDecl
                {
                    Name = parameterName,
                    PrivateName = parameterName,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = ownerModuleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = ownerModuleDecl,
            IsSynthesizedAccessor = false
        };
    }

    // An instance method returning the struct registered by CreateTypeDatabaseWithStruct, with
    // three primitive parameters spelled like the locals the resilient-return arm generates.
    private static MethodDecl CreateMethodDeclReturningStruct(
        string name, string ownerModule, TypeDecl parentDecl, params string[] parameterNames)
    {
        var ownerModuleDecl = EmitterTestHelpers.CreateEmptyModule(ownerModule);
        var parameters = (parameterNames.Length > 0 ? parameterNames : new[] { "metadata", "buffer", "indirectResult" })
            .Select(parameterName => new ArgumentDecl
            {
                Name = parameterName,
                PrivateName = parameterName,
                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = ownerModuleDecl
            });

        var signature = new List<ArgumentDecl>
        {
            new ArgumentDecl
            {
                Name = string.Empty,
                PrivateName = string.Empty,
                SwiftTypeSpec = new NamedTypeSpec("OrigModule.OrigPoint"),
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = ownerModuleDecl
            }
        };
        signature.AddRange(parameters);

        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10{ownerModule}{name.Length}{name}y10OrigModule9OrigPointVSi_S2itF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = ownerModuleDecl,
            IsSynthesizedAccessor = false
        };
    }

    // A CLASS receiver paired with the struct type database, so a class-receiver member can be
    // given a struct return. CreateStructSetup pairs that database with a struct receiver.
    private static (CSharpWriter csWriter, SwiftWriter swiftWriter, StringWriter csOutput, StringWriter swiftOutput,
        ModuleDecl moduleDecl, ClassDecl classDecl, Conductor conductor, MethodEnvironment env)
        CreateClassSetupWithStructReturn(bool frozen, bool requiresMemoryManagement, bool nonCopyable = false)
    {
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();

        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "nint"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib"));

        var structFlags = TypeRecordFlags.None;
        if (frozen) structFlags |= TypeRecordFlags.Frozen;
        if (requiresMemoryManagement) structFlags |= TypeRecordFlags.RequiresMemoryManagement;
        if (nonCopyable) structFlags |= TypeRecordFlags.NonCopyable;
        var origModule = new ModuleTypeDatabase("OrigModule", "/tmp/OrigModule.dylib");
        origModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigType"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("OrigModule", "OrigType"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigType"),
                MetadataAccessor = "$s10OrigModule8OrigTypeCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        origModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigPoint"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("OrigModule", "OrigPoint"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigPoint"),
                MetadataAccessor = "$s10OrigModule9OrigPointVMa",
                Flags = structFlags,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(origModule);

        var classDecl = new ClassDecl
        {
            Name = "OrigType",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OrigModule.OrigType"),
            MangledName = "$s10OrigModule8OrigTypeCN",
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

        var conductor = new Conductor(NullLoggerFactory.Instance);
        var env = new MethodEnvironment(CreateMethodDecl("_dummy", "TestModule", classDecl), typeDatabase);
        return (csWriter, swiftWriter, csOutput, swiftOutput, moduleDecl, classDecl, conductor, env);
    }

    #endregion
}
