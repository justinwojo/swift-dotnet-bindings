// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Text;

namespace BindingsGeneration;

/// <summary>
/// Central coordinator for native ARM64 thunk emission.
/// Determines whether a method can be thunked (vs. requiring @_cdecl wrapper),
/// generates unique thunk symbols, and builds ThunkDescriptors for assembly codegen.
///
/// Thunks handle conditions 3, 5-9, and 11 from the RequiresCdeclForAbiSafety condition map:
///   3. Class allocating constructors (metatype in x20, pointer return in x0)
///   5. Static class methods (hidden metatype)
///   6. Non-final instance methods (Tj dispatch)
///   7. Non-frozen struct instance members (SwiftSelf mismatch)
///   8. Frozen struct self > 8B (multi-register self)
///   9. Return type > 16B (multi-register return)
///  11. Non-blittable params > ABI size limits (only when params are lowerable)
///
/// Thunks do NOT handle (deferred):
///   1. Typed throws (needs Swift-side error boxing)
///   2. Generic type constructors (needs Swift compiler for specialization)
///   3. Struct constructors (Mono AOT can't JIT LibraryImport struct returns)
///   4. Failable constructors (Optional<Self> return: address-only for structs, a single
///      nullable pointer for classes — the thunk implements neither Optional shape)
///  10. Closure parameters (needs Swift adapter code)
/// </summary>
public static class NativeThunkEmitter
{
    /// <summary>
    /// Determines whether a method can be routed through a native ARM64 thunk
    /// instead of a @_cdecl Swift wrapper.
    ///
    /// Returns true when ALL of these conditions are met:
    /// - Not async (different calling convention entirely — swifttailcc)
    /// - Not generic (needs type metadata + witness tables from Swift runtime)
    /// - No typed throws (needs Swift-side error boxing)
    /// - No closure parameters (needs Swift adapter code for delegate → closure bridge)
    /// - No variadic parameters (@_cdecl can't call variadic methods either)
    /// - No indirect result required (SwiftIndirectResult maps to x8 only under CallConvSwift)
    /// - Not a struct constructor (Mono AOT can't JIT LibraryImport struct returns)
    /// - Not a failable constructor (Optional&lt;Self&gt; return — address-only for value types, a
    ///   single nullable pointer for classes; the thunk implements neither, so these route to @_cdecl)
    /// - Not a generic type constructor (needs specialized metatype dispatch)
    /// - In xcframework mode (thunk binary needs the wrapper library)
    /// - ABI field layout available for return type (if thunk needs return bridging)
    /// </summary>
    /// <param name="env">The method environment.</param>
    /// <param name="classReferenceResultAllowed">Whether a member whose result is one class reference
    /// the @_cdecl wrapper would otherwise carry may be thunked: a class member's dynamic <c>Self</c>,
    /// or an Optional of a Swift class reference (<c>Self?</c> included), each returned directly in
    /// the first return register. Only a caller with no <c>@_cdecl</c> wrapper to fall back to passes
    /// true, so the thunk replaces the direct Swift-convention route and never a wrapper.</param>
    /// <returns>True if the method can be thunked.</returns>
    public static bool ShouldEmitThunk(MethodEnvironment env, bool classReferenceResultAllowed = false)
    {
        var methodDecl = env.MethodDecl;

        // xcframework mode required (thunks live in the wrapper library)
        if (!WrapperValidation.IsXCFrameworkMode(env.TypeDatabase))
            return false;

        // Gate-reduced rescue overloads keep the full-ABI MangledName but emit fewer arguments,
        // so they MUST be realized by a @_cdecl wrapper whose Swift body calls the declaration by
        // name and lets Swift supply the dropped trailing defaults. A thunk emits `bl <symbol>`
        // straight to that full-ABI symbol with no way to fill a default, so it would leave the
        // dropped parameter's register uninitialized → runtime fault. Force the @_cdecl path.
        if (methodDecl.IsGateReducedOverload)
            return false;

        // Async functions use swifttailcc (coroutine-based) — completely different ABI
        if (methodDecl.IsAsync)
            return false;

        // Generic methods need type metadata + witness tables from Swift runtime
        if (methodDecl.IsGeneric)
            return false;

        // Typed throws requires Swift-side error boxing (x21 has raw typed error)
        if (methodDecl.HasTypedThrows)
            return false;

        // Closure parameters need Swift adapter code (C# delegate → Swift closure bridge)
        if (HasClosureParameters(env))
            return false;

        // Variadic parameters: T... in Swift can't be called from thunks
        if (methodDecl.HasVariadicParameter)
            return false;

        // Generic type constructors need specialized metatype dispatch via Swift compiler
        if (methodDecl.IsConstructor && env.ParentDecl is TypeDecl genericParent
            && genericParent.IsGeneric)
            return false;

        // Non-copyable struct or enum parent — can't thunk
        if (WrapperValidation.IsNonCopyableStructParent(env.ParentDecl))
            return false;

        // A CONSUMED non-copyable argument — can't thunk either, and for the same reason the
        // parent can't. The parent check alone left the argument case open: a copyable type's
        // initializer taking a ~Copyable parameter passed this gate, landed on the thunk, and had
        // its ownership modelled by the callee-consumes hand-over, whose OwnedArgument value
        // transfer copies through the value witness. A non-copyable value has no valid copy
        // witness, so that is a trap at run time, not a compile error — exactly the class of
        // soundness condition neither compiler can see, which is why it is gated here rather than
        // left to verify-recover. The @_cdecl wrapper path models these correctly (pointer in,
        // `.move()`), so refusing the thunk steers them there rather than dropping the member.
        //
        // Scoped to arguments Swift's lowering takes @owned, because that is the entire hazard: an
        // explicitly `borrowing` ~Copyable argument is never handed over, so its thunk is sound and
        // already proven at runtime. Refusing those too would silently rebind a stable C# signature
        // to a different native symbol for no soundness gain.
        if (env.MethodDecl.CSSignature.Skip(1).Any(a =>
                CalleeArgumentOwnership.IsConsumedByCallee(env.MethodDecl, a) &&
                WrapperValidation.IsNonCopyableType(a.SwiftTypeSpec, env.TypeDatabase, env.MethodDecl.ModuleDecl)))
            return false;

        // Module internal or SPI protected — not callable
        if (methodDecl.IsModuleInternal || methodDecl.IsSpiProtected)
            return false;

        // Actor isolation — needs async dispatch (nonisolated members opt out)
        if (WrapperValidation.IsActorIsolatedMember(env.ParentDecl,
            methodDecl.IsActorIsolated, methodDecl.IsMainActorIsolated, methodDecl.IsNonisolated,
            memberIsStatic: methodDecl.MethodType == MethodType.Static))
            return false;

        // Struct constructors: The thunk handles x8 indirect return correctly (AAPCS64 x8 works
        // for struct returns >16B under CallConvCdecl). However, Mono's
        // AOT compiler can't generate the managed-to-native wrapper when LibraryImport returns
        // a struct type ("Attempting to JIT compile method" in aot-only mode). The @_cdecl wrapper
        // approach (void return + IntPtr resultPtr) avoids this by never returning a struct.
        // Future: could use DllImport instead of LibraryImport, or explicit resultPtr in thunk.
        if (methodDecl.IsConstructor && env.ParentDecl is StructDecl)
            return false;

        // A frozen struct with a Bool field must not cross the thunk's P/Invoke by value: its
        // managed carrier is a by-value struct holding a C# bool, and Mono's AOT compiler leaves
        // the managed-to-native wrapper of that signature uncompiled, so every call fails at run
        // time in aot-only mode (the arm64 simulator, arm64 Mac Catalyst and the device). The
        // @_cdecl wrapper moves the value through memory (an IntPtr in, a result buffer out),
        // which every runtime handles. A struct the thunk forwards by address already crosses as
        // a pointer and stays here.
        if (CarriesBoolFieldStructByValue(env))
            return false;

        // Failable constructors (init?) return Optional<Self>. For a value type that is address-only
        // (tag + payload buffer); for a class it is a single nullable pointer returned directly. The
        // thunk bridges neither Optional shape, so failable inits route to the @_cdecl wrapper (the
        // class shape is then a direct nullable-pointer return; see ConstructorWrapperEmitter).
        if (methodDecl.IsConstructor && methodDecl.IsFailable)
            return false;

        // Constructor class reference parameters: Swift init parameters follow +1 owned
        // convention for class references — the init body retains for storage then releases
        // the caller's reference. Our thunk passes +0 (raw pointer from C#), so the release
        // consumes a reference that doesn't exist → double-release when both the C# GC and
        // the object's deinit release the same reference. Fall back to @_cdecl wrapper where
        // Swift handles the retain/release automatically.
        if (methodDecl.IsConstructor && HasClassReferenceParameters(env))
            return false;

        // ObjC-bridgeable value types (URL) require @_cdecl wrappers for ObjC→Swift bridge
        // conversion. Thunks pass raw IntPtr (ObjC pointer) but Swift expects the value type.
        if (HasObjCBridgeableParamsOrReturn(env))
            return false;

        // UnsafeRawBufferPointer / UnsafeMutableRawBufferPointer params are split into
        // (IntPtr, nint) at the C ABI boundary via @_cdecl wrapper. Native thunks preserve
        // Swift ABI (16-byte struct in two registers), which doesn't match the split.
        // Force the @_cdecl wrapper path for both variants.
        if (methodDecl.CSSignature.Skip(1).Any(a => MarshallingHelpers.IsAnyUnsafeRawBufferPointer(a.SwiftTypeSpec)))
            return false;

        // Inout parameters — write-back semantics incompatible
        if (methodDecl.CSSignature.Skip(1).Any(a => a.IsInOut))
            return false;

        // Inherited generic context — can't emit thunk for nested types with inherited generics
        if (env.ParentDecl is TypeDecl td && td.IsGeneric
            && WrapperValidation.IsInheritedGenericContext(td))
            return false;

        // Non-frozen struct property accessors use opaque accessor calling conventions
        // that are incompatible with thunks:
        // - Getters: write result to indirect buffer via x8, even for small return types
        //   (e.g., 1-byte enum). Our thunk doesn't set x8 → SIGSEGV.
        // - Setters: read the new value from an indirect buffer at [x0], not from x0 directly.
        //   Our thunk passes the raw value in x0 → SIGSEGV.
        // This is a resilient ABI requirement: opaque accessors use indirect buffers so the
        // accessor signature remains stable even if the property type changes size.
        // Fall back to @_cdecl wrappers which handle the convention correctly.
        if (methodDecl.IsAccessor && env.ParentDecl is StructDecl accessorParentStruct
            && !accessorParentStruct.IsFrozen)
            return false;

        // Getter dispatch thunks (vgTj) use x9 for vtable lookup, preserving x8 as the
        // indirect return buffer. The getter writes value-type results to [x8], but our
        // bridge thunk doesn't set x8, causing SIGSEGV. Class returns use x0 (no x8 needed).
        // Direct-dispatch getters (final method, final class) use standard swiftcc return
        // convention, which TypeLowering handles correctly — no x8 hazard.
        // ObjC-bridged class types (UIColor, UIFont, etc.) are also rejected: the Tj dispatch
        // calls the Swift vtable getter which may follow ObjC return semantics (+0 unretained),
        // but the C# marshalling expects +1 (passRetained). The @_cdecl wrapper path handles
        // this correctly via explicit Unmanaged.passRetained() in the Swift wrapper.
        var returnSpec = methodDecl.CSSignature.First().SwiftTypeSpec;
        if (methodDecl.IsAccessor && !returnSpec.IsEmptyTuple)
        {
            // Only reject when the accessor actually uses a dispatch thunk (Tj suffix).
            // SwiftCallTargetResolver is the single source of truth for Tj gating.
            bool usesDispatchThunk = SwiftCallTargetResolver.Resolve(methodDecl, env.ParentDecl)
                != methodDecl.MangledName;
            if (usesDispatchThunk)
            {
                if (!env.TypeDatabase.TryGetTypeRecord(returnSpec, out var accessorReturnRecord)
                    || accessorReturnRecord.Kind != TypeRecordKind.Class
                    || MarshallingHelpers.IsObjCBridged(accessorReturnRecord))
                    return false;
            }
        }

        // Setter dispatch thunks (vsTj) pass the new value via indirect buffer for non-class
        // types. The Swift accessor reads the value from [x0] (indirect), but our thunk passes
        // the raw value in x0 → SIGSEGV for enums and value types. Class types are fine because
        // the value IS a pointer (ARC-retained). Mirrors the getter gate above.
        // ObjC-bridged class types also rejected: the setter expects @owned (+1) but the thunk
        // passes raw IntPtr (+0). The @_cdecl wrapper uses takeUnretainedValue() which lets
        // Swift ARC handle the retain on property assignment correctly.
        if (methodDecl.IsAccessor && returnSpec.IsEmptyTuple
            && MarshallingHelpers.MethodIsSetter(methodDecl))
        {
            bool usesDispatchThunk = SwiftCallTargetResolver.Resolve(methodDecl, env.ParentDecl)
                != methodDecl.MangledName;
            if (usesDispatchThunk)
            {
                // The property type is the setter's value parameter.
                // CSSignature: [0]=void return, [1]=value param (self is not in CSSignature).
                var valueParam = methodDecl.CSSignature.ElementAtOrDefault(1);
                if (valueParam != null)
                {
                    var setterTypeSpec = valueParam.SwiftTypeSpec;
                    if (!env.TypeDatabase.TryGetTypeRecord(setterTypeSpec, out var setterTypeRecord)
                        || setterTypeRecord.Kind != TypeRecordKind.Class
                        || MarshallingHelpers.IsObjCBridged(setterTypeRecord))
                        return false;
                }
            }
        }

        // Tuple and closure return types can't be lowered (TypeLowering only handles NamedTypeSpec).
        // Tuples >16B need return bridging that requires field layout knowledge the thunk lacks.
        // Closure returns have complex ABI (func pointer + context) incompatible with thunks.
        if (!returnSpec.IsEmptyTuple && returnSpec is TupleTypeSpec or ClosureTypeSpec)
            return false;

        // DynamicSelf (Self return type): a class member's Self is one class reference returned in
        // x0, and both MarshallingHelpers.IsTypeInherentlyIndirect and the PInvokeEmitter return
        // path read it that way (IsClassDynamicSelf). Self outside a class stays indirect. A member
        // that has a @_cdecl wrapper keeps it rather than gaining a thunk, since a thunk would change
        // the carrier, not the result convention. A caller whose only other route is the direct
        // Swift-convention call (a class operator) may thunk it, and the thunk lowers it as the
        // declaring class (ThunkReturnSpec).
        if (returnSpec.IsDynamicSelf
            && !(classReferenceResultAllowed
                 && MarshallingHelpers.IsClassDynamicSelf(returnSpec, env.ParentDecl, env.TypeDatabase)))
            return false;

        // Optional<T> returns require indirect result (write to buffer via resultPtr).
        // The thunk can't handle this — it returns directly in x0, which doesn't work
        // for Optional<value-type> where the @_cdecl wrapper writes to a caller-provided
        // buffer. Must check explicitly here because MethodRequiresIndirectResult relies
        // on UsesCdeclPropertyWrapper/UsesCdeclMethodWrapper flags, which aren't set yet
        // when ShouldEmitThunk is evaluated (flags are assigned later by PropertyHandler/
        // MethodHandler after the thunk decision).
        //
        // An Optional of one Swift class reference (Self? of a class included) is the exception
        // for a caller with no wrapper to fall back to: it is a single pointer with nil as null,
        // returned directly in x0 / rax at +1 like the bare reference, so the thunk passes it
        // through unchanged (ThunkReturnSpec, TypeLowering.LowerOptional).
        if (MethodWrapperEmitter.IsOptionalType(returnSpec)
            && !(classReferenceResultAllowed
                 && MarshallingHelpers.IsOptionalSwiftClassReference(returnSpec, env.ParentDecl, env.TypeDatabase)))
            return false;

        // Small (≤16B) structs returned by value are tail-call-thunked without repacking. Decline the
        // shapes where swiftcc's field-wise register return diverges from the C ABI's aggregate return
        // and let the @_cdecl wrapper return them via the C ABI instead. See
        // SmallStructReturnDivergesFromCAbi.
        if (SmallStructReturnDivergesFromCAbi(env))
            return false;

        // Reject methods whose C# P/Invoke would carry an explicit SwiftIndirectResult
        // PARAMETER — non-frozen structs, complex enums, and other types MarshallingHelpers
        // marshals through a caller-allocated buffer argument. Those can't be thunked: under
        // CallConvCdecl the indirect-result buffer becomes a regular leading parameter, but the
        // thunk wires the ABI return register (x8 on AAPCS64) → mismatch → SIGSEGV.
        //
        // This is NOT the same as an address-only ABI return. A frozen struct wider than the
        // direct-return register budget (e.g. a 40-byte all-scalar struct) lowers to
        // ReturnLowering.IsIndirect but does NOT add a C# buffer parameter here, so it falls
        // through and IS thunked — the thunk bridges the sret pointer itself (x8 on arm64,
        // cdecl %rdi → swiftcc %rax on x86_64).
        //
        // Guard with try-catch: MethodRequiresIndirectResult calls GetTypeRecordOrThrow
        // which throws for types not in the database (e.g., ObjC-only Foundation types).
        // ShouldEmitThunk runs before type validation, so unknown types are possible.
        try
        {
            if (MarshallingHelpers.MethodRequiresIndirectResult(env))
                return false;
        }
        catch
        {
            return false; // Unknown return type — can't thunk safely
        }

        // All non-trivial parameters must be lowerable for correct register mapping.
        // Complex types (Optional<String>, non-frozen structs) that can't be lowered
        // need Swift-side type transformations (@_cdecl wrapper) the thunk can't provide.
        if (!AreAllParametersLowerable(env))
            return false;

        // Return type must be lowerable for thunk codegen (if it needs return bridging)
        if (!IsReturnTypeLowerable(env))
            return false;

        // Self type must be lowerable for instance methods on frozen structs
        if (!IsSelfTypeLowerable(env))
            return false;

        // Verify the Swift call target symbol exists in the module's exported symbols (TBD).
        // The thunk emits `bl <swift_symbol>` — if the symbol doesn't exist (e.g., ObjC-routed
        // properties, @objc dynamic methods), the linker will fail with undefined symbol errors.
        // Fall back to @_cdecl wrapper which can call through the Swift runtime instead.
        if (!IsSwiftCallTargetExported(env))
            return false;

        return true;
    }

