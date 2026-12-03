// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CodeDom.Compiler;
using Microsoft.Extensions.Logging;

namespace BindingsGeneration
{
    /// <summary>
    /// Wraps a retained Swift class pointer for async operations.
    /// Used to track self pointers that were explicitly retained via the isa-dispatching
    /// Arc.UnknownObjectRetain before calling async Swift methods. Must be balanced by
    /// Arc.UnknownObjectRelease in the runtime's SwiftAsyncCallHolder.Cleanup after the callback —
    /// a native-only Arc.Release over-releases an @objc:NSObject-rooted self (issue #40).
    /// </summary>
    internal readonly struct RetainedSelfPtr
    {
        public readonly IntPtr Ptr;
        public RetainedSelfPtr(IntPtr ptr) => Ptr = ptr;
    }

    /// <summary>
    /// Factory class for creating instances of ConstructorHandler.
    /// </summary>
    public class ConstructorHandlerFactory : HandlerFactory, IFactory<BaseDecl, IMethodHandler>
    {
        // Tracks which types have had the SwiftOptional metadata accessor P/Invoke emitted (inline path).
        // Prevents duplicate declarations when a type has multiple failable initializers.
        // Instance field scoped to a single generation run (factory is created per Conductor per run).
        private readonly HashSet<string> _emittedOptionalAccessorForTypes = new();

        /// <summary>
        /// Initializes a new instance of the <see cref="ConstructorHandlerFactory"/> class.
        /// </summary>
        /// <param name="loggerFactory">The logger factory instance.</param>
        public ConstructorHandlerFactory(ILoggerFactory loggerFactory) : base(loggerFactory.CreateLogger<ConstructorHandler>())
        {
        }

        /// <summary>
        /// Determines if the factory handles the specified declaration.
        /// </summary>
        /// <param name="decl">The base declaration.</param>
        public bool Handles(BaseDecl decl)
        {
            // Async constructors fall through to MethodHandler for static CreateAsync() factory emission.
            // Failable constructors (init?) are handled here via EmitFailableFactory().
            // Enum initializers come here only from the class projection of a payload enum, which
            // hands over just the initializers it binds this way (EnumHandler.ConstructorPathInitializers).
            return decl is MethodDecl methodDecl && methodDecl.IsConstructor && !methodDecl.IsAsync &&
                   (decl.ParentDecl is StructDecl || decl.ParentDecl is ClassDecl || decl.ParentDecl is EnumDecl);
        }

        /// <summary>
        /// Constructs a new instance of ConstructorHandler.
        /// </summary>
        public IMethodHandler Construct()
        {
            return new ConstructorHandler(_handlerLogger, _emittedOptionalAccessorForTypes);
        }
    }

    /// <summary>
    /// Handler class for constructor declarations.
    /// </summary>
    public class ConstructorHandler : BaseHandler, IMethodHandler
    {
        private readonly HashSet<string> _emittedOptionalAccessorForTypes;

        /// <summary>
        /// Initializes a new instance of the <see cref="ConstructorHandler"/> class.
        /// </summary>
        /// <param name="logger">The logger instance.</param>
        /// <param name="emittedOptionalAccessorForTypes">Shared dedup set from the factory, scoped to one generation run.</param>
        public ConstructorHandler(ILogger logger, HashSet<string> emittedOptionalAccessorForTypes) : base(logger)
        {
            _emittedOptionalAccessorForTypes = emittedOptionalAccessorForTypes;
        }

        /// <inheritdoc/>
        public IEnvironment Marshal(BaseDecl baseDecl, ITypeDatabase typeDatabase)
        {
            if (baseDecl is not MethodDecl methodDecl)
            {
                throw new ArgumentException("The provided decl must be a MethodDecl.", nameof(baseDecl));
            }
            return new MethodEnvironment(methodDecl, typeDatabase);
        }

