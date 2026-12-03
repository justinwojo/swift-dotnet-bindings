// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;

namespace BindingsGeneration;

/// <summary>
/// Emits concrete C# overloads for methods with protocol-constrained generic parameters.
///
/// When a Swift method has a generic parameter constrained to a protocol with associated types
/// or Self requirements (e.g., <c>func hash&lt;D: DataProtocol&gt;(data: D)</c>), C# cannot express
/// that constraint. This emitter generates one concrete C# overload per known conformer:
///
///   SHA256.Hash(Data data) → calls hash with D = Foundation.Data
///   SHA256.Hash(byte[] data) → calls hash with D = [UInt8]
///
/// Each overload gets its own Swift @_cdecl wrapper that calls the generic method with the
/// concrete type, eliminating the need for generic dispatch or witness table passing.
///
/// For generic constructors, emits static factory methods since C# cannot have generic constructors.
/// </summary>
public static partial class ConcreteProtocolSpecializationEmitter
{
    // Safety cap on the cartesian product of conformer pairings per method.
    // Why: a method like `WeatherKit.WeatherService.weather<T1,…,T6>` where every
    // Ti is constrained to a widely-conformed marker protocol (e.g. Swift.Sendable)
    // picks up N^6 pairings from ABI-discovered conformers and never terminates —
    // none of the pairings are emission-eligible, but the predicate sweep walks
    // the whole product. Legitimate CSM products are tiny (hint-declared protocols
    // have ≤4 conformers, so 4^6 = 4096 is the realistic worst case). 10k gives
    // headroom without letting pathological combinatorics through.
    internal const int MaxCsmCartesianProductSize = 10_000;

    /// <summary>
    /// P/Invoke parameter type for every native-backed receiver or argument a CSM overload
    /// forwards. Declaring the parameter as a <see cref="System.Runtime.InteropServices.SafeHandle"/>
    /// rather than a raw <c>IntPtr</c> hands the lifetime to the <c>LibraryImport</c> marshaller,
    /// which brackets the call with <c>DangerousAddRef</c>/<c>DangerousRelease</c> and throws
    /// <see cref="System.ObjectDisposedException"/> before the call when the handle is already
    /// closed. Without it, a raw <c>DangerousGetHandle()</c> extraction lets a concurrent
    /// <c>Dispose()</c> free the native storage while the callee is still dereferencing it, and
    /// hands an already-disposed argument to Swift instead of rejecting it (<c>GC.KeepAlive</c>
    /// cannot prevent either, since neither is a reachability problem). This is the same mechanism
    /// the ordinary method emitter uses — see <c>MethodSignature</c>'s <c>SafeHandle</c> parameter
    /// type and its <c>{name}.Payload</c> call argument — so both emitters lease one way.
    /// </summary>
    internal const string LeasedSafeHandleType = "global::System.Runtime.InteropServices.SafeHandle";

    /// <summary>
    /// The C# signatures (<see cref="BuildCSharpSignatureKey"/>) one emitted C# type already holds,
    /// each with the member that holds it, so a specialization that lands on a taken signature is
    /// reported against its holder instead of disappearing.
    /// </summary>
    internal sealed class CsmSignatureClaims
    {
        private readonly Dictionary<string, string> _holders = new(StringComparer.Ordinal);

        /// <summary>Records a signature a member outside this lane already declares.</summary>
        public void Seed(string key, string holder) => _holders.TryAdd(key, holder);

        /// <summary>
        /// Claims <paramref name="key"/> for <paramref name="holder"/>. False, with the member that
        /// holds it, when the signature is taken.
        /// </summary>
        public bool TryClaim(string key, string holder, out string existingHolder)
        {
            if (_holders.TryGetValue(key, out var held))
            {
                existingHolder = held;
                return false;
            }
            _holders[key] = holder;
            existingHolder = holder;
            return true;
        }
    }

    /// <summary>
    /// The projected C# signatures this lane has declared in one emitted C# type, shared by every
    /// specialized primary and every default-parameter overload built on one.
    ///
    /// A specialized primary drops each defaulted parameter, interior or trailing, so the shorter
    /// overloads built on it can land on its exact signature, or on another pairing's. A per-pairing
    /// set seeded from an assumed shape misses both cases. Instead each primary records the key it
    /// really declares, and the shorter overloads run only after every primary in the type has
    /// recorded its key. A primary therefore always wins against a shorter overload of the same
    /// signature, whatever the declaration order. The keys come from
    /// <see cref="DefaultParameterOverloadEmitter.GetProjectedOverloadKey"/>, the builder the
    /// overload emitter dedups with, so a primary and an overload of the same Swift call key alike.
    /// </summary>
    internal sealed class CsmOverloadLedger
    {
        public HashSet<string> Keys { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> Shapes { get; } = new(StringComparer.Ordinal);
        private readonly List<Action> _deferredOverloads = new();

        /// <summary>Records a primary's projected key and how many of its parameters a caller must supply.</summary>
        public void ReservePrimary(
            MethodDecl projectedDecl, ITypeDatabase typeDatabase, IReadOnlySet<string>? siblingMemberNames, string? nameOverride)
        {
            var key = DefaultParameterOverloadEmitter.GetProjectedOverloadKey(
                projectedDecl, typeDatabase, siblingMemberNames, nameOverride);
            Keys.Add(key);
            OverloadAmbiguityGuard.RecordReservation(
                Shapes, key, OverloadAmbiguityGuard.RequiredCountFor(projectedDecl, typeDatabase, key));
        }

        /// <summary>
        /// Records a primary by the key of the declaration it actually wrote. It declares no C#
        /// optional parameter, so a caller must supply every one.
        /// </summary>
        public void ReserveEmittedPrimary(string emittedKey)
        {
            Keys.Add(emittedKey);
            OverloadAmbiguityGuard.RecordReservation(
                Shapes, emittedKey, OverloadAmbiguityGuard.ParseKey(emittedKey, int.MaxValue).ParameterTypes.Count);
        }

        public void Defer(Action emitOverloads) => _deferredOverloads.Add(emitOverloads);

        /// <summary>An overload key with the spellings that do not change the C# type removed.</summary>
        public static string CanonicalSpelling(string key)
            => string.Concat(key.Replace("global::", "", StringComparison.Ordinal)
                .Where(c => !char.IsWhiteSpace(c)));

        /// <summary>Emits the queued default-parameter overloads, now that every primary is reserved.</summary>
        public void EmitDeferredOverloads()
        {
            foreach (var emit in _deferredOverloads)
                emit();
            _deferredOverloads.Clear();
        }
    }

    /// <summary>
    /// Returns the number of cartesian-product pairings that would be enumerated for
    /// <paramref name="specParams"/>, clamped to <see cref="long.MaxValue"/> on overflow.
    /// Used to short-circuit CSM-async emission for pathologically large products
    /// (e.g. methods with many generic params constrained to marker protocols whose
    /// ABI-discovered conformer count is large).
    /// </summary>
    internal static long ComputePairingCount(
        IReadOnlyList<ConcreteSpecializationEngine.SpecializableParam> specParams)
    {
        long total = 1;
        foreach (var p in specParams)
        {
            long n = p.Conformers.Count;
            if (n == 0) return 0;
            if (total > long.MaxValue / n) return long.MaxValue;
            total *= n;
        }
        return total;
    }

    /// <summary>
    /// Scans a type's methods for specializable protocol-constrained generics and emits
    /// concrete C# overloads for each known conformer.
    /// </summary>
    public static void EmitConcreteSpecializations(
        CSharpWriter csWriter,
        SwiftWriter swiftWriter,
        TypeDecl typeDecl,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext emissionContext,
        ConcreteSpecializationEngine engine,
        ILogger logger)
    {
        EmitConcreteSpecializationsCore(csWriter, swiftWriter, typeDecl, typeDatabase, emissionContext, engine, logger);
        // The type's members and specializations are all written now, so a generic member whose
        // same-named twin was refused as a collision can name the twin's specializations.
        GenericCollisionRemarks.Apply(csWriter, typeDecl, emissionContext);
    }

    private static void EmitConcreteSpecializationsCore(
        CSharpWriter csWriter,
        SwiftWriter swiftWriter,
        TypeDecl typeDecl,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext emissionContext,
        ConcreteSpecializationEngine engine,
        ILogger logger)
    {
        var specializableMethods = engine.FindSpecializableMethods(typeDecl);
        if (specializableMethods.Count == 0) return;

        var moduleName = typeDecl.SwiftTypeName.Module;
        var wrapperLibPath = typeDatabase.AsyncLibraryName ?? "libSwiftBindings";
        // Track emitted C# method signatures to prevent CS0111 duplicate member errors.
        // Sync path keeps its local dedup set; async path uses the shared
        // ModuleEmissionContext claim so it agrees with the Phase-4a predicate.
        var emittedSignatures = new CsmSignatureClaims();
        var overloadLedger = new CsmOverloadLedger();

        // Pre-seed with signatures of existing non-specialized methods on the type.
        // A CSM overload collides with a hand-written method when Swift has both
        // `func f(_ x: SQL)` (non-generic) AND `func f<T: P>(_ x: T)` (generic) and
        // SQL is a conformer of P. Without pre-seeding, the CSM emitter produces a
        // second `F(SQL)` overload triggering CS0111.
        var specializableMangledNames = new HashSet<string>(
            specializableMethods.Select(s => s.Method.MangledName), StringComparer.Ordinal);
        var seedSiblingMemberNames = NameProvider.BuildSiblingMemberNames(typeDecl, typeDatabase);
        foreach (var existing in typeDecl.Methods)
        {
            if (existing.IsAccessor || existing.IsConstructor) continue;
            if (existing.IsGeneric) continue;
            // A method that is not public in the interface is never emitted (MemberValidationPipeline
            // gates 1–2), so it holds no C# slot a specialization could collide with.
            if (existing.IsModuleInternal || existing.IsSpiProtected) continue;
            if (specializableMangledNames.Contains(existing.MangledName)) continue;
            // An async method emits as `{Name}Async(…, CancellationToken)`: a trailing parameter no
            // specialization in this set takes, so it holds none of their slots.
            if (existing.IsAsync) continue;
            // A sibling the overload resolver renames by its labels emits, trims included, under that
            // name, through the shared method name the specializations now take too.
            var existingCsName = NameProvider.GetPublicMethodName(
                PublicMethodNameContext.ForMethod(existing, seedSiblingMemberNames) with
                {
                    MethodName = OverloadNameDisambiguator.ForMethod(existing, typeDatabase).NameInput ?? existing.Name,
                });
            var existingHolder = SwiftOverloadCallPinning.Describe(existing);
            foreach (var existingSigKey in BuildCSharpSignatureKeysForNonGeneric(existingCsName, existing, typeDatabase))
                emittedSignatures.Seed(existingSigKey, existingHolder);
        }

        foreach (var spec in specializableMethods)
        {
            var method = spec.Method;

            // Each specialization is its own recovery unit (EmitSpecializationOwned): a wrapper that
            // fails to compile withdraws only that specialization on the retry, never the enclosing
            // type's surface (which recovery refuses to withdraw), never its siblings, and never the
            // generic method, whose own withdrawal leaves its sound specializations standing.
            var methodId = DeclIdFactory.ForMethod(method);

            // Accessors stay gated: they use different emission paths (property accessors).
            // Constructors likewise — Phase A only covers plain instance/static async methods.
            // Mutating methods are now supported for struct instance methods via
            // UnsafeMutableRawPointer self_ + pointee write-back after the call.
            if (method.IsAccessor) continue;

            // Throwing constructors flow through the same CanEmitConcreteOverloadForPairing /
            // ConstructorAdmissibility preflight as non-throwing ones — `throws` and `IsConstructor`
            // are orthogonal dimensions here. The Swift wrapper composes them (do/catch + errorOut
            // around a `try ParentType(...)` call, class `Unmanaged.passRetained` vs struct
            // `resultPtr.initializeMemory`), and the preflight already rejects the genuinely
            // unsafe inits (internal/unavailable, `_const`, unrepresentable parent pins). This is
            // the CryptoKit HPKE Sender/Recipient shape — every HPKE init is `init<…>(…) throws`.

            // Parent-generic specs are handled by EmitConcreteSpecializationsForGenericParent,
            // which wraps emission in a per-parent-conformer static extension class so the
            // receiver can close over the generic (e.g. `this GenericContainer<SongItem> self`).
            if (spec.SpecializableParams.Any(p => p.IsParentGeneric)) continue;

            // Verify xcframework mode
            if (!WrapperValidation.IsXCFrameworkMode(typeDatabase)) continue;

            if (spec.SpecializableParams.Count == 1)
            {
                var param = spec.SpecializableParams[0];
                foreach (var conformer in param.Conformers)
                {
                    var pairing = new[] { (param, conformer) };
                    EmitSpecializationOwned(csWriter, swiftWriter, method, methodId, pairing, specId =>
                    {
                        if (method.IsAsync)
                        {
                            if (TryEmitConcreteOverloadAsync(
                                csWriter, swiftWriter, method, typeDecl,
                                pairing,
                                moduleName, typeDatabase, emissionContext, logger, overloadLedger, surfaceOwner: specId))
                            {
                                ReportCollector.RecordMemberRecovered(methodId,
                                    $"{typeDecl.Name}.{method.Name}<{string.Join(", ", pairing.Select(p => p.Item2.CSharpType))}>");
                            }
                        }
                        else
                        {
                            TryEmitConcreteOverload(
                                csWriter, swiftWriter, method, typeDecl, pairing,
                                moduleName, wrapperLibPath, typeDatabase, emissionContext, emittedSignatures, overloadLedger, logger,
                                surfaceOwner: specId);
                        }
                    });
                }
            }
            else
            {
                var pairingCount = ComputePairingCount(spec.SpecializableParams);
                if (pairingCount > MaxCsmCartesianProductSize)
                {
                    logger.LogDebug(
                        "CSM: Skipping {Method} — cartesian product of conformer pairings ({Count}) exceeds cap ({Cap}).",
                        method.Name, pairingCount, MaxCsmCartesianProductSize);
                    continue;
                }

                // Multi-param cartesian product: enumerate all combinations of conformers,
                // filter pairs whose cross-parameter same-type constraints (e.g., S.Element == T)
                // are not satisfied. Only emit the surviving substitution pairs.
                foreach (var pairing in CartesianPairings(spec.SpecializableParams))
                {
                    if (!ConformerPairingSatisfiesCoupling(pairing))
                    {
                        logger.LogDebug(
                            "CSM: Skipping {Method} multi-param pairing — cross-param same-type constraint not satisfied.",
                            method.Name);
                        continue;
                    }

                    EmitSpecializationOwned(csWriter, swiftWriter, method, methodId, pairing, specId =>
                    {
                        if (method.IsAsync)
                        {
                            if (TryEmitConcreteOverloadAsync(
                                csWriter, swiftWriter, method, typeDecl,
                                pairing,
                                moduleName, typeDatabase, emissionContext, logger, overloadLedger, surfaceOwner: specId))
                            {
                                ReportCollector.RecordMemberRecovered(methodId,
                                    $"{typeDecl.Name}.{method.Name}<{string.Join(", ", pairing.Select(p => p.Item2.CSharpType))}>");
                            }
                        }
                        else
                        {
                            TryEmitConcreteOverload(
                                csWriter, swiftWriter, method, typeDecl, pairing,
                                moduleName, wrapperLibPath, typeDatabase, emissionContext, emittedSignatures, overloadLedger, logger,
                                surfaceOwner: specId);
                        }
                    });
                }
            }
        }

        // Every primary of the type has reserved its signature; the default-parameter overloads
        // built on them can now be deduped against all of them.
        overloadLedger.EmitDeferredOverloads();
    }

    /// <summary>
    /// The specialization key of a substitution: each generic parameter it closes and the conformer
    /// it closes it over, in declaration order. Stable across attempts, so a withdrawal recorded on
    /// one attempt finds the same specialization on the retry.
    /// </summary>
    internal static string SpecializationKey(
        IEnumerable<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)> pairing)
        => string.Join(",", pairing.Select(p => $"{p.Param.GenericParam.TypeName}={p.Conformer.SwiftQualifiedName}"));