    /// <summary>
    /// The return type the thunk lowers. A class member's dynamic <c>Self</c> is one reference to an
    /// instance of the declaring class, so it lowers as that class, and its <c>Self?</c> as an Optional
    /// of that class; every other return is its own type.
    /// </summary>
    private static TypeSpec ThunkReturnSpec(MethodEnvironment env)
    {
        var returnSpec = env.MethodDecl.CSSignature.First().SwiftTypeSpec;
        if (env.ParentDecl is not TypeDecl parent)
            return returnSpec;
        if (MarshallingHelpers.IsClassDynamicSelf(returnSpec, parent, env.TypeDatabase))
            return new NamedTypeSpec(parent.SwiftTypeName.ModuleQualifiedName);
        if (MarshallingHelpers.IsOptionalDynamicSelf(returnSpec)
            && MarshallingHelpers.IsClassDynamicSelf(((NamedTypeSpec)returnSpec).GenericParameters[0], parent, env.TypeDatabase))
            return new NamedTypeSpec("Swift.Optional", new NamedTypeSpec(parent.SwiftTypeName.ModuleQualifiedName));
        return returnSpec;
    }

    /// <summary>
    /// A small (≤16-byte) struct returned by value is tail-call-thunked with no repacking: the thunk
    /// branches straight to the Swift symbol and lets swiftcc's return land in the caller's registers.
    /// That is only correct when swiftcc's per-field register assignment matches the C ABI's aggregate
    /// return — and the two C ABIs we target classify floats differently, so the thunk (which is chosen
    /// once for both arches) is only safe on the intersection:
    /// <list type="bullet">
    /// <item>arm64 AAPCS64 returns any aggregate that is not a homogeneous floating-point aggregate
    /// (HFA — all fields the same FP type) in the general-purpose registers x0/x1, regardless of field
    /// type. So {Int64, Double} returns the Double in x1 while swiftcc returns it in d0; {Int32, Float}
    /// packs into x0 while swiftcc uses w0/s0. Every non-HFA return containing a float diverges here.</item>
    /// <item>x86_64 SysV classifies each 8-byte eightbyte: a float sharing an eightbyte with another
    /// field gets packed into one register (INTEGER for mixed int/float, SSE for two floats), while
    /// swiftcc gives each field its own register. So {Int32, Float} and {Float, Float} diverge here,
    /// but {Int64, Double} (each field owns an eightbyte) agrees.</item>
    /// </list>
    /// The only shapes safe on both — and therefore still thunk-eligible — are: a single-field return,
    /// an all-integer return ({Int32, Int32}; swiftcc and both C ABIs pack integers identically), and a
    /// homogeneous all-floating-point return whose fields are the same FP type and each own a full
    /// eightbyte (only {Double, Double} qualifies: an HFA on arm64 and one-float-per-eightbyte on
    /// x86_64). Everything else — any int/float mix, two packed floats ({Float, Float}), a mixed-width
    /// float pair ({Float, Double}, {Double, Float}; not an HFA, so arm64 returns it in GPRs),
    /// {Int64, Double}, {Int64, Float}, {Int32, Int32, Float} — diverges on at least one arch and is
    /// declined to the @_cdecl wrapper, whose C-ABI return is correct by construction. Larger (&gt;16-byte) returns are unaffected — they go through the field-wise return
    /// bridge, which stores each register to its natural buffer offset.
    /// </summary>
    private static bool SmallStructReturnDivergesFromCAbi(MethodEnvironment env)
    {
        var returnSpec = ThunkReturnSpec(env);
        if (returnSpec.IsEmptyTuple)
            return false;

        var lowering = TypeLowering.LowerReturnType(returnSpec, env.TypeDatabase);
        if (lowering == null || lowering.IsIndirect || lowering.TotalByteSize > 16)
            return false;

        var slots = ThunkAssemblyEmitter.ReturnBufferSlots(lowering).ToList();

        // Single-register returns and all-integer returns are classified identically by swiftcc and
        // both C ABIs — safe to thunk.
        if (slots.Count <= 1 || slots.All(s => s.Slot.File != RegisterFile.Float))
            return false;

        // A multi-field return that contains a float is only safe when it is a homogeneous
        // floating-point aggregate (HFA) whose fields each own a full eightbyte: an HFA on arm64 and
        // one-float-per-eightbyte on x86_64. Homogeneity is load-bearing on arm64 — AAPCS64 returns an
        // aggregate in the FP registers only when every field is the same fundamental FP type. A
        // mixed-width pair like {Float, Double} or {Double, Float} is NOT an HFA, so the C ABI returns
        // it in the GPRs (w0/x1) while swiftcc returns it field-wise in the FP registers (s0/d1). Once
        // homogeneity is required, the each-owns-an-eightbyte constraint leaves only {Double, Double}.
        // Any integer field present, any eightbyte shared by more than one slot, or any mix of FP widths
        // makes at least one arch diverge.
        bool allFloat = slots.All(s => s.Slot.File == RegisterFile.Float);
        bool homogeneousFpWidth = slots.Select(s => s.Slot.ByteSize).Distinct().Count() == 1;
        bool eachFieldOwnsEightbyte = slots
            .GroupBy(slotOffset => slotOffset.Offset / 8)
            .All(eightbyte => eightbyte.Count() == 1);
        if (allFloat && homogeneousFpWidth && eachFieldOwnsEightbyte)
            return false;

        return true;
    }

