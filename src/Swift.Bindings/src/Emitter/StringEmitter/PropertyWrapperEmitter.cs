// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Emits per-property @_cdecl Swift wrappers that route property getter/setter P/Invokes
/// through C calling convention, eliminating CallConvSwift ABI mismatches on NativeAOT/ARM64.
///
/// For each property accessor, generates a @_cdecl free function in the wrapper library that:
/// - Receives C-compatible parameters (self as pointer, newValue for setters)
/// - Calls the actual Swift property getter/setter
/// - Returns the result via C ABI (appropriate type mapping per category)
///
/// String properties use the proven SBW_Utf8Slice pattern (UTF-8 bytes + length).
/// Follows the ConstructorWrapperEmitter pattern. State tracked on <see cref="ModuleEmissionContext"/>.
/// </summary>
public static class PropertyWrapperEmitter
{
    /// <summary>
    /// Pure query: determines whether a property should use @_cdecl wrappers for its accessors.
    /// Guards: xcframework mode, generic parents (allowed for non-final classes with concrete types),
    /// no closures, no async, no non-copyable structs, no nested types,
    /// no unsupported generic containers.
    /// </summary>
    public static bool ShouldEmitWrapper(PropertyDecl propertyDecl, MethodEnvironment accessorEnv, AccessorDecl? accessor = null)
        => EvaluateWrapperEligibility(propertyDecl, accessorEnv, accessor).IsWrappable;

    /// <summary>
    /// Single eligibility traversal for property @_cdecl wrappers: returns whether the property's
    /// accessors will be wrapped and, if not, the first guard that rejected them.
    /// <see cref="ShouldEmitWrapper"/> is its boolean shim, so the predicate and the rejection
    /// diagnostic can never drift (Finding 12).
    /// </summary>
    /// <param name="accessor">
    /// The accessor the caller is asking about, when it knows. Gates whose subject is one accessor
    /// rather than the property answer for that accessor; pass null and they answer for the
    /// property as a whole, which is the stricter of the two.
    /// </param>
    public static WrapperEligibility EvaluateWrapperEligibility(PropertyDecl propertyDecl, MethodEnvironment accessorEnv, AccessorDecl? accessor = null)
    {
        // Shared guards: xcframework, internal, SPI, non-copyable, actor
        var memberReason = WrapperValidation.GetMemberRejectionReason(accessorEnv, MemberKind.Property,
            isModuleInternal: propertyDecl.IsModuleInternal,
            isSpiProtected: propertyDecl.IsSpiProtected,
            isActorIsolated: propertyDecl.IsActorIsolated,
            isMainActorIsolated: propertyDecl.IsMainActorIsolated,
            isNonisolated: propertyDecl.IsNonisolated);
        if (memberReason != null)
            return WrapperEligibility.Reject(memberReason);

        // 2. Generic parent type — allow non-final class instance properties with concrete types
        // A type nested in a generic parent and inheriting its parameters takes the same path; the
        // helper gate below admits its accessors (see GenericDispatchEmitter.HasWrapperHelperGateBlocker).
        if (accessorEnv.ParentDecl is TypeDecl td && td.IsGeneric)
        {
            if (!CanEmitGenericClassPropertyWrapper(propertyDecl, td, accessorEnv.TypeDatabase))
                return WrapperEligibility.Reject("generic_parent_type");

            // Fail-closed wrapper-helper gates apply ONLY when this property would actually
            // route through EmitGenericStaticGetterWrapper / EmitGenericStaticSetterWrapper —
            // those are the paths that call MetatypeHelperEmitter.EmitMetadataAccessorHelperIfNeeded.
            // Concrete properties on generic class parents use SelfReconstructionEmitter.EmitProtocolCast
            // (PropertyWrapperEmitter.cs:342) and never touch _sbw_meta_*, so the gates must NOT
            // reject them. NeedsStaticDispatchForProperty = true iff the property is on a generic
            // struct OR its type references the parent's generic params.
            // Closed static factories also skip the metadata-helper path entirely (the wrapper
            // takes only resultPtr — no parent metadata or PWT threading), so the gates must
            // not reject them either.
            if (GenericDispatchEmitter.NeedsStaticDispatchForProperty(accessorEnv, td, propertyDecl)
                && !ClosedStaticFactoryGate.IsClosedStaticFactoryAccessor(propertyDecl))
            {
                var kind = accessor is SetAccessorDecl
                    ? GenericDispatchKind.PropertySetter
                    : GenericDispatchKind.PropertyGetter;
                if (GenericDispatchEmitter.HasWrapperHelperGateBlocker(td, accessorEnv.TypeDatabase, kind))
                {
                    if (MetatypeHelperEmitter.HasUnresolvableTypeConformancesWithoutDescriptor(td, accessorEnv.TypeDatabase))
                        return WrapperEligibility.Reject("generic_parent_unresolved_pwt_constraint");
                    return WrapperEligibility.Reject("generic_parent_metadata_buffer_mode");
                }
            }
        }

        // 2d. Skip metatype properties (Any.Type, T.Type) — not C-representable. Also skips
        //     Optional<Metatype> (e.g. AnyClass.Type?) which would otherwise slip past as a
        //     protocol-existential candidate at gate 9a and emit a Swift wrapper rendering
        //     "(any AnyObject.Type).self" — invalid Swift that fails wrapper compile.
        if (WrapperValidation.IsMetatypeTypeIncludingOptional(propertyDecl.SwiftTypeSpec))
            return WrapperEligibility.Reject("metatype_property");

        // 2e. Skip the Swift built-in `self` property — `obj.self` returns the receiver type,
        //     not the declared return type, so the wrapper would emit an invalid cast (e.g.
        //     a nested struct's `self` getter declared as the outer type cannot be reconstructed
        //     from `obj.self` of the nested type). The C# side already exposes the receiver.
        if (propertyDecl.Name == "self")
            return WrapperEligibility.Reject("self_property");

        // 3. Direct closure properties: getters allowed — routed through IndirectResult (resultPtr buffer)
        // with invoke thunk for closure invocation (same pattern as MethodWrapperEmitter).
        // Optional<closure> getter also allowed — routes through IndirectResult buffer with null check.

        // 3a. Direct closure setters use the same funcPtr/context adapter as Optional<Closure>.
        // Keep the admission deliberately narrow: nongeneric class storage only, and only when
        // every callback argument/result has an implemented C adapter. Generic and value parents
        // retain their existing direct-route refusal until their own receiver/write-back contract
        // is proved. Read-only direct closure properties remain independently wrappable.
        if (propertyDecl.SwiftTypeSpec is ClosureTypeSpec directClosure &&
            (accessor is SetAccessorDecl ||
             (accessor is null && propertyDecl.Accessors.OfType<SetAccessorDecl>().Any())) &&
            (accessorEnv.ParentDecl is not ClassDecl { IsGeneric: false } ||
             !ClosureEmitter.IsClosureCdeclCompatible(directClosure, accessorEnv.ClosureHandler)))
            return WrapperEligibility.Reject("direct_closure_setter");

        // 3b. Optional<closure> setter: the closure's params/return must be cdecl-compatible
        //     (Layer 2 gate — same as method closures). Without this, the Swift adapter
        //     passes non-primitive args directly to @convention(c) which expects raw pointers.
        //     Scoped to the setter like 3a: the getter's wrapper never builds that adapter, and it
        //     is the only route that carries the invoke thunk C# needs to call the closure it gets
        //     back, so a setter-side limitation must not push the getter onto the direct route.
        if (propertyDecl.SwiftTypeSpec is NamedTypeSpec optClosure &&
            optClosure.Name == "Swift.Optional" && optClosure.GenericParameters.Count == 1 &&
            optClosure.GenericParameters[0] is ClosureTypeSpec closureInner &&
            (accessor is SetAccessorDecl ||
             (accessor is null && propertyDecl.Accessors.OfType<SetAccessorDecl>().Any())) &&
            !ClosureEmitter.IsClosureCdeclCompatible(closureInner, accessorEnv.ClosureHandler))
            return WrapperEligibility.Reject("optional_closure_not_cdecl_compatible");

        // 4. Async properties use the async method wrapper path (@_silgen_name), not @_cdecl
        if (propertyDecl.Accessors.Any(a => a.Method.IsAsync))
            return WrapperEligibility.Reject("async_property");

        // 4b. Throwing property getters — the @_cdecl wrapper doesn't emit try/catch for property access,
        // so it declines them until try/catch + error-callback support is added on the wrapper path.
        //
        // Declining is NOT dropping. The accessor falls through to the direct CallConvSwift P/Invoke,
        // and for a SYNCHRONOUS throwing getter that path is ABI-correct on its own terms: swiftcc
        // returns a thrown error in the dedicated error register, so the emitted P/Invoke declares a
        // `ref SwiftError` out-parameter, and the generated property body raises when it comes back
        // non-null. That mechanism is what makes this gate safe to leave as a wrapper-strategy decline
        // rather than a member skip.
        //
        // It is safe ONLY because the getter is synchronous. An ASYNC throwing getter must never reach
        // here — gate 4 above rejects `async_property` first, and PropertyHandler routes async
        // accessors to the async-method path before eligibility is even consulted. If accessor
        // async-ness were mis-detected as false, this gate would fire instead and the fall-through
        // would aim a synchronous `ref SwiftError` P/Invoke at an async entry point: it compiles, it
        // ships, and it mismatches the ABI on the first read. That is why accessor async-ness is
        // decided from two independent oracles (the TBD's `Tu`/`TjTu` sibling symbol and the
        // .swiftinterface's literal `get async`) rather than one.
        //
        // Carry a stable SWIFTBIND diagnostic code so the decline is OBSERVABLE in the emission-report
        // skip-reason histogram, not an anonymous bucket. Reason is diagnostic-only and never reaches
        // generated code.
        // The wrapper now emits the throwing shape — an errorOut pointer and a do/catch that
        // retains the thrown error into it — for the ordinary @_cdecl getter. The generic-parent
        // static-dispatch getter still declines: its body lives in a conformance extension behind
        // a protocol requirement, so the throwing shape would have to be threaded through the
        // requirement and the trampoline too, and none of that is emitted yet.
        if (propertyDecl.Accessors.OfType<GetAccessorDecl>().Any(a => a.Method.Throws)
            && WrapperValidation.IsGenericParent(accessorEnv.ParentDecl))
            return WrapperEligibility.Reject(
                "SWIFTBIND107: throwing property getter on a generic parent takes the direct CallConvSwift path — the generic static-dispatch @_cdecl property wrapper does not emit try/catch for throwing accessors");

        // 8. Nested types — ALLOWED. @_cdecl wrapper signatures use C-compatible types
        //    (Int32 raw value for simple enums, UnsafeRawPointer for complex types, void+resultPtr
        //    for indirect results). The nested type name only appears in the function BODY
        //    (e.g., initializeMemory(as: Codec.Format.self)), which is valid Swift.

        // 9a. Optional<protocol existential>: needs @_cdecl wrapper because
        //     Optional<ExistentialContainer> is too large (40+ bytes on arm64) for register return
        //     via CallConvSwift. Uses decomposed (resultPtr + hasValuePtr) getter pattern.
        if (CdeclParamMapper.IsProtocolExistentialType(propertyDecl.SwiftTypeSpec, accessorEnv.TypeDatabase) &&
            WrapperValidation.IsOptionalType(propertyDecl.SwiftTypeSpec))
            return WrapperEligibility.Wrappable;

        // 9. Skip unsupported generic container properties (Result<T,E>).
        //    Optional<value-type> allowed (IndirectResult). Array/Dictionary/Set allowed (UnsafeRawPointer transport).
        if (WrapperValidation.IsUnsupportedGenericContainer(propertyDecl.SwiftTypeSpec, accessorEnv.TypeDatabase))
            return WrapperEligibility.Reject("unsupported_generic_container");

        // 9b. ObjC-bridged Optional setter — resolved: IsOptionalWithReferenceInner now returns
        //     true for ObjC-bridged structs (not NSString typedefs), enabling nullable pointer ABI
        //     for their setters via Unmanaged<AnyObject> + cast. No guard needed.

        // 10. Skip properties with raw ABI generic type params (τ_0_0) in the property type,
        // UNLESS the parent is a generic type that supports static dispatch for T-typed properties.
        // Raw generic params from parent type generics are handled by the static dispatch protocol.
        if (propertyDecl.SwiftTypeSpec != null && WrapperValidation.ContainsRawGenericTypeParam(propertyDecl.SwiftTypeSpec))
        {
            // Allow if parent is generic and we passed the CanEmitGenericClassPropertyWrapper check above
            // (which already validated that the T-typed property can use static dispatch)
            if (!(accessorEnv.ParentDecl is TypeDecl genericTd && genericTd.IsGeneric))
                return WrapperEligibility.Reject("raw_generic_type_params");
        }

        return WrapperEligibility.Wrappable;
    }

