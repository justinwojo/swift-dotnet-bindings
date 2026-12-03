// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;

namespace BindingsGeneration;

/// <summary>
/// Parent-only async CSM emission — the async sibling of the sync emission inside
/// <see cref="ConcreteProtocolSpecializationEmitter.EmitConcreteSpecializationsForGenericParent"/>.
/// <para>
/// The async CSM path previously hard-rejected generic parents at three sites:
/// <c>PassesAsyncMethodLevelGuards</c> (blanket <c>parentTypeDecl.IsGeneric</c>),
/// <c>EmitConcreteSpecializationsForGenericParent</c> (an <c>if (method.IsAsync) continue;</c>
/// skip inside the per-conformer extension loop), and <c>IsCsmAsyncEligible</c>
/// (an <c>ownParamCount == 0</c> bail keyed to the closed-conformer + method-own-generic
/// shape). This file adds the parent-only-async predicate
/// <see cref="ConcreteProtocolSpecializationEmitter.IsCsmAsyncEligibleForGenericParent"/>
/// and the matching emitter
/// <see cref="ConcreteProtocolSpecializationEmitter.TryEmitParentOnlyAsyncOverload"/>, both
/// scoped tight to the shape that <c>MusicLibraryRequest&lt;T&gt;.response()</c> needs:
/// instance method, zero method-own generic params, zero method parameters, return type
/// substitutes through the parent's associated-type table to a closed ISwiftObject.
/// </para>
/// <para>
/// Hand-rolled to avoid large refactors: the existing async harness
/// machinery (<see cref="AsyncHarnessEmitter"/> + <see cref="WrapperEmitter"/>) is
/// instance-shaped, references <c>_payload</c> / <c>_handle</c> / <c>this</c> throughout
/// the emit pipeline, and the Swift wrapper template branches on <c>MethodType.Static</c>
/// vs instance — plumbing an <c>isExtension</c> flag through all of it would be a large,
/// risky refactor for one new emission shape. Instead the public C# extension body and
/// Swift @_cdecl wrapper are emitted directly here, reusing only the shared substitution +
/// pairing-validation helpers from <c>ConcreteProtocolSpecializationEmitter.Async.cs</c>.
/// </para>
/// </summary>
public static partial class ConcreteProtocolSpecializationEmitter
{
    // ─── Eligibility (consumed by MemberValidationPipeline) ─────

    /// <summary>
    /// Returns true if the method will be routed through the parent-only async CSM
    /// emission path on a generic parent, meaning the pipeline's unspecialized
    /// generic emission should be suppressed.
    /// <para>
    /// Mirrors the skip conditions of <see cref="TryEmitParentOnlyAsyncOverload"/> exactly
    /// so the predicate cannot declare suppressibility for a method the emitter will then
    /// drop (same contract as <c>IsCsmSyncEligibleForGenericParent</c>). The pipeline calls this AFTER the closed-
    /// conformer async eligibility predicate <c>IsCsmAsyncEligible</c> so the two routes
    /// don't trip over each other.
    /// </para>
    /// </summary>
    public static bool IsCsmAsyncEligibleForGenericParent(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        ITypeDatabase typeDatabase,
        ConcreteSpecializationEngine engine)
    {
        if (!method.IsAsync) return false;
        if (method.IsAccessor) return false;
        if (method.IsConstructor) return false;
        if (method.MethodType == MethodType.Static) return false;
        if (method.IsMutating) return false;
        if (method.IsMainActorIsolated || method.IsActorIsolated) return false;
        if (method.HasTypedThrows) return false;
        // A member lifted to async whose awaited call Swift would resolve to a declared-async sibling,
        // and an async member taking an inout parameter, stay on the type-member path, which refuses
        // and reports them.
        if (SwiftOverloadCallPinning.LiftedCallWinner(method, typeDatabase) != null) return false;
        if (method.CSSignature.Skip(1).Any(a => a.IsInOut)) return false;

        // Only generic-parent cases route here. Non-generic parents go through the
        // existing closed-conformer async CSM path (IsCsmAsyncEligible).
        if (!parentTypeDecl.IsGeneric) return false;

        // Nested generic parents can't host an extension class on a closed receiver
        // from outside their enclosing type — same restriction as sync CSM.
        if (parentTypeDecl.ParentDecl is TypeDecl) return false;

        // Value-type parents only. The Swift wrapper does `let __self = self_.pointee`
        // before `Task { await __self.{call}() }` — that capture is sound for structs/enums
        // (value-type copy is Sendable when the constraint chain is) but a class parent
        // would copy the strong reference into the Task, extending lifetime past the
        // synchronous wrapper return and tangling with ARC + Sendable enforcement.
        // Value-type copy is Sendable when the constraint chain is; lift to
        // class parents only when an emit shape that retains/releases through a separate
        // capture box is implemented.
        if (parentTypeDecl is ClassDecl) return false;

        // Receiver-projection guard, mirrored in TryEmitParentOnlyAsyncOverload and shared with
        // the sync route's CanEmitConcreteOverloadForPairing. A @frozen trivially-copyable struct
        // parent projects to a plain C# value struct that carries neither the `Payload` SafeHandle
        // the leased branch names nor a usable ISwiftObject `SwiftHandle` for the unleased one, so
        // the extension's receiver expression has nothing to bind to either way.
        if (ParentProjectsAsValueStruct(parentTypeDecl, typeDatabase)) return false;

        if (!WrapperValidation.IsXCFrameworkMode(typeDatabase)) return false;

        // Method-own generics stay rejected — they would require existential opening
        // and per-generic specialization that the parent-only emitter does not yet
        // implement. Wider shapes still emit on the open-generic surface unchanged.
        var parentParamNames = new HashSet<string>(
            parentTypeDecl.GenericParameters.Select(p => p.TypeName));
        var ownGenericCount = method.GenericParameters
            .Count(p => !parentParamNames.Contains(p.TypeName));
        if (ownGenericCount != 0) return false;

        // CSSignature[0] is the return type. Any further entries are parameters.
        // Parameter signatures are accepted selectively for Swift.String params only:
        // every method parameter must classify as Utf8Slice, otherwise the emitter
        // does not yet have a marshalling path for it and we stay rejected. Other
        // ABI categories continue to fall back to the open-generic surface
        // unchanged (selective-opt-out pattern, same shape as NCB/GCB allowlist).
        for (int i = 1; i < method.CSSignature.Count; i++)
        {
            var arg = method.CSSignature[i];
            if (arg.SwiftTypeSpec.IsEmptyTuple) return false;
            if (MethodClosureBridge.ClassifyParam(arg, typeDatabase)
                != MethodClosureBridge.ParamAbiCategory.Utf8Slice)
                return false;
        }

        var specializable = engine.FindSpecializableMethods(parentTypeDecl)
            .FirstOrDefault(sm => ReferenceEquals(sm.Method, method));
        if (specializable is null) return false;

        // Must have parent-generic specialization; without it the emission would
        // remain on the open-generic surface, not the per-conformer extension.
        if (!specializable.SpecializableParams.Any(p => p.IsParentGeneric)) return false;

        var moduleName = parentTypeDecl.SwiftTypeName.Module;
        var pairingCount = ComputePairingCount(specializable.SpecializableParams);
        if (pairingCount == 0 || pairingCount > MaxCsmCartesianProductSize) return false;

        // Walk the cartesian product the same way the emitter does and return true on
        // the first pairing that fully validates.
        foreach (var pairing in CartesianPairings(specializable.SpecializableParams))
        {
            if (!ConformerPairingSatisfiesCoupling(pairing)) continue;
            // Mirror the per-method where-clause filter the emitter applies before
            // TryEmitParentOnlyAsyncOverload (see ConcreteProtocolSpecializationEmitter.cs
            // line 2663). Without this, the predicate can return true on a pairing the
            // emitter later rejects, and the pipeline's RoutedElsewhere has already
            // suppressed the open-generic surface → silent method drop.
            if (!engine.ParentTupleSatisfiesMethodConstraints(method, parentTypeDecl, pairing))
                continue;
            if (!IsEmittableParentOnlyAsyncPairing(
                    method, parentTypeDecl, pairing, typeDatabase, moduleName,
                    out _, out _, out _))
                continue;
            return true;
        }
        return false;
    }

    // ─── Naming ─────

    /// <summary>
    /// The method-level shape the parent-only async lane emits: an async instance method with no
    /// method-own generic parameter, not mutating, actor-isolated or typed-throwing, whose every
    /// parameter is a Swift <c>String</c>. Mirrors the method-level half of
    /// <see cref="IsCsmAsyncEligibleForGenericParent"/>.
    /// </summary>
    private static bool PassesParentOnlyAsyncMethodGuards(MethodDecl method, ITypeDatabase typeDatabase)
    {
        if (!method.IsAsync) return false;
        if (method.IsAccessor || method.IsConstructor) return false;
        if (method.MethodType == MethodType.Static) return false;
        if (method.IsMutating) return false;
        if (method.IsMainActorIsolated || method.IsActorIsolated) return false;
        if (method.HasTypedThrows) return false;
        if (SwiftOverloadCallPinning.LiftedCallWinner(method, typeDatabase) != null) return false;
        if (method.CSSignature.Skip(1).Any(a => a.IsInOut)) return false;
        // Selective per-param admission walk — mirror of the predicate. See
        // IsCsmAsyncEligibleForGenericParent for the rationale. Only Utf8Slice
        // (Swift.String) params are admitted; every other ABI category routes
        // through the open-generic surface.
        for (int i = 1; i < method.CSSignature.Count; i++)
        {
            var arg = method.CSSignature[i];
            if (arg.SwiftTypeSpec.IsEmptyTuple) return false;
            if (MethodClosureBridge.ClassifyParam(arg, typeDatabase)
                != MethodClosureBridge.ParamAbiCategory.Utf8Slice)
                return false;
        }
        return true;
    }

