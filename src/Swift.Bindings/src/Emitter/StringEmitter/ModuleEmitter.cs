// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CodeDom.Compiler;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Swift.Runtime;

namespace BindingsGeneration
{
    /// <summary>
    /// Represents an string-based C# emitter.
    /// </summary>
    public partial class StringEmitter : IEmitter
    {
        // Private properties
        private readonly string _outputDirectory;
        private readonly ITypeDatabase _typeDatabase;
        private readonly ILogger _logger;
        private readonly Conductor _conductor;
        private readonly NamespacePatternResolver _namespacePatternResolver;
        private readonly string? _bridgeHintsPath;
        private readonly string? _asyncPatternManifestPath;
        private readonly Dictionary<string, List<string>>? _markerProtocolConformances;

        /// <summary>
        /// Initializes a new instance of the <see cref="StringEmitter"/> class.
        /// </summary>
        public StringEmitter(
            string outputDirectory,
            ITypeDatabase typeDatabase,
            ILoggerFactory loggerFactory,
            NamespacePatternResolver? namespacePatternResolver = null,
            string? bridgeHintsPath = null,
            Dictionary<string, List<string>>? markerProtocolConformances = null,
            string? asyncPatternManifestPath = null)
        {
            _outputDirectory = outputDirectory;
            _typeDatabase = typeDatabase;
            _logger = loggerFactory.CreateLogger<StringEmitter>();
            _namespacePatternResolver = namespacePatternResolver ?? new NamespacePatternResolver();
            _conductor = new Conductor(loggerFactory, _namespacePatternResolver);
            _bridgeHintsPath = bridgeHintsPath;
            _asyncPatternManifestPath = asyncPatternManifestPath;
            _markerProtocolConformances = markerProtocolConformances;
        }

