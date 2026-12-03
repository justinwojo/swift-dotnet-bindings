// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

public class ConstructorHandlerOutputTests
{
    [Fact]
    public void Emit_GenericConstructor_SkippedBecauseCSharpDoesNotSupportGenericConstructors()
    {
        // C# does not allow generic constructors. A Swift init<T: Loadable>() on a
        // non-generic type has method-own generic params that can't be represented.
        // This gate is in MemberValidationPipeline.
        var typeDatabase = CreateTypeDatabase();
        RegisterProtocol(typeDatabase, "TestModule.Loadable", TypeRecordFlags.None);

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Point", moduleDecl);
        var constructor = CreateConstructorDecl(
            "init",
            parentDecl,
            moduleDecl,
            genericParameters: new List<GenericArgumentDecl>
            {
                CreateGenericArgumentWithProtocolConformance("T", "TestModule.Loadable")
            });

        var pipeline = new MemberValidationPipeline(typeDatabase);
        var result = pipeline.ValidateMethodEmission(constructor, null);

        Assert.False(result.ShouldEmit);
        Assert.Equal(SkipReason.UnsupportedSignature, result.Reason);
        Assert.Contains("generic constructors", result.Details!);
    }

    [Fact]
    public void Emit_ThrowingConstructor_EmitsSwiftErrorPath()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Point", moduleDecl);
        var constructor = CreateConstructorDecl("init", parentDecl, moduleDecl, throws: true);

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        Assert.Contains("ref SwiftError swiftError", csOutput);
        Assert.Contains("if (swiftError.Value != null)", csOutput);
        // Untyped throws uses SwiftMarshal.ThrowSwiftError (consolidates description read + release + throw)
        Assert.Contains("SwiftMarshal.ThrowSwiftError", csOutput);
        Assert.Contains("SBW_GetErrorDescription", csOutput);
        Assert.Contains("SBW_ReleaseError", csOutput);
    }

    [Fact]
    public void Emit_ConstructorWithEscapingClosure_EmitsClosureMarshalling()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Point", moduleDecl);

        var closureType = new ClosureTypeSpec(
            arguments: new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int") }),
            returnType: TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));

        var constructor = CreateConstructorDecl(
            "init",
            parentDecl,
            moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("callback", closureType, moduleDecl)
            });

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        // Cdecl closure wrapper: separate IntPtr params instead of SwiftClosureData
        Assert.DoesNotContain("SwiftClosureData", csOutput);
        Assert.Contains("GCHandle callbackHandle", csOutput);
        Assert.Contains("IntPtr callbackFuncPtr", csOutput);
        Assert.Contains("IntPtr callbackContext", csOutput);
    }

    [Fact]
    public void Emit_ConstructorWithUnknownParameterType_SkipsEmission()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Point", moduleDecl);
        var constructor = CreateConstructorDecl(
            "init",
            parentDecl,
            moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("unknown", new NamedTypeSpec("Missing.Type"), moduleDecl)
            });

        var (csOutput, swiftOutput) = EmitConstructor(constructor, typeDatabase);

        // No binding code emitted — only unsupported comment
        Assert.DoesNotContain("public", csOutput);
        Assert.Contains("// Unsupported:", csOutput);
        Assert.Equal(string.Empty, swiftOutput);
    }

    #region Class Constructor Tests

    [Fact]
    public void Emit_ClassConstructor_EmitsProperConstructorSignature()
    {
        // Non-frozen class constructors should emit as C# constructors, not instance methods.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Animal", moduleDecl, typeDatabase);
        var constructor = CreateConstructorDeclForClass(
            "init",
            parentDecl,
            moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("age", new NamedTypeSpec("Swift.Int"), moduleDecl)
            });

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        // Should emit constructor syntax, not instance method
        Assert.Contains("public Animal(", csOutput);
        // Should NOT contain a return type (constructors don't have one)
        Assert.DoesNotContain("TestModule.Animal Init(", csOutput);
        Assert.DoesNotContain("return ", csOutput);
    }

    [Fact]
    public void Emit_ClassConstructor_UsesThickMetatypeSelfAndReturnsTheHandleDirectly()
    {
        // Class constructors return a pointer in-register (not via SwiftIndirectResult).
        // The P/Invoke returns IntPtr, which is stored in _handle via SwiftClassHandle.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Animal", moduleDecl, typeDatabase);
        var constructor = CreateConstructorDeclForClass("init", parentDecl, moduleDecl);

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        Assert.Contains("_handle = new SwiftClassHandle<Animal>", csOutput);
        // A C# subclass built through this constructor is recorded as the instance's managed peer,
        // so Swift handing the instance back returns the caller's own object. The declaring type is
        // passed so the runtime can tell a subclass instance from an instance of Animal itself.
        Assert.Contains("SwiftMarshal.TrackManagedSubclassPeer(this, typeof(Animal), _handle);", csOutput);
        Assert.True(
            csOutput.IndexOf("_handle = new SwiftClassHandle<Animal>", StringComparison.Ordinal)
                < csOutput.IndexOf("TrackManagedSubclassPeer(", StringComparison.Ordinal),
            "the peer must be recorded after the handle adopts the instance");
        Assert.DoesNotContain("SwiftIndirectResult", csOutput);
        Assert.Contains("var result =", csOutput);

        // Pin the contract, not merely the presence of the words: the metatype must be a declared
        // P/Invoke parameter typed SwiftSelf (which is what puts it in the self register rather than
        // in the next general-purpose argument register) on a CallConvSwift import, and the call must
        // pass this class's own metadata into it.
        Assert.Contains("CallConvSwift", csOutput);
        Assert.Contains("SwiftSelf _metatypeSelf)", csOutput);
        Assert.Contains(
            "new SwiftSelf((void*)SwiftObjectHelper<Animal>.GetTypeMetadata().Handle)", csOutput);
    }

    [Fact]
    public void Emit_StructConstructor_DoesNotPassMetatypeSelf()
    {
        // The positive control for the gate above. A struct initializer returns its value
        // directly and allocates nothing, so it carries no metatype — adding one here would
        // shift every argument the callee reads.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Point", moduleDecl);
        var constructor = CreateConstructorDecl("init", parentDecl, moduleDecl);

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        Assert.DoesNotContain("GetTypeMetadata()", csOutput);
    }

    [Fact]
    public void Emit_ClassConstructorWithEnumParam_UsesIntPtrInPInvoke()
    {
        // Class constructors should handle enum parameters the same as struct constructors.
        var typeDatabase = CreateTypeDatabase();
        RegisterEnumType(typeDatabase);
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Animal", moduleDecl, typeDatabase);
        var constructor = CreateConstructorDeclForClass(
            "init",
            parentDecl,
            moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("variant", new NamedTypeSpec("TestModule.Variant"), moduleDecl)
            });

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        Assert.Contains("public Animal(", csOutput);
        // The partial P/Invoke should use IntPtr for the enum parameter
        var lines = csOutput.Split('\n');
        var externLine = Array.Find(lines, line => line.Contains("partial", StringComparison.Ordinal) && line.Contains("PInvoke_", StringComparison.Ordinal));
        Assert.NotNull(externLine);
        Assert.Contains("IntPtr", externLine);
        Assert.DoesNotContain("TestModule.Variant", externLine);
    }

    /// <summary>
    /// A constructor's enum argument crosses as the pointer to the payload its wrapper owns, so
    /// the argument is held until the initializer call has returned.
    /// </summary>
    [Fact]
    public void Emit_ClassConstructorWithPayloadEnumParam_HoldsTheArgumentUntilTheCallReturns()
    {
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AddOutOfModuleTypes(new[]
        {
            (identifier: SwiftTypeName.FromModuleQualifiedName("TestModule.Shape"), record: new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Shape"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Shape"),
                MetadataAccessor = "$s10TestModule5ShapeOMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Enum
            })
        });
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Animal", moduleDecl, typeDatabase);
        var constructor = CreateConstructorDeclForClass(
            "init",
            parentDecl,
            moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("shape", new NamedTypeSpec("TestModule.Shape"), moduleDecl)
            });

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        BorrowedOwnerAssert.HeldAfter(csOutput, "shape.Payload.DangerousGetHandle()", "shape");
    }

    [Fact]
    public void Emit_FailableClassConstructor_WithoutWrapper_IsSkippedFailClosed()
    {
        // A failable CLASS init with no @_cdecl wrapper available (Direct generation mode — no
        // companion wrapper library) has no ABI-correct surface. The Swift-native allocating
        // initializer returns Optional<Self> as a single nullable pointer in the result register and
        // reads Self.Type metadata from the Swift self/context register; a plain CallConvSwift P/Invoke
        // shaped as an indirect result (SwiftIndirectResult) supplies neither, so the emitted factory
        // would allocate an object with a garbage metadata pointer and fault at the first swift_release.
        // The generator must therefore SKIP the member with an Unsupported comment and emit no factory
        // and no indirect-result P/Invoke. (A WRAPPED failable class init returns the nullable retained
        // pointer directly and is correct — see the XCFramework-mode test below.)
        var typeDatabase = CreateTypeDatabase(); // Direct mode: no AsyncLibraryName => no wrapper available
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Animal", moduleDecl, typeDatabase);
        var constructor = CreateConstructorDeclForClass("init", parentDecl, moduleDecl, isFailable: true);

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        // Skipped with a loud Unsupported comment naming the failable-class-without-wrapper reason...
        Assert.Contains("// Unsupported:", csOutput);
        Assert.Contains("failable class initializer without a @_cdecl wrapper", csOutput);
        // ...and emits NO factory and NONE of the broken direct/indirect P/Invoke shape.
        Assert.DoesNotContain("public static bool TryCreate(", csOutput);
        Assert.DoesNotContain("SwiftIndirectResult", csOutput);
    }

    [Fact]
    public void Emit_FailableClassConstructor_WithWrapper_EmitsTryCreateReturningIntPtr()
    {
        // In XCFramework mode a failable CLASS init routes through a @_cdecl free-function wrapper that
        // returns the nullable retained class pointer DIRECTLY (UnsafeMutableRawPointer?, nil == failure)
        // — exactly like a non-failable class init. So the C# P/Invoke must return IntPtr (Zero ==
        // failure) with NO leading resultPtr buffer and NO SwiftIndirectResult, and TryCreate gates on
        // IntPtr.Zero. A leading resultPtr or an indirect-result shape would shift every real argument
        // one slot and corrupt the call.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings"; // XCFramework mode => wrapper available
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Animal", moduleDecl, typeDatabase);
        var constructor = CreateConstructorDeclForClass("init", parentDecl, moduleDecl, isFailable: true);

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        Assert.Contains("public static bool TryCreate(", csOutput);
        Assert.Contains("out Animal result)", csOutput);
        Assert.DoesNotContain("SwiftIndirectResult", csOutput);

        // The P/Invoke returns IntPtr directly (no leading resultPtr buffer param).
        var lines = csOutput.Split('\n');
        var externLine = Array.Find(lines, l => l.Contains("partial", StringComparison.Ordinal) && l.Contains("PInvoke_", StringComparison.Ordinal));
        Assert.NotNull(externLine);
        Assert.Contains("IntPtr", externLine);
        Assert.DoesNotContain("resultPtr", externLine);
        Assert.DoesNotContain("SwiftIndirectResult", externLine);

        // Failure is signalled by a null pointer, not an Optional enum tag.
        Assert.Contains("IntPtr.Zero", csOutput);

        // Behavioral invariant (the whole-binding compile break this fixes): the local that receives
        // the @_cdecl P/Invoke's IntPtr return must be a DIFFERENT identifier than the `out ... result`
        // parameter. If they share the name, the IntPtr local shadows the out param (CS0136), the out
        // param is never assigned (CS0177), and `result = new Animal((SwiftHandle)result)` mixes the two
        // types (CS0029). Extract the declared P/Invoke-return local and assert it is not "result".
        var pinvokeReturnLine = Array.Find(
            lines,
            l => l.TrimStart().StartsWith("var ", StringComparison.Ordinal) && l.Contains("= PInvoke_", StringComparison.Ordinal));
        Assert.NotNull(pinvokeReturnLine);
        var declaredLocal = pinvokeReturnLine!.TrimStart().Substring("var ".Length).Split(' ')[0];
        Assert.NotEqual("result", declaredLocal);
        // The out param itself is still assigned from the constructed instance and the nil sentinel.
        Assert.Contains("result = new Animal(", csOutput);
        Assert.Contains("result = default!;", csOutput);
    }

    [Fact]
    public void Emit_FailableClassConstructor_WithWrapper_ParamProjectedAsResult_AllIdentifiersDistinct()
    {
        // The wrapped failable-class TryCreate body coordinates THREE identifiers: the projected
        // constructor parameter(s), the `out T` result parameter, and the local that receives the
        // @_cdecl P/Invoke's IntPtr return. The out-param name and the P/Invoke return local are chosen
        // in two SEPARATE places that must agree — WrapperEmitter.FailableFactory (out param) and
        // MethodMarshalPlanBuilder.ResolveReturnLocalName (P/Invoke local). The general WithWrapper test
        // above only covers the common case where no parameter is named "result". This pins the
        // adversarial case where a Swift init? parameter ITSELF projects to the C# name "result",
        // forcing BOTH the out param and the P/Invoke local to step away from it. If either site failed
        // to avoid the collision the generated binding would not compile (CS0100 duplicate parameter,
        // CS0136 shadowing, or CS0177 unassigned out).
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings"; // XCFramework mode => wrapper available
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Animal", moduleDecl, typeDatabase);
        var constructor = CreateConstructorDeclForClass(
            "init",
            parentDecl,
            moduleDecl,
            isFailable: true,
            parameters: new List<ArgumentDecl>
            {
                // PrivateName "result" projects straight to the C# parameter name "result".
                CreateArgument("result", new NamedTypeSpec("Swift.Int"), moduleDecl)
            });

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        var lines = csOutput.Split('\n');

        // The factory is still emitted.
        var sigLine = Array.Find(lines, l => l.Contains("static bool TryCreate(", StringComparison.Ordinal));
        Assert.NotNull(sigLine);

        // The input parameter keeps its projected name "result"...
        Assert.Matches(@"TryCreate\([^,)]*\bresult\b", sigLine!);
        // ...and the out parameter stepped to a DISTINCT identifier (not the colliding "result").
        var outMatch = System.Text.RegularExpressions.Regex.Match(sigLine!, @"out Animal (\w+)\)");
        Assert.True(outMatch.Success, $"could not find `out Animal <name>)` in: {sigLine}");
        var outName = outMatch.Groups[1].Value;
        Assert.NotEqual("result", outName);

        // The P/Invoke return local is distinct from BOTH the input param and the out param.
        var pinvokeReturnLine = Array.Find(
            lines,
            l => l.TrimStart().StartsWith("var ", StringComparison.Ordinal) && l.Contains("= PInvoke_", StringComparison.Ordinal));
        Assert.NotNull(pinvokeReturnLine);
        var pinvokeLocal = pinvokeReturnLine!.TrimStart().Substring("var ".Length).Split(' ')[0];
        Assert.NotEqual("result", pinvokeLocal);
        Assert.NotEqual(outName, pinvokeLocal);

        // The out param is assigned on both the success and nil paths, keyed off the P/Invoke local.
        Assert.Contains($"{outName} = new Animal(", csOutput);
        Assert.Contains($"{outName} = default!;", csOutput);
        Assert.Contains($"if ({pinvokeLocal} == IntPtr.Zero)", csOutput);
    }

    [Fact]
    public void Emit_FailableClassConstructorWithConventionCClosure_IsSkippedAsUnsupported()
    {
        // Direct mode (no companion wrapper library): a constructor taking a non-optional
        // @convention(c) closure has no ABI-correct surface. No wrapper exists to pass the C function
        // pointer through and the closure denies it a native thunk, so the only path left is a direct
        // CallConvSwift call against the raw init symbol — which cannot deliver an allocating class
        // init's hidden metatype nor decode a failable Optional<Self> return. Emitting it would
        // compile but fault at runtime (class: nil/SIGSEGV; frozen struct: uninitialized read), so
        // the generator must SKIP the member with an Unsupported comment and emit no factory. In
        // xcframework mode the constructor wrapper claims the same shape (see
        // Emit_ConventionCConstructor_XCFrameworkMode_PassesPointerThroughWrapper).
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Loader", moduleDecl, typeDatabase);

        // @convention(c) (Int) -> Void  (NON-optional)
        var closureType = new ClosureTypeSpec(
            arguments: new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int") }),
            returnType: TupleTypeSpec.Empty);
        var conventionAttr = new TypeSpecAttribute("convention");
        conventionAttr.Parameters.Add("c");
        closureType.Attributes.Add(conventionAttr);

        var constructor = CreateConstructorDeclForClass(
            "init",
            parentDecl,
            moduleDecl,
            isFailable: true,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("callback", closureType, moduleDecl)
            });

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        // The member is skipped with a loud Unsupported comment naming the exact reason...
        Assert.Contains("// Unsupported:", csOutput);
        Assert.Contains("@convention(c) closure parameter cannot be ABI-correctly bound in a constructor", csOutput);
        // ...and NO callable factory is emitted (the broken direct-call path never reaches the body).
        Assert.DoesNotContain("public static bool TryCreate(", csOutput);
        Assert.DoesNotContain("Marshal.GetFunctionPointerForDelegate", csOutput);
    }

    [Fact]
    public void Emit_NonFailableClassConstructorWithConventionCClosure_IsSkipped()
    {
        // Direct mode. The skip is keyed on the unbindable @convention(c)-closure shape, NOT on
        // failability: an allocating class init's hidden metatype cannot be delivered over the direct
        // CallConvSwift call regardless of whether the init returns Self or Optional<Self>. A
        // non-failable init of this shape is therefore just as broken and must be skipped too. This
        // pins that the skip is not accidentally gated on init? (failable) — a plain `init` with a
        // non-optional conv-c closure is skipped the same way.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("EagerLoader", moduleDecl, typeDatabase);

        // @convention(c) (Int) -> Void  (NON-optional)
        var closureType = new ClosureTypeSpec(
            arguments: new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int") }),
            returnType: TupleTypeSpec.Empty);
        var conventionAttr = new TypeSpecAttribute("convention");
        conventionAttr.Parameters.Add("c");
        closureType.Attributes.Add(conventionAttr);

        var constructor = CreateConstructorDeclForClass(
            "init",
            parentDecl,
            moduleDecl,
            isFailable: false,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("callback", closureType, moduleDecl)
            });

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        Assert.Contains("// Unsupported:", csOutput);
        Assert.Contains("@convention(c) closure parameter cannot be ABI-correctly bound in a constructor", csOutput);
        // No factory of either failability shape, and the closure never reaches marshalling.
        Assert.DoesNotContain("public static bool TryCreate(", csOutput);
        Assert.DoesNotContain("Marshal.GetFunctionPointerForDelegate", csOutput);
        Assert.DoesNotContain("_convC_", csOutput);
    }

    [Fact]
    public void Emit_ConstructorWithConventionCClosureAndDebugParam_IsStillSkipped()
    {
        // Direct mode. A #file/#line debug parameter triggers EmitDebugParamWrapper, which sets
        // UsesWrapperLibrary on the constructor. The conv-c skip must run BEFORE that wrapper and
        // must NOT gate on UsesWrapperLibrary — otherwise a constructor that pairs a non-optional
        // @convention(c) closure with a defaulted debug parameter would slip past the skip, emit a
        // wrapper with no slot-save declaration, and reference an undeclared `_delSaved` (CS0103) /
        // fault at runtime. This pins that a debug parameter cannot route the broken shape around the
        // skip.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Logger", moduleDecl, typeDatabase);

        // @convention(c) (Int32) -> Int32  (NON-optional)
        var closureType = new ClosureTypeSpec(
            arguments: new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int32") }),
            returnType: new NamedTypeSpec("Swift.Int32"));
        var conventionAttr = new TypeSpecAttribute("convention");
        conventionAttr.Parameters.Add("c");
        closureType.Attributes.Add(conventionAttr);

        // #file debug parameter (HasDefaultArg + StaticString) — drives EmitDebugParamWrapper, which
        // sets UsesWrapperLibrary before the constructor reaches the (former) late skip gate.
        var debugArg = new ArgumentDecl
        {
            SwiftTypeSpec = new NamedTypeSpec("Swift.StaticString"),
            Name = "file",
            PrivateName = "file",
            HasDefaultArg = true,
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };

        var constructor = CreateConstructorDeclForClass(
            "init",
            parentDecl,
            moduleDecl,
            isFailable: true,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("validate", closureType, moduleDecl),
                debugArg
            });

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        Assert.Contains("// Unsupported:", csOutput);
        Assert.Contains("@convention(c) closure parameter cannot be ABI-correctly bound in a constructor", csOutput);
        Assert.DoesNotContain("public static bool TryCreate(", csOutput);
        // The broken shape's tell — a slot restore referencing a never-declared save local.
        Assert.DoesNotContain("_delSaved", csOutput);
    }

    [Fact]
    public void Emit_MultiClosureConstructorWithConventionCClosure_AbiJsonSourced_IsSkipped()
    {
        // Direct mode. ABI-JSON-sourced closure specs do NOT carry the @convention(c) attribute, so
        // the only signal is the demangled CFunctionPointer node. The per-parameter classifier disables that
        // mangled fallback when a method has >1 closure (the node could belong to a different
        // parameter), so a constructor with TWO closures where one is non-optional @convention(c)
        // would slip past a count-limited check. The skip instead uses the whole-method
        // MethodHasConventionCClosure signal (count-independent), gated on the presence of a
        // non-optional closure parameter, so the multi-closure shape is still skipped. The mangled
        // name below is a real allocating-init symbol for
        //   init?(_ validate: @convention(c) (Int32) -> Int32, onDone done: (Int32) -> Void)
        // (the XC node is the @convention(c) closure, XE the Swift one); neither C# closure spec
        // carries the convention attribute here, mirroring ABI JSON.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("MultiClosureLoader", moduleDecl, typeDatabase);

        var convCClosure = new ClosureTypeSpec(
            arguments: new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int32") }),
            returnType: new NamedTypeSpec("Swift.Int32"));
        var swiftClosure = new ClosureTypeSpec(
            arguments: new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int32") }),
            returnType: TupleTypeSpec.Empty);

        var constructor = CreateConstructorDeclForClass(
            "init",
            parentDecl,
            moduleDecl,
            isFailable: true,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("validate", convCClosure, moduleDecl),
                CreateArgument("done", swiftClosure, moduleDecl)
            },
            // Real allocating-init mangled name carrying a CFunctionPointer (XC) closure + a Swift
            // (XE) closure — the only conv-c signal for an ABI-JSON-sourced multi-closure init.
            mangledName: "$s2mc18MultiClosureLoaderC_6onDoneACSgs5Int32VAGXC_yAGXEtcfC");

        // Sanity: the whole-method signal must actually fire for this symbol, else the test would
        // pass vacuously regardless of the skip's count-independence.
        var closureHandler = new ClosureHandler(typeDatabase);
        Assert.True(closureHandler.MethodHasConventionCClosure(constructor.MangledName),
            "the mangled name must demangle to a CFunctionPointer node");

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        Assert.Contains("// Unsupported:", csOutput);
        Assert.Contains("@convention(c) closure parameter cannot be ABI-correctly bound in a constructor", csOutput);
        Assert.DoesNotContain("public static bool TryCreate(", csOutput);
    }

    [Theory]
    [InlineData("class")]
    [InlineData("failable-class")]
    [InlineData("frozen-struct")]
    public void Emit_ConventionCConstructor_XCFrameworkMode_PassesPointerThroughWrapper(string shape)
    {
        // With the companion wrapper library the constructor wrapper claims the initializer and
        // takes the C function pointer under its own @convention(c) type, so the init ABI (the
        // allocating metatype, a failable Optional<Self>) stays on the Swift side of the wrapper.
        // The slot's prior occupant is captured before the try on every constructor shape, so the
        // finally's restore never names an undeclared local (CS0103).
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var constructor = CreateConventionCConstructor(shape, moduleDecl, typeDatabase);

        var (csOutput, swiftOutput) = EmitConstructor(constructor, typeDatabase);

        Assert.DoesNotContain("// Unsupported:", csOutput);
        Assert.Contains("@_cdecl(\"SBW_TestModule_", swiftOutput);
        Assert.Contains("_ callback: @convention(c) (Swift.Int) -> Swift.", swiftOutput);
        Assert.Contains("callback: callback)", swiftOutput);
        Assert.Contains("EntryPoint = \"SBW_TestModule_", csOutput);
        Assert.DoesNotContain("CallConvSwift", csOutput);
        Assert.Matches(@"var (_convC_init_[0-9A-F]{8}_callback)_delSaved = \1_del;", csOutput);
        Assert.Matches(@"(_convC_init_[0-9A-F]{8}_callback)_del = \1_delSaved;", csOutput);
        // Declared before the try, so the finally's restore is in scope.
        Assert.Matches(@"var (_convC_init_[0-9A-F]{8}_callback)_delSaved = \1_del;\s+try\s*\{", csOutput);
    }

    [Fact]
    public void Emit_DirectConstructor_WithDebugParameter_CallsTheDebugParameterShim()
    {
        // With no constructor wrapper to claim it, the P/Invoke calls the debug-parameter shim,
        // which supplies the parameter's default, so the shim is written and is the entry point.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Logger", moduleDecl, typeDatabase);
        var constructor = CreateConstructorDeclForClass(
            "init",
            parentDecl,
            moduleDecl,
            isFailable: false,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("seed", new NamedTypeSpec("Swift.Int"), moduleDecl),
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.StaticString"),
                    Name = "file",
                    PrivateName = "file",
                    HasDefaultArg = true,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
            });

        var (csOutput, swiftOutput) = EmitConstructor(constructor, typeDatabase);

        Assert.DoesNotContain("// Unsupported:", csOutput);
        Assert.False(constructor.UsesCdeclConstructorWrapper);
        Assert.Matches(@"@_silgen_name\(""(DBG_Logger_init_[0-9A-F]{8})""\)", swiftOutput);
        var shim = System.Text.RegularExpressions.Regex.Match(swiftOutput, @"DBG_Logger_init_[0-9A-F]{8}").Value;
        Assert.Contains($"EntryPoint = \"{shim}\"", csOutput);
    }

    [Fact]
    public void Emit_DeclinedConstructor_WithDebugParameter_LeavesNoDebugParameterShim()
    {
        // A failable class initializer with neither a constructor wrapper nor a thunk is declined
        // after its debug-parameter shim is installed. The shim is written only for an initializer
        // that is emitted, so the declined one leaves nothing no caller reaches.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Logger", moduleDecl, typeDatabase);
        var constructor = CreateConstructorDeclForClass(
            "init",
            parentDecl,
            moduleDecl,
            isFailable: true,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("seed", new NamedTypeSpec("Swift.Int"), moduleDecl),
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.StaticString"),
                    Name = "file",
                    PrivateName = "file",
                    HasDefaultArg = true,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
            });

        var (csOutput, swiftOutput) = EmitConstructor(constructor, typeDatabase);

        Assert.Contains("failable class initializer without a @_cdecl wrapper", csOutput);
        Assert.DoesNotContain("DBG_", swiftOutput);
        Assert.DoesNotContain("_dbg_", swiftOutput);
    }

    [Fact]
    public void Emit_ConventionCConstructorOverloads_EachKeepsItsOwnCallbackSlot()
    {
        // Two initializers of one class that both take a C callback under the same label. Each
        // emits its own thread-static slot and thunk into the class, so the names must differ or
        // the class declares the same members twice.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");

        var slots = new[] { "class", "failable-class" }
            .Select(shape => EmitConstructor(CreateConventionCConstructor(shape, moduleDecl, typeDatabase), typeDatabase).csOutput)
            .Select(cs => System.Text.RegularExpressions.Regex.Match(cs, @"\[ThreadStatic\] private static .+? (\w+)_del;"))
            .ToArray();

        Assert.All(slots, slot => Assert.True(slot.Success, "each overload declares a callback slot"));
        Assert.NotEqual(slots[0].Groups[1].Value, slots[1].Groups[1].Value);
    }

    [Fact]
    public void Emit_ConventionCConstructor_ObjCRootedClass_InstallsTheSlotInsideTheTry()
    {
        // An NSObject-derived class runs the Swift init in a static helper. The helper installs this
        // call's delegate in the callback slot, so the install must sit inside the try whose finally
        // restores the slot: an exception thrown while marshalling a later argument would otherwise
        // leave this call's delegate in the slot for the caller.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var constructor = CreateConventionCConstructor("class", moduleDecl, typeDatabase);
        ((ClassDecl)constructor.ParentDecl!).IsObjCRooted = true;

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        Assert.Contains("CreateSwiftInstance_", csOutput);
        var slot = System.Text.RegularExpressions.Regex.Match(csOutput, @"\[ThreadStatic\] private static .+? (\w+)_del;").Groups[1].Value;
        Assert.NotEmpty(slot);
        Assert.Matches($@"var {slot}_delSaved = {slot}_del;\s+try\s*\{{[^}}]*?{slot}_del = callback;", csOutput);
        Assert.Contains($"{slot}_del = {slot}_delSaved;", csOutput);
    }

    [Fact]
    public void Emit_ConventionCConstructor_XCFrameworkMode_WithDebugParameter_WrapperLeavesItToItsDefault()
    {
        // A #file debug parameter does not keep the constructor wrapper from claiming a C callback:
        // the wrapper passes the C function pointer through and leaves the debug parameter out of
        // both its own signature and its call, so Swift fills in the default at the wrapper.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var constructor = CreateConventionCConstructor("debug-param", moduleDecl, typeDatabase);

        var (csOutput, swiftOutput) = EmitConstructor(constructor, typeDatabase);

        Assert.DoesNotContain("// Unsupported:", csOutput);
        Assert.Contains("@_cdecl(\"SBW_TestModule_Logger_init_", swiftOutput);
        Assert.Contains("_ callback: @convention(c) (Swift.Int) -> Swift.Int", swiftOutput);
        Assert.Contains("Logger(callback: callback)", swiftOutput);
        Assert.Matches(@"public static bool TryCreate\([^)]*out Logger result\)", csOutput);
        Assert.DoesNotMatch(@"TryCreate\([^)]*\bfile\b", csOutput);
        Assert.Contains("EntryPoint = \"SBW_TestModule_Logger_init_", csOutput);
        Assert.DoesNotContain("CallConvSwift", csOutput);
        Assert.Matches(@"var (_convC_init_[0-9A-F]{8}_callback)_delSaved = \1_del;\s+try\s*\{", csOutput);
        // The wrapper calls the initializer by name, so the debug-parameter shim that would forward
        // to its symbol has no caller and is not written.
        Assert.DoesNotContain("DBG_", swiftOutput);
    }

    [Fact]
    public void Emit_ConventionCConstructor_XCFrameworkMode_UnrecordedCFunctionPointer_IsStillSkipped()
    {
        // The mangled name records a C function pointer but no parameter spec carries the convention
        // (an ABI-JSON-sourced signature whose flags were unreadable), so the wrapper has no type to
        // spell it with and declines. The constructor stays skipped rather than fall to the direct
        // init call.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var constructor = CreateConventionCConstructor("unrecorded-multi-closure", moduleDecl, typeDatabase);
        var env = new MethodEnvironment(constructor, typeDatabase);
        // Every closure is one the wrapper could otherwise carry, so the missing record is the only
        // reason it declines; without this the skip could come from an unresolvable closure type.
        Assert.All(constructor.CSSignature.Skip(1),
            arg => Assert.True(env.ClosureHandler.IsSupportedClosure(env.ClosureHandler.GetClosureTypeSpec(arg)!)));
        Assert.False(env.ClosureHandler.ConventionCPointersAreMarkedParameters(constructor));

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        Assert.Contains("@convention(c) closure parameter cannot be ABI-correctly bound in a constructor", csOutput);
        Assert.DoesNotContain("public static bool TryCreate(", csOutput);
        Assert.DoesNotContain("_delSaved", csOutput);
    }

    [Theory]
    [InlineData("class")]
    [InlineData("struct")]
    [InlineData("frozen-struct")]
    public void Emit_ConventionCConstructor_GenericParent_IsSkippedWithoutAWrapper(string parentKind)
    {
        // An initializer of a generic type that takes a C callback has no wrapper to take it: the
        // constructor wrapper arms do not spell the parent's type arguments for one. Without a
        // wrapper the direct init call cannot deliver the result, so the initializer is skipped,
        // and no wrapper is emitted for it.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var genericParameter = new GenericArgumentDecl(
            "τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>());
        var callback = CreateArgument("callback",
            new ClosureTypeSpec(new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int") }), new NamedTypeSpec("Swift.Int"))
            { IsConventionC = true },
            moduleDecl);
        MethodDecl constructor;
        if (parentKind == "class")
        {
            var box = CreateClassDecl("Box", moduleDecl, typeDatabase);
            box.GenericParameters.Add(genericParameter);
            constructor = CreateConstructorDeclForClass("init", box, moduleDecl,
                parameters: new List<ArgumentDecl> { callback },
                mangledName: "$s10TestModule3BoxC8callbackACyxGS2iXC_tcfC");
        }
        else
        {
            var pair = CreateFrozenStructDecl("Pair", moduleDecl);
            pair.IsFrozen = parentKind == "frozen-struct";
            pair.GenericParameters.Add(genericParameter);
            constructor = CreateConstructorDecl("init", pair, moduleDecl,
                parameters: new List<ArgumentDecl> { callback },
                mangledName: "$s10TestModule4PairV8callbackACyxGS2iXC_tcfC");
        }

        var (csOutput, swiftOutput) = EmitConstructor(constructor, typeDatabase);

        Assert.Contains("@convention(c) closure parameter cannot be ABI-correctly bound in a constructor", csOutput);
        Assert.DoesNotContain("_delSaved", csOutput);
        Assert.DoesNotContain("@convention(c)", swiftOutput);
    }

    [Fact]
    public void Emit_ObjCRootedGenericInoutConstructor_HelperWritesBackAndReleasesTheUnreadInstance()
    {
        // An NSObject-derived generic class's initializer that takes its parameter inout runs the
        // Swift init in the static creation helper. The public constructor must forward the
        // argument by reference (the helper declares it `ref`), and the helper must write Swift's
        // value back before it returns the handle, releasing the still-unadopted instance when that
        // write-back throws.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var box = CreateClassDecl("Box", moduleDecl, typeDatabase);
        box.IsObjCRooted = true;
        var genericParameter = new GenericArgumentDecl(
            "τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>());
        box.GenericParameters.Add(genericParameter);
        var value = CreateArgument("value", new NamedTypeSpec("τ_0_0"), moduleDecl);
        value.IsInOut = true;
        value.IsGeneric = true;
        var constructor = CreateConstructorDeclForClass("init", box, moduleDecl,
            parameters: new List<ArgumentDecl> { value, CreateArgument("tag", new NamedTypeSpec("Swift.Int"), moduleDecl) },
            genericParameters: new List<GenericArgumentDecl> { genericParameter },
            mangledName: "$s10TestModule3BoxC_3tagACyxGxz_SitcfC");

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase, new PInvokeHelperContext("Box_PInvoke", new[] { "TT" }));

        Assert.False(csOutput.Contains("// Unsupported:", StringComparison.Ordinal), csOutput);
        Assert.Matches(@": base\(CreateSwiftInstance_\w+\(ref value, tag\)\)", csOutput);
        Assert.Contains("NativeHandle CreateSwiftInstance_", csOutput);
        var helper = csOutput[csOutput.IndexOf("NativeHandle CreateSwiftInstance_", StringComparison.Ordinal)..];
        var writeback = helper.IndexOf("SwiftMarshal.MarshalBorrowedValueFromSlot<", StringComparison.Ordinal);
        var release = helper.IndexOf("Arc.UnknownObjectRelease(", StringComparison.Ordinal);
        var handOver = helper.IndexOf("ObjCRuntime.NativeHandle(result)", StringComparison.Ordinal);
        Assert.True(writeback >= 0, "the helper writes Swift's value back to the ref argument");
        Assert.True(release > writeback, "a throwing write-back releases the unread instance");
        Assert.True(handOver > release, "the write-back and its release run before the helper hands the instance over");
    }

    [Fact]
    public void Emit_ObjCRootedThrowingGenericInoutConstructor_HelperRaisesSwiftsErrorWhenTheWritebackAlsoThrows()
    {
        // The throwing form of the initializer above. The helper writes the argument back before it
        // checks for Swift's error, and the write-back can throw. When Swift threw as well, Swift's
        // error is still the call's outcome: the write-back's exit raises it, which releases the error
        // Swift handed over, rather than rethrowing the write-back's own exception and orphaning it.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var box = CreateClassDecl("Box", moduleDecl, typeDatabase);
        box.IsObjCRooted = true;
        var genericParameter = new GenericArgumentDecl(
            "τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>());
        box.GenericParameters.Add(genericParameter);
        var value = CreateArgument("value", new NamedTypeSpec("τ_0_0"), moduleDecl);
        value.IsInOut = true;
        value.IsGeneric = true;
        var constructor = CreateConstructorDeclForClass("init", box, moduleDecl,
            parameters: new List<ArgumentDecl> { value, CreateArgument("tag", new NamedTypeSpec("Swift.Int"), moduleDecl) },
            genericParameters: new List<GenericArgumentDecl> { genericParameter },
            mangledName: "$s10TestModule3BoxC_3tagACyxGxz_SitKcfC");
        constructor.Throws = true;

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase, new PInvokeHelperContext("Box_PInvoke", new[] { "TT" }));

        Assert.False(csOutput.Contains("// Unsupported:", StringComparison.Ordinal), csOutput);
        Assert.Contains("NativeHandle CreateSwiftInstance_", csOutput);
        var helper = csOutput[csOutput.IndexOf("NativeHandle CreateSwiftInstance_", StringComparison.Ordinal)..];
        var writeback = helper.IndexOf("SwiftMarshal.MarshalBorrowedValueFromSlot<", StringComparison.Ordinal);
        Assert.True(writeback >= 0, helper);
        bool raisesSwiftError = false;
        for (var catchStart = helper.IndexOf("catch", writeback, StringComparison.Ordinal);
             catchStart > 0;
             catchStart = helper.IndexOf("catch", catchStart + 1, StringComparison.Ordinal))
        {
            var rethrow = helper.IndexOf("throw;", catchStart, StringComparison.Ordinal);
            var errorRaised = helper.IndexOf("SBW_ReleaseError", catchStart, StringComparison.Ordinal);
            raisesSwiftError |= rethrow > 0 && errorRaised > catchStart && errorRaised < rethrow;
        }
        Assert.True(raisesSwiftError, helper);
    }

    [Fact]
    public void Emit_ConventionCConstructor_FrozenStructWithConstParameter_IsSkippedWithoutAWrapper()
    {
        // A `_const` parameter needs a literal at the call site, so neither wrapper can forward it:
        // the constructor wrapper declines it, and the closure wrapper's frozen-struct arm would call
        // the initializer with a runtime value. The initializer stays skipped.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var swiftInt = new NamedTypeSpec("Swift.Int");
        var label = CreateArgument("label", swiftInt, moduleDecl);
        label.IsConstLiteral = true;
        var constructor = CreateConstructorDecl("init", CreateFrozenStructDecl("Point", moduleDecl), moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("callback",
                    new ClosureTypeSpec(new TupleTypeSpec(new List<TypeSpec> { swiftInt }), swiftInt) { IsConventionC = true },
                    moduleDecl),
                label
            },
            mangledName: "$s10TestModule5PointV8callback5labelACS2iXC_SitcfC");

        var (csOutput, swiftOutput) = EmitConstructor(constructor, typeDatabase);

        Assert.Contains("@convention(c) closure parameter cannot be ABI-correctly bound in a constructor", csOutput);
        Assert.DoesNotContain("@convention(c)", swiftOutput);
    }

    // Real allocating-init symbols swiftc emits for these initializers in module TestModule.
    private static MethodDecl CreateConventionCConstructor(string shape, ModuleDecl moduleDecl, TypeDatabase typeDatabase)
    {
        static ClosureTypeSpec ConventionC(TypeSpec argument, TypeSpec result) =>
            new(new TupleTypeSpec(new List<TypeSpec> { argument }), result) { IsConventionC = true };
        var swiftInt = new NamedTypeSpec("Swift.Int");
        switch (shape)
        {
            case "class":
                return CreateConstructorDeclForClass("init", CreateClassDecl("Loader", moduleDecl, typeDatabase), moduleDecl,
                    parameters: new List<ArgumentDecl> { CreateArgument("callback", ConventionC(swiftInt, TupleTypeSpec.Empty), moduleDecl) },
                    mangledName: "$s10TestModule6LoaderC8callbackACySiXC_tcfC");
            case "failable-class":
                return CreateConstructorDeclForClass("init", CreateClassDecl("Loader", moduleDecl, typeDatabase), moduleDecl,
                    isFailable: true,
                    parameters: new List<ArgumentDecl>
                    {
                        CreateArgument("seed", swiftInt, moduleDecl),
                        CreateArgument("callback", ConventionC(swiftInt, swiftInt), moduleDecl)
                    },
                    mangledName: "$s10TestModule6LoaderC4seed8callbackACSgSi_S2iXCtcfC");
            case "frozen-struct":
                return CreateConstructorDecl("init", CreateFrozenStructDecl("Point", moduleDecl), moduleDecl,
                    parameters: new List<ArgumentDecl> { CreateArgument("callback", ConventionC(swiftInt, swiftInt), moduleDecl) },
                    mangledName: "$s10TestModule5PointV8callbackACS2iXC_tcfC");
            case "debug-param":
                var debugArg = new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.StaticString"),
                    Name = "file",
                    PrivateName = "file",
                    HasDefaultArg = true,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                };
                return CreateConstructorDeclForClass("init", CreateClassDecl("Logger", moduleDecl, typeDatabase), moduleDecl,
                    isFailable: true,
                    parameters: new List<ArgumentDecl> { CreateArgument("callback", ConventionC(swiftInt, swiftInt), moduleDecl), debugArg },
                    mangledName: "$s10TestModule6LoggerC8callback4fileACSgS2iXC_s12StaticStringVtcfC");
            default:
                return CreateConstructorDeclForClass("init", CreateClassDecl("MultiClosureLoader", moduleDecl, typeDatabase), moduleDecl,
                    isFailable: true,
                    parameters: new List<ArgumentDecl>
                    {
                        CreateArgument("validate", new ClosureTypeSpec(new TupleTypeSpec(new List<TypeSpec> { swiftInt }), swiftInt), moduleDecl),
                        CreateArgument("done", new ClosureTypeSpec(new TupleTypeSpec(new List<TypeSpec> { swiftInt }), TupleTypeSpec.Empty), moduleDecl)
                    },
                    mangledName: "$s2mc18MultiClosureLoaderC_6onDoneACSgS2iXC_ySiXEtcfC");
        }
    }

    [Fact]
    public void Emit_ConstructorWithOptionalExistential_KnownProtocol_NotBlockedByExistentialGuard()
    {
        // P3: Exercises ConstructorHandler.Emit() constructor existential bypass path (line 167).
        // Optional<any KnownProtocol> should NOT set hasExistentialArg —
        // the constructor proceeds past the existential guard to normal emission.
        // It may still produce empty output due to SignatureHandler placeholder resolution
        // with a minimal TypeDatabase — this test verifies the guard path, not full emission.
        var typeDatabase = CreateTypeDatabaseWithOptionalAndProtocol();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Widget", moduleDecl);

        // Register the parent type
        typeDatabase.AddOutOfModuleTypes(new[]
        {
            (identifier: parentDecl.SwiftTypeName, record: new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Widget"),
                SwiftTypeName = parentDecl.SwiftTypeName,
                MetadataAccessor = "$s10TestModule6WidgetVMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            })
        });

        var optionalExistentialSpec = new NamedTypeSpec("Swift.Optional");
        var existentialInner = new NamedTypeSpec("TestModule.Drawable") { IsAny = true };
        optionalExistentialSpec.GenericParameters.Add(existentialInner);

        var constructor = CreateConstructorDecl("init", parentDecl, moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("renderer", optionalExistentialSpec, moduleDecl)
            });

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        // The constructor should NOT be handled by ExistentialBypass (no "ExistentialBypass" report).
        // It may still produce empty output if the signature has unresolvable types
        // (UnsupportedSignature), but NOT because of UnsupportedExistential.
        // Verify it does NOT emit an ExistentialBypass wrapper pattern.
        Assert.DoesNotContain("ExistentialBypass", csOutput);
    }

    [Fact]
    public void Emit_ConstructorWithOptionalExistential_UnknownProtocol_Skipped()
    {
        // P3: Constructor with Optional<any UnknownProtocol> — no TypeRecord registered.
        // hasExistentialArg is set, triggering ExistentialBypass or skip.
        var typeDatabase = CreateTypeDatabaseWithOptional();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Widget", moduleDecl);

        // Register the parent type
        typeDatabase.AddOutOfModuleTypes(new[]
        {
            (identifier: parentDecl.SwiftTypeName, record: new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Widget"),
                SwiftTypeName = parentDecl.SwiftTypeName,
                MetadataAccessor = "$s10TestModule6WidgetVMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            })
        });

        var optionalExistentialSpec = new NamedTypeSpec("Swift.Optional");
        var existentialInner = new NamedTypeSpec("TestModule.UnknownProtocol") { IsAny = true };
        optionalExistentialSpec.GenericParameters.Add(existentialInner);

        var constructor = CreateConstructorDecl("init", parentDecl, moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("renderer", optionalExistentialSpec, moduleDecl)
            });

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        // Constructor is skipped — no "public Widget(" constructor emitted
        Assert.DoesNotContain("public Widget(", csOutput);
    }

    #endregion

    #region @_cdecl Constructor Wrapper Integration Tests

    [Fact]
    public void Emit_PrimaryConstructor_EmitsCdeclSwiftWrapper()
    {
        // Primary constructors (not default-param overloads) must also get @_cdecl wrappers
        // when the type requires it for ABI safety (e.g., frozen struct with float fields).
        var typeDatabase = CreateTypeDatabaseWithFloatStruct();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Point", moduleDecl);
        var constructor = CreateConstructorDecl("init", parentDecl, moduleDecl);

        var (_, swiftOutput) = EmitConstructor(constructor, typeDatabase);

        // Swift output should contain the @_cdecl wrapper
        Assert.Contains("@_cdecl(\"", swiftOutput);
        Assert.Contains("SBW_TestModule_Point_init_", swiftOutput);
        Assert.Contains("resultPtr.assumingMemoryBound(to: TestModule.Point.self).initialize(to: result)", swiftOutput);
    }

    [Fact]
    public void Emit_PrimaryClassConstructor_UsesNativeThunk()
    {
        // Class constructors are thunked (not @_cdecl) — allocating init returns pointer
        // in x0 (no indirect result). Thunk puts metatype in x20 via metadata accessor.
        // Non-frozen struct params are passed as pointers (single register) — thunk-safe.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        RegisterNonFrozenStruct(typeDatabase, "TestModule.Config");
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Animal", moduleDecl, typeDatabase);
        var constructor = CreateConstructorDeclForClass("init", parentDecl, moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("config", new NamedTypeSpec("TestModule.Config"), moduleDecl)
            });

        var (csOutput, swiftOutput) = EmitConstructor(constructor, typeDatabase);

        // No @_cdecl wrapper emitted — thunk handles the ABI bridging in assembly
        Assert.DoesNotContain("@_cdecl(\"", swiftOutput);
        // C# P/Invoke uses CallConvCdecl (targets the thunk, not raw Swift symbol)
        PInvokeConventionAssert.CConvention(csOutput, "thunk_");
        // Thunk symbol in the P/Invoke entry point
        Assert.Contains("thunk_", csOutput);
    }

    [Fact]
    public void Emit_ClassConstructorWithClosureParam_FallsBackToCdecl()
    {
        // Class constructors with closure params can't be thunked (closures need Swift
        // adapter code). Falls back to @_cdecl wrapper.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Animal", moduleDecl, typeDatabase);
        var closureType = new ClosureTypeSpec(
            arguments: new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int") }),
            returnType: TupleTypeSpec.Empty);
        closureType.Attributes.Add(new TypeSpecAttribute("escaping"));
        var constructor = CreateConstructorDeclForClass("init", parentDecl, moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("handler", closureType, moduleDecl)
            });

        var (_, swiftOutput) = EmitConstructor(constructor, typeDatabase);

        Assert.Contains("@_cdecl(\"", swiftOutput);
        Assert.Contains("SBW_TestModule_Animal_init_", swiftOutput);
        Assert.Contains("Unmanaged.passRetained(result).toOpaque()", swiftOutput);
    }

    [Fact]
    public void Emit_FailableClassInitOverloadsWithoutAWrapper_EachKeepsItsOwnSkipRow()
    {
        // Two failable class initializers, neither with a @_cdecl wrapper, are refused for the same
        // reason. Every constructor is named `init`, so a row keyed by name alone stood for both and
        // the report counted one loss where the interface declares two.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Gauge", moduleDecl, typeDatabase);
        var byCount = CreateConstructorDeclForClass("init", parentDecl, moduleDecl, isFailable: true,
            parameters: new List<ArgumentDecl> { CreateArgument("count", new NamedTypeSpec("Swift.Int"), moduleDecl) },
            mangledName: "$s10TestModule5GaugeC5countACSgSi_tcfc");
        var byLimit = CreateConstructorDeclForClass("init", parentDecl, moduleDecl, isFailable: true,
            parameters: new List<ArgumentDecl> { CreateArgument("limit", new NamedTypeSpec("Swift.Int"), moduleDecl) },
            mangledName: "$s10TestModule5GaugeC5limitACSgSi_tcfc");

        ReportCollector.Reset();
        ReportCollector.Start(moduleDecl);
        EmitConstructor(byCount, typeDatabase);
        EmitConstructor(byLimit, typeDatabase);
        var report = ReportCollector.Complete();
        ReportCollector.Reset();
        Assert.NotNull(report);

        var rows = report.SkippedItems.Where(item => item.Name == "init").ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(SkipReason.NonBlittableCallConvSwift, row.Reason));
        Assert.Equal(2, rows.Select(row => row.DeclId).Distinct().Count());
    }

    [Fact]
    public void Emit_ConstructorStrippingAnOptionalAsyncClosure_ReportsTheClosureWithheld()
    {
        // An array parameter needs the constructor wrapper, which cannot carry an Optional async
        // closure, so the handler strips the closure to force the wrapper: Swift always receives
        // nil for it. Before, nothing in the report said so.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Tally", moduleDecl, typeDatabase);
        var closure = new ClosureTypeSpec(
            new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int") }),
            new NamedTypeSpec("Swift.Int")) { IsAsync = true };
        var constructor = CreateConstructorDeclForClass("init", parentDecl, moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("values", new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.Int")), moduleDecl),
                CreateArgument("transform", new NamedTypeSpec("Swift.Optional", closure), moduleDecl),
            });

        ReportCollector.Reset();
        ReportCollector.Start(moduleDecl);
        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);
        var report = ReportCollector.Complete();
        ReportCollector.Reset();
        Assert.NotNull(report);

        // Bound without the closure...
        var ctorLine = csOutput.Split('\n').Single(line => line.Contains("public Tally(", StringComparison.Ordinal));
        Assert.Contains("values", ctorLine);
        Assert.DoesNotContain("transform", ctorLine);
        // ...and the withheld closure is reported once, against the declared constructor.
        var row = Assert.Single(report.SkippedItems, item => item.Name == "init");
        Assert.Equal(SkipReason.UnsupportedClosure, row.Reason);
        Assert.Contains("'transform'", row.Details);
        Assert.Contains("withheld", row.Details);
    }

    [Fact]
    public void Emit_PrimaryConstructorWithParam_CdeclWrapperIncludesParam()
    {
        // Frozen struct with float fields → ABI-unsafe → @_cdecl required
        var typeDatabase = CreateTypeDatabaseWithFloatStruct();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Point", moduleDecl);
        var constructor = CreateConstructorDecl("init", parentDecl, moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("x", new NamedTypeSpec("Swift.Int"), moduleDecl)
            });

        var (_, swiftOutput) = EmitConstructor(constructor, typeDatabase);

        Assert.Contains("@_cdecl(\"", swiftOutput);
        Assert.Contains("_ x: Swift.Int", swiftOutput);
    }

    [Fact]
    public void Emit_PrimaryConstructor_CSharpUsesCdeclCallingConvention()
    {
        // When @_cdecl wrapper is emitted (ABI-unsafe type), C# P/Invoke should NOT use CallConvSwift
        var typeDatabase = CreateTypeDatabaseWithFloatStruct();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Point", moduleDecl);
        var constructor = CreateConstructorDecl("init", parentDecl, moduleDecl);

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        // With @_cdecl wrapper, the P/Invoke should reference the wrapper library
        Assert.Contains("SBW_TestModule_Point_init_", csOutput);
        // Should NOT have CallConvSwift — the wrapper uses C calling convention
        Assert.DoesNotContain("CallConvSwift", csOutput);
    }

    [Fact]
    public void Emit_PrimaryConstructor_FrozenStruct_UsesCdeclWrapper()
    {
        // Frozen struct constructor → @_cdecl wrapper required
        // (SwiftIndirectResult + Mono JIT crash)
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Point", moduleDecl);
        var constructor = CreateConstructorDecl("init", parentDecl, moduleDecl);

        var (csOutput, swiftOutput) = EmitConstructor(constructor, typeDatabase);

        // @_cdecl wrapper should be emitted for all frozen struct constructors
        Assert.Contains("@_cdecl(\"", swiftOutput);
        Assert.Contains("SBW_", swiftOutput);
        // C# P/Invoke should use CallConvCdecl
        PInvokeConventionAssert.CConvention(csOutput, "SBW_");
    }

    [Fact]
    public void Emit_PrimaryConstructor_NoAsyncLibrary_NoCdeclWrapper()
    {
        // Without xcframework mode (no AsyncLibraryName), no @_cdecl wrapper.
        var typeDatabase = CreateTypeDatabase();
        // AsyncLibraryName is null — not in xcframework mode
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Point", moduleDecl);
        var constructor = CreateConstructorDecl("init", parentDecl, moduleDecl);

        var (_, swiftOutput) = EmitConstructor(constructor, typeDatabase);

        Assert.DoesNotContain("@_cdecl(\"", swiftOutput);
        Assert.DoesNotContain("SBW_", swiftOutput);
    }

    [Fact]
    public void Emit_TwoConstructorsCollidingOnProjectedKey_BothRecoveredAsFactories_NoDuplicateCtor()
    {
        // Collision-safety pin for the non-failable constructor projected-key collision. Both
        // initializers survive as static factories, the drop that used to be recorded as a
        // DuplicateSignature skip is gone, and the rename is recorded in report.json's
        // disambiguation ledger instead — which is the lane the compile gate's overload-name
        // policy reads. Neither member may emit a `public Widget(long)`: two of those would be
        // CS0111, and one would silently make a re-ordered interface pick which init "wins".
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Widget", moduleDecl, typeDatabase);

        CreateConstructorDeclForClass("init", parentDecl, moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("a", new NamedTypeSpec("Swift.Int"), moduleDecl)
            });
        CreateConstructorDeclForClass("init", parentDecl, moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("b", new NamedTypeSpec("Swift.Int"), moduleDecl)
            });

        ReportCollector.Reset();
        ReportCollector.Start(moduleDecl);
        var csOutput = EmitClass(parentDecl, typeDatabase);
        var report = ReportCollector.Complete();
        ReportCollector.Reset();
        Assert.NotNull(report);

        // No constructor at all — every member of this family is label-named. That constrains the
        // native-int convenience sugar too: a factory-recovered init has no constructor to chain to,
        // so emitting `public Widget(int) : this((nint)…)` here would name one the type never
        // declares. The sugar still reaches this lane, under the factory's own name — each recovered
        // init gets the pointer-width member plus an int-taking forwarder that delegates to it, so a
        // caller passing an idiomatic 32-bit literal does not have to cast on the factory lane only.
        Assert.DoesNotContain("// Unsupported: method 'init'", csOutput);
        Assert.Equal(0, CountOccurrences(csOutput, "public Widget("));
        Assert.Equal(2, CountOccurrences(csOutput, "static Widget CreateWithA("));
        Assert.Equal(2, CountOccurrences(csOutput, "static Widget CreateWithB("));
        Assert.Contains("=> CreateWithA((nint)", csOutput);
        Assert.Contains("=> CreateWithB((nint)", csOutput);

        // Nothing is dropped any more...
        Assert.DoesNotContain(report.SkippedItems,
            i => i.Name == "init" && i.Reason == SkipReason.DuplicateSignature);
        // ...and both recoveries are visible to the overload-name policy, under names that
        // are not a bare numeric suffix.
        Assert.Contains(report.OverloadRenames, r => r.EmittedName == "CreateWithA");
        Assert.Contains(report.OverloadRenames, r => r.EmittedName == "CreateWithB");
    }

    [Fact]
    public void Emit_CollidingConstructors_PositionalMemberKeepsTheConstructor_RegardlessOfDeclarationOrder()
    {
        // Ownership of the bare constructor slot is decided by CONTENT — the one fully
        // positional initializer takes it — not by which member the interface happens to
        // declare first. The labeled init is declared FIRST here, so an order-based rule would
        // hand it `public Widget(long)` and make a re-ordered `.swiftinterface` silently
        // re-point every existing `new Widget(x)` call at the other Swift initializer.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateClassDecl("Widget", moduleDecl, typeDatabase);

        CreateConstructorDeclForClass("init", parentDecl, moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("labeled", new NamedTypeSpec("Swift.Int"), moduleDecl)
            });
        CreateConstructorDeclForClass("init", parentDecl, moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                // An empty label with a real private name is Swift's `init(_ value: Int)`.
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    Name = string.Empty,
                    PrivateName = "value",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            });

        var csOutput = EmitClass(parentDecl, typeDatabase);

        // The positional member owns the bare constructor slot, so exactly one `public Widget(`
        // declares the primary `nint` signature; the second is its int convenience overload, which
        // chains to that primary rather than declaring a construction path of its own.
        var constructorLines = csOutput.Split('\n')
            .Where(line => line.Contains("public Widget("))
            .ToList();
        Assert.Equal(2, constructorLines.Count);
        Assert.Single(constructorLines, line => !line.Contains(": this("));
        Assert.Single(constructorLines, line => line.Contains(": this("));
        Assert.Contains("static Widget CreateWithLabeled(", csOutput);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Emit_ConstructorWithBaselineAsyncClosure_WrapperMode_BridgesTheClosure(bool throwing)
    {
        // With a wrapper library the constructor wrapper carries the closure: the P/Invoke passes
        // the (context, startFunc) pair, the C# side builds the state and the start thunk, and the
        // Swift wrapper declares the same pair and hands the initializer an adapter that calls back
        // into C#. Before the constructor wrapper had an async arm this member was skipped.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Point", moduleDecl);
        var closure = new ClosureTypeSpec(TupleTypeSpec.Empty, new NamedTypeSpec("Swift.Int"))
        {
            IsAsync = true,
            Throws = throwing,
        };
        closure.Attributes.Add(new TypeSpecAttribute("escaping"));
        var constructor = CreateConstructorDecl(
            "init", parentDecl, moduleDecl,
            parameters: new List<ArgumentDecl> { CreateArgument("handler", closure, moduleDecl) });

        var (csOutput, swiftOutput) = EmitConstructor(constructor, typeDatabase);

        Assert.DoesNotContain("unbridgeable async closure parameter", csOutput);
        Assert.Contains("public Point(", csOutput);
        Assert.Contains("IntPtr handlerContext", csOutput);
        Assert.Contains("handlerContextPtr", csOutput);
        Assert.Contains("UnmanagedCallersOnly", csOutput);
        Assert.DoesNotContain("Swift.AnyType", csOutput);

        Assert.Contains("_ handlerContextPtr: Swift.UnsafeMutableRawPointer, _ handlerStartFunc: @convention(c) (", swiftOutput);
        Assert.Contains("_SBWHandoff_handler", swiftOutput);
        Assert.Contains("let _SBWAdapted_handler", swiftOutput);
        Assert.Contains("handler: _SBWAdapted_handler", swiftOutput);
        // The handoff and the adapter come before the initializer call they feed.
        Assert.True(swiftOutput.IndexOf("let _SBWAdapted_handler", StringComparison.Ordinal)
            < swiftOutput.IndexOf("handler: _SBWAdapted_handler", StringComparison.Ordinal));
    }

    [Fact]
    public void Emit_ConstructorWithAsyncAndSyncClosure_WrapperMode_SkippedWithItsOwnReason()
    {
        // The wrapper has no arm that carries an async closure beside a synchronous one, so the
        // constructor is skipped — and reported for the async closure, not for anything else.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Point", moduleDecl);
        var asyncClosure = new ClosureTypeSpec(TupleTypeSpec.Empty, new NamedTypeSpec("Swift.Int"))
        {
            IsAsync = true,
            Throws = true,
        };
        asyncClosure.Attributes.Add(new TypeSpecAttribute("escaping"));
        var syncClosure = new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty);
        syncClosure.Attributes.Add(new TypeSpecAttribute("escaping"));
        var constructor = CreateConstructorDecl(
            "init", parentDecl, moduleDecl,
            parameters: new List<ArgumentDecl>
            {
                CreateArgument("handler", asyncClosure, moduleDecl),
                CreateArgument("done", syncClosure, moduleDecl),
            });

        ReportCollector.Start(moduleDecl);
        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        Assert.DoesNotContain("public Point(", csOutput);
        Assert.Contains("unbridgeable async closure parameter", csOutput);
        Assert.NotNull(report);
        Assert.Contains(report!.SkippedItems, item => item.Details != null
            && item.Details.Contains("beside another closure parameter", StringComparison.Ordinal));
    }

    [Fact]
    public void Emit_ConstructorWithBaselineAsyncClosure_SkippedWholeNoPlaceholderPInvoke()
    {
        // A baseline-shaped async closure is a SUPPORTED closure shape, so member
        // validation admits it and the unsupported-closure tombstone never sees it.
        // What it needs is the (context, startFunc) bridge, whose Swift adapter only the
        // @_cdecl constructor wrapper renders — and without a wrapper library there is
        // none. Without the handler-layer guard the wrapper signature still projects a
        // real delegate type (so the placeholder check cannot see it) while the P/Invoke
        // degrades the parameter to the unsupported-type placeholder inside a
        // [LibraryImport]. The member must be dropped whole, with an honest skip, rather
        // than half-emitted.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Point", moduleDecl);
        var closure = new ClosureTypeSpec(TupleTypeSpec.Empty, new NamedTypeSpec("Swift.Int"))
        {
            IsAsync = true,
            Throws = true
        };
        var constructor = CreateConstructorDecl(
            "init", parentDecl, moduleDecl,
            parameters: new List<ArgumentDecl> { CreateArgument("handler", closure, moduleDecl) });

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        Assert.DoesNotContain("LibraryImport", csOutput);
        Assert.DoesNotContain("public Point(", csOutput);
        Assert.Contains("unbridgeable async closure parameter", csOutput);
    }

    [Fact]
    public void Emit_ConstructorWithSyncClosure_StillEmits()
    {
        // Control for the guard above: an ordinary synchronous closure never reaches
        // the async bridge, so the constructor must keep binding.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parentDecl = CreateFrozenStructDecl("Point", moduleDecl);
        var closure = new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty);
        var constructor = CreateConstructorDecl(
            "init", parentDecl, moduleDecl,
            parameters: new List<ArgumentDecl> { CreateArgument("handler", closure, moduleDecl) });

        var (csOutput, _) = EmitConstructor(constructor, typeDatabase);

        Assert.DoesNotContain("unbridgeable async closure parameter", csOutput);
        Assert.Contains("public Point(", csOutput);
    }

    private static int CountOccurrences(string text, string pattern)
    {
        int count = 0, index = 0;
        while ((index = text.IndexOf(pattern, index, StringComparison.Ordinal)) != -1)
        {
            count++;
            index += pattern.Length;
        }
        return count;
    }

    #endregion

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
        typeDatabase.AddModuleDatabase(swiftModule);

        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Point"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Point"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Point"),
                MetadataAccessor = "$s10TestModule5PointVMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(module);

        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabaseWithFloatStruct()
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

        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Point"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Point"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Point"),
                MetadataAccessor = "$s10TestModule5PointVMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.HasFloatFields,
                Kind = TypeRecordKind.Struct,
                InlineSize = 16
            });
        typeDatabase.AddModuleDatabase(module);

        return typeDatabase;
    }

    private static void RegisterNonFrozenStruct(TypeDatabase typeDatabase, string typeName)
    {
        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName(typeName);
        var shortName = typeName.Split('.')[1];
        typeDatabase.AddOutOfModuleTypes(new[]
        {
            (identifier: swiftTypeName, record: new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", shortName),
                SwiftTypeName = swiftTypeName,
                MetadataAccessor = $"$s10TestModule{shortName.Length}{shortName}VMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Struct
            })
        });
    }

    private static void RegisterProtocol(TypeDatabase typeDatabase, string protocolName, TypeRecordFlags flags)
    {
        typeDatabase.AddOutOfModuleTypes(new[]
        {
            (identifier: SwiftTypeName.FromModuleQualifiedName(protocolName), record: new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", protocolName.Split('.')[1]),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(protocolName),
                MetadataAccessor = "$s10TestModule8ProtocolPAAWP",
                Flags = flags,
                Kind = TypeRecordKind.Protocol
            })
        });
    }

    private static StructDecl CreateFrozenStructDecl(string name, ModuleDecl moduleDecl)
    {
        var structDecl = new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
            MangledName = $"$s{moduleDecl.Name.Length}{moduleDecl.Name}{name.Length}{name}VN",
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
            MetadataAccessor = "$s10TestModule5PointVMa"
        };
        moduleDecl.Types.Add(structDecl);
        return structDecl;
    }

    private static MethodDecl CreateConstructorDecl(
        string name,
        StructDecl parentDecl,
        ModuleDecl moduleDecl,
        bool throws = false,
        List<ArgumentDecl>? parameters = null,
        List<GenericArgumentDecl>? genericParameters = null,
        string? mangledName = null)
    {
        var signature = new List<ArgumentDecl>
        {
            CreateArgument(string.Empty, new NamedTypeSpec($"{moduleDecl.Name}.{parentDecl.Name}"), moduleDecl)
        };
        if (parameters != null)
        {
            signature.AddRange(parameters);
        }

        var method = new MethodDecl
        {
            Name = name,
            MangledName = mangledName ?? $"$s10TestModule5PointV{name}yACyF",
            MethodType = MethodType.Static,
            IsConstructor = true,
            CSSignature = signature,
            GenericParameters = genericParameters ?? new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = throws,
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
            PrivateName = name,
            IsInOut = false,
            IsGeneric = typeSpec is NamedTypeSpec nts && nts.Name == "T",
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };
    }

    private static GenericArgumentDecl CreateGenericArgumentWithProtocolConformance(string typeName, string protocolName)
    {
        return new GenericArgumentDecl(
            TypeName: typeName,
            SugaredTypeName: typeName,
            GenericConformances: new List<GenericParameterConformance>
            {
                new GenericParameterConformance(
                    Path: new[] { typeName },
                    ConformanceTarget: SwiftTypeName.FromModuleQualifiedName(protocolName),
                    Kind: ConformanceKind.Protocol)
            },
            AssosiatedTypeConformances: new List<GenericParameterConformance>());
    }

    private static ClassDecl CreateClassDecl(string name, ModuleDecl moduleDecl, TypeDatabase typeDatabase)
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

        // Register the class type in the TypeDatabase
        typeDatabase.AddOutOfModuleTypes(new[]
        {
            (identifier: classDecl.SwiftTypeName, record: new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", name),
                SwiftTypeName = classDecl.SwiftTypeName,
                MetadataAccessor = $"$s10TestModule{name.Length}{name}CMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class
            })
        });

        return classDecl;
    }

    private static MethodDecl CreateConstructorDeclForClass(
        string name,
        ClassDecl parentDecl,
        ModuleDecl moduleDecl,
        bool throws = false,
        bool isFailable = false,
        List<ArgumentDecl>? parameters = null,
        List<GenericArgumentDecl>? genericParameters = null,
        string? mangledName = null)
    {
        var signature = new List<ArgumentDecl>
        {
            CreateArgument(string.Empty, new NamedTypeSpec($"{moduleDecl.Name}.{parentDecl.Name}"), moduleDecl)
        };
        if (parameters != null)
        {
            signature.AddRange(parameters);
        }

        var method = new MethodDecl
        {
            Name = name,
            MangledName = mangledName ?? $"$s10TestModule{parentDecl.Name.Length}{parentDecl.Name}C{name}yACyF",
            MethodType = MethodType.Static,
            IsConstructor = true,
            IsFailable = isFailable,
            CSSignature = signature,
            GenericParameters = genericParameters ?? new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = throws,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);
        return method;
    }

    private static void RegisterEnumType(TypeDatabase typeDatabase)
    {
        typeDatabase.AddOutOfModuleTypes(new[]
        {
            (identifier: SwiftTypeName.FromModuleQualifiedName("TestModule.Variant"), record: new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Variant"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Variant"),
                MetadataAccessor = "$s10TestModule7VariantOMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
                Kind = TypeRecordKind.Enum
            })
        });
    }

    private static TypeDatabase CreateTypeDatabaseWithOptionalAndProtocol()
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
            SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftOptional"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
                MetadataAccessor = "$sSqMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Enum
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Drawable"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "IDrawable"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Drawable"),
                MetadataAccessor = "$s10TestModule8DrawablePAAWP",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol
            });
        typeDatabase.AddModuleDatabase(module);

        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabaseWithOptional()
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
            SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftOptional"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
                MetadataAccessor = "$sSqMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Enum
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        typeDatabase.AddModuleDatabase(module);

        return typeDatabase;
    }

    private static (string csOutput, string swiftOutput) EmitConstructor(MethodDecl methodDecl, TypeDatabase typeDatabase,
        PInvokeHelperContext? helperContext = null)
    {
        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(swiftOutput);

        var handler = new ConstructorHandler(new NullLogger<ConstructorHandler>(), new HashSet<string>());
        var env = new MethodEnvironment(methodDecl, typeDatabase, pinvokeHelperContext: helperContext);
        var conductor = new Conductor(new NullLoggerFactory());
        // An explicit ModuleEmissionContext, so the dedup registries hold this test's emission only.
        var context = new TypeHandlerContext(null, new(), null, EmissionContext: new ModuleEmissionContext());
        handler.Emit(csWriter, swiftWriter, env, conductor, context);

        return (csOutput.ToString(), swiftOutput.ToString());
    }

    /// <summary>
    /// Drives the full ClassHandler.Marshal + Emit path so IHandler.HandleBaseDecl runs over
    /// the class's members. Use this instead of <see cref="EmitConstructor"/> when the test
    /// needs to exercise primary/projected dedup loops, collision suffixing, or any other
    /// behavior that lives in the iteration loop rather than in the per-member handler.
    /// </summary>
    private static string EmitClass(ClassDecl classDecl, TypeDatabase typeDatabase)
    {
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(new StringWriter());

        var handler = new ClassHandler(new NullLogger<ClassHandler>());
        var env = handler.Marshal(classDecl, typeDatabase);
        var conductor = new Conductor(new NullLoggerFactory());
        handler.Emit(csWriter, swiftWriter, env, conductor, TypeHandlerContext.Empty);

        return csOutput.ToString();
    }
}
