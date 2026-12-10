// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nuke.Common;
using Nuke.Common.IO;
using Nuke.Common.Tooling;
using Nuke.Common.Tools.DotNet;
using Serilog;
using static Nuke.Common.Tools.DotNet.DotNetTasks;

partial class Build
{
    const string ModuleName = "SwiftBindingsTestLib";
    const string DepModuleName = "SwiftBindingsTestLibDependency";
    WithdrawalProvenance? healthyWithdrawalProvenance;
    const string WrapperModule = "SwiftBindings";
    const string BridgeModule = "SwiftBindingsTestLibBridge";

    [Parameter("Fail on non-zero generator exit")] readonly bool Strict;

    // --compile-only is the CI gate. By default, every catastrophic generator/wrapper
    // failure mode in that path is fatal — generator exit, dependency-gen exit, and
    // wrapper compilation give-up (single-shot now; the wrapper-strip gate fails closed
    // when the generator's post-processor strips MORE than the committed baseline).
    // --permissive opts out for local exploration where the intent is "what survives"
    // rather than "did anything regress?". Beyond the --compile-only gates it also demotes
    // the non-zero-generator-exit gate (GeneratorExitGate) on EVERY regeneration path — the
    // sim, device, tvOS, macOS and Catalyst runtime lanes, and equally the standalone regen
    // targets (regenerate-bindings, compile-check-bindings, build-async-wrapper), since those
    // run the same generator invocation — plus the async-wrapper give-up gate. --strict
    // outranks it everywhere it applies. Implies --strict in compile-only mode.
    [Parameter("Allow non-fatal failures in the fail-closed gates (--compile-only's, and every regeneration path's generator-exit gate)")]
    readonly bool Permissive;

    // --- Computed BindingTests paths ---
    AbsolutePath BtBuildDir => BindingTestsDir / ".build";
    AbsolutePath BtOutputDir => BindingTestsDir / "output";
    AbsolutePath BtSymbolgraphDir => BtBuildDir / "symbolgraph";
    AbsolutePath BtXcframeworkDir => BtBuildDir / $"{ModuleName}.xcframework";
    AbsolutePath BtDepXcframeworkDir => BtBuildDir / $"{DepModuleName}.xcframework";
    AbsolutePath BtAsyncPatternManifest => BindingTestsDir / "async-pattern-manifest.json";

    // ============================================================
    // BuildXcframework target — ports build-xcframework.sh
    // ============================================================

    Target BuildXcframework => _ => _
        .After(Clean, Fetch, ValidateAppleTypesManifest)
        .Executes(() => RunBuildXcframework());

    void RunBuildXcframework(ApplePlatform? platformOverride = null, bool? includeDeviceOverride = null)
    {
        var platform = platformOverride ?? ResolvedPlatform;
        var sdkPath = XcRun.GetSdkPath(platform.SimulatorSdkName);
        var simBuildDir = BtBuildDir / platform.SimulatorSliceId;
        var frameworkDir = simBuildDir / $"{ModuleName}.framework";
        var depFrameworkDir = simBuildDir / $"{DepModuleName}.framework";

        // Derive the active smoke-flag Swift defines once here so every
        // CompileModuleSlice invocation below — main + dependency, simulator +
        // device, for whichever platform override we're running — sees the same
        // set. Passing this independently per call site is how `#if FOO_SMOKE`
        // fixtures stay consistent across the dylib compile and the ABI JSON
        // dump, which is a hard prerequisite for any smoke test to work.
        var swiftDefines = GetActiveSmokeFlags().Select(f => f.Define).ToList();

        Log.Information("=== Building {Module} ===", ModuleName);
        Log.Information("Platform: {Platform}, Target: {Target}", platform.Name, platform.SimulatorTarget);
        if (swiftDefines.Count > 0)
            Log.Information("Active smoke defines: {Defines}", string.Join(", ", swiftDefines));

        // macOS ignores --include-device
        var requestedIncludeDevice = includeDeviceOverride ?? IncludeDevice;
        var includeDevice = requestedIncludeDevice && platform.HasDeviceSlice;
        if (requestedIncludeDevice && !platform.HasDeviceSlice)
            Log.Information("Note: --include-device ignored for {Platform} (no device slice)", platform.Name);

        // The fixture's bytes depend only on its sources, this recipe and the toolchain. When none of
        // them changed and the previous build's every artifact is still intact, reuse it: the
        // directory is restored to exactly what that build left, so every later step reads the same
        // input a rebuild would give it.
        var fixtureKey = FixtureBuildKey(platform, includeDevice, swiftDefines);
        var reuseRefusal = FixtureBuildStamp.TryReuse(BtBuildDir, fixtureKey);
        if (reuseRefusal == null)
        {
            Log.Information("=== Fixture build reused: its sources, build recipe and toolchain are unchanged ===");
            Log.Information("xcframeworks: {Main}, {Dep}", BtXcframeworkDir, BtDepXcframeworkDir);
            return;
        }
        Log.Information("Building the fixture: {Reason}", reuseRefusal);

        // Clean previous build
        BtBuildDir.DeleteDirectory();
        simBuildDir.CreateDirectory();

        // --- Build dependency module ---
        CompileModuleSlice(
            DepModuleName, platform.SimulatorTarget, sdkPath,
            platform.SimulatorModuleSuffix, platform.MinOsVersion, platform.SimulatorPlistPlatform,
            depFrameworkDir, GetDepSourceFiles(), frameworkSearchPaths: null,
            swiftDefines: swiftDefines);

        // --- Build main module ---
        var mainSourceFiles = GetMainSourceFiles();
        CompileModuleSlice(
            ModuleName, platform.SimulatorTarget, sdkPath,
            platform.SimulatorModuleSuffix, platform.MinOsVersion, platform.SimulatorPlistPlatform,
            frameworkDir, mainSourceFiles, frameworkSearchPaths: new[] { simBuildDir.ToString() },
            swiftDefines: swiftDefines);

        // --- Extract symbol graph ---
        var symbolGraphExtracted = ExtractSymbolGraph(platform, sdkPath, simBuildDir);

        // --- Device slice (optional, iOS/tvOS only) ---
        if (includeDevice)
            BuildDeviceSlices(platform, mainSourceFiles, swiftDefines);

        // --- Create xcframeworks ---
        CreateXcframeworks(platform, includeDevice, simBuildDir);

        // --- Pure-ObjC clang-umbrella fixture (W-1), iOS only ---
        BuildObjCUmbrellaXcframework(platform, includeDevice);

        // --- Direct-mode fixture (no wrapper library), iOS only ---
        BuildDirectModeXcframework(platform);

        // Recorded last, so a build that failed part-way leaves no stamp and is never reused. A build
        // whose symbol-graph extraction failed is complete but degraded (no doc comments), so it is
        // not recorded either: the next run extracts again rather than reusing the gap.
        if (symbolGraphExtracted)
            FixtureBuildStamp.Record(BtBuildDir, fixtureKey);
        else
            Log.Warning("Fixture build not recorded for reuse: symbol-graph extraction failed, so the next run rebuilds it.");

        Log.Information("=== Build Complete ===");
        Log.Information("xcframeworks: {Main}, {Dep}", BtXcframeworkDir, BtDepXcframeworkDir);
    }