    /// <summary>
    /// Generates a unique thunk symbol name for a method.
    /// Delegates to ThunkAssemblyEmitter.GenerateThunkSymbol.
    /// </summary>
    /// <param name="methodDecl">The method declaration.</param>
    /// <param name="moduleName">The Swift module name.</param>
    /// <returns>The thunk C symbol name (without platform prefix).</returns>
    public static string GetThunkSymbol(MethodDecl methodDecl, string moduleName)
    {
        return ThunkAssemblyEmitter.GenerateThunkSymbol(moduleName, methodDecl.MangledName);
    }

    /// <summary>
    /// Emits native thunks for the given method environment.
    /// Builds an arch-neutral ThunkDescriptor from the environment, runs TypeLowering, and calls
    /// ThunkAssemblyEmitter to produce assembly code. The ARM64 thunk is always appended to
    /// <paramref name="asmBuilder"/>; when <paramref name="x64AsmBuilder"/> is supplied and the
    /// x86_64 target can encode the signature, the matching SysV thunk is appended there too.
    /// </summary>
    /// <param name="env">The method environment.</param>
    /// <param name="moduleName">The Swift module name.</param>
    /// <param name="asmBuilder">StringBuilder to append the ARM64 assembly output to.</param>
    /// <param name="originalSwiftMangledName">The original Swift mangled name. The thunk symbol lives on
    /// the env's emission symbol, never on the decl, so methodDecl.MangledName already holds the silgen
    /// symbol; callers may still pass it explicitly. If null, falls back to methodDecl.MangledName.</param>
    /// <param name="x64AsmBuilder">Optional StringBuilder to append the x86_64 (SysV) assembly output to.
    /// When null, only ARM64 is emitted (preserving single-arch callers and tests).</param>
    /// <returns>True if the (ARM64) thunk was emitted; false if lowering failed.</returns>
    public static bool EmitThunk(MethodEnvironment env, string moduleName, StringBuilder asmBuilder, string? originalSwiftMangledName = null, StringBuilder? x64AsmBuilder = null)
    {
        var methodDecl = env.MethodDecl;

        // Use the original Swift mangled name for thunk symbol generation and Swift call target resolution.
        // Since the thunk symbol lives on the env's emission symbol (never on the decl), methodDecl.MangledName
        // already holds the original silgen name — using it avoids double-hashing and incorrect call targets.
        var swiftMangledName = originalSwiftMangledName ?? methodDecl.MangledName;

        // Build the thunk symbol from the original mangled name
        var thunkSymbol = ThunkAssemblyEmitter.GenerateThunkSymbol(moduleName, swiftMangledName);

        // Resolve the Swift call target symbol using the original mangled name
        var swiftSymbol = SwiftCallTargetResolver.ResolveWithPrefix(swiftMangledName, methodDecl, env.ParentDecl);

        // Lower the return type
        TypeLoweringResult? returnLowering = null;
        var returnSpec = ThunkReturnSpec(env);
        if (!returnSpec.IsEmptyTuple)
        {
            returnLowering = TypeLowering.LowerReturnType(returnSpec, env.TypeDatabase);
            // If return type can't be lowered and needs bridging, bail
            if (returnLowering == null && NeedsReturnBridging(returnSpec, env.TypeDatabase))
                return false;
        }

        // Lower the self type for instance methods on frozen structs
        TypeLoweringResult? selfLowering = null;
        if (methodDecl.MethodType == MethodType.Instance && !methodDecl.IsConstructor
            && env.ParentDecl is TypeDecl selfParent)
        {
            var parentSpec = new NamedTypeSpec(selfParent.SwiftTypeName.ModuleQualifiedName);
            selfLowering = TypeLowering.LowerParameterType(parentSpec, env.TypeDatabase);
        }

        // Count cdecl integer and float parameters (excluding self, error out pointer)
        int intParamCount = 0;
        int floatParamCount = 0;
        foreach (var arg in methodDecl.CSSignature.Skip(1))
        {
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                continue;
            if (arg.SwiftTypeSpec.IsEmptyTuple)
                continue;

            var paramLowering = TypeLowering.LowerParameterType(arg.SwiftTypeSpec, env.TypeDatabase);
            if (paramLowering != null && paramLowering.Slots.Count == 1)
            {
                if (paramLowering.Slots[0].File == RegisterFile.Float)
                    floatParamCount++;
                else
                    intParamCount++;
            }
            else
            {
                // Every other argument AreAllParametersLowerable admits is one integer register: an
                // indirectly passed struct arrives as a pointer (the payload handle of a non-frozen
                // value, or the explicit address ForwardsParameterByAddress requires of a frozen one),
                // and a class reference or frozen simple enum without a lowering is a single word.
                // Multi-slot by-value aggregates never get here; they are declined to the wrapper.
                intParamCount++;
            }
        }

        // Resolve metadata accessor symbol for constructors and static methods
        string? metadataAccessorSymbol = null;
        bool isConstructor = methodDecl.IsConstructor;
        bool isStaticMethod = methodDecl.MethodType == MethodType.Static && !isConstructor;

        if (isConstructor || isStaticMethod)
        {
            metadataAccessorSymbol = GetMetadataAccessorSymbol(env.ParentDecl, env.TypeDatabase);
            if (metadataAccessorSymbol == null)
                return false; // Can't emit thunk without metadata accessor
        }

        var descriptor = new ThunkDescriptor(
            ThunkSymbol: thunkSymbol,
            SwiftSymbol: swiftSymbol,
            ReturnLowering: returnLowering,
            SelfLowering: selfLowering,
            ParameterCount: intParamCount,
            FloatParameterCount: floatParamCount,
            // Free functions have MethodType.Instance (ABI parser defaults non-@static to Instance),
            // but they have no self parameter. Guard on ParentDecl being a TypeDecl to exclude them.
            IsInstanceMethod: methodDecl.MethodType == MethodType.Instance && !isConstructor
                && env.ParentDecl is TypeDecl,
            IsStaticMethod: isStaticMethod,
            IsConstructor: isConstructor,
            Throws: methodDecl.Throws,
            MetadataAccessorSymbol: metadataAccessorSymbol,
            ReturnZeroExtendFromBytes: ComputeReturnZeroExtension(returnSpec, env.TypeDatabase));

        // When x86_64 is also a build target, a thunk-routed method must be emittable on BOTH
        // architectures: the generated C# references a single architecture-neutral thunk symbol, so
        // emitting the arm64 thunk while x86_64 declines (e.g. arguments spill past the six SysV
        // integer registers / eight %xmm registers) would leave the x86_64 slice missing the symbol
        // the managed side imports — an EntryPointNotFound at runtime under Rosetta. Emit no thunk at
        // all in that case and return false, so the caller (MethodHandler/PropertyHandler/
        // SubscriptHandler) falls back to the @_cdecl wrapper for every architecture, whose C-ABI call
        // is correct on both. An arm64-only build (x64AsmBuilder null) keeps thunking these shapes.
        if (x64AsmBuilder != null && !ThunkTargetArch.X86_64.CanEmit(descriptor))
            return false;

        asmBuilder.Append(ThunkAssemblyEmitter.EmitThunk(descriptor, ThunkTargetArch.Arm64));

        // x86_64 capability was verified above when requested; emit the parallel SysV thunk.
        if (x64AsmBuilder != null)
            x64AsmBuilder.Append(ThunkAssemblyEmitter.EmitThunk(descriptor, ThunkTargetArch.X86_64));

        return true;
    }