    /// <summary>
    /// Returns a human-readable skip reason if the property wrapper would be rejected, or null if it
    /// passes all gates. Diagnostic shim over <see cref="EvaluateWrapperEligibility"/> — single source
    /// of truth for the predict/emit decision (Finding 12).
    /// </summary>
    public static string? GetRejectionReason(PropertyDecl propertyDecl, MethodEnvironment accessorEnv, AccessorDecl? accessor = null)
        => EvaluateWrapperEligibility(propertyDecl, accessorEnv, accessor).Reason;

    /// <summary>
    /// Why the getter of a closure-typed property cannot hand C# a closure it can call, or null when
    /// it can. A returned closure is called correctly only through its invoke thunk, and a property
    /// getter gets one only on the @_cdecl wrapper route, so the getter must clear both the thunk's
    /// shape contract and this emitter's eligibility gates. A getter that fails either is dropped
    /// (the setter, a callback path, is unaffected). PropertyHandler and MemberEmissionValidator both
    /// ask here so the emitted accessor set and the conformance check cannot disagree.
    /// </summary>
    public static string? GetClosureGetterRefusal(PropertyDecl propertyDecl, ClosureTypeSpec closure, ITypeDatabase typeDatabase, ClosureHandler closureHandler)
    {
        var thunkRefusal = ClosureEmitter.GetInvokeThunkRefusal(closure, closureHandler);
        if (thunkRefusal != null)
            return thunkRefusal;

        var getter = propertyDecl.Accessors.OfType<GetAccessorDecl>().FirstOrDefault();
        if (getter == null || getter.Method.ParentDecl == null)
            return null;

        var eligibility = EvaluateWrapperEligibility(propertyDecl, new MethodEnvironment(getter.Method, typeDatabase), getter);
        return eligibility.IsWrappable
            ? null
            : $"the getter has no @_cdecl wrapper to carry the invoke thunk ({eligibility.Reason})";
    }

    /// <summary>
    /// Gets the @_cdecl symbol name for a property accessor wrapper. Unambiguous names keep the
    /// <c>SBW_{Get|Set}_{module}_{type path}_{property}</c> spelling; see
    /// <see cref="TypeScopedWrapperSymbol"/> for when a hash suffix is added.
    /// </summary>
    /// <param name="typeName">The type's path inside its module, dotted for nested types.</param>
    /// <param name="disambiguator">See <see cref="TypeScopedWrapperSymbol.PropertyDisambiguator"/>.</param>
    /// <param name="spellingShared">See <see cref="TypeScopedWrapperSymbol.IsSpellingShared(PropertyDecl, bool)"/>.</param>
    public static string GetAccessorSymbolName(string moduleName, string typeName, string propertyName, bool isGetter,
        string? disambiguator = null, bool spellingShared = false)
        => TypeScopedWrapperSymbol.Build(isGetter ? "SBW_Get" : "SBW_Set", moduleName, typeName, propertyName, disambiguator, spellingShared);

