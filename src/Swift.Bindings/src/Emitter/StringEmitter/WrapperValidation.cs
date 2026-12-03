// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Result of the wrapper eligibility decision.
/// All eligible methods get @_cdecl wrappers — there is no CallConvSwift fallback.
/// </summary>
public enum WrapperDecision
{
    /// <summary>
    /// The wrapper emitter's ShouldEmitWrapper returned false — wrapping is not possible
    /// (unsupported signature, missing xcframework mode, etc.).
    /// </summary>
    CannotWrap,

    /// <summary>
    /// Wrapping is possible (ShouldEmitWrapper passed). Emit the @_cdecl wrapper.
    /// </summary>
    WrapperRequired
}

/// <summary>
/// Identifies which kind of member is being evaluated for wrapper eligibility decisions.
/// Used by <see cref="WrapperValidation.CanEmitMember"/> to apply shared guards with
/// member-kind-specific parameterization, and by <see cref="WrapperValidation.NeedsGenericDispatch"/>
/// for generic dispatch decisions.
/// </summary>
public enum MemberKind
{
    /// <summary>Instance or static method (non-constructor, non-accessor).</summary>
    Method,
    /// <summary>Property getter or setter accessor.</summary>
    Property,
    /// <summary>Constructor (init).</summary>
    Constructor,
    /// <summary>Subscript accessor (getter/setter with index params).</summary>
    Subscript,
    /// <summary>Operator (==, !=, etc.).</summary>
    Operator
}

/// <summary>
/// Shared guard predicates for the four wrapper emitters (Method, Constructor, Property, Subscript).
/// Each method is the single source of truth for its predicate — wrapper emitters should call
/// these instead of duplicating the logic. All methods are pure queries with no side effects.
/// </summary>
public static class WrapperValidation
{
    /// <summary>
    /// Named constants for ABI size thresholds used in @_cdecl safety checks.
    /// Self parameters use SwiftSelf&lt;T&gt; register layout (different from regular params).
    /// </summary>
    internal static class AbiSizeLimits
    {
        /// <summary>
        /// Maximum inline size for a frozen struct passed via SwiftSelf&lt;T&gt; (self parameter).
        /// Mono JIT can't generate correct CallConvSwift stubs for multi-register self params.
        /// </summary>
        public const int MaxSelfSize = 8;

        /// <summary>
        /// Maximum inline size for a custom integer frozen struct passed as a regular parameter.
        /// NativeAOT SIGSEGV for structs exceeding this size.
        /// </summary>
        public const int MaxParamSize = 16;
    }

    /// <summary>
    /// Centralized decision for method @_cdecl wrapper emission.
    /// All eligible methods get @_cdecl wrappers — CallConvSwift is eliminated.
    /// </summary>
    public static WrapperDecision DetermineMethodWrapperDecision(MethodEnvironment env)
    {
        if (!MethodWrapperEmitter.ShouldEmitWrapper(env))
            return WrapperDecision.CannotWrap;
        return WrapperDecision.WrapperRequired;
    }

    /// <summary>
    /// Centralized decision for constructor @_cdecl wrapper emission.
    /// All eligible constructors get @_cdecl wrappers — CallConvSwift is eliminated.
    /// </summary>
    public static WrapperDecision DetermineConstructorWrapperDecision(MethodEnvironment env)
    {
        if (!ConstructorWrapperEmitter.ShouldEmitWrapper(env))
            return WrapperDecision.CannotWrap;
        return WrapperDecision.WrapperRequired;
    }