    /// <summary>
    /// The identity of everything a fixture build's output depends on: every file under the fixture
    /// source trees and the native-thunk sentinel assets, the build recipe (all build code, since
    /// the recipe and its tool wrappers span many files), the toolchain (SDK, workload, Xcode and
    /// swiftc identity), each SDK the build compiles against, the platform, whether device slices are
    /// built, and the conditional-compilation defines. Deliberately generous: an input left out
    /// would let a stale fixture pass for a fresh one, while one too many only costs a rebuild.
    /// </summary>
    string FixtureBuildKey(ApplePlatform platform, bool includeDevice, IReadOnlyList<string> swiftDefines)
    {
        var identity = new StringBuilder();
        identity.Append("fixture-build/1\n");
        // The whole platform record (every target triple, slice id and SDK name), not only its name:
        // the arm64 and x64 variants of a platform share a name but build different slices.
        identity.Append("platform=").Append(platform).Append('\n');
        identity.Append($"includeDevice={includeDevice}\n");
        identity.Append("defines=").Append(string.Join(",", swiftDefines.Order(StringComparer.Ordinal))).Append('\n');
        identity.Append("toolchain=").Append(ToolchainFingerprint).Append('\n');
        foreach (var variable in new[] { "SDKROOT", "TOOLCHAINS", "DEVELOPER_DIR" })
            identity.Append(variable).Append('=').Append(Environment.GetEnvironmentVariable(variable)).Append('\n');

        var sdkNames = new List<string> { platform.SimulatorSdkName };
        if (includeDevice && platform.DeviceSdkName != null)
            sdkNames.Add(platform.DeviceSdkName);
        foreach (var sdkName in sdkNames)
            identity.Append($"sdk {sdkName}=")
                .Append(RunAppleCapture("xcrun", $"--sdk {sdkName} --show-sdk-path")).Append('|')
                .Append(RunAppleCapture("xcrun", $"--sdk {sdkName} --show-sdk-version")).Append('|')
                .Append(RunAppleCapture("xcrun", $"--sdk {sdkName} --show-sdk-build-version")).Append('\n');

        var sourceRoots = new[]
        {
            BindingTestsDir / "Sources" / ModuleName,
            BindingTestsDir / "Sources" / DepModuleName,
            BtObjCSourceDir,
            BtDirectModeSourceDir,
            NativeThunkProbeAssets,
        };
        foreach (var root in sourceRoots.Where(r => Directory.Exists(r)))
            foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                identity.Append(Path.GetRelativePath(RootDirectory, file)).Append(':')
                    .Append(WithdrawalProvenance.HashFile(file)).Append('\n');

        var recipeRoot = RootDirectory / "build";
        foreach (var file in Directory.GetFiles(recipeRoot, "*.cs", SearchOption.AllDirectories)
                     .Where(f => !IsBuildOutputPath(Path.GetRelativePath(recipeRoot, f)))
                     .Order(StringComparer.Ordinal))
            identity.Append(Path.GetRelativePath(RootDirectory, file)).Append(':')
                .Append(WithdrawalProvenance.HashFile(file)).Append('\n');

        return WithdrawalProvenance.HashText(identity.ToString());

        static bool IsBuildOutputPath(string relative) =>
            relative.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    /// <summary>
    /// Extra search paths a Mac Catalyst (<c>-macabi</c>) compile needs on top of the plain
    /// macOS SDK root, empty for every other target.
    /// </summary>
    /// <remarks>
    /// A macabi target builds against the macOS SDK, but the iOS-flavoured frameworks it is
    /// allowed to import live under <c>$SDKROOT/System/iOSSupport</c>, which is NOT on the
    /// default search path. Without it, importing an iOS-shaped framework resolves to the
    /// *macOS* copy of the headers and dies inside them — e.g. StoreKit's
    /// <c>SKCloudServiceSetupViewController.h</c> includes <c>&lt;UIKit/UIKit.h&gt;</c>, which
    /// does not exist in the macOS framework directory, so the whole module fails to build and
    /// takes the fixture's <c>emit-module</c> with it before the generator ever runs. Verified
    /// directly: <c>swiftc -typecheck -target arm64-apple-ios15.0-macabi -sdk &lt;MacOSX.sdk&gt;</c>
    /// on a file whose only content is <c>import StoreKit</c> fails with that exact error and
    /// succeeds once the iOSSupport framework path is added. The framework path is the load-bearing
    /// one (it alone is sufficient); the swift module path is its standard companion, needed the
    /// moment a fixture imports an iOS-only *Swift* module rather than an ObjC one.
    /// </remarks>
    static IReadOnlyList<string> GetCatalystSearchPathArgs(string target, string sdkPath)
    {
        if (!target.Contains("-macabi", StringComparison.Ordinal))
            return Array.Empty<string>();

        return
        [
            // -Fsystem, not -F: these are SDK headers, and system semantics keep Apple's own
            // header warnings out of the fixture build's diagnostics.
            "-Fsystem", Path.Combine(sdkPath, "System", "iOSSupport", "System", "Library", "Frameworks"),
            "-I", Path.Combine(sdkPath, "System", "iOSSupport", "usr", "lib", "swift"),
        ];
    }

    /// <summary>
    /// Compiles a single framework slice (simulator or device) for a given module.
    /// Produces dylib, swiftmodule, swiftinterface, TBD, ABI JSON, and Info.plist.
    /// </summary>
    /// <param name="swiftDefines">
    /// Conditional-compilation defines (-D) to pass to BOTH the dylib compile
    /// (swiftc) AND the ABI JSON dump (swift-frontend). Must be applied to both
    /// invocations: if the two views disagree, `#if FOO_SMOKE` fixtures either
    /// land in the dylib but aren't visible to the binding generator (missing
    /// wrappers) or show up in the generator output but aren't present in the
    /// dylib at runtime (undefined symbols at load time). The caller is
    /// responsible for deriving this list from the set of enabled smoke flags.
    /// </param>
    void CompileModuleSlice(
        string moduleName, string target, string sdkPath,
        string moduleSuffix, string minOs, string plistPlatform,
        string frameworkDir, IReadOnlyList<string> sourceFiles, string[]? frameworkSearchPaths,
        IReadOnlyList<string>? swiftDefines = null)
    {
        Log.Information("--- Building {Module} ({Target}) ---", moduleName, target);

        // P4's register-preservation sentinel is a test-fixture export, not production thunk
        // machinery. Link the architecture-matched assembly into every SwiftBindingsTestLib
        // slice so the ordinary simulator/device apps can wrap the exact generated thunk they
        // resolve at runtime. The x20-clobbering negative control remains confined to the
        // opt-in host-only NativeThunkProbe target and is never embedded in a test framework.
        var effectiveSourceFiles = sourceFiles.ToList();
        if (string.Equals(moduleName, NativeThunkProbeModule, StringComparison.Ordinal))
        {
            var sentinelArchitecture = target.StartsWith("x86_64-", StringComparison.Ordinal)
                ? "x86_64"
                : target.StartsWith("arm64-", StringComparison.Ordinal)
                    ? "arm64"
                    : throw new PlatformNotSupportedException(
                        $"Native-thunk sentinel has no assembly implementation for target '{target}'.");
            Directory.CreateDirectory(frameworkDir);
            var sentinelSource = NativeThunkProbeAssets / $"sentinel-{sentinelArchitecture}.S";
            // Keep the intermediate beside the framework, not inside its bundle, and use the
            // same SDK as swiftc so cross-platform slices do not inherit the host macOS sysroot.
            var sentinelObject = $"{frameworkDir}.native-thunk-sentinel-{sentinelArchitecture}.o";
            XcRunTool(
                $"clang -c \"{sentinelSource}\" -o \"{sentinelObject}\" -target {target} -isysroot \"{sdkPath}\"");
            effectiveSourceFiles.Add(sentinelObject);
        }

        var moduleDir = Path.Combine(frameworkDir, "Modules", $"{moduleName}.swiftmodule");
        Directory.CreateDirectory(moduleDir);

        // Compile
        var settings = new SwiftCompilerSettings()
            .SetTarget(target)
            .SetSdk(sdkPath)
            .SetEmitModule()
            .SetEmitLibrary()
            .SetEnableLibraryEvolution()
            .SetEmitModuleInterface()
            .SetModuleName(moduleName)
            .SetInstallName($"@rpath/{moduleName}.framework/{moduleName}")
            .SetOutputPath(Path.Combine(frameworkDir, moduleName))
            .SetModulePath(Path.Combine(moduleDir, $"{moduleSuffix}.swiftmodule"))
            .SetModuleInterfacePath(Path.Combine(moduleDir, $"{moduleSuffix}.swiftinterface"))
            .AddSourceFiles(effectiveSourceFiles);

        if (frameworkSearchPaths != null)
            foreach (var path in frameworkSearchPaths)
                settings.AddFrameworkSearchPath(path);

        if (swiftDefines != null)
            foreach (var define in swiftDefines)
            {
                settings.AddExtraArgument("-D");
                settings.AddExtraArgument(define);
            }

        // Mac Catalyst needs the SDK's iOSSupport search paths; no-op on every other target.
        foreach (var arg in GetCatalystSearchPathArgs(target, sdkPath))
            settings.AddExtraArgument(arg);

        // Batch mode: one frontend per CPU instead of one per source, each of which parsed the whole
        // module again (minutes for the main fixture). The objects go beside the framework, never
        // inside it, and are removed once linked; the outputs are byte-identical to an unbatched build.
        var batch = new SwiftBatchCompile(settings, $"{frameworkDir}.objects");
        try
        {
            batch.Prepare();
            SwiftCompiler.Execute(batch.CompileSettings());
        }
        finally
        {
            batch.Cleanup();
        }

        // Copy private swiftinterface (same as public for our purposes)
        File.Copy(
            Path.Combine(moduleDir, $"{moduleSuffix}.swiftinterface"),
            Path.Combine(moduleDir, $"{moduleSuffix}.private.swiftinterface"),
            overwrite: true);

        // Generate TBD
        TapiStubify(
            Path.Combine(frameworkDir, moduleName),
            Path.Combine(moduleDir, $"{moduleName}.tbd"));

        // Generate ABI JSON
        var frontendSettings = new SwiftFrontendSettings()
            .SetSwiftInterfacePath(Path.Combine(moduleDir, $"{moduleSuffix}.swiftinterface"))
            .SetTarget(target)
            .SetModuleName(moduleName)
            .SetSdk(sdkPath)
            .SetAbiDescriptorPath(Path.Combine(moduleDir, $"{moduleSuffix}.abi.json"));

        if (frameworkSearchPaths != null)
            foreach (var path in frameworkSearchPaths)
                frontendSettings.AddFrameworkSearchPath(path);

        if (swiftDefines != null)
            foreach (var define in swiftDefines)
            {
                frontendSettings.AddExtraArgument("-D");
                frontendSettings.AddExtraArgument(define);
            }

        // The ABI dump re-parses the emitted .swiftinterface, which carries the same imports
        // the compile above resolved — so it needs the same Catalyst search paths or it fails
        // on the identical missing-module error one step later.
        foreach (var arg in GetCatalystSearchPathArgs(target, sdkPath))
            frontendSettings.AddExtraArgument(arg);

        SwiftFrontend.Execute(frontendSettings);

        // Info.plist
        PlistGenerator.WriteFrameworkPlist(
            Path.Combine(frameworkDir, "Info.plist"),
            $"com.test.{moduleName}", moduleName, moduleName,
            minOs, plistPlatform);

        Log.Information("{Module} built: {Dir}", moduleName, frameworkDir);
    }

    void BuildDeviceSlices(
        ApplePlatform platform,
        IReadOnlyList<string> mainSourceFiles,
        IReadOnlyList<string> swiftDefines)
    {
        var deviceSdkPath = XcRun.GetSdkPath(platform.DeviceSdkName!);
        var deviceBuildDir = BtBuildDir / platform.DeviceSliceId!;
        var depDeviceFrameworkDir = deviceBuildDir / $"{DepModuleName}.framework";
        var deviceFrameworkDir = deviceBuildDir / $"{ModuleName}.framework";

        Log.Information("--- Compiling device slice ---");
        Log.Information("Device target: {Target}, SDK: {Sdk}", platform.DeviceTarget, deviceSdkPath);

        deviceBuildDir.CreateDirectory();

        // Build dependency device slice
        CompileModuleSlice(
            DepModuleName, platform.DeviceTarget!, deviceSdkPath,
            platform.DeviceModuleSuffix!, platform.MinOsVersion, platform.DevicePlistPlatform!,
            depDeviceFrameworkDir, GetDepSourceFiles(), frameworkSearchPaths: null,
            swiftDefines: swiftDefines);

        // Build main module device slice
        CompileModuleSlice(
            ModuleName, platform.DeviceTarget!, deviceSdkPath,
            platform.DeviceModuleSuffix!, platform.MinOsVersion, platform.DevicePlistPlatform!,
            deviceFrameworkDir, mainSourceFiles, frameworkSearchPaths: new[] { deviceBuildDir.ToString() },
            swiftDefines: swiftDefines);
    }

    /// <returns>Whether the extraction succeeded; a failure only warns, as doc comments are optional.</returns>
    bool ExtractSymbolGraph(ApplePlatform platform, string sdkPath, string simBuildDir)
    {
        Log.Information("=== Extracting Symbol Graph ===");
        BtSymbolgraphDir.CreateDirectory();

        try
        {
            // Catalyst resolves iOS-flavoured frameworks out of the SDK's iOSSupport tree; without
            // it this degrades to the "doc comments unavailable" warning below rather than failing,
            // but the doc comments are worth keeping.
            var catalystFrameworkPaths = platform.SimulatorTarget.Contains("-macabi", StringComparison.Ordinal)
                ? new[] { Path.Combine(sdkPath, "System", "iOSSupport", "System", "Library", "Frameworks") }
                : Array.Empty<string>();

            SymbolGraphExtract.Execute(new SymbolGraphExtractSettings()
                .SetModuleName(ModuleName)
                .SetTarget(platform.SimulatorTarget)
                .SetSdk(sdkPath)
                .AddIncludeSearchPath(simBuildDir)
                .AddFrameworkSearchPath(simBuildDir)
                .AddFrameworkSearchPaths(catalystFrameworkPaths)
                .SetOutputDir(BtSymbolgraphDir)
                .SetPrettyPrint());

            var sgCount = Directory.GetFiles(BtSymbolgraphDir, "*.symbols.json").Length;
            Log.Information("Extracted {Count} symbol graph files", sgCount);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning("swift-symbolgraph-extract failed: {Message}. Doc comments will not be available.", ex.Message);
            return false;
        }
    }

    void TapiStubify(string inputDylib, string outputTbd)
    {
        XcRunTool($"tapi stubify --filetype=tbd-v4 {inputDylib} -o {outputTbd}");
    }

    void CreateXcframeworks(ApplePlatform platform, bool includeDevice, AbsolutePath simBuildDir)
    {
        Log.Information("=== Creating xcframeworks ===");

        var depSimFw = simBuildDir / $"{DepModuleName}.framework";
        var mainSimFw = simBuildDir / $"{ModuleName}.framework";

        // Dependency xcframework
        if (Directory.Exists(BtDepXcframeworkDir))
            BtDepXcframeworkDir.DeleteDirectory();

        var depSettings = new CreateXcframeworkSettings()
            .AddFrameworkPath(depSimFw)
            .SetOutputPath(BtDepXcframeworkDir);
        if (includeDevice)
        {
            var depDeviceFw = BtBuildDir / platform.DeviceSliceId! / $"{DepModuleName}.framework";
            depSettings.AddFrameworkPath(depDeviceFw);
        }
        XcodeBuild.ExecuteCreateXcframework(depSettings);

        // Main xcframework
        if (Directory.Exists(BtXcframeworkDir))
            BtXcframeworkDir.DeleteDirectory();

        var mainSettings = new CreateXcframeworkSettings()
            .AddFrameworkPath(mainSimFw)
            .SetOutputPath(BtXcframeworkDir);
        if (includeDevice)
        {
            var mainDeviceFw = BtBuildDir / platform.DeviceSliceId! / $"{ModuleName}.framework";
            mainSettings.AddFrameworkPath(mainDeviceFw);
        }
        XcodeBuild.ExecuteCreateXcframework(mainSettings);
    }

    IReadOnlyList<string> GetDepSourceFiles()
    {
        var depSourceDir = BindingTestsDir / "Sources" / "SwiftBindingsTestLibDependency";
        return Directory.GetFiles(depSourceDir, "*.swift", SearchOption.AllDirectories).ToList();
    }

    IReadOnlyList<string> GetMainSourceFiles()
    {
        // Matches the exclusions in Package.swift and build-xcframework.sh
        var sourceDir = BindingTestsDir / "Sources" / "SwiftBindingsTestLib";
        var files = Directory.GetFiles(sourceDir, "*.swift", SearchOption.AllDirectories)
            .Where(f => !f.Contains(".disabled"))
            .Where(f => !f.EndsWith("Closures/Autoclosures.swift"))
            .Where(f => !f.EndsWith("UnsafeTypes/Span.swift"))
            .Where(f => !f.EndsWith("UnsafeTypes/PointerGenerics.swift"))
            .Where(f => !f.EndsWith("Foundation/Date.swift"))
            .ToList();
        return files;
    }

    // ============================================================
    // RegenerateBindings target — ports regenerate-bindings.sh
    // ============================================================

    Target RegenerateBindings => _ => _
        .DependsOn(BuildXcframework)
        .Executes(() => RunRegenerateBindings(Strict, ResolvedPlatform));

    /// <summary>
    /// Regenerates the iOS-family (simulator / device / tvOS) bindings into the shared output dir
    /// (BtOutputDir), plus the dependency module's bindings.
    ///
    /// <para>A non-zero generator exit aborts the leg by default — see <see cref="GeneratorExitGate"/>
    /// for why continuing turns one real error into an avalanche of unrelated compile errors.</para>
    /// </summary>
    /// <param name="speculateHarnessWrapper">The caller builds the harness wrapper of this output next
    /// (<see cref="RunBuildAsyncWrapper"/>), so its compile may start alongside the generator.</param>
    void RunRegenerateBindings(bool strict, ApplePlatform? platformOverride = null, bool speculateHarnessWrapper = false)
    {
        Log.Information("=== Regenerating bindings for {Module} ===", ModuleName);

        // Names the leg in the fail-closed diagnostics below. The generator's own default is iOS,
        // which is exactly what an absent override means here.
        var legLabel = GeneratorExitGate.LegLabel(platformOverride?.Name);

        // Ensure generator is built (also stages the SwiftInterfaceParser host binary it needs).
        EnsureGeneratorBuilt();

        // Clean output
        if (Directory.Exists(BtOutputDir))
            ((AbsolutePath)BtOutputDir).DeleteDirectory();
        BtOutputDir.CreateDirectory();
        if (CompileOnly)
        {
            var healthyToolchain = CaptureWithdrawalToolchain(platformOverride ?? ResolvedPlatform);
            healthyWithdrawalProvenance = new WithdrawalProvenance(WithdrawalSourceFingerprint(),
                WithdrawalProvenance.HashFile(GeneratorDll), WithdrawalProvenance.HashText(ModuleName + "\n" + DepModuleName),
                healthyToolchain.Platform, healthyToolchain.Architecture, healthyToolchain.TargetTriple, healthyToolchain.Sdk,
                new[] { (string)BtXcframeworkDir, (string)BtDepXcframeworkDir }.ToDictionary(path => path, WithdrawalProvenance.HashTree));
        }

        // Build generator arguments. --platform threads through the generator so
        // tvOS and Catalyst emit their own TPV-aware csprojs (and skip bindings
        // that don't have availability coverage for the target platform).
        var genArgs = new List<string>
        {
            $"\"{GeneratorDll}\"",
            $"--xcframework \"{BtXcframeworkDir}\"",
            $"-o \"{BtOutputDir}\"",
            $"--async-library {WrapperModule}",
            $"--target-framework {(platformOverride ?? ApplePlatform.IOS).GetTfm(BtFramework)}",
        };
        if (platformOverride != null && platformOverride.Name != "ios")
            genArgs.Add($"--platform {platformOverride.Name}");

        // The BindingTests app build (and --compile-only's compile-check) is the real C# compile
        // gate here, so opt out of the generator's in-process C# verification build to avoid a
        // redundant per-regen dotnet build of the binding csproj.
        genArgs.Add("--no-verify-csharp");

        // Route every transition the SDK's lowering qualification record qualifies through its native
        // bridge: the corpus is the SDK's qualification corpus, judged under every qualified compiler
        // family whichever toolchain regenerates it. The record covers the iOS, tvOS and Mac Catalyst
        // triples, so macOS keeps its direct imports.
        if (BridgeEvidenceApplies(platformOverride))
        {
            genArgs.Add($"--swift-lowering-qualification \"{SwiftLoweringEvidencePath}\"");
            // The bridge probe's members would take the closure wrapper; ask for their bridges instead.
            genArgs.AddRange(SwiftBridgeProbeRoutes.Select(symbol => $"--swift-bridge-route \"{symbol}\""));
        }

        // In strict mode (explicit --strict or --compile-only's fail-closed default), make the
        // generator fail-closed on a degraded input edge — a device→sim slice fallback, a missing
        // swiftinterface, an ABI-JSON fallback, an ambiguous TBD, or a degraded auto-detected
        // dependency. This is deliberately narrower than the exit-code gate below, which fails
        // closed by DEFAULT (see GeneratorExitGate): a degraded input still produces a binding, so
        // rejecting it is an opt-in sharpening, whereas a non-zero exit may have produced nothing.
        if (strict)
            genArgs.Add("--strict-inputs");

        if (Directory.Exists(BtSymbolgraphDir))
        {
            var sgCount = Directory.GetFiles(BtSymbolgraphDir, "*.symbols.json").Length;
            if (sgCount > 0)
            {
                genArgs.Add($"--symbolgraph \"{BtSymbolgraphDir}\"");
                Log.Information("Symbol graph: {Dir} ({Count} files)", BtSymbolgraphDir, sgCount);
            }
        }

        if (Directory.Exists(BtDepXcframeworkDir))
        {
            genArgs.Add($"--framework-dependency \"{BtDepXcframeworkDir}\"");
            Log.Information("Dependency xcframework: {Dir}", BtDepXcframeworkDir);
        }

        // The fixture library's async-View bridge descriptors. They describe fixtures rather than
        // a shipped library, so they reach the generator the same way a third party's would —
        // across the process boundary — instead of being compiled into its own registry.
        if (File.Exists(BtAsyncPatternManifest))
            genArgs.Add($"--async-pattern-manifest \"{BtAsyncPatternManifest}\"");

        // The main generate, the dependency generate (followed, on --compile-only, by the
        // consumer-shape regenerate that consumes the dependency's published database) and the
        // pure-ObjC fixture generate read disjoint inputs and write disjoint directories, so they run
        // side by side instead of one after another. Each verdict is still taken in the order a serial
        // run took it — main exit, dependency exit, consumer shape, ObjC exit — so the first failure
        // reported is the same. The dependency generates outside BtOutputDir and is folded in only
        // after the main generate has finished, because the main generator's own integrity gates walk
        // its whole output tree.
        var runs = new ConcurrentProcessSet();
        Task<DependencyGeneration>? dependency = null;
        Task<IProcess?>? objc = null;
        try
        {
            // Run generator (may exit non-zero for unsupported features)
            // Each time the generator starts compiling its own wrapper, the harness wrapper compile
            // starts on the same sources; the wrapper build step keeps it only if its inputs are
            // still exactly those (Build.BindingTests.HarnessWrapper.cs).
            var genProcess = runs.Start("dotnet", string.Join(" ", genArgs), BindingTestsDir,
                speculateHarnessWrapper
                    ? SpeculateHarnessWrapperOnGeneratorCompile(platformOverride ?? ResolvedPlatform, BtOutputDir)
                    : null);

            if (Directory.Exists(BtDepXcframeworkDir))
            {
                Log.Information("=== Generating dependency bindings for {Module} ===", DepModuleName);
                dependency = Task.Run(() => StartDependencyGeneration(genArgs, platformOverride, strict, runs));
            }

            // Pure-ObjC clang-umbrella fixture (W-1): generate its bgen binding via --objc into
            // output-objc/ (iOS only), so a single RegenerateBindings pass refreshes both fixtures for
            // the ProjectReference the app/compile-check consume.
            // Started off this thread so a failure preparing its output reports at its own slot,
            // after the main generator's verdict, as it did when the steps ran one after another.
            objc = Task.Run(() => StartObjCUmbrellaBindings(platformOverride ?? ApplePlatform.IOS, runs));

            genProcess.WaitForExit();
            var exitCode = genProcess.ExitCode;

            // Save exit code for downstream scripts
            File.WriteAllText(BtOutputDir / "generator-exit-code", exitCode.ToString());

            if (exitCode != 0)
            {
                // The generator runs with logOutput:false so a passing run stays quiet, but that also
                // hides WHY it failed (a --strict-inputs SWIFTBIND027 degradation, an exception, a
                // wrapper-compile abort). StartProcess still captures the stream, so replay it here on
                // failure — without this, a CI failure at this gate is opaque (the reason never reaches
                // the Actions log).
                foreach (var line in genProcess.Output)
                    Log.Information("[generator] {Text}", line.Text);

                if (GeneratorExitGate.ShouldFail(exitCode, strict, Permissive))
                    throw new Exception(GeneratorExitGate.FailureMessage(legLabel, ModuleName, exitCode));
                if (GeneratorExitGate.ShouldWarn(exitCode, strict, Permissive))
                    Log.Warning("{Message}", GeneratorExitGate.WarningMessage(legLabel, ModuleName, exitCode));
            }

            if (dependency != null)
                FoldDependencyGeneration(dependency.GetAwaiter().GetResult(), legLabel, strict, exitCode);

            FinishObjCUmbrellaBindings(objc.GetAwaiter().GetResult());
        }
        catch
        {
            // Stop whatever is still running before reporting, so nothing keeps writing into the
            // output directories or competes with a rerun for the CPU. The dependency chain and the
            // ObjC start are awaited so neither can start a process after the abort.
            runs.Abort();
            CancelHarnessWrapperSpeculation();
            WaitQuietly(new Task?[] { dependency, objc }.OfType<Task>().ToArray());
            throw;
        }

        try
        {
            // Direct-mode fixture: generated with no wrapper library into output-direct/ (iOS only).
            RegenerateDirectModeBindings(platformOverride ?? ApplePlatform.IOS, strict);

            // Report output
            var csCount = Directory.GetFiles(BtOutputDir, "*.cs", SearchOption.AllDirectories).Length;
            var swiftCount = Directory.GetFiles(BtOutputDir, "*.swift", SearchOption.AllDirectories).Length;
            Log.Information("Generated: {CsCount} C# files, {SwiftCount} Swift wrapper files", csCount, swiftCount);

            // Stamp the active smoke-flag set so AssertBindingsNotStale can
            // detect flag-set drift under a later --skip-regen run.
            StampSmokeFlagsSidecar(BtOutputDir);

            // Same idea on a different axis: stamp the platform so a later
            // --skip-regen run across platform boundaries (iOS regen then tvOS
            // --skip-regen) is rejected instead of silently reusing mismatched
            // bindings.
            StampTargetPlatformSidecar(BtOutputDir, platformOverride ?? ApplePlatform.IOS);

            // Report-artifact gate for the CSM "recovered" disposition: the skipped open-shell property
            // must carry the RecoveredBy linkage its closed projections produced (see method).
            AssertTypedCollectionRecoveryAnnotated(BtOutputDir);
            AssertGateReducedRecoveryAnnotated(BtOutputDir);
        }
        catch
        {
            // No wrapper build follows a failed regeneration to take the speculative compile.
            CancelHarnessWrapperSpeculation();
            throw;
        }
    }

    /// <summary>
    /// Where the dependency module is generated: a sibling of <see cref="BtOutputDir"/>, not inside
    /// it, because it is generated while the main module's generator is still writing there.
    /// </summary>
    AbsolutePath BtDependencyStagingDir => BindingTestsDir / "output-dep";

    /// <summary>
    /// A dependency generate started alongside the main one: its generator, where it wrote, and the
    /// consumer-shape regenerate it unblocked (null when not started). <see cref="StartFailure"/>
    /// holds a failure to start it, reported in its verdict's place rather than ahead of the main
    /// generate's.
    /// </summary>
    sealed record DependencyGeneration(IProcess? Process, AbsolutePath OutputDir, AbsolutePath InventoryPath,
        IProcess? ConsumerShape, Exception? StartFailure);

    /// <summary>
    /// Generates the dependency module into <see cref="BtDependencyStagingDir"/> and, on --compile-only,
    /// starts the consumer-shape regenerate of the main module as soon as the dependency's database
    /// exists. Runs on a worker thread alongside the main generate.
    /// </summary>
    DependencyGeneration StartDependencyGeneration(IReadOnlyList<string> mainGenArgs, ApplePlatform? platformOverride,
        bool strict, ConcurrentProcessSet runs)
    {
        var staging = BtDependencyStagingDir;
        var depOutputDir = staging / "generated";
        var inventoryPath = staging / Path.GetFileName(DependencyTestInventoryPath);
        try
        {
            if (Directory.Exists(staging))
                staging.DeleteDirectory();
            depOutputDir.CreateDirectory();

            // Dependency invocation must mirror the main module's --platform or
            // a tvOS-flavoured main regen will stamp the shared output as tvOS
            // while the dependency bindings are still emitted for the generator
            // default (iOS), producing mixed-platform output under one sidecar.
            var depArgs = new List<string>
            {
                $"\"{GeneratorDll}\"",
                $"--xcframework \"{BtDepXcframeworkDir}\"",
                $"-o \"{depOutputDir}\"",
            };
            depArgs.Add($"--target-framework {(platformOverride ?? ApplePlatform.IOS).GetTfm(BtFramework)}");
            if (platformOverride != null && platformOverride.Name != "ios")
                depArgs.Add($"--platform {platformOverride.Name}");
            depArgs.AddRange(DependencyRegenSharedArgs(platformOverride, strict, inventoryPath));

            var depProcess = runs.Start("dotnet", string.Join(" ", depArgs), BindingTestsDir);
            depProcess.WaitForExit();

            // Consumer-shape equivalence (--compile-only): regenerate the main module the way an SDK
            // consumer of the dependency's binding does. It needs only the dependency's database, so
            // it starts now; a dependency generate whose exit fails the leg never gets one.
            IProcess? consumerShape = null;
            if (CompileOnly && !GeneratorExitGate.ShouldFail(depProcess.ExitCode, strict, Permissive))
                consumerShape = StartConsumerShapeGeneration(mainGenArgs, depOutputDir, runs);

            return new DependencyGeneration(depProcess, depOutputDir, inventoryPath, consumerShape, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new DependencyGeneration(null, depOutputDir, inventoryPath, null, ex);
        }
    }

    /// <summary>
    /// Takes the dependency generate's verdicts once the main generate has finished — its exit, then
    /// on --compile-only the consumer-shape equivalence — and folds its outputs into
    /// <see cref="BtOutputDir"/>.
    /// </summary>
    void FoldDependencyGeneration(DependencyGeneration generation, string legLabel, bool strict, int mainExitCode)
    {
        if (generation.StartFailure is { } startFailure)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(startFailure).Throw();

        var depProcess = generation.Process!;
        var depOutputDir = generation.OutputDir;

        var depExitCode = depProcess.ExitCode;
        if (depExitCode != 0)
        {
            foreach (var line in depProcess.Output)
                Log.Information("[dep-generator] {Text}", line.Text);

            // Same policy as the main module: the dependency bindings are compiled into the
            // same app, so a dependency generator that emitted nothing produces the same
            // CS0246 avalanche.
            if (GeneratorExitGate.ShouldFail(depExitCode, strict, Permissive))
                throw new Exception(GeneratorExitGate.FailureMessage(legLabel, DepModuleName, depExitCode));
            if (GeneratorExitGate.ShouldWarn(depExitCode, strict, Permissive))
                Log.Warning("{Message}", GeneratorExitGate.WarningMessage(legLabel, DepModuleName, depExitCode));
        }

        // Consumer-shape equivalence: the consumer-shaped regenerate of the main module must emit the
        // same source the rest of this gate compiles and runs. Judged here, while the dependency's
        // database still exists and before its outputs are folded into BtOutputDir. Unconditional on
        // --compile-only.
        if (CompileOnly)
            FinishConsumerShapeGate(generation.ConsumerShape, depOutputDir, mainExitCode);

        // The dependency's OS symbol inventory, which the OS load-safety gate reads beside the bindings.
        File.Copy(generation.InventoryPath, DependencyTestInventoryPath, overwrite: true);

        // Move the dependency C# alongside the main bindings: the {DepModule}.cs prelude
        var dependencyEvidence = BtOutputDir / "withdrawal-evidence" / DepModuleName;
        dependencyEvidence.CreateDirectory();
        foreach (var reportName in new[] { "binding-emission-report.json", "binding-report.json" })
        {
            var reportPath = depOutputDir / reportName;
            if (File.Exists(reportPath))
                File.Copy(reportPath, dependencyEvidence / reportName, overwrite: true);
        }
        File.WriteAllText(dependencyEvidence / "generator-exit-code", depExitCode.ToString());

        // Move the dependency C# alongside the main bindings: the {DepModule}.cs prelude
        // plus every {DepModule}.Types.*.cs per-type file from the file-per-type split.
        // Clear any stale dep per-type files at the destination first so a removed type
        // does not linger and get compiled.
        foreach (var staleDepType in Directory.EnumerateFiles(BtOutputDir, $"{DepModuleName}.Types.*.cs"))
            File.Delete(staleDepType);

        var depCsFile = depOutputDir / $"{DepModuleName}.cs";
        if (File.Exists(depCsFile))
        {
            File.Move(depCsFile, BtOutputDir / $"{DepModuleName}.cs", overwrite: true);
            Log.Information("Dependency bindings: {File}", BtOutputDir / $"{DepModuleName}.cs");
        }
        foreach (var depTypeFile in Directory.EnumerateFiles(depOutputDir, $"{DepModuleName}.Types.*.cs"))
        {
            var dest = BtOutputDir / Path.GetFileName(depTypeFile);
            File.Move(depTypeFile, dest, overwrite: true);
            Log.Information("Dependency bindings (type file): {File}", dest);
        }

        // Move the dependency API manifest alongside the main one so the api-manifest gate
        // ratchets the dependency module's ABI too. Without this, the manifest is deleted with
        // depOutputDir below and a symbol retarget in the dependency binding goes unnoticed
        // (the gate scans only BtOutputDir's top-level *.api-manifest.json).
        var depManifest = depOutputDir / $"{DepModuleName}.api-manifest.json";
        if (File.Exists(depManifest))
        {
            File.Move(depManifest, BtOutputDir / $"{DepModuleName}.api-manifest.json", overwrite: true);
            Log.Information("Dependency API manifest: {File}", BtOutputDir / $"{DepModuleName}.api-manifest.json");
        }

        // So does its Swift declaration record, which the completeness gate holds the compiled
        // dependency module to.
        var depRecord = depOutputDir / (DepModuleName + BindingsGeneration.SwiftDeclarationRecordFormat.FileSuffix);
        if (File.Exists(depRecord))
            File.Move(depRecord, BtOutputDir / (DepModuleName + BindingsGeneration.SwiftDeclarationRecordFormat.FileSuffix), overwrite: true);

        // The dependency module's Swift call facts sidecar, transition ledger, call plans and guards
        // travel with its C# for the same reason: they describe transitions compiled from BtOutputDir.
        foreach (var sidecar in SwiftTransitionSidecarNames(DepModuleName))
        {
            var depSidecar = depOutputDir / sidecar;
            if (File.Exists(depSidecar))
                File.Move(depSidecar, BtOutputDir / sidecar, overwrite: true);
        }

        // So does its wrapper identity attribute: CompileCheck.dll carries it, and the compile
        // gate holds the dependency wrapper's slices to it.
        foreach (var depIdentity in Directory.EnumerateFiles(depOutputDir, "*" + BindingsGeneration.SwiftWrapperIdentityFormat.AttributeFileSuffix).ToArray())
            File.Move(depIdentity, BtOutputDir / Path.GetFileName(depIdentity), overwrite: true);

        // Preserve the dependency wrapper xcframework for runtime linking
        var depWrapperXcf = depOutputDir / $"{DepModuleName}SwiftBindings.xcframework";
        if (Directory.Exists(depWrapperXcf))
        {
            var destWrapperXcf = BtOutputDir / $"{DepModuleName}SwiftBindings.xcframework";
            if (Directory.Exists(destWrapperXcf))
                ((AbsolutePath)destWrapperXcf).DeleteDirectory();
            Directory.Move(depWrapperXcf, destWrapperXcf);
            Log.Information("Dependency wrapper: {Dir}", destWrapperXcf);
        }

        // Preserve dependency wrapper Swift sources for device build (RunBuildDeviceWrappers).
        // The generator compiles these for simulator; device needs a separate compilation.
        // Also preserve any .arm64.s thunk-assembly files so the device-side dep wrapper
        // build can compile and link them — without these, P/Invokes that point at
        // `thunk_<DepModule>_<hash>` symbols (cross-module inherited methods, etc.) fail
        // with EntryPointNotFoundException at runtime on device.
        var depSwiftFiles = Directory.GetFiles(depOutputDir, "*.swift");
        var depAsmFiles = Directory.GetFiles(depOutputDir, "*.arm64.s")
            .Concat(Directory.GetFiles(depOutputDir, "*" + BindingsGeneration.SwiftWrapperIdentityFormat.AssemblyFileSuffix)).ToArray();
        if (depSwiftFiles.Length > 0)
        {
            var depSwiftDir = BtOutputDir / "dep-swift";
            if (Directory.Exists(depSwiftDir))
                ((AbsolutePath)depSwiftDir).DeleteDirectory();
            depSwiftDir.CreateDirectory();
            foreach (var sf in depSwiftFiles)
                File.Copy(sf, depSwiftDir / Path.GetFileName(sf));
            foreach (var af in depAsmFiles)
                File.Copy(af, depSwiftDir / Path.GetFileName(af));
            // Preserve the dep's wrapper-context.json so the device-dep wrapper build can scrub
            // with the dependency module's own internalTypeNames (depOutputDir is deleted below).
            var depContext = depOutputDir / "wrapper-context.json";
            if (File.Exists(depContext))
                File.Copy(depContext, depSwiftDir / "wrapper-context.json");
            Log.Information("Preserved {Count} dependency wrapper Swift source file(s) and {AsmCount} thunk-assembly file(s) for device build.",
                depSwiftFiles.Length, depAsmFiles.Length);
        }


        // Clean up dep temp directory
        BtDependencyStagingDir.DeleteDirectory();
    }

    /// <summary>
    /// End-to-end gate for a recovery keyed by declaration identity. The emission gate refuses both
    /// <c>TipEdgeHost</c> initializers (GateReducedInit.swift) for their trailing SwiftUI default; the
    /// trailing-default rescue emits the favored <c>init(_: any PopoverTip, …)</c> as <c>init(_:)</c> and
    /// declines the <c>@_disfavoredOverload</c> twin. Both skip rows read <c>(TipEdgeHost, init)</c>, so
    /// exactly one of them may carry <c>RecoveredBy</c>: a missing annotation reports a callable member
    /// as lost, and an annotation on both hides the twin's real loss.
    /// </summary>
    void AssertGateReducedRecoveryAnnotated(AbsolutePath outputDir)
    {
        const string projection = "SwiftBindingsTestLib.TipEdgeHost.init(_:)";
        var reportPath = outputDir / "binding-report.json";
        if (!File.Exists(reportPath))
            throw new Exception($"binding-report.json missing at {reportPath} — cannot verify the gate-reduced recovery annotation.");

        using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
        if (!doc.RootElement.TryGetProperty("SkippedItems", out var skipped) || skipped.ValueKind != JsonValueKind.Array)
            throw new Exception("binding-report.json has no SkippedItems array — cannot verify the gate-reduced recovery annotation.");

        // The favored overload is the one whose first parameter is the existential `any PopoverTip`;
        // the twin takes `some PopoverTip`, a generic parameter. Which row carries the link is
        // checked by the row's own DeclId, so a link on the wrong overload fails even when the
        // counts match.
        var favoredDeclId = new System.Text.RegularExpressions.Regex(@"\bany\b[^,)]*PopoverTip");
        int recovered = 0, unannotated = 0;
        foreach (var row in skipped.EnumerateArray())
        {
            if (!row.TryGetProperty("Name", out var n) || n.GetString() != "init" ||
                !row.TryGetProperty("ContainingType", out var ct) || ct.GetString() != "SwiftBindingsTestLib.TipEdgeHost")
                continue;
            var declId = row.TryGetProperty("DeclId", out var id) ? id.GetString() ?? "" : "";
            if (row.TryGetProperty("RecoveredBy", out var by) && by.ValueKind == JsonValueKind.Array && by.GetArrayLength() > 0)
            {
                if (!by.EnumerateArray().Any(e => e.GetString() == projection))
                    throw new Exception($"A `TipEdgeHost.init` skip row is recovered by something other than `{projection}`: {by}.");
                if (!favoredDeclId.IsMatch(declId))
                    throw new Exception($"The `TipEdgeHost.init` row recovered by `{projection}` is not the favored " +
                        $"`any PopoverTip` overload: DeclId `{declId}`.");
                recovered++;
            }
            else
            {
                if (favoredDeclId.IsMatch(declId))
                    throw new Exception($"The favored `any PopoverTip` `TipEdgeHost.init` row carries no RecoveredBy: DeclId `{declId}`.");
                unannotated++;
            }
        }

        if (recovered != 1 || unannotated == 0)
            throw new Exception(
                $"Expected exactly one `TipEdgeHost.init` skip row recovered by `{projection}` and at least one refused " +
                $"twin without RecoveredBy; found {recovered} recovered and {unannotated} unannotated. The recovery link " +
                "must match the refused declaration's DeclId, not its (type, name).");

        Log.Information("Gate-reduced recovery gate: TipEdgeHost.init favored row recovered, {Count} refused twin row(s) still lost.",
            unannotated);
    }

    /// <summary>
    /// End-to-end gate for the CSM "recovered" report disposition. The TypedCollectionProjection fixture
    /// skips <c>LibraryResponse&lt;Item&gt;.items</c> as AnyTypeFallback on the open generic shell, then
    /// recovers the surface with per-conformer closed <c>Items()</c> getters. That skip row in
    /// <c>binding-report.json</c> MUST carry a non-empty <c>RecoveredBy</c> annotation naming the closed
    /// projections — the reader-facing invariant is "a row that says skipped with no annotation really is
    /// unreachable." A regression that stops recording the emission-fact linkage leaves the row a bare
    /// skip and fails here at the compile gate, not silently in a shipped report.
    /// </summary>
    void AssertTypedCollectionRecoveryAnnotated(AbsolutePath outputDir)
    {
        var reportPath = outputDir / "binding-report.json";
        if (!File.Exists(reportPath))
            throw new Exception($"binding-report.json missing at {reportPath} — cannot verify CSM recovery annotation.");

        using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
        if (!doc.RootElement.TryGetProperty("SkippedItems", out var skipped) || skipped.ValueKind != JsonValueKind.Array)
            throw new Exception("binding-report.json has no SkippedItems array — cannot verify CSM recovery annotation.");

        JsonElement? itemsRow = null;
        foreach (var row in skipped.EnumerateArray())
        {
            if (row.TryGetProperty("Name", out var n) && n.GetString() == "items" &&
                row.TryGetProperty("ContainingType", out var ct) && (ct.GetString() ?? "").Contains("LibraryResponse"))
            {
                itemsRow = row;
                break;
            }
        }

        if (itemsRow is null)
            throw new Exception(
                "Expected a skipped `LibraryResponse.items` row in binding-report.json (TypedCollectionProjection fixture) — not found. " +
                "Either the open-shell skip regressed or the fixture changed.");

        if (!itemsRow.Value.TryGetProperty("RecoveredBy", out var recoveredBy) ||
            recoveredBy.ValueKind != JsonValueKind.Array ||
            recoveredBy.GetArrayLength() == 0)
        {
            throw new Exception(
                "`LibraryResponse.items` is skipped but carries NO RecoveredBy annotation — the CSM recovery linkage " +
                "regressed (Part B). The row must name the closed `Items()` projections that recover the surface.");
        }

        Log.Information("CSM recovery gate: LibraryResponse.items annotated with {Count} recovering projection(s).",
            recoveredBy.GetArrayLength());
    }

    /// <summary>
    /// Serializes <see cref="EnsureGeneratorBuilt"/>: a --compile-only run calls it from the kitchen
    /// gates and the regeneration at once, and the check, the build and the stamp have to be one
    /// step so the generator is built once and never replaced under a caller already running it.
    /// Taken before <see cref="InTreeManagedBuildLock"/>, never while holding it.
    /// </summary>
    static readonly object GeneratorBuildLock = new();

    void EnsureGeneratorBuilt(bool ensureSwiftInterfaceParser = true)
    {
        lock (GeneratorBuildLock)
            EnsureGeneratorBuiltLocked(ensureSwiftInterfaceParser);
    }

    void EnsureGeneratorBuiltLocked(bool ensureSwiftInterfaceParser)
    {
        // The generator hard-fails ("Could not locate the SwiftInterfaceParser host binary") when
        // the parser is absent AND the input carries a `.swiftinterface`. The binding-tests and
        // runtime regen paths that feed a `.swiftinterface`/`--xcframework` all funnel through this
        // method, so staging the parser here is the single chokepoint that covers them (binding-tests
        // sim/device/tvos via RunRegenerateBindings, macOS/Catalyst via RunRegenerateMacOSBindings,
        // the manual `-s` runtime path). Done before the generator-dll freshness early-return below
        // so a fresh dll paired with a missing parser still rebuilds the parser. Generator modes
        // that consume no `.swiftinterface` (the stdlib-conformances ABI-dump pass, the
        // apple-types-manifest probe) pass ensureSwiftInterfaceParser: false to skip a build they
        // don't need.
        if (ensureSwiftInterfaceParser)
            EnsureSwiftInterfaceParserBuilt();

        // Freshness check, not existence check. A stale generator dll — source edited but
        // the dll not rebuilt, or the dll replaced out of band by an incremental build that
        // contradicted its source — would otherwise be trusted unconditionally, and every
        // binding-tests gate would silently run the OLD generator (the recurring
        // "stale generator binary masks your edit" footgun). Reuse the same guard Validation
        // uses (ComputeSourceFingerprint paired with the dll hash in a build stamp) so that
        // editing generator source and running ANY nuke binding-tests variant rebuilds the
        // generator. Keep the generator-only build here — not Validation's heavier
        // generator+runtime+supplement rebuild — so a BindingTests inner-loop run does not
        // pay for a runtime/supplement rebuild it doesn't need. The stamp lives next to the
        // dll so a clean that wipes the dll also wipes the stamp (fail-safe: rebuild).
        var buildStamp = GeneratorDll.Parent / ".bindingtests-generator-stamp";
        var fingerprint = ComputeSourceFingerprint();
        if (GeneratorBuildStampIsCurrent(buildStamp, fingerprint))
        {
            return;
        }

        Log.Information("Building generator (source changed, dll missing, or dll does not match the recorded build)...");
        lock (InTreeManagedBuildLock)
            DotNetBuild(s => s
                .SetProjectFile(GeneratorProject)
                .SetConfiguration(GeneratorConfiguration)
                // The rebuild exists to replace a dll that may contradict its source; it must not
                // reuse the intermediate outputs that produced that dll.
                .SetNoIncremental(true)
                .SetVerbosity(DotNetVerbosity.quiet));

        Directory.CreateDirectory(buildStamp.Parent);
        File.WriteAllText(buildStamp, ComputeGeneratorBuildStamp(fingerprint));
    }

    // ============================================================
    // CompileCheckBindings target
    // ============================================================

    Target CompileCheckBindings => _ => _
        .DependsOn(RegenerateBindings)
        .Executes(() => RunCompileCheck());

    /// <param name="platform">The platform the output was generated for: <c>ios</c>, or <c>maccatalyst</c> or <c>tvos</c> on those legs.</param>
    void RunCompileCheck(string platform = "ios")
    {
        Log.Information("--- Compile-check generated bindings ({Platform}) ---", platform);
        lock (InTreeManagedBuildLock)
            DotNetBuild(s => s
                .SetProjectFile(BindingTestsDir / "CompileCheck" / "CompileCheck.csproj")
                .SetProperty("BtTargetFramework", BtFramework)
                .SetProperty("BtCompileCheckPlatform", platform)
                .SetConfiguration("Debug")
                .SetVerbosity(DotNetVerbosity.quiet));
        Log.Information("Compile-check passed (0 errors).");
    }

    /// <summary>
    /// Type-checks the runtime tests against the regenerated bindings: the C# compile of
    /// RuntimeTestsApp alone (MSBuild's <c>Compile</c> target, no app bundle, no native step). The
    /// compile gate otherwise never builds the tests, so a generator change that renames or drops a
    /// member a test calls passes it and fails only the next runtime run. It writes the obj/ state a
    /// full build of the same configuration writes (source-generator output included), so a later
    /// app build reuses it. Fail-closed regardless of --permissive.
    /// </summary>
    void RunRuntimeTestsTypeCheck()
    {
        Log.Information("--- Type-check RuntimeTestsApp against the regenerated bindings ---");
        try
        {
            lock (InTreeManagedBuildLock)
                DotNetBuild(s => s
                    .SetProjectFile(BindingTestsDir / "RuntimeTestsApp" / "RuntimeTestsApp.csproj")
                    .SetProperty("BtTargetFramework", BtFramework)
                    .SetConfiguration("Debug")
                    // BuildOnlySettings marks the run as a build, which the step that creates the
                    // source generators' output directory requires; the app persists that output
                    // for its test manifest, and the compiler fails (CS0016) without the directory.
                    .SetProcessAdditionalArguments("\"-t:BuildOnlySettings;Compile\"")
                    .SetVerbosity(DotNetVerbosity.quiet));
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "RuntimeTestsApp failed its type-check against the regenerated bindings (the errors above " +
                "say why). A CS error at a test's call site means a test calls a member the generator no " +
                "longer emits under that name or signature: fix the test or the generator, and keep a " +
                "renamed public member's former name as an [Obsolete] forwarder.", ex);
        }
        Log.Information("RuntimeTestsApp type-check passed (0 errors).");
    }

    // ============================================================
    // BuildAsyncWrapper target — ports build-async-wrapper.sh
    // ============================================================

    // Same gate as every product leg: a target whose entire job is building the wrapper must not
    // exit 0 when that build failed. Ignoring the return value here made `nuke BuildAsyncWrapper`
    // the one caller that could report success for a wrapper that never compiled.
    Target BuildAsyncWrapper => _ => _
        .DependsOn(RegenerateBindings)
        .After(CompileCheckBindings)
        .Executes(() => AssertAsyncWrapperBuilt(RunBuildAsyncWrapper(), "BuildAsyncWrapper target"));

    // Returns true on success or no-op (no Swift wrapper files). Returns false when the
    // single-shot compile of the post-processed wrapper fails — the generator's own
    // SwiftWrapperPostProcessor already scrubbed it, so there is no strip-and-retry fallback.
    //
    // EVERY caller must honour this. Route it through AssertAsyncWrapperBuilt (Build.RuntimeTests.cs),
    // which hard-fails by default and downgrades to a warning under --permissive. The runtime-test
    // legs used to ignore it on the theory that "downstream tests will surface the failure anyway";
    // they do not surface it *as itself*. A Mac Catalyst leg soft-failed the wrapper build, ran on
    // the stale wrapper, and reported 121 passed / 1296 failed with Done: False — 1296 unexplained
    // test failures instead of one accurate "the wrapper did not compile". Re-running after the
    // wrapper compiled gave 2587 / 0 / 37.
    bool RunBuildAsyncWrapper(ApplePlatform? platformOverride = null, AbsolutePath? outputDirOverride = null)
    {
        var platform = platformOverride ?? ResolvedPlatform;
        var outputDir = outputDirOverride ?? BtOutputDir;
        var sliceId = platform.SimulatorSliceId;

        // Post-process with the generator's OWN scrub oracle (not a bespoke harness stripper):
        // SwiftWrapperPostProcessor.Process, reading the persisted internalTypeNames, exactly as
        // the generator-own wrapper compile does — so this wrapper matches it by construction.
        // The plan also says whether the compile started alongside the generator had exactly these
        // inputs (Build.BindingTests.HarnessWrapper.cs); if so, that compile is the one kept.
        var (plan, speculated) = PlanHarnessWrapperBuild(platform, outputDir);
        if (plan is null)
        {
            Log.Information("No Swift wrapper files found — skipping async wrapper build.");
            return true;
        }

        Log.Information("=== Building {Module} async wrapper ===", WrapperModule);
        Log.Information("Platform: {Platform}, Swift wrapper files: {Count}", platform.Name, plan.SwiftNames.Count);
        var manifest = plan.Manifest;
        File.WriteAllText(outputDir / "wrapper-stripped-count", manifest.StrippedBlockTotal.ToString());
        manifest.Save(outputDir / "wrapper-strip-manifest.json");

        // Fail closed if the generator emitted MORE uncompilable wrappers than the committed
        // baseline allows — a NEW emitter defect, never a reason for the harness to strip more.
        EnforceWrapperStripTripwire(manifest, LoadWrapperStripBaseline(), platform.Name);

        if (plan.SwiftNames.Count == 0)
        {
            Log.Information("No cleaned Swift files to compile.");
            CleanupWrapperBuild(plan.BuildDir);
            return true;
        }

        // Single-shot compile of the native thunk assembly for this platform's CPU arch (the
        // generator emits both {ns}.arm64.s and {ns}.x86_64.s; the plan picks SliceArchitecture's)
        // with the wrapper. The wrapper is the generator's output scrubbed by the SAME
        // SwiftWrapperPostProcessor the generator-own compile uses, so there is no strip-and-retry
        // fallback — a compile failure is a generator/emitter defect to fix at emission. The objects
        // are kept so the weak-link relink below links them again rather than recompiling.
        // A failed build leaves no wrapper behind, never the previous one.
        var wrapperXcfDir = outputDir / $"{WrapperModule}.xcframework";
        if (Directory.Exists(wrapperXcfDir))
            ((AbsolutePath)wrapperXcfDir).DeleteDirectory();

        var objectBuild = speculated;
        if (objectBuild is null)
        {
            var (compiled, process) = StartHarnessWrapperCompile(plan, logOutput: true);
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                var compileLog = string.Join("\n", process.Output.Select(o => o.Text));
                var errorLines = compileLog.Split('\n').Where(l => l.Contains("error:")).Take(20);
                Log.Warning("Wrapper compilation failed:");
                foreach (var line in errorLines)
                    Log.Warning("  {Error}", line);
                Log.Information("Continuing without wrapper library (Tier 3 tests will fail).");
                CleanupWrapperBuild(plan.BuildDir);
                return false;
            }
            objectBuild = compiled;
        }

        Log.Information("Compilation succeeded.");

        // Load safety (P1): weak-link every OS framework the wrapper loads, as the generator's own
        // wrapper link does, so a symbol an older OS lacks can never stop the wrapper loading.
        WeakLinkOsFrameworks(WrapperModule, plan.Binary, extra => SwiftCompiler.Relink(objectBuild, extra));

        // Create output framework structure
        var outputFwDir = wrapperXcfDir / sliceId / $"{WrapperModule}.framework";
        outputFwDir.CreateDirectory();
        File.Copy(plan.Binary, outputFwDir / WrapperModule);

        // Clean up temporary build directory
        CleanupWrapperBuild(plan.BuildDir);

        // Create framework Info.plist
        PlistGenerator.WriteFrameworkPlist(
            outputFwDir / "Info.plist",
            $"com.swiftbindings.{WrapperModule}", WrapperModule, WrapperModule,
            platform.MinOsVersion, platform.SimulatorPlistPlatform);

        // Create xcframework Info.plist
        WriteXcframeworkPlist(wrapperXcfDir / "Info.plist", WrapperModule, sliceId, platform);

        // Migration oracle: the harness wrapper we just built must export the identical
        // EveryProtocol witness-getter set as the generator's own strip-free wrapper.
        EnforceWrapperGetterParity(outputDir, WrapperModule, $"{ModuleName}{WrapperModule}", platform.Name);

        Log.Information("{Module} async wrapper framework built successfully", WrapperModule);
        return true;
    }

