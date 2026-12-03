// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Emits per-constructor @_cdecl Swift wrappers that route constructor P/Invokes
/// through C calling convention, eliminating CallConvSwift ABI mismatches on NativeAOT/ARM64.
///
/// For each constructor, generates a @_cdecl free function in the wrapper library that:
/// - Receives C-compatible parameters (primitives pass through, structs/classes as UnsafeRawPointer)
/// - Calls the actual Swift init
/// - Returns the result via C ABI (class → retained pointer, struct → writes to result buffer)
///
/// Handles failable (init?), throwing (init() throws), and combined (init?() throws) constructors.
/// State tracked on <see cref="ModuleEmissionContext"/>.
/// </summary>
public static class ConstructorWrapperEmitter
{
    /// <summary>
    /// Pure query: determines whether a constructor should use a @_cdecl wrapper.
    /// The guards are <see cref="EvaluateWrapperEligibility"/>'s.
    /// </summary>
    public static bool ShouldEmitWrapper(MethodEnvironment env)
        => EvaluateWrapperEligibility(env).IsWrappable;

    /// <summary>
    /// Single eligibility traversal for constructor @_cdecl wrappers: returns whether the
    /// constructor will be wrapped and, if not, the first guard that rejected it.
    /// <see cref="ShouldEmitWrapper"/> is its boolean shim, so the predicate and the rejection
    /// diagnostic can never drift (Finding 12).
    /// </summary>
    public static WrapperEligibility EvaluateWrapperEligibility(MethodEnvironment env)
    {
        if (!env.MethodDecl.IsConstructor)
            return WrapperEligibility.Reject("not_constructor");

        // Shared guards: xcframework, internal, non-copyable, async, actor isolation, inherited generic context
        var memberReason = WrapperValidation.GetMemberRejectionReason(env, MemberKind.Constructor,
            isModuleInternal: env.MethodDecl.IsModuleInternal,
            isAsync: env.MethodDecl.IsAsync,
            isActorIsolated: env.MethodDecl.IsActorIsolated,
            isMainActorIsolated: env.MethodDecl.IsMainActorIsolated,
            isNonisolated: env.MethodDecl.IsNonisolated);
        if (memberReason != null)
            return WrapperEligibility.Reject(memberReason);

        // A failable init on a non-frozen struct stays on its direct Swift-convention call unless
        // it takes a closure. The two routes fill the same caller buffer the same way: the
        // init's indirect result is an Optional<T> (`@out Optional<T>` in SIL), the C# factory
        // allocates Optional<T>'s size and reads it through Optional<T>'s value witnesses on
        // both routes, and the wrapper's `initialize(to:)` writes exactly that Optional<T>. A
        // closure parameter is what differs: the direct route hands Swift a Swift-convention
        // managed callback, which an engine that applies no Swift lowering (the x86_64 CoreCLR
        // interpreter) cannot be called through, while the wrapper adapts the closure onto a
        // C-convention callback. So an init with a closure takes the wrapper. The others keep
        // the direct call, whose forward transition the Swift bridges already route.
        if (env.MethodDecl.IsFailable && env.ParentDecl is StructDecl failableStruct &&
            !failableStruct.IsFrozen &&
            !env.MethodDecl.CSSignature.Skip(1).Any(env.ClosureHandler.IsClosure))
            return WrapperEligibility.Reject("failable_non_frozen_struct");

        // Generic parent type — allow constructors using protocol-based type erasure.
        // (inherited generic context is already checked by CanEmitMember)
        if (env.ParentDecl is TypeDecl typeDecl && typeDecl.IsGeneric)
        {
            if (!CanEmitGenericConstructorWrapper(env, typeDecl))
                return WrapperEligibility.Reject("generic_parent_type");
        }

        // Closure parameters. Synchronous closures are allowed when NeedsClosureCdeclWrapper
        // validates them. Async closures take the start-thunk bridge instead — the wrapper declares
        // the (context, startFunc) pair and builds the adapter before calling the initializer —
        // when GetAsyncClosureRefusal finds every one of them carriable.
        if (env.MethodDecl.CSSignature.Skip(1).Any(env.ClosureHandler.IsClosure))
        {
            if (HasAnyAsyncClosure(env))
            {
                var asyncRefusal = GetAsyncClosureRefusal(env);
                if (asyncRefusal != null)
                    return WrapperEligibility.Reject(asyncRefusal);
            }
            else if (!ClosureEmitter.NeedsClosureCdeclWrapper(env.MethodDecl, env.ClosureHandler))
                return WrapperEligibility.Reject("closure_params");
        }

        // Skip constructors with metatype parameters (including Optional<Metatype>).
        // Metatypes aren't C-representable: the wrapper would render a bare "Type" token
        // through CdeclParamMapper.Map and the generated C# fails to compile. Same boundary
        // as the method-level gate (MethodWrapperEmitter.HasUnsupportedTypeSignature 14b).
        if (env.MethodDecl.CSSignature.Skip(1)
                .Any(a => WrapperValidation.IsMetatypeTypeIncludingOptional(a.SwiftTypeSpec)))
            return WrapperEligibility.Reject("metatype_param");

        // ~Copyable parameters. The blanket rejection this replaces predates
        // CdeclParamMapper's NonCopyableBorrow/NonCopyableConsume arms, which pass the value as a
        // pointer and let the ownership specifier decide between an inline borrow and a `.move()`.
        // Ordinary methods have taken that path for some time; keeping constructors out of it did
        // not make them safe, it routed them to the native thunk / direct P/Invoke instead — where
        // the callee-consumes-owned-arguments hand-over calls OwnedArgument.BeginValueTransfer,
        // whose InitializeWithCopy on a non-copyable payload is an unconditional runtime trap.
        // Constructors therefore now take the same proven wrapper path, and the rejection narrows
        // to exactly the shapes the mapper cannot lower — a ~Copyable reached through Optional or
        // another generic argument, which resolves to the copyable wrapper's own record and would
        // fall through to a copying arm.
        if (env.MethodDecl.CSSignature.Skip(1).Any(a =>
                WrapperValidation.IsNonCopyableType(a.SwiftTypeSpec, env.TypeDatabase, env.MethodDecl.ModuleDecl) &&
                !CdeclParamMapper.LowersNonCopyableDirectly(a.SwiftTypeSpec, env.TypeDatabase)))
            return WrapperEligibility.Reject("non_copyable_struct_parameter");

        // Nested frozen struct parameters — ALLOWED wherever the nested name stays in the wrapper
        // body, matching the method wrapper gate. The constructor shares CdeclParamMapper, which
        // transports a custom non-primitive frozen struct as UnsafeRawPointer rather than by value.
        // The by-value arm it keeps for system/Apple frozen structs is the exception: that test is
        // module-based, so a nested type from one of those modules would be written into the C
        // signature under a spelling C cannot name.
        if (env.MethodDecl.CSSignature.Skip(1).Any(a => WrapperValidation.IsByValueNestedStructParam(a, env)))
            return WrapperEligibility.Reject("nested_frozen_struct_parameter");

        // Skip constructors with unsupported buffer pointer parameters
        // (UnsafeBufferPointer<T>, UnsafeMutableBufferPointer<T>).
        // UnsafeRawBufferPointer / UnsafeMutableRawBufferPointer are supported via
        // CdeclParamMapper (split into ptr+len at the C ABI boundary).
        if (HasUnsupportedBufferPointerParameter(env))
            return WrapperEligibility.Reject("unsupported_buffer_pointer_parameter");

        // Skip constructors with raw ABI generic type params (τ_0_0) in signature,
        // UNLESS the parent is a generic type (where T params are handled by static factory dispatch).
        if (WrapperValidation.HasRawGenericTypeParams(env.MethodDecl))
        {
            if (!(env.ParentDecl is TypeDecl rawGenTd && rawGenTd.IsGeneric))
                return WrapperEligibility.Reject("raw_generic_type_params");
        }

        // Skip constructors with variadic parameters detected from the demangler.
        // Swift variadic params (T...) appear as Array<T> in ABI JSON. The @_cdecl wrapper
        // would pass [T] where T... is expected, causing a compilation error.
        if (env.MethodDecl.HasVariadicParameter)
            return WrapperEligibility.Reject("variadic_parameter");

        // Skip constructors with `_const` (compile-time-constant) parameters — e.g.
        // AppIntents.IntentCollectionSize.init(min: _const Int, max: _const Int).
        // The @_cdecl wrapper passes runtime values; Swift rejects the call with
        // "expect a compile-time constant literal". ABI JSON strips this annotation;
        // the flag is sourced from the swiftinterface via SwiftABIParser. Shared with
        // CSM via ConstructorAdmissibility so all erasure paths drop `_const` inits alike.
        if (ConstructorAdmissibility.HasConstLiteralParameter(env.MethodDecl))
            return WrapperEligibility.Reject("const_literal_parameter");

        // Skip constructors with variadic expansion pattern: N individual protocol params
        // followed by Array<SameProtocol>. The wrapper passes the array as a positional arg,
        // but Swift resolves to the variadic overload causing type mismatch.
        // E.g., CompositeDisposable(_:_:_:_:_:) with 4x Disposable + 1x [Disposable].
        if (HasVariadicExpansionPattern(env))
            return WrapperEligibility.Reject("variadic_expansion_pattern");

        return WrapperEligibility.Wrappable;
    }

