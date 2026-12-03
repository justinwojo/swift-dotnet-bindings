// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CommandLine;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Newtonsoft.Json.Linq;
using BindingsGeneration.ObjC;

[assembly: InternalsVisibleTo("Swift.Bindings.Unit.Tests")]

namespace BindingsGeneration
{
    /// <summary>
    /// Command-line tool for generating C# bindings from Swift ABI files.
    /// Contains the entry point, public API, and utility methods used by
    /// <see cref="BindingsGeneratorCommand"/> for the CLI handler pipeline.
    /// </summary>
    public class BindingsGenerator
    {
        internal const string DefaultConfigFileName = ".swiftbindings.json";

        /// <summary>
        /// Main entry point of the bindings generator tool.
        /// </summary>
        public static int Main(string[] args)
        {
            var options = new CliOptions();
            var rootCommand = options.CreateRootCommand();
            rootCommand.SetHandler(context => BindingsGeneratorCommand.Execute(context, options));
            return rootCommand.Invoke(args);
        }

        /// <summary>
        /// Generates C# bindings from Swift ABI files.
        /// </summary>
        /// <param name="swiftAbiPath">Path to the Swift ABI file.</param>
        /// <param name="dylibPath">Path to the dynamic library (used for metadata extraction).</param>
        /// <param name="tbdPath">Path to the TBD file.</param>
        /// <param name="outputDirectory">Output directory for generated bindings.</param>
        /// <param name="runtimeLibraryName">Library name for DllImport in generated code.</param>
        /// <param name="asyncLibraryName">Library name for async wrapper functions. If null, uses module library.</param>
        /// <param name="namespacePattern">Namespace pattern for generated modules and types.</param>
        /// <param name="logger">ILogger instance.</param>
        /// <param name="loggerFactory">ILoggerFactory instance.</param>
        public static void GenerateBindings(string swiftAbiPath, string dylibPath, string tbdPath, string outputDirectory, string runtimeLibraryName, string? asyncLibraryName, string? swiftInterfacePath, string? symbolGraphPath, string? bridgeHintsPath, string namespacePattern, ILogger logger, ILoggerFactory loggerFactory)
        {
            GenerateBindings(swiftAbiPath, dylibPath, tbdPath, outputDirectory, runtimeLibraryName, asyncLibraryName, swiftInterfacePath, symbolGraphPath, bridgeHintsPath, namespacePattern, logger, loggerFactory, out _, out _, out _, out _, dependencyModuleNames: null, moduleDatabasePaths: null);
        }