    // ============================================================
    // BuildBridge target — ports build-bridge.sh
    // ============================================================

    Target BuildBridge => _ => _
        .DependsOn(RegenerateBindings)
        .After(BuildAsyncWrapper)
        .Executes(() => RunBuildBridge());

    void RunBuildBridge(string target = "simulator", ApplePlatform? platformOverride = null)
    {
        var platform = platformOverride ?? ResolvedPlatform;
        string sliceId, sdkName, targetTriple, plistPlatform;

        if (target == "device" && platform.HasDeviceSlice)
        {
            sliceId = platform.DeviceSliceId!;
            sdkName = platform.DeviceSdkName!;
            targetTriple = platform.DeviceTarget!;
            plistPlatform = platform.DevicePlistPlatform!;
        }
        else
        {
            sliceId = platform.SimulatorSliceId;
            sdkName = platform.SimulatorSdkName;
            targetTriple = platform.SimulatorTarget;
            plistPlatform = platform.SimulatorPlistPlatform;
        }

        var generatedBridge = BtOutputDir / $"{ModuleName}.SwiftUIBridge.swift";
        var testHelpers = BindingTestsDir / "SwiftBridge" / "SwiftUIBridgeTestHelpers.swift";
        var xcfwSliceDir = BtXcframeworkDir / sliceId;
        var depXcfwSliceDir = BtDepXcframeworkDir / sliceId;

        if (!File.Exists(generatedBridge))
        {
            Log.Information("No generated bridge file found — skipping bridge build.");
            return;
        }

        // Smoke check: verify expected @_cdecl entrypoints
        Log.Information("Verifying generated bridge shape...");
        var bridgeContent = File.ReadAllText(generatedBridge);
        var expectedSymbols = new[]
        {
            $"SBW_{ModuleName}_EnumParamView_Create",
            $"SBW_{ModuleName}_EnumParamView_GetViewController",
            $"SBW_{ModuleName}_EnumParamView_Free",
            // These two only exist if the async-pattern manifest was read and applied — a
            // silently-dropped manifest would demote both Views to the template shape, so the
            // symbols double as the structural proof that the sidecar reached the generator.
            $"SBW_{ModuleName}_AsyncClassPayloadResultView_Create",
            $"SBW_{ModuleName}_AsyncStructPayloadResultView_Create",
        };

        foreach (var sym in expectedSymbols)
        {
            if (!bridgeContent.Contains(sym))
                throw new Exception($"Expected @_cdecl entrypoint not found: {sym}. The generated bridge shape has changed.");
        }
        Log.Information("Bridge shape verified.");

        // Determine output directory
        string outputDir;
        if (target == "device")
            outputDir = BindingTestsDir / "SwiftBridge" / "device" / $"{BridgeModule}.framework";
        else
            outputDir = BindingTestsDir / "SwiftBridge" / $"{BridgeModule}.framework";

        Directory.CreateDirectory(outputDir);

        var sdkPath = XcRun.GetSdkPath(sdkName);

        // Build source list
        var sources = new List<string> { generatedBridge };
        if (File.Exists(testHelpers))
        {
            sources.Add(testHelpers);
            Log.Information("Compiling generated bridge + test helpers...");
        }
        else
        {
            Log.Information("Compiling generated bridge (no test helpers)...");
        }

        var settings = new SwiftCompilerSettings()
            .SetEmitLibrary()
            .SetTarget(targetTriple)
            .SetSdk(sdkPath)
            .AddFrameworkSearchPath(xcfwSliceDir + "/")
            .SetModuleName(BridgeModule)
            .SetInstallName($"@rpath/{BridgeModule}.framework/{BridgeModule}")
            .SetOutputPath(Path.Combine(outputDir, BridgeModule))
            .AddSourceFiles(sources);

        if (Directory.Exists(depXcfwSliceDir))
            settings.AddFrameworkSearchPath(depXcfwSliceDir + "/");

        // Keep the objects so the weak-link relink below links them again rather than recompiling.
        // The scratch directory is per target, beside the generated bridge, and removed once linked.
        var objectDir = BtOutputDir / $".bridge-build-{target}";
        var objectBuild = new SwiftObjectBuild(settings, objectDir);
        try
        {
            objectBuild.Prepare();
            SwiftCompiler.Execute(objectBuild.CompileSettings());

            // Load safety (P1): weak-link every OS framework the bridge loads.
            WeakLinkOsFrameworks(BridgeModule, (AbsolutePath)Path.Combine(outputDir, BridgeModule),
                extra => SwiftCompiler.Relink(objectBuild, extra));
        }
        finally
        {
            CleanupWrapperBuild(objectDir);
        }

        // Create Info.plist
        PlistGenerator.WriteFrameworkPlist(
            Path.Combine(outputDir, "Info.plist"),
            $"com.swiftbindings.{BridgeModule}", BridgeModule, BridgeModule,
            platform.MinOsVersion, plistPlatform);

        Log.Information("{Module} framework built successfully", BridgeModule);
    }

