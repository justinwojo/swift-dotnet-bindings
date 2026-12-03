// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using BindingsGeneration.Demangling;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for ProtocolProxyEmitter C# code generation.
/// </summary>
public class ProtocolProxyEmitterTests
{
    private readonly TypeDatabase _typeDatabase;
    private readonly ProtocolProxyEmitter _emitter;

    public ProtocolProxyEmitterTests()
    {
        _typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase("TestModule", "/fake/path");
        _typeDatabase.AddModuleDatabase(module);
        _emitter = new ProtocolProxyEmitter(_typeDatabase, NullLogger.Instance, "TestModule");
    }

    #region Proxy Class Structure Tests

    [Fact]
    public void EmitProxyClass_ReadOnlyPropertyDeclaresProxyAndInitializesVtables()
    {
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("public unsafe partial class TestProtocolProxy", output);

        Assert.Contains(": ITestProtocol, ISwiftObject, IDisposable", output);

        Assert.Contains("private struct TestProtocolSwiftVTable", output);
        Assert.Contains("[global::System.Runtime.InteropServices.StructLayout(global::System.Runtime.InteropServices.LayoutKind.Sequential)]", output);

        Assert.Contains("private struct TestProtocolLocalVTable", output);

        Assert.Contains("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]", output);
        // Attribute should appear before the class declaration
        var attrIdx = output.IndexOf("EditorBrowsable");
        var classIdx = output.IndexOf("public unsafe partial class");
        Assert.True(attrIdx < classIdx, "EditorBrowsable attribute should appear before class declaration");

        Assert.Contains("private static IntPtr _protocolWitnessTable;", output);

        Assert.Contains("private static TestProtocolSwiftVTable _swiftVTable;", output);

        Assert.Contains("private static TestProtocolLocalVTable _localVTable;", output);

        Assert.Contains("static TestProtocolProxy()", output);

        Assert.Contains("private static void InitializeVtable()", output);

        Assert.Contains("if (_vtableInitialized) return;", output);

        Assert.Contains("private static partial class NativeMethods", output);

        Assert.Contains("LibraryImport(\"/fake/path\"", output);
        Assert.Contains("EntryPoint = \"SBW_SetTestProtocol_vtable\"", output);

        Assert.DoesNotContain("LibraryImport(\"SwiftBindings\"", output);

        Assert.Contains("EntryPoint = \"SBW_Get_EveryProtocol_TestProtocol_WitnessTable\"", output);
        Assert.Contains("public static partial IntPtr GetWitnessTable()", output);

        Assert.Contains("return NativeMethods.GetWitnessTable()", output);
    }

    [Fact]
    public void EmitProxyClass_StampsPerModuleEveryProtocolMetadata_NotGlobalLatch()
    {
        // Finding 33: an opaque (non-class-bound, non-ObjC) proxy must source its
        // EveryProtocol metadata from THIS module's own NativeMethods accessor via the
        // per-proxy s_everyProtocolMetadata static — never through the deleted
        // process-global EveryProtocol.SetTypeMetadata latch (which stamped whichever
        // module initialised first onto every module's opaque existentials).
        var protocolDecl = CreateSimpleProtocol("MetadataProto");
        var output = EmitProxyClass(protocolDecl);

        // The per-module static is sourced from the module's own metadata accessor.
        Assert.Contains(
            "private static readonly TypeMetadata s_everyProtocolMetadata = TypeMetadata.FromHandle(NativeMethods.GetEveryProtocolMetadata());",
            output);
        // The opaque existential's metadata word and GetTypeMetadata() both read the
        // per-module field, not a shared latch.
        Assert.Contains("_swiftContainer.ObjectMetadata = s_everyProtocolMetadata;", output);
        Assert.Contains("return s_everyProtocolMetadata;", output);
        // The global latch is gone: the proxy must not reference it in any direction.
        Assert.DoesNotContain("EveryProtocol.SetTypeMetadata", output);
        Assert.DoesNotContain("EveryProtocol.GetTypeMetadata", output);
    }

    [Fact]
    public void EmitProxyClass_ClaimsModuleOwnershipBeforeAnyOtherStaticInitializer()
    {
        // A second load context's copy of the binding must be refused before the proxy registers a
        // vtable over the owner's, and before any static field initializer reaches native metadata.
        // Static field initializers run in textual order ahead of the static constructor body, so the
        // claim must be the first initialized static field of the class.
        var output = EmitProxyClass(CreateSimpleProtocol("OwnedProto"));

        var claim = output.IndexOf(
            "private static readonly bool s_nativeRegistrationOwnerClaimed = " +
            "global::Swift.Runtime.NativeRegistrationOwnership.ClaimModule(\"TestModule\", typeof(OwnedProtoProxy).Assembly);",
            StringComparison.Ordinal);
        Assert.True(claim >= 0, "The proxy does not claim its module's native registrations.");

        var classBody = output.IndexOf("public unsafe partial class OwnedProtoProxy", StringComparison.Ordinal);
        var firstStaticInitializer = System.Text.RegularExpressions.Regex.Match(
            output.Substring(classBody), @"\bstatic\s+(readonly\s+)?[^;()=]+=\s");
        Assert.True(firstStaticInitializer.Success);
        Assert.Equal(claim, classBody + firstStaticInitializer.Index - "private ".Length);
        Assert.True(claim < output.IndexOf("s_everyProtocolMetadata = ", StringComparison.Ordinal));
        Assert.True(claim < output.IndexOf("static OwnedProtoProxy()", StringComparison.Ordinal));
    }

    [Fact]
    public void EmitProxyClass_ReadOnlyProxy_OmitsEagerEveryProtocolMetadataField()
    {
        // RealityKit EntityGestureRecognizer regression: a read-only (Swift-vended-only)
        // proxy lives in a module that may export NO EveryProtocol scaffolding (zero suitable
        // protocols), so the SBW_GetMetadata_EveryProtocol accessor does not exist. An eager
        // `s_everyProtocolMetadata` static initializer P/Invokes that missing symbol in the
        // type's cctor — even on the wrap-only path that never needs it — and throws
        // TypeInitializationException the first time the proxy type is touched. The field must
        // be suppressed for read-only proxies.
        var protocolDecl = CreateSimpleProtocol("EntityGestureRecognizer");
        var ctx = new ModuleEmissionContext();
        ctx.MarkReadOnlyProxy(protocolDecl);

        var output = EmitProxyClassWithContext(protocolDecl, ctx);

        // No eager static field initializer that would P/Invoke the (absent) metadata accessor.
        // Target the field DECLARATION specifically — comments elsewhere legitimately name the
        // field, so a bare substring check would false-positive on those.
        Assert.DoesNotContain("static readonly TypeMetadata s_everyProtocolMetadata", output);
        // Sanity: an unmarked proxy of the same shape DOES emit the field — proving the
        // suppression is keyed on the read-only marking, not on the protocol shape.
        var unmarked = EmitProxyClass(CreateSimpleProtocol("EntityGestureRecognizer"));
        Assert.Contains("static readonly TypeMetadata s_everyProtocolMetadata", unmarked);
    }

    [Fact]
    public void EmitProxyClass_ReadOnlyProxy_GetTypeMetadataFailsCleanInsteadOfTouchingMissingAccessor()
    {
        // The C#-implements-protocol (synthesis) direction is unsupported for a read-only
        // proxy — its existential cannot be synthesized from a managed implementation. With
        // the eager metadata field suppressed, GetTypeMetadata() must fail clean
        // (NotSupportedException) rather than reference the removed field or P/Invoke an
        // accessor the wrapper never exported.
        var protocolDecl = CreateSimpleProtocol("EntityGestureRecognizer");
        var ctx = new ModuleEmissionContext();
        ctx.MarkReadOnlyProxy(protocolDecl);

        var output = EmitProxyClassWithContext(protocolDecl, ctx);

        var body = ExtractMethodBody(output, "public static TypeMetadata GetTypeMetadata()");
        Assert.Contains("throw new global::System.NotSupportedException", body);
        Assert.DoesNotContain("s_everyProtocolMetadata", body);
        Assert.DoesNotContain("NativeMethods.GetEveryProtocolMetadata()", body);
    }

    [Fact]
    public void EmitProxyClass_ReadOnlyProxy_ImplConstructorFailsFastWithoutTouchingDanglingFactory()
    {
        // The C#-implementation ctor is the unsupported reverse (C#→Swift) direction for a
        // read-only proxy: the @_cdecl Create{...} factory and ProtocolWitnessTableHandle it
        // would call are never emitted (dangling). It must throw NotSupportedException as its
        // FIRST act, before any P/Invoke — otherwise the dangling Create call surfaces as an
        // opaque EntryPointNotFoundException. The forward-read container ctor must still exist.
        var protocolDecl = CreateSimpleProtocol("EntityGestureRecognizer");
        var ctx = new ModuleEmissionContext();
        ctx.MarkReadOnlyProxy(protocolDecl);

        var output = EmitProxyClassWithContext(protocolDecl, ctx);

        var implCtor = ExtractMethodBody(output,
            "public EntityGestureRecognizerProxy(IEntityGestureRecognizer implementation)");
        Assert.Contains("throw new global::System.NotSupportedException", implCtor);
        // No P/Invoke at all on the read-only impl ctor — the dangling factory is never touched.
        Assert.DoesNotContain("NativeMethods.", implCtor);
        // The forward-read path (the container ctor) is still emitted for read-only proxies.
        Assert.Contains("public EntityGestureRecognizerProxy(ExistentialContainer1 container", output);

        // The ownership-taking overload exists so marshalling for a non-retaining Swift sink
        // compiles against every proxy, and it must fail the same way — a read-only protocol is
        // unsupported in the reverse direction regardless of who would own the carrier.
        var ownershipCtor = ExtractMethodBody(output,
            "public EntityGestureRecognizerProxy(IEntityGestureRecognizer implementation, global::Swift.Runtime.ProxyImplOwnership ownership)");
        Assert.Contains("throw new global::System.NotSupportedException", ownershipCtor);
        Assert.DoesNotContain("NativeMethods.", ownershipCtor);
    }

    [Fact]
    public void EmitProxyClass_NonReadOnlyProxy_ImplConstructorStillSynthesizesViaFactory()
    {
        // Contrast: an UNMARKED proxy of the same shape keeps the real synthesis impl ctor that
        // P/Invokes the EveryProtocol factory — proving the throwing stub is keyed on the
        // read-only marking, not on the protocol shape.
        var output = EmitProxyClass(CreateSimpleProtocol("EntityGestureRecognizer"));

        // Synthesis lives on the ownership-taking constructor; the single-argument one delegates
        // to it with the Swift-rooted default.
        var implCtor = ExtractMethodBody(output,
            "public unsafe EntityGestureRecognizerProxy(IEntityGestureRecognizer implementation, global::Swift.Runtime.ProxyImplOwnership ownership)");
        Assert.Contains("NativeMethods.", implCtor);
        Assert.DoesNotContain("throw new global::System.NotSupportedException", implCtor);
        Assert.Contains(
            ": this(implementation, global::Swift.Runtime.ProxyImplOwnership.SwiftRooted)",
            output);
    }

    [Fact]
    public void EmitProxyClass_InheritsAvailabilityFromProtocol()
    {
        // The proxy class declaration should inherit the source protocol's
        // [SupportedOSPlatform] so consumer call sites under a lower iOS
        // baseline don't trip CA1416 against the proxy's internal calls.
        var protocolDecl = CreateProtocolWithProperty("GatedProtocol", "value", hasGetter: true, hasSetter: false);
        protocolDecl.AvailabilityAnnotations = new List<AvailabilityAnnotation>
        {
            new(Platform: "iOS", IntroducedVersion: "16.0", DeprecatedVersion: null,
                ObsoletedVersion: null, IsUnconditionallyDeprecated: false,
                IsUnconditionallyUnavailable: false, Message: null, Renamed: null),
        };

        var output = EmitProxyClass(protocolDecl);

        // The platform attribute must appear at all
        Assert.Contains("[global::System.Runtime.Versioning.SupportedOSPlatform(\"ios16.0\")]", output);
        // …and must precede the proxy class declaration so it lands on the
        // class type, not on a member further down.
        var platformIdx = output.IndexOf("SupportedOSPlatform(\"ios16.0\")");
        var classIdx = output.IndexOf("public unsafe partial class GatedProtocolProxy");
        Assert.True(platformIdx >= 0 && classIdx >= 0,
            "Both SupportedOSPlatform attribute and proxy class declaration must exist.");
        Assert.True(platformIdx < classIdx,
            "SupportedOSPlatform should be emitted before the proxy class declaration.");
    }

    private static List<AvailabilityAnnotation> Introduced(string platform, string version)
        => new() { new(platform, version, null, null, false, false, null, null) };

    /// <summary>
    /// A protocol at iOS 16 carrying, deliberately, three different member floors: a requirement
    /// introduced later than the protocol, one that adds nothing, and a property whose SETTER is
    /// introduced later than the property. Each arm exists so the member-level walks can be
    /// asserted against a sibling that must NOT move.
    /// </summary>
    private ProtocolDecl CreateStaggeredProtocol()
    {
        var protocolDecl = CreateProtocolWithProperty(
            "StaggeredProtocol", "value", hasGetter: true, hasSetter: true, new NamedTypeSpec("Swift.Int32"));
        protocolDecl.AvailabilityAnnotations = Introduced("iOS", "16.0");

        var property = protocolDecl.Properties[0];
        property.AvailabilityAnnotations = Introduced("iOS", "16.0");
        property.SetterAvailabilityAnnotations = Introduced("iOS", "17.0");

        var newer = CreateMethodDecl("newerDidChange");
        newer.AvailabilityAnnotations = Introduced("iOS", "17.0");
        protocolDecl.Methods.Add(newer);
        protocolDecl.Methods.Add(CreateMethodDecl("olderDidChange"));

        return protocolDecl;
    }

    /// <summary>
    /// The attribute/pragma lines that immediately precede a declaration in the emitted output —
    /// the run of contiguous `[...]`, `#pragma` and comment lines above it, stopping at the first
    /// line of code. Lets a test ask "what is attached to THIS member" without pinning the exact
    /// text of the surrounding emission.
    /// </summary>
    private static string AttributesOn(string output, string declaration)
    {
        var idx = output.IndexOf(declaration, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"expected '{declaration}' in the emitted output");
        var lines = output.Substring(0, idx).Split('\n');
        var collected = new List<string>();
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
            {
                if (collected.Count == 0) continue;
                break;
            }
            if (line.StartsWith("[", StringComparison.Ordinal) ||
                line.StartsWith("#pragma", StringComparison.Ordinal) ||
                line.StartsWith("//", StringComparison.Ordinal))
            {
                collected.Add(line);
                continue;
            }
            break;
        }
        return string.Join("\n", collected);
    }

    [Fact]
    public void EmitProxyClass_NewerMethodsAndSettersCarryTheirOwnAvailability()
    {
        RegisterSwiftInt32();
        var output = EmitProxyClass(CreateStaggeredProtocol());

        // The proxy member advertises the member's own floor, not just the protocol's…

        Assert.Contains("ios17.0", AttributesOn(output, "public void NewerDidChange()"));
        // …and so does the P/Invoke, which is what the @_cdecl forwarder is exported at.
        Assert.Contains(
            "ios17.0",
            AttributesOn(output, "public static partial void SBW_StaggeredProtocol_method_newerDidChange_0("));

        // The sibling that adds nothing beyond the protocol must not move.
        Assert.DoesNotContain("SupportedOSPlatform", AttributesOn(output, "public void OlderDidChange()"));
        Assert.DoesNotContain(
            "SupportedOSPlatform",
            AttributesOn(output, "public static partial void SBW_StaggeredProtocol_method_olderDidChange_1("));

        Assert.Contains(
            "#pragma warning disable CA1416",
            AttributesOn(output, "private static void Receive_newerDidChange_0("));
        // …and nowhere else.
        Assert.DoesNotContain(
            "#pragma warning disable CA1416",
            AttributesOn(output, "private static void Receive_olderDidChange_1("));

        Assert.Contains(
            "ios17.0",
            AttributesOn(output, "public static partial void SBW_StaggeredProtocol_set_value_0("));
        Assert.DoesNotContain(
            "ios17.0",
            AttributesOn(output, "public static partial IntPtr SBW_StaggeredProtocol_get_value_0("));

        Assert.Contains(
            "#pragma warning disable CA1416",
            AttributesOn(output, "private static void Receive_value_set("));
        // …while the getter, still at the property's floor, must not be bracketed.
        Assert.DoesNotContain(
            "#pragma warning disable CA1416",
            AttributesOn(output, "private static IntPtr Receive_value_get("));
    }

    [Fact]
    public void EmitProxyClass_MemberIntroducedAfterProtocol_GuardsAtRuntimeBeforeDispatch()
    {
        RegisterSwiftInt32();
        var output = EmitProxyClass(CreateStaggeredProtocol());

        // CA1416 is a compile-time diagnostic a consumer can suppress; below the floor the
        // Swift-backed path would otherwise reach a member-gated native forwarder, so the
        // member throws a managed exception instead.
        var newerBody = ExtractMethodBody(output, "public void NewerDidChange()");
        Assert.Contains("global::System.PlatformNotSupportedException", newerBody);
        Assert.Contains("17", newerBody);

        // A member no stricter than the type the proxy already guards gets no redundant guard.
        var olderBody = ExtractMethodBody(output, "public void OlderDidChange()");
        Assert.DoesNotContain("PlatformNotSupportedException", olderBody);
    }

    [Fact]
    public void EmitProxyClass_SetterIntroducedAfterProperty_GatesOnlyTheSetAccessor()
    {
        RegisterSwiftInt32();
        var output = EmitProxyClass(CreateStaggeredProtocol());

        var propertyIdx = output.IndexOf("public int Value", StringComparison.Ordinal);
        Assert.True(propertyIdx >= 0, "expected the projected property on the proxy");
        var property = output.Substring(propertyIdx);

        var getterBody = ExtractMethodBody(property, "get");
        var setterIdx = property.IndexOf("set", StringComparison.Ordinal);
        var setterBody = ExtractMethodBody(property.Substring(setterIdx), "set");

        // The getter keeps the property's floor: no accessor attribute, no guard.
        Assert.DoesNotContain("ios17.0", getterBody);
        Assert.DoesNotContain("PlatformNotSupportedException", getterBody);
        Assert.DoesNotContain("ios17.0", AttributesOn(property, "get"));

        // The setter carries the setter's floor on the accessor AND guards on it.
        Assert.Contains("ios17.0", AttributesOn(property, "set"));
        Assert.Contains("global::System.PlatformNotSupportedException", setterBody);
        Assert.Contains("17", setterBody);
    }

    [Fact]
    public void EmitProxyClass_PropertyIntroducedAfterProtocol_SuppressesCa1416OnBothReceivers()
    {
        RegisterSwiftInt32();
        // The property itself raises the floor, so BOTH accessors of the interface member carry
        // it — the per-accessor decision must not narrow the suppression to the setter.
        var protocolDecl = CreateProtocolWithProperty(
            "StaggeredProtocol", "value", hasGetter: true, hasSetter: true, new NamedTypeSpec("Swift.Int32"));
        protocolDecl.AvailabilityAnnotations = Introduced("iOS", "16.0");
        protocolDecl.Properties[0].AvailabilityAnnotations = Introduced("iOS", "17.0");

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains(
            "#pragma warning disable CA1416",
            AttributesOn(output, "private static IntPtr Receive_value_get("));
        Assert.Contains(
            "#pragma warning disable CA1416",
            AttributesOn(output, "private static void Receive_value_set("));
    }

    [Fact]
    public void EmitProxyClass_PropertyAtProtocolFloor_SuppressesCa1416OnNeitherReceiver()
    {
        RegisterSwiftInt32();
        var protocolDecl = CreateProtocolWithProperty(
            "StaggeredProtocol", "value", hasGetter: true, hasSetter: true, new NamedTypeSpec("Swift.Int32"));
        protocolDecl.AvailabilityAnnotations = Introduced("iOS", "16.0");
        protocolDecl.Properties[0].AvailabilityAnnotations = Introduced("iOS", "16.0");

        var output = EmitProxyClass(protocolDecl);

        Assert.DoesNotContain(
            "#pragma warning disable CA1416",
            AttributesOn(output, "private static IntPtr Receive_value_get("));
        Assert.DoesNotContain(
            "#pragma warning disable CA1416",
            AttributesOn(output, "private static void Receive_value_set("));
    }

    #endregion

    #region Instance Fields Tests

    [Fact]
    public void EmitProxyClass_ReadOnlyPropertyDistinguishesImplementationAndContainerLifetimes()
    {
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false);
        var output = EmitProxyClass(protocolDecl);

        // _csharpImpl is a property over two backing fields, one per ownership lane. When Swift
        // roots the implementation the proxy must reference it only weakly (_csharpImplRef), or
        // the impl-anchor cycle is closed and neither side is ever collected. When the consumer
        // owns the carrier the proxy holds the implementation strongly (_csharpImplStrong) so a
        // callback arriving while the proxy sits on the finalizer queue can still resolve it.

        Assert.Contains("private readonly WeakReference<ITestProtocol>? _csharpImplRef;", output);
        Assert.Contains("private readonly ITestProtocol? _csharpImplStrong;", output);
        Assert.Contains("private ITestProtocol? _csharpImpl", output);

        Assert.Contains("public unsafe TestProtocolProxy(ITestProtocol implementation)", output);
        Assert.Contains(": this(implementation, global::Swift.Runtime.ProxyImplOwnership.SwiftRooted)", output);
        // The ownership-taking overload is what a non-retaining sink's marshalling reaches for.
        Assert.Contains(
            "public unsafe TestProtocolProxy(ITestProtocol implementation, global::Swift.Runtime.ProxyImplOwnership ownership)",
            output);
        // Ownership picks BOTH the proxy's reference to the implementation and the root kind the
        // tracker allocates; splitting those two decisions is what the lanes exist to prevent.
        Assert.Contains("_csharpImplStrong = __consumerOwned ? implementation : null;", output);
        Assert.Contains("ProxyLifetimeTracker.TrackConsumerOwned(implementation, _everyProtocolHandle)", output);
        Assert.Contains("ProxyLifetimeTracker.Track(implementation, _everyProtocolHandle)", output);

        Assert.Contains("private readonly IntPtr _everyProtocolHandle;", output);
        Assert.DoesNotContain("private readonly EveryProtocol? _everyProtocol;", output);

        Assert.Contains("private ExistentialContainer1 _swiftContainer;", output);
        Assert.DoesNotContain("private readonly ExistentialContainer1 _swiftContainer;", output);


        Assert.Contains("public TestProtocolProxy(ExistentialContainer1 container, bool ownsContainer = false)", output);

        Assert.Contains("SwiftObjectRegistry.Register(_everyProtocolHandle, this)", output);
        Assert.DoesNotContain("SwiftObjectRegistry.RegisterStrong(_everyProtocolHandle, this)", output);

        Assert.Contains("NativeMethods.SetEveryProtocolDeinitCallback", output);
        Assert.Contains("Swift.Runtime.ProxyLifetimeTracker.OnEveryProtocolDeinit", output);
        Assert.Contains("Swift.Runtime.ProxyLifetimeTracker.Track(implementation, _everyProtocolHandle)", output);

        Assert.Contains("<remarks>", output);
        Assert.Contains("blittable and String", output);
        Assert.Contains("witness table accessors", output);

        // Dispose and the finalizer claim the release with one atomic exchange; the disposed
        // state every member checks reads the same field.
        Assert.Contains("private int _disposeState;", output);
        Assert.Contains("private bool _disposed => global::System.Threading.Volatile.Read(ref _disposeState) != 0;", output);
        Assert.DoesNotContain("private bool _disposed;", output);

        Assert.Contains("SwiftObjectRegistry.Unregister(_everyProtocolHandle)", output);

        Assert.Contains("~TestProtocolProxy()", output);
        Assert.Contains("ReleaseAdoptedSwiftContainer", output);
        // The release is gated on ownership: borrowed parameter/payload wraps and zeroed
        // containers are never value-witness Destroyed (doing so would crash).
        Assert.Contains("if (!_ownsContainer)", output);
        // Non-owning constructions suppress finalization in the constructor, so the finalizer
        // only ever runs for proxies that actually own a +1 — preserving the original
        // impl-anchored model's guarantee that a C#-impl-backed proxy never finalizes its
        // Swift instance out from under in-flight Swift dispatch.
        Assert.Contains("if (!ownsContainer)", output);
        Assert.Contains("GC.SuppressFinalize(this)", output);
        // Still no eager "finalized without Dispose" leak warning — a missed Dispose on an
        // owned proxy is recovered by the finalizer, not flagged.
        Assert.DoesNotContain("was finalized without Dispose()", output);
    }

    #endregion

    #region Static Constructor Tests

    [Fact]
    public void EmitProxyClass_NoSetVtableTrampoline_EmitsNoOpInitializeVtable()
    {
        // When the wrapper
        // module did NOT call MarkSetVtableEmitted for this protocol — the marker /
        // composition shape where EveryProtocolEmitter records the conformance but emits
        // no Set<Protocol>_vtable Swift trampoline — the proxy class MUST still be emitted
        // (existential factories reference it by name) but its static ctor must not call
        // NativeMethods.SetXxx_vtable (would throw EntryPointNotFoundException at first
        // proxy use). The static ctor short-circuits to a no-op InitializeVtable that only
        // sets _vtableInitialized = true.
        var ctx = new ModuleEmissionContext();
        // Deliberately do NOT call ctx.MarkSetVtableEmitted("TestProtocol") — this is the
        // marker/composition path the bug 5 fix targets.
        var emitter = new ProtocolProxyEmitter(_typeDatabase, NullLogger.Instance, "TestModule", ctx);
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false);

        var stringWriter = new StringWriter();
        var writer = new CSharpWriter(stringWriter);
        emitter.EmitProxyClass(writer, protocolDecl);
        var output = stringWriter.ToString();

        // Proxy class is still emitted (existential factories need the symbol).
        Assert.Contains("public unsafe partial class TestProtocolProxy", output);
        // InitializeVtable still exists and the _vtableInitialized guard still gates it,
        // but the body must NOT call any Set*_vtable PInvoke. Match the call shape
        // (NativeMethods.SetTestProtocol_vtable(...) — see ProtocolProxyEmitter.StaticInit.cs:250)
        // rather than the bare symbol name; the no-op path emits a documenting
        // comment that mentions the symbol by name and would otherwise match.
        Assert.Contains("private static void InitializeVtable()", output);
        Assert.Contains("if (_vtableInitialized) return;", output);
        Assert.DoesNotContain("NativeMethods.SetTestProtocol_vtable(", output);
    }

    [Fact]
    public void EmitProxyClass_SetVtableTrampolineEmitted_KeepsRealInitializeVtableBody()
    {
        // Counterpart to the no-op test: when the wrapper DID emit Set<Protocol>_vtable
        // (the implementable-conformance path), the proxy's InitializeVtable must call
        // NativeMethods.SetXxx_vtable normally.
        var ctx = new ModuleEmissionContext();
        // The SetVtable marker keys on the module-qualified name (T2.6), matching the proxy's
        // read site; CreateProtocolWithProperty gives this decl SwiftTypeName "TestModule.TestProtocol".
        ctx.MarkSetVtableEmitted("TestModule.TestProtocol");
        var emitter = new ProtocolProxyEmitter(_typeDatabase, NullLogger.Instance, "TestModule", ctx);
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false);

        var stringWriter = new StringWriter();
        var writer = new CSharpWriter(stringWriter);
        emitter.EmitProxyClass(writer, protocolDecl);
        var output = stringWriter.ToString();

        Assert.Contains("public unsafe partial class TestProtocolProxy", output);
        Assert.Contains("private static void InitializeVtable()", output);
        // The real path emits `NativeMethods.SetTestProtocol_vtable(...)`. Match
        // the call shape (ProtocolProxyEmitter.StaticInit.cs:250) rather than the
        // bare symbol so the assertion doesn't accidentally match a comment.
        Assert.Contains("NativeMethods.SetTestProtocol_vtable(", output);
    }

    #endregion

    #region Receiver Method Tests

    [Fact]
    public void EmitProxyClass_ReadOnlyPropertyRoutesManagedReceiverAndDiagnosesUnavailableSwiftDispatch()
    {
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]", output);
        Assert.Contains("private static IntPtr Receive_value_get(", output);

        Assert.Contains("var handle = *(IntPtr*)selfContainer;", output);
        Assert.Contains("Swift.Runtime.ProxyLifetimeTracker.ResolveImpl<ITestProtocol>(handle)", output);
        Assert.DoesNotContain("SwiftObjectRegistry.TryGetProxy<Swift.Runtime.IProtocolProxyImpl<ITestProtocol>>(handle", output);

        Assert.Contains("public Swift.AnyType Value", output);
        Assert.Contains("if (_csharpImpl != null)", output);
        Assert.Contains("return _csharpImpl.Value;", output);

        Assert.Contains("Cannot get property 'Value'", output);
        Assert.DoesNotContain("NativeMethods.SBW_TestProtocol_get_value_0((IntPtr)containerPtr)", output);

        Assert.Contains("SB0003", output);

        Assert.DoesNotContain("private struct Utf8Slice", output);
    }

    [Fact]
    public void EmitProxyClass_WritablePropertyRoutesManagedSetterAndGuardsUnsupportedDispatch()
    {
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: true);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("private static void Receive_value_set(", output);

        Assert.Contains("var impl = Swift.Runtime.ProxyLifetimeTracker.ResolveImpl<ITestProtocol>(handle);", output);
        Assert.Contains("if (impl is null)", output);
        Assert.Contains("throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastDeadProxyImpl(", output);
        // Never the bare (non-throw) form that fails CS0161.
        Assert.DoesNotContain("global::System.Environment.FailFast(", output);
        // Dispatch uses the rooted local `impl` — never the proxy's weak field (the bang-deref
        // and the proxy.UserImpl read are both gone on the canonical path).
        Assert.DoesNotContain("proxy._csharpImpl!", output);
        Assert.DoesNotContain("var impl = proxy.UserImpl;", output);

        Assert.Contains("_csharpImpl.Value = value;", output);

        Assert.Contains("Cannot set property 'Value'", output);

        Assert.DoesNotContain("NotImplementedException", output);
    }

    [Fact]
    public void EmitProxyClass_VoidMethodEmitsReceiverAndVoidWitnessDispatch()
    {
        var protocolDecl = CreateProtocolWithMethod("TestProtocol", "doSomething");
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("private static void Receive_doSomething_0(", output);

        Assert.Contains("public void DoSomething()", output);
        Assert.Contains("_csharpImpl.DoSomething();", output);

        Assert.Contains("NativeMethods.SBW_TestProtocol_method_doSomething_0", output);
        Assert.DoesNotContain("Cannot call method 'DoSomething'", output);

        Assert.DoesNotContain("SBW_TestProtocol_free_method_doSomething_0", output);
    }

    [Fact]
    public void EmitProxyClass_ObjCOptionalMethodBeforeRequired_DoesNotConsumeReverseDispatchSlot()
    {
        // Defect C (Session 1): an @objc optional method that PRECEDES a required method
        // must NOT consume a reverse-dispatch slot index. The Swift producers
        // (EveryProtocolEmitter.EmitProtocolVtableStruct, WitnessDispatchEmitter) skip
        // @objc-optional methods BEFORE incrementing the slot index, so the required method
        // that follows lands at slot 0. The C# proxy consumers (vtable struct + local vtable
        // + vtable assignments + receivers + witness P/Invoke + interface impl) must do the
        // same — otherwise the required method lands one pointer slot past where Swift reads
        // it (Finding-8 positional corruption) and the C# vtable struct grows an extra field
        // Swift never wrote.
        var protocol = CreateSimpleProtocol("OptionalFirstProto");
        var optional = CreateMethodDecl("willFireOptional");
        optional.IsObjCOptional = true;
        var required = CreateMethodDecl("didFireRequired");
        protocol.Methods.Add(optional);
        protocol.Methods.Add(required);

        var output = EmitProxyClass(protocol);

        // The required method occupies slot 0 across every numbering scheme.
        // Scheme #2 — vtable field index (Swift↔C# positional slot) + its receiver:
        Assert.Contains("Receive_didFireRequired_0(", output);
        Assert.DoesNotContain("Receive_didFireRequired_1(", output);
        Assert.Contains("func_didFireRequired_0;", output);
        Assert.DoesNotContain("func_didFireRequired_1;", output);
        // Scheme #1 — the SBW witness-accessor symbol the C#→Swift forward call binds to. Pre-fix
        // the SwiftObject.cs / InterfaceImpl.cs consumer walks named `_1`, a symbol the dylib never
        // exports → EntryPointNotFoundException at the first forward dispatch. (Substring match
        // sidesteps the protocol-name prefix.)
        Assert.Contains("method_didFireRequired_0", output);
        Assert.DoesNotContain("method_didFireRequired_1", output);
        // ...and the @objc-optional method gets no reverse-dispatch slot of its own.
        Assert.DoesNotContain("Receive_willFireOptional", output);
        Assert.DoesNotContain("func_willFireOptional", output);
    }

    [Fact]
    public void IncludesProperty_AgreesWithPlanBuilder_AcrossFlagMatrix()
    {
        // Finding 31 (Session 1): the predicates that decide "does this protocol property get a
        // vtable slot?" — the documented single-source-of-truth ProtocolVtableMembers.IncludesProperty
        // and the plan/fan-out populators (EveryProtocolEmitter.ComputePropertyEmissionPlans) —
        // must agree across the IsStatic × IsObjCOptional × IsProtocolRequirement × IsFromExtension
        // matrix for a plain (non-closure, non-Self, non-generic) property. Divergence on any axis
        // means a struct slot the populator never fills (or vice versa); Swift copies the vtable
        // positionally, so a mismatched slot shifts every later field (Defect F / Finding-8
        // corruption). This locks the sites together so they cannot silently re-diverge.
        var closureHandler = new ClosureHandler(_typeDatabase);

        foreach (var isStatic in new[] { false, true })
        foreach (var isObjCOptional in new[] { false, true })
        foreach (var isRequirement in new[] { false, true })
        foreach (var isFromExtension in new[] { false, true })
        {
            var protocol = CreateSimpleProtocol("FlagMatrixProto");
            var prop = new PropertyDecl
            {
                Name = "value",
                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                IsStatic = isStatic,
                HasStorage = false,
                Accessors = new List<AccessorDecl>
                {
                    new GetAccessorDecl { Method = CreateMethodDecl("value_get") }
                },
                IsObjCOptional = isObjCOptional,
                IsProtocolRequirement = isRequirement,
                IsFromExtension = isFromExtension,
                ParentDecl = null,
                ModuleDecl = null
            };
            protocol.Properties.Add(prop);

            var label = $"static={isStatic} objcOpt={isObjCOptional} req={isRequirement} ext={isFromExtension}";

            // Documented slot rule: a plain property earns a slot iff it is an instance,
            // non-optional protocol requirement. IsFromExtension has no independent effect at the
            // emitter layer — the parser already drops (IsFromExtension && !IsProtocolRequirement)
            // upstream — so it must not move the outcome here.
            bool expected = !isStatic && !isObjCOptional && isRequirement;

            bool includesProperty = ProtocolVtableMembers.IncludesProperty(prop, protocol, closureHandler);
            Assert.True(expected == includesProperty,
                $"IncludesProperty disagreed with the documented slot rule for [{label}]");

            // Exercise the real populator (not a re-encoded predicate) so a future change to
            // ComputePropertyEmissionPlans that re-diverges from IncludesProperty is caught here.
            // Plan keys are carrier-prefixed; a plain protocol routes to the "EveryProtocol" carrier.
            var everyProtocolEmitter = new EveryProtocolEmitter(_typeDatabase, NullLogger.Instance, "TestModule");
            var plans = everyProtocolEmitter.ComputePropertyEmissionPlans(new[] { protocol });
            bool planIncludes = plans.ContainsKey($"EveryProtocol\u0001{prop.Name}|{prop.SwiftTypeSpec}");
            Assert.True(includesProperty == planIncludes,
                $"IncludesProperty and ComputePropertyEmissionPlans diverged for [{label}]");
        }
    }

    [Fact]
    public void EmitProxyClass_SetterReceiver_OptionalString_AppliesConversion()
    {
        // Regression: Protocol property setter receiver marshals Swift ABI type (SwiftOptional<SwiftString>)
        // but the C# interface property uses idiomatic type (string?). The receiver must apply
        // GetReturnConversion to bridge the two — without this, assignment fails at compile time.
        var optionalString = new NamedTypeSpec("Swift.Optional");
        optionalString.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        var protocolDecl = CreateProtocolWithProperty("ConvertProto", "label", hasGetter: false, hasSetter: true, optionalString);
        var output = EmitProxyClass(protocolDecl);

        // The receiver should apply type conversion in the assignment (not just raw "value")
        Assert.Contains("Receive_label_set", output);
        Assert.Contains("?.ToString()", output);
    }

    [Fact]
    public void EmitProxyClass_GetterReceiver_String_UsesUtf8Slice()
    {
        // String returns use Utf8Slice encoding to avoid ARC issues with SwiftString.
        // MarshalToSwiftBuffer<SwiftString> does Unsafe.Write which doesn't retain ARC references,
        // causing crashes when Swift reads the result. Utf8Slice passes raw bytes safely.
        var typeSpec = new NamedTypeSpec("Swift.String");
        var protocolDecl = CreateProtocolWithProperty("StringProto", "name", hasGetter: true, hasSetter: false, typeSpec);
        var output = EmitProxyClass(protocolDecl);

        // Getter should use Utf8Slice encoding instead of SwiftString
        Assert.Contains("Receive_name_get", output);
        Assert.Contains("MarshalStringToUtf8Slice(result)", output);
        Assert.DoesNotContain("new SwiftString(result)", output);
    }

    [Fact]
    public void EmitProxyClass_GetterReceiver_OptionalString_ConvertsToSwiftOptional()
    {
        // Regression (P0 #1): Optional<String> getter must convert string? → SwiftOptional<SwiftString>
        var optionalString = new NamedTypeSpec("Swift.Optional");
        optionalString.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        var protocolDecl = CreateProtocolWithProperty("OptStringProto", "label", hasGetter: true, hasSetter: false, optionalString);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_label_get", output);
        Assert.Contains("SwiftOptional<", output);
        Assert.Contains("new SwiftString(", output);
        Assert.Contains("MarshalToSwiftBuffer(swiftResult)", output);
    }

    [Fact]
    public void EmitProxyClass_GetterReceiver_BlittableType_NoConversion()
    {
        // Non-convertible (blittable) types should NOT get intermediate conversion.
        // F1: Swift.Int properties ARE narrowed (int) and get ABI widening cast (nint)result.
        // Use Swift.Int32 to test a truly non-narrowed blittable type.
        RegisterSwiftInt32();
        var protocolDecl = CreateProtocolWithProperty("IntProto", "count", hasGetter: true, hasSetter: false, new NamedTypeSpec("Swift.Int32"));
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_count_get", output);
        Assert.Contains("MarshalToSwiftBuffer(result)", output);
        Assert.DoesNotContain("swiftResult", output.Substring(output.IndexOf("Receive_count_get")));
    }

    [Fact]
    public void EmitProxyClass_GetterReceiver_OptionalInt_WrapsInSwiftOptional()
    {
        // Regression: Optional<Int32> getter must wrap int? → SwiftOptional<int>.NewSome/NewNone.
        // MarshalToSwiftBuffer uses Unsafe.Write<T> — Nullable<int> is NOT layout-compatible with
        // SwiftOptional<int> (a class with SafeHandle). Without explicit wrapping, raw Nullable<int>
        // bytes are written instead of a proper SwiftOptional allocation.
        RegisterSwiftInt32();
        var optionalInt = new NamedTypeSpec("Swift.Optional");
        optionalInt.GenericParameters.Add(new NamedTypeSpec("Swift.Int32"));
        var protocolDecl = CreateProtocolWithProperty("OptIntProto", "count", hasGetter: true, hasSetter: false, optionalInt);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_count_get", output);
        Assert.Contains("SwiftOptional<", output);
        Assert.Contains(".NewSome(", output);
        Assert.Contains(".NewNone()", output);
        Assert.Contains("MarshalToSwiftBuffer(swiftResult)", output);
    }

    [Fact]
    public void EmitProxyClass_GetterReceiver_OptionalBool_WrapsInSwiftOptional()
    {
        // Regression: Same as Optional<Int> — bool? must be wrapped in SwiftOptional<bool>.
        var optionalBool = new NamedTypeSpec("Swift.Optional");
        optionalBool.GenericParameters.Add(new NamedTypeSpec("Swift.Bool"));
        var protocolDecl = CreateProtocolWithProperty("OptBoolProto", "flag", hasGetter: true, hasSetter: false, optionalBool);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_flag_get", output);
        Assert.Contains("SwiftOptional<", output);
        Assert.Contains(".NewSome(", output);
        Assert.Contains(".NewNone()", output);
        Assert.Contains("MarshalToSwiftBuffer(swiftResult)", output);
    }

    [Fact]
    public void EmitProxyClass_GetterReceiver_OptionalSimpleEnum_WrapsInSwiftOptional()
    {
        // Regression: Optional<SimpleEnum> getter must wrap in SwiftOptional.
        // Register a simple enum type so the factory resolves it.
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("TestModule.MyStatus"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "MyStatus"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyStatus"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
                Kind = TypeRecordKind.Enum,
                RawValueTypeName = "Int"
            })
        });

        var optionalEnum = new NamedTypeSpec("Swift.Optional");
        optionalEnum.GenericParameters.Add(new NamedTypeSpec("TestModule.MyStatus"));
        var protocolDecl = CreateProtocolWithProperty("OptEnumProto", "status", hasGetter: true, hasSetter: false, optionalEnum);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_status_get", output);
        Assert.Contains("SwiftOptional<", output);
        Assert.Contains(".NewSome(", output);
        Assert.Contains(".NewNone()", output);
        Assert.Contains("MarshalToSwiftBuffer(swiftResult)", output);
    }

    [Fact]
    public void EmitProxyClass_GetterReceiver_OptionalClass_UsesDangerousGetHandle()
    {
        // Optional<Class> getter must extract IntPtr via .Payload.DangerousGetHandle()
        // because optType is IntPtr (PInvokeType) but the property value is the public C# class.
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("TestModule.MyService"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "MyService"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyService"),
                MetadataAccessor = "$s10TestModule9MyServiceCMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class
            })
        });

        var optionalClass = new NamedTypeSpec("Swift.Optional");
        optionalClass.GenericParameters.Add(new NamedTypeSpec("TestModule.MyService"));
        var protocolDecl = CreateProtocolWithProperty("OptClassProto", "service", hasGetter: true, hasSetter: true, optionalClass);
        var output = EmitProxyClass(protocolDecl);

        // Getter: must use DangerousGetHandle to extract IntPtr from the class instance
        Assert.Contains("Receive_service_get", output);
        Assert.Contains("DangerousGetHandle()", output);
        Assert.Contains("SwiftOptional<", output);

        // Setter (issue #40): an Optional<class> arrives as a single nil-pointer-optimised
        // word in the borrowed slot, NOT a managed SwiftOptional<MyService>. The receiver must
        // read it via the optional copy-out helper (deref slot + ObjC-aware retain +
        // NewFromPayload), NOT Unsafe.Read<SwiftOptional<MyService>> — a managed class read from
        // raw Swift memory. Scope the guard to the setter body (brace-matched): the witness-
        // dispatch getter, emitted later, does legitimately use MarshalFromSwift<MyService>,
        // so an unscoped check false-trips.
        Assert.Contains("Receive_service_set", output);
        var setterBody = ExtractMethodBody(output, "private static void Receive_service_set(");
        Assert.Contains("MarshalBorrowedOptionalClassFromSlot<TestModule.MyService>(valuePtr)", setterBody);
        Assert.DoesNotContain("MarshalFromSwift<SwiftOptional<TestModule.MyService>>", setterBody);
        Assert.DoesNotContain("(TestModule.MyService?)", setterBody);

        // Witness-dispatch getter (proxy -> Swift): the witness accessor returns the nullable
        // direct-pointer ABI (nil -> IntPtr.Zero, else a +1 retained instance pointer). A pure-Swift
        // class inner adopts that pointer via MarshalFromSwiftObject<T> — the SAME read the concrete
        // impl getter emits (AccessorConversionVisitors' ClassProjection arm), so the proxy and impl
        // paths can't drift. It must NOT use MarshalFromSwift<T>, whose NSObject branch dereferences
        // the pointer (Marshal.ReadIntPtr) — correct for a buffer slot, but a crash for the direct
        // object pointer this ABI returns (the OptionalReferenceWitnessReturn SIGSEGV).
        Assert.Contains("MarshalFromSwiftObject<TestModule.MyService>", output);
        Assert.DoesNotContain("MarshalFromSwift<TestModule.MyService>", output);
    }

    [Fact]
    public void EmitProxyClass_GetterReceiver_OptionalNonFrozenStruct_PassesTypedWrapper()
    {
        // Optional<NonFrozenStruct> getter must pass the typed C# wrapper directly to
        // SwiftOptional<TWrapper>.NewSome — NOT extract via DangerousGetHandle().
        // NonFrozenStructProjection.SwiftContainerGenericType returns the typed wrapper,
        // and SwiftOptional<TWrapper>.NewSome routes through ISwiftObject.MarshalToSwift,
        // which copies the struct's payload bytes by value via VWT.InitializeWithCopy.
        // Lowering to .Payload.DangerousGetHandle() would type-mismatch the SwiftOptional
        // generic parameter and emit Dictionary<nint, …>-shaped bugs at the same ABI
        // boundary as described for raw ISwiftStruct IntPtr dictionary bugs.
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("TestModule.MyConfig"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "MyConfig"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyConfig"),
                MetadataAccessor = "$s10TestModule8MyConfigVMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Struct
            })
        });

        var optionalStruct = new NamedTypeSpec("Swift.Optional");
        optionalStruct.GenericParameters.Add(new NamedTypeSpec("TestModule.MyConfig"));
        var protocolDecl = CreateProtocolWithProperty("OptStructProto", "config", hasGetter: true, hasSetter: true, optionalStruct);
        var output = EmitProxyClass(protocolDecl);

        // Getter: must pass the typed wrapper directly to NewSome — not via DangerousGetHandle.
        Assert.Contains("Receive_config_get", output);
        Assert.Contains("SwiftOptional<TestModule.MyConfig>.NewSome(", output);
        // The Some-arg must be the typed wrapper variable, not the wrapper's IntPtr handle.
        Assert.DoesNotContain("Val.Payload.DangerousGetHandle())", output);

        // Setter: simple nullable cast, no redundant MarshalFromSwift
        Assert.Contains("Receive_config_set", output);
        Assert.DoesNotContain("MarshalFromSwift<TestModule.MyConfig>", output);
    }

    [Fact]
    public void EmitProxyClass_SiblingFanoutAllMiss_PropertyGetter_FailFasts()
    {
        // Finding 14(b): on the sibling-fan-out path, when this interface AND every recorded sibling
        // miss the per-handle lookup, the impl was collected while Swift still held the proxy — the
        // same Design B2 lifetime-invariant violation the no-sibling path catches. The terminal must
        // trip the LOUD FailFastDeadProxyImpl backstop, NOT fabricate a carrier-sized .none/zero buffer
        // (the old silent data-corruption failure mode). It is emitted as `throw FailFastDeadProxyImpl(...)`:
        // the `throw` token supplies the receiver's terminal control-flow exit (CS0161 is syntactic and
        // does NOT consult [DoesNotReturn], so a bare call would not stand in for the terminal return).
        var optionalBool = new NamedTypeSpec("Swift.Optional");
        optionalBool.GenericParameters.Add(new NamedTypeSpec("Swift.Bool"));
        var protocolDecl = CreateProtocolWithProperty("OptBoolDeadProto", "flag", hasGetter: true, hasSetter: false, optionalBool);
        var output = EmitProxyClassWithPropertySibling(protocolDecl, "flag");

        // Find the getter receiver function definition (not the vtable assignment).
        var receiverIdx = output.IndexOf("private static IntPtr Receive_flag_get(");
        Assert.True(receiverIdx >= 0, "Receive_flag_get function definition not found in output");
        var receiverEnd = output.IndexOf("[global::System.Runtime.InteropServices.UnmanagedCallersOnly", receiverIdx + 1);
        if (receiverEnd < 0) receiverEnd = output.Length;
        var receiverBody = output.Substring(receiverIdx, receiverEnd - receiverIdx);

        // The all-siblings-missed terminal throws the FailFastDeadProxyImpl backstop, naming the member
        // and the "all sibling proxies" exhaustion (unique to EmitSiblingFanOutFailFast — the no-sibling
        // backstop says nothing about siblings). Reached via `throw`, never a bare CS0161 call.
        Assert.Contains("throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastDeadProxyImpl(", receiverBody);
        Assert.DoesNotContain("global::System.Environment.FailFast(", receiverBody);
        Assert.Contains("across the primary proxy and all sibling proxies", receiverBody);
        // No fabrication: the old terminal `return MarshalToSwiftBuffer(SwiftOptional<bool>.NewNone())`
        // and the carrier-sized zero buffer are both gone (NewNone still appears INSIDE the success
        // lookup-hit's conversion, but never wrapped directly by MarshalToSwiftBuffer here).
        Assert.DoesNotContain("MarshalToSwiftBuffer(SwiftOptional<bool>.NewNone())", receiverBody);
        Assert.DoesNotContain("AllocZeroedSwiftBuffer", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_SiblingFanoutAllMiss_Method_FailFasts()
    {
        // Same throw-FailFast terminal, exercised on the method-receiver emit site (separate code path
        // from EmitPropertyReceivers) when this interface and every recorded sibling miss. The old code
        // fabricated SwiftOptional<int>.NewNone(); Finding 14(b) replaces it with a loud throw-FailFast.
        RegisterSwiftInt32();
        var optionalInt = new NamedTypeSpec("Swift.Optional");
        optionalInt.GenericParameters.Add(new NamedTypeSpec("Swift.Int32"));
        var protocolDecl = CreateSimpleProtocol("OptIntMethodDeadProto");
        var method = CreateMethodDecl("getMaybe");
        method.CSSignature.Insert(0, new ArgumentDecl
        {
            Name = "",
            PrivateName = "",
            SwiftTypeSpec = optionalInt,
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = null
        });
        protocolDecl.Methods.Add(method);
        var output = EmitProxyClassWithMethodSibling(protocolDecl, method);

        var receiverIdx = output.IndexOf("private static IntPtr Receive_getMaybe_0(");
        Assert.True(receiverIdx >= 0, "Receive_getMaybe_0 function definition not found in output");
        var receiverEnd = output.IndexOf("[global::System.Runtime.InteropServices.UnmanagedCallersOnly", receiverIdx + 1);
        if (receiverEnd < 0) receiverEnd = output.Length;
        var receiverBody = output.Substring(receiverIdx, receiverEnd - receiverIdx);

        Assert.Contains("throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastDeadProxyImpl(", receiverBody);
        Assert.DoesNotContain("global::System.Environment.FailFast(", receiverBody);
        Assert.Contains("across the primary proxy and all sibling proxies", receiverBody);
        Assert.DoesNotContain("MarshalToSwiftBuffer(SwiftOptional<int>.NewNone())", receiverBody);
        Assert.DoesNotContain("AllocZeroedSwiftBuffer", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_SiblingFanoutAllMiss_VoidMethod_FailFasts()
    {
        // A void sibling-method all-miss previously emitted a silent `return;`. Finding 14(b): a
        // dropped side-effect is the same lifetime-invariant violation as a dropped value, so the
        // void terminal throws the FailFast backstop too (`throw FailFastDeadProxyImpl(...)` is
        // well-formed for a void method and is the terminal control-flow exit).
        var protocolDecl = CreateSimpleProtocol("VoidMethodDeadProto");
        var method = CreateMethodDecl("doWork");
        protocolDecl.Methods.Add(method);
        var output = EmitProxyClassWithMethodSibling(protocolDecl, method);

        var receiverIdx = output.IndexOf("private static void Receive_doWork_0(");
        Assert.True(receiverIdx >= 0, "Receive_doWork_0 function definition not found in output");
        var receiverEnd = output.IndexOf("[global::System.Runtime.InteropServices.UnmanagedCallersOnly", receiverIdx + 1);
        if (receiverEnd < 0) receiverEnd = output.Length;
        var receiverBody = output.Substring(receiverIdx, receiverEnd - receiverIdx);

        Assert.Contains("throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastDeadProxyImpl(", receiverBody);
        Assert.DoesNotContain("global::System.Environment.FailFast(", receiverBody);
        Assert.Contains("across the primary proxy and all sibling proxies", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_SiblingFanoutAllMiss_SubscriptGetter_FailFasts()
    {
        // Third emit site: the subscript getter receiver is a separate code path from
        // property getters and method returns, so it gets its own sibling-miss FailFast test.
        RegisterSwiftInt32();
        var optionalInt = new NamedTypeSpec("Swift.Optional");
        optionalInt.GenericParameters.Add(new NamedTypeSpec("Swift.Int32"));
        var protocolDecl = CreateSimpleProtocol("OptSubscriptDeadProto");
        var subscript = new SubscriptDecl
        {
            Name = "subscript",
            MangledName = "$s7IndexedP9subscriptSiSgSicig",
            ReturnTypeSpec = optionalInt,
            IndexParameters = new List<ArgumentDecl>
            {
                new()
                {
                    Name = "index",
                    PrivateName = "index",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            IsStatic = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("subscript_get") }
            },
            ParentDecl = null,
            ModuleDecl = null
        };
        protocolDecl.Subscripts.Add(subscript);

        var output = EmitProxyClassWithSubscriptSibling(protocolDecl, subscript, 0);

        var receiverIdx = output.IndexOf("private static IntPtr Receive_subscript_0_get(");
        Assert.True(receiverIdx >= 0, "Receive_subscript_0_get function definition not found in output");
        var receiverEnd = output.IndexOf("[global::System.Runtime.InteropServices.UnmanagedCallersOnly", receiverIdx + 1);
        if (receiverEnd < 0) receiverEnd = output.Length;
        var receiverBody = output.Substring(receiverIdx, receiverEnd - receiverIdx);

        // The subscript all-siblings-missed terminal throws the FailFast backstop (Finding 14(b)), never
        // fabricating a carrier .none or a zero buffer.
        Assert.Contains("throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastDeadProxyImpl(", receiverBody);
        Assert.DoesNotContain("global::System.Environment.FailFast(", receiverBody);
        Assert.Contains("across the primary proxy and all sibling proxies", receiverBody);
        Assert.DoesNotContain("MarshalToSwiftBuffer(SwiftOptional<int>.NewNone())", receiverBody);
        Assert.DoesNotContain("AllocZeroedSwiftBuffer", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_DeadImplTerminal_BranchesOnTheCarrierLane()
    {
        // A receiver thunk is static and shared by every proxy of its protocol, so which lane a
        // particular carrier is on cannot be decided at emission — it is a property of the
        // conformer-box handle. The terminal therefore ASKS, at run time, and does two different
        // things: a consumer-owned carrier degrades (a collected implementation there is reachable
        // from ordinary application code — Swift can hold the box through a reference the consumer
        // never sees), while a Swift-rooted carrier still takes the process down (a null resolve
        // there means something broke the tracker's pairing).
        var protocolDecl = CreateProtocolWithProperty("LaneProto", "flag", hasGetter: true, hasSetter: false,
            new NamedTypeSpec("Swift.Bool"));
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_flag_get(");

        var laneQuery = receiverBody.IndexOf("global::Swift.Runtime.ProxyLifetimeTracker.IsConsumerOwnedCarrier(handle)", StringComparison.Ordinal);
        var report = receiverBody.IndexOf("global::Swift.Runtime.ProxyDegradation.ReportCollectedImpl(handle,", StringComparison.Ordinal);
        var failFast = receiverBody.IndexOf("throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastDeadProxyImpl(", StringComparison.Ordinal);

        Assert.True(laneQuery >= 0, "the terminal asks which lane the carrier is on");
        Assert.True(report > laneQuery, "the consumer-owned arm reports the degradation before answering");
        Assert.True(failFast > report, "the Swift-rooted arm still fails fast, and does so on the OTHER side of the branch");

        // The degraded answer is the return type's identity value, produced through the same
        // marshalling the live path uses rather than a fabricated buffer.
        Assert.Contains("false", receiverBody.Substring(report, failFast - report));
        Assert.DoesNotContain("AllocZeroedSwiftBuffer", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_DeadImplTerminal_SwiftRootedMessageDescribesItsOwnInvariant()
    {
        // The loud terminal's message is the only explanation anyone gets before the process dies,
        // so it has to describe the lane it actually fires on: a Swift-rooted carrier's impl cannot
        // be collected while Swift holds the box, which makes a null resolve an invariant violation
        // rather than the ordinary lifetime mistake the consumer-owned lane degrades for.
        var protocolDecl = CreateProtocolWithProperty("LaneMessageProto", "flag", hasGetter: true, hasSetter: false,
            new NamedTypeSpec("Swift.Bool"));
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("rooted by Swift liveness", output);
    }

    [Fact]
    public void EmitProxyClass_VoidReceiver_ConsumerOwnedArmDropsTheCallInsteadOfDispatching()
    {
        // A void requirement has nothing to hand back, so the degraded answer is simply not to
        // happen — the same thing Swift does when a weak delegate has gone nil. The arm must RETURN,
        // not fall through: everything after the terminal dereferences the implementation that is
        // not there.
        var protocolDecl = CreateProtocolWithProperty("VoidLaneProto", "flag", hasGetter: false, hasSetter: true,
            new NamedTypeSpec("Swift.Bool"));
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static void Receive_flag_set(");

        var laneQuery = receiverBody.IndexOf("global::Swift.Runtime.ProxyLifetimeTracker.IsConsumerOwnedCarrier(handle)", StringComparison.Ordinal);
        var report = receiverBody.IndexOf("global::Swift.Runtime.ProxyDegradation.ReportCollectedImpl(handle,", StringComparison.Ordinal);
        var failFast = receiverBody.IndexOf("throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastDeadProxyImpl(", StringComparison.Ordinal);

        Assert.True(laneQuery >= 0, "the void terminal asks which lane the carrier is on too");
        Assert.True(report > laneQuery && failFast > report,
            "the consumer-owned arm reports, the Swift-rooted arm fails fast");
        Assert.Contains("return;", receiverBody.Substring(report, failFast - report));
    }

    [Fact]
    public void EmitProxyClass_CollectionOfExistentialReceiver_ConsumerOwnedArmAnswersTheEmptyCollection()
    {
        // The element type of a COLLECTION is not part of the "can this be synthesized?" question.
        // Swift's empty array needs no element instance and no element metadata, so `[any P]` has a
        // perfectly good "nothing here" value even though a bare `any P` does not. Emission threads
        // the live element conversion through the degraded expression, but over an empty sequence it
        // is never enumerated — no proxy is built for an element that does not exist.
        RegisterProtocol("Marker");
        var arrayOfExistential = new NamedTypeSpec("Swift.Array");
        arrayOfExistential.GenericParameters.Add(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Marker") }));

        var protocolDecl = CreateProtocolWithProperty("MarkerListProto", "items", hasGetter: true, hasSetter: false,
            arrayOfExistential);
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_items_get(");

        Assert.DoesNotContain("FailFastUnsatisfiableReturn", receiverBody);
        Assert.Contains("global::System.Array.Empty<", receiverBody);

        // …and it is the DEGRADED arm that produces it, not the live path.
        var report = receiverBody.IndexOf("global::Swift.Runtime.ProxyDegradation.ReportCollectedImpl(handle,", StringComparison.Ordinal);
        var failFast = receiverBody.IndexOf("throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastDeadProxyImpl(", StringComparison.Ordinal);
        Assert.True(report >= 0 && failFast > report, "the terminal still branches on the carrier lane");
        Assert.Contains("global::System.Array.Empty<", receiverBody.Substring(report, failFast - report));
    }

    [Fact]
    public void EmitProxyClass_OptionalArrayReceiver_ConsumesTheArrayItBuilt()
    {
        // The receiver getter builds a SwiftArray from the conformer's list and wraps it in an
        // optional, which stores a copy. The array built for the copy is consumed, not left to its
        // finalizer holding its storage and every element reference in it.
        RegisterSwiftInt32();
        RegisterSwiftOptional();
        var optionalArray = new NamedTypeSpec("Swift.Optional");
        optionalArray.GenericParameters.Add(new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.Int32")));
        var protocolDecl = CreateProtocolWithProperty("OptListProto", "items", hasGetter: true, hasSetter: false, optionalArray);
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_items_get(");

        Assert.Contains(".NewSomeConsuming(SwiftArray<", receiverBody);
        Assert.DoesNotContain(".NewSome(SwiftArray<", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_CollectionReceiver_ReleasesTheCollectionOnceCopiedForSwift()
    {
        // MarshalToSwiftBuffer copies the collection the receiver built into the buffer Swift takes,
        // so the built one gives its storage and element references back right there, on the live and
        // the degraded exit alike, instead of holding them until its finalizer runs.
        RegisterSwiftInt32();
        var array = new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.Int32"));
        var protocolDecl = CreateProtocolWithProperty("ListProto", "items", hasGetter: true, hasSetter: false, array);
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_items_get(");

        Assert.Contains("using var swiftResult = SwiftArray<", receiverBody);
        Assert.Contains("using var __degradedSwift = SwiftArray<", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_BareExistentialReceiver_KeepsTheUnsatisfiableTerminal()
    {
        // The control that keeps the collection arm from over-widening. `any P` is not
        // `Optional<any P>`: there is no value of the type to hand back, so the degraded arm must
        // refuse rather than fabricate one. If this ever goes green, the emitter started
        // synthesizing a value for a type Swift has none of.
        RegisterProtocol("Boxable");
        var protocolDecl = CreateProtocolWithProperty("BareExistentialProto", "box", hasGetter: true, hasSetter: false,
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Boxable") }));
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_box_get(");

        Assert.Contains("global::Swift.Runtime.ProxyDegradation.FailFastUnsatisfiableReturn(", receiverBody);
        Assert.DoesNotContain("global::System.Array.Empty<", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_NonOptionalPointerReturn_KeepsTheUnsatisfiableTerminal()
    {
        // A Swift pointer projects to System.IntPtr, and `default(IntPtr)` is the null address. But a
        // non-optional UnsafeMutablePointer excludes null from its inhabitants — Swift is entitled to
        // dereference whatever the getter returns — so the zeroed form is a well-formed bit pattern
        // that is NOT a value of the type. Handing it back would turn a collected implementation into
        // a null dereference inside Swift, which is a worse outcome than saying so out loud.
        var pointer = new NamedTypeSpec("Swift.UnsafeMutablePointer");
        pointer.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var protocolDecl = CreateProtocolWithProperty("PointerReturnProto", "buffer", hasGetter: true,
            hasSetter: false, pointer);
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_buffer_get(");

        Assert.Contains("global::Swift.Runtime.ProxyDegradation.FailFastUnsatisfiableReturn(", receiverBody);
        Assert.DoesNotContain("var __degraded = default(System.IntPtr)", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_OptionalPointerReturn_StillDegradesToNil()
    {
        // The control for the arm above. `UnsafeMutablePointer<Int>?` is a DIFFERENT type whose nil
        // IS an inhabitant (Swift spells it with the same null representation), so the refusal must
        // be keyed on the pointer being non-optional, not on pointers as a family.
        var pointer = new NamedTypeSpec("Swift.UnsafeMutablePointer");
        pointer.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var optionalPointer = new NamedTypeSpec("Swift.Optional");
        optionalPointer.GenericParameters.Add(pointer);
        var protocolDecl = CreateProtocolWithProperty("OptionalPointerReturnProto", "buffer", hasGetter: true,
            hasSetter: false, optionalPointer);
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_buffer_get(");

        Assert.DoesNotContain("global::Swift.Runtime.ProxyDegradation.FailFastUnsatisfiableReturn(", receiverBody);
        Assert.Contains("var __degraded = default(", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_FrozenStructWithPointerField_KeepsTheUnsatisfiableTerminal()
    {
        // The nested form of the arm above. A frozen struct is blittable, so the whole aggregate
        // crosses the boundary as bytes — but blittability describes TRANSPORT, not inhabitance. A
        // struct holding a non-optional UnsafeRawPointer has no all-zero value: Swift may load through
        // that field the moment it receives the struct, so zeroing it is a null dereference with an
        // extra hop. The refusal must reach through the aggregate, not stop at its outer type.
        RegisterFrozenStruct("TestModule.PointerHolder", "p8");
        var protocolDecl = CreateProtocolWithProperty("PointerHolderProto", "holder", hasGetter: true,
            hasSetter: false, new NamedTypeSpec("TestModule.PointerHolder"));
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_holder_get(");

        Assert.Contains("global::Swift.Runtime.ProxyDegradation.FailFastUnsatisfiableReturn(", receiverBody);
        Assert.DoesNotContain("var __degraded = default(", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_FrozenStructWithNestedPointerField_KeepsTheUnsatisfiableTerminal()
    {
        // One level down. The parser flattens a nested frozen struct into its parent's field layout,
        // so a pointer buried inside a member aggregate surfaces as a 'p' fragment on the OUTER type —
        // which is exactly what makes a recursive answer possible from the emitter's type record. If
        // this goes green, the check started reading only the outer struct's own declared fields.
        RegisterFrozenStruct("TestModule.InnerPointerHolder", "p8");
        RegisterFrozenStruct("TestModule.OuterHolder", "i8,p8");
        var protocolDecl = CreateProtocolWithProperty("OuterHolderProto", "holder", hasGetter: true,
            hasSetter: false, new NamedTypeSpec("TestModule.OuterHolder"));
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_holder_get(");

        Assert.Contains("global::Swift.Runtime.ProxyDegradation.FailFastUnsatisfiableReturn(", receiverBody);
        Assert.DoesNotContain("var __degraded = default(", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_NumericOnlyFrozenStruct_StillDegradesToZero()
    {
        // The positive control that keeps the two arms above from swallowing the common case. Every
        // field here is a numeric scalar whose zero is the language's own zero, so the all-zero
        // aggregate IS a value of the type and the consumer-owned lane can still answer with it
        // instead of killing the process.
        RegisterFrozenStruct("TestModule.Extent", "i8,f8");
        var protocolDecl = CreateProtocolWithProperty("ExtentProto", "extent", hasGetter: true,
            hasSetter: false, new NamedTypeSpec("TestModule.Extent"));
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_extent_get(");

        Assert.DoesNotContain("global::Swift.Runtime.ProxyDegradation.FailFastUnsatisfiableReturn(", receiverBody);
        Assert.Contains("var __degraded = default(", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_FrozenStructWithUnclassifiedLayout_KeepsTheUnsatisfiableTerminal()
    {
        // The fail-closed edge. When the parser could not classify every stored field it persists NO
        // layout at all, so the emitter knows nothing about the contents — and "I could not tell" must
        // read as "not proven", never as "no pointers found". A struct whose size was never measured
        // (InlineSize absent) cannot claim the empty-struct exemption either.
        RegisterFrozenStruct("TestModule.OpaqueAggregate", abiFieldLayout: null);
        var protocolDecl = CreateProtocolWithProperty("OpaqueAggregateProto", "value", hasGetter: true,
            hasSetter: false, new NamedTypeSpec("TestModule.OpaqueAggregate"));
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_value_get(");

        Assert.Contains("global::Swift.Runtime.ProxyDegradation.FailFastUnsatisfiableReturn(", receiverBody);
        Assert.DoesNotContain("var __degraded = default(", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_NonOptionalClosureGetter_ConsumerOwnedArmAnswersANoOpClosure()
    {
        // A non-optional `() -> Void` requirement has no nil to bind: the Swift side of the getter
        // reads the function-pointer word and traps when it is null. Handing back the zeroed buffer
        // would make a collected implementation kill the process on the lane whose whole purpose is
        // that it does not. The identity value of `() -> Void` is the closure that does nothing, and
        // the receiver already owns one: its own thunk, which returns immediately on a zero context.
        var protocolDecl = CreateProtocolWithProperty("ClosureGetterProto", "onTick", hasGetter: true,
            hasSetter: false, EscapingVoidClosure());
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_onTick_get(");

        var report = receiverBody.IndexOf("global::Swift.Runtime.ProxyDegradation.ReportCollectedImpl(handle,", StringComparison.Ordinal);
        var failFast = receiverBody.IndexOf("throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastDeadProxyImpl(", StringComparison.Ordinal);
        Assert.True(report >= 0 && failFast > report, "the terminal branches on the carrier lane");

        var degradedArm = receiverBody.Substring(report, failFast - report);
        Assert.Contains("*(IntPtr*)buf = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, void>)&_PropClosureThunk_onTick;", degradedArm);
        Assert.Contains("return buf;", degradedArm);
        // The context word stays zero (AllocZeroed), which is what makes the thunk a no-op.
        Assert.DoesNotContain("buf + IntPtr.Size", degradedArm);
    }

    [Fact]
    public void EmitProxyClass_OptionalClosureGetter_ConsumerOwnedArmAnswersNil()
    {
        // The control. An `Optional` closure slot DOES have a nil, and the zeroed buffer already is
        // it, so this arm must keep handing back the untouched buffer — writing a live function
        // pointer here would turn a collected implementation into a closure the consumer never set.
        var optionalClosure = new NamedTypeSpec("Swift.Optional");
        optionalClosure.GenericParameters.Add(new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty));
        var protocolDecl = CreateProtocolWithProperty("OptionalClosureGetterProto", "onTick", hasGetter: true,
            hasSetter: false, optionalClosure);
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_onTick_get(");

        var report = receiverBody.IndexOf("global::Swift.Runtime.ProxyDegradation.ReportCollectedImpl(handle,", StringComparison.Ordinal);
        var failFast = receiverBody.IndexOf("throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastDeadProxyImpl(", StringComparison.Ordinal);
        Assert.True(report >= 0 && failFast > report, "the terminal branches on the carrier lane");

        var degradedArm = receiverBody.Substring(report, failFast - report);
        Assert.DoesNotContain("delegate* unmanaged[Cdecl]", degradedArm);
        Assert.Contains("return buf;", degradedArm);
    }

    [Fact]
    public void EmitProxyClass_ClosureReturningMethod_ConsumerOwnedArmAnswersANoOpClosure()
    {
        // Same shape on the method receiver, which is a separate emit site. The gate admits only a
        // NON-optional `() -> Void` return here, so there is no nil arm to preserve.
        var protocolDecl = CreateSimpleProtocol("ClosureMethodProto");
        var method = CreateMethodDecl("makeTick");
        method.CSSignature[0] = new ArgumentDecl
        {
            Name = "",
            PrivateName = "",
            SwiftTypeSpec = EscapingVoidClosure(),
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = null
        };
        protocolDecl.Methods.Add(method);
        var output = EmitProxyClass(protocolDecl);
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_makeTick_0(");

        var report = receiverBody.IndexOf("global::Swift.Runtime.ProxyDegradation.ReportCollectedImpl(handle,", StringComparison.Ordinal);
        var failFast = receiverBody.IndexOf("throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastDeadProxyImpl(", StringComparison.Ordinal);
        Assert.True(report >= 0 && failFast > report, "the terminal branches on the carrier lane");

        var degradedArm = receiverBody.Substring(report, failFast - report);
        Assert.Contains("*(IntPtr*)buf = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, void>)&_MethodClosureThunk_makeTick_0;", degradedArm);
        Assert.Contains("return buf;", degradedArm);
    }

    [Fact]
    public void EmitProxyClass_SiblingFanoutAllMiss_PropertySetter_TakesTheTwoLaneTerminal()
    {
        // A fan-out receiver that exhausts every candidate proxy is in exactly the same state as a
        // no-sibling receiver whose single resolve returned null: no live implementation. The setter
        // fan-out used to fall off the end of its lookup chain instead — reaching the UCO envelope's
        // catch-all with no diagnostic and no lane split, so a consumer-owned carrier neither
        // reported nor visibly dropped the write.
        var protocolDecl = CreateProtocolWithProperty("SetterFanOutProto", "flag", hasGetter: false,
            hasSetter: true, new NamedTypeSpec("Swift.Bool"));
        var output = EmitProxyClassWithPropertySibling(protocolDecl, "flag", siblingHasSetter: true);
        var receiverBody = ExtractReceiverBody(output, "private static void Receive_flag_set(");

        var report = receiverBody.IndexOf("global::Swift.Runtime.ProxyDegradation.ReportCollectedImpl(handle,", StringComparison.Ordinal);
        var failFast = receiverBody.IndexOf("throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastDeadProxyImpl(", StringComparison.Ordinal);
        Assert.True(report >= 0, "the all-siblings-missed setter reports the degradation");
        Assert.True(failFast > report, "…and the Swift-rooted arm still fails fast on the other side of the branch");
        Assert.Contains("across the primary proxy and all sibling proxies", receiverBody);
        Assert.Contains("return;", receiverBody.Substring(report, failFast - report));
    }

    [Fact]
    public void EmitProxyClass_SiblingFanoutAllMiss_ClosureGetter_TakesTheTwoLaneTerminal()
    {
        // The closure getter's fan-out fell through to a bare `return buf;` — a zeroed pair with no
        // report on either lane, which on a non-optional slot is the null function pointer Swift
        // traps on. It takes the same terminal as its no-sibling twin, degraded value included.
        var protocolDecl = CreateProtocolWithProperty("ClosureFanOutProto", "onTick", hasGetter: true,
            hasSetter: false, EscapingVoidClosure());
        var output = EmitProxyClassWithPropertySibling(protocolDecl, "onTick");
        var receiverBody = ExtractReceiverBody(output, "private static IntPtr Receive_onTick_get(");

        var report = receiverBody.IndexOf("global::Swift.Runtime.ProxyDegradation.ReportCollectedImpl(handle,", StringComparison.Ordinal);
        var failFast = receiverBody.IndexOf("throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastDeadProxyImpl(", StringComparison.Ordinal);
        Assert.True(report >= 0 && failFast > report, "the all-siblings-missed closure getter branches on the lane");
        Assert.Contains("across the primary proxy and all sibling proxies", receiverBody);
        Assert.Contains("*(IntPtr*)buf = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, void>)&_PropClosureThunk_onTick;",
            receiverBody.Substring(report, failFast - report));
    }

    /// <summary>
    /// An <c>@escaping () -&gt; Void</c> closure — the only shape the reverse-dispatch closure path
    /// accepts (<c>EveryProtocolEmitter.IsDispatchableClosureShape</c> requires the escaping
    /// attribute on a bare closure; an <c>Optional</c> closure is escaping by construction).
    /// </summary>
    private static ClosureTypeSpec EscapingVoidClosure()
    {
        var closure = new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty);
        closure.Attributes.Add(new TypeSpecAttribute("escaping"));
        return closure;
    }

    /// <summary>
    /// Slices out one receiver function body: from its definition up to the next
    /// <c>[UnmanagedCallersOnly]</c> attribute (i.e. the start of the following receiver).
    /// </summary>
    private static string ExtractReceiverBody(string output, string signature)
    {
        var start = output.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} not found in output");
        var end = output.IndexOf("[global::System.Runtime.InteropServices.UnmanagedCallersOnly", start + 1, StringComparison.Ordinal);
        if (end < 0) end = output.Length;
        return output.Substring(start, end - start);
    }

    #endregion

    #region Inout Write-Back Tests

    private static MethodDecl CreateInOutMethodDecl(string name, TypeSpec paramType)
    {
        var method = CreateMethodDecl(name);
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "value",
            PrivateName = "value",
            SwiftTypeSpec = paramType,
            IsInOut = true,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = null
        });
        return method;
    }

    [Fact]
    public void EmitProxyClass_InOutIntParam_WritesValueBackAfterImplCall()
    {
        // The Swift witness hands C# a pointer to its copy and assigns the copy back afterwards, so the
        // receiver must store the implementation's ref result into that slot, not only read from it.
        RegisterSwiftIntType();
        var protocolDecl = CreateSimpleProtocol("Counter");
        protocolDecl.Methods.Add(CreateInOutMethodDecl("bump", new NamedTypeSpec("Swift.Int")));

        var output = EmitProxyClass(protocolDecl);
        var body = ExtractReceiverBody(output, "private static void Receive_bump_0(");

        var call = body.IndexOf(".Bump(ref ", StringComparison.Ordinal);
        var writeBack = body.IndexOf("SwiftMarshal.ReplaceValueInSlot<", StringComparison.Ordinal);
        Assert.True(call >= 0, body);
        Assert.True(writeBack > call, body);
    }

    [Fact]
    public void EmitProxyClass_InOutStringParam_WritesSwiftStringBack()
    {
        RegisterSwiftString();
        var protocolDecl = CreateSimpleProtocol("Suffixer");
        protocolDecl.Methods.Add(CreateInOutMethodDecl("append", new NamedTypeSpec("Swift.String")));

        var output = EmitProxyClass(protocolDecl);
        var body = ExtractReceiverBody(output, "private static void Receive_append_0(");

        var call = body.IndexOf(".Append(ref ", StringComparison.Ordinal);
        var writeBack = body.IndexOf("SwiftMarshal.ReplaceValueInSlot<Swift.SwiftString>(", StringComparison.Ordinal);
        Assert.True(call >= 0, body);
        Assert.True(writeBack > call, body);
    }

    [Fact]
    public void EmitProxyClass_InOutClassParam_ReplacesRetainedReference()
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("TestModule.Token"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Token"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Token"),
                MetadataAccessor = "$s10TestModule5TokenCMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class
            })
        });
        var protocolDecl = CreateSimpleProtocol("TokenSwapper");
        protocolDecl.Methods.Add(CreateInOutMethodDecl("swap", new NamedTypeSpec("TestModule.Token")));

        var output = EmitProxyClass(protocolDecl);
        var body = ExtractReceiverBody(output, "private static void Receive_swap_0(");

        var call = body.IndexOf(".Swap(ref ", StringComparison.Ordinal);
        var writeBack = body.IndexOf("SwiftMarshal.ReplaceClassReferenceInSlot(", StringComparison.Ordinal);
        Assert.True(call >= 0, body);
        Assert.True(writeBack > call, body);
        Assert.DoesNotContain("ReplaceValueInSlot", body);
    }

    [Fact]
    public void EmitProxyClass_ByValueParam_EmitsNoWriteBack()
    {
        RegisterSwiftIntType();
        var protocolDecl = CreateSimpleProtocol("Counter");
        var method = CreateInOutMethodDecl("observe", new NamedTypeSpec("Swift.Int"));
        method.CSSignature[^1].IsInOut = false;
        protocolDecl.Methods.Add(method);

        var output = EmitProxyClass(protocolDecl);
        var body = ExtractReceiverBody(output, "private static void Receive_observe_0(");

        Assert.DoesNotContain("ReplaceValueInSlot", body);
        Assert.DoesNotContain("ReplaceClassReferenceInSlot", body);
    }

    // Forward direction: the proxy lends Swift an inout slot and reads it back in a finally, so the
    // value Swift last assigned reaches the ref parameter whether the requirement returns or throws.

    [Fact]
    public void EmitProxyClass_ForwardInOutIntParam_ReadsSlotBackInFinally()
    {
        RegisterSwiftIntType();
        var protocolDecl = CreateSimpleProtocol("Counter");
        protocolDecl.Methods.Add(CreateInOutMethodDecl("bump", new NamedTypeSpec("Swift.Int")));

        var output = EmitProxyClass(protocolDecl);

        AssertReadBackAfterDispatch(output, "var arg0Slice = value;", "value = arg0Slice;");
    }

    [Fact]
    public void EmitProxyClass_ForwardInOutStringParam_LendsStringCell()
    {
        // Registered as the real standard-library record is: a frozen struct holding a reference,
        // which the indirect-struct predicate also matches. String must still lend a String cell.
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("Swift.String"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSSWsMA",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct
            })
        });
        var protocolDecl = CreateSimpleProtocol("Suffixer");
        protocolDecl.Methods.Add(CreateInOutMethodDecl("append", new NamedTypeSpec("Swift.String")));

        var output = EmitProxyClass(protocolDecl);

        AssertReadBackAfterDispatch(output,
            "SwiftMarshal.AllocateInOutStringCell(value)",
            "value = global::Swift.Runtime.InteropServices.SwiftMarshal.TakeInOutStringCell(arg0Slice);");
        // A by-value String crosses as a pinned UTF-8 slice; the inout cell replaces it.
        Assert.DoesNotContain("Encoding.UTF8.GetBytes(value ??", output);
    }

    [Fact]
    public void EmitProxyClass_ForwardInOutClassParam_LendsRetainedReference()
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("TestModule.Token"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Token"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Token"),
                MetadataAccessor = "$s10TestModule5TokenCMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class
            })
        });
        var protocolDecl = CreateSimpleProtocol("TokenSwapper");
        protocolDecl.Methods.Add(CreateInOutMethodDecl("swap", new NamedTypeSpec("TestModule.Token")));

        var output = EmitProxyClass(protocolDecl);

        AssertReadBackAfterDispatch(output,
            "Arc.UnknownObjectRetain(arg0Slice);",
            "SwiftMarshal.AdoptInOutClassReference(ref value, arg0Slice);");
    }

    private static void AssertReadBackAfterDispatch(string output, string declaration, string readBack)
    {
        var declared = output.IndexOf(declaration, StringComparison.Ordinal);
        Assert.True(declared >= 0, output);
        var tryBlock = output.IndexOf("try", declared, StringComparison.Ordinal);
        var dispatch = output.IndexOf("(IntPtr)(&arg0Slice)", declared, StringComparison.Ordinal);
        var finallyBlock = output.IndexOf("finally", declared, StringComparison.Ordinal);
        var readBackAt = output.IndexOf(readBack, declared, StringComparison.Ordinal);
        Assert.True(tryBlock > declared && dispatch > tryBlock, output);
        Assert.True(finallyBlock > dispatch && readBackAt > finallyBlock, output);
    }

    #endregion

    #region ISwiftObject Implementation Tests

    [Fact]
    public void EmitProxyClass_SwiftObjectSurfaceProvidesMetadataPayloadAndMarshalling()
    {
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("public static TypeMetadata GetTypeMetadata()", output);

        Assert.Contains("public static ISwiftObject NewFromPayload(IntPtr payload)", output);

        Assert.Contains("public int MarshalToSwift(ref Span<byte> swiftDestSpan)", output);

        Assert.Contains("throw new NotSupportedException(", output);
        Assert.Contains("Protocol conformance descriptor is not available for proxy types", output);
        Assert.Contains("EveryProtocol's witness table", output);
    }

    #endregion

    #region NativeMethods Tests

    [Fact]
    public void EmitProxyClass_DllImportUsesAsyncLibraryName()
    {
        _typeDatabase.AsyncLibraryName = "DocScanSwiftBindings";
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("LibraryImport(\"DocScanSwiftBindings\"", output);
        Assert.DoesNotContain("LibraryImport(\"SwiftBindings\"", output);
    }

    #endregion

    #region Protocol Conformance Filtering Tests

    [Fact]
    public void EmitProxyClass_SkipsProtocolsWithSelfRequirement()
    {
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false);
        protocolDecl.HasSelfRequirement = true;

        var output = EmitProxyClass(protocolDecl);

        Assert.DoesNotContain("public unsafe class TestProtocolProxy", output);
    }

    [Fact]
    public void EmitProxyClass_SkipsProtocolsWithAssociatedTypes()
    {
        // Protocols with associated types would create generic proxy classes,
        // but C# doesn't allow [UnmanagedCallersOnly] or [DllImport] in generic types.
        // So we skip proxy generation for these protocols.
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false);
        protocolDecl.AssociatedTypes.Add(new AssociatedTypeDecl { Name = "Element" });

        var output = EmitProxyClass(protocolDecl);

        // Verify no proxy class is generated
        Assert.DoesNotContain("public unsafe class TestProtocolProxy", output);
    }

    [Fact]
    public void EmitProxyClass_SkipsProtocolsWithMultipleAssociatedTypes()
    {
        // Protocols with multiple associated types would also be skipped
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false);
        protocolDecl.AssociatedTypes.Add(new AssociatedTypeDecl { Name = "Key" });
        protocolDecl.AssociatedTypes.Add(new AssociatedTypeDecl { Name = "Value" });

        var output = EmitProxyClass(protocolDecl);

        // Verify no proxy class is generated
        Assert.DoesNotContain("TestProtocolProxy", output);
    }

    [Fact]
    public void EmitProxyClass_EmptyProtocol_GeneratesProxyClass()
    {
        // Protocols with no implementable instance members still need proxy classes —
        // return types like ILayoutConstraintItem require a proxy constructor.
        // The emission code gracefully handles zero members (loops iterate zero times).
        var protocolDecl = CreateSimpleProtocol("EmptyProtocol");

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("public unsafe partial class EmptyProtocolProxy", output);
        Assert.Contains(": IEmptyProtocol, ISwiftObject, IDisposable", output);
        // Constructor and ISwiftObject implementation still emitted
        Assert.Contains("public unsafe EmptyProtocolProxy(IEmptyProtocol implementation)", output);
        Assert.Contains("public EmptyProtocolProxy(ExistentialContainer1 container, bool ownsContainer = false)", output);
        Assert.Contains("public static TypeMetadata GetTypeMetadata()", output);
    }

    [Fact]
    public void EmitProxyClass_EmptyProtocol_WithInheritedRequirements_StillGeneratesProxy()
    {
        // The inherited requirements guard is intentionally disabled — InheritedProtocols
        // was recently populated but enabling the guard would skip proxy emission for
        // protocols that previously worked. The proxy is still generated even for
        // empty protocols with inherited requirements.
        var protocolDecl = CreateSimpleProtocol("DerivedProtocol");
        protocolDecl.InheritedProtocols.Add(new NamedTypeSpec("TestModule.BaseProtocol"));

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("DerivedProtocolProxy", output);
    }

    [Fact]
    public void EmitProxyClass_EmptyProtocol_InheritingOnlyAnyObject_GeneratesProxy()
    {
        // AnyObject is filtered out of inherited interface lists, so a protocol
        // inheriting only AnyObject is effectively empty — safe to generate proxy.
        var protocolDecl = CreateSimpleProtocol("MarkerProtocol");
        protocolDecl.InheritedProtocols.Add(new NamedTypeSpec("Swift.AnyObject"));

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("public unsafe partial class MarkerProtocolProxy", output);
    }

    [Fact]
    public void EmitProxyClass_SubscriptEmitsReceiversAndGuardedIndexer()
    {
        var protocolDecl = CreateSimpleProtocol("IndexedProtocol");
        protocolDecl.Subscripts.Add(new SubscriptDecl
        {
            Name = "subscript",
            MangledName = "$s7IndexedP9subscriptS2icig",
            ReturnTypeSpec = new NamedTypeSpec("Swift.Int"),
            IndexParameters = new List<ArgumentDecl>
            {
                new()
                {
                    Name = "index",
                    PrivateName = "index",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            IsStatic = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("subscript_get") },
                new SetAccessorDecl { Method = CreateMethodDecl("subscript_set") }
            },
            ParentDecl = null,
            ModuleDecl = null
        });

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("private static IntPtr Receive_subscript_0_get(", output);
        Assert.Contains("private static void Receive_subscript_0_set(", output);
        Assert.Contains("public Swift.AnyType this[Swift.AnyType index]", output);

        Assert.Contains("Cannot get subscript", output);
        Assert.Contains("Cannot set subscript", output);
    }

    [Fact]
    public void EmitProxyClass_WithDuplicateMethodSignatures_EmitsSingleReceiver()
    {
        var protocolDecl = CreateSimpleProtocol("DuplicateProtocol");
        protocolDecl.Methods.Add(CreateMethodDecl("refresh"));
        protocolDecl.Methods.Add(CreateMethodDecl("refresh"));

        var output = EmitProxyClass(protocolDecl);

        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(output, "private static void Receive_refresh_0("));
    }

    [Fact]
    public void EmitProxyClass_WithTupleReturnMethod_UsesValueTupleSignature()
    {
        var protocolDecl = CreateSimpleProtocol("TupleProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "decompose",
            MangledName = "$s12TupleProtocol9decomposeSi_SbtF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = new TupleTypeSpec(new List<TypeSpec>
                    {
                        new NamedTypeSpec("Swift.Int"),
                        new NamedTypeSpec("Swift.Bool")
                    }),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Factory returns null for tuple (Swift.Int not in test DB), but fallback
        // resolves elements individually: Swift.Int → AnyType, Swift.Bool → bool (well-known)
        Assert.Contains("public (Swift.AnyType, bool) Decompose()", output);
    }

    [Fact]
    public void EmitProxyClass_WithClosureParameter_UsesActionSignature()
    {
        var protocolDecl = CreateSimpleProtocol("ClosureProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "apply",
            MangledName = "$s14ClosureProtocol5applyyyySiXEF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                },
                new()
                {
                    Name = "callback",
                    PrivateName = "callback",
                    SwiftTypeSpec = new ClosureTypeSpec(
                        arguments: new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int") }),
                        returnType: TupleTypeSpec.Empty),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("public void Apply(Action<Swift.AnyType> callback)", output);
    }

    [Fact]
    public void EmitProxyClass_WithProtocolCompositionProperty_UsesCompositionInterface()
    {
        // Protocol compositions produce a combined interface name (IP1AndP2) via
        // ExistentialHandler.GetCompositionInterfaceName. The factory routes through
        // ExistentialProjection which uses GetPublicExistentialType. Both protocols
        // must be registered in the TypeDatabase — the multi-protocol path's
        // AllProtocolsHaveTypeRecords gate collapses to `object` otherwise so we
        // don't emit unresolvable interface references for marker/suppressed protocols.
        RegisterProtocol("P1");
        RegisterProtocol("P2");
        var protocolDecl = CreateSimpleProtocol("ExistentialProtocol");
        protocolDecl.Properties.Add(new PropertyDecl
        {
            Name = "delegate",
            SwiftTypeSpec = new ProtocolListTypeSpec(new[]
            {
                new NamedTypeSpec("TestModule.P1"),
                new NamedTypeSpec("TestModule.P2")
            }),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("delegate_get") }
            },
            ParentDecl = null,
            ModuleDecl = null
        });

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("IP1AndP2 Delegate", output);
    }

    [Fact]
    public void EmitProxyClass_WithAnyExistentialProperty_UsesObjectForAnyType()
    {
        // Swift "any" existential resolves to "object" via the ExistentialProjection
        // 3-tier fallback: well-known → proxy → object. The protocol is not in the
        // type database, so neither a well-known mapping nor a proxy applies.
        var protocolDecl = CreateSimpleProtocol("AnyExistentialProtocol");
        protocolDecl.Properties.Add(GetOnlyProperty("value",
            new NamedTypeSpec("TestModule.UnregisteredProtocol") { IsAny = true }));

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("public object Value", output);
    }

    [Fact]
    public void EmitProxyClass_WithExistentialMetatypeProperty_DoesNotMarshalAnExistentialContainer()
    {
        // `any Any.Type` parses with IsAny, but it is a metatype: one metadata pointer, not a
        // five-word existential container. Read as an existential, the receiver's getter handed
        // Swift an ExistentialContainer1 where it expects the metadata.
        var protocolDecl = CreateSimpleProtocol("AnyExistentialProtocol");
        protocolDecl.Properties.Add(GetOnlyProperty("valueType",
            new NamedTypeSpec("Swift.Any.Type") { IsAny = true }));

        var output = EmitProxyClass(protocolDecl);

        // (The proxy's own conformance names ExistentialContainer1; only the property's marshalling is at issue.)
        Assert.DoesNotContain("(ISwiftExistentialConvertible<Swift.Runtime.ExistentialContainer1>)result", output);
        Assert.DoesNotContain("public object ValueType", output);
    }

    private PropertyDecl GetOnlyProperty(string name, TypeSpec type) => new()
    {
        Name = name,
        SwiftTypeSpec = type,
        IsStatic = false,
        HasStorage = false,
        Accessors = new List<AccessorDecl>
        {
            new GetAccessorDecl { Method = CreateMethodDecl($"{name}_get") }
        },
        ParentDecl = null,
        ModuleDecl = null
    };

    [Fact]
    public void EmitProxyClass_CrossModuleExistentialProperty_QualifiesInterfaceAndProxy()
    {
        // A proxy emitted in TestModule for a protocol whose property is an Optional
        // existential `any DepModule.Shape?` must namespace-qualify the cross-module
        // interface (DepModule.IShape) and proxy class (DepModule.SwiftInterop.ShapeProxy)
        // in BOTH the property declaration and the receiver get/set conversions. A bare
        // `IShape` / `ShapeProxy` does not resolve in the TestModule compilation unit
        // (CS0246) and mismatches the interface member return type (CS0738) — the
        // RealityKit/RealityFoundation EntityGestureRecognizer.entity (any HasCollision?)
        // failure surfaced once RealityFoundation began compiling.
        RegisterCrossModuleProtocol("DepModule", "Shape");

        var optExistential = new NamedTypeSpec("Swift.Optional");
        optExistential.GenericParameters.Add(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("DepModule.Shape") }));

        var protocolDecl = CreateProtocolWithProperty(
            "ShapeHolder", "shape", hasGetter: true, hasSetter: true, optExistential);

        var output = EmitProxyClass(protocolDecl);

        // Property declaration + any emitted reference is namespace-qualified.
        Assert.Contains("DepModule.IShape", output);
        Assert.Contains("public DepModule.IShape? Shape", output);
        // Regression guards: no bare unqualified forms survive. Each would compile-fail
        // in the consuming module; the qualified forms (DepModule.IShape, ...SwiftInterop.ShapeProxy)
        // do not contain these substrings. Guard the bare property-declaration form as
        // `public IShape?` (the unqualified `Optional<any Shape>` type) — NOT `public IShape`,
        // which spuriously matches the proxy's own same-module interface `public IShapeHolder`
        // appearing in B2 lifetime comments.
        Assert.DoesNotContain("public IShape?", output);
        Assert.DoesNotContain("GetOrCreate<IShape>", output);
        Assert.DoesNotContain("new ShapeProxy(", output);
        Assert.DoesNotContain("(IShape?)", output);
    }

    [Theory]
    // The proxy-unavailability predicate ORs HasSelfRequirement and HasAssociatedTypes; pin both.
    [InlineData(TypeRecordFlags.HasSelfRequirement)]
    [InlineData(TypeRecordFlags.HasAssociatedTypes)]
    public void EmitProxyClass_PropertyReturningConstrainedSelfATExistential_DoesNotReferenceNeverEmittedProxy(
        TypeRecordFlags selfOrAssociatedFlag)
    {
        // A proxy class for a protocol whose property returns a CONSTRAINED Self/AT existential
        // `any Pipeline<Int>`: the projected surface is the closed-form `IPipeline<nint>` (not
        // `object`), so the object-demotion gates do not hide the shape — yet no `PipelineProxy`
        // class is ever emitted for a Self/AT protocol, and a foreign/stdlib protocol is never in
        // the suppressed-proxy name set. The exposed surface here is the reverse-dispatch RECEIVER's
        // result conversion (its proxy-wrap fallback must be dropped, keeping the member); the
        // interface-impl getter itself is shielded by the witness-dispatch SB0003 demotion.
        RegisterSwiftIntType();
        RegisterSelfATProtocol("TestModule", "Pipeline", selfOrAssociatedFlag);

        var constrainedExistential = new ProtocolListTypeSpec(new[]
        {
            new NamedTypeSpec("TestModule.Pipeline", new TypeSpec[] { new NamedTypeSpec("Swift.Int") })
        });
        var protocolDecl = CreateProtocolWithProperty(
            "PipelineHolder", "pipeline", hasGetter: true, hasSetter: false, constrainedExistential);

        var output = EmitProxyClass(protocolDecl);

        Assert.DoesNotContain("new PipelineProxy(", output);
        // Member and receiver both stay — degrade, don't drop.
        Assert.Contains("public IPipeline<nint> Pipeline", output);
        Assert.Contains("Receive_pipeline_get", output);
    }

    [Theory]
    [InlineData(TypeRecordFlags.HasSelfRequirement)]
    [InlineData(TypeRecordFlags.HasAssociatedTypes)]
    public void EmitProxyClass_MethodReturningConstrainedSelfATExistential_DoesNotReferenceNeverEmittedProxy(
        TypeRecordFlags selfOrAssociatedFlag)
    {
        // Method sibling of the property case above — the reverse-dispatch method receiver has its
        // own result-conversion proxy-wrap fallback; the interface-impl method body is shielded by
        // the witness-dispatch SB0003 demotion.
        RegisterSwiftIntType();
        RegisterSelfATProtocol("TestModule", "Pipeline", selfOrAssociatedFlag);

        var constrainedExistential = new ProtocolListTypeSpec(new[]
        {
            new NamedTypeSpec("TestModule.Pipeline", new TypeSpec[] { new NamedTypeSpec("Swift.Int") })
        });
        var protocolDecl = CreateSimpleProtocol("PipelineFactory");
        var method = CreateMethodDecl("makePipeline");
        method.CSSignature[0].SwiftTypeSpec = constrainedExistential;
        protocolDecl.Methods.Add(method);

        var output = EmitProxyClass(protocolDecl);

        Assert.DoesNotContain("new PipelineProxy(", output);
        // Member and receiver both stay — degrade, don't drop.
        Assert.Contains("public IPipeline<nint> MakePipeline()", output);
        Assert.Contains("Receive_makePipeline_0", output);
    }

    [Fact]
    public void EmitProxyClass_WithOptionalExistentialGeneric_UsesAnyTypeFallback()
    {
        var protocolDecl = CreateSimpleProtocol("OptionalExistentialProtocol");
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("TestModule.Box"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Box"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Box"),
                MetadataAccessor = "$s10TestModule3BoxVMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            })
        });

        var boxedExistential = new NamedTypeSpec("TestModule.Box");
        boxedExistential.GenericParameters.Add(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.P1") }));

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "update",
            MangledName = "$s10TestModule26OptionalExistentialProtocolP6updateyyAA3BoxVyAA2P1_pGF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                },
                new()
                {
                    Name = "value",
                    PrivateName = "value",
                    SwiftTypeSpec = boxedExistential,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // "value" is no longer sanitized — it's valid as a parameter name in all positions we generate
        Assert.Contains("public void Update(TestModule.Box<Swift.AnyType> value)", output);
    }

    [Fact]
    public void EmitProxyClass_ClosureAndBoundGenericArrayParams_ReceiverParity()
    {
        // G6 bug shape: two methods with the same name but different Swift parameter types —
        // a closure param and an array param — that both resolve to AnyType via
        // GetTypeRecordOrAnyType (ClosureTypeSpec → default AnyType, unregistered
        // NamedTypeSpec("Swift.Array<...>") → AnyType).
        // Before G6, raw GetMethodKey used Swift type ToString() which produced different
        // keys ("(Swift.Int) -> ()" vs "Swift.Array<Swift.Double>"), emitting duplicates.
        // G6 fix: ProtocolSignatureHelper.GetMethodSignatureKey resolves through TypeDatabase,
        // normalizing both to "Swift.AnyType" → same key → single method emitted.
        // Note: ProtocolHandler (interface declaration) uses the same GetMethodSignatureKey,
        // so interface dedup is implicitly covered by testing the same key function here.
        var protocolDecl = CreateSimpleProtocol("DedupProtocol");

        // Method 1: param is a closure (ClosureTypeSpec → _ => AnyType in GetTypeRecordOrAnyType)
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "update",
            MangledName = "$supdate_closure",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                },
                new()
                {
                    Name = "handler", PrivateName = "handler",
                    SwiftTypeSpec = new ClosureTypeSpec(
                        new TupleTypeSpec(new NamedTypeSpec("Swift.Int")),
                        TupleTypeSpec.Empty),
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        // Method 2: param is an array (unregistered NamedTypeSpec → AnyType via TypeDatabase miss)
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "update",
            MangledName = "$supdate_array",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                },
                new()
                {
                    Name = "items", PrivateName = "items",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.Double")),
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // The signature key now preserves bound-generic type arguments (a raw-key collapse of
        // `Array<BaseRow>` vs `Array<Section>` dropped genuinely distinct overloads — CS1503 in
        // the stub forward), so the closure param keys as "Swift.AnyType" while the bound-generic
        // array keys as "Swift.AnyType<Swift.AnyType>" — two distinct methods emit.
        Assert.Equal(2, EmitterTestHelpers.CountOccurrences(output, "public void Update("));

        // The invariant this test guards (H2): receiver emission uses the SAME key function as
        // interface dedup — no orphaned receivers keyed to a collapsed method. Only the
        // dispatchable closure overload gets a real receiver; the AnyType-param overload is
        // non-dispatchable and is stubbed on the proxy (no receiver) — so exactly one receiver.
        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(output, "static void Receive_update_"));
    }

    [Fact]
    public void EmitProxyClass_ClosureAndArrayParams_ReceiverMatchesInterfaceDedup()
    {
        // Two methods "finish(output:)" (closure param) and "finish(withBytes:)" (array param)
        // both resolve to AnyType through ProtocolSignatureHelper. Interface dedup correctly
        // emits a single method. After H2 fix, receiver/vtable/staticinit also use the same
        // key function, so receiver count matches interface count (1, not 2).
        var protocolDecl = CreateSimpleProtocol("UpdatableProtocol");

        // Method 1: closure param → AnyType
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "finish",
            MangledName = "$sfinish_closure",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                },
                new()
                {
                    Name = "output", PrivateName = "output",
                    SwiftTypeSpec = new ClosureTypeSpec(
                        new TupleTypeSpec(new NamedTypeSpec("Swift.UInt8")),
                        TupleTypeSpec.Empty),
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        // Method 2: array param → AnyType
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "finish",
            MangledName = "$sfinish_array",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                },
                new()
                {
                    Name = "withBytes", PrivateName = "withBytes",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.UInt8")),
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Bound-generic args are now part of the signature key (see
        // EmitProxyClass_ClosureAndBoundGenericArrayParams_ReceiverParity), so the closure
        // ("Swift.AnyType") and bound-generic array ("Swift.AnyType<Swift.AnyType>") no longer
        // collapse — both emit. Only the dispatchable closure overload gets a receiver; the
        // AnyType-param overload is stubbed (non-dispatchable), so no orphaned receiver exists.
        Assert.Equal(2, EmitterTestHelpers.CountOccurrences(output, "public void Finish("));
        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(output, "static void Receive_finish_"));
    }

    [Fact]
    public void EmitProxyClass_TwoExistentialOverloadsSameRawKey_EmitsSingleReceiver()
    {
        // Real-world database SDK regression (S20): a protocol carries two overloads of the SAME
        // method name whose params are DIFFERENT existentials — `record(any TagA)` and
        // `record(any TagB)`. The three protocol key functions diverge on this shape:
        //   • ProtocolSignatureHelper.GetMethodSignatureKey resolves each param via
        //     GetTypeRecordOrAnyType — an existential ProtocolListTypeSpec is NOT understood
        //     there, so BOTH collapse to "record(Swift.AnyType)". ProtocolHandler dedups on
        //     this key → the interface emits exactly ONE method (Record(ITagA), first by
        //     declaration order). This mirrors Firestore's add(any Expression)/add(any Sendable).
        //   • EveryProtocolEmitter.GetMethodKey (vtable layout / slot allocation) keys off the
        //     RAW Swift type, which is distinct (TagA vs TagB) → TWO witness slots.
        //   • GetProjectedCSharpMethodKey routes through ProjectTypeToCSharp's existential
        //     fallback → distinct projected keys (ITagA vs ITagB), so the projected-key dedup
        //     in the receiver/static-init loops does NOT collapse them.
        // Before the fix the receiver + static-init loops therefore emitted a SECOND receiver
        // (Receive_record_1) dispatching to a non-existent Record(ITagB) overload → CS1503 in
        // the generated binding. The fix adds a raw-signature dedup (emittedRawKeys, keyed on
        // GetMethodSignatureKey) to both loops so only the surviving (first) overload's receiver
        // is emitted; the collapsed slot is left null (the documented fillability model — the
        // vtable struct is still sized for both slots, matching Swift's witness table).
        // The protocols are REGISTERED so the factory-first ProjectTypeToCSharp (used by
        // GetProjectedCSharpMethodKey) resolves each existential to its DISTINCT interface
        // (ITagA / ITagB). GetMethodSignatureKey, by contrast, reads GetTypeRecordOrAnyType on
        // the ProtocolListTypeSpec — not a named lookup, so it returns AnyType for both
        // regardless of registration. That asymmetry is the whole bug.
        RegisterProtocol("TagA");
        RegisterProtocol("TagB");
        var protocol = CreateSimpleProtocol("OverloadCollapseProto");

        var first = CreateMethodDecl("record");
        first.CSSignature.Add(new ArgumentDecl
        {
            Name = "value", PrivateName = "value",
            SwiftTypeSpec = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.TagA") }),
            IsGeneric = false, IsInOut = false, ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(first);

        var second = CreateMethodDecl("record");
        second.CSSignature.Add(new ArgumentDecl
        {
            Name = "value", PrivateName = "value",
            SwiftTypeSpec = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.TagB") }),
            IsGeneric = false, IsInOut = false, ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(second);

        var output = EmitProxyClass(protocol);

        // The interface collapses both overloads to one method; the reverse-dispatch receiver
        // and its static-init wiring must follow suit — exactly ONE receiver, no orphan.
        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(output, "static void Receive_record_"));
        // ...and exactly ONE local-vtable assignment wiring a receiver into the struct.
        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(output, "= &Receive_record_"));
    }

    [Fact]
    public void EmitProxyClass_CrossModuleParent_TwoExistentialOverloadsSameRawKey_EmitsSingleReceiver()
    {
        // Cross-module sibling of EmitProxyClass_TwoExistentialOverloadsSameRawKey_EmitsSingleReceiver.
        // Here the collapsing existential-overload pair (`record(any TagA)` / `record(any TagB)`)
        // lives on a PARENT protocol in a DIFFERENT module that the child (in TestModule) inherits
        // across the boundary. The child proxy's cctor populates the cross-module parent's local
        // vtable via EmitCrossModuleParentVtableInit (ProtocolProxyEmitter.StaticInit.cs). That
        // loop shares the SAME GetMethodSignatureKey-collapse / GetProjectedCSharpMethodKey-diverge
        // asymmetry as the same-module child path, and the receiver emitter (EmitReceiverMethods,
        // reached here with applyVtableMembershipFilter: true) already dedups on the raw key →
        // exactly ONE `Receive_record_`. Without the matching raw-key dedup in the cross-module
        // local-vtable loop the initializer emits `Func_record_1 = &Receive_record_1`, an orphan
        // reference to a receiver the deduped emitter never wrote (CS0103 in the generated binding).
        // The collapse is keyed on the method's existential params (registered TagA/TagB project to
        // distinct C# interfaces, while GetMethodSignatureKey reads them as Swift.AnyType), so the
        // declaring protocol need only live cross-module; its own registration is incidental.
        RegisterProtocol("TagA");
        RegisterProtocol("TagB");
        RegisterCrossModuleProtocol("OtherModule", "ParentProto");

        var parentModule = new ModuleDecl
        {
            Name = "OtherModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var parent = CreateSimpleProtocol("ParentProto");
        parent.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OtherModule.ParentProto");
        parent.ModuleDecl = parentModule;

        var first = CreateMethodDecl("record");
        first.CSSignature.Add(new ArgumentDecl
        {
            Name = "value", PrivateName = "value",
            SwiftTypeSpec = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.TagA") }),
            IsGeneric = false, IsInOut = false, ParentDecl = null, ModuleDecl = null
        });
        parent.Methods.Add(first);

        var second = CreateMethodDecl("record");
        second.CSSignature.Add(new ArgumentDecl
        {
            Name = "value", PrivateName = "value",
            SwiftTypeSpec = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.TagB") }),
            IsGeneric = false, IsInOut = false, ParentDecl = null, ModuleDecl = null
        });
        parent.Methods.Add(second);

        var childModule = new ModuleDecl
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
        childModule.DependencyProtocols["OtherModule"] = new List<ProtocolDecl> { parent };

        var child = CreateSimpleProtocol("ChildProto");
        child.ModuleDecl = childModule;
        child.InheritedProtocols.Add(new NamedTypeSpec("OtherModule.ParentProto"));

        var output = EmitProxyClass(child);

        // The cross-module parent scaffolding must collapse the existential-overload pair to ONE
        // receiver + ONE local-vtable assignment, exactly like the same-module path.
        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(output, "static void Receive_record_"));
        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(output, "= &Receive_record_"));
    }

    [Fact]
    public void EmitProxyClass_ReadOnlyProxyWithCrossModuleParent_EmitsNoParentReverseScaffolding()
    {
        // A read-only (forward-only) proxy never reverse-dispatches an inherited requirement: the
        // forward read of `any P` goes through the existential's OWN witness table. The cross-module
        // parent reverse machinery (per-parent vtable + receivers + Set{Parent}_vtable P/Invoke and
        // its execution in InitializeVtable) is dead for it — AND the parent's Set{Parent}_vtable
        // Swift trampoline is emitted only for parents collected off suitableProtocols (never
        // read-only ones), so leaving it on would make the read-only proxy's static cctor call a
        // never-emitted Set{Parent}_vtable and throw EntryPointNotFoundException at type load.
        // CollectCrossModuleParents returns empty for a read-only proxy, suppressing both the
        // scaffolding and the InitializeVtable population in lockstep.
        RegisterCrossModuleProtocol("OtherModule", "ParentProto");

        var parentModule = new ModuleDecl
        {
            Name = "OtherModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var parent = CreateSimpleProtocol("ParentProto");
        parent.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OtherModule.ParentProto");
        parent.ModuleDecl = parentModule;
        parent.Methods.Add(CreateMethodDecl("crossModulePing"));

        var childModule = new ModuleDecl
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
        childModule.DependencyProtocols["OtherModule"] = new List<ProtocolDecl> { parent };

        var child = CreateSimpleProtocol("ChildProto");
        child.ModuleDecl = childModule;
        child.InheritedProtocols.Add(new NamedTypeSpec("OtherModule.ParentProto"));

        // Discrimination guard: WITHOUT the read-only marking the same child emits the cross-module
        // parent scaffolding, so the parent member name appears (receivers / vtable fields / init).
        var nonReadOnly = EmitProxyClass(child);
        Assert.Contains("crossModulePing", nonReadOnly);

        // WITH the read-only marking, no cross-module parent scaffolding is emitted at all — the
        // parent member name is entirely absent, so there is no dangling Set{Parent}_vtable call.
        var ctx = new ModuleEmissionContext();
        ctx.MarkReadOnlyProxy(child);
        var readOnly = EmitProxyClassWithContext(child, ctx);
        Assert.DoesNotContain("crossModulePing", readOnly);
    }

    [Fact]
    public void EmitProxyClass_InheritedGateSkippedProperty_NotStubbed()
    {
        // An inherited-member stub exists only to satisfy the inherited C# interface contract
        // (CS0535). A property the ancestor's OWN interface withheld (MemberGateEvaluator skip —
        // here P2: associated-type-typed `id: Self.ID`) has no interface slot, so stubbing it
        // emits a member whose type references an undeclared generic parameter name
        // (`public TID Id`) — CS0246 in the generated binding. The stub loop must apply the
        // same gate the interface emitter applied, so stub membership matches interface
        // membership by construction.
        RegisterCrossModuleProtocol("OtherModule", "ParentProto");

        var parentModule = new ModuleDecl
        {
            Name = "OtherModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var parent = CreateSimpleProtocol("ParentProto");
        parent.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OtherModule.ParentProto");
        parent.ModuleDecl = parentModule;

        // Gate-skipped property: associated-type reference (interface never declares it).
        parent.Properties.Add(new PropertyDecl
        {
            Name = "id",
            SwiftTypeSpec = new AssociatedTypeReferenceSpec("Self.ID"),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = CreateMethodDecl("id_get") } },
            ParentDecl = null,
            ModuleDecl = null
        });
        // Gate-passing property: interface declares it, so the stub IS required (guard against
        // over-filtering).
        parent.Properties.Add(new PropertyDecl
        {
            Name = "label",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = CreateMethodDecl("label_get") } },
            ParentDecl = null,
            ModuleDecl = null
        });

        var childModule = new ModuleDecl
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
        childModule.DependencyProtocols["OtherModule"] = new List<ProtocolDecl> { parent };

        var child = CreateSimpleProtocol("ChildProto");
        child.ModuleDecl = childModule;
        child.InheritedProtocols.Add(new NamedTypeSpec("OtherModule.ParentProto"));

        var output = EmitProxyClass(child);

        // The gate-passing sibling stub proves the inherited-stub path ran at all.
        Assert.Contains("Label", output);
        // The gate-skipped property must NOT be stubbed: `TID` is not a declared generic
        // parameter on the (non-generic) proxy class.
        Assert.DoesNotContain("TID", output);
    }

    [Fact]
    public void EmitProxyClass_InheritedGateSkippedMethod_NotStubbed()
    {
        // Method mirror of the gate-skipped-property case: a method whose signature contains an
        // associated-type reference is withheld from the ancestor's interface (M-gate), so the
        // inherited stub loop must not stub it either.
        RegisterCrossModuleProtocol("OtherModule", "ParentProto");

        var parentModule = new ModuleDecl
        {
            Name = "OtherModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var parent = CreateSimpleProtocol("ParentProto");
        parent.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OtherModule.ParentProto");
        parent.ModuleDecl = parentModule;

        var gateSkipped = CreateMethodDecl("takeItem");
        gateSkipped.CSSignature.Add(new ArgumentDecl
        {
            Name = "item", PrivateName = "item",
            SwiftTypeSpec = new AssociatedTypeReferenceSpec("Self.Item"),
            IsGeneric = false, IsInOut = false, ParentDecl = null, ModuleDecl = null
        });
        parent.Methods.Add(gateSkipped);
        parent.Methods.Add(CreateMethodDecl("ping"));

        var childModule = new ModuleDecl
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
        childModule.DependencyProtocols["OtherModule"] = new List<ProtocolDecl> { parent };

        var child = CreateSimpleProtocol("ChildProto");
        child.ModuleDecl = childModule;
        child.InheritedProtocols.Add(new NamedTypeSpec("OtherModule.ParentProto"));

        var output = EmitProxyClass(child);

        Assert.Contains("Ping", output);
        Assert.DoesNotContain("TItem", output);
    }

    // ---- Inherited members forward through the declaring protocol's proxy ----
    //
    // A Swift-vended `any Child` is wrapped by the child's proxy, whose container holds the child's
    // witness table; the ancestor's members are dispatched by the ancestor's proxy. Each inherited
    // member therefore builds the ancestor's proxy over the same value, retargeted to the ancestor's
    // witness table, instead of throwing NotSupportedException.

    private void RegisterProtocolWithFlags(string name, TypeRecordFlags flags)
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", $"I{name}"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
                MetadataAccessor = "",
                Flags = flags,
                Kind = TypeRecordKind.Protocol
            })
        });
    }

    /// <summary>A same-module parent with a settable property, a mutating method and an async method, and a child refining it.</summary>
    private (ProtocolDecl Parent, ProtocolDecl Child) CreateInheritingPair(bool classBound, bool? parentClassBound = null)
    {
        var parentBound = parentClassBound ?? classBound;
        RegisterProtocolWithFlags("ForwardBase", parentBound ? TypeRecordFlags.ClassBound : TypeRecordFlags.None);
        RegisterProtocolWithFlags("ForwardChild", classBound ? TypeRecordFlags.ClassBound : TypeRecordFlags.None);
        RegisterSwiftIntType();

        var module = new ModuleDecl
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
        var parent = CreateProtocolWithProperty("ForwardBase", "counter", hasGetter: true, hasSetter: true);
        parent.IsClassBound = parentBound;
        parent.ModuleDecl = module;
        var bump = CreateMethodDecl("bump");
        bump.IsMutating = true;
        parent.Methods.Add(bump);
        var ping = CreateMethodDecl("ping");
        parent.Methods.Add(ping);
        var delayed = CreateMethodDecl("delayed");
        delayed.IsAsync = true;
        parent.Methods.Add(delayed);

        var child = CreateProtocolWithMethod("ForwardChild", "childPing");
        child.IsClassBound = classBound;
        child.ModuleDecl = module;
        child.InheritedProtocols.Add(new NamedTypeSpec("TestModule.ForwardBase"));
        module.Protocols.Add(parent);
        module.Protocols.Add(child);
        return (parent, child);
    }

    [Fact]
    public void EmitProxyClass_InheritedMembers_ForwardThroughTheAncestorsProxy()
    {
        var (_, child) = CreateInheritingPair(classBound: false);

        var output = EmitProxyClass(child);

        Assert.DoesNotContain("dispatch via parent protocol proxy", output);
        // The view: the C# implementation when there is one, else the ancestor's proxy over this
        // value with the ancestor's witness table.
        var view = ExtractMethodBody(output, "private IForwardBase __SwiftInheritedView0()");
        Assert.Contains("return impl;", view);
        Assert.Contains("new ForwardBaseProxy(global::Swift.Runtime.SwiftProtocolRegistry.Retarget<IForwardBase>(this, _swiftContainer))", view);

        // A setter or a mutating method runs on a view that owns its own copy, since the witness
        // stores the new value over the old one, and this proxy's value may be borrowed. The result
        // comes back as a copy; the old value is released only when this proxy owned it.
        var mutableView = ExtractMethodBody(output, "private IForwardBase __SwiftInheritedMutableView0()");
        Assert.Contains("CopyWireBufferRetains((IntPtr)(&owned), (IntPtr)(&borrowed)", mutableView);
        Assert.Contains("new ForwardBaseProxy(owned, ownsContainer: true)", mutableView);
        var writeBack = ExtractMethodBody(output, "private void __SwiftInheritedWriteBack0(IForwardBase view)");
        Assert.Contains("CopyWireBufferRetains((IntPtr)(&owned), (IntPtr)(&updated), metadata)", writeBack);
        Assert.Contains("_swiftContainer.Payload0 = owned.Payload0;", writeBack);
        Assert.Contains("_swiftContainer.Payload2 = owned.Payload2;", writeBack);
        var destroyAt = writeBack.IndexOf("DestroyWireBufferRetains", StringComparison.Ordinal);
        Assert.True(destroyAt > writeBack.IndexOf("if (!ownedPrevious)", StringComparison.Ordinal), writeBack);
        Assert.True(destroyAt > writeBack.IndexOf("CopyWireBufferRetains", StringComparison.Ordinal), "the copy is taken before the old value is released");
        Assert.Contains("proxy.Dispose();", writeBack);
        // A proxy disposed during the call (by a callback) has released its value: nothing to update.
        var disposedAt = writeBack.IndexOf("if (_disposed)", StringComparison.Ordinal);
        Assert.True(disposedAt >= 0 && disposedAt < writeBack.IndexOf("CopyWireBufferRetains", StringComparison.Ordinal)
            && disposedAt > writeBack.IndexOf("try", StringComparison.Ordinal), writeBack);

        var counterDeclaration = System.Text.RegularExpressions.Regex.Match(output, @"public [\w.:]+ Counter\r?\n");
        Assert.True(counterDeclaration.Success, "the inherited Counter property is declared");
        var counter = ExtractMethodBody(output, counterDeclaration.Value);
        Assert.Contains("get { var __view = this.__SwiftInheritedView0(); try { return __view.Counter; }", counter);
        Assert.Contains("set { var __view = this.__SwiftInheritedMutableView0(); try { __view.Counter = value; }", counter);
        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(counter, "this.__SwiftInheritedWriteBack0(__view)"));

        var bump = ExtractMethodBody(output, "public void Bump()");
        Assert.Contains("var __view = this.__SwiftInheritedMutableView0();", bump);
        Assert.Contains("__view.Bump();", bump);
        Assert.Contains("this.__SwiftInheritedWriteBack0(__view)", bump);

        var ping = ExtractMethodBody(output, "public void Ping()");
        Assert.Contains("var __view = this.__SwiftInheritedView0();", ping);
        Assert.Contains("__view.Ping();", ping);
        Assert.DoesNotContain("WriteBack", ping);
        Assert.Contains("global::System.GC.KeepAlive(this)", ping);

        // An async member returns the ancestor's task (no await: the proxy class is unsafe) and
        // carries the ancestor proxy's own SB0003 marker, since that proxy cannot call an async
        // requirement on a Swift value either.
        var delayedLine = output.Split('\n').Single(l => l.Contains(" DelayedAsync(global::System.Threading.CancellationToken cancellationToken = default)"));
        Assert.DoesNotContain("async ", delayedLine);
        Assert.Contains("return __view.DelayedAsync(cancellationToken);", delayedLine);
        var delayedAt = output.IndexOf(delayedLine, StringComparison.Ordinal);
        var markerAt = output.LastIndexOf("async methods require Swift concurrency runtime", delayedAt, StringComparison.Ordinal);
        Assert.True(markerAt > output.LastIndexOf("public ", delayedAt - 1, StringComparison.Ordinal),
            "the async forwarder carries the SB0003 marker");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitProxyClass_DisposeAndFinalizer_ClaimTheReleaseExactlyOnce(bool classBound)
    {
        // Two Disposes on different threads, or a Dispose and the finalizer, used to both pass a
        // plain `if (_disposed) return;` and release the owned value twice. Each entry now claims
        // the release with an atomic exchange first, and nothing else writes the disposed state.
        var (parent, _) = CreateInheritingPair(classBound);
        var output = EmitProxyClass(parent);

        const string claim = "if (global::System.Threading.Interlocked.Exchange(ref _disposeState, 1) != 0) return;";
        var dispose = ExtractMethodBody(output, "public void Dispose()");
        var finalizer = ExtractMethodBody(output, "~ForwardBaseProxy()");
        foreach (var body in new[] { dispose, finalizer })
        {
            var claimAt = body.IndexOf(claim, StringComparison.Ordinal);
            Assert.True(claimAt >= 0 && claimAt < body.IndexOf("ReleaseAdoptedSwiftContainer();", StringComparison.Ordinal), body);
        }
        Assert.DoesNotContain("_disposed = ", output);
        Assert.DoesNotContain("_disposeState = ", output);
        // Only the opaque layout stores into its container, so only it defers the release.
        Assert.Equal(!classBound, dispose.Contains("_swiftMutationDepth", StringComparison.Ordinal));
    }

    [Fact]
    public void EmitProxyClass_InheritedWriteBack_InstallsTheNewValueBeforeReleasingTheOld()
    {
        // Releasing the old value can run a Swift deinit that calls back into C# and disposes this
        // proxy. The proxy must already hold the new value then, so that Dispose releases the new
        // value once; it used to release the old value, still in the container, a second time.
        var (_, child) = CreateInheritingPair(classBound: false);

        var writeBack = ExtractMethodBody(EmitProxyClass(child), "private void __SwiftInheritedWriteBack0(IForwardBase view)");

        var savedAt = writeBack.IndexOf("var previous = _swiftContainer;", StringComparison.Ordinal);
        var installedAt = writeBack.IndexOf("_swiftContainer.Payload2 = owned.Payload2;", StringComparison.Ordinal);
        var destroyAt = writeBack.IndexOf("DestroyWireBufferRetains((IntPtr)(&previous), metadata)", StringComparison.Ordinal);
        Assert.True(savedAt >= 0 && installedAt > savedAt && destroyAt > installedAt, writeBack);
        Assert.True(destroyAt > writeBack.IndexOf("GC.ReRegisterForFinalize(this);", StringComparison.Ordinal),
            "the release is the last thing the write-back does to this proxy");
        Assert.DoesNotContain("&_swiftContainer", writeBack);
    }

    [Fact]
    public void EmitProxyClass_InheritedView_RefusesADisposedProxyFirst()
    {
        var (_, child) = CreateInheritingPair(classBound: false);

        var view = ExtractMethodBody(EmitProxyClass(child), "private IForwardBase __SwiftInheritedView0()");

        var disposedAt = view.IndexOf("if (_disposed) throw", StringComparison.Ordinal);
        Assert.True(disposedAt >= 0 && disposedAt < view.IndexOf("return impl;", StringComparison.Ordinal), view);
    }

    [Fact]
    public void EmitProxyClass_ClassBoundChildOfAnOpaqueAncestor_CopiesTheInstanceBack()
    {
        // The ancestor's opaque container holds the child's instance inline; a witness that assigns
        // self stores another instance in the view's copy, so the instance word, and only it, comes
        // back, retained, releasing the old instance only if this proxy owned it. The second word is
        // the child's witness table.
        var (_, child) = CreateInheritingPair(classBound: true, parentClassBound: false);

        var output = EmitProxyClass(child);

        var writeBack = ExtractMethodBody(output, "private void __SwiftInheritedWriteBack0(IForwardBase view)");
        Assert.Contains("global::Swift.Runtime.Arc.UnknownObjectRetain(updated.Payload0);", writeBack);
        Assert.Contains("_swiftContainer.Payload0 = updated.Payload0;", writeBack);
        Assert.True(writeBack.IndexOf("Arc.UnknownObjectRelease(previous)", StringComparison.Ordinal)
            > writeBack.IndexOf("if (_ownsContainer)", StringComparison.Ordinal), writeBack);
        Assert.Contains("proxy.Dispose();", writeBack);
        Assert.True(writeBack.IndexOf("if (_disposed)", StringComparison.Ordinal) is var classDisposedAt && classDisposedAt >= 0
            && classDisposedAt < writeBack.IndexOf("UnknownObjectRetain", StringComparison.Ordinal), writeBack);
        Assert.DoesNotContain("Payload1", writeBack);
        Assert.Contains("__SwiftInheritedWriteBack0(__view)", ExtractMethodBody(output, "public void Bump()"));
    }

    [Fact]
    public void EmitProxyClass_InheritedParameterNamedLikeTheViewLocal_GetsAnotherLocal()
    {
        var (parent, child) = CreateInheritingPair(classBound: false);
        RegisterSwiftIntType();
        var take = CreateMethodDecl("take");
        take.CSSignature.Add(new ArgumentDecl
        {
            Name = "__view", PrivateName = "__view", SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null
        });
        parent.Methods.Add(take);

        var output = EmitProxyClass(child);

        var body = ExtractMethodBody(output, "public void Take(nint __view)");
        Assert.Contains("var __view_ = this.__SwiftInheritedView0();", body);
        Assert.Contains("__view_.Take(__view);", body);
    }

    [Fact]
    public void EmitProxyClass_BorrowedOpaqueValue_TakesItsOwnCopyBeforeAMutation()
    {
        // A borrowed proxy (a closure argument, a reverse-dispatch receiver) holds the bytes of a
        // value another owner holds, without a retain. A setter or a mutating witness stores the
        // new value over the old one and so releases it; the proxy must own a copy before that.
        var (parent, _) = CreateInheritingPair(classBound: false);

        var output = EmitProxyClass(parent);

        var ownForMutation = ExtractMethodBody(output, "private void __SwiftOwnForMutation()");
        Assert.Contains("if (_ownsContainer || _csharpImpl != null", ownForMutation);
        Assert.Contains("CopyWireBufferRetains((IntPtr)(&owned), (IntPtr)containerPtr", ownForMutation);
        Assert.Contains("_ownsContainer = true;", ownForMutation);
        Assert.Contains("GC.ReRegisterForFinalize(this);", ownForMutation);

        var counterDeclaration = System.Text.RegularExpressions.Regex.Match(output, @"public [\w.:]+ Counter\r?\n");
        var counter = ExtractMethodBody(output, counterDeclaration.Value);
        var setter = counter[counter.IndexOf("set", StringComparison.Ordinal)..];
        Assert.Contains("__SwiftOwnForMutation();", ExtractMethodBody(output, "private __SwiftMutationScope __SwiftBeginMutation()"));
        Assert.True(setter.IndexOf("using var __swiftMutation = this.__SwiftBeginMutation();", StringComparison.Ordinal) is var ownAt && ownAt >= 0
            && ownAt < setter.IndexOf("fixed (", StringComparison.Ordinal), setter);
        Assert.DoesNotContain("__SwiftBeginMutation", counter[..counter.IndexOf("set", StringComparison.Ordinal)]);

        var bump = ExtractMethodBody(output, "public void Bump()");
        Assert.True(bump.IndexOf("using var __swiftMutation = this.__SwiftBeginMutation();", StringComparison.Ordinal) is var bumpOwnAt && bumpOwnAt >= 0
            && bumpOwnAt < bump.IndexOf("fixed (", StringComparison.Ordinal), bump);
        Assert.DoesNotContain("__SwiftBeginMutation", ExtractMethodBody(output, "public void Ping()"));
    }

    [Fact]
    public void EmitProxyClass_ClassBoundProxy_HasNoMutationCopy()
    {
        // The two-word class-bound layout holds an instance; nothing stores it back.
        var (parent, _) = CreateInheritingPair(classBound: true);

        var output = EmitProxyClass(parent);
        Assert.DoesNotContain("__SwiftOwnForMutation", output);
        Assert.DoesNotContain("__SwiftBeginMutation", output);
        Assert.DoesNotContain("_swiftMutationDepth", output);
    }

    [Fact]
    public void EmitProxyClass_DisposeDuringAMutation_DefersTheReleaseToItsEnd()
    {
        // A witness runs before Swift stores the new value into this proxy's container. A witness
        // that calls back into C# can dispose the proxy then, and the store that follows would
        // overwrite (and so release again) a value the Dispose already released. The release
        // waits for the outermost mutation to end; the claim still happens at once.
        var (parent, _) = CreateInheritingPair(classBound: false);

        var output = EmitProxyClass(parent);

        var dispose = ExtractMethodBody(output, "public void Dispose()");
        Assert.Contains("if (_swiftMutationDepth > 0) _swiftReleaseDeferred = true; else ReleaseAdoptedSwiftContainer();", dispose);
        Assert.True(dispose.IndexOf("Interlocked.Exchange(ref _disposeState, 1)", StringComparison.Ordinal)
            < dispose.IndexOf("_swiftMutationDepth", StringComparison.Ordinal), dispose);

        var begin = ExtractMethodBody(output, "private __SwiftMutationScope __SwiftBeginMutation()");
        Assert.True(begin.IndexOf("__SwiftOwnForMutation();", StringComparison.Ordinal)
            < begin.IndexOf("_swiftMutationDepth++;", StringComparison.Ordinal), begin);

        var end = ExtractMethodBody(output, "private void __SwiftEndMutation()");
        Assert.Contains("if (--_swiftMutationDepth == 0 && _swiftReleaseDeferred)", end);
        Assert.True(end.IndexOf("_swiftReleaseDeferred = false;", StringComparison.Ordinal)
            < end.IndexOf("ReleaseAdoptedSwiftContainer();", StringComparison.Ordinal), end);
        Assert.Contains("void global::System.IDisposable.Dispose() => _proxy.__SwiftEndMutation();", output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitProxyClass_DistinctInheritedRequirementsWithOneCSharpSignature_EachReachTheirOwnWitness(bool rightReturnsString)
    {
        // `Left.get(left:)` and `Right.get(right:)` both project to `Get(nint)`. The public member
        // answers Left's; Right's interface slot gets an explicit forwarder through Right's proxy,
        // so a caller holding IRight reaches Right's witness, not Left's, whether or not the two
        // requirements return the same type.
        RegisterSwiftIntType();
        RegisterSwiftString();
        RegisterProtocolWithFlags("Left", TypeRecordFlags.None);
        RegisterProtocolWithFlags("Right", TypeRecordFlags.None);
        RegisterProtocolWithFlags("Both", TypeRecordFlags.None);
        var module = new ModuleDecl
        {
            Name = "TestModule", Properties = new List<PropertyDecl>(), Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(), Dependencies = new List<string>(), Protocols = new List<ProtocolDecl>(),
            ParentDecl = null, ModuleDecl = null
        };
        ProtocolDecl Parent(string name, string label, bool returnsString = false)
        {
            var protocol = CreateSimpleProtocol(name);
            protocol.ModuleDecl = module;
            var get = CreateMethodDecl("get");
            if (returnsString)
                get.CSSignature[0] = get.CSSignature[0] with { SwiftTypeSpec = new NamedTypeSpec("Swift.String") };
            get.CSSignature.Add(new ArgumentDecl
            {
                Name = label, PrivateName = "value", SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null
            });
            protocol.Methods.Add(get);
            module.Protocols.Add(protocol);
            return protocol;
        }
        Parent("Left", "left");
        Parent("Right", "right", rightReturnsString);
        var child = CreateProtocolWithMethod("Both", "own");
        child.ModuleDecl = module;
        child.InheritedProtocols.Add(new NamedTypeSpec("TestModule.Left"));
        child.InheritedProtocols.Add(new NamedTypeSpec("TestModule.Right"));
        module.Protocols.Add(child);

        var output = EmitProxyClass(child);

        var implicitView = ExtractMethodBody(output, "public void Get(nint value)");
        Assert.Contains("__SwiftInheritedView0()", implicitView);
        var explicitImpl = ExtractMethodBody(output, rightReturnsString ? "string IRight.Get(nint value)" : "void IRight.Get(nint value)");
        Assert.Contains("__SwiftInheritedView1()", explicitImpl);
        Assert.DoesNotContain("NotSupportedException", explicitImpl);
        Assert.Contains("new RightProxy(", ExtractMethodBody(output, "private IRight __SwiftInheritedView1()"));
    }

    [Fact]
    public void EmitProxyClass_IndependentParentsWithOneRequirementAndDifferentReturns_EachReachTheirOwnWitness()
    {
        // `Left.get(value:) -> Int` and `Right.get(value:) -> String`: same name, labels and
        // parameters, different returns. Right's slot used to fall to the covariant-return path,
        // whose types are unrelated, so it threw. Right's own witness table has exactly one entry
        // for its requirement, so Right's slot forwards through Right's proxy.
        RegisterSwiftIntType();
        RegisterSwiftString();
        RegisterProtocolWithFlags("Left", TypeRecordFlags.None);
        RegisterProtocolWithFlags("Right", TypeRecordFlags.None);
        RegisterProtocolWithFlags("Both", TypeRecordFlags.None);
        var module = new ModuleDecl
        {
            Name = "TestModule", Properties = new List<PropertyDecl>(), Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(), Dependencies = new List<string>(), Protocols = new List<ProtocolDecl>(),
            ParentDecl = null, ModuleDecl = null
        };
        foreach (var (name, returnsString) in new[] { ("Left", false), ("Right", true) })
        {
            var protocol = CreateSimpleProtocol(name);
            protocol.ModuleDecl = module;
            var get = CreateMethodDecl("get");
            get.CSSignature[0] = get.CSSignature[0] with { SwiftTypeSpec = new NamedTypeSpec(returnsString ? "Swift.String" : "Swift.Int") };
            get.CSSignature.Add(new ArgumentDecl
            {
                Name = "value", PrivateName = "value", SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null
            });
            protocol.Methods.Add(get);
            module.Protocols.Add(protocol);
        }
        var child = CreateProtocolWithMethod("Both", "own");
        child.ModuleDecl = module;
        child.InheritedProtocols.Add(new NamedTypeSpec("TestModule.Left"));
        child.InheritedProtocols.Add(new NamedTypeSpec("TestModule.Right"));
        module.Protocols.Add(child);

        var output = EmitProxyClass(child);

        Assert.Contains("__SwiftInheritedView0()", ExtractMethodBody(output, "public nint Get(nint value)"));
        var right = ExtractMethodBody(output, "string IRight.Get(nint value)");
        Assert.Contains("__SwiftInheritedView1()", right);
        Assert.DoesNotContain("NotSupportedException", right);
        Assert.DoesNotContain("is not assignable", output);
    }

    [Fact]
    public void EmitProxyClass_OneParentOverloadedOnlyByReturn_ImplementsTheSlotTheInterfaceDeclares()
    {
        // `Left.get(value:) -> Int` and `Left.get(value:) -> String`: one protocol overloads a
        // requirement by return alone. Its C# interface declares only the first, so the proxy must
        // not emit an explicit implementation of a second slot ILeft does not have (CS0539).
        RegisterSwiftIntType();
        RegisterSwiftString();
        RegisterProtocolWithFlags("Left", TypeRecordFlags.None);
        RegisterProtocolWithFlags("Both", TypeRecordFlags.None);
        var module = new ModuleDecl
        {
            Name = "TestModule", Properties = new List<PropertyDecl>(), Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(), Dependencies = new List<string>(), Protocols = new List<ProtocolDecl>(),
            ParentDecl = null, ModuleDecl = null
        };
        var left = CreateSimpleProtocol("Left");
        left.ModuleDecl = module;
        foreach (var returnsString in new[] { false, true })
        {
            var get = CreateMethodDecl("get");
            get.CSSignature[0] = get.CSSignature[0] with { SwiftTypeSpec = new NamedTypeSpec(returnsString ? "Swift.String" : "Swift.Int") };
            get.CSSignature.Add(new ArgumentDecl
            {
                Name = "value", PrivateName = "value", SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null
            });
            left.Methods.Add(get);
        }
        module.Protocols.Add(left);
        var child = CreateProtocolWithMethod("Both", "own");
        child.ModuleDecl = module;
        child.InheritedProtocols.Add(new NamedTypeSpec("TestModule.Left"));
        module.Protocols.Add(child);

        var output = EmitProxyClass(child);

        Assert.Contains("__SwiftInheritedView0()", ExtractMethodBody(output, "public nint Get(nint value)"));
        Assert.DoesNotContain("ILeft.Get(", output);
    }

    [Fact]
    public void EmitProxyClass_AParentOverloadedOnlyByReturn_AfterAnotherParentClaimedTheKey_ImplementsOnlyItsDeclaredSlot()
    {
        // Left declares `get(value:) -> Int`; Right declares the same requirement, then an overload
        // returning String. IRight keeps only its first `Get(nint)`, so the proxy must not implement
        // a `string IRight.Get(nint)` slot that interface does not have (CS0539).
        RegisterSwiftIntType();
        RegisterSwiftString();
        RegisterProtocolWithFlags("Left", TypeRecordFlags.None);
        RegisterProtocolWithFlags("Right", TypeRecordFlags.None);
        RegisterProtocolWithFlags("Both", TypeRecordFlags.None);
        var module = new ModuleDecl
        {
            Name = "TestModule", Properties = new List<PropertyDecl>(), Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(), Dependencies = new List<string>(), Protocols = new List<ProtocolDecl>(),
            ParentDecl = null, ModuleDecl = null
        };
        foreach (var (name, returns) in new[] { ("Left", new[] { "Swift.Int" }), ("Right", new[] { "Swift.Int", "Swift.String" }) })
        {
            var protocol = CreateSimpleProtocol(name);
            protocol.ModuleDecl = module;
            foreach (var returnType in returns)
                protocol.Methods.Add(CreateGetMethod(returnType));
            module.Protocols.Add(protocol);
        }
        var child = CreateProtocolWithMethod("Both", "own");
        child.ModuleDecl = module;
        child.InheritedProtocols.Add(new NamedTypeSpec("TestModule.Left"));
        child.InheritedProtocols.Add(new NamedTypeSpec("TestModule.Right"));
        module.Protocols.Add(child);

        var output = EmitProxyClass(child);

        Assert.Contains("__SwiftInheritedView0()", ExtractMethodBody(output, "public nint Get(nint value)"));
        Assert.DoesNotContain("IRight.Get(", output);
    }

    [Fact]
    public void EmitProxyClass_UpCastingReturns_CastOnlyThroughARefinement()
    {
        // `make() -> Derived` and `make() -> Base`, where Derived is a subclass of Base. A refinement
        // that redeclares the requirement answers its parent's slot by casting its own result. Two
        // independent parents each have their own witness, which a conformer may implement apart, so
        // the second parent's slot reaches its own witness rather than the other parent's.
        RegisterShapeClasses();
        RegisterProtocolWithFlags("Maker", TypeRecordFlags.None);
        RegisterProtocolWithFlags("DerivedMaker", TypeRecordFlags.None);
        RegisterProtocolWithFlags("Both", TypeRecordFlags.None);
        RegisterProtocolWithFlags("Refined", TypeRecordFlags.None);
        var module = new ModuleDecl
        {
            Name = "TestModule", Properties = new List<PropertyDecl>(), Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(), Dependencies = new List<string>(), Protocols = new List<ProtocolDecl>(),
            ParentDecl = null, ModuleDecl = null
        };
        ProtocolDecl Declare(string name, string returnType, params string[] parents)
        {
            var protocol = CreateSimpleProtocol(name);
            protocol.ModuleDecl = module;
            var make = CreateMethodDecl("make");
            make.CSSignature[0] = make.CSSignature[0] with { SwiftTypeSpec = new NamedTypeSpec(returnType) };
            protocol.Methods.Add(make);
            foreach (var parent in parents)
                protocol.InheritedProtocols.Add(new NamedTypeSpec($"TestModule.{parent}"));
            module.Protocols.Add(protocol);
            return protocol;
        }
        Declare("Maker", "TestModule.Base");
        Declare("DerivedMaker", "TestModule.Derived");
        var both = CreateProtocolWithMethod("Both", "own");
        both.ModuleDecl = module;
        both.InheritedProtocols.Add(new NamedTypeSpec("TestModule.DerivedMaker"));
        both.InheritedProtocols.Add(new NamedTypeSpec("TestModule.Maker"));
        module.Protocols.Add(both);
        var refined = Declare("Refined", "TestModule.Derived", "Maker");

        var independent = EmitProxyClass(both);
        var independentSlot = ExtractMethodBody(independent, "TestModule.Base IMaker.Make()");
        Assert.Contains("__SwiftInheritedView1()", independentSlot);
        Assert.DoesNotContain("(TestModule.Base)", independentSlot);

        var refinement = EmitProxyClass(refined);
        Assert.Contains("(TestModule.Base)this.Make()", refinement.Replace("global::", ""));
    }

    [Fact]
    public void EmitCompositionMembers_AnOverloadByReturnAloneWithAnotherCSharpName_HasNoSlot()
    {
        // `metric() -> Int` and `metric()` project to different C# names (`GetMetric` and `Metric`),
        // but their raw signatures (return left out) are one, so IMeter declares only the first. A
        // forwarder for the second would call a member IMeter never declared.
        var (module, _, _) = CreateCompositionMembers();
        RegisterProtocolWithFlags("Meter", TypeRecordFlags.None);
        var meter = CreateSimpleProtocol("Meter");
        meter.ModuleDecl = module;
        var valued = CreateMethodDecl("metric");
        valued.CSSignature[0] = valued.CSSignature[0] with { SwiftTypeSpec = new NamedTypeSpec("Swift.Int") };
        meter.Methods.Add(valued);
        meter.Methods.Add(CreateMethodDecl("metric"));
        module.Protocols.Add(meter);

        var output = EmitCompositionMembers(module, "IForwardBase", "IMeter");

        Assert.Contains("__view.GetMetric()", output);
        Assert.DoesNotContain("__view.Metric()", output);
    }

    [Fact]
    public void EmitCompositionMembers_AStaticRequirementTheInterfaceDropped_HoldsNoInstanceSlot()
    {
        // `static metric()` then `static metric() -> Int`: the interface keeps the first and drops
        // the second on its raw signature before reserving its projected `GetMetric()`, so the
        // instance `getMetric() -> Int` declared after them keeps that slot in IMeter and needs its
        // forwarder.
        var (module, _, _) = CreateCompositionMembers();
        RegisterProtocolWithFlags("Meter", TypeRecordFlags.None);
        var meter = CreateSimpleProtocol("Meter");
        meter.ModuleDecl = module;
        var staticVoid = CreateMethodDecl("metric");
        staticVoid.MethodType = MethodType.Static;
        var staticValued = CreateMethodDecl("metric");
        staticValued.MethodType = MethodType.Static;
        staticValued.CSSignature[0] = staticValued.CSSignature[0] with { SwiftTypeSpec = new NamedTypeSpec("Swift.Int") };
        var instance = CreateMethodDecl("getMetric");
        instance.CSSignature[0] = instance.CSSignature[0] with { SwiftTypeSpec = new NamedTypeSpec("Swift.Int") };
        meter.Methods.AddRange(new[] { staticVoid, staticValued, instance });
        module.Protocols.Add(meter);

        var output = EmitCompositionMembers(module, "IForwardBase", "IMeter");

        Assert.Contains("__view.GetMetric()", output);
    }

    [Fact]
    public void EmitCompositionMembers_UpCastingReturnsWithoutViews_StubRatherThanCastAnotherProtocolsWitness()
    {
        // `DerivedMaker.make() -> Derived` and `Maker.make() -> Base` in a composition whose
        // members cannot be forwarded (one is class-bound). Maker's slot has no view to reach its
        // own witness; casting DerivedMaker's result would run a different requirement, so it keeps
        // a stub with a report row.
        var (module, _, _) = CreateCompositionMembers(plainClassBound: true);
        RegisterShapeClasses();
        foreach (var (name, returnType) in new[] { ("DerivedMaker", "TestModule.Derived"), ("Maker", "TestModule.Base") })
        {
            RegisterProtocolWithFlags(name, TypeRecordFlags.None);
            var protocol = CreateSimpleProtocol(name);
            protocol.ModuleDecl = module;
            var make = CreateMethodDecl("make");
            make.CSSignature[0] = make.CSSignature[0] with { SwiftTypeSpec = new NamedTypeSpec(returnType) };
            protocol.Methods.Add(make);
            module.Protocols.Add(protocol);
        }

        var output = EmitCompositionMembers(module, "IDerivedMaker", "IMaker", "IGreeter").Replace("global::", "");

        var slot = output[output.IndexOf("TestModule.Base IMaker.Make()", StringComparison.Ordinal)..];
        slot = slot[..slot.IndexOf('\n')];
        Assert.Contains("throw new NotSupportedException(", slot);
        Assert.DoesNotContain("(TestModule.Base)this.Make()", output);
    }

    private void RegisterShapeClasses()
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("TestModule.Base"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Base"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Base"),
                MetadataAccessor = "", Flags = TypeRecordFlags.None, Kind = TypeRecordKind.Class,
            }),
            (SwiftTypeName.FromModuleQualifiedName("TestModule.Derived"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Derived"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Derived"),
                MetadataAccessor = "", Flags = TypeRecordFlags.None, Kind = TypeRecordKind.Class,
                SuperclassTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Base"),
            })
        });
    }

    private MethodDecl CreateGetMethod(string returnType)
    {
        var get = CreateMethodDecl("get");
        get.CSSignature[0] = get.CSSignature[0] with { SwiftTypeSpec = new NamedTypeSpec(returnType) };
        get.CSSignature.Add(new ArgumentDecl
        {
            Name = "value", PrivateName = "value", SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null
        });
        return get;
    }

    [Fact]
    public void EmitProxyClass_InheritedViews_LeaveTheDisposeScope()
    {
        // A view lives for one member call, but its constructor registers it with the ambient
        // SwiftDisposeScope, which held every view until the scope exited: one dead proxy per
        // inherited call in a loop. Each view leaves the scope as soon as it is made.
        var (_, child) = CreateInheritingPair(classBound: false);

        var output = EmitProxyClass(child);

        foreach (var signature in new[] { "private IForwardBase __SwiftInheritedView0()", "private IForwardBase __SwiftInheritedMutableView0()" })
        {
            var body = ExtractMethodBody(output, signature);
            var madeAt = body.IndexOf("var view = new ForwardBaseProxy(", StringComparison.Ordinal);
            var detachedAt = body.IndexOf("global::Swift.Runtime.SwiftDisposeScope.Detach(view);", StringComparison.Ordinal);
            Assert.True(madeAt >= 0 && detachedAt > madeAt && body.IndexOf("return view;", StringComparison.Ordinal) > detachedAt, body);
        }
    }

    // ---- Composition proxies forward each member protocol's members ----
    //
    // A Swift-vended `any A & B` holds one value and a witness table per member protocol. Each
    // member protocol's members are answered by that protocol's proxy over a view of the value
    // beside its witness table, which the runtime looks up from the value's dynamic type.

    private (ModuleDecl Module, ProtocolDecl Mutable, ProtocolDecl Plain) CreateCompositionMembers(bool plainClassBound = false)
    {
        var (parent, _) = CreateInheritingPair(classBound: false);
        RegisterProtocolWithFlags("Greeter", plainClassBound ? TypeRecordFlags.ClassBound : TypeRecordFlags.None);
        var plain = CreateProtocolWithMethod("Greeter", "hello");
        plain.IsClassBound = plainClassBound;
        plain.ModuleDecl = parent.ModuleDecl;
        parent.ModuleDecl!.Protocols.Add(plain);
        return (parent.ModuleDecl, parent, plain);
    }

    private string EmitCompositionMembers(ModuleDecl module, params string[] interfaces)
    {
        var stringWriter = new StringWriter();
        var writer = new CSharpWriter(stringWriter);
        _emitter.EmitCompositionMemberImplementations(writer, interfaces, module, "Swift.Runtime.ExistentialContainer2");
        return stringWriter.ToString();
    }

    [Fact]
    public void EmitCompositionMembers_ForwardThroughEachMemberProtocolsProxy()
    {
        var (module, _, _) = CreateCompositionMembers();

        var output = EmitCompositionMembers(module, "IForwardBase", "IGreeter");

        Assert.DoesNotContain("NotSupportedException", output);
        var view = ExtractMethodBody(output, "private IForwardBase __SwiftMemberView0()");
        Assert.Contains("new ForwardBaseProxy(global::Swift.Runtime.SwiftProtocolRegistry.CompositionMember<IForwardBase, Swift.Runtime.ExistentialContainer2>(_swiftContainer))", view);
        Assert.True(view.IndexOf("if (_disposed) throw", StringComparison.Ordinal) < view.IndexOf("new ForwardBaseProxy(", StringComparison.Ordinal), view);
        Assert.Contains("global::Swift.Runtime.SwiftDisposeScope.Detach(view);", view);
        Assert.Contains("new GreeterProxy(global::Swift.Runtime.SwiftProtocolRegistry.CompositionMember<IGreeter, Swift.Runtime.ExistentialContainer2>(_swiftContainer))",
            ExtractMethodBody(output, "private IGreeter __SwiftMemberView1()"));
        // Greeter has nothing that mutates: no owned view, no write-back.
        Assert.DoesNotContain("__SwiftMemberMutableView1", output);

        var counterDeclaration = System.Text.RegularExpressions.Regex.Match(output, @"public [\w.:]+ Counter\r?\n");
        Assert.True(counterDeclaration.Success, output);
        var counter = ExtractMethodBody(output, counterDeclaration.Value);
        Assert.Contains("get { var __view = this.__SwiftMemberView0(); try { return __view.Counter; }", counter);
        Assert.Contains("set { var __view = this.__SwiftMemberMutableView0(); try { __view.Counter = value; }", counter);
        Assert.Contains("this.__SwiftMemberWriteBack0(__view)", counter);

        var bump = ExtractMethodBody(output, "public void Bump()");
        Assert.Contains("var __view = this.__SwiftMemberMutableView0();", bump);
        Assert.Contains("this.__SwiftMemberWriteBack0(__view)", bump);
        Assert.DoesNotContain("WriteBack", ExtractMethodBody(output, "public void Ping()"));
        Assert.Contains("__view.Hello();", ExtractMethodBody(output, "public void Hello()"));
        Assert.Contains("return __view.DelayedAsync(cancellationToken);", output);
    }

    [Fact]
    public void EmitCompositionMembers_AMutationRunsOnAnOwnedCopyAndInstallsItBeforeReleasingTheOld()
    {
        // Swift never stores into the composition's own container: the setter or mutating method
        // runs on the member view's owned copy, and the result is copied back. The new value is
        // installed before the old one is released, since that release can run a deinit that
        // disposes this proxy, which must then release the new value, once.
        var (module, _, _) = CreateCompositionMembers();

        var output = EmitCompositionMembers(module, "IForwardBase", "IGreeter");

        var mutableView = ExtractMethodBody(output, "private IForwardBase __SwiftMemberMutableView0()");
        Assert.Contains("CopyWireBufferRetains((IntPtr)(&owned), (IntPtr)(&borrowed)", mutableView);
        Assert.Contains("new ForwardBaseProxy(owned, ownsContainer: true)", mutableView);
        Assert.Contains("global::Swift.Runtime.SwiftDisposeScope.Detach(view);", mutableView);

        var writeBack = ExtractMethodBody(output, "private void __SwiftMemberWriteBack0(IForwardBase view)");
        var disposedAt = writeBack.IndexOf("if (_disposed)", StringComparison.Ordinal);
        var copyAt = writeBack.IndexOf("CopyWireBufferRetains((IntPtr)(&owned), (IntPtr)(&updated)", StringComparison.Ordinal);
        var savedAt = writeBack.IndexOf("var previous = _swiftContainer;", StringComparison.Ordinal);
        var installedAt = writeBack.IndexOf("_swiftContainer.Payload2 = owned.Payload2;", StringComparison.Ordinal);
        var releaseAt = writeBack.IndexOf("DestroyWireBufferRetains((IntPtr)(&previous)", StringComparison.Ordinal);
        Assert.True(disposedAt >= 0 && copyAt > disposedAt && savedAt > copyAt && installedAt > savedAt && releaseAt > installedAt, writeBack);
        Assert.True(releaseAt > writeBack.IndexOf("GC.ReRegisterForFinalize(this);", StringComparison.Ordinal), writeBack);
        Assert.Contains("proxy.Dispose();", writeBack[writeBack.IndexOf("finally", StringComparison.Ordinal)..]);
        Assert.DoesNotContain("&_swiftContainer", writeBack);
    }

    [Fact]
    public void EmitCompositionMembers_WithAClassBoundMember_KeepTheStubs()
    {
        // `any A & B` with a class-bound member is a class existential in Swift, which the opaque
        // ExistentialContainerN does not describe, so no view of it is sound.
        var (module, _, _) = CreateCompositionMembers(plainClassBound: true);

        var output = EmitCompositionMembers(module, "IForwardBase", "IGreeter");

        Assert.DoesNotContain("__SwiftMemberView", output);
        Assert.Contains("Cannot access member on Swift-backed composition existential.", output);
        Assert.Contains("public void Bump()", output);
        Assert.Contains("public void Hello()", output);
    }

    [Fact]
    public void EmitCompositionMembers_WithAMemberWithoutAProxy_StubsOnlyThatMembersMembers()
    {
        var (module, _, _) = CreateCompositionMembers();
        var ctx = new ModuleEmissionContext();
        ctx.RecordSuppressedProxy("GreeterProxy");
        var emitter = new ProtocolProxyEmitter(_typeDatabase, NullLogger.Instance, "TestModule", ctx);
        var stringWriter = new StringWriter();
        emitter.EmitCompositionMemberImplementations(new CSharpWriter(stringWriter), new[] { "IForwardBase", "IGreeter" }, module,
            "Swift.Runtime.ExistentialContainer2");
        var output = stringWriter.ToString();

        Assert.Contains("__SwiftMemberMutableView0()", ExtractMethodBody(output, "public void Bump()"));
        Assert.Contains("Cannot access member on Swift-backed composition existential.",
            output.Split('\n').Single(l => l.Contains("public void Hello()")));
        Assert.DoesNotContain("GreeterProxy(", output);
    }

    [Fact]
    public void EmitProxyClass_InheritedMembersOfAClassBoundChild_WriteNothingBack()
    {
        // A class-bound ancestor has no mutating requirement: the ancestor's proxy mutates the instance itself.
        var (_, child) = CreateInheritingPair(classBound: true);

        var output = EmitProxyClass(child);

        Assert.Contains("SwiftProtocolRegistry.Retarget<IForwardBase>(this, _swiftContainer)", output);
        Assert.DoesNotContain("WriteBack", output);
        Assert.DoesNotContain("dispatch via parent protocol proxy", output);
    }

    [Fact]
    public void EmitProxyClass_InheritedMembersOfAnAncestorWithoutAProxy_KeepTheStubs()
    {
        // A suppressed ancestor proxy is a class the module never writes: nothing to forward through.
        var (_, child) = CreateInheritingPair(classBound: false);
        var ctx = new ModuleEmissionContext();
        ctx.RecordSuppressedProxy("ForwardBaseProxy");

        var output = EmitProxyClassWithContext(child, ctx);

        Assert.DoesNotContain("__SwiftInheritedView", output);
        Assert.DoesNotContain("ForwardBaseProxy(", output);
        Assert.Contains("dispatch via parent protocol proxy", output);
        Assert.Contains("public void Bump()", output);
    }

    [Fact]
    public void EmitProxyClass_TupleParamWithDateElements_ReceiverConvertsPerElement()
    {
        // A (Date, Date) tuple param crosses the reverse-dispatch boundary as its ABI carrier
        // ValueTuple<double, double>, but the interface method takes the PUBLIC tuple
        // (DateTimeOffset, DateTimeOffset). The receiver must lift each element
        // (epoch.AddSeconds) before invoking the impl — a whole-tuple passthrough hands the
        // raw double pair to the impl call: CS1503.
        var protocolDecl = CreateSimpleProtocol("RangeProtocol");
        var method = CreateMethodDecl("visibleDates");
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "range", PrivateName = "range",
            SwiftTypeSpec = new TupleTypeSpec(new TypeSpec[]
            {
                new NamedTypeSpec("Foundation.Date"),
                new NamedTypeSpec("Foundation.Date")
            }),
            IsGeneric = false, IsInOut = false, ParentDecl = null, ModuleDecl = null
        });
        protocolDecl.Methods.Add(method);

        var output = EmitProxyClass(protocolDecl);

        // Receiver emitted for the tuple-param method, and both elements are lifted from the
        // raw double pair to DateTimeOffset before the impl call.
        Assert.Contains("static void Receive_visibleDates_", output);
        Assert.Contains(".AddSeconds(rawParam0.Item1)", output);
        Assert.Contains(".AddSeconds(rawParam0.Item2)", output);
    }

    #endregion

    #region Swift Existential Degradation Tests

    [Fact]
    public void EmitProxyClass_BlittableGetterPinsContainerAndFreesWitnessResult()
    {
        // With a properly registered type, the projected type is blittable (int)
        // and dispatch should be enabled.
        RegisterSwiftInt32();
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false, new NamedTypeSpec("Swift.Int32"));
        var output = EmitProxyClass(protocolDecl);

        // Blittable property getter should dispatch via P/Invoke, not throw

        Assert.Contains("NativeMethods.SBW_TestProtocol_get_value_0", output);
        Assert.Contains("MarshalFromSwift<", output);
        Assert.Contains("NativeMethods.SBW_TestProtocol_free_get_value_0", output);
        Assert.Contains("fixed (ExistentialContainer1*", output);

        Assert.Contains("EntryPoint = \"SBW_TestProtocol_get_value_0\"", output);
        Assert.Contains("public static partial IntPtr SBW_TestProtocol_get_value_0(IntPtr containerPtr)", output);

        Assert.Contains("EntryPoint = \"SBW_TestProtocol_free_get_value_0\"", output);
        Assert.Contains("public static partial void SBW_TestProtocol_free_get_value_0(IntPtr ptr)", output);

        Assert.Contains("fixed (ExistentialContainer1* containerPtr = &_swiftContainer)", output);
        Assert.Contains("(IntPtr)containerPtr", output);

        Assert.Contains("try {", output);
        Assert.Contains("finally {", output);
    }

    [Fact]
    public void EmitProxyClass_ThrowingBlittableMethod_EmitsDispatchWithErrorOut()
    {
        RegisterSwiftInt32();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "tryGetValue",
            MangledName = "$stryGetValue",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = true,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        // Throwing blittable methods now dispatch via P/Invoke with error-out
        Assert.Contains("SBW_TestProtocol_method_tryGetValue", output);
        Assert.Contains("resultPtr == IntPtr.Zero", output);
        Assert.Contains("ThrowSwiftError", output);
        Assert.DoesNotContain("Cannot call method 'TryGetValue'", output);
    }

    [Fact]
    public void EmitProxyClass_ThrowingMethod_ProjectedNonBlittable_DisablesDispatch()
    {
        // Without TypeDatabase registration, Swift.Int projects to Swift.AnyType (non-blittable).
        // Even though ClassifyMethodDispatch returns ThrowingBlittableOrString (Swift-side check passes),
        // the secondary C#-side validation must catch the degraded projection and fall back to SB0003.
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "tryGetValue",
            MangledName = "$stryGetValue",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = true,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        // Projected type is AnyType (not blittable) — dispatch disabled despite throwing classification
        Assert.Contains("SB0003", output);
        Assert.Contains("Cannot call method 'TryGetValue'", output);
        Assert.DoesNotContain("SwiftException", output);
    }

    [Fact]
    public void EmitProxyClass_AsyncMethod_EmitsNotSupportedException()
    {
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "fetchValue",
            MangledName = "$sfetchValue",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = true,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        // Async methods should NOT be dispatched, even with blittable types
        Assert.Contains("Cannot call method 'FetchValueAsync'", output);
        Assert.DoesNotContain("SBW_TestProtocol_method_fetchValue", output);
    }

    [Fact]
    public void EmitProxyClass_AsyncMethodReceiver_UnwrapsTaskBeforeMarshalling()
    {
        // The LEGACY blocking reverse-dispatch receiver — the fallback for async requirements the
        // real reverse-async witness predicate (EveryProtocolEmitter.EmitsRealAsyncWitness) rejects.
        // An inout parameter is such a shape (its write-back cannot land after a suspension) and keeps
        // a blittable-primitive (Int32) return, so the legacy value-marshalling arm
        // (`return MarshalToSwiftBuffer(result);`) still fires.
        //
        // On the legacy path the async requirement is satisfied through the sync-ABI witness slot: the
        // C# impl returns Task<T> while the Swift witness reads the unwrapped T. The receiver must block
        // the Task and marshal T — emitting MarshalToSwiftBuffer(Task<T>) directly hands Swift a managed
        // Task object header where it expects the value, silently corrupting the return ABI. Asserts the
        // unwrap is present and that the marshalled value is `result` (the unwrapped value), never the Task.
        RegisterSwiftInt32();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "fetchValue",
            MangledName = "$sfetchValue",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = true,
            // [0] = Int32 return; [1] = an inout Int32, so EmitsRealAsyncWitness rejects it and the
            // legacy blocking receiver is emitted.
            CSSignature = new List<ArgumentDecl> { Int32Arg(), Int32Arg(), Int32InOutArg() },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        var receiverBody = ExtractMethodBody(output, "private static IntPtr Receive_fetchValue_0(");
        // The Task is blocked synchronously so `result` is the unwrapped value the sync witness reads.
        Assert.Contains(".GetAwaiter().GetResult()", receiverBody);
        Assert.Contains("MarshalToSwiftBuffer(result)", receiverBody);
        // The impl call itself must carry the unwrap appended to the call expression (not a bare Task
        // assignment): `impl.FetchValueAsync(<args>).GetAwaiter().GetResult()`. The bare-Task form
        // `FetchValueAsync();` (call immediately terminated by a semicolon) must never appear.
        Assert.Contains("impl.FetchValueAsync(", receiverBody);
        Assert.DoesNotContain("FetchValueAsync();", receiverBody);
    }

    [Fact]
    public void EmitProxyClass_LegacyBlockingAsyncReceiver_WithSyncNamesake_BindsAsyncOverloadViaExplicitCancellationToken()
    {
        // AF05 ruling-b completion on the LEGACY blocking receiver. A protocol pairs a
        // non-real-async-witness async requirement with a SYNC namesake projecting to the SAME C# name.
        // Async methods carry a trailing `CancellationToken cancellationToken = default`, so:
        //   • async `fetch(_:_:_:_:_:) async -> Int32` → `Task<int> FetchAsync(int×5, CancellationToken)`
        //   • sync  `fetchAsync(_:_:_:_:_:) -> Int32`   → `int FetchAsync(int×5)`
        // are two DISTINCT overloads (ruling b keeps both). Both take one inout parameter, which keeps
        // the async one off the real reverse-async witness and on the LEGACY blocking receiver, which forwards
        // `impl.FetchAsync(args).GetAwaiter().GetResult()`. A BARE arg list binds the sync
        // `int FetchAsync(int×5)` overload (exact arity) whose return is not awaitable → `.GetAwaiter()`
        // is a CS1061 in the generated proxy. The receiver must pass the trailing token explicitly so the
        // call binds the async `Task<int>` overload. Red-without-fix: the impl call closed right before
        // `.GetAwaiter()` with no token, binding the wrong overload (the proxy then fails to compile).
        RegisterSwiftInt32();
        var protocolDecl = CreateSimpleProtocol("AsyncBlockingOverload");
        // Async requirement: Int32 return + 4 Int32 params + an inout Int32, which keeps it off the real-async witness.
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "fetch",
            MangledName = "$sfetch",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = true,
            CSSignature = new List<ArgumentDecl> { Int32Arg(), Int32Arg(), Int32Arg(), Int32Arg(), Int32Arg(), Int32InOutArg() },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsSynthesizedAccessor = false
        });
        // Sync namesake: projects to `int FetchAsync(int×5)`, the colliding exact-arity overload.
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "fetchAsync",
            MangledName = "$sfetchAsync",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl> { Int32Arg(), Int32Arg(), Int32Arg(), Int32Arg(), Int32Arg(), Int32InOutArg() },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        // The async legacy-blocking receiver forwards through the impl with the trailing token explicit, so
        // the call binds `Task<int> FetchAsync(int×5, CancellationToken)` and the await-unwrap compiles.
        // The token must sit INSIDE the impl call (immediately before the unwrap), not after it.
        var asyncReceiverBody = ExtractMethodBody(output, "private static IntPtr Receive_fetch_");
        Assert.Contains(
            "default(global::System.Threading.CancellationToken)).GetAwaiter().GetResult()",
            asyncReceiverBody);
    }

    [Fact]
    public void EmitProxyClass_AsyncReceiver_FailFastsWithMemberName_SyncReceiverKeepsPlainFailFast()
    {
        // Finding 36: on the LEGACY blocking reverse-dispatch path the async receiver blocks the Task on
        // the synchronously-blocked slot (upstream Issue 1) and has no Swift error channel, so any escape
        // — cancellation or otherwise — is process-terminating. The async close must therefore be
        // member-named (loud, attributable) and split the cancellation case out, while a SIBLING sync
        // receiver in the same proxy keeps the anonymous plain FailFast. This pins the `method.IsAsync`
        // close selection so a refactor can't silently regress either receiver onto the other's policy.
        // The async fixture takes an inout parameter, so EmitsRealAsyncWitness rejects it and it lands on
        // the legacy blocking receiver (an async method without one takes the real reverse-async witness,
        // which carries faults back to Swift, not a FailFast).
        RegisterSwiftInt32();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "fetchValue",
            MangledName = "$sfetchValue",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = true,
            // [0] = Int32 return; [1] = an inout Int32, which keeps it off the real-async witness and
            // on the legacy blocking receiver under test here.
            CSSignature = new List<ArgumentDecl> { Int32Arg(), Int32InOutArg() },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsSynthesizedAccessor = false
        });
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "refresh",
            MangledName = "$srefresh",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        var asyncBody = ExtractMethodBody(output, "private static IntPtr Receive_fetchValue_0(");
        // Member-named, both arms, cancellation split out.
        Assert.Contains("FailFastAsyncWitnessCancellation", asyncBody);
        Assert.Contains("FailFastAsyncWitnessException", asyncBody);
        Assert.Contains("\"TestProtocol.fetchValue\"", asyncBody);
        Assert.Contains("catch (global::System.OperationCanceledException", asyncBody);
        // The async receiver must NOT fall back to the anonymous sync FailFast.
        Assert.DoesNotContain("FailFastUnhandledClosureException", asyncBody);

        var syncBody = ExtractMethodBody(output, "private static IntPtr Receive_refresh_1(");
        // The sync receiver keeps the plain (anonymous) FailFast and never adopts the async policy.
        Assert.Contains("FailFastUnhandledClosureException", syncBody);
        Assert.DoesNotContain("FailFastAsyncWitness", syncBody);
        Assert.DoesNotContain("OperationCanceledException", syncBody);
    }

    [Fact]
    public void EmitProxyClass_RealAsyncWitnessReceiver_NonThrowing_StartsTheTaskWithoutBlocking()
    {
        // A non-throwing async requirement takes the real reverse-async witness, so the receiver is the
        // widened `void` slot taking the call state, the two resume entries and the cancellation slot,
        // and it starts the implementation's task instead of blocking on it. A non-throwing requirement
        // cannot report cancellation, so the call is created with `throws: false`.
        RegisterSwiftInt32();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(RealAsyncFetchValue(throws: false));
        var output = EmitProxyClass(protocolDecl);

        var body = ExtractMethodBody(output, "private static unsafe void Receive_fetchValue_0(");
        Assert.DoesNotContain("private static IntPtr Receive_fetchValue_0(", output);
        Assert.Contains("IntPtr callState", body);
        Assert.Contains("IntPtr resumeValue", body);
        Assert.Contains("IntPtr resumeError", body);
        Assert.Contains("IntPtr cancelSlot", body);
        Assert.Contains("new global::Swift.Runtime.ReverseAsyncWitnessCall(callState, resumeValue, resumeError, \"TestProtocol.fetchValue\", throws: false)", body);
        Assert.Contains("__call.RegisterCancellation(cancelSlot)", body);
        Assert.Contains("__call.Start(() => impl.FetchValueAsync(", body);
        Assert.Contains("__token)", body);
        Assert.DoesNotContain(".GetAwaiter().GetResult()", body);
        // A receiver-side fault resumes the call (the runtime decides how), never an anonymous FailFast.
        Assert.Contains("__call.Fail(__uco_ex);", body);
    }

    [Fact]
    public void EmitProxyClass_RealAsyncWitnessReceiver_Throwing_HandsTheTokenToTheImplementation()
    {
        RegisterSwiftInt32();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(RealAsyncFetchValue(throws: true));
        var output = EmitProxyClass(protocolDecl);

        var body = ExtractMethodBody(output, "private static unsafe void Receive_fetchValue_0(");
        Assert.Contains("throws: true", body);
        Assert.Contains("var __token = __call.RegisterCancellation(cancelSlot);", body);
        Assert.Contains("impl.FetchValueAsync(param0, __token)", body);
        Assert.DoesNotContain(".GetAwaiter().GetResult()", body);
        Assert.DoesNotContain("default(global::System.Threading.CancellationToken)", body);
    }

    [Fact]
    public void EmitProxyClass_RealAsyncWitnessReceiver_SiblingGroup_ResolvesImplAcrossSiblingInterfaces()
    {
        // When a real-async requirement participates in a same-signature sibling group, the owner
        // receiver resolves THIS handle's live impl across the primary interface THEN each recorded
        // sibling interface and starts that interface's member, so a smaller-sibling proxy reached
        // through the owner's process-wide vtable is still located instead of failing a live impl.
        // Each arm starts its own member, so no arm names the task type: a collection return's task
        // type is the interface's, not the parameter projection of the Swift type.
        RegisterSwiftInt32();
        var protocolDecl = CreateSimpleProtocol("OwnerAsyncProto");
        var method = RealAsyncFetchValue(throws: false);
        protocolDecl.Methods.Add(method);
        var output = EmitProxyClassWithMethodSibling(protocolDecl, method);

        var body = ExtractMethodBody(output, "private static unsafe void Receive_fetchValue_0(");
        Assert.Contains("IntPtr callState", body);
        Assert.DoesNotContain(".GetAwaiter().GetResult()", body);
        Assert.Contains("Swift.Runtime.ProxyLifetimeTracker.ResolveImpl<", body);
        Assert.Contains("__impl_primary", body);
        Assert.Contains("__impl_s0", body);
        Assert.Contains("SiblingFallbackProto", body);
        Assert.Contains("__call.Start(() => __impl_primary.", body);
        Assert.Contains("__call.Start(() => __impl_s0.", body);
        Assert.DoesNotContain("__start", body);
        Assert.Contains("across the primary proxy and all sibling proxies", body);
        Assert.Contains("__call.Start(", body);
    }

    // `func fetchValue(_: Int32) async [throws] -> Int32`: takes the real reverse-async witness.
    private static MethodDecl RealAsyncFetchValue(bool throws) => new()
    {
        Name = "fetchValue",
        MangledName = "$sfetchValue",
        MethodType = MethodType.Instance,
        IsConstructor = false,
        Throws = throws,
        IsAsync = true,
        CSSignature = new List<ArgumentDecl> { Int32Arg(), Int32Arg() },
        GenericParameters = new List<GenericArgumentDecl>(),
        ParentDecl = null,
        ModuleDecl = null,
        IsSynthesizedAccessor = false
    };

    [Fact]
    public void EmitProxyClass_ThrowingVoidMethod_EmitsErrorOutCheck()
    {
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "disconnect",
            MangledName = "$sdisconnect",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = true,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        // Throwing void methods dispatch with errorOut check
        Assert.Contains("SBW_TestProtocol_method_disconnect", output);
        Assert.Contains("if (errorOut != IntPtr.Zero)", output);
        Assert.Contains("ThrowSwiftError", output);
        Assert.DoesNotContain("Cannot call method 'Disconnect'", output);
    }

    [Fact]
    public void EmitProxyClass_ThrowingStringMethod_EmitsUtf8DecodeWithError()
    {
        RegisterSwiftString();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "tryGetName",
            MangledName = "$stryGetName",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = true,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        // Throwing string methods dispatch with error check + UTF-8 decode
        Assert.Contains("SBW_TestProtocol_method_tryGetName", output);
        Assert.Contains("resultPtr == IntPtr.Zero", output);
        Assert.Contains("Encoding.UTF8.GetString", output);
        Assert.Contains("ThrowSwiftError", output);
        Assert.DoesNotContain("Cannot call method", output);
    }

    [Fact]
    public void EmitProxyClass_ThrowingBlittableMethod_EmitsPInvokeWithErrorOut()
    {
        RegisterSwiftInt32();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "tryGetBool",
            MangledName = "$stryGetBool",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = true,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Bool"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        // P/Invoke should have errorOut parameter
        Assert.Contains("SBW_TestProtocol_method_tryGetBool", output);
        Assert.Contains("SBW_GetErrorDescription", output);
        Assert.Contains("SBW_ReleaseError", output);
    }

    [Fact]
    public void EmitProxyClass_StringGetterUsesUtf8SliceWitnessImport()
    {
        RegisterSwiftString();
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "name", hasGetter: true, hasSetter: false, new NamedTypeSpec("Swift.String"));
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("NativeMethods.SBW_TestProtocol_get_name_0", output);
        Assert.Contains("Utf8Slice", output);
        Assert.Contains("Encoding.UTF8.GetString", output);
        Assert.Contains("return str;", output);
        Assert.DoesNotContain("Cannot get property 'Name'", output);

        Assert.Contains("SBW_TestProtocol_get_name_0", output);
        Assert.Contains("SBW_TestProtocol_free_get_name_0", output);
    }

    [Fact]
    public void EmitProxyClass_StringPropertyGetter_NoTypeDB_StillUsesIdiomaticDispatch()
    {
        // TypeConversionHandler recognizes Swift.String by name (not via TypeDB registration),
        // so idiomatic string dispatch is used even without explicit TypeDB registration.
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "name", hasGetter: true, hasSetter: false, new NamedTypeSpec("Swift.String"));
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Encoding.UTF8.GetString", output);
        Assert.Contains("return str;", output);
    }

    [Fact]
    public void EmitProxyClass_BlittableMethodWithReturn_RegisteredType_EmitsWitnessDispatch()
    {
        // With a properly registered type, the projected return type is blittable
        // and dispatch should be enabled.
        RegisterSwiftInt32();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "getValue",
            MangledName = "$sgetValue",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        // Blittable method should dispatch via P/Invoke
        Assert.Contains("NativeMethods.SBW_TestProtocol_method_getValue_0", output);
        Assert.Contains("NativeMethods.SBW_TestProtocol_free_method_getValue_0", output);
        Assert.Contains("MarshalFromSwift<", output);
        Assert.DoesNotContain("Cannot call method 'GetValue'", output);
    }

    [Fact]
    public void EmitProxyClass_NonBlittableProjectionReportsUnavailableWitnessDispatch()
    {
        // When TypeDatabase is incomplete, Swift.Int projects to Swift.AnyType.
        // Even though the Swift return type is blittable, the C# method signature
        // would return Swift.AnyType while dispatch emits MarshalFromSwift<nint> —
        // a type mismatch. Dispatch must be disabled.
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "getValue",
            MangledName = "$sgetValue",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        // Projected return type is Swift.AnyType (not blittable) — dispatch disabled

        Assert.Contains("Cannot call method 'GetValue'", output);
        Assert.DoesNotContain("NativeMethods.SBW_TestProtocol_method_getValue", output);

        Assert.Contains("EntryPoint = \"SBW_TestProtocol_method_getValue_0\"", output);
        Assert.Contains("EntryPoint = \"SBW_TestProtocol_free_method_getValue_0\"", output);

        Assert.Contains("SB0003", output);
        Assert.Contains("cannot be called on protocol-typed values", output);
    }

    [Fact]
    public void EmitProxyClass_StringMethodWithReturn_EmitsUtf8SliceDispatch()
    {
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "getName",
            MangledName = "$sgetName",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        // String method return should dispatch via Utf8Slice
        Assert.Contains("NativeMethods.SBW_TestProtocol_method_getName_0", output);
        Assert.Contains("Utf8Slice", output);
        Assert.Contains("Encoding.UTF8.GetString", output);
        Assert.DoesNotContain("Cannot call method 'GetName'", output);
    }

    #endregion

    #region Dispose and Lifecycle Tests

    [Fact]
    public void EmitProxyClass_DisposeDoesNotReleaseEveryProtocolHandle()
    {
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false);
        var output = EmitProxyClass(protocolDecl);

        // ProxyLifetimeTracker (anchored on the impl) owns the +1 release path now.
        // Dispose must NOT call Arc.Release on the handle — that would deallocate
        // the Swift EveryProtocol while in-flight dispatches may still be running.
        var disposeIndex = output.IndexOf("public void Dispose()");
        Assert.NotEqual(-1, disposeIndex);
        // Find the closing brace of Dispose by walking forward a bounded amount.
        var disposeBody = output.Substring(disposeIndex, Math.Min(1200, output.Length - disposeIndex));
        Assert.DoesNotContain("Arc.Release(_everyProtocolHandle)", disposeBody);
        Assert.DoesNotContain("_everyProtocol.Dispose()", disposeBody);
    }

    [Fact]
    public void EmitProxyClass_PropertyGetterThrowsAfterDispose()
    {
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false);
        var output = EmitProxyClass(protocolDecl);

        // Find the property getter body and verify ObjectDisposedException is there
        var getterIdx = output.IndexOf("public Swift.AnyType Value");
        Assert.True(getterIdx >= 0, "Property not found in output");
        var getterSection = output.Substring(getterIdx, Math.Min(500, output.Length - getterIdx));
        Assert.Contains("ObjectDisposedException", getterSection);
    }

    [Fact]
    public void EmitProxyClass_PropertySetterThrowsAfterDispose()
    {
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: true);
        var output = EmitProxyClass(protocolDecl);

        // Find the property setter body and verify ObjectDisposedException is there
        var setIdx = output.IndexOf("set\n");
        if (setIdx < 0) setIdx = output.IndexOf("set\r\n");
        Assert.True(setIdx >= 0, "Property setter not found in output");
        var setterSection = output.Substring(setIdx, Math.Min(500, output.Length - setIdx));
        Assert.Contains("ObjectDisposedException", setterSection);
    }

    [Fact]
    public void EmitProxyClass_NotSupportedPropertyStubThrowsAfterDispose()
    {
        // Create a protocol with a property that is in closureSkippedPropertyNames
        var protocolDecl = CreateProtocolWithProperty("StubProtocol", "callback", hasGetter: true, hasSetter: true);

        // Emit with the property name in BOTH skippedPropertyNames and closureSkippedPropertyNames
        // to route through EmitNotSupportedPropertyStub
        var stringWriter = new StringWriter();
        var writer = new CSharpWriter(stringWriter);
        _emitter.EmitProxyClass(writer, protocolDecl,
            skippedPropertyNames: new HashSet<string> { "callback" },
            closureSkippedPropertyNames: new HashSet<string> { "callback" });
        var output = stringWriter.ToString();

        // Find the Callback property stub (skip past the weak-ref _csharpImpl
        // property that is emitted first, before any interface members).
        // The generator pascal-cases "callback" -> "Callback" for the C# name,
        // but the exact member modifiers can vary — just search for " Callback".
        var propertyIdx = output.IndexOf(" Callback\n");
        if (propertyIdx < 0) propertyIdx = output.IndexOf(" Callback ");
        Assert.True(propertyIdx >= 0, "Callback property not found in output");
        var propertySection = output.Substring(propertyIdx, Math.Min(1500, output.Length - propertyIdx));

        // Find the property and verify ObjectDisposedException guard in getter
        var getterIdx = propertySection.IndexOf("get\n");
        if (getterIdx < 0) getterIdx = propertySection.IndexOf("get\r\n");
        Assert.True(getterIdx >= 0, "Property getter stub not found in output");
        var getterSection = propertySection.Substring(getterIdx, Math.Min(500, propertySection.Length - getterIdx));
        Assert.Contains("ObjectDisposedException", getterSection);
        // Guard must appear before NotSupportedException
        var disposeIdx = getterSection.IndexOf("ObjectDisposedException");
        var notSupportedIdx = getterSection.IndexOf("NotSupportedException");
        Assert.True(notSupportedIdx >= 0, "NotSupportedException not found in getter stub");
        Assert.True(disposeIdx < notSupportedIdx, "ObjectDisposedException guard must come before NotSupportedException in getter");

        // Verify ObjectDisposedException guard in setter
        var setIdx = propertySection.IndexOf("set\n");
        if (setIdx < 0) setIdx = propertySection.IndexOf("set\r\n");
        Assert.True(setIdx >= 0, "Property setter stub not found in output");
        var setterSection = propertySection.Substring(setIdx, Math.Min(500, propertySection.Length - setIdx));
        Assert.Contains("ObjectDisposedException", setterSection);
        var setDisposeIdx = setterSection.IndexOf("ObjectDisposedException");
        var setNotSupportedIdx = setterSection.IndexOf("NotSupportedException");
        Assert.True(setNotSupportedIdx >= 0, "NotSupportedException not found in setter stub");
        Assert.True(setDisposeIdx < setNotSupportedIdx, "ObjectDisposedException guard must come before NotSupportedException in setter");
    }

    [Fact]
    public void EmitProxyClass_MethodThrowsAfterDispose()
    {
        var protocolDecl = CreateProtocolWithMethod("TestProtocol", "doSomething");
        var output = EmitProxyClass(protocolDecl);

        // Find the method body and verify ObjectDisposedException is there
        var methodIdx = output.IndexOf("public void DoSomething()");
        Assert.True(methodIdx >= 0, "Method not found in output");
        var methodSection = output.Substring(methodIdx, Math.Min(500, output.Length - methodIdx));
        Assert.Contains("ObjectDisposedException", methodSection);
    }

    [Fact]
    public void EmitProxyClass_SubscriptThrowsAfterDispose()
    {
        var protocolDecl = CreateSimpleProtocol("IndexedProtocol");
        protocolDecl.Subscripts.Add(new SubscriptDecl
        {
            Name = "subscript",
            MangledName = "$s7IndexedP9subscriptS2icig",
            ReturnTypeSpec = new NamedTypeSpec("Swift.Int"),
            IndexParameters = new List<ArgumentDecl>
            {
                new()
                {
                    Name = "index",
                    PrivateName = "index",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            IsStatic = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("subscript_get") },
                new SetAccessorDecl { Method = CreateMethodDecl("subscript_set") }
            },
            ParentDecl = null,
            ModuleDecl = null
        });
        var output = EmitProxyClass(protocolDecl);

        // Find the subscript getter body and verify ObjectDisposedException guard
        var subscriptIdx = output.IndexOf("public Swift.AnyType this[");
        Assert.True(subscriptIdx >= 0, "Subscript not found in output");
        var subscriptSection = output.Substring(subscriptIdx, Math.Min(800, output.Length - subscriptIdx));
        Assert.Contains("ObjectDisposedException", subscriptSection);
    }

    [Fact]
    public void EmitProxyClass_NotSupportedMethodStubThrowsAfterDispose()
    {
        // Create a protocol with a method that routes through EmitNotSupportedMethodStub
        var protocolDecl = CreateProtocolWithMethod("StubMethodProtocol", "apply");

        // Get the method signature key to populate skipped sets
        var method = protocolDecl.Methods.First(m => m.Name == "apply");
        var methodKey = ProtocolSignatureHelper.GetMethodSignatureKey(method, _typeDatabase, protocolDecl);

        // Emit with the method key in BOTH skippedMethodKeys and closureSkippedMethodKeys
        // to route through EmitNotSupportedMethodStub
        var stringWriter = new StringWriter();
        var writer = new CSharpWriter(stringWriter);
        _emitter.EmitProxyClass(writer, protocolDecl,
            skippedMethodKeys: new HashSet<string> { methodKey },
            closureSkippedMethodKeys: new HashSet<string> { methodKey });
        var output = stringWriter.ToString();

        // Find the method stub and verify ObjectDisposedException is emitted before _csharpImpl
        var methodIdx = output.IndexOf("public void Apply(");
        Assert.True(methodIdx >= 0, "Method stub not found in output");
        var methodSection = output.Substring(methodIdx, Math.Min(500, output.Length - methodIdx));
        Assert.Contains("ObjectDisposedException", methodSection);
        // Guard must appear before _csharpImpl check
        var disposeIdx = methodSection.IndexOf("ObjectDisposedException");
        var implIdx = methodSection.IndexOf("_csharpImpl");
        Assert.True(disposeIdx < implIdx, "ObjectDisposedException guard must come before _csharpImpl check");
        // Should also contain NotSupportedException (this is a stub)
        Assert.Contains("NotSupportedException", methodSection);
    }

    [Fact]
    public void EmitProxyClass_MarshalToSwiftThrowsAfterDispose()
    {
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false);
        var output = EmitProxyClass(protocolDecl);

        // Find MarshalToSwift body and verify ObjectDisposedException guard
        var marshalIdx = output.IndexOf("public int MarshalToSwift(");
        Assert.True(marshalIdx >= 0, "MarshalToSwift not found in output");
        var marshalSection = output.Substring(marshalIdx, Math.Min(500, output.Length - marshalIdx));
        Assert.Contains("ObjectDisposedException", marshalSection);
    }

    [Fact]
    public void EmitProxyClass_GetExistentialContainerThrowsAfterDispose()
    {
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false);
        var output = EmitProxyClass(protocolDecl);

        // E2: GetExistentialContainer is now an explicit interface implementation (hidden from public API)
        var containerIdx = output.IndexOf("ISwiftExistentialConvertible<ExistentialContainer1>.GetExistentialContainer()");
        Assert.True(containerIdx >= 0, "GetExistentialContainer explicit interface impl not found in output");
        var containerSection = output.Substring(containerIdx, Math.Min(500, output.Length - containerIdx));
        Assert.Contains("ObjectDisposedException", containerSection);
    }

    #endregion

    #region Witness Dispatch P/Invoke Tests

    [Fact]
    public void EmitProxyClass_BlittableGetter_UsesCdeclCallingConvention()
    {
        RegisterSwiftInt32();
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: false, new NamedTypeSpec("Swift.Int32"));
        var output = EmitProxyClass(protocolDecl);

        // Both accessor and free are C-convention imports of their own
        var lines = output.Split('\n').Select(l => l.Trim()).ToArray();

        // Verify the accessor import
        var accessorLibraryImportIdx = Array.FindIndex(lines, l => l.Contains("LibraryImport") && l.Contains("SBW_TestProtocol_get_value_0"));
        Assert.True(accessorLibraryImportIdx > 0, "Accessor LibraryImport not found");
        PInvokeConventionAssert.CConvention(output, "SBW_TestProtocol_get_value_0");

        // Verify the free import
        var freeLibraryImportIdx = Array.FindIndex(lines, l => l.Contains("LibraryImport") && l.Contains("SBW_TestProtocol_free_get_value_0"));
        Assert.True(freeLibraryImportIdx > 0, "Free LibraryImport not found");
        PInvokeConventionAssert.CConvention(output, "SBW_TestProtocol_free_get_value_0");
    }

    [Fact]
    public void EmitProxyClass_BlittableSetterDispatchesThroughWitnessImport()
    {
        // With a properly registered type, setters should dispatch
        RegisterSwiftInt32();
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "value", hasGetter: true, hasSetter: true, new NamedTypeSpec("Swift.Int32"));
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("NativeMethods.SBW_TestProtocol_set_value_0", output);
        Assert.DoesNotContain("Cannot set property 'Value'", output);

        Assert.Contains("EntryPoint = \"SBW_TestProtocol_set_value_0\"", output);
        Assert.Contains("public static partial void SBW_TestProtocol_set_value_0(IntPtr containerPtr, IntPtr valuePtr)", output);
    }

    [Fact]
    public void EmitProxyClass_StringSetter_RegisteredType_EmitsUtf8SliceDispatch()
    {
        RegisterSwiftString();
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "name", hasGetter: true, hasSetter: true, new NamedTypeSpec("Swift.String"));
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("NativeMethods.SBW_TestProtocol_set_name_0", output);
        Assert.Contains("Encoding.UTF8.GetBytes", output);
        Assert.Contains("Utf8Slice", output);
        Assert.DoesNotContain("Cannot set property 'Name'", output);
    }

    [Fact]
    public void EmitProxyClass_MethodWithBlittableParam_RegisteredType_DispatchEnabled()
    {
        // When the TypeDatabase properly registers a primitive type, the projected
        // C# type is blittable (e.g. int) and dispatch should be enabled.
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("Swift.Int32"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Int32"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            })
        });

        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "setValue",
            MangledName = "$ssetValue",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                },
                new()
                {
                    Name = "newValue",
                    PrivateName = "newValue",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        // Projected type int is blittable → dispatch enabled
        Assert.Contains("NativeMethods.SBW_TestProtocol_method_setValue_0", output);
        Assert.DoesNotContain("Cannot call method 'SetValue'", output);
        Assert.Contains("var arg0Slice = newValue;", output);
    }

    [Fact]
    public void EmitProxyClass_MethodWithBlittableSwiftType_ProjectedNonBlittable_DisablesDispatch()
    {
        // When the TypeDatabase is incomplete, a blittable Swift type (Swift.Int)
        // projects to Swift.AnyType in C#. The dispatch gate must detect this
        // mismatch and fall back to NotSupportedException — otherwise the emitted
        // code would attempt pointer operations on a non-primitive type.
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "setValue",
            MangledName = "$ssetValue",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                },
                // Swift.Int is blittable in Swift, but with empty TypeDatabase
                // projects to Swift.AnyType in C# — not a blittable primitive
                new()
                {
                    Name = "newValue",
                    PrivateName = "newValue",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        // Projected type is Swift.AnyType (not blittable) → dispatch disabled
        Assert.Contains("Cannot call method 'SetValue'", output);
        Assert.DoesNotContain("NativeMethods.SBW_TestProtocol_method_setValue", output);
    }

    [Fact]
    public void EmitProxyClass_MethodWithStringParam_EmitsStringDispatch()
    {
        // A method with a String parameter should now be dispatched via Utf8Slice
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "setName",
            MangledName = "$ssetName",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                },
                new()
                {
                    Name = "name",
                    PrivateName = "name",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        // Should dispatch — String params are now supported via Utf8Slice
        Assert.Contains("NativeMethods.SBW_TestProtocol_method_setName_0", output);
        Assert.Contains("Encoding.UTF8.GetBytes", output);
        Assert.DoesNotContain("Cannot call method 'SetName'", output);

        // P2 fix: handles declared before try, IsAllocated check in finally
        Assert.Contains("var arg0Handle = default(GCHandle);", output);
        Assert.Contains("if (arg0Handle.IsAllocated) arg0Handle.Free();", output);
    }

    #endregion

    #region SB0003 Diagnostic Tests

    [Fact]
    public void EmitProxyClass_NonDispatchableMethod_ReportsTheWitnessAsUndispatchable()
    {
        // The member IS emitted (with an [Obsolete] SB0003 on it), so the plain skip path would
        // record nothing for it — the report must still name it as a degraded requirement.
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "getValue",
            MangledName = "$sgetValue",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClassCapturingReport(protocolDecl, out var report);

        Assert.Contains("SB0003", output);
        var row = Assert.Single(
            report.SkippedItems, i => i.Reason == SkipReason.ProtocolWitnessNotDispatchable);
        Assert.Equal("getValue", row.Name);
        Assert.Equal(BindingItemKind.Method, row.Kind);
        Assert.False(string.IsNullOrWhiteSpace(row.Details));
    }

    [Fact]
    public void EmitProxyClass_DispatchableMethod_ReportsNoUndispatchableWitness()
    {
        RegisterSwiftInt32();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "getValue",
            MangledName = "$sgetValue",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        EmitProxyClassCapturingReport(protocolDecl, out var report);

        Assert.DoesNotContain(
            report.SkippedItems, i => i.Reason == SkipReason.ProtocolWitnessNotDispatchable);
    }

    [Fact]
    public void EmitProxyClass_NonDispatchableProperty_ReportsTheWitnessAsUndispatchable()
    {
        var typeSpec = new NamedTypeSpec("SomeModule.UnsupportedType");
        var protocolDecl = CreateProtocolWithProperty(
            "TestProtocol", "weird", hasGetter: true, hasSetter: false, typeSpec);

        var output = EmitProxyClassCapturingReport(protocolDecl, out var report);

        Assert.Contains("SB0003", output);
        var row = Assert.Single(
            report.SkippedItems, i => i.Reason == SkipReason.ProtocolWitnessNotDispatchable);
        Assert.Equal("weird", row.Name);
        Assert.Equal(BindingItemKind.Property, row.Kind);
    }

    [Fact]
    public void EmitProxyClass_NonDispatchableSubscript_ReportsTheWitnessAsUndispatchable()
    {
        RegisterSwiftInt32();
        var protocol = CreateSimpleProtocol("IndexableProto");
        protocol.Subscripts.Add(new SubscriptDecl
        {
            Name = "subscript",
            ReturnTypeSpec = new NamedTypeSpec("Swift.Int32"),
            IsStatic = false,
            MangledName = "$ssubscript",
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("subscript_get") }
            },
            IndexParameters = new List<ArgumentDecl>
            {
                new() { Name = "index", PrivateName = "index",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            ParentDecl = null,
            ModuleDecl = null
        });

        var output = EmitProxyClassCapturingReport(protocol, out var report);

        Assert.Contains("SB0003", output);
        var row = Assert.Single(
            report.SkippedItems, i => i.Reason == SkipReason.ProtocolWitnessNotDispatchable);
        Assert.Equal(BindingItemKind.Subscript, row.Kind);
    }

    [Fact]
    public void EmitProxyClass_UndispatchableWitness_DoesNotCountAgainstSkippedMembers()
    {
        // A degraded member is emitted; folding it into SkippedMembers would make the emitted /
        // skipped split stop meaning "a C# declaration was / was not written".
        var typeSpec = new NamedTypeSpec("SomeModule.UnsupportedType");
        var protocolDecl = CreateProtocolWithProperty(
            "TestProtocol", "weird", hasGetter: true, hasSetter: false, typeSpec);

        EmitProxyClassCapturingReport(protocolDecl, out var report);

        Assert.Contains(
            report.SkippedItems, i => i.Reason == SkipReason.ProtocolWitnessNotDispatchable);
        Assert.Equal(0, report.SkippedMembers);
    }

    [Fact]
    public void EmitProxyClass_DispatchableMethod_DoesNotEmitSB0003()
    {
        RegisterSwiftInt32();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "getValue",
            MangledName = "$sgetValue",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocolDecl);

        // Dispatchable method should NOT have SB0003 on its declaration
        // (SB0003 may still appear in other members, so check near the method)
        var methodIdx = output.IndexOf("public int GetValue()", StringComparison.Ordinal);
        Assert.True(methodIdx >= 0, "Expected to find 'public int GetValue()' in output");
        // Look at the 300 chars before the method declaration for the absence of SB0003
        var preMethodText = output.Substring(Math.Max(0, methodIdx - 300), Math.Min(300, methodIdx));
        Assert.DoesNotContain("SB0003", preMethodText);
    }

    [Fact]
    public void EmitProxyClass_SkippedMultiClosureMethod_EmitsSafeForwardDispatchWithoutSB0003()
    {
        var protocolDecl = CreateSimpleProtocol("VendedClosureLoader");
        var method = CreateMethodDecl("load");
        method.CSSignature.Add(CreateClosureParameter("onSuccess", new NamedTypeSpec("Swift.Int32")));
        method.CSSignature.Add(CreateClosureParameter("onProgress", new NamedTypeSpec("Swift.Double")));
        method.CSSignature.Add(CreateClosureParameter("onError", new NamedTypeSpec("Swift.Int32")));
        protocolDecl.Methods.Add(method);

        var methodKey = ProtocolMethodDisambiguator.EffectiveRawKey(method, protocolDecl, _typeDatabase);
        var stringWriter = new StringWriter();
        var writer = new CSharpWriter(stringWriter);
        _emitter.EmitProxyClass(
            writer, protocolDecl,
            skippedMethodKeys: new HashSet<string> { methodKey },
            closureSkippedMethodKeys: new HashSet<string> { methodKey });
        var output = stringWriter.ToString();

        var methodIdx = output.IndexOf("public void Load(", StringComparison.Ordinal);
        Assert.True(methodIdx >= 0, "Expected the closure requirement implementation");
        var preMethodText = output.Substring(Math.Max(0, methodIdx - 400), Math.Min(400, methodIdx));
        Assert.DoesNotContain("DiagnosticId = \"SB0003\"", preMethodText);
        Assert.Contains("IntPtr arg0FuncPtr, IntPtr arg0Context, IntPtr arg1FuncPtr, IntPtr arg1Context, IntPtr arg2FuncPtr, IntPtr arg2Context", output);
        Assert.Contains("new global::Swift.Runtime.ClosureHandle(onSuccess, global::Swift.Runtime.ClosureHandlePolicy.Escaping)", output);
        Assert.Contains("new global::Swift.Runtime.ClosureHandle(onProgress, global::Swift.Runtime.ClosureHandlePolicy.Escaping)", output);
        Assert.Contains("new global::Swift.Runtime.ClosureHandle(onError, global::Swift.Runtime.ClosureHandlePolicy.Escaping)", output);
        Assert.Equal(3, EmitterTestHelpers.CountOccurrences(output, ".MarkOwnershipTransferred();"));
        Assert.Contains("NativeMethods.SBW_VendedClosureLoader_method_load_0(", output);
        Assert.Contains("#region Witness Closure Callbacks", output);

        var pInvokeIdx = output.IndexOf(
            "EntryPoint = \"SBW_VendedClosureLoader_method_load_0\"",
            StringComparison.Ordinal);
        Assert.True(pInvokeIdx >= 0, "Expected the closure witness LibraryImport");
        var pInvokePrefix = output.Substring(Math.Max(0, pInvokeIdx - 300), Math.Min(300, pInvokeIdx));
        PInvokeConventionAssert.CConvention(output, "SBW_VendedClosureLoader_method_load_0");

        var methodEnd = output.IndexOf("#endregion", methodIdx, StringComparison.Ordinal);
        var methodBody = output.Substring(methodIdx, methodEnd - methodIdx);
        Assert.Contains("finally", methodBody);
        Assert.Contains("closureHandle0.Dispose();", methodBody);
        Assert.Contains("closureHandle1.Dispose();", methodBody);
        Assert.Contains("closureHandle2.Dispose();", methodBody);
    }

    [Fact]
    public void EmitProxyClass_MixedMultiClosureExistentialReturn_MarshalsInOrderAndOwnsResult()
    {
        var output = EmitMixedClosureLoader();

        var methodIdx = output.IndexOf("public ITargetProtocol Load(", StringComparison.Ordinal);
        Assert.True(methodIdx >= 0, "Expected the mixed closure requirement implementation");
        var preMethodText = output.Substring(Math.Max(0, methodIdx - 400), Math.Min(400, methodIdx));
        Assert.True(!preMethodText.Contains("DiagnosticId = \"SB0003\"", StringComparison.Ordinal), preMethodText);
        Assert.Contains("IntPtr arg0Ptr, IntPtr arg1FuncPtr, IntPtr arg1Context, IntPtr arg2FuncPtr, IntPtr arg2Context", output);
        Assert.Contains("var arg0Slice = request.Handle;", output);
        Assert.Contains("NativeMethods.SBW_MixedLoader_method_load_0((IntPtr)containerPtr, (IntPtr)(&arg0Slice), (IntPtr)s_", output);
        Assert.Contains("closureHandle1.MarkOwnershipTransferred();", output);
        Assert.Contains("closureHandle2.MarkOwnershipTransferred();", output);
        Assert.Contains("new global::Swift.Foundation.AnyError(new global::Swift.Runtime.ExistentialContainer1 { Payload0 = *(IntPtr*)arg0 })", output);
        Assert.Contains("public static partial IntPtr SBW_MixedLoader_method_load_0(", output);
        Assert.Contains("EntryPoint = \"SBW_MixedLoader_method_load_0\"", output);
        Assert.Contains("EntryPoint = \"SBW_MixedLoader_free_method_load_0\"", output);
        var lines = output.Split('\n').Select(line => line.Trim()).ToArray();
        var accessorImport = Array.FindIndex(lines,
            line => line.Contains("LibraryImport", StringComparison.Ordinal) &&
                    line.Contains("SBW_MixedLoader_method_load_0", StringComparison.Ordinal));
        var freeImport = Array.FindIndex(lines,
            line => line.Contains("LibraryImport", StringComparison.Ordinal) &&
                    line.Contains("SBW_MixedLoader_free_method_load_0", StringComparison.Ordinal));
        Assert.True(accessorImport > 0 && freeImport > 0, output);
        PInvokeConventionAssert.CConvention(output, "SBW_MixedLoader_method_load_0");
        PInvokeConventionAssert.CConvention(output, "SBW_MixedLoader_free_method_load_0");
        Assert.Contains("Swift.Runtime.InteropServices.SwiftMarshal.CopyWireBufferRetains", output);
        Assert.Contains("new TargetProtocolProxy(container, ownsContainer: true)", output);
        Assert.Contains("NativeMethods.SBW_MixedLoader_free_method_load_0(resultPtr)", output);
        var methodEnd = output.IndexOf("#endregion", methodIdx, StringComparison.Ordinal);
        var methodBody = output.Substring(methodIdx, methodEnd - methodIdx);
        Assert.Contains("finally", methodBody);
        Assert.Contains("closureHandle1.Dispose();", methodBody);
        Assert.Contains("closureHandle2.Dispose();", methodBody);
    }

    /// <summary>
    /// A requirement with closure parameters passes each object argument as the pointer its
    /// wrapper owns, so the wrapper is held until the dispatch call has returned.
    /// </summary>
    [Fact]
    public void EmitProxyClass_ClosureRequirement_HoldsTheObjectArgumentUntilTheCallReturns()
    {
        var output = EmitMixedClosureLoader();

        BorrowedOwnerAssert.HeldAfter(output, "NativeMethods.SBW_MixedLoader_method_load_0(", "request",
            from: "public ITargetProtocol Load(");
    }

    private string EmitMixedClosureLoader()
    {
        RegisterProtocol("TargetProtocol");
        RegisterObjCBridgeableType("Foundation.URLRequest", "Foundation.NSUrlRequest");
        var protocolDecl = CreateSimpleProtocol("MixedLoader");
        var method = CreateMethodDecl("load");
        method.CSSignature[0].SwiftTypeSpec =
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.TargetProtocol") });
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "request", PrivateName = "request",
            SwiftTypeSpec = new NamedTypeSpec("Foundation.URLRequest"),
            IsInOut = false, IsGeneric = false,
            ParentDecl = null, ModuleDecl = null
        });
        method.CSSignature.Add(CreateClosureParameter("onData", new NamedTypeSpec("Swift.Int32")));
        method.CSSignature.Add(CreateClosureParameter("completion",
            new NamedTypeSpec("Swift.Optional",
                new NamedTypeSpec("Swift.Error") { IsAny = true })));
        protocolDecl.Methods.Add(method);

        var classification = new WitnessDispatchEmitter(_typeDatabase, NullLogger.Instance, "TestModule")
            .ClassifyMethodDispatchWithReason(method);
        Assert.True(classification.Kind == MethodDispatchKind.ClosureParameters, classification.Reason);

        var methodKey = ProtocolMethodDisambiguator.EffectiveRawKey(method, protocolDecl, _typeDatabase);
        var stringWriter = new StringWriter();
        var writer = new CSharpWriter(stringWriter);
        _emitter.EmitProxyClass(
            writer, protocolDecl,
            skippedMethodKeys: new HashSet<string> { methodKey },
            closureSkippedMethodKeys: new HashSet<string> { methodKey });
        return stringWriter.ToString();
    }

    [Fact]
    public void EmitProxyClass_SkippedSingleClosureMethod_RemainsSB0003()
    {
        var protocolDecl = CreateSimpleProtocol("SingleClosureLoader");
        var method = CreateMethodDecl("load");
        method.CSSignature.Add(CreateClosureParameter("completion", new NamedTypeSpec("Swift.Int32")));
        protocolDecl.Methods.Add(method);

        var methodKey = ProtocolMethodDisambiguator.EffectiveRawKey(method, protocolDecl, _typeDatabase);
        var stringWriter = new StringWriter();
        var writer = new CSharpWriter(stringWriter);
        _emitter.EmitProxyClass(
            writer, protocolDecl,
            skippedMethodKeys: new HashSet<string> { methodKey },
            closureSkippedMethodKeys: new HashSet<string> { methodKey });
        var output = stringWriter.ToString();

        Assert.Contains("DiagnosticId = \"SB0003\"", output);
        Assert.DoesNotContain("#region Witness Closure Callbacks", output);
    }

    [Fact]
    public void EmitProxyClass_DispatchablePropertyGetter_NoSB0003()
    {
        RegisterSwiftInt32();
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "count", hasGetter: true, hasSetter: false, new NamedTypeSpec("Swift.Int32"));
        var output = EmitProxyClass(protocolDecl);

        // Property with dispatchable getter should NOT have SB0003
        var propIdx = output.IndexOf("public int Count", StringComparison.Ordinal);
        Assert.True(propIdx >= 0, "Expected to find 'public int Count' in output");
        var preText = output.Substring(Math.Max(0, propIdx - 300), Math.Min(300, propIdx));
        Assert.DoesNotContain("SB0003", preText);
    }

    [Fact]
    public void EmitProxyClass_Subscript_AlwaysEmitsSB0003()
    {
        // Subscripts are always non-dispatchable → SB0003
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        protocolDecl.Subscripts.Add(new SubscriptDecl
        {
            Name = "subscript",
            MangledName = "$sTestProtocol_subscript",
            ReturnTypeSpec = new NamedTypeSpec("Swift.Int"),
            IndexParameters = new List<ArgumentDecl>
            {
                new()
                {
                    Name = "index",
                    PrivateName = "index",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            IsStatic = false,
            ParentDecl = null,
            ModuleDecl = null,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl
                {
                    Method = new MethodDecl
                    {
                        Name = "subscript_get",
                        MangledName = "$ssubscriptg",
                        MethodType = MethodType.Instance,
                        IsConstructor = false,
                        CSSignature = new List<ArgumentDecl>(),
                        GenericParameters = new List<GenericArgumentDecl>(),
                        ParentDecl = null,
                        ModuleDecl = null,
                        Throws = false,
                        IsAsync = false,
                        IsSynthesizedAccessor = true
                    }
                }
            }
        });
        var output = EmitProxyClass(protocolDecl);

        // Subscripts always get SB0003
        var subscriptIdx = output.IndexOf("public Swift.AnyType this[", StringComparison.Ordinal);
        Assert.True(subscriptIdx >= 0, "Expected subscript indexer in output");
        var preText = output.Substring(Math.Max(0, subscriptIdx - 300), Math.Min(300, subscriptIdx));
        Assert.Contains("SB0003", preText);
    }

    #endregion

    #region Receiver ABI Type Marshalling

    [Fact]
    public void EmitProxyClass_SetterReceiver_String_UsesRuntimeMarshal()
    {
        // String property setter: local MarshalFromSwift<SwiftString> uses Unsafe.Read which can't
        // construct a managed SwiftString from raw Swift memory. Must use runtime's SwiftMarshal.
        RegisterSwiftString();
        var typeSpec = new NamedTypeSpec("Swift.String");
        var protocolDecl = CreateProtocolWithProperty("StringPropProto", "label", hasGetter: false, hasSetter: true, typeSpec);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_label_set", output);
        // Must use runtime SwiftMarshal for String (not local helper which uses Unsafe.Read)
        Assert.Contains("global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwiftObject<Swift.SwiftString>", output);
        Assert.DoesNotContain("MarshalFromSwift<string>", output);
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_StringParam_UsesRuntimeMarshal()
    {
        // String method params: local MarshalFromSwift<SwiftString> uses Unsafe.Read which can't
        // construct a managed SwiftString from raw Swift memory. Must use runtime's SwiftMarshal.
        RegisterSwiftString();
        var protocol = CreateSimpleProtocol("MethodStringProto");
        var method = CreateMethodDecl("greet");
        // Add a String parameter (CSSignature[0] is return, [1+] are params)
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "name",
            PrivateName = "name",
            SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
            IsGeneric = false,
            IsInOut = false,
            ParentDecl = null,
            ModuleDecl = null
        });
        protocol.Methods.Add(method);
        var output = EmitProxyClass(protocol);

        Assert.Contains("Receive_greet_0", output);
        // Must use runtime SwiftMarshal for String (not local helper which uses Unsafe.Read)
        Assert.Contains("global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwiftObject<Swift.SwiftString>", output);
        Assert.Contains(".ToString()", output);
        Assert.DoesNotContain("MarshalFromSwift<string>", output);
    }

    [Fact]
    public void EmitProxyClass_SetterReceiver_Int_StillUsesCorrectType()
    {
        // Primitives should be unaffected by the P0 fix — Int has no idiomatic conversion.
        RegisterSwiftInt32();
        var typeSpec = new NamedTypeSpec("Swift.Int32");
        var protocolDecl = CreateProtocolWithProperty("IntPropProto", "count", hasGetter: false, hasSetter: true, typeSpec);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_count_set", output);
        Assert.Contains("MarshalFromSwift<int>", output);
    }

    #endregion

    #region F1: nint→int Property Narrowing in Proxy

    [Fact]
    public void EmitProxyClass_NintProperty_InterfaceUsesInt()
    {
        // F1: Protocol interface property with Swift.Int type → narrowed to int
        RegisterSwiftInt();
        var protocolDecl = CreateProtocolWithProperty("CountableProto", "count", hasGetter: true, hasSetter: false, new NamedTypeSpec("Swift.Int"));
        var output = EmitProxyClass(protocolDecl);

        // The proxy's property should be int (not nint)
        Assert.Contains("public int Count", output);
    }

    [Fact]
    public void EmitProxyClass_NuintProperty_InterfaceUsesUint()
    {
        // F1: Protocol interface property with Swift.UInt type → narrowed to uint
        RegisterSwiftUInt();
        var protocolDecl = CreateProtocolWithProperty("SizeProto", "size", hasGetter: true, hasSetter: false, new NamedTypeSpec("Swift.UInt"));
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("public uint Size", output);
    }

    [Fact]
    public void EmitProxyClass_NintGetterReceiver_WidensToNint()
    {
        // F1: Getter receiver must widen int result → (nint)result for 8-byte ABI
        RegisterSwiftInt();
        var protocolDecl = CreateProtocolWithProperty("IndexProto", "index", hasGetter: true, hasSetter: false, new NamedTypeSpec("Swift.Int"));
        var output = EmitProxyClass(protocolDecl);

        // Receiver should have (nint)result widening cast
        var receiverSection = output.Substring(output.IndexOf("Receive_index_get"));
        Assert.Contains("(nint)result", receiverSection);
        Assert.Contains("MarshalToSwiftBuffer", receiverSection);
    }

    [Fact]
    public void EmitProxyClass_NintSetterReceiver_NarrowsToInt()
    {
        // F1: Setter receiver must narrow nint ABI value → (int)value for property assignment
        RegisterSwiftInt();
        var protocolDecl = CreateProtocolWithProperty("MutableIndexProto", "index", hasGetter: true, hasSetter: true, new NamedTypeSpec("Swift.Int"));
        var output = EmitProxyClass(protocolDecl);

        // Setter receiver should have (int) narrowing cast
        var setterSection = output.Substring(output.IndexOf("Receive_index_set"));
        Assert.Contains("(int)", setterSection);
    }

    [Fact]
    public void EmitProxyClass_NuintGetterReceiver_WidensToNuint()
    {
        // F1: Getter receiver for Swift.UInt → (nuint)result for ABI
        RegisterSwiftUInt();
        var protocolDecl = CreateProtocolWithProperty("UnsignedProto", "offset", hasGetter: true, hasSetter: false, new NamedTypeSpec("Swift.UInt"));
        var output = EmitProxyClass(protocolDecl);

        var receiverSection = output.Substring(output.IndexOf("Receive_offset_get"));
        Assert.Contains("(nuint)result", receiverSection);
    }

    [Fact]
    public void EmitProxyClass_NintDispatch_CastsFromNint()
    {
        // F1: InterfaceImpl dispatch narrows the pointer-width ABI value to the interface's int.
        RegisterSwiftInt();
        var protocolDecl = CreateProtocolWithProperty("DispatchProto", "position", hasGetter: true, hasSetter: false, new NamedTypeSpec("Swift.Int"));
        var output = EmitProxyClass(protocolDecl);

        // The narrowing reports a value it cannot represent rather than wrapping it, exactly as a
        // concrete type's own narrowed property does — the proxy is reading the same Swift Int.
        Assert.Contains("NativeIntegerNarrowing.ToInt32(MarshalFromSwift<nint>(resultPtr)", output);
        Assert.Contains("\"Position\"", output);
        Assert.DoesNotContain("(int)MarshalFromSwift<nint>", output);
    }

    [Fact]
    public void EmitProxyClass_OptionalNintProperty_NarrowsToNullableInt()
    {
        // F1: Optional<Swift.Int> property → int? with ABI casts
        RegisterSwiftInt();
        var optNint = new NamedTypeSpec("Swift.Optional");
        optNint.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var protocolDecl = CreateProtocolWithProperty("OptionalCountProto", "count", hasGetter: true, hasSetter: false, optNint);
        var output = EmitProxyClass(protocolDecl);

        // Property type should be int? (not nint?)
        Assert.Contains("int? Count", output);
    }

    #endregion

    #region Generic Type Preservation in Closure Params

    [Fact]
    public void EmitProxyClass_ClosureParam_OptionalDictionary_PreservesGenericArgs()
    {
        // Bug fix: Optional<Dictionary<AnyHashable, Any>> in closure params must emit
        // SwiftDictionary<AnyType, AnyType>? (with generic args), not bare SwiftDictionary?
        // which causes CS0305. The fix passes a typeTranslator to GetIdiomaticCSharpType
        // so GetElementType can recursively resolve generic type arguments.
        RegisterSwiftOptional();
        RegisterSwiftDictionary();

        var protocolDecl = CreateSimpleProtocol("CompletionProtocol");

        // Method with closure param: (Optional<Dictionary<AnyHashable, Any>>, Optional<Error>) -> Void
        var closureParams = new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.Dictionary",
                new NamedTypeSpec("Swift.AnyHashable"),
                new NamedTypeSpec("Swift.Int"))),
            new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.Bool"))
        });
        var closureType = new ClosureTypeSpec(closureParams, TupleTypeSpec.Empty);

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "fetchData",
            MangledName = "$sfetchData",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                },
                new()
                {
                    Name = "completion", PrivateName = "completion",
                    SwiftTypeSpec = closureType,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // The Dictionary in the closure param must have generic type arguments (not bare SwiftDictionary).
        // With factory-based projection, the raw ABI type is used when the factory can't fully resolve
        // the closure (e.g., AnyHashable not in TypeDatabase). The key requirement is generic args present.
        Assert.Contains("SwiftDictionary<", output);
        // Must NOT emit bare type without generic args
        Assert.DoesNotContain("SwiftDictionary?", output.Replace("SwiftDictionary<", ""));
    }

    #endregion

    #region Existential Parameter Receiver Tests

    [Fact]
    public void EmitProxyClass_ExistentialParameterReceiverConnectsVtableAndManagedImpl()
    {
        // Protocol methods with existential parameters should emit receivers
        // (not NotSupportedException stubs). The receiver unmarshals ExistentialContainer1
        // and wraps it in a proxy before dispatching to _csharpImpl.
        RegisterProtocol("SourceProtocol");
        var protocolDecl = CreateSimpleProtocol("DelegateProtocol");
        var existentialType = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.SourceProtocol") });

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "handle",
            MangledName = "$shandle",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                },
                new()
                {
                    Name = "source", PrivateName = "source",
                    SwiftTypeSpec = existentialType,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Receiver should be emitted (not skipped)

        Assert.Contains("Receive_handle_0", output);
        Assert.Contains("Swift.Runtime.ExistentialContainer1", output);
        // Should create a proxy from the existential container
        Assert.Contains("SourceProtocolProxy(", output);
        // Should NOT emit NotSupportedException for this method
        Assert.DoesNotContain("Existential parameters cannot be marshalled", output);

        Assert.Contains("&Receive_handle_0", output);

        Assert.Contains("_csharpImpl", output);
        // The Handle method should contain a dispatch call (not NotSupportedException)
        var methodIdx = output.IndexOf("public void Handle(");
        Assert.True(methodIdx >= 0, "Expected to find 'public void Handle(' in output");
        var methodSection = output.Substring(methodIdx, Math.Min(500, output.Length - methodIdx));
        Assert.Contains("_csharpImpl", methodSection);
        // Should NOT have "Cannot call method 'Handle'" (non-dispatchable fallback is OK, but existential shouldn't block)
    }

    [Fact]
    public void EmitProxyClass_ClosureAndExistentialParams_ClosureSkippedNotExistential()
    {
        // When a method has BOTH a closure param AND an existential param,
        // the closure param causes the method to be skipped (NotSupportedException).
        // The existential param alone would be fine, but closure takes priority.
        RegisterProtocol("SourceProtocol");
        var protocolDecl = CreateSimpleProtocol("MixedProtocol");

        var closureType = new ClosureTypeSpec
        {
            Arguments = TupleTypeSpec.Empty,
            ReturnType = TupleTypeSpec.Empty,
        };
        var existentialType = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.SourceProtocol") });

        // Method with both closure AND existential params → should be skipped
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "update",
            MangledName = "$supdate_closure_existential",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                },
                new()
                {
                    Name = "source", PrivateName = "source",
                    SwiftTypeSpec = existentialType,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                },
                new()
                {
                    Name = "handler", PrivateName = "handler",
                    SwiftTypeSpec = closureType,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var methodKey = ProtocolSignatureHelper.GetMethodSignatureKey(protocolDecl.Methods[0], _typeDatabase, protocolDecl);
        var stringWriter = new StringWriter();
        var writer = new CSharpWriter(stringWriter);
        _emitter.EmitProxyClass(writer, protocolDecl,
            skippedMethodKeys: new HashSet<string> { methodKey },
            closureSkippedMethodKeys: new HashSet<string> { methodKey });
        var output = stringWriter.ToString();

        // Closure + existential method should have NotSupportedException stub on the C# side
        // (the consumer-facing `public void Update(...)` interface impl).
        Assert.Contains("closure parameters cannot be marshalled", output);

        // Vtable-slot-collision fix: closure-skipped methods must NOT emit a vtable slot
        // (no Swift-struct field, no local-vtable field, no static-ctor assignment).
        // Swift's EveryProtocolEmitter omits the slot entirely (fatalError stub bypasses
        // the vtable), so any C# slot would shift every subsequent slot one pointer past
        // the address Swift reads — dispatch on the next method would land on the wrong
        // function pointer.
        Assert.DoesNotContain("Receive_update_0(", output);
        Assert.DoesNotContain("Func_update_0", output);
        Assert.DoesNotContain("func_update_0", output);
    }

    [Fact]
    public void EmitProxyClass_MultipleExistentialParams_EmitsReceiverWithProxies()
    {
        // Method with two existential params — both should get proxy wrapping
        RegisterProtocol("SourceProtocol");
        RegisterProtocol("TargetProtocol");
        var protocolDecl = CreateSimpleProtocol("BridgeProtocol");
        var existentialType1 = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.SourceProtocol") });
        var existentialType2 = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.TargetProtocol") });

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "bridge",
            MangledName = "$sbridge",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                },
                new()
                {
                    Name = "from", PrivateName = "from",
                    SwiftTypeSpec = existentialType1,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                },
                new()
                {
                    Name = "to", PrivateName = "to",
                    SwiftTypeSpec = existentialType2,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Receiver emitted with both params
        Assert.Contains("Receive_bridge_0", output);
        // Both existential params should be unmarshalled as ExistentialContainer1
        Assert.Contains("MarshalFromSwift<Swift.Runtime.ExistentialContainer1>", output);
        // Both should get proxy wrapping
        Assert.Contains("SourceProtocolProxy(", output);
        Assert.Contains("TargetProtocolProxy(", output);
    }

    [Fact]
    public void EmitProxyClass_OptionalExistentialParam_EmitsReceiver()
    {
        // Optional<any Protocol> param should also emit receiver
        RegisterProtocol("SourceProtocol");
        var protocolDecl = CreateSimpleProtocol("OptDelegateProtocol");
        var existentialType = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.SourceProtocol") });
        var optionalExistential = new NamedTypeSpec("Swift.Optional");
        optionalExistential.GenericParameters.Add(existentialType);

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "handleOptional",
            MangledName = "$shandleOptional",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                },
                new()
                {
                    Name = "source", PrivateName = "source",
                    SwiftTypeSpec = optionalExistential,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Receiver should be emitted
        Assert.Contains("Receive_handleOptional_0", output);
        // Should contain SwiftOptional unmarshalling for the optional existential
        Assert.Contains("SwiftOptional", output);
    }

    private void RegisterSwiftOptional()
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("Swift.Optional"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftOptional"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            })
        });
    }

    /// <summary>
    /// Registers a protocol type in the test TypeDatabase so that ExistentialHandler
    /// resolves it to IProtocol (not "object" fallback).
    /// </summary>
    private void RegisterProtocol(string name)
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", $"I{name}"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol
            })
        });
    }

    /// <summary>
    /// Registers a protocol that lives in a DIFFERENT module than the emitting one
    /// (the proxy emitter is constructed for "TestModule"). Used to exercise
    /// cross-module existential qualification: the protocol's C# namespace is the
    /// dependency module, so a proxy/signature in TestModule must namespace-qualify
    /// references to it.
    /// </summary>
    // Registers a Self/associated-type protocol record: Kind=Protocol (so a constrained
    // `any P<Int>` resolves the closed-form `IP<nint>` surface instead of collapsing to `object`),
    // but ProtocolProxyEmitter.EmitProxyClass early-returns for such a protocol — no `{P}Proxy`
    // class ever exists to reference.
    private void RegisterSelfATProtocol(string module, string name, TypeRecordFlags selfOrAssociatedFlag)
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName($"{module}.{name}"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(module, $"I{name}"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{module}.{name}"),
                MetadataAccessor = "",
                Flags = selfOrAssociatedFlag,
                Kind = TypeRecordKind.Protocol
            })
        });
    }

    // Swift.Int with a resolvable CSharpTypeName, so a constrained existential's generic argument
    // lowers to a closed-form C# type (TryResolveExistentialGenericArgs requires a TypeRecord).
    private void RegisterSwiftIntType()
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("Swift.Int"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            })
        });
    }

    private void RegisterCrossModuleProtocol(string module, string name)
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName($"{module}.{name}"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(module, $"I{name}"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{module}.{name}"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol
            })
        });
    }

    private void RegisterSwiftDictionary()
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("Swift.Dictionary"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftDictionary"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Dictionary"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Struct
            })
        });
    }

    /// <summary>
    /// Registers an ObjC bridged type (e.g., NSUrlSession) in the TypeDatabase
    /// so TypeProjectionFactory creates ObjCBridgedProjection for it.
    /// </summary>
    private void RegisterObjCBridgedType(string swiftName, string csharpName)
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName(swiftName), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(csharpName.Substring(0, csharpName.LastIndexOf('.')), csharpName.Substring(csharpName.LastIndexOf('.') + 1)),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(swiftName),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.ObjCBridged,
                Kind = TypeRecordKind.Class
            })
        });
    }

    /// <summary>
    /// Registers a native-remapped type (e.g., URL → NSUrl) in the TypeDatabase
    /// so TypeProjectionFactory creates NativeRemappedProjection for it.
    /// </summary>
    private void RegisterNativeRemappedType(string swiftName, string csharpName, string nativeName, bool isFrozen = false)
    {
        var flags = TypeRecordFlags.None;
        if (isFrozen)
            flags |= TypeRecordFlags.Frozen;
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName(swiftName), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(csharpName.Substring(0, csharpName.LastIndexOf('.')), csharpName.Substring(csharpName.LastIndexOf('.') + 1)),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(swiftName),
                NativeTypeName = CSharpTypeName.FromNamespaceAndName(nativeName.Substring(0, nativeName.LastIndexOf('.')), nativeName.Substring(nativeName.LastIndexOf('.') + 1)),
                MetadataAccessor = "",
                Flags = flags,
                Kind = TypeRecordKind.Struct
            })
        });
    }

    /// <summary>
    /// Registers an ObjC-bridgeable type (e.g., Foundation.URL → Foundation.NSUrl) in the TypeDatabase
    /// so TypeProjectionFactory creates ObjCBridgeableProjection for it.
    /// </summary>
    private void RegisterObjCBridgeableType(string swiftName, string nativeName)
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName(swiftName), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(nativeName.Substring(0, nativeName.LastIndexOf('.')), nativeName.Substring(nativeName.LastIndexOf('.') + 1)),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(swiftName),
                NativeTypeName = CSharpTypeName.FromNamespaceAndName(nativeName.Substring(0, nativeName.LastIndexOf('.')), nativeName.Substring(nativeName.LastIndexOf('.') + 1)),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.RequiresMemoryManagement | TypeRecordFlags.ObjCBridgeable,
                Kind = TypeRecordKind.Struct
            })
        });
    }

    #endregion

    #region Protocol AnyType Resolution in Receiver ABI Types

    [Fact]
    public void EmitProxyClass_MethodReceiver_ArrayOfExistential_UsesExistentialContainerNotAnyType()
    {
        // Root cause fix: Array<any Protocol> in receiver param must use
        // MarshalFromSwiftObject<SwiftArray<Swift.Runtime.ExistentialContainer1>> not SwiftArray<AnyType>.
        // Before fix, GetCSharpTypeName(forAbiMarshalling:true) skipped TypeProjectionFactory and
        // fell through to BoundGenericsHandler which unconditionally converts existentials to AnyType.
        var protocol = CreateSimpleProtocol("DataProtocol");
        var method = CreateMethodDecl("process");
        var arrayOfExistential = new NamedTypeSpec("Swift.Array");
        arrayOfExistential.GenericParameters.Add(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Selectable") }));
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "items",
            PrivateName = "items",
            SwiftTypeSpec = arrayOfExistential,
            IsGeneric = false, IsInOut = false,
            ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);
        var output = EmitProxyClass(protocol);

        Assert.Contains("Receive_process_0", output);
        // Behavior, not helper name: the ABI marshal type must be the existential CONTAINER
        // (SwiftArray<ExistentialContainer1>), never SwiftArray<AnyType>. The marshalling helper
        // is MarshalFromSwiftObject (reference-type wrapper → NewFromPayload); asserting the
        // container type stays correct across that helper split.
        Assert.Contains("SwiftArray<Swift.Runtime.ExistentialContainer1>", output);
        Assert.DoesNotContain("SwiftArray<Swift.AnyType>", output);
        Assert.DoesNotContain("SwiftArray<AnyType>", output);
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_DictionaryWithExistentialValue_UsesExistentialContainer()
    {
        // Dictionary<String, any Protocol> in receiver param must use
        // MarshalFromSwiftObject<SwiftDictionary<SwiftString, Swift.Runtime.ExistentialContainer1>> not AnyType.
        RegisterSwiftString();
        var protocol = CreateSimpleProtocol("MapProtocol");
        var method = CreateMethodDecl("update");
        var dictOfExistential = new NamedTypeSpec("Swift.Dictionary");
        dictOfExistential.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        dictOfExistential.GenericParameters.Add(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Mappable") }));
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "map",
            PrivateName = "map",
            SwiftTypeSpec = dictOfExistential,
            IsGeneric = false, IsInOut = false,
            ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);
        var output = EmitProxyClass(protocol);

        Assert.Contains("Receive_update_0", output);
        // Behavior, not helper name: ABI marshal type is the existential CONTAINER value
        // (SwiftDictionary<SwiftString, ExistentialContainer1>), never AnyType. Emitted via
        // MarshalFromSwiftObject (reference-type wrapper).
        Assert.Contains("SwiftDictionary<SwiftString, Swift.Runtime.ExistentialContainer1>", output);
        Assert.DoesNotContain("AnyType", output.Substring(output.IndexOf("Receive_update_0")));
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_BareExistential_UsesExistentialContainer()
    {
        // Bare existential (any Protocol) in receiver param must use
        // MarshalFromSwift<Swift.Runtime.ExistentialContainer1> not MarshalFromSwift<AnyType>.
        var protocol = CreateSimpleProtocol("HandlerProtocol");
        var method = CreateMethodDecl("handle");
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "item",
            PrivateName = "item",
            SwiftTypeSpec = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Processable") }),
            IsGeneric = false, IsInOut = false,
            ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);
        var output = EmitProxyClass(protocol);

        Assert.Contains("Receive_handle_0", output);
        Assert.Contains("MarshalFromSwift<Swift.Runtime.ExistentialContainer1>", output);
        Assert.DoesNotContain("MarshalFromSwift<Swift.AnyType>", output);
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_OptionalExistential_UsesSwiftOptionalExistentialContainer()
    {
        // Optional<any Protocol> in receiver param must read the slot as
        // SwiftOptional<Swift.Runtime.ExistentialContainer1>, not SwiftOptional<AnyType>.
        // An Optional carrier is a managed wrapper, so the slot is copied out rather than read bitwise.
        var protocol = CreateSimpleProtocol("OptionalExistProto");
        var method = CreateMethodDecl("check");
        var optionalExistential = new NamedTypeSpec("Swift.Optional");
        optionalExistential.GenericParameters.Add(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Checkable") }));
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "item",
            PrivateName = "item",
            SwiftTypeSpec = optionalExistential,
            IsGeneric = false, IsInOut = false,
            ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);
        var output = EmitProxyClass(protocol);

        Assert.Contains("Receive_check_0", output);
        Assert.Contains("MarshalCopiedValueFromSlot<SwiftOptional<Swift.Runtime.ExistentialContainer1>>", output);
        Assert.DoesNotContain("SwiftOptional<Swift.AnyType>", output);
        Assert.DoesNotContain("SwiftOptional<AnyType>", output);
    }

    [Fact]
    public void EmitProxyClass_PropertySetter_ArrayOfExistential_UsesExistentialContainer()
    {
        // Property setter with Array<any Protocol> must use correct ABI type for MarshalFromSwift.
        var arrayOfExistential = new NamedTypeSpec("Swift.Array");
        arrayOfExistential.GenericParameters.Add(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Renderable") }));
        var protocolDecl = CreateProtocolWithProperty("RenderProto", "layers",
            hasGetter: false, hasSetter: true, arrayOfExistential);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_layers_set", output);
        // Behavior, not helper name: the ABI marshal type must be the existential CONTAINER
        // (SwiftArray<ExistentialContainer1>), never SwiftArray<AnyType>. The marshalling helper
        // is MarshalFromSwiftObject (reference-type wrapper → NewFromPayload); asserting the
        // container type stays correct across that helper split.
        Assert.Contains("SwiftArray<Swift.Runtime.ExistentialContainer1>", output);
        Assert.DoesNotContain("SwiftArray<AnyType>", output);
    }

    [Fact]
    public void EmitProxyClass_PropertyGetter_ArrayOfExistential_EmitsConversion()
    {
        // Property getter with Array<any Protocol> must convert elements via existential extraction.
        // Without protocol registered in TypeDatabase, ExistentialProjection falls back to "object".
        var arrayOfExistential = new NamedTypeSpec("Swift.Array");
        arrayOfExistential.GenericParameters.Add(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Renderable") }));
        var protocolDecl = CreateProtocolWithProperty("RenderProto", "layers",
            hasGetter: true, hasSetter: false, arrayOfExistential);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_layers_get", output);
        // Should convert elements via existential extraction
        Assert.Contains("SwiftArray<Swift.Runtime.ExistentialContainer1>.FromEnumerable", output);
        Assert.Contains("ISwiftExistentialConvertible", output);
    }

    [Fact]
    public void EmitProxyClass_SubscriptGetter_ExistentialParam_UsesExistentialContainer()
    {
        // Subscript index parameters with existential types must use ABI container type.
        var protocol = CreateSimpleProtocol("SubscriptProto");
        var subscript = new SubscriptDecl
        {
            Name = "subscript",
            MangledName = "$sSubscriptProto9subscriptP",
            ReturnTypeSpec = new NamedTypeSpec("Swift.Int"),
            IndexParameters = new List<ArgumentDecl>
            {
                new()
                {
                    Name = "key",
                    PrivateName = "key",
                    SwiftTypeSpec = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Indexable") }),
                    IsGeneric = false, IsInOut = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("subscript_get") }
            },
            IsStatic = false,
            ParentDecl = null,
            ModuleDecl = null
        };
        protocol.Subscripts.Add(subscript);
        var output = EmitProxyClass(protocol);

        Assert.Contains("Receive_subscript_0_get", output);
        Assert.Contains("MarshalFromSwift<Swift.Runtime.ExistentialContainer1>", output);
        Assert.DoesNotContain("MarshalFromSwift<Swift.AnyType>", output);
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_MultiProtocolComposition_UsesExistentialContainer2()
    {
        // Two-protocol composition (any P1 & P2) uses ExistentialContainer2.
        var protocol = CreateSimpleProtocol("CompositionProto");
        var method = CreateMethodDecl("compose");
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "item",
            PrivateName = "item",
            SwiftTypeSpec = new ProtocolListTypeSpec(new[]
            {
                new NamedTypeSpec("TestModule.Encodable"),
                new NamedTypeSpec("TestModule.Decodable")
            }),
            IsGeneric = false, IsInOut = false,
            ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);
        var output = EmitProxyClass(protocol);

        Assert.Contains("Receive_compose_0", output);
        Assert.Contains("MarshalFromSwift<Swift.Runtime.ExistentialContainer2>", output);
        Assert.DoesNotContain("AnyType", output.Substring(output.IndexOf("Receive_compose_0")));
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_ArrayOfExistential_SetterConversionCorrect()
    {
        // Array<any Protocol> in receiver: conversion side should produce
        // .AsProjected<IRenderable>(c => new RenderableProxy(c)) when protocol is registered.
        RegisterProtocol("Renderable");
        var protocol = CreateSimpleProtocol("ConversionProto");
        var method = CreateMethodDecl("render");
        var arrayOfExistential = new NamedTypeSpec("Swift.Array");
        arrayOfExistential.GenericParameters.Add(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Renderable") }));
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "items",
            PrivateName = "items",
            SwiftTypeSpec = arrayOfExistential,
            IsGeneric = false, IsInOut = false,
            ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);
        var output = EmitProxyClass(protocol);

        // Conversion side should use the proxy pattern
        Assert.Contains("AsProjected<IRenderable>", output);
        Assert.Contains("new RenderableProxy(", output);
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_StringParam_UsesRuntimeMarshalAfterExistentialFix()
    {
        // Regression: ensure String params use runtime SwiftMarshal, not broken by existential fix.
        RegisterSwiftString();
        var protocol = CreateSimpleProtocol("StringCheckProto");
        var method = CreateMethodDecl("greet");
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "name",
            PrivateName = "name",
            SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
            IsGeneric = false, IsInOut = false,
            ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);
        var output = EmitProxyClass(protocol);

        Assert.Contains("global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwiftObject<Swift.SwiftString>", output);
        Assert.DoesNotContain("MarshalFromSwift<string>", output);
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_BlittableParam_AbiTypeUnchangedByFix()
    {
        // Regression: blittable Int32 should still use System.Int32/int.
        RegisterSwiftInt32();
        var protocol = CreateSimpleProtocol("IntCheckProto");
        var method = CreateMethodDecl("count");
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "n",
            PrivateName = "n",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
            IsGeneric = false, IsInOut = false,
            ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);
        var output = EmitProxyClass(protocol);

        Assert.Contains("MarshalFromSwift<int>", output);
    }

    [Fact]
    public void EmitProxyClass_PropertySetter_OptionalExistential_UsesCorrectAbiType()
    {
        // Optional<any Protocol> property setter ABI type should be
        // SwiftOptional<Swift.Runtime.ExistentialContainer1>, not SwiftOptional<AnyType>.
        // Previously handled by OverrideOptionalExistentialAbiType; now handled by factory path.
        // An Optional carrier is a managed wrapper, so the slot is copied out rather than read bitwise.
        var optionalExistential = new NamedTypeSpec("Swift.Optional");
        optionalExistential.GenericParameters.Add(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Configurable") }));
        var protocolDecl = CreateProtocolWithProperty("ConfigProto", "delegate",
            hasGetter: false, hasSetter: true, optionalExistential);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_delegate_set", output);
        Assert.Contains("MarshalCopiedValueFromSlot<SwiftOptional<Swift.Runtime.ExistentialContainer1>>", output);
        Assert.DoesNotContain("SwiftOptional<AnyType>", output);
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_DictWithExistentialKey_UsesExistentialContainer()
    {
        // Dictionary<any Protocol, String> — existential as dictionary key.
        RegisterSwiftString();
        var protocol = CreateSimpleProtocol("DictKeyProto");
        var method = CreateMethodDecl("lookup");
        var dictSpec = new NamedTypeSpec("Swift.Dictionary");
        dictSpec.GenericParameters.Add(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Hashable") }));
        dictSpec.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "map",
            PrivateName = "map",
            SwiftTypeSpec = dictSpec,
            IsGeneric = false, IsInOut = false,
            ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);
        var output = EmitProxyClass(protocol);

        Assert.Contains("Receive_lookup_0", output);
        // Behavior, not helper name: existential as dictionary KEY → ABI marshal type is
        // SwiftDictionary<ExistentialContainer1, SwiftString>, never AnyType. Via MarshalFromSwiftObject.
        Assert.Contains("SwiftDictionary<Swift.Runtime.ExistentialContainer1, SwiftString>", output);
        Assert.DoesNotContain("AnyType", output.Substring(output.IndexOf("Receive_lookup_0")));
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_ObjCBridgedParam_UsesIntPtrAndGetNSObject()
    {
        // ObjC bridged types in protocol proxy receivers must use IntPtr for MarshalFromSwift
        // (ObjC objects are pointer-based at ABI level) and GetNSObject for the conversion.
        // Using MarshalFromSwiftType = _csharpTypeName would produce MarshalFromSwift<NSUrlSession>
        // which crashes at runtime (ObjC classes don't have Swift metadata).
        RegisterObjCBridgedType("Foundation.NSURLSession", "Foundation.NSUrlSession");
        var protocol = CreateSimpleProtocol("SessionDelegate");
        var method = CreateMethodDecl("didReceive");
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "session",
            PrivateName = "session",
            SwiftTypeSpec = new NamedTypeSpec("Foundation.NSURLSession"),
            IsGeneric = false, IsInOut = false,
            ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);
        var output = EmitProxyClass(protocol);

        Assert.Contains("Receive_didReceive_0", output);
        // Must use IntPtr for MarshalFromSwift (not the ObjC class name)
        Assert.Contains("MarshalFromSwift<IntPtr>", output);
        // Must apply GetNSObject conversion to wrap the IntPtr
        Assert.Contains("GetNSObject<Foundation.NSUrlSession>", output);
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_ClassParam_UsesCopyOutNotUnsafeRead()
    {
        // Regression for justinwojo/swift-dotnet-bindings#40: when Swift calls back into a
        // C# impl with a Swift-class parameter, the receiver must reconstruct it via the
        // runtime copy-out (deref the borrowed slot + ObjC-aware retain + NewFromPayload),
        // NOT the per-proxy local Unsafe.Read<T> helper. Unsafe.Read<T> reinterprets the
        // Swift heap-object pointer as a managed reference → SIGSEGV on first use.
        RegisterClass("MyPayload");
        var protocol = CreateSimpleProtocol("ClassParamProto");
        var method = CreateMethodDecl("didReceive");
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "payload", PrivateName = "payload",
            SwiftTypeSpec = new NamedTypeSpec("TestModule.MyPayload"),
            IsGeneric = false, IsInOut = false, ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);

        var output = EmitProxyClass(protocol);
        var body = ExtractMethodBody(output, "private static void Receive_didReceive_0(");

        // The broken naive read must be gone…
        Assert.DoesNotContain("MarshalFromSwift<TestModule.MyPayload>(rawArg0)", body);
        // …replaced by the runtime copy-out from the borrowed slot.
        Assert.Contains("MarshalBorrowedClassFromSlot<TestModule.MyPayload>(rawArg0)", body);
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_ObjCRootedClassParam_UsesCopyOut()
    {
        // An @objc:NSObject class param. Same copy-out routing; the runtime helper's
        // swift_unknownObjectRetain handles the ObjC-vs-native retain dispatch
        // (native swift_retain is a no-op / over-release on an NSObject subclass).
        RegisterObjCRootedClass("AdNetworkError");
        var protocol = CreateSimpleProtocol("ObjCClassParamProto");
        var method = CreateMethodDecl("onError");
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "error", PrivateName = "error",
            SwiftTypeSpec = new NamedTypeSpec("TestModule.AdNetworkError"),
            IsGeneric = false, IsInOut = false, ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);

        var output = EmitProxyClass(protocol);
        var body = ExtractMethodBody(output, "private static void Receive_onError_0(");

        Assert.DoesNotContain("MarshalFromSwift<TestModule.AdNetworkError>(rawArg0)", body);
        Assert.Contains("MarshalBorrowedClassFromSlot<TestModule.AdNetworkError>(rawArg0)", body);
    }

    [Theory]
    [InlineData("Foundation.NSObject", "NSObject", "global::Foundation.NSObject")]
    [InlineData("Foundation.NSXPCConnection", "NSXpcConnection", "global::Foundation.NSXpcConnection")]
    public void EmitProxyClass_MethodReceiver_FoundationClassParam_BridgesTheObject(string swiftType, string surfaceName, string csType)
    {
        // A Foundation class has no type-database record of its own; only the resolver's ObjC
        // bridging reaches it, so the projection factory returns nothing for it. Its slot holds the
        // borrowed object pointer, which must be bridged, not Unsafe.Read as a managed reference.
        var entry = new AppleTypeSurfaceEntry(surfaceName, "Foundation", AppleTypeSurfaceKind.Class, null, false);
        using var surface = AppleTypeSurfaceIndex.OverrideDefaultForTest(new AppleTypeSurfaceIndex(
            new Dictionary<string, AppleTypeSurfaceEntry>(StringComparer.Ordinal) { [$"Foundation.{surfaceName}"] = entry },
            new Dictionary<string, AppleTypeSurfaceEntry>(StringComparer.Ordinal) { [surfaceName] = entry }));
        var protocol = CreateSimpleProtocol("FoundationClassParamProto");
        var method = CreateMethodDecl("accept");
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "connection", PrivateName = "connection",
            SwiftTypeSpec = new NamedTypeSpec(swiftType),
            IsGeneric = false, IsInOut = false, ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);

        var output = EmitProxyClass(protocol);
        var body = ExtractMethodBody(output, "private static void Receive_accept_0(");

        Assert.DoesNotContain($"MarshalFromSwift<{csType}>(rawArg0)", body);
        Assert.Contains($"ObjCRuntime.Runtime.GetNSObject<{csType}>(MarshalFromSwift<global::System.IntPtr>(rawArg0))!", body);
    }

    // A Foundation class only the resolver's ObjC bridging reaches, registered on the Apple surface
    // under its .NET spelling the way the real index carries it.
    private static IDisposable FoundationClassSurface(string surfaceName)
    {
        var entry = new AppleTypeSurfaceEntry(surfaceName, "Foundation", AppleTypeSurfaceKind.Class, null, false);
        return AppleTypeSurfaceIndex.OverrideDefaultForTest(new AppleTypeSurfaceIndex(
            new Dictionary<string, AppleTypeSurfaceEntry>(StringComparer.Ordinal) { [$"Foundation.{surfaceName}"] = entry },
            new Dictionary<string, AppleTypeSurfaceEntry>(StringComparer.Ordinal) { [surfaceName] = entry }));
    }

    [Theory]
    [InlineData("Foundation.NSObject", "NSObject", "global::Foundation.NSObject")]
    [InlineData("Foundation.NSXPCConnection", "NSXpcConnection", "global::Foundation.NSXpcConnection")]
    public void EmitProxyClass_InOutFoundationClassParam_BridgesInAndWritesTheHandleBack(string swiftType, string surfaceName, string csType)
    {
        // The Swift conformance dispatches an inout requirement only when the receiver can write it
        // back; a Foundation class writes back like any ObjC class, as the new object's handle.
        using var surface = FoundationClassSurface(surfaceName);
        Assert.Equal(ProtocolProxyEmitter.ReceiverInOutWriteBackKind.ClassReference,
            ProtocolProxyEmitter.ClassifyInOutWriteBack(new NamedTypeSpec(swiftType), _typeDatabase, "TestModule", null));
        var protocolDecl = CreateSimpleProtocol("FoundationClassSwapper");
        protocolDecl.Methods.Add(CreateInOutMethodDecl("swap", new NamedTypeSpec(swiftType)));

        var output = EmitProxyClass(protocolDecl);
        var body = ExtractReceiverBody(output, "private static void Receive_swap_0(");

        Assert.DoesNotContain($"MarshalFromSwift<{csType.Replace("global::", "")}>(", body);
        Assert.Contains($"ObjCRuntime.Runtime.GetNSObject<{csType}>(", body);
        var call = body.IndexOf(".Swap(ref ", StringComparison.Ordinal);
        var writeBack = body.IndexOf("SwiftMarshal.ReplaceClassReferenceInSlot(", StringComparison.Ordinal);
        Assert.True(call >= 0, body);
        Assert.True(writeBack > call, body);
        Assert.DoesNotContain("ReplaceValueInSlot", body);
    }

    [Theory]
    [InlineData("Foundation.NSObject", "NSObject", "global::Foundation.NSObject")]
    [InlineData("Foundation.NSXPCConnection", "NSXpcConnection", "global::Foundation.NSXpcConnection")]
    public void EmitProxyClass_MethodReceiver_FoundationClassReturn_HandsSwiftARetainedObject(string swiftType, string surfaceName, string csType)
    {
        // The Swift thunk moves the returned object pointer out of the result buffer, taking a +1
        // reference. Buffering the managed wrapper itself hands Swift the bits of a managed reference.
        using var surface = FoundationClassSurface(surfaceName);
        var protocol = CreateSimpleProtocol("FoundationClassReturnProto");
        var method = CreateMethodDecl("make");
        method.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec(swiftType);
        protocol.Methods.Add(method);

        var output = EmitProxyClass(protocol);
        var body = ExtractMethodBody(output, "private static IntPtr Receive_make_0(");

        Assert.DoesNotContain("return MarshalToSwiftBuffer(result);", body);
        Assert.Contains("global::System.GC.KeepAlive(__object); return __handle; }))(result)", body);
        Assert.Contains($"{csType.Replace("global::", "")} Make()", output);
    }

    [Theory]
    [InlineData("Foundation.NSObject", "NSObject", "global::Foundation.NSObject")]
    [InlineData("Foundation.NSXPCConnection", "NSXpcConnection", "global::Foundation.NSXpcConnection")]
    public void EmitProxyClass_OptionalFoundationClassInputs_ReadOnePointerWord(string swiftType, string surfaceName, string csType)
    {
        // Swift passes the address of an Optional class slot: one nil-pointer-optimized word. Reading
        // it as SwiftOptional<IntPtr> (Optional<Int>, a word plus a tag byte) reads past the slot.
        using var surface = FoundationClassSurface(surfaceName);
        NamedTypeSpec Optional()
        {
            var optional = new NamedTypeSpec("Swift.Optional");
            optional.GenericParameters.Add(new NamedTypeSpec(swiftType));
            return optional;
        }
        var protocol = CreateSimpleProtocol("OptionalFoundationClassInputProto");
        var take = CreateMethodDecl("take");
        take.CSSignature.Add(new ArgumentDecl { Name = "object", PrivateName = "object", SwiftTypeSpec = Optional(), IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null });
        protocol.Methods.Add(take);
        protocol.Properties.Add(new PropertyDecl
        {
            Name = "current", SwiftTypeSpec = Optional(), IsStatic = false, HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("current_get") },
                new SetAccessorDecl { Method = CreateMethodDecl("current_set") },
            },
            ParentDecl = null, ModuleDecl = null
        });

        var output = EmitProxyClass(protocol);
        var argument = ExtractMethodBody(output, "private static void Receive_take_");
        var setter = ExtractMethodBody(output, "private static void Receive_current_set(");

        foreach (var body in new[] { argument, setter })
        {
            Assert.DoesNotContain("SwiftOptional<IntPtr>", body);
            Assert.Contains("MarshalFromSwift<IntPtr>(", body);
            Assert.Contains("global::System.IntPtr.Zero ? null", body);
            Assert.Contains($"ObjCRuntime.Runtime.GetNSObject<{csType.Replace("global::", "")}>(", body.Replace("global::Foundation", "Foundation"));
        }
    }

    [Fact]
    public void EmitProxyClass_OptionalFoundationClass_UsesTheSurfacesDotNetSpelling()
    {
        // An Optional of an NS-prefixed class with no record projects through the ObjC-prefix
        // fallback, which must name the type Microsoft.iOS declares (NSXpcConnection), not the
        // Swift spelling (CS0234).
        using var surface = FoundationClassSurface("NSXpcConnection");
        var optional = new NamedTypeSpec("Swift.Optional");
        optional.GenericParameters.Add(new NamedTypeSpec("Foundation.NSXPCConnection"));
        var protocol = CreateSimpleProtocol("OptionalFoundationClassProto");
        var method = CreateMethodDecl("make");
        method.CSSignature[0].SwiftTypeSpec = optional;
        protocol.Methods.Add(method);

        var output = EmitProxyClass(protocol);

        Assert.DoesNotContain("Foundation.NSXPCConnection?", output);
        Assert.Contains("Foundation.NSXpcConnection? Make()", output);
    }

    [Theory]
    [InlineData("Foundation.NSObject", "NSObject", "global::Foundation.NSObject")]
    [InlineData("Foundation.NSXPCConnection", "NSXpcConnection", "global::Foundation.NSXpcConnection")]
    public void EmitProxyClass_PropertyReceivers_FoundationClass_BridgeBothDirections(string swiftType, string surfaceName, string csType)
    {
        using var surface = FoundationClassSurface(surfaceName);
        var protocol = CreateSimpleProtocol("FoundationClassPropertyProto");
        protocol.Properties.Add(new PropertyDecl
        {
            Name = "connection", SwiftTypeSpec = new NamedTypeSpec(swiftType), IsStatic = false, HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("connection_get") },
                new SetAccessorDecl { Method = CreateMethodDecl("connection_set") },
            },
            ParentDecl = null, ModuleDecl = null
        });

        var output = EmitProxyClass(protocol);
        var getter = ExtractMethodBody(output, "private static IntPtr Receive_connection_get(");
        var setter = ExtractMethodBody(output, "private static void Receive_connection_set(");

        Assert.DoesNotContain("return MarshalToSwiftBuffer(result);", getter);
        Assert.Contains("global::System.GC.KeepAlive(__object); return __handle; }))(result)", getter);
        // The setter's slot holds the borrowed object pointer: bridge the live object.
        Assert.DoesNotContain($"MarshalFromSwift<{csType.Replace("global::", "")}>(", setter);
        Assert.DoesNotContain($"MarshalFromSwift<{csType}>(", setter);
        Assert.Contains($"ObjCRuntime.Runtime.GetNSObject<{csType}>(", setter);
    }

    [Theory]
    [InlineData("Foundation.NSObject", "NSObject", "global::Foundation.NSObject")]
    [InlineData("Foundation.NSXPCConnection", "NSXpcConnection", "global::Foundation.NSXpcConnection")]
    public void EmitProxyClass_SubscriptReceivers_FoundationClass_BridgeElementAndIndex(string swiftType, string surfaceName, string csType)
    {
        using var surface = FoundationClassSurface(surfaceName);
        var protocol = CreateSimpleProtocol("FoundationClassSubscriptProto");
        protocol.Subscripts.Add(new SubscriptDecl
        {
            Name = "subscript",
            MangledName = "$s7IndexedP9subscriptS2icig",
            ReturnTypeSpec = new NamedTypeSpec(swiftType),
            IndexParameters = new List<ArgumentDecl>
            {
                new() { Name = "key", PrivateName = "key", SwiftTypeSpec = new NamedTypeSpec(swiftType), IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            IsStatic = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("subscript_get") },
                new SetAccessorDecl { Method = CreateMethodDecl("subscript_set") }
            },
            ParentDecl = null,
            ModuleDecl = null
        });

        var output = EmitProxyClass(protocol);
        var getter = ExtractMethodBody(output, "private static IntPtr Receive_subscript_0_get(");
        var setter = ExtractMethodBody(output, "private static void Receive_subscript_0_set(");

        Assert.DoesNotContain("return MarshalToSwiftBuffer(result);", getter);
        Assert.Contains("global::System.GC.KeepAlive(__object); return __handle; }))(result)", getter);
        foreach (var body in new[] { getter, setter })
        {
            Assert.DoesNotContain($"MarshalFromSwift<{csType.Replace("global::", "")}>(", body);
            Assert.DoesNotContain($"MarshalFromSwift<{csType}>(", body);
            Assert.Contains($"ObjCRuntime.Runtime.GetNSObject<{csType}>(", body);
        }
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_OptionalClassParam_UsesOptionalCopyOut()
    {
        // Optional<class> param: the borrowed slot is a single nil-pointer-optimised word, NOT
        // a managed SwiftOptional<T>. Reading it as Unsafe.Read<SwiftOptional<T>> reinterprets
        // a heap pointer as a managed object. Must route through the optional copy-out helper.
        RegisterClass("MyPayload");
        var protocol = CreateSimpleProtocol("OptClassParamProto");
        var method = CreateMethodDecl("didReceive");
        var optionalClass = new NamedTypeSpec("Swift.Optional");
        optionalClass.GenericParameters.Add(new NamedTypeSpec("TestModule.MyPayload"));
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "payload", PrivateName = "payload",
            SwiftTypeSpec = optionalClass,
            IsGeneric = false, IsInOut = false, ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);

        var output = EmitProxyClass(protocol);
        var body = ExtractMethodBody(output, "private static void Receive_didReceive_0(");

        Assert.DoesNotContain("MarshalFromSwift<SwiftOptional<TestModule.MyPayload>>(rawArg0)", body);
        Assert.Contains("MarshalBorrowedOptionalClassFromSlot<TestModule.MyPayload>(rawArg0)", body);
    }

    [Fact]
    public void EmitProxyClass_PropertySetterReceiver_ClassValue_UsesCopyOut()
    {
        // Issue #40, non-optional class property setter site (the method-param fix at
        // ProtocolProxyEmitter.Receivers.cs:240). A Swift-class value arrives as the address of a
        // borrowed slot holding the heap pointer; the setter receiver must copy it out (deref +
        // ObjC-aware retain) rather than Unsafe.Read-ing the slot word as a managed reference.
        // ObjC-rooted variant: swift_unknownObjectRetain dispatches the @objc:NSObject retain.
        RegisterObjCRootedClass("AdNetworkError");
        var protocol = CreateProtocolWithProperty("ErrorSinkProto", "lastError",
            hasGetter: false, hasSetter: true, new NamedTypeSpec("TestModule.AdNetworkError"));

        var output = EmitProxyClass(protocol);
        var body = ExtractMethodBody(output, "private static void Receive_lastError_set(");

        Assert.DoesNotContain("MarshalFromSwift<TestModule.AdNetworkError>(", body);
        Assert.Contains("MarshalBorrowedClassFromSlot<TestModule.AdNetworkError>(valuePtr)", body);
    }

    [Fact]
    public void EmitProxyClass_SubscriptGetterReceiver_ClassIndex_UsesCopyOut()
    {
        // Issue #40, subscript getter index site (Receivers.cs:669). A Swift-class index
        // arrives as the address of a borrowed slot; the getter receiver must copy it out, not
        // Unsafe.Read it. ObjC-rooted variant exercises the swift_unknownObjectRetain dispatch.
        RegisterObjCRootedClass("AdNetworkError");
        var protocol = CreateSimpleProtocol("ClassKeyedReadProto");
        protocol.Subscripts.Add(new SubscriptDecl
        {
            Name = "subscript",
            MangledName = "$s10TestModuleP9subscriptClassKeyGet",
            ReturnTypeSpec = new NamedTypeSpec("Swift.Int"),
            IndexParameters = new List<ArgumentDecl>
            {
                new()
                {
                    Name = "key", PrivateName = "key",
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.AdNetworkError"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null
                }
            },
            IsStatic = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("subscript_get") },
                new SetAccessorDecl { Method = CreateMethodDecl("subscript_set") }
            },
            ParentDecl = null,
            ModuleDecl = null
        });

        var output = EmitProxyClass(protocol);
        var body = ExtractMethodBody(output, "private static IntPtr Receive_subscript_0_get(");

        Assert.DoesNotContain("MarshalFromSwift<TestModule.AdNetworkError>(", body);
        Assert.Contains("MarshalBorrowedClassFromSlot<TestModule.AdNetworkError>(arg0)", body);
    }

    [Fact]
    public void EmitProxyClass_SubscriptSetterReceiver_ClassValueAndIndex_UsesCopyOut()
    {
        // Issue #40, subscript setter value site (Receivers.cs:748) AND index site
        // (Receivers.cs:775) in one shape: a class element type and a class index type. Both the
        // set value (valuePtr) and the index (arg0) must copy out from the borrowed slot.
        RegisterClass("MyPayload");
        var protocol = CreateSimpleProtocol("ClassKeyedWriteProto");
        protocol.Subscripts.Add(new SubscriptDecl
        {
            Name = "subscript",
            MangledName = "$s10TestModuleP9subscriptClassKeyVal",
            ReturnTypeSpec = new NamedTypeSpec("TestModule.MyPayload"),
            IndexParameters = new List<ArgumentDecl>
            {
                new()
                {
                    Name = "key", PrivateName = "key",
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.MyPayload"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null
                }
            },
            IsStatic = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("subscript_get") },
                new SetAccessorDecl { Method = CreateMethodDecl("subscript_set") }
            },
            ParentDecl = null,
            ModuleDecl = null
        });

        var output = EmitProxyClass(protocol);
        var body = ExtractMethodBody(output, "private static void Receive_subscript_0_set(");

        // Naive Unsafe.Read of either the value or the index slot must be gone…
        Assert.DoesNotContain("MarshalFromSwift<TestModule.MyPayload>(", body);
        // …and both the set value and the index copy out from their borrowed slots.
        Assert.Contains("MarshalBorrowedClassFromSlot<TestModule.MyPayload>(valuePtr)", body);
        Assert.Contains("MarshalBorrowedClassFromSlot<TestModule.MyPayload>(arg0)", body);
    }

    [Fact]
    public void EmitProxyClass_SubscriptGetterReceiver_OptionalIndex_PreservesNil()
    {
        // A subscript index is an ordinary receiver INPUT and must go through the same conversion a
        // method parameter does. Handing the raw `SwiftOptional<int>` carrier to the managed indexer
        // takes that type's `implicit operator T?`, which is declared on an unconstrained T and so is
        // just T in IL: a `.none` becomes `default(int)` widened into an `int?` whose HasValue is
        // TRUE, and Swift's nil reaches the implementation as a present 0 that no callee can tell
        // apart from a real index. The conversion has to branch on the carrier's own case tag.
        RegisterSwiftOptional();
        RegisterSwiftInt32();
        var optionalInt = new NamedTypeSpec("Swift.Optional");
        optionalInt.GenericParameters.Add(new NamedTypeSpec("Swift.Int32"));
        var protocol = CreateSimpleProtocol("OptionalIndexReadProto");
        protocol.Subscripts.Add(OptionalIndexSubscript(optionalInt));

        var output = EmitProxyClass(protocol);
        var body = ExtractMethodBody(output, "private static IntPtr Receive_subscript_0_get(");

        Assert.Contains("Swift.SwiftOptionalCases.None", body);
        Assert.Contains("(int?)null", body);
        // The raw carrier must not be what the indexer sees.
        Assert.DoesNotContain("var index0 = global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalCopiedValueFromSlot<SwiftOptional<int>>", body);
        Assert.Contains("impl[index0]", body);
    }

    [Fact]
    public void EmitProxyClass_SubscriptSetterReceiver_OptionalIndex_PreservesNil()
    {
        // Same defect, second emit site. The setter's VALUE already ran through the conversion
        // pipeline while its INDEX did not, so the two halves of one subscript disagreed about what
        // nil means. Both accessors read an index the same way or a round-trip through the subscript
        // cannot hold.
        RegisterSwiftOptional();
        RegisterSwiftInt32();
        var optionalInt = new NamedTypeSpec("Swift.Optional");
        optionalInt.GenericParameters.Add(new NamedTypeSpec("Swift.Int32"));
        var protocol = CreateSimpleProtocol("OptionalIndexWriteProto");
        protocol.Subscripts.Add(OptionalIndexSubscript(optionalInt));

        var output = EmitProxyClass(protocol);
        var body = ExtractMethodBody(output, "private static void Receive_subscript_0_set(");

        Assert.Contains("Swift.SwiftOptionalCases.None", body);
        Assert.Contains("(int?)null", body);
        Assert.DoesNotContain("var index0 = global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalCopiedValueFromSlot<SwiftOptional<int>>", body);
        Assert.Contains("impl[index0] =", body);
    }

    [Fact]
    public void EmitProxyClass_SubscriptReceiver_NonOptionalIndex_StaysADirectRead()
    {
        // The control. A plain Int32 index carries no case tag and needs no conversion, so routing
        // indices through the shared pipeline must not add one — the pipeline's job is to apply the
        // conversion a type actually asks for, not to wrap every index.
        RegisterSwiftInt32();
        var protocol = CreateSimpleProtocol("PlainIndexProto");
        protocol.Subscripts.Add(OptionalIndexSubscript(new NamedTypeSpec("Swift.Int32")));

        var output = EmitProxyClass(protocol);
        var body = ExtractMethodBody(output, "private static IntPtr Receive_subscript_0_get(");

        Assert.DoesNotContain("Swift.SwiftOptionalCases.None", body);
        Assert.Contains("var index0 = ", body);
        Assert.Contains("impl[index0]", body);
    }

    // A one-index Int-returning subscript with both accessors, keyed on the supplied index type.
    private static SubscriptDecl OptionalIndexSubscript(TypeSpec indexTypeSpec) => new()
    {
        Name = "subscript",
        MangledName = "$s10TestModuleP9subscriptOptionalKey",
        ReturnTypeSpec = new NamedTypeSpec("Swift.Int32"),
        IndexParameters = new List<ArgumentDecl>
        {
            new()
            {
                Name = "key", PrivateName = "key",
                SwiftTypeSpec = indexTypeSpec,
                IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null
            }
        },
        IsStatic = false,
        Accessors = new List<AccessorDecl>
        {
            new GetAccessorDecl { Method = CreateMethodDecl("subscript_get") },
            new SetAccessorDecl { Method = CreateMethodDecl("subscript_set") }
        },
        ParentDecl = null,
        ModuleDecl = null
    };

    [Fact]
    public void EmitProxyClass_PropertySetter_ObjCBridgedType_UsesGetNSObjectConversion()
    {
        // ObjC bridged property setter: MarshalFromSwift<IntPtr> + GetNSObject conversion
        RegisterObjCBridgedType("Foundation.NSURLSession", "Foundation.NSUrlSession");
        var protocolDecl = CreateProtocolWithProperty("SessionProto", "session",
            hasGetter: false, hasSetter: true, new NamedTypeSpec("Foundation.NSURLSession"));
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_session_set", output);
        Assert.Contains("MarshalFromSwift<IntPtr>", output);
        Assert.Contains("GetNSObject<Foundation.NSUrlSession>", output);
    }

    [Fact]
    public void EmitProxyClass_PropertyGetter_ObjCBridgedType_UsesHandleConversion()
    {
        // ObjC bridged property getter: extract .Handle from the C# value to produce IntPtr
        RegisterObjCBridgedType("Foundation.NSURLSession", "Foundation.NSUrlSession");
        var protocolDecl = CreateProtocolWithProperty("SessionProto", "session",
            hasGetter: true, hasSetter: false, new NamedTypeSpec("Foundation.NSURLSession"));
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_session_get", output);
        // Getter must extract .Handle from the idiomatic type to produce IntPtr for Swift
        Assert.Contains(".Handle", output);
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_NativeRemappedParam_UsesSwiftWrapperType()
    {
        // NativeRemapped types must read the slot as the Swift wrapper type,
        // not SafeHandle (which was the wrong default before override).
        // The wrapper is a managed class, so the borrowed slot is copied out rather than read bitwise.
        // This tests a generic non-frozen NativeRemapped type (URL is now ObjCBridgeable).
        RegisterNativeRemappedType("TestModule.CustomValue", "Swift.CustomValue", "Foundation.NSCustom");
        var protocol = CreateSimpleProtocol("CustomHandler");
        var method = CreateMethodDecl("open");
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "value",
            PrivateName = "value",
            SwiftTypeSpec = new NamedTypeSpec("TestModule.CustomValue"),
            IsGeneric = false, IsInOut = false,
            ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);
        var output = EmitProxyClass(protocol);

        Assert.Contains("Receive_open_0", output);
        // Must use Swift wrapper type as the slot-read type argument
        Assert.Contains("MarshalCopiedValueFromSlot<Swift.CustomValue>", output);
        // Must apply conversion method
        Assert.Contains("ToNSCustom", output);
    }

    [Fact]
    public void EmitProxyClass_PropertyGetter_NativeRemappedType_UsesFromFactoryConversion()
    {
        // NativeRemapped property getter: convert from native .NET type to Swift wrapper via factory method.
        // This tests a generic non-frozen NativeRemapped type (URL is now ObjCBridgeable).
        RegisterNativeRemappedType("TestModule.CustomValue", "Swift.CustomValue", "Foundation.NSCustom");
        var protocolDecl = CreateProtocolWithProperty("CustomProto", "endpoint",
            hasGetter: true, hasSetter: false, new NamedTypeSpec("TestModule.CustomValue"));
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_endpoint_get", output);
        // Getter must convert native type to Swift wrapper for marshalling back to Swift
        Assert.Contains("Swift.CustomValue", output);
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_OptionalObjCBridgedParam_ReadsOnePointerWord()
    {
        // Optional<ObjC class> method param: Swift's Optional of a class is the class's own
        // nil-pointer-optimized word, so the slot is read as one IntPtr (nil = 0x0) and bridged at +0.
        // SwiftOptional<IntPtr> is Optional<Int>, a word plus a tag byte: copying it reads past the slot.
        RegisterObjCBridgedType("Foundation.NSURLSession", "Foundation.NSUrlSession");
        var protocol = CreateSimpleProtocol("OptSessionDelegate");
        var method = CreateMethodDecl("didComplete");
        var optObjC = new NamedTypeSpec("Swift.Optional");
        optObjC.GenericParameters.Add(new NamedTypeSpec("Foundation.NSURLSession"));
        method.CSSignature.Add(new ArgumentDecl
        {
            Name = "session",
            PrivateName = "session",
            SwiftTypeSpec = optObjC,
            IsGeneric = false, IsInOut = false,
            ParentDecl = null, ModuleDecl = null
        });
        protocol.Methods.Add(method);
        var output = EmitProxyClass(protocol);

        Assert.Contains("Receive_didComplete_0", output);
        var receiver = ExtractMethodBody(output, "private static void Receive_didComplete_0(");
        Assert.DoesNotContain("SwiftOptional<IntPtr>", receiver);
        Assert.Contains("MarshalFromSwift<IntPtr>(", receiver);
        Assert.Contains("global::System.IntPtr.Zero ? null", receiver);
        Assert.Contains("GetNSObject<Foundation.NSUrlSession>", receiver);
    }

    [Fact]
    public void EmitProxyClass_PropertySetter_OptionalNativeRemapped_UsesSwiftWrapperType()
    {
        // Optional<NativeRemapped> property setter: slot read as SwiftOptional<SwiftWrapper> + ToNative conversion.
        // Uses the NativeRemappedProjection branch in GetReceiverOptionalSetterConversion.
        // This tests a generic non-frozen NativeRemapped type (URL is now ObjCBridgeable).
        RegisterNativeRemappedType("TestModule.CustomValue", "Swift.CustomValue", "Foundation.NSCustom");
        var optVal = new NamedTypeSpec("Swift.Optional");
        optVal.GenericParameters.Add(new NamedTypeSpec("TestModule.CustomValue"));
        var protocolDecl = CreateProtocolWithProperty("OptCustomProto", "redirect",
            hasGetter: false, hasSetter: true, optVal);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_redirect_set", output);
        // ABI type: SwiftOptional<Swift.CustomValue> (wrapper implements ISwiftObject). Both the
        // Optional carrier and the inner wrapper are managed, so the borrowed slot is copied out.
        Assert.Contains("MarshalCopiedValueFromSlot<SwiftOptional<Swift.CustomValue>>", output);
        // Conversion: cast to wrapper type + ToNSCustom
        Assert.Contains("ToNSCustom", output);
    }

    [Fact]
    public void EmitProxyClass_PropertySetter_OptionalFrozenStruct_BranchesOnTheNoneCase()
    {
        // Optional<frozen struct> property setter reaches the fallback arm of
        // GetReceiverOptionalSetterConversion. That arm must NOT use SwiftOptional<T>'s
        // `implicit operator T?`: the operator is declared on an unconstrained T, so for a
        // VALUE-type inner `T?` collapses to `T` in IL and a Swift `nil` arrives as
        // default(T) widened into a Nullable<T> whose HasValue is TRUE — the implementation
        // cannot tell nil from a real zeroed value. Branch on the case tag instead, which is
        // the only thing that actually carries None.
        RegisterFrozenBlittableStruct("PlainPoint");
        var optVal = new NamedTypeSpec("Swift.Optional");
        optVal.GenericParameters.Add(new NamedTypeSpec("TestModule.PlainPoint"));
        var protocolDecl = CreateProtocolWithProperty("OptPointProto", "origin",
            hasGetter: false, hasSetter: true, optVal);
        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Receive_origin_set", output);
        // The conversion must consult the discriminator, and must not lean on the implicit
        // SwiftOptional<T> → T? collapse for a value-type inner.
        Assert.Contains("SwiftOptionalCases.None", output);
        Assert.DoesNotContain("((TestModule.PlainPoint?)value)", output);
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_ObjCBridgeableReturn_UsesHandleConversion()
    {
        // P1 fix: Method returning ObjC-bridgeable type (e.g., Foundation.URL → NSUrl) must
        // extract .Handle from the C# return value. Before this fix, the method return path
        // only checked existential conversions and fell through to raw MarshalToSwiftBuffer(result),
        // which would write a managed reference instead of the ObjC pointer.
        RegisterObjCBridgeableType("Foundation.URL", "Foundation.NSUrl");
        var protocol = CreateSimpleProtocol("URLReturner");
        protocol.Methods.Add(new MethodDecl
        {
            Name = "getURL",
            MangledName = "$sgetURL",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Foundation.URL"),
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocol);

        Assert.Contains("Receive_getURL_0", output);
        // Must take the handle of the idiomatic NSUrl return value while holding it
        Assert.Contains("global::Swift.Runtime.Arc.UnknownObjectRetain(__object.Handle); global::System.GC.KeepAlive(__object);", output);
        Assert.DoesNotContain("result.Handle", output);
        Assert.Contains("MarshalToSwiftBuffer(swiftResult)", output);
    }

    [Fact]
    public void EmitProxyClass_MethodReceiver_ObjCBridgedReturn_UsesHandleConversion()
    {
        // Same fix for ObjCBridgedProjection returns — method returns must use .Handle extraction.
        RegisterObjCBridgedType("Foundation.NSURLSession", "Foundation.NSUrlSession");
        var protocol = CreateSimpleProtocol("SessionReturner");
        protocol.Methods.Add(new MethodDecl
        {
            Name = "getSession",
            MangledName = "$sgetSession",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("Foundation.NSURLSession"),
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocol);

        Assert.Contains("Receive_getSession_0", output);
        // Must take the handle of the idiomatic NSUrlSession return value while holding it
        Assert.Contains("global::Swift.Runtime.Arc.UnknownObjectRetain(__object.Handle); global::System.GC.KeepAlive(__object);", output);
        Assert.DoesNotContain("result.Handle", output);
        Assert.Contains("MarshalToSwiftBuffer(swiftResult)", output);
    }

    #endregion

    #region Existential Return Dispatch Tests

    [Fact]
    public void EmitProxyClass_NonThrowingExistentialResultConstructsProxyAndFreesWitnessResult()
    {
        // Non-throwing method returning existential (any TargetProtocol) should dispatch
        // through witness table and construct proxy from existential container
        RegisterProtocol("TargetProtocol");
        var protocolDecl = CreateSimpleProtocol("SourceProtocol");
        var existentialReturn = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.TargetProtocol") });

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "getTarget",
            MangledName = "$sgetTarget",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = existentialReturn,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Should construct proxy from existential container

        Assert.Contains("new TargetProtocolProxy(container, ownsContainer: true)", output);
        // Should use Unsafe.Read to recover the container (fully qualified type name)
        Assert.Contains("Unsafe.Read<Swift.Runtime.ExistentialContainer1>", output);
        // Should call accessor P/Invoke
        Assert.Contains("NativeMethods.SBW_SourceProtocol_method_getTarget_0", output);
        // Should free in finally block
        Assert.Contains("NativeMethods.SBW_SourceProtocol_free_method_getTarget_0(resultPtr)", output);
        Assert.Contains("finally", output);

        Assert.DoesNotContain("SBW_GetErrorDescription", output);
        Assert.DoesNotContain("SBW_ReleaseError", output);
        Assert.DoesNotContain("SwiftException", output);
        Assert.DoesNotContain("errorOut", output);

        Assert.Contains("_csharpImpl != null", output);
        Assert.Contains("_csharpImpl.GetTarget()", output);

        Assert.DoesNotContain("SBW_GetErrorDescription", output);
        Assert.DoesNotContain("SBW_ReleaseError", output);
        Assert.DoesNotContain("errorOut", output);

        Assert.Contains("SBW_SourceProtocol_method_getTarget_0", output);
        // NativeMethods should contain free P/Invoke
        Assert.Contains("SBW_SourceProtocol_free_method_getTarget_0", output);
        // Both should be in NativeMethods section
        var nativeMethodsIdx = output.IndexOf("class NativeMethods", StringComparison.Ordinal);
        Assert.True(nativeMethodsIdx >= 0, "Expected NativeMethods class in output");
        var accessorIdx = output.IndexOf("SBW_SourceProtocol_method_getTarget_0", nativeMethodsIdx, StringComparison.Ordinal);
        var freeIdx = output.IndexOf("SBW_SourceProtocol_free_method_getTarget_0", nativeMethodsIdx, StringComparison.Ordinal);
        Assert.True(accessorIdx >= 0, "Accessor P/Invoke must be inside NativeMethods");
        Assert.True(freeIdx >= 0, "Free P/Invoke must be inside NativeMethods");
    }

    [Fact]
    public void EmitProxyClass_ThrowingExistentialResultRoutesErrorOutToThrowSwiftError()
    {
        // Throwing method returning existential should use error out-parameter pattern
        RegisterProtocol("TargetProtocol");
        var protocolDecl = CreateSimpleProtocol("SourceProtocol");
        var existentialReturn = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.TargetProtocol") });

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "connect",
            MangledName = "$sconnect",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = existentialReturn,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = true, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Should have error out-parameter

        Assert.Contains("IntPtr errorOut = IntPtr.Zero", output);
        // Should check null result for error
        Assert.Contains("resultPtr == IntPtr.Zero", output);
        // Should still construct proxy on success
        Assert.Contains("new TargetProtocolProxy(container, ownsContainer: true)", output);

        Assert.Contains("SwiftMarshal.ThrowSwiftError(errorOut, NativeMethods.SBW_GetErrorDescription(errorOut), NativeMethods.SBW_ReleaseError)", output);
        // The old eager-release shape (manual description free + message-only SwiftException) is gone.
        Assert.DoesNotContain("SBW_Free(_descPtr)", output);
        Assert.DoesNotContain("SwiftException(_errorMessage)", output);
    }

    [Fact]
    public void EmitProxyClass_ThrowingMethod_WithErrorRegistry_RoutesThroughSyncClassifier()
    {
        // A plain `throws` requirement carries no static error type, but the module's registry
        // can still classify the box at run time. With a registry available the proxy must
        // dispatch through it, or the same Swift error surfaces as SwiftException<T> from a free
        // function and as the untyped shape when it comes back through a protocol.
        var protocolDecl = CreateThrowingExistentialReturnProtocol();
        var ctx = new ModuleEmissionContext { ErrorRegistryModuleName = "TestModule" };
        ctx.RegisterErrorTypeId("TestModule.ConnectError");

        var output = EmitProxyClassWithContext(protocolDecl, ctx);

        Assert.Contains(
            "throw global::TestModule._SbwModuleErrorRegistry_TestModule.CreateSyncException(errorOut, NativeMethods.SBW_GetErrorDescription(errorOut), NativeMethods.SBW_ReleaseError)",
            output);
        // The classifier owns the release; leaving the unconditional helper on this route as well
        // would release the box twice.
        Assert.DoesNotContain("SwiftMarshal.ThrowSwiftError", output);
    }

    [Fact]
    public void EmitProxyClass_ThrowingMethod_NoErrorRegistry_KeepsUntypedThrow()
    {
        // A module that registered no error types has no helper class to dispatch through, so the
        // proxy keeps the untyped throw rather than referencing a class that was never emitted.
        var protocolDecl = CreateThrowingExistentialReturnProtocol();

        var output = EmitProxyClassWithContext(protocolDecl, new ModuleEmissionContext());

        Assert.Contains(
            "SwiftMarshal.ThrowSwiftError(errorOut, NativeMethods.SBW_GetErrorDescription(errorOut), NativeMethods.SBW_ReleaseError)",
            output);
        Assert.DoesNotContain("CreateSyncException", output);
    }

    [Fact]
    public void EmitProxyClass_ThrowingMethod_ForeignModuleMember_KeepsUntypedThrow()
    {
        // The registry belongs to the module being emitted. A requirement whose own module is a
        // different one has no helper class of its own in scope here, so it must not be pointed at
        // this module's classifier.
        var protocolDecl = CreateThrowingExistentialReturnProtocol(memberModuleName: "OtherModule");
        var ctx = new ModuleEmissionContext { ErrorRegistryModuleName = "TestModule" };
        ctx.RegisterErrorTypeId("TestModule.ConnectError");

        var output = EmitProxyClassWithContext(protocolDecl, ctx);

        Assert.Contains("SwiftMarshal.ThrowSwiftError(errorOut", output);
        Assert.DoesNotContain("CreateSyncException", output);
    }

    // A protocol carrying one throwing requirement whose return is an existential — the shape that
    // reaches the proxy's shared Swift-error handling — with the requirement's own ModuleDecl set,
    // which is what the classifier lookup keys on.
    private ProtocolDecl CreateThrowingExistentialReturnProtocol(string memberModuleName = "TestModule")
    {
        RegisterProtocol("TargetProtocol");
        var protocolDecl = CreateSimpleProtocol("SourceProtocol");
        var memberModule = new ModuleDecl
        {
            Name = memberModuleName,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };
        var existentialReturn = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.TargetProtocol") });

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "connect",
            MangledName = "$sconnect",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = existentialReturn,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = memberModule,
            Throws = true, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        return protocolDecl;
    }

    [Fact]
    public void EmitProxyClass_ExistentialReturnMethod_Throwing_FreeInFinally()
    {
        // Both error cleanup and success result must use finally blocks
        RegisterProtocol("TargetProtocol");
        var protocolDecl = CreateSimpleProtocol("SourceProtocol");
        var existentialReturn = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.TargetProtocol") });

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "connect",
            MangledName = "$sconnect",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = existentialReturn,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = true, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Success path free must be in finally block
        var freeSymbol = "SBW_SourceProtocol_free_method_connect_0(resultPtr)";
        Assert.Contains(freeSymbol, output);
        // The success-path result free sits in a finally; the error path routes through the
        // single-source ThrowSwiftError (which reads+frees the description and carries the error box).
        Assert.Contains("finally", output);
        Assert.Contains("SwiftMarshal.ThrowSwiftError(errorOut", output);
        // Must call the free function for the result on success path
        var successFreeIdx = output.IndexOf(freeSymbol, StringComparison.Ordinal);
        // Find the nearest preceding "finally" before the success free
        var precedingFinally = output.LastIndexOf("finally", successFreeIdx, StringComparison.Ordinal);
        Assert.True(precedingFinally >= 0, "Expected 'finally' before success-path free");
    }

    [Fact]
    public void EmitProxyClass_ExistentialReturnMethod_NoSB0003()
    {
        // Existential-returning methods should be dispatchable (no SB0003 diagnostic)
        RegisterProtocol("TargetProtocol");
        var protocolDecl = CreateSimpleProtocol("SourceProtocol");
        var existentialReturn = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.TargetProtocol") });

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "getTarget",
            MangledName = "$sgetTarget",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = existentialReturn,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Find the method declaration and check SB0003 is NOT near it
        var methodIdx = output.IndexOf("ITargetProtocol GetTarget()", StringComparison.Ordinal);
        Assert.True(methodIdx >= 0, "Expected to find 'ITargetProtocol GetTarget()' in output");
        var preMethodText = output.Substring(Math.Max(0, methodIdx - 300), Math.Min(300, methodIdx));
        Assert.DoesNotContain("SB0003", preMethodText);
    }

    [Fact]
    public void EmitProxyClass_ExistentialReturnMethod_WithStringParam_EmitsPinHandle()
    {
        // Existential return with string param should marshal string via GCHandle
        RegisterProtocol("TargetProtocol");
        RegisterSwiftString();
        var protocolDecl = CreateSimpleProtocol("SourceProtocol");
        var existentialReturn = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.TargetProtocol") });

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "connect",
            MangledName = "$sconnect",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = existentialReturn,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                },
                new()
                {
                    Name = "protocol", PrivateName = "protocolString",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // String param should be marshalled via UTF-8 encoding + GCHandle pin
        Assert.Contains("Encoding.UTF8.GetBytes", output);
        Assert.Contains("GCHandle.Alloc", output);
        Assert.Contains("Utf8Slice", output);
        // Pin handle cleanup in finally
        Assert.Contains("IsAllocated", output);
    }

    [Fact]
    public void EmitProxyClass_ThrowingExistentialReturn_PInvokeHasErrorOutParam()
    {
        // P/Invoke declaration for throwing existential method should include errorOut param
        RegisterProtocol("TargetProtocol");
        var protocolDecl = CreateSimpleProtocol("SourceProtocol");
        var existentialReturn = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.TargetProtocol") });

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "connect",
            MangledName = "$sconnect",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = existentialReturn,
                    IsInOut = false, IsGeneric = false,
                    ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = true, IsAsync = false,
            IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Scope assertions to the NativeMethods section to avoid matching
        // the method body's "IntPtr errorOut = IntPtr.Zero"
        var nativeMethodsIdx = output.IndexOf("class NativeMethods", StringComparison.Ordinal);
        Assert.True(nativeMethodsIdx >= 0, "Expected NativeMethods class in output");
        var nativeMethodsSection = output.Substring(nativeMethodsIdx);

        // P/Invoke accessor for throwing existential should have errorOut in its parameter list
        Assert.Contains("IntPtr containerPtr, IntPtr errorOut", nativeMethodsSection);
        // Should also emit the error helper P/Invokes inside NativeMethods
        Assert.Contains("SBW_GetErrorDescription", nativeMethodsSection);
        Assert.Contains("SBW_ReleaseError", nativeMethodsSection);
        Assert.Contains("SBW_Free", nativeMethodsSection);
    }

    #endregion

    #region Closure Method Skip Tracking Tests

    [Fact]
    public void EmitProxyClass_ClosureSkippedMethod_StillEmitsNonClosureMethod()
    {
        // Protocol with two methods: one skipped (closure param), one kept.
        // Pattern: protocol with one skipped (closure) method and one kept method.
        RegisterSwiftString();

        var protocol = CreateSimpleProtocol("EventDelegate");

        // Non-closure method: didReceiveEvent(name:) -> Bool
        protocol.Methods.Add(CreateMethodDecl("didReceiveEvent"));

        // Closure method: onComplete(handler:) — will be passed as skipped
        protocol.Methods.Add(CreateMethodDecl("onComplete"));

        var closureSkipped = new HashSet<string> { "onComplete" };

        var output = EmitProxyClassWithSkips(protocol, closureSkippedMethodKeys: closureSkipped);

        // The proxy class should still be emitted
        Assert.Contains("EventDelegateProxy", output);
        // Non-closure method should have a receiver
        Assert.Contains("didReceiveEvent", output);
    }

    [Fact]
    public void EmitProxyClass_ClosureSkippedProperty_StillEmitsNonClosureProperty()
    {
        // Protocol with a closure-skipped property and a non-closure property.
        RegisterSwiftInt32();
        RegisterSwiftString();

        var protocol = CreateSimpleProtocol("DataDelegate");

        // Non-closure property: count (Int32 getter)
        var getterMethod = CreateMethodDecl("count_get");
        protocol.Properties.Add(new PropertyDecl
        {
            Name = "count",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getterMethod } },
            ParentDecl = null,
            ModuleDecl = null
        });

        // Closure property: onUpdate — will be passed as skipped
        var closureGetterMethod = CreateMethodDecl("onUpdate_get");
        protocol.Properties.Add(new PropertyDecl
        {
            Name = "onUpdate",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"), // Placeholder type (actual is closure, but it's skipped)
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = closureGetterMethod } },
            ParentDecl = null,
            ModuleDecl = null
        });

        var closureSkippedProps = new HashSet<string> { "onUpdate" };

        var output = EmitProxyClassWithSkips(protocol, closureSkippedPropertyNames: closureSkippedProps);

        // Should still generate the proxy class with the non-closure property
        Assert.Contains("DataDelegateProxy", output);
        Assert.Contains("count", output);
    }

    [Fact]
    public void EmitProxyClass_AllMethodsClosureSkipped_StillEmitsProxyClass()
    {
        // Protocol where ALL methods are closure-skipped.
        // The proxy class should still be emitted (for the protocol interface) but
        // will have no method receivers.
        var protocol = CreateSimpleProtocol("FullClosureProtocol");
        protocol.Methods.Add(CreateMethodDecl("onComplete"));
        protocol.Methods.Add(CreateMethodDecl("onError"));

        var closureSkipped = new HashSet<string> { "onComplete", "onError" };

        var output = EmitProxyClassWithSkips(protocol, closureSkippedMethodKeys: closureSkipped);

        // Proxy class still emitted
        Assert.Contains("FullClosureProtocolProxy", output);
    }

    [Fact]
    public void EmitProxyClass_ClosureSkippedMethod_OmitsVtableSlotEntirely()
    {
        // Vtable-slot layout for a NON-DISPATCHABLE closure method.
        //
        // Swift's EveryProtocolEmitter emits a `fatalError` stub (and NO vtable field) for a method
        // whose signature carries a closure off the dispatch surface — a throwing/async method, or
        // any closure shape other than the dispatchable `() -> Void` family. The layout membership
        // oracle (ProtocolVtableMembers.IncludesMethod, applied after the ctor/static/objc pre-skip)
        // returns false for it, so EmitProtocolVtableStruct CONSUMES the slot index then
        // drops the field. The C# proxy MUST mirror that exactly: omit the Swift-vtable field, the
        // local-vtable delegate, AND the Receive_ trampoline — while a following dispatchable method
        // still lands at the index Swift assigned it (skip-but-consume). A C# field for the skipped
        // method would shift every later slot one pointer-width past the address Swift reads.
        //
        // The omission is driven by the method's REAL shape via IncludesMethod, NOT by the C#-side
        // skip sets (those are fillability-only for the vtable now — see Vtables.cs). So the fixture
        // is a genuine non-dispatchable closure method (throwing + a `() -> Void` closure param) —
        // exactly what ProtocolHandler marks closure-skipped — not a plain method with an injected
        // skip key (that simulated a state the real pipeline never produces).
        var protocol = CreateSimpleProtocol("CallbackOwner");

        // onComplete(handler:): throwing method carrying a `() -> Void` closure param. Throwing
        // short-circuits every IsDispatchableClosure* check, so IncludesMethod == false → no slot.
        var onComplete = CreateMethodDecl("onComplete");
        onComplete.Throws = true;
        onComplete.CSSignature.Add(new ArgumentDecl
        {
            Name = "handler",
            PrivateName = "handler",
            SwiftTypeSpec = new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty),
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = null
        });
        protocol.Methods.Add(onComplete);

        // cleanup(): plain dispatchable method declared AFTER the skipped closure method.
        protocol.Methods.Add(CreateMethodDecl("cleanup"));

        var onCompleteKey = ProtocolSignatureHelper.GetMethodSignatureKey(onComplete, _typeDatabase, protocol);

        var output = EmitProxyClassWithSkips(protocol,
            closureSkippedMethodKeys: new HashSet<string> { onCompleteKey });

        // The non-dispatchable closure method gets NO vtable presence on any of the three loops.
        Assert.DoesNotContain("Receive_onComplete_0(", output);
        Assert.DoesNotContain("Func_onComplete_0", output);
        Assert.DoesNotContain("func_onComplete_0", output);

        // ...but its index IS consumed: cleanup lands at slot 1, not 0 (skip-but-consume parity with
        // EveryProtocolEmitter.EmitProtocolVtableStruct). cleanup at slot 0 would mean the C# struct
        // under-counted the skipped method and every later reverse-dispatch read shifts.
        Assert.Contains("func_cleanup_1", output);
        Assert.DoesNotContain("func_cleanup_0", output);
    }

    [Fact]
    public void EmitProxyClass_SelfRequirement_SkipsEntireProxy()
    {
        // Protocols with Self requirement can't have proxy classes at all.
        var protocol = CreateSimpleProtocol("SelfBound");
        protocol.HasSelfRequirement = true;
        protocol.Methods.Add(CreateMethodDecl("compare"));

        var output = EmitProxyClass(protocol);

        // No proxy class should be emitted
        Assert.DoesNotContain("SelfBoundProxy", output);
    }

    [Fact]
    public void EmitProxyClass_AssociatedTypes_SkipsEntireProxy()
    {
        // Protocols with associated types can't have proxy classes.
        var protocol = CreateSimpleProtocol("Container");
        protocol.AssociatedTypes = new List<AssociatedTypeDecl>
        {
            new AssociatedTypeDecl
            {
                Name = "Element",
                Constraints = new List<string>()
            }
        };
        protocol.Methods.Add(CreateMethodDecl("getElement"));

        var output = EmitProxyClass(protocol);

        // No proxy class should be emitted
        Assert.DoesNotContain("ContainerProxy", output);
    }

    #endregion

    #region Witness-Dispatch Eligibility Parity (Defect cluster D / Finding 8 forward path)

    // The Swift @_cdecl wrapper emission (WitnessDispatchEmitter.EmitWitnessDispatchFunctions)
    // and the C# proxy emission (EmitWitnessDispatchPInvokes decl walk + EmitInterfaceImplementation
    // caller walk) independently compute the per-member dispatch INDEX baked into the
    // SBW_<proto>_method_<name>_<idx> symbol. They MUST agree on which members participate.
    // Swift skips @objc-optional methods BEFORE bumping the index; if the C# walks bump the
    // index for the optional member they reference SBW_<proto>_method_<req>_<N+1> while Swift
    // only ever exported SBW_<proto>_method_<req>_<N> — a symbol that isn't in the binary, so
    // the existential caller dies with EntryPointNotFoundException at runtime. These tests pin
    // the cross-walk parity through the shared eligibility predicates.

    [Fact]
    public void EmitProxyClass_ObjCOptionalMethod_DoesNotDriftRequiredMethodDispatchIndex()
    {
        // Member order: required `alpha` (idx 0), @objc-optional `beta` (skipped both sides),
        // required `gamma`. Swift assigns gamma idx 1 (beta consumes no index). The C# proxy
        // must reference SBW_..._method_gamma_1 — NOT _gamma_2 — and must not reference the
        // optional `beta` at all (Swift never exports it).
        var protocol = CreateSimpleProtocol("WitnessMethodParity");

        var alpha = CreateMethodDecl("alpha");
        var beta = CreateMethodDecl("beta");
        beta.IsObjCOptional = true;
        var gamma = CreateMethodDecl("gamma");

        protocol.Methods.Add(alpha);
        protocol.Methods.Add(beta);
        protocol.Methods.Add(gamma);

        var output = EmitProxyClass(protocol);

        // Positive control: the harness really does emit forward-dispatch method symbols.
        Assert.Contains("SBW_WitnessMethodParity_method_alpha_0", output);

        // Core fix: gamma keeps the index Swift gave it (1), because the optional method
        // between them consumes no index on either side.
        Assert.Contains("SBW_WitnessMethodParity_method_gamma_1", output);
        Assert.DoesNotContain("SBW_WitnessMethodParity_method_gamma_2", output);

        // The @objc-optional method participates in NO forward dispatch (Swift skips it), so the
        // proxy must not declare or call a symbol the wrapper never exported.
        Assert.DoesNotContain("SBW_WitnessMethodParity_method_beta_", output);
    }

    [Fact]
    public void EmitProxyClass_ObjCOptionalAndCustomActorProperties_NotWitnessDispatched()
    {
        // The Swift wrapper skips @objc-optional properties AND custom-actor-isolated (non-main)
        // properties from witness dispatch. The C# proxy walks must mirror that exactly: emit no
        // SBW getter P/Invoke and no call site for those properties, so nothing references a
        // symbol the wrapper never exported. A normal required property is the positive control.
        RegisterSwiftInt32();
        var protocol = CreateSimpleProtocol("WitnessPropertyParity");

        protocol.Properties.Add(CreateInt32Getter("delta"));                         // required
        protocol.Properties.Add(CreateInt32Getter("epsilon", isObjCOptional: true)); // @objc optional
        protocol.Properties.Add(CreateInt32Getter("zeta", isCustomActorIsolated: true)); // custom actor

        var output = EmitProxyClass(protocol);

        // Positive control: a plain required blittable property IS witness-dispatched.
        Assert.Contains("SBW_WitnessPropertyParity_get_delta_0", output);

        // @objc-optional and custom-actor properties are skipped by the Swift wrapper, so the
        // proxy must not reference their (non-existent) getter symbols.
        Assert.DoesNotContain("SBW_WitnessPropertyParity_get_epsilon_", output);
        Assert.DoesNotContain("SBW_WitnessPropertyParity_get_zeta_", output);
    }

    private static PropertyDecl CreateInt32Getter(string name, bool isObjCOptional = false, bool isCustomActorIsolated = false)
    {
        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
            IsStatic = false,
            HasStorage = false,
            IsObjCOptional = isObjCOptional,
            IsActorIsolated = isCustomActorIsolated,
            IsMainActorIsolated = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl($"{name}_get") }
            },
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    #endregion

    #region Always-throwing stub diagnostics (Session 11 Target 4)

    [Fact]
    public void EmitProxyClass_StaticAbstractPropertyStub_CarriesObsoleteAndEditorBrowsable()
    {
        var protocol = CreateSimpleProtocol("StaticReqProtocol");
        protocol.Properties.Add(new PropertyDecl
        {
            Name = "shared",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = true,
            HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("shared_get") }
            },
            ParentDecl = null,
            ModuleDecl = null
        });

        var output = EmitProxyClassWithStaticAbstract(protocol,
            staticAbstractPropertyNames: new HashSet<string> { "shared" });

        // The always-throwing static stub gives consumers a compile-time signal instead of only a
        // runtime throw: a non-error [Obsolete] (deprecation warning at the call site) and an
        // [EditorBrowsable(Never)] (hidden from IntelliSense), both ahead of the member.
        var obsIdx = output.IndexOf("[Obsolete(\"Static protocol members cannot be dispatched through a protocol proxy", StringComparison.Ordinal);
        Assert.True(obsIdx >= 0, "static-abstract property stub should carry an [Obsolete] deprecation signal");
        var ebIdx = output.IndexOf("EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)", obsIdx, StringComparison.Ordinal);
        var stubIdx = output.IndexOf("public static", obsIdx, StringComparison.Ordinal);
        Assert.True(ebIdx >= 0 && ebIdx < stubIdx,
            "[EditorBrowsable(Never)] should sit between the [Obsolete] and the static stub member");
        // The body still throws at runtime as a backstop.
        Assert.Contains("Static protocol members cannot be dispatched through protocol proxy types.", output);
    }

    [Fact]
    public void EmitProxyClass_StaticAbstractMethodStub_CarriesObsoleteAndEditorBrowsable()
    {
        var protocol = CreateSimpleProtocol("StaticMethodProtocol");
        var method = CreateMethodDecl("makeDefault");
        method.MethodType = MethodType.Static;
        protocol.Methods.Add(method);
        var key = ProtocolSignatureHelper.GetMethodSignatureKey(method, _typeDatabase, protocol);

        var output = EmitProxyClassWithStaticAbstract(protocol,
            staticAbstractMethodKeys: new HashSet<string> { key });

        var obsIdx = output.IndexOf("[Obsolete(\"Static protocol members cannot be dispatched through a protocol proxy", StringComparison.Ordinal);
        Assert.True(obsIdx >= 0, "static-abstract method stub should carry an [Obsolete] deprecation signal");
        var ebIdx = output.IndexOf("EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)", obsIdx, StringComparison.Ordinal);
        var stubIdx = output.IndexOf("public static", obsIdx, StringComparison.Ordinal);
        Assert.True(ebIdx >= 0 && ebIdx < stubIdx,
            "[EditorBrowsable(Never)] should precede the static method stub");
    }

    #region Existential-Layout Tripwire Tests

    // The proxy chooses its existential-container shape (2-word class-bound vs 5-word opaque) from
    // parsed ABI facts. When those facts are wrong the witness table lands in a word Swift does not
    // read, and Swift traps inside the framework on the first callback with no managed frame. The
    // wrapper reports MemoryLayout<any P>.size, so the proxy compares once — lazily, when it first
    // resolves the witness table — against the size its OWN layout choice implies.

    [Fact]
    public void EmitProxyClass_OpaqueProtocol_ChecksAgainstOpaqueExistentialSize()
    {
        var protocolDecl = CreateProtocolWithProperty("OpaqueProto", "value", hasGetter: true, hasSetter: false);
        protocolDecl.IsClassBound = false;

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("global::Swift.Runtime.ExistentialLayout.Verify(", output);
        Assert.Contains("global::Swift.Runtime.ExistentialLayout.OpaqueSize", output);
        Assert.DoesNotContain("global::Swift.Runtime.ExistentialLayout.ClassBoundSize", output);
    }

    [Fact]
    public void EmitProxyClass_ClassBoundProtocol_ChecksAgainstClassBoundExistentialSize()
    {
        var protocolDecl = CreateProtocolWithProperty("ClassBoundProto", "value", hasGetter: true, hasSetter: false);
        protocolDecl.IsClassBound = true;

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("global::Swift.Runtime.ExistentialLayout.Verify(", output);
        Assert.Contains("global::Swift.Runtime.ExistentialLayout.ClassBoundSize", output);
        Assert.DoesNotContain("global::Swift.Runtime.ExistentialLayout.OpaqueSize", output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EmitProxyClass_ExpectedSizeMatchesEmittedContainerLayout(bool isClassBound)
    {
        // The expected size and the container the proxy actually fills must come from the same
        // decision. The class-bound arm writes the witness table into Payload1 (word 1 of 2); the
        // opaque arm writes it into the container's last word and stamps ObjectMetadata. Whichever
        // container is emitted, the size checked against must be the one that shape implies.
        var protocolDecl = CreateProtocolWithProperty("LayoutProto", "value", hasGetter: true, hasSetter: false);
        protocolDecl.IsClassBound = isClassBound;

        var output = EmitProxyClass(protocolDecl);

        var wroteClassBoundContainer =
            output.Contains("_swiftContainer.Payload1 = (IntPtr)ProtocolWitnessTableHandle", StringComparison.Ordinal);
        var wroteOpaqueContainer =
            output.Contains("_swiftContainer.ObjectMetadata = s_everyProtocolMetadata", StringComparison.Ordinal);
        Assert.True(wroteClassBoundContainer ^ wroteOpaqueContainer,
            "the proxy should build exactly one of the two existential container shapes");

        var expected = wroteClassBoundContainer
            ? "global::Swift.Runtime.ExistentialLayout.ClassBoundSize"
            : "global::Swift.Runtime.ExistentialLayout.OpaqueSize";
        Assert.Contains(expected, output);
    }

    [Fact]
    public void EmitProxyClass_LayoutCheckRunsLazilyFromWitnessTableHandle()
    {
        // Lazy, once, and only when the witness table is first resolved: a proxy that never touches
        // its witness table (every unit test that constructs one without the native library loaded)
        // must not call into Swift at all.
        var protocolDecl = CreateProtocolWithProperty("LazyProto", "value", hasGetter: true, hasSetter: false);

        var output = EmitProxyClass(protocolDecl);

        var handleIdx = output.IndexOf("public static IntPtr ProtocolWitnessTableHandle", StringComparison.Ordinal);
        Assert.True(handleIdx >= 0, "proxy should expose ProtocolWitnessTableHandle");
        var guardIdx = output.IndexOf("if (_protocolWitnessTable == IntPtr.Zero)", handleIdx, StringComparison.Ordinal);
        var callIdx = output.IndexOf("VerifyExistentialLayout();", handleIdx, StringComparison.Ordinal);
        var assignIdx = output.IndexOf("_protocolWitnessTable = GetWitnessTableFromSwift();", handleIdx, StringComparison.Ordinal);
        Assert.True(guardIdx >= 0 && callIdx > guardIdx && assignIdx > callIdx,
            "the layout check should run inside the null-handle guard, before the handle is cached");
    }

    [Fact]
    public void EmitProxyClass_MissingSizeAccessor_FailsClosed()
    {
        // A wrapper too old to export the accessor cannot confirm the layout. Swallowing the
        // EntryPointNotFoundException would silently restore the crash this check exists to prevent.
        var protocolDecl = CreateProtocolWithProperty("FailClosedProto", "value", hasGetter: true, hasSetter: false);

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("catch (global::System.EntryPointNotFoundException", output);
        Assert.Contains("global::Swift.Runtime.ExistentialLayout.MissingSizeAccessor(\"FailClosedProto\"", output);
    }

    [Fact]
    public void EmitProxyClass_DeclaresExistentialSizeEntryPointBesideWitnessGetter()
    {
        var protocolDecl = CreateProtocolWithProperty("EntryPointProto", "value", hasGetter: true, hasSetter: false);

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("Get_EveryProtocol_EntryPointProto_ExistentialSize", output);
        Assert.Contains("GetExistentialSize", output);
    }

    #endregion

    private string EmitProxyClassWithStaticAbstract(
        ProtocolDecl protocolDecl,
        HashSet<string> staticAbstractPropertyNames = null,
        HashSet<string> staticAbstractMethodKeys = null)
    {
        var stringWriter = new StringWriter();
        var writer = new CSharpWriter(stringWriter);
        _emitter.EmitProxyClass(
            writer, protocolDecl,
            staticAbstractPropertyNames: staticAbstractPropertyNames,
            staticAbstractMethodKeys: staticAbstractMethodKeys);
        return stringWriter.ToString();
    }

    #endregion

    #region Codable-refining protocols

    private static ProtocolDecl Refining(string name, params string[] parents)
    {
        var protocol = CreateSimpleProtocol(name);
        protocol.InheritedProtocols.AddRange(parents.Select(parent => new NamedTypeSpec(parent)));
        return protocol;
    }

    [Fact]
    public void RefinesStdlibCodingProtocol_FollowsEveryInheritanceEdge()
    {
        var none = new List<ProtocolDecl>();
        Assert.True(EveryProtocolEmitter.RefinesStdlibCodingProtocol(Refining("A", "Swift.Encodable"), none));
        Assert.True(EveryProtocolEmitter.RefinesStdlibCodingProtocol(Refining("B", "Swift.Decodable"), none));
        Assert.True(EveryProtocolEmitter.RefinesStdlibCodingProtocol(Refining("C", "Codable"), none));
        Assert.False(EveryProtocolEmitter.RefinesStdlibCodingProtocol(Refining("D", "Swift.Hashable"), none));

        var fromSignature = CreateSimpleProtocol("E");
        fromSignature.GenericSignature = "<Self : Swift.Encodable>";
        Assert.True(EveryProtocolEmitter.RefinesStdlibCodingProtocol(fromSignature, none));
        Assert.True(EveryProtocolEmitter.InheritsUnsatisfiedStdlibProtocol(fromSignature, none));

        // Through a parent the module declares.
        var parent = Refining("Parent", "Swift.Encodable");
        var child = Refining("Child", "TestModule.Parent");
        Assert.True(EveryProtocolEmitter.RefinesStdlibCodingProtocol(child, new List<ProtocolDecl> { parent, child }));

        // A module's own protocol that happens to be named Encodable is not the standard library's.
        var lookalike = CreateSimpleProtocol("Encodable");
        var user = Refining("User", "Encodable");
        Assert.False(EveryProtocolEmitter.RefinesStdlibCodingProtocol(user, new List<ProtocolDecl> { lookalike, user }));
    }

    [Fact]
    public void EmitProxyClass_ReadOnlyCodableRefiningProtocol_RefusesACSharpImplementationAndWrapsSwiftValues()
    {
        // ModuleHandler marks a Codable-refining protocol read-only; its proxy then refuses a C#
        // implementation before anything is allocated and still wraps a Swift-vended value.
        var protocol = Refining("Identified", "Swift.Decodable", "Swift.Encodable");
        var context = new ModuleEmissionContext();
        context.MarkReadOnlyProxy(protocol);
        var emitter = new ProtocolProxyEmitter(_typeDatabase, NullLogger.Instance, "TestModule", context);

        var stringWriter = new StringWriter();
        emitter.EmitProxyClass(new CSharpWriter(stringWriter), protocol);
        var output = stringWriter.ToString();

        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(output,
            "Cannot create a Swift-backed proxy from a C# implementation of 'IIdentified'").Count);
        Assert.DoesNotContain("_everyProtocolHandle = NativeMethods.CreateEveryProtocol();", output);
        Assert.Matches(@"public (unsafe )?IdentifiedProxy\((global::Swift\.Runtime\.)?ExistentialContainer1 container", output);
    }

    #endregion

    #region Helper Methods

    private string EmitProxyClass(ProtocolDecl protocolDecl)
    {
        var stringWriter = new StringWriter();
        var writer = new CSharpWriter(stringWriter);
        _emitter.EmitProxyClass(writer, protocolDecl);
        return stringWriter.ToString();
    }

    // Emits under an ambient report session so the SB0003 sites' degraded-member rows are
    // observable. The session is always torn down, otherwise a failing assertion would leak
    // the AsyncLocal into whichever test the runner schedules next on this thread.
    private string EmitProxyClassCapturingReport(ProtocolDecl protocolDecl, out BindingReport report)
    {
        ReportCollector.Start(new ModuleDecl
        {
            Name = "TestModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        });
        try
        {
            var output = EmitProxyClass(protocolDecl);
            var completed = ReportCollector.Complete();
            Assert.NotNull(completed);
            report = completed!;
            return output;
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    // Returns the brace-matched body of the method whose signature begins with
    // <paramref name="signaturePrefix"/>. Boundary-matching on the next attribute is
    // unreliable because emitted comments can contain the attribute text verbatim
    // (e.g. "... propagate across the [UnmanagedCallersOnly] boundary ...").
    private static string ExtractMethodBody(string source, string signaturePrefix)
    {
        var start = source.IndexOf(signaturePrefix, StringComparison.Ordinal);
        Assert.True(start >= 0, $"expected a method matching '{signaturePrefix}'");
        var open = source.IndexOf('{', start);
        Assert.True(open >= 0, $"no method body found for '{signaturePrefix}'");
        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0)
                return source.Substring(start, i - start + 1);
        }
        throw new Xunit.Sdk.XunitException($"unbalanced braces in method body for '{signaturePrefix}'");
    }

    private string EmitProxyClassWithSkips(
        ProtocolDecl protocolDecl,
        HashSet<string> closureSkippedMethodKeys = null,
        HashSet<string> closureSkippedPropertyNames = null,
        HashSet<string> skippedMethodKeys = null,
        HashSet<string> skippedPropertyNames = null)
    {
        var stringWriter = new StringWriter();
        var writer = new CSharpWriter(stringWriter);
        _emitter.EmitProxyClass(
            writer, protocolDecl,
            skippedMethodKeys: skippedMethodKeys,
            skippedPropertyNames: skippedPropertyNames,
            closureSkippedMethodKeys: closureSkippedMethodKeys,
            closureSkippedPropertyNames: closureSkippedPropertyNames);
        return stringWriter.ToString();
    }

    // ---- Sibling-fan-out receiver harness (Design B2) --------------------------------
    //
    // The sibling-fan-out path is reached after every candidate-interface lookup misses. Both it
    // and the canonical no-sibling path resolve the impl from ProxyLifetimeTracker and FailFast on
    // an all-miss (Finding 14(b) — see EmitProxyClass_SiblingFanoutAllMiss_*_FailFasts and
    // ReceiverGuardsAgainstDeadImpl); neither fabricates a carrier-sized fallback buffer anymore.
    // These helpers seed a one-entry sibling map (a distinct dummy sibling protocol) keyed exactly
    // as the receiver looks it up, so emission takes the fan-out path: the primary + sibling
    // lookup-hit blocks emit ahead of the asserted FailFast terminal.
    private string EmitProxyClassWithContext(ProtocolDecl protocolDecl, ModuleEmissionContext ctx)
    {
        var emitter = new ProtocolProxyEmitter(_typeDatabase, NullLogger.Instance, "TestModule", ctx);
        var stringWriter = new StringWriter();
        var writer = new CSharpWriter(stringWriter);
        emitter.EmitProxyClass(writer, protocolDecl);
        return stringWriter.ToString();
    }

    private string EmitProxyClassWithPropertySibling(ProtocolDecl protocolDecl, string propertyName, bool siblingHasSetter = false)
    {
        var ctx = new ModuleEmissionContext();
        ctx.SetSiblingPropertyFallbacks(
            new Dictionary<(string ProtoQName, string PropertyName), IReadOnlyList<ModuleEmissionContext.SiblingPropertyFallback>>
            {
                [(EveryProtocolEmitter.GetProtocolFallbackKey(protocolDecl), propertyName)] =
                    new[] { new ModuleEmissionContext.SiblingPropertyFallback(CreateSimpleProtocol("SiblingFallbackProto"), siblingHasSetter) }
            });
        return EmitProxyClassWithContext(protocolDecl, ctx);
    }

    private string EmitProxyClassWithMethodSibling(ProtocolDecl protocolDecl, MethodDecl method)
    {
        var ctx = new ModuleEmissionContext();
        ctx.SetSiblingMethodFallbacks(
            new Dictionary<(string ProtoQName, string MethodKey), IReadOnlyList<ModuleEmissionContext.SiblingMethodFallback>>
            {
                [(EveryProtocolEmitter.GetProtocolFallbackKey(protocolDecl), EveryProtocolEmitter.GetMethodSiblingMapKey(method))] =
                    new[] { new ModuleEmissionContext.SiblingMethodFallback(CreateSimpleProtocol("SiblingFallbackProto")) }
            });
        return EmitProxyClassWithContext(protocolDecl, ctx);
    }

    private string EmitProxyClassWithSubscriptSibling(ProtocolDecl protocolDecl, SubscriptDecl subscript, int index)
    {
        var ctx = new ModuleEmissionContext();
        // Mirror the receiver's key shape (ProtocolProxyEmitter.Receivers.cs): the literal
        // "subscript_{index}(" + comma-joined index-param Swift type strings + ")".
        var subscriptKey = $"subscript_{index}(" +
            string.Join(",", subscript.IndexParameters.Select(p => p.SwiftTypeSpec?.ToString() ?? "")) + ")";
        ctx.SetSiblingSubscriptFallbacks(
            new Dictionary<(string ProtoQName, string SubscriptKey), IReadOnlyList<ModuleEmissionContext.SiblingSubscriptFallback>>
            {
                [(EveryProtocolEmitter.GetProtocolFallbackKey(protocolDecl), subscriptKey)] =
                    new[] { new ModuleEmissionContext.SiblingSubscriptFallback(CreateSimpleProtocol("SiblingFallbackProto"), index, false) }
            });
        return EmitProxyClassWithContext(protocolDecl, ctx);
    }

    private static ProtocolDecl CreateSimpleProtocol(string name)
    {
        return new ProtocolDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}P",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            AssociatedTypes = new List<AssociatedTypeDecl>(),
            InheritedProtocols = new List<NamedTypeSpec>(),
            HasSelfRequirement = false,
            IsClassBound = false,
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    private ProtocolDecl CreateProtocolWithProperty(string name, string propertyName, bool hasGetter, bool hasSetter)
    {
        return CreateProtocolWithProperty(name, propertyName, hasGetter, hasSetter, new NamedTypeSpec("Swift.Int"));
    }

    private ProtocolDecl CreateProtocolWithProperty(string name, string propertyName, bool hasGetter, bool hasSetter, TypeSpec typeSpec)
    {
        var protocol = CreateSimpleProtocol(name);

        var getterMethod = CreateMethodDecl($"{propertyName}_get");
        var setterMethod = CreateMethodDecl($"{propertyName}_set");

        var accessors = new List<AccessorDecl>();
        if (hasGetter)
            accessors.Add(new GetAccessorDecl { Method = getterMethod });
        if (hasSetter)
            accessors.Add(new SetAccessorDecl { Method = setterMethod });

        protocol.Properties.Add(new PropertyDecl
        {
            Name = propertyName,
            SwiftTypeSpec = typeSpec,
            IsStatic = false,
            HasStorage = false,
            Accessors = accessors,
            ParentDecl = null,
            ModuleDecl = null
        });

        return protocol;
    }

    private ProtocolDecl CreateProtocolWithMethod(string name, string methodName)
    {
        var protocol = CreateSimpleProtocol(name);

        protocol.Methods.Add(CreateMethodDecl(methodName));

        return protocol;
    }

    private static MethodDecl CreateMethodDecl(string name)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    Name = "",
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static ArgumentDecl CreateClosureParameter(string name, params TypeSpec[] arguments)
    {
        var closure = new ClosureTypeSpec(new TupleTypeSpec(arguments.ToList()), TupleTypeSpec.Empty);
        closure.Attributes.Add(new TypeSpecAttribute("escaping"));
        return new ArgumentDecl
        {
            Name = name,
            PrivateName = name,
            SwiftTypeSpec = closure,
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    /// <summary>
    /// Registers Swift.String → Swift.SwiftString in the test TypeDatabase so the
    /// projected C# property type is SwiftString and String dispatch is enabled.
    /// </summary>
    private void RegisterSwiftString()
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("Swift.String"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSSWsMA",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            })
        });
    }

    /// <summary>
    /// Registers a frozen struct with an explicit ABI field layout — the recursively flattened,
    /// comma-separated per-field classification the parser computes and persists (<c>i</c>/<c>f</c>/
    /// <c>b</c>/<c>p</c> plus a byte width). Passing <c>null</c> models the parser declining to
    /// classify some field, which is how an unmodellable aggregate reaches the emitter.
    /// </summary>
    private void RegisterFrozenStruct(string moduleQualifiedName, string abiFieldLayout)
    {
        var lastDot = moduleQualifiedName.LastIndexOf('.');
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName(moduleQualifiedName), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(
                    moduleQualifiedName.Substring(0, lastDot), moduleQualifiedName.Substring(lastDot + 1)),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(moduleQualifiedName),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
                AbiFieldLayout = abiFieldLayout
            })
        });
    }

    /// <summary>
    /// Registers Swift.Int32 → int in the test TypeDatabase so the
    /// projected C# type is blittable (int) and dispatch is enabled.
    /// </summary>
    private void RegisterSwiftInt32()
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("Swift.Int32"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Int32"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            })
        });
    }

    // Builds a blittable-primitive Swift.Int32 value entry for a MethodDecl.CSSignature
    // (CSSignature[0] is the return type; [1..] are value params). Used to shape async
    // fixtures on/off the real-async-witness predicate (EveryProtocolEmitter.EmitsRealAsyncWitness).
    private static ArgumentDecl Int32Arg() => new()
    {
        Name = string.Empty,
        PrivateName = string.Empty,
        SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = null
    };

    // An `inout Swift.Int32` parameter. An async requirement taking one keeps the synchronous
    // (blocking) reverse-dispatch witness, since its write-back cannot land after the call suspends.
    private static ArgumentDecl Int32InOutArg()
    {
        var spec = new NamedTypeSpec("Swift.Int32") { IsInOut = true };
        return new ArgumentDecl
        {
            Name = string.Empty,
            PrivateName = string.Empty,
            SwiftTypeSpec = spec,
            IsInOut = true,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    /// <summary>
    /// Registers Swift.Int → nint in the test TypeDatabase.
    /// Uses CSharpTypeName.NIntType (FullyQualifiedName = "nint") to match
    /// the real Swift type database. F1 narrowing converts property type to int.
    /// </summary>
    private void RegisterSwiftInt()
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("Swift.Int"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            })
        });
    }

    /// <summary>
    /// Registers Swift.UInt → nuint in the test TypeDatabase.
    /// Uses CSharpTypeName.NUIntType (FullyQualifiedName = "nuint") to match
    /// the real Swift type database. F1 narrowing converts property type to uint.
    /// </summary>
    private void RegisterSwiftUInt()
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("Swift.UInt"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NUIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.UInt"),
                MetadataAccessor = "$sSuMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            })
        });
    }

    private void RegisterClass(string name)
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", name),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class
            })
        });
    }

    private void RegisterObjCRootedClass(string name)
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", name),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.ObjCRooted,
                Kind = TypeRecordKind.Class
            })
        });
    }

    private void RegisterNonFrozenStruct(string name)
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", name),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Struct
            })
        });
    }

    private void RegisterNativeRemappedClass(string name, string nativeTypeName)
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", name),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class,
                NativeTypeName = CSharpTypeName.FromNamespaceAndName(
                    nativeTypeName.Contains('.') ? nativeTypeName[..nativeTypeName.LastIndexOf('.')] : "",
                    nativeTypeName.Contains('.') ? nativeTypeName[(nativeTypeName.LastIndexOf('.') + 1)..] : nativeTypeName)
            })
        });
    }

    // A frozen struct with no memory-managed fields — projects as BlittableProjection, i.e. a
    // C# VALUE type, which is what makes it the interesting inner for an Optional receiver read.
    private void RegisterFrozenBlittableStruct(string name)
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", name),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            })
        });
    }

    private void RegisterFrozenRefFieldStruct(string name)
    {
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", name),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
                MetadataAccessor = "$sMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct
            })
        });
    }

    #endregion

    #region ClassReturn / StructReturn C# Emission Tests

    [Fact]
    public void EmitProxyClass_ClassMethodResultAdoptsPointerAndReleasesOnFailure()
    {
        // ClassReturn catch block must release the retained Swift object
        RegisterClass("ResponseAPDU");
        var protocolDecl = CreateSimpleProtocol("CardChannel");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "transmit",
            MangledName = "$stransmit",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.ResponseAPDU"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Direct MarshalFromSwift — no buffer classPayload allocation/free

        Assert.Contains("Arc.Release(resultPtr)", output);
        Assert.DoesNotContain("classPayload", output);
        Assert.Contains("MarshalFromSwift", output);

        Assert.Contains("Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<TestModule.ResponseAPDU>", output);

        Assert.Contains("partial IntPtr SBW_CardChannel_method_transmit_0", output);
        // No free function (SafeHandle handles ARC release)
        Assert.DoesNotContain("SBW_CardChannel_free_method_transmit_0", output);
    }

    [Fact]
    public void EmitProxyClass_ClassPropertyResultAdoptsPointerAndReleasesOnFailure()
    {
        // ClassReturn: direct MarshalFromSwift — no buffer allocation needed.
        // Arc.Release in catch prevents leaks if MarshalFromSwift throws.
        RegisterClass("ResponseAPDU");
        var protocolDecl = CreateProtocolWithProperty("CardChannel", "lastResponse",
            hasGetter: true, hasSetter: false, new NamedTypeSpec("TestModule.ResponseAPDU"));

        var output = EmitProxyClass(protocolDecl);

        // No classPayload buffer — direct MarshalFromSwift

        Assert.DoesNotContain("classPayload", output);
        Assert.Contains("MarshalFromSwift", output);
        // SafeHandle adopts the retain on success. Use a root-qualified Arc.Release in the catch
        // so a binding's own Arc type cannot shadow it.
        Assert.Contains("catch { global::Swift.Runtime.Arc.Release(resultPtr); throw; }", output);

        Assert.Contains("Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<TestModule.ResponseAPDU>", output);
        // Should NOT be marked as SB0003
        Assert.DoesNotContain("DiagnosticId = \"SB0003\"", output);

        Assert.Contains("SBW_CardChannel_get_lastResponse_0", output);
    }

    [Fact]
    public void EmitProxyClass_NonFrozenStructResultUsesIndirectBufferAndCleansUpOnFailure()
    {
        // Non-frozen struct: SafeHandle takes buffer ownership, catch-only cleanup
        RegisterNonFrozenStruct("CardStatus");
        var protocolDecl = CreateSimpleProtocol("Card");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "getStatus",
            MangledName = "$sgetStatus",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.CardStatus"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("SwiftIndirectResult", output);
        Assert.Contains("catch { NativeMemory.Free((void*)buffer); throw; }", output);
        Assert.DoesNotContain("finally { NativeMemory.Free((void*)buffer); }", output);

        Assert.Contains("SwiftObjectHelper<TestModule.CardStatus>.GetTypeMetadata()", output);
        Assert.Contains("Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<TestModule.CardStatus>", output);

        Assert.Contains("partial void SBW_Card_method_getStatus_0", output);
        Assert.Contains("IntPtr resultBuf", output);
        // No free function (SafeHandle owns buffer)
        Assert.DoesNotContain("SBW_Card_free_method_getStatus_0", output);
    }

    [Fact]
    public void EmitProxyClass_StructReturnProperty_FrozenRefFields_UsesFinallyNotCatch()
    {
        // Frozen+RefFields: NewFromPayload copies to new buffer, original must be freed on success
        RegisterFrozenRefFieldStruct("BufferedData");
        var protocolDecl = CreateProtocolWithProperty("DataSource", "data",
            hasGetter: true, hasSetter: false, new NamedTypeSpec("TestModule.BufferedData"));

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("finally { NativeMemory.Free((void*)buffer); }", output);
        Assert.DoesNotContain("catch { NativeMemory.Free((void*)buffer); throw; }", output);
    }

    [Fact]
    public void EmitProxyClass_ThrowingClassReturn_ChecksResultPtrZero()
    {
        // Throwing class return: check resultPtr == IntPtr.Zero for error
        RegisterClass("ResponseAPDU");
        var protocolDecl = CreateSimpleProtocol("CardChannel");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "tryTransmit",
            MangledName = "$stryTransmit",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.ResponseAPDU"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = true, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("resultPtr == IntPtr.Zero", output);
        Assert.Contains("ThrowSwiftError", output);
        Assert.Contains("Arc.Release(resultPtr)", output);
    }

    [Fact]
    public void EmitProxyClass_ThrowingStructReturn_ChecksErrorOutNonZero()
    {
        // Throwing struct return: check errorOut != IntPtr.Zero for error
        RegisterNonFrozenStruct("CardStatus");
        var protocolDecl = CreateSimpleProtocol("Card");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "tryGetStatus",
            MangledName = "$stryGetStatus",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.CardStatus"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = true, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("errorOut != IntPtr.Zero", output);
        Assert.Contains("ThrowSwiftError", output);
        Assert.Contains("SwiftIndirectResult", output);
    }

    #endregion

    #region Class/Struct Param Dispatch Tests

    [Fact]
    public void EmitProxyClass_ClassParam_EmitsPayloadDangerousGetHandle()
    {
        RegisterClass("MPIMap");
        var protocolDecl = CreateSimpleProtocol("MapDelegate");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "onMapChanged",
            MangledName = "$sonMapChanged",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null },
                new() { Name = "map", PrivateName = "map",
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.MPIMap"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains(".Payload.DangerousGetHandle()", output);
        Assert.DoesNotContain("DiagnosticId = \"SB0003\"", output);
    }

    [Fact]
    public void EmitProxyClass_StructParam_EmitsPayloadDangerousGetHandle()
    {
        RegisterNonFrozenStruct("CardStatus");
        var protocolDecl = CreateSimpleProtocol("StatusDelegate");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "onStatus",
            MangledName = "$sonStatus",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null },
                new() { Name = "status", PrivateName = "status",
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.CardStatus"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains(".Payload.DangerousGetHandle()", output);
        Assert.DoesNotContain("DiagnosticId = \"SB0003\"", output);
    }

    [Fact]
    public void EmitProxyClass_MixedParams_StringClassBlittable_CorrectMarshalling()
    {
        RegisterSwiftString();
        RegisterClass("Config");
        RegisterSwiftInt32();
        var protocolDecl = CreateSimpleProtocol("Handler");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "configure",
            MangledName = "$sconfigure",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null },
                new() { Name = "name", PrivateName = "name",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null },
                new() { Name = "config", PrivateName = "config",
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.Config"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null },
                new() { Name = "count", PrivateName = "count",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // String: UTF-8 encoding
        Assert.Contains("System.Text.Encoding.UTF8.GetBytes", output);
        // Class: SafeHandle payload
        Assert.Contains("config.Payload.DangerousGetHandle()", output);
        // Blittable: simple copy
        Assert.Contains("var arg2Slice = count", output);
        // All dispatched, no SB0003 attribute
        Assert.DoesNotContain("DiagnosticId = \"SB0003\"", output);
    }

    [Fact]
    public void EmitProxyClass_ClassReturnMethodWithClassParam_BothDispatch()
    {
        // Method with class return AND class param should both dispatch correctly
        RegisterClass("ResponseAPDU");
        RegisterClass("CommandAPDU");
        var protocolDecl = CreateSimpleProtocol("CardChannel");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "transmit",
            MangledName = "$stransmit",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.ResponseAPDU"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null },
                new() { Name = "command", PrivateName = "command",
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.CommandAPDU"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Class param marshalled via Payload
        Assert.Contains(".Payload.DangerousGetHandle()", output);
        // Class return via SwiftMarshal
        Assert.Contains("SwiftMarshal.MarshalFromSwift<TestModule.ResponseAPDU>", output);
        // No SB0003
        Assert.DoesNotContain("DiagnosticId = \"SB0003\"", output);
    }

    [Fact]
    public void EmitProxyClass_NativeRemappedClassParam_NotDispatchedAsClassParam()
    {
        // Regression test for Finding 2: native-remapped classes (e.g., Foundation.URL → NSUrl)
        // should NOT be treated as dispatchable class params because they use different
        // marshalling (FromX/ToX) and don't have .Payload.
        RegisterNativeRemappedClass("NativeUrl", "Foundation.NSUrl");
        var protocolDecl = CreateSimpleProtocol("UrlHandler");
        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "handleUrl",
            MangledName = "$shandleUrl",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null },
                new() { Name = "url", PrivateName = "url",
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.NativeUrl"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Native-remapped param should NOT be dispatched via .Payload.DangerousGetHandle()
        Assert.DoesNotContain(".Payload.DangerousGetHandle()", output);
        // Should be SB0003 since native-remapped is not dispatchable
        Assert.Contains("DiagnosticId = \"SB0003\"", output);
    }

    #endregion

    #region BoundGenericReturn (F4) Tests

    [Fact]
    public void EmitProxyClass_ArrayResultProjectsTheCollectionReturnedByTheWitness()
    {
        RegisterSwiftString();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        RegisterProtocol("TestProtocol");

        var arrayType = new NamedTypeSpec("Swift.Array");
        arrayType.GenericParameters.Add(new NamedTypeSpec("Swift.String"));

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "getItems",
            MangledName = "$sgetItems",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = "", PrivateName = "",
                    SwiftTypeSpec = arrayType,
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Should contain MarshalFromSwift with SwiftArray container type

        Assert.Contains("SwiftMarshal.MarshalFromSwift<SwiftArray<SwiftString>>(resultPtr)", output);
        // Should contain AsProjected conversion
        Assert.Contains(".AsProjected(", output);
        // Should NOT have NotSupportedException for this method
        Assert.DoesNotContain("Cannot call method 'GetItems'", output);
        Assert.Contains("SBW_TestProtocol_method_getItems_0", output);
        Assert.Contains("SBW_TestProtocol_free_method_getItems_0", output);
    }

    [Fact]
    public void EmitProxyClass_DictionaryReturnMethod_EmitsMarshalFromSwift()
    {
        RegisterSwiftString();
        RegisterSwiftInt();
        RegisterSwiftDictionary();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        RegisterProtocol("TestProtocol");

        var dictType = new NamedTypeSpec("Swift.Dictionary");
        dictType.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        dictType.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "getMap",
            MangledName = "$sgetMap",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = "", PrivateName = "",
                    SwiftTypeSpec = dictType,
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Should contain MarshalFromSwift with SwiftDictionary container type
        Assert.Contains("SwiftMarshal.MarshalFromSwift<SwiftDictionary<SwiftString, nint>>(resultPtr)", output);
        // Should contain free function P/Invoke
        Assert.Contains("SBW_TestProtocol_free_method_getMap_0", output);
    }

    [Fact]
    public void EmitProxyClass_SetReturnMethod_EmitsMarshalFromSwift()
    {
        RegisterSwiftInt32();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        RegisterProtocol("TestProtocol");

        var setType = new NamedTypeSpec("Swift.Set");
        setType.GenericParameters.Add(new NamedTypeSpec("Swift.Int32"));

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "getIds",
            MangledName = "$sgetIds",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = "", PrivateName = "",
                    SwiftTypeSpec = setType,
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Should contain MarshalFromSwift with SwiftSet container type
        Assert.Contains("SwiftMarshal.MarshalFromSwift<SwiftSet<int>>(resultPtr)", output);
        // Should contain free function P/Invoke
        Assert.Contains("SBW_TestProtocol_free_method_getIds_0", output);
    }

    [Fact]
    public void EmitProxyClass_ThrowingCollectionReturn_EmitsErrorHandling()
    {
        RegisterSwiftString();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        RegisterProtocol("TestProtocol");

        var arrayType = new NamedTypeSpec("Swift.Array");
        arrayType.GenericParameters.Add(new NamedTypeSpec("Swift.String"));

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "fetchItems",
            MangledName = "$sfetchItems",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = "", PrivateName = "",
                    SwiftTypeSpec = arrayType,
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = true, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Should contain error handling pattern
        Assert.Contains("resultPtr == IntPtr.Zero", output);
        Assert.Contains("SBW_GetErrorDescription", output);
        Assert.Contains("ThrowSwiftError", output);
    }

    [Fact]
    public void EmitProxyClass_CollectionPropertyGetter_EmitsDispatch()
    {
        RegisterSwiftString();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        RegisterProtocol("TestProtocol");

        var arrayType = new NamedTypeSpec("Swift.Array");
        arrayType.GenericParameters.Add(new NamedTypeSpec("Swift.String"));

        protocolDecl.Properties.Add(new PropertyDecl
        {
            Name = "items",
            SwiftTypeSpec = arrayType,
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("items_get") }
            },
            ParentDecl = null,
            ModuleDecl = null
        });

        var output = EmitProxyClass(protocolDecl);

        // Should dispatch to Swift, not throw NotSupportedException
        Assert.Contains("SBW_TestProtocol_get_items_0", output);
        Assert.Contains("SwiftMarshal.MarshalFromSwift<SwiftArray<SwiftString>>(resultPtr)", output);
        // Should have free function call
        Assert.Contains("SBW_TestProtocol_free_get_items_0", output);
    }

    // ---- ObjC-bridgeable-element containers: whole-container NS* bridge (design b) ----------
    //
    // When a witness-dispatched collection's ELEMENT is ObjC-bridgeable (e.g. Set<Foundation.URL>,
    // where URL bridges to NSUrl — the exact shape a real-world ObjC SDK's Set<LoggingBehavior> took once
    // its NS_TYPED_ENUM typedef synthesized an ObjCBridgeable record), the container crosses the
    // boundary as one NS* collection pointer at +1, NOT as a native Swift container box. The proxy
    // must read it via the NS bridge (GetINativeObject/ArrayFromHandleFunc with ownership adoption)
    // and emit NO free P/Invoke — the design-a free path emitted a malformed empty first argument
    // to the bridge call (the original CS0839). These mirror the three design-a tests directly above
    // (Swift.String/Swift.Int32 elements), which DO emit the free function.

    [Fact]
    public void EmitProxyClass_ObjCBridgeableSetPropertyGetter_EmitsWholeContainerBridgeNoFree()
    {
        RegisterObjCBridgeableType("Foundation.URL", "Foundation.NSUrl");
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        RegisterProtocol("TestProtocol");

        var setType = new NamedTypeSpec("Swift.Set");
        setType.GenericParameters.Add(new NamedTypeSpec("Foundation.URL"));

        protocolDecl.Properties.Add(new PropertyDecl
        {
            Name = "urls",
            SwiftTypeSpec = setType,
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("urls_get") }
            },
            ParentDecl = null,
            ModuleDecl = null
        });

        var output = EmitProxyClass(protocolDecl);

        // Accessor still dispatched to Swift.
        Assert.Contains("SBW_TestProtocol_get_urls_0", output);
        // Whole-container NS bridge, adopting the +1 (owns: true).
        Assert.Contains("ObjCRuntime.Runtime.GetINativeObject<Foundation.NSSet>(resultPtr, true)", output);
        // No native Swift container box, so NO free function anywhere (extern OR body).
        Assert.DoesNotContain("SBW_TestProtocol_free_get_urls_0", output);
        // The original CS0839: a malformed empty first argument to the bridge call.
        Assert.DoesNotContain("GetINativeObject<Foundation.NSSet>(, true)", output);
        Assert.DoesNotContain("GetINativeObject<Foundation.NSSet>( , true)", output);
    }

    [Fact]
    public void EmitProxyClass_ObjCBridgeableArrayReturnMethod_EmitsWholeContainerBridgeNoFree()
    {
        RegisterObjCBridgeableType("Foundation.URL", "Foundation.NSUrl");
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        RegisterProtocol("TestProtocol");

        var arrayType = new NamedTypeSpec("Swift.Array");
        arrayType.GenericParameters.Add(new NamedTypeSpec("Foundation.URL"));

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "provideUrls",
            MangledName = "$sprovideUrls",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = "", PrivateName = "",
                    SwiftTypeSpec = arrayType,
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("SBW_TestProtocol_method_provideUrls_0", output);
        // NSArray bridge that releases the input handle (adopts the +1).
        Assert.Contains("Foundation.NSArray.ArrayFromHandleFunc<", output);
        Assert.Contains("(resultPtr, h => ObjCRuntime.Runtime.GetNSObject<", output);
        Assert.Contains("(h)!, true)", output);
        Assert.DoesNotContain("SBW_TestProtocol_free_method_provideUrls_0", output);
    }

    [Fact]
    public void EmitProxyClass_ObjCBridgeableDictionaryReturnMethod_EmitsWholeContainerBridgeNoFree()
    {
        RegisterSwiftString();
        RegisterObjCBridgeableType("Foundation.URL", "Foundation.NSUrl");
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        RegisterProtocol("TestProtocol");

        var dictType = new NamedTypeSpec("Swift.Dictionary");
        dictType.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        dictType.GenericParameters.Add(new NamedTypeSpec("Foundation.URL"));

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "provideMap",
            MangledName = "$sprovideMap",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = "", PrivateName = "",
                    SwiftTypeSpec = dictType,
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("SBW_TestProtocol_method_provideMap_0", output);
        // NSDictionary bridge, adopting the +1 (owns: true).
        Assert.Contains("ObjCRuntime.Runtime.GetINativeObject<Foundation.NSDictionary>(resultPtr, true)", output);
        Assert.DoesNotContain("SBW_TestProtocol_free_method_provideMap_0", output);
    }

    #endregion

    #region F6: SB0003 Specific Skip Reasons Tests

    [Fact]
    public void SB0003_PropertyMessage_IncludesSpecificReason()
    {
        // A property with an unsupported type should include a specific reason in SB0003
        // Use a type that is not blittable, not string, not class, not struct, not collection
        var typeSpec = new NamedTypeSpec("SomeModule.UnsupportedType");
        var protocolDecl = CreateProtocolWithProperty("TestProtocol", "weird", hasGetter: true, hasSetter: false, typeSpec);
        var output = EmitProxyClass(protocolDecl);

        // Should have the specific reason in the Obsolete message
        Assert.Contains("is not dispatchable via witness table", output);
        Assert.Contains("SB0003", output);
    }

    [Fact]
    public void SB0003_MethodMessage_IncludesSpecificReason()
    {
        // An async method should include the async-specific reason
        var protocol = CreateSimpleProtocol("AsyncProto");
        protocol.Methods.Add(new MethodDecl
        {
            Name = "fetchData",
            MangledName = "$sfetchData",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = "", PrivateName = "",
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = true, IsSynthesizedAccessor = false
        });
        var output = EmitProxyClass(protocol);

        Assert.Contains("async methods require Swift concurrency runtime", output);
        Assert.Contains("SB0003", output);
    }

    [Fact]
    public void SB0003_SubscriptMessage_SaysNotYetImplemented()
    {
        // Subscripts should have a specific "not yet implemented" reason
        var protocol = CreateSimpleProtocol("IndexableProto");
        protocol.Subscripts.Add(new SubscriptDecl
        {
            Name = "subscript",
            ReturnTypeSpec = new NamedTypeSpec("Swift.Int32"),
            IsStatic = false,
            MangledName = "$ssubscript",
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl { Method = CreateMethodDecl("subscript_get") }
            },
            IndexParameters = new List<ArgumentDecl>
            {
                new() { Name = "index", PrivateName = "index",
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            ParentDecl = null,
            ModuleDecl = null
        });
        RegisterSwiftInt32();
        var output = EmitProxyClass(protocol);

        Assert.Contains("subscript dispatch is not yet supported", output);
        Assert.Contains("SB0003", output);
    }

    #endregion

    #region Optional Existential Return (F4) Tests

    [Fact]
    public void EmitProxyClass_OptionalExistentialReturn_EmitsNullCheck()
    {
        RegisterProtocol("DataCaching");
        RegisterSwiftOptional();
        var protocolDecl = CreateSimpleProtocol("TestProtocol");
        RegisterProtocol("TestProtocol");

        var optionalExistentialType = new NamedTypeSpec("Swift.Optional");
        optionalExistentialType.GenericParameters.Add(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.DataCaching") }));

        protocolDecl.Methods.Add(new MethodDecl
        {
            Name = "findCache",
            MangledName = "$sfindCache",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { Name = "", PrivateName = "",
                    SwiftTypeSpec = optionalExistentialType,
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        var output = EmitProxyClass(protocolDecl);

        // Should have null check for optional
        Assert.Contains("resultPtr == IntPtr.Zero", output);
        Assert.Contains("return null", output);
        // Should have proxy construction when non-null
        Assert.Contains("new DataCachingProxy(container, ownsContainer: true)", output);
        // Should have free function
        Assert.Contains("SBW_TestProtocol_free_method_findCache_0", output);
    }

    #endregion

    #region P14C: Nested protocol proxy qualification

    [Fact]
    public void EmitProxyClass_NestedProtocol_QualifiesInterfaceWithParentType()
    {
        // When a protocol is nested inside a class, the proxy (emitted at module level)
        // must use the parent-qualified interface name
        var parentClass = new ClassDecl
        {
            Name = "CountryCodePickerViewController",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.CountryCodePickerViewController"),
            MangledName = "$s10TestModule33CountryCodePickerViewControllerC",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            Conformances = new List<TypeConformance>(),
            IsFinal = false,
            ParentDecl = null,
            ModuleDecl = null,
        };

        var protocol = CreateProtocolWithProperty("CellProtocol", "cellValue", hasGetter: true, hasSetter: false);
        protocol.ParentDecl = parentClass;

        var output = EmitProxyClass(protocol);

        // The interface name should be qualified with the parent class name
        Assert.Contains("CountryCodePickerViewController.ICellProtocol", output);
    }

    #endregion

    #region Covariant return forwarder (CS0738)

    [Fact]
    public void IsSwiftClassAssignableTo_DirectSubclass_ReturnsTrue()
    {
        // Property : Column — direct superclass relationship in TypeDatabase.
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("TestModule.Column"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Column"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Column"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class,
            }),
            (SwiftTypeName.FromModuleQualifiedName("TestModule.Property"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Property"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Property"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class,
                SuperclassTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Column"),
            })
        });

        var assignable = _emitter.IsSwiftClassAssignableTo(
            new NamedTypeSpec("TestModule.Property"),
            new NamedTypeSpec("TestModule.Column"));

        Assert.True(assignable);
    }

    [Fact]
    public void IsSwiftClassAssignableTo_TransitiveSubclass_ReturnsTrue()
    {
        // Leaf : Mid : Root — must walk the chain, not just the direct edge.
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("TestModule.Root"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Root"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Root"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class,
            }),
            (SwiftTypeName.FromModuleQualifiedName("TestModule.Mid"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Mid"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Mid"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class,
                SuperclassTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Root"),
            }),
            (SwiftTypeName.FromModuleQualifiedName("TestModule.Leaf"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Leaf"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Leaf"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class,
                SuperclassTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Mid"),
            })
        });

        Assert.True(_emitter.IsSwiftClassAssignableTo(
            new NamedTypeSpec("TestModule.Leaf"),
            new NamedTypeSpec("TestModule.Root")));
    }

    [Fact]
    public void IsSwiftClassAssignableTo_SameType_ReturnsTrue()
    {
        // Identical type pairs are trivially assignable — short-circuited before DB lookup
        // so this works even without a registered TypeRecord.
        Assert.True(_emitter.IsSwiftClassAssignableTo(
            new NamedTypeSpec("TestModule.Foo"),
            new NamedTypeSpec("TestModule.Foo")));
    }

    [Fact]
    public void IsSwiftClassAssignableTo_UnrelatedClasses_ReturnsFalse()
    {
        // Two root-level classes with no inheritance relationship — covariant cast
        // must NOT be considered safe.
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("TestModule.A"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "A"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.A"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class,
            }),
            (SwiftTypeName.FromModuleQualifiedName("TestModule.B"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "B"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.B"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class,
            })
        });

        Assert.False(_emitter.IsSwiftClassAssignableTo(
            new NamedTypeSpec("TestModule.A"),
            new NamedTypeSpec("TestModule.B")));
    }

    [Fact]
    public void IsSwiftClassAssignableTo_StructInsteadOfClass_ReturnsFalse()
    {
        // Struct kinds don't have C# inheritance — the forwarder cast would be invalid.
        _typeDatabase.AddOutOfModuleTypes(new[]
        {
            (SwiftTypeName.FromModuleQualifiedName("TestModule.RefinedStruct"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "RefinedStruct"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.RefinedStruct"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
            })
        });

        Assert.False(_emitter.IsSwiftClassAssignableTo(
            new NamedTypeSpec("TestModule.RefinedStruct"),
            new NamedTypeSpec("TestModule.BaseClass")));
    }

    [Fact]
    public void IsSwiftClassAssignableTo_UnregisteredRefinedType_ReturnsFalse()
    {
        // No record in TypeDatabase — the assignability check must fail closed
        // (better to surface CS0738 than to emit a forwarder that throws at runtime).
        Assert.False(_emitter.IsSwiftClassAssignableTo(
            new NamedTypeSpec("TestModule.UnknownChild"),
            new NamedTypeSpec("TestModule.UnknownParent")));
    }

    [Fact]
    public void IsSwiftClassAssignableTo_NonNamedTypeSpec_ReturnsFalse()
    {
        // Tuples, closures, and protocol compositions can't satisfy a class hierarchy cast.
        Assert.False(_emitter.IsSwiftClassAssignableTo(
            TupleTypeSpec.Empty,
            new NamedTypeSpec("TestModule.SomeClass")));
    }

    #endregion

    #region Cross-Module Parent Scaffolding (M: same-simple-name disambiguation)

    /// <summary>
    /// When a child protocol inherits two cross-module parents with the same
    /// simple name from different dependency modules, the C# scaffolding
    /// (struct names, fields, P/Invoke wrapper class, cdecl entry point) MUST
    /// disambiguate by source module. Pre-M the struct name was
    /// <c>{Name}SwiftVTable</c> with no module qualifier, so two parents named
    /// "ParentDelegate" in DepA and DepB collided on
    /// <c>ParentDelegateSwiftVTable</c> → CS0102 inside the child proxy class.
    /// </summary>
    [Fact]
    public void EmitProxyClass_CrossModuleParents_SameSimpleName_QualifiesScaffolding()
    {
        RegisterSwiftInt32();

        var depAModule = CreateCrossModuleDep("DepA");
        var depBModule = CreateCrossModuleDep("DepB");
        var parentA = CreateCrossModuleParent("ParentDelegate", "notifyA", depAModule);
        var parentB = CreateCrossModuleParent("ParentDelegate", "notifyB", depBModule);

        // The child lives in TestModule (matches _emitter._moduleName from the
        // fixture's constructor) and inherits both same-simple-name parents
        // from two different dependency modules.
        var childModule = new ModuleDecl
        {
            Name = "TestModule",
            ParentDecl = null, ModuleDecl = null,
            Properties = new(), Methods = new(), Types = new(),
            Dependencies = new(), Protocols = new(),
            DependencyProtocols = new()
            {
                ["DepA"] = new List<ProtocolDecl> { parentA },
                ["DepB"] = new List<ProtocolDecl> { parentB },
            },
        };
        var child = CreateSimpleProtocol("InheritsBothDelegate");
        child.ModuleDecl = childModule;
        child.InheritedProtocols.Add(new NamedTypeSpec("DepA.ParentDelegate"));
        child.InheritedProtocols.Add(new NamedTypeSpec("DepB.ParentDelegate"));

        var output = EmitProxyClass(child);

        // Each parent's vtable struct gets a {Module}_ prefix to avoid CS0102
        // when both parents share a simple name.
        Assert.Contains("DepA_ParentDelegateSwiftVTable", output);
        Assert.Contains("DepB_ParentDelegateSwiftVTable", output);
        Assert.Contains("DepA_ParentDelegateLocalVTable", output);
        Assert.Contains("DepB_ParentDelegateLocalVTable", output);

        // Scaffolding fields use the xm_{Module}_{Name} suffix shape.
        Assert.Contains("_swiftVTable_xm_DepA_ParentDelegate", output);
        Assert.Contains("_swiftVTable_xm_DepB_ParentDelegate", output);
        Assert.Contains("_localVTable_xm_DepA_ParentDelegate", output);
        Assert.Contains("_localVTable_xm_DepB_ParentDelegate", output);

        // Each parent's P/Invoke wrapper sits in its own per-parent nested
        // NativeMethods class so the C# method names don't collide; the cdecl
        // entry point ALSO carries the module qualifier so the wrapper-lib
        // symbol table can host both Set_vtable trampolines side-by-side.
        Assert.Contains("NativeMethods_xm_DepA_ParentDelegate", output);
        Assert.Contains("NativeMethods_xm_DepB_ParentDelegate", output);
        Assert.Contains("EntryPoint = \"SBW_SetDepA_ParentDelegate_vtable\"", output);
        Assert.Contains("EntryPoint = \"SBW_SetDepB_ParentDelegate_vtable\"", output);

        // The UNQUALIFIED forms must not appear at the cross-module emission
        // sites — both would be ambiguous.
        Assert.DoesNotContain("private struct ParentDelegateSwiftVTable", output);
        Assert.DoesNotContain("private struct ParentDelegateLocalVTable", output);
    }

    /// <summary>
    /// Same-module emission (the common case — child and parent live in the
    /// same module) must NOT pick up a module prefix on its own vtable
    /// struct names. The M fix is opt-in for cross-module sites only;
    /// regressing this would rename every protocol's vtable struct.
    /// </summary>
    [Fact]
    public void EmitProxyClass_SameModule_DoesNotPrefixVtableStructNames()
    {
        var protocolDecl = CreateProtocolWithMethod("LocalProtocol", "doSomething");

        var output = EmitProxyClass(protocolDecl);

        Assert.Contains("private struct LocalProtocolSwiftVTable", output);
        Assert.Contains("private struct LocalProtocolLocalVTable", output);
        // No xm_ scaffolding for a protocol with no cross-module ancestors.
        Assert.DoesNotContain("_xm_", output);
    }

    /// <summary>
    /// A protocol declared <c>: AnyObject</c> marshals as a 2-word <c>[classRef][witnessTable]</c>
    /// class existential, so its proxy must stamp the witness table into <c>Payload1</c> and must
    /// balance an adopted +1 with an ARC release — never with an opaque value-witness destroy over
    /// a container whose metadata word is never written.
    ///
    /// The signature here is the SUGARED spelling <c>swift-api-digester -dump-sdk</c> produces for
    /// an Apple-direct binding; a module compiled from source spells the identical constraint
    /// <c>&lt;τ_0_0 : AnyObject&gt;</c>. Grading the sugared dialect opaque puts the witness table
    /// in the wrong word for every Apple delegate protocol, which faults inside the framework on
    /// the first callback rather than at the boundary.
    /// </summary>
    [Theory]
    [InlineData("<Self : AnyObject>")]
    [InlineData("<τ_0_0 : AnyObject>")]
    public void EmitProxyClass_ClassBoundProtocolInEitherDialect_UsesTwoWordExistentialLayout(string genericSig)
    {
        var output = EmitProxyClass(ParseProtocolWithGenericSig("DialectDelegate", genericSig));

        // Witness table lands in the class existential's second word.
        Assert.Contains("_swiftContainer.Payload1 = (IntPtr)ProtocolWitnessTableHandle;", output);
        // …and not in the opaque 5-word layout's metadata + slot-0 pair.
        Assert.DoesNotContain("_swiftContainer.ObjectMetadata = s_everyProtocolMetadata;", output);
        Assert.DoesNotContain("_swiftContainer[0] = ProtocolWitnessTableHandle;", output);

        // The adopted-container release is an ARC release of the class reference, not an opaque
        // value-witness destroy (which would read a metadata word this layout never writes).
        Assert.Contains("Arc.UnknownObjectReleaseFinalizerSafe", output);
        Assert.DoesNotContain("DestroyWireBufferRetainsFinalizerSafe", output);
    }

    /// <summary>
    /// Negative control for the pair above: a sugared signature carrying only marker conformances
    /// is NOT class-bound, so the same emitter must still choose the opaque 5-word layout. Without
    /// this, "always class-bound" would satisfy the positive test.
    /// </summary>
    [Theory]
    [InlineData("<Self : Swift.Sendable>")]
    [InlineData("<τ_0_0 : Swift.Sendable>")]
    public void EmitProxyClass_MarkerOnlyProtocolInEitherDialect_UsesOpaqueExistentialLayout(string genericSig)
    {
        var output = EmitProxyClass(ParseProtocolWithGenericSig("DialectValueProto", genericSig));

        Assert.Contains("_swiftContainer.ObjectMetadata = s_everyProtocolMetadata;", output);
        Assert.Contains("_swiftContainer[0] = ProtocolWitnessTableHandle;", output);
        Assert.DoesNotContain("_swiftContainer.Payload1 = (IntPtr)ProtocolWitnessTableHandle;", output);
        Assert.Contains("DestroyWireBufferRetainsFinalizerSafe", output);
    }

    /// <summary>
    /// Runs the real ABI parser over a single protocol node so the emitted layout is judged on the
    /// decl the parser actually produces from a raw <c>genericSig</c>, not on a hand-set
    /// <see cref="ProtocolDecl.IsClassBound"/> flag — the grading step is the part under test.
    /// </summary>
    private static ProtocolDecl ParseProtocolWithGenericSig(string protocolName, string genericSig)
    {
        var node = new Node
        {
            Kind = "TypeDecl",
            DeclKind = "Protocol",
            Name = protocolName,
            MangledName = $"$s10TestModule{protocolName.Length}{protocolName}P",
            PrintedName = protocolName,
            ModuleName = "TestModule",
            DeclAttributes = [],
            @static = false,
            IsInternal = false,
            GenericSig = genericSig,
            sugared_genericSig = null,
            throwing = false,
            AccessorKind = null,
            EnumRawTypeName = null,
            paramValueOwnership = null,
            hasDefaultArg = null,
            Children = [],
            Conformances = [],
            Accessors = []
        };

        var root = new ABIRootNode
        {
            ABIRoot = new RootNode
            {
                Kind = "Root",
                Name = "Root",
                PrintedName = "Root",
                Children = [node]
            }
        };

        var filePath = Path.GetTempFileName();
        try
        {
            File.WriteAllText(filePath, JsonConvert.SerializeObject(root));

            var demanglingCtor = typeof(DemanglingResults).GetConstructor(
                BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null,
                [typeof(IReduction[]), typeof(HashSet<string>)],
                modifiers: null)!;
            var demangling = (DemanglingResults)demanglingCtor.Invoke([Array.Empty<IReduction>(), null]);

            var parser = new SwiftABIParser(
                filePath,
                new TypeDatabase(),
                demangling,
                NullLogger.Instance,
                SwiftInterfaceFacts.Empty);

            return Assert.Single(parser.ParseModule().ModuleDecl.Types.OfType<ProtocolDecl>());
        }
        finally
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    private static ModuleDecl CreateCrossModuleDep(string moduleName) => new()
    {
        Name = moduleName,
        ParentDecl = null, ModuleDecl = null,
        Properties = new(), Methods = new(), Types = new(),
        Dependencies = new(), Protocols = new(),
    };

    private static ProtocolDecl CreateCrossModuleParent(string name, string methodName, ModuleDecl owningModule)
    {
        var parent = CreateSimpleProtocol(name);
        parent.ModuleDecl = owningModule;
        parent.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{owningModule.Name}.{name}");
        parent.Methods.Add(CreateMethodDecl(methodName));
        owningModule.Protocols.Add(parent);
        return parent;
    }

    #endregion
}
