// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Unified validation pipeline for member emission and wrapper eligibility decisions.
/// Consolidates validation gates scattered across handlers, validators, and wrapper emitters
/// into a single ordered pipeline with two entry points:
///
/// - <see cref="ValidateMethodEmission"/>: pre-Marshal, decides "should this member be emitted at all?"
/// - <see cref="ValidateMethodWrapperEligibility"/>: post-Marshal, decides "should a @_cdecl wrapper be generated?"
///
/// Delegates to existing evaluators (MemberGateEvaluator, MemberEmissionValidator,
/// MethodValidationGates, WrapperValidation) — the pipeline is an orchestration layer,
/// not a reimplementation.
///
/// Gate ordering in ValidateMethodEmission:
///   Gate 1 — Suppression gates (cheapest, no type resolution):
///     1. @_spi protection
///     2. Not public in the module's public Swift interface (IsModuleInternal: internal,
///        @usableFromInline internal, unavailable, or an implicit initializer the class does not inherit)
///     3. Synthesized protocol member
///   Gate 1c — ~Copyable value reached through a copy-only lane (closure argument or result,
///             tuple element). Ahead of gate 2 so the accurate soundness reason wins over the
///             generic unsupported-closure tombstone.
///   Gate 2 — Closure + module gates (via ShouldSkipMethodEmission):
///     4. Synthesized Codable (Encoder/Decoder)
///     5. Unsupported closure parameters (B20)
///     6. SwiftUI/Combine references (B19)
///     7. Async tuple with non-simple enum (C6)
///   Gate 3 — Generic type callback gate (thunk closure in PInvokeHelperContext):
///     8. Constructor: closure requiring thunk in generic type
///     9. Method: closure thunk or async in generic type (with bridge eligibility exceptions)
///   Gate 4 — Protocol constraint gate (non-constructor only):
///     10. Constraints on protocols with associated types or self requirements
///   Gate 5 — Bound generic gates (non-accessor only):
///     11. Bare generic usage in signature
///     12. Non-ISwiftObject bound generic type argument
///     13. Unsatisfied generic constraint
///   Gate 5c — inout of an ABI-mismatched type combined with a large-Optional:
///     13b. inout param that can't round-trip a C-ABI pointer + large-Optional param/return
///   Gate 6 — Generic constructor own params (constructor only):
///     14. C# does not support generic constructors with method-own type parameters
///
/// Existential type argument checks remain in handlers because they are interleaved
/// with fallback emission logic (existential bypass/bridge).
/// </summary>
public class MemberValidationPipeline
{
    private readonly MemberGateEvaluator _gateEvaluator;
    private readonly ITypeDatabase _typeDatabase;

    public MemberValidationPipeline(ITypeDatabase typeDatabase)
    {
        _typeDatabase = typeDatabase;
        _gateEvaluator = new MemberGateEvaluator(typeDatabase);
    }

    #region Emission Validation (pre-Marshal)

    /// <summary>
    /// Validates whether a method should be emitted. Called from HandleBaseDecl before handler selection.
    /// Consolidates: SPI protection, implicit+overriding constructor, synthesized protocol method,
    /// and ShouldSkipMethodEmission.
    /// </summary>
    /// <remarks>
    /// Stamps the validated declaration's identity onto whatever verdict the gates produce. Done
    /// once here rather than at each of the ~40 <c>return</c> sites below: a per-arm stamp is a
    /// standing invitation for a new gate to forget one, and a verdict that reaches a consumer
    /// without a subject is indistinguishable from one about a different member.
    /// </remarks>
    public ValidationResult ValidateMethodEmission(MethodDecl methodDecl, ValidationContext? context)
    {
        var subject = DeclIdFactory.ForMethod(methodDecl);
        return EmitterFaultGate.Denied(subject)
            ?? ValidateMethodEmissionCore(methodDecl, context).WithSubject(subject);
    }

    /// <summary>The skip row's details for a member the module's public interface does not make public.</summary>
    internal static string NotPublicDetails(MethodDecl methodDecl)
    {
        var what = methodDecl.ParentDecl is ModuleDecl ? "module-level function"
            : methodDecl.IsConstructor ? "initializer"
            : "member";
        // The parser's own condition for an implicit inherited initializer the class does not inherit
        // (SwiftABIParser): a class with its own designated initializers, all of them visible.
        var notInherited = methodDecl.IsImplicit && methodDecl.IsOverride && methodDecl.IsConstructor &&
            methodDecl.ParentDecl is ClassDecl { InheritsConvenienceInitializers: false, HasMissingDesignatedInitializers: false };
        var why = notInherited
            ? "an implicit inherited initializer the class does not inherit"
            : "internal, @usableFromInline internal or unavailable";
        return $"Not public in the module's public Swift interface ({why}): the {what} is not projected as public API.";
    }