    /// <summary>
    /// Starts the three builds that consume a fresh regeneration — the C# compile-check, the async
    /// wrapper and the SwiftUI bridge — side by side. They read the regenerated output and write
    /// disjoint places (the compile-check's obj/bin, the wrapper's framework and scratch directory
    /// under the output, the bridge's framework under SwiftBridge/). The caller takes each verdict
    /// in serial order (compile-check, wrapper, bridge) and calls <see cref="WaitQuietly"/> on every
    /// path, so none of them outlives the step.
    /// </summary>
    (Task CompileCheck, Task<bool> Wrapper, Task Bridge) StartGeneratedArtifactBuilds() =>
        (Task.Run(() => RunCompileCheck()), Task.Run(() => RunBuildAsyncWrapper()), Task.Run(() => RunBuildBridge()));

    /// <summary>
    /// Held around every managed build that a --compile-only run may have in flight at once: the
    /// compile-check, the kitchen gates' compile-checks, the generator build, and each kitchen
    /// generator run, whose C# verify-recover loop builds the emitted binding project. Each of those
    /// projects references in-tree projects (the runtime, the Apple supplement), and two MSBuild
    /// processes building one project into the same obj/ and bin/ race on its outputs. The main
    /// regeneration's generators run without it: they pass --no-verify-csharp, and the ObjC
    /// fixture's verify builds a project that references neither.
    /// </summary>
    static readonly object InTreeManagedBuildLock = new();