        /// <summary>
        /// Emits a C# module based on the module declaration.
        /// </summary>
        /// <param name="moduleDecl">The module declaration.</param>
        /// <param name="emissionContext">Per-module emission context.</param>
        public void EmitModule(ModuleDecl moduleDecl, ModuleEmissionContext? emissionContext = null)
        {
            emissionContext ??= ModuleEmissionContext.CreateImplicitFallback();
            emissionContext.BeginFragmentRender();

            // The Swift-side facts of every declared symbol, from the parsed model. Built before
            // any member is emitted so an emitter can ask for the facts of what it binds; building
            // them reads the model and the type database and changes neither.
            emissionContext.SwiftCallFacts = SwiftCallFactsTable.Build(moduleDecl, _typeDatabase);

            if (_conductor.TryGetModuleHandler(moduleDecl, out var moduleHandler))
            {
                var csStringWriter = new StringWriter();
                CSharpWriter csWriter = new(csStringWriter);
                var swiftStringWriter = new StringWriter();
                SwiftWriter swiftWriter = new(swiftStringWriter);
                var @namespace = _namespacePatternResolver.ResolveNamespace(moduleDecl.Name);

                IReadOnlyList<TypeDecl> collectedViews;
                {
                    var env = moduleHandler.Marshal(moduleDecl, _typeDatabase);
                    // Pre-pass: apply CSharpTypeName renames for nested type collisions BEFORE
                    // any emission. This ensures all type references (including protocol interfaces
                    // that may be emitted before their parent types) use the correct renamed names.
                    NameProvider.PrecomputeNestedTypeRenames(moduleDecl, _typeDatabase);
                    // Pre-pass: resolve case-only collisions — a type whose emitted leaf matches a
                    // sibling namespace facade's only by case, and sibling properties whose Swift
                    // names differ only by case and so collapse onto one C# identifier. Runs after
                    // the nested-type renames above so it compares final type leaves.
                    CaseOnlyCollisionPass.Precompute(moduleDecl, _typeDatabase);
                    // Pre-pass: register silent tombstones (types emitted with opaqueEmittable == 0
                    // && opaqueSkipped > 0) BEFORE any method wrappers so SB0002 diagnostics fire on
                    // call sites regardless of declaration order. See SilentTombstoneRegistrar.
                    SilentTombstoneRegistrar.Precompute(moduleDecl, _typeDatabase, emissionContext);
                    // Pre-pass: populate the per-protocol "actually-emitted interface property names"
                    // cache for every protocol in the module BEFORE any interface body is emitted.
                    // Downstream consumers (proxy explicit-impl forwarders, BFS shadow detection,
                    // covariant-return forwarders) read this set to compute method projection keys
                    // with the same collision context the interface itself used. Lazy population
                    // during emission was order-dependent; this prepass makes the cache
                    // declaration-order-independent. See InterfacePropertyNamePrecomputer.
                    InterfacePropertyNamePrecomputer.Precompute(moduleDecl, _typeDatabase, emissionContext);
                    // Pre-pass: register every concrete error-conforming type (Swift.Error /
                    // Foundation.LocalizedError) from this module on the emission context with a
                    // stable id for the plain-throws → SwiftException<TError> bridge — the
                    // in-memory registry is consumed by the wire-format extension and Swift
                    // cascade helper that follow. See ErrorEnumRegistryEmitter.
                    ErrorEnumRegistryEmitter.Precompute(moduleDecl, emissionContext);
                    var initialContext = new TypeHandlerContext(null, new(), null, MarkerProtocolConformances: _markerProtocolConformances, EmissionContext: emissionContext,
                        DeferredNamespaceScopeEmissions: new());
                    moduleHandler.Emit(csWriter, swiftWriter, env, _conductor, initialContext);
                    collectedViews = SwiftUIBridgeCollector.GetCollectedViews(emissionContext);
                }

                var preQualifyOutput = csStringWriter.ToString();

                // CX-1: When the namespace has a type with the same name (e.g., a module named "Foo"
                // has a class also named "Foo"), C# resolves Foo.OtherType as a nested type lookup on the
                // class instead of a namespace member. Fix by adding global:: qualifier. Hoisted out of
                // the write so the file-per-type split can apply the same qualification to each file.
                var collisionType = moduleDecl.Types.FirstOrDefault(t => t.Name == @namespace)
                    ?? (BaseDecl?)moduleDecl.Protocols.FirstOrDefault(p => p.Name == @namespace);
                var nestedTypeNames = new HashSet<string>();
                if (collisionType is TypeDecl td)
                {
                    // Collect nested type C# names — Namespace.NestedType refers to the collision class's
                    // nested type, not a namespace member. These must NOT get global:: qualification.
                    // Use C# names (not Swift names) because nested type renames (e.g., Connection → ConnectionKind)
                    // mean the generated code uses the renamed name.
                    foreach (var nested in td.Types)
                    {
                        var csLeafName = NameProvider.GetNaturalTypeLeafName(nested);
                        // Check TypeDatabase for rename (e.g., Connection → ConnectionKind)
                        if (_typeDatabase.TryGetTypeRecord(nested.SwiftTypeName, out var nestedRecord))
                        {
                            var csName = nestedRecord.CSharpTypeName.Name;
                            var lastDot = csName.LastIndexOf('.');
                            if (lastDot >= 0)
                                csLeafName = csName.Substring(lastDot + 1);
                        }
                        nestedTypeNames.Add(csLeafName);
                    }
                }

                // Both rewrites below are position-independent (the collision rewrite reads a local
                // lookahead only; the root qualifier judges a name by its enclosing declarations), so
                // running them per output file is equivalent to running them once on the combined
                // string and slicing. The collision rewrite is a no-op unless the module name
                // collides with a type name.
                // The journal overload records each rewrite so a file's fragment intervals — measured
                // against the pre-qualify text the splitter slices — can be carried onto the qualified
                // text that is actually written, without changing what the rewrite does.
                // Every namespace-rooted reference is then spelled from global::, because a bound
                // member named like a root (System, Swift, Foundation, the module) captures it inside
                // the type that declares it. The root set and the module's declared type names are
                // fixed once, from the whole output, so every file is judged against the same module.
                var qualifierRoots = CSharpGlobalQualifier.BuildRoots(
                    new[] { @namespace }
                        .Concat(_typeDatabase.GetDependencyModuleDecls()
                            .Select(d => _namespacePatternResolver.ResolveNamespace(d.Name)))
                        .Concat(CrossModuleBindingReferences.Current
                            .Select(m => _namespacePatternResolver.ResolveNamespace(m))));
                var declaredTypeNames = CSharpGlobalQualifier.CollectDeclaredTypeNames(preQualifyOutput);
                var typeHierarchy = CSharpGlobalQualifier.TypeHierarchy.Build(preQualifyOutput);
                string Qualify(string source, TextEditJournal? journal = null) =>
                    CSharpGlobalQualifier.Qualify(
                        source, qualifierRoots, declaredTypeNames,
                        collisionNamespace: collisionType != null ? @namespace : null,
                        nestedTypeNames, journal, typeHierarchy);

                var wholeOutput = Qualify(preQualifyOutput);

                // The per-render provenance substrate. Built here, from the boundaries recorded while
                // the buffers were written, and attached to the emission context so the next pass over
                // these files can ask which artifact produced a given position. Everything with no
                // scope open — the file header, the usings, the namespace line — belongs to the module.
                var moduleOwner = FragmentOwners.ForModule(moduleDecl);
                var fragmentSet = new ModuleFragmentSet { ModuleName = moduleDecl.Name };
                var csTiling = csWriter.Fragments
                    .BuildTiling(preQualifyOutput.Length, moduleOwner)
                    .Select(t => new FragmentAssembly.TileLeaf(t.Owner, t.Start, t.End, t.IsWholeScope, t.Depth))
                    .ToList();

                // Post-generation ABI contract validation, over the whole module. Typed
                // plan-vs-descriptor validation over the recorded AbiCallPlans is the primary oracle;
                // the text scan of the emitted C# is demoted to a completeness cross-check and a
                // defense-in-depth backstop for calls no plan yet backs. This runs before any file is
                // written so a violation leaves nothing on disk to consume: every violation means an
                // emitted member binds a native symbol in a way that compiles and then breaks when
                // called. A recoverable violation carries the owning artifact so the verify-recover
                // loop can withdraw just that member; a text-fail / typed-pass disagreement on a
                // plan-backed call throws AbiValidationInvariantException (a generator invariant
                // failure, never auto-resolved) rather than surfacing here.
                // The merged-module set is what lets Tj-XM judge a wrapper-bound dispatch thunk
                // instead of skipping it: bound to the wrapper it is legal only when that module's
                // static archive was force-loaded in, so passing the set here makes the checker the
                // independent oracle for the emitter's static-merge redirect rather than blind to it.
                var abiResult = AbiContractChecker.ValidateModule(
                    wholeOutput, emissionContext.AbiCallPlans, moduleDecl.Name, _logger,
                    _typeDatabase.AsyncLibraryName, _typeDatabase.StaticallyMergedModules);
                if (!abiResult.IsClean)
                    throw new AbiContractViolationException(moduleDecl.Name, abiResult.Attributed);

                // Every P/Invoke that calls this render's wrapper must pass each argument in the
                // register the wrapper's @_cdecl reads. The two are written by separate code, so a
                // disagreement compiles on both sides and breaks at the call; the member owning the
                // symbol is withdrawn and the module emitted again without it, before anything is
                // written. Qualification and the routing below touch neither a @_cdecl signature nor
                // a C-convention import, so the texts as they stand here are what ships.
                CdeclAbiParityCheck.WithdrawOrFail(
                    moduleDecl.Name, wholeOutput, swiftStringWriter.ToString(), emissionContext, _logger);

                // Facts coverage of every emitted Swift-convention transition, written beside the C#.
                // It reads the plans the ABI check just validated and writes only its own sidecar.
                SwiftCallFactsCoverage
                    .Compute(moduleDecl.Name, emissionContext.AbiCallPlans, emissionContext.SwiftCallFacts, _typeDatabase.AsyncLibraryName)
                    .Write(_outputDirectory, @namespace, _logger);

                // The transition ledger: every managed-to-Swift transition the module's C# contains (forward
                // Swift P/Invokes, C-convention imports naming a Swift register type, Swift-convention
                // callbacks and where their addresses are taken, calls through unmanaged[Swift] pointers),
                // read from that C#, with the facts its producer recorded or why there are none.
                var ledger = SwiftTransitionLedger
                    .Build(moduleDecl.Name, wholeOutput, emissionContext.SwiftTransitionRecords, emissionContext.SyntheticSwiftFunctionConflicts,
                        emissionContext.SyntheticSwiftFunctions, emissionContext.SwiftCallbackRecords, emissionContext.SwiftCalliRecords);

                // The bridge plans of the ledger's transitions, from their facts and the managed
                // signatures the C# declares. With swiftc evidence joined, a forward import whose plan
                // is executable is routed through its bridge: the import becomes a shim of the same
                // name calling a C-convention twin, and the bridge is emitted beside the thunks. The
                // ledger and the plans describe the transitions the module declares; each bridged
                // entry also names the twin that reaches it.
                var lowering = new SwiftLayoutValueLowering(
                    new[] { moduleDecl }.Concat(_typeDatabase.GetDependencyModuleDecls().Where(d => !ReferenceEquals(d, moduleDecl) && d.Name != moduleDecl.Name)),
                    _typeDatabase);
                var planSet = SwiftCallPlanSet.Build(ledger, new SwiftCallPlanner(ledger.Types, SwiftArchitectureModel.Default(lowering)));

                // A plan that contradicts the callee's lowering (arguments or result where the callee
                // does not take them) is wrong on every engine, not only those a guard refuses: its
                // member (for a callback, the member that hands Swift the closure) is withdrawn and the
                // module emitted again without it, or the module fails. An import whose member is
                // already a throwing tombstone has no caller and stays, with the callbacks it would pass.
                SwiftPlanContradictions.WithdrawOrFail(
                    planSet, emissionContext.AbiCallPlans, emissionContext.OrphanedImports,
                    emissionContext.CallbackImports, _logger);
                if (SwiftBridgeEvidence.Current is { } judge)
                {
                    var judgement = judge(moduleDecl.Name);
                    if (judgement.Refusal is { } refusal && planSet.Count(SwiftPlanStatus.Planned) > 0)
                        _logger.LogWarning(
                            "The swiftc lowering evidence does not authorize {Module}'s bridge plans ({Basis} of {Scope}); its Swift-convention imports are emitted as declared: {Refusal}",
                            moduleDecl.Name, judgement.Basis, judgement.Scope, refusal);
                    planSet = planSet.WithEvidence(judgement);
                }
                var routing = SwiftBridgeRouting.Plan(planSet, wholeOutput, PInvokeEmitHelper.ResolveWrapperLibrary(_typeDatabase));
                foreach (var refused in routing.Routes.Where(r => !r.IsBridged))
                    _logger.LogWarning(
                        "{Code}: {Member} ({EntryPoint}) has an executable bridge plan ({Symbol}) but keeps its Swift-convention import: {Reason}",
                        SwiftBridgeRouting.RefusedCode, refused.Member, refused.EntryPoint, refused.Symbol, refused.Refusal);
                ledger.WithBridges(routing.Routes).Write(_outputDirectory, @namespace, _logger);
                var annotatedPlans = routing.Annotate(planSet);
                annotatedPlans.Write(_outputDirectory, @namespace, _logger);
                SwiftBridgeRouteRequests.Record(moduleDecl.Name, annotatedPlans);
                wholeOutput = routing.Rewrite(wholeOutput);

                // What routing leaves: every member that still reaches a direct Swift-convention
                // transition of a shape some runtimes do not execute correctly refuses on those runtimes,
                // as its first statement, before any native work. A transition the guards cannot precede
                // is a defect of the emitted C#, not something to ship.
                var guards = SwiftTransitionGuards.Plan(@namespace, [wholeOutput]);
                if (!guards.Issues.IsEmpty)
                    throw new InvalidOperationException(
                        $"{moduleDecl.Name} reaches a direct Swift-convention transition that no guard can precede: " + string.Join("; ", guards.Issues));
                wholeOutput = guards.Rewrite(wholeOutput);
                if (guards.SettledMarkers.Count > 0)
                    _logger.LogInformation(
                        "{Count} member(s) of {Module} reach Swift only through native bridges, so routing drops their SB0001 marker: {Members}",
                        guards.SettledMarkers.Count, moduleDecl.Name, string.Join(", ", guards.SettledMarkers.Select(m => m.Display).Order(StringComparer.Ordinal)));

                // The bridge rewrite and the guards run after qualification, over the same text, so a
                // file's journal is the passes composed.
                string QualifyAndBridge(string source, TextEditJournal? journal)
                {
                    if (!routing.BridgesAny && !guards.RewritesAny)
                        return Qualify(source, journal);
                    var composed = journal is null ? null : new TextEditJournal();
                    var text = Qualify(source, composed);
                    if (routing.BridgesAny)
                    {
                        var bridging = journal is null ? null : new TextEditJournal();
                        text = routing.Rewrite(text, bridging);
                        composed = Then(composed, bridging);
                    }
                    if (guards.RewritesAny)
                    {
                        var guarding = journal is null ? null : new TextEditJournal();
                        text = guards.Rewrite(text, guarding, written: true);
                        composed = Then(composed, guarding);
                    }
                    if (journal is not null)
                        TextEditJournal.Compose(composed!, new TextEditJournal(), journal);
                    return text;
                }

                static TextEditJournal? Then(TextEditJournal? first, TextEditJournal? second)
                {
                    if (first is null || second is null)
                        return null;
                    var both = new TextEditJournal();
                    TextEditJournal.Compose(first, second, both);
                    return both;
                }

                // Split the combined output into one file per top-level type (prelude keeps the
                // historical {namespace}.cs name). Byte-for-byte a repackaging of wholeOutput —
                // zero public-API change; the union of all files is exactly wholeOutput.
                WriteModuleFiles(
                    preQualifyOutput, wholeOutput, @namespace, emissionContext, QualifyAndBridge,
                    csTiling, fragmentSet);

                // Every guard planned over the whole module is in exactly one of the files just written;
                // the constants they name, and what they guard, are written beside them.
                guards.VerifyWritten();
                if (guards.Write(_outputDirectory, moduleDecl.Name, annotatedPlans, _logger) is { } masks)
                {
                    // The guard class belongs to the module, not to any member it guards: one
                    // module-root fragment, interstitial since it renders no artifact of its own.
                    var fragment = new OutputFragment
                    {
                        Owner = moduleOwner, Plane = OutputPlane.CSharp, Text = masks, IsWholeScope = false, Depth = 0,
                    };
                    fragmentSet.Add(SwiftTransitionGuards.MasksFileName(@namespace), masks, [new FragmentInterval(fragment, 0, masks.Length)]);
                }

                // The transition manifest: the plan and guard sidecars just written, which the binding
                // embeds so a packaged copy can be checked without this output directory. When the
                // module routes through bridges, every bridge assembly carries the manifest hash. Its
                // locator attribute is C# the binding compiles, owned by the module like the guards.
                var wrapperLibrary = PInvokeEmitHelper.ResolveWrapperLibrary(_typeDatabase);
                var manifest = SwiftTransitionManifestWriter.ComposeFromSidecars(_outputDirectory, @namespace, moduleDecl.Name, wrapperLibrary);
                SwiftTransitionManifestWriter.Write(_outputDirectory, @namespace, manifest);
                if (manifest is not null)
                {
                    var locator = File.ReadAllText(Path.Combine(_outputDirectory, SwiftTransitionManifestFormat.AttributeFileName(@namespace)));
                    var fragment = new OutputFragment
                    {
                        Owner = moduleOwner, Plane = OutputPlane.CSharp, Text = locator, IsWholeScope = false, Depth = 0,
                    };
                    fragmentSet.Add(SwiftTransitionManifestFormat.AttributeFileName(@namespace), locator, [new FragmentInterval(fragment, 0, locator.Length)]);
                }

                // The SwiftUI and theme bridges are written before the module's records, so the
                // Swift declaration record names their public members too (their sessions and static
                // accessors), and after the transition manifest, which covers the wrapper alone.
                // Theme-bridgeable types are classes with a singleton and Color or Font properties.
                var themeInfos = ThemeBridgeEmitter.DetectThemeBridgeableTypes(moduleDecl);
                var hasViews = collectedViews.Count > 0;
                var hasThemes = themeInfos.Count > 0;

                // Always clean up stale auto-generated bridge files before writing fresh ones.
                // This prevents duplicate emission on rerun and ensures idempotency.
                if (hasViews || hasThemes)
                {
                    SwiftUIBridgeEmitter.CleanupAutoGeneratedBridgeFiles(_outputDirectory, @namespace, _logger);
                }

                if (hasViews)
                {
                    SwiftUIBridgeEmitter.EmitBridgeFiles(
                        _outputDirectory, @namespace, moduleDecl.Name, collectedViews, _logger, _typeDatabase, moduleDecl, _bridgeHintsPath, emissionContext, _asyncPatternManifestPath);
                }
                else if (!hasThemes)
                {
                    // No views and no themes — clean up any stale bridge files
                    SwiftUIBridgeEmitter.CleanupAutoGeneratedBridgeFiles(_outputDirectory, @namespace, _logger);
                }

                // Emit theme bridge (appends to view bridge files, or creates standalone files)
                if (hasThemes)
                {
                    ThemeBridgeEmitter.EmitThemeBridge(
                        _outputDirectory, @namespace, moduleDecl.Name, themeInfos,
                        viewBridgeExists: hasViews, _logger, emissionContext);
                }

                // The bridge file is written in pieces by two emitters; qualify it once, complete, the
                // same way as the module's own files.
                var bridgeCsPath = Path.Combine(_outputDirectory, $"{@namespace}.SwiftUIBridge.cs");
                if ((hasViews || hasThemes) && File.Exists(bridgeCsPath))
                {
                    var bridgeCs = File.ReadAllText(bridgeCsPath);
                    var bridgeDeclared = new HashSet<string>(declaredTypeNames, StringComparer.Ordinal);
                    bridgeDeclared.UnionWith(CSharpGlobalQualifier.CollectDeclaredTypeNames(bridgeCs));
                    File.WriteAllText(bridgeCsPath, CSharpGlobalQualifier.Qualify(
                        bridgeCs, qualifierRoots, bridgeDeclared, collisionNamespace: null,
                        collisionNestedTypeNames: null, journal: null,
                        CSharpGlobalQualifier.TypeHierarchy.Build(preQualifyOutput, bridgeCs)));
                }

                // Emit the API manifest ({namespace}.api-manifest.json) alongside the .cs.
                // It records every emitted public member's post-collision C# signature → native
                // entry symbol so the ratchet gate can detect a same-signature symbol retarget.
                // Written even when empty: surface accounting reads an empty manifest as proof that
                // the module owed no rows.
                ApiManifestEmitter.Emit(moduleDecl.Name, @namespace, emissionContext, _outputDirectory, _logger);

                // The Swift declaration each of those members and their types stands for, which the
                // package merge compares across a package's copies ({namespace}.swift-declarations.json).
                SwiftDeclarationMapEmitter.RecordTypes(moduleDecl, emissionContext, _typeDatabase);
                var declarationRecord = SwiftDeclarationMapEmitter.Emit(moduleDecl.Name, @namespace, emissionContext, _outputDirectory, _logger);
                var declarationWitness = declarationRecord is null ? null
                    : SwiftDeclarationRecordFormat.Witness(moduleDecl.Name, SwiftDeclarationRecordFormat.FileName(@namespace),
                        SwiftDeclarationRecordFormat.Hash(File.ReadAllBytes(declarationRecord)));

                // Emit the human-readable member table ({namespace}.api-surface.md) from the SAME
                // emitted-surface facts, so a consumer-facing README can derive its member list from
                // what the generator actually emitted instead of a hand-authored (drift-prone) list.
                // A declaration this module adds to a foreign type that faulted at ingestion went with
                // the receiver; it is listed with the module's own dropped declarations.
                ApiSurfaceDocEmitter.Emit(moduleDecl.Name, @namespace, emissionContext, _outputDirectory, _logger,
                    moduleDecl.IngestDroppedDeclarations
                        .Concat(moduleDecl.UnboundForeignReceiverMembers
                            .Where(m => m.DroppedAtIngestion is not null)
                            .Select(m => new IngestDroppedDeclaration(
                                m.ForeignTypeQualifiedName, m.Kind, m.Name, m.DroppedAtIngestion!.Value, m.Details,
                                m.Symbol, m.PrintedName)))
                        .ToList());

                // Both artifacts above describe the C# that was just written, but neither is derived
                // from it — they are accumulated at emission chokepoints, while the declaration is
                // written later by whichever emitter claims the member and may reshape its name or
                // parameter list on the way. A record with no emitted counterpart still compiles and
                // still passes every test; it only fails a consumer who calls what it promised. So the
                // agreement is checked here, against the same text WriteModuleFiles just split into
                // files, and a discrepancy fails the generator.
                ApiSurfaceReconciler.Verify(moduleDecl.Name, emissionContext, wholeOutput);

                string swiftOutputPath = Path.Combine(_outputDirectory, $"{@namespace}.Wrapper.swift");
                // Module/type-name collision rewrite (formerly Pattern 5 in SwiftWrapperPostProcessor):
                // when the module has a public type with the same name as the module, bare
                // "Module.X" references resolve to the type's nested member, not the module-level
                // X. Apply the collision-aware rewrite once at the wrapper file boundary, driven
                // by the structurally-aware ModuleEmissionContext (knows which types are nested in
                // the colliding class so e.g. LoggingLib.Level stays qualified).
                // Each simple enum crossing by case identity has its case-mapping helpers appended
                // here, once, after every site that calls them has been written (SimpleEnumCrossing).
                var preQualifySwift = SimpleEnumCrossing.AppendHelperDefinitions(swiftStringWriter.ToString());
                var swiftJournal = new TextEditJournal();
                var swiftOutput = emissionContext.QualifyForWrapperSource(preQualifySwift, swiftJournal);

                // Provenance for the wrapper as written. This is only the first of the transforms the
                // Swift plane goes through — the pre-strip and the simulator-guard pass both run later,
                // against the file on disk — so the map recorded here describes the file that was
                // written and is re-derived by whatever rewrites it next, never carried across blind.
                fragmentSet.Add(
                    $"{@namespace}.Wrapper.swift",
                    swiftOutput,
                    swiftJournal.MapIntervals(
                        FragmentAssembly.BuildIntervals(
                            preQualifySwift,
                            swiftWriter.Fragments
                                .BuildTiling(preQualifySwift.Length, moduleOwner)
                                .Select(t => new FragmentAssembly.TileLeaf(
                                    t.Owner, t.Start, t.End, t.IsWholeScope, t.Depth))
                                .ToList(),
                            new[] { new FragmentAssembly.SourceRange(0, preQualifySwift.Length) },
                            OutputPlane.Swift),
                        swiftOutput));

                // The wrapper identity: one value, fixed now, that the assembly embeds and every slice
                // of the wrapper exports, so a wrapper of another copy or build does not pass for this
                // one. Its attribute is C# the binding compiles, owned by the module like the manifest's,
                // and it names the module's Swift declaration record with its hash for the package merge.
                if (WrapperIdentityEmission.Write(_outputDirectory, @namespace, moduleDecl.Name, wrapperLibrary, swiftOutput, declarationWitness) is { } identity)
                {
                    var fragment = new OutputFragment
                    {
                        Owner = moduleOwner, Plane = OutputPlane.CSharp, Text = identity, IsWholeScope = false, Depth = 0,
                    };
                    fragmentSet.Add(SwiftWrapperIdentityFormat.AttributeFileName(@namespace), identity, [new FragmentInterval(fragment, 0, identity.Length)]);
                }
                emissionContext.PublishFragmentSet(fragmentSet);
                // Trap-anonymity lint: verify every emitted fatalError/preconditionFailure carries the
                // [SwiftBindings] breadcrumb and report the force-cast surface. Read-only.
                EmittedSwiftTrapLint.Validate(swiftOutput, $"{@namespace}.Wrapper.swift", _logger);
                using (StreamWriter outputFile = new(swiftOutputPath))
                {
                    outputFile.Write(swiftOutput);
                }

                // Write per-architecture assembly thunk files if any thunks were emitted. The
                // x86_64 set may be a strict subset of the ARM64 set (some signatures spill past
                // the SysV register files and fall back to @_cdecl wrappers on x86_64).
                WriteThunkAssemblyFile(emissionContext.HasThunkAssembly, ThunkTargetArch.Arm64,
                    emissionContext.AssemblyBuilder, moduleDecl.Name, @namespace);
                WriteThunkAssemblyFile(emissionContext.HasX64ThunkAssembly, ThunkTargetArch.X86_64,
                    emissionContext.X64AssemblyBuilder, moduleDecl.Name, @namespace);

                // The bridges the twins call, one file per architecture, compiled into the wrapper
                // with the thunks. A file from an earlier attempt that bridged more is removed.
                foreach (var architecture in SwiftBridgeRouting.Architectures)
                {
                    var bridgePath = Path.Combine(_outputDirectory, SwiftBridgeRouting.AssemblyFileName(@namespace, architecture));
                    if (routing.Assembly(architecture) is { } bridges)
                        File.WriteAllText(bridgePath, SwiftTransitionManifestWriter.WithNativeHash(bridges.Source, manifest));
                    else if (File.Exists(bridgePath))
                        File.Delete(bridgePath);
                }

                // The C# just written is generation's own: the wrapper compile's journal of the routing it
                // applied to the previous C# describes nothing here.
                var routingJournal = Path.Combine(_outputDirectory, SwiftBridgeRoutingJournal.FileName(@namespace));
                if (File.Exists(routingJournal))
                    File.Delete(routingJournal);
            }
            else
            {
                _logger.LogWarning($"No module handler found for {moduleDecl.Name}");
            }
        }