    private ValidationResult ValidateMethodEmissionCore(MethodDecl methodDecl, ValidationContext? context)
    {
        // ── Gate 1: Suppression gates (cheapest, no type resolution) ──

        // 1. @_spi protection
        if (methodDecl.IsSpiProtected)
            return ValidationResult.Skip(SkipReason.ModuleInternal, "@_spi method suppressed from bindings.");

        // 2. A member that is not public in the module's public Swift interface is not projected
        // as public API. The flag covers a member the interface leaves out (internal, which a
        // framework built with testing enabled still lists in its ABI descriptor and exports),
        // `@usableFromInline internal`, unconditionally unavailable, `_`-prefixed without an
        // access level, and an implicit inherited initializer the class does not inherit. Before
        // this gate only the async and closure-bearing shapes were dropped; a synchronous member
        // was bound as a public C# member through a direct import of its exported symbol, a call
        // no client of the module's public interface could make and the transition gate refuses
        // as NotPublicFromInterface. The member's parent being internal is a different case
        // (gate 3c): those members are public in the interface, whatever their type's access.
        if (methodDecl.IsModuleInternal)
            return ValidationResult.Skip(SkipReason.ModuleInternal, NotPublicDetails(methodDecl));

        // 3. Synthesized protocol member (e.g., hash(into:) for Hashable)
        if (methodDecl.ParentDecl is TypeDecl parentType &&
            MemberEmissionValidator.IsSynthesizedProtocolMethod(methodDecl, parentType))
            return ValidationResult.Synthesized("Synthesized protocol method suppressed.");

        // 3b. Pattern 2 emission-time gate: signature reaches a @usableFromInline
        // internal (or otherwise-suppressed) type that the Swift wrapper cannot
        // legally expose. Replaces the dominant Pattern 2 cleanup pass — the
        // wrapper post-processor stays in place as a safety net for body-reference
        // shapes the signature walk can't predict.
        if (TryCheckInternalTypeReach(methodDecl, out var methodSkip))
            return methodSkip!;

        // 3c. Parent type is @usableFromInline internal AND the member shape has no
        // clean direct-CallConvSwift fallback (async / closure-bearing). A public
        // member on an internal parent compiles in Swift, but the only way to call
        // it across the binding is through a wrapper whose body names the internal
        // parent as `self` — and the separate wrapper-compilation module cannot
        // reference an internal type. Sync method/ctor/property/subscript members
        // survive by rejecting just the wrapper and binding a direct CallConvSwift
        // P/Invoke to the exported silgen/Tj symbol (WrapperValidation arm 2b keeps
        // them). Two shapes have no such fallback and must be DROPPED here, at
        // emission, before any wrapper or handler routing is chosen:
        //   * async — always needs a Swift bridge wrapper (the async entry/callback
        //     machinery), which still names the internal parent under @_silgen_name;
        //   * closure-bearing — a closure in EITHER a parameter or the return type
        //     forces the closure-@_cdecl carrier (a closure parameter degrades to a
        //     legacy CallConvSwift path that faults at runtime; a closure RETURN routed
        //     through a direct CallConvSwift P/Invoke crashes Mono and NativeAOT — see
        //     WrapperValidation.IsReturnTypeCdeclRequired), and that wrapper too names
        //     the parent. A closure return is the trap case: it slips a sync member past
        //     this gate into the arm-2b "keep via direct CallConvSwift" path, which then
        //     binds a crashing carrier — so the whole CSSignature (return at index 0 +
        //     parameters) must be scanned, not just the parameters.
        // Dropping is public-API-identical to today's emit-then-strip + C# reconcile,
        // but decided at the emission layer alongside the sync arm-2b decision. Placed
        // before the CSM/generic routing gates because a module-internal parent is a
        // hard blocker no downstream specialization can rescue (a CSM specialization
        // would re-emit code naming the internal parent). Operators take an analogous
        // drop in OperatorHandler.EmitOperator (they never reach this method).
        if (methodDecl.ParentDecl is TypeDecl { IsModuleInternal: true })
        {
            if (methodDecl.IsAsync)
                return ValidationResult.Skip(SkipReason.ParentModuleInternalNoFallback,
                    "Async member on a @usableFromInline internal parent type: its bridge wrapper must name the internal parent and has no direct CallConvSwift fallback.");

            // Scan the whole signature — CSSignature[0] is the return type, Skip(1) the
            // parameters — so a closure RETURN is caught, not only closure parameters.
            var internalParentClosureHandler = new ClosureHandler(_typeDatabase);
            if (methodDecl.CSSignature.Any(internalParentClosureHandler.IsClosure))
                return ValidationResult.Skip(SkipReason.ParentModuleInternalNoFallback,
                    "Closure-bearing member (closure parameter or return) on a @usableFromInline internal parent type: its closure wrapper must name the internal parent and has no direct CallConvSwift fallback.");
        }

        // 3d. An inout parameter of an async member: one declared async, or a synchronous member its
        // isolation to an actor lifts to async (the binding awaits it from another task). The async
        // bridge runs the member after its entry point returns, so no caller storage is left for the
        // inout to write back to, and its wrapper takes the argument by value while the C# side
        // passes a reference: a mismatch that compiles on both sides. No binding is emitted.
        if (methodDecl.IsAsync && methodDecl.AsyncPropertyName == null
            && methodDecl.CSSignature.Skip(1).FirstOrDefault(a => a.IsInOut) is { } asyncInout)
            return ValidationResult.Skip(SkipReason.UnsupportedSignature, AsyncInoutDetails(methodDecl, asyncInout));

        // 4. Variadic methods — Swift variadic params (T...) appear as Array<T> in ABI JSON.
        // At the ABI level, variadic T... IS Array<T>, so CallConvSwift can dispatch correctly
        // by passing SwiftArray<T> as a single pointer. @_cdecl wrappers cannot call variadic
        // functions (compiler rejects [T] where T... expected), so these methods fall through
        // to CallConvSwift P/Invoke with the original mangled symbol.
        // No gate needed — variadic Array<T> is handled by existing ArrayProjection.

        // 4b. Variadic generic parameter packs (`each R` / `repeat each R`) — distinct from
        // (4) which is value-level variadics. Method-level pack parameters appear in
        // genericSig as type-parameter names like `each R`, which the C# generic-parameter
        // renderer would otherwise turn into invalid identifiers like `Teach R`. C# has no
        // parameter-pack equivalent, so the method is unbindable at signature level.
        if (methodDecl.GenericParameters.Any(GenericTypeEmitter.IsVariadicGenericParameter))
            return ValidationResult.Skip(SkipReason.UnsupportedSignature,
                "Method declares a variadic generic parameter pack (`each ...` / `repeat each ...`) which has no C# equivalent.");

        // ── Gate 1c: a ~Copyable value reached through a lane that can only copy it ──
        // A closure argument or result, or a tuple element. Distinct from the generic-slot gate
        // further down because the signature position itself is copyable here: the closure VALUE
        // `(borrowing Token) -> Int32` copies fine, it is the token inside it that has no copy.
        // This runs ahead of the closure-support gate on purpose. That gate would claim the same
        // member for `UnsupportedClosure`, whose tombstone tells a consumer the shape is "not yet
        // bridgeable" and emits a throwing stub instead of a skip row — a temporary-sounding answer
        // to a permanent soundness limit, with no report row naming the real cause or a workaround.
        // Ordering it first costs copyable members nothing: the predicate answers false unless a
        // non-copyable type is actually reachable in the signature.
        if (ReachesNonCopyableThroughCopyingLane(
                methodDecl.CSSignature.Select(a => a.SwiftTypeSpec), methodDecl.ModuleDecl, out var laneOffending))
        {
            return NonCopyableCopyingLaneSkip(laneOffending);
        }

        // ── Gate 2: Closure + module gates (via ShouldSkipMethodEmission) ──
        // Catches: synthesized Codable, unsupported closures (B20), SwiftUI/Combine refs (B19),
        // C6 async tuple with non-simple enum
        var methodSkipReason = MemberEmissionValidator.ShouldSkipMethodEmission(methodDecl, _typeDatabase, out var methodSkipDetails);
        if (methodSkipReason != null)
            return ValidationResult.Skip(methodSkipReason.Value, methodSkipDetails ?? "");

        // ── Gate 2b: Closure nested inside a returned/parameter collection ──
        // A closure that is an ELEMENT of an Array/Set/Dictionary (at any depth, in any
        // signature position) is unbindable. The container's wire carrier is composed from
        // the element's PInvokeType, which for a non-escaping ClosureProjection is a
        // `delegate* unmanaged[Swift]<…>` function-pointer type — illegal as a C# generic
        // type argument (CS0306 on the emitted SwiftArray<…>/GetTypeMetadataOrThrow<…>). And
        // even past the compile error the shape is runtime-unsound: the FROM-Swift path has
        // no way to turn a collection-element closure back into a C# delegate
        // (SwiftMarshal.MarshalFromSwift<Delegate> throws; no element invoker, no Swift
        // Function metadata for stride/destroy). A soundness condition the compilers can't
        // fully see, so it is gated at emission rather than left to verify-recover. Bare and
        // Optional<Closure> shapes are supported and deliberately NOT caught (see
        // ClosureHandler.ContainsClosureNestedInCollection). Scan CSSignature[0] (return) and
        // the parameters alike — the defect is direction-agnostic.
        if (methodDecl.CSSignature.Any(arg => ClosureHandler.ContainsClosureNestedInCollection(arg.SwiftTypeSpec)))
            return ValidationResult.Skip(SkipReason.UnsupportedClosure,
                "Member has a closure nested inside a collection (Array/Set/Dictionary) in its return type or a parameter; a collection of closures has no sound marshalling path (the wire carrier would be an illegal `delegate*` generic argument, and the runtime cannot reconstruct a C# delegate from a collection element).");

        // ── Gate 2c: Collection Swift bridges to Objective-C that C# cannot bridge to match ──
        // A soundness condition the compilers can't see on their own: the mismatch compiles (the
        // C# payload fallback against Swift's AnyObject read), or fails only as a cast inside the
        // conversion. See ObjCContainerBridgeAgreement.
        for (var i = 0; i < methodDecl.CSSignature.Count; i++)
        {
            if (ObjCContainerBridgeAgreement.Disagrees(methodDecl.CSSignature[i].SwiftTypeSpec, _typeDatabase,
                    methodDecl.ParentDecl as TypeDecl, isParameter: i > 0, out var bridgeDetail))
                return ValidationResult.Skip(SkipReason.UnsupportedSignature, bridgeDetail);
        }

        // ── Gate 3: Generic type callback gate (thunk closure in PInvokeHelperContext) ──
        // Methods/constructors in generic types that need [UnmanagedCallersOnly] callbacks
        // can't be emitted because callbacks can't be hoisted to the generic helper class.
        if (context?.PInvokeHelperContext != null)
        {
            var closureHandler = new ClosureHandler(_typeDatabase);
            var closureParamCount = methodDecl.CSSignature.Skip(1).Count(closureHandler.IsClosure);
            bool hasThunkClosure = methodDecl.CSSignature.Skip(1)
                .Where(arg => closureHandler.IsClosure(arg))
                .Any(arg => closureHandler.RequiresThunk(closureHandler.GetClosureTypeSpec(arg)!, methodDecl.MangledName, closureParamCount));

            if (methodDecl.IsConstructor)
            {
                // Constructor: simple thunk check, no bridge exceptions
                if (hasThunkClosure)
                    return ValidationResult.Skip(SkipReason.GenericTypeCallback,
                        "Constructor requires [UnmanagedCallersOnly] callback inside generic type.");
            }
            else if (!methodDecl.IsProtocolExtensionMethod)
            {
                // Method: thunk or async, with bridge eligibility exceptions
                // Protocol extension methods are always let through (they emit callbacks
                // in a non-generic helper class via PInvokeHelperContext.RawCodeBlocks).
                bool isAsync = methodDecl.IsAsync;
                if (hasThunkClosure || isAsync)
                {
                    // Async methods in generic types: completion callbacks are hoisted
                    // to the PInvokeHelper class by EmitAsyncWrapper. Allow through
                    // unless they ALSO have thunk closures that can't be bridged,
                    // OR the return type references parent generic type parameters
                    // (callbacks can't use generic params since [UnmanagedCallersOnly]
                    // methods and non-generic helper classes can't be parameterized).
                    if (isAsync && !hasThunkClosure)
                    {
                        // Check if return type involves parent generic type parameters
                        if (methodDecl.ParentDecl is TypeDecl { IsGeneric: true } parentTd)
                        {
                            var parentParamNames = new HashSet<string>(
                                parentTd.GenericParameters.Select(p => p.TypeName));
                            var returnTypeSpec = methodDecl.CSSignature[0].SwiftTypeSpec;
                            if (TypeSpecHelpers.ContainsAnyTypeName(returnTypeSpec, parentParamNames))
                            {
                                // CSM-async-generic-parent specialization substitutes the parent
                                // generic with each concrete conformer, so the callback no longer
                                // references an unbound generic param and the rejection rationale
                                // disappears. Route to CSM before falling through to the skip.
                                if (context?.EmissionContext.SpecializationEngine is { } csmEngineForReturnGate &&
                                    ConcreteProtocolSpecializationEmitter.IsCsmAsyncEligibleForGenericParent(
                                        methodDecl, parentTd, _typeDatabase, csmEngineForReturnGate))
                                {
                                    return ValidationResult.RoutedElsewhere(
                                        "Routed to concrete CSM-async specialization (parent-only generic parent extension).");
                                }
                                // An async member of a generic class the generic-parent async
                                // bridge carries hosts its callbacks in the non-generic helper,
                                // keyed by the call; it passes here and is emitted by that bridge.
                                var parentAsyncBridge = GenericParentAsyncBridgeEmitter.Evaluate(methodDecl, _typeDatabase);
                                if (parentAsyncBridge.IsCandidate)
                                {
                                    if (parentAsyncBridge.Refusal is { } parentAsyncRefusal)
                                        return ValidationResult.Skip(SkipReason.GenericTypeCallback, parentAsyncRefusal);
                                }
                                else
                                {
                                    return ValidationResult.Skip(SkipReason.GenericTypeCallback,
                                        "Async callback references parent generic type parameters in return type.");
                                }
                            }
                        }
                        // Pure async with non-generic return — callbacks hoisted by EmitAsyncWrapper
                    }
                    // A closure-bearing member of an inheritance-constrained extension on a
                    // generic class has a natural closed receiver (e.g. `where Base: PixelHost`
                    // → `HostWrapper<PixelHost>`). ClosedConstrainedClosureEmitter surfaces it as
                    // a concrete static extension method + non-generic @_cdecl wrapper at namespace
                    // scope (no CS7042). Route it out of the skip before the bridge check.
                    else if (ClosedConstrainedClosureEmitter.IsEligible(methodDecl, _typeDatabase))
                    {
                        return ValidationResult.RoutedElsewhere(
                            "Routed to closed-instantiation constrained-extension closure specialization.");
                    }
                    // Allow MethodClosureBridge/NestedClosureBridge-eligible methods through —
                    // they hoist callbacks to the helper class like ProtocolExtensionClosureBridge.
                    else if (!MethodClosureBridge.IsEligible(methodDecl, closureHandler, _typeDatabase) &&
                        !NestedClosureBridge.IsEligible(methodDecl, closureHandler, _typeDatabase))
                    {
                        return ValidationResult.Skip(SkipReason.GenericTypeCallback,
                            "Member requires [UnmanagedCallersOnly] callback inside generic type.");
                    }
                }
            }
        }

        // ── Gate 3b: Method-own generic async callback gate ──
        // Async methods emit a [UnmanagedCallersOnly] completion callback whose body
        // references the return-type generics via MarshalFromSwift<T>. The callback
        // lands at class scope (non-generic parent) or in a non-generic PInvokeHelper
        // class (generic parent) — neither scope can see method-local generic params.
        // If the return type references any method-own generic, the callback won't
        // compile (CS0246). Skip these methods.
        if (methodDecl.IsAsync && methodDecl.IsGeneric)
        {
            var parentTypeParamNames = methodDecl.ParentDecl is TypeDecl parentForAsync && parentForAsync.IsGeneric
                ? new HashSet<string>(parentForAsync.GenericParameters.Select(p => p.TypeName))
                : new HashSet<string>();
            var methodOwnParamNames = new HashSet<string>(
                methodDecl.GenericParameters
                    .Where(p => !parentTypeParamNames.Contains(p.TypeName))
                    .Select(p => p.TypeName));
            if (methodOwnParamNames.Count > 0)
            {
                var returnTypeSpec = methodDecl.CSSignature[0].SwiftTypeSpec;
                if (TypeSpecHelpers.ContainsAnyTypeName(returnTypeSpec, methodOwnParamNames))
                {
                    // A metatype parameter is usually how such a member names its generic, so
                    // name it: the caller sees which argument the refusal is about.
                    var metatypeParams = methodDecl.CSSignature.Skip(1)
                        .Where(a => WrapperValidation.IsMetatypeTypeIncludingOptional(a.SwiftTypeSpec))
                        .Select(a => $"'{a.Name}' ({a.SwiftTypeSpec})")
                        .ToList();
                    return ValidationResult.Skip(SkipReason.GenericTypeCallback,
                        "Async callback references method-own generic type parameters."
                        + (metatypeParams.Count == 0 ? "" : $" Metatype parameter(s) {string.Join(", ", metatypeParams)} cannot be elided from an async member."));
                }
            }
        }

        // ── Gate 4: Protocol constraint gate (non-constructor only) ──
        // Constructors don't check this — C# generic constructors are caught in Gate 6.

        // Gate 4a: CSM intercept. When a method is eligible for CSM-async specialization,
        // skip the unspecialized generic emission so only the concrete overloads appear.
        // Fires for async methods whose constraint protocol has hint conformers — these
        // wouldn't be caught by HasUnsupportedProtocolConstraints when the protocol is
        // not registered in TypeDatabase (e.g., Swift.Collection).
        if (!methodDecl.IsConstructor &&
            methodDecl.ParentDecl is TypeDecl parentTypeForCsm &&
            context?.EmissionContext.SpecializationEngine is { } specEngineForCsm &&
            ConcreteProtocolSpecializationEmitter.IsCsmAsyncEligible(
                methodDecl, parentTypeForCsm, _typeDatabase, specEngineForCsm,
                context.EmissionContext))
        {
            // The open-generic form is intentionally suppressed; per-conformer concrete
            // specializations are emitted by ConcreteProtocolSpecializationEmitter and
            // expose the supported public surface. This is NOT an unsupported outcome —
            // do not emit `// Unsupported:` or record as skipped.
            return ValidationResult.RoutedElsewhere(
                "Routed to concrete CSM-async specialization.");
        }

        // Gate 4a (async, generic parent — parent-only): mirrors the sync-generic-parent
        // intercept below, but for async methods with zero method-own generic parameters
        // whose return type substitutes through the parent's associated-type table
        // (e.g. `func respond() async -> Item.Response` on `struct Bag<Item: AsyncBagItem>`).
        // ConcreteProtocolSpecializationEmitter.EmitConcreteSpecializationsForGenericParent
        // emits per-conformer async extensions on the *CsmExtensions class; the open-generic
        // async method on the parent class body would shadow those extensions and route
        // callers into the broken open-generic path. Suppress the open-generic emission.
        //
        // Scoped tight: fires only for parent-only async on generic parents. Closed-conformer
        // async (no parent generics) goes through Gate 4a's first slot above; async methods
        // with method-own generics on generic parents fall through and emit their normal
        // open-generic surface — not handled by this path.
        if (!methodDecl.IsConstructor &&
            methodDecl.ParentDecl is TypeDecl parentTypeForAsyncGenericParent &&
            context?.EmissionContext.SpecializationEngine is { } specEngineForAsyncGenericParent &&
            ConcreteProtocolSpecializationEmitter.IsCsmAsyncEligibleForGenericParent(
                methodDecl, parentTypeForAsyncGenericParent, _typeDatabase, specEngineForAsyncGenericParent))
        {
            return ValidationResult.RoutedElsewhere(
                "Routed to concrete CSM-async specialization (parent-only generic parent extension).");
        }

        // Gate 4a: async method on a generic parent that did NOT route to a
        // CSM specialization above (unconstrained / non-specializable parent generic,
        // e.g. AsyncGenericContainer<T> with an unbounded T). The open-generic async
        // surface emits a @_silgen_name wrapper that is itself a generic instance method:
        // Swift hands `self` and the parent's type metadata through the implicit
        // self / generic-metadata registers, but the fixed C# CallConvSwift P/Invoke can
        // only supply them as trailing IntPtr arguments (TMetadata, _selfClass). Those
        // registers therefore hold garbage and the call SIGSEGVs at runtime — confirmed
        // for AsyncGenericContainer<T>.processAsync / fetchOrThrow. Returning a plain
        // (non-generic) Int32 from such a method does NOT make it safe: the return shape
        // was never the problem, the receiver/metadata ABI is. Only the return-references-T
        // case (Gate 3 above) was previously caught, so these slipped through as live
        // wrong-ABI methods. Suppress so no crashing method ships. Method-own generics are
        // a distinct (also-unbridged) shape left on their existing path. The correct
        // long-term fix is a generic-static-dispatch @_cdecl async bridge that forwards
        // TMetadata + self explicitly (the async analog of the storedValue property
        // getter's _SBW_GSPG machinery).
        //
        // That bridge is GenericParentAsyncBridgeEmitter, for instance and static members of
        // generic classes: an accepted member passes here, a refused one is skipped with the reason
        // naming what the bridge does not carry. Other parents keep the skip.
        if (!methodDecl.IsConstructor &&
            methodDecl.IsAsync &&
            methodDecl.ParentDecl is TypeDecl { IsGeneric: true } &&
            !WrapperValidation.HasMethodOwnGenericParameters(methodDecl))
        {
            var parentAsyncBridgeVerdict = GenericParentAsyncBridgeEmitter.Evaluate(methodDecl, _typeDatabase);
            if (parentAsyncBridgeVerdict.IsCandidate)
            {
                if (parentAsyncBridgeVerdict.Refusal is { } refusal)
                    return ValidationResult.Skip(SkipReason.GenericTypeCallback, refusal);
            }
            else
            {
                return ValidationResult.Skip(SkipReason.GenericTypeCallback,
                    "Async method on a generic parent: the wrapper needs the parent's type metadata and self in Swift's implicit registers, which a direct CallConvSwift P/Invoke cannot supply (ABI mismatch -> crash).");
            }
        }

        // ── Gate 4b: instance member of a generic parent that projects as a C# value struct ──
        // A `@frozen` generic struct that stores none of its type parameters and holds no
        // reference-bearing field projects to a plain C# `struct` (no `Payload` SafeHandle,
        // and an explicitly-implemented `ISwiftObject.SwiftHandle` that throws). Neither
        // receiver form an instance member can emit exists for such a parent:
        //
        //   * the open-generic surface renders `new SwiftSelf<{Parent}>(this)` and declares
        //     the matching P/Invoke parameter on a NON-generic `{Parent}_PInvoke` class, so
        //     the type argument cannot name the parent's own generic parameter at all;
        //   * the CSM specialization route names `self.Payload` (absent) or falls back to
        //     `((ISwiftObject)self).SwiftHandle` (present, and throws at run time) — the
        //     receiver-projection reject in ConcreteProtocolSpecializationEmitter closes that
        //     half, which is what routes the member here.
        //
        // The receiver simply has no expressible carrier on a generic value-struct parent,
        // so the member is refused honestly and keeps a skip marker rather than being
        // silently dropped. Constructors and static members take no receiver and stay on
        // their normal paths — the fixture's `init` binds through its @_cdecl wrapper.
        // Properties and subscripts take the same receiver through their own validation
        // entry points, so the condition lives in one predicate all three paths call —
        // see ParentHasNoInstanceReceiverCarrier.
        //
        // Stated plainly, because it is a deviation worth naming: this gate predicts a
        // COMPILE error (CS0305), which the standing preference would route to the
        // verify-recover loop rather than to a hand-written predicate. The loop cannot
        // stand in for it today, for two independent reasons. First, the BindingTests
        // regeneration path runs the generator with C# verification disabled, so the C#
        // recovery plane never executes there at all and the later app build is a plain
        // pass/fail compile with no attribution and no withdrawal. Second, even where that
        // plane does run, the helper class and every P/Invoke declaration inside it are
        // written without opening a fragment scope, so the interval map — the only
        // provenance step on the C# side, with no symbol or linker fallback of the kind the
        // Swift plane has — attributes a diagnostic raised inside a `{Parent}_PInvoke`
        // declaration to the module root, which is not a droppable unit; the module then
        // fails closed as unattributable instead of withdrawing the one member. (The
        // declaration's Owner is carried for the ABI-validation plane's call plan, not for
        // fragment ownership.) Once those helper declarations carry fragment ownership, the
        // loop can attribute and withdraw this shape on its own and this gate demotes to a
        // fast-path optimization that can be deleted without changing what ships.
        if (!methodDecl.IsConstructor &&
            methodDecl.MethodType != MethodType.Static &&
            ParentHasNoInstanceReceiverCarrier(methodDecl.ParentDecl))
        {
            return NoInstanceReceiverCarrierSkip();
        }

        // Gate 4a (sync, generic parent): CSM emits concrete overloads as extension
        // methods on a {Type}{ParentConformer}CsmExtensions class. The open-generic
        // instance method on the parent class shadows those extensions during C#
        // overload resolution (instance methods win over extensions). Where the open
        // form has no @_cdecl wrapper it falls to the direct CallConvSwift path this
        // gate keeps callers away from, so it is suppressed and the CSM extension binds
        // via instance-call syntax. Where it does wrap, it is the sound, wider surface —
        // every instantiation, under the member's own name — and it stays.
        //
        // Scoped tight: fires only for generic-parent cases. Non-generic-parent sync
        // CSM emits concrete overloads as instance methods (no shadow) and goes through
        // the normal emission path.
        if (!methodDecl.IsConstructor &&
            methodDecl.ParentDecl is TypeDecl parentTypeForSyncCsm &&
            context?.EmissionContext.SpecializationEngine is { } specEngineForSyncCsm &&
            ConcreteProtocolSpecializationEmitter.IsCsmSyncEligibleForGenericParent(
                methodDecl, parentTypeForSyncCsm, _typeDatabase, specEngineForSyncCsm))
        {
            // The open-generic form is intentionally suppressed; per-conformer concrete
            // overloads are emitted as extension methods on a {Type}{ParentConformer}CsmExtensions
            // class and shadow-resolve via static dispatch. This is NOT an unsupported outcome —
            // do not emit `// Unsupported:` or record as skipped.
            var csmRouted = ValidationResult.RoutedElsewhere(
                "Routed to concrete CSM-sync specialization (generic parent extension).");
            if (ConcreteProtocolSpecializationEmitter.WithholdsOpenGenericForGenericParent(
                    methodDecl, parentTypeForSyncCsm, _typeDatabase, specEngineForSyncCsm))
                return csmRouted;

            // The open form is kept only if it clears the remaining gates. One that does not
            // is still covered by the CSM overloads, so it keeps the routed verdict rather
            // than gaining a skip marker it never had.
            var openForm = ValidateMethodEmissionAfterSyncCsmGate(methodDecl, context);
            return openForm.ShouldEmit ? openForm : csmRouted;
        }

        return ValidateMethodEmissionAfterSyncCsmGate(methodDecl, context);
    }