    /// <summary>
    /// Starts the resilience and ingestion kitchen gates. Each builds, generates and compile-checks
    /// its own fixture under artifacts/ and reads nothing else this run produces, so --compile-only
    /// starts them before its own pipeline and takes their verdicts at their serial position. Each
    /// starts with <see cref="EnsureGeneratorBuilt"/>, so a stale generator is rebuilt while the
    /// fixture builds; the regeneration's own call then finds it current, or reports its build
    /// failure at the regeneration's slot as a serial run would.
    /// On a machine with fewer than <see cref="MinProcessorsToOverlapKitchenGates"/> processors the
    /// kitchen gates are not started early: each runs at its verdict slot (see
    /// <see cref="TakeKitchenVerdict"/>), as before the overlap. Each kitchen's generator verifies its
    /// C# with a build that has a fixed timeout, and on a small machine (a hosted CI runner has three)
    /// the regeneration's Swift and C# builds starve that build past it.
    /// </summary>
    (Task Resilience, Task Ingestion) StartKitchenGates()
    {
        if (Environment.ProcessorCount >= MinProcessorsToOverlapKitchenGates)
            return (Task.Run(RunResilienceKitchenGate), Task.Run(RunIngestionKitchenGate));

        Log.Information("{Count} processors: the kitchen gates run at their verdict slots, not alongside the regeneration",
            Environment.ProcessorCount);
        return (new Task(RunResilienceKitchenGate), new Task(RunIngestionKitchenGate));
    }