    /// <summary>
    /// Emits one specialization of <paramref name="genericMember"/> as its own recovery unit. Its C#
    /// and Swift text and its wrapper symbol are owned by
    /// <see cref="DeclIdFactory.ForSpecialization"/> of the generic member's identity, so a wrapper
    /// that fails to compile withdraws only this specialization, and a specialization already
    /// withdrawn is refused with its own skip row and tombstone instead of disappearing.
    /// </summary>
    private static void EmitSpecializationOwned(
        CSharpWriter csWriter,
        SwiftWriter swiftWriter,
        BaseDecl genericMember,
        DeclId genericId,
        IReadOnlyList<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)> pairing,
        Action<DeclId> emit)
    {
        var specId = DeclIdFactory.ForSpecialization(genericId, SpecializationKey(pairing));
        var label = string.Join(", ", pairing.Select(p => p.Conformer.SwiftQualifiedName));
        if (EmissionSeam.TryDenySpecializationUpFront(specId, genericMember, label, csWriter))
            return;

        using var csScope = csWriter.BeginFragment(FragmentOwners.ForDeclId(specId));
        using var swiftScope = swiftWriter.BeginFragment(FragmentOwners.ForDeclId(specId, ArtifactRole.SwiftWrapper));
        emit(specId);
    }

    /// <summary>
    /// Enumerates the cartesian product of conformers across each specializable param,
    /// yielding one pairing per combination.
    /// </summary>
    private static IEnumerable<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[]>
        CartesianPairings(IReadOnlyList<ConcreteSpecializationEngine.SpecializableParam> specParams)
    {
        var indices = new int[specParams.Count];
        while (true)
        {
            var pairing = new (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[specParams.Count];
            for (int i = 0; i < specParams.Count; i++)
            {
                pairing[i] = (specParams[i], specParams[i].Conformers[indices[i]]);
            }
            yield return pairing;

            // Advance indices (odometer-style).
            int pos = specParams.Count - 1;
            while (pos >= 0)
            {
                indices[pos]++;
                if (indices[pos] < specParams[pos].Conformers.Count) break;
                indices[pos] = 0;
                pos--;
            }
            if (pos < 0) yield break;
        }
    }

    /// <summary>
    /// Checks cross-param same-type constraints (e.g., S.Element == T) captured on
    /// <see cref="ConcreteSpecializationEngine.SpecializableParam.CouplingConstraints"/>.
    /// Each coupling on S reads: "S.conformer.AssociatedTypes[AssocName] must equal the
    /// chosen conformer Swift type of OtherParamName." Concrete (non-coupling) assoc-type
    /// constraints are already validated at conformer-filter time in the engine.
    /// </summary>
    internal static bool ConformerPairingSatisfiesCoupling(
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing)
    {
        var paramTypeByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (p, c) in pairing)
        {
            paramTypeByName[p.GenericParam.TypeName] =
                ConcreteSpecializationEngine.NormalizeTypeForComparison(c.SwiftQualifiedName);
        }

        foreach (var (param, conformer) in pairing)
        {
            if (param.CouplingConstraints is null) continue;
            foreach (var (assocName, otherParamName) in param.CouplingConstraints)
            {
                var resolution = AssociatedTypePathResolver.Resolve(conformer, assocName);
                if (AssociatedTypePathResolver.DeferToCompiler(resolution, assocName)) continue;
                if (resolution.Kind != AssociatedTypePathResolver.ResolutionKind.Resolved) return false;
                var declared = resolution.TypeName!;
                if (!paramTypeByName.TryGetValue(otherParamName, out var otherConformerType))
                    return false;
                if (!string.Equals(declared, otherConformerType, StringComparison.Ordinal))
                    return false;
            }
        }

        return true;
    }

    private static bool TryEmitConcreteOverload(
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
        CsmOverloadLedger overloadLedger,
        ILogger logger,
        bool isExtension = false,
        DeclId? surfaceOwner = null,
        string? extensionClassName = null)
    {
        bool isConstructor = method.IsConstructor;
        bool isStatic = method.MethodType == MethodType.Static || isConstructor;
        bool isClass = parentTypeDecl is ClassDecl;

        // Build symbol name (concatenate conformer names across the pairing).
        var safeConformerName = string.Join(
            "_",
            pairing.Select(p => SanitizeTypeName(p.Conformer.SwiftQualifiedName)));

        // Shared preflight — rejects any pairing the Swift/C# emitters couldn't produce valid
        // code for. Single source of truth consulted here AND by IsCsmSyncEligibleForGenericParent,
        // so the sync suppression predicate cannot decide to skip the open-generic emission for
        // a method that this emitter will then silently drop.
        if (!CanEmitConcreteOverloadForPairing(method, parentTypeDecl, pairing, typeDatabase, out var rejectReason))
        {
            logger.LogDebug(
                "ConcreteSpecializationEmitter: Skipping {Method} for {Pairing} — {Reason}.",
                method.Name, safeConformerName, rejectReason);
            // A projection declined because its call would reach another declaration is a real
            // surface loss with nothing else to explain it, so it gets a report row.
            if (rejectReason?.StartsWith(AmbiguousSwiftCallRejectPrefix, StringComparison.Ordinal) == true)
            {
                var winner = PlanCsmSyncCall(method, pairing, typeDatabase).WinningSibling;
                logger.LogInformation(
                    "Declining the concrete specialization of '{Type}.{Method}' for {Pairing}: the specialized call " +
                    "omits defaulted arguments, Swift would resolve it to the same-named '{Sibling}', and no omitted " +
                    "default can be spelled out to keep it on this declaration.",
                    parentTypeDecl.Name, SwiftOverloadCallPinning.Describe(method), safeConformerName, winner);
                emissionContext.TryRecordSuppressedAmbiguousOverload(
                    $"{parentTypeDecl.Name}.{SwiftOverloadCallPinning.Describe(method)} specialized for {safeConformerName}",
                    $"Swift {winner}",
                    candidateWasFuller: false);
                // The skip report is what a consumer and the skip gates read, so the refusal gets a
                // row there too. It is keyed on the specialization: the generic member usually holds
                // a row of its own (an open-generic constructor C# cannot declare), and each refused
                // pairing is a member the consumer would otherwise have had.
                ReportCollector.RecordMemberSkipped(
                    surfaceOwner ?? DeclIdFactory.ForSpecialization(DeclIdFactory.ForMethod(method), SpecializationKey(pairing)),
                    parentTypeDecl,
                    SkipReason.AmbiguousSwiftOverloadCall,
                    $"The specialization for {string.Join(", ", pairing.Select(p => p.Conformer.SwiftQualifiedName))} " +
                    $"leaves defaulted arguments out, and without them the call to '{SwiftOverloadCallPinning.Describe(method)}' " +
                    $"can resolve to '{winner}' instead.");
            }
            // A conformer the specialization cannot render is a member the consumer would otherwise
            // have had, so it too gets a row, keyed on the specialization like the one above.
            else if (FindStructuralConformerRefusal(pairing, typeDatabase) is { } structural)
            {
                ReportCollector.RecordMemberSkipped(
                    surfaceOwner ?? DeclIdFactory.ForSpecialization(DeclIdFactory.ForMethod(method), SpecializationKey(pairing)),
                    parentTypeDecl,
                    structural.Reason,
                    $"No concrete specialization for {string.Join(", ", pairing.Select(p => p.Conformer.SwiftQualifiedName))}: {structural.Details}.");
            }
            return false;
        }

        var methodName = isConstructor ? "init" : method.Name;
        // AF13: the disambiguating hash base is the symbol the method's *own* main emission
        // settled on (constructor-wrapper promotion etc.), recovered from the emission-scoped
        // side table the base handler populated when it emitted this type's methods. Historically
        // this read `method.MangledName` after that emission mutated it in place; the side table
        // preserves the exact promoted (or, when un-promoted, silgen) value without mutation.
        var hashInput = emissionContext.GetMethodEmissionSymbolOrMangled(method)
            + string.Concat(pairing.Select(p => "|" + p.Conformer.SwiftQualifiedName));
        var mangledHash = EmitterUtility.DeterministicHash8(hashInput);
        var cdeclSymbol = $"SBW_CSM_{moduleName}_{parentTypeDecl.Name}_{safeConformerName}_{methodName}_{mangledHash}";

        // Recompute return-type classification for the rest of this method — preflight proved it
        // won't trigger a skip, but we still need these flags to drive Swift/C# emission below.
        var returnTypeSpec = method.CSSignature.First().SwiftTypeSpec;
        bool isVoidReturn = returnTypeSpec.IsEmptyTuple;
        ConcreteSpecializationEngine.ConcreteConformer? genericReturnConformer = null;
        bool returnsGenericParam = !isVoidReturn &&
            TryMatchGenericParam(returnTypeSpec, pairing, method, out _, out genericReturnConformer);
        bool isStringReturn = !isVoidReturn && !returnsGenericParam && WitnessDispatchEmitter.IsStringType(returnTypeSpec);
        if (returnsGenericParam && IsStdlibStringConformer(genericReturnConformer))
        {
            returnsGenericParam = false;
            isStringReturn = true;
        }

        if (isConstructor)
        {
            returnsGenericParam = false;
            isStringReturn = false;
            isVoidReturn = false; // Constructor returns self
        }

        ExistentialArrayReturn? existentialArrayReturn = null;
        if (!isVoidReturn && !isConstructor && !returnsGenericParam && !isStringReturn)
        {
            var substitutedReturn = SubstituteSelfAndPairingGenericsInTypeSpec(returnTypeSpec, parentTypeDecl, pairing, method);
            if (!TryResolveExistentialArrayReturn(substitutedReturn, parentTypeDecl, moduleName, typeDatabase, emissionContext, out existentialArrayReturn))
            {
                logger.LogDebug(
                    "ConcreteSpecializationEmitter: Skipping {Method} for {Pairing} — its array-of-existentials result names a proxy this module does not emit, or an @objc protocol existential no array element carrier reads.",
                    method.Name, safeConformerName);
                return false;
            }
        }

        // C# signature dedup runs BEFORE registry registration so a duplicate
        // visible signature does not leak its cdeclSymbol into ModuleEmissionContext;
        // the wrapper-symbol contract gate must only see symbols whose Swift wrapper
        // actually emitted.
        // In a label-only sibling family that reaches this lane (see the sibling-collision gate in
        // CanEmitConcreteOverloadForPairing) the first-declared member keeps the Swift name and
        // later ones emit under label- or type-derived names; everything else keeps the Swift
        // name. The preflight already refused a member no name separates. Constructors are named the
        // same way through their factory family (ResolveCsmConstructorFactoryName).
        // A conformer the kept parameters cannot show (the generic appears only in the result or in
        // a defaulted metatype) names the member instead, see HiddenConformerNameSuffix.
        var csmNameInput = isConstructor
            ? method.Name
            : ResolveCsmMethodNameInput(method, parentTypeDecl, pairing, typeDatabase) ?? method.Name;
        var hiddenConformerSuffix = isConstructor ? "" : HiddenConformerNameSuffix(method, pairing, typeDatabase);
        var naturalCsMethodName = NameProvider.ToPascalCase(csmNameInput);
        if (hiddenConformerSuffix.Length > 0)
            csmNameInput = naturalCsMethodName + hiddenConformerSuffix;
        var csMethodName = isConstructor
            ? ResolveCsmConstructorFactoryName(method, parentTypeDecl, pairing, typeDatabase) ?? BuildFactoryConstructorName(pairing)
            : NameProvider.ToPascalCase(csmNameInput);
        // Emitted into the parent's own body, the member shares it with the parent's properties and
        // nested types, so it moves off one it would collide with, as the open-generic member does.
        IReadOnlySet<string>? siblingMemberNames = null;
        if (!isExtension)
            siblingMemberNames = NameProvider.BuildSiblingMemberNames(parentTypeDecl, typeDatabase);
        // A method takes the shared method name (CsmMethodNames), the one its default-parameter
        // overloads and the open-generic member already take; a name that changed keeps its former
        // spelling as an obsolete forwarder. A closed property getter is a property, not a method,
        // and keeps the property's name.
        string? legacyCsMethodName = null;
        if (!isConstructor && !method.IsExtensionPropertyGetter)
        {
            var ownName = csMethodName;
            (csMethodName, legacyCsMethodName) = CsmMethodNames(
                method, parentTypeDecl, csmNameInput, siblingMemberNames, isExtension, pairing, typeDatabase);
            // The name it moves to can be another generic method's own (`render(_:)` beside a `render`
            // property moves to `RenderMethod`, which `renderMethod(_:)` specializes under). That
            // signature is the other member's, so this specialization is withheld with a row naming it
            // rather than taking it from whichever of the two the walk reaches first.
            if (!string.Equals(ownName, csMethodName, StringComparison.Ordinal)
                && FindSiblingSpecializationNamed(csMethodName, method, parentTypeDecl, pairing, typeDatabase) is { } owner)
            {
                ReportCollector.RecordMemberSkipped(
                    surfaceOwner ?? DeclIdFactory.ForSpecialization(DeclIdFactory.ForMethod(method), SpecializationKey(pairing)),
                    parentTypeDecl,
                    SkipReason.DuplicateSignature,
                    $"No concrete specialization of '{SwiftOverloadCallPinning.Describe(method)}' for "
                    + $"{string.Join(", ", pairing.Select(p => p.Conformer.SwiftQualifiedName))}: "
                    + (siblingMemberNames?.Contains(ownName) == true
                        ? $"'{ownName}' is a property or nested type of {parentTypeDecl.Name}"
                        : string.Equals(ownName, NameProvider.GetEnclosingTypeCollisionName(parentTypeDecl), StringComparison.Ordinal)
                            ? $"'{ownName}' is the name of {parentTypeDecl.Name} itself"
                            : $"the shared method name of '{ownName}' is '{csMethodName}'")
                    + $", and the name it would move to, '{csMethodName}', is the one "
                    + $"'{SwiftOverloadCallPinning.Describe(owner)}' specializes under with the same parameters.");
                return false;
            }
        }
        var sigKey = BuildCSharpSignatureKey(csMethodName, method, pairing, typeDatabase);
        var claimed = emittedSignatures.TryClaim(sigKey, DescribeCsmSpecialization(method, pairing), out var signatureHolder);
        if (!claimed && legacyCsMethodName != null
            && emittedSignatures.TryClaim(BuildCSharpSignatureKey(legacyCsMethodName, method, pairing, typeDatabase),
                DescribeCsmSpecialization(method, pairing), out _))
        {
            // A member of the parent already declares the shared name with these parameters (a
            // non-generic overload `dispose(with: X)` emits `DisposeSwift(X)`), so the specialization
            // keeps the name it had, as a method yielding a shared name does (CsmMethodName).
            csMethodName = legacyCsMethodName;
            legacyCsMethodName = null;
            sigKey = BuildCSharpSignatureKey(csMethodName, method, pairing, typeDatabase);
            claimed = true;
        }
        if (!claimed)
        {
            RecordDuplicateSpecializationSignature(
                method, parentTypeDecl, pairing, surfaceOwner,
                FormatSignatureKey(sigKey), signatureHolder, logger);
            return false;
        }
        // The forwarder declares the former name with these parameters; another member that already
        // declares that signature keeps it, and this specialization then has no forwarder.
        if (legacyCsMethodName != null
            && !emittedSignatures.TryClaim(BuildCSharpSignatureKey(legacyCsMethodName, method, pairing, typeDatabase),
                DescribeCsmSpecialization(method, pairing) + " (former name)", out _))
            legacyCsMethodName = null;
        if (hiddenConformerSuffix.Length > 0)
        {
            ReportCollector.RecordOverloadRenamed(
                parentTypeDecl.Name,
                DescribeCsmSpecialization(method, pairing),
                naturalCsMethodName,
                csMethodName,
                nameof(OverloadNameOutcome.TypeDerived));
        }
        if (isConstructor && !string.Equals(csMethodName, BuildFactoryConstructorName(pairing), StringComparison.Ordinal))
        {
            ReportCollector.RecordOverloadRenamed(
                parentTypeDecl.Name,
                DescribeCsmConstructor(method, pairing),
                BuildFactoryConstructorName(pairing),
                csMethodName,
                nameof(OverloadNameOutcome.LabelDerived));
        }

        // Registry guard — catches different pairings producing the same cdeclSymbol.
        // The `SBW_CSM_` prefix is a dedicated namespace for per-conformer specialization
        // wrappers; no other emitter produces an `SBW_CSM_` symbol. Per-kind method
        // bucket is collision-safe.
        // A specialization registers under its own identity (a synthesized property getter under its
        // property's), the unit its fragments and denial use, so a symbol-anchored diagnostic
        // withdraws the same unit an interval hit does.
        if (!emissionContext.TryAddMethodWrapperSymbol(cdeclSymbol, surfaceOwner ?? DeclIdFactory.ForMethod(method)))
            return false;

        // Merge availability (method + parent + all conformers) once — both Swift and C#
        // sides need the same floor so generated code and callers agree.
        var mergedAvailability = WrapperEmitterHelpers.MergeAvailability(method.AvailabilityAnnotations, parentTypeDecl);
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

        // --- Emit Swift @_cdecl wrapper ---
        EmitSwiftWrapper(
            swiftWriter, method, parentTypeDecl, pairing,
            cdeclSymbol, moduleName, isClass, isConstructor, typeDatabase, emissionContext,
            mergedAvailability);

        // --- Emit C# method ---
        var emittedPrimaryKey = EmitCSharpMethod(
            csWriter, method, csMethodName, parentTypeDecl, pairing,
            cdeclSymbol, moduleName, wrapperLibPath, isConstructor, isStatic, isClass,
            isVoidReturn, isStringReturn, returnsGenericParam, typeDatabase,
            emissionContext, mergedAvailability, isExtension, existentialArrayReturn, extensionClassName,
            legacyCsMethodName);
        if (emittedPrimaryKey != null)
            overloadLedger.ReserveEmittedPrimary(emittedPrimaryKey);

        // Wire DefaultParameterOverloadEmitter so per-conformer specialized methods get
        // shorter overloads for their defaulted params (the StoreKit
        // `purchase(confirmIn:options: = [])` shape, but on the sync side). The primary above
        // omits every defaulted parameter and lets Swift fill it; the overloads expose the ones
        // a caller may want to pass. The primary's own declaration is reserved in the type's ledger
        // above, and the overloads are emitted once every primary is reserved, so none of them can
        // re-declare a primary.
        // Constructors are out of scope for this wiring — sync CSM constructors take a
        // bespoke `From{Conformer}(…)` factory shape that the standard overload emitter
        // doesn't model. Generic constructors with collection-typed defaults (e.g.
        // `init<S: P>(..., options: Set<Int> = [], tag: Int = 1)`) therefore only get the
        // CSM factory shape that auto-fills every default; intermediate factory overloads
        // exposing `options` while letting Swift fill `tag` are not currently emitted.
        // Tracked alongside option (a) in the gap-doc.
        if (!isConstructor)
        {
            QueueCsmSyncDefaultOverloads(
                csWriter, swiftWriter, method, parentTypeDecl, pairing,
                cdeclSymbol, emittedPrimaryKey, typeDatabase, emissionContext, mergedAvailability, overloadLedger, logger,
                disambiguatedNameInput: string.Equals(csmNameInput, method.Name, StringComparison.Ordinal)
                    ? null
                    : csmNameInput,
                siblingMemberNames);
        }

        // Emission fact: this closed member recovers the open-generic declaration the member pipeline
        // skipped. Keyed on that declaration's identity, so the row of a same-named overload that
        // never specialized (a different parameter shape, a refused conformer set) stays a loss.
        // A synthesized property getter stands for its property, which its own arm records.
        if (!method.IsExtensionPropertyGetter)
        {
            // Spelled as the member a consumer reaches: on a closed generic parent the closed
            // receiver and the Swift name (each closed receiver once, however many method-own
            // pairings emitted on it), otherwise the parent and the C# name it emitted under.
            var parentTuple = pairing.Where(p => p.Param.IsParentGeneric).ToArray();
            ReportCollector.RecordMemberRecovered(
                DeclIdFactory.ForMethod(method),
                parentTuple.Length > 0
                    ? $"{SpellClosedReceiver(parentTypeDecl, parentTuple)}.{method.Name}"
                    : $"{parentTypeDecl.Name}.{csMethodName}");
        }

        logger.LogInformation(
            "Emitted concrete specialization: {Type}.{Method}<{Pairing}>",
            parentTypeDecl.Name, method.Name, safeConformerName);

        return true;
    }

    /// <summary>
    /// The C# name of a concrete method specialization: the shared public-method name
    /// (<see cref="NameProvider.GetPublicMethodName(in PublicMethodNameContext)"/> over
    /// <see cref="PublicMethodNameContext.ForMethod"/>) of <paramref name="nameInput"/>, the Swift name
    /// or the family's label- or type-derived name. It is the name the open-generic member and the
    /// specialization's own default-parameter overloads take: a zero-argument noun that returns a value
    /// takes <c>Get</c>, <c>Dispose</c> becomes <c>DisposeSwift</c>, and in the parent's own body
    /// (<paramref name="siblingMemberNames"/>) it moves off a property or nested type (CS0102) or the
    /// parent's own name (CS0542). <c>LegacyName</c> is the name the specialization emitted under before
    /// (its PascalCase spelling, moved off the parent's members the same way), when that differs and
    /// stays the specialization's to keep as an obsolete forwarder; null otherwise.
    /// </summary>
    internal static (string Name, string? LegacyName) CsmMethodNames(
        MethodDecl method, TypeDecl parentTypeDecl, string nameInput, IReadOnlySet<string>? siblingMemberNames, bool isExtension,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[]? pairing = null,
        ITypeDatabase? typeDatabase = null)
    {
        var name = CsmMethodName(method, parentTypeDecl, nameInput, siblingMemberNames, isExtension, out var legacy);
        return (name, legacy != null
            && !LegacyNameHeldByAnotherMember(method, parentTypeDecl, legacy, siblingMemberNames, pairing, typeDatabase, isExtension)
            ? legacy : null);
    }

    /// <summary>
    /// The C# name a concrete method specialization declares (<see cref="CsmMethodNames"/>), with
    /// <paramref name="formerName"/> set to the name it emitted under before when that differs. A
    /// method of the parent spelled the shared name itself, with a parameter count this one can
    /// share, keeps that name, and this one keeps the name it had, as the constrained-extension
    /// emitter's <c>AssignMethodNames</c> does.
    /// </summary>
    private static string CsmMethodName(
        MethodDecl method, TypeDecl parentTypeDecl, string nameInput, IReadOnlySet<string>? siblingMemberNames, bool isExtension,
        out string? formerName)
    {
        var own = NameProvider.ToPascalCase(nameInput);
        var legacy = isExtension || siblingMemberNames is null
            ? own
            : AvoidParentMemberNames(own, method, parentTypeDecl, siblingMemberNames);
        var shared = NameProvider.GetPublicMethodName(
            PublicMethodNameContext.ForMethod(method, siblingMemberNames) with { MethodName = nameInput });
        formerName = null;
        if (string.Equals(shared, legacy, StringComparison.Ordinal))
            return shared;
        foreach (var other in parentTypeDecl.Methods)
        {
            if (ReferenceEquals(other, method) || other.IsConstructor || other.IsAccessor || other.IsSubscriptAccessor || other.IsAsync)
                continue;
            // A method that is not public in the interface is never emitted, so it holds no name.
            if (other.IsSpiProtected || other.IsModuleInternal)
                continue;
            if (string.Equals(NameProvider.ToPascalCase(other.Name), shared, StringComparison.Ordinal) && ParameterCountsOverlap(method, other))
                return legacy;
        }
        formerName = legacy;
        return shared;
    }

    /// <summary>
    /// Whether two methods can be declared with the same number of C# parameters: their ranges, from
    /// the parameters without a default to all of them, meet. Two members whose ranges do not meet
    /// can never declare one signature.
    /// </summary>
    internal static bool ParameterCountsOverlap(MethodDecl a, MethodDecl b)
    {
        static (int Required, int All) Range(MethodDecl m)
            => (m.CSSignature.Skip(1).Count(p => !p.HasDefaultArg), m.CSSignature.Count - 1);
        var (aRequired, aAll) = Range(a);
        var (bRequired, bAll) = Range(b);
        return Math.Max(aRequired, bRequired) <= Math.Min(aAll, bAll);
    }

    /// <summary>
    /// Whether a declaration other than <paramref name="method"/> owns <paramref name="legacyName"/>:
    /// a property or nested type of the parent spelled that way (<paramref name="siblingMemberNames"/>),
    /// or another method that can be declared with this method's parameter count and emits under that
    /// name. A specialization's former name is a courtesy and never takes a name and signature from a
    /// member a Swift declaration owns; an overload of another parameter count (<c>font()</c> beside
    /// <c>font(present:)</c>) cannot collide with it and declared that name beside it before. Given
    /// the <paramref name="pairing"/>, a generic sibling specialized for the same conformers is judged
    /// by the name it really declares for them (its overload family's name, <see cref="CsmMethodName"/>)
    /// and the parameters it closes to: <c>dispose(from:)</c> beside <c>dispose(by:)</c> declares
    /// <c>DisposeFrom</c>, not <c>Dispose</c>. A non-generic method is judged by the shared method name
    /// it declares (its exact signatures are also claimed up front, so the forwarder's own claim
    /// refuses them); any other method by its PascalCase spelling and its shared method name.
    /// </summary>
    internal static bool LegacyNameHeldByAnotherMember(
        MethodDecl method, TypeDecl parentTypeDecl, string legacyName, IReadOnlySet<string>? siblingMemberNames,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[]? pairing = null,
        ITypeDatabase? typeDatabase = null,
        bool isExtension = false)
    {
        if (siblingMemberNames?.Contains(legacyName) == true)
            return true;
        foreach (var other in parentTypeDecl.Methods)
        {
            if (ReferenceEquals(other, method) || other.IsConstructor || other.IsAccessor || other.IsSubscriptAccessor
                || other.IsSpiProtected || other.IsModuleInternal)
                continue;
            if (!ParameterCountsOverlap(method, other))
                continue;
            var sharedName = NameProvider.GetPublicMethodName(PublicMethodNameContext.ForMethod(other, siblingMemberNames) with
            {
                MethodName = (typeDatabase is null ? null : OverloadNameDisambiguator.ForMethod(other, typeDatabase).NameInput) ?? other.Name,
            });
            // A non-generic method declares its shared method name, which the up-front seed has
            // already claimed with its exact parameters: `dispose(with:)` declares `DisposeSwift`.
            if (!other.IsAsync && other.GenericParameters.Count == 0)
            {
                if (string.Equals(sharedName, legacyName, StringComparison.Ordinal))
                    return true;
                continue;
            }
            // An async method declares `{Name}Async` with a trailing CancellationToken no synchronous
            // member takes, so it holds only an async specialization's former name, and only the
            // shared async name it emits under. Two former names that meet are kept apart by the
            // async lane's signature claim (TryCommitCsmAsyncSignature): the first keeps it.
            if (other.IsAsync)
            {
                if (method.IsAsync && string.Equals(sharedName, legacyName, StringComparison.Ordinal))
                    return true;
                continue;
            }
            if (!string.Equals(NameProvider.ToPascalCase(other.Name), legacyName, StringComparison.Ordinal)
                && !string.Equals(sharedName, legacyName, StringComparison.Ordinal))
                continue;
            if (pairing is null || typeDatabase is null
                || SiblingSpecializationDeclares(other, legacyName, method, parentTypeDecl, pairing, typeDatabase, siblingMemberNames, isExtension))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Whether the specialization the emission walk writes for generic sibling
    /// <paramref name="other"/> with <paramref name="method"/>'s conformers declares
    /// <paramref name="name"/> with the parameters <paramref name="method"/>'s forwarder would. False
    /// when the walk writes none: discovery did not specialize the sibling for these conformers, or
    /// the coupling check or the preflight refuses the pairing (its open-generic member and its
    /// specializations for other conformers declare other signatures).
    /// </summary>
    private static bool SiblingSpecializationDeclares(
        MethodDecl other, string name, MethodDecl method, TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase, IReadOnlySet<string>? siblingMemberNames, bool isExtension)
    {
        var otherPairing = RebindPairingToSibling(other, pairing, ConcreteSpecializationEngine.PublishedDiscovery(parentTypeDecl));
        if (otherPairing is null
            || !ConformerPairingSatisfiesCoupling(otherPairing)
            || !CanEmitConcreteOverloadForPairing(other, parentTypeDecl, otherPairing, typeDatabase, out _))
            return false;
        var otherInput = ResolveCsmMethodNameInput(other, parentTypeDecl, otherPairing, typeDatabase) ?? other.Name;
        var suffix = HiddenConformerNameSuffix(other, otherPairing, typeDatabase);
        if (suffix.Length > 0)
            otherInput = NameProvider.ToPascalCase(otherInput) + suffix;
        return string.Equals(CsmMethodName(other, parentTypeDecl, otherInput, siblingMemberNames, isExtension, out _), name, StringComparison.Ordinal)
            && string.Equals(BuildCSharpSignatureKey(name, other, otherPairing, typeDatabase),
                BuildCSharpSignatureKey(name, method, pairing, typeDatabase), StringComparison.Ordinal);
    }

    /// <summary>
    /// Moves a specialization's own PascalCase name off a property, nested type or the parent's own
    /// name: the name a specialization declared in its parent's own body emitted under before it took
    /// the shared method name (<see cref="CsmMethodNames"/>), kept for its obsolete forwarder.
    /// </summary>
    internal static string AvoidParentMemberNames(
        string csMethodName, MethodDecl method, TypeDecl parentTypeDecl, IReadOnlySet<string> siblingMemberNames)
    {
        if (siblingMemberNames.Contains(csMethodName))
            csMethodName = NameCollisionPolicy.ResolveMethodCollisionName(csMethodName, MethodEnvironment.IsSelfReturningMethod(method));
        if (string.Equals(csMethodName, NameProvider.GetEnclosingTypeCollisionName(parentTypeDecl), StringComparison.Ordinal))
            csMethodName = NameCollisionPolicy.ResolveGetPrefixedName(csMethodName);
        return csMethodName;
    }

    /// <summary>
    /// The synchronous generic sibling of <paramref name="method"/> whose own specialization for the
    /// same conformers emits as <paramref name="csMethodName"/> with the parameters
    /// <paramref name="method"/>'s does, or null. Static and instance members count alike (C# does
    /// not overload on either), and a sibling counts only where the emission walk really emits that
    /// specialization: discovery specialized it with these conformers and the coupling check and the
    /// full preflight, its own sibling-family check included, admit the pairing.
    /// </summary>
    private static MethodDecl? FindSiblingSpecializationNamed(
        string csMethodName,
        MethodDecl method,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase)
    {
        var key = BuildCSharpSignatureKey(csMethodName, method, pairing, typeDatabase);
        var discovery = ConcreteSpecializationEngine.PublishedDiscovery(parentTypeDecl);
        foreach (var other in parentTypeDecl.Methods)
        {
            if (ReferenceEquals(other, method)) continue;
            if (other.IsConstructor || other.IsAccessor || other.IsSubscriptAccessor || other.IsAsync) continue;
            if (other.GenericParameters.Count == 0) continue;
            if (!string.Equals(NameProvider.ToPascalCase(other.Name), csMethodName, StringComparison.Ordinal)) continue;
            if (!string.Equals(BuildCSharpSignatureKey(csMethodName, other, pairing, typeDatabase), key, StringComparison.Ordinal)) continue;
            var otherPairing = RebindPairingToSibling(other, pairing, discovery);
            if (otherPairing is null
                || !ConformerPairingSatisfiesCoupling(otherPairing)
                || !CanEmitConcreteOverloadForPairing(other, parentTypeDecl, otherPairing, typeDatabase, out _))
                continue;
            return other;
        }
        return null;
    }

    /// <summary>
    /// Queues the default-parameter overloads built on a CSM-sync primary in
    /// <paramref name="overloadLedger"/>.
    /// Substitutes the pairing's generic params into the original method's CSSignature
    /// (mirroring CSM-async <c>TryBuildEmissionPlan</c>) and clears the GenericParameters
    /// list so the trim emitter's <c>methodDecl.IsGeneric</c> bail no longer fires.
    /// <paramref name="emittedPrimaryKey"/> is the key of the declaration the primary wrote (null
    /// when it wrote none); the caller has already reserved it.
    /// </summary>
    private static void QueueCsmSyncDefaultOverloads(
        CSharpWriter csWriter,
        SwiftWriter swiftWriter,
        MethodDecl method,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        string cdeclSymbol,
        string? emittedPrimaryKey,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext emissionContext,
        IReadOnlyList<AvailabilityAnnotation>? mergedAvailability,
        CsmOverloadLedger overloadLedger,
        ILogger logger,
        string? disambiguatedNameInput,
        IReadOnlySet<string>? siblingMemberNames)
    {
        // Build conformer TypeSpecs for substitution. Mirrors IsEmittableAsyncPairing's
        // preparation step in the async path.
        var conformerTypeSpecs = new NamedTypeSpec[pairing.Length];
        for (int i = 0; i < pairing.Length; i++)
        {
            if (!TryBuildConformerTypeSpec(pairing[i].Conformer, out conformerTypeSpecs[i]))
            {
                logger.LogDebug(
                    "CSM-sync trim: Skipping {Method} — could not build conformer TypeSpec for {Conformer}.",
                    method.Name, pairing[i].Conformer.SwiftQualifiedName);
                return;
            }
        }

        // Substitute generic params sequentially, same approach as async TryBuildEmissionPlan.
        // Bail on any unresolved associated-type reference so we never emit a trim shim
        // whose Swift body would reference a placeholder type.
        var substitutedSignature = new List<ArgumentDecl>(method.CSSignature);
        var declaredNames = DeclaredGenericNames(pairing, method);
        for (int i = 0; i < pairing.Length; i++)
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
                    logger.LogDebug(
                        "CSM-sync trim: Skipping {Method}+{Conformer} — substitution failed (unresolved associated type).",
                        method.Name, pairing[i].Conformer.SwiftQualifiedName);
                    return;
                }

                substitutedSignature[j] = arg with
                {
                    SwiftTypeSpec = substituted,
                    IsGeneric = arg.IsGeneric && ReferenceEquals(substituted, arg.SwiftTypeSpec) ? arg.IsGeneric : false,
                };
            }
        }

        // Synthesize a non-generic MethodDecl with substituted CSSignature. The trim
        // emitter checks methodDecl.IsGeneric (==> GenericParameters.Count > 0) and
        // bails on generic methods, so clearing the list re-enables emission. Default
        // arg flags ride through unchanged on each ArgumentDecl.
        //
        // MangledName is set to the per-conformer cdeclSymbol so DefaultParameterOverloadEmitter
        // .BuildWrapperSymbol's DeterministicHash8(methodDecl.MangledName) produces a unique
        // DBW_ symbol per conformer pairing — without this, sibling conformer iterations
        // would all hash the original generic method's mangled name and collide on the
        // same `DBW_{TypeName}_{MethodName}_{hash}_{trim}` symbol in the wrapper dylib.
        var synthesized = method with
        {
            MangledName = cdeclSymbol,
            SpecializedFrom = method.SpecializedFrom ?? method,
            GenericParameters = new List<GenericArgumentDecl>(),
            CSSignature = substitutedSignature,
            RawGenericSig = null,
            AvailabilityAnnotations = mergedAvailability is null
                ? null
                : new List<AvailabilityAnnotation>(mergedAvailability),
            WasEmitted = false,
        };

        // The overloads are keyed by the ordinary projection, which can spell a type the primary
        // declares differently (a `global::` qualifier, spacing). When the projection of the
        // primary's own parameter list (EmitCSharpMethod omits every defaulted parameter; debug
        // parameters such as #file are defaulted too, and the key builder skips them) names the
        // same declaration, reserve that spelling too. When it names a different one (an array
        // conformer is SwiftArray<T> in the primary but IEnumerable<T> when projected), the
        // overload with that signature is a distinct member and stays unreserved.
        if (emittedPrimaryKey != null)
        {
            var omittedByPrimary = new List<int>();
            for (int i = 1; i < synthesized.CSSignature.Count; i++)
            {
                // Read off the generic declaration: the synthesized one has the pairing substituted.
                if (IsOmittedDefault(method.CSSignature[i], pairing, method))
                    omittedByPrimary.Add(i - 1);
            }
            var projectedPrimaryKey = DefaultParameterOverloadEmitter.GetProjectedOverloadKey(
                DefaultParameterOverloadEmitter.BuildOverloadDeclDropping(cdeclSymbol, synthesized, omittedByPrimary),
                typeDatabase, siblingMemberNames, nameOverride: disambiguatedNameInput);
            if (string.Equals(CsmOverloadLedger.CanonicalSpelling(projectedPrimaryKey),
                    CsmOverloadLedger.CanonicalSpelling(emittedPrimaryKey), StringComparison.Ordinal))
                overloadLedger.ReserveEmittedPrimary(projectedPrimaryKey);
        }

        // With no trailing default the only overload the trim emitter could add is the one that
        // omits every default, which is the primary itself.
        if (DefaultParameterOverloadEmitter.CountTrailingDefaults(synthesized) == 0)
            return;

        // The trims share the primary's body, so they move off the same sibling members it did.
        var trimEnv = new MethodEnvironment(synthesized, typeDatabase, siblingMemberNames);
        trimEnv.EmissionContext = emissionContext;
        // A primary emitted under a content-derived name carries it to every trimmed overload.
        trimEnv.DisambiguatedNameInput = disambiguatedNameInput;
        trimEnv.EmittedProjectedSignatures = overloadLedger.Keys;
        trimEnv.ReservedOverloadShapes = overloadLedger.Shapes;
        // The primary declares no inline `= value` tail, even for C#-mappable defaults.
        trimEnv.PrimaryOmitsDefaultedParameters = true;

        overloadLedger.Defer(() => DefaultParameterOverloadEmitter.TryEmitOverloads(
            csWriter, swiftWriter, trimEnv, logger, emissionContext));
    }

    /// <summary>
    /// Whether the C# side of a specialization leaves <paramref name="arg"/> out for Swift to fill
    /// its default. A parameter the pairing specializes never is, even when the declaration gives it
    /// a default (<c>format: some P = .debug()</c>): the specialization exists to pass that conformer,
    /// and its Swift wrapper receives it as an argument. Every C# site that walks the parameters in
    /// step with the wrapper's must ask this, not <see cref="ArgumentDecl.HasDefaultArg"/>.
    /// </summary>
    private static bool IsOmittedDefault(
        ArgumentDecl arg,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        MethodDecl method) =>
        arg.HasDefaultArg && !TryMatchGenericParam(arg.SwiftTypeSpec, pairing, method, out _, out _);

    /// <summary>
    /// Walks the pairing and returns the first (param, conformer) whose generic-param
    /// name matches <paramref name="typeSpec"/>. Prefers exact-name match; only falls back
    /// to the alternate-depth twin when no exact match exists. This ordering matters when
    /// a parent-generic + method-generic pairing contains names that are each other's
    /// alt-depth twin (e.g. parent T=τ_0_0, method D=τ_1_0) — without the preference,
    /// a method arg typed τ_1_0 would spuriously match the parent T via its alt-twin.
    /// </summary>
    private static bool TryMatchGenericParam(
        TypeSpec typeSpec,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        MethodDecl method,
        out ConcreteSpecializationEngine.SpecializableParam? matchedParam,
        out ConcreteSpecializationEngine.ConcreteConformer? matchedConformer)
    {
        foreach (var entry in pairing)
        {
            if (IsGenericParamType(typeSpec, entry.Param.GenericParam.TypeName))
            {
                matchedParam = entry.Param;
                matchedConformer = entry.Conformer;
                return true;
            }
        }
        var declaredNames = DeclaredGenericNames(pairing, method);
        foreach (var entry in pairing)
        {
            var alt = GetAlternateDepthName(entry.Param.GenericParam.TypeName, declaredNames);
            if (alt != entry.Param.GenericParam.TypeName && IsGenericParamType(typeSpec, alt))
            {
                matchedParam = entry.Param;
                matchedConformer = entry.Conformer;
                return true;
            }
        }
        matchedParam = null;
        matchedConformer = null;
        return false;
    }

    /// <summary>
    /// Applies <see cref="SubstituteTypeSpec"/> over every entry in <paramref name="pairing"/>
    /// so that nested method-level generic param references inside a composite return type
    /// (e.g. <c>HashedAuthenticationCode&lt;H&gt;</c>) resolve to the conformer's concrete type.
    /// Mirrors the async path's substitution in <c>TryBuildEmissionPlan</c>; used at Swift-side
    /// render time for <c>initializeMemory(as:)</c>. If substitution reports an unresolved
    /// associated-type reference, returns the original TypeSpec so the caller can still render
    /// (no regression vs. the prior "render as-is" behavior).
    /// </summary>
    internal static TypeSpec SubstitutePairingGenericsInTypeSpec(
        TypeSpec typeSpec,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        MethodDecl? method)
    {
        var current = typeSpec;
        var declaredNames = DeclaredGenericNames(pairing, method);
        foreach (var (param, conformer) in pairing)
        {
            if (!TryBuildConformerTypeSpec(conformer, out var conformerSpec))
                continue;
            var genericName = param.GenericParam.TypeName;
            var altGenericName = GetAlternateDepthName(genericName, declaredNames);
            bool ok = true;
            current = SubstituteTypeSpec(current, genericName, altGenericName, conformerSpec, conformer, ref ok);
            if (!ok)
                return typeSpec; // Leave original; outer caller logs/renders as today.
        }
        return current;
    }

    /// <summary>
    /// Substitutes Swift <c>Self</c> (→ the closed parent type) AND every pairing generic
    /// (→ its chosen conformer) in <paramref name="typeSpec"/>. The ABI carries <c>Self</c>
    /// literally for protocol/class methods whose signature references the dynamic receiver
    /// (e.g. <c>func enumerated() -> EnumeratedCursor&lt;Self&gt;</c>); when the specialization
    /// is closed over a concrete receiver, <c>Self</c> is known and resolves to it, so
    /// <c>EnumeratedCursor&lt;Self&gt;</c> on receiver <c>RecordCursor&lt;ColumnInfo&gt;</c>
    /// renders as <c>EnumeratedCursor&lt;RecordCursor&lt;ColumnInfo&gt;&gt;</c>. Self is resolved
    /// first so the pairing pass still sees a structured tree. Used at both the C# public-signature
    /// render and the Swift <c>@_cdecl</c> wrapper render so the two stay ABI-aligned.
    /// </summary>
    internal static TypeSpec SubstituteSelfAndPairingGenericsInTypeSpec(
        TypeSpec typeSpec,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        MethodDecl? method)
    {
        var current = typeSpec;
        if (BuildClosedParentTypeSpec(parentTypeDecl, pairing) is { } closedParent)
            current = SubstituteSelfInTypeSpec(current, closedParent);
        return SubstitutePairingGenericsInTypeSpec(current, pairing, method);
    }

    /// <summary>
    /// Builds the closed parent type as a <see cref="NamedTypeSpec"/> — the concrete receiver
    /// the specialization is emitted on (e.g. <c>GenericCursor&lt;Module.ColumnType&gt;</c>, or the
    /// bare parent for a non-generic receiver). Used to resolve Swift <c>Self</c> and to validate
    /// the receiver against the parent's C# generic constraints. Returns null when a parent-generic
    /// conformer can't be rendered as a TypeSpec, so callers fall back to their prior behavior.
    /// </summary>
    private static NamedTypeSpec? BuildClosedParentTypeSpec(
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing)
    {
        var spec = new NamedTypeSpec(parentTypeDecl.SwiftTypeName.ModuleQualifiedName);
        foreach (var (_, conformer) in pairing.Where(p => p.Param.IsParentGeneric))
        {
            if (!TryBuildConformerTypeSpec(conformer, out var conformerSpec))
                return null;
            spec.GenericParameters.Add(conformerSpec);
        }
        return spec;
    }

    /// <summary>
    /// Replaces literal Swift <c>Self</c> references in <paramref name="typeSpec"/> with
    /// <paramref name="closedParentSpec"/>. Recurses into generic args, tuple elements, and
    /// closure arg/return positions. Mirrors the <see cref="SubstituteTypeSpec"/> generic-param
    /// substitution but keyed on the dynamic-Self name rather than a pairing generic.
    ///
    /// Also closes a bare reference to the parent's own generic nominal type. A protocol-
    /// extension requirement returning <c>Self</c> (e.g. <c>AnimationDefinition.repeated() -&gt;
    /// Self</c>) is carried in the ABI as the unbound conformer name (<c>FromToByAnimation</c>,
    /// no <c>&lt;Value&gt;</c>) once <c>Self</c> is resolved to the conformer. Swift's type
    /// checker infers the arguments from the call's RHS, but C# requires them explicitly, so an
    /// unclosed reference becomes CS0305. When the name matches the closed parent's nominal and
    /// carries no arguments while the parent is generic, substitute the closed parent.
    /// </summary>
    private static TypeSpec SubstituteSelfInTypeSpec(TypeSpec typeSpec, NamedTypeSpec closedParentSpec)
    {
        switch (typeSpec)
        {
            case NamedTypeSpec named:
                if (named.Name == "Self" || named.Name.EndsWith(".Self"))
                    return CloneNamedTypeSpec(closedParentSpec);
                if (named.Name == closedParentSpec.Name &&
                    named.GenericParameters.Count == 0 &&
                    closedParentSpec.GenericParameters.Count > 0)
                    return CloneNamedTypeSpec(closedParentSpec);
                if (named.GenericParameters.Count == 0)
                    return typeSpec;
                var newNamed = new NamedTypeSpec(named.Name);
                CopyTypeSpecProps(named, newNamed);
                foreach (var gp in named.GenericParameters)
                    newNamed.GenericParameters.Add(SubstituteSelfInTypeSpec(gp, closedParentSpec));
                // Preserve the self-qualified InnerType (e.g. `Parent<Self>.Assoc?`) so the
                // subsequent pairing substitution can still resolve the associated-type member;
                // dropping it here collapses the member to the bare parent generic before the
                // pairing pass — and the C#/Swift renderers — ever see it.
                if (named.InnerType is { } innerSelf)
                    newNamed.InnerType = SubstituteSelfInTypeSpec(innerSelf, closedParentSpec) as NamedTypeSpec;
                return newNamed;

            case TupleTypeSpec tuple:
                var newElements = new List<TypeSpec>(tuple.Elements.Count);
                foreach (var e in tuple.Elements)
                    newElements.Add(SubstituteSelfInTypeSpec(e, closedParentSpec));
                var newTuple = new TupleTypeSpec(newElements);
                CopyTypeSpecProps(tuple, newTuple);
                return newTuple;

            case ClosureTypeSpec closure:
                var newClosure = new ClosureTypeSpec(
                    SubstituteSelfInTypeSpec(closure.Arguments, closedParentSpec),
                    SubstituteSelfInTypeSpec(closure.ReturnType, closedParentSpec))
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
    /// Plans the call a CSM-sync wrapper makes: it passes every parameter matched to a pairing
    /// generic (as the conformer's concrete type) and every non-defaulted one, and leaves the other
    /// defaults to Swift. One plan serves the preflight refusal and the wrapper's call arguments.
    /// </summary>
    private const string AmbiguousSwiftCallRejectPrefix =
        "the specialized call omits defaulted arguments and Swift would resolve it to the same-named";

    internal static SwiftCallPinPlan PlanCsmSyncCall(
        MethodDecl method,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase)
        => SwiftOverloadCallPinning.Plan(
            method,
            isOmitted: arg => !TryMatchGenericParam(arg.SwiftTypeSpec, pairing, method, out _, out _),
            typeDatabase,
            concreteArgType: arg => TryMatchGenericParam(arg.SwiftTypeSpec, pairing, method, out _, out var conformer)
                ? PassedConformerSwiftType(conformer!, typeDatabase)
                : null,
            // The type each pairing generic is bound to, as the wrapper spells it (an omitted
            // `T.Type` parameter can then be pinned with `C.self`).
            boundGenericType: name => TryMatchGenericParam(new NamedTypeSpec(name), pairing, method, out _, out var bound)
                ? bound!.SwiftLiteral ?? bound.SwiftQualifiedName
                : null);

    /// <summary>
    /// The Swift type of the value a CSM-sync wrapper passes for a parameter specialized to
    /// <paramref name="conformer"/>: a raw-buffer conformer reaches Swift as <c>Foundation.Data</c>
    /// (see <see cref="EmitSwiftWrapper"/>), every other one as itself.
    /// </summary>
    private static string PassedConformerSwiftType(
        ConcreteSpecializationEngine.ConcreteConformer conformer, ITypeDatabase typeDatabase)
        => ClassifyConformerForSwiftParam(conformer, typeDatabase) == ConformerCategory.RawBuffer
            ? "Foundation.Data"
            : conformer.SwiftLiteral ?? conformer.SwiftQualifiedName;

    // ─── Swift Wrapper Generation ────────────────────────────────────

    private static void EmitSwiftWrapper(
        SwiftWriter swiftWriter,
        MethodDecl method,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        string cdeclSymbol,
        string moduleName,
        bool isClass,
        bool isConstructor,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext emissionContext,
        IReadOnlyList<AvailabilityAnnotation>? mergedAvailability)
    {
        var parentSwiftName = BuildConcreteParentSwiftName(parentTypeDecl, pairing);
        bool isInstance = method.MethodType == MethodType.Instance && !isConstructor;

        // Classify return
        var returnTypeSpec = method.CSSignature.First().SwiftTypeSpec;
        bool isVoidReturn = returnTypeSpec.IsEmptyTuple && !isConstructor;
        bool returnsGenericParam = !isVoidReturn && !isConstructor &&
            TryMatchGenericParam(returnTypeSpec, pairing, method, out _, out _);
        ConcreteSpecializationEngine.ConcreteConformer? returnConformer = null;
        if (returnsGenericParam)
        {
            TryMatchGenericParam(returnTypeSpec, pairing, method, out _, out var rc);
            returnConformer = rc;
        }
        bool isStringReturn = !isVoidReturn && !returnsGenericParam && !isConstructor &&
            WitnessDispatchEmitter.IsStringType(returnTypeSpec);
        // A generic return closed over `String` crosses as the string it is (see
        // IsStdlibStringConformer); the call is coerced so a parameterless generic still infers it.
        bool stringConformerReturn = returnsGenericParam && IsStdlibStringConformer(returnConformer);
        if (stringConformerReturn)
        {
            returnsGenericParam = false;
            returnConformer = null;
            isStringReturn = true;
        }
        // Swift concrete return type: if return matches a generic, use that conformer.
        string returnConcreteSwiftType = returnConformer is null
            ? string.Empty
            : (returnConformer.SwiftLiteral ?? returnConformer.SwiftQualifiedName);

        // For string returns, ensure Utf8Slice helper
        if (isStringReturn)
        {
            Utf8SliceEmitter.EmitIfNeeded(swiftWriter, emissionContext);
            Utf8SliceEmitter.EmitFreeIfNeeded(swiftWriter, moduleName, emissionContext);
        }

        // Build Swift parameter list
        var swiftParams = new List<string>();
        var callArgs = new List<string>();

        // Result pointer for indirect returns. Cache the mapping so the sentinel-return
        // path for throws can consult it without re-classifying.
        bool needsResultPtr = false;
        CdeclReturnMapping? directReturnMapping = null;
        if (!isVoidReturn && !isStringReturn && !isConstructor)
        {
            if (returnsGenericParam)
            {
                // The concrete return type may need indirect return
                needsResultPtr = true;
            }
            else
            {
                // Property getters project the parent generic param into the return
                // container (TypedBag<Item> → TypedBag<TcpAlbum>); classify on the
                // substituted spec so the indirect-result decision here matches the
                // CanEmit gate and the substituted body render below (one oracle).
                var classifyReturnSpec = method.IsExtensionPropertyGetter
                    ? SubstitutePairingGenericsInTypeSpec(returnTypeSpec, pairing, method)
                    : returnTypeSpec;
                var (mapping, _) = CdeclReturnMapping.Classify(classifyReturnSpec, typeDatabase);
                needsResultPtr = mapping.Kind == CdeclReturnKind.IndirectResult;
                directReturnMapping = mapping;
            }
        }

        // Struct constructors return via result pointer (class constructors use Unmanaged)
        if (isConstructor && !isClass)
            needsResultPtr = true;

        if (needsResultPtr || isStringReturn)
            swiftParams.Add("_ resultPtr: Swift.UnsafeMutableRawPointer");

        // Regular parameters. Every param's internal binding is hand-emitted as `_<label>` (NOT
        // routed through Map), so escape that form here: a param internally named `_self` yields
        // `__self`, duplicating the receiver body local `let __self` → swiftc rejects + silently
        // drops the wrapper. `__self`/`_self` are reserved so the escape resolves the clash;
        // siblings cover a binding that collides with another user param.
        var siblings = CdeclParamMapper.CollectSiblingBindingNames(method.CSSignature.Skip(1));
        // The call leaves the defaults out; the preflight already refused a pairing whose shortened
        // call no spelled-out default keeps on this declaration.
        var pinPlan = PlanCsmSyncCall(method, pairing, typeDatabase);
        foreach (var arg in method.CSSignature.Skip(1))
        {
            if (arg.SwiftTypeSpec.IsEmptyTuple) continue;
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
            {
                if (pinPlan.PinFor(arg) is { } debugPin)
                    callArgs.Add(debugPin);
                continue;
            }

            var label = !string.IsNullOrEmpty(arg.PrivateName) ? arg.PrivateName : arg.Name;
            // Escaped `_`-prefixed binding used for the @_cdecl param, the forwarding call arg, and
            // any derived (Len/Utf8Ptr/Utf8Len) tokens below. "_" + label avoids the literal token
            // so the replace below leaves this line intact.
            var b = NameProvider.EscapeReservedSwiftWrapperLabel("_" + label, siblings);
            var argLabel = ClosureEmitter.GetSwiftArgLabelForCdecl(arg);

            if (TryMatchGenericParam(arg.SwiftTypeSpec, pairing, method, out _, out var matchedConformerObj))
            {
                var matchedConformer = matchedConformerObj!;
                var concreteSwiftType = matchedConformer.SwiftLiteral ?? matchedConformer.SwiftQualifiedName;
                // Generic param → receive concrete type directly
                // For non-frozen struct conformers, receive as UnsafeRawPointer
                // For frozen/class conformers, receive directly
                var category = ClassifyConformerForSwiftParam(matchedConformer, typeDatabase);
                switch (category)
                {
                    case ConformerCategory.Class:
                        swiftParams.Add($"_ {b}: Swift.UnsafeMutableRawPointer");
                        callArgs.Add($"{argLabel}Swift.unsafeBitCast(Swift.OpaquePointer({b}), to: {concreteSwiftType}.self)");
                        break;
                    case ConformerCategory.RawBuffer:
                        // byte[] / [UInt8]: receive (ptr, length) and hand Swift a Foundation.Data
                        // that owns a copy of the bytes. The C# side pins the array only for the
                        // duration of the @_cdecl call, but the callee may keep what it is given (a
                        // stored property, an existential, a key or sealed box built over the
                        // value), and a Data that borrowed the pinned memory would outlive the pin:
                        // it would follow the array when the caller reuses it and dangle once the
                        // collector moves or frees it. Nothing at the call site can prove the callee
                        // does not keep its argument, so the bytes are always copied. Swift infers
                        // D = Foundation.Data at the call site regardless of the conformer's nominal
                        // [UInt8] identity, which is fine: both conform to DataProtocol and
                        // ContiguousBytes.
                        swiftParams.Add($"_ {b}: Swift.UnsafeRawPointer");
                        swiftParams.Add($"_ {b}Len: Swift.Int");
                        callArgs.Add($"{argLabel}Data(bytes: {b}, count: {b}Len)");
                        break;
                    case ConformerCategory.Utf8String:
                        // The C# string's UTF-8 bytes: an empty string pins no array and passes a
                        // null pointer, which the optional pointer and a zero count read as "".
                        swiftParams.Add($"_ {b}Utf8Ptr: Swift.UnsafePointer<Swift.UInt8>?");
                        swiftParams.Add($"_ {b}Utf8Len: Swift.Int");
                        callArgs.Add($"{argLabel}Swift.String(decoding: Swift.UnsafeBufferPointer(start: {b}Utf8Ptr, count: {b}Utf8Len), as: Swift.UTF8.self)");
                        break;
                    case ConformerCategory.InlineSwiftStruct:
                        // Foundation.Data (and future allowlisted value structs): the C# side
                        // pins &data via fixed(Data*) and passes (IntPtr)p. Swift loads via
                        // assumingMemoryBound+pointee, same shape as NonFrozenStruct.
                        swiftParams.Add($"_ {b}: Swift.UnsafeRawPointer");
                        callArgs.Add($"{argLabel}{b}.assumingMemoryBound(to: {concreteSwiftType}.self).pointee");
                        break;
                    default:
                        // Frozen and non-frozen structs: pass as pointer, load value.
                        // Even frozen structs use pointer indirection because their C# binding
                        // is a class with SafeHandle, not a blittable C# struct.
                        swiftParams.Add($"_ {b}: Swift.UnsafeRawPointer");
                        callArgs.Add($"{argLabel}{b}.assumingMemoryBound(to: {concreteSwiftType}.self).pointee");
                        break;
                }
            }
            else if (arg.HasDefaultArg)
            {
                // Swift fills the default, unless the call needs it spelled out to stay on this
                // declaration rather than a same-named sibling.
                if (pinPlan.PinFor(arg) is { } pin)
                    callArgs.Add(pin);
                continue;
            }
            else
            {
                // Non-generic param — classify and map directly
                var abiCategory = MethodClosureBridge.ClassifyParam(arg, typeDatabase);
                switch (abiCategory)
                {
                    case MethodClosureBridge.ParamAbiCategory.Primitive:
                        swiftParams.Add($"_ {b}: {ExistentialBypassEmitter.RenderSwiftTypeSpec(arg.SwiftTypeSpec)}");
                        callArgs.Add($"{argLabel}{b}");
                        break;
                    case MethodClosureBridge.ParamAbiCategory.ObjCHandle:
                    case MethodClosureBridge.ParamAbiCategory.PayloadHandle:
                        swiftParams.Add($"_ {b}: Swift.UnsafeRawPointer");
                        var swiftTypeName = ExistentialBypassEmitter.RenderSwiftTypeSpec(arg.SwiftTypeSpec);
                        // PayloadHandle covers both Swift classes and non-frozen structs.
                        // Discriminate: Swift classes (and ObjC-bridged) — the IntPtr IS the
                        // object reference, so unsafeBitCast(OpaquePointer) recovers the class.
                        // Non-frozen structs — the IntPtr points to a flat value-witness-table
                        // layout buffer (NativeMemory.Alloc(_payloadSize) on the C# side), so
                        // .assumingMemoryBound(to:).pointee is the correct VWT-aware load.
                        // Using unsafeBitCast on a non-frozen struct param reinterprets the
                        // pointer's bits as the struct content and corrupts every property
                        // read (e.g., CryptoKit's SymmetricKey would surface as AES.GCM.seal
                        // throwing incorrectKeySize even though the same handle reads
                        // bitCount correctly through the property-getter path).
                        bool argIsClass = arg.SwiftTypeSpec is NamedTypeSpec namedArg
                            && (abiCategory == MethodClosureBridge.ParamAbiCategory.ObjCHandle
                                || MethodClosureBridge.IsClassTypeForSwift(namedArg, typeDatabase));
                        if (argIsClass)
                            callArgs.Add($"{argLabel}Swift.unsafeBitCast(Swift.OpaquePointer({b}), to: {swiftTypeName}.self)");
                        else
                            callArgs.Add($"{argLabel}{b}.assumingMemoryBound(to: {swiftTypeName}.self).pointee");
                        break;
                    case MethodClosureBridge.ParamAbiCategory.Utf8Slice:
                        // Swift.String passes as (UTF-8 byte pointer, length) pair — mirrors
                        // MethodClosureBridge.cs ~333-338 / ~404-409. The reconstruction
                        // expression is a single Swift literal so we inline it directly into
                        // the call site rather than threading a prelude `let {name}Val` line
                        // (the param is consumed exactly once in CSM wrapper bodies).
                        swiftParams.Add($"_ {b}Utf8Ptr: Swift.UnsafePointer<Swift.UInt8>");
                        swiftParams.Add($"_ {b}Utf8Len: Swift.Int");
                        callArgs.Add($"{argLabel}Swift.String(bytes: Swift.UnsafeBufferPointer(start: {b}Utf8Ptr, count: {b}Utf8Len), encoding: .utf8)!");
                        break;
                    case MethodClosureBridge.ParamAbiCategory.KeyPathFamily:
                    {
                        // Swift KeyPath family — param crosses @_cdecl as UnsafeRawPointer
                        // because @_cdecl rejects KeyPath<R,V> directly. Reconstruct via
                        // takeUnretainedValue (no retain consumed): C# passes @guaranteed
                        // with the SafeHandle kept alive by DangerousGetHandle across the call.
                        var swiftKpType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(arg.SwiftTypeSpec);
                        swiftParams.Add($"_ {b}: Swift.UnsafeRawPointer");
                        callArgs.Add($"{argLabel}Swift.Unmanaged<{swiftKpType}>.fromOpaque({b}).takeUnretainedValue()");
                        break;
                    }
                    case MethodClosureBridge.ParamAbiCategory.NativeRemapped
                        when IsConcreteFoundationDataParam(arg):
                        // Foundation.Data: @_cdecl can't take Data by value (it bridges to NSData*),
                        // so the param crosses as the canonical two-Int-word decomposition of the
                        // 16-byte Swift.Foundation.Data struct — mirroring the ordinary cdecl
                        // wrapper path (CdeclParamMapper Foundation.Data arm). unsafeBitCast is a
                        // pure reinterpret with no retain, so it MOVES the +1 the C# side's
                        // FromByteArray created into Swift (which releases it at end of call):
                        // ownership-balanced, no leak. The word tokens carry the escaped binding
                        // (`b` already starts with `_`) so they never collide with a sibling param.
                        swiftParams.Add($"_ _dW0{b}: Swift.Int");
                        swiftParams.Add($"_ _dW1{b}: Swift.Int");
                        callArgs.Add($"{argLabel}Swift.unsafeBitCast((_dW0{b}, _dW1{b}), to: Foundation.Data.self)");
                        break;
                    case MethodClosureBridge.ParamAbiCategory.FrozenStruct
                        when arg.SwiftTypeSpec is NamedTypeSpec frozenParamNamed
                            && typeDatabase.TryGetTypeRecord(frozenParamNamed, out var frozenParamRecord)
                            && ProjectsAsBlittableValueStruct(frozenParamNamed, frozenParamRecord):
                        // Frozen, trivially-copyable struct: the C# side pins &v and passes
                        // (IntPtr)p. Swift loads via assumingMemoryBound+pointee, the same shape as
                        // the InlineSwiftStruct (Data) and non-frozen-struct PayloadHandle arms.
                        swiftParams.Add($"_ {b}: Swift.UnsafeRawPointer");
                        callArgs.Add($"{argLabel}{b}.assumingMemoryBound(to: {ExistentialBypassEmitter.RenderSwiftTypeSpec(arg.SwiftTypeSpec)}.self).pointee");
                        break;
                    default:
                        swiftParams.Add($"_ {b}: Swift.UnsafeRawPointer");
                        callArgs.Add($"{argLabel}{b}");
                        break;
                }
            }
        }

        // Self parameter for instance methods. Mutating struct methods need a mutable
        // self pointer so we can write the modified value back via pointee assignment.
        bool needsMutatingSelf = isInstance && !isClass && method.IsMutating;
        // A ~Copyable receiver cannot be bound to a local (that copies it): it is used in place
        // through the pointer, and a `consuming` member moves it out of the buffer.
        bool nonCopyableSelf = isInstance && !isClass && WrapperValidation.IsNonCopyableStructParent(parentTypeDecl);
        bool consumesSelf = nonCopyableSelf && method.IsConsuming;
        if (isInstance)
        {
            if (isClass || needsMutatingSelf || consumesSelf)
                swiftParams.Add("_ self_: Swift.UnsafeMutableRawPointer");
            else
                swiftParams.Add("_ self_: Swift.UnsafeRawPointer");
        }

        // errorOut parameter for throwing methods. Goes last, after self_, matching the
        // non-CSM @_cdecl wrapper layout in OptionalPointerWrapperEmitter.EmitCdeclWrapper.
        if (method.Throws)
        {
            swiftParams.Add("_ errorOut: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>");
            // Ensure SBW_GetErrorDescription / SBW_ReleaseError are emitted once per module.
            ErrorDescriptionEmitter.EmitIfNeeded(swiftWriter, moduleName, emissionContext);
        }

        // Build self conversion. Mutating methods bind `var __self` so the call can
        // mutate it in place; the write-back below propagates the change to the
        // payload memory the C# SafeHandle owns.
        string selfConversion = "";
        string selfWriteBack = "";
        if (isInstance)
        {
            if (isClass)
            {
                selfConversion = $"let __self = Swift.unsafeBitCast(Swift.OpaquePointer(self_), to: {parentSwiftName}.self)";
            }
            else if (nonCopyableSelf)
            {
                // No binding: the call target below names the value in the buffer itself.
            }
            else if (needsMutatingSelf)
            {
                selfConversion = $"var __self = self_.assumingMemoryBound(to: {parentSwiftName}.self).pointee";
                // pointee = ... routes through the value witness table and correctly
                // handles ARC for non-BitwiseCopyable structs (storeBytes would not).
                selfWriteBack = $"self_.assumingMemoryBound(to: {parentSwiftName}.self).pointee = __self";
            }
            else
            {
                selfConversion = $"let __self = self_.assumingMemoryBound(to: {parentSwiftName}.self).pointee";
            }
        }

        // Build method call
        string callTarget = !isInstance ? parentSwiftName
            : consumesSelf ? $"self_.assumingMemoryBound(to: {parentSwiftName}.self).move()"
            : nonCopyableSelf ? $"self_.assumingMemoryBound(to: {parentSwiftName}.self).pointee"
            : "__self";
        string callExpr;
        if (isConstructor)
        {
            callExpr = $"{parentSwiftName}({string.Join(", ", callArgs)})";
        }
        else if (method.IsExtensionPropertyGetter)
        {
            // A read-only extension-default property surfaced as a synthetic getter method
            // is READ, not called — `__self.name`, no parens. Emitting `__self.name()` makes
            // swiftc reject the wrapper with "cannot call value of non-function type".
            callExpr = $"{callTarget}.{NameProvider.ParserNameToSwift(method)}";
        }
        else
        {
            callExpr = $"{callTarget}.{NameProvider.ParserNameToSwift(method)}({string.Join(", ", callArgs)})";
        }
        if (stringConformerReturn)
            callExpr = $"{callExpr} as Swift.String";

        // Return type. For any direct-return shape with a cdecl projection
        // (Bool→Int8, SimpleEnum→rawValueType, Class→UnsafeMutableRawPointer,
        // Optional<Class>→UnsafeMutableRawPointer?, Direct primitive→Swift primitive),
        // always use mapping.CdeclReturnType so the header matches what
        // EmitCdeclDirectReturn writes. The gate is NOT `throws` — a non-throwing CSM
        // method returning a SimpleEnum/Class/Optional<Class> has the same ABI
        // constraint: @_cdecl can't return Swift enums/classes. Without the mapping the
        // Swift compiler silently strips the wrapper and the P/Invoke entry point
        // disappears at runtime. For Direct primitives CdeclReturnType equals
        // RenderSwiftTypeSpec(typeSpec), so this is a no-op widening of the existing
        // behavior.
        bool throws = method.Throws;
        string swiftReturnType;
        if (isConstructor)
            swiftReturnType = isClass ? " -> Swift.UnsafeMutableRawPointer" : "";
        else if (isVoidReturn || isStringReturn || needsResultPtr)
            swiftReturnType = "";
        else if (returnsGenericParam)
            swiftReturnType = $" -> {returnConcreteSwiftType}";
        else if (directReturnMapping is not null)
            swiftReturnType = $" -> {directReturnMapping.CdeclReturnType}";
        else
            swiftReturnType = $" -> {ExistentialBypassEmitter.RenderSwiftTypeSpec(returnTypeSpec)}";

        // Emit
        bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(
            parentTypeDecl, method.IsMainActorIsolated, method.IsNonisolated);

        var pairingComment = string.Join(", ", pairing.Select(p => p.Conformer.SwiftLiteral ?? p.Conformer.SwiftQualifiedName));
        swiftWriter.WriteLine();
        swiftWriter.WriteLines($"// Concrete specialization: {parentSwiftName}.{method.Name}<{pairingComment}>");

        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, cdeclSymbol, needsMainActor, mergedAvailability);
        swiftWriter.WriteLine($"public func {cdeclSymbol}(");
        swiftWriter.WriteLine($"    {string.Join(",\n    ", swiftParams)}");
        swiftWriter.WriteLine($"){swiftReturnType} {{");

        if (!string.IsNullOrEmpty(selfConversion))
            swiftWriter.WriteLine($"    {selfConversion}");

        // Throwing methods wrap the entire body in `do { ... } catch { ... }` with an
        // errorOut write on the catch path. Per-return-shape sentinel returns mirror
        // OptionalPointerWrapperEmitter.EmitCdeclSentinelReturn so the generated C#
        // side's `out IntPtr errorPtr` check can discriminate success vs. failure
        // without aliasing against a legitimate success value.
        string bodyIndent = throws ? "        " : "    ";
        string tryPrefix = throws ? "try " : "";
        string callExprWithTry = $"{tryPrefix}{callExpr}";

        if (throws)
        {
            ThrowingWrapperErrorContractEmitter.EmitInitialization(swiftWriter, indent: "    ");
            swiftWriter.WriteLine("    do {");
        }

        if (isConstructor)
        {
            if (isClass)
            {
                swiftWriter.WriteLine($"{bodyIndent}let _result = {callExprWithTry}");
                swiftWriter.WriteLine($"{bodyIndent}return Swift.Unmanaged.passRetained(_result as Swift.AnyObject).toOpaque()");
            }
            else
            {
                // Struct constructor: return via result pointer. `initializeMemory(as:repeating:count:)`
                // requires Copyable, so a ~Copyable parent moves its value in with `initialize(to:)`.
                swiftWriter.WriteLine($"{bodyIndent}let _result = {callExprWithTry}");
                swiftWriter.WriteLine(WrapperValidation.IsNonCopyableStructParent(parentTypeDecl)
                    ? $"{bodyIndent}resultPtr.assumingMemoryBound(to: ({parentSwiftName}).self).initialize(to: _result)"
                    : $"{bodyIndent}resultPtr.initializeMemory(as: ({parentSwiftName}).self, repeating: _result, count: 1)");
            }
        }
        else if (isVoidReturn)
        {
            swiftWriter.WriteLine($"{bodyIndent}{callExprWithTry}");
            if (!string.IsNullOrEmpty(selfWriteBack))
                swiftWriter.WriteLine($"{bodyIndent}{selfWriteBack}");
        }
        else if (isStringReturn)
        {
            // Mutating + string return: emit the write-back immediately after `let result = ...`
            // (before the string serializes) so callers observe the mutation. Without this the
            // mutation would live only on the local `var __self` copy.
            OptionalPointerWrapperEmitter.EmitStringReturnBody(
                swiftWriter, callExprWithTry, bodyIndent,
                postCallStatement: string.IsNullOrEmpty(selfWriteBack) ? null : selfWriteBack);
        }
        else if (needsResultPtr)
        {
            string returnTypeStr;
            if (returnsGenericParam)
            {
                returnTypeStr = returnConcreteSwiftType;
            }
            else
            {
                // Return type may CONTAIN pairing generics (e.g. `HashedAuthenticationCode<H>`)
                // or a literal `Self` (e.g. `EnumeratedCursor<Self>`). Substitute each pairing's
                // method-level and parent-level generic param — and `Self` → the closed parent —
                // with the concrete conformer so the rendered type doesn't leak an unresolved `H`
                // or `Self` into `initializeMemory(as:)`. Falls back to the unsubstituted render on
                // failure (matches previous behavior — no regression for shapes we couldn't handle).
                var substitutedReturn = SubstituteSelfAndPairingGenericsInTypeSpec(returnTypeSpec, parentTypeDecl, pairing, method);
                returnTypeStr = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(substitutedReturn);
            }
            // Explicit type annotation on _result — needed when the callee is a generic
            // method whose return type can only be inferred from the binding site (e.g.
            // a generic `Row.decode<T>(atIndex:)` method). Without this, Swift emits
            // "type of expression is ambiguous" and strips the wrapper.
            swiftWriter.WriteLine($"{bodyIndent}let _result: ({returnTypeStr}) = {callExprWithTry}");
            if (!string.IsNullOrEmpty(selfWriteBack))
                swiftWriter.WriteLine($"{bodyIndent}{selfWriteBack}");
            bool isNonCopyableReturn = !returnsGenericParam &&
                WrapperValidation.IsNonCopyableType(returnTypeSpec, typeDatabase, method.ModuleDecl);
            swiftWriter.WriteLine(isNonCopyableReturn
                ? $"{bodyIndent}resultPtr.assumingMemoryBound(to: ({returnTypeStr}).self).initialize(to: _result)"
                : $"{bodyIndent}resultPtr.initializeMemory(as: ({returnTypeStr}).self, repeating: _result, count: 1)");
        }
        else
        {
            if (!string.IsNullOrEmpty(selfWriteBack))
            {
                swiftWriter.WriteLine($"{bodyIndent}let _result = {callExprWithTry}");
                swiftWriter.WriteLine($"{bodyIndent}{selfWriteBack}");
                // Mutating + directReturnMapping: the @_cdecl header declares the mapped
                // return type (Int8 for Bool, rawValueType for SimpleEnum,
                // UnsafeMutableRawPointer for ClassPointer). Returning raw `_result`
                // would fail Swift type-check and silently strip the @_cdecl symbol.
                // Route `_result` through the same helper the non-writeback branch uses
                // regardless of `throws` — the ABI constraint applies either way.
                if (directReturnMapping is not null)
                {
                    OptionalPointerWrapperEmitter.EmitCdeclDirectReturn(
                        swiftWriter, "_result", returnTypeSpec, typeDatabase,
                        directReturnMapping, bodyIndent);
                }
                else
                {
                    swiftWriter.WriteLine($"{bodyIndent}return _result");
                }
            }
            else
            {
                // Direct @_cdecl return: route through the shared helper so Bool → Int8,
                // SimpleEnum → rawValue, and Class → Unmanaged.passRetained projections
                // stay in lockstep with the non-CSM path. directReturnMapping is non-null
                // here (we populated it earlier for the non-generic-param, non-string,
                // non-void, non-constructor direct-return branch). Applied unconditionally:
                // for CdeclReturnKind.Direct the helper emits a plain `return callExpr`,
                // matching the previous non-throws behavior for primitives.
                if (directReturnMapping is not null)
                {
                    OptionalPointerWrapperEmitter.EmitCdeclDirectReturn(
                        swiftWriter, callExprWithTry, returnTypeSpec, typeDatabase,
                        directReturnMapping, bodyIndent);
                }
                else
                {
                    swiftWriter.WriteLine($"{bodyIndent}return {callExprWithTry}");
                }
            }
        }

        if (throws)
        {
            swiftWriter.WriteLine("    } catch {");
            swiftWriter.WriteLine("        errorOut.pointee = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()");

            // Sentinel return on the error path, sized to the declared @_cdecl return type.
            // Indirect-result / string / void shapes return `Void`, so no sentinel is needed.
            bool needsSentinel =
                (isConstructor && isClass)
                || (!isConstructor && !isVoidReturn && !isStringReturn && !needsResultPtr);
            if (needsSentinel)
            {
                if (isConstructor && isClass)
                {
                    // Constructor returns UnsafeMutableRawPointer (ClassPointer). Mirror
                    // EmitCdeclSentinelReturn's ClassPointer branch.
                    swiftWriter.WriteLine("        return Swift.UnsafeMutableRawPointer(bitPattern: 1)!");
                }
                else
                {
                    OptionalPointerWrapperEmitter.EmitCdeclSentinelReturn(
                        swiftWriter, directReturnMapping, "        ");
                }
            }

            swiftWriter.WriteLine("    }");
        }

        swiftWriter.WriteLine("}");
    }

    // ─── C# Code Generation ──────────────────────────────────────────

    /// <returns>
    /// The overload key (<c>Name(T1,T2)</c>) of the public declaration written, or null when the
    /// method had a parameter it cannot pass and wrote nothing.
    /// </returns>
    private static string? EmitCSharpMethod(
        CSharpWriter csWriter,
        MethodDecl method,
        string methodName,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        string cdeclSymbol,
        string moduleName,
        string wrapperLibPath,
        bool isConstructor,
        bool isStatic,
        bool isClass,
        bool isVoidReturn,
        bool isStringReturn,
        bool returnsGenericParam,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext emissionContext,
        IReadOnlyList<AvailabilityAnnotation>? mergedAvailability,
        bool isExtension = false,
        ExistentialArrayReturn? existentialArrayReturn = null,
        string? extensionClassName = null,
        string? legacyMethodName = null)
    {
        // Resolve the return-side conformer if the return is a generic param.
        ConcreteSpecializationEngine.ConcreteConformer? returnConformer = null;
        if (returnsGenericParam)
        {
            var returnTypeSpec = method.CSSignature.First().SwiftTypeSpec;
            TryMatchGenericParam(returnTypeSpec, pairing, method, out _, out returnConformer);
        }

        // Build public parameter list and P/Invoke parameter list
        var publicParams = new List<string>();
        var pinvokeParams = new List<string>();
        var callArgs = new List<string>();

        // The generated C# hardcodes synthetic names in two scopes that a user
        // parameter can collide with: (1) the public method body's locals (resultPtr,
        // _result, errorPtr) — a user param spelling one shadows it (CS0136); and (2) the
        // P/Invoke declaration's own synthetic params (the indirect-return `IntPtr resultPtr`
        // and throwing `out IntPtr errorPtr`), which sit in the SAME parameter list as the
        // forwarded user params — a user param spelling one is a duplicate parameter name
        // (CS0100). Both ship uncompilable C# at exit 0. Reserve the synthetics against the
        // in-scope user identifiers up front (BEFORE the P/Invoke param list is built below)
        // so the same reserved spelling guards body locals AND P/Invoke params; collision-free
        // input keeps the original names verbatim (output is byte-identical to before).
        var reservedUserNames = new List<string>();
        foreach (var preArg in method.CSSignature.Skip(1))
        {
            if (preArg.SwiftTypeSpec.IsEmptyTuple) continue;
            if (DefaultParameterOverloadEmitter.IsDebugParameter(preArg)) continue;
            if (IsOmittedDefault(preArg, pairing, method)) continue;
            reservedUserNames.Add(NameProvider.GetCSharpParameterName(preArg));
        }
        // The extension-method receiver is an explicit `this {ConcreteParent} self` first
        // public param; reserve it too so no synthetic ever collides with it.
        if (isExtension && !isStatic)
            reservedUserNames.Add("self");

        var syntheticScope = new SyntheticNameScope(reservedUserNames);
        string resultPtrName = syntheticScope.Reserve("resultPtr");
        string resultLocalName = syntheticScope.Reserve("_result");
        string errorPtrName = syntheticScope.Reserve("errorPtr");
        string resultPtrOwnedName = syntheticScope.Reserve("resultPtrOwned");

        // Pins: each entry is a C# fixed-statement "fixed (byte* _pfoo = foo)" that must
        // wrap the pinvoke call. InlineSwiftStruct uses `&param` directly (unmanaged
        // value type — no fixed needed) but still requires an `unsafe` context.
        var fixedStatements = new List<string>();
        bool needsUnsafe = false;
        // Owners the call borrows a bare pointer from (an Objective-C argument's handle, an unleased
        // receiver's): each is held until the call returns. Leased SafeHandle arguments need no
        // hold, as the marshaller keeps the handle open across the call.
        var heldOwners = new List<string>();
        // Prelude locals emitted BEFORE the fixed-block stack opens — currently used by
        // Utf8Slice (Swift.String) params to allocate `var __{bareName}Utf8 = UTF8.GetBytes(...)`
        // so the matching `fixed (byte* __{bareName}Ptr = __{bareName}Utf8)` pin has a source
        // binding. Mirrors MethodClosureBridge.cs ~1283-1292 / ~1352-1357 verbatim.
        var preludeLocals = new List<string>();

        bool needsResultPtr = false;
        // Captured so the direct-return branch can convert the raw _cdecl value (IntPtr
        // for ClassPointer, raw scalar for SimpleEnum, nullable IntPtr for
        // OptionalClassPointer) back into the projected C# type. Stays null for
        // constructors/void/string/generic-param/indirect-result paths.
        CdeclReturnMapping? directReturnMapping = null;
        // A class-pointer return whose class is an Objective-C class (a platform binding's
        // NSObject subclass, or a Swift class rooted in NSObject) projects to an NSObject wrapper,
        // not an ISwiftObject, so it adopts the wrapper's +1 through the ObjC runtime. Its C# name
        // comes from the record the resolver synthesizes for a platform class, which the plain
        // database lookup behind ResolvePublicCSharpType never sees.
        bool returnsObjCObject = false;
        string? objcReturnType = null;
        if (isConstructor && !isClass)
        {
            // Struct constructors always return via result pointer
            needsResultPtr = true;
        }
        else if (!isVoidReturn && !isConstructor)
        {
            var returnTypeSpec = method.CSSignature.First().SwiftTypeSpec;
            if (returnsGenericParam)
                needsResultPtr = true;
            else if (!isStringReturn)
            {
                // Property getters carry the parent generic param into the return
                // container; classify on the substituted spec so the indirect-result
                // decision matches the CanEmit gate and the Swift wrapper (one oracle).
                var classifyReturnSpec = method.IsExtensionPropertyGetter
                    ? SubstitutePairingGenericsInTypeSpec(returnTypeSpec, pairing, method)
                    : returnTypeSpec;
                var (mapping, _) = CdeclReturnMapping.Classify(classifyReturnSpec, typeDatabase);
                needsResultPtr = mapping.Kind == CdeclReturnKind.IndirectResult;
                directReturnMapping = mapping;
                returnsObjCObject = TryGetObjCObjectReturnType(classifyReturnSpec, typeDatabase, out objcReturnType);
            }
        }

        if (needsResultPtr || isStringReturn)
            pinvokeParams.Add($"IntPtr {resultPtrName}");

        foreach (var arg in method.CSSignature.Skip(1))
        {
            if (arg.SwiftTypeSpec.IsEmptyTuple) continue;
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg)) continue;
            if (IsOmittedDefault(arg, pairing, method)) continue;

            var csName = NameProvider.GetCSharpParameterName(arg);

            if (TryMatchGenericParam(arg.SwiftTypeSpec, pairing, method, out _, out var matchedConformerObj))
            {
                var matchedConformer = matchedConformerObj!;
                var conformerCsType = ResolveConformerCSharpTypeRef(matchedConformer, typeDatabase);
                // Generic param → concrete type
                var category = ClassifyConformerForCSharp(matchedConformer, typeDatabase);
                switch (category)
                {
                    case ConformerCategory.Class:
                        // Payload is safe here: the pairing preflight (ClassifyConformerStructurally)
                        // rejects every UsesHandleAccessor conformer, so only pure-Swift classes —
                        // which always expose a public Payload SafeHandle — reach this arm.
                        // Typed as SafeHandle so the marshaller leases it (see LeasedSafeHandleType).
                        publicParams.Add($"{conformerCsType} {csName}");
                        pinvokeParams.Add($"{LeasedSafeHandleType} {csName}");
                        callArgs.Add($"{csName}.Payload");
                        break;
                    case ConformerCategory.RawBuffer:
                        // byte[] / [UInt8]: pin via fixed(byte*), pass (ptr, length).
                        // Swift copies the bytes into a Data it owns (Data(bytes:count:)),
                        // so the pin only has to cover the @_cdecl call.
                        // The pinned local is named after the parameter without its keyword
                        // escape (`_p@for` is not an identifier), clear of the user's names.
                        var pinnedName = syntheticScope.Reserve($"_p{NameProvider.StripVerbatimPrefix(csName)}");
                        publicParams.Add($"{conformerCsType} {csName}");
                        pinvokeParams.Add($"IntPtr {csName}");
                        pinvokeParams.Add($"nint {csName}Len");
                        fixedStatements.Add($"fixed (byte* {pinnedName} = {csName})");
                        callArgs.Add($"(IntPtr){pinnedName}");
                        callArgs.Add($"(nint)({csName} is null ? 0 : {csName}.Length)");
                        needsUnsafe = true;
                        break;
                    case ConformerCategory.Utf8String:
                    {
                        // The string's UTF-8 bytes, pinned for the call; Swift rebuilds the String.
                        var bareName = NameProvider.StripVerbatimPrefix(csName);
                        publicParams.Add($"string {csName}");
                        pinvokeParams.Add($"IntPtr {csName}Utf8Ptr");
                        pinvokeParams.Add($"nint {csName}Utf8Len");
                        preludeLocals.Add($"var __{bareName}Utf8 = global::System.Text.Encoding.UTF8.GetBytes({csName});");
                        fixedStatements.Add($"fixed (byte* __{bareName}Ptr = __{bareName}Utf8)");
                        callArgs.Add($"(IntPtr)__{bareName}Ptr");
                        callArgs.Add($"(nint)__{bareName}Utf8.Length");
                        needsUnsafe = true;
                        break;
                    }
                    case ConformerCategory.InlineSwiftStruct:
                        // Foundation.Data (and future allowlisted value structs): unmanaged
                        // blittable struct, so &arg is directly usable within an unsafe block —
                        // no `fixed` required. Swift loads via pointee on the other side.
                        var csTypeName = InlineSwiftStructAllowlist[matchedConformer.SwiftQualifiedName].CSharpType;
                        // The allowlist bypasses the projection path that records the Apple
                        // supplement reference; a supplement-homed entry (Swift.Foundation.*)
                        // must record so the generated csproj carries the SwiftBindings.Apple
                        // PackageReference. (System.Guid-style entries need no reference.)
                        if (csTypeName.StartsWith("global::Swift.Foundation.", StringComparison.Ordinal))
                            AppleSupplementReferences.Record(matchedConformer.SwiftQualifiedName, "ConcreteProtocolSpecializationEmitter:InlineStructParam");
                        publicParams.Add($"{csTypeName} {csName}");
                        pinvokeParams.Add($"IntPtr {csName}");
                        callArgs.Add($"(IntPtr)(&{csName})");
                        needsUnsafe = true;
                        break;
                    default:
                        // Frozen and non-frozen structs: pass the payload SafeHandle.
                        // Even frozen structs are C# classes with SafeHandle, not blittable structs
                        // (the blittable-value-struct projection is rejected at preflight), so the
                        // leased SafeHandle parameter applies here too.
                        publicParams.Add($"{conformerCsType} {csName}");
                        pinvokeParams.Add($"{LeasedSafeHandleType} {csName}");
                        callArgs.Add($"{csName}.Payload");
                        break;
                }
            }
            else
            {
                // Non-generic param
                var abiCategory = MethodClosureBridge.ClassifyParam(arg, typeDatabase);
                switch (abiCategory)
                {
                    case MethodClosureBridge.ParamAbiCategory.Primitive:
                        if (MarshallingHelpers.IsBoolType(arg.SwiftTypeSpec))
                        {
                            publicParams.Add($"bool {csName}");
                            pinvokeParams.Add($"{MarshallingHelpers.BoolPInvokeParamAttribute} bool {csName}");
                        }
                        else
                        {
                            var primType = MethodClosureBridge.GetPInvokePrimitiveType(arg.SwiftTypeSpec);
                            publicParams.Add($"{primType} {csName}");
                            pinvokeParams.Add($"{primType} {csName}");
                        }
                        callArgs.Add(csName);
                        break;
                    case MethodClosureBridge.ParamAbiCategory.ObjCHandle:
                    {
                        // ObjC-bridged/rooted types (UIKit.UIImage, Foundation.NSLocale, …)
                        // are .NET iOS bindings around NSObject and don't implement
                        // ISwiftObject. Pass the native NSObject handle instead.
                        var csType = ResolvePublicCSharpType(arg.SwiftTypeSpec, typeDatabase);
                        publicParams.Add($"{csType} {csName}");
                        pinvokeParams.Add($"IntPtr {csName}");
                        callArgs.Add($"{csName}.Handle");
                        heldOwners.Add(csName);
                        break;
                    }
                    case MethodClosureBridge.ParamAbiCategory.PayloadHandle:
                    {
                        var csType = ResolvePublicCSharpType(arg.SwiftTypeSpec, typeDatabase);
                        publicParams.Add($"{csType} {csName}");
                        // ClassifyParam routes every ObjC-bridged/rooted and native-remapped type
                        // away from PayloadHandle, so what reaches here is a pure-Swift class, a
                        // complex non-generic enum or a non-frozen struct — all of which project to
                        // a C# wrapper over a public Payload SafeHandle. Pass that SafeHandle so the
                        // marshaller leases it (see LeasedSafeHandleType).
                        pinvokeParams.Add($"{LeasedSafeHandleType} {csName}");
                        callArgs.Add($"{csName}.Payload");
                        break;
                    }
                    case MethodClosureBridge.ParamAbiCategory.Utf8Slice:
                    {
                        // Swift.String passed as (UTF-8 byte pointer, length) pair.
                        // Mirrors MethodClosureBridge.cs ~1029-1031 (P/Invoke params),
                        // ~1283-1292 (byte[] prelude), ~1311-1315 (call args), and
                        // ~1352-1357 (fixed-block pin) verbatim so the ABI matches the
                        // Swift @_cdecl wrapper's ptr+len signature emitted above.
                        // `bareName` strips any `@` verbatim prefix so the synthesized
                        // locals are valid C# identifiers.
                        var bareName = NameProvider.StripVerbatimPrefix(csName);
                        publicParams.Add($"string {csName}");
                        pinvokeParams.Add($"IntPtr {csName}Utf8Ptr");
                        pinvokeParams.Add($"nint {csName}Utf8Len");
                        preludeLocals.Add($"var __{bareName}Utf8 = global::System.Text.Encoding.UTF8.GetBytes({csName});");
                        fixedStatements.Add($"fixed (byte* __{bareName}Ptr = __{bareName}Utf8)");
                        callArgs.Add($"(IntPtr)__{bareName}Ptr");
                        callArgs.Add($"(nint)__{bareName}Utf8.Length");
                        needsUnsafe = true;
                        break;
                    }
                    case MethodClosureBridge.ParamAbiCategory.KeyPathFamily:
                    {
                        // Swift KeyPath family — the C# wrapper IS the SafeHandle, so the argument
                        // is forwarded directly with no .Payload hop (Payload returns `this`).
                        // Mirrors KeyPathProjection.GetParameterPlan. The public C# type is built
                        // explicitly because the KeyPath family has no TypeRecord —
                        // ResolvePublicCSharpType's fallback would drop the `Swift.` qualifier.
                        publicParams.Add($"{BuildKeyPathPublicCSharpType((NamedTypeSpec)arg.SwiftTypeSpec, typeDatabase)} {csName}");
                        pinvokeParams.Add($"{LeasedSafeHandleType} {csName}");
                        callArgs.Add(csName);
                        break;
                    }
                    case MethodClosureBridge.ParamAbiCategory.NativeRemapped
                        when IsConcreteFoundationDataParam(arg):
                    {
                        // Foundation.Data: idiomatic public surface is byte[] (matching the
                        // allowlist's IdiomaticPublicType and the Data return projection).
                        // Convert to the inline Swift.Foundation.Data value, then decompose its
                        // 16-byte layout into two nint words — the SAME naming + ownership-moving
                        // shape the ordinary cdecl method/constructor wrappers use (see
                        // WrapperEmitter.Marshalling's ShouldDecomposeDataForCdecl arm:
                        // `{name}_w0`/`{name}_w1` words off a `{name}Swift` holder). FromByteArray's
                        // +1 is carried in the words and released Swift-side via unsafeBitCast.
                        // Unsafe.As/Unsafe.Add are ref-reinterprets, not pointer ops, so no `unsafe`
                        // block. Keeping the word naming identical to the ordinary-cdecl Data path
                        // keeps the two Data-decomposition emitters in sync.
                        var bareName = NameProvider.StripVerbatimPrefix(csName);
                        // Name-gated Data arm — record the supplement reference (same rationale
                        // as the InlineSwiftStruct param arm above).
                        AppleSupplementReferences.Record("Foundation.Data", "ConcreteProtocolSpecializationEmitter:CdeclDataDecomposition");
                        publicParams.Add($"byte[] {csName}");
                        pinvokeParams.Add($"nint {bareName}_w0");
                        pinvokeParams.Add($"nint {bareName}_w1");
                        preludeLocals.Add($"var {bareName}Swift = global::Swift.Foundation.Data.FromByteArray({csName});");
                        preludeLocals.Add($"nint {bareName}_w0 = global::System.Runtime.CompilerServices.Unsafe.As<global::Swift.Foundation.Data, nint>(ref {bareName}Swift);");
                        preludeLocals.Add($"nint {bareName}_w1 = global::System.Runtime.CompilerServices.Unsafe.Add(ref global::System.Runtime.CompilerServices.Unsafe.As<global::Swift.Foundation.Data, nint>(ref {bareName}Swift), 1);");
                        callArgs.Add($"{bareName}_w0");
                        callArgs.Add($"{bareName}_w1");
                        break;
                    }
                    case MethodClosureBridge.ParamAbiCategory.FrozenStruct
                        when arg.SwiftTypeSpec is NamedTypeSpec frozenParamNamed
                            && typeDatabase.TryGetTypeRecord(frozenParamNamed, out var frozenParamRecord)
                            && ProjectsAsBlittableValueStruct(frozenParamNamed, frozenParamRecord):
                    {
                        // Frozen, trivially-copyable struct projected as a C# value struct
                        // (ISwiftObject): pin-and-pass the bytes via (IntPtr)(&v) inside an unsafe
                        // block -- no `fixed` needed for an unmanaged local. The Swift wrapper reads
                        // it back through assumingMemoryBound(to:).pointee. Same shape as the
                        // InlineSwiftStruct (Foundation.Data) arm, but keyed on the type's own
                        // value-struct projection rather than the allowlist.
                        var frozenCsType = ResolvePublicCSharpType(arg.SwiftTypeSpec, typeDatabase);
                        publicParams.Add($"{frozenCsType} {csName}");
                        pinvokeParams.Add($"IntPtr {csName}");
                        callArgs.Add($"(IntPtr)(&{csName})");
                        needsUnsafe = true;
                        break;
                    }
                    default:
                        return null; // Unsupported param type
                }
            }
        }

        // What this method declares, keyed the way the default-parameter overloads are deduplicated.
        // It is read off the declaration itself: a conformer parameter can be declared as a different
        // C# type than its Swift type projects to elsewhere. Each arm above added exactly one entry,
        // in argument order, and the receiver is not inserted yet.
        var declaredArgs = method.CSSignature.Skip(1)
            .Where(a => !a.SwiftTypeSpec.IsEmptyTuple && !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !IsOmittedDefault(a, pairing, method))
            .ToList();
        var declaredTypes = new List<string>(publicParams.Count);
        for (int i = 0; i < publicParams.Count; i++)
        {
            var declared = publicParams[i];
            declaredTypes.Add(ProtocolSignatureHelper.NormalizeParamTypeForOverloadIdentity(
                declared.Substring(0, declared.LastIndexOf(' ')), declaredArgs[i].SwiftTypeSpec, typeDatabase));
        }
        var emittedOverloadKey = $"{methodName}({string.Join(",", declaredTypes)})";

        // Self parameter
        if (!isStatic)
        {
            // The receiver is native-backed storage exactly like the arguments above, and a
            // concurrent Dispose() on it frees that storage under the running call. Lease it the
            // same way whenever the parent projects to a Payload SafeHandle; ObjC-rooted and
            // native-remapped parents keep the raw IntPtr because their pointer lives behind
            // NSObject.Handle and there is no SafeHandle to lease.
            bool pinValueSelf = isExtension && method.IsExtensionPropertyGetter &&
                ParentProjectsAsValueStruct(parentTypeDecl, typeDatabase);
            bool leaseSelf = !pinValueSelf && ParentExposesPayloadSafeHandle(parentTypeDecl, typeDatabase);
            pinvokeParams.Add(leaseSelf ? $"{LeasedSafeHandleType} self_" : "IntPtr self_");
            if (isExtension)
            {
                // Extension-method path: receiver is an explicit `this {ConcreteParent} self`
                // first public parameter. `Payload` is the public SafeHandle on the generated
                // wrapper; the ISwiftObject cast is the unleased fallback for the handle-accessor
                // flavors, where `SwiftHandle` is an explicit interface impl rather than a
                // public member.
                var concreteParentCs = BuildConcreteParentCsharpName(parentTypeDecl, pairing, typeDatabase);
                publicParams.Insert(0, $"this {concreteParentCs} self");
                if (pinValueSelf)
                {
                    // A recovered CSM property getter can now run on a fully constructed frozen
                    // generic value receiver. Borrow the extension argument's actual inline bytes
                    // for the duration of the call, matching PropertyWrapperEmitter's in-body
                    // `fixed (&this)` carrier. Method CSM remains deliberately refused for this
                    // receiver shape: only the property recovery path owns this contract.
                    // A by-value method parameter is already a fixed expression; taking its
                    // address directly is legal for this unmanaged inline projection and avoids
                    // CS0213 (which a redundant `fixed (&self)` statement would produce).
                    callArgs.Add("(IntPtr)(&self)");
                    needsUnsafe = true;
                }
                else
                {
                    callArgs.Add(leaseSelf
                        ? "self.Payload"
                        : LiveHandleExpressions.SwiftObject("self"));
                    if (!leaseSelf)
                        heldOwners.Add("self");
                }
            }
            else
            {
                // In-body self-arg. The backing field name is not uniform across flavors — a
                // class keeps `_handle`, a struct/enum keeps `_payload`, and an ObjC-rooted class
                // has neither (its handle IS NSObject.Handle). The leased path therefore reads a
                // class's public `Payload` property (its field is `_handle`, so there is nothing
                // shorter to name) and a struct/enum host's `_payload` field directly — the same
                // SafeHandle instance `Payload` returns, so both forms lease identically. The
                // unleased path keeps the IntPtr-typed GetSwiftHandle() accessor that is emitted
                // for ObjC-rooted classes too.
                string selfExpr;
                if (leaseSelf)
                    selfExpr = isClass ? "Payload" : "_payload";
                else
                    selfExpr = isClass ? LiveHandleExpressions.SwiftObject("this") : LiveHandleExpressions.SafeHandle("_payload");
                callArgs.Add(selfExpr);
                if (!leaseSelf)
                    heldOwners.Add("this");
            }
        }

        // Throwing method: append the `out IntPtr errorPtr` parameter last so the P/Invoke
        // matches the Swift wrapper's errorOut position. The param name is reserved
        // (errorPtrName) so a user param literally named `errorPtr` does not duplicate it.
        bool throws = method.Throws;
        if (throws)
        {
            pinvokeParams.Add($"out IntPtr {errorPtrName}");
            callArgs.Add($"out var {errorPtrName}");
        }

        // Determine C# return type
        string csReturnType = "void";
        if (isConstructor)
        {
            // Extension-class constructors (static factory on closed generic parent)
            // return the closed parent type, e.g. `GenericContainer<SongItem>`.
            csReturnType = isExtension
                ? BuildConcreteParentCsharpName(parentTypeDecl, pairing, typeDatabase)
                : ResolveParentCSharpTypeRef(parentTypeDecl, typeDatabase);
        }
        else if (!isVoidReturn)
        {
            if (returnsGenericParam)
            {
                csReturnType = ResolveConformerCSharpTypeRef(returnConformer!, typeDatabase);
                // A scalar result is read out of the result buffer through a pointer.
                if (IsStdlibScalarConformer(returnConformer))
                    needsUnsafe = true;
            }
            else if (isStringReturn)
                csReturnType = "string";
            else
            {
                // Composite return types that carry pairing generics (e.g.
                // `HashedAuthenticationCode<H>` on `HMAC<H>.authenticationCode`) or a literal
                // `Self` (e.g. `EnumeratedCursor<Self>` on `Cursor.enumerated()`) must have
                // those generics — and `Self` → the closed parent — substituted before the C#
                // type is resolved; otherwise an unresolved `H`/`Self` leaks into the public
                // signature and Roslyn reports CS0246. Mirrors the Swift-side substitution used
                // for `initializeMemory(as:)` at the result-pointer path.
                var returnTypeSpec = method.CSSignature.First().SwiftTypeSpec;
                var substitutedReturn = SubstituteSelfAndPairingGenericsInTypeSpec(returnTypeSpec, parentTypeDecl, pairing, method);
                csReturnType = returnsObjCObject
                    ? objcReturnType!
                    : ResolvePublicCSharpType(substitutedReturn, typeDatabase);
            }
        }

        // Marshal/size type for indirect results defaults to the public return type and
        // diverges only for inline value structs with an idiomatic projection: the public
        // surface becomes the idiomatic type (Foundation.Data -> byte[]) while the wire is
        // sized and marshaled on the ISwiftObject type (Swift.Foundation.Data). This mirrors
        // DataProjection.PublicType / PInvokeType in the main emitter path -- so a concrete
        // overload returning Data presents `byte[]` (a drop-in for the generic stub it
        // shadows) instead of leaking the raw Swift.Foundation.Data value type and losing
        // overload-resolution compatibility with that stub.
        string csReturnMarshalType = csReturnType;
        string returnProjectionSuffix = string.Empty;
        if (!isVoidReturn && !isConstructor && !returnsGenericParam && !isStringReturn)
        {
            var inlineReturnSpec = SubstituteSelfAndPairingGenericsInTypeSpec(
                method.CSSignature.First().SwiftTypeSpec, parentTypeDecl, pairing, method);
            if (inlineReturnSpec is NamedTypeSpec inlineReturnNamed
                && InlineSwiftStructAllowlist.TryGetValue(inlineReturnNamed.Name, out var inlineReturnInfo)
                && inlineReturnInfo.IdiomaticPublicType is { } idiomaticReturnType)
            {
                // Allowlist bypasses the recording projection path — a supplement-homed marshal
                // type (Swift.Foundation.*) must record the SwiftBindings.Apple reference.
                if (inlineReturnInfo.CSharpType.StartsWith("global::Swift.Foundation.", StringComparison.Ordinal))
                    AppleSupplementReferences.Record(inlineReturnNamed.Name, "ConcreteProtocolSpecializationEmitter:InlineStructReturn");
                csReturnMarshalType = inlineReturnInfo.CSharpType;
                csReturnType = idiomaticReturnType;
                returnProjectionSuffix = inlineReturnInfo.MarshalToPublicSuffix ?? string.Empty;
            }
            else if (existentialArrayReturn is { } existentialArray)
            {
                csReturnMarshalType = existentialArray.MarshalType;
                csReturnType = existentialArray.PublicType;
                returnProjectionSuffix = existentialArray.ProjectionSuffix;
            }
        }

        string pinvokeReturn;
        if (isConstructor)
        {
            pinvokeReturn = isClass ? "IntPtr" : "void"; // struct ctors use result pointer
        }
        else if (isVoidReturn || isStringReturn || needsResultPtr)
            pinvokeReturn = "void";
        else if (returnsGenericParam)
        {
            // All conformers return via IntPtr — even frozen structs are C# classes with SafeHandle
            pinvokeReturn = "IntPtr";
        }
        else
        {
            // Direct primitive return: match the Swift primitive's C# projection (byte,
            // short, int, float, …) so (a) Roslyn accepts the bare `return pinvokeCall`
            // statement without an explicit cast and (b) the P/Invoke honors the actual
            // ABI size rather than always reading an 8-byte IntPtr. Non-primitive direct
            // returns (ObjC handles, payload handles) stay on IntPtr.
            // `Swift.Int` projects to `nint`, which is the same storage as IntPtr — both
            // paths are byte-compatible, but routing through GetPInvokePrimitiveType keeps
            // the signature honest and avoids surprise on 32-bit platforms. Bool keeps its
            // dedicated branch because PInvokeEmitHelper emits `[MarshalAs(U1)]` for bool
            // and the primitive helper would return "bool" without the marshalling hint.
            var returnTypeSpec = method.CSSignature.First().SwiftTypeSpec;
            if (MarshallingHelpers.IsBoolType(returnTypeSpec))
            {
                pinvokeReturn = "bool";
            }
            else if (returnTypeSpec is NamedTypeSpec rn &&
                MarshallingHelpers.IsSwiftPrimitive(rn.Name))
            {
                pinvokeReturn = MethodClosureBridge.GetPInvokePrimitiveType(returnTypeSpec);
            }
            else if (directReturnMapping is not null &&
                directReturnMapping.Kind == CdeclReturnKind.SimpleEnum)
            {
                // SimpleEnum @_cdecl returns the raw value type (Int8/UInt8/.../Int).
                // The P/Invoke signature must match so C# doesn't read past the ABI
                // return slot. Falls back to `int` when the TypeRecord is unavailable.
                pinvokeReturn = typeDatabase.TryGetTypeRecord(returnTypeSpec, out var enumRecord)
                    ? EnumHandler.GetCSharpEnumUnderlyingType(enumRecord.RawValueTypeName)
                    : "int";
            }
            else
            {
                pinvokeReturn = "IntPtr";
            }
        }

        // --- Emit error-helper P/Invokes (SBW_GetErrorDescription / SBW_ReleaseError) ---
        // Emitted once per enclosing C# class. Match the typeKey that
        // WrapperEmitter.Marshalling uses (SwiftTypeName.ModuleQualifiedName) so when an
        // existing generic-throwing fallback already emitted the helpers into the same
        // class body, CSM's second pass treats them as already-emitted and does not
        // produce a duplicate partial that tanks the `LibraryImportGenerator` analyzer.
        // Extension CSM lives in its own per-parent-conformer partial class, so its key
        // must be distinct from the parent type's key.
        if (throws)
        {
            string csTypeKey;
            if (isExtension)
            {
                var parentTupleNames = pairing
                    .Where(p => p.Param.IsParentGeneric)
                    .Select(p => SanitizeTypeName(p.Conformer.CSharpType));
                csTypeKey = $"{parentTypeDecl.Name}{string.Concat(parentTupleNames)}CsmExtensions";
            }
            else
            {
                csTypeKey = parentTypeDecl.SwiftTypeName?.ModuleQualifiedName ?? parentTypeDecl.Name;
            }

            ErrorDescriptionEmitter.EmitCSharpBaseErrorPInvokesIfNeeded(
                csWriter, csTypeKey, moduleName, wrapperLibPath,
                pInvokeHelperContext: null, emissionContext);
        }

        // --- Emit P/Invoke ---
        csWriter.WriteLine();
        // P/Invoke needs the same OS guard as the public caller so CA1416 matches up when
        // the wrapper is stripped into a platform-specific assembly.
        AvailabilityAttributeEmitter.EmitSupportedOSPlatformsFromAnnotations(
            csWriter, mergedAvailability, parentTypeDecl.AvailabilityAnnotations);
        PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
        {
            LibraryPath = wrapperLibPath,
            EntryPoint = cdeclSymbol,
            MethodName = cdeclSymbol,
            ReturnType = pinvokeReturn,
            ParametersString = string.Join(", ", pinvokeParams),
            CallingConvention = PInvokeCallingConvention.Cdecl,
            Visibility = PInvokeVisibility.Internal
        });

        // --- Emit public method ---
        csWriter.WriteLine();
        // Extension methods live in a non-generic static partial class, so they MUST be
        // `static` regardless of whether the underlying Swift method is instance or static.
        var staticStr = (isStatic || isExtension) ? "static " : "";
        var unsafeStr = needsUnsafe ? "unsafe " : "";
        var pairingDoc = string.Join(", ", pairing.Select(p => p.Conformer.CSharpType));
        csWriter.WriteLine($"/// <summary>Concrete specialization for {XmlDocCommentEmitter.XmlEscape(pairingDoc)}.</summary>");
        AvailabilityAttributeEmitter.EmitSupportedOSPlatformsFromAnnotations(
            csWriter, mergedAvailability, parentTypeDecl.AvailabilityAnnotations);
        csWriter.WriteLine($"public {unsafeStr}{staticStr}{csReturnType} {methodName}({string.Join(", ", publicParams)})");
        RecordSpecialization(emissionContext, method, parentTypeDecl, pairing, extensionClassName,
            methodName, publicParams.Select(DeclaredParameterType), cdeclSymbol, typeDatabase);
        csWriter.WriteLine("{");
        csWriter.Indent++;
        AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(
            csWriter, mergedAvailability,
            $"{parentTypeDecl.Name}.{methodName}");

        // A ~Copyable receiver whose value an earlier `consuming` member moved out must not reach
        // Swift again. A `consuming` member moves the value out before the Swift body runs, so the
        // handle is marked consumed however the call exits; the SafeHandle then frees the empty
        // buffer without destroying the value a second time.
        bool nonCopyableSelf = !isStatic && !isConstructor && !isClass
            && WrapperValidation.IsNonCopyableStructParent(parentTypeDecl);
        bool consumesSelf = nonCopyableSelf && method.IsConsuming;
        var selfPayload = isExtension ? "self.Payload" : "_payload";
        if (nonCopyableSelf)
        {
            csWriter.WriteLine($"if ({selfPayload}.IsConsumed)");
            csWriter.WriteLine($"    throw new global::System.ObjectDisposedException({(isExtension ? "self.GetType().Name" : "GetType().Name")}, \"This ~Copyable value was already consumed by a `consuming` method; further use is invalid.\");");
        }
        if (consumesSelf)
        {
            csWriter.WriteLine("try");
            csWriter.WriteLine("{");
            csWriter.Indent++;
        }

        // Build P/Invoke call
        var pinvokeCallArgs = new List<string>();
        if (needsResultPtr || isStringReturn)
            pinvokeCallArgs.Add(resultPtrName);
        pinvokeCallArgs.AddRange(callArgs);

        string pinvokeCall = $"{cdeclSymbol}({string.Join(", ", pinvokeCallArgs)})";

        // Cleanup discrimination for resultPtr by return-type shape (see
        // WriteNewFromPayloadFrozenStruct / WriteNewFromPayloadNonFrozenStruct):
        //   1. Direct-wrap (non-frozen struct, complex enum): NewFromPayload stores the
        //      wire handle into a SwiftSafeHandle. Ownership transfers — caller MUST NOT
        //      free resultPtr (the SafeHandle's ReleaseHandle calls NativeMemory.Free).
        //      Match the allocator: NativeMemory.Alloc.
        //   2. Copy-out (frozen + RequiresMemoryManagement, IsFrozenStructProjectedAsClass):
        //      NewFromPayload allocates a fresh buffer and InitializeWithCopy's into it.
        //      The wire buffer is independent and still holds +1 retains on internal refs.
        //      Caller MUST run VWT Destroy on the wire then Free it.
        //   3. Pure value (frozen, no RequiresMemoryManagement): NewFromPayload does
        //      `*(T*)handle` — a byte copy with no retain semantics. Caller frees the wire.
        //   4. Class conformer (returnsGenericParam only — class parents take no resultPtr):
        //      Swift writes the class pointer into resultPtr via `initializeMemory` (the carrier
        //      owns the +1). C# reads the slot's contents via MarshalOwnedClassFromSlot and adopts
        //      that +1, then raw-frees the one-word carrier below. Keeps the alloc-then-free shape
        //      (a class carrier has no internal refs to VWT-Destroy); only the marshal call differs
        //      from the pure-value path (was wrapping the carrier address as the
        //      instance pointer → use-after-free on the carrier + leak of the real instance).
        // Class constructors take no resultPtr (direct UnsafeMutableRawPointer return) and
        // are excluded. String returns copy out via ReadUtf8Slice.
        //
        // Soundness: when a conformer/parent's TypeRecord can't be resolved, fall back to
        // the `ClassifyConformerForCSharp` category — same source preflight uses to admit
        // the pairing. Returning to a "silently default to direct-wrap" path would leak
        // frozen-with-memory conformers via the wire's +1 retains.
        bool returnTypeIsDirectWrap = false;
        bool returnTypeNeedsWireDestroy = false;
        // Class conformer carrier (returnsGenericParam only): the Swift wrapper stores the
        // instance pointer INTO resultPtr via initializeMemory, so the carrier owns the +1 and
        // C# must read the slot's contents (MarshalOwnedClassFromSlot), not wrap the carrier
        // address. Keeps the alloc+raw-free shape (a class carrier is one word, no internal
        // refs to VWT-Destroy); only the marshal call differs.
        bool returnTypeIsClassCarrier = false;
        if (needsResultPtr)
        {
            TypeRecord? returnRecord = null;
            if (isConstructor && parentTypeDecl.SwiftTypeName != null)
            {
                typeDatabase.TryGetTypeRecord(parentTypeDecl.SwiftTypeName, out returnRecord);
            }
            else if (returnsGenericParam)
            {
                if (returnConformer?.SwiftType != null)
                    typeDatabase.TryGetTypeRecord(returnConformer.SwiftType, out returnRecord);
                if (returnRecord == null && returnConformer != null)
                {
                    // Unresolved record: defer to the structural classifier (same logic
                    // that admitted the pairing at preflight). NonFrozenStruct/complex-enum
                    // categories take ownership-transfer; Class takes the legacy alloc+free
                    // shape (see contract #4 above); everything else stays pure-value.
                    var category = ClassifyConformerForCSharp(returnConformer, typeDatabase);
                    returnTypeIsDirectWrap = category == ConformerCategory.NonFrozenStruct;
                    returnTypeIsClassCarrier = category == ConformerCategory.Class;
                }
            }
            else
            {
                var lookupSpec = SubstitutePairingGenericsInTypeSpec(method.CSSignature.First().SwiftTypeSpec, pairing, method);
                typeDatabase.TryGetTypeRecord(lookupSpec, out returnRecord);
            }
            if (returnRecord != null)
            {
                bool isNonFrozenStruct = returnRecord.Kind == TypeRecordKind.Struct
                    && !MarshallingHelpers.IsTypeFrozen(returnRecord);
                bool isComplexEnum = returnRecord.Kind == TypeRecordKind.Enum
                    && !returnRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum);
                returnTypeIsDirectWrap = isNonFrozenStruct || isComplexEnum;
                returnTypeNeedsWireDestroy = MarshallingHelpers.IsFrozenStructProjectedAsClass(returnRecord);
                // Only generic-param returns store a class instance into the carrier; class
                // parents take no resultPtr (direct class-pointer return), so gate on returnsGenericParam.
                returnTypeIsClassCarrier = returnsGenericParam && returnRecord.Kind == TypeRecordKind.Class;
            }
        }
        bool needsResultPtrOwnershipTransfer = needsResultPtr && returnTypeIsDirectWrap;
        bool needsResultPtrDestroyWireRetains = needsResultPtr && !needsResultPtrOwnershipTransfer && returnTypeNeedsWireDestroy;
        if (needsResultPtr || isStringReturn)
        {
            if (isStringReturn)
            {
                // SBW_Utf8Slice is exactly 2 machine words
                csWriter.WriteLine($"IntPtr {resultPtrName} = global::System.Runtime.InteropServices.Marshal.AllocHGlobal(nint.Size * 2);");
            }
            else if (returnsGenericParam && IsStdlibScalarConformer(returnConformer))
            {
                // A standard-library scalar conformer: Swift writes the scalar's bytes, which are
                // the .NET primitive's, so the buffer is the primitive's size.
                csWriter.WriteLine($"IntPtr {resultPtrName} = global::System.Runtime.InteropServices.Marshal.AllocHGlobal(global::System.Runtime.CompilerServices.Unsafe.SizeOf<{csReturnMarshalType}>());");
            }
            else if (needsResultPtrOwnershipTransfer)
            {
                // NativeMemory.Alloc matches the allocator that SwiftSafeHandle.ReleaseHandle
                // frees with (NativeMemory.Free). The (IntPtr)(void*) cast requires an unsafe
                // context; methods taking only handle/blittable args aren't marked unsafe,
                // so wrap the alloc in a local unsafe block.
                //
                // Ownership of this buffer moves to the returned SafeHandle at the marshal call
                // and nowhere earlier, so the finally below frees it on every path that does NOT
                // reach that handoff — a Swift error, and, crucially, an exception raised before
                // native code is even entered (the SafeHandle marshaller rejects a disposed
                // argument with ObjectDisposedException between this allocation and the call).
                // The flag, rather than a bare catch, keeps the success path's handoff intact:
                // once the handle owns the buffer, freeing it here would be a double free.
                csWriter.WriteLine($"IntPtr {resultPtrName};");
                csWriter.WriteLine($"unsafe {{ {resultPtrName} = (IntPtr)global::System.Runtime.InteropServices.NativeMemory.Alloc((nuint)SwiftMarshal.GetSwiftTypeSize<{csReturnMarshalType}>()); }}");
                csWriter.WriteLine($"bool {resultPtrOwnedName} = false;");
            }
            else
            {
                // Struct constructor or other alloc+free case.
                csWriter.WriteLine($"IntPtr {resultPtrName} = global::System.Runtime.InteropServices.Marshal.AllocHGlobal(SwiftMarshal.GetSwiftTypeSize<{csReturnMarshalType}>());");
            }
            csWriter.WriteLine("try");
            csWriter.WriteLine("{");
            csWriter.Indent++;
        }

        // Prelude locals (byte[] allocations for Utf8Slice params) must precede the
        // fixed-block stack so the `fixed (... = local)` source binding resolves.
        foreach (var preludeStmt in preludeLocals)
            csWriter.WriteLine(preludeStmt);

        // Emit nested fixed statements (if any) wrapping the pinvoke call + marshalling.
        // Holding pins across the marshal is harmless — the Swift side copied any pinned
        // byte[] into a Data it owns before the wrapper returned, and the marginal
        // cost of keeping the pin a few instructions longer is not worth the complexity
        // of splitting the call and the marshal.
        LiveHandleExpressions.WriteHeldRegion(csWriter, heldOwners, () =>
        {
            foreach (var fixedStmt in fixedStatements)
            {
                csWriter.WriteLine(fixedStmt);
                csWriter.WriteLine("{");
                csWriter.Indent++;
            }

            // For throws, all direct-return shapes must capture the P/Invoke result into a local
            // so the errorPtr check can run *after* the call but *before* we use the result.
            // The error check never falls through — it throws — so using its result inline as the
            // return expression is unsafe.
            //
            // The ownership-transfer arm needs no special free here: the check throws before the
            // marshal call sets the ownership flag, so the finally below reclaims the buffer on
            // this path exactly as it does on every other pre-handoff throw.
            //
            // A plain `throws` carries no static error type, but the module may still have
            // Error-conforming types registered. When it does, the raw error box goes through the
            // module's registry helper, which classifies it and returns SwiftException<TError> with
            // the marshalled payload, or the untyped SwiftException when nothing matched — the same
            // shape the member routes surface, so a consumer sees one typed exception for a given
            // Swift error regardless of which route reached it. Either shape owns the box and releases
            // it once, on finalization, and the classification runs before the exception exists, so the
            // throw itself still performs no P/Invoke. Without a registry the check keeps the untyped
            // single source (SwiftMarshal.ThrowSwiftError), whose SwiftException still carries the live
            // error box on .ErrorHandle.
            var errorRegistryRef = ErrorRegistryHelperEmitter.GetSyncDispatchHelperReference(
                method.ModuleDecl?.Name, emissionContext);
            string errorCheck = throws
                ? (errorRegistryRef != null
                    ? $"if ({errorPtrName} != IntPtr.Zero) throw {errorRegistryRef}.CreateSyncException({errorPtrName}, SBW_GetErrorDescription({errorPtrName}), SBW_ReleaseError);"
                    : $"if ({errorPtrName} != IntPtr.Zero) SwiftMarshal.ThrowSwiftError({errorPtrName}, SBW_GetErrorDescription({errorPtrName}), SBW_ReleaseError);")
                : string.Empty;

            if (isConstructor)
            {
                if (isClass)
                {
                    // Constructor. On the class itself, csReturnType is the enclosing class, so its
                    // private (SwiftHandle) ctor is visible. A generic parent's closed-tuple factory
                    // lives in a sibling *CsmExtensions class instead, where that ctor is not visible:
                    // it goes through MarshalFromSwiftObject<T> (T.NewFromPayload), which adopts the
                    // initializer's +1 exactly as the ctor does.
                    string Construct(string handleExpr) => isExtension
                        ? $"return SwiftMarshal.MarshalFromSwiftObject<{csReturnType}>({handleExpr});"
                        : $"return new {csReturnType}(new Swift.Runtime.SwiftHandle({handleExpr}));";
                    if (throws)
                    {
                        csWriter.WriteLine($"var {resultLocalName} = {pinvokeCall};");
                        csWriter.WriteLine(errorCheck);
                        csWriter.WriteLine(Construct(resultLocalName));
                    }
                    else
                    {
                        csWriter.WriteLine(Construct(pinvokeCall));
                    }
                }
                else
                {
                    // Struct constructor: call writes into resultPtr, then marshal back.
                    // Constructors are projection-excluded (the byte[]-projection block above is
                    // !isConstructor-gated), so csReturnType is the ISwiftObject marshal type here
                    // and no .ToByteArray()-style suffix applies -- a Data initializer returns a Data,
                    // not its byte projection. Only the method path below (needsResultPtr) can diverge
                    // public-vs-wire, which is why it uses csReturnMarshalType + returnProjectionSuffix.
                    csWriter.WriteLine($"{pinvokeCall};");
                    if (throws) csWriter.WriteLine(errorCheck);
                    if (needsResultPtrDestroyWireRetains)
                    {
                        // Frozen-with-memory parent: NewFromPayload copies into its own buffer
                        // (InitializeWithCopy bumps internal refs). Release the wire's +1 on
                        // internal refs before the finally Free reclaims the wire buffer —
                        // otherwise the retained inner allocations leak per call.
                        csWriter.WriteLine($"var {resultLocalName} = SwiftMarshal.MarshalFromSwift<{csReturnType}>({resultPtrName});");
                        csWriter.WriteLine($"SwiftMarshal.DestroyWireBufferRetains<{csReturnType}>({resultPtrName});");
                        csWriter.WriteLine($"return {resultLocalName};");
                    }
                    else if (needsResultPtrOwnershipTransfer)
                    {
                        EmitOwnershipTransferReturn(csWriter, csReturnType, string.Empty, resultPtrName, resultLocalName, resultPtrOwnedName);
                    }
                    else
                    {
                        csWriter.WriteLine($"return SwiftMarshal.MarshalFromSwift<{csReturnType}>({resultPtrName});");
                    }
                }
            }
            else if (isVoidReturn)
            {
                csWriter.WriteLine($"{pinvokeCall};");
                if (throws) csWriter.WriteLine(errorCheck);
            }
            else if (isStringReturn)
            {
                csWriter.WriteLine($"{pinvokeCall};");
                if (throws) csWriter.WriteLine(errorCheck);
                csWriter.WriteLine($"return SwiftMarshal.ReadUtf8Slice({resultPtrName});");
            }
            else if (needsResultPtr)
            {
                csWriter.WriteLine($"{pinvokeCall};");
                if (throws) csWriter.WriteLine(errorCheck);
                if (returnsGenericParam && IsStdlibScalarConformer(returnConformer))
                {
                    // A standard-library scalar conformer holds no reference: read its bytes.
                    csWriter.WriteLine($"return *({csReturnMarshalType}*){resultPtrName};");
                }
                else if (needsResultPtrDestroyWireRetains)
                {
                    // Frozen-with-memory return type: see struct-constructor branch above.
                    csWriter.WriteLine($"var {resultLocalName} = SwiftMarshal.MarshalFromSwift<{csReturnMarshalType}>({resultPtrName});");
                    csWriter.WriteLine($"SwiftMarshal.DestroyWireBufferRetains<{csReturnMarshalType}>({resultPtrName});");
                    csWriter.WriteLine($"return {resultLocalName}{returnProjectionSuffix};");
                }
                else if (returnTypeIsClassCarrier)
                {
                    // Class conformer: Swift's initializeMemory stored the instance
                    // pointer INTO the carrier with a +1. Read the slot's contents and adopt that +1
                    // (no extra retain); the carrier word is raw-freed below in finally.
                    csWriter.WriteLine($"return SwiftMarshal.MarshalOwnedClassFromSlot<{csReturnMarshalType}>({resultPtrName}){returnProjectionSuffix};");
                }
                else if (returnProjectionSuffix.Length > 0)
                {
                    // An inline-struct carrier (Foundation.Data today) read out by value: the marshalled
                    // C# struct is a bitwise view of the buffer, so the +1 Swift initialized the buffer
                    // with (Data's out-of-line __DataStorage, for a payload past the inline threshold)
                    // still belongs to the buffer. Freeing the buffer alone releases nothing.
                    //
                    // The projection suffix converts the value into an owned managed representation
                    // (byte[]), so the Swift value is fully consumed here and the buffer can be
                    // released — but WHETHER it must be is the carrier's declared
                    // PayloadConstructionSemantics, not something to re-derive from the return shape:
                    // the seam destroys for a by-value (Inline) or copying carrier and leaves an
                    // adopting one alone. The storage free stays with the finally below.
                    csWriter.WriteLine($"var {resultLocalName} = SwiftMarshal.MarshalFromSwift<{csReturnMarshalType}>({resultPtrName});");
                    csWriter.WriteLine($"var {resultLocalName}Projected = {resultLocalName}{returnProjectionSuffix};");
                    csWriter.WriteLine($"TypeMetadata.TryGetTypeMetadata<{csReturnMarshalType}>(out var {resultLocalName}Meta);");
                    csWriter.WriteLine($"SwiftMarshal.ReleaseIndirectResultValue({resultPtrName}, typeof({csReturnMarshalType}), {resultLocalName}Meta, valueEscapesSeam: false);");
                    csWriter.WriteLine($"return {resultLocalName}Projected;");
                }
                else if (needsResultPtrOwnershipTransfer)
                {
                    EmitOwnershipTransferReturn(csWriter, csReturnMarshalType, returnProjectionSuffix, resultPtrName, resultLocalName, resultPtrOwnedName);
                }
                else
                {
                    csWriter.WriteLine($"return SwiftMarshal.MarshalFromSwift<{csReturnMarshalType}>({resultPtrName}){returnProjectionSuffix};");
                }
            }
            else if (returnsGenericParam)
            {
                // Unreachable in practice: returnsGenericParam forces needsResultPtr above.
                // Kept for parity with the pre-throws shape table.
                csWriter.WriteLine($"return {pinvokeCall};");
            }
            else
            {
                // Direct @_cdecl return. Capture into a local so:
                //   1. the errorPtr check can run before using _result (throws path)
                //   2. the directReturnMapping-based projection converts the raw ABI value
                //      (raw scalar for SimpleEnum, IntPtr for ClassPointer, nullable IntPtr
                //      for OptionalClassPointer) back to the public C# type.
                // Mirrors the Swift side's unconditional EmitCdeclDirectReturn — non-Direct
                // kinds need the conversion whether or not the method throws, because the
                // Swift @_cdecl ABI is identical across both paths. For CdeclReturnKind.Direct
                // the switch falls through to `return _result;`, equivalent to the prior
                // inline `return pinvokeCall;`.
                csWriter.WriteLine($"var {resultLocalName} = {pinvokeCall};");
                if (throws) csWriter.WriteLine(errorCheck);
                switch (directReturnMapping?.Kind)
                {
                    case CdeclReturnKind.SimpleEnum:
                        csWriter.WriteLine($"return ({csReturnType}){resultLocalName};");
                        break;
                    case CdeclReturnKind.ClassPointer:
                        // A direct class-pointer return may name a class from ANOTHER module
                        // (e.g. an API-client library's method returning its networking dependency's NetKit.Session). That class's
                        // SwiftHandle-taking constructor is `private`, so `new Foreign(new
                        // SwiftHandle(...))` fails cross-module with CS1729. Route through
                        // MarshalFromSwiftObject<T>, which calls the PUBLIC static
                        // T.NewFromPayload — ownership-equivalent (both adopt the returned +1)
                        // and cross-module-safe. Mirrors the non-specialized member path.
                        csWriter.WriteLine(returnsObjCObject
                            ? $"return {MarshallingHelpers.FormatObjCBridgeCall(csReturnType, resultLocalName, nonNull: true, ownsReference: true)};"
                            : $"return SwiftMarshal.MarshalFromSwiftObject<{csReturnType}>({resultLocalName});");
                        break;
                    case CdeclReturnKind.OptionalClassPointer:
                        // csReturnType is `MyClass?` — strip the `?` for the marshal type. Same
                        // cross-module rationale as ClassPointer above (NewFromPayload, not the
                        // private ctor); a null pointer projects to a null reference.
                        csWriter.WriteLine(returnsObjCObject
                            ? $"return {resultLocalName} == IntPtr.Zero ? null : {MarshallingHelpers.FormatObjCBridgeCall(csReturnType.TrimEnd('?'), resultLocalName, ownsReference: true)};"
                            : $"return {resultLocalName} == IntPtr.Zero ? null : SwiftMarshal.MarshalFromSwiftObject<{csReturnType.TrimEnd('?')}>({resultLocalName});");
                        break;
                    case CdeclReturnKind.OptionalErrorPointer:
                        // Optional<any Error> is a nullable owned error-box pointer, not an optional
                        // class bridged through NewFromPayload (that factory is intentionally borrowed).
                        csWriter.WriteLine($"return {resultLocalName} == IntPtr.Zero ? null : new Swift.Foundation.AnyError(new Swift.Runtime.ExistentialContainer1 {{ Payload0 = {resultLocalName} }}, ownsContainer: true);");
                        break;
                    default:
                        csWriter.WriteLine($"return {resultLocalName};");
                        break;
                }
            }

            // Close fixed blocks (reverse nesting order)
            for (int i = 0; i < fixedStatements.Count; i++)
            {
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }
        });

        if (needsResultPtr || isStringReturn)
        {
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine(needsResultPtrOwnershipTransfer
                ? $"finally {{ if (!{resultPtrOwnedName}) {{ unsafe {{ global::System.Runtime.InteropServices.NativeMemory.Free((void*){resultPtrName}); }} }} }}"
                : $"finally {{ global::System.Runtime.InteropServices.Marshal.FreeHGlobal({resultPtrName}); }}");
        }

        if (consumesSelf)
        {
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine($"finally {{ {selfPayload}.MarkConsumed(); }}");
        }

        csWriter.Indent--;
        csWriter.WriteLine("}");

        if (legacyMethodName != null)
        {
            EmitLegacyNameForwarder(csWriter, method, parentTypeDecl, extensionClassName, methodName, legacyMethodName,
                $"public {unsafeStr}{staticStr}{csReturnType}", publicParams, cdeclSymbol, emissionContext, mergedAvailability, typeDatabase);
        }

        method.MarkEmitted();
        return emittedOverloadKey;
    }

    /// <summary>
    /// Keeps a concrete method specialization reachable under the name it emitted as before it took
    /// the shared method name (<see cref="CsmMethodNames"/>): an obsolete forwarder of that name with
    /// the same parameters, written next to the member and recorded as a renamed forwarder to it.
    /// </summary>
    private static void EmitLegacyNameForwarder(
        CSharpWriter csWriter,
        MethodDecl method,
        TypeDecl parentTypeDecl,
        string? extensionClassName,
        string currentName,
        string legacyName,
        string modifiersAndReturnType,
        IReadOnlyList<string> publicParams,
        string entrySymbol,
        ModuleEmissionContext emissionContext,
        IReadOnlyList<AvailabilityAnnotation>? mergedAvailability,
        ITypeDatabase typeDatabase)
    {
        var arguments = publicParams.Select(declaration =>
        {
            var assignment = declaration.IndexOf(" = ", StringComparison.Ordinal);
            var tokens = (assignment >= 0 ? declaration[..assignment] : declaration).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var modifier = tokens[0] is "ref" or "out" or "in" ? tokens[0] + " " : "";
            return modifier + tokens[^1];
        });
        csWriter.WriteLine();
        csWriter.WriteLine($"[Obsolete(\"{UnsupportedSwiftTypeSupport.EscapeStringLiteral(WrapperEmitter.LegacySpecializationNameObsoleteMessage(currentName))}\")]");
        csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
        AvailabilityAttributeEmitter.EmitSupportedOSPlatformsFromAnnotations(
            csWriter, mergedAvailability, parentTypeDecl.AvailabilityAnnotations);
        csWriter.WriteLine($"{modifiersAndReturnType} {legacyName}({string.Join(", ", publicParams)}) => {currentName}({string.Join(", ", arguments)});");

        var parameterTypes = publicParams.Select(DeclaredParameterType).ToList();
        var parameters = $"({string.Join(",", parameterTypes)})";
        var key = extensionClassName is null
            ? ModuleEmissionContext.BuildApiManifestKey(parentTypeDecl, legacyName, parameters, typeDatabase)
            : $"{extensionClassName}.{legacyName}{parameters}";
        emissionContext.RecordSwiftDeclaration(key, method, typeDatabase,
            forwardsTo: $"{currentName}{parameters}", forwarderKind: SwiftDeclarationMapEmitter.RenamedForwarder,
            entrySymbol: entrySymbol);
    }

    /// <summary>
    /// Emits the return of an indirect result whose buffer the returned SafeHandle adopts.
    /// The marshal call is the ownership handoff, so the flag flips immediately after it and
    /// before the return — the enclosing finally frees the buffer while the flag is still
    /// false (any throw between the allocation and the handoff, including the SafeHandle
    /// marshaller's pre-native rejection of a disposed argument) and leaves it alone once the
    /// handle owns it. Emitting the marshal call inline in the `return` would leave nowhere to
    /// record the handoff.
    ///
    /// The flag is as precise as a call site can be: the adoption happens inside the marshal
    /// call, so a throw AFTER the SafeHandle is constructed but before that call returns (the
    /// dispose-scope registration failing to grow its list, i.e. an allocation failure) would be
    /// seen here as a pre-handoff throw and reclaim a buffer the handle also owns. Closing that
    /// last sliver needs a marshal entry point that consumes the buffer and reports adoption, not
    /// a flag at the call site; until then the always-reachable leak this replaces — one Dispose()
    /// on an argument is enough — is the failure worth preventing.
    /// </summary>
    private static void EmitOwnershipTransferReturn(
        CSharpWriter csWriter,
        string csMarshalType,
        string returnProjectionSuffix,
        string resultPtrName,
        string resultLocalName,
        string resultPtrOwnedName)
    {
        csWriter.WriteLine($"var {resultLocalName} = SwiftMarshal.MarshalFromSwift<{csMarshalType}>({resultPtrName});");
        csWriter.WriteLine($"{resultPtrOwnedName} = true;");
        csWriter.WriteLine($"return {resultLocalName}{returnProjectionSuffix};");
    }

    // ─── Classification helpers ──────────────────────────────────────

    private enum ConformerCategory
    {
        FrozenStruct,
        NonFrozenStruct,
        Class,
        // byte[] / [UInt8] — marshalled via (IntPtr, nint) pair with fixed(byte*) pin on
        // the C# side and a Data(bytes:count:) copy on the Swift side, which the callee
        // may keep. Never an indirect-result return type.
        RawBuffer,
        // Hand-written ISwiftObject value structs (currently only Foundation.Data). The
        // C# binding is a blittable struct rather than a class with SafeHandle, so the
        // generic-param marshalling pins via fixed(T*) + passes (IntPtr)p instead of
        // .Payload.DangerousGetHandle(). Allowlist-driven — future inline value structs
        // need explicit registration.
        InlineSwiftStruct,
        // Swift.String a module declares conforming to its own protocol (`extension String: P`,
        // ConcreteConformer.IsModuleDeclaredStdlibConformer): the C# `string` crosses as its
        // UTF-8 bytes (pointer, length) and Swift rebuilds the String from them. Not
        // ISwiftObject, so a generic return of one is refused by the indirect-result gate.
        Utf8String
    }

    // Per-entry metadata for the inline-struct allowlist.
    //
    // CSharpType:     fully-qualified C# type emitted for parameter declarations and the
    //                 `(IntPtr)(&v)` pin-pass. Generated binding files don't `using
    //                 Swift.Foundation`, so the value-type identity needs to be explicit.
    // IsISwiftObject: whether the C# type implements ISwiftObject. Controls eligibility
    //                 for the indirect-result return path: `SwiftMarshal.GetSwiftTypeSize<T>()`
    //                 is constrained to `T : ISwiftObject`, so non-ISwiftObject entries
    //                 (e.g. System.Guid) MUST be rejected by the indirect-result gate
    //                 in `CanEmitConcreteOverloadForPairing` even though they are valid
    //                 inline-struct parameter conformers.
    // IdiomaticPublicType: when set, a concrete CSM overload returning this type presents this
    //                 idiomatic type on its public surface (e.g. Foundation.Data -> byte[])
    //                 while the wire is still sized/marshaled on CSharpType. null means the
    //                 public surface is CSharpType (no projection). Mirrors DataProjection.PublicType.
    // MarshalToPublicSuffix: C# expression suffix converting a marshaled CSharpType value to
    //                 IdiomaticPublicType (e.g. ".ToByteArray()" for Data -> byte[]).
    private readonly record struct InlineSwiftStructInfo(string CSharpType, bool IsISwiftObject, string? IdiomaticPublicType = null, string? MarshalToPublicSuffix = null);

    /// <summary>
    /// Test-only contract assertion: returns whether the given Swift qualified name is a
    /// known inline-struct conformer whose C# binding implements ISwiftObject (and is
    /// therefore eligible for the indirect-result return path that relies on
    /// <c>SwiftMarshal.GetSwiftTypeSize&lt;T&gt;()</c>'s <c>T : ISwiftObject</c> constraint).
    /// Returns <c>(false, false)</c> for names not in the allowlist.
    /// </summary>
    internal static (bool IsInlineStruct, bool IsISwiftObject) GetInlineSwiftStructIndirectReturnEligibilityForTesting(string swiftQualifiedName)
        => InlineSwiftStructAllowlist.TryGetValue(swiftQualifiedName, out var info)
            ? (true, info.IsISwiftObject)
            : (false, false);

    /// <summary>
    /// Test-only contract assertion: returns the idiomatic public-surface projection for a
    /// known inline-struct conformer's indirect return -- the public type and the marshal-to-public
    /// suffix (e.g. Foundation.Data -> ("byte[]", ".ToByteArray()")). Returns (null, null) for
    /// names not in the allowlist or with no distinct projection (e.g. Foundation.UUID).
    /// </summary>
    internal static (string? PublicType, string? Suffix) GetInlineSwiftStructReturnProjectionForTesting(string swiftQualifiedName)
        => InlineSwiftStructAllowlist.TryGetValue(swiftQualifiedName, out var info)
            ? (info.IdiomaticPublicType, info.MarshalToPublicSuffix)
            : (null, null);

    /// <summary>
    /// Test-only contract assertion: whether <paramref name="record"/> (named by
    /// <paramref name="named"/>) projects to a C# value struct implementing ISwiftObject and so
    /// is eligible for the frozen-trivial CSM return/param paths (pin-and-pass + indirect-result).
    /// Delegates to <see cref="ProjectsAsBlittableValueStruct"/>.
    /// </summary>
    internal static bool ProjectsAsBlittableValueStructForTesting(NamedTypeSpec named, TypeRecord record)
        => ProjectsAsBlittableValueStruct(named, record);

    // Conformers whose C# binding is a blittable value-type (rather than a class with
    // SafeHandle) and therefore gets pin-and-pass marshalling instead of
    // `.Payload.DangerousGetHandle()`. Two flavors live here:
    //   • Hand-written ISwiftObject value structs we own (e.g. Foundation.Data → the
    //     Swift.Foundation.Data inline struct in Swift.Runtime). The NativeTypeName
    //     (NSData) is just how we bridge into Foundation, not a signal that the C# side
    //     lacks a pinnable layout. IsISwiftObject = true (eligible for indirect-return).
    //   • .NET built-in value types remapped from Foundation primitives (Foundation.UUID
    //     → System.Guid). Both Swift.Foundation.UUID (frozen 16-byte struct) and
    //     System.Guid (16-byte unmanaged struct) share the same byte-level layout under
    //     the convention `*(System.Guid*)uuidBytes` already used by
    //     ConstrainedExtensionEmitter's FoundationUUID return shape. Without this entry,
    //     the conformer falls into the FrozenStruct arm and emits
    //     `guid.Payload.DangerousGetHandle()` — CS1061 since Guid has no Payload.
    //     IsISwiftObject = false: indirect-result paths would emit
    //     `GetSwiftTypeSize<System.Guid>()` which fails the `T : ISwiftObject` constraint
    //     at compile time, so generic-return UUID specializations are rejected upstream
    //     by the indirect-result-is-ISwiftObject gate.
    private static readonly Dictionary<string, InlineSwiftStructInfo> InlineSwiftStructAllowlist = new(StringComparer.Ordinal)
    {
        ["Foundation.Data"] = new("global::Swift.Foundation.Data", IsISwiftObject: true, IdiomaticPublicType: "byte[]", MarshalToPublicSuffix: ".ToByteArray()"),
        ["Foundation.UUID"] = new("global::System.Guid", IsISwiftObject: false),
        // Standard-library scalars a module declares conforming to its own protocol
        // (`extension Int: P`, ConcreteConformer.IsModuleDeclaredStdlibConformer): each projects
        // to the .NET primitive of its own size, so `&arg` is the scalar's bytes and Swift reads
        // it back through `pointee`. Not ISwiftObject, so a generic return of one is refused
        // by the indirect-result gate rather than sized through GetSwiftTypeSize<T>().
        ["Swift.Bool"] = new("bool", IsISwiftObject: false),
        ["Swift.Int"] = new("nint", IsISwiftObject: false),
        ["Swift.UInt"] = new("nuint", IsISwiftObject: false),
        ["Swift.Int8"] = new("sbyte", IsISwiftObject: false),
        ["Swift.Int16"] = new("short", IsISwiftObject: false),
        ["Swift.Int32"] = new("int", IsISwiftObject: false),
        ["Swift.Int64"] = new("long", IsISwiftObject: false),
        ["Swift.UInt8"] = new("byte", IsISwiftObject: false),
        ["Swift.UInt16"] = new("ushort", IsISwiftObject: false),
        ["Swift.UInt32"] = new("uint", IsISwiftObject: false),
        ["Swift.UInt64"] = new("ulong", IsISwiftObject: false),
        ["Swift.Double"] = new("double", IsISwiftObject: false),
        ["Swift.Float"] = new("float", IsISwiftObject: false),
    };

    /// <summary>
    /// Whether <paramref name="conformer"/> is a standard-library scalar the module declares
    /// conforming to its own protocol. A generic result closed over one comes back through the
    /// result buffer as the scalar's bytes, which C# reads as the .NET primitive of the same size.
    /// </summary>
    private static bool IsStdlibScalarConformer(ConcreteSpecializationEngine.ConcreteConformer? conformer)
        => conformer is { IsModuleDeclaredStdlibConformer: true }
            && ConcreteSpecializationEngine.StdlibScalarConformers.Contains(conformer.SwiftQualifiedName);

    /// <summary>
    /// Whether <paramref name="conformer"/> is <c>Swift.String</c> conforming, by the module's own
    /// declaration, to its protocol. A generic result closed over it is returned as a string
    /// result is (UTF-8 bytes, read back by <c>ReadUtf8Slice</c>).
    /// </summary>
    private static bool IsStdlibStringConformer(ConcreteSpecializationEngine.ConcreteConformer? conformer)
        => conformer is { IsModuleDeclaredStdlibConformer: true }
            && string.Equals(conformer.SwiftQualifiedName, "Swift.String", StringComparison.Ordinal);

    /// <summary>
    /// Test-only: the C# type a standard-library scalar conformer is passed as, or null when
    /// <paramref name="swiftQualifiedName"/> is not one.
    /// </summary>
    internal static string? GetStdlibScalarConformerCSharpTypeForTesting(string swiftQualifiedName)
        => ConcreteSpecializationEngine.StdlibScalarConformers.Contains(swiftQualifiedName)
            && InlineSwiftStructAllowlist.TryGetValue(swiftQualifiedName, out var info)
            ? info.CSharpType
            : null;

    /// <summary>
    /// True when a frozen, trivially-copyable Swift struct projects to a C# value struct that
    /// implements ISwiftObject -- the shape eligible for CSM pin-and-pass parameter marshalling
    /// and indirect-result return marshalling (e.g. an ECDSA <c>signature(for:) -> ECDSASignature</c>).
    ///
    /// Such a struct is laid out inline (no SafeHandle/Buffer), so a parameter crosses the @_cdecl
    /// boundary as a pinned <c>(IntPtr)(&amp;v)</c> byte copy (Swift reads it back via
    /// <c>assumingMemoryBound(to:).pointee</c>) and a return is sized via <c>GetSwiftTypeSize&lt;T&gt;</c>
    /// and read back via <c>MarshalFromSwift&lt;T&gt;</c> (both constrained to <c>T : ISwiftObject</c>),
    /// then byte-copied with no retain semantics before the wire buffer is freed.
    ///
    /// Excludes types whose C# projection is NOT an inline ISwiftObject value struct:
    ///   - non-frozen / RequiresMemoryManagement structs (project to a class with SafeHandle/Buffer)
    ///   - NativeTypeName-remapped types (e.g. Foundation.UUID -> System.Guid) -- not ISwiftObject
    ///   - known Apple value types (CGFloat, simd_*) -- remapped to .NET primitives, handled separately
    ///   - ObjC-bridged / -bridgeable structs (cross as object pointers, not struct bytes)
    ///   - non-copyable (~Copyable) structs (a byte copy would violate move-only semantics)
    ///   - structs the pre-emission pass records as skipped (a frozen value struct whose Buffer
    ///     layout is indeterminate, or whose sub-word Optional&lt;primitive&gt; fields shift a
    ///     following field's byte offset, is recorded skipped and never declared) -- admitting one
    ///     would emit a CSM overload referencing a C# type that is never generated (CS0246). The
    ///     flag checks above cannot see this: such a struct is still frozen and non-RMM, so the
    ///     authoritative "will this type be emitted?" oracle is the skipped-type set, keyed by the
    ///     record's canonical declaration identity (the same key the member gate consults).
    /// </summary>
    private static bool ProjectsAsBlittableValueStruct(NamedTypeSpec named, TypeRecord record)
    {
        return record.Kind == TypeRecordKind.Struct
            && MarshallingHelpers.IsTypeFrozen(record)
            && !MarshallingHelpers.RequiresMemoryManagement(record)
            && record.NativeTypeName == null
            && !record.Flags.HasFlag(TypeRecordFlags.ObjCBridged)
            && !record.Flags.HasFlag(TypeRecordFlags.ObjCBridgeable)
            && !record.Flags.HasFlag(TypeRecordFlags.NonCopyable)
            && !TypeDatabaseExtensions.IsKnownAppleValueType(named)
            // A platform value projected onto a C# primitive (ObjCBool onto bool, URLError.Code
            // onto nint) has no ISwiftObject binding to size or marshal it.
            && SwiftLayoutResolver.ManagedPrimitiveScalar(record.CSharpTypeName.FullyQualifiedName) is null
            && !ReportCollector.IsTypeSkipped(record.SwiftTypeName);
    }

    private static ConformerCategory ClassifyConformerForSwiftParam(
        ConcreteSpecializationEngine.ConcreteConformer conformer,
        ITypeDatabase typeDatabase)
    {
        // byte[] / [UInt8]: hint-only conformers have SwiftType == null because
        // SwiftTypeName.FromModuleQualifiedName can't parse generic types. Detect via the
        // C# array suffix.
        if (conformer.CSharpType != null &&
            conformer.CSharpType.EndsWith("[]", StringComparison.Ordinal))
            return ConformerCategory.RawBuffer;

        if (InlineSwiftStructAllowlist.ContainsKey(conformer.SwiftQualifiedName))
            return ConformerCategory.InlineSwiftStruct;

        if (conformer.IsModuleDeclaredStdlibConformer
            && string.Equals(conformer.SwiftQualifiedName, "Swift.String", StringComparison.Ordinal))
            return ConformerCategory.Utf8String;

        if (conformer.SwiftType == null) return ConformerCategory.FrozenStruct; // Hint-based, assume primitive

        if (typeDatabase.TryGetTypeRecord(conformer.SwiftType, out var record))
        {
            if (record.Kind == TypeRecordKind.Class) return ConformerCategory.Class;
            if (record.Flags.HasFlag(TypeRecordFlags.Frozen)) return ConformerCategory.FrozenStruct;
            return ConformerCategory.NonFrozenStruct;
        }

        // ABI-indexed conformers without type records: use pointer indirection as safe default.
        // Direct passing can fail if the type isn't @_cdecl-compatible (e.g., non-ObjC enums).
        return ConformerCategory.NonFrozenStruct;
    }

    private static ConformerCategory ClassifyConformerForCSharp(
        ConcreteSpecializationEngine.ConcreteConformer conformer,
        ITypeDatabase typeDatabase) =>
        ClassifyConformerForSwiftParam(conformer, typeDatabase);

    internal enum StructuralEmitReject { None, NestedType, ObjCBridged, NonISwiftObjectConformer, BlittableStructProjection, WithdrawnType }

    // Per-conformer structural gate used by TryEmitConcreteOverload's preflight AND by
    // IsCsmSyncEligibleForGenericParent. Keeping this single source of truth means the
    // sync suppression predicate cannot declare eligibility for a pairing the emitter
    // will silently drop — if a new rejection is added here, both paths learn about it.
    internal static StructuralEmitReject ClassifyConformerStructurally(
        ConcreteSpecializationEngine.ConcreteConformer conformer,
        ITypeDatabase typeDatabase)
    {
        // A conformer whose concrete type was withdrawn/skipped is never declared, so any CSM
        // overload naming it as a type argument references a non-existent C# type (CS0234). This
        // enforces the same "if a type is skipped, every use of it must be skipped too" invariant
        // the member gate applies (ValidationRuleSet.SpecReferencesSkippedType) — the blittable-
        // struct arm below consults IsTypeSkipped only for its own narrow category, so a class- or
        // non-frozen-struct-projected withdrawn conformer (e.g. one dropped by the ingestion-
        // quarantine proven-closure walk) would otherwise slip through every arm and be emitted.
        // Checked first so a withdrawn nested type is caught here too. The shared oracle is
        // umbrella-remap-aware (an Apple compileImportModule re-export spelling matches the source-
        // module skip key) and recurses into generic arguments (Swift.Array<MusicKit.Album> is
        // withdrawn when its element MusicKit.Album is).
        if (ConformerReferencesWithdrawnType(conformer))
            return StructuralEmitReject.WithdrawnType;

        // A nested-type conformer (module-qualified name with >2 dot segments, e.g.
        // `KeyVault.Agreement.PublicKey` — HPKE's `Curve25519.KeyAgreement.PublicKey` shape)
        // is emittable iff its C# projection has a resolvable, referenceable name. Nested
        // types emit as namespace-facade / static-class chains whose fully-qualified C# name
        // (`KeyVault.Agreement.PublicKey`) is a valid reference from the host method's module
        // namespace — the generated registration code already names them that way. Only reject
        // a nested conformer whose type record can't be resolved to a concrete C# name.
        if (conformer.SwiftType != null &&
            conformer.SwiftType.ModuleQualifiedName.Split('.').Length > 2 &&
            !typeDatabase.TryGetTypeRecord(conformer.SwiftType, out _))
            return StructuralEmitReject.NestedType;

        // Any ObjC-backed flavor (rooted, bridged, or bridgeable) projects to a C# type whose
        // native pointer lives behind `.Handle`, not an ISwiftObject `.Payload` SafeHandle —
        // and the CSM param/self arms render exclusively through Payload. UsesHandleAccessor
        // is the single oracle for that projection split; native-remapped types (System.Guid)
        // equally lack Payload.
        var category = ClassifyConformerForSwiftParam(conformer, typeDatabase);
        if (category is not (ConformerCategory.InlineSwiftStruct or ConformerCategory.Utf8String) &&
            conformer.SwiftType != null &&
            typeDatabase.TryGetTypeRecord(conformer.SwiftType, out var record) &&
            (record.NativeTypeName != null
                || MarshallingHelpers.UsesHandleAccessor(record)))
            return StructuralEmitReject.ObjCBridged;

        // Reject simple-enum and unemittable-enum conformers. The CSM emitter's struct/enum
        // arms can't render them. Two enum shapes fail:
        //   • SimpleEnum (no associated values, frozen, non-generic, integral or no
        //     raw value): emits as a plain C# `enum` value type with no ISwiftObject
        //     impl. (Historically this also tripped CS0315 at a `where T : ISwiftObject`
        //     parent constraint; GenericTypeEmitter now DROPS that seed for descriptor-
        //     path-safe PATs, so the parent may be unconstrained — but the emitter still
        //     has no value-enum conformer arm, so the rejection stands.)
        //   • Unemittable (e.g. single-case no-payload, TypeMetadata.Size == 0): not
        //     emitted at all → CS0234 at the missing type reference.
        // Complex enums (associated-value cases) DO project to C# classes that
        // implement ISwiftObject and render correctly through the SafeHandle
        // `.Payload.DangerousGetHandle()` path used for class-projected conformers,
        // so they must NOT be rejected here. Without this narrowing, every PAT-
        // constrained parent whose only conformers are complex enums would have its
        // parent-only CSM disabled even though the emitter can render them.
        if (conformer.SwiftType != null &&
            typeDatabase.TryGetTypeRecord(conformer.SwiftType, out var enumRecord) &&
            enumRecord.Kind == TypeRecordKind.Enum &&
            (enumRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum) ||
             enumRecord.Flags.HasFlag(TypeRecordFlags.Unemittable)))
            return StructuralEmitReject.NonISwiftObjectConformer;

        // Reject frozen-trivial-layout struct conformers (e.g. `@frozen struct
        // SummableInt32 { let value: Int32 }`). These project to C# `struct`s that
        // DO implement ISwiftObject (so the parent constraint is satisfied), but
        // the CSM emitter's only struct-conformer arms today are the SafeHandle
        // `.Payload.DangerousGetHandle()` path (class-projected frozen structs and
        // non-frozen structs) and the InlineSwiftStruct allowlist (pin-and-pass
        // via `(IntPtr)(&v)`, currently scoped to hand-written Foundation.Data /
        // Foundation.UUID). A frozen + non-memory-managed struct emits as a C#
        // value `struct` with no Payload member — emitting `item.Payload.DangerousGetHandle()`
        // gives CS1061. Auto-detected pin-and-pass for this shape is a real
        // emission feature; until it's wired through, reject these conformers
        // structurally so the parent-only sync CSM path doesn't widen into a
        // category the emitter can't render.
        if (conformer.SwiftType != null &&
            typeDatabase.TryGetTypeRecord(conformer.SwiftType, out var structRecord) &&
            structRecord.Kind == TypeRecordKind.Struct &&
            structRecord.Flags.HasFlag(TypeRecordFlags.Frozen) &&
            !structRecord.Flags.HasFlag(TypeRecordFlags.RequiresMemoryManagement) &&
            !InlineSwiftStructAllowlist.ContainsKey(conformer.SwiftQualifiedName))
            return StructuralEmitReject.BlittableStructProjection;

        return StructuralEmitReject.None;
    }

    /// <summary>
    /// A conformer of <paramref name="pairing"/> no specialization can be emitted for, by its type
    /// alone (<see cref="ClassifyConformerStructurally"/>), with the report reason and the wording
    /// both the preflight and the refused specialization's skip row give it. Null when every
    /// conformer can be rendered.
    /// </summary>
    internal static (SkipReason Reason, string Details)? FindStructuralConformerRefusal(
        IEnumerable<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)> pairing,
        ITypeDatabase typeDatabase)
    {
        foreach (var (_, conformer) in pairing)
        {
            if (DescribeStructuralConformerRefusal(conformer, ClassifyConformerStructurally(conformer, typeDatabase)) is { } refusal)
                return refusal;
        }
        return null;
    }

    /// <summary>
    /// The report reason and wording for a conformer <paramref name="reject"/> keeps out of
    /// concrete specialization; null for <see cref="StructuralEmitReject.None"/>.
    /// </summary>
    internal static (SkipReason Reason, string Details)? DescribeStructuralConformerRefusal(
        ConcreteSpecializationEngine.ConcreteConformer conformer, StructuralEmitReject reject)
    {
        var name = conformer.SwiftQualifiedName;
        return reject switch
        {
            StructuralEmitReject.WithdrawnType => (SkipReason.SkippedTypeReference,
                $"conformer '{name}' was withdrawn/skipped and is never declared"),
            StructuralEmitReject.NestedType => (SkipReason.UnsupportedType,
                $"nested type conformer '{name}' has no C# type the specialization could name"),
            StructuralEmitReject.ObjCBridged => (SkipReason.UnsupportedType,
                $"ObjC/native-bridged conformer '{name}' lacks the Payload accessor a specialization passes its conformer through"),
            StructuralEmitReject.NonISwiftObjectConformer => (SkipReason.UnsupportedType,
                $"Swift enum conformer '{name}' projects to a C# enum (or is not emitted), which a specialization has no way to pass"),
            StructuralEmitReject.BlittableStructProjection => (SkipReason.UnsupportedType,
                $"frozen-trivial-layout struct conformer '{name}' projects to C# value `struct` (no Payload member) — CSM emitter lacks pin-and-pass for this shape"),
            _ => null,
        };
    }

    /// <summary>
    /// True when a conformer's concrete type — or any nested generic argument (e.g. the element of
    /// <c>Swift.Array&lt;MusicKit.Album&gt;</c>) — was withdrawn/skipped and is therefore never
    /// declared, so naming it in a CSM overload would emit a dangling reference (CS0234/CS0426).
    /// Umbrella-remap-aware (an Apple <c>compileImportModule</c> re-export spelling matches the
    /// source-module skip key) via <see cref="ValidationRuleSet.SpecReferencesSkippedType"/>, and
    /// shared by the synchronous structural gate and both async pairing gates so the parallel
    /// admission mechanisms agree on withdrawal. The conformer's TypeSpec carries its generic
    /// arguments (built by <see cref="TryBuildConformerTypeSpec"/>), so a withdrawn INNER type is
    /// caught even when the conformer's own <see cref="ConcreteSpecializationEngine.ConcreteConformer.SwiftType"/>
    /// is null (generic names don't parse to a single <see cref="SwiftTypeName"/>).
    /// </summary>
    internal static bool ConformerReferencesWithdrawnType(
        ConcreteSpecializationEngine.ConcreteConformer conformer)
    {
        if (TryBuildConformerTypeSpec(conformer, out var spec) &&
            ValidationRuleSet.SpecReferencesSkippedType(spec))
            return true;
        // Defensive: an unparseable qualified name still gets a direct umbrella-aware probe.
        return ValidationRuleSet.IsTypeSkippedWithUmbrellaRemap(conformer.SwiftQualifiedName, null);
    }

    /// <summary>
    /// Single-source-of-truth preflight: decides whether this (method × pairing) combination
    /// can produce valid Swift @_cdecl + C# overload code. Consulted by
    /// <see cref="TryEmitConcreteOverload"/> AND by <c>IsCsmSyncEligibleForGenericParent</c> so
    /// the suppression predicate stays in lockstep with what the emitter actually produces —
    /// otherwise the sync predicate could suppress the open-generic emission for a method the
    /// emitter then silently drops, stripping the method's surface entirely.
    /// </summary>
    internal static bool CanEmitConcreteOverloadForPairing(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase,
        out string? rejectReason,
        bool checkSiblingCollision = true)
    {
        // Per-conformer structural gate: rejects nested-type conformers whose C# name
        // can't be resolved (resolvable nested types like `KeyVault.Agreement.PublicKey`
        // ARE admitted), ObjC-bridged conformers, and Swift enum conformers (their C#
        // binding either lacks ISwiftObject — simple/raw-value enums — or isn't emitted
        // at all — single-case no-payload).
        if (FindStructuralConformerRefusal(pairing, typeDatabase) is { } structural)
        {
            rejectReason = structural.Details;
            return false;
        }

        // Receiver-side projection gate. Ordinary method CSM still requires a payload-backed
        // receiver: a @frozen trivially-copyable parent has neither a `Payload` SafeHandle nor a
        // usable ISwiftObject `SwiftHandle`. The property-recovery path is the deliberate narrow
        // exception: its generated extension getter pins the closed receiver's inline bytes and
        // passes that pointer for the duration of the call. This preserves nested-return CSM
        // recovery while methods/subscripts remain refused under the generic-value carrier rule.
        if (!(method.MethodType == MethodType.Static || method.IsConstructor) &&
            ParentProjectsAsValueStruct(parentTypeDecl, typeDatabase) &&
            !method.IsExtensionPropertyGetter)
        {
            rejectReason =
                $"parent '{parentTypeDecl.SwiftTypeName?.ModuleQualifiedName ?? parentTypeDecl.Name}' " +
                "projects to a C# value `struct` — the specialized receiver has no Payload SafeHandle " +
                "and its ISwiftObject SwiftHandle throws";
            return false;
        }

        // Closed-receiver C# constraint gate: a parent-generic pairing closes the parent type
        // over its conformers (e.g. `FastDatabaseValueCursor<System.Guid>`). The C# declaration
        // of `FastDatabaseValueCursor<TValue>` carries `where TValue : IDatabaseValueConvertible,
        // IStatementColumnConvertible, ISwiftObject`, seeded from the Swift generic signature.
        // A conformer like Foundation.UUID satisfies those protocols in Swift (via third-party
        // extensions) but its C# projection System.Guid cannot implement those interfaces, so the
        // closed receiver type is uninstantiable (CS0315/CS0311). Reuse the bound-generic
        // constraint validator — the same logic that produces the "does not satisfy constraint"
        // diagnostic on the open-generic use-site path — so the gate stays in lockstep with the
        // C# `where` clauses GenericTypeEmitter actually emits (PAT/Self/Sendable constraints it
        // drops are skipped here too, avoiding over-rejection).
        if (parentTypeDecl.IsGeneric &&
            BuildClosedParentTypeSpec(parentTypeDecl, pairing) is { GenericParameters.Count: > 0 } closedReceiver &&
            new BoundGenericsHandler(typeDatabase).TryGetFirstUnsatisfiedConstraint(closedReceiver, method, out var constraintDetails))
        {
            rejectReason = $"closed receiver type violates C# generic constraints: {constraintDetails}";
            return false;
        }

        bool isConstructor = method.IsConstructor;
        bool isClass = parentTypeDecl is ClassDecl;

        // Cheap, receiver-independent ctor filters the normal `@_cdecl` wrapper path applies but
        // CSM historically did not mirror: `_const` params (a runtime wrapper cannot supply a
        // compile-time-constant literal) and internal/unavailable inits. Shared with the open
        // ctor path via ConstructorAdmissibility so the three erasure paths stay in lockstep.
        if (isConstructor &&
            !ConstructorAdmissibility.PassesConstructorCheapFilters(method, out var cheapReject))
        {
            rejectReason = cheapReject;
            return false;
        }

        // A constructor that pins a parent generic parameter to an unrepresentable concrete type
        // (`where RowDecoder == ()`) cannot be emitted as a CSM closed form either: the pin is
        // dropped by GenericSignatureParser so the per-conformer constraint evaluation below never
        // sees it, and a closed form closing over a DIFFERENT parameter leaves the pinned parameter
        // generic (the `()` target is never an enumerated conformer). Refuse it whether or not the
        // PARENT TYPE declares the pin: the open-erasure gate can subtract a parent-declared pin
        // because its open form inherits the type's own requirements, but CSM satisfies constraints
        // by evaluating them per conformer, and one it cannot see it cannot evaluate.
        if (isConstructor &&
            ConstructorAdmissibility.HasUnrepresentableConcreteParentPin(method, parentTypeDecl))
        {
            rejectReason = "constructor pins a parent generic parameter to an unrepresentable concrete type (`== ()`)";
            return false;
        }

        var returnTypeSpec = method.CSSignature.First().SwiftTypeSpec;
        bool isVoidReturn = returnTypeSpec.IsEmptyTuple;
        bool returnsGenericParam = !isVoidReturn &&
            TryMatchGenericParam(returnTypeSpec, pairing, method, out _, out _);
        ConcreteSpecializationEngine.ConcreteConformer? returnConformer = null;
        if (returnsGenericParam)
            TryMatchGenericParam(returnTypeSpec, pairing, method, out _, out returnConformer);
        bool isStringReturn = !isVoidReturn && !returnsGenericParam && WitnessDispatchEmitter.IsStringType(returnTypeSpec);
        if (returnsGenericParam && IsStdlibStringConformer(returnConformer))
        {
            // Read back as a string (EmitConcreteOverload and the wrapper agree).
            returnsGenericParam = false;
            returnConformer = null;
            isStringReturn = true;
        }

        // A member can project a bound generic that mentions a parent parameter
        // (Collection<τ_0_0>, or the closed parent itself as in `static func coarse() -> PinRange<Lo, Hi>`);
        // substitute the pairing to its concrete conformer (Collection<Song>, PinRange<PinFine, PinCoarse>)
        // before classifying the @_cdecl return ABI, so this gate and both emit sites (the Swift
        // wrapper and the C# P/Invoke) agree on ONE closed return type.
        //
        // Extended from property getters to statics, and deliberately no further. The substitution
        // replaces exactly what the pairing binds and leaves everything else alone, so it is a no-op
        // for a return with no parent-param mentions; a method-own or associated-type param survives
        // it and is still (correctly) rejected by the unresolved-generic gate below.
        //
        // It stops at statics because this predicate is not only an emission gate: IsCsmSyncEligible-
        // ForGenericParent calls it to decide whether to SUPPRESS a sync instance method's open-generic
        // form, on the theory that the concrete extensions replace it. Admitting more instance methods
        // here therefore deletes open-generic surface rather than adding to it — an instance method
        // `paired() -> Pair<Item>` becomes an extension named `Paired` on the one conformer, so a
        // consumer calling `GetPaired()` on any other instantiation loses the member and the rest are
        // renamed. Statics carry no such risk: that predicate returns false for them before it ever
        // reaches here, and a static lands on the extension class without shadowing anything, so the
        // widening can only add. Lifting the instance restriction means fixing the suppression side
        // first — it is not a conservatism that can simply be dropped.
        //
        // The one instance method admitted is one whose open-generic form is never bound at all,
        // because a parent constraint on a protocol with associated types or Self requirements
        // drops it (`HMAC<H: HashFunction>.finalize() -> HashedAuthenticationCode<H>`). There is
        // no open surface left to suppress, so here too the widening can only add.
        //
        // returnsGenericParam and the string/Self checks above still key off the RAW spec.
        var effectiveReturnTypeSpec =
            method.IsExtensionPropertyGetter
            || method.MethodType == MethodType.Static
            || MethodValidationGates.HasUnsupportedProtocolConstraints(method, typeDatabase)
                ? SubstitutePairingGenericsInTypeSpec(returnTypeSpec, pairing, method)
                : returnTypeSpec;

        // Self return: @_cdecl global functions can't return Self.
        if (!isVoidReturn && !isConstructor && IsSelfReturn(returnTypeSpec))
        {
            rejectReason = "returns Self";
            return false;
        }

        // Failable initializer: init? returns Optional which we can't handle in @_cdecl.
        if (isConstructor && IsOptionalReturn(returnTypeSpec))
        {
            rejectReason = "failable initializer";
            return false;
        }

        // Unresolved generic param anywhere in the return tree (e.g. Container<T>, Container<T.Element>).
        // A property getter's parent-param mentions are resolved by the substitution above; an
        // associated-type or method-own param survives it and is still (correctly) rejected here.
        if (!isVoidReturn && !returnsGenericParam && !isStringReturn && !isConstructor &&
            ContainsAnyGenericParam(effectiveReturnTypeSpec))
        {
            rejectReason = "return type contains unresolved generic param";
            return false;
        }

        // A member whose return resolves — through the conformer's associated-type witness or
        // directly — to the uninhabited `Never` cannot be honestly projected: a bare `Never` value
        // can never be produced, and `Optional<Never>`'s only inhabitant is `nil`. Omit the member
        // rather than emit a wrapper that assigns the impossible payload where the closed parent
        // type is expected (the observed uncompilable-wrapper shape). Keyed on `Never`
        // (uninhabitedness), never on a type or module name. Placed before the general
        // Optional-return gate so an `Optional<Never>` return is reported as uninhabited rather
        // than as the broader unsupported-Optional case.
        if (!isVoidReturn && !returnsGenericParam && !isStringReturn && !isConstructor &&
            IsUninhabitedNeverReturn(effectiveReturnTypeSpec))
        {
            rejectReason = "return payload resolves to the uninhabited type `Never`";
            return false;
        }

        // Non-constructor Optional<T> return: CSM emitter lacks unwrap logic for this case.
        if (!isVoidReturn && !returnsGenericParam && !isStringReturn && !isConstructor &&
            IsOptionalReturn(effectiveReturnTypeSpec))
        {
            rejectReason = "Optional return type not yet supported";
            return false;
        }

        // Indirect-result return must be ISwiftObject — GetSwiftTypeSize<T>() is T: ISwiftObject.
        if (!isVoidReturn && !isStringReturn)
        {
            bool needsIndirectResult = false;
            bool indirectReturnIsSwiftObject = true;

            if (isConstructor && !isClass)
            {
                needsIndirectResult = true;
                var parentTypeName = parentTypeDecl.SwiftTypeName;
                // A frozen, trivially-copyable parent projects to a C# value struct implementing
                // ISwiftObject, and its initializer comes back through the pure-value
                // indirect-result path (sized by GetSwiftTypeSize<T>, read by MarshalFromSwift<T>,
                // wire freed with no retains to release), the same path a method returning that
                // struct already takes. Refusing it left a @frozen box with no way to be built
                // from its parts (an AEAD sealed box rebuilt from its combined bytes).
                indirectReturnIsSwiftObject = (parentTypeName != null
                    && typeDatabase.TryGetTypeRecord(parentTypeName, out var ctorRecord)
                    && ctorRecord.Kind == TypeRecordKind.Struct
                    && (!ctorRecord.Flags.HasFlag(TypeRecordFlags.Frozen)
                        || ctorRecord.Flags.HasFlag(TypeRecordFlags.RequiresMemoryManagement)))
                    || ParentProjectsAsValueStruct(parentTypeDecl, typeDatabase);
            }
            else if (returnsGenericParam)
            {
                needsIndirectResult = true;
                var category = ClassifyConformerForCSharp(returnConformer!, typeDatabase);
                // Indirect result allocates with `GetSwiftTypeSize<T>()` (T : ISwiftObject).
                // InlineSwiftStruct conformers are mixed: Foundation.Data maps to an
                // ISwiftObject (Swift.Foundation.Data) — safe; Foundation.UUID maps to
                // System.Guid — NOT an ISwiftObject — emission would fail the constraint.
                // Consult the allowlist's IsISwiftObject flag rather than treating the
                // category as a single bucket.
                bool inlineIsSwiftObject = category == ConformerCategory.InlineSwiftStruct
                    && InlineSwiftStructAllowlist.TryGetValue(
                        returnConformer!.SwiftQualifiedName, out var inlineInfo)
                    && inlineInfo.IsISwiftObject;
                indirectReturnIsSwiftObject = category is
                    ConformerCategory.NonFrozenStruct
                    or ConformerCategory.Class
                    || inlineIsSwiftObject
                    // Not sized through GetSwiftTypeSize<T>(): the emitter reads a scalar's bytes.
                    || IsStdlibScalarConformer(returnConformer);
            }
            else if (!isConstructor)
            {
                var (mapping, _) = CdeclReturnMapping.Classify(effectiveReturnTypeSpec, typeDatabase);
                if (mapping.Kind == CdeclReturnKind.IndirectResult)
                {
                    needsIndirectResult = true;
                    // An Objective-C class (UIFont, or an NSString a typed-string constant
                    // projects onto) is an NSObject on the managed side, not an ISwiftObject.
                    indirectReturnIsSwiftObject = effectiveReturnTypeSpec is NamedTypeSpec irNamed
                        && typeDatabase.TryGetTypeRecord(irNamed, out var irRecord)
                        && ((irRecord.Kind == TypeRecordKind.Class && !irRecord.Flags.HasFlag(TypeRecordFlags.ObjCBridged))
                            || (irRecord.Kind == TypeRecordKind.Struct
                                && (!irRecord.Flags.HasFlag(TypeRecordFlags.Frozen)
                                    || irRecord.Flags.HasFlag(TypeRecordFlags.RequiresMemoryManagement))));
                    // A frozen-trivial inline struct (e.g. Foundation.Data) is rejected by the
                    // TypeRecord check above (frozen, no RequiresMemoryManagement) yet maps to an
                    // ISwiftObject C# binding (Swift.Foundation.Data) whose GetSwiftTypeSize<T>() is
                    // valid. Admit it via the allowlist's IsISwiftObject flag. Keyed on
                    // NamedTypeSpec.Name (module-qualified, e.g. "Foundation.Data") rather than a
                    // conformer's SwiftQualifiedName because this non-generic-param arm has only the
                    // raw return TypeSpec -- no conformer object -- and Name matches the allowlist keys.
                    if (!indirectReturnIsSwiftObject
                        && effectiveReturnTypeSpec is NamedTypeSpec inlineNamed
                        && InlineSwiftStructAllowlist.TryGetValue(inlineNamed.Name, out var inlineRetInfo)
                        && inlineRetInfo.IsISwiftObject)
                    {
                        indirectReturnIsSwiftObject = true;
                    }
                    // A frozen, trivially-copyable struct that isn't an allowlisted inline struct
                    // still projects to a C# value struct implementing ISwiftObject (e.g. an ECDSA
                    // `signature(for:) -> ECDSASignature`). The pure-value indirect-result path
                    // (frozen, no RequiresMemoryManagement) sizes it via GetSwiftTypeSize<T>, reads
                    // it back via MarshalFromSwift<T>, and just byte-copies then frees the wire -- no
                    // retains to manage. Admit it so typed-struct returns concretize, not only Data.
                    if (!indirectReturnIsSwiftObject
                        && effectiveReturnTypeSpec is NamedTypeSpec valueStructNamed
                        && typeDatabase.TryGetTypeRecord(valueStructNamed, out var valueStructRecord)
                        && ProjectsAsBlittableValueStruct(valueStructNamed, valueStructRecord))
                    {
                        indirectReturnIsSwiftObject = true;
                    }
                }
            }

            if (needsIndirectResult && !indirectReturnIsSwiftObject)
            {
                rejectReason = "indirect result return type is not ISwiftObject";
                return false;
            }
        }

        // Non-generic params must be passable and not reference the pairing generics.
        if (!AreNonGenericParamsCompatible(method, pairing, typeDatabase))
        {
            rejectReason = "incompatible non-generic params";
            return false;
        }

        // Non-generic param referencing the pairing generic inside a complex type.
        if (HasNonGenericParamReferencingGeneric(method, pairing))
        {
            rejectReason = "non-generic param references generic type";
            return false;
        }

        // `inout` params: the per-conformer @_cdecl wrapper emitter renders params as
        // by-value (no `inout` Swift prefix, no `&` at the call site, no `ref` on the
        // C# P/Invoke). The Swift wrapper would fail to compile (argument label/value
        // mismatch with the underlying method that takes `inout`), leaving the
        // CallConvCdecl symbol absent from the dylib and the generated C# P/Invoke
        // pointing at a missing entry point. BoundGenericsHandler already handles
        // inout-on-generic-parent via the open-generic emission path; defer to it.
        foreach (var arg in method.CSSignature.Skip(1))
        {
            if (arg.SwiftTypeSpec.IsEmptyTuple) continue;
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg)) continue;
            if (IsOmittedDefault(arg, pairing, method)) continue;
            if (arg.IsInOut || arg.SwiftTypeSpec.IsInOut)
            {
                rejectReason = "inout parameter not supported by CSM emitter";
                return false;
            }
        }

        // Bilateral associated-type filter (defense in depth over ConformerPairingSatisfiesCoupling).
        // The coupling engine only sees same-type constraints that made it onto
        // SpecializableParam.CouplingConstraints. Constraints encoded on the parent type's
        // generics (e.g. `MusicItemCollection<MusicItem>.init<S: Sequence>() where S.Element == MusicItem`)
        // or directly on the method param's AssosiatedTypeConformances with Kind=ConcreteType
        // can bypass CouplingConstraints depending on how the ABI parser captured them.
        // Recheck here so pathological pairings like `[UInt8]` against `S.Element == Album`
        // are rejected before we emit an uncompilable Swift wrapper.
        if (!DoesPairingSatisfyAssociatedTypeConstraints(method, parentTypeDecl, pairing, typeDatabase))
        {
            rejectReason = "associated-type constraint not satisfied by conformer";
            return false;
        }

        // Sibling-overload C# signature collision: the CSM emitter's dedup key is
        // {C# method name | param public-CSharp-types} — argument labels are dropped.
        // Two Swift methods with the same base name but different labels (e.g.
        // `index(after: Int) -> Int` and `index(before: Int) -> Int`) collapse to
        // identical dedup keys, and under the Swift name alone one would be silently
        // dropped. Where the open-generic form can carry the method, defer to it: the
        // BoundGenericsHandler names label-only siblings apart through the overload-name
        // ladder. Where it cannot — a method generic constrained to a protocol with
        // associated types or Self requirements is never bound open
        // (`HKDF.deriveKey(inputKeyMaterial:info:outputByteCount:)` beside
        // `…(inputKeyMaterial:salt:outputByteCount:)`) — this lane is the method's only
        // surface: the first-declared member keeps the Swift name and later ones are named by
        // the ladder (ResolveCsmMethodNameInput), refusing only a member no label or type
        // separates. Constructors are named through their own family (above): their CSM C# name is
        // `From{Conformers}` (pairing-derived), not the pascal-cased Swift name.
        // This gate runs last so only a member every other gate admits asks for its family, and
        // the family holds only siblings the emission walk really emits for these conformers
        // (discovered for them, coupling- and gate-admitted) — each emitting member sees the same
        // family. checkSiblingCollision is false only when this preflight is asked on behalf of a
        // sibling's family (CollectCsmSiblingFamily), which must not recurse back into it.
        // Constructors close to a `From{Conformers}` factory whatever their labels, so label-only
        // sibling initializers (`init<B: ContiguousBytes>(rawRepresentation:)` beside
        // `init<B: ContiguousBytes>(x963Representation:)`) all close to one factory per conformer.
        // The first-declared keeps it and the rest are named by their labels; a member whose label
        // name is taken too is refused here rather than dropped after its siblings emitted.
        if (!isConstructor && checkSiblingCollision && HasUnresolvableCsmSiblingCollision(method, parentTypeDecl, pairing, typeDatabase))
        {
            // A family the same constraint's conformers give collides for every conformer, so the
            // open-generic form carries it. Siblings drawn from another protocol meet only on a
            // conformer that conforms to both, so the ladder names those apart instead.
            if (!MethodValidationGates.HasUnsupportedProtocolConstraints(method, typeDatabase)
                && HasUnresolvableCsmSiblingCollision(method, parentTypeDecl, pairing, typeDatabase, sameConstraintOnly: true))
            {
                rejectReason = "sibling overload would collide under CSM dedup (different argument labels collapse to identical C# signature); the open-generic form carries it";
                return false;
            }
            if (ResolveCsmMethodNameInput(method, parentTypeDecl, pairing, typeDatabase) is null)
            {
                rejectReason = "sibling overload projects to the same C# signature and no argument label or parameter type distinguishes them";
                return false;
            }
        }

        // The wrapper leaves every non-generic default out. If that shortened call would resolve to
        // a different same-named declaration, and no omitted default can be spelled out to keep it
        // here, the pairing would bind the wrong Swift method — refuse it.
        if (PlanCsmSyncCall(method, pairing, typeDatabase).WinningSibling is { } winningSibling)
        {
            rejectReason = $"{AmbiguousSwiftCallRejectPrefix} '{winningSibling}'";
            return false;
        }

        // Last, so the family it consults holds only members every other gate admits.
        if (isConstructor && checkSiblingCollision && ResolveCsmConstructorFactoryName(method, parentTypeDecl, pairing, typeDatabase) is null)
        {
            rejectReason = "sibling initializer closes to the same factory signature and its label-derived factory name is taken";
            return false;
        }

        rejectReason = null;
        return true;
    }

    /// <summary>
    /// For every generic parameter in the union of the method's and parent type's generics,
    /// verify that every <see cref="ConformanceKind.ConcreteType"/> entry on its
    /// <see cref="GenericArgumentDecl.AssosiatedTypeConformances"/> is satisfied by the chosen
    /// conformer's <see cref="ConcreteSpecializationEngine.ConcreteConformer.AssociatedTypes"/>.
    /// Same-type bounds (<c>==</c>) require exact-name equality. Subtype bounds (<c>:</c>) are
    /// handled in three ways depending on the target's nature:
    /// <list type="bullet">
    ///   <item><description>Class target (e.g. <c>S.Element : RealityKit.Entity</c>) — accepts
    ///   the conformer's recorded <see cref="ConcreteSpecializationEngine.ConcreteConformer.AssociatedTypes"/>
    ///   value when it equals the target name OR has the target in its
    ///   <see cref="TypeRecord.SuperclassTypeName"/> chain (Swift class subtype admits subclasses).
    ///   Unresolvable chains fail closed.</description></item>
    ///   <item><description>Protocol target (true protocol conformance like <c>S.Element : Hashable</c>)
    ///   — looks up the conformer Element's <see cref="TypeRecord"/> and walks its
    ///   <see cref="TypeRecord.ProtocolConformances"/> transitively (refining edges like
    ///   <c>Hashable : Equatable</c>): accepts when the target appears anywhere in the closure.
    ///   Element record unresolvable, or its <see cref="TypeRecord.ProtocolConformances"/>
    ///   not populated, fails closed — same posture as the class-chain path.</description></item>
    ///   <item><description>Other resolved kinds (Struct/Enum/Existential on a <c>:</c> clause —
    ///   uncommon ABI shape, typically a same-type alias) — pass-through.</description></item>
    /// </list>
    /// Without this filter, parent-declared same-type floors like <c>S.Element == Album</c> would
    /// pass straight through and the pairing machinery would enumerate every Sequence conformer
    /// (e.g. <c>S = [UInt8]</c>), emitting an uncompilable wrapper.
    /// </summary>
    internal static bool DoesPairingSatisfyAssociatedTypeConstraints(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        IReadOnlyList<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)> pairing,
        ITypeDatabase? typeDatabase = null)
    {
        foreach (var (param, conformer) in pairing)
        {
            var assocList = param.GenericParam?.AssosiatedTypeConformances;
            if (assocList == null || assocList.Count == 0)
                continue;

            foreach (var assoc in assocList)
            {
                if (assoc.Path == null || assoc.Path.Length < 2)
                    continue;

                // Resolve the target's record once — drives the per-target-kind branching below.
                TypeRecord? targetRecord = null;
                if (typeDatabase is not null)
                {
                    typeDatabase.TryGetTypeRecord(assoc.ConformanceTarget, out targetRecord);
                }

                // ConcreteType (`==`) and Protocol (`:`) bounds are the only kinds we handle.
                // For `:` clauses where the resolved target is Struct/Enum/Existential — an
                // uncommon ABI shape (typically a same-type alias surfaced as a conformance
                // bound) — preserve the historical pass-through. We only tighten Class and
                // Protocol cases here.
                if (assoc.Kind == ConformanceKind.Protocol &&
                    targetRecord is not null &&
                    targetRecord.Kind != TypeRecordKind.Class &&
                    targetRecord.Kind != TypeRecordKind.Protocol)
                {
                    continue;
                }
                if (assoc.Kind != ConformanceKind.ConcreteType && assoc.Kind != ConformanceKind.Protocol)
                    continue;

                // Keep every member step; Root.Child.Element is not Root.Element.
                var assocName = string.Join(".", assoc.Path.Skip(1));
                var expected = assoc.ConformanceTarget.ModuleQualifiedName;

                // Parent-generic-param target: a constraint like `S.Element == TMusicItemType`
                // where `TMusicItemType` is the parent type's own generic parameter (e.g.
                // `MusicItemCollection<TMusicItemType>`). The parent-generic isn't a concrete
                // type here — it's an open placeholder the specialization engine binds
                // separately. Any conformer whose `Element` is admitted by the engine's
                // cross-param coupling is acceptable for this site, so skip the concrete-name
                // equality check rather than fail-close. Concrete-target mismatches
                // (e.g. `S.Element == Album` vs `[UInt8]`) still reject because `expected`
                // in that case is a fully qualified type name, not a bare generic-param name.
                if (IsParentGenericParamName(expected, parentTypeDecl))
                    continue;

                var resolution = AssociatedTypePathResolver.Resolve(conformer, assocName);
                if (AssociatedTypePathResolver.DeferToCompiler(resolution, assocName)) continue;
                if (resolution.Kind != AssociatedTypePathResolver.ResolutionKind.Resolved) return false;
                var declared = resolution.TypeName!;

                // Exact-name fast path: valid for same-type (`==`) constraints and
                // class-subtype (`:` over a class target) — `Element == Animal` /
                // `Element : Animal` both accept `Element = Animal`. NOT valid for a
                // protocol target: Swift rejects `[any P]` for `where S.Element : P`
                // because an existential `any P` does not itself conform to `P`
                // (`type 'any P' cannot conform to 'P'`). For protocol targets we
                // skip the fast path and fall through to the conformance walk —
                // which correctly rejects `Element == TargetProtocol` because the
                // protocol's own `ProtocolConformances` (its inherited protocols)
                // does not include itself.
                bool isProtocolTarget = assoc.Kind == ConformanceKind.Protocol &&
                                        targetRecord is not null &&
                                        targetRecord.Kind == TypeRecordKind.Protocol;
                if (!isProtocolTarget && string.Equals(declared, ConcreteSpecializationEngine.NormalizeTypeForComparison(expected), StringComparison.Ordinal))
                    continue;

                // Protocol target: verify the conformer Element conforms to the target
                // protocol (directly or transitively via refining edges like
                // `Hashable : Equatable`). The Element's TypeRecord.ProtocolConformances
                // carries direct edges only; we walk transitively here.
                if (isProtocolTarget)
                {
                    if (typeDatabase is not null &&
                        IsDeclaredConformingToProtocol(declared, assoc.ConformanceTarget, typeDatabase))
                    {
                        continue;
                    }
                    return false;
                }

                // For Protocol-kind constraints with a class target, Swift's `:` is a subtype
                // bound — `where S.Element : Animal` accepts `[Dog]` when `Dog : Animal`. Exact-
                // name match alone would falsely reject valid subclasses. Walk the conformer's
                // superclass chain via TypeDatabase: if `expected` appears anywhere up the chain,
                // accept. ConcreteType (`==`) constraints stay strict — same-type bounds don't
                // admit subclasses. Unresolvable chain (records missing from typeDatabase) keeps
                // the prior fail-closed semantics — we'd rather drop a specialization than emit
                // a wrapper whose subtype relationship we couldn't verify.
                if (assoc.Kind == ConformanceKind.Protocol &&
                    typeDatabase is not null &&
                    IsDeclaredSubclassOfExpected(declared, expected, typeDatabase))
                {
                    continue;
                }

                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Returns true when <paramref name="declared"/> names a type whose
    /// <see cref="TypeRecord.ProtocolConformances"/> chain transitively contains
    /// <paramref name="target"/>. Walks each direct conformance's own
    /// <see cref="TypeRecord.ProtocolConformances"/> recursively to follow protocol
    /// refining edges (<c>Hashable : Equatable</c> etc.). Cycles are guarded by a
    /// visited set; unresolvable hops are skipped (sibling conformances may still
    /// match). Used to admit valid Swift subtype pairings under
    /// protocol-conformance bounds (<c>S.Element : Hashable</c> accepts a UInt8
    /// element whose record declares <c>Hashable</c>). Fail-closed when the
    /// declared element's record is missing or has no populated
    /// <see cref="TypeRecord.ProtocolConformances"/> list — same posture as the
    /// class-chain path.
    /// </summary>
    private static bool IsDeclaredConformingToProtocol(
        string declared, SwiftTypeName target, ITypeDatabase typeDatabase)
    {
        // Strip a bound-generic suffix to the head — `Swift.Array<Foo>` resolves
        // its conformances at `Swift.Array`, not at the bound form.
        var ltIndex = declared.IndexOf('<');
        if (ltIndex > 0)
            declared = declared.Substring(0, ltIndex);

        SwiftTypeName declaredName;
        try
        {
            declaredName = SwiftTypeName.FromModuleQualifiedName(declared);
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (!typeDatabase.TryGetTypeRecord(declaredName, out var declaredRecord))
            return false;

        // Reject existential element types. Swift refuses `[any P]` (and `[any Q]`
        // where `Q : P`) for `where S.Element : P` — only concrete types satisfy
        // a generic protocol-conformance constraint, even when the existential's
        // protocol refines the target. Without this guard the DFS below would
        // walk a protocol record's `ProtocolConformances` (which stores its
        // inherited protocols for protocol-kind records) and incorrectly accept
        // `Element = ChildProtocol` for `Element : P` because the inheritance
        // chain reaches `P`. Fail closed instead.
        if (declaredRecord.Kind == TypeRecordKind.Protocol)
            return false;

        if (declaredRecord.ProtocolConformances is null)
            return false;

        var visited = new HashSet<string>(StringComparer.Ordinal) { declaredName.ModuleQualifiedName };
        return WalkProtocolConformancesTransitively(
            declaredRecord.ProtocolConformances, target, typeDatabase, visited);
    }

    /// <summary>
    /// DFS over a list of direct protocol conformances looking for
    /// <paramref name="target"/>. Recurses into each conformance's own
    /// <see cref="TypeRecord.ProtocolConformances"/> to follow refining edges.
    /// Unresolvable conformance entries are silently skipped — we can't decide
    /// from them, but a sibling branch may still match.
    /// </summary>
    private static bool WalkProtocolConformancesTransitively(
        IReadOnlyList<SwiftTypeName> conformances,
        SwiftTypeName target,
        ITypeDatabase typeDatabase,
        HashSet<string> visited)
    {
        foreach (var p in conformances)
        {
            if (string.Equals(p.ModuleQualifiedName, target.ModuleQualifiedName, StringComparison.Ordinal))
                return true;
            if (!visited.Add(p.ModuleQualifiedName))
                continue;
            if (!typeDatabase.TryGetTypeRecord(p, out var pRecord))
                continue;
            if (pRecord.ProtocolConformances is { Count: > 0 } inherited &&
                WalkProtocolConformancesTransitively(inherited, target, typeDatabase, visited))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns true when <paramref name="declared"/> names a class that has
    /// <paramref name="expected"/> in its <see cref="TypeRecord.SuperclassTypeName"/>
    /// chain. Both names must resolve in <paramref name="typeDatabase"/>; any
    /// unresolved hop returns false (fail-closed). Used to admit valid Swift subclass
    /// pairings under class-inheritance bounds (`S.Element : Animal` accepts `[Dog]`).
    /// </summary>
    private static bool IsDeclaredSubclassOfExpected(
        string declared, string expected, ITypeDatabase typeDatabase)
    {
        if (declared.Contains('<') || expected.Contains('<'))
            return false;

        SwiftTypeName declaredName, expectedName;
        try
        {
            declaredName = SwiftTypeName.FromModuleQualifiedName(declared);
            expectedName = SwiftTypeName.FromModuleQualifiedName(expected);
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (!typeDatabase.TryGetTypeRecord(expectedName, out var expectedRecord) ||
            expectedRecord.Kind != TypeRecordKind.Class)
            return false;

        if (!typeDatabase.TryGetTypeRecord(declaredName, out var declaredRecord) ||
            declaredRecord.Kind != TypeRecordKind.Class)
            return false;

        var visited = new HashSet<string>(StringComparer.Ordinal) { declaredName.ModuleQualifiedName };
        var cursor = declaredRecord;
        while (cursor.SuperclassTypeName is not null)
        {
            if (string.Equals(cursor.SuperclassTypeName.ModuleQualifiedName, expected, StringComparison.Ordinal))
                return true;
            if (!visited.Add(cursor.SuperclassTypeName.ModuleQualifiedName))
                return false;
            if (!typeDatabase.TryGetTypeRecord(cursor.SuperclassTypeName, out var parent))
                return false;
            cursor = parent;
        }
        return false;
    }

    /// <summary>
    /// Returns true when <paramref name="name"/> names one of
    /// <paramref name="parentTypeDecl"/>'s generic parameters (either the raw
    /// <c>τ_0_*</c> form or the sugared form). Used by
    /// <see cref="DoesPairingSatisfyAssociatedTypeConstraints"/> to recognize constraints
    /// whose target is the parent type's open generic slot rather than a concrete type.
    /// </summary>
    private static bool IsParentGenericParamName(string name, TypeDecl parentTypeDecl)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        foreach (var parentGeneric in parentTypeDecl.GenericParameters)
        {
            if (string.Equals(parentGeneric.TypeName, name, StringComparison.Ordinal))
                return true;
            if (!string.IsNullOrEmpty(parentGeneric.SugaredTypeName) &&
                string.Equals(parentGeneric.SugaredTypeName, name, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns true when this method shares a CSM dedup key with another method on the
    /// same parent. The CSM emitter's <see cref="BuildCSharpSignatureKey"/> uses
    /// {C# method name | param public-CSharp-types} — argument labels are not part of
    /// the key, so two Swift methods that differ only by label (e.g.
    /// <c>index(after: Int) -> Int</c> and <c>index(before: Int) -> Int</c>) hash to
    /// the same key, and under the Swift name alone one would be silently dropped. The
    /// caller defers these to the open-generic emission when that form can carry them, and
    /// otherwise names the family with <see cref="ResolveCsmMethodNameInput"/>.
    /// </summary>
    internal static bool HasUnresolvableCsmSiblingCollision(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase,
        bool sameConstraintOnly = false)
        => CollectCsmSiblingFamily(method, parentTypeDecl, pairing, typeDatabase, sameConstraintOnly).Count > 1;

    /// <summary>
    /// The members that would emit <paramref name="method"/>'s exact CSM C# signature under this
    /// pairing when each is named by its Swift name: <paramref name="method"/> itself plus every
    /// same-kind sibling of the same name whose parameters close to the same projected C# types
    /// and that the emission walk would really emit for the same conformers — discovery
    /// specialized it with them, and the coupling check and the preflight admit that pairing. A
    /// sibling that closes to the same types but is never emitted for these conformers (an extra
    /// constraint the conformer fails, a refused shape) writes no member, so it contends for
    /// nothing. In declaration order — the order the emission walk visits them.
    /// <paramref name="sameConstraintOnly"/> keeps only siblings specialized from the same
    /// constraint's conformers (<see cref="IsSpecializedUnderSameConstraint"/>).
    /// </summary>
    private static List<MethodDecl> CollectCsmSiblingFamily(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase,
        bool sameConstraintOnly = false)
    {
        var thisCsName = NameProvider.ToPascalCase(method.Name);
        var thisKey = BuildCSharpSignatureKey(thisCsName, method, pairing, typeDatabase);
        var family = new List<MethodDecl>();
        var discovery = ConcreteSpecializationEngine.PublishedDiscovery(parentTypeDecl);
        foreach (var other in parentTypeDecl.Methods)
        {
            if (ReferenceEquals(other, method))
            {
                family.Add(method);
                continue;
            }
            if (other.IsConstructor) continue;
            if (other.IsAccessor) continue;
            if (other.IsSubscriptAccessor) continue;
            // Static-vs-instance overloads don't collide in CSM (extension-on-instance
            // vs static helper land in different surfaces) — skip the shape mismatch.
            if (other.MethodType != method.MethodType) continue;
            var sameConstraint = IsSpecializedUnderSameConstraint(other, pairing);
            if (sameConstraintOnly && !sameConstraint) continue;
            // A sibling under another constraint contends only from the same lane: an async member
            // declares `{Name}Async(…, CancellationToken)`, never this synchronous name, and the
            // reverse. (A same-constraint async sibling has always counted, and its family's names
            // stay as they were.)
            if (!sameConstraint && other.IsAsync != method.IsAsync) continue;
            var otherCsName = NameProvider.ToPascalCase(other.Name);
            if (!string.Equals(otherCsName, thisCsName, StringComparison.Ordinal)) continue;
            var otherKey = BuildCSharpSignatureKey(otherCsName, other, pairing, typeDatabase);
            if (!string.Equals(otherKey, thisKey, StringComparison.Ordinal)) continue;
            var otherPairing = RebindPairingToSibling(other, pairing, discovery);
            if (otherPairing is null
                || !ConformerPairingSatisfiesCoupling(otherPairing)
                || !CanEmitConcreteOverloadForPairing(other, parentTypeDecl, otherPairing, typeDatabase, out _, checkSiblingCollision: false))
                continue;
            family.Add(other);
        }
        if (!family.Any(f => ReferenceEquals(f, method)))
            family.Add(method);
        return family;
    }

    /// <summary>
    /// The pairing re-expressed as the one the emission walk builds for <paramref name="sibling"/>
    /// with the same conformers: the sibling's own discovered parameters, each matched to the
    /// pairing's by spelling (which is positional) and holding the same conformer. Null when
    /// discovery did not specialize the sibling for exactly these conformers — a conformer filtered
    /// out of one of its parameters, a parameter it specializes that the pairing does not bind, or a
    /// conformer product past the cap — so the walk never emits it.
    /// <para>
    /// The sibling's parameter may be constrained to another protocol than the pairing's
    /// (<c>pick&lt;K: ByName&gt;(by:)</c> beside <c>pick&lt;K: ByIndex&gt;(from:)</c>): a conformer of
    /// both protocols closes both members to one C# signature, so they contend for one name exactly
    /// as same-protocol siblings do. A conformer of only one protocol is in only one member's list,
    /// so the other never rebinds to it.
    /// </para>
    /// </summary>
    private static (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[]? RebindPairingToSibling(
        MethodDecl sibling,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        IReadOnlyList<ConcreteSpecializationEngine.SpecializableMethod>? discovery)
    {
        var discovered = discovery?.FirstOrDefault(s => ReferenceEquals(s.Method, sibling));
        if (discovered is null || discovered.SpecializableParams.Count != pairing.Length)
            return null;
        if (discovered.SpecializableParams.Count > 1
            && ComputePairingCount(discovered.SpecializableParams) > MaxCsmCartesianProductSize)
            return null;

        var rebound = new (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[pairing.Length];
        for (int i = 0; i < pairing.Length; i++)
        {
            var (param, conformer) = pairing[i];
            var siblingParam = discovered.SpecializableParams.FirstOrDefault(p =>
                p.IsParentGeneric == param.IsParentGeneric
                && string.Equals(p.GenericParam.TypeName, param.GenericParam.TypeName, StringComparison.Ordinal));
            var siblingConformer = siblingParam?.Conformers.FirstOrDefault(c =>
                string.Equals(c.SwiftQualifiedName, conformer.SwiftQualifiedName, StringComparison.Ordinal));
            if (siblingParam is null || siblingConformer is null)
                return null;
            rebound[i] = (siblingParam, siblingConformer);
        }
        return rebound;
    }

    /// <summary>
    /// Whether <paramref name="sibling"/> is specialized from the same conformer lists as the
    /// pairing: each of the pairing's method-own parameters names a parameter of the sibling
    /// constrained to the protocol the pairing's conformers were drawn from. Such a sibling's key
    /// under the pairing is one it can really hold, so the naming ladder reserves it. A sibling
    /// constrained to another protocol holds a key under the pairing only when discovery gave it
    /// the same conformer (<see cref="RebindPairingToSibling"/>).
    /// </summary>
    private static bool IsSpecializedUnderSameConstraint(
        MethodDecl sibling,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing)
    {
        foreach (var (param, _) in pairing)
        {
            if (param.IsParentGeneric) continue;
            var siblingParam = sibling.GenericParameters.FirstOrDefault(
                g => string.Equals(g.TypeName, param.GenericParam.TypeName, StringComparison.Ordinal));
            if (siblingParam is null) continue;
            var selected = param.ConstraintProtocol.ToString();
            if (!siblingParam.GenericConformances.Any(c =>
                    c.Kind == ConformanceKind.Protocol
                    && string.Equals(c.ConformanceTarget.ToString(), selected, StringComparison.Ordinal)))
                return false;
        }
        return true;
    }

    /// <summary>
    /// The Swift-level base name a CSM specialization emits under, or null when the member is
    /// refused. Outside a family of members emitting one identical closed signature
    /// (<see cref="HasUnresolvableCsmSiblingCollision"/>) this is the Swift name. Inside one, the
    /// first member in declaration order keeps the Swift name and every later one takes what the
    /// overload-name ladder (<see cref="OverloadNameDisambiguator.Resolve"/>) assigns: the method
    /// name plus its argument labels, then its parameter types, never a numeric suffix.
    /// <para>
    /// First-declared ownership is deliberate here, unlike the ladder's content-based default.
    /// Before generic parameters were respelled by position, these siblings' closed signatures
    /// differed only in a generic-parameter spelling, so the collision gate missed them and the
    /// emitter's per-type signature set let the first-declared member ship under the plain name
    /// (CryptoKit's <c>HKDF.deriveKey(inputKeyMaterial:info:outputByteCount:)</c> as
    /// <c>DeriveKey</c>) while dropping the rest. Keeping that owner keeps every shipped call site
    /// bound to the same Swift member; only the members that used to be dropped gain a name.
    /// </para>
    /// Null means no label or type separates the member from a sibling, which C# cannot express.
    /// A pure function of the method set and the pairing, so the preflight and the emitter agree.
    /// </summary>
    internal static string? ResolveCsmMethodNameInput(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase)
    {
        var family = CollectCsmSiblingFamily(method, parentTypeDecl, pairing, typeDatabase);
        if (family.Count < 2)
            return method.Name;

        // One resolution per family and pairing: the preflight and the emitter both ask, once for
        // each member, and the ladder records every rename it makes in the binding report. The
        // selected protocol is part of the key because family membership depends on it.
        var familyKey = method.MethodType + (method.IsAsync ? "#async#" : "#")
            + BuildCSharpSignatureKey(NameProvider.ToPascalCase(method.Name), method, pairing, typeDatabase) + "#"
            + string.Join("|", pairing.Select(p => p.Param.GenericParam.TypeName + ":" + p.Param.ConstraintProtocol + "=" + p.Conformer.SwiftQualifiedName));
        var memo = s_csmFamilyAssignments.GetValue(parentTypeDecl, _ => new Dictionary<string, Dictionary<MethodDecl, OverloadNameAssignment>>(StringComparer.Ordinal));
        Dictionary<MethodDecl, OverloadNameAssignment>? assignments;
        lock (memo)
        {
            if (!memo.TryGetValue(familyKey, out assignments))
            {
                // The ladder reads the contested name off the key's `Name(` prefix.
                string ProjectedKey(MethodDecl member, string nameInput) =>
                    NameProvider.ToPascalCase(nameInput) + "(" + BuildCSharpSignatureKey(string.Empty, member, pairing, typeDatabase) + ")";

                // The ladder reserves every uncontested member's natural key, so it is handed the
                // whole surface the family's names land in — every same-kind member closed under
                // this pairing — not the family alone; otherwise `deriveKey(material:info:)` could
                // be renamed onto a real `deriveKeyMaterialInfo(material:info:)` sibling. Those
                // members only reserve their key — one per key, so they never form a contested
                // family of their own that this lane does not emit.
                var scope = family.Select(m => (m, ProjectedKey(m, m.Name))).ToList();
                var reservedKeys = new HashSet<string>(scope.Select(s => s.Item2), StringComparer.Ordinal);
                var discovery = ConcreteSpecializationEngine.PublishedDiscovery(parentTypeDecl);
                foreach (var other in parentTypeDecl.Methods)
                {
                    if (other.IsConstructor || other.IsAccessor || other.IsSubscriptAccessor) continue;
                    if (other.MethodType != method.MethodType) continue;
                    // A member of the other lane declares other names (an async one `{Name}Async`
                    // with a trailing CancellationToken), so it reserves none of this lane's.
                    if (other.IsAsync != method.IsAsync) continue;
                    if (family.Any(f => ReferenceEquals(f, other))) continue;
                    // A sibling under another constraint reserves a name only where the emission
                    // walk writes its specialization for these conformers (as its family admits it,
                    // CollectCsmSiblingFamily).
                    if (!IsSpecializedUnderSameConstraint(other, pairing)
                        && (RebindPairingToSibling(other, pairing, discovery) is not { } otherPairing
                            || !ConformerPairingSatisfiesCoupling(otherPairing)
                            || !CanEmitConcreteOverloadForPairing(other, parentTypeDecl, otherPairing, typeDatabase, out _, checkSiblingCollision: false)))
                        continue;
                    var otherKey = ProjectedKey(other, other.Name);
                    if (reservedKeys.Add(otherKey))
                        scope.Add((other, otherKey));
                }

                // The scope lists the family first, in declaration order, and every other member
                // holds a distinct key, so the one contested family is exactly `family`.
                assignments = OverloadNameDisambiguator.Resolve(
                    scope,
                    ProjectedKey,
                    m => NameProvider.ToPascalCase(m.Name),
                    bareNameOwner: contested => contested[0]);
                memo[familyKey] = assignments;
            }
        }
        var assignment = assignments.TryGetValue(method, out var a) ? a : OverloadNameAssignment.Natural;
        return assignment.IsRefused ? null : assignment.NameInput ?? method.Name;
    }

    // Keyed by reference identity of the parent (TypeDecl is a record), so it lives exactly as
    // long as the declaration model it describes.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TypeDecl, Dictionary<string, Dictionary<MethodDecl, OverloadNameAssignment>>> s_csmFamilyAssignments = new();

    /// <summary>
    /// The C# factory name a constructor specialization emits under, or null when it is refused.
    /// Every generic initializer closes to <c>From{Conformers}</c> under a pairing, whatever its
    /// argument labels, so initializers that differ only by label
    /// (<c>init&lt;B: ContiguousBytes&gt;(x963Representation:)</c>,
    /// <c>init&lt;B: ContiguousBytes&gt;(rawRepresentation:)</c>,
    /// <c>init&lt;B: RandomAccessCollection&gt;(derRepresentation:)</c>) contend for one factory per
    /// conformer. The family is every initializer the emission walk really emits for the same
    /// conformers whose factory closes to the same C# signature, whichever protocol its generic
    /// parameter is constrained to.
    /// <para>
    /// The first-declared member keeps <c>From{Conformers}</c>: it is the one the per-type signature
    /// set let ship under that name, so shipped call sites keep their Swift initializer. Every later
    /// member is named <c>From{Labels}</c> (<c>FromRawRepresentation</c>), a function of its own labels
    /// only, so inserting a sibling cannot rename it. A later member with no label, or whose label
    /// name is another member's natural factory or another later member's label name, is refused
    /// (null): no name in this lane separates it, and a C# overload cannot be told apart by labels.
    /// </para>
    /// A pure function of the method set and the pairing, so the preflight and the emitter agree.
    /// </summary>
    internal static string? ResolveCsmConstructorFactoryName(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase)
    {
        var natural = BuildFactoryConstructorName(pairing);
        if (!method.IsConstructor)
            return natural;
        var thisKey = BuildCSharpSignatureKey(natural, method, pairing, typeDatabase);
        var memoKey = thisKey + "#" + string.Join("|", pairing.Select(p =>
            (p.Param.IsParentGeneric ? "^" : "") + p.Param.GenericParam.TypeName + "=" + p.Conformer.SwiftQualifiedName));

        // The names depend on which specializations the current attempt withdrew, so a retry
        // (a new EmissionAttempt over the same declarations) resolves them afresh.
        var familyMemo = s_csmCtorFamilyNames.GetValue(parentTypeDecl, _ => new CtorFamilyMemo());
        Dictionary<string, Dictionary<MethodDecl, string?>> memo;
        lock (familyMemo)
        {
            if (!ReferenceEquals(familyMemo.Attempt, EmissionAttempt.Current))
            {
                familyMemo.Attempt = EmissionAttempt.Current;
                familyMemo.Names.Clear();
            }
            memo = familyMemo.Names;
            if (memo.TryGetValue(memoKey, out var cached) && cached.TryGetValue(method, out var cachedName))
                return cachedName;
        }

        var discovery = ConcreteSpecializationEngine.PublishedDiscovery(parentTypeDecl);
        // (member, its rebound pairing) in declaration order — the order the emission walk visits.
        var family = new List<(MethodDecl Member, (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] Pairing)>();
        // The natural factory keys every other initializer claims for these conformers; a label
        // name must not land on one of them.
        var reservedKeys = new HashSet<string>(StringComparer.Ordinal) { thisKey };
        foreach (var other in parentTypeDecl.Methods)
        {
            if (!other.IsConstructor) continue;
            var otherPairing = ReferenceEquals(other, method)
                ? pairing
                : RebindConstructorPairingToSibling(other, pairing, discovery);
            if (otherPairing is null) continue;
            // Only an initializer the emission walk really emits for these conformers holds a
            // factory: every gate but this naming one, the walk's per-method where clause on a
            // generic parent, no async initializer (the async lane emits no constructors), and no
            // specialization an earlier attempt withdrew (EmitSpecializationOwned refuses it).
            // The asking member is held to the same gates, so a member refused after naming (an
            // ambiguous shortened call) never takes the shipped name from the one that emits.
            if (other.IsAsync
                || EmissionAttempt.TryGetFault(DeclIdFactory.ForSpecialization(DeclIdFactory.ForMethod(other), SpecializationKey(otherPairing)), out _)
                || !ConformerPairingSatisfiesCoupling(otherPairing)
                || !ConcreteSpecializationEngine.PublishedParentTupleSatisfiesMethodConstraints(other, parentTypeDecl, otherPairing)
                || !CanEmitConcreteOverloadForPairing(other, parentTypeDecl, otherPairing, typeDatabase, out _, checkSiblingCollision: false))
                continue;
            var otherKey = ReferenceEquals(other, method)
                ? thisKey
                : BuildCSharpSignatureKey(BuildFactoryConstructorName(otherPairing), other, otherPairing, typeDatabase);
            if (!string.Equals(otherKey, thisKey, StringComparison.Ordinal))
            {
                reservedKeys.Add(otherKey);
                continue;
            }
            family.Add((other, otherPairing));
        }

        var names = new Dictionary<MethodDecl, string?>(ReferenceEqualityComparer.Instance);
        if (family.Count < 2)
        {
            foreach (var (member, _) in family)
                names[member] = natural;
        }
        else
        {
            names[family[0].Member] = natural;
            // A label name must not land on a member the type already declares under that name.
            var declaredNames = new HashSet<string>(
                parentTypeDecl.Methods.Where(m => !m.IsConstructor).Select(m => NameProvider.ToPascalCase(m.Name))
                    .Concat(parentTypeDecl.Properties.Select(p => NameProvider.ToPascalCase(p.Name))),
                StringComparer.Ordinal);
            var suffixes = family.Select(f => BaseHandler.BuildFactoryLabelSuffix(f.Member)).ToList();
            for (var i = 1; i < family.Count; i++)
            {
                var (member, memberPairing) = family[i];
                var suffix = suffixes[i];
                // No labels, or the labels of another member of the family: the labels do not tell
                // the two apart, and Swift itself picks between same-labelled initializers by
                // their constraints, so a label-named factory could reach the other one. Distinct
                // suffixes give distinct names, so two label names never share a key.
                var name = "From" + suffix;
                var refused = suffix.Length == 0
                    || suffixes.Where((other, j) => j != i && string.Equals(other, suffix, StringComparison.Ordinal)).Any()
                    || declaredNames.Contains(name)
                    || reservedKeys.Contains(BuildCSharpSignatureKey(name, member, memberPairing, typeDatabase));
                names[member] = refused ? null : name;
            }
        }

        lock (familyMemo)
        {
            if (!memo.TryGetValue(memoKey, out var stored))
                memo[memoKey] = stored = new Dictionary<MethodDecl, string?>(ReferenceEqualityComparer.Instance);
            foreach (var (member, name) in names)
                stored[member] = name;
        }
        return names.TryGetValue(method, out var resolved) ? resolved : natural;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TypeDecl, CtorFamilyMemo> s_csmCtorFamilyNames = new();

    private sealed class CtorFamilyMemo
    {
        public EmissionAttempt? Attempt;
        public readonly Dictionary<string, Dictionary<MethodDecl, string?>> Names = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// The pairing the emission walk builds for the sibling initializer <paramref name="sibling"/>
    /// with the same conformers: each of the pairing's parameters matched to the sibling's discovered
    /// parameter of the same (positional) spelling that holds the same conformer, whatever protocol
    /// discovery selected for it — a conformer of two protocols closes initializers constrained to
    /// either one to the same factory. Null when discovery did not specialize the sibling for exactly
    /// these conformers.
    /// </summary>
    private static (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[]? RebindConstructorPairingToSibling(
        MethodDecl sibling,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        IReadOnlyList<ConcreteSpecializationEngine.SpecializableMethod>? discovery)
    {
        var discovered = discovery?.FirstOrDefault(s => ReferenceEquals(s.Method, sibling));
        if (discovered is null || discovered.SpecializableParams.Count != pairing.Length)
            return null;
        if (discovered.SpecializableParams.Count > 1
            && ComputePairingCount(discovered.SpecializableParams) > MaxCsmCartesianProductSize)
            return null;

        var rebound = new (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[pairing.Length];
        for (int i = 0; i < pairing.Length; i++)
        {
            var (param, conformer) = pairing[i];
            var siblingParam = discovered.SpecializableParams.FirstOrDefault(p =>
                p.IsParentGeneric == param.IsParentGeneric
                && string.Equals(p.GenericParam.TypeName, param.GenericParam.TypeName, StringComparison.Ordinal));
            var siblingConformer = siblingParam?.Conformers.FirstOrDefault(c =>
                string.Equals(c.SwiftQualifiedName, conformer.SwiftQualifiedName, StringComparison.Ordinal));
            if (siblingParam is null || siblingConformer is null)
                return null;
            rebound[i] = (siblingParam, siblingConformer);
        }
        return rebound;
    }

    /// <summary>Swift-source-shaped rendering of a constructor specialization, for the rename record.</summary>
    private static string DescribeCsmConstructor(
        MethodDecl method,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing)
    {
        var labels = string.Concat(method.CSSignature.Skip(1)
            .Where(a => a.SwiftTypeSpec is { IsEmptyTuple: false })
            .Select(a => (string.IsNullOrEmpty(a.GetSwiftName()) ? "_" : a.GetSwiftName()) + ":"));
        return $"init({labels}) [{string.Join(", ", pairing.Select(p => $"{p.Param.GenericParam.TypeName} = {p.Conformer.SwiftQualifiedName}"))}]";
    }

    private static bool AreNonGenericParamsCompatible(
        MethodDecl method,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase)
    {
        foreach (var arg in method.CSSignature.Skip(1))
        {
            if (arg.SwiftTypeSpec.IsEmptyTuple) continue;
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg)) continue;
            if (arg.HasDefaultArg) continue;
            if (TryMatchGenericParam(arg.SwiftTypeSpec, pairing, method, out _, out _)) continue;

            // CSM has dedicated KeyPathFamily switch arms (see the param-render switches in
            // both the C# bridge and the Swift @_cdecl wrapper below), so it admits a
            // strict superset of the closure-bridge layer's IsAbiCategoryPassable. Honors
            // the predicate↔emitter contract: KeyPathFamily is "passable" here exactly
            // because the CSM emitter renders it.
            var category = MethodClosureBridge.ClassifyParam(arg, typeDatabase);
            if (!MethodClosureBridge.IsAbiCategoryPassableForCsm(category))
            {
                // Foundation.Data classifies as NativeRemapped (Data ↔ NSData), which the
                // closure-bridge layer treats as not-passable because it has no concrete-param
                // renderer there. The CSM emitter DOES render it: a concrete Data param crosses
                // the hand-authored @_cdecl boundary as the canonical two-Int-word decomposition
                // (public byte[] → Swift.Foundation.Data.FromByteArray → two nint words → Swift
                // unsafeBitCast back to Foundation.Data), the same ownership-balanced shape the
                // ordinary method/constructor cdecl wrappers use (CdeclParamMapper Foundation.Data
                // arm). Admit it here so the predicate↔emitter contract holds — the param-render
                // switches below carry the matching NativeRemapped/Data arms.
                if (IsConcreteFoundationDataParam(arg))
                    continue;
                // A frozen, trivially-copyable struct param projects to a C# value struct
                // implementing ISwiftObject. The CSM param-render switches give it a pin-and-pass
                // arm (C# passes `(IntPtr)(&v)`; the Swift wrapper reads it back via
                // assumingMemoryBound(to:).pointee), so admit it here even though FrozenStruct is
                // not in the closure-bridge layer's passable set. ProjectsAsBlittableValueStruct
                // keeps it tight -- RMM/remapped/ObjC/non-copyable structs (no value-struct
                // projection) still reject.
                if (category == MethodClosureBridge.ParamAbiCategory.FrozenStruct
                    && arg.SwiftTypeSpec is NamedTypeSpec frozenParamNamed
                    && typeDatabase.TryGetTypeRecord(frozenParamNamed, out var frozenParamRecord)
                    && ProjectsAsBlittableValueStruct(frozenParamNamed, frozenParamRecord))
                    continue;
                return false;
            }

            // …but the KeyPathFamily renderer (BuildKeyPathPublicCSharpType) can only produce a
            // valid signature when every KeyPath generic argument resolves to a qualified C#
            // type. A foreign-framework root (e.g. CoreSpotlight's CSSearchableItemAttributeSet
            // in an AppIntents-only generation) has no TypeRecord and would render unqualified,
            // failing to compile. Reject the specialization rather than emit broken code —
            // mirroring the null-return the projection-based path already uses for the same case.
            if (category == MethodClosureBridge.ParamAbiCategory.KeyPathFamily &&
                arg.SwiftTypeSpec is NamedTypeSpec keyPathSpec &&
                !keyPathSpec.GenericParameters.All(g => IsKeyPathGenericArgResolvable(g, typeDatabase)))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// A concrete (non-generic) <c>Foundation.Data</c> parameter. The CSM param-render switches
    /// give it the two-Int-word decomposition arm (public <c>byte[]</c> on the C# side,
    /// <c>unsafeBitCast</c> reconstruction on the Swift side), so the compatibility preflight
    /// admits it even though it classifies as the not-otherwise-passable <c>NativeRemapped</c>
    /// category. Kept tight to Foundation.Data — other NativeRemapped types (NSString, NSURL, …)
    /// have no concrete-param renderer here and must still reject.
    /// </summary>
    private static bool IsConcreteFoundationDataParam(ArgumentDecl arg)
        => arg.SwiftTypeSpec is NamedTypeSpec named && named.Name == FoundationDataSwiftName;

    private const string FoundationDataSwiftName = "Foundation.Data";

    private static bool IsGenericParamType(TypeSpec typeSpec, string genericParamName)
    {
        return typeSpec is NamedTypeSpec named && named.Name == genericParamName;
    }

    /// <summary>
    /// Returns the alternate depth variant of a generic param name, or the name itself when
    /// there is none. Method-level generics can appear as τ_0_0 (on non-generic parents) or
    /// τ_1_0 (on generic parents), so a mention under either spelling is accepted.
    /// <para>
    /// The twin is withheld when it is itself one of the <paramref name="declaredNames"/>: on a
    /// generic parent, τ_0_0 is the parent's first parameter and τ_1_0 the method's first, two
    /// different parameters, so a mention of one never stands for the other.
    /// </para>
    /// </summary>
    private static string GetAlternateDepthName(string genericParamName, IReadOnlySet<string> declaredNames)
    {
        string twin;
        if (genericParamName.StartsWith("τ_1_"))
            twin = "τ_0_" + genericParamName.Substring(4);
        else if (genericParamName.StartsWith("τ_0_"))
            twin = "τ_1_" + genericParamName.Substring(4);
        else
            return genericParamName;
        return declaredNames.Contains(twin) ? genericParamName : twin;
    }

    /// <summary>
    /// The generic parameter names in scope for a specialization: every parameter the pairing
    /// binds, plus the method's own generic signature and its parent's parameters. The method
    /// matters: a pairing binds only the constrained parameters, and an unconstrained one it
    /// leaves out is still a parameter in scope whose name must not be read as a twin.
    /// </summary>
    private static IReadOnlySet<string> DeclaredGenericNames(
        IEnumerable<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)> pairing,
        MethodDecl? method)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (param, _) in pairing)
            names.Add(param.GenericParam.TypeName);
        if (method is not null)
        {
            foreach (var generic in method.GenericParameters)
                names.Add(generic.TypeName);
            if (method.ParentDecl is TypeDecl parent)
            {
                foreach (var generic in parent.GenericParameters)
                    names.Add(generic.TypeName);
            }
        }
        return names;
    }

    private static bool IsSelfReturn(TypeSpec returnTypeSpec)
    {
        return returnTypeSpec is NamedTypeSpec named &&
               (named.Name == "Self" || named.Name.EndsWith(".Self"));
    }

    private static bool IsOptionalReturn(TypeSpec returnTypeSpec)
    {
        return returnTypeSpec is NamedTypeSpec named &&
               (named.Name == "Swift.Optional" || named.Name == "Optional");
    }

    /// <summary>
    /// True when <paramref name="typeSpec"/> is Swift's uninhabited <c>Never</c>, or an
    /// <c>Optional&lt;Never&gt;</c> (whose only inhabitant is <c>nil</c>) — the shapes an associated
    /// type bound to <c>Never</c> produces once specialized. Deliberately precise: an inhabited
    /// container of <c>Never</c> (e.g. an empty <c>Array&lt;Never&gt;</c>) or a <c>() -&gt; Never</c>
    /// closure value is NOT uninhabited and is not matched, so this never over-suppresses a member
    /// that can still carry a usable value.
    /// </summary>
    internal static bool IsUninhabitedNeverReturn(TypeSpec typeSpec)
    {
        if (typeSpec is not NamedTypeSpec named)
            return false;
        if (named.Name == "Swift.Never" || named.Name == "Never")
            return true;
        if ((named.Name == "Swift.Optional" || named.Name == "Optional")
            && named.GenericParameters.Count == 1)
            return IsUninhabitedNeverReturn(named.GenericParameters[0]);
        return false;
    }

    /// <summary>
    /// Checks if any non-generic parameter references the generic type parameter in a complex
    /// type position (e.g., DataResponse&lt;τ_0_0, Error&gt;). These can't be simply substituted.
    /// Also checks the return type for any generic param reference at any depth.
    /// </summary>
    private static bool HasNonGenericParamReferencingGeneric(
        MethodDecl method,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing)
    {
        // Collect every generic name (and its alternate-depth twin) covered by the pairing.
        var declaredNames = DeclaredGenericNames(pairing, method);
        var names = new List<string>();
        foreach (var (p, _) in pairing)
        {
            names.Add(p.GenericParam.TypeName);
            names.Add(GetAlternateDepthName(p.GenericParam.TypeName, declaredNames));
        }

        foreach (var arg in method.CSSignature.Skip(1))
        {
            if (arg.SwiftTypeSpec.IsEmptyTuple) continue;
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg)) continue;
            if (arg.HasDefaultArg) continue;
            if (TryMatchGenericParam(arg.SwiftTypeSpec, pairing, method, out _, out _)) continue;

            // This non-generic param must not reference any of the pairing generics.
            foreach (var name in names)
            {
                if (ContainsGenericParam(arg.SwiftTypeSpec, name)) return true;
            }
        }

        // Return-type pass: flag a param reference under an alternate-depth twin that wasn't
        // picked up by returnsGenericParam (matches prior single-param behavior).
        var returnTypeSpec = method.CSSignature.First().SwiftTypeSpec;
        if (!returnTypeSpec.IsEmptyTuple)
        {
            foreach (var (p, _) in pairing)
            {
                var altName = GetAlternateDepthName(p.GenericParam.TypeName, declaredNames);
                if (altName != p.GenericParam.TypeName && ContainsGenericParam(returnTypeSpec, altName)) return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks if a TypeSpec contains references to a generic parameter anywhere in its tree.
    /// Used to detect complex return types like Container&lt;T&gt; that can't be trivially substituted.
    /// </summary>
    private static bool ContainsGenericParam(TypeSpec typeSpec, string genericParamName)
    {
        if (typeSpec is AssociatedTypeReferenceSpec assocRef)
        {
            // e.g., τ_0_0.SerializedObject — base type references the generic param
            return assocRef.BaseType == genericParamName;
        }
        else if (typeSpec is NamedTypeSpec named)
        {
            // Match exact name (τ_0_0) and associated type references (τ_0_0.SerializedObject)
            if (named.Name == genericParamName || named.Name.StartsWith(genericParamName + ".")) return true;
            return named.GenericParameters.Any(gp => ContainsGenericParam(gp, genericParamName));
        }
        else if (typeSpec is TupleTypeSpec tuple)
        {
            return tuple.Elements.Any(e => ContainsGenericParam(e, genericParamName));
        }
        else if (typeSpec is ClosureTypeSpec closure)
        {
            return ContainsGenericParam(closure.ReturnType, genericParamName) ||
                   ContainsGenericParam(closure.Arguments, genericParamName);
        }
        // Check generic parameters on any TypeSpec (they're defined on the base class)
        return typeSpec.GenericParameters.Any(gp => ContainsGenericParam(gp, genericParamName));
    }

    // Parameters spelled two ways beyond which the seed keys only a signature's uniform spellings.
    private const int MaxSeedSpellingVariants = 6;

    /// <summary>
    /// Builds a key representing the C# method signature (name + parameter types)
    /// to prevent emitting duplicate overloads.
    /// </summary>
    /// Builds the same signature key format as <see cref="BuildCSharpSignatureKey"/> for each C#
    /// signature the main method pipeline emits for a non-generic method: its primary, which keeps
    /// every defaulted parameter; its trailing trims, which <see cref="DefaultParameterOverloadEmitter"/>
    /// emits unless the primary already carries every trailing default inline; and the form omitting
    /// every default. Used to pre-seed the dedup set so CSM overloads don't collide with any of them.
    /// <para>
    /// Each parameter is keyed under the spelling a specialization's key gives the same Swift type
    /// (<see cref="ResolveSignatureKeyCSharpType"/>) and under the type the method pipeline declares
    /// (its public projection), in every combination where the two differ. The method declares the
    /// projection, and a specialization over a conformer keys the conformer's C# type, which is that
    /// projection too where the two differ in spelling (<c>Foundation.Data</c> projects to
    /// <c>byte[]</c>, the type a <c>[UInt8]</c> conformer declares).
    /// </para>
    internal static IEnumerable<string> BuildCSharpSignatureKeysForNonGeneric(
        string methodName,
        MethodDecl method,
        ITypeDatabase typeDatabase)
    {
        var args = method.CSSignature.Skip(1)
            .Where(arg => !arg.SwiftTypeSpec.IsEmptyTuple && !DefaultParameterOverloadEmitter.IsDebugParameter(arg))
            .ToList();
        var moduleName = method.ModuleDecl?.Name;
        var spellings = args.ToDictionary<ArgumentDecl, ArgumentDecl, string[]>(
            arg => arg,
            arg => new[]
            {
                CanonicalSignatureKeyType(ResolveSignatureKeyCSharpType(arg.SwiftTypeSpec, typeDatabase), moduleName),
                ResolveDeclaredParameterKeyType(arg.SwiftTypeSpec, method, typeDatabase),
            }.OfType<string>().Distinct(StringComparer.Ordinal).ToArray(),
            ReferenceEqualityComparer.Instance);
        // NativeIntOverloadEmitter adds an overload taking int/uint for every Int/UInt parameter at
        // once, so it is one more signature, not a spelling to mix with the others.
        var convenience = args.ToDictionary<ArgumentDecl, ArgumentDecl, string?>(
            arg => arg, arg => NativeIntConvenienceKeyType(arg.SwiftTypeSpec), ReferenceEqualityComparer.Instance);
        IEnumerable<string> Keys(IEnumerable<ArgumentDecl> kept)
        {
            var keptArgs = kept.ToList();
            // A signature with many parameters spelled two ways keys only its two uniform spellings.
            if (keptArgs.Count(arg => spellings[arg].Length > 1) > MaxSeedSpellingVariants)
            {
                return
                [
                    string.Join("|", keptArgs.Select(arg => spellings[arg][0]).Prepend(methodName)),
                    string.Join("|", keptArgs.Select(arg => spellings[arg][^1]).Prepend(methodName)),
                ];
            }
            List<string> prefixes = [methodName];
            foreach (var arg in keptArgs)
            {
                var options = spellings[arg];
                prefixes = prefixes.SelectMany(prefix => options.Select(option => prefix + "|" + option)).ToList();
            }
            if (keptArgs.Any(arg => convenience[arg] != null))
            {
                prefixes.Add(string.Join("|", keptArgs.Select(arg => convenience[arg] ?? spellings[arg][0]).Prepend(methodName)));
                prefixes.Add(string.Join("|", keptArgs.Select(arg => convenience[arg] ?? spellings[arg][^1]).Prepend(methodName)));
            }
            return prefixes;
        }

        var forms = new List<IEnumerable<ArgumentDecl>> { args };
        if (!DefaultParameterOverloadEmitter.AllTrailingDefaultsAreCSharpMappable(method, typeDatabase))
        {
            for (int end = args.Count; end > 0 && args[end - 1].HasDefaultArg; end--)
                forms.Add(args.Take(end - 1));
        }
        forms.Add(args.Where(arg => !arg.HasDefaultArg));
        return forms.SelectMany(Keys).Distinct(StringComparer.Ordinal);
    }

    /// <summary>
    /// The type a parameter of <paramref name="typeSpec"/> takes in the int/uint convenience
    /// overload <see cref="NativeIntOverloadEmitter"/> adds beside a method with an Int or UInt
    /// parameter, or null when it is not such a parameter.
    /// </summary>
    private static string? NativeIntConvenienceKeyType(TypeSpec typeSpec)
    {
        static string? Scalar(TypeSpec spec) => spec is NamedTypeSpec { GenericParameters.Count: 0, InnerType: null } named
            ? named.Name switch { "Swift.Int" or "Int" => "int", "Swift.UInt" or "UInt" => "uint", _ => null }
            : null;
        if (typeSpec is NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 } optional)
            return Scalar(optional.GenericParameters[0]) is { } inner ? inner + "?" : null;
        return Scalar(typeSpec);
    }

    /// <summary>
    /// The C# type the method pipeline declares for a parameter of <paramref name="typeSpec"/>, in
    /// the canonical key spelling; null when the type has no projection.
    /// </summary>
    private static string? ResolveDeclaredParameterKeyType(TypeSpec typeSpec, MethodDecl method, ITypeDatabase typeDatabase)
    {
        try
        {
            var projection = new TypeProjectionFactory().Project(typeSpec, new ProjectionContext
            {
                TypeDatabase = typeDatabase,
                IsParameter = true,
                ParentTypeDecl = method.ParentDecl as TypeDecl,
                CurrentModuleName = method.ModuleDecl?.Name,
            });
            return string.IsNullOrEmpty(projection?.PublicType)
                ? null
                : CanonicalSignatureKeyType(projection.PublicType, method.ModuleDecl?.Name);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// One spelling for a C# type in a signature key: no <c>global::</c> alias and no prefix naming
    /// the module's own namespace, so a type keyed by its record's qualified name and the same type
    /// keyed by a conformer hint's bare name contend for one key.
    /// </summary>
    internal static string CanonicalSignatureKeyType(string csharpType, string? moduleName)
    {
        var spelled = csharpType.Replace("global::", string.Empty, StringComparison.Ordinal);
        return string.IsNullOrEmpty(moduleName)
            ? spelled
            : System.Text.RegularExpressions.Regex.Replace(
                spelled, $@"(?<![\w.]){System.Text.RegularExpressions.Regex.Escape(moduleName)}\.", string.Empty);
    }

    /// <summary>
    /// The name suffix of a specialization whose C# parameters cannot tell its conformer: one
    /// readable token (<see cref="BuildReadableFactoryTypeToken"/>, the <c>From…</c> factory spelling)
    /// for each method-own conformer that no parameter the caller passes mentions, in pairing order.
    /// Empty when every method-own conformer shows in a parameter.
    /// <para>
    /// <c>decode&lt;T: Cell&gt;(_ type: T.Type = T.self, atIndex: Int) -&gt; T</c> leaves its
    /// defaulted metatype out, so every specialization would project to <c>Decode(nint)</c>, and C#
    /// cannot overload on the result. Each is named by its conformer instead
    /// (<c>DecodeTestLibTimestamp</c>, <c>DecodeTestLibFlag</c>). The suffix applies even when the
    /// module declares one conformer, so a conformer a later version adds never renames or retargets
    /// the member an existing one already has. A parent generic needs none: its conformer closes the
    /// receiver. The token keeps the namespace for the same reason: two modules' <c>Flag</c> types
    /// never contend for one name.
    /// </para>
    /// <para>
    /// Which parameters the caller passes depends on the lane. The sync primary omits a defaulted
    /// parameter the pairing does not specialize (<see cref="IsOmittedDefault"/>). The async primary
    /// (<paramref name="primaryKeepsDefaults"/>) keeps every parameter, so a defaulted
    /// <c>styles: [T] = []</c> shows its conformer there; a defaulted metatype of the generic
    /// (<c>T.Type = T.self</c>) still does not, since a metatype names no conformer in C#.
    /// </para>
    /// </summary>
    internal static string HiddenConformerNameSuffix(
        MethodDecl method,
        IReadOnlyList<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)> pairing,
        ITypeDatabase typeDatabase,
        bool primaryKeepsDefaults = false)
    {
        if (method.IsConstructor || method.IsExtensionPropertyGetter)
            return string.Empty;

        var declaredNames = DeclaredGenericNames(pairing, method);
        var pairingArray = pairing as (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] ?? pairing.ToArray();
        var suffix = new System.Text.StringBuilder();
        foreach (var (param, conformer) in pairing)
        {
            if (param.IsParentGeneric)
                continue;
            var name = param.GenericParam.TypeName;
            var alternate = GetAlternateDepthName(name, declaredNames);
            // A defaulted parameter the pairing specializes is passed, not omitted (IsOmittedDefault),
            // so it shows its conformer like any other.
            var shown = method.CSSignature.Skip(1).Any(arg =>
                !arg.SwiftTypeSpec.IsEmptyTuple
                && !DefaultParameterOverloadEmitter.IsDebugParameter(arg)
                && (primaryKeepsDefaults
                    ? !arg.HasDefaultArg || !IsMetatypeOf(arg.SwiftTypeSpec, name, alternate)
                    : !IsOmittedDefault(arg, pairingArray, method))
                && (ContainsGenericParam(arg.SwiftTypeSpec, name)
                    || (alternate != name && ContainsGenericParam(arg.SwiftTypeSpec, alternate))));
            if (!shown)
                suffix.Append(BuildReadableFactoryTypeToken(ResolveConformerCSharpTypeRef(conformer, typeDatabase)));
        }
        return suffix.ToString();
    }

    /// <summary>The metatype of generic parameter <paramref name="name"/> (or its alternate-depth twin).</summary>
    private static bool IsMetatypeOf(TypeSpec typeSpec, string name, string alternate)
        => typeSpec is NamedTypeSpec named
           && (named.Name == name + ".Type" || named.Name == alternate + ".Type");

    /// <summary>
    /// A specialization as the binding report names it: the Swift declaration and the conformer
    /// each generic parameter closes over.
    /// </summary>
    internal static string DescribeCsmSpecialization(
        MethodDecl method,
        IEnumerable<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)> pairing)
        => $"{SwiftOverloadCallPinning.Describe(method)} [" +
           string.Join(", ", pairing.Select(p => $"{p.Param.GenericParam.SugaredTypeName} = {p.Conformer.SwiftQualifiedName}")) + "]";

    /// <summary><c>Name|T1|T2</c> (<see cref="BuildCSharpSignatureKey"/>) as <c>Name(T1, T2)</c>.</summary>
    private static string FormatSignatureKey(string key)
    {
        var parts = key.Split('|');
        return parts[0] + "(" + string.Join(", ", parts.Skip(1)) + ")";
    }

    /// <summary>
    /// Reports a specialization withheld because the C# signature it would declare is already
    /// held. Keyed on the specialization, as every other refused pairing is, so the member a
    /// consumer would otherwise have had carries a row instead of disappearing.
    /// </summary>
    private static void RecordDuplicateSpecializationSignature(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        IReadOnlyList<(ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)> pairing,
        DeclId? surfaceOwner,
        string csSignature,
        string holder,
        ILogger logger)
    {
        var specialization = DescribeCsmSpecialization(method, pairing);
        logger.LogInformation(
            "Withholding the concrete specialization {Specialization} of '{Type}': its C# signature {Signature} is already claimed by {Holder}.",
            specialization, parentTypeDecl.Name, csSignature, holder);
        ReportCollector.RecordMemberSkipped(
            surfaceOwner ?? DeclIdFactory.ForSpecialization(DeclIdFactory.ForMethod(method), SpecializationKey(pairing)),
            parentTypeDecl,
            SkipReason.DuplicateSignature,
            $"The specialization {specialization} would declare {csSignature}, which {holder} already claims.");
    }

    private static string BuildCSharpSignatureKey(
        string methodName,
        MethodDecl method,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase)
    {
        var parts = new List<string> { methodName };
        var moduleName = method.ModuleDecl?.Name;

        foreach (var arg in method.CSSignature.Skip(1))
        {
            if (arg.SwiftTypeSpec.IsEmptyTuple) continue;
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg)) continue;
            if (IsOmittedDefault(arg, pairing, method)) continue;

            if (TryMatchGenericParam(arg.SwiftTypeSpec, pairing, method, out _, out var matchedConformer))
            {
                // Key off the emitted form so two pairings that produce identical C#
                // signatures (after SCREAMING_CASE canonicalization) collide here and
                // one of them is suppressed. Using the raw hint string would let a
                // shadow specialization slip through for SHA3_*-style conformers.
                parts.Add(CanonicalSignatureKeyType(ResolveConformerCSharpTypeRef(matchedConformer!, typeDatabase), moduleName));
            }
            else
            {
                parts.Add(CanonicalSignatureKeyType(ResolveSignatureKeyCSharpType(arg.SwiftTypeSpec, typeDatabase), moduleName));
            }
        }
        return string.Join("|", parts);
    }

    /// <summary>
    /// The C# type a signature key names for a parameter the pairing does not specialize: its public
    /// projection, with a <c>Swift.String</c> parameter spelled <c>string</c>, as every public method
    /// signature declares it and as a <c>String</c> conformer is spelled
    /// (<see cref="ResolveConformerCSharpTypeRef"/>), so a specialization over <c>String</c> and a
    /// non-generic <c>String</c> overload contend for one key.
    /// </summary>
    private static string ResolveSignatureKeyCSharpType(TypeSpec typeSpec, ITypeDatabase typeDatabase)
        => typeSpec is NamedTypeSpec { Name: "Swift.String", GenericParameters.Count: 0, InnerType: null }
            ? "string"
            : ResolvePublicCSharpType(typeSpec, typeDatabase);

    /// <summary>
    /// Checks if a TypeSpec contains any unresolved generic parameter (τ_X_Y pattern)
    /// or associated type reference anywhere in its tree.
    /// </summary>
    private static bool ContainsAnyGenericParam(TypeSpec typeSpec)
    {
        if (typeSpec is AssociatedTypeReferenceSpec)
            return true;
        if (typeSpec is NamedTypeSpec named)
        {
            if (named.Name.StartsWith("τ_")) return true;
            return named.GenericParameters.Any(ContainsAnyGenericParam);
        }
        else if (typeSpec is TupleTypeSpec tuple)
        {
            return tuple.Elements.Any(ContainsAnyGenericParam);
        }
        else if (typeSpec is ClosureTypeSpec closure)
        {
            return ContainsAnyGenericParam(closure.ReturnType) ||
                   ContainsAnyGenericParam(closure.Arguments);
        }
        return typeSpec.GenericParameters.Any(ContainsAnyGenericParam);
    }

    /// <summary>
    /// Builds the public C# type spelling for a Swift KeyPath family parameter
    /// (<c>Swift.KeyPath&lt;TRoot, TValue&gt;</c>, <c>Swift.WritableKeyPath&lt;...&gt;</c>, etc.).
    /// The Swift KeyPath family has no <c>TypeRecord</c> in any database — the family lives
    /// only in <see cref="TypeProjectionFactory"/>'s arity table — so
    /// <see cref="ResolvePublicCSharpType"/>'s fallback would drop the <c>Swift.</c>
    /// qualifier (returning a bare <c>KeyPath&lt;R,V&gt;</c> that fails to resolve). This
    /// helper mirrors <see cref="KeyPathProjection"/>'s public-type construction so the
    /// CSM emitter renders the same shape as the property/accessor path.
    /// </summary>
    private static string BuildKeyPathPublicCSharpType(NamedTypeSpec keyPathTypeSpec, ITypeDatabase typeDatabase)
    {
        // KeyPathFamilyArities (private to TypeProjectionFactory) gates this — we trust
        // the caller has already classified the type as KeyPathFamily, so the prefix is
        // always "Swift." and the short name is the last segment.
        var shortName = keyPathTypeSpec.Name.Substring("Swift.".Length);
        if (keyPathTypeSpec.GenericParameters.Count == 0)
            return $"global::Swift.{shortName}";
        var genericArgs = keyPathTypeSpec.GenericParameters
            .Select(g => ResolveKeyPathGenericArgPublicType(g, typeDatabase));
        return $"global::Swift.{shortName}<{string.Join(", ", genericArgs)}>";
    }

    /// <summary>
    /// Idiomatic public-type rendering for a KeyPath family generic argument. Mirrors the OUT
    /// path's projection-chain output (e.g. <see cref="StringProjection"/>'s <c>"string"</c>,
    /// <see cref="BoolProjection"/>'s <c>"bool"</c>) so a <c>KeyPath&lt;R, Swift.String&gt;</c> param
    /// renders as <c>Swift.KeyPath&lt;R, string&gt;</c> — matching what factory methods like
    /// <c>KeyPathFactory.MakeTitlePath()</c> return. Without this, the param signature would
    /// use <see cref="ResolvePublicCSharpType"/>'s TypeRecord-derived form (<c>Swift.SwiftString</c>)
    /// and CS1503 would fire at the call site against a <c>KeyPath&lt;R, string&gt;</c> argument.
    /// </summary>
    /// <summary>
    /// Swift primitive → idiomatic C# keyword for KeyPath generic arguments. Single source of
    /// truth shared by <see cref="ResolveKeyPathGenericArgPublicType"/> (which renders the
    /// keyword) and <see cref="IsKeyPathGenericArgResolvable"/> (which treats membership as
    /// "always resolvable without a TypeRecord"), so the two cannot drift.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> s_keyPathPrimitiveCSharpRenders =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Swift.String"] = "string",
            ["Swift.Bool"]   = "bool",
            ["Swift.Int"]    = "nint",
            ["Swift.UInt"]   = "nuint",
            ["Swift.Int8"]   = "sbyte",
            ["Swift.Int16"]  = "short",
            ["Swift.Int32"]  = "int",
            ["Swift.Int64"]  = "long",
            ["Swift.UInt8"]  = "byte",
            ["Swift.UInt16"] = "ushort",
            ["Swift.UInt32"] = "uint",
            ["Swift.UInt64"] = "ulong",
            ["Swift.Float"]  = "float",
            ["Swift.Double"] = "double",
        };

    private static string ResolveKeyPathGenericArgPublicType(TypeSpec arg, ITypeDatabase typeDatabase)
    {
        if (arg is NamedTypeSpec named &&
            s_keyPathPrimitiveCSharpRenders.TryGetValue(named.Name, out var keyword))
        {
            return keyword;
        }
        return ResolvePublicCSharpType(arg, typeDatabase);
    }

    /// <summary>
    /// A KeyPath generic argument is admissible only when it renders to a QUALIFIED, in-scope
    /// C# type. <see cref="ResolvePublicCSharpType"/> falls back to an UNqualified bare name
    /// (<c>named.Name.Split('.').Last()</c>) for any named type with no <c>TypeRecord</c> — e.g.
    /// a foreign-framework KeyPath root like CoreSpotlight's <c>CSSearchableItemAttributeSet</c>
    /// in an AppIntents-only generation — yielding a <c>PartialKeyPath&lt;CSSearchableItemAttributeSet&gt;</c>
    /// that fails to compile (CS0246). The projection-based (non-CSM) path already drops such a
    /// KeyPath by returning <c>null</c> from <c>TypeProjectionFactory.Project</c>; this mirrors
    /// that so the admissibility predicate and the renderer agree. Recurses into nested generic
    /// arguments because the renderer renders those too.
    /// </summary>
    internal static bool IsKeyPathGenericArgResolvable(TypeSpec arg, ITypeDatabase typeDatabase)
    {
        // Non-named args render to "IntPtr" (resolvable); leave that path unchanged.
        if (arg is not NamedTypeSpec named)
            return true;

        if (s_keyPathPrimitiveCSharpRenders.ContainsKey(named.Name))
            return true;

        bool hasRecord;
        try
        {
            var typeName = SwiftTypeName.FromModuleQualifiedName(named.Name);
            hasRecord = typeDatabase.TryGetTypeRecord(typeName, out _);
        }
        catch (ArgumentException)
        {
            hasRecord = false;
        }
        if (!hasRecord)
            return false;

        return named.GenericParameters.All(g => IsKeyPathGenericArgResolvable(g, typeDatabase));
    }

    /// <summary>
    /// Whether a class-pointer return (or an Optional of one) names an Objective-C class: a type
    /// the resolver records as ObjC-bridged or ObjC-rooted, which C# sees as an NSObject wrapper.
    /// <paramref name="csharpType"/> is that wrapper's global-qualified name, nullable for an
    /// Optional return.
    /// </summary>
    internal static bool TryGetObjCObjectReturnType(TypeSpec returnSpec, ITypeDatabase typeDatabase, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? csharpType)
    {
        csharpType = null;
        var isOptional = returnSpec is NamedTypeSpec { Name: "Swift.Optional" or "Optional", GenericParameters.Count: 1 };
        var spec = isOptional ? ((NamedTypeSpec)returnSpec).GenericParameters[0] : returnSpec;
        if (spec is not NamedTypeSpec { GenericParameters.Count: 0 } named
            || !typeDatabase.TryGetTypeRecord(named, out var record)
            || record.Kind == TypeRecordKind.Struct
            || !(MarshallingHelpers.IsObjCBridged(record) || MarshallingHelpers.IsObjCRooted(record)))
            return false;
        var name = record.CSharpTypeName.FullyQualifiedName;
        if (!name.StartsWith("global::", StringComparison.Ordinal))
            name = "global::" + name;
        csharpType = isOptional ? name + "?" : name;
        return true;
    }

    /// <summary>
    /// How a specialization returns a Swift array of existentials (<c>[any P]</c>): on the wire as a
    /// <c>SwiftArray</c> of the existential's container carrier, presented as the
    /// <c>IReadOnlyList</c> of the protocol interface the open-generic member returns, each element
    /// adopted by its proxy. The array cannot be marshalled on the interface type itself
    /// (<c>SwiftArray&lt;IP&gt;</c>): a protocol interface has no Swift type metadata, so sizing or
    /// reading that array throws before the wrapper is entered.
    /// </summary>
    internal readonly record struct ExistentialArrayReturn(string PublicType, string MarshalType, string ProjectionSuffix);

    /// <summary>
    /// Resolves <paramref name="existentialArrayReturn"/> through the same projection the member
    /// pipeline uses for an array-of-existentials result (<c>[any P]</c>, <c>[any P &amp; Q]</c>,
    /// <c>[Any]</c>, <c>[any Sendable]</c>). It is null for any other result. Returns false when the
    /// result is such an array but its elements name a proxy the module does not emit, or are @objc
    /// protocol existentials, so the specialization cannot be written.
    /// </summary>
    internal static bool TryResolveExistentialArrayReturn(
        TypeSpec returnSpec,
        TypeDecl parentTypeDecl,
        string moduleName,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext? emissionContext,
        out ExistentialArrayReturn? existentialArrayReturn)
    {
        existentialArrayReturn = null;
        if (returnSpec is not NamedTypeSpec { Name: "Swift.Array", GenericParameters.Count: 1 })
            return true;

        var projection = new TypeProjectionFactory().Project(returnSpec, new ProjectionContext
        {
            TypeDatabase = typeDatabase,
            IsParameter = false,
            ParentTypeDecl = parentTypeDecl,
            CurrentModuleName = moduleName,
            EmissionContext = emissionContext,
        });
        // An @objc protocol's existential is one object pointer, which an array element read through
        // an existential carrier would over-read; the open-generic member refuses the shape for the
        // same reason (MemberGateEvaluator), so its specializations do too.
        if (ExistentialHandler.HasUnsupportedObjCProtocolExistentialPosition(returnSpec, typeDatabase))
            return false;
        // Any other existential element (a composition with a class-bound or @objc member, or one
        // degraded to object) has a layout no carrier here mirrors, so the array cannot be read at
        // Swift's stride; only a well-known carrier keeps its own return path.
        if (projection is ArrayProjection { ElementProjection: ExistentialProjection { IsContainerCarriedArrayElement: false, IsWellKnownCarrier: false } })
            return false;

        // Every existential element reads through its container carrier at Swift's stride (a
        // protocol's or a composition's proxy, a bare Any's or a marker composition's unboxed value),
        // the projection the open-generic member's result uses. Marshalling the array on the public
        // element type instead (an interface, object or IntPtr) has no Swift metadata or the wrong
        // stride. A well-known carrier projection (AnyError and the like) keeps its own return path.
        if (projection is not ArrayProjection { UsesObjCContainerBridge: false, ElementProjection: ExistentialProjection { IsContainerCarriedArrayElement: true } element } array)
            return true;

        string elementConversion;
        try
        {
            // Each element read out of the array is the caller's own copy: a proxy adopts it, and a
            // bare Any's value is unboxed and the copy destroyed (Unbox alone borrows, which would
            // leave every read's retain behind).
            elementConversion = element.GetOwnedReturnElementConversion("e") ?? "e";
        }
        catch (SuppressedProxyReferenceException)
        {
            return false;
        }

        existentialArrayReturn = new ExistentialArrayReturn(
            array.PublicType,
            $"global::Swift.SwiftArray<{element.ArrayElementCarrierType}>",
            $".AsProjected(e => {elementConversion})");
        return true;
    }

    private static string ResolvePublicCSharpType(TypeSpec typeSpec, ITypeDatabase typeDatabase)
    {
        if (typeSpec is NamedTypeSpec named)
        {
            string baseName;
            try
            {
                var typeName = SwiftTypeName.FromModuleQualifiedName(named.Name);
                baseName = typeDatabase.TryGetTypeRecord(typeName, out var record)
                    ? record.CSharpTypeName.FullyQualifiedName
                    : named.Name.Split('.').Last();
            }
            catch (ArgumentException)
            {
                baseName = named.Name.Split('.').Last();
            }

            // Bound-generic return/param types (e.g. `HashedAuthenticationCode<SHA256>`)
            // must carry their type arguments through to the emitted C# signature or
            // Roslyn reports CS0305 "requires N type arguments" on the resolved open
            // generic. Recurse into GenericParameters; non-generic args fall out with
            // the existing NamedTypeSpec path.
            var rendered = named.GenericParameters.Count == 0
                ? baseName
                : $"{baseName}<{string.Join(", ", named.GenericParameters.Select(g => ResolvePublicCSharpType(g, typeDatabase)))}>";

            // A dot-qualified nested-type reference (e.g. `NestedReturnHost<Unit>.Values`)
            // carries the nested member on InnerType rather than in Name/GenericParameters
            // (see NamedTypeSpec.LLFinalStringParts). The emitted C# projection mirrors
            // Swift's nesting as a C# nested type (`Outer<Args>.Inner`); dropping InnerType
            // here silently flattens the return/param type to the bare outer generic.
            if (named.InnerType is not null)
                rendered = $"{rendered}.{ResolveInnerPublicCSharpTypeSegment(named.InnerType, typeDatabase)}";

            return rendered;
        }
        return "IntPtr";
    }

    /// <summary>
    /// Renders a nested-type segment of a dot-qualified C# type reference (the part
    /// after the first `.`). Its own name is never re-resolved via the type database —
    /// that lookup only covers top-level type names — but its generic arguments and any
    /// further-nested segments recurse through the normal resolvers.
    /// </summary>
    private static string ResolveInnerPublicCSharpTypeSegment(NamedTypeSpec inner, ITypeDatabase typeDatabase)
    {
        var name = inner.NameWithoutModule;
        var rendered = inner.GenericParameters.Count == 0
            ? name
            : $"{name}<{string.Join(", ", inner.GenericParameters.Select(g => ResolvePublicCSharpType(g, typeDatabase)))}>";
        if (inner.InnerType is not null)
            rendered = $"{rendered}.{ResolveInnerPublicCSharpTypeSegment(inner.InnerType, typeDatabase)}";
        return rendered;
    }

    private static string SanitizeTypeName(string name)
    {
        return name.Replace(".", "_").Replace("<", "_").Replace(">", "")
                   .Replace(",", "_").Replace(" ", "").Replace("[", "Arr_").Replace("]", "");
    }

    /// <summary>
    /// Builds a readable PascalCase token for the closed-specialization factory name from a
    /// C# type expression. Each identifier fragment (split on <c>.</c>, <c>&lt;</c>, <c>&gt;</c>,
    /// <c>,</c>, whitespace) is capitalised and concatenated with its internal casing intact, and an
    /// array marker <c>[]</c> becomes the word <c>Array</c>. So <c>byte[]</c> → <c>ByteArray</c>
    /// (was <c>byteArr_</c>), <c>TestLib.Outer.Inner</c> → <c>TestLibOuterInner</c>,
    /// <c>SHA256</c> → <c>SHA256</c>, <c>HashedAuthenticationCode&lt;SHA256&gt;</c> →
    /// <c>HashedAuthenticationCodeSHA256</c>.
    /// <para>
    /// Used ONLY for the C#-facing <c>From…</c> factory name — it is decoupled from the Swift
    /// <c>@_cdecl</c> symbol, which derives from <see cref="SanitizeTypeName"/> over the conformer's
    /// <c>SwiftQualifiedName</c>. Collision-safety does not depend on this token being injective:
    /// the factory name flows through <see cref="BuildCSharpSignatureKey"/> (name + emitted param
    /// types = C#'s own overload identity), so two conformers whose tokens collide either differ in
    /// parameters (valid overload) or are a genuine duplicate signature that the emittedSignatures
    /// claim withholds with a skip row — a token collision can never emit CS0111. The same token
    /// names a specialization whose conformer no parameter shows (<see cref="HiddenConformerNameSuffix"/>).
    /// </para>
    /// </summary>
    internal static string BuildReadableFactoryTypeToken(string csharpType)
    {
        if (string.IsNullOrEmpty(csharpType))
            return string.Empty;

        var sb = new System.Text.StringBuilder();
        var fragment = new System.Text.StringBuilder();

        void FlushFragment()
        {
            if (fragment.Length == 0)
                return;
            sb.Append(char.ToUpperInvariant(fragment[0]));
            if (fragment.Length > 1)
                sb.Append(fragment.ToString(1, fragment.Length - 1));
            fragment.Clear();
        }

        foreach (var c in csharpType)
        {
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                fragment.Append(c);
            }
            else if (c == '[')
            {
                // Array marker: close the element fragment and spell the array-ness out.
                FlushFragment();
                sb.Append("Array");
            }
            else
            {
                // Any other separator (. < > , space ]) ends the current fragment.
                FlushFragment();
            }
        }
        FlushFragment();

        // Drop trailing underscores so a fragment like `byteArr_` never leaks its old shape.
        var token = sb.ToString();
        return token.TrimEnd('_');
    }

    /// <summary>
    /// Builds the closed-specialization constructor factory name (<c>From…</c>) for a pairing,
    /// concatenating each conformer's readable type token. Single source of truth so the
    /// signature-key site and the emitted-method site cannot drift.
    /// </summary>
    private static string BuildFactoryConstructorName(
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing)
    {
        return "From" + string.Concat(
            pairing.Select(p => BuildReadableFactoryTypeToken(p.Conformer.CSharpType)));
    }

    // ─── Concrete parent-type name builders (generic-parent CSM path) ────

    /// <summary>
    /// Returns the Swift-side module-qualified type name of the parent, with any
    /// IsParentGeneric entries in <paramref name="pairing"/> substituted for their
    /// chosen conformer. Non-generic parents (or pairings without parent-generic
    /// entries) return the unmodified module-qualified name.
    /// </summary>
    private static string BuildConcreteParentSwiftName(
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing)
    {
        var baseName = parentTypeDecl.SwiftTypeName.ModuleQualifiedName;
        var parentEntries = pairing.Where(p => p.Param.IsParentGeneric).ToList();
        if (parentEntries.Count == 0) return baseName;

        var args = parentEntries.Select(p =>
            p.Conformer.SwiftLiteral ?? p.Conformer.SwiftQualifiedName);
        return $"{baseName}<{string.Join(", ", args)}>";
    }

    /// <summary>
    /// Returns the C#-side type name of the parent closed over its IsParentGeneric
    /// conformers (e.g. <c>GenericContainer&lt;SongItem&gt;</c>). Used both as the
    /// extension-method receiver type and as the constructor return type.
    /// </summary>
    private static string BuildConcreteParentCsharpName(
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        ITypeDatabase typeDatabase)
    {
        var parentName = ResolveParentCSharpTypeRef(parentTypeDecl, typeDatabase);
        var parentEntries = pairing.Where(p => p.Param.IsParentGeneric).ToList();
        if (parentEntries.Count == 0) return parentName;

        var args = parentEntries.Select(p => ResolveConformerCSharpTypeRef(p.Conformer, typeDatabase));
        return $"{parentName}<{string.Join(", ", args)}>";
    }

    /// <summary>
    /// True when the CSM host's parent type projects to a C# wrapper that exposes a public
    /// <c>Payload</c> SafeHandle — every pure-Swift class, non-frozen struct, complex enum and
    /// frozen-struct-projected-as-class. False for the handle-accessor flavors: an ObjC-rooted
    /// class carries its pointer as <c>NSObject.Handle</c> and emits no <c>Payload</c> (see
    /// <c>ClassHandler</c>'s ObjC-boundary branch), and a native-remapped type has no Swift
    /// payload at all. This is the receiver-side counterpart of the same
    /// <c>NativeTypeName != null || UsesHandleAccessor</c> oracle
    /// <see cref="ClassifyConformerStructurally"/> applies to argument conformers.
    /// </summary>
    /// <summary>
    /// Receiver-side counterpart of the <see cref="StructuralEmitReject.BlittableStructProjection"/>
    /// conformer reject: true when the CSM host's PARENT type projects to a plain C# value
    /// <c>struct</c> rather than a wrapper class — a <c>@frozen</c>, trivially-copyable struct,
    /// admitted by the same <see cref="ProjectsAsBlittableValueStruct"/> oracle the argument side
    /// uses.
    ///
    /// <para>Neither handle-based receiver expression exists on such a projection. The
    /// frozen-struct handler writes the public <c>Payload</c> SafeHandle only for the
    /// reference-bearing flavor, while the value flavor's explicit
    /// <c>ISwiftObject.SwiftHandle</c> throws. Ordinary CSM methods are therefore refused.
    /// A synthesized property-recovery getter is the narrow exception: it takes the address of
    /// its closed extension receiver and passes those inline bytes directly. A refused method
    /// does not land on the open-generic surface either: that surface renders
    /// <c>SwiftSelf&lt;{Parent}&gt;</c> on a non-generic <c>{Parent}_PInvoke</c> class, which
    /// cannot name the parent's own generic parameter, so validation refuses it there too and
    /// it keeps a skip marker.</para>
    ///
    /// <para>Static members and constructors take no receiver, so they stay admissible — the
    /// callers pair this with the same <c>isStatic</c> they hand the emitter.</para>
    /// </summary>
    internal static bool ParentProjectsAsValueStruct(
        TypeDecl parentTypeDecl,
        ITypeDatabase typeDatabase)
    {
        // A Swift class always projects to a C# class carrying a Payload SafeHandle, so it can
        // never be this shape whatever its type record happens to say. The decl is the stronger
        // fact of the two: a record can be a stale or coarse registration (a struct-kind entry
        // standing in for a nominal type), and reading it alone would refuse a class receiver
        // that binds perfectly well.
        if (parentTypeDecl is ClassDecl) return false;
        if (parentTypeDecl.SwiftTypeName is null) return false;
        if (!typeDatabase.TryGetTypeRecord(parentTypeDecl.SwiftTypeName, out var record)) return false;
        return ProjectsAsBlittableValueStruct(
            new NamedTypeSpec(parentTypeDecl.SwiftTypeName.ModuleQualifiedName), record);
    }

    private static bool ParentExposesPayloadSafeHandle(
        TypeDecl parentTypeDecl,
        ITypeDatabase typeDatabase)
    {
        if (parentTypeDecl is ClassDecl classDecl && classDecl.IsObjCRooted)
            return false;
        if (parentTypeDecl.SwiftTypeName != null &&
            typeDatabase.TryGetTypeRecord(parentTypeDecl.SwiftTypeName, out var record) &&
            (record.NativeTypeName != null || MarshallingHelpers.UsesHandleAccessor(record)))
            return false;
        return true;
    }

    /// <summary>
    /// Resolves the C# type-reference name of the CSM host's PARENT type as it is actually
    /// declared. The counterpart of <see cref="ResolveConformerCSharpTypeRef"/> for the
    /// receiver/constructed side, and gated on the same condition.
    ///
    /// <para><see cref="TypeDecl.Name"/> is the raw Swift leaf name, which is wrong as a C#
    /// type reference for a NESTED parent in two independent ways. First, the nested-type
    /// rename pre-pass (<see cref="NameProvider.PrecomputeNestedTypeRenames"/>) renames a
    /// nested type that collides with a sibling member of its enclosing type — Swift
    /// <c>Player.Queue</c> is declared as C# <c>Player.QueueInfo</c> when <c>Player</c> also
    /// exposes a <c>Queue</c> property — so the raw leaf names a type that does not exist, or
    /// worse, an unrelated type of the same name that happens to be visible in the namespace.
    /// Second, even without a rename, the bare leaf is resolved by C# name lookup from inside
    /// the nested type's own body, where an INHERITED member of the same name (a base class's
    /// nested <c>Queue</c>) shadows it: that binds silently to the wrong type rather than
    /// failing to compile, and the constructed value is then typed as the base. Re-resolving
    /// through the type record's <see cref="CSharpTypeName.FullyQualifiedName"/> pins the
    /// exact declaring type in both cases.</para>
    ///
    /// <para>Flat (top-level) parents are never collision-renamed and cannot be shadowed by an
    /// inherited nested name, so they keep the bare leaf and emit byte-identical output.</para>
    /// </summary>
    internal static string ResolveParentCSharpTypeRef(
        TypeDecl parentTypeDecl,
        ITypeDatabase typeDatabase)
    {
        if (parentTypeDecl.SwiftTypeName != null &&
            parentTypeDecl.SwiftTypeName.ModuleQualifiedName.Split('.').Length > 2 &&
            typeDatabase.TryGetTypeRecord(parentTypeDecl.SwiftTypeName, out var record))
        {
            return record.CSharpTypeName.FullyQualifiedName;
        }
        return parentTypeDecl.Name;
    }

    /// <summary>
    /// Normalizes a conformer's CSharpType (sourced verbatim from specialization-hints.json)
    /// to the identifier the generator actually emits. Swift SCREAMING_CASE types like
    /// <c>SHA3_256</c> flow through <see cref="NameProvider.ToPascalCaseForTypeName"/> to
    /// become <c>Sha3256</c>; using the raw hint value as a receiver-type argument produces
    /// references to types that don't exist (CS0246 / missing receiver). Dotted names are
    /// split and only the leaf is canonicalized so namespace-qualified hints survive.
    /// </summary>
    /// <summary>
    /// Canonicalizes a conformer's C# type as stored in specialization-hints.json
    /// (or derived from a Swift ABI name) into the identifier form actually emitted
    /// by the generator. Only applies to bare SCREAMING_CASE identifiers
    /// (e.g. <c>SHA3_256</c> → <c>Sha3256</c>); anything with namespace qualification,
    /// generic args, array brackets, pointers, or other non-identifier characters
    /// passes through unchanged so <c>byte[]</c>, <c>Foundation.Data</c>,
    /// <c>CryptoKit.SymmetricKey</c>, and generic specializations like
    /// <c>Array&lt;Byte&gt;</c> are preserved verbatim.
    /// </summary>
    internal static string CanonicalizeConformerCSharpType(string csharpType)
    {
        if (string.IsNullOrEmpty(csharpType))
            return csharpType;
        if (!IsBareScreamingCaseIdentifier(csharpType))
            return csharpType;
        return NameProvider.ToPascalCaseForTypeName(csharpType);
    }

    /// <summary>
    /// Resolves the C# type-reference name for a conformer as it is actually emitted, accounting
    /// for nested-type collision renames. <see cref="ConcreteSpecializationEngine.ConcreteConformer.CSharpType"/>
    /// is captured at conformance-index time (Program.cs), which runs BEFORE the nested-type rename
    /// pre-pass (<see cref="NameProvider.PrecomputeNestedTypeRenames"/>) mutates the type record's
    /// <c>CSharpTypeName</c> for sibling-member collisions — e.g. Swift <c>Codec.Encoding</c> becomes
    /// C# <c>Codec.EncodingKind</c> when <c>Codec</c> also exposes an <c>Encoding</c> property. For a
    /// nested conformer whose type record is live, re-resolve the post-rename fully-qualified name so
    /// the emitted overload references the type by the name actually declared. Flat conformers and
    /// hint conformers (<c>byte[]</c>, <c>Foundation.Data</c>) are never collision-renamed in-module,
    /// so they keep their cached name. The result is still routed through
    /// <see cref="CanonicalizeConformerCSharpType"/> for SCREAMING_CASE normalization.
    /// </summary>
    internal static string ResolveConformerCSharpTypeRef(
        ConcreteSpecializationEngine.ConcreteConformer conformer,
        ITypeDatabase typeDatabase)
    {
        if (conformer.SwiftType != null &&
            conformer.SwiftType.ModuleQualifiedName.Split('.').Length > 2 &&
            typeDatabase.TryGetTypeRecord(conformer.SwiftType, out var record))
        {
            return CanonicalizeConformerCSharpType(record.CSharpTypeName.FullyQualifiedName);
        }
        return CanonicalizeConformerCSharpType(conformer.CSharpType);
    }

    internal static bool IsBareScreamingCaseIdentifier(string s)
    {
        if (string.IsNullOrEmpty(s))
            return false;
        if (s.IndexOf('_') < 0)
            return false;
        foreach (var ch in s)
        {
            if (!(char.IsLetterOrDigit(ch) || ch == '_'))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Emits concrete C# overloads for specializable methods on a generic parent type
    /// (e.g. <c>GenericContainer&lt;T: SearchableItem&gt;.append&lt;D: DataProtocol&gt;</c>).
    ///
    /// These can't live inside the parent's class body — the receiver must be a closed
    /// generic (e.g. <c>GenericContainer&lt;SongItem&gt;</c>) and an in-body static method
    /// can't name a closed form of its own surrounding generic type. Instead, each parent-
    /// conformer tuple produces a <c>{ParentName}{ParentConformerNames}CsmExtensions</c>
    /// static partial class that holds extension methods keyed on that closed receiver.
    ///
    /// Must be called AFTER the parent type's class body is closed so the extension class
    /// sits alongside it at the namespace level.
    /// </summary>
    public static void EmitConcreteSpecializationsForGenericParent(
        CSharpWriter csWriter,
        SwiftWriter swiftWriter,
        TypeDecl typeDecl,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext emissionContext,
        ConcreteSpecializationEngine engine,
        ILogger logger)
    {
        if (!typeDecl.IsGeneric) return;

        // Nested generic types emit their C# body inside an enclosing class. Roslyn rejects
        // nested `extension` containers (CS1109) and the extension-class-on-closed-receiver
        // pattern can't name a nested parent with its closed generic args from outside its
        // enclosing type. Punt on nested generic parents; the open-generic emission remains
        // the only surface for these methods.
        if (typeDecl.ParentDecl is TypeDecl) return;

        var specializableMethods = engine.FindSpecializableMethods(typeDecl);
        var specializableProperties = engine.FindSpecializableProperties(typeDecl);

        // Filter to specs whose parent generics resolved (ResolveParentSpecializableParams
        // returned non-null → all-or-nothing). The engine flags these with IsParentGeneric.
        var parentGenericSpecs = specializableMethods
            .Where(s => s.SpecializableParams.Any(p => p.IsParentGeneric))
            .ToList();
        // Property getters projecting a parent-generic container (e.g. `items: TypedBag<Item>`)
        // are the OTHER parent-CSM source. They never appear in typeDecl.Methods, so a type whose
        // ONLY specializable surface is such a property (MusicLibraryResponse-shaped) has zero
        // parentGenericSpecs yet still needs its extension class. Gate on methods OR properties.
        if (parentGenericSpecs.Count == 0 && specializableProperties.Count == 0) return;

        if (!WrapperValidation.IsXCFrameworkMode(typeDatabase)) return;

        var moduleName = typeDecl.SwiftTypeName.Module;
        var wrapperLibPath = typeDatabase.AsyncLibraryName ?? "libSwiftBindings";

        // All specs share the same parent-generic param shape (same typeDecl → same generic
        // parameters with the same resolved conformers). Derive the parent-generic param list
        // from whichever source is present (properties carry the identical all-parent-generic
        // list) so we enumerate tuples once.
        var parentParams = (parentGenericSpecs.Count > 0
                ? parentGenericSpecs[0].SpecializableParams.TakeWhile(p => p.IsParentGeneric)
                : specializableProperties[0].ParentParams.AsEnumerable())
            .ToList();
        if (parentParams.Count == 0) return;

        var parentTupleCount = ComputePairingCount(parentParams);
        if (parentTupleCount > MaxCsmCartesianProductSize)
        {
            logger.LogDebug(
                "CSM: Skipping {Type} generic-parent specializations — parent-conformer tuples ({Count}) exceed cap ({Cap}).",
                typeDecl.Name, parentTupleCount, MaxCsmCartesianProductSize);
            return;
        }

        foreach (var parentTuple in CartesianPairings(parentParams))
        {
            if (!ConformerPairingSatisfiesCoupling(parentTuple)) continue;

            var parentConformerNames = string.Concat(
                parentTuple.Select(p => SanitizeTypeName(p.Conformer.CSharpType)));
            var extClassName = $"{typeDecl.Name}{parentConformerNames}CsmExtensions";

            // Open the extension wrapper class before emitting overloads so the staged
            // TryEmitConcreteOverload output (public static methods + P/Invokes) lands
            // inside the class body. Empty classes are harmless if every overload is
            // filtered out, but most real groups emit at least one overload.
            csWriter.WriteLine();
            csWriter.WriteLine($"public static unsafe partial class {extClassName}");
            csWriter.WriteLine("{");
            csWriter.Indent++;

            var emittedSignatures = new CsmSignatureClaims();
            var overloadLedger = new CsmOverloadLedger();

            foreach (var spec in parentGenericSpecs)
            {
                var method = spec.Method;
                if (method.IsAccessor) continue;

                // Each closed overload is its own recovery unit, as on the non-generic-parent path above.
                var methodId = DeclIdFactory.ForMethod(method);

                // Per-method where-clause filter: some methods (notably `init()` and
                // constrained extension methods) carry stricter parent-generic constraints
                // than the parent type declares. Without skipping these for non-satisfying
                // parent tuples, the generated Swift wrapper instantiates e.g.
                // `MusicCatalogResourceRequest<Album>()` even though `Album` does not
                // conform to `MusicCatalogTopLevelResourceRequesting`. The engine records
                // rejections so the emission report explains the absence.
                if (!engine.ParentTupleSatisfiesMethodConstraints(method, typeDecl, parentTuple))
                {
                    continue;
                }

                // Async methods on generic parents are emit-eligible IFF they
                // have zero method-own generic parameters (the "parent-only" shape). The
                // dispatch lives in TryEmitParentOnlyAsyncOverload which writes directly
                // into the already-open *CsmExtensions partial class. Async methods that
                // also have method-own generics are not yet supported — they fall through
                // to the continue below.
                if (method.IsAsync)
                {
                    var asyncMethodParams = spec.SpecializableParams
                        .Where(p => !p.IsParentGeneric)
                        .ToList();
                    if (asyncMethodParams.Count == 0)
                    {
                        EmitSpecializationOwned(csWriter, swiftWriter, method, methodId, parentTuple, specId =>
                            TryEmitParentOnlyAsyncOverload(
                                csWriter, swiftWriter, method, typeDecl, parentTuple,
                                moduleName, wrapperLibPath, typeDatabase, emissionContext,
                                emittedSignatures, logger, surfaceOwner: specId, extensionClassName: extClassName,
                                engine: engine));
                    }
                    // Async with method-own generics still rejects — not yet supported.
                    continue;
                }
                // Throwing constructors are admitted here on the same footing as non-throwing
                // ones — see the top-level CSM path: `throws`/`IsConstructor` are orthogonal and
                // the shared ConstructorAdmissibility preflight gates the genuinely unsafe inits.

                var methodParams = spec.SpecializableParams
                    .Where(p => !p.IsParentGeneric)
                    .ToList();

                if (methodParams.Count == 0)
                {
                    // No method-generic params: emit one overload per parent tuple.
                    EmitSpecializationOwned(csWriter, swiftWriter, method, methodId, parentTuple, specId =>
                    {
                        // A specialization that emits records the recovery of this declaration's skip row.
                        TryEmitConcreteOverload(
                            csWriter, swiftWriter, method, typeDecl, parentTuple,
                            moduleName, wrapperLibPath, typeDatabase, emissionContext,
                            emittedSignatures, overloadLedger, logger, isExtension: true, surfaceOwner: specId, extensionClassName: extClassName);
                    });
                    continue;
                }

                var methodPairingCount = ComputePairingCount(methodParams);
                if (methodPairingCount > MaxCsmCartesianProductSize)
                {
                    logger.LogDebug(
                        "CSM: Skipping {Method} generic-parent — method-conformer tuples ({Count}) exceed cap ({Cap}).",
                        method.Name, methodPairingCount, MaxCsmCartesianProductSize);
                    continue;
                }

                foreach (var methodPairing in CartesianPairings(methodParams))
                {
                    var fullPairing = new (ConcreteSpecializationEngine.SpecializableParam, ConcreteSpecializationEngine.ConcreteConformer)[parentTuple.Length + methodPairing.Length];
                    Array.Copy(parentTuple, 0, fullPairing, 0, parentTuple.Length);
                    Array.Copy(methodPairing, 0, fullPairing, parentTuple.Length, methodPairing.Length);

                    if (!ConformerPairingSatisfiesCoupling(fullPairing))
                    {
                        logger.LogDebug(
                            "CSM: Skipping {Method} generic-parent pairing — cross-param coupling not satisfied.",
                            method.Name);
                        continue;
                    }

                    EmitSpecializationOwned(csWriter, swiftWriter, method, methodId, fullPairing, specId =>
                    {
                        // A specialization that emits records the recovery of this declaration's skip row.
                        TryEmitConcreteOverload(
                            csWriter, swiftWriter, method, typeDecl, fullPairing,
                            moduleName, wrapperLibPath, typeDatabase, emissionContext,
                            emittedSignatures, overloadLedger, logger, isExtension: true, surfaceOwner: specId, extensionClassName: extClassName);
                    });
                }
            }

            // Property getters projecting a parent-generic container: emit one closed extension
            // getter per parent tuple (e.g. `LibraryResponse<Album>.Items() -> TypedBag<Album>`).
            // specProp.Getter is a synthesized MethodDecl re-keyed onto the property's Swift name
            // with IsExtensionPropertyGetter set, so the shared TryEmitConcreteOverload path
            // renders the closed C# getter plus a `__self.name` (no-parens) Swift wrapper. The
            // emittedSignatures set is shared with the method loop above, so a property `Items()`
            // cannot silently collide with a method of the same projected name.
            foreach (var specProp in specializableProperties)
            {
                if (!engine.ParentTupleSatisfiesMethodConstraints(specProp.Getter, typeDecl, parentTuple))
                    continue;

                // Each closed getter is its own recovery unit under the property's identity, so one
                // closed receiver's failing getter leaves the property's other closed getters standing.
                var emitted = false;
                EmitSpecializationOwned(csWriter, swiftWriter, specProp.Property, DeclIdFactory.ForProperty(specProp.Property),
                    parentTuple, specId =>
                        emitted = TryEmitConcreteOverload(
                            csWriter, swiftWriter, specProp.Getter, typeDecl, parentTuple,
                            moduleName, wrapperLibPath, typeDatabase, emissionContext,
                            emittedSignatures, overloadLedger, logger, isExtension: true,
                            surfaceOwner: specId, extensionClassName: extClassName));

                // Emission fact: this closed getter recovers the open-generic property that
                // PropertyHandler skipped (AnyTypeFallback) on the shell. Annotate the skip row so the
                // report stops calling a recovered surface unreachable — only when the projection
                // actually emitted, keyed on the ORIGINAL property decl so the containing-type + name
                // matches the recorded skip.
                if (emitted)
                {
                    ReportCollector.RecordMemberRecovered(
                        specProp.Property,
                        $"{SpellClosedReceiver(typeDecl, parentTuple)}.{specProp.Property.Name}");
                }
            }

            overloadLedger.EmitDeferredOverloads();

            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();
        }
    }

    /// <summary>
    /// Records an emitted specialization in the API manifest, against the wrapper entry point
    /// <paramref name="entrySymbol"/> it calls, and in the module's Swift declaration record: keyed by
    /// the C# member it declares (its owner, the generic type's extension class
    /// <paramref name="extensionClassName"/> or the Swift parent's C# type, its name and its parameter
    /// types as declared), and described as the generic Swift declaration it specializes and the
    /// conformers it specializes it for. A sibling Swift overload that a newer SDK specializes to the
    /// same C# signature then reads as another declaration, which the package merge refuses; a
    /// specialization a newer generator stops declaring is a removed member the manifest gate sees.
    /// </summary>
    internal static void RecordSpecialization(
        ModuleEmissionContext emissionContext,
        MethodDecl method,
        TypeDecl parentTypeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] pairing,
        string? extensionClassName,
        string methodName,
        IEnumerable<string> declaredParameterTypes,
        string entrySymbol,
        ITypeDatabase typeDatabase)
    {
        var parameters = $"({string.Join(",", declaredParameterTypes)})";
        var key = extensionClassName is null
            ? ModuleEmissionContext.BuildApiManifestKey(parentTypeDecl, methodName, parameters, typeDatabase)
            : $"{extensionClassName}.{methodName}{parameters}";
        // A closed property getter is emitted through a synthetic getter method named after the
        // property (ConcreteSpecializationEngine.BuildSyntheticPropertyGetter); it stands for the property.
        BaseDecl declaration = method.IsExtensionPropertyGetter
            && parentTypeDecl.Properties.FirstOrDefault(p => p.Name == method.Name && !p.IsStatic) is { } property ? property : method;
        emissionContext.RecordApiManifestEntry(key, entrySymbol);
        emissionContext.RecordEmittedSpecialization(method, methodName);
        emissionContext.RecordSwiftDeclaration(key, declaration, typeDatabase,
            string.Join(", ", pairing.Select(p => p.Conformer.SwiftQualifiedName)),
            SwiftDeclarationMapEmitter.ConcreteSpecialization);
    }

    /// <summary>The type of a C# parameter declaration (<c>T name</c>, <c>T name = default</c>).</summary>
    internal static string DeclaredParameterType(string declaration)
    {
        var assignment = declaration.IndexOf(" = ", StringComparison.Ordinal);
        var declared = assignment >= 0 ? declaration[..assignment] : declaration;
        return declared[..declared.TrimEnd().LastIndexOf(' ')];
    }

    /// <summary>
    /// Spells the closed receiver a consumer names for this parent pairing, e.g.
    /// <c>LibraryResponse&lt;Album&gt;</c>. Only the parent's conformers appear: method-own generics are
    /// arguments at the call, not part of the receiver.
    /// </summary>
    private static string SpellClosedReceiver(
        TypeDecl typeDecl,
        (ConcreteSpecializationEngine.SpecializableParam Param, ConcreteSpecializationEngine.ConcreteConformer Conformer)[] parentTuple)
        => $"{typeDecl.Name}<{string.Join(", ", parentTuple.Select(p => p.Conformer.CSharpType))}>";
}
