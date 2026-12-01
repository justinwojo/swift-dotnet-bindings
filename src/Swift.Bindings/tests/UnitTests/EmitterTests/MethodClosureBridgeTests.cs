// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for the MethodClosureBridge emitter — handles regular methods with closure
/// parameters whose closure argument types include bound generics.
/// </summary>
public class MethodClosureBridgeTests
{
    // ─── IsEligible ───────────────────────────────────────────────────

    [Fact]
    public void IsEligible_BoundGenericClosureOnNonGenericParentIsSupported()
    {
        var (method, typeDatabase) = CreateMethodWithBoundGenericClosure();
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.True(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_MethodWithPrimitiveOnlyClosureArgs_ReturnsFalse()
    {
        // Closures with all-primitive args go through the normal ClosureEmitter pipeline
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int") }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("doWork", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_AsyncMethod_ReturnsFalse()
    {
        var (method, typeDatabase) = CreateMethodWithBoundGenericClosure();
        method.IsAsync = true;
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_ThrowingMethod_ReturnsFalse()
    {
        var (method, typeDatabase) = CreateMethodWithBoundGenericClosure();
        method.Throws = true;
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_ProtocolExtensionMethod_ReturnsFalse()
    {
        var (method, typeDatabase) = CreateMethodWithBoundGenericClosure();
        method.IsProtocolExtensionMethod = true;
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_ClosureWithObjCBridgedGenericArg_ReturnsFalse()
    {
        // ObjC-bridged types don't implement ISwiftObject, so they can't be
        // generic args in bound generic types with ISwiftObject constraints.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        // DataResponse<NSError> — NSError is ObjC-bridged
        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("Foundation.NSError"));

        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("callback", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    // ─── IsEligible: any Swift.Error existential ──────────────────────

    [Fact]
    public void IsAnyErrorExistential_SwiftError_ReturnsTrue()
    {
        var errorList = new ProtocolListTypeSpec(new List<NamedTypeSpec> { new NamedTypeSpec("Swift.Error") });
        Assert.True(MethodClosureBridge.IsAnyErrorExistential(errorList));
    }

    [Fact]
    public void IsAnyErrorExistential_SwiftErrorNamedWithIsAny_ReturnsTrue()
    {
        // The TypeSpecParser path for bare `any Swift.Error` — e.g., ABI JSON
        // TypeNominal child with printedName "any Swift.Error" — produces a
        // NamedTypeSpec with IsAny=true, NOT a ProtocolListTypeSpec. Both shapes
        // must be recognized so MCB activates for real-world APIs.
        var errorNamed = new NamedTypeSpec("Swift.Error") { IsAny = true };
        Assert.True(MethodClosureBridge.IsAnyErrorExistential(errorNamed));
    }

    [Fact]
    public void IsAnyErrorExistential_SwiftErrorNamedWithoutIsAny_ReturnsFalse()
    {
        // Bare NamedTypeSpec("Swift.Error") without IsAny is the Error metatype,
        // not the existential value — reject it so we don't confuse the two.
        var errorNamed = new NamedTypeSpec("Swift.Error");
        Assert.False(MethodClosureBridge.IsAnyErrorExistential(errorNamed));
    }

    [Fact]
    public void IsAnyErrorExistential_OtherProtocol_ReturnsFalse()
    {
        // Non-Error single protocol should NOT match — the gate is narrow on purpose
        var hashableList = new ProtocolListTypeSpec(new List<NamedTypeSpec> { new NamedTypeSpec("Swift.Hashable") });
        Assert.False(MethodClosureBridge.IsAnyErrorExistential(hashableList));
    }

    [Fact]
    public void IsAnyErrorExistential_NamedType_ReturnsFalse()
    {
        // Primitive / concrete types are not existentials
        Assert.False(MethodClosureBridge.IsAnyErrorExistential(new NamedTypeSpec("Swift.Int")));
    }

    [Fact]
    public void IsAnyErrorExistential_MultiProtocolComposition_ReturnsFalse()
    {
        // `any Error & Sendable` — composition, not the plain AnyError case
        var compList = new ProtocolListTypeSpec(new List<NamedTypeSpec>
        {
            new NamedTypeSpec("Swift.Error"),
            new NamedTypeSpec("Swift.Sendable")
        });
        Assert.False(MethodClosureBridge.IsAnyErrorExistential(compList));
    }

    [Fact]
    public void IsEligible_ClosureWithAnyErrorArg_ReturnsTrue()
    {
        // `(any Error) -> Void` — MCB must activate so the error existential can be bridged
        // through ExistentialContainer1 to C# Swift.Foundation.AnyError. Covers
        // `Result<T, any Error>` completion handler patterns.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var errorExistential = new ProtocolListTypeSpec(new List<NamedTypeSpec> { new NamedTypeSpec("Swift.Error") });
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)errorExistential }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onError", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.True(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_ClosureWithMultipleOptionalAnyErrorArgs_ReturnsFalse()
    {
        // `((any Error)?, (any Error)?) -> Void` — the Swift body emitter only supports a
        // single if-let branch for Optional<any Error>; two would require nested branching
        // that isn't implemented. Reject at the eligibility gate so generation falls back
        // cleanly to the SB0001 diagnostic path instead of crashing mid-emit.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var errorExistential = new NamedTypeSpec("Swift.Error") { IsAny = true };
        var optionalError = new NamedTypeSpec("Swift.Optional", errorExistential);

        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)optionalError, (TypeSpec)optionalError }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onTwoErrors", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    // ─── TryEmit: Swift Wrapper ───────────────────────────────────────

    [Fact]
    public void TryEmit_BoolReturnClosure_EmitsUInt8ToBoolConversion()
    {
        var (method, typeDatabase, env) = CreateMethodWithBoolReturnClosure();
        var csWriter = new CSharpWriter(new StringWriter());
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var result = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl);

        Assert.True(result);
        var swift = swiftOutput.ToString();
        // cdecl returns UInt8, original expects Bool → need != 0
        Assert.Contains("!= 0", swift);
    }

    [Fact]
    public void TryEmit_AFlooredMethod_IsRefusedBelowItsFloor_BeforeTheBridgeCallsSwift()
    {
        // Every method bridge writes the member itself rather than through WrapperEmitter, so each
        // owns the member's floor attribute and the refusal that opens its body.
        var (method, typeDatabase) = CreateMethodWithBoundGenericClosure();
        method.AvailabilityAnnotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "99.0", null, null, false, false, null, null),
        };
        var env = new MethodEnvironment(method, typeDatabase);
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);

        Assert.True(MethodClosureBridge.TryEmit(csWriter, new SwiftWriter(new StringWriter()), env, env.ParentDecl as TypeDecl));

        var result = csOutput.ToString();
        var declaration = result.IndexOf("public unsafe ", System.StringComparison.Ordinal);
        Assert.True(declaration >= 0, result);
        Assert.True(result.LastIndexOf("SupportedOSPlatform(\"ios99.0\")", declaration, System.StringComparison.Ordinal) >= 0,
            "the member is not marked with its floor:\n" + result);
        var body = result.Substring(declaration);
        var refusal = body.IndexOf("throw new global::System.PlatformNotSupportedException", System.StringComparison.Ordinal);
        Assert.True(refusal >= 0, "the member does not refuse a call below its floor:\n" + body);
        Assert.True(refusal < body.IndexOf("new ClosureHandle(", System.StringComparison.Ordinal), body);
        Assert.True(refusal < body.IndexOf("PInvoke_", System.StringComparison.Ordinal), body);
    }

    // ─── Non-throwing closure callbacks fail fast, never swallow ──

    [Fact]
    public void TryEmit_VoidReturnClosure_CallbackFailsFastOnManagedException()
    {
        // The void-return UCO callback invokes the managed delegate. A non-throwing Swift closure
        // has no error channel, so a managed exception escaping the delegate must route to the
        // fail-fast contract, not be swallowed by a bare `catch { }` (which would let Swift
        // proceed as if the callback succeeded).
        var (method, typeDatabase) = CreateMethodWithBoundGenericClosure();
        var env = new MethodEnvironment(method, typeDatabase);
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(new StringWriter());

        var result = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl);

        Assert.True(result);
        var cs = csOutput.ToString();
        Assert.Contains("catch (global::System.Exception", cs);
        Assert.Contains("FailFastUnhandledClosureException", cs);
        Assert.DoesNotContain("catch { }", cs);
    }

    [Fact]
    public void TryEmit_BoolReturnClosure_CallbackFailsFastOnManagedException()
    {
        // The bool-return callback must NOT fabricate `return 0;` on a managed fault — that hands
        // Swift a bogus `false`. It must fail fast.
        var (method, typeDatabase, env) = CreateMethodWithBoolReturnClosure();
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(new StringWriter());

        var result = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl);