        internal static bool GenerateBindings(string swiftAbiPath, string dylibPath, string tbdPath, string outputDirectory, string runtimeLibraryName, string? asyncLibraryName, string? swiftInterfacePath, string? symbolGraphPath, string? bridgeHintsPath, string namespacePattern, ILogger logger, ILoggerFactory loggerFactory, out HashSet<string>? internalTypeNames, out string? moduleNameForCollision, out HashSet<string>? nestedTypesInCollidingClass, out DepModuleCollisionDetector.SlicedCollisionResult depModuleCollisions, List<string>? dependencyModuleNames = null, string[]? moduleDatabasePaths = null, List<FrameworkDependencyInfo>? resolvedDependencies = null, ApplePlatform? platform = null, bool keepBuiltinDatabaseForTargetModule = false, Producers.InterfaceFactsAggregator? factsAggregator = null, string? descriptorAssemblyNameOverride = null, string? swiftRuntimeVersion = null, IReadOnlyList<TypeRecord>? objcBridgeRecords = null, Func<WrapperRecoveryCompileRequest, WrapperCompileDiagnostics>? compileWrapper = null, Func<IReadOnlySet<RecoveryUnitId>, CSharpVerificationResult>? verifyRecoverCsharp = null, string? staticMergedModuleName = null, string? asyncPatternManifestPath = null, Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>>? vetObjCImportedTypeNames = null, ManagedReferenceContext? managedReferences = null, OsSymbolFloorContext? osSymbolFloors = null, IReadOnlySet<string>? simulatorOnlySymbols = null)
        {
            internalTypeNames = null;
            moduleNameForCollision = null;
            nestedTypesInCollidingClass = null;
            depModuleCollisions = new DepModuleCollisionDetector.SlicedCollisionResult(
                Array.Empty<string>(), Array.Empty<string>());

            // The Apple-type surface index resolves its target platform ambiently — its call sites are
            // static with no threaded platform. The CLI records the ambient before dependency parsing
            // and ObjC-bridge ingest; record it here too so a library caller that passes a platform has
            // its ObjC-bridged references verified against that platform's reference assembly rather
            // than the unset (iOS) default. Re-recording the CLI's identical value is a no-op; a null
            // platform leaves any earlier-recorded ambient untouched.
            if (managedReferences is not null && platform is { } requestedPlatform &&
                requestedPlatform != managedReferences.Target.Platform)
                throw new ArgumentException("Managed reference context does not match the requested platform.", nameof(managedReferences));
            platform ??= managedReferences?.Target.Platform;
            using var referenceScope = managedReferences is null ? null : AppleTypeSurfaceIndex.UseReferenceContext(managedReferences);
            if (platform is { } targetPlatform)
                AppleTypeSurfaceIndex.SetAmbientPlatform(targetPlatform);

            // Best-known module name for a failure report written from the catch handlers below, updated
            // as the run learns it — peeked from the ABI JSON, then the parsed module name. The input
            // identity a failure report needs — the method's path parameters plus the target platform,
            // since the same inputs bound for two platforms are two distinct generations — is fixed for
            // the whole run, so it is captured once here.
            string? failureModuleName = null;
            var failureInputs = new BindingFailureInputPaths(
                swiftAbiPath, dylibPath, tbdPath, swiftInterfacePath, platform?.ToString());
            try
            {
            // Finding 18: start each generation run with a clean demangle rule-miss tally so the
            // SWIFTBIND058 summary below reports this run's reductions, not the process lifetime's.
            Demangling.ReductionDiagnostics.Reset();

            var typeDatabase = new TypeDatabase();
            typeDatabase.AsyncLibraryName = asyncLibraryName;
            // Gap 2, emission side. When the source framework's native is a static `ar` archive that
            // the wrapper force-loaded, the source is dropped from every consumer reference and pack
            // site — so its declared library name resolves to nothing at run time and no emitted
            // import may carry it. Recording the module here makes that linkage fact known BEFORE
            // emission bakes library names into the generated C#; the caller decides membership from
            // NativePackagingPolicy, the same predicate that drops the source from packaging.
            if (!string.IsNullOrEmpty(staticMergedModuleName) && !string.IsNullOrEmpty(asyncLibraryName))
            {
                typeDatabase.StaticallyMergedModules =
                    System.Collections.Immutable.ImmutableHashSet.Create(staticMergedModuleName!);
            }

            // Peek at current module name once. Used by Apple-framework target mode
            // (skip a colliding built-in database below) and the --module-database /
            // --framework-dependency self-reference checks further down.
            string? currentModuleName = null;
            try
            {
                currentModuleName = PeekModuleNameFromAbiJson(swiftAbiPath);
                failureModuleName = currentModuleName;
            }
            catch
            {
                // Non-fatal: self-reference checks will be skipped
            }

            // Load a built-in dependency database, unless its module name collides
            // with the input abi.json's module name (Apple-framework target mode).
            //
            // The built-in *Database.xml stubs were authored as dependency-resolution
            // helpers for downstream third-party libraries that *reference* Apple
            // framework types. When the input abi.json IS the framework (e.g.,
            // generating real bindings for StoreKit), the pre-loaded stub collides
            // with the parse-and-emit gate (`IsModuleProcessed`) and the generator
            // silently skips the input. Auto-detect that case by peeking each
            // candidate database's moduleName and skipping the matching entry. This
            // can be disabled with --keep-builtin-database for the rare case where a
            // third-party Swift module shares a name with an Apple framework AND the
            // caller wants the legacy stub behavior.
            //
            // Follow-up (out of scope for this spike): TypeDatabase.IsModuleLoaded
            // and IsModuleProcessed are aliased today. Splitting them into distinct
            // predicates ("we have a dependency stub" vs "we have generated real
            // bindings") would let us keep the stub loaded even when the input is
            // the same module — a cleaner long-term shape than skip-and-replace.
            void LoadBuiltInDatabase(string database)
            {
                var dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Swift", database);
                if (currentModuleName != null && !keepBuiltinDatabaseForTargetModule)
                {
                    var dbModuleName = PeekModuleNameFromXml(dbPath);
                    if (dbModuleName != null && dbModuleName == currentModuleName)
                    {
                        logger.LogInformation(
                            "Apple-framework target mode: skipping built-in database '{Database}' because the input abi.json targets the same module '{Module}'. Pass --keep-builtin-database to disable this auto-detection.",
                            database, currentModuleName);
                        return;
                    }
                }
                typeDatabase.LoadModuleDatabaseFromFile(dbPath, logger).Wait();
            }

            // Platform-aware database loading: skip databases for frameworks that are
            // entirely absent on the target platform. Unused entries are harmless (lookup-based),
            // but skipping them avoids spurious type resolution for unavailable frameworks.
            foreach (var database in GetBuiltInDatabases(platform))
            {
                LoadBuiltInDatabase(database);
            }

            // Load dependency module databases for cross-module type resolution. The modules loaded
            // here are remembered: a dependency that arrives as a published database AND as an
            // xcframework still needs its declarations read (see ReadPublishedDependencyDecls).
            var publishedDatabaseModules = new HashSet<string>(StringComparer.Ordinal);
            if (moduleDatabasePaths != null)
            {
                foreach (var dbPath in moduleDatabasePaths)
                {
                    var dbModuleName = PeekModuleNameFromXml(dbPath);
                    if (dbModuleName == null)
                    {
                        logger.LogError("SWIFTBIND072: Invalid module database XML: '{Path}'.", dbPath);
                        EmitFatalExitReport(
                            currentModuleName, BindingFailureOutcomeKind.DependencyInputFailure,
                            "SWIFTBIND072", RecoveryStage.Parse,
                            $"Invalid module database XML: '{dbPath}'.",
                            failureInputs, outputDirectory, logger);
                        return false;
                    }

                    if (currentModuleName != null && dbModuleName == currentModuleName)
                    {
                        logger.LogInformation("SWIFTBIND071: Skipping module database '{Path}' — it targets the current module '{Module}'.", dbPath, dbModuleName);
                        continue;
                    }

                    if (typeDatabase.IsModuleLoaded(dbModuleName))
                    {
                        logger.LogInformation("Module '{Module}' already loaded (built-in), skipping.", dbModuleName);
                        continue;
                    }

                    try
                    {
                        typeDatabase.LoadModuleDatabaseFromFile(dbPath, logger).Wait();
                    }
                    catch (Exception ex)
                    {
                        logger.LogError("SWIFTBIND072: Failed to load module database '{Path}': {Message}", dbPath, ex.InnerException?.Message ?? ex.Message);
                        EmitFatalExitReport(
                            currentModuleName, BindingFailureOutcomeKind.DependencyInputFailure,
                            "SWIFTBIND072", RecoveryStage.Parse,
                            $"Failed to load module database '{dbPath}': {ex.InnerException?.Message ?? ex.Message}",
                            failureInputs, outputDirectory, logger);
                        return false;
                    }
                    publishedDatabaseModules.Add(dbModuleName);
                    logger.LogInformation("Loaded dependency module database: {Path} (module: {Module})", dbPath, dbModuleName);
                }
            }

            // Prove the primary module's compile-import graph is closed BEFORE ABI parsing. A module
            // imported by a supplied public interface but absent from both the inputs and the SDK becomes
            // an early, structured SWIFTBIND119 obligation — naming the missing module, its importer, the
            // evidence line, and the searched roots — instead of a late, opaque SWIFTBIND111 non-convergence
            // after a wasted parse+emit. The probe adjudicates only the candidates the registry cannot vouch
            // for and fails open, so an incomplete registry can never manufacture a false early failure.
            if (currentModuleName != null && platform != null && !string.IsNullOrEmpty(swiftInterfacePath))
            {
                var inputInventory = InputInventory.FromCliInvocation(
                    primaryModuleName: currentModuleName,
                    primarySwiftInterfacePath: swiftInterfacePath,
                    primaryDylibPath: dylibPath,
                    primaryAbiJsonPath: swiftAbiPath,
                    primaryTbdPath: tbdPath,
                    primaryXcframeworkPath: null,
                    resolvedDependencies: resolvedDependencies);

                var importProbe = new SwiftFrontendImportProbe(
                    managedReferences?.Target ?? PlatformInfoFactory.Create(platform.Value), new SystemCommandRunner(), logger);

                if (!BindingInputClosurePreflight.RunOrFail(
                        inputInventory,
                        isSdkModuleResolved: m => typeDatabase.IsModuleLoaded(m) || AppleFrameworkRegistry.IsKnownModule(m),
                        probe: importProbe,
                        logger: logger))
                {
                    EmitFatalExitReport(
                        currentModuleName, BindingFailureOutcomeKind.InputClosureUnsatisfied,
                        "SWIFTBIND119", RecoveryStage.Parse,
                        "The compile-import graph could not be proven closed before parsing; "
                            + "see the SWIFTBIND119 diagnostics above for the missing module and its importer.",
                        failureInputs, outputDirectory, logger);
                    return false;
                }
            }

            // Accumulator for dependency-module ProtocolDecls. Threaded onto the bound
            // module's ModuleDecl after parse so EveryProtocol emission can flatten
            // cross-module parent witnesses into the child's vtable
            // (justinwojo/swift-dotnet-bindings#40 cross-module variant).
            var dependencyProtocols = new Dictionary<string, List<ProtocolDecl>>(StringComparer.Ordinal);

            // Module-qualified names of dependency-module types quarantined at ingestion (a malformed ABI
            // record withheld from the type database). A primary construct that inherits, conforms to, or
            // names one of these across the module boundary is as indeterminate as one reaching a
            // locally-quarantined type — it must be dragged into the ingestion-quarantine closure, not
            // emitted against the malformed dependency record by name. Collected here and fed to
            // IngestionQuarantineClosure.Compute so the closure walk withdraws the dependent primary
            // constructs and their edges (the DEGRADE plane's cross-module seed).
            var dependencyQuarantinedTypeNames = new HashSet<string>(StringComparer.Ordinal);

            // Stage-2 cross-module fact preload. Demangle every resolved dependency's TBD up front
            // and fold its metadata-accessor and conformance-descriptor symbols into one immutable,
            // graph-wide index BEFORE any parser is built. A single-module parse then recovers a
            // foreign fact regardless of which siblings were finalized before it — the source of the
            // order-dependent losses ("metadata accessor not found", "protocol conformance descriptor
            // not found") the sequential loop below cannot otherwise avoid. The demangled results are
            // cached so the loop reuses each dependency's own TBD rather than demangling it twice; the
            // loop's parse/finalize ORDER is unchanged, only the resolver each parser receives gains
            // an index-then-legacy view.
            var preloadedDependencyTbds = new Dictionary<string, Demangling.DemanglingResults>(StringComparer.Ordinal);
            var factIndexes = new List<ModuleFactIndex>();
            if (resolvedDependencies != null)
            {
                foreach (var dep in resolvedDependencies)
                {
                    if (dep.IsObjCOnly || string.IsNullOrEmpty(dep.AbiJsonPath) || string.IsNullOrEmpty(dep.TbdPath))
                        continue;
                    if (currentModuleName != null && dep.ModuleName == currentModuleName)
                        continue;
                    if (typeDatabase.IsModuleLoaded(dep.ModuleName))
                        continue;
                    if (preloadedDependencyTbds.ContainsKey(dep.ModuleName))
                        continue;
                    try
                    {
                        var depTbd = Demangling.DemanglingResults.FromTbd(dep.TbdPath, loggerFactory);
                        preloadedDependencyTbds[dep.ModuleName] = depTbd;
                        factIndexes.Add(ModuleFactIndex.FromDemangledTbd(dep.ModuleName, depTbd));
                    }
                    catch (Exception ex)
                    {
                        // A dependency whose TBD cannot be demangled contributes no index facts. The
                        // sequential loop below still attempts its own parse and applies the existing
                        // auto-detected-vs-explicit failure policy; preload is purely additive and must
                        // never change that decision, so swallow here and let the loop decide.
                        logger.LogDebug("Cross-module fact preload: skipping '{Module}' ({Message}).",
                            dep.ModuleName, ex.InnerException?.Message ?? ex.Message);
                    }
                }
            }
            var crossModuleFactIndex = new ModuleFactIndexSet(factIndexes);

            // Load dependency type databases from framework dependency ABI JSON files.
            // This enables cross-module type resolution: dependency types resolve to concrete
            // projections instead of falling back to AnyType.
            //
            // Finalize order is decoupled from the order dependencies were supplied: a module that
            // another dependency references (through a stored property, superclass, or inherited
            // protocol) is finalized BEFORE it, so the layout/hierarchy finalizer always reads an
            // already-finalized foreign record instead of a missing one. A cheap, side-effect-free
            // pre-pass parses each dependency ONLY to read the modules it references (its parse
            // output is discarded); the plan is then a STABLE topological order — for an already-
            // valid supplied order it is the identity permutation, so finalize order and generated
            // output are unchanged, and reordering happens only where the supplied order violated a
            // real reference edge (reverse CLI order, umbrella/re-export graphs) — exactly where the
            // sequential loop used to lose a cross-module layout fact.
            //
            // The skeleton index is a graph-wide, pre-layout identity plane (owner + kind, never a
            // layout verdict). It is populated as each dependency finalizes (the hook session 07's
            // quarantine activates on) and, for a genuine module cycle, seeded before any member of
            // the cycle finalizes. It is deliberately kept OUT of the type-database lookup path.
            // One interface-facts aggregator for the run, built on first use: a dependency's interface
            // supplies its declarations' availability, the bound module's every fact.
            var interfaceFactsAggregator = factsAggregator;
            Producers.InterfaceFactsAggregator GetInterfaceFactsAggregator()
                => interfaceFactsAggregator ??= Producers.InterfaceFactsAggregator.CreateDefault(logger);

            var crossModuleSkeletons = new NominalSkeletonIndex();
            if (resolvedDependencies != null && resolvedDependencies.Count > 0)
            {
                var finalizableDeps = new List<FrameworkDependencyInfo>();
                foreach (var dep in resolvedDependencies)
                {
                    // Skip ObjC-only deps (no Swift ABI), deps without ABI JSON, self-reference, and
                    // modules already loaded (built-in XML or --module-database).
                    if (dep.IsObjCOnly || string.IsNullOrEmpty(dep.AbiJsonPath) || string.IsNullOrEmpty(dep.TbdPath))
                        continue;
                    if (currentModuleName != null && dep.ModuleName == currentModuleName)
                        continue;
                    if (typeDatabase.IsModuleLoaded(dep.ModuleName))
                    {
                        logger.LogInformation("Dependency module '{Module}' already loaded, skipping ABI parse.", dep.ModuleName);
                        continue;
                    }
                    finalizableDeps.Add(dep);
                }

                // Pre-pass: read each dependency's referenced modules (edges only; output discarded).
                // ParseModule() records ABI-format info + any drop/degradation into the ambient
                // InputResolutionReport, and the REAL finalize loop below re-parses every dependency —
                // so without guarding, each dependency's decisions would be recorded twice and pollute
                // the artifact manifest. Snapshot the report before the throwaway parses and restore it
                // after, discarding everything the pre-pass added; the finalize loop then records each
                // decision exactly once. The unresolved-owner degradations below are recorded AFTER the
                // restore, so they survive.
                var reportBeforePrePass = InputResolutionReport.Snapshot();
                var referencedByDep = new Dictionary<FrameworkDependencyInfo, IReadOnlyCollection<string>>();
                var moduleNameByDep = new Dictionary<FrameworkDependencyInfo, string>();
                foreach (var dep in finalizableDeps)
                {
                    string moduleKey = dep.ModuleName;
                    IReadOnlyCollection<string> refs = Array.Empty<string>();
                    try
                    {
                        var preTbd = preloadedDependencyTbds.TryGetValue(dep.ModuleName, out var pt)
                            ? pt
                            : Demangling.DemanglingResults.FromTbd(dep.TbdPath!, loggerFactory);
                        var preParser = new SwiftABIParser(
                            dep.AbiJsonPath!, typeDatabase, preTbd,
                            Microsoft.Extensions.Logging.Abstractions.NullLogger<SwiftABIParser>.Instance,
                            SwiftInterfaceFacts.Empty,
                            new IndexBackedCrossModuleFactResolver(
                                crossModuleFactIndex,
                                new LegacyCrossModuleFactResolver(typeDatabase, preTbd)),
                            docComments: null);
                        if (!preParser.HasNoDeclChildren)
                        {
                            moduleKey = preParser.GetModuleName();
                            var preResult = preParser.ParseModule();
                            refs = DependencyReferenceScanner.ReferencedModules(preResult.ModuleDecl);
                        }
                    }
                    catch
                    {
                        // Best-effort: a dependency that cannot be pre-parsed contributes no ordering
                        // edges and keeps its xcframework module name as the plan key. The real loop
                        // below re-parses it and applies the auto-detected-vs-explicit failure policy
                        // — the decision is made once, on the finalize path.
                    }
                    moduleNameByDep[dep] = moduleKey;
                    referencedByDep[dep] = refs;
                }
                // Discard every InputResolutionReport decision the throwaway pre-pass parses recorded;
                // the finalize loop below is the single authoritative recorder per dependency.
                InputResolutionReport.Restore(reportBeforePrePass);

                var dependencyFinalizeOrder = DependencyFinalizationPlanner.Plan(
                    finalizableDeps,
                    keyOf: d => moduleNameByDep[d],
                    referencedModulesOf: d => referencedByDep[d]);

                // Structured missing-input observation: a module a dependency references that is not
                // among the supplied inputs, not already loaded, and not a recognized SDK/runtime
                // module has no canonical owner in this run. Record it as a named degradation and a
                // skeleton whose owner is unresolved, rather than leaving it to surface later as an
                // opaque caught-exception node drop. (Session 07 migrates this into the ledger.)
                var knownModuleNames = new HashSet<string>(moduleNameByDep.Values, StringComparer.Ordinal);
                var reportedUnresolvedOwners = new HashSet<string>(StringComparer.Ordinal);
                foreach (var dep in finalizableDeps)
                {
                    foreach (var referenced in referencedByDep[dep])
                    {
                        if (knownModuleNames.Contains(referenced) ||
                            typeDatabase.IsModuleLoaded(referenced) ||
                            AppleFrameworkRegistry.IsKnownModule(referenced) ||
                            (currentModuleName != null && referenced == currentModuleName))
                            continue;
                        if (!reportedUnresolvedOwners.Add(referenced))
                            continue;
                        crossModuleSkeletons.Register(new NominalSkeleton(
                            SwiftTypeName.FromModuleQualifiedName($"{referenced}.<module>"),
                            TypeRecordKind.Struct, referenced, mangledName: null,
                            isDeclaredFrozen: false, SkeletonOwnershipState.UnresolvedOwner));
                        InputResolutionReport.RecordDegradation(
                            InputResolutionCategory.Dependency,
                            $"Module '{referenced}' is referenced by dependency '{moduleNameByDep[dep]}' but its canonical owner " +
                            $"is not among the supplied inputs; types owned by it will resolve to AnyType.");
                    }
                }

                foreach (var group in dependencyFinalizeOrder)
                {
                    // A genuine module cycle has no valid sequential finalize order; seed identity
                    // skeletons for every member before finalizing any, so intra-cycle references are
                    // at least identity-known. (Swift forbids value-type storage cycles, so a real
                    // SCC is a reference-type cycle whose layout is not order-sensitive.)
                    if (group.IsCycle)
                    {
                        foreach (var dep in group.Members)
                            SeedCycleSkeletons(dep, moduleNameByDep[dep], crossModuleSkeletons,
                                preloadedDependencyTbds, crossModuleFactIndex, typeDatabase, loggerFactory);
                    }

                    foreach (var dep in group.Members)
                    {
                        try
                        {
                            var depDemangledTbd = preloadedDependencyTbds.TryGetValue(dep.ModuleName, out var preTbd)
                                ? preTbd
                                : Demangling.DemanglingResults.FromTbd(dep.TbdPath!, loggerFactory);
                            // The dependency's availability comes from its interface: without it the
                            // bound module would not know which of a dependency enum's cases the
                            // running OS may lack, and would hand such a case to Swift unrefused.
                            var depParser = new SwiftABIParser(
                                dep.AbiJsonPath!, typeDatabase, depDemangledTbd,
                                loggerFactory.CreateLogger<SwiftABIParser>(),
                                ReadDependencyAvailabilityFacts(dep, GetInterfaceFactsAggregator, logger),
                                new IndexBackedCrossModuleFactResolver(
                                    crossModuleFactIndex,
                                    new LegacyCrossModuleFactResolver(typeDatabase, depDemangledTbd)),
                                docComments: null);

                            // An empty dependency shim (zero ABI declarations — a re-export/namespace-only
                            // module) has no types to contribute and no resolvable module name; its
                            // GetModuleName() would throw on the empty child set and, for an explicit
                            // --framework-dependency, hard-fail SWIFTBIND073. Skip it with a warning
                            // instead. This is deliberately BENIGN-only: a malformed ABI that fails to
                            // deserialize still throws in the parser constructor above and is caught below
                            // as before, so fail-closed behaviour for genuinely broken input is preserved.
                            if (depParser.HasNoDeclChildren)
                            {
                                logger.LogWarning(
                                    "Dependency '{Module}' has an empty ABI (no declarations); skipping. " +
                                    "It contributes no types.",
                                    dep.ModuleName);
                                continue;
                            }

                            var depModuleName = depParser.GetModuleName();

                            // A module whose database is already present (e.g. two supplied
                            // dependencies expose the same module name) has nothing to add; the
                            // historical loop reached AddModuleDatabase's "already exists" throw here.
                            if (typeDatabase.IsModuleProcessed(depModuleName))
                                continue;

                            var depParseResult = depParser.ParseModule();

                            var depProcessor = new ModuleProcessor(
                                depModuleName, dep.DylibPath ?? dep.AbiJsonPath!, dep.DylibPath ?? dep.AbiJsonPath!,
                                depParseResult.TypeDecls, typeDatabase,
                                loggerFactory.CreateLogger<ModuleProcessor>());
                            var depModuleDb = depProcessor.FinalizeTypeProcessingAndCreateModuleDatabase().ModuleDatabase;
                            typeDatabase.AddModuleDatabase(depModuleDb);

                            // Apply nested-type rename pass to the dep module so cross-module
                            // references in the bound module's emit resolve to the renamed C# name
                            // (e.g., Parent.AlertType enum → Parent.AlertTypeKind when the parent has a
                            // colliding property). Without this, dep TypeRecords keep the raw Swift
                            // leaf name and the consumer emits `Dep.Parent.AlertType` which C#
                            // resolves to the property rather than the type — CS0426.
                            // When the dep XML is pre-loaded via --module-database, the renamed
                            // managedTypeName is already in the XML; the ABI re-parse branch is the
                            // gap (BindingTests path uses --framework-dependency without --module-database).
                            NameProvider.PrecomputeNestedTypeRenames(depParseResult.ModuleDecl, typeDatabase);
                            // Same gap for the case-only collision decisions: the dep's own
                            // published XML already carries them, but on this ABI re-parse branch
                            // the dep TypeRecords and PropertyDecls have to be re-derived or the
                            // consumer references a name the dependency never emitted.
                            CaseOnlyCollisionPass.Precompute(depParseResult.ModuleDecl, typeDatabase);

                            // Retain the dependency's parsed ModuleDecl so consumer-side emitters can
                            // walk constructor shapes the TypeRecord projection discards (e.g. the
                            // KeyPath-init factory emitter needs a dep class's `init<G: P>(KeyPath<G, V>)`).
                            typeDatabase.AddDependencyModuleDecl(depParseResult.ModuleDecl);

                            // Record every dependency type quarantined at ingestion by its module-qualified
                            // name, so the primary module's quarantine closure withdraws the primary
                            // constructs that reach it across the boundary.
                            CollectQuarantinedTypeNames(depParseResult.ModuleDecl.Types, dependencyQuarantinedTypeNames);

                            // Stash dep ProtocolDecls so the bound module's EveryProtocol emission
                            // can resolve cross-module parents to their full member list — but NEVER a
                            // quarantined protocol. Its ABI record is malformed and it was withheld from the
                            // type database; a by-name consumer (cross-module-parent vtable layout, interface
                            // impl, reverse-dispatch) that laid out slots against it would emit against the
                            // bad record and crash at runtime. The dependent primary constructs are instead
                            // withdrawn whole through the ingestion-quarantine closure above.
                            if (depParseResult.ModuleDecl.Protocols is { Count: > 0 } depProtos)
                            {
                                var healthyProtos = depProtos.Where(p => !p.IsIngestionQuarantined).ToList();
                                if (healthyProtos.Count > 0)
                                    dependencyProtocols[depModuleName] = healthyProtos;
                            }

                            // Record the finalized nominals' identity skeletons (owner + kind, no
                            // layout). Write-only: nothing reads these into generated output — they
                            // are the pre-layout identity plane session 07 activates its quarantine on.
                            RegisterResolvedSkeletons(depParseResult.ModuleDecl, depModuleName, crossModuleSkeletons);

                            logger.LogInformation("Loaded dependency types from ABI JSON: {Module}", depModuleName);
                        }
                        catch (Exception ex)
                        {
                            var depIdentity = new IngestionInputIdentity(
                                dep.ModuleName, "Module", IngestionInputIdentity.AbsentSymbol);
                            var depDetail = ex.InnerException?.Message ?? ex.Message;
                            if (dep.IsAutoDetected)
                            {
                                // Auto-detected dependencies are best-effort — warn and continue.
                                // This shrinks the API surface (dependency types resolve to AnyType,
                                // secondary gates then prune members), so record it as a degraded input
                                // that --strict-inputs can escalate to a hard failure, and as a Resolve-plane
                                // ledger entry so the loss is never silent. Escalating an unresolved required
                                // dependency to an unconditional fatal is gated on the closure verdict (which
                                // knows whether a public API actually needs this dependency); until then the
                                // degrade path is preserved so a genuinely-optional auto-detected dependency
                                // does not fail an otherwise-healthy module.
                                InputResolutionReport.RecordDegradation(
                                    InputResolutionCategory.Dependency,
                                    $"Auto-detected dependency '{dep.ModuleName}' failed to parse; its types will resolve to AnyType " +
                                    $"({depDetail}).");
                                InputResolutionReport.RecordLedgerEntry(new IngestionLedgerEntry(
                                    Input: depIdentity,
                                    Parent: null,
                                    Plane: IngestionPlane.Resolve,
                                    Cause: IngestionCause.UnresolvedRequiredDependency,
                                    Referenced: dep.ModuleName,
                                    Disposition: IngestionDisposition.ReportOnly,
                                    ClosureEvidence:
                                        $"auto-detected dependency failed to parse ({depDetail}); its types resolve to " +
                                        "AnyType and dependent members are pruned by the secondary gates",
                                    Status: IngestionStatus.Dropped));
                                logger.LogWarning(
                                    "Could not load dependency types for auto-detected module '{Module}': {Message}. " +
                                    "Dependency types will resolve to AnyType.",
                                    dep.ModuleName, depDetail);
                            }
                            else
                            {
                                // Explicit --framework-dependency — fail hard (matches existing fail-fast behavior)
                                InputResolutionReport.RecordLedgerEntry(new IngestionLedgerEntry(
                                    Input: depIdentity,
                                    Parent: null,
                                    Plane: IngestionPlane.Resolve,
                                    Cause: IngestionCause.UnresolvedRequiredDependency,
                                    Referenced: dep.ModuleName,
                                    Disposition: IngestionDisposition.ReportOnlyFatal,
                                    ClosureEvidence:
                                        $"explicit --framework-dependency failed to parse ({depDetail}); the graph " +
                                        "cannot be closed, so the module fails before emission",
                                    Status: IngestionStatus.Fatal));
                                logger.LogError(
                                    "SWIFTBIND073: Failed to parse dependency ABI for '{Module}': {Message}",
                                    dep.ModuleName, depDetail);
                                EmitFatalExitReport(
                                    currentModuleName, BindingFailureOutcomeKind.DependencyInputFailure,
                                    "SWIFTBIND073", RecoveryStage.Parse,
                                    $"Failed to parse dependency ABI for '{dep.ModuleName}': {depDetail}",
                                    failureInputs, outputDirectory, logger);
                                return false;
                            }
                        }
                    }
                }
            }

            if (resolvedDependencies != null && publishedDatabaseModules.Count > 0)
            {
                ReadPublishedDependencyDecls(
                    resolvedDependencies, publishedDatabaseModules, currentModuleName, typeDatabase,
                    crossModuleFactIndex, dependencyProtocols, dependencyQuarantinedTypeNames, crossModuleSkeletons,
                    GetInterfaceFactsAggregator, loggerFactory, logger);
            }

            logger.LogInformation("Starting bindings generation for {SwiftAbiPath}...", swiftAbiPath);
            logger.LogInformation("Runtime library name: {LibraryName}", runtimeLibraryName);

            // Parse the TBD file
            Demangling.DemanglingResults demangledTbdFile = Demangling.DemanglingResults.FromTbd(tbdPath, loggerFactory);

            // Parse swiftinterface into a single SwiftInterfaceFacts via the producer aggregator,
            // built lazily here and only when a .swiftinterface is actually present. Callers normally
            // leave factsAggregator null (the CLI handler validates --interface-facts-producer but
            // defers construction to this point) and get the default SwiftSyntax host aggregator
            // (macOS-only, hard-fails if the host binary is missing); constructing it inside this
            // try/catch keeps that hard error on the structured failure path, and skipping it on the
            // no-swiftinterface branch means an ABI/TBD-only run never requires the host. See
            // Producers/InterfaceFactsAggregator.cs for the per-fact merge rule.
            SwiftInterfaceFacts facts;
            if (!string.IsNullOrWhiteSpace(swiftInterfacePath) && File.Exists(swiftInterfacePath))
            {
                facts = GetInterfaceFactsAggregator().Aggregate(swiftInterfacePath, logger);
            }
            else
            {
                facts = SwiftInterfaceFacts.Empty;
            }

            // Parse symbol graph for doc comments (supplementary data)
            Dictionary<string, DocComment>? docComments = null;
            if (!string.IsNullOrWhiteSpace(symbolGraphPath))
            {
                if (File.Exists(symbolGraphPath) || Directory.Exists(symbolGraphPath))
                {
                    docComments = SymbolGraphDocParser.ParseSymbolGraphs(symbolGraphPath);
                    logger.LogInformation("Loaded {Count} doc comments from symbol graph", docComments.Count);
                }
                else
                {
                    logger.LogWarning("Symbol graph path not found: {Path}. Doc comments will not be generated.", symbolGraphPath);
                }
            }

            // Initialize the Swift ABI parser
            var swiftParser = new SwiftABIParser(
                swiftAbiPath, typeDatabase, demangledTbdFile,
                loggerFactory.CreateLogger<SwiftABIParser>(), facts,
                new IndexBackedCrossModuleFactResolver(
                    crossModuleFactIndex,
                    new LegacyCrossModuleFactResolver(typeDatabase, demangledTbdFile)),
                docComments);
            var moduleName = swiftParser.GetModuleName();
            failureModuleName = moduleName;
            var frameworkName = InferFrameworkName(dylibPath, moduleName);
            var namespaceResolver = new NamespacePatternResolver(namespacePattern, frameworkName);

            // Skip if the module has already been processed
            // Modules will have to be processed in topological order
            if (!typeDatabase.IsModuleProcessed(moduleName))
            {
                // Parse the Swift ABI file and generate declarations
                var (decl, moduleTypes, parseReconciliation) = swiftParser.ParseModule();
                decl.ExportedSymbols = demangledTbdFile.AllSymbols;
                if (dependencyModuleNames != null)
                    decl.DependencyModuleNames = dependencyModuleNames;
                decl.DependencyProtocols = dependencyProtocols;
                // Thread the bound module's swiftinterface path so EmitSwiftImports can
                // intersect DependencyModuleNames with the real textual imports — without
                // this, the wrapper emits an `import` of every C++-only sibling passed
                // via --framework-dependency, even when the bound source never uses them.
                if (!string.IsNullOrWhiteSpace(swiftInterfacePath) && File.Exists(swiftInterfacePath))
                    decl.SwiftInterfacePath = swiftInterfacePath;
                // The swiftinterface's conformance clauses, with their where-clauses: the only proof that
                // a generic type's conformance holds for every argument (EquatableConformanceHelper).
                if (!string.IsNullOrWhiteSpace(swiftInterfacePath) && File.Exists(swiftInterfacePath))
                    decl.ConformanceClauses = facts.ConformanceClauses;
                decl.InternalTypeNames = CollectInternalTypeNames(decl);
                internalTypeNames = decl.InternalTypeNames;

                // Detect module/type name collision: a public type whose name matches the module name.
                // When this occurs, Swift resolves bare "ModuleName" as the type, not the module,
                // causing "ModuleName.X" to fail (looks for X nested in the class, not in the module).
                var collidingType = decl.Types.FirstOrDefault(t => !t.IsModuleInternal && t.Name == moduleName);
                if (collidingType != null)
                {
                    moduleNameForCollision = moduleName;
                    logger.LogInformation("Detected module/type name collision: module '{Module}' has a public type with the same name. Will strip module prefixes in Swift wrapper.", moduleName);

                    // EC-18: Collect types nested inside the colliding class to prevent
                    // over-stripping. E.g., LoggingLib.Level should stay qualified
                    // because Level is nested in class LoggingLib, not a module-level type.
                    var nestedNames = new HashSet<string>(StringComparer.Ordinal);
                    // Keyed the way wrapper source spells the type (`class`, not the stored `_class`).
                    foreach (var innerType in collidingType.Types)
                    {
                        nestedNames.Add(SwiftDeclSpelling.SwiftSpelledName(innerType));
                    }
                    // A nested `typealias` is reached through the class exactly like a nested
                    // nominal type, but it isn't one of its Types, so it needs collecting
                    // separately or the strip drops the qualifier it depends on. The alias is not
                    // a module-level name, so the bare form it would be stripped to resolves to
                    // nothing at all ("cannot find type X in scope") — and unlike a nominal type
                    // it can't be recovered by a scoped import, which only reaches top-level
                    // declarations. Preserving the qualifier is the only way to name it.
                    foreach (var aliasName in collidingType.Typealiases.Keys)
                    {
                        nestedNames.Add(aliasName);
                    }
                    if (nestedNames.Count > 0)
                    {
                        nestedTypesInCollidingClass = nestedNames;
                        logger.LogInformation("Found {Count} nested type(s) in colliding class '{Module}': {Types}",
                            nestedNames.Count, moduleName, string.Join(", ", nestedNames));
                    }
                }
                else if (TryDetectModuleSelfAliasCollision(decl, moduleName, logger))
                {
                    // A module-level `public typealias <ModuleName> = SomeType` shadows the module
                    // name just as a nominal type does, but an alias is not a member of decl.Types
                    // — the ABI surface records it against the type it names, so the check above
                    // cannot see it. The interface text is the only place it is observable.
                    //
                    // No nested-type carve-out applies here: the carve-out exists so that
                    // `Module.Inner` reaching a type nested inside the colliding *class* keeps its
                    // prefix, and an alias has no members of its own. Every `<ModuleName>.` prefix
                    // the emitter writes is therefore a module qualifier and must be stripped.
                    moduleNameForCollision = moduleName;
                    logger.LogInformation(
                        "Detected module/type name collision: module '{Module}' declares a public typealias with the same name. Will strip module prefixes in Swift wrapper.",
                        moduleName);
                }
                else if (platform != null &&
                         ModuleNameShadowProbe.IsModuleNameShadowedBySdk(
                             moduleName, managedReferences?.Target ?? PlatformInfoFactory.Create(platform.Value), new SystemCommandRunner(), logger))
                {
                    // The shadowing type belongs to the SDK rather than the bound module, but the
                    // consequence and the escape are identical: `<ModuleName>.` resolves into that
                    // type instead of the module, so the prefix has to go. Bare names then resolve
                    // through the wrapper's own `import <ModuleName>`.
                    //
                    // Nothing is carved out. The carve-out above keeps prefixes that reach a type
                    // nested in the *bound module's* colliding class; here the shadowing type is
                    // foreign and shares nothing with the module but its spelling.
                    moduleNameForCollision = moduleName;
                    logger.LogInformation(
                        "Detected module/SDK-type name collision: module '{Module}' is shadowed by an SDK type with the same name. Will strip module prefixes in Swift wrapper.",
                        moduleName);
                }

                // Detect dep-module/type name collisions: a --framework-dependency whose
                // module name is also the name of a public type or @interface that the
                // dependency exports (e.g., SessionFetcher.xcframework's SessionFetcher
                // ObjC class collides with module SessionFetcher when AuthKit's
                // swiftinterface writes `SessionFetcher.SessionFetcherServiceProtocol`).
                // The detection result feeds SwiftWrapperCompiler.PrecompileCollidingModule
                // via the caller, which patches the bound interface to strip the
                // `<DepModule>.` qualifier and compiles a shadow binary swiftmodule.
                if (resolvedDependencies != null && resolvedDependencies.Count > 0 && platform != null)
                {
                    var detectorPlatformInfo = managedReferences?.Target ?? PlatformInfoFactory.Create(platform.Value);
                    depModuleCollisions = DepModuleCollisionDetector.DetectPerSlice(
                        resolvedDependencies, detectorPlatformInfo, logger);
                }

                // Wire publicTypeNames from swiftinterface as keep-override for underscore suppression.
                // publicTypeNames are dot-qualified (e.g., "_InternalType"); underscore suppression
                // uses module-qualified names (e.g., "Module._InternalType"). Normalize by prepending module.
                HashSet<string>? keepUnderscoreTypes = null;
                if (facts.PublicTypeNames.Count > 0)
                {
                    keepUnderscoreTypes = new HashSet<string>();
                    foreach (var name in facts.PublicTypeNames)
                    {
                        if (name.StartsWith("_") || name.Contains("._"))
                            keepUnderscoreTypes.Add($"{moduleName}.{name}");
                    }
                    if (keepUnderscoreTypes.Count == 0)
                        keepUnderscoreTypes = null;
                }
                var underscoreSuppressedNames = CollectUnderscoreSuppressedTypeNames(decl, keepUnderscoreTypes);

                // Synthesize underscored protocols that swift-api-digester drops from ABI JSON
                // (e.g. AppIntents._IntentValue). Inject into moduleTypes so ModuleProcessor
                // produces a TypeRecord with the correct ProtocolDescriptorSymbol, then fold
                // the synthesized names into underscoreSuppressedNames so member validation
                // treats them as internal — the synthesized decl has no members and must not
                // surface as a C# interface.
                var synthesizedUnderscoreNames = UnderscoreProtocolSynthesizer.Synthesize(
                    moduleName, swiftInterfacePath, decl, moduleTypes, typeDatabase, logger);
                if (synthesizedUnderscoreNames.Count > 0)
                    underscoreSuppressedNames.UnionWith(synthesizedUnderscoreNames);

                // Merge underscore-suppressed names into internalTypeNames for the Pattern-2
                // member-reach gate and persisted wrapper context, EXCLUDING synthesized
                // public-underscore protocols (e.g. AppIntents._IntentValue). See
                // UnderscoreProtocolSynthesizer.MergeSuppressedIntoInternalTypeNames for why
                // the synthesized names must not enter the internal-reach set.
                internalTypeNames = UnderscoreProtocolSynthesizer.MergeSuppressedIntoInternalTypeNames(
                    internalTypeNames, underscoreSuppressedNames, synthesizedUnderscoreNames);
                if (underscoreSuppressedNames.Count > 0)
                {
                    logger.LogInformation("Suppressing {Count} underscore-prefixed types from C# output", underscoreSuppressedNames.Count);
                }
                // Re-sync the property so emission-time gates (MemberValidationPipeline)
                // see the same final set as the wrapper post-processor — the local was
                // possibly created here when CollectInternalTypeNames returned an empty
                // set and the underscore merge had to allocate.
                decl.InternalTypeNames = internalTypeNames;
                ReportCollector.Start(decl);

                // Floor every member the generating SDK exports without a floor but the OS symbol
                // inventory's older OS does not ship (load-safety P2), before the module database bakes
                // type availability and before any emitter reads member availability.
                IReadOnlyList<InferredOsFloor>? inferredOsFloors = null;
                if (osSymbolFloors is not null)
                {
                    inferredOsFloors = OsSymbolFloorInference.Apply(decl, osSymbolFloors);
                    logger.LogInformation(
                        "Inferred {Count} {Platform} {Floor} floor(s) for declarations {OsVersion} does not ship ({Source}); {Guarded} more already floored above it",
                        inferredOsFloors.Count(f => f.Raised), osSymbolFloors.AvailabilityPlatform, osSymbolFloors.Floor,
                        osSymbolFloors.InventoryOsVersion, osSymbolFloors.Source, inferredOsFloors.Count(f => !f.Raised));
                    foreach (var f in inferredOsFloors.Where(f => f.Raised))
                        logger.LogInformation("  inferred floor {Platform} {Floor}: {Kind} {Declaration} ({Symbol})",
                            f.Platform, f.Floor, f.Kind, f.Declaration, f.Symbol);
                }

                // Mark the members the library ships only in its simulator slice, so their bodies refuse
                // the call on a device, where the wrapper cannot export them. Decided once, before
                // containment, like the inferred floors.
                IReadOnlyList<SimulatorOnlyMember>? simulatorOnlyMembers = null;
                if (simulatorOnlySymbols is { Count: > 0 })
                {
                    simulatorOnlyMembers = SimulatorOnlyMembers.Apply(decl, simulatorOnlySymbols);
                    foreach (var m in simulatorOnlyMembers)
                        logger.LogInformation("  simulator-only {Kind} {Declaration}: refused on devices", m.Kind, m.Declaration);
                }

                // Raw ObjC class names declared in this module's own bridging header — used by
                // RegisterClassType to re-anchor a locally-declared pure-ObjC superclass that the ABI
                // mis-attributes to an unrelated imported module. A class record carries the raw ObjC
                // declaration name as its ObjC runtime name when its C# name is the .NET acronym
                // spelling, and as its C# name otherwise.
                var localObjCClassNames = objcBridgeRecords == null
                    ? null
                    : objcBridgeRecords
                        .Where(r => r.Kind == TypeRecordKind.Class)
                        .Select(r => r.ObjCRuntimeName ?? r.CSharpTypeName.Name)
                        .ToHashSet(StringComparer.Ordinal);

                // dylibPath is used for metadata extraction, runtimeLibraryName is used in generated DllImport
                var moduleProcessor = new ModuleProcessor(moduleName, dylibPath, runtimeLibraryName, moduleTypes, typeDatabase, loggerFactory.CreateLogger<ModuleProcessor>(), namespaceResolver, localObjCClassNames);
                var moduleDatabase = moduleProcessor.FinalizeTypeProcessingAndCreateModuleDatabase().ModuleDatabase;

                // Mixed ObjC+Swift type-resolution bridge: register records synthesized from the ObjC
                // half of a mixed binding into this module's OWN database, before it is added to the
                // registry and frozen. A Swift member that references an ObjC-defined type resolves
                // against these instead of degrading to object/AnyType. ConflictPolicy.KeepExisting is
                // Swift-wins: the Swift parse already ran (FinalizeTypeProcessing registered its types
                // via Overwrite), so a Swift-owned type of the same name is kept and the ObjC record
                // only fills the gap Swift resolution can't. The module is not yet frozen here, so the
                // Register calls precede the SWIFTBIND045 boundary.
                //
                // The factory keys each record by the raw ObjC name, but a Swift member references the
                // type by its Swift-import name (NS_SWIFT_NAME / prefix-stripped) — a mapping Clang's
                // JSON AST doesn't expose. ObjCBridgeRecordRekeyer applies the authoritative
                // rawObjCName -> swiftImportName map the Swift ABI parse harvested, anchoring every
                // record on moduleName so it stays coherent with the database it lives in.
                //
                // Not every harvested rename survives: the companion declines one that would collide
                // with a name it already emits. Since the companion is emitted after this method
                // returns, it vets the map through this callback FIRST and the rekeyer applies only
                // the vetted subset — a record re-keyed to a rename the companion declined would point
                // Swift at a C# type the companion never declared. The callback also keeps the vetted
                // map for that later emission, so both halves of a mixed binding rename in lockstep.
                var objcImportedTypeNames = vetObjCImportedTypeNames?.Invoke(swiftParser.ObjCImportedTypeNames)
                    ?? swiftParser.ObjCImportedTypeNames;

                if (objcBridgeRecords != null)
                {
                    var rekeyed = ObjCBridgeRecordRekeyer.Rekey(objcBridgeRecords, moduleName, objcImportedTypeNames);
                    foreach (var record in rekeyed)
                        moduleDatabase.Register(record.SwiftTypeName, record, ConflictPolicy.KeepExisting);
                }

                typeDatabase.AddModuleDatabase(moduleDatabase);

                // Finding 47: freeze the registry. Every structural write (dependency loading,
                // the bound module's parse/finalize, cross-module conformance merges) is complete
                // by this point; the remaining emission passes (ProtocolExtensionEmitter,
                // DetectPhantomDefaults, ForeignTypeExtensionEmitter, EmitModule) only READ the
                // database, except for the emission-fact stamping that flows through
                // ApplyEmissionResult — the one sanctioned post-freeze mutation. After this, any
                // structural Register is a contract violation (SWIFTBIND045), turning "the
                // database's answer depends on when you ask" into a hard, observable boundary.
                typeDatabase.Freeze();

                logger.LogDebug("Parsed Swift ABI file successfully.");

                // A protocol refining a protocol of an SDK module this run never loads gets that
                // parent's requirements without a default as its own, read with their types from the
                // SDK interface, before any walk lays out its interface, vtable or conformance.
                // The module's own extensions of such a parent count as its defaults.
                var unboundParentRequirements = UnboundParentRequirements.Inject(decl, typeDatabase, logger, facts.ExtensionMemberCandidates);
                if (unboundParentRequirements.Count > 0)
                    logger.LogInformation(
                        "Added {Count} requirement(s) inherited from protocols of unbound SDK modules: {Requirements}",
                        unboundParentRequirements.Count,
                        string.Join(", ", unboundParentRequirements.Select(m => $"{m.ParentDecl?.Name}.{m.Name} (from {m.InheritedFromUnboundProtocol})")));

                // Create per-module emission context (replaces static mutable state + ResetForModule)
                var emissionContext = new ModuleEmissionContext();
                // Tie the module initializer's RuntimeContract.AssertCompatible(...) epoch to the SAME
                // resolved runtime version the bounded SwiftBindings.Runtime PackageReference targets
                // (BindingProjectEmitter resolves it identically: --swift-runtime-version, else the
                // baked default). If they diverged, a binding pinned to an older runtime would restore
                // cleanly and then hard-abort at module load against the very runtime NuGet resolved.
                emissionContext.RuntimeContractEpoch =
                    RuntimeVersionRange.Epoch(BindingProjectEmitter.ResolveSwiftRuntimeVersion(swiftRuntimeVersion));
                emissionContext.SetUnderscoreSuppressedNames(underscoreSuppressedNames);
                emissionContext.TargetCompilesUIKitBridge = platform != ApplePlatform.macOS;
                emissionContext.SetCollisionContext(moduleNameForCollision, nestedTypesInCollidingClass);
                emissionContext.SetDeclaredTypePredicate(name =>
                    SwiftTypeName.TryFromModuleQualifiedName(name, out var declared) && typeDatabase.IsTypeRegistered(declared));

                // Create concrete specialization engine and index module-local conformances
                var specializationEngine = new ConcreteSpecializationEngine(typeDatabase, moduleName);
                specializationEngine.IndexModuleConformances(decl);
                specializationEngine.EmissionContext = emissionContext;
                emissionContext.SpecializationEngine = specializationEngine;

                // Build the constructed-once-per-module marshalling context: the fully-configured
                // (engine + module name) handler instances every marshalling environment shares.
                // The composition collector is injected later, at module-emit start, via the same
                // SetCompositionCollector late-injection point the per-env path already uses.
                emissionContext.Marshaling = new MarshalingContext(decl, typeDatabase, specializationEngine);

                // Arm the shared marshalling context's suppressed-proxy oracle. The projection path
                // (MarshalingContext.NewProjectionContext) and the shared closure handler (via the
                // EmissionContext setter, which also pushes onto Closure) both read EmissionContext
                // to decide CONSUME (drop the `static __v => new {Proxy}(__v)` wrap) vs PRODUCE (throw
                // SuppressedProxyReferenceException so the member is stubbed). IEnvironment.NewProjectionContext
                // *delegates* to this shared instance whenever it is attached, so setting EmissionContext
                // only on the per-method environment is silently bypassed — the shared MarshalingContext
                // must carry the same ModuleEmissionContext the suppression gates consult at emit time.
                // This is the single arming point that lets the emitter gate every suppressed-proxy
                // reference itself (Change 8), retiring the generate-then-strip post-pass.
                emissionContext.Marshaling.EmissionContext = emissionContext;

                // Protocol names, protocol-extension methods, and foreign-type extension members
                // all come from the aggregated SwiftInterfaceFacts, extracted by the SwiftSyntax
                // host producer; downstream phases consume facts.* directly.
                var protocolNames = facts.ProtocolNames;

                // The declarations the interface makes on each foreign receiver (and each protocol's
                // extracted extension methods) are paired with the members listed there once, before
                // any pass writes their rows; each pass reads the verdict for its own declarations.
                var moduleTypeNames = new HashSet<string>(decl.Types.Select(t => t.Name));
                // The module's own Objective-C classes its Swift half extends have no Swift declaration to
                // carry those members, so they are bound on the same path as another module's ObjC class.
                var foreignExtensions = facts.ResolveForeignExtensions(
                    moduleName, moduleTypeNames, decl.OwnObjCClassExtensionReceivers);
                var foreignDroppedCandidates = facts.ResolveForeignDroppedExtensionCandidates(
                    moduleName, moduleTypeNames, decl.OwnObjCClassExtensionReceivers).ToList();
                emissionContext.ForeignReceiverPairing = ForeignReceiverPairing.Compute(
                    decl, foreignExtensions, foreignDroppedCandidates, facts.ProtocolExtensionMethods, typeDatabase);

                // Inject protocol extension methods onto conforming types.
                ProtocolExtensionDefaultsIndex? extensionDefaultsIndex = null;
                if (protocolNames.Count > 0)
                {
                    var extensionMethods = facts.ProtocolExtensionMethods;
                    if (extensionMethods.Count > 0)
                    {
                        // Build extension defaults index BEFORE injection — used by validator to allow
                        // conformance when types rely on protocol extension default implementations.
                        extensionDefaultsIndex = new ProtocolExtensionDefaultsIndex(extensionMethods, decl.Protocols);
                        emissionContext.ExtensionDefaultsIndex = extensionDefaultsIndex;

                        ProtocolExtensionEmitter.InjectExtensionMethods(decl, extensionMethods, typeDatabase, logger, emissionContext,
                            facts.AvailabilityAnnotations);
                    }
                }

                // With nothing to inject, the extension members the ABI declares still need their
                // rows: injection reports them itself, so this runs only when it did not run.
                if (protocolNames.Count == 0 || facts.ProtocolExtensionMethods.Count == 0)
                    ProtocolExtensionEmitter.ReportUnextractedMembers(
                        decl, facts.ProtocolExtensionMethods, typeDatabase, logger, emissionContext);

                // Detect phantom defaults — required protocol members that no conforming type
                // can implement in C#, indicating they're satisfied by PAT extension defaults
                // not visible in the public ABI. These become default interface methods in C#.
                if (decl.Protocols.Count > 0)
                {
                    extensionDefaultsIndex ??= new ProtocolExtensionDefaultsIndex(new(), decl.Protocols);
                    extensionDefaultsIndex.DetectPhantomDefaults(decl, typeDatabase);
                    emissionContext.ExtensionDefaultsIndex = extensionDefaultsIndex;
                }

                // Foreign type extension members are partitioned from facts.ExtensionMemberCandidates
                // using the parsed module's name + own type set; the partitioning lives on facts so
                // both producers feed it identical inputs.
                if (foreignExtensions.Count > 0)
                {
                    ForeignTypeExtensionEmitter.ProcessForeignTypeExtensions(
                        decl, foreignExtensions, typeDatabase, logger, emissionContext,
                        facts.AvailabilityAnnotations);
                }
                // The extension declarations the interface reader did not take keep a row where
                // no other path binds or reports them.
                if (foreignDroppedCandidates.Count > 0)
                {
                    ForeignTypeExtensionEmitter.RecordDroppedExtensionCandidates(
                        decl, foreignDroppedCandidates, typeDatabase, logger, emissionContext);
                }

                // Every member, including the extension members injected above, is in place. A class
                // composed only with marker protocols is the class itself at runtime; rewrite it to the
                // class before anything classifies the signature as an existential.
                var erasedMarkerCompositions = MarkerCompositionLowering.Apply(decl, typeDatabase);
                if (erasedMarkerCompositions > 0)
                {
                    logger.LogInformation(
                        "Projected {Count} class-and-marker-protocol composition(s) as their class",
                        erasedMarkerCompositions);
                }

                // Record the runtime-support floor each signature needs before any emitter reads
                // availability.
                var parameterizedExistentialMembers = ParameterizedExistentialFloor.Apply(decl, typeDatabase);
                if (parameterizedExistentialMembers > 0)
                {
                    logger.LogInformation(
                        "Raised {Count} member(s) naming a parameterized protocol existential to its runtime-support floor",
                        parameterizedExistentialMembers);
                }

                // Compute the ingestion-quarantine withdrawal closure before emission. The parser marks a
                // malformed bindable type (absent mangled name) IsIngestionQuarantined and withholds it
                // from the type database; this proves the full retained closure that depends on it. A
                // proven closure seeds the FIRST render's poison list (origin IngestionWithdrawal) so the
                // type and its dependents are tombstoned like any withdrawn unit; an unprovable closure
                // fails the module closed — a compile-clean/runtime-wrong binding is worse than an early,
                // precise failure.
                var ingestionClosure = IngestionQuarantineClosure.Compute(
                    decl, moduleName, logger, dependencyQuarantinedTypeNames);
                if (!ingestionClosure.ProvenComplete)
                {
                    logger.LogError(
                        "SWIFTBIND120: module '{Module}' has an ingestion-quarantined type whose withdrawal " +
                        "closure cannot be proven complete, so it cannot be safely degraded: {Reason}",
                        moduleName, ingestionClosure.UnprovenReason);
                    // The run fails before emission, so a node that was optimistically stamped Quarantined is,
                    // in this failing run, a fatal loss. Rewrite those ledger entries to Fatal so the in-memory
                    // ledger (HasQuarantines and any in-process reader) never reports a tombstoned-but-shipped
                    // withdrawal for a binding that never shipped. This path writes no manifest; the durable
                    // record is the SWIFTBIND120 error logged above plus the binding-failure-report.json below.
                    InputResolutionReport.EscalateQuarantinesToFatal(
                        $"SWIFTBIND120: ingestion closure unprovable — {ingestionClosure.UnprovenReason}");
                    EmitFatalExitReport(
                        moduleName, BindingFailureOutcomeKind.IngestionClosureUnprovable,
                        "SWIFTBIND120", RecoveryStage.Parse, ingestionClosure.UnprovenReason,
                        failureInputs, outputDirectory, logger);
                    return false;
                }
                EmitterPoisonList? ingestionSeed = ingestionClosure.Withdrawals.Count > 0
                    ? WrapperDenylistSeed.Build(
                        ingestionClosure.Withdrawals,
                        static _ => EmitterFaultOrigin.IngestionWithdrawal)
                    : null;

                // Emit the C# bindings under containment: an emitter that throws on one declaration
                // denies it and re-emits the module from scratch, rather than taking the whole binding
                // down with it. Returns the declarations that had to be denied — empty for a healthy
                // module, which is every module today.
                Func<StringEmitter> newEmitter = () => new StringEmitter(outputDirectory, typeDatabase, loggerFactory, namespaceResolver, bridgeHintsPath, facts.MarkerProtocolConformances, asyncPatternManifestPath);
                Action rebuildCollaborators = () =>
                {
                    // The specialization engine memoizes rejected pairings and the marshalling
                    // context caches per-module handler state. Both are cheap to rebuild, and
                    // rebuilding them is what makes their internals irrelevant to containment.
                    var retryEngine = new ConcreteSpecializationEngine(typeDatabase, moduleName);
                    retryEngine.IndexModuleConformances(decl);
                    retryEngine.EmissionContext = emissionContext;
                    emissionContext.SpecializationEngine = retryEngine;
                    emissionContext.Marshaling = new MarshalingContext(decl, typeDatabase, retryEngine)
                    {
                        EmissionContext = emissionContext,
                    };
                };

                // Set by the verify-recover loop when it converged with no compilable wrapper surface at
                // all — the one path the usable-surface gate (SWIFTBIND116) evaluates. A binding with a
                // clean wrapper is usable by construction, so the gate never second-guesses one.
                bool convergedWithNoWrapperSurface = false;

                // The verify-recover loop's settled disabled set, hoisted out of the loop branch so the
                // emission report can record it as the on-disk settled disabled set. Empty on every
                // non-loop path.
                var withdrawalEvidence = WithdrawalEvidence.NotRun();

                // True only when the loop's wired C# verifier actually ran and returned Clean — the sole
                // honest proof the emitted C# compiled. Hoisted out so the publication ledger keys the
                // C#-compile obligations on the real verdict, never on the mere presence of a verifier
                // delegate (which stays true even when convergence bypassed the verifier).
                bool loopCSharpVerifiedClean = false;

                // The loop runs whenever EITHER verification plane is wired. A mode with an in-generation
                // wrapper compile drives both planes to a joint fixed-point; a mode that emits a verifiable
                // binding csproj but has no in-generation wrapper compile (the Apple system-framework
                // direct path, whose wrapper is built from the SDK slice after emission returns) drives the
                // C# plane alone. Keying the arm on the wrapper delegate alone is what left that second
                // mode with no withdrawal/re-emit net at all — only the single-shot publication gate.
                var loopActive = compileWrapper != null || verifyRecoverCsharp != null;
                if (!loopActive)
                {
                    // Ordinary single render. This is the path for the CI compile gate
                    // (--compile-only, which never compiles a wrapper), non-wrapper modules, the SDK's
                    // two-pass flow (wrapper compiled out-of-process in a later pass), and unit tests.
                    // Emission stays a one-shot: emit once, containment denies any throwing declaration.
                    ContainedModuleEmission.Run(
                        decl, emissionContext, typeDatabase, logger,
                        newEmitter: newEmitter, prepareRetry: rebuildCollaborators,
                        seed: ingestionSeed);
                }
                else
                {
                    // Verify-recover loop: render the module under a denylist, compile the promised
                    // wrapper slices, attribute any failure to leaf/accessor recovery units, withdraw
                    // them, and re-render until every slice compiles clean or no sound leaf withdrawal
                    // remains. A run that cannot converge fails the module closed — the one unacceptable
                    // outcome is a binding that compiles but is wrong at runtime, so a coarse-scope or
                    // unattributable failure is never papered over by shipping a partial surface.
                    var wrapperNamespace = namespaceResolver.ResolveNamespace(moduleName);
                    var request = new WrapperRecoveryCompileRequest(
                        outputDirectory, internalTypeNames, moduleNameForCollision,
                        nestedTypesInCollidingClass, depModuleCollisions);
                    var driver = new InEmissionDriver(
                        decl, emissionContext, typeDatabase, logger,
                        newEmitter: newEmitter,
                        rebuildCollaborators: rebuildCollaborators,
                        compileWrapper: compileWrapper,
                        request: request,
                        preRender: () => CleanStaleWrapperArtifacts(outputDirectory, wrapperNamespace, logger),
                        verifyCsharp: verifyRecoverCsharp,
                        ingestionWithdrawals: ingestionClosure.Withdrawals);

                    // The per-render wrapper compiles append input-resolution decisions the finalized
                    // manifest must not accumulate; snapshot before the loop and restore after so the
                    // manifest records exactly one resolution's worth — byte-identical to a single render.
                    var inputResolutionBaseline = InputResolutionReport.Snapshot();
                    var recovery = Diagnostics.WrapperRecoveryController.Run(driver);
                    InputResolutionReport.Restore(inputResolutionBaseline);

                    // Name the planes the loop actually drove, so a non-convergence line says what failed to
                    // reach a clean compile. With both wired the loop is a joint fixed-point: it converges
                    // only when the Swift wrapper AND the emitted C# compile clean in the same round.
                    var planes = compileWrapper == null
                        ? "C#"
                        : verifyRecoverCsharp != null ? "wrapper and C#" : "wrapper";
                    if (!recovery.Converged)
                    {
                        logger.LogError(
                            "SWIFTBIND111: verify-recover did not converge for {Module} after " +
                            "{Rounds} round(s) ({Cause}); refusing to ship a binding whose {Planes} did " +
                            "not reach a clean compile.",
                            decl.Name, recovery.Rounds, recovery.Cause, planes);

                        // Leave durable, structured evidence BEFORE the ambient collector is discarded:
                        // the final round's attributed diagnostics, the units it implicated, and the
                        // recovery decision context — everything a triager would otherwise have to
                        // reconstruct from a single console line. Best-effort; a reporter fault warns
                        // and leaves this non-convergence failure exactly as it was.
                        try
                        {
                            var failureReport = BindingFailureReportBuilder.ForRecoveryNonConvergence(
                                moduleName,
                                failureInputs,
                                recovery,
                                ingestionClosure.Withdrawals,
                                outputDirectory);
                            BindingFailureReporting.Emit(failureReport, outputDirectory, logger);
                        }
                        catch (Exception reportEx)
                        {
                            logger.LogWarning(
                                "Could not write the structured failure report for '{Module}' (SWIFTBIND111): {Message}.",
                                moduleName, reportEx.Message);
                        }

                        ReportCollector.Reset();
                        return false;
                    }

                    if (recovery.Denylist.Length > 0)
                    {
                        logger.LogWarning(
                            "SWIFTBIND112: verify-recover withdrew {Count} unit(s) " +
                            "from {Module} over {Rounds} round(s) to reach a clean {Planes} compile.",
                            recovery.Denylist.Length, decl.Name, recovery.Rounds, planes);
                    }

                    // A search-isolated withdrawal is a distinct, lower-confidence outcome: attribution
                    // could not name the culprit, so a bounded bisection isolated it by delta-debug and
                    // confirmed it with held-out probes. Surface these separately from the attributed
                    // withdrawals above — their skip rows already carry the Medium-confidence bisection
                    // marker, and this line makes the searched roots visible at generation time so a
                    // triager knows which withdrawals rest on a search rather than a symbol anchor.
                    if (recovery.SearchIsolated.Length > 0)
                    {
                        logger.LogWarning(
                            "SWIFTBIND117: {Count} of those withdrawal(s) from {Module} were isolated by " +
                            "bounded bisection, not attributed — a searched culprit is less certain than an " +
                            "attributed one, so each is reported at no higher than Medium confidence.",
                            recovery.SearchIsolated.Length, decl.Name);
                    }

                    withdrawalEvidence = WithdrawalEvidence.FromController(
                        recovery, swiftConfigured: compileWrapper != null, csharpConfigured: verifyRecoverCsharp != null);
                    convergedWithNoWrapperSurface = driver.NoWrapperSurfaceConverged;
                    loopCSharpVerifiedClean = driver.CSharpVerifiedClean;
                }

                // The foreign-extension pre-pass ran before containment, and containment starts a fresh
                // report session for every attempt — its withdrawal rows were written into a session that
                // no longer exists, and nothing re-writes them because the pre-pass does not re-run per
                // attempt. Put them back into the settled session before it is read.
                ForeignTypeExtensionEmitter.RepublishWithdrawals(decl, emissionContext);
                ProtocolExtensionEmitter.PublishDeclines(decl, emissionContext);
                // The inferred OS floors are decided once, before containment, for the same reason.
                if (inferredOsFloors is not null)
                    ReportCollector.RecordInferredOsFloors(inferredOsFloors, osSymbolFloors!.Source);
                if (simulatorOnlyMembers is not null)
                    ReportCollector.RecordSimulatorOnlyMembers(simulatorOnlyMembers);

                var report = ReportCollector.Complete();
                if (report != null)
                {
                    DirectSwiftSelfExposureCollector.Apply(report, outputDirectory);
                    SwiftTransitionGuardReport.Apply(report, outputDirectory);
                    if (report.ExposureCompleteness?.Status != ExposureCompletenessStatus.Complete)
                    {
                        var unresolved = report.ExposureCompleteness?.UnresolvedSpecimens ?? [];
                        throw new InvalidDataException(
                            $"Direct SwiftSelf exposure reconciliation was incomplete for '{moduleName}': "
                            + string.Join("; ", unresolved));
                    }
                }
                ReportCollector.Reset();

                // D-R6 usable-surface gate: a binding the loop settled with NO wrapper surface must still
                // expose something callable — at least one usable member or one non-tombstone type — or it
                // is an empty shell. Ship the degenerate-but-usable binding (value-type-only, direct-native
                // P/Invokes) with an honest report; fail closed only when nothing usable could be emitted,
                // because without anything to call the binding is unusable. Scoped to the no-wrapper-surface
                // path: a binding with a clean wrapper surface is usable by construction.
                if (report != null && convergedWithNoWrapperSurface)
                {
                    var usable = UsableSurfaceEvaluator.Evaluate(report, emissionContext.SilentTombstones.Count);
                    if (!usable.HasUsableSurface)
                    {
                        logger.LogError(
                            "SWIFTBIND116: {Module} emitted no usable public surface ({Reason}) and has no " +
                            "wrapper surface either; without anything to call the binding is unusable — failing " +
                            "closed rather than shipping an empty binding.",
                            moduleName, usable.Reason);
                        EmitFatalExitReport(
                            moduleName, BindingFailureOutcomeKind.NoUsableSurface,
                            "SWIFTBIND116", RecoveryStage.Emit, usable.Reason,
                            failureInputs, outputDirectory, logger);
                        return false;
                    }
                }

                // Finding 18: surface UNDOCUMENTED demangle reducer rule-misses as one loud
                // SWIFTBIND058 line. A miss means a node kind reached the reducer with no rule, so
                // demangle-based async/convention/variadic detection silently degraded to a substring
                // heuristic for every symbol carrying that kind. We warn only on kinds outside
                // ReductionDiagnostics.IntentionallyUnreducedKinds — the benign Constructor/accessor
                // non-reductions every real library produces are expected and stay silent, so the
                // warning means a genuinely new hole. The corpus-loudness unit test is the hard gate.
                var reductionSnapshot = Demangling.ReductionDiagnostics.Capture();
                if (reductionSnapshot.HasUnexpectedMisses)
                {
                    logger.LogWarning(
                        "SWIFTBIND058: demangle reduction matched no rule for undocumented node kind(s) " +
                        "({Misses} of {Attempts} total reductions missed); demangle-based " +
                        "async/convention/variadic detection degraded for: {Detail}",
                        reductionSnapshot.Misses, reductionSnapshot.Attempts, reductionSnapshot.DescribeUnexpected());
                }

                // Proxy-suppression and wrapper-symbol-contract reconciliation that once ran
                // here as generate-then-strip post-passes are gone: both are now decided at
                // emission. A reference to a suppressed proxy is dropped or stubbed where it
                // would have been written (ExistentialHandler's emit-time gate, covering the
                // local and cross-module-qualified forms), and a contract-rejected wrapper
                // symbol's caller is never emitted in the first place (predict-then-skip).

                // Emit the ILLink trimmer descriptor that roots every open-generic ISwiftObject
                // type definition emitted in this module. ILC's reachability analysis can prove
                // a call edge to the closed instantiations the eager-cctor pattern touches, but
                // it does NOT preserve reflection metadata for the open generic type definition
                // itself — so other closed instantiations resolved at runtime through
                // SwiftObjectReflectionHelper are dead-code-eliminated and fail with missing
                // metadata on device. The runtime ships an equivalent descriptor for
                // Swift.SwiftArray`1; this is the per-module counterpart. The descriptor
                // is load-bearing alongside the cctor pattern for NativeAOT trimming.
                //
                // The assembly fullname MUST exactly equal the .NET assembly the generated types
                // actually compile into, or ILC matches nothing and the descriptor is inert. Two
                // production modes resolve that assembly differently:
                //   • CLI/pack mode: BindingProjectEmitter writes "{packageId}.csproj" with no
                //     explicit <AssemblyName>, so the assembly name defaults to MSBuildProjectName
                //     = the packageId = GetDefaultSwiftPackageId(moduleName). The module-derived
                //     default below is therefore correct and no override is passed.
                //   • SDK mode (pack and SDK-direct): the SDK compiles the generated .cs into the
                //     *consuming* project's own assembly via _IncludeGeneratedSwiftBindings, whose
                //     name is $(AssemblyName) — unrelated to the module. The SDK passes that name
                //     through --assembly-name (descriptorAssemblyNameOverride); without it the
                //     descriptor would name "{Module}.Swift.iOS" while the types live in e.g. the
                //     app's own assembly, rooting nothing on device.
                // Wildcard fullname would over-match across the trimmed closed-world; resolving the
                // exact name keeps the descriptor scoped to this binding's assembly. When no
                // platform was threaded in (e.g., unit-test paths that don't ship a binding), fall
                // back to iOS so the descriptor still writes a coherent file rather than silently
                // dropping the gate.
                var descriptorPlatform = managedReferences?.Target ?? PlatformInfoFactory.Create(platform ?? ApplePlatform.iOS);
                var descriptorAssemblyName = string.IsNullOrEmpty(descriptorAssemblyNameOverride)
                    ? descriptorPlatform.GetDefaultSwiftPackageId(moduleName)
                    : descriptorAssemblyNameOverride;
                TrimmerDescriptorEmitter.Emit(emissionContext, outputDirectory, descriptorAssemblyName, logger);

                // Settled publication (verify-recover loop path only): compute the settled disabled set
                // and the adapted obligation ledger as report INPUTS. These are post-loop outputs —
                // computed once after convergence, never mutated during emission — so they thread into the
                // report writers as parameters rather than living on the snapshot-restored emission
                // context (a per-iteration-state field that no verify-recover rollback ever touches would
                // be dead weight there). The ledger is a RECORD, not a gate — the obligations are
                // discharged by the gates that own them (convergence proved the wrapper slices and, when a
                // C# verifier was wired, the emitted C#; a surviving render proved the ABI validator raised
                // no violation). The non-loop legacy legs keep their standalone MSBuild/SARIF gate and emit
                // no ledger. Building the ledger is total — it cannot throw and regress a module.
                // The settled disabled set is a property of the LOOP, not of the wrapper plane: whichever
                // plane named a culprit, the withdrawal is what the shipped binding no longer contains, so
                // the emission report must record it on every loop path. The obligation LEDGER stays keyed
                // on the wrapper plane below — its evidence is largely wrapper-shaped, and a C#-only mode
                // keeps its standalone post-generation publication gate as the authority.
                PublicationObligationLedger? publicationLedger = null;
                // Reconcile every emitted wrapper-symbol P/Invoke reference against the wrapper functions
                // this generation emitted. This is the verifier that discharges obligation 4's existence
                // half (a referenced wrapper symbol has a definition) — construction only proves the
                // owner map is single-valued (uniqueness). Compute it here so the ledger records the
                // gate's real verdict rather than presenting a runtime-checked property as proven by
                // construction; the same verdict fails the module closed further below, after the report
                // is written (so a failing module still leaves an honest report on disk). A no-wrapper
                // module has no wrapper-targeting P/Invoke, so the gate is not applicable there.
                bool? wrapperSymbolsIntegral = null;
                if (compileWrapper != null && !convergedWithNoWrapperSurface)
                {
                    wrapperSymbolsIntegral = !WrapperSymbolIntegrityGate.HasViolations(outputDirectory, logger);
                }
                if (compileWrapper != null)
                {
                    var hasWrapperSurface = !convergedWithNoWrapperSurface;
                    publicationLedger = PublicationObligationLedgerBuilder.Build(
                        new PublicationEvidence
                        {
                            HasWrapperSurface = hasWrapperSurface,
                            // Convergence proved the in-loop verify slice compiled clean; the authoritative
                            // multi-slice fat build and residual-strip gate run after this report.
                            WrapperVerifySliceCompiledClean = hasWrapperSurface,
                            // Obligation 4's existence half: the integrity gate reconciled every emitted
                            // wrapper-symbol reference against an emitted definition.
                            WrapperSymbolsIntegral = wrapperSymbolsIntegral,
                            // Proven only when the loop's wired C# verifier actually returned Clean — not
                            // when a verifier was merely configured. Null (not-applicable) when no verifier
                            // was wired, when convergence bypassed it (no wrapper surface), or on a round-0
                            // inconclusive pass-through; the standalone compile-only gate owns those.
                            CSharpVerified = loopCSharpVerifiedClean ? true : (bool?)null,
                            // Reaching this point means the converged render raised no
                            // AbiContractViolationException (which fails the module closed before here).
                            AbiContractValidated = true,
                            SilentTombstoneCount = emissionContext.SilentTombstones.Count,
                            // Obligation 14: the input graph is closed when the ingestion ledger carries no
                            // fatal loss. A fatal (an unresolvable required edge) fails the module before
                            // this point, so a published binding always observes true; recording it keeps
                            // the obligation an evidence-backed verdict rather than an assumed constant.
                            InputGraphClosed = !InputResolutionReport.Ledger.Any(
                                e => e.Status == IngestionStatus.Fatal),
                            // Obligation 15: every retained declaration was parsed completely when the
                            // node-level parse balance holds (Parsed == Emitted + SkippedWithReason +
                            // DroppedWithError) — i.e. no declaration vanished between counting and
                            // dispositioning. The SWIFTBIND121 gate below fails the module closed when this
                            // is false, so a published binding always observes true.
                            RetainedDeclarationsFullyParsed = parseReconciliation.IsBalanced,
                        });
                }

                // Emit emission-level metrics (wrapper strategies, conformance decisions)
                EmissionReportEmitter.Emit(
                    emissionContext, moduleName, outputDirectory, logger, withdrawalEvidence, publicationLedger);

                // Build and write the binding artifact manifest. The main generation pass
                // owns this output directory and replaces any prior artifact wholesale —
                // an existing binding-report.json from a pre-M1 build (no manifest) is fine
                // and gets overwritten. Wrapper/bridge phases use ReadModifyWrite, which
                // rejects orphaned reports because they own only their own section.
                if (report != null)
                {
                    // Finding 53: surface the two previously-silent degradation mechanisms loudly
                    // (SWIFTBIND025 comment-drops, SWIFTBIND026 object degradations) from the report
                    // the ambient collector populated during emission.
                    EmissionReportEmitter.EmitDegradationDiagnostics(report, logger);

                    // Whether this module's surface actually depends on a wrapper. Answered from the
                    // wrapper artifacts on disk rather than at report-completion time, because the
                    // source files ARE the question the wrapper compile — and the SDK's own
                    // missing-wrapper severity — is asking, and they exist only once emission has
                    // written them out.
                    WrapperRequirementEvaluator.Evaluate(report, outputDirectory);

                    var emissionReport = EmissionReportEmitter.BuildReport(
                        emissionContext, moduleName, withdrawalEvidence, publicationLedger);
                    var manifest = new BindingArtifactManifest
                    {
                        Module = moduleName,
                        GeneratorVersion = BindingArtifactManifestStore.GetGeneratorVersion(),
                        Generation = GenerationSection.From(report, parseReconciliation),
                        Emission = EmissionSection.From(emissionReport, AppleSupplementReferences.Snapshot()),
                        // Finding 50: the input-resolution decisions accumulated during
                        // XCFrameworkResolver.Resolve (slice/arch/artifact selection) and
                        // dependency parsing on this same call chain, captured before the
                        // ambient collector is reset for the next generation. The structured ingestion
                        // ledger rides alongside so a consumer of a degraded binding can read exactly which
                        // declarations were withdrawn/dropped and why (name/USR/disposition/status/evidence),
                        // not merely the aggregate decision counts.
                        InputResolution = InputResolutionSection.From(
                            InputResolutionReport.Decisions, InputResolutionReport.Ledger),
                    };
                    BindingArtifactManifestStore.Write(manifest, outputDirectory, logger);

                    var projectedReport = BindingReportProjection.Project(manifest);
                    var reportPath = Path.Combine(outputDirectory, BindingArtifactManifestStore.ReportFileName);
                    ReportEmitter.LogSummary(projectedReport, logger, reportPath);
                }

                // Fixup protocol EmittedMemberCount to include inherited requirements.
                // Must run after EmitModule (all direct counts set) and before database serialization.
                ProtocolHandler.FixupProtocolInheritedRequirements(decl, typeDatabase);

                // Stamp emitted class instance methods onto each Class TypeRecord so a
                // downstream module can verify cross-module `override` modifiers. Must run after
                // EmitModule (WasEmitted bits set) and before database serialization.
                ClassHandler.PopulateEmittedClassMethods(decl, typeDatabase);

                // Stamp each type's property renames onto its TypeRecord. Same timing constraint
                // and the same reason: the emitted names are only settled once EmitModule has run.
                PropertyRenameLedger.Populate(decl, typeDatabase);

                // Emit module database XML for cross-module resolution by downstream modules.
                // Pass the local emission's suppressed proxy class names so downstream modules
                // can strip cross-module qualified references to those suppressed proxies.
                // The namespace is the C# namespace into which the proxies would have been
                // emitted (`{generatedNamespace}.SwiftInterop` minus the trailing
                // `.SwiftInterop`). Persist it so downstream post-passes can build the exact
                // qualified-form needle — `QualifyProxyClassName` uses the protocol record's
                // C# namespace, which diverges from the Swift module name under a custom
                // `namespacePattern`.
                // Withhold every type this emission WITHDREW from the serialized database. Type
                // records are registered before emission runs, so a type withdrawn afterwards (a
                // malformed-ingestion closure, a containment denial, or a verify-recover
                // withdrawal) would otherwise still be advertised to downstream generators, which
                // then emit generated code naming a type this binding's assembly does not contain.
                // Gate 0 in the type-body walk is the single choke point for all three causes and
                // records each refusal as a type-scope EmitterFault skip, so the completed report is
                // the one path-independent oracle for "declared nowhere". Skips with other reasons
                // are deliberately NOT filtered: an Apple-supplement-owned type and a SwiftUI View
                // are declared elsewhere (the supplement package / the generated bridge) and stay
                // resolvable identities the database must keep carrying.
                // Both post-emission withdrawal consumers read ONE set, built by one function so
                // they cannot drift — see PostEmissionWithdrawalSet for why a disagreement here is
                // silent and costly.
                // The module decl closes the set over nested descendants: a whole-type refusal is
                // recorded against the outer type only, but its nested types go with it.
                var withdrawnTypeNameSet = PostEmissionWithdrawalSet.Build(
                    report, ingestionClosure.WithdrawnTypeNames, decl);

                ModuleDatabaseEmitter.Emit(
                    moduleDatabase,
                    outputDirectory,
                    logger,
                    emissionContext.SuppressedProxyClassNames.Count > 0
                        ? (IReadOnlyCollection<string>)emissionContext.SuppressedProxyClassNames
                        : null,
                    suppressedProxyNamespace: namespaceResolver.ResolveNamespace(moduleName),
                    withdrawnTypeNames: withdrawnTypeNameSet,
                    forwardOnlyProtocolKeys: emissionContext.ReadOnlyProxyProtocolKeys.ToList());

                // Emit the Swift type-ownership manifest (swift-types.json) so a mixed-framework
                // ObjC pass can dedup its declarations against the ObjC runtime names this Swift
                // pipeline owns — keyed on objcRuntimeName, the only naming universe both sides
                // share (Finding 23). Replaces the old emitted-C# regex scrape.
                // This runs after emission returns, so the ambient emission attempt (and with it the
                // poison list every in-emission plane reads) is already disposed — the withdrawals
                // have to be passed in explicitly, from the same report-derived set the module
                // database gets. Narrowing this to the ingestion withdrawals alone would leave a
                // containment-denied or verify-recover-withdrawn type still claiming its
                // objcRuntimeName here: the Swift side emits no declaration and the ObjC companion
                // dedups its own away against that claim, losing the type on BOTH planes.
                SwiftTypeOwnershipManifestEmitter.Emit(
                    decl, outputDirectory, logger, withdrawnTypeNameSet);

                // Fail-closed wrapper-symbol integrity net: reconcile every emitted C# P/Invoke
                // wrapper-symbol reference against the wrapper functions actually emitted this
                // generation. A dangling reference (a member planned against a wrapper symbol that
                // was never emitted) is a generator defect that would throw
                // EntryPointNotFoundException at runtime — turn it into a hard non-zero exit now.
                // Runs after all emission and after the binding report is written (so the report
                // survives), independent of the per-emit WrapperSymbolContractGate flag. When the
                // ledger path already reconciled the symbols above, reuse that verdict rather than
                // re-scanning; the non-loop single render and the no-wrapper-surface loop path did not,
                // so they reconcile here.
                var wrapperSymbolViolations = wrapperSymbolsIntegral is { } integral
                    ? !integral
                    : WrapperSymbolIntegrityGate.HasViolations(outputDirectory, logger);
                if (wrapperSymbolViolations)
                {
                    EmitFatalExitReport(
                        moduleName, BindingFailureOutcomeKind.WrapperSymbolViolation,
                        "WRAPPER_SYMBOL_VIOLATION", RecoveryStage.SymbolValidation,
                        "An emitted wrapper-symbol P/Invoke reference had no matching wrapper definition; "
                            + "see the wrapper-symbol integrity diagnostics above.",
                        failureInputs, outputDirectory, logger);
                    ReportCollector.Reset();
                    return false;
                }

                // Fail-closed cdecl ABI parity net over everything written: the render already held its
                // own C# to its own wrapper and withdrew the owner of any disagreeing call, so what this
                // can still find is a call it could not withdraw from — the SwiftUI or theme bridge, a
                // co-emitted dependency wrapper, or a rewrite after the render. Each would hand Swift
                // wrong values at the call, so the generation fails.
                if (CdeclAbiParityCheck.FindInDirectory(outputDirectory, logger).Count > 0)
                {
                    EmitFatalExitReport(
                        moduleName, BindingFailureOutcomeKind.AbiContractViolation,
                        CdeclAbiParityCheck.Code, RecoveryStage.AbiValidation,
                        "A generated P/Invoke disagrees with the Swift @_cdecl it calls; "
                            + $"see the {CdeclAbiParityCheck.Code} diagnostics above.",
                        failureInputs, outputDirectory, logger);
                    ReportCollector.Reset();
                    return false;
                }

                // Fail-closed proxy-reference integrity net: reconcile every bare `new {X}Proxy(…)`
                // construction against the `class {X}Proxy` definitions this generation emitted. A
                // dangling construction (a suppressed proxy whose retained existential consumer was not
                // downgraded) fails the binding compile with CS0246 — the SwiftRichString
                // StyleProtocolProxy regression. Unlike the emitted-C# verify-recover loop this runs on
                // EVERY path including the single render (the corpus-soak path that has no C# compile
                // leg and let the regression ship), so an incomplete suppression closure fails the module
                // closed here rather than surfacing downstream.
                if (ProxyReferenceIntegrityGate.HasViolations(
                        outputDirectory, emissionContext.SuppressedProxyClassNames, logger))
                {
                    EmitFatalExitReport(
                        moduleName, BindingFailureOutcomeKind.ProxyReferenceViolation,
                        "PROXY_REFERENCE_VIOLATION", RecoveryStage.CSharpCompile,
                        "A bare proxy construction had no matching proxy class definition; "
                            + "see the proxy-reference integrity diagnostics above.",
                        failureInputs, outputDirectory, logger);
                    ReportCollector.Reset();
                    return false;
                }

                // Fail-closed parse-completeness net (obligation 15): the node-level parse balance
                // (Parsed == Emitted + SkippedWithReason + DroppedWithError) must hold. It is an invariant
                // the parser upholds today — every recognized declaration is counted into exactly one bucket
                // — so this gate is zero-regression on healthy input. Its purpose is to catch a FUTURE
                // regression where a declaration is silently lost between counting and dispositioning: an
                // unbalanced ledger means the binding retained fewer declarations than it ingested with no
                // recorded reason, exactly the silent-loss soundness failure the ingestion program exists to
                // end. Runs after the report/manifest are written (so the honest artifact survives) and
                // fails the module closed rather than shipping a silently-narrowed surface.
                if (!parseReconciliation.IsBalanced)
                {
                    logger.LogError(
                        "SWIFTBIND121: module '{Module}' parse ledger is unbalanced — parsed {Parsed} " +
                        "declarations but accounted for {Emitted} emitted + {Skipped} skipped-with-reason + " +
                        "{Dropped} dropped-with-error. A declaration was lost with no recorded disposition; " +
                        "failing closed rather than shipping a silently-narrowed binding.",
                        moduleName, parseReconciliation.Parsed, parseReconciliation.Emitted,
                        parseReconciliation.SkippedWithReason, parseReconciliation.DroppedWithError);
                    EmitFatalExitReport(
                        moduleName, BindingFailureOutcomeKind.ParseLedgerImbalance,
                        "SWIFTBIND121", RecoveryStage.Parse,
                        $"Parse ledger unbalanced: parsed {parseReconciliation.Parsed} but accounted for "
                            + $"{parseReconciliation.Emitted} emitted + {parseReconciliation.SkippedWithReason} "
                            + $"skipped-with-reason + {parseReconciliation.DroppedWithError} dropped-with-error.",
                        failureInputs, outputDirectory, logger);
                    ReportCollector.Reset();
                    return false;
                }

                logger.LogInformation("Bindings generation completed for {SwiftAbiPath}.", swiftAbiPath);

                // This run generated the module successfully. Clear any binding-failure-report.json a prior
                // failed run left in this output directory so the artifact contract holds — the report's
                // presence means the last generation into this directory failed, never a stale failure beside
                // a fresh success. Scoped to the fresh-generation path only: the "already completed" skip
                // below performs no generation this run, so it must not touch a prior run's failure evidence.
                BindingFailureReporting.RemoveStaleReport(outputDirectory, logger);
            }
            else
                logger.LogWarning("Bindings generation already completed for {SwiftAbiPath}.", swiftAbiPath);

            return true;
            }
            catch (Exception ex) when (ex is AbiContractViolationException or SelfRegisterContractException or CdeclAbiParityException)
            {
                // Caught separately from the generic handler below so the failure reports as the
                // ABI contract violation it is rather than an unexplained generation error. The
                // message already carries one line per offending member, so it is logged whole
                // rather than re-emitted per violation.
                logger.LogError("{Message}", ex.Message);
                logger.LogDebug("Stack trace:\n{StackTrace}", ex.ToString());
                EmitFatalExitReport(
                    failureModuleName, BindingFailureOutcomeKind.AbiContractViolation,
                    "ABI_CONTRACT_VIOLATION", RecoveryStage.AbiValidation, ex.Message,
                    failureInputs, outputDirectory, logger);
                ReportCollector.Reset();
                return false;
            }
            catch (Exception ex)
            {
                logger.LogError("Binding generation failed: {Message}", ex.Message);
                logger.LogDebug("Stack trace:\n{StackTrace}", ex.ToString());
                EmitFatalExitReport(
                    failureModuleName, BindingFailureOutcomeKind.UnhandledException,
                    "UNHANDLED_EXCEPTION", RecoveryStage.Emit, ex.Message,
                    failureInputs, outputDirectory, logger);
                ReportCollector.Reset();
                return false;
            }
        }

