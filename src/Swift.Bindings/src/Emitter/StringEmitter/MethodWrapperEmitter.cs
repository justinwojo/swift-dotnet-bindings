// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Emits per-method @_cdecl Swift wrappers that route instance/static method P/Invokes
/// through C calling convention, eliminating CallConvSwift ABI mismatches on NativeAOT/ARM64.
///
/// For each method, generates a @_cdecl free function in the wrapper library that:
/// - Receives C-compatible parameters (primitives pass through, structs/classes as pointers)
/// - Reconstructs self for instance methods (class: Unmanaged, struct: load/pointer)
/// - Calls the actual Swift method
/// - Returns the result via C ABI (class → retained pointer, struct → writes to result buffer)
///
/// Handles throwing methods, mutating struct methods, string returns (SBW_Utf8Slice),
/// and static methods. Follows the ConstructorWrapperEmitter/PropertyWrapperEmitter pattern.
/// State tracked on <see cref="ModuleEmissionContext"/>.
/// </summary>
public static class MethodWrapperEmitter
{
    /// <summary>
    /// Pure query: determines whether a method should use a @_cdecl wrapper.
    /// Guards: xcframework mode, non-generic parent, non-constructor, non-accessor,
    /// no closures, no protocol existentials, no async, etc.
    /// </summary>
    public static bool ShouldEmitWrapper(MethodEnvironment env)
        => EvaluateWrapperEligibility(env).IsWrappable;

    /// <summary>
    /// Single eligibility traversal for method @_cdecl wrappers: returns whether the method
    /// will be wrapped and, if not, the first guard that rejected it. <see cref="ShouldEmitWrapper"/>
    /// is its boolean shim, so the predicate and the rejection diagnostic can never drift (Finding 12).
    /// </summary>
    public static WrapperEligibility EvaluateWrapperEligibility(MethodEnvironment env)
    {
        // 1. Must NOT be a constructor (constructors handled by ConstructorWrapperEmitter)
        if (env.MethodDecl.IsConstructor)
            return WrapperEligibility.Reject("constructor");

        // 2. Must NOT be an accessor (property accessors handled by PropertyWrapperEmitter; subscripts deferred)
        if (env.MethodDecl.IsAccessor)
            return WrapperEligibility.Reject("accessor");

        // 3. Must NOT already have a cdecl property wrapper
        if (env.MethodDecl.UsesCdeclPropertyWrapper)
            return WrapperEligibility.Reject("cdecl_property_wrapper");

        // Shared guards: xcframework, internal, SPI, non-copyable, async, actor, inherited generic context
        var memberReason = WrapperValidation.GetMemberRejectionReason(env, MemberKind.Method,
            isModuleInternal: env.MethodDecl.IsModuleInternal,
            isSpiProtected: env.MethodDecl.IsSpiProtected,
            isAsync: env.MethodDecl.IsAsync,
            isActorIsolated: env.MethodDecl.IsActorIsolated,
            isMainActorIsolated: env.MethodDecl.IsMainActorIsolated,
            isNonisolated: env.MethodDecl.IsNonisolated);
        if (memberReason != null)
            return WrapperEligibility.Reject(memberReason);

        // 5. Must be on a type or module (free function)
        var parentTypeDecl = env.ParentDecl as TypeDecl;
        if (parentTypeDecl == null && env.ParentDecl is not ModuleDecl)
            return WrapperEligibility.Reject("no_parent");

        // 5b. Generic parent type — allow methods using protocol-based type erasure.
        // (inherited generic context is already checked by CanEmitMember)
        if (parentTypeDecl?.IsGeneric == true)
        {
            if (!CanEmitGenericWrapper(env, parentTypeDecl))
                return WrapperEligibility.Reject("generic_parent_type");
            // Inout on generic parent: the protocol static-dispatch path handles concrete
            // (non-T-referencing) inout params by threading UnsafeMutableRawPointer through
            // the protocol boundary and doing the load/call/write-back inside the extension
            // body. Inout params whose type references a parent generic parameter can't
            // bind a concrete typed pointer, so those fall back to CallConvSwift.
            // HasInoutWithAbiMismatch (step 11b below) still rejects String/class/non-frozen
            // inout types that don't map cleanly onto UnsafeMutableRawPointer.
            var parentGenericParamNames = parentTypeDecl.GenericParameters
                .Select(p => p.TypeName)
                .ToHashSet();
            if (env.MethodDecl.CSSignature.Skip(1).Any(a => a.IsInOut &&
                WrapperValidation.TypeSpecReferencesGenericParam(a.SwiftTypeSpec, parentGenericParamNames)))
                return WrapperEligibility.Reject("generic_parent_inout");
        }

        var parameterVerdict = EvaluateParameterShapeEligibility(env);
        if (!parameterVerdict.IsWrappable)
            return parameterVerdict;

        // 13. Not already using wrapper library (DebugParam, ArraySlice, etc. own the wrapper)
        if (env.MethodDecl.UsesWrapperLibrary)
            return WrapperEligibility.Reject("uses_wrapper_library");

        // 14-15d. Type-signature checks (metatype, opaque, DynamicSelf, unsupported generics).
        var typeSigReason = GetUnsupportedTypeSignatureReason(env);
        if (typeSigReason != null)
            return WrapperEligibility.Reject(typeSigReason);

        // 17. Nested type returns — ALLOWED. @_cdecl wrapper return types use C-compatible types
        //     (Int32 for simple enums, void+resultPtr for indirect results, UnsafeMutableRawPointer
        //     for class pointers). The nested type only appears in the function BODY.

        return WrapperEligibility.Wrappable;
    }

    /// <summary>
    /// The signature half of <see cref="EvaluateWrapperEligibility"/>: whether the @_cdecl method
    /// wrapper can carry this member's parameters and result, leaving aside who owns the member
    /// (its parent, isolation, visibility, or a wrapper another route already claimed). A member
    /// synthesized from a protocol extension asks this, so the shapes it is bound with are the
    /// shapes an ordinary method of the conformer is bound with.
    /// </summary>
    internal static WrapperEligibility EvaluateSignatureEligibility(MethodEnvironment env)
    {
        var parameterVerdict = EvaluateParameterShapeEligibility(env);
        if (!parameterVerdict.IsWrappable)
            return parameterVerdict;
        var typeSigReason = GetUnsupportedTypeSignatureReason(env);
        return typeSigReason != null ? WrapperEligibility.Reject(typeSigReason) : WrapperEligibility.Wrappable;
    }

    /// <summary>
    /// Guards 6 through 12 of <see cref="EvaluateWrapperEligibility"/>, in their order: the
    /// parameter shapes the wrapper's argument lowering can and cannot carry.
    /// </summary>
    private static WrapperEligibility EvaluateParameterShapeEligibility(MethodEnvironment env)
    {
        var parentTypeDecl = env.ParentDecl as TypeDecl;

        // 6. Method-level generics (e.g., func pair<T,U>(...)) have no C-callable ABI of their
        // own, so they route through the opening wrapper when their constraint shape can be
        // reconstructed from type-argument metadata alone, and are refused otherwise.
        // MethodDecl.IsGeneric is true for ALL methods on generic types because the ABI JSON
        // includes the parent's generic signature in each method's GenericSig. Only block methods
        // that have their OWN generic parameters (not inherited from the parent type).
        if (WrapperValidation.HasMethodOwnGenericParameters(env.MethodDecl)
            && !MethodLevelGenericOpening.IsOpenable(env))
            return WrapperEligibility.Reject("method_level_generics");

        // 8. Closure parameters: allowed only when NeedsClosureCdeclWrapper validates them
        // AND no unsupported async closures. Baseline-shape async-throwing closures
        // (`() async throws -> T` with T a blittable primitive) are bridged via
        // the async wrapper's withCheckedThrowingContinuation harness, so they fall
        // outside the "unsupported" bucket.
        var hasClosureParameters = env.MethodDecl.CSSignature.Skip(1).Any(env.ClosureHandler.IsClosure);
        if (hasClosureParameters)
        {
            if (!ClosureEmitter.NeedsClosureCdeclWrapper(env.MethodDecl, env.ClosureHandler))
                return WrapperEligibility.Reject("closure_params");
            // Distinct from the guard above: the closure shape itself is bridgeable, but it is
            // `async` in a position the wrapper harness cannot start. Sharing one token here
            // would collapse two different consumer-facing causes into one histogram bucket
            // and one [Obsolete] sentence.
            if (HasUnsupportedAsyncClosure(env))
                return WrapperEligibility.Reject("async_closure");
        }

        // 11a. This ordinary synchronous producer owns initialized String storage through
        // MapInout + defer and the managed owning BufferRef/finally plan. Other producers
        // keep the shared capability off. Do not infer closure/generic/noncopyable
        // compositions from that single-address String contract.
        var supportsInoutString = env.MethodDecl.CSSignature.Skip(1).Any(a =>
                a.IsInOut && MarshallingHelpers.IsSwiftString(a.SwiftTypeSpec)) &&
            !env.MethodDecl.IsAsync && !env.MethodDecl.IsGeneric &&
            parentTypeDecl?.IsGeneric != true && !hasClosureParameters &&
            !env.ClosureHandler.IsClosure(env.MethodDecl.CSSignature[0]) &&
            !WrapperValidation.IsNonCopyableStructParent(env.ParentDecl) &&
            !env.MethodDecl.CSSignature.Any(a => WrapperValidation.IsNonCopyableType(
                a.SwiftTypeSpec, env.TypeDatabase, env.MethodDecl.ModuleDecl));
        if (WrapperValidation.HasInoutWithAbiMismatch(env, supportsInoutString))
            return WrapperEligibility.Reject("inout_abi_mismatch");

        // 11b. Variadic parameters are supported via the unsafeBitCast bridge when the shape is
        // simple (non-generic parent, no throws, no closures, no inout, no method-own
        // generics). The wrapper assigns the variadic Swift method to a function reference of
        // type `(T...) -> R`, then bitCasts to `([T]) -> R` and calls with the runtime array.
        // Variadic-pack and traditional variadic share ABI (both lower to Array<T>); the type
        // system tracks the variadic-ness but the call lowering is the same. Covers the
        // AppShortcutsBuilder.buildBlock sites. Unsupported variadic shapes still fall back
        // to CallConvSwift P/Invoke.
        if (env.MethodDecl.HasVariadicParameter && !IsSupportedVariadicShape(env))
            return WrapperEligibility.Reject("variadic_parameter");

        // 11d. Parameters with Swift's `_const` modifier require a compile-time-constant
        // literal at the call site. The @_cdecl wrapper would forward a runtime value;
        // Swift rejects the call with "expect a compile-time constant literal". ABI JSON
        // strips this annotation — the flag is sourced from the swiftinterface.
        if (env.MethodDecl.CSSignature.Skip(1).Any(a => a.IsConstLiteral))
            return WrapperEligibility.Reject("const_literal_parameter");

        // 12. Nested frozen struct parameters — ALLOWED wherever the nested name stays in the
        // wrapper BODY, refused where it reaches the SIGNATURE. The older refusal read "@_cdecl
        // can't represent nested Swift types in C ABI", which is true of passing such a struct BY
        // VALUE and false of the lowering that runs for custom frozen structs: 12b transports
        // those as UnsafeRawPointer and rebuilds them in the body, where a nested name is ordinary
        // Swift. The by-value arm is the exception the narrowed check keeps — it writes the Swift
        // type into the signature, and its system/Apple test is module-based, so a nested type
        // from one of those modules reaches C under a spelling it has no name for.
        if (env.MethodDecl.CSSignature.Skip(1).Any(a => WrapperValidation.IsByValueNestedStructParam(a, env)))
            return WrapperEligibility.Reject("nested_frozen_struct_parameter");

        // 12b. Non-primitive frozen struct parameters are now handled via UnsafeRawPointer
        // in @_cdecl wrappers — no longer a skip reason.

        return WrapperEligibility.Wrappable;
    }

    /// <summary>
    /// Returns true if the method has any unsupported type signature for @_cdecl wrapping.
    /// Covers: unsupported generic containers (Result, Optional&lt;existential&gt;), metatype
    /// params/return, and DynamicSelf on non-class parents.
    /// </summary>
    internal static bool HasUnsupportedTypeSignature(MethodEnvironment env)
        => GetUnsupportedTypeSignatureReason(env) != null;

    /// <summary>
    /// Reason-returning twin of <see cref="HasUnsupportedTypeSignature"/>: names the first
    /// unsupported type-signature condition, or null when the signature is supported.
    /// <see cref="HasUnsupportedTypeSignature"/> is its boolean shim (Finding 12).
    /// </summary>
    internal static string? GetUnsupportedTypeSignatureReason(MethodEnvironment env)
    {
        // 14. No unsupported generic container params/returns (Array, Dictionary, Set, Optional<existential>).
        //     Optional<value-type> allowed (IndirectResult). Optional<existential> blocked (needs proxy).
        if (HasUnsupportedGenericContainerParamsOrReturn(env))
            return "unsupported_generic_container";

        // 14b. No metatype parameters (Any.Type, T.Type) — not C-representable, renders as bare "Type".
        //      Includes Optional<Metatype> (e.g. AnyClass.Type?) which would otherwise be
        //      misclassified by IsProtocolExistentialType and emitted as "any AnyClass.Type".
        //      A `T.Type` for an own generic T the opening route forwards itself is not a C slot.
        if (env.MethodDecl.CSSignature.Skip(1).Any(a =>
                WrapperValidation.IsMetatypeTypeIncludingOptional(a.SwiftTypeSpec)
                && !MethodLevelGenericOpening.IsElidedMetatypeArgument(env, a)))
            return "metatype_param";

        var returnSpec = env.MethodDecl.CSSignature.First().SwiftTypeSpec;

        // 14c. No metatype return types (including Optional<Metatype>)
        if (WrapperValidation.IsMetatypeTypeIncludingOptional(returnSpec))
            return "metatype_return";

        // 15. Opaque return types (some Protocol): ALLOWED — routed through IndirectResult.
        // The @_cdecl wrapper boxes `some Protocol` into `any Protocol` via
        // initializeMemory(as: (any Protocol).self). ExistentialBypassEmitter renders
        // ProtocolListTypeSpec{IsOpaque:true} as "any Protocol" automatically.

        // 15b. Closure returns: allowed — routed through IndirectResult (resultPtr buffer).
        // @_cdecl wrapper writes closure to resultPtr via initializeMemory; C# reads SwiftClosureData.

        // 15c. Tuple returns: allowed — routed through IndirectResult (resultPtr buffer).
        // @_cdecl wrapper writes tuple to resultPtr via initializeMemory(as: (T1, T2).self).

        // 15d. DynamicSelf returns: allowed for class parents — Self resolves to parent class type.
        // @_cdecl wrapper returns Unmanaged.passRetained(result).toOpaque() (class pointer).
        // Structs/enums with DynamicSelf blocked — Unmanaged requires class type.
        if (returnSpec.IsDynamicSelf && env.ParentDecl is not ClassDecl)
            return "dynamic_self_non_class";

        // 15e. Optional<Self> returns: allowed for class parents (same reason as 15d).
        // The IsOptionalSupportedForCdecl gate lets Optional<Self> through the unsupported-generic
        // container check, but we must reject it on struct/enum parents because Unmanaged.passRetained
        // requires a class type.
        if (returnSpec is NamedTypeSpec optSelfReturn && optSelfReturn.Name == "Swift.Optional"
            && optSelfReturn.GenericParameters.Count == 1
            && optSelfReturn.GenericParameters[0].IsDynamicSelf
            && env.ParentDecl is not ClassDecl)
            return "optional_self_non_class";

        return null;
    }