    /// <summary>
    /// Determines whether a direct integer return must be zero-extended by the x86_64 thunk, and
    /// from what source width. A no-payload (@frozen simple) enum is returned as a 1- or 2-byte tag;
    /// the System V AMD64 ABI does not require the callee to widen a sub-word return, so Swift's
    /// x86_64 codegen leaves the upper bits of %eax unspecified (e.g. <c>movb $1, %al</c>) while the
    /// generated C# reads the enum as a wider integer (its underlying type, at least 32 bits). The
    /// thunk must therefore zero-extend the tag. AArch64 mandates sub-word widening, so this signal
    /// is consumed only by the SysV target. Enum tags are non-negative, so zero-extension preserves
    /// the value.
    /// </summary>
    /// <returns>The source width in bytes (1 or 2) to zero-extend from, or 0 when no extension is
    /// needed: non-enum returns, or a tag already 4+ bytes wide that fully fills %eax/%rax.</returns>
    private static int ComputeReturnZeroExtension(TypeSpec returnSpec, ITypeDatabase typeDb)
    {
        if (returnSpec is not NamedTypeSpec named || !named.Name.Contains('.'))
            return 0;

        var swiftTypeName = SwiftTypeName.FromTypeSpec(named);
        if (!typeDb.TryGetTypeRecord(swiftTypeName, out var record))
            return 0;

        // Only no-payload (@frozen simple) enums are returned as a sub-word tag and read back as a
        // wider integer. UInt8/UInt16 scalars are read at their native width (no mismatch); a Bool
        // return is an i1 rather than a byte and is masked by the targets (RegisterSlot.IsBool).
        if (record.Kind != TypeRecordKind.Enum
            || !record.Flags.HasFlag(TypeRecordFlags.SimpleEnum)
            || !record.Flags.HasFlag(TypeRecordFlags.Frozen))
            return 0;

        // A no-payload simple enum's tag width is structural: 1 byte for ≤256 cases (every
        // realistic enum), 2 bytes for ≤65536. InlineSize carries the exact width only when the
        // record was built from live Swift metadata; cross-module / XML-loaded records persist
        // `simpleEnum`/`frozen` but NOT inlineSize, so it is null here. Defaulting null/0/1 to a
        // 1-byte zero-extension is correct for the entire realistic domain (the tag is
        // non-negative, so extending a value whose low byte already holds it is a no-op when the
        // upper bits happen to be clean, and the fix when they are dirty). A 4+ byte tag (>65536
        // cases) already fills %eax and needs no extension.
        return record.InlineSize switch { 2 => 2, null or 0 or 1 => 1, _ => 0 };
    }