    const int MinProcessorsToOverlapKitchenGates = 6;

    /// <summary>
    /// Takes a kitchen gate's verdict, first running it here if <see cref="StartKitchenGates"/>
    /// deferred it.
    /// </summary>
    static void TakeKitchenVerdict(Task kitchen)
    {
        if (kitchen.Status == TaskStatus.Created)
            kitchen.RunSynchronously();
        kitchen.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Waits for every task to finish, ignoring how: the caller has already taken, or is reporting
    /// ahead of, their verdicts. A task that was never started (a deferred kitchen gate the run
    /// failed before reaching) is skipped.
    /// </summary>
    static void WaitQuietly(params Task[] tasks)
    {
        foreach (var task in tasks)
        {
            if (task.Status == TaskStatus.Created)
                continue;
            ((IAsyncResult)task).AsyncWaitHandle.WaitOne();
        }
    }

    // ============================================================
    // Aggregate targets
    // ============================================================

    // Single entry point for the BindingTests pipeline. Flags pick between the compile
    // gate and one-or-more runtime gates; platforms compose. The .After() list on the
    // pipeline Targets orders them under Nuke --strict's global topo-sort; we call them
    // imperatively, so without these edges they'd be orphan sinks and --strict would
    // reject the plan.
    Target BindingTests => _ => _
        .After(Clean, Test, BuildBridge, BuildAsyncWrapper, CompileCheckBindings)
        .Executes(() =>
        {
            ValidateRuntimeLaneSelection();
            RejectSkipBuildWithActiveSmokeFlags();
            if (BuildOnly && BuildOnlyRefusal() is { } buildOnlyRefusal)
                throw new InvalidOperationException("--build-only " + buildOnlyRefusal);

            if (EnableStoreKitSmoke)
            {
                if (CompileOnly || Device || Macos || MacosX64 || Catalyst || CatalystX64)
                    throw new Exception(
                        "--enable-storekit-smoke is a command-line iOS/tvOS Simulator Sandbox qualification. " +
                        "It cannot be combined with --compile-only, device, macOS, or Catalyst lanes.");

                // Fail before regeneration, build, install, or launch. Supplying an id only declares
                // intent; the native same-simulator control later establishes live backend readiness.
                if (Sim || !Tvos)
                    RequireStoreKitSandboxConfiguration("ios");
                if (Tvos)
                    RequireStoreKitSandboxConfiguration("tvos");
            }

            // --evidence-pending is local-only: refused under CI before anything runs.
            AnnounceEvidencePending();

            // --mono-aot only re-flavors the physical-device app build; it has no meaning on any
            // other lane. Silently ignoring it would hand back a green NativeAOT (or simulator) run
            // under the name of a runtime that never ran.
            if (MonoAot && !Device)
                throw new Exception(
                    "--mono-aot selects the Mono full-AOT runtime for the PHYSICAL DEVICE app build, so it "
                    + "requires --device. Run `nuke binding-tests --device --mono-aot`.");

            if (ActivityKitPushToken && !Device)
                throw new Exception(
                    "--activitykit-push-token is a capability-qualified PHYSICAL DEVICE arm and requires --device. " +
                    "Simulator remains on the supported non-push lifecycle; run `nuke binding-tests --device " +
                    "--activitykit-push-token --class-filter LiveActivityTests`." );

            if (ActivityKitPushToken && CompileOnly)
                throw new Exception(
                    "--activitykit-push-token and --compile-only cannot be combined: the capability-qualified arm " +
                    "must build, verify, install, and run a signed physical-device app.");

            if (ActivityKitPushToken && string.IsNullOrWhiteSpace(EffectiveActivityKitProvisioningProfile))
                throw new Exception(
                    "--activitykit-push-token requires --activitykit-provisioning-profile (or " +
                    "ACTIVITYKIT_PROVISIONING_PROFILE) naming an explicit App ID profile that grants the " +
                    "'aps-environment' entitlement. Wildcard or implicit profiles are not accepted.");

            // The opt-in heavyweight legs (--mixed-pack, --mixed-direct, --appstore-hygiene) and
            // --compile-only are mutually exclusive: --compile-only is a no-app-build compile-check
            // gate, while each opt-in leg builds + consumes/publishes a real app and returns early.
            // The --compile-only early return below would otherwise silently swallow the requested
            // leg. Fail loud rather than skip it.
            if ((MixedPack || MixedDirect || AppstoreHygiene || PartialSuccessKitchen || ApplePackageConsumer || InterpIdentity || BridgeConsumer || MultiToolchainPackage || StaticDependencyForceLoad || StaticDependencyPack || MonoCrossInit || MauiConsumer) && CompileOnly)
                throw new Exception(
                    "--mixed-pack/--mixed-direct/--appstore-hygiene/--partial-success-kitchen/--apple-package-consumer/--interp-identity/--bridge-consumer/--multi-toolchain-package/--static-dependency-force-load/--static-dependency-pack/--mono-crossinit/--maui-consumer and --compile-only cannot be "
                    + "combined: --compile-only is the whole-test-lib compile-check gate, while each opt-in leg builds and "
                    + "asserts its own focused fixture and returns early. Pass exactly one.");

            // The opt-in legs each exercise a DIFFERENT consumption/packaging mode (--mixed-pack: a
            // single packed PackageReference; --mixed-direct: SDK-direct, the app IS the binding;
            // --appstore-hygiene: a device IPA's TN2435 App Store hygiene) and each is a focused,
            // exclusive run that returns early. Combining them would silently run only the first.
            // Fail loud rather than skip one.
            if (new[] { MixedPack, MixedDirect, AppstoreHygiene, PartialSuccessKitchen, ApplePackageConsumer, ActivityKitPushToken, InterpIdentity, BridgeConsumer, MultiToolchainPackage, StaticDependencyForceLoad, StaticDependencyPack, MonoCrossInit, MauiConsumer }.Count(x => x) > 1)
                throw new Exception(
                    "--mixed-pack, --mixed-direct, --appstore-hygiene, --partial-success-kitchen, --apple-package-consumer, --activitykit-push-token, --interp-identity, --bridge-consumer, --multi-toolchain-package, --static-dependency-force-load, --static-dependency-pack, --mono-crossinit, and --maui-consumer "
                    + "cannot be combined: each requires its own focused execution path. Pass exactly one.");

            // --partial-success-kitchen: the opt-in host-only product gate. Builds the tiny
            // PartialSuccessKitchen fixture (deliberately-unsupported shapes + must-emit controls),
            // generates + compile-checks it, and asserts the skip report is honest. No app build, no
            // sim/device run. Focused + exclusive: returns without running the RuntimeTestsApp suite.
            if (PartialSuccessKitchen)
            {
                if (Sim || Device || Macos || Catalyst || Tvos)
                    Log.Warning("--partial-success-kitchen is a host-only gate; platform flags are ignored.");
                RunPartialSuccessKitchenGate();
                return;
            }

            // --multi-toolchain-package: one binding package with a copy per supported toolchain. It
            // drives every pairing itself (packs, merge, consumers on each platform, red controls), so
            // platform flags do not apply. Focused + exclusive.
            if (MultiToolchainPackage)
            {
                if (Sim || Device || Macos || MacosX64 || Catalyst || CatalystX64 || Tvos || MonoAot)
                    throw new Exception("--multi-toolchain-package runs its fixed consumer matrix (iOS simulator, NativeAOT publish, macOS, tvOS simulator, Mac Catalyst) " +
                        "on every toolchain pairing; it takes no platform flags.");
                RunMultiToolchainPackageGate();
                return;
            }

            // --interp-identity: the opt-in .NET 11 lane-identity harness. It builds its own fixture,
            // binding and apps for a fixed cell matrix (iOS simulator arm64 and Mac Catalyst x86_64,
            // interpreter and ReadyToRun), so platform flags do not apply. Focused + exclusive.
            if (InterpIdentity)
            {
                if (Device || Macos || MacosX64 || Tvos || MonoAot)
                    throw new Exception("--interp-identity runs its fixed iOS-simulator and Mac Catalyst cell matrix; " +
                        "it cannot be combined with --device, --macos, --tvos or --mono-aot. Select cells with --interp-identity-cells.");
                RunInterpIdentityHarness();
                return;
            }

            // --bridge-consumer: the opt-in ordinary consumer of the Swift bridges. It packs its own
            // feed, binds its fixture with default SDK settings in each consumption mode and runs the
            // app on the iOS simulator, a device, Mac Catalyst and/or the tvOS simulator (the iOS
            // simulator when none is given); a Catalyst app is universal and runs on arm64 and, under
            // Rosetta, x86_64. --mono-aot re-flavors the .NET 10 device app as Mono full-AOT. Focused + exclusive.
            if (BridgeConsumer)
            {
                if (Macos || MacosX64 || CatalystX64)
                    throw new Exception("--bridge-consumer runs an iOS app on the simulator and/or a device, a universal Mac Catalyst app and a tvOS simulator app; " +
                        "it cannot be combined with --macos, --macos-x64 or --catalyst-x64 (--catalyst runs both slices).");
                RunBridgeConsumerLeg(sim: Sim || (!Device && !Catalyst && !Tvos), device: Device, monoAot: MonoAot, catalyst: Catalyst, tvos: Tvos);
                return;
            }

            // Packaged SwiftBindings.Apple NativeAOT consumer: one PackageReference,
            // no app-authored TrimmerRootDescriptor/IlcArg, and a real SwiftArray<Language>
            // element materialization on device. This is the D09 product regression gate.
            if (ApplePackageConsumer)
            {
                if (Sim || Macos || MacosX64 || Catalyst || CatalystX64 || Tvos || MonoAot)
                    Log.Warning("--apple-package-consumer is a NativeAOT iOS-device-only leg; non-device platform/runtime flags are ignored.");
                RunApplePackageConsumerLeg();
                return;
            }

            // --compile-only: run the binding pipeline + compile-check only (no app build,
            // no test execution). This is the CI gate — "does the generator emit valid C#?"
            if (CompileOnly)
            {
                if (Sim || Device || Macos || Catalyst || Tvos)
                    Log.Warning("Platform flags are ignored when --compile-only is set");
                if (AbiGrid)
                    Log.Warning("--abi-grid is ignored when --compile-only is set (the grid is a runtime gate)");

                // Fail-closed by default: every generator/wrapper failure mode is fatal
                // unless --permissive opts out. --strict still works as the generator-only
                // knob outside compile-only; here it's implied by the default.
                bool failClosed = !Permissive;

                // The kitchen gates touch nothing this pipeline produces (see StartKitchenGates), so
                // they run from the start, alongside it.
                var (resilienceKitchen, ingestionKitchen) = StartKitchenGates();
                try
                {
                    RunBuildXcframework();
                    RunRegenerateBindings(strict: Strict || failClosed, speculateHarnessWrapper: true);

                    // The C# compile-check, the async-wrapper build and the bridge build each read the
                    // regenerated output and write their own place, so they run side by side. Their
                    // verdicts are still taken in the order a serial run took them.
                    var (compileCheck, wrapperBuild, bridgeBuild) = StartGeneratedArtifactBuilds();
                    // The stdlib-shadow trap typechecks the regenerated Swift against the fixture
                    // slices and writes only its own scratch directory under the output, so it runs
                    // alongside the three builds; its verdict is taken after theirs, where a serial
                    // run took it. Fail-closed regardless of --permissive: a bare stdlib name in
                    // emitted Swift is a capture a consumer's library can trigger, not a
                    // local-exploration nuisance.
                    var stdlibShadowTrap = Task.Run(RunStdlibShadowTrapGate);
                    try
                    {
                        compileCheck.GetAwaiter().GetResult();

                        // One policy for every leg (see AssertAsyncWrapperBuilt): hard-fail by default,
                        // --permissive downgrades to a warning.
                        var swiftCompilePassed = wrapperBuild.GetAwaiter().GetResult();
                        AssertAsyncWrapperBuilt(swiftCompilePassed, "--compile-only");
                        // This outcome policy is unconditional, including --permissive. The external
                        // C# compile above is a distinct verdict from the Swift wrapper compile.
                        if (!swiftCompilePassed)
                            throw new InvalidDataException("Healthy withdrawal gate: final Swift compile failed");
                        var healthyProvenance = healthyWithdrawalProvenance ??
                            throw new InvalidDataException("Missing current-invocation healthy withdrawal provenance");
                        healthyProvenance.Verify(WithdrawalSourceFingerprint(), WithdrawalProvenance.HashFile(GeneratorDll),
                            WithdrawalProvenance.HashText(ModuleName + "\n" + DepModuleName), CaptureWithdrawalToolchain(ResolvedPlatform));
                        foreach (var exitPath in new[] { BtOutputDir / "generator-exit-code",
                            BtOutputDir / "withdrawal-evidence" / DepModuleName / "generator-exit-code" })
                            if (!File.Exists(exitPath) || File.ReadAllText(exitPath).Trim() != "0")
                                throw new InvalidDataException($"Healthy withdrawal gate: missing/failed generator receipt {exitPath}");
                        foreach (var entry in new[]
                        {
                            (ModuleName, BtOutputDir / "binding-emission-report.json"),
                            (DepModuleName, BtOutputDir / "withdrawal-evidence" / DepModuleName / "binding-emission-report.json")
                        })
                        {
                            WithdrawalGate.RequireZero(WithdrawalGate.Read(entry.Item2, entry.Item1,
                                new[] { "swift" }, WithdrawalGate.ParseIdentity));
                            var receipt = new WithdrawalReceipt(healthyProvenance, WithdrawalProvenance.HashFile(entry.Item2),
                                0, "ok", "ok", "ok");
                            File.WriteAllText(Path.Combine(Path.GetDirectoryName(entry.Item2)!, "withdrawal-receipt.json"),
                                System.Text.Json.JsonSerializer.Serialize(receipt));
                        }

                        bridgeBuild.GetAwaiter().GetResult();
                        stdlibShadowTrap.GetAwaiter().GetResult();
                    }
                    finally
                    {
                        WaitQuietly(compileCheck, wrapperBuild, bridgeBuild, stdlibShadowTrap);
                    }

                    ReportBindingTestResults();

                    // The runtime tests are compiled (not built or run) against the regenerated
                    // bindings, so a test call the generator broke fails here rather than at the next
                    // runtime run. Unconditional and fail-closed.
                    RunRuntimeTestsTypeCheck();

                    // Cross-artifact parity gate: diff the generated C# against the built
                    // Swift libraries (symbol existence, struct-mirror arity, vtable parity)
                    // and fail on any NEW divergence vs build/baselines/parity-baseline.json.
                    // Runs by default in --compile-only (the host where fresh artifacts exist);
                    // fail-closed unless --permissive, consistent with the wrapper-build gate.
                    RunParityGate(failClosed);

                    // API-manifest ABI-contract gate: diff each generated
                    // `{Module}.api-manifest.json` (C# signature → native entry symbol) against
                    // build/baselines/api-manifest-baseline.json and fail on any RETARGET (a stable
                    // C# signature now binding a different symbol). Runs by default on the
                    // compile-only host where fresh manifests exist; fail-closed unless --permissive,
                    // consistent with the parity and wrapper-build gates.
                    RunApiManifestGate(failClosed);

                    // Wrapper verify-recover resilience gate: generate a tiny fixture whose generic types
                    // interleave a deliberately emitted-wrong member (an IUO stored property on a generic
                    // class) with healthy siblings, and assert the verify-recover loop withdrew ONLY the
                    // broken accessor group (EmitterFault / SwiftCompile), kept every healthy sibling with
                    // an identical name/suffix, and left no dangling wrapper symbol. Runs unconditionally on
                    // every --compile-only so CI exercises the loop's compile → attribute → withdraw path,
                    // not just the happy generation. Fail-closed on every assertion by construction.
                    // Started with the run (or deferred to here; see StartKitchenGates); its verdict is
                    // taken here.
                    TakeKitchenVerdict(resilienceKitchen);

                    // Input-graph closure preflight gate: build a two-module fixture (IngestionBridge, which
                    // @_exported-imports IngestionBase) and assert that a CLOSED graph binds while a MISSING
                    // transitive fails EARLY with a structured SWIFTBIND119 obligation (no SWIFTBIND111, no
                    // artifacts). Runs unconditionally on every --compile-only so CI proves the primary
                    // module's import graph is closed before ABI parsing. Fail-closed on every assertion.
                    // Started with the run (or deferred to here; see StartKitchenGates); its verdict is
                    // taken here.
                    TakeKitchenVerdict(ingestionKitchen);
                }
                finally
                {
                    WaitQuietly(resilienceKitchen, ingestionKitchen);
                }

                // Overload-naming policy gate: read the resolver's own disambiguation records out of
                // the generated binding reports and assert none assigned a bare numeric suffix. Runs
                // unconditionally and fail-closed — it encodes a policy rather than a baseline, so
                // there is nothing to reseed and no state in which `Configure2` is acceptable.
                RunOverloadNameGate();

                // Closure delegate-type parity gate: assert every [UnmanagedCallersOnly] trampoline
                // recovers its stored delegate under a type the public signature actually declares.
                // That cast is unchecked, so a divergence compiles on both sides and only shows up as
                // a process abort on the first callback — no other gate in this chain can see it.
                // Fail-closed and unconditional: a soundness property, not a baseline.
                RunClosureDelegateParityGate();

                // Direct SwiftSelf exposure truth gate: independently re-read the settled C# and
                // compare exact owner/accessor/native-call rows with the durable report receipt.
                // This is a reporting invariant, so it remains fail-closed under --permissive.
                RunExposureReportGate();

                // Thunk weak-link gate: assemble every emitted thunk file and assert each undefined
                // symbol is weak, then read both linked wrappers back with `dyld_info -imports` and
                // assert every import of the iOS 99 fixtures is weak. A strong import of a symbol
                // newer than the deployment target is a dyld load failure for the whole app on an
                // older OS, before any managed guard can run. Fail-closed and unconditional.
                RunThunkWeakLinkGate();

                // Cdecl ABI parity gate: pair every generated P/Invoke with the generated @_cdecl it
                // names and fail on any argument or return in a different register class or width.
                // The two halves are emitted separately, and a C# `int` against a Swift `Int`
                // compiles and usually runs; an engine that leaves the upper half of the register
                // dirty hands Swift garbage. Fail-closed and unconditional: policy, not baseline.
                RunCdeclAbiParityGate();

                // OS load-safety gate: read every slice of both wrappers and require every /System/
                // dylib load to be weak (LC_LOAD_WEAK_DYLIB). A strong load of an OS framework makes dyld
                // refuse the whole wrapper on an OS that lacks one symbol it imports — an SDK member
                // declared without a floor is exactly that. Then every managed path to an import that OS
                // lacks must refuse first, read from the wrapper's code and the compiled IL.
                // Fail-closed and unconditional.
                RunOsLoadSafetyGate();

                // Native frame gate: run the linked check over every slice of both wrappers, holding
                // every exported bridge to its plan and every native thunk to the canonical frame and
                // its unwind information at entry, each call and exit, with full PC coverage. An
                // unwinder stopping in a function the table misdescribes stops or corrupts the walk.
                // Fail-closed and unconditional: a soundness property, not a baseline.
                RunNativeFrameGate();

                // Call-convention attribute gate: read the compiled bindings, Apple supplement and
                // runtime, and fail on any P/Invoke whose [UnmanagedCallConv] names CallConvCdecl (the
                // platform default). The Mono AOT compiler decodes each attribute and aborts once an
                // app carries a few tens of thousands; only the Swift convention needs one.
                // Fail-closed and unconditional: policy, not baseline.
                RunCallConvAttributeGate();

                // Swift declaration record completeness gate: every public type and member of each
                // BindingTests module in the compiled assembly is named by its module's record (which
                // the package merge compares, SWIFTBIND138) or by a justified fixed-name rule, and every
                // record key names a declared member. Negative controls included. Fail-closed and
                // unconditional: policy, not baseline.
                RunSwiftDeclarationCompletenessGate();

                // Transition ledger cross-check: join the generator's per-module transition ledgers
                // with the compiled assembly's IL transition sites and demand a bijection, kind by
                // kind, with facts on every entry and agreeing primitive verdicts. A Swift transition
                // a producer rendered without recording its facts fails here. Fail-closed and
                // unconditional: policy, not baseline.
                RunTransitionLedgerCrossCheck();

                // Layer B trend gate: parse skip markers from generated `.cs`
                // and diff against `build/baselines/skip-surface-baseline.json`. Gated on
                // --skip-surface so it runs only when explicitly requested
                // (CI integration-branch gate; bundle worktrees can opt in).
                // Compile-only path is the right host because that's where
                // freshly-generated bindings exist on disk.
                if (SkipSurface)
                    RunSkipSurfaceGate();

                return;
            }

            // --mixed-pack: the opt-in mixed-framework (ObjC + Swift) pack→consume→run
            // gate. Packs a mixed binding into a SINGLE nupkg and consumes it via one
            // PackageReference on iOS sim (Mono JIT) and/or device (NativeAOT) — the
            // platforms where duplicate-ObjC-class registration actually bites and that
            // the macOS-host PackGate cannot stand in for. Focused + exclusive: it does
            // NOT also run the normal RuntimeTestsApp suite. Composes with --sim/--device
            // and defaults to --sim when neither is given. Never part of the default inner
            // loop (needs a booted sim and/or a provisioned device).
            if (MixedPack)
            {
                // iOS-only leg: it composes only with --sim/--device. Warn (don't silently
                // ignore) if a non-iOS platform flag was also passed, mirroring --compile-only.
                if (Macos || MacosX64 || Catalyst || CatalystX64 || Tvos)
                    Log.Warning("--mixed-pack is an iOS-only leg; --macos/--macos-x64/--catalyst/--catalyst-x64/--tvos are ignored (it composes only with --sim/--device).");
                RunMixedPackLeg(sim: Sim || !Device, device: Device);
                return;
            }

            // --mixed-direct: the opt-in SDK-direct mixed-framework gate (consumption path b).
            // Builds a mixed (ObjC + Swift) binding where the app's OWN csproj imports
            // SwiftBindings.Sdk and declares <SwiftFramework> — so the app IS the binding project —
            // then builds + runs it on the iOS Simulator and asserts the ObjC type round-trips and
            // its class registers exactly once. This is the runtime gate for _ReferenceMixedObjCCompanion
            // (the companion managed assembly surfaced into the SDK-direct consumer's own compile),
            // the one mixed-consumption mode neither --mixed-pack (path a) nor the macOS PackGate
            // exercises. Sim-only by design: the native single-registration question is already
            // device-proven by --mixed-pack, and the new surface here (companion <Reference> injection)
            // is a compile/copy-local concern fully observed on the Mono-JIT simulator runtime.
            if (MixedDirect)
            {
                if (Device || Macos || MacosX64 || Catalyst || CatalystX64 || Tvos)
                    Log.Warning("--mixed-direct is a sim-only leg; --device/--macos/--macos-x64/--catalyst/--catalyst-x64/--tvos are ignored.");
                RunMixedDirectLeg();
                return;
            }

            // --static-dependency-force-load: the opt-in runtime gate for ForceLoad on a library-type
            // SwiftFrameworkDependency. Builds the same SDK-direct app without and with ForceLoad on a
            // static dependency whose components register from static initializers, runs both on the
            // iOS Simulator and/or a phone (--device; --mono-aot re-flavors it as Mono full-AOT) and
            // requires the registry empty without it and complete with it, each component registered
            // once. Defaults to --sim when neither is given.
            if (StaticDependencyForceLoad)
            {
                if (Macos || MacosX64 || Catalyst || CatalystX64 || Tvos)
                    Log.Warning("--static-dependency-force-load is an iOS-only leg; --macos/--macos-x64/--catalyst/--catalyst-x64/--tvos are ignored (it composes only with --sim/--device).");
                RunStaticDependencyForceLoadLeg(sim: Sim || !Device, device: Device, monoAot: MonoAot);
                return;
            }

            // --static-dependency-pack: the opt-in gate for a binding whose static library dependency is
            // declared with no owning package (issue #51). Packs it, consumes it as a PackageReference and
            // as a ProjectReference on the iOS Simulator, requires one copy of the library with each
            // static initializer run once, and runs the SWIFTBIND146/147 controls. Simulator only.
            if (StaticDependencyPack)
            {
                if (Device || Macos || MacosX64 || Catalyst || CatalystX64 || Tvos)
                    throw new Exception("--static-dependency-pack runs on the iOS Simulator only; drop --device/--macos/--macos-x64/--catalyst/--catalyst-x64/--tvos.");
                RunStaticDependencyPackLeg();
                return;
            }

            // --mono-crossinit: the opt-in Mono gate for a binding's module initializer that another
            // assembly never triggers. Binds a one-enum module, packs it, and runs a separate app
            // assembly that uses the enum only as a type argument on the iOS Simulator (the default),
            // Mac Catalyst and/or a phone under Mono full-AOT. The case is Mono's, so it refuses the
            // .NET 11 lanes and a NativeAOT device.
            if (MonoCrossInit)
            {
                if (RuntimeLane.IsNet11)
                    throw new Exception("--mono-crossinit gates the .NET 10 Mono runtimes; the .NET 11 lanes run CoreCLR.");
                if (Macos || MacosX64 || CatalystX64 || Tvos)
                    throw new Exception("--mono-crossinit runs on the iOS Simulator, Mac Catalyst (--catalyst) and a phone under Mono full-AOT (--device --mono-aot); " +
                        "it cannot be combined with --macos, --macos-x64, --catalyst-x64 or --tvos.");
                if (Device && !MonoAot)
                    throw new Exception("--mono-crossinit gates Mono; on a phone that is Mono full-AOT, so pass --device with --mono-aot.");
                if (AbiGrid)
                    throw new Exception("--mono-crossinit grades its own consumer app, not the ABI grid; run --abi-grid on its own.");
                RunMonoCrossInitLeg(sim: Sim || (!Device && !Catalyst), catalyst: Catalyst, device: Device);
                return;
            }

            // --maui-consumer: the opt-in gate that a MAUI app can consume a binding package (issue
            // #51). Builds the installed workload's own MAUI template app for every platform it
            // targets, runs it on the iOS Simulator and Mac Catalyst, and requires the released
            // runtime whose copy check refused MAUI to fail the same app. A fixed cell matrix, so
            // platform flags do not apply; --build-only and --skip-build split it at the first launch.
            if (MauiConsumer)
            {
                if (RuntimeLane.IsNet11)
                    throw new Exception("--maui-consumer builds the .NET 10 MAUI template with the installed maui workload; no .NET 11 toolchain profile installs one.");
                if (Sim || Device || Macos || MacosX64 || Catalyst || CatalystX64 || Tvos || MonoAot)
                    throw new Exception("--maui-consumer runs its fixed cell matrix (iOS simulator, Mac Catalyst, an ios-arm64 build, an Android build); it takes no platform flags.");
                if (AbiGrid)
                    throw new Exception("--maui-consumer grades its own consumer app, not the ABI grid; run --abi-grid on its own.");
                RunMauiConsumerLeg();
                return;
            }

            // --appstore-hygiene: the opt-in App Store TN2435-hygiene gate (issue #42). Packs the
            // Runtime, publishes a device IPA through a single-PackageReference consumer, and asserts
            // the runtime embeds as a signed SwiftBindingsRuntime.framework (not a loose dylib), the
            // app embeds zero libswift*.dylib, and no SwiftSupport/ folder is present. It then runs
            // four macOS / Mac Catalyst legs (build and publish each) asserting the opposite layout
            // those platforms require: every embedded framework must be a deep versioned bundle that
            // still signs and whose install_name still resolves. Those legs run on this flag alone,
            // not on --macos/--catalyst, and need no signing identity. Builds + inspects on the host
            // (the IPA leg requires a code-signing identity, but no connected device or simulator),
            // so it composes with no platform flag.
            if (AppstoreHygiene)
            {
                if (Sim || Device || Macos || MacosX64 || Catalyst || CatalystX64 || Tvos)
                    Log.Warning("--appstore-hygiene builds + inspects app bundles on the host; platform flags are ignored.");
                RunAppStoreHygieneLeg();
                return;
            }

            // Runtime gate: default to --sim when no platform flag is set.
            var anyPlatform = Sim || Device || Macos || MacosX64 || Catalyst || CatalystX64 || Tvos;
            var runSim = Sim || !anyPlatform;

            // The ABI grid grades sim+device together: each platform run stashes its results
            // (StashAbiGridResults, inside ReportRuntimeTestResult), then one merged grid is
            // rendered + gated here, after the loop. The try/finally renders the grid even if a
            // platform's runtime tests throw (so a partial grid is still visible on failure); the
            // gate itself is enforced only on the success path — when a platform's tests fail the
            // build already fails with that verdict, and the grid throw must not mask it.
            try
            {
                if (runSim)     RunSimulatorPlatform();
                if (Device)     RunDevicePlatform();
                if (Macos)      RunMacOSPlatform();
                if (MacosX64)   RunMacOSPlatform(ApplePlatform.MacOSX64);
                if (Catalyst)   RunCatalystPlatform();
                if (CatalystX64) RunCatalystPlatform(ApplePlatform.MacCatalystX64);
                if (Tvos)       RunTvOSSimulatorPlatform();
            }
            finally
            {
                if (AbiGrid)
                    _abiGridReport = RunMergedAbiGridReport();
            }

            // Enforce the grid gate on the success path (the try above did not throw). Integrity
            // (rename-rot, malformed manifest) blocks on every run; coverage (an expect-green cell
            // not green on an exercised runtime) blocks only on a full run.
            if (AbiGrid && _abiGridReport != null && _abiGridReport.IsBlocking(_abiGridReport.Partial))
                throw new Exception(
                    $"ABI coverage grid gate failed: {_abiGridReport.BlockingFailureSummary(_abiGridReport.Partial)}");
        });

    /// <summary>
    /// Why <c>--build-only</c> cannot honour the other flags, or null. It is the first half of an
    /// iOS or tvOS Simulator run, so anything that would not build that app, or whose app a later
    /// <c>--skip-build</c> run refuses (the opt-in smoke builds), is a contradiction rather than
    /// something to ignore. <c>--maui-consumer</c> splits the same way and refuses platform flags itself.
    /// </summary>
    string? BuildOnlyRefusal()
    {
        if (SkipBuild)
            return "and --skip-build contradict each other: run --build-only first, then --skip-build.";
        if (CompileOnly || MixedPack || MixedDirect || AppstoreHygiene || PartialSuccessKitchen || ApplePackageConsumer || BridgeConsumer || MultiToolchainPackage || StaticDependencyForceLoad || StaticDependencyPack || MonoCrossInit)
            return "builds the iOS or tvOS Simulator RuntimeTestsApp; it cannot be combined with --compile-only or an opt-in focused leg other than --maui-consumer.";
        if (Device || Macos || MacosX64 || Catalyst || CatalystX64)
            return "builds the iOS and tvOS Simulator apps only; drop the other platform flags.";
        if (AbiGrid || SeedRuntimeIdentityBaseline)
            return "runs no tests, so --abi-grid and --seed-runtime-identity-baseline belong on the --skip-build run.";
        if (GetActiveSmokeFlags().Count > 0)
            return "cannot build an app with smoke tests: --skip-build refuses smoke flags, so nothing could run it.";
        return null;
    }

    /// <summary>Last merged ABI grid report from this BindingTests run; rendered in the finally,
    /// gated on the success path. Field (not local) so the finally and the post-loop gate share it.</summary>
    AbiGridReport? _abiGridReport;

    // ValidateBlastRadius runs the blast-radius smoke script and fails the build if any of
    // the three committed golden diffs (otool-L, nm, strings-swift) diverges from HEAD in
    // what it adds or removes.
    // This is the automated gate behind the invariant that pulling SwiftBindings.Apple into
    // a consumer adds zero new `-framework` link lines and zero new Swift ABI symbols
    // compared to a Swift.Runtime-only baseline. The raw script exits 0 regardless, so the
    // pass/fail lives here. Only the added and removed lines are compared (BlastRadiusGolden):
    // file headers carry paths and timestamps, and context lines are what both executables
    // already hold, not what the supplement brings. On a clean pass the working tree is restored to
    // HEAD so the gate has no side effects; on failure the freshly-generated measurement
    // files are left in place for inspection.
    Target ValidateBlastRadius => _ => _
        .After(BindingTests)
        .Executes(() =>
        {
            var measurementsDir = BindingTestsDir / "BlastRadius.Baseline" / "measurements";
            var script = BindingTestsDir / "BlastRadius.Baseline" / "measure-blast-radius.sh";
            var gates = BlastRadiusGolden.Gates;

            if (!File.Exists(script))
                throw new Exception($"Blast-radius script not found at {script}");

            // Snapshot every measurement artifact BEFORE the script overwrites them so we
            // can restore the working tree on a clean pass. Also captures the gate goldens
            // for the regression check.
            var measurementFiles = Directory.Exists(measurementsDir)
                ? Directory.GetFiles(measurementsDir).Select(Path.GetFileName).ToArray()
                : Array.Empty<string>();
            var snapshots = measurementFiles.ToDictionary(
                name => name!,
                name => File.ReadAllBytes(measurementsDir / name!));

            // The Xcode 27 workloads' macOS host (.NET 10 and .NET 11 alike) also records managed
            // assembly filenames, so their strings golden is its own; native linkage and symbol
            // goldens stay shared. BlastRadiusGolden compares only what the supplement adds or
            // removes: the diff context is what both executables carry, which the .NET major's
            // runtime decides (the .NET 10 macOS runtime autolinks libswiftCompatibility56).
            var goldenNames = gates.ToDictionary(name => name,
                name => BlastRadiusGolden.GoldenName(name, LaneTargets.ApplePlatformVersion));
            foreach (var gate in gates)
            {
                if (!snapshots.ContainsKey(goldenNames[gate]))
                    throw new Exception($"Expected golden diff missing: {measurementsDir / goldenNames[gate]}. Commit the baseline output before gating.");
            }

            // The measured apps build for the lane's .NET major. The framework comes from the
            // fail-closed lane resolution, never from the raw launcher variable.
            var environment = new Dictionary<string, string>(EnvironmentInfo.Variables, StringComparer.Ordinal)
            {
                ["BlastRadiusFramework"] = LaneTargets.ManagedFramework,
            };
            Log.Information("Running blast-radius measurement script ({Framework}-macos)...", LaneTargets.ManagedFramework);
            var proc = ProcessTasks.StartProcess(
                "bash", $"\"{script}\"",
                workingDirectory: RootDirectory,
                environmentVariables: environment,
                logOutput: true);
            proc.WaitForExit();
            if (proc.ExitCode != 0)
                throw new Exception($"measure-blast-radius.sh exited with code {proc.ExitCode}");

            var regressions = new List<string>();
            foreach (var name in gates)
            {
                var golden = System.Text.Encoding.UTF8.GetString(snapshots[goldenNames[name]]);
                if (!BlastRadiusGolden.Matches(golden, File.ReadAllText(measurementsDir / name)))
                    regressions.Add(name);
            }

            if (regressions.Count > 0)
            {
                foreach (var name in regressions)
                {
                    var snapshot = NormalizeDiffOutput(System.Text.Encoding.UTF8.GetString(snapshots[goldenNames[name]]));
                    var fresh = NormalizeDiffOutput(File.ReadAllText(measurementsDir / name));
                    Log.Error("=== {Name}: committed golden ({Golden}) ===", name, goldenNames[name]);
                    Log.Error("{Content}", snapshot);
                    Log.Error("=== {Name}: fresh (working tree) ===", name);
                    Log.Error("{Content}", fresh);
                    Log.Error("=== {Name}: changed lines, golden vs fresh ===\n{Golden}\n---\n{Fresh}", name,
                        string.Join("\n", BlastRadiusGolden.Changes(snapshot)), string.Join("\n", BlastRadiusGolden.Changes(fresh)));
                }
                var message = "Blast-radius regression detected. The following committed goldens diverged:\n  - "
                    + string.Join("\n  - ", regressions)
                    + "\nInspect the working-tree copies under BindingTests/BlastRadius.Baseline/measurements/."
                    + "\nIf the change is intentional, review the added linkage and update the committed diffs.";
                throw new Exception(message);
            }

            // Clean pass — restore the measurement directory so the working tree matches HEAD.
            // (The script rewrites timestamped diff headers and binary-path headers even on a
            // zero-regression run.)
            foreach (var (name, content) in snapshots)
                File.WriteAllBytes(measurementsDir / name, content);
            Log.Information("Blast-radius gate passed: otool-L.diff, nm.diff, strings-swift.diff match HEAD.");
        });

    static string NormalizeDiffOutput(string diff)
    {
        // `diff -u` emits `--- path\ttimestamp` and `+++ path\ttimestamp` as the first two
        // header lines. The absolute path and timestamp shift between machines/runs even
        // when the semantic diff is identical, so we strip them before comparing.
        var lines = diff.Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            if (line.StartsWith("--- ", StringComparison.Ordinal) ||
                line.StartsWith("+++ ", StringComparison.Ordinal))
                continue;
            kept.Add(line);
        }
        return string.Join("\n", kept);
    }

