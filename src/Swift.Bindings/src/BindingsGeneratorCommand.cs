// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CommandLine.Invocation;
using System.Linq;
using Microsoft.Extensions.Logging;
using BindingsGeneration.ObjC;
using BindingsGeneration.Producers;

namespace BindingsGeneration;

/// <summary>
/// Handles the main CLI command execution for the bindings generator.
/// Extracted from Program.cs to separate handler logic from option definitions and utility methods.
/// </summary>
public static class BindingsGeneratorCommand
{
    internal static void RequireReferenceAvailability(ManagedReferenceContext references, bool explicitTarget, ILogger logger)
    {
        foreach (var diagnostic in references.Diagnostics)
            logger.LogWarning("{Diagnostic}", diagnostic);
        if (!references.IsAvailable && explicitTarget)
            throw new InvalidOperationException($"Exact managed references for requested target {references.Target.PackTfm} are unavailable. " +
                "Restore the target's reference packs or pass --reference-assemblies-file; newer installed packs will not be substituted.");
    }

    /// <summary>
    /// Main command handler. Parses options, validates inputs, and orchestrates the binding generation pipeline.
    /// </summary>
    public static void Execute(InvocationContext context, CliOptions options)
    {
        var parseResult = context.ParseResult;
        var swiftAbiPath = parseResult.GetValueForOption(options.SwiftAbi);
        var dylibPath = parseResult.GetValueForOption(options.Dylib);
        var tbdPath = parseResult.GetValueForOption(options.Tbd);
        var outputDirectory = parseResult.GetValueForOption(options.OutputDirectory);
        var xcframeworkPath = parseResult.GetValueForOption(options.XCFramework);
        var platformStr = parseResult.GetValueForOption(options.Platform);
        var platformVersionOverride = parseResult.GetValueForOption(options.PlatformVersion);
        var targetFramework = parseResult.GetValueForOption(options.TargetFramework);
        var referenceAssembliesFile = parseResult.GetValueForOption(options.ReferenceAssembliesFile);
        var referenceSdkDirectory = parseResult.GetValueForOption(options.ReferenceSdkDirectory);
        var platformTargetStr = parseResult.GetValueForOption(options.PlatformTarget);
        var libraryName = parseResult.GetValueForOption(options.LibraryName);
        var asyncLibrary = parseResult.GetValueForOption(options.AsyncLibrary);
        // Strip the documented "\@" CLI escape: System.CommandLine treats "@filename" as a
        // response-file reference, so users escape "@rpath/..." values as "\@rpath/...". The
        // backslash is a CLI-parsing artifact and must not survive into the C# string literal
        // emitted in DllImport (which would produce CS1009 — invalid escape sequence).
        libraryName = StripCliAtEscape(libraryName);
        asyncLibrary = StripCliAtEscape(asyncLibrary);
        var swiftInterface = parseResult.GetValueForOption(options.SwiftInterface);
        var symbolGraph = parseResult.GetValueForOption(options.SymbolGraph);
        var noDocs = parseResult.GetValueForOption(options.NoDocs);
        var bridgeHints = parseResult.GetValueForOption(options.BridgeHints);
        var asyncPatternManifest = parseResult.GetValueForOption(options.AsyncPatternManifest);
        var namespacePattern = parseResult.GetValueForOption(options.NamespacePattern);
        var sdkMode = parseResult.GetValueForOption(options.SdkMode);
        var strictInputs = parseResult.GetValueForOption(options.StrictInputs);
        var packageId = parseResult.GetValueForOption(options.PackageId);
        var assemblyNameOverride = parseResult.GetValueForOption(options.AssemblyName);
        var swiftRuntimeVersion = parseResult.GetValueForOption(options.SwiftRuntimeVersion);
        var wrapperArchitectures = parseResult.GetValueForOption(options.WrapperArchitectures);
        var targetArchitectures = parseResult.GetValueForOption(options.TargetArchitectures);
        var frameworkDependencies = parseResult.GetValueForOption(options.FrameworkDependency);
        var linkFrameworks = parseResult.GetValueForOption(options.LinkFramework);
        var linkLibraries = parseResult.GetValueForOption(options.LinkLibrary);
        var forceLoadDependencies = parseResult.GetValueForOption(options.ForceLoadDependency);
        var moduleDatabases = parseResult.GetValueForOption(options.ModuleDatabase);
        var noAutoDetect = parseResult.GetValueForOption(options.NoAutoDetect);
        var noVerifyCSharp = parseResult.GetValueForOption(options.NoVerifyCSharp);
        var verificationPackageFeed = parseResult.GetValueForOption(options.VerificationPackageFeed);
        var osSymbolInventoryPath = parseResult.GetValueForOption(options.OsSymbolInventory);
        var emitInputGraphPath = parseResult.GetValueForOption(options.EmitInputGraph);
        var keepBuiltinDatabase = parseResult.GetValueForOption(options.KeepBuiltinDatabase);
        var objcForced = parseResult.GetValueForOption(options.ObjC);
        var skipWrapperCompilation = parseResult.GetValueForOption(options.SkipWrapperCompilation);
        var skipThunkCompilation = parseResult.GetValueForOption(options.SkipThunkCompilation);
        var compileWrapperOnly = parseResult.GetValueForOption(options.CompileWrapperOnly);
        var collectSwiftLoweringEvidence = parseResult.GetValueForOption(options.CollectSwiftLoweringEvidence);
        var routeSwiftBridges = parseResult.GetValueForOption(options.RouteSwiftBridges);
        var noSwiftBridgeRouting = parseResult.GetValueForOption(options.NoSwiftBridgeRouting);
        var compileBridgeOnly = parseResult.GetValueForOption(options.CompileBridgeOnly);
        var detectAppleCrossModuleDeps = parseResult.GetValueForOption(options.DetectAppleCrossModuleDeps);
        var sliceXcframework = parseResult.GetValueForOption(options.SliceXcframework);
        var checkOsLoads = parseResult.GetValueForOption(options.CheckOsLoads);
        var checkOsLoadsSdk = parseResult.GetValueForOption(options.CheckOsLoadsSdk);
        var rid = parseResult.GetValueForOption(options.Rid);
        var resolveAutoDeps = parseResult.GetValueForOption(options.ResolveAutoDeps);
        var autoDepSpec = parseResult.GetValueForOption(options.AutoDepSpec);
        var explicitDeps = parseResult.GetValueForOption(options.ExplicitDeps);
        var consumerProject = parseResult.GetValueForOption(options.ConsumerProject);
        var inspectDependencies = parseResult.GetValueForOption(options.InspectDependencies);
        var nativeCarrierList = parseResult.GetValueForOption(options.NativeCarrierList);
        var assetsFile = parseResult.GetValueForOption(options.AssetsFile);
        var emitAppleTypesManifest = parseResult.GetValueForOption(options.EmitAppleTypesManifest);
        var appleAbiJsonPaths = parseResult.GetValueForOption(options.AppleAbiJson);
        var appleIncludeTypes = parseResult.GetValueForOption(options.AppleIncludeTypes);
        var appleVersion = parseResult.GetValueForOption(options.AppleVersion) ?? CliOptions.DefaultAppleSupplementVersion;
        var appleSdkTrainMajorExplicit = parseResult.GetValueForOption(options.AppleSdkTrainMajor);
        var appleSdkTrainMajor = appleSdkTrainMajorExplicit ?? ParseAppleVersionMajor(appleVersion);
        var appleSdkTrainLabel = parseResult.GetValueForOption(options.AppleSdkTrainLabel);
        var appleSdkMinIos = parseResult.GetValueForOption(options.AppleSdkMinIos);
        var appleSdkMinMaccatalyst = parseResult.GetValueForOption(options.AppleSdkMinMaccatalyst);
        var appleSdkMinTvos = parseResult.GetValueForOption(options.AppleSdkMinTvos);
        var appleSdkMinMacos = parseResult.GetValueForOption(options.AppleSdkMinMacos);
        var emitAppleTypesCs = parseResult.GetValueForOption(options.EmitAppleTypesCs);
        var swiftBridges = parseResult.GetValueForOption(options.SwiftBridges);
        var swiftCallPlans = parseResult.GetValueForOption(options.SwiftCallPlans) ?? Array.Empty<string>();
        var swiftRoutedCallPlans = parseResult.GetValueForOption(options.SwiftRoutedCallPlans) ?? Array.Empty<string>();
        var validateLinkedBridges = parseResult.GetValueForOption(options.ValidateLinkedBridges) ?? Array.Empty<string>();
        var thunkAssemblies = parseResult.GetValueForOption(options.ThunkAssemblies) ?? Array.Empty<string>();
        var swiftLoweringEvidence = parseResult.GetValueForOption(options.SwiftLoweringEvidence);
        var swiftLoweringQualification = parseResult.GetValueForOption(options.SwiftLoweringQualification);
        var swiftBridgeRoutes = parseResult.GetValueForOption(options.SwiftBridgeRoutes) ?? Array.Empty<string>();
        var emitHandWrittenPlans = parseResult.GetValueForOption(options.EmitHandWrittenPlans);
        var transitionFacts = parseResult.GetValueForOption(options.TransitionFacts);
        var planSources = parseResult.GetValueForOption(options.PlanSources) ?? Array.Empty<string>();
        var appleTypesManifestPath = parseResult.GetValueForOption(options.AppleTypesManifest);
        var appleTypesSequentialLayoutWhitelistPath = parseResult.GetValueForOption(options.AppleTypesSequentialLayoutWhitelist);
        var allowPartialAppleTypesManifest = parseResult.GetValueForOption(options.AllowPartialAppleTypesManifest);
        var validateAppleTypesManifest = parseResult.GetValueForOption(options.ValidateAppleTypesManifest);
        var appleTypesManifestWriteBack = parseResult.GetValueForOption(options.AppleTypesManifestWriteBack);
        var regenStdlibConformances = parseResult.GetValueForOption(options.RegenStdlibConformances);
        var stdlibDumpPath = parseResult.GetValueForOption(options.StdlibDump);
        var stdlibConformancesPath = parseResult.GetValueForOption(options.StdlibConformances);
        var stdlibConformancesWriteBack = parseResult.GetValueForOption(options.StdlibConformancesWriteBack);
        var appleSupplementPrototypeDir = parseResult.GetValueForOption(options.AppleSupplementPrototypeDir);
        var configPath = parseResult.GetValueForOption(options.Config);
        var interfaceFactsProducer = parseResult.GetValueForOption(options.InterfaceFactsProducer) ?? "auto";
        var verbose = parseResult.GetValueForOption(options.Verbose);
        var help = parseResult.GetValueForOption(options.Help);

        if (help)
        {
            PrintHelp();
            return;
        }

        ILoggerFactory loggerFactory = BindingsGenerator.CreateLoggerFactory(verbose);
        ILogger logger = loggerFactory.CreateLogger<BindingsGenerator>();

        // Handle --detect-apple-cross-module-deps: parse a .swiftinterface file's `import`
        // lines, resolve them against AppleFrameworkRegistry's packageId map, and write
        // pipe-delimited dep edges to stdout for the apple-framework-mode SDK target's
        // PackageReference auto-injection. Out-of-tree from the binding-generation
        // pipeline — never consumes dylib/TBD, so it must run BEFORE --platform validation.
        if (!string.IsNullOrWhiteSpace(detectAppleCrossModuleDeps))
        {
            try
            {
                var swiftInterfacePath = detectAppleCrossModuleDeps!;
                var currentModule = DeriveModuleNameFromSwiftInterfacePath(swiftInterfacePath);
                if (string.IsNullOrEmpty(currentModule))
                {
                    logger.LogError(
                        "Error: --detect-apple-cross-module-deps could not derive a module name from path '{Path}'. " +
                        "Expected a path under '<Module>.swiftmodule/'.",
                        swiftInterfacePath);
                    context.ExitCode = 1;
                    return;
                }
                var deps = AppleFrameworkImportDetector.Detect(swiftInterfacePath, currentModule, appleVersion);
                foreach (var dep in deps)
                {
                    Console.Out.WriteLine($"{dep.ModuleName}|{dep.PackageId}|{dep.VersionRange}");
                }
                context.ExitCode = 0;
            }
            catch (FileNotFoundException ex)
            {
                logger.LogError("Error: {Message}", ex.Message);
                context.ExitCode = 1;
            }
            catch (ArgumentException ex)
            {
                logger.LogError("Error: {Message}", ex.Message);
                context.ExitCode = 1;
            }
            return;
        }

        // Handle --check-os-loads: the generator's load-safety check of a binary the SDK linked (its
        // second wrapper and bridge slices), against the run's OS symbol inventory. Out-of-tree from
        // generation, so it runs BEFORE --platform validation; stdout carries only the unsafe loads.
        if (!string.IsNullOrWhiteSpace(checkOsLoads))
        {
            context.ExitCode = OsLoadCheckCommand.Run(
                checkOsLoads!, checkOsLoadsSdk, osSymbolInventoryPath, new SystemCommandRunner(), Console.Out, logger);
            return;
        }

        // Handle --slice-xcframework: stage a sliced copy of a source xcframework for a given
        // NuGet RID. Out-of-tree from the binding-generation pipeline — this mode never
        // consumes ABI JSON / dylib / TBD, so it must run BEFORE --platform validation.
        if (sliceXcframework)
        {
            if (string.IsNullOrWhiteSpace(xcframeworkPath))
            {
                logger.LogError("Error: --slice-xcframework requires --xcframework <source-xcframework>.");
                context.ExitCode = 1;
                return;
            }
            if (string.IsNullOrWhiteSpace(rid))
            {
                logger.LogError("Error: --slice-xcframework requires --rid <nuget-rid> (one of: {Rids}).",
                    string.Join(", ", XCFrameworkSlicer.SupportedRids));
                context.ExitCode = 1;
                return;
            }
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                logger.LogError("Error: --slice-xcframework requires -o <staged-xcframework-dir>.");
                context.ExitCode = 1;
                return;
            }
            try
            {
                XCFrameworkSlicer.Slice(xcframeworkPath!, rid!, outputDirectory!, logger);
                context.ExitCode = 0;
            }
            catch (Exception ex)
            {
                logger.LogError("{Message}", ex.Message);
                context.ExitCode = 1;
            }
            return;
        }

        // Handle --resolve-auto-deps: resolve auto-detected cross-module Swift dependencies
        // into sibling ProjectReference paths (or unresolved-dependency warnings) for the
        // SDK's _ResolveSwiftAutoDetectedDependencies target. Out-of-tree from the
        // binding-generation pipeline — never consumes dylib/TBD/ABI-JSON, so it must run
        // BEFORE --platform validation. Emits the frozen PROJREF|/WARN| line grammar to
        // stdout, which the SDK captures via ConsoleToMSBuild.
        if (resolveAutoDeps)
        {
            try
            {
                AutoDepResolver.Run(autoDepSpec, explicitDeps, Console.Out, consumerProject);
                context.ExitCode = 0;
            }
            catch (Exception ex)
            {
                logger.LogError("{Message}", ex.Message);
                context.ExitCode = 1;
            }
            return;
        }

        // Handle --inspect-dependencies: the linkage, second-carrier and project-package-id facts
        // the SDK's SwiftFrameworkDependency checks need. Reads only Info.plists, archive headers,
        // binding resource packages and the assets file, so it also runs BEFORE --platform
        // validation. Emits the frozen LINKAGE|/CARRIER|/PROJECT| grammar (DependencyInspection).
        if (inspectDependencies)
        {
            try
            {
                DependencyInspection.Run(frameworkDependencies, DependencyInspection.ReadCarrierList(nativeCarrierList), assetsFile, Console.Out);
                context.ExitCode = 0;
            }
            catch (Exception ex)
            {
                logger.LogError("{Message}", ex.Message);
                context.ExitCode = 1;
            }
            return;
        }

