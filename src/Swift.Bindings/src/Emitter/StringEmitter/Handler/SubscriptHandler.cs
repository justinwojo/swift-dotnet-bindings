// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CodeDom.Compiler;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

[assembly: InternalsVisibleTo("Swift.Bindings.Unit.Tests")]

namespace BindingsGeneration
{
    /// <summary>
    /// Handles emission of Swift subscripts as C# indexers on concrete types.
    /// Follows the PropertyHandler pattern: accessor methods are emitted via MethodHandler,
    /// then wrapped in indexer syntax with factory-projected types and getter/setter conversion.
    /// </summary>
    internal static class SubscriptHandler
    {
        private static readonly TypeProjectionFactory s_projectionFactory = new();

        /// <summary>
        /// One index parameter as the indexer will emit it: the projected C# type name and
        /// the projection whose conversion the indexer body threads the argument through.
        /// </summary>
        internal readonly record struct IndexParameterPlan(
            ArgumentDecl Parameter, string TypeName, ITypeProjection? Projection);

        /// <summary>
        /// The statically-decidable half of <see cref="EmitSubscripts"/>'s gate chain —
        /// everything answerable from the decl, the type database and the owning module alone.
        /// The emission loop runs this first and then continues with the gates that need live
        /// emission state (accessor marshalling, wrapper signature shape, dedup).
        ///
        /// <para><see cref="MemberEmissionValidator.CanEmitSubscript"/> runs exactly this and
        /// nothing else: it is consulted while the class header is being written, before any
        /// member has been emitted, so none of the emission-time state exists yet. Sharing one
        /// predicate is what keeps the conformance decision ("does this type satisfy the
        /// interface's subscript requirement?") from disagreeing with the indexer the type
        /// actually emits — the two used to be independent, and the validator's answer was a
        /// blanket no, which dropped the `: IFoo` from types whose indexer emitted fine.</para>
        ///
        /// Returns null when the subscript passes these gates, otherwise the skip reason.
        /// </summary>
        /// <summary>
        /// Shapes a C# indexer cannot take at all, decided on the declaration alone: an accessor
        /// that is <c>async</c> or <c>throws</c> (an indexer accessor has no effectful form — an
        /// indexer emitted over one would call the effectful entry point synchronously, an ABI
        /// mismatch that compiles), an accessor carrying debug-default parameters, or an opaque
        /// (<c>some P</c>) element type. The emitter's accessor preflight refuses the same set;
        /// this is the single definition, and it is consulted by the conformance validator and
        /// the protocol interface gate as well, so a conforming type can never keep an
        /// <c>: IProtocol</c> whose indexer the emitter then drops (CS0535).
        /// </summary>
        internal static bool HasUnemittableAccessorShape(SubscriptDecl subscriptDecl, out string details)
        {
            foreach (var accessor in subscriptDecl.Accessors)
            {
                if (accessor.Method.IsAsyncByIsolation)
                {
                    details = "Subscript is isolated to an actor, so reading it from outside is an await; a C# indexer has no async accessor form.";
                    return true;
                }
                if (accessor.Method.IsAsync)
                {
                    details = "Subscript accessor is async; a C# indexer has no async accessor form.";
                    return true;
                }
                if (accessor.Method.Throws)
                {
                    details = "Subscript accessor throws; a C# indexer has no throwing accessor form.";
                    return true;
                }
                if (DefaultParameterOverloadEmitter.HasDebugParameters(accessor.Method))
                {
                    details = "Subscript accessor carries debug-default parameters.";
                    return true;
                }
            }

            if (subscriptDecl.ReturnTypeSpec is ProtocolListTypeSpec { IsOpaque: true })
            {
                details = "Subscript element type is an opaque result type.";
                return true;
            }

            details = string.Empty;
            return false;
        }

        internal static SkipReason? TryPlanIndexer(
            SubscriptDecl subscriptDecl,
            ITypeDatabase typeDatabase,
            BoundGenericsHandler boundGenericsHandler,
            MemberValidationPipeline validationPipeline,
            string? currentModuleName,
            out string? skipDetails,
            out string? returnTypeName,
            out List<IndexParameterPlan> indexParameters)
        {
            skipDetails = null;
            returnTypeName = null;
            indexParameters = new List<IndexParameterPlan>();

            // Signature-reaches-internal gate. Runs before projection so a subscript whose
            // accessors could not be wrapped is dropped here rather than later.
            var validation = validationPipeline.ValidateSubscriptEmission(subscriptDecl, null);
            if (!validation.ShouldEmit)
            {
                skipDetails = validation.Details ?? "";
                return validation.Reason ?? SkipReason.Unknown;
            }

            if (subscriptDecl.IsStatic)
            {
                skipDetails = "Static subscripts cannot be emitted as C# indexers.";
                return SkipReason.StaticProtocolMember;
            }

            if (HasUnemittableAccessorShape(subscriptDecl, out var accessorDetails))
            {
                skipDetails = accessorDetails;
                return SkipReason.UnsupportedSignature;
            }

            // Subscripts referencing unsupported modules (SwiftUI, Combine) unless registered in the
            // type database. No scalar carve-out — subscripts marshal through the UTF-8/raw path, not
            // the LocalizedStringResource-aware @_cdecl wrapper.
            foreach (var spec in subscriptDecl.IndexParameters
                         .Select(p => p.SwiftTypeSpec)
                         .Prepend(subscriptDecl.ReturnTypeSpec))
            {
                var unsupported = ValidationRuleSet.ClassifyUnsupportedReference(spec, typeDatabase, out var offending);
                if (unsupported == ValidationRuleSet.UnsupportedReferenceKind.None)
                    continue;
                skipDetails =
                    $"Subscript signature references {ValidationRuleSet.DescribeUnsupportedReference(unsupported, offending)}.";
                return ValidationRuleSet.ToSkipReason(unsupported);
            }

            returnTypeName = ResolveSubscriptTypeName(
                subscriptDecl.ReturnTypeSpec, typeDatabase, boundGenericsHandler,
                isParameter: false, currentModuleName);
            if (returnTypeName.Contains("AnyType"))
            {
                skipDetails = "Subscript return type resolved to AnyType."
                    + UnresolvedAppleTypes.DescribeSuffix(
                        new[] { subscriptDecl.ReturnTypeSpec }, typeDatabase, currentModuleName);
                returnTypeName = null;
                return SkipReason.AnyTypeFallback;
            }

            // A setter's `newValue` is the element type travelling in the write direction, so a
            // settable Result-valued subscript would marshal a C#-constructed SwiftResult outbound
            // with no native payload behind it. Read-only stays supported — the getter returns a
            // Result the Swift side actually produced. This mirrors the accessor preflight below
            // rather than living only there, because the conformance validator runs this plan alone:
            // letting the plan say yes here keeps a `: IFoo` on a type whose indexer the emitter
            // then drops, which is a CS0535 in the generated binding rather than a lost conformance.
            if (subscriptDecl.HasSetter &&
                boundGenericsHandler.ContainsResultArgument(subscriptDecl.ReturnTypeSpec))
            {
                skipDetails = "Settable subscript would marshal a Result outbound through its setter.";
                returnTypeName = null;
                return SkipReason.UnsupportedSignature;
            }

            foreach (var param in subscriptDecl.IndexParameters)
            {
                var paramTypeName = ResolveSubscriptTypeName(
                    param.SwiftTypeSpec, typeDatabase, boundGenericsHandler,
                    isParameter: true, currentModuleName);
                if (paramTypeName.Contains("AnyType"))
                {
                    skipDetails = "Subscript index parameter resolved to AnyType."
                        + UnresolvedAppleTypes.DescribeSuffix(
                            new[] { param.SwiftTypeSpec }, typeDatabase, currentModuleName);
                    returnTypeName = null;
                    indexParameters.Clear();
                    return SkipReason.AnyTypeFallback;
                }

                // Index parameters whose projections require complex conversion (dictionary,
                // existential, array, set, optional) are not expressible in the indexer body.
                // Result is rejected in the parameter direction too: it is read/return-only, so a
                // Result index would marshal a C#-constructed SwiftResult outbound. Only
                // StringProjection and NativeRemappedProjection have simple conversions handled
                // by BuildIndexParamConversions.
                var paramProj = s_projectionFactory.Project(param.SwiftTypeSpec,
                    new ProjectionContext { TypeDatabase = typeDatabase, IsParameter = true, CurrentModuleName = currentModuleName });
                if (paramProj is DictionaryProjection or ExistentialProjection or ArrayProjection or OptionalProjection or SetProjection or ResultProjection)
                {
                    skipDetails = "Subscript index parameter requires conversion not supported in indexer body.";
                    returnTypeName = null;
                    indexParameters.Clear();
                    return SkipReason.UnsupportedSignature;
                }

                indexParameters.Add(new IndexParameterPlan(param, paramTypeName, paramProj));
            }

            return null;
        }