    /// <summary>
    /// Emits a @_cdecl Swift wrapper for a property getter.
    /// </summary>
    public static void EmitSwiftGetterWrapper(
        SwiftWriter swiftWriter,
        PropertyDecl propertyDecl,
        string symbolName,
        MethodEnvironment env,
        ModuleEmissionContext? ctx = null)
    {
        ctx ??= ModuleEmissionContext.CreateImplicitFallback();

        // property getters live in the property bucket; no
        // method/constructor/subscript emitter ever registers a getter mangled name.
        // Swift mangles property accessors with a distinct accessor-kind discriminator,
        // so the symbol is unique per property and the per-kind dedup gate is
        // collision-safe without routing through the structural-identity registry.
        // Attribute on the accessor axis: the getter and setter are two separate wrapper
        // artifacts of one property, so an accessor-less id would give both the same
        // ArtifactId and lose which half a symbol-level failure actually belongs to.
        if (!ctx.TryAddPropertyWrapperSymbol(symbolName, DeclIdFactory.ForProperty(propertyDecl, AccessorKind.Getter)))
            return; // Already emitted

        var parentTypeDecl = env.ParentDecl as TypeDecl;
        if (parentTypeDecl?.SwiftTypeName == null) return;
        var moduleQualifiedName = parentTypeDecl.SwiftTypeName.ModuleQualifiedName;
        var moduleName = parentTypeDecl.SwiftTypeName.Module;
        var propertySwiftType = ExistentialBypassEmitter.RenderSwiftTypeSpec(propertyDecl.SwiftTypeSpec);
        bool isClass = env.ParentDecl is ClassDecl;
        bool isStatic = propertyDecl.IsStatic;
        // LocalizedStringResource projects to a C# string and rides the SBW_Utf8Slice property
        // path; broaden locally rather than touching WitnessDispatchEmitter.IsStringType so the
        // resilient type stays out of witness/protocol dispatch (where it remains gate-dropped).
        bool isLsr = MarshallingHelpers.IsLocalizedStringResource(propertyDecl.SwiftTypeSpec);
        bool isString = WitnessDispatchEmitter.IsStringType(propertyDecl.SwiftTypeSpec) || isLsr;
        bool isNonCopyableParent = !isClass && !isStatic && WrapperValidation.IsNonCopyableStructParent(env.ParentDecl);

        // Ensure SBW_Utf8Slice infrastructure is emitted for string properties
        if (isString)
        {
            Utf8SliceEmitter.EmitIfNeeded(swiftWriter, ctx);
            Utf8SliceEmitter.EmitFreeIfNeeded(swiftWriter, moduleName, ctx);
        }

        // Check if return needs indirect result (non-frozen struct/complex enum)
        var (returnMapping, needsResultPtr) = GetCdeclReturnMapping(propertyDecl.SwiftTypeSpec, env.TypeDatabase);

        // Build parameter list — phase ordering from CdeclSignatureContract.
        // ResultPtr is handled outside the loop using the emitter's own needsResultPtr logic.
        var swiftParams = new List<string>();
        bool isGenericParent = WrapperValidation.IsGenericParent(env.ParentDecl);
        bool isGenericClassParent = MethodWrapperEmitter.IsGenericClassParent(env.ParentDecl);

        // Check if property type references a generic type parameter
        bool propertyReferencesT = false;
        if (isGenericParent && parentTypeDecl != null)
        {
            var genericParamNames = parentTypeDecl.GenericParameters
                .Select(p => p.TypeName)
                .ToHashSet();
            propertyReferencesT = WrapperValidation.TypeSpecReferencesGenericParam(propertyDecl.SwiftTypeSpec, genericParamNames);
        }

        // A return whose type mentions the parent's T has no layout the @_cdecl signature can
        // name, so it goes out through a caller-provided result buffer instead of by value.
        //
        // The one exception is a class carrier: `Box<T>`, `KeyPath<T, V>` and friends are a
        // single retained object pointer on the wire no matter what T is, so the by-value
        // convention Classify already chose stays correct. Forcing a buffer on them would also
        // disagree with the managed side, which derives its P/Invoke shape from the same
        // classification and never learns about this override — the C# would declare an
        // IntPtr-returning import while Swift emitted a void function taking a result pointer,
        // and every argument would land one slot to the left. Both sides compile; the call
        // corrupts at runtime.
        if (propertyReferencesT && !needsResultPtr
            && returnMapping.Kind != CdeclReturnKind.ClassPointer
            && returnMapping.Kind != CdeclReturnKind.OptionalClassPointer
            && returnMapping.Kind != CdeclReturnKind.OptionalErrorPointer)
        {
            needsResultPtr = true;
        }

        // Track whether this is a decomposed Optional getter (separate resultPtr + hasValuePtr).
        // Optional<any Error> is the one protocol existential with a one-word nullable pointer
        // representation, so its dedicated direct-return mapping must bypass this generic
        // existential strategy. Otherwise the signature omits resultPtr while the body still
        // writes resultPtr/hasValuePtr and the wrapper is stripped by swiftc.
        bool isDecomposedOptionalGetter = returnMapping.Kind != CdeclReturnKind.OptionalErrorPointer &&
            OptionalMarshalClassifier.IsDecomposed(propertyDecl.SwiftTypeSpec, env.TypeDatabase);

        // A struct getter spelled `mutating get` reads through the caller's storage, not a copy:
        // the increment a memoized property performs on each read IS the property's meaning, and
        // the direct CallConvSwift arm this wrapper replaces hands `self` over inout. So self
        // arrives as a mutable pointer and the read goes through it — the same through-pointer
        // shape the setter and mutating-method wrappers already use.
        // The ABI digester drops `mutating` from accessors, so the trigger widens to "settable
        // struct property": a non-frozen struct reads through `_modify` and needs mutable self
        // even when the getter is not spelled `mutating`. Widening only costs a pointer type.
        bool hasGetMutating = !isClass
            && propertyDecl.Accessors
                .OfType<GetAccessorDecl>()
                .FirstOrDefault()?.Method.IsMutating == true;
        bool hasSetterOnStruct = !isClass
            && propertyDecl.Accessors.OfType<SetAccessorDecl>().Any();
        bool isMutatingGetter = hasGetMutating || hasSetterOnStruct;

        if (needsResultPtr)
        {
            swiftParams.Add("_ resultPtr: Swift.UnsafeMutableRawPointer");
        }

        // Decomposed Optional getter: add hasValuePtr after resultPtr
        if (isDecomposedOptionalGetter)
        {
            swiftParams.Add("_ hasValuePtr: Swift.UnsafeMutableRawPointer");
        }

        var order = CdeclSignatureContract.DetermineParameterOrder(env,
            overrideNeedsResultPtr: needsResultPtr, overrideNeedsSelf: !isStatic);
        foreach (var phase in order.Phases)
        {
            switch (phase)
            {
                case CdeclPhase.ResultPtr:
                    break; // Already handled above
                case CdeclPhase.ErrorOut:
                    // `get throws`. The C# side declares the matching `out IntPtr errorPtr`
                    // (PInvokeEmitter.HandleSwiftError's @_cdecl branch); the contract places it
                    // last for accessors, so both lists walk the phases rather than hardcode it.
                    swiftParams.Add("_ errorOut: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>");
                    break;
                case CdeclPhase.Self:
                    if (isClass || isMutatingGetter)
                        swiftParams.Add($"_ self_: Swift.UnsafeMutableRawPointer");
                    else
                        swiftParams.Add($"_ self_: Swift.UnsafeRawPointer");
                    break;
                case CdeclPhase.Metadata:
                    if (isGenericParent && parentTypeDecl != null)
                    {
                        for (int i = 0; i < parentTypeDecl.GenericParameters.Count; i++)
                        {
                            swiftParams.Add($"_ _metadata{i}: Swift.UnsafeRawPointer");
                        }
                        // C# side (HandleProtocolConformance) emits PWT pointers for resolvable
                        // protocol constraints on the parent's generic parameters. The wrapper
                        // must absorb them here even when the body doesn't use them, otherwise the
                        // PWT pointer slides into the self_ slot and the as!-cast crashes
                        // walking garbage in the Swift runtime's conformance hash table.
                        int pwtCount = MetatypeHelperEmitter.GetResolvablePwtParameterCount(parentTypeDecl, env.TypeDatabase);
                        for (int i = 0; i < pwtCount; i++)
                        {
                            swiftParams.Add($"_ _pwt{i}: Swift.UnsafeRawPointer");
                        }
                    }
                    break;
            }
        }

        var swiftParamString = string.Join(", ", swiftParams);

        // Return clause
        string returnClause = needsResultPtr ? "" : $" -> {returnMapping.CdeclReturnType}";

        var swiftFuncName = $"_sbw_get_{propertyDecl.Name}_{EmitterUtility.DeterministicHash8(symbolName)}";

        // Closed static factory shape — a static property on a generic type whose return
        // type is a fully closed bound generic of the parent (e.g.
        // `PatBoundedStatsQuery<T>.presetA : PatBoundedStatsQuery<StatPayloadA>`). The
        // accessor doesn't depend on the receiver's open T, so we emit a parameter-free
        // @_cdecl wrapper that source-calls the closed instantiation directly. The Swift
        // compiler resolves all metadata + PWTs at the hard-coded T'.
        if (isStatic && parentTypeDecl != null &&
            ClosedStaticFactoryGate.IsClosedStaticFactoryAccessor(propertyDecl))
        {
            EmitClosedStaticFactoryGetterWrapper(swiftWriter, propertyDecl, symbolName, env, moduleQualifiedName);
            return;
        }

        // Determine which generic dispatch pattern to use for the getter.
        // needsStaticGetterDispatch: generic struct OR generic class with T-typed property
        // (T-typed properties can't use the instance protocol pattern because the property type
        // is a generic param that's only available inside the conforming extension body)
        bool needsStaticGetterDispatch = WrapperValidation.NeedsGenericDispatch(
            env, MemberKind.Property, propertyDecl);

        // For generic types needing static dispatch, delegate to specialized emitter
        if (needsStaticGetterDispatch)
        {
            EmitGenericStaticGetterWrapper(swiftWriter, propertyDecl, symbolName, env, ctx,
                parentTypeDecl!, moduleQualifiedName, isClass, isStatic, isString, needsResultPtr,
                propertyReferencesT, returnMapping);
            return;
        }

        // For generic parent class types with concrete property, emit protocol + conformance for type erasure
        string? protocolName = null;
        if (isGenericClassParent)
        {
            protocolName = EmitGetterProtocolAndConformance(
                swiftWriter, propertyDecl, symbolName, moduleQualifiedName, parentTypeDecl!);
        }

        WriteGetter(swiftWriter, symbolName, swiftFuncName, twinCallee: null);

        // A getter a C# subclass can override also gets a copy for the bridge: the same function
        // calling the bridge's `super` requirement, which a C# override's base call reaches.
        if (isClass && !isStatic && !isGenericClassParent && !isLsr && !isNonCopyableParent && !isMutatingGetter
            && !env.MethodDecl.Throws
            && ClassOverrideBridge.TryGetSuperRoute(swiftWriter, env, ctx, symbolName) is { } superRoute)
        {
            ClassOverrideBridge.RecordTwin(ctx, env.MethodDecl, symbolName, superRoute, twinWriter =>
                WriteGetter(twinWriter, superRoute.EntryPoint,
                    $"_sbw_get_{propertyDecl.Name}_{EmitterUtility.DeterministicHash8(superRoute.EntryPoint)}",
                    superRoute.Callee("obj")));
        }

        // NOTE: Invoke thunk for closure property returns is emitted by PropertyHandler.EmitPropertyClosureInvokeThunkIfNeeded()
        // after calling this method. Do NOT emit it here to avoid duplicate @_cdecl symbols.

        void WriteGetter(SwiftWriter swiftWriter, string symbolName, string swiftFuncName, string? twinCallee)
        {
            // Emit the @_cdecl function
            swiftWriter.WriteLine();
            swiftWriter.WriteLines($$"""
                // Property getter @_cdecl wrapper for {{moduleQualifiedName}}.{{propertyDecl.Name}}.
                // Routes through C calling convention to avoid CallConvSwift crash on NativeAOT.
                """);

            // Add @MainActor when wrapping @MainActor-isolated properties.
            bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(
                env.ParentDecl, propertyDecl.IsMainActorIsolated, propertyDecl.IsNonisolated);
            WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, symbolName, needsMainActor,
                WrapperEmitterHelpers.MergeAvailability(propertyDecl.AvailabilityAnnotations, env.ParentDecl));
            swiftWriter.WriteLine($"public func {swiftFuncName}({swiftParamString}){returnClause} {{");
            swiftWriter.Indent++;

            // Reconstruct self. A mutating getter reads straight through the self pointer, so it
            // binds no `obj` at all (see isMutatingGetter above); a noncopyable parent does the same
            // because it cannot be copied into a binding. The generic-class-parent route casts to a
            // protocol existential, which is a reference and writes back on its own.
            bool readsSelfThroughPointer = isMutatingGetter && !isNonCopyableParent;
            if (!isStatic)
            {
                if (isGenericClassParent && protocolName != null)
                {
                    SelfReconstructionEmitter.EmitProtocolCast(swiftWriter, protocolName);
                }
                else if (!readsSelfThroughPointer)
                {
                    EmitSelfReconstruction(swiftWriter, isClass, moduleQualifiedName, isNonCopyableParent);
                }
            }

            // Get property value
            // For noncopyable types, use inline pointer borrow instead of obj (no let binding = no copy)
            string propAccess;
            if (isStatic)
                propAccess = $"{moduleQualifiedName}.{NameProvider.ParserNameToSwift(propertyDecl)}";
            else if (isNonCopyableParent || readsSelfThroughPointer)
                propAccess = $"self_.assumingMemoryBound(to: {moduleQualifiedName}.self).pointee.{NameProvider.ParserNameToSwift(propertyDecl)}";
            else
                propAccess = twinCallee != null
                    ? $"{twinCallee}()"
                    : $"obj.{NameProvider.ParserNameToSwift(propertyDecl)}";

            // `get throws`: reading the property is a throwing expression, and the whole read +
            // return has to sit inside a do/catch that hands the error back through errorOut. Every
            // branch below consumes propAccess as an expression, so the `try` rides along with it.
            bool getterThrows = env.MethodDecl.Throws;
            if (getterThrows)
            {
                propAccess = $"try {propAccess}";
                ThrowingWrapperErrorContractEmitter.EmitInitialization(swiftWriter);
                swiftWriter.WriteLine("do {");
                swiftWriter.Indent++;
            }

            // Emit return based on type category
            if (isString)
            {
                // LocalizedStringResource getter: resolve the resource to a String (iOS 16+) before
                // it rides the SBW_Utf8Slice path.
                EmitStringGetterBody(swiftWriter, isLsr ? $"Swift.String(localized: {propAccess})" : propAccess);
            }
            else if (isDecomposedOptionalGetter)
            {
                // Decomposed Optional getter: write inner payload to resultPtr, hasValue flag to hasValuePtr.
                // Avoids initializeMemory(as: Optional<T>.self) which uses VWT InitializeWithCopy — crashes Mono
                // for complex enum / non-frozen struct payloads.
                var innerSpec = ((NamedTypeSpec)propertyDecl.SwiftTypeSpec).GenericParameters[0];
                var innerSwiftType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(innerSpec);
                // Protocol existential metatypes need "any" prefix and parentheses: (any Protocol).self.
                // Inner may be ProtocolListTypeSpec (rendered with "any" by bypass emitter) or
                // NamedTypeSpec for a protocol (needs "any" added manually).
                bool isExistentialInner = innerSwiftType.StartsWith("any ") ||
                    innerSpec is ProtocolListTypeSpec ||
                    (env.TypeDatabase.TryGetTypeRecord(innerSpec, out var innerTR) &&
                     (innerTR.Kind == TypeRecordKind.Protocol || innerTR.Kind == TypeRecordKind.Existential));
                var innerMetatype = isExistentialInner
                    ? (innerSwiftType.StartsWith("any ") ? $"({innerSwiftType}).self" : $"(any {innerSwiftType}).self")
                    : $"{innerSwiftType}.self";
                swiftWriter.WriteLine($"let result = {propAccess}");
                swiftWriter.WriteLines($$"""
                    if let value = result {
                        resultPtr.initializeMemory(as: {{innerMetatype}}, repeating: value, count: 1)
                        {{OptionalMarshalClassifier.SwiftWriteHasValue("hasValuePtr", true)}}
                    } else {
                        {{OptionalMarshalClassifier.SwiftWriteHasValue("hasValuePtr", false)}}
                    }
                    """);
            }
            else if (needsResultPtr)
            {
                // Optional<BlittablePrimitive>: write value and tag byte separately to avoid
                // initializeMemory(as: Optional<Int32>.self) which produces incorrect tag bytes
                // on some runtimes (the tag byte for None reads as 0 instead of 1).
                if (WrapperValidation.IsOptionalType(propertyDecl.SwiftTypeSpec) &&
                    propertyDecl.SwiftTypeSpec is NamedTypeSpec optNts && optNts.GenericParameters.Count == 1 &&
                    optNts.GenericParameters[0] is NamedTypeSpec innerNts &&
                    CdeclParamMapper.IsBlittablePrimitiveSwiftType(innerNts.Name))
                {
                    var rawType = CdeclParamMapper.GetSwiftRawValueType(innerNts.Name);
                    var tagOffset = OptionalMarshalClassifier.GetSwiftTagByteOffsetString(innerNts.Name) ?? "8";
                    swiftWriter.WriteLine($"let result = {propAccess}");
                    swiftWriter.WriteLines($$"""
                        let tagPtr = resultPtr.assumingMemoryBound(to: Swift.UInt8.self).advanced(by: {{tagOffset}})
                        if let val = result {
                            resultPtr.assumingMemoryBound(to: {{rawType}}.self).pointee = val
                            tagPtr.pointee = 0
                        } else {
                            tagPtr.pointee = 1
                        }
                        """);
                }
                else
                {
                    // Non-frozen struct, complex enum, or Optional<closure>: write to result buffer
                    var qualifiedPropertyType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(propertyDecl.SwiftTypeSpec);
                    // Strip @escaping/@Sendable — parameter attributes, not valid in metatype position.
                    // No-op for non-closure types.
                    qualifiedPropertyType = qualifiedPropertyType.Replace("@escaping ", "").Replace("@Sendable ", "");
                    // Closure types and existential types need parentheses before .self:
                    // () -> FinalCounter.self is parsed as () -> (FinalCounter.self) — invalid.
                    // (any Protocol).self prevents .self from binding to only the last protocol.
                    bool needsParens = qualifiedPropertyType.StartsWith("any ") ||
                                       propertyDecl.SwiftTypeSpec is ClosureTypeSpec;
                    var metatype = needsParens ? $"({qualifiedPropertyType}).self" : $"{qualifiedPropertyType}.self";
                    swiftWriter.WriteLine($"let result = {propAccess}");
                    swiftWriter.WriteLine($"resultPtr.initializeMemory(as: {metatype}, repeating: result, count: 1)");
                }
            }
            else
            {
                EmitDirectGetterReturn(swiftWriter, propAccess, propertyDecl.SwiftTypeSpec, env.TypeDatabase, returnMapping);
            }

            if (getterThrows)
            {
                swiftWriter.Indent--;
                swiftWriter.WriteLines("""
                    } catch {
                        errorOut.pointee = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()
                    """);
                // A getter that writes its value through resultPtr returns Void, so the catch block
                // falls off the end. A direct-return getter needs a sentinel of the declared @_cdecl
                // return type; managed code never reads it, because errorPtr came back non-null.
                if (!needsResultPtr)
                    CdeclReturnRenderer.WriteErrorSentinel(swiftWriter, returnMapping);
                swiftWriter.WriteLine("}");
            }

            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
        }
    }

    /// <summary>
    /// Emits a @_cdecl Swift wrapper for a property setter.
    /// Parameter order: [resultPtr if needed], newValue params, self (matches C# P/Invoke layout).
    /// </summary>
    public static void EmitSwiftSetterWrapper(
        SwiftWriter swiftWriter,
        PropertyDecl propertyDecl,
        string symbolName,
        MethodEnvironment env,
        ModuleEmissionContext? ctx = null)
    {
        ctx ??= ModuleEmissionContext.CreateImplicitFallback();

        // property setters share the property bucket with getters but
        // Swift's accessor mangling distinguishes setter from getter at the symbol level, so
        // the symbol is unique per (property, accessor-kind). No method/constructor/subscript
        // emitter ever registers symbols here; the per-kind dedup gate is collision-safe.
        // Attributed on the accessor axis for the same reason the getter is — the two
        // accessors are distinct wrapper artifacts of one property.
        if (!ctx.TryAddPropertyWrapperSymbol(symbolName, DeclIdFactory.ForProperty(propertyDecl, AccessorKind.Setter)))
            return; // Already emitted

        var parentTypeDecl = env.ParentDecl as TypeDecl;
        if (parentTypeDecl?.SwiftTypeName == null) return;
        var moduleQualifiedName = parentTypeDecl.SwiftTypeName.ModuleQualifiedName;
        var moduleName = parentTypeDecl.SwiftTypeName.Module;
        bool isClass = env.ParentDecl is ClassDecl;
        bool isStatic = propertyDecl.IsStatic;
        // LocalizedStringResource projects to a C# string and rides the SBW_Utf8Slice setter path;
        // broaden locally (see getter) so the resilient type stays out of witness/protocol dispatch.
        bool isLsr = MarshallingHelpers.IsLocalizedStringResource(propertyDecl.SwiftTypeSpec);
        bool isString = WitnessDispatchEmitter.IsStringType(propertyDecl.SwiftTypeSpec) || isLsr;

        // Build parameter list — phase ordering from CdeclSignatureContract.
        var swiftParams = new List<string>();
        var reconstructionLines = new List<string>();
        bool isGenericParent = WrapperValidation.IsGenericParent(env.ParentDecl);
        bool isGenericClassParent = MethodWrapperEmitter.IsGenericClassParent(env.ParentDecl);

        // Check if property type references T
        bool propertyReferencesT = false;
        if (isGenericParent && parentTypeDecl != null)
        {
            var genericParamNames = parentTypeDecl.GenericParameters
                .Select(p => p.TypeName)
                .ToHashSet();
            propertyReferencesT = WrapperValidation.TypeSpecReferencesGenericParam(propertyDecl.SwiftTypeSpec, genericParamNames);
        }

        bool needsStaticSetterDispatch = WrapperValidation.NeedsGenericDispatch(
            env, MemberKind.Property, propertyDecl);

        // For generic static dispatch setters, delegate to specialized emitter
        if (needsStaticSetterDispatch)
        {
            EmitGenericStaticSetterWrapper(swiftWriter, propertyDecl, symbolName, env, ctx,
                parentTypeDecl!, moduleQualifiedName, isClass, isStatic, isString, propertyReferencesT);
            return;
        }

        string? cdeclCallArgValueExpr = null;
        var order = CdeclSignatureContract.DetermineParameterOrder(env,
            overrideNeedsResultPtr: false, overrideHasArguments: true, overrideNeedsSelf: !isStatic);
        foreach (var phase in order.Phases)
        {
            switch (phase)
            {
                case CdeclPhase.Arguments:
                    // NewValue parameter(s)
                    if (isString)
                    {
                        swiftParams.Add("_ utf8Ptr: Swift.UnsafePointer<Swift.UInt8>");
                        swiftParams.Add("_ utf8Len: Swift.Int");
                        reconstructionLines.Add("let newValue = Swift.String(bytes: Swift.UnsafeBufferPointer(start: utf8Ptr, count: utf8Len), encoding: .utf8)!");
                    }
                    else if (OptionalMarshalClassifier.IsDecomposed(propertyDecl.SwiftTypeSpec, env.TypeDatabase))
                    {
                        // Decomposed Optional setter: pass raw inner payload + hasValue flag separately.
                        // Swift reconstructs Optional<T> from these, avoiding C#-side VWT operations.
                        var innerSpec = ((NamedTypeSpec)propertyDecl.SwiftTypeSpec).GenericParameters[0];
                        var innerSwiftType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(innerSpec);
                        swiftParams.Add("_ newValue: Swift.UnsafeRawPointer");
                        swiftParams.Add($"_ {OptionalMarshalClassifier.SwiftHasValueParam}: {OptionalMarshalClassifier.SwiftHasValueType}");
                        reconstructionLines.Add(OptionalMarshalClassifier.SwiftReconstructOptional(
                            OptionalMarshalClassifier.SwiftHasValueParam, "newValue", innerSwiftType, "newValueVal"));
                    }
                    else if (WrapperValidation.PropertyTypeIsClosureOrOptionalClosure(propertyDecl.SwiftTypeSpec))
                    {
                        // Stored closure setter: accept funcPtr + context and adapt to a Swift
                        // closure. Direct and Optional property closures both escape because the
                        // setter stores them beyond this call, so both capture an _SBClosureCtx
                        // owner box. Only Optional permits a nil function pointer.
                        bool isOptionalClosure = env.ClosureHandler.IsOptionalClosure(propertyDecl.SwiftTypeSpec);
                        var closureSpec = env.ClosureHandler.GetClosureTypeSpec(propertyDecl.SwiftTypeSpec)!;
                        swiftParams.Add("_ newValueFuncPtr: Swift.UnsafeMutableRawPointer?");
                        swiftParams.Add("_ newValueContext: Swift.UnsafeMutableRawPointer?");

                        ClosureContextHelperEmitter.EmitIfNeeded(swiftWriter, ctx);
                        var adapterLines = ClosureEmitter.GetSwiftClosureAdapterCode(
                            "newValue", closureSpec, env.ClosureHandler, isOptional: isOptionalClosure, isEscaping: true,
                            swiftWriter: swiftWriter, ctx: ctx,
                            moduleName: propertyDecl.ModuleDecl?.Name ?? "SwiftBindings");
                        reconstructionLines.AddRange(adapterLines);
                        cdeclCallArgValueExpr = "_adapted_newValue";
                    }
                    else
                    {
                        var newValueArg = new ArgumentDecl
                        {
                            SwiftTypeSpec = propertyDecl.SwiftTypeSpec,
                            Name = "newValue",
                            PrivateName = "newValue",
                            IsInOut = false,
                            IsGeneric = false,
                            ParentDecl = null,
                            ModuleDecl = null
                        };
                        // omitLabels: false — property setters always need .load(as:) reconstruction
                        // for large Optionals. omitLabels: true would trigger ShouldWidenParam bypass.
                        // escapeReservedCollision: false — `newValue` IS the injected setter synthetic
                        // (referenced by bare name in the body below), not a colliding user binding.
                        var (cdeclParam, reconstruction, callArgExpr) = CdeclParamMapper.Map(
                            newValueArg, "newValue", env, omitLabels: false, escapeReservedCollision: false);
                        swiftParams.Add(cdeclParam);
                        if (reconstruction != null)
                        {
                            reconstructionLines.Add(reconstruction);
                            // Strip any leading "argLabel: " from callArgExpr — property setters
                            // just need the value expression (e.g., "newValueOpt"), not "label: newValueOpt".
                            var colonIdx = callArgExpr.IndexOf(':');
                            cdeclCallArgValueExpr = colonIdx >= 0 ? callArgExpr[(colonIdx + 2)..] : callArgExpr;
                        }
                    }
                    break;

                case CdeclPhase.Metadata:
                    if (isGenericClassParent && parentTypeDecl != null)
                    {
                        for (int i = 0; i < parentTypeDecl.GenericParameters.Count; i++)
                        {
                            swiftParams.Add($"_ _metadata{i}: Swift.UnsafeRawPointer");
                        }
                        // C# side (HandleProtocolConformance) emits PWT pointers for resolvable
                        // protocol constraints on the parent's generic parameters. The wrapper
                        // must absorb them here even when the body doesn't use them, otherwise the
                        // PWT pointer slides into the self_ slot and the wrapper writes through
                        // a garbage pointer.
                        int pwtCount = MetatypeHelperEmitter.GetResolvablePwtParameterCount(parentTypeDecl, env.TypeDatabase);
                        for (int i = 0; i < pwtCount; i++)
                        {
                            swiftParams.Add($"_ _pwt{i}: Swift.UnsafeRawPointer");
                        }
                    }
                    break;

                case CdeclPhase.ErrorOut:
                    // Swift has no throwing setter today, so this arm is unreachable. It exists so
                    // that if one ever parses as throwing, the parameter is DECLARED rather than
                    // silently dropped — a dropped slot would leave the C# P/Invoke one argument
                    // wider than the wrapper and shift every register.
                    swiftParams.Add("_ errorOut: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>");
                    break;

                case CdeclPhase.Self:
                    // Both class and struct setters use mutable self
                    swiftParams.Add($"_ self_: Swift.UnsafeMutableRawPointer");
                    break;
            }
        }

        var swiftParamString = string.Join(", ", swiftParams);
        var swiftFuncName = $"_sbw_set_{propertyDecl.Name}_{EmitterUtility.DeterministicHash8(symbolName)}";

        // For generic parent class types, emit protocol + conformance for type erasure
        string? protocolName = null;
        if (isGenericClassParent)
        {
            protocolName = EmitSetterProtocolAndConformance(
                swiftWriter, propertyDecl, symbolName, moduleQualifiedName, parentTypeDecl!);
        }

        WriteSetter(swiftWriter, symbolName, swiftFuncName, twinCallee: null);

        // A setter a C# subclass can override also gets a copy for the bridge: the same function
        // calling the bridge's `super` requirement, which a C# override's base call reaches.
        if (isClass && !isStatic && !isGenericClassParent && !isLsr
            && ClassOverrideBridge.TryGetSuperRoute(swiftWriter, env, ctx, symbolName) is { } superRoute)
        {
            ClassOverrideBridge.RecordTwin(ctx, env.MethodDecl, symbolName, superRoute, twinWriter =>
                WriteSetter(twinWriter, superRoute.EntryPoint,
                    $"_sbw_set_{propertyDecl.Name}_{EmitterUtility.DeterministicHash8(superRoute.EntryPoint)}",
                    superRoute.Callee("obj")));
        }

        void WriteSetter(SwiftWriter swiftWriter, string symbolName, string swiftFuncName, string? twinCallee)
        {
            // Emit the @_cdecl function
            swiftWriter.WriteLine();
            swiftWriter.WriteLines($$"""
                // Property setter @_cdecl wrapper for {{moduleQualifiedName}}.{{propertyDecl.Name}}.
                // Routes through C calling convention to avoid CallConvSwift crash on NativeAOT.
                """);

            // Add @MainActor when wrapping @MainActor-isolated properties.
            bool needsMainActorSetter = WrapperValidation.NeedsMainActorAnnotation(
                env.ParentDecl, propertyDecl.IsMainActorIsolated, propertyDecl.IsNonisolated);
            // Prefer the setter-specific availability list when the ABI JSON tightens the
            // setter above the property level (e.g. WorkoutKit.PowerThresholdAlert.metric
            // setter is iOS 17.4 while the getter is iOS 17.0). Falls back to the property
            // availability when the setter has no extra restrictions.
            var setterAvailForWrapper = propertyDecl.SetterAvailabilityAnnotations is { Count: > 0 }
                ? propertyDecl.SetterAvailabilityAnnotations
                : propertyDecl.AvailabilityAnnotations;
            WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, symbolName, needsMainActorSetter,
                WrapperEmitterHelpers.MergeAvailability(setterAvailForWrapper, env.ParentDecl));
            swiftWriter.WriteLine($"public func {swiftFuncName}({swiftParamString}) {{");
            swiftWriter.Indent++;

            // Emit reconstruction lines
            foreach (var line in reconstructionLines)
            {
                swiftWriter.WriteLine(line);
            }

            // Get the value expression (may be reconstructed with suffix "Val" or "Opt" depending on path)
            // LocalizedStringResource setter: wrap the reconstructed String back into a resource (iOS 16+).
            string valueExpr = isLsr ? "Foundation.LocalizedStringResource(stringLiteral: newValue)" :
                isString ? "newValue" :
                (cdeclCallArgValueExpr ?? (reconstructionLines.Count > 0 ? "newValueVal" : "newValue"));

            // Emit assignment
            if (isStatic)
            {
                swiftWriter.WriteLine($"{moduleQualifiedName}.{NameProvider.ParserNameToSwift(propertyDecl)} = {valueExpr}");
            }
            else if (isGenericClassParent && protocolName != null)
            {
                // Generic class: use protocol-based type erasure
                SelfReconstructionEmitter.EmitProtocolCast(swiftWriter, protocolName, isMutable: true);
                swiftWriter.WriteLine($"obj.{NameProvider.ParserNameToSwift(propertyDecl)} = {valueExpr}");
            }
            else if (isClass)
            {
                // Class: reconstruct from Unmanaged, assign property
                swiftWriter.WriteLine($"let obj = Swift.Unmanaged<{moduleQualifiedName}>.fromOpaque(self_).takeUnretainedValue()");
                swiftWriter.WriteLine(twinCallee != null
                    ? $"{twinCallee}({valueExpr})"
                    : $"obj.{NameProvider.ParserNameToSwift(propertyDecl)} = {valueExpr}");
            }
            else
            {
                // Struct: mutate through pointer
                swiftWriter.WriteLine($"self_.assumingMemoryBound(to: {moduleQualifiedName}.self).pointee.{NameProvider.ParserNameToSwift(propertyDecl)} = {valueExpr}");
            }

            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
        }
    }

    /// <summary>
    /// Maps a property type to its @_cdecl-compatible return type and whether it needs a result pointer.
    /// Delegates to <see cref="CdeclReturnMapping.Classify"/>.
    /// </summary>
    internal static (CdeclReturnMapping mapping, bool needsResultPtr) GetCdeclReturnMapping(
        TypeSpec typeSpec, ITypeDatabase typeDatabase)
        => CdeclReturnMapping.Classify(typeSpec, typeDatabase);

    /// <summary>
    /// Emits the self reconstruction line for the getter/setter body.
    /// Delegates to <see cref="SelfReconstructionEmitter.Emit"/>.
    /// </summary>
    private static void EmitSelfReconstruction(SwiftWriter swiftWriter, bool isClass, string moduleQualifiedName, bool isNonCopyable = false)
    {
        SelfReconstructionEmitter.Emit(swiftWriter, isClass, isMutating: false, moduleQualifiedName, isNonCopyable);
    }

    /// <summary>
    /// Emits the string getter body using SBW_Utf8Slice pattern.
    /// Delegates to <see cref="StringReturnEmitter.EmitGetterBody"/>.
    /// </summary>
    private static void EmitStringGetterBody(SwiftWriter swiftWriter, string propAccess)
    {
        StringReturnEmitter.EmitGetterBody(swiftWriter, propAccess);
    }

    /// <summary>
    /// Emits the direct return for non-string, non-indirect-result getter returns.
    /// </summary>
    private static void EmitDirectGetterReturn(SwiftWriter swiftWriter, string propAccess,
        TypeSpec typeSpec, ITypeDatabase typeDatabase, CdeclReturnMapping mapping)
        => CdeclReturnRenderer.Write(swiftWriter, propAccess, typeSpec, typeDatabase, mapping, scalarParens: false);

    /// <summary>
    /// Checks if a parent decl is a non-copyable struct.
    /// </summary>
    private static bool IsNonCopyableStruct(BaseDecl? parentDecl)
        => WrapperValidation.IsNonCopyableStructParent(parentDecl);

    // ═══════════════════════════════════════════════════════════════════════
    // Generic parent class support — protocol-based type erasure
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Returns true when a property on a generic parent type can be wrapped via @_cdecl
    /// using protocol-based type erasure.
    /// </summary>
    internal static bool CanEmitGenericClassPropertyWrapper(
        PropertyDecl propertyDecl, TypeDecl parentTypeDecl, ITypeDatabase typeDatabase)
    {
        // Closed static factory: a static property whose return type is a fully closed bound
        // generic of the parent (e.g.
        // `PatBoundedStatsQuery<T>.presetA : PatBoundedStatsQuery<StatPayloadA>`) emits
        // a parameter-free @_cdecl wrapper that source-calls the closed instantiation.
        // No parent metadata or PWT threading required — the Swift compiler resolves
        // both at the hard-coded `T'`. See ClosedStaticFactoryGate.
        //
        // Every other static property takes the static-dispatch route below under the same shape
        // rules as an instance property. Swift passes a static accessor no receiver on a struct
        // or enum and the thick metatype on a class, while the direct P/Invoke passes the
        // parent's generic metadata as ordinary arguments; the wrapper rebuilds the metatype of
        // the caller's instantiation and reads `Self.name` on it, so Swift supplies whichever
        // convention the accessor actually has.
        if (propertyDecl.IsStatic && ClosedStaticFactoryGate.IsClosedStaticFactoryAccessor(propertyDecl))
            return true;

        // A property declared in a CONSTRAINED extension is invisible to the unconditional
        // conformance extension every generic-parent wrapper route emits, so ask that question
        // directly. Property constraints live on the accessors' own generic signatures — a
        // PropertyDecl carries none of its own.
        if (PropertyNarrowsParentGenericSignature(propertyDecl, parentTypeDecl))
            return false;

        // A static from an extension that pins a parent parameter to a concrete type is kept off
        // the static-dispatch route for the same reason as a pinned static method: `Self.name`
        // does not type-check in the unconditional conformance extension.
        if (propertyDecl.IsStatic && propertyDecl.Accessors.Any(a =>
                GenericDispatchEmitter.HasSameTypeConstraintOnParentGenericParam(a.Method, parentTypeDecl)))
            return false;

        // Check if property type references the parent's generic type parameters
        var genericParamNames = parentTypeDecl.GenericParameters
            .Select(p => p.TypeName)
            .ToHashSet();
        bool referencesT = MethodWrapperEmitter.TypeSpecReferencesGenericParam(propertyDecl.SwiftTypeSpec, genericParamNames);

        // Path 1: Generic class instance property with concrete type — existing protocol
        // dispatch through the receiver. A static has no receiver to cast, so it stays on the
        // static-dispatch route below.
        if (parentTypeDecl is ClassDecl && !referencesT && !propertyDecl.IsStatic)
            return true;

        // Everything below here is the STATIC-dispatch route, and it renders its accessor
        // parameters through CdeclParamMapper, which has no closure arm: a closure newValue
        // would fall through to UnsafeRawPointer reconstruction, which is not what a closure is
        // on the wire (it is a function pointer plus a context box). The non-generic wrapper
        // carries an Optional<closure> setter because it emits the funcPtr/context adapter by
        // hand; the static-dispatch wrapper does not, and a wrapper that mis-renders here is
        // worse than none — the member would be withdrawn at wrapper-compile, or bind to a
        // signature the managed side does not agree with. Declining leaves it on the direct
        // route, where the register-lowering gate judges it as it always has. The getter side
        // declines with it: nothing on this route has ever carried a closure, and admitting one
        // untested is the same bet in the other direction.
        if (WrapperValidation.PropertyTypeIsClosureOrOptionalClosure(propertyDecl.SwiftTypeSpec))
            return false;

        // Path 2: Generic struct/class with T-typed property — static protocol dispatch.
        // Only shapes the wrapper body can reconstruct are admitted; the rest keep the direct
        // route rather than emit a wrapper the Swift compile would reject.
        if (referencesT)
        {
            if (propertyDecl.SwiftTypeSpec is NamedTypeSpec named && genericParamNames.Contains(named.Name))
                return true; // Direct T property, can use static dispatch

            // Simply-parameterized shapes route through the @_cdecl static-dispatch wrapper.
            // Same shape the method-side gate accepts — both render the result via
            // initializeMemory(as: Type<T>.self) and avoid Mono Issue 1 (`!ji->async` with
            // 2+ type-metadata args) plus NativeAOT's multi-type-parameter generic SIGSEGV.
            // Narrowed to the two shapes with end-to-end runtime evidence:
            //   * Optional<T> — OptionalGenericHolder<Value>.stored (sim + device)
            //   * Array<T>    — MusicItemBag<Item>.items / IndexedSeries<Element>.items
            // Other shapes (Dictionary<K,T>, Pair<T,T>, custom generic structs) render
            // identically but lack end-to-end coverage, so they stay behind the gate until
            // a BindingTest proves the static-dispatch round-trip.
            if (parentTypeDecl is StructDecl
                && (GenericDispatchEmitter.IsOptionalOfParentGeneric(propertyDecl.SwiftTypeSpec, genericParamNames)
                    || GenericDispatchEmitter.IsArrayOfParentGeneric(propertyDecl.SwiftTypeSpec, genericParamNames)))
                return true;

            // Register-mode-only expansion proved by the generic value-property matrix:
            // Dictionary<String, T> and a frozen binary value container whose two arguments
            // are direct parent-generic slots. This is intentionally structural and narrow;
            // it does not turn arbitrary "contains T" compositions into wrapper candidates.
            if (parentTypeDecl is StructDecl &&
                (IsStringDictionaryOfParentGeneric(propertyDecl.SwiftTypeSpec, genericParamNames) ||
                 IsFrozenBinaryContainerOfParentGenerics(propertyDecl.SwiftTypeSpec, genericParamNames, typeDatabase)))
                return true;

            // KeyPath family rooted at a parent generic (PartialKeyPath<T>, KeyPath<T,V>,
            // WritableKeyPath<T,V>, ReferenceWritableKeyPath<T,V>). KeyPaths are Swift classes,
            // so the accessor returns the reference directly through CdeclReturnRenderer's
            // ClassPointer arm (`Unmanaged.passRetained(…).toOpaque()`) rather than copying a
            // value into a result buffer — the same carrier the non-generic property wrapper and
            // the generic static factory already use for this family. Accepted for both parent
            // kinds: the erasure is on `Self`, and the KeyPath's Root is the parent's own generic
            // parameter either way.
            if (GenericDispatchEmitter.IsKeyPathFamilyOfParentGeneric(propertyDecl.SwiftTypeSpec, genericParamNames))
                return true;

            return false; // Complex generic composition, deferred
        }

        // Concrete property type on a generic struct or enum — static protocol dispatch, the
        // same route the Collection-family conformers already took (their witnesses
        // `startIndex`/`endIndex`/`items` are declared on the type, never in a constrained
        // extension, which is why that carve-out existed). The constrained-extension question
        // is answered precisely at the top of this method, so the shape proxy that used to
        // stand in for it here — and the carve-out that clawed back its false refusals — are
        // both gone.
        //
        // Generic class with a concrete property type keeps using instance dispatch.
        return true;
    }

    private static bool IsStringDictionaryOfParentGeneric(TypeSpec typeSpec, HashSet<string> genericParamNames) =>
        typeSpec is NamedTypeSpec { Name: "Swift.Dictionary", GenericParameters.Count: 2 } dictionary &&
        dictionary.GenericParameters[0] is NamedTypeSpec { Name: "Swift.String" } &&
        dictionary.GenericParameters[1] is NamedTypeSpec value && genericParamNames.Contains(value.Name);

    private static bool IsFrozenBinaryContainerOfParentGenerics(
        TypeSpec typeSpec, HashSet<string> genericParamNames, ITypeDatabase typeDatabase)
    {
        if (typeSpec is not NamedTypeSpec { GenericParameters.Count: 2 } container ||
            container.GenericParameters[0] is not NamedTypeSpec first ||
            container.GenericParameters[1] is not NamedTypeSpec second ||
            !genericParamNames.Contains(first.Name) ||
            !genericParamNames.Contains(second.Name) ||
            !typeDatabase.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName(container.Name), out var record))
        {
            return false;
        }

        return record.Kind == TypeRecordKind.Struct && record.Flags.HasFlag(TypeRecordFlags.Frozen);
    }

    /// <summary>
    /// Returns whether a property on a generic frozen struct that projects as a C# value type
    /// has a proved explicit-pointer receiver route. The route is deliberately property-only:
    /// each accessor must qualify for the synchronous @_cdecl property wrapper, whose native
    /// signature takes <c>self</c> as an ordinary <c>IntPtr</c>. The managed accessor can then pin
    /// the fully constructed enclosing value (<c>Parent&lt;T...&gt;</c>) for the duration of the call.
    /// Methods and subscripts do not inherit this capability.
    /// </summary>
    internal static bool CanUsePinnedGenericValueReceiver(
        PropertyDecl propertyDecl, ITypeDatabase typeDatabase)
    {
        if (propertyDecl.IsStatic ||
            propertyDecl.ParentDecl is not StructDecl { IsGeneric: true } parentTypeDecl ||
            !ConcreteProtocolSpecializationEmitter.ParentProjectsAsValueStruct(parentTypeDecl, typeDatabase) ||
            propertyDecl.Accessors.Count == 0)
        {
            return false;
        }

        foreach (var accessor in propertyDecl.Accessors)
        {
            var accessorEnv = new MethodEnvironment(accessor.Method, typeDatabase);
            if (!EvaluateWrapperEligibility(propertyDecl, accessorEnv, accessor).IsWrappable)
                return false;
        }

        return true;
    }

    /// <summary>
    /// True when <paramref name="propertyDecl"/> constrains one of the parent type's generic
    /// parameters more tightly than the parent declares it. A PropertyDecl has no generic
    /// signature of its own, so the question is asked of every accessor: each carries the
    /// merged parent + extension signature it was declared under.
    /// </summary>
    private static bool PropertyNarrowsParentGenericSignature(
        PropertyDecl propertyDecl, TypeDecl parentTypeDecl)
        => propertyDecl.Accessors.Any(a =>
            GenericDispatchEmitter.MemberNarrowsParentGenericSignature(a.Method, parentTypeDecl));

    /// <summary>
    /// Emits a parameter-free @_cdecl getter wrapper for the closed-static-factory shape
    /// (e.g. <c>PatBoundedStatsQuery&lt;T&gt;.presetA : PatBoundedStatsQuery&lt;StatPayloadA&gt;</c>).
    /// The Swift body source-calls the closed instantiation directly so the Swift compiler
    /// resolves all parent metadata + PWTs at compile time. Wrapper signature is just
    /// <c>resultPtr: UnsafeMutableRawPointer</c>; the C# P/Invoke side passes only that.
    /// </summary>
    private static void EmitClosedStaticFactoryGetterWrapper(
        SwiftWriter swiftWriter,
        PropertyDecl propertyDecl,
        string symbolName,
        MethodEnvironment env,
        string moduleQualifiedName)
    {
        var hash = EmitterUtility.DeterministicHash8(symbolName);
        var swiftFuncName = $"_sbw_get_{propertyDecl.Name}_{hash}";

        // Closed return type rendered with module-qualified names so the generated Swift
        // disambiguates collisions with other imported modules (e.g.
        // "SwiftBindingsTestLib.PatBoundedStatsQuery<SwiftBindingsTestLib.StatPayloadA>").
        var closedReturnType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(propertyDecl.SwiftTypeSpec);

        swiftWriter.WriteLine();
        swiftWriter.WriteLines($$"""
            // Property getter @_cdecl wrapper for {{moduleQualifiedName}}.{{propertyDecl.Name}}
            // (closed static factory — return type is fully closed; no metadata/PWT threading).
            """);

        bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(
            env.ParentDecl, propertyDecl.IsMainActorIsolated, propertyDecl.IsNonisolated);
        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, symbolName, needsMainActor,
            WrapperEmitterHelpers.MergeAvailability(propertyDecl.AvailabilityAnnotations, env.ParentDecl));
        swiftWriter.WriteLine($"public func {swiftFuncName}(_ resultPtr: Swift.UnsafeMutableRawPointer) {{");
        swiftWriter.Indent++;
        // Source-level call to the closed instantiation. Swift compiler resolves the open T
        // metadata and any PWTs at compile time, so the wrapper takes no extra parameters.
        swiftWriter.WriteLine($"let result = {closedReturnType}.{NameProvider.ParserNameToSwift(propertyDecl)}");
        swiftWriter.WriteLine($"resultPtr.initializeMemory(as: {closedReturnType}.self, repeating: result, count: 1)");
        swiftWriter.Indent--;
        swiftWriter.WriteLine("}");
    }

    /// <summary>
    /// Emits a @_cdecl property getter wrapper using generic static dispatch.
    /// Used for generic struct parents and T-typed properties on generic class parents.
    /// </summary>
    private static void EmitGenericStaticGetterWrapper(
        SwiftWriter swiftWriter,
        PropertyDecl propertyDecl,
        string symbolName,
        MethodEnvironment env,
        ModuleEmissionContext ctx,
        TypeDecl parentTypeDecl,
        string moduleQualifiedName,
        bool isClass,
        bool isStatic,
        bool isString,
        bool needsResultPtr,
        bool propertyReferencesT,
        CdeclReturnMapping returnMapping)
    {
        var hash = EmitterUtility.DeterministicHash8(symbolName);
        var protocolName = $"_SBW_GSPG_{hash}";
        var getMethodName = $"_sbw_get_{hash}";
        var abiToSugaredName = WrapperValidation.GetAbiToSugaredNameMap(parentTypeDecl);
        var propertySwiftType = WrapperValidation.RenderSwiftTypeSpecWithSugaredNames(propertyDecl.SwiftTypeSpec, abiToSugaredName);

        // Build protocol static method params
        var protocolParams = new List<string>();
        var cdeclParams = new List<string>();
        var cdeclCallArgs = new List<string>();

        // Return transport can be narrower than the general Optional marshalling strategy:
        // Optional<any Error> is decomposed for setter inputs, but its cdecl getter adopts a
        // nullable owned error-box pointer. Keep this guard explicit even though result-buffer
        // writes are also gated by needsResultPtr, so a future getter consumer cannot observe
        // the contradictory decomposed classification.
        bool isDecomposedOptionalGetter = returnMapping.Kind != CdeclReturnKind.OptionalErrorPointer &&
            OptionalMarshalClassifier.IsDecomposed(propertyDecl.SwiftTypeSpec, env.TypeDatabase);

        if (needsResultPtr)
        {
            cdeclParams.Add("_ resultPtr: Swift.UnsafeMutableRawPointer");
            protocolParams.Add("resultPtr: Swift.UnsafeMutableRawPointer");
            cdeclCallArgs.Add("resultPtr: resultPtr");

            // Decomposed Optional getter: add hasValuePtr after resultPtr
            if (isDecomposedOptionalGetter)
            {
                cdeclParams.Add("_ hasValuePtr: Swift.UnsafeMutableRawPointer");
                protocolParams.Add("hasValuePtr: Swift.UnsafeMutableRawPointer");
                cdeclCallArgs.Add("hasValuePtr: hasValuePtr");
            }
        }

        // Metadata params come BEFORE self to match C# PInvokeSignatureBuilder ordering for @_cdecl property accessors
        for (int i = 0; i < parentTypeDecl.GenericParameters.Count; i++)
        {
            cdeclParams.Add($"_ _metadata{i}: Swift.UnsafeRawPointer");
        }

        // PWT params follow the helper context's complete ordered slot description. Static
        // interfaces and descriptor-resolved PAT/Self requirements occupy identical ABI slots.
        int getterPwtCount = MetatypeHelperEmitter.GetTotalPwtParameterCount(parentTypeDecl, env.TypeDatabase);
        for (int i = 0; i < getterPwtCount; i++)
        {
            cdeclParams.Add($"_ _pwt{i}: Swift.UnsafeRawPointer");
        }

        // A struct getter spelled `mutating get` reads through the caller's storage, not a copy:
        // the increment a memoized property performs on each read IS the property's meaning, and
        // the direct CallConvSwift arm this wrapper replaces hands `self` over inout. Binding a
        // local `var` here would compile and then silently drop that write. So self arrives as a
        // mutable pointer and the read goes through it, the same shape the setter wrapper below
        // and the mutating-method wrappers already use.
        // The ABI digester drops `mutating` from accessors, so the trigger widens to "settable
        // struct property": a non-frozen struct reads through `_modify` and needs mutable self
        // even when the getter is not spelled `mutating`. Widening only costs a pointer type.
        //
        // A static property has no receiver at all. The extension reads it as `Self.name` on the
        // metatype the @_cdecl rebuilt, which is the instantiation the caller's metadata selected,
        // and Swift supplies the static accessor's own convention — nothing for a struct or enum,
        // the thick metatype for a class.
        bool isMutatingGetter = !isStatic && !isClass
            && (propertyDecl.Accessors.OfType<GetAccessorDecl>().FirstOrDefault()?.Method.IsMutating == true
                || propertyDecl.Accessors.OfType<SetAccessorDecl>().Any());

        if (!isStatic)
        {
            if (isClass || isMutatingGetter)
                cdeclParams.Add("_ self_: Swift.UnsafeMutableRawPointer");
            else
                cdeclParams.Add("_ self_: Swift.UnsafeRawPointer");
            protocolParams.Add(isClass || isMutatingGetter
                ? "selfPtr: Swift.UnsafeMutableRawPointer"
                : "selfPtr: Swift.UnsafeRawPointer");
            cdeclCallArgs.Add("selfPtr: self_");
        }

        string protocolReturnType = needsResultPtr ? "" : $" -> {returnMapping.CdeclReturnType}";

        // Build extension body lines
        // A ~Copyable receiver cannot be bound to a local (that copies it); it is read in place.
        bool readsInPlace = isMutatingGetter || WrapperValidation.IsNonCopyableStructParent(parentTypeDecl);
        var bodyLines = new List<string>();
        if (isStatic)
        {
            // No receiver to reconstruct.
        }
        else if (isClass)
            bodyLines.Add("let obj = Swift.Unmanaged<Swift.AnyObject>.fromOpaque(selfPtr).takeUnretainedValue() as! Self");
        else if (!readsInPlace)
            bodyLines.Add("let obj = selfPtr.assumingMemoryBound(to: Self.self).pointee");

        var propAccess = isStatic
            ? $"Self.{NameProvider.ParserNameToSwift(propertyDecl)}"
            : !isClass && readsInPlace
                ? $"selfPtr.assumingMemoryBound(to: Self.self).pointee.{NameProvider.ParserNameToSwift(propertyDecl)}"
                : $"obj.{NameProvider.ParserNameToSwift(propertyDecl)}";

        if (isString)
        {
            bodyLines.Add($"let result: Swift.String = {propAccess}");
            bodyLines.Add("let utf8 = Swift.Array(result.utf8)");
            bodyLines.Add("if utf8.isEmpty {");
            bodyLines.Add("    resultPtr.storeBytes(of: SBW_Utf8Slice(ptr: &_sbw_emptyBuffer, len: 0), as: SBW_Utf8Slice.self)");
            bodyLines.Add("    return");
            bodyLines.Add("}");
            bodyLines.Add("let ptr = Swift.UnsafeMutablePointer<Swift.UInt8>.allocate(capacity: utf8.count)");
            bodyLines.Add("ptr.initialize(from: utf8, count: utf8.count)");
            bodyLines.Add("resultPtr.storeBytes(of: SBW_Utf8Slice(ptr: ptr, len: utf8.count), as: SBW_Utf8Slice.self)");
        }
        else if (needsResultPtr && isDecomposedOptionalGetter)
        {
            // Decomposed Optional: write inner payload and hasValue flag separately
            var innerSpec = ((NamedTypeSpec)propertyDecl.SwiftTypeSpec).GenericParameters[0];
            var innerSwiftType = propertyReferencesT
                ? WrapperValidation.RenderSwiftTypeSpecWithSugaredNames(innerSpec, abiToSugaredName)
                : ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(innerSpec);
            // Optional<any P> inner payload needs `(any P).self`, not `any P.self`.
            var innerMetatype = innerSwiftType.StartsWith("any ") ? $"({innerSwiftType}).self" : $"{innerSwiftType}.self";
            bodyLines.Add($"let result = {propAccess}");
            bodyLines.Add("if let value = result {");
            bodyLines.Add($"    resultPtr.initializeMemory(as: {innerMetatype}, repeating: value, count: 1)");
            bodyLines.Add($"    {OptionalMarshalClassifier.SwiftWriteHasValue("hasValuePtr", true)}");
            bodyLines.Add("} else {");
            bodyLines.Add($"    {OptionalMarshalClassifier.SwiftWriteHasValue("hasValuePtr", false)}");
            bodyLines.Add("}");
        }
        else if (needsResultPtr && propertyReferencesT)
        {
            bodyLines.Add($"let result = {propAccess}");
            bodyLines.Add($"resultPtr.initializeMemory(as: {propertySwiftType}.self, repeating: result, count: 1)");
        }
        else if (needsResultPtr)
        {
            var qualifiedType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(propertyDecl.SwiftTypeSpec)
                .Replace("@escaping ", "").Replace("@Sendable ", "");
            var metatype = qualifiedType.StartsWith("any ") ? $"({qualifiedType}).self" : $"{qualifiedType}.self";
            bodyLines.Add($"let result = {propAccess}");
            bodyLines.Add($"resultPtr.initializeMemory(as: {metatype}, repeating: result, count: 1)");
        }
        else
        {
            // Direct return — mirror EmitDirectGetterReturn's per-kind conversions so the
            // protocol-method body returns a value compatible with the declared
            // CdeclReturnType. Bool is the critical case: Swift's `Bool` is not
            // interchangeable with `Int8`, so a naked `return obj.hasNextBatch` fails
            // `swiftc` as "cannot convert Bool to Int8". SimpleEnum / ClassPointer
            // mirror the non-generic path for completeness so any Collection-family
            // conformer's enum- or class-returning nint-only property compiles cleanly.
            // Tag-only enum / Bool / ClassPointer mirror the non-generic getter path so that any
            // Collection-family conformer's enum- or class-returning nint-only property compiles
            // cleanly; both paths must agree or they produce mismatched ABI or invalid Swift.
            bodyLines.AddRange(CdeclReturnRenderer.Lines(
                propAccess, propertyDecl.SwiftTypeSpec, env.TypeDatabase, returnMapping, scalarParens: false));
        }

        // The dispatch protocol + conformance extension carry no @_cdecl symbol; the anchor pins
        // both symbol-less blocks to the property that owns them so a wrapper-compile failure inside
        // either attributes to it rather than the coarse module scope, and the post-processor strips
        // the anchor with the block it names.
        var originAnchor = OriginAnchorEmitter.LineForWrapper(propertyDecl);
        var getExtensionAvailability = WrapperEmitterHelpers.MergeAvailability(
            propertyDecl.AvailabilityAnnotations, parentTypeDecl);
        var getExtensionAvailPrefix = WrapperEmitterHelpers.BuildAvailabilityHeredocPrefix(
            getExtensionAvailability, "");

        // The protocol signature can name an availability-gated concrete result type, so the
        // declaration needs the same floor as its conformance and @_cdecl entry point. Without
        // it Swift rejects the otherwise valid wrapper before reaching the annotated extension.
        swiftWriter.WriteLine();
        swiftWriter.WriteLines($$"""
            {{originAnchor}}
            {{getExtensionAvailPrefix}}private protocol {{protocolName}}{{WrapperEmitterHelpers.DispatchProtocolCopyability(parentTypeDecl)}} {
                static func {{getMethodName}}({{string.Join(", ", protocolParams)}}){{protocolReturnType}}
            }
            """);

        var extensionBody = string.Join("\n        ", bodyLines);
        // Conformance extensions need the same `@available` floor as the wrapped property:
        // Swift type-checks the extension against the deployment target, not the @_cdecl below.
        swiftWriter.WriteLines($$"""
            {{originAnchor}}
            {{getExtensionAvailPrefix}}extension {{moduleQualifiedName}}: {{protocolName}} {
                static func {{getMethodName}}({{string.Join(", ", protocolParams)}}){{protocolReturnType}} {
                    {{extensionBody}}
                }
            }
            """);

        // Emit metadata accessor helper at module scope (before @_cdecl).
        // Use resolvable PWT count to match what the C# P/Invoke side passes.
        var getHelperName = MetatypeHelperEmitter.EmitMetadataAccessorHelperIfNeeded(swiftWriter, parentTypeDecl, ctx, getterPwtCount);

        // Emit @_cdecl
        var swiftFuncName = $"_sbw_get_{propertyDecl.Name}_{hash}";
        string cdeclReturnClause = needsResultPtr ? "" : $" -> {returnMapping.CdeclReturnType}";
        var cdeclParamString = string.Join(", ", cdeclParams);

        swiftWriter.WriteLine();
        swiftWriter.WriteLines($$"""
            // Property getter @_cdecl wrapper for {{moduleQualifiedName}}.{{propertyDecl.Name}} (generic static dispatch).
            """);

        bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(
            env.ParentDecl, propertyDecl.IsMainActorIsolated, propertyDecl.IsNonisolated);
        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, symbolName, needsMainActor,
            WrapperEmitterHelpers.MergeAvailability(propertyDecl.AvailabilityAnnotations, env.ParentDecl));
        swiftWriter.WriteLine($"public func {swiftFuncName}({cdeclParamString}){cdeclReturnClause} {{");
        swiftWriter.Indent++;
        var getMetaArgsList = Enumerable.Range(0, parentTypeDecl.GenericParameters.Count).Select(i => $"_metadata{i}");
        var getPwtArgsList = Enumerable.Range(0, getterPwtCount).Select(i => $"_pwt{i}");
        var getMetaArgs = string.Join(", ", getMetaArgsList.Concat(getPwtArgsList));
        swiftWriter.WriteLine($"let parentMeta = {getHelperName}({getMetaArgs})");
        swiftWriter.WriteLine($"let metatype = Swift.unsafeBitCast(parentMeta, to: Any.Type.self) as! any {protocolName}.Type");

        if (needsResultPtr || protocolReturnType == "")
            swiftWriter.WriteLine($"metatype.{getMethodName}({string.Join(", ", cdeclCallArgs)})");
        else
            swiftWriter.WriteLine($"return metatype.{getMethodName}({string.Join(", ", cdeclCallArgs)})");

        swiftWriter.Indent--;
        swiftWriter.WriteLine("}");
    }

    /// <summary>
    /// Emits protocol declaration and conformance for a property getter on a generic class type.
    /// Delegates to <see cref="GenericProtocolEmitter"/> for the shared protocol+conformance pattern.
    /// </summary>
    private static string EmitGetterProtocolAndConformance(
        SwiftWriter swiftWriter, PropertyDecl propertyDecl, string symbolName, string moduleQualifiedName,
        TypeDecl parentTypeDecl)
    {
        var memberDecl = GenericProtocolEmitter.BuildPropertyGetterMemberDeclaration(
            NameProvider.ParserNameToSwift(propertyDecl), propertyDecl.SwiftTypeSpec);
        var extensionAvailability = WrapperEmitterHelpers.MergeAvailability(
            propertyDecl.AvailabilityAnnotations, parentTypeDecl);
        return GenericProtocolEmitter.EmitProtocolAndConformance(
            swiftWriter, "PG", symbolName, memberDecl, moduleQualifiedName,
            originAnchor: FragmentOwners.ForDeclWrapper(propertyDecl).Artifact,
            extensionAvailability: extensionAvailability);
    }

    /// <summary>
    /// Emits protocol declaration and conformance for a property setter on a generic class type.
    /// </summary>
    /// <summary>
    /// Emits a @_cdecl property setter wrapper using generic static dispatch.
    /// </summary>
    private static void EmitGenericStaticSetterWrapper(
        SwiftWriter swiftWriter,
        PropertyDecl propertyDecl,
        string symbolName,
        MethodEnvironment env,
        ModuleEmissionContext ctx,
        TypeDecl parentTypeDecl,
        string moduleQualifiedName,
        bool isClass,
        bool isStatic,
        bool isString,
        bool propertyReferencesT)
    {
        var setHash = EmitterUtility.DeterministicHash8(symbolName);
        var protocolName = $"_SBW_GSPS_{setHash}";
        var setMethodName = $"_sbw_set_{setHash}";
        var abiToSugaredName = WrapperValidation.GetAbiToSugaredNameMap(parentTypeDecl);
        var propertySwiftType = WrapperValidation.RenderSwiftTypeSpecWithSugaredNames(propertyDecl.SwiftTypeSpec, abiToSugaredName);

        var protocolParams = new List<string>();
        var cdeclParams = new List<string>();
        var cdeclCallArgs = new List<string>();

        bool isDecomposedOptionalSetter = OptionalMarshalClassifier.IsDecomposed(propertyDecl.SwiftTypeSpec, env.TypeDatabase);
        // Generic-parameter Optional<T>: Swift's Optional<T> ABI varies by T's runtime layout, so we
        // route through the decomposed (payload, hasValue) pattern. The inner T is the parent's
        // generic param (only nameable inside the protocol-extension body where Self is bound),
        // so reconstruction must happen inside the extension method, not at the @_cdecl boundary.
        bool propertyReferencesTOptional = propertyReferencesT && isDecomposedOptionalSetter;

        // NewValue param
        if (propertyReferencesTOptional)
        {
            cdeclParams.Add("_ newValue: Swift.UnsafeRawPointer");
            cdeclParams.Add($"_ {OptionalMarshalClassifier.SwiftHasValueParam}: {OptionalMarshalClassifier.SwiftHasValueType}");
            protocolParams.Add("newValuePtr: Swift.UnsafeRawPointer");
            protocolParams.Add($"{OptionalMarshalClassifier.SwiftHasValueParam}: {OptionalMarshalClassifier.SwiftHasValueType}");
            cdeclCallArgs.Add("newValuePtr: newValue");
            cdeclCallArgs.Add($"{OptionalMarshalClassifier.SwiftHasValueParam}: {OptionalMarshalClassifier.SwiftHasValueParam}");
        }
        else if (propertyReferencesT)
        {
            cdeclParams.Add("_ newValue: Swift.UnsafeRawPointer");
            protocolParams.Add("newValuePtr: Swift.UnsafeRawPointer");
            cdeclCallArgs.Add("newValuePtr: newValue");
        }
        else if (isString)
        {
            cdeclParams.Add("_ utf8Ptr: Swift.UnsafePointer<Swift.UInt8>");
            cdeclParams.Add("_ utf8Len: Swift.Int");
            protocolParams.Add("utf8Ptr: Swift.UnsafePointer<Swift.UInt8>");
            protocolParams.Add("utf8Len: Swift.Int");
            cdeclCallArgs.Add("utf8Ptr: utf8Ptr");
            cdeclCallArgs.Add("utf8Len: utf8Len");
        }
        else if (isDecomposedOptionalSetter)
        {
            // Decomposed Optional setter: raw inner payload + hasValue flag
            var innerSpec = ((NamedTypeSpec)propertyDecl.SwiftTypeSpec).GenericParameters[0];
            var innerSwiftType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(innerSpec);
            cdeclParams.Add("_ newValue: Swift.UnsafeRawPointer");
            cdeclParams.Add($"_ {OptionalMarshalClassifier.SwiftHasValueParam}: {OptionalMarshalClassifier.SwiftHasValueType}");
            protocolParams.Add($"newValue: {innerSwiftType}?");
            cdeclCallArgs.Add("newValue: newValueVal");
        }
        else
        {
            var newValueArg = new ArgumentDecl
            {
                SwiftTypeSpec = propertyDecl.SwiftTypeSpec,
                Name = "newValue", PrivateName = "newValue",
                IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null
            };
            // escapeReservedCollision: false — `newValue` is the injected setter synthetic, not a user binding.
            var (cdeclParam, reconstruction1, callArgExpr1) = CdeclParamMapper.Map(newValueArg, "newValue", env, false, escapeReservedCollision: false);
            cdeclParams.Add(cdeclParam);
            var swiftType = ExistentialBypassEmitter.RenderSwiftTypeSpec(propertyDecl.SwiftTypeSpec);
            protocolParams.Add($"newValue: {swiftType}");
            // Use the call arg expression from GetCdeclParamMapping (e.g., "newValueOpt" for Optional types)
            // Strip any leading "argLabel: " — we add our own "newValue:" prefix
            var valExpr1 = callArgExpr1;
            var colonIdx1 = callArgExpr1.IndexOf(':');
            if (colonIdx1 >= 0) valExpr1 = callArgExpr1[(colonIdx1 + 2)..];
            // CdeclParamMapper returns the actual Swift-side argument expression in both
            // cases. Scalar/direct mappings have no reconstruction statement and the
            // expression is the declared parameter itself (for example `newValue`).
            cdeclCallArgs.Add($"newValue: {valExpr1}");
        }

        // Metadata params come BEFORE self to match C# PInvokeSignatureBuilder ordering for @_cdecl property accessors
        for (int i = 0; i < parentTypeDecl.GenericParameters.Count; i++)
            cdeclParams.Add($"_ _metadata{i}: Swift.UnsafeRawPointer");

        // PWT params follow the same complete ordered slot description as the getter,
        // managed argument list, extern declaration, and metadata-accessor call.
        int setterPwtCount = MetatypeHelperEmitter.GetTotalPwtParameterCount(parentTypeDecl, env.TypeDatabase);
        for (int i = 0; i < setterPwtCount; i++)
            cdeclParams.Add($"_ _pwt{i}: Swift.UnsafeRawPointer");

        // A static property has no receiver: the extension assigns `Self.name` on the metatype the
        // @_cdecl rebuilt (see the getter).
        if (!isStatic)
        {
            cdeclParams.Add("_ self_: Swift.UnsafeMutableRawPointer");
            protocolParams.Add("selfPtr: Swift.UnsafeMutableRawPointer");
            cdeclCallArgs.Add("selfPtr: self_");
        }

        // Build extension body
        var bodyLines = new List<string>();
        if (isStatic)
        {
            // No receiver to reconstruct.
        }
        else if (isClass)
            bodyLines.Add("let obj = Swift.Unmanaged<Swift.AnyObject>.fromOpaque(selfPtr).takeUnretainedValue() as! Self");
        else
            bodyLines.Add("// Mutate through pointer for struct setter");

        string valueExpr;
        if (propertyReferencesTOptional)
        {
            // Reconstruct Optional<Value> inside the extension — Value is in scope here but not at @_cdecl scope.
            // newValuePtr points to a TValue.Size buffer holding just the inner Value (not the full Optional).
            // Read the inner with sugared inner type, wrap in Optional.some, or use nil for None.
            var innerSpec = ((NamedTypeSpec)propertyDecl.SwiftTypeSpec).GenericParameters[0];
            var innerSugared = WrapperValidation.RenderSwiftTypeSpecWithSugaredNames(innerSpec, abiToSugaredName);
            bodyLines.Add($"let val: {propertySwiftType} = {OptionalMarshalClassifier.SwiftHasValueParam} != 0 ? Swift.Optional.some(newValuePtr.assumingMemoryBound(to: {innerSugared}.self).pointee) : nil");
            valueExpr = "val";
        }
        else if (propertyReferencesT)
        {
            // KeyPath family is always a Swift class, and the marshalling site hands the class
            // reference across as the pointer value itself rather than a pointer to a slot holding
            // it. Loading through that address with assumingMemoryBound(to:).pointee would read the
            // object's own metadata word and call it a KeyPath; fromOpaque interprets the value as
            // the reference it already is. Same reconstruction the generic static factory uses for
            // this family on the parameter side.
            var setterGenericParamNames = parentTypeDecl.GenericParameters
                .Select(gp => gp.TypeName)
                .ToHashSet();
            if (GenericDispatchEmitter.IsKeyPathFamilyOfParentGeneric(
                    propertyDecl.SwiftTypeSpec, setterGenericParamNames))
                bodyLines.Add($"let val = Swift.Unmanaged<{propertySwiftType}>.fromOpaque(newValuePtr).takeUnretainedValue()");
            else
                bodyLines.Add($"let val = newValuePtr.assumingMemoryBound(to: {propertySwiftType}.self).pointee");
            valueExpr = "val";
        }
        else if (isString)
        {
            bodyLines.Add("let val = Swift.String(bytes: Swift.UnsafeBufferPointer(start: utf8Ptr, count: utf8Len), encoding: .utf8)!");
            valueExpr = "val";
        }
        else
        {
            valueExpr = "newValue";
        }

        if (isStatic)
            bodyLines.Add($"Self.{NameProvider.ParserNameToSwift(propertyDecl)} = {valueExpr}");
        else if (isClass)
            bodyLines.Add($"obj.{NameProvider.ParserNameToSwift(propertyDecl)} = {valueExpr}");
        else
            bodyLines.Add($"selfPtr.assumingMemoryBound(to: Self.self).pointee.{NameProvider.ParserNameToSwift(propertyDecl)} = {valueExpr}");

        // The dispatch protocol + conformance extension carry no @_cdecl symbol; the anchor pins
        // both symbol-less blocks to the property that owns them so a wrapper-compile failure inside
        // either attributes to it rather than the coarse module scope, and the post-processor strips
        // the anchor with the block it names.
        var originAnchor = OriginAnchorEmitter.LineForWrapper(propertyDecl);
        var setExtensionAvailability = WrapperEmitterHelpers.MergeAvailability(
            propertyDecl.AvailabilityAnnotations, parentTypeDecl);
        var setExtensionAvailPrefix = WrapperEmitterHelpers.BuildAvailabilityHeredocPrefix(
            setExtensionAvailability, "");

        // Keep an availability-gated concrete setter type legal in the protocol signature.
        swiftWriter.WriteLine();
        swiftWriter.WriteLines($$"""
            {{originAnchor}}
            {{setExtensionAvailPrefix}}private protocol {{protocolName}}{{WrapperEmitterHelpers.DispatchProtocolCopyability(parentTypeDecl)}} {
                static func {{setMethodName}}({{string.Join(", ", protocolParams)}})
            }
            """);

        var extensionBody = string.Join("\n        ", bodyLines);
        swiftWriter.WriteLines($$"""
            {{originAnchor}}
            {{setExtensionAvailPrefix}}extension {{moduleQualifiedName}}: {{protocolName}} {
                static func {{setMethodName}}({{string.Join(", ", protocolParams)}}) {
                    {{extensionBody}}
                }
            }
            """);

        // Emit metadata accessor helper at module scope (before @_cdecl)
        var setHelperName = MetatypeHelperEmitter.EmitMetadataAccessorHelperIfNeeded(swiftWriter, parentTypeDecl, ctx, setterPwtCount);

        // Emit @_cdecl
        var swiftFuncName = $"_sbw_set_{propertyDecl.Name}_{EmitterUtility.DeterministicHash8(symbolName)}";
        var cdeclParamString = string.Join(", ", cdeclParams);

        swiftWriter.WriteLine();
        swiftWriter.WriteLines($$"""
            // Property setter @_cdecl wrapper for {{moduleQualifiedName}}.{{propertyDecl.Name}} (generic static dispatch).
            """);

        bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(
            env.ParentDecl, propertyDecl.IsMainActorIsolated, propertyDecl.IsNonisolated);
        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, symbolName, needsMainActor,
            WrapperEmitterHelpers.MergeAvailability(propertyDecl.AvailabilityAnnotations, env.ParentDecl));
        swiftWriter.WriteLine($"public func {swiftFuncName}({cdeclParamString}) {{");
        swiftWriter.Indent++;

        // Reconstruct non-T concrete params for protocol dispatch
        if (!propertyReferencesT && !isString)
        {
            if (isDecomposedOptionalSetter)
            {
                // Decomposed Optional: reconstruct T? from (payload, hasValue) for protocol dispatch
                var innerSpec = ((NamedTypeSpec)propertyDecl.SwiftTypeSpec).GenericParameters[0];
                var innerSwiftType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(innerSpec);
                swiftWriter.WriteLine(OptionalMarshalClassifier.SwiftReconstructOptional(
                    OptionalMarshalClassifier.SwiftHasValueParam, "newValue", innerSwiftType, "newValueVal"));
            }
            else
            {
                var newValueArg = new ArgumentDecl
                {
                    SwiftTypeSpec = propertyDecl.SwiftTypeSpec,
                    Name = "newValue", PrivateName = "newValue",
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null
                };
                // escapeReservedCollision: false — `newValue` is the injected setter synthetic, not a user binding.
                var (_, reconstruction, _) = CdeclParamMapper.Map(newValueArg, "newValue", env, false, escapeReservedCollision: false);
                if (reconstruction != null)
                    swiftWriter.WriteLine(reconstruction);
            }
        }

        var setMetaArgsList = Enumerable.Range(0, parentTypeDecl.GenericParameters.Count).Select(i => $"_metadata{i}");
        var setPwtArgsList = Enumerable.Range(0, setterPwtCount).Select(i => $"_pwt{i}");
        var setMetaArgs = string.Join(", ", setMetaArgsList.Concat(setPwtArgsList));
        swiftWriter.WriteLine($"let parentMeta = {setHelperName}({setMetaArgs})");
        swiftWriter.WriteLine($"let metatype = Swift.unsafeBitCast(parentMeta, to: Any.Type.self) as! any {protocolName}.Type");
        swiftWriter.WriteLine($"metatype.{setMethodName}({string.Join(", ", cdeclCallArgs)})");

        swiftWriter.Indent--;
        swiftWriter.WriteLine("}");
    }

    private static string EmitSetterProtocolAndConformance(
        SwiftWriter swiftWriter, PropertyDecl propertyDecl, string symbolName, string moduleQualifiedName,
        TypeDecl parentTypeDecl)
    {
        var protocolName = $"_SBW_PS_{EmitterUtility.DeterministicHash8(symbolName)}";
        var propertySwiftType = ExistentialBypassEmitter.RenderSwiftTypeSpec(propertyDecl.SwiftTypeSpec);

        // Conformance extensions are top-level decls and don't inherit the enclosing
        // type's availability. Merge member + parent-chain annotations so the extension
        // type-checks against the deployment target.
        var extensionAvailability = WrapperEmitterHelpers.MergeAvailability(
            propertyDecl.AvailabilityAnnotations, parentTypeDecl);
        var extensionAvailPrefix = WrapperEmitterHelpers.BuildAvailabilityHeredocPrefix(
            extensionAvailability, string.Empty);

        // The dispatch protocol + conformance extension carry no @_cdecl symbol; the anchor pins
        // both symbol-less blocks to the property that owns them so a wrapper-compile failure inside
        // either attributes to it rather than the coarse module scope, and the post-processor strips
        // the anchor with the block it names.
        var originAnchor = OriginAnchorEmitter.LineForWrapper(propertyDecl);

        swiftWriter.WriteLine();
        swiftWriter.WriteLines($$"""
            {{originAnchor}}
            private protocol {{protocolName}} {
                var {{NameProvider.ParserNameToSwift(propertyDecl)}}: {{propertySwiftType}} { get set }
            }
            {{originAnchor}}
            {{extensionAvailPrefix}}extension {{moduleQualifiedName}}: {{protocolName}} {}
            """);

        return protocolName;
    }

}