        /// <inheritdoc/>
        public void Emit(CSharpWriter csWriter, SwiftWriter swiftWriter, IEnvironment env, Conductor conductor, TypeHandlerContext context)
        {
            var methodEnv = (MethodEnvironment)env;
            // Complete the primary artifact before independently owned native-default siblings.
            // Keep the enclosing identity (including accessor ownership and pre-debug signature)
            // so adding child overloads cannot remove this primary from the whole-scope inventory.
            using var primaryCsScope = csWriter.BeginFragment(
                csWriter.Fragments.InnermostOwner ?? FragmentOwners.ForDecl(methodEnv.MethodDecl));
            using var primarySwiftScope = swiftWriter.BeginFragment(
                swiftWriter.Fragments.InnermostOwner ?? FragmentOwners.ForDeclWrapper(methodEnv.MethodDecl));
            // Inject composition collector into existing ExistentialHandler if not already set.
            // Marshal() creates environments without the collector; Emit() has the context.
            // Must inject into the existing handler (not create a new env) because signature-building
            // code references the existing ExistentialHandler — replacing the env wouldn't update
            // the handler that was already used during Marshal().
            if (context.CompositionCollector != null)
                methodEnv.ExistentialHandler.SetCompositionCollector(context.CompositionCollector);

            // Make the emission context available to bypass/bridge emitters that participate
            // in the wrapper-symbol contract (e.g. ExistentialBypassEmitter registers its
            // SBSW_ wrappers via env.EmissionContext). The later assignments at the WrapperEmitter
            // path remain — this one just covers the constructor-bypass branches that fire first.
            methodEnv.EmissionContext = context.GetEmissionContext();

            // Closure-param tombstone (Layer A): see MethodHandler.Emit for design.
            if (methodEnv.MethodDecl.IsClosureParamTombstone)
            {
                ClosureParamTombstoneEmitter.Emit(csWriter, methodEnv);
                methodEnv.MethodDecl.MarkEmitted();
                // Declared, not callable: reported as a skip, never as bound surface.
                ReportCollector.RecordClosureParamTombstone(methodEnv.MethodDecl);
                ReportCollector.RecordClosureTombstoneTypeReferences(methodEnv.MethodDecl);
                return;
            }

            // Register the per-module SBW_CreateError_{module} helper if this constructor has a
            // throwing-closure parameter, BEFORE any leaf Swift-wrapper emitter (constructor
            // cdecl wrapper or optional-pointer/_optbuf) and the C# binding's contract check.
            // See SwiftErrorMintEmitter.EmitForMethodIfNeeded for the full rationale.
            SwiftErrorMintEmitter.EmitForMethodIfNeeded(swiftWriter, methodEnv, context.GetEmissionContext());

            // SWIFTBIND022: The synchronous `new T(...)` projection is unreachable for
            // constructors on @<CustomActor>-isolated parent types. Swift 6 has no synchronous
            // entry into a custom global
            // actor's isolation domain — `<Actor>.shared.assumeIsolated { ... }` enters
            // *instance*-actor isolation, a different domain, so swiftc rejects an @_cdecl
            // wrapper that calls the init. A direct CallConvSwift call to the Swift-native
            // `cfC` allocating init also crashes on device (the actor isolation contract
            // isn't satisfied across the foreign-runtime boundary).
            //
            // The parser instead marks these constructors as IsAsync (see SwiftABIParser
            // actor-isolation block); they reach C# via the async-factory pipeline as
            // `static Task<T> CreateAsync(...)`. The Swift wrapper becomes
            // `Task { let result = try await Type.init(...) }` — the implicit actor hop
            // at the await lands the init on the actor's executor.
            //
            // If we still see a sync constructor on a custom-actor-isolated parent here,
            // the async-rewrite didn't fire (e.g., the parser couldn't tag the type) — fall
            // back to the historical wholesale skip rather than emit a guaranteed-broken
            // sync wrapper. The IsConstructor check is redundant inside ConstructorHandler
            // (the factory already filters to IsConstructor && !IsAsync) but kept explicit
            // so the gate stays correctly scoped if this block is ever lifted into a shared
            // helper or moved alongside the regular MethodHandler path — non-constructor
            // members on isolated types must continue to emit through the standard actor
            // gate in WrapperValidation, not be skipped wholesale.
            if (methodEnv.MethodDecl.IsConstructor &&
                !methodEnv.MethodDecl.IsAsync &&
                !methodEnv.MethodDecl.IsNonisolated &&
                methodEnv.ParentDecl is TypeDecl actorIsolatedParent &&
                actorIsolatedParent.IsCustomActorIsolated)
            {
                _logger.LogWarning(
                    "SWIFTBIND022: Skipping synchronous constructor '{Name}' on '{ParentName}' — the custom " +
                    "global actor isolating this type ('{Isolator}') has no synchronous-entry mechanism we " +
                    "can wrap, and the parser did not tag this constructor as async (so the CreateAsync " +
                    "factory path is unavailable). Construct instances inside Swift and hand them to C#.",
                    methodEnv.MethodDecl.Name,
                    actorIsolatedParent.Name,
                    actorIsolatedParent.CustomActorIsolatorName ?? "<unknown>");
                ReportCollector.RecordMemberSkipped(
                    methodEnv.MethodDecl,
                    SkipReason.ActorIsolatedConstructor,
                    $"Constructor on custom-global-actor-isolated type '{actorIsolatedParent.Name}' " +
                    $"skipped: actor '{actorIsolatedParent.CustomActorIsolatorName ?? "<unknown>"}' " +
                    "has no synchronous-entry mechanism for foreign runtimes.");
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name,
                    BindingItemKind.Method, SkipReason.ActorIsolatedConstructor,
                    $"parent type '{actorIsolatedParent.Name}' is isolated to a custom global actor (SWIFTBIND022)",
                    containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            // Phases 3-6 (thunk closure, protocol constraints, bound generic skip gates,
            // generic constructor own params) are now in MemberValidationPipeline.
            // Only existential type argument accumulation remains here — it feeds
            // bypass/bridge fallback logic that requires emission context.

            bool hasExistentialArg = false;
            string? firstExistentialType = null;

            foreach (var argument in methodEnv.MethodDecl.CSSignature)
            {
                // Containers with supported existential elements go through normal emission:
                // Array<any P>, Dictionary<K, any P>, Optional<any P> all have dedicated handling.
                if (methodEnv.BoundGenericsHandler.HasUnroutedExistentialArgument(argument, out var existentialType))
                {
                    hasExistentialArg = true;
                    firstExistentialType ??= existentialType;
                }
            }

            if (hasExistentialArg)
            {
                // Try to generate a bypass wrapper instead of skipping
                if (ExistentialBypassEmitter.TryEmitConstructorBypass(csWriter, swiftWriter, methodEnv, _logger))
                {
                    methodEnv.MethodDecl.MarkEmitted();
                    ReportCollector.RecordMemberWrapped(
                        BindingItemKind.Method,
                        methodEnv.MethodDecl.Name,
                        methodEnv.MethodDecl.MangledName,
                        methodEnv.MethodDecl.ParentDecl,
                        "ExistentialBypass",
                        $"Existential parameter(s) omitted; Swift defaults used.",
                        emittedName: methodEnv.CSharpMethodName);
                    return;
                }

                // Try constrained existential bridge (e.g., any CameraFrameAnalyzer<CameraFrame, UIEvent>)
                if (ConstrainedExistentialBridge.TryEmitConstructor(csWriter, swiftWriter, methodEnv, _logger, context.GetEmissionContext()))
                {
                    ReportCollector.RecordMemberWrapped(
                        BindingItemKind.Method,
                        methodEnv.MethodDecl.Name,
                        methodEnv.MethodDecl.MangledName,
                        methodEnv.MethodDecl.ParentDecl,
                        "ConstrainedExistentialBridge",
                        "Constrained existential parameter(s) bridged via @_silgen_name wrapper.",
                        emittedName: methodEnv.CSharpMethodName);
                    methodEnv.MethodDecl.MarkEmitted();
                    return;
                }

                if (MethodHandler.TryRefuseAmbiguousSwiftCall(methodEnv, _logger))
                    return;

                // The full constructor is unbindable. When every such parameter is defaulted, a
                // trimmed overload that leaves them to Swift still binds this declaration (the
                // overload emitter refuses any trim that keeps one, and plans every trimmed call
                // against same-named siblings). That is often the only route to the type: a
                // favored `init(_: any P, delegate: (any D)? = nil, …)` beside a disfavored
                // `some P` twin whose concrete specializations the call pin refuses because Swift
                // resolves their calls to this declaration.
                _logger.LogWarning($"Skipping constructor {methodEnv.MethodDecl.Name}: bound generic contains unsupported existential type argument '{firstExistentialType}'.");
                ReportCollector.RecordMemberSkipped(
                    methodEnv.MethodDecl,
                    SkipReason.UnsupportedExistential,
                    $"Constructor bound generic contains existential type argument '{firstExistentialType}'.");
                // Recovery reuses helpers only the primary's emission declares, and it never ran:
                // the generic-parameter mapping of a constructor with its own generics, and the
                // Optional metadata and tag P/Invokes a failable value-type constructor's factory
                // reads. A failable class constructor's @_cdecl route returns the nullable retained
                // pointer and reads neither, so the recovery keeps only that route for it.
                if (!methodEnv.MethodDecl.CSSignature.Any(argument => argument.IsGeneric)
                    && (!methodEnv.MethodDecl.IsFailable || methodEnv.ParentDecl is ClassDecl))
                    DefaultParameterOverloadEmitter.TryEmitRecoveryOverloads(csWriter, swiftWriter, methodEnv, _logger, context.GetEmissionContext(),
                        failableNeedsHelperFreeRoute: true);
                return;
            }

            // Try Optional<Closure>+default bypass for constructors — omits unsupported
            // optional closure params, letting Swift fill nil.
            if (!hasExistentialArg &&
                ExistentialBypassEmitter.HasOptionalClosureWithDefault(methodEnv.MethodDecl, methodEnv.TypeDatabase))
            {
                // Reduced-signature dedup — bypass strips params, check reduced projected key.
                // Use Contains() first; only Add() after bypass succeeds, so a failed bypass
                // doesn't poison the set and cause false duplicate skips for later members.
                var reducedCtorDecl = ExistentialBypassEmitter.BuildReducedMethodDecl(
                    methodEnv.MethodDecl, methodEnv.TypeDatabase);
                string? reducedCtorKey = null;
                if (reducedCtorDecl != null && methodEnv.EmittedProjectedSignatures != null)
                {
                    reducedCtorKey = GetProjectedCSharpMethodKey(reducedCtorDecl, methodEnv.TypeDatabase, _logger);
                    if (methodEnv.EmittedProjectedSignatures.Contains(reducedCtorKey))
                    {
                        _logger.LogDebug($"Skipping constructor {methodEnv.MethodDecl.Name}: optional closure bypass reduced signature collides: {reducedCtorKey}");
                        ReportCollector.RecordMemberSkipped(
                            methodEnv.MethodDecl,
                            SkipReason.DuplicateSignature,
                            $"Optional closure bypass reduced constructor signature collides: {reducedCtorKey}");
                        return;
                    }
                }

                if (ExistentialBypassEmitter.TryEmitConstructorBypass(csWriter, swiftWriter, methodEnv, _logger))
                {
                    // Reserve the reduced key now that emission succeeded
                    if (reducedCtorKey != null)
                        methodEnv.EmittedProjectedSignatures?.Add(reducedCtorKey);
                    methodEnv.MethodDecl.MarkEmitted();
                    ReportCollector.RecordMemberWrapped(
                        BindingItemKind.Method,
                        methodEnv.MethodDecl.Name,
                        methodEnv.MethodDecl.MangledName,
                        methodEnv.MethodDecl.ParentDecl,
                        "OptionalClosureBypass",
                        "Optional closure parameter(s) with defaults omitted; Swift fills nil.",
                        emittedName: methodEnv.CSharpMethodName);
                    return;
                }
                if (MethodHandler.TryRefuseAmbiguousSwiftCall(methodEnv, _logger))
                    return;

                // Explicit fallback skip — bypass failed (not struct, failable, throwing)
                _logger.LogWarning($"Skipping constructor {methodEnv.MethodDecl.Name}: optional closure params with defaults but constructor bypass not applicable.");
                ReportCollector.RecordMemberSkipped(
                    methodEnv.MethodDecl,
                    SkipReason.UnsupportedClosure,
                    "Optional closure parameter(s) with defaults, but constructor shape incompatible with bypass.");
                return;
            }

            // Try constrained existential bridge (e.g., any CameraFrameAnalyzer<CameraFrame, UIEvent>)
            if (ConstrainedExistentialBridge.TryEmitConstructor(csWriter, swiftWriter, methodEnv, _logger, context.GetEmissionContext()))
            {
                ReportCollector.RecordMemberWrapped(
                    BindingItemKind.Method,
                    methodEnv.MethodDecl.Name,
                    methodEnv.MethodDecl.MangledName,
                    methodEnv.MethodDecl.ParentDecl,
                    "ConstrainedExistentialBridge",
                    "Constrained existential parameter(s) bridged via @_silgen_name wrapper.",
                    emittedName: methodEnv.CSharpMethodName);
                methodEnv.MethodDecl.MarkEmitted();
                return;
            }
            if (MethodHandler.TryRefuseAmbiguousSwiftCall(methodEnv, _logger))
                return;

            // A constructor that carries a @convention(c) closure binds through a wrapper that takes
            // the C function pointer under its own type and passes it through. When no wrapper claims
            // it and it also has a non-optional closure parameter, it has no ABI-correct surface: the
            // native thunk is denied too (any closure needs a Swift adapter the thunk can't carry), so
            // the WHOLE init falls through to a direct CallConvSwift call against the raw init symbol.
            // That path cannot deliver an allocating class init's hidden metatype (passed in a
            // dedicated register the P/Invoke never sets) nor decode a failable init's Optional<Self>
            // return, and the non-optional closure parameter is then left with no working marshalling
            // path of its own — so the emitted factory/constructor compiles but faults at runtime
            // (class: nil/SIGSEGV; frozen struct: reads an uninitialized value). Skip the member rather
            // than emit a binding that crashes when called. This runs BEFORE the debug-param wrapper
            // below (which sets UsesWrapperLibrary) and is count-independent, so neither a #file/#line
            // debug parameter nor a second closure parameter can route the broken shape around the
            // skip. A constructor whose only closures are optional is NOT skipped: optional closures
            // take a different, working marshalling path that does not depend on a wrapper.
            if (ConstructorHasUnbindableConventionCClosure(methodEnv))
            {
                _logger.LogWarning($"Skipping constructor {methodEnv.MethodDecl.Name}: no wrapper claims its @convention(c) closure parameter, and alongside a non-optional closure that forces a direct CallConvSwift call that cannot set up the init ABI (allocating-init metatype / Optional<Self> return).");
                ReportCollector.RecordMemberSkipped(
                    methodEnv.MethodDecl,
                    SkipReason.UnsupportedSignature,
                    "Constructor has a @convention(c) closure parameter alongside a non-optional closure parameter and no wrapper claims it: without a wrapper the @convention(c) closure is also denied a native thunk, leaving only a direct CallConvSwift call that cannot deliver the allocating-init metatype or decode a failable Optional<Self> return.");
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name,
                    BindingItemKind.Method, SkipReason.UnsupportedSignature,
                    "@convention(c) closure parameter cannot be ABI-correctly bound in a constructor",
                    containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            // A callback-bearing closure parameter has no ordinary constructor marshalling path —
            // it needs the nested-closure bridge's two-level trampoline, and the bridge table
            // above only runs on the method path. Without this the initializer falls to the
            // visible-but-throwing closure tombstone, and a type whose ONLY initializer carries
            // such a closure binds as a shell nothing can construct. Runs after the constructor
            // policy gates above (tombstone short-circuit, actor isolation, @convention(c)) so the
            // bridge only ever sees shapes those gates already cleared, and before SignatureHandler
            // because the bridge owns the whole emission including its wrapper routing flags.
            // Checkpointed like the method-path bridge dispatch: the bridge derives its own SBW_
            // symbol inside TryEmit, so an eager wrapper-contract throw rolls its partial output
            // back out of both buffers and routes the member through the standard skip path.
            if (NestedClosureBridge.IsEligible(methodEnv.MethodDecl, methodEnv.ClosureHandler, methodEnv.TypeDatabase))
            {
                methodEnv.EmissionContext = context.GetEmissionContext();
                var ctorBridgeTransaction = MemberEmissionTransaction.Begin(
                    csWriter, swiftWriter, context.GetEmissionContext(), methodEnv);
                bool ctorBridged;
                try
                {
                    ctorBridged = NestedClosureBridge.TryEmit(
                        csWriter, swiftWriter, methodEnv,
                        methodEnv.ParentDecl as TypeDecl, context.GetEmissionContext());
                }
                catch (WrapperSymbolContractException ex)
                {
                    WrapperSymbolContractGate.ReportKeptWrapperBlock(ctorBridgeTransaction.Rollback(), methodEnv, ex.EntryPoint, _logger);
                    WrapperSymbolContractGate.HandleSkip(methodEnv, ex.EntryPoint, csWriter, _logger);
                    return;
                }

                if (ctorBridged)
                {
                    ReportCollector.RecordMemberWrapped(
                        BindingItemKind.Method,
                        methodEnv.MethodDecl.Name,
                        methodEnv.MethodDecl.MangledName,
                        methodEnv.MethodDecl.ParentDecl,
                        "NestedClosureBridge",
                        "Constructor with a callback-bearing closure parameter bridged via two-level trampoline.",
                        emittedName: methodEnv.CSharpMethodName);
                    return;
                }
            }

            // Install the Swift wrapper for constructors with debug params (#file, #line, etc.). Its
            // text is written below, once the thunk and @_cdecl routes have declined the initializer.
            Action<SwiftWriter>? writeDebugParamShim = null;
            if (!methodEnv.MethodDecl.UsesWrapperLibrary &&
                DefaultParameterOverloadEmitter.HasDebugParameters(methodEnv.MethodDecl))
            {
                // The shim leaves the debug parameters out; decline the initializer when that call
                // would reach a same-named sibling instead.
                if (DefaultParameterOverloadEmitter.DebugParamCallWinner(methodEnv.MethodDecl, methodEnv.TypeDatabase) is { } debugCallWinner)
                {
                    MethodHandler.RecordAmbiguousSwiftCallSkip(methodEnv.MethodDecl, debugCallWinner, _logger);
                    return;
                }
                writeDebugParamShim = DefaultParameterOverloadEmitter.InstallDebugParamWrapper(methodEnv);
            }

            // Try native ARM64 thunk for constructors (preferred over @_cdecl).
            // Class constructors: allocating init returns pointer in x0 (no indirect result).
            // Thunk puts metatype in x20 via metadata accessor. P/Invoke returns IntPtr.
            string? originalMangledNameForCtorThunk = null;
            // An enum initializer writes an enum value into the instance's payload buffer; the
            // @_cdecl wrapper is the route built for that (the struct convention), so enums skip the thunk.
            if (methodEnv.ParentDecl is not EnumDecl && NativeThunkEmitter.ShouldEmitThunk(methodEnv))
            {
                var parentType_ = methodEnv.ParentDecl as TypeDecl;
                string moduleName = parentType_?.SwiftTypeName.Module ?? "";
                var thunkSymbol = NativeThunkEmitter.GetThunkSymbol(methodEnv.MethodDecl, moduleName);
                originalMangledNameForCtorThunk = methodEnv.MethodDecl.MangledName;
                methodEnv.MethodDecl.WrapperStrategy = WrapperStrategy.NativeThunk;
                methodEnv.MethodDecl.UsesWrapperLibrary = true;
                methodEnv.PromoteSymbol(thunkSymbol);
            }
            // Fall back to @_cdecl constructor wrapper.
            // SignatureHandler reads UsesCdeclConstructorWrapper to decide SwiftIndirectResult vs IntPtr
            // and MangledName to compute the P/Invoke method name via GetPInvokeName().
            else if (WrapperValidation.DetermineConstructorWrapperDecision(methodEnv) == WrapperDecision.WrapperRequired)
            {
                var parentType_ = methodEnv.ParentDecl as TypeDecl;
                var cdeclSymbol = ConstructorWrapperEmitter.GetConstructorSymbolName(
                    parentType_!.SwiftTypeName.Module,
                    parentType_.Name,
                    methodEnv.MethodDecl.MangledName);
                methodEnv.MethodDecl.UsesCdeclConstructorWrapper = true;
                methodEnv.MethodDecl.UsesWrapperLibrary = true;
                methodEnv.PromoteSymbol(cdeclSymbol);

                // Mark if this @_cdecl constructor wrapper handles closure params inline
                if (methodEnv.MethodDecl.CSSignature.Skip(1).Any(methodEnv.ClosureHandler.IsClosure))
                    methodEnv.MethodDecl.HasClosureParams = true;
            }

            // Variadic constructors cannot be wrapped by @_cdecl: Swift represents T...
            // as Array<T> in ABI JSON, but the Swift call site `Type(values: arr)` is
            // rejected because an Array can't be passed where a variadic is expected.
            // Without this guard, the HasCollectionContainerParams branch below would
            // misclassify the skip as NonBlittableCallConvSwift.
            if (!methodEnv.MethodDecl.UsesWrapperLibrary &&
                methodEnv.MethodDecl.HasVariadicParameter)
            {
                _logger.LogWarning($"Skipping constructor {methodEnv.MethodDecl.Name}: variadic parameter cannot be wrapped (Swift rejects Array argument for T... call site).");
                ReportCollector.RecordMemberSkipped(
                    methodEnv.MethodDecl,
                    SkipReason.UnsupportedSignature,
                    "Constructor has a variadic parameter (T...) that cannot be wrapped: Swift rejects passing an Array where a variadic is expected.");
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name,
                    BindingItemKind.Method, SkipReason.UnsupportedSignature,
                    "variadic parameter cannot be wrapped (Swift rejects Array for T...)",
                    containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            string? strippedClosureDegradation = null;
            // Constructors with generic container params (Array, Dictionary, Set) need
            // a @_cdecl wrapper — direct CallConvSwift causes NSArray/Swift.Array ABI mismatch.
            // If no wrapper was assigned (e.g., because optional closures blocked ShouldEmitWrapper),
            // try to force one by stripping the unsupported optional closures and passing nil.
            // MUST run BEFORE SignatureHandler creation so the C# signature reflects the stripped params.
            if (!methodEnv.MethodDecl.UsesWrapperLibrary &&
                HasCollectionContainerParams(methodEnv.MethodDecl, methodEnv.ClosureHandler))
            {
                // Check if the only blocking factor is unsupported optional closures.
                // If so, strip them and force a @_cdecl wrapper that passes nil for them.
                var closureParams = methodEnv.MethodDecl.CSSignature.Skip(1)
                    .Where(methodEnv.ClosureHandler.IsClosure).ToList();

                if (HasOnlyOptionalClosures(methodEnv.MethodDecl, methodEnv.ClosureHandler))
                {
                    // Save full original arg list with closure positions marked, so the
                    // wrapper emitter can insert nil at the correct positions.
                    var originalArgs = new List<(ArgumentDecl Arg, bool IsNilClosure, string ArgLabel)>();
                    var sig = methodEnv.MethodDecl.CSSignature;
                    for (int ci = 1; ci < sig.Count; ci++)
                    {
                        bool isClosure = closureParams.Contains(sig[ci]);
                        var label = isClosure ? ClosureEmitter.GetSwiftArgLabelForCdecl(sig[ci]) : "";
                        originalArgs.Add((sig[ci], isClosure, label));
                    }

                    // Strip optional closures from CSSignature
                    foreach (var cp in closureParams)
                        methodEnv.MethodDecl.CSSignature.Remove(cp);

                    // Force @_cdecl constructor wrapper
                    var parentType_ = methodEnv.ParentDecl as TypeDecl;
                    var cdeclSymbol = ConstructorWrapperEmitter.GetConstructorSymbolName(
                        parentType_!.SwiftTypeName.Module,
                        parentType_.Name,
                        methodEnv.MethodDecl.MangledName);
                    methodEnv.MethodDecl.UsesCdeclConstructorWrapper = true;
                    methodEnv.MethodDecl.UsesWrapperLibrary = true;
                    methodEnv.PromoteSymbol(cdeclSymbol);
                    methodEnv.MethodDecl.HasNilOptionalClosures = true;
                    methodEnv.MethodDecl.OriginalArgsWithNilClosures = originalArgs;

                    _logger.LogInformation("Forced @_cdecl wrapper for constructor {Name}: stripped {Count} optional closure param(s), passing nil.",
                        methodEnv.MethodDecl.Name, closureParams.Count);
                    // The C# constructor no longer takes these closures: Swift always receives nil
                    // for them. That is a withheld part of the declaration, reported once the
                    // constructor is emitted (a later gate can still skip it whole).
                    strippedClosureDegradation = DescribeStrippedOptionalClosures(closureParams);
                }
                else if (WrapperValidation.HasUnbridgeableAsyncThrowingClosure(methodEnv))
                {
                    // The wrapper was blocked by an async closure it cannot carry, not by the
                    // containers: report that, as the async-closure gate below would.
                    RecordUnbridgeableAsyncClosureSkip(csWriter, methodEnv);
                    return;
                }
                else
                {
                    _logger.LogWarning($"Skipping constructor {methodEnv.MethodDecl.Name}: generic container parameters (Array/Dictionary/Set) require @_cdecl wrapper but wrapper generation was blocked.");
                    ReportCollector.RecordMemberSkipped(
                        methodEnv.MethodDecl,
                        SkipReason.NonBlittableCallConvSwift,
                        "Constructor has generic container parameters (Array/Dictionary/Set) that crash without @_cdecl wrapper.");
                    UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name,
                        BindingItemKind.Method, SkipReason.NonBlittableCallConvSwift,
                        "generic container parameters require @_cdecl wrapper (ABI mismatch)",
                        containingDecl: methodEnv.MethodDecl.ParentDecl);
                    return;
                }
            }

            // Async closure bridge eligibility — same contract as the ordinary method path.
            // The P/Invoke layer emits the (context, startFunc) pair for a baseline async
            // closure only when the constructor's route carries it: the @_cdecl constructor
            // wrapper builds the adapter, and admits only constructors whose every closure it
            // can carry (WrapperValidation.IsAsyncClosureBridged). Without that wrapper the
            // parameter would degrade to the Swift.AnyType placeholder inside a [LibraryImport],
            // so the member is skipped whole instead. The closure itself is a SUPPORTED shape,
            // so neither the pre-dispatch validator nor the unsupported-closure tombstone
            // absorbs it; the check has to live here. MUST run BEFORE SignatureHandler creation:
            // once the signature is built the member is committed and the placeholder can no
            // longer be withdrawn cleanly.
            if (WrapperValidation.HasUnbridgeableAsyncThrowingClosure(methodEnv))
            {
                RecordUnbridgeableAsyncClosureSkip(csWriter, methodEnv);
                return;
            }

            // Consumed ~Copyable hand-over is a property of the ROUTE, not of the wrapper flag: the
            // move that empties the caller's buffer lives in the @_cdecl wrapper, so a signature
            // that declines the wrapper for some OTHER reason leaves the value destroyed by the
            // callee's deinit and again by its value witness on return. Both compilers accept that
            // emission, so it is refused here rather than left to the verify-recover loop. Runs
            // after the wrapper flags are locked and before SignatureHandler, like the gates above.
            if (WrapperValidation.ConsumesNonCopyableWithoutMoveCapableRoute(methodEnv, out var ncOffending))
            {
                ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.NonCopyableWithoutMoveCapableRoute,
                    WrapperValidation.DescribeNonCopyableWithoutMoveCapableRoute(ncOffending));
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name, BindingItemKind.Method,
                    SkipReason.NonCopyableWithoutMoveCapableRoute,
                    $"'{ncOffending}' is consumed but no wrapper is emitted to move it",
                    containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            // An enum initializer has one route: the @_cdecl constructor wrapper, which initializes
            // the enum value in the instance's payload buffer. A direct Swift-convention call is not
            // set up for an enum result, so an initializer the wrapper declines is reported skipped.
            if (methodEnv.ParentDecl is EnumDecl && !methodEnv.MethodDecl.UsesCdeclConstructorWrapper)
            {
                var declined = ConstructorWrapperEmitter.EvaluateWrapperEligibility(methodEnv).Reason ?? "wrapper_declined";
                _logger.LogInformation("Skipping enum initializer {Name}: its constructor wrapper was declined ({Reason}).",
                    methodEnv.MethodDecl.Name, declined);
                ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.UnsupportedSignature,
                    $"Enum initializer has no constructor wrapper ({declined}), and an enum result has no direct Swift-convention route.");
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name,
                    BindingItemKind.Method, SkipReason.UnsupportedSignature,
                    $"enum initializer without a constructor wrapper ({declined})",
                    containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            var signatureHandler = new SignatureHandler(methodEnv);

            if (signatureHandler.GetWrapperSignature().ContainsPlaceholder)
            {
                _logger.LogWarning($"Constructor {methodEnv.MethodDecl.Name} has unsupported signature: ({signatureHandler.GetWrapperSignature().ParametersString()}) -> {signatureHandler.GetWrapperSignature().ReturnType}");
                ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.UnsupportedSignature,
                    "Constructor signature contains unsupported placeholder type."
                        + UnresolvedAppleTypes.DescribeSuffix(
                            methodEnv.MethodDecl, methodEnv.TypeDatabase, methodEnv.MethodDecl.ModuleDecl?.Name));
                // The full signature is unbindable, but if the placeholder is confined to a trailing
                // defaulted parameter, a truncated overload that omits the unbindable tail still binds
                // (Swift supplies the default). Attempt those recovery overloads before giving up; only
                // fall back to the loud "unsupported" drop comment when nothing recovered, so a working
                // truncated constructor never sits under a misleading drop notice.
                if (!DefaultParameterOverloadEmitter.TryEmitRecoveryOverloads(csWriter, swiftWriter, methodEnv, _logger, context.GetEmissionContext()))
                    UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name, BindingItemKind.Method, SkipReason.UnsupportedSignature, "unsupported placeholder type in constructor", containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            // Set closure Cdecl flags BEFORE WrapperEmitter reads P/Invoke signature.
            // ONLY when no other generator owns the wrapper (see method path comment).
            // Only frozen struct constructors are supported — non-frozen structs and classes
            // require indirect return ABI which the standalone Cdecl wrapper doesn't handle.
            // Failable constructors (init?) also require indirect return for Optional<Self>.
            if (!methodEnv.MethodDecl.UsesWrapperLibrary &&
                !methodEnv.MethodDecl.IsFailable &&
                methodEnv.ParentDecl is StructDecl ctorParentStruct && ctorParentStruct.IsFrozen &&
                ClosureEmitter.NeedsClosureCdeclWrapper(methodEnv.MethodDecl, methodEnv.ClosureHandler))
            {
                methodEnv.MethodDecl.HasClosureCdeclWrapper = true;
                methodEnv.MethodDecl.UsesWrapperLibrary = true;
                methodEnv.MethodDecl.UsesFreeFunctionWrapper = true;
                ClosureEmitter.EmitClosureCdeclSwiftWrapper(swiftWriter, methodEnv, methodEnv.ParentDecl as TypeDecl,
                    emissionContext: context.GetEmissionContext());
            }

            // Optional pointer wrapper for constructors with large Optional params.
            // Same constraints as closure Cdecl: frozen struct only, not failable, not async.
            // Skip generic structs — wrapper emits `TypeName.self` without type parameters,
            // causing "generic parameter could not be inferred" errors (Issue O).
            // The wrapper is a separate Swift module that must name the parent type to write
            // `ParentType(...)`. A module-internal parent is not nameable from there, so claiming
            // the wrapper here would emit a P/Invoke against an `_optbuf` symbol that can never be
            // produced (dangling wrapper, SWIFTBIND108). Declining leaves the constructor on its
            // ordinary route, where the ABI floor decides whether it is callable at all.
            if (!methodEnv.MethodDecl.UsesWrapperLibrary &&
                !methodEnv.MethodDecl.IsFailable &&
                !methodEnv.MethodDecl.IsAsync &&
                !methodEnv.MethodDecl.IsModuleInternal &&
                !WrapperValidation.IsParentTypeModuleInternal(methodEnv) &&
                methodEnv.ParentDecl is StructDecl ctorOptStruct && ctorOptStruct.IsFrozen &&
                !ctorOptStruct.IsGeneric &&
                methodEnv.BoundGenericsHandler.HasLargeOptionalParams(methodEnv.MethodDecl))
            {
                methodEnv.MethodDecl.HasOptionalPointerWrapper = true;
                methodEnv.MethodDecl.UsesWrapperLibrary = true;
                methodEnv.MethodDecl.UsesFreeFunctionWrapper = true;
                OptionalPointerWrapperEmitter.EmitSwiftWrapper(swiftWriter, methodEnv, methodEnv.ParentDecl as TypeDecl,
                    emissionContext: context.GetEmissionContext());
            }

            MethodHandler.CheckExportedSymbol(methodEnv);

            // Emit Swift @_cdecl constructor wrapper AFTER signature validation, BEFORE WrapperEmitter.
            if (methodEnv.MethodDecl.UsesCdeclConstructorWrapper)
            {
                ConstructorWrapperEmitter.EmitSwiftConstructorWrapper(
                    swiftWriter, methodEnv, context.GetEmissionContext());

                // For failable frozen struct inits, emit a tag helper that extracts the
                // Optional tag via @_cdecl, replacing VWT->GetEnumTag which crashes on Mono.
                if (methodEnv.MethodDecl.IsFailable && methodEnv.ParentDecl is StructDecl tagStruct && tagStruct.IsFrozen)
                {
                    ConstructorWrapperEmitter.EmitOptionalTagHelper(
                        swiftWriter, methodEnv, context.GetEmissionContext());
                }
            }

            // Emit native ARM64 thunk assembly for thunk-routed constructors.
            // If EmitThunk fails (lowering/metadata issue), revert to @_cdecl or None.
            if (methodEnv.MethodDecl.UsesNativeThunk && !methodEnv.MethodDecl.ThunkAssemblyEmitted)
            {
                var parentType_ = methodEnv.ParentDecl as TypeDecl;
                string thunkModuleName = parentType_?.SwiftTypeName.Module ?? "";
                bool emitted = NativeThunkEmitter.EmitThunk(methodEnv, thunkModuleName, context.GetEmissionContext().AssemblyBuilder, originalMangledNameForCtorThunk, context.GetEmissionContext().X64AssemblyBuilder);
                if (!emitted && originalMangledNameForCtorThunk != null)
                {
                    // Revert thunk state
                    methodEnv.PromoteSymbol(originalMangledNameForCtorThunk);
                    methodEnv.MethodDecl.WrapperStrategy = WrapperStrategy.None;
                    methodEnv.MethodDecl.UsesWrapperLibrary = false;

                    // Retry @_cdecl constructor wrapper path
                    if (WrapperValidation.DetermineConstructorWrapperDecision(methodEnv) == WrapperDecision.WrapperRequired)
                    {
                        var cdeclSymbol = ConstructorWrapperEmitter.GetConstructorSymbolName(
                            parentType_!.SwiftTypeName.Module,
                            parentType_.Name,
                            methodEnv.MethodDecl.MangledName);
                        methodEnv.MethodDecl.UsesCdeclConstructorWrapper = true;
                        methodEnv.MethodDecl.UsesWrapperLibrary = true;
                        methodEnv.PromoteSymbol(cdeclSymbol);

                        ConstructorWrapperEmitter.EmitSwiftConstructorWrapper(
                            swiftWriter, methodEnv, context.GetEmissionContext());
                    }
                }
            }

            // An INADMISSIBLE generic-type constructor has no ABI-correct surface once the
            // open wrapper is refused. A generic init expects type metadata / protocol witness
            // tables delivered through specific registers (x20 metatype, trailing PWT args) that
            // a plain CallConvSwift P/Invoke against the raw mangled symbol cannot set up — so
            // falling through to WrapperEmitter.EmitConstructor would emit an open C# constructor
            // whose P/Invoke binds the raw generic init symbol via CallConvSwift: it compiles but
            // the call is not valid. This applies to generic CLASSES (open `_SBW_CI_`/GSF) AND
            // generic STRUCTS (GSF static factory) alike — both route an admissible init through
            // the wrapper library, so a refused init that reaches here `!UsesWrapperLibrary` would
            // otherwise emit the invalid raw CallConvSwift P/Invoke.
            //
            // We suppress ONLY when ConstructorAdmissibility refuses the init — i.e. the same
            // predicate that gates the Swift `_SBW_CI_`/GSF wrapper and CSM enumeration:
            //   • a `_const` (compile-time-constant) parameter (no runtime-callable surface), or
            //   • an init confined to a constrained extension the unconstrained type can't
            //     satisfy (`extension Box where Value.Element == Int`, or a parent-generic-param
            //     `BitwiseCopyable` constraint the open GSF body cannot honour). The only correct
            //     surface is the CSM closed form per satisfying conformer, which CSM still emits.
            // This is deliberately narrower than "any generic init lacking a wrapper": other
            // no-wrapper generic inits (e.g. a T-typed designated init that GSF can't yet carry)
            // keep their existing direct path so their in-tree regression markers continue to compile.
            if (!methodEnv.MethodDecl.UsesWrapperLibrary &&
                !methodEnv.MethodDecl.UsesNativeThunk &&
                methodEnv.ParentDecl is TypeDecl genericParent && genericParent.IsGeneric &&
                (genericParent is ClassDecl || genericParent is StructDecl) &&
                (!ConstructorAdmissibility.PassesConstructorCheapFilters(methodEnv.MethodDecl, out _) ||
                 ConstructorAdmissibility.HasUnsatisfiableParentGenericExtensionConstraint(
                     methodEnv.MethodDecl, genericParent)))
            {
                _logger.LogInformation(
                    "Skipping open constructor {Name} on generic type {Parent}: inadmissible for open dispatch " +
                    "(ConstructorAdmissibility refused the wrapper); direct CallConvSwift against the raw generic " +
                    "init symbol is not ABI-correct. CSM emits any satisfying closed forms.",
                    methodEnv.MethodDecl.Name, genericParent.Name);
                ReportCollector.RecordMemberSkipped(
                    methodEnv.MethodDecl,
                    SkipReason.NonBlittableCallConvSwift,
                    "Generic-type constructor is inadmissible for open dispatch (`_const` parameter or " +
                    "an unsatisfiable parent-generic extension constraint); direct CallConvSwift against the " +
                    "raw generic init symbol is not ABI-correct. Any satisfying concrete-conformer forms are emitted via CSM.");
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name,
                    BindingItemKind.Method, SkipReason.NonBlittableCallConvSwift,
                    "generic-type constructor inadmissible for open dispatch (CSM emits concrete forms)",
                    containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            // Fail-closed: a failable CLASS init that reached here WITHOUT a @_cdecl wrapper (and
            // without a native thunk) has no ABI-correct surface. Its only remaining path is a direct
            // CallConvSwift P/Invoke to the Swift-native allocating initializer shaped as an indirect
            // result (SwiftIndirectResult). That is wrong on three counts for an allocating class init?:
            //   1. the allocating initializer returns Optional<Self> DIRECTLY in the result register —
            //      a single class-reference pointer, null == failure — so there is no indirect buffer;
            //   2. it reads Self.Type metadata from the Swift self/context register (arm64 x20), which
            //      a plain P/Invoke never populates, so the allocated object carries a garbage metadata
            //      pointer and the first swift_release SIGSEGVs inside swift_release_dealloc; and
            //   3. the void/indirect signature shifts every real argument one slot to the right.
            // The emitted factory compiles but crashes the instant it is called. A WRAPPED class init
            // (UsesCdeclConstructorWrapper) is correct: the @_cdecl free function returns the nullable
            // retained pointer directly and the in-module wrapper call site supplies the metatype. A
            // failable STRUCT init is also fine on the non-wrapper path — its Optional<value> is
            // genuinely address-only, so the CallConvSwift + value-witness shape in TryCreate is
            // ABI-correct. Hence this guard is class-only and fires only when neither a wrapper nor a
            // thunk was assigned. Skip the member rather than emit a binding that faults when called.
            if (methodEnv.MethodDecl.IsFailable &&
                methodEnv.ParentDecl is ClassDecl &&
                !methodEnv.MethodDecl.UsesCdeclConstructorWrapper &&
                !methodEnv.MethodDecl.UsesNativeThunk)
            {
                _logger.LogWarning($"Skipping failable constructor {methodEnv.MethodDecl.Name}: a failable class init without a @_cdecl wrapper would emit a direct CallConvSwift call to the allocating initializer that cannot deliver the Self.Type metatype or decode the Optional<Self> pointer return (runtime SIGSEGV).");
                ReportCollector.RecordMemberSkipped(
                    methodEnv.MethodDecl,
                    SkipReason.NonBlittableCallConvSwift,
                    "Failable class initializer has no @_cdecl wrapper: a direct CallConvSwift call to the Swift-native allocating init cannot deliver the Self.Type metatype or decode the direct Optional<Self> pointer return, so the emitted factory would fault when called.");
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name,
                    BindingItemKind.Method, SkipReason.NonBlittableCallConvSwift,
                    "failable class initializer without a @_cdecl wrapper cannot be ABI-correctly bound (allocating-init metatype / Optional<Self> pointer return)",
                    containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            // Track wrapper strategy for emission report AFTER thunk emission/fallback
            // so the report reflects the final strategy (thunk success → NativeThunk,
            // thunk failure → CdeclConstructor or None).
            context.GetEmissionContext().IncrementWrapperStrategy(methodEnv.MethodDecl.WrapperStrategy.ToString());

            // Thread the per-module emission context onto the env so the in-band
            // wrapper-symbol contract check can consult the authoritative
            // wrapper-symbol registry.
            methodEnv.EmissionContext = context.GetEmissionContext();

            // Predict-then-skip (constructor site): the Swift constructor wrapper
            // registers its SBW_… symbol before any C# body is written (see
            // ConstructorWrapperEmitter), so we can decide up front. On an
            // unregistered symbol, skip the whole member — body, Swift error
            // extractor, and deduped optional-accessor helpers — without writing an
            // orphan that references a missing P/Invoke. (Async constructors route
            // through EmitMethod, not this path, and are handled by rollback there.)
            if (WrapperSymbolContractGate.FindUnregisteredWrapperSymbol(methodEnv) is { } missingCtorSymbol)
            {
                WrapperSymbolContractGate.HandleSkip(methodEnv, missingCtorSymbol, csWriter, _logger);
                return;
            }

            // Surface any PAT-existential degradation in the constructor's parameters. Constructors
            // previously emitted NO [UnsupportedSwiftType] flag at all (the flag path lived only in
            // EmitMethod), so a degraded `init(_ a: any P)` silently degraded the param to object.
            // Thread the first degraded position into WrapperEmitter so the ctor public surface
            // carries the same loud marker a degraded method does, and record EVERY distinct degraded
            // existential across the parameters so SWIFTBIND023 fires once per type rather than only
            // for the first. Dedup makes the flag/record overlap harmless. Constructors have no
            // return existential, so the parameters (CSSignature) carry the whole story.
            TypeDatabaseExtensions.AnyTypeFallbackInfo? ctorFallbackInfo = null;
            foreach (var argument in methodEnv.MethodDecl.CSSignature)
            {
                if (UnsupportedSwiftTypeSupport.TryFindFallbackInfo(methodEnv.TypeDatabase, methodEnv.ClosureHandler, argument.SwiftTypeSpec, out var foundCtorFallbackInfo))
                {
                    ctorFallbackInfo = foundCtorFallbackInfo;
                    break;
                }
            }
            UnsupportedSwiftTypeSupport.RecordExistentialDegradations(
                context.GetEmissionContext(), methodEnv.TypeDatabase, methodEnv.ClosureHandler,
                methodEnv.MethodDecl.CSSignature.Select(a => a.SwiftTypeSpec));

            var wrapperEmitter = new WrapperEmitter(methodEnv, signatureHandler, ctorFallbackInfo, context.GetEmissionContext());

            // A non-failable initializer whose projected constructor signature is shared with a
            // label-differing sibling is recovered as a static factory. The name resolver already declined
            // the parent shapes that cannot host one, but the indirect-result arrangement is an emitter-side
            // fact it cannot see: a shape with no terminal expression would leave the factory's result local
            // unassigned, i.e. a compile error in the generated binding. Fall back to the pre-existing
            // outcome for those — the earlier claimant keeps the constructor and this member is recorded as
            // a duplicate signature — rather than emitting something that will not build.
            if (methodEnv.InitFactoryName != null && !wrapperEmitter.CanEmitInitFactory())
            {
                _logger.LogDebug($"Skipping constructor '{methodEnv.MethodDecl.Name}': its projected C# signature collides with a sibling initializer and this parent shape cannot host a static factory.");
                ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.DuplicateSignature,
                    "Projected C# constructor signature collides with a sibling initializer, and this type's result convention has no static-factory form to recover it under.");
                return;
            }

            // The debug-parameter shim is written only now: every gate that can still decline the
            // initializer has passed, and the route that calls it is settled (a later @_cdecl
            // promotion or a native thunk that fell back changes whether anything reaches the shim).
            MethodHandler.WriteDebugParamShimUnlessClaimed(swiftWriter, methodEnv, writeDebugParamShim);

            // C2: Emit Swift typed error extractor for ALL throwing constructors
            // (covers both failable EmitFailableFactory and non-failable EmitConstructor paths)
            wrapperEmitter.EmitTypedErrorExtractor(swiftWriter);

            var ctorTransaction = MemberEmissionTransaction.Begin(csWriter, swiftWriter, context.GetEmissionContext(), methodEnv);
            try
            {
                if (methodEnv.MethodDecl.IsFailable)
                {
                    wrapperEmitter.EmitFailableFactory(csWriter);

                    // A failable CLASS init via a @_cdecl wrapper returns the nullable class pointer
                    // directly (no Optional<Self> buffer), so it needs neither the SwiftOptional
                    // metadata accessor nor the tag helper P/Invoke.
                    bool isClassCdeclFailable = methodEnv.MethodDecl.UsesCdeclConstructorWrapper &&
                        methodEnv.ParentDecl is ClassDecl;

                    // Emit the SwiftOptional metadata accessor P/Invoke once per type.
                    // PInvokeHelperContext deduplicates by method name; for inline, use shared factory set.
                    var typeKey = methodEnv.ParentDecl is TypeDecl td ? td.SwiftTypeName?.ToString() ?? methodEnv.ParentDecl.Name : methodEnv.ParentDecl.Name;
                    if (!isClassCdeclFailable &&
                        (methodEnv.PInvokeHelperContext != null || (_emittedOptionalAccessorForTypes.Add(typeKey)
                            && context.GetEmissionContext()?.TryAddOptionalMetadataAccessorPInvoke(typeKey) != false)))
                    {
                        wrapperEmitter.EmitOptionalMetadataAccessorPInvoke(csWriter);
                    }

                    // Emit the Optional tag helper P/Invoke for @_cdecl frozen struct failable inits.
                    // Uses @_cdecl instead of VWT->GetEnumTag to avoid Mono JIT crashes.
                    if (methodEnv.MethodDecl.UsesCdeclConstructorWrapper &&
                        methodEnv.ParentDecl is StructDecl tagPInvokeStruct && tagPInvokeStruct.IsFrozen)
                    {
                        wrapperEmitter.EmitOptionalTagHelperPInvoke(csWriter);
                    }
                }
                else if (methodEnv.InitFactoryName != null)
                {
                    // Recorded here rather than at name resolution, so the ledger describes what was
                    // actually emitted (the pre-gate above can still send a member back to the skip path).
                    if (OverloadNameDisambiguator.ForConstructor(methodEnv.MethodDecl, methodEnv.TypeDatabase) is { } recovery)
                    {
                        OverloadNameDisambiguator.RecordConstructorFactoryRecovery(
                            methodEnv.MethodDecl, recovery.FactoryName, recovery.Outcome);
                    }
                    wrapperEmitter.EmitInitFactory(csWriter);
                }
                else
                {
                    wrapperEmitter.EmitConstructor(csWriter);
                }
                PInvokeEmitter.EmitPInvoke(csWriter, methodEnv, signatureHandler);
            }
            catch (WrapperSymbolContractException ex)
            {
                // Backstop: the predict-then-skip above shares FindUnregisteredWrapperSymbol
                // with this throw and the constructor symbol's registration does not change
                // across the body, so this is unreachable in practice. If a path ever slips
                // through, roll the orphan body back out before recording the skip. The try body
                // here writes C# only — the constructor's Swift wrapper and its typed-error
                // extractor are emitted ABOVE the checkpoint — so the Swift arm of this rollback
                // is a no-op today. It is transactional anyway so that a future emitter writing
                // Swift inside this body is covered by construction rather than by an audit.
                WrapperSymbolContractGate.ReportKeptWrapperBlock(ctorTransaction.Rollback(), methodEnv, ex.EntryPoint, _logger);
                WrapperSymbolContractGate.HandleSkip(methodEnv, ex.EntryPoint, csWriter, _logger);
                return;
            }
            catch (UnbridgeableAsyncClosureException ex)
            {
                // Backstop for the async-closure bridge gate above. Unreachable while every
                // handler path consults HasUnbridgeableAsyncThrowingClosure before building a
                // signature; if one ever stops, roll the half-written member back out and
                // record it as an honest skip rather than emitting an uncompilable P/Invoke.
                ctorTransaction.Rollback();
                _logger.LogWarning(ex.Message);
                ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.UnsupportedSignature, "Async closure parameter cannot be bridged (non-baseline shape, or the containing member is not a @_cdecl async wrapper).");
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name, BindingItemKind.Method, SkipReason.UnsupportedSignature, "unbridgeable async closure parameter", containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }
            methodEnv.MethodDecl.MarkEmitted();
            ReportCollector.RecordMemberEmitted(methodEnv.MethodDecl);
            if (strippedClosureDegradation != null)
                ReportCollector.RecordMemberDegraded(
                    methodEnv.MethodDecl, methodEnv.MethodDecl.ParentDecl, SkipReason.UnsupportedClosure, strippedClosureDegradation);

            primaryCsScope.Dispose();
            primarySwiftScope.Dispose();

            // Post-processor table: only Scope=All processors run for constructors
            var postCtx = new PostProcessorContext(csWriter, swiftWriter, methodEnv, _logger,
                context.GetEmissionContext(), context.MarkerProtocolConformances);
            foreach (var pp in MethodHandler.PostProcessors)
            {
                if (pp.Scope == PostProcessorScope.MethodsOnly)
                    continue;
                pp.TryPostProcess(postCtx);
            }

            csWriter.WriteLine();
        }

        /// <summary>
        /// Returns true if the method's only non-return, non-debug parameters are empty tuples ().
        /// </summary>
        internal static bool HasOnlyEmptyTupleParams(MethodDecl method)
        {
            var realParams = method.CSSignature.Skip(1)
                .Where(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a));
            return realParams.Any() && realParams.All(a => a.SwiftTypeSpec.IsEmptyTuple);
        }

        /// <summary>
        /// Returns true if the same type has another constructor that is truly parameterless
        /// (zero non-debug params), i.e. a sibling that won't itself be skipped by the
        /// empty-tuple gate. Excludes siblings that have only empty tuple params because
        /// those will also be skipped (avoiding mutual exclusion where both get dropped).
        /// </summary>
        internal static bool HasParameterlessConstructorSibling(MethodDecl method)
        {
            var siblingMethods = method.ParentDecl switch
            {
                TypeDecl typeDecl => typeDecl.Methods,
                _ => method.ModuleDecl?.Methods
            };
            if (siblingMethods == null)
                return false;

            return siblingMethods.Any(m =>
                m.IsConstructor &&
                m.MangledName != method.MangledName &&
                !HasOnlyEmptyTupleParams(m) &&
                !m.CSSignature.Skip(1)
                    .Where(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a))
                    .Any(a => !a.SwiftTypeSpec.IsEmptyTuple));
        }