        /// <summary>
        /// Emits subscripts as C# indexers for a concrete type.
        /// </summary>
        public static void EmitSubscripts(
            CSharpWriter csWriter,
            SwiftWriter swiftWriter,
            TypeDecl typeDecl,
            ITypeDatabase typeDatabase,
            Conductor conductor,
            TypeHandlerContext context,
            ILogger logger)
        {
            var subscripts = typeDecl.Subscripts;
            if (subscripts == null || subscripts.Count == 0)
                return;

            // The module being emitted travels with every type-name oracle below: an existential
            // owned by a sibling module has to name that module, because the generated file emits
            // no using for the sibling's namespace and a bare interface or proxy name resolves to
            // nothing in the consuming assembly.
            var currentModuleName = typeDecl.SwiftTypeName?.Module ?? typeDecl.ModuleDecl?.Name;
            var boundGenericsHandler = new BoundGenericsHandler(typeDatabase, conformanceGraph: null,
                currentModuleName: currentModuleName);
            var emittedKeys = new HashSet<string>();
            var subscriptValidationPipeline = new MemberValidationPipeline(typeDatabase);
            // Collect convenience indexer overload candidates during the primary loop,
            // then emit them after all primary indexers are processed. This ensures
            // primary indexers always take precedence over convenience nint→int overloads.
            var convenienceCandidates = new List<(SubscriptDecl decl, string returnTypeName, List<(string typeName, string paramName, ITypeProjection? projection)> paramInfos)>();

            // A C# indexer has no argument labels, so subscripts that differ only by them
            // (`subscript(key: String)` beside `subscript(attributes key: String)`) project to one
            // indexer signature. The indexer goes to the unlabeled subscript, the one Swift spells
            // `value[key]` too, wherever it is declared; a labeled one beside it is reached through
            // accessors named from its labels. Index signatures an unlabeled subscript will claim:
            var unlabeledIndexKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var candidate in subscripts)
            {
                if (NameProvider.GetSubscriptLabelToken(candidate).Length == 0 &&
                    TryPlanIndexer(candidate, typeDatabase, boundGenericsHandler, subscriptValidationPipeline,
                        currentModuleName, out _, out _, out var candidatePlans) == null)
                    unlabeledIndexKeys.Add(IndexSignatureKey(candidatePlans.Select(p => p.TypeName)));
            }
            var namedAccessorKeys = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string>? memberNames = null;