    private ValidationResult ValidateMethodEmissionAfterSyncCsmGate(MethodDecl methodDecl, ValidationContext? context)
    {
        // Per-V keypath-sort suppression. A method with a method-own unconstrained V
        // that appears only in a KeyPath Value slot rooted at the parent's PAT
        // associated-type bag would otherwise fall into the GenericProtocolConstraint
        // rejection below. KeyPathBagValueSpecializationEmitter handles this shape by
        // emitting one closed-V Sort overload per (conformer x distinct projectable V)
        // onto a sibling extension class. Suppress the open-V parent-body emission so the
        // C# surface holds only the closed overloads.
        if (!methodDecl.IsConstructor &&
            methodDecl.ParentDecl is TypeDecl parentTypeForRouteC &&
            RouteCSortShapeEligibility.IsRouteCSortShapeEligible(methodDecl, parentTypeForRouteC, out _))
        {
            return ValidationResult.RoutedElsewhere(
                "Routed to Route C per-V KeyPath sort specialization.");
        }

        if (!methodDecl.IsConstructor &&
            MethodValidationGates.HasUnsupportedProtocolConstraints(methodDecl, _typeDatabase))
        {
            return ValidationResult.Skip(SkipReason.GenericProtocolConstraint,
                MethodValidationGates.DescribeUnsupportedProtocolConstraints(methodDecl, _typeDatabase, "Method"));
        }

        // Constrained-extension method on a generic parent — same routing as the
        // property-side gate at ValidatePropertyEmission: the open-generic class
        // can't dispatch among per-concrete specializations of the same overload,
        // and the closed-generic mangled symbol is bound to a single instantiation,
        // so we suppress the open-generic emission and let ConstrainedExtensionEmitter
        // re-surface each specialization as a closed-generic extension method.
        // Mirrors the property gate at lines 345-362 below.
        //
        // The emitter only handles a subset (zero-arg sync non-throwing — see
        // IsEmittableConstrainedExtensionMethod). Methods outside that subset
        // still need to be suppressed at the open-generic level, but they should
        // surface as a proper skip with reason rather than RoutedElsewhere —
        // otherwise an unsupported variant disappears from the diagnostic surface
        // entirely.
        if (!methodDecl.IsConstructor &&
            !methodDecl.IsAccessor &&
            !methodDecl.IsSubscriptAccessor &&
            methodDecl.ParentDecl is TypeDecl methodConstrainedParent &&
            methodConstrainedParent.IsGeneric &&
            ConstrainedExtensionEmitter.HasParentExtensionSameTypeConstraint(methodDecl, methodConstrainedParent))
        {
            // A pin that cannot close the parent on its own — another parent parameter stays open
            // or is pinned too, or the pin hangs off an associated type — has no closed spelling
            // this emitter can produce. It must still stop here: the open-generic wrapper would
            // call a member that only exists under the extension's where-clause.
            if (ConstrainedExtensionEmitter.ExtractSameTypeConstraintForMethod(methodDecl) == null)
            {
                // Same split the property arm makes below: a direct pin on a multi-parameter parent
                // is withheld from the open-generic level only, because the concrete-specialization
                // emitter re-surfaces it on each closed parent tuple, so the member still binds.
                if (ConstrainedExtensionEmitter.HasUnclosableDirectParentPin(methodDecl))
                {
                    return ValidationResult.Skip(
                        SkipReason.UnsupportedSignature,
                        $"Constrained-extension method '{methodDecl.Name}' on generic type '{methodConstrainedParent.Name}' pins a generic parameter of a multi-parameter parent to a concrete type, so it has no open-generic form; it is emitted per closed parent instantiation as a concrete-specialization extension method.");
                }

                return ValidationResult.Skip(
                    SkipReason.UnsupportedSignature,
                    $"Constrained-extension method '{methodDecl.Name}' on generic type '{methodConstrainedParent.Name}' is only available where a parent generic parameter is pinned to a concrete type, and that pin hangs off an associated type rather than naming a parent generic argument, so no closed parent spelling satisfies it.");
            }

            if (ConstrainedExtensionEmitter.IsEmittableConstrainedExtensionMethod(methodDecl))
            {
                // A keyword-spelled pin on a constrained parent leaves an instance method no closed
                // receiver to extend, so the emitter withholds it; report it here rather than as routed.
                if (ConstrainedExtensionEmitter.WithholdsPinnedInstanceMember(
                        methodConstrainedParent, ConstrainedExtensionEmitter.ExtractSameTypeConstraintForMethod(methodDecl)!,
                        methodDecl.MethodType == MethodType.Static, _typeDatabase, out var withheldDetails))
                {
                    return ValidationResult.Skip(
                        SkipReason.UnsatisfiedGenericConstraint,
                        $"Constrained-extension method '{methodDecl.Name}' is withheld {withheldDetails}, so no closed-generic extension method can take it.");
                }

                return ValidationResult.RoutedElsewhere(
                    $"Constrained-extension method '{methodDecl.Name}' on generic type '{methodConstrainedParent.Name}' is suppressed at the open-generic class level; emitted as a closed-generic extension method via ConstrainedExtensionEmitter.");
            }

            return ValidationResult.Skip(
                SkipReason.UnsupportedSignature,
                $"Constrained-extension method '{methodDecl.Name}' on generic type '{methodConstrainedParent.Name}' is out of scope for ConstrainedExtensionEmitter (initial scope: zero-argument sync non-throwing public methods). Method has parameters, async/throws, or non-public visibility.");
        }

        // Constrained-extension WRAPPER skip on a generic parent — the planning-time
        // mirror of the two emit-time bails in MethodWrapperEmitter.EmitSwiftMethodWrapper.
        // A method whose unconstrained conformance wrapper cannot be emitted must be skipped
        // HERE, before MethodHandler Phase-1 promotes an SBW_ @_cdecl symbol the wrapper-emit
        // never registers — otherwise the C# emit rolls back transactionally and the member
        // surfaces as a mis-classified MissingWrapperSymbol row with a false "stripped during
        // wrapper compilation" workaround. Two arms, distinguished by Details:
        //   (a) an unconstrained extension method collides with a same-name overload on the
        //       parent (the wrapper cannot disambiguate); or
        //   (b) the method carries generic constraints narrower than its parent declares (the
        //       wrapper conformance extension is emitted without a where-clause, so the
        //       constrained method is invisible at the call site — an object-mapping library's
        //       `Mapper where N: ImmutableMappable` shape, which the same-type gate above
        //       misses because ExtractSameTypeConstraintForMethod only sees `where N == …`).
        // The emit-time bails stay as defense-in-depth. Both predicates read only
        // env.MethodDecl + the parent TypeDecl (no marshaled/promoted state), so a throwaway
        // pre-Marshal MethodEnvironment yields the same decision the emitter would.
        if (!methodDecl.IsConstructor &&
            !methodDecl.IsAccessor &&
            !methodDecl.IsSubscriptAccessor &&
            methodDecl.ParentDecl is TypeDecl constrainedWrapperParent &&
            constrainedWrapperParent.IsGeneric)
        {
            var wrapperProbeEnv = new MethodEnvironment(methodDecl, _typeDatabase);
            if (MethodWrapperEmitter.WouldGenericStaticDispatchSkipForExtensionCollision(
                    wrapperProbeEnv, constrainedWrapperParent, out var collisionSwiftName))
            {
                return ValidationResult.Skip(SkipReason.ConstrainedExtensionWrapper,
                    $"Extension method '{collisionSwiftName}' on generic type '{constrainedWrapperParent.Name}' collides with a same-name overload on the parent; the unconstrained conformance wrapper cannot disambiguate (conditional-conformance wrapper not yet supported).");
            }

            // A static behind a narrowing constraint never reaches the wrapper: the static-dispatch
            // gate turns it away with the same predicate, so it keeps its direct call, and the ABI
            // floor decides whether that call is sound. Skipping it here would drop a member that
            // still binds.
            if (methodDecl.MethodType != MethodType.Static
                && MethodWrapperEmitter.WouldGenericStaticDispatchSkipForNarrowerConstraint(
                    wrapperProbeEnv, constrainedWrapperParent, out var narrowerSwiftName))
            {
                return ValidationResult.Skip(SkipReason.ConstrainedExtensionWrapper,
                    $"Method '{narrowerSwiftName}' on generic type '{constrainedWrapperParent.Name}' declares generic constraints narrower than its parent; the wrapper conformance extension is unconstrained, so the method is invisible at the call site (conditional-conformance wrapper not yet supported).");
            }
        }

        // ── Gate 5: Bound generic gates (non-accessor only) ──
        // Accessors skip these checks — MethodHandler wraps the accessor check in `if (!isAccessor)`.
        // Only checks that are pure skip gates; existential type arg checks stay in handlers
        // because they accumulate state for bypass/bridge fallback logic.
        if (!methodDecl.IsAccessor)
        {
            var boundGenericsHandler = new BoundGenericsHandler(_typeDatabase);
            // CSSignature[0] is the return slot; the rest are parameters. Parameter-direction
            // generics have stricter gates (e.g., Swift.Result is unsupported outbound).
            for (int i = 0; i < methodDecl.CSSignature.Count; i++)
            {
                var argument = methodDecl.CSSignature[i];
                bool isParameterPosition = i != 0;

                // Bare generic usage (generic declaration used without type arguments)
                if (boundGenericsHandler.HasBareGenericUsage(argument.SwiftTypeSpec, methodDecl.ModuleDecl))
                {
                    return ValidationResult.Skip(SkipReason.UnsupportedSignature,
                        $"Type '{argument.SwiftTypeSpec}' contains generic declaration used without type arguments.");
                }

                if (!boundGenericsHandler.IsBoundGeneric(argument))
                    continue;

                // Non-ISwiftObject bound generic type argument
                if (boundGenericsHandler.HasNonSwiftObjectGenericArg(argument.SwiftTypeSpec, isParameterPosition))
                {
                    return ValidationResult.Skip(SkipReason.UnsatisfiedGenericConstraint,
                        "Bound generic contains type argument that cannot satisfy C# ISwiftObject constraint.");
                }

                // Unsatisfied generic constraint
                if (boundGenericsHandler.TryGetFirstUnsatisfiedConstraint(argument.SwiftTypeSpec, methodDecl, out var constraintDetails))
                {
                    return ValidationResult.Skip(SkipReason.UnsatisfiedGenericConstraint, constraintDetails);
                }
            }
        }

        // ── Gate 5b: Tuple parameters that are not cdecl-buffer-marshallable ──
        // A non-empty tuple parameter forces the @_cdecl wrapper path (IsParamTypeCdeclRequired:
        // ValueTuple has StructLayout.Auto), and the wrapper's ONLY sound tuple transport is the
        // CdeclTuple buffer: C# allocates a buffer via tuple metadata, writes each element at its
        // ABI offset, and passes an IntPtr the Swift wrapper reads back with assumingMemoryBound.
        // IsCdeclBufferMarshallableTuple names the element kinds that buffer supports (blittable
        // primitives, Swift.String, EC2+ composition existentials, pure Swift classes).
        //
        // EVERY other tuple parameter must fail closed here, for one of two reasons:
        //  - Convertible elements (class/non-frozen struct → IntPtr, existential → container,
        //    simple enum → underlying int, frozen-mem-mgmt struct → .Buffer): the P/Invoke type
        //    differs from the C# type and no per-element conversion is threaded to the call
        //    site — the raw public-typed tuple would CS1503.
        //  - Frozen-blittable non-primitive elements (Foundation.Data, custom frozen structs):
        //    P/Invoke type == C# type, so the declarations agree and BOTH sides compile — but
        //    the emission is ABI-garbage. CdeclParamMapper has no tuple category, so the Swift
        //    wrapper takes the tuple through its fallback arm as UnsafeRawPointer, while the
        //    C# supported-tuple arm declares the ValueTuple BY VALUE and no buffer is created
        //    (buffer emission is gated on the same buffer-marshallable predicate). A mismatch
        //    neither compiler can see; it fails at invocation time.
        // Buffer support for the second kind (write the frozen value at its metadata offset,
        // borrowed +0 with keep-alive, like the String slot) is the lift that would re-admit it.
        // Broader than the closure-side HasClosureUnsafeTupleElements (IntPtr subset only);
        // at the method/ctor level.
        var tupleHandler = new TupleHandler(_typeDatabase);
        foreach (var argument in methodDecl.CSSignature.Skip(1))
        {
            if (!tupleHandler.IsTuple(argument))
                continue;
            var tupleSpec = tupleHandler.GetTupleTypeSpec(argument)!;
            if (!tupleHandler.IsCdeclBufferMarshallableTuple(tupleSpec))
            {
                return ValidationResult.Skip(SkipReason.UnsupportedSignature,
                    $"Tuple parameter '{argument.Name}' has elements the @_cdecl tuple buffer cannot carry — per-element marshalling for this element kind is not yet implemented.");
            }
        }

        // ── Gate 5c: inout of an ABI-mismatched type combined with a large-Optional ──
        // An ABI-SAFE inout (Int32, frozen blittable struct) that also carries a large-Optional
        // parameter/return is claimed by MethodWrapperEmitter's cdecl path, which forwards the inout
        // correctly (CdeclParamMapper.MapInout: an UnsafeMutableRawPointer parameter + `&` call arg +
        // a deferred pointee write-back) — so it is NOT skipped here. The ordinary synchronous
        // method producer separately qualifies scalar String storage, but this early composition
        // gate does not opt in: it cannot assume that producer will be available for every
        // String-plus-large-Optional signature. Other ABI-mismatched inouts (class/ObjC-bridged,
        // protocol/existential, non-copyable, non-frozen) still have no wrapper path.
        // OptionalPointer routing declines these types as well (its guard
        // requires !HasInoutWithAbiMismatch, because OptionalPointerWrapperEmitter has no inout
        // awareness — it special-cases only the large-Optional arg and would drop a sibling inout).
        // Without a qualified wrapper, the method can fall to raw CallConvSwift, which drops
        // the inout modifier for an ObjC-bridged / enum parameter — passing the bridged object handle
        // *by value* where Swift expects the value's inout storage address (a silent ABI mismatch,
        // e.g. `inout IndexPath` calling with NSIndexPath.Handle). There is no correct emission path
        // for that combination, so skip the member cleanly here rather than emit a mis-forwarded binding.
        var inoutBoundGenerics = new BoundGenericsHandler(_typeDatabase);
        if (WrapperValidation.HasInoutWithAbiMismatch(methodDecl, _typeDatabase) &&
            (inoutBoundGenerics.HasLargeOptionalParams(methodDecl) ||
             inoutBoundGenerics.IsLargeOptionalReturn(methodDecl)))
        {
            return ValidationResult.Skip(SkipReason.UnsupportedSignature,
                "An inout String or an ABI-mismatched inout type (class/ObjC-bridged, " +
                "protocol/existential, non-copyable, or non-frozen) combined with a large-Optional " +
                "parameter or return has no qualified marshalling path. Scalar String support in " +
                "the ordinary method wrapper does not qualify this composition; the OptionalPointer " +
                "wrapper cannot forward these inouts and the direct fallback is not established safe.");
        }

        // ── Gate 5d: inout of a protocol existential ──
        // `inout any P` lowers in Swift to ONE pointer to the caller's existential storage —
        // for a class-bound (AnyObject-constrained) P as much as for an opaque one. Only the
        // BY-VALUE form differs between them: class-bound passes the [classRef][witnessTable]
        // pair in two registers, opaque passes the 5-word container indirectly. Verified by
        // reading the IR for both shapes rather than inferred from the mangled name.
        //
        // Nothing can bind that. MethodWrapperEmitter rejects an existential inout on the
        // @_cdecl path (WrapperValidation.HasInoutWithAbiMismatch is true for Protocol and
        // Existential type records), so the member necessarily falls to the raw CallConvSwift
        // P/Invoke — and the existential arm there selects the wire carrier from the parameter's
        // TYPE alone, declaring `ClassExistentialContainer1`/`ExistentialContainer1` BY VALUE and
        // building a fresh container at the call site. Swift then reads the class reference (or
        // the container's first word) as the address of mutable storage: a wild pointer write,
        // with the caller's variable never updated either.
        //
        // This is the sanctioned shape for a prediction gate rather than the verify-recover loop:
        // the mis-emission COMPILES on both sides — the public signature says `ref`, the P/Invoke
        // says by-value, and no compiler can see that the callee expects an address. Only the
        // register/indirection convention is wrong, which is exactly the soundness class the
        // prediction-gate freeze policy reserves for a gate.
        //
        // Binding it correctly is not merely a declaration change: the call would have to pin the
        // existential's storage across the call and, on return, re-wrap whatever Swift stored
        // there into a managed value — which for a C#-implemented conformer means a new proxy on
        // every call, dropping caller object identity even when the callee never assigns. Until
        // that write-back shape exists, refusing is the honest answer.
        //
        // `inout some P` is NOT this shape and must not be swept up: an opaque parameter is
        // sugar for a method-own generic parameter, so Swift passes a pointer to the CONCRETE
        // T's storage alongside a trailing witness table — a shape that already binds (projected
        // as `ref T0`, with T0Metadata/T0…PWT trailing arguments). Only the erased `any P`
        // container is refused here. The parser marks the desugared form on the ArgumentDecl
        // (`IsGeneric`) while the sugared ABI-dump dialect keeps the protocol in an opaque
        // ProtocolListTypeSpec, so both roots are carved out.
        foreach (var argument in methodDecl.CSSignature.Skip(1))
        {
            if (!argument.IsInOut) continue;
            if (argument.IsGeneric) continue;
            if (argument.SwiftTypeSpec is ProtocolListTypeSpec { IsOpaque: true }) continue;
            // A concrete class inout is also a pointer to mutable storage: the cell holds
            // the object reference, and Swift may replace it and release the displaced
            // reference. The direct SafeHandle/ObjC handle carrier instead passes the
            // object pointer itself. Both declarations compile, but Swift would read/write
            // the object's header as that cell. No current wrapper supplies an owning cell
            // and managed replacement writeback, so refuse at member admission.
            // Do not extend this to non-frozen structs: their handle points at VALUE storage.
            if (_typeDatabase.TryGetTypeRecord(argument.SwiftTypeSpec, out var inoutRecord) &&
                inoutRecord.Kind == TypeRecordKind.Class)
            {
                return ValidationResult.Skip(SkipReason.UnsupportedSignature,
                    $"inout parameter '{argument.Name}' is a class reference. Swift requires " +
                    "a pointer to mutable reference storage with replacement writeback, but " +
                    "the direct CallConvSwift fallback passes the object handle by value " +
                    "and no wrapper provides that storage and ownership contract.");
            }
            if (!CdeclParamMapper.IsProtocolExistentialType(argument.SwiftTypeSpec, _typeDatabase))
                continue;
            return ValidationResult.Skip(SkipReason.UnsupportedExistential,
                $"inout parameter '{argument.Name}' is a protocol existential. Swift passes " +
                "`inout any P` as a single pointer to the caller's existential storage, but the " +
                "@_cdecl wrapper declines the shape and the direct CallConvSwift fallback declares " +
                "the existential container by value — the callee would read the class reference as " +
                "a storage address and the caller's variable would never be written back.");
        }

        // ── Gate 6: Generic constructor own params (constructor only) ──
        // C# does not support generic constructors. If the constructor has method-own
        // generic parameters (not inherited from the parent type), skip it.
        if (methodDecl.IsConstructor && methodDecl.IsGeneric)
        {
            var typeParamNames = methodDecl.ParentDecl is TypeDecl td && td.IsGeneric
                ? new HashSet<string>(td.GenericParameters.Select(p => p.TypeName))
                : new HashSet<string>();
            bool hasMethodOwnGenericParams = methodDecl.GenericParameters
                .Any(p => !typeParamNames.Contains(p.TypeName));
            if (hasMethodOwnGenericParams)
            {
                return ValidationResult.Skip(SkipReason.UnsupportedSignature,
                    "C# does not support generic constructors with method-own type parameters.");
            }
        }

        // Gate 7: a ~Copyable value reachable only through a generic slot. Last in the chain for the
        // same reason as the receiver-carrier gate — a member a narrower gate already refuses keeps
        // that gate's more specific reason, and only one that would otherwise emit gets here.
        if (ReachesUnlowerableNonCopyable(
                methodDecl.CSSignature.Select(a => a.SwiftTypeSpec), methodDecl.ModuleDecl, out var ncOffending))
        {
            return UnlowerableNonCopyableSkip(ncOffending);
        }

        // Gate 9: a directly named ~Copyable parameter on an async member. Gate 7 admits it — a
        // named non-copyable type is the supported lane on a synchronous member — but the async
        // wrapper stages every non-frozen parameter into a copy buffer that outlives the suspension
        // point, which the value has no second owner to supply.
        if (WrapperValidation.AsyncParameterCopiesNonCopyable(methodDecl, _typeDatabase, out var asyncOffending))
        {
            return ValidationResult.Skip(SkipReason.NonCopyableThroughCopyingLane,
                WrapperValidation.DescribeAsyncParameterCopiesNonCopyable(asyncOffending));
        }

        return ValidationResult.Emit;
    }