        /// <summary>
        /// Writes a best-effort <c>binding-failure-report.json</c> for a fatal exit that carries no
        /// verify-recover attribution — a structural fail-closed gate or an escaped exception. The
        /// evidence is the failure's own message, wrapped as a single generator-plane diagnostic. Never
        /// throws: a reporter fault warns and leaves the original failure untouched.
        /// </summary>
        internal static void EmitFatalExitReport(
            string? moduleName,
            BindingFailureOutcomeKind kind,
            string reasonCode,
            RecoveryStage stage,
            string? evidenceMessage,
            BindingFailureInputPaths inputs,
            string outputDirectory,
            ILogger logger)
        {
            try
            {
                var diagnostics = string.IsNullOrEmpty(evidenceMessage)
                    ? null
                    : new[] { BindingFailureReportBuilder.GeneratorDiagnostic(evidenceMessage) };
                var report = BindingFailureReportBuilder.ForFatalExit(
                    moduleName ?? "<unknown>",
                    inputs,
                    kind, reasonCode, stage, outputDirectory, diagnostics);
                BindingFailureReporting.Emit(report, outputDirectory, logger);
            }
            catch (Exception ex)
            {
                // The report is best-effort evidence; a fault building or writing it must never escape to
                // re-label this fatal exit as an unhandled exception or mask its reason code. The original
                // failure — already logged with its own reason code — stands.
                logger.LogWarning(
                    "Could not write the structured failure report for '{Module}' ({Reason}): {Message}.",
                    moduleName ?? "<unknown>", reasonCode, ex.Message);
            }
        }