        Assert.True(result);
        var cs = csOutput.ToString();
        Assert.Contains("catch (global::System.Exception", cs);
        Assert.Contains("FailFastUnhandledClosureException", cs);
        Assert.DoesNotContain("catch { return 0; }", cs);
    }

    [Fact]
    public void TryEmit_AnyErrorClosureArg_EmitsExistentialContainerMarshal()
    {
        // `(any Error) -> Void` — MCB bridges Swift's one-word boxed-error payload:
        //   Swift: withUnsafePointer(to: err) { UnsafeMutableRawPointer(mutating: $0) }
        //   C#:    new Swift.Foundation.AnyError(new ExistentialContainer1 { Payload0 = *(IntPtr*)ptr })
        // Public delegate must expose Swift.Foundation.AnyError to consumers so they can call
        // .LocalizedDescription without touching raw containers.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var errorExistential = new ProtocolListTypeSpec(new List<NamedTypeSpec> { new NamedTypeSpec("Swift.Error") });
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)errorExistential }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onError", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var env = new MethodEnvironment(method, typeDatabase);

        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var result = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl);

        Assert.True(result);
        var swift = swiftOutput.ToString();
        var cs = csOutput.ToString();

        // Swift adapter must bridge the existential via withUnsafePointer (same shape as bound generic path).
        Assert.Contains("withUnsafePointer(to:", swift);
        Assert.Contains("UnsafeMutableRawPointer(mutating:", swift);
        // Swift adapter closure param is typed as `any Swift.Error` (or `any Error`).
        Assert.Contains("any", swift);
        Assert.Contains("Error", swift);

        // Public API delegate must expose Swift.Foundation.AnyError to the consumer.
        Assert.Contains("Action<Swift.Foundation.AnyError>", cs);
        // C# callback marshal must read only the one-word error box into a new AnyError.
        Assert.Contains("new global::Swift.Foundation.AnyError(new global::Swift.Runtime.ExistentialContainer1 { Payload0 = *(IntPtr*)", cs);
        Assert.DoesNotContain("*(global::Swift.Runtime.ExistentialContainer1*)", cs);
    }

    [Fact]
    public void TryEmit_OptionalAnyErrorClosureArg_UsesSwift6AnyAndOneWordPayload()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);
        var optionalAnyError = new NamedTypeSpec("Swift.Optional",
            new NamedTypeSpec("Swift.Error") { IsAny = true });
        var closureType = new ClosureTypeSpec(optionalAnyError, TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = CreateMethodDecl("onError", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var env = new MethodEnvironment(method, typeDatabase);
        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();

        var result = MethodClosureBridge.TryEmit(
            new CSharpWriter(csOutput), new SwiftWriter(swiftOutput), env, parentDecl);

        Assert.True(result);
        var swift = swiftOutput.ToString();
        var cs = csOutput.ToString();
        Assert.Contains("(any Swift.Error)?", swift);
        Assert.Contains("withUnsafePointer(to:", swift);
        Assert.Contains("Payload0 = *(IntPtr*)", cs);
        Assert.DoesNotContain("*(global::Swift.Runtime.ExistentialContainer1*)", cs);
    }

    // ─── Optional closure support ─────────────────────────────────────

    [Fact]
    public void IsEligible_OptionalClosureWithBoundGenericArg_ReturnsTrue()
    {
        var (method, typeDatabase) = CreateMethodWithOptionalBoundGenericClosure();
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.True(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void TryEmit_OptionalClosureWithBoundGenericArg_PreservesNullAcrossTheBridge()
    {
        var (method, typeDatabase) = CreateMethodWithOptionalBoundGenericClosure();
        var env = new MethodEnvironment(method, typeDatabase);
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var result = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl);

        Assert.True(result);
        var cs = csOutput.ToString();
        // Public-facing delegate parameter must be nullable so callers can pass null.
        Assert.Contains("Action<TestModule.DataResponse<TestModule.MyData>>? handler", cs);

        var swift = swiftOutput.ToString();
        // Must NOT force-unwrap the funcPtr (force-unwrap of nil would trap on a null caller).
        Assert.DoesNotContain("handlerFuncPtr!", swift);
        // Must build the adapter via `.map { __fp in ... }` so nil passes through.
        Assert.Contains("handlerFuncPtr.map", swift);

        // C# must guard the ClosureHandle alloc + funcPtr/ctxPtr population behind a null check.
        Assert.Contains("if (handler != null)", cs);
        Assert.Contains("new ClosureHandle(__inner,", cs);
    }

    [Theory]
    [InlineData(null, "OnResponse(")]
    [InlineData("onResponseWithEmail", "OnResponseWithEmail(")]
    [InlineData("onResponseWithLink", "OnResponseWithLink(")]
    public void TryEmit_AppliesDisambiguatedNameToPublicMethodName(string? disambiguatedNameInput, string expectedSignaturePrefix)
    {
        // Two Swift overloads that project to the same C# parameter list (e.g.
        // signIn(withEmail:password:) vs signIn(withEmail:link:)) collide on the projected key, and
        // IHandler.HandleBaseDecl hands the loser a label-derived name input. The closure-bridge path
        // must read env.CSharpMethodName (which applies that input) instead of recomputing the bare
        // name, otherwise both overloads emit as `public void DoWork(...)` and produce CS0111.
        var (method, typeDatabase) = CreateMethodWithBoundGenericClosure();
        var env = new MethodEnvironment(method, typeDatabase) { DisambiguatedNameInput = disambiguatedNameInput };
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(new StringWriter());

        var result = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl);

        Assert.True(result);
        var cs = csOutput.ToString();
        Assert.Contains(expectedSignaturePrefix, cs);
    }

    [Fact]
    public void TryEmit_AutoclosureParam_ForwardsTheAdaptersValue()
    {
        // choose(value: @autoclosure () -> Bool, handler: (DataResponse<MyData>) -> Void): the
        // adapter is a `() -> Bool`, which the autoclosure parameter does not take; passed as is,
        // Swift binds the call to any same-named sibling taking a function instead. The call
        // passes `adapter()`, a Bool, which Swift wraps back into the autoclosure.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);
        var autoclosure = new ClosureTypeSpec(TupleTypeSpec.Empty, new NamedTypeSpec("Swift.Bool"));
        autoclosure.Attributes.Add(new TypeSpecAttribute("autoclosure"));
        var handler = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)new NamedTypeSpec("TestModule.DataResponse", new NamedTypeSpec("TestModule.MyData")) }),
            TupleTypeSpec.Empty);
        var method = CreateMethodDeclWithTwoClosures("choose", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, autoclosure, "value", handler, "handler");
        var env = new MethodEnvironment(method, typeDatabase);
        var swiftOutput = new StringWriter();

        var result = MethodClosureBridge.TryEmit(
            new CSharpWriter(new StringWriter()), new SwiftWriter(swiftOutput), env, env.ParentDecl as TypeDecl);

        Assert.True(result);
        var call = swiftOutput.ToString().Split('\n').Single(line => line.Contains(".choose("));
        Assert.Matches(@"value: \w+\(\), handler: \w+\)", call);
    }

    [Fact]
    public void TryEmit_AutoclosureParam_InlineLiteral_ForwardsTheLiteralsValue()
    {
        // When every closure argument lowers directly (a bound generic class here), the bridge
        // writes each closure as a literal in the call instead of binding an adapter. The
        // autoclosure literal is a `() -> Bool` too and has to be invoked in place, `{ ... }()`,
        // for the call to reach the autoclosure overload rather than a sibling taking a function.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);
        var autoclosure = new ClosureTypeSpec(TupleTypeSpec.Empty, new NamedTypeSpec("Swift.Bool"));
        autoclosure.Attributes.Add(new TypeSpecAttribute("autoclosure"));
        var handler = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)new NamedTypeSpec("TestModule.MyClass", new NamedTypeSpec("TestModule.MyData")) }),
            TupleTypeSpec.Empty);
        var method = CreateMethodDeclWithTwoClosures("choose", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, autoclosure, "value", handler, "handler");
        var env = new MethodEnvironment(method, typeDatabase);
        var swiftOutput = new StringWriter();

        var result = MethodClosureBridge.TryEmit(
            new CSharpWriter(new StringWriter()), new SwiftWriter(swiftOutput), env, env.ParentDecl as TypeDecl);

        Assert.True(result);
        var swift = swiftOutput.ToString();
        Assert.DoesNotContain("let __adapter", swift);
        var call = swift.Split('\n').Single(line => line.Contains(".choose("));
        Assert.Matches(@"value: \{ [^}]* \}\(\), handler: \{", call);
    }

    // ─── TryEmit: C# Callback ─────────────────────────────────────────

    [Fact]
    public void TryEmit_MixedClosureArgs_MatchSwiftAndManagedCallbackCarriers()
    {
        var (method, typeDatabase, env) = CreateMethodWithMixedClosureArgs();
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        Assert.True(MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl));

        var cs = csOutput.ToString();

        // Bool closure args should be "byte" in callback, not IntPtr
        Assert.Contains("byte arg1", cs);
        // Bound generic closure args stay as IntPtr
        Assert.Contains("IntPtr arg0", cs);

        // Function pointer delegate type should have typed args, not all IntPtr
        // delegate* unmanaged[Cdecl]<IntPtr, byte, IntPtr, void>
        Assert.Contains("delegate* unmanaged[Cdecl]<IntPtr, byte, IntPtr, void>", cs);

        // Inner delegate in public method should use byte for Bool arg
        Assert.Contains("byte __p1", cs);
        // Bool arg marshal: __p1 != 0 (not __p1 != IntPtr.Zero)
        Assert.Contains("__p1 != 0", cs);

        var swift = swiftOutput.ToString();
        // Swift cdecl type must use UInt8 for Bool, not Bool
        Assert.Contains("UInt8", swift);
        // Bool args must be converted: (__p1 ? 1 : 0)
        Assert.Contains("? 1 : 0)", swift);
    }

    // ─── TryEmit: ObjC-bridged non-closure params ─────────────────────

    [Fact]
    public void TryEmit_ObjCBridgedParam_HoldsTheArgumentAndReceiverThroughTheCall()
    {
        var (method, typeDatabase, env) = CreateMethodWithObjCParam();
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(new StringWriter());

        Assert.True(MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl));

        var cs = csOutput.ToString();
        // ObjC-bridged params use .Handle, not .Payload.DangerousGetHandle()
        Assert.Contains("GetLiveObjCArgumentHandle(presenter, \"presenter\")", cs);
        // The non-closure param should NOT use .Payload (SwiftSelf for 'self' is separate)
        Assert.DoesNotContain("presenter.Payload", cs);
        // Its bare pointer is all Swift gets, so the object is held until the call returns.
        AssertHeldAfterTheCall(cs, "presenter");

        // The receiver also has to survive the native call.
        var read = cs.IndexOf("ArgumentHandle(presenter, ", System.StringComparison.Ordinal);
        Assert.True(read >= 0, cs);
        var call = cs.IndexOf(");", read, System.StringComparison.Ordinal);
        Assert.True(cs.IndexOf("GC.KeepAlive(this);", read, System.StringComparison.Ordinal) > call, cs);
    }

    private static void AssertHeldAfterTheCall(string cs, string argument)
    {
        var read = cs.IndexOf($"ArgumentHandle({argument}, ", System.StringComparison.Ordinal);
        Assert.True(read >= 0, cs);
        var call = cs.IndexOf(");", read, System.StringComparison.Ordinal);
        var keepAlive = cs.IndexOf($"GC.KeepAlive({argument});", read, System.StringComparison.Ordinal);
        Assert.True(keepAlive > call, cs);
    }

    [Fact]
    public void TryEmit_SwiftClassParam_BorrowsTheLiveObjectHandle()
    {
        var (method, typeDatabase, env) = CreateMethodWithSwiftClassParam();
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        Assert.True(MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl));

        var cs = csOutput.ToString();
        // Swift-native class params read the payload handle, refusing a null or disposed one
        Assert.Contains("SwiftHandleGuard.GetLiveArgumentHandle(", cs);
        AssertHeldAfterTheCall(cs, "other");

        var swift = swiftOutput.ToString();
        Assert.Contains("Unmanaged<MyData>.fromOpaque(other).takeUnretainedValue()", swift);
        Assert.DoesNotContain("assumingMemoryBound(to: MyData.self).pointee", swift);
    }

    // ─── TryEmit: Static methods ──────────────────────────────────────

    [Fact]
    public void TryEmit_StaticMethod_EmitsSelfDotInSwift()
    {
        var (method, typeDatabase) = CreateMethodWithBoundGenericClosure();
        method.MethodType = MethodType.Static;
        var env = new MethodEnvironment(method, typeDatabase);
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl);

        var swift = swiftOutput.ToString();
        // Static methods use fully-qualified type name (not "self." for instance)
        Assert.Contains("TestModule.MyClass.", swift);
        // @_cdecl free function (not extension method)
        Assert.Contains("@_cdecl", swift);
        Assert.DoesNotContain("extension", swift);

        var cs = csOutput.ToString();
        // Static methods don't use SwiftSelf (now IntPtr-based for @_cdecl)
        Assert.DoesNotContain("SwiftSelf", cs);
        Assert.Contains("static unsafe", cs);
    }

    // ─── ClassifyParam ─────────────────────────────────────────────────

    [Fact]
    public void ClassifyParam_Primitive_ReturnsPrimitive()
    {
        var typeDatabase = CreateTypeDatabase();
        var arg = CreateArgument("value", new NamedTypeSpec("Swift.Int"), EmitterTestHelpers.CreateEmptyModule("TestModule"));

        var result = MethodClosureBridge.ClassifyParam(arg, typeDatabase);

        Assert.Equal(MethodClosureBridge.ParamAbiCategory.Primitive, result);
    }

    [Fact]
    public void ClassifyParam_Class_ReturnsPayloadHandle()
    {
        var typeDatabase = CreateTypeDatabase();
        var arg = CreateArgument("obj", new NamedTypeSpec("TestModule.MyClass"), EmitterTestHelpers.CreateEmptyModule("TestModule"));

        var result = MethodClosureBridge.ClassifyParam(arg, typeDatabase);

        Assert.Equal(MethodClosureBridge.ParamAbiCategory.PayloadHandle, result);
    }

    [Fact]
    public void ClassifyParam_SwiftString_ReturnsUtf8Slice()
    {
        var typeDatabase = CreateTypeDatabase();
        var arg = CreateArgument("name", new NamedTypeSpec("Swift.String"), EmitterTestHelpers.CreateEmptyModule("TestModule"));

        var result = MethodClosureBridge.ClassifyParam(arg, typeDatabase);

        Assert.Equal(MethodClosureBridge.ParamAbiCategory.Utf8Slice, result);
    }

    [Fact]
    public void ClassifyParam_ObjCBridged_ReturnsObjCHandle()
    {
        var typeDatabase = CreateTypeDatabase();
        var arg = CreateArgument("error", new NamedTypeSpec("Foundation.NSError"), EmitterTestHelpers.CreateEmptyModule("TestModule"));

        var result = MethodClosureBridge.ClassifyParam(arg, typeDatabase);

        Assert.Equal(MethodClosureBridge.ParamAbiCategory.ObjCHandle, result);
    }

    [Fact]
    public void ClassifyParam_NonFrozenStruct_ReturnsPayloadHandle()
    {
        // DataResponse has Flags = None (not frozen), Kind = Struct → non-frozen struct
        var typeDatabase = CreateTypeDatabase();
        var arg = CreateArgument("req", new NamedTypeSpec("TestModule.DataResponse"), EmitterTestHelpers.CreateEmptyModule("TestModule"));

        var result = MethodClosureBridge.ClassifyParam(arg, typeDatabase);

        Assert.Equal(MethodClosureBridge.ParamAbiCategory.PayloadHandle, result);
    }

    [Fact]
    public void ClassifyParam_FrozenStruct_ReturnsFrozenStruct()
    {
        var typeDatabase = CreateTypeDatabaseWithExtendedTypes();
        var arg = CreateArgument("point", new NamedTypeSpec("TestModule.FrozenPoint"), EmitterTestHelpers.CreateEmptyModule("TestModule"));

        var result = MethodClosureBridge.ClassifyParam(arg, typeDatabase);

        Assert.Equal(MethodClosureBridge.ParamAbiCategory.FrozenStruct, result);
    }

    [Fact]
    public void ClassifyParam_FrozenWithMemory_ReturnsFrozenStruct()
    {
        var typeDatabase = CreateTypeDatabaseWithExtendedTypes();
        var arg = CreateArgument("container", new NamedTypeSpec("TestModule.FrozenContainer"), EmitterTestHelpers.CreateEmptyModule("TestModule"));

        var result = MethodClosureBridge.ClassifyParam(arg, typeDatabase);

        Assert.Equal(MethodClosureBridge.ParamAbiCategory.FrozenStruct, result);
    }

    [Fact]
    public void ClassifyParam_PointerType_ReturnsPointerType()
    {
        var typeDatabase = CreateTypeDatabase();
        var arg = CreateArgument("ptr", new NamedTypeSpec("Swift.UnsafePointer"), EmitterTestHelpers.CreateEmptyModule("TestModule"));

        var result = MethodClosureBridge.ClassifyParam(arg, typeDatabase);

        Assert.Equal(MethodClosureBridge.ParamAbiCategory.PointerType, result);
    }

    [Fact]
    public void ClassifyParam_BufferPointerType_ReturnsPointerType()
    {
        var typeDatabase = CreateTypeDatabase();
        var arg = CreateArgument("buf", new NamedTypeSpec("Swift.UnsafeBufferPointer"), EmitterTestHelpers.CreateEmptyModule("TestModule"));

        var result = MethodClosureBridge.ClassifyParam(arg, typeDatabase);

        Assert.Equal(MethodClosureBridge.ParamAbiCategory.PointerType, result);
    }

    [Fact]
    public void ClassifyParam_NativeRemapped_ReturnsNativeRemapped()
    {
        var typeDatabase = CreateTypeDatabaseWithExtendedTypes();
        var arg = CreateArgument("url", new NamedTypeSpec("Foundation.URL"), EmitterTestHelpers.CreateEmptyModule("TestModule"));

        var result = MethodClosureBridge.ClassifyParam(arg, typeDatabase);

        Assert.Equal(MethodClosureBridge.ParamAbiCategory.NativeRemapped, result);
    }

    // ─── IsEligible: ParamAbiCategory integration ────────────────────

    [Fact]
    public void IsEligible_ResultClosure_NonFrozenStructParam_ReturnsTrue()
    {
        var typeDatabase = CreateTypeDatabaseWithResultTypes();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        // Closure: (Result<MyData, MyError>) -> Void (bound generic)
        var resultArg = new NamedTypeSpec("Swift.Result",
            new NamedTypeSpec("TestModule.MyData"), new NamedTypeSpec("TestModule.MyError"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)resultArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        // Non-closure param: ImageRequest (non-frozen struct)
        var method = CreateMethodDeclWithNonClosureParam("loadImage", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "completion",
            new NamedTypeSpec("TestModule.ImageRequest"), "request");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.True(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_ResultClosure_SwiftStringParam_ReturnsTrue()
    {
        // Pattern C: Swift.String as a non-closure parameter on an MCB-eligible method.
        // MCB activates via the Result<T, any Error> closure arg; the string must be
        // accepted as Utf8Slice so MCB generates a fixed-block-pinned UTF-8 pair.
        var typeDatabase = CreateTypeDatabaseWithResultTypes();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var resultArg = new NamedTypeSpec("Swift.Result",
            new NamedTypeSpec("TestModule.MyData"), new NamedTypeSpec("TestModule.MyError"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)resultArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDeclWithNonClosureParam("loadImage", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "completion",
            new NamedTypeSpec("Swift.String"), "cardNumber");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.True(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void TryEmit_SwiftStringNonClosureParam_EmitsUtf8SliceAndFixedBlock()
    {
        var typeDatabase = CreateTypeDatabaseWithResultTypes();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var resultArg = new NamedTypeSpec("Swift.Result",
            new NamedTypeSpec("TestModule.MyData"), new NamedTypeSpec("TestModule.MyError"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)resultArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDeclWithNonClosureParam("loadImage", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "completion",
            new NamedTypeSpec("Swift.String"), "cardNumber");
        var env = new MethodEnvironment(method, typeDatabase);

        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var emitted = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl);

        Assert.True(emitted);
        var swift = swiftOutput.ToString();
        var cs = csOutput.ToString();

        // Swift wrapper splits the string into (pointer, length) and rebuilds via String(bytes:encoding:)
        Assert.Contains("cardNumberUtf8Ptr: Swift.UnsafePointer<Swift.UInt8>", swift);
        Assert.Contains("cardNumberUtf8Len: Swift.Int", swift);
        Assert.Contains("Swift.String(bytes: Swift.UnsafeBufferPointer(start: cardNumberUtf8Ptr, count: cardNumberUtf8Len), encoding: .utf8)!", swift);
        // And invokes the original Swift method with the reconstructed Val.
        Assert.Contains("cardNumberVal", swift);

        // C# public method accepts a string, pins UTF-8 bytes via fixed, and passes (ptr, len).
        Assert.Contains("string cardNumber", cs);
        Assert.Contains("System.Text.Encoding.UTF8.GetBytes(cardNumber)", cs);
        Assert.Contains("fixed (byte* __cardNumberPtr = __cardNumberUtf8)", cs);

        // P/Invoke signature has IntPtr + nint pair, not a SwiftString.Buffer.
        Assert.Contains("IntPtr cardNumberUtf8Ptr", cs);
        Assert.Contains("nint cardNumberUtf8Len", cs);
    }

    [Fact]
    public void IsEligible_ResultClosure_FrozenStructParam_ReturnsFalse()
    {
        var typeDatabase = CreateTypeDatabaseWithResultTypes();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var resultArg = new NamedTypeSpec("Swift.Result",
            new NamedTypeSpec("TestModule.MyData"), new NamedTypeSpec("TestModule.MyError"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)resultArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        // Non-closure param: FrozenPoint (frozen struct) — NOT passable
        var method = CreateMethodDeclWithNonClosureParam("loadImage", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "completion",
            new NamedTypeSpec("TestModule.FrozenPoint"), "point");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_ResultClosure_PointerStructParam_ReturnsFalse()
    {
        var typeDatabase = CreateTypeDatabaseWithResultTypes();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var resultArg = new NamedTypeSpec("Swift.Result",
            new NamedTypeSpec("TestModule.MyData"), new NamedTypeSpec("TestModule.MyError"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)resultArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        // Non-closure param: UnsafePointer — NOT passable
        var method = CreateMethodDeclWithNonClosureParam("loadImage", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "completion",
            new NamedTypeSpec("Swift.UnsafePointer"), "ptr");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_ResultClosure_NativeRemappedParam_ReturnsFalse()
    {
        var typeDatabase = CreateTypeDatabaseWithResultTypes();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var resultArg = new NamedTypeSpec("Swift.Result",
            new NamedTypeSpec("TestModule.MyData"), new NamedTypeSpec("TestModule.MyError"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)resultArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        // Non-closure param: Foundation.URL (native-remapped) — NOT passable
        var method = CreateMethodDeclWithNonClosureParam("loadImage", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "completion",
            new NamedTypeSpec("Foundation.URL"), "url");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_ResultClosure_ClassParam_ReturnsTrue()
    {
        var typeDatabase = CreateTypeDatabaseWithResultTypes();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var resultArg = new NamedTypeSpec("Swift.Result",
            new NamedTypeSpec("TestModule.MyData"), new NamedTypeSpec("TestModule.MyError"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)resultArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        // Non-closure param: MyData (Swift class) — passable
        var method = CreateMethodDeclWithNonClosureParam("loadImage", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "completion",
            new NamedTypeSpec("TestModule.MyData"), "data");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.True(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    // ─── IsEligible: method-own generic parameters ────────────────────

    /// <summary>
    /// Builds the real-world shape a generic accessor takes:
    /// <c>func getByType&lt;T&gt;(_ type: SomeEnum, onResult: @escaping (Result&lt;[T], any Error&gt;) -&gt; Void)</c>.
    /// The method's own generic parameter reaches the signature as the raw ABI archetype
    /// <c>τ_0_0</c>, nested two levels deep inside the closure's <c>Result</c> payload.
    /// The enum leading parameter is what admits the method to the bridge at all.
    /// </summary>
    private static (MethodDecl method, TypeDatabase typeDatabase) CreateMethodWithMethodOwnGenericResultClosure(
        TypeSpec resultSuccessType)
    {
        var typeDatabase = CreateTypeDatabaseWithResultTypes();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var anyError = new ProtocolListTypeSpec(new List<NamedTypeSpec> { new NamedTypeSpec("Swift.Error") });
        var resultArg = new NamedTypeSpec("Swift.Result", resultSuccessType, anyError);
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)resultArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDeclWithNonClosureParam("getByType", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "onResult",
            new NamedTypeSpec("TestModule.MyError"), "type");
        return (method, typeDatabase);
    }

    [Fact]
    public void IsEligible_ResultClosureOverMethodOwnGeneric_ReturnsFalse()
    {
        // The bridge writes closure argument types verbatim into the Swift adapter, and neither a
        // @_cdecl free function nor a @_silgen_name extension over the PARENT's generics has the
        // method's own type parameter in scope. Admitting the shape emits `Result<Array<τ_0_0>, Error>`
        // into the wrapper — a swiftc "cannot find type" that fails the whole wrapper library.
        var (method, typeDatabase) = CreateMethodWithMethodOwnGenericResultClosure(
            new NamedTypeSpec("Swift.Array", new NamedTypeSpec("τ_0_0")));
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_ResultClosureOverConcreteSuccessType_ReturnsTrue()
    {
        // Positive control for the archetype refusal above: the identical shape with the success
        // type substituted stays eligible, so the guard keys on the archetype and not on the
        // Result-of-Array-through-an-enum-parameter shape.
        var (method, typeDatabase) = CreateMethodWithMethodOwnGenericResultClosure(
            new NamedTypeSpec("Swift.Array", new NamedTypeSpec("TestModule.MyData")));
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.True(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void TryEmit_ResultClosureOverMethodOwnGeneric_WritesNoArchetypeIntoWrapper()
    {
        var (method, typeDatabase) = CreateMethodWithMethodOwnGenericResultClosure(
            new NamedTypeSpec("Swift.Array", new NamedTypeSpec("τ_0_0")));
        var env = new MethodEnvironment(method, typeDatabase);
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var emitted = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl);

        Assert.False(emitted);
        csWriter.Flush();
        swiftWriter.Flush();
        Assert.DoesNotContain("τ_", swiftOutput.ToString());
        Assert.DoesNotContain("τ_", csOutput.ToString());
    }

    [Fact]
    public void IsEligible_ResultClosure_ObjCParam_ReturnsTrue()
    {
        var typeDatabase = CreateTypeDatabaseWithResultTypes();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var resultArg = new NamedTypeSpec("Swift.Result",
            new NamedTypeSpec("TestModule.MyData"), new NamedTypeSpec("TestModule.MyError"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)resultArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        // Non-closure param: NSError (ObjC-bridged) — passable
        var method = CreateMethodDeclWithNonClosureParam("loadImage", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "completion",
            new NamedTypeSpec("Foundation.NSError"), "error");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.True(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    // ─── TryEmit: Non-frozen struct params ────────────────────────────

    [Fact]
    public void TryEmit_ResultClosureAndNonFrozenStructParam_UseBorrowedValueCarriers()
    {
        var typeDatabase = CreateTypeDatabaseWithResultTypes();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var resultArg = new NamedTypeSpec("Swift.Result",
            new NamedTypeSpec("TestModule.MyData"), new NamedTypeSpec("TestModule.MyError"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)resultArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDeclWithNonClosureParam("loadImage", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "completion",
            new NamedTypeSpec("TestModule.ImageRequest"), "request");
        var env = new MethodEnvironment(method, typeDatabase);
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        Assert.True(MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl));

        var cs = csOutput.ToString();
        // Non-frozen struct params use .Payload.DangerousGetHandle() (same ABI as classes)
        Assert.Contains("GetLiveArgumentHandle(request, \"request\")", cs);

        var swift = swiftOutput.ToString();
        Assert.Contains("assumingMemoryBound(to: ImageRequest.self).pointee", swift);
        Assert.DoesNotContain("Unmanaged<ImageRequest>", swift);

        // Result<T,E> is a value type — needs withUnsafePointer wrapping
        Assert.Contains("withUnsafePointer(to:", swift);

        // Result<T,E> closure args come as IntPtr, marshalled via MarshalCallbackArg
        // (callback parameters are borrowed references — dispatched on the wrapper's declared semantics)
        Assert.Contains("SwiftMarshal.MarshalCallbackArg<Swift.Runtime.SwiftResult<TestModule.MyData, TestModule.MyError>>", cs);
    }

    // ─── Multi-Closure (C1) ──────────────────────────────────────────

    [Fact]
    public void IsEligible_TwoClosures_OneWithBoundGeneric_ReturnsTrue()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        // Closure 1: (DataResponse<MyData>) -> Void — bound generic
        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closure1 = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closure1.Attributes.Add(new TypeSpecAttribute("escaping"));

        // Closure 2: (Int) -> Void — primitive-only
        var closure2 = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int") }), TupleTypeSpec.Empty);
        closure2.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDeclWithTwoClosures("dualCallback", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closure1, "onResult", closure2, "onProgress");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.True(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_TwoClosures_NeitherBoundGeneric_ReturnsFalse()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        // Both closures have only primitives — no bound generics → not eligible
        var closure1 = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int") }), TupleTypeSpec.Empty);
        closure1.Attributes.Add(new TypeSpecAttribute("escaping"));

        var closure2 = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Bool") }), TupleTypeSpec.Empty);
        closure2.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDeclWithTwoClosures("dualCallback", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closure1, "onA", closure2, "onB");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_MultiClosure_AsyncClosure_ReturnsFalse()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closure1 = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closure1.Attributes.Add(new TypeSpecAttribute("escaping"));

        var closure2 = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int") }), TupleTypeSpec.Empty);
        closure2.Attributes.Add(new TypeSpecAttribute("escaping"));
        closure2.IsAsync = true; // Async closure — not supported

        var method = CreateMethodDeclWithTwoClosures("dualCallback", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closure1, "onResult", closure2, "onProgress");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_MultiClosure_UnsupportedArg_ReturnsFalse()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closure1 = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closure1.Attributes.Add(new TypeSpecAttribute("escaping"));

        // Closure 2 has an unsupported arg (unknown type not in database)
        var closure2 = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("UnknownModule.UnknownType") }), TupleTypeSpec.Empty);
        closure2.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDeclWithTwoClosures("dualCallback", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closure1, "onResult", closure2, "onProgress");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void TryEmit_TwoClosures_EmitsTwoCallbacksAndFuncPtrFields()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closure1 = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closure1.Attributes.Add(new TypeSpecAttribute("escaping"));

        var closure2 = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("Swift.Int") }), TupleTypeSpec.Empty);
        closure2.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDeclWithTwoClosures("dualCallback", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closure1, "onResult", closure2, "onProgress");
        var env = new MethodEnvironment(method, typeDatabase);
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var result = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl);

        Assert.True(result);
        var cs = csOutput.ToString();
        var swift = swiftOutput.ToString();

        // Two funcPtr+context pairs in Swift wrapper params
        Assert.Contains("onResultFuncPtr", swift);
        Assert.Contains("onResultContext", swift);
        Assert.Contains("onProgressFuncPtr", swift);
        Assert.Contains("onProgressContext", swift);

        // Both callbacks must use their own context slot at the call site.
        Assert.Matches(@"s_MCB_\w+_0, __gcHandle_0\.Context, s_MCB_\w+_1, __gcHandle_1\.Context", cs);
        foreach (var index in new[] { 0, 1 })
        {
            Assert.Contains($"__gcHandle_{index} = new ClosureHandle(", cs);
            Assert.Contains($"__gcHandle_{index}.MarkOwnershipTransferred();", cs);
            Assert.Contains($"__gcHandle_{index}.Dispose();", cs);
        }

        // Two delegate params in public method
        Assert.Contains("onResult", cs);
        Assert.Contains("onProgress", cs);
    }

    [Fact]
    public void TryEmit_BoundGenericPlusVoidClosure_EmitsValidSwiftSyntax()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        // Closure 1: (DataResponse<MyData>) -> Void — bound generic (activates bridge)
        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closure1 = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closure1.Attributes.Add(new TypeSpecAttribute("escaping"));

        // Closure 2: () -> Void — zero-arg closure
        var closure2 = new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty);
        closure2.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDeclWithTwoClosures("dualCallback", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closure1, "onResult", closure2, "onComplete");
        var env = new MethodEnvironment(method, typeDatabase);
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var result = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl);

        Assert.True(result);
        var swift = swiftOutput.ToString();

        // Zero-arg closure must NOT produce "{ in" or "{  in" — just "{ cdecl(...) }"
        Assert.DoesNotMatch(@"\{\s+in\s", swift);
        // The bound-generic closure SHOULD have "in" (it has params)
        Assert.Contains("in", swift);
        // Both closures should appear in wrapper
        Assert.Contains("onResultFuncPtr", swift);
        Assert.Contains("onCompleteFuncPtr", swift);
    }

    // ─── Complex Enum Closure Bridge ────────────────────────────────

    [Fact]
    public void IsEligible_ClosureWithComplexEnumArg_ReturnsTrue()
    {
        // A closure with a complex enum arg (no bound generics) should trigger MCB
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        // Closure: (MyError) -> Void — complex enum
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("TestModule.MyError") }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onError", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.True(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_ClosureWithComplexEnumAndPrimitive_ReturnsTrue()
    {
        // Mixed complex enum + primitive closure args
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] {
                new NamedTypeSpec("TestModule.MyError"),
                new NamedTypeSpec("Swift.Int")
            }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onError", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.True(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void TryEmit_ComplexEnumClosure_TransfersTheHeapBufferToManagedCode()
    {
        // Verify Swift wrapper contains heap allocation for complex enum
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("TestModule.MyError") }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onError", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var env = new MethodEnvironment(method, typeDatabase);
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var result = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl);

        Assert.True(result);
        var swift = swiftOutput.ToString();
        var cs = csOutput.ToString();

        // Swift wrapper should contain heap allocation
        Assert.Contains("UnsafeMutableRawPointer.allocate", swift);
        Assert.Contains("initializeMemory", swift);
        Assert.Contains("MemoryLayout<MyError>", swift);

        // C# callback must take ownership of the heap buffer — Swift wrapper has no defer,
        // so MarshalFromSwift wraps the pointer in a SafeHandle whose ReleaseHandle pairs
        // VWT.Destroy + NativeMemory.Free. The borrowed MarshalCallbackArg path would not own
        // the buffer here, so it must not be used.
        Assert.Contains("SwiftMarshal.MarshalFromSwift<TestModule.MyError>", cs);
        Assert.DoesNotContain("SwiftMarshal.MarshalCallbackArg<TestModule.MyError>", cs);

        Assert.Contains("allocate(byteCount:", swift);
        Assert.Contains("initializeMemory(as:", swift);
        // No defer — C# takes ownership
        Assert.DoesNotContain("defer", swift);
        Assert.DoesNotContain("deallocate()", swift);

        // Public method should have Action<TestModule.MyError>
        Assert.Contains("Action<TestModule.MyError>", cs);
    }

    // ─── Throw-window + _SBClosureCtx Owner Token ───

    [Fact]
    public void TryEmit_EscapingClosure_TransfersItsContextAndBorrowsTheValueArgument()
    {
        // Throw-window regression test: the C# bridge pre-declares a `ClosureHandle` at method
        // scope (default-constructed so optional-closure null paths can still dispose), allocates
        // with the Escaping policy so Swift's `_SBClosureCtx` deinit upcall owns the handle on
        // the happy path, calls MarkOwnershipTransferred only after the P/Invoke returns, and
        // disposes in finally so a throw between alloc and that mark frees the handle locally.
        var (method, typeDatabase) = CreateMethodWithBoundGenericClosure();
        var env = new MethodEnvironment(method, typeDatabase);
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        Assert.True(MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, env.ParentDecl as TypeDecl));

        var cs = csOutput.ToString();
        Assert.Contains("ClosureHandle __gcHandle = default;", cs);
        Assert.Contains("new ClosureHandle(__inner, ClosureHandlePolicy.Escaping)", cs);
        Assert.Contains("try", cs);
        Assert.Contains("finally", cs);
        Assert.Contains("__gcHandle.MarkOwnershipTransferred();", cs);
        Assert.Contains("__gcHandle.Dispose();", cs);
        // The raw `__transferred` flag and direct GCHandle.Free / GCHandle.ToIntPtr calls
        // are no longer emitted from MCB — the helper encapsulates that contract.
        Assert.DoesNotContain("bool __transferred", cs);
        Assert.DoesNotContain("__gcHandle.Free()", cs);
        Assert.DoesNotContain("GCHandle.ToIntPtr(__gcHandle", cs);

        var swift = swiftOutput.ToString();
        Assert.Contains("_sbWrapClosureContext", swift);
        Assert.Contains("[_box", swift);
        Assert.Contains("_ = _box", swift);

        // Bound generic value types need withUnsafePointer wrapping
        Assert.Contains("withUnsafePointer(to:", swift);
        Assert.Contains("UnsafeMutableRawPointer(mutating:", swift);
    }

    // ─── IsEligible: generic parent types ─────────────────────────────

    [Fact]
    public void IsEligible_GenericParentType_InstanceMethod_ReturnsTrue()
    {
        // Instance methods on generic parents use @_silgen_name extension approach
        // to inherit generic context, with CallConvSwift + SwiftSelf on C# side.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateGenericClassDecl("GenericClass", moduleDecl, "T");

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onResponse", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.True(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_GenericParentType_StaticMethod_ReturnsTrue()
    {
        // A static on a generic parent bridges through the @_cdecl trampoline: the parent's
        // metadata arrive as explicit arguments and the trampoline calls `Self.member` on the
        // metatype it rebuilds, so there is no receiver for the bridge to need.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateGenericClassDecl("GenericClass", moduleDecl, "T");

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onResponse", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        method.MethodType = MethodType.Static;
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.True(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    // ─── Generic-parent reroute: @_silgen_name extension vs @_cdecl trampoline ───

    // A closure-bridge method on a generic parent used to have exactly one shape: an
    // @_silgen_name extension entered with CallConvSwift and an untyped SwiftSelf. That
    // self is the register Mono full-AOT can clobber, so the bridge now reroutes onto a
    // @_cdecl trampoline — metadata passed explicitly, self an ordinary pointer — whenever
    // the method's shape allows it. These tests pin which shapes allow it; each "false"
    // arm keeps its member on the older path rather than dropping it.

    [Fact]
    public void CanRerouteGenericParentToCdecl_InstanceMethod_ConcreteClosureArg_ReturnsTrue()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateGenericClassDecl("GenericClass", moduleDecl, "T");

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onResponse", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var env = new MethodEnvironment(method, typeDatabase, null,
            new PInvokeHelperContext("GenericClass", new[] { "T" }));

        Assert.True(MethodClosureBridge.CanRerouteGenericParentToCdecl(method, parentDecl, env));
    }

    [Fact]
    public void CanRerouteGenericParentToCdecl_StaticMethod_ReturnsTrue()
    {
        // A static method has no self to reconstruct, and needs none: the trampoline takes
        // only the parent's metadata and calls `Self.member` on the metatype it rebuilds.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateGenericClassDecl("GenericClass", moduleDecl, "T");

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onResponse", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        method.MethodType = MethodType.Static;
        var env = new MethodEnvironment(method, typeDatabase, null,
            new PInvokeHelperContext("GenericClass", new[] { "T" }));

        Assert.True(MethodClosureBridge.CanRerouteGenericParentToCdecl(method, parentDecl, env));
    }

    [Fact]
    public void CanRerouteGenericParentToCdecl_SignatureMentionsParentGeneric_ReturnsFalse()
    {
        // A parameter typed in the parent's own T has no layout the @_cdecl signature can
        // name. The @_silgen_name extension can, because it inherits the generic context.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateGenericClassDecl("GenericClass", moduleDecl, "T");

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDeclWithNonClosureParam("onResponse", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler", new NamedTypeSpec("T"), "seed");
        var env = new MethodEnvironment(method, typeDatabase, null,
            new PInvokeHelperContext("GenericClass", new[] { "T" }));

        Assert.False(MethodClosureBridge.CanRerouteGenericParentToCdecl(method, parentDecl, env));
    }

    [Fact]
    public void TryEmit_GenericParentSilgenExtension_IsDescribedAsAMemberOfTheGenericType()
    {
        // With no helper context to reroute through, an instance method on a generic parent keeps
        // the @_silgen_name extension: the C# side calls it with the Swift convention and self in
        // the context register, and it is compiled against the unspecialized parent.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateGenericClassDecl("GenericClass", moduleDecl, "T");
        parentDecl.RawGenericSig = "<τ_0_0>";
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)new NamedTypeSpec("TestModule.DataResponse", new NamedTypeSpec("TestModule.MyData")) }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = CreateMethodDecl("onResponse", parentDecl, moduleDecl, TupleTypeSpec.Empty, closureType, "handler");
        var ctx = new ModuleEmissionContext();
        var env = new MethodEnvironment(method, typeDatabase) { EmissionContext = ctx };
        var swiftOutput = new StringWriter();

        Assert.True(MethodClosureBridge.TryEmit(new CSharpWriter(new StringWriter()), new SwiftWriter(swiftOutput), env, parentDecl, ctx));

        var swift = swiftOutput.ToString();
        var bridge = Assert.Single(SyntheticRegistration.AssertRegistered(ctx, swift, SwiftWrapperSynthesizer.MethodClosureBridge));
        Assert.Equal(SwiftCallSelfKind.Reference, bridge.Self.Kind);
        Assert.Equal("TestModule.GenericClass", bridge.DeclaringType);
        Assert.NotNull(bridge.DeclaringTypeGenericSignature);
        Assert.Contains("T", bridge.DeclaringTypeGenericParameters);
        // The Swift closure crosses as a function pointer and its context, never as a Swift closure.
        Assert.DoesNotContain(bridge.Parameters, p => p.SwiftType.Contains("->"));

        // The facts are generic over the parent's parameters.
        var facts = SwiftCallFactsTable.Build(moduleDecl, typeDatabase).Describe(bridge);
        Assert.Equal(SwiftSelfAbstraction.GenericParent, facts.Self.Abstraction);
        Assert.Equal(new[] { "τ_0_0" }, facts.Generics.Parameters);
        Assert.All(facts.Parameters, p => Assert.Equal(SwiftClosureKind.NotClosure, p.Closure));
    }

    [Fact]
    public void CanRerouteGenericParentToCdecl_NonGenericParent_ReturnsFalse()
    {
        // Not a rejection: a non-generic parent never took the @_silgen_name extension path
        // in the first place, so there is nothing here to reroute.
        var (method, typeDatabase) = CreateMethodWithBoundGenericClosure();
        var env = new MethodEnvironment(method, typeDatabase);

        Assert.False(MethodClosureBridge.CanRerouteGenericParentToCdecl(
            method, method.ParentDecl as TypeDecl, env));
    }

    [Fact]
    public void CanRerouteGenericParentToCdecl_NoPInvokeHelperContext_ReturnsFalse()
    {
        // The trampoline passes the parent's metadata explicitly and reads the argument list
        // for it off the helper context. Without one there is no list to render, so rerouting
        // would emit a call whose argument count disagrees with the wrapper's.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateGenericClassDecl("GenericClass", moduleDecl, "T");

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onResponse", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var env = new MethodEnvironment(method, typeDatabase);

        Assert.False(MethodClosureBridge.CanRerouteGenericParentToCdecl(method, parentDecl, env));
    }

    // ─── Simple Enum Regression ────────────────────────────────────────

    [Fact]
    public void IsEligible_BoundGenericClosureWithSimpleEnumArg_ReturnsFalse()
    {
        // Regression: simple enums are blittable integers — MCB's pointer ABI
        // (IntPtr + MarshalFromSwift<T>) doesn't support C# enum types.
        // Methods with bound-generic + simple-enum closure args must be skipped.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        // Closure: (DataResponse<MyData>, Direction) -> Void
        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] {
                boundGenericArg,
                new NamedTypeSpec("TestModule.Direction")
            }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onResult", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    [Fact]
    public void IsEligible_ClosureWithOnlySimpleEnumArg_ReturnsFalse()
    {
        // Simple enum alone should not trigger MCB — it goes through normal pipeline
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { new NamedTypeSpec("TestModule.Direction") }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onDirection", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase));
    }

    // ─── Fix 1: MCB Swift function name uniqueness ─────────────────────

    [Fact]
    public void TryEmit_OverloadedMethodsSameNameDifferentTypes_UniqueSwiftFunctionNames()
    {
        // Two methods named "response" on different parent types must produce
        // different _sbw_mcb_ Swift function names to avoid redeclaration errors.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");

        var parentA = CreateClassDecl("TypeA", moduleDecl);
        var parentB = CreateClassDecl("TypeB", moduleDecl);

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType1 = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closureType1.Attributes.Add(new TypeSpecAttribute("escaping"));
        var closureType2 = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closureType2.Attributes.Add(new TypeSpecAttribute("escaping"));

        // Same method name, different parents → different MangledName → different hash
        var methodA = CreateMethodDecl("response", parentA, moduleDecl,
            TupleTypeSpec.Empty, closureType1, "handler",
            mangledName: "$s10TestModule5TypeAC8responseyACyF");

        var methodB = CreateMethodDecl("response", parentB, moduleDecl,
            TupleTypeSpec.Empty, closureType2, "handler",
            mangledName: "$s10TestModule5TypeBC8responseyACyF");

        var swiftOutputA = new StringWriter();
        var swiftWriterA = new SwiftWriter(swiftOutputA);
        var envA = new MethodEnvironment(methodA, typeDatabase);
        MethodClosureBridge.TryEmit(new CSharpWriter(new StringWriter()), swiftWriterA, envA, parentA);

        var swiftOutputB = new StringWriter();
        var swiftWriterB = new SwiftWriter(swiftOutputB);
        var envB = new MethodEnvironment(methodB, typeDatabase);
        MethodClosureBridge.TryEmit(new CSharpWriter(new StringWriter()), swiftWriterB, envB, parentB);

        var swiftA = swiftOutputA.ToString();
        var swiftB = swiftOutputB.ToString();

        // Both should contain _sbw_mcb_ prefix
        Assert.Contains("_sbw_mcb_MCB_", swiftA);
        Assert.Contains("_sbw_mcb_MCB_", swiftB);

        // Extract the function names and verify they differ
        var funcNameA = ExtractSwiftFuncName(swiftA, "_sbw_mcb_");
        var funcNameB = ExtractSwiftFuncName(swiftB, "_sbw_mcb_");
        Assert.NotEqual(funcNameA, funcNameB);
    }

    [Fact]
    public void TryEmit_UnisolatedParentUsesAnUnisolatedUniqueSwiftFunction()
    {
        // The Swift function name should contain both the hash prefix (for uniqueness)
        // and the original method name (for readability/debugging).
        var (method, typeDatabase) = CreateMethodWithBoundGenericClosure();
        var env = new MethodEnvironment(method, typeDatabase);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        MethodClosureBridge.TryEmit(new CSharpWriter(new StringWriter()), swiftWriter, env, env.ParentDecl as TypeDecl);

        var swift = swiftOutput.ToString();

        // Should contain both hash (MCB_XXXXXXXX) and method name (onResponse)
        Assert.Contains("_sbw_mcb_MCB_", swift);
        Assert.Contains("_onResponse(", swift);

        Assert.DoesNotContain("@MainActor", swift);
        Assert.Contains("@_cdecl(", swift);
    }

    private static string ExtractSwiftFuncName(string swift, string prefix)
    {
        var idx = swift.IndexOf(prefix);
        if (idx < 0) return "";
        var end = swift.IndexOf('(', idx);
        return end < 0 ? swift[idx..] : swift[idx..end];
    }

    // ─── Helper Methods ───────────────────────────────────────────────

    /// <summary>
    /// Creates a method with closure (DataResponse&lt;MyData&gt;) -> Void.
    /// DataResponse is a bound generic struct. MyData is a Swift-native class.
    /// </summary>
    private static (MethodDecl method, TypeDatabase typeDatabase) CreateMethodWithBoundGenericClosure()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        // Closure: (DataResponse<MyData>) -> Void
        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));

        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onResponse", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");

        return (method, typeDatabase);
    }

    /// <summary>
    /// Creates a method with an Optional closure (DataResponse&lt;MyData&gt;) -&gt; Void.
    /// Tests Optional closures: force-unwrap must be avoided, public delegate must be nullable,
    /// and GCHandle.Alloc must be guarded behind a null check.
    /// </summary>
    private static (MethodDecl method, TypeDatabase typeDatabase) CreateMethodWithOptionalBoundGenericClosure()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));

        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }),
            TupleTypeSpec.Empty);
        // Optional closures are always escaping in Swift.
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var optionalClosure = new NamedTypeSpec("Swift.Optional", closureType);

        var method = new MethodDecl
        {
            Name = "onResponse",
            MangledName = "$s10TestModule7MyClassC10onResponseyyACyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateArgument(string.Empty, TupleTypeSpec.Empty, moduleDecl),
                CreateArgument("handler", optionalClosure, moduleDecl)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);
        return (method, typeDatabase);
    }

    /// <summary>
    /// Creates a method with closure (DataResponse&lt;MyData&gt;, Bool) -> Void.
    /// Tests mixed bound-generic + primitive closure args.
    /// </summary>
    private static (MethodDecl method, TypeDatabase typeDatabase, MethodEnvironment env) CreateMethodWithMixedClosureArgs()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        // Closure: (DataResponse<MyData>, Bool) -> Void
        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));

        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] {
                boundGenericArg,
                new NamedTypeSpec("Swift.Bool")
            }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onUpdate", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var env = new MethodEnvironment(method, typeDatabase);

        return (method, typeDatabase, env);
    }

    /// <summary>
    /// Creates a method with closure (DataResponse&lt;MyData&gt;) -> Bool.
    /// Tests Bool return conversion in Swift wrapper.
    /// </summary>
    private static (MethodDecl method, TypeDatabase typeDatabase, MethodEnvironment env) CreateMethodWithBoolReturnClosure()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        // Closure: (DataResponse<MyData>) -> Bool
        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));

        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }),
            new NamedTypeSpec("Swift.Bool"));
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("shouldContinue", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "predicate");
        var env = new MethodEnvironment(method, typeDatabase);

        return (method, typeDatabase, env);
    }

    /// <summary>
    /// Creates a method with an ObjC-bridged non-closure param + bound generic closure.
    /// Tests that ObjC params use .Handle.
    /// </summary>
    private static (MethodDecl method, TypeDatabase typeDatabase, MethodEnvironment env) CreateMethodWithObjCParam()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        // Closure: (DataResponse<MyData>) -> Void
        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        // Method: doWork(presenter: NSError, handler: closure)
        // Using NSError as ObjC-bridged param (it's registered in CreateTypeDatabase)
        var method = CreateMethodDeclWithNonClosureParam("doWork", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler",
            new NamedTypeSpec("Foundation.NSError"), "presenter");
        var env = new MethodEnvironment(method, typeDatabase);

        return (method, typeDatabase, env);
    }

    /// <summary>
    /// Creates a method with a Swift-native class non-closure param + bound generic closure.
    /// Tests that Swift class params use .Payload.DangerousGetHandle().
    /// </summary>
    private static (MethodDecl method, TypeDatabase typeDatabase, MethodEnvironment env) CreateMethodWithSwiftClassParam()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        // Closure: (DataResponse<MyData>) -> Void
        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }),
            TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        // Method: doWork(other: MyData, handler: closure)
        // MyData is a Swift-native class
        var method = CreateMethodDeclWithNonClosureParam("doWork", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler",
            new NamedTypeSpec("TestModule.MyData"), "other");
        var env = new MethodEnvironment(method, typeDatabase);

        return (method, typeDatabase, env);
    }

    // ─── ObjC-Rooted Parameter Classification ─────────────────────────

    [Fact]
    public void ClassifyParam_ObjCRootedClass_ReturnsObjCHandle()
    {
        var typeDatabase = new TypeDatabase();
        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.PaymentApiClient"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "PaymentApiClient"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.PaymentApiClient"),
                MetadataAccessor = "testAccessor",
                Kind = TypeRecordKind.Class,
                Flags = TypeRecordFlags.ObjCRooted | TypeRecordFlags.RequiresMemoryManagement
            });
        typeDatabase.AddModuleDatabase(testModule);

        var arg = new ArgumentDecl
        {
            Name = "client",
            PrivateName = "",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeSpec = new NamedTypeSpec("TestModule.PaymentApiClient"),
        };

        var category = MethodClosureBridge.ClassifyParam(arg, typeDatabase);
        Assert.Equal(MethodClosureBridge.ParamAbiCategory.ObjCHandle, category);
    }

    [Fact]
    public void ClassifyParam_PureSwiftClass_ReturnsPayloadHandle()
    {
        var typeDatabase = CreateTypeDatabase();
        var arg = new ArgumentDecl
        {
            Name = "obj",
            PrivateName = "",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeSpec = new NamedTypeSpec("TestModule.MyClass"),
        };

        var category = MethodClosureBridge.ClassifyParam(arg, typeDatabase);
        Assert.Equal(MethodClosureBridge.ParamAbiCategory.PayloadHandle, category);
    }

    // ─── Struct parent self-reconstruction ─────────────────────────────

    [Fact]
    public void TryEmit_StructParent_EmitsAssumingMemoryBoundForSelf()
    {
        // Struct parents must use assumingMemoryBound(to:).pointee for self-reconstruction,
        // NOT Unmanaged<T> which requires AnyObject (class protocol).
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateStructDecl("MyStruct", moduleDecl);

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDeclOnTypeDecl("process", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "completion");
        var env = new MethodEnvironment(method, typeDatabase);
        var csWriter = new CSharpWriter(new StringWriter());
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var result = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, parentDecl);

        Assert.True(result);
        var swift = swiftOutput.ToString();
        Assert.Contains("assumingMemoryBound(to: TestModule.MyStruct.self).pointee", swift);
        Assert.DoesNotContain("Unmanaged<TestModule.MyStruct>", swift);
    }

    [Fact]
    public void TryEmit_MutatingStructParent_UsesThroughPointerAccess()
    {
        // Mutating value-type methods must use through-pointer access so mutations
        // write back through self_ — NOT a copied `let selfObj = ...pointee`.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateStructDecl("MyStruct", moduleDecl);

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDeclOnTypeDecl("process", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "completion");
        method.IsMutating = true;
        var env = new MethodEnvironment(method, typeDatabase);
        var csWriter = new CSharpWriter(new StringWriter());
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var result = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, parentDecl);

        Assert.True(result);
        var swift = swiftOutput.ToString();
        // Must NOT emit `let selfObj = ...pointee` (immutable copy that loses mutations)
        Assert.DoesNotContain("let selfObj", swift);
        // Call target must use through-pointer access
        Assert.Contains("self_.assumingMemoryBound(to: TestModule.MyStruct.self).pointee.process", swift);
    }

    [Fact]
    public void TryEmit_ClassParent_EmitsUnmanagedForSelf()
    {
        // Class parents must still use Unmanaged<T> for self-reconstruction.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("process", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "completion");
        var env = new MethodEnvironment(method, typeDatabase);
        var csWriter = new CSharpWriter(new StringWriter());
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        var result = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, parentDecl);

        Assert.True(result);
        var swift = swiftOutput.ToString();
        Assert.Contains("Unmanaged<TestModule.MyClass>.fromOpaque(self_).takeUnretainedValue()", swift);
        Assert.DoesNotContain("assumingMemoryBound(to: TestModule.MyClass.self).pointee", swift);
    }

    [Fact]
    public void TryEmit_StructParent_StaticMethod_NoSelfReconstruction()
    {
        // Static methods on structs should not emit self-reconstruction at all.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateStructDecl("MyStruct", moduleDecl);

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDeclOnTypeDecl("process", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "completion");
        method.MethodType = MethodType.Static;
        var env = new MethodEnvironment(method, typeDatabase);
        var csWriter = new CSharpWriter(new StringWriter());
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        // The escaping-closure owner-token preamble is module-shared: a real module emits it once
        // ahead of every per-method bridge, and it mentions Unmanaged for reasons unrelated to
        // self. Emit it elsewhere against this context so this writer holds only the per-method
        // output the assertions below are about.
        var ctx = new ModuleEmissionContext();
        ClosureContextHelperEmitter.EmitIfNeeded(new SwiftWriter(new StringWriter()), ctx);

        var result = MethodClosureBridge.TryEmit(csWriter, swiftWriter, env, parentDecl, ctx);

        Assert.True(result);
        var swift = swiftOutput.ToString();
        Assert.DoesNotContain("assumingMemoryBound", swift);
        Assert.DoesNotContain("Unmanaged", swift);
        Assert.DoesNotContain("self_", swift);
    }

    // ─── @MainActor annotation on @_cdecl ──────────────────────────────

    [Fact]
    public void TryEmit_MainActorParentClass_EmitsMainActorAnnotation()
    {
        // @MainActor parent type → @_cdecl wrapper must have @MainActor annotation
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("ActorVM", moduleDecl);
        parentDecl.IsMainActorIsolated = true;

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onUpdate", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        var env = new MethodEnvironment(method, typeDatabase);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        MethodClosureBridge.TryEmit(new CSharpWriter(new StringWriter()), swiftWriter, env, parentDecl);

        var swift = swiftOutput.ToString();
        Assert.Contains("@MainActor", swift);
        Assert.Contains("@_cdecl(", swift);
    }

    [Fact]
    public void TryEmit_NonisolatedMethodOnMainActorParent_DoesNotEmitMainActorAnnotation()
    {
        // nonisolated method on @MainActor parent → no @MainActor on wrapper
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("ActorVM", moduleDecl);
        parentDecl.IsMainActorIsolated = true;

        var boundGenericArg = new NamedTypeSpec("TestModule.DataResponse",
            new NamedTypeSpec("TestModule.MyData"));
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)boundGenericArg }), TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var method = CreateMethodDecl("onUpdate", parentDecl, moduleDecl,
            TupleTypeSpec.Empty, closureType, "handler");
        method.IsNonisolated = true;
        var env = new MethodEnvironment(method, typeDatabase);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);

        MethodClosureBridge.TryEmit(new CSharpWriter(new StringWriter()), swiftWriter, env, parentDecl);

        var swift = swiftOutput.ToString();
        Assert.DoesNotContain("@MainActor", swift);
    }

    // ─── Type/Declaration Factory Methods ─────────────────────────────

    // ─── TryEmit: defaulted parameters ─────────────────────────────────

    /// <summary>
    /// A bridged method with a bound-generic handler and the given extra parameters before it.
    /// </summary>
    private static (MethodDecl method, MethodEnvironment env) CreateBridgedMethodWithParams(
        params (string name, TypeSpec type, bool hasDefault)[] extra)
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MyClass", moduleDecl);
        var closureType = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.DataResponse", new NamedTypeSpec("TestModule.MyData")) }),
            TupleTypeSpec.Empty);
        var method = CreateMethodDecl("fetch", parentDecl, moduleDecl, new NamedTypeSpec("Swift.Int32"), closureType, "handler");
        int at = 1;
        foreach (var (name, type, hasDefault) in extra)
        {
            var arg = CreateArgument(name, type, moduleDecl);
            arg.HasDefaultArg = hasDefault;
            method.CSSignature.Insert(at++, arg);
        }
        return (method, new MethodEnvironment(method, typeDatabase));
    }

    private static (string cs, string swift) Emit(MethodEnvironment env)
    {
        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        Assert.True(MethodClosureBridge.TryEmit(
            new CSharpWriter(csOutput), new SwiftWriter(swiftOutput), env, env.ParentDecl as TypeDecl));
        return (csOutput.ToString(), swiftOutput.ToString());
    }

    private static List<string> PublicSignatures(string cs) =>
        cs.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("public ") && l.Contains(" Fetch(")).ToList();

    [Fact]
    public void TryEmit_DefaultedParameter_EmitsFullArityFormBesideShortForm()
    {
        var (_, env) = CreateBridgedMethodWithParams(
            ("key", new NamedTypeSpec("Swift.Int32"), false),
            ("scale", new NamedTypeSpec("Swift.Int32"), true));

        var (cs, swift) = Emit(env);

        var signatures = PublicSignatures(cs);
        Assert.Equal(2, signatures.Count);
        Assert.Contains(signatures, s => s.Contains("Fetch(int key, Action<") && !s.Contains("scale"));
        Assert.Contains(signatures, s => s.Contains("Fetch(int key, int scale, Action<"));

        // Each form has its own wrapper: the short one leaves scale to Swift, the full one passes it.
        var calls = swift.Split('\n').Where(l => l.Contains(".fetch(")).ToList();
        Assert.Equal(2, calls.Count);
        Assert.Single(calls, c => c.Contains("scale: scale"));
        Assert.Single(calls, c => !c.Contains("scale:"));
        Assert.Contains("_full_fetch", swift);
        Assert.Contains("_full_fetch", cs);
    }

    [Fact]
    public void TryEmit_CSharpKeywordParameter_IsSpelledAsASwiftIdentifier()
    {
        // `base` is a C# keyword, so its C# parameter is the verbatim `@base` — which Swift cannot
        // parse. Each wrapper form must declare and forward it as `base`.
        var (_, env) = CreateBridgedMethodWithParams(
            ("base", new NamedTypeSpec("Swift.Int32"), false),
            ("bonus", new NamedTypeSpec("Swift.Int32"), true));
        foreach (var arg in env.MethodDecl.CSSignature.Skip(1).Where(a => a.Name is "base" or "bonus"))
            arg.PrivateName = arg.Name;

        var (cs, swift) = Emit(env);

        Assert.DoesNotContain("@base", swift);
        Assert.Equal(2, swift.Split('\n').Count(l => l.Trim() == "_ base: Swift.Int32,"));
        Assert.Equal(2, swift.Split('\n').Count(l => l.Contains(".fetch(base: base,")));
        Assert.Contains("int @base", cs);
    }

    [Fact]
    public void TryEmit_CallerLocationDefault_StaysWithSwift()
    {
        var (_, env) = CreateBridgedMethodWithParams(
            ("key", new NamedTypeSpec("Swift.Int32"), false),
            ("line", new NamedTypeSpec("Swift.UInt"), true));

        var (cs, _) = Emit(env);

        Assert.Single(PublicSignatures(cs));
        Assert.DoesNotContain("_full_", cs);
    }

    [Fact]
    public void TryEmit_UncarriableDefaultedParameter_WithholdsFullFormAndReportsIt()
    {
        var (method, env) = CreateBridgedMethodWithParams(
            ("weights", new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.Int32")), true));
        ReportCollector.Start(method.ModuleDecl!);
        try
        {
            var (cs, _) = Emit(env);

            Assert.Single(PublicSignatures(cs));
            var report = ReportCollector.Complete();
            Assert.NotNull(report);
            Assert.Contains(report!.SkippedItems,
                i => i.Name == "fetch" && i.Details != null && i.Details.Contains("'weights'") && i.Details.Contains("withheld"));
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    [Fact]
    public void TryEmit_DefaultedClosure_EmitsFormThatLeavesItToSwift()
    {
        var (method, env) = CreateBridgedMethodWithParams(("key", new NamedTypeSpec("Swift.Int32"), false));
        method.CSSignature[^1].HasDefaultArg = true;

        var (cs, swift) = Emit(env);

        var signatures = PublicSignatures(cs);
        Assert.Equal(2, signatures.Count);
        Assert.Contains(signatures, s => s.Contains("Fetch(int key)"));
        Assert.Contains(signatures, s => s.Contains("Fetch(int key, Action<"));
        var calls = swift.Split('\n').Where(l => l.Contains(".fetch(")).ToList();
        Assert.Equal(2, calls.Count);
        Assert.Single(calls, c => !c.Contains("handler:"));
    }

    [Fact]
    public void TryEmit_FullFormMatchingASiblingOnceReordered_IsWithheld()
    {
        // `fetch(handler:scale:)` with a defaulted scale beside `fetch(scale:handler:)`: the bridge
        // declares the passed parameters before the closures, so the full form of the first is
        // `Fetch(nint scale, Action<…> handler)`, the sibling's own signature. Keyed in Swift's
        // declaration order it would look distinct and both members would declare it.
        var (method, env) = CreateBridgedMethodWithParams();
        var scale = CreateArgument("scale", new NamedTypeSpec("Swift.Int"), method.ModuleDecl!);
        scale.HasDefaultArg = true;
        method.CSSignature.Add(scale);

        var parent = (ClassDecl)method.ParentDecl!;
        var sibling = CreateMethodDecl("fetch", parent, method.ModuleDecl!, new NamedTypeSpec("Swift.Int32"),
            (ClosureTypeSpec)method.CSSignature[1].SwiftTypeSpec, "handler", "$s10TestModule7MyClassC5fetch5scaleySi_ytctF");
        sibling.CSSignature.Insert(1, CreateArgument("scale", new NamedTypeSpec("Swift.Int"), method.ModuleDecl!));

        ReportCollector.Start(method.ModuleDecl!);
        try
        {
            var (cs, _) = Emit(env);

            var signature = Assert.Single(PublicSignatures(cs));
            Assert.DoesNotContain("scale", signature);
            var report = ReportCollector.Complete();
            Assert.NotNull(report);
            Assert.Contains(report!.SkippedItems,
                i => i.Name == "fetch" && i.Details != null && i.Details.Contains("defaulted parameters is withheld"));
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    [Fact]
    public void TryEmit_FullFormMatchingASiblingsBridgedForm_IsWithheld()
    {
        // `fetch(handler:scale:flag:)` with a defaulted scale beside `fetch(scale:handler:flag:)`:
        // the full form of the first is `Fetch(nint scale, bool flag, Action<…> handler)`, and the
        // sibling, itself carried by the bridge, declares that same signature, though neither
        // declaration lists its parameters in that order.
        var (method, env) = CreateBridgedMethodWithParams();
        var module = method.ModuleDecl!;
        var scale = CreateArgument("scale", new NamedTypeSpec("Swift.Int"), module);
        scale.HasDefaultArg = true;
        method.CSSignature.Add(scale);
        method.CSSignature.Add(CreateArgument("flag", new NamedTypeSpec("Swift.Bool"), module));

        var parent = (ClassDecl)method.ParentDecl!;
        var sibling = CreateMethodDecl("fetch", parent, module, new NamedTypeSpec("Swift.Int32"),
            (ClosureTypeSpec)method.CSSignature[1].SwiftTypeSpec, "handler", "$s10TestModule7MyClassC5fetch5scale7handler4flagySi_yyctSbtF");
        sibling.CSSignature.Insert(1, CreateArgument("scale", new NamedTypeSpec("Swift.Int"), module));
        sibling.CSSignature.Add(CreateArgument("flag", new NamedTypeSpec("Swift.Bool"), module));

        ReportCollector.Start(module);
        try
        {
            var (cs, _) = Emit(env);

            var signature = Assert.Single(PublicSignatures(cs));
            Assert.DoesNotContain("scale", signature);
            var report = ReportCollector.Complete();
            Assert.NotNull(report);
            Assert.Contains(report!.SkippedItems,
                i => i.Name == "fetch" && i.Details != null && i.Details.Contains("defaulted parameters is withheld"));
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    [Fact]
    public void TryEmit_FullFormSpelledAsItsOwnDeclaredKey_StillMeetsASiblingsBridgedForm()
    {
        // `fetch(scale:flag:handler:)` with a defaulted scale already lists its closure last, so its
        // full form spells its own declared key. The sibling `fetch(scale:handler:flag:)`, carried by
        // the bridge, declares that same `Fetch(nint, bool, Action<…>)`.
        var (method, env) = CreateBridgedMethodWithParams(
            ("scale", new NamedTypeSpec("Swift.Int"), true),
            ("flag", new NamedTypeSpec("Swift.Bool"), false));
        var module = method.ModuleDecl!;
        var sibling = CreateMethodDecl("fetch", (ClassDecl)method.ParentDecl!, module, new NamedTypeSpec("Swift.Int32"),
            (ClosureTypeSpec)method.CSSignature[3].SwiftTypeSpec, "handler", "$s10TestModule7MyClassC5fetch5scale7handler4flagySi_yyctSbtF");
        sibling.CSSignature.Insert(1, CreateArgument("scale", new NamedTypeSpec("Swift.Int"), module));
        sibling.CSSignature.Add(CreateArgument("flag", new NamedTypeSpec("Swift.Bool"), module));

        ReportCollector.Start(module);
        try
        {
            var (cs, _) = Emit(env);

            var signature = Assert.Single(PublicSignatures(cs));
            Assert.DoesNotContain("scale", signature);
            var report = ReportCollector.Complete();
            Assert.Contains(report!.SkippedItems,
                i => i.Name == "fetch" && i.Details != null && i.Details.Contains("defaulted parameters is withheld"));
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    [Fact]
    public void TryEmit_SiblingTheBridgeCannotCarry_IsKeyedAsItDeclares()
    {
        // The same pair, but the sibling throws: the bridge does not carry it, so it keeps its
        // declared order `Fetch(Action<…>, nint, bool)` and the full form does not collide with it.
        var (method, env) = CreateBridgedMethodWithParams(
            ("scale", new NamedTypeSpec("Swift.Int"), true),
            ("flag", new NamedTypeSpec("Swift.Bool"), false));
        var module = method.ModuleDecl!;
        var sibling = CreateMethodDecl("fetch", (ClassDecl)method.ParentDecl!, module, new NamedTypeSpec("Swift.Int32"),
            (ClosureTypeSpec)method.CSSignature[3].SwiftTypeSpec, "handler", "$s10TestModule7MyClassC5fetch7handler5scale4flagyyyc_SiSbtKF");
        sibling.CSSignature.Add(CreateArgument("scale", new NamedTypeSpec("Swift.Int"), module));
        sibling.CSSignature.Add(CreateArgument("flag", new NamedTypeSpec("Swift.Bool"), module));
        sibling.Throws = true;

        var (cs, _) = Emit(env);

        Assert.Equal(2, PublicSignatures(cs).Count);
        Assert.Single(PublicSignatures(cs), sig => sig.Contains("scale"));
    }

    [Fact]
    public void TryEmit_NoDefaults_EmitsOnlyThePrimaryForm()
    {
        var (_, env) = CreateBridgedMethodWithParams(("key", new NamedTypeSpec("Swift.Int32"), false));

        var (cs, swift) = Emit(env);

        Assert.Single(PublicSignatures(cs));
        Assert.Single(swift.Split('\n'), l => l.Contains(".fetch("));
    }

    private static TypeDatabase CreateTypeDatabase()
    {
        var typeDatabase = new TypeDatabase();

        // Swift module — primitives
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "IntPtr"),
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
        typeDatabase.AddModuleDatabase(swiftModule);

        // Foundation module — ObjC-bridged
        var foundationModule = new ModuleTypeDatabase("Foundation", "/usr/lib/swift/libswiftFoundation.dylib");
        foundationModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Foundation.NSError"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "NSError"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.NSError"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.ObjCBridged | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        typeDatabase.AddModuleDatabase(foundationModule);

        // TestModule — user types
        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.MyClass"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "MyClass"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyClass"),
                MetadataAccessor = "$s10TestModule7MyClassCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.DataResponse"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "DataResponse"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.DataResponse"),
                MetadataAccessor = "$s10TestModule12DataResponseVMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Struct
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.MyData"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "MyData"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyData"),
                MetadataAccessor = "$s10TestModule6MyDataCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        // Complex enum for closure bridge testing
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.MyError"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "MyError"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyError"),
                MetadataAccessor = "$s10TestModule7MyErrorOMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Enum
            });
        // Simple enum — blittable integer, NOT supported in MCB pointer ABI
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Direction"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Direction"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Direction"),
                MetadataAccessor = "$s10TestModule9DirectionOMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
                Kind = TypeRecordKind.Enum
            });
        typeDatabase.AddModuleDatabase(testModule);

        return typeDatabase;
    }

    private static ClassDecl CreateClassDecl(string name, ModuleDecl moduleDecl)
    {
        var classDecl = new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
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
        moduleDecl.Types.Add(classDecl);
        return classDecl;
    }

    private static ClassDecl CreateGenericClassDecl(string name, ModuleDecl moduleDecl, params string[] typeParams)
    {
        var classDecl = new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}CN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = typeParams.Select(tp =>
                new GenericArgumentDecl(tp, tp, new List<GenericParameterConformance>(), new List<GenericParameterConformance>()))
                .ToList(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
        moduleDecl.Types.Add(classDecl);
        return classDecl;
    }

    /// <summary>
    /// Creates a method with a single closure parameter.
    /// </summary>
    private static MethodDecl CreateMethodDecl(
        string name, ClassDecl parentDecl, ModuleDecl moduleDecl,
        TypeSpec returnType, ClosureTypeSpec closureType, string closureParamName,
        string? mangledName = null)
    {
        var method = new MethodDecl
        {
            Name = name,
            MangledName = mangledName ?? $"$s10TestModule7MyClassC{name.Length}{name}yACyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateArgument(string.Empty, returnType, moduleDecl),
                CreateArgument(closureParamName, closureType, moduleDecl)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);
        return method;
    }

    /// <summary>
    /// Creates a method with a non-closure param + a closure parameter.
    /// </summary>
    private static MethodDecl CreateMethodDeclWithNonClosureParam(
        string name, ClassDecl parentDecl, ModuleDecl moduleDecl,
        TypeSpec returnType, ClosureTypeSpec closureType, string closureParamName,
        TypeSpec nonClosureType, string nonClosureParamName)
    {
        var method = new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule7MyClassC{name.Length}{name}yACyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateArgument(string.Empty, returnType, moduleDecl),
                CreateArgument(nonClosureParamName, nonClosureType, moduleDecl),
                CreateArgument(closureParamName, closureType, moduleDecl)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);
        return method;
    }

    /// <summary>
    /// Creates a method with two closure parameters.
    /// </summary>
    private static MethodDecl CreateMethodDeclWithTwoClosures(
        string name, ClassDecl parentDecl, ModuleDecl moduleDecl,
        TypeSpec returnType,
        ClosureTypeSpec closure1, string closure1Name,
        ClosureTypeSpec closure2, string closure2Name)
    {
        var method = new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule7MyClassC{name.Length}{name}yACyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateArgument(string.Empty, returnType, moduleDecl),
                CreateArgument(closure1Name, closure1, moduleDecl),
                CreateArgument(closure2Name, closure2, moduleDecl)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);
        return method;
    }

    private static ArgumentDecl CreateArgument(string name, TypeSpec typeSpec, ModuleDecl moduleDecl)
    {
        return new ArgumentDecl
        {
            SwiftTypeSpec = typeSpec,
            Name = name,
            PrivateName = string.Empty,
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };
    }

    /// <summary>
    /// Creates a type database with extended types for classifier tests:
    /// FrozenPoint (frozen struct), FrozenContainer (frozen + memory), Foundation.URL (native-remapped).
    /// Each module has its own separate database since TypeDatabase rejects duplicate modules.
    /// </summary>
    private static TypeDatabase CreateTypeDatabaseWithExtendedTypes()
    {
        var typeDatabase = new TypeDatabase();

        // Swift module — primitives
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "IntPtr"),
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
        typeDatabase.AddModuleDatabase(swiftModule);

        // Foundation module — ObjC-bridged + native-remapped
        var foundationModule = new ModuleTypeDatabase("Foundation", "/usr/lib/swift/libswiftFoundation.dylib");
        foundationModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Foundation.NSError"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "NSError"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.NSError"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.ObjCBridged | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        foundationModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Foundation.URL"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "URL"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.URL"),
                MetadataAccessor = "$s10Foundation3URLVMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct,
                NativeTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "NSUrl")
            });
        typeDatabase.AddModuleDatabase(foundationModule);

        // TestModule — all test types in one module
        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.MyClass"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "MyClass"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyClass"),
                MetadataAccessor = "$s10TestModule7MyClassCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.DataResponse"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "DataResponse"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.DataResponse"),
                MetadataAccessor = "$s10TestModule12DataResponseVMa",
                Flags = TypeRecordFlags.None, // Non-frozen struct
                Kind = TypeRecordKind.Struct
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.MyData"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "MyData"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyData"),
                MetadataAccessor = "$s10TestModule6MyDataCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.FrozenPoint"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "FrozenPoint"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.FrozenPoint"),
                MetadataAccessor = "$s10TestModule11FrozenPointVMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.FrozenContainer"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "FrozenContainer"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.FrozenContainer"),
                MetadataAccessor = "$s10TestModule15FrozenContainerVMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(testModule);

        return typeDatabase;
    }

    /// <summary>
    /// Creates a type database with Result-related types for eligibility/emission tests:
    /// Swift.Result, TestModule.ImageRequest (non-frozen struct), TestModule.MyError (non-simple enum),
    /// plus all extended types.
    /// </summary>
    private static TypeDatabase CreateTypeDatabaseWithResultTypes()
    {
        var typeDatabase = new TypeDatabase();

        // Swift module — primitives + Result
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "IntPtr"),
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
            SwiftTypeName.FromModuleQualifiedName("Swift.Result"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift.Runtime", "SwiftResult"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Result"),
                MetadataAccessor = "$ss6ResultOMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Enum
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        // Foundation module — ObjC-bridged + native-remapped
        var foundationModule = new ModuleTypeDatabase("Foundation", "/usr/lib/swift/libswiftFoundation.dylib");
        foundationModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Foundation.NSError"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "NSError"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.NSError"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.ObjCBridged | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        foundationModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Foundation.URL"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "URL"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.URL"),
                MetadataAccessor = "$s10Foundation3URLVMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct,
                NativeTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "NSUrl")
            });
        typeDatabase.AddModuleDatabase(foundationModule);

        // TestModule — all types including cross-module Result types
        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.MyClass"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "MyClass"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyClass"),
                MetadataAccessor = "$s10TestModule7MyClassCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.DataResponse"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "DataResponse"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.DataResponse"),
                MetadataAccessor = "$s10TestModule12DataResponseVMa",
                Flags = TypeRecordFlags.None, // Non-frozen struct
                Kind = TypeRecordKind.Struct
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.MyData"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "MyData"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyData"),
                MetadataAccessor = "$s10TestModule6MyDataCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.FrozenPoint"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "FrozenPoint"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.FrozenPoint"),
                MetadataAccessor = "$s10TestModule11FrozenPointVMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.ImageRequest"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "ImageRequest"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.ImageRequest"),
                MetadataAccessor = "$s10TestModule12ImageRequestVMa",
                Flags = TypeRecordFlags.None, // Non-frozen struct
                Kind = TypeRecordKind.Struct
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.MyError"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "MyError"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyError"),
                MetadataAccessor = "$s10TestModule7MyErrorOMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement, // Non-simple enum
                Kind = TypeRecordKind.Enum
            });
        typeDatabase.AddModuleDatabase(testModule);

        return typeDatabase;
    }

    private static StructDecl CreateStructDecl(string name, ModuleDecl moduleDecl)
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
            IsFrozen = false,
            MetadataAccessor = $"$s10TestModule{name.Length}{name}VMa",
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
        moduleDecl.Types.Add(structDecl);
        return structDecl;
    }

    /// <summary>
    /// Creates a method with a single closure parameter on any TypeDecl (class or struct).
    /// </summary>
    private static MethodDecl CreateMethodDeclOnTypeDecl(
        string name, TypeDecl parentDecl, ModuleDecl moduleDecl,
        TypeSpec returnType, ClosureTypeSpec closureType, string closureParamName)
    {
        var method = new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{parentDecl.Name.Length}{parentDecl.Name}V{name.Length}{name}yF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateArgument(string.Empty, returnType, moduleDecl),
                CreateArgument(closureParamName, closureType, moduleDecl)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);
        return method;
    }
}