    /// <summary>
    /// The report detail of an async member refused for its inout parameter
    /// <paramref name="inout"/> (gate 3d).
    /// </summary>
    internal static string AsyncInoutDetails(MethodDecl methodDecl, ArgumentDecl inout) =>
        (methodDecl.IsAsyncByIsolation
            ? "The member is isolated to an actor, so its binding awaits it from another task"
            : "The member is async, so its binding awaits it")
        + $"; its inout parameter '{(string.IsNullOrEmpty(inout.PrivateName) ? inout.Name : inout.PrivateName)}' would have to write back to caller storage across that await, which the async bridge has no way to hold. No binding is emitted.";

    /// <summary>
    /// Validates whether a property should be emitted. Consolidates property-level bound generic
    /// gates that were previously inline in PropertyHandler.Emit.
    /// </summary>
    /// <remarks>Stamps the validated property's identity onto the verdict; see
    /// <see cref="ValidateMethodEmission"/> for why the stamp lives at the entry point.</remarks>
    public ValidationResult ValidatePropertyEmission(PropertyDecl propertyDecl, ValidationContext? context)
    {
        var subject = DeclIdFactory.ForProperty(propertyDecl);
        return EmitterFaultGate.Denied(subject)
            ?? ValidatePropertyEmissionCore(propertyDecl, context).WithSubject(subject);
    }

