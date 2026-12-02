// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static BindingsGeneration.Tests.ProtocolExtensionTestHelpers;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for the two ProtocolExtensionEmitter regressions surfaced by 0.11.0:
/// (1) Optional&lt;SwiftClass&gt; param rendered bare in the @_cdecl wrapper signature
///     (RealityFoundation / RealityKit setParent shape — swiftc rejects with
///     "type is not representable in Objective-C").
/// (2) Cross-kind @_cdecl symbol collision between MethodWrapperEmitter (running
///     over a synthetic protocol-extension MethodDecl) and ProtocolExtensionEmitter
///     (a protocol-extension default whose symbol collides with MethodWrapperEmitter — swiftc rejects with
///     "multiple definitions of symbol" at link time).
/// </summary>
public class ProtocolExtensionEmitterTests
{
    private static readonly ILogger Logger = NullLogger.Instance;

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void NonPublicConformer_DoesNotReceiveExtensionDefaultWrapper(
        bool isModuleInternal,
        bool isSpiProtected)
    {
        var (moduleDecl, conformingType, typeDatabase) =
            CreateSetup("TestModule", "HiddenPlugin", "Plugin");
        conformingType.IsModuleInternal = isModuleInternal;
        conformingType.IsSpiProtected = isSpiProtected;
        var extMethods = CreateExtensionMethodDict("TestModule.Plugin",
            CreateExtMethod("shutdown", "public func shutdown()"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(
            moduleDecl, extMethods, typeDatabase, Logger, ctx);

        Assert.Empty(conformingType.Methods);
        Assert.Empty(ctx.ProtocolExtSwiftWrapperLines);
    }

    /// <summary>
    /// An extension default named with a keyword takes the name the parser gives a method of that
    /// name (<c>lock</c> stored as <c>_lock</c>, <c>`default`</c> as <c>_default</c>, each keeping its
    /// Swift name), so the conformer's C# member is the one its own method or the protocol's
    /// interface member would be, and the wrapper calls the Swift name. A C#-only keyword was bound
    /// under its raw name before (<c>Lock()</c>), and keeps that spelling as an obsolete forwarder;
    /// a Swift keyword was never bound, so it has none.
    /// </summary>
    [Theory]
    [InlineData("lock", "public func lock() -> Swift.Double", "_lock", "lock", ".lock()", "Get_lock", "Lock")]
    [InlineData("default", "public func default(for offset: Swift.Double) -> Swift.Double", "_default", "default", ".`default`(for:", "_default", null)]
    [InlineData("shutdown", "public func shutdown()", "shutdown", null, ".shutdown()", "Shutdown", null)]
    public void KeywordNamedExtensionDefault_TakesTheParserMethodName(
        string swiftName, string signature, string storedName, string? originalSwiftName, string swiftCall,
        string csharpName, string? legacyCSharpName)
    {
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "Plugin", "Lockable");
        var extMethods = CreateExtensionMethodDict("TestModule.Lockable", CreateExtMethod(swiftName, signature));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        var injected = Assert.Single(conformingType.Methods);
        Assert.Equal(storedName, injected.Name);
        Assert.Equal(originalSwiftName, injected.OriginalSwiftName);
        Assert.Equal(swiftName, injected.GetSwiftName());
        Assert.Contains(swiftCall, string.Join("\n", ctx.ProtocolExtSwiftWrapperLines));
        var env = new MethodEnvironment(injected, typeDatabase);
        Assert.Equal(csharpName, env.CSharpMethodName);
        Assert.Equal(legacyCSharpName is null ? Array.Empty<string>() : new[] { legacyCSharpName }, env.LegacyCSharpNames);
    }

    /// <summary>
    /// A static extension method was not bound in a released binding, so a keyword-named one takes
    /// the parser's spelling with no earlier name to keep.
    /// </summary>
    [Fact]
    public void KeywordNamedStaticExtensionMethod_KeepsNoOldSpelling()
    {
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "Plugin", "Lockable");
        var extMethod = CreateExtMethod("lock", "public static func lock() -> Swift.Double");
        extMethod.IsStatic = true;
        var extMethods = CreateExtensionMethodDict("TestModule.Lockable", extMethod);

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        var injected = Assert.Single(conformingType.Methods);
        Assert.Equal(MethodType.Static, injected.MethodType);
        var env = new MethodEnvironment(injected, typeDatabase);
        Assert.Equal("Get_lock", env.CSharpMethodName);
        Assert.Empty(env.LegacyCSharpNames);
    }