        /// <summary>
        /// Deletes the module's single wrapper Swift source and its per-arch thunk-assembly files from
        /// the output directory before a verify-recover re-render.
        /// </summary>
        /// <remarks>
        /// Emission rewrites <c>{namespace}.Wrapper.swift</c> and each <c>{namespace}.{arch}.s</c>
        /// wholesale — but only when it emits them. A render that withdraws a module's last
        /// thunk-bearing leaf never rewrites the <c>.s</c>, and the compiler re-collects every
        /// <c>*.swift</c>/<c>*.{arch}.s</c> in the directory, so a lingering file would re-introduce the
        /// withdrawn symbol and defeat the withdrawal. Clearing first makes the on-disk wrapper set a
        /// pure function of the render that produced it. Missing files are the common case (nothing to
        /// clean) and are not an error.
        /// </remarks>
        private static void CleanStaleWrapperArtifacts(string outputDirectory, string wrapperNamespace, ILogger logger)
        {
            try
            {
                if (!Directory.Exists(outputDirectory))
                    return;

                var wrapperSwift = Path.Combine(outputDirectory, $"{wrapperNamespace}.Wrapper.swift");
                if (File.Exists(wrapperSwift))
                    File.Delete(wrapperSwift);

                foreach (var assembly in Directory.GetFiles(outputDirectory, $"{wrapperNamespace}.*.s"))
                    File.Delete(assembly);
            }
            catch (IOException ex)
            {
                // A file we could not remove is a stale-artifact hazard, not a silent one: the next
                // render's compile would re-collect it. Surface it rather than swallow it, but do not
                // abort the run — the compile step will fail loudly if the orphan actually breaks it.
                logger.LogWarning(
                    "Could not clear stale wrapper artifacts for '{Namespace}' in {Dir}: {Message}",
                    wrapperNamespace, outputDirectory, ex.Message);
            }
        }

        /// <summary>
        /// Returns the list of built-in database XML file names to load for a given platform.
        /// Apple-framework stubs that are absent on the target platform are filtered out so
        /// lookups don't accidentally resolve types that can't exist at runtime.
        /// </summary>
        internal static IReadOnlyList<string> GetBuiltInDatabases(ApplePlatform? platform)
        {
            var result = new List<string>
            {
                "FoundationDatabase.xml", "SwiftDatabase.xml", "_ConcurrencyDatabase.xml",
                "CoreGraphicsDatabase.xml",
                "DispatchDatabase.xml", "CoreImageDatabase.xml", "SwiftUIDatabase.xml",
                "AVFoundationDatabase.xml", "CoreTextDatabase.xml", "SecurityDatabase.xml",
                "QuartzCoreDatabase.xml", "PhotosDatabase.xml", "CoreBluetoothDatabase.xml",
                "CoreLocationDatabase.xml", "MapKitDatabase.xml", "MatterDatabase.xml", "MetalDatabase.xml",
                "CoreMLDatabase.xml", "StoreKitDatabase.xml", "SceneKitDatabase.xml",
                "NaturalLanguageDatabase.xml", "CoreMediaDatabase.xml", "ManagedSettingsDatabase.xml",
                // simd is a C module shipped by every Apple platform; the database exposes
                // simd_float4x4 as a System.Numerics.Matrix4x4 projection so consumers of
                // ARKit / RoomPlan transforms get a usable managed type.
                "SimdDatabase.xml",
            };
            // UIKit: available on all platforms except macOS (Catalyst has UIKit)
            if (platform != ApplePlatform.macOS)
                result.Add("UIKitDatabase.xml");
            // HealthKit: unavailable on macOS per apple-frameworks.json
            if (platform != ApplePlatform.macOS)
                result.Add("HealthKitDatabase.xml");
            // AppKit: macOS and Catalyst only (Catalyst has AppKit compatibility layer)
            if (platform == null || platform == ApplePlatform.macOS || platform == ApplePlatform.MacCatalyst)
                result.Add("AppKitDatabase.xml");
            return result;
        }

        /// <summary>
        /// Compile-wrapper-only mode: resolves the xcframework, compiles existing .swift wrapper files,
        /// and updates binding-metadata.props. Skips all parsing and C# generation.
        /// </summary>
        /// <summary>
        /// Parses the <c>--target-architectures</c> value (comma-separated) into a normalized,
        /// de-duplicated list with arm64 ordered first — it is the primary pass and carries the
        /// device slice (there is no Intel device), so extra arches are folded into it. Returns an
        /// empty list when unset (keep the historical per-slice arch preference) or null on an
        /// unrecognized token (error already logged). Accepts the NuGet <c>x64</c> spelling as an
        /// alias for Apple's <c>x86_64</c>.
        /// </summary>
        internal static List<string>? ParseTargetArchitectures(string? value, ILogger logger)
        {
            if (string.IsNullOrWhiteSpace(value))
                return new List<string>();

            var result = new List<string>();
            foreach (var raw in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var arch = raw.ToLowerInvariant();
                if (arch == "x64") arch = "x86_64";
                if (arch != "arm64" && arch != "x86_64")
                {
                    logger.LogError("Error: Invalid --target-architectures token '{Token}'. Valid: arm64, x86_64 (x64).", raw);
                    return null;
                }
                if (!result.Contains(arch))
                    result.Add(arch);
            }

            result.Sort((a, b) => a == b ? 0 : (a == "arm64" ? -1 : (b == "arm64" ? 1 : string.CompareOrdinal(a, b))));
            return result;
        }

        /// <summary>
        /// Decides which CPU architectures the wrapper is compiled for, given the source slice's
        /// available architectures. Splits the result into a primary pass (<paramref name="primaryArch"/>,
        /// always built) and zero or more <paramref name="extraArchs"/> that are lipo-merged into the
        /// primary to form one fat wrapper xcframework.
        ///
        /// <para><b>auto</b> (<paramref name="autoMatchSource"/> true): match the source's coverage.
        /// When the source ships an arm variant, the primary pass stays <c>null</c> (historical
        /// arm64/arm64e preference, so an arm64e-only device slice is not silently dropped) and x86_64
        /// is folded in as an extra only when present. When the source is <em>x86_64-only</em> (a legacy
        /// Intel-only library), the primary pass is pinned to <c>x86_64</c> with no extras — leaving it
        /// <c>null</c> would resolve to x86_64 AND schedule a second x86_64 pass, then lipo two
        /// same-arch binaries. Never fails.</para>
        ///
        /// <para><b>explicit</b> list: every requested arch must be present in the source slice, or this
        /// returns <c>false</c> after logging SWIFTBIND052. Validating up front — before the destructive
        /// per-arch compile + lipo merge — keeps the failure loud instead of letting a mid-merge throw be
        /// downgraded to an SDK-mode warning.</para>
        /// </summary>
        internal static bool TryDecideWrapperArchitectures(
            bool autoMatchSource,
            IReadOnlyList<string> requestedArchs,
            IReadOnlyList<string> sourceArchitectures,
            string sourceSliceId,
            ILogger logger,
            out string? primaryArch,
            out List<string> extraArchs)
        {
            bool SourceHas(string arch) =>
                sourceArchitectures.Any(a => string.Equals(a, arch, StringComparison.OrdinalIgnoreCase));

            if (autoMatchSource)
            {
                var hasArm = SourceHas("arm64") || SourceHas("arm64e");
                var hasX64 = SourceHas("x86_64");
                if (hasX64 && !hasArm)
                {
                    // x86_64-only source: build the wrapper for x86_64 alone. A null primary
                    // would itself resolve to x86_64 and the extra pass would compile it again,
                    // leaving the merger to lipo two identical-arch binaries.
                    primaryArch = "x86_64";
                    extraArchs = new List<string>();
                }
                else if (hasX64)
                {
                    // arm + x86_64 fat source: fold x86_64 in as an extra, but pin the PRIMARY to a
                    // concrete arm arch. A null primary defers to SelectArchitecture, which prefers an
                    // exact "arm64" and otherwise returns the slice's FIRST arch — so an arm64e+x86_64
                    // slice that lists x86_64 first would resolve the primary to x86_64, drop arm64e,
                    // and (via the degrade-on-fold-failure path) ship an x86_64-only wrapper. Prefer
                    // arm64; otherwise the arm64e variant that is present.
                    primaryArch = SourceHas("arm64") ? "arm64" : "arm64e";
                    extraArchs = new List<string> { "x86_64" };
                }
                else
                {
                    // arm-only source (no x86_64): keep the historical null primary — SelectArchitecture
                    // resolves arm64, or arm64e on an arm64e-only slice (its only/first arch).
                    primaryArch = null;
                    extraArchs = new List<string>();
                }
                logger.LogInformation(
                    "--target-architectures auto: source slice '{Slice}' provides [{Available}]; building wrapper for [{Wrapper}].",
                    sourceSliceId,
                    string.Join("+", sourceArchitectures),
                    string.Join("+", new[] { primaryArch ?? "arm64" }.Concat(extraArchs)));
                return true;
            }

            foreach (var arch in requestedArchs)
            {
                if (!SourceHas(arch))
                {
                    primaryArch = null;
                    extraArchs = new List<string>();
                    logger.LogError(
                        "SWIFTBIND052: --target-architectures requested '{Arch}', but source slice '{Slice}' ships only " +
                        "[{Available}]. Refusing to fall back to a narrower wrapper — the source library must provide a " +
                        "'{Arch}' slice for this platform.",
                        arch, sourceSliceId, string.Join("+", sourceArchitectures), arch);
                    return false;
                }
            }

            primaryArch = requestedArchs.Count > 0 ? requestedArchs[0] : null;
            extraArchs = requestedArchs.Count > 1 ? requestedArchs.Skip(1).ToList() : new List<string>();
            return true;
        }