        /// <summary>
        /// Writes a per-architecture native thunk assembly file (<c>{namespace}.{arch}.s</c>) when
        /// any thunks were emitted for that architecture.
        /// </summary>
        private void WriteThunkAssemblyFile(bool hasThunks, ThunkTargetArch target,
            System.Text.StringBuilder assembly, string moduleName, string @namespace)
        {
            if (!hasThunks)
                return;

            var asmContent = new System.Text.StringBuilder();
            target.EmitFileHeader(asmContent, moduleName);
            asmContent.Append(assembly);
            asmContent.Append(target.EmitFileFooter());

            string asmOutputPath = Path.Combine(_outputDirectory, $"{@namespace}.{target.ArchTag}.s");
            using StreamWriter outputFile = new(asmOutputPath);
            outputFile.Write(asmContent.ToString());
        }

        /// <summary>
        /// Replaces bare namespace-qualified type references with global:: qualified references.
        /// Called when the module namespace collides with a type name (e.g., a module named "Foo" has class "Foo").
        /// </summary>
        /// <param name="csOutput">The generated C# source code.</param>
        /// <param name="namespace">The namespace that collides with a type name.</param>
        /// <param name="nestedTypeNames">Names of types nested within the collision class.
        /// References like Namespace.NestedType should NOT be qualified because they resolve
        /// to nested types of the class, not namespace members.</param>
        internal static string QualifyNamespaceReferences(string csOutput, string @namespace, HashSet<string> nestedTypeNames) =>
            QualifyNamespaceReferences(csOutput, @namespace, nestedTypeNames, journal: null);