    /// <summary>
    /// Gets the @_cdecl symbol name for a method wrapper.
    /// Pure function — no side effects, safe to call before emission.
    /// </summary>
    public static string GetMethodSymbolName(string moduleName, string typeName, string methodName, string originalMangledName)
    {
        var hash = EmitterUtility.DeterministicHash8(originalMangledName);
        var safeTypeName = typeName.Replace(".", "_");
        return $"SBW_{moduleName}_{safeTypeName}_{methodName}_{hash}";
    }

    /// <summary>
    /// Emits a Swift @_cdecl wrapper function for a method.
    /// The wrapper receives C-compatible parameters, reconstructs self for instance methods,
    /// calls the Swift method, and returns the result via C ABI.
    /// </summary>
    /// <param name="swiftWriter">The Swift writer for the wrapper .swift file.</param>
    /// <param name="env">The method environment with method info.</param>
    /// <param name="ctx">The per-module emission context for dedup tracking.</param>
    /// <param name="silgenTarget">Optional @_silgen_name symbol to call instead of direct method (for default param overloads).</param>
    /// <param name="silgenHasResultBuffer">When true, the silgen target has a _resultBuf parameter for large optional returns.</param>
    public static void EmitSwiftMethodWrapper(
        SwiftWriter swiftWriter,
        MethodEnvironment env,
        ModuleEmissionContext? ctx = null,
        string? silgenTarget = null,
        bool silgenHasResultBuffer = false)
    {
        ctx ??= ModuleEmissionContext.CreateImplicitFallback();

        var methodDecl = env.MethodDecl;
        var parentTypeDecl = env.ParentDecl as TypeDecl;
        var parentModuleDecl = env.ParentDecl as ModuleDecl;
        if (parentTypeDecl == null && parentModuleDecl == null) return;

        var symbolName = env.EmissionSymbol; // AF13: the cdecl symbol promoted by the caller

        // Detect skip-paths BEFORE registering the symbol, so the wrapper-symbol contract
        // never reports a symbol as registered when the @_cdecl wasn't actually written.
        // Currently the only post-setup skip is the generic-static-dispatch extension-method
        // collision case below, which redirects to EmitGenericStaticDispatchMethod and bails
        // without producing Swift output.
        if (parentTypeDecl != null
            && WouldGenericStaticDispatchSkipForExtensionCollision(env, parentTypeDecl, out var skippedSwiftName))
        {
            swiftWriter.WriteLine();
            swiftWriter.WriteLines($$"""
                // Generic static dispatch wrapper skipped for '{{skippedSwiftName}}':
                // extension method has same-name overload on parent type — unconstrained
                // extension cannot disambiguate (constraint propagation not yet supported).
                """);
            return;
        }

        // Constrained-extension methods on generic parents: the wrapper's conformance
        // extension is emitted WITHOUT a where-clause, so any extra constraints (e.g.
        // `extension Mapper where N : ImmutableMappable` or `where N.Element : P`)
        // drop on the floor. Two failure modes follow, depending on dispatch path:
        // (1) GSM path — the constrained method becomes invisible at the wrapper call
        //     site and Swift's overload resolution bridges via implicit conversions
        //     (Any → Any?, etc.), producing wrappers that fail to compile
        //     (e.g., `map(JSONObject:Any) throws -> N` mis-resolves to `map(JSONObject:Any?) -> N?`).
        // (2) Instance-class-dispatch path (EmitGenericClassProtocolAndConformance)
        //     — swiftc rejects `extension Box: _SBW_P_<hash> {}` outright because the
        //     protocol requirement is only available under the extension's where-clause.
        // Skip in both cases until conditional-conformance wrapper extensions are supported.
        if (parentTypeDecl != null
            && WouldGenericStaticDispatchSkipForNarrowerConstraint(env, parentTypeDecl, out var narrowedSwiftName))
        {
            swiftWriter.WriteLine();
            swiftWriter.WriteLines($$"""
                // Generic static dispatch wrapper skipped for '{{narrowedSwiftName}}':
                // method has narrower generic constraints than its parent type —
                // the wrapper extension is unconstrained, so the constrained method
                // is invisible at the call site (conditional-conformance wrapper not yet supported).
                """);
            return;
        }

        // Route through the cross-emitter structural-identity registry so a prior
        // claim from ProtocolExtensionEmitter on the same Swift method (carried
        // forward on the synthetic MethodDecl as StructuralIdentityKey) is honored
        // even when the two emitters would render different @_cdecl symbol strings.
        // For ordinary methods StructuralIdentityKey is null and the symbol string
        // itself is the structural identity — equivalent to the prior
        // TryAddMethodWrapperSymbol.
        var sourceKey = methodDecl.StructuralIdentityKey ?? symbolName;
        var sourceTypeName = parentTypeDecl?.SwiftTypeName.ModuleQualifiedName
            ?? parentModuleDecl?.Name
            ?? string.Empty;
        if (!ctx.TryClaimWrapperSymbol(sourceTypeName, methodDecl.Name, sourceKey, symbolName, DeclIdFactory.ForMethod(methodDecl)))
            return; // Already emitted

        // Method-level generics: a @_cdecl function cannot carry generic context, so the wrapper
        // is a free function that takes the type-argument metadata as ordinary pointers and
        // re-enters the generic context by opening them. Route selection happened at guard 6 and
        // is recorded on the decl, so a synthesized decl can never fall in here by accident.
        if (methodDecl.UsesMethodLevelGenericOpening
            && MethodLevelGenericOpening.TryBuildPlan(env, out var openedGenerics))
        {
            MethodLevelGenericWrapperEmitter.Emit(swiftWriter, env, ctx, symbolName, openedGenerics);
            return;
        }

        var moduleName = parentTypeDecl?.SwiftTypeName.Module ?? parentModuleDecl!.Name;
        var moduleQualifiedSwiftName = parentTypeDecl?.SwiftTypeName.ModuleQualifiedName ?? "";

        bool isClass = env.ParentDecl is ClassDecl;
        bool isStatic = methodDecl.MethodType == MethodType.Static || parentTypeDecl == null;
        bool isMutating = methodDecl.IsMutating;
        bool throws = methodDecl.Throws;
        bool isNonCopyableParent = !isClass && !isStatic && WrapperValidation.IsNonCopyableStructParent(env.ParentDecl);
        // Consuming self on a ~Copyable parent: the method takes ownership of self, so the wrapper
        // must move() the value out of the caller-owned buffer (a borrow via .pointee cannot be
        // consumed) — see selfRef below. That requires a MUTABLE raw pointer for self_. The paired
        // C# handle is marked consumed after the P/Invoke (WrapperEmitter) so the value-witness
        // Destroy doesn't run a second time. Copyable parents keep the borrow path (implicit copy).
        bool consumesSelf = isNonCopyableParent && methodDecl.IsConsuming;

        // Determine return mapping
        var (returnTypeSpec, isVoidReturn, isString, isLsrReturn, returnMapping, needsResultPtr) = ClassifyCdeclReturn(env);

        // Ensure SBW_Utf8Slice infrastructure is emitted for string returns
        if (isString)
        {
            Utf8SliceEmitter.EmitIfNeeded(swiftWriter, ctx);
            Utf8SliceEmitter.EmitFreeIfNeeded(swiftWriter, moduleName, ctx);
        }

        // Build Swift parameter list for the @_cdecl wrapper.
        // Phase ordering is determined by CdeclSignatureContract.
        // ResultPtr is handled outside the loop using the emitter's own needsResultPtr logic
        // (GetCdeclReturnMapping), matching the PInvoke pattern where HandleReturnType handles it.
        var swiftParams = new List<string>();
        var reconstructionLines = new List<string>();
        var closureAdapterLines = new List<string>();
        var writeBackLines = new List<string>();
        var callArgs = new List<string>();
        var keptArgs = methodDecl.CSSignature.Skip(1).ToList();

        // Result buffer parameter (first, for indirect results and string returns)
        if (needsResultPtr)
        {
            swiftParams.Add("_ resultPtr: Swift.UnsafeMutableRawPointer");
        }

        // When calling a silgen target, all parameters use _ (no external labels).
        bool omitLabels = silgenTarget != null;

        bool isGenericParent = WrapperValidation.IsGenericParent(env.ParentDecl);
        bool needsStaticDispatch = WrapperValidation.NeedsGenericDispatch(env, MemberKind.Method);

        // For generic static dispatch methods, delegate to the specialized emitter. Statics on a
        // generic parent take the same route: the call goes through the metatype the wrapper
        // rebuilds from the type-parameter metadata, so no receiver is needed.
        if (needsStaticDispatch && parentTypeDecl != null)
        {
            EmitGenericStaticDispatchMethod(swiftWriter, env, ctx, symbolName,
                parentTypeDecl, moduleQualifiedSwiftName,
                isClass, isStatic, isMutating, throws, returnTypeSpec, isVoidReturn, isString,
                needsResultPtr, returnMapping);
            return;
        }

        bool isGenericClassParent = IsGenericClassParent(env.ParentDecl);

        var order = CdeclSignatureContract.DetermineParameterOrder(env, overrideNeedsResultPtr: needsResultPtr);
        foreach (var phase in order.Phases)
        {
            switch (phase)
            {
                case CdeclPhase.ResultPtr:
                    break; // Already handled above

                case CdeclPhase.ErrorOut:
                    swiftParams.Add("_ errorOut: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>");
                    break;

                case CdeclPhase.Self:
                    // consuming self needs a mutable pointer so the wrapper can move() the value
                    // out of the buffer; mutating self needs it to write mutations back.
                    if (isClass || isMutating || consumesSelf)
                        swiftParams.Add("_ self_: Swift.UnsafeMutableRawPointer");
                    else
                        swiftParams.Add("_ self_: Swift.UnsafeRawPointer");
                    break;

                case CdeclPhase.Arguments:
                    var lowered = LowerArguments(swiftWriter, env, ctx, keptArgs, omitLabels,
                        calleeTakesAFunction: silgenTarget != null);
                    swiftParams.AddRange(lowered.SwiftParams);
                    reconstructionLines.AddRange(lowered.ReconstructionLines);
                    closureAdapterLines.AddRange(lowered.ClosureAdapterLines);
                    callArgs.AddRange(lowered.CallArgs);
                    writeBackLines.AddRange(lowered.WriteBackLines);
                    break;

                case CdeclPhase.Metadata:
                    if (isGenericClassParent && parentTypeDecl != null)
                    {
                        for (int i = 0; i < parentTypeDecl.GenericParameters.Count; i++)
                        {
                            swiftParams.Add($"_ _metadata{i}: Swift.UnsafeRawPointer");
                        }
                        // Add PWT parameters for constrained generic types.
                        // Only include PWT for resolvable conformances (no associated types
                        // or Self requirements) to match what C# P/Invoke passes. Members on
                        // parents with unresolvable conformances are gated upstream by
                        // GenericDispatchEmitter.CanEmitGenericDispatch via
                        // MetatypeHelperEmitter.HasUnresolvableTypeConformances, so we never
                        // reach this line for those types today.
                        int pwtCount = MetatypeHelperEmitter.GetResolvablePwtParameterCount(parentTypeDecl, env.TypeDatabase);
                        for (int pi = 0; pi < pwtCount; pi++)
                        {
                            swiftParams.Add($"_ _pwt{pi}: Swift.UnsafeRawPointer");
                        }
                    }
                    break;
            }
        }

        var swiftParamString = string.Join(", ", swiftParams);

        // Build return clause
        string returnClause;
        if (isVoidReturn || needsResultPtr)
            returnClause = "";
        else
            returnClause = $" -> {returnMapping.CdeclReturnType}";

        // Build the Swift function name
        var swiftFuncName = $"_sbw_method_{EmitterUtility.DeterministicHash8(symbolName)}";

        // Build call arguments string
        var callArgString = string.Join(", ", callArgs);

        // Build the call expression
        // For mutating methods, use through-pointer access so mutations write back.
        // For noncopyable types, use inline borrow to avoid copy (let obj = ...pointee copies).
        string selfRef;
        if (isStatic && parentTypeDecl != null)
            selfRef = moduleQualifiedSwiftName;
        else if (isStatic)
            selfRef = "";  // Free function: no type prefix
        else if (consumesSelf)
            // Consuming self on ~Copyable: move() takes ownership out of the buffer (deinitializing
            // it) and yields an owned value the consuming method can take. A .pointee borrow here is
            // rejected by swiftc ("is borrowed and cannot be consumed"). The C# handle is marked
            // consumed after the call so the now-empty buffer is freed without a second Destroy.
            selfRef = $"self_.assumingMemoryBound(to: {moduleQualifiedSwiftName}.self).move()";
        else if ((isMutating || isNonCopyableParent) && !isClass)
            selfRef = $"self_.assumingMemoryBound(to: {moduleQualifiedSwiftName}.self).pointee";
        else
            selfRef = "obj";

        // When calling a @_silgen_name target that has its own _resultBuf parameter
        // (for large optional returns), forward resultPtr and skip result handling in this wrapper.
        bool silgenHandlesResult = silgenTarget != null && silgenHasResultBuffer && needsResultPtr;
        if (silgenHandlesResult)
        {
            // Append resultPtr to the call — the silgen function writes to _resultBuf directly
            callArgString = string.IsNullOrEmpty(callArgString)
                ? "resultPtr"
                : $"{callArgString}, resultPtr";
        }

        string callExpr;
        if (silgenTarget != null)
        {
            callExpr = string.IsNullOrEmpty(selfRef)
                ? $"{silgenTarget}({callArgString})"
                : $"{selfRef}.{silgenTarget}({callArgString})";
        }
        else if (methodDecl.HasVariadicParameter)
        {
            // Variadic call site: Swift has no runtime splat operator, so we can't write
            // `foo(myArray)` where foo takes `T...`. The (T...) -> R and ([T]) -> R function
            // types share ABI (variadic lowers to Array<T> at SIL), so we can unsafeBitCast
            // the function reference. The variadic-form `as` cast disambiguates overloads.
            // Strip argument labels — function values are called positionally, and Swift
            // rejects `(f as (Int) -> Int)(x: 1)` with "extraneous argument label".
            var swiftMethodName = NameProvider.ParserNameToSwift(methodDecl);
            var prefix = string.IsNullOrEmpty(selfRef) ? "" : $"{selfRef}.";
            var variadicSig = BuildVariadicCastSignature(methodDecl, useArrayForm: false);
            var arraySig = BuildVariadicCastSignature(methodDecl, useArrayForm: true);
            var positionalCallArgs = string.Join(", ", callArgs.Select(StripArgLabel));
            callExpr = $"Swift.unsafeBitCast({prefix}{swiftMethodName} as {variadicSig}, to: ({arraySig}).self)({positionalCallArgs})";
        }
        else
        {
            var swiftMethodName = NameProvider.ParserNameToSwift(methodDecl);
            // When the parent type has a same-name same-param sibling with a different
            // return type (e.g. AppShortcutsBuilder.buildExpression returning AppShortcut
            // vs [AppShortcut]), Swift's overload resolution at the call site is
            // ambiguous. Force selection of this specific overload via a
            // function-reference `as` cast pinned to this method's signature.
            if (HasReturnTypeOnlyOverloadSibling(methodDecl, parentTypeDecl))
            {
                // Strip argument labels — function values are called positionally.
                var castSig = BuildOverloadDisambiguationSignature(methodDecl);
                var prefix = string.IsNullOrEmpty(selfRef) ? "" : $"{selfRef}.";
                var positionalCallArgs = string.Join(", ", callArgs.Select(StripArgLabel));
                callExpr = $"({prefix}{swiftMethodName} as {castSig})({positionalCallArgs})";
            }
            else
            {
                // A generic-class instance method whose requirement forwards to the declaration is
                // called through that requirement; the erased receiver exposes nothing else.
                if (isGenericClassParent && !isStatic
                    && GetForwardingRequirementName(methodDecl, symbolName) is { } requirementName)
                    swiftMethodName = requirementName;
                callExpr = string.IsNullOrEmpty(selfRef)
                    ? $"{swiftMethodName}({callArgString})"
                    : $"{selfRef}.{swiftMethodName}({callArgString})";
            }
        }

        // LocalizedStringResource return: convert the resource to a String before it rides the
        // SBW_Utf8Slice String return path. String(localized:) resolves the resource against the
        // current locale (iOS 16+). Wrapping the fully-built call expression covers every branch
        // above, plus the throwing path (the `try` prefix is added downstream around this expr).
        if (isLsrReturn)
            callExpr = $"Swift.String(localized: {callExpr})";

        // For generic parent class types, emit protocol + conformance for type erasure
        string? protocolName = null;
        if (isGenericClassParent && !string.IsNullOrEmpty(moduleQualifiedSwiftName))
        {
            protocolName = GenericProtocolEmitter.GetProtocolName("P", symbolName);
            EmitGenericClassProtocolAndConformance(
                swiftWriter, methodDecl, env, symbolName, moduleQualifiedSwiftName);
        }

        WriteWrapperFunction(swiftWriter, symbolName, swiftFuncName, callExpr);

        // A slot a C# subclass can override also gets a copy for the bridge: the same function
        // calling the bridge's `super` requirement, which a C# override's base call reaches.
        if (silgenTarget == null && isClass && !isStatic && !throws && !methodDecl.HasVariadicParameter
            && !isGenericClassParent && !isLsrReturn && selfRef == "obj"
            && ClassOverrideBridge.TryGetSuperRoute(swiftWriter, env, ctx, symbolName) is { } superRoute)
        {
            ClassOverrideBridge.RecordTwin(ctx, methodDecl, symbolName, superRoute, twinWriter =>
                WriteWrapperFunction(twinWriter, superRoute.EntryPoint,
                    $"_sbw_method_{EmitterUtility.DeterministicHash8(superRoute.EntryPoint)}",
                    $"{superRoute.Callee(selfRef)}({callArgString})"));
        }

        EmitClosureReturnInvokeThunkIfNeeded(swiftWriter, env, ctx, symbolName, returnTypeSpec, needsResultPtr);

        void WriteWrapperFunction(SwiftWriter swiftWriter, string symbolName, string swiftFuncName, string callExpr)
        {
            // Emit the @_cdecl function
            swiftWriter.WriteLine();
            var wrapperTarget = string.IsNullOrEmpty(moduleQualifiedSwiftName)
                ? $"free function {methodDecl.Name}"
                : $"{moduleQualifiedSwiftName}.{methodDecl.Name}";
            swiftWriter.WriteLines($$"""
                // Method @_cdecl wrapper for {{wrapperTarget}}.
                // Routes method through C calling convention to avoid CallConvSwift crash on NativeAOT.
                """);

            // Add @MainActor when wrapping @MainActor-isolated members.
            // Swift 6 requires the caller to share the isolation context, even at
            // -strict-concurrency=minimal. @MainActor on @_cdecl is a compile-time
            // constraint only (no ABI change). The C# consumer manages thread affinity.
            bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(
                parentTypeDecl ?? (BaseDecl?)parentModuleDecl, methodDecl.IsMainActorIsolated, methodDecl.IsNonisolated);
            WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, symbolName, needsMainActor,
                WrapperEmitterHelpers.MergeAvailability(methodDecl.AvailabilityAnnotations, parentTypeDecl));

            swiftWriter.WriteLine($"public func {swiftFuncName}({swiftParamString}){returnClause} {{");
            swiftWriter.Indent++;

            // Emit parameter reconstruction lines
            foreach (var line in reconstructionLines)
            {
                swiftWriter.WriteLine(line);
            }

            // Emit closure adapter lines (reconstruct native Swift closures from Cdecl func ptrs)
            foreach (var line in closureAdapterLines)
            {
                swiftWriter.WriteLine(line);
            }

            // Emit inout write-back via defer. Must run after call completes (or throws)
            // but before function returns. defer ensures correct ordering even with early returns.
            if (writeBackLines.Count > 0)
            {
                if (writeBackLines.Count == 1)
                {
                    swiftWriter.WriteLine($"defer {{ {writeBackLines[0]} }}");
                }
                else
                {
                    swiftWriter.WriteLine("defer {");
                    swiftWriter.Indent++;
                    foreach (var writeBack in writeBackLines)
                    {
                        swiftWriter.WriteLine(writeBack);
                    }
                    swiftWriter.Indent--;
                    swiftWriter.WriteLine("}");
                }
            }

            // Reconstruct self for instance methods
            if (!isStatic)
            {
                if (isGenericClassParent && protocolName != null)
                {
                    // Generic parent class: use AnyObject + protocol cast for type erasure
                    SelfReconstructionEmitter.EmitProtocolCast(swiftWriter, protocolName, isMutable: false);
                }
                else
                {
                    EmitSelfReconstruction(swiftWriter, isClass, isMutating, moduleQualifiedSwiftName, isNonCopyableParent);
                }
            }

            // Emit the body based on method characteristics
            if (throws)
            {
                // When the silgen target handles the result buffer, the call is effectively void
                // from this wrapper's perspective — the silgen function writes to _resultBuf directly.
                EmitThrowingMethodBody(swiftWriter, callExpr, returnTypeSpec, returnMapping,
                    silgenHandlesResult ? false : needsResultPtr,
                    silgenHandlesResult ? true : isVoidReturn,
                    silgenHandlesResult ? false : isString,
                    env.TypeDatabase);
            }
            else if (silgenHandlesResult)
            {
                // The @_silgen_name function writes to _resultBuf directly — just call it.
                swiftWriter.WriteLine(callExpr);
            }
            else
            {
                EmitNonThrowingResultBody(swiftWriter, callExpr, returnTypeSpec, returnMapping,
                    needsResultPtr, isVoidReturn, isString, env.TypeDatabase);
            }

            // For mutating struct methods, write back the mutated value
            if (!isStatic && isMutating && !isClass)
            {
                // The struct was loaded from self_ pointer; mutations happened on obj.
                // Write back the mutated value.
                // (Handled inline by using through-pointer access for mutating methods)
            }

            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
        }
    }

    /// <summary>
    /// The @_cdecl wrapper's Arguments phase: each kept parameter's wrapper signature text, body
    /// reconstruction, closure adapter, inout write-back and call-site argument, decided once per
    /// parameter by <see cref="CdeclParamMapper"/> (and the closure adapter for a closure). Shared by
    /// the ordinary method wrapper and the protocol-extension wrapper, so a member inherited from a
    /// protocol extension crosses the boundary exactly as an ordinary method of the same shape does.
    /// Helper declarations a closure adapter needs are written to <paramref name="swiftWriter"/>.
    /// </summary>
    /// <param name="calleeTakesAFunction">True when the callee is a <c>_dbw_</c> default-parameter
    /// shim, which redeclares an autoclosure parameter as an explicit function.</param>
    /// <param name="debugPins">The caller-location parameters (<c>#file</c>, <c>#line</c>, …) the call
    /// spells out to stay on this member, as <see cref="SwiftOverloadCallPinning"/> planned them; every
    /// other one is left to Swift. Null leaves them all out, as the ordinary method wrapper does: its
    /// debug-parameter strip owns that choice.</param>
    internal static CdeclArgumentLowering LowerArguments(
        SwiftWriter swiftWriter,
        MethodEnvironment env,
        ModuleEmissionContext ctx,
        IReadOnlyList<ArgumentDecl> keptArgs,
        bool omitLabels,
        bool calleeTakesAFunction,
        SwiftCallPinPlan? debugPins = null)
    {
        var swiftParams = new List<string>();
        var reconstructionLines = new List<string>();
        var closureAdapterLines = new List<string>();
        var writeBackLines = new List<string>();
        var callArgs = new List<string>();

        var closureParamCount = keptArgs.Count(env.ClosureHandler.IsClosure);
        // Sibling bindings so each user param's reserved-collision escape also dodges its
        // siblings.
        var siblings = CdeclParamMapper.CollectSiblingBindingNames(keptArgs);
        for (int i = 0; i < keptArgs.Count; i++)
        {
            var arg = keptArgs[i];
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
            {
                if (debugPins?.PinFor(arg) is { } pin)
                    callArgs.Add(pin);
                continue;
            }
            // A Void (empty-tuple) parameter carries no bytes: it contributes no
            // @_cdecl ABI parameter and no reconstruction. But Swift still requires
            // the argument at the call site, so forward the unique Void value `()`
            // with its label — e.g. `buildPartialBlock(first: ())` — instead of
            // silently dropping it to `buildPartialBlock()`, which fails to compile.
            if (arg.SwiftTypeSpec.IsEmptyTuple)
            {
                var voidLabel = omitLabels ? "" : ClosureEmitter.GetSwiftArgLabelForCdecl(arg);
                callArgs.Add($"{voidLabel}()");
                continue;
            }

            // A C function pointer: one word with no context, declared with its own
            // @convention(c) type and handed to the member unchanged — no adapter.
            if (ClosureEmitter.IsConventionCPassThrough(arg, env.ClosureHandler, env.MethodDecl.MangledName, closureParamCount))
            {
                var rawName = !string.IsNullOrEmpty(arg.PrivateName) ? arg.PrivateName : arg.Name;
                var bindingName = CdeclParamMapper.BuildSwiftBindingName(
                    string.IsNullOrEmpty(rawName) || rawName == "_" ? $"arg{i}" : rawName, siblings);
                var (passParam, passArg) = ClosureEmitter.MapConventionCPassThrough(
                    arg, bindingName,
                    omitLabels ? "" : ClosureEmitter.GetSwiftArgLabelForCdecl(arg),
                    env.MethodDecl.ModuleDecl?.Name);
                swiftParams.Add(passParam);
                callArgs.Add(passArg);
                continue;
            }

            // Closure parameters: two @_cdecl params (funcPtr + context) + adapter code
            var closureTypeSpec = env.ClosureHandler.GetClosureTypeSpec(arg);
            if (closureTypeSpec != null &&
                env.ClosureHandler.IsSupportedClosure(closureTypeSpec) &&
                env.ClosureHandler.RequiresThunk(closureTypeSpec, env.EmissionSymbol, closureParamCount) &&
                !env.ClosureHandler.IsAsyncClosure(closureTypeSpec))
            {
                var csName = NameProvider.StripVerbatimPrefix(
                    NameProvider.GetCSharpParameterName(arg));
                swiftParams.Add($"_ {csName}FuncPtr: Swift.UnsafeMutableRawPointer?");
                swiftParams.Add($"_ {csName}Context: Swift.UnsafeMutableRawPointer?");

                bool isOptional = env.ClosureHandler.IsOptionalClosure(arg.SwiftTypeSpec);
                bool isEscaping = WrapperValidation.IsEffectivelyEscaping(
                    closureTypeSpec, arg.SwiftTypeSpec, env.ClosureHandler);
                if (isEscaping)
                    ClosureContextHelperEmitter.EmitIfNeeded(swiftWriter, ctx);
                closureAdapterLines.AddRange(
                    ClosureEmitter.GetSwiftClosureAdapterCode(
                        csName, closureTypeSpec, env.ClosureHandler, isOptional, isEscaping,
                        swiftWriter, ctx, env.MethodDecl.ModuleDecl?.Name ?? "SwiftBindings"));

                var adapterName = $"_adapted_{csName}";
                var argLabel = omitLabels ? "" : ClosureEmitter.GetSwiftArgLabelForCdecl(arg);
                // A _dbw_ default-param shim (silgenTarget != null) redeclares an
                // autoclosure parameter as an explicit `@escaping () -> T` and invokes it
                // in its own body, so it takes the closure itself.
                callArgs.Add($"{argLabel}{SwiftClosureArgument.Render(adapterName, closureTypeSpec, calleeTakesAFunction: calleeTakesAFunction)}");
                continue;
            }

            var label = !string.IsNullOrEmpty(arg.PrivateName) ? arg.PrivateName : arg.Name;
            if (label == "_")
                label = $"arg{i}";

            // Inout parameters: use UnsafeMutableRawPointer with write-back semantics.
            // The wrapper creates a var binding, passes &ref, and writes back after the call.
            if (arg.IsInOut)
            {
                var (cdeclParam, reconstruction, callArg, writeBack) =
                    CdeclParamMapper.MapInout(arg, label, env, omitLabels, reservedSiblings: siblings);
                swiftParams.Add(cdeclParam);
                reconstructionLines.Add(reconstruction);
                callArgs.Add(callArg);
                writeBackLines.Add(writeBack);
            }
            else
            {
                var (cdeclParam, reconstruction, callArg) = CdeclParamMapper.Map(arg, label, env, omitLabels, reservedSiblings: siblings);
                swiftParams.Add(cdeclParam);
                if (reconstruction != null)
                    reconstructionLines.Add(reconstruction);
                callArgs.Add(callArg);
            }
        }

        return new CdeclArgumentLowering(swiftParams, reconstructionLines, closureAdapterLines, writeBackLines, callArgs);
    }

    /// <summary>
    /// Emits the @_cdecl invoke thunk a closure RETURN needs, when the member's declared cdecl
    /// return leaves through the result pointer. C# receives the closure as a (funcPtr, context)
    /// pair and cannot call it through <c>delegate* unmanaged[Swift]</c>, so it calls this thunk
    /// instead; the C# side plans the P/Invoke against the thunk symbol from the member alone,
    /// without knowing which wrapper route carried it. Every route that can carry a closure
    /// return therefore has to emit it — a route that skips it leaves the planned P/Invoke
    /// pointing at a symbol no wrapper defines.
    /// Handles both a direct closure return and <c>Optional&lt;Closure&gt;</c>.
    /// </summary>
    internal static void EmitClosureReturnInvokeThunkIfNeeded(
        SwiftWriter swiftWriter,
        MethodEnvironment env,
        ModuleEmissionContext? ctx,
        string symbolName,
        TypeSpec returnTypeSpec,
        bool needsResultPtr)
    {
        ClosureTypeSpec? closureReturnSpec = returnTypeSpec as ClosureTypeSpec;
        if (closureReturnSpec == null && env.ClosureHandler != null && env.ClosureHandler.IsOptionalClosure(returnTypeSpec))
        {
            // Extract the inner ClosureTypeSpec from Optional<Closure>
            if (returnTypeSpec is NamedTypeSpec optNts && optNts.GenericParameters.Count == 1)
                closureReturnSpec = optNts.GenericParameters[0] as ClosureTypeSpec;
        }
        if (needsResultPtr && closureReturnSpec != null
            && env.ClosureHandler != null
            && ClosureEmitter.ShouldEmitReturnedClosureInvokeThunk(closureReturnSpec, env.ClosureHandler, ctx))
        {
            var thunkEntryPoint = ClosureEmitter.GetInvokeThunkEntryPoint(symbolName);
            var thunkFuncName = $"_sbw_inv_closure_{EmitterUtility.DeterministicHash8(thunkEntryPoint)}";
            // Use ctx, not env.EmissionContext — env.EmissionContext is set later by
            // MethodHandler and is null at this point in the emission pipeline.
            ClosureEmitter.EmitSwiftInvokeThunk(swiftWriter, closureReturnSpec, env.ClosureHandler,
                thunkEntryPoint, thunkFuncName, ctx);
        }
    }

    /// <summary>
    /// Returns true when <see cref="EmitGenericStaticDispatchMethod"/> would refuse to
    /// emit a Swift @_cdecl wrapper because the method is an extension method on a
    /// generic parent and another non-accessor method on that parent shares the same
    /// dispatch identity (base name + per-slot (label, type, inout) tuple) — the
    /// unconstrained conformance extension can't disambiguate between such overloads
    /// when they differ only by where-clause constraints (Swift sees them as ambiguous
    /// from the unconstrained extension's vantage point).
    ///
    /// Overloads that differ in argument label, parameter type, or inout-ness (e.g.
    /// <c>index(before:)</c> vs <c>index(after:)</c>; <c>lookup(by:Int)</c> vs
    /// <c>lookup(by:String)</c>; <c>foo(_:Int)</c> vs <c>foo(_:inout Int)</c>)
    /// resolve unambiguously at the wrapper call site, so they must NOT trigger this
    /// skip.
    ///
    /// Mirrors the gate that EmitGenericStaticDispatchMethod itself used to apply
    /// internally; hoisted out so the wrapper-symbol contract can detect the skip
    /// before <see cref="ModuleEmissionContext.TryAddMethodWrapperSymbol"/> records the
    /// symbol as registered.
    /// </summary>
    internal static bool WouldGenericStaticDispatchSkipForExtensionCollision(
        MethodEnvironment env, TypeDecl parentTypeDecl, out string swiftMethodName)
    {
        swiftMethodName = NameProvider.ParserNameToSwift(env.MethodDecl);
        var methodDecl = env.MethodDecl;
        bool isStatic = methodDecl.MethodType == MethodType.Static;
        if (!WrapperValidation.NeedsGenericDispatch(env, MemberKind.Method)) return false;
        if (!methodDecl.IsExtensionMethod) return false;

        // A static is called as `Self.name(…)`, which only static siblings can make ambiguous; an
        // instance member with the same selector is not a candidate at that call.
        var baseName = methodDecl.Name;
        var thisSelector = BuildSwiftSelectorSignature(methodDecl);
        return parentTypeDecl.Methods.Any(m =>
            m != methodDecl
            && m.Name == baseName
            && !m.IsAccessor
            && (!isStatic || m.MethodType == MethodType.Static)
            && BuildSwiftSelectorSignature(m) == thisSelector);
    }

    /// <summary>
    /// Returns true when the method's generic parameters carry conformance constraints
    /// on the PARENT's generic parameters that the parent type itself does not declare
    /// (a constrained extension like <c>extension Mapper where N : ImmutableMappable</c>,
    /// <c>extension Mapper where N.Element : ImmutableMappable</c>, or the same-type
    /// shape <c>extension Mapper where N == Foo</c>).
    /// <para>
    /// The generated wrapper's conformance extension is emitted unconditionally (no
    /// where-clause), so any extra constraint on a parent-declared generic parameter
    /// becomes invisible at the call site. This affects BOTH dispatch paths:
    /// (1) the generic-static-dispatch (GSM) path, where the constrained method
    /// becomes invisible and Swift's overload resolution silently bridges to a sibling;
    /// (2) the instance-class-dispatch path (<c>EmitGenericClassProtocolAndConformance</c>
    /// → <c>extension Box: _SBW_P_&lt;hash&gt; {}</c>), where swiftc rejects the
    /// unconditional conformance because the protocol requirement is only available
    /// under the extension's where-clause.
    /// </para>
    /// <para>
    /// Method-local generic parameters (depth &gt; 0, i.e. introduced by the method
    /// signature itself rather than inherited from the parent) are filtered out: their
    /// constraints are scoped to the method and don't require propagation onto the
    /// conformance extension. Statics are covered too: they ride the same GSM conformance
    /// extension (called as <c>Self.member(…)</c>), so a constrained-extension static is just
    /// as invisible to it.
    /// </para>
    /// </summary>
    internal static bool WouldGenericStaticDispatchSkipForNarrowerConstraint(
        MethodEnvironment env, TypeDecl parentTypeDecl, out string swiftMethodName)
    {
        swiftMethodName = NameProvider.ParserNameToSwift(env.MethodDecl);
        var methodDecl = env.MethodDecl;
        return WrapperValidation.GenericParamsNarrowParentConstraints(
            methodDecl.GenericParameters, parentTypeDecl);
    }

    /// <summary>
    /// Builds the dispatch-identity signature for a method: base name plus the tuple of
    /// (external argument label, parameter type, inout-ness) per slot. Two methods with
    /// the same signature are indistinguishable to Swift's overload resolution from
    /// inside the unconstrained conformance extension — that is the genuine ambiguity
    /// the wrapper-extension skip protects against. Methods that differ in arg labels,
    /// parameter types, or inout convention resolve unambiguously (Swift selects by
    /// label first, then by argument type and convention at the call site), so they
    /// must not be collapsed.
    /// </summary>
    private static string BuildSwiftSelectorSignature(MethodDecl methodDecl)
    {
        var slots = methodDecl.CSSignature
            .Skip(1) // First entry is the return type
            .Select(arg =>
            {
                var n = arg.Name;
                var label = (string.IsNullOrEmpty(n) || n == "_" || SwiftBuilder.IsAutoGeneratedArgName(n))
                    ? "_"
                    : n;
                // ArgumentDecl.IsInOut is set by the parser independently of
                // SwiftTypeSpec.IsInOut, so include it explicitly to keep
                // `foo(_ x: Int)` and `foo(_ x: inout Int)` distinct.
                var inoutMarker = arg.IsInOut ? "inout " : string.Empty;
                return $"{label}:{inoutMarker}{arg.SwiftTypeSpec.ToString(useFullNames: true)}";
            });
        return $"{methodDecl.Name}({string.Join(",", slots)})";
    }

    /// <summary>
    /// Emits a @_cdecl method wrapper for generic types where T appears in the method
    /// parameters or return type. Uses protocol-based type erasure with a static dispatch method:
    /// 1. Defines a protocol with a static method (UnsafeRawPointer for T positions)
    /// 2. Extends the generic type to unconditionally conform
    /// 3. The @_cdecl wrapper receives metadata, casts to protocol type, calls static method
    /// </summary>
    private static void EmitGenericStaticDispatchMethod(
        SwiftWriter swiftWriter,
        MethodEnvironment env,
        ModuleEmissionContext? ctx,
        string symbolName,
        TypeDecl parentTypeDecl,
        string moduleQualifiedSwiftName,
        bool isClass,
        bool isStatic,
        bool isMutating,
        bool throws,
        TypeSpec returnTypeSpec,
        bool isVoidReturn,
        bool isString,
        bool needsResultPtr,
        CdeclReturnMapping returnMapping)
    {
        // Normalized once so every dedup registry consulted below is the same one. Coalescing at
        // each use site would mint an independent fallback per use, and two of those disagree
        // about what has already been emitted.
        ctx ??= ModuleEmissionContext.CreateImplicitFallback();
        var methodDecl = env.MethodDecl;
        var keptArgs = methodDecl.CSSignature.Skip(1).ToList();
        var genericParamNames = parentTypeDecl.GenericParameters
            .Select(p => p.TypeName)
            .ToHashSet();
        var abiToSugaredName = WrapperValidation.GetAbiToSugaredNameMap(parentTypeDecl);

        // A ~Copyable receiver cannot be bound to a local (that copies it): the call goes through
        // the pointer, a `consuming` member moves the value out of the buffer, and a mutation lands
        // in place so there is nothing to write back.
        //
        // A static has no receiver at all: the dispatch shim runs on the metatype the @_cdecl
        // rebuilt, so the member is called as `Self.member(…)` and Swift supplies whatever the
        // static ABI wants (nothing for a struct or enum, the thick metatype for a class).
        bool nonCopyableSelf = !isStatic && !isClass && WrapperValidation.IsNonCopyableStructParent(parentTypeDecl);
        bool consumesSelf = nonCopyableSelf && methodDecl.IsConsuming;
        bool mutableSelfPtr = !isStatic && (isMutating || consumesSelf);
        bool writesSelfBack = !isStatic && isMutating && !isClass && !nonCopyableSelf;
        string selfRef = isStatic ? "Self"
            : isClass || !nonCopyableSelf ? "obj"
            : consumesSelf ? "selfPtr.assumingMemoryBound(to: Self.self).move()"
            : "selfPtr.assumingMemoryBound(to: Self.self).pointee";

        var methodHash = EmitterUtility.DeterministicHash8(symbolName);
        var protocolName = $"_SBW_GSM_{methodHash}";
        var dispatchMethodName = $"_sbw_dispatch_{methodHash}";
        var swiftMethodName = NameProvider.ParserNameToSwift(methodDecl);

        // Extension-method/overload-collision skip is detected in EmitSwiftMethodWrapper
        // before symbol registration (see WouldGenericStaticDispatchSkipForExtensionCollision).
        // Reaching this point means the wrapper is safe to emit.

        // For string returns in generic static dispatch, we need Utf8Slice infrastructure
        if (isString)
        {
            var moduleName = parentTypeDecl.SwiftTypeName.Module;
            Utf8SliceEmitter.EmitIfNeeded(swiftWriter, ctx);
            Utf8SliceEmitter.EmitFreeIfNeeded(swiftWriter, moduleName, ctx);
        }

        // Determine if return type references T. A class carrier that mentions T (the parent bound
        // to its own parameter, `Box<T>`) is still one retained object pointer on the wire, and
        // the managed side derives its P/Invoke shape from the same classification — it reads a
        // returned pointer, never a result buffer. Forcing the buffer here would shift every
        // managed argument one slot left. The property getter path applies the same exception.
        bool returnReferencesT = WrapperValidation.TypeSpecReferencesGenericParam(returnTypeSpec, genericParamNames)
            && returnMapping.Kind is not (CdeclReturnKind.ClassPointer
                or CdeclReturnKind.OptionalClassPointer
                or CdeclReturnKind.OptionalErrorPointer);

        // Build protocol method and @_cdecl signatures
        var protocolParams = new List<string>();
        var extensionBodyLines = new List<string>();
        var methodCallArgs = new List<string>();
        var cdeclParams = new List<string>();
        var cdeclCallArgs = new List<string>();

        // Result ptr for indirect results (including T returns)
        bool cdeclNeedsResultPtr = needsResultPtr || (returnReferencesT && !isVoidReturn);

        // Sibling bindings so a reserved-name escape also dodges a sibling user param.
        var siblings = CdeclParamMapper.CollectSiblingBindingNames(keptArgs);
        int argIndex = 0;

        // PWT parameters for constrained generic types. Computed up front because the
        // metadata accessor helper and the metatype dispatch below reuse the count.
        int methodPwtCount = MetatypeHelperEmitter.GetResolvablePwtParameterCount(parentTypeDecl, env.TypeDatabase);

        // Assemble the @_cdecl ABI parameter list from the shared parameter-order contract —
        // the same phase sequence the normal method path drives — so the ordering has a
        // single source. Self is present for an instance member and absent for a static, and the
        // error-out follows the contract's throws decision. Protocol params and cdeclCallArgs use labeled
        // arguments (order-independent) and are appended alongside their @_cdecl counterparts;
        // the Metadata phase contributes only to the @_cdecl signature, since generic metadata
        // and PWTs are resolved through the metatype accessor, not passed to the protocol method.
        var cdeclOrder = CdeclSignatureContract.DetermineParameterOrder(
            env, overrideNeedsResultPtr: cdeclNeedsResultPtr, overrideNeedsSelf: !isStatic);
        foreach (var phase in cdeclOrder.Phases)
        {
            switch (phase)
            {
                case CdeclPhase.ResultPtr:
                    cdeclParams.Add("_ resultPtr: Swift.UnsafeMutableRawPointer");
                    protocolParams.Add("resultPtr: Swift.UnsafeMutableRawPointer");
                    cdeclCallArgs.Add("resultPtr: resultPtr");
                    break;

                case CdeclPhase.Arguments:
                    for (int i = 0; i < keptArgs.Count; i++)
                    {
                        var arg = keptArgs[i];
                        if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                            continue;
                        // Void (empty-tuple) param: no ABI parameter, no protocol param, no
                        // reconstruction — but the underlying generic method call still needs the
                        // labeled `()` argument so the call type-checks (mirrors the non-generic path).
                        if (arg.SwiftTypeSpec.IsEmptyTuple)
                        {
                            // Provenance-aware call label (canonical builder) — preserves labels that
                            // genuinely begin with '_' (e.g. _self) and backtick-escapes keywords.
                            var voidMethodArgLabel = CdeclParamMapper.BuildSwiftCallArgLabel(arg);
                            methodCallArgs.Add($"{voidMethodArgLabel}()");
                            continue;
                        }

                        var label = !string.IsNullOrEmpty(arg.PrivateName) ? arg.PrivateName : arg.Name;
                        if (label == "_") label = $"arg{argIndex}";
                        // Keyword rename + sanitize + reserved/sibling escape (canonical helper). The
                        // external label is argLabel below, so this rename is source-local and safe.
                        label = CdeclParamMapper.BuildSwiftBindingName(label, siblings);

                        // Bare external label for the wrapper's own signature ("_" for unlabeled). The
                        // shared recovery keeps a label that genuinely begins with '_' (e.g. _self) intact.
                        var argLabel = arg.Name switch
                        {
                            var n when SwiftBuilder.IsAutoGeneratedArgName(n) => "_",
                            "_" => "_",
                            var n when string.IsNullOrEmpty(n) => "_",
                            _ => NameProvider.RecoverSwiftArgumentLabel(arg)
                        };

                        // When argLabel == label, Swift syntax is just "label:" (no redundant duplicate)
                        var paramPrefix = (argLabel == label) ? label : $"{argLabel} {label}";
                        var protocolArgLabel = argLabel == "_" ? "" : argLabel + ": ";
                        // Provenance-aware call label (canonical builder) for the underlying generic-method call.
                        var methodArgLabel = CdeclParamMapper.BuildSwiftCallArgLabel(arg);

                        if (WrapperValidation.TypeSpecReferencesGenericParam(arg.SwiftTypeSpec, genericParamNames))
                        {
                            protocolParams.Add($"{paramPrefix}: Swift.UnsafeRawPointer");
                            cdeclParams.Add($"_ {label}: Swift.UnsafeRawPointer");
                            cdeclCallArgs.Add($"{protocolArgLabel}{label}");

                            var swiftType = WrapperValidation.RenderSwiftTypeSpecWithSugaredNames(arg.SwiftTypeSpec, abiToSugaredName);
                            var reconstruction = GenericDispatchEmitter.RenderStaticDispatchParamReconstruction(
                                arg.SwiftTypeSpec, label, swiftType, env.TypeDatabase);
                            extensionBodyLines.Add($"let {label}Val = {reconstruction}");
                            methodCallArgs.Add($"{methodArgLabel}{label}Val");
                        }
                        else if (arg.IsInOut)
                        {
                            // Concrete-typed inout on a generic parent: thread the raw pointer through
                            // the protocol boundary, then load/call/write-back inside the extension.
                            // T-referencing inout is rejected earlier in ShouldEmitWrapper, so we know
                            // the type is concrete and can bind a typed pointee.
                            //
                            // Writeback is emitted as `defer` so it runs on ALL scope exits — throws,
                            // early returns (e.g. the empty-string return branch for String returns),
                            // and normal completion. Late-appending the writeback would skip it on
                            // the throwing path (the `try obj.method()` unwinds past it) and on
                            // string early-returns (the `return` in the empty-utf8 branch is not the
                            // last line of the body).
                            var swiftType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(arg.SwiftTypeSpec);
                            protocolParams.Add($"{paramPrefix}: Swift.UnsafeMutableRawPointer");
                            cdeclParams.Add($"_ {label}: Swift.UnsafeMutableRawPointer");
                            cdeclCallArgs.Add($"{protocolArgLabel}{label}");

                            extensionBodyLines.Add($"var {label}Val = {label}.assumingMemoryBound(to: {swiftType}.self).pointee");
                            extensionBodyLines.Add($"defer {{ {label}.assumingMemoryBound(to: {swiftType}.self).pointee = {label}Val }}");
                            methodCallArgs.Add($"{methodArgLabel}&{label}Val");
                        }
                        else
                        {
                            // label is already sibling-escaped above; passing siblings keeps Map's internal
                            // re-escape sibling-aware (idempotent here).
                            var (cdeclParam, reconstruction, callExpr) = CdeclParamMapper.Map(arg, label, env, false, reservedSiblings: siblings);
                            var swiftType = ExistentialBypassEmitter.RenderSwiftTypeSpec(arg.SwiftTypeSpec);
                            protocolParams.Add($"{paramPrefix}: {swiftType}");
                            cdeclParams.Add(cdeclParam);

                            // Use CdeclParamMapper's actual call expression — the local-variable suffix
                            // varies (Val vs Opt for Optional<BlittablePrimitive>), and hardcoding "Val"
                            // here drifts when the mapper uses a different name.
                            if (reconstruction != null)
                                cdeclCallArgs.Add(callExpr);
                            else
                                cdeclCallArgs.Add($"{protocolArgLabel}{label}");

                            methodCallArgs.Add($"{methodArgLabel}{label}");
                        }
                        argIndex++;
                    }
                    break;

                case CdeclPhase.Metadata:
                    for (int mi = 0; mi < parentTypeDecl.GenericParameters.Count; mi++)
                        cdeclParams.Add($"_ _metadata{mi}: Swift.UnsafeRawPointer");
                    // The metadata accessor requires a PWT pointer per resolvable protocol
                    // conformance — must match what the C# P/Invoke side passes.
                    for (int pi = 0; pi < methodPwtCount; pi++)
                        cdeclParams.Add($"_ _pwt{pi}: Swift.UnsafeRawPointer");
                    break;

                case CdeclPhase.Self:
                    if (isClass)
                        cdeclParams.Add("_ self_: Swift.UnsafeMutableRawPointer");
                    else if (mutableSelfPtr)
                        cdeclParams.Add("_ self_: Swift.UnsafeMutableRawPointer");
                    else
                        cdeclParams.Add("_ self_: Swift.UnsafeRawPointer");
                    protocolParams.Add(mutableSelfPtr ? "selfPtr: Swift.UnsafeMutableRawPointer" : "selfPtr: Swift.UnsafeRawPointer");
                    cdeclCallArgs.Add("selfPtr: self_");
                    break;

                case CdeclPhase.ErrorOut:
                    cdeclParams.Add("_ errorOut: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>");
                    protocolParams.Add("errorOut: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>");
                    cdeclCallArgs.Add("errorOut: errorOut");
                    break;
            }
        }

        // Build protocol method declaration
        string protocolReturnType;
        if (isVoidReturn || cdeclNeedsResultPtr)
            protocolReturnType = "";
        else
            protocolReturnType = $" -> {returnMapping.CdeclReturnType}";

        var throwsClause = throws ? " throws" : "";

        // A main-actor-isolated member can only be called from a matching isolation context.
        // The @_cdecl entry point below carries @MainActor, but the call itself happens in the
        // type-erasure dispatch shim — so the requirement and its witness need the annotation
        // too, or the shim is nonisolated and the call is rejected.
        bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(
            parentTypeDecl, methodDecl.IsMainActorIsolated, methodDecl.IsNonisolated);
        var mainActorPrefix = needsMainActor ? "@MainActor " : "";

        var protocolMethodSig = $"{mainActorPrefix}static func {dispatchMethodName}({string.Join(", ", protocolParams)}){throwsClause}{protocolReturnType}";

        // Build extension body
        var methodCallArgString = string.Join(", ", methodCallArgs);

        // Reconstruct self inside the extension body
        if (isStatic)
        {
            // No receiver: selfRef is `Self`.
        }
        else if (isClass)
        {
            extensionBodyLines.Insert(0, "let obj = Swift.Unmanaged<Swift.AnyObject>.fromOpaque(selfPtr).takeUnretainedValue() as! Self");
        }
        else if (nonCopyableSelf)
        {
            // No binding: selfRef names the value in the buffer itself.
        }
        else if (isMutating)
        {
            extensionBodyLines.Insert(0, $"var obj = selfPtr.assumingMemoryBound(to: Self.self).pointee");
        }
        else
        {
            extensionBodyLines.Insert(0, $"let obj = selfPtr.assumingMemoryBound(to: Self.self).pointee");
        }

        // Build the call and result handling
        string tryPrefix = throws ? "try " : "";
        if (isVoidReturn)
        {
            extensionBodyLines.Add($"{tryPrefix}{selfRef}.{swiftMethodName}({methodCallArgString})");
        }
        else if (isString)
        {
            // String returns: write SBW_Utf8Slice to resultPtr
            extensionBodyLines.Add($"let result: Swift.String = {tryPrefix}{selfRef}.{swiftMethodName}({methodCallArgString})");
            // For mutating methods, write back BEFORE any early return (empty string branch)
            if (writesSelfBack)
            {
                extensionBodyLines.Add("selfPtr.assumingMemoryBound(to: Self.self).pointee = obj");
            }
            extensionBodyLines.Add("let utf8 = Swift.Array(result.utf8)");
            extensionBodyLines.Add("if utf8.isEmpty {");
            extensionBodyLines.Add("    resultPtr.storeBytes(of: SBW_Utf8Slice(ptr: &_sbw_emptyBuffer, len: 0), as: SBW_Utf8Slice.self)");
            extensionBodyLines.Add("    return");
            extensionBodyLines.Add("}");
            extensionBodyLines.Add("let ptr = Swift.UnsafeMutablePointer<Swift.UInt8>.allocate(capacity: utf8.count)");
            extensionBodyLines.Add("ptr.initialize(from: utf8, count: utf8.count)");
            extensionBodyLines.Add("resultPtr.storeBytes(of: SBW_Utf8Slice(ptr: ptr, len: utf8.count), as: SBW_Utf8Slice.self)");
        }
        else if (returnReferencesT)
        {
            // T return: write to resultPtr using the concrete type from the extension
            // Use sugared names (T, Element) instead of ABI names (τ_0_0)
            var returnSwiftType = WrapperValidation.RenderSwiftTypeSpecWithSugaredNames(returnTypeSpec, abiToSugaredName);
            // Explicit type annotation forces Swift to resolve the correct overload
            // when multiple methods share the same base name but differ in return type
            // (e.g., map(JSONObject:) -> N throws vs map(JSONObject:) -> N?)
            extensionBodyLines.Add($"let result: {returnSwiftType} = {tryPrefix}{selfRef}.{swiftMethodName}({methodCallArgString})");
            extensionBodyLines.Add($"resultPtr.initializeMemory(as: {returnSwiftType}.self, repeating: result, count: 1)");
        }
        else if (cdeclNeedsResultPtr)
        {
            // Share the metatype renderer the other indirect-result sites use. This site used to
            // carry its own `.self` append that parenthesized only an `any` composition, so a
            // closure return reached initializeMemory still wearing the `@escaping` its parameter-
            // position rendering adds — an attribute that is not legal in metatype position, which
            // fails the wrapper's Swift compile and withdraws the member.
            extensionBodyLines.Add($"let result = {tryPrefix}{selfRef}.{swiftMethodName}({methodCallArgString})");
            extensionBodyLines.Add(RenderIndirectResultStore(returnTypeSpec, "result"));
        }
        else
        {
            // Direct return — must apply the same conversions as EmitDirectGetterReturn:
            // Bool → Int8 (ternary), SimpleEnum → rawValue/tag, ClassPointer → Unmanaged
            var callExpr = $"{tryPrefix}{selfRef}.{swiftMethodName}({methodCallArgString})";
            extensionBodyLines.AddRange(CdeclReturnRenderer.LinesBindingResult(
                callExpr, returnTypeSpec, env.TypeDatabase, returnMapping));
        }

        // Inout writebacks for concrete-typed inout params on generic parents are emitted
        // inline as `defer` statements in the param loop above, which runs on ALL scope
        // exits (throws, early-return in string branch, normal completion).

        // For mutating struct methods, write back BEFORE any return statement.
        // Skip if already handled in the string branch (which inserts write-back before early return).
        if (writesSelfBack && !isString)
        {
            // Insert the write-back before the last line (which contains `return`)
            // to ensure mutating state changes are persisted
            var lastIdx = extensionBodyLines.Count - 1;
            if (lastIdx >= 0 && extensionBodyLines[lastIdx].TrimStart().StartsWith("return"))
            {
                extensionBodyLines.Insert(lastIdx, "selfPtr.assumingMemoryBound(to: Self.self).pointee = obj");
            }
            else
            {
                extensionBodyLines.Add("selfPtr.assumingMemoryBound(to: Self.self).pointee = obj");
            }
        }

        // The dispatch protocol + conformance extension carry no @_cdecl symbol; the anchor pins
        // both symbol-less blocks to the method that owns them so a wrapper-compile failure inside
        // either attributes to it rather than the coarse module scope, and the post-processor strips
        // the anchor with the block it names.
        var originAnchor = OriginAnchorEmitter.LineForWrapper(methodDecl);

        // Emit protocol
        swiftWriter.WriteLine();
        swiftWriter.WriteLines($$"""
            {{originAnchor}}
            private protocol {{protocolName}}{{WrapperEmitterHelpers.DispatchProtocolCopyability(parentTypeDecl)}} {
                {{protocolMethodSig}}
            }
            """);

        // Emit extension
        var extensionBody = string.Join("\n        ", extensionBodyLines);
        // Conformance extensions need the same `@available` floor as the wrapped API:
        // Swift checks the extension declaration against the deployment target, not the
        // @_cdecl below it. Without this the wrapper compile fails with
        // "X is only available in iOS Y or newer".
        var extensionAvailability = WrapperEmitterHelpers.MergeAvailability(
            methodDecl.AvailabilityAnnotations, parentTypeDecl);
        var extensionAvailPrefix = WrapperEmitterHelpers.BuildAvailabilityHeredocPrefix(
            extensionAvailability, "");
        swiftWriter.WriteLines($$"""
            {{originAnchor}}
            {{extensionAvailPrefix}}extension {{moduleQualifiedSwiftName}}: {{protocolName}} {
                {{mainActorPrefix}}static func {{dispatchMethodName}}({{string.Join(", ", protocolParams)}}){{throwsClause}}{{protocolReturnType}} {
                    {{extensionBody}}
                }
            }
            """);

        // Emit metadata accessor helper at module scope (before @_cdecl).
        // Use resolvable PWT count — constrained generic types need PWT for their metadata accessor.
        var methodHelperName = MetatypeHelperEmitter.EmitMetadataAccessorHelperIfNeeded(swiftWriter, parentTypeDecl, ctx!, pwtCount: methodPwtCount);

        // Emit @_cdecl wrapper
        var cdeclParamString = string.Join(", ", cdeclParams);
        var swiftFuncName = $"_sbw_method_{EmitterUtility.DeterministicHash8(symbolName)}";

        string cdeclReturnClause;
        if (isVoidReturn || cdeclNeedsResultPtr)
            cdeclReturnClause = "";
        else
            cdeclReturnClause = $" -> {returnMapping.CdeclReturnType}";

        swiftWriter.WriteLine();
        swiftWriter.WriteLines($$"""
            // Method @_cdecl wrapper for {{moduleQualifiedSwiftName}}.{{methodDecl.Name}} (generic static dispatch).
            // Routes through protocol-based type erasure to avoid CallConvSwift crash.
            """);

        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, symbolName, needsMainActor,
            WrapperEmitterHelpers.MergeAvailability(methodDecl.AvailabilityAnnotations, parentTypeDecl));

        swiftWriter.WriteLine($"public func {swiftFuncName}({cdeclParamString}){cdeclReturnClause} {{");
        swiftWriter.Indent++;

        // Emit parameter reconstruction for concrete params
        for (int i = 0; i < keptArgs.Count; i++)
        {
            var arg = keptArgs[i];
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg)) continue;
            if (arg.SwiftTypeSpec.IsEmptyTuple) continue;
            if (WrapperValidation.TypeSpecReferencesGenericParam(arg.SwiftTypeSpec, genericParamNames)) continue;

            var label = !string.IsNullOrEmpty(arg.PrivateName) ? arg.PrivateName : arg.Name;
            if (label == "_") label = $"arg{i}";
            if (NameProvider.IsSwiftKeyword(label)) label = $"{label}Param";
            label = SwiftBuilder.SanitizeIdentifier(label);

            // Reuse the param-declaration loop's siblings so this body reconstruction's binding
            // names match the @_cdecl param names exactly (see the ctor-path note at the analogous site).
            var (_, reconstruction, _) = CdeclParamMapper.Map(arg, label, env, false, reservedSiblings: siblings);
            if (reconstruction != null)
                swiftWriter.WriteLine(reconstruction);
        }

        // Metatype dispatch — convert T.self → ParentType<T>.self via metadata accessor
        var methodMetaArgsList = Enumerable.Range(0, parentTypeDecl.GenericParameters.Count).Select(i => $"_metadata{i}");
        var methodPwtArgsList = Enumerable.Range(0, methodPwtCount).Select(i => $"_pwt{i}");
        var methodMetaArgs = string.Join(", ", methodMetaArgsList.Concat(methodPwtArgsList));
        swiftWriter.WriteLine($"let parentMeta = {methodHelperName}({methodMetaArgs})");
        swiftWriter.WriteLine($"let metatype = Swift.unsafeBitCast(parentMeta, to: Any.Type.self) as! any {protocolName}.Type");

        // Call the protocol static method
        var cdeclCallArgString = string.Join(", ", cdeclCallArgs);

        if (throws)
        {
            ThrowingWrapperErrorContractEmitter.EmitInitialization(swiftWriter);
            swiftWriter.WriteLine("do {");
            swiftWriter.Indent++;
            if (isVoidReturn || cdeclNeedsResultPtr)
                swiftWriter.WriteLine($"try metatype.{dispatchMethodName}({cdeclCallArgString})");
            else
                swiftWriter.WriteLine($"return try metatype.{dispatchMethodName}({cdeclCallArgString})");
            swiftWriter.Indent--;
            swiftWriter.WriteLines("""
                } catch {
                    errorOut.pointee = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()
                """);
            if (!isVoidReturn && !cdeclNeedsResultPtr)
            {
                // The sentinel has to be a value of the DECLARED cdecl return type, which is
                // returnMapping.CdeclReturnType above — a pointer for a class return, nil for an
                // optional one. An integer literal only happens to fit the scalar kinds; on the
                // pointer kinds swiftc rejects the whole wrapper, and a rejected wrapper is
                // withdrawn rather than failing loudly.
                CdeclReturnRenderer.WriteErrorSentinel(swiftWriter, returnMapping);
            }
            swiftWriter.WriteLine("}");
        }
        else if (isVoidReturn || cdeclNeedsResultPtr)
        {
            swiftWriter.WriteLine($"metatype.{dispatchMethodName}({cdeclCallArgString})");
        }
        else
        {
            swiftWriter.WriteLine($"return metatype.{dispatchMethodName}({cdeclCallArgString})");
        }

        swiftWriter.Indent--;
        swiftWriter.WriteLine("}");

        EmitClosureReturnInvokeThunkIfNeeded(
            swiftWriter, env, ctx, symbolName, returnTypeSpec, cdeclNeedsResultPtr);
    }

    /// <summary>
    /// Emits self reconstruction for instance methods.
    /// Delegates to <see cref="SelfReconstructionEmitter.Emit"/>.
    /// </summary>
    internal static void EmitSelfReconstruction(SwiftWriter swiftWriter, bool isClass, bool isMutating, string moduleQualifiedSwiftName, bool isNonCopyable = false)
    {
        SelfReconstructionEmitter.Emit(swiftWriter, isClass, isMutating, moduleQualifiedSwiftName, isNonCopyable);
    }

    /// <summary>
    /// How a @_cdecl method wrapper returns its member's result: the declared result, whether it
    /// is Void, whether it rides the <c>SBW_Utf8Slice</c> String return (a String, or a
    /// <c>LocalizedStringResource</c> resolved to one), the <see cref="CdeclReturnMapping"/>, and
    /// whether the result travels through the leading <c>resultPtr</c> buffer.
    /// </summary>
    internal static (TypeSpec ReturnTypeSpec, bool IsVoid, bool IsString, bool IsLocalizedStringResource,
        CdeclReturnMapping Mapping, bool NeedsResultPtr) ClassifyCdeclReturn(MethodEnvironment env)
    {
        var returnTypeSpec = env.MethodDecl.CSSignature.First().SwiftTypeSpec;
        bool isVoidReturn = returnTypeSpec.IsEmptyTuple;
        // LocalizedStringResource projects to a C# string and rides the SBW_Utf8Slice String return
        // path; broaden locally rather than touching WitnessDispatchEmitter.IsStringType so the
        // resilient type stays out of witness/protocol dispatch (where it remains gate-dropped).
        bool isLsrReturn = !isVoidReturn && MarshallingHelpers.IsLocalizedStringResource(returnTypeSpec);
        bool isString = !isVoidReturn &&
            (WitnessDispatchEmitter.IsStringType(returnTypeSpec) || isLsrReturn);

        var (returnMapping, needsResultPtr) = isVoidReturn
            ? (new CdeclReturnMapping("Swift.Void", CdeclReturnKind.Direct), false)
            : CdeclReturnMapping.Classify(returnTypeSpec, env.TypeDatabase);

        // String returns always need result ptr (SBW_Utf8Slice)
        if (isString)
            needsResultPtr = true;

        return (returnTypeSpec, isVoidReturn, isString, isLsrReturn, returnMapping, needsResultPtr);
    }

    /// <summary>
    /// The tail of a non-throwing @_cdecl wrapper: makes the call and hands its result back the
    /// way <see cref="CdeclReturnMapping"/> decided — nothing for Void, an <c>SBW_Utf8Slice</c> for a
    /// String, the leading <c>resultPtr</c> buffer for an indirect result, and the return register
    /// otherwise. Shared by the ordinary method wrapper and the protocol-extension wrapper.
    /// </summary>
    internal static void EmitNonThrowingResultBody(
        SwiftWriter swiftWriter,
        string callExpr,
        TypeSpec returnTypeSpec,
        CdeclReturnMapping returnMapping,
        bool needsResultPtr,
        bool isVoidReturn,
        bool isString,
        ITypeDatabase typeDatabase)
    {
        if (isVoidReturn)
        {
            swiftWriter.WriteLine(callExpr);
        }
        else if (isString)
        {
            EmitStringReturnBody(swiftWriter, callExpr);
        }
        else if (needsResultPtr)
        {
            // Non-frozen struct, complex enum, Optional<value-type>: write to result buffer
            var swiftType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(returnTypeSpec);

            // Noncopyable return types: initializeMemory(as:repeating:count:) requires Copyable.
            // Use assumingMemoryBound(to:).initialize(to:) which takes consuming T instead.
            bool isNonCopyableReturn = returnTypeSpec is NamedTypeSpec returnNamed &&
                typeDatabase.TryGetTypeRecord(returnNamed, out var returnRecord) &&
                returnRecord.Flags.HasFlag(TypeRecordFlags.NonCopyable);

            if (isNonCopyableReturn)
            {
                swiftWriter.WriteLine($"let result = {callExpr}");
                swiftWriter.WriteLine($"resultPtr.assumingMemoryBound(to: {swiftType}.self).initialize(to: result)");
            }
            else
            {
                swiftWriter.WriteLine($"let result = {callExpr}");
                swiftWriter.WriteLine(RenderIndirectResultStore(returnTypeSpec, "result"));
            }
        }
        else
        {
            EmitDirectReturn(swiftWriter, callExpr, returnTypeSpec, typeDatabase, returnMapping);
        }
    }

    /// <summary>
    /// Emits the body of a throwing method wrapper.
    /// </summary>
    internal static void EmitThrowingMethodBody(
        SwiftWriter swiftWriter,
        string callExpr,
        TypeSpec returnTypeSpec,
        CdeclReturnMapping returnMapping,
        bool needsResultPtr,
        bool isVoidReturn,
        bool isString,
        ITypeDatabase typeDatabase)
    {
        ThrowingWrapperErrorContractEmitter.EmitInitialization(swiftWriter);
        swiftWriter.WriteLine("do {");
        swiftWriter.Indent++;

        if (isVoidReturn)
        {
            swiftWriter.WriteLine($"try {callExpr}");
        }
        else if (isString)
        {
            EmitStringReturnBody(swiftWriter, $"try {callExpr}");
        }
        else if (needsResultPtr)
        {
            var swiftType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(returnTypeSpec);

            // Noncopyable return types: initializeMemory(as:repeating:count:) requires Copyable.
            // Use assumingMemoryBound(to:).initialize(to:) which takes consuming T instead.
            bool isNonCopyableReturn = returnTypeSpec is NamedTypeSpec returnNamed &&
                typeDatabase.TryGetTypeRecord(returnNamed, out var returnRecord) &&
                returnRecord.Flags.HasFlag(TypeRecordFlags.NonCopyable);

            if (isNonCopyableReturn)
            {
                swiftWriter.WriteLine($"let result = try {callExpr}");
                swiftWriter.WriteLine($"resultPtr.assumingMemoryBound(to: {swiftType}.self).initialize(to: result)");
            }
            else
            {
                swiftWriter.WriteLine($"let result = try {callExpr}");
                swiftWriter.WriteLine(RenderIndirectResultStore(returnTypeSpec, "result"));
            }
        }
        else
        {
            EmitDirectReturn(swiftWriter, $"try {callExpr}", returnTypeSpec, typeDatabase, returnMapping);
        }

        swiftWriter.Indent--;
        swiftWriter.WriteLines("""
            } catch {
                errorOut.pointee = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()
            """);

        // For non-void direct returns (not via resultPtr), we need a dummy return value.
        // For resultPtr and void, Swift is happy with just the error assignment.
        if (!isVoidReturn && !needsResultPtr)
        {
            // Return a sentinel value matching the return type
            CdeclReturnRenderer.WriteErrorSentinel(swiftWriter, returnMapping);
        }

        swiftWriter.WriteLine("}");
    }

    /// <summary>
    /// Emits the string return body using SBW_Utf8Slice pattern.
    /// Delegates to <see cref="StringReturnEmitter.EmitReturnBody"/>.
    /// </summary>
    internal static void EmitStringReturnBody(SwiftWriter swiftWriter, string callExpr)
    {
        StringReturnEmitter.EmitReturnBody(swiftWriter, callExpr);
    }

    /// <summary>
    /// The statement that writes a copyable indirect result into <c>resultPtr</c>, in Swift's layout.
    /// (An Optional of a simple enum crossing by identity is no exception: the managed
    /// <c>SwiftOptional</c> reads Swift's layout through the enum's case codec.)
    /// </summary>
    internal static string RenderIndirectResultStore(TypeSpec returnTypeSpec, string valueExpr)
        => $"resultPtr.initializeMemory(as: {RenderIndirectResultMetatype(returnTypeSpec)}, repeating: {valueExpr}, count: 1)";

    /// <summary>
    /// Renders the metatype expression an indirect result is initialized through — the
    /// <c>X.self</c> argument to <c>initializeMemory(as:repeating:count:)</c>. Two shapes need
    /// more than a bare <c>.self</c>: a protocol existential (<c>any P1 &amp; P2</c>), where an
    /// unparenthesized <c>.self</c> binds to the last protocol in the composition alone, and a
    /// closure, whose rendering carries <c>@escaping</c>/<c>@Sendable</c> — parameter attributes
    /// that are not valid in metatype position. Shared by every wrapper route that writes an
    /// indirect result so the routes cannot drift on which shapes they handle.
    /// </summary>
    internal static string RenderIndirectResultMetatype(TypeSpec returnTypeSpec)
    {
        var swiftType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(returnTypeSpec);
        if (returnTypeSpec is ClosureTypeSpec)
            swiftType = swiftType.Replace("@escaping ", "").Replace("@Sendable ", "");

        return returnTypeSpec is ClosureTypeSpec || swiftType.StartsWith("any ", StringComparison.Ordinal)
            ? $"({swiftType}).self"
            : $"{swiftType}.self";
    }

    /// <summary>
    /// Emits a direct return statement for non-string, non-indirect-result returns.
    /// </summary>
    internal static void EmitDirectReturn(SwiftWriter swiftWriter, string callExpr,
        TypeSpec typeSpec, ITypeDatabase typeDatabase, CdeclReturnMapping mapping)
        => CdeclReturnRenderer.Write(swiftWriter, callExpr, typeSpec, typeDatabase, mapping, scalarParens: true);

    /// <summary>
    /// Checks whether any closure parameter is an async closure the emitter can't
    /// bridge (baseline `() async throws -> primitive` is supported — see
    /// <see cref="ClosureHandler.IsBaselineAsyncThrowingClosure"/>).
    /// </summary>
    private static bool HasUnsupportedAsyncClosure(MethodEnvironment env)
        => WrapperValidation.HasUnsupportedAsyncClosure(env);

    /// <summary>
    /// Checks whether any method parameter is a protocol existential type.
    /// </summary>
    private static bool HasProtocolExistentialParameter(MethodEnvironment env)
    {
        foreach (var arg in env.MethodDecl.CSSignature.Skip(1))
        {
            if (env.ExistentialHandler.IsExistential(arg.SwiftTypeSpec))
                return true;

            if (arg.SwiftTypeSpec is NamedTypeSpec namedSpec &&
                env.TypeDatabase.TryGetTypeRecord(namedSpec, out var typeRecord) &&
                (typeRecord.Kind == TypeRecordKind.Protocol || typeRecord.Kind == TypeRecordKind.Existential))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Shared function-level eligibility check for @_cdecl wrappers.
    /// Contains guards that apply to ALL wrapper paths (method, closure, optional-pointer, async, arrayslice).
    /// Per-param checks are NOT included — each wrapper path has its own param-level gates
    /// because different wrappers transform different param types before checking.
    /// </summary>
    internal static bool HasCdeclCompatibleFunctionShape(MethodEnvironment env)
        => WrapperValidation.HasCdeclCompatibleFunctionShape(env);

    /// <summary>
    /// Per-param check: is this argument a nested frozen struct?
    /// Extracted from HasNestedFrozenStructParameter for reuse by wrapper-owned paths.
    /// </summary>
    internal static bool IsNestedFrozenStructParam(ArgumentDecl arg, ITypeDatabase typeDatabase)
        => WrapperValidation.IsNestedFrozenStructParam(arg, typeDatabase);

    /// <summary>
    /// Per-param check: is this argument a non-primitive frozen struct?
    /// Extracted from HasNonPrimitiveFrozenStructParameter for reuse by wrapper-owned paths.
    /// </summary>
    internal static bool IsNonPrimitiveFrozenStructParam(ArgumentDecl arg, ITypeDatabase typeDatabase)
        => WrapperValidation.IsNonPrimitiveFrozenStructParam(arg, typeDatabase);

    /// <summary>
    /// Checks if a parent decl is a non-copyable struct.
    /// </summary>
    private static bool IsNonCopyableStructParent(BaseDecl? parentDecl)
        => WrapperValidation.IsNonCopyableStructParent(parentDecl);

    /// <summary>
    /// Checks whether any parameter or the return type is a generic container type
    /// that can't be handled by @_cdecl wrappers.
    /// Allows: Optional&lt;reference&gt; (nullable pointer ABI), Optional&lt;value-type&gt; (IndirectResult),
    /// Array, Dictionary, Set (UnsafeRawPointer transport).
    /// Blocks: Result&lt;T,E&gt;, Optional&lt;protocol existential&gt; (needs proxy conversion).
    /// </summary>
    private static bool HasUnsupportedGenericContainerParamsOrReturn(MethodEnvironment env)
    {
        var returnSpec = env.MethodDecl.CSSignature.First().SwiftTypeSpec;
        // Optional<class-bound existential> RETURNS are wrappable even though the shared
        // generic-container gate rejects Optional<existential>: the @_cdecl wrapper captures the
        // register-returned 2-word cell and writes it to the result buffer, sidestepping the raw
        // dispatch thunk's broken x8/sret assumption. Non-@objc parameters stay rejected (the loop
        // below) — only the return position gets that 2-word carve-out.
        //
        // @objc protocol existentials (Optional<any @objcP>) are wrappable in BOTH positions: an
        // @objc protocol's existential is a single 8-byte object pointer (AnyObject ABI, no witness
        // table), so the wrapper marshals it as a nullable pointer in/out — no proxy conversion, no
        // indirect container. Carve it out symmetrically, ahead of the per-position rejections.
        if (IsUnsupportedGenericContainer(returnSpec, env.TypeDatabase)
            && !WrapperValidation.IsOptionalClassBoundExistentialReturn(returnSpec, env.TypeDatabase)
            && !ExistentialHandler.IsObjCProtocolExistentialSpec(returnSpec, env.TypeDatabase))
            return true;

        foreach (var arg in env.MethodDecl.CSSignature.Skip(1))
        {
            // A default-argument shim takes a widened parameter by address, and the wrapper hands
            // that address straight through (CdeclParamMapper's ShimAddress lowering keys on the
            // same predicate), so nothing here needs the proxy conversion this gate guards.
            if (env.MethodDecl.CallsDefaultArgumentShim
                && OptionalPointerWrapperEmitter.ShouldWidenParam(arg, env.BoundGenericsHandler))
                continue;
            if (IsUnsupportedGenericContainer(arg.SwiftTypeSpec, env.TypeDatabase)
                && !ExistentialHandler.IsObjCProtocolExistentialSpec(arg.SwiftTypeSpec, env.TypeDatabase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns true if a type is a generic container that can't be handled by @_cdecl wrappers.
    /// Allows: Optional&lt;value-type&gt; (IndirectResult), Optional&lt;reference&gt; (nullable pointer),
    /// Array, Dictionary, Set (UnsafeRawPointer transport).
    /// Blocks: Result&lt;T,E&gt;, Optional&lt;protocol existential&gt; (needs proxy conversion).
    /// </summary>
    internal static bool IsUnsupportedGenericContainer(TypeSpec typeSpec, ITypeDatabase typeDatabase)
        => WrapperValidation.IsUnsupportedGenericContainer(typeSpec, typeDatabase);

    /// <summary>
    /// Returns true for collection container types that can be transported through @_cdecl
    /// wrappers via UnsafeRawPointer + .load(as:) / resultPtr.initializeMemory(as:).
    /// </summary>
    internal static bool IsSupportedCollectionType(TypeSpec typeSpec)
        => WrapperValidation.IsSupportedCollectionType(typeSpec);

    /// <summary>
    /// Returns true for Swift.Optional&lt;T&gt; type specs (any generic parameter count > 0).
    /// </summary>
    internal static bool IsOptionalType(TypeSpec typeSpec)
        => WrapperValidation.IsOptionalType(typeSpec);

    /// <summary>
    /// Returns true for metatype types (Any.Type, T.Type, etc.) which are not
    /// C-representable in @_cdecl wrappers. The generator renders them as bare "Type"
    /// which doesn't exist in Swift, causing compilation errors.
    /// </summary>
    internal static bool IsMetatypeType(TypeSpec typeSpec)
        => WrapperValidation.IsMetatypeType(typeSpec);

    /// <summary>
    /// Returns true for Optional types that can be handled by @_cdecl wrappers:
    /// - Optional&lt;reference&gt;: nullable pointer ABI (UnsafeMutableRawPointer?)
    /// - Optional&lt;value-type&gt;: IndirectResult via resultPtr
    /// Returns false for Optional&lt;protocol existential&gt; which needs proxy conversion
    /// that the @_cdecl IndirectResult path doesn't handle.
    /// </summary>
    internal static bool IsOptionalSupportedForCdecl(TypeSpec typeSpec, ITypeDatabase typeDatabase)
        => WrapperValidation.IsOptionalSupportedForCdecl(typeSpec, typeDatabase);

    // ═══════════════════════════════════════════════════════════════════════
    // Generic parent class support — protocol-based type erasure
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Returns true when a method on a generic parent type can be wrapped via @_cdecl.
    /// Delegates to <see cref="GenericDispatchEmitter.CanEmitGenericDispatch"/>.
    /// </summary>
    internal static bool CanEmitGenericWrapper(MethodEnvironment env, TypeDecl parentTypeDecl)
        => GenericDispatchEmitter.CanEmitGenericDispatch(env, parentTypeDecl, GenericDispatchKind.Method);

    /// <summary>
    /// Returns true when a method needs the generic static protocol dispatch approach.
    /// Delegates to <see cref="GenericDispatchEmitter.NeedsStaticDispatch"/>.
    /// </summary>
    internal static bool NeedsGenericStaticDispatch(MethodEnvironment env, TypeDecl parentTypeDecl)
        => GenericDispatchEmitter.NeedsStaticDispatch(env, parentTypeDecl, GenericDispatchKind.Method);

    /// <summary>
    /// Checks whether any parameter or return type references generic type parameters.
    /// Delegates to <see cref="GenericDispatchEmitter.HasGenericTypeParamInSignature"/>.
    /// </summary>
    internal static bool HasGenericTypeParamInSignature(MethodEnvironment env, TypeDecl parentTypeDecl)
        => GenericDispatchEmitter.HasGenericTypeParamInSignature(env, parentTypeDecl);

    /// <summary>
    /// Recursively checks whether a TypeSpec references any of the given generic type parameter names.
    /// </summary>
    internal static bool TypeSpecReferencesGenericParam(TypeSpec spec, HashSet<string> genericParamNames)
        => WrapperValidation.TypeSpecReferencesGenericParam(spec, genericParamNames);

    /// <summary>
    /// Builds the Swift protocol method declaration string for protocol-based type erasure.
    /// The protocol declaration must exactly match the original method's signature
    /// (labels, types, throws) for the conformance to be valid.
    /// </summary>
    internal static string BuildProtocolMethodDeclaration(MethodDecl methodDecl, MethodEnvironment env,
        string? requirementName = null)
    {
        var baseName = requirementName ?? NameProvider.ParserNameToSwift(methodDecl);
        var protocolParams = GetProtocolMethodParameters(methodDecl)
            .Select(p => p.ExternalLabel == p.InternalName
                ? $"{p.ExternalLabel}: {p.SwiftType}"
                : $"{p.ExternalLabel} {p.InternalName}: {p.SwiftType}");

        var paramString = string.Join(", ", protocolParams);
        var throwsClause = methodDecl.Throws ? " throws" : "";

        // Return type
        var returnSpec = methodDecl.CSSignature.First().SwiftTypeSpec;
        string returnClause = returnSpec.IsEmptyTuple
            ? ""
            : $" -> {ExistentialBypassEmitter.RenderSwiftTypeSpecForReturnType(returnSpec)}";

        return $"func {baseName}({paramString}){throwsClause}{returnClause}";
    }

    private readonly record struct ProtocolMethodParameter(
        string ExternalLabel, string InternalName, string SwiftType, bool IsInOut);

    private static List<ProtocolMethodParameter> GetProtocolMethodParameters(MethodDecl methodDecl)
    {
        var keptArgs = methodDecl.CSSignature.Skip(1).ToList();
        var parameters = new List<ProtocolMethodParameter>();
        // Swift lets one declaration repeat an external label when the internal names differ
        // (`inSection source:` alongside `inSection destination:`), but the ABI JSON carries only
        // the label, so both parameters would be introduced under one name — an invalid
        // redeclaration that fails the whole wrapper. Repeats move aside to `name2`, `name3`, …
        // Internal names are not part of witness matching, so the requirement still means the same.
        var takenInternalNames = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < keptArgs.Count; i++)
        {
            var arg = keptArgs[i];
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg)) continue;
            if (arg.SwiftTypeSpec.IsEmptyTuple) continue;

            var swiftType = ExistentialBypassEmitter.RenderSwiftTypeSpec(arg.SwiftTypeSpec);

            // Determine external label. The shared recovery keeps a label that genuinely begins
            // with '_' (e.g. _self) intact.
            string externalLabel;
            if (string.IsNullOrEmpty(arg.Name) || arg.Name == "_" || SwiftBuilder.IsAutoGeneratedArgName(arg.Name))
                externalLabel = "_";
            else
                externalLabel = NameProvider.RecoverSwiftArgumentLabel(arg);

            // Determine internal name
            string internalName = !string.IsNullOrEmpty(arg.PrivateName) ? arg.PrivateName : externalLabel;
            if (internalName == "_") internalName = $"p{i}";
            if (!takenInternalNames.Add(internalName))
            {
                var suffix = 2;
                string candidate;
                do
                {
                    candidate = $"{internalName}{suffix++}";
                }
                while (!takenInternalNames.Add(candidate));
                internalName = candidate;
            }

            parameters.Add(new ProtocolMethodParameter(externalLabel, internalName, swiftType, arg.IsInOut));
        }
        return parameters;
    }

    /// <summary>
    /// The dispatch-protocol requirement name for a method whose Swift declaration cannot itself
    /// witness a requirement spelled with the method's own signature, or null when it can.
    /// <para>
    /// A gate-reduced overload omits trailing defaulted parameters and relies on Swift filling
    /// them in at the call. Swift never applies default arguments when matching a witness, so a
    /// requirement with the reduced signature is unsatisfiable by the full declaration and the
    /// unconditional conformance fails to compile. Such a method gets a requirement of its own,
    /// implemented inside the conformance extension by an ordinary call to the declaration.
    /// </para>
    /// </summary>
    internal static string? GetForwardingRequirementName(MethodDecl methodDecl, string symbolName)
        => methodDecl.IsGateReducedOverload
            ? $"_sbw_forward_{EmitterUtility.DeterministicHash8(symbolName)}"
            : null;

    /// <summary>
    /// Emits the protocol declaration, conformance extension, and modified self reconstruction
    /// for a method on a generic class type.
    /// Delegates to <see cref="GenericProtocolEmitter"/> for the shared protocol+conformance pattern.
    /// </summary>
    internal static void EmitGenericClassProtocolAndConformance(
        SwiftWriter swiftWriter, MethodDecl methodDecl, MethodEnvironment env,
        string symbolName, string moduleQualifiedSwiftName)
    {
        var requirementName = GetForwardingRequirementName(methodDecl, symbolName);
        var methodSig = BuildProtocolMethodDeclaration(methodDecl, env, requirementName);
        var extensionAvailability = WrapperEmitterHelpers.MergeAvailability(
            methodDecl.AvailabilityAnnotations, env.ParentDecl);

        List<string>? conformanceBody = null;
        if (requirementName != null)
        {
            var forwardedArgs = GetProtocolMethodParameters(methodDecl).Select(p =>
            {
                var value = p.IsInOut ? $"&{p.InternalName}" : p.InternalName;
                return p.ExternalLabel == "_" ? value : $"{p.ExternalLabel}: {value}";
            });
            var tryPrefix = methodDecl.Throws ? "try " : "";
            conformanceBody = new List<string>
            {
                $"{methodSig} {{",
                $"    return {tryPrefix}self.{NameProvider.ParserNameToSwift(methodDecl)}({string.Join(", ", forwardedArgs)})",
                "}",
            };
        }

        GenericProtocolEmitter.EmitProtocolAndConformance(
            swiftWriter, "P", symbolName, methodSig, moduleQualifiedSwiftName,
            originAnchor: FragmentOwners.ForDeclWrapper(methodDecl).Artifact,
            extensionAvailability: extensionAvailability,
            conformanceBody: conformanceBody);
    }

    /// <summary>
    /// Returns true if the given parent type declaration is a generic class type.
    /// Used to determine whether protocol-based type erasure is needed in emission.
    /// </summary>
    internal static bool IsGenericClassParent(BaseDecl? parentDecl)
        => WrapperValidation.IsGenericClassParent(parentDecl);

    /// <summary>
    /// Returns true when a method with Swift variadic parameters has a shape supported
    /// by the unsafeBitCast variadic bridge. Restricts the relaxed gate to static methods
    /// on non-generic parents with no closures, no inout, no throws, no method-own
    /// generics. These restrictions match what BindingTests covers; broader shapes can
    /// be unlocked incrementally with additional fixtures.
    /// </summary>
    internal static bool IsSupportedVariadicShape(MethodEnvironment env)
    {
        var methodDecl = env.MethodDecl;

        // Instance receivers are in scope: the bridge below bitCasts a function VALUE, and the
        // receiver only decides how that value is spelled — `Type.method` for a static, `obj.method`
        // for an instance, both of which are `(T...) -> R`. The wrapper already reconstructs `obj`
        // for every other instance member.
        //
        // What the receiver does rule out is a receiver Swift refuses to partially apply. A
        // `mutating` method cannot be referenced as a function value at all, and a consuming method
        // on a non-copyable parent would form that value out of a moved-from receiver. Both are
        // compile errors rather than ABI hazards, but neither is a shape the bridge can express, so
        // decline them here instead of emitting a wrapper that cannot build.
        if (methodDecl.IsMutating)
            return false;

        if (methodDecl.MethodType != MethodType.Static &&
            WrapperValidation.IsNonCopyableStructParent(env.ParentDecl))
            return false;

        if (env.ParentDecl is TypeDecl td && td.IsGeneric)
            return false;

        if (methodDecl.GenericParameters.Count > 0)
            return false;

        if (methodDecl.Throws || methodDecl.IsAsync)
            return false;

        int variadicCandidates = 0;
        foreach (var arg in methodDecl.CSSignature.Skip(1))
        {
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                continue;
            if (arg.SwiftTypeSpec.IsEmptyTuple)
                continue;

            if (arg.IsInOut)
                return false;
            if (env.ClosureHandler != null && env.ClosureHandler.IsClosure(arg))
                return false;

            if (arg.SwiftTypeSpec is NamedTypeSpec ns
                && (ns.Name == "Swift.Array" || ns.Name == "Array")
                && ns.GenericParameters.Count == 1)
            {
                variadicCandidates++;
            }
        }

        // Swift permits at most one variadic param per function. If a method has
        // HasVariadicParameter=true and the demangler didn't propagate IsVariadic on the
        // inner element (concrete-element case), IsVariadicArrayParam falls back to "the
        // single Array<T> param is the variadic". For mixed-Array methods (e.g. `(_ a: [Int],
        // _ b: Int...)`) that fallback is ambiguous — reject and fall through to the
        // [Obsolete(SB0001)] direct-CallConvSwift path so we don't generate a wrong wrapper.
        if (variadicCandidates != 1)
            return false;

        return true;
    }

    /// <summary>
    /// Builds the function-type signature for the variadic bitCast trick. With
    /// <paramref name="useArrayForm"/>=false, variadic Array params render as
    /// <c>Element...</c> (their source-level type, which picks the variadic overload
    /// via Swift's `as` cast). With <paramref name="useArrayForm"/>=true, they render
    /// as <c>[Element]</c> (the ABI-equivalent type the wrapper's local Array variable
    /// satisfies). Non-variadic params render to their Swift type in both forms.
    /// </summary>
    internal static string BuildVariadicCastSignature(MethodDecl methodDecl, bool useArrayForm)
    {
        var parts = new List<string>();
        foreach (var arg in methodDecl.CSSignature.Skip(1))
        {
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                continue;
            if (arg.SwiftTypeSpec.IsEmptyTuple)
                continue;

            if (IsVariadicArrayParam(methodDecl, arg))
            {
                var elementSpec = ((NamedTypeSpec)arg.SwiftTypeSpec).GenericParameters[0];
                var elementType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(elementSpec);
                parts.Add(useArrayForm ? $"[{elementType}]" : $"{elementType}...");
            }
            else
            {
                // An inout argument is passed as `&x`, which binds only to an inout parameter.
                var typeStr = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(arg.SwiftTypeSpec.NonReferenceCloneOf());
                parts.Add(IsInOutParameter(arg) ? "inout " + typeStr : typeStr);
            }
        }
        var paramList = string.Join(", ", parts);
        var returnType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(
            methodDecl.CSSignature.First().SwiftTypeSpec);
        return $"({paramList}) -> {returnType}";
    }

    /// <summary>
    /// True when <paramref name="arg"/> is the variadic parameter of <paramref name="methodDecl"/>.
    /// The demangler propagates <c>IsVariadic</c> on the inner element spec for generic-element
    /// variadics (<c>T...</c>), but NOT for concrete-element variadics (<c>VariadicSection...</c>) —
    /// see <c>SwiftABIParser</c> lines ~2828–2846. For the concrete-element case the only signal
    /// is method-level <c>HasVariadicParameter</c> (set from the swiftinterface). Swift permits at
    /// most one variadic param per function (and the result-builder shapes doc 14 targets always
    /// have exactly one <c>Array&lt;T&gt;</c>-shaped param), so when method-level variadic is set
    /// and the method has a single <c>Array&lt;T&gt;</c>-shaped param, that param IS the variadic.
    /// Ambiguous multi-<c>Array</c> methods are rejected in <c>IsSupportedVariadicShape</c>.
    /// </summary>
    /// <summary>
    /// True when <paramref name="methodDecl"/> has a sibling on the same parent type
    /// with the same <c>Name</c>, the same parameter type signature, and a different
    /// return type. This is the result-builder shape (<c>AppShortcutsBuilder.buildExpression</c>:
    /// <c>(AppShortcut) -&gt; AppShortcut</c> vs <c>(AppShortcut) -&gt; [AppShortcut]</c>)
    /// where Swift's overload resolution at the wrapper call site can pick the wrong
    /// overload. The caller forces selection via a function-reference <c>as</c> cast.
    /// </summary>
    internal static bool HasReturnTypeOnlyOverloadSibling(MethodDecl methodDecl, TypeDecl? parentTypeDecl)
    {
        if (parentTypeDecl == null) return false;
        // The disambiguation cast lives only in the direct (non-static-dispatch) branch
        // of EmitSwiftMethodWrapper. Generic-host methods route through
        // EmitGenericStaticDispatchMethod, which has no cast-call path — if this
        // predicate fires there, the wrapper would emit ambiguous bare call syntax
        // and fail to compile. Symmetric to IsSupportedVariadicShape's generic-parent
        // guard. Drop into ambiguity-tolerant emission rather than guess.
        if (parentTypeDecl.IsGeneric) return false;
        // BuildOverloadDisambiguationSignature emits `(P) -> R` with no `throws` /
        // `async`. Casting a throwing or async function to a non-effectful function
        // type is a Swift compile error, and the throwing-wrapper path still wraps
        // the call in `try`, which would then operate on a non-throwing cast result.
        // Drop into ambiguity-tolerant emission for effectful methods.
        if (methodDecl.Throws || methodDecl.IsAsync) return false;
        return parentTypeDecl.Methods.Any(other => IsReturnTypeOnlyOverloadPair(methodDecl, other));
    }

    /// <summary>
    /// True when <paramref name="methodDecl"/> and <paramref name="other"/> are distinct
    /// overloads that share base name, kind, parameter types, and argument labels and differ
    /// only by return type — the pair a call site cannot tell apart without type context.
    /// </summary>
    internal static bool IsReturnTypeOnlyOverloadPair(MethodDecl methodDecl, MethodDecl other)
    {
        if (ReferenceEquals(other, methodDecl)) return false;
        var myParams = methodDecl.CSSignature.Skip(1).ToList();
        if (other.Name != methodDecl.Name) return false;
        if (other.IsConstructor != methodDecl.IsConstructor) return false;
        if (other.IsAccessor != methodDecl.IsAccessor) return false;
        if (other.MethodType != methodDecl.MethodType) return false;
        var otherParams = other.CSSignature.Skip(1).ToList();
        if (otherParams.Count != myParams.Count) return false;
        bool paramsMatch = true;
        for (int i = 0; i < myParams.Count; i++)
        {
            // An inout parameter and a plain one of the same type are told apart at the call site
            // (`&x` against `x`), so overloads differing by it are not a return-type-only pair.
            if (!Equals(myParams[i].SwiftTypeSpec, otherParams[i].SwiftTypeSpec)
                || IsInOutParameter(myParams[i]) != IsInOutParameter(otherParams[i]))
            {
                paramsMatch = false;
                break;
            }
        }
        if (!paramsMatch) return false;
        // Argument labels must also match. The disambiguation `as` cast pins by TYPE
        // only and is called positionally (labels stripped), so it can only ever select
        // a genuine return-type overload — siblings that share base name, parameter
        // types, AND argument labels, differing solely by return type (e.g. a result
        // builder's buildExpression(_:) -> X vs -> [X]). When labels differ, the two
        // overloads are distinguishable by an ordinary labeled call
        // (obj.tableView(_:viewForHeaderInSection:) vs (_:numberOfRowsInSection:)), and
        // the label-erasing cast is both unnecessary and unsafe: pinning by type can
        // match an inherited sibling of the same type but a different label
        // (UITableViewDelegate's viewForHeaderInSection vs viewForFooterInSection),
        // producing "ambiguous use of 'tableView'". Only treat this as a return-type
        // overload — and emit the cast — when the labels are identical.
        bool labelsMatch = true;
        for (int i = 0; i < myParams.Count; i++)
        {
            if (EffectiveArgLabel(myParams[i]) != EffectiveArgLabel(otherParams[i]))
            {
                labelsMatch = false;
                break;
            }
        }
        if (!labelsMatch) return false;
        var otherReturn = other.CSSignature.First().SwiftTypeSpec;
        return !Equals(methodDecl.CSSignature.First().SwiftTypeSpec, otherReturn);
    }

    /// <summary>
    /// The external Swift argument label for a parameter, normalized so that an unlabeled
    /// slot (<c>_</c>, empty, or an auto-generated <c>argN</c> name) compares equal across
    /// methods. Mirrors the label notion used by CdeclParamMapper's call-site emission, so
    /// two overloads compare "same labels" iff they are indistinguishable by a labeled call.
    /// </summary>
    private static string EffectiveArgLabel(ArgumentDecl arg)
    {
        var name = arg.Name;
        if (string.IsNullOrEmpty(name) || name == "_" || SwiftBuilder.IsAutoGeneratedArgName(name))
            return "_";
        // Same shared recovery CdeclParamMapper.BuildSwiftCallArgLabel uses, so `_self` and `self`
        // compare distinct here exactly as they are in Swift.
        return NameProvider.RecoverSwiftArgumentLabel(arg);
    }

    /// <summary>
    /// Builds a Swift function-type signature for <paramref name="methodDecl"/> in the
    /// form <c>(P1, P2, ...) -&gt; R</c>, used as the right-hand side of an <c>as</c>
    /// cast to disambiguate overloads at the call site.
    /// </summary>
    internal static string BuildOverloadDisambiguationSignature(MethodDecl methodDecl)
    {
        var parts = new List<string>();
        foreach (var arg in methodDecl.CSSignature.Skip(1))
        {
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                continue;
            if (arg.SwiftTypeSpec.IsEmptyTuple)
                continue;
            // The call passes an inout argument as `&x`, which binds only to an inout parameter.
            var inoutMarker = IsInOutParameter(arg) ? "inout " : string.Empty;
            parts.Add(inoutMarker + ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(arg.SwiftTypeSpec.NonReferenceCloneOf()));
        }
        var paramList = string.Join(", ", parts);
        var returnType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(
            methodDecl.CSSignature.First().SwiftTypeSpec);
        return $"({paramList}) -> {returnType}";
    }

    // ArgumentDecl.IsInOut is set by the parser independently of SwiftTypeSpec.IsInOut.
    private static bool IsInOutParameter(ArgumentDecl arg) => arg.IsInOut || arg.SwiftTypeSpec.IsInOut;

    // Strips a leading `label: ` from a CdeclParamMapper-generated call arg. Swift
    // function values (variadic bitcast, overload disambiguation `as` cast) are
    // called positionally and reject `(f as (Int) -> Int)(x: 1)`.
    internal static string StripArgLabel(string callArg)
    {
        if (string.IsNullOrEmpty(callArg)) return callArg;
        int colon = callArg.IndexOf(':');
        if (colon <= 0) return callArg;
        for (int i = 0; i < colon; i++)
        {
            char c = callArg[i];
            bool ok = char.IsLetterOrDigit(c) || c == '_';
            if (i == 0) ok = char.IsLetter(c) || c == '_';
            if (!ok) return callArg;
        }
        int valStart = colon + 1;
        while (valStart < callArg.Length && callArg[valStart] == ' ') valStart++;
        return callArg.Substring(valStart);
    }

    internal static bool IsVariadicArrayParam(MethodDecl methodDecl, ArgumentDecl arg)
    {
        if (arg.SwiftTypeSpec is not NamedTypeSpec ns) return false;
        if (ns.Name != "Swift.Array" && ns.Name != "Array") return false;
        if (ns.GenericParameters.Count != 1) return false;
        if (ns.GenericParameters[0].IsVariadic) return true;
        if (!methodDecl.HasVariadicParameter) return false;
        int arrayParamCount = 0;
        foreach (var other in methodDecl.CSSignature.Skip(1))
        {
            if (other.SwiftTypeSpec is NamedTypeSpec on
                && (on.Name == "Swift.Array" || on.Name == "Array")
                && on.GenericParameters.Count == 1)
            {
                arrayParamCount++;
            }
        }
        return arrayParamCount == 1;
    }
}

/// <summary>
/// The Arguments phase of a @_cdecl wrapper, as <see cref="MethodWrapperEmitter.LowerArguments"/>
/// lowers it: the wrapper's parameter declarations, the body lines that rebuild each Swift value
/// (reconstructions, then closure adapters), the inout write-backs, and the call's arguments.
/// </summary>
internal sealed record CdeclArgumentLowering(
    List<string> SwiftParams,
    List<string> ReconstructionLines,
    List<string> ClosureAdapterLines,
    List<string> WriteBackLines,
    List<string> CallArgs);