        /// <summary>
        /// Picks the source architectures the <c>auto</c> fat-or-not decision should be based on.
        /// x86_64 only ever ships in the simulator/host slice (there is no Intel device), so when
        /// metadata resolution was pinned to the device slice (<c>--platform-target device</c>) but the
        /// wrapper still covers the simulator family (<c>all</c>/<c>simulator</c>), the device slice's
        /// arm-only arch list would wrongly suppress x86_64. Re-resolve the simulator slice in that case;
        /// fall back to the already-resolved slice when there is no simulator slice (device-only coverage,
        /// where arm-only is correct).
        /// </summary>
        internal static (IReadOnlyList<string> Architectures, string SliceId) ResolveAutoArchBasis(
            XCFrameworkResolution resolution,
            string xcframeworkPath, string outputDirectory,
            XCFrameworkPlatformTarget platformTarget, string wrapperArchNormalized,
            PlatformInfo platformInfo, ILogger logger,
            IReadOnlyList<string>? companionFrameworkPaths = null)
        {
            if (platformTarget == XCFrameworkPlatformTarget.Device && wrapperArchNormalized != "device")
            {
                try
                {
                    var sim = XCFrameworkResolver.Resolve(
                        xcframeworkPath, outputDirectory,
                        XCFrameworkPlatformTarget.Simulator, logger, platformInfo: platformInfo,
                        companionFrameworkPaths: companionFrameworkPaths);
                    return (sim.SupportedArchitectures, sim.LibraryIdentifier);
                }
                catch
                {
                    // No simulator slice — the wrapper covers device only, so the device slice's
                    // (arm-only) arch list is the correct basis.
                }
            }
            return (resolution.SupportedArchitectures, resolution.LibraryIdentifier);
        }

        /// <summary>
        /// Synthetic <c>auto</c> arch basis for Apple-framework direct mode, which has NO source
        /// xcframework to inspect. Apple system frameworks always ship fat where they ship Intel at
        /// all: iOS/tvOS simulator, macOS, and Mac Catalyst slices are arm64+x86_64; iOS/tvOS device
        /// slices are arm64 only (no Intel device target exists).
        ///
        /// Basis MUST reflect what the wrapper xcframework can ship, NOT what the active compile
        /// slice happens to have. The SDK (<c>_AFW_OtherIsFatSim</c> in Sdk.targets) packs the sim
        /// slice as the second wrapper slice even when <c>SwiftPlatformTarget=device</c>, so the
        /// wrapper coverage spans both slices on iOS/tvOS. Feeding the active <c>DeviceSlice</c>
        /// here would return arm-only and cause <see cref="TryDecideWrapperArchitectures"/> to
        /// reject explicit <c>arm64,x86_64</c> with SWIFTBIND052 — even though the SDK would
        /// happily build the fat sim second slice. Mirror the xcframework path's
        /// <see cref="ResolveAutoArchBasis"/> "re-resolve sim" pattern: prefer the simulator slice
        /// when present (its natural arch list IS the wrapper's max arch coverage); fall back to
        /// the device slice for macOS / MacCatalyst (no sim variant, single slice already ships
        /// fat). This keeps <c>auto</c> and explicit <c>arm64,x86_64</c> producing the same fat
        /// wrapper xcframework for a StoreKit / WeatherKit / etc. binding in either sim-first or
        /// device-first SDK configuration.
        /// </summary>
        internal static (IReadOnlyList<string> Architectures, string SliceId) ResolveAppleFrameworkAutoArchBasis(
            PlatformInfo platformInfo)
        {
            var basisSlice = platformInfo.SimulatorSlice ?? platformInfo.DeviceSlice;
            return (GetAppleFrameworkSliceNaturalArchs(basisSlice), basisSlice.SliceId);
        }

        /// <summary>
        /// Arches that can natively be compiled against this single Apple-framework slice. iOS/tvOS
        /// simulator + macOS + MacCatalyst slices ship arm64+x86_64; iOS/tvOS device slices ship
        /// arm64 only (no Intel device target exists). Used to filter wrapper extra-arch compiles
        /// down to what the active slice can actually produce — the M1 contract has the wrapper
        /// coverage span both device + sim, but the GENERATOR only compiles the active platform
        /// target's slice. Extra arches that don't fit (e.g. x86_64 against an iOS/tvOS device
        /// slice) are not lost: the SDK's <c>_AFW_OtherIsFatSim</c> path fat-folds them into the
        /// second wrapper slice. Letting swiftc try anyway leaves a malformed slice dir that
        /// breaks the SDK's downstream <c>xcodebuild -create-xcframework</c> merge.
        /// </summary>
        internal static IReadOnlyList<string> GetAppleFrameworkSliceNaturalArchs(SliceVariant slice) =>
            slice.IsSimulator || !RequiresArmOnlyDevice(slice.Platform)
                ? new[] { "arm64", "x86_64" }
                : new[] { "arm64" };

        private static bool RequiresArmOnlyDevice(ApplePlatform platform) =>
            platform == ApplePlatform.iOS || platform == ApplePlatform.tvOS;

        /// <summary>
        /// Compiles the wrapper for <paramref name="primaryArch"/>, then lipo-folds each
        /// <paramref name="extraArchs"/> wrapper xcframework into it to form one fat build. Shared by the
        /// standalone generation path and <c>--compile-wrapper-only</c> so both honor
        /// <c>--target-architectures</c> identically. The primary pass carries the device slice (no Intel
        /// counterpart); the merger keeps such single-arch slices as-is. Returns the primary result, whose
        /// <c>XCFrameworkPath</c> now points at the merged fat build.
        /// </summary>
        internal static SwiftWrapperCompilationResult? CompileWrapperForArchitectures(
            string? primaryArch,
            IReadOnlyList<string> extraArchs,
            Func<string?, SwiftWrapperCompilationResult?> compileForArch,
            ILogger logger,
            out IReadOnlyList<string> unmergedExtraArchs)
        {
            var compilationResult = compileForArch(primaryArch);

            // Extra architectures that the caller asked us to fold in but that did NOT make it into the
            // final fat build — either because their per-arch compile produced nothing (soft-skip) or a
            // compile/lipo throw aborted the fold. This is reported as a fact, not a verdict: the caller
            // decides whether an undelivered extra is a fatal contract violation (explicit --target-architectures)
            // or a tolerable best-effort degrade (auto-matched archs / additive bridge slices). Stays empty
            // unless we actually entered the fold, so a null/failed primary (already fatal on its own) and the
            // no-extras case never masquerade as a coverage shortfall.
            var unmerged = new List<string>();
            var merged = new List<string>();

            var wrapperXcfwPath = compilationResult?.XCFrameworkPath;
            if (extraArchs.Count > 0 && !string.IsNullOrEmpty(wrapperXcfwPath) && Directory.Exists(wrapperXcfwPath))
            {
                var primaryAside = wrapperXcfwPath + ".primary";
                if (Directory.Exists(primaryAside)) Directory.Delete(primaryAside, true);
                Directory.Move(wrapperXcfwPath, primaryAside);

                try
                {
                    foreach (var arch in extraArchs)
                    {
                        var extraResult = compileForArch(arch);
                        var extraPath = extraResult?.XCFrameworkPath;
                        if (string.IsNullOrEmpty(extraPath) || !Directory.Exists(extraPath))
                        {
                            logger.LogWarning("Target arch '{Arch}' produced no wrapper xcframework; skipping its merge.", arch);
                            continue;
                        }
                        var secondaryAside = wrapperXcfwPath + "." + arch;
                        if (Directory.Exists(secondaryAside)) Directory.Delete(secondaryAside, true);
                        Directory.Move(extraPath, secondaryAside);
                        WrapperXCFrameworkMerger.MergeFatSlices(primaryAside, secondaryAside, logger);
                        merged.Add(arch);
                    }

                    if (merged.Count > 0)
                    {
                        logger.LogInformation("Merged wrapper xcframework into a fat build ({Archs}).",
                            string.Join(" + ", new[] { primaryArch ?? "arm64" }.Concat(merged)));
                    }
                }
                catch (Exception ex)
                {
                    // Degrade to the primary-only wrapper rather than propagating. The extra-arch fold
                    // is best-effort: a failed x86_64 compile/lipo must NOT take down the working
                    // primary. We deliberately SWALLOW (not rethrow) so the returned compilationResult
                    // stays non-null — the SDK --compile-wrapper-only path catches a propagated
                    // exception, leaves compilationResult null, and then records
                    // _SwiftBindingHasWrapperXCFramework=False off that null even though the primary is
                    // restored on disk below, dropping the NativeReference for EVERY consumer
                    // (arm64 included). Returning the primary result keeps metadata truthful: the
                    // package ships the primary-arch wrapper, just not the fat fold. Degrading here
                    // is NOT the removed wrapper-compile soft-fail: a primary wrapper failure is now
                    // fatal in every mode, and an explicitly requested arch that goes undelivered is
                    // a contract breach (SWIFTBIND056, always an error). Only the `auto` basis is
                    // best-effort, because nothing was promised about the arch set in that mode.
                    logger.LogWarning(ex,
                        "Folding extra architecture(s) [{Archs}] into the wrapper failed; shipping the "
                        + "{Primary}-only wrapper instead. Consumers targeting the dropped arch(es) will "
                        + "not resolve a matching native slice.",
                        string.Join(", ", extraArchs), primaryArch ?? "arm64");
                }
                finally
                {
                    // Always restore the primary back into place. MergeFatSlices is transactional —
                    // it builds the fat result in a staging copy and only swaps it in after the whole
                    // merge succeeds — and each per-arch compile now builds into its own staging tree
                    // and promotes atomically, so a mid-fold throw (a failed extra compile or lipo)
                    // leaves the primary tree byte-for-byte intact at '.primary'.
                    //
                    // Restoration is itself rollback-safe: a stray tree sitting at the canonical path
                    // (an unexpected partial) is cleared FIRST via an atomic rename so the restore can
                    // never throw on a non-empty destination, and if restoration still fails we keep
                    // '.primary' on disk and surface a loud diagnostic rather than silently losing the
                    // working wrapper (which would record HasWrapperXCFramework off a missing tree and
                    // drop the NativeReference for every consumer).
                    if (Directory.Exists(primaryAside))
                    {
                        try
                        {
                            if (Directory.Exists(wrapperXcfwPath))
                            {
                                var quarantine = wrapperXcfwPath + ".foldpartial";
                                if (Directory.Exists(quarantine)) Directory.Delete(quarantine, true);
                                Directory.Move(wrapperXcfwPath, quarantine);
                                try { Directory.Delete(quarantine, true); } catch { /* best-effort */ }
                            }
                            Directory.Move(primaryAside, wrapperXcfwPath);
                        }
                        catch (Exception restoreEx)
                        {
                            logger.LogError(restoreEx,
                                "Failed to restore the primary wrapper xcframework to '{Path}' after the "
                                + "architecture fold. The working primary-arch wrapper is preserved at "
                                + "'{Aside}' — move it back into place to recover.",
                                wrapperXcfwPath, primaryAside);
                        }
                    }
                }

                // Computed only after a real fold attempt: every requested extra that never reached the merged
                // fat build. Order-preserving against the requested list.
                foreach (var arch in extraArchs)
                {
                    if (!merged.Contains(arch)) unmerged.Add(arch);
                }
            }

            unmergedExtraArchs = unmerged;
            return compilationResult;
        }