    /// <summary>
    /// Detects variadic expansion pattern in ABI JSON.
    /// Swift expands `init(_ args: T...)` as `init(_:_:..._:)` with N individual `T` params
    /// + one trailing `Array&lt;T&gt;`. ALL params must be unnamed (`_:`) — labeled params like
    /// `init(primary: T, all: [T])` are genuine overloads, not variadic expansions.
    /// The wrapper can't call these correctly because Swift overload resolution picks the variadic
    /// overload and rejects the array argument as a non-conforming type.
    /// </summary>
    internal static bool HasVariadicExpansionPattern(MethodEnvironment env)
    {
        var args = env.MethodDecl.CSSignature.Skip(1).ToList(); // skip return type
        if (args.Count < 2) return false;

        var lastArg = args[args.Count - 1];
        // Check if last param is Array<T>
        if (lastArg.SwiftTypeSpec is not NamedTypeSpec lastNamed) return false;
        if ((lastNamed.Name != "Array" && lastNamed.Name != "Swift.Array") || !lastNamed.GenericParameters.Any()) return false;

        var elementType = lastNamed.GenericParameters[0].ToString();

        // ALL params (including the trailing array) must be unnamed (`_:`)
        // to distinguish ABI variadic expansion from genuine labeled overloads.
        // The parser renames `_` params to `arg0`, `arg1`, etc. via ExtractParameterNames,
        // so we check for the generated `argN` pattern as well.
        if (args.Any(a => !string.IsNullOrEmpty(a.Name) && a.Name != "_" &&
            !System.Text.RegularExpressions.Regex.IsMatch(a.Name, @"^arg\d+$")))
            return false;

        // Check if at least one preceding param has the same element type
        for (int i = 0; i < args.Count - 1; i++)
        {
            if (args[i].SwiftTypeSpec.ToString() == elementType)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Why the constructor wrapper cannot carry this constructor's async closures, or <c>null</c>
    /// when it can. Carriable means: every closure parameter is a bare (non-Optional) baseline async
    /// closure (<see cref="ClosureHandler.IsBaselineAsyncClosure"/>) — the wrapper has no arm that
    /// mixes the async pair with the synchronous (funcPtr, context) pair, since the synchronous
    /// carrier's eligibility (<see cref="ClosureEmitter.NeedsClosureCdeclWrapper"/>) declines any
    /// member with an async closure — and the parent is not generic, because the C# start thunk is
    /// an <c>[UnmanagedCallersOnly]</c> method, which C# does not allow in a generic class, and the
    /// generic static-factory wrapper has no async arm.
    /// </summary>
    internal static string? GetAsyncClosureRefusal(MethodEnvironment env)
    {
        // A member routed to its native bridge keeps its Swift-convention import; the same
        // decline NeedsClosureCdeclWrapper applies to every closure-carrying wrapper.
        if (SwiftBridgeRouteRequests.IsRequested(env.MethodDecl.MangledName))
            return "async_closure_bridge_route";
        foreach (var arg in env.MethodDecl.CSSignature.Skip(1).Where(env.ClosureHandler.IsClosure))
        {
            if (arg.SwiftTypeSpec is not ClosureTypeSpec spec || !env.ClosureHandler.IsAsyncClosure(spec))
                return "async_closure_with_other_closure";
            if (!env.ClosureHandler.IsBaselineAsyncClosure(spec))
                return "async_closure";
        }
        if (WrapperValidation.IsGenericParent(env.ParentDecl))
            return "async_closure_generic_parent";
        return null;
    }

    /// <summary>
    /// Checks whether any closure parameter (bare or Optional) is an async closure.
    /// </summary>
    private static bool HasAnyAsyncClosure(MethodEnvironment env)
        => env.MethodDecl.CSSignature.Skip(1)
            .Where(env.ClosureHandler.IsClosure)
            .Any(arg =>
            {
                var spec = env.ClosureHandler.GetClosureTypeSpec(arg);
                return spec != null && env.ClosureHandler.IsAsyncClosure(spec);
            });

    /// <summary>
    /// Checks whether any constructor parameter is a protocol existential type.
    /// Covers two forms that produce ABI/semantic mismatches with the C# P/Invoke:
    /// 1. ProtocolListTypeSpec or NamedTypeSpec.IsAny — PInvokeEmitter emits ExistentialContainer by value
    /// 2. NamedTypeSpec resolving to Protocol/Existential TypeRecord — PInvokeEmitter emits SafeHandle
    /// Both mismatch the @_cdecl wrapper's UnsafeRawPointer expectation.
    /// </summary>
    private static bool HasProtocolExistentialParameter(MethodEnvironment env)
    {
        foreach (var arg in env.MethodDecl.CSSignature.Skip(1))
        {
            // Form 1: ProtocolListTypeSpec or IsAny (caught by ExistentialHandler)
            if (env.ExistentialHandler.IsExistential(arg.SwiftTypeSpec))
                return true;

            // Form 2: NamedTypeSpec resolving to Protocol/Existential TypeRecord
            if (arg.SwiftTypeSpec is NamedTypeSpec namedSpec &&
                env.TypeDatabase.TryGetTypeRecord(namedSpec, out var typeRecord) &&
                (typeRecord.Kind == TypeRecordKind.Protocol || typeRecord.Kind == TypeRecordKind.Existential))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Checks whether any constructor parameter is a <c>~Copyable</c> struct or enum, including one
    /// reached through <c>Optional</c> or another generic argument.
    /// <para>
    /// Delegates to <see cref="WrapperValidation.IsNonCopyableType"/> rather than re-deriving the
    /// conformance shape: this used to be a second implementation that answered only for structs
    /// and only at the top level, so a <c>~Copyable</c> enum and an <c>Optional&lt;~Copyable&gt;</c>
    /// both read as copyable here while the shared oracle said otherwise.
    /// </para>
    /// </summary>
    internal static bool HasNonCopyableStructParameter(MethodEnvironment env)
        => env.MethodDecl.CSSignature.Skip(1)
            .Any(arg => WrapperValidation.IsNonCopyableType(
                arg.SwiftTypeSpec, env.TypeDatabase, env.MethodDecl.ModuleDecl));

    /// <summary>
    /// Checks if any parameter is an unsupported buffer pointer type:
    /// UnsafeBufferPointer&lt;T&gt; or UnsafeMutableBufferPointer&lt;T&gt;. These are multi-word
    /// structs that can't be represented in the @_cdecl C ABI and don't yet have cross-ABI
    /// marshalling. UnsafeRawBufferPointer and UnsafeMutableRawBufferPointer are NOT treated
    /// as unsupported — CdeclParamMapper splits both into (ptr, len) at the @_cdecl boundary
    /// and the C# side exposes ReadOnlySpan&lt;byte&gt; / Span&lt;byte&gt;.
    /// </summary>
    internal static bool HasUnsupportedBufferPointerParameter(MethodEnvironment env)
    {
        foreach (var arg in env.MethodDecl.CSSignature.Skip(1))
        {
            if (arg.SwiftTypeSpec is NamedTypeSpec namedSpec)
            {
                var name = namedSpec.Name;
                if (name == "Swift.UnsafeBufferPointer" ||
                    name == "Swift.UnsafeMutableBufferPointer")
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Spells a generic type against its own generic context, each nesting level carrying the
    /// parameters it declares: <c>Module.Outer&lt;T&gt;.Inner&lt;U&gt;</c>, never
    /// <c>Module.Outer.Inner&lt;T, U&gt;</c> (which names no type). Parameters are written by
    /// their sugared names, which the enclosing extension on the type puts in scope.
    /// </summary>
    internal static string RenderOpenGenericTypeReference(TypeDecl typeDecl)
        => RenderGenericTypeReference(typeDecl, p => string.IsNullOrEmpty(p.SugaredTypeName) ? p.TypeName : p.SugaredTypeName);

    /// <summary>
    /// Spells <paramref name="typeDecl"/> with each nesting level carrying the generic parameters it
    /// declares, each written as <paramref name="argument"/> renders it. The open spelling passes the
    /// sugared parameter names; a closed spelling passes the concrete argument, so a type nested in
    /// a generic parent closes on the parent (<c>Module.Outer&lt;X&gt;.Inner</c>), never on the leaf
    /// (<c>Module.Outer.Inner&lt;X&gt;</c>, which names no type).
    /// </summary>
    internal static string RenderGenericTypeReference(TypeDecl typeDecl, Func<GenericArgumentDecl, string> argument)
    {
        var chain = new List<TypeDecl>();
        for (BaseDecl? current = typeDecl; current is TypeDecl level; current = level.ParentDecl)
            chain.Add(level);
        chain.Reverse();

        var rendered = new System.Text.StringBuilder();
        string? outerName = null;
        foreach (var level in chain)
        {
            var levelName = level.SwiftTypeName.ModuleQualifiedName;
            if (outerName == null)
                rendered.Append(levelName);
            else if (levelName.StartsWith(outerName + ".", StringComparison.Ordinal))
                rendered.Append(levelName, outerName.Length, levelName.Length - outerName.Length);
            else
                // The nesting chain does not spell a dotted path (no level structure to place
                // arguments on): fall back to the flat spelling of every parameter.
                return $"{typeDecl.SwiftTypeName.ModuleQualifiedName}<{string.Join(", ", typeDecl.GenericParameters.Select(argument))}>";

            var ownParams = GenericTypeEmitter.GetTypeDeclOwnGenericParams(level);
            if (ownParams.Count > 0)
                rendered.Append('<').Append(string.Join(", ", ownParams.Select(argument))).Append('>');
            outerName = levelName;
        }
        return rendered.ToString();
    }

    /// <summary>
    /// Finds a StructDecl by module-qualified name in a type list (including nested types).
    /// </summary>
    private static StructDecl? FindStructDecl(IEnumerable<TypeDecl> types, string qualifiedName)
    {
        foreach (var type in types)
        {
            if (type is StructDecl sd && sd.SwiftTypeName?.ModuleQualifiedName == qualifiedName)
                return sd;
            if (type.Types?.Count > 0)
            {
                var nested = FindStructDecl(type.Types, qualifiedName);
                if (nested != null) return nested;
            }
        }
        return null;
    }

    /// <summary>
    /// Gets the @_cdecl symbol name for a constructor wrapper.
    /// Pure function — no side effects, safe to call before emission.
    /// </summary>
    /// <param name="moduleName">The Swift module name (e.g., "MyModule").</param>
    /// <param name="typeName">The Swift type name (e.g., "AnimationView").</param>
    /// <param name="originalMangledName">The original mangled name to hash for uniqueness.</param>
    public static string GetConstructorSymbolName(string moduleName, string typeName, string originalMangledName)
    {
        var hash = EmitterUtility.DeterministicHash8(originalMangledName);
        var safeTypeName = typeName.Replace(".", "_");
        return $"SBW_{moduleName}_{safeTypeName}_init_{hash}";
    }

    /// <summary>
    /// The arguments the bridge's copy of a constructor wrapper passes the initializer on the bridge
    /// class, or null when the copy cannot be written. A wrapper that calls the initializer passes
    /// its own. One that calls a default-argument shim instead passes what the shim does: the kept
    /// arguments labeled, in the initializer's order, with each omitted default the call has to
    /// spell out to stay on the initializer. The bridge declares no initializer of its own and
    /// inherits every one of the class's, so the call resolves among the same overloads.
    /// </summary>
    private static string? BridgeInitializerArguments(
        MethodEnvironment env, List<ArgumentDecl> keptArgs, List<string> callArgs,
        List<string?> labeledCallArgs, bool callsShim)
    {
        var method = env.MethodDecl;
        var original = method.DefaultArgumentsOmittedFrom;
        if (!callsShim)
            return original == null ? string.Join(", ", callArgs) : null;
        if (original == null || method.HasNilOptionalClosures || original.HasNilOptionalClosures
            || labeledCallArgs.Count != keptArgs.Count || labeledCallArgs.Any(a => a == null))
            return null;

        // The overload's parameters are copies of the initializer's, sharing their type specs.
        var omitted = new HashSet<ArgumentDecl>(ReferenceEqualityComparer.Instance);
        var order = new List<(ArgumentDecl Arg, string? Kept)>();
        var kept = 0;
        foreach (var arg in original.CSSignature.Skip(1))
        {
            if (kept < keptArgs.Count && ReferenceEquals(arg.SwiftTypeSpec, keptArgs[kept].SwiftTypeSpec)
                && arg.Name == keptArgs[kept].Name && arg.PrivateName == keptArgs[kept].PrivateName)
            {
                order.Add((arg, labeledCallArgs[kept++]));
            }
            else
            {
                omitted.Add(arg);
                order.Add((arg, null));
            }
        }
        if (kept != keptArgs.Count)
            return null;
        var pins = SwiftOverloadCallPinning.Plan(original, omitted.Contains, env.TypeDatabase);
        if (pins.IsRefused)
            return null;
        return string.Join(", ", order.Select(o => o.Kept ?? pins.PinFor(o.Arg)).OfType<string>());
    }

    /// <summary>
    /// Emits a Swift @_cdecl wrapper function for a constructor.
    /// The wrapper receives C-compatible parameters, calls the Swift init,
    /// and returns the result via C ABI.
    /// </summary>
    /// <param name="swiftWriter">The Swift writer for the wrapper .swift file.</param>
    /// <param name="env">The method environment with constructor info.</param>
    /// <param name="ctx">The per-module emission context for dedup tracking.</param>
    /// <param name="silgenTarget">Optional @_silgen_name symbol to call instead of direct init (for default param overloads).</param>
    public static void EmitSwiftConstructorWrapper(
        SwiftWriter swiftWriter,
        MethodEnvironment env,
        ModuleEmissionContext? ctx = null,
        string? silgenTarget = null)
    {
        ctx ??= ModuleEmissionContext.CreateImplicitFallback();

        var methodDecl = env.MethodDecl;
        var parentTypeDecl = env.ParentDecl as TypeDecl;
        if (parentTypeDecl == null) return;

        var symbolName = env.EmissionSymbol; // AF13: the cdecl symbol promoted by the caller
        // The constructor bucket is structurally distinct from the method/property/subscript
        // buckets — no other emitter ever registers a constructor mangled name. The cdecl
        // symbol is unique per overload by construction, so the per-kind dedup gate is
        // collision-safe without routing through the structural-identity registry.
        if (!ctx.TryAddConstructorWrapperSymbol(symbolName, DeclIdFactory.ForMethod(methodDecl)))
            return; // Already emitted

        var moduleName = parentTypeDecl.SwiftTypeName.Module;
        var moduleQualifiedSwiftName = parentTypeDecl.SwiftTypeName.ModuleQualifiedName;

        bool isClass = env.ParentDecl is ClassDecl;
        bool isFailable = methodDecl.IsFailable;
        bool throws = methodDecl.Throws;
        bool isFailableClass = isFailable && isClass;
        bool isFailableStruct = isFailable && !isClass;

        // Classes return pointers (non-failable: UnsafeMutableRawPointer, failable: UnsafeMutableRawPointer?).
        // Structs write to result buffer (non-failable: T, failable: Optional<T>).
        // Build Swift parameter list for the @_cdecl wrapper.
        // Phase ordering is determined by CdeclSignatureContract.
        var swiftParams = new List<string>();
        var reconstructionLines = new List<string>();
        // The reconstruction the bridge's copy of a shim-calling wrapper writes instead.
        var bridgeReconstructionLines = new List<string>();
        var closureAdapterLines = new List<string>();
        var callArgs = new List<string>();
        var labeledCallArgs = new List<string?>();
        var keptArgs = methodDecl.CSSignature.Skip(1).ToList();

        // When calling a _dbw_init_* function (silgenTarget != null), all parameters use _ (no external labels).
        // Only direct init calls need argument labels.
        bool omitLabels = silgenTarget != null;

        bool isGenericParent = WrapperValidation.IsGenericParent(env.ParentDecl);
        bool needsStaticFactory = WrapperValidation.NeedsGenericDispatch(env, MemberKind.Constructor);

        // For generic static factory constructors, delegate to the specialized emitter.
        // This emitter creates a protocol with a static _sbw_create method, extends the generic
        // type to conform, and dispatches through metatype cast in the @_cdecl wrapper.
        if (needsStaticFactory)
        {
            EmitGenericStaticFactoryConstructor(swiftWriter, env, ctx, symbolName,
                parentTypeDecl!, moduleQualifiedSwiftName, isClass, isFailable, throws);
            return;
        }

        bool isGenericClassParent = MethodWrapperEmitter.IsGenericClassParent(env.ParentDecl);

        var order = CdeclSignatureContract.DetermineParameterOrder(env);
        foreach (var phase in order.Phases)
        {
            switch (phase)
            {
                case CdeclPhase.ResultPtr:
                    swiftParams.Add("_ resultPtr: Swift.UnsafeMutableRawPointer");
                    break;

                case CdeclPhase.ErrorOut:
                    swiftParams.Add("_ errorOut: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>");
                    break;

                case CdeclPhase.Arguments:
                    var closureParamCount = keptArgs.Count(env.ClosureHandler.IsClosure);
                    // Sibling bindings so a reserved-name escape (e.g. `tag`→`__tag`) also dodges a
                    // SIBLING user param literally named `__tag` (the user-vs-sibling reserved-name collision class).
                    var siblings = CdeclParamMapper.CollectSiblingBindingNames(keptArgs);
                    for (int i = 0; i < keptArgs.Count; i++)
                    {
                        var arg = keptArgs[i];
                        if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                            continue;
                        // A Void (empty-tuple) parameter carries no bytes: no @_cdecl ABI
                        // parameter and no reconstruction. But Swift still requires the argument
                        // at the init call site, so forward the unique Void value `()` with its
                        // label instead of dropping it (which fails to compile).
                        if (arg.SwiftTypeSpec.IsEmptyTuple)
                        {
                            var voidLabel = omitLabels ? "" : ClosureEmitter.GetSwiftArgLabelForCdecl(arg);
                            callArgs.Add($"{voidLabel}()");
                            continue;
                        }

                        // A C function pointer: one word with no context, declared with its own
                        // @convention(c) type and handed to the initializer unchanged — no adapter.
                        if (ClosureEmitter.IsConventionCPassThrough(arg, env.ClosureHandler, methodDecl.MangledName, closureParamCount))
                        {
                            var rawName = !string.IsNullOrEmpty(arg.PrivateName) ? arg.PrivateName : arg.Name;
                            var bindingName = CdeclParamMapper.BuildSwiftBindingName(
                                string.IsNullOrEmpty(rawName) || rawName == "_" ? $"arg{i}" : rawName, siblings);
                            var (passParam, passArg) = ClosureEmitter.MapConventionCPassThrough(
                                arg, bindingName,
                                omitLabels ? "" : ClosureEmitter.GetSwiftArgLabelForCdecl(arg),
                                methodDecl.ModuleDecl?.Name);
                            swiftParams.Add(passParam);
                            callArgs.Add(passArg);
                            continue;
                        }

                        // Async closure: the (context, startFunc) pair the C# P/Invoke passes, a
                        // handoff that owns the context, and an adapter that calls back into the C#
                        // start thunk. The same pieces the async method wrapper uses, built here
                        // before the initializer call instead of inside a task.
                        if (WrapperValidation.IsAsyncClosureBridged(env, arg))
                        {
                            var asyncSpec = (ClosureTypeSpec)arg.SwiftTypeSpec;
                            var asyncName = NameProvider.StripVerbatimPrefix(
                                NameProvider.GetCSharpParameterName(arg));
                            swiftParams.Add(ClosureEmitter.BuildAsyncClosureBridgeParameters(
                                asyncName, asyncSpec, env.ClosureHandler));
                            EmitAsyncClosureAdapter(swiftWriter, ctx, env, asyncName, asyncSpec, closureAdapterLines);
                            var asyncLabel = omitLabels ? "" : ClosureEmitter.GetSwiftArgLabelForCdecl(arg);
                            callArgs.Add($"{asyncLabel}{SwiftClosureArgument.Render(ClosureEmitter.GetAdaptedClosureVarName(asyncName), asyncSpec, calleeTakesAFunction: silgenTarget != null)}");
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
                                    swiftWriter, ctx, methodDecl.ModuleDecl?.Name ?? "SwiftBindings"));

                            var adapterName = $"_adapted_{csName}";
                            var argLabel = omitLabels ? "" : ClosureEmitter.GetSwiftArgLabelForCdecl(arg);
                            // A _dbw_init_* default-param shim (silgenTarget != null) redeclares an
                            // autoclosure parameter as `@escaping () -> T` and invokes it itself, so
                            // it takes the closure itself.
                            callArgs.Add($"{argLabel}{SwiftClosureArgument.Render(adapterName, closureTypeSpec, calleeTakesAFunction: silgenTarget != null)}");
                            continue;
                        }

                        var label = !string.IsNullOrEmpty(arg.PrivateName) ? arg.PrivateName : arg.Name;
                        if (label == "_")
                            label = $"arg{i}";
                        var lowering = CdeclParamMapper.Describe(arg, label, env, omitLabels,
                            reservedSiblings: siblings, isInout: arg.IsInOut);
                        // The argument as a labeled call of the initializer itself passes it, for the
                        // bridge's copy of a wrapper that calls a default-argument shim: usable only
                        // when it lowers to the same C parameter and writes nothing back. The copy
                        // rebuilds the value as that call needs it, which for an optional differs
                        // from what the shim takes.
                        if (omitLabels && isClass)
                        {
                            var labeled = CdeclParamMapper.Describe(arg, label, env, omitLabels: false,
                                reservedSiblings: siblings, isInout: arg.IsInOut);
                            var usable = labeled.CdeclParam == lowering.CdeclParam && labeled.WriteBack == null && lowering.WriteBack == null;
                            labeledCallArgs.Add(usable ? labeled.CallArg : null);
                            if (usable && labeled.Reconstruction != null)
                                bridgeReconstructionLines.Add(labeled.Reconstruction);
                        }
                        swiftParams.Add(lowering.CdeclParam);
                        if (lowering.Reconstruction != null)
                            reconstructionLines.Add(lowering.Reconstruction);
                        // An inout argument is passed as `&{label}Val`; the deferred write-back runs
                        // after the initializer returns, carrying the mutation to the caller's slot.
                        if (lowering.WriteBack != null)
                            reconstructionLines.Add($"defer {{ {lowering.WriteBack} }}");
                        callArgs.Add(lowering.CallArg);
                    }
                    break;

                case CdeclPhase.Metadata:
                    if (isGenericClassParent && parentTypeDecl != null)
                    {
                        for (int i = 0; i < parentTypeDecl.GenericParameters.Count; i++)
                        {
                            swiftParams.Add($"_ _metadata{i}: Swift.UnsafeRawPointer");
                        }
                        // Add PWT parameters for constrained generic types.
                        // Includes resolvable conformances AND PAT/Self-requirement conformances
                        // with captured descriptor symbols (threaded by the C# call site via
                        // {HelperClass}.Get{Proto}PWT(metadata).Handle). Both classes of slot
                        // are declared as UnsafeRawPointer here; the difference is only in how
                        // the C# call site materializes the IntPtr.
                        int ctorPwtCount = MetatypeHelperEmitter.GetTotalPwtParameterCount(parentTypeDecl, env.TypeDatabase);
                        for (int pi = 0; pi < ctorPwtCount; pi++)
                        {
                            swiftParams.Add($"_ _pwt{pi}: Swift.UnsafeRawPointer");
                        }
                    }
                    break;
            }
        }

        var swiftParamString = string.Join(", ", swiftParams);

        // Build return type
        string returnClause;
        if (isClass && !isFailable)
            returnClause = " -> Swift.UnsafeMutableRawPointer";
        else if (isFailableClass)
            returnClause = " -> Swift.UnsafeMutableRawPointer?";
        else
            returnClause = ""; // void (writes to resultPtr)

        // Build the Swift function name (internal, doesn't need to be pretty)
        var swiftFuncName = $"_sbw_init_{EmitterUtility.DeterministicHash8(symbolName)}";

        // Insert nil args for stripped optional closures at their original positions.
        // The wrapper loop above only processes kept args (closures stripped from CSSignature),
        // so callArgs has entries only for non-closure params. We interleave nils at the
        // positions where closures originally appeared using the saved original arg list.
        if (methodDecl.HasNilOptionalClosures && methodDecl.OriginalArgsWithNilClosures != null)
        {
            var merged = new List<string>();
            int keptIdx = 0;
            foreach (var (arg, isNilClosure, argLabel) in methodDecl.OriginalArgsWithNilClosures)
            {
                if (isNilClosure)
                {
                    merged.Add(omitLabels ? "nil" : $"{argLabel}nil");
                }
                else
                {
                    // Debug params produce no callArgs entry; a Void param does (its `()`).
                    if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                        continue;
                    if (keptIdx < callArgs.Count)
                        merged.Add(callArgs[keptIdx++]);
                }
            }
            callArgs = merged;
        }

        // Build call arguments string
        var callArgString = string.Join(", ", callArgs);

        // For generic parent class types, emit protocol + conformance for metatype dispatch.
        // Note: _metadata0 is the specialized type metadata (e.g., GenericCache<String>.self),
        // NOT a per-generic-param T metadata. unsafeBitCast(_metadata0, to: Any.Type.self)
        // gives the concrete class type with all generic params already baked in.
        // Extra _metadata1..N params are accepted to match PInvokeSignatureBuilder ordering
        // but are unused — the isa pointer on the class provides the actual metadata.
        string? protocolName = null;
        string? forwardingFactoryName = null;
        if (isGenericClassParent)
        {
            protocolName = EmitConstructorProtocolAndConformance(
                swiftWriter, methodDecl, symbolName, moduleQualifiedSwiftName, isFailable, throws,
                parentTypeDecl!, out forwardingFactoryName);
        }

        // Build the call expression.
        // Note: generic parent path takes precedence over silgenTarget. Default-param overloads
        // on generic class constructors would need the _dbw_init_* path combined with metatype
        // dispatch, which is not yet supported. In practice, default-param overloads on generic
        // classes are rare and the C# side doesn't generate them for generic parents.
        string callExpr;
        if (isGenericClassParent && protocolName != null)
        {
            // Protocol metatype dispatch: use metadata → Any.Type → protocol.Type → init
            // The init call goes through the protocol existential metatype, or through the
            // forwarding factory when the requirement cannot be the init itself.
            callExpr = forwardingFactoryName != null
                ? $"initType.{forwardingFactoryName}({callArgString})"
                : $"initType.init({callArgString})";
        }
        else if (silgenTarget != null)
        {
            // Default param overload: call the @_silgen_name wrapper via its extension method
            // The @_silgen_name wrapper is a static factory on the type
            callExpr = $"{moduleQualifiedSwiftName}.{silgenTarget}({callArgString})";
        }
        else
        {
            callExpr = $"{moduleQualifiedSwiftName}({callArgString})";
        }

        // For generic parent types: emit metadata accessor helper at module scope (before @_cdecl).
        // Uses the GSF variant (total PWT count) so the helper signature matches the
        // @_cdecl wrapper's _pwtN declarations and the C# call site's dynamic-PWT extraction.
        string? metaHelperName = null;
        if (isGenericClassParent && protocolName != null)
        {
            metaHelperName = EmitMetadataAccessorHelperIfNeededForGsf(swiftWriter, parentTypeDecl!, ctx, env.TypeDatabase);
        }

        WriteWrapperFunction(swiftWriter, symbolName, swiftFuncName, callExpr, reconstructionLines);

        // An initializer the bridge subclass inherits also gets a copy that allocates the bridge: the
        // same function calling the initializer on the bridge class, which a C# subclass's
        // constructor reaches.
        if (isClass && !isFailable && !throws && !isGenericClassParent
            && ClassOverrideBridge.TryGetSuperRoute(swiftWriter, env, ctx, symbolName) is { } superRoute
            && BridgeInitializerArguments(env, keptArgs, callArgs, labeledCallArgs, silgenTarget != null) is { } bridgeArgs)
        {
            ClassOverrideBridge.RecordTwin(ctx, methodDecl, symbolName, superRoute, twinWriter =>
                WriteWrapperFunction(twinWriter, superRoute.EntryPoint,
                    $"_sbw_init_{EmitterUtility.DeterministicHash8(superRoute.EntryPoint)}",
                    $"{superRoute.Callee(string.Empty)}({bridgeArgs})",
                    silgenTarget != null ? bridgeReconstructionLines : reconstructionLines));
        }

        void WriteWrapperFunction(SwiftWriter swiftWriter, string symbolName, string swiftFuncName, string callExpr,
            List<string> reconstructionLines)
        {
            // Emit the @_cdecl function
            swiftWriter.WriteLine();
            swiftWriter.WriteLines($$"""
                // Constructor @_cdecl wrapper for {{moduleQualifiedSwiftName}}.
                // Routes constructor through C calling convention to avoid CallConvSwift crash on NativeAOT.
                """);

            // Add @MainActor annotation when the init is @MainActor-isolated — whether the isolation
            // comes from the parent type OR from the init member itself (a @MainActor init on a
            // non-isolated type). Without this, calling a @MainActor init from a non-isolated @_cdecl
            // function causes a Swift 6 compile error. Safe for synchronous functions (no runtime
            // dispatch). Uses the shared oracle so member-level isolation is not dropped.
            WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, symbolName,
                needsMainActor: WrapperValidation.NeedsMainActorAnnotation(
                    parentTypeDecl, env.MethodDecl.IsMainActorIsolated, env.MethodDecl.IsNonisolated),
                availabilityAnnotations: WrapperEmitterHelpers.MergeAvailability(env.MethodDecl.AvailabilityAnnotations, parentTypeDecl));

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

            // For generic parent types: reconstruct metatype from metadata pointer
            // _metadata0 is T.self, not GenericClass<T>.self — call the parent type's metadata accessor
            // via dlsym to convert T.self → GenericClass<T>.self before protocol dispatch.
            if (isGenericClassParent && protocolName != null && metaHelperName != null)
            {
                var metaArgsList = Enumerable.Range(0, parentTypeDecl!.GenericParameters.Count).Select(i => $"_metadata{i}");
                // Include PWT arguments for constrained generic types (resolvable + descriptor-based dynamic)
                var pwtArgsList = Enumerable.Range(0, MetatypeHelperEmitter.GetTotalPwtParameterCount(parentTypeDecl, env.TypeDatabase)).Select(i => $"_pwt{i}");
                var metaArgs = string.Join(", ", metaArgsList.Concat(pwtArgsList));
                swiftWriter.WriteLine($"let parentMeta = {metaHelperName}({metaArgs})");
                swiftWriter.WriteLine($"let initType = Swift.unsafeBitCast(parentMeta, to: Any.Type.self) as! any {protocolName}.Type");
            }

            // Emit the body based on constructor type
            if (isGenericClassParent && protocolName != null)
            {
                // Generic parent class: use protocol metatype dispatch
                EmitGenericClassBody(swiftWriter, callExpr, isFailable, throws);
            }
            else if (throws && isClass && !isFailable)
            {
                // Throwing class constructor
                EmitThrowingClassBody(swiftWriter, callExpr);
            }
            else if (throws && isFailableClass)
            {
                // Failable + throwing class constructor
                EmitFailableThrowingClassBody(swiftWriter, callExpr);
            }
            else if (throws && !isClass)
            {
                // Throwing struct constructor
                EmitThrowingStructBody(swiftWriter, callExpr, moduleQualifiedSwiftName, isFailable, parentTypeDecl);
            }
            else if (isFailableClass)
            {
                // Failable class constructor (non-throwing)
                swiftWriter.WriteLine($"guard let result = {callExpr} else {{ return nil }}");
                swiftWriter.WriteLine("return Swift.Unmanaged.passRetained(result).toOpaque()");
            }
            else if (isClass)
            {
                // Non-failable, non-throwing class constructor
                swiftWriter.WriteLine($"let result = {callExpr}");
                swiftWriter.WriteLine("return Swift.Unmanaged.passRetained(result).toOpaque()");
            }
            else if (isFailableStruct)
            {
                // Failable struct constructor (non-throwing)
                // Note: tag fixup not applied here — resultPtr contains Optional<T> (not T),
                // so field offsets from MemoryLayout<T> don't directly apply. The Optional<T>
                // wrapper adds its own tag byte at the end. If a failable struct init has
                // Optional<BlittablePrimitive> fields that get corrupted, this path needs
                // a fixup variant that accounts for the Optional<T> payload offset.
                swiftWriter.WriteLine($"let result: {moduleQualifiedSwiftName}? = {callExpr}");
                swiftWriter.WriteLine($"resultPtr.assumingMemoryBound(to: Swift.Optional<{moduleQualifiedSwiftName}>.self).initialize(to: result)");
            }
            else
            {
                // Non-failable, non-throwing struct constructor
                swiftWriter.WriteLine($"let result = {callExpr}");
                swiftWriter.WriteLine($"resultPtr.assumingMemoryBound(to: {moduleQualifiedSwiftName}.self).initialize(to: result)");
                // Fix Optional<BlittablePrimitive> tag bytes after initialize(to:).
                // Mono's initializeMemory/initialize(to:) can corrupt the tag byte for Optional<Int32> etc.
                // inside frozen structs, reading None as Some(0). Write correct tag bytes explicitly.
                EmitOptionalBlittableTagFixup(swiftWriter, parentTypeDecl, moduleQualifiedSwiftName);
            }

            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
        }
    }

    /// <summary>
    /// Emits the module-level pieces an async closure adapter needs (the bridge preamble, the
    /// closure-context box helper, the per-result continuation box) and appends the handoff and the
    /// adapter to <paramref name="adapterLines"/>, which the wrapper writes before the initializer call.
    /// The handoff's owner box keeps the C# context alive for as long as the adapter is — so a closure
    /// the initializer stores keeps working after the wrapper returns, and one it drops frees its
    /// context when it is released.
    /// </summary>
    private static void EmitAsyncClosureAdapter(
        SwiftWriter swiftWriter, ModuleEmissionContext ctx, MethodEnvironment env,
        string paramName, ClosureTypeSpec closureSpec, List<string> adapterLines)
    {
        var moduleName = env.MethodDecl.ModuleDecl?.Name ?? (env.ParentDecl as TypeDecl)!.SwiftTypeName.Module;
        var swiftReturnType = SwiftTypeNameHelper.GetSwiftTypeName(closureSpec.ReturnType);
        ClosureEmitter.EmitAsyncClosureBridgePreambleIfNeeded(swiftWriter, ctx);
        ClosureContextHelperEmitter.EmitIfNeeded(swiftWriter, ctx);
        ClosureEmitter.EmitAsyncClosureBoxIfNeeded(swiftWriter, moduleName, swiftReturnType, ctx, isThrowing: closureSpec.Throws);
        adapterLines.Add(ClosureEmitter.BuildAsyncClosureHandoffInit(paramName));
        var adapter = ClosureEmitter.BuildAsyncClosureAdapter(
            paramName, moduleName, swiftReturnType,
            ClosureEmitter.BuildAsyncClosureArgInfos(closureSpec, env.ClosureHandler),
            indent: "", isThrowing: closureSpec.Throws);
        adapterLines.AddRange(adapter.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'));
    }

    /// <summary>
    /// Emits a private Swift helper function that calls the metadata accessor for a generic parent
    /// type via dlsym. Delegates to <see cref="MetatypeHelperEmitter.EmitMetadataAccessorHelperIfNeeded"/>.
    /// Uses resolvable PWT count to match what the C# P/Invoke side passes for the non-GSF
    /// constructor path (concrete-params on generic class parents). The GSF path uses
    /// <see cref="EmitMetadataAccessorHelperIfNeededForGsf"/> which threads PAT/Self-requirement
    /// conformances via the dynamic-PWT runtime path.
    /// </summary>
    internal static string EmitMetadataAccessorHelperIfNeeded(
        SwiftWriter swiftWriter,
        TypeDecl parentTypeDecl,
        ModuleEmissionContext ctx,
        ITypeDatabase typeDatabase)
    {
        int pwtCount = MetatypeHelperEmitter.GetResolvablePwtParameterCount(parentTypeDecl, typeDatabase);
        return MetatypeHelperEmitter.EmitMetadataAccessorHelperIfNeeded(swiftWriter, parentTypeDecl, ctx, pwtCount);
    }

    /// <summary>
    /// GSF cdecl-constructor variant: emits a helper sized for resolvable + dynamic-PWT
    /// conformances. Matches the slot count threaded by the C# call site via
    /// <c>PInvokeHelperContext.PwtEntries</c> (resolvable) plus
    /// <c>{HelperClass}.Get{Proto}PWT(metadata).Handle</c> for PAT/Self-requirement
    /// conformances with a captured protocol-descriptor symbol. The dedup key in the
    /// shared helper differentiates the GSF (total) variant from the non-GSF (resolvable)
    /// variant by PWT count.
    /// </summary>
    internal static string EmitMetadataAccessorHelperIfNeededForGsf(
        SwiftWriter swiftWriter,
        TypeDecl parentTypeDecl,
        ModuleEmissionContext ctx,
        ITypeDatabase typeDatabase)
    {
        int pwtCount = MetatypeHelperEmitter.GetTotalPwtParameterCount(parentTypeDecl, typeDatabase);
        return MetatypeHelperEmitter.EmitMetadataAccessorHelperIfNeeded(swiftWriter, parentTypeDecl, ctx, pwtCount);
    }


    // ═══════════════════════════════════════════════════════════════════════
    // Generic parent type support — protocol-based type erasure for constructors
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Returns true when a constructor on a generic parent type can be wrapped.
    /// Delegates to <see cref="GenericDispatchEmitter.CanEmitGenericDispatch"/>.
    /// </summary>
    internal static bool CanEmitGenericConstructorWrapper(MethodEnvironment env, TypeDecl parentTypeDecl)
        => GenericDispatchEmitter.CanEmitGenericDispatch(env, parentTypeDecl, GenericDispatchKind.Constructor);

    /// <summary>
    /// Returns true when a constructor needs the generic static factory approach.
    /// Delegates to <see cref="GenericDispatchEmitter.NeedsStaticDispatch"/>.
    /// </summary>
    internal static bool NeedsGenericStaticFactory(MethodEnvironment env, TypeDecl parentTypeDecl)
        => GenericDispatchEmitter.NeedsStaticDispatch(env, parentTypeDecl, GenericDispatchKind.Constructor);

    /// <summary>
    /// Emits protocol declaration and conformance for a constructor on a generic class type.
    /// Uses AnyObject constraint so protocol existential metatype dispatch works for class inits.
    /// Delegates to <see cref="GenericProtocolEmitter"/> for the shared protocol+conformance pattern.
    ///
    /// A gate-reduced overload omits trailing defaulted parameters, and Swift never fills a default
    /// when matching a protocol requirement, so the declared init cannot witness a reduced
    /// <c>init(...)</c> requirement. That case declares a static factory requirement instead,
    /// implemented in the conformance by calling the declared init with the kept arguments;
    /// <paramref name="forwardingFactoryName"/> names it for the call site (null otherwise).
    /// </summary>
    private static string EmitConstructorProtocolAndConformance(
        SwiftWriter swiftWriter, MethodDecl methodDecl, string symbolName,
        string moduleQualifiedName, bool isFailable, bool throws,
        TypeDecl parentTypeDecl, out string? forwardingFactoryName)
    {
        var extensionAvailability = WrapperEmitterHelpers.MergeAvailability(
            methodDecl.AvailabilityAnnotations, parentTypeDecl);
        var originAnchor = FragmentOwners.ForDeclWrapper(methodDecl).Artifact;

        if (!methodDecl.IsGateReducedOverload)
        {
            forwardingFactoryName = null;
            var memberDecl = GenericProtocolEmitter.BuildConstructorMemberDeclaration(
                methodDecl, methodDecl.ModuleDecl!, isFailable, throws);
            return GenericProtocolEmitter.EmitProtocolAndConformance(
                swiftWriter, "CI", symbolName, memberDecl, moduleQualifiedName,
                originAnchor: originAnchor,
                protocolConstraint: "Swift.AnyObject",
                extensionAvailability: extensionAvailability);
        }

        forwardingFactoryName = $"_sbw_forward_{EmitterUtility.DeterministicHash8(symbolName)}";
        var parameters = GenericProtocolEmitter.GetConstructorRequirementParameters(methodDecl);
        var signature = string.Join(", ", parameters.Select(p => $"{p.Label} {p.Binding}: {p.SwiftType}"));
        var arguments = string.Join(", ", parameters.Select(p => p.Label == "_" ? p.Binding : $"{p.Label}: {p.Binding}"));
        var factorySignature =
            $"static func {forwardingFactoryName}({signature}){(throws ? " throws" : "")} -> Swift.AnyObject{(isFailable ? "?" : "")}";
        // `Self.init` rather than the module-qualified type name: inside the extension the
        // qualified generic name does not pick up the extended type's generic arguments. Only
        // final classes reach this path, so `Self` needs no `required` init.
        var conformanceBody = new List<string>
        {
            $"{factorySignature} {{",
            $"    return {(throws ? "try " : "")}Self.init({arguments})",
            "}",
        };
        return GenericProtocolEmitter.EmitProtocolAndConformance(
            swiftWriter, "CI", symbolName, factorySignature, moduleQualifiedName,
            originAnchor: originAnchor,
            protocolConstraint: "Swift.AnyObject",
            extensionAvailability: extensionAvailability,
            conformanceBody: conformanceBody);
    }

    /// <summary>
    /// Emits the body of a generic parent class constructor wrapper using protocol metatype dispatch.
    /// The metatype reconstruction (let anyType / let initType) is already emitted before this call.
    /// The result is a protocol existential, so it needs 'as AnyObject' for Unmanaged.passRetained().
    /// Only class types reach here (structs are excluded by CanEmitGenericConstructorWrapper).
    /// </summary>
    private static void EmitGenericClassBody(SwiftWriter sw, string callExpr, bool isFailable, bool throws)
    {
        if (throws)
            ThrowingWrapperErrorContractEmitter.EmitInitialization(sw);

        if (throws && isFailable)
        {
            sw.WriteLines($$"""
                do {
                    guard let result = try {{callExpr}} else { return nil }
                    return Swift.Unmanaged.passRetained(result as Swift.AnyObject).toOpaque()
                } catch {
                    errorOut.pointee = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()
                    return nil
                }
                """);
        }
        else if (throws)
        {
            sw.WriteLines($$"""
                do {
                    let result = try {{callExpr}}
                    return Swift.Unmanaged.passRetained(result as Swift.AnyObject).toOpaque()
                } catch {
                    errorOut.pointee = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()
                    return Swift.UnsafeMutableRawPointer(bitPattern: 1)!
                }
                """);
        }
        else if (isFailable)
        {
            sw.WriteLines($$"""
                guard let result = {{callExpr}} else { return nil }
                return Swift.Unmanaged.passRetained(result as Swift.AnyObject).toOpaque()
                """);
        }
        else
        {
            sw.WriteLines($$"""
                let result = {{callExpr}}
                return Swift.Unmanaged.passRetained(result as Swift.AnyObject).toOpaque()
                """);
        }
    }

    /// <summary>
    /// Emits the body of a throwing class constructor wrapper.
    /// </summary>
    private static void EmitThrowingClassBody(SwiftWriter sw, string callExpr)
    {
        ThrowingWrapperErrorContractEmitter.EmitInitialization(sw);
        sw.WriteLines($$"""
            do {
                let result = try {{callExpr}}
                return Swift.Unmanaged.passRetained(result).toOpaque()
            } catch {
                errorOut.pointee = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()
                return Swift.UnsafeMutableRawPointer(bitPattern: 1)!
            }
            """);
    }

    /// <summary>
    /// Emits the body of a failable+throwing class constructor wrapper.
    /// </summary>
    private static void EmitFailableThrowingClassBody(SwiftWriter sw, string callExpr)
    {
        ThrowingWrapperErrorContractEmitter.EmitInitialization(sw);
        sw.WriteLines($$"""
            do {
                guard let result = try {{callExpr}} else { return nil }
                return Swift.Unmanaged.passRetained(result).toOpaque()
            } catch {
                errorOut.pointee = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()
                return nil
            }
            """);
    }

    /// <summary>
    /// Emits the body of a throwing struct constructor wrapper.
    /// </summary>
    private static void EmitThrowingStructBody(SwiftWriter sw, string callExpr, string swiftTypeName, bool isFailable, TypeDecl? parentTypeDecl = null)
    {
        ThrowingWrapperErrorContractEmitter.EmitInitialization(sw);
        if (isFailable)
        {
            sw.WriteLines($$"""
                do {
                    let result: {{swiftTypeName}}? = try {{callExpr}}
                    resultPtr.assumingMemoryBound(to: Swift.Optional<{{swiftTypeName}}>.self).initialize(to: result)
                } catch {
                    errorOut.pointee = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()
                }
                """);
        }
        else
        {
            sw.WriteLine("do {");
            sw.Indent++;
            sw.WriteLine($"let result = try {callExpr}");
            sw.WriteLine($"resultPtr.assumingMemoryBound(to: {swiftTypeName}.self).initialize(to: result)");
            // Fix Optional<BlittablePrimitive> tag bytes after initialize(to:).
            EmitOptionalBlittableTagFixup(sw, parentTypeDecl, swiftTypeName);
            sw.Indent--;
            sw.WriteLines($$"""
                } catch {
                    errorOut.pointee = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()
                }
                """);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Generic static factory — protocol-based type erasure for constructors with T params
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Emits a @_cdecl constructor wrapper for generic types where T appears in the constructor
    /// parameters. Uses protocol-based type erasure with a static factory method:
    /// 1. Defines a protocol with a static factory method (UnsafeRawPointer params for T positions)
    /// 2. Extends the generic type to unconditionally conform to the protocol
    /// 3. The @_cdecl wrapper receives metadata, casts to protocol type, calls static factory
    ///
    /// This approach works for both generic struct and generic class constructors.
    /// </summary>
    private static void EmitGenericStaticFactoryConstructor(
        SwiftWriter swiftWriter,
        MethodEnvironment env,
        ModuleEmissionContext ctx,
        string symbolName,
        TypeDecl parentTypeDecl,
        string moduleQualifiedSwiftName,
        bool isClass,
        bool isFailable,
        bool throws)
    {
        var methodDecl = env.MethodDecl;
        var keptArgs = methodDecl.CSSignature.Skip(1).ToList();
        var genericParamNames = parentTypeDecl.GenericParameters
            .Select(p => p.TypeName)
            .ToHashSet();

        // Map ABI generic param names (τ_0_0) to sugared source names (T, Element, etc.)
        var abiToSugaredName = WrapperValidation.GetAbiToSugaredNameMap(parentTypeDecl);

        var protocolName = $"_SBW_GSF_{EmitterUtility.DeterministicHash8(symbolName)}";

        // Build the protocol's static factory method parameters.
        // T-typed params become UnsafeRawPointer; concrete params keep their Swift types.
        var protocolParams = new List<string>();
        var extensionBodyLines = new List<string>();
        var initCallArgs = new List<string>();
        var cdeclParams = new List<string>();
        var cdeclCallArgs = new List<string>();

        // Struct constructors need a resultPtr for the output.
        // Class constructors return UnsafeMutableRawPointer.
        if (!isClass)
        {
            cdeclParams.Add("_ resultPtr: Swift.UnsafeMutableRawPointer");
        }
        if (throws)
        {
            cdeclParams.Add("_ errorOut: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>");
            protocolParams.Add("errorOut: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>");
            cdeclCallArgs.Add("errorOut: errorOut");
        }

        int argIndex = 0;
        // Sibling bindings so a reserved-name escape also dodges a sibling user param.
        var siblings = CdeclParamMapper.CollectSiblingBindingNames(keptArgs);
        for (int i = 0; i < keptArgs.Count; i++)
        {
            var arg = keptArgs[i];
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                continue;
            if (arg.SwiftTypeSpec.IsEmptyTuple)
                continue;

            var label = !string.IsNullOrEmpty(arg.PrivateName) ? arg.PrivateName : arg.Name;
            if (label == "_")
                label = $"arg{argIndex}";
            // Keyword rename + sanitize + reserved/sibling escape (canonical helper). The external
            // label is argLabel below, so this rename is source-local and safe.
            label = CdeclParamMapper.BuildSwiftBindingName(label, siblings);

            // Bare external label ("_" for unlabeled). The shared recovery keeps a label that
            // genuinely begins with '_' (e.g. _self) intact.
            var argLabel = arg.Name switch
            {
                var n when SwiftBuilder.IsAutoGeneratedArgName(n) => "_",
                "_" => "_",
                var n when string.IsNullOrEmpty(n) => "_",
                _ => NameProvider.RecoverSwiftArgumentLabel(arg)
            };

            // When argLabel == label, Swift syntax is just "label:" (no redundant duplicate)
            var paramPrefix = (argLabel == label) ? label : $"{argLabel} {label}";

            if (WrapperValidation.TypeSpecReferencesGenericParam(arg.SwiftTypeSpec, genericParamNames))
            {
                // T-typed param → UnsafeRawPointer in protocol, reconstructed in extension body
                protocolParams.Add($"{paramPrefix}: Swift.UnsafeRawPointer");
                cdeclParams.Add($"_ {label}: Swift.UnsafeRawPointer");
                cdeclCallArgs.Add($"{(argLabel == "_" ? "" : argLabel + ": ")}{label}");

                // In the extension body, reconstruct T from UnsafeRawPointer
                // Use sugared source names (T, Element) instead of ABI names (τ_0_0)
                var swiftType = WrapperValidation.RenderSwiftTypeSpecWithSugaredNames(arg.SwiftTypeSpec, abiToSugaredName);
                if (GenericDispatchEmitter.IsKeyPathFamilyOfParentGeneric(arg.SwiftTypeSpec, genericParamNames))
                {
                    // KeyPath family is always a Swift class — the C# marshalling site
                    // passes the class reference itself (DangerousGetHandle / SafeHandlePin.Handle),
                    // not a pointer-to-class-ref. assumingMemoryBound(to:).pointee would
                    // re-load through the address (returning the class metadata pointer);
                    // Unmanaged.fromOpaque interprets the value as the class reference directly.
                    extensionBodyLines.Add($"let {label}Val = Swift.Unmanaged<{swiftType}>.fromOpaque({label}).takeUnretainedValue()");
                }
                else if (arg.IsInOut)
                {
                    // The C# side passes the caller's slot by reference: bind it mutably and write
                    // the initializer's mutation back through the same address.
                    extensionBodyLines.Add($"var {label}Val = {label}.assumingMemoryBound(to: {swiftType}.self).pointee");
                    extensionBodyLines.Add($"defer {{ Swift.UnsafeMutableRawPointer(mutating: {label}).assumingMemoryBound(to: {swiftType}.self).pointee = {label}Val }}");
                }
                else
                {
                    extensionBodyLines.Add($"let {label}Val = {label}.assumingMemoryBound(to: {swiftType}.self).pointee");
                }
                initCallArgs.Add($"{(argLabel == "_" ? "" : argLabel + ": ")}{(arg.IsInOut ? "&" : "")}{label}Val");
            }
            else
            {
                // Concrete param → pass through directly. label is already sibling-escaped above;
                // passing siblings keeps Map's internal re-escape sibling-aware (idempotent here).
                var concreteLowering = CdeclParamMapper.Describe(arg, label, env, omitLabels: false,
                    reservedSiblings: siblings, isInout: arg.IsInOut);
                var (cdeclParam, reconstruction, callExpr) =
                    (concreteLowering.CdeclParam, concreteLowering.Reconstruction, concreteLowering.CallArg);
                // For the protocol/extension, render the Swift type module-qualified and
                // existential-aware. This protocol+extension is emitted at file scope where
                // the wrapper imports several modules, so an unqualified nested generic
                // argument can collide across them (e.g., `any SomeProtocol<ModuleA.TypeA, ModuleB.TypeB>`
                // rendered bare as `SomeProtocol<TypeA, TypeB>` makes `TypeB` ambiguous when
                // the same name exists in another imported module). Qualified names are always
                // valid Swift, and the helper restores the `any` keyword for protocol existentials
                // (a bare protocol-with-primary-associated-types name is a Swift 6 error).
                var swiftType = CdeclParamMapper.RenderModuleQualifiedSwiftTypeWithExistentialAny(
                    arg.SwiftTypeSpec, env.TypeDatabase);
                protocolParams.Add($"{paramPrefix}: {(arg.IsInOut ? "inout " : "")}{swiftType}");
                cdeclParams.Add(cdeclParam);

                if (reconstruction != null)
                {
                    // Use CdeclParamMapper's actual call expression — the local-variable suffix
                    // varies (Val vs Opt for Optional<BlittablePrimitive>); hardcoding "Val"
                    // drifts when the mapper picks a different name.
                    cdeclCallArgs.Add(callExpr);
                }
                else
                {
                    cdeclCallArgs.Add($"{(argLabel == "_" ? "" : argLabel + ": ")}{label}");
                }

                initCallArgs.Add($"{(argLabel == "_" ? "" : argLabel + ": ")}{(arg.IsInOut ? "&" : "")}{label}");
            }
            argIndex++;
        }

        // Add metadata parameter(s) to @_cdecl
        for (int i = 0; i < parentTypeDecl.GenericParameters.Count; i++)
        {
            cdeclParams.Add($"_ _metadata{i}: Swift.UnsafeRawPointer");
        }

        // Add PWT parameter(s) for constrained generic types.
        // Includes BOTH resolvable conformances (C# emits via ProtocolWitnessTable.GetOrThrowAuto)
        // AND PAT/Self-requirement conformances with a captured descriptor symbol (C# emits via
        // {HelperClass}.Get{Proto}PWT(metadata).Handle through the dynamic-PWT runtime path).
        // Both classes of slot are declared identically on the Swift side; the difference is
        // only in how the C# call site materializes the IntPtr.
        int gsfPwtCount = MetatypeHelperEmitter.GetTotalPwtParameterCount(parentTypeDecl, env.TypeDatabase);
        for (int pi = 0; pi < gsfPwtCount; pi++)
        {
            cdeclParams.Add($"_ _pwt{pi}: Swift.UnsafeRawPointer");
        }

        // Build protocol factory method signature
        var ctorHash = EmitterUtility.DeterministicHash8(symbolName);
        var factoryMethodName = $"_sbw_create_{ctorHash}";
        string protocolReturnType;
        if (isClass)
            protocolReturnType = throws ? "Swift.UnsafeMutableRawPointer" : "Swift.UnsafeMutableRawPointer";
        else
            protocolReturnType = "";  // Writes to resultPtr

        // For struct types, the factory also needs resultPtr
        if (!isClass)
        {
            protocolParams.Insert(throws ? 1 : 0, "resultPtr: Swift.UnsafeMutableRawPointer");
            cdeclCallArgs.Insert(throws ? 1 : 0, "resultPtr: resultPtr");
        }

        var protocolParamString = string.Join(", ", protocolParams);
        var throwsClause = throws ? " throws" : "";
        var failableQ = isFailable ? "?" : "";

        // Compute availability up-front so the protocol, conformance extension, and @_cdecl
        // wrapper all share the same floor. The protocol's static method signature can name
        // availability-gated types (e.g. SpatialForceFalloff at iOS 18+); without the matching
        // @available on the protocol, Swift rejects the signature when the deployment target
        // is older than the referenced API.
        var extensionAvailability = WrapperEmitterHelpers.MergeAvailability(
            env.MethodDecl.AvailabilityAnnotations, parentTypeDecl);
        var extensionAvailPrefix = WrapperEmitterHelpers.BuildAvailabilityHeredocPrefix(
            extensionAvailability, "");

        // The dispatch protocol + conformance extension carry no @_cdecl symbol, so a wrapper-compile
        // failure inside either would tile to the coarse module scope. The anchor — led ahead of any
        // availability prefix so the head stays byte-identical — pins both symbol-less blocks to the
        // constructor that owns them, and the post-processor strips it with the block it names.
        var originAnchor = OriginAnchorEmitter.LineForWrapper(env.MethodDecl);

        // Emit protocol declaration
        swiftWriter.WriteLine();
        string protocolMethodDecl;
        if (isClass)
        {
            protocolMethodDecl = $"static func {factoryMethodName}({protocolParamString}){throwsClause} -> Swift.UnsafeMutableRawPointer{(isFailable ? "?" : "")}";
        }
        else
        {
            protocolMethodDecl = $"static func {factoryMethodName}({protocolParamString}){throwsClause}";
        }

        // A ~Copyable parent can only conform to a protocol that suppresses Copyable, and its value
        // cannot go through `initializeMemory(as:repeating:count:)`, which copies — it is moved in.
        bool isNonCopyable = !isClass && WrapperValidation.IsNonCopyableStructParent(parentTypeDecl);
        var protocolInheritance = WrapperEmitterHelpers.DispatchProtocolCopyability(parentTypeDecl);

        swiftWriter.WriteLines($$"""
            {{originAnchor}}
            {{extensionAvailPrefix}}private protocol {{protocolName}}{{protocolInheritance}} {
                {{protocolMethodDecl}}
            }
            """);

        // Build the extension body: call the real init, handle result
        var initCallArgString = string.Join(", ", initCallArgs);

        var extensionLines = new List<string>();
        extensionLines.AddRange(extensionBodyLines);

        if (isClass)
        {
            // Use concrete type name instead of Self for class constructors.
            // Swift requires `required init` for `Self(...)` in protocol extensions,
            // but we can't add `required` to the original type. Using the concrete
            // module-qualified name avoids this requirement.
            //
            // For generic parents, spell the sugared generic params explicitly
            // (`Foo<T>`). Swift can't always infer the parameters from init args —
            // notably no-arg inits on non-final generic classes — and the extension's
            // generic context puts the sugared param names in scope. A type nested in a
            // generic type carries each level's parameters on that level's segment
            // (`Outer<T>.Inner<U>`).
            var ctorType = parentTypeDecl.GenericParameters.Count > 0
                ? RenderOpenGenericTypeReference(parentTypeDecl)
                : moduleQualifiedSwiftName;
            if (throws && isFailable)
            {
                extensionLines.Add($"guard let result = try {ctorType}({initCallArgString}) else {{ return nil }}");
                extensionLines.Add("return Swift.Unmanaged.passRetained(result as Swift.AnyObject).toOpaque()");
            }
            else if (throws)
            {
                extensionLines.Add($"let result = try {ctorType}({initCallArgString})");
                extensionLines.Add("return Swift.Unmanaged.passRetained(result as Swift.AnyObject).toOpaque()");
            }
            else if (isFailable)
            {
                extensionLines.Add($"guard let result = {ctorType}({initCallArgString}) else {{ return nil }}");
                extensionLines.Add("return Swift.Unmanaged.passRetained(result as Swift.AnyObject).toOpaque()");
            }
            else
            {
                extensionLines.Add($"let result = {ctorType}({initCallArgString})");
                extensionLines.Add("return Swift.Unmanaged.passRetained(result as Swift.AnyObject).toOpaque()");
            }
        }
        else
        {
            // Struct: write to resultPtr via initializeMemory(as:repeating:count:).
            // For non-bitwise-copyable
            // structs (those with class fields), initializeMemory properly handles ARC
            // retain/release on unbound NativeMemory.Alloc'd buffers. The cross-host fault
            // (doc 14 hypothesis 3) is in metadata-resolution, not reconstruction shape, so
            // we keep this ARC-safe form here.
            var resultType = isFailable ? "Swift.Optional<Self>" : "Self";
            var tryPrefix = throws ? "try " : "";
            extensionLines.Add(isFailable
                ? $"let result: Self? = {tryPrefix}Self({initCallArgString})"
                : $"let result = {tryPrefix}Self({initCallArgString})");
            extensionLines.Add(isNonCopyable
                ? $"resultPtr.assumingMemoryBound(to: {resultType}.self).initialize(to: result)"
                : $"resultPtr.initializeMemory(as: {resultType}.self, repeating: result, count: 1)");
        }

        // Build extension implementation
        var extensionBody = string.Join("\n        ", extensionLines);

        // When the constructor itself constrains the parent's generic param — via a same-type
        // requirement (e.g. SampledAnimation.init(jointNames:) requires Value == JointTransforms)
        // OR a stricter conformance requirement (e.g. MusicCatalogResourceRequest.init() requires
        // MusicItemType : MusicCatalogTopLevelResourceRequesting) — the conformance extension must
        // inherit that constraint. Without it, Self(…) inside the factory body fails Swift
        // type-checking because the unconstrained extension can't see the specialized init.
        var extensionWhereClause = WrapperEmitterHelpers.BuildParentSameTypeExtensionWhere(
            env.MethodDecl, parentTypeDecl, includeConformanceConstraints: true);

        swiftWriter.WriteLines($$"""
            {{originAnchor}}
            {{extensionAvailPrefix}}extension {{moduleQualifiedSwiftName}}: {{protocolName}}{{extensionWhereClause}} {
                static func {{factoryMethodName}}({{protocolParamString}}){{throwsClause}}{{(isClass ? $" -> Swift.UnsafeMutableRawPointer{(isFailable ? "?" : "")}" : "")}} {
                    {{extensionBody}}
                }
            }
            """);

        // Emit metadata accessor helper at module scope (before @_cdecl wrapper).
        // GSF path uses the total-count variant so PAT/Self-requirement conformances
        // with descriptor symbols get an explicit PWT slot in the helper signature
        // (matching the @_cdecl wrapper's _pwtN declarations above).
        var gsfHelperName = EmitMetadataAccessorHelperIfNeededForGsf(swiftWriter, parentTypeDecl, ctx, env.TypeDatabase);

        // Emit @_cdecl wrapper
        var cdeclParamString = string.Join(", ", cdeclParams);
        var swiftFuncName = $"_sbw_init_{EmitterUtility.DeterministicHash8(symbolName)}";

        string cdeclReturnClause;
        if (isClass && !isFailable)
            cdeclReturnClause = " -> Swift.UnsafeMutableRawPointer";
        else if (isClass && isFailable)
            cdeclReturnClause = " -> Swift.UnsafeMutableRawPointer?";
        else
            cdeclReturnClause = "";

        swiftWriter.WriteLine();
        swiftWriter.WriteLines($$"""
            // Constructor @_cdecl wrapper for {{moduleQualifiedSwiftName}} (generic static factory).
            // Routes through protocol-based type erasure to avoid CallConvSwift crash.
            """);

        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, symbolName,
            needsMainActor: WrapperValidation.NeedsMainActorAnnotation(
                parentTypeDecl, env.MethodDecl.IsMainActorIsolated, env.MethodDecl.IsNonisolated),
            availabilityAnnotations: WrapperEmitterHelpers.MergeAvailability(env.MethodDecl.AvailabilityAnnotations, parentTypeDecl));

        swiftWriter.WriteLine($"public func {swiftFuncName}({cdeclParamString}){cdeclReturnClause} {{");
        swiftWriter.Indent++;

        // Emit parameter reconstruction for concrete params
        // (The @_cdecl receives C types; reconstruct to Swift types before calling protocol method).
        // Siblings MUST mirror the param-declaration loop above (CollectSiblingBindingNames(keptArgs))
        // so the reconstruction binding names match the @_cdecl param names exactly — a divergent
        // escape here would read a `{label}Val` from a parameter that was declared under a different
        // sibling-escaped name.
        var reconSiblings = CdeclParamMapper.CollectSiblingBindingNames(keptArgs);
        for (int i = 0; i < keptArgs.Count; i++)
        {
            var arg = keptArgs[i];
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                continue;
            if (arg.SwiftTypeSpec.IsEmptyTuple)
                continue;
            if (WrapperValidation.TypeSpecReferencesGenericParam(arg.SwiftTypeSpec, genericParamNames))
                continue; // T-typed params are already UnsafeRawPointer, passed through to protocol

            var label = !string.IsNullOrEmpty(arg.PrivateName) ? arg.PrivateName : arg.Name;
            if (label == "_") label = $"arg{i}";
            if (NameProvider.IsSwiftKeyword(label)) label = $"{label}Param";
            label = SwiftBuilder.SanitizeIdentifier(label);

            var lowering = CdeclParamMapper.Describe(arg, label, env, omitLabels: false,
                reservedSiblings: reconSiblings, isInout: arg.IsInOut);
            if (lowering.Reconstruction != null)
                swiftWriter.WriteLine(lowering.Reconstruction);
            if (lowering.WriteBack != null)
                swiftWriter.WriteLine($"defer {{ {lowering.WriteBack} }}");
        }

        // Metatype dispatch — convert T.self → ParentType<T>.self via metadata accessor.
        // Pass ALL declared PWT slots (resolvable + descriptor-based dynamic) so the call
        // site matches the @_cdecl wrapper's _pwtN signature exactly.
        var gsfMetaArgsList = Enumerable.Range(0, parentTypeDecl.GenericParameters.Count).Select(i => $"_metadata{i}");
        var gsfPwtArgsList = Enumerable.Range(0, MetatypeHelperEmitter.GetTotalPwtParameterCount(parentTypeDecl, env.TypeDatabase)).Select(i => $"_pwt{i}");
        var gsfMetaArgs = string.Join(", ", gsfMetaArgsList.Concat(gsfPwtArgsList));
        swiftWriter.WriteLine($"let parentMeta = {gsfHelperName}({gsfMetaArgs})");
        swiftWriter.WriteLine("let metatype = Swift.unsafeBitCast(parentMeta, to: Any.Type.self) as! any _SBW_GSF_" +
            EmitterUtility.DeterministicHash8(symbolName) + ".Type");

        // Call the protocol static factory
        var cdeclCallArgString = string.Join(", ", cdeclCallArgs);

        if (throws)
        {
            ThrowingWrapperErrorContractEmitter.EmitInitialization(swiftWriter);
            swiftWriter.WriteLine("do {");
            swiftWriter.Indent++;

            if (isClass)
            {
                if (isFailable)
                {
                    swiftWriter.WriteLine($"return try metatype.{factoryMethodName}({cdeclCallArgString})");
                }
                else
                {
                    swiftWriter.WriteLine($"return try metatype.{factoryMethodName}({cdeclCallArgString})");
                }
            }
            else
            {
                swiftWriter.WriteLine($"try metatype.{factoryMethodName}({cdeclCallArgString})");
            }

            swiftWriter.Indent--;
            swiftWriter.WriteLines("""
                } catch {
                    errorOut.pointee = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()
                """);
            if (isClass)
            {
                swiftWriter.WriteLine(isFailable ? "    return nil" : "    return Swift.UnsafeMutableRawPointer(bitPattern: 1)!");
            }
            swiftWriter.WriteLine("}");
        }
        else if (isClass)
        {
            swiftWriter.WriteLine($"return metatype.{factoryMethodName}({cdeclCallArgString})");
        }
        else
        {
            swiftWriter.WriteLine($"metatype.{factoryMethodName}({cdeclCallArgString})");
        }

        swiftWriter.Indent--;
        swiftWriter.WriteLine("}");
    }

    // ==================== Optional<BlittablePrimitive> Tag Fixup ====================

    /// <summary>
    /// Returns the list of stored properties on a struct that are Optional&lt;BlittablePrimitive&gt;.
    /// These properties have tag bytes that can be corrupted by Mono's initialize(to:)/initializeMemory
    /// when the full struct is written at once.
    /// </summary>
    internal static List<(string propertyName, string innerTypeName, string tagOffset)> GetOptionalBlittablePrimitiveProperties(TypeDecl? parentTypeDecl)
    {
        var result = new List<(string propertyName, string innerTypeName, string tagOffset)>();
        if (parentTypeDecl == null) return result;

        foreach (var prop in parentTypeDecl.Properties)
        {
            // A `static` stored optional lives in type metadata, not the instance — it has no valid
            // `\Type.prop` instance keypath, so a MemoryLayout.offset(of:) tag-fixup over it would emit
            // uncompilable Swift. Only instance stored fields carry an in-struct tag byte to fix up.
            if (!prop.HasStorage || prop.IsStatic) continue;
            if (prop.SwiftTypeSpec is not NamedTypeSpec optSpec) continue;
            if (optSpec.Name != "Swift.Optional" || optSpec.GenericParameters.Count != 1) continue;

            var innerSpec = optSpec.GenericParameters[0];
            if (innerSpec is not NamedTypeSpec innerNamed) continue;
            if (!CdeclParamMapper.IsBlittablePrimitiveSwiftType(innerNamed.Name)) continue;

            var tagOffset = OptionalMarshalClassifier.GetSwiftTagByteOffsetString(innerNamed.Name) ?? "8";
            result.Add((prop.Name, innerNamed.Name, tagOffset));
        }
        return result;
    }

    /// <summary>
    /// Emits Swift code to fix Optional&lt;BlittablePrimitive&gt; tag bytes after a struct has been
    /// written to a result pointer via initialize(to:) or initializeMemory(as:repeating:count:).
    ///
    /// Mono's memory operations can corrupt the tag byte for Optional&lt;Int32&gt; etc. inside frozen
    /// structs — the None discriminator reads as 0 (Some) instead of 1. This fixup uses
    /// MemoryLayout.offset(of:) to find each Optional field and explicitly writes the correct tag byte.
    /// </summary>
    internal static void EmitOptionalBlittableTagFixup(SwiftWriter sw, TypeDecl? parentTypeDecl, string moduleQualifiedSwiftName)
    {
        var optionalFields = GetOptionalBlittablePrimitiveProperties(parentTypeDecl);
        if (optionalFields.Count == 0) return;

        foreach (var (propertyName, _, tagOffset) in optionalFields)
        {
            // Use MemoryLayout<T>.offset(of:) to find the field's byte offset within the struct,
            // then advance by the inner type's size to reach the tag byte.
            // Tag byte: 0 = Some, 1 = None (matches Swift Optional enum layout).
            sw.WriteLine($"if let _fo = Swift.MemoryLayout<{moduleQualifiedSwiftName}>.offset(of: \\{moduleQualifiedSwiftName}.{propertyName}) {{");
            sw.Indent++;
            sw.WriteLine($"resultPtr.advanced(by: _fo + {tagOffset}).assumingMemoryBound(to: Swift.UInt8.self).pointee = result.{propertyName} == nil ? 1 : 0");
            sw.Indent--;
            sw.WriteLine("}");
        }
    }

    // ==================== Optional Tag Helper ====================

    /// <summary>
    /// Gets the @_cdecl symbol name for an Optional tag helper function.
    /// One per type, shared across all failable inits on that type.
    /// </summary>
    /// <param name="typeName">The type's own name, which the symbol spells.</param>
    /// <param name="spellingShared">
    /// Whether another type of the module shares the name (two nested types named <c>Status</c>
    /// would otherwise share the helper, and the second would read its Optional through the first's
    /// layout); see <see cref="TypeScopedWrapperSymbol.IsSpellingShared(TypeDecl)"/>.
    /// </param>
    /// <param name="typePath">The type's path inside its module, which tells sharing types apart;
    /// null when it is <paramref name="typeName"/>.</param>
    public static string GetOptionalTagSymbolName(string moduleName, string typeName, bool spellingShared = false, string? typePath = null)
        => TypeScopedWrapperSymbol.Build("SBW_GetOptionalTag", moduleName, typePath ?? typeName, memberName: null,
            spellingShared: spellingShared, spelledTypeName: typeName);

    /// <summary>The Optional tag helper symbol of <paramref name="typeDecl"/>.</summary>
    internal static string GetOptionalTagSymbolName(TypeDecl typeDecl)
        => GetOptionalTagSymbolName(typeDecl.SwiftTypeName.Module, typeDecl.Name,
            TypeScopedWrapperSymbol.IsSpellingShared(typeDecl), TypeScopedWrapperSymbol.TypePath(typeDecl));

    /// <summary>
    /// Emits a @_cdecl helper function that extracts the Optional tag from a buffer.
    /// Returns 0 (Some) or 1 (None), matching Swift Optional enum tag semantics.
    /// Replaces VWT->GetEnumTag function pointer calls which crash on Mono.
    /// Deduped per type via ModuleEmissionContext.
    /// </summary>
    public static void EmitOptionalTagHelper(
        SwiftWriter swiftWriter,
        MethodEnvironment env,
        ModuleEmissionContext ctx)
    {
        var parentTypeDecl = env.ParentDecl as TypeDecl;
        if (parentTypeDecl == null) return;

        var moduleName = parentTypeDecl.SwiftTypeName.Module;
        var symbolName = GetOptionalTagSymbolName(parentTypeDecl);

        // Singleton helper per (module, type). The fixed `SBW_GetOptionalTag_` prefix
        // is uniquely shaped and cannot alias any method/property/constructor wrapper
        // symbol; the per-kind helper dedup gate is sufficient.
        if (!ctx.TryAddOptionalTagHelperSymbol(symbolName, DeclIdFactory.ForType(parentTypeDecl)))
            return; // Already emitted for this type

        var moduleQualifiedSwiftName = parentTypeDecl.SwiftTypeName.ModuleQualifiedName;
        var funcHash = EmitterUtility.DeterministicHash8(symbolName);

        swiftWriter.WriteLine();
        swiftWriter.WriteLines($$"""
            // Optional tag helper for {{moduleQualifiedSwiftName}}.
            // Returns 0 (Some) or 1 (None) — matches Swift Optional enum tag layout.
            // Avoids VWT->GetEnumTag function pointer call which crashes on Mono.
            @_cdecl("{{symbolName}}")
            """);
        swiftWriter.WriteLine($"public func _sbw_getOptionalTag_{funcHash}(_ ptr: Swift.UnsafeRawPointer) -> Swift.UInt32 {{");
        swiftWriter.Indent++;
        swiftWriter.WriteLine($"let optional = ptr.load(as: Swift.Optional<{moduleQualifiedSwiftName}>.self)");
        swiftWriter.WriteLine("return optional == nil ? 1 : 0");
        swiftWriter.Indent--;
        swiftWriter.WriteLine("}");
    }
}