        /// <summary>
        /// Details for the degraded row of a constructor whose optional closure parameters were
        /// stripped so the constructor wrapper could carry its container parameters: the C# form
        /// cannot pass them, and Swift always receives <c>nil</c>.
        /// </summary>
        internal static string DescribeStrippedOptionalClosures(IEnumerable<ArgumentDecl> closureParams)
        {
            var names = string.Join(", ", closureParams.Select(arg => $"'{(string.IsNullOrEmpty(arg.Name) || arg.Name == "_" ? arg.PrivateName : arg.Name)}'"));
            return $"Constructor wrapper: the optional closure parameter(s) {names} are withheld and always passed nil, because the constructor wrapper cannot carry their shape.";
        }

        /// <summary>
        /// Skips a constructor whose async closure its route cannot carry, naming why: the
        /// constructor wrapper's refusal when it has one, and the general reason otherwise.
        /// </summary>
        private static void RecordUnbridgeableAsyncClosureSkip(CSharpWriter csWriter, MethodEnvironment methodEnv)
        {
            var refusal = ConstructorWrapperEmitter.GetAsyncClosureRefusal(methodEnv);
            var details = refusal switch
            {
                "async_closure_with_other_closure" => "Async closure parameter cannot be bridged: the constructor wrapper cannot carry it beside another closure parameter.",
                "async_closure_generic_parent" => "Async closure parameter cannot be bridged: its callback cannot be declared in the generic C# type the constructor belongs to.",
                "async_closure" => "Async closure parameter cannot be bridged: an Optional async closure, or a shape outside the baseline bridge.",
                _ => "Async closure parameter cannot be bridged (non-baseline shape, or the containing member is not a @_cdecl async wrapper).",
            };
            ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.UnsupportedSignature, details);
            UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name, BindingItemKind.Method, SkipReason.UnsupportedSignature, "unbridgeable async closure parameter", containingDecl: methodEnv.MethodDecl.ParentDecl);
        }

        /// <summary>
        /// Checks whether a constructor has any collection container parameters (Array, Dictionary,
        /// Set) that cause NSArray/Swift.Array ABI mismatch crashes via CallConvSwift.
        /// Narrower than IsGenericContainerType (which also catches Optional and Result) —
        /// only targets the three collection types with proven ABI mismatch crash vectors.
        /// Optional and Result use different marshalling paths and are not suppressed.
        /// </summary>
        private static bool HasCollectionContainerParams(MethodDecl method, ClosureHandler closureHandler)
        {
            foreach (var arg in method.CSSignature.Skip(1))
            {
                if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                    continue;
                if (arg.SwiftTypeSpec.IsEmptyTuple)
                    continue;
                if (closureHandler.IsClosure(arg))
                    continue;
                if (IsCollectionContainerType(arg.SwiftTypeSpec))
                    return true;
            }

            return false;
        }

        private static bool HasOnlyOptionalClosures(MethodDecl method, ClosureHandler closureHandler)
        {
            var closureParams = method.CSSignature.Skip(1).Where(closureHandler.IsClosure).ToList();
            return closureParams.Count > 0 &&
                closureParams.All(arg => closureHandler.IsOptionalClosure(arg.SwiftTypeSpec));
        }

        /// <summary>
        /// True when a constructor's closures can never reach the direct Swift-convention callback:
        /// it takes a collection, which needs the constructor <c>@_cdecl</c> wrapper, and every
        /// closure is optional. The wrapper then either carries each closure on the
        /// <c>@convention(c)</c> adapter or, refusing them, the constructor path strips them and has
        /// the wrapper pass nil (the strip-and-pass-nil route in the constructor emission). A
        /// debug-parameter constructor is excluded: its <c>@_silgen_name</c> shim claims the
        /// initializer first and keeps the closures on a Swift-convention call, so the strip never runs.
        /// Validation reads this so it does not refuse a closure shape the direct callback cannot
        /// carry on a constructor whose closures never go there.
        /// </summary>
        internal static bool StripsUncarriedOptionalClosures(MethodDecl method, ClosureHandler closureHandler)
            => method.IsConstructor &&
               !method.IsAsync &&
               !DefaultParameterOverloadEmitter.HasDebugParameters(method) &&
               HasCollectionContainerParams(method, closureHandler) &&
               HasOnlyOptionalClosures(method, closureHandler);

        /// <summary>
        /// Returns true when a constructor carries a <c>@convention(c)</c> closure AND has at least one
        /// non-optional closure parameter, and no wrapper claims it — the combination that has no
        /// ABI-correct binding surface. A wrapper that claims the initializer takes each C function
        /// pointer under its own <c>@convention(c)</c> type and passes it through unchanged
        /// (<see cref="ConventionCConstructorIsClaimedByWrapper"/>). Without one, the native thunk is
        /// denied as well (any closure needs a Swift adapter the thunk can't carry), so the whole init
        /// falls through to a direct CallConvSwift call against the raw init symbol. That call cannot
        /// deliver an allocating class init's hidden metatype or decode a failable init's
        /// <c>Optional&lt;Self&gt;</c> return, and it leaves the non-optional closure parameter with no
        /// working marshalling path. A constructor whose only closures are optional is NOT skipped:
        /// optional closures take a different marshalling path and are not on the broken direct-call route.
        ///
        /// Detection is count-independent and covers both source shapes. The attribute path
        /// (<c>IsConventionC(spec)</c>) classifies each non-optional closure directly — it works for
        /// .swiftinterface-sourced specs, CFunctionPointer-reduced specs, and unit-test specs that
        /// carry the convention attribute, for any closure count, and identifies a non-optional conv-c
        /// closure precisely. ABI-JSON-sourced specs omit the convention attribute, so the only signal
        /// there is the demangled CFunctionPointer node (<c>MethodHasConventionCClosure</c>, a
        /// whole-method check); it is used as a fallback and gated on the presence of at least one
        /// non-optional closure parameter. Because the fallback is whole-method it also fires when the
        /// conv-c closure is itself optional but a separate non-optional closure is present — still the
        /// correct outcome when no wrapper claims the initializer, since the direct call leaves that
        /// non-optional closure unbindable just the same.
        /// </summary>
        private static bool ConstructorHasUnbindableConventionCClosure(MethodEnvironment env)
        {
            var closureParams = env.MethodDecl.CSSignature.Skip(1)
                .Where(env.ClosureHandler.IsClosure).ToList();
            if (closureParams.Count == 0)
                return false;

            var nonOptionalClosures = closureParams
                .Where(arg => !env.ClosureHandler.IsOptionalClosure(arg.SwiftTypeSpec))
                .ToList();
            if (nonOptionalClosures.Count == 0)
                return false;

            // Attribute path: per-parameter, count-independent. Catches the non-optional conv-c
            // closure directly when the spec carries the convention attribute.
            var carriesConventionC = nonOptionalClosures.Any(closureArg =>
                env.ClosureHandler.GetClosureTypeSpec(closureArg) is { } closureTypeSpec &&
                env.ClosureHandler.IsConventionC(closureTypeSpec));

            // ABI-JSON fallback: the convention attribute is absent, so rely on the demangled
            // CFunctionPointer signal. A non-optional closure parameter exists (checked above), so a
            // conv-c closure anywhere in the constructor lands it on the broken direct-call path
            // unless a wrapper claims it.
            carriesConventionC = carriesConventionC ||
                env.ClosureHandler.MethodHasConventionCClosure(env.MethodDecl.MangledName);

            return carriesConventionC && !ConventionCConstructorIsClaimedByWrapper(env);
        }

        /// <summary>
        /// Whether a wrapper that passes C function pointers through claims this constructor: the
        /// <c>@_cdecl</c> constructor wrapper, or — for a non-failable initializer on a frozen struct —
        /// the standalone closure wrapper's constructor arm, which takes it when the constructor wrapper
        /// declines. Both are decided by the predicates those lanes consult themselves. The constructor
        /// arm needs the companion wrapper library, which only exists in xcframework mode, and forwards
        /// every argument as a runtime value, so it cannot call an initializer with a `_const`
        /// parameter, which needs a literal.
        /// </summary>
        private static bool ConventionCConstructorIsClaimedByWrapper(MethodEnvironment env)
        {
            if (!ClosureEmitter.NeedsClosureCdeclWrapper(env.MethodDecl, env.ClosureHandler))
                return false;
            if (ConstructorWrapperEmitter.ShouldEmitWrapper(env))
                return true;
            return WrapperValidation.IsXCFrameworkMode(env.TypeDatabase) &&
                !env.MethodDecl.IsFailable &&
                !env.MethodDecl.IsAsync &&
                !ConstructorAdmissibility.HasConstLiteralParameter(env.MethodDecl) &&
                env.ParentDecl is StructDecl { IsFrozen: true };
        }

        /// <summary>
        /// Returns true only for Swift.Array, Swift.Dictionary, and Swift.Set —
        /// the three collection types whose C#/Swift ABI is incompatible via CallConvSwift
        /// (NSArray handle vs Swift.Array layout mismatch causes swift_retain crash).
        /// Unlike CdeclParamMapper.IsGenericContainerType, this excludes Optional and Result.
        /// </summary>
        private static bool IsCollectionContainerType(TypeSpec typeSpec)
        {
            if (typeSpec is not NamedTypeSpec named || named.GenericParameters.Count == 0)
                return false;

            return named.Name is "Swift.Array" or "Swift.Dictionary" or "Swift.Set";
        }
    }

    /// <summary>
    /// Represents a method handler factory.
    /// </summary>
    public class MethodHandlerFactory : HandlerFactory, IFactory<BaseDecl, IMethodHandler>
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="MethodHandlerFactory"/> class.
        /// </summary>
        /// <param name="loggerFactory">The logger factory instance.</param>
        public MethodHandlerFactory(ILoggerFactory loggerFactory) : base(loggerFactory.CreateLogger<MethodHandler>())
        {
        }

        /// <summary>
        /// Checks if the factory can handle the declaration.
        /// </summary>
        /// <param name="decl">The base declaration.</param>
        /// <returns></returns>
        public bool Handles(BaseDecl decl)
        {
            return decl is MethodDecl;
        }

        /// <summary>
        /// Constructs a handler.
        /// </summary>
        public IMethodHandler Construct()
        {
            return new MethodHandler(_handlerLogger);
        }
    }

    /// <summary>
    /// Represents a method handler.
    /// </summary>
    public class MethodHandler : BaseHandler, IMethodHandler
    {
        /// <summary>
        /// Bridge dispatch table — ordered sequence of bridge adapters tried before Section C (normal emission).
        /// Ordering invariants:
        /// 1. ExistentialBypass FIRST — existential-blocked methods must be handled/skipped before other bridges
        /// 2. ProtocolExtensionClosureBridge before MethodClosureBridge
        /// 3. OptionalClosureBypass LAST — narrowest scope
        /// </summary>
        private static readonly IMethodBridgeEmitter[] _bridgeEmitters =
        [
            new ExistentialBypassBridgeAdapter(),          // Must be first: existential-blocked methods
            new MetatypeArrayBridgeAdapter(),              // [any P.Type] → UnsafeRawPointer + Int
            new ArraySliceBridgeAdapter(),                 // ArraySlice normalization
            new GenericClosureBridgeAdapter(),             // Generic closures
            new ProtocolExtensionClosureBridgeAdapter(),   // Invariant #2: before MethodClosureBridge
            new MethodClosureBridgeAdapter(),              // Bound generic closure args
            new NestedClosureBridgeAdapter(),              // Two-level trampoline
            new GenericParentAsyncBridgeAdapter(),         // Async members of generic classes (generic static dispatch)
            new AsyncMethodGenericBridgeAdapter(),         // Async/throws variant — must run before sync adapter
            new MethodGenericBridgeAdapter(),              // Method-level generic params via existential opening
            new OptionalClosureBypassAdapter(),            // Last: narrowest scope
        ];

        /// <summary>
        /// Read-only view of the bridge dispatch table for testing and inspection.
        /// </summary>
        internal static IReadOnlyList<IMethodBridgeEmitter> BridgeEmitters => _bridgeEmitters;

        /// <summary>
        /// Records a member declined because the only wrapper that can carry it calls the Swift
        /// declaration by name with defaulted arguments left out, and Swift would then resolve that
        /// call to <paramref name="winningSibling"/> instead.
        /// </summary>
        /// <summary>
    /// Records the refusal when a constructor bridge declined because its reduced Swift call
    /// would resolve to a same-named sibling initializer. Returns false when no bridge refused.
    /// </summary>
    internal static bool TryRefuseAmbiguousSwiftCall(MethodEnvironment methodEnv, ILogger logger)
    {
        if (methodEnv.AmbiguousSwiftCallWinner is not { } winningSibling)
            return false;
        RecordAmbiguousSwiftCallSkip(methodEnv.MethodDecl, winningSibling, logger);
        return true;
    }

    /// <summary>
    /// Writes the debug-parameter shim <see cref="DefaultParameterOverloadEmitter.InstallDebugParamWrapper"/>
    /// installed, unless a constructor route has claimed the initializer: the native thunk branches to
    /// the initializer's own symbol and the <c>@_cdecl</c> constructor wrapper calls it by name, leaving
    /// the debug parameters to Swift, so neither reaches the shim and writing it would ship dead code.
    /// A method's shim is always written; its <c>@_cdecl</c> wrapper calls the shim. Callers write it
    /// only once the member is past every gate that can still decline it, with its route settled.
    /// </summary>
    internal static void WriteDebugParamShimUnlessClaimed(SwiftWriter swiftWriter, MethodEnvironment methodEnv, Action<SwiftWriter>? writeDebugParamShim)
    {
        if (writeDebugParamShim is null)
            return;
        if (methodEnv.MethodDecl.IsConstructor
            && (methodEnv.MethodDecl.UsesCdeclConstructorWrapper || methodEnv.MethodDecl.UsesNativeThunk))
            return;
        writeDebugParamShim(swiftWriter);
    }

    internal static void RecordAmbiguousSwiftCallSkip(MethodDecl method, string winningSibling, ILogger logger)
        {
            var target = SwiftOverloadCallPinning.Describe(method);
            logger.LogInformation(
                "Skipping '{Target}': its wrapper leaves defaulted arguments out, and Swift would resolve that " +
                "call to the same-named '{Sibling}' or reject it as ambiguous between the two, so the " +
                "member is not bound through that call.",
                target, winningSibling);
            ReportCollector.RecordMemberSkipped(
                method,
                SkipReason.AmbiguousSwiftOverloadCall,
                $"Without its defaulted arguments the call to '{target}' resolves to, or is ambiguous with, '{winningSibling}'.");
        }

        /// <summary>
        /// Post-processor table — ordered sequence of post-processors run after normal method emission.
        /// Ordering: DefaultParameter first (emits Swift wrappers that other overloads reference).
        /// </summary>
        private static readonly IMethodPostProcessor[] _postProcessors =
        [
            new DefaultParameterOverloadPostProcessor(),    // Must be first: emits Swift wrappers
            new CompletionHandlerPostProcessor(),           // Task-returning overloads (WU8)
            new MarkerProtocolOverloadPostProcessor(),      // Typed marker protocol overloads
            new NativeIntOverloadPostProcessor(),           // int/uint convenience overloads
            new ThrowingClosureSimplificationPostProcessor(), // Action/Func overloads for throwing closures
            new UrlStringConvenienceOverloadPostProcessor(),  // string overloads for Foundation.URL params
        ];

        /// <summary>
        /// Read-only view of the post-processor table for testing and inspection.
        /// </summary>
        internal static IReadOnlyList<IMethodPostProcessor> PostProcessors => _postProcessors;

        /// <summary>
        /// Initializes a new instance of the <see cref="MethodHandler"/> class.
        /// </summary>
        /// <param name="logger">The logger instance.</param>
        public MethodHandler(ILogger logger) : base(logger)
        {
        }

        /// <inheritdoc/>
        public IEnvironment Marshal(BaseDecl baseDecl, ITypeDatabase typeDatabase)
        {
            if (baseDecl is not MethodDecl methodDecl)
            {
                throw new ArgumentException("The provided decl must be a MethodDecl.", nameof(baseDecl));
            }
            return new MethodEnvironment(methodDecl, typeDatabase);
        }

        /// <inheritdoc/>
        public void Emit(CSharpWriter csWriter, SwiftWriter swiftWriter, IEnvironment env, Conductor conductor, TypeHandlerContext context)
        {
            var methodEnv = (MethodEnvironment)env;
            // Complete the primary artifact before independently owned native-default siblings.
            // Keep the enclosing identity (including accessor ownership and pre-debug signature)
            // so adding child overloads cannot remove this primary from the whole-scope inventory.
            using var primaryCsScope = csWriter.BeginFragment(
                csWriter.Fragments.InnermostOwner ?? FragmentOwners.ForDecl(methodEnv.MethodDecl));
            using var primarySwiftScope = swiftWriter.BeginFragment(
                swiftWriter.Fragments.InnermostOwner ?? FragmentOwners.ForDeclWrapper(methodEnv.MethodDecl));
            // Inject composition collector into existing ExistentialHandler if not already set.
            // Marshal() creates environments without the collector; Emit() has the context.
            // Must inject into the existing handler (not create a new env) because signature-building
            // code references the existing ExistentialHandler — replacing the env wouldn't update
            // the handler that was already used during Marshal().
            if (context.CompositionCollector != null)
                methodEnv.ExistentialHandler.SetCompositionCollector(context.CompositionCollector);

            // Closure-param tombstone (Layer A): unsupported closure parameter shape.
            // Emit a tombstoned-but-reachable surface (object? for the closure, throws at runtime)
            // so consumers see the API exists. See ClosureParamTombstoneEmitter for scope.
            if (methodEnv.MethodDecl.IsClosureParamTombstone)
            {
                // The tombstone records the parameter list it wrote (object? for each closure),
                // which the member's manifest and declaration keys then spell.
                methodEnv.EmissionContext = context.GetEmissionContext();
                ClosureParamTombstoneEmitter.Emit(csWriter, methodEnv);
                methodEnv.MethodDecl.MarkEmitted();
                // Declared, not callable: reported as a skip, never as bound surface.
                ReportCollector.RecordClosureParamTombstone(methodEnv.MethodDecl);
                ReportCollector.RecordClosureTombstoneTypeReferences(methodEnv.MethodDecl);
                return;
            }

            // Register the per-module SBW_CreateError_{module} helper if this method has a
            // throwing-closure parameter, BEFORE any leaf Swift-wrapper emitter or the C#
            // binding's wrapper-symbol contract check. Covers every wrapper path uniformly
            // (cdecl method wrapper, optional-pointer/_optbuf, closure-cdecl, and the
            // default-parameter post-processor shims) so the C# throwing-closure callback's
            // SBW_CreateError reference is always satisfied. See SwiftErrorMintEmitter.EmitForMethodIfNeeded.
            SwiftErrorMintEmitter.EmitForMethodIfNeeded(swiftWriter, methodEnv, context.GetEmissionContext());

            // Phases 3-5 (thunk closure, protocol constraints, bound generic skip gates)
            // are now in MemberValidationPipeline. Only existential type argument
            // accumulation remains here — it feeds bypass/bridge fallback logic.

            var isAccessor = methodEnv.MethodDecl.IsAccessor;

            // Existential state accumulated by validation loop, passed to bridge dispatch table.
            // Declared at method scope so BridgeEmitterContext can reference them for both accessor
            // and non-accessor paths (accessors skip validation, so these stay at defaults).
            bool hasMethodExistentialArg = false;
            string? firstMethodExistentialType = null;

            if (!isAccessor)
            {
                foreach (var argument in methodEnv.MethodDecl.CSSignature)
                {
                    if (!methodEnv.BoundGenericsHandler.IsBoundGeneric(argument))
                        continue;

                    // Array<any P.Type> with known hint conformers — handled by
                    // MetatypeArrayBridgeAdapter (free functions only in the MVP). Narrow
                    // the bypass to bridge-eligible methods so ineligible ones (constructors,
                    // instance methods) fall through to the existential-skip path instead of
                    // emitting a broken wrapper.
                    if (BoundGenericsHandler.IsArrayOfExistentialMetatypes(
                            argument.SwiftTypeSpec,
                            methodEnv.MethodDecl.ModuleDecl?.Name,
                            out _) &&
                        MetatypeArrayBridgeEmitter.IsEligible(methodEnv.MethodDecl))
                        continue;

                    if (methodEnv.BoundGenericsHandler.TryGetFirstUnsupportedExistentialTypeArgument(argument.SwiftTypeSpec, out var existentialType))
                    {
                        // Accumulate for bypass attempt instead of returning immediately
                        hasMethodExistentialArg = true;
                        firstMethodExistentialType ??= existentialType;
                        continue;
                    }

                    // B6: Catch supported existentials in non-container bound generics.
                    // Array<any Protocol>, Dictionary<K, any Protocol>, and Optional<any Protocol>
                    // have dedicated existential handling via TypeProjectionFactory → ExistentialProjection.
                    // Other types fall to generic marshalling which produces a type mismatch.
                    if (methodEnv.BoundGenericsHandler.TryGetFirstExistentialTypeArgument(argument.SwiftTypeSpec, out var supportedExistentialType))
                    {
                        if (!methodEnv.BoundGenericsHandler.IsContainerWithSupportedDirectExistential(argument.SwiftTypeSpec))
                        {
                            // Accumulate for bypass attempt instead of returning immediately
                            hasMethodExistentialArg = true;
                            firstMethodExistentialType ??= supportedExistentialType.ToString();
                            continue;
                        }
                    }
                }
            }

            // B2: Bridge dispatch table — try each bridge adapter in order.
            // Non-null result means the method was handled (emitted or explicitly skipped).
            // On success, set WasEmitted and record the bridge; on skip, just return.
            // Accessors skip bridges (all adapters guard !isAccessor via eligibility checks).
            //
            // Bridge emitters that write SBW_… P/Invoke declarations participate in the
            // in-band wrapper-symbol contract — `EnforceWrapperContract` is set on their
            // PInvokeEmissionInfo, so an unregistered SBW_ entry point throws here.
            // Catch the throw, roll the bridge's partial output back out of the buffer, and
            // route it through HandleSkip: it records the skip and writes the `// Unsupported`
            // marker for the orphan caller, the same way PInvokeEmitter does for the canonical path.
            if (!isAccessor)
            {
                methodEnv.EmissionContext = context.GetEmissionContext();
                var bridgeContext = new BridgeEmitterContext(
                    csWriter, swiftWriter, methodEnv, _logger, context.GetEmissionContext(),
                    hasMethodExistentialArg, firstMethodExistentialType);

                foreach (var bridge in _bridgeEmitters)
                {
                    BridgeEmitResult? result;
                    // Transactional rollback (bridge site): each bridge derives its own
                    // SBW_/SBSW_ symbol inside TryEmit, so checkpoint before the attempt and
                    // roll that bridge's partial output back out on the eager contract throw.
                    var bridgeTransaction = MemberEmissionTransaction.Begin(csWriter, swiftWriter, context.GetEmissionContext(), methodEnv);
                    try
                    {
                        result = bridge.TryEmit(bridgeContext);
                    }
                    catch (WrapperSymbolContractException ex)
                    {
                        WrapperSymbolContractGate.ReportKeptWrapperBlock(bridgeTransaction.Rollback(), methodEnv, ex.EntryPoint, _logger);
                        WrapperSymbolContractGate.HandleSkip(methodEnv, ex.EntryPoint, csWriter, _logger);
                        return;
                    }
                    if (result == null && methodEnv.AmbiguousSwiftCallWinner is { } winningSibling)
                    {
                        // The bridge that owns this shape would have to call a same-named sibling.
                        bridgeTransaction.Rollback();
                        RecordAmbiguousSwiftCallSkip(methodEnv.MethodDecl, winningSibling, _logger);
                        return;
                    }
                    if (result != null)
                    {
                        if (result.WasEmitted)
                        {
                            methodEnv.MethodDecl.MarkEmitted();
                            ReportCollector.RecordMemberWrapped(
                                BindingItemKind.Method, methodEnv.MethodDecl.Name,
                                methodEnv.MethodDecl.MangledName, methodEnv.MethodDecl.ParentDecl,
                                result.BridgeName, result.Description,
                                emittedName: methodEnv.CSharpMethodName);
                        }
                        // The typed marker overloads are their own pipeline: each conformer gets
                        // its overload or a row whether the bridge emitted the member or refused it.
                        MarkerProtocolOverloadEmitter.EmitOverloads(csWriter, swiftWriter, methodEnv.MethodDecl,
                            methodEnv, methodEnv.ParentDecl as TypeDecl, context.MarkerProtocolConformances);
                        return;
                    }
                }
            }

            // ══════════════════════════════════════════════════════════════
            // PHASE 1: FLAG SETTING — all BEFORE SignatureHandler creation.
            // UsesCdeclMethodWrapper and related flags are consumed by SignatureHandler,
            // WrapperEmitter, and PInvokeEmitter. All must be set before line creating SignatureHandler.
            // ══════════════════════════════════════════════════════════════

            // Save original mangled name before any wrapper changes it.
            var originalMangledName = methodEnv.MethodDecl.MangledName;

            // Check for debug params BEFORE EmitDebugParamWrapper removes them from CSSignature.
            // The predicate is shared with WrapperValidation.IsAsyncCdeclEligible: installing this
            // wrapper sets UsesWrapperLibrary, which makes the later async promotion branch decline,
            // so a pre-emission predictor must see the same install coming.
            bool hadDebugParams = DefaultParameterOverloadEmitter.WillInstallDebugParamWrapper(methodEnv.MethodDecl);

            // Install the Swift wrapper for methods with debug params (#file, #line, etc.)
            // Must happen before SignatureHandler — updates MangledName + UsesWrapperLibrary. Its text
            // is written once the constructor routes below have declined a constructor.
            Action<SwiftWriter>? writeDebugParamShim = null;
            if (hadDebugParams)
            {
                // The shim leaves the debug parameters out; decline the member when that call would
                // reach a same-named sibling instead.
                if (DefaultParameterOverloadEmitter.DebugParamCallWinner(methodEnv.MethodDecl, methodEnv.TypeDatabase) is { } debugCallWinner)
                {
                    RecordAmbiguousSwiftCallSkip(methodEnv.MethodDecl, debugCallWinner, _logger);
                    return;
                }
                writeDebugParamShim = DefaultParameterOverloadEmitter.InstallDebugParamWrapper(methodEnv);
            }

            // Try native ARM64 thunk for constructors (preferred over @_cdecl).
            // Class constructors: allocating init returns pointer in x0 (no indirect result).
            string? originalMangledNameForCtor = null;
            if (methodEnv.MethodDecl.IsConstructor && NativeThunkEmitter.ShouldEmitThunk(methodEnv))
            {
                var parentType_ = methodEnv.ParentDecl as TypeDecl;
                string moduleName = parentType_?.SwiftTypeName.Module ?? "";
                var thunkSymbol = NativeThunkEmitter.GetThunkSymbol(methodEnv.MethodDecl, moduleName);
                originalMangledNameForCtor = methodEnv.MethodDecl.MangledName;
                methodEnv.MethodDecl.WrapperStrategy = WrapperStrategy.NativeThunk;
                methodEnv.MethodDecl.UsesWrapperLibrary = true;
                methodEnv.PromoteSymbol(thunkSymbol);
            }
            // Fall back to @_cdecl constructor wrapper.
            // SignatureHandler reads UsesCdeclConstructorWrapper to decide SwiftIndirectResult vs IntPtr
            // and MangledName to compute the P/Invoke method name via GetPInvokeName().
            else if (WrapperValidation.DetermineConstructorWrapperDecision(methodEnv) == WrapperDecision.WrapperRequired)
            {
                var parentType_ = methodEnv.ParentDecl as TypeDecl;
                var cdeclSymbol = ConstructorWrapperEmitter.GetConstructorSymbolName(
                    parentType_!.SwiftTypeName.Module,
                    parentType_.Name,
                    methodEnv.MethodDecl.MangledName);
                originalMangledNameForCtor = methodEnv.MethodDecl.MangledName;
                methodEnv.MethodDecl.UsesCdeclConstructorWrapper = true;
                methodEnv.MethodDecl.UsesWrapperLibrary = true;
                methodEnv.PromoteSymbol(cdeclSymbol);

                // Mark if this @_cdecl constructor wrapper handles closure params inline
                if (methodEnv.MethodDecl.CSSignature.Skip(1).Any(methodEnv.ClosureHandler.IsClosure))
                    methodEnv.MethodDecl.HasClosureParams = true;
            }

            // Debug param + @_cdecl: check if the debug-param-wrapped method qualifies for @_cdecl.
            // EmitDebugParamWrapper already set UsesWrapperLibrary=true which blocks ShouldEmitWrapper,
            // so temporarily clear it. The debug @_silgen_name wrapper becomes the silgenTarget.
            // NOTE: hadDebugParams was captured BEFORE EmitDebugParamWrapper removed debug params
            // from CSSignature, because HasDebugParameters scans CSSignature.
            string? debugSilgenTarget = null;
            if (hadDebugParams &&
                methodEnv.MethodDecl.UsesWrapperLibrary &&
                !methodEnv.MethodDecl.UsesCdeclConstructorWrapper &&
                !methodEnv.MethodDecl.UsesNativeThunk)
            {
                methodEnv.MethodDecl.UsesWrapperLibrary = false;
                // Method-own generics are excluded here even when the wrapper decision admits them:
                // this path routes the wrapper body through a `_dbg_` @_silgen_name shim, and the
                // opening wrapper calls the Swift member by name so it can pass the opened type
                // argument. Combining the two is a shape of its own; these members keep the direct
                // route until it exists.
                bool debugCdeclEligible = !WrapperValidation.HasMethodOwnGenericParameters(methodEnv.MethodDecl)
                    && WrapperValidation.DetermineMethodWrapperDecision(methodEnv) == WrapperDecision.WrapperRequired;
                methodEnv.MethodDecl.UsesWrapperLibrary = true;

                if (debugCdeclEligible)
                {
                    var hash = EmitterUtility.DeterministicHash8(originalMangledName);
                    debugSilgenTarget = $"_dbg_{methodEnv.MethodDecl.GetSwiftName()}_{hash}";

                    var parentType_ = methodEnv.ParentDecl as TypeDecl;
                    var parentModule = methodEnv.ParentDecl as ModuleDecl;
                    string moduleName = parentType_?.SwiftTypeName.Module ?? parentModule?.Name ?? "";
                    string typeName = parentType_?.Name ?? "Free";
                    var cdeclSymbol = MethodWrapperEmitter.GetMethodSymbolName(
                        moduleName, typeName,
                        methodEnv.MethodDecl.Name,
                        methodEnv.MethodDecl.MangledName);
                    methodEnv.MethodDecl.UsesCdeclMethodWrapper = true;
                    methodEnv.PromoteSymbol(cdeclSymbol);
                }
            }

            // Try native ARM64 thunk for methods (preferred over @_cdecl).
            // Must come after constructor wrapper check (mutually exclusive).
            // Skip if any other wrapper strategy is already set.
            string? originalMangledNameForThunk = null;
            if (!methodEnv.MethodDecl.IsConstructor &&
                !methodEnv.MethodDecl.UsesCdeclPropertyWrapper &&
                !methodEnv.MethodDecl.UsesCdeclConstructorWrapper &&
                !methodEnv.MethodDecl.UsesCdeclMethodWrapper &&
                !methodEnv.MethodDecl.UsesNativeThunk &&
                NativeThunkEmitter.ShouldEmitThunk(methodEnv))
            {
                var parentType_ = methodEnv.ParentDecl as TypeDecl;
                var parentModule = methodEnv.ParentDecl as ModuleDecl;
                string moduleName = parentType_?.SwiftTypeName.Module ?? parentModule?.Name ?? "";
                var thunkSymbol = NativeThunkEmitter.GetThunkSymbol(methodEnv.MethodDecl, moduleName);
                originalMangledNameForThunk = methodEnv.MethodDecl.MangledName;
                methodEnv.MethodDecl.WrapperStrategy = WrapperStrategy.NativeThunk;
                methodEnv.MethodDecl.UsesWrapperLibrary = true;
                methodEnv.PromoteSymbol(thunkSymbol);
            }
            // Fall back to @_cdecl method wrapper if thunk is not available.
            // All eligible methods get @_cdecl wrappers — CallConvSwift is eliminated.
            else if (!methodEnv.MethodDecl.IsConstructor &&
                !methodEnv.MethodDecl.UsesCdeclPropertyWrapper &&
                !methodEnv.MethodDecl.UsesCdeclConstructorWrapper &&
                !methodEnv.MethodDecl.UsesCdeclMethodWrapper && // Not already set by debug-param path
                !methodEnv.MethodDecl.UsesNativeThunk &&
                WrapperValidation.DetermineMethodWrapperDecision(methodEnv) == WrapperDecision.WrapperRequired)
            {
                var parentType_ = methodEnv.ParentDecl as TypeDecl;
                var parentModule = methodEnv.ParentDecl as ModuleDecl;
                string moduleName = parentType_?.SwiftTypeName.Module ?? parentModule?.Name ?? "";
                string typeName = parentType_?.Name ?? "Free";
                var cdeclSymbol = MethodWrapperEmitter.GetMethodSymbolName(
                    moduleName, typeName,
                    methodEnv.MethodDecl.Name,
                    methodEnv.MethodDecl.MangledName);
                methodEnv.MethodDecl.UsesCdeclMethodWrapper = true;
                methodEnv.MethodDecl.UsesWrapperLibrary = true;
                methodEnv.PromoteSymbol(cdeclSymbol);

                // A member with its own generic parameters has no C-callable ABI to wrap directly:
                // its wrapper is a free @_cdecl that takes the type-argument metadata as ordinary
                // pointers and re-enters the generic context by opening them. Recorded explicitly
                // so the signature contract, the P/Invoke emitter and the marshal plan all see the
                // same route, and so a decl synthesized elsewhere cannot land on it by accident.
                if (MethodLevelGenericOpening.IsOpenable(methodEnv))
                    methodEnv.MethodDecl.UsesMethodLevelGenericOpening = true;

                // Mark if this @_cdecl method wrapper handles closure params inline
                if (methodEnv.MethodDecl.CSSignature.Skip(1).Any(methodEnv.ClosureHandler.IsClosure))
                    methodEnv.MethodDecl.HasClosureParams = true;
            }

            // Closure wrapper + @_cdecl: set flags BEFORE SignatureHandler.
            // NeedsClosureCdeclWrapper() already excludes async methods and opaque return methods.
            // ONLY set flags when no other generator owns the wrapper.
            bool needsClosureWrapper = false;
            bool closureCdecl = false;
            if (!methodEnv.MethodDecl.UsesWrapperLibrary &&
                !methodEnv.MethodDecl.IsModuleInternal &&
                ClosureEmitter.NeedsClosureCdeclWrapper(methodEnv.MethodDecl, methodEnv.ClosureHandler))
            {
                needsClosureWrapper = true;
                methodEnv.MethodDecl.HasClosureCdeclWrapper = true;
                methodEnv.MethodDecl.UsesWrapperLibrary = true;
                methodEnv.MethodDecl.UsesFreeFunctionWrapper = true;

                closureCdecl = ClosureEmitter.CanConvertToCdecl(methodEnv);
                if (closureCdecl)
                {
                    var parentType_ = methodEnv.ParentDecl as TypeDecl;
                    var parentModule = methodEnv.ParentDecl as ModuleDecl;
                    string moduleName = parentType_?.SwiftTypeName.Module ?? parentModule?.Name ?? "";
                    string typeName = parentType_?.Name ?? "Free";
                    var cdeclSymbol = MethodWrapperEmitter.GetMethodSymbolName(
                        moduleName, typeName,
                        methodEnv.MethodDecl.Name,
                        methodEnv.MethodDecl.MangledName);
                    methodEnv.MethodDecl.UsesCdeclMethodWrapper = true;
                    methodEnv.PromoteSymbol(cdeclSymbol);
                }
            }

            // Optional pointer wrapper + @_cdecl: set flags BEFORE SignatureHandler.
            var parentTypeDecl = methodEnv.ParentDecl as TypeDecl;
            bool needsOptionalPointerWrapper = false;
            bool optPtrCdecl = false;
            // DynamicSelf returns can't be expressed in a free function (@_silgen_name / @_cdecl),
            // so skip the optional pointer wrapper path for those methods.
            // Check at any depth: Optional<Self> also contains DynamicSelf and produces
            // ObjC type names that may not be resolvable in standalone wrapper compilation.
            var returnSpec = methodEnv.MethodDecl.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
            bool hasDynamicSelfReturn = returnSpec?.HasDynamicSelf == true;
            // Method-own generic params (not inherited from the parent) can't be expressed in the
            // @_silgen_name/@_cdecl optional-pointer wrapper signature — the wrapper references
            // the generic parameter names (e.g. `Plaintext`, `AuthenticatedData`) without declaring
            // them, and Swift fails with "cannot find type 'Plaintext' in scope".
            var parentTypeParamNames = parentTypeDecl?.IsGeneric == true
                ? new HashSet<string>(parentTypeDecl.GenericParameters.Select(p => p.TypeName))
                : new HashSet<string>();
            bool hasMethodOwnGenericParams = methodEnv.MethodDecl.GenericParameters
                .Any(p => !parentTypeParamNames.Contains(p.TypeName));

            // Inout-ABI-mismatch check: OptionalPointerWrapperEmitter only special-cases the
            // large-Optional param(s) it exists for — every OTHER parameter (including an inout
            // one) is declared using its plain native Swift type with no IsInOut awareness at
            // all (unlike MethodWrapperEmitter/HasCdeclCompatibleFunctionShape, which this method
            // never reaches once UsesWrapperLibrary is set below). A sibling `inout` parameter
            // whose type can't be safely round-tripped (String, class/ObjC-bridged, non-frozen,
            // etc. — see HasInoutWithAbiMismatch) would silently lose its `inout`, producing a
            // wrapper that declares the parameter as an immutable `let` while the real Swift
            // method requires `inout` — a Swift compile error in the emitted wrapper. Decline
            // here so the method falls through to the raw CallConvSwift P/Invoke path instead,
            // which already forwards inout params via `ref` (PInvokeEmitter.cs).
            // Parent-visibility check: the wrapper compiles as a separate client module, so its
            // body can only name what that module can see. A public member on a
            // @usableFromInline internal parent is just as unspellable as an internal member —
            // the wrapper would have to reconstruct `self` through a type name that does not
            // exist outside the defining module. Checking only the member's own flag lets such a
            // member set HasOptionalPointerWrapper and emit a P/Invoke against an `_optbuf`
            // symbol that the wrapper source can then never define, leaving a dangling reference
            // the wrapper-symbol audit reports as SWIFTBIND108 and the generator exits non-zero
            // on. Declining here routes the member to the direct path instead, where the ABI
            // floor can classify it honestly.
            if (!methodEnv.MethodDecl.UsesWrapperLibrary &&
                !methodEnv.MethodDecl.IsAsync &&
                !methodEnv.MethodDecl.IsModuleInternal &&
                !WrapperValidation.IsParentTypeModuleInternal(methodEnv) &&
                !hasDynamicSelfReturn &&
                !WrapperValidation.HasRawGenericTypeParams(methodEnv.MethodDecl) &&
                !hasMethodOwnGenericParams &&
                !_requiresOpaqueReturn(methodEnv) &&
                parentTypeDecl?.IsGeneric != true &&
                !WrapperValidation.HasInoutWithAbiMismatch(methodEnv) &&
                (methodEnv.BoundGenericsHandler.HasLargeOptionalParams(methodEnv.MethodDecl) ||
                 methodEnv.BoundGenericsHandler.IsLargeOptionalReturn(methodEnv.MethodDecl)))
            {
                needsOptionalPointerWrapper = true;
                methodEnv.MethodDecl.HasOptionalPointerWrapper = true;
                methodEnv.MethodDecl.UsesWrapperLibrary = true;
                methodEnv.MethodDecl.UsesFreeFunctionWrapper = true;

                optPtrCdecl = OptionalPointerWrapperEmitter.CanConvertToCdecl(methodEnv);
                if (optPtrCdecl)
                {
                    var parentType_ = methodEnv.ParentDecl as TypeDecl;
                    var parentModule = methodEnv.ParentDecl as ModuleDecl;
                    string moduleName = parentType_?.SwiftTypeName.Module ?? parentModule?.Name ?? "";
                    string typeName = parentType_?.Name ?? "Free";
                    var cdeclSymbol = MethodWrapperEmitter.GetMethodSymbolName(
                        moduleName, typeName,
                        methodEnv.MethodDecl.Name,
                        methodEnv.MethodDecl.MangledName);
                    methodEnv.MethodDecl.UsesCdeclMethodWrapper = true;
                    methodEnv.PromoteSymbol(cdeclSymbol);
                }
            }

            // Async @_cdecl eligibility — must run BEFORE SignatureHandler creation.
            // Can't use ShouldEmitWrapper (gate 7 rejects async), so this rides its own predicate.
            // That predicate is shared with WrapperValidation.WillPromoteToCdeclMethodWrapper so a
            // pre-emission caller (e.g. conformance selection, which runs before this line) reaches
            // the same verdict this branch will — inlining it here again would let them drift.
            bool asyncCdeclEligible = WrapperValidation.IsAsyncCdeclEligible(methodEnv);
            if (asyncCdeclEligible)
            {
                var parentType_ = methodEnv.ParentDecl as TypeDecl;
                var parentModule = methodEnv.ParentDecl as ModuleDecl;
                string moduleName = parentType_?.SwiftTypeName.Module ?? parentModule?.Name ?? "";
                string typeName = parentType_?.Name ?? "Free";
                var cdeclSymbol = MethodWrapperEmitter.GetMethodSymbolName(
                    moduleName, typeName,
                    methodEnv.MethodDecl.Name,
                    methodEnv.MethodDecl.MangledName);
                methodEnv.MethodDecl.UsesCdeclMethodWrapper = true;
                methodEnv.PromoteSymbol(cdeclSymbol);

                // Same flag the synchronous @_cdecl promotion sets: it is what makes
                // HasCdeclClosureMarshalling true, which routes every closure param through the
                // (funcPtr, context) pointer pair instead of the legacy by-value SwiftClosureData.
                // SwiftClosureData is a 2-word struct that only lines up when the P/Invoke calls a
                // real Swift function with CallConvSwift; against a @_cdecl wrapper the Swift side
                // declares a single pointer, so the two signatures disagree on register count.
                // Baseline async closures are unaffected — every consumer of this flag tests them
                // on an earlier branch and routes them through the (context, startFunc) bridge.
                if (methodEnv.MethodDecl.CSSignature.Skip(1).Any(methodEnv.ClosureHandler.IsClosure))
                    methodEnv.MethodDecl.HasClosureParams = true;
            }

            // Log when a method in xcframework mode has no wrapper or thunk.
            // Makes silent fallbacks visible for debugging wrapper coverage gaps.
            if (!methodEnv.MethodDecl.UsesCdeclWrapper &&
                !methodEnv.MethodDecl.UsesNativeThunk &&
                !methodEnv.MethodDecl.UsesWrapperLibrary &&
                !methodEnv.MethodDecl.IsAccessor &&
                !isAccessor &&
                WrapperValidation.IsXCFrameworkMode(methodEnv.TypeDatabase))
            {
                var reason = WrapperValidation.GetWrapperRejectionReason(methodEnv);
                if (reason != null)
                {
                    _logger.LogDebug("Method {MethodName} on {ParentName}: no wrapper/thunk available ({Reason})",
                        methodEnv.MethodDecl.Name,
                        methodEnv.ParentDecl?.Name ?? "free",
                        reason);
                }
            }

            // ══════════════════════════════════════════════════════════════
            // PHASE 2: PIPELINE — reads flags, emits code.
            // All @_cdecl flags are locked above this point.
            // ══════════════════════════════════════════════════════════════

            // Note: methods with CallConvSwift + non-blittable parameters (SafeHandle) will
            // crash at runtime with InvalidProgramException. They are still emitted (suppression
            // would break protocol conformance CS0535). Do NOT call RecordMemberSkipped here —
            // the member IS emitted, and marking it skipped prevents RecordMemberEmitted from
            // tracking it, causing incorrect coverage data.

            // Async-throwing closure bridge eligibility: the P/Invoke layer emits
            // (context, startFunc) for every async-throwing closure, but the matching
            // Swift @_cdecl adapter is only produced when the method was promoted
            // to a @_cdecl wrapper AND the outer method is async throws AND the closure
            // has the baseline shape. If any of those fail, the P/Invoke disagrees with
            // the Swift side on the parameter ABI. Skip the method cleanly here.
            if (!isAccessor && WrapperValidation.HasUnbridgeableAsyncThrowingClosure(methodEnv))
            {
                ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.UnsupportedSignature, "Async-throwing closure parameter cannot be bridged (non-baseline shape or outer method is not a @_cdecl async-throws wrapper).");
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name, BindingItemKind.Method, SkipReason.UnsupportedSignature, "unbridgeable async-throwing closure", containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            // ABI-unsafe direct PInvoke gate: fires for async methods that reach the legacy
            // CallConvSwift direct-PInvoke path carrying a feature it cannot service correctly
            // (method-level generics, async closure/existential params). Async methods on a
            // generic *parent* are NOT caught here — they arrive with UsesWrapperLibrary set
            // (a @_silgen_name wrapper is emitted) and are suppressed at their source in
            // MemberValidationPipeline, because that wrapper's self + parent-type
            // metadata cannot be threaded through a fixed CallConvSwift signature.
            // See WrapperValidation.IsSkippedWrapperDirectPInvoke.
            if (!isAccessor && WrapperValidation.IsSkippedWrapperDirectPInvoke(methodEnv))
            {
                ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.UnsupportedSignature,
                    "Async method without @_cdecl wrapper — direct CallConvSwift on Swift async ABI is unsafe.");
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name, BindingItemKind.Method, SkipReason.UnsupportedSignature, "wrapper not emitted; direct call would be ABI-unsafe", containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            // Mixed generic tuple return gate: a tuple return mixing bare generic parameters with
            // concrete or bound-generic elements (e.g. (T, Int), (Array<T>, T), (T, T?)) lowers
            // element-wise in Swift's ABI — each address-only element gets its own leading
            // indirect-result pointer while loadable elements return direct in result registers.
            // The direct-symbol P/Invoke this path would emit models neither that split nor the
            // uniform all-bare multi-@out shape, so the call would mis-bind registers (arguments
            // clobbered, result read from an unwritten buffer). Skip the member rather than emit
            // a binding with a wrong ABI. Uniform all-bare tuples (T, U) stay emitted via the
            // multi-@out branch; async mixed tuples flatten through the async callback path.
            if (!isAccessor && MarshallingHelpers.IsUnmodeledMixedGenericTupleReturn(methodEnv))
            {
                ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.UnsupportedSignature,
                    "Generic tuple return mixes bare generic parameters with concrete/bound-generic elements — Swift lowers each address-only element to its own indirect-result register while loadable elements return direct, a split the direct-call P/Invoke cannot express.");
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name, BindingItemKind.Method, SkipReason.UnsupportedSignature, "mixed generic tuple return has a per-element indirect/direct ABI the P/Invoke cannot express", containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            // The same split for an address-only element that is not a bare generic parameter: a
            // resilient struct, an `any P` or an `Any` beside loadable elements is its own leading
            // indirect-result argument, which a ValueTuple-returning direct import does not pass.
            // Accessors are refused before this point: a tuple-typed property type does not resolve,
            // MemberValidationPipeline refuses a tuple subscript unless every element is primitive,
            // and an Optional tuple accessor is declared as a throwing stub (NonBlittableCallConvSwift).
            if (!isAccessor && MarshallingHelpers.IsUnmodeledAddressOnlyTupleReturn(methodEnv, out var addressOnlyElement))
            {
                ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.UnsupportedSignature,
                    $"Tuple return element '{addressOnlyElement}' is address-only: Swift returns it through its own leading indirect-result argument while the loadable elements return direct, a split the direct-call P/Invoke cannot express.");
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name, BindingItemKind.Method, SkipReason.UnsupportedSignature, $"tuple return element '{addressOnlyElement}' is address-only; its per-element indirect result has no direct-call P/Invoke shape", containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            // A tuple result with an existential element whose layout no tuple read models (class-bound,
            // @objc, AnyObject, any Error): the @_cdecl wrapper stores it in the tuple's own layout and
            // the read would take its reference for an opaque container. Async results are read from
            // the same element shapes, so both are refused.
            if (methodEnv.MethodDecl.UsesCdeclWrapper
                && WrapperEmitter.FindUnreadableTupleExistentialElement(methodEnv.MethodDecl.CSSignature.First().SwiftTypeSpec,
                    methodEnv.ExistentialHandler, methodEnv.TypeDatabase) is { } unreadableExistential)
            {
                var spelled = unreadableExistential.ToString(true);
                ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.UnsupportedExistential,
                    $"Tuple return element '{spelled}' is an existential whose layout (a class reference, an Objective-C object or an error box) no tuple read models; only an opaque existential container is read out of a tuple.");
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name,
                    isAccessor ? BindingItemKind.Property : BindingItemKind.Method, SkipReason.UnsupportedExistential,
                    $"tuple return element '{spelled}' has an existential layout no tuple read models", containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            // Consumed ~Copyable hand-over is a property of the ROUTE, not of the wrapper flag: the
            // move that empties the caller's buffer lives in the @_cdecl wrapper, so a signature
            // that declines the wrapper for some OTHER reason leaves the value destroyed by the
            // callee's deinit and again by its value witness on return. Both compilers accept that
            // emission, so it is refused here rather than left to the verify-recover loop. Runs
            // after the wrapper flags are locked and before SignatureHandler, like the gates above.
            if (WrapperValidation.ConsumesNonCopyableWithoutMoveCapableRoute(methodEnv, out var ncOffending))
            {
                ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.NonCopyableWithoutMoveCapableRoute,
                    WrapperValidation.DescribeNonCopyableWithoutMoveCapableRoute(ncOffending));
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name,
                    isAccessor ? BindingItemKind.Property : BindingItemKind.Method,
                    SkipReason.NonCopyableWithoutMoveCapableRoute,
                    $"'{ncOffending}' is consumed but no wrapper is emitted to move it",
                    containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            // An own-generic `T.Type` parameter is elided from both C# signatures on the promise
            // that the opening wrapper forwards it. A member that ends on any other route would
            // call its Swift target one argument short, so it is refused here, by name.
            if (!isAccessor
                && !MethodLevelGenericOpening.AppliesTo(methodEnv)
                && methodEnv.MethodDecl.CSSignature.Skip(1).FirstOrDefault(a =>
                    MethodLevelGenericOpening.IsElidedMetatypeArgument(methodEnv, a)) is { } strandedMetatype)
            {
                var detail = $"Metatype parameter '{NameProvider.GetCSharpParameterName(strandedMetatype)}' "
                    + $"({strandedMetatype.SwiftTypeSpec}) is carried by the generic argument only on the "
                    + "method-level generic opening wrapper, which this member does not route through.";
                ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.UnsupportedSignature, detail);
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name, BindingItemKind.Method,
                    SkipReason.UnsupportedSignature, detail, containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }

            var signatureHandler = new SignatureHandler(methodEnv);

            if (signatureHandler.GetWrapperSignature().ContainsPlaceholder)
            {
                _logger.LogWarning($"Method {methodEnv.MethodDecl.Name} has unsupported signature: ({signatureHandler.GetWrapperSignature().ParametersString()}) -> {signatureHandler.GetWrapperSignature().ReturnType} [params: {string.Join(", ", signatureHandler.GetWrapperSignature().Parameters.Select(p => $"{p.Type}:{p.Name}"))}]");
                if (!isAccessor)
                {
                    ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.UnsupportedSignature,
                        "Method signature contains unsupported placeholder type."
                            + MethodLevelGenericOpening.DescribeUnsupportedMetatypeParameters(methodEnv)
                            + UnresolvedAppleTypes.DescribeSuffix(
                                methodEnv.MethodDecl, methodEnv.TypeDatabase, methodEnv.MethodDecl.ModuleDecl?.Name));
                    // A placeholder confined to a trailing defaulted parameter is recoverable: a
                    // truncated overload that omits the unbindable tail still binds (Swift supplies
                    // the default). Only emit the loud "unsupported" drop comment when nothing
                    // recovered, so a working truncated overload never sits under a misleading notice.
                    if (!DefaultParameterOverloadEmitter.TryEmitRecoveryOverloads(csWriter, swiftWriter, methodEnv, _logger, context.GetEmissionContext()))
                        UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name, BindingItemKind.Method, SkipReason.UnsupportedSignature, "unsupported placeholder type", containingDecl: methodEnv.MethodDecl.ParentDecl);
                }
                return;
            }

            // Skip symbol cross-referencing for accessors — [Obsolete] on an accessor method
            // would cause CS0619 in the property body that calls it directly.
            if (!isAccessor)
                CheckExportedSymbol(methodEnv);

            TypeDatabaseExtensions.AnyTypeFallbackInfo? fallbackInfo = null;
            if (!isAccessor)
            {
                // Position-aware degradation: CSSignature[0] is the return. A return that projects to
                // Swift.Runtime.ExistentialUnion (a PAT-with-conformers existential in a pure-read
                // position) is NOT a degradation, so it must be excluded from BOTH the single
                // [UnsupportedSwiftType] anchor scan AND the SWIFTBIND023 degradation record. Parameter
                // positions of the SAME existential type still degrade to object (ExistentialUnion has
                // no input marshalling), so for `func f(_ a: any P) -> any P` the param keeps the marker
                // and the warning while the projected return drops both. The degradation oracle is
                // type-based and direction-blind, so this per-position exclusion is the only place that
                // can tell the two directions apart. The engine reached this handler via
                // methodEnv.EmissionContext (set above for the !isAccessor path).
                var signatureArgs = methodEnv.MethodDecl.CSSignature;
                // Single source of truth (MethodEnvironment.ReturnProjectsToExistentialUnion): a return that
                // the wrapper actually projects to union is excluded from degradation, while an ineligible
                // position (subscript/async/settable getter) still degrades + warns here, matching its object
                // signature. The SAME predicate drives the signature builder, the return-body wrapper, and the
                // [return: OriginalSwiftType] suppression, so they can never disagree.
                bool returnProjectsToUnion = methodEnv.ReturnProjectsToExistentialUnion;

                var degradedSpecs = (returnProjectsToUnion
                    ? signatureArgs.Skip(1)
                    : signatureArgs.AsEnumerable())
                    .Select(a => a.SwiftTypeSpec)
                    .ToList();

                foreach (var spec in degradedSpecs)
                {
                    if (UnsupportedSwiftTypeSupport.TryFindFallbackInfo(methodEnv.TypeDatabase, methodEnv.ClosureHandler, spec, out var foundFallbackInfo))
                    {
                        fallbackInfo = foundFallbackInfo;
                        break;
                    }
                }

                // The single [UnsupportedSwiftType] flag above (carried into WrapperEmitter via
                // fallbackInfo) names only the first degraded position, but SWIFTBIND023 promises one
                // loud warning per DISTINCT degraded existential. Record every degraded position so an
                // existential that only ever appears as a 2nd+ position is not silently degraded to
                // object; dedup makes the overlap with the flag above harmless. A union-projected return
                // is excluded above.
                UnsupportedSwiftTypeSupport.RecordExistentialDegradations(
                    context.GetEmissionContext(), methodEnv.TypeDatabase, methodEnv.ClosureHandler,
                    degradedSpecs);
            }

            // Pre-scan: flag methods that will get throwing closure simplification overloads
            // so WrapperEmitter can annotate the original with [EditorBrowsable(Never)].
            // ShouldSimplify includes dedup check (Contains, not Add) to avoid hiding the
            // original when the overload would be blocked by a signature collision.
            if (!isAccessor && ThrowingClosureSimplificationEmitter.ShouldSimplify(methodEnv))
            {
                methodEnv.MethodDecl.HasThrowingClosureSimplification = true;
            }

            // Emit Swift @_cdecl constructor wrapper AFTER signature validation, BEFORE WrapperEmitter.
            if (methodEnv.MethodDecl.UsesCdeclConstructorWrapper)
            {
                ConstructorWrapperEmitter.EmitSwiftConstructorWrapper(
                    swiftWriter, methodEnv, context.GetEmissionContext());
            }

            // Emit closure Swift wrapper (flags already set in the promotion pass)
            if (needsClosureWrapper)
            {
                ClosureEmitter.EmitClosureCdeclSwiftWrapper(swiftWriter, methodEnv, methodEnv.ParentDecl as TypeDecl,
                    useCdecl: closureCdecl, emissionContext: context.GetEmissionContext());
            }

            // Emit optional pointer Swift wrapper (flags already set in the promotion pass)
            if (needsOptionalPointerWrapper)
            {
                OptionalPointerWrapperEmitter.EmitSwiftWrapper(swiftWriter, methodEnv, methodEnv.ParentDecl as TypeDecl,
                    useCdecl: optPtrCdecl, emissionContext: context.GetEmissionContext());
            }

            // Emit native ARM64 thunk assembly for thunk-routed methods and constructors.
            // Skip if already emitted by PropertyHandler or SubscriptHandler (ThunkAssemblyEmitted flag).
            // If EmitThunk fails (lowering/metadata issue), revert to None
            // so the P/Invoke doesn't target a non-existent thunk symbol.
            if (methodEnv.MethodDecl.UsesNativeThunk && !methodEnv.MethodDecl.ThunkAssemblyEmitted)
            {
                // Use the correct original mangled name: constructor thunks store it in
                // originalMangledNameForCtor, method thunks in originalMangledNameForThunk.
                var originalMangledForThunkEmit = methodEnv.MethodDecl.IsConstructor
                    ? originalMangledNameForCtor
                    : originalMangledNameForThunk;

                var parentType_ = methodEnv.ParentDecl as TypeDecl;
                var parentModule = methodEnv.ParentDecl as ModuleDecl;
                string thunkModuleName = parentType_?.SwiftTypeName.Module ?? parentModule?.Name ?? "";
                bool emitted = NativeThunkEmitter.EmitThunk(methodEnv, thunkModuleName, context.GetEmissionContext().AssemblyBuilder, originalMangledForThunkEmit, context.GetEmissionContext().X64AssemblyBuilder);
                if (!emitted && originalMangledForThunkEmit != null)
                {
                    // Revert thunk state
                    methodEnv.PromoteSymbol(originalMangledForThunkEmit);
                    methodEnv.MethodDecl.WrapperStrategy = WrapperStrategy.None;
                    methodEnv.MethodDecl.UsesWrapperLibrary = false;

                    // Retry @_cdecl wrapper path instead of falling to WrapperStrategy.None
                    if (methodEnv.MethodDecl.IsConstructor)
                    {
                        // Constructor fallback: @_cdecl constructor wrapper
                        if (WrapperValidation.DetermineConstructorWrapperDecision(methodEnv) == WrapperDecision.WrapperRequired)
                        {
                            var cdeclSymbol = ConstructorWrapperEmitter.GetConstructorSymbolName(
                                parentType_!.SwiftTypeName.Module,
                                parentType_.Name,
                                methodEnv.MethodDecl.MangledName);
                            methodEnv.MethodDecl.UsesCdeclConstructorWrapper = true;
                            methodEnv.MethodDecl.UsesWrapperLibrary = true;
                            methodEnv.PromoteSymbol(cdeclSymbol);
                        }
                    }
                    else if (WrapperValidation.DetermineMethodWrapperDecision(methodEnv) == WrapperDecision.WrapperRequired)
                    {
                        var fallbackParentType = methodEnv.ParentDecl as TypeDecl;
                        var fallbackParentModule = methodEnv.ParentDecl as ModuleDecl;
                        string fallbackModuleName = fallbackParentType?.SwiftTypeName.Module ?? fallbackParentModule?.Name ?? "";
                        string fallbackTypeName = fallbackParentType?.Name ?? "Free";
                        var cdeclSymbol = MethodWrapperEmitter.GetMethodSymbolName(
                            fallbackModuleName, fallbackTypeName,
                            methodEnv.MethodDecl.Name,
                            methodEnv.MethodDecl.MangledName);
                        methodEnv.MethodDecl.WrapperStrategy = WrapperStrategy.CdeclMethod;
                        methodEnv.MethodDecl.UsesCdeclMethodWrapper = true;
                        methodEnv.MethodDecl.UsesWrapperLibrary = true;
                        methodEnv.PromoteSymbol(cdeclSymbol);
                    }
                }
            }

            // Track wrapper strategy and skip reasons for emission report AFTER thunk
            // emission/fallback so the report reflects the final strategy.
            if (!isAccessor)
            {
                context.GetEmissionContext().IncrementWrapperStrategy(methodEnv.MethodDecl.WrapperStrategy.ToString());
                if (!methodEnv.MethodDecl.UsesCdeclWrapper && !methodEnv.MethodDecl.UsesNativeThunk && WrapperValidation.IsXCFrameworkMode(methodEnv.TypeDatabase))
                {
                    var skipReason = WrapperValidation.GetWrapperRejectionReason(methodEnv);
                    if (skipReason != null)
                        context.GetEmissionContext().IncrementWrapperSkipReason(skipReason);
                }
            }

            // The debug-parameter shim is written only now, past every gate that can still decline
            // the member (an async closure no bridge carries, a placeholder signature, …) and once
            // the route that calls it is settled, so a declined member leaves no shim nothing calls.
            WriteDebugParamShimUnlessClaimed(swiftWriter, methodEnv, writeDebugParamShim);

            // Emit Swift @_cdecl method wrapper AFTER signature validation, BEFORE WrapperEmitter.
            // Only for standard method wrappers — closure, optional-pointer, and async paths
            // emit their own @_cdecl wrappers.
            if (methodEnv.MethodDecl.UsesCdeclMethodWrapper &&
                !methodEnv.MethodDecl.HasClosureCdeclWrapper &&
                !methodEnv.MethodDecl.HasOptionalPointerWrapper &&
                !methodEnv.MethodDecl.IsAsync)
            {
                MethodWrapperEmitter.EmitSwiftMethodWrapper(
                    swiftWriter, methodEnv, context.GetEmissionContext(),
                    silgenTarget: debugSilgenTarget,
                    silgenHasResultBuffer: debugSilgenTarget != null && methodEnv.BoundGenericsHandler.IsLargeOptionalReturn(methodEnv.MethodDecl));
            }

            // @_cdecl method wrapper: emit SBW_Free P/Invoke for string-returning methods (once per type)
            if (methodEnv.MethodDecl.UsesCdeclMethodWrapper &&
                WitnessDispatchEmitter.IsStringType(methodEnv.MethodDecl.CSSignature.First().SwiftTypeSpec))
            {
                var parentTypeDeclForFree = methodEnv.ParentDecl as TypeDecl;
                var typeKey = parentTypeDeclForFree?.SwiftTypeName?.ModuleQualifiedName
                    ?? methodEnv.MethodDecl.ModuleDecl?.Name ?? "";
                if (!Utf8SliceEmitter.HasFreePInvokeForType(typeKey, context.GetEmissionContext()))
                {
                    Utf8SliceEmitter.MarkFreePInvokeEmittedForType(typeKey, context.GetEmissionContext());
                    var moduleName = parentTypeDeclForFree?.SwiftTypeName?.Module ?? methodEnv.MethodDecl.ModuleDecl?.Name ?? "";
                    var wrapperLibPath = methodEnv.TypeDatabase.AsyncLibraryName
                        ?? methodEnv.TypeDatabase.GetLibraryPath(moduleName);
                    var freeSymbol = Utf8SliceEmitter.GetFreeSymbolName(moduleName);
                    if (methodEnv.PInvokeHelperContext != null)
                    {
                        // CS7042: LibraryImport cannot appear inside generic types.
                        // Collect into PInvokeHelperContext for emission in non-generic helper class.
                        methodEnv.PInvokeHelperContext.AddDeclaration(new PInvokeDeclaration
                        {
                            LibraryPath = wrapperLibPath,
                            EntryPoint = freeSymbol,
                            MethodName = "SBW_Free",
                            ReturnType = "void",
                            ParametersString = "IntPtr ptr",
                            UsePrivateVisibility = false,
                        });
                    }
                    else
                    {
                        PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
                        {
                            LibraryPath = wrapperLibPath,
                            EntryPoint = freeSymbol,
                            MethodName = "SBW_Free",
                            ReturnType = "void",
                            ParametersString = "IntPtr ptr",
                            CallingConvention = PInvokeCallingConvention.Cdecl,
                            Visibility = PInvokeVisibility.Private,
                        });
                        csWriter.WriteLine();
                    }
                }
            }

            // See ConstructorHandler for the contract rationale — same shape:
            // wrapper-emit registers SBW_… symbols inside EmitMethod, then
            // PInvokeEmitter consults the registry. A throw means wrapper-emit
            // silently bailed and we'd otherwise leak an unresolved P/Invoke.
            methodEnv.EmissionContext = context.GetEmissionContext();

            var wrapperEmitter = new WrapperEmitter(methodEnv, signatureHandler, fallbackInfo, context.GetEmissionContext());
            // Transactional rollback (method site): async @_cdecl wrappers register their
            // symbol inside EmitMethod, after the public signature is already written, so a
            // predict-before-emit query cannot tell a valid async method from a silent bail.
            // Checkpoint the writer, emit, and on the eager contract throw roll the orphan
            // public member back out of the buffer before recording the skip.
            var methodTransaction = MemberEmissionTransaction.Begin(csWriter, swiftWriter, context.GetEmissionContext(), methodEnv);
            try
            {
                wrapperEmitter.EmitMethod(csWriter, swiftWriter);
                // A `T?` return of a bare generic parameter cannot carry nil for a value-type T;
                // the additive `bool Try{Name}(…, out T)` beside it can.
                if (!isAccessor)
                    wrapperEmitter.TryEmitNilCapableOptionalCompanion(csWriter);
                PInvokeEmitter.EmitPInvoke(csWriter, methodEnv, signatureHandler);
            }
            catch (WrapperSymbolContractException ex)
            {
                WrapperSymbolContractGate.ReportKeptWrapperBlock(methodTransaction.Rollback(), methodEnv, ex.EntryPoint, _logger);
                WrapperSymbolContractGate.HandleSkip(methodEnv, ex.EntryPoint, csWriter, _logger);
                return;
            }
            catch (UnbridgeableAsyncClosureException ex)
            {
                // Backstop for the async-closure bridge gate in PHASE 2 above — see the
                // constructor site for the rationale.
                methodTransaction.Rollback();
                _logger.LogWarning(ex.Message);
                ReportCollector.RecordMemberSkipped(methodEnv.MethodDecl, SkipReason.UnsupportedSignature, "Async closure parameter cannot be bridged (non-baseline shape, or the containing member is not a @_cdecl async wrapper).");
                UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, methodEnv.MethodDecl.Name, BindingItemKind.Method, SkipReason.UnsupportedSignature, "unbridgeable async closure parameter", containingDecl: methodEnv.MethodDecl.ParentDecl);
                return;
            }
            methodEnv.MethodDecl.MarkEmitted();
            if (isAccessor)
            {
                ReportCollector.RecordMemberSynthesized(methodEnv.MethodDecl);
            }
            else
            {
                ReportCollector.RecordMemberEmitted(methodEnv.MethodDecl);
            }

            primaryCsScope.Dispose();
            primarySwiftScope.Dispose();

            // Post-processor table: overload generation after normal emission
            var postCtx = new PostProcessorContext(csWriter, swiftWriter, methodEnv, _logger,
                context.GetEmissionContext(), context.MarkerProtocolConformances);
            foreach (var pp in _postProcessors)
            {
                if (pp.Scope == PostProcessorScope.MethodsOnly && isAccessor)
                    continue;
                pp.TryPostProcess(postCtx);
            }

            csWriter.WriteLine();
        }

        /// <summary>
        /// Cross-references the method's P/Invoke entry point against the module's exported symbols.
        /// Sets <see cref="MethodDecl.IsMissingExportedSymbol"/> when the symbol is not found in the TBD.
        /// Must be called AFTER all wrapper-routing flags are finalized (closure Cdecl, async, etc.).
        /// </summary>
        internal static void CheckExportedSymbol(MethodEnvironment methodEnv)
        {
            var methodDecl = (MethodDecl)methodEnv.MethodDecl;
            var moduleDecl = methodDecl.ModuleDecl;
            if (moduleDecl?.ExportedSymbols == null) return;

            var (entryPoint, needsWrapperLib) = PInvokeEmitter.ComputeEntryPoint(methodEnv);
            if (needsWrapperLib) return; // Wrapper symbols are generated, not in TBD

            if (!moduleDecl.ExportedSymbols.Contains(entryPoint))
            {
                methodDecl.IsMissingExportedSymbol = true;
            }
        }

        /// <summary>
        /// Returns true when the method has an opaque return type (some Protocol).
        /// </summary>
        private static bool _requiresOpaqueReturn(MethodEnvironment methodEnv) =>
            methodEnv.MethodDecl.CSSignature.Count > 0 &&
            methodEnv.MethodDecl.CSSignature.First().SwiftTypeSpec is ProtocolListTypeSpec { IsOpaque: true };

        /// <summary>
        /// Whether a native <c>async</c> member declared beside the completion-handler method, and
        /// public in the module's interface, projects to <paramref name="asyncMethodName"/>: the name
        /// its Task overload would take. Same name, not same signature: an async twin whose optional
        /// parameters cover the overload's arguments makes a call satisfied by both ambiguous.
        /// </summary>
        private static bool NativeAsyncSiblingOwns(MethodEnvironment methodEnv, string asyncMethodName)
        {
            var methodDecl = methodEnv.MethodDecl;
            var siblings = methodDecl.ParentDecl switch
            {
                TypeDecl type => type.Methods,
                ModuleDecl module => module.Methods,
                _ => null,
            };
            if (siblings == null)
                return false;
            foreach (var sibling in siblings)
            {
                if (!sibling.IsAsync || sibling.IsConstructor || ReferenceEquals(sibling, methodDecl)
                    || sibling.IsModuleInternal || sibling.IsSpiProtected)
                    continue;
                var siblingKey = BaseHandler.GetProjectedCSharpMethodKey(
                    sibling, methodEnv.TypeDatabase, logger: null, methodEnv.SiblingPropertyNames);
                // The key is `Name[`arity](types)`; compare the name alone.
                int nameEnd = siblingKey.IndexOfAny(new[] { '(', '`' });
                if ((nameEnd < 0 ? siblingKey : siblingKey.Substring(0, nameEnd)) == asyncMethodName)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Projected-C# key for the Task-returning completion-handler overload: the primary method's
        /// parameter list minus the trailing completion closure, plus the trailing CancellationToken
        /// every async member carries. The PARAMETER portion comes from the single projected-key core
        /// (via <see cref="BaseHandler.GetProjectedCSharpMethodKey"/> on a reduced clone) so it cannot
        /// drift from the keys the dedup set already holds — this lane used to re-implement that
        /// projection inline. The NAME is taken from the authoritative emitted name
        /// (<c>MethodEnvironment.CSharpMethodName</c> + "Async") rather than re-derived from the clone:
        /// the clone has one fewer parameter and name shaping is parameter-count sensitive, so a
        /// re-derived name could disagree with the member this method actually declares. Dropping the
        /// core key's name portion also drops its method-generic arity marker, which is correct here —
        /// the emitted overload declares no generic parameter list of its own.
        /// </summary>
        private static string BuildCompletionOverloadProjectedKey(
            MethodEnvironment methodEnv, string asyncMethodName, IReadOnlyList<ArgumentDecl> forwardedParams)
        {
            var methodDecl = methodEnv.MethodDecl;
            var reducedDecl = methodDecl with
            {
                CSSignature = methodDecl.CSSignature.Take(1).Concat(forwardedParams).ToList(),
                IsAsync = true,
            };
            var coreKey = BaseHandler.GetProjectedCSharpMethodKey(
                reducedDecl, methodEnv.TypeDatabase, logger: null, methodEnv.SiblingPropertyNames);
            int open = coreKey.IndexOf('(');
            int close = coreKey.LastIndexOf(')');
            return open >= 0 && close > open
                ? asyncMethodName + coreKey.Substring(open, close - open + 1)
                : $"{asyncMethodName}(System.Threading.CancellationToken)";
        }

        /// <summary>
        /// What a bridge-emitted primary actually declares, for a Task overload that forwards to it:
        /// the non-closure parameters it takes (with their C# types) and the C# type its callback
        /// delegate gives each closure argument. The ordinary path's primary declares every
        /// parameter in its projected type and translates callback arguments through the closure
        /// handler, so it passes none; a bridge that shapes its member differently has to say how,
        /// or the overload forwards to a member that does not exist.
        /// </summary>
        internal sealed record CompletionPrimaryShape(
            IReadOnlyList<(ArgumentDecl Arg, string CsType)> ForwardedParameters,
            Func<TypeSpec, string> CallbackArgType);

        /// <summary>
        /// Emits a Task-returning overload for methods with completion handler closures.
        /// The overload calls the original method with a TCS-based lambda and returns the Task.
        /// </summary>
        internal static void TryEmitCompletionHandlerOverload(
            CSharpWriter csWriter, MethodEnvironment methodEnv, CompletionPrimaryShape? primaryShape = null)
        {
            var methodDecl = methodEnv.MethodDecl;
            var parameters = methodDecl.CSSignature.Skip(1).ToList();
            if (parameters.Count == 0)
                return;

            // Find the completion handler parameter (must be last)
            var lastParam = parameters.Last();
            if (!methodEnv.ClosureHandler.IsClosure(lastParam))
                return;

            if (!CompletionHandlerDetector.IsCompletionHandler(methodDecl, lastParam, methodEnv.ClosureHandler))
                return;

            var closureSpec = methodEnv.ClosureHandler.GetClosureTypeSpec(lastParam)!;
            var shape = CompletionHandlerDetector.GetCallbackShape(closureSpec);
            if (shape == CompletionHandlerDetector.CallbackShape.Unsupported)
                return;

            // Build the async method name
            var baseMethodName = methodEnv.CSharpMethodName;
            var asyncMethodName = baseMethodName + "Async";

            // Resolve the result type for the Task
            var resultTypeName = CompletionHandlerDetector.GetResultTypeName(
                closureSpec, shape, methodEnv.TypeDatabase, methodEnv.TypeConversionHandler,
                methodEnv.ExistentialHandler.CurrentModuleName);

            // Guard: shapes that require a result type must have one resolved
            // (e.g., bound generic Result<T, Error> with unresolvable generic args)
            if (resultTypeName == null &&
                (shape == CompletionHandlerDetector.CallbackShape.SingleResult ||
                 shape == CompletionHandlerDetector.CallbackShape.ResultWithError ||
                 shape == CompletionHandlerDetector.CallbackShape.ResultOrError))
                return;

            // Guard: verify the callback result type (as seen by the lambda) is compatible with
            // the TCS result type. The closure handler resolves types to wrapper forms (SwiftOptional<T>,
            // SwiftArray<T>) while GetResultTypeName uses idiomatic types (T?, IEnumerable<T>).
            // If they differ and no implicit conversion exists, the lambda can't pass through.
            // A Result arrives as the runtime's SwiftResult over the success carrier and the boxed
            // error; the overload reads both out of it, converting the carrier to the Task's type.
            string? resultSuccessCarrier = null;
            if (resultTypeName != null)
            {
                var resultArg = closureSpec.GetArgument(0);
                var closureArgType = primaryShape != null
                    ? primaryShape.CallbackArgType(resultArg)
                    : methodEnv.ClosureHandler.TranslateTypeSpecToCSharp(resultArg);
                bool compatible;
                if (shape == CompletionHandlerDetector.CallbackShape.ResultOrError)
                {
                    resultSuccessCarrier = GetSwiftResultOfAnyErrorSuccess(closureArgType);
                    compatible = resultSuccessCarrier != null
                        && GetCompletionSuccessReadKind(resultSuccessCarrier, resultTypeName) != CompletionSuccessRead.None;
                }
                else
                    compatible = IsCompletionResultCompatible(closureArgType, resultTypeName);
                if (!compatible)
                    return;

                // The ordinary path's callback lends an existential argument (a protocol proxy, an
                // `any Error`) over Swift's own container for the duration of the call: the wrapper
                // it builds owns nothing. A Task keeps its value after the callback returns, by
                // which time Swift has released what the wrapper points at, so such a value has no
                // honest Task projection. The closure bridge withholds the same shapes
                // (MethodClosureBridge.CompletionValueOutlivesCallback); the primary keeps the
                // callback form, where the value is read while it is alive.
                if (primaryShape == null
                    && shape is CompletionHandlerDetector.CallbackShape.SingleResult
                        or CompletionHandlerDetector.CallbackShape.ResultWithError
                    && IsBorrowedExistentialCallbackValue(resultArg, methodEnv))
                    return;
            }

            var taskType = resultTypeName != null ? $"Task<{resultTypeName}>" : "Task";
            var tcsType = resultTypeName != null ? $"TaskCompletionSource<{resultTypeName}>" : "TaskCompletionSource<bool>";
            var tcsSetResult = resultTypeName != null ? "" : "true";

            // Build non-closure parameters for the overload signature: the ones the primary takes,
            // in the types it takes them.
            var nonClosureParams = primaryShape != null
                ? primaryShape.ForwardedParameters.Select(p => p.Arg).ToList()
                : parameters.Take(parameters.Count - 1).ToList();
            var overloadParams = new List<string>();
            foreach (var p in nonClosureParams)
            {
                var csName = NameProvider.GetCSharpParameterName(p);
                if (primaryShape != null)
                {
                    overloadParams.Add($"{primaryShape.ForwardedParameters.First(f => ReferenceEquals(f.Arg, p)).CsType} {csName}");
                    continue;
                }
                var factory = new TypeProjectionFactory();
                var projection = factory.Project(p.SwiftTypeSpec, new ProjectionContext
                {
                    TypeDatabase = methodEnv.TypeDatabase,
                    IsParameter = true,
                    // This overload's parameter list is emitted alongside the primary signature, so
                    // an existential owned by a sibling module has to name that module here too —
                    // otherwise the primary compiles and the convenience overload emits a bare
                    // interface name the consuming assembly cannot resolve.
                    CurrentModuleName = methodEnv.ExistentialHandler.CurrentModuleName
                });
                string paramType;
                if (projection != null)
                    paramType = projection.PublicType;
                else if (methodEnv.TypeDatabase.TryGetTypeRecord(p.SwiftTypeSpec, out var record))
                    paramType = record.CSharpTypeName.FullyQualifiedName;
                else
                    paramType = p.SwiftTypeSpec.ToString();
                overloadParams.Add($"{paramType} {csName}");
            }
            // This overload appends a cancellation token to the signature and mints a completion
            // source, a registration and a lambda parameter for the callback value — all in scope
            // with the projected parameters copied over from the primary. A Swift signature is free
            // to spell any of them, so resolve each against those names; with no collision the
            // preferred spelling comes back unchanged.
            var overloadScope = new SyntheticNameScope(
                nonClosureParams.Select(NameProvider.GetCSharpParameterName));
            var ctName = overloadScope.Reserve("cancellationToken");
            var tcsName = overloadScope.Reserve("tcs");
            var callbackResultName = overloadScope.Reserve("result");
            var callbackErrorName = overloadScope.Reserve("error");
            var callbackErrName = overloadScope.Reserve("err");
            overloadParams.Add($"global::System.Threading.CancellationToken {ctName} = default");

            var paramString = string.Join(", ", overloadParams);
            var accessModifier = NameProvider.GetAccessModifier(methodDecl.IsSynthesizedAccessor);
            // The primary's own static decision: a free function's Task overload has to be reachable
            // through the holder type, and a static method's through its type.
            var staticModifier = methodEnv.EmitsStatic ? "static " : "";

            // Build the lambda body based on callback shape
            var callArgs = new List<string>();
            foreach (var p in nonClosureParams)
            {
                callArgs.Add(NameProvider.GetCSharpParameterName(p));
            }

            // The error shapes follow Swift's own reading of an `(Error?)` / `(T?, Error?)` handler
            // (the one its importer uses to make such a method `async throws`): a non-nil error
            // faults the Task whatever else was delivered, and otherwise the value (nil included)
            // completes it. The fault is the exception a throwing member of the module raises for
            // the same error (CompletionErrorExceptionEmitter), built inside the callback while the
            // borrowed error is alive.
            var callbackSuccessName = overloadScope.Reserve("success");
            var callbackValueName = overloadScope.Reserve("value");
            var lambdaBody = BuildCompletionLambdaBody(
                shape,
                new CompletionLambdaNames(tcsName, callbackResultName, callbackErrorName, callbackErrName,
                    callbackSuccessName, callbackValueName),
                CompletionHandlerDetector.ReportsError(shape)
                    ? CompletionErrorExceptionEmitter.UseHelper(
                        methodEnv.ExistentialHandler.CurrentModuleName ?? methodDecl.ModuleDecl?.Name,
                        methodEnv.EmissionContext, CompletionErrorExceptionEmitter.ErrorCarrier.AnyError)
                    : null,
                resultSuccessCarrier, resultTypeName);
            if (lambdaBody == null)
                return;

            // Reserve the overload's projected signature LAST — every eligibility guard above has now
            // had its chance to bail. Reserving it up front (as this lane used to) let a method that
            // never emits an async overload — unresolvable result type, incompatible callback result,
            // unhandled shape — still claim the `{Name}Async(...)` slot, which then silently suppressed
            // a genuine sibling that could have emitted under it.
            var overloadKey = BuildCompletionOverloadProjectedKey(methodEnv, asyncMethodName, nonClosureParams);

            // A native `async` sibling of the same name owns it, whichever of the two the type body
            // visits first: the dedup and ambiguity checks below only see members already emitted,
            // so a completion handler declared ahead of its async twin would take the signature (or
            // make calls to the twin ambiguous) and push the real async method, which can cancel
            // Swift, off it.
            if (NativeAsyncSiblingOwns(methodEnv, asyncMethodName))
                return;

            // Every parameter this lane writes is required except the trailing
            // `CancellationToken cancellationToken = default` it appends — so the candidate carries
            // exactly one C# optional, which is what makes it eligible to be the ambiguous partner
            // of another optional-carrying member under the same name (CS0121 at the CALLER, which
            // no gate that only compiles the binding itself can see).
            int overloadRequiredCount = Math.Max(0,
                OverloadAmbiguityGuard.ParseKey(overloadKey, 0).ParameterTypes.Count - 1);

            // Cross-producer set validity, asked before the reservation: the exact-signature dedup
            // below only catches a candidate that projects to the SAME signature as an existing
            // member, never two DIFFERENT signatures a single argument list satisfies equally well.
            // Emission is immediate-write, so the already-reserved member cannot be retracted — this
            // synthesized convenience overload is the side that yields.
            var ambiguousReservation = OverloadAmbiguityGuard.FindAmbiguousReservation(
                methodEnv.EmittedProjectedSignatures, methodEnv.ReservedOverloadShapes,
                overloadKey, overloadRequiredCount);
            if (ambiguousReservation != null)
            {
                bool candidateWasFuller =
                    OverloadAmbiguityGuard.ParseKey(overloadKey, 0).ParameterTypes.Count >
                    OverloadAmbiguityGuard.ParseKey(ambiguousReservation, 0).ParameterTypes.Count;
                methodEnv.EmissionContext?.TryRecordSuppressedAmbiguousOverload(
                    overloadKey, ambiguousReservation, candidateWasFuller);
                return;
            }

            if (methodEnv.EmittedProjectedSignatures?.Add(overloadKey) == false)
                return; // Another member already owns this projected signature.

            // Record the shape alongside the reservation: an unrecorded reservation reads back as
            // fully-required, which would make a LATER candidate that ties with this one look safe.
            OverloadAmbiguityGuard.RecordReservation(
                methodEnv.ReservedOverloadShapes, overloadKey, overloadRequiredCount);

            // The Task-returning convenience overload is a public member like any other, so it belongs
            // in the API manifest; without this entry the ABI-contract gate cannot see it change or
            // disappear. It forwards to the primary method, so it carries the primary's entry symbol.
            methodEnv.EmissionContext?.RecordApiManifestEntry(
                ModuleEmissionContext.BuildApiManifestKey(
                    methodDecl.ParentDecl, asyncMethodName, overloadKey, methodEnv.TypeDatabase),
                methodEnv.EmissionSymbol, methodDecl, methodEnv.TypeDatabase);

            callArgs.Add(lambdaBody);
            var callArgsString = string.Join(", ", callArgs);

            // Determine if void result (Task without type param requires special handling)
            var awaitResult = resultTypeName != null ? $"return await {tcsName}.Task;" : $"await {tcsName}.Task;";

            // Documentation precedes every attribute (after one it documents nothing, CS1587), and
            // documents every parameter: the cancellation token always has a tag, so a forwarded
            // parameter without one is CS1573. A forwarded parameter keeps the primary's Swift
            // description, or else says where it goes. The primary is named in prose, not by a cref:
            // a bare method-group cref is ambiguous whenever the name is overloaded (CS0419) — which
            // the primary's own trailing-default overloads alone make it — and a disambiguating
            // cref would have to respell every C# parameter type in cref syntax.
            csWriter.WriteLine("/// <summary>");
            csWriter.WriteLine($"/// Task-returning overload for <c>{baseMethodName}</c>.");
            csWriter.WriteLine("/// </summary>");
            var primaryParamDocs = XmlDocCommentEmitter.MapParameterDocs(methodDecl)
                .ToDictionary(p => p.CsName, p => p.XmlText, StringComparer.Ordinal);
            foreach (var p in nonClosureParams)
            {
                var csName = NameProvider.GetCSharpParameterName(p);
                csWriter.WriteLine(XmlDocCommentEmitter.ParamTag(csName,
                    primaryParamDocs.TryGetValue(csName, out var text) ? text : $"Passed to <c>{baseMethodName}</c>."));
            }
            csWriter.WriteLine(XmlDocCommentEmitter.ParamTag(ctName,
                XmlDocCommentEmitter.CompletionHandlerTokenParamText));
            XmlDocCommentEmitter.EmitCompletionHandlerTokenRemarks(csWriter);

            // Inherit [SupportedOSPlatform] / [ObsoletedOSPlatform] from the primary method.
            // Without these, CA1416 flags the Task-returning forwarder as reachable on lower
            // OS versions than the platform-gated completion-handler API it delegates to.
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(
                csWriter, methodEnv.MethodDecl, methodEnv.MethodDecl.ParentDecl, emitObsolete: false);

            // A primary poisoned by SB0006 (its suppressed-proxy return can only throw) cannot be called
            // from any member, an obsolete one included (CS0619): mirror its poison and its throw.
            if (NativeIntOverloadEmitter.ForwardsToProduceThrowPrimary(methodEnv))
            {
                NativeIntOverloadEmitter.EmitProduceThrowForwarder(csWriter,
                    $"{accessModifier} {staticModifier}{taskType} {asyncMethodName}({paramString})");
                return;
            }

            // Carry the underlying method's own [Obsolete]: the overload calls it, so a deprecation or
            // consume-degrade marker it lacked would warn at that call (CS0618 / SB0008). The safety
            // marker is still computed here for its report row, and stands in when nothing recorded
            // the primary's marker. Computed after the SB0006 arm above, which carries no safety marker
            // and so must not record one.
            var safetyAttr = GetSafetyObsoleteAttribute(methodEnv, asyncMethodName);
            safetyAttr = methodEnv.EmissionContext?.GetEmittedObsoleteAttribute(methodDecl) ?? safetyAttr;

            // Emit the overload
            if (safetyAttr != null)
                csWriter.WriteLine(safetyAttr);
            // The token can only stop the call before it starts. The primary returns nothing (the
            // detector requires a Void return), so once it has been called there is no handle through
            // which a cancellation request could reach Swift: the operation runs on and calls back
            // when it finishes. The completion handler is therefore the TCS's only writer, as the
            // Swift outcome is for an async projection (WrapperEmitter.Async): a value delivered after
            // the token fired completes the Task instead of being dropped behind a Canceled one, and
            // an error faults it. A token already cancelled at the call cancels the Task without
            // calling Swift (the OperationCanceledException escapes the async method, so the Task is
            // Canceled with the caller's token). Callers who want to stop waiting use WaitAsync.
            csWriter.WriteLines($$"""
                {{accessModifier}} {{staticModifier}}async {{taskType}} {{asyncMethodName}}({{paramString}})
                {
                    {{ctName}}.ThrowIfCancellationRequested();
                    var {{tcsName}} = new {{tcsType}}(TaskCreationOptions.RunContinuationsAsynchronously);
                    {{baseMethodName}}({{callArgsString}});
                    {{awaitResult}}
                }
                """);
        }

        /// <summary>
        /// Returns the [Obsolete] attribute string for the SB0001/SB0009/SB0002 safety diagnostics if
        /// the method has an unmitigated direct-CallConvSwift condition or a missing symbol, or null if
        /// no safety attribute is needed. Used to propagate safety attributes to derived methods (e.g.,
        /// async wrappers). Mirrors the gate in <see cref="WrapperEmitter.EmitSafetyObsolete"/>: the
        /// non-blittable ids only fire when there is no wrapper AND the P/Invoke signature contains
        /// non-blittable types.
        /// </summary>
        /// <param name="env">The primary method the overload forwards to.</param>
        /// <param name="recordAsEmittedName">
        /// When set, the C# name the copied marker will land on, recorded as its own report row: the
        /// Task-returning overload is a separate member on the public surface, so a report that
        /// listed only the primary would under-count the members a consumer can actually reach and
        /// see marked. Left null by callers that only want the attribute text.
        /// </param>
        internal static string? GetSafetyObsoleteAttribute(MethodEnvironment env, string? recordAsEmittedName = null)
        {
            var methodDecl = env.MethodDecl;
            string? nonBlittableDiagnosticId = null;
            var issues = new List<string>();

            // UsesFreeFunctionWrapper means a Swift-side wrapper (either @_cdecl or @_silgen_name)
            // exists with a signature the P/Invoke declaration matches. @_silgen_name wrappers keep
            // swiftcc and C# calls them with CallConvSwift — still a matched pair, not a JIT risk.
            // When every P/Invoke type is blittable, CallConvSwift is ABI-stable on Mono/NativeAOT
            // even without a wrapper.
            var nonBlittableIssue = WrapperValidation.GetNonBlittableCallConvSwiftIssue(env);
            if (nonBlittableIssue != null)
            {
                nonBlittableDiagnosticId = nonBlittableIssue.Value.DiagnosticId;
                issues.Add(nonBlittableIssue.Value.Message);
            }

            if (methodDecl.IsMissingExportedSymbol)
            {
                issues.Add("P/Invoke entry point not exported by the library. " +
                    "This method will throw EntryPointNotFoundException at runtime");
            }

            if (issues.Count == 0)
                return null;

            var message = string.Join(". ", issues) + ".";
            var diagnosticId = nonBlittableDiagnosticId ?? "SB0002";

            if (recordAsEmittedName != null)
            {
                ReportCollector.RecordMemberSafetyMarked(
                    methodDecl,
                    methodDecl.ParentDecl,
                    recordAsEmittedName,
                    diagnosticId,
                    diagnosticId == WrapperValidation.DirectCallConvSwiftDiagnosticId
                        ? WrapperValidation.GetWrapperRejectionReason(env)
                        : null,
                    AvailabilityAttributeEmitter.GetDeprecationMessage(methodDecl) != null,
                    methodDecl.MethodType == MethodType.Static);
            }

            return $"[Obsolete(\"{UnsupportedSwiftTypeSupport.EscapeStringLiteral(message)}\", " +
                $"DiagnosticId = \"{diagnosticId}\", " +
                $"UrlFormat = \"https://github.com/justinwojo/swift-dotnet-bindings/wiki/Troubleshooting\")]";
        }

        /// <summary>The names a completion overload's callback lambda declares and uses.</summary>
        internal readonly record struct CompletionLambdaNames(
            string Tcs, string Result, string Error, string Err, string Success, string Value);

        /// <summary>How a <c>Result</c> completion's success carrier becomes the Task's value.</summary>
        internal enum CompletionSuccessRead
        {
            /// <summary>No conversion this overload knows; it is not emitted.</summary>
            None,
            /// <summary>The carrier is the Task's type.</summary>
            Direct,
            /// <summary><c>SwiftOptional&lt;T&gt;</c> to <c>T?</c>: nil completes with null.</summary>
            Optional,
            /// <summary><c>SwiftOptional&lt;SwiftString&gt;</c> to <c>string?</c>.</summary>
            OptionalString,
        }

        private static string BareTypeName(string type) => type.Replace("global::", "", StringComparison.Ordinal);

        /// <summary>
        /// The success carrier of a callback argument that is the runtime's <c>SwiftResult</c> over the
        /// boxed error, without <c>global::</c> qualifiers, which only some producers write; null for
        /// any other type.
        /// </summary>
        internal static string? GetSwiftResultOfAnyErrorSuccess(string closureType)
        {
            const string prefix = "Swift.SwiftResult<";
            const string suffix = ", Swift.Foundation.AnyError>";
            var bare = BareTypeName(closureType);
            return bare.StartsWith(prefix, StringComparison.Ordinal) && bare.EndsWith(suffix, StringComparison.Ordinal)
                ? bare.Substring(prefix.Length, bare.Length - prefix.Length - suffix.Length)
                : null;
        }

        /// <summary>
        /// How the success carrier of a <c>Result</c> completion becomes a value of the Task's type.
        /// An optional success arrives as <c>SwiftOptional&lt;T&gt;</c> while the Task carries the
        /// idiomatic <c>T?</c>, which no implicit conversion reaches for a value type (the runtime's
        /// conversion collapses <c>T?</c> to <c>T</c> there, so nil would read as zero).
        /// </summary>
        internal static CompletionSuccessRead GetCompletionSuccessReadKind(string carrier, string taskType)
        {
            const string optionalPrefix = "Swift.SwiftOptional<";
            var bareCarrier = BareTypeName(carrier);
            var bareTask = BareTypeName(taskType);
            if (bareCarrier == bareTask)
                return CompletionSuccessRead.Direct;
            if (bareTask.EndsWith('?') && bareCarrier.StartsWith(optionalPrefix, StringComparison.Ordinal)
                && bareCarrier.EndsWith('>'))
            {
                var inner = bareCarrier.Substring(optionalPrefix.Length, bareCarrier.Length - optionalPrefix.Length - 1);
                var taskInner = bareTask[..^1];
                if (inner == taskInner)
                    return CompletionSuccessRead.Optional;
                if (inner == "Swift.SwiftString" && taskInner == "string")
                    return CompletionSuccessRead.OptionalString;
            }
            return CompletionSuccessRead.None;
        }

        /// <summary>
        /// Whether a completion handler's value argument, optional or not, is an existential the
        /// ordinary closure path hands its delegate as a wrapper over Swift's own container: a
        /// well-known protocol type (<c>AnyError</c>) or a protocol proxy, each built non-owning for
        /// the call (ClosureEmitter's existential argument read). An existential it reads into an
        /// owning box, or unboxes into a plain value (<c>Any</c>), outlives the callback, and an
        /// Objective-C protocol existential arrives as an object whose managed peer holds its own
        /// reference.
        /// </summary>
        private static bool IsBorrowedExistentialCallbackValue(TypeSpec value, MethodEnvironment methodEnv)
        {
            var inner = value is NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 } optional
                ? optional.GenericParameters[0]
                : value;
            if (ExistentialHandler.IsObjCProtocolExistentialSpec(inner, methodEnv.TypeDatabase))
                return false;
            return methodEnv.ClosureHandler.NeedsWellKnownProtocolWrapping(inner, out _)
                || methodEnv.ClosureHandler.NeedsProxyWrapping(inner, out _);
        }

        /// <summary>
        /// The callback lambda a completion overload hands its primary: it settles the Task from what
        /// Swift delivers, faulting it with <paramref name="errorHelper"/>'s exception for an error
        /// (the one a throwing member of the module raises; with no helper, a message-only
        /// <c>SwiftException</c>). For <see cref="CompletionHandlerDetector.CallbackShape.ResultOrError"/>,
        /// <paramref name="resultSuccessCarrier"/> and <paramref name="resultTypeName"/> say how the
        /// success value is read; null when the shape has no lambda here.
        /// </summary>
        /// <remarks>
        /// A value delivered beside an error reaches no caller; the callback does not dispose it,
        /// because a class value can arrive as an object the caller still holds (its own managed peer,
        /// handed back by Swift), so a wrapper made for the call is left to its finalizer like any
        /// other unreferenced wrapper. A <c>SwiftResult</c> is the callback's own copy, which the Task
        /// never exposes, so the callback disposes it once read: the success value is an independent
        /// copy and the error is read and released.
        /// </remarks>
        internal static string? BuildCompletionLambdaBody(
            CompletionHandlerDetector.CallbackShape shape, CompletionLambdaNames n, string? errorHelper,
            string? resultSuccessCarrier = null, string? resultTypeName = null)
        {
            string Fault(string err) => errorHelper != null
                ? $"{errorHelper}.FromBorrowed({err})"
                : $"new global::Swift.Runtime.SwiftException({err}.LocalizedDescription)";

            switch (shape)
            {
                case CompletionHandlerDetector.CallbackShape.VoidResult:
                    return $"() => {n.Tcs}.TrySetResult(true)";
                case CompletionHandlerDetector.CallbackShape.SingleResult:
                    return $"{n.Result} => {n.Tcs}.TrySetResult({n.Result})";
                case CompletionHandlerDetector.CallbackShape.ErrorOnly:
                    return $$"""
                        {{n.Error}} =>
                                {
                                    if ({{n.Error}} is { } {{n.Err}})
                                        {{n.Tcs}}.TrySetException({{Fault(n.Err)}});
                                    else
                                        {{n.Tcs}}.TrySetResult(true);
                                }
                        """;
                case CompletionHandlerDetector.CallbackShape.ResultWithError:
                    return $$"""
                        ({{n.Result}}, {{n.Error}}) =>
                                {
                                    if ({{n.Error}} is { } {{n.Err}})
                                        {{n.Tcs}}.TrySetException({{Fault(n.Err)}});
                                    else
                                        {{n.Tcs}}.TrySetResult({{n.Result}});
                                }
                        """;
                case CompletionHandlerDetector.CallbackShape.ResultOrError:
                {
                    if (resultSuccessCarrier == null || resultTypeName == null)
                        return null;
                    string success;
                    switch (GetCompletionSuccessReadKind(resultSuccessCarrier, resultTypeName))
                    {
                        case CompletionSuccessRead.Direct:
                            success = $$"""
                                                else
                                                    {{n.Tcs}}.TrySetResult({{n.Result}}.Success);
                                """;
                            break;
                        case CompletionSuccessRead.Optional:
                            success = $$"""
                                                else
                                                {
                                                    using (var {{n.Success}} = {{n.Result}}.Success)
                                                    {
                                                        if (!{{n.Success}}.HasValue)
                                                            {{n.Tcs}}.TrySetResult(null);
                                                        else
                                                            {{n.Tcs}}.TrySetResult({{n.Success}}.Some);
                                                    }
                                                }
                                """;
                            break;
                        case CompletionSuccessRead.OptionalString:
                            success = $$"""
                                                else
                                                {
                                                    using (var {{n.Success}} = {{n.Result}}.Success)
                                                    {
                                                        if (!{{n.Success}}.HasValue)
                                                            {{n.Tcs}}.TrySetResult(null);
                                                        else
                                                        {
                                                            using (var {{n.Value}} = {{n.Success}}.Some)
                                                                {{n.Tcs}}.TrySetResult({{n.Value}}.ToString());
                                                        }
                                                    }
                                                }
                                """;
                            break;
                        default:
                            return null;
                    }
                    return $$"""
                        {{n.Result}} =>
                                {
                                    using ({{n.Result}})
                                    {
                                        if ({{n.Result}}.TryGetFailure(out var {{n.Err}}))
                                        {
                                            using ({{n.Err}})
                                                {{n.Tcs}}.TrySetException({{Fault(n.Err)}});
                                        }
                        {{success}}
                                    }
                                }
                        """;
                }
                default:
                    return null;
            }
        }

        /// <summary>
        /// Checks if the closure handler's callback argument type is compatible with the TCS result type.
        /// The lambda parameter type is determined by the closure handler (e.g., SwiftOptional&lt;SwiftString&gt;),
        /// while the TCS type is the idiomatic C# type (e.g., string?). SwiftArray&lt;T&gt; implements
        /// IReadOnlyList&lt;T&gt; and IEnumerable&lt;T&gt;, so those conversions are compatible when element types match.
        /// </summary>
        private static bool IsCompletionResultCompatible(string closureType, string tcsType)
        {
            if (closureType == tcsType)
                return true;

            // SwiftArray<T> implements IReadOnlyList<T> and IEnumerable<T>, so check element types
            const string arrayPrefix = "Swift.SwiftArray<";
            if (closureType.StartsWith(arrayPrefix) && closureType.EndsWith(">"))
            {
                var elementType = closureType.Substring(arrayPrefix.Length, closureType.Length - arrayPrefix.Length - 1);
                if (tcsType == $"IReadOnlyList<{elementType}>" || tcsType == $"IEnumerable<{elementType}>")
                    return true;
            }

            return false;
        }
    }
}