    void ReportBindingTestResults()
    {
        Log.Information("=========================================");
        Log.Information(" Results");
        Log.Information("=========================================");

        // Count generated files
        if (Directory.Exists(BtOutputDir))
        {
            var csCount = Directory.GetFiles(BtOutputDir, "*.cs", SearchOption.AllDirectories).Length;
            var swiftCount = Directory.GetFiles(BtOutputDir, "*.swift", SearchOption.AllDirectories).Length;
            Log.Information("Generated files: {CsCount} C# files, {SwiftCount} Swift wrapper files", csCount, swiftCount);
        }

        // Show binding report if it exists
        var reportPath = BtOutputDir / "binding-report.json";
        if (File.Exists(reportPath))
            Log.Information("Binding report: {Path}", reportPath);

        Log.Information("=========================================");
        Log.Information(" Done");
        Log.Information("=========================================");
    }

    // ============================================================
    // Helpers
    // ============================================================

    // How many times a launch will be re-attempted when the LAUNCHER — not the app — failed.
    // The budget and the settle curve live on LaunchDiagnostics so the single-shot consumer gates
    // (LaunchUntilAppRuns, below) and the RuntimeTests resume loops share ONE policy.
    //
    // The RuntimeTests loops were once assumed to survive this class of failure already, because
    // they re-install and re-launch up to 5 times. They do not: an abort produced no results, so
    // the loop treated it as a crash and blind-excluded an arbitrary test class per attempt —
    // "recovering" from a failure that no test caused. Aborts are now classified before recovery.
    const int LaunchInfraMaxAttempts = LaunchDiagnostics.MaxLauncherAbortAttempts;