        internal static int RunCompileWrapperOnly(
            string xcframeworkPath, string outputDirectory,
            string? platformStr, string? platformTargetStr,
            string? wrapperArchitectures, string[]? frameworkDependencies,
            ILogger logger, PlatformInfo platformInfo,
            bool skipThunkCompilation = false,
            string? targetArchitectures = null,
            IReadOnlyList<string>? linkFrameworks = null,
            IReadOnlyList<string>? linkLibraries = null,
            string? loweringReceiptPath = null,
            bool routeBridges = false,
            IReadOnlyCollection<string>? forceLoadDependencies = null)
        {
            var wrapperArchNormalized = wrapperArchitectures?.ToLowerInvariant() ?? "simulator";
            if (wrapperArchNormalized != "simulator" && wrapperArchNormalized != "device" && wrapperArchNormalized != "all")
            {
                logger.LogError("Error: Invalid --wrapper-architectures '{Value}'. Valid values: 'simulator', 'device', 'all'.", wrapperArchitectures);
                return 1;
            }

            // A receipt describes one compiled wrapper. Remove the previous one before anything else, so
            // a compile that fails or is interrupted from here on leaves no receipt of an earlier wrapper.
            if (loweringReceiptPath != null)
            {
                try
                {
                    SwiftWrapperLoweringEvidence.Discard(loweringReceiptPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogError("Error: the previous lowering receipt '{Path}' could not be removed: {Message}", loweringReceiptPath, ex.Message);
                    return 1;
                }
            }

            // CPU target arch(es) — distinct from the slice TYPE in wrapperArchitectures.
            //   "auto"      => match the source slice's arch coverage: a fat wrapper iff the
            //                  source is fat, arm64-only otherwise. The SDK passes this so a
            //                  single runtimes/<rid>/native/ tree serves both Apple Silicon and
            //                  Intel/Rosetta without breaking the very common arm64-only source.
            //   explicit X  => compile exactly those and fail loud (SWIFTBIND052) if the source
            //                  lacks one — never silently narrow the wrapper.
            //   empty/unset => historical single-pass arm64-preference (no merge).
            // Decided into primaryArch + extraArchs once the source slice is resolved, below.
            var autoMatchSource = string.Equals(targetArchitectures?.Trim(), "auto", StringComparison.OrdinalIgnoreCase);
            List<string> requestedArchs;
            if (autoMatchSource)
            {
                requestedArchs = new List<string>(); // resolved from the source slice below
            }
            else
            {
                var parsed = ParseTargetArchitectures(targetArchitectures, logger);
                if (parsed == null)
                    return 1; // invalid arch token already logged
                requestedArchs = parsed;
            }

            var platformTarget = XCFrameworkPlatformTarget.Simulator;
            switch (platformTargetStr?.ToLowerInvariant())
            {
                case "simulator":
                case null:
                    platformTarget = XCFrameworkPlatformTarget.Simulator;
                    break;
                case "device":
                    platformTarget = XCFrameworkPlatformTarget.Device;
                    break;
                default:
                    logger.LogError("Error: Invalid --platform-target '{Value}'.", platformTargetStr);
                    return 1;
            }

            // Resolve xcframework to get module name and search paths
            XCFrameworkResolution resolution;
            try
            {
                resolution = XCFrameworkResolver.Resolve(
                    xcframeworkPath, outputDirectory, platformTarget, logger, platformInfo: platformInfo,
                    companionFrameworkPaths: frameworkDependencies);
            }
            catch (Exception ex)
            {
                logger.LogError("Error resolving xcframework: {Message}", ex.Message);
                return 1;
            }

            var moduleName = resolution.ModuleName;

            // The module's lowering receipt is read from the IR of the wrapper each compile pass builds.
            // A relink with the bridges replaces it with a verification of the passes against that receipt.
            var loweringPlatform = BindingsGeneratorCommand.LoweringPlatform(platformInfo);
            SwiftWrapperLoweringEvidence? lowering = null;
            string? loweringNotCollected = null;
            if (loweringReceiptPath != null)
            {
                lowering = SwiftWrapperLoweringEvidence.Begin(
                    loweringReceiptPath, outputDirectory, moduleName, loweringPlatform, logger, out loweringNotCollected);
            }

            // Decide the wrapper's CPU arch passes from the SOURCE slice. x86_64 lives only in the
            // simulator/macOS slice (there is no Intel device); ResolveAutoArchBasis re-resolves the
            // simulator slice when --platform-target pinned the resolution to the device slice, so a
            // fat sim slice is still detected for both the auto fold and explicit-arch validation.
            var (autoBasisArchs, autoBasisSliceId) = ResolveAutoArchBasis(
                resolution, xcframeworkPath, outputDirectory, platformTarget, wrapperArchNormalized,
                platformInfo, logger, companionFrameworkPaths: frameworkDependencies);
            if (!TryDecideWrapperArchitectures(
                    autoMatchSource, requestedArchs, autoBasisArchs,
                    autoBasisSliceId, logger, out var primaryArch, out var extraArchs))
            {
                return 1; // explicit arch missing from source — already logged (SWIFTBIND052)
            }

            // Resolve framework dependency search paths
            List<FrameworkDependencyInfo>? resolvedDeps = null;
            if (frameworkDependencies != null && frameworkDependencies.Length > 0)
            {
                resolvedDeps = ResolveFrameworkDependencies(
                    frameworkDependencies, resolution, xcframeworkPath,
                    wrapperArchNormalized, platformTarget, logger, platformInfo: platformInfo);
                if (resolvedDeps == null)
                    return 1;
            }

            var simDepPaths = resolvedDeps?
                .Where(d => d.SimulatorFrameworkSearchPath != null)
                .Select(d => d.SimulatorFrameworkSearchPath!)
                .ToList();
            var deviceDepPaths = resolvedDeps?
                .Where(d => d.DeviceFrameworkSearchPath != null)
                .Select(d => d.DeviceFrameworkSearchPath!)
                .ToList();

            // Gap (a): mirror ABI extraction's co-located sibling auto-detection on the wrapper
            // compile, so a companion xcframework dropped next to the source resolves its module
            // for swiftc just as it already does for ABI generation. Explicit --framework-dependency
            // paths keep priority; siblings are merged in.
            simDepPaths = XCFrameworkResolver.MergeWrapperDependencySearchPaths(
                simDepPaths, xcframeworkPath, XCFrameworkPlatformTarget.Simulator, logger, platformInfo);
            deviceDepPaths = XCFrameworkResolver.MergeWrapperDependencySearchPaths(
                deviceDepPaths, xcframeworkPath, XCFrameworkPlatformTarget.Device, logger, platformInfo);

            // Load wrapper compilation context saved by the generation pass
            var (internalTypeNames, moduleNameForCollision, nestedTypesInCollidingClass, depModuleCollisions) =
                LoadWrapperContext(outputDirectory, logger);

            // The generation pass (--skip-wrapper-compilation) is invoked without
            // --framework-dependency, so DepModuleCollisionDetector cannot run there and
            // wrapper-context.json carries empty lists. Re-run detection here using the
            // resolvedDeps available in wrapper-only mode so dep-module/type collisions
            // (e.g., SessionFetcher class colliding with module SessionFetcher) are
            // patched before swiftc imports them. A reused output directory may carry a
            // stale wrapper-context.json from a prior generation with different deps; drop
            // any stored entries that don't match a currently resolved dep module.
            if (resolvedDeps != null && resolvedDeps.Count > 0)
            {
                var resolvedDepModuleNames = new HashSet<string>(
                    resolvedDeps.Select(d => d.ModuleName));
                var simList = depModuleCollisions.Simulator
                    .Where(n => resolvedDepModuleNames.Contains(n))
                    .ToList();
                var deviceList = depModuleCollisions.Device
                    .Where(n => resolvedDepModuleNames.Contains(n))
                    .ToList();
                var detected = DepModuleCollisionDetector.DetectPerSlice(resolvedDeps, platformInfo, logger);
                if (detected.Simulator.Count > 0)
                {
                    var merged = new HashSet<string>(simList);
                    merged.UnionWith(detected.Simulator);
                    simList = merged.ToList();
                }
                if (detected.Device.Count > 0)
                {
                    var merged = new HashSet<string>(deviceList);
                    merged.UnionWith(detected.Device);
                    deviceList = merged.ToList();
                }
                depModuleCollisions = new DepModuleCollisionDetector.SlicedCollisionResult(simList, deviceList);
            }
            else
            {
                // No resolved deps in this invocation — clear any stored list rather than
                // pass through obsolete patch targets from an earlier generation.
                depModuleCollisions = new DepModuleCollisionDetector.SlicedCollisionResult(
                    Array.Empty<string>(), Array.Empty<string>());
            }

            // Compiles the wrapper for ONE requested CPU arch (null = historical preference).
            // Re-resolves per arch so the right per-arch .swiftinterface/abi is used; the merged
            // source slice (e.g. fat macos-arm64_x86_64) shares one framework search path, so
            // re-resolution is cheap and arch-correct. Always writes the wrapper xcframework to
            // its fixed path inside outputDirectory.
            SwiftWrapperCompilationResult? CompileForArch(string? requestedArch)
            {
                var loweringPass = lowering?.BeginPass(requestedArch);
                if (wrapperArchNormalized == "all")
                {
                    var (simResolution, deviceResolution) = XCFrameworkResolver.ResolveAll(
                        xcframeworkPath, outputDirectory, logger, platformInfo: platformInfo,
                        requestedArchitecture: requestedArch,
                        companionFrameworkPaths: frameworkDependencies);

                    return SwiftWrapperCompiler.CompileAll(
                        outputDirectory, moduleName,
                        simResolution, deviceResolution, logger,
                        internalTypeNames: internalTypeNames,
                        simAdditionalSearchPaths: simDepPaths,
                        deviceAdditionalSearchPaths: deviceDepPaths,
                        skipThunkCompilation: skipThunkCompilation,
                        platformInfo: platformInfo,
                        moduleNameForCollision: moduleNameForCollision,
                        nestedTypesInCollidingClass: nestedTypesInCollidingClass,
                        swiftInterfacePath: simResolution.SwiftInterfacePath,
                        depModuleNamesForCollisionSimulator: depModuleCollisions.Simulator,
                        depModuleNamesForCollisionDevice: depModuleCollisions.Device,
                        linkFrameworks: linkFrameworks,
                        linkLibraries: linkLibraries,
                        forceLoadDependencies: forceLoadDependencies,
                        lowering: loweringPass);
                }
                else if (wrapperArchNormalized == "device")
                {
                    var deviceResolution = XCFrameworkResolver.Resolve(
                        xcframeworkPath, outputDirectory,
                        XCFrameworkPlatformTarget.Device, logger, platformInfo: platformInfo,
                        requestedArchitecture: requestedArch,
                        companionFrameworkPaths: frameworkDependencies);

                    return SwiftWrapperCompiler.CompileSlice(
                        outputDirectory, moduleName,
                        deviceResolution.FrameworkSearchPath,
                        deviceResolution.DylibPath,
                        "device", "iphoneos", logger,
                        internalTypeNames: internalTypeNames,
                        additionalFrameworkSearchPaths: deviceDepPaths,
                        platformInfo: platformInfo,
                        moduleNameForCollision: moduleNameForCollision,
                        nestedTypesInCollidingClass: nestedTypesInCollidingClass,
                        swiftInterfacePath: deviceResolution.SwiftInterfacePath,
                        skipThunkCompilation: skipThunkCompilation,
                        resolvedArchitecture: deviceResolution.SelectedArchitecture,
                        depModuleNamesForCollision: depModuleCollisions.Device,
                        linkFrameworks: linkFrameworks,
                        linkLibraries: linkLibraries,
                        forceLoadDependencies: forceLoadDependencies,
                        lowering: loweringPass);
                }
                else
                {
                    var simResolution = XCFrameworkResolver.Resolve(
                        xcframeworkPath, outputDirectory,
                        platformTarget, logger, platformInfo: platformInfo,
                        requestedArchitecture: requestedArch,
                        companionFrameworkPaths: frameworkDependencies);

                    return SwiftWrapperCompiler.Compile(
                        outputDirectory, moduleName,
                        simResolution.FrameworkSearchPath, simResolution.DylibPath, logger,
                        internalTypeNames: internalTypeNames,
                        additionalFrameworkSearchPaths: simDepPaths,
                        platformInfo: platformInfo,
                        moduleNameForCollision: moduleNameForCollision,
                        nestedTypesInCollidingClass: nestedTypesInCollidingClass,
                        swiftInterfacePath: simResolution.SwiftInterfacePath,
                        skipThunkCompilation: skipThunkCompilation,
                        resolvedArchitecture: simResolution.SelectedArchitecture,
                        depModuleNamesForCollision: depModuleCollisions.Simulator,
                        linkFrameworks: linkFrameworks,
                        linkLibraries: linkLibraries,
                        forceLoadDependencies: forceLoadDependencies,
                        lowering: loweringPass);
                }
            }

            // Compile the wrapper using existing .swift files in the output directory.
            SwiftWrapperCompilationResult? compilationResult = null;
            Exception? compilationException = null;
            IReadOnlyList<string> unmergedExtraArchs = Array.Empty<string>();

            try
            {
                compilationResult = CompileWrapperForArchitectures(
                    primaryArch, extraArchs, CompileForArch, logger, out unmergedExtraArchs);
            }
            catch (Exception ex)
            {
                compilationException = ex;
            }

            // An explicit --target-architectures list is a contract: an extra arch the fold failed to
            // deliver must fail the build, not silently degrade to a narrower wrapper. Auto-matched
            // archs (autoMatchSource) stay best-effort, so their undelivered extras are not contractual.
            var contractualUnmet = autoMatchSource
                ? (IReadOnlyList<string>)Array.Empty<string>()
                : unmergedExtraArchs;

            var outcome = WrapperBuildOutcome.From(
                compilationResult, compilationException, contractualUnmet);
            outcome.LogTo(logger);

            IReadOnlyList<CoGatedMember> coGated = Array.Empty<CoGatedMember>();
            string? reconciliationFailure = null;
            if (outcome.StrippedSymbols.Count > 0)
            {
                try
                {
                    coGated = StrippedSymbolCSharpReconciler.ProcessDirectory(
                        outputDirectory, outcome.StrippedSymbols, logger);
                }
                catch (StrippedSymbolReconciliationException ex)
                {
                    logger.LogError("{Message}", ex.Message);
                    reconciliationFailure = ex.Message;
                }
                if (coGated.Count > 0)
                    logger.LogInformation("Suppressed {Count} C# member(s) targeting stripped wrapper symbols.", coGated.Count);
            }

            // Record the wrapper phase in the binding artifact manifest. Standalone-CLI
            // invocations land in ReadModifyWrite's missing-manifest path and produce a
            // Partial manifest (no Generation section).
            BindingArtifactManifestStore.ReadModifyWrite(
                outputDirectory,
                moduleName,
                m => m.Wrapper = WrapperSection.From(outcome, coGated, reconciliationFailure),
                logger,
                partialReasonWhenNew: "Wrapper compile invoked standalone (compile-wrapper-only); generation phase did not run in this output directory.");

            // Update binding-metadata.props with wrapper compilation result.
            //
            // A reconciliation failure reports the wrapper as unusable even though it is on disk.
            // The SDK invokes this path through an Exec with ContinueOnError, so the exit code
            // below is downgraded to an MSBuild warning; the wrapper-presence flag is what the
            // SWIFTBIND051 gate actually reads. Recording the wrapper as present here would let a
            // binding whose C# still calls a stripped symbol sail through that gate.
            var hasWrapperXcfw = reconciliationFailure == null
                && compilationResult?.XCFrameworkPath != null
                && Directory.Exists(compilationResult.XCFrameworkPath);
            var wrapperModuleName = $"{moduleName}SwiftBindings";

            // The receipt is written only for a wrapper the build will ship, once that wrapper is complete
            // on disk. A build interrupted before this point has already removed the previous receipt;
            // one interrupted after it leaves a receipt of the wrapper that is on disk.
            var routingFailed = false;
            string? unroutedCause = null;
            if (hasWrapperXcfw && outcome.ExitCode == 0)
            {
                routingFailed = !CommitReceiptAndRouteBridges(
                    new WrapperRoutingRequest(
                        outputDirectory, moduleName, routeBridges, lowering, loweringReceiptPath, loweringPlatform,
                        outcome, unmergedExtraArchs,
                        verification =>
                        {
                            lowering = verification;
                            SwiftWrapperCompilationResult? relinked = null;
                            Exception? relinkException = null;
                            IReadOnlyList<string> relinkUnmerged = Array.Empty<string>();
                            try
                            {
                                relinked = CompileWrapperForArchitectures(primaryArch, extraArchs, CompileForArch, logger, out relinkUnmerged);
                            }
                            catch (Exception ex)
                            {
                                relinkException = ex;
                            }
                            return new WrapperRecompile(relinked, relinkException, relinkUnmerged,
                                autoMatchSource ? Array.Empty<string>() : relinkUnmerged);
                        },
                        () => XCFrameworkMetadataExtractor.UpdateMetadataPropsWrapperStatus(
                            outputDirectory, false, wrapperModuleName, 0, logger, contractualUnmet),
                        loweringNotCollected),
                    ref compilationResult, logger, out unroutedCause);
                hasWrapperXcfw = !routingFailed
                    && compilationResult?.XCFrameworkPath != null
                    && Directory.Exists(compilationResult.XCFrameworkPath);
            }

            XCFrameworkMetadataExtractor.UpdateMetadataPropsWrapperStatus(
                outputDirectory, hasWrapperXcfw, wrapperModuleName,
                compilationResult?.SliceCount ?? 0, logger, contractualUnmet, unroutedCause);

            return reconciliationFailure != null || routingFailed || unroutedCause != null ? 1 : outcome.ExitCode;
        }

        /// <summary>
        /// Why a build that was asked to route its bridges wrote no receipt, when the module still has
        /// imports a receipt could route (a guard sidecar transition still <c>pending</c>); null when
        /// routing was not asked for, nothing is pending, or the selected compiler is not a qualified
        /// family (no receipt of it could authorize a bridge, so nothing was routable). Logs the error.
        /// </summary>
        internal static string? UnroutedBridgesCause(WrapperRoutingRequest request, ILogger logger, Func<string?>? compilerProbe = null)
        {
            if (!request.RouteBridges || request.ReceiptPath is null)
                return null;
            var pending = PendingRoutableMembers(request.OutputDirectory, request.ModuleName);
            if (pending.Count == 0)
                return null;
            var compiler = request.Lowering?.Compiler ?? (compilerProbe ?? SwiftToolchainProbe.Compiler)();
            if (!string.IsNullOrWhiteSpace(compiler) && !SwiftLoweringQualification.IsQualified(compiler))
                return null;
            string why;
            if (request.Lowering is null)
                why = request.NotCollectedReason ?? (string.IsNullOrWhiteSpace(compiler)
                    ? "the selected Swift compiler could not be identified (xcrun swiftc --version)"
                    : "no lowering evidence was collected");
            else
                why = request.Lowering.Receipt(request.UnmergedExtraArchs, out var notWritten) is null
                    ? notWritten ?? "the receipt could not be built"
                    : $"the receipt could not be written to {request.ReceiptPath}";
            logger.LogError(
                "{Code}: {Module}: {Count} member(s) the wrapper compile was asked to route through native bridges stay guarded ({Members}), " +
                "because no lowering receipt was written: {Why}. They would refuse with SwiftTransitionUnsupportedException on Mono and the " +
                "CoreCLR interpreter. Fix the cause and rebuild, or set SwiftRouteBridges to false to ship them guarded.",
                UnroutedBridgesCode, request.ModuleName, pending.Count, string.Join(", ", pending.Take(5)) + (pending.Count > 5 ? ", ..." : ""), why);
            return why;
        }

        /// <summary>
        /// The members of <paramref name="moduleName"/>'s guard sidecars every transition of which a
        /// receipt could still route (<see cref="SwiftTransitionGuardTransition.Pending"/>).
        /// </summary>
        internal static IReadOnlyList<string> PendingRoutableMembers(string outputDirectory, string moduleName)
        {
            var members = new List<string>();
            if (!Directory.Exists(outputDirectory))
                return members;
            foreach (var path in Directory.GetFiles(outputDirectory, SwiftTransitionGuardDocument.FilePattern).Order(StringComparer.Ordinal))
            {
                SwiftTransitionGuardDocument document;
                try
                {
                    document = SwiftTransitionGuardDocument.Parse(File.ReadAllText(path), path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
                {
                    continue;
                }
                if (!string.Equals(document.Module, moduleName, StringComparison.Ordinal))
                    continue;
                var transitions = document.Transitions.ToDictionary(t => t.Name, StringComparer.Ordinal);
                foreach (var site in document.GuardedMembers())
                {
                    var reached = site.Transitions.Select(n => transitions.GetValueOrDefault(n)).Where(t => t is { Facts: not 0 }).ToList();
                    if (reached.Count > 0 && reached.All(t => t!.Pending))
                        members.Add(site.Display);
                }
            }
            return members;
        }

        /// <summary>A wrapper compiled again for its bridges: the result, its failure, and the architectures it did not fold.</summary>
        internal readonly record struct WrapperRecompile(
            SwiftWrapperCompilationResult? Result, Exception? Error,
            IReadOnlyList<string> Unmerged, IReadOnlyList<string> ContractualUnmet);

        /// <summary>
        /// What <see cref="CommitReceiptAndRouteBridges"/> needs of a wrapper build that succeeded:
        /// the collection its compile passes fed (null when none was collected) and where its receipt
        /// goes, the build's outcome, and how to compile the same wrapper again, every pass fed the
        /// verification it is given, once its bridges are written. <paramref name="BeforeRelink"/>
        /// withdraws whatever records the wrapper as present before it is set aside.
        /// </summary>
        internal sealed record WrapperRoutingRequest(
            string OutputDirectory,
            string ModuleName,
            bool RouteBridges,
            SwiftWrapperLoweringEvidence? Lowering,
            string? ReceiptPath,
            string LoweringPlatform,
            WrapperBuildOutcome Outcome,
            IReadOnlyList<string> UnmergedExtraArchs,
            Func<SwiftWrapperLoweringEvidence, WrapperRecompile> Recompile,
            Action BeforeRelink,
            string? NotCollectedReason = null);

        /// <summary>
        /// The code of a build that was asked to route its bridges but wrote no lowering receipt while
        /// the module still has imports a receipt could route: those imports would ship guarded with no
        /// error, so the build fails and names why no receipt was written.
        /// </summary>
        internal const string UnroutedBridgesCode = "SWIFTBIND134";

        /// <summary>
        /// Commits the lowering receipt of a wrapper the build ships, then routes what that receipt
        /// authorizes through bridges, relinking the wrapper with them and verifying every slice of the
        /// relink against the receipt, or withdraws an earlier routing that is no longer asked for. The
        /// <c>--compile-wrapper-only</c> path and the Apple-framework generation path both finish here, so
        /// their receipts and routing follow one set of evidence rules. Call it only for a wrapper that
        /// compiled and is on disk. <paramref name="compilationResult"/> becomes the relinked wrapper,
        /// or null when the first wrapper could not be put back. Returns false when routing failed.
        /// </summary>
        /// <param name="unroutedCause">
        /// Set when routing was asked for, no receipt was written, and the module still has imports a
        /// receipt could route (<see cref="UnroutedBridgesCause"/>): why no receipt was written. The
        /// wrapper itself is sound; the caller fails the build with <see cref="UnroutedBridgesCode"/>.
        /// </param>
        internal static bool CommitReceiptAndRouteBridges(
            WrapperRoutingRequest request, ref SwiftWrapperCompilationResult? compilationResult, ILogger logger,
            out string? unroutedCause)
        {
            unroutedCause = null;
            var current = compilationResult;
            var wrapperModuleName = $"{request.ModuleName}SwiftBindings";
            SwiftLoweringEvidence? receipt = null;
            if (request.Lowering != null && request.ReceiptPath != null
                && request.Lowering.Commit(request.ReceiptPath, request.UnmergedExtraArchs, logger))
            {
                receipt = request.Lowering.Receipt(request.UnmergedExtraArchs, out _);
            }

            var routingFailed = false;
            if (SwiftBridgeFinalizer.Applies(request.OutputDirectory, request.RouteBridges))
            {
                var finalization = SwiftBridgeFinalizer.Finalize(
                    new SwiftBridgeFinalizer.Request(
                        request.OutputDirectory, request.ModuleName, wrapperModuleName, request.RouteBridges, receipt,
                        scope =>
                        {
                            var expectation = SwiftToolchainProbe.Expect(scope, out var why);
                            return (expectation, why);
                        }),
                    RelinkWithBridges,
                    request.BeforeRelink,
                    logger);
                routingFailed = finalization == SwiftBridgeFinalizer.Outcome.Failed;
                // The binding report describes the final C#: re-settle it over what routing wrote.
                if (finalization is SwiftBridgeFinalizer.Outcome.Rewritten or SwiftBridgeFinalizer.Outcome.Relinked or SwiftBridgeFinalizer.Outcome.Withdrawn
                    && BindingArtifactManifestStore.TryRead(request.OutputDirectory) is not null)
                    BindingArtifactManifestStore.ReadModifyWrite(request.OutputDirectory, request.ModuleName, _ => { }, logger);
            }
            compilationResult = current;
            if (!routingFailed && receipt is null)
                unroutedCause = UnroutedBridgesCause(request, logger);
            return !routingFailed;

            // Compiles the wrapper again, now with its bridges, verifying every slice against the receipt
            // the first compile collected; on any difference the first compile's wrapper is put back.
            SwiftBridgeFinalizer.RelinkFailure? RelinkWithBridges(SwiftLoweringReceipt expected)
            {
                var wrapperPath = current!.XCFrameworkPath!;
                var setAside = wrapperPath + ".routing-backup";
                try
                {
                    if (Directory.Exists(setAside))
                        Directory.Delete(setAside, true);
                    Directory.Move(wrapperPath, setAside);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return new SwiftBridgeFinalizer.RelinkFailure($"the wrapper could not be set aside: {ex.Message}");
                }

                var verification = SwiftWrapperLoweringEvidence.ForVerification(expected, request.LoweringPlatform);
                var relink = request.Recompile(verification);
                var relinkOutcome = WrapperBuildOutcome.From(relink.Result, relink.Error, relink.ContractualUnmet);

                string? why = null;
                var cause = SwiftBridgeWithdrawalCause.RelinkFailed;
                if (relinkOutcome.ExitCode != 0 || relink.Result?.XCFrameworkPath is null || !Directory.Exists(relink.Result.XCFrameworkPath))
                    why = $"the relink failed{(relink.Error is null ? "" : ": " + relink.Error.Message)}";
                // A relinked wrapper that contradicts the receipt is named as such before any other
                // difference, so the withdrawal records the cause that is never accepted.
                else if (verification.Receipt(relink.Unmerged, out var unverified) is not { } verified)
                    (why, cause) = ($"the relinked wrapper is not the one the receipt describes: {unverified}", SwiftBridgeWithdrawalCause.ReceiptMismatch);
                else if (!verified.Receipts.Single().Slices.Keys.SequenceEqual(expected.Slices.Keys, StringComparer.Ordinal))
                    (why, cause) = ($"the relinked wrapper ships [{string.Join(", ", verified.Receipts.Single().Slices.Keys)}], the receipt describes [{string.Join(", ", expected.Slices.Keys)}]",
                        SwiftBridgeWithdrawalCause.ReceiptMismatch);
                else if (!relink.Unmerged.SequenceEqual(request.UnmergedExtraArchs, StringComparer.Ordinal))
                    why = $"the relink folded other architectures (unmerged [{string.Join(", ", relink.Unmerged)}], first compile [{string.Join(", ", request.UnmergedExtraArchs)}])";
                else if (!relinkOutcome.StrippedSymbols.SetEquals(request.Outcome.StrippedSymbols))
                    why = "the relink stripped other wrapper symbols than the first compile";
                else if (Environment.GetEnvironmentVariable(SwiftBridgeFinalizer.ForceRollbackVariable) == "1")
                    why = $"{SwiftBridgeFinalizer.ForceRollbackVariable} refused a relink that verified";

                try
                {
                    if (why is null)
                    {
                        current = relink.Result;
                        Directory.Delete(setAside, true);
                        return null;
                    }
                    if (Directory.Exists(wrapperPath))
                        Directory.Delete(wrapperPath, true);
                    Directory.Move(setAside, wrapperPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (why is null)
                    {
                        // The relinked wrapper is in place; only its predecessor was left behind.
                        logger.LogDebug("The wrapper set aside for the relink could not be removed: {Message}", ex.Message);
                        return null;
                    }
                    logger.LogError("The wrapper the receipt describes could not be put back from {SetAside}: {Message}", setAside, ex.Message);
                    current = null;
                }
                return new SwiftBridgeFinalizer.RelinkFailure(why!, cause);
            }
        }

        /// <summary>
        /// Compile-bridge-only mode: resolves xcframework, collects *.SwiftUIBridge.swift files,
        /// compiles to {Module}Bridge.xcframework, and updates binding-metadata.props.
        /// </summary>
        internal static int RunCompileBridgeOnly(
            string xcframeworkPath, string outputDirectory,
            string? platformStr, string? platformTargetStr,
            string? wrapperArchitectures, string[]? frameworkDependencies,
            ILogger logger, PlatformInfo platformInfo,
            string? targetArchitectures = null,
            IReadOnlyList<string>? linkFrameworks = null,
            IReadOnlyList<string>? linkLibraries = null)
        {
            var wrapperArchNormalized = wrapperArchitectures?.ToLowerInvariant() ?? "simulator";
            if (wrapperArchNormalized != "simulator" && wrapperArchNormalized != "device" && wrapperArchNormalized != "all")
            {
                logger.LogError("Error: Invalid --wrapper-architectures '{Value}'. Valid values: 'simulator', 'device', 'all'.", wrapperArchitectures);
                return 1;
            }

            // CPU target arch(es) for the bridge — mirrors the wrapper's --target-architectures so the
            // {Module}Bridge.xcframework is fat (arm64 + x86_64) exactly when the wrapper is. A bridge
            // shipped arm64-only re-introduces the same Rosetta/x64-sim DllNotFound the wrapper fat-fold
            // fixes, because the SwiftUI bridge views P/Invoke into their own native slice. Decided into
            // primaryArch + extraArchs once the source slice is resolved, below.
            var autoMatchSource = string.Equals(targetArchitectures?.Trim(), "auto", StringComparison.OrdinalIgnoreCase);
            List<string> requestedArchs;
            if (autoMatchSource)
            {
                requestedArchs = new List<string>(); // resolved from the source slice below
            }
            else
            {
                var parsed = ParseTargetArchitectures(targetArchitectures, logger);
                if (parsed == null)
                    return 1; // invalid arch token already logged
                requestedArchs = parsed;
            }

            var platformTarget = XCFrameworkPlatformTarget.Simulator;
            switch (platformTargetStr?.ToLowerInvariant())
            {
                case "simulator":
                case null:
                    platformTarget = XCFrameworkPlatformTarget.Simulator;
                    break;
                case "device":
                    platformTarget = XCFrameworkPlatformTarget.Device;
                    break;
                default:
                    logger.LogError("Error: Invalid --platform-target '{Value}'.", platformTargetStr);
                    return 1;
            }

            // Resolve xcframework to get module name and search paths
            XCFrameworkResolution resolution;
            try
            {
                resolution = XCFrameworkResolver.Resolve(
                    xcframeworkPath, outputDirectory, platformTarget, logger, platformInfo: platformInfo,
                    companionFrameworkPaths: frameworkDependencies);
            }
            catch (Exception ex)
            {
                logger.LogError("Error resolving xcframework: {Message}", ex.Message);
                return 1;
            }

            var moduleName = resolution.ModuleName;

            // Decide the bridge's CPU arch passes from the SOURCE slice (same basis as the wrapper):
            // x86_64 lives only in the simulator/macOS slice, so ResolveAutoArchBasis re-resolves the
            // simulator slice even when --platform-target pinned the resolution to the device slice.
            var (autoBasisArchs, autoBasisSliceId) = ResolveAutoArchBasis(
                resolution, xcframeworkPath, outputDirectory, platformTarget, wrapperArchNormalized,
                platformInfo, logger);
            if (!TryDecideWrapperArchitectures(
                    autoMatchSource, requestedArchs, autoBasisArchs,
                    autoBasisSliceId, logger, out var primaryArch, out var extraArchs))
            {
                return 1; // explicit arch missing from source — already logged (SWIFTBIND052)
            }

            // Check for bridge files first
            var bridgeFiles = SwiftWrapperCompiler.CollectBridgeSwiftFiles(outputDirectory);
            if (bridgeFiles.Count == 0)
            {
                logger.LogInformation("No SwiftUI bridge files found — skipping bridge compilation.");
                BindingArtifactManifestStore.ReadModifyWrite(
                    outputDirectory,
                    moduleName,
                    m => m.Bridge = new BridgeSection
                    {
                        Status = PhaseStatus.NoOp,
                        BridgeCompiled = false,
                        Message = "No SwiftUI bridge files found — bridge compilation skipped.",
                    },
                    logger,
                    partialReasonWhenNew: "Bridge compile invoked standalone (compile-bridge-only); generation phase did not run in this output directory.");
                return 0;
            }

            // Resolve framework dependency search paths.
            // Unlike wrapper compilation, bridge tolerates resolution failures — some
            // passed dependencies may be wrapper xcframeworks (from GetSwiftFrameworkSearchPaths)
            // that lack .swiftmodule and can't be fully resolved. Skip those gracefully.
            List<FrameworkDependencyInfo>? resolvedDeps = null;
            if (frameworkDependencies != null && frameworkDependencies.Length > 0)
            {
                var resolvableDeps = SelectBridgeLinkDependencies(frameworkDependencies, logger);

                if (resolvableDeps.Count > 0)
                {
                    resolvedDeps = ResolveFrameworkDependencies(
                        resolvableDeps.ToArray(), resolution, xcframeworkPath,
                        wrapperArchNormalized, platformTarget, logger, platformInfo: platformInfo);
                    // Don't fail on resolution errors — bridge compilation is best-effort
                    if (resolvedDeps == null)
                        resolvedDeps = new List<FrameworkDependencyInfo>();
                }
            }

            var simDepPaths = resolvedDeps?
                .Where(d => d.SimulatorFrameworkSearchPath != null)
                .Select(d => d.SimulatorFrameworkSearchPath!)
                .ToList();
            var deviceDepPaths = resolvedDeps?
                .Where(d => d.DeviceFrameworkSearchPath != null)
                .Select(d => d.DeviceFrameworkSearchPath!)
                .ToList();

            // Compiles the bridge for ONE requested CPU arch (null = historical preference). Re-resolves
            // per arch so each pass uses the matching slice; CompileWrapperForArchitectures then lipo-folds
            // the extra-arch builds into one fat {Module}Bridge.xcframework — the same fan-out the wrapper
            // uses in RunCompileWrapperOnly's CompileForArch.
            SwiftWrapperCompilationResult? CompileBridgeForArch(string? requestedArch)
            {
                if (wrapperArchNormalized == "all")
                {
                    var (simResolution, deviceResolution) = XCFrameworkResolver.ResolveAll(
                        xcframeworkPath, outputDirectory, logger, platformInfo: platformInfo,
                        requestedArchitecture: requestedArch);

                    return SwiftWrapperCompiler.CompileBridgeAll(
                        outputDirectory, moduleName,
                        simResolution, deviceResolution, logger,
                        simAdditionalSearchPaths: simDepPaths,
                        deviceAdditionalSearchPaths: deviceDepPaths,
                        platformInfo: platformInfo,
                        linkFrameworks: linkFrameworks, linkLibraries: linkLibraries);
                }
                else if (wrapperArchNormalized == "device")
                {
                    // Let a device-resolution failure propagate to the outer catch (bridge failure is
                    // non-fatal; the outcome below logs it). Device slices are arm64-only, so this pass
                    // never carries an x86_64 extra-arch fold.
                    var deviceResolution = XCFrameworkResolver.Resolve(
                        xcframeworkPath, outputDirectory,
                        XCFrameworkPlatformTarget.Device, logger, platformInfo: platformInfo,
                        requestedArchitecture: requestedArch);

                    return SwiftWrapperCompiler.CompileBridgeSlice(
                        outputDirectory, moduleName,
                        deviceResolution.FrameworkSearchPath,
                        deviceResolution.DylibPath,
                        platformInfo.DeviceSlice.WithArchitecture(deviceResolution.SelectedArchitecture),
                        logger, additionalFrameworkSearchPaths: deviceDepPaths,
                        linkFrameworks: linkFrameworks, linkLibraries: linkLibraries);
                }
                else
                {
                    var simResolution = XCFrameworkResolver.Resolve(
                        xcframeworkPath, outputDirectory,
                        platformTarget, logger, platformInfo: platformInfo,
                        requestedArchitecture: requestedArch);

                    return SwiftWrapperCompiler.CompileBridge(
                        outputDirectory, moduleName,
                        simResolution.FrameworkSearchPath, simResolution.DylibPath, logger,
                        additionalFrameworkSearchPaths: simDepPaths,
                        platformInfo: platformInfo,
                        resolvedArchitecture: simResolution.SelectedArchitecture,
                        linkFrameworks: linkFrameworks, linkLibraries: linkLibraries);
                }
            }

            // Compile bridge
            SwiftWrapperCompilationResult? compilationResult = null;
            Exception? compilationException = null;
            try
            {
                // Bridge slices are additive: an undelivered extra arch is best-effort, never a contract
                // violation, so the unmerged-arch signal is intentionally discarded here.
                compilationResult = CompileWrapperForArchitectures(
                    primaryArch, extraArchs, CompileBridgeForArch, logger, out _);
            }
            catch (Exception ex)
            {
                compilationException = ex;
            }

            // Bridge compilation failure is non-fatal — C# bindings still load,
            // bridge views throw DllNotFoundException at runtime.
            var outcome = BridgeBuildOutcome.From(compilationResult, compilationException);
            outcome.LogTo(logger);

            BindingArtifactManifestStore.ReadModifyWrite(
                outputDirectory,
                moduleName,
                m => m.Bridge = BridgeSection.From(outcome),
                logger,
                partialReasonWhenNew: "Bridge compile invoked standalone (compile-bridge-only); generation phase did not run in this output directory.");

            // Update binding-metadata.props with bridge compilation result
            var bridgeModuleName = $"{moduleName}Bridge";

            XCFrameworkMetadataExtractor.UpdateMetadataPropsBridgeStatus(
                outputDirectory, outcome.BridgeCompiled, bridgeModuleName,
                compilationResult?.SliceCount ?? 0, logger);

            return 0; // Always succeed — bridge failure is non-fatal
        }

        /// <summary>
        /// Determines whether wrapper compilation should proceed based on the resolved
        /// slice type and the requested wrapper architecture scope.
        /// </summary>
        /// <param name="isSimulatorSlice">True when the primary resolution is a simulator slice.</param>
        /// <param name="wrapperArchitectures">Normalized value of --wrapper-architectures (simulator/device/all).</param>
        internal static bool ShouldCompileWrapper(bool isSimulatorSlice, string wrapperArchitectures, PlatformInfo? platformInfo = null)
        {
            // Platforms without simulator variants (macOS, Mac Catalyst) should always compile
            // with device slice when wrapperArchitectures is "simulator" (the default).
            if (platformInfo != null && !platformInfo.HasSimulatorVariant)
                return true;

            return isSimulatorSlice
                || wrapperArchitectures == "device"
                || wrapperArchitectures == "all";
        }

        /// <summary>
        /// The warning an xcframework generation raises when it will compile no wrapper library, now or
        /// in a deferred pass, and names none: it then binds in direct mode, which carries only what the
        /// module's own symbols can and refuses (and reports) every member that needs a <c>@_cdecl</c>
        /// wrapper. Only a device-slice resolution with the default <c>simulator</c> wrapper architecture
        /// lands here, without asking for it. Null when a wrapper will exist or one was named (the
        /// mode check is <see cref="ITypeDatabase.GenerationMode"/>'s: any non-empty library name).
        /// </summary>
        internal static string? DirectModeFallbackWarning(bool wouldCompileWrapper, string? asyncLibrary)
        {
            if (wouldCompileWrapper || !string.IsNullOrEmpty(asyncLibrary))
                return null;
            // `all` would need a simulator slice this resolution does not have; `device` builds from
            // the device slice alone.
            return "No Swift wrapper library will be compiled: the metadata comes from a device slice and "
                + "--wrapper-architectures is 'simulator'. Generating in direct mode, which refuses every "
                + "member that needs a wrapper. Pass --wrapper-architectures device to compile the wrapper "
                + "from the device slice, or --async-library to bind against one you build yourself.";
        }

        private const string WrapperContextFileName = "wrapper-context.json";

        /// <summary>
        /// Persists wrapper compilation context (computed during generation) to a JSON file
        /// so that --compile-wrapper-only can read it back for the deferred compilation pass.
        /// </summary>
        internal static void SaveWrapperContext(
            string outputDirectory,
            HashSet<string>? internalTypeNames,
            string? moduleNameForCollision,
            HashSet<string>? nestedTypesInCollidingClass,
            DepModuleCollisionDetector.SlicedCollisionResult depModuleCollisions,
            ILogger logger)
        {
            var contextPath = Path.Combine(outputDirectory, WrapperContextFileName);
            var context = new JObject
            {
                ["internalTypeNames"] = internalTypeNames != null
                    ? new JArray(internalTypeNames.OrderBy(n => n).ToArray())
                    : new JArray(),
                ["moduleNameForCollision"] = moduleNameForCollision,
                ["nestedTypesInCollidingClass"] = nestedTypesInCollidingClass != null
                    ? new JArray(nestedTypesInCollidingClass.OrderBy(n => n).ToArray())
                    : new JArray(),
                // Dep-module collisions detected during generation, scoped per slice. The
                // simulator and device wrapper compiles each consume their own list so a
                // slice-asymmetric collision (e.g., device-only ObjC class shadowing the
                // dep module name) doesn't trigger qualifier stripping on the slice that
                // didn't actually expose the collision.
                ["depModuleNamesForCollisionSimulator"] =
                    new JArray(depModuleCollisions.Simulator.OrderBy(n => n).ToArray()),
                ["depModuleNamesForCollisionDevice"] =
                    new JArray(depModuleCollisions.Device.OrderBy(n => n).ToArray()),
            };
            File.WriteAllText(contextPath, context.ToString(Newtonsoft.Json.Formatting.Indented));
            logger.LogInformation("Saved wrapper context to {Path}", contextPath);
        }

        /// <summary>
        /// Loads wrapper compilation context saved by a prior generation pass.
        /// Returns null values if the context file doesn't exist (backward compatible).
        /// Legacy <c>depModuleNamesForCollision</c> single-list shape is hydrated into
        /// both simulator and device lists so old cached contexts still patch.
        /// </summary>
        internal static (HashSet<string>? internalTypeNames, string? moduleNameForCollision, HashSet<string>? nestedTypesInCollidingClass, DepModuleCollisionDetector.SlicedCollisionResult depModuleCollisions)
            LoadWrapperContext(string outputDirectory, ILogger logger)
        {
            var contextPath = Path.Combine(outputDirectory, WrapperContextFileName);
            var emptyCollisions = new DepModuleCollisionDetector.SlicedCollisionResult(
                Array.Empty<string>(), Array.Empty<string>());
            if (!File.Exists(contextPath))
            {
                logger.LogInformation("No wrapper context file at {Path} — using defaults.", contextPath);
                return (null, null, null, emptyCollisions);
            }

            try
            {
                var json = JObject.Parse(File.ReadAllText(contextPath));
                var internalTypeNames = json["internalTypeNames"]?.Values<string>()
                    .Where(n => n != null).Select(n => n!).ToHashSet();
                var moduleNameForCollision = json["moduleNameForCollision"]?.Value<string>();
                var nestedTypes = json["nestedTypesInCollidingClass"]?.Values<string>()
                    .Where(n => n != null).Select(n => n!).ToHashSet();

                var simList = json["depModuleNamesForCollisionSimulator"]?.Values<string>()
                    .Where(n => n != null).Select(n => n!).ToList();
                var deviceList = json["depModuleNamesForCollisionDevice"]?.Values<string>()
                    .Where(n => n != null).Select(n => n!).ToList();
                if (simList == null && deviceList == null)
                {
                    // Legacy: single-list shape. Apply to both slices (matches prior
                    // behavior, which was already over-patching one of the two slices).
                    var legacy = json["depModuleNamesForCollision"]?.Values<string>()
                        .Where(n => n != null).Select(n => n!).ToList();
                    simList = legacy;
                    deviceList = legacy;
                }
                var sliced = new DepModuleCollisionDetector.SlicedCollisionResult(
                    (IReadOnlyList<string>?)simList ?? Array.Empty<string>(),
                    (IReadOnlyList<string>?)deviceList ?? Array.Empty<string>());

                logger.LogInformation("Loaded wrapper context from {Path}", contextPath);
                return (internalTypeNames, moduleNameForCollision, nestedTypes, sliced);
            }
            catch (Exception ex)
            {
                logger.LogWarning("Failed to load wrapper context: {Message}", ex.Message);
                return (null, null, null, emptyCollisions);
            }
        }

        /// <summary>
        /// Resolves the symbol graph path for doc comment generation.
        /// Priority: explicit --symbolgraph > --no-docs suppression > auto-extraction.
        /// </summary>
        /// <param name="explicitSymbolGraph">Explicit --symbolgraph path from CLI.</param>
        /// <param name="noDocs">True if --no-docs was passed.</param>
        /// <param name="resolution">XCFramework resolution (null in manual mode).</param>
        /// <param name="outputDirectory">Output directory for auto-extracted files.</param>
        /// <param name="logger">Logger instance.</param>
        /// <param name="commandRunner">Optional command runner for testing.</param>
        internal static string? ResolveSymbolGraphPath(
            string? explicitSymbolGraph, bool noDocs,
            XCFrameworkResolution? resolution, string outputDirectory,
            ILogger logger, ICommandRunner? commandRunner = null,
            PlatformInfo? platformInfo = null)
        {
            // 1. Explicit --symbolgraph always wins
            if (!string.IsNullOrWhiteSpace(explicitSymbolGraph))
                return explicitSymbolGraph;

            // 2. --no-docs disables auto-extraction
            if (noDocs)
                return null;

            // 3. Auto-extract (xcframework mode only)
            if (resolution == null)
                return null;

            return SymbolGraphExtractor.Extract(resolution, outputDirectory, logger, commandRunner, platformInfo);
        }

        /// <summary>
        /// Collects internal (non-public) type names from a parsed module.
        /// Returns both short names and module-qualified names for word-boundary matching.
        /// Short names that collide with public type names are removed to avoid over-stripping.
        /// </summary>
        /// <summary>
        /// Detects a module-level <c>public typealias &lt;ModuleName&gt; = …</c> in the bound
        /// module's own textual interface — the one module-self shadowing shape the parsed ABI
        /// surface cannot report, because an alias is recorded against the type it names rather
        /// than as a declaration of its own.
        ///
        /// Fails open: with no readable interface the caller keeps the pre-existing
        /// nominal-type-only answer, which is what every module without an alias needs anyway.
        /// </summary>
        /// <summary>
        /// Registers identity skeletons (owner + kind, never a layout verdict) for every nominal a
        /// finalized dependency module declares. Write-only with respect to generated output — the
        /// skeleton plane is not consulted by any type-database lookup — so this cannot change a
        /// byte of emitted C#; it exists as the pre-layout identity hook session 07 activates on.
        /// </summary>
        private static void RegisterResolvedSkeletons(ModuleDecl moduleDecl, string owningModule, NominalSkeletonIndex index)
        {
            foreach (var type in moduleDecl.Types)
                RegisterSkeletonTree(type, owningModule, index);
        }

        private static void RegisterSkeletonTree(TypeDecl type, string owningModule, NominalSkeletonIndex index)
        {
            var (kind, hasKind) = type switch
            {
                StructDecl => (TypeRecordKind.Struct, true),
                EnumDecl => (TypeRecordKind.Enum, true),
                ClassDecl => (TypeRecordKind.Class, true),
                ProtocolDecl => (TypeRecordKind.Protocol, true),
                _ => (default(TypeRecordKind), false),
            };
            if (hasKind)
            {
                bool declaredFrozen = type switch
                {
                    StructDecl s => s.IsFrozen,
                    EnumDecl e => e.IsFrozen,
                    _ => false,
                };
                index.Register(new NominalSkeleton(
                    type.SwiftTypeName, kind, owningModule, type.MangledName,
                    declaredFrozen, SkeletonOwnershipState.Resolved));
            }

            foreach (var nested in type.Types)
                RegisterSkeletonTree(nested, owningModule, index);
        }

        /// <summary>
        /// Reads the declarations of each dependency whose type records came from a published module
        /// database (<c>--module-database</c>) while its xcframework was also supplied — the shape every
        /// SDK consumer of a dependency binding has, through a ProjectReference or a PackageReference.
        ///
        /// <para>The database is authoritative for the dependency's type records, so its ABI is never
        /// finalized again. But a record is not a declaration: the bound module's emission also reads
        /// the dependency's <see cref="ModuleDecl"/> — its protocols' requirements, to give
        /// <c>EveryProtocol</c> and the cross-module proxies the witnesses of a parent protocol declared
        /// in the dependency, and its types, for the call-facts tables, layout lowering and the
        /// KeyPath-init factory. Without this read, those consumers saw a dependency supplied as raw
        /// ABI but not the same dependency supplied as a binding, and the binding path emitted an
        /// <c>EveryProtocol</c> conformance to a local protocol with none of its dependency parent's
        /// witnesses, which swiftc rejects.</para>
        ///
        /// <para>The parse is the same one the raw-ABI branch runs, and it is side-effect free on the
        /// type database. The dependency's published case-only property decisions are stamped onto its
        /// declarations from the database's rename ledger, so the declarations name members the way
        /// the dependency's binding does. What the parse records about the dependency's ABI (its format
        /// version, declarations it had to drop or quarantine) is kept, as the raw-ABI branch keeps it:
        /// the bound module emits from these declarations, so <c>--strict-inputs</c> must see a degraded
        /// read exactly as it would see a degraded raw-ABI parse.</para>
        /// </summary>
        internal static void ReadPublishedDependencyDecls(
            IReadOnlyList<FrameworkDependencyInfo> resolvedDependencies,
            IReadOnlySet<string> publishedDatabaseModules,
            string? currentModuleName,
            TypeDatabase typeDatabase,
            ModuleFactIndexSet crossModuleFactIndex,
            Dictionary<string, List<ProtocolDecl>> dependencyProtocols,
            HashSet<string> dependencyQuarantinedTypeNames,
            NominalSkeletonIndex crossModuleSkeletons,
            Func<Producers.InterfaceFactsAggregator> interfaceFactsAggregator,
            ILoggerFactory loggerFactory,
            ILogger logger)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dep in resolvedDependencies)
            {
                if (dep.IsObjCOnly || string.IsNullOrEmpty(dep.AbiJsonPath) || string.IsNullOrEmpty(dep.TbdPath))
                    continue;
                if (currentModuleName != null && dep.ModuleName == currentModuleName)
                    continue;
                if (!publishedDatabaseModules.Contains(dep.ModuleName) || !visited.Add(dep.ModuleName))
                    continue;

                string? failure = null;
                var read = false;
                try
                {
                    var depTbd = Demangling.DemanglingResults.FromTbd(dep.TbdPath!, loggerFactory);
                    // The same availability the raw-ABI branch reads, so the declarations agree.
                    var depParser = new SwiftABIParser(
                        dep.AbiJsonPath!, typeDatabase, depTbd,
                        loggerFactory.CreateLogger<SwiftABIParser>(),
                        ReadDependencyAvailabilityFacts(dep, interfaceFactsAggregator, logger),
                        new PublishedModuleDeclarationResolver(
                            new IndexBackedCrossModuleFactResolver(
                                crossModuleFactIndex,
                                new LegacyCrossModuleFactResolver(typeDatabase, depTbd)),
                            dep.ModuleName),
                        docComments: null);
                    var depModuleName = depParser.HasNoDeclChildren ? dep.ModuleName : depParser.GetModuleName();
                    if (depParser.HasNoDeclChildren)
                    {
                        // Nothing declared, so nothing for the bound module to miss.
                    }
                    else if (depModuleName != dep.ModuleName)
                    {
                        // The database was keyed by the module name its own generator saw; an
                        // xcframework whose ABI names a different module is not that database's
                        // declaration source, so pairing them would describe one module by another.
                        failure = $"its xcframework '{dep.XCFrameworkPath}' declares module '{depModuleName}'";
                    }
                    else
                    {
                        var depModule = depParser.ParseModule().ModuleDecl;
                        CaseOnlyCollisionPass.AdoptPublishedDecisions(depModule, typeDatabase);
                        typeDatabase.AddDependencyModuleDecl(depModule);
                        CollectQuarantinedTypeNames(depModule.Types, dependencyQuarantinedTypeNames);
                        if (depModule.Protocols is { Count: > 0 } depProtos)
                        {
                            var healthyProtos = depProtos.Where(p => !p.IsIngestionQuarantined).ToList();
                            if (healthyProtos.Count > 0)
                                dependencyProtocols[depModuleName] = healthyProtos;
                        }
                        RegisterResolvedSkeletons(depModule, depModuleName, crossModuleSkeletons);
                        read = true;
                    }
                }
                catch (Exception ex)
                {
                    failure = ex.InnerException?.Message ?? ex.Message;
                }

                if (failure != null)
                {
                    // The types still resolve through the database; what is lost is the declaration
                    // surface (a parent protocol's requirements, a dependency type's shape), so the
                    // bound module emits less. Recorded as a degraded input so --strict-inputs fails it.
                    InputResolutionReport.RecordDegradation(
                        InputResolutionCategory.Dependency,
                        $"Dependency '{dep.ModuleName}' was loaded from its module database but its declarations " +
                        $"could not be read, so they are unavailable to the bound module ({failure}).");
                    logger.LogWarning(
                        "Could not read declarations of dependency '{Module}' (module database loaded): {Message}",
                        dep.ModuleName, failure);
                }
                else if (read)
                {
                    // Recorded so the manifest says which source each half of the dependency came from.
                    InputResolutionReport.RecordInfo(
                        InputResolutionCategory.Dependency,
                        $"Dependency '{dep.ModuleName}': type records from its module database, declarations " +
                        "from its xcframework ABI.");
                    logger.LogInformation(
                        "Read dependency declarations for published module database: {Module}", dep.ModuleName);
                }
            }
        }

        /// <summary>
        /// Recursively collects the module-qualified names of every ingestion-quarantined type in a
        /// dependency module (including nested types). These seed the primary module's quarantine closure
        /// so a primary construct reaching a malformed dependency record across the module boundary is
        /// withdrawn, never emitted against the bad record by name. Module-qualified form only — a
        /// cross-module inheritance/conformance reference is matched by its full qualified name.
        /// </summary>
        private static void CollectQuarantinedTypeNames(IEnumerable<TypeDecl> types, HashSet<string> sink)
        {
            foreach (var type in types)
            {
                if (type.IsIngestionQuarantined)
                {
                    var qualified = type.SwiftTypeName?.ModuleQualifiedName;
                    if (!string.IsNullOrEmpty(qualified))
                        sink.Add(qualified!);
                }
                CollectQuarantinedTypeNames(type.Types, sink);
            }
        }

        /// <summary>
        /// The availability and openness a dependency's declarations carry, read from its
        /// <c>.swiftinterface</c> (<see cref="FrameworkDependencyInfo.SwiftInterfacePath"/>), with every
        /// other interface fact empty (<see cref="SwiftInterfaceFacts.ForDependencyRead"/>); empty when the slice
        /// ships no interface. The ABI JSON records no availability, so without this a dependency
        /// read from its xcframework alone has no floors: a dependency enum's case added in a later
        /// OS gets no managed refusal in the bound module (<see cref="SimpleEnumCaseFloors"/>), and
        /// the bound module's wrapper traps in <c>init(rawValue:)</c> when a consumer passes it on an
        /// older OS. A failing read throws, so the caller's dependency failure policy applies.
        /// </summary>
        internal static SwiftInterfaceFacts ReadDependencyAvailabilityFacts(
            FrameworkDependencyInfo dep,
            Func<Producers.InterfaceFactsAggregator> interfaceFactsAggregator,
            ILogger logger)
        {
            if (string.IsNullOrWhiteSpace(dep.SwiftInterfacePath) || !File.Exists(dep.SwiftInterfacePath))
                return SwiftInterfaceFacts.Empty;
            return interfaceFactsAggregator().Aggregate(dep.SwiftInterfacePath, logger).ForDependencyRead();
        }

        /// <summary>
        /// Best-effort identity-skeleton seeding for the members of a module cycle, done before any
        /// member is layout-finalized so intra-cycle references are identity-known. Swift forbids
        /// value-type storage cycles, so a genuine SCC is a reference-type cycle whose layout is not
        /// order-sensitive; a parse failure here simply forgoes the seed and the member is finalized
        /// as before. Never reached for an acyclic graph (the entire real-world corpus).
        /// </summary>
        private static void SeedCycleSkeletons(
            FrameworkDependencyInfo dep,
            string owningModule,
            NominalSkeletonIndex index,
            Dictionary<string, Demangling.DemanglingResults> preloadedDependencyTbds,
            ModuleFactIndexSet crossModuleFactIndex,
            ITypeDatabase typeDatabase,
            ILoggerFactory loggerFactory)
        {
            try
            {
                var tbd = preloadedDependencyTbds.TryGetValue(dep.ModuleName, out var pt)
                    ? pt
                    : Demangling.DemanglingResults.FromTbd(dep.TbdPath!, loggerFactory);
                var parser = new SwiftABIParser(
                    dep.AbiJsonPath!, typeDatabase, tbd,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<SwiftABIParser>.Instance,
                    SwiftInterfaceFacts.Empty,
                    new IndexBackedCrossModuleFactResolver(
                        crossModuleFactIndex,
                        new LegacyCrossModuleFactResolver(typeDatabase, tbd)),
                    docComments: null);
                if (parser.HasNoDeclChildren)
                    return;
                // This parse exists only to register skeleton identities for a cycle member; the
                // authoritative finalize parse below records the module's InputResolutionReport
                // decisions. Snapshot/restore around the throwaway parse so an SCC member's ABI
                // decisions are not recorded twice (same discipline as the ordering pre-pass).
                var reportBeforeSeed = InputResolutionReport.Snapshot();
                ModuleDecl seededModule;
                try
                {
                    seededModule = parser.ParseModule().ModuleDecl;
                }
                finally
                {
                    InputResolutionReport.Restore(reportBeforeSeed);
                }
                RegisterResolvedSkeletons(seededModule, owningModule, index);
            }
            catch
            {
                // Seeding is best-effort; the member finalizes without it.
            }
        }

        private static bool TryDetectModuleSelfAliasCollision(ModuleDecl decl, string moduleName, ILogger logger)
        {
            if (string.IsNullOrEmpty(decl.SwiftInterfacePath) || !File.Exists(decl.SwiftInterfacePath))
                return false;

            try
            {
                return DepModuleCollisionDetector.HasSwiftPublicTypeWithName(
                    File.ReadAllText(decl.SwiftInterfacePath), moduleName);
            }
            // Same fail-open asymmetry as ModuleNameShadowProbe: a file this helper can't read is
            // "don't know," and "don't know" must answer "not aliased" rather than abort
            // generation — UnauthorizedAccessException (permission denied) is exactly as
            // unreadable as an IOException here, just a different reason.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(
                    "Could not read swiftinterface at '{Path}' to check for a module-self typealias collision: {Message}",
                    decl.SwiftInterfacePath, ex.Message);
                return false;
            }
        }