    /// <summary>
    /// A shorter overload of a keyword-renamed extension default keeps both spellings it had: its
    /// own (<c>Object()</c>) and the reduced-arity forwarder's (<c>GetObject()</c>). The parser spelling's
    /// reduced-arity form (<c>Get_object()</c>) never shipped, so it is not offered.
    /// </summary>
    [Fact]
    public void KeywordNamedExtensionDefault_ShorterOverloadKeepsItsOldSpellings()
    {
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "Plugin", "Lockable");
        var extMethods = CreateExtensionMethodDict("TestModule.Lockable",
            CreateExtMethod("object", "public func object(value: Swift.Int32 = 0) -> Swift.Double"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        var injected = Assert.Single(conformingType.Methods);
        var full = new MethodEnvironment(injected, typeDatabase);
        Assert.Equal("_object", full.CSharpMethodName);
        Assert.Equal(new[] { "Object" }, full.LegacyCSharpNames);

        var trimmed = DefaultParameterOverloadEmitter.BuildOverloadDeclDropping("sym", injected, new[] { 0 });
        var trim = new MethodEnvironment(trimmed, typeDatabase);
        Assert.Equal("_object", trim.CSharpMethodName);
        Assert.Equal(new[] { "Object", "GetObject" }, trim.LegacyCSharpNames);
    }

    /// <summary>
    /// A default named with a Swift keyword was never bound before it took the parser's spelling,
    /// so neither it nor a shorter overload of it offers an earlier name (not even the reduced-arity
    /// <c>Get_default()</c>).
    /// </summary>
    [Fact]
    public void SwiftKeywordNamedExtensionDefault_ShorterOverloadKeepsNoOldSpelling()
    {
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "Plugin", "Lockable");
        var extMethods = CreateExtensionMethodDict("TestModule.Lockable",
            CreateExtMethod("default", "public func default(value: Swift.Int32 = 0) -> Swift.Double"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        var injected = Assert.Single(conformingType.Methods);
        Assert.Empty(new MethodEnvironment(injected, typeDatabase).LegacyCSharpNames);
        var trimmed = DefaultParameterOverloadEmitter.BuildOverloadDeclDropping("sym", injected, new[] { 0 });
        var trim = new MethodEnvironment(trimmed, typeDatabase);
        Assert.Equal("_default", trim.CSharpMethodName);
        Assert.Empty(trim.LegacyCSharpNames);
    }

    // ─── Optional<Class> param renders nullable pointer ─────────────────

    [Fact]
    public void OptionalClassParam_WrapperRendersUnsafeMutableRawPointerNullable()
    {
        // Mirrors RealityFoundation.AnchorEntity.setParent(Optional<Entity>, …):
        // a protocol extension method whose param is Optional<SomeClass>. Before the
        // fix, RenderSwiftParam fell through ContainsGenericParameters and emitted
        // bare `Optional<Other>` in the wrapper signature; swiftc rejected the @_cdecl
        // because Optional<Class> isn't ObjC-representable.
        var (moduleDecl, conformingType, typeDatabase) = CreateSetupWithAdditionalClass(
            "TestModule", "MyClass", "TestProtocol", "OtherClass");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("attach", "public func attach(_ other: TestModule.OtherClass?)"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        var wrapperLines = string.Join("\n", ctx.ProtocolExtSwiftWrapperLines);

        // Method must inject (gate didn't reject the Optional<Class> param shape).
        Assert.Single(conformingType.Methods);

        // Param must render as nullable pointer, not bare Optional<…>.
        Assert.Contains("Swift.UnsafeMutableRawPointer?", wrapperLines);
        Assert.DoesNotContain("Swift.Optional<TestModule.OtherClass>", wrapperLines);
        Assert.DoesNotContain("Optional<TestModule.OtherClass>", wrapperLines);

        // Call site reconstructs the class mapped over the nullable pointer, as CdeclParamMapper
        // does for an ordinary method's optional class argument.
        Assert.Contains("Swift.Unmanaged<TestModule.OtherClass>.fromOpaque", wrapperLines);
        Assert.Contains(".map", wrapperLines);
    }

    // ─── Optional<value-type> param renders UnsafeRawPointer ────────────

    [Fact]
    public void OptionalDoubleParam_WrapperRendersUnsafeRawPointerWithTagByteDecode()
    {
        // Optional<Double> protocol-extension parameter shape
        // (stateDuration: Double? = nil). Before the fix, RenderSwiftParam fell through
        // ContainsGenericParameters and emitted bare `Swift.Optional<Swift.Double>` in the
        // @_cdecl wrapper signature; swiftc rejected with "type is not representable in
        // Objective-C". Wrapper must accept the payload via UnsafeRawPointer and decode using
        // the tag-byte pattern (the C# side already ships a SwiftOptional<double> payload via
        // DangerousGetHandle()), matching the proven pattern in CdeclParamMapper.Map for the
        // same shape.
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyHolder", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("remainingTime", "public func remainingTime(stateDuration: Swift.Double?) -> Swift.Double"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        var wrapperLines = string.Join("\n", ctx.ProtocolExtSwiftWrapperLines);

        Assert.Single(conformingType.Methods);
        // Param must render as UnsafeRawPointer — @_cdecl rejects bare Optional<Double>.
        Assert.Contains("stateDuration: Swift.UnsafeRawPointer", wrapperLines);
        Assert.DoesNotContain("Swift.Optional<Swift.Double>", wrapperLines);
        Assert.DoesNotContain("_ stateDuration: Swift.Double?", wrapperLines);
        // Call site decodes via tag-byte pattern (mirrors CdeclParamMapper.Map line ~201).
        Assert.Contains("load(as: Swift.UInt8.self) == 0", wrapperLines);
        Assert.Contains("load(as: Swift.Double.self)", wrapperLines);
    }

    [Fact]
    public void OptionalInt32Param_WrapperRendersUnsafeRawPointerWithTagByteDecode()
    {
        // Sibling shape to Optional<Double> with a smaller primitive — exercises the
        // tag-byte offset lookup. Off-by-one in the offset would mis-read nil-vs-some
        // at runtime; we pin the offset string against the canonical map.
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyHolder", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("remainingCount", "public func remainingCount(count: Swift.Int32?) -> Swift.Int32"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        var wrapperLines = string.Join("\n", ctx.ProtocolExtSwiftWrapperLines);

        Assert.Single(conformingType.Methods);
        Assert.Contains("count: Swift.UnsafeRawPointer", wrapperLines);
        Assert.DoesNotContain("Swift.Optional<Swift.Int32>", wrapperLines);
        Assert.Contains("load(as: Swift.UInt8.self) == 0", wrapperLines);
        Assert.Contains("load(as: Swift.Int32.self)", wrapperLines);
    }

    [Fact]
    public void OptionalBoolParam_WrapperRendersUnsafeRawPointerWithPointeeFallback()
    {
        // Bool is excluded from IsBlittablePrimitiveSwiftType because Optional<Bool> uses
        // extra-inhabitant encoding (size 1, no separate tag byte). The wrapper must still
        // accept UnsafeRawPointer (bare Optional<Bool> isn't ObjC-representable), but the
        // call-site reconstruction goes through the generic-container fallback —
        // assumingMemoryBound(to: Swift.Optional<Bool>.self).pointee — matching the proven
        // pattern in CdeclParamMapper.Map line ~290.
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyHolder", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("remainingFlag", "public func remainingFlag(flag: Swift.Bool?) -> Swift.Int32"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        var wrapperLines = string.Join("\n", ctx.ProtocolExtSwiftWrapperLines);

        Assert.Single(conformingType.Methods);
        Assert.Contains("flag: Swift.UnsafeRawPointer", wrapperLines);
        Assert.DoesNotContain(": Swift.Bool?", wrapperLines);
        // Pointer-typed access fallback — no tag-byte read because Bool has no separate tag byte.
        Assert.Contains("assumingMemoryBound(to: Swift.Optional<Swift.Bool>.self).pointee", wrapperLines);
        Assert.DoesNotContain("load(as: Swift.UInt8.self) == 0", wrapperLines);
    }

    // ─── Cross-kind @_cdecl symbol dedup ────────────────────────────────

    [Fact]
    public void SameSymbol_RegisteredViaMethodAndProtocolExt_RejectsSecondRegistration()
    {
        // Whenever ProtocolExtensionEmitter injects a synthetic MethodDecl onto a
        // conforming type, the standard MethodHandler → MethodWrapperEmitter pipeline
        // runs over it AND ProtocolExtensionEmitter still flushes its own buffered
        // @_cdecl wrapper. Both target the same C symbol; without cross-kind dedup
        // both emissions fire and swiftc rejects with "multiple definitions of symbol".
        var ctx = new ModuleEmissionContext();
        const string symbol = "SBW_ImageDownloader_isValidStatusCode_Int_forImageDownloader";

        Assert.True(ctx.TryAddMethodWrapperSymbol(symbol),
            "First emitter to claim the C symbol should succeed");
        Assert.False(ctx.TryAddProtocolExtSymbol(symbol),
            "Second emitter targeting the same C symbol must be rejected so it skips its emission");

        // Reverse direction — same contract regardless of which kind got there first.
        var ctx2 = new ModuleEmissionContext();
        Assert.True(ctx2.TryAddProtocolExtSymbol(symbol));
        Assert.False(ctx2.TryAddMethodWrapperSymbol(symbol));

        // Unified registry has one entry per symbol, not one per kind.
        Assert.Single(ctx.RegisteredWrapperSymbols, s => s == symbol);
    }

    [Fact]
    public void SameProtocolExtensionOnTwoConformingClasses_YieldsTwoDistinctSymbols()
    {
        // The cross-kind dedup must not collapse legitimately-distinct symbols. A
        // single protocol extension applied to two concrete conforming classes
        // emits one wrapper per class; the symbols differ via the flat type name
        // baked into BuildSymbolName.
        var (moduleDecl, conformingTypeA, conformingTypeB, typeDatabase) =
            CreateSetupWithTwoConformingClasses("TestModule", "ClassA", "ClassB", "TestProtocol");

        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("ping", "public func ping()"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        // Both conforming classes received the synthetic method.
        Assert.Single(conformingTypeA.Methods);
        Assert.Single(conformingTypeB.Methods);

        // Both @_cdecl symbols are present and distinct.
        var wrapperLines = string.Join("\n", ctx.ProtocolExtSwiftWrapperLines);
        Assert.Contains("@_cdecl(\"SBW_ClassA_ping\")", wrapperLines);
        Assert.Contains("@_cdecl(\"SBW_ClassB_ping\")", wrapperLines);
        Assert.True(ctx.IsWrapperSymbolRegistered("SBW_ClassA_ping"));
        Assert.True(ctx.IsWrapperSymbolRegistered("SBW_ClassB_ping"));
    }

    // ─── Projected-key parity with the canonical dedup builder ──────────

    [Fact]
    public void OptionalClassParam_ProjectsOntoExistingMethodSignature_NotInjected()
    {
        // A protocol-extension default whose param is Optional<SomeClass> projects to the SAME
        // C# signature as an existing conforming-type method taking that class — nullable
        // annotations on reference types are erased for C# overload resolution. The
        // projected-key gate must route BOTH sides through the canonical builder
        // (IHandler.GetProjectedCSharpMethodKey) so the Optional<class> identity strip applies
        // symmetrically. The old hand-rolled key kept the trailing '?' on the extension side
        // only, so the collision slipped past the gate and B15 emitted a spurious second
        // member (Attach2).
        var (moduleDecl, conformingType, typeDatabase) = CreateSetupWithAdditionalClass(
            "TestModule", "MyClass", "TestProtocol", "OtherClass");

        // Existing ABI method: attach(from: OtherClass?) -> Void. A DIFFERENT external label
        // ("from") than the extension's ("using") so the Swift-overload-aware gate (which keys
        // off labels) does NOT short-circuit — the projected-key gate is what must catch it.
        const string existingMangled = "$s10TestModule7MyClassC6attachyyAA10OtherClassCSgF";
        var existing = new MethodDecl
        {
            Name = "attach",
            MangledName = existingMangled,
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { SwiftTypeSpec = TupleTypeSpec.Empty, Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null },
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("TestModule.OtherClass")),
                    Name = "from",
                    PrivateName = "from",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = conformingType,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = conformingType,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        conformingType.Methods.Add(existing);

        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("attach", "public func attach(using other: TestModule.OtherClass?)"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        // The extension default projects onto the existing method's C# signature → it must be
        // dropped, leaving only the original ABI method (no spurious Attach2).
        Assert.Single(conformingType.Methods);
        // The survivor is the original ABI method, not an injected synthetic: synthetics carry
        // a StructuralIdentityKey and the protocol-ext symbol as their mangled name.
        Assert.Null(conformingType.Methods[0].StructuralIdentityKey);
        Assert.Equal(existingMangled, conformingType.Methods[0].MangledName);
    }

    [Fact]
    public void ClosureParamReferencingSelfElement_RejectedBeforeInjection_KeepsProjectedKeyGateSafe()
    {
        // The projected-key collision gate builds its preflight keying decl with the non-closure
        // BuildSyntheticMethodDecl (which leaves params raw), while the closure-injection path uses
        // BuildClosureSyntheticMethodDecl (which RESOLVES Self.Element → τ_0_0 inside the closure
        // arg). Those two builders only diverge on a param that contains `Self.X`; this test pins
        // the invariant that makes keying with the simpler builder correct: EC-17 (the
        // unresolved-generic/associated-type param gate) rejects ANY param containing `Self.X` —
        // including inside a closure — BEFORE the projected-key gate runs. So no Self.-bearing param
        // ever reaches the gate, ResolveSelfElement is therefore always a no-op on the params that
        // do reach it, and the canonical key (which ignores GenericParameters for closure args)
        // computes identically for both builders. If EC-17 is ever taught to resolve rather than
        // reject `Self.X` params, this test goes red and the keying decl must switch to
        // BuildClosureSyntheticMethodDecl to stay faithful to the emitted signature.
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "Observable", "ObservableType");

        // Generic conformer with an Element associated type → τ_0_0 (so Self.Element COULD be
        // resolved, were the method ever to reach the resolution path).
        conformingType.GenericParameters.Add(new GenericArgumentDecl(
            TypeName: "τ_0_0",
            SugaredTypeName: "Element",
            GenericConformances: new List<GenericParameterConformance>(),
            AssosiatedTypeConformances: new List<GenericParameterConformance>()));

        // The closure arg `(Self.Element) -> Bool` IS bridgeable (Self. arg + Bool return both pass
        // IsClosureBridgeable), so the cdecl-compat gate lets it through — only EC-17 stops it.
        var extMethods = CreateExtensionMethodDict("TestModule.ObservableType",
            CreateExtMethod("observe", "public func observe(using callback: (Self.Element) -> Swift.Bool)"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        // Rejected outright — not injected at all (a Self.-bearing closure default never reaches the
        // projected-key gate, so the gate's raw-param keying decl is always correct for it).
        Assert.Empty(conformingType.Methods);
        Assert.Empty(ctx.ProtocolExtSwiftWrapperLines);
    }

    [Fact]
    public void AutoclosureParam_ClosureWrapperForwardsTheClosuresValue()
    {
        // The closure wrapper binds the managed callback to `__closure`, a `() -> Bool`. An
        // @autoclosure parameter takes a Bool, so the call passes `__closure()` for Swift to wrap
        // back into the autoclosure; passed as is, it binds to a sibling taking a function, if any.
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyHolder", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("check", "public func check(_ condition: @autoclosure () -> Swift.Bool)"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        Assert.Single(conformingType.Methods);
        var call = ctx.ProtocolExtSwiftWrapperLines.Single(line => line.Contains("instance.check("));
        Assert.Contains("instance.check(__closure())", call);
    }

    // ─── Read-only extension-default PROPERTIES → synthetic getter methods ──

    [Fact]
    public void ReadOnlyBoolProperty_InjectedAsSyntheticGetterMethod()
    {
        // A get-only `var` declared in a protocol extension (TipKit.Tip.shouldDisplay shape)
        // is surfaced on the concrete conformer as a zero-parameter synthetic getter method
        // that flows through the SAME free-function wrapper pipeline as extension-default
        // methods. The Swift wrapper reads the property (no parens), and the synthetic
        // MethodDecl carries the protocol-ext free-function flags.
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "WelcomeTip", "TipLike");
        var extMethods = CreateExtensionMethodDict("TestModule.TipLike",
            CreateExtProperty("shouldDisplayTip", "public var shouldDisplayTip: Swift.Bool { get }"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        // Injected as exactly one synthetic method.
        Assert.Single(conformingType.Methods);
        var injected = conformingType.Methods[0];
        Assert.Equal("shouldDisplayTip", injected.Name);
        // Zero parameters: CSSignature is [returnType] only.
        Assert.Single(injected.CSSignature);
        // Routed through the free-function protocol-ext wrapper path, not an accessor.
        Assert.True(injected.IsProtocolExtensionMethod);
        Assert.True(injected.UsesFreeFunctionWrapper);
        Assert.True(injected.UsesWrapperLibrary);
        Assert.False(injected.IsAccessor);
        // Bool primitive return → cdecl (SBW_ + @_cdecl), matching the method siblings.
        Assert.True(injected.UsesCdeclMethodWrapper);

        var wrapperLines = string.Join("\n", ctx.ProtocolExtSwiftWrapperLines);
        Assert.Contains("@_cdecl(\"SBW_WelcomeTip_shouldDisplayTip\")", wrapperLines);
        // A Bool crosses the C boundary as a byte, as an ordinary method's Bool result does.
        Assert.Contains("-> Swift.Int8", wrapperLines);
        // Property read, NOT an invocation.
        Assert.Contains("__sbwSelf.shouldDisplayTip as Swift.Bool", wrapperLines);
        Assert.DoesNotContain(".shouldDisplayTip(", wrapperLines);
        // Class conformer self-reconstruction.
        Assert.Contains("Swift.Unmanaged<TestModule.WelcomeTip>.fromOpaque(self_).takeUnretainedValue()", wrapperLines);
    }

    [Fact]
    public void ReadOnlyBoolProperty_GenericConformerNotCsmRouted_StillEmitsSilgenWrapper()
    {
        // A read-only extension-default property on a GENERIC conforming type is normally
        // surfaced through the concrete-specialization (CSM) path, whose SBW_CSM_ wrappers are
        // the live callers — so the generic @_silgen_name("SBSW_…") free-function wrapper is dead
        // and gets suppressed. But that suppression is gated on the member ACTUALLY routing to
        // CSM (IsCsmSyncEligibleForGenericParent). When it does NOT route — e.g. a nested generic
        // parent (excluded by EmitConcreteSpecializationsForGenericParent) or a constraint with
        // no discoverable conformers — the open-generic MethodGenericBridge P/Invoke is the
        // wrapper's live caller, so the SBSW_ wrapper MUST still be emitted. Over-suppressing it
        // would ship a C# P/Invoke to a missing Swift symbol (EntryPointNotFound at runtime). Here
        // the absence of a SpecializationEngine stands in for "not CSM-routed".
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "Box", "TipLike");
        conformingType.GenericParameters.Add(new GenericArgumentDecl(
            TypeName: "τ_0_0",
            SugaredTypeName: "Value",
            GenericConformances: new List<GenericParameterConformance>(),
            AssosiatedTypeConformances: new List<GenericParameterConformance>()));

        var extMethods = CreateExtensionMethodDict("TestModule.TipLike",
            CreateExtProperty("shouldDisplayTip", "public var shouldDisplayTip: Swift.Bool { get }"));

        // No SpecializationEngine → not CSM-routed → the wrapper is the live surface, keep it.
        var ctx = new ModuleEmissionContext();
        Assert.Null(ctx.SpecializationEngine);
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        // Synthetic method still injected so the (would-be) CSM path has the member to specialize.
        Assert.Single(conformingType.Methods);
        Assert.True(conformingType.Methods[0].IsProtocolExtensionMethod);

        // Generic conformer forces the @_silgen_name (SBSW_) path; because the member is NOT
        // CSM-routed the wrapper is emitted, not suppressed.
        var wrapperLines = string.Join("\n", ctx.ProtocolExtSwiftWrapperLines);
        Assert.Contains("@_silgen_name(", wrapperLines);
        Assert.Contains("SBSW_", wrapperLines);
        // Still a property READ (no parens), not an invocation.
        Assert.Contains("return instance.shouldDisplayTip", wrapperLines);
        Assert.DoesNotContain("instance.shouldDisplayTip(", wrapperLines);
    }

    [Fact]
    public void SilgenWrapperOnGenericConformer_IsDescribedWithItsOwnSignature()
    {
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "Box", "TipLike");
        conformingType.GenericParameters.Add(new GenericArgumentDecl(
            TypeName: "τ_0_0",
            SugaredTypeName: "Value",
            GenericConformances: new List<GenericParameterConformance>(),
            AssosiatedTypeConformances: new List<GenericParameterConformance>()));
        var extMethods = CreateExtensionMethodDict("TestModule.TipLike",
            CreateExtProperty("shouldDisplayTip", "public var shouldDisplayTip: Swift.Bool { get }"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        var wrapperLines = string.Join("\n", ctx.ProtocolExtSwiftWrapperLines);
        var wrapper = Assert.Single(SyntheticRegistration.AssertRegistered(ctx, wrapperLines, SwiftWrapperSynthesizer.ProtocolExtension));
        SyntheticRegistration.AssertEveryWrittenIsRegistered(ctx, wrapperLines, "SBSW_");
        Assert.Equal("Swift.Bool", wrapper.ResultType);
        Assert.Equal(SwiftCallSelfKind.None, wrapper.Self.Kind);
        Assert.NotNull(wrapper.GenericSignature);
    }

    [Fact]
    public void AsyncStreamReturningProperty_RejectedByReturnGate()
    {
        // `var statusUpdates: AsyncStream<...> { get }` (TipKit.Tip.statusUpdates shape):
        // the accessor is a plain `{ get }`, so it is NOT mistaken for an async getter —
        // it parses, then the return-type gate drops it because AsyncStream is neither a
        // primitive, a registered class, nor a supported existential. This also pins that
        // the async-accessor guard does not false-positive on the "Async" in the type name.
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "WelcomeTip", "TipLike");
        var extMethods = CreateExtensionMethodDict("TestModule.TipLike",
            CreateExtProperty("statusUpdates", "public var statusUpdates: _Concurrency.AsyncStream<Swift.Int32> { get }"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        Assert.Empty(conformingType.Methods);
        Assert.Empty(ctx.ProtocolExtSwiftWrapperLines);
    }

    [Fact]
    public void AsyncGetterProperty_NotInjected()
    {
        // A `{ get async }` getter cannot be read synchronously in the wrapper body —
        // ParsePropertyReturn drops it on the async accessor keyword.
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "WelcomeTip", "TipLike");
        var extMethods = CreateExtensionMethodDict("TestModule.TipLike",
            CreateExtProperty("liveScore", "public var liveScore: Swift.Int32 { get async }"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        Assert.Empty(conformingType.Methods);
        Assert.Empty(ctx.ProtocolExtSwiftWrapperLines);
    }

    [Fact]
    public void ThrowingGetterProperty_NotInjected()
    {
        // A `{ get throws }` getter can't be recovered as throwing downstream
        // (IsThrowingSignature keys off the func parameter list, which a property lacks),
        // so emitting it would produce an invalid non-throwing wrapper that performs a
        // throwing access with no `try`. ParsePropertyReturn drops it on the accessor
        // `throws` keyword. A type name containing "throws" must NOT false-positive — only
        // the accessor tail is scanned.
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "WelcomeTip", "TipLike");
        var extMethods = CreateExtensionMethodDict("TestModule.TipLike",
            CreateExtProperty("riskyScore", "public var riskyScore: Swift.Int32 { get throws }"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        Assert.Empty(conformingType.Methods);
        Assert.Empty(ctx.ProtocolExtSwiftWrapperLines);
    }

    [Fact]
    public void SelfTypedGetterProperty_IsBoundThroughTheSelfReturnPath()
    {
        // A `var copy: Self { get }` extension default: the facts walker carries no ReturnsSelf
        // for properties, so the emitter recognises the `Self` type itself and routes the getter
        // through the Self-return path, where the wrapper and the synthetic member agree that
        // the result is the conformer (a class result is handed back retained).
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "WelcomeTip", "TipLike");
        var extMethods = CreateExtensionMethodDict("TestModule.TipLike",
            CreateExtProperty("selfCopy", "public var selfCopy: Self { get }"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        var getter = Assert.Single(conformingType.Methods);
        Assert.True(getter.IsExtensionPropertyGetter);
        Assert.Equal("TestModule.WelcomeTip", getter.CSSignature[0].SwiftTypeSpec.ToString());
        var wrapperLines = string.Join("\n", ctx.ProtocolExtSwiftWrapperLines);
        Assert.Contains("__sbwSelf.selfCopy", wrapperLines);
        Assert.Contains("passRetained", wrapperLines);
    }

    // ─── Helper Methods ──────────────────────────────────────────────

    /// <summary>
    /// Setup variant that registers an additional Class (not Protocol) for use as
    /// the type parameter inside an Optional&lt;…&gt;. The conforming type still
    /// claims its protocol conformance against TestProtocol.
    /// </summary>
    private static (ModuleDecl moduleDecl, ClassDecl conformingType, TypeDatabase typeDatabase)
        CreateSetupWithAdditionalClass(string moduleName, string className, string protocolName, string additionalClassName)
    {
        var typeDatabase = new TypeDatabase();

        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        typeDatabase.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase(moduleName, $"/tmp/{moduleName}.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{protocolName}"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName($"Swift.{moduleName}", $"I{protocolName}"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{protocolName}"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{className}"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName($"Swift.{moduleName}", className),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{className}"),
                MetadataAccessor = $"$s10{moduleName}{className.Length}{className}CMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{additionalClassName}"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName($"Swift.{moduleName}", additionalClassName),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{additionalClassName}"),
                MetadataAccessor = $"$s10{moduleName}{additionalClassName.Length}{additionalClassName}CMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        typeDatabase.AddModuleDatabase(testModule);

        var moduleDecl = CreateModuleDecl(moduleName);
        var conformingType = CreateClassDecl(className, moduleDecl);
        conformingType.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{className}"),
            SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{protocolName}"),
            ""));

        return (moduleDecl, conformingType, typeDatabase);
    }

    /// <summary>
    /// Setup variant with two distinct conforming classes claiming the same protocol.
    /// Used to verify that one extension method produces one symbol per conformance.
    /// </summary>
    private static (ModuleDecl moduleDecl, ClassDecl conformingTypeA, ClassDecl conformingTypeB, TypeDatabase typeDatabase)
        CreateSetupWithTwoConformingClasses(string moduleName, string classA, string classB, string protocolName)
    {
        var typeDatabase = new TypeDatabase();

        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        typeDatabase.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase(moduleName, $"/tmp/{moduleName}.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{protocolName}"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName($"Swift.{moduleName}", $"I{protocolName}"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{protocolName}"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol
            });
        foreach (var cls in new[] { classA, classB })
        {
            testModule.RegisterType(
                SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{cls}"),
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName($"Swift.{moduleName}", cls),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{cls}"),
                    MetadataAccessor = $"$s10{moduleName}{cls.Length}{cls}CMa",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Class
                });
        }
        typeDatabase.AddModuleDatabase(testModule);

        var moduleDecl = CreateModuleDecl(moduleName);
        var typeA = CreateClassDecl(classA, moduleDecl);
        var typeB = CreateClassDecl(classB, moduleDecl);
        foreach (var t in new[] { typeA, typeB })
        {
            t.Conformances.Add(new TypeConformance(
                SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{t.Name}"),
                SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{protocolName}"),
                ""));
        }

        return (moduleDecl, typeA, typeB, typeDatabase);
    }

    // ─── The declaration record names the protocol, not the conformer ──

    [Fact]
    public void InjectedExtensionMethod_IsDescribedAsTheProtocolExtensionsMember()
    {
        // A conformer's copy of a protocol extension default calls the extension's
        // declaration. If another Xcode's SDK gives the conformer a member of the same
        // name, that member shadows the default under the same C# key; the record must
        // name the extension so the package merge sees the takeover as a move.
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyHolder", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("greet", "public func greet()"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        var injected = Assert.Single(conformingType.Methods);
        var description = SwiftDeclarationMapEmitter.Describe(injected);
        Assert.NotNull(description);
        Assert.EndsWith(
            $"({SwiftDeclarationMapEmitter.ProtocolExtensionMemberOf} TestModule.TestProtocol)",
            description);
        Assert.StartsWith("func ", description);
    }
}
