// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;

namespace BindingsGeneration;

/// <summary>
/// Async-throws path for concrete protocol specialization. Synthesizes a concrete
/// <see cref="MethodDecl"/> per conformer, substitutes the generic parameter in the
/// signature, and reuses <see cref="WrapperEmitter"/> + <see cref="PInvokeEmitter"/>
/// to emit the async @_cdecl wrapper + CallConvCdecl P/Invoke. This delegates all
/// async marshalling (TaskCompletionSource, callbacks, cancellation, typed throws)
/// to the shared async harness instead of duplicating it in CSM.
/// </summary>
public static partial class ConcreteProtocolSpecializationEmitter
{
    internal static bool TryEmitConcreteOverloadAsync(
        CSharpWriter csWriter,
        SwiftWriter swiftWriter,
        MethodDecl originalMethod,
        TypeDecl parentTypeDecl,
        IReadOnlyList<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)> pairing,
        string moduleName,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext emissionContext,
        ILogger logger,
        CsmOverloadLedger overloadLedger,
        DeclId? surfaceOwner = null)
    {
        // Phase B path accepts 1+ pairings. The first pairing's conformer is used for
        // symbol naming / logging — additional pairings are applied via substitution.
        var conformer = pairing[0].Conformer;

        if (!PassesAsyncMethodLevelGuards(originalMethod, parentTypeDecl, typeDatabase, logger))
            return false;

        if (!IsEmittableAsyncPairing(originalMethod, parentTypeDecl, pairing, typeDatabase, moduleName, out var conformerTypeSpecs, logger, originalMethod.Name))
        {
            // A conformer the specialization cannot render is a member the consumer would otherwise
            // have had, so it gets a row, keyed on the specialization as on the synchronous path.
            if (pairing.Select(p => DescribeAsyncStructuralConformerRefusal(p.Conformer, typeDatabase)).FirstOrDefault(r => r is not null) is { } structural)
            {
                ReportCollector.RecordMemberSkipped(
                    surfaceOwner ?? DeclIdFactory.ForSpecialization(DeclIdFactory.ForMethod(originalMethod), SpecializationKey(pairing)),
                    parentTypeDecl,
                    structural.Reason,
                    $"No concrete specialization for {string.Join(", ", pairing.Select(p => p.Conformer.SwiftQualifiedName))}: {structural.Details}.");
            }
            return false;
        }

        if (!TryBuildEmissionPlan(
                originalMethod, parentTypeDecl, pairing, conformerTypeSpecs,
                typeDatabase, moduleName,
                out var synthesized, out var signatureHandler,
                out var cdeclSymbol, out var sigKey, out var naming, logger))
            return false;

        // A specialization whose awaited call Swift would bind to a same-named declared-async sibling
        // is withheld with a row naming that sibling.
        if (LiftedSpecializationRival(synthesized, typeDatabase) is { } liftedCallWinner)
        {
            ReportCollector.RecordMemberSkipped(
                surfaceOwner ?? DeclIdFactory.ForSpecialization(DeclIdFactory.ForMethod(originalMethod), SpecializationKey(pairing)),
                parentTypeDecl,
                SkipReason.AmbiguousSwiftOverloadCall,
                $"The specialization for {string.Join(", ", pairing.Select(p => p.Conformer.SwiftQualifiedName))}: "
                    + SwiftOverloadCallPinning.LiftedCallSkipDetail(originalMethod, liftedCallWinner));
            return false;
        }

        // A member no label or parameter type names apart from a sibling closing to the same C#
        // signature (ResolveCsmAsyncMethodNameInput) is withheld with a row naming the sibling.
        if (naming.RefusedFor is { } contested)
        {
            RecordDuplicateSpecializationSignature(
                originalMethod, parentTypeDecl, pairing, surfaceOwner,
                $"{AsyncMemberName(originalMethod, null, NameProvider.BuildSiblingMemberNames(parentTypeDecl, typeDatabase))} (async signature {sigKey})",
                $"a specialization of {SwiftOverloadCallPinning.Describe(contested)}, and no argument label or "
                    + "parameter type names the two apart", logger);
            return false;
        }

        // Dedup: shared with the Phase-4a predicate via ModuleEmissionContext. Commit
        // promotes the predicate's reservation to Emitted; a second pairing of the
        // same method that collapses to the same sigKey fails here, preventing CS0111
        // duplicate-member emissions without breaking predicate idempotence.
        // A pairing the claim turns away is withheld with a skip row, never silently.
        var nameInput = naming.NameInput;
        if (!emissionContext.TryCommitCsmAsyncSignature(sigKey, originalMethod))
        {
            RecordDuplicateSpecializationSignature(
                originalMethod, parentTypeDecl, pairing, surfaceOwner,
                $"{AsyncMemberName(originalMethod, nameInput, NameProvider.BuildSiblingMemberNames(parentTypeDecl, typeDatabase))} (async signature {sigKey})",
                DescribeAsyncSignatureHolder(emissionContext, sigKey, originalMethod), logger);
            return false;
        }

        // Wrapper symbol dedup is independent — different methods/conformers should
        // never produce the same mangled wrapper symbol because the hash seed is
        // (method MangledName + all conformer qualified names).
        // same `SBW_CSM_` prefix as the sync path; this async-only
        // branch is gated by `IsAsync` upstream so the two paths never co-emit for the
        // same method. Per-kind method bucket is collision-safe.
        if (!emissionContext.TryAddMethodWrapperSymbol(cdeclSymbol, surfaceOwner ?? DeclIdFactory.ForMethod(originalMethod)))
        {
            return false;
        }

        // Declared in the parent's own body, the member steps around its properties and nested types
        // as the open-generic member does (the shared method name, AsyncMemberName).
        var siblingMemberNames = NameProvider.BuildSiblingMemberNames(parentTypeDecl, typeDatabase);
        var env = new MethodEnvironment(synthesized, typeDatabase, siblingMemberNames);
        env.EmissionContext = emissionContext;
        var naturalName = env.CSharpMethodName;
        if (nameInput != null)
            env.DisambiguatedNameInput = nameInput;
        // The name the specialization emitted under before it took the shared method name (named by
        // the family as it was then), kept as an obsolete forwarder when it differs, no other
        // declaration holds it and no sibling of the family now declares it.
        var former = ResolveAsyncNaming(originalMethod, parentTypeDecl, pairing, typeDatabase, moduleName, formerNames: true);
        ResolveCsmAsyncMethodNameInput(originalMethod, parentTypeDecl, pairing.ToArray(), typeDatabase, moduleName, out var familyNames);
        var legacyName = former.RefusedFor is null ? AsyncMemberName(originalMethod, former.NameInput, siblingMemberNames: null) : null;
        if (legacyName != null
            && !string.Equals(legacyName, env.CSharpMethodName, StringComparison.Ordinal)
            && !familyNames.Any(kv => !ReferenceEquals(kv.Key, originalMethod) && kv.Value.NameInput is { } siblingInput
                && string.Equals(AsyncMemberName(kv.Key, siblingInput, siblingMemberNames), legacyName, StringComparison.Ordinal))
            && !LegacyNameHeldByAnotherMember(originalMethod, parentTypeDecl, legacyName, siblingMemberNames)
            && sigKey.Split('|', 3) is { Length: >= 2 } keyParts
            && emissionContext.TryCommitCsmAsyncSignature(
                string.Join("|", new[] { keyParts[0], legacyName }.Concat(keyParts.Skip(2))), originalMethod))
            env.CsmLegacyCSharpName = legacyName;
        if (naming.HiddenConformerSuffix)
        {
            ReportCollector.RecordOverloadRenamed(
                parentTypeDecl.Name,
                DescribeCsmSpecialization(originalMethod, pairing),
                naturalName,
                env.CSharpMethodName,
                nameof(OverloadNameOutcome.TypeDerived));
        }

        csWriter.WriteLine();
        var wrapperEmitter = new WrapperEmitter(env, signatureHandler, null, emissionContext);
        wrapperEmitter.EmitMethod(csWriter, swiftWriter);
        if (env.CsmLegacyCSharpName != null)
            wrapperEmitter.TryEmitLegacyNameForwarders(csWriter, BaseHandler.GetProjectedCSharpMethodKey(synthesized, typeDatabase),
                new HashSet<string>(StringComparer.Ordinal), reservedOverloadShapes: null);
        PInvokeEmitter.EmitPInvoke(csWriter, env, signatureHandler);
        // The specialization's C# member, keyed as the method handler keys the members it emits,
        // recorded in the API manifest against the async entry point it calls and described as the
        // generic Swift method it specializes (see RecordSpecialization).
        var manifestKey = ModuleEmissionContext.BuildApiManifestKey(parentTypeDecl, env.CSharpMethodName,
            BaseHandler.GetProjectedCSharpMethodKey(synthesized, typeDatabase), typeDatabase,
            emissionContext.GetEmittedApiShape(synthesized));
        emissionContext.RecordApiManifestEntry(manifestKey, env.EmissionSymbol);
        emissionContext.RecordSwiftDeclaration(
            manifestKey,
            originalMethod, typeDatabase,
            string.Join(", ", pairing.Select(p => p.Conformer.SwiftQualifiedName)),
            SwiftDeclarationMapEmitter.ConcreteSpecialization);

        originalMethod.MarkEmitted();
        synthesized.MarkEmitted();

        // Emit trim overloads on the per-conformer specialized signature. The synthesized
        // MethodDecl has GenericParameters cleared (IsGeneric == false) and CSSignature
        // substituted with concrete conformer types, so the trim emitter's own bail on
        // method-level generics no longer fires and HasDefaultArg flags ride through.
        // Each trim variant emits its own _dbw_*/DBW_* Swift symbol whose body re-invokes
        // the original generic Swift method with the conformer-typed kept args; Swift
        // dispatches the generic at the call site and fills the trimmed defaults.
        //
        // Unlike the CSM-sync path, the CSM-async primary keeps every parameter and preserves
        // mappable trailing defaults inline (e.g. `nint tag = 13` on the C# surface), so a trim
        // variant that drops only the mappable suffix produces a signature ambiguous with the
        // primary at the call site (`AppendAsync(source, options)` would match both
        // `AppendAsync(source, options, tag = 13, ct)` and the trim-1 variant
        // `AppendAsync(source, options, ct)`). The keys the primary already covers via its inline
        // mappable defaults join the primary's own key in the type's ledger, and the trims run
        // once every primary of the type is reserved, so a trim cannot re-declare another
        // pairing's primary either.
        // Keyed as the deferred trims key themselves (DefaultParameterOverloadEmitter, from the env):
        // under the parent's member names, so a reservation lands on the name the trim emits under.
        overloadLedger.ReservePrimary(synthesized, typeDatabase, env.SiblingPropertyNames, nameInput);
        overloadLedger.Keys.UnionWith(BuildMappableSuffixShadowKeys(
            synthesized, originalMethod, pairing.ToArray(), typeDatabase, env.SiblingPropertyNames, nameInput));
        env.EmittedProjectedSignatures = overloadLedger.Keys;
        env.ReservedOverloadShapes = overloadLedger.Shapes;

        overloadLedger.Defer(() => DefaultParameterOverloadEmitter.TryEmitOverloads(
            csWriter, swiftWriter, env, logger, emissionContext));

        logger.LogInformation(
            "Emitted concrete async specialization: {Type}.{Method}<{Conformer}> → {Symbol}_async",
            parentTypeDecl.Name, originalMethod.Name, conformer.SwiftQualifiedName, cdeclSymbol);

        return true;
    }

    // ─── Shared dry-run plan (predicate + emitter) ─────────────────────

    /// <summary>
    /// Builds the full CSM-async emission plan for one pairing: cdecl wrapper symbol,
    /// substituted CSSignature, synthesized MethodDecl, SignatureHandler, and dedup
    /// sigKey. Returns false when substitution fails (unresolved
    /// <see cref="AssociatedTypeReferenceSpec"/>) or when the wrapper signature
    /// contains a placeholder type. Both the Phase-4a eligibility predicate and
    /// the real emitter go through this single path so they cannot diverge.
    /// </summary>
    private static bool TryBuildEmissionPlan(
        MethodDecl originalMethod,
        TypeDecl parentTypeDecl,
        IReadOnlyList<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)> pairing,
        NamedTypeSpec[] conformerTypeSpecs,
        ITypeDatabase typeDatabase,
        string moduleName,
        out MethodDecl synthesized,
        out SignatureHandler signatureHandler,
        out string cdeclSymbol,
        out string sigKey,
        out AsyncSpecializationNaming naming,
        ILogger? logger = null)
    {
        sigKey = null!;
        naming = default;
        if (!TryBuildEmissionPlanCore(
                originalMethod, parentTypeDecl, pairing, conformerTypeSpecs, typeDatabase, moduleName,
                out synthesized, out signatureHandler, out cdeclSymbol, out var substitutedSignature, logger))
            return false;

        // The name comes from the sibling family this pairing closes into (see
        // ResolveCsmAsyncMethodNameInput), and the key holds the member the consumer sees.
        naming = ResolveAsyncNaming(originalMethod, parentTypeDecl, pairing, typeDatabase, moduleName);
        var csMethodName = AsyncMemberName(originalMethod, naming.NameInput, NameProvider.BuildSiblingMemberNames(parentTypeDecl, typeDatabase));
        sigKey = BuildAsyncSignatureKey(parentTypeDecl, csMethodName, originalMethod, pairing.ToArray(), substitutedSignature);
        return true;
    }

    /// <summary>
    /// The pairing-dependent part of an async specialization's plan that does not depend on its
    /// C# name: the wrapper symbol, the substituted signature, the synthesized declaration and its
    /// signature handler. False when substitution fails or the wrapper signature holds a placeholder.
    /// </summary>
    private static bool TryBuildEmissionPlanCore(
        MethodDecl originalMethod,
        TypeDecl parentTypeDecl,
        IReadOnlyList<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)> pairing,
        NamedTypeSpec[] conformerTypeSpecs,
        ITypeDatabase typeDatabase,
        string moduleName,
        out MethodDecl synthesized,
        out SignatureHandler signatureHandler,
        out string cdeclSymbol,
        out List<ArgumentDecl> substitutedSignature,
        ILogger? logger = null)
    {
        synthesized = null!;
        signatureHandler = null!;
        cdeclSymbol = null!;

        var safeConformerName = string.Join("_",
            pairing.Select(p => SanitizeTypeName(p.Conformer.SwiftQualifiedName)));
        var methodName = originalMethod.Name;
        var hashSeed = originalMethod.MangledName + string.Join("|",
            pairing.Select(p => p.Conformer.SwiftQualifiedName));
        var mangledHash = EmitterUtility.DeterministicHash8(hashSeed);
        cdeclSymbol = $"SBW_CSM_{moduleName}_{parentTypeDecl.Name}_{safeConformerName}_{methodName}_{mangledHash}";

        // Substitute each pairing's generic-param name → conformer TypeSpec. Applied
        // sequentially so AssociatedTypeReferenceSpec resolution sees earlier subs.
        substitutedSignature = new List<ArgumentDecl>(originalMethod.CSSignature.Count);
        foreach (var arg in originalMethod.CSSignature)
            substitutedSignature.Add(arg);

        var declaredNames = DeclaredGenericNames(pairing, originalMethod);
        for (int i = 0; i < pairing.Count; i++)
        {
            var genericName = pairing[i].Param.GenericParam.TypeName;
            var altGenericName = GetAlternateDepthName(genericName, declaredNames);
            bool substitutionOk = true;

            for (int j = 0; j < substitutedSignature.Count; j++)
            {
                var arg = substitutedSignature[j];
                var substituted = SubstituteTypeSpec(
                    arg.SwiftTypeSpec, genericName, altGenericName,
                    conformerTypeSpecs[i], pairing[i].Conformer, ref substitutionOk);
                if (!substitutionOk)
                {
                    logger?.LogDebug(
                        "CSM-async: Plan rejected for {Method}+{Conformer} — substitution failed (unresolved associated type).",
                        originalMethod.Name, pairing[i].Conformer.SwiftQualifiedName);
                    return false;
                }

                substitutedSignature[j] = arg with
                {
                    SwiftTypeSpec = substituted,
                    IsGeneric = arg.IsGeneric && ReferenceEquals(substituted, arg.SwiftTypeSpec) ? arg.IsGeneric : false,
                };
            }
        }

        var mergedAvailability = WrapperEmitterHelpers.MergeAvailability(
            originalMethod.AvailabilityAnnotations, parentTypeDecl);
        if (pairing[0].Conformer.AvailabilityAnnotations is { Count: > 0 } conformerAvailability)
        {
            var combined = mergedAvailability is null
                ? new List<AvailabilityAnnotation>()
                : new List<AvailabilityAnnotation>(mergedAvailability);
            combined.AddRange(conformerAvailability);
            mergedAvailability = combined;
        }

        synthesized = originalMethod with
        {
            MangledName = cdeclSymbol,
            SpecializedFrom = originalMethod.SpecializedFrom ?? originalMethod,
            GenericParameters = new List<GenericArgumentDecl>(),
            CSSignature = substitutedSignature,
            RawGenericSig = null,
            AvailabilityAnnotations = mergedAvailability is null
                ? null
                : new List<AvailabilityAnnotation>(mergedAvailability),
            WasEmitted = false,
        };
        synthesized.UsesCdeclMethodWrapper = true;

        var env = new MethodEnvironment(synthesized, typeDatabase);
        signatureHandler = new SignatureHandler(env);
        if (signatureHandler.GetWrapperSignature().ContainsPlaceholder)
        {
            logger?.LogDebug(
                "CSM-async: Plan rejected for {Method}+{Conformer} — signature contains placeholder.",
                originalMethod.Name, pairing[0].Conformer.SwiftQualifiedName);
            return false;
        }

        return true;
    }

    // ─── TypeSpec substitution ──────────────────────────────────────────

    /// <summary>
    /// Recursively substitutes occurrences of <paramref name="genericName"/> (and its
    /// alternate-depth form) inside <paramref name="typeSpec"/> with
    /// <paramref name="conformerTypeSpec"/>. Resolves
    /// <see cref="AssociatedTypeReferenceSpec"/> using <paramref name="conformer"/>'s
    /// <see cref="ConcreteSpecializationEngine.ConcreteConformer.AssociatedTypes"/> map.
    /// Sets <paramref name="ok"/> = false if an associated-type reference cannot be resolved.
    /// </summary>
    private static TypeSpec SubstituteTypeSpec(
        TypeSpec typeSpec,
        string genericName,
        string altGenericName,
        NamedTypeSpec conformerTypeSpec,
        ConcreteSpecializationEngine.ConcreteConformer conformer,
        ref bool ok)
    {
        switch (typeSpec)
        {
            case AssociatedTypeReferenceSpec assocRef:
                if (assocRef.BaseType == genericName || assocRef.BaseType == altGenericName)
                {
                    if (conformer.AssociatedTypes is { } at
                        && at.TryGetValue(assocRef.AssociatedTypeName, out var concreteName))
                    {
                        if (TryBuildNamedTypeSpecFromQualifiedName(concreteName, out var concrete))
                            return concrete;
                    }
                    // Unresolved associated type → caller falls back.
                    ok = false;
                }
                return typeSpec;

            case NamedTypeSpec named:
                if (named.Name == genericName || named.Name == altGenericName)
                {
                    return CloneNamedTypeSpec(conformerTypeSpec);
                }
                // A member referenced through a member typealias on the parent generic prints as
                // the self-qualified form `Parent<...>.Assoc` (or `Parent<...>.Assoc?`): the
                // associated-type leaf — and any Optional wrapping it — live in InnerType, not in
                // the outer generic arguments. When the parent's generic argument is the conformer
                // being specialized AND the InnerType leaf names an associated type the conformer
                // resolves, replace the WHOLE node with the concrete witness, lifting any Optional
                // to the OUTER spec so the Optional-return gate and the Swift/C# renderers observe
                // the true type. Keyed on the conformer's associated-type witness, never on a type
                // or module name. Without this the InnerType is silently dropped below and the node
                // collapses to the bare parent generic — the shape that emitted an uncompilable
                // `let _result: (Parent<Conformer>) = __self.member` wrapper.
                if (named.InnerType is { } innerLeaf
                    && NodeReferencesGeneric(named, genericName, altGenericName)
                    && TryResolveAssociatedInnerType(innerLeaf, conformer, out var resolvedFromInner))
                {
                    return resolvedFromInner;
                }
                if (named.GenericParameters.Count == 0 && named.InnerType is null)
                {
                    return typeSpec;
                }
                var newNamed = new NamedTypeSpec(named.Name);
                CopyTypeSpecProps(named, newNamed);
                foreach (var gp in named.GenericParameters)
                {
                    newNamed.GenericParameters.Add(
                        SubstituteTypeSpec(gp, genericName, altGenericName,
                            conformerTypeSpec, conformer, ref ok));
                }
                // Re-attach a genuine nested nominal type (e.g. `ClockStrikes<U>.Values`,
                // reached here because the associated-type-witness branch above only matches a
                // BARE associated-type leaf and declined this one). CopyTypeSpecProps does not
                // copy InnerType — it copies flags, not structure — so without this the nested
                // component is silently dropped and `Parent<Conformer>.Values` collapses to a
                // bare `Parent<Conformer>`. The inner segment's own NAME is a nested-member
                // identifier resolved in the parent's scope, NOT a free generic parameter, so it
                // is preserved verbatim (only its generic arguments substitute) — otherwise a leaf
                // that merely shares the pairing generic's name (`Wrapper.Action`) would be wrongly
                // rewritten to the conformer.
                if (named.InnerType is { } inner)
                {
                    newNamed.InnerType = SubstituteNestedMemberSegment(
                        inner, genericName, altGenericName, conformerTypeSpec, conformer, ref ok);
                }
                return newNamed;

            case TupleTypeSpec tuple:
                var newElements = new List<TypeSpec>(tuple.Elements.Count);
                foreach (var e in tuple.Elements)
                {
                    newElements.Add(SubstituteTypeSpec(
                        e, genericName, altGenericName, conformerTypeSpec, conformer, ref ok));
                }
                var newTuple = new TupleTypeSpec(newElements);
                CopyTypeSpecProps(tuple, newTuple);
                return newTuple;

            case ClosureTypeSpec closure:
                var newArgs = SubstituteTypeSpec(
                    closure.Arguments, genericName, altGenericName,
                    conformerTypeSpec, conformer, ref ok);
                var newReturn = SubstituteTypeSpec(
                    closure.ReturnType, genericName, altGenericName,
                    conformerTypeSpec, conformer, ref ok);
                var newClosure = new ClosureTypeSpec(newArgs, newReturn)
                {
                    Throws = closure.Throws,
                    IsAsync = closure.IsAsync,
                    IsConventionC = closure.IsConventionC,
                };
                CopyTypeSpecProps(closure, newClosure);
                return newClosure;

            default:
                return typeSpec;
        }
    }

    /// <summary>
    /// Substitutes pairing generics inside a nested-member segment of a dot-qualified type
    /// reference (the <c>.Inner</c> of <c>Parent&lt;Args&gt;.Inner</c>). The segment's own NAME is a
    /// nested-member identifier resolved in the parent's scope — NOT a free generic parameter — so it
    /// is preserved verbatim; only its generic arguments and any further-nested InnerType are
    /// substituted. The self-qualified associated-type-witness case (where the whole
    /// <c>Parent&lt;Conformer&gt;.Assoc</c> node collapses to the conformer's witness) is handled
    /// earlier via <see cref="TryResolveAssociatedInnerType"/> and never reaches here. Mirrors the
    /// C#-render-side <c>ResolveInnerPublicCSharpTypeSegment</c>, which likewise never re-resolves the
    /// inner name.
    /// </summary>
    private static NamedTypeSpec SubstituteNestedMemberSegment(
        NamedTypeSpec inner,
        string genericName,
        string altGenericName,
        NamedTypeSpec conformerTypeSpec,
        ConcreteSpecializationEngine.ConcreteConformer conformer,
        ref bool ok)
    {
        var result = new NamedTypeSpec(inner.Name);
        CopyTypeSpecProps(inner, result);
        foreach (var gp in inner.GenericParameters)
        {
            result.GenericParameters.Add(
                SubstituteTypeSpec(gp, genericName, altGenericName, conformerTypeSpec, conformer, ref ok));
        }
        if (inner.InnerType is { } deeper)
        {
            result.InnerType = SubstituteNestedMemberSegment(
                deeper, genericName, altGenericName, conformerTypeSpec, conformer, ref ok);
        }
        return result;
    }

    private static NamedTypeSpec CloneNamedTypeSpec(NamedTypeSpec source)
    {
        var clone = new NamedTypeSpec(source.Name);
        CopyTypeSpecProps(source, clone);
        foreach (var gp in source.GenericParameters)
        {
            clone.GenericParameters.Add(CloneTypeSpecShallow(gp));
        }
        return clone;
    }

    private static TypeSpec CloneTypeSpecShallow(TypeSpec t)
    {
        if (t is NamedTypeSpec n) return CloneNamedTypeSpec(n);
        return t;
    }

    private static void CopyTypeSpecProps(TypeSpec source, TypeSpec dest)
    {
        dest.IsInOut = source.IsInOut;
        dest.IsAny = source.IsAny;
        dest.TypeLabel = source.TypeLabel;
        dest.IsVariadic = source.IsVariadic;
        foreach (var attr in source.Attributes)
            dest.Attributes.Add(attr);
    }

    /// <summary>
    /// True when <paramref name="typeSpec"/>'s outer node (its own name or generic arguments)
    /// references <paramref name="genericName"/> or its alternate-depth form — i.e. the node is a
    /// parent generic currently being specialized over the conformer in hand. Guards the
    /// associated-type InnerType resolution so a node is only resolved with the conformer that owns
    /// the generic argument it mentions.
    /// </summary>
    private static bool NodeReferencesGeneric(TypeSpec typeSpec, string genericName, string? altGenericName)
    {
        if (typeSpec is not NamedTypeSpec named)
            return false;
        if (named.Name == genericName || named.Name == altGenericName)
            return true;
        var names = new HashSet<string> { genericName };
        if (!string.IsNullOrEmpty(altGenericName))
            names.Add(altGenericName!);
        // Only the node's OWN name and direct generic arguments qualify it as a parent generic
        // being specialized over the conformer (`Parent<Conformer>.Assoc`). The InnerType — the
        // associated-type leaf — is deliberately NOT walked: a leaf that happens to share the
        // pairing generic's name must not by itself trigger witness resolution, or an unrelated
        // dotted member `Other<...>.Leaf` could be rewritten to the conformer's witness.
        return named.GenericParameters.Any(gp => TypeSpecHelpers.ContainsAnyTypeName(gp, names));
    }

    /// <summary>
    /// Resolves the InnerType of a self-qualified associated-type member reference
    /// (<c>Parent&lt;...&gt;.Assoc</c> → InnerType <c>Assoc</c>, or <c>Parent&lt;...&gt;.Assoc?</c>
    /// → InnerType <c>Optional&lt;Assoc&gt;</c>) to the conformer's concrete witness. Any Optional
    /// wrapping the associated-type leaf is lifted onto the OUTER resolved spec so downstream gates
    /// and renderers see e.g. <c>Optional&lt;Never&gt;</c> rather than a stripped parent generic.
    /// Returns false — leaving substitution to fall through — unless the leaf is a BARE associated
    /// type name the conformer's associated-type map resolves; a genuine nested nominal member is
    /// not an associated type and is intentionally not matched. Keyed purely on the witness map,
    /// never on a type or module name.
    /// </summary>
    private static bool TryResolveAssociatedInnerType(
        NamedTypeSpec inner,
        ConcreteSpecializationEngine.ConcreteConformer conformer,
        out TypeSpec resolved)
    {
        resolved = null!;

        bool optionalWrapped = false;
        var leaf = inner;
        if ((inner.Name == "Swift.Optional" || inner.Name == "Optional")
            && inner.GenericParameters.Count == 1
            && inner.GenericParameters[0] is NamedTypeSpec optionalLeaf)
        {
            optionalWrapped = true;
            leaf = optionalLeaf;
        }

        // The leaf must be a bare associated-type name: no generic arguments and no further
        // nesting. Anything else is a nested nominal type, not an associated type.
        if (leaf.GenericParameters.Count != 0 || leaf.InnerType != null)
            return false;

        if (conformer.AssociatedTypes is not { } associatedTypes
            || !associatedTypes.TryGetValue(leaf.NameWithoutModule, out var witnessName)
            || string.IsNullOrWhiteSpace(witnessName))
            return false;

        if (!TryBuildNamedTypeSpecFromQualifiedName(witnessName, out var witnessSpec))
            return false;

        resolved = optionalWrapped
            ? new NamedTypeSpec("Swift.Optional", witnessSpec)
            : witnessSpec;
        return true;
    }

    // ─── Conformer → NamedTypeSpec ──────────────────────────────────────

    /// <summary>
    /// Builds a <see cref="NamedTypeSpec"/> for a conformer. Prefers
    /// <see cref="ConcreteSpecializationEngine.ConcreteConformer.SwiftType"/> when set,
    /// otherwise parses <see cref="ConcreteSpecializationEngine.ConcreteConformer.SwiftQualifiedName"/>
    /// which may include angle-bracket generics (e.g., "Swift.Array&lt;Swift.String&gt;").
    /// </summary>
    private static bool TryBuildConformerTypeSpec(
        ConcreteSpecializationEngine.ConcreteConformer conformer,
        out NamedTypeSpec typeSpec)
    {
        if (conformer.SwiftType != null)
        {
            typeSpec = new NamedTypeSpec(conformer.SwiftType.ModuleQualifiedName);
            return true;
        }
        return TryBuildNamedTypeSpecFromQualifiedName(conformer.SwiftQualifiedName, out typeSpec);
    }

    /// <summary>
    /// Parses a module-qualified Swift type name — possibly with generic parameters in
    /// angle brackets — into a <see cref="NamedTypeSpec"/>. Supports recursively nested and
    /// comma-separated generic arguments (e.g., "Swift.Dictionary&lt;A, Swift.Array&lt;B&gt;&gt;").
    /// </summary>
    private static bool TryBuildNamedTypeSpecFromQualifiedName(string qualifiedName, out NamedTypeSpec spec)
    {
        spec = null!;
        if (string.IsNullOrWhiteSpace(qualifiedName)) return false;

        var angleOpen = qualifiedName.IndexOf('<');
        if (angleOpen < 0)
        {
            spec = new NamedTypeSpec(qualifiedName);
            return true;
        }

        if (!qualifiedName.EndsWith('>')) return false;

        var baseName = qualifiedName.Substring(0, angleOpen);
        var generics = qualifiedName.Substring(angleOpen + 1, qualifiedName.Length - angleOpen - 2);

        var parts = SplitGenericArgs(generics);
        var result = new NamedTypeSpec(baseName);
        foreach (var part in parts)
        {
            if (!TryBuildNamedTypeSpecFromQualifiedName(part.Trim(), out var childSpec))
                return false;
            result.GenericParameters.Add(childSpec);
        }
        spec = result;
        return true;
    }

    private static List<string> SplitGenericArgs(string inner)
    {
        var result = new List<string>();
        int depth = 0;
        int start = 0;
        for (int i = 0; i < inner.Length; i++)
        {
            var c = inner[i];
            if (c == '<') depth++;
            else if (c == '>') depth--;
            else if (c == ',' && depth == 0)
            {
                result.Add(inner.Substring(start, i - start));
                start = i + 1;
            }
        }
        result.Add(inner.Substring(start));
        return result;
    }

    // ─── Trim-emitter dedup seeding ─────────────────────────────────────

    /// <summary>
    /// Computes the projected-overload keys for trim depths the CSM-async primary
    /// already covers via its inline mappable defaults.
    ///
    /// The CSM-async primary preserves trailing defaults: mappable ones render as
    /// inline C# defaults (`nint tag = 13`), non-mappable ones force the caller to
    /// pass an explicit value (`IReadOnlySet&lt;nint&gt; options`). A trim variant that
    /// drops only the mappable suffix would be ambiguous with the primary at the call
    /// site — both signatures resolve for the same kept-prefix args. Walk the
    /// rightmost contiguous run of mappable trailing defaults and add the trim key
    /// for each depth so <see cref="DefaultParameterOverloadEmitter.TryEmitOverloads"/>
    /// skips them via <see cref="MethodEnvironment.EmittedProjectedSignatures"/>.
    ///
    /// Stops at the first non-mappable trailing default — deeper trims drop a
    /// non-mappable param that the primary cannot omit, so they expose a genuinely
    /// new public surface and must still emit. A parameter the pairing specializes stops
    /// the walk too: the primary takes it (<see cref="IsOmittedDefault"/>), whatever its
    /// Swift default would map to.
    /// </summary>
    private static HashSet<string> BuildMappableSuffixShadowKeys(
        MethodDecl synthesized,
        MethodDecl originalMethod,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase,
        IReadOnlySet<string>? siblingMemberNames,
        string? nameOverride)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var args = synthesized.CSSignature.Skip(1).ToList();
        // The synthesized signature is the generic one with the pairing substituted, index for
        // index; whether the pairing specializes a parameter is read off the generic one.
        var declaredArgs = originalMethod.CSSignature.Skip(1).ToList();
        var visibleGenericNames = BaseHandler.CollectVisibleGenericParamNames(synthesized);

        int suffixLen = 0;
        for (int i = args.Count - 1; i >= 0; i--)
        {
            if (DefaultParameterOverloadEmitter.IsDebugParameter(args[i]))
                continue;
            if (!IsOmittedDefault(declaredArgs[i], pairing, originalMethod))
                break;
            if (args[i].SwiftDefaultExpression == null)
                break;
            var mapped = SwiftDefaultValueMapper.TryMapToCSharpDefault(
                args[i].SwiftDefaultExpression!, args[i].SwiftTypeSpec, typeDatabase,
                visibleGenericNames);
            if (mapped == null)
                break;

            suffixLen++;
            var trimDecl = DefaultParameterOverloadEmitter.BuildOverloadDecl(synthesized, suffixLen);
            keys.Add(DefaultParameterOverloadEmitter.GetProjectedOverloadKey(trimDecl, typeDatabase, siblingMemberNames, nameOverride));
        }
        return keys;
    }

    /// <summary>
    /// How one pairing's async specialization is named: <see cref="NameInput"/> is the Pascal-case
    /// base name it emits under (null for its own Swift name), <see cref="HiddenConformerSuffix"/>
    /// whether that name carries the conformer no parameter shows (<see cref="HiddenConformerNameSuffix"/>),
    /// and <see cref="RefusedFor"/> the sibling whose identical C# signature no label or parameter
    /// type separates it from (null when it is named).
    /// </summary>
    internal readonly record struct AsyncSpecializationNaming(string? NameInput, bool HiddenConformerSuffix, MethodDecl? RefusedFor);

    /// <summary>
    /// Names one pairing's async specialization. The member takes the name its sibling family gives
    /// it (<see cref="ResolveCsmAsyncMethodNameInput"/>); a conformer that no kept parameter shows is
    /// then appended to it, as on the sync lane. One function for the plan's signature key and the
    /// emitted name, so the two cannot disagree.
    /// </summary>
    private static AsyncSpecializationNaming ResolveAsyncNaming(
        MethodDecl originalMethod,
        TypeDecl parentTypeDecl,
        IReadOnlyList<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)> pairing,
        ITypeDatabase typeDatabase,
        string moduleName,
        bool formerNames = false)
    {
        var family = ResolveCsmAsyncMethodNameInput(originalMethod, parentTypeDecl, pairing.ToArray(), typeDatabase, moduleName, out _, formerNames);
        if (family.NameInput is null)
            return new AsyncSpecializationNaming(null, false, family.Contested);
        var renamed = !string.Equals(family.NameInput, originalMethod.Name, StringComparison.Ordinal);
        var suffix = HiddenConformerNameSuffix(originalMethod, pairing, typeDatabase, primaryKeepsDefaults: true);
        if (suffix.Length > 0)
            return new AsyncSpecializationNaming(NameProvider.ToPascalCase(family.NameInput) + suffix, true, null);
        return new AsyncSpecializationNaming(renamed ? NameProvider.ToPascalCase(family.NameInput) : null, false, null);
    }

    /// <summary>
    /// The Swift-level base name an async specialization emits under, through the overload-name
    /// ladder (<see cref="OverloadNameDisambiguator.Resolve"/>), as the sync lane names its sibling
    /// families (<see cref="ResolveCsmMethodNameInput"/>). An async member declares
    /// <c>{Name}Async(…, CancellationToken)</c>, so two async members of one type close to one C#
    /// signature under a pairing when their names agree once the suffix is added — <c>load(by:)</c>
    /// and <c>load(from:)</c>, or <c>fetch(_:)</c> and <c>fetchAsync(_:)</c> — over the same
    /// substituted parameter types. A non-generic async member of the type that already declares
    /// that signature keeps it, since it emits under its own name whatever the specializations do;
    /// otherwise the first-declared specialized member keeps the Swift name, and every later one
    /// takes the name its labels, then its parameter types, give it, never a numeric suffix.
    /// <para>
    /// The family is every member the emission walk would really emit into that signature: the
    /// same kind (instance or static), and for a generic sibling, specialized from the same
    /// conformer list, admitted for the same conformers by discovery and the async pairing checks,
    /// and planned. Null <c>NameInput</c> means no name separates the member; <c>Contested</c> then
    /// names a sibling it collides with.
    /// </para>
    /// </summary>
    private static (string? NameInput, MethodDecl? Contested) ResolveCsmAsyncMethodNameInput(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase,
        string moduleName,
        out IReadOnlyDictionary<MethodDecl, OverloadNameAssignment> familyAssignments,
        bool formerNames = false)
    {
        familyAssignments = new Dictionary<MethodDecl, OverloadNameAssignment>();
        var ownTypes = AsyncSpecializedParameterTypes(method, parentTypeDecl, pairing, typeDatabase, moduleName);
        if (ownTypes is null)
            return (method.Name, null);

        // Every member of the family is declared in the parent's own body, a specialization as its
        // non-generic siblings are, so each is named by the shared method name over the parent's
        // properties and nested types (`loadFrom(_:)` beside a `loadFrom` property declares
        // `LoadFromMethodAsync`). formerNames resolves the family as it was named before the members
        // took the shared method name and before siblings under another constraint joined it, so a
        // renamed member's forwarder keeps the exact name it emitted under then.
        var siblingMemberNames = formerNames ? null : NameProvider.BuildSiblingMemberNames(parentTypeDecl, typeDatabase);
        string ProjectedKey(MethodDecl member, string nameInput, string types)
            => AsyncProjectedKey(member, nameInput, types, siblingMemberNames);

        var familyKey = (formerNames ? "former#" : "") + ProjectedKey(method, method.Name, ownTypes) + "#"
            + string.Join("|", pairing.Select(p => p.Param.GenericParam.TypeName + ":" + p.Param.ConstraintProtocol + "=" + p.Conformer.SwiftQualifiedName));
        var memo = s_csmAsyncFamilyAssignments.GetValue(parentTypeDecl, _ => new Dictionary<string, Dictionary<MethodDecl, OverloadNameAssignment>>(StringComparer.Ordinal));
        Dictionary<MethodDecl, OverloadNameAssignment>? assignments;
        lock (memo)
        {
            if (!memo.TryGetValue(familyKey, out assignments))
            {
                // Every async member, static or instance, that holds a signature under this pairing, in
                // declaration order, each with the parameter types its key is built from.
                var discovery = ConcreteSpecializationEngine.PublishedDiscovery(parentTypeDecl);
                var scopeTypes = new Dictionary<MethodDecl, string>(ReferenceEqualityComparer.Instance);
                var nonGeneric = new HashSet<MethodDecl>(ReferenceEqualityComparer.Instance);
                foreach (var other in parentTypeDecl.Methods)
                {
                    if (other.IsConstructor || other.IsAccessor || other.IsSubscriptAccessor) continue;
                    // Static and instance members count alike: both are declared on the type, and
                    // C# does not overload on either.
                    if (!other.IsAsync) continue;
                    if (other.IsModuleInternal || other.IsSpiProtected) continue;
                    if (ReferenceEquals(other, method))
                    {
                        scopeTypes[other] = ownTypes;
                        continue;
                    }
                    if (!other.IsGeneric)
                    {
                        scopeTypes[other] = string.Join("|", other.CSSignature.Skip(1)
                            .Where(a => !a.SwiftTypeSpec.IsEmptyTuple)
                            .Select(a => a.SwiftTypeSpec.ToString()));
                        nonGeneric.Add(other);
                        continue;
                    }
                    if (formerNames && !IsSpecializedUnderSameConstraint(other, pairing)) continue;
                    var otherPairing = RebindPairingToSibling(other, pairing, discovery);
                    if (otherPairing is null || !ConformerPairingSatisfiesCoupling(otherPairing)) continue;
                    if (AsyncSpecializedParameterTypes(other, parentTypeDecl, otherPairing, typeDatabase, moduleName) is { } otherTypes)
                        scopeTypes[other] = otherTypes;
                }

                // Each member's natural key; a member whose key another already holds joins its
                // family, every other key is reserved so no rename can land on it. A non-generic
                // member's key is under its own overload name.
                string MemberKey(MethodDecl member, string nameInput)
                    => ProjectedKey(member, nameInput, scopeTypes[member]);
                var scope = scopeTypes.Select(e => (e.Key, MemberKey(e.Key,
                    nonGeneric.Contains(e.Key)
                        ? OverloadNameDisambiguator.ForMethod(e.Key, typeDatabase).NameInput ?? e.Key.Name
                        : e.Key.Name))).ToList();
                assignments = OverloadNameDisambiguator.Resolve(
                    scope,
                    MemberKey,
                    m => AsyncMemberName(m, null, siblingMemberNames),
                    // A non-generic member emits under its own name, so it keeps the signature;
                    // otherwise the first-declared member does, as on the sync lane.
                    bareNameOwner: contested => contested.FirstOrDefault(nonGeneric.Contains) ?? contested[0]);
                memo[familyKey] = assignments;
            }
        }
        familyAssignments = assignments;
        var assignment = assignments.TryGetValue(method, out var a) ? a : OverloadNameAssignment.Natural;
        if (!assignment.IsRefused)
            return (assignment.NameInput ?? method.Name, null);
        var contested = assignments.Keys.FirstOrDefault(m => !ReferenceEquals(m, method) && !assignments[m].IsRefused);
        return (null, contested ?? method);
    }

    /// <summary>
    /// The substituted parameter types an async specialization's key is built from
    /// (<see cref="BuildAsyncSignatureKey"/>), or null when the member does not plan for the pairing.
    /// </summary>
    private static string? AsyncSpecializedParameterTypes(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase,
        string moduleName)
    {
        if (!PassesAsyncMethodLevelGuards(method, parentTypeDecl, typeDatabase)
            || !IsEmittableAsyncPairing(method, parentTypeDecl, pairing, typeDatabase, moduleName, out var conformerTypeSpecs)
            || !TryBuildEmissionPlanCore(method, parentTypeDecl, pairing, conformerTypeSpecs, typeDatabase, moduleName,
                out var synthesized, out _, out _, out var substitutedSignature)
            || LiftedSpecializationRival(synthesized, typeDatabase) != null)
            return null;
        return BuildAsyncParameterTypesKey(method, pairing, substitutedSignature);
    }

    // Keyed by reference identity of the parent (TypeDecl is a record), so it lives exactly as
    // long as the declaration model it describes.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TypeDecl, Dictionary<string, Dictionary<MethodDecl, OverloadNameAssignment>>> s_csmAsyncFamilyAssignments = new();

    /// <summary>
    /// The naming key of an async member under <paramref name="nameInput"/>: the name it declares
    /// and its parameter types. The name input is shaped exactly as emission shapes it, raw, so a
    /// leading <c>async</c> is stripped (or kept) by the same rule.
    /// </summary>
    internal static string AsyncProjectedKey(MethodDecl member, string nameInput, string types, IReadOnlySet<string>? siblingMemberNames)
        => AsyncMemberName(member, nameInput, siblingMemberNames) + "(" + types + ")";

    /// <summary>
    /// The C# name an async specialization declares, so the signature key holds the member the
    /// consumer sees: the shared method name, as the specialization's method environment shapes it.
    /// A leading <c>async</c> is dropped and the <c>Async</c> suffix added once, so an async
    /// <c>fetch</c>, <c>fetchAsync</c> and <c>asyncFetch</c> all declare <c>FetchAsync</c>; with the
    /// parent's <paramref name="siblingMemberNames"/> it steps around a property or nested type
    /// (<c>load</c> beside a <c>load</c> property declares <c>LoadMethodAsync</c>), as the open-generic
    /// member does. Null sibling names give the name the specialization emitted under before.
    /// </summary>
    internal static string AsyncMemberName(MethodDecl originalMethod, string? nameInput, IReadOnlySet<string>? siblingMemberNames)
        => NameProvider.GetPublicMethodName(
            PublicMethodNameContext.ForMethod(originalMethod, siblingMemberNames) with
            {
                MethodName = nameInput ?? originalMethod.Name,
            });

    /// <summary>
    /// The holder of a taken async signature key, as a duplicate-signature row names it: the
    /// specialized method that emitted it, or the one whose eligibility check reserved it.
    /// </summary>
    private static string DescribeAsyncSignatureHolder(
        ModuleEmissionContext emissionContext, string sigKey, MethodDecl claimant)
    {
        if (!emissionContext.TryGetCsmAsyncSignatureHolder(sigKey, out var owner, out var emitted))
            return "another concrete specialization";
        var which = ReferenceEquals(owner, claimant) ? "another specialization" : "a specialization";
        var description = $"{which} of {SwiftOverloadCallPinning.Describe(owner)}";
        return emitted ? description : $"{description} (reserved by its eligibility check)";
    }

    // ─── Signature key ──────────────────────────────────────────────────

    /// <summary>
    /// The dedup key of one pairing's specialization: the type it is declared in (by its Swift
    /// identity), then its C# name and the substituted types of its parameters. Whether it is
    /// static is left out, because C# does not overload on it. The claims are module-wide, so a key without its declaring type would let one
    /// type's specialization keep another type's same-named specialization out. A defaulted
    /// parameter is left out only where no pairing changes it: one the pairing specializes
    /// (<see cref="IsOmittedDefault"/>) or whose type mentions a specialized parameter
    /// (<c>styles: [T] = []</c>) closes to a different type per conformer, so two pairings that
    /// differ only there key apart rather than colliding.
    /// </summary>
    internal static string BuildAsyncSignatureKey(
        TypeDecl parentTypeDecl,
        string methodName,
        MethodDecl originalMethod,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        List<ArgumentDecl> substitutedSignature)
    {
        var declaringType = parentTypeDecl.SwiftTypeName?.ModuleQualifiedName ?? parentTypeDecl.Name;
        var parts = new List<string> { declaringType, methodName };
        var types = BuildAsyncParameterTypesKey(originalMethod, pairing, substitutedSignature);
        if (types.Length > 0)
            parts.Add(types);
        return string.Join("|", parts);
    }

    /// <summary>The substituted parameter types of <see cref="BuildAsyncSignatureKey"/>.</summary>
    private static string BuildAsyncParameterTypesKey(
        MethodDecl originalMethod,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        List<ArgumentDecl> substitutedSignature)
    {
        // The substituted signature is the generic one with the pairing applied, index for index.
        var parts = new List<string>();
        for (int i = 1; i < substitutedSignature.Count; i++)
        {
            var arg = substitutedSignature[i];
            if (arg.SwiftTypeSpec.IsEmptyTuple) continue;
            var substituted = arg.SwiftTypeSpec.ToString();
            if (IsOmittedDefault(originalMethod.CSSignature[i], pairing, originalMethod)
                && string.Equals(substituted, originalMethod.CSSignature[i].SwiftTypeSpec.ToString(), StringComparison.Ordinal))
                continue;
            parts.Add(substituted);
        }
        return string.Join("|", parts);
    }

    // ─── Shared guards ──────────────────────────────────────────────────

    /// <summary>
    /// The declared-async sibling that would take the awaited call of a specialization lifted to async
    /// by its isolation (<see cref="SwiftOverloadCallPinning.LiftedCallWinner"/>), or null. Asked of the
    /// synthesized specialization, whose parameters are the conformer's types: a sibling that could
    /// accept some argument of the open generic type may accept none of a given conformer's.
    /// </summary>
    private static string? LiftedSpecializationRival(MethodDecl synthesized, ITypeDatabase typeDatabase)
        => SwiftOverloadCallPinning.LiftedCallWinner(synthesized, typeDatabase);

    /// <summary>
    /// Method-level CSM-async guards that don't depend on a specific conformer pairing.
    /// Both <see cref="TryEmitConcreteOverloadAsync"/> and <see cref="IsCsmAsyncEligible"/>
    /// share this so the predicate can't be looser than the emitter.
    /// </summary>
    private static bool PassesAsyncMethodLevelGuards(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        ITypeDatabase typeDatabase,
        ILogger? logger = null)
    {
        if (!method.IsAsync) return false;
        // Generic parents are no longer blanket-rejected here. Closed-conformer
        // async CSM (this file's path) still rejects them — that case requires method-own
        // generics which would leak `Item.X` placeholders into the wrapper signature.
        // Parent-only async CSM (no method-own generics) is routed separately through
        // `IsCsmAsyncEligibleForGenericParent` and emitted via
        // `TryEmitParentOnlyAsyncOverload` inside `EmitConcreteSpecializationsForGenericParent`.
        // The check below stays scoped to the closed-conformer async path: a generic parent
        // here means we'd produce open-generic spellings and is unsupported on this branch.
        if (parentTypeDecl.IsGeneric)
        {
            logger?.LogDebug(
                "CSM-async (closed-conformer): Skipping {Method} — generic parent routes through parent-only async path.",
                method.Name);
            return false;
        }
        if (method.HasTypedThrows)
        {
            logger?.LogDebug("CSM-async: Skipping {Method} — typed throws not yet supported.", method.Name);
            return false;
        }
        if (method.IsMainActorIsolated || method.IsActorIsolated)
        {
            logger?.LogDebug("CSM-async: Skipping {Method} — actor-isolated.", method.Name);
            return false;
        }
        if (method.IsAccessor || method.IsMutating || method.IsConstructor)
        {
            logger?.LogDebug(
                "CSM-async: Skipping {Method} — accessor/mutating/constructor not in Phase A scope.",
                method.Name);
            return false;
        }
        // An async member taking an inout parameter is refused and reported as a declaration
        // (MemberValidationPipeline); no specialization of it is emitted either. Whether a member
        // lifted to async by its isolation loses its awaited call to a declared-async sibling is
        // asked of each specialization (LiftedSpecializationRival), once its types are concrete.
        if (method.CSSignature.Skip(1).Any(a => a.IsInOut))
            return false;
        if (!WrapperValidation.IsXCFrameworkMode(typeDatabase)) return false;
        return true;
    }

    /// <summary>
    /// Per-pairing CSM-async guards that must hold for every conformer in the pairing:
    /// associated-type constraint satisfaction (parity with the sync path's bilateral
    /// filter — class-subtype <c>where S.Element : Animal</c> and same-type
    /// <c>where S.Element == Album</c> bounds reject mismatched conformers like
    /// <c>[UInt8]</c> or <c>[SongItem]</c> here, before any wrapper symbol is reserved),
    /// Phase A hint-scope gate, opaque-parameter guard, nested-conformer guard,
    /// NativeTypeName/ObjC-bridged/rooted rejection, and TypeSpec buildability.
    /// Returns the built <paramref name="conformerTypeSpecs"/> on success so callers
    /// don't redo the work.
    /// </summary>
    private static bool IsEmittableAsyncPairing(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        IReadOnlyList<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)> pairing,
        ITypeDatabase typeDatabase,
        string? moduleName,
        out NamedTypeSpec[] conformerTypeSpecs,
        ILogger? logger = null,
        string? methodNameForLog = null)
    {
        conformerTypeSpecs = new NamedTypeSpec[pairing.Count];

        // Bilateral associated-type filter — parity with the sync path
        // (CanEmitConcreteOverloadForPairing → DoesPairingSatisfyAssociatedTypeConstraints).
        // Without this, parent-declared same-type floors and method class-subtype bounds
        // (e.g. `where S.Element : Animal`) would slip through into the cartesian product
        // and the engine would emit an `_async` cdecl trampoline + corresponding
        // `[LibraryImport]` for every Sequence conformer (UInt8, SongItem, AlbumItem, …),
        // referencing wrapper symbols that the Swift side never compiles. First call →
        // EntryPointNotFoundException at runtime.
        if (!DoesPairingSatisfyAssociatedTypeConstraints(method, parentTypeDecl, pairing, typeDatabase))
        {
            logger?.LogDebug(
                "CSM-async: Skipping {Method} — associated-type constraint not satisfied by conformer pairing.",
                methodNameForLog);
            return false;
        }

        for (int i = 0; i < pairing.Count; i++)
        {
            var param = pairing[i].Param;
            var conformer = pairing[i].Conformer;

            if (!ConcreteSpecializationEngine.HasKnownHintConformers(
                    param.ConstraintProtocol.ToString(), moduleName))
            {
                logger?.LogDebug(
                    "CSM-async: Skipping {Method} — constraint {Protocol} not in specialization-hints.json (Phase A scope, module={Module}).",
                    methodNameForLog, param.ConstraintProtocol, moduleName);
                return false;
            }

            if (!ConcreteSpecializationEngine.IsConformerAllowedForModule(conformer, moduleName))
            {
                logger?.LogDebug(
                    "CSM-async: Skipping {Method} for {Conformer} — conformer is module-scoped and {Module} is not in its allow-list.",
                    methodNameForLog, conformer.SwiftQualifiedName, moduleName);
                return false;
            }

            if (param.GenericParam.TypeName.StartsWith("τ_opaque_", StringComparison.Ordinal)
                && param.GenericParam.AssosiatedTypeConformances.Count == 0
                && conformer.AssociatedTypes is { Count: > 0 })
            {
                logger?.LogDebug(
                    "CSM-async: Skipping {Method} — opaque `some Protocol<X>` parameter with dropped primary associated type.",
                    methodNameForLog);
                return false;
            }

            if (DescribeAsyncStructuralConformerRefusal(conformer, typeDatabase) is { } structural)
            {
                logger?.LogDebug(
                    "CSM-async: Skipping {Method} for {Conformer} — {Reason}.",
                    methodNameForLog, conformer.SwiftQualifiedName, structural.Details);
                return false;
            }

            if (!TryBuildConformerTypeSpec(conformer, out var spec))
            {
                logger?.LogDebug(
                    "CSM-async: Skipping {Method} for {Conformer} — cannot build TypeSpec for conformer.",
                    methodNameForLog, conformer.SwiftQualifiedName);
                return false;
            }
            conformerTypeSpecs[i] = spec;
        }

        return true;
    }

    /// <summary>
    /// The report reason and wording for a conformer the async path cannot specialize by its type
    /// alone; null when it can.
    /// </summary>
    private static (SkipReason Reason, string Details)? DescribeAsyncStructuralConformerRefusal(
        ConcreteSpecializationEngine.ConcreteConformer conformer,
        ITypeDatabase typeDatabase)
    {
        // Withdrawal-consistency guard — parity with the sync structural gate
        // (ClassifyConformerStructurally.WithdrawnType). A hint-registered conformer whose
        // concrete type was withdrawn/skipped (indeterminate layout, ingestion quarantine,
        // unresolved nested type) is never declared; naming it in an async CSM overload emits a
        // dangling reference (CS0234). The two admission mechanisms must agree, so this async
        // path consults the SAME umbrella-remap-aware oracle rather than re-deriving skip state.
        if (ConformerReferencesWithdrawnType(conformer))
            return DescribeStructuralConformerRefusal(conformer, StructuralEmitReject.WithdrawnType);

        // Nested-conformer guard. Unlike the synchronous CSM path — which resolves
        // nested-type conformers and emits them by their post-rename C# name — the async
        // path hard-rejects them. Async CSM specializes only hint-registered conformers,
        // and no nested-type hint conformer exists; the shapes that drive nested conformers
        // (HPKE Sender/Recipient inits) are all synchronous. Keeping the reject avoids
        // duplicating the sync re-resolution on a surface that has nothing to name.
        if (conformer.SwiftType != null &&
            conformer.SwiftType.ModuleQualifiedName.Split('.').Length > 2)
            return DescribeStructuralConformerRefusal(conformer, StructuralEmitReject.NestedType);

        if (conformer.SwiftType != null &&
            typeDatabase.TryGetTypeRecord(conformer.SwiftType, out var conformerRecord) &&
            (conformerRecord.NativeTypeName != null
                || MarshallingHelpers.IsObjCBridged(conformerRecord)
                || MarshallingHelpers.IsObjCRooted(conformerRecord)))
            return DescribeStructuralConformerRefusal(conformer, StructuralEmitReject.ObjCBridged);

        return null;
    }

    // ─── Phase D eligibility (used by MemberValidationPipeline) ─────────

    /// <summary>
    /// Returns true if the method will be routed through the CSM-async emission path,
    /// meaning the pipeline's unspecialized generic emission should be suppressed.
    /// Runs a full dry-run of <see cref="TryBuildEmissionPlan"/> for each cartesian
    /// pairing (substitution + signature-placeholder check) and, on first success,
    /// claims the dedup sigKey on <paramref name="emissionContext"/>. Both the
    /// structural checks and the dedup claim are shared with
    /// <see cref="TryEmitConcreteOverloadAsync"/>, so a predicate pass cannot claim
    /// suppressibility for a method that the emitter will then drop.
    /// </summary>
    public static bool IsCsmAsyncEligible(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        ITypeDatabase typeDatabase,
        ConcreteSpecializationEngine engine,
        ModuleEmissionContext emissionContext)
    {
        if (!PassesAsyncMethodLevelGuards(method, parentTypeDecl, typeDatabase)) return false;

        var parentParamNames = parentTypeDecl.IsGeneric
            ? new HashSet<string>(parentTypeDecl.GenericParameters.Select(p => p.TypeName))
            : new HashSet<string>();
        var ownParamCount = method.GenericParameters.Count(p => !parentParamNames.Contains(p.TypeName));
        if (ownParamCount == 0) return false;

        var specializable = engine.FindSpecializableMethods(parentTypeDecl)
            .FirstOrDefault(sm => ReferenceEquals(sm.Method, method));
        if (specializable is null) return false;

        // Require EVERY method-own generic param to be specializable; a partially-specialized
        // signature can't emit because the remaining params would stay generic.
        if (specializable.SpecializableParams.Count != ownParamCount) return false;

        var moduleName = parentTypeDecl.SwiftTypeName.Module;

        // Short-circuit the predicate when the cartesian product would blow up; the
        // emitter path applies the same cap, so declaring ineligible here keeps the
        // predicate consistent with what the emitter will actually do.
        if (ComputePairingCount(specializable.SpecializableParams) > MaxCsmCartesianProductSize)
        {
            return false;
        }

        // For each cartesian pairing: coupling + per-pairing structural guards + full
        // dry-run plan + dedup claim. The first pairing that passes all four makes the
        // method suppressible. TryClaim is idempotent for the same (key, owner), so
        // the emitter will later observe the same successful pairing for this method.
        // A specialization an earlier attempt withdrew still routes the method here (the emitter
        // refuses it with its own skip row, EmitSpecializationOwned), but it reserves no signature:
        // a reservation it will never commit would keep a sibling's specialization out of the slot.
        var methodId = DeclIdFactory.ForMethod(method);
        bool routesWithdrawnSpecialization = false;
        foreach (var pairing in CartesianPairings(specializable.SpecializableParams))
        {
            if (!ConformerPairingSatisfiesCoupling(pairing)) continue;
            if (!IsEmittableAsyncPairing(method, parentTypeDecl, pairing, typeDatabase, moduleName, out var conformerTypeSpecs)) continue;
            if (!TryBuildEmissionPlan(
                    method, parentTypeDecl, pairing, conformerTypeSpecs,
                    typeDatabase, moduleName,
                    out var synthesized, out _, out _, out var sigKey, out var naming))
                continue;
            // A specialization no name separates from a sibling, or whose awaited call a declared-async
            // sibling would take, reserves nothing; the emitter withholds it with a row. The method
            // still routes here so that row names the sibling that takes that specialization's call.
            if (LiftedSpecializationRival(synthesized, typeDatabase) != null)
            {
                routesWithdrawnSpecialization = true;
                continue;
            }
            if (naming.RefusedFor is not null)
                continue;
            if (EmissionAttempt.TryGetFault(DeclIdFactory.ForSpecialization(methodId, SpecializationKey(pairing)), out _))
            {
                routesWithdrawnSpecialization = true;
                continue;
            }
            if (emissionContext.TryReserveCsmAsyncSignature(sigKey, method))
                return true;
        }

        return routesWithdrawnSpecialization;
    }
}