    private ValidationResult ValidatePropertyEmissionCore(PropertyDecl propertyDecl, ValidationContext? context)
    {
        // Pattern 2 emission-time gate (mirrors ValidateMethodEmission). Property
        // accessors would be emitted with a @_cdecl wrapper that exposes the
        // property's declared type — if that type is internal, the wrapper won't
        // compile.
        if (TryCheckInternalTypeReach(propertyDecl, out var propertySkip))
            return propertySkip!;

        // Closure nested inside a collection (Array/Set/Dictionary) — the property-side
        // mirror of the method gate. A property typed e.g. `[Endpoint: [(Result) -> Void]]`
        // composes its accessor wire carrier from the element's `delegate*` PInvokeType
        // (CS0306) and has no FROM-Swift path to hand the element closures back as C#
        // delegates. Bare / Optional<Closure> properties are supported and NOT caught here.
        if (ClosureHandler.ContainsClosureNestedInCollection(propertyDecl.SwiftTypeSpec))
            return ValidationResult.Skip(SkipReason.UnsupportedClosure,
                "Property has a closure nested inside a collection (Array/Set/Dictionary); a collection of closures has no sound marshalling path (the wire carrier would be an illegal `delegate*` generic argument, and the runtime cannot reconstruct a C# delegate from a collection element).");

        // A collection Swift bridges to Objective-C that C# cannot bridge to match — the property
        // mirror of the method gate (ObjCContainerBridgeAgreement).
        if (ObjCContainerBridgeAgreement.Disagrees(propertyDecl.SwiftTypeSpec, _typeDatabase,
                propertyDecl.ParentDecl as TypeDecl, isParameter: false, out var propertyBridgeDetail))
            return ValidationResult.Skip(SkipReason.UnsupportedSignature, propertyBridgeDetail);

        // Direct-lane closure-callback argument ABI — the property mirror of the method gate.
        // A settable closure property hands the closure to Swift through a reverse CallConvSwift
        // trampoline; Swift passes a loadable callback argument by value in registers, and a shape
        // whose explosion this generator does not model would be read as an address. The refusal is
        // the setter's: a getter the invoke thunk carries keeps the property, emitted getter-only
        // (MemberEmissionValidator.IsGetterOnlyClosureProperty), and only a property with no other
        // accessor to keep is skipped here.
        if (ClosureEmitter.HasUnmodelledDirectLaneClosureAccessorArg(
                propertyDecl, new ClosureHandler(_typeDatabase), _typeDatabase, out var propertyDirectLaneGap)
            && !MemberEmissionValidator.IsGetterOnlyClosureProperty(propertyDecl, _typeDatabase, out _))
            return ValidationResult.Skip(SkipReason.UnsupportedClosure,
                MemberEmissionValidator.UnmodelledClosureSetterDetails(propertyDirectLaneGap));

        // Constrained-extension multi-specialization conflict — see
        // MemberEmissionValidator.CanEmitProperty for the full rationale. PropertyHandler.Emit
        // routes through this pipeline (not CanEmitProperty), so the gate must be repeated here
        // to keep the two paths in sync.
        if (propertyDecl.ParentDecl is TypeDecl constrainedExtensionParent && constrainedExtensionParent.IsGeneric)
        {
            int siblingCount = 0;
            foreach (var sibling in constrainedExtensionParent.Properties)
            {
                if (sibling.Name == propertyDecl.Name && sibling.IsStatic == propertyDecl.IsStatic)
                {
                    siblingCount++;
                    if (siblingCount > 1)
                        break;
                }
            }
            if (siblingCount > 1)
            {
                return ValidationResult.Skip(SkipReason.UnsupportedType,
                    $"Multiple constrained-extension specializations of '{propertyDecl.Name}' on generic type '{constrainedExtensionParent.Name}' cannot be dispatched via C# generics.");
            }

            // Dependent-member same-type constraint mirror of MemberEmissionValidator.CanEmitProperty:
            // a property declared on `extension Parent where T.Assoc == Concrete` is only
            // satisfiable for one specific parent instantiation, but the constraint targets
            // an associated type rather than the parent generic argument itself. The
            // closed-extension path cannot re-surface it (no single concrete parent type arg
            // satisfies the constraint), and emitting at the open-generic level produces an
            // unsatisfiable `_SBW_PG_*` conformance extension that fails the Swift wrapper
            // build. Drop it from emission entirely.
            // A direct pin on a multi-parameter parent is withheld from the open-generic level only:
            // the concrete-specialization emitter re-surfaces it on each closed parent tuple, so the
            // member still binds. This records where it went, not that it was lost.
            if (ConstrainedExtensionEmitter.HasUnclosableDirectParentPin(propertyDecl))
            {
                return ValidationResult.Skip(SkipReason.UnsupportedType,
                    $"Constrained-extension property '{propertyDecl.Name}' on generic type '{constrainedExtensionParent.Name}' pins a generic parameter of a multi-parameter parent to a concrete type, so it has no open-generic form; it is emitted per closed parent instantiation as a concrete-specialization extension method.");
            }

            if (ConstrainedExtensionEmitter.HasParentExtensionSameTypeConstraint(propertyDecl))
            {
                return ValidationResult.Skip(SkipReason.UnsupportedType,
                    $"Constrained-extension property '{propertyDecl.Name}' on generic type '{constrainedExtensionParent.Name}' requires a dependent-member same-type constraint on a parent associated type (e.g. `where Value.ValueType == Concrete`); not re-surfaceable as a closed-generic extension method and would emit an unsatisfiable protocol-group conformance at the open-generic level.");
            }

            // Protocol-kind narrowing on a parent-declared generic parameter — the
            // property-side mirror of MethodWrapperEmitter.WouldGenericStaticDispatchSkipForNarrowerConstraint.
            // A property declared on `extension Box where Base : UIView` carries the extra
            // `: UIView` constraint on its accessor's OWN generic signature while the parent
            // leaves Base unconstrained. The generated instance-class-dispatch conformance
            // (`extension Box: _SBW_PG_<hash> {}`) is emitted UNCONDITIONALLY, so swiftc
            // rejects it because the getter is only available under the extension's
            // where-clause — a wrapper the verify-recover loop soundly withdraws as an
            // EmitterFault. Predict it here so the pipeline never promotes an SBW_ symbol
            // the wrapper build later withdraws.
            //
            // Kind separation with the gate just above is deliberate and load-bearing: a
            // same-type ConcreteType constraint (`where Base == Concrete`, direct OR
            // dependent-member) already returned above via HasParentExtensionSameTypeConstraint —
            // the DIRECT variant is then RE-SURFACED as a closed-generic extension by
            // ConstrainedExtensionEmitter, so it must NOT be re-skipped here. Because this
            // gate is only reached when no ConcreteType conformance exists, the narrowing
            // predicate fires exclusively on the Protocol-kind (`: X`) shape that has no
            // closed-generic re-surfacing path. Reads every accessor's generic params, so
            // static and instance properties are both covered (both dispatch paths emit an
            // unconditional conformance extension).
            var accessorGenericParams = propertyDecl.Accessors.SelectMany(a => a.Method.GenericParameters);
            if (WrapperValidation.GenericParamsNarrowParentConstraints(accessorGenericParams, constrainedExtensionParent))
            {
                return ValidationResult.Skip(SkipReason.ConstrainedExtensionWrapper,
                    $"Property '{propertyDecl.Name}' on generic type '{constrainedExtensionParent.Name}' declares a protocol/superclass generic constraint (e.g. `where Base : X`) narrower than its parent; the wrapper conformance extension is emitted unconditionally, so the accessor is invisible at the call site (conditional-conformance wrapper not yet supported).");
            }
        }

        // A concrete property on a generic Swift struct has no safe direct fallback when the
        // static wrapper cannot reconstruct the parent metatype. Descriptor-backed PWTs are
        // supported only when every descriptor exists; over-threshold metadata/PWT vectors are
        // packed by the property helper. Refuse only a genuinely unconstructable metatype.
        if (GenericDispatchEmitter.HasUnsupportedConcreteStructPropertyHelper(
                propertyDecl, _typeDatabase, out var genericStructHelperDetails))
        {
            return ValidationResult.Skip(SkipReason.GenericTypeCallback, genericStructHelperDetails);
        }

        // Bare generic usage (generic declaration used without type arguments)
        var boundGenericsHandler = new BoundGenericsHandler(_typeDatabase);
        if (boundGenericsHandler.HasBareGenericUsage(propertyDecl.SwiftTypeSpec, propertyDecl.ModuleDecl))
        {
            return ValidationResult.Skip(SkipReason.UnsupportedSignature,
                $"Type '{propertyDecl.SwiftTypeSpec}' contains generic declaration used without type arguments.");
        }

        // Bound generic property type gates
        if (boundGenericsHandler.IsBoundGeneric(propertyDecl))
        {
            // Non-ISwiftObject bound generic type argument
            if (boundGenericsHandler.HasNonSwiftObjectGenericArg(propertyDecl.SwiftTypeSpec))
            {
                return ValidationResult.Skip(SkipReason.UnsatisfiedGenericConstraint,
                    "Bound generic contains type argument that cannot satisfy C# ISwiftObject constraint.");
            }

            // Unsatisfied generic constraint
            if (boundGenericsHandler.TryGetFirstUnsatisfiedConstraint(propertyDecl.SwiftTypeSpec, propertyDecl, out var constraintDetails))
            {
                return ValidationResult.Skip(SkipReason.UnsatisfiedGenericConstraint, constraintDetails);
            }
        }

        // P8 (concrete-side mirror): Optional existential whose inner protocol is not in
        // the TypeDatabase. ExistentialHandler.GetPublicExistentialType falls back to
        // "object", which means we can't faithfully marshal
        // SwiftOptional<ExistentialContainer> into a meaningful C# nullable type. The
        // protocol-side equivalent lives in MemberGateEvaluator.EvaluateProperty (also
        // tagged P8) — both paths must agree, otherwise the conforming class skips the
        // property while the protocol interface still declares it as `object?` and we
        // get CS0535.
        //
        // PropertyHandler.cs:227-238 has an inline copy of this same check that catches
        // it during emission; centralizing it here means the inline guard is now a
        // belt-and-braces backstop rather than the sole authoritative gate. New callers
        // of ValidatePropertyEmission inherit the protection automatically.
        var existentialHandler = new ExistentialHandler(_typeDatabase);
        if (existentialHandler.IsOptionalExistential(propertyDecl.SwiftTypeSpec))
        {
            var innerProtocolList = existentialHandler.UnwrapOptionalExistential(propertyDecl.SwiftTypeSpec);
            if (innerProtocolList != null &&
                existentialHandler.GetPublicExistentialType(innerProtocolList) == "object")
            {
                return ValidationResult.Skip(SkipReason.AnyTypeFallback,
                    "Optional existential inner protocol not in TypeDatabase — falls back to object.");
            }
        }

        // @objc protocol existential nested in a container/tuple/closure — unsupported ABI.
        // Bare `any P` / `Optional<any P>` property types marshal correctly (single ObjC object
        // pointer) and are NOT caught here; only nested positions route through the
        // ExistentialContainer1 carrier that fails for @objc. Concrete-path mirror of the
        // CanEmitProperty gate. Fail closed.
        if (ExistentialHandler.HasUnsupportedObjCProtocolExistentialPosition(propertyDecl.SwiftTypeSpec, _typeDatabase))
        {
            return ValidationResult.Skip(SkipReason.UnsupportedExistential,
                "Property has an @objc protocol existential in an unsupported nested position (container/tuple/closure); only bare `any P` / `Optional<any P>` are supported.");
        }

        // Receiver-carrier mirror of the method path's Gate 4b. A property accessor takes the
        // same `self` an instance method does, so a generic parent that projects as a C# value
        // struct leaves it with no expressible receiver either. Last in the chain on purpose:
        // a member that a narrower gate above already refuses keeps that gate's more specific
        // reason, and only a member that would otherwise emit reaches this one.
        if (!propertyDecl.IsStatic &&
            ParentHasNoInstanceReceiverCarrier(propertyDecl.ParentDecl) &&
            !PropertyWrapperEmitter.CanUsePinnedGenericValueReceiver(propertyDecl, _typeDatabase))
        {
            return NoInstanceReceiverCarrierSkip();
        }

        // Same last-in-chain ~Copyable-through-a-generic-slot gate the method path carries; a
        // property's type is its whole signature.
        if (ReachesUnlowerableNonCopyable(
                new[] { propertyDecl.SwiftTypeSpec }, propertyDecl.ModuleDecl, out var ncOffending))
        {
            return UnlowerableNonCopyableSkip(ncOffending);
        }

        // The copying-lane half of the same gate — a property whose type is a closure or a tuple
        // that reaches a ~Copyable value.
        if (ReachesNonCopyableThroughCopyingLane(
                new[] { propertyDecl.SwiftTypeSpec }, propertyDecl.ModuleDecl, out var laneOffending))
        {
            return NonCopyableCopyingLaneSkip(laneOffending);
        }

        return ValidationResult.Emit;
    }