    /// <summary>
    /// Centralized decision for property @_cdecl wrapper emission.
    /// All eligible properties get @_cdecl wrappers — CallConvSwift is eliminated.
    /// </summary>
    public static WrapperDecision DeterminePropertyWrapperDecision(PropertyDecl propertyDecl, MethodEnvironment env, AccessorDecl? accessor = null)
    {
        if (!PropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, env, accessor))
            return WrapperDecision.CannotWrap;
        return WrapperDecision.WrapperRequired;
    }

    /// <summary>
    /// Returns the P/Invoke calling convention for a method.
    /// Methods routed through @_cdecl wrappers or native ARM64 thunks use CallConvCdecl.
    /// Methods using @_silgen_name wrappers (ObjCOverridePropertyWrapper, DefaultParameterOverload,
    /// standalone closure wrappers without @_cdecl conversion) use CallConvSwift because
    /// @_silgen_name only assigns a symbol name — the function itself uses Swift calling convention.
    /// </summary>
    public static PInvokeCallingConvention GetCallingConvention(MethodDecl methodDecl)
    {
        // @_cdecl wrappers and native thunks use C calling convention
        if (methodDecl.UsesCdeclMethodWrapper || methodDecl.UsesCdeclConstructorWrapper ||
            methodDecl.UsesCdeclPropertyWrapper || methodDecl.UsesNativeThunk)
            return PInvokeCallingConvention.Cdecl;

        // Standalone closure @_cdecl wrappers (HasClosureCdeclWrapper=true with UsesCdeclMethodWrapper=true
        // already caught above). HasClosureCdeclWrapper alone means @_silgen_name — Swift convention.

        // Everything else (direct Swift calls, @_silgen_name wrappers) uses Swift calling convention.
        // This includes: ObjCOverridePropertyWrapper, DefaultParameterOverload without @_cdecl,
        // standalone closure wrappers that couldn't convert to @_cdecl, OptionalPointerWrapper
        // without @_cdecl conversion — all use @_silgen_name with Swift ABI.
        return PInvokeCallingConvention.Swift;
    }

    /// <summary>
    /// Consolidated shared wrapper eligibility gate. Checks guards that are common across
    /// multiple ShouldEmitWrapper implementations. Each handler's ShouldEmitWrapper should
    /// call this first, then check handler-specific guards.
    ///
    /// Shared guards checked (applicable member kinds in parentheses):
    /// 1. xcframework mode (all)
    /// 2. Module internal (Method, Constructor, Property)
    /// 3. SPI protected (Method, Property)
    /// 4. (removed — noncopyable struct parents are now allowed with borrowing pointer semantics)
    /// 5. Async (Method, Constructor — Property/Subscript check differently)
    /// 6. Actor isolation (Method, Property, Subscript)
    /// 7. Inherited generic context (Method, Property, Constructor — checked when parent is generic)
    ///
    /// The <paramref name="isModuleInternal"/>, <paramref name="isSpiProtected"/>,
    /// <paramref name="isAsync"/>, <paramref name="isActorIsolated"/>, and
    /// <paramref name="isMainActorIsolated"/> parameters let each handler pass the
    /// correct source for these properties (MethodDecl for methods, PropertyDecl for
    /// properties, etc.).
    /// </summary>
    /// <returns>True if all shared guards pass. False if any shared guard rejects the member.</returns>
    public static bool CanEmitMember(
        MethodEnvironment env,
        MemberKind kind,
        bool isModuleInternal = false,
        bool isSpiProtected = false,
        bool isAsync = false,
        bool isActorIsolated = false,
        bool isMainActorIsolated = false,
        bool isNonisolated = false)
        => GetMemberRejectionReason(env, kind, isModuleInternal, isSpiProtected, isAsync,
            isActorIsolated, isMainActorIsolated, isNonisolated) is null;

    /// <summary>
    /// Reason-returning twin of <see cref="CanEmitMember"/>: returns the name of the first
    /// shared guard that rejects the member, or <c>null</c> when every shared guard passes.
    /// <see cref="CanEmitMember"/> is its boolean shim, so the predicate and the diagnostic
    /// can never drift apart (Finding 12). The reason is diagnostic only — it feeds logs and
    /// the emission-report skip-reason histogram, never the generated C#.
    /// </summary>
    public static string? GetMemberRejectionReason(
        MethodEnvironment env,
        MemberKind kind,
        bool isModuleInternal = false,
        bool isSpiProtected = false,
        bool isAsync = false,
        bool isActorIsolated = false,
        bool isMainActorIsolated = false,
        bool isNonisolated = false)
    {
        // 1. xcframework mode required (all handlers)
        if (!IsXCFrameworkMode(env.TypeDatabase))
            return "xcframework_mode";

        // 2. Module internal (Method, Constructor, Property)
        if (kind is MemberKind.Method or MemberKind.Constructor or MemberKind.Property)
        {
            if (isModuleInternal)
                return "module_internal";
        }

        // 2b. Parent type is module-internal (Method, Constructor, Property, Subscript).
        // A *public* member on a `@usableFromInline internal` parent slips the
        // member-keyed `module_internal` arm above (the member's own flag is false),
        // but its @_cdecl wrapper body reconstructs `self` via the parent's
        // module-qualified name (`Unmanaged<Module.Internal>.fromOpaque(...)` /
        // `assumingMemoryBound(to: Module.Internal.self)`). The separate
        // wrapper-compilation module cannot name that internal type, so swiftc
        // rejects the wrapper. Reject the wrapper here, at emission, so it
        // is never produced: the non-wrapper path keeps the C# member as a direct
        // CallConvSwift P/Invoke to the dylib silgen symbol (precedent:
        // ClassHandler internal-class metadata accessor at ClassHandler.cs; the same
        // CS0535-avoidance policy that keeps non-blittable CallConvSwift members
        // emitting). This keeps the BindingTests internal-receiver strip at 0.
        //
        // SCOPE — sync members only (Method, Constructor, Property, Subscript). A
        // subscript is an accessor pair like a property, so it shares the property's
        // clean CallConvSwift fallback (its getter/setter resolve to bare silgen /
        // Tj symbols the dylib already exports) and is gated identically — without
        // it, a public subscript on an internal parent still emit-then-strips and
        // leaves the C# indexer bound to a stripped @_cdecl symbol (a runtime
        // EntryPointNotFoundException a compile-only gate cannot catch).
        //
        // The async, closure-@_cdecl, and operator promotion sites are NOT handled by
        // this arm, because those kinds have no clean CallConvSwift fallback: an async
        // member ALWAYS needs a Swift wrapper (which still names the parent under
        // @_silgen_name), a closure member degrades to the legacy CallConvSwift path
        // that crashes (InvalidProgramException), and a frozen-struct operator's direct
        // CallConvSwift P/Invoke segfaults ILC on NativeAOT (OperatorHandler.cs
        // documents the wrapper exists for exactly that reason). Because no fallback
        // exists, the correct outcome for those three shapes on an internal parent is
        // to DROP the member entirely rather than reject only the wrapper and keep the
        // member. That drop happens earlier, at emission: async / closure-bearing
        // methods are caught by MemberValidationPipeline.ValidateMethodEmission and
        // operators by OperatorHandler.EmitOperator, both with
        // SkipReason.ParentModuleInternalNoFallback. The net public API is identical to
        // the previous emit-then-strip + C# reconcile, so the SwiftWrapperPostProcessor
        // no longer strips any internal-receiver wrapper. (The post-processor remains
        // only for deterministic EveryProtocol / closure-metatype placeholder cleanup;
        // compiler visibility and availability failures belong to verify/recover.)
        if (kind is MemberKind.Method or MemberKind.Constructor or MemberKind.Property
            or MemberKind.Subscript)
        {
            if (IsParentTypeModuleInternal(env))
                return "parent_module_internal";
        }

        // 3. SPI protected (Method, Property)
        if (kind is MemberKind.Method or MemberKind.Property)
        {
            if (isSpiProtected)
                return "spi_protected";
        }

        // 4. Non-copyable struct parent — ALLOWED. Noncopyable types get @_cdecl wrappers
        // with borrowing pointer semantics (no .pointee copy). Self is accessed inline through
        // self_.assumingMemoryBound(to:).pointee which gives a borrow in Swift 6.

        // 5. Async (Method, Constructor — Property/Subscript check differently via accessor)
        if (kind is MemberKind.Method or MemberKind.Constructor)
        {
            if (isAsync)
                return "async";
        }

        // 6. Actor isolation (Method, Property, Subscript, Constructor)
        if (kind is MemberKind.Method or MemberKind.Property or MemberKind.Subscript or MemberKind.Constructor)
        {
            // Nonisolated actor members only bypass the actor gate when their signature doesn't
            // require parameterized-protocol runtime support (iOS 16+ feature). When it does,
            // fall back to the default gate (i.e., treat the member as actor-isolated).
            var effectiveNonisolated = isNonisolated &&
                !SignatureContainsParameterizedProtocol(env.MethodDecl, env.TypeDatabase);

            // Constructors on Swift `actor` parent types are implicitly nonisolated from the
            // outside — Swift permits `MyActor()` synchronously from any context because the
            // actor's isolation domain doesn't exist before the actor is constructed. The
            // parser deliberately leaves them sync (see SwiftABIParser actor-isolation block:
            // "Constructors on Swift `actor` types stay sync because their default inits are
            // nonisolated from outside"). The matching @_cdecl wrapper is a free Swift function
            // that calls `MyActor()` directly, which compiles fine. Without this bypass the
            // gate falls through to the broken direct `cfC` PInvoke — that path doesn't pass
            // Self.Type metadata in x20, so the allocated heap object's metadata pointer is
            // garbage and the first swift_release on the resulting handle SIGSEGVs inside
            // swift_release_dealloc trying to invoke a corrupt destructor.
            bool actorInitSync = kind == MemberKind.Constructor &&
                env.ParentDecl is ClassDecl { IsActor: true } &&
                !isMainActorIsolated;

            if (!actorInitSync &&
                IsActorIsolatedMember(env.ParentDecl, isActorIsolated, isMainActorIsolated, effectiveNonisolated,
                    memberIsStatic: env.MethodDecl.MethodType == MethodType.Static))
                return "actor_isolated";
        }

        // 6b. SWIFTBIND022: Synchronous @_cdecl wrappers for constructors on
        // @<CustomActor>-isolated parent types are unreachable. Swift 6 only exposes
        // synchronous global-actor entry for `@MainActor` (a stdlib special case); a
        // `<Actor>.shared.assumeIsolated { _ in init(...) }` thunk enters *instance*-actor
        // isolation, a different domain than the @<Actor> *global-actor* isolation the
        // init requires, so swiftc rejects that wrapper. A direct CallConvSwift call from
        // C# to the Swift-native `cfC` init also doesn't satisfy the actor contract —
        // the metatype lands in `x20` from C# but the function still expects to enter
        // the global actor's isolation domain before allocating, and we cannot establish
        // that from a foreign runtime.
        //
        // Async constructors on these parents are tagged IsAsync by the parser (see
        // SwiftABIParser actor-isolation block) and reach C# via the `static Task<T>
        // CreateAsync(...)` factory pipeline — the Swift wrapper becomes
        // `Task { try await Type.init(...) }` where the implicit actor hop at the await
        // lands the init on the actor's executor. Gate #5 above already returns false
        // for IsAsync constructors, so this gate fires only for any sync ctor that the
        // parser couldn't tag (defense in depth).
        if (kind is MemberKind.Constructor &&
            env.ParentDecl is TypeDecl { IsCustomActorIsolated: true } &&
            !isNonisolated)
        {
            return "custom_actor_constructor";
        }

        // 7. Inherited generic context on parent (Constructor)
        // Nested types that inherit generic context from an outer parent
        // (e.g., AuthenticationInterceptor<A>.RefreshWindow) keep their constructors off the
        // wrapper: the constructor dispatch renders the parent with a generic argument list,
        // which lands on the nested name rather than the parent that declares the parameters.
        // Methods and properties are not refused here — `extension Outer.Inner: P {}` compiles,
        // and their dispatch reaches the nested type through `Self` without spelling the
        // argument list; the generic-parent helper gates decide them.
        if (kind is MemberKind.Constructor)
        {
            if (env.ParentDecl is TypeDecl td && td.IsGeneric && IsInheritedGenericContext(td))
                return "inherited_generic_context";
        }

        return null;
    }

    /// <summary>
    /// True when the member's PARENT type is module-internal (`@usableFromInline internal`,
    /// or truly internal but ABI-visible — <see cref="TypeDecl.IsModuleInternal"/>). A
    /// @_cdecl wrapper for such a member must name the parent type by its module-qualified
    /// name to reconstruct `self`, which the separate wrapper-compilation module cannot do
    /// → swiftc "no type named X in module Y". This is the single source of truth for the
    /// parent-internal eligibility decision so the rejection site cannot drift. Returns
    /// false for free functions (their <see cref="MethodEnvironment.ParentDecl"/> is a
    /// <c>ModuleDecl</c>, not a <see cref="TypeDecl"/>).
    ///
    /// <para>Deliberately the IMMEDIATE parent only, unlike the type-keyed
    /// <see cref="IsTypeOrEnclosingModuleInternal"/>. Walking enclosing types here would
    /// withdraw working wrappers: a type declared in an extension of a FOREIGN module's
    /// type has that foreign type as its enclosing decl, and the foreign type carries
    /// <see cref="TypeDecl.IsModuleInternal"/> merely because it is absent from THIS
    /// module's public-type names — it is public where it is declared and perfectly
    /// spellable from wrapper source through the import. Treating that as unspellable
    /// retargets those members off wrappers that compile today. Closing the genuine
    /// same-module nested case therefore needs a spellability fact that separates the two,
    /// not a broader walk over this flag.</para>
    /// </summary>
    public static bool IsParentTypeModuleInternal(MethodEnvironment env)
        => (env.ParentDecl as TypeDecl)?.IsModuleInternal == true;

    /// <summary>
    /// Fails closed when an emission path is about to claim an <c>SBW_</c> wrapper symbol while the
    /// Swift plane that would define it is being discarded (see <see cref="SwiftWriter.IsDiscarding"/>).
    ///
    /// <para>
    /// This is the structural half of the plan/emit contract. The predicate half —
    /// <see cref="IsTypeOrEnclosingModuleInternal"/> — is what a planner is supposed to consult
    /// BEFORE deciding to emit a member; this is what catches a planner that did not. Because a
    /// discard writer is non-null and accepts every write, a planner that skips the predicate
    /// produces perfectly plausible-looking output: C# externs for wrapper functions that were
    /// written into a buffer nobody reads. The failure only surfaces at the end-of-generation
    /// integrity gate as a dangling entry point, attributed to the module rather than to the site
    /// that planned it. Throwing here attributes it to the site.
    /// </para>
    /// </summary>
    /// <param name="swiftWriter">The Swift plane the caller would emit the wrapper into.</param>
    /// <param name="claimant">
    /// What is claiming the symbol (an emitter/surface name plus the owning type), used verbatim in
    /// the exception message so the violating site is identifiable from the log alone.
    /// </param>
    public static void RequireLiveWrapperPlane(SwiftWriter swiftWriter, string claimant)
    {
        ArgumentNullException.ThrowIfNull(swiftWriter);
        if (!swiftWriter.IsDiscarding)
            return;

        throw new InvalidOperationException(
            $"{claimant} tried to claim a wrapper symbol on a discarded Swift plane. The wrapper source "
            + "is thrown away for this type, so the C# P/Invoke would reference a symbol nothing defines "
            + "(EntryPointNotFoundException at runtime). The planner must decline the member up front — "
            + $"consult {nameof(IsTypeOrEnclosingModuleInternal)} — instead of emitting against it.");
    }

    /// <summary>
    /// True when <paramref name="decl"/> — or ANY type enclosing it — is module-internal, so a
    /// separate wrapper-compilation module cannot name it by its module-qualified path.
    ///
    /// <para>
    /// This is the single decision record for "can wrapper source spell this type?". A @_cdecl
    /// wrapper body always names the type through its FULL qualified path
    /// (<c>Module.Outer.Inner.case</c>), so one internal link anywhere in the chain makes the
    /// whole path unspellable — swiftc rejects the wrapper with "no type named X in module Y".
    /// Checking only the type's own flag misses the nested shape (a public enum inside an
    /// internal parent), where the wrapper is emitted, fails to compile, is stripped by the
    /// post-processor, and leaves the C# P/Invoke that was planned against it pointing at a
    /// symbol nothing defines.
    /// </para>
    ///
    /// <para>
    /// Every plane that decides whether wrapper source exists for a type must consult THIS, so
    /// the side that plans C# P/Invokes and the side that emits Swift symbols cannot drift into
    /// two predicates that merely happen to agree.
    /// </para>
    /// </summary>
    public static bool IsTypeOrEnclosingModuleInternal(TypeDecl? decl)
    {
        for (var current = decl; current is not null; current = current.ParentDecl as TypeDecl)
        {
            if (current.IsModuleInternal)
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when <paramref name="decl"/> or a same-module enclosing type is unavailable to a
    /// separately compiled wrapper module because it is module-internal or SPI-protected.
    /// Foreign extension receivers are intentionally ignored: their visibility flags describe
    /// absence from the module currently being parsed, not accessibility from their defining
    /// module, and they remain spellable through an import.
    /// </summary>
    public static bool IsTypeOrEnclosingUnavailableToWrapper(TypeDecl? decl, string moduleName)
    {
        for (var current = decl; current is not null; current = current.ParentDecl as TypeDecl)
        {
            if (!string.Equals(current.SwiftTypeName?.Module, moduleName, StringComparison.Ordinal))
                continue;
            if (current.IsModuleInternal || current.IsSpiProtected)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns true when the generator is running in xcframework mode, where the wrapper
    /// library exists. This is a prerequisite for all @_cdecl wrapper emission. This is the
    /// single chokepoint for the mode decision — it consults the explicit
    /// <see cref="GenerationMode"/> rather than re-deriving the <c>AsyncLibraryName</c> sentinel.
    /// </summary>
    public static bool IsXCFrameworkMode(ITypeDatabase db)
    {
        return db.GenerationMode == GenerationMode.XCFramework;
    }

    /// <summary>
    /// The ABI-shape oracle for <c>~Copyable</c>: in Swift 6.2+ every type explicitly lists both
    /// Copyable and Escapable in the ABI JSON, so a non-copyable one lists Escapable WITHOUT
    /// Copyable. One implementation, because a second hand-rolled copy of this two-line rule is how
    /// the struct path and the enum path came to disagree about the same question.
    /// </summary>
    private static bool DeclaresNonCopyableConformanceShape(IEnumerable<TypeConformance> conformances)
        => conformances.Any(c => c.Protocol.ToString() == "Swift.Escapable") &&
           !conformances.Any(c => c.Protocol.ToString() == "Swift.Copyable");

    /// <summary>
    /// Checks if a parent decl is a non-copyable struct <em>or enum</em>.
    /// <para>
    /// The name is historical: the question every caller is really asking is "does the declaration
    /// this member hangs off carry move-only semantics", and a <c>~Copyable</c> enum answers yes
    /// exactly as a <c>~Copyable</c> struct does. Answering only for structs let an enum's members
    /// take the copy-constructing emission path, whose value-witness copy is an unconditional
    /// runtime trap rather than a compile error.
    /// </para>
    /// </summary>
    public static bool IsNonCopyableStructParent(BaseDecl? parentDecl)
        => parentDecl switch
        {
            StructDecl structDecl => DeclaresNonCopyableConformanceShape(structDecl.Conformances),
            EnumDecl enumDecl => DeclaresNonCopyableConformanceShape(enumDecl.Conformances),
            _ => false,
        };

    /// <summary>
    /// Returns true if the given TypeSpec resolves to a <c>~Copyable</c> (noncopyable) struct or
    /// enum — the single <c>~Copyable</c> oracle every emission and validation seam consults.
    /// <para>
    /// Resolution order per type: same-module declaration conformances first (the authoritative ABI
    /// shape, available before the record is flagged), then the cross-module
    /// <c>TypeRecord.NonCopyable</c> flag.
    /// </para>
    /// <para>
    /// <b>Optional is transparent here.</b> <c>Optional&lt;T&gt;</c> is itself <c>~Copyable</c> when
    /// <c>T</c> is — the standard library declares <c>enum Optional&lt;Wrapped: ~Copyable&gt;</c>,
    /// and the conditional <c>Copyable</c> conformance simply does not apply. A predicate that
    /// stopped at the <c>Swift.Optional</c> spelling therefore reported "copyable" for a value whose
    /// value witness `initializeWithCopy` is <c>__swift_cannot_copy_noncopyable_type</c>, and every
    /// gate keyed on this predicate waved the shape through to an unconditional runtime trap. The
    /// recursion is over ALL generic arguments rather than only <c>Optional</c>'s, because any
    /// generic instantiation that admits a non-copyable argument inherits its non-copyability — and
    /// a future one must fail closed here rather than be discovered by a SIGTRAP.
    /// </para>
    /// </summary>
    public static bool IsNonCopyableType(TypeSpec? typeSpec, ITypeDatabase typeDatabase, ModuleDecl? currentModule = null)
    {
        if (typeSpec is not NamedTypeSpec namedSpec)
            return false;

        var moduleTypes = currentModule?.Types;
        if (moduleTypes != null)
        {
            var decl = ModuleValueTypeIndex.Find(moduleTypes, namedSpec.Name);
            if (decl != null && IsNonCopyableStructParent(decl))
                return true;
            // A same-module declaration that is NOT itself ~Copyable still falls through to the
            // generic-argument walk below: `MyBox<Token>` is spelled by a copyable declaration but
            // carries a non-copyable payload.
        }

        if (typeDatabase.TryGetTypeRecord(namedSpec, out var typeRecord) &&
            typeRecord.Flags.HasFlag(TypeRecordFlags.NonCopyable))
        {
            return true;
        }

        foreach (var genericArg in namedSpec.GenericParameters)
        {
            if (IsNonCopyableType(genericArg, typeDatabase, currentModule))
                return true;
        }

        // A nested spelling (`Outer.Inner`) carries the inner segment in InnerType, not in Name.
        return namedSpec.InnerType is not null &&
               IsNonCopyableType(namedSpec.InnerType, typeDatabase, currentModule);
    }

    /// <summary>
    /// Whether a <c>~Copyable</c> value is REACHABLE anywhere inside a signature position — through
    /// a closure's argument or return type, or through a tuple element — as opposed to whether the
    /// position's own value is non-copyable.
    /// <para>
    /// These are two different questions and they must stay two different predicates.
    /// <see cref="IsNonCopyableType"/> answers "is THIS value non-copyable", which is what every
    /// caller that copies a value, spells a <c>consuming</c> ownership prefix, or decides whether a
    /// wire buffer still needs destroying is asking. A closure VALUE of type
    /// <c>(borrowing Token) -&gt; Int32</c> is perfectly copyable even though a <c>~Copyable</c>
    /// type appears in its signature, so widening the first predicate to answer true for it would
    /// make those callers wrong. What IS unsound is BINDING such a member: the closure lane
    /// materialises each non-frozen struct argument into a heap buffer with the value witness's
    /// <c>initializeWithCopy</c>, which for a non-copyable type is
    /// <c>__swift_cannot_copy_noncopyable_type</c> — an unconditional trap, reached only at run
    /// time because both compilers accept the emission.
    /// </para>
    /// <para>
    /// So this predicate exists for the callers that ask the binding question rather than the
    /// value question — <see cref="ReachesNonCopyableThroughCopyingLane"/> and the member-emission
    /// gate built on it. <see cref="ReachesUnlowerableNonCopyable"/> deliberately does NOT use it:
    /// that gate owns positions whose own value is non-copyable and reports them as reached through
    /// a generic slot, which is not what a copyable closure carrying one is. It is a strict superset of
    /// <see cref="IsNonCopyableType"/> — every shape the first predicate calls non-copyable is
    /// still non-copyable here — and it adds only shapes that CONTAIN one. A signature with no
    /// non-copyable type anywhere in it answers false exactly as before, so no copyable member
    /// changes route.
    /// </para>
    /// </summary>
    public static bool SignatureReachesNonCopyable(TypeSpec? typeSpec, ITypeDatabase typeDatabase, ModuleDecl? currentModule = null)
    {
        if (typeSpec is null)
            return false;

        if (IsNonCopyableType(typeSpec, typeDatabase, currentModule))
            return true;

        switch (typeSpec)
        {
            case ClosureTypeSpec closureSpec:
                // Arguments is a single spec — a TupleTypeSpec when the closure takes more than one,
                // which the tuple arm below then walks.
                return SignatureReachesNonCopyable(closureSpec.Arguments, typeDatabase, currentModule) ||
                       SignatureReachesNonCopyable(closureSpec.ReturnType, typeDatabase, currentModule);

            case TupleTypeSpec tupleSpec:
                foreach (var element in tupleSpec.Elements)
                {
                    if (SignatureReachesNonCopyable(element, typeDatabase, currentModule))
                        return true;
                }
                return false;

            case NamedTypeSpec namedSpec:
                // IsNonCopyableType already walked the generic arguments, but only through its own
                // named-spec recursion: a generic argument that is itself a closure or a tuple
                // (`Optional<(borrowing Token) -> Int32>`) falls out of that walk at the type check.
                foreach (var genericArg in namedSpec.GenericParameters)
                {
                    if (SignatureReachesNonCopyable(genericArg, typeDatabase, currentModule))
                        return true;
                }
                return namedSpec.InnerType is not null &&
                       SignatureReachesNonCopyable(namedSpec.InnerType, typeDatabase, currentModule);

            default:
                return false;
        }
    }

    /// <summary>
    /// Whether any type in a member's signature carries a <c>~Copyable</c> value that no emission
    /// path can move rather than copy — reporting the offending spelling when it does.
    /// <para>
    /// The supported <c>~Copyable</c> lane is a DIRECTLY named non-copyable type: the <c>@_cdecl</c>
    /// wrapper takes it as a pointer and either borrows it inline or <c>.move()</c>s it out, and a
    /// returned one is constructed by <c>InitializeWithTake</c>. Everything else that merely
    /// CONTAINS a non-copyable value — most realistically <c>Optional&lt;T&gt;</c>, which is itself
    /// <c>~Copyable</c> when <c>T</c> is, and any other generic instantiation admitting a
    /// non-copyable argument — resolves through the enclosing type's own record, which is copyable,
    /// so every marshalling arm downstream reaches for the value witness's
    /// <c>initializeWithCopy</c>. For a non-copyable type that witness is
    /// <c>__swift_cannot_copy_noncopyable_type</c>: not a diagnostic, not a compile error, an
    /// unconditional trap the first time the member is called.
    /// </para>
    /// <para>
    /// That is why this is a prediction gate rather than a verify-recover case: both compilers
    /// accept the emitted code, so nothing downstream can catch it. It lives here, on the same type
    /// as the <c>~Copyable</c> oracle it is keyed on, because two DIFFERENT validation front ends
    /// reach it — <c>MemberValidationPipeline</c> for concrete type members, and
    /// <c>MemberGateEvaluator</c> for protocol requirements, which never pass through the pipeline.
    /// A copy of the condition on either side could drift into letting one front end's members
    /// through to the trap.
    /// </para>
    /// </summary>
    public static bool ReachesUnlowerableNonCopyable(
        IEnumerable<TypeSpec?> signatureSpecs,
        ITypeDatabase typeDatabase,
        ModuleDecl? moduleDecl,
        out string offending)
    {
        foreach (var spec in signatureSpecs)
        {
            if (spec is null)
                continue;
            if (IsNonCopyableType(spec, typeDatabase, moduleDecl) &&
                !CdeclParamMapper.LowersNonCopyableDirectly(spec, typeDatabase))
            {
                offending = spec.ToString() ?? "<unknown>";
                return true;
            }
        }
        offending = string.Empty;
        return false;
    }

    /// <summary>
    /// True when this member hands a <c>~Copyable</c> value to a callee that consumes it over a
    /// route that cannot move it out of the caller's buffer, so the value would be destroyed twice.
    ///
    /// <para>The hand-over is a Swift-side <c>.move()</c> in the <c>@_cdecl</c> wrapper paired with
    /// a C#-side <c>MarkConsumed</c>. Both halves live on the wrapper; the native thunk refuses the
    /// shape outright; so the only remaining route that reports a consuming callee is the leftover
    /// direct <c>CallConvSwift</c> P/Invoke, which emits neither half. There the callee runs the
    /// value's <c>deinit</c> and the owning handle then runs the value witness's Destroy over the
    /// same storage.</para>
    ///
    /// <para>Both compilers accept that emission — nothing about it is ill-typed on either side —
    /// so it can only be caught here, before the member is written. A borrowing <c>~Copyable</c>
    /// argument is untouched: nothing is handed over, the pinned buffer stays the caller's, and the
    /// member is emitted as before.</para>
    ///
    /// <para><paramref name="offending"/> receives the name that put the member on this path.</para>
    /// </summary>
    public static bool ConsumesNonCopyableWithoutMoveCapableRoute(MethodEnvironment env, out string offending)
    {
        offending = string.Empty;
        var methodDecl = env.MethodDecl;

        if (!CalleeArgumentOwnership.CalleeConsumesOwnedArguments(methodDecl) || methodDecl.UsesNativeThunk)
            return false;

        foreach (var argumentDecl in methodDecl.CSSignature.Skip(1))
        {
            if (CalleeArgumentOwnership.IsConsumedByCallee(methodDecl, argumentDecl) &&
                IsNonCopyableType(argumentDecl.SwiftTypeSpec, env.TypeDatabase, methodDecl.ModuleDecl))
            {
                offending = argumentDecl.SwiftTypeSpec.ToString() ?? "<unknown>";
                return true;
            }
        }

        // `consuming self` is the same hand-over through the receiver slot: the wrapper moves the
        // value out of the caller-owned buffer and the C# side marks the payload consumed, and
        // neither happens on the direct route.
        if (methodDecl.IsConsuming &&
            methodDecl.MethodType != MethodType.Static &&
            !methodDecl.IsConstructor &&
            IsNonCopyableStructParent(env.ParentDecl))
        {
            offending = env.ParentDecl?.Name ?? "self";
            return true;
        }

        return false;
    }

    /// <summary>
    /// The single wording behind <see cref="ConsumesNonCopyableWithoutMoveCapableRoute"/>, so both
    /// the member and the constructor front end report the same reason to a consumer reading the
    /// skip surface.
    /// </summary>
    public static string DescribeNonCopyableWithoutMoveCapableRoute(string offending)
        => $"'{offending}' is consumed by the callee, but this member's signature declines the " +
           "@_cdecl wrapper, so the call lands on Swift's own symbol with no frame to move the " +
           "value out of the caller's buffer; the value would run its deinit in the callee and be " +
           "destroyed again by its value witness on return.";

    /// <summary>
    /// The single wording behind <see cref="ReachesUnlowerableNonCopyable"/>, so every front end
    /// that refuses the shape reports the same reason to a consumer reading the skip surface.
    /// </summary>
    public static string DescribeUnlowerableNonCopyable(string offending)
        => $"'{offending}' carries a ~Copyable value through a generic slot. Only a directly " +
           "named ~Copyable type can be moved across the boundary (pointer in, borrow or move " +
           "out); a nested one would be marshalled through the enclosing type's value witness, " +
           "whose copy for a non-copyable value is an unconditional runtime trap.";

    /// <summary>
    /// Whether a member's signature routes a <c>~Copyable</c> value into a lane whose only
    /// materialisation step is the value witness's <c>initializeWithCopy</c> — reporting the
    /// offending spelling when it does.
    /// <para>
    /// This is the closure/tuple half of the same soundness condition
    /// <see cref="ReachesUnlowerableNonCopyable"/> covers for generic slots, and it is a separate
    /// predicate because the two reach the value differently. There, the signature position IS a
    /// non-copyable value that no route can move. Here the position is a perfectly copyable
    /// composite — a function value, a tuple — that merely CONTAINS one, so
    /// <see cref="IsNonCopyableType"/> answers false for it (correctly, for every caller asking
    /// whether the composite itself may be copied) while the lane that binds it still reaches for
    /// the contained value's copy witness. For a closure argument that lane is the invoke thunk,
    /// which heap-materialises each non-frozen struct argument before handing it to the managed
    /// delegate; for a tuple element it is the element extractor.
    /// </para>
    /// <para>
    /// Both compilers accept that emission, so the trap
    /// (<c>__swift_cannot_copy_noncopyable_type</c>) is reachable only at run time and only a
    /// prediction gate can stop it. Shapes already claimed by
    /// <see cref="ReachesUnlowerableNonCopyable"/> are skipped here so a signature is reported
    /// under one reason rather than two.
    /// </para>
    /// </summary>
    public static bool ReachesNonCopyableThroughCopyingLane(
        IEnumerable<TypeSpec?> signatureSpecs,
        ITypeDatabase typeDatabase,
        ModuleDecl? moduleDecl,
        out string offending)
    {
        foreach (var spec in signatureSpecs)
        {
            if (spec is null)
                continue;
            // The generic-slot gate owns every position that is itself a non-copyable value,
            // whether or not it lowers directly.
            if (IsNonCopyableType(spec, typeDatabase, moduleDecl))
                continue;
            if (SignatureReachesNonCopyable(spec, typeDatabase, moduleDecl))
            {
                offending = spec.ToString() ?? "<unknown>";
                return true;
            }
        }

        offending = string.Empty;
        return false;
    }

    /// <summary>
    /// The single wording behind <see cref="ReachesNonCopyableThroughCopyingLane"/>.
    /// </summary>
    public static string DescribeNonCopyableThroughCopyingLane(string offending)
        => $"'{offending}' is itself copyable but reaches a ~Copyable value through a closure " +
           "argument, closure result or tuple element. Binding it materialises that value with " +
           "the enclosing type's value witness, whose copy for a non-copyable value is an " +
           "unconditional runtime trap; only a directly named ~Copyable type has a route that " +
           "borrows or moves instead of copying.";

    /// <summary>
    /// Whether an async member takes a directly named <c>~Copyable</c> parameter that the async
    /// wrapper would stage through a value-witness copy buffer — reporting the offending spelling
    /// when it does.
    /// <para>
    /// A directly named non-copyable type is the SUPPORTED lane on a synchronous member: the
    /// <c>@_cdecl</c> wrapper borrows it in place or moves it out, so
    /// <see cref="ReachesUnlowerableNonCopyable"/> deliberately admits it. The async wrapper cannot
    /// use that route. A parameter has to outlive the suspension point, so every non-frozen
    /// parameter is first duplicated into a heap buffer the async holder owns and destroys on the
    /// continuation, while the caller's own value stays live and keeps its buffer — two owners of
    /// one value, which is exactly what a non-copyable type does not have. There is no take to
    /// substitute: on a <c>borrowing</c> parameter the caller still owns the value after the call
    /// returns, so moving out of its buffer would leave the caller's handle destroying storage the
    /// async continuation has already consumed.
    /// </para>
    /// <para>
    /// The filter mirrors the async wrapper's own copy-buffer selection: ObjC-bridged, ObjC-rooted
    /// and ObjC-bridgeable types are .NET objects and never staged, simple enums are C# value
    /// types, and a frozen struct only stages when it is an enum. A shape the async wrapper would
    /// not stage is left alone, so nothing that binds today stops binding.
    /// </para>
    /// </summary>
    public static bool AsyncParameterCopiesNonCopyable(
        MethodDecl methodDecl,
        ITypeDatabase typeDatabase,
        out string offending)
    {
        offending = string.Empty;
        if (!methodDecl.IsAsync)
            return false;

        foreach (var argumentDecl in methodDecl.CSSignature.Skip(1))
        {
            var spec = argumentDecl.SwiftTypeSpec;
            if (spec is not NamedTypeSpec namedSpec)
                continue;
            if (!IsNonCopyableType(namedSpec, typeDatabase, methodDecl.ModuleDecl))
                continue;
            if (!typeDatabase.TryGetTypeRecord(namedSpec, out var typeRecord))
                continue;
            if (MarshallingHelpers.IsObjCBridged(typeRecord) ||
                MarshallingHelpers.IsObjCRooted(typeRecord) ||
                MarshallingHelpers.IsObjCBridgeable(typeRecord))
                continue;
            if (typeRecord.Kind == TypeRecordKind.Enum &&
                (typeRecord.Flags & TypeRecordFlags.SimpleEnum) != 0)
                continue;
            if (!MarshallingHelpers.IsTypeFrozen(typeRecord) || typeRecord.Kind == TypeRecordKind.Enum)
            {
                offending = namedSpec.ToString() ?? "<unknown>";
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The single wording behind <see cref="AsyncParameterCopiesNonCopyable"/>.
    /// </summary>
    public static string DescribeAsyncParameterCopiesNonCopyable(string offending)
        => $"'{offending}' is a ~Copyable parameter on an async member. The async wrapper has to " +
           "stage a non-frozen parameter into a buffer that outlives the suspension point, which " +
           "duplicates the value with its copy witness while the caller keeps its own; for a " +
           "non-copyable value that witness is an unconditional runtime trap, and there is no " +
           "move to substitute because a borrowing caller still owns the value after the call.";

    /// <summary>
    /// Checks whether a member should be blocked from @_cdecl wrapper emission due to actor isolation.
    /// Blocks:
    /// (a) Instance members of custom actor types (ClassDecl { IsActor: true }) — isolated members
    ///     require async dispatch
    /// (b) Per-member custom actor isolation (e.g., @ProcessingActor) on non-actor classes
    ///
    /// Does NOT block:
    /// - @MainActor members — exposed as synchronous C# APIs following the Xamarin.iOS precedent.
    /// - `nonisolated` members on actor types — these opt out of the actor's isolation and are
    ///   safe to call from any context (Swift 6 guarantees via the compiler).
    /// - An actor's own static members — an actor isolates its instances, not its type, so a
    ///   static is isolated only by an attribute of its own, which (b) reads.
    ///
    /// Note: Type-level custom global actor isolation (e.g., <c>@CustomActor class X</c>)
    /// is NOT handled here. Constructor-specific blocking is in <see cref="CanEmitMember"/>'s
    /// SWIFTBIND022 gate; default-parameter overload extensions are skipped in
    /// <c>DefaultParameterOverloadEmitter</c>. Plain nonisolated instance methods/properties
    /// on such types are still safe to wrap.
    /// </summary>
    public static bool IsActorIsolatedMember(
        BaseDecl? parentDecl,
        bool memberIsActorIsolated,
        bool memberIsMainActorIsolated,
        bool memberIsNonisolated = false,
        bool memberIsStatic = false)
    {
        // Nonisolated members explicitly opt out of the parent's actor isolation —
        // they run in the caller's context and can be reached synchronously via @_cdecl.
        if (memberIsNonisolated)
            return false;

        // (a) Instance member of a custom actor class — isolated members require async dispatch
        if (parentDecl is ClassDecl { IsActor: true } && !memberIsStatic)
            return true;

        // (b) Per-member custom actor isolation (not @MainActor) — requires async dispatch
        // memberIsActorIsolated covers BOTH @MainActor and custom actors;
        // memberIsMainActorIsolated is true only for @MainActor.
        // Block only when it's a custom actor (actor-isolated but NOT main-actor-isolated).
        if (memberIsActorIsolated && !memberIsMainActorIsolated)
            return true;

        return false;
    }

    /// <summary>
    /// Backward-compatible overload for callers that don't have the IsMainActorIsolated flag.
    /// Assumes any actor isolation is from a custom actor (conservative — blocks emission).
    /// </summary>
    public static bool IsActorIsolatedMember(BaseDecl? parentDecl, bool memberIsActorIsolated)
    {
        // Without the MainActor distinction, treat all per-member isolation as custom actor
        return IsActorIsolatedMember(parentDecl, memberIsActorIsolated, memberIsMainActorIsolated: false);
    }

    /// <summary>
    /// Returns true if the TypeSpec contains a bound generic whose argument is a Swift protocol
    /// (i.e., a parameterized-protocol usage like <c>EventStream&lt;any UIEvent&gt;</c>).
    ///
    /// Runtime metadata for parameterized protocol types requires iOS 16 / macOS 13 or newer.
    /// The @_cdecl wrapper can't safely spell such a type at an earlier deployment target, so
    /// the Fix 13 nonisolated-actor bypass must reject any signature containing this pattern.
    /// </summary>
    public static bool ContainsParameterizedProtocol(TypeSpec? typeSpec, ITypeDatabase typeDatabase)
    {
        if (typeSpec == null) return false;

        if (typeSpec is NamedTypeSpec named)
        {
            // The base type itself being a protocol with generic parameters is the parameterized
            // protocol pattern (e.g., `EventStream<UIEvent>` where EventStream is a protocol with
            // a primary associated type). Also covers `any EventStream<UIEvent>`.
            if (named.GenericParameters.Count > 0 &&
                !TypeSpecHelpers.IsGenericTypeParameter(named.Name))
            {
                try
                {
                    var baseSwiftName = SwiftTypeName.FromTypeSpec(named);
                    if (typeDatabase.TryGetTypeRecord(baseSwiftName, out var baseRecord) &&
                        baseRecord.Kind == TypeRecordKind.Protocol)
                    {
                        return true;
                    }
                }
                catch { }
            }

            foreach (var genericArg in named.GenericParameters)
            {
                if (GenericArgumentContainsProtocol(genericArg, typeDatabase))
                    return true;
            }
        }
        else if (typeSpec is ProtocolListTypeSpec protoList)
        {
            // Top-level protocol-list existentials (e.g., `any P<T>` parsed as ProtocolList)
            // can carry parameterized protocols. Inspect each protocol key.
            foreach (var proto in protoList.Protocols.Keys)
            {
                if (ContainsParameterizedProtocol(proto, typeDatabase))
                    return true;
                // A protocol key itself being a parameterized-protocol base type
                // (e.g., EventStream<UIEvent>) is the pattern we reject.
                if (proto is NamedTypeSpec protoNamed && protoNamed.GenericParameters.Count > 0)
                    return true;
            }
        }
        else if (typeSpec is TupleTypeSpec tuple)
        {
            foreach (var element in tuple.Elements)
                if (ContainsParameterizedProtocol(element, typeDatabase))
                    return true;
        }
        else if (typeSpec is ClosureTypeSpec closure)
        {
            if (ContainsParameterizedProtocol(closure.ReturnType, typeDatabase))
                return true;
            if (closure.Arguments is NamedTypeSpec argNamed)
            {
                if (ContainsParameterizedProtocol(argNamed, typeDatabase))
                    return true;
            }
            else if (closure.Arguments is TupleTypeSpec argTuple)
            {
                foreach (var element in argTuple.Elements)
                    if (ContainsParameterizedProtocol(element, typeDatabase))
                        return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <see cref="ContainsParameterizedProtocol"/> for the type of a stream property. An opaque
    /// <c>some AsyncSequence&lt;Element, Failure&gt;</c> rides the stream bridge like
    /// <c>AsyncStream&lt;Element&gt;</c>, and only the constraint's arguments spell its element,
    /// so the element is checked as that stream's generic argument would be. The bridge carries
    /// no Failure (it stringifies the error). Other members returning an opaque sequence are
    /// boxed as the bare existential and never spell the element, so the general walk leaves the
    /// constraint alone.
    /// </summary>
    public static bool StreamContainsParameterizedProtocol(TypeSpec streamType, ITypeDatabase typeDatabase)
        => ContainsParameterizedProtocol(streamType, typeDatabase)
            || (AsyncStreamHandler.GetOpaqueAsyncSequenceElement(streamType) is { } element
                && GenericArgumentContainsProtocol(element, typeDatabase));

    // A protocol (or protocol composition) as a bound generic's argument: `Array<any P>`.
    private static bool GenericArgumentContainsProtocol(TypeSpec genericArg, ITypeDatabase typeDatabase)
    {
        if (genericArg is NamedTypeSpec gArg &&
            !TypeSpecHelpers.IsGenericTypeParameter(gArg.Name))
        {
            try
            {
                var gSwiftName = SwiftTypeName.FromTypeSpec(gArg);
                if (typeDatabase.TryGetTypeRecord(gSwiftName, out var gRecord) &&
                    gRecord.Kind == TypeRecordKind.Protocol)
                {
                    return true;
                }
            }
            catch { }
        }
        if (genericArg is ProtocolListTypeSpec)
            return true;
        return ContainsParameterizedProtocol(genericArg, typeDatabase);
    }

    /// <summary>
    /// Returns true if any parameter or return type in the method signature contains a
    /// parameterized-protocol generic usage (see <see cref="ContainsParameterizedProtocol"/>).
    /// </summary>
    public static bool SignatureContainsParameterizedProtocol(MethodDecl methodDecl, ITypeDatabase typeDatabase)
    {
        foreach (var arg in methodDecl.CSSignature)
        {
            if (ContainsParameterizedProtocol(arg.SwiftTypeSpec, typeDatabase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns true when a @_cdecl wrapper function should be annotated with @MainActor.
    /// Swift 6 requires the caller to share the isolation context. @MainActor on @_cdecl is
    /// a compile-time constraint only (no ABI change). The C# consumer manages thread affinity.
    ///
    /// Only returns true for @MainActor isolation — NOT for custom global actors.
    /// </summary>
    public static bool NeedsMainActorAnnotation(BaseDecl? parentDecl, bool memberIsMainActorIsolated, bool memberIsNonisolated = false)
    {
        // nonisolated members explicitly opt out of their parent's isolation
        if (memberIsNonisolated)
            return false;

        // Parent type is @MainActor — all members inherit isolation
        if (parentDecl is TypeDecl { IsMainActorIsolated: true })
            return true;

        // Per-member @MainActor isolation (NOT custom actors)
        if (memberIsMainActorIsolated)
            return true;

        return false;
    }

    /// <summary>
    /// Checks whether any closure parameter is an async closure the emitter can NOT
    /// bridge. Baseline async-throwing closures (see
    /// <see cref="ClosureHandler.IsBaselineAsyncThrowingClosure"/>) are emitted via
    /// <c>withCheckedThrowingContinuation</c> and are therefore considered supported;
    /// anything else (async-only, arg-bearing, non-primitive return) falls through
    /// the existing skip path.
    /// </summary>
    public static bool HasUnsupportedAsyncClosure(MethodEnvironment env)
    {
        return env.MethodDecl.CSSignature.Skip(1)
            .Where(env.ClosureHandler.IsClosure)
            .Any(arg =>
            {
                var spec = env.ClosureHandler.GetClosureTypeSpec(arg);
                if (spec == null || !env.ClosureHandler.IsAsyncClosure(spec))
                    return false;
                // Throwing baseline: requires an async-throws outer method — the
                // generated Task {} body uses `try await` and routes errors
                // through the async-throws harness's catch block.
                if (env.ClosureHandler.IsBaselineAsyncThrowingClosure(spec))
                    return !env.MethodDecl.IsAsync || !env.MethodDecl.Throws;
                // Non-throwing baseline: the adapter uses
                // `await` (no try). The outer method must still be async, but
                // it does NOT need to be throwing.
                if (env.ClosureHandler.IsBaselineAsyncNonThrowingClosure(spec))
                    return !env.MethodDecl.IsAsync;
                return true;
            });
    }

    /// <summary>
    /// Returns true when a method declares an async-throwing closure parameter
    /// that cannot be bridged by the async baseline adapter. The P/Invoke
    /// layer emits <c>(context, startFunc)</c> whenever it sees an
    /// async-throwing closure, but the matching Swift-side adapter is only
    /// generated when the method itself is promoted to a <c>@_cdecl</c> wrapper
    /// AND the outer method is <c>async throws</c> AND the closure has the
    /// baseline shape. If any of those fail, the P/Invoke and the Swift wrapper
    /// disagree on the parameter ABI — catch it at the member level so the
    /// method is skipped cleanly instead of emitting a broken binding.
    ///
    /// Also rejects methods whose parameter names collide with the reserved
    /// <c>_SBW</c> prefix used by generated handoff/adapter Swift identifiers —
    /// without this, a sibling param named e.g. <c>_SBWAdapted_x</c> would
    /// shadow the adapter var for a closure named <c>x</c>.
    /// </summary>
    public static bool HasUnbridgeableAsyncThrowingClosure(MethodEnvironment env)
        => HasUnbridgeableAsyncThrowingClosure(env, env.MethodDecl.UsesCdeclMethodWrapper);

    /// <summary>
    /// The same verdict as <see cref="HasUnbridgeableAsyncThrowingClosure(MethodEnvironment)"/>, but
    /// asked BEFORE emission has decided anything — for callers that must agree with what emission
    /// will do rather than with what it has already done.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The plain overload reads <see cref="MethodDecl.UsesCdeclMethodWrapper"/>, which emission sets
    /// inside <c>MethodHandler</c>. Every EMISSION caller runs after that point and reads a settled
    /// flag — correct there, and the reason this must not be folded into the plain overload. Callers
    /// that run EARLIER read a flag that is still false on a method emission will promote, and so
    /// conclude "unbridgeable" for a member that in fact binds cleanly. On the conformance path that
    /// verdict drops the whole interface: the type loses a conformance it satisfies.
    /// </para>
    /// <para>
    /// Only the promotion is predicted. The outer method's own async/throws facts and the closure's
    /// baseline shape are parser facts that emission never changes, so a SYNC member carrying an
    /// async closure stays unbridgeable here exactly as it does at emission — the prediction can only
    /// rescue a member that will genuinely get its adapter.
    /// </para>
    /// </remarks>
    public static bool HasUnbridgeableAsyncThrowingClosureBeforeEmission(MethodEnvironment env)
        => HasUnbridgeableAsyncThrowingClosure(env, WillPromoteToCdeclMethodWrapper(env));

    /// <summary>
    /// Predicts whether emission will promote this method to a <c>@_cdecl</c> method wrapper —
    /// a mirror of the promotion branch in <c>MethodHandler</c>'s method-emission path, for
    /// pre-emission callers that must reach the same verdict emission will.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An already-set flag is honoured first (a caller running after promotion gets the settled
    /// answer). Otherwise the branch's own preconditions are re-checked in the same order emission
    /// applies them: a constructor or an already-wrapped property/constructor never takes this
    /// branch, and a native thunk — which emission prefers and tries first — takes the method off
    /// the <c>@_cdecl</c> path entirely.
    /// </para>
    /// <para>
    /// Async methods promote on a DIFFERENT branch. The synchronous decision path rejects every
    /// async member outright (the shared member gate treats <c>isAsync</c> as a rejection), so
    /// asking it about an async method always answers "no wrapper" — which is exactly the wrong
    /// answer for the async-closure callers this predicate serves. Async promotion is decided by
    /// <see cref="IsAsyncCdeclEligible"/>, the shared predicate emission itself calls.
    /// </para>
    /// </remarks>
    public static bool WillPromoteToCdeclMethodWrapper(MethodEnvironment env)
    {
        var decl = env.MethodDecl;
        if (decl.UsesCdeclMethodWrapper)
            return true;

        if (decl.IsConstructor ||
            decl.UsesCdeclPropertyWrapper ||
            decl.UsesCdeclConstructorWrapper ||
            decl.UsesNativeThunk)
            return false;

        if (decl.IsAsync)
            return IsAsyncCdeclEligible(env);

        if (NativeThunkEmitter.ShouldEmitThunk(env))
            return false;

        return DetermineMethodWrapperDecision(env) == WrapperDecision.WrapperRequired;
    }

    /// <summary>
    /// Whether an async method is eligible for <c>@_cdecl</c> async-wrapper promotion.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the ONE definition of async <c>@_cdecl</c> eligibility: <c>MethodHandler</c>'s
    /// promotion branch calls it to decide, and <see cref="WillPromoteToCdeclMethodWrapper"/> calls
    /// it to predict, so the decision and its prediction cannot drift. The synchronous wrapper
    /// decision can't be reused here — its shared member gate rejects async members, which is why
    /// this eligibility check exists at all and why it is built on
    /// <see cref="HasCdeclCompatibleFunctionShape"/> instead.
    /// </para>
    /// <para>
    /// The <c>UsesWrapperLibrary</c> conjunct is where the two phases can disagree, because emission
    /// runs several wrapper installs BEFORE reaching the async branch and each one sets that flag.
    /// Enumerated, in emission order, with why each is or isn't predictable here:
    /// </para>
    /// <list type="number">
    /// <item>the debug-default-parameter Swift wrapper — the ONE live divergence for an async
    /// method: no async guard, so it fires and then makes this branch decline. Predicted via the
    /// shared <c>WillInstallDebugParamWrapper</c>.</item>
    /// <item>the constructor native thunk, and</item>
    /// <item>the <c>@_cdecl</c> constructor wrapper — both constructor-only, and
    /// <see cref="WillPromoteToCdeclMethodWrapper"/> rejects constructors before reaching
    /// here.</item>
    /// <item>the method native thunk — <c>NativeThunkEmitter.ShouldEmitThunk</c> returns false for
    /// any async method (async uses swifttailcc), so it can never fire first.</item>
    /// <item>the synchronous <c>@_cdecl</c> method wrapper — gated on the wrapper decision, whose
    /// shared member gate rejects async.</item>
    /// <item>the closure <c>@_cdecl</c> wrapper — <c>NeedsClosureCdeclWrapper</c> returns false for
    /// any async method.</item>
    /// <item>the optional-pointer wrapper — explicitly conditioned on <c>!IsAsync</c>.</item>
    /// </list>
    /// <para>
    /// Items 2–7 are inert for the async shapes this predicate serves, so only item 1 needs
    /// mirroring. A method already carrying <c>UsesWrapperLibrary</c> on entry (a bridge-normalized
    /// clone, an <c>ArraySlice</c> normalization, a parser-level wrapper claim) is declined by the
    /// raw flag read, which is correct in both phases.
    /// </para>
    /// </remarks>
    public static bool IsAsyncCdeclEligible(MethodEnvironment env)
    {
        var decl = env.MethodDecl;
        if (!decl.IsAsync || decl.UsesWrapperLibrary)
            return false;
        if (DefaultParameterOverloadEmitter.WillInstallDebugParamWrapper(decl))
            return false;
        if (!HasCdeclCompatibleFunctionShape(env))
            return false;

        return decl.CSSignature.Skip(1).All(p =>
        {
            if (p.IsGeneric) return false;
            // Metatype check runs BEFORE the closure / large-optional / nested-struct
            // bypasses below: AnyClass.Type? would otherwise be widened to UnsafeRawPointer
            // by the async wrapper and the body would still try to render the bare metatype.
            if (IsMetatypeTypeIncludingOptional(p.SwiftTypeSpec)) return false;
            // Closure params are classified through GetClosureTypeSpec, which sees BOTH a bare
            // ClosureTypeSpec and an Optional<Closure> (a NamedTypeSpec "Swift.Optional" whose
            // single generic argument is the closure). Reading `p.SwiftTypeSpec is ClosureTypeSpec`
            // alone let every Optional<Closure> fall through to the unconditional `return true`
            // below, so the method claimed async-@_cdecl eligibility and the two emitters then
            // improvised incompatible carriers for it — the C# P/Invoke passed a 2-word
            // SwiftClosureData by value while the Swift @_cdecl declared a 1-word UnsafeRawPointer
            // and dereferenced it as Optional<closure>, shifting every later register-passed
            // argument (including self).
            var closureSpec = env.ClosureHandler.GetClosureTypeSpec(p);
            if (closureSpec != null)
            {
                // Baseline async closures (throwing + non-throwing) are bridged
                // by the async wrapper via a CheckedContinuation. The throwing
                // baseline requires the outer method to also be `throws` (adapter
                // uses `try await` inside the catch harness). The non-throwing
                // baseline only requires the outer method to be async — the
                // adapter uses plain `await`.
                //
                // That adapter is keyed on a BARE closure parameter on both sides
                // (WrapperEmitter.Async's baselineAsyncClosureParams filter and the
                // (context, startFunc) P/Invoke pair), so an Optional<asyncClosure> has
                // no carrier at all and must not claim eligibility through these arms.
                if (p.SwiftTypeSpec is ClosureTypeSpec)
                {
                    if (env.ClosureHandler.IsBaselineAsyncThrowingClosure(closureSpec))
                        return decl.Throws;
                    if (env.ClosureHandler.IsBaselineAsyncNonThrowingClosure(closureSpec))
                        return true;
                }
                return IsAsyncCdeclBridgeableSyncClosure(env, p);
            }
            if (IsNestedFrozenStructParam(p, env.TypeDatabase)) return false;
            // Frozen blittable struct params are supported in async via heap allocation
            // (NativeMemory.Alloc instead of stackalloc). See WrapperEmitter.Async.cs.
            // Protocol existentials are marshalled as UnsafeRawPointer to the
            // ExistentialContainer1 heap allocation — see CdeclParamMapper.
            return true;
        });
    }

    /// <summary>
    /// Whether a NON-async closure parameter (bare or <c>Optional&lt;Closure&gt;</c>) on an async
    /// method can ride the same <c>(funcPtr, context)</c> carrier the synchronous <c>@_cdecl</c>
    /// closure wrapper already uses — a pair of <c>UnsafeMutableRawPointer?</c> on the Swift side
    /// reconstituted into a native Swift closure by
    /// <see cref="ClosureEmitter.GetSwiftClosureAdapterCode"/>, and a pair of <c>IntPtr</c> on the
    /// C# side (<c>MarshalledType.CdeclClosureFuncPtr</c> / <c>CdeclClosureContext</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the ONE definition of that carrier's applicability on the async path:
    /// <see cref="IsAsyncCdeclEligible"/> calls it to decide whether the method may be promoted at
    /// all, and the async Swift wrapper emitter calls it to decide whether to emit the pointer pair
    /// plus the adapter. Splitting the two would let the P/Invoke and the <c>@_cdecl</c> signature
    /// disagree on register count, which is silent register corruption rather than a compile error.
    /// </para>
    /// <para>
    /// The escaping requirement is load-bearing and is what keeps genuinely non-escaping closures
    /// out: the async wrapper hands the adapter to a detached <c>Task</c>, so the closure is
    /// invoked AFTER the <c>@_cdecl</c> function has returned. Only an effectively-escaping closure
    /// gets the Swift-ARC <c>_SBClosureCtx</c> owner token that keeps the GCHandle alive until
    /// Swift releases the adapter; a non-escaping one is freed by the C# wrapper's <c>finally</c>
    /// the moment the call returns, and the Task would then invoke a freed delegate.
    /// <c>Optional&lt;Closure&gt;</c> is always effectively escaping, so every optional callback
    /// qualifies.
    /// </para>
    /// </remarks>
    public static bool IsAsyncCdeclBridgeableSyncClosure(MethodEnvironment env, ArgumentDecl arg)
    {
        var spec = env.ClosureHandler.GetClosureTypeSpec(arg);
        if (spec == null)
            return false;
        // Async closures belong to the CheckedContinuation bridge, not this carrier.
        if (env.ClosureHandler.IsAsyncClosure(spec))
            return false;
        if (!env.ClosureHandler.IsSupportedClosure(spec))
            return false;
        // @convention(c) closures are a single raw function pointer on both sides and never
        // reach the funcPtr+context carrier. Count optional closures too, matching the
        // closureParamCount every other RequiresThunk call site computes.
        var closureParamCount = env.MethodDecl.CSSignature.Skip(1).Count(env.ClosureHandler.IsClosure);
        if (!env.ClosureHandler.RequiresThunk(spec, env.EmissionSymbol, closureParamCount))
            return false;
        return IsEffectivelyEscaping(spec, arg.SwiftTypeSpec, env.ClosureHandler);
    }

    private static bool HasUnbridgeableAsyncThrowingClosure(MethodEnvironment env, bool usesCdeclMethodWrapper)
    {
        var closureArgs = env.MethodDecl.CSSignature.Skip(1)
            .Where(env.ClosureHandler.IsClosure)
            .ToList();
        if (closureArgs.Count == 0) return false;

        bool hasBridgeableShape = closureArgs.Any(arg =>
        {
            var spec = env.ClosureHandler.GetClosureTypeSpec(arg);
            if (spec == null) return false;
            return env.ClosureHandler.IsAsyncThrowingClosure(spec)
                || (env.ClosureHandler.IsAsyncClosure(spec)
                    && env.ClosureHandler.IsBaselineAsyncNonThrowingClosure(spec));
        });
        if (!hasBridgeableShape) return false;

        // Reserved-prefix collision: any param named _SBW* would shadow generated
        // handoff/adapter/widened identifiers inside the Swift wrapper scope.
        if (env.MethodDecl.CSSignature.Skip(1).Any(p =>
            p.Name != null && p.Name.StartsWith("_SBW", System.StringComparison.Ordinal)))
        {
            return true;
        }

        return closureArgs.Any(arg =>
        {
            var spec = env.ClosureHandler.GetClosureTypeSpec(arg);
            if (spec == null) return false;
            // Only the shapes the P/Invoke arm gives a (context, startFunc) pair are judged here;
            // any other async closure is refused upstream by IsSupportedClosure.
            if (env.ClosureHandler.IsAsyncThrowingClosure(spec)
                || (env.ClosureHandler.IsAsyncClosure(spec)
                    && env.ClosureHandler.IsBaselineAsyncNonThrowingClosure(spec)))
                return !IsAsyncClosureBridged(env, arg, usesCdeclMethodWrapper);
            return false;
        });
    }

    /// <summary>
    /// Whether an async closure parameter reaches the (context, startFunc) bridge on this member's
    /// route: the C# P/Invoke passes the pair only when this holds, the Swift wrapper builds the
    /// adapter only when it holds, and a member with a closure for which it fails is skipped
    /// (<see cref="HasUnbridgeableAsyncThrowingClosure(MethodEnvironment)"/>). One predicate for all
    /// three, so the pair and the adapter cannot disagree.
    /// <para>
    /// The closure must be a bare (non-Optional) baseline shape — an Optional async closure has no
    /// carrier on either side. Two routes carry it: an async <c>@_cdecl</c> method wrapper, which
    /// builds the adapter inside its task (the outer method must be async, and also throwing when
    /// the closure throws, since the adapter is awaited with <c>try</c>), and a <c>@_cdecl</c>
    /// constructor wrapper, which builds the adapter before calling the initializer
    /// (<see cref="ConstructorWrapperEmitter.EvaluateWrapperEligibility"/> admits only constructors
    /// whose every closure it can carry this way).
    /// </para>
    /// </summary>
    public static bool IsAsyncClosureBridged(MethodEnvironment env, ArgumentDecl arg)
        => IsAsyncClosureBridged(env, arg, env.MethodDecl.UsesCdeclMethodWrapper);

    private static bool IsAsyncClosureBridged(MethodEnvironment env, ArgumentDecl arg, bool usesCdeclMethodWrapper)
    {
        if (arg.SwiftTypeSpec is not ClosureTypeSpec spec || !env.ClosureHandler.IsAsyncClosure(spec))
            return false;
        if (!env.ClosureHandler.IsBaselineAsyncClosure(spec))
            return false;
        // An async initializer is not a constructor-wrapper member: it is promoted to the async
        // method wrapper like any async method, and takes that route's rule below.
        if (env.MethodDecl.IsConstructor && env.MethodDecl.UsesCdeclConstructorWrapper)
            return true;
        return usesCdeclMethodWrapper
            && env.MethodDecl.IsAsync
            && (!spec.Throws || env.MethodDecl.Throws);
    }

    /// <summary>
    /// Returns true when a method has its own generic type parameters that are NOT inherited
    /// from the parent type. In Swift ABI JSON, methods on generic types include the parent's
    /// generic signature (e.g., &lt;τ_0_0 where τ_0_0 : Describable&gt;) in GenericSig. This means
    /// <see cref="MethodDecl.IsGeneric"/> returns true for ALL methods on generic types, not just
    /// methods with their own generic params (like <c>func pair&lt;T,U&gt;(...)</c>).
    ///
    /// This helper distinguishes the two cases: parent-inherited generics (which the generic
    /// dispatch emitter handles) vs method-own generics (which require different wrapper patterns).
    /// </summary>
    public static bool HasMethodOwnGenericParameters(MethodDecl methodDecl)
    {
        if (!methodDecl.IsGeneric)
            return false;

        // Collect parent type generic parameter names
        var parentTypeParamNames = methodDecl.ParentDecl is TypeDecl td && td.IsGeneric
            ? new HashSet<string>(td.GenericParameters.Select(p => p.TypeName))
            : new HashSet<string>();

        // A method has its own generics if any of its generic params are NOT in the parent's set
        return methodDecl.GenericParameters.Any(p => !parentTypeParamNames.Contains(p.TypeName));
    }

    /// <summary>
    /// Returns true when <paramref name="memberGenericParams"/> place a generic-parameter
    /// constraint on a PARENT-declared generic parameter that the parent type itself does
    /// not declare — the constrained-extension shape (e.g.
    /// <c>extension Box where Base : UIView</c> or the same-type <c>where Base == Foo</c>)
    /// where the constraint lives on the member's own generic signature, not the parent's.
    /// <para>
    /// The generated wrapper's conformance/dispatch extension is emitted unconditionally
    /// (no where-clause), so any extra constraint on a parent-declared generic parameter is
    /// invisible at the call site and swiftc rejects the unconditional conformance because
    /// the member is only available under the extension's where-clause. Both the
    /// generic-static-dispatch method path and the instance-class-dispatch property path
    /// share this failure mode, so both share this predicate.
    /// </para>
    /// <para>
    /// Member-local generic parameters (introduced by the member signature rather than
    /// inherited from the parent) are filtered out by the parent-name membership test:
    /// their constraints are scoped to the member and do not require propagation onto the
    /// conformance extension.
    /// </para>
    /// </summary>
    public static bool GenericParamsNarrowParentConstraints(
        IEnumerable<GenericArgumentDecl> memberGenericParams, TypeDecl parentTypeDecl)
    {
        if (!parentTypeDecl.IsGeneric) return false;

        // Parent's set of generic-parameter names and the conformances it already
        // declares on them. A member constraint keyed to a parent param that is NOT in
        // this conformance set narrows the parent.
        var parentParamNames = new HashSet<string>(StringComparer.Ordinal);
        var parentConformances = new HashSet<string>(StringComparer.Ordinal);
        foreach (var gp in parentTypeDecl.GenericParameters)
        {
            parentParamNames.Add(gp.TypeName);
            foreach (var c in gp.GenericConformances)
                parentConformances.Add(BuildNarrowingConformanceKey(c));
            foreach (var c in gp.AssosiatedTypeConformances)
                parentConformances.Add(BuildNarrowingConformanceKey(c));
        }

        foreach (var gp in memberGenericParams)
        {
            // Only constraints on parent-declared generic params can narrow the
            // conformance extension — member-local generics are scoped to the member.
            if (!parentParamNames.Contains(gp.TypeName)) continue;
            foreach (var c in gp.GenericConformances)
            {
                if (!parentConformances.Contains(BuildNarrowingConformanceKey(c)))
                    return true;
            }
            foreach (var c in gp.AssosiatedTypeConformances)
            {
                if (!parentConformances.Contains(BuildNarrowingConformanceKey(c)))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Builds a path + target + kind key for narrowing-conformance comparison. Path
    /// captures both direct (<c>τ_0_0</c>) and associated-type (<c>τ_0_0.Element</c>)
    /// constraints, ConformanceTarget distinguishes different protocols/types on the
    /// same parameter, and Kind separates protocol conformance from same-type constraints
    /// (<c>where N == Foo</c>).
    /// </summary>
    public static string BuildNarrowingConformanceKey(GenericParameterConformance c)
        => $"{string.Join(".", c.Path)}|{c.ConformanceTarget.ModuleQualifiedName}|{c.Kind}";

    /// <summary>
    /// Returns true if a type is a generic container that can't be handled by @_cdecl wrappers.
    /// Allows: Optional&lt;value-type&gt; (IndirectResult), Optional&lt;reference&gt; (nullable pointer),
    /// Array, Dictionary, Set (UnsafeRawPointer transport), Result&lt;T,E&gt; (UnsafeRawPointer transport).
    /// Blocks: Optional&lt;protocol existential&gt; (needs proxy conversion).
    /// </summary>
    public static bool IsUnsupportedGenericContainer(TypeSpec typeSpec, ITypeDatabase typeDatabase)
    {
        if (!CdeclParamMapper.IsGenericContainerType(typeSpec))
            return false;
        if (IsOptionalSupportedForCdecl(typeSpec, typeDatabase))
            return false;  // Optional<value-type/reference>: IndirectResult or nullable pointer
        if (IsSupportedCollectionType(typeSpec))
            return false;  // Array, Dictionary, Set pass through via UnsafeRawPointer
        if (IsSupportedResultType(typeSpec))
            return false;  // Result<T,E> passes through via UnsafeRawPointer
        return true;  // Optional<existential> still blocked
    }

    /// <summary>
    /// Returns true for Result&lt;T, E&gt; types that can be transported through @_cdecl
    /// wrappers via UnsafeRawPointer + initializeMemory(as:) / assumingMemoryBound(to:).pointee.
    /// Result is a frozen enum — its memory layout is stable and can be safely copied
    /// through the boundary as raw bytes.
    /// </summary>
    public static bool IsSupportedResultType(TypeSpec typeSpec)
    {
        return typeSpec is NamedTypeSpec named &&
            named.Name == "Swift.Result" && named.GenericParameters.Count == 2;
    }

    /// <summary>
    /// Returns true for metatype types (Any.Type, T.Type, etc.) which are not
    /// C-representable in @_cdecl wrappers. The generator renders them as bare "Type"
    /// which doesn't exist in Swift, causing compilation errors.
    /// Handles both flat names ("Any.Type") and nested NamedTypeSpec chains
    /// (Foundation → Decimal → Type) produced by TypeSpecParser for module-qualified metatypes.
    /// </summary>
    public static bool IsMetatypeType(TypeSpec typeSpec)
    {
        if (typeSpec is NamedTypeSpec named)
        {
            // Metatypes appear as "Any.Type", "SomeModule.SomeType.Type", or bare "Type"
            if (named.Name == "Type" || named.Name.EndsWith(".Type"))
                return true;

            // TypeSpecParser produces nested InnerType chains for dotted names:
            // "Foundation.Decimal.Type" → Foundation(Decimal(Type))
            // Walk the chain to find the leaf — if it's "Type", this is a metatype.
            var inner = named.InnerType;
            while (inner != null)
            {
                if (inner.Name == "Type" && inner.InnerType == null)
                    return true;
                inner = inner.InnerType;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns true when <paramref name="typeSpec"/> is either a metatype directly
    /// (<see cref="IsMetatypeType"/>) or a single-arg <c>Swift.Optional</c> whose payload is
    /// a metatype (<c>AnyClass.Type?</c>, <c>Foundation.Decimal.Type?</c>). Wrapper-eligibility
    /// gates use this so the Swift wrapper does not try to render <c>(any AnyObject.Type).self</c>
    /// or fall back to the bare token <c>Type</c>. Distinct from <see cref="IsMetatypeType"/>
    /// because <see cref="MetatypeStrategy"/> intentionally only collapses bare metatypes —
    /// collapsing <c>Optional&lt;Metatype&gt;</c> there would lose the Optional wrapping in the
    /// type-record graph.
    /// </summary>
    public static bool IsMetatypeTypeIncludingOptional(TypeSpec typeSpec)
    {
        if (IsMetatypeType(typeSpec))
            return true;
        if (typeSpec is NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 } opt)
            return IsMetatypeType(opt.GenericParameters[0]);
        return false;
    }

    /// <summary>
    /// Returns true for Swift.Optional&lt;T&gt; type specs (any generic parameter count &gt; 0).
    /// </summary>
    public static bool IsOptionalType(TypeSpec typeSpec)
        => typeSpec is NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: > 0 };

    /// <summary>
    /// Returns true for Optional types that can be handled by @_cdecl wrappers:
    /// - Optional&lt;reference&gt;: nullable pointer ABI (UnsafeMutableRawPointer?)
    /// - Optional&lt;value-type&gt;: IndirectResult via resultPtr
    /// - Optional&lt;Any&gt;: buffer-pointer ABI (UnsafeRawPointer to a SwiftOptional&lt;ExistentialContainer0&gt;
    ///   payload, loaded as Optional&lt;Any&gt; in the wrapper)
    /// - Optional&lt;Self&gt;: nullable class pointer ABI (ObjC-bridged protocol methods)
    /// Returns false for Optional&lt;protocol existential&gt; which needs proxy conversion
    /// that the @_cdecl IndirectResult path doesn't handle.
    /// </summary>
    public static bool IsOptionalSupportedForCdecl(TypeSpec typeSpec, ITypeDatabase typeDatabase)
    {
        if (!IsOptionalType(typeSpec))
            return false;
        // Optional<protocol existential> needs special proxy conversion
        if (CdeclParamMapper.IsProtocolExistentialType(typeSpec, typeDatabase))
        {
            if (typeSpec is NamedTypeSpec optSpec && optSpec.GenericParameters.Count == 1)
            {
                // Exception: Optional<Any> (empty protocol list) — passed by buffer pointer.
                // C# emits SwiftOptional<ExistentialContainer0> matching Swift's 32-byte
                // Optional<Any> layout (4-word EC; nil via null-metadata extra-inhabitant).
                // CdeclParamMapper loads as Optional<Any> directly.
                if (optSpec.GenericParameters[0] is ProtocolListTypeSpec { Protocols.Count: 0 })
                    return true;
                // Exception: Optional<Self> — Self resolves to the concrete class type at call site.
                // Used for ObjC-bridged protocol methods like decodedObject(fromAPIResponse:) -> Self?.
                // The DynamicSelf fast path in TryGetTypeRecord returns AnyType{Kind=Protocol},
                // which incorrectly flags Optional<Self> as Optional<existential>. Allow it here.
                if (optSpec.GenericParameters[0].IsDynamicSelf)
                    return true;
                // Exception: Optional<generic-param> on generic-extension static dispatch
                // (e.g., `GenericType<N>.method(...) -> N?` shape). The ABI looks up τ_0_X
                // and returns a Protocol-kind TypeRecord placeholder, which makes
                // IsProtocolExistentialType report true. The protocol-based static dispatch
                // path handles the wrapping correctly via RenderSwiftTypeSpecWithSugaredNames
                // + initializeMemory(as: Optional<N>.self).
                if (optSpec.GenericParameters[0] is NamedTypeSpec genericInner
                    && TypeSpecHelpers.IsGenericTypeParameter(genericInner.Name))
                    return true;
            }
            return false;
        }
        return true;
    }

    /// <summary>
    /// Returns true when <paramref name="typeSpec"/> is an Optional whose payload is a single
    /// class-bound existential (one <c>AnyObject</c>- or superclass-constrained protocol). Such a
    /// value is the compact 2-word <c>[classRef][witnessTable]</c> cell, which Swift returns in
    /// registers (x0:x1), not via an indirect-result pointer in x8. The raw method-dispatch-thunk
    /// fallback assumes an x8 sret contract, but the <c>...Tj</c> dispatch thunk clobbers x8 to load
    /// the vtable slot before tailing to the implementation — so the sret buffer is never written and
    /// C# reads nil even for a present value. Routing the RETURN through an @_cdecl wrapper makes
    /// Swift capture the register-returned value and write it into a stable result buffer that C#
    /// reads via <c>ClassExistentialContainer1.ReadHeapCell</c> (offset-0 null-niche check in
    /// <see cref="OptionalProjection"/>).
    ///
    /// Return-position only: the parameter path keeps rejecting <c>Optional&lt;existential&gt;</c>
    /// (its reconstruction has separate pointer/handle assumptions). Class-bound only: the 5-word
    /// opaque <c>Optional&lt;any P&gt;</c> is genuinely sret-returned and its dispatch thunk preserves
    /// x8, so it already works on the raw path and must stay there.
    /// </summary>
    public static bool IsOptionalClassBoundExistentialReturn(TypeSpec typeSpec, ITypeDatabase typeDatabase)
    {
        if (typeSpec is not NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 } opt)
            return false;
        if (!CdeclParamMapper.IsProtocolExistentialType(opt.GenericParameters[0], typeDatabase))
            return false;
        var handler = new ExistentialHandler(typeDatabase);
        var protocolList = handler.ToProtocolListTypeSpec(opt.GenericParameters[0]);
        return protocolList != null && handler.IsClassBoundArity1Existential(protocolList);
    }

    /// <summary>
    /// Returns true for Optional&lt;T&gt; where T is a reference-like type (Class, ObjC-bridged, ObjC-rooted).
    /// These use nullable pointer ABI (UnsafeMutableRawPointer?) in @_cdecl wrappers.
    ///
    /// Path 1: TypeRecord check — Class, ObjC-bridged, ObjC-rooted kinds, with NSString typedef exclusion
    /// (e.g., CALayerContentsGravity wraps NSString as a struct, not a class — Unmanaged requires class).
    ///
    /// Path 2: Fallback via MarshallingHelpers.IsOptionalObjCBridged for unresolved Apple framework
    /// ObjC classes, with defense-in-depth guards (!ContainsGenericParameters, !IsPointerType).
    ///
    /// Path 3: Concrete-class fallback for modules that ship Swift classes whose names do not
    /// always match an ObjC class prefix (RealityFoundation.Entity, RealityKit.AnchorEntity,
    /// SceneKit.ProgramNode). Opt-in per-module via the <c>concreteClassFallback</c> flag in
    /// <c>apple-frameworks.json</c>. Same defense-in-depth guards as Path 2.
    /// </summary>
    public static bool IsOptionalWithReferenceInner(TypeSpec typeSpec, ITypeDatabase typeDatabase)
    {
        if (!IsOptionalType(typeSpec))
            return false;

        var inner = ((NamedTypeSpec)typeSpec).GenericParameters[0];
        if (inner is not NamedTypeSpec innerNamed)
            return false;

        // Path 1: Type has a TypeRecord — check kind directly
        if (typeDatabase.TryGetTypeRecord(inner, out var typeRecord))
        {
            // ObjC-bridgeable value types (e.g., Foundation.URL) bridge to ObjC class pointers
            // at the @_cdecl boundary via _ObjectiveCBridgeable — they use nullable pointer ABI like classes.
            if (MarshallingHelpers.IsObjCBridgeable(typeRecord))
                return true;

            // ObjC-bridged structs/enums: allow nullable pointer ABI for types that bridge
            // to ObjC classes via _ObjectiveCBridgeable (e.g., IndexPath → NSIndexPath).
            // The getter returns via `as AnyObject` and setter reconstructs via
            // `Unmanaged<AnyObject>.fromOpaque($0).takeUnretainedValue() as! T`.
            // Exclude NSString typedefs (e.g., CALayerContentsGravity) — they wrap NSString
            // via RawRepresentable, not _ObjectiveCBridgeable. `as AnyObject` gives a boxed
            // Swift struct, not NSString, so round-trip fails.
            if (typeRecord.Kind == TypeRecordKind.Struct || typeRecord.Kind == TypeRecordKind.Enum)
            {
                if (MarshallingHelpers.IsObjCBridged(typeRecord) &&
                    !(AppleFrameworkRegistry.TryGetNetTypeName(innerNamed.Name, out var remapped) &&
                      remapped == "Foundation.NSString"))
                    return true;
                return false;
            }

            return typeRecord.Kind == TypeRecordKind.Class ||
                   MarshallingHelpers.IsObjCBridged(typeRecord) ||
                   MarshallingHelpers.IsObjCRooted(typeRecord);
        }

        // Path 2: Unresolved Apple framework ObjC class fallback.
        // Delegate to MarshallingHelpers.IsOptionalObjCBridged which handles both the
        // TypeRecord path AND the fallback heuristic: IsOptionalFallbackModule +
        // !IsNestedType + !IsKnownAppleValueType + HasObjCClassPrefix.
        // Since Path 1 already handled the TypeRecord case, this only triggers the
        // fallback heuristic. Add defense-in-depth checks matching TypeProjectionFactory.
        if (!innerNamed.ContainsGenericParameters &&
            !AppleFrameworkRegistry.IsPointerType(innerNamed.Name) &&
            MarshallingHelpers.IsOptionalObjCBridged(typeSpec, typeDatabase))
            return true;

        // Path 3: Concrete-class fallback for modules that ship Swift classes whose names
        // don't always match an ObjC class prefix (RealityFoundation.Entity,
        // RealityKit.AnchorEntity, SceneKit.ProgramNode). Same defense-in-depth as Path 2,
        // plus the same module/value-type/nested guards TypeProjectionFactory uses.
        if (!innerNamed.ContainsGenericParameters &&
            !AppleFrameworkRegistry.IsPointerType(innerNamed.Name) &&
            !AppleFrameworkRegistry.IsNestedType(innerNamed.Name) &&
            !AppleFrameworkRegistry.IsKnownValueType(innerNamed.Name))
        {
            var dotIndex = innerNamed.Name.IndexOf('.');
            if (dotIndex > 0)
            {
                var moduleName = innerNamed.Name.Substring(0, dotIndex);
                if (AppleFrameworkRegistry.IsConcreteClassFallbackModule(moduleName))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true for collection container types that can be transported through @_cdecl
    /// wrappers via UnsafeRawPointer + .load(as:) / resultPtr.initializeMemory(as:).
    /// ClosedRange&lt;Bound: Comparable&gt; rides the same UnsafeRawPointer transport — it's an
    /// in-place frozen struct (no out-of-line storage) whose bytes can be moved across the
    /// boundary identically to the other collections.
    /// </summary>
    public static bool IsSupportedCollectionType(TypeSpec typeSpec)
    {
        return typeSpec is NamedTypeSpec named &&
            named.Name is "Swift.Array" or "Swift.Dictionary" or "Swift.Set" or "Swift.ClosedRange";
    }

    /// <summary>
    /// Returns true when an Optional type needs decomposed getter/setter wrappers.
    /// This applies to Optional&lt;T&gt; where T is a complex enum or non-frozen struct
    /// (both use opaque SafeHandle payloads where VWT InitializeWithCopy crashes Mono).
    /// The decomposed pattern passes (rawPayload, hasValue) as separate parameters,
    /// with the Optional being reconstructed on the Swift side.
    /// </summary>
    public static bool IsDecomposedOptionalType(TypeSpec typeSpec, ITypeDatabase typeDatabase)
    {
        if (typeSpec is not NamedTypeSpec named || named.Name != "Swift.Optional" || named.GenericParameters.Count != 1)
            return false;
        var inner = named.GenericParameters[0];
        if (inner is not NamedTypeSpec innerNamed)
            return false;
        if (!typeDatabase.TryGetTypeRecord(innerNamed, out var typeRecord))
            return false;
        // Exclude ObjC bridged/rooted types — they use .Handle, not .Payload.DangerousGetHandle()
        if (MarshallingHelpers.IsObjCBridged(typeRecord) || MarshallingHelpers.IsObjCRooted(typeRecord))
            return false;
        // Exclude native-remapped types (URL → NSUrl, Data → NSData) — they use conversion methods
        if (typeRecord.NativeTypeName != null)
            return false;
        // Exclude classes — they use nullable pointer ABI (IntPtr.Zero = None)
        if (typeRecord.Kind == TypeRecordKind.Class)
            return false;
        // Complex enums (non-simple) use opaque SafeHandle payloads
        if (typeRecord.Kind == TypeRecordKind.Enum && !typeRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum))
            return true;
        // Non-frozen structs also use opaque SafeHandle payloads
        if (typeRecord.Kind == TypeRecordKind.Struct && !MarshallingHelpers.IsTypeFrozen(typeRecord))
            return true;
        return false;
    }

    /// <summary>
    /// Returns true if the type spec represents a nested Apple framework type that can't
    /// be represented in @_cdecl wrapper parameters (e.g., OuterType.InnerType).
    /// C-compatible structs (CGSize, UIEdgeInsets) work fine, but pure Swift nested types
    /// fail at wrapper compilation.
    /// </summary>
    public static bool IsNestedType(TypeSpec typeSpec)
    {
        return typeSpec is NamedTypeSpec named &&
            named.HasModule() &&
            AppleFrameworkRegistry.IsNestedType(named.Name);
    }

    /// <summary>
    /// Per-param check: is this argument a nested frozen struct with no C representation?
    /// Nested type: the name after stripping the module prefix still contains a dot.
    /// e.g. "ModuleName.NestedOuter.Inner" -> "NestedOuter.Inner" (has dot = nested)
    /// vs   "ModuleName.Point" -> "Point" (no dot = top-level)
    /// A nested platform value projected onto a primitive (URLError.Code) is not one: every
    /// @_cdecl wrapper's parameter lowering (<see cref="CdeclParamMapper"/>) carries it as that
    /// primitive. Refusing it here would leave the member on a Swift-convention wrapper that takes
    /// the value by address while the managed side passes the primitive.
    /// </summary>
    public static bool IsNestedFrozenStructParam(ArgumentDecl arg, ITypeDatabase typeDatabase)
    {
        if (arg.SwiftTypeSpec is not NamedTypeSpec namedSpec)
            return false;
        if (!typeDatabase.TryGetTypeRecord(namedSpec, out var typeRecord))
            return false;
        if (typeRecord.Kind != TypeRecordKind.Struct)
            return false;
        if (!MarshallingHelpers.IsTypeFrozen(typeRecord))
            return false;
        if (CdeclParamMapper.PrimitiveCarriedPlatformValue(namedSpec, typeRecord) is not null)
            return false;
        var name = namedSpec.Name;
        var dotIndex = name.IndexOf('.');
        if (dotIndex >= 0 && name.Substring(dotIndex + 1).Contains('.'))
            return true;
        return false;
    }

    /// <summary>
    /// Whether a type is a C typedef Swift imports under a nested name (<c>UIFont.Weight</c> is
    /// <c>UIFontWeight</c>, recorded as the clang USR <c>c:@T@UIFontWeight</c>). C has a name for
    /// it, so a <c>@_cdecl</c> signature may take it by value.
    /// </summary>
    public static bool IsImportedCTypedef(TypeSpec typeSpec) =>
        typeSpec is NamedTypeSpec { Usr: var usr } && TypeDatabaseExtensions.IsClangTypedefUsr(usr);

    /// <summary>
    /// Whether a nested Swift type (<c>Outer.Inner</c>) reaches the wrapper's C signature
    /// <em>by value</em>, which <c>@_cdecl</c> refuses with "type of the parameter cannot be
    /// represented in Objective-C".
    /// </summary>
    /// <remarks>
    /// Nesting on its own stopped being disqualifying once non-primitive frozen structs began
    /// travelling as <c>UnsafeRawPointer</c> and being rebuilt in the wrapper body: a nested name
    /// in the body is ordinary Swift, and only the signature has to be C-representable. One arm of
    /// the lowering still writes the Swift type into the signature, though — the system/Apple
    /// frozen structs the mapper passes by value because they are C-representable. That test is
    /// module-based, so a <em>nested</em> type from one of those modules satisfies it and lands in
    /// the signature under a spelling C has no name for.
    /// <para>The category is read back from the mapper rather than re-derived here. The by-value
    /// arm is guarded by its own SIMD and ObjC-bridged wedges, and a copy of that condition would
    /// be free to drift away from the lowering it is supposed to describe; asking which category a
    /// parameter actually lowers to cannot.</para>
    /// </remarks>
    public static bool IsByValueNestedStructParam(ArgumentDecl arg, MethodEnvironment env)
    {
        if (!IsNestedType(arg.SwiftTypeSpec) || IsImportedCTypedef(arg.SwiftTypeSpec))
            return false;
        return CdeclParamMapper.Describe(arg, "p", env).Category == CdeclParamCategory.SystemFrozenStruct;
    }

    /// <summary>
    /// Whether a frozen struct argument crosses the native boundary as a pointer to its Swift-layout
    /// bytes (the <c>CdeclFrozenStruct</c> carrier: P/Invoke <c>IntPtr</c>, call argument
    /// <c>{name}Ptr</c>) rather than as the value. Two routes need it: a @_cdecl wrapper, which cannot
    /// name a custom struct in its C signature, and a native thunk, whose one-register-per-argument
    /// model only holds for an indirectly passed struct when the caller hands over the address
    /// explicitly. The P/Invoke signature, the body's pointer setup and its unsafe context all key off
    /// this one predicate so the three cannot disagree.
    /// <para>A simple enum a direct Swift-convention import takes by address (a non-frozen one, or any
    /// <c>inout</c> one: <see cref="DirectSwiftCallLowering.PassesSimpleEnumByAddress"/>) rides the same
    /// carrier: a buffer of the enum's runtime size, written and read back through its case codec.</para>
    /// </summary>
    public static bool PassesFrozenStructByAddress(ArgumentDecl arg, MethodEnvironment env)
        => (env.MethodDecl.UsesCdeclWrapper && IsNonPrimitiveFrozenStructParam(arg, env.TypeDatabase))
            || (env.MethodDecl.UsesNativeThunk && NativeThunkEmitter.ForwardsParameterByAddress(arg, env.TypeDatabase))
            || DirectSwiftCallLowering.PassesSimpleEnumByAddress(arg, env);

    /// <summary>
    /// Per-param check: is this argument a non-primitive frozen struct?
    /// @_cdecl rejects "Swift structs cannot be represented in Objective-C" for custom frozen
    /// struct types. Primitives (Int, Float, Bool, CGFloat) and String are handled via
    /// GetCdeclParamMapping.
    /// </summary>
    public static bool IsNonPrimitiveFrozenStructParam(ArgumentDecl arg, ITypeDatabase typeDatabase)
    {
        var spec = arg.SwiftTypeSpec;
        if (CdeclParamMapper.IsCdeclPrimitive(spec))
            return false;
        if (spec is NamedTypeSpec strNamed && strNamed.Name == "Swift.String")
            return false;
        if (typeDatabase.TryGetTypeRecord(spec, out var typeRecord) &&
            typeRecord.Kind == TypeRecordKind.Struct &&
            MarshallingHelpers.IsTypeFrozen(typeRecord))
        {
            // System/Apple framework frozen structs (CGRect, CGSize, Foundation.Date, etc.)
            // are blittable and safe for @_cdecl by-value passing. Only custom frozen structs
            // from third-party/user libraries need UnsafeRawPointer marshalling.
            // SIMD vectors are the exception inside the "system frozen" set: the input-side
            // ABI mismatch (Swift NEON vector register vs .NET HFA across s0,s1,s2,…) drops
            // every lane past the first. Treat them as non-primitive so PInvokeEmitter wires
            // up the CdeclFrozenStruct (stackalloc + IntPtr) marshalling that preserves all
            // lanes — keeping CdeclParamMapper.Map's SIMD wedge in lockstep on the Swift side.
            // ObjC-bridgeable frozen value structs are the second exception, for a different
            // reason: @_cdecl lowers such a parameter to a bridged object pointer rather than to
            // the struct's value bytes, so by-value passing hands the wrapper the first word of
            // the value where it expects a pointer. They take the same CdeclFrozenStruct path,
            // matching CdeclParamMapper's ObjCBridgedValueStruct arm on the Swift side.
            if (spec is NamedTypeSpec namedSpec && CdeclParamMapper.IsSystemFrozenStruct(namedSpec)
                && !CdeclParamMapper.IsSimdVectorType(namedSpec)
                && !CdeclParamMapper.IsObjCBridgedValueStruct(namedSpec))
                return false;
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
    public static bool HasCdeclCompatibleFunctionShape(MethodEnvironment env, bool supportsInoutString = false)
    {
        // Guard 4: xcframework mode required
        if (!IsXCFrameworkMode(env.TypeDatabase))
            return false;
        // Guard 5b: Generic parent type — allow non-final class instance methods with concrete signatures
        var parentTypeDecl = env.ParentDecl as TypeDecl;
        if (parentTypeDecl?.IsGeneric == true)
        {
            if (!GenericDispatchEmitter.CanEmitGenericDispatch(env, parentTypeDecl, GenericDispatchKind.Method))
                return false;
        }
        // Guard 5c: inout parameters on generic parent types — concrete (non-T-referencing)
        // inout params are threaded through the protocol boundary as UnsafeMutableRawPointer,
        // with load/call/write-back inside the extension body (mirroring the direct @_cdecl
        // pattern). T-referencing inout params are still rejected because a typed pointer
        // can't bind to an opaque generic parameter at the protocol signature level.
        if (parentTypeDecl?.IsGeneric == true)
        {
            var parentGenericParamNames = parentTypeDecl.GenericParameters
                .Select(p => p.TypeName)
                .ToHashSet();
            if (env.MethodDecl.CSSignature.Skip(1).Any(a => a.IsInOut &&
                TypeSpecReferencesGenericParam(a.SwiftTypeSpec, parentGenericParamNames)))
                return false;
        }
        // Guard 5d: inout params with types that have C# ABI mismatch.
        // MapInout produces one address. These secondary producers have not qualified the
        // primary method wrapper's initialized String storage/writeback capability, so keep
        // that opt-in off by default. Qualified synchronous closure wrappers opt in explicitly.
        // Other mismatched carriers and non-copyable values also retain
        // their existing restrictions; pointer width alone does not establish a sound contract.
        if (HasInoutWithAbiMismatch(env, supportsInoutString))
            return false;
        // Guard 6: No method-level generics
        if (env.MethodDecl.IsGeneric)
            return false;
        // Guard 6a: Raw generic type params in signature (e.g., from parent generics leaking)
        if (HasRawGenericTypeParams(env.MethodDecl))
            return false;
        // Guard 6b: Not actor parent (nonisolated members opt out, unless the signature
        // contains a parameterized-protocol type that requires iOS 16+ runtime support).
        // Async methods (including instance methods normalized from actor isolation) route
        // through the async @_cdecl wrapper and are safe — Task { await self.method() }
        // handles the actor hop automatically. An actor isolates its instances, not its type, so
        // its own static methods are not guarded here.
        if (parentTypeDecl is ClassDecl { IsActor: true } && !env.MethodDecl.IsAsync &&
            env.MethodDecl.MethodType != MethodType.Static &&
            (!env.MethodDecl.IsNonisolated ||
             SignatureContainsParameterizedProtocol(env.MethodDecl, env.TypeDatabase)))
            return false;
        // Guard 10: Variadic parameters — supported via the unsafeBitCast bridge when the
        // shape is simple (see MethodWrapperEmitter.IsSupportedVariadicShape). Otherwise the
        // wrapper would pass [T] where T... is expected, causing a Swift compile error.
        if (env.MethodDecl.HasVariadicParameter && !MethodWrapperEmitter.IsSupportedVariadicShape(env))
            return false;
        // Guard 11: (removed — noncopyable struct parents now use borrowing pointer semantics)
        // Guards 15-15d: Return type checks
        var returnSpec = env.MethodDecl.CSSignature.First().SwiftTypeSpec;
        // Opaque returns (some Protocol): ALLOWED — @_cdecl wrapper boxes into existential.
        // Closure returns: blocked here because wrapper-owned trampoline paths (ClosureEmitter,
        // OptionalPointerWrapper, ArraySliceNormalization) use this predicate to check function shape.
        // MethodWrapperEmitter.ShouldEmitWrapper allows closure returns, but the
        // trampoline paths don't handle closure return marshalling (they delegate to the method wrapper).
        if (returnSpec is ClosureTypeSpec)
            return false;
        // Tuple returns: allowed — routed through IndirectResult (resultPtr buffer).
        // DynamicSelf returns: allowed for class parents — Self resolves to parent class type.
        // Structs/enums with DynamicSelf blocked — Unmanaged requires class type.
        if (returnSpec.IsDynamicSelf && env.ParentDecl is not ClassDecl)
            return false;
        // Guard 17: Nested type returns — ALLOWED. @_cdecl wrapper return types are always
        // C-compatible (Int32, UnsafeMutableRawPointer, void+resultPtr). Nested type names only
        // appear in function bodies (initializeMemory(as:), rawValue casts), which is valid Swift.

        // Guard 10: No protocol existential return
        if (CdeclParamMapper.IsProtocolExistentialType(returnSpec, env.TypeDatabase))
            return false;
        // Guard 10b: No metatype return (including Optional<Metatype>). Secondary wrapper
        // paths (closure / large-optional / ArraySlice) reach this gate independently of
        // MethodWrapperEmitter.ShouldEmitWrapper, so the metatype check has to be here too —
        // otherwise a method with a closure/large-optional/ArraySlice trigger plus an
        // AnyClass.Type? return would slip through and emit an invalid wrapper.
        if (IsMetatypeTypeIncludingOptional(returnSpec))
            return false;
        return true;
    }

    /// <summary>
    /// Returns true if any inout parameter has a type whose C# ABI representation
    /// doesn't match MapInout's single UnsafeMutableRawPointer pattern.
    /// Producers without initialized String storage support reject String. Non-pointer
    /// representation (non-frozen → SafeHandle, classes → Unmanaged) and incompatible
    /// copy semantics (non-copyable) remain rejected for every producer.
    /// </summary>
    public static bool HasInoutWithAbiMismatch(MethodEnvironment env, bool supportsInoutString = false)
        => HasInoutWithAbiMismatch(env.MethodDecl, env.TypeDatabase, supportsInoutString);

    /// <inheritdoc cref="HasInoutWithAbiMismatch(MethodEnvironment, bool)"/>
    /// <remarks>Decl+database overload for callers (e.g. the member-validation pipeline) that
    /// have no <see cref="MethodEnvironment"/> yet.</remarks>
    public static bool HasInoutWithAbiMismatch(MethodDecl methodDecl, ITypeDatabase typeDatabase,
        bool supportsInoutString = false)
    {
        foreach (var arg in methodDecl.CSSignature.Skip(1))
        {
            if (!arg.IsInOut) continue;
            if (!supportsInoutString && arg.SwiftTypeSpec is NamedTypeSpec inoutNamed && inoutNamed.Name == "Swift.String")
                return true;
            if (typeDatabase.TryGetTypeRecord(arg.SwiftTypeSpec, out var inoutTypeRec))
            {
                if (inoutTypeRec.Kind == TypeRecordKind.Class ||
                    MarshallingHelpers.IsObjCBridged(inoutTypeRec) ||
                    MarshallingHelpers.IsObjCRooted(inoutTypeRec) ||
                    MarshallingHelpers.IsObjCBridgeable(inoutTypeRec) ||
                    inoutTypeRec.Kind == TypeRecordKind.Protocol ||
                    inoutTypeRec.Kind == TypeRecordKind.Existential ||
                    inoutTypeRec.Flags.HasFlag(TypeRecordFlags.NonCopyable) ||
                    (!MarshallingHelpers.IsTypeFrozen(inoutTypeRec) && inoutTypeRec.Kind != TypeRecordKind.Enum))
                    return true;
            }
            else
            {
                // No TypeRecord — commonly a foreign ObjC/Foundation type never registered in the
                // TypeDatabase (e.g. NSMutableAttributedString). Its layout can't be verified for a
                // safe UnsafeMutableRawPointer round-trip, and every fallback path is wrong for it:
                // the raw CallConvSwift P/Invoke (PInvokeEmitter's ObjC-bridged / enum arms) drops
                // the inout modifier, and a MethodWrapper's own P/Invoke emission calls
                // GetTypeRecordOrThrow and throws. Treat it as a confirmed mismatch so the caller
                // declines the wrapper (and the MemberValidationPipeline inout+large-Optional gate
                // skips the member cleanly) rather than emitting a wrapper that mis-forwards inout.
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns true if the given parent type declaration is a generic class type.
    /// Used to determine whether protocol-based type erasure is needed in emission.
    /// </summary>
    public static bool IsGenericClassParent(BaseDecl? parentDecl)
    {
        return parentDecl is ClassDecl cd && cd.IsGeneric;
    }

    /// <summary>
    /// Returns true when a property's declared type is a closure, bare or wrapped in a single
    /// <c>Optional</c>. Those are the two shapes a property accessor can carry a closure in;
    /// a closure nested any deeper (inside an Array, a tuple, a user generic) is refused
    /// earlier by the collection-nesting gate and never reaches a wrapper.
    /// </summary>
    public static bool PropertyTypeIsClosureOrOptionalClosure(TypeSpec typeSpec)
        => typeSpec is ClosureTypeSpec
           || (typeSpec is NamedTypeSpec { Name: "Swift.Optional" } opt
               && opt.GenericParameters.Count == 1
               && opt.GenericParameters[0] is ClosureTypeSpec);

    /// <summary>
    /// Returns true if the given parent type declaration is any generic type (class or struct).
    /// Used to determine whether generic wrapper emission is needed.
    /// </summary>
    public static bool IsGenericParent(BaseDecl? parentDecl)
    {
        return parentDecl is TypeDecl td && td.IsGeneric;
    }

    /// <summary>
    /// Centralized generic dispatch guard: determines whether a member on a generic parent
    /// type needs the static protocol dispatch pattern (protocol with static method + metatype cast)
    /// as opposed to instance protocol dispatch (protocol conformance + existential cast).
    ///
    /// The decision differs by member kind:
    /// - Method: delegates to <see cref="MethodWrapperEmitter.NeedsGenericStaticDispatch"/> —
    ///   needs static dispatch when parent is generic struct, or class with T in signature.
    /// - Property: needs static dispatch when parent is generic struct (not class),
    ///   OR when parent is generic class but the property type references T.
    /// - Constructor: delegates to <see cref="ConstructorWrapperEmitter.NeedsGenericStaticFactory"/> —
    ///   needs static factory when parent is generic struct, or class with T in constructor params.
    ///
    /// Returns false if the parent is not generic, or if the parent type declaration is null.
    /// </summary>
    /// <param name="env">The method environment (contains ParentDecl, MethodDecl).</param>
    /// <param name="memberKind">Which kind of member is being checked.</param>
    /// <param name="propertyDecl">Required for Property kind — the property being checked.</param>
    /// <returns>True if static dispatch is needed; false if instance dispatch suffices or no generic dispatch is needed.</returns>
    public static bool NeedsGenericDispatch(
        MethodEnvironment env,
        MemberKind memberKind,
        PropertyDecl? propertyDecl = null)
    {
        if (!IsGenericParent(env.ParentDecl))
            return false;

        var parentTypeDecl = env.ParentDecl as TypeDecl;
        if (parentTypeDecl == null)
            return false;

        switch (memberKind)
        {
            case MemberKind.Method:
                return GenericDispatchEmitter.NeedsStaticDispatch(env, parentTypeDecl, GenericDispatchKind.Method);

            case MemberKind.Property:
                if (propertyDecl != null)
                    return GenericDispatchEmitter.NeedsStaticDispatchForProperty(env, parentTypeDecl, propertyDecl);
                return GenericDispatchEmitter.NeedsStaticDispatch(env, parentTypeDecl, GenericDispatchKind.PropertyGetter);

            case MemberKind.Constructor:
                return GenericDispatchEmitter.NeedsStaticDispatch(env, parentTypeDecl, GenericDispatchKind.Constructor);

            default:
                return false;
        }
    }

    /// <summary>
    /// Recursively checks whether a TypeSpec references any of the given generic type parameter names.
    /// Handles NamedTypeSpec (including generic parameters), ClosureTypeSpec, TupleTypeSpec,
    /// ProtocolListTypeSpec, and AssociatedTypeReferenceSpec.
    /// </summary>
    public static bool TypeSpecReferencesGenericParam(TypeSpec spec, HashSet<string> genericParamNames)
    {
        if (spec is NamedTypeSpec named)
        {
            if (genericParamNames.Contains(named.Name))
                return true;
            foreach (var gp in named.GenericParameters)
            {
                if (TypeSpecReferencesGenericParam(gp, genericParamNames))
                    return true;
            }
        }
        else if (spec is ClosureTypeSpec closure)
        {
            if (TypeSpecReferencesGenericParam(closure.ReturnType, genericParamNames))
                return true;
            if (TypeSpecReferencesGenericParam(closure.Arguments, genericParamNames))
                return true;
        }
        else if (spec is TupleTypeSpec tuple)
        {
            foreach (var elem in tuple.Elements)
            {
                if (TypeSpecReferencesGenericParam(elem, genericParamNames))
                    return true;
            }
        }
        else if (spec is ProtocolListTypeSpec protocolList)
        {
            foreach (var proto in protocolList.Protocols.Keys)
            {
                if (TypeSpecReferencesGenericParam(proto, genericParamNames))
                    return true;
            }
        }
        else if (spec is AssociatedTypeReferenceSpec assocRef)
        {
            // Associated type references like τ_0_0.Element reference the base generic param.
            if (genericParamNames.Contains(assocRef.BaseType))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Diagnostic shim: returns the name of the first guard that rejects the method for @_cdecl
    /// wrapping, or null if the method would be wrapped. For logging/the emission report only —
    /// never feeds generated C#. Delegates to the single eligibility traversal so the reason can
    /// never disagree with <see cref="MethodWrapperEmitter.ShouldEmitWrapper"/> (Finding 12).
    /// </summary>
    public static string? GetRejectionReason(MethodEnvironment env)
        => MethodWrapperEmitter.EvaluateWrapperEligibility(env).Reason;

    /// <summary>
    /// Kind-routed twin of <see cref="GetRejectionReason"/>: asks the emitter that would actually
    /// have produced this member's wrapper. Routing matters for initializers — the method
    /// traversal rejects every constructor with the bare token <c>constructor</c>, which is a
    /// true statement about the wrong emitter and tells a consumer nothing. Accessors keep the
    /// method answer: the safety marker is a method-level attribute and property-level surfacing
    /// is a separate wiring.
    /// </summary>
    internal static string? GetWrapperRejectionReason(MethodEnvironment env)
        => env.MethodDecl.IsConstructor
            ? ConstructorWrapperEmitter.EvaluateWrapperEligibility(env).Reason
            : MethodWrapperEmitter.EvaluateWrapperEligibility(env).Reason;

    /// <summary>
    /// Returns true if any parameter or return type in the method signature contains
    /// raw ABI generic type parameters (τ_0_0, τ_1_0, etc.) that would cause Swift
    /// compilation failures. Uses the same TypeSpec traversal as EveryProtocolEmitter.
    /// </summary>
    public static bool HasRawGenericTypeParams(MethodDecl methodDecl)
    {
        foreach (var arg in methodDecl.CSSignature)
        {
            if (arg.SwiftTypeSpec != null && ContainsRawGenericTypeParam(arg.SwiftTypeSpec))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Recursively checks if a TypeSpec contains a raw ABI generic type parameter.
    /// Public so property/subscript wrapper emitters can check individual type specs.
    /// </summary>
    public static bool ContainsRawGenericTypeParam(TypeSpec typeSpec)
    {
        switch (typeSpec)
        {
            case NamedTypeSpec named:
                if (TypeSpecHelpers.IsGenericTypeParameter(named.Name))
                    return true;
                foreach (var gp in named.GenericParameters)
                {
                    if (ContainsRawGenericTypeParam(gp))
                        return true;
                }
                return false;

            case TupleTypeSpec tuple:
                foreach (var elem in tuple.Elements)
                {
                    if (ContainsRawGenericTypeParam(elem))
                        return true;
                }
                return false;

            case ClosureTypeSpec closure:
                if (ContainsRawGenericTypeParam(closure.Arguments))
                    return true;
                if (ContainsRawGenericTypeParam(closure.ReturnType))
                    return true;
                return false;

            case ProtocolListTypeSpec protocolList:
                foreach (var proto in protocolList.Protocols.Keys)
                {
                    if (ContainsRawGenericTypeParam(proto))
                        return true;
                }
                return false;

            case AssociatedTypeReferenceSpec assocType:
                return TypeSpecHelpers.IsGenericTypeParameter(assocType.BaseType);

            default:
                return false;
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // CallConvSwift ABI Safety — determines whether @_cdecl is REQUIRED
    // for a method/constructor/property to avoid ABI mismatches.
    // Orthogonal to ShouldEmitWrapper() validation gates.
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Determines whether a method requires @_cdecl wrapping for ABI safety or functional reasons.
    /// Note: With CallConvSwift eliminated, all eligible methods now get @_cdecl wrappers
    /// regardless of this check. This method is retained for diagnostic/reporting purposes
    /// (SB0001 diagnostic, operator wrapper decisions).
    /// </summary>
    public static bool RequiresCdeclForAbiSafety(MethodEnvironment env)
    {
        // Typed throws (throws(ErrorType)) requires @_cdecl wrapper because the swifterror
        // register contains the raw typed error value, NOT a boxed Error existential.
        // Our error extraction code (SBW_GetErrorDescription, SBW_ExtractTypedError) uses
        // Unmanaged<AnyObject>.fromOpaque() which crashes on raw enum/struct values.
        // The @_cdecl wrapper catches the error in Swift and boxes it properly.
        if (env.MethodDecl.HasTypedThrows)
            return true;

        // Generic type constructors need @_cdecl wrapper for metatype dispatch.
        // The @_cdecl wrapper builds the specialized metatype (e.g., Wrapper<T>.self) from
        // raw metadata pointers and dispatches the init via protocol cast. Without this,
        // C# calls the mangled allocating init symbol directly via CallConvSwift, which
        // crashes on both Mono (no CallConvSwift) and NativeAOT (missing metatype).
        // Exclude nested types that only inherit their parent's generic context
        // (e.g., AuthenticationInterceptor<A>.RefreshWindow): the constructor wrapper spells
        // the type with a generic argument list, which lands on the nested name rather than
        // the parent that declares the parameters.
        if (env.MethodDecl.IsConstructor && env.ParentDecl is TypeDecl genericParent && genericParent.IsGeneric
            && !IsInheritedGenericContext(genericParent))
            return true;

        // All class allocating constructors need @_cdecl wrappers.
        // Swift's allocating init (__allocating_init) uses @convention(method) which passes
        // @thick Self.Type as a hidden metatype parameter — same pattern as static methods.
        // On Mono JIT, the CallConvSwift P/Invoke doesn't include this parameter, causing
        // the call to read garbage from the metatype register → SIGSEGV (jit-info.c:918).
        // Even parameterless constructors crash (Keychain(), MD5()) because the hidden
        // metatype is always present in the allocating init ABI. Constructors with MarshalAs
        // parameters (BooleanDisposable(bool)) compound the issue.
        // The generic constructor check above already handles generic classes for metatype
        // dispatch; this catches the remaining non-generic class constructors.
        if (env.MethodDecl.IsConstructor && env.ParentDecl is ClassDecl)
            return true;

        // All struct constructors need @_cdecl wrappers because:
        // 1. Frozen structs: Larger ones use SwiftIndirectResult to return the constructed value,
        //    and Mono JIT can't handle CallConvSwift + SwiftIndirectResult → jit-info.c:918
        //    assertion (e.g., a three-parameter struct init taking two enums and a destination).
        //    Even smaller frozen struct constructors with MarshalAs parameters (bool, enum)
        //    crash on Mono with CallConvSwift.
        // 2. Non-frozen structs: Also use SwiftIndirectResult (always passed indirectly),
        //    causing the same Mono JIT crash. A non-frozen struct constructor with only
        //    primitive params (CallConvSwift + SwiftIndirectResult) still crashes.
        // The @_cdecl wrapper uses a resultPtr buffer pattern that avoids both issues.
        // Note: failable non-frozen struct constructors are blocked by ShouldEmitWrapper
        // (VWT-based initialization incompatible with @_cdecl's Optional<T>.initialize(to:)).
        if (env.MethodDecl.IsConstructor && env.ParentDecl is StructDecl)
            return true;

        // Class methods need @_cdecl in two cases:
        // 1. Static methods: Swift's @convention(method) passes @thick Self.Type (metatype)
        //    as a hidden parameter. The C# P/Invoke doesn't include this parameter, so the
        //    direct call reads garbage from the metatype register → SIGSEGV.
        // 2. Non-final instance methods: use Tj dispatch thunks (vtable indirection).
        //    Direct CallConvSwift against Tj symbols crashes on both Mono and NativeAOT.
        // Final class instance methods use direct symbols with SwiftSelf — safe for CallConvSwift.
        if (env.ParentDecl is ClassDecl classDecl)
        {
            if (env.MethodDecl.MethodType == MethodType.Static)
                return true;  // Hidden metatype parameter
            if (!classDecl.IsFinal && !env.MethodDecl.IsFinal)
                return true;  // Tj dispatch thunk
        }

        // Non-frozen struct instance members: C# projects these as ClassWithOpaquePayload
        // (SafeHandle/IntPtr self), but the Swift ABI expects SwiftSelf<T> (struct by value
        // in registers). CallConvSwift with IntPtr self doesn't match — crashes on Mono.
        // @_cdecl wrapper bridges this by accepting UnsafeRawPointer self_ and extracting
        // the struct value with .load(as:) or .assumingMemoryBound(to:).pointee.
        if (IsNonFrozenStructInstanceMember(env))
            return true;

        // Check self type for instance methods on frozen structs.
        // SwiftSelf<T> passes the struct by value in registers — if the struct has
        // float fields, Mono/NativeAOT may put them in wrong registers (GPR vs FPR).
        if (IsSelfTypeCdeclRequired(env))
            return true;

        // Check return type
        var returnSpec = env.MethodDecl.CSSignature.First().SwiftTypeSpec;
        if (!returnSpec.IsEmptyTuple && IsReturnTypeCdeclRequired(returnSpec, env.TypeDatabase))
            return true;

        // Check parameters
        foreach (var arg in env.MethodDecl.CSSignature.Skip(1))
        {
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                continue;
            if (arg.SwiftTypeSpec.IsEmptyTuple)
                continue;

            // Closure params require @_cdecl for the adapter mechanism (converting C# delegates
            // to Swift closures via function pointer + context pair). This is a functional
            // requirement, not ABI safety, but the wrapper is still required.
            if (env.ClosureHandler.IsClosure(arg))
                return true;

            if (IsParamTypeCdeclRequired(arg.SwiftTypeSpec, env))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Property-specific overload: checks the property type for ABI safety.
    /// Getter return = property type, setter param = property type.
    /// </summary>
    public static bool RequiresCdeclForAbiSafety(MethodEnvironment env, PropertyDecl propertyDecl)
    {
        // All class instance property accessors need @_cdecl wrappers:
        // - Non-final: Tj dispatch thunks (vtable indirection) crash on both runtimes.
        // - Final: Direct symbols with SwiftSelf — NativeAOT handles this correctly but
        //   Mono JIT can't handle CallConvSwift + SwiftSelf → jit-info.c:918 assertion.
        // Static properties are excluded — they don't use SwiftSelf.
        if (env.ParentDecl is ClassDecl && !propertyDecl.IsStatic)
            return true;

        // Non-frozen struct instance properties: same as method path — C# has IntPtr self
        // but Swift expects SwiftSelf<T> (struct by value). @_cdecl required.
        if (!propertyDecl.IsStatic && IsNonFrozenStructInstanceMember(env))
            return true;

        // Check self type for properties on frozen structs (SwiftSelf<T> passes struct by value)
        if (IsSelfTypeCdeclRequired(env))
            return true;

        var typeSpec = propertyDecl.SwiftTypeSpec;

        // Check as return type (getter)
        if (IsReturnTypeCdeclRequired(typeSpec, env.TypeDatabase))
            return true;

        // Check as parameter type (setter)
        if (propertyDecl.Accessors.OfType<SetAccessorDecl>().Any())
        {
            if (IsParamTypeCdeclRequired(typeSpec, env))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Determines whether a closure parameter should be treated as effectively escaping.
    /// Optional closures in Swift are always escaping by definition — there is no
    /// <c>@noescape Optional&lt;Closure&gt;</c>. The ABI parser only propagates the escaping
    /// attribute to top-level ClosureTypeSpec nodes, not those wrapped in Optional, so
    /// callers must check both <c>IsEscaping</c> and <c>IsOptionalClosure</c>.
    /// </summary>
    /// <param name="closureTypeSpec">The inner ClosureTypeSpec (unwrapped from Optional if applicable).</param>
    /// <param name="originalType">The original argument's SwiftTypeSpec (may be Optional&lt;Closure&gt;).</param>
    /// <param name="closureHandler">The closure handler for Optional detection.</param>
    /// <returns><c>true</c> if the closure is escaping or wrapped in Optional; otherwise <c>false</c>.</returns>
    public static bool IsEffectivelyEscaping(ClosureTypeSpec closureTypeSpec, TypeSpec originalType, ClosureHandler closureHandler)
    {
        return closureTypeSpec.IsEscaping || closureHandler.IsOptionalClosure(originalType);
    }

    /// <summary>
    /// Method-aware effective escaping decision. A closure assigned through a property setter is
    /// stored by Swift and therefore escapes regardless of the parser attributes on the synthetic
    /// setter parameter.
    /// </summary>
    public static bool IsEffectivelyEscaping(
        ClosureTypeSpec closureTypeSpec,
        TypeSpec originalType,
        ClosureHandler closureHandler,
        MethodDecl methodDecl)
    {
        return methodDecl.IsStoredClosurePropertySetter ||
            IsEffectivelyEscaping(closureTypeSpec, originalType, closureHandler);
    }

    /// <summary>
    /// Detects the genuine ABI-unsafe direct-CallConvSwift case: an async method that lost
    /// its <c>@_cdecl</c> wrapper and would otherwise emit a P/Invoke against Swift's mangled
    /// async symbol with <see cref="CallConvSwift"/>. The Swift async ABI is not stable
    /// for direct P/Invoke — continuation tracking, executor hopping, and error propagation
    /// are all under-specified at this boundary — so the method must be skipped with a
    /// diagnostic instead of emitted as a working-looking-but-broken API.
    ///
    /// <para><b>Discriminator:</b> behind the flag-family early-returns (any wrapper flag means
    /// a real Swift symbol exists with Swift CC, which is safe), the predicate fires only
    /// for async methods whose signature carries a feature the legacy direct path cannot
    /// service correctly:</para>
    /// <list type="bullet">
    /// <item><b>Method-level generics</b> (e.g. <c>some Protocol</c> in StoreKit
    /// <c>Product.purchase(confirmIn: some UIScene)</c>) — the cdecl wrapper would need to
    /// emit a generic Swift function that captures the metatype, which the wrapper emitter
    /// doesn't yet support. The legacy path has no place to plumb the metatype.</item>
    /// <item><b>Closure parameters</b> on async methods — closure ownership transfer needs the
    /// destroy-thunk projection that lives only on the cdecl-wrapped path. The legacy
    /// <c>@_silgen_name</c> trampoline cannot bridge a Swift async to a cdecl callback.
    /// Pinned by <c>SilgenNameTrampolineTests.Async_WithClosureParam_NoConversion_*</c>.</item>
    /// <item><b>Existential parameters</b> (<c>any Protocol</c>, protocol compositions) on
    /// async methods — PWT passing is ABI-unsafe through the legacy path.</item>
    /// </list>
    ///
    /// <para><b>Handled elsewhere, not by this predicate:</b> async methods on generic
    /// class parents (<c>AsyncGenericContainer&lt;T&gt;.processAsync</c>, <c>fetchOrThrow</c>)
    /// are NOT serviced by this gate — they reach it with <see cref="MethodDecl.UsesWrapperLibrary"/>
    /// set (a <c>@_silgen_name</c> async wrapper is emitted), so the wrapper-library early-return
    /// above lets them past. They are an <b>ABI mismatch, not a working path</b>: the wrapper is
    /// itself a generic instance method, so Swift passes <c>self</c> + the parent's type metadata
    /// through the implicit self / metadata registers while the C# CallConvSwift P/Invoke hands
    /// them over as trailing <c>IntPtr</c> args (TMetadata, _selfClass) — the registers hold
    /// garbage and the call SIGSEGVs. They are suppressed at their source in
    /// <see cref="MemberValidationPipeline"/> (the parent-generic async gate next to the
    /// CSM routing) so no live wrong-ABI method ships. Sync methods through the legacy path are
    /// out of scope here — they go through SB0001 / <see cref="HasNonBlittablePInvokeTypes"/>.</para>
    ///
    /// <para><b>Out of scope:</b> the wrapper-library "symbol missing in wrapper dylib" case
    /// The wrapper-library "symbol missing in wrapper dylib" case for MusicKit
    /// <c>MusicPlayer.Queue.insert&lt;S: Sequence&gt;</c> cannot be detected from method
    /// flags alone: many legitimate paths (ArraySlice, default-parameter, metatype-array,
    /// protocol-extension wrappers) set <see cref="MethodDecl.UsesWrapperLibrary"/> without
    /// a <c>@_cdecl</c> flag because they emit <c>@_silgen_name</c> wrappers whose symbols
    /// ARE present in the wrapper dylib. Distinguishing real misses requires a wrapper-export
    /// cross-reference (not yet implemented).</para>
    /// </summary>
    /// <param name="env">The method environment (after all wrapper flags have been resolved).</param>
    /// <returns><c>true</c> when the C# emission must skip this method with an
    /// "ABI-unsafe direct call" diagnostic; <c>false</c> when the legacy path is safe.</returns>
    public static bool IsSkippedWrapperDirectPInvoke(MethodEnvironment env)
    {
        // Predicate is xcframework-mode only. Outside xcframework mode the wrapper library
        // doesn't exist, no wrapper symbols are emitted, and the legacy CallConvSwift
        // direct-P/Invoke is the only available path — there's no "skipped wrapper" condition
        // to detect. Test fixtures that don't set AsyncLibraryName fall into this branch.
        if (!IsXCFrameworkMode(env.TypeDatabase))
            return false;

        // Methods routed through any wrapper path that physically emits a Swift symbol
        // (cdecl wrapper, native ARM64 thunk, OptionalPointer wrapper, standalone closure
        // wrapper) have a real entry point in the wrapper dylib — they are safe.
        if (env.MethodDecl.UsesCdeclWrapper
            || env.MethodDecl.UsesNativeThunk
            || env.MethodDecl.HasOptionalPointerWrapper
            || env.MethodDecl.HasClosureCdeclWrapper)
            return false;

        // Methods routed through the wrapper library (via @_silgen_name in ArraySlice,
        // default-parameter, metatype-array, protocol-extension emitters, etc.) have an
        // emitted wrapper symbol with Swift CC — calling them with CallConvSwift is correct
        // even without a @_cdecl flag. Filter them out before flagging async.
        if (env.MethodDecl.UsesWrapperLibrary)
            return false;

        // Sync methods through the legacy direct-CallConvSwift path are diagnosed via SB0001
        // / HasNonBlittablePInvokeTypes — marked with [Obsolete] and still emitted, except for
        // the module-internal subset whose body becomes a throwing tombstone. Either way the
        // declaration survives. The trigger here is async-specific because the Swift async ABI is the
        // boundary that's under-specified for direct P/Invoke.
        if (!env.MethodDecl.IsAsync)
            return false;

        // Method-level generics on async: `some Protocol` and explicit `<T>` parameters
        // require per-call metatype passing the legacy async path can't synthesise. Use
        // HasMethodOwnGenericParameters to scope this to METHOD-OWN generics (the parser folds
        // the parent's generic signature into MethodDecl.GenericParameters, so MethodDecl.IsGeneric
        // is true even for a method with no own generic). The bare parent-generic-only async shape
        // (e.g. `Container<T>.processAsync()`) is NOT this predicate's responsibility: it is
        // suppressed upstream by the parent-generic async gate in MemberValidationPipeline.ValidateMethodEmission
        // (or specialized via CSM routing) before emission ever reaches the direct path — so
        // returning false for it here is correct and does NOT mean it "flows through the legacy path".
        if (HasMethodOwnGenericParameters(env.MethodDecl))
            return true;

        // Async + closure / existential parameter: closures need the destroy-thunk projection
        // that only the cdecl wrapper plumbs through; existentials (any Protocol /
        // ProtocolListTypeSpec) need PWT passing. Skip the return slot (CSSignature[0]).
        foreach (var arg in env.MethodDecl.CSSignature.Skip(1))
        {
            if (env.ClosureHandler.IsClosure(arg))
                return true;
            if (env.ExistentialHandler.IsExistential(arg.SwiftTypeSpec))
                return true;
        }

        // Simple-signature async — legacy direct path is empirically safe.
        return false;
    }

    /// <summary>
    /// True when a member reaches the direct-CallConvSwift path carrying <b>no mitigation</b>:
    /// no @_cdecl wrapper, no native thunk and no @_silgen_name free-function wrapper, while
    /// <see cref="HasNonBlittablePInvokeTypes(MethodEnvironment)"/> predicts a non-blittable
    /// signature from the Swift declaration.
    ///
    /// <para>This is the <b>advisory</b> condition — it drives the SB0001 marker, not a refusal
    /// to emit. The prediction runs on the Swift type spec, before projection, so it fires on
    /// shapes the emitter then passes <i>indirectly</i> and which call correctly: an open generic
    /// (<c>identity&lt;T&gt;(_: T) -&gt; T</c>) predicts "generic container in the signature" yet
    /// lowers to a fully blittable <c>(SwiftIndirectResult, IntPtr payload, IntPtr metadata)</c>
    /// extern that round-trips its value. Treating this predicate as fatal would therefore
    /// destroy working surface; the fatal subset is
    /// <see cref="IsUncallableInternalDirectDispatch"/>.</para>
    ///
    /// <para>Accessors are excluded because the property/subscript accessor path never reaches
    /// the marker.</para>
    /// </summary>
    internal static bool HasUnmitigatedNonBlittableCallConvSwift(MethodEnvironment env) =>
        !env.MethodDecl.IsAccessor
        && !env.MethodDecl.UsesCdeclWrapper
        && !env.MethodDecl.UsesNativeThunk
        && !env.MethodDecl.UsesFreeFunctionWrapper
        && HasNonBlittablePInvokeTypes(env);

    /// <summary>
    /// The subset of <see cref="HasUnmitigatedNonBlittableCallConvSwift"/> that has <b>no call
    /// route at all</b>: a @_cdecl wrapper is not merely undesirable but impossible, and the
    /// direct-CallConvSwift fallback it is left with carries a signature the Swift calling
    /// convention cannot deliver.
    ///
    /// <para>Impossibility is decided on what the wrapper would have to spell, since the wrapper
    /// compiles as a separate client module and can only name what that module can see. Two
    /// independent ways to be unspellable, and either is sufficient: the member is itself
    /// module-internal (its own symbol cannot be named), or its parent type is, so the wrapper
    /// body cannot reconstruct <c>self</c> through a module-qualified path. Both are the same
    /// proof, differing only in which name is missing, so both belong to the same floor; gating
    /// on the member's own flag alone would leave a public member on a
    /// <c>@usableFromInline internal</c> parent emitting a live call that faults.</para>
    ///
    /// <para>The receiver half deliberately shares
    /// <see cref="IsParentTypeModuleInternal"/> with the wrapper-eligibility gate rather than
    /// carrying its own, broader notion of unspellability. The two must agree by construction:
    /// this floor may only fire where that gate has already refused the wrapper, so a member it
    /// tombstones is one the emitter has itself established cannot be wrapped — never one whose
    /// wrapper merely failed to materialise for some other reason.</para>
    ///
    /// <para>A member with a fully blittable signature is NOT in this set however unspellable it
    /// is: those call correctly through the direct path today (a plain <c>Bool</c>/<c>Int</c>
    /// setter on an internal-but-exported symbol round-trips). It is the combination — no wrapper
    /// possible AND a signature carrying an existential / SafeHandle / multi-register value —
    /// that leaves the emitted call with nothing sound to bind to, and invoking one faults the
    /// process rather than failing cleanly.</para>
    ///
    /// <para>Members in this set are emitted as throwing tombstones: the declaration and its
    /// attributes stay so a conformance requiring the member still compiles (dropping it would
    /// be CS0535) and the pinned public surface does not silently shrink, but the body throws
    /// instead of making a call that cannot work.</para>
    /// </summary>
    internal static bool IsUncallableInternalDirectDispatch(MethodEnvironment env) =>
        (env.MethodDecl.IsModuleInternal || IsParentTypeModuleInternal(env))
        && HasUnmitigatedNonBlittableCallConvSwift(env);

    /// <summary>
    /// True when the member reaches the direct-CallConvSwift path carrying an
    /// <c>Optional&lt;T&gt;</c> that is wider than the single pointer-sized slot that path gives
    /// it — a value the emitted call physically cannot transfer intact.
    ///
    /// <para>This is a <b>second, independent</b> floor alongside
    /// <see cref="IsUncallableInternalDirectDispatch"/>, and the two overlap only by coincidence.
    /// That one asks whether a call route exists at all and answers from visibility; this one
    /// assumes the route exists and asks whether the bytes fit. Neither subsumes the other: the
    /// blittability predicate behind the first is <b>width-blind</b> — the truncating fallback
    /// declares its return as <c>IntPtr</c>, which is perfectly .NET-blittable, so a member can be
    /// public, wrappable in principle, and still silently lose half its return value.</para>
    ///
    /// <para>What goes wrong without this floor: the emitter's preferred route for a wide Optional
    /// is a Swift wrapper with an out-buffer parameter, but that route is conditional on the member
    /// being wrapper-eligible. When it is not — an internal parent, a generic parent, a
    /// generic or opaque return, a DynamicSelf return — the emitter falls back to a direct P/Invoke
    /// that declares the Optional as one <c>IntPtr</c>, then hands the address of that
    /// pointer-sized local to a marshaller which copies the type metadata's full
    /// <c>Size</c> out of it. For a 16-byte <c>Optional&lt;String&gt;</c> that reads 8 real bytes
    /// and 8 bytes of whatever else was on the stack. It is not a corrupt payload with an intact
    /// nil flag either: an Optional whose payload has spare bits carries no separate tag byte, so
    /// the value witness derives Some-vs-None from the full width — and the discriminating bits
    /// are exactly the ones that were never transferred. The observable result is a nil that
    /// decodes as a non-nil garbage value, or differently on each runtime, with no diagnostic.</para>
    ///
    /// <para>Deliberately <b>not</b> keyed on <c>IsLargeOptionalParam</c> alone. That predicate is
    /// a routing preference and calls several genuinely one-word Optionals "large" — notably
    /// <c>Optional&lt;Array&gt;</c>, <c>Optional&lt;Dictionary&gt;</c> and
    /// <c>Optional&lt;Set&gt;</c>, each a single refcounted pointer using null as its extra
    /// inhabitant. Those members bind correctly on the direct path today, so refusing them would
    /// destroy working surface to fix a bug they do not have. The width question is therefore
    /// asked separately, of <see cref="DirectOptionalAbi"/>, which answers only from lowerings it
    /// can positively establish.</para>
    ///
    /// <para>Accessors are deliberately <b>in</b> scope, unlike
    /// <see cref="HasUnmitigatedNonBlittableCallConvSwift"/>, which excludes them because the
    /// advisory marker it drives is never rendered on the accessor path. That exclusion is about
    /// where a marker can be printed; this is about whether a call can be correct. A
    /// <c>public var name: String?</c> getter on a wrapper-ineligible parent truncates exactly
    /// like the equivalent method, so excluding accessors here would leave the defect reachable
    /// through the most ordinary shape a Swift API has.</para>
    ///
    /// <para>Like the sibling floor, members in this set are emitted as throwing tombstones rather
    /// than dropped: the declaration and its attributes stay, so conformances still compile and
    /// the pinned public surface does not silently shrink, but the body throws instead of making a
    /// call that returns a value derived from uninitialized memory. Refusing is the conservative
    /// direction — a member that throws is a bug report, whereas a member that answers with stack
    /// garbage is a data-corruption incident that reaches production looking like it worked.</para>
    /// </summary>
    internal static bool HasAddressOnlyPlatformValueDirectDispatch(MethodEnvironment env)
        => AnyDirectAbiSlot(env, (spec, isInOut) => !isInOut && IsValueCarriedResilientPlatformValue(spec, env.TypeDatabase));

    /// <summary>
    /// Whether <paramref name="spec"/> is a platform value the SDK declares resilient
    /// (<see cref="SwiftLayoutResolver.IsResilientPlatformValue"/>) but the type database
    /// projects onto a by-value carrier (a frozen record: Date onto double, UUID onto Guid,
    /// URLError.Code onto nint). Swift passes and returns such a value through memory, so a direct
    /// Swift-convention call that hands it over in a register gives Swift the value where it reads an
    /// address, and reads a returned one from a register Swift never wrote.
    /// </summary>
    internal static bool IsValueCarriedResilientPlatformValue(TypeSpec? spec, ITypeDatabase typeDatabase)
        => spec is NamedTypeSpec named
           && SwiftLayoutResolver.IsResilientPlatformValue(named.Name)
           && typeDatabase.TryGetTypeRecord(named, out var record)
           && record.Kind == TypeRecordKind.Struct
           && MarshallingHelpers.IsTypeFrozen(record);

    internal const string AddressOnlyPlatformValueMessage =
        "This member passes or returns a platform value type the SDK declares resilient, which Swift "
        + "moves through memory, and no Swift wrapper could be generated to carry it; the direct P/Invoke "
        + "would hand Swift the value where it reads an address. It is declared for source and "
        + "conformance compatibility only and throws NotSupportedException when called";

    internal static bool HasTruncatedLargeOptionalDirectDispatch(MethodEnvironment env)
        => AnyDirectAbiSlot(env, (spec, isInOut) =>
               DirectOptionalAbi.HasNoSoundDirectCallPath(env.MethodDecl, spec, env.TypeDatabase, isInOut, env.ParentDecl));

    /// <summary>
    /// Applies <paramref name="slotHasNoSoundPath"/> to every slot a direct CallConvSwift call
    /// actually puts a value in — the return, then each parameter — and reports whether any of
    /// them answers yes.
    ///
    /// <para>The walk is shared rather than copied because which slots are in play is a fact about
    /// the calling convention, not about the question being asked of them. Two callers with their
    /// own copies of the closure-payload, indirect-result and generic-payload exclusions would
    /// drift, and the drift would be silent: a member excluded by one walk and not the other
    /// tombstones with the other's explanation.</para>
    /// </summary>
    private static bool AnyDirectAbiSlot(MethodEnvironment env, Func<TypeSpec, bool, bool> slotHasNoSoundPath)
    {
        // Any Swift-side carrier — an @_cdecl wrapper, a native thunk, a @_silgen_name free
        // function, the Optional-pointer out-buffer wrapper built for exactly this problem, or an
        // async member's completion-handler buffer — moves the value through memory rather than a
        // register slot, so width stops mattering. Asked of the shared oracle rather than restated
        // here: this floor and the emitter have to agree on what "the direct path" even means, and
        // a second copy of the list is the drift channel, not a convenience.
        if (DirectOptionalAbi.UsesSwiftSideCarrier(env.MethodDecl))
            return false;

        var signature = env.MethodDecl.CSSignature.ToList();
        if (signature.Count == 0)
            return false;

        // The classifier is asked about every Optional on this member, NOT only the ones the
        // large-Optional routing predicates flag. Gating on those predicates leaves a hole
        // exactly where they answer "not large": they early-out on IsOptionalWithReferenceInner,
        // which is a question about *bridging* — true for ObjC-bridgeable Swift value types like
        // Foundation.URL and Date. There is no bridging on this path, so those keep their native
        // layout (URL? measures 16 bytes, Date? 9, IndexPath? 17) and the emitted call reads a
        // single word and hands it to GetINativeObject as though it were an object pointer,
        // releasing a value that was never a reference. That is the same defect as the String?
        // truncation with an added bogus release, so the floor has to reach it too.
        //
        // Return slot. Skipped when the result is passed indirectly, since an sret buffer is as
        // wide as the value is.
        if (!IsClosurePayloadOptional(signature[0].SwiftTypeSpec)
            && !MarshallingHelpers.MethodRequiresIndirectResult(env)
            && slotHasNoSoundPath(signature[0].SwiftTypeSpec, false))
            return true;

        // Parameter slots. Same reasoning in the other direction: Swift reads a wider-than-a-word
        // Optional argument out of more than one register, and supplying only one slot leaves the
        // callee's own nil check reading whatever the rest happened to hold. Protocol existentials
        // are covered here too — an existential container is five words wide, nowhere near a slot.
        //
        // Measured on the iOS Simulator against this exact emission: with this arm disabled, a
        // String? argument SIGSEGVs the process on the first call, while a single-word [String]?
        // argument returns correct answers for both Some and None. So the width split is the right
        // one on the parameter side as well, and it is load-bearing rather than precautionary.
        var visibleGenericNames = BaseHandler.CollectVisibleGenericParamNames(env.MethodDecl);
        foreach (var arg in signature.Skip(1))
        {
            if (!IsClosurePayloadOptional(arg.SwiftTypeSpec)
                && !IsGenericPayloadOptional(arg.SwiftTypeSpec, visibleGenericNames)
                && slotHasNoSoundPath(arg.SwiftTypeSpec, arg.IsInOut))
                return true;
        }

        return false;
    }

    /// <summary>
    /// True when the floor's verdict for <paramref name="env"/> is owed to a payload the direct
    /// path can only render as a foreign object, rather than to a value too wide for its slot.
    ///
    /// <para>Both verdicts tombstone the member, so this changes nothing about what is emitted —
    /// only what the tombstone says. That matters because the message is the whole explanation a
    /// consumer gets: telling someone their <c>[URL]?</c> property is "wider than one machine
    /// word" sends them looking for a truncation that is not there, when the payload is exactly
    /// one word and the problem is that an <c>NSArray</c> crossed where Swift's own array storage
    /// belonged. Asks the same slots the floor asks, through the same walk, so the two answers
    /// cannot disagree about which slots are in play.</para>
    /// </summary>
    internal static bool HasForeignObjectRenderedDirectDispatch(MethodEnvironment env)
        => AnyDirectAbiSlot(env, (spec, _) => DirectOptionalAbi.RendersAsForeignObject(spec, env.TypeDatabase));

    /// <summary>
    /// True when the Optional's payload is a function value. These are outside this floor's
    /// jurisdiction, and deliberately so.
    ///
    /// <para>Width alone would not decide them correctly: a <c>@convention(c)</c> function value
    /// is a bare C function pointer and its Optional is one word (measured 8 bytes), while a
    /// Swift closure carries a context alongside the pointer and its Optional is two (measured
    /// 16). The distinction is not decidable from the type spec on its own — closures parsed
    /// from ABI JSON carry no convention attribute, which is why ClosureHandler.IsConventionC
    /// has a second overload that consults the method's mangled name. Refusing every
    /// Optional-closure here would therefore tombstone working <c>@convention(c)</c> members on
    /// the strength of a missing attribute.</para>
    ///
    /// <para>They also do not need this floor: Optional closures have their own marshalling
    /// path, which passes the function pointer and its context explicitly rather than reading a
    /// value out of a single return slot. This floor exists for the value shapes nothing else
    /// models.</para>
    /// </summary>
    private static bool IsClosurePayloadOptional(TypeSpec typeSpec)
        => IsOptionalType(typeSpec)
           && typeSpec is NamedTypeSpec named
           && named.GenericParameters.Count == 1
           && named.GenericParameters[0] is ClosureTypeSpec;

    /// <summary>
    /// True when the Optional's payload is one of the generic parameters visible at this member —
    /// the parent type's or the method's own. Like the closure case this is a question of
    /// jurisdiction rather than width, but for the opposite reason: the value is not carried in
    /// the argument slot at all.
    ///
    /// <para>The caller has no static size for a generic payload, so Swift takes such an argument
    /// indirectly and the emitter matches it — <c>WrapperEmitter</c>'s marshalling passes the
    /// buffer ADDRESS for an Optional whose inner projection is a generic parameter, rather than
    /// a value word. A pointer is a carrier for the whole value however wide the value turns out
    /// to be, so there is nothing here to truncate and the floor must not fire. Confirmed on the
    /// Simulator: a <c>Tag?</c> argument on a public generic parent answers correctly for both
    /// nil and non-nil, so refusing it destroys surface that works.</para>
    ///
    /// <para>Scoped to the parameter side deliberately. A generic RESULT is already excluded by
    /// the indirect-result check on the return arm, and unlike the parameter case it has not been
    /// measured here — so it keeps the conservative answer rather than inheriting this one.</para>
    ///
    /// <para>Shared with <c>WrapperEmitter</c>'s accessor marshalling, which hands Swift the address
    /// for exactly the Optionals this answers yes for, so the floor's exclusion and the address it
    /// relies on cannot name different sets.</para>
    /// </summary>
    internal static bool IsGenericPayloadOptional(TypeSpec typeSpec, HashSet<string> visibleGenericNames)
        => IsOptionalType(typeSpec)
           && typeSpec is NamedTypeSpec named
           && named.GenericParameters.Count == 1
           && named.GenericParameters[0] is NamedTypeSpec inner
           && (visibleGenericNames.Contains(inner.Name)
               || TypeSpecHelpers.IsGenericTypeParameter(inner.Name));

    /// <summary>
    /// True when the ABI floor will replace this member's body with a throw, for any of the three
    /// independent reasons it recognises — no nameable call route
    /// (<see cref="IsUncallableInternalDirectDispatch"/>), a value too wide for the slot
    /// (<see cref="HasTruncatedLargeOptionalDirectDispatch"/>), or a value the direct path can only
    /// render in a foreign object form the callee does not read
    /// (<see cref="HasForeignObjectRenderedDirectDispatch"/>).
    ///
    /// <para>Exists so that emission sites which must agree with the tombstone decision without
    /// caring which arm produced it — chiefly the failable-factory path, which decides separately
    /// whether to stamp the marker on the declaration — cannot fall out of step by consulting only
    /// one arm. A site checking a single arm silently emits an unmarked tombstone for members
    /// caught by the other: the body throws but nothing on the declaration says so, so the first
    /// notice a consumer gets is the exception. Every new floor arm belongs here as well as in
    /// <see cref="GetNonBlittableCallConvSwiftIssue"/>.</para>
    /// </summary>
    internal static bool IsAbiFloorTombstoned(MethodEnvironment env)
        => HasAddressOnlyPlatformValueDirectDispatch(env)
           || HasTruncatedLargeOptionalDirectDispatch(env)
           || HasForeignObjectRenderedDirectDispatch(env)
           || IsUncallableInternalDirectDispatch(env)
           || HasWitnessTableArityMismatch(env)
           || HasMisconventionedGenericParentStaticDirectDispatch(env)
           || HasResilientGenericResultDirectDispatch(env)
           || HasUnprojectableBoundGenericValueDirectResult(env);

    /// <summary>
    /// True when a member left on the direct P/Invoke returns a non-frozen struct or enum that is
    /// a bound generic (<c>Request&lt;T&gt;</c>, <c>Request&lt;U&gt;</c>, <c>Outer&lt;T&gt;.Cursor</c>).
    ///
    /// <para>A non-frozen value type is address-only across a library-evolution boundary, so
    /// Swift returns it through the indirect-result register whatever its size, and for every
    /// member kind: instance, static or free function. The direct P/Invoke passes a result buffer
    /// for every result the layout resolver places as address-only
    /// (<see cref="MarshallingHelpers.MethodRequiresIndirectResult"/>), so this fires only for one
    /// it cannot place: declared by value with no result buffer, the callee would write through an
    /// unset register and the managed side adopt its own stack slot as the value. The
    /// static-dispatch wrapper, the method-level generic wrapper and the ordinary wrappers all
    /// return such a value through a buffer they allocate, so nothing here fires once any
    /// Swift-side carrier took the member. What remains is a member none of them could take (a
    /// generic parameter of the member's own on a generic parent, for example) and it has no
    /// sound call route.</para>
    ///
    /// <para>A frozen result has a layout the client can see and is not covered here, and neither
    /// is a class, which comes back as one retained reference.</para>
    /// </summary>
    internal static bool HasResilientGenericResultDirectDispatch(MethodEnvironment env)
    {
        var methodDecl = env.MethodDecl;
        if (methodDecl.IsConstructor)
            return false;
        if (DirectOptionalAbi.UsesSwiftSideCarrier(methodDecl))
            return false;
        if (HasMisconventionedGenericParentStaticDirectDispatch(env))
            return false;
        return ReturnsResilientGenericValueByValue(env, requireParentGenericReference: null);
    }

    private static readonly TypeProjectionFactory s_resultProjectionFactory = new();

    /// <summary>
    /// True when a member returns a bound-generic value type (a struct or enum such as
    /// <c>Box&lt;(T) -&gt; ()&gt;</c>) by value on a path with no result buffer, and the projection
    /// factory cannot represent that type.
    ///
    /// <para>With no projection, the only spelling left for the result is a single register-sized
    /// return local. Reading the value out of that local's address takes one word of whatever came
    /// back as the whole value, which is wrong for any layout wider than a word or shaped by its
    /// generic arguments, and no marshal on this path can tell which case it has. A class comes back
    /// as one retained reference and is excluded, and so is anything that already goes through an
    /// indirect result. Optional results are left to the Optional arms that handle them first.</para>
    ///
    /// <para>Both sides compile, which is why this is an emission floor. The resilient case is
    /// <see cref="HasResilientGenericResultDirectDispatch"/>'s and is excluded here, so each member
    /// has exactly one reason.</para>
    /// </summary>
    internal static bool HasUnprojectableBoundGenericValueDirectResult(MethodEnvironment env)
    {
        var methodDecl = env.MethodDecl;
        if (methodDecl.IsConstructor || methodDecl.IsAsync)
            return false;
        if (methodDecl.CSSignature.Count == 0)
            return false;
        if (MarshallingHelpers.MethodRequiresIndirectResult(env))
            return false;
        if (HasMisconventionedGenericParentStaticDirectDispatch(env)
            || HasResilientGenericResultDirectDispatch(env))
            return false;

        var returnArg = methodDecl.CSSignature[0];
        if (IsOptionalType(returnArg.SwiftTypeSpec)
            || env.BoundGenericsHandler.IsLargeOptionalReturn(methodDecl))
            return false;
        if (!env.BoundGenericsHandler.RequiresBoundGenericMarshalling(returnArg))
            return false;
        if (MarshallingHelpers.IsBoundGenericClassReturn(returnArg.SwiftTypeSpec, env.TypeDatabase))
            return false;

        var parent = env.ParentDecl as TypeDecl;
        var genericContext = parent is not null
            ? GenericContext.FromMethodInType(methodDecl, parent)
            : GenericContext.FromMethod(methodDecl);
        try
        {
            return s_resultProjectionFactory.Project(
                returnArg.SwiftTypeSpec,
                env.NewProjectionContext(isParameter: false, genericContext: genericContext, parentTypeDecl: parent)) is null;
        }
        catch (SuppressedProxyReferenceException)
        {
            // The emitter stubs a member that references a suppressed proxy before it reaches
            // any return arm, so this floor has nothing to decide for it.
            return false;
        }
    }

    /// <summary>
    /// The sentence for <see cref="HasUnprojectableBoundGenericValueDirectResult"/>, shared by the
    /// declaration marker and the tombstone body.
    /// </summary>
    internal const string UnprojectableBoundGenericValueResultMessage =
        "This member returns a bound-generic value type the binding has no projection for, and the "
        + "call path available to it would read that value out of one register-sized slot, which "
        + "is not where the value lives for a layout wider than a word or shaped by its generic "
        + "arguments. It is declared for source and conformance compatibility only and throws "
        + "NotSupportedException when called";

    /// <summary>
    /// The sentence for <see cref="HasResilientGenericResultDirectDispatch"/>, shared by the
    /// declaration marker and the tombstone body.
    /// </summary>
    internal const string ResilientGenericResultMessage =
        "This member returns a generic value type whose layout is not visible outside its Swift "
        + "module, which Swift hands back through a result buffer the direct P/Invoke does not pass, "
        + "and no Swift wrapper could be generated to call it from Swift instead. It is declared for "
        + "source and conformance compatibility only and throws NotSupportedException when called";

    /// <summary>
    /// True when a static member of a generic type is left on the direct P/Invoke with a call
    /// shape Swift does not use for it.
    ///
    /// <para>The direct path spells a static on a generic parent like an instance member without
    /// a receiver: the parent's generic metadata go in as ordinary trailing arguments and the
    /// result comes back by value. Two cases make that provably wrong:</para>
    /// <list type="bullet">
    /// <item><b>A class parent.</b> A static or <c>class</c> member on a class takes its thick
    /// metatype as <c>self</c>, in the dedicated self register, and no metadata arguments. The
    /// direct call passes the metadata in argument registers and leaves the self register
    /// unwritten, so the callee dispatches through whatever it happened to hold.</item>
    /// <item><b>A struct or enum parent returning a resilient value built from its generic
    /// parameters</b> (<c>static func make(_:) -> Box&lt;T&gt;</c> on a non-frozen type). Swift
    /// returns a value it cannot see the layout of through the indirect-result register. The
    /// direct call declares a by-value return and passes no result buffer, so the callee writes
    /// through an unset register and the caller reads a word that was never a value.</item>
    /// </list>
    /// <para>The static-dispatch wrapper exists for exactly these members and calls them from
    /// Swift source, so nothing here fires when any Swift-side carrier took the member. What
    /// remains is a member the wrapper turned down — a constrained extension it cannot reach, a
    /// parent whose metadata it cannot rebuild — and its only other route is one of the shapes
    /// above. Everything the direct path does spell correctly stays callable: a struct or enum
    /// static with scalar or bare-generic results takes no self and the trailing metadata the
    /// direct call passes.</para>
    ///
    /// <para>Both failures compile on each side, which is why this is an emission floor rather
    /// than a wrapper-compile check.</para>
    /// </summary>
    internal static bool HasMisconventionedGenericParentStaticDirectDispatch(MethodEnvironment env)
    {
        var methodDecl = env.MethodDecl;
        if (methodDecl.MethodType != MethodType.Static || methodDecl.IsConstructor)
            return false;
        if (methodDecl.ParentDecl is not TypeDecl { IsGeneric: true } parent)
            return false;
        if (DirectOptionalAbi.UsesSwiftSideCarrier(methodDecl))
            return false;

        if (parent is ClassDecl)
            return true;

        return ReturnsResilientGenericValueByValue(env, requireParentGenericReference: parent);
    }

    /// <summary>
    /// The sentence for <see cref="HasMisconventionedGenericParentStaticDirectDispatch"/>, shared by
    /// the declaration marker and the tombstone body so the two cannot describe different causes.
    /// </summary>
    internal static string GenericParentStaticMisconventionMessage(MethodDecl methodDecl)
        => (methodDecl.ParentDecl is ClassDecl
               ? "This static member of a generic class takes its class's metatype as self, which "
                 + "the direct P/Invoke has no slot for, and no Swift wrapper could be generated to "
                 + "call it from Swift instead."
               : "This static member of a generic type returns a value whose layout depends on the "
                 + "type's generic parameters, which Swift hands back through a result buffer the "
                 + "direct P/Invoke does not pass, and no Swift wrapper could be generated to call "
                 + "it from Swift instead.")
           + " It is declared for source and conformance compatibility only and throws "
           + "NotSupportedException when called";

    /// <summary>
    /// True when <paramref name="env"/>'s result is a non-frozen bound-generic struct or enum and
    /// the direct P/Invoke declares it as a by-value return. A non-frozen value type is
    /// address-only across a library-evolution boundary, so Swift always returns it through the
    /// indirect-result register. With <paramref name="requireParentGenericReference"/> set, only a
    /// result bound over one of that parent's generic parameters counts.
    /// </summary>
    private static bool ReturnsResilientGenericValueByValue(MethodEnvironment env, TypeDecl? requireParentGenericReference)
    {
        var signature = env.MethodDecl.CSSignature;
        if (signature.Count == 0)
            return false;
        if (signature[0].SwiftTypeSpec is not NamedTypeSpec { GenericParameters.Count: > 0 } returned)
            return false;
        if (MarshallingHelpers.MethodRequiresIndirectResult(env))
            return false;

        if (requireParentGenericReference is { } parent)
        {
            var parentGenericNames = parent.GenericParameters.Select(p => p.TypeName).ToHashSet();
            if (!TypeSpecReferencesGenericParam(returned, parentGenericNames))
                return false;
        }

        // A nested result (`Outer<T>.Node`) carries its own name in the InnerType chain; the
        // outer's record would describe the wrong type, so resolve the innermost segment.
        var returnedName = returned.Name;
        for (var inner = returned.InnerType; inner is not null; inner = inner.InnerType)
            returnedName += "." + inner.Name;
        if (!env.TypeDatabase.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName(returnedName), out var record))
            return false;
        return record.Kind is TypeRecordKind.Struct or TypeRecordKind.Enum
            && !record.Flags.HasFlag(TypeRecordFlags.Frozen);
    }

    /// <summary>
    /// True when the member's P/Invoke reaches a Swift-ABI generic entry point with a different
    /// number of protocol witness tables for the member's own generic parameters than that entry
    /// point takes.
    ///
    /// <para>A generic Swift function takes, after its declared parameters, one metadata pointer per
    /// generic parameter and one witness table per protocol requirement on a generic parameter.
    /// The P/Invoke declares a witness-table slot only for a conformance the type database can
    /// project (<see cref="MethodValidationGates.IsProtocolAvailableForConstraint"/>). A
    /// protocol it does not know — <c>Swift.Sequence</c>, <c>Swift.Collection</c> — or one it
    /// knows but does not project, such as <c>Swift.Error</c>, gets no slot, so the callee reads
    /// that witness table from a register nobody wrote and faults on its first witness call. The
    /// direct symbol, a native thunk that forwards the same arguments, and a
    /// <c>@_silgen_name</c> wrapper declaring the member's generic signature all have this
    /// convention, and no compiler sees both sides of it.</para>
    ///
    /// <para>What the entry point takes is read from the mangled symbol
    /// (<see cref="GenericWitnessRequirements.ReadOwn"/>), not the parsed signature, which spells a
    /// superclass bound and a protocol conformance alike. Arity is compared rather than names
    /// because an opaque <c>some P</c> parameter carries a synthetic name on the parsed side;
    /// arity catches a surplus slot (a projected protocol Swift passes no table for) as well as a
    /// missing one. A <c>@_cdecl</c> wrapper is out of scope: it cannot be generic, so it
    /// declares exactly the slots it reads and must satisfy the requirements in its own body,
    /// which the Swift compiler checks.</para>
    /// </summary>
    internal static bool HasWitnessTableArityMismatch(MethodEnvironment env)
    {
        var methodDecl = env.MethodDecl;
        if (methodDecl.UsesCdeclWrapper || !HasMethodOwnGenericParameters(methodDecl))
            return false;
        if (MethodLevelGenericOpening.AppliesTo(env))
            return false;

        var parentParamNames = methodDecl.ParentDecl is TypeDecl { IsGeneric: true } parent
            ? new HashSet<string>(parent.GenericParameters.Select(p => p.TypeName), StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var ownConformances = methodDecl.GenericParameters
            .Where(p => !parentParamNames.Contains(p.TypeName))
            .SelectMany(p => p.GenericConformances)
            .Where(c => c.Kind == ConformanceKind.Protocol)
            .ToList();
        int passed = ownConformances.Count(c =>
            MethodValidationGates.IsProtocolAvailableForConstraint(c.ConformanceTarget, env.TypeDatabase));

        var required = GenericWitnessRequirements.ReadOwn(methodDecl.MangledName);
        if (required is not null)
            return required.Count != passed;

        // The symbol did not demangle, so what the entry point takes is unknown. Refuse only on
        // positive evidence from the parsed signature that a conformance lost its slot: a target
        // that is neither projected, nor a known class (a superclass bound takes no table), nor a
        // marker protocol (which has no table).
        return ownConformances.Any(c =>
            !MethodValidationGates.IsProtocolAvailableForConstraint(c.ConformanceTarget, env.TypeDatabase)
            && !(env.TypeDatabase.TryGetTypeRecord(c.ConformanceTarget, out var record)
                 && (record.Kind == TypeRecordKind.Class || TypeDatabaseExtensions.IsStdlibMarkerProtocol(record)))
            && !TypeDatabaseExtensions.IsStdlibMarkerProtocol(c.ConformanceTarget.ModuleQualifiedName));
    }


    /// <summary>
    /// Diagnostic id for a member left on the direct-CallConvSwift path with a predicted
    /// non-blittable signature. Advisory: the member is still callable, and for the shapes the
    /// emitter passes indirectly the call works.
    /// </summary>
    internal const string DirectCallConvSwiftDiagnosticId = "SB0001";

    /// <summary>
    /// Diagnostic id for a member with no sound call route at all
    /// (<see cref="IsUncallableInternalDirectDispatch"/>), whose body is therefore a throw.
    ///
    /// <para>Deliberately NOT <see cref="DirectCallConvSwiftDiagnosticId"/>: that id is suppressed
    /// wholesale by consumers running in the NativeAOT-oriented interop mode, on the reasoning that
    /// a direct CallConvSwift call is safe there. That reasoning does not reach this member — it
    /// throws on every runtime — so sharing the id would silently hide the one notice a consumer
    /// gets before calling something that cannot work.</para>
    /// </summary>
    internal const string UncallableAbiDiagnosticId = "SB0009";

    /// <summary>
    /// The diagnostic id and sentence for <paramref name="env"/>'s unmitigated direct-CallConvSwift
    /// condition, or <c>null</c> when the member carries none. Two different things are marked here
    /// and they must neither claim the same thing nor share an id: an <b>uncallable</b> member (see
    /// <see cref="IsUncallableInternalDirectDispatch"/>) says plainly that it throws, because its
    /// body is a throw, while the rest are a caution — the direct call may still be exercised and,
    /// for the indirectly-passed shapes, works. Single source so every site that renders the marker
    /// (the method signature emitter and the derived async-overload attribute) stays consistent with
    /// the body the emitter actually produced.
    /// </summary>
    internal static (string DiagnosticId, string Message)? GetNonBlittableCallConvSwiftIssue(MethodEnvironment env)
    {
        // Checked before the blittability condition because it is not a subset of it: the
        // truncating fallback's IntPtr slot IS blittable, so this member can be perfectly
        // well-formed by that measure and still be unable to carry its own value.
        //
        // Accessors are excluded HERE and only here. The floor itself still covers them — a
        // property getter truncates exactly like the equivalent method, and its body is replaced
        // by a throw on the separate ApplyAbiFloorTombstone path, so nothing unsound is emitted.
        // What must not happen is stamping the marker on the PRIVATE synthesized accessor: the
        // public property's `get => Name_Get()` then calls an error-severity-obsolete member and
        // the generated binding stops compiling. That is the same "property deferral" the
        // sibling risk markers below observe, which they get for free because
        // HasUnmitigatedNonBlittableCallConvSwift opens with its own !IsAccessor test — a shield
        // this arm sits in front of and therefore has to repeat.
        // Asked BEFORE the width arm, in the same order the tombstone body picks its message, and
        // for the same reason: the width predicate is a SUPERSET of this one — HasNoSoundDirectCall
        // Path is (too wide ∧ no carrier) ∨ renders-as-foreign-object — so asking it first captures
        // these members and stamps them with a sentence about reading past the first word. Their
        // slot is exactly the right width; nothing is truncated. That marker would send a consumer
        // hunting for a truncation that does not exist.
        if (!env.MethodDecl.IsAccessor && HasAddressOnlyPlatformValueDirectDispatch(env))
            return (UncallableAbiDiagnosticId, AddressOnlyPlatformValueMessage);

        if (!env.MethodDecl.IsAccessor && HasForeignObjectRenderedDirectDispatch(env))
        {
            return (UncallableAbiDiagnosticId,
                "This member carries a container whose elements bridge to Objective-C, and the "
                + "direct P/Invoke can only render that as a Foundation collection object. Its slot "
                + "is the right width — what would cross it is the wrong value, because there is no "
                + "Swift wrapper here to unwrap the collection back into the native container the "
                + "callee reads. It is declared for source and conformance compatibility only and "
                + "throws NotSupportedException when called");
        }

        if (!env.MethodDecl.IsAccessor && HasTruncatedLargeOptionalDirectDispatch(env))
        {
            return (UncallableAbiDiagnosticId,
                "This member carries an Optional whose Swift representation is wider than the "
                + "single machine word the direct P/Invoke signature has for it, and no Swift "
                + "wrapper is available to pass it through memory instead. Calling it would read "
                + "the bytes past the first word from uninitialized memory, which for an Optional "
                + "with no separate tag byte also decides whether the value reads as nil. It is "
                + "declared for source and conformance compatibility only and throws "
                + "NotSupportedException when called");
        }

        if (!env.MethodDecl.IsAccessor && HasWitnessTableArityMismatch(env))
        {
            return (UncallableAbiDiagnosticId,
                "This generic member's Swift entry point takes a protocol witness table for a "
                + "constraint on one of its generic parameters that the binding cannot supply (the "
                + "protocol is not projected to C#), so the call would hand Swift a witness table "
                + "it never received. It is declared for source and conformance compatibility only "
                + "and throws NotSupportedException when called");
        }

        if (!env.MethodDecl.IsAccessor && HasMisconventionedGenericParentStaticDirectDispatch(env))
        {
            return (UncallableAbiDiagnosticId, GenericParentStaticMisconventionMessage(env.MethodDecl));
        }

        if (!env.MethodDecl.IsAccessor && HasResilientGenericResultDirectDispatch(env))
        {
            return (UncallableAbiDiagnosticId, ResilientGenericResultMessage);
        }

        if (!env.MethodDecl.IsAccessor && HasUnprojectableBoundGenericValueDirectResult(env))
        {
            return (UncallableAbiDiagnosticId, UnprojectableBoundGenericValueResultMessage);
        }

        if (!HasUnmitigatedNonBlittableCallConvSwift(env))
            return null;

        if (IsUncallableInternalDirectDispatch(env))
        {
            return (UncallableAbiDiagnosticId,
                "This member, or the Swift type declaring it, is internal to its Swift module, so no "
                + "@_cdecl wrapper or native thunk can be generated for it, and the direct P/Invoke "
                + "signature it falls back to is not blittable, which the Swift calling convention "
                + "cannot carry. It is declared for source and conformance compatibility only and "
                + "throws NotSupportedException when called");
        }

        // Name the guard that turned the wrapper down. Without it the marker states an outcome with
        // no cause: a consumer reading "no wrapper available" on a method they need has nothing to
        // act on and no way to tell whether a different call shape would have worked. The cause is
        // appended only here, on the advisory id — the two SB0009 sentences above describe a member
        // that cannot be called at all and already say why, and the SB0002 conditions (missing
        // exported symbol, unusable return type) are composed at the emission sites and are
        // independent of wrapper eligibility, so a token there would be true but unrelated.
        var wrapperCause = GetWrapperRejectionReason(env);
        var causeClause = string.IsNullOrWhiteSpace(wrapperCause)
            ? string.Empty
            : $" ({WrapperRejectionReasons.Describe(wrapperCause)})";

        return (DirectCallConvSwiftDiagnosticId,
            "No @_cdecl wrapper or native thunk available" + causeClause + ". "
            + "P/Invoke calling convention may not match Swift ABI");
    }

    /// <summary>
    /// Checks whether a method's P/Invoke signature would contain non-blittable types
    /// (SafeHandle from non-frozen structs/classes, tuples, generic containers) when using
    /// CallConvSwift directly with no @_cdecl wrapper or native thunk. Drives SB0001.
    ///
    /// Uses the narrower <see cref="IsParamPInvokeNonBlittable"/> /
    /// <see cref="IsReturnTypePInvokeNonBlittable"/> classifiers which mirror the actual
    /// ITypeProjection.PInvokeType decisions, rather than the broader
    /// <see cref="IsParamTypeCdeclRequired"/> classifier that drives @_cdecl wrapper emission.
    /// This keeps SB0001 from over-broadcasting on shapes whose direct-CallConvSwift P/Invoke
    /// is genuinely safe (e.g., <c>Swift.String</c> via blittable <c>SwiftString.Buffer</c>,
    /// complex enums via <c>IntPtr</c>).
    /// </summary>
    internal static bool HasNonBlittablePInvokeTypes(MethodEnvironment env)
    {
        // Async methods always go through a Swift-side @_silgen_name (or @_cdecl) wrapper that
        // converts non-blittable params to UnsafeRawPointer and boxes non-frozen self. The C#
        // P/Invoke signature is uniformly blittable: callback/errorCallback/taskId + IntPtrs +
        // function pointers. CallConvSwift on that shape is ABI-stable on both Mono and NativeAOT.
        if (env.MethodDecl.IsAsync)
            return false;

        // Non-frozen struct instance members: self is IntPtr (non-blittable with CallConvSwift)
        if (IsNonFrozenStructInstanceMember(env))
            return true;

        // Check return type for non-blittable types (narrower than IsReturnTypeCdeclRequired)
        var returnSpec = env.MethodDecl.CSSignature.First().SwiftTypeSpec;
        if (!returnSpec.IsEmptyTuple && IsReturnTypePInvokeNonBlittable(returnSpec, env.TypeDatabase))
            return true;

        // Check parameters for non-blittable types (narrower than IsParamTypeCdeclRequired).
        // Skip closures — they use function pointers / IntPtr in P/Invoke, which are blittable.
        foreach (var arg in env.MethodDecl.CSSignature.Skip(1))
        {
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                continue;
            if (arg.SwiftTypeSpec.IsEmptyTuple)
                continue;
            if (env.ClosureHandler.IsClosure(arg))
                continue;
            if (IsParamPInvokeNonBlittable(arg.SwiftTypeSpec, env, arg.IsInOut))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Property-specific overload: checks whether a property accessor P/Invoke would
    /// contain non-blittable types when using CallConvSwift directly. Uses the narrower
    /// SB0001 classifiers.
    /// </summary>
    internal static bool HasNonBlittablePInvokeTypes(MethodEnvironment env, PropertyDecl propertyDecl)
    {
        // Non-frozen struct instance properties: same non-blittable self issue
        if (!propertyDecl.IsStatic && IsNonFrozenStructInstanceMember(env))
            return true;

        var typeSpec = propertyDecl.SwiftTypeSpec;

        // Check as return type (getter)
        if (IsReturnTypePInvokeNonBlittable(typeSpec, env.TypeDatabase))
            return true;

        // Check as parameter type (setter)
        if (propertyDecl.Accessors.OfType<SetAccessorDecl>().Any())
        {
            if (IsParamPInvokeNonBlittable(typeSpec, env))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Determines whether the member is an instance member on a non-frozen struct parent.
    /// Non-frozen structs are projected as ClassWithOpaquePayload in C# (SafeHandle/IntPtr self),
    /// but the Swift ABI expects SwiftSelf&lt;T&gt; (struct by value in registers). The mismatch
    /// means CallConvSwift with IntPtr self crashes on Mono. @_cdecl wrappers bridge this gap
    /// by accepting UnsafeRawPointer self_ and using .load(as:) or .assumingMemoryBound(to:).pointee.
    /// Constructors are exempt — they use SwiftIndirectResult, not SwiftSelf.
    /// </summary>
    internal static bool IsNonFrozenStructInstanceMember(MethodEnvironment env)
    {
        // Only instance members (not static, not constructors)
        if (env.MethodDecl.MethodType == MethodType.Static || env.MethodDecl.IsConstructor)
            return false;

        if (env.ParentDecl is not TypeDecl parentType)
            return false;

        var parentNamedSpec = new NamedTypeSpec(parentType.SwiftTypeName.ModuleQualifiedName);
        if (!env.TypeDatabase.TryGetTypeRecord(parentNamedSpec, out var parentRecord))
            return false;

        // Non-frozen structs: projected as ClassWithOpaquePayload, IntPtr self ≠ SwiftSelf<T>
        return parentRecord.Kind == TypeRecordKind.Struct && !MarshallingHelpers.IsTypeFrozen(parentRecord);
    }

    /// <summary>
    /// Returns true if a generic type's generic parameters are inherited from an outer generic
    /// parent rather than declared on the type itself. For example, AuthenticationInterceptor&lt;A&gt;.RefreshWindow
    /// inherits A from its parent. A truly generic nested type like Outer.Inner&lt;T&gt; declares
    /// its own T independent of Outer.
    ///
    /// This is a shape test, not a compile prediction: an unconditional conformance extension on
    /// such a type (<c>extension Outer.Inner: P {}</c>) compiles, and the generic-parent property
    /// wrapper opens the nested type's own metadata through one. Callers use it where a dispatch
    /// path would spell a generic argument list on the nested type's name, which is the wrong
    /// path segment when the parameters belong to the parent.
    /// </summary>
    internal static bool IsInheritedGenericContext(TypeDecl typeDecl)
    {
        if (typeDecl.ParentDecl is not TypeDecl outerType)
            return false; // Top-level type → own generic params

        if (!outerType.IsGeneric)
            return false; // Non-generic parent → own generic params

        // If the outer parent is generic and the nested type's generic params are a subset
        // of (or equal to) the parent's, the context is inherited. A nested type with its own
        // generic params would have params not present in the parent.
        var outerParamNames = outerType.GenericParameters
            .Select(p => p.TypeName)
            .ToHashSet();

        return typeDecl.GenericParameters
            .All(p => outerParamNames.Contains(p.TypeName));
    }

    /// <summary>
    /// Returns true if a TypeRecord has float or bool field flags, which are incompatible
    /// with .NET's CallConvSwift register assignment:
    /// - Float fields → GPR/FPR mismatch on NativeAOT
    /// - Bool fields → non-blittable in .NET CallConvSwift
    /// </summary>
    internal static bool HasIncompatibleFields(TypeRecord typeRecord)
    {
        if (typeRecord.Flags.HasFlag(TypeRecordFlags.HasFloatFields))
            return true;
        if (typeRecord.Flags.HasFlag(TypeRecordFlags.HasBoolFields))
            return true;
        return false;
    }

    /// <summary>
    /// Determines whether the self/parent type requires @_cdecl for ABI safety.
    /// For instance methods/properties on frozen structs, SwiftSelf&lt;T&gt; passes the struct
    /// by value in registers. If the struct has float fields, the GPR/FPR register
    /// assignment differs between Swift and Mono/NativeAOT CallConvSwift stubs.
    /// </summary>
    internal static bool IsSelfTypeCdeclRequired(MethodEnvironment env)
    {
        // Only applies to instance members on frozen structs (SwiftSelf<T> by-value self)
        // Class/protocol instance methods use IntPtr self (always safe)
        if (env.ParentDecl is not TypeDecl parentType)
            return false;

        var parentNamedSpec = new NamedTypeSpec(parentType.SwiftTypeName.ModuleQualifiedName);
        if (!env.TypeDatabase.TryGetTypeRecord(parentNamedSpec, out var parentRecord))
            return false;

        // Only frozen structs pass self by value via SwiftSelf<T>
        if (parentRecord.Kind != TypeRecordKind.Struct || !MarshallingHelpers.IsTypeFrozen(parentRecord))
            return false;

        // System frozen structs (CGRect, etc.) have special runtime handling — safe
        if (CdeclParamMapper.IsSystemFrozenStruct(parentNamedSpec))
            return false;

        // Custom frozen struct with float/bool fields → incompatible with .NET CallConvSwift
        if (HasIncompatibleFields(parentRecord))
            return true;

        // Custom frozen struct > MaxSelfSize bytes passed by value via SwiftSelf<T> → multi-register
        // Mono JIT can't generate correct CallConvSwift stubs for multi-register self params.
        // The MaxParamSize param threshold doesn't apply here — SwiftSelf<T> register layout is
        // different from regular parameter passing.
        if (parentRecord.InlineSize.HasValue && parentRecord.InlineSize.Value > AbiSizeLimits.MaxSelfSize)
            return true;

        // When InlineSize is unavailable (metadata couldn't be resolved, e.g. simulator dylib on macOS),
        // use the parent struct's stored property count as a heuristic. Multiple stored properties
        // means multiple fields → likely > 8 bytes → require @_cdecl for safety.
        if (!parentRecord.InlineSize.HasValue && parentType is StructDecl structDecl)
        {
            var storedPropertyCount = structDecl.Properties.Count(p => p.HasStorage && !p.IsStatic);
            if (storedPropertyCount > 1)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Determines whether a parameter type requires @_cdecl for ABI safety.
    /// Checks: non-blittable (SafeHandle from classes, non-frozen structs, complex enums),
    /// ValueTuple, custom float struct, large integer struct.
    /// </summary>
    internal static bool IsParamTypeCdeclRequired(TypeSpec typeSpec, MethodEnvironment env)
    {
        // Primitives are always safe
        if (CdeclParamMapper.IsCdeclPrimitive(typeSpec))
            return false;

        // ValueTuple → StructLayout.Auto → @_cdecl required
        if (typeSpec is TupleTypeSpec tts && !tts.IsEmptyTuple)
            return true;

        // Generic containers (Array, Dict, Set, Optional) → non-blittable in CallConvSwift
        if (CdeclParamMapper.IsGenericContainerType(typeSpec))
            return true;

        // Look up TypeRecord for further classification
        if (!env.TypeDatabase.TryGetTypeRecord(typeSpec, out var typeRecord))
            return false; // Unknown type, let existing gates handle

        // Non-frozen struct → SafeHandle → non-blittable → @_cdecl required
        if (typeRecord.Kind == TypeRecordKind.Struct && !MarshallingHelpers.IsTypeFrozen(typeRecord))
            return true;

        // Complex enum → SafeHandle → non-blittable → @_cdecl required
        if (typeRecord.Kind == TypeRecordKind.Enum && !typeRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum))
            return true;

        // Frozen struct classification
        if (typeRecord.Kind == TypeRecordKind.Struct && MarshallingHelpers.IsTypeFrozen(typeRecord))
        {
            // System types from C-bridging modules (CoreGraphics, CoreFoundation, Darwin, simd)
            // are pure C structs with well-defined register layouts — safe at any size.
            // Evidence matrix: CGRect (32B) passes on both Mono and NativeAOT.
            // Only Swift-module system types (String = 16 bytes) need the > 8 byte restriction
            // because Mono JIT can't generate correct CallConvSwift stubs for them.
            if (typeSpec is NamedTypeSpec named && CdeclParamMapper.IsSystemFrozenStruct(named))
            {
                if (IsCBridgingModuleType(named))
                    return false;  // Pure C struct — safe at any size
                return typeRecord.InlineSize.HasValue && typeRecord.InlineSize.Value > 8;
            }

            // Custom struct with float/bool fields → incompatible with .NET CallConvSwift
            if (HasIncompatibleFields(typeRecord))
                return true;

            // Custom integer struct > MaxParamSize bytes → NativeAOT SIGSEGV
            if (typeRecord.InlineSize.HasValue && typeRecord.InlineSize.Value > AbiSizeLimits.MaxParamSize)
                return true;

            // Custom integer struct ≤ 16 bytes → safe
            return false;
        }

        // Swift class parameters → NonFrozenSafeHandle in PInvokeEmitter → non-blittable → @_cdecl required.
        // PInvokeEmitter treats classes as non-frozen types (they're not frozen), so class params get
        // SafeHandle in the P/Invoke signature. SafeHandle is non-blittable with CallConvSwift — both
        // Mono and NativeAOT throw InvalidProgramException. Route through @_cdecl wrapper where
        // CallConvCdecl handles SafeHandle marshalling correctly.
        // ObjC bridged/rooted classes are excluded — PInvokeEmitter handles them separately with
        // ObjCBridged type (IntPtr via .Handle), which is blittable.
        if (typeRecord.Kind == TypeRecordKind.Class &&
            !MarshallingHelpers.IsObjCBridged(typeRecord) &&
            !MarshallingHelpers.IsObjCRooted(typeRecord))
            return true;

        // ObjC bridged/rooted classes, simple enums → IntPtr → safe
        return false;
    }

    /// <summary>
    /// Determines whether a return type requires @_cdecl for ABI safety.
    /// Only custom frozen structs with float fields returned by value need @_cdecl;
    /// other return types use SwiftIndirectResult or IntPtr which are safe.
    /// </summary>
    internal static bool IsReturnTypeCdeclRequired(TypeSpec typeSpec, ITypeDatabase typeDatabase)
    {
        // Primitives are always safe
        if (CdeclParamMapper.IsCdeclPrimitive(typeSpec))
            return false;

        // ValueTuple → StructLayout.Auto → @_cdecl required
        if (typeSpec is TupleTypeSpec tts && !tts.IsEmptyTuple)
            return true;

        // Closures → 16-byte SwiftClosureData struct returned via CallConvSwift crashes Mono JIT
        // (`!ji->async` assertion on multi-register struct return) and NativeAOT (SIGSEGV).
        // Route through @_cdecl with indirect result (resultPtr buffer).
        if (typeSpec is ClosureTypeSpec)
            return true;

        // Generic containers → in CallConvSwift, returns use SwiftIndirectResult → safe
        // (Array, Dict, Set, Optional all go through indirect result)
        // But they use SafeHandle in the CallConvSwift param path, which is different from return.
        // For returns, non-frozen types go through IntPtr/IndirectResult → safe.

        // Look up TypeRecord for further classification
        if (!typeDatabase.TryGetTypeRecord(typeSpec, out var typeRecord))
            return false;

        // Non-frozen struct returns → IndirectResult/IntPtr in CallConvSwift → safe
        // Class returns → IntPtr → safe

        // Non-simple enum returns (enums with associated values / payloads) use
        // SwiftIndirectResult marshalling which crashes Mono JIT. Route through @_cdecl
        // wrapper. This matches the !SimpleEnum classification used elsewhere in the
        // generator (MethodMarshalPlanBuilder, TypeProjectionFactory).
        if (typeRecord.Kind == TypeRecordKind.Enum &&
            !typeRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum))
            return true;

        // Frozen struct with float fields returned BY VALUE → Mono SIGSEGV
        // Only applies to pure frozen structs (no RequiresMemoryManagement) since
        // those with memory management use IndirectResult.
        if (typeRecord.Kind == TypeRecordKind.Struct &&
            MarshallingHelpers.IsTypeFrozen(typeRecord) &&
            !MarshallingHelpers.RequiresMemoryManagement(typeRecord))
        {
            // System types from C-bridging modules (CoreGraphics, etc.) — safe at any size.
            // Only Swift-module system types (String = 16 bytes) need the > 8 byte restriction.
            if (typeSpec is NamedTypeSpec named && CdeclParamMapper.IsSystemFrozenStruct(named))
            {
                if (IsCBridgingModuleType(named))
                    return false;  // Pure C struct — safe at any size
                return typeRecord.InlineSize.HasValue && typeRecord.InlineSize.Value > 8;
            }

            // Custom struct with float/bool fields → incompatible with .NET CallConvSwift
            if (HasIncompatibleFields(typeRecord))
                return true;
        }

        // System frozen struct > 8 bytes with memory management (e.g., String = 16 bytes)
        // returned by value as Buffer struct — Mono JIT can't handle multi-register CallConvSwift.
        // C-bridging module types don't have memory management (pure C structs), so this
        // only applies to Swift-module types like String.
        if (typeRecord.Kind == TypeRecordKind.Struct &&
            MarshallingHelpers.IsTypeFrozen(typeRecord) &&
            typeSpec is NamedTypeSpec namedRet && CdeclParamMapper.IsSystemFrozenStruct(namedRet) &&
            !IsCBridgingModuleType(namedRet) &&
            typeRecord.InlineSize.HasValue && typeRecord.InlineSize.Value > 8)
            return true;

        return false;
    }

    /// <summary>
    /// SB0001-specific narrower classifier: returns true only when a parameter would emit a
    /// non-blittable P/Invoke type for the direct-CallConvSwift path (no @_cdecl wrapper, no
    /// native thunk). Mirrors the type-projection decisions made in PInvokeEmitter so the
    /// diagnostic matches what's actually emitted.
    ///
    /// Differs from <see cref="IsParamTypeCdeclRequired"/>: that classifier drives @_cdecl
    /// wrapper emission and is intentionally broader (it also flags ABI-stable shapes the
    /// generator chooses to wrap when possible). The SB0001 gate must only fire when the
    /// direct CallConvSwift call is genuinely unsafe — i.e., the actual P/Invoke parameter
    /// type is non-blittable or has a register layout Mono/NativeAOT can't handle.
    ///
    /// Carve-outs vs <see cref="IsParamTypeCdeclRequired"/>:
    /// <list type="bullet">
    ///   <item><c>Swift.String</c> (frozen + RequiresMemoryManagement) → FrozenBuffer projection
    ///         (<c>SwiftString.Buffer</c>, two-word blittable struct).</item>
    ///   <item>Complex enum (non-Simple) → EnumSafeHandle marker → <c>IntPtr</c> in P/Invoke.</item>
    /// </list>
    /// </summary>
    internal static bool IsParamPInvokeNonBlittable(TypeSpec typeSpec, MethodEnvironment env, bool isInOut = false)
    {
        // Primitives are always safe
        if (CdeclParamMapper.IsCdeclPrimitive(typeSpec))
            return false;

        // ValueTuple → StructLayout.Auto → non-blittable in P/Invoke
        if (typeSpec is TupleTypeSpec tts && !tts.IsEmptyTuple)
            return true;

        // An Optional whose direct-path lowering DirectOptionalAbi can positively prove is passed
        // in a blittable slot, and the emitter gives it one: a single-word Optional travels as its
        // own value in an IntPtr, and the wider proven shapes travel in an integer carrier struct.
        // Neither is the SafeHandle marshalling the generic-container rule below assumes on their
        // behalf. Asked here, before that rule, so the answer comes from the slot the P/Invoke
        // emitter actually emits rather than from the type's outward shape.
        //
        // Only the *proven* widths are carved out. An Optional the oracle cannot prove keeps
        // falling through to the generic-container rule, and so keeps its existing verdict — this
        // widens nothing beyond the lowerings that have been established.
        //
        // Getting this wrong does more than mis-mark a diagnostic. A non-blittable verdict on a
        // member whose parent is internal makes it "uncallable direct dispatch" and replaces its
        // body with a throw, so a stale answer here silently tombstones members whose P/Invoke is
        // well-formed — which is exactly what it did to a one-word `[Element]?` argument.
        //
        // Neither slot is what an `inout` argument needs, at any width. Swift passes `inout` as the
        // address of the caller's storage and writes back through it, so the P/Invoke would have to
        // declare a `ref` — and the direct path emits a by-value slot instead, whatever the value's
        // size. Carving a one-word `inout` Optional out as "blittable" therefore keeps a member
        // callable whose call hands Swift an array's storage pointer where it expects the address of
        // a variable to overwrite. The carrier oracle already withdraws itself for `inout`; this
        // width test has to do the same or it answers first and the withdrawal never runs.
        var optionalWidth = DirectOptionalAbi.Classify(typeSpec, env.TypeDatabase, env.ParentDecl);
        if (!isInOut &&
            (optionalWidth == DirectOptionalAbiWidth.SingleWord ||
             DirectOptionalAbi.TryGetDirectCarrier(env.MethodDecl, typeSpec, env.TypeDatabase, isInOut) is not null))
            return false;

        // Generic containers (Optional, Array, Dictionary, Set, Result) — direct-CallConvSwift
        // path goes through SafeHandle / opaque-pointer marshalling that's not blittable. The
        // OptionalPointer wrapper is the exception, but a method using it has UsesCdeclWrapper /
        // UsesFreeFunctionWrapper set, which short-circuits the SB0001 gate before this is reached.
        if (CdeclParamMapper.IsGenericContainerType(typeSpec))
            return true;

        if (!env.TypeDatabase.TryGetTypeRecord(typeSpec, out var typeRecord))
            return false;

        // ObjC bridged/rooted/bridgeable types → IntPtr in P/Invoke (blittable)
        if (MarshallingHelpers.IsObjCBridged(typeRecord) ||
            MarshallingHelpers.IsObjCRooted(typeRecord) ||
            MarshallingHelpers.IsObjCBridgeable(typeRecord))
            return false;

        // Native-remapped types: ObjC-bridgeable already handled above.
        // Frozen native-remapped (Data, Date) → wrapper struct (blittable Double or two-word struct).
        // Non-frozen native-remapped → SafeHandle in sync (non-blittable), IntPtr in async (blittable).
        if (typeRecord.NativeTypeName != null)
        {
            if (!MarshallingHelpers.IsTypeFrozen(typeRecord))
                return !env.MethodDecl.IsAsync;
            return false;
        }

        // Simple enum → underlying integer (blittable)
        // Complex enum → EnumSafeHandle marker → IntPtr in P/Invoke (blittable in both sync & async)
        if (typeRecord.Kind == TypeRecordKind.Enum)
            return false;

        // Non-frozen struct/class → NonFrozenSafeHandle in sync (SafeHandle in P/Invoke, non-blittable)
        //                         → NonFrozenIntPtr in async (IntPtr in P/Invoke, blittable)
        if (!MarshallingHelpers.IsTypeFrozen(typeRecord))
            return !env.MethodDecl.IsAsync;

        // Frozen struct
        //  - With memory management → FrozenBuffer projection: {Type}.Buffer (two-word blittable struct)
        if (MarshallingHelpers.RequiresMemoryManagement(typeRecord))
            return false;

        //  - Without memory management:
        //    - System frozen (CGRect, CGSize, etc.): pure C struct, register layout always safe
        //    - Custom frozen with float/bool fields → GPR/FPR mismatch with .NET CallConvSwift
        //    - Custom frozen > MaxParamSize bytes → NativeAOT SIGSEGV
        if (typeSpec is NamedTypeSpec named && CdeclParamMapper.IsSystemFrozenStruct(named))
            return false;

        if (HasIncompatibleFields(typeRecord))
            return true;

        if (typeRecord.InlineSize.HasValue && typeRecord.InlineSize.Value > AbiSizeLimits.MaxParamSize)
            return true;

        return false;
    }

    /// <summary>
    /// SB0001-specific narrower classifier for return types: returns true only when the
    /// direct-CallConvSwift P/Invoke return type is non-blittable or has a register layout
    /// Mono/NativeAOT can't handle. Mirrors the ITypeProjection.PInvokeType decisions.
    ///
    /// Carve-outs vs <see cref="IsReturnTypeCdeclRequired"/>:
    /// <list type="bullet">
    ///   <item><c>Swift.String</c> return → FrozenBuffer projection (<c>SwiftString.Buffer</c>,
    ///         two-word blittable struct returned by-value or via IndirectResult).</item>
    /// </list>
    /// Complex enum returns are still flagged: the SwiftIndirectResult marshalling path crashes
    /// Mono JIT in practice, matching the existing <see cref="IsReturnTypeCdeclRequired"/> rule.
    /// </summary>
    internal static bool IsReturnTypePInvokeNonBlittable(TypeSpec typeSpec, ITypeDatabase typeDatabase)
    {
        if (CdeclParamMapper.IsCdeclPrimitive(typeSpec))
            return false;

        if (typeSpec is TupleTypeSpec tts && !tts.IsEmptyTuple)
            return true;

        // Closure returns route through 16-byte SwiftClosureData passed by-value across CallConvSwift,
        // which crashes Mono JIT (`!ji->async` multi-register struct return) and NativeAOT (SIGSEGV).
        if (typeSpec is ClosureTypeSpec)
            return true;

        if (!typeDatabase.TryGetTypeRecord(typeSpec, out var typeRecord))
            return false;

        // ObjC bridged/rooted/bridgeable returns → IntPtr (blittable)
        if (MarshallingHelpers.IsObjCBridged(typeRecord) ||
            MarshallingHelpers.IsObjCRooted(typeRecord) ||
            MarshallingHelpers.IsObjCBridgeable(typeRecord))
            return false;

        // Native-remapped frozen returns → wrapper struct (blittable). Non-frozen native-remapped
        // returns flow through IntPtr / IndirectResult — still blittable on the return slot.
        if (typeRecord.NativeTypeName != null)
            return false;

        // Complex enum returns: SwiftIndirectResult marshalling crashes Mono JIT (matches the
        // existing IsReturnTypeCdeclRequired rule with empirical evidence).
        if (typeRecord.Kind == TypeRecordKind.Enum &&
            !typeRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum))
            return true;

        // Simple enum returns → underlying integer (blittable)
        if (typeRecord.Kind == TypeRecordKind.Enum)
            return false;

        // Non-frozen struct/class returns → IntPtr / SwiftIndirectResult (blittable)
        if (!MarshallingHelpers.IsTypeFrozen(typeRecord))
            return false;

        // Frozen with memory management → Buffer return (blittable two-word struct)
        if (MarshallingHelpers.RequiresMemoryManagement(typeRecord))
            return false;

        // Frozen without memory management:
        //  - System frozen (CGRect, etc.) → pure C register layout, safe
        //  - Custom frozen with float/bool fields → Mono SIGSEGV on by-value return
        //  - Custom frozen > MaxParamSize bytes → NativeAOT SIGSEGV
        if (typeSpec is NamedTypeSpec named && CdeclParamMapper.IsSystemFrozenStruct(named))
            return false;

        if (HasIncompatibleFields(typeRecord))
            return true;

        if (typeRecord.InlineSize.HasValue && typeRecord.InlineSize.Value > AbiSizeLimits.MaxParamSize)
            return true;

        return false;
    }

    /// <summary>
    /// Returns true for types from C-bridging modules (CoreGraphics, CoreFoundation, Darwin, simd).
    /// These modules expose pure C structs via Swift overlays — they have well-defined, platform-stable
    /// register layouts that both Mono and NativeAOT handle correctly at any size.
    /// Evidence: CGRect (32 bytes) passes on both runtimes.
    ///
    /// Does NOT include Swift, ObjectiveC, or _Concurrency modules — those contain types with
    /// internal complexity (e.g., Swift.String at 16 bytes) that Mono JIT may not handle correctly
    /// in multi-register CallConvSwift stubs.
    /// </summary>
    internal static bool IsCBridgingModuleType(NamedTypeSpec typeSpec)
    {
        if (!typeSpec.HasModule())
            return false;
        var module = SwiftTypeName.FromTypeSpec(typeSpec).Module;
        return module is "CoreGraphics" or "CoreFoundation" or "Darwin" or "simd";
    }

    /// <summary>
    /// Creates a mapping from ABI generic parameter names (τ_0_0, τ_0_1) to their sugared
    /// source names (T, Element, U) from the type declaration's GenericParameters.
    /// </summary>
    public static Dictionary<string, string> GetAbiToSugaredNameMap(TypeDecl parentTypeDecl)
    {
        return parentTypeDecl.GenericParameters
            .Where(p => !string.IsNullOrEmpty(p.SugaredTypeName))
            .ToDictionary(p => p.TypeName, p => p.SugaredTypeName);
    }

    /// <summary>
    /// Renders a TypeSpec using sugared source names (T, Element) instead of ABI names (τ_0_0).
    /// Used inside protocol extension bodies where Swift's source-level names are in scope,
    /// not the ABI-level mangled names. Substitution applies recursively so bound generic
    /// arguments like <c>AliasGenericPayload&lt;τ_0_0&gt;</c> render as <c>AliasGenericPayload&lt;T&gt;</c>.
    /// </summary>
    public static string RenderSwiftTypeSpecWithSugaredNames(TypeSpec typeSpec, Dictionary<string, string> abiToSugaredName)
    {
        var rendered = ExistentialBypassEmitter.RenderSwiftTypeSpec(typeSpec);
        foreach (var (abiName, sugared) in abiToSugaredName)
            rendered = System.Text.RegularExpressions.Regex.Replace(rendered, $@"(?<![\w_]){System.Text.RegularExpressions.Regex.Escape(abiName)}(?![\w_])", sugared);
        return rendered;
    }
}