    /// <summary>
    /// The C# name a parent-only async specialization declares for a Swift base name: the shared
    /// method name (<see cref="NameProvider.GetPublicMethodName(in PublicMethodNameContext)"/>), as
    /// the open-generic member and the method-generic async lane name it. The extension class holds
    /// no properties, so there is nothing of the parent's to step around.
    /// </summary>
    private static string ParentOnlyAsyncMemberName(MethodDecl method, string nameInput)
        => NameProvider.GetPublicMethodName(PublicMethodNameContext.ForMethod(method, siblingPropertyNames: null) with { MethodName = nameInput });

    /// <summary>
    /// The name a parent-only async specialization emitted under before it took the shared method
    /// name: its Swift base name in PascalCase with <c>Async</c> appended.
    /// </summary>
    private static string LegacyParentOnlyAsyncMemberName(string nameInput) => NameProvider.ToPascalCase(nameInput) + "Async";

    /// <summary>
    /// The C# parameter types of a parent-only async specialization: every admitted parameter is a
    /// Swift <c>String</c>, projected as <c>string</c>.
    /// </summary>
    private static string ParentOnlyAsyncParameterTypes(MethodDecl method)
        => string.Join(",", method.CSSignature.Skip(1).Select(_ => "string"));

    /// <summary>
    /// The Swift-level base name a parent-only async specialization emits under, through the
    /// overload-name ladder (<see cref="OverloadNameDisambiguator.Resolve"/>), as the method-generic
    /// async lane names its families (<see cref="ResolveCsmAsyncMethodNameInput"/>). Every member of
    /// one parent pairing lands in the same extension class as <c>{Name}Async(string…, CancellationToken)</c>,
    /// so two async siblings whose names agree over the same arity close to one C# signature
    /// (<c>describe(by:)</c> and <c>describe(from:)</c>). The first-declared member keeps the Swift
    /// name, and every later one takes the name its labels, then its parameter types, give it,
    /// never a numeric suffix. The family is every async sibling this pairing really emits: the
    /// lane's method shape, the parent pairing's own checks and, given the
    /// <paramref name="engine"/>, the member's where-clause. Null <c>NameInput</c> means no name
    /// separates the member; <c>Contested</c> then names a sibling it collides with.
    /// </summary>
    private static (string? NameInput, MethodDecl? Contested) ResolveParentOnlyAsyncNameInput(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase,
        string moduleName,
        ConcreteSpecializationEngine? engine,
        out IReadOnlyDictionary<MethodDecl, OverloadNameAssignment> familyAssignments,
        bool formerNames = false)
    {
        // formerNames resolves the family under the names its members emitted under before they
        // took the shared method name, so a renamed member's forwarder keeps the exact name the
        // ladder gave it then.
        string MemberName(MethodDecl member, string nameInput)
            => formerNames ? LegacyParentOnlyAsyncMemberName(nameInput) : ParentOnlyAsyncMemberName(member, nameInput);
        string ProjectedKey(MethodDecl member, string nameInput)
            => MemberName(member, nameInput) + "(" + ParentOnlyAsyncParameterTypes(member) + ")";

        var familyKey = (formerNames ? "former#" : "") + ProjectedKey(method, method.Name) + "#"
            + string.Join("|", pairing.Select(p => p.Param.GenericParam.TypeName + "=" + p.Conformer.SwiftQualifiedName));
        var memo = s_parentOnlyAsyncFamilyAssignments.GetValue(parentTypeDecl,
            _ => new Dictionary<string, Dictionary<MethodDecl, OverloadNameAssignment>>(StringComparer.Ordinal));
        Dictionary<MethodDecl, OverloadNameAssignment>? assignments;
        lock (memo)
        {
            if (!memo.TryGetValue(familyKey, out assignments))
            {
                var parentParamNames = new HashSet<string>(parentTypeDecl.GenericParameters.Select(p => p.TypeName));
                var scope = new List<(MethodDecl, string)>();
                foreach (var other in parentTypeDecl.Methods)
                {
                    if (other.IsModuleInternal || other.IsSpiProtected) continue;
                    if (!ReferenceEquals(other, method))
                    {
                        if (!PassesParentOnlyAsyncMethodGuards(other, typeDatabase)) continue;
                        if (other.GenericParameters.Any(p => !parentParamNames.Contains(p.TypeName))) continue;
                        if (engine is not null && !engine.ParentTupleSatisfiesMethodConstraints(other, parentTypeDecl, pairing)) continue;
                        if (!IsEmittableParentOnlyAsyncPairing(other, parentTypeDecl, pairing, typeDatabase, moduleName,
                                out _, out _, out _)) continue;
                    }
                    scope.Add((other, ProjectedKey(other, other.Name)));
                }
                assignments = OverloadNameDisambiguator.Resolve(
                    scope,
                    ProjectedKey,
                    m => MemberName(m, m.Name),
                    // The first-declared member keeps the name it had before its siblings were
                    // named apart, as on the sync and method-generic async lanes.
                    bareNameOwner: contested => contested[0]);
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

    // Keyed by reference identity of the parent (TypeDecl is a record), so it lives exactly as
    // long as the declaration model it describes.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TypeDecl, Dictionary<string, Dictionary<MethodDecl, OverloadNameAssignment>>> s_parentOnlyAsyncFamilyAssignments = new();

    // ─── Per-pairing emitter (called from EmitConcreteSpecializationsForGenericParent) ─

    /// <summary>
    /// Emits a single parent-only async CSM overload: per-conformer success and (for
    /// throwing methods) error <c>[UnmanagedCallersOnly]</c> callbacks, the
    /// <c>[LibraryImport]</c> P/Invoke, the public <c>Task&lt;T&gt;</c> extension
    /// wrapper, and the Swift <c>@_cdecl</c> async function that drives them. Returns
    /// true if the overload emitted, false if any per-pairing gate rejected.
    /// <para>
    /// The caller (<see cref="EmitConcreteSpecializationsForGenericParent"/>) has
    /// already opened the per-conformer-tuple <c>*CsmExtensions</c> partial class
    /// and indented into its body — this method writes directly into that scope.
    /// </para>
    /// </summary>
    internal static bool TryEmitParentOnlyAsyncOverload(
        CSharpWriter csWriter,
        SwiftWriter swiftWriter,
        MethodDecl method,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        string moduleName,
        string wrapperLibPath,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext emissionContext,
        CsmSignatureClaims emittedSignatures,
        ILogger logger,
        DeclId? surfaceOwner = null,
        string? extensionClassName = null,
        ConcreteSpecializationEngine? engine = null)
    {
        // Method-level guards — must agree with the predicate above.
        if (!PassesParentOnlyAsyncMethodGuards(method, typeDatabase)) return false;
        // Value-type parents only (see predicate for rationale).
        if (parentTypeDecl is ClassDecl) return false;
        // Receiver-projection guard — mirror of the predicate.
        if (ParentProjectsAsValueStruct(parentTypeDecl, typeDatabase)) return false;

        if (!IsEmittableParentOnlyAsyncPairing(
                method, parentTypeDecl, pairing, typeDatabase, moduleName,
                out var substitutedReturnSpec, out var returnIsBlittable, out var isVoid))
        {
            return false;
        }

        // Build symbol name — mirror the sync CSM convention (SBW_CSM_ prefix +
        // module + parent + conformers + method + 8-char hash) plus an `_async`
        // suffix so the sync and async wrappers for the same method+conformer
        // tuple stay distinct on both the Swift and the C# sides.
        var parentConformerEntries = pairing.Where(p => p.Param.IsParentGeneric).ToList();
        var safeConformerName = string.Join(
            "_",
            parentConformerEntries.Select(p => SanitizeTypeName(p.Conformer.SwiftQualifiedName)));
        var hashInput = method.MangledName
            + string.Concat(pairing.Select(p => "|" + p.Conformer.SwiftQualifiedName))
            + "|async";
        var mangledHash = EmitterUtility.DeterministicHash8(hashInput);
        var cdeclSymbol =
            $"SBW_CSM_{moduleName}_{parentTypeDecl.Name}_{safeConformerName}_{method.Name}_{mangledHash}_async";

        // C# signature dedup — same shape as the sync emitter, scoped to the
        // extension class via the caller-supplied `emittedSignatures` set. The key
        // includes the projected parameter-type list: two Swift overloads with the
        // same name but different (admitted) parameter lists project to distinct C#
        // signatures, so keying on name alone would silently drop the second. Every
        // admitted parameter is Utf8Slice → `string`, so the list is `string` repeated
        // once per user parameter (arity is the discriminator across `string`-only
        // overloads; the spelled types keep it forward-correct if the admitted-param
        // universe ever widens). A taken signature withholds the overload with a skip row, never
        // silently.
        // The name comes from the overload-name ladder over the async siblings this pairing emits
        // into the same extension class (ResolveParentOnlyAsyncNameInput): `describe(by:)` and
        // `describe(from:)` both close to `DescribeAsync(string)`, so the later one takes the name
        // its label gives it rather than being withheld.
        var naming = ResolveParentOnlyAsyncNameInput(method, parentTypeDecl, pairing, typeDatabase, moduleName, engine, out var familyNames);
        var paramSig = ParentOnlyAsyncParameterTypes(method);
        if (naming.NameInput is null)
        {
            RecordDuplicateSpecializationSignature(
                method, parentTypeDecl, pairing, surfaceOwner,
                $"{ParentOnlyAsyncMemberName(method, method.Name)}({paramSig.Replace(",", ", ")})",
                $"a specialization of {SwiftOverloadCallPinning.Describe(naming.Contested!)}, and no argument label or parameter type names the two apart",
                logger);
            return false;
        }
        var csMethodName = ParentOnlyAsyncMemberName(method, naming.NameInput);
        var sigKey = $"async|{csMethodName}|{paramSig}";
        if (!emittedSignatures.TryClaim(sigKey, DescribeCsmSpecialization(method, pairing), out var signatureHolder))
        {
            RecordDuplicateSpecializationSignature(
                method, parentTypeDecl, pairing, surfaceOwner,
                $"{csMethodName}({paramSig.Replace(",", ", ")})", signatureHolder, logger);
            return false;
        }
        // The name it emitted under before it took the shared method name stays as an obsolete
        // forwarder, unless another declaration owns that name, a sibling the ladder renamed now
        // declares it, or the name ladder of the time refused this member.
        var formerNaming = ResolveParentOnlyAsyncNameInput(method, parentTypeDecl, pairing, typeDatabase, moduleName, engine, out _, formerNames: true);
        string? legacyCsMethodName = formerNaming.NameInput is { } formerInput ? LegacyParentOnlyAsyncMemberName(formerInput) : null;
        if (legacyCsMethodName is null
            || string.Equals(legacyCsMethodName, csMethodName, StringComparison.Ordinal)
            || familyNames.Any(kv => !ReferenceEquals(kv.Key, method) && kv.Value.NameInput is { } siblingInput
                && string.Equals(ParentOnlyAsyncMemberName(kv.Key, siblingInput), legacyCsMethodName, StringComparison.Ordinal))
            || LegacyNameHeldByAnotherMember(method, parentTypeDecl, legacyCsMethodName, siblingMemberNames: null)
            || !emittedSignatures.TryClaim($"async|{legacyCsMethodName}|{paramSig}",
                DescribeCsmSpecialization(method, pairing) + " (former name)", out _))
            legacyCsMethodName = null;

        // Wrapper-symbol registry guard. Same `SBW_CSM_` prefix as the sync path, but the
        // `_async` suffix on the hash seed + symbol means a sync and async wrapper for the
        // same (method, pairing) never collide. Per-kind method bucket is collision-safe.
        if (!emissionContext.TryAddMethodWrapperSymbol(cdeclSymbol, surfaceOwner ?? DeclIdFactory.ForMethod(method)))
        {
            return false;
        }

        // Resolve the closed Swift parent name and C# extension receiver name. These
        // are the only spelling primitives needed for the Swift @_cdecl wrapper and
        // the C# `this {Parent}<{Conformer}> bag` parameter.
        var parentSwiftName = BuildConcreteParentSwiftName(parentTypeDecl, pairing);
        var parentCsName = BuildConcreteParentCsharpName(parentTypeDecl, pairing, typeDatabase);

        // Resolve the substituted return type on both sides. The Swift side uses the
        // module-qualified Swift type name (so `Foundation.MusicLibraryResponse` survives
        // round-trip into a different module's Swift wrapper); the C# side uses the
        // TypeDatabase's projected C# name (`StringResponse`, with its namespace if any).
        // Void methods carry no return type — the substitutedReturnSpec is the empty tuple
        // and both spellings stay null; the emitters branch on isVoid before using them.
        var returnSwiftType = isVoid
            ? null
            : ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(substitutedReturnSpec);
        var returnCsType = isVoid
            ? null
            : ResolvePublicCSharpType(substitutedReturnSpec, typeDatabase);

        bool throws = method.Throws;

        // Merge availability across method + parent + every pairing conformer. Same
        // contract as the sync CSM path.
        var mergedAvailability = WrapperEmitterHelpers.MergeAvailability(
            method.AvailabilityAnnotations, parentTypeDecl);
        foreach (var (_, c) in pairing)
        {
            if (c.AvailabilityAnnotations is { Count: > 0 } conformerAvailability)
            {
                var combined = mergedAvailability is null
                    ? new List<AvailabilityAnnotation>()
                    : new List<AvailabilityAnnotation>(mergedAvailability);
                combined.AddRange(conformerAvailability);
                mergedAvailability = combined;
            }
        }

        // ── Emit Swift @_cdecl wrapper ────────────────────────────────
        EmitParentOnlyAsyncSwiftWrapper(
            swiftWriter, method, parentSwiftName, returnSwiftType,
            cdeclSymbol, moduleName, throws, typeDatabase, emissionContext,
            mergedAvailability, isVoid);

        // ── Emit error helper P/Invokes (throws only) ─────────────────
        // SBW_GetErrorDescription + SBW_ReleaseError are dedup-keyed by C# type
        // (`*CsmExtensions`); they emit once per extension class regardless of
        // how many throwing async overloads land there.
        if (throws)
        {
            // Compute the same parent-conformer-suffix typeKey the sync CSM throws path
            // uses, so that if the extension class ALREADY hosts a throwing sync overload
            // we don't double-emit the helper P/Invokes.
            var parentTupleNames = pairing
                .Where(p => p.Param.IsParentGeneric)
                .Select(p => SanitizeTypeName(p.Conformer.CSharpType));
            var csTypeKey = $"{parentTypeDecl.Name}{string.Concat(parentTupleNames)}CsmExtensions";

            ErrorDescriptionEmitter.EmitCSharpBaseErrorPInvokesIfNeeded(
                csWriter, csTypeKey, moduleName, wrapperLibPath,
                pInvokeHelperContext: null, emissionContext);
        }

        // ── Emit producer-cancel P/Invokes (once per extension class) ──
        // SBW_CancelTask / SBW_UnregisterTask land in this `*CsmExtensions` class so the public
        // method's CancellationToken registration (and its synchronous-failure catch) can reach them.
        // Deduped by the same extension-class typeKey the throws-helper P/Invokes use; the
        // CancellationTaskEmitter dedup set is keyed independently of AsyncHarnessEmitter's wrapper-class
        // key, so a generic parent with both a wrapper-class async method and a CSM specialization emits
        // a copy in each class (each needs its own, they are distinct C# classes).
        var cancelParentTupleNames = pairing
            .Where(p => p.Param.IsParentGeneric)
            .Select(p => SanitizeTypeName(p.Conformer.CSharpType));
        var cancelTypeKey = $"{parentTypeDecl.Name}{string.Concat(cancelParentTupleNames)}CsmExtensions";
        if (!CancellationTaskEmitter.HasCancelPInvokeForType(cancelTypeKey, emissionContext))
        {
            CancellationTaskEmitter.MarkCancelPInvokeEmittedForType(cancelTypeKey, emissionContext);
            var cancelSymbolName = CancellationTaskEmitter.GetCancelSymbolName(moduleName);
            var unregisterSymbolName = CancellationTaskEmitter.GetUnregisterSymbolName(moduleName);
            csWriter.WriteLine();
            csWriter.WriteLines($"""
                [global::System.Runtime.InteropServices.LibraryImport("{wrapperLibPath}", EntryPoint = "{cancelSymbolName}")]
                private static partial void SBW_CancelTask(long taskId);

                """);
            csWriter.WriteLines($"""
                [global::System.Runtime.InteropServices.LibraryImport("{wrapperLibPath}", EntryPoint = "{unregisterSymbolName}")]
                private static partial void SBW_UnregisterTask(long taskId);

                """);
        }

        // ── Emit C# extension body + P/Invoke + callbacks ─────────────
        EmitParentOnlyAsyncCSharpExtension(
            csWriter, method, parentCsName, returnCsType,
            cdeclSymbol, csMethodName, wrapperLibPath, throws,
            mergedAvailability, parentTypeDecl, typeDatabase, emissionContext, returnIsBlittable, isVoid,
            pairing, extensionClassName, legacyCsMethodName);

        method.MarkEmitted();

        logger.LogInformation(
            "Emitted parent-only async specialization: {Type}.{Method}<{Pairing}> → {Symbol}",
            parentTypeDecl.Name, method.Name, safeConformerName, cdeclSymbol);

        return true;
    }

    // ─── Pairing-level validation (shared between predicate + emitter) ─

    /// <summary>
    /// Substitutes the conformer pairing into the method's return type, then runs the
    /// per-pairing structural guards (hint scope, ObjC bridging, NativeTypeName, return
    /// type resolves to a non-IntPtr C# spelling). Returns the substituted return
    /// <see cref="TypeSpec"/> on success so the predicate doesn't redo the work.
    /// </summary>
    private static bool IsEmittableParentOnlyAsyncPairing(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        IReadOnlyList<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)> pairing,
        ITypeDatabase typeDatabase,
        string moduleName,
        out TypeSpec substitutedReturnSpec,
        out bool returnIsBlittable,
        out bool isVoid)
    {
        substitutedReturnSpec = null!;
        returnIsBlittable = false;
        isVoid = false;

        // Hint-scope + module-allowlist + opaque/objc guards — parity with the closed-
        // conformer async path's IsEmittableAsyncPairing.
        for (int i = 0; i < pairing.Count; i++)
        {
            var param = pairing[i].Param;
            var conformer = pairing[i].Conformer;

            if (!ConcreteSpecializationEngine.HasKnownHintConformers(
                    param.ConstraintProtocol.ToString(), moduleName))
                return false;

            if (!ConcreteSpecializationEngine.IsConformerAllowedForModule(conformer, moduleName))
                return false;

            // Nested-conformer guard. The synchronous CSM path resolves nested-type
            // conformers (via ClassifyConformerStructurally + ResolveConformerCSharpTypeRef)
            // and emits them by their post-rename C# name. That relaxation is deliberately
            // NOT extended to the async path: parent-only async specialization only ever runs
            // over hint-registered conformers (the HasKnownHintConformers gate above), and no
            // nested-type hint conformer exists — every shape that drives nested conformers
            // (HPKE Sender/Recipient inits) is synchronous. Until an async surface needs a
            // nested hint conformer there is nothing to name here, so this stays a hard reject
            // rather than duplicating the sync re-resolution with no test coverage.
            if (conformer.SwiftType != null &&
                conformer.SwiftType.ModuleQualifiedName.Split('.').Length > 2)
                return false;

            // ObjC bridging / NativeTypeName: same exclusion as the closed-conformer
            // async path; the marshalling would need ObjC-handle paths we don't yet
            // implement on the parent-only-async surface.
            if (conformer.SwiftType != null &&
                typeDatabase.TryGetTypeRecord(conformer.SwiftType, out var conformerRecord) &&
                (conformerRecord.NativeTypeName != null
                    || MarshallingHelpers.IsObjCBridged(conformerRecord)
                    || MarshallingHelpers.IsObjCRooted(conformerRecord)))
                return false;

            // Withdrawal-consistency guard — parity with the sync structural gate and the
            // closed-conformer async path (IsEmittableAsyncPairing). A hint conformer whose
            // concrete type was withdrawn/skipped is never declared; naming it here emits a
            // dangling C# reference (CS0234). Consults the SAME umbrella-remap-aware oracle so the
            // parallel admission mechanisms cannot disagree on withdrawal.
            if (ConformerReferencesWithdrawnType(conformer))
                return false;
        }

        // Build conformer TypeSpecs once. Mirrors TryBuildEmissionPlan in
        // ConcreteProtocolSpecializationEmitter.Async.cs.
        var conformerTypeSpecs = new NamedTypeSpec[pairing.Count];
        for (int i = 0; i < pairing.Count; i++)
        {
            if (!TryBuildConformerTypeSpec(pairing[i].Conformer, out conformerTypeSpecs[i]))
                return false;
        }

        // Substitute the conformer pairing into the return type. Bail on any unresolved
        // associated-type reference — without a known resolution we'd emit invalid Swift
        // and C# referencing a placeholder identifier.
        var returnSpec = method.CSSignature.First().SwiftTypeSpec;
        if (returnSpec.IsEmptyTuple)
        {
            // Void-returning async: a real eligibility fork, not merely lifting the
            // rejection. Nothing crosses back, so there is no return type to substitute,
            // resolve, or classify — and no result buffer is allocated, passed, or freed
            // on either side. The conformer guards above still gate which generic-parent
            // instantiations emit. The emitter mirrors this `isVoid` branch exactly
            // (success completion carries only the GCHandle context; the @_cdecl wrapper
            // drops `resultPtr`), keeping predicate and emitter in lockstep as required
            // by the pipeline's RoutedElsewhere contract.
            isVoid = true;
            substitutedReturnSpec = returnSpec;
            return true;
        }

        var current = returnSpec;
        var declaredNames = DeclaredGenericNames(pairing, method);
        for (int i = 0; i < pairing.Count; i++)
        {
            var genericName = pairing[i].Param.GenericParam.TypeName;
            var altGenericName = GetAlternateDepthName(genericName, declaredNames);
            bool substitutionOk = true;
            current = SubstituteTypeSpec(
                current, genericName, altGenericName,
                conformerTypeSpecs[i], pairing[i].Conformer, ref substitutionOk);
            if (!substitutionOk) return false;
        }

        // The substituted return must resolve to a known C# type spelling. ResolvePublicCSharpType
        // returns "IntPtr" only when it could not name the type — reject that as a hard fail so
        // we never emit `Task<IntPtr>` extensions for unknown types.
        if (current is not NamedTypeSpec) return false;
        var resolved = ResolvePublicCSharpType(current, typeDatabase);
        if (string.IsNullOrEmpty(resolved) || resolved == "IntPtr") return false;

        // Substituted return must classify as one of two well-defined emission shapes:
        //
        // (a) ISwiftObject-backed (non-frozen struct, "ClassWithOpaquePayload"). The async
        //     harness allocates a carrier via NativeMemory.Alloc, hands it to Swift's @_cdecl
        //     wrapper (which initializeMemory's the result into it), then C# MarshalFromSwift
        //     wraps the SAME pointer in a SwiftSafeHandle via NewFromPayload. The SafeHandle
        //     owns the buffer — its ReleaseHandle calls NativeMemory.Free on Dispose. So the
        //     success callback must NOT free `resultPtr` (doing so double-frees and the first
        //     read of the returned object dereferences poisoned memory → SIGSEGV).
        //
        // (b) Blittable primitive (Int/UInt/Float/Double family, CGFloat — see
        //     `CdeclParamMapper.IsBlittablePrimitiveSwiftType`). The Swift wrapper
        //     initializeMemory's the value into the carrier identically; on the C# side
        //     MarshalFromSwift<T> returns a *value copy*, so the success callback MUST free
        //     the carrier or the buffer leaks.
        //
        // Anything else (Swift class, frozen-struct-projected-as-class, complex enum) still
        // rejects here — each needs a different copy/retain/release sequence.
        if (current is NamedTypeSpec namedReturn)
        {
            if (!IsReturnTypeEmittable(namedReturn, typeDatabase, out returnIsBlittable))
                return false;
        }

        substitutedReturnSpec = current;
        return true;
    }

    /// <summary>
    /// Returns true when the substituted return type matches one of the two well-defined
    /// emission shapes the parent-only async path supports, and sets
    /// <paramref name="isBlittablePrimitive"/> to indicate which one:
    /// <list type="bullet">
    /// <item><term><c>false</c> (SafeHandle-backed)</term>
    /// <description>Non-frozen struct ("ClassWithOpaquePayload"). Its <c>NewFromPayload</c>
    /// wraps the SAME <c>NativeMemory.Alloc</c>'d pointer in a <c>SwiftSafeHandle</c>
    /// directly (no <c>InitializeWithCopy</c>, no class-pointer re-read). The
    /// SafeHandle's <c>ReleaseHandle</c> later frees via <c>NativeMemory.Free</c>, so
    /// the success-callback MUST elide its own free or the buffer is double-freed and
    /// the first read of the returned object dereferences poisoned memory.</description></item>
    /// <item><term><c>true</c> (blittable primitive, owns-buffer)</term>
    /// <description>Numeric primitive admitted by
    /// <see cref="CdeclParamMapper.IsBlittablePrimitiveSwiftType"/> (Int/UInt/Float/Double
    /// family, CGFloat). <c>MarshalFromSwift&lt;T&gt;</c> returns a *value copy*, so the
    /// success-callback OWNS the carrier and MUST <c>NativeMemory.Free</c> it after
    /// reading. Blittable returns were previously rejected conservatively.</description></item>
    /// </list>
    /// <para>
    /// Deliberately rejected (each would need its own emit shape, deferred to a future
    /// session that actually exercises it):
    /// <list type="bullet">
    /// <item><term><see cref="TypeRecordKind.Class"/></term><description>Swift class. The wire
    /// carrier holds an inline class pointer (with +1 retain) but <c>NewFromPayload</c>
    /// wraps THAT pointer in a <c>SwiftClassHandle</c> — the carrier itself is
    /// transient. Skipping the free leaks the carrier; including it races the ARC
    /// retain extraction. Needs read-then-free emit.</description></item>
    /// <item><term>Frozen struct projected as class (<c>IsFrozenStructProjectedAsClass</c>,
    /// "ClassWithBufferStruct")</term><description>Its <c>NewFromPayload</c> does an
    /// <c>InitializeWithCopy</c> from the wire carrier into a fresh
    /// <c>NativeMemory.Alloc</c> buffer owned by the SafeHandle. The wire carrier
    /// holds +1 retains that must be VWT-destroyed then <c>NativeMemory.Free</c>'d
    /// separately.</description></item>
    /// <item><term>Complex enum (<see cref="TypeRecordKind.Enum"/> + non-simple)</term>
    /// <description>Unverified whether its <c>NewFromPayload</c> is the simple
    /// pointer-wrap or the copy-into-fresh-buffer shape. Reject conservatively until
    /// a fixture proves the contract.</description></item>
    /// <item><term>Bool</term><description>Excluded from <c>IsBlittablePrimitiveSwiftType</c>
    /// because its Optional uses extra-inhabitants; not needed for the current parent-only
    /// async surface and would deserve its own fixture before lifting.</description></item>
    /// </list>
    /// </para>
    /// </summary>
    private static bool IsReturnTypeEmittable(
        NamedTypeSpec namedReturn,
        ITypeDatabase typeDatabase,
        out bool isBlittablePrimitive)
    {
        isBlittablePrimitive = false;

        // Blittable-primitive admission first — `IsBlittablePrimitiveSwiftType` is the
        // canonical allowlist used by every other emitter (CdeclParamMapper, ClosureEmitter,
        // OptionalMarshalStrategy, ClosureHandler), so widening the parent-only async
        // surface through it keeps the strict-vs-loose contract aligned with the rest of
        // the generator. Bool is intentionally excluded from that allowlist (see comment
        // in `CdeclParamMapper.IsBlittablePrimitiveSwiftType`).
        if (CdeclParamMapper.IsBlittablePrimitiveSwiftType(namedReturn.Name))
        {
            isBlittablePrimitive = true;
            return true;
        }

        // Otherwise require a TypeRecord and the non-frozen-struct ("ClassWithOpaquePayload")
        // shape, whose NewFromPayload wraps the incoming pointer directly.
        try
        {
            var typeName = SwiftTypeName.FromModuleQualifiedName(namedReturn.Name);
            if (!typeDatabase.TryGetTypeRecord(typeName, out var returnRecord))
                return false;
            return returnRecord.Kind == TypeRecordKind.Struct
                   && !MarshallingHelpers.IsTypeFrozen(returnRecord);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // ─── Swift @_cdecl wrapper emission ─────────────────────────────────

    /// <summary>
    /// Emits the Swift <c>@_cdecl</c> async wrapper for a parent-only async overload:
    /// closed parent self deserialization, `Task { await ... }` driver, indirect-result
    /// initializeMemory, and (for throwing methods) a do/catch with an error-callback
    /// invocation that carries the boxed Swift error pointer back to C#.
    /// </summary>
    private static void EmitParentOnlyAsyncSwiftWrapper(
        SwiftWriter swiftWriter,
        MethodDecl method,
        string parentSwiftName,
        string? returnSwiftType,
        string cdeclSymbol,
        string moduleName,
        bool throws,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext emissionContext,
        IReadOnlyList<AvailabilityAnnotation>? mergedAvailability,
        bool isVoid)
    {
        // Producer-cancel registry: emit the shared Swift infra (_SBWTaskEntry, _sbwRegisterTask,
        // _sbwAssignTask, _sbwUnregisterTask, @_cdecl SBW_CancelTask_{module}) once per module so the
        // Task launched below can be task-cancelled by a C# CancellationToken. No-op if a regular async
        // method already emitted it.
        CancellationTaskEmitter.EmitIfNeeded(swiftWriter, moduleName, emissionContext);

        // Param layout (must match the C# pinvokeParams below in the same order):
        //   resultPtr: UnsafeMutableRawPointer (indirect return) — OMITTED for void
        //   <Utf8Slice user params...> (each → Utf8Ptr + Utf8Len pair)
        //   self_: UnsafeRawPointer (non-mutating borrowed const pointer)
        //   completion: @convention(c) (UnsafeMutableRawPointer, UnsafeMutableRawPointer) -> Void
        //     — void carries only (UnsafeMutableRawPointer) -> Void (context, no result)
        //   errorCallback (throws only): always (errorPtr, context) -> Void
        //   context: UnsafeMutableRawPointer (GCHandle for TCS)
        //   cancelKey: Int64 (producer-cancel registry key)
        var swiftParams = new List<string>();
        if (!isVoid)
            swiftParams.Add("_ resultPtr: Swift.UnsafeMutableRawPointer");

        // Per-param Utf8Slice marshalling. The selective-opt-out gate above has
        // already filtered to Utf8Slice only — every arg here is Swift.String.
        // Inline the mapping rather than threading CdeclParamMapper through this
        // scope (no MethodEnvironment available here, and the Utf8Slice case is a
        // single literal that matches the MGBE/AMGBE/CPSE shape verbatim).
        //
        // Reconstructions emit BEFORE the `Task {` block so the Swift String
        // captures into the Task body; the raw Utf8 pointer's lifetime is bound
        // to the synchronous wrapper return only.
        var callArgs = new List<(string Label, string Value)>();
        var reconstructions = new List<string>();
        foreach (var arg in method.CSSignature.Skip(1))
        {
            if (arg.SwiftTypeSpec.IsEmptyTuple) continue;
            var label = !string.IsNullOrEmpty(arg.PrivateName) ? arg.PrivateName : arg.Name;
            label = SwiftBuilder.SanitizeIdentifier(label);
            if (NameProvider.IsSwiftKeyword(label))
                label = $"{label}Param";
            var argLabel = ClosureEmitter.GetSwiftArgLabelForCdecl(arg);
            swiftParams.Add($"_ _{label}Utf8Ptr: Swift.UnsafePointer<Swift.UInt8>");
            swiftParams.Add($"_ _{label}Utf8Len: Swift.Int");
            reconstructions.Add(
                $"let _{label}Val = Swift.String(bytes: Swift.UnsafeBufferPointer(start: _{label}Utf8Ptr, count: _{label}Utf8Len), encoding: .utf8)!");
            callArgs.Add((argLabel, $"_{label}Val"));
        }

        swiftParams.Add("_ self_: Swift.UnsafeRawPointer");
        swiftParams.Add(isVoid
            ? "_ completion: @convention(c) (Swift.UnsafeMutableRawPointer) -> Swift.Void"
            : "_ completion: @convention(c) (Swift.UnsafeMutableRawPointer, Swift.UnsafeMutableRawPointer) -> Swift.Void");
        if (throws)
        {
            // The error pointer is optional: a nil error pointer is the cancellation
            // sentinel (a real boxed Swift error is never nil), letting the catch below
            // signal CancellationError through the existing two-argument callback without
            // widening the wire. ABI-identical to a non-optional pointer.
            swiftParams.Add(
                "_ errorCallback: @convention(c) (Swift.UnsafeMutableRawPointer?, Swift.UnsafeMutableRawPointer) -> Swift.Void");
        }
        swiftParams.Add("_ context: Swift.UnsafeMutableRawPointer");
        swiftParams.Add("_ cancelKey: Swift.Int64");

        bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(
            method.ParentDecl, method.IsMainActorIsolated, method.IsNonisolated);

        // A synchronous member lifted to async by its isolation is called by its full name
        // (SwiftOverloadCallPinning.CallsByFullName).
        var awaitedCall = SwiftOverloadCallPinning.SpellAwaitedCall(method, $"__self.{NameProvider.ParserNameToSwift(method)}", callArgs);

        swiftWriter.WriteLine();
        swiftWriter.WriteLine(
            $"// Parent-only async specialization: {parentSwiftName}.{method.Name}");

        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, cdeclSymbol, needsMainActor, mergedAvailability);
        swiftWriter.WriteLine($"public func {cdeclSymbol}(");
        swiftWriter.WriteLine($"    {string.Join(",\n    ", swiftParams)}");
        swiftWriter.WriteLine(") {");

        // Pre-read the self value before launching the Task. The Task captures `__self`
        // (a `let` value-typed copy), not the raw pointer — the pointer's lifetime is
        // bound to the synchronous wrapper call and is unsafe to dereference inside the
        // async closure. The value-type copy is safe because the entire fixture surface
        // (and the design target, MusicLibraryRequest<T>) operates on Sendable value
        // types under the `where Item.Response: Sendable` constraint.
        swiftWriter.WriteLine(
            $"    let __self = self_.assumingMemoryBound(to: {parentSwiftName}.self).pointee");

        // Reconstruct Utf8Slice params BEFORE launching the Task. Each reconstruction is
        // `let _{label}Val = String(bytes: UnsafeBufferPointer(start: …, count: …), encoding: .utf8)!`.
        // The Task body captures the Swift String values, NOT the raw Utf8 pointers — the
        // pointer lifetime is bound to the synchronous wrapper return (same lifetime rule
        // as `__self` above). Mirrors AMGBE's reconstruction-before-Task pattern.
        foreach (var reconstruction in reconstructions)
            swiftWriter.WriteLine($"    {reconstruction}");

        // Launch the Task, registered with the producer-cancel registry so a C# CancellationToken
        // can task-cancel it (mirrors WrapperEmitter.Async's registration block). `@_cdecl` callees
        // return synchronously to C#; the async work proceeds in the background and signals C# via the
        // completion callback. The `defer` unregisters on every exit; `_sbwAssignTask` reports a
        // cancel that raced ahead of assignment so it can be replayed onto the launched task.
        swiftWriter.WriteLine("    let _entry = _SBWTaskEntry()");
        swiftWriter.WriteLine("    _sbwRegisterTask(cancelKey, _entry)");
        swiftWriter.WriteLine($"    let _sbwLaunchedTask = {SwiftConcurrencyNames.Task} {{");
        swiftWriter.WriteLine("        defer { _sbwUnregisterTask(cancelKey) }");

        if (throws)
        {
            swiftWriter.WriteLine("        do {");
            if (isVoid)
            {
                // Void: no result buffer. `try await` the call, then signal completion
                // with the context alone — the success completion is (context) -> Void.
                swiftWriter.WriteLine(
                    $"            try await {awaitedCall}");
                swiftWriter.WriteLine("            completion(context)");
            }
            else
            {
                swiftWriter.WriteLine(
                    $"            let _result = try await {awaitedCall}");
                swiftWriter.WriteLine(
                    $"            resultPtr.initializeMemory(as: ({returnSwiftType}).self, repeating: _result, count: 1)");
                swiftWriter.WriteLine("            completion(resultPtr, context)");
            }
            // A cancelled Swift task throws CancellationError; surface it as a cancelled
            // Task on the C# side, not a faulted one. Signal cancellation with a nil error
            // pointer (the sentinel the C# callback maps to TrySetCanceled); every other
            // error boxes and flows through the normal fault path.
            swiftWriter.WriteLine("        } catch is _Concurrency.CancellationError {");
            swiftWriter.WriteLine("            errorCallback(nil, context)");
            swiftWriter.WriteLine("        } catch {");
            swiftWriter.WriteLine(
                "            let errorPtr = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()");
            swiftWriter.WriteLine("            errorCallback(errorPtr, context)");
            swiftWriter.WriteLine("        }");
        }
        else
        {
            if (isVoid)
            {
                swiftWriter.WriteLine(
                    $"        await {awaitedCall}");
                swiftWriter.WriteLine("        completion(context)");
            }
            else
            {
                swiftWriter.WriteLine(
                    $"        let _result = await {awaitedCall}");
                swiftWriter.WriteLine(
                    $"        resultPtr.initializeMemory(as: ({returnSwiftType}).self, repeating: _result, count: 1)");
                swiftWriter.WriteLine("        completion(resultPtr, context)");
            }
        }

        swiftWriter.WriteLine("    }");
        swiftWriter.WriteLine("    if _sbwAssignTask(_entry, _sbwLaunchedTask) { _sbwLaunchedTask.cancel() }");
        swiftWriter.WriteLine("}");
    }

    // ─── C# extension body + P/Invoke + callbacks ──────────────────────

    /// <summary>
    /// Emits the C# surface for a parent-only async overload, inside the already-open
    /// per-conformer-tuple <c>*CsmExtensions</c> static partial class. The emission
    /// consists of (1) per-overload private static <c>[UnmanagedCallersOnly]</c> success
    /// and (for throws) error callbacks, (2) the matching delegate-function-pointer
    /// fields, (3) a <c>[LibraryImport]</c> P/Invoke declaration, and (4) the public
    /// <c>Task&lt;T&gt;</c> extension method that allocates the result buffer, pins the
    /// <see cref="TaskCompletionSource{TResult}"/> as a GCHandle, invokes the P/Invoke,
    /// and returns the task.
    /// </summary>
    private static void EmitParentOnlyAsyncCSharpExtension(
        CSharpWriter csWriter,
        MethodDecl method,
        string parentCsName,
        string? returnCsType,
        string cdeclSymbol,
        string csMethodName,
        string wrapperLibPath,
        bool throws,
        IReadOnlyList<AvailabilityAnnotation>? mergedAvailability,
        TypeDecl parentTypeDecl,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext emissionContext,
        bool returnIsBlittable,
        bool isVoid,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        string? extensionClassName,
        string? legacyCsMethodName)
    {
        // Void shape: a non-generic TaskCompletionSource/Task, a context-only success
        // completion callback, and NO result buffer (no alloc, no marshal, no free). The
        // holder keeps its stable 4-slot layout { tcs, resultPtrOrZero, cancelReg, token } — void
        // parks IntPtr.Zero in slot 1 so the cancel-registration dispose (slot 2) and the
        // error callback's conditional free stay byte-identical across void and value.
        var tcsType = isVoid
            ? "global::System.Threading.Tasks.TaskCompletionSource"
            : $"global::System.Threading.Tasks.TaskCompletionSource<{returnCsType}>";
        var taskType = isVoid
            ? "global::System.Threading.Tasks.Task"
            : $"global::System.Threading.Tasks.Task<{returnCsType}>";
        // Pre-compute the Utf8Slice user-param list. The selective-opt-out gate has
        // already filtered method.CSSignature.Skip(1) down to Utf8Slice only — every
        // entry that survives here projects to a `string` public param + (IntPtr ptr,
        // nint len) pair across the @_cdecl boundary. Pin lifetime wraps ONLY the
        // synchronous P/Invoke (which schedules the Swift Task); the Swift wrapper
        // reconstructs `let _{label}Val = String(...)` BEFORE its `Task {` block so
        // the C# pin does not need to survive the await. Mirrors AMGBE.
        var utf8Args = method.CSSignature.Skip(1)
            .Where(a => !a.SwiftTypeSpec.IsEmptyTuple
                        && MethodClosureBridge.ClassifyParam(a, typeDatabase)
                           == MethodClosureBridge.ParamAbiCategory.Utf8Slice)
            .ToList();
        // Build unique per-overload identifier suffix so multiple parent-only-async
        // overloads in the same extension class never collide on field/method names.
        // The cdecl-symbol hash already participates in `cdeclSymbol`; reusing it
        // ensures the C# identifiers stay deterministic alongside the Swift symbol.
        var hashSuffix = cdeclSymbol.Substring(cdeclSymbol.LastIndexOf('_') + 1);
        // hashSuffix is "async"; use the preceding hash chunk instead.
        var symbolParts = cdeclSymbol.Split('_');
        var hashChunk = symbolParts.Length >= 2 ? symbolParts[symbolParts.Length - 2] : "x";
        var idSuffix = $"{method.Name}_{hashChunk}";

        var successCallbackField = $"_SuccessCb_{idSuffix}";
        var successCallbackMethod = $"OnSuccess_{idSuffix}";
        var errorCallbackField = $"_ErrorCb_{idSuffix}";
        var errorCallbackMethod = $"OnError_{idSuffix}";

        csWriter.WriteLine();

        // ── Success callback ───────────────────────────────────────────
        // [UnmanagedCallersOnly] members live in the (already non-generic) extension
        // class body directly — no CS7042 hoisting needed because the enclosing
        // *CsmExtensions class is itself non-generic.
        //
        // Ownership transfer (depends on returnIsBlittable, decided by IsReturnTypeEmittable):
        //   returnIsBlittable=false (SafeHandle-backed, non-frozen struct):
        //     MarshalFromSwift<T>(resultPtr) for ISwiftObject T calls T.NewFromPayload(resultPtr),
        //     which wraps the SAME pointer in a SwiftSafeHandle<T>. The SafeHandle then owns
        //     the buffer — its ReleaseHandle calls NativeMemory.Free on Dispose. So the
        //     success path MUST NOT free resultPtr here (doing so double-frees and the first
        //     read of the returned object dereferences poisoned memory).
        //   returnIsBlittable=true (numeric primitive, owns-buffer):
        //     MarshalFromSwift<T>(resultPtr) returns a *value copy* and the carrier is NOT
        //     handed to any SafeHandle. The success path OWNS the buffer and MUST
        //     NativeMemory.Free it after reading, or it leaks.
        // Either way the GCHandle is freed in finally; the error path (when present) still
        // frees its uninitialized buffer because Swift never handed it to NewFromPayload.
        //
        // The holder still carries resultPtr so the error callback (throws only) can
        // free its uninitialized buffer — Swift never wrote to it on the error branch
        // and never handed it to NewFromPayload.
        // Void success completion is (context) -> Void — no resultPtr parameter, no
        // MarshalFromSwift, and `TrySetResult()` takes no argument. Value completion is
        // (resultPtr, context) -> Void with the marshal + value-carrying TrySetResult.
        if (isVoid)
        {
            csWriter.WriteLine(
                $"private static unsafe delegate* unmanaged[Cdecl]<IntPtr, void> {successCallbackField} = &{successCallbackMethod};");
            csWriter.WriteLine(
                "[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
            csWriter.WriteLine(
                $"private static unsafe void {successCallbackMethod}(IntPtr context)");
        }
        else
        {
            csWriter.WriteLine(
                $"private static unsafe delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> {successCallbackField} = &{successCallbackMethod};");
            csWriter.WriteLine(
                "[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
            csWriter.WriteLine(
                $"private static unsafe void {successCallbackMethod}(IntPtr resultPtr, IntPtr context)");
        }
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine("var handle = global::System.Runtime.InteropServices.GCHandle.FromIntPtr(context);");
        csWriter.WriteLine("try");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        if (isVoid)
        {
            csWriter.WriteLine(
                $"if (handle.Target is object[] holder && holder[0] is {tcsType} tcs)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("tcs.TrySetResult();");
            csWriter.Indent--;
            csWriter.WriteLine("}");
        }
        else
        {
            csWriter.WriteLine(
                $"var result = global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<{returnCsType}>(resultPtr);");
            csWriter.WriteLine(
                $"if (handle.Target is object[] holder && holder[0] is {tcsType} tcs)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("tcs.TrySetResult(result);");
            csWriter.Indent--;
            csWriter.WriteLine("}");
        }
        csWriter.Indent--;
        csWriter.WriteLine("}");
        // Outer catch — [UnmanagedCallersOnly] callbacks MUST NOT let exceptions escape;
        // the runtime fail-fasts the process on an unhandled exception across the
        // managed/native boundary. Route any unexpected throw into the TCS so the
        // awaiting caller sees a faulted task instead of a process crash.
        csWriter.WriteLine("catch (global::System.Exception ex)");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine("try");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine(
            $"if (handle.IsAllocated && handle.Target is object[] holder2 && holder2[0] is {tcsType} tcs2)");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine("tcs2.TrySetException(ex);");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine("catch { /* swallow — cannot escape UnmanagedCallersOnly */ }");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine("finally");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        if (returnIsBlittable)
        {
            // Blittable return: MarshalFromSwift<T> returned a value copy; we own the
            // carrier and must free it (or it leaks). Free in finally so we still
            // recover on the catch path above — the carrier was never handed to any
            // SafeHandle, so freeing it is unconditionally safe once MarshalFromSwift
            // has either read it or thrown.
            csWriter.WriteLine("global::System.Runtime.InteropServices.NativeMemory.Free((void*)resultPtr);");
        }
        // Else (SafeHandle-backed return): MUST NOT free resultPtr — the returned
        // SwiftSafeHandle now owns it. Freeing here would double-free and the first
        // read of the returned object would dereference poisoned memory.
        //
        // IsAllocated guard prevents a double-Free crash if a malformed Swift caller
        // were to invoke both success and error callbacks for the same context (Swift's
        // contract is exactly-one-callback, but defense-in-depth costs nothing here).
        // Dispose the cancel registration (holder[2]) before freeing the handle: once the
        // Task has settled, a later token cancel must not reach the registry for this key.
        csWriter.WriteLine(
            "if (handle.IsAllocated && handle.Target is object[] holderR && holderR.Length > 2 && holderR[2] is global::System.Threading.CancellationTokenRegistration regR) regR.Dispose();");
        csWriter.WriteLine("if (handle.IsAllocated) handle.Free();");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.Indent--;
        csWriter.WriteLine("}");

        // ── Error callback (throws only) ───────────────────────────────
        if (throws)
        {
            // Module name is needed to reference the SBW_GetErrorDescription /
            // SBW_ReleaseError P/Invokes that ErrorDescriptionEmitter emits into the
            // SAME extension class above (their EntryPoint is module-suffixed, but the
            // C# method names are unsuffixed `SBW_GetErrorDescription`/`SBW_ReleaseError`).
            csWriter.WriteLine();
            csWriter.WriteLine(
                $"private static unsafe delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> {errorCallbackField} = &{errorCallbackMethod};");
            csWriter.WriteLine(
                "[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
            csWriter.WriteLine(
                $"private static unsafe void {errorCallbackMethod}(IntPtr errorPtr, IntPtr context)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("var handle = global::System.Runtime.InteropServices.GCHandle.FromIntPtr(context);");
            csWriter.WriteLine("IntPtr resultPtr = IntPtr.Zero;");
            csWriter.WriteLine("try");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine(
                $"if (handle.Target is object[] holder && holder[0] is {tcsType} tcs)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            // Value path: holder[1] is the result buffer to free (Swift never wrote it on
            // the error branch). Void path: holder[1] is IntPtr.Zero, so the conditional
            // free below is a no-op — no buffer was ever allocated.
            csWriter.WriteLine("resultPtr = (IntPtr)(nint)holder[1]!;");
            // A nil error pointer is the cancellation sentinel: the Swift wrapper caught a
            // CancellationError. Surface it as a cancelled Task (not a fault), attaching the
            // caller's token from the holder — matching the non-CSM async paths. The token is
            // stored itself, not read back off the registration: a token that fires between the
            // pre-cancel check and Register runs the callback inline and leaves a default
            // registration whose Token is None.
            csWriter.WriteLine("if (errorPtr == IntPtr.Zero)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("global::System.Threading.CancellationToken cancelToken = default;");
            csWriter.WriteLine(
                "if (holder.Length > 3 && holder[3] is global::System.Threading.CancellationToken callerToken) cancelToken = callerToken;");
            csWriter.WriteLine("tcs.TrySetCanceled(cancelToken);");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine("else");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            // Build a SwiftException and hand it to the TaskCompletionSource. Wrap in try/catch so
            // we capture the constructed exception without unwinding past the UnmanagedCallersOnly
            // boundary (which would crash the process).
            //
            // A plain `throws` carries no static error type, but the module may still have
            // Error-conforming types registered. When it does, the raw error box goes through the
            // module's registry helper, which classifies it and returns SwiftException<TError> with
            // the marshalled payload, or the untyped SwiftException when nothing matched — the same
            // shape the member routes surface, so a consumer awaiting this Task sees one typed
            // exception for a given Swift error regardless of which route reached it. Either shape
            // owns the box and releases it once, on finalization.
            var asyncErrorRegistryRef = ErrorRegistryHelperEmitter.GetSyncDispatchHelperReference(
                method.ModuleDecl?.Name, emissionContext);
            csWriter.WriteLine("try");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine(asyncErrorRegistryRef != null
                ? $"throw {asyncErrorRegistryRef}.CreateSyncException(errorPtr, SBW_GetErrorDescription(errorPtr), SBW_ReleaseError);"
                : "global::Swift.Runtime.InteropServices.SwiftMarshal.ThrowSwiftError(errorPtr, SBW_GetErrorDescription(errorPtr), SBW_ReleaseError);");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine("catch (global::System.Exception ex)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("tcs.TrySetException(ex);");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.Indent--;
            csWriter.WriteLine("}"); // close `else` (non-cancellation fault branch)
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine("finally");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("if (resultPtr != IntPtr.Zero) global::System.Runtime.InteropServices.NativeMemory.Free((void*)resultPtr);");
            // Defense-in-depth: IsAllocated guard prevents process-crash if both
            // callbacks fire for the same context (see success callback rationale).
            // Dispose the cancel registration (holder[2]) before freeing the handle.
            csWriter.WriteLine(
                "if (handle.IsAllocated && handle.Target is object[] holderR && holderR.Length > 2 && holderR[2] is global::System.Threading.CancellationTokenRegistration regR) regR.Dispose();");
            csWriter.WriteLine("if (handle.IsAllocated) handle.Free();");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.Indent--;
            csWriter.WriteLine("}");
        }

        // ── P/Invoke ───────────────────────────────────────────────────
        // Param order must match the Swift @_cdecl wrapper exactly:
        //   resultPtr → <Utf8Slice user params: ptr+len pairs> → self_ → completion
        //     → errorCallback (if throws) → context → cancelKey
        csWriter.WriteLine();
        var pinvokeParams = new List<string>();
        if (!isVoid)
            pinvokeParams.Add("IntPtr resultPtr");
        foreach (var utf8Arg in utf8Args)
        {
            var csName = NameProvider.GetCSharpParameterName(utf8Arg);
            pinvokeParams.Add($"IntPtr {csName}Utf8Ptr");
            pinvokeParams.Add($"nint {csName}Utf8Len");
        }
        // The receiver's native storage is read exactly once, synchronously: the Swift wrapper
        // copies `self_.pointee` into a local BEFORE it launches the Task, and the Task captures
        // that copy by value (retaining its reference fields), so nothing reads through this
        // pointer after the entry returns. What the entry does need is for the storage to still be
        // there when it runs — a Dispose() racing the call from another thread frees it under the
        // copy. Declaring the slot as SafeHandle makes the marshaller lease the handle across the
        // synchronous call, which is exactly the interval that has to be covered; a lease spanning
        // the awaited task would pin storage no one reads. ObjC-rooted and native-remapped parents
        // keep the raw IntPtr because their pointer lives behind NSObject.Handle with no SafeHandle
        // to lease.
        bool leaseSelf = ParentExposesPayloadSafeHandle(parentTypeDecl, typeDatabase);
        pinvokeParams.Add(leaseSelf ? $"{LeasedSafeHandleType} self_" : "IntPtr self_");
        pinvokeParams.Add(isVoid
            ? "delegate* unmanaged[Cdecl]<IntPtr, void> completion"
            : "delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> completion");
        if (throws)
            pinvokeParams.Add("delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> errorCallback");
        pinvokeParams.Add("IntPtr context");
        pinvokeParams.Add("long cancelKey");

        AvailabilityAttributeEmitter.EmitSupportedOSPlatformsFromAnnotations(
            csWriter, mergedAvailability, parentTypeDecl.AvailabilityAnnotations);
        csWriter.WriteLine(
            $"[global::System.Runtime.InteropServices.LibraryImport(\"{wrapperLibPath}\", EntryPoint = \"{cdeclSymbol}\")]");
        csWriter.WriteLine(
            $"internal static unsafe partial void {cdeclSymbol}({string.Join(", ", pinvokeParams)});");

        // ── Public extension method ────────────────────────────────────
        // Build public-method param list. Receiver first (`this Parent self`), then one
        // `string {csName}` per Utf8Slice arg in declaration order. The signature stays
        // ergonomic — callers see plain `string` params; the (ptr, len) pair is an
        // internal P/Invoke detail.
        var publicParams = new List<string> { $"this {parentCsName} self" };
        foreach (var utf8Arg in utf8Args)
        {
            var csName = NameProvider.GetCSharpParameterName(utf8Arg);
            publicParams.Add($"string {csName}");
        }
        // The public method body hardcodes synthetic locals (tcs, resultPtr, holder,
        // handle, cancel key + registration). A user parameter spelling any of them would shadow the
        // synthetic (CS0136) and the generator would emit uncompilable C# at exit 0. Reserve each
        // against the in-scope user identifiers (the `self` receiver + every Utf8Slice param); with no
        // collision the original name is returned verbatim, so output is unchanged. The
        // success/error callback methods take fixed params (no user names) and stay literal.
        var asyncScope = new SyntheticNameScope(
            new[] { "self" }.Concat(utf8Args.Select(NameProvider.GetCSharpParameterName)));
        // CancellationToken trails the user params (defaulted, so existing call sites are unaffected).
        // Cancelling task-cancels the suspended Swift producer via the registry and sets the TCS canceled.
        // It is a parameter rather than a body local, so a user parameter spelling it declares the same
        // name twice — a declaration error that stops the compilation before any body is even bound.
        string ctName = asyncScope.Reserve("cancellationToken");
        publicParams.Add($"global::System.Threading.CancellationToken {ctName} = default");

        string tcsName = asyncScope.Reserve("tcs");
        string asyncResultPtrName = asyncScope.Reserve("resultPtr");
        string holderName = asyncScope.Reserve("holder");
        string handleName = asyncScope.Reserve("handle");
        string cancelKeyName = asyncScope.Reserve("_sbwCancelKey");
        string cancelRegName = asyncScope.Reserve("_cancelRegistration");

        csWriter.WriteLine();
        // Doc first: after an attribute it documents nothing (CS1587). The parent's C# name is a
        // closed generic, so it is escaped for the doc XML.
        csWriter.WriteLine(
            $"/// <summary>Parent-only async specialization: {XmlDocCommentEmitter.XmlEscape(parentCsName)}.{method.Name}.</summary>");
        XmlDocCommentEmitter.EmitCancellationTokenRemarks(csWriter);
        AvailabilityAttributeEmitter.EmitSupportedOSPlatformsFromAnnotations(
            csWriter, mergedAvailability, parentTypeDecl.AvailabilityAnnotations);
        csWriter.WriteLine(
            $"public static unsafe {taskType} {csMethodName}({string.Join(", ", publicParams)})");
        RecordSpecialization(emissionContext, method, parentTypeDecl, pairing, extensionClassName,
            csMethodName, publicParams.Select(DeclaredParameterType), cdeclSymbol, typeDatabase);
        csWriter.WriteLine("{");
        csWriter.Indent++;
        AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(
            csWriter, mergedAvailability,
            $"{parentCsName}.{method.Name}");
        // Pre-cancel short-circuit: if the token is ALREADY cancelled, return a cancelled Task
        // WITHOUT launching the Swift producer. Launching on a pre-cancelled token spins up the
        // reverse-P/Invoke completion callback on a foreign (unattached) Swift-concurrency executor
        // thread whose managed transition races the main-thread OperationCanceledException unwind —
        // the Mono arm64 JIT unwinder then walks a mis-tagged LMF and SIGSEGVs. Every other async
        // emitter (WrapperEmitter.Async, AsyncMethodGenericBridgeEmitter, CrossModuleExtensionEmitter)
        // already short-circuits here; this parent-only specialization was the sole omission. Placed
        // before any allocation (TCS, result buffer, cancel key, GCHandle) so there is nothing to
        // clean up — the exact no-launch shape proven crash-free.
        var fromCanceledParam = isVoid ? "" : $"<{returnCsType}>";
        csWriter.WriteLines($$"""
            if ({{ctName}}.IsCancellationRequested)
            {
                return global::System.Threading.Tasks.Task.FromCanceled{{fromCanceledParam}}({{ctName}});
            }
            """);
        // Finding 39: RunContinuationsAsynchronously so the continuation does not run inline on
        // Swift's executor (the textbook reverse-deadlock setup); matches every other async TCS site.
        csWriter.WriteLine(
            $"var {tcsName} = new {tcsType}(global::System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);");
        // Result buffer allocation — void has no result, so no buffer is allocated (the
        // holder parks IntPtr.Zero in its slot 1 below). Size source diverges by return shape:
        //   SafeHandle-backed (non-frozen struct):
        //     `SwiftMarshal.GetSwiftTypeSize<T>()` queries Swift TypeMetadata.Size — required
        //     because the Swift size can differ from the C# `sizeof` of the wrapper (the
        //     wrapper holds a SafeHandle, not the value layout). The generic is constrained
        //     to ISwiftObject, which the SafeHandle wrapper class satisfies.
        //   Blittable primitive:
        //     The C# projection IS the value layout (`int` for `Int32`, `double` for `Double`,
        //     etc.), so `sizeof({returnCsType})` is the exact right size. Cannot use
        //     `GetSwiftTypeSize<T>` here — its `where T : ISwiftObject` constraint excludes
        //     `int`/`double`/`float`/etc., which is the CS0315 the predicate widen tripped on.
        if (!isVoid)
        {
            if (returnIsBlittable)
            {
                csWriter.WriteLine(
                    $"var {asyncResultPtrName} = (IntPtr)global::System.Runtime.InteropServices.NativeMemory.Alloc((nuint)sizeof({returnCsType}));");
            }
            else
            {
                csWriter.WriteLine(
                    $"var {asyncResultPtrName} = (IntPtr)global::System.Runtime.InteropServices.NativeMemory.Alloc((nuint)global::Swift.Runtime.InteropServices.SwiftMarshal.GetSwiftTypeSize<{returnCsType}>());");
            }
        }
        // Producer-cancel registry key (distinct from the GCHandle context). A cancellable token
        // registers a callback that only REQUESTS cancellation — it task-cancels the suspended
        // Swift producer (SBW_CancelTask) and never settles the TCS. The Swift function's own
        // outcome settles it through the success/error callback (a value committed after the
        // request still completes the Task; CancellationError cancels it), so a committed result
        // is never dropped behind a Canceled Task. The registration is carried in the holder so
        // whichever callback fires disposes it (no leak).
        csWriter.WriteLine(
            $"long {cancelKeyName} = global::Swift.Runtime.SwiftAsyncCancellation.NextCancelKey();");
        csWriter.WriteLine(
            $"global::System.Threading.CancellationTokenRegistration {cancelRegName} = default;");
        csWriter.WriteLine($"if ({ctName}.CanBeCanceled)");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine($"{cancelRegName} = {ctName}.Register(");
        csWriter.Indent++;
        csWriter.WriteLine("static state => SBW_CancelTask((long)state!),");
        csWriter.WriteLine($"{cancelKeyName});");
        csWriter.Indent--;
        csWriter.Indent--;
        csWriter.WriteLine("}");

        // Holder carries the TCS, the resultPtr, the cancel registration and the caller's token to
        // whichever callback fires so C# can free the buffer AND dispose the registration in both
        // paths, and attach the token to a Swift-reported cancellation. Boxing IntPtr
        // (nint) into object[] is safe because the runtime preserves the pointer value verbatim;
        // CancellationTokenRegistration is a struct, boxed here and unboxed in the callbacks. Void
        // parks IntPtr.Zero in slot 1 (no result buffer) so the layout — and the cancel-registration
        // dispose at slot 2 in every callback — stays identical across void and value.
        var holderResultSlot = isVoid ? "(object)(nint)IntPtr.Zero" : $"(object)(nint){asyncResultPtrName}";
        csWriter.WriteLine($"var {holderName} = new object[] {{ {tcsName}, {holderResultSlot}, {cancelRegName}, {ctName} }};");
        csWriter.WriteLine(
            $"var {handleName} = global::System.Runtime.InteropServices.GCHandle.Alloc({holderName});");
        csWriter.WriteLine("try");
        csWriter.WriteLine("{");
        csWriter.Indent++;

        // Build P/Invoke call argument list in the SAME order as pinvokeParams above:
        //   resultPtr → <Utf8Slice ptr+len pairs> → self_ → completion → errorCallback
        //   (throws) → context. Each Utf8Slice arg also contributes a (csName, bareName)
        //   entry to utf8SliceLocals which drives the byte[] prelude + nested `fixed`
        //   block stack.
        var callArgs = new List<string>();
        if (!isVoid)
            callArgs.Add(asyncResultPtrName);
        var utf8SliceLocals = new List<(string csName, string bareName)>();
        foreach (var utf8Arg in utf8Args)
        {
            var csName = NameProvider.GetCSharpParameterName(utf8Arg);
            var bareName = NameProvider.StripVerbatimPrefix(csName);
            utf8SliceLocals.Add((csName, bareName));
            callArgs.Add($"(IntPtr)__{bareName}Ptr");
            callArgs.Add($"(nint)__{bareName}Utf8.Length");
        }
        // Matches the self_ slot declared above: the public SafeHandle on the generated wrapper for
        // the leased form, and the ISwiftObject cast as the unleased fallback for the
        // handle-accessor flavors, where SwiftHandle is an explicit interface impl.
        callArgs.Add(leaseSelf
            ? "self.Payload"
            : LiveHandleExpressions.SwiftObject("self"));
        callArgs.Add(successCallbackField);
        if (throws) callArgs.Add(errorCallbackField);
        callArgs.Add($"global::System.Runtime.InteropServices.GCHandle.ToIntPtr({handleName})");
        callArgs.Add(cancelKeyName);

        // byte[] prelude (inside the try-block — UTF8.GetBytes can throw on null input,
        // and the catch below correctly cleans up handle + resultPtr in that case).
        foreach (var (csName, bareName) in utf8SliceLocals)
            csWriter.WriteLine($"var __{bareName}Utf8 = global::System.Text.Encoding.UTF8.GetBytes({csName});");

        // Open nested `fixed` blocks for each Utf8Slice byte[]. The pin only needs to
        // cover the synchronous P/Invoke (which schedules the Swift Task); the Swift
        // wrapper reconstructs `let _{label}Val = String(...)` BEFORE its `Task {`
        // block so the pin doesn't survive the await.
        foreach (var (_, bareName) in utf8SliceLocals)
        {
            csWriter.WriteLine($"fixed (byte* __{bareName}Ptr = __{bareName}Utf8)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
        }

        csWriter.WriteLine($"{cdeclSymbol}({string.Join(", ", callArgs)});");
        // An unleased receiver lent the synchronous call its bare pointer (the wrapper retains
        // what its Task captures before returning): hold it until the call has returned.
        if (!leaseSelf)
            csWriter.WriteLine(LiveHandleExpressions.ArgumentKeepAlive("self"));

        // Close `fixed` blocks in reverse order.
        for (int i = 0; i < utf8SliceLocals.Count; i++)
        {
            csWriter.Indent--;
            csWriter.WriteLine("}");
        }

        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine("catch");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        // Synchronous-path safety net: if anything throws before Swift could schedule the
        // Task (a null string param makes UTF8.GetBytes throw; a missing symbol throws
        // DllNotFoundException) neither callback will fire, so we free the buffer + handle
        // and dispose the cancel registration here. Void allocated no buffer, so there is
        // nothing to free.
        csWriter.WriteLine($"{cancelRegName}.Dispose();");
        csWriter.WriteLine($"if ({handleName}.IsAllocated) {handleName}.Free();");
        if (!isVoid)
            csWriter.WriteLine($"global::System.Runtime.InteropServices.NativeMemory.Free((void*){asyncResultPtrName});");
        // The wrapper never launched, so its `defer { _sbwUnregisterTask }` will not run.
        // Reclaim any WINDOW-A cancellation tombstone left for this id (no-op if none) —
        // a token that fired in the synchronous window planted it before this throw.
        csWriter.WriteLine($"SBW_UnregisterTask({cancelKeyName});");
        csWriter.WriteLine("throw;");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine($"return {tcsName}.Task;");
        csWriter.Indent--;
        csWriter.WriteLine("}");

        if (legacyCsMethodName != null)
        {
            EmitLegacyNameForwarder(csWriter, method, parentTypeDecl, extensionClassName, csMethodName, legacyCsMethodName,
                $"public static {taskType}", publicParams, cdeclSymbol, emissionContext, mergedAvailability, typeDatabase);
        }
    }
}