    /// <summary>
    /// Validates whether a subscript should be emitted: the Pattern 2 emission-time gate,
    /// member-level visibility, and the non-primitive-element tuple gates (index
    /// parameters and tuple returns). Other subscript validation (AnyType, complex index
    /// params, dedup) lives in <c>SubscriptHandler.EmitSubscripts</c>.
    /// </summary>
    /// <remarks>Stamps the validated subscript's identity onto the verdict; see
    /// <see cref="ValidateMethodEmission"/> for why the stamp lives at the entry point.</remarks>
    public ValidationResult ValidateSubscriptEmission(SubscriptDecl subscriptDecl, ValidationContext? context)
    {
        var subject = DeclIdFactory.ForSubscript(subscriptDecl);
        return EmitterFaultGate.Denied(subject)
            ?? ValidateSubscriptEmissionCore(subscriptDecl, context).WithSubject(subject);
    }

    private ValidationResult ValidateSubscriptEmissionCore(SubscriptDecl subscriptDecl, ValidationContext? context)
    {
        // Member-level visibility gate (mirrors the method/property paths). A
        // @usableFromInline internal or @_spi subscript with an all-public signature would
        // otherwise emit a C# indexer whose Swift-side @_cdecl wrapper references a symbol
        // the module doesn't export, which fails wrapper compilation.
        if (subscriptDecl.IsSpiProtected)
            return ValidationResult.Skip(SkipReason.ModuleInternal, "@_spi subscript suppressed from bindings.");

        if (subscriptDecl.IsModuleInternal)
            return ValidationResult.Skip(SkipReason.ModuleInternal, "Internal subscript suppressed from bindings.");

        if (TryCheckInternalTypeReach(subscriptDecl, out var subscriptSkip))
            return subscriptSkip!;

        // Closure nested inside a collection (Array/Set/Dictionary) in an index parameter or
        // the element type — same unbindable shape as the method/property gates (illegal
        // `delegate*` wire carrier + no FROM-Swift delegate reconstruction).
        if (ClosureHandler.ContainsClosureNestedInCollection(subscriptDecl.ReturnTypeSpec) ||
            subscriptDecl.IndexParameters.Any(p => ClosureHandler.ContainsClosureNestedInCollection(p.SwiftTypeSpec)))
            return ValidationResult.Skip(SkipReason.UnsupportedClosure,
                "Subscript has a closure nested inside a collection (Array/Set/Dictionary) in its element type or an index parameter; a collection of closures has no sound marshalling path (the wire carrier would be an illegal `delegate*` generic argument, and the runtime cannot reconstruct a C# delegate from a collection element).");

        // A collection Swift bridges to Objective-C that C# cannot bridge to match — the subscript
        // mirror of the method gate (ObjCContainerBridgeAgreement).
        if (ObjCContainerBridgeAgreement.Disagrees(subscriptDecl.ReturnTypeSpec, _typeDatabase,
                subscriptDecl.ParentDecl as TypeDecl, isParameter: false, out var subscriptBridgeDetail))
            return ValidationResult.Skip(SkipReason.UnsupportedSignature, subscriptBridgeDetail);
        foreach (var index in subscriptDecl.IndexParameters)
        {
            if (ObjCContainerBridgeAgreement.Disagrees(index.SwiftTypeSpec, _typeDatabase,
                    subscriptDecl.ParentDecl as TypeDecl, isParameter: true, out var indexBridgeDetail))
                return ValidationResult.Skip(SkipReason.UnsupportedSignature, indexBridgeDetail);
        }

        // A closure element handed back by the getter. A returned closure is invocable only through
        // the cdecl invoke thunk, and the subscript accessors have no thunk lane: the getter returns
        // the closure at its natural abstraction and C# could only call it through a raw
        // Swift-convention function pointer, which crashes on Mono and is the wrong abstraction for
        // any argument or result passed indirectly.
        if (subscriptDecl.ReturnTypeSpec is ClosureTypeSpec
            || new ClosureHandler(_typeDatabase).IsOptionalClosure(subscriptDecl.ReturnTypeSpec))
            return ValidationResult.Skip(SkipReason.UnsupportedClosure,
                MemberEmissionValidator.ReturnedClosureRefusalDetails(
                    "a subscript getter has no invoke thunk to call the returned closure through"));

        // Direct-lane closure-callback argument ABI — the subscript mirror of the method gate. An
        // index parameter travels into Swift on both accessors and the element type does so on the
        // setter, each through a reverse CallConvSwift trampoline whose loadable arguments arrive in
        // registers rather than behind an address.
        if (ClosureEmitter.HasUnmodelledDirectLaneClosureAccessorArg(
                subscriptDecl, new ClosureHandler(_typeDatabase), out var subscriptDirectLaneGap))
            return ValidationResult.Skip(SkipReason.UnsupportedClosure,
                subscriptDirectLaneGap.Describe("Subscript closure parameter"));

        // @objc protocol existential nested in a container/tuple/closure in the element type or an
        // index parameter — the concrete-subscript mirror of the property gate above and of the
        // protocol subscript gate (MemberGateEvaluator S5b). Swift lays each such element out as one
        // 8-byte object pointer, but the accessor carries it as a 40-byte ExistentialContainer1, so
        // the emitted indexer compiles and over-reads the collection. Fail closed.
        if (subscriptDecl.IndexParameters.Select(p => p.SwiftTypeSpec).Prepend(subscriptDecl.ReturnTypeSpec)
                .Any(spec => ExistentialHandler.HasUnsupportedObjCProtocolExistentialPosition(spec, _typeDatabase)))
            return ValidationResult.Skip(SkipReason.UnsupportedExistential,
                "Subscript has an @objc protocol existential in an unsupported nested position (container/tuple/closure); only bare `any P` / `Optional<any P>` are supported.");

        // ── Tuple index parameters / tuple returns with any non-primitive element ──
        // The subscript path P/Invokes the raw dispatch thunk directly: there is no @_cdecl
        // tuple buffer transport (the method gate's cdecl buffer) and no per-element
        // conversion layer, so non-primitive elements break in every position:
        //   • index params / setter newValue: the public indexer projects element types
        //     (String → string, Data → byte[]) while the accessor method and P/Invoke keep
        //     the raw tuple type — the emitted indexer body doesn't compile (CS1503);
        //   • class elements: the accessor declares the wrapper type in its tuple while the
        //     P/Invoke declares ValueTuple<IntPtr, …> — the accessor body doesn't compile;
        //   • get-only returns: the getter's per-element conversions assume
        //     wrapper-decomposed IntPtr elements, but the raw thunk returns raw element
        //     values (CS0030/CS1503);
        //   • and even a type-consistent emission would pass/return the tuple as a by-value
        //     StructLayout.Auto ValueTuple under CallConvSwift — indeterminate ABI.
        // All-primitive tuples (raw == public == P/Invoke representation) keep today's
        // emission. Deliberately NARROWER than the method gate's
        // IsCdeclBufferMarshallableTuple: the method path's buffer transport carries
        // String/class/existential elements per-slot; this path has no such transport.
        var subscriptTupleHandler = new TupleHandler(_typeDatabase);
        foreach (var indexParam in subscriptDecl.IndexParameters)
        {
            if (!subscriptTupleHandler.IsTuple(indexParam))
                continue;
            var indexTupleSpec = subscriptTupleHandler.GetTupleTypeSpec(indexParam)!;
            if (!subscriptTupleHandler.IsAllPrimitiveTuple(indexTupleSpec))
            {
                return ValidationResult.Skip(SkipReason.UnsupportedSignature,
                    $"Tuple index parameter '{indexParam.Name}' has non-primitive elements the subscript marshalling path cannot carry — per-element marshalling for this element kind is not yet implemented.");
            }
        }
        if (subscriptDecl.ReturnTypeSpec is TupleTypeSpec returnTupleSpec &&
            !returnTupleSpec.IsEmptyTuple &&
            !subscriptTupleHandler.IsAllPrimitiveTuple(returnTupleSpec))
        {
            return ValidationResult.Skip(SkipReason.UnsupportedSignature,
                "Subscript return type is a tuple with non-primitive elements the accessor marshalling path cannot carry — per-element marshalling for this element kind is not yet implemented.");
        }

        // Receiver-carrier mirror of the method path's Gate 4b, through the third entry point
        // that takes a `self`. Same placement rationale as the property arm.
        if (!subscriptDecl.IsStatic &&
            ParentHasNoInstanceReceiverCarrier(subscriptDecl.ParentDecl))
        {
            return NoInstanceReceiverCarrierSkip();
        }

        // Same last-in-chain ~Copyable-through-a-generic-slot gate, over index parameters and the
        // element type together.
        if (ReachesUnlowerableNonCopyable(
                subscriptDecl.IndexParameters.Select(p => p.SwiftTypeSpec).Prepend(subscriptDecl.ReturnTypeSpec),
                subscriptDecl.ModuleDecl, out var ncOffending))
        {
            return UnlowerableNonCopyableSkip(ncOffending);
        }

        // The copying-lane half of the same gate, over the same index/element specs.
        if (ReachesNonCopyableThroughCopyingLane(
                subscriptDecl.IndexParameters.Select(p => p.SwiftTypeSpec).Prepend(subscriptDecl.ReturnTypeSpec),
                subscriptDecl.ModuleDecl, out var laneOffending))
        {
            return NonCopyableCopyingLaneSkip(laneOffending);
        }

        return ValidationResult.Emit;
    }