    /// <summary>
    /// Checks if the method has any closure parameters (including optional closures).
    /// </summary>
    private static bool HasClosureParameters(MethodEnvironment env)
    {
        return env.MethodDecl.CSSignature.Skip(1).Any(env.ClosureHandler.IsClosure);
    }

    /// <summary>
    /// Checks if the method has any class reference parameters (including Optional&lt;Class&gt;).
    /// Used to reject constructors with class params from thunking — Swift init parameters
    /// follow +1 owned convention for class references, but thunks pass +0.
    /// </summary>
    private static bool HasClassReferenceParameters(MethodEnvironment env)
    {
        foreach (var arg in env.MethodDecl.CSSignature.Skip(1))
        {
            if (arg.SwiftTypeSpec.IsEmptyTuple)
                continue;

            var spec = arg.SwiftTypeSpec;

            // Unwrap Optional<T> to check the inner type
            if (spec is NamedTypeSpec named && named.Name == "Swift.Optional"
                && named.GenericParameters.Count == 1)
            {
                spec = named.GenericParameters[0];
            }

            if (env.TypeDatabase.TryGetTypeRecord(spec, out var record)
                && record.Kind == TypeRecordKind.Class)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Checks if the method has any ObjC-bridgeable value type parameters or return type.
    /// ObjC-bridgeable types (URL) cross the @_cdecl boundary as ObjC pointers and need
    /// Swift-side bridge conversion (Unmanaged → as! URL) that only @_cdecl wrappers provide.
    /// </summary>
    private static bool HasObjCBridgeableParamsOrReturn(MethodEnvironment env)
    {
        // Check parameters (unwrap Optional<T> to check inner type)
        foreach (var arg in env.MethodDecl.CSSignature.Skip(1))
        {
            if (arg.SwiftTypeSpec.IsEmptyTuple)
                continue;
            var spec = MarshallingHelpers.UnwrapOptionalTypeSpec(arg.SwiftTypeSpec) ?? arg.SwiftTypeSpec;
            if (env.TypeDatabase.TryGetTypeRecord(spec, out var record)
                && MarshallingHelpers.IsObjCBridgeable(record))
                return true;
            // ObjC-bridgeable containers ([URL], [String: URL], Set<URL>) also need @_cdecl wrappers
            if (CdeclParamMapper.IsObjCBridgeableContainer(spec, env.TypeDatabase) ||
                CdeclParamMapper.IsOptionalObjCBridgeableContainer(arg.SwiftTypeSpec, env.TypeDatabase))
                return true;
        }
        // Check return type (unwrap Optional<T> to check inner type)
        var returnSpec = env.MethodDecl.CSSignature.First().SwiftTypeSpec;
        var unwrappedReturn = MarshallingHelpers.UnwrapOptionalTypeSpec(returnSpec) ?? returnSpec;
        if (!unwrappedReturn.IsEmptyTuple && env.TypeDatabase.TryGetTypeRecord(unwrappedReturn, out var retRecord)
            && MarshallingHelpers.IsObjCBridgeable(retRecord))
            return true;
        // ObjC-bridgeable container returns also need @_cdecl wrappers
        if (!returnSpec.IsEmptyTuple &&
            (CdeclParamMapper.IsObjCBridgeableContainer(returnSpec, env.TypeDatabase) ||
             CdeclParamMapper.IsOptionalObjCBridgeableContainer(returnSpec, env.TypeDatabase)))
            return true;
        return false;
    }

    /// <summary>
    /// Checks if all non-trivial parameters can be lowered by TypeLowering.
    /// Parameters that can't be lowered (Optional&lt;String&gt;, non-frozen structs, complex enums)
    /// need Swift-side type transformations that only @_cdecl wrappers provide.
    /// </summary>
    private static bool AreAllParametersLowerable(MethodEnvironment env)
    {
        foreach (var arg in env.MethodDecl.CSSignature.Skip(1))
        {
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                continue;
            if (arg.SwiftTypeSpec.IsEmptyTuple)
                continue;

            var lowering = TypeLowering.LowerParameterType(arg.SwiftTypeSpec, env.TypeDatabase);

            // Indirect param (0 register slots, IsIndirect=true — a non-frozen / address-only
            // struct passed by pointer, including ~Copyable). Only `consuming` (+1, Owned) is
            // unsafe: the bare tail-call thunk forwards the C# buffer pointer with no ownership
            // modeling, so Swift consumes/deinitializes the value AND the C# SafeHandle destroys
            // the same buffer → double-free. Route consuming params to the @_cdecl wrapper,
            // which models ownership (Swift-side `.move()` + C#-side MarkConsumed). Borrowing
            // (Shared) and default params are +0 — the caller retains ownership, so forwarding the
            // same initialized buffer pointer is ABI-correct and stays on the thunk. (InOut is
            // already rejected upstream by the IsInOut gate, so it never reaches here.)
            if (lowering != null && lowering.IsIndirect)
            {
                if (arg.Ownership == ParameterOwnership.Owned)
                    return false;
                continue;
            }

            // Single register-direct slot — safe for thunk register shifting.
            if (lowering != null && lowering.Slots.Count <= 1)
                continue;

            // Multi-slot params (e.g., 16B struct = 2 registers) can't be thunked:
            // cdecl and swiftcc may disagree on register file (int vs float) for mixed-type structs,
            // and the thunk assembly only does simple 1:1 register shifting.
            if (lowering != null && lowering.Slots.Count > 1)
                return false;

            // Can't lower via TypeLowering. Two value shapes are still single-register-safe
            // for the thunk's 1:1 register shifting even without a lowering result:
            if (env.TypeDatabase.TryGetTypeRecord(arg.SwiftTypeSpec, out var record))
            {
                // Class: always a single pointer.
                if (record.Kind == TypeRecordKind.Class)
                    continue;

                // Frozen simple enum: a tag-only enum is always ≤ 8 bytes and is passed in one
                // integer register, so forwarding it in a single GPR is correct regardless of its
                // exact byte width. LowerParameterType now declines it when InlineSize is unknown
                // (Finding 44 — don't fabricate a layout SIZE, which would corrupt struct-field
                // offsets), but thunk eligibility only needs "fits in one GPR", which a frozen
                // simple enum always satisfies. This mirrors the frozen-simple-enum branch of
                // NeedsReturnBridging on the return side; without it, the InlineSize-null cross-
                // compile path would needlessly drop every frozen-enum-param setter/method to the
                // @_cdecl wrapper. Non-frozen simple enums use the indirect resilient ABI and are
                // correctly NOT matched here (they lack the Frozen flag).
                // A one-case frozen enum is the exception: it has no size and takes no register.
                if (record.Kind == TypeRecordKind.Enum
                    && record.Flags.HasFlag(TypeRecordFlags.SimpleEnum)
                    && record.Flags.HasFlag(TypeRecordFlags.Frozen)
                    && !DirectSwiftCallLowering.IsZeroSizeFrozenSimpleEnum(record))
                    continue;
            }

            // Unknown/unlowerable parameter — thunk can't handle it safely
            return false;
        }
        return true;
    }

    /// <summary>
    /// Whether a thunk-routed argument must reach the thunk as a pointer to its value rather than
    /// as the value itself.
    ///
    /// <para>The thunk models every non-floating-point argument as exactly one integer register
    /// holding a scalar or a pointer (<see cref="ThunkDescriptor.ParameterCount"/>). A frozen struct
    /// that swiftcc passes indirectly (wider than its direct-passing budget) is a pointer on the Swift
    /// side, but its managed carrier is a by-value struct, and how a C caller places a by-value
    /// composite is ABI-specific: AAPCS64 replaces one larger than 16 bytes with a pointer to a caller
    /// copy, while System V AMD64 copies it onto the stack (MEMORY class) and leaves the register the
    /// thunk forwards unset. Passing the address explicitly is the one form every C ABI places in an
    /// integer register, so the managed side passes these by address on every architecture.</para>
    ///
    /// <para>A non-frozen struct is not included: its managed carrier is already the value's payload
    /// handle, a pointer. Register-sized frozen structs pass as themselves, and every other by-value
    /// aggregate (two eightbytes, floating-point aggregates) is refused by
    /// <see cref="AreAllParametersLowerable"/> before a thunk is chosen.</para>
    /// </summary>
    /// <param name="argument">The Swift argument.</param>
    /// <param name="typeDb">Type database used to resolve and lower the argument's type.</param>
    /// <returns>True when the managed side must pass the argument's address.</returns>
    public static bool ForwardsParameterByAddress(ArgumentDecl argument, ITypeDatabase typeDb)
    {
        if (argument.SwiftTypeSpec.IsEmptyTuple)
            return false;
        if (!typeDb.TryGetTypeRecord(argument.SwiftTypeSpec, out var record)
            || record.Kind != TypeRecordKind.Struct
            || !MarshallingHelpers.IsTypeFrozen(record))
            return false;
        return TypeLowering.LowerParameterType(argument.SwiftTypeSpec, typeDb) is { IsIndirect: true };
    }

    /// <summary>
    /// Whether the thunk's P/Invoke would pass or return a frozen struct with a Bool field by
    /// value (see the gate in <see cref="ShouldEmitThunk"/>). The return counts whatever its
    /// size, since the managed declaration returns the struct itself even when the thunk bridges
    /// an indirect result; an argument counts unless <see cref="ForwardsParameterByAddress"/>
    /// already hands the thunk its address.
    /// </summary>
    private static bool CarriesBoolFieldStructByValue(MethodEnvironment env)
    {
        if (IsBoolFieldFrozenStruct(ThunkReturnSpec(env), env.TypeDatabase))
            return true;
        return env.MethodDecl.CSSignature.Skip(1).Any(a =>
            IsBoolFieldFrozenStruct(a.SwiftTypeSpec, env.TypeDatabase)
            && !ForwardsParameterByAddress(a, env.TypeDatabase));
    }

    private static bool IsBoolFieldFrozenStruct(TypeSpec spec, ITypeDatabase typeDb)
        => !spec.IsEmptyTuple
           && typeDb.TryGetTypeRecord(spec, out var record)
           && record.Kind == TypeRecordKind.Struct
           && MarshallingHelpers.IsTypeFrozen(record)
           && record.Flags.HasFlag(TypeRecordFlags.HasBoolFields);

    /// <summary>
    /// Checks if the return type can be lowered for thunk codegen.
    /// For void returns and single-register returns (≤8B), lowering isn't required.
    /// For multi-register returns (>8B) without ABI field layout, the register assignment
    /// is unknown — reject to @_cdecl wrapper for safety.
    /// </summary>
    private static bool IsReturnTypeLowerable(MethodEnvironment env)
    {
        var returnSpec = ThunkReturnSpec(env);
        if (returnSpec.IsEmptyTuple)
            return true; // Void — no return to lower

        var lowering = TypeLowering.LowerReturnType(returnSpec, env.TypeDatabase);
        if (lowering != null)
            return true; // Successfully lowered

        // Can't lower — check if we actually need lowering for this return type.
        // Single-register returns (≤8B) and indirect returns are safe without lowering.
        // Multi-register returns (>8B frozen structs) without layout are NOT safe —
        // the thunk can't determine HFA vs non-HFA for correct return bridging.
        return !NeedsReturnBridging(returnSpec, env.TypeDatabase);
    }

    /// <summary>
    /// Checks if a return type needs bridging that TypeLowering couldn't provide.
    /// Called only when TypeLowering returned null — determines whether to reject
    /// the function from thunking (fall back to @_cdecl wrapper).
    ///
    /// Conservative by default: only explicitly safe return types (single-register returns
    /// like class pointers, simple enums, small frozen structs) are allowed through.
    /// Everything else is rejected because without TypeLowering we can't determine the
    /// register layout, and cdecl↔swiftcc return conventions may differ for multi-register
    /// non-HFA structs (e.g., Swift.String returns x0+x1 under swiftcc but Mono JIT may
    /// expect x8 indirect return under cdecl).
    /// </summary>
    private static bool NeedsReturnBridging(TypeSpec returnSpec, ITypeDatabase typeDb)
    {
        // Type not in database: unknown layout. Reject from thunking.
        // This catches Optional<T>, generic types, and unresolved framework types.
        if (!typeDb.TryGetTypeRecord(returnSpec, out var record))
            return true;

        // Classes return a single pointer (8 bytes) — safe for tail call
        if (record.Kind == TypeRecordKind.Class)
            return false;

        // Non-frozen structs are always indirect — both ABIs agree, no bridge needed.
        // Exception: bound generic non-frozen structs (e.g., Pair<A, B>) need bridging
        // because MethodRequiresIndirectResult returns false for them during ShouldEmitThunk
        // evaluation (UsesCdecl flags not set yet), so the cdecl P/Invoke won't set up x8
        // for indirect result. Fall back to @_cdecl wrapper which handles the buffer.
        if (record.Kind == TypeRecordKind.Struct && !record.Flags.HasFlag(TypeRecordFlags.Frozen))
        {
            if (returnSpec is NamedTypeSpec { ContainsGenericParameters: true })
                return true;
            return false;
        }

        // Frozen simple enums return in a single register — safe for tail call.
        // Non-frozen simple enums are returned indirectly (resilient ABI), so they
        // DO need bridging the thunk can't provide — fall through to return true.
        // A one-case frozen enum returns nothing, so a register return would hand back garbage.
        if (record.Kind == TypeRecordKind.Enum && record.Flags.HasFlag(TypeRecordFlags.SimpleEnum)
            && record.Flags.HasFlag(TypeRecordFlags.Frozen))
            return DirectSwiftCallLowering.IsZeroSizeFrozenSimpleEnum(record);

        // A frozen struct that reaches here has ALREADY failed TypeLowering (this method is only
        // consulted when LowerReturnType returned null), so its register file is unknown — even at
        // ≤ 8 bytes it is NOT safe to tail-call as if it were a single integer register. A struct
        // holding a single Float/Double (or any float-containing shape TypeLowering declined as
        // divergent) is returned in d0/xmm0 by swiftcc, while an integer tail-call reads x0/%rax and
        // sees 0. Without a layout we cannot tell integer from floating-point, so decline to
        // the @_cdecl wrapper, whose C-ABI return is correct by construction.

        // Everything else: multi-register, float-divergent, or unknown layout — needs bridging
        // that TypeLowering couldn't provide. Reject to @_cdecl wrapper.
        return true;
    }

    /// <summary>
    /// Checks if the self type can be handled by the thunk for instance methods.
    ///
    /// ABI background: ARM64 swiftcc uses x20 for self ONLY when self is passed by
    /// indirect pointer — that is, on classes, non-frozen structs, mutating methods,
    /// and setters (where self is inout). For non-mutating instance methods on frozen
    /// value types, swiftcc lowers self into the regular argument registers by value:
    ///   - HFA (≤4 same-typed FP fields): self in v0-v3 (d0-d3)
    ///   - 1-N integer slots ≤32B: self in x0/x1/x2/x3 by value
    ///   - ≤8B integer self: in w0/x0 (NOT x20, despite swiftself attribute)
    /// In all of these "expanded direct" cases, x20 is unused at the entry point of
    /// the Swift accessor/method. The thunk's `mov x20, x{ParameterCount}` writes a
    /// pointer into x20 that the callee never reads, while leaving the value-in-regs
    /// state uninitialized (or holding C# stack residue). The result: the accessor
    /// returns garbage for getters and silently corrupts/no-ops for non-mutating
    /// methods.
    ///
    /// Setters and mutating methods DO use x20 as an inout self pointer — `str d0,
    /// [x20]; ret` is the canonical setter body — so the thunk's pointer-in-x20
    /// matches what swiftcc expects. Those continue to thunk safely.
    ///
    /// PInvokeEmitter always emits IntPtr for self on thunked methods. For the cases
    /// covered above (mutating + setters + classes + non-frozen structs), the C#
    /// caller pins self and passes a pointer that the thunk forwards into x20. For
    /// non-mutating frozen-struct methods, this is fundamentally incompatible with
    /// the Swift ABI: there is no "pointer-in-x20" entry contract to forward to.
    /// Reject those so PropertyHandler/MethodHandler fall back to the @_cdecl wrapper
    /// where the Swift compiler emits the correct expanded-direct ABI.
    ///
    /// Note: TypeLowering.LowerStruct() models frozen structs as multi-register direct
    /// values (for return type bridging). That lowering is NOT used for self — the
    /// ThunkDescriptor.SelfLowering field is stored but never read by ThunkAssemblyEmitter.
    /// </summary>
    private static bool IsSelfTypeLowerable(MethodEnvironment env)
    {
        var methodDecl = env.MethodDecl;
        if (methodDecl.MethodType == MethodType.Static || methodDecl.IsConstructor)
            return true; // No self parameter

        if (env.ParentDecl is not TypeDecl parentType)
            return true;

        // Classes use pointer self — no lowering needed
        if (env.ParentDecl is ClassDecl)
            return true;

        // Non-frozen structs use indirect pointer self in x20 — no lowering needed
        if (env.ParentDecl is StructDecl structDecl && !structDecl.IsFrozen)
            return true;

        // Frozen value-type self: swiftcc only places self in x20 when the method
        // mutates self (mutating funcs, property/subscript setters). Non-mutating
        // methods (and getters) use the expanded-direct ABI where self is passed by
        // value across argument registers. Property/subscript setters are not marked
        // IsMutating in the ABI parser (the funcSelfKind field is absent on setter
        // accessor nodes) so we infer "self-by-pointer" from the explicit mutating
        // flag OR the setter naming convention.
        bool selfIsIndirectPointer =
            methodDecl.IsMutating || MarshallingHelpers.MethodIsSetter(methodDecl);
        if (env.ParentDecl is StructDecl frozenStruct && frozenStruct.IsFrozen
            && !selfIsIndirectPointer)
        {
            return false;
        }

        // Mutating frozen-struct method (or setter) — verify InlineSize is available.
        // The thunk's `mov x20, x{ParameterCount}` forwards the inout-self pointer
        // that the C# caller pinned. Correct for any size.
        var parentSpec = new NamedTypeSpec(parentType.SwiftTypeName.ModuleQualifiedName);
        if (env.TypeDatabase.TryGetTypeRecord(parentSpec, out var record)
            && record.InlineSize.HasValue)
        {
            return true;
        }

        // TypeRecord not found or InlineSize unknown — conservatively reject.
        // Without InlineSize data we can't confirm this is a valid frozen struct.
        return false;
    }

    /// <summary>
    /// Verifies that the Swift call target symbol the thunk will reference (via bl instruction)
    /// is actually exported by the module's TBD. ObjC-routed properties (@objc dynamic) and
    /// methods without vtable entries don't emit Tj dispatch thunk symbols, so the thunk's
    /// bl instruction would reference a non-existent symbol and fail at link time.
    /// Returns true if the symbol is exported or if no TBD is available (optimistic).
    /// </summary>
    private static bool IsSwiftCallTargetExported(MethodEnvironment env)
    {
        var methodDecl = env.MethodDecl;
        var moduleDecl = methodDecl.ModuleDecl;
        if (moduleDecl?.ExportedSymbols == null)
            return true; // No TBD available — optimistically allow

        // Resolve the symbol the thunk would call (including Tj suffix for vtable dispatch)
        var swiftSymbol = SwiftCallTargetResolver.Resolve(methodDecl, env.ParentDecl);
        // ExportedSymbols stores symbols without leading underscore (stripped by TBD parser)
        return moduleDecl.ExportedSymbols.Contains(swiftSymbol);
    }

    /// <summary>
    /// Gets the metadata accessor symbol (with leading underscore) for the parent type.
    /// Used by constructors and static methods that need metatype in x20.
    /// The metadata accessor is stored in the TypeRecord (e.g., "$s6Module4TypeCMa" for classes).
    /// </summary>
    private static string? GetMetadataAccessorSymbol(BaseDecl parentDecl, ITypeDatabase typeDb)
    {
        if (parentDecl is not TypeDecl typeDecl)
            return null;

        // StructDecl has MetadataAccessor directly
        if (parentDecl is StructDecl sd && !string.IsNullOrEmpty(sd.MetadataAccessor))
            return "_" + sd.MetadataAccessor;

        // For classes (and other types), look up from TypeRecord in the TypeDatabase
        var parentSpec = new NamedTypeSpec(typeDecl.SwiftTypeName.ModuleQualifiedName);
        if (typeDb.TryGetTypeRecord(parentSpec, out var record)
            && !string.IsNullOrEmpty(record.MetadataAccessor))
            return "_" + record.MetadataAccessor;

        return null;
    }
}