        /// <summary>
        /// As <see cref="QualifyNamespaceReferences(string, string, HashSet{string})"/>, additionally
        /// recording each rewrite into <paramref name="journal"/> so offsets measured against
        /// <paramref name="csOutput"/> can be carried onto the returned text exactly.
        /// </summary>
        /// <remarks>
        /// The rewrite itself is untouched — same regex, same evaluator, same result — because the
        /// alternative (qualifying each fragment separately and concatenating) does not preserve it:
        /// the pattern's <c>(?&lt;!namespace )</c> and <c>(?&lt;!global::)</c> lookbehinds read text
        /// that a cut can move into the previous fragment, so <c>"namespace "</c> followed by
        /// <c>"Foo.Bar"</c> qualifies when split and does not when whole. Recording what the single
        /// whole-text pass did keeps the bytes fixed and makes the mapping exact.
        /// </remarks>
        internal static string QualifyNamespaceReferences(
            string csOutput, string @namespace, HashSet<string> nestedTypeNames, TextEditJournal? journal)
        {
            // Match Namespace.Identifier where Namespace is NOT preceded by global:: or another identifier char,
            // and NOT in a namespace declaration (e.g., namespace Foo.SwiftInterop).
            // This handles type references like Foo.SomeType in parameter types, return types,
            // generic arguments, typeof(), casts, etc.
            var escapedNs = Regex.Escape(@namespace);
            // The lookahead admits an underscore start as well as an uppercase one: projected
            // companion types keep a leading-underscore prefix (e.g. an ObjC-projected peer),
            // and those references need the same qualification as PascalCase ones. It stays
            // deliberately narrow — a lowercase start would also match a genuine static-member
            // access on the colliding class (Namespace.someMember), which must NOT be rewritten.
            var pattern = $@"(?<!global::)(?<!namespace )(?<![.\w]){escapedNs}\.(?=[A-Z_])";
            return Regex.Replace(csOutput, pattern, match =>
            {
                // Check if the following identifier is a nested type of the collision class.
                // If so, leave it unqualified — Foo.NestedType refers to the nested type, not a namespace member.
                // The identifier is read in place: copying the rest of the text at every match made a
                // large module's pass quadratic.
                var identStart = match.Index + match.Length;
                var identEnd = identStart;
                while (identEnd < csOutput.Length && (char.IsLetterOrDigit(csOutput[identEnd]) || csOutput[identEnd] == '_'))
                    identEnd++;
                if (identEnd > identStart)
                {
                    var nextIdent = csOutput.Substring(identStart, identEnd - identStart);
                    if (nestedTypeNames.Contains(nextIdent))
                        return match.Value; // Keep unqualified
                }
                var replacement = $"global::{@namespace}.";
                journal?.Record(match.Index, match.Length, replacement.Length);
                return replacement;
            });
        }