    /// <summary>
    /// True when an instance member of <paramref name="parentDecl"/> has no expressible
    /// receiver. A <c>@frozen</c> generic struct that stores none of its type parameters and
    /// holds no reference-bearing field projects to a plain C# <c>struct</c>: no <c>Payload</c>
    /// SafeHandle, and an explicitly-implemented <c>ISwiftObject.SwiftHandle</c> that throws.
    /// Neither receiver form an instance member can emit exists for such a parent — the
    /// open-generic surface renders <c>SwiftSelf&lt;{Parent}&gt;</c> on a NON-generic
    /// <c>{Parent}_PInvoke</c> class that cannot name the parent's own generic parameter, and
    /// the specialization route names a carrier that is either absent or throws.
    /// </summary>
    /// <remarks>Methods, properties and subscripts each validate through their own entry
    /// point but share this one receiver, so the condition lives here rather than being
    /// restated three times where it could drift apart.</remarks>
    private bool ParentHasNoInstanceReceiverCarrier(BaseDecl? parentDecl)
        => parentDecl is TypeDecl { IsGeneric: true } parentTypeDecl &&
           ConcreteProtocolSpecializationEmitter.ParentProjectsAsValueStruct(
               parentTypeDecl, _typeDatabase);

    /// <summary>
    /// The single skip verdict behind <see cref="ParentHasNoInstanceReceiverCarrier"/>, so the
    /// three member kinds report the same reason and wording. The wording stays kind-neutral
    /// because the skip marker already names the member kind ahead of this detail.
    /// </summary>
    /// <summary>
    /// This pipeline's view of <see cref="WrapperValidation.ReachesUnlowerableNonCopyable"/> — the
    /// shared refusal for a <c>~Copyable</c> value no emission path can move rather than copy. The
    /// condition itself lives on <see cref="WrapperValidation"/>, alongside the <c>~Copyable</c>
    /// oracle it is keyed on, because protocol requirements are refused by
    /// <c>MemberGateEvaluator</c> without ever passing through this pipeline; a second copy here
    /// could drift into letting one front end's members reach the trap.
    /// </summary>
    private bool ReachesUnlowerableNonCopyable(
        IEnumerable<TypeSpec?> signatureSpecs, ModuleDecl? moduleDecl, out string offending)
        => WrapperValidation.ReachesUnlowerableNonCopyable(
            signatureSpecs, _typeDatabase, moduleDecl, out offending);