        internal static HashSet<string> CollectInternalTypeNames(ModuleDecl module)
        {
            var internalNames = new HashSet<string>();
            var publicNames = new HashSet<string>();
            CollectTypeNames(module.Types, internalNames, publicNames, module.Name, isTopLevel: true);
            // Remove short names that collide with public type names to avoid over-stripping
            internalNames.ExceptWith(publicNames);
            return internalNames;
        }

        private static void CollectTypeNames(IEnumerable<TypeDecl> types, HashSet<string> internalNames, HashSet<string> publicNames, string moduleName, bool isTopLevel)
        {
            foreach (var t in types)
            {
                // Skip types from other modules (e.g., Swift.Error, Foundation.PropertyListDecoder).
                // The ABI JSON includes type descriptors for cross-module extensions, but these
                // types are not internal to this module — they're imports or stdlib types.
                if (t.SwiftTypeName != null && t.SwiftTypeName.Module != moduleName)
                {
                    CollectTypeNames(t.Types, internalNames, publicNames, moduleName, isTopLevel: false);
                    continue;
                }

                if (t.IsModuleInternal)
                {
                    // Always add qualified name (unique, no collision risk)
                    if (t.SwiftTypeName != null)
                        internalNames.Add(t.SwiftTypeName.ToString());
                    // Add the bare short name ONLY for top-level internal types. A nested internal
                    // type (e.g. `ShortNameCollisionFixture.Data`) is unreachable from the generated
                    // wrapper via its bare leaf name — the wrapper's top-level `@_cdecl` functions and
                    // cross-type extensions must spell a nested type qualified (`Parent.Nested` or
                    // `Module.Parent.Nested`), and those qualified forms are already added above. Adding
                    // the bare leaf name would false-positive the text matcher against any same-named
                    // foreign type emitters print unqualified (a `Foundation.Data` parameter, etc.),
                    // stripping unrelated wrapper blocks. (The top-level bare name may still be removed
                    // below if it collides with a public short name.)
                    if (isTopLevel)
                        internalNames.Add(t.Name);
                }
                else
                {
                    publicNames.Add(t.Name);  // Track public short names for collision detection
                }
                CollectTypeNames(t.Types, internalNames, publicNames, moduleName, isTopLevel: false);  // Recurse ALL children
            }
        }

        /// <summary>
        /// Collects underscore-prefixed type names to suppress from C# output.
        /// Types with a leading underscore are considered internal implementation details
        /// unless they are structurally required (e.g., as a superclass of a non-underscore type)
        /// or explicitly kept via the override set.
        /// </summary>
        /// <param name="module">The parsed module declaration.</param>
        /// <param name="keepUnderscoreTypes">
        /// Optional set of module-qualified names to exempt from suppression.
        /// When non-null, any underscore-prefixed type in this set is preserved.
        /// </param>
        /// <returns>Set of module-qualified type names to suppress.</returns>
        internal static HashSet<string> CollectUnderscoreSuppressedTypeNames(
            ModuleDecl module, HashSet<string>? keepUnderscoreTypes = null)
        {
            var underscoreTypes = new HashSet<string>();
            var structurallyRequired = new HashSet<string>();

            CollectUnderscoreTypeNames(module.Types, underscoreTypes, structurallyRequired);

            // Remove structurally required types (superclasses/protocols of non-underscore types)
            underscoreTypes.ExceptWith(structurallyRequired);

            // Remove explicitly kept types
            if (keepUnderscoreTypes != null)
                underscoreTypes.ExceptWith(keepUnderscoreTypes);

            return underscoreTypes;
        }

        private static void CollectUnderscoreTypeNames(
            IEnumerable<TypeDecl> types,
            HashSet<string> underscoreTypes,
            HashSet<string> structurallyRequired)
        {
            foreach (var t in types)
            {
                // The convention is Swift's, so it reads the Swift spelling: a keyword-named public
                // type (`struct event`, stored as `_event`) is not an implementation detail.
                var qualifiedName = t.SwiftTypeName?.ToString();
                bool underscored = SwiftDeclSpelling.HasUnderscoreSwiftName(t);
                if (qualifiedName != null && underscored)
                {
                    underscoreTypes.Add(qualifiedName);
                }

                // Check if this non-underscore type references underscore-prefixed types
                if (!underscored)
                {
                    // Superclass references (ClassDecl only)
                    if (t is ClassDecl classDecl && classDecl.DirectSuperclassName != null
                        && classDecl.DirectSuperclassName.Contains("._"))
                    {
                        structurallyRequired.Add(classDecl.DirectSuperclassName);
                    }

                    // Protocol conformance references
                    var conformances = t switch
                    {
                        ClassDecl cd => cd.Conformances,
                        StructDecl sd => sd.Conformances,
                        EnumDecl ed => ed.Conformances,
                        _ => null
                    };
                    if (conformances != null)
                    {
                        foreach (var conf in conformances)
                        {
                            var protoName = conf.Protocol.ToString();
                            if (protoName.Contains("._"))
                            {
                                structurallyRequired.Add(protoName);
                            }
                        }
                    }
                }

                // Recurse into nested types
                CollectUnderscoreTypeNames(t.Types, underscoreTypes, structurallyRequired);
            }
        }