            foreach (var subscriptDecl in subscripts)
            {
                // Attribute everything this subscript iteration writes to the SubscriptDecl.
                // `using` declarations so every `continue` path closes the scope without re-indent.
                var subOwner = FragmentOwners.ForDecl(subscriptDecl);
                using var subCsScope = csWriter.BeginFragment(subOwner);
                using var subSwiftScope = swiftWriter.BeginFragment(subOwner);
                // Statically-decidable gates — shared verbatim with
                // MemberEmissionValidator.CanEmitSubscript so the conformance decision and the
                // emitted indexer cannot disagree about which subscripts bind.
                var planSkip = TryPlanIndexer(
                    subscriptDecl, typeDatabase, boundGenericsHandler, subscriptValidationPipeline,
                    currentModuleName, out var planSkipDetails, out var plannedReturnTypeName,
                    out var indexParameterPlans);
                if (planSkip != null)
                {
                    ReportCollector.RecordMemberSkipped(subscriptDecl, planSkip.Value, planSkipDetails ?? "");
                    continue;
                }

                var returnTypeName = plannedReturnTypeName!;
                // Parameter names are an emission concern (the planner answers types and
                // projections only), so the dedup pass runs here on the surviving subscript.
                NameProvider.DeduplicateParameterNamesForParameterList(subscriptDecl.IndexParameters);
                var paramInfos = indexParameterPlans
                    .Select(p => (typeName: p.TypeName, paramName: NameProvider.GetCSharpParameterName(p.Parameter), projection: p.Projection))
                    .ToList();

                // Ahead of the signature-key reservation, so a denied subscript does not hold the key
                // against an overload that projects to the same indexer signature.
                if (EmissionSeam.TryDenyUpFront(subscriptDecl))
                    continue;

                // Dedup by signature key
                var key = IndexSignatureKey(paramInfos.Select(p => p.typeName));
                var labelToken = NameProvider.GetSubscriptLabelToken(subscriptDecl);
                string? namedAccessorKey = null;
                if (labelToken.Length > 0 && (unlabeledIndexKeys.Contains(key) || emittedKeys.Contains(key)))
                {
                    // Named-accessor arm: the indexer signature belongs to a sibling.
                    memberNames ??= CollectMemberNames(typeDecl, typeDatabase);
                    var (getName, setName) = NamedAccessorNames(labelToken);
                    if (memberNames.Contains(getName) || (subscriptDecl.HasSetter && memberNames.Contains(setName)))
                    {
                        ReportCollector.RecordMemberSkipped(subscriptDecl, SkipReason.DuplicateSignature,
                            $"Subscript differs from a sibling only by argument labels, and its named accessor {getName} is taken by another member.");
                        continue;
                    }
                    namedAccessorKey = $"{labelToken}({key})";
                    if (!namedAccessorKeys.Add(namedAccessorKey))
                    {
                        ReportCollector.RecordMemberSkipped(subscriptDecl, SkipReason.DuplicateSignature,
                            "Subscript has the argument labels and index types of a sibling; C# cannot overload on the element type.");
                        continue;
                    }
                }
                else if (!emittedKeys.Add(key))
                {
                    ReportCollector.RecordMemberSkipped(subscriptDecl, SkipReason.DuplicateSignature,
                        "Subscript has the index types of a sibling and no argument labels to tell it apart; C# cannot overload an indexer on the element type.");
                    continue;
                }
                // Every subscript's backing methods are `subscript_Get` / `subscript_Set` over the
                // marshalled index types, and different index types can marshal alike (`String` is a
                // pointer and a length, as is `(Int, Int)`), so beside a sibling each takes a name of
                // its own from its labels and index types.
                if (subscripts.Count > 1)
                    RenameAccessors(subscriptDecl, labelToken + IndexTypeToken(paramInfos.Select(p => p.typeName)));
                void ReleaseKey()
                {
                    if (namedAccessorKey != null)
                        namedAccessorKeys.Remove(namedAccessorKey);
                    else
                        emittedKeys.Remove(key);
                }

                // Preflight accessor methods — ensure all can be emitted. The preflight refuses for
                // several unrelated causes, so the reason travels with the verdict: reporting the
                // wrapper-call-syntax default for an unbridgeable async closure tells a consumer
                // reading the binding to look at a mechanism that had nothing to do with the skip.
                bool allAccessorsValid = true;
                string invalidReason = "Subscript accessor would trigger Swift wrapper with incompatible call syntax.";
                foreach (var accessor in subscriptDecl.Accessors)
                {
                    if (!conductor.TryGetMethodHandler(accessor.Method, out var methodHandler))
                    {
                        allAccessorsValid = false;
                        break;
                    }

                    accessor.Method.IsAccessor = true;
                    var accessorEnv = (MethodEnvironment)methodHandler.Marshal(accessor.Method, typeDatabase);
                    if (context.PInvokeHelperContext != null && accessorEnv.PInvokeHelperContext == null)
                    {
                        accessorEnv = new MethodEnvironment(accessorEnv.MethodDecl, accessorEnv.TypeDatabase,
                            accessorEnv.SiblingPropertyNames, context.PInvokeHelperContext, context.CompositionCollector);
                    }

                    // Result is read/return-only: a write-in slot — a subscript index, or the
                    // settable-subscript setter's newValue (CSSignature[1] on the setter, which is
                    // NOT an index param, so the index-projection gate above does not see it) —
                    // carrying a Result would marshal a C#-constructed SwiftResult outbound (no
                    // native payload). Drop the whole subscript. Slot 0 is the return, which keeps
                    // Result support for a read-only Result-returning subscript.
                    if (accessor.Method.CSSignature.Skip(1).Any(arg => boundGenericsHandler.ContainsResultArgument(arg.SwiftTypeSpec)))
                    {
                        allAccessorsValid = false;
                        break;
                    }

                    var signatureHandler = new SignatureHandler(accessorEnv);
                    if (signatureHandler.GetWrapperSignature().ContainsPlaceholder)
                    {
                        allAccessorsValid = false;
                        break;
                    }

                    // Async closure bridge eligibility — same contract as the ordinary method path.
                    // The (context, startFunc) P/Invoke pair only has a matching Swift adapter when
                    // the containing member became an async @_cdecl method wrapper, which a subscript
                    // accessor never is. Without it the closure degrades to the unsupported-type
                    // placeholder in the P/INVOKE signature only — the WRAPPER signature checked just
                    // above still projects a real delegate type, so ContainsPlaceholder cannot see it.
                    // The accessor's own handler guard would then drop the `{Name}_Get` method while
                    // the public indexer body still delegates to it (CS0103), so the whole subscript
                    // has to go.
                    if (WrapperValidation.HasUnbridgeableAsyncThrowingClosure(accessorEnv))
                    {
                        allAccessorsValid = false;
                        invalidReason = "Async closure parameter cannot be bridged (non-baseline shape, or the containing member is not a @_cdecl async wrapper).";
                        break;
                    }

                    // Skip subscripts whose accessors would trigger Swift wrapper generation
                    // from emitters that don't yet support subscript syntax (`__self[index]`).
                    // OptionalPointerWrapperEmitter now supports instance subscripts, so large Optional
                    // params/returns are allowed through for instance accessors. Static subscripts
                    // with large optionals are still blocked (emitter only handles instance syntax).
                    // The declaration-decidable refusals (async/throwing accessor, debug-default
                    // parameters, opaque element) already ran inside TryPlanIndexer; only the
                    // static-large-optional check needs the accessor environment.
                    bool isStaticWithLargeOptional = accessor.Method.MethodType == MethodType.Static &&
                        (accessorEnv.BoundGenericsHandler.HasLargeOptionalParams(accessor.Method) ||
                         accessorEnv.BoundGenericsHandler.IsLargeOptionalReturn(accessor.Method));
                    if (isStaticWithLargeOptional)
                    {
                        allAccessorsValid = false;
                        break;
                    }
                }
                if (!allAccessorsValid)
                {
                    ReportCollector.RecordMemberSkipped(subscriptDecl,
                        SkipReason.UnsupportedSignature, invalidReason);
                    // The key was reserved ahead of this preflight, and nothing was written under it —
                    // give it back so an overload that projects to the same indexer signature and CAN
                    // be emitted is not dropped as a duplicate of a subscript that never emitted.
                    ReleaseKey();
                    continue;
                }

                // Determine per-accessor thunk and @_cdecl eligibility
                var accessorThunkFlags = new Dictionary<AccessorDecl, bool>();
                var accessorCdeclFlags = new Dictionary<AccessorDecl, bool>();
                foreach (var accessor in subscriptDecl.Accessors)
                {
                    bool thunkEligible = false;
                    bool cdeclEligible = false;
                    if (typeDecl.SwiftTypeName != null && conductor.TryGetMethodHandler(accessor.Method, out var checkHandler))
                    {
                        accessor.Method.IsAccessor = true;
                        var checkEnv = (MethodEnvironment)checkHandler.Marshal(accessor.Method, typeDatabase);
                        // Thunk takes priority over @_cdecl
                        thunkEligible = NativeThunkEmitter.ShouldEmitThunk(checkEnv);
                        if (!thunkEligible)
                            cdeclEligible = SubscriptWrapperEmitter.ShouldEmitSubscriptWrapper(subscriptDecl, accessor, checkEnv);
                    }
                    accessorThunkFlags[accessor] = thunkEligible;
                    accessorCdeclFlags[accessor] = cdeclEligible;
                }

                // Track subscript wrapper strategy and skip reasons for emission report (per accessor).
                if (WrapperValidation.IsXCFrameworkMode(typeDatabase))
                {
                    foreach (var acc in subscriptDecl.Accessors)
                    {
                        if (accessorThunkFlags.TryGetValue(acc, out var thunk) && thunk)
                        {
                            context.GetEmissionContext().IncrementWrapperStrategy("NativeThunk");
                        }
                        else if (accessorCdeclFlags.TryGetValue(acc, out var cdecl) && cdecl)
                        {
                            context.GetEmissionContext().IncrementWrapperStrategy("CdeclSubscript");
                        }
                        else
                        {
                            context.GetEmissionContext().IncrementWrapperStrategy("DirectCdecl");
                            if (conductor.TryGetMethodHandler(acc.Method, out var skipCheckHandler))
                            {
                                var skipCheckEnv = (MethodEnvironment)skipCheckHandler.Marshal(acc.Method, typeDatabase);
                                var skipReason = SubscriptWrapperEmitter.GetRejectionReason(subscriptDecl, acc, skipCheckEnv);
                                if (skipReason != null)
                                    context.GetEmissionContext().IncrementWrapperSkipReason(skipReason);
                            }
                        }
                    }
                }

                // Contain one concrete-type subscript (accessors + indexer). Escalates to
                // the enclosing type when denying the subscript alone still faults.
                EmissionSeam.Guard(
                    subscriptDecl,
                    RecoveryScope.LeafApi,
                    typeDecl,
                    () =>
                    {
                        // Emit accessor methods via MethodHandler
                        foreach (var accessor in subscriptDecl.Accessors)
                        {
                            if (conductor.TryGetMethodHandler(accessor.Method, out var methodHandler))
                            {
                                accessor.Method.IsAccessor = true;

                                // AF13: the cdecl/thunk symbol decided below is carried on the emission env via
                                // PromoteSymbol rather than mutated onto the shared accessor decl. null = no
                                // promotion (the accessor's original silgen MangledName is the entry point).
                                string? promotedSymbol = null;

                                // Native ARM64 thunk: set flags BEFORE Marshal/Emit.
                                // If EmitThunk fails, revert flags and fall through to @_cdecl path.
                                bool thunkHandled = false;
                                if (accessorThunkFlags.TryGetValue(accessor, out var useThunk) && useThunk &&
                                    typeDecl.SwiftTypeName != null)
                                {
                                    var originalMangledName = accessor.Method.MangledName;
                                    var thunkSymbol = NativeThunkEmitter.GetThunkSymbol(accessor.Method, typeDecl.SwiftTypeName.Module);
                                    accessor.Method.WrapperStrategy = WrapperStrategy.NativeThunk;
                                    accessor.Method.IsSubscriptAccessor = true;
                                    accessor.Method.UsesWrapperLibrary = true;

                                    // Emit thunk assembly. The accessor decl keeps its original silgen MangledName
                                    // (the thunk symbol is carried on the emission env via PromoteSymbol below);
                                    // pass that name so EmitThunk derives the thunk + call-target symbols from it.
                                    var thunkEnv = (MethodEnvironment)methodHandler.Marshal(accessor.Method, typeDatabase);
                                    bool emitted = NativeThunkEmitter.EmitThunk(thunkEnv, typeDecl.SwiftTypeName.Module, context.GetEmissionContext().AssemblyBuilder, originalMangledName, context.GetEmissionContext().X64AssemblyBuilder);
                                    if (emitted)
                                    {
                                        // Mark as emitted to prevent duplicate emission in MethodHandler.Emit
                                        accessor.Method.ThunkAssemblyEmitted = true;
                                        thunkHandled = true;
                                        promotedSymbol = thunkSymbol;
                                    }
                                    else
                                    {
                                        // Revert thunk state — fall through to @_cdecl path below
                                        accessor.Method.WrapperStrategy = WrapperStrategy.None;
                                        accessor.Method.IsSubscriptAccessor = false;
                                        accessor.Method.UsesWrapperLibrary = false;
                                    }
                                }
                                // @_cdecl subscript wrapper: set flags BEFORE Marshal/Emit
                                // Also fires as fallback when thunk emission fails above — in that case,
                                // accessorCdeclFlags may not have been computed (only set when thunk was
                                // rejected upfront), so we re-evaluate eligibility on-the-fly.
                                bool cdeclEligible = accessorCdeclFlags.TryGetValue(accessor, out var useCdecl) && useCdecl;
                                if (!thunkHandled && !cdeclEligible && !accessor.Method.UsesCdeclPropertyWrapper)
                                {
                                    // Thunk failed at emission time — check @_cdecl eligibility now
                                    if (conductor.TryGetMethodHandler(accessor.Method, out var fallbackHandler))
                                    {
                                        var fallbackEnv = (MethodEnvironment)fallbackHandler.Marshal(accessor.Method, typeDatabase);
                                        cdeclEligible = SubscriptWrapperEmitter.ShouldEmitSubscriptWrapper(subscriptDecl, accessor, fallbackEnv);
                                        if (cdeclEligible)
                                            accessorCdeclFlags[accessor] = true; // Update for downstream bookkeeping (SBW_Free, etc.)
                                    }
                                }
                                if (!thunkHandled && cdeclEligible &&
                                    typeDecl.SwiftTypeName != null)
                                {
                                    bool isGetter = accessor is GetAccessorDecl;
                                    var symbol = SubscriptWrapperEmitter.GetSubscriptAccessorSymbolName(
                                        typeDecl.SwiftTypeName.Module, typeDecl.Name, accessor.Method.MangledName, isGetter);

                                    accessor.Method.UsesCdeclPropertyWrapper = true;
                                    accessor.Method.IsSubscriptAccessor = true;
                                    accessor.Method.UsesWrapperLibrary = true;
                                    accessor.Method.UsesFreeFunctionWrapper = true;
                                    promotedSymbol = symbol;

                                    var cdeclEnv = (MethodEnvironment)methodHandler.Marshal(accessor.Method, typeDatabase);
                                    if (isGetter)
                                        SubscriptWrapperEmitter.EmitSwiftSubscriptGetterWrapper(
                                            swiftWriter, subscriptDecl, symbol, cdeclEnv, context.GetEmissionContext());
                                    else
                                        SubscriptWrapperEmitter.EmitSwiftSubscriptSetterWrapper(
                                            swiftWriter, subscriptDecl, symbol, cdeclEnv, context.GetEmissionContext());
                                }

                                var accessorEnv = (MethodEnvironment)methodHandler.Marshal(accessor.Method, typeDatabase);
                                if (context.PInvokeHelperContext != null && accessorEnv.PInvokeHelperContext == null)
                                {
                                    accessorEnv = new MethodEnvironment(accessorEnv.MethodDecl, accessorEnv.TypeDatabase,
                                        accessorEnv.SiblingPropertyNames, context.PInvokeHelperContext, context.CompositionCollector);
                                }
                                if (context.CompositionCollector != null)
                                    accessorEnv.ExistentialHandler.SetCompositionCollector(context.CompositionCollector);
                                // AF13: carry the wrapper/thunk symbol decided above onto the emission env. The
                                // thunk asm and @_cdecl wrappers took the symbol explicitly, so promoting only
                                // this final env is parity-identical to mutating the shared accessor decl.
                                if (promotedSymbol != null)
                                    accessorEnv.PromoteSymbol(promotedSymbol);
                                methodHandler.Emit(csWriter, swiftWriter, accessorEnv, conductor, context);
                                // Emitted here rather than through IHandler's type-body loop, so its
                                // post-emit side-table write never fires — record the promoted symbol
                                // at this site, keyed on the reference the manifest record path looks
                                // up, so the manifest names the EntryPoint the P/Invoke actually binds.
                                context.GetEmissionContext()?.RecordMethodEmissionSymbol(
                                    accessor.Method, accessorEnv.EmissionSymbol);
                            }
                        }

                        // @_cdecl subscript wrapper: emit SBW_Free P/Invoke for string returns (once per type)
                        if (accessorCdeclFlags.Values.Any(v => v) && WitnessDispatchEmitter.IsStringType(subscriptDecl.ReturnTypeSpec))
                        {
                            var typeKey = typeDecl.SwiftTypeName?.ModuleQualifiedName ?? "";
                            if (!Utf8SliceEmitter.HasFreePInvokeForType(typeKey, context.GetEmissionContext()))
                            {
                                Utf8SliceEmitter.MarkFreePInvokeEmittedForType(typeKey, context.GetEmissionContext());
                                var moduleName = typeDecl.SwiftTypeName?.Module ?? typeDecl.ModuleDecl?.Name ?? "";
                                var wrapperLibPath = typeDatabase.AsyncLibraryName
                                    ?? typeDatabase.GetLibraryPath(moduleName);
                                var freeSymbol = Utf8SliceEmitter.GetFreeSymbolName(moduleName);
                                if (context.PInvokeHelperContext != null)
                                {
                                    context.PInvokeHelperContext.AddDeclaration(new PInvokeDeclaration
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

                        // The indexer body calls each accessor method by name, so it is only writable
                        // once every accessor actually emitted one. The preflight above predicts the
                        // refusals it can see from a pre-emission environment, but the accessor's own
                        // emission decides on the environment the wrapper/thunk flags settled — read
                        // the outcome rather than re-asking the prediction, or a refused accessor
                        // leaves the indexer calling a method that is not there.
                        if (!subscriptDecl.Accessors.All(a => a.Method.WasEmitted))
                        {
                            ReportCollector.RecordMemberSkipped(subscriptDecl,
                                SkipReason.UnsupportedSignature,
                                "Subscript accessor was not emitted; the indexer body would call a method that does not exist.");
                            // Nothing claims the indexer signature, so an overload that projects to the
                            // same one stays eligible.
                            ReleaseKey();
                            return;
                        }

                        var subscriptHelperPrefix = context.PInvokeHelperContext != null ? $"{context.PInvokeHelperContext.HelperClassName}." : "";
                        if (namedAccessorKey != null)
                        {
                            EmitNamedAccessors(csWriter, subscriptDecl, typeDatabase, returnTypeName, paramInfos,
                                currentModuleName, subscriptHelperPrefix, context.GetEmissionContext(), labelToken);
                        }
                        else
                        {
                            // Emit indexer declaration
                            EmitIndexer(csWriter, subscriptDecl, typeDatabase, returnTypeName, paramInfos, currentModuleName, subscriptHelperPrefix, context.GetEmissionContext());

                            // Collect candidate for convenience int/uint overload (deferred to second pass)
                            convenienceCandidates.Add((subscriptDecl, returnTypeName, paramInfos));
                        }

                        ReportCollector.RecordMemberEmitted(subscriptDecl);
                    });
            }

            // Second pass: emit convenience int/uint indexer overloads for nint/nuint params.
            // Deferred so primary indexers always take precedence — a real this[int] primary
            // indexer won't be shadowed by a convenience nint→int overload from an earlier subscript.
            foreach (var (decl, retType, pInfos) in convenienceCandidates)
            {
                NativeIntOverloadEmitter.TryEmitIndexerOverload(csWriter, decl, retType, pInfos, emittedKeys, context.GetEmissionContext(), typeDatabase);
            }
        }

        private static string IndexSignatureKey(IEnumerable<string> indexTypeNames) => string.Join(",", indexTypeNames);

        /// <summary>
        /// The C# index signature <see cref="EmitSubscripts"/> keys <paramref name="subscriptDecl"/>'s
        /// indexer by, or null when the subscript does not plan as an indexer. Subscripts with one key
        /// contend for one C# indexer.
        /// </summary>
        internal static string? GetIndexerSignatureKey(SubscriptDecl subscriptDecl, TypeDecl typeDecl, ITypeDatabase typeDatabase)
        {
            var currentModuleName = typeDecl.SwiftTypeName?.Module ?? typeDecl.ModuleDecl?.Name;
            var boundGenericsHandler = new BoundGenericsHandler(typeDatabase, conformanceGraph: null,
                currentModuleName: currentModuleName);
            return TryPlanIndexer(subscriptDecl, typeDatabase, boundGenericsHandler, new MemberValidationPipeline(typeDatabase),
                    currentModuleName, out _, out _, out var plans) == null
                ? IndexSignatureKey(plans.Select(p => p.TypeName))
                : null;
        }

        private static (string Get, string Set) NamedAccessorNames(string labelToken) => ($"Get{labelToken}", $"Set{labelToken}");

        /// <summary>
        /// The C# names the named-accessor arm must step around: the type's own name (a member cannot
        /// share it, CS0542), its nested types' names, the members the generator synthesizes on it, the
        /// members of an enum's cases the binding emits (<c>{Case}</c>), and each method's and property's
        /// PascalCase name with the <c>Get</c> / <c>Set</c> forms it can take (a throwing property emits
        /// as <c>GetX()</c>). Over-inclusive on purpose — a false hit only refuses the labeled
        /// subscript, where a miss would be a duplicate member in the generated type.
        /// </summary>
        private static HashSet<string> CollectMemberNames(TypeDecl typeDecl, ITypeDatabase typeDatabase)
        {
            var names = new HashSet<string>(StringComparer.Ordinal)
            {
                NameProvider.ToPascalCase(typeDecl.Name),
                NameProvider.GetEmittedNestedTypeLeafName(typeDecl, typeDatabase),
            };
            foreach (var nested in typeDecl.Types)
            {
                names.Add(NameProvider.ToPascalCase(nested.Name));
                names.Add(NameProvider.GetEmittedNestedTypeLeafName(nested, typeDatabase));
            }
            NameProvider.AddSynthesizedMemberNames(typeDecl, typeDatabase, names);
            if (typeDecl is EnumDecl enumDecl)
            {
                var caseNameMap = NameProvider.ComputeCaseNameMap(enumDecl.Cases);
                // A case the binding refuses (its symbol is shared with a sibling) emits no member.
                foreach (var caseDecl in NameProvider.CasesEmittingMembers(enumDecl, typeDatabase).Where(c => !enumDecl.HasAmbiguousCaseSymbol(c)))
                    names.Add(NameProvider.GetCaseName(caseDecl, caseNameMap));
            }
            foreach (var name in typeDecl.Methods.Select(m => m.Name)
                         .Concat(typeDecl.Properties.Select(p => p.Name)))
            {
                var pascal = NameProvider.ToPascalCase(name);
                names.Add(pascal);
                names.Add("Get" + pascal);
                names.Add("Set" + pascal);
            }
            return names;
        }

        /// <summary>
        /// Gives a subscript's private backing methods a name of their own: every subscript's
        /// accessors are <c>subscript_Get</c> / <c>subscript_Set</c>, and two whose index types marshal
        /// alike would otherwise declare the same private method twice. The <c>subscript_</c> prefix
        /// and the <c>_Get</c> / <c>_Set</c> suffix the accessor recognizers read are kept.
        /// </summary>
        private static void RenameAccessors(SubscriptDecl subscriptDecl, string token)
        {
            if (token.Length == 0)
                return;
            foreach (var accessor in subscriptDecl.Accessors)
            {
                if (accessor.Method.Name == "subscript_Get")
                    accessor.Method.Name = $"subscript_{token}_Get";
                else if (accessor.Method.Name == "subscript_Set")
                    accessor.Method.Name = $"subscript_{token}_Set";
            }
        }

        /// <summary>
        /// The C# index types as one identifier fragment: <c>nint,nint</c> gives <c>NintNint</c>,
        /// <c>global::Foo.Bar?</c> gives <c>GlobalFooBar</c>.
        /// </summary>
        private static string IndexTypeToken(IEnumerable<string> indexTypeNames)
        {
            var token = new System.Text.StringBuilder();
            foreach (var typeName in indexTypeNames)
            {
                var upper = true;
                foreach (var ch in typeName)
                {
                    if (!char.IsAsciiLetterOrDigit(ch))
                    {
                        upper = true;
                        continue;
                    }
                    token.Append(upper ? char.ToUpperInvariant(ch) : ch);
                    upper = false;
                }
            }
            return token.ToString();
        }

        /// <summary>
        /// Emits a labeled subscript whose indexer signature a sibling holds as two named methods,
        /// <c>Get{Labels}(index…)</c> and <c>Set{Labels}(index…, value)</c>. Each body is the one the
        /// indexer accessor would carry; only its <c>get</c> / <c>set</c> keyword becomes the method
        /// header, so the two arms cannot drift apart in how they marshal.
        /// </summary>
        private static void EmitNamedAccessors(
            CSharpWriter csWriter,
            SubscriptDecl subscriptDecl,
            ITypeDatabase typeDatabase,
            string returnTypeName,
            List<(string typeName, string paramName, ITypeProjection? projection)> paramInfos,
            string? currentModuleName,
            string helperPrefix,
            ModuleEmissionContext? emissionContext,
            string labelToken)
        {
            var (getName, setName) = NamedAccessorNames(labelToken);
            var paramList = string.Join(", ", paramInfos.Select(p => $"{p.typeName} {p.paramName}"));
            var indexTypes = string.Join(",", paramInfos.Select(p => p.typeName));
            var declaringName = subscriptDecl.ParentDecl?.Name ?? "";
            var swiftSignature = NameProvider.GetSubscriptSwiftSignature(subscriptDecl);

            var getter = subscriptDecl.Accessors.OfType<GetAccessorDecl>().FirstOrDefault();
            if (getter != null)
            {
                EmitMemberAttributes(csWriter, subscriptDecl, typeDatabase, emissionContext, recordDegradations: true);
                RecordNamedAccessor(emissionContext, subscriptDecl, getter, getName, $"{getName}({indexTypes})", typeDatabase);
                var start = csWriter.CurrentOffset;
                EmitIndexerGetter(csWriter, getter, subscriptDecl, typeDatabase, paramInfos, currentModuleName, helperPrefix, emissionContext);
                RewriteAccessorKeyword(csWriter, start, "get", $"public {returnTypeName} {getName}({paramList})");
                csWriter.WriteLine();
                ReportCollector.RecordOverloadRenamed(declaringName, swiftSignature, "this[]", getName,
                    OverloadNameOutcome.LabelDerived.ToString());
            }

            var setter = subscriptDecl.Accessors.OfType<SetAccessorDecl>().FirstOrDefault();
            if (setter != null)
            {
                EmitMemberAttributes(csWriter, subscriptDecl, typeDatabase, emissionContext, recordDegradations: getter == null);
                RecordNamedAccessor(emissionContext, subscriptDecl, setter, setName,
                    $"{setName}({indexTypes},{returnTypeName})", typeDatabase);
                var start = csWriter.CurrentOffset;
                EmitIndexerSetter(csWriter, setter, subscriptDecl, typeDatabase, paramInfos, currentModuleName, emissionContext);
                var valueSeparator = paramList.Length > 0 ? ", " : "";
                RewriteAccessorKeyword(csWriter, start, "set", $"public void {setName}({paramList}{valueSeparator}{returnTypeName} value)");
                csWriter.WriteLine();
                ReportCollector.RecordOverloadRenamed(declaringName, swiftSignature, "this[]", setName,
                    OverloadNameOutcome.LabelDerived.ToString());
            }
        }

        private static void RecordNamedAccessor(ModuleEmissionContext? emissionContext, SubscriptDecl subscriptDecl,
            AccessorDecl accessor, string name, string projectedKey, ITypeDatabase typeDatabase)
        {
            if (emissionContext is null)
                return;
            var symbol = emissionContext.BuildAccessorEntrySymbol(new[] { accessor }) ?? subscriptDecl.MangledName;
            emissionContext.RecordApiManifestEntry(
                ModuleEmissionContext.BuildApiManifestKey(subscriptDecl.ParentDecl, name, projectedKey, typeDatabase),
                symbol, subscriptDecl, typeDatabase);
        }

        /// <summary>
        /// Replaces the first <paramref name="keyword"/> accessor keyword written since
        /// <paramref name="start"/> (a line opening <c>get =&gt;</c>, <c>get {</c>, <c>set =&gt;</c> or
        /// <c>set {</c>, past any attribute lines) with <paramref name="header"/>.
        /// </summary>
        private static void RewriteAccessorKeyword(CSharpWriter csWriter, int start, string keyword, string header)
        {
            var text = csWriter.WrittenText;
            var lineStart = start;
            while (lineStart < text.Length)
            {
                var lineEnd = text.IndexOf('\n', lineStart);
                if (lineEnd < 0)
                    lineEnd = text.Length;
                var at = lineStart;
                while (at < lineEnd && (text[at] == ' ' || text[at] == '\t'))
                    at++;
                var after = at + keyword.Length;
                if (after < lineEnd && string.CompareOrdinal(text, at, keyword, 0, keyword.Length) == 0
                    && text[after] is ' ' or '{')
                {
                    csWriter.ReplaceWritten(at, keyword.Length, header);
                    return;
                }
                lineStart = lineEnd + 1;
            }
            throw new InvalidOperationException($"Subscript accessor body carries no '{keyword}' keyword to name.");
        }

        /// <summary>
        /// Writes what precedes a subscript member's declaration: the main-actor remark and marker,
        /// the unsupported-type flag and the availability attributes.
        /// </summary>
        private static void EmitMemberAttributes(
            CSharpWriter csWriter,
            SubscriptDecl subscriptDecl,
            ITypeDatabase typeDatabase,
            ModuleEmissionContext? emissionContext,
            bool recordDegradations)
        {
            // Surface Swift @MainActor isolation on the public indexer, mirroring EXACTLY the oracle
            // inputs the Swift @_cdecl subscript wrapper uses (SubscriptWrapperEmitter): the accessor's
            // own isolation flags plus the parent type's. This keeps the consumer-facing contract in
            // lock-step with the wrapper's actual isolation — a @MainActor-isolated subscript (today via
            // its enclosing @MainActor type) gets the [SwiftMainActor] marker + a main-thread <remarks>.
            // Per-member @MainActor on a subscript (on a non-isolated type) is not yet surfaced here for
            // the same reason it is not yet @MainActor on the Swift wrapper: the accessor isolation flags
            // are not populated per-member, and propagating them must move both sides together.
            // The remark is written first: every doc line precedes the indexer's attributes (CS1587).
            var isolationAccessor =
                subscriptDecl.Accessors.OfType<GetAccessorDecl>().FirstOrDefault()?.Method
                ?? subscriptDecl.Accessors.OfType<SetAccessorDecl>().FirstOrDefault()?.Method;
            var needsMainActor = WrapperValidation.NeedsMainActorAnnotation(
                subscriptDecl.ParentDecl,
                isolationAccessor?.IsMainActorIsolated ?? false,
                isolationAccessor?.IsNonisolated ?? false);
            if (needsMainActor)
                TypeAnnotationHelper.EmitSwiftMainActorMemberRemarks(csWriter);

            // Emit one [UnsupportedSwiftType] flag if the return type OR any index parameter degrades
            // to AnyType. Scanning only the return type left a subscript like
            // `subscript(_ key: any PWithAssociatedType) -> Int` with a silent `object` index param —
            // no flag and no SWIFTBIND023 (the protocol-subscript path already scans index params).
            var closureHandler = new ClosureHandler(typeDatabase);
            if (UnsupportedSwiftTypeSupport.TryFindFallbackInfo(typeDatabase, closureHandler, subscriptDecl.ReturnTypeSpec, out var fallbackInfo))
            {
                UnsupportedSwiftTypeSupport.EmitAttribute(csWriter, fallbackInfo, emissionContext);
            }
            else
            {
                foreach (var indexParam in subscriptDecl.IndexParameters)
                {
                    if (UnsupportedSwiftTypeSupport.TryFindFallbackInfo(typeDatabase, closureHandler, indexParam.SwiftTypeSpec, out var indexFallbackInfo))
                    {
                        UnsupportedSwiftTypeSupport.EmitAttribute(csWriter, indexFallbackInfo, emissionContext);
                        break; // One attribute is enough to flag the indexer
                    }
                }
            }

            // Record EVERY distinct degraded existential across the indexer (return + each index
            // parameter), not just the one the flag names, so SWIFTBIND023 fires per distinct type.
            if (recordDegradations)
                UnsupportedSwiftTypeSupport.RecordExistentialDegradations(
                    emissionContext, typeDatabase, closureHandler,
                    new[] { subscriptDecl.ReturnTypeSpec }.Concat(subscriptDecl.IndexParameters.Select(p => p.SwiftTypeSpec)));

            if (needsMainActor)
                TypeAnnotationHelper.EmitSwiftMainActorMemberAttribute(csWriter);

            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, subscriptDecl, subscriptDecl.ParentDecl, emitObsolete: true);
        }

        /// <summary>
        /// Emits the C# indexer syntax with getter/setter bodies that call the accessor methods.
        /// </summary>
        private static void EmitIndexer(
            CSharpWriter csWriter,
            SubscriptDecl subscriptDecl,
            ITypeDatabase typeDatabase,
            string returnTypeName,
            List<(string typeName, string paramName, ITypeProjection? projection)> paramInfos,
            string? currentModuleName,
            string helperPrefix = "",
            ModuleEmissionContext? emissionContext = null)
        {
            var paramList = string.Join(", ", paramInfos.Select(p => $"{p.typeName} {p.paramName}"));

            EmitMemberAttributes(csWriter, subscriptDecl, typeDatabase, emissionContext, recordDegradations: true);
            // Record the indexer against the same index types the declaration below is written from.
            emissionContext?.RecordSubscriptApiManifestEntry(
                subscriptDecl, paramInfos.Select(p => p.typeName), typeDatabase);
            csWriter.WriteLine($"public {returnTypeName} this[{paramList}]");
            csWriter.WriteLine("{");
            csWriter.Indent++;

            var getter = subscriptDecl.Accessors.OfType<GetAccessorDecl>().FirstOrDefault();
            if (getter != null)
            {
                EmitIndexerGetter(csWriter, getter, subscriptDecl, typeDatabase, paramInfos, currentModuleName, helperPrefix, emissionContext);
            }

            var setter = subscriptDecl.Accessors.OfType<SetAccessorDecl>().FirstOrDefault();
            if (setter != null)
            {
                EmitIndexerSetter(csWriter, setter, subscriptDecl, typeDatabase, paramInfos, currentModuleName, emissionContext);
            }

            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();
        }

        private static void EmitIndexerGetter(
            CSharpWriter csWriter,
            GetAccessorDecl getter,
            SubscriptDecl subscriptDecl,
            ITypeDatabase typeDatabase,
            List<(string typeName, string paramName, ITypeProjection? projection)> paramInfos,
            string? currentModuleName,
            string helperPrefix = "",
            ModuleEmissionContext? emissionContext = null)
        {
            var methodName = NameProvider.GetMethodName(getter.Method.Name, null);
            bool isCdecl = getter.Method.UsesCdeclPropertyWrapper;
            var (convertedArgs, setupLines, usingLines) = BuildIndexParamConversions(paramInfos, isCdecl);
            var args = convertedArgs;
            bool hasStringIndexParam = isCdecl && paramInfos.Any(p => p.projection is StringProjection);

            // @_cdecl subscript wrapper: String getters return SBW_Utf8Slice → decode to string
            if (isCdecl && WitnessDispatchEmitter.IsStringType(subscriptDecl.ReturnTypeSpec))
            {
                EmitCdeclGetterWithFixedBlock(csWriter, methodName, args, setupLines, usingLines,
                    paramInfos, hasStringIndexParam, returnProjection: null, isStringReturn: true, helperPrefix: helperPrefix);
                return;
            }

            // Scalar existential subscript getter: the private `{Name}_Get()` wrapper accessor restubbed to a
            // suppressed-proxy throw (recorded by WrapperEmitter, which cannot poison the accessor itself
            // without breaking the `get => {Name}_Get(...)` delegation). Poison the PUBLIC indexer getter at
            // compile time (SB0006) so a scalar `any P` read fails visibly, not just at runtime — the subscript
            // twin of the PropertyHandler scalar-existential getter gate. The scalar projection does NOT throw
            // during element conversion (only the collection/optional element path below does), so this side-
            // table check is the only signal for it. The report row is already recorded at the accessor restub;
            // the throwing body stays as the runtime backstop, and the setter (if any) remains usable.
            if (emissionContext?.WasAccessorProduceThrow(getter.Method) == true)
            {
                WrapperEmitter.EmitSuppressedProxyReadPoison(csWriter);
                csWriter.WriteLine($"get => throw new NotSupportedException(\"{WrapperEmitter.ProxySuppressedMessage}\");");
                // Tell the deferred int/uint convenience-overload pass this primary getter is poisoned, so
                // it mirrors the poison instead of forwarding `this[(nint)i]` into a CS0619/SB0006 read.
                emissionContext.RecordSubscriptGetterProduceThrow(subscriptDecl);
                return;
            }

            var retProjection = s_projectionFactory.Project(subscriptDecl.ReturnTypeSpec,
                new ProjectionContext
                {
                    TypeDatabase = typeDatabase,
                    IsParameter = false,
                    // Thread EmissionContext so a collection/optional getter whose existential element's
                    // proxy was suppressed throws SuppressedProxyReferenceException during the AsProjected
                    // element projection (the change-8 suppressed-proxy emit-time gate) instead of emitting
                    // a dangling `new {Proxy}(`.
                    EmissionContext = emissionContext,
                    // The getter body converts through this projection, so a sibling module's
                    // existential element must name its owning module here too.
                    CurrentModuleName = currentModuleName,
                });

            // Probe the return projection for a suppressed-proxy element BEFORE any getter body is written.
            // GetAccessorGetterConversion is pure string projection; if a collection/optional element's
            // existential proxy was suppressed it throws here, and we restub the indexer getter while
            // keeping the public member. Probing first keeps this Hazard-D-safe — the downstream branches
            // (EmitCdeclGetterWithFixedBlock / the plain projection path) write incrementally and can't be
            // rolled back, so the throw must be caught before they emit anything. Matches the scalar
            // existential getter (wrapper-accessor restub) and the retired CoGater's public-member rewrite.
            if (retProjection != null)
            {
                try
                {
                    _ = GetAccessorGetterConversion(retProjection, $"{methodName}({args})");
                }
                catch (SuppressedProxyReferenceException ex)
                {
                    // Poison the indexer getter at compile time (SB0006) so reads fail visibly, not just
                    // at runtime. Probe-first means nothing is written yet, so the marker leads cleanly.
                    WrapperEmitter.EmitSuppressedProxyReadPoison(csWriter);
                    csWriter.WriteLine($"get => throw new NotSupportedException(\"{WrapperEmitter.ProxySuppressedMessage}\");");
                    SuppressedProxyReporting.Record(subscriptDecl, SuppressedProxyReporting.Site.ProduceThrow, ex.ProxyClassName, AccessorKind.SubscriptGetter);
                    // Tell the deferred int/uint convenience-overload pass this primary getter is poisoned, so
                    // it mirrors the poison instead of forwarding `this[(nint)i]` into a CS0619/SB0006 read.
                    emissionContext?.RecordSubscriptGetterProduceThrow(subscriptDecl);
                    return;
                }
            }

            // @_cdecl subscript wrapper with string index params: wrap call in unsafe fixed block
            // Pass retProjection so element type conversion (e.g. SwiftString→string) is applied.
            if (hasStringIndexParam)
            {
                EmitCdeclGetterWithFixedBlock(csWriter, methodName, args, setupLines, usingLines,
                    paramInfos, hasStringIndexParam, returnProjection: retProjection, isStringReturn: false, helperPrefix: helperPrefix);
                return;
            }

            // If any index param needs conversion, we must use block form
            bool hasParamConversion = setupLines.Count > 0 || usingLines.Count > 0;

            if (retProjection != null)
            {
                var (conv, requiresDisposal) = GetAccessorGetterConversion(retProjection, $"{methodName}({args})");
                if (conv != null)
                {
                    if (hasParamConversion || requiresDisposal)
                    {
                        var retLocal = AccessorScratchLocal("ret", paramInfos.Select(p => p.paramName));
                        var (usingConv, _) = GetAccessorGetterConversion(retProjection, retLocal);
                        csWriter.Write("get { ");
                        foreach (var line in usingLines) csWriter.Write($"{line} ");
                        foreach (var line in setupLines) csWriter.Write($"{line} ");
                        if (requiresDisposal)
                            csWriter.WriteLine($"using var {retLocal} = {methodName}({args}); return {usingConv}; }}");
                        else
                            csWriter.WriteLine($"return {conv}; }}");
                    }
                    else
                    {
                        csWriter.WriteLine($"get => {conv};");
                    }
                    return;
                }
            }
            if (hasParamConversion)
            {
                csWriter.Write("get { ");
                foreach (var line in usingLines) csWriter.Write($"{line} ");
                foreach (var line in setupLines) csWriter.Write($"{line} ");
                csWriter.WriteLine($"return {methodName}({args}); }}");
            }
            else
            {
                csWriter.WriteLine($"get => {methodName}({args});");
            }
        }

        /// <summary>
        /// Writes the availability attributes of a subscript's set accessor when its floor is
        /// stricter than the subscript's: a setter the OS symbol inventory's OS lacks while the
        /// getter ships. The backing setter method guards the call; this is what the consumer's
        /// analyzer sees on <c>value[index] = x</c>. As for a property setter, the accessor's own
        /// call into the backing method is under a CA1416 suppression the analyzer needs (it does
        /// not narrow a call site by accessor attributes); returns true when the caller must close
        /// it with <see cref="AvailabilityAttributeEmitter.EmitSetterAccessorAvailabilityEpilogue"/>
        /// right after the set accessor.
        /// </summary>
        internal static bool EmitStricterSetterAvailability(CSharpWriter csWriter, SubscriptDecl subscriptDecl)
        {
            var setter = subscriptDecl.Accessors.OfType<SetAccessorDecl>().FirstOrDefault();
            return AvailabilityAttributeEmitter.EmitSetterAccessorAvailability(
                csWriter, subscriptDecl.AvailabilityAnnotations, setter?.Method.AvailabilityAnnotations);
        }

        private static void EmitIndexerSetter(
            CSharpWriter csWriter,
            SetAccessorDecl setter,
            SubscriptDecl subscriptDecl,
            ITypeDatabase typeDatabase,
            List<(string typeName, string paramName, ITypeProjection? projection)> paramInfos,
            string? currentModuleName,
            ModuleEmissionContext? emissionContext = null)
        {
            // Every branch of the body writes exactly one set accessor, so the attributes precede it.
            var emittedSetterPragma = EmitStricterSetterAvailability(csWriter, subscriptDecl);
            try
            {
                EmitIndexerSetterBody(csWriter, setter, subscriptDecl, typeDatabase, paramInfos, currentModuleName, emissionContext);
            }
            finally
            {
                if (emittedSetterPragma)
                    AvailabilityAttributeEmitter.EmitSetterAccessorAvailabilityEpilogue(csWriter);
            }
        }

        /// <summary>
        /// The base the setter's <c>value</c> derives its scratch locals from (<c>valueFloorRoot</c>
        /// and the rest of the floor walk). The index parameters share the accessor's scope, so an
        /// index parameter spelled like one of those locals moves the base aside, the way
        /// <see cref="NameProvider.ResolveMarshallingBaseName"/> keeps a method's parameters apart.
        /// </summary>
        internal static string SetterValueLocalBaseName(IEnumerable<string> indexParameterNames)
            => NameProvider.ResolveMarshallingBaseName("value",
                indexParameterNames.Select(NameProvider.StripVerbatimPrefix).ToList());

        /// <summary>
        /// The name of the accessor's own scratch local <c>__{stem}</c> (the converted setter value,
        /// the getter's raw result), moved aside with a numeric suffix when an index parameter is
        /// spelled like it: the index parameters share the accessor's scope.
        /// </summary>
        internal static string AccessorScratchLocal(string stem, IEnumerable<string> indexParameterNames)
        {
            var taken = indexParameterNames.Select(NameProvider.StripVerbatimPrefix).ToHashSet(StringComparer.Ordinal);
            var name = "__" + stem;
            for (var suffix = 2; taken.Contains(name); suffix++)
                name = $"__{stem}{suffix}";
            return name;
        }

        private static void EmitIndexerSetterBody(
            CSharpWriter csWriter,
            SetAccessorDecl setter,
            SubscriptDecl subscriptDecl,
            ITypeDatabase typeDatabase,
            List<(string typeName, string paramName, ITypeProjection? projection)> paramInfos,
            string? currentModuleName,
            ModuleEmissionContext? emissionContext)
        {
            var methodName = NameProvider.GetMethodName(setter.Method.Name, null);
            bool isCdecl = setter.Method.UsesCdeclPropertyWrapper;
            var (convertedArgs, setupLines, usingLines) = BuildIndexParamConversions(paramInfos, isCdecl);
            // A floored enum case inside the new value is refused while it is still the public value:
            // the conversion below builds the Swift container the raw-typed accessor method takes.
            // (The indexer planner refuses container indices, so only the value can hold one.)
            if (SimpleEnumCaseFloors.ContainedValueRefusalLine(subscriptDecl.ReturnTypeSpec, "value",
                    SetterValueLocalBaseName(paramInfos.Select(p => p.paramName)), typeDatabase) is { } valueRefusal)
                usingLines.Insert(0, valueRefusal);
            var args = convertedArgs;
            bool hasStringIndexParam = isCdecl && paramInfos.Any(p => p.projection is StringProjection);

            // @_cdecl subscript wrapper: String setters encode to UTF-8 bytes, pin, pass pointer+length
            if (isCdecl && WitnessDispatchEmitter.IsStringType(subscriptDecl.ReturnTypeSpec))
            {
                EmitCdeclSetterWithFixedBlock(csWriter, methodName, args, setupLines, usingLines,
                    paramInfos, hasStringIndexParam, valueProjection: null, isStringValue: true);
                return;
            }

            var retProjection = s_projectionFactory.Project(subscriptDecl.ReturnTypeSpec,
                // Thread EmissionContext so a COLLECTION-valued subscript setter whose existential
                // element's proxy was suppressed drops the per-element `static __v => new {Proxy}(__v)`
                // wrap lambda (CONSUME arm) instead of emitting a dangling reference — the subscript
                // twin of the PropertyHandler container-setter gate. (Scalar existential subscript
                // values go through ExistentialContainerFactory.GetOrCreate, which constructs no proxy.)
                // The setter body converts through this projection, so a sibling module's
                // existential element must name its owning module here too.
                new ProjectionContext { TypeDatabase = typeDatabase, IsParameter = true, EmissionContext = emissionContext, CurrentModuleName = currentModuleName });

            // Persist the CONSUME degrade for the COLLECTION subscript-setter surface: a `[any P]`/`Set`/
            // `[K: any P]`/`(any P)?` value whose existential element's proxy was suppressed drops its
            // per-element wrap fallback inside the leaf projection (which owns no decl), or whose forward-only
            // proxy keeps the fallback but has no reverse carrier — the subscript twin
            // of the PropertyHandler container-setter gate. Recorded here, BEFORE the string-index early
            // return below: the fixed-block setter path (EmitCdeclSetterWithFixedBlock) still applies
            // retProjection and drops the same fallback, so it must not skip the report row.
            // A SCALAR existential value is the accessor method's own `newValue` parameter, whose consume
            // gate (PInvokeEmitter / WrapperEmitter.Marshalling) already recorded this degrade against the
            // accessor method, as it does for a scalar property setter: one member, one row.
            bool scalarValueRecordedByAccessor = retProjection is ExistentialProjection
                && emissionContext?.WasConsumeDegradedMember(setter.Method) == true;
            if (retProjection != null && !scalarValueRecordedByAccessor)
                foreach (var proxyName in SuppressedProxyProjectionWalk.CollectConsumeDegradedProxyNames(retProjection))
                    SuppressedProxyReporting.Record(subscriptDecl, SuppressedProxyReporting.Site.ConsumeDegraded, proxyName, AccessorKind.SubscriptSetter);

            // @_cdecl subscript wrapper with string index params: wrap call in unsafe fixed block
            // Pass retProjection so value type conversion (e.g. string→SwiftString) is applied.
            if (hasStringIndexParam)
            {
                EmitCdeclSetterWithFixedBlock(csWriter, methodName, args, setupLines, usingLines,
                    paramInfos, hasStringIndexParam, valueProjection: retProjection, isStringValue: false);
                return;
            }

            if (retProjection != null)
            {
                var (conv, requiresDisposal) = GetAccessorSetterConversion(retProjection, "value");
                if (conv != null)
                {
                    // Always block form when we have value conversion or param conversion
                    csWriter.Write("set { ");
                    foreach (var line in usingLines) csWriter.Write($"{line} ");
                    foreach (var line in setupLines) csWriter.Write($"{line} ");
                    if (requiresDisposal)
                    {
                        // An ObjC container bridge passes the handle of the collection `__val` keeps alive.
                        var valLocal = AccessorScratchLocal("val", paramInfos.Select(p => p.paramName));
                        var valArg = AccessorSetterConversionVisitor.HandleArgument(retProjection, valLocal);
                        csWriter.WriteLine($"using var {valLocal} = {conv}; {methodName}({valArg}, {args}); }}");
                    }
                    else
                    {
                        // A borrowed object pointer's owner is held until the accessor has returned.
                        var keepAlive = LiveHandleExpressions.PassesBorrowedObjectPointer(retProjection)
                            ? " " + LiveHandleExpressions.ArgumentKeepAlive("value") : "";
                        csWriter.WriteLine($"{methodName}({conv}, {args});{keepAlive} }}");
                    }
                    return;
                }
            }
            if (setupLines.Count > 0 || usingLines.Count > 0)
            {
                csWriter.Write("set { ");
                foreach (var line in usingLines) csWriter.Write($"{line} ");
                foreach (var line in setupLines) csWriter.Write($"{line} ");
                csWriter.WriteLine($"{methodName}(value, {args}); }}");
            }
            else
            {
                csWriter.WriteLine($"set => {methodName}(value, {args});");
            }
        }

        /// <summary>
        /// Builds conversion code for index parameters that need type conversion
        /// (e.g., string → SwiftString) when passing from the idiomatic public indexer
        /// signature to the raw-typed accessor method.
        /// </summary>
        private static (string convertedArgs, List<string> setupLines, List<string> usingLines) BuildIndexParamConversions(
            List<(string typeName, string paramName, ITypeProjection? projection)> paramInfos, bool isCdecl = false)
        {
            var argParts = new List<string>();
            var setupLines = new List<string>();
            var usingLines = new List<string>();

            foreach (var (_, paramName, proj) in paramInfos)
            {
                var bareName = NameProvider.StripVerbatimPrefix(paramName);
                if (proj is StringProjection)
                {
                    if (isCdecl)
                    {
                        // @_cdecl: string index params → UTF-8 bytes, pointer+length
                        var bytesName = $"__{bareName}Utf8";
                        setupLines.Add($"var {bytesName} = global::System.Text.Encoding.UTF8.GetBytes({paramName});");
                        // Pointer and length are passed as separate args; fixed block wrapping
                        // is handled by EmitCdeclGetterWithFixedBlock/EmitCdeclSetterWithFixedBlock.
                        argParts.Add($"(IntPtr)__{bareName}Ptr");
                        argParts.Add($"{bytesName}.Length");
                    }
                    else
                    {
                        var convertedName = $"__{bareName}Swift";
                        usingLines.Add($"using var {convertedName} = new SwiftString({paramName});");
                        argParts.Add(convertedName);
                    }
                }
                else if (proj is DataProjection)
                {
                    var convertedName = $"__{bareName}Swift";
                    setupLines.Add($"var {convertedName} = Swift.Foundation.Data.FromByteArray({paramName});");
                    argParts.Add(convertedName);
                }
                else if (proj is DateProjection)
                {
                    var convertedName = $"__{bareName}Swift";
                    setupLines.Add($"var {convertedName} = ({paramName} - {DateProjection.SwiftEpoch}).TotalSeconds;");
                    argParts.Add(convertedName);
                }
                else if (proj is NativeRemappedProjection nrp)
                {
                    var convertedName = $"__{bareName}Swift";
                    var convExpr = nrp.FromFactoryMethod != null
                        ? $"{nrp.SwiftWrapperType}.{nrp.FromFactoryMethod}({paramName})"
                        : $"new {nrp.SwiftWrapperType}({paramName})";
                    if (nrp.RequiresDisposal)
                        usingLines.Add($"using var {convertedName} = {convExpr};");
                    else
                        setupLines.Add($"var {convertedName} = {convExpr};");
                    argParts.Add(convertedName);
                }
                else
                {
                    argParts.Add(paramName);
                }
            }

            return (string.Join(", ", argParts), setupLines, usingLines);
        }

        /// <summary>
        /// Emits a @_cdecl subscript getter body with unsafe fixed blocks for string index params.
        /// </summary>
        internal static void EmitCdeclGetterWithFixedBlock(
            CSharpWriter csWriter, string methodName, string args,
            List<string> setupLines, List<string> usingLines,
            List<(string typeName, string paramName, ITypeProjection? projection)> paramInfos,
            bool hasStringIndexParam, ITypeProjection? returnProjection, bool isStringReturn,
            string helperPrefix = "")
        {
            csWriter.WriteLine("get {");
            csWriter.Indent++;
            foreach (var line in usingLines) csWriter.WriteLine(line);
            foreach (var line in setupLines) csWriter.WriteLine(line);

            if (hasStringIndexParam)
            {
                // Emit nested fixed blocks for each string index param
                var fixedParams = GetFixedParamNames(paramInfos);
                csWriter.WriteLine("unsafe {");
                csWriter.Indent++;
                foreach (var (bareName, bytesName) in fixedParams)
                    csWriter.WriteLine($"fixed (byte* __{bareName}Ptr = __{bareName}Utf8) {{");
                csWriter.Indent += fixedParams.Count;
            }

            if (isStringReturn)
            {
                csWriter.WriteLine($"return SwiftMarshal.ReadUtf8Slice({methodName}({args}));");
            }
            else
            {
                // Apply return projection if present (e.g. SwiftString→string, Data→byte[])
                EmitProjectedReturn(csWriter, methodName, args, returnProjection,
                    AccessorScratchLocal("ret", paramInfos.Select(p => p.paramName)));
            }

            if (hasStringIndexParam)
            {
                var fixedParams = GetFixedParamNames(paramInfos);
                for (int i = 0; i < fixedParams.Count; i++)
                    csWriter.Write("}");
                csWriter.WriteLine();
                csWriter.Indent -= fixedParams.Count;
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }

            csWriter.Indent--;
            csWriter.WriteLine("}");
        }

        /// <summary>
        /// Emits a projected return statement, applying conversion if the return type needs it.
        /// </summary>
        internal static void EmitProjectedReturn(CSharpWriter csWriter, string methodName, string args, ITypeProjection? projection,
            string retLocal = "__ret")
        {
            if (projection != null)
            {
                var (conv, requiresDisposal) = GetAccessorGetterConversion(projection, $"{methodName}({args})");
                if (conv != null)
                {
                    if (requiresDisposal)
                    {
                        var (usingConv, _) = GetAccessorGetterConversion(projection, retLocal);
                        csWriter.WriteLine($"using var {retLocal} = {methodName}({args}); return {usingConv};");
                    }
                    else
                    {
                        csWriter.WriteLine($"return {conv};");
                    }
                    return;
                }
            }
            csWriter.WriteLine($"return {methodName}({args});");
        }

        /// <summary>
        /// Emits a @_cdecl subscript setter body with unsafe fixed blocks for string index params.
        /// </summary>
        internal static void EmitCdeclSetterWithFixedBlock(
            CSharpWriter csWriter, string methodName, string args,
            List<string> setupLines, List<string> usingLines,
            List<(string typeName, string paramName, ITypeProjection? projection)> paramInfos,
            bool hasStringIndexParam, ITypeProjection? valueProjection, bool isStringValue)
        {
            csWriter.WriteLine("set {");
            csWriter.Indent++;
            foreach (var line in usingLines) csWriter.WriteLine(line);
            foreach (var line in setupLines) csWriter.WriteLine(line);

            // For string value (subscript return type is String), encode the newValue
            if (isStringValue)
            {
                csWriter.WriteLine("var __valueUtf8 = global::System.Text.Encoding.UTF8.GetBytes(value);");
            }

            if (hasStringIndexParam || isStringValue)
            {
                csWriter.WriteLine("unsafe {");
                csWriter.Indent++;

                // Fixed block for value string
                if (isStringValue)
                    csWriter.WriteLine("fixed (byte* __valuePtr = __valueUtf8) {");

                // Fixed blocks for string index params
                var fixedParams = GetFixedParamNames(paramInfos);
                foreach (var (bareName, _) in fixedParams)
                    csWriter.WriteLine($"fixed (byte* __{bareName}Ptr = __{bareName}Utf8) {{");
                csWriter.Indent += fixedParams.Count + (isStringValue ? 1 : 0);

                if (isStringValue)
                {
                    csWriter.WriteLine($"{methodName}((IntPtr)__valuePtr, __valueUtf8.Length, {args});");
                }
                else
                {
                    EmitProjectedSetterCall(csWriter, methodName, args, valueProjection,
                        AccessorScratchLocal("val", paramInfos.Select(p => p.paramName)));
                }

                int closingBraces = fixedParams.Count + (isStringValue ? 1 : 0);
                for (int i = 0; i < closingBraces; i++)
                    csWriter.Write("}");
                csWriter.WriteLine();
                csWriter.Indent -= closingBraces;
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }
            else
            {
                EmitProjectedSetterCall(csWriter, methodName, args, valueProjection,
                        AccessorScratchLocal("val", paramInfos.Select(p => p.paramName)));
            }

            csWriter.Indent--;
            csWriter.WriteLine("}");
        }

        /// <summary>
        /// Emits a setter call, applying value projection conversion if present.
        /// </summary>
        internal static void EmitProjectedSetterCall(CSharpWriter csWriter, string methodName, string args, ITypeProjection? valueProjection,
            string valLocal = "__val")
        {
            if (valueProjection != null)
            {
                var (conv, requiresDisposal) = GetAccessorSetterConversion(valueProjection, "value");
                if (conv != null)
                {
                    if (requiresDisposal)
                    {
                        // An ObjC container bridge passes the handle of the collection `__val` keeps alive.
                        var valArg = AccessorSetterConversionVisitor.HandleArgument(valueProjection, valLocal);
                        csWriter.WriteLine($"using var {valLocal} = {conv}; {methodName}({valArg}, {args});");
                    }
                    else
                    {
                        csWriter.WriteLine($"{methodName}({conv}, {args});");
                        if (LiveHandleExpressions.PassesBorrowedObjectPointer(valueProjection))
                            csWriter.WriteLine(LiveHandleExpressions.ArgumentKeepAlive("value"));
                    }
                    return;
                }
            }
            csWriter.WriteLine($"{methodName}(value, {args});");
        }

        /// <summary>
        /// Gets the fixed parameter names for string index params that need unsafe fixed blocks.
        /// </summary>
        private static List<(string bareName, string bytesName)> GetFixedParamNames(
            List<(string typeName, string paramName, ITypeProjection? projection)> paramInfos)
        {
            var result = new List<(string, string)>();
            foreach (var (_, paramName, proj) in paramInfos)
            {
                if (proj is StringProjection)
                {
                    var bareName = NameProvider.StripVerbatimPrefix(paramName);
                    result.Add((bareName, $"__{bareName}Utf8"));
                }
            }
            return result;
        }

        /// <summary>
        /// Resolves a TypeSpec to a C# type name for subscript signatures.
        /// Uses factory projection first (idiomatic types), falls back to raw type translation.
        /// </summary>
        private static string ResolveSubscriptTypeName(
            TypeSpec typeSpec,
            ITypeDatabase typeDatabase,
            BoundGenericsHandler boundGenericsHandler,
            bool isParameter,
            string? currentModuleName)
        {
            // Try factory projection first for idiomatic types. This projection owns the public
            // indexer type, so it needs the emitting module to qualify a sibling module's
            // existential — otherwise `subscript(i: Int) -> any A.P` emits a bare `IP`.
            var projection = s_projectionFactory.Project(typeSpec,
                new ProjectionContext { TypeDatabase = typeDatabase, IsParameter = isParameter, CurrentModuleName = currentModuleName });
            if (projection != null)
                return projection.PublicType;

            // Tuples render with Swift's `(label: Type, ...)` grammar via TypeSpec.ToString();
            // route them through TupleHandler so the C# subscript signature uses the correct
            // `(Type label, ...)` form. Element TypeSpecs are recursively resolved via this
            // same routine so nested generic params, optionals, etc. project consistently.
            if (typeSpec is TupleTypeSpec tupleTypeSpec)
            {
                var tupleHandler = new TupleHandler(typeDatabase, currentModuleName);
                return tupleHandler.GetCSharpTupleType(tupleTypeSpec,
                    elementSpec => ResolveSubscriptTypeName(elementSpec, typeDatabase, boundGenericsHandler, isParameter, currentModuleName));
            }

            // Check bound generics
            if (typeSpec is NamedTypeSpec namedType && namedType.ContainsGenericParameters)
            {
                return boundGenericsHandler.TranslateBoundGenericTypeToCSharp(typeSpec, GenericContext.Empty);
            }

            // Fall back to raw type translation
            if (typeDatabase.TryGetTypeRecord(typeSpec, out var record))
                return record.CSharpTypeName.FullyQualifiedName;

            return typeSpec.ToString();
        }

        // Getter/setter conversion helpers — delegates to shared AccessorConversionVisitors

        internal static (string? conversion, bool requiresDisposal) GetAccessorGetterConversion(
            ITypeProjection projection, string resultExpr)
        {
            return projection.Accept(new AccessorGetterConversionVisitor(resultExpr));
        }

        internal static (string? conversion, bool requiresDisposal) GetOptionalAccessorGetterConversion(
            OptionalProjection opt, string resultExpr)
        {
            return AccessorGetterConversionVisitor.OptionalAccessorGetterConversion(opt, resultExpr);
        }

        internal static (string? conversion, bool requiresDisposal) GetAccessorSetterConversion(
            ITypeProjection projection, string valueExpr)
        {
            return projection.Accept(new AccessorSetterConversionVisitor(valueExpr));
        }

        internal static (string? conversion, bool requiresDisposal) GetSetAccessorSetterConversion(
            SetProjection set, string valueExpr)
        {
            return AccessorSetterConversionVisitor.SetSetterConversion(set, valueExpr);
        }

        internal static (string? conversion, bool requiresDisposal) GetOptionalAccessorSetterConversion(
            OptionalProjection opt, string valueExpr)
        {
            return AccessorSetterConversionVisitor.OptionalSetterConversion(opt, valueExpr);
        }
    }
}