    /// <summary>
    /// The skip verdict behind <see cref="ReachesUnlowerableNonCopyable"/>, so the three member
    /// kinds report the same reason and wording protocol requirements report.
    /// </summary>
    private static ValidationResult UnlowerableNonCopyableSkip(string offending)
        => ValidationResult.Skip(SkipReason.NonCopyableThroughGenericSlot,
            WrapperValidation.DescribeUnlowerableNonCopyable(offending));

    /// <summary>
    /// This pipeline's view of
    /// <see cref="WrapperValidation.ReachesNonCopyableThroughCopyingLane"/>, kept beside the
    /// generic-slot shim for the same reason: <c>MemberGateEvaluator</c> refuses protocol
    /// requirements without passing through this pipeline, so the condition itself has to live on
    /// <see cref="WrapperValidation"/> where both front ends read the one copy.
    /// </summary>
    private bool ReachesNonCopyableThroughCopyingLane(
        IEnumerable<TypeSpec?> signatureSpecs, ModuleDecl? moduleDecl, out string offending)
        => WrapperValidation.ReachesNonCopyableThroughCopyingLane(
            signatureSpecs, _typeDatabase, moduleDecl, out offending);

    /// <summary>
    /// The skip verdict behind <see cref="ReachesNonCopyableThroughCopyingLane"/>.
    /// </summary>
    private static ValidationResult NonCopyableCopyingLaneSkip(string offending)
        => ValidationResult.Skip(SkipReason.NonCopyableThroughCopyingLane,
            WrapperValidation.DescribeNonCopyableThroughCopyingLane(offending));

    private static ValidationResult NoInstanceReceiverCarrierSkip()
        => ValidationResult.Skip(SkipReason.GenericTypeCallback,
            "Instance member of a generic parent that projects as a C# value struct: the " +
            "receiver has no carrier — there is no Payload SafeHandle, the ISwiftObject " +
            "SwiftHandle throws, and the open-generic P/Invoke cannot name the parent's own " +
            "generic parameter in its SwiftSelf<> argument.");

    /// <summary>
    /// Shared Pattern 2 emission-time predicate — signature reaches a name in
    /// <see cref="ModuleDecl.InternalTypeNames"/>. No-ops when the module hasn't
    /// populated the set (e.g. unit tests that construct ModuleDecls directly), so
    /// existing tests stay green.
    /// </summary>
    private static bool TryCheckInternalTypeReach(MethodDecl methodDecl, out ValidationResult? skip)
    {
        skip = null;
        var internalTypeNames = methodDecl.ModuleDecl?.InternalTypeNames;
        var moduleName = methodDecl.ModuleDecl?.Name;
        if (internalTypeNames is null || internalTypeNames.Count == 0 || string.IsNullOrEmpty(moduleName))
            return false;
        var effectiveNames = ExcludeParentTypeNamesForWrapperFreeMethod(internalTypeNames, methodDecl);
        if (effectiveNames.Count == 0)
            return false;
        if (!InternalTypeReferenceWalker.SignatureReachesInternalType(methodDecl, effectiveNames, moduleName))
            return false;
        skip = ValidationResult.Skip(SkipReason.Pattern2InternalTypeReach,
            "Signature reaches a @usableFromInline internal (or otherwise-suppressed) type; Swift wrapper cannot expose it.");
        return true;
    }

    private static bool TryCheckInternalTypeReach(PropertyDecl propertyDecl, out ValidationResult? skip)
    {
        skip = null;
        var internalTypeNames = propertyDecl.ModuleDecl?.InternalTypeNames;
        var moduleName = propertyDecl.ModuleDecl?.Name;
        if (internalTypeNames is null || internalTypeNames.Count == 0 || string.IsNullOrEmpty(moduleName))
            return false;
        if (!InternalTypeReferenceWalker.SignatureReachesInternalType(propertyDecl, internalTypeNames, moduleName))
            return false;
        skip = ValidationResult.Skip(SkipReason.Pattern2InternalTypeReach,
            "Property type reaches a @usableFromInline internal (or otherwise-suppressed) type; Swift wrapper cannot expose it.");
        return true;
    }

    private static bool TryCheckInternalTypeReach(SubscriptDecl subscriptDecl, out ValidationResult? skip)
    {
        skip = null;
        var internalTypeNames = subscriptDecl.ModuleDecl?.InternalTypeNames;
        var moduleName = subscriptDecl.ModuleDecl?.Name;
        if (internalTypeNames is null || internalTypeNames.Count == 0 || string.IsNullOrEmpty(moduleName))
            return false;
        if (!InternalTypeReferenceWalker.SignatureReachesInternalType(subscriptDecl, internalTypeNames, moduleName))
            return false;
        skip = ValidationResult.Skip(SkipReason.Pattern2InternalTypeReach,
            "Subscript signature reaches a @usableFromInline internal (or otherwise-suppressed) type; Swift wrapper cannot expose it.");
        return true;
    }

    /// <summary>
    /// Removes the parent type's short and module-qualified names from the effective
    /// internal-type set ONLY when the method is a failable initializer on a non-frozen
    /// struct — the one shape that <see cref="ConstructorWrapperEmitter"/> skips and
    /// routes through direct CallConvSwift to the dylib's mangled symbol (see
    /// <c>ConstructorWrapperEmitter.cs</c> lines 39-46). For that wrapper-free path a
    /// signature mentioning only Self does not require any Swift wrapper to reference
    /// the internal parent type. All other member kinds (non-failable inits,
    /// non-constructor methods, properties, subscripts) emit a <c>@_cdecl</c> wrapper
    /// whose body reconstructs <c>self</c> using the parent's module-qualified Swift
    /// name (<c>assumingMemoryBound(to: T.self)</c> / <c>Unmanaged&lt;T&gt;</c>), so the
    /// gate must still fire for them to avoid producing wrappers that fail to compile.
    /// </summary>
    internal static IReadOnlySet<string> ExcludeParentTypeNamesForWrapperFreeMethod(
        IReadOnlySet<string> internalTypeNames, MethodDecl methodDecl)
    {
        if (!methodDecl.IsConstructor || !methodDecl.IsFailable)
            return internalTypeNames;
        if (methodDecl.ParentDecl is not StructDecl structDecl || structDecl.IsFrozen)
            return internalTypeNames;

        var shortName = structDecl.Name;
        var qualifiedName = structDecl.SwiftTypeName?.ToString();
        bool excludesShort = !string.IsNullOrEmpty(shortName) && internalTypeNames.Contains(shortName);
        bool excludesQualified = !string.IsNullOrEmpty(qualifiedName) && internalTypeNames.Contains(qualifiedName);
        if (!excludesShort && !excludesQualified)
            return internalTypeNames;

        var copy = new HashSet<string>(internalTypeNames);
        if (excludesShort)
            copy.Remove(shortName);
        if (excludesQualified)
            copy.Remove(qualifiedName!);
        return copy;
    }

    #endregion

    #region Wrapper Eligibility (post-Marshal)

    /// <summary>
    /// Validates whether a method should have a @_cdecl wrapper generated.
    /// Routes through the single eligibility traversal on the method/constructor wrapper emitter
    /// (Finding 12), so the predict decision and its rejection reason share one source of truth.
    /// </summary>
    public WrapperValidationResult ValidateMethodWrapperEligibility(MethodEnvironment env)
    {
        var eligibility = env.MethodDecl.IsConstructor
            ? ConstructorWrapperEmitter.EvaluateWrapperEligibility(env)
            : MethodWrapperEmitter.EvaluateWrapperEligibility(env);
        return eligibility.IsWrappable
            ? WrapperValidationResult.Wrap
            : WrapperValidationResult.Reject(eligibility.Reason!);
    }

    /// <summary>
    /// Validates whether a property accessor should have a @_cdecl wrapper generated.
    /// Routes through <see cref="PropertyWrapperEmitter.EvaluateWrapperEligibility"/> (Finding 12).
    /// </summary>
    public WrapperValidationResult ValidatePropertyWrapperEligibility(PropertyDecl propertyDecl, MethodEnvironment accessorEnv, AccessorDecl? accessor = null)
    {
        var eligibility = PropertyWrapperEmitter.EvaluateWrapperEligibility(propertyDecl, accessorEnv, accessor);
        return eligibility.IsWrappable
            ? WrapperValidationResult.Wrap
            : WrapperValidationResult.Reject(eligibility.Reason!);
    }

    /// <summary>
    /// Validates whether a subscript accessor should have a @_cdecl wrapper generated.
    /// Routes through <see cref="SubscriptWrapperEmitter.EvaluateWrapperEligibility"/> (Finding 12).
    /// </summary>
    public WrapperValidationResult ValidateSubscriptWrapperEligibility(SubscriptDecl subscriptDecl, AccessorDecl accessor, MethodEnvironment env)
    {
        var eligibility = SubscriptWrapperEmitter.EvaluateWrapperEligibility(subscriptDecl, accessor, env);
        return eligibility.IsWrappable
            ? WrapperValidationResult.Wrap
            : WrapperValidationResult.Reject(eligibility.Reason!);
    }

    #endregion
}