    /// <summary>
    /// Runs <paramref name="deployAndLaunch"/> and returns its result, retrying ONLY when the
    /// launcher aborted before the app's process ever started (see <see cref="LaunchDiagnostics"/>).
    /// Any result the app itself produced — success, wrong output, crash, timeout — is returned on
    /// the first attempt and asserted on by the caller, so no gate is weakened by this: the retry
    /// exists purely so a tooling failure that produced NO product signal cannot be reported as a
    /// product regression.
    ///
    /// If every attempt is a launcher abort, the caller still gets the (failed) last result and the
    /// launcher-specific reason is logged loudly, so the gate goes red with an accurate diagnosis
    /// rather than a misleading one about the binding under test.
    /// </summary>
    static LaunchResult LaunchUntilAppRuns(Func<LaunchResult> deployAndLaunch, string gateLabel)
    {
        LaunchResult result = null!;
        for (var attempt = 1; attempt <= LaunchInfraMaxAttempts; attempt++)
        {
            result = deployAndLaunch();
            if (!LaunchDiagnostics.LauncherNeverStartedApp(result))
                return result;

            Log.Warning(
                "{Gate}: the launcher aborted before the app started (attempt {Attempt}/{Max}) — no app output was " +
                "produced, so this run carries no verdict about the binding. Launcher output:\n{Output}",
                gateLabel, attempt, LaunchInfraMaxAttempts, result.Output);

            if (attempt < LaunchInfraMaxAttempts)
                Thread.Sleep(LaunchDiagnostics.SettleDelayAfterAbort(attempt));
        }

        Log.Error(
            "{Gate}: the launcher never started the app in {Max} attempts. This is a deploy/launch failure, NOT " +
            "evidence about the binding — nothing ever evaluated the ObjC type. Check the device/simulator state " +
            "(connected, unlocked, developer mode, booted) and the app's code signature before suspecting the generator.",
            gateLabel, LaunchInfraMaxAttempts);
        return result;
    }

    void WriteXcframeworkPlist(string outputPath, string moduleName, string sliceId, ApplePlatform platform)
    {
        var variantXml = platform.SimulatorPlistVariant != null
            ? $@"
            <key>SupportedPlatformVariant</key>
            <string>{platform.SimulatorPlistVariant}</string>"
            : "";

        var content = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN"
                "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>AvailableLibraries</key>
                <array>
                    <dict>
                        <key>LibraryIdentifier</key>
                        <string>{sliceId}</string>
                        <key>LibraryPath</key>
                        <string>{moduleName}.framework</string>
                        <key>SupportedArchitectures</key>
                        <array>
                            <string>{platform.SliceArchitecture}</string>
                        </array>
                        <key>SupportedPlatform</key>
                        <string>{platform.SupportedPlatform}</string>{variantXml}
                    </dict>
                </array>
                <key>CFBundlePackageType</key>
                <string>XFWK</string>
                <key>XCFrameworkFormatVersion</key>
                <string>1.0</string>
            </dict>
            </plist>
            """;
        File.WriteAllText(outputPath, content);
    }

    static void CleanupWrapperBuild(string cleanedDir)
    {
        if (Directory.Exists(cleanedDir))
            Directory.Delete(cleanedDir, recursive: true);
    }
}