        /// <summary>
        /// The <c>--framework-dependency</c> xcframeworks the SwiftUI bridge link resolves. The SDK also
        /// passes the dependencies' compiled binding wrappers, which carry no module and would fail
        /// resolution, so a framework-type xcframework is kept only when one of its frameworks has a
        /// <c>Modules</c> directory. A library-type xcframework (a bare <c>.a</c> or <c>.dylib</c> slice)
        /// has no framework to look in and is kept by its Info.plist instead. A dynamic library there is
        /// linked by path; a static archive is what makes the bridge resolve static code through the
        /// wrapper, which carries it (<see cref="SwiftWrapperCompiler.ResolveBridgeStaticCodeLink"/>).
        /// </summary>
        internal static List<string> SelectBridgeLinkDependencies(IEnumerable<string> frameworkDependencies, ILogger logger)
        {
            var resolvableDeps = new List<string>();
            foreach (var depPath in frameworkDependencies)
            {
                if (!Directory.Exists(depPath))
                {
                    logger.LogDebug("Skipping non-existent dependency: {Path}", depPath);
                    continue;
                }
                if (!File.Exists(Path.Combine(depPath, "Info.plist")))
                {
                    logger.LogDebug("Skipping dependency without Info.plist: {Path}", depPath);
                    continue;
                }
                var hasModules = Directory.GetDirectories(depPath, "*.framework", SearchOption.AllDirectories)
                    .Any(fw => Directory.Exists(Path.Combine(fw, "Modules")));
                if (!hasModules && !DependencyLinkInputs.DeclaresLibrarySlices(depPath))
                {
                    logger.LogDebug("Skipping wrapper/non-Swift dependency (no Modules dir): {Path}", depPath);
                    continue;
                }
                resolvableDeps.Add(depPath);
            }
            return resolvableDeps;
        }

        /// <summary>
        /// Validates and resolves --framework-dependency paths into FrameworkDependencyInfo objects.
        /// Returns null if validation fails (error already logged).
        /// </summary>
        /// <param name="dependencyPaths">Paths from --framework-dependency CLI options.</param>
        /// <param name="primaryResolution">Primary xcframework resolution (for module name checks).</param>
        /// <param name="primaryXcframeworkPath">Path to the primary xcframework (for self-reference check).</param>
        /// <param name="wrapperArchitectures">Normalized wrapper-architectures value (simulator/device/all).</param>
        /// <param name="primaryPlatformTarget">The primary --platform-target (determines which slice to resolve first).</param>
        /// <param name="logger">Logger instance.</param>
        /// <param name="commandRunner">Optional command runner for testing.</param>
        internal static List<FrameworkDependencyInfo>? ResolveFrameworkDependencies(
            string[] dependencyPaths,
            XCFrameworkResolution primaryResolution,
            string primaryXcframeworkPath,
            string wrapperArchitectures,
            XCFrameworkPlatformTarget primaryPlatformTarget,
            ILogger logger,
            ICommandRunner? commandRunner = null,
            PlatformInfo? platformInfo = null)
        {
            var resolvedDeps = new List<FrameworkDependencyInfo>();
            var seenModules = new Dictionary<string, string>(StringComparer.Ordinal); // module → path

            foreach (var depPath in dependencyPaths)
            {
                // Validate path exists
                if (!Directory.Exists(depPath))
                {
                    logger.LogError("Error: --framework-dependency path does not exist: '{Path}'.", depPath);
                    return null;
                }

                // Validate it's an xcframework
                if (!depPath.EndsWith(".xcframework", StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogError("Error: --framework-dependency path is not an xcframework: '{Path}'.", depPath);
                    return null;
                }

                // Validate not the primary xcframework
                var depFullPath = Path.GetFullPath(depPath);
                var primaryFullPath = Path.GetFullPath(primaryXcframeworkPath);
                if (string.Equals(depFullPath, primaryFullPath, StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogError("Error: Primary xcframework cannot be listed as a dependency.");
                    return null;
                }

                // Resolve the primary-matching slice first (for module name + search path + dylib for version)
                // This matches the primary platform target so device-only workflows don't fail
                // when the dependency lacks a simulator slice.
                string? simSearchPath = null;
                string? deviceSearchPath = null;
                string moduleName;
                string depDylibPath;
                string? depAbiJsonPath;
                string? depTbdPath;
                string? depSwiftInterfacePath;

                try
                {
                    var primaryDepResolution = XCFrameworkResolver.Resolve(
                        depPath, GeneratorScratchDirectory.Path,
                        primaryPlatformTarget, logger, commandRunner, platformInfo: platformInfo,
                        companionFrameworkPaths: dependencyPaths);
                    moduleName = primaryDepResolution.ModuleName;
                    depDylibPath = primaryDepResolution.DylibPath;
                    depAbiJsonPath = primaryDepResolution.AbiJsonPath;
                    depTbdPath = primaryDepResolution.TbdPath;
                    depSwiftInterfacePath = primaryDepResolution.SwiftInterfacePath;

                    if (primaryDepResolution.IsSimulatorSlice)
                        simSearchPath = primaryDepResolution.FrameworkSearchPath;
                    else
                        deviceSearchPath = primaryDepResolution.FrameworkSearchPath;
                }
                catch (Exception ex) when (ex is SwiftModuleNotFoundException or StaticLibraryException)
                {
                    // Attempt ObjC-only framework fallback — resolves search path + validates modulemap
                    var objcResolution = XCFrameworkResolver.ResolveObjCFramework(
                        depPath, primaryPlatformTarget, logger, platformInfo: platformInfo);

                    if (objcResolution == null)
                    {
                        // Neither Swift nor ObjC module found. This may be a wrapper xcframework
                        // (compiled binding wrapper) that only needs -F search paths for linking.
                        // Extract search paths from the xcframework directory structure.
                        var wrapperFallback = XCFrameworkResolver.ResolveSearchPathsOnly(
                            depPath, wrapperArchitectures, logger, platformInfo: platformInfo);
                        if (wrapperFallback != null)
                        {
                            var wrapperModuleName = Path.GetFileNameWithoutExtension(depPath);
                            logger.LogInformation(
                                "Dependency '{Name}' is a binary-only framework (wrapper) — adding framework search paths.",
                                wrapperModuleName);
                            resolvedDeps.Add(wrapperFallback);
                            continue;
                        }

                        logger.LogError(
                            "Error: Dependency '{Path}' has no Swift module and no ObjC module.modulemap. " +
                            "It may be a Swift framework without library evolution support.",
                            depPath);
                        return null;
                    }

                    logger.LogInformation(
                        "Dependency '{Name}' is ObjC-only — adding framework search path for module resolution.",
                        objcResolution.ModuleName);

                    // Map search path to correct sim/device bucket based on actual selected slice
                    string? simPath = null, devicePath = null;
                    if (objcResolution.IsSimulatorSlice)
                        simPath = objcResolution.FrameworkSearchPath;
                    else
                        devicePath = objcResolution.FrameworkSearchPath;

                    // Resolve opposite or required slice — mirrors Swift dep error logic.
                    // Derive oppositeTarget from actual resolved slice (not requested target)
                    // because SelectSlice can fall back to the other platform variant.
                    var requiresSeparatePlatformSlices = platformInfo?.HasSimulatorVariant ?? true;
                    if (requiresSeparatePlatformSlices && wrapperArchitectures == "all")
                    {
                        var oppositeTarget = objcResolution.IsSimulatorSlice
                            ? XCFrameworkPlatformTarget.Device
                            : XCFrameworkPlatformTarget.Simulator;
                        var oppositeResolution = XCFrameworkResolver.ResolveObjCFramework(
                            depPath, oppositeTarget, logger, platformInfo: platformInfo);
                        var expectSimulator = oppositeTarget == XCFrameworkPlatformTarget.Simulator;
                        if (oppositeResolution != null && oppositeResolution.IsSimulatorSlice == expectSimulator)
                        {
                            if (oppositeResolution.IsSimulatorSlice)
                                simPath = oppositeResolution.FrameworkSearchPath;
                            else
                                devicePath = oppositeResolution.FrameworkSearchPath;
                        }
                        else
                        {
                            logger.LogError(
                                "Error: ObjC dependency '{Path}' lacks required {Target} slice.",
                                depPath, oppositeTarget.ToString().ToLowerInvariant());
                            return null;
                        }
                    }
                    else if (requiresSeparatePlatformSlices && wrapperArchitectures == "device" && simPath != null && devicePath == null)
                    {
                        // Primary resolved simulator but we need device
                        var deviceResolution = XCFrameworkResolver.ResolveObjCFramework(
                            depPath, XCFrameworkPlatformTarget.Device, logger, platformInfo: platformInfo);
                        if (deviceResolution != null && !deviceResolution.IsSimulatorSlice)
                            devicePath = deviceResolution.FrameworkSearchPath;
                        else
                        {
                            logger.LogError(
                                "Error: ObjC dependency '{Path}' lacks required device slice.",
                                depPath);
                            return null;
                        }
                    }
                    else if (requiresSeparatePlatformSlices && wrapperArchitectures == "simulator" && devicePath != null && simPath == null)
                    {
                        // Primary resolved device but we need simulator
                        var simResolution = XCFrameworkResolver.ResolveObjCFramework(
                            depPath, XCFrameworkPlatformTarget.Simulator, logger, platformInfo: platformInfo);
                        if (simResolution != null && simResolution.IsSimulatorSlice)
                            simPath = simResolution.FrameworkSearchPath;
                        else
                        {
                            logger.LogError(
                                "Error: ObjC dependency '{Path}' lacks required simulator slice.",
                                depPath);
                            return null;
                        }
                    }

                    // Skip duplicate module names
                    if (seenModules.TryGetValue(objcResolution.ModuleName, out var existingObjCPath))
                    {
                        logger.LogDebug(
                            "Skipping duplicate dependency module '{Module}' (already resolved from '{Path}').",
                            objcResolution.ModuleName, existingObjCPath);
                        continue;
                    }

                    // Primary module conflict check
                    if (string.Equals(objcResolution.ModuleName, primaryResolution.ModuleName,
                        StringComparison.Ordinal))
                    {
                        logger.LogError(
                            "Error: Primary module '{Module}' cannot be listed as a dependency.",
                            objcResolution.ModuleName);
                        return null;
                    }

                    seenModules[objcResolution.ModuleName] = depPath;
                    resolvedDeps.Add(new FrameworkDependencyInfo
                    {
                        XCFrameworkPath = depFullPath,
                        ModuleName = objcResolution.ModuleName,
                        SimulatorFrameworkSearchPath = simPath,
                        DeviceFrameworkSearchPath = devicePath,
                        IsObjCOnly = true
                    });
                    continue;
                }
                catch (Exception ex)
                {
                    logger.LogError("Error resolving dependency xcframework '{Path}': {Message}",
                        depPath, ex.Message);
                    return null;
                }

                // Skip duplicate module names (can occur when SDK targets pass both
                // ProjectReference-resolved paths and explicit SwiftFrameworkDependency items)
                if (seenModules.TryGetValue(moduleName, out var existingPath))
                {
                    logger.LogDebug(
                        "Skipping duplicate dependency module '{Module}' (already resolved from '{Path}').",
                        moduleName, existingPath);
                    continue;
                }

                // Check primary module as dependency
                if (string.Equals(moduleName, primaryResolution.ModuleName, StringComparison.Ordinal))
                {
                    logger.LogError("Error: Primary module '{Module}' cannot be listed as a dependency.", moduleName);
                    return null;
                }

                seenModules[moduleName] = depPath;

                // Resolve the opposite slice if wrapper-architectures requires both
                var needsSeparatePlatformSlices = platformInfo?.HasSimulatorVariant ?? true;
                if (needsSeparatePlatformSlices && wrapperArchitectures == "all")
                {
                    // Need both slices — resolve whichever the primary didn't give us
                    var oppositeTarget = primaryPlatformTarget == XCFrameworkPlatformTarget.Simulator
                        ? XCFrameworkPlatformTarget.Device
                        : XCFrameworkPlatformTarget.Simulator;
                    try
                    {
                        var oppositeResolution = XCFrameworkResolver.Resolve(
                            depPath, GeneratorScratchDirectory.Path,
                            oppositeTarget, logger, commandRunner, platformInfo: platformInfo,
                            companionFrameworkPaths: dependencyPaths);

                        if (oppositeResolution.IsSimulatorSlice)
                            simSearchPath = oppositeResolution.FrameworkSearchPath;
                        else
                            deviceSearchPath = oppositeResolution.FrameworkSearchPath;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            "Error: Dependency xcframework '{Path}' lacks required {Target} slice: {Message}",
                            depPath, oppositeTarget.ToString().ToLowerInvariant(), ex.Message);
                        return null;
                    }
                }
                else if (needsSeparatePlatformSlices && wrapperArchitectures == "device" && simSearchPath != null && deviceSearchPath == null)
                {
                    // Primary resolved simulator but we need device for compilation
                    try
                    {
                        var deviceResolution = XCFrameworkResolver.Resolve(
                            depPath, GeneratorScratchDirectory.Path,
                            XCFrameworkPlatformTarget.Device, logger, commandRunner, platformInfo: platformInfo,
                            companionFrameworkPaths: dependencyPaths);
                        deviceSearchPath = deviceResolution.FrameworkSearchPath;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            "Error: Dependency xcframework '{Path}' lacks required device slice: {Message}",
                            depPath, ex.Message);
                        return null;
                    }
                }
                else if (needsSeparatePlatformSlices && wrapperArchitectures == "simulator" && deviceSearchPath != null && simSearchPath == null)
                {
                    // Primary resolved device but we need simulator for compilation
                    try
                    {
                        var simResolution = XCFrameworkResolver.Resolve(
                            depPath, GeneratorScratchDirectory.Path,
                            XCFrameworkPlatformTarget.Simulator, logger, commandRunner, platformInfo: platformInfo,
                            companionFrameworkPaths: dependencyPaths);
                        simSearchPath = simResolution.FrameworkSearchPath;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            "Error: Dependency xcframework '{Path}' lacks required simulator slice: {Message}",
                            depPath, ex.Message);
                        return null;
                    }
                }

                // Extract version from dependency using the resolved dylib path
                string? packageVersion = null;
                try
                {
                    var metadata = XCFrameworkMetadataExtractor.Extract(
                        depDylibPath, depPath, moduleName, logger, commandRunner, platformInfo);
                    packageVersion = metadata.IsVersionPlaceholder ? null : metadata.PackageVersion;

                    if (metadata.IsVersionPlaceholder)
                    {
                        logger.LogWarning(
                            "SWIFTBIND021: Dependency '{Module}' has a placeholder version. " +
                            "The generated PackageReference will use '0.0.0'. Update before publishing.",
                            moduleName);
                    }
                }
                catch
                {
                    // Version extraction failure is non-fatal — use placeholder
                    logger.LogWarning(
                        "SWIFTBIND021: Could not extract version from dependency '{Module}'. " +
                        "Using placeholder '0.0.0'.", moduleName);
                }

                resolvedDeps.Add(new FrameworkDependencyInfo
                {
                    XCFrameworkPath = depFullPath,
                    ModuleName = moduleName,
                    PackageVersion = packageVersion,
                    SimulatorFrameworkSearchPath = simSearchPath,
                    DeviceFrameworkSearchPath = deviceSearchPath,
                    DylibPath = depDylibPath,
                    AbiJsonPath = depAbiJsonPath,
                    TbdPath = depTbdPath,
                    SwiftInterfacePath = depSwiftInterfacePath,
                });
            }

            return resolvedDeps;
        }

        /// <summary>
        /// Evaluates wrapper compilation outcome.
        /// Returns exit code, optional diagnostic code, and message for logging.
        /// A Fatal outcome always fails publication (exit 1) because generated C# would
        /// reference a wrapper library that does not exist.
        /// </summary>
        internal static (int exitCode, string? diagnosticCode, string message) HandleWrapperCompilationOutcome(
            WrapperCompilationOutcome rawOutcome,
            Exception? compilationException, SwiftWrapperCompilationResult? compilationResult)
        {
            if (rawOutcome == WrapperCompilationOutcome.Fatal)
            {
                // When the wrapper-link failure already carried precise system-framework/library
                // link guidance (--link-framework / <SwiftLinkFramework>, or the library-only
                // --link-library / <SwiftLinkLibrary> form), the generic "missing dependency
                // framework" causes would contradict it — the author may already have supplied the
                // --framework-dependency — so let the precise guidance stand alone instead of
                // appending a misleading cause.
                var message = compilationException != null
                    ? (HasSystemLinkGuidance(compilationException.Message)
                        ? $"Swift wrapper compilation failed: {compilationException.Message}"
                        : $"Swift wrapper compilation failed: {compilationException.Message}. " +
                          "Generated C# references the wrapper library but no compiled wrapper exists. " +
                          "Common causes: missing dependency framework (use --framework-dependency or <SwiftFrameworkDependency>), " +
                          "or internal types in the library's API. See Troubleshooting docs for details.")
                    : (compilationResult?.StrippedBlockCount > 0
                        ? $"All Swift wrapper code was stripped as broken ({compilationResult.StrippedBlockCount} block(s)). " +
                          "Generated C# references the wrapper library but no compiled wrapper exists. " +
                          "Report this as a generator bug."
                        // No strips and no exception: the slice compile/link gave up (for example a
                        // thunk-assembly failure) without producing an xcframework. Naming stripping
                        // here would send the reader hunting for blocks that were never stripped.
                        : "No Swift wrapper binary was produced. " +
                          "Generated C# references the wrapper library but no compiled wrapper exists. " +
                          "Report this as a generator bug.");
                return (1, null, message);
            }

            return (0, null, "");
        }

        /// <summary>
        /// True when a wrapper-compilation failure message already carries the precise
        /// system-framework/library link remediation (<c>--link-framework</c> /
        /// <c>&lt;SwiftLinkFramework&gt;</c>, or the library-only <c>--link-library</c> /
        /// <c>&lt;SwiftLinkLibrary&gt;</c> form — a static archive can need only libc++), so callers
        /// suppress the generic "missing dependency framework" causes that would otherwise
        /// contradict it.
        /// </summary>
        private static bool HasSystemLinkGuidance(string? message) =>
            message != null &&
            (message.Contains("--link-framework", StringComparison.Ordinal) ||
             message.Contains("--link-library", StringComparison.Ordinal));

        /// <summary>
        /// Formats a SWIFTBIND060 dependency warning message with actionable guidance.
        /// </summary>
        /// <param name="frameworkName">The dependency framework name.</param>
        /// <param name="unresolvedReason">The reason: "missing-slice" or "missing-xcframework".</param>
        internal static string FormatDependencyWarning(string frameworkName, string unresolvedReason)
        {
            // MSBuild SDK guidance: SwiftFrameworkDependency provides build-time framework
            // resolution; a sibling PackageReference (or ProjectReference) is required for
            // NuGet restore — they're independent. SWIFTBIND080 in Sdk.targets uses the same
            // pairing.
            const string sdkGuidanceTail =
                "MSBuild SDK: For NuGet package consumption, declare both items — " +
                "<SwiftFrameworkDependency Include=\"path/to/{0}.xcframework\" " +
                "PackageId=\"{0}.Swift.iOS\" PackageVersion=\"1.0.0\" /> for build-time framework " +
                "resolution, and <PackageReference Include=\"{0}.Swift.iOS\" Version=\"1.0.0\" /> " +
                "so NuGet restores the package. For local source builds, use <ProjectReference> " +
                "to the sibling binding csproj instead. ";

            var sdkGuidance = string.Format(sdkGuidanceTail, frameworkName);

            if (unresolvedReason == "missing-slice")
            {
                return $"SWIFTBIND060: Detected dependency '{frameworkName}' but its xcframework " +
                    "lacks the required platform slice. " +
                    "CLI: Use --framework-dependency to specify a complete xcframework. " +
                    sdkGuidance +
                    "Verify the dependency xcframework contains both device and simulator slices.";
            }
            else
            {
                return $"SWIFTBIND060: Detected dependency '{frameworkName}' but no matching " +
                    $"{frameworkName}.xcframework found. " +
                    "CLI: Use --framework-dependency to specify its location. " +
                    sdkGuidance +
                    "You may need to build the dependency separately or obtain it from the library author.";
            }
        }

        internal static string ResolveNamespacePattern(string? cliNamespacePattern, string? configPath, ILogger logger)
        {
            if (!string.IsNullOrWhiteSpace(cliNamespacePattern))
            {
                return cliNamespacePattern;
            }

            string resolvedConfigPath = string.IsNullOrWhiteSpace(configPath)
                ? Path.Combine(Environment.CurrentDirectory, DefaultConfigFileName)
                : configPath;

            if (!File.Exists(resolvedConfigPath))
            {
                return NamespacePatternResolver.DefaultPattern;
            }

            try
            {
                var configText = File.ReadAllText(resolvedConfigPath);
                var config = JObject.Parse(configText);
                var configNamespacePattern = config.Value<string>("namespacePattern");
                if (!string.IsNullOrWhiteSpace(configNamespacePattern))
                {
                    return configNamespacePattern;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to parse config file {ConfigPath}. Using default namespace pattern.", resolvedConfigPath);
            }

            return NamespacePatternResolver.DefaultPattern;
        }

        internal static string InferFrameworkName(string dylibPath, string moduleName)
        {
            if (string.IsNullOrWhiteSpace(dylibPath))
            {
                return moduleName;
            }

            var pathSegments = dylibPath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var segment in pathSegments)
            {
                if (segment.EndsWith(".framework", StringComparison.OrdinalIgnoreCase))
                {
                    var frameworkName = Path.GetFileNameWithoutExtension(segment);
                    if (!string.IsNullOrWhiteSpace(frameworkName))
                    {
                        return frameworkName;
                    }
                }
            }

            var fileName = Path.GetFileNameWithoutExtension(dylibPath);
            return string.IsNullOrWhiteSpace(fileName) ? moduleName : fileName;
        }

        /// <summary>
        /// Returns the set of Objective-C runtime names the Swift pipeline owns, for mixed-framework
        /// ObjC dedup. Reads the structured <c>swift-types.json</c> ownership manifest the Swift
        /// pipeline writes (<see cref="SwiftTypeOwnershipManifestEmitter"/>), keyed on
        /// <c>objcRuntimeName</c> — the only naming universe the Swift and ObjC pipelines share.
        /// <para/>
        /// This replaces the former regex scrape of emitted <c>*.cs</c> (Finding 23), which
        /// collected the C# names (so a protocol's <c>IFoo</c> never matched the ObjC <c>Foo</c>,
        /// and an <c>@objc(CustomName)</c> rename was missed entirely) and was vulnerable to
        /// stale <c>.cs</c> files left by prior runs.
        /// </summary>
        internal static HashSet<string> CollectSwiftEmittedTypeNames(string outputDirectory)
        {
            if (!Directory.Exists(outputDirectory))
                return new HashSet<string>(StringComparer.Ordinal);

            return SwiftTypeOwnershipManifestEmitter.ReadOwnedObjCRuntimeNames(outputDirectory);
        }

        /// <summary>
        /// Lightweight peek at the moduleName attribute of a module database XML file.
        /// Returns null if the file is malformed or missing the expected structure.
        /// </summary>
        internal static string? PeekModuleNameFromXml(string path)
        {
            try
            {
                using var reader = System.Xml.XmlReader.Create(path);
                while (reader.Read())
                {
                    if (reader.NodeType == System.Xml.XmlNodeType.Element && reader.Name == "swifttypedatabase")
                    {
                        var moduleName = reader.GetAttribute("moduleName");
                        return string.IsNullOrWhiteSpace(moduleName) ? null : moduleName;
                    }
                }
                return null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Lightweight peek at the module name from an ABI JSON file.
        /// Returns null if the file cannot be parsed.
        /// </summary>
        internal static string? PeekModuleNameFromAbiJson(string abiPath)
        {
            try
            {
                var text = File.ReadAllText(abiPath);
                var json = JObject.Parse(text);
                var rootNode = json["ABIRoot"];
                if (rootNode == null) return null;
                var children = rootNode["children"] as JArray;
                if (children == null || children.Count == 0) return null;

                // Skip compiler-internal __ObjC TypeAlias children that some frameworks
                // (e.g., ActivityKit) emit at the front of the child list when they
                // @_export themselves. Matches SwiftABIParser.GetModuleName() logic.
                string? moduleName = null;
                foreach (var child in children)
                {
                    var name = child?.Value<string>("moduleName");
                    if (string.IsNullOrEmpty(name) || name == "__ObjC") continue;
                    moduleName = name;
                    break;
                }
                moduleName ??= children[0]?.Value<string>("moduleName");
                return string.IsNullOrEmpty(moduleName) || moduleName == "NO_MODULE" ? null : moduleName;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Creates and configures a logger factory based on the verbosity level.
        /// </summary>
        /// <param name="verbosity">Verbosity level (0 = No logging, 1 = General information, 2 = Debugging information).</param>
        internal static ILoggerFactory CreateLoggerFactory(int verbosity)
        {
            return LoggerFactory.Create(builder =>
            {
                // Route Error/Critical to stderr so stdout carries only intended machine-readable
                // output. The --resolve-auto-deps verb writes a frozen "PROJREF|"/"WARN|" line
                // grammar to stdout that the SDK captures via ConsoleToMSBuild; without this, a
                // LogError on the failure path lands on stdout and pollutes that grammar (the SDK
                // drops the stray line silently, hiding the actual diagnostic).
                builder.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Error);

                builder.SetMinimumLevel(verbosity switch
                {
                    0 => LogLevel.None,  // No logging
                    1 => LogLevel.Information, // Info and above
                    2 => LogLevel.Debug,    // Debug and above
                    _ => throw new ArgumentOutOfRangeException(nameof(verbosity), $"Invalid verbosity level '{verbosity}'. Valid values: 0 (silent), 1 (info), 2 (debug).")
                });
            });
        }
        /// <summary>
        /// Wraps a swiftinterface parser call with error recovery. If the parser throws,
        /// logs a warning and returns the fallback value so generation continues with
        /// reduced metadata rather than aborting entirely.
        /// </summary>
        internal static T TryParseSwiftInterface<T>(string description, Func<T> parse, Func<T> fallback, ILogger logger, ref int failureCount)
        {
            try
            {
                return parse();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                failureCount++;
                logger.LogWarning("Swiftinterface parsing failed for {Description}: {Message}. Continuing with empty data.", description, ex.Message);
                logger.LogDebug("Stack trace for {Description} parse failure:\n{StackTrace}", description, ex.ToString());
                return fallback();
            }
        }
    }
}
