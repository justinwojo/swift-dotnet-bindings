// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration
{
    /// <summary>
    /// Emits typed overloads for methods whose parameter is an existential of a protocol with
    /// retroactive conformances (<c>extension Swift.Int : P {}</c>, <c>extension Foundation.NumberFormatter : P {}</c>).
    ///
    /// A conformer whose C# projection does not implement the protocol's interface (a primitive, a
    /// string, a struct or an Objective-C class of another module) cannot reach the method at all,
    /// and the only C# value that does is an implementation of the interface, which crosses as a
    /// proxy: a Swift method that inspects the dynamic type of its argument traps on it. So each
    /// conformer gets an overload taking it directly, with a Swift shim that takes the concrete value
    /// and passes it on as the existential, and the rest of the member (other parameters, return,
    /// throws) marshalled by the ordinary method pipeline. A conformer that has no such route keeps a
    /// report row naming it.
    ///
    /// Each overload is its own recovery unit (<see cref="OverloadId"/>): it owns its Swift shim,
    /// its wrapper, its P/Invoke and its C# overload, calls nothing the method itself emits, and so
    /// stands or falls on its own. A wrapper that fails to compile withdraws only that overload, with
    /// its own skip row, and a method the recovery loop withdraws keeps its overloads
    /// (<see cref="TryEmitForWithdrawnMethod"/>).
    /// </summary>
    internal static class MarkerProtocolOverloadEmitter
    {
        /// <summary>
        /// The recovery identity of the overload that binds <paramref name="methodId"/>'s marker
        /// parameter (an existential of <paramref name="markerProtocol"/>) to the conformer
        /// <paramref name="conformerSwiftType"/>: the method's identity qualified by that
        /// substitution, as a concrete specialization of a generic member is
        /// (<see cref="DeclIdFactory.ForSpecialization"/>). Stable across attempts, so a withdrawal
        /// recorded on one attempt finds the same overload on the retry.
        /// </summary>
        internal static DeclId OverloadId(DeclId methodId, string markerProtocol, string conformerSwiftType)
            => DeclIdFactory.ForSpecialization(methodId, $"{markerProtocol}={conformerSwiftType}");

        /// <summary>
        /// Replays the overloads of <paramref name="source"/>, a method the recovery loop withdrew.
        /// The overloads call their own wrappers, not the method's, so a withdrawal that removes the
        /// method's surface leaves them sound; each one is still checked against its own denial.
        /// Only a settled recovery withdrawal qualifies (<see cref="NativeDefaultOverloadRecovery.IsRecoveryWithdrawal"/>):
        /// a method the emitter threw on is not re-entered.
        /// </summary>
        internal static void TryEmitForWithdrawnMethod(
            MethodDecl source,
            CSharpWriter csWriter,
            SwiftWriter swiftWriter,
            ITypeDatabase typeDatabase,
            TypeHandlerContext context,
            IReadOnlySet<string>? siblingPropertyNames,
            HashSet<string>? emittedProjectedSignatures,
            Dictionary<string, int>? reservedOverloadShapes)
        {
            if (context.MarkerProtocolConformances is not { Count: > 0 } markerProtocolConformances)
                return;
            var sourceId = DeclIdFactory.ForMethod(source);
            if (!NativeDefaultOverloadRecovery.IsRecoveryWithdrawal(sourceId))
                return;
            // The overloads replay under the names and signature the method's own emission gave
            // them, captured when an earlier attempt emitted them: a fresh environment would
            // recompute the bare name and lose the overload resolver's disambiguation or an adopted
            // override name. A method whose overloads never emitted has nothing to replay.
            var emissionContext = context.GetEmissionContext();
            if (!emissionContext.TryGetDefaultOverloadRecipe(RecipeId(sourceId), out var recipe))
                return;
            var current = new MethodEnvironment(source, typeDatabase, siblingPropertyNames,
                context.PInvokeHelperContext, context.CompositionCollector)
            {
                SourceDeclId = sourceId,
                EmissionContext = emissionContext,
                EmittedProjectedSignatures = emittedProjectedSignatures,
                ReservedOverloadShapes = reservedOverloadShapes,
            };
            var env = recipe.CreateEnvironment(current);
            EmitOverloads(csWriter, swiftWriter, env.MethodDecl, env, source.ParentDecl as TypeDecl, markerProtocolConformances);
        }

        /// <summary>
        /// The key under which a method's overload environment is kept for replay. It shares the
        /// convenience-overload recipe store, which the verify-recover driver carries from a
        /// completed render into the next, under an identity of the method's own.
        /// </summary>
        internal static DeclId RecipeId(DeclId methodId) =>
            DeclIdFactory.ForSpecialization(methodId, "marker-protocol-overloads");

        /// <summary>
        /// The protocol of a single-protocol existential value, in either shape the parser produces:
        /// <c>any P</c> as the ABI JSON prints it today (a nominal flagged <see cref="TypeSpec.IsAny"/>,
        /// <see cref="ExistentialHandler.IsExistentialValue"/>, never the metatype <c>any P.Type</c>) or
        /// a one-member composition. Anything else, an opaque <c>some P</c> included, is not one.
        /// </summary>
        private static string? SingleProtocolExistential(TypeSpec spec) => spec switch
        {
            NamedTypeSpec { GenericParameters.Count: 0, InnerType: null } named
                when ExistentialHandler.IsExistentialValue(named) => named.Name,
            ProtocolListTypeSpec { IsOpaque: false, Protocols.Count: 1 } list => list.Protocols.Keys.First().Name,
            _ => null,
        };

        /// <summary>
        /// The harvested conformers that conform to <paramref name="protocolName"/> itself. The
        /// harvest keys conformances by the protocol's last name component, so a protocol sharing
        /// its name with another (a module's own <c>Sendable</c> beside the standard library's)
        /// collects the other's conformers too. A conformer whose recorded conformances name a
        /// protocol of that name but not this one was harvested for the other and is dropped; one
        /// with no recorded conformances stays, as nothing says which protocol it was harvested for.
        /// </summary>
        internal static List<string> ConformersOf(string protocolName, List<string> harvested, ITypeDatabase db)
        {
            var dot = protocolName.LastIndexOf('.');
            if (dot < 0)
                return harvested;
            var suffix = protocolName.Substring(dot);
            var own = new List<string>(harvested.Count);
            foreach (var conformer in harvested)
            {
                if (db.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName(conformer), out var record)
                    && record.ProtocolConformances is { } conformances
                    && !conformances.Any(p => p.ModuleQualifiedName == protocolName)
                    && conformances.Any(p => p.ModuleQualifiedName.EndsWith(suffix, StringComparison.Ordinal)))
                    continue;
                own.Add(conformer);
            }
            return own;
        }

        /// <summary>
        /// Emits the typed overloads of a method whose parameter is an existential of a protocol
        /// with retroactive conformers, one per conformer, or a report row for each conformer that
        /// has no typed route.
        /// </summary>
        public static void EmitOverloads(
            CSharpWriter csWriter,
            SwiftWriter swiftWriter,
            MethodDecl methodDecl,
            MethodEnvironment env,
            TypeDecl? parentTypeDecl,
            Dictionary<string, List<string>>? markerProtocolConformances)
        {
            if (markerProtocolConformances == null || markerProtocolConformances.Count == 0)
                return;
            if (methodDecl.IsConstructor || methodDecl.IsAccessor)
                return;

            // The first parameter that is an existential of a protocol with recorded conformers.
            int markerParamIndex = -1;
            string? markerProtocolName = null;
            List<string>? conformers = null;
            for (int i = 1; i < methodDecl.CSSignature.Count; i++)
            {
                var param = methodDecl.CSSignature[i];
                if (param.IsInOut || SingleProtocolExistential(param.SwiftTypeSpec) is not { } protocolName)
                    continue;
                // A marker the compiler knows as one (`Sendable`) has no witness table: its
                // existential projects as `object`, which boxes whatever value the caller passes,
                // so every conformer already reaches Swift as itself.
                if (ExistentialHandler.IsZeroWitnessExistential(
                        new ProtocolListTypeSpec(new[] { new NamedTypeSpec(protocolName) }), env.TypeDatabase))
                    continue;
                var dotIdx = protocolName.LastIndexOf('.');
                var unqualified = dotIdx >= 0 ? protocolName.Substring(dotIdx + 1) : protocolName;
                if (markerProtocolConformances.TryGetValue(unqualified, out var list)
                    && ConformersOf(protocolName, list, env.TypeDatabase) is { Count: > 0 } own)
                {
                    markerParamIndex = i;
                    markerProtocolName = protocolName;
                    conformers = own;
                    break; // Only the first such parameter is typed.
                }
            }
            if (markerParamIndex < 0 || conformers == null || markerProtocolName == null)
                return;

            var methodId = env.SourceDeclId;
            if (DeclinedShape(methodDecl, parentTypeDecl) is { } declined)
            {
                foreach (var conformer in conformers)
                    RecordNoTypedRoute(methodId, methodDecl, markerProtocolName, conformer, declined);
                return;
            }

            var emittedAny = false;
            foreach (var conformer in conformers)
            {
                // Its own recovery unit: denied up front with its own skip row when an earlier
                // attempt withdrew it, and every artifact it writes below is attributed to it.
                var overloadId = OverloadId(methodId, markerProtocolName, conformer);
                if (EmissionSeam.TryDenySpecializationUpFront(
                        overloadId, methodDecl, $"{conformer} as {markerProtocolName}", csWriter))
                    continue;
                using var csScope = csWriter.BeginFragment(FragmentOwners.ForDeclId(overloadId));
                using var swiftScope = swiftWriter.BeginFragment(FragmentOwners.ForDeclId(overloadId, ArtifactRole.SwiftWrapper));
                if (TryEmitOverload(csWriter, swiftWriter, methodDecl, env, markerParamIndex, markerProtocolName, conformer))
                    emittedAny = true;
            }

            // Keep the environment the overloads were emitted under, so a later attempt that
            // withdraws the method replays them under the same names (TryEmitForWithdrawnMethod).
            if (emittedAny && env.EmissionContext is { } emissionContext && EmissionAttempt.Current?.Abandoned != true)
                emissionContext.RecordDefaultOverloadRecipe(RecipeId(methodId), DefaultOverloadReplayRecipe.Capture(env));
        }

        /// <summary>
        /// Why no overload of <paramref name="methodDecl"/> can be typed at all, or null when one can:
        /// the shim is a member of the parent type declared in an extension, which a generic or
        /// module-internal type cannot take, and it calls the method synchronously by name. A variadic
        /// member is called through a reference to it, which Swift does not form for a receiver it
        /// cannot partially apply.
        /// </summary>
        private static string? DeclinedShape(MethodDecl methodDecl, TypeDecl? parentTypeDecl)
        {
            if (methodDecl.IsAsync)
                return "the member is async";
            if (methodDecl.IsModuleInternal || parentTypeDecl?.IsModuleInternal == true)
                return "the member is not public";
            if (parentTypeDecl?.GenericParameters?.Count > 0)
                return "the member belongs to a generic type";
            if (methodDecl.IsGeneric)
                return "the member is generic";
            if (methodDecl.CSSignature.Skip(1).Any(a => a.IsInOut && a.SwiftTypeSpec is ClosureTypeSpec))
                return "an inout closure parameter cannot be forwarded";
            if (methodDecl.HasVariadicParameter && methodDecl.IsMutating)
                return "a mutating variadic member cannot be referenced to forward its values";
            if (methodDecl.HasVariadicParameter && methodDecl.MethodType != MethodType.Static
                && WrapperValidation.IsNonCopyableStructParent(parentTypeDecl))
                return "a variadic member of a noncopyable type cannot be referenced to forward its values";
            return null;
        }

        /// <summary>
        /// Records that callers have no typed route to <paramref name="methodDecl"/> for
        /// <paramref name="conformer"/>, under the overload's own identity so each conformer keeps
        /// its own row.
        /// </summary>
        private static void RecordNoTypedRoute(DeclId methodId, MethodDecl methodDecl, string markerProtocolName, string conformer, string why)
            => ReportCollector.RecordMemberSkipped(
                OverloadId(methodId, markerProtocolName, conformer),
                methodDecl.ParentDecl,
                SkipReason.UnsupportedExistential,
                $"No typed overload taking {conformer} as {markerProtocolName}: {why}. " +
                $"A C# implementation of the protocol's interface reaches Swift as a proxy, not as {conformer}.");

        /// <summary>
        /// Emits the overload that takes <paramref name="conformer"/> where the method takes the
        /// existential: a Swift shim declared on the parent type, an optional @_cdecl wrapper in front
        /// of it, and the C# overload and P/Invoke the ordinary method pipeline writes for the shim.
        /// Returns false when the overload is not emitted, recording a row when no route exists.
        /// </summary>
        private static bool TryEmitOverload(
            CSharpWriter csWriter,
            SwiftWriter swiftWriter,
            MethodDecl methodDecl,
            MethodEnvironment env,
            int markerParamIndex,
            string markerProtocolName,
            string conformer)
        {
            var methodId = env.SourceDeclId;

            // A conformer this binding does not declare (withdrawn, or a kind it never projects)
            // has no C# type for the overload to take.
            if (ValidationRuleSet.ClassifyUnsupportedReference(new NamedTypeSpec(conformer), env.TypeDatabase, out _)
                != ValidationRuleSet.UnsupportedReferenceKind.None)
            {
                RecordNoTypedRoute(methodId, methodDecl, markerProtocolName, conformer,
                    "the conformer has no C# projection");
                return false;
            }

            var overloadDecl = BuildOverloadDecl(methodDecl, env.EmissionSymbol, markerParamIndex, conformer);
            var overloadEnv = new MethodEnvironment(
                overloadDecl, env.TypeDatabase, env.SiblingPropertyNames, env.PInvokeHelperContext, env.CompositionCollector)
            {
                // The overloads sit beside the method under its own C# name.
                DisambiguatedNameInput = env.DisambiguatedNameInput,
                AdoptedOverrideCSharpName = env.AdoptedOverrideCSharpName,
                EmissionContext = env.EmissionContext,
            };

            // The wrapper decision is the ordinary one, made on the overload as it stands: the
            // shim takes the conformer itself, so whatever the method's other parameters and
            // return need is decided exactly as for a declared sibling taking it.
            string? cdeclSymbol = null;
            overloadDecl.UsesWrapperLibrary = false;
            bool wrapperRequired = WrapperValidation.DetermineMethodWrapperDecision(overloadEnv) == WrapperDecision.WrapperRequired;
            overloadDecl.UsesWrapperLibrary = true;
            if (wrapperRequired)
            {
                var parentType = overloadDecl.ParentDecl as TypeDecl;
                var parentModule = overloadDecl.ParentDecl as ModuleDecl;
                cdeclSymbol = MethodWrapperEmitter.GetMethodSymbolName(
                    parentType?.SwiftTypeName.Module ?? parentModule?.Name ?? "",
                    parentType?.Name ?? "Free",
                    overloadDecl.Name,
                    overloadDecl.MangledName);
                overloadDecl.UsesCdeclMethodWrapper = true;
                overloadEnv.PromoteSymbol(cdeclSymbol);
                if (overloadDecl.CSSignature.Skip(1).Any(overloadEnv.ClosureHandler.IsClosure))
                    overloadDecl.HasClosureParams = true;
            }

            var signatureHandler = new SignatureHandler(overloadEnv);
            if (signatureHandler.GetWrapperSignature().ContainsPlaceholder)
            {
                RecordNoTypedRoute(methodId, methodDecl, markerProtocolName, conformer,
                    "the conformer or another part of the signature has no C# projection");
                return false;
            }
            if (overloadDecl.CSSignature.Skip(1).Any(a => overloadEnv.BoundGenericsHandler.HasUnroutedExistentialArgument(a, out _)))
            {
                RecordNoTypedRoute(methodId, methodDecl, markerProtocolName, conformer,
                    "another parameter carries an existential no wrapper marshals");
                return false;
            }

            // The overload is the method as a sibling taking the conformer would project. A
            // sibling that declares that signature, or one a call site binds as well, keeps it
            // whatever the declaration order; otherwise the signature is claimed here, so a later
            // producer sees it taken.
            if (!TryReserveSignature(methodDecl, overloadDecl, env, out var reservedKey))
            {
                RecordNoTypedRoute(methodId, methodDecl, markerProtocolName, conformer,
                    $"another member already declares the C# signature {reservedKey}");
                return false;
            }

            // The shim is the overload's own Swift declaration under its own symbol; a @_cdecl
            // wrapper, when the decision asked for one, calls it by name.
            var shimName = ShimFunctionName(methodDecl, overloadDecl);
            var overloadId = OverloadId(methodId, markerProtocolName, conformer);
            EmitShim(swiftWriter, methodDecl, overloadDecl, overloadEnv, overloadId, markerParamIndex, markerProtocolName, shimName, env);
            if (cdeclSymbol != null)
            {
                MethodWrapperEmitter.EmitSwiftMethodWrapper(
                    swiftWriter, overloadEnv, env.EmissionContext, silgenTarget: shimName,
                    silgenHasResultBuffer: overloadEnv.BoundGenericsHandler.IsLargeOptionalReturn(overloadDecl));
            }

            // The C# overload and its P/Invoke, through the ordinary method pipeline.
            TypeDatabaseExtensions.AnyTypeFallbackInfo? fallbackInfo = null;
            foreach (var argument in overloadDecl.CSSignature)
            {
                if (UnsupportedSwiftTypeSupport.TryFindFallbackInfo(env.TypeDatabase, env.ClosureHandler, argument.SwiftTypeSpec, out var found))
                {
                    fallbackInfo = found;
                    break;
                }
            }
            var wrapperEmitter = new WrapperEmitter(overloadEnv, signatureHandler, fallbackInfo, env.EmissionContext);
            wrapperEmitter.EmitMethod(csWriter, swiftWriter);
            PInvokeEmitter.EmitPInvoke(csWriter, overloadEnv, signatureHandler);

            // The overload is public surface the method's own entry does not describe. Its C#
            // signature is one a newer SDK's Swift overload taking the conformer itself would take
            // over, so its Swift declaration is recorded as the overload it is, for the package merge
            // to compare.
            if (env.EmissionContext is { } emissionContext)
            {
                var manifestKey = ModuleEmissionContext.BuildApiManifestKey(
                    overloadDecl.ParentDecl, overloadEnv.CSharpMethodName, reservedKey, env.TypeDatabase,
                    emissionContext.GetEmittedApiShape(overloadDecl));
                emissionContext.RecordApiManifestEntry(manifestKey, overloadEnv.EmissionSymbol);
                emissionContext.RecordSwiftDeclaration(
                    manifestKey, methodDecl, env.TypeDatabase,
                    forwardsTo: conformer, forwarderKind: SwiftDeclarationMapEmitter.MarkerConformerOverload);
            }
            return true;
        }

        /// <summary>
        /// The overload's declaration: <paramref name="methodDecl"/> with the parameter at
        /// <paramref name="markerParamIndex"/> retyped to <paramref name="conformer"/>, under the
        /// symbol of its own Swift shim. Every other parameter and the return are the method's own.
        /// </summary>
        internal static MethodDecl BuildOverloadDecl(MethodDecl methodDecl, string baseSymbol, int markerParamIndex, string conformer)
        {
            var parentName = (methodDecl.ParentDecl as TypeDecl)?.Name ?? "Global";
            var shortName = conformer.Contains('.') ? conformer.Substring(conformer.LastIndexOf('.') + 1) : conformer;
            var symbol = $"MPW_{parentName}_{methodDecl.Name}_{EmitterUtility.DeterministicHash8(baseSymbol + "|" + conformer)}_{shortName}";
            var overload = new MethodDecl
            {
                Name = methodDecl.Name,
                MangledName = symbol,
                MethodType = methodDecl.MethodType,
                IsConstructor = false,
                CSSignature = new List<ArgumentDecl>(),
                GenericParameters = new List<GenericArgumentDecl>(),
                ParentDecl = methodDecl.ParentDecl,
                ModuleDecl = methodDecl.ModuleDecl,
                Throws = methodDecl.Throws,
                IsAsync = false,
                IsMutating = methodDecl.IsMutating,
                UsesWrapperLibrary = true,
                // The shim takes a widened Optional by address, as a default-argument shim does.
                CallsDefaultArgumentShim = true,
                AvailabilityAnnotations = methodDecl.AvailabilityAnnotations,
                IsSimulatorOnly = methodDecl.IsSimulatorOnly,
                Documentation = new DocComment
                {
                    Summary = $"Typed overload taking {conformer} for the protocol-typed parameter.",
                    Remarks = methodDecl.IsSimulatorOnly ? new List<string> { SimulatorOnlyMembers.Remark } : new List<string>(),
                },
                IsActorIsolated = methodDecl.IsActorIsolated,
                IsMainActorIsolated = methodDecl.IsMainActorIsolated,
                IsNonisolated = methodDecl.IsNonisolated,
            };
            for (int i = 0; i < methodDecl.CSSignature.Count; i++)
            {
                var arg = methodDecl.CSSignature[i];
                overload.CSSignature.Add(new ArgumentDecl
                {
                    SwiftTypeSpec = i == markerParamIndex ? new NamedTypeSpec(conformer) : arg.SwiftTypeSpec,
                    Name = arg.Name,
                    PrivateName = arg.PrivateName,
                    IsInOut = arg.IsInOut,
                    Ownership = i == markerParamIndex ? ParameterOwnership.Default : arg.Ownership,
                    IsGeneric = arg.IsGeneric,
                    // The overload is its own declaration: it carries no Swift defaults.
                    HasDefaultArg = false,
                    ParentDecl = overload,
                    ModuleDecl = arg.ModuleDecl,
                });
            }
            return overload;
        }

        /// <summary>The Swift name of an overload's shim, unique per overload symbol.</summary>
        private static string ShimFunctionName(MethodDecl methodDecl, MethodDecl overloadDecl)
            => $"_mp_{methodDecl.GetSwiftName()}_{EmitterUtility.DeterministicHash8(overloadDecl.MangledName)}";

        /// <summary>
        /// Claims the C# signature of <paramref name="overloadDecl"/>, or returns false when a
        /// sibling declaration owns it (the same signature, CS0111, or one a call site cannot tell
        /// apart, CS0121) or an earlier producer already claimed it.
        /// </summary>
        private static bool TryReserveSignature(MethodDecl methodDecl, MethodDecl overloadDecl, MethodEnvironment env, out string key)
        {
            key = DefaultParameterOverloadEmitter.GetProjectedOverloadKey(
                overloadDecl, env.TypeDatabase, env.SiblingPropertyNames, env.DisambiguatedNameInput);
            // An override that adopted its ancestor slot's name emits under it (CSharpMethodName), so
            // it reserves under it too.
            if (env.AdoptedOverrideCSharpName != null && key.IndexOf('(') is > 0 and var paren)
                key = env.AdoptedOverrideCSharpName + key.Substring(paren);
            var requiredCount = OverloadAmbiguityGuard.RequiredCountFor(overloadDecl, env.TypeDatabase, key);
            if (DefaultParameterOverloadEmitter.TryFindSignatureCollision(methodDecl, overloadDecl, key, requiredCount, env, out _))
                return false;
            if (env.EmittedProjectedSignatures is { } emitted)
            {
                if (OverloadAmbiguityGuard.FindAmbiguousReservation(emitted, env.ReservedOverloadShapes, key, requiredCount) != null
                    || !emitted.Add(key))
                    return false;
                OverloadAmbiguityGuard.RecordReservation(env.ReservedOverloadShapes, key, requiredCount);
            }
            return true;
        }

        /// <summary>
        /// Emits the overload's Swift shim: a member of the parent type (a top-level function for a
        /// free function) under the overload's @_silgen_name symbol, taking the conformer where the
        /// method takes the existential and every other parameter as the method declares it, and
        /// calling the method with the conformer passed on as the existential.
        /// </summary>
        private static void EmitShim(
            SwiftWriter swiftWriter,
            MethodDecl methodDecl,
            MethodDecl overloadDecl,
            MethodEnvironment overloadEnv,
            DeclId overloadId,
            int markerParamIndex,
            string markerProtocolName,
            string shimName,
            MethodEnvironment env)
        {
            var parentTypeDecl = methodDecl.ParentDecl as TypeDecl;
            var boundModuleName = methodDecl.ModuleDecl?.Name ?? "";
            var keptArgs = overloadDecl.CSSignature.Skip(1).ToList();
            var siblings = CdeclParamMapper.CollectSiblingBindingNames(keptArgs);

            var swiftParams = new List<string>();
            var derefLines = new List<string>();
            var callArgs = new List<string>();
            for (int k = 0; k < keptArgs.Count; k++)
            {
                var arg = keptArgs[k];
                var rawLabel = !string.IsNullOrEmpty(arg.PrivateName) ? arg.PrivateName : arg.Name;
                var binding = CdeclParamMapper.BuildSwiftBindingName(rawLabel, siblings);
                bool widened = OptionalPointerWrapperEmitter.ShouldWidenParam(arg, overloadEnv.BoundGenericsHandler);
                if (widened)
                {
                    swiftParams.Add($"_ {binding}: Swift.UnsafeRawPointer");
                    derefLines.Add(OptionalPointerWrapperEmitter.GetDerefCode(arg, binding, binding, env.TypeDatabase));
                }
                else
                {
                    var swiftType = ExistentialBypassEmitter.RenderSwiftTypeSpecForWrapperSignature(arg.SwiftTypeSpec, boundModuleName);
                    if (arg.SwiftTypeSpec is ClosureTypeSpec closureSpec && !swiftType.StartsWith("@escaping", StringComparison.Ordinal))
                        swiftType = closureSpec.IsAsync && !swiftType.Contains("@Sendable") ? $"@escaping @Sendable {swiftType}" : $"@escaping {swiftType}";
                    if (arg.IsInOut && !swiftType.StartsWith("inout ", StringComparison.Ordinal))
                        swiftType = $"inout {swiftType}";
                    swiftParams.Add($"_ {binding}: {swiftType}");
                }

                var valueRef = widened ? $"{binding}Val" : binding;
                var refPrefix = arg.IsInOut && !widened ? "&" : "";
                // The marker argument goes back in as the existential the method declares, so Swift
                // resolves the call to this method and not to a sibling the concrete value also fits.
                var value = k + 1 == markerParamIndex
                    ? $"{valueRef} as any {markerProtocolName}"
                    : SwiftClosureArgument.Render(refPrefix + valueRef, arg.SwiftTypeSpec);
                callArgs.Add(CdeclParamMapper.BuildSwiftCallArgLabel(methodDecl.CSSignature[k + 1]) + value);
            }

            bool hasLargeOptionalReturn = overloadEnv.BoundGenericsHandler.IsLargeOptionalReturn(overloadDecl);
            if (hasLargeOptionalReturn)
                swiftParams.Add("_ _resultBuf: Swift.UnsafeMutableRawPointer");

            var returnSpec = methodDecl.CSSignature[0].SwiftTypeSpec;
            var returnType = ExistentialBypassEmitter.RenderSwiftTypeSpecForWrapperReturnType(returnSpec, boundModuleName);
            bool isVoid = returnSpec.IsEmptyTuple;
            var returnClause = isVoid || hasLargeOptionalReturn ? "" : $" -> {returnType}";
            var throwsClause = methodDecl.Throws ? " throws" : "";
            var tryPrefix = methodDecl.Throws ? "try " : "";
            var methodName = NameProvider.ParserNameToSwift(methodDecl);
            var mergedAvailability = WrapperEmitterHelpers.MergeAvailability(methodDecl.AvailabilityAnnotations, parentTypeDecl);
            var silgen = $"@_silgen_name(\"{overloadDecl.MangledName}\")";

            string callTarget;
            string declaration;
            swiftWriter.WriteLine();
            if (parentTypeDecl == null)
            {
                var moduleName = ArraySliceNormalizationEmitter.UnescapeModuleName(boundModuleName);
                callTarget = string.IsNullOrEmpty(moduleName) ? methodName : $"{moduleName}.{methodName}";
                declaration = $"public func {shimName}({string.Join(", ", swiftParams)}){throwsClause}{returnClause} {{";
                WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, mergedAvailability);
            }
            else
            {
                bool isStatic = methodDecl.MethodType == MethodType.Static;
                var mutating = !isStatic && methodDecl.IsMutating && parentTypeDecl is not ClassDecl ? "mutating " : "";
                callTarget = $"{(isStatic ? WrapperEmitterHelpers.StaticShimReceiver(methodDecl, parentTypeDecl) : "self")}.{methodName}";
                declaration = $"public {(isStatic ? "static " : "")}{mutating}func {shimName}({string.Join(", ", swiftParams)}){throwsClause}{returnClause} {{";
                // The anchor pins the symbol-less extension to the overload that owns it; availability
                // sits on the extension, which names the type.
                OriginAnchorEmitter.Write(swiftWriter, FragmentOwners.ForDeclId(overloadId, ArtifactRole.SwiftWrapper).Artifact);
                WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, mergedAvailability);
                swiftWriter.WriteLine($"extension {parentTypeDecl.SwiftTypeName.ModuleQualifiedName} {{");
                swiftWriter.Indent++;
                if (methodDecl.IsNonisolated)
                    declaration = "nonisolated " + declaration;
            }

            WrapperEmitterHelpers.EmitMainActorIfNeeded(
                swiftWriter, methodDecl.ParentDecl, methodDecl.IsMainActorIsolated, methodDecl.IsNonisolated);
            swiftWriter.WriteLine(silgen);
            swiftWriter.WriteLine(declaration);
            // The binding reaches the shim with the Swift convention when no @_cdecl wrapper sits in
            // front of it: describe it from the declaration just written, so the binding's transition
            // carries its facts.
            env.EmissionContext?.RegisterSyntheticSwiftDeclaration(
                new[] { silgen, declaration },
                SwiftWrapperSynthesizer.MarkerProtocolOverload,
                PInvokeEmitHelper.ResolveWrapperLibrary(env.TypeDatabase),
                forwards: methodDecl.MangledName,
                declaringType: parentTypeDecl is null ? null : SyntheticSwiftDeclaringType.Of(parentTypeDecl),
                availability: SyntheticSwiftFunction.FloorsOf(mergedAvailability));
            swiftWriter.Indent++;
            foreach (var line in derefLines)
                swiftWriter.WriteLine(line);
            var callExpr = $"{tryPrefix}{callTarget}({string.Join(", ", callArgs)})";
            if (methodDecl.HasVariadicParameter)
            {
                // Swift cannot pass an array to a variadic parameter. The variadic and array forms
                // of the function share an ABI, so the shim calls the method's reference cast to its
                // array form, positionally, as the ordinary wrapper does.
                var variadicSig = MethodWrapperEmitter.BuildVariadicCastSignature(methodDecl, useArrayForm: false);
                var arraySig = MethodWrapperEmitter.BuildVariadicCastSignature(methodDecl, useArrayForm: true);
                if (methodDecl.Throws)
                {
                    variadicSig = variadicSig.Replace(") -> ", ") throws -> ");
                    arraySig = arraySig.Replace(") -> ", ") throws -> ");
                }
                var positional = string.Join(", ", callArgs.Select(MethodWrapperEmitter.StripArgLabel));
                callExpr = $"{tryPrefix}Swift.unsafeBitCast({callTarget} as {variadicSig}, to: ({arraySig}).self)({positional})";
            }
            if (hasLargeOptionalReturn)
            {
                foreach (var line in OptionalPointerWrapperEmitter.GetReturnBufferCode(callExpr, returnType))
                    swiftWriter.WriteLine(line);
            }
            else
            {
                swiftWriter.WriteLine(isVoid ? callExpr : $"return {callExpr}");
            }
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            if (parentTypeDecl != null)
            {
                swiftWriter.Indent--;
                swiftWriter.WriteLine("}");
            }
        }
    }
}