        // Handle --emit-apple-types-manifest: fast path that ingests Apple ABI JSON dumps
        // and writes the SwiftBindings.Apple type metadata manifest. Out-of-tree from the
        // binding-generation pipeline — this mode never consumes dylib/TBD/swiftinterface,
        // so it must run BEFORE --platform / --platform-version validation (those flags
        // are unrelated to manifest emission).
        if (emitAppleTypesManifest)
        {
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                logger.LogError("Error: --emit-apple-types-manifest requires -o <output-manifest.json>.");
                context.ExitCode = 1;
                return;
            }
            var platforms = new AppleTypesManifest.Availability
            {
                Ios = appleSdkMinIos,
                Maccatalyst = appleSdkMinMaccatalyst,
                Tvos = appleSdkMinTvos,
                Macos = appleSdkMinMacos,
            };
            context.ExitCode = AppleTypesManifest.AppleTypesManifestCommand.Run(
                appleAbiJsonPaths ?? Array.Empty<string>(),
                appleIncludeTypes,
                outputDirectory!,
                appleSdkTrainMajor,
                appleSdkTrainLabel,
                platforms,
                generatedBy: null,
                allowPartial: allowPartialAppleTypesManifest,
                logger);
            return;
        }

        // Handle --emit-apple-types-cs: second stage of the Apple-types pipeline. Reads the
        // manifest emitted by --emit-apple-types-manifest plus an optional sequential-layout
        // whitelist and writes C# source into -o. Out-of-tree from the binding-generation
        // pipeline — must run BEFORE --platform validation, same as the manifest mode.
        if (emitAppleTypesCs)
        {
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                logger.LogError("Error: --emit-apple-types-cs requires -o <output-dir>.");
                context.ExitCode = 1;
                return;
            }
            context.ExitCode = AppleTypesManifest.AppleTypesCsCommand.Run(
                appleTypesManifestPath ?? string.Empty,
                appleTypesSequentialLayoutWhitelistPath,
                outputDirectory!,
                logger,
                swiftRuntimeVersion);
            return;
        }

        // Handle --swift-bridges, --emit-hand-written-plans and --validate-linked-bridges: the Swift
        // bridge gate, the plan sidecars of the hand-written transition tables, and the linked check
        // of an image's bridges. Out-of-tree from binding generation, so
        // they run before --platform validation, like the Apple-types modes.
        if (routeSwiftBridges && string.IsNullOrWhiteSpace(collectSwiftLoweringEvidence))
        {
            // Routing is authorized only by the receipt the same compile collects.
            logger.LogError("Error: --route-swift-bridges requires --collect-swift-lowering-evidence.");
            context.ExitCode = 1;
            return;
        }
        if (!string.IsNullOrWhiteSpace(swiftLoweringEvidence) && !string.IsNullOrWhiteSpace(swiftLoweringQualification))
        {
            logger.LogError("Error: --swift-lowering-evidence (a build's own receipt) and --swift-lowering-qualification (the SDK's qualification record) are exclusive.");
            context.ExitCode = 1;
            return;
        }
        if (swiftBridgeRoutes.Length > 0 &&
            (swiftBridges || emitHandWrittenPlans || validateLinkedBridges.Length > 0 || string.IsNullOrWhiteSpace(swiftLoweringQualification)))
        {
            // A requested route is a qualification-corpus control: it holds a member on the import the
            // SDK's own record routes, and means nothing to a consumer's receipt or the bridge modes.
            logger.LogError("Error: --swift-bridge-route applies to binding generation with --swift-lowering-qualification only.");
            context.ExitCode = 1;
            return;
        }
        if (thunkAssemblies.Length > 0 && !swiftBridges)
        {
            logger.LogError("Error: --thunk-assembly applies to --swift-bridges only.");
            context.ExitCode = 1;
            return;
        }
        if (swiftBridges || emitHandWrittenPlans || validateLinkedBridges.Length > 0)
        {
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                logger.LogError("Error: {Mode} requires -o <output-dir>.",
                    swiftBridges ? "--swift-bridges" : emitHandWrittenPlans ? "--emit-hand-written-plans" : "--validate-linked-bridges");
                context.ExitCode = 1;
                return;
            }
            if ((swiftBridges || emitHandWrittenPlans) && !string.IsNullOrWhiteSpace(swiftLoweringEvidence))
            {
                // The gate and the hand-written products are SDK qualification: they are judged by the
                // qualification record under every qualified compiler, never by one build's receipt.
                logger.LogError("Error: {Mode} is judged by --swift-lowering-qualification, not --swift-lowering-evidence.",
                    swiftBridges ? "--swift-bridges" : "--emit-hand-written-plans");
                context.ExitCode = 1;
                return;
            }
            var qualification = string.IsNullOrWhiteSpace(swiftLoweringQualification) ? null : swiftLoweringQualification;
            context.ExitCode = swiftBridges
                ? SwiftBridgeGate.Run(swiftCallPlans, swiftRoutedCallPlans, qualification, outputDirectory!, logger, thunkAssemblies)
                : validateLinkedBridges.Length > 0
                ? SwiftBridgeLinkedCheck.Run(validateLinkedBridges, swiftCallPlans, outputDirectory!, logger, (platformStr ?? "ios").ToLowerInvariant())
                : SwiftHandWrittenPlans.Run(transitionFacts ?? string.Empty, planSources, outputDirectory!, qualification, logger);
            return;
        }

        // In binding generation, each module's plans are judged over the slices --platform claims:
        // by its own receipt (--swift-lowering-evidence), which must have been collected by this
        // build's compiler and SDKs, or by the SDK's qualification record (--swift-lowering-qualification).
        // Every transition whose plan the judgement makes executable is routed through its native
        // bridge. Without either, nothing is executable and the emitted imports are the direct ones.
        Func<string, SwiftLoweringJudgement>? bridgeJudge = null;
        var evidencePath = !string.IsNullOrWhiteSpace(swiftLoweringEvidence) ? swiftLoweringEvidence : swiftLoweringQualification;
        if (!string.IsNullOrWhiteSpace(evidencePath))
        {
            var evidenceOption = evidencePath == swiftLoweringEvidence ? "--swift-lowering-evidence" : "--swift-lowering-qualification";
            SwiftLoweringEvidence evidence;
            try
            {
                evidence = SwiftLoweringEvidence.Load(evidencePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                logger.LogError("Error: {Option} '{Path}' could not be read: {Message}", evidenceOption, evidencePath, ex.Message);
                context.ExitCode = 1;
                return;
            }
            var evidencePlatform = (platformStr ?? "ios").ToLowerInvariant();
            if (evidencePath == swiftLoweringQualification)
            {
                bridgeJudge = module => SwiftLoweringQualification.Qualify(evidence, SwiftArtifactScope.ForPlatform(module, evidencePlatform));
            }
            else
            {
                // The selected toolchain is identified once; each module's receipt must name it.
                var toolchain = new Lazy<(SwiftEvidenceExpectation? Expected, string? Why)>(() =>
                    (SwiftToolchainProbe.Expect(SwiftArtifactScope.ForPlatform("toolchain", evidencePlatform), out var why), why));
                bridgeJudge = module =>
                {
                    var scope = SwiftArtifactScope.ForPlatform(module, evidencePlatform);
                    var (expected, why) = toolchain.Value;
                    return expected is null
                        ? SwiftLoweringJudgement.Refused(scope, SwiftLoweringJudgement.AuthorizationBasis, why!)
                        : SwiftLoweringAuthorization.Authorize(expected with { Scope = scope }, evidence);
                };
            }
        }
        using var bridgeEvidenceScope = bridgeJudge is null ? null : SwiftBridgeEvidence.Use(bridgeJudge);
        using var bridgeRouteScope = swiftBridgeRoutes.Length == 0 ? null : SwiftBridgeRouteRequests.Use(swiftBridgeRoutes);

        // Handle --validate-apple-types-manifest: live-SDK CI validator.
        // Probes every manifest entry advertised on the host platform via dlsym +
        // CallConvSwift accessor invocation, reads VWT size/alignment/stride, and either
        // detects drift vs. the manifest or writes the probed values back in place.
        // Out-of-tree from the binding-generation pipeline — must run BEFORE --platform
        // validation, same as the other Apple-types modes.
        if (validateAppleTypesManifest)
        {
            context.ExitCode = AppleTypesManifest.AppleTypesManifestValidateCommand.Run(
                appleTypesManifestPath ?? string.Empty,
                appleTypesManifestWriteBack,
                logger);
            return;
        }

        // Handle --regen-stdlib-conformances: verify/prune the embedded stdlib conformance fact
        // table against a Swift-stdlib swift-api-digester dump (produced by the nuke target).
        // Out-of-tree from the binding-generation pipeline — must run BEFORE --platform validation,
        // same as the Apple-types modes.
        if (regenStdlibConformances)
        {
            context.ExitCode = StdlibConformances.StdlibConformancesRegenCommand.Run(
                stdlibDumpPath ?? string.Empty,
                stdlibConformancesPath ?? string.Empty,
                stdlibConformancesWriteBack,
                logger);
            return;
        }

        // Parse and validate --platform
        var parsedPlatform = PlatformInfoFactory.ParsePlatform(platformStr);
        if (parsedPlatform == null)
        {
            logger.LogError("Error: Invalid --platform '{Value}'. Valid values: 'ios', 'macos', 'tvos', 'maccatalyst'.", platformStr);
            context.ExitCode = 1;
            return;
        }

        // Reject malformed --platform-version up front. The override flows straight into
        // <TargetFramework>net10.0-ios{value}</TargetFramework> and the buildTransitive/
        // pack path; a typo like "26.two" or an unwanted pre-release tail like
        // "26.2-preview" would only fail later with an opaque MSBuild/NuGet error that
        // gives the user no pointer back at the flag they typed.
        if (!string.IsNullOrWhiteSpace(platformVersionOverride) &&
            !IsValidPlatformVersion(platformVersionOverride))
        {
            logger.LogError(
                "Error: Invalid --platform-version '{Value}'. Expected '<major>.<minor>' (e.g. '26.0', '26.2').",
                platformVersionOverride);
            context.ExitCode = 1;
            return;
        }

        PlatformInfo platformInfo;
        try
        {
            platformInfo = PlatformInfoFactory.Create(parsedPlatform.Value, platformVersionOverride, targetFramework);
        }
        catch (ArgumentException ex)
        {
            logger.LogError("Error: {Message}", ex.Message);
            context.ExitCode = 1;
            return;
        }

        // Every Swift file this run compiles imports modules by the names the bound interface uses;
        // an SDK module that is an implementation detail of an umbrella must be imported through it.
        using var publicModuleNames = SdkPublicModuleNames.Install(
            SdkPublicModuleNames.ForPlatform(platformInfo, new SystemCommandRunner(), logger));

        // A library that ships only one architecture of its platform (an x86_64-only Mac Catalyst or
        // macOS slice) is packed for that architecture's RID; the platform's default RID is arm64.
        if (!string.IsNullOrWhiteSpace(rid))
        {
            if (!XCFrameworkSlicer.IsRidOf(rid, platformInfo.Platform))
            {
                logger.LogError("Error: --rid '{Rid}' is not a supported RID of --platform '{Platform}'. Supported RIDs: {Rids}.",
                    rid, platformStr, string.Join(", ", XCFrameworkSlicer.SupportedRids));
                context.ExitCode = 1;
                return;
            }
            platformInfo = platformInfo with { NuGetRid = rid };
        }

        // The Apple-type surface index verifies every ObjC-bridged reference against the reference
        // assembly that actually ships for the target platform. Record the platform now, before any
        // downstream ingest can read AppleTypeSurfaceIndex.Default, so a macOS/tvOS/MacCatalyst run
        // is checked against its own surface rather than Microsoft.iOS.
        AppleTypeSurfaceIndex.SetAmbientPlatform(platformInfo.Platform);

        // Validate --platform + --platform-target combinations
        if (!platformInfo.HasSimulatorVariant &&
            string.Equals(platformTargetStr, "simulator", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "{Platform} has no simulator variant. Falling back to device slice.",
                platformInfo.Platform);
            platformTargetStr = "device";
        }

        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            logger.LogError("Error: Output directory (-o) is required.");
            context.ExitCode = 1;
            return;
        }

        // Validate mutual exclusivity: --skip-wrapper-compilation vs --compile-wrapper-only
        if (skipWrapperCompilation && compileWrapperOnly)
        {
            logger.LogError("Error: --skip-wrapper-compilation and --compile-wrapper-only are mutually exclusive.");
            context.ExitCode = 1;
            return;
        }

        // A supplied inventory's providers are weak-linked in the wrapper-only and bridge-only links as
        // in the full run's, which loads the inventory itself. Without one the links check against the
        // shipped inventory, never one an earlier run in this process supplied.
        if (compileWrapperOnly || compileBridgeOnly)
        {
            try
            {
                OsSymbolFloorContext.LoadForRun(osSymbolInventoryPath);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                logger.LogError("Error: could not read --os-symbol-inventory '{Path}': {Message}", osSymbolInventoryPath, ex.Message);
                context.ExitCode = 1;
                return;
            }
        }

        // --force-load-dependency names a --framework-dependency whose static archive is linked in
        // full. Refuse a value it cannot apply to before any pass runs, so the author learns which
        // dependency is wrong instead of getting a wrapper that silently linked it lazily.
        if (!DependencyLinkInputs.ValidateForceLoadDependencies(forceLoadDependencies, frameworkDependencies, logger))
        {
            context.ExitCode = 1;
            return;
        }

        // Handle --compile-wrapper-only: fast path that skips all parsing/generation
        if (compileWrapperOnly)
        {
            if (noSwiftBridgeRouting)
            {
                logger.LogError("Error: --no-swift-bridge-routing applies to a standalone generation; a --compile-wrapper-only pass routes only when --route-swift-bridges asks it to.");
                context.ExitCode = 1;
                return;
            }
            if (string.IsNullOrWhiteSpace(xcframeworkPath))
            {
                logger.LogError("Error: --compile-wrapper-only requires --xcframework.");
                context.ExitCode = 1;
                return;
            }
            context.ExitCode = BindingsGenerator.RunCompileWrapperOnly(
                xcframeworkPath!, outputDirectory, platformStr, platformTargetStr,
                wrapperArchitectures, frameworkDependencies, logger, platformInfo,
                skipThunkCompilation, targetArchitectures,
                linkFrameworks: linkFrameworks, linkLibraries: linkLibraries,
                forceLoadDependencies: forceLoadDependencies,
                loweringReceiptPath: string.IsNullOrWhiteSpace(collectSwiftLoweringEvidence) ? null : Path.GetFullPath(collectSwiftLoweringEvidence),
                routeBridges: routeSwiftBridges);
            return;
        }

        // Handle --compile-bridge-only: fast path that compiles only bridge .swift files
        if (compileBridgeOnly)
        {
            if (string.IsNullOrWhiteSpace(xcframeworkPath))
            {
                logger.LogError("Error: --compile-bridge-only requires --xcframework.");
                context.ExitCode = 1;
                return;
            }
            context.ExitCode = BindingsGenerator.RunCompileBridgeOnly(
                xcframeworkPath!, outputDirectory, platformStr, platformTargetStr,
                wrapperArchitectures, frameworkDependencies, logger, platformInfo,
                targetArchitectures,
                linkFrameworks: linkFrameworks, linkLibraries: linkLibraries);
            return;
        }

        // Enforce --platform-version on the publishable path. The emitted Swift binding csproj is
        // packable iff the Runtime version it targets (--swift-runtime-version, else the
        // generator's baked version) is not the dev sentinel (see BindingProjectEmitter's
        // isPackable gate). On that path the TFM MUST be explicit
        // — silently falling back to PlatformInfo.DefaultPlatformVersion would label the
        // published nupkg for the wrong SDK cut, and the failure mode would only show up
        // later as a NETSDK1005 / TPV mismatch on whoever consumes it.
        //
        // Only a run that can ship that csproj is held to it (ShipsSwiftBindingProject): not the
        // --compile-wrapper-only / --compile-bridge-only fast paths above, not SDK mode (the SDK
        // owns the project and passes the flag), not an --objc xcframework run (a pure-ObjC project
        // is never packable), and not a manual -a/-d/-t run outside a system framework (no project at
        // all). It runs before anything touches the output directory, so an xcframework that
        // later resolves to the pure-ObjC fallback is held to it too.
        if (ShipsSwiftBindingProject(sdkMode, objcForced, !string.IsNullOrWhiteSpace(xcframeworkPath), libraryName) &&
            RequiresExplicitPlatformVersion(swiftRuntimeVersion) &&
            string.IsNullOrWhiteSpace(platformVersionOverride) &&
            !string.Equals(targetFramework, platformInfo.PackTfm, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogError(
                "Error: --platform-version is required when the emitted project targets a published " +
                "SwiftBindings.Runtime (got '{Value}', from --swift-runtime-version or this generator's own version). Pass --platform-version <major.minor> " +
                "(e.g. '26.2' for net10.0-ios26.2), or a full --target-framework net10.0-ios26.2, so the emitted csproj is labeled for an explicit Apple " +
                "workload version instead of silently inheriting the in-tree default.",
                BindingProjectEmitter.ResolveSwiftRuntimeVersion(swiftRuntimeVersion));
            context.ExitCode = 1;
            return;
        }

        // Validate mutual exclusivity: --xcframework vs -a/-d/-t
        var hasXcframework = !string.IsNullOrWhiteSpace(xcframeworkPath);
        var hasManualInputs = !string.IsNullOrWhiteSpace(swiftAbiPath) ||
                              !string.IsNullOrWhiteSpace(dylibPath) ||
                              !string.IsNullOrWhiteSpace(tbdPath);

        if (hasXcframework && hasManualInputs)
        {
            logger.LogError("Error: --xcframework cannot be combined with -a, -d, or -t. Use one mode or the other.");
            context.ExitCode = 1;
            return;
        }

        if (!hasXcframework && !hasManualInputs)
        {
            logger.LogError("Error: Either --xcframework or all of -a, -d, -t must be provided.");
            context.ExitCode = 1;
            return;
        }

        // --link-framework / --link-library only take effect on the wrapper link of a
        // force-loaded static-archive source, which is an --xcframework-mode concept. In
        // -a/-d/-t direct mode (and the Apple system-framework path) there is no wrapper
        // link to consume them, so accepting them silently would drop the author's declared
        // system dependencies and produce a wrapper that fails to resolve at load. Fail closed
        // instead, honoring the CLI descriptions ("Requires --xcframework"). The
        // --compile-wrapper-only fast path is unaffected: it returns above and already
        // requires --xcframework.
        if (LinkDependenciesSuppliedWithoutXcframework(hasXcframework, linkFrameworks, linkLibraries))
        {
            logger.LogError(
                "Error: --link-framework and --link-library require --xcframework mode. They declare " +
                "system frameworks/libraries for the wrapper link of a force-loaded static-archive source " +
                "and have no effect in -a/-d/-t direct mode.");
            context.ExitCode = 1;
            return;
        }

        // A standalone generation that compiles its wrapper collects the receipt and routes what it
        // authorizes by default, on the targets the SDK's wrapper compile does both, so a project the
        // generator CLI emits reaches Swift the way an SDK build of the same library does.
        if (StandaloneLoweringDefaults(hasXcframework, skipWrapperCompilation, sdkMode, collectSwiftLoweringEvidence, routeSwiftBridges,
                handAuthoredEvidence: !string.IsNullOrWhiteSpace(swiftLoweringEvidence) || !string.IsNullOrWhiteSpace(swiftLoweringQualification),
                noSwiftBridgeRouting, skipThunkCompilation, platformInfo, outputDirectory) is { } standalone)
        {
            collectSwiftLoweringEvidence = standalone.ReceiptPath;
            routeSwiftBridges = standalone.Route;
            logger.LogInformation(
                "Standalone generation collects the lowering receipt at {Path}{Routing}.",
                standalone.ReceiptPath, standalone.Route ? " and routes what it authorizes through native bridges" : "; bridge routing is off");
        }
        else if (noSwiftBridgeRouting && (routeSwiftBridges || !IsStandaloneWrapperCompile(hasXcframework, skipWrapperCompilation, sdkMode)
                     || !string.IsNullOrWhiteSpace(swiftLoweringEvidence) || !string.IsNullOrWhiteSpace(swiftLoweringQualification)))
        {
            logger.LogError("Error: --no-swift-bridge-routing applies only to a standalone --xcframework generation that compiles its wrapper, " +
                "and contradicts --route-swift-bridges and hand-authored evidence, which routes at generation.");
            context.ExitCode = 1;
            return;
        }

        // A standalone run's default receipt describes the wrapper in its output directory, so a run
        // that collects elsewhere, or not at all, removes it rather than leave it beside a wrapper it
        // no longer describes.
        if (IsStandaloneWrapperCompile(hasXcframework, skipWrapperCompilation, sdkMode))
        {
            try
            {
                ClearStaleStandaloneReceipt(outputDirectory, collectSwiftLoweringEvidence,
                    handAuthoredEvidence: !string.IsNullOrWhiteSpace(swiftLoweringEvidence) || !string.IsNullOrWhiteSpace(swiftLoweringQualification));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError("Error: the previous lowering receipt in '{Path}' could not be removed: {Message}", outputDirectory, ex.Message);
                context.ExitCode = 1;
                return;
            }
        }

        // The receipt describes a compiled wrapper, so only a wrapper compile collects it: the
        // --compile-wrapper-only pass (returned above), an xcframework generation that compiles its
        // wrapper in the same run, or the Apple-framework path, which compiles its wrapper inline.
        if (!string.IsNullOrWhiteSpace(collectSwiftLoweringEvidence))
        {
            if (!CollectsLoweringEvidenceInline(hasXcframework, libraryName, skipWrapperCompilation))
            {
                logger.LogError("Error: --collect-swift-lowering-evidence requires --compile-wrapper-only, an --xcframework generation that compiles its wrapper, or an Apple framework (-a/-d/-t with an @rpath or /System/Library/ -l) whose wrapper this run compiles.");
                context.ExitCode = 1;
                return;
            }
            try
            {
                // Removed before generation, so a run that fails or is interrupted leaves no receipt
                // of an earlier wrapper.
                SwiftWrapperLoweringEvidence.Discard(collectSwiftLoweringEvidence);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError("Error: the previous lowering receipt '{Path}' could not be removed: {Message}", collectSwiftLoweringEvidence, ex.Message);
                context.ExitCode = 1;
                return;
            }
        }

        ManagedReferenceContext references;
        try
        {
            references = string.IsNullOrWhiteSpace(referenceAssembliesFile)
                ? ManagedReferenceContext.Resolve(platformInfo, referenceSdkDirectory)
                : ManagedReferenceContext.FromReferenceFile(platformInfo, referenceAssembliesFile);
            RequireReferenceAvailability(references, !string.IsNullOrWhiteSpace(platformVersionOverride) ||
                !string.IsNullOrWhiteSpace(targetFramework), logger);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            logger.LogError("Error: {Message}", ex.Message);
            context.ExitCode = 1;
            return;
        }
        using var referenceScope = AppleTypeSurfaceIndex.UseReferenceContext(references);

        // Resolve xcframework mode
        XCFrameworkResolution? resolution = null;
        XCFrameworkResolver.ObjCFrameworkResolution? mixedObjcResolution = null;
        var shouldCompileWrapper = false;
        // "A wrapper xcframework will exist" — true even under --skip-wrapper-compilation,
        // because the SDK's _CompileSwiftWrapper target compiles + packs it in a later pass.
        // Distinct from shouldCompileWrapper (compile *now*) and hasWrapperXcfw (exists *now*).
        var wouldCompileWrapper = false;
        var platformTarget = XCFrameworkPlatformTarget.Simulator;

        // Finding 50: clear the ambient input-resolution collector at the start of every
        // generation so slice/arch/artifact/dependency decisions accumulate from a clean slate.
        // Placed ahead of both the xcframework-resolution path (below) and the direct-input
        // path, since either can record decisions (e.g. a degraded auto-detected dependency).
        InputResolutionReport.Reset();

        // Finding 58: assert the active host toolchain against the tested support envelope before any
        // parsing. Recorded on the same InputResolutionReport channel (category Toolchain) so an
        // out-of-envelope Xcode warns loudly (SWIFTBIND055) and fails closed under --strict-inputs via
        // the EmitStrictInputsFailureIfDegraded gate shared by every completion path below. Placed
        // after Reset() so the toolchain decision is part of this generation's report, and before the
        // hasXcframework branch so it covers both the xcframework and direct-input paths. The
        // --compile-wrapper-only / --compile-bridge-only fast paths return above and are intentionally
        // NOT covered: they ingest no ABI (there is no parse to mis-calibrate) and run none of the
        // InputResolutionReport / --strict-inputs lifecycle this records into; the SDK's full build
        // still asserts here on its generate pass, which precedes the later wrapper-only pass.
        SupportedToolchain.AssertSupported(new SystemCommandRunner(), logger);

        if (hasXcframework)
        {
            Directory.CreateDirectory(outputDirectory);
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
                    logger.LogError("Error: Invalid --platform-target '{Value}'. Valid values: 'simulator', 'device'.", platformTargetStr);
                    context.ExitCode = 1;
                    return;
            }

            // If --objc forced, skip Swift resolution entirely
            if (objcForced)
            {
                // Pure-ObjC primary generation: record the slice choice (recordResolution: true) so a
                // silent device→simulator fallback is caught by the --strict-inputs gate below.
                var objcResolution = XCFrameworkResolver.ResolveObjCFramework(
                    xcframeworkPath!, platformTarget, logger, platformInfo: platformInfo,
                    recordResolution: true);
                if (objcResolution == null)
                {
                    logger.LogError("Failed to resolve ObjC framework from '{Path}'.", xcframeworkPath);
                    context.ExitCode = 1;
                    return;
                }
                // Finding 50: fail-close before emitting a silently-degraded pure-ObjC binding.
                // The ObjC module identity is resolved here, so the abort writes the structured
                // failure report like every other nonzero exit with a known module and inputs.
                if (FailStrictInputsWithReport(
                        strictInputs, objcResolution.ModuleName,
                        PureObjCFailureInputs(objcResolution, platformInfo), outputDirectory, logger))
                {
                    context.ExitCode = 1;
                    return;
                }
                var siblingSearchPaths = XCFrameworkResolver.ResolveSiblingFrameworkSearchPaths(
                    xcframeworkPath!, platformTarget, logger, platformInfo: platformInfo);
                // A2: also thread each --framework-dependency's resolved slice dir into the ObjC
                // clang -F search path so a cross-framework #import in the umbrella header resolves.
                // The pure-ObjC paths return before the full dependency resolution below, so resolve
                // the dependency slice dirs directly here.
                var objcSearchPaths = MergeObjCFrameworkSearchPaths(
                    siblingSearchPaths,
                    ResolveObjCDependencySliceDirs(frameworkDependencies, platformTarget, logger, platformInfo));
                var objcResult = ObjCPipeline.Run(
                    objcResolution, xcframeworkPath!, outputDirectory, platformTarget, logger,
                    namespacePattern: namespacePattern, packageId: packageId,
                    sdkMode: sdkMode, isMixed: false,
                    additionalFrameworkSearchPaths: objcSearchPaths,
                    platformInfo: platformInfo);
                // A1: make the ObjC drop set visible. A pure-ObjC binding runs no Swift generation
                // pass (no manifest yet), so persist one carrying the ObjC skip section — otherwise
                // these drops live only in an INFO log and never reach binding-report.json's gate.
                if (objcResult.ExitCode == 0)
                {
                    PersistPureObjCSkipReport(outputDirectory, objcResolution.ModuleName, objcResult.Diagnostics, logger);
                    // Fail-closed C# verification, the same gate as the Swift wrapper/direct paths: a
                    // pure-ObjC binding also emits a consumer-facing csproj (ObjCBindingProjectEmitter),
                    // so emitted C# that doesn't compile must fail publication here rather than surface
                    // first in the consumer's build. SDK mode and the --no-verify-csharp opt-out are
                    // excluded to match the Swift gate; there is no wrapper-compile term because a
                    // pure-ObjC binding builds no Swift wrapper.
                    if (!sdkMode && !noVerifyCSharp && objcResult.ProjectPath is { } objcCsproj
                        && !VerifyGeneratedCSharp(objcCsproj, logger))
                    {
                        BindingsGenerator.EmitFatalExitReport(
                            objcResolution.ModuleName,
                            BindingFailureOutcomeKind.CSharpVerificationFailure,
                            "CSHARP_VERIFICATION_FAILURE", RecoveryStage.CSharpCompile,
                            "The generated C# failed in-generator compile verification; " +
                            "see the C# verification diagnostics above.",
                            PureObjCFailureInputs(objcResolution, platformInfo), outputDirectory, logger);
                        context.ExitCode = 1;
                        return;
                    }
                }
                // A nonzero pipeline exit propagates directly, so leave the structured report here —
                // the ObjC module identity is known and no later path will write one.
                ReportPureObjCPipelineFailure(
                    objcResult, objcResolution.ModuleName,
                    PureObjCFailureInputs(objcResolution, platformInfo), outputDirectory, logger);
                context.ExitCode = objcResult.ExitCode;
                if (objcResult.ErrorMessage != null)
                    logger.LogError("{Message}", objcResult.ErrorMessage);
                return;
            }

            try
            {
                resolution = XCFrameworkResolver.Resolve(
                    xcframeworkPath!, outputDirectory, platformTarget, logger, platformInfo: platformInfo,
                    companionFrameworkPaths: frameworkDependencies);
                swiftAbiPath = resolution.AbiJsonPath;
                dylibPath = resolution.DylibPath;
                tbdPath = resolution.TbdPath;
                swiftInterface ??= resolution.SwiftInterfacePath;
                libraryName ??= resolution.ModuleName;

                // Mixed framework detection: check for ObjC API alongside Swift
                mixedObjcResolution = XCFrameworkResolver.DetectMixedFrameworkObjC(
                    resolution, platformTarget, logger, platformInfo: platformInfo);
            }
            catch (Exception ex) when (ex is SwiftModuleNotFoundException or StaticLibraryException)
            {
                // Auto-detect ObjC fallback (covers pure ObjC frameworks and static libraries)
                var reason = ex is StaticLibraryException ? "Static library" : "No Swift module found";
                logger.LogInformation("{Reason} — attempting ObjC framework detection...", reason);
                // Swift resolution failed and we fell back to a pure-ObjC binding: this ObjC slice
                // choice is now the PRIMARY input, so record it (recordResolution: true) for the gate.
                var objcResolution = XCFrameworkResolver.ResolveObjCFramework(
                    xcframeworkPath!, platformTarget, logger, platformInfo: platformInfo,
                    recordResolution: true);
                if (objcResolution == null)
                {
                    logger.LogError("Framework has no ObjC module.modulemap and no Swift module.");
                    context.ExitCode = 1;
                    return;
                }
                // Finding 50: fail-close before emitting a silently-degraded pure-ObjC binding.
                // The ObjC module identity is resolved here, so the abort writes the structured
                // failure report like every other nonzero exit with a known module and inputs.
                if (FailStrictInputsWithReport(
                        strictInputs, objcResolution.ModuleName,
                        PureObjCFailureInputs(objcResolution, platformInfo), outputDirectory, logger))
                {
                    context.ExitCode = 1;
                    return;
                }
                var siblingSearchPaths = XCFrameworkResolver.ResolveSiblingFrameworkSearchPaths(
                    xcframeworkPath!, platformTarget, logger, platformInfo: platformInfo);
                // A2: also thread each --framework-dependency's resolved slice dir into the ObjC
                // clang -F search path so a cross-framework #import in the umbrella header resolves.
                // The pure-ObjC paths return before the full dependency resolution below, so resolve
                // the dependency slice dirs directly here.
                var objcSearchPaths = MergeObjCFrameworkSearchPaths(
                    siblingSearchPaths,
                    ResolveObjCDependencySliceDirs(frameworkDependencies, platformTarget, logger, platformInfo));
                var objcResult = ObjCPipeline.Run(
                    objcResolution, xcframeworkPath!, outputDirectory, platformTarget, logger,
                    namespacePattern: namespacePattern, packageId: packageId,
                    sdkMode: sdkMode, isMixed: false,
                    additionalFrameworkSearchPaths: objcSearchPaths,
                    platformInfo: platformInfo);
                // A1: make the ObjC drop set visible. A pure-ObjC binding runs no Swift generation
                // pass (no manifest yet), so persist one carrying the ObjC skip section — otherwise
                // these drops live only in an INFO log and never reach binding-report.json's gate.
                if (objcResult.ExitCode == 0)
                {
                    PersistPureObjCSkipReport(outputDirectory, objcResolution.ModuleName, objcResult.Diagnostics, logger);
                    // Fail-closed C# verification, the same gate as the Swift wrapper/direct paths: a
                    // pure-ObjC binding also emits a consumer-facing csproj (ObjCBindingProjectEmitter),
                    // so emitted C# that doesn't compile must fail publication here rather than surface
                    // first in the consumer's build. SDK mode and the --no-verify-csharp opt-out are
                    // excluded to match the Swift gate; there is no wrapper-compile term because a
                    // pure-ObjC binding builds no Swift wrapper.
                    if (!sdkMode && !noVerifyCSharp && objcResult.ProjectPath is { } objcCsproj
                        && !VerifyGeneratedCSharp(objcCsproj, logger))
                    {
                        BindingsGenerator.EmitFatalExitReport(
                            objcResolution.ModuleName,
                            BindingFailureOutcomeKind.CSharpVerificationFailure,
                            "CSHARP_VERIFICATION_FAILURE", RecoveryStage.CSharpCompile,
                            "The generated C# failed in-generator compile verification; " +
                            "see the C# verification diagnostics above.",
                            PureObjCFailureInputs(objcResolution, platformInfo), outputDirectory, logger);
                        context.ExitCode = 1;
                        return;
                    }
                }
                // A nonzero pipeline exit propagates directly, so leave the structured report here —
                // the ObjC module identity is known and no later path will write one.
                ReportPureObjCPipelineFailure(
                    objcResult, objcResolution.ModuleName,
                    PureObjCFailureInputs(objcResolution, platformInfo), outputDirectory, logger);
                context.ExitCode = objcResult.ExitCode;
                if (objcResult.ErrorMessage != null)
                    logger.LogError("{Message}", objcResult.ErrorMessage);
                return;
            }
            catch (Exception ex)
            {
                logger.LogError("Error resolving xcframework: {Message}", ex.Message);
                context.ExitCode = 1;
                return;
            }

            // Gate wrapper compilation:
            // - --skip-wrapper-compilation: always skip (SDK defers to _CompileSwiftWrapper target)
            // - simulator/all: needs a simulator slice (always present as primary when --platform-target simulator)
            // - device: can compile with just a device slice
            // - If the primary resolution is device-only and architectures is 'simulator', skip
            var wrapperArchEarly = wrapperArchitectures?.ToLowerInvariant() ?? "simulator";
            wouldCompileWrapper = BindingsGenerator.ShouldCompileWrapper(resolution.IsSimulatorSlice, wrapperArchEarly, platformInfo);
            shouldCompileWrapper = !skipWrapperCompilation && wouldCompileWrapper;
            if (BindingsGenerator.DirectModeFallbackWarning(wouldCompileWrapper, asyncLibrary) is { } directModeWarning)
            {
                // No wrapper now or later, and none named: generation falls back to direct mode without
                // the caller asking for it (a device-slice resolution with the default simulator wrapper
                // architecture), so it is a warning rather than an informational line.
                logger.LogWarning("{Warning}", directModeWarning);
            }
            else if (!wouldCompileWrapper)
            {
                // The caller named the wrapper library it builds itself: bind against it, compile none.
                logger.LogInformation(
                    "Swift wrapper compilation skipped (device-slice metadata, --wrapper-architectures simulator); " +
                    "binding against --async-library '{Library}'.", asyncLibrary);
            }

            // Auto-set --async-library whenever wrapper will be compiled (now or deferred).
            // When --skip-wrapper-compilation is used, the wrapper is compiled later by
            // _CompileSwiftWrapper, but C# generation still needs the module name for DllImport.
            if (wouldCompileWrapper && string.IsNullOrWhiteSpace(asyncLibrary))
            {
                var wrapperModuleName = $"{resolution.ModuleName}SwiftBindings";
                asyncLibrary = wrapperModuleName;
                logger.LogInformation("Auto-setting --async-library to '{Module}'.", wrapperModuleName);
            }
        }

        // Validate and resolve --framework-dependency options.
        // Ordered BEFORE auto-detection on purpose: an explicit dependency overrides whatever
        // co-located artifact auto-detection would have picked for that module, so the closure has to
        // be seeded with the overriding artifact. Resolving it afterwards means the closure scans the
        // artifact that is about to be discarded — its transitive imports survive the merge below
        // (which only drops the overridden module itself) while the chosen artifact's own imports are
        // never discovered at all.
        var hasFrameworkDeps = frameworkDependencies != null && frameworkDependencies.Length > 0;
        List<FrameworkDependencyInfo>? resolvedDependencies = null;

        if (hasFrameworkDeps)
        {
            if (!hasXcframework)
            {
                logger.LogError("Error: --framework-dependency requires --xcframework mode.");
                context.ExitCode = 1;
                return;
            }

            resolvedDependencies = BindingsGenerator.ResolveFrameworkDependencies(
                frameworkDependencies!, resolution!, xcframeworkPath!,
                wrapperArchitectures?.ToLowerInvariant() ?? "simulator",
                platformTarget, logger, platformInfo: platformInfo);
            if (resolvedDependencies == null)
            {
                // Validation failed — error already logged. The module and primary inputs are
                // resolved by now (xcframework mode), so leave the structured report.
                BindingsGenerator.EmitFatalExitReport(
                    resolution!.ModuleName, BindingFailureOutcomeKind.DependencyInputFailure,
                    "FRAMEWORK_DEPENDENCY_RESOLUTION", RecoveryStage.Parse,
                    "One or more --framework-dependency options failed to resolve: " +
                    string.Join(", ", frameworkDependencies!),
                    new BindingFailureInputPaths(
                        swiftAbiPath, dylibPath, tbdPath, swiftInterface,
                        platformInfo.Platform.ToString()),
                    outputDirectory, logger);
                context.ExitCode = 1;
                return;
            }
        }

        // Auto-detect dependencies from binary linkage (xcframework mode only)
        List<FrameworkDependencyInfo>? autoDetectedDeps = null;
        DependencyAnalysisResult? analysisResult = null;

        if (hasXcframework && !noAutoDetect)
        {
            // Iterated to a fixpoint rather than one pass over the primary: an auto-added dependency
            // brings its own public surface into the compile-import graph that has to close, so the
            // set of inputs the run needs is not knowable from the primary's link list alone.
            analysisResult = DependencyClosureResolver.ResolveToFixpoint(
                resolution!.DylibPath, xcframeworkPath!, resolution.ModuleName,
                resolution.SwiftInterfacePath,
                platformTarget,
                wrapperArchitectures?.ToLowerInvariant() ?? "simulator",
                logger, platformInfo: platformInfo,
                companionFrameworkPaths: frameworkDependencies,
                preResolvedDependencies: resolvedDependencies);
            if (analysisResult != null)
            {
                autoDetectedDeps = analysisResult.ResolvedDependencies;
                foreach (var dep in autoDetectedDeps)
                    logger.LogInformation("Auto-detected dependency: {Module} ({Path})",
                        dep.ModuleName, dep.XCFrameworkPath);
                RecordUnresolvedDependencyDegradations(analysisResult.UnresolvedDependencies, logger);
            }
            else
            {
                RecordSystemicDependencyAnalysisFailure(logger);
            }
        }

        // Merge auto-detected deps with manual deps (manual takes precedence). With the closure now
        // seeded from `resolvedDependencies`, a manual module can no longer be auto-proposed at all —
        // the guard stays as defence in depth, not as the mechanism.
        if (autoDetectedDeps?.Count > 0)
        {
            var manualModules = new HashSet<string>(
                resolvedDependencies?.Select(d => d.ModuleName) ?? Enumerable.Empty<string>(),
                StringComparer.Ordinal);
            foreach (var autoDep in autoDetectedDeps)
            {
                if (manualModules.Contains(autoDep.ModuleName))
                {
                    logger.LogInformation(
                        "Skipping auto-detected '{Module}' — overridden by manual --framework-dependency.",
                        autoDep.ModuleName);
                }
                else
                {
                    resolvedDependencies ??= new List<FrameworkDependencyInfo>();
                    resolvedDependencies.Add(autoDep);
                    logger.LogInformation("Using auto-detected dependency: {Module}", autoDep.ModuleName);
                }
            }
        }

        // Required-input validation. In xcframework mode the module identity is already resolved
        // (the resolver staged these paths), so a missing input still leaves the structured
        // failure report. In direct (-a/-d/-t) mode these fire before any module identity exists
        // — the ABI peek below needs a valid ABI file — so no report is written for them: the
        // report contract requires a KNOWN module, and inventing one would misattribute the run.
        void FailRequiredInput(string message, string? offendingPath)
        {
            logger.LogError("{Message}", message);
            if (resolution != null)
            {
                BindingsGenerator.EmitFatalExitReport(
                    resolution.ModuleName, BindingFailureOutcomeKind.RequiredInputMissing,
                    "REQUIRED_INPUT_MISSING", RecoveryStage.Parse,
                    offendingPath == null ? message : $"{message} (got: '{offendingPath}')",
                    new BindingFailureInputPaths(
                        swiftAbiPath, dylibPath, tbdPath, swiftInterface,
                        platformInfo.Platform.ToString()),
                    outputDirectory, logger);
            }
            context.ExitCode = 1;
        }

        if (string.IsNullOrWhiteSpace(swiftAbiPath) || !File.Exists(swiftAbiPath))
        {
            FailRequiredInput("Error: Valid Swift ABI file is required.", swiftAbiPath);
            return;
        }

        if (string.IsNullOrWhiteSpace(dylibPath) || !File.Exists(dylibPath))
        {
            FailRequiredInput("Error: Valid dynamic library is required.", dylibPath);
            return;
        }

        if (string.IsNullOrWhiteSpace(tbdPath) || !File.Exists(tbdPath))
        {
            FailRequiredInput("Error: Valid TBD file is required.", tbdPath);
            return;
        }

        if (!Directory.Exists(outputDirectory))
        {
            FailRequiredInput("Error: Valid output directory is required.", outputDirectory);
            return;
        }

        // Direct/manual-mode wrapper-library default. xcframework mode auto-wires
        // --async-library above (line ~270) when wrapper compilation is gated on.
        // Direct mode has no equivalent auto-wire, so SBW_ wrapper-helper P/Invokes
        // would otherwise default to the module library path — which, when -l points
        // at a system framework like StoreKit, is the system framework itself. The
        // helpers do not exist there, so the validator emits SWIFTBIND093 (CC-003)
        // and any runtime call would EntryPointNotFound. Default to the conventional
        // "{Module}SwiftBindings" name (matching xcframework mode's behavior — e.g.
        // "FooSwiftBindings" for a module named "Foo") so the binding correctly expresses its intent to
        // call into a wrapper dylib. Producing that dylib is a separate concern;
        // this default only fixes the binding's contract, not its deployability.
        // Hoisted out of the asyncLibrary fall-through so direct-mode wrapper
        // compilation and csproj emission can reuse the peeked module name without
        // re-reading the abi.json.
        string? directModuleName = null;
        if (!hasXcframework)
        {
            directModuleName = BindingsGenerator.PeekModuleNameFromAbiJson(swiftAbiPath);
            if (string.IsNullOrWhiteSpace(asyncLibrary) && !string.IsNullOrEmpty(directModuleName))
            {
                asyncLibrary = $"{directModuleName}SwiftBindings";
                logger.LogInformation(
                    "Direct mode: defaulting --async-library to '{Library}'. " +
                    "Pass --async-library explicitly to override.",
                    asyncLibrary);
            }
        }

        // Validate --module-database paths upfront (fail-fast for missing/invalid files)
        if (moduleDatabases?.Length > 0)
        {
            foreach (var dbPath in moduleDatabases)
            {
                if (!File.Exists(dbPath))
                {
                    logger.LogError("SWIFTBIND070: Module database not found: '{Path}'.", dbPath);
                    // Both modes have a module identity by now (resolver or ABI peek), so this
                    // pre-generation abort leaves the structured report too.
                    BindingsGenerator.EmitFatalExitReport(
                        resolution?.ModuleName ?? directModuleName,
                        BindingFailureOutcomeKind.DependencyInputFailure,
                        "SWIFTBIND070", RecoveryStage.Parse,
                        $"Module database not found: '{dbPath}'.",
                        new BindingFailureInputPaths(
                            swiftAbiPath, dylibPath, tbdPath, swiftInterface,
                            platformInfo.Platform.ToString()),
                        outputDirectory, logger);
                    context.ExitCode = 1;
                    return;
                }
            }
        }

        // Gap 2: classify the source framework's native linkage ONCE, HERE — before GenerateBindings
        // below bakes library names into the emitted C#. The probe is a pure function of the bytes at
        // resolution.DylibPath and nothing between resolution and the packaging decision at the end of
        // this method mutates that file, so hoisting it changes nothing except WHEN the answer is
        // known. It used to be probed only after generation, which is exactly why the emitter could
        // not see it: a static `ar` source is force-loaded into the wrapper and dropped from every
        // consumer reference and pack site, yet the emitted P/Invokes still named the vendor module,
        // so the binding imported a library the package does not ship (DllNotFoundException on
        // ordinary API use). The packaging sites at the end of this method reuse this same value.
        var sourceNativeLinkage = resolution != null
            ? NativeLinkageProbe.Detect(resolution.DylibPath, new SystemCommandRunner(), logger)
            : NativeLinkage.Dynamic;

        // Use the provided library name, or fall back to the dylib path
        var runtimeLibraryName = string.IsNullOrWhiteSpace(libraryName) ? dylibPath : libraryName;

        // The emission-time half of the static-merge decision. Derived from the SAME function that
        // gates packaging — ShouldIncludeSourceXcframework returning false IS "the wrapper is the sole
        // carrier" — rather than a parallel re-derivation that could drift from it. The carrier term is
        // the "will be produced" intent (wouldCompileWrapper), matching what the consumer-targets
        // emitter uses: under the SDK's two-pass flow the wrapper is not compiled yet when this
        // generate pass runs.
        var staticMergedModuleName =
            resolution != null
            && !string.IsNullOrWhiteSpace(asyncLibrary)
            && !NativePackagingPolicy.ShouldIncludeSourceXcframework(sourceNativeLinkage, wouldCompileWrapper)
                ? resolution.ModuleName
                : null;
        if (staticMergedModuleName != null)
            logger.LogInformation(
                "Source framework '{Module}' has static native linkage and is force-loaded into wrapper " +
                "'{Wrapper}' — emitted imports for its symbols will name the wrapper, which is the sole " +
                "runtime carrier.",
                staticMergedModuleName, asyncLibrary);

        // Apple SYSTEM frameworks: reduce the embedded library name to the bare framework
        // name (e.g. "CryptoKit") so the per-assembly DllImport resolver maps it to /System
        // on a physical device (see ResolveRuntimeLibraryName for the full rationale). This
        // must run before the GenerateBindings call below, which bakes the name into every
        // emitted [LibraryImport]/LoadFromSymbol string.
        runtimeLibraryName = ResolveRuntimeLibraryName(
            runtimeLibraryName, directModuleName, IsSystemFrameworkTarget(hasXcframework, libraryName));
        var effectiveNamespacePattern = BindingsGenerator.ResolveNamespacePattern(namespacePattern, configPath, logger);

        // Auto-extract symbol graph for doc comments (xcframework mode only)
        symbolGraph = BindingsGenerator.ResolveSymbolGraphPath(symbolGraph, noDocs, resolution, outputDirectory, logger, platformInfo: platformInfo);

        var depModuleNames = GetDependencyModuleNamesForSwiftImports(resolvedDependencies);

        // Validate the --interface-facts-producer flag here (cheap, platform-independent), but DEFER
        // aggregator construction into GenerateBindings. InterfaceFactsAggregator.CreateDefault
        // enforces the macOS-only / host-binary-present invariant by throwing; constructing it here —
        // outside GenerateBindings' try/catch — would surface that expected hard error as an unhandled
        // command exception instead of the structured "logged + ExitCode = 1" failure every other
        // generation error uses. GenerateBindings builds the default aggregator lazily, only when a
        // .swiftinterface is actually aggregated, so an ABI/TBD-only run never requires the host.
        if (!IsValidInterfaceFactsProducer(interfaceFactsProducer))
        {
            logger.LogError(
                "Unknown --interface-facts-producer value '{Flag}'. Expected 'auto' or 'swift-syntax'. " +
                "(The legacy 'regex' producer was removed; interface-facts parsing is SwiftSyntax-only " +
                "and requires macOS.)",
                interfaceFactsProducer);
            // Late-validated flag: the module identity and inputs are already resolved on both
            // modes at this point, so the abort leaves the structured report too.
            BindingsGenerator.EmitFatalExitReport(
                resolution?.ModuleName ?? directModuleName,
                BindingFailureOutcomeKind.InvalidConfiguration,
                "INVALID_CONFIGURATION", RecoveryStage.Parse,
                $"Unknown --interface-facts-producer value '{interfaceFactsProducer}'. " +
                "Expected 'auto' or 'swift-syntax'.",
                new BindingFailureInputPaths(
                    swiftAbiPath, dylibPath, tbdPath, swiftInterface,
                    platformInfo.Platform.ToString()),
                outputDirectory, logger);
            context.ExitCode = 1;
            return;
        }

        // Mixed ObjC+Swift type-resolution bridge (Phase 1): parse the ObjC half BEFORE Swift
        // generation so records synthesized from the ObjC surface (classes → ObjCBridged, NS_ENUM →
        // SimpleEnum) can be registered into the target module's database before Swift resolution
        // runs. A Swift member that names an ObjC type (e.g. FXSDKCoreKit.AccessToken, bound on the
        // ObjC side as `partial interface FXSDKAccessToken`) then resolves to the companion's C# type
        // instead of degrading to object/AnyType or being dropped. The ObjC pipeline is split so this
        // single parse feeds both the bridge here and the companion emission below (FilterAndEmit) —
        // clang runs once. Emission is deferred until after the Swift pass writes swift-types.json
        // (it needs that exclude set to dedup Swift-owned types). A hard Parse failure aborts right
        // here, BEFORE Swift generation: the framework has a known ObjC surface, so a systemic parse
        // failure always fails closed (ShouldAbortForFailedMixedObjC), and running the full Swift
        // pass first would only burn work and leave partial .cs artifacts on disk behind a non-zero
        // exit. On success, mixedBridgeRecords carries the synthesized records into GenerateBindings.
        ObjCParseResult? mixedParse = null;
        IReadOnlyList<TypeRecord>? mixedBridgeRecords = null;
        // Filled by GenerateBindings below: the rawObjCName -> swiftImportName mapping the Swift ABI
        // parse harvested, already vetted down to the renames the companion will actually apply. The
        // mixed companion is emitted after that call and needs it to declare its types under the names
        // Swift gives them; the Swift half's bridge records are re-keyed from the same vetted subset.
        IReadOnlyDictionary<string, string>? swiftObjCImportedTypeNames = null;
        if (hasXcframework && resolution != null && mixedObjcResolution != null)
        {
            var mixedSiblingPaths = XCFrameworkResolver.ResolveSiblingFrameworkSearchPaths(
                xcframeworkPath!, platformTarget, logger, platformInfo: platformInfo);
            // A2: thread the resolved dependency slice dirs (manual --framework-dependency +
            // auto-detected) into the ObjC clang -F search path so a mixed framework whose umbrella
            // header cross-imports a dependency (e.g. FXSDKLoginKit → FXSDKCoreKit) resolves.
            var mixedObjcSearchPaths = MergeObjCFrameworkSearchPaths(
                mixedSiblingPaths,
                SelectObjCDependencySearchPaths(resolvedDependencies, platformTarget));
            mixedParse = ObjCPipeline.Parse(
                mixedObjcResolution, xcframeworkPath!, logger,
                namespacePattern: namespacePattern,
                additionalFrameworkSearchPaths: mixedObjcSearchPaths,
                platformInfo: platformInfo);
            if (mixedParse.ExitCode == 0 && mixedParse.Module != null)
            {
                mixedBridgeRecords = ObjCBridgeRecordFactory.CreateRecords(
                    mixedParse.Module, mixedObjcResolution.ModuleName, mixedParse.ResolvedNamespace, logger);
            }
        }

        // Fail closed before Swift generation. A systemic ObjC parse failure (clang/AST dump,
        // umbrella-header resolution, or the native-symbol eligibility filters) on a framework that
        // HAS an ObjC surface must not degrade to a Swift-only package — that would silently drop the
        // ObjC types AND bypass SWIFTBIND039 (which only fires when metadata still says "Mixed").
        // ShouldAbortForFailedMixedObjC has no permissive escape, so this always aborts; doing it
        // here avoids emitting partial Swift artifacts we would only throw away. Mirrors the pure-ObjC
        // path's context.ExitCode = objcResult.ExitCode propagation.
        if (ShouldAbortForFailedMixedObjC(mixedParse))
        {
            logger.LogError(
                "ObjC pipeline for mixed framework failed (exit {Code}); refusing to emit a " +
                "Swift-only binding that would silently drop the ObjC surface. {Msg}",
                mixedParse!.ExitCode, mixedParse.ErrorMessage ?? "(no detail)");
            // Pre-generation abort with a fully resolved module + inputs: leave the structured
            // report (the same outcome kind as the post-generation mixed-companion abort — both
            // mean the ObjC surface of a mixed framework could not be produced).
            BindingsGenerator.EmitFatalExitReport(
                resolution!.ModuleName, BindingFailureOutcomeKind.MixedObjCSurfaceFailure,
                "MIXED_OBJC_SURFACE_FAILURE", RecoveryStage.Parse,
                $"ObjC pipeline for mixed framework failed (exit {mixedParse.ExitCode}): " +
                (mixedParse.ErrorMessage ?? "(no detail)"),
                new BindingFailureInputPaths(
                    swiftAbiPath, dylibPath, tbdPath, swiftInterface,
                    platformInfo.Platform.ToString()),
                outputDirectory, logger);
            context.ExitCode = mixedParse.ExitCode != 0 ? mixedParse.ExitCode : 1;
            return;
        }

        // The requested wrapper architecture, normalized once here rather than at its post-generation
        // validation site: the direct-mode verify-recover gate below needs it, and computing it twice
        // would let the in-loop compile and the post-loop compile drift onto different slices. The
        // validation itself stays where it is — it also has to reject `all` for direct mode, which
        // needs facts this point does not have yet.
        var wrapperArchNormalized = wrapperArchitectures?.ToLowerInvariant() ?? "simulator";

        // Apple system-framework direct mode's verify-recover gate, shared by both planes below.
        var directLoopMode = IsDirectModeRecoveryLoopTarget(
            hasXcframework, libraryName, skipWrapperCompilation, wrapperArchitectures, directModuleName);

        // Verify-recover: for the default (simulator) xcframework generation path, hand GenerateBindings
        // a compile delegate so it can run the in-emission verify-recover loop — render the module under
        // a denylist, compile the promised simulator slice, attribute any failure to a leaf/accessor unit,
        // withdraw it, and re-render until the wrapper compiles clean or the module fails closed. The loop
        // settles the ON-DISK wrapper source; the command's post-loop compile below is unchanged and
        // recompiles that settled source (primary + extra-arch fold, stripped-symbol reconcile,
        // WrapperSection) exactly as for a non-recovered binding, so the shipped artifact and manifest are
        // byte-identical for a healthy module. The delegate reuses the already-resolved slice (the denylist
        // never changes resolution) and never re-resolves, so it adds no input-resolution decisions; the
        // loop additionally snapshots and restores that report so the finalized manifest is unaffected.
        // `all` runs the loop when the resolved slice is the one CompileAll builds as its primary (the
        // simulator, or the device on a platform without one) and grades the device slice beside it. The
        // device-only wrapper mode keeps the single-emission path (delegate null): a device-only failure
        // still fails the build closed through the unchanged post-loop compile.
        Func<WrapperRecoveryCompileRequest, WrapperCompileDiagnostics>? verifyRecoverCompile = null;
        // The SDK's two-pass flow: this pass only renders the wrapper (--skip-wrapper-compilation) and
        // _CompileSwiftWrapper compiles it later. Without a loop here, one member whose wrapper does not
        // compile fails that later compile, and with it the whole package (SWIFTBIND051), where the
        // repository path withdraws the member and reports it. So this pass runs the same Swift-plane
        // loop against a probe compile of the primary slice, built in a scratch directory from a copy of
        // the rendered sources: the loop settles the on-disk source exactly as it does in the repository
        // path, and nothing the probe builds lands in the SDK's intermediate directory, so the later
        // compile, its fingerprint and the consumer metadata see only the settled source. The C# plane
        // stays off here: the consuming project's own compile grades the C#. The probe compiles the
        // platform's primary slice (SwiftWrapperCompiler.Compile: the simulator where the platform has
        // one), so it runs only when the resolved slice is that slice and the deferred compile builds it
        // too; a device-only resolution or a device-only wrapper keeps the deferred compile as its only
        // grade.
        var sdkDeferredWrapperProbe = skipWrapperCompilation && sdkMode && wouldCompileWrapper
            && resolution != null && xcframeworkPath != null
            && DeferredCompileBuildsProbeSlice(platformInfo.HasSimulatorVariant, resolution.IsSimulatorSlice, wrapperArchNormalized);
        if ((shouldCompileWrapper && resolution != null
                && (wrapperArchNormalized == "simulator"
                    || (wrapperArchNormalized == "all"
                        && DeferredCompileBuildsProbeSlice(platformInfo.HasSimulatorVariant, resolution.IsSimulatorSlice, wrapperArchNormalized))))
            || sdkDeferredWrapperProbe)
        {
            var loopResolution = resolution!;
            // The dependency search paths of the slice the loop compiles. A platform without a simulator
            // (macOS, Mac Catalyst) resolves its dependencies on the device side, as CompileAll's primary
            // compile reads them.
            var loopOnSimulator = platformInfo.HasSimulatorVariant;
            var loopSimDepPaths = resolvedDependencies?
                .Select(d => loopOnSimulator ? d.SimulatorFrameworkSearchPath : d.DeviceFrameworkSearchPath)
                .Where(path => path != null)
                .Select(path => path!)
                .ToList();
            loopSimDepPaths = XCFrameworkResolver.MergeWrapperDependencySearchPaths(
                loopSimDepPaths, xcframeworkPath!,
                loopOnSimulator ? XCFrameworkPlatformTarget.Simulator : XCFrameworkPlatformTarget.Device,
                logger, platformInfo);
            // The dependency collision list the same compile patches with. Only an explicit device-only
            // wrapper compiles that platform's primary slice against the device list.
            var loopDeviceCollisions = !loopOnSimulator && wrapperArchNormalized == "device";

            WrapperCompileDiagnostics CompilePrimarySlice(WrapperRecoveryCompileRequest req, string compileDirectory) =>
                wrapperArchNormalized == "all"
                    ? CompileShippedSlices(req, compileDirectory, WrapperProbeArchitectures.DecidedPrimary(
                        targetArchitectures, loopResolution.SupportedArchitectures, loopResolution.LibraryIdentifier))
                    : CompileSlice(req, compileDirectory, loopResolution);

            // Under `all` the wrapper ships the device slice beside the simulator slice (the SDK's default),
            // so each architecture compiles exactly as the shipping compile builds it: both slices resolved
            // for that architecture and compiled through CompileAll, with its simulator-only guards, its one
            // deployment target, and no device slice when the source has none for that architecture. A
            // member that compiles on the simulator and not on the device is withdrawn on both instead of
            // failing that compile.
            List<string>? loopDeviceDepPaths = null;
            WrapperCompileDiagnostics CompileShippedSlices(
                WrapperRecoveryCompileRequest req, string compileDirectory, string? architecture)
            {
                var resolveDirectory = Directory.CreateTempSubdirectory("swiftbindings-probe-resolve-").FullName;
                try
                {
                    var (simResolution, deviceResolution) = XCFrameworkResolver.ResolveAll(
                        xcframeworkPath!, resolveDirectory, logger, platformInfo: platformInfo,
                        requestedArchitecture: architecture, companionFrameworkPaths: frameworkDependencies);
                    loopDeviceDepPaths ??= XCFrameworkResolver.MergeWrapperDependencySearchPaths(
                        resolvedDependencies?
                            .Where(d => d.DeviceFrameworkSearchPath != null)
                            .Select(d => d.DeviceFrameworkSearchPath!)
                            .ToList(),
                        xcframeworkPath!, XCFrameworkPlatformTarget.Device, logger, platformInfo);
                    var collector = new WrapperSliceCollector();
                    var result = SwiftWrapperCompiler.CompileAll(
                        compileDirectory, simResolution.ModuleName,
                        simResolution, deviceResolution, logger,
                        internalTypeNames: req.InternalTypeNames,
                        simAdditionalSearchPaths: loopSimDepPaths,
                        deviceAdditionalSearchPaths: loopDeviceDepPaths,
                        skipThunkCompilation: skipThunkCompilation,
                        platformInfo: platformInfo,
                        moduleNameForCollision: req.ModuleNameForCollision,
                        nestedTypesInCollidingClass: req.NestedTypesInCollidingClass,
                        swiftInterfacePath: simResolution.SwiftInterfacePath,
                        depModuleNamesForCollisionSimulator: req.DepModuleCollisions.Simulator,
                        depModuleNamesForCollisionDevice: req.DepModuleCollisions.Device,
                        linkFrameworks: linkFrameworks,
                        linkLibraries: linkLibraries,
                        forceLoadDependencies: forceLoadDependencies,
                        collector: collector);
                    return collector.ToDiagnostics(result);
                }
                finally
                {
                    Directory.Delete(resolveDirectory, recursive: true);
                }
            }

            WrapperCompileDiagnostics CompileSlice(
                WrapperRecoveryCompileRequest req, string compileDirectory, XCFrameworkResolution sliceResolution)
            {
                var collector = new WrapperSliceCollector();
                var result = SwiftWrapperCompiler.Compile(
                    compileDirectory, sliceResolution.ModuleName,
                    sliceResolution.FrameworkSearchPath, sliceResolution.DylibPath, logger,
                    internalTypeNames: req.InternalTypeNames,
                    additionalFrameworkSearchPaths: loopSimDepPaths,
                    platformInfo: platformInfo,
                    moduleNameForCollision: req.ModuleNameForCollision,
                    nestedTypesInCollidingClass: req.NestedTypesInCollidingClass,
                    swiftInterfacePath: sliceResolution.SwiftInterfacePath,
                    skipThunkCompilation: skipThunkCompilation,
                    resolvedArchitecture: sliceResolution.SelectedArchitecture,
                    depModuleNamesForCollision: loopDeviceCollisions
                        ? req.DepModuleCollisions.Device
                        : req.DepModuleCollisions.Simulator,
                    linkFrameworks: linkFrameworks,
                    linkLibraries: linkLibraries,
                    forceLoadDependencies: forceLoadDependencies,
                    collector: collector);
                return collector.ToDiagnostics(result);
            }

            // Every architecture the shipped wrapper is built for is graded, not only the resolved one:
            // a member that compiles on arm64 and not on x86_64 is withdrawn on both, with its row,
            // instead of failing the later fold (an explicit list) or shipping without x86_64 (auto).
            // An extra architecture compiles in its own scratch copy against its own resolution of the
            // same slice; the loop's snapshot of the input-resolution report discards what that
            // resolution records.
            var probeArchitectures = WrapperProbeArchitectures.Plan(
                loopResolution.SelectedArchitecture, targetArchitectures,
                loopResolution.SupportedArchitectures, loopResolution.LibraryIdentifier);

            WrapperCompileDiagnostics CompileExtraArchitecture(WrapperRecoveryCompileRequest req, string architecture) =>
                SdkWrapperProbe.Run(req, (probeReq, compileDirectory) =>
                {
                    if (wrapperArchNormalized == "all")
                        return CompileShippedSlices(probeReq, compileDirectory, architecture);
                    var resolveDirectory = compileDirectory + ".resolve";
                    try
                    {
                        var archResolution = XCFrameworkResolver.Resolve(
                            xcframeworkPath!, resolveDirectory,
                            loopResolution.IsSimulatorSlice ? XCFrameworkPlatformTarget.Simulator : XCFrameworkPlatformTarget.Device,
                            logger, platformInfo: platformInfo, requestedArchitecture: architecture,
                            companionFrameworkPaths: frameworkDependencies);
                        return CompileSlice(probeReq, compileDirectory, archResolution);
                    }
                    finally
                    {
                        if (Directory.Exists(resolveDirectory))
                            Directory.Delete(resolveDirectory, recursive: true);
                    }
                }, logger);

            // The loop's resolved slice compiles as the primary; any other architecture of the decided
            // set, including a primary the slice did not resolve to (an explicit x86_64-only list on a
            // universal simulator slice), compiles against its own resolution. Under `all` the plan's first
            // architecture is the primary, pinned as shipping pins it, whichever one the slice resolved to.
            verifyRecoverCompile = req => WrapperProbeArchitectures.Probe(
                probeArchitectures,
                architecture => !WrapperProbeArchitectures.IsPrimaryPass(
                        architecture, probeArchitectures, loopResolution.SelectedArchitecture,
                        compilesBothSlices: wrapperArchNormalized == "all")
                    ? CompileExtraArchitecture(req, architecture)
                    : sdkDeferredWrapperProbe
                        ? SdkWrapperProbe.Run(req, CompilePrimarySlice, logger)
                        : CompilePrimarySlice(req, req.OutputDirectory),
                logger);
        }
        else if (directLoopMode)
        {
            // The same Swift-plane loop for Apple system-framework direct mode. There is no resolved
            // xcframework slice to hang it on, but every input the wrapper compile needs is already
            // derivable here: the module name was peeked out of the ABI JSON, the -F target is the
            // .tbd's grandparent directory (<SDK>/.../<Module>.framework/<Module>.tbd), and the compile
            // slice follows the requested wrapper architecture. Wiring it gives direct mode the contract
            // xcframework mode already honours — a wrapper-compile error is attributed to a
            // leaf/accessor unit, that unit is withdrawn as a named skip, the wrapper is re-rendered,
            // and generation completes with a partial binding. Without it a single member that fails to
            // compile takes the whole framework down with an unattributed wrapper-compile failure: no
            // rounds, no named units, no partial binding.
            //
            // As in xcframework mode the loop settles only the ON-DISK wrapper source; the post-loop
            // direct compile below is unchanged and recompiles that settled source with the full
            // primary + extra-arch fanout, so a module that compiles clean on the first render sees an
            // identical artifact and the loop is a no-op.
            // A .tbd not laid out as <Module>.framework/<Module>.tbd yields no -F target. Leave the
            // delegate null and let the post-loop direct branch raise its existing
            // INVALID_WRAPPER_CONFIGURATION report rather than duplicate that diagnostic here.
            var directLoopSearchPath = TryDeriveDirectFrameworkSearchPath(tbdPath);
            if (directLoopSearchPath != null)
            {
                // Both wrapper-arch values fall back to the device slice on platforms with no simulator
                // variant (macOS, Mac Catalyst) — the same choice the post-loop branch makes.
                var directLoopSlice = wrapperArchNormalized == "device"
                    ? platformInfo.DeviceSlice
                    : platformInfo.GetSlice(true);

                // …and the same CPU-arch decision, so the loop grades the architecture the shipped
                // wrapper is actually built for. A slice left at its default arch would let an
                // arch-specific compile error be judged on the wrong slice. A decision that cannot be
                // made keeps the default and lets the post-loop branch raise the one diagnostic for it,
                // which is why this call is made with a silent logger.
                IReadOnlyList<string> directLoopExtraArchs = Array.Empty<string>();
                if (DecideDirectWrapperArchitectures(
                        targetArchitectures, platformInfo,
                        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                        out _, out var directLoopPrimaryArch, out var decidedExtraArchs) == DirectWrapperArchOutcome.Decided)
                {
                    if (!string.IsNullOrEmpty(directLoopPrimaryArch))
                        directLoopSlice = directLoopSlice.WithArchitecture(directLoopPrimaryArch);
                    directLoopExtraArchs = decidedExtraArchs;
                }

                var directLoopModuleName = directModuleName!;

                // Every architecture the post-loop compile folds into the shipped wrapper is graded, so
                // a member that compiles on one and not another is withdrawn on all of them with its
                // row rather than failing the fold. An extra architecture compiles in a scratch copy, as
                // the SDK's probe does; the same natural-architecture filter as the post-loop compile
                // keeps out an architecture the slice cannot build.
                var probeArchitectures = WrapperProbeArchitectures.PlanForSlice(
                    directLoopSlice.Architecture, directLoopPrimaryArch, directLoopExtraArchs,
                    BindingsGenerator.GetAppleFrameworkSliceNaturalArchs(directLoopSlice));

                // The wrapper also ships the platform's other slice whenever the SDK binds the framework
                // (its second-slice step builds it from this render) or this run collects the lowering
                // receipt (the post-loop compile builds both slices): the simulator, at every decided
                // architecture it can build, beside a device-first slice; the device beside a simulator
                // one. Each is graded in its own SDK's copy of the framework, as the post-loop compile
                // resolves it, so a member that fails only there (the Intel simulator pass of a
                // device-first run) is withdrawn on every slice instead of failing that build.
                var directOtherSlice = WrapperProbeArchitectures.OtherShippedSlice(
                    platformInfo.HasSimulatorVariant, directLoopSlice.IsSimulator, sdkMode,
                    collectsLoweringEvidence: !string.IsNullOrWhiteSpace(collectSwiftLoweringEvidence));
                var simulatorSlice = platformInfo.GetSlice(true);
                var directProbePasses = WrapperProbeArchitectures.PlanForAppleFramework(
                    probeArchitectures, directOtherSlice, directLoopPrimaryArch, directLoopExtraArchs,
                    simulatorSlice.Architecture, BindingsGenerator.GetAppleFrameworkSliceNaturalArchs(simulatorSlice),
                    platformInfo.DeviceSlice.Architecture);
                (XCFrameworkResolution Sim, Func<string, XCFrameworkResolution?> SimFor, XCFrameworkResolution? Device)? directOtherResolutions = null;
                string? directOtherUnresolved = null;

                WrapperCompileDiagnostics CompileDirectSlice(
                    WrapperRecoveryCompileRequest req, string compileDirectory, SliceVariant slice,
                    string searchPath, string sliceTbd, string? sliceInterface)
                {
                    var collector = new WrapperSliceCollector();
                    var result = SwiftWrapperCompiler.CompileSlice(
                        compileDirectory, directLoopModuleName,
                        searchPath, sliceTbd, slice, logger,
                        internalTypeNames: req.InternalTypeNames,
                        moduleNameForCollision: req.ModuleNameForCollision,
                        nestedTypesInCollidingClass: req.NestedTypesInCollidingClass,
                        swiftInterfacePath: sliceInterface,
                        skipThunkCompilation: skipThunkCompilation,
                        collector: collector);
                    return collector.ToDiagnostics(result);
                }

                // A pass on the other slice resolves the framework in that slice's SDK once per run. A
                // slice that cannot be resolved throws, which leaves it to the build that ships it.
                WrapperCompileDiagnostics CompileOtherSlice(
                    WrapperRecoveryCompileRequest req, string compileDirectory, WrapperProbePass pass)
                {
                    if (directOtherResolutions is null && directOtherUnresolved is null)
                    {
                        directOtherResolutions = ResolveAppleFrameworkSlices(
                            directLoopModuleName, swiftAbiPath!, tbdPath!, directLoopSlice, platformInfo, logger, out var why);
                        directOtherUnresolved = directOtherResolutions is null ? why ?? "unresolved" : null;
                    }
                    var resolutions = directOtherResolutions
                        ?? throw new InvalidOperationException($"the {pass.Slice} slice cannot be resolved ({directOtherUnresolved})");
                    var resolution = pass.Slice == WrapperProbeArchitectures.DeviceSlice
                        ? resolutions.Device
                        : resolutions.SimFor(pass.Architecture);
                    if (resolution is null)
                        throw new InvalidOperationException($"the {pass.Label} slice cannot be resolved");
                    var variant = (pass.Slice == WrapperProbeArchitectures.DeviceSlice ? platformInfo.DeviceSlice : simulatorSlice)
                        .WithArchitecture(resolution.SelectedArchitecture);
                    return CompileDirectSlice(
                        req, compileDirectory, variant, resolution.FrameworkSearchPath, resolution.TbdPath, resolution.SwiftInterfacePath);
                }

                verifyRecoverCompile = req => WrapperProbeArchitectures.Probe(
                    directProbePasses,
                    pass => pass.Slice is not null
                        ? SdkWrapperProbe.Run(req,
                            (probeReq, compileDirectory) => CompileOtherSlice(probeReq, compileDirectory, pass),
                            logger)
                        : pass != directProbePasses[0]
                            ? SdkWrapperProbe.Run(req,
                                (probeReq, compileDirectory) => CompileDirectSlice(
                                    probeReq, compileDirectory, directLoopSlice.WithArchitecture(pass.Architecture),
                                    directLoopSearchPath, tbdPath!, swiftInterface),
                                logger)
                            : CompileDirectSlice(req, req.OutputDirectory, directLoopSlice, directLoopSearchPath, tbdPath!, swiftInterface),
                    logger);
            }
        }

        // C# verify-recover, which extends the Swift loop above into a JOINT fixed-point over both
        // planes. This delegate emits the binding csproj for the CURRENT render and runs the
        // MSBuild+SARIF C# verifier; a C# compile error is attributed (via the C#-plane interval map) to
        // a leaf/accessor recovery unit and fed into the monotonic denylist, so the next round
        // re-renders, drops the C# culprit, and re-verifies. Where the command also emits a
        // consumer-facing csproj it follows with an unchanged post-loop csproj emit +
        // VerifyGeneratedCSharp ship gate over the settled source, so there the loop only ever REDUCES
        // what reaches that fail-closed gate.
        // Enabled when the emitted C# is companion-free (CanVerifyCSharpInLoop): the in-loop verification
        // csproj sets ObjCProjectFileName = null, so a binding whose C# references a bridged ObjC companion
        // assembly (built only AFTER GenerateBindings returns) can't be verified in-loop and keeps the
        // post-loop publication gate (fail-closed) unchanged. A "potential mixed" framework whose ObjC
        // bridge filtered to zero records (an umbrella header re-exporting only Swift) emits no companion
        // reference and IS verified in-loop.
        Func<IReadOnlySet<RecoveryUnitId>, CSharpVerificationResult>? verifyRecoverCsharp = null;
        // Hoisted so the post-generation SDK-mode cleanup below can name the same file the delegate
        // writes; null whenever no C# leg runs.
        string? csharpVerificationCsprojPath = null;
        if (CanVerifyCSharpInLoop(
                (verifyRecoverCompile != null && !sdkDeferredWrapperProbe) || directLoopMode,
                noVerifyCSharp, mixedObjcResolution, mixedBridgeRecords))
        {
            // Both modes verify the same artifact — the emitted C# for this module, built through the
            // csproj BindingProjectEmitter writes under the module's default package id. What differs is
            // only where the module identity and its metadata come from: a resolved xcframework slice, or
            // (direct mode) the ABI-peeked module name plus the .tbd's containing .framework, whose
            // Info.plist layout Extract reads exactly as it reads a packaged slice.
            var csharpModuleName = resolution?.ModuleName ?? directModuleName!;
            XCFrameworkMetadata? csharpMetadata = null;
            NativeLinkage? csharpNativeLinkage = null;
            var csharpRepoRoot = MsbuildSarifCSharpVerifier.TryFindSwiftBindingsRepoRoot();
            var csharpCsprojPath = Path.Combine(
                outputDirectory, $"{platformInfo.GetDefaultSwiftPackageId(csharpModuleName)}.csproj");
            csharpVerificationCsprojPath = csharpCsprojPath;

            // Verification caching — the economics layer for the loop's single most expensive stage, the
            // external dotnet build the Roslyn/MSBuild probe runs (measured ~0.9s warm / ~1.6s cold per
            // probe, versus ~0.4s for the swiftc wrapper probe and ~0.25s to render). WHEN the fingerprint
            // captures every input to the verify verdict, a hit returns the exact verdict a miss would, so
            // the loop's decisions — and therefore the settled source, the published artifacts, and the
            // report — are byte-identical whether reused or recomputed. It does NOT yet capture every
            // inherited MSBuild input (see the opt-in note below), so a stale hit can diverge from an
            // uncached run — which is exactly why the cache is opt-in. The authoritative post-loop
            // publication gate always re-runs uncached, keeping the cache strictly subordinate.
            //
            // The cache never runs in repo/dev mode (csharpRepoRoot != null): there the verify links the
            // IN-TREE Swift.Runtime, whose source is NOT a fingerprint input, so an edit there would change
            // the verdict without changing the key — our own gates must always recompute. In package/
            // consumer mode it is furthermore OPT-IN (CreateIfEnabled → non-null only when the operator sets
            // an explicit SWIFTBINDINGS_VERIFY_CACHE root), never default-on. The reason is that even in
            // package mode the fingerprint keys the emitted .cs, the verification csproj, and the
            // ABI/toolchain/generator/denylist inputs, but NOT every input MSBuild inherits into the verify
            // compile (a parent Directory.Build.props/.targets, Directory.Packages.props, nuget.config) nor
            // the resolved runtime package body (the SwiftBindings.Runtime PackageReference version range
            // floats across patch releases — its version text is in the csproj, its resolved contents are
            // not). A shared cache dir could therefore serve a stale verdict across two runs differing only
            // in one of those — never shipping a broken binding, since the authoritative post-loop
            // publication gate always re-verifies uncached, but risking an unnecessary API withdrawal that
            // diverges from an uncached run. Until the key provably covers those inputs, requiring an
            // explicit root confines the cache to an operator who owns the environment and its lifetime;
            // completing the key so it can default on is tracked in src/docs/Future/notes/recovery.md.
            // A run-scoped verification feed is NOT part of the fingerprint key (the key covers the emitted
            // .cs, the csproj, and the ABI/toolchain/generator/denylist inputs — not the feed's contents),
            // so a cached verdict could go stale the moment a sibling is (re)packed into the feed. Disable
            // the cache whenever a feed is in play rather than serve a verdict the key cannot vouch for.
            // SDK mode disables it for the same reason from the other direction: the "cache is strictly
            // subordinate" argument rests on the post-loop publication gate re-verifying uncached, and SDK
            // mode emits no consumer csproj and runs no such gate — the loop's verdict is the only one, so
            // a stale hit would be authoritative and could withdraw API on a verdict nothing re-checks.
            var verificationCache = csharpRepoRoot == null && !sdkMode
                    && string.IsNullOrEmpty(verificationPackageFeed)
                ? VerificationCache.CreateIfEnabled(logger)
                : null;
            // The generator's own module version id: rebuilding the generator changes it, so any generator
            // edit invalidates every cached verdict by key construction (no stale verdict after a rebuild).
            var generatorVersion = System.Reflection.Assembly
                .GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString();
            // The .NET SDK version driving the build — resolved once, lazily, only if the cache is live.
            string? toolchainId = null;
            string ResolveToolchainId()
            {
                if (toolchainId != null)
                    return toolchainId;
                var sdk = string.Empty;
                try
                {
                    var (_, stdout, _) = new SystemCommandRunner().Run("dotnet", "--version", 30000);
                    sdk = (stdout ?? string.Empty).Trim();
                }
                catch { /* an unknown SDK id just widens the key conservatively */ }
                toolchainId = sdk + "|" + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
                return toolchainId;
            }

            verifyRecoverCsharp = denylist =>
            {
                // Metadata and native linkage are pure reads of the source framework — render-independent,
                // so resolve them once. The supplement reference set and the emitted .cs change with each
                // render, so re-emit the verification csproj every round from the CURRENT
                // AppleSupplementReferences state (a withdrawal only ever shrinks it, so the reference set
                // is a sound superset of the shipped one — no CS0234 false positive, only an unused ref).
                // Direct mode has no source xcframework and no source dylib to probe: the binary lives
                // on-device under /System/Library/Frameworks and dyld resolves it at runtime, so the
                // shipped csproj emits no source NativeReference and leaves the linkage at its default.
                // Mirror that here — the in-loop csproj must present the same managed-compile inputs the
                // publication gate will, or the loop would grade the render against a different project
                // than the one that ships.
                csharpMetadata ??= resolution != null
                    ? XCFrameworkMetadataExtractor.Extract(
                        resolution.DylibPath, resolution.XCFrameworkPath,
                        csharpModuleName, logger, platformInfo: platformInfo)
                    : XCFrameworkMetadataExtractor.Extract(
                        tbdPath, xcframeworkPath: "", csharpModuleName, logger, platformInfo: platformInfo);
                csharpNativeLinkage ??= resolution != null
                    ? NativeLinkageProbe.Detect(resolution.DylibPath, new SystemCommandRunner(), logger)
                    : NativeLinkage.Dynamic;

                var prototypeCsproj = EmitAppleSupplementPrototype(
                    appleSupplementPrototypeDir, platformInfo, swiftRuntimeVersion,
                    csharpMetadata.EffectiveMinimumOSVersion, logger);

                var frameworkName = BindingsGenerator.InferFrameworkName(
                    resolution?.DylibPath ?? tbdPath, csharpModuleName);
                var csharpNamespaceResolver = new NamespacePatternResolver(effectiveNamespacePattern, frameworkName);

                // Verification csproj: the managed-compile-relevant inputs match the shipped csproj
                // (dependencies, supplement reference, native linkage, metadata TFM/min-OS, namespace).
                // The native/resource concerns that do NOT affect the managed C# compile — the
                // wrapper/bridge NativeReferences (Exists()-guarded, and the wrapper isn't packaged yet
                // inside the loop) and bundle resources — are left off; the C# compiles identically.
                BindingProjectEmitter.Emit(new BindingProjectEmitterOptions
                {
                    OutputDirectory = outputDirectory,
                    ModuleName = csharpModuleName,
                    Metadata = csharpMetadata,
                    SourceXCFrameworkPath = resolution?.XCFrameworkPath,
                    SourceNativeLinkage = csharpNativeLinkage.Value,
                    WrapperXCFrameworkPath = null,
                    BridgeXCFrameworkPath = null,
                    HasBridgeSwift = false,
                    SwiftRuntimeVersion = swiftRuntimeVersion,
                    Dependencies = resolvedDependencies,
                    ResolvedNamespace = csharpNamespaceResolver.ResolveNamespace(csharpModuleName),
                    ObjCProjectFileName = null,
                    PlatformInfo = platformInfo,
                    EmitsAppleSupplementReference = AppleSupplementReferences.Any,
                    AppleSupplementVersion = appleVersion,
                    AppleSupplementPrototypeProjectPath = prototypeCsproj,
                    AppleSiblingPackageReferences = ResolveSiblingAppleBindingPackages(
                        csharpModuleName, appleVersion, logger),
                }, logger);

                // With the verification csproj now on disk, the fingerprint keys the dotnet build's verdict
                // on (input ABI facts, toolchain, generator version, the emitted C# it compiles, denylist).
                // These are the components the key captures — NOT the complete MSBuild input set (a parent
                // Directory.Build.props/.targets, Directory.Packages.props, nuget.config, and the resolved
                // runtime package body are inherited but unkeyed; see the opt-in note above), which is why
                // the cache only runs when the operator opts in to a root it controls.
                // Fingerprint those and reuse a prior verdict when they match; the settled-plan component is
                // the emitted-source hash, which the compiler actually sees and which fully materializes the
                // denylist (a withdrawn member is absent from it), while the explicit denylist makes that
                // dependence direct. obj/ and bin/ intermediates are excluded — they are build outputs, not
                // the source under test.
                if (verificationCache != null)
                {
                    var abiFacts = File.Exists(swiftAbiPath)
                        ? File.ReadAllBytes(swiftAbiPath)
                        : System.Array.Empty<byte>();
                    var objSep = $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}";
                    var binSep = $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}";
                    var planFiles = Directory
                        .EnumerateFiles(outputDirectory, "*.cs", SearchOption.AllDirectories)
                        .Where(p => !p.Contains(objSep, StringComparison.Ordinal) &&
                                    !p.Contains(binSep, StringComparison.Ordinal))
                        .Append(csharpCsprojPath);
                    var settledPlan = VerificationFingerprint.HashFiles(planFiles);
                    var fingerprint = VerificationFingerprint.Compute(
                        abiFacts, ResolveToolchainId(), generatorVersion, settledPlan,
                        denylist.Select(u => u.ToString()));

                    if (verificationCache.TryGet(fingerprint, out var cachedResult))
                    {
                        logger.LogInformation(
                            "SWIFTBIND118: C# verification cache hit ({Fp}); reusing the prior verdict and " +
                            "skipping the dotnet build.", fingerprint[..12]);
                        return cachedResult;
                    }

                    var freshResult = MsbuildSarifCSharpVerifier.Verify(
                        csharpCsprojPath, new SystemCommandRunner(), csharpRepoRoot, logger: logger,
                        verificationPackageFeed: verificationPackageFeed);
                    verificationCache.Store(fingerprint, freshResult);
                    return freshResult;
                }

                return MsbuildSarifCSharpVerifier.Verify(
                    csharpCsprojPath, new SystemCommandRunner(), csharpRepoRoot, logger: logger,
                    verificationPackageFeed: verificationPackageFeed);
            };
        }

        // Advisory-only sidecar: the dependency-first module order + real import edges for an
        // orchestrator that packs multi-module siblings into a run-scoped verification feed. Never
        // fails generation — a write error is logged and ignored.
        if (!string.IsNullOrEmpty(emitInputGraphPath))
        {
            WriteInputGraphSidecar(
                emitInputGraphPath,
                primaryModuleName: resolution?.ModuleName ?? directModuleName,
                primarySwiftInterfacePath: swiftInterface,
                primaryDylibPath: dylibPath,
                primaryAbiJsonPath: swiftAbiPath,
                primaryTbdPath: tbdPath,
                primaryXcframeworkPath: xcframeworkPath,
                resolvedDependencies: resolvedDependencies,
                logger: logger);
        }

        // The wrapper identity every module of this run records: the copy it is generated for and the
        // SDK its surface comes from, fixed before anything is emitted (SwiftWrapperIdentityFormat).
        WrapperIdentityEmission.Current = ResolveWrapperIdentityContext(platformInfo, new SystemCommandRunner(), logger);

        // Load-safety P2: floor the members the generating SDK adds without a floor that the OS symbol
        // inventory's older OS does not ship.
        OsSymbolFloorContext? osSymbolFloors;
        try
        {
            osSymbolFloors = OsSymbolFloorContext.ResolveForGeneration(osSymbolInventoryPath, resolution?.ModuleName ?? directModuleName,
                platformInfo, IsSystemFrameworkTarget(hasXcframework, libraryName), new SystemCommandRunner(), logger);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            logger.LogError("Error: could not read --os-symbol-inventory '{Path}': {Message}", osSymbolInventoryPath, ex.Message);
            context.ExitCode = 1;
            return;
        }

        var simulatorOnlySymbols = hasXcframework && resolution is { IsSimulatorSlice: true }
            ? DetectSimulatorOnlySymbols(xcframeworkPath!, resolution, platformInfo, frameworkDependencies, logger)
            : null;

        var success = BindingsGenerator.GenerateBindings(swiftAbiPath, dylibPath, tbdPath, outputDirectory, runtimeLibraryName, asyncLibrary, swiftInterface, symbolGraph, bridgeHints, effectiveNamespacePattern, logger, loggerFactory, out var internalTypeNames, out var moduleNameForCollision, out var nestedTypesInCollidingClass, out var depModuleCollisions, dependencyModuleNames: depModuleNames, moduleDatabasePaths: moduleDatabases, resolvedDependencies: resolvedDependencies, platform: platformInfo.Platform, keepBuiltinDatabaseForTargetModule: keepBuiltinDatabase, descriptorAssemblyNameOverride: assemblyNameOverride, swiftRuntimeVersion: swiftRuntimeVersion, objcBridgeRecords: mixedBridgeRecords, compileWrapper: verifyRecoverCompile, verifyRecoverCsharp: verifyRecoverCsharp, staticMergedModuleName: staticMergedModuleName, asyncPatternManifestPath: asyncPatternManifest, vetObjCImportedTypeNames: names => swiftObjCImportedTypeNames =
                mixedParse?.Module == null
                    ? names
                    : ObjCSwiftImportNameRewriter.AcceptRenames(
                        mixedParse.Module, names, mixedParse.ResolvedNamespace, logger),
                osSymbolFloors: osSymbolFloors, simulatorOnlySymbols: simulatorOnlySymbols);

        // In SDK mode the loop's verification csproj is a pure proxy: the C# it grades is compiled by
        // the CONSUMING project, and no branch below emits a consumer-facing csproj here. Every other
        // mode either ships that csproj or re-emits it for the post-loop publication gate, so only this
        // mode is left with a stray project file — plus the bin/obj the verification build drops — sitting
        // in the SDK's intermediate directory alongside the .cs it does ship. Nothing in the SDK globs
        // them today, but a project file under a directory a consumer's tooling walks is a trap worth not
        // laying. Best-effort: a cleanup failure is never a generation failure.
        if (sdkMode && verifyRecoverCsharp != null)
            RemoveInLoopVerificationScaffolding(outputDirectory, csharpVerificationCsprojPath, logger);

        if (!success)
        {
            context.ExitCode = 1;
            return;
        }

        // From here on, generation itself SUCCEEDED — which also cleared any stale
        // binding-failure-report.json from the output directory. Every nonzero exit below is a
        // post-generation gate, so each must write the structured report itself, or the artifact
        // contract — "report present ⇔ the last generation into this directory failed" — silently
        // breaks on exactly these paths.
        var failureReportModule = resolution?.ModuleName ?? directModuleName;
        var failureReportInputs = new BindingFailureInputPaths(
            swiftAbiPath, dylibPath, tbdPath, swiftInterface, platformInfo.Platform.ToString());
        void EmitCommandFailureReport(
            BindingFailureOutcomeKind kind, string reasonCode, RecoveryStage stage, string? evidence) =>
            BindingsGenerator.EmitFatalExitReport(
                failureReportModule, kind, reasonCode, stage, evidence,
                failureReportInputs, outputDirectory, logger);

        // Finding 50: fail-closed on a degraded input edge under --strict-inputs (the CI compile
        // gate). The input-resolution report (slice fallback, missing swiftinterface, ABI-JSON
        // fallback, ambiguous/synthesized TBD, degraded auto-detected dependency) was recorded
        // during XCFrameworkResolver.Resolve and dependency parsing; surfacing it as a fatal
        // error here closes the "graceful-to-a-fault" gap where a silently-substituted input
        // shrank the API surface but still exited 0. On this Swift path GenerateBindings (above)
        // has already persisted the full decision list (Info plus degradations) to the
        // inputResolution section of binding-artifact-manifest.json; this gate logs each
        // degradation as a SWIFTBIND027 line and escalates only the *degradations* to a failure.
        if (FailStrictInputsWithReport(
                strictInputs, failureReportModule, failureReportInputs, outputDirectory, logger))
        {
            context.ExitCode = 1;
            return;
        }

        // Every member --swift-bridge-route named must have come out bridged: a request that did not
        // take would leave the qualification fixture on another route while the run reports success.
        if (SwiftBridgeRouteRequests.Unsatisfied() is { IsEmpty: false } unrouted)
        {
            foreach (var failure in unrouted)
                logger.LogError("Error: --swift-bridge-route {Failure}", failure);
            EmitCommandFailureReport(
                BindingFailureOutcomeKind.InvalidConfiguration, "SWIFT_BRIDGE_ROUTE_NOT_TAKEN",
                RecoveryStage.Emit, string.Join("\n", unrouted));
            context.ExitCode = 1;
            return;
        }

        // Persist wrapper compilation context for --compile-wrapper-only mode.
        if (hasXcframework)
        {
            BindingsGenerator.SaveWrapperContext(outputDirectory, internalTypeNames, moduleNameForCollision, nestedTypesInCollidingClass, depModuleCollisions, logger);
        }

        // Validate --wrapper-architectures (normalized above, before the verify-recover wiring).
        if (wrapperArchNormalized != "simulator" && wrapperArchNormalized != "device" && wrapperArchNormalized != "all")
        {
            logger.LogError("Error: Invalid --wrapper-architectures '{Value}'. Valid values: 'simulator', 'device', 'all'.", wrapperArchitectures);
            EmitCommandFailureReport(
                BindingFailureOutcomeKind.WrapperCompileFailure, "INVALID_WRAPPER_CONFIGURATION",
                RecoveryStage.SwiftCompile,
                $"Invalid --wrapper-architectures '{wrapperArchitectures}'. Valid values: 'simulator', 'device', 'all'.");
            context.ExitCode = 1;
            return;
        }

        // Detect system-framework intent in direct mode. The new direct-mode wrapper-compile
        // and csproj-emit branches assume an Apple SDK framework whose binary lives on-device
        // under /System/Library/Frameworks/ and resolves at runtime via dyld @rpath. That
        // assumption only holds when -l explicitly points there. For non-system manual
        // workflows (a local third-party .framework, a custom dylib path), preserve the
        // pre-existing behavior: emit C# bindings + Wrapper.swift only, no auto wrapper
        // compilation, no csproj — the user owns the build harness in that case.
        var isSystemFrameworkTarget = IsSystemFrameworkTarget(hasXcframework, libraryName);

        // Direct/system-framework mode: wrapper compilation is gated only on
        // --skip-wrapper-compilation. There is no slice-availability check (no xcframework).
        // Multi-arch (`all`) requires both simulator and device swiftinterfaces; the direct
        // CLI only accepts a single -s, so reject `all` here with a clear error rather than
        // silently producing one slice.
        if (isSystemFrameworkTarget)
        {
            if (wrapperArchNormalized == "all")
            {
                logger.LogError(
                    "Error: --wrapper-architectures all is not supported in direct mode. " +
                    "Pass 'simulator' or 'device' (default: simulator) and rerun the generator " +
                    "once per slice with the matching swiftinterface (-s).");
                EmitCommandFailureReport(
                    BindingFailureOutcomeKind.WrapperCompileFailure, "INVALID_WRAPPER_CONFIGURATION",
                    RecoveryStage.SwiftCompile,
                    "--wrapper-architectures all is not supported in direct mode; pass 'simulator' or 'device'.");
                context.ExitCode = 1;
                return;
            }
            shouldCompileWrapper = !skipWrapperCompilation;
        }

        // Compile Swift wrapper (xcframework mode only)
        SwiftWrapperCompilationResult? compilationResult = null;
        if (shouldCompileWrapper && resolution != null)
        {
            // Collect additional -F search paths from framework dependencies
            var simDepPaths = resolvedDependencies?
                .Where(d => d.SimulatorFrameworkSearchPath != null)
                .Select(d => d.SimulatorFrameworkSearchPath!)
                .ToList();
            var deviceDepPaths = resolvedDependencies?
                .Where(d => d.DeviceFrameworkSearchPath != null)
                .Select(d => d.DeviceFrameworkSearchPath!)
                .ToList();

            // Gap (a): mirror ABI extraction's co-located sibling auto-detection on the wrapper
            // compile, so a companion xcframework dropped next to the source resolves its module
            // for swiftc just as it already does for ABI generation. Explicit --framework-dependency
            // paths keep priority; siblings are merged in.
            var simDepPathsMerged = XCFrameworkResolver.MergeWrapperDependencySearchPaths(
                simDepPaths, xcframeworkPath!, XCFrameworkPlatformTarget.Simulator, logger, platformInfo);
            var deviceDepPathsMerged = XCFrameworkResolver.MergeWrapperDependencySearchPaths(
                deviceDepPaths, xcframeworkPath!, XCFrameworkPlatformTarget.Device, logger, platformInfo);
            simDepPaths = simDepPathsMerged;
            deviceDepPaths = deviceDepPathsMerged;

            Exception? compilationException = null;

            // CPU target arch(es) — mirrors the --compile-wrapper-only fast path so the standalone
            // generation path honors --target-architectures identically: "auto" matches the source
            // slice's coverage (fat iff the source is fat), an explicit list fails loud (SWIFTBIND052)
            // on a missing arch, and empty/unset keeps the historical single arm64-preference pass.
            var autoMatchSource = string.Equals(targetArchitectures?.Trim(), "auto", StringComparison.OrdinalIgnoreCase);
            List<string> requestedArchs;
            if (autoMatchSource)
            {
                requestedArchs = new List<string>();
            }
            else
            {
                var parsed = BindingsGenerator.ParseTargetArchitectures(targetArchitectures, logger);
                if (parsed == null)
                {
                    EmitCommandFailureReport(
                        BindingFailureOutcomeKind.WrapperCompileFailure, "INVALID_WRAPPER_CONFIGURATION",
                        RecoveryStage.SwiftCompile,
                        $"--target-architectures '{targetArchitectures}' contains an invalid architecture token.");
                    context.ExitCode = 1; // invalid arch token already logged
                    return;
                }
                requestedArchs = parsed;
            }

            var (autoBasisArchs, autoBasisSliceId) = BindingsGenerator.ResolveAutoArchBasis(
                resolution, xcframeworkPath!, outputDirectory, platformTarget, wrapperArchNormalized,
                platformInfo, logger, companionFrameworkPaths: frameworkDependencies);
            if (!BindingsGenerator.TryDecideWrapperArchitectures(
                    autoMatchSource, requestedArchs, autoBasisArchs, autoBasisSliceId,
                    logger, out var primaryArch, out var extraArchs))
            {
                EmitCommandFailureReport(
                    BindingFailureOutcomeKind.WrapperCompileFailure, "SWIFTBIND052",
                    RecoveryStage.SwiftCompile,
                    "An explicitly requested wrapper architecture is missing from the source slice; " +
                    "see the SWIFTBIND052 diagnostics above.");
                context.ExitCode = 1; // explicit arch missing from source — already logged (SWIFTBIND052)
                return;
            }

            // The module's lowering receipt, read from the IR of the wrapper each compile pass builds, as
            // the --compile-wrapper-only pass reads it. A relink with the bridges replaces it with a
            // verification of the passes against that receipt.
            var loweringPlatform = LoweringPlatform(platformInfo);
            SwiftWrapperLoweringEvidence? lowering = null;
            string? loweringNotCollected = null;
            if (!string.IsNullOrWhiteSpace(collectSwiftLoweringEvidence))
            {
                try
                {
                    lowering = SwiftWrapperLoweringEvidence.Begin(
                        collectSwiftLoweringEvidence!, outputDirectory, resolution.ModuleName, loweringPlatform, logger, out loweringNotCollected);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogError("Error: the previous lowering receipt '{Path}' could not be removed: {Message}", collectSwiftLoweringEvidence, ex.Message);
                    context.ExitCode = 1;
                    return;
                }
            }

            // Compiles the wrapper for ONE requested CPU arch (null = historical arm64 preference).
            // Re-resolves per arch so the right per-arch .swiftinterface/abi is used; folded into a fat
            // build by CompileWrapperForArchitectures when extraArchs is non-empty.
            SwiftWrapperCompilationResult? CompileForArch(string? requestedArch)
            {
                var loweringPass = lowering?.BeginPass(requestedArch);
                if (wrapperArchNormalized == "all")
                {
                    // Multi-arch: resolve both slices, compile wrapper for both
                    var (simResolution, deviceResolution) = XCFrameworkResolver.ResolveAll(
                        xcframeworkPath!, outputDirectory, logger, platformInfo: platformInfo,
                        requestedArchitecture: requestedArch,
                        companionFrameworkPaths: frameworkDependencies);

                    if (deviceResolution == null)
                    {
                        logger.LogWarning(
                            "Source xcframework has no device slice; wrapper will contain simulator slice only.");
                    }

                    return SwiftWrapperCompiler.CompileAll(
                        outputDirectory, resolution.ModuleName,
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
                    // Device-only: resolve device slice and compile for iphoneos. A resolve failure
                    // propagates to the outer try and is reported by WrapperBuildOutcome.
                    var deviceOnlyResolution = XCFrameworkResolver.Resolve(
                        xcframeworkPath!, outputDirectory,
                        XCFrameworkPlatformTarget.Device, logger, platformInfo: platformInfo,
                        requestedArchitecture: requestedArch,
                        companionFrameworkPaths: frameworkDependencies);

                    return SwiftWrapperCompiler.CompileSlice(
                        outputDirectory, resolution.ModuleName,
                        deviceOnlyResolution.FrameworkSearchPath,
                        deviceOnlyResolution.DylibPath,
                        "device", "iphoneos", logger,
                        internalTypeNames: internalTypeNames,
                        additionalFrameworkSearchPaths: deviceDepPaths,
                        platformInfo: platformInfo,
                        moduleNameForCollision: moduleNameForCollision,
                        nestedTypesInCollidingClass: nestedTypesInCollidingClass,
                        swiftInterfacePath: deviceOnlyResolution.SwiftInterfacePath,
                        skipThunkCompilation: skipThunkCompilation,
                        resolvedArchitecture: deviceOnlyResolution.SelectedArchitecture,
                        depModuleNamesForCollision: depModuleCollisions.Device,
                        linkFrameworks: linkFrameworks,
                        linkLibraries: linkLibraries,
                        forceLoadDependencies: forceLoadDependencies,
                        lowering: loweringPass);
                }
                else
                {
                    // Simulator-only (default)
                    var simResolution = XCFrameworkResolver.Resolve(
                        xcframeworkPath!, outputDirectory,
                        platformTarget, logger, platformInfo: platformInfo,
                        requestedArchitecture: requestedArch,
                        companionFrameworkPaths: frameworkDependencies);

                    return SwiftWrapperCompiler.Compile(
                        outputDirectory, resolution.ModuleName,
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

            IReadOnlyList<string> unmergedExtraArchs = Array.Empty<string>();
            try
            {
                compilationResult = BindingsGenerator.CompileWrapperForArchitectures(
                    primaryArch, extraArchs, CompileForArch, logger, out unmergedExtraArchs);
            }
            catch (Exception ex)
            {
                compilationException = ex;
            }

            // An explicit --target-architectures list is a contract: an extra arch the fold failed to
            // deliver fails the build instead of silently shipping a narrower wrapper. Auto-matched
            // archs stay best-effort.
            var contractualUnmet = autoMatchSource
                ? (IReadOnlyList<string>)Array.Empty<string>()
                : unmergedExtraArchs;

            var outcome = WrapperBuildOutcome.From(
                compilationResult, compilationException, contractualUnmet);
            outcome.LogTo(logger);
            if (outcome.IsFatal)
            {
                EmitCommandFailureReport(
                    BindingFailureOutcomeKind.WrapperCompileFailure,
                    outcome.DiagnosticCode ?? "WRAPPER_COMPILE_FAILURE",
                    RecoveryStage.SwiftCompile, outcome.Message);
                context.ExitCode = outcome.ExitCode;
                return;
            }

            IReadOnlyList<CoGatedMember> coGated = Array.Empty<CoGatedMember>();
            switch (ClassifyStrippedSymbols(onVerifyRecoverLoopPath: verifyRecoverCompile != null, outcome.StrippedSymbols.Count))
            {
                case StrippedSymbolDisposition.FailClosedOnLoopPath:
                    // Loop path (the verify-recover loop is active — wave-1 Swift-only included): the
                    // stripped-symbol reconciler is retired here. The loop re-renders from a pristine plan
                    // under a monotonic denylist and is the single mechanism that keeps the surface sound.
                    // It converges on a clean wrapper compile across all slices, which is NOT the same
                    // predicate as a zero-strip surface: the post-processor can drop an uncompilable
                    // @_cdecl while the rest of the wrapper still compiles clean, so a converged loop can
                    // still hand back a non-empty stripped-symbol set. Rather than claw those members back
                    // post-hoc — the retired reconciler's job — or ship a dangling P/Invoke, fail closed.
                    // A residual strip here is expected to be rare: the wrapper-symbol integrity gate
                    // inside GenerateBindings already withdraws members whose emitted wrapper symbols went
                    // missing, so this is the belt-and-braces backstop for anything it does not cover.
                    logger.LogError(
                        "SWIFTBIND115: the verify-recover loop settled the wrapper for {Module}, yet the " +
                        "generated surface still carries {Count} stripped symbol(s); failing closed rather " +
                        "than reconciling members the loop-path reconciler no longer claws back.",
                        resolution.ModuleName, outcome.StrippedSymbols.Count);
                    BindingArtifactManifestStore.ReadModifyWrite(
                        outputDirectory,
                        resolution.ModuleName,
                        m => m.Wrapper = WrapperSection.From(
                            outcome, coGated, "post-loop stripped symbols on the verify-recover path"),
                        logger);
                    EmitCommandFailureReport(
                        BindingFailureOutcomeKind.WrapperSymbolViolation, "SWIFTBIND115",
                        RecoveryStage.SymbolValidation,
                        $"The verify-recover loop settled the wrapper, yet the generated surface still " +
                        $"carries {outcome.StrippedSymbols.Count} stripped symbol(s); failing closed.");
                    context.ExitCode = 1;
                    return;

                case StrippedSymbolDisposition.Reconcile:
                    try
                    {
                        coGated = StrippedSymbolCSharpReconciler.ProcessDirectory(
                            outputDirectory, outcome.StrippedSymbols, logger);
                    }
                    catch (StrippedSymbolReconciliationException ex)
                    {
                        // Reconciliation could not make the surface sound. Shipping it would mean a
                        // binding that compiles and then throws on first use. Record the fatal phase
                        // before bailing: the manifest is the authoritative artifact record, and
                        // returning on the exit code alone would leave it either absent or stale-green
                        // for an output directory that must not be consumed.
                        logger.LogError("{Message}", ex.Message);
                        BindingArtifactManifestStore.ReadModifyWrite(
                            outputDirectory,
                            resolution.ModuleName,
                            m => m.Wrapper = WrapperSection.From(outcome, coGated, ex.Message),
                            logger);
                        EmitCommandFailureReport(
                            BindingFailureOutcomeKind.WrapperSymbolViolation,
                            "STRIPPED_SYMBOL_RECONCILIATION", RecoveryStage.SymbolValidation, ex.Message);
                        context.ExitCode = 1;
                        return;
                    }
                    if (coGated.Count > 0)
                        logger.LogInformation("Suppressed {Count} C# member(s) targeting stripped wrapper symbols.", coGated.Count);
                    break;
            }

            BindingArtifactManifestStore.ReadModifyWrite(
                outputDirectory,
                resolution.ModuleName,
                m => m.Wrapper = WrapperSection.From(outcome, coGated),
                logger);

            // Commit the receipt and route what it authorizes, exactly as the --compile-wrapper-only pass
            // does for the SDK, or undo an earlier routing of this output directory that is no longer asked
            // for. The binding project is emitted after this, from the wrapper routing leaves.
            if (compilationResult?.XCFrameworkPath is { } wrapperPath && Directory.Exists(wrapperPath) && outcome.ExitCode == 0)
            {
                var wrapperModuleName = $"{resolution.ModuleName}SwiftBindings";
                var routed = BindingsGenerator.CommitReceiptAndRouteBridges(
                    new BindingsGenerator.WrapperRoutingRequest(
                        outputDirectory, resolution.ModuleName, routeSwiftBridges, lowering, collectSwiftLoweringEvidence,
                        loweringPlatform, outcome, unmergedExtraArchs,
                        verification =>
                        {
                            lowering = verification;
                            SwiftWrapperCompilationResult? relinked = null;
                            Exception? relinkException = null;
                            IReadOnlyList<string> relinkUnmerged = Array.Empty<string>();
                            try
                            {
                                relinked = BindingsGenerator.CompileWrapperForArchitectures(
                                    primaryArch, extraArchs, CompileForArch, logger, out relinkUnmerged);
                            }
                            catch (Exception ex)
                            {
                                relinkException = ex;
                            }
                            return new BindingsGenerator.WrapperRecompile(relinked, relinkException, relinkUnmerged,
                                autoMatchSource ? Array.Empty<string>() : relinkUnmerged);
                        },
                        // An earlier run's metadata may still record the wrapper being set aside; this run
                        // rewrites it once the project is emitted.
                        () =>
                        {
                            if (File.Exists(Path.Combine(outputDirectory, "binding-metadata.props")))
                                XCFrameworkMetadataExtractor.UpdateMetadataPropsWrapperStatus(
                                    outputDirectory, false, wrapperModuleName, 0, logger, contractualUnmet);
                        },
                        loweringNotCollected),
                    ref compilationResult, logger, out var unroutedCause);
                // A withdrawal that could not restore the wrapper leaves nothing to ship: the SDK's
                // missing-wrapper check (SWIFTBIND051) stops that build, so this run stops too.
                var wrapperLost = routed && unroutedCause == null
                    && (compilationResult?.XCFrameworkPath is not { } kept || !Directory.Exists(kept));
                if (!routed || unroutedCause != null || wrapperLost)
                {
                    var why = wrapperLost
                        ? "the wrapper was not restored after its bridge relink was withdrawn; see the diagnostics above"
                        : routed
                        ? $"{BindingsGenerator.UnroutedBridgesCode}: routable members stay guarded because no lowering receipt was written: {unroutedCause}"
                        : "routing the wrapper's bridges failed; see the diagnostics above";
                    EmitCommandFailureReport(
                        BindingFailureOutcomeKind.WrapperCompileFailure,
                        routed && !wrapperLost ? BindingsGenerator.UnroutedBridgesCode : "SWIFT_BRIDGE_ROUTING_FAILURE",
                        RecoveryStage.SwiftCompile, why);
                    context.ExitCode = 1;
                    return;
                }
            }
        }
        else if (shouldCompileWrapper && isSystemFrameworkTarget && !string.IsNullOrEmpty(directModuleName))
        {
            // Direct-mode wrapper compilation. The xcframework branch above resolves
            // frameworkSearchPath/dylibPath from the xcframework slice; in direct mode
            // we synthesize them from the CLI's --tbd input. The TBD lives at
            //   <SDK>/.../<Module>.framework/<Module>.tbd
            // so the framework directory is the TBD's parent and the framework search
            // path (-F target) is the framework directory's parent. For Apple system
            // frameworks this is `<sdk>/System/Library/Frameworks`, which swiftc would
            // already have searched implicitly via -sdk — passing it explicitly is
            // harmless and works uniformly for any SDK-resident framework. The derivation
            // is shared with the in-loop compile delegate so the two cannot compile
            // against different search paths.
            var frameworkSearchPath = TryDeriveDirectFrameworkSearchPath(tbdPath);
            if (string.IsNullOrEmpty(frameworkSearchPath))
            {
                logger.LogError(
                    "Direct mode: cannot derive framework search path from TBD '{Tbd}'. " +
                    "Expected layout: <SDK>/.../<Module>.framework/<Module>.tbd.",
                    tbdPath);
                EmitCommandFailureReport(
                    BindingFailureOutcomeKind.WrapperCompileFailure, "INVALID_WRAPPER_CONFIGURATION",
                    RecoveryStage.SwiftCompile,
                    $"Direct mode: cannot derive the framework search path from TBD '{tbdPath}'.");
                context.ExitCode = 1;
                return;
            }

            // Resolve the slice variant to compile against. wrapperArchNormalized is
            // already validated above and `all` is rejected for direct mode, so we only
            // need the simulator/device choice. Both fall back to the device slice on
            // platforms with no simulator variant (macOS, Mac Catalyst).
            var directSlice = wrapperArchNormalized == "device"
                ? platformInfo.DeviceSlice
                : platformInfo.GetSlice(true);

            // Apple direct mode must share the wrapper CPU-arch decision with the xcframework
            // path — the wrapper CPU-arch decision is shared, not per-call-site.
            // Without this fanout the wrapper xcframework's simulator slice is arm64-only, so
            // an iossimulator-x64 / tvossimulator-x64 / osx-x64 / maccatalyst-x64 consumer
            // resolves NativeReference against a slice that doesn't advertise x86_64 and
            // dotnet-for-apple reports "No matching framework found … SupportedArchitectures: x86_64".
            // There is no source xcframework to inspect, so the "auto" basis is synthetic and
            // derived from PlatformInfo rather than the active compile slice (see
            // ResolveAppleFrameworkAutoArchBasis for the device-first explicit-fat rationale).
            // One decision, shared with the verify-recover loop's in-emission compile above (see
            // DecideDirectWrapperArchitectures). This site owns the diagnostics for both failure arms.
            var directArchOutcome = DecideDirectWrapperArchitectures(
                targetArchitectures, platformInfo, logger,
                out var autoMatchSourceDirect, out var directPrimaryArch, out var directExtraArchs);
            if (directArchOutcome == DirectWrapperArchOutcome.InvalidArchitectureToken)
            {
                EmitCommandFailureReport(
                    BindingFailureOutcomeKind.WrapperCompileFailure, "INVALID_WRAPPER_CONFIGURATION",
                    RecoveryStage.SwiftCompile,
                    $"--target-architectures '{targetArchitectures}' contains an invalid architecture token.");
                context.ExitCode = 1;
                return;
            }
            if (directArchOutcome != DirectWrapperArchOutcome.Decided)
            {
                EmitCommandFailureReport(
                    BindingFailureOutcomeKind.WrapperCompileFailure, "SWIFTBIND052",
                    RecoveryStage.SwiftCompile,
                    "An explicitly requested wrapper architecture is missing from the source slice; " +
                    "see the SWIFTBIND052 diagnostics above.");
                context.ExitCode = 1;
                return;
            }

            // The basis above reflects wrapper COVERAGE (sim slice arches), but the generator
            // only compiles the ACTIVE directSlice. Filter extras to arches the active slice can
            // natively compile — e.g. x86_64 against an iOS/tvOS device-first directSlice has no
            // valid swiftc target and would leave a malformed xcframework slice that breaks the
            // SDK's downstream xcodebuild -create-xcframework merge. The dropped arches are NOT
            // lost: the SDK's _AFW_OtherIsFatSim path packs the sim second slice and fat-folds
            // them in there. This keeps auto and explicit `arm64,x86_64` device-first producing
            // the same wrapper (arm64 device + fat sim) without the generator attempting an
            // impossible compile. (A run that collects the lowering receipt compiles the simulator
            // slice itself, so it folds them there instead; see below.)
            var allDirectExtraArchs = directExtraArchs;
            var directSliceNaturalArchs = BindingsGenerator.GetAppleFrameworkSliceNaturalArchs(directSlice);
            var droppedExtras = directExtraArchs
                .Where(a => !directSliceNaturalArchs.Any(n => string.Equals(n, a, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (droppedExtras.Count > 0)
            {
                directExtraArchs = directExtraArchs
                    .Where(a => directSliceNaturalArchs.Any(n => string.Equals(n, a, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }

            // The lowering receipt (--collect-swift-lowering-evidence) is read from the IR of the
            // wrapper this run compiles, as the --compile-wrapper-only pass reads it for a framework
            // the SDK binds from an xcframework. It must describe every slice the wrapper ships, so
            // on a platform with a simulator this run compiles both the simulator and the device
            // slice itself, each against its own SDK's copy of the framework, with x86_64 folded
            // into the simulator slice; the SDK's second-slice step then finds the slice present.
            // Apple frameworks ship no ABI descriptor, so every slice's probe reads the one this run
            // bound (-a).
            var collectsLowering = !string.IsNullOrWhiteSpace(collectSwiftLoweringEvidence);
            var loweringPlatform = LoweringPlatform(platformInfo);
            (XCFrameworkResolution Sim, Func<string, XCFrameworkResolution?> SimFor, XCFrameworkResolution? Device)? bothSlices = null;
            string? loweringNotCollected = null;
            if (collectsLowering && platformInfo.HasSimulatorVariant)
            {
                bothSlices = ResolveAppleFrameworkSlices(
                    directModuleName, swiftAbiPath!, tbdPath!, directSlice, platformInfo, logger, out var unresolved);
                if (bothSlices is null)
                {
                    logger.LogWarning(
                        "Lowering evidence is not collected for {Module}: its wrapper's slices cannot all be resolved ({Reason}); its bridge plans stay guarded.",
                        directModuleName, unresolved);
                    loweringNotCollected = $"its wrapper's slices cannot all be resolved ({unresolved})";
                    collectsLowering = false;
                }
            }
            SwiftWrapperLoweringEvidence? directLowering = null;
            if (collectsLowering)
            {
                try
                {
                    directLowering = SwiftWrapperLoweringEvidence.Begin(
                        collectSwiftLoweringEvidence!, outputDirectory, directModuleName, loweringPlatform, logger,
                        out loweringNotCollected,
                        boundDescriptor: new SwiftLoweringProbe.ExplicitDescriptor(swiftAbiPath!, swiftInterface));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogError("Error: the previous lowering receipt '{Path}' could not be removed: {Message}", collectSwiftLoweringEvidence, ex.Message);
                    context.ExitCode = 1;
                    return;
                }
            }
            // Both slices compiled here fold every extra arch the simulator slice takes here too,
            // instead of deferring it to the SDK's second slice.
            var wrapperExtraArchs = bothSlices is not null ? allDirectExtraArchs : directExtraArchs;
            if (droppedExtras.Count > 0 && bothSlices is null)
            {
                logger.LogInformation(
                    "Apple direct: arches [{Deferred}] are not native to active compile slice '{Slice}' " +
                    "and are covered by the SDK's fat-sim second-slice path; skipping generator compile.",
                    string.Join("+", droppedExtras), directSlice.SliceId);
            }

            // Compiles the wrapper for ONE requested CPU arch. The shared
            // CompileWrapperForArchitectures folds extra arches via lipo (aside→merge→restore);
            // null primary keeps the historical default-slice arch (no WithArchitecture rename).
            var firstDirectPass = true;
            SwiftWrapperCompilationResult? CompileDirectForArch(string? requestedArch)
            {
                var loweringPass = directLowering?.BeginPass(requestedArch);
                var isFirstPass = firstDirectPass;
                firstDirectPass = false;
                if (bothSlices is { } slices)
                {
                    var arch = string.IsNullOrEmpty(requestedArch) ? slices.Sim.SelectedArchitecture : requestedArch;
                    var sim = slices.SimFor(arch)
                        ?? throw new InvalidOperationException($"the {arch} simulator slice of {directModuleName} cannot be resolved");
                    var passArchs = wrapperExtraArchs.Prepend(string.IsNullOrEmpty(directPrimaryArch) ? slices.Sim.SelectedArchitecture : directPrimaryArch);
                    var device = slices.Device is { } d && CompilesDeviceSlice(arch, isFirstPass, d.SelectedArchitecture, passArchs) ? d : null;
                    return SwiftWrapperCompiler.CompileAll(
                        outputDirectory, directModuleName, sim, device, logger,
                        internalTypeNames: internalTypeNames,
                        skipThunkCompilation: skipThunkCompilation,
                        platformInfo: platformInfo,
                        moduleNameForCollision: moduleNameForCollision,
                        nestedTypesInCollidingClass: nestedTypesInCollidingClass,
                        swiftInterfacePath: sim.SwiftInterfacePath,
                        lowering: loweringPass);
                }
                return SwiftWrapperCompiler.CompileSlice(
                    outputDirectory, directModuleName,
                    frameworkSearchPath!, tbdPath,
                    string.IsNullOrEmpty(requestedArch) ? directSlice : directSlice.WithArchitecture(requestedArch),
                    logger,
                    internalTypeNames: internalTypeNames,
                    moduleNameForCollision: moduleNameForCollision,
                    nestedTypesInCollidingClass: nestedTypesInCollidingClass,
                    swiftInterfacePath: swiftInterface,
                    skipThunkCompilation: skipThunkCompilation,
                    lowering: loweringPass);
            }

            // ResolveDeploymentTarget reads <frameworkDir>/Info.plist for MinimumOSVersion;
            // Apple system frameworks ship one. dylibPath argument is the TBD path — the
            // wrapper compiler only uses it for the Info.plist read and a (no-op-on-text)
            // resource bundle scan. Passing tbdPath here matches what direct-mode users
            // already pass to -d at the CLI.
            SwiftWrapperCompilationResult? directResult = null;
            Exception? directException = null;
            IReadOnlyList<string> directUnmergedExtraArchs = Array.Empty<string>();
            try
            {
                directResult = BindingsGenerator.CompileWrapperForArchitectures(
                    directPrimaryArch, wrapperExtraArchs, CompileDirectForArch, logger,
                    out directUnmergedExtraArchs);
            }
            catch (Exception ex)
            {
                directException = ex;
            }

            // An explicit --target-architectures list is a contract here too. directExtraArchs was already
            // pruned of arches the active slice can't natively compile (those are deferred to the SDK's
            // fat-sim second slice, NOT a violation), so anything still undelivered is a real shortfall.
            var directContractualUnmet = autoMatchSourceDirect
                ? (IReadOnlyList<string>)Array.Empty<string>()
                : directUnmergedExtraArchs;

            // An unmet explicit architecture contract is fatal (From keeps it fatal). A plain
            // wrapper-compile failure is also fatal: generated C# would reference a wrapper that
            // does not exist, so publication must fail rather than leave DllNotFoundException for
            // consumers.
            var directOutcome = WrapperBuildOutcome.From(
                directResult, directException, directContractualUnmet);
            directOutcome.LogTo(logger);
            if (directOutcome.IsFatal)
            {
                EmitCommandFailureReport(
                    BindingFailureOutcomeKind.WrapperCompileFailure,
                    directOutcome.DiagnosticCode ?? "WRAPPER_COMPILE_FAILURE",
                    RecoveryStage.SwiftCompile, directOutcome.Message);
                context.ExitCode = directOutcome.ExitCode;
                return;
            }

            compilationResult = directResult;

            IReadOnlyList<CoGatedMember> directCoGated = Array.Empty<CoGatedMember>();
            if (directOutcome.StrippedSymbols.Count > 0)
            {
                try
                {
                    directCoGated = StrippedSymbolCSharpReconciler.ProcessDirectory(
                        outputDirectory, directOutcome.StrippedSymbols, logger);
                }
                catch (StrippedSymbolReconciliationException ex)
                {
                    // Same fail-closed record as the xcframework path above — the manifest must
                    // not stay green for an output directory that cannot be consumed.
                    logger.LogError("{Message}", ex.Message);
                    BindingArtifactManifestStore.ReadModifyWrite(
                        outputDirectory,
                        directModuleName,
                        m => m.Wrapper = WrapperSection.From(directOutcome, directCoGated, ex.Message),
                        logger);
                    EmitCommandFailureReport(
                        BindingFailureOutcomeKind.WrapperSymbolViolation,
                        "STRIPPED_SYMBOL_RECONCILIATION", RecoveryStage.SymbolValidation, ex.Message);
                    context.ExitCode = 1;
                    return;
                }
                if (directCoGated.Count > 0)
                    logger.LogInformation("Suppressed {Count} C# member(s) targeting stripped wrapper symbols.", directCoGated.Count);
            }

            BindingArtifactManifestStore.ReadModifyWrite(
                outputDirectory,
                directModuleName,
                m => m.Wrapper = WrapperSection.From(directOutcome, directCoGated),
                logger);

            // Commit the receipt and route what it authorizes, exactly as the --compile-wrapper-only
            // pass does. Direct mode records the wrapper in no metadata file, so nothing is withdrawn
            // before a relink.
            if (directResult?.XCFrameworkPath is { } directWrapperPath && Directory.Exists(directWrapperPath))
            {
                var routed = BindingsGenerator.CommitReceiptAndRouteBridges(
                    new BindingsGenerator.WrapperRoutingRequest(
                        outputDirectory, directModuleName, routeSwiftBridges, directLowering, collectSwiftLoweringEvidence,
                        loweringPlatform, directOutcome, directUnmergedExtraArchs,
                        verification =>
                        {
                            directLowering = verification;
                            firstDirectPass = true;
                            SwiftWrapperCompilationResult? relinked = null;
                            Exception? relinkException = null;
                            IReadOnlyList<string> relinkUnmerged = Array.Empty<string>();
                            try
                            {
                                relinked = BindingsGenerator.CompileWrapperForArchitectures(
                                    directPrimaryArch, wrapperExtraArchs, CompileDirectForArch, logger, out relinkUnmerged);
                            }
                            catch (Exception ex)
                            {
                                relinkException = ex;
                            }
                            return new BindingsGenerator.WrapperRecompile(relinked, relinkException, relinkUnmerged,
                                autoMatchSourceDirect ? Array.Empty<string>() : relinkUnmerged);
                        },
                        () => { },
                        loweringNotCollected),
                    ref directResult, logger, out var unroutedCause);
                compilationResult = directResult;
                if (routed && unroutedCause is not null)
                {
                    EmitCommandFailureReport(
                        BindingFailureOutcomeKind.WrapperCompileFailure, BindingsGenerator.UnroutedBridgesCode,
                        RecoveryStage.SwiftCompile,
                        $"The wrapper compile was asked to route {directModuleName}'s bridges, but no lowering receipt was written: {unroutedCause}.");
                    context.ExitCode = 1;
                    return;
                }
                if (!routed)
                {
                    EmitCommandFailureReport(
                        BindingFailureOutcomeKind.WrapperCompileFailure, "SWIFTBIND129",
                        RecoveryStage.SwiftCompile,
                        "The wrapper's bridges could not be routed; see the SWIFTBIND129 diagnostics above.");
                    context.ExitCode = 1;
                    return;
                }
            }

            // A run that compiled both slices assembled the shipped wrapper itself, where the SDK's
            // second-slice step otherwise has xcodebuild assemble it. Name the slices as xcodebuild
            // does, so the fat simulator slice keeps the ios-arm64_x86_64-simulator id the
            // Apple-framework packages ship.
            if (bothSlices is not null && directResult?.XCFrameworkPath is { } assembledWrapper && Directory.Exists(assembledWrapper))
            {
                try
                {
                    WrapperXCFrameworkMerger.NameSlicesAsXcodebuild(assembledWrapper, logger);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    logger.LogWarning(
                        "The slices of {Wrapper} keep their compile-time names: {Message}", assembledWrapper, ex.Message);
                }
            }

            // SwiftUI bridge primary slice (Apple direct mode). The xcframework path
            // builds the bridge via the SDK's --compile-bridge-only target, but Apple
            // system frameworks compile the wrapper inline here (no source xcframework
            // to defer against), so the bridge has to be built inline too — otherwise
            // its @_cdecl trampolines never make it into a dylib and any generated
            // SwiftUI bridge view throws DllNotFoundException("<Module>Bridge") at
            // runtime. The SDK's _CompileAppleFrameworkSecondBridgeSlice adds the other
            // slice (device, or fat x86_64 simulator) post-generate, mirroring the
            // wrapper's two-phase split. Reuse the shared arch-fanout so the bridge
            // primary slice carries the identical arch coverage to the wrapper primary
            // slice — the wrapper CPU-arch decision is shared. Failure is
            // non-fatal: the bridge is an additive convenience and must not take down
            // the main bindings (mirrors the SwiftFramework path's SWIFTBIND052 contract).
            var directBridgeFiles = SwiftWrapperCompiler.CollectBridgeSwiftFiles(outputDirectory);
            if (directBridgeFiles.Count > 0)
            {
                SwiftWrapperCompilationResult? CompileBridgeForArch(string? requestedArch) =>
                    SwiftWrapperCompiler.CompileBridgeSlice(
                        outputDirectory, directModuleName,
                        frameworkSearchPath!, tbdPath,
                        string.IsNullOrEmpty(requestedArch) ? directSlice : directSlice.WithArchitecture(requestedArch),
                        logger);

                try
                {
                    // Bridge slices are additive — an undelivered extra arch is best-effort, never a
                    // contract violation — so the unmerged-arch signal is intentionally discarded.
                    BindingsGenerator.CompileWrapperForArchitectures(
                        directPrimaryArch, directExtraArchs, CompileBridgeForArch, logger, out _);
                    logger.LogInformation(
                        "Apple direct: compiled SwiftUI bridge primary slice ({Count} file(s)).",
                        directBridgeFiles.Count);
                }
                catch (Exception bridgeEx)
                {
                    logger.LogWarning(
                        "Apple direct: SwiftUI bridge compilation failed (non-fatal — main bindings unaffected): {Message}",
                        bridgeEx.Message);
                }
            }
        }

        // Gap 2 (continued): sourceNativeLinkage was classified once near the top of this method,
        // before generation, so the emitter could see it too. When it's a static `ar` archive, the
        // Swift wrapper force-loaded it (sole carrier) so the source xcframework MUST be dropped from
        // every consumer reference/pack site — re-linking the same ObjC classes would duplicate-
        // register them. That single signal feeds the mixed companion emitter (so its own
        // NativeReference follows the same policy), the binding-project/consumer-targets emitters
        // below, and the SDK's reference targets (_SwiftBindingSourceNativeLinkage).
        if (sourceNativeLinkage == NativeLinkage.Static)
            logger.LogInformation(
                "Source framework '{Module}' has static native linkage — wrapper is the sole carrier; " +
                "source xcframework will be dropped from consumer references.",
                resolution?.ModuleName);
        // The wrapper is the carrier whose presence decides the static-source drop. Use the
        // "will be produced" intent (wouldCompileWrapper) OR an already-built wrapper on disk —
        // the same signal the consumer-targets emitter uses — because under the SDK two-pass flow
        // the wrapper isn't compiled yet when the companion csproj is emitted.
        var wrapperWillExist = wouldCompileWrapper
            || (compilationResult?.XCFrameworkPath != null
                && Directory.Exists(compilationResult.XCFrameworkPath));

        // Run mixed framework ObjC pipeline (after Swift bindings generated, before project emission).
        // The companion is a managed-only assembly embedded into the Swift binding's single package
        // (one xcframework, one package), so it carries no independent PackageVersion to lockstep.
        ObjCPipelineResult? mixedObjcResult = null;
        if (hasXcframework && resolution != null && mixedObjcResolution != null
            && mixedParse != null && mixedParse.Module != null)
        {
            // Parse succeeded — a systemic failure would have aborted before Swift generation
            // (above), so the module is non-null here. Reuse that parse (clang ran once). The Swift
            // pass has now written swift-types.json, so the exclude set is available to dedup
            // Swift-owned types out of the companion. FilterAndEmit runs the mixed-only filters
            // (Swift-owned class removal, foreign-category projection) and emits the companion.
            var swiftTypeNames = BindingsGenerator.CollectSwiftEmittedTypeNames(outputDirectory);
            mixedObjcResult = ObjCPipeline.FilterAndEmit(
                mixedParse.Module, mixedParse.ResolvedNamespace, mixedParse.PlatformInfo,
                mixedParse.Diagnostics, mixedObjcResolution, xcframeworkPath!, outputDirectory,
                logger, packageId: null, sdkMode: sdkMode, isMixed: true,
                excludeTypeNames: swiftTypeNames,
                sourceNativeLinkage: sourceNativeLinkage,
                hasWrapperXCFramework: wrapperWillExist,
                objcImportedTypeNames: swiftObjCImportedTypeNames);
            // A1: attach the ObjC surface's dropped symbols to the manifest the Swift generation
            // pass already wrote into this output dir, so they fold into binding-report.json's
            // single SkipTriage/ReviewCount gate. mixedParse.Diagnostics is the same object
            // FilterAndEmit accumulated into. Recorded even if the pipeline then aborts below, so a
            // failed mixed run still surfaces whatever it dropped before failing.
            BindingArtifactManifestStore.ReadModifyWrite(
                outputDirectory,
                resolution.ModuleName,
                m => m.ObjC = ObjCSection.From(mixedParse.Diagnostics),
                logger);
            // Fail closed: the framework HAS an ObjC surface (mixedObjcResolution != null), so a
            // non-zero pipeline exit OR a null module means we tried to bind a known ObjC
            // surface and failed. Do NOT silently degrade to a Swift-only package — that drops
            // the ObjC types with no diagnostic AND bypasses SWIFTBIND039 (which only fires when
            // metadata still says "Mixed"). Propagate a non-zero exit (mirroring the pure-ObjC
            // path's `context.ExitCode = objcResult.ExitCode` in the SwiftModuleNotFound/
            // StaticLibrary catch above) so the Nuke gate's --strict/--permissive layer decides
            // severity.
            if (ShouldAbortForFailedMixedObjC(mixedObjcResult))
            {
                logger.LogError(
                    "ObjC pipeline for mixed framework failed (exit {Code}); refusing to emit a " +
                    "Swift-only binding that would silently drop the ObjC surface. {Msg}",
                    mixedObjcResult!.ExitCode, mixedObjcResult.ErrorMessage ?? "(no detail)");
                EmitCommandFailureReport(
                    BindingFailureOutcomeKind.MixedObjCSurfaceFailure, "MIXED_OBJC_SURFACE_FAILURE",
                    RecoveryStage.Emit,
                    $"ObjC pipeline for mixed framework failed (exit {mixedObjcResult!.ExitCode}): " +
                    $"{mixedObjcResult.ErrorMessage ?? "(no detail)"}");
                // Exit 0 + null Module is still a failed ObjC surface — force non-zero so the
                // Nuke --strict/--permissive layer sees a real failure (matches the pre-Swift gate).
                context.ExitCode = mixedObjcResult.ExitCode != 0 ? mixedObjcResult.ExitCode : 1;
                return;
            }
        }

        // Emit binding project files (xcframework mode only)
        if (hasXcframework && resolution != null)
        {
            try
            {
                // Extract framework metadata for project emission. A genuinely unreadable
                // framework throws here and hits this block's fatal-error handling.
                var metadata = XCFrameworkMetadataExtractor.Extract(
                    resolution.DylibPath, resolution.XCFrameworkPath,
                    resolution.ModuleName, logger, platformInfo: platformInfo);

                var wrapperXcfwPath = compilationResult?.XCFrameworkPath;
                var hasWrapperXcfw = wrapperXcfwPath != null && Directory.Exists(wrapperXcfwPath);
                var effectivePackageId = packageId ?? platformInfo.GetDefaultSwiftPackageId(resolution.ModuleName);
                var wrapperModuleName = $"{resolution.ModuleName}SwiftBindings";

                // sourceNativeLinkage was classified once above (before the mixed ObjC pipeline)
                // so the companion emitter and these binding-project/consumer-targets emitters
                // share one probe and one drop decision (Gap 2).

                // Mixed requires a zero-exit pipeline AND at least one bindable ObjC type — class,
                // protocol, category, or bridgeable enum — after filtering (see IsMixedFramework for
                // the deliberate "zero types → Swift-only" decision, and why the enum term must
                // track the ObjCPipeline companion-emission gate).
                bool isMixed = IsMixedFramework(mixedObjcResult);
                string? objcProjFileName = isMixed
                    ? Path.GetFileName(mixedObjcResult!.ProjectPath!)
                    : null;

                // Detect bridge Swift files for metadata
                var bridgeFiles = SwiftWrapperCompiler.CollectBridgeSwiftFiles(outputDirectory);
                var hasBridgeSwift = bridgeFiles.Count > 0;
                var bridgeModuleName = $"{resolution.ModuleName}Bridge";

                // Apple-supplement prototype: materialized BEFORE metadata props emission so the
                // resulting csproj path flows into binding-metadata.props for the SDK's
                // _InjectAppleSupplementPrototype target to consume. No-op when the generator
                // didn't resolve any supplement types or the consumer didn't pass the flag.
                string? appleSupplementPrototypeCsproj = EmitAppleSupplementPrototype(
                    appleSupplementPrototypeDir, platformInfo, swiftRuntimeVersion,
                    metadata.EffectiveMinimumOSVersion, logger);

                // Always emit metadata props (used by SDK and standalone)
                XCFrameworkMetadataExtractor.EmitMetadataProps(
                    metadata, outputDirectory, hasWrapperXcfw,
                    wrapperModuleName,
                    compilationResult?.SliceCount ?? 0, logger,
                    resolvedDependencies,
                    frameworkType: isMixed ? "Mixed" : "Swift",
                    objcProjectName: objcProjFileName,
                    platformInfo: platformInfo,
                    hasBridgeSwift: hasBridgeSwift,
                    bridgeModuleName: bridgeModuleName,
                    needsAppleSupplement: AppleSupplementReferences.Any,
                    appleSupplementVersion: appleVersion,
                    appleSupplementPrototypeCsprojPath: appleSupplementPrototypeCsproj,
                    sourceNativeLinkage: sourceNativeLinkage);

                // Only emit .csproj in non-SDK mode
                if (!sdkMode)
                {
                    var projectFrameworkName = BindingsGenerator.InferFrameworkName(resolution.DylibPath, resolution.ModuleName);
                    var projectResolver = new NamespacePatternResolver(effectiveNamespacePattern, projectFrameworkName);
                    var bridgeXcfwPath = Path.Combine(outputDirectory, $"{bridgeModuleName}.xcframework");
                    var hasBridgeXcfw = Directory.Exists(bridgeXcfwPath);
                    BindingProjectEmitter.Emit(new BindingProjectEmitterOptions
                    {
                        OutputDirectory = outputDirectory,
                        ModuleName = resolution.ModuleName,
                        Metadata = metadata,
                        SourceXCFrameworkPath = resolution.XCFrameworkPath,
                        SourceNativeLinkage = sourceNativeLinkage,
                        WrapperXCFrameworkPath = hasWrapperXcfw ? wrapperXcfwPath : null,
                        BridgeXCFrameworkPath = hasBridgeXcfw ? bridgeXcfwPath : null,
                        HasBridgeSwift = hasBridgeSwift,
                        SwiftRuntimeVersion = swiftRuntimeVersion,
                        Dependencies = resolvedDependencies,
                        ResolvedNamespace = projectResolver.ResolveNamespace(resolution.ModuleName),
                        ObjCProjectFileName = objcProjFileName,
                        PlatformInfo = platformInfo,
                        EmitsAppleSupplementReference = AppleSupplementReferences.Any,
                        AppleSupplementVersion = appleVersion,
                        AppleSupplementPrototypeProjectPath = appleSupplementPrototypeCsproj,
                        AppleSiblingPackageReferences = ResolveSiblingAppleBindingPackages(
                            resolution.ModuleName, appleVersion, logger),
                    }, logger);
                }

                // Both HasWrapperXCFramework and HasBridgeXCFramework are set to the
                // "will be produced" signal (wouldCompileWrapper / hasBridgeSwift), NOT the
                // "exists now" one (hasWrapperXcfw / hasBridgeXcfw): under the SDK's two-pass
                // flow the full-generate pass runs with --skip-wrapper-compilation, so neither
                // xcframework exists yet — _CompileSwiftWrapper compiles + packs the wrapper in
                // a later pass. The consumer targets guard each NativeReference with an Exists()
                // check, so emitting a reference the deferred pass fulfills is safe.
                ConsumerTargetsEmitter.Emit(new ConsumerTargetsEmitterOptions
                {
                    OutputDirectory = outputDirectory,
                    ModuleName = resolution.ModuleName,
                    PackageId = effectivePackageId,
                    EffectiveMinimumOSVersion = metadata.EffectiveMinimumOSVersion,
                    HasWrapperXCFramework = hasWrapperXcfw || wouldCompileWrapper,
                    HasBridgeXCFramework = hasBridgeSwift,
                    XcframeworkPath = xcframeworkPath,
                    SourceNativeLinkage = sourceNativeLinkage,
                    PlatformInfo = platformInfo,
                    // Mixed only: lets the local .ProjectReference.targets inject a <Reference> to
                    // the ObjC companion so PR consumers' C# sees the ObjC types (path c). Null for
                    // Swift-only/pure-ObjC bindings, so no companion reference target is emitted.
                    ObjCCompanionProjectFileName = objcProjFileName,
                }, logger);

                XCFrameworkMetadataExtractor.EmitMetadataJson(metadata, outputDirectory, logger);

                // Emit dependency manifest (always in xcframework mode)
                DependencyManifestEmitter.Emit(
                    outputDirectory,
                    resolution.ModuleName,
                    resolution.XCFrameworkPath,
                    resolution.DylibPath,
                    analysisResult,
                    resolvedDependencies,
                    frameworkDependencies,
                    logger);

                // In-generator C# verification gate. On the standalone, wrapper-compiling generation
                // path (the same path asymmetry as the Swift wrapper verify-recover loop — the SDK
                // two-pass and --compile-only paths are excluded because a downstream build is their
                // C# compile gate), build the emitted csproj and fail publication when the generated
                // C# does not compile, rather than shipping a binding whose consumer build breaks.
                // Only a C# compiler error fails; a restore/infrastructure failure is inconclusive
                // (the binding is not at fault) and a verifier-internal error never fails a healthy
                // binding — the gate answers "does the emitted C# compile", nothing more.
                if (!sdkMode && shouldCompileWrapper && !noVerifyCSharp)
                {
                    if (!VerifyGeneratedCSharp(
                            Path.Combine(outputDirectory,
                                $"{platformInfo.GetDefaultSwiftPackageId(resolution.ModuleName)}.csproj"),
                            logger, verificationPackageFeed))
                    {
                        EmitCommandFailureReport(
                            BindingFailureOutcomeKind.CSharpVerificationFailure,
                            "CSHARP_VERIFICATION_FAILURE", RecoveryStage.CSharpCompile,
                            "The generated C# failed in-generator compile verification; " +
                            "see the C# verification diagnostics above.");
                        context.ExitCode = 1;
                        return;
                    }
                }

                logger.LogInformation("Binding project emitted successfully.");
            }
            catch (Exception ex)
            {
                logger.LogError("Failed to emit binding project: {Message}", ex.Message);
                EmitCommandFailureReport(
                    BindingFailureOutcomeKind.ProjectEmissionFailure, "PROJECT_EMISSION_FAILURE",
                    RecoveryStage.Emit, $"Failed to emit binding project: {ex.Message}");
                context.ExitCode = 1;
                return;
            }
        }
        else if (sdkMode && isSystemFrameworkTarget && !string.IsNullOrEmpty(directModuleName))
        {
            // Direct-mode SDK build (Apple system frameworks). The SDK target writes
            // binding-metadata.props itself via shell heredoc, but it has no visibility into
            // AppleSupplementReferences state. Emit an auxiliary apple-supplement.props so the
            // SDK's heredoc can <Import> it and the _SwiftBindingNeedsAppleSupplement signal
            // reaches the PackageReference injection in target 4f. Prototype mode also routes
            // through here: the csproj path flows into the aux file alongside the version.
            // SDK mode pins a fixed "15.0" min-OS floor (Apple-supplement decoupling) and catches a
            // prototype failure: the apple-supplement.props version signal emitted below drives the
            // SDK's PackageReference injection and must still run even if the prototype can't be built.
            string? directSdkPrototypeCsproj = null;
            try
            {
                directSdkPrototypeCsproj = EmitAppleSupplementPrototype(
                    appleSupplementPrototypeDir, platformInfo, swiftRuntimeVersion, "15.0", logger);
            }
            catch (Exception ex)
            {
                logger.LogWarning("Failed to emit Apple-supplement prototype: {Message}", ex.Message);
            }
            XCFrameworkMetadataExtractor.EmitAppleSupplementPropsFragment(
                outputDirectory,
                AppleSupplementReferences.Any,
                appleVersion,
                directSdkPrototypeCsproj,
                logger);
        }
        else if (isSystemFrameworkTarget && !sdkMode && !string.IsNullOrEmpty(directModuleName))
        {
            // Direct-mode binding project emission. There is no source xcframework —
            // for Apple system frameworks the binary lives on-device under
            // /System/Library/Frameworks/ and is resolved at runtime by dyld via the
            // @rpath library name passed at -l. The csproj therefore omits the source
            // NativeReference and pack item, but still references SwiftBindings.Runtime
            // and the wrapper xcframework so the consumer pulls in the SBW_ helpers.
            try
            {
                // The TBD's containing directory is the .framework, which has the same
                // Info.plist layout as a packaged .xcframework slice — Extract works
                // unchanged. ReadPlatforms gracefully returns empty when xcframeworkPath
                // points at nothing.
                var metadata = XCFrameworkMetadataExtractor.Extract(
                    tbdPath, xcframeworkPath: "", directModuleName, logger, platformInfo: platformInfo);

                var hasWrapperXcfw = compilationResult?.XCFrameworkPath != null
                    && Directory.Exists(compilationResult.XCFrameworkPath);
                var wrapperModuleName = $"{directModuleName}SwiftBindings";
                var directPackageId = packageId ?? platformInfo.GetDefaultSwiftPackageId(directModuleName);

                // Detect the SwiftUI bridge the direct-mode COMPILE step built inline (above). Without
                // this the consumer .targets hardcoded HasBridgeXCFramework=false, dropping the
                // {Module}Bridge NativeReference so any generated bridge view threw
                // DllNotFoundException("<Module>Bridge") at runtime even though the dylib was packed.
                var directBridgeModuleName = $"{directModuleName}Bridge";
                var directBridgeXcfwPath = Path.Combine(outputDirectory, $"{directBridgeModuleName}.xcframework");
                var directHasBridgeSwift = SwiftWrapperCompiler.CollectBridgeSwiftFiles(outputDirectory).Count > 0;
                var directHasBridgeXcfw = Directory.Exists(directBridgeXcfwPath);

                var projectFrameworkName = BindingsGenerator.InferFrameworkName(tbdPath, directModuleName);
                var projectResolver = new NamespacePatternResolver(effectiveNamespacePattern, projectFrameworkName);

                // Direct mode has no binding-metadata.props, so the prototype csproj only feeds
                // the generator-emitted consumer csproj path below — no SDK-target handoff.
                string? directPrototypeCsproj = EmitAppleSupplementPrototype(
                    appleSupplementPrototypeDir, platformInfo, swiftRuntimeVersion,
                    metadata.EffectiveMinimumOSVersion, logger);

                BindingProjectEmitter.Emit(new BindingProjectEmitterOptions
                {
                    OutputDirectory = outputDirectory,
                    ModuleName = directModuleName,
                    Metadata = metadata,
                    SourceXCFrameworkPath = null,
                    WrapperXCFrameworkPath = hasWrapperXcfw ? compilationResult!.XCFrameworkPath : null,
                    BridgeXCFrameworkPath = directHasBridgeXcfw ? directBridgeXcfwPath : null,
                    HasBridgeSwift = directHasBridgeSwift,
                    SwiftRuntimeVersion = swiftRuntimeVersion,
                    AppleSupplementVersion = appleVersion,
                    PlatformInfo = platformInfo,
                    ResolvedNamespace = projectResolver.ResolveNamespace(directModuleName),
                    EmitsAppleSupplementReference = AppleSupplementReferences.Any,
                    AppleSupplementPrototypeProjectPath = directPrototypeCsproj,
                    AppleSiblingPackageReferences = ResolveSiblingAppleBindingPackages(
                        directModuleName, appleVersion, logger),
                }, logger);

                // Emit consumer targets too — BindingProjectEmitter unconditionally packs
                // {PackageId}.targets, so dotnet pack would fail without this file. The
                // existing emitter handles the system-framework case naturally because the
                // source NativeReference uses an Exists() condition (the runtimes/<rid>/native
                // path is empty for system frameworks).
                ConsumerTargetsEmitter.Emit(new ConsumerTargetsEmitterOptions
                {
                    OutputDirectory = outputDirectory,
                    ModuleName = directModuleName,
                    PackageId = directPackageId,
                    EffectiveMinimumOSVersion = metadata.EffectiveMinimumOSVersion,
                    HasWrapperXCFramework = hasWrapperXcfw,
                    HasBridgeXCFramework = directHasBridgeSwift,
                    XcframeworkPath = null,
                    PlatformInfo = platformInfo,
                }, logger);

                // Same fail-closed C# verification gate as the xcframework path above — direct mode
                // is also a standalone, wrapper-compiling path that emits a consumer-facing binding
                // csproj (via BindingProjectEmitter), so a generator bug that emits non-compiling C#
                // must fail publication here too rather than ship a binding whose consumer build
                // breaks. This branch is already !sdkMode, so only the wrapper-compile and opt-out
                // conditions remain. The csproj name mirrors BindingProjectEmitter's own naming
                // (GetDefaultSwiftPackageId(ModuleName)), not the --package-id override, so the gate
                // finds the file it just wrote instead of soft-skipping.
                if (shouldCompileWrapper && !noVerifyCSharp)
                {
                    if (!VerifyGeneratedCSharp(
                            Path.Combine(outputDirectory,
                                $"{platformInfo.GetDefaultSwiftPackageId(directModuleName)}.csproj"),
                            logger, verificationPackageFeed))
                    {
                        EmitCommandFailureReport(
                            BindingFailureOutcomeKind.CSharpVerificationFailure,
                            "CSHARP_VERIFICATION_FAILURE", RecoveryStage.CSharpCompile,
                            "The generated C# failed in-generator compile verification; " +
                            "see the C# verification diagnostics above.");
                        context.ExitCode = 1;
                        return;
                    }
                }

                logger.LogInformation("Direct-mode binding project emitted successfully.");
            }
            catch (Exception ex)
            {
                logger.LogError("Failed to emit direct-mode binding project: {Message}", ex.Message);
                EmitCommandFailureReport(
                    BindingFailureOutcomeKind.ProjectEmissionFailure, "PROJECT_EMISSION_FAILURE",
                    RecoveryStage.Emit, $"Failed to emit direct-mode binding project: {ex.Message}");
                context.ExitCode = 1;
                return;
            }
        }
    }

    /// <summary>
    /// Resolves the sibling Apple binding packages the emitted C# actually needs, from the Swift
    /// modules whose types the generator resolved during this render.
    /// </summary>
    /// <remarks>
    /// <para>The input is <em>use</em>-derived, not import-derived. <c>AppleFrameworkImportDetector.Detect</c>
    /// answers the same question from a swiftinterface's <c>import</c> lines, which is the right
    /// source for the SDK's out-of-band <c>--detect-apple-cross-module-deps</c> mode (it has no
    /// generator run to observe). Inside a generation we have something strictly better: the set of
    /// types the emitted C# names. An import the public surface never exposes drops out, and a type
    /// reached through a re-exported umbrella — which no <c>import</c> line mentions — is still
    /// caught.</para>
    /// <para>The registry filter inside <c>ResolveDependencies</c> does the rest of the work: only
    /// modules carrying a <c>packageId</c> in <c>apple-frameworks.json</c> produce an edge, so
    /// modules resolved out of the OS-resident SDK (or out of the module being generated) contribute
    /// nothing. Failures are swallowed — a missing reference is a consumer compile error, but a
    /// crash here would fail a generation that is otherwise sound.</para>
    /// </remarks>
    private static IReadOnlyList<DetectedAppleFrameworkDependency>? ResolveSiblingAppleBindingPackages(
        string? currentModule,
        string appleVersion,
        ILogger logger)
    {
        if (!CrossModuleBindingReferences.Any)
            return null;

        try
        {
            var resolved = AppleFrameworkImportDetector.ResolveDependencies(
                CrossModuleBindingReferences.Current, currentModule ?? string.Empty, appleVersion);
            return resolved.Count > 0 ? resolved : null;
        }
        catch (System.Exception ex)
        {
            logger.LogWarning(
                "Could not resolve sibling Apple binding package references ({Message}); the emitted " +
                "csproj may be missing a PackageReference for a cross-framework type it names.",
                ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Run the C# verification gate on the emitted csproj. Returns true when publication may
    /// proceed (the C# compiled, or verification was inconclusive for a non-C# reason), false when
    /// the generated C# does not compile (the caller then fails publication with a non-zero exit).
    /// The gate answers exactly "does the emitted C# compile"; restore/infrastructure failures and
    /// verifier-internal errors are logged and pass through — a healthy binding is never failed for
    /// a cause that is not its own C#.
    /// </summary>
    private static bool VerifyGeneratedCSharp(string csprojPath, ILogger logger, string? verificationPackageFeed = null)
    {
        try
        {
            if (!System.IO.File.Exists(csprojPath))
            {
                logger.LogWarning("C# verification skipped: emitted csproj not found at {Path}", csprojPath);
                return true;
            }

            var repoRoot = MsbuildSarifCSharpVerifier.TryFindSwiftBindingsRepoRoot();
            var verification = MsbuildSarifCSharpVerifier.Verify(
                csprojPath, new SystemCommandRunner(), repoRoot, logger: logger,
                verificationPackageFeed: verificationPackageFeed);

            switch (verification.Outcome)
            {
                case CSharpVerificationOutcome.CompileErrors:
                    var errors = verification.CompilerErrors;
                    logger.LogError(
                        "SWIFTBIND113: the generated C# does not compile ({Count} error(s)); failing " +
                        "publication rather than shipping a binding whose consumer build breaks.",
                        errors.Count);
                    foreach (var e in errors.Take(20))
                        logger.LogError("  {Id} {File}({Line},{Col}): {Message}",
                            e.Id, e.FilePath, e.Line, e.Column, e.Message);
                    if (errors.Count > 20)
                        logger.LogError("  … and {More} more C# error(s).", errors.Count - 20);
                    return false;

                case CSharpVerificationOutcome.Inconclusive:
                    logger.LogWarning(
                        "C# verification inconclusive ({Reason}); the generated C# was not proven to " +
                        "compile in-generator. Not failing publication on a non-C# cause.",
                        verification.InconclusiveReason);
                    return true;

                default:
                    logger.LogInformation("C# verification passed: the generated C# compiles.");
                    return true;
            }
        }
        catch (System.Exception ex)
        {
            logger.LogWarning(
                "C# verification could not run ({Message}); not failing publication on a verifier-internal error.",
                ex.Message);
            return true;
        }
    }

    /// <summary>
    /// Writes the advisory input-graph sidecar: the supplied modules in dependency-first order and their
    /// real (import-derived) inter-module dependencies, as JSON. An orchestrator that runs the generator
    /// once per module unions these across a corpus to order a run-scoped verification feed — pack each
    /// binding feed-first, then verify the dependent against a populated feed. Advisory only: any failure
    /// is logged and swallowed so it can never fail a generation.
    /// </summary>
    private static void WriteInputGraphSidecar(
        string sidecarPath,
        string? primaryModuleName,
        string? primarySwiftInterfacePath,
        string? primaryDylibPath,
        string? primaryAbiJsonPath,
        string? primaryTbdPath,
        string? primaryXcframeworkPath,
        System.Collections.Generic.IReadOnlyList<FrameworkDependencyInfo>? resolvedDependencies,
        ILogger logger)
    {
        try
        {
            if (string.IsNullOrEmpty(primaryModuleName))
            {
                logger.LogWarning(
                    "Input-graph sidecar skipped: the primary module name could not be resolved.");
                return;
            }

            var inventory = InputInventory.FromCliInvocation(
                primaryModuleName: primaryModuleName,
                primarySwiftInterfacePath: primarySwiftInterfacePath,
                primaryDylibPath: primaryDylibPath,
                primaryAbiJsonPath: primaryAbiJsonPath,
                primaryTbdPath: primaryTbdPath,
                primaryXcframeworkPath: primaryXcframeworkPath,
                resolvedDependencies: resolvedDependencies);

            // An SDK/runtime module is never built by this run, so it never gates a sibling's order —
            // classify every unsupplied module as unresolved (isSdkModuleResolved: _ => false), keeping
            // it out of the supplied set the order and edges are computed over.
            var graph = BindingInputClosurePreflight.BuildGraph(inventory, isSdkModuleResolved: _ => false);

            var document = new InputGraphSidecarDocument
            {
                PrimaryModule = primaryModuleName,
                TopologicalOrder = graph.TopologicalOrder(logger).ToList(),
                ImportDependencies = graph.SuppliedImportDependencies()
                    .ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.Ordinal),
            };

            var json = System.Text.Json.JsonSerializer.Serialize(
                document, InputGraphSidecarJsonContext.Default.InputGraphSidecarDocument);

            var dir = Path.GetDirectoryName(Path.GetFullPath(sidecarPath));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(sidecarPath, json);
            logger.LogInformation("Wrote input-graph sidecar: {Path}", sidecarPath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "Input-graph sidecar could not be written ({Message}); continuing — it is advisory only.",
                ex.Message);
        }
    }

    /// <summary>
    /// Emits the Apple-supplement prototype csproj for the resolved supplement references and
    /// returns its path, or <c>null</c> when prototype emission wasn't requested (no
    /// <c>--apple-supplement-prototype-dir</c>) or nothing referenced a supplement type.
    /// Centralizes the three otherwise byte-identical emit blocks (xcframework, SDK, direct) so
    /// their <see cref="AppleSupplementPrototypeEmitter.Options"/> can no longer silently drift
    /// apart. The minimum-OS floor differs per mode (SDK mode pins a fixed floor by design — see
    /// the Apple-supplement decoupling), so it stays an explicit caller-supplied parameter rather
    /// than being baked in. Error handling is the caller's choice: the xcframework/direct paths let
    /// a failure propagate (loud), while the SDK path catches it to preserve the version-signal
    /// props emission that must still run.
    /// </summary>
    private static string? EmitAppleSupplementPrototype(
        string? appleSupplementPrototypeDir,
        PlatformInfo platformInfo,
        string? swiftRuntimeVersion,
        string? minimumOSVersion,
        ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(appleSupplementPrototypeDir) || !AppleSupplementReferences.Any)
            return null;

        var protoResult = AppleSupplementPrototypeEmitter.Emit(new AppleSupplementPrototypeEmitter.Options
        {
            PrototypeDirectory = appleSupplementPrototypeDir!,
            ReferencedIdentities = AppleSupplementReferences.Current,
            PlatformInfo = platformInfo,
            SwiftRuntimeVersion = swiftRuntimeVersion,
            MinimumOSVersion = minimumOSVersion,
        }, logger);
        return protoResult.CsprojPath;
    }

    /// <summary>
    /// Strip the leading "\" from a CLI value of the form "\@..." — the documented escape
    /// for passing "@rpath/..." names without triggering System.CommandLine's response-file
    /// handling. The stripped value is what flows into emitted DllImport string literals.
    /// </summary>
    private static string? StripCliAtEscape(string? value)
    {
        if (value != null && value.StartsWith("\\@", StringComparison.Ordinal))
            return value.Substring(1);
        return value;
    }

    /// <summary>
    /// Derives the Swift module name from a path of the canonical Apple-SDK swiftinterface
    /// layout: <c>&lt;Framework&gt;.framework/Modules/&lt;Module&gt;.swiftmodule/&lt;arch&gt;.swiftinterface</c>.
    /// Returns the module name (the parent dir's filename minus the <c>.swiftmodule</c> suffix),
    /// or null if the path doesn't match the expected layout.
    /// </summary>
    internal static string? DeriveModuleNameFromSwiftInterfacePath(string swiftInterfacePath)
    {
        if (string.IsNullOrWhiteSpace(swiftInterfacePath))
            return null;
        var parentDir = Path.GetDirectoryName(swiftInterfacePath);
        if (string.IsNullOrEmpty(parentDir))
            return null;
        var parentName = Path.GetFileName(parentDir);
        const string suffix = ".swiftmodule";
        if (!parentName.EndsWith(suffix, StringComparison.Ordinal))
            return null;
        var module = parentName.Substring(0, parentName.Length - suffix.Length);
        return string.IsNullOrEmpty(module) ? null : module;
    }

    // Parses the leading numeric component of an Apple supplement version string
    // (e.g. "26.0.0" → 26). Used to derive sdk_train.major when --apple-sdk-train-major
    // is not set explicitly. Fails loud on malformed input so a future train bump
    // can't silently fall back to the previous default.
    internal static int ParseAppleVersionMajor(string appleVersion)
    {
        if (string.IsNullOrWhiteSpace(appleVersion))
            throw new ArgumentException("--apple-version must not be empty.", nameof(appleVersion));
        var dot = appleVersion.IndexOf('.');
        var majorStr = dot >= 0 ? appleVersion.Substring(0, dot) : appleVersion;
        if (!int.TryParse(majorStr, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var major) || major <= 0)
            throw new ArgumentException($"--apple-version '{appleVersion}' is not a valid version (expected leading integer major).", nameof(appleVersion));
        return major;
    }

    /// <summary>
    /// Returns true when the CLI was invoked in direct (manual) mode against an Apple SDK
    /// system framework — i.e., no <c>--xcframework</c> was supplied and the runtime library
    /// name targets either an <c>@rpath/...</c> or an absolute <c>/System/Library/...</c>
    /// path. The direct-mode wrapper-compile and csproj-emit branches are gated on this
    /// predicate so non-system manual workflows (a local third-party .framework, a custom
    /// dylib path) keep their pre-existing "emit C# + Wrapper.swift only" behavior.
    /// Pulled out as a small helper so the gate is unit-testable in isolation from the
    /// rest of the CLI execution path.
    /// </summary>
    /// <summary>
    /// Whether a generation run (not <c>--compile-wrapper-only</c>) may collect the lowering receipt: an
    /// xcframework or an Apple framework whose wrapper the run compiles inline. A run that skips its
    /// wrapper compile leaves it to a later <c>--compile-wrapper-only</c> pass, which collects the receipt;
    /// a direct (-a/-d/-t) run of a non-Apple library compiles no wrapper the receipt could describe.
    /// </summary>
    internal static bool CollectsLoweringEvidenceInline(bool hasXcframework, string? libraryName, bool skipWrapperCompilation) =>
        !skipWrapperCompilation && (hasXcframework || IsSystemFrameworkTarget(hasXcframework, libraryName));

    /// <summary>The receipt a standalone generation collects by default, in its output directory.</summary>
    internal const string StandaloneLoweringReceiptFileName = "swift-lowering-receipt.json";

    /// <summary>
    /// What a standalone generation (an <c>--xcframework</c> run that compiles its wrapper, outside the
    /// SDK) collects and routes when it names no receipt of its own: the SDK's wrapper-compile defaults
    /// (<c>SwiftCollectLoweringEvidence</c> on iOS, Mac Catalyst, tvOS and every net11.0 target;
    /// <c>SwiftRouteBridges</c> on iOS, Mac Catalyst and tvOS), with the receipt beside the generated
    /// project. Null when the run is not standalone, names its own receipt, or binds with hand-authored
    /// evidence (which routes at generation, so the wrapper compile leaves the C# alone, as in the SDK).
    /// </summary>
    internal static (string ReceiptPath, bool Route)? StandaloneLoweringDefaults(
        bool hasXcframework, bool skipWrapperCompilation, bool sdkMode, string? explicitReceipt, bool explicitRoute,
        bool handAuthoredEvidence, bool noRouting, bool skipThunkCompilation, PlatformInfo platformInfo, string outputDirectory)
    {
        if (!IsStandaloneWrapperCompile(hasXcframework, skipWrapperCompilation, sdkMode) || handAuthoredEvidence
            || !string.IsNullOrWhiteSpace(explicitReceipt) || explicitRoute)
            return null;
        var routedPlatform = platformInfo.Platform is ApplePlatform.iOS or ApplePlatform.MacCatalyst or ApplePlatform.tvOS;
        var collects = routedPlatform || platformInfo.ManagedFramework == "net11.0";
        if (!collects)
            return null;
        // A bridge is assembled with the native thunks, so a run that skips them could not link one.
        return (Path.Combine(Path.GetFullPath(outputDirectory), StandaloneLoweringReceiptFileName),
            routedPlatform && !noRouting && !skipThunkCompilation);
    }

    /// <summary>A generation outside the SDK that compiles its <c>--xcframework</c> wrapper in the same run.</summary>
    internal static bool IsStandaloneWrapperCompile(bool hasXcframework, bool skipWrapperCompilation, bool sdkMode) =>
        hasXcframework && !skipWrapperCompilation && !sdkMode;

    /// <summary>
    /// Removes the default receipt in <paramref name="outputDirectory"/> before a standalone run that
    /// collects elsewhere or not at all, and returns the path removed. A run given hand-authored
    /// evidence leaves it in place: that evidence may be a receipt kept at the default path, and no
    /// comparison of path strings can prove otherwise on a case-insensitive or linked volume.
    /// </summary>
    internal static string? ClearStaleStandaloneReceipt(string outputDirectory, string? collectPath, bool handAuthoredEvidence)
    {
        if (handAuthoredEvidence)
            return null;
        var defaultReceipt = Path.Combine(Path.GetFullPath(outputDirectory), StandaloneLoweringReceiptFileName);
        // Collecting at the default path rewrites it, so leaving it in place is safe either way.
        if (!string.IsNullOrWhiteSpace(collectPath) && Path.GetFullPath(collectPath) == defaultReceipt)
            return null;
        if (!File.Exists(defaultReceipt))
            return null;
        SwiftWrapperLoweringEvidence.Discard(defaultReceipt);
        return defaultReceipt;
    }

    /// <summary>
    /// The platform a lowering receipt names its slices by (<c>ios</c>, <c>tvos</c>, <c>maccatalyst</c>,
    /// <c>macos</c>), read from the parsed platform so every spelling <c>--platform</c> accepts agrees.
    /// </summary>
    internal static string LoweringPlatform(PlatformInfo platformInfo) => platformInfo.Platform.ToString().ToLowerInvariant();

    /// <summary>
    /// True when the run can ship a packable Swift binding csproj, the one project whose TFM a
    /// released Runtime version requires to be explicit: outside SDK mode (the SDK owns its
    /// project), an xcframework run not forced to --objc (a pure-ObjC project is never packable;
    /// --objc has no effect on direct inputs), or a direct run against a system framework. A
    /// manual -a/-d/-t run against any other library emits C# and the wrapper only.
    /// </summary>
    internal static bool ShipsSwiftBindingProject(bool sdkMode, bool objcForced, bool hasXcframework, string? libraryName) =>
        !sdkMode && (hasXcframework ? !objcForced : IsSystemFrameworkTarget(hasXcframework, libraryName));

    /// <summary>
    /// The symbols of the members the library ships only in its simulator slice, read by diffing the
    /// simulator slice's ABI against the device slice's, or null when the xcframework has no device
    /// slice for the platform. The binding is generated from the simulator slice and serves both, so
    /// these members are refused on a device (<see cref="SimulatorOnlyMembers"/>), where the wrapper
    /// compile cannot export them.
    /// </summary>
    internal static IReadOnlySet<string>? DetectSimulatorOnlySymbols(
        string xcframeworkPath, XCFrameworkResolution simulatorResolution, PlatformInfo platformInfo,
        IReadOnlyList<string>? frameworkDependencies, ILogger logger, ICommandRunner? commandRunner = null)
    {
        if (!platformInfo.HasSimulatorVariant)
            return null;
        var resolveDirectory = Directory.CreateTempSubdirectory("swiftbindings-device-abi-").FullName;
        // The device slice is read only for this comparison: none of what resolving it records is a
        // decision about this generation's inputs, so it must not reach the report or --strict-inputs.
        var inputResolution = InputResolutionReport.Snapshot();
        try
        {
            XCFrameworkResolution device;
            try
            {
                device = XCFrameworkResolver.Resolve(
                    xcframeworkPath, resolveDirectory, XCFrameworkPlatformTarget.Device,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, commandRunner,
                    platformInfo: platformInfo, companionFrameworkPaths: frameworkDependencies);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogDebug("No device slice to compare simulator-only members against: {Message}", ex.Message);
                return null;
            }
            // A simulator-only xcframework falls back to its simulator slice: nothing to refuse.
            if (device.IsSimulatorSlice)
                return null;
            var detected = SimulatorOnlyMemberDetector.Detect(simulatorResolution.AbiJsonPath, device.AbiJsonPath, logger);
            return detected.Symbols.Count > 0 ? detected.Symbols : null;
        }
        finally
        {
            InputResolutionReport.Restore(inputResolution);
            try { Directory.Delete(resolveDirectory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static bool IsSystemFrameworkTarget(bool hasXcframework, string? libraryName)
    {
        if (hasXcframework || string.IsNullOrEmpty(libraryName))
            return false;
        return libraryName.StartsWith("@rpath/", StringComparison.Ordinal)
            || libraryName.StartsWith("/System/Library/", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns true when <c>--link-framework</c> or <c>--link-library</c> was supplied without
    /// <c>--xcframework</c>. Those flags declare system frameworks/libraries for the wrapper link
    /// of a force-loaded static-archive source, which only exists on the <c>--xcframework</c>
    /// path; in <c>-a/-d/-t</c> direct mode there is no wrapper link to consume them. The CLI
    /// fails closed on this combination rather than silently dropping the author's declared
    /// dependencies (which would yield a wrapper that fails to resolve symbols at load). Empty
    /// arrays do not trip the guard. Pulled out as a small helper so the gate is unit-testable.
    /// </summary>
    internal static bool LinkDependenciesSuppliedWithoutXcframework(
        bool hasXcframework, string[]? linkFrameworks, string[]? linkLibraries)
        => !hasXcframework
            && (((linkFrameworks?.Length ?? 0) > 0) || ((linkLibraries?.Length ?? 0) > 0));

    /// <summary>
    /// Computes the library name baked into generated <c>[LibraryImport]</c> and
    /// <c>LoadFromSymbol</c> strings. For an Apple <b>system</b> framework target the embedded
    /// name is reduced to the bare framework/module name (e.g. <c>"CryptoKit"</c>) rather than
    /// the <c>@rpath/Name.framework/Name</c> install path. Non-system bindings (user
    /// xcframeworks, app-bundled dylibs) are returned unchanged — their install name IS
    /// <c>@rpath/Name.framework/Name</c> and resolves directly on device.
    ///
    /// Why bare names for system frameworks: <c>Swift.Runtime.SwiftFrameworkResolver</c> is
    /// registered for the binding assembly from its <c>[ModuleInitializer]</c> and maps a bare
    /// name through an ordered search list whose last entry is
    /// <c>/System/Library/Frameworks/Name.framework/Name</c>, so the framework resolves on a
    /// physical device. On NativeAOT the per-assembly DllImport resolver is NOT consulted for
    /// an already dyld-style <i>path</i> name — the runtime hands it straight to dyld — so a
    /// <c>[LibraryImport("@rpath/Name.framework/Name")]</c> metadata accessor throws
    /// <see cref="System.DllNotFoundException"/> on device (the system framework is not
    /// reachable via <c>@rpath</c> there) even though it resolves on the simulator. This bites
    /// a generic type's <c>$s…Ma</c> accessor in particular: unlike a non-generic type it has
    /// no <c>@_cdecl</c> wrapper-DLL primary to fall back from, so the raw <c>@rpath</c> import
    /// is the only path and it fails. Bare names also avoid the macios linker's
    /// <c>.framework/</c> substring scan that force-adds <c>-framework X</c> (BlastRadius #9).
    /// This mirrors the Apple supplement's <c>AppleTypesCsEmitter.ResolveLibraryPath</c>, which
    /// already emits bare system-framework names for the same reasons.
    /// </summary>
    internal static string ResolveRuntimeLibraryName(
        string runtimeLibraryName, string? moduleName, bool isSystemFrameworkTarget)
        => isSystemFrameworkTarget && !string.IsNullOrEmpty(moduleName)
            ? moduleName
            : runtimeLibraryName;

    /// <summary>
    /// The wrapper identity context of a run that generates <paramref name="platformInfo"/>'s copy: its
    /// full target framework, the version of the platform SDK the selected Xcode resolves (the one the
    /// surface is generated from and the wrapper compiled against), and the generator. Null, with a
    /// warning, when the SDK cannot be identified: the binding then records no identity and its
    /// wrapper is not checked against it.
    /// </summary>
    internal static WrapperIdentityContext? ResolveWrapperIdentityContext(PlatformInfo platformInfo, ICommandRunner commandRunner, ILogger logger)
    {
        var (exitCode, stdout, _) = commandRunner.Run("xcrun", $"--sdk {platformInfo.DeviceSlice.SdkName} --show-sdk-version");
        var sdk = exitCode == 0 ? stdout.Trim() : "";
        if (sdk.Length == 0 || !sdk.All(c => char.IsAsciiDigit(c) || c == '.'))
        {
            logger.LogWarning("The {Sdk} SDK's version could not be read (xcrun --sdk {Sdk} --show-sdk-version), so the binding records no wrapper identity.",
                platformInfo.DeviceSlice.SdkName, platformInfo.DeviceSlice.SdkName);
            return null;
        }
        return new WrapperIdentityContext(platformInfo.PackTfm, sdk, SwiftLoweringEvidenceCollector.Generator);
    }

    /// <summary>
    /// Validate the <c>--platform-version</c> CLI value against the canonical Apple TPV
    /// shape "&lt;major&gt;.&lt;minor&gt;" (e.g. "26.0", "26.2"). The version segment of a
    /// .NET Apple TFM only accepts this two-integer form — anything else (a typo like
    /// "26.two", an unwanted pre-release tail like "26.2-preview", trailing whitespace
    /// from a poorly-quoted shell invocation) would propagate into the emitted
    /// <c>&lt;TargetFramework&gt;</c> element and only fail later with an opaque
    /// MSBuild/NuGet error.
    /// </summary>
    internal static bool IsValidPlatformVersion(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        return System.Text.RegularExpressions.Regex.IsMatch(value, @"^\d+\.\d+$");
    }

    /// <summary>
    /// Returns true when the run is on the publishable path and therefore requires an
    /// explicit <c>--platform-version</c>. The emitted csproj is packable iff the Runtime
    /// version it targets (<c>--swift-runtime-version</c>, else the generator's baked version)
    /// is not the dev sentinel — the same resolution and the same test as
    /// <see cref="BindingProjectEmitter"/>'s <c>isPackable</c> gate. On that path, silently
    /// inheriting <c>PlatformInfo.DefaultPlatformVersion</c> would label the published nupkg
    /// for the wrong SDK cut. A source build bakes the sentinel, so only a released generator
    /// requires the flag when <c>--swift-runtime-version</c> is omitted.
    /// </summary>
    internal static bool RequiresExplicitPlatformVersion(string? swiftRuntimeVersion) =>
        !RuntimeVersionRange.IsDevSentinel(BindingProjectEmitter.ResolveSwiftRuntimeVersion(swiftRuntimeVersion));

    /// <summary>
    /// Fail-closed gate for the mixed-framework ObjC pipeline. The caller only runs the pipeline
    /// when the framework HAS a detected ObjC surface, so a non-zero pipeline exit OR a null
    /// module means we tried to bind a known ObjC surface and failed. When this returns true,
    /// <c>Execute</c> propagates a non-zero exit code and refuses to emit a binding at all —
    /// silently degrading to a Swift-only package would drop the ObjC types with no diagnostic
    /// AND bypass <c>SWIFTBIND039</c> (which only fires when the emitted metadata still says
    /// "Mixed"). A null result means the pipeline never ran (not a mixed framework) → never abort.
    /// </summary>
    /// <remarks>
    /// Single oracle shared by the pre-Swift parse gate (<see cref="ObjCParseResult"/>) and the
    /// post-Swift FilterAndEmit gate (<see cref="ObjCPipelineResult"/>). Both result types carry
    /// the same exit-code + module shape; the overloads unwrap and delegate to the shared core.
    /// </remarks>
    internal static bool ShouldAbortForFailedMixedObjC(int exitCode, ObjCModule? module)
        => exitCode != 0 || module == null;

    /// <inheritdoc cref="ShouldAbortForFailedMixedObjC(int, ObjCModule?)"/>
    internal static bool ShouldAbortForFailedMixedObjC(ObjCPipelineResult? mixedObjcResult)
        => mixedObjcResult is not null
           && ShouldAbortForFailedMixedObjC(mixedObjcResult.ExitCode, mixedObjcResult.Module);

    /// <inheritdoc cref="ShouldAbortForFailedMixedObjC(int, ObjCModule?)"/>
    internal static bool ShouldAbortForFailedMixedObjC(ObjCParseResult? mixedParse)
        => mixedParse is not null
           && ShouldAbortForFailedMixedObjC(mixedParse.ExitCode, mixedParse.Module);

    /// <summary>
    /// Decides what to do with the post-loop wrapper compile's stripped-symbol set. This is the
    /// retirement seam for <see cref="StrippedSymbolCSharpReconciler"/>: on the verify-recover loop
    /// path the loop has already settled the surface through its own render/re-render machinery, so
    /// the reconciler is never invoked. The loop's convergence predicate is a clean wrapper compile,
    /// not a zero-strip surface, so a non-empty stripped-symbol set can still reach here; on the loop
    /// path we no longer claw those members back, so any residual strip must fail closed rather than
    /// ship a dangling P/Invoke. Off the loop path (SDK two-pass, <c>--compile-wrapper-only</c>) the
    /// reconciler still owns the claw-back. Extracted as a pure function so the "reconciler not
    /// invoked on the loop path" invariant is unit-testable.
    /// </summary>
    internal static StrippedSymbolDisposition ClassifyStrippedSymbols(
        bool onVerifyRecoverLoopPath, int strippedSymbolCount)
        => strippedSymbolCount <= 0
            ? StrippedSymbolDisposition.None
            : onVerifyRecoverLoopPath
                ? StrippedSymbolDisposition.FailClosedOnLoopPath
                : StrippedSymbolDisposition.Reconcile;

    /// <summary>
    /// A1: persist a pure-ObjC binding's dropped-symbol diagnostics into the output directory's
    /// binding manifest (and the rederived <c>binding-report.json</c>). A pure-ObjC binding runs no
    /// Swift generation pass, so no manifest exists yet and this is the sole writer — it builds a
    /// Partial manifest carrying only the ObjC section, which <see cref="BindingReportProjection"/>
    /// folds into the <c>SkipTriage</c>/<c>ReviewCount</c> gate. No-op when the run produced no
    /// diagnostics object (an early resolve failure before any emission).
    /// </summary>
    private static void PersistPureObjCSkipReport(
        string outputDirectory, string moduleName, ObjCBindingDiagnostics? diagnostics, ILogger logger)
    {
        if (diagnostics == null)
            return;

        var manifest = new BindingArtifactManifest
        {
            Module = moduleName,
            GeneratorVersion = BindingArtifactManifestStore.GetGeneratorVersion(),
            Status = ManifestStatus.Partial,
            PartialReason =
                "Pure-ObjC binding: no Swift generation phase runs, so the manifest carries only the ObjC skip section.",
            ObjC = ObjCSection.From(diagnostics),
        };
        BindingArtifactManifestStore.Write(manifest, outputDirectory, logger);
    }

    /// <summary>
    /// Selects the platform-appropriate framework search path (<c>-F</c> slice dir) for each
    /// resolved dependency, so a cross-framework <c>#import</c> in an ObjC umbrella header resolves
    /// during the clang AST dump. Falls back to the opposite slice when only one platform variant
    /// was resolved (a device-only / simulator-only dependency). Used on the mixed-framework path,
    /// where the full <see cref="FrameworkDependencyInfo"/> set (manual + auto-detected) is known.
    /// </summary>
    internal static IReadOnlyList<string> SelectObjCDependencySearchPaths(
        IReadOnlyList<FrameworkDependencyInfo>? resolvedDependencies,
        XCFrameworkPlatformTarget platformTarget)
    {
        var paths = new List<string>();
        if (resolvedDependencies == null) return paths;
        foreach (var dep in resolvedDependencies)
        {
            var primary = platformTarget == XCFrameworkPlatformTarget.Device
                ? dep.DeviceFrameworkSearchPath
                : dep.SimulatorFrameworkSearchPath;
            var fallback = platformTarget == XCFrameworkPlatformTarget.Device
                ? dep.SimulatorFrameworkSearchPath
                : dep.DeviceFrameworkSearchPath;
            var chosen = primary ?? fallback;
            if (!string.IsNullOrEmpty(chosen)) paths.Add(chosen!);
        }
        return paths;
    }

    /// <summary>
    /// Resolves each <c>--framework-dependency</c> xcframework to its platform-appropriate slice
    /// directory for use as an ObjC clang <c>-F</c> path. Used on the pure-ObjC generation paths,
    /// which return before the full dependency resolution runs (those paths have no Swift
    /// resolution to anchor it). Unparseable / slice-less dependencies are skipped (best-effort,
    /// matching the sibling resolver).
    /// </summary>
    internal static IReadOnlyList<string> ResolveObjCDependencySliceDirs(
        string[]? frameworkDependencies,
        XCFrameworkPlatformTarget platformTarget,
        ILogger logger,
        PlatformInfo? platformInfo)
    {
        var paths = new List<string>();
        if (frameworkDependencies == null) return paths;
        foreach (var dep in frameworkDependencies)
        {
            var slice = XCFrameworkResolver.TryResolveSliceSearchPath(dep, platformTarget, logger, platformInfo);
            if (slice != null) paths.Add(slice);
        }
        return paths;
    }

    /// <summary>
    /// Merges explicit/resolved dependency <c>-F</c> slice dirs with auto-detected sibling framework
    /// search paths into one ordered, normalized, de-duplicated list for the ObjC clang AST dump.
    /// Dependency paths lead, siblings follow: clang searches <c>-F</c> directories left-to-right and
    /// takes the first match, so a deliberately-declared <c>--framework-dependency</c> must outrank an
    /// incidental co-located sibling that happens to export the same module name. De-duplication (via
    /// <see cref="Path.GetFullPath(string)"/>) collapses a <c>--framework-dependency</c> that is also a
    /// co-located sibling onto its first (dependency) position.
    /// </summary>
    internal static IReadOnlyList<string> MergeObjCFrameworkSearchPaths(
        IReadOnlyList<string> siblingSearchPaths,
        IEnumerable<string> dependencySearchPaths)
    {
        var ordered = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? p)
        {
            if (string.IsNullOrEmpty(p)) return;
            var full = Path.GetFullPath(p);
            if (seen.Add(full)) ordered.Add(full);
        }
        foreach (var p in dependencySearchPaths) Add(p);
        foreach (var p in siblingSearchPaths) Add(p);
        return ordered;
    }

    /// <summary>
    /// Finding 50 fail-closed gate: under <c>--strict-inputs</c> (the CI compile gate's strict
    /// mode), a generation whose input edge degraded — a device→simulator slice fallback, a
    /// missing swiftinterface, an ABI-JSON fallback, an ambiguous TBD pick, or a degraded
    /// auto-detected dependency — must fail rather than ship a silently-shrunk API surface. The
    /// degradations are recorded on the ambient <see cref="InputResolutionReport"/> during
    /// resolution and dependency parsing; this predicate is the single decision point so a future
    /// refactor of <c>Execute</c> can't quietly turn the gate back into warn-and-continue.
    /// </summary>
    internal static bool ShouldFailClosedOnDegradedInputs(bool strictInputs, bool hasDegradations)
        => strictInputs && hasDegradations;

    /// <summary>
    /// Finding 50: when <c>--strict-inputs</c> is set and at least one input-resolution degradation
    /// was recorded, logs the SWIFTBIND027 diagnostics (one per degradation plus a summary) and
    /// returns <c>true</c> so the caller aborts the generation with a non-zero exit rather than
    /// reporting success on a silently-narrowed binding. Returns <c>false</c> otherwise (the
    /// graceful, exit-0 path). Every generation route calls this, so the fail-closed guarantee has
    /// no per-path holes, but the gate sits at a different point per route: the <c>--objc</c>-forced
    /// pure-ObjC path and the Swift-resolution-failed ObjC fallback gate BEFORE emission (before
    /// <c>ObjCPipeline.Run</c>), whereas the Swift path gates AFTER <c>GenerateBindings</c> has
    /// already emitted the C# and persisted the manifest — but still before the downstream
    /// compilation/packaging phases that would consume and ship it, so a degraded Swift binding is
    /// never built or packed. The per-degradation SWIFTBIND027 error lines (not a persisted file)
    /// are the authoritative decision list the summary line points to, because not every route
    /// writes a manifest: the pure-ObjC routes emit no <see cref="BindingArtifactManifest"/>, so
    /// only the Swift path also persists the inputResolution section to binding-artifact-manifest.json.
    /// </summary>
    internal static bool EmitStrictInputsFailureIfDegraded(bool strictInputs, ILogger logger)
    {
        if (!ShouldFailClosedOnDegradedInputs(strictInputs, InputResolutionReport.HasDegradations))
            return false;

        foreach (var decision in InputResolutionReport.Decisions)
        {
            if (decision.Severity == InputResolutionSeverity.Degradation)
                logger.LogError("SWIFTBIND027: degraded input resolution ({Category}): {Detail}", decision.Category, decision.Detail);
        }
        logger.LogError("SWIFTBIND027: input resolution degraded under --strict-inputs; failing the generation. Each degraded input is listed in the SWIFTBIND027 entries above.");
        return true;
    }

    /// <summary>
    /// The strict-inputs gate plus its failure-report emission. This abort exits nonzero AFTER a
    /// successful generation already cleared any stale <c>binding-failure-report.json</c>, so the
    /// gate must write the structured report itself — the report's evidence carries each recorded
    /// degradation, mirroring the SWIFTBIND027 lines the gate logs. Returns true when the
    /// generation must abort.
    /// </summary>
    internal static bool FailStrictInputsWithReport(
        bool strictInputs,
        string? moduleName,
        BindingFailureInputPaths inputs,
        string outputDirectory,
        ILogger logger)
    {
        if (!EmitStrictInputsFailureIfDegraded(strictInputs, logger))
            return false;

        var degradations = InputResolutionReport.Decisions
            .Where(d => d.Severity == InputResolutionSeverity.Degradation)
            .Select(d => $"{d.Category}: {d.Detail}");
        BindingsGenerator.EmitFatalExitReport(
            moduleName, BindingFailureOutcomeKind.StrictInputsDegraded, "SWIFTBIND027",
            RecoveryStage.Parse, string.Join(" | ", degradations), inputs, outputDirectory, logger);
        return true;
    }

    /// <summary>
    /// Failure-report inputs for a pure-ObjC lane. The lane consumes no ABI JSON, TBD, or
    /// swiftinterface; its one native input is the resolved framework binary, carried in the
    /// dylib slot (it IS the Mach-O dynamic library being bound) so the input fingerprint stays
    /// framework-specific rather than platform-only.
    /// </summary>
    internal static BindingFailureInputPaths PureObjCFailureInputs(
        XCFrameworkResolver.ObjCFrameworkResolution resolution, PlatformInfo platformInfo) => new(
            null,
            Path.Combine(
                resolution.FrameworkSearchPath,
                $"{resolution.FrameworkDirectoryName}.framework",
                resolution.FrameworkDirectoryName),
            null, null, platformInfo.Platform.ToString());

    /// <summary>
    /// Writes the structured failure report for a pure-ObjC lane whose pipeline exited nonzero.
    /// The lane propagates the pipeline's exit code directly and the ObjC module identity is
    /// already resolved at that point, so the exit must leave the artifact; a zero exit writes
    /// nothing. Stage attribution follows the pipeline's shape: no parsed module means the
    /// clang/AST/umbrella-header phase died (Parse); a parsed module that still failed died in
    /// filtering or companion emission (Emit).
    /// </summary>
    internal static void ReportPureObjCPipelineFailure(
        ObjCPipelineResult result,
        string moduleName,
        BindingFailureInputPaths inputs,
        string outputDirectory,
        ILogger logger)
    {
        if (result.ExitCode == 0)
            return;

        BindingsGenerator.EmitFatalExitReport(
            moduleName, BindingFailureOutcomeKind.ObjCPipelineFailure, "OBJC_PIPELINE_FAILURE",
            result.Module == null ? RecoveryStage.Parse : RecoveryStage.Emit,
            result.ErrorMessage, inputs, outputDirectory, logger);
    }

    /// <summary>
    /// Finding 50: records every auto-detected-but-unresolved companion dependency as a
    /// <see cref="InputResolutionCategory.Dependency"/> degradation and emits the consumer-facing
    /// warning. An unresolved dependency shrinks the API surface exactly like one that resolves but
    /// fails to parse (<see cref="Program"/> records that case) — its types resolve to
    /// <c>AnyType</c> and secondary gates prune the members that reference them — so it must be a
    /// recorded degradation that <c>--strict-inputs</c> can escalate to a hard failure (SWIFTBIND027)
    /// rather than a silent exit-0 on a narrowed binding. This recording happens before the
    /// fail-closed gate at the call site so the degradation is counted. Only genuine <c>@rpath</c>
    /// companion frameworks reach here: <see cref="BinaryDependencyAnalyzer.ParseOtoolOutput"/>
    /// already filters system/OS-resident frameworks (absolute <c>/System/...</c> paths and
    /// <c>/usr/lib/swift</c>), so this does not fire on Apple SDK linkage. Returns the count recorded.
    /// </summary>
    internal static int RecordUnresolvedDependencyDegradations(
        IReadOnlyList<DetectedDependency> unresolvedDependencies, ILogger logger)
    {
        foreach (var unresolved in unresolvedDependencies)
        {
            var reason = unresolved.UnresolvedReason ?? "missing-xcframework";
            InputResolutionReport.RecordDegradation(
                InputResolutionCategory.Dependency,
                $"Auto-detected dependency '{unresolved.FrameworkName}' could not be resolved to an xcframework " +
                $"({reason}); its types will resolve to AnyType and dependent members will be pruned.");
            logger.LogWarning("{Message}",
                BindingsGenerator.FormatDependencyWarning(unresolved.FrameworkName, reason));
        }
        return unresolvedDependencies.Count;
    }

    /// <summary>
    /// Finding 50: records a <see cref="InputResolutionCategory.Dependency"/> degradation when
    /// automatic dependency analysis failed systemically. <see cref="BinaryDependencyAnalyzer.Analyze"/>
    /// returns <c>null</c> ONLY on a non-zero <c>otool -L</c> exit (an empty-but-successful scan
    /// returns a non-null result with empty lists), so a <c>null</c> result means EVERY companion
    /// dependency is invisible and the API surface silently shrinks (dependent types resolve to
    /// <c>AnyType</c>). Mirroring Finding 63's tri-state probe philosophy, a systemic analysis failure
    /// is itself a degradation — not a clean "no dependencies" — so <c>--strict-inputs</c> fails closed
    /// instead of exiting 0 on a silently-narrowed binding.
    /// </summary>
    internal static void RecordSystemicDependencyAnalysisFailure(ILogger logger)
    {
        InputResolutionReport.RecordDegradation(
            InputResolutionCategory.Dependency,
            "Automatic dependency analysis failed (otool -L returned non-zero); companion " +
            "dependencies could not be detected and any dependent types will resolve to AnyType, " +
            "pruning dependent members.");
        logger.LogWarning(
            "Automatic dependency analysis failed; dependent members may be silently pruned.");
    }

    /// <summary>
    /// Classifies a framework as "Mixed" (Swift API + an embedded ObjC companion) iff the ObjC
    /// pipeline both <b>succeeded</b> (exit 0) AND produced at least one bindable ObjC type — a
    /// class, protocol, category, <b>or a bridgeable enum</b> — <i>after</i> mixed-framework
    /// filtering. A zero-exit run that filtered down to zero bindable types is deliberately treated
    /// as a plain Swift framework — there is no managed ObjC surface to embed, so emitting a
    /// companion (and its <c>SWIFTBIND039</c> contract) would be spurious.
    ///
    /// <para>The enum term is load-bearing and MUST stay in lockstep with the companion-emission
    /// gate in <c>ObjCPipeline.FilterAndEmit</c> (which skips emission only when
    /// classes/protocols/categories/enums are ALL zero). A bridged <c>NS_ENUM</c>/<c>NS_OPTIONS</c>
    /// with no accompanying ObjC class still forces a companion — a synthesized bridge record
    /// resolves a Swift member (e.g. <c>validate(options:)</c>) to that companion's <c>[Flags]</c>
    /// enum. If this predicate drops the enum term while the pipeline still emits the companion, the
    /// framework is mis-classified "Swift", the SDK never builds/references the companion
    /// (<c>_BuildMixedObjCCompanion</c>/<c>_ReferenceMixedObjCCompanion</c> are both gated on
    /// <c>FrameworkType == 'Mixed'</c>), and the Swift binding's reference to the enum fails with
    /// CS0234 — the exact failure mode of an enum-only companion (no class-bearing PackGate fixture
    /// exercises that shape).</para>
    ///
    /// This is the same predicate that decides <c>frameworkType</c> and whether an
    /// <c>objcProjectName</c> is recorded, so the companion-embed machinery and the metadata agree
    /// by construction. Callers that detected an ObjC surface but reach here with a non-zero exit
    /// are handled earlier by <see cref="ShouldAbortForFailedMixedObjC"/>.
    /// </summary>
    internal static bool IsMixedFramework(ObjCPipelineResult? mixedObjcResult)
        => mixedObjcResult?.ExitCode == 0
           && (mixedObjcResult.Module?.Classes.Count > 0
               || mixedObjcResult.Module?.Protocols.Count > 0
               || mixedObjcResult.Module?.Categories.Count > 0
               || mixedObjcResult.Module?.Enums.Count > 0);

    /// <summary>
    /// Whether the in-loop C# verify-recover leg can soundly verify this render's emitted C#. The
    /// leg is sound only when the emitted C# does not reference an ObjC companion assembly: that
    /// companion is built AFTER <c>GenerateBindings</c> returns, and the in-loop verification csproj
    /// deliberately does not reference it (<c>ObjCProjectFileName = null</c>), so a C# member that
    /// USES a bridged ObjC type would fail to resolve in-loop and be withdrawn on a false error.
    /// The emitted C# references a companion type iff at least one bridged ObjC record was threaded
    /// into generation. So two shapes both emit companion-free C# and ARE in-loop verifiable: a
    /// framework with no ObjC surface at all (<paramref name="mixedObjcResolution"/> null), and a
    /// "potential mixed" framework whose ObjC bridge filtered to zero records — an umbrella header
    /// that only re-exports the Swift module (<paramref name="mixedBridgeRecords"/> empty). A
    /// framework that actually bridges ≥1 ObjC record keeps the post-loop publication gate
    /// (fail-closed) unchanged.
    ///
    /// <para>The other precondition is that this generation mode actually renders a C# surface this run
    /// owns — <paramref name="verifiableProjectMode"/>. It is deliberately NOT "the Swift wrapper loop is
    /// active": the C# leg verifies the emitted C# through a binding csproj it writes for itself, and the
    /// Apple system-framework direct path emits that same C# even though it has no resolved xcframework.
    /// Keying this gate on the wrapper delegate is what left that path with no withdrawal/re-emit net at
    /// all. What the flag must mean at every call site is "the run reaches a branch that emits a C#
    /// binding for this module" — a mode that emits nothing has nothing to build and nothing to recover
    /// into.</para>
    ///
    /// <para>SDK mode is deliberately NOT a decline. It once was, on the reasoning that the SDK defers
    /// wrapper and project emission to its own passes — true of the SDK's xcframework flow, which passes
    /// <c>--skip-wrapper-compilation</c> and therefore already fails <paramref
    /// name="verifiableProjectMode"/> without any help from an SDK test, and true of the pure-ObjC flow,
    /// which returns long before this gate. It is NOT true of the SDK's Apple system-framework flow: that
    /// one compiles the wrapper inside the generator and hands the emitted C# straight to the consuming
    /// project, so an <c>sdkMode</c> decline left the single production path for Apple framework bindings
    /// with no C# recovery net at all — one unbindable member turned into a raw compiler error in the
    /// consumer's build. The verification project the loop writes there is a proxy for a project that
    /// never ships (the consumer compiles the .cs under its own MSBuild inputs), but it errs in the safe
    /// direction: it builds with <c>TreatWarningsAsErrors=false</c> and none of the consumer's analyzers,
    /// so it under-reports rather than over-reports, and a member it cannot see failing simply keeps
    /// today's behaviour of surfacing in the consumer's build.</para>
    /// </summary>
    internal static bool CanVerifyCSharpInLoop(
        bool verifiableProjectMode,
        bool noVerifyCSharp,
        XCFrameworkResolver.ObjCFrameworkResolution? mixedObjcResolution,
        IReadOnlyList<TypeRecord>? mixedBridgeRecords)
        => verifiableProjectMode && !noVerifyCSharp
           && (mixedObjcResolution == null
               || mixedBridgeRecords == null
               || mixedBridgeRecords.Count == 0);

    /// <summary>
    /// Whether an Apple system-framework direct run should hang the verify-recover loop off its own
    /// wrapper compile and emitted C#. This is the shared gate for BOTH planes: it says the run reaches
    /// the direct-mode branches that compile a wrapper and render a binding, which is exactly what the
    /// loop needs something to grade.
    ///
    /// <para>Two details are load-bearing. It tests <paramref name="skipWrapperCompilation"/> rather than
    /// the command's <c>shouldCompileWrapper</c> flag because the direct path only raises that flag AFTER
    /// generation — the argument validation it hangs off runs post-emission — so reading it here would
    /// always see false and disable the loop for the entire mode; for a system-framework target the two
    /// say the same thing. And the architecture test is a positive allowlist rather than "anything but
    /// <c>all</c>": <c>--wrapper-architectures</c> is likewise only validated after
    /// <c>GenerateBindings</c> returns, so a bogus token would otherwise spend a whole verify-recover
    /// loop before the command rejects it. Only the two single-slice values this mode actually generates
    /// for qualify.</para>
    /// </summary>
    internal static bool IsDirectModeRecoveryLoopTarget(
        bool hasXcframework,
        string? libraryName,
        bool skipWrapperCompilation,
        string? wrapperArchitectures,
        string? directModuleName)
    {
        if (hasXcframework || skipWrapperCompilation || string.IsNullOrEmpty(directModuleName))
            return false;
        if (!IsSystemFrameworkTarget(hasXcframework, libraryName))
            return false;
        var arch = wrapperArchitectures?.ToLowerInvariant() ?? "simulator";
        return arch == "simulator" || arch == "device";
    }

    /// <summary>
    /// Why a direct-mode wrapper CPU-arch decision could not be made, or that it was.
    /// </summary>
    internal enum DirectWrapperArchOutcome
    {
        /// <summary>A primary (and any extra) architecture was decided.</summary>
        Decided,

        /// <summary><c>--target-architectures</c> carried a token that is not an architecture.</summary>
        InvalidArchitectureToken,

        /// <summary>An explicitly requested architecture is absent from the source slice (SWIFTBIND052).</summary>
        UnsatisfiableRequest,
    }

    /// <summary>
    /// Whether the SDK's deferred wrapper compile builds the slice the render pass's probe compiles —
    /// the platform's primary slice, the simulator where the platform has one. The probe grades only
    /// that slice, so it may withdraw members only when the shipped wrapper is built from it too: a
    /// device-resolved framework or a device-only wrapper (<c>--wrapper-architectures device</c>) on
    /// a platform with a simulator is graded by the deferred compile alone.
    /// </summary>
    internal static bool DeferredCompileBuildsProbeSlice(
        bool platformHasSimulator, bool resolvedSimulatorSlice, string wrapperArchitectures) =>
        !platformHasSimulator || (resolvedSimulatorSlice && wrapperArchitectures != "device");

    /// <summary>
    /// The direct-mode wrapper CPU-arch decision: which architecture the wrapper's PRIMARY compile
    /// targets, and which extra architectures are folded in afterwards. Extracted so the verify-recover
    /// loop's in-emission compile and the post-loop publication compile read ONE decision. The loop
    /// grades a member by compiling it, so grading a different architecture than the shipped wrapper is
    /// built for judges the surface on the wrong slice — an architecture-specific compile error either
    /// withdraws a member that would have compiled, or goes unseen until the post-loop compile fails the
    /// whole binding. Deriving it twice is what would let them drift.
    ///
    /// <para>The decision is a pure function of <c>--target-architectures</c> and the platform, so it can
    /// be taken at either site. The loop takes it with a silent logger and ignores a non-<see
    /// cref="DirectWrapperArchOutcome.Decided"/> outcome (leaving the slice at its default): the
    /// post-loop branch owns the one authoritative diagnostic for each failure, and duplicating it here
    /// would double-voice SWIFTBIND052.</para>
    /// </summary>
    internal static DirectWrapperArchOutcome DecideDirectWrapperArchitectures(
        string? targetArchitectures,
        PlatformInfo platformInfo,
        ILogger logger,
        out bool autoMatchSource,
        out string? primaryArch,
        out List<string> extraArchs)
    {
        primaryArch = null;
        extraArchs = new List<string>();
        autoMatchSource = string.Equals(targetArchitectures?.Trim(), "auto", StringComparison.OrdinalIgnoreCase);

        List<string> requestedArchs;
        if (autoMatchSource)
        {
            requestedArchs = new List<string>();
        }
        else
        {
            var parsed = BindingsGenerator.ParseTargetArchitectures(targetArchitectures, logger);
            if (parsed == null)
                return DirectWrapperArchOutcome.InvalidArchitectureToken;
            requestedArchs = parsed;
        }

        // There is no source xcframework to inspect, so the "auto" basis is synthetic and derived from
        // PlatformInfo rather than the active compile slice.
        var (basisArchs, basisSliceId) = BindingsGenerator.ResolveAppleFrameworkAutoArchBasis(platformInfo);
        return BindingsGenerator.TryDecideWrapperArchitectures(
                autoMatchSource, requestedArchs, basisArchs, basisSliceId,
                logger, out primaryArch, out extraArchs)
            ? DirectWrapperArchOutcome.Decided
            : DirectWrapperArchOutcome.UnsatisfiableRequest;
    }

    /// <summary>
    /// Whether the compile pass for <paramref name="passArch"/> also builds the device slice, whose
    /// architecture is <paramref name="deviceArch"/>. The device slice is built once: on the pass of its
    /// own architecture, or on the first pass when none of <paramref name="passArchs"/> is its
    /// architecture (a simulator-only request such as <c>x86_64</c>). The wrapper ships a device slice
    /// either way, so the receipt must describe it.
    /// </summary>
    internal static bool CompilesDeviceSlice(string passArch, bool isFirstPass, string deviceArch, IEnumerable<string> passArchs) =>
        string.Equals(passArch, deviceArch, StringComparison.OrdinalIgnoreCase)
        || (isFirstPass && !passArchs.Contains(deviceArch, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Both wrapper slices of an Apple framework on a platform with a simulator, resolved in each
    /// slice's own SDK from the framework as the run was handed it (<paramref name="tbdPath"/>, in the
    /// SDK of <paramref name="givenSlice"/>): the simulator slice for its default architecture, the
    /// simulator slice for any other architecture, and the device slice. Null, with
    /// <paramref name="why"/>, when any of them cannot be resolved.
    /// </summary>
    internal static (XCFrameworkResolution Sim, Func<string, XCFrameworkResolution?> SimFor, XCFrameworkResolution? Device)?
        ResolveAppleFrameworkSlices(
            string moduleName, string abiJsonPath, string tbdPath, SliceVariant givenSlice, PlatformInfo platformInfo,
            ILogger logger, out string? why, Func<string, string?>? sdkRootOf = null)
    {
        sdkRootOf ??= sdk =>
        {
            var (exitCode, stdout, _) = new SystemCommandRunner().Run("xcrun", $"--sdk {sdk} --show-sdk-path");
            return exitCode == 0 && !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim() : null;
        };
        why = null;
        var simSlice = platformInfo.GetSlice(true);
        var deviceSlice = platformInfo.DeviceSlice;
        if (sdkRootOf(givenSlice.SdkName) is not { } givenSdk
            || sdkRootOf(simSlice.SdkName) is not { } simSdk
            || sdkRootOf(deviceSlice.SdkName) is not { } deviceSdk)
        {
            why = "an SDK path could not be resolved (xcrun --show-sdk-path)";
            return null;
        }
        if (AppleFrameworkSlices.Resolve(moduleName, abiJsonPath, tbdPath, givenSdk, simSlice, simSdk, out why) is not { } sim)
            return null;
        if (AppleFrameworkSlices.Resolve(moduleName, abiJsonPath, tbdPath, givenSdk, deviceSlice, deviceSdk, out why) is not { } device)
            return null;
        XCFrameworkResolution? SimFor(string arch)
        {
            if (string.Equals(arch, sim.SelectedArchitecture, StringComparison.OrdinalIgnoreCase))
                return sim;
            var resolved = AppleFrameworkSlices.Resolve(moduleName, abiJsonPath, tbdPath, givenSdk, simSlice.WithArchitecture(arch), simSdk, out var archWhy);
            if (resolved is null)
                logger.LogWarning("The {Arch} simulator slice of {Module} cannot be resolved: {Reason}", arch, moduleName, archWhy);
            return resolved;
        }
        return (sim, SimFor, device);
    }

    /// <summary>
    /// The <c>-F</c> search path for a direct-mode wrapper compile, derived from the <c>--tbd</c> input.
    /// An Apple SDK framework lays its TBD out as
    /// <c>&lt;SDK&gt;/…/&lt;Module&gt;.framework/&lt;Module&gt;.tbd</c>, so the framework directory is the
    /// TBD's parent and the search path is that directory's parent. Returns null for any layout that does
    /// not yield both — the caller leaves the loop delegate unwired and lets the post-loop direct branch
    /// raise the one authoritative INVALID_WRAPPER_CONFIGURATION diagnostic for it.
    /// </summary>
    internal static string? TryDeriveDirectFrameworkSearchPath(string? tbdPath)
    {
        if (string.IsNullOrEmpty(tbdPath))
            return null;
        var frameworkDir = Path.GetDirectoryName(tbdPath);
        if (string.IsNullOrEmpty(frameworkDir))
            return null;
        var searchPath = Path.GetDirectoryName(frameworkDir);
        return string.IsNullOrEmpty(searchPath) ? null : searchPath;
    }

    /// <summary>
    /// Drops the in-loop C# verification scaffolding — the proxy csproj and the <c>bin</c>/<c>obj</c>
    /// trees its build produced — from a generation whose emitted C# is compiled by someone else's
    /// project. Only SDK mode is in that position: every other mode either ships that csproj or re-emits
    /// it for the post-loop publication gate. The two build directories are unambiguously the
    /// verification build's — nothing else the generator writes into the output directory uses those
    /// names — so removing them cannot take an emitted artifact with them. Best-effort throughout: a
    /// locked file or a permission fault leaves the scaffolding in place, which is untidy but harmless,
    /// and must never turn a successful generation into a failure.
    /// </summary>
    internal static void RemoveInLoopVerificationScaffolding(
        string outputDirectory, string? verificationCsprojPath, ILogger logger)
    {
        if (!string.IsNullOrEmpty(verificationCsprojPath))
        {
            try
            {
                if (File.Exists(verificationCsprojPath))
                    File.Delete(verificationCsprojPath);
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    "Could not remove the in-loop C# verification project '{Path}': {Message}",
                    verificationCsprojPath, ex.Message);
            }
        }

        foreach (var dirName in new[] { "bin", "obj" })
        {
            var dir = Path.Combine(outputDirectory, dirName);
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    "Could not remove the in-loop C# verification build directory '{Dir}': {Message}",
                    dir, ex.Message);
            }
        }
    }

    internal static List<string>? GetDependencyModuleNamesForSwiftImports(
        IReadOnlyList<FrameworkDependencyInfo>? resolvedDependencies)
    {
        // ObjC-only modules can still appear in Swift signatures, so generated Swift
        // wrappers must import them even when they do not provide ABI JSON.
        return resolvedDependencies?
            .Select(d => d.ModuleName)
            .ToList();
    }

    private static void PrintHelp()
    {
        Console.WriteLine("Usage:");
        Console.WriteLine("  --xcframework        Path to xcframework directory. Replaces -a, -d, -t.");
        Console.WriteLine("  --platform           Apple platform: 'ios' (default), 'macos', 'tvos', 'maccatalyst'.");
        Console.WriteLine("  --platform-version   Optional. Apple workload platform version baked into the emitted csproj (e.g. '26.2' for net10.0-ios26.2). Required when packing for nuget.org so library-default 'oldest TPV' resolution can't desync TFM from buildTransitive/ paths. Default falls back to the in-tree value.");
        Console.WriteLine("  --target-framework   Optional. net10.0 or net11.0 Apple TFM (e.g. net11.0-ios27.2). Defaults to net10.0 for --platform. A versioned TFM also supplies --platform-version.");
        Console.WriteLine("  --platform-target    Platform target: 'simulator' (default) or 'device'. Used with --xcframework.");
        Console.WriteLine("  -a, --swiftabi       Path to the Swift ABI file. Required if --xcframework not used.");
        Console.WriteLine("  -d, --dylib          Path to the dynamic library. Required if --xcframework not used.");
        Console.WriteLine("  -t, --tbd            Path to the TBD file. Required if --xcframework not used.");
        Console.WriteLine("  -o, --output         Required. Output directory for generated bindings.");
        Console.WriteLine("  -l, --library-name   Optional. Runtime library name for DllImport. Escape @ with backslash: '\\@rpath/...'");
        Console.WriteLine("  --async-library      Optional. Library name for async wrapper functions. Default uses module library.");
        Console.WriteLine("  -s, --swiftinterface Optional. Path to .swiftinterface file for internal member detection.");
        Console.WriteLine("  --symbolgraph        Optional. Path to symbol graph JSON file or directory for doc comments.");
        Console.WriteLine("  --no-docs            Optional. Disable automatic symbol graph extraction. Does not affect explicit --symbolgraph.");
        Console.WriteLine("  --bridge-hints       Optional. Path to bridge hints JSON file for customizing SwiftUI bridge generation.");
        Console.WriteLine("  --async-pattern-manifest  Optional. Path to a JSON file supplying additional async SwiftUI View bridge patterns.");
        Console.WriteLine($"  --namespace-pattern  Optional. Namespace pattern using {{Module}} and {{Framework}}. Default: {NamespacePatternResolver.DefaultPattern}");
        Console.WriteLine("  --sdk-mode           Optional. SDK mode: skips .csproj emission (used when the SDK IS the project system).");
        Console.WriteLine("  --package-id         Optional. Package ID for NuGet packaging. Default: '{Module}.Swift.{Platform}' (e.g. ImagePipeline.Swift.iOS, ImagePipeline.Swift.macOS).");
        Console.WriteLine("  --swift-runtime-version  Optional. SwiftBindings.Runtime version for the emitted .csproj. Default: this generator's own version ('0.0.0-dev' in a source build, which is local-dev only: IsPackable=false). Pass a published version to enable 'dotnet pack'. With --emit-apple-types-cs: the runtime version whose contract epoch the Apple supplement asserts.");
        Console.WriteLine("  --wrapper-architectures  Optional. Wrapper compilation scope: 'simulator' (default), 'device', or 'all'.");
        Console.WriteLine("  --framework-dependency   Optional. Repeatable. Path to dependency xcframework for -F search paths. Requires --xcframework.");
        Console.WriteLine("  --link-framework     Optional. Repeatable. Apple system framework to link into the wrapper (e.g. 'CoreVideo'). Emits '-framework <name>' so a force-loaded static-archive source can resolve system-framework deps that carry no autolink hints. Requires --xcframework.");
        Console.WriteLine("  --link-library       Optional. Repeatable. System library to link into the wrapper by linker name (e.g. 'c++' for libc++). Emits '-l<name>'. Use alongside --link-framework when a static-archive source pulls in C++/library symbols. Requires --xcframework.");
        Console.WriteLine("  --module-database    Optional. Repeatable. Path to dependency module database XML for cross-module type resolution.");
        Console.WriteLine("  --no-auto-detect     Optional. Disable automatic dependency detection from binary linkage.");
        Console.WriteLine("  --keep-builtin-database  Optional. Disable Apple-framework target mode auto-detection (keeps the built-in stub when the input module name matches).");
        Console.WriteLine("  --objc               Optional. Force ObjC binding pipeline (auto-detected if not specified).");
        Console.WriteLine("  --skip-wrapper-compilation  Optional. Skip wrapper compilation (SDK defers to _CompileSwiftWrapper target).");
        Console.WriteLine("  --skip-thunk-compilation    Optional. Skip native thunk assembly compilation.");
        Console.WriteLine("  --compile-wrapper-only      Optional. Compile existing .swift wrapper files only (no parsing/generation).");
        Console.WriteLine("  --compile-bridge-only       Optional. Compile existing SwiftUI bridge .swift files only (no parsing/generation).");
        Console.WriteLine("  --collect-swift-lowering-evidence  Optional, with --compile-wrapper-only. Write the module's lowering receipt, read from the wrapper's own IR, to this path.");
        Console.WriteLine();
        Console.WriteLine("Per-RID xcframework slicing — ignores binding-generation options:");
        Console.WriteLine("  --slice-xcframework  Stage a sliced copy of --xcframework into -o, retaining only slices the given --rid can consume.");
        Console.WriteLine("  --rid                NuGet RID (e.g. ios-arm64, osx-x64, maccatalyst-x64); when generating, defaults to the platform's arm64 RID.");
        Console.WriteLine();
        Console.WriteLine("Dependency inspection (used by SwiftBindings.Sdk) — ignores binding-generation options:");
        Console.WriteLine("  --inspect-dependencies  Print LINKAGE|<dependency>|static|dynamic|unknown for each --framework-dependency, CARRIER lines for each carrier in --native-carrier-list that also ships a static one, and PROJECT lines from --assets-file.");
        Console.WriteLine("  --native-carrier-list    A file of native references and referenced assemblies (one path per line) to check for a second copy of a static dependency.");
        Console.WriteLine("  --assets-file            Optional. The restore assets file (project.assets.json) to read referenced projects' package ids from.");
        Console.WriteLine();
        Console.WriteLine("Apple types manifest (SwiftBindings.Apple) — ignores binding-generation options:");
        Console.WriteLine("  --emit-apple-types-manifest  Emit the Apple-types metadata manifest from ABI JSON dumps. With this flag, -o is a FILE path (the target .json), not a directory.");
        Console.WriteLine("  --apple-abi-json         Repeatable. Path to an Apple SDK ABI JSON dump (from `swift-api-digester -dump-sdk`). Union-merged per-platform.");
        Console.WriteLine("  --apple-include-types    Required. Path to include-types.json (positive-list of 'Module.NestedType' identities to emit).");
        Console.WriteLine($"  --apple-version          Apple SDK train / SwiftBindings.Apple supplement version (e.g. 26.2.4). Default: {CliOptions.DefaultAppleSupplementVersion}.");
        Console.WriteLine("  --apple-sdk-train-major  Optional override for sdk_train.major. Derived from --apple-version when omitted.");
        Console.WriteLine("  --apple-sdk-train-label  Optional. Human-readable SDK train label (e.g. 'Xcode 26 / iOS 26').");
        Console.WriteLine("  --apple-sdk-min-ios / --apple-sdk-min-maccatalyst / --apple-sdk-min-tvos / --apple-sdk-min-macos  Optional per-platform floors.");
        Console.WriteLine();
        Console.WriteLine("Swift bridges — ignore binding-generation options:");
        Console.WriteLine("  --swift-bridges            Emit and validate the native bridges of --swift-call-plans sidecars (repeatable), judged by --swift-lowering-qualification, into -o.");
        Console.WriteLine("  --swift-routed-call-plans  A sidecar of a generation given the evidence; --swift-bridges also checks its routing agrees.");
        Console.WriteLine("  --validate-linked-bridges  Validate the SBSR_ bridges a linked image exports against --swift-call-plans sidecars (scratch in -o).");
        Console.WriteLine("  --emit-hand-written-plans  Plan --transition-facts over --plan-sources directories (repeatable) and write the plan sidecar into -o.");
        Console.WriteLine("  --swift-lowering-qualification  The SDK's qualification record: judges --swift-bridges, --emit-hand-written-plans and the qualification corpus.");
        Console.WriteLine("  --swift-bridge-route       Swift symbol of a closure-bearing qualification-corpus member to keep on its bridged import (repeatable; needs --swift-lowering-qualification).");
        Console.WriteLine("  --swift-lowering-evidence  A generated module's own lowering receipt: routes the plans it authorizes for this compiler, SDK and --platform.");
        Console.WriteLine();
        Console.WriteLine($"  --config             Optional. Path to config file. Default: {BindingsGenerator.DefaultConfigFileName}");
        Console.WriteLine("  --interface-facts-producer  'auto' (default) or 'swift-syntax'. Both shell out to the SwiftInterfaceParser host binary (macOS-only); the legacy 'regex' producer was removed.");
        Console.WriteLine("  -v, --verbose        Verbosity level. 0 = No logging, 1 = General information, 2 = Debugging information. (default: 1)");
    }

    /// <summary>
    /// Validates the <c>--interface-facts-producer</c> flag. The two retained values both map to the
    /// same SwiftSyntax host aggregator (<see cref="InterfaceFactsAggregator"/>), which
    /// <c>BindingsGenerator.GenerateBindings</c> builds lazily — so this is a pure predicate, not a
    /// constructor:
    /// <list type="bullet">
    /// <item><c>auto</c> (default) and <c>swift-syntax</c>: the SwiftSyntax host producer. This
    /// generator is macOS-only by design — both values require the SwiftInterfaceParser host binary
    /// and hard-fail (inside <c>GenerateBindings</c>' structured failure path) on non-Darwin or when
    /// it cannot be located. The two values are kept distinct for backward compatibility but behave
    /// identically.</item>
    /// </list>
    /// The legacy <c>regex</c> producer was removed; <c>regex</c> (or any other value) returns
    /// <see langword="false"/> so the caller can reject it — silent fallback would defeat the
    /// explicit-switch design. <c>internal</c> (not <c>private</c>) so the unit-test assembly can
    /// pin the accept/reject set directly, matching the sibling CLI predicates
    /// (<see cref="IsValidPlatformVersion"/>, <see cref="ShouldFailClosedOnDegradedInputs"/>).
    /// </summary>
    internal static bool IsValidInterfaceFactsProducer(string flag) =>
        flag is "auto" or "swift-syntax";
}

/// <summary>
/// What to do with a post-loop wrapper compile's stripped-symbol set — the outcome of
/// <see cref="BindingsGeneratorCommand.ClassifyStrippedSymbols"/>.
/// </summary>
internal enum StrippedSymbolDisposition
{
    /// <summary>No symbols were stripped; nothing to do.</summary>
    None,

    /// <summary>
    /// Off the verify-recover loop path (SDK two-pass, <c>--compile-wrapper-only</c>): claw the
    /// dangling C# members back through <see cref="StrippedSymbolCSharpReconciler"/>.
    /// </summary>
    Reconcile,

    /// <summary>
    /// On the loop path the reconciler is retired, so a non-empty stripped-symbol set is a soundness
    /// surprise the loop did not converge; fail closed rather than reconcile or ship dangling
    /// P/Invokes.
    /// </summary>
    FailClosedOnLoopPath,
}

/// <summary>
/// On-disk shape of the advisory input-graph sidecar (<c>--emit-input-graph</c>): the supplied modules
/// in dependency-first order and their real (import-derived) inter-module dependencies. An orchestrator
/// unions these across a corpus to topologically order a run-scoped verification feed.
/// </summary>
public sealed class InputGraphSidecarDocument
{
    /// <summary>The primary module this generation targeted.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("primaryModule")]
    public string PrimaryModule { get; set; } = "";

    /// <summary>The supplied modules (primary + supplied dependencies), dependency-first.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("topologicalOrder")]
    public List<string> TopologicalOrder { get; set; } = new();

    /// <summary>For each supplied module, the supplied modules it imports (real, pruned edges).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("importDependencies")]
    public Dictionary<string, List<string>> ImportDependencies { get; set; } = new();
}

/// <summary>Source-generated, AOT/trim-safe serializer context for the input-graph sidecar.</summary>
[System.Text.Json.Serialization.JsonSourceGenerationOptions(WriteIndented = true)]
[System.Text.Json.Serialization.JsonSerializable(typeof(InputGraphSidecarDocument))]
internal partial class InputGraphSidecarJsonContext : System.Text.Json.Serialization.JsonSerializerContext
{
}