        /// <summary>
        /// Writes the module output as one file per top-level type. The prelude keeps the
        /// historical <c>{namespace}.cs</c> name and holds the shared header, free functions,
        /// module-level trailers, namespace close, and the <c>SwiftInterop</c> companion;
        /// each top-level type goes to <c>{namespace}.Types.{Leaf}.cs</c> with the same header
        /// and namespace-closing brace replayed around its own byte-range. The union of the
        /// distinct content across all files is exactly <paramref name="wholeOutput"/>, so the
        /// split is a pure repackaging with zero public-API change. Falls back to a single
        /// combined file when the emitter recorded no usable span data.
        /// </summary>
        private void WriteModuleFiles(
            string preQualifyOutput, string wholeOutput, string @namespace,
            ModuleEmissionContext emissionContext, Func<string, TextEditJournal?, string> qualify,
            IReadOnlyList<FragmentAssembly.TileLeaf> csTiling, ModuleFragmentSet fragmentSet)
        {
            var preludePath = Path.Combine(_outputDirectory, $"{@namespace}.cs");

            // Remove stale per-type files from a prior regen so a since-removed type does not
            // linger and get compiled by the {namespace}.Types.*.cs Compile glob.
            if (Directory.Exists(_outputDirectory))
            {
                foreach (var stale in Directory.EnumerateFiles(
                             _outputDirectory, SplitFileNaming.TypeFileGlob(@namespace)))
                {
                    File.Delete(stale);
                }
            }

            var files = ModuleFileSplitter.BuildFileSet(
                preQualifyOutput, @namespace,
                emissionContext.EmissionNamespaceBodyStart,
                emissionContext.EmissionNamespaceBodyEnd,
                emissionContext.EmissionNamespaceCloseEnd,
                emissionContext.TopLevelTypeSpans,
                qualify);

            if (files == null)
            {
                // No usable split data (e.g. a module with only free functions) — write the
                // single combined file, identical to the pre-split behavior. The whole buffer is the
                // file, so its map is the tiling carried across the one qualification pass.
                var wholeJournal = new TextEditJournal();
                var requalified = qualify(preQualifyOutput, wholeJournal);
                File.WriteAllText(preludePath, wholeOutput);
                fragmentSet.Add(
                    $"{@namespace}.cs",
                    wholeOutput,
                    string.Equals(requalified, wholeOutput, StringComparison.Ordinal)
                        ? wholeJournal.MapIntervals(
                            FragmentAssembly.BuildIntervals(
                                preQualifyOutput, csTiling,
                                new[] { new FragmentAssembly.SourceRange(0, preQualifyOutput.Length) },
                                OutputPlane.CSharp),
                            wholeOutput)
                        : null);
                return;
            }

            foreach (var file in files)
            {
                File.WriteAllText(Path.Combine(_outputDirectory, file.FileName), file.Content);

                // Provenance for exactly the bytes just written: clip the buffer's tiling to the
                // ranges this file took, then carry those positions across its own qualification pass.
                // A file whose journal is absent gets no map rather than an assumed-unshifted one.
                var preQualifyIntervals = FragmentAssembly.BuildIntervals(
                    preQualifyOutput, csTiling, file.SourceRanges, OutputPlane.CSharp);
                fragmentSet.Add(
                    file.FileName,
                    file.Content,
                    file.Journal?.MapIntervals(preQualifyIntervals, file.Content));
            }
        }
    }
}
