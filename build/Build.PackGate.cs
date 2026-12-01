// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Build.PackGate.cs — nupkg packaging regression gate
//
// Packs Runtime + Sdk + Apple supplement at a throwaway version, consumes them
// in a tiny Apple-framework fixture, packs the fixture, and asserts every
// embedded xcframework slice carries an Info.plist. Catches regressions in
// `_ConfigureSwiftBindingPack` (Sdk.targets) AND in
// `_CompileAppleFrameworkSecondWrapperSlice` — the latter guards against
// Issue 1 (device slice missing Info.plist causes iOS device-install failures
// with MICreateCFBundleEnforcingInfoPlistSize).
//
// Complements the existing `nuke validate` CheckSwiftWrapper gate, which checks
// the intermediate xcframework but not the produced nupkg.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
using Nuke.Common;
using Nuke.Common.IO;
using Nuke.Common.Tooling;
using Nuke.Common.Tools.DotNet;
using Serilog;
using static Nuke.Common.Tools.DotNet.DotNetTasks;

partial class Build
{
    const string PackGateVersion = "0.0.0-packgate";
    // Apple supplement version must have an integer leading major — the generator
    // parses it via ParseAppleVersionMajor and rejects leading '0'. Pin it to the
    // live Apple train so --apple-version stays semantically correct while the
    // -packgate suffix keeps the scratch nupkg from colliding with a shipped one.
    const string PackGateAppleVersion = "26.2.0-packgate";
    const string PackGateFixtureFramework = "TipKit";

    // Tiny custom Swift artifact compiled at gate time for the end-to-end
    // consumer step. Single public top-level function returning a
    // deterministic string. Kept macOS-only because the consumer runs on
    // the host machine — no sim, no codesign, no app launch ceremony.
    const string PackGateHelloPackModule = "HelloPack";
    const string PackGateHelloPackTarget = "arm64-apple-macos12.0";
    const string PackGateHelloPackModuleSuffix = "arm64-apple-macos";
    const string PackGateHelloPackMinOs = "12.0";
    const string PackGateHelloPackPlistPlatform = "MacOSX";
    // Single-TFM projects: the version suffix (e.g. -macos26.2) breaks the
    // SDK's `_SwiftBindingPlatform` detection in single-TFM mode (Sdk.props
    // evaluates before the project body's TargetFramework is set, so the
    // Contains check sees an empty value). Multi-TFM projects work because
    // each inner build pre-sets TargetFramework. The SDK template uses the
    // unsuffixed form for the same reason; we mirror it here. The framework follows the lane's
    // .NET major (ToolchainTargets): a .NET 11 user builds a net11.0 app, and the .NET 11
    // workload's net10.0 Apple packs require Xcode 26.0, so a net10.0 app cannot build there.
    string PackGateConsumerTfm => LaneTargets.ConsumerTfm("macos");
    const string PackGateConsumerExpected = "Hello, PackGate from Swift!";

    AbsolutePath PackGateScratch => RootDirectory / "artifacts" / "pack-gate";
    AbsolutePath PackGateHelloPackSource =>
        RootDirectory / "build" / "PackGate" / "HelloPack" / "HelloPack.swift";

    Target PackGate => _ => _
        .DependsOn(Compile)
        .After(ValidateBlastRadius)
        .Executes(() =>
        {
            var scratch = PackGateScratch;
            if (Directory.Exists(scratch)) scratch.DeleteDirectory();
            var nupkgDir = scratch / "packages";
            var fixtureDir = scratch / "fixture";
            var fixtureOut = scratch / "fixture-output";
            nupkgDir.CreateDirectory();
            fixtureDir.CreateDirectory();
            fixtureOut.CreateDirectory();

            Log.Information("=== PackGate: packing fixture at {Version} ===", PackGateVersion);

            // Hard-fail guard parity with Pack: the SDK ships SwiftInterfaceParser; if it's
            // missing the gate would silently certify a packaging shape that doesn't actually
            // ship the host binary. Run `nuke compile` on a Darwin host with the Swift toolchain.
            var stagedBinary = SwiftInterfaceParserStagingDir / "SwiftInterfaceParser";
            if (!File.Exists(stagedBinary))
            {
                throw new System.InvalidOperationException(
                    $"PackGate: expected SwiftInterfaceParser binary at '{stagedBinary}' but it is missing. " +
                    "Run `nuke compile` on a macOS host with the Swift toolchain installed " +
                    "(Xcode or the Command Line Tools) before exercising the pack gate.");
            }
            // Parity with Pack: refuse to certify a single-arch artifact through the gate.
            AssertUniversal2(stagedBinary);

            using var scope = new VersionScope(PackGateVersion, RootDirectory, PackGateAppleVersion);

            // 1. Publish generator to src/Swift.Bindings.Sdk/tools/net10.0/any/ so
            // the SDK's tools/**/* pack glob picks it up.
            Log.Information("  [1/5] Publishing generator");
            DotNetPublish(s => scope.Apply(s
                .SetProject(SourceDir / "Swift.Bindings" / "src" / "Swift.Bindings.csproj")
                .SetConfiguration("Release")
                .SetOutput(SourceDir / "Swift.Bindings.Sdk" / "tools" / DotNetTfm / "any")
                .EnableNoLogo()
                .SetVerbosity(DotNetVerbosity.quiet)));

            // 2. Pack the three core packages at the throwaway version.
            Log.Information("  [2/5] Packing Runtime + Sdk + Apple");

            // Issue #40 early tripwire: this gate packs the on-disk SBApple.xcframework directly
            // (it does not call RunBuildAppleSupplementXcframework), so assert its layout is Windows
            // MAX_PATH-safe here too. The check budgets a fixed assumed version, so the throwaway
            // PackGateAppleVersion cannot false-fail it.
            AssertAppleXcframeworkWindowsPathSafe(AppleSupplementXcframeworkDir, AppleSupplementModuleName);

            foreach (var csproj in new[]
            {
                SourceDir / "Swift.Runtime" / "src" / "Swift.Runtime.csproj",
                SourceDir / "Swift.Bindings.Sdk" / "Swift.Bindings.Sdk.csproj",
                SourceDir / "Swift.Bindings.Apple" / "Swift.Bindings.Apple.csproj",
            })
            {
                DotNetPack(s => scope.Apply(s
                    .SetProject(csproj)
                    .SetConfiguration("Release")
                    .SetOutputDirectory(nupkgDir)
                    .EnableNoLogo()
                    .SetVerbosity(DotNetVerbosity.quiet)));
            }

            // 2b. Assert the Apple supplement nuspec declares Runtime as a floor-only range
            // (bare X.Y.Z or [X.Y.Z,) — NuGet normalizes the bracketed form to bare in the
            // emitted nuspec). NuGet's _GetProjectReferenceVersions ignores
            // <Version>/<VersionOverride> on ProjectReference items, so the supplement csproj
            // has to override the resolved _ProjectReferencesWithVersions item — easy to
            // break, silent failure mode (the packed dep ends up pinned to the wrong floor
            // or — if a future change reintroduces a bounded ceiling — re-imposes the
            // no-op repack the floor-only form was designed to eliminate). This catches it
            // the moment the nuspec is produced.
            AssertSupplementBoundsRuntimeRange(nupkgDir, PackGateVersion, PackGateAppleVersion);

            // 2c. Assert the Runtime nupkg ships ILLink.Descriptors.xml adjacent to
            // SwiftBindings.Runtime.targets in buildTransitive/. The targets file references
            // the descriptor via $(MSBuildThisFileDirectory)ILLink.Descriptors.xml; if the
            // descriptor isn't packed alongside it, every NativeAOT consumer's IlcArg
            // resolves to a non-existent path and ILC silently strips ValueTuple ctors and
            // core Swift.Runtime types that the embedded descriptor (ILLink-only) was
            // pinning. Catches a packaging-contract regression at pack time, before
            // downstream consumers crash at runtime.
            AssertRuntimeBuildTransitiveLayout(nupkgDir, PackGateVersion);
            AssertRuntimeNativePackage(nupkgDir / $"SwiftBindings.Runtime.{PackGateVersion}.nupkg");

            // 2d. Same NativeAOT descriptor-delivery contract for the Apple supplement (Defect J).
            // Before the fix the supplement embedded the descriptor but never rooted it on the
            // consumer — the Foundation.Data / Measurement`1 wrappers were trim-inert. This asserts
            // the descriptor ships loose in buildTransitive/, names the SwiftBindings.Apple assembly,
            // is rooted by the packed targets under PublishAot, and is embedded in every TFM dll.
            AssertAppleBuildTransitiveLayout(nupkgDir, PackGateAppleVersion);

            // 3. Clear NuGet caches for SwiftBindings.* so the throwaway-version packages
            // aren't shadowed by a stale entry from a previous pack-gate run.
            Log.Information("  [3/5] Clearing NuGet cache");
            ProcessTasks.StartProcess("dotnet", "nuget locals http-cache --clear", logOutput: false)
                .AssertWaitForExit();
            var nugetCacheDir = (AbsolutePath)(Environment.GetEnvironmentVariable("NUGET_PACKAGES")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".nuget", "packages"));
            foreach (var (pkg, ver) in new[]
            {
                ("swiftbindings.runtime", PackGateVersion),
                ("swiftbindings.sdk", PackGateVersion),
                ("swiftbindings.apple", PackGateAppleVersion),
            })
            {
                var pkgDir = nugetCacheDir / pkg / ver;
                if (Directory.Exists(pkgDir)) pkgDir.DeleteDirectory();
            }

            // 3b. Verify SwiftBindings.Runtime's buildTransitive .targets actually injects
            // the ILC descriptor under PublishAot=true. Step 2c proves the file is in the
            // package; this proves the MSBuild conditional fires and points at it. Together
            // they cover the full packaging contract: the file ships AND the targets wire it
            // up. Behavioral end-to-end (ILC actually honoring the descriptor) is covered by
            // RuntimeTestsApp on device (`nuke binding-tests --device`), which references
            // the same descriptor source file.
            AssertRuntimeAotDescriptorInjection(PackGateScratch, nupkgDir, PackGateVersion);

            // 4. Write fixture + NuGet.config, then pack the fixture.
            Log.Information("  [4/5] Packing fixture ({Fw})", PackGateFixtureFramework);
            WritePackGateFixture(fixtureDir, nupkgDir);
            DotNetPack(s => s
                .SetProject(fixtureDir / "PackGateFixture.csproj")
                .SetConfiguration("Release")
                .SetOutputDirectory(fixtureOut)
                .EnableNoLogo()
                .SetVerbosity(DotNetVerbosity.quiet));

            // 5. Unzip and assert the full expected xcframework / slice / Info.plist set.
            //    Enumerating from the file tree and asserting only on what is present would
            //    pass silently if a regression dropped the wrapper xcframework for a TFM, or
            //    a whole slice — so instead check every expected path explicitly.
            Log.Information("  [5/5] Verifying packed xcframework layout");
            var nupkgPath = Directory.GetFiles(fixtureOut, "*.nupkg").FirstOrDefault()
                ?? throw new Exception("PackGate produced no nupkg");
            var extractDir = fixtureOut / "extract";
            if (Directory.Exists(extractDir)) extractDir.DeleteDirectory();
            ZipFile.ExtractToDirectory(nupkgPath, extractDir);

            var wrapperModule = $"{PackGateFixtureFramework}SwiftBindings";
            var failures = new List<string>();
            var verifiedSlices = 0;

            // Binding natives live under native/<tfm>/, one per lib/<tfm>/ copy; a runtimes/
            // tree is the retired RID-keyed layout and fails the gate.
            if (PackedRuntimesDirViolation(extractDir) is { } runtimesViolation)
                failures.Add(runtimesViolation);

            var expectedSliceCount = 0;
            foreach (var (platform, sliceIds) in ExpectedXcframeworkLayout)
            {
                var tfms = PackedLibTfms(extractDir, platform);
                if (tfms.Count == 0)
                {
                    failures.Add($"no lib/<tfm>/ for platform {platform}, so no native/<tfm>/ to verify — the fixture targets {platform}");
                    expectedSliceCount += sliceIds.Length;
                    continue;
                }

                // A platform may ship several copies (one per lib/<tfm>/); each carries its own wrapper.
                foreach (var tfm in tfms)
                {
                    expectedSliceCount += sliceIds.Length;
                    var native = PackedNativeRelative(tfm);
                    var xcfw = PackedNativeDir(extractDir, tfm) / $"{wrapperModule}.xcframework";
                    if (!Directory.Exists(xcfw))
                    {
                        failures.Add($"missing xcframework: {native}{wrapperModule}.xcframework/");
                        continue;
                    }
                    if (!File.Exists(xcfw / "Info.plist"))
                        failures.Add($"missing xcframework Info.plist: {native}{wrapperModule}.xcframework/Info.plist");

                    foreach (var sliceId in sliceIds)
                    {
                        var slice = xcfw / sliceId;
                        if (!Directory.Exists(slice))
                        {
                            failures.Add($"missing slice: {native}{wrapperModule}.xcframework/{sliceId}/");
                            continue;
                        }
                        var fwDir = slice / $"{wrapperModule}.framework";
                        if (!Directory.Exists(fwDir))
                        {
                            failures.Add($"missing .framework: {native}{wrapperModule}.xcframework/{sliceId}/{wrapperModule}.framework/");
                            continue;
                        }
                        if (!File.Exists(fwDir / wrapperModule))
                            failures.Add($"missing binary: {native}{wrapperModule}.xcframework/{sliceId}/{wrapperModule}.framework/{wrapperModule}");
                        if (!File.Exists(fwDir / "Info.plist"))
                        {
                            failures.Add($"missing Info.plist: {native}{wrapperModule}.xcframework/{sliceId}/{wrapperModule}.framework/Info.plist");
                            continue;
                        }
                        verifiedSlices++;
                    }
                }
            }


            if (failures.Count > 0)
            {
                Log.Error("PackGate FAILED — {Count} missing entr(ies) in {Nupkg}:",
                    failures.Count, Path.GetFileName(nupkgPath));
                foreach (var f in failures)
                    Log.Error("  {Path}", f);
                Assert.Fail($"PackGate: {failures.Count} expected xcframework entr(ies) missing in {nupkgPath}");
            }

            if (verifiedSlices != expectedSliceCount)
            {
                Assert.Fail($"PackGate: verified {verifiedSlices} slice(s), expected {expectedSliceCount} in {nupkgPath}");
            }

            Log.Information("PackGate OK — verified {Slices} slice(s) across {Platforms} platform(s) in {Nupkg}, no runtimes/ tree",
                verifiedSlices, ExpectedXcframeworkLayout.Length, Path.GetFileName(nupkgPath));

            // 5b. Bridge macOS-exclusion gate (MT158). TipKit has SwiftUI views, so the
            //     Apple-framework-direct pack produces a <Module>Bridge.xcframework per
            //     TFM. The SwiftUI bridge is UIKit-only: its native-macOS slice is an
            //     empty Mach-O. Shipping it under the osx RID and referencing it from
            //     the native-macOS consumer .targets makes the consumer fail with
            //     Xamarin MT158 (missing/empty Mach-O). The wrapper-slice block above
            //     never inspects the bridge, which is exactly how MT158 shipped. This
            //     leg asserts the bridge is excluded on native macOS but kept on the
            //     UIKit RIDs (iOS / tvOS / Mac Catalyst).
            VerifyBridgeMacOSExclusion(extractDir, $"{PackGateFixtureFramework}Bridge");

            // 5c. P/Invoke resolution. Every assertion above states an expectation someone wrote
            //     down by hand — this one is derived from the shipped IL, so it covers natives
            //     nobody thought to write an expectation for. It reflects each P/Invoke library
            //     name out of lib/**/*.dll and requires the package or the OS to supply it. The
            //     negative control immediately after removes a native from a scratch copy and
            //     requires the analysis to go red, so a predicate that silently stopped resolving
            //     anything cannot pass as a clean run.
            VerifyPackagePInvokesResolve(extractDir, PackGateFixtureFramework);
            VerifyPInvokeGateDetectsMissingNative(extractDir, scratch, PackGateFixtureFramework);

            // 6-8. Source xcframework slicing assertions. Packs a second fixture
            //    that references a real multi-platform source xcframework
            //    and asserts the per-copy slice subset is exact — no extras
            //    (regression where slicing silently stops working would otherwise
            //    ship full content under every native/<tfm>/), no missing required slice.
            //    Skipped when the source xcframework isn't available on disk; CI is expected to run
            //    `nuke fetch` beforehand if it wires PackGate in. The consumer-run
            //    end-to-end gate (step 9 below) is independent of the source xcframework and runs
            //    either way — don't `return` from this branch.
            var nukeSource = LibrariesDir / "Nuke" / "Nuke.xcframework";
            if (!Directory.Exists(nukeSource))
            {
                Log.Warning("PackGate: skipping source-xcfw slicing checks (run `nuke fetch` first to populate {Path})", nukeSource);
            }
            else
            {
                Log.Information("=== PackGate (source-xcfw): packing source xcframework fixture ===");
                var sourceFixtureDir = scratch / "source-fixture";
                var sourceFixtureOut = scratch / "source-fixture-output";
                sourceFixtureDir.CreateDirectory();
                sourceFixtureOut.CreateDirectory();
                WritePackGateSourceFixture(sourceFixtureDir, nupkgDir, nukeSource);
                DotNetPack(s => s
                    .SetProject(sourceFixtureDir / "PackGateSourceFixture.csproj")
                    .SetConfiguration("Release")
                    .SetOutputDirectory(sourceFixtureOut)
                    .EnableNoLogo()
                    .SetVerbosity(DotNetVerbosity.quiet));

                var sourceNupkgPath = Directory.GetFiles(sourceFixtureOut, "*.nupkg").FirstOrDefault()
                    ?? throw new Exception("PackGate source-xcfw produced no nupkg");
                var sourceExtractDir = sourceFixtureOut / "extract";
                if (Directory.Exists(sourceExtractDir)) sourceExtractDir.DeleteDirectory();
                ZipFile.ExtractToDirectory(sourceNupkgPath, sourceExtractDir);

                // A source-xcframework pack ships both the source and its wrapper, so no
                // static-carrier exemption applies: a dropped source here is a real failure.
                VerifyPackagePInvokesResolve(sourceExtractDir, "source-xcfw");

                var sourceFailures = new List<string>();
                var verifiedSourceSlices = VerifyPackedSourceXcframeworkSlices(
                    sourceExtractDir, "Nuke", missingDetail: null, sourceFailures);

                if (sourceFailures.Count > 0)
                {
                    Log.Error("PackGate (source-xcfw) FAILED — {Count} mismatch(es) in {Nupkg}:",
                        sourceFailures.Count, Path.GetFileName(sourceNupkgPath));
                    foreach (var f in sourceFailures)
                        Log.Error("  {Detail}", f);
                    Assert.Fail($"PackGate (source-xcfw): {sourceFailures.Count} per-copy slice mismatch(es) in {sourceNupkgPath}");
                }

                Log.Information("PackGate (source-xcfw) OK — verified {Slices} slice(s) across {Platforms} platform(s) in {Nupkg}",
                    verifiedSourceSlices, ExpectedSourceXcframeworkLayout.Length, Path.GetFileName(sourceNupkgPath));

                // 7. Filtered-slice NU5123 sanity. The slice-set assertion above already
                //    guarantees no filtered slice (watchos, maccatalyst) is in the
                //    nupkg's native/<tfm>/ trees. Defense-in-depth: walk the extract dir and
                //    fail if any path mentions a filtered slice id, in case a future
                //    layout change accidentally smuggles them in via a different path.
                //    Long-path NU5123 from KEPT slices' swiftinterfaces is a separate
                //    concern (zip toggle TBD per design doc); not asserted here.
                var stalePaths = Directory.EnumerateFiles(sourceExtractDir, "*", SearchOption.AllDirectories)
                    .Where(p => p.Contains("watchos", StringComparison.OrdinalIgnoreCase)
                             || p.Contains("maccatalyst", StringComparison.OrdinalIgnoreCase))
                    .Select(p => Path.GetRelativePath(sourceExtractDir, p))
                    .ToList();
                if (stalePaths.Count > 0)
                    Assert.Fail($"PackGate: {stalePaths.Count} filtered-slice path(s) leaked into nupkg: {string.Join("; ", stalePaths.Take(5))}");

                // 8. Consumer restore + package-shape smoke. A tiny iOS-targeting library
                //    project PackageReferences PackGateSourceFixture.ImagePipeline, restores it,
                //    and builds without -r. This proves the sliced nupkg's manifest is
                //    well-formed and restorable, but does NOT exercise per-RID native
                //    asset selection — _ExpandNativeReferences (which picks the actual
                //    slice for ios-arm64 vs iossimulator-arm64) is driven by an app
                //    publish/build with a RuntimeIdentifier, not by a plain library
                //    build. True per-RID resolution coverage would require an iOS app
                //    consumer published with each RID; deferred as a followup since the
                //    exact-set slice assertions (step 6) + filtered-slice walk (step 7)
                //    already verify the on-disk layout the consumer would resolve from.
                Log.Information("=== PackGate (source-xcfw): consumer restore + package-shape smoke ===");
                var consumerDir = scratch / "source-consumer";
                consumerDir.CreateDirectory();
                WritePackGateSourceConsumer(consumerDir, nupkgDir, sourceFixtureOut);

                // Clear NuGet cache for the fixture nupkg so a stale entry from a
                // prior run doesn't shadow the freshly-packed copy.
                var consumerCacheDir = nugetCacheDir / "packgatesourcefixture.imagepipeline";
                if (Directory.Exists(consumerCacheDir)) consumerCacheDir.DeleteDirectory();

                DotNetRestore(s => s
                    .SetProjectFile(consumerDir / "Consumer.csproj")
                    .SetVerbosity(DotNetVerbosity.quiet));

                DotNetBuild(s => s
                    .SetProjectFile(consumerDir / "Consumer.csproj")
                    .SetConfiguration("Release")
                    .EnableNoRestore()
                    .EnableNoLogo()
                    .SetVerbosity(DotNetVerbosity.quiet));

                Log.Information("PackGate (consumer) OK — restore + library build succeeded against sliced nupkg");

                // 8b. Auto-discovery pack regression gate (issue #39). The
                //    source-xcfw fixture above pins the framework path via an
                //    explicit <SwiftFramework Include="..."> item — it does NOT
                //    exercise the auto-discovery code path (_DiscoverSwiftFrameworks
                //    scanning the project dir for *.xcframework). Issue #39 was
                //    caused by _ConfigureSwiftBindingPack getting skipped in the
                //    NuGet inner-pack subgraph because the target's Condition
                //    referenced @(SwiftFramework) which was empty before discovery
                //    could fire there. Result: managed-only nupkg, no
                //    native content, DllNotFoundException at
                //    consumer runtime. This fixture copies the source xcframework
                //    physically into the project dir, declares NO <SwiftFramework>
                //    item, and asserts the per-copy native content is still
                //    produced — the exact shape consumers get from
                //    `dotnet new swift-binding` + a present xcframework.
                Log.Information("=== PackGate (auto-discover): packing source xcframework fixture without explicit <SwiftFramework> ===");
                var autoFixtureDir = scratch / "autodiscover-fixture";
                var autoFixtureOut = scratch / "autodiscover-fixture-output";
                autoFixtureDir.CreateDirectory();
                autoFixtureOut.CreateDirectory();
                WritePackGateAutoDiscoverFixture(autoFixtureDir, nupkgDir, nukeSource);
                DotNetPack(s => s
                    .SetProject(autoFixtureDir / "PackGateAutoDiscoverFixture.csproj")
                    .SetConfiguration("Release")
                    .SetOutputDirectory(autoFixtureOut)
                    .EnableNoLogo()
                    .SetVerbosity(DotNetVerbosity.quiet));

                var autoNupkgPath = Directory.GetFiles(autoFixtureOut, "*.nupkg").FirstOrDefault()
                    ?? throw new Exception("PackGate auto-discover produced no nupkg");
                var autoExtractDir = autoFixtureOut / "extract";
                if (Directory.Exists(autoExtractDir)) autoExtractDir.DeleteDirectory();
                ZipFile.ExtractToDirectory(autoNupkgPath, autoExtractDir);

                VerifyPackagePInvokesResolve(autoExtractDir, "auto-discover");

                var autoFailures = new List<string>();
                var verifiedAutoSlices = VerifyPackedSourceXcframeworkSlices(
                    autoExtractDir, "Nuke",
                    missingDetail: "auto-discovery did not propagate to the pack target (issue #39 regression)",
                    autoFailures);

                // Wrapper xcframework presence proves the full pipeline ran
                // (generator + wrapper compile + wrapper pack), not just discovery.
                // Without this leg a future regression where discovery succeeds but
                // wrapper pack silently no-ops would still ship a broken nupkg.
                // Asserting on every packed copy rather than a single one keeps coverage
                // matched to the source xcframework slice set. (A platform with no
                // lib/<tfm>/ copy at all was already reported by the slice check above.)
                foreach (var (platform, _) in ExpectedSourceXcframeworkLayout)
                {
                    foreach (var tfm in PackedLibTfms(autoExtractDir, platform))
                    {
                        var wrapperXcfw = PackedNativeDir(autoExtractDir, tfm) / "NukeSwiftBindings.xcframework";
                        if (!Directory.Exists(wrapperXcfw))
                            autoFailures.Add($"missing wrapper xcframework: {PackedNativeRelative(tfm)}NukeSwiftBindings.xcframework/");
                    }
                }

                // buildTransitive content: the consuming project picks up the
                // module database via this path. Without it cross-module type
                // resolution silently breaks on downstream bindings.
                var buildTransitive = autoExtractDir / "buildTransitive";
                if (!Directory.Exists(buildTransitive) ||
                    !Directory.EnumerateFiles(buildTransitive, "NukeDatabase.xml", SearchOption.AllDirectories).Any())
                {
                    autoFailures.Add("missing buildTransitive/<tfm>/NukeDatabase.xml — auto-discovery did not stage the module database");
                }

                if (autoFailures.Count > 0)
                {
                    Log.Error("PackGate (auto-discover) FAILED — {Count} missing entr(ies) in {Nupkg}:",
                        autoFailures.Count, Path.GetFileName(autoNupkgPath));
                    foreach (var f in autoFailures)
                        Log.Error("  {Detail}", f);
                    Assert.Fail($"PackGate (auto-discover): {autoFailures.Count} missing entr(ies) in {autoNupkgPath} (issue #39 regression gate)");
                }

                Log.Information("PackGate (auto-discover) OK — verified {Slices} source slice(s) + wrapper xcframework + module database (issue #39)",
                    verifiedAutoSlices);
            }

            // 9. End-to-end consumer run. Compiles a tiny custom Swift framework,
            //    scaffolds a fresh bindings library + console-app pair against the
            //    just-packed nupkgs, builds the app, launches it, and asserts the
            //    Swift round-trip string appears in stdout. This is the only gate
            //    today that exercises the full shipping pipeline (pack -> SDK ->
            //    template-shaped consumer -> generator -> runtime -> Swift call ->
            //    return value back to managed code) — every prior step has stopped
            //    at "the binding compiles."
            //
            //    macOS-only on purpose: we run the binary on the host machine
            //    instead of paying for a sim launch. The unique value here is
            //    "the pipeline glues together," which is platform-agnostic;
            //    iOS-sim/device runtime coverage already lives in `nuke
            //    binding-tests --sim --device`.
            Log.Information("=== PackGate (consumer-run): building HelloPack xcframework ===");
            var consumerRunRoot = scratch / "consumer-run";
            consumerRunRoot.CreateDirectory();
            var helloPackXcfw = BuildPackGateHelloPackXcframework(consumerRunRoot);

            var bindingsDir = consumerRunRoot / "bindings";
            var appDir = consumerRunRoot / "app";
            bindingsDir.CreateDirectory();
            appDir.CreateDirectory();
            WritePackGateConsumerNuGetConfig(consumerRunRoot, nupkgDir);
            WritePackGateConsumerLib(bindingsDir, helloPackXcfw);
            WritePackGateConsumerApp(appDir, bindingsDir);

            Log.Information("=== PackGate (consumer-run): building app ===");
            DotNetBuild(s => s
                .SetProjectFile(appDir / "PackGateApp.csproj")
                .SetConfiguration("Release")
                .EnableNoLogo()
                .SetVerbosity(DotNetVerbosity.quiet));

            var appExe = appDir / "bin" / "Release" / PackGateConsumerTfm / "osx-arm64" /
                "PackGateApp.app" / "Contents" / "MacOS" / "PackGateApp";
            if (!File.Exists(appExe))
                Assert.Fail($"PackGate (consumer-run): consumer app binary not produced at {appExe}");

            Log.Information("=== PackGate (consumer-run): launching consumer ===");
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = appExe,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = appDir,
            };
            using var consumerProc = System.Diagnostics.Process.Start(psi)
                ?? throw new Exception($"Failed to launch consumer at {appExe}");
            var consumerStdout = consumerProc.StandardOutput.ReadToEnd();
            var consumerStderr = consumerProc.StandardError.ReadToEnd();
            consumerProc.WaitForExit();

            if (consumerProc.ExitCode != 0)
                Assert.Fail(
                    $"PackGate (consumer-run): consumer exited with code {consumerProc.ExitCode}.\n" +
                    $"stdout:\n{consumerStdout}\nstderr:\n{consumerStderr}");
            if (!consumerStdout.Contains(PackGateConsumerExpected, StringComparison.Ordinal))
                Assert.Fail(
                    $"PackGate (consumer-run): expected '{PackGateConsumerExpected}' in stdout but got:\n" +
                    $"stdout:\n{consumerStdout}\nstderr:\n{consumerStderr}");

            Log.Information("PackGate (consumer-run) OK — Swift round-trip string returned to managed code");

            // 10. Mixed-framework (ObjC + Swift) pack→consume legs. Purpose-built
            //     static + dynamic mixed xcframeworks exercise the companion
            //     auto-pack (Phase E), the single-PackageReference transitive ObjC
            //     type (Phase F), and — for the static source — the Gap 2
            //     single-registration guarantee end-to-end (pack drops the source,
            //     wrapper is sole carrier, consumer launches with no duplicate-class
            //     warning). See Build.PackGate.MixedFixture.cs.
            RunPackGateMixedLegs(scratch, nupkgDir);
            validationPromotion?.Record("PackGate");
        });

    // Expected nupkg layout for the 4-TFM TipKit fixture. Keyed by platform; the gate
    // checks native/<tfm>/ for every lib/<tfm>/ of that platform. Kept as a data-driven expected
    // set so a future regression that drops a whole xcframework or slice fails
    // the gate explicitly rather than silently.
    //
    // The iOS/tvOS simulator wrapper slices are universal (arm64 + x86_64): the
    // Apple-framework-direct pack folds an x86_64 simulator arch in so Intel /
    // Rosetta sim consumers (iossimulator-x64, tvossimulator-x64) resolve the
    // wrapper. A slice dir is named by the arch set it carries (by xcodebuild when
    // the SDK assembles the wrapper, by the generator in the same form when a
    // lowering-receipt run compiles every slice itself), so the simulator slice
    // ids are the fat `{platform}-arm64_x86_64-simulator` form the Apple packages ship,
    // matching ExpectedSourceXcframeworkLayout below. Device slices stay arm64-
    // only (no x86_64 device target); macOS / Mac Catalyst wrapper slices remain
    // arm64-only in the Apple-direct path.
    static readonly KeyValuePair<string, string[]>[] ExpectedXcframeworkLayout =
    [
        new("ios",          new[] { "ios-arm64",          "ios-arm64_x86_64-simulator" }),
        new("tvos",         new[] { "tvos-arm64",         "tvos-arm64_x86_64-simulator" }),
        new("macos",        new[] { "macos-arm64" }),
        new("maccatalyst",  new[] { "ios-arm64-maccatalyst" }),
    ];

    // Expected per-platform source-xcframework slice layout for the source-xcfw
    // fixture, checked under native/<tfm>/ of every lib/<tfm>/ copy of the platform.
    // Asserted as an EXACT set (no extras, no missing) — a regression
    // where slicing silently stops working would otherwise quietly ship every
    // slice under every copy and the gate would still pass. Slice ids are the
    // upstream source xcframework's actual on-disk identifiers (e.g. fat
    // `arm64_x86_64-simulator` form, not the workload's normalized names).
    // The source xcframework ships no maccatalyst slice, so Catalyst is absent from the
    // fixture's TFM list — TipKit fixture above already covers maccatalyst.
    static readonly KeyValuePair<string, string[]>[] ExpectedSourceXcframeworkLayout =
    [
        new("ios",    new[] { "ios-arm64", "ios-arm64_x86_64-simulator" }),
        new("tvos",   new[] { "tvos-arm64", "tvos-arm64_x86_64-simulator" }),
        new("macos",  new[] { "macos-arm64_x86_64" }),
    ];

    // Checks the source xcframework <module>.xcframework under native/<tfm>/ of every
    // lib/<tfm>/ copy of each platform in ExpectedSourceXcframeworkLayout, as an EXACT slice
    // set. A platform with no copy, a missing xcframework or a slice mismatch is a failure.
    // Returns the number of slices verified.
    static int VerifyPackedSourceXcframeworkSlices(
        AbsolutePath extractDir, string module, string? missingDetail, List<string> failures)
    {
        var verified = 0;
        foreach (var (platform, expectedSlices) in ExpectedSourceXcframeworkLayout)
        {
            var tfms = PackedLibTfms(extractDir, platform);
            if (tfms.Count == 0)
            {
                failures.Add($"no lib/<tfm>/ copy for platform {platform}, so no native/<tfm>/{module}.xcframework/ to verify");
                continue;
            }
            var expected = expectedSlices.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            foreach (var tfm in tfms)
            {
                var native = PackedNativeRelative(tfm);
                var xcfw = PackedNativeDir(extractDir, tfm) / $"{module}.xcframework";
                if (!Directory.Exists(xcfw))
                {
                    failures.Add($"missing source xcframework: {native}{module}.xcframework/"
                                 + (missingDetail == null ? string.Empty : $" — {missingDetail}"));
                    continue;
                }
                var actualSlices = Directory.EnumerateDirectories(xcfw)
                    .Select(Path.GetFileName).OfType<string>()
                    .OrderBy(x => x, StringComparer.Ordinal).ToArray();
                if (!actualSlices.SequenceEqual(expected))
                {
                    failures.Add(
                        $"{native}{module}.xcframework/ slice mismatch — " +
                        $"expected [{string.Join(", ", expected)}], got [{string.Join(", ", actualSlices)}]");
                    continue;
                }
                verified += actualSlices.Length;
            }
        }
        if (PackedRuntimesDirViolation(extractDir) is { } runtimesViolation)
            failures.Add(runtimesViolation);
        return verified;
    }

    // MT158 regression gate. Given the extracted TipKit fixture nupkg and the bridge
    // module name (e.g. "TipKitBridge"), assert the UIKit-only SwiftUI bridge is
    // excluded on native macOS but preserved on the UIKit platforms:
    //   (a) no macOS copy (native/<net*-macos*>/) ships a bridge xcframework (pack item
    //       gated on the macos platform identifier), so a native-macOS consumer cannot restore an empty
    //       Mach-O slice;
    //   (b) every UIKit copy DOES ship the bridge (the gate must not over-reach
    //       and drop the bridge where it is valid); and
    //   (c) every emitted consumer .targets that references the bridge carries the
    //       '$(TargetPlatformIdentifier)' != 'macos' exclusion on that reference, so a
    //       native-macOS consumer never NativeReferences it (the Condition is
    //       evaluated in the consumer build, where the platform identifier is macos in
    //       whatever case the consumer spelled its TFM).
    // The exclusion token cannot appear on the wrapper reference, so finding it tied
    // to the bridge xcframework path is an exact check, not a proximity heuristic.
    static void VerifyBridgeMacOSExclusion(AbsolutePath extractDir, string bridgeModule)
    {
        var failures = new List<string>();

        // (a) no native-macOS copy may carry the empty UIKit-only bridge slice. The fixture
        //     targets macOS, so a package with no macOS copy would make this vacuous: fail it.
        var macosTfms = PackedLibTfms(extractDir, "macos");
        if (macosTfms.Count == 0)
            failures.Add("no lib/<net*-macos*>/ copy in the package — the macOS bridge exclusion cannot be checked.");
        foreach (var tfm in macosTfms)
        {
            if (Directory.Exists(PackedNativeDir(extractDir, tfm) / $"{bridgeModule}.xcframework"))
                failures.Add(
                    $"native-macOS bridge slice was packed (MT158 hazard): " +
                    $"{PackedNativeRelative(tfm)}{bridgeModule}.xcframework/ — the bridge pack " +
                    $"item must be gated on '$(TargetPlatformIdentifier)' != 'macos'.");
        }

        // (b) the bridge must still ship in EVERY UIKit copy — guards against the gate
        //     over-reaching and stripping the bridge where SwiftUI views work. The
        //     fixture spans all three UIKit platforms, so the bridge must be present in
        //     every lib/<tfm>/ copy of each; asserting the exact set (not "at least one")
        //     catches a regression that drops the bridge from a single UIKit copy.
        var uikitBridgePlatforms = new[] { "ios", "tvos", "maccatalyst" };
        var shippedCopies = new List<string>();
        var missingCopies = new List<string>();
        foreach (var platform in uikitBridgePlatforms)
        {
            var tfms = PackedLibTfms(extractDir, platform);
            if (tfms.Count == 0)
                missingCopies.Add($"{platform} (no lib/<tfm>/ copy)");
            foreach (var tfm in tfms)
            {
                if (Directory.Exists(PackedNativeDir(extractDir, tfm) / $"{bridgeModule}.xcframework"))
                    shippedCopies.Add(tfm);
                else
                    missingCopies.Add(tfm);
            }
        }
        if (missingCopies.Count > 0)
            failures.Add(
                $"bridge xcframework {bridgeModule}.xcframework missing in UIKit cop(ies) " +
                $"[{string.Join(", ", missingCopies)}] — the native-macOS exclusion over-reached " +
                $"(expected the bridge under native/<tfm>/ of every {string.Join(", ", uikitBridgePlatforms)} copy).");

        // (c) every consumer .targets that references the bridge must gate that
        //     reference on the macos platform identifier.
        var buildTransitive = extractDir / "buildTransitive";
        var bridgeRefMarker = $"{bridgeModule}.xcframework";
        var gatedBridgeRef = $"{bridgeModule}.xcframework') AND '$(TargetPlatformIdentifier)' != 'macos'";
        var targetsFiles = Directory.Exists(buildTransitive)
            ? Directory.EnumerateFiles(buildTransitive, "*.targets", SearchOption.AllDirectories).ToList()
            : new List<string>();
        var bridgeReferencingTargets = targetsFiles
            .Where(f => File.ReadAllText(f).Contains(bridgeRefMarker, StringComparison.Ordinal))
            .ToList();
        if (bridgeReferencingTargets.Count == 0)
            failures.Add(
                "no emitted consumer .targets referenced the bridge xcframework — expected the " +
                "synthesized NativeReference fragment to be present for UIKit consumers.");
        foreach (var f in bridgeReferencingTargets)
        {
            if (!File.ReadAllText(f).Contains(gatedBridgeRef, StringComparison.Ordinal))
                failures.Add(
                    $"{Path.GetRelativePath(extractDir, f)} references {bridgeModule}.xcframework " +
                    $"without the native-macOS exclusion on that reference (MT158 hazard).");
        }

        if (failures.Count > 0)
        {
            Log.Error("PackGate (bridge-macos-gate) FAILED — {Count} MT158-gate failure(s):", failures.Count);
            foreach (var x in failures) Log.Error("  {Detail}", x);
            Assert.Fail($"PackGate (bridge-macos-gate): {failures.Count} MT158-gate failure(s): {string.Join("; ", failures)}");
        }

        Log.Information(
            "PackGate (bridge-macos-gate) OK — macOS cop(ies) [{Macos}] ship no bridge slice; bridge present in [{Copies}]; " +
            "{Count} consumer .targets gate the bridge ref on the macos platform identifier",
            string.Join(", ", macosTfms), string.Join(", ", shippedCopies), bridgeReferencingTargets.Count);
    }

    /// <summary>The lane's Apple-framework copy TFMs for <paramref name="suffixes"/> (<see cref="ToolchainTargets.AppleFrameworkCopyTfm"/>).</summary>
    static string AppleFrameworkFixtureTfms(params string[] suffixes)
    {
        var lane = ToolchainTargets.FromEnvironment(RootDirectory / "build" / "toolchains");
        return string.Join(";", suffixes.Select(lane.AppleFrameworkCopyTfm));
    }

    static void WritePackGateFixture(AbsolutePath fixtureDir, AbsolutePath nupkgDir)
    {
        // The fixture's purpose is to exercise the nupkg-emission pipeline and assert
        // xcframework slice contents — generated-code warning hygiene is outside scope.
        // Release-mode CS0649/CS0114/CA1416 would otherwise fail the gate on generated
        // vtable fields, Handle overrides, and availability surface that downstream
        // consumer projects already suppress via their own NoWarn / TreatWarningsAsErrors
        // settings.
        var csproj = $"""
            <Project Sdk="SwiftBindings.Sdk/{PackGateVersion}">
              <PropertyGroup>
                <!-- The copy this lane's toolchain produces (26.0 on Xcode 26, the SDK's
                     version on Xcode 27): an Apple-framework copy labelled below its SDK is
                     refused at pack (SWIFTBIND137). Exercise device + simulator slices on
                     iOS/tvOS and the single-slice macOS/MacCatalyst paths. -->
                <TargetFrameworks>{AppleFrameworkFixtureTfms("ios", "tvos", "maccatalyst", "macos")}</TargetFrameworks>
                <PackageId>PackGateFixture.{PackGateFixtureFramework}</PackageId>
                <PackageVersion>{PackGateVersion}</PackageVersion>
                <IsPackable>true</IsPackable>
                <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
                <NoWarn>$(NoWarn);CS0649;CS0114;CA1416</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <SwiftAppleFrameworkTarget Include="{PackGateFixtureFramework}" />
              </ItemGroup>
            </Project>
            """;
        File.WriteAllText(fixtureDir / "PackGateFixture.csproj", csproj);

        var nugetConfig = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="pack-gate-local" value="{nupkgDir}" />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="pack-gate-local">
                  <package pattern="SwiftBindings.*" />
                </packageSource>
                <packageSource key="nuget.org">
                  <package pattern="*" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """;
        File.WriteAllText(fixtureDir / "NuGet.config", nugetConfig);
    }

    static void WritePackGateSourceConsumer(AbsolutePath consumerDir, AbsolutePath nupkgDir, AbsolutePath fixtureNupkgDir)
    {
        // Tiny iOS library that PackageReferences the freshly-packed source-xcfw
        // fixture. No type usage — the build itself is the smoke. Library build
        // without -r exercises restore + manifest shape only; per-RID native asset
        // selection (_ExpandNativeReferences picking ios-arm64 vs iossimulator-arm64)
        // would require an iOS app consumer published with each RID. See step 8
        // commentary in the PackGate target for the deferred-followup rationale.
        var csproj = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0-ios26.0</TargetFramework>
                <Nullable>enable</Nullable>
                <IsPackable>false</IsPackable>
                <NoWarn>$(NoWarn);CA1416</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="PackGateSourceFixture.ImagePipeline" Version="{PackGateVersion}" />
              </ItemGroup>
            </Project>
            """;
        File.WriteAllText(consumerDir / "Consumer.csproj", csproj);
        File.WriteAllText(consumerDir / "Class1.cs", "public class Class1 { }\n");

        var nugetConfig = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="pack-gate-local" value="{nupkgDir}" />
                <add key="pack-gate-fixture" value="{fixtureNupkgDir}" />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="pack-gate-local">
                  <package pattern="SwiftBindings.*" />
                </packageSource>
                <packageSource key="pack-gate-fixture">
                  <package pattern="PackGateSourceFixture.*" />
                </packageSource>
                <packageSource key="nuget.org">
                  <package pattern="*" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """;
        File.WriteAllText(consumerDir / "NuGet.config", nugetConfig);
    }

    static void WritePackGateSourceFixture(AbsolutePath fixtureDir, AbsolutePath nupkgDir, AbsolutePath sourceXcfwPath)
    {
        // 3 TFMs — the source xcframework ships ios + tvos + macos slices (no maccatalyst). The
        // TipKit fixture above already exercises the maccatalyst RID; this fixture
        // is single-purpose for source-xcfw slicing assertions across the RIDs the
        // source actually supports. Explicit <SwiftFramework Include> pins the
        // path at MSBuild evaluation time — auto-discovery is NOT exercised here
        // (that path lives in WritePackGateAutoDiscoverFixture below, which is the
        // gate for issue #39's auto-discovery-pack regression).
        var csproj = $"""
            <Project Sdk="SwiftBindings.Sdk/{PackGateVersion}">
              <PropertyGroup>
                <TargetFrameworks>net10.0-ios26.0;net10.0-tvos26.0;net10.0-macos26.0</TargetFrameworks>
                <PackageId>PackGateSourceFixture.ImagePipeline</PackageId>
                <PackageVersion>{PackGateVersion}</PackageVersion>
                <IsPackable>true</IsPackable>
                <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
                <NoWarn>$(NoWarn);CS0649;CS0114;CA1416;CS8604</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <SwiftFramework Include="{sourceXcfwPath}" />
              </ItemGroup>
            </Project>
            """;
        File.WriteAllText(fixtureDir / "PackGateSourceFixture.csproj", csproj);

        var nugetConfig = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="pack-gate-local" value="{nupkgDir}" />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="pack-gate-local">
                  <package pattern="SwiftBindings.*" />
                </packageSource>
                <packageSource key="nuget.org">
                  <package pattern="*" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """;
        File.WriteAllText(fixtureDir / "NuGet.config", nugetConfig);
    }

    static void WritePackGateAutoDiscoverFixture(AbsolutePath fixtureDir, AbsolutePath nupkgDir, AbsolutePath sourceXcfwPath)
    {
        // Physically copy the source xcframework INTO the fixture directory.
        // The csproj declares NO <SwiftFramework Include="..."> item, so the SDK
        // must rely on _DiscoverSwiftFrameworks (which scans the project dir for
        // *.xcframework) to populate @(SwiftFramework). This is the exact shape
        // a consumer gets from `dotnet new swift-binding` followed by dropping
        // a vendor-supplied xcframework next to the csproj.
        //
        // Issue #39: _ConfigureSwiftBindingPack had a target-level Condition on
        // @(SwiftFramework) which evaluated empty in the NuGet inner-pack
        // subgraph (_GetTfmSpecificContentForPackage's $(TargetsForTfmSpecificContentInPackage)
        // chain doesn't include _ComputeSwiftFingerprint, the BeforeTargets hook
        // for discovery). With the Condition false MSBuild skipped the entire
        // target body AND its DependsOnTargets chain, so the nupkg shipped
        // managed-only and consumers hit DllNotFoundException at runtime. The
        // fix (Sdk.targets:2217) tightens the target Condition to stable
        // properties only and lists _DiscoverSwiftFrameworks in
        // DependsOnTargets so discovery runs before the body's per-item
        // Conditions evaluate.
        var copiedXcfw = fixtureDir / sourceXcfwPath.Name;
        if (Directory.Exists(copiedXcfw)) copiedXcfw.DeleteDirectory();
        sourceXcfwPath.Copy(copiedXcfw);

        var csproj = $"""
            <Project Sdk="SwiftBindings.Sdk/{PackGateVersion}">
              <PropertyGroup>
                <TargetFrameworks>net10.0-ios26.0;net10.0-tvos26.0;net10.0-macos26.0</TargetFrameworks>
                <PackageId>PackGateAutoDiscoverFixture.ImagePipeline</PackageId>
                <PackageVersion>{PackGateVersion}</PackageVersion>
                <IsPackable>true</IsPackable>
                <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
                <NoWarn>$(NoWarn);CS0649;CS0114;CA1416;CS8604</NoWarn>
              </PropertyGroup>
              <!-- Deliberately NO <SwiftFramework> item: this fixture exercises
                   the auto-discovery code path. The SDK's _DiscoverSwiftFrameworks
                   target must find the physically-copied source xcframework in the
                   project directory and propagate it into the pack pipeline. -->
            </Project>
            """;
        File.WriteAllText(fixtureDir / "PackGateAutoDiscoverFixture.csproj", csproj);

        var nugetConfig = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="pack-gate-local" value="{nupkgDir}" />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="pack-gate-local">
                  <package pattern="SwiftBindings.*" />
                </packageSource>
                <packageSource key="nuget.org">
                  <package pattern="*" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """;
        File.WriteAllText(fixtureDir / "NuGet.config", nugetConfig);
    }

    // Compile build/PackGate/HelloPack/HelloPack.swift into a macOS-only
    // single-slice xcframework under <consumerRunRoot>/swift/. Reuses the
    // existing CompileModuleSlice + XcodeBuild pipeline that BindingTests
    // already drives, just without the device slice and dependency module.
    AbsolutePath BuildPackGateHelloPackXcframework(AbsolutePath consumerRunRoot)
    {
        var swiftBuildDir = consumerRunRoot / "swift";
        if (Directory.Exists(swiftBuildDir)) swiftBuildDir.DeleteDirectory();
        var sliceDir = swiftBuildDir / "macos-arm64";
        sliceDir.CreateDirectory();
        var frameworkDir = sliceDir / $"{PackGateHelloPackModule}.framework";

        var sdkPath = XcRun.GetSdkPath("macosx");
        CompileModuleSlice(
            moduleName: PackGateHelloPackModule,
            target: PackGateHelloPackTarget,
            sdkPath: sdkPath,
            moduleSuffix: PackGateHelloPackModuleSuffix,
            minOs: PackGateHelloPackMinOs,
            plistPlatform: PackGateHelloPackPlistPlatform,
            frameworkDir: frameworkDir,
            sourceFiles: new[] { PackGateHelloPackSource.ToString() },
            frameworkSearchPaths: null,
            swiftDefines: null);

        var xcframeworkPath = swiftBuildDir / $"{PackGateHelloPackModule}.xcframework";
        if (Directory.Exists(xcframeworkPath)) xcframeworkPath.DeleteDirectory();
        XcodeBuild.ExecuteCreateXcframework(new CreateXcframeworkSettings()
            .AddFrameworkPath(frameworkDir)
            .SetOutputPath(xcframeworkPath));
        return xcframeworkPath;
    }

    static void WritePackGateConsumerNuGetConfig(AbsolutePath consumerRoot, AbsolutePath nupkgDir)
    {
        // Single NuGet.config at the consumer-run root — both the bindings
        // library and the app csproj cascade into it via the standard NuGet
        // discovery walk, so neither child project needs its own copy.
        var nugetConfig = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="pack-gate-local" value="{nupkgDir}" />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="pack-gate-local">
                  <package pattern="SwiftBindings.*" />
                </packageSource>
                <packageSource key="nuget.org">
                  <package pattern="*" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """;
        File.WriteAllText(consumerRoot / "NuGet.config", nugetConfig);
    }

    void WritePackGateConsumerLib(AbsolutePath bindingsDir, AbsolutePath helloPackXcfw)
    {
        // SwiftFramework points at the freshly-built HelloPack.xcframework.
        // The SDK auto-injects the wrapper xcframework into consuming projects
        // via GetNativeManifest, so the app csproj only needs ProjectReference.
        var csproj = $"""
            <Project Sdk="SwiftBindings.Sdk/{PackGateVersion}">
              <PropertyGroup>
                <TargetFramework>{PackGateConsumerTfm}</TargetFramework>
                <Nullable>enable</Nullable>
                <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
                <NoWarn>$(NoWarn);CS0649;CS0114;CA1416</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <SwiftFramework Include="{helloPackXcfw}" />
              </ItemGroup>
            </Project>
            """;
        File.WriteAllText(bindingsDir / "PackGateBindings.csproj", csproj);
    }

    void WritePackGateConsumerApp(AbsolutePath appDir, AbsolutePath bindingsDir)
    {
        // Plain <lane framework>-macos console app. RuntimeIdentifier=osx-arm64 so the
        // .app bundle has a single arch matching the wrapper xcframework slice
        // (which we built arm64-only). EnableCodeSigning=false matches the
        // RuntimeTestsApp.Mac pattern — there's nothing here that needs to be
        // distributable.
        var csproj = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>{PackGateConsumerTfm}</TargetFramework>
                <RuntimeIdentifier>osx-arm64</RuntimeIdentifier>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <SupportedOSPlatformVersion>14.0</SupportedOSPlatformVersion>
                <ApplicationId>com.swiftbindings.packgate</ApplicationId>
                <NoWarn>$(NoWarn);CA1416</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="{bindingsDir / "PackGateBindings.csproj"}" />
              </ItemGroup>
            </Project>
            """;
        File.WriteAllText(appDir / "PackGateApp.csproj", csproj);

        var program = """
            // Copyright (c) 2026 Justin Wojciechowski.
            // Licensed under the MIT License.
            var greeting = global::HelloPack.Functions.PackGateGreet("PackGate");
            Console.WriteLine(greeting);
            """;
        File.WriteAllText(appDir / "Program.cs", program);
    }

    // Opens the just-packed Apple supplement nupkg, reads its nuspec, and asserts every
    // Apple TFM group carries exactly one SwiftBindings.Runtime dependency declared as a
    // floor-only range against the runtime version. The supplement is always brokered by
    // SwiftBindings.Sdk (whose own bounded Runtime PackageReference is the actual
    // compatibility contract), so the supplement's outbound declaration only needs a floor
    // — a single shipped supplement nupkg then rides forward across Runtime/SDK minor bumps.
    // The packed nuspec is the only place this is observable: unit tests can pin the csproj
    // override target, but the actual NuGet pack pipeline is what produces the dep
    // declaration, so we verify the output.
    //
    // Accepted version forms (both are semantically the same floor-only NuGet range):
    //   - bare "X.Y.Z"      — NuGet's normalized output when the input is "[X.Y.Z,)";
    //                          NuGet treats unbracketed nuspec dep version as MinVersion-only.
    //   - "[X.Y.Z,)"        — the same range with the brackets retained.
    // Anything else is a regression — a bounded upper (e.g. "[X.Y.Z,X.(Y+1).0)") would
    // re-impose the no-op repack the floor-only form was designed to eliminate, an
    // exclusive-floor "(X.Y.Z,)" would skip the floor itself, and a different floor would
    // mean the override is stamping the wrong version.
    static void AssertSupplementBoundsRuntimeRange(
        AbsolutePath nupkgDir, string runtimeVersion, string appleVersion)
    {
        // Mirrors the four <TargetFrameworks> entries in Swift.Bindings.Apple.csproj. NuGet
        // emits one <group> per TFM with a normalized OS-version suffix (e.g. "26.0"); we
        // match by prefix to stay decoupled from whichever Apple TFM the host SDK pins.
        string[] expectedTfmPrefixes =
        {
            "net10.0-ios",
            "net10.0-maccatalyst",
            "net10.0-macos",
            "net10.0-tvos",
        };

        var supplementPath = nupkgDir / $"SwiftBindings.Apple.{appleVersion}.nupkg";
        if (!File.Exists(supplementPath))
            Assert.Fail($"PackGate: expected supplement nupkg at {supplementPath}, but it was not produced.");

        using var archive = ZipFile.OpenRead(supplementPath);
        var nuspecEntry = archive.Entries.FirstOrDefault(e =>
            e.FullName.Equals("SwiftBindings.Apple.nuspec", StringComparison.OrdinalIgnoreCase))
            ?? throw new Exception($"PackGate: SwiftBindings.Apple.nuspec missing from {supplementPath}");
        using var reader = new StreamReader(nuspecEntry.Open());
        var nuspec = reader.ReadToEnd();

        var doc = System.Xml.Linq.XDocument.Parse(nuspec);
        var ns = doc.Root!.GetDefaultNamespace();

        // Both accepted forms collapse to the same whitespace-stripped string when compared
        // against either canonical: bare "X.Y.Z" or "[X.Y.Z,)". NuGet may also insert a
        // space after the comma during serialization, so "[X.Y.Z, )" is the bracketed form
        // too.
        var bareFloor = runtimeVersion;
        var bracketedFloor = BindingsGeneration.RuntimeVersionRange.BuildMinimumOnly(runtimeVersion);
        var acceptedNormalized = new HashSet<string>(StringComparer.Ordinal)
        {
            StripWhitespace(bareFloor),
            StripWhitespace(bracketedFloor),
        };

        var groups = doc.Descendants(ns + "group").ToList();
        var seenPrefixes = new HashSet<string>();
        foreach (var group in groups)
        {
            var tfm = (string?)group.Attribute("targetFramework") ?? "";
            var matchedPrefix = expectedTfmPrefixes.FirstOrDefault(p =>
                tfm.StartsWith(p, StringComparison.OrdinalIgnoreCase));
            if (matchedPrefix is null)
            {
                Assert.Fail(
                    $"PackGate: supplement nuspec has unexpected <group targetFramework=\"{tfm}\">. " +
                    $"Expected one of: {string.Join(", ", expectedTfmPrefixes)}. Path: {supplementPath}");
                return; // Assert.Fail throws — annotate for nullable analysis.
            }
            seenPrefixes.Add(matchedPrefix);

            var deps = group.Elements(ns + "dependency")
                .Where(d => (string?)d.Attribute("id") == "SwiftBindings.Runtime")
                .ToList();
            if (deps.Count != 1)
            {
                Assert.Fail(
                    $"PackGate: supplement nuspec group '{tfm}' has {deps.Count} " +
                    $"SwiftBindings.Runtime entries, expected exactly 1. Path: {supplementPath}");
            }

            var version = (string?)deps[0].Attribute("version") ?? "";
            if (!acceptedNormalized.Contains(StripWhitespace(version)))
            {
                Assert.Fail(
                    $"PackGate: supplement nuspec group '{tfm}' declares Runtime as '{version}', " +
                    $"expected the floor-only form — either bare '{bareFloor}' or '{bracketedFloor}'. " +
                    $"A bounded ceiling, an exclusive floor, or a different floor version means " +
                    $"the override target is stamping the wrong range (or NuGet's normalization " +
                    $"has changed in a way that broke the floor-only intent). Path: {supplementPath}");
            }
        }

        var missing = expectedTfmPrefixes.Where(p => !seenPrefixes.Contains(p)).ToList();
        if (missing.Count > 0)
        {
            Assert.Fail(
                $"PackGate: supplement nuspec is missing dependency groups for TFM(s): " +
                $"{string.Join(", ", missing)}. Path: {supplementPath}");
        }

        Log.Information("  Apple supplement nuspec: Runtime dep is floor-only at '{Floor}' across {Count} TFM group(s)",
            bareFloor, groups.Count);

        static string StripWhitespace(string s) =>
            new string(s.Where(c => !char.IsWhiteSpace(c)).ToArray());
    }

    // Static layout assertion: SwiftBindings.Runtime.{ver}.nupkg must contain BOTH
    // buildTransitive/SwiftBindings.Runtime.targets AND buildTransitive/ILLink.Descriptors.xml.
    // The targets file resolves the descriptor via $(MSBuildThisFileDirectory)ILLink.Descriptors.xml,
    // so the two must ship adjacent in buildTransitive/. A regression that drops the descriptor
    // from the pack manifest would silently produce IlcArgs pointing at non-existent files —
    // ILC would either error obscurely or, worse, succeed-with-warning while stripping the
    // pinned types. Caught at pack time before downstream consumers see the failure.
    static void AssertRuntimeBuildTransitiveLayout(AbsolutePath nupkgDir, string runtimeVersion)
    {
        var runtimePath = nupkgDir / $"SwiftBindings.Runtime.{runtimeVersion}.nupkg";
        if (!File.Exists(runtimePath))
            Assert.Fail($"PackGate: expected runtime nupkg at {runtimePath}, but it was not produced.");

        using var archive = ZipFile.OpenRead(runtimePath);
        string[] requiredEntries =
        {
            "buildTransitive/SwiftBindings.Runtime.targets",
            "buildTransitive/ILLink.Descriptors.xml",
        };
        var missing = requiredEntries
            .Where(e => !archive.Entries.Any(entry => string.Equals(entry.FullName, e, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (missing.Count > 0)
        {
            Assert.Fail(
                $"PackGate: SwiftBindings.Runtime.{runtimeVersion}.nupkg is missing required " +
                $"buildTransitive entr(ies): {string.Join(", ", missing)}. " +
                $"The NativeAOT descriptor wiring depends on both files being adjacent in " +
                $"buildTransitive/ — without ILLink.Descriptors.xml on disk the IlcArg " +
                $"--descriptor: path resolves to a non-existent file. Path: {runtimePath}");
        }

        // Assembly-name-match invariant (Defect J second root cause): a descriptor whose
        // <assembly fullname> does not equal the .NET assembly the preserved types compile
        // into is INERT — ILC roots nothing and silently strips everything the descriptor
        // claims to pin, while pack + restore stay green. Parse the packed descriptor and
        // assert it names the Runtime assembly.
        AssertDescriptorNamesAssembly(
            archive, "buildTransitive/ILLink.Descriptors.xml", "Swift.Runtime",
            $"SwiftBindings.Runtime.{runtimeVersion}.nupkg");

        // Embedded-resource leg of the contract: the IL trimmer (ILLink) auto-discovers
        // descriptors embedded as ManifestResource on referenced assemblies. Trimmed-but-
        // not-AOT consumers (PublishTrimmed=true on a library, or any IsTrimmable=true
        // assembly) rely on this path — buildTransitive/ wiring is ILC-only. Without this
        // assertion, removing <EmbeddedResource Include="ILLink.Descriptors.xml"> from
        // Swift.Runtime.csproj would silently strip ValueTuple ctors on those consumers
        // while the buildTransitive/ILC path kept passing. Check every TFM-specific
        // Swift.Runtime.dll: Apple consumers receive the lib/net10.0-ios26.0 (or similar)
        // assembly, not the plain net10.0 one, so a regression scoped to a single TFM
        // would slip past a check on the first DLL only.
        var dllEntries = archive.Entries
            .Where(e =>
                e.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) &&
                e.FullName.EndsWith("/Swift.Runtime.dll", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (dllEntries.Count == 0)
        {
            Assert.Fail(
                $"PackGate: SwiftBindings.Runtime.{runtimeVersion}.nupkg contains no " +
                $"lib/<tfm>/Swift.Runtime.dll entry — cannot verify the embedded ILLink.Descriptors.xml " +
                $"manifest resource. Path: {runtimePath}");
        }

        var missingResource = new List<string>();
        foreach (var dllEntry in dllEntries)
        {
            using var dllStream = dllEntry.Open();
            using var ms = new MemoryStream();
            dllStream.CopyTo(ms);
            ms.Position = 0;
            using var peReader = new PEReader(ms);
            var mdReader = peReader.GetMetadataReader();
            var hasDescriptor = mdReader.ManifestResources
                .Select(h => mdReader.GetString(mdReader.GetManifestResource(h).Name))
                .Contains("ILLink.Descriptors.xml");
            if (!hasDescriptor)
                missingResource.Add(dllEntry.FullName);
        }

        if (missingResource.Count > 0)
        {
            Assert.Fail(
                $"PackGate: the following Swift.Runtime.dll entries inside " +
                $"SwiftBindings.Runtime.{runtimeVersion}.nupkg are missing the embedded " +
                $"'ILLink.Descriptors.xml' manifest resource: {string.Join(", ", missingResource)}. " +
                $"The IL trimmer auto-discovers this descriptor via ManifestResource on referenced " +
                $"assemblies — without it, trimmed (non-AOT) consumers silently strip ValueTuple " +
                $"ctors and core Swift.Runtime types. Apple consumers receive the platform-specific " +
                $"TFM (e.g. lib/net10.0-ios26.0), not lib/net10.0, so the descriptor must be embedded " +
                $"in every TFM. Restore <EmbeddedResource Include=\"ILLink.Descriptors.xml\"> in " +
                $"src/Swift.Runtime/src/Swift.Runtime.csproj.");
        }

        Log.Information("  Runtime nupkg buildTransitive layout: ILLink.Descriptors.xml + SwiftBindings.Runtime.targets present");
        Log.Information("  Runtime assembly embedded resource: ILLink.Descriptors.xml present in all {Count} TFM-specific Swift.Runtime.dll entries", dllEntries.Count);
    }

    // Parses an ILLink descriptor packed at <paramref name="descriptorEntryPath"/> inside the
    // open nupkg <paramref name="archive"/> and asserts it carries an <assembly fullname>
    // equal to <paramref name="expectedAssemblyName"/>. This is the Defect J root-cause guard:
    // a descriptor names the assembly its <type> entries live in, and ILC only roots them if
    // that name matches the real .NET assembly the types compile into. Under the SDK production
    // path the generated types compile into the *consuming project's* $(AssemblyName), so a
    // descriptor still naming "{module}.Swift.iOS" (the CLI-path assembly) would root nothing
    // — the bug pack/restore can't see. Pin the name on the shipped artifact.
    static void AssertDescriptorNamesAssembly(
        ZipArchive archive, string descriptorEntryPath, string expectedAssemblyName, string nupkgLabel)
    {
        var entry = archive.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName, descriptorEntryPath, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
            Assert.Fail($"PackGate: {nupkgLabel} is missing descriptor entry '{descriptorEntryPath}'.");

        string xml;
        using (var stream = entry!.Open())
        using (var reader = new StreamReader(stream))
            xml = reader.ReadToEnd();

        var assemblyNames = XDocument.Parse(xml)
            .Descendants("assembly")
            .Select(a => a.Attribute("fullname")?.Value)
            .Where(v => !string.IsNullOrEmpty(v))
            .ToList();

        if (!assemblyNames.Contains(expectedAssemblyName))
        {
            Assert.Fail(
                $"PackGate: the descriptor '{descriptorEntryPath}' in {nupkgLabel} does not name " +
                $"assembly '{expectedAssemblyName}' — its <assembly fullname> value(s) are " +
                $"[{string.Join(", ", assemblyNames)}]. A descriptor whose assembly name does not " +
                $"match the .NET assembly its preserved types compile into is INERT: ILC roots " +
                $"nothing and silently strips every type the descriptor claims to pin, while pack " +
                $"and restore stay green. This is the Defect J root cause — fix the --assembly-name " +
                $"passed to TrimmerDescriptorEmitter (or the package's <AssemblyName>).");
        }

        Log.Information("  Descriptor {Path} correctly names assembly '{Asm}'", descriptorEntryPath, expectedAssemblyName);
    }

    // Apple-package leg of the Defect J buildTransitive assertion (mirrors
    // AssertRuntimeBuildTransitiveLayout). SwiftBindings.Apple.{ver}.nupkg must ship
    // buildTransitive/ILLink.Descriptors.xml adjacent to buildTransitive/SwiftBindings.Apple.targets
    // (the targets roots the descriptor via $(MSBuildThisFileDirectory)ILLink.Descriptors.xml),
    // the packed descriptor must name the SwiftBindings.Apple assembly (the assembly-name-match
    // root cause), the targets must actually inject the PublishAot-gated IlcArg/TrimmerRootDescriptor,
    // and every TFM-specific SwiftBindings.Apple.dll must embed the descriptor for the IL-trimmer
    // auto-discovery path. Before this fix the Apple supplement's descriptor was inert: packed but
    // never rooted on the consumer. Unlike the binding package, Apple's buildTransitive layout is
    // flat (no per-TFM subdir) because the supplement ships one xcframework correct on every Apple TFM.
    static void AssertAppleBuildTransitiveLayout(AbsolutePath nupkgDir, string appleVersion)
    {
        var applePath = nupkgDir / $"SwiftBindings.Apple.{appleVersion}.nupkg";
        if (!File.Exists(applePath))
            Assert.Fail($"PackGate: expected Apple nupkg at {applePath}, but it was not produced.");

        using var archive = ZipFile.OpenRead(applePath);
        string[] requiredEntries =
        {
            "buildTransitive/SwiftBindings.Apple.targets",
            "buildTransitive/ILLink.Descriptors.xml",
        };
        var missing = requiredEntries
            .Where(e => !archive.Entries.Any(entry => string.Equals(entry.FullName, e, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (missing.Count > 0)
        {
            Assert.Fail(
                $"PackGate: SwiftBindings.Apple.{appleVersion}.nupkg is missing required " +
                $"buildTransitive entr(ies): {string.Join(", ", missing)}. Without " +
                $"ILLink.Descriptors.xml adjacent to SwiftBindings.Apple.targets, every NativeAOT " +
                $"consumer's IlcArg --descriptor: resolves to a non-existent file and the supplement's " +
                $"hand-rolled ISwiftObject wrappers (Foundation.Data, Measurement`1) get stripped. " +
                $"Path: {applePath}");
        }

        // Assembly-name-match invariant (Defect J second root cause).
        AssertDescriptorNamesAssembly(
            archive, "buildTransitive/ILLink.Descriptors.xml", "SwiftBindings.Apple",
            $"SwiftBindings.Apple.{appleVersion}.nupkg");

        // The targets file must actually root the descriptor under PublishAot. The Runtime path
        // proves its analogous conditional fires via a live hermetic plain-net10.0 consumer
        // (AssertRuntimeAotDescriptorInjection); the Apple package ships only Apple-TFM assets, so a
        // hermetic plain-net10.0 consumer cannot restore it (NU1202) — a live injection probe would
        // require the Apple workload + runtime-pack restore, sacrificing the hermeticity that is the
        // Runtime probe's whole design point to re-prove a byte-identical MSBuild conditional shape.
        // Assert the rooting statically on the packed targets content instead: under PublishAot=true
        // it injects both the IlcArg --descriptor and the TrimmerRootDescriptor at the loose copy.
        var targetsEntry = archive.Entries.First(e =>
            string.Equals(e.FullName, "buildTransitive/SwiftBindings.Apple.targets", StringComparison.OrdinalIgnoreCase));
        string targetsXml;
        using (var stream = targetsEntry.Open())
        using (var reader = new StreamReader(stream))
            targetsXml = reader.ReadToEnd();

        var targetsNoWs = new string(targetsXml.Where(c => !char.IsWhiteSpace(c)).ToArray());
        var injectionChecks = new (string fragment, string desc)[]
        {
            ("'$(PublishAot)'=='true'", "PublishAot gate"),
            ("Exists('$(MSBuildThisFileDirectory)ILLink.Descriptors.xml')", "Exists() guard"),
            ("<IlcArgInclude=\"--descriptor:$(MSBuildThisFileDirectory)ILLink.Descriptors.xml\"", "IlcArg --descriptor"),
            ("<TrimmerRootDescriptorInclude=\"$(MSBuildThisFileDirectory)ILLink.Descriptors.xml\"", "TrimmerRootDescriptor"),
        };
        var missingInjection = injectionChecks
            .Where(c => !targetsNoWs.Contains(new string(c.fragment.Where(ch => !char.IsWhiteSpace(ch)).ToArray())))
            .Select(c => c.desc)
            .ToList();
        if (missingInjection.Count > 0)
        {
            Assert.Fail(
                $"PackGate: SwiftBindings.Apple.targets does not wire the NativeAOT descriptor " +
                $"injection — missing: {string.Join(", ", missingInjection)}. The descriptor ships " +
                $"but is never rooted on the consumer, leaving the supplement's trim coverage inert. " +
                $"Path: {applePath}");
        }

        // Embedded-resource leg: each TFM-specific SwiftBindings.Apple.dll must carry the
        // ILLink.Descriptors.xml manifest resource for the IL-trimmer (non-AOT PublishTrimmed)
        // auto-discovery path. Apple ships four TFM assemblies (ios/maccatalyst/tvos/macos).
        var dllEntries = archive.Entries
            .Where(e =>
                e.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) &&
                e.FullName.EndsWith("/SwiftBindings.Apple.dll", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (dllEntries.Count == 0)
        {
            Assert.Fail(
                $"PackGate: SwiftBindings.Apple.{appleVersion}.nupkg contains no " +
                $"lib/<tfm>/SwiftBindings.Apple.dll entry — cannot verify the embedded " +
                $"ILLink.Descriptors.xml manifest resource. Path: {applePath}");
        }

        var missingResource = new List<string>();
        foreach (var dllEntry in dllEntries)
        {
            using var dllStream = dllEntry.Open();
            using var ms = new MemoryStream();
            dllStream.CopyTo(ms);
            ms.Position = 0;
            using var peReader = new PEReader(ms);
            var mdReader = peReader.GetMetadataReader();
            var hasDescriptor = mdReader.ManifestResources
                .Select(h => mdReader.GetString(mdReader.GetManifestResource(h).Name))
                .Contains("ILLink.Descriptors.xml");
            if (!hasDescriptor)
                missingResource.Add(dllEntry.FullName);
        }

        if (missingResource.Count > 0)
        {
            Assert.Fail(
                $"PackGate: the following SwiftBindings.Apple.dll entries inside " +
                $"SwiftBindings.Apple.{appleVersion}.nupkg are missing the embedded " +
                $"'ILLink.Descriptors.xml' manifest resource: {string.Join(", ", missingResource)}. " +
                $"Restore <EmbeddedResource Include=\"ILLink.Descriptors.xml\"> in " +
                $"src/Swift.Bindings.Apple/Swift.Bindings.Apple.csproj.");
        }

        Log.Information("  Apple nupkg buildTransitive layout: ILLink.Descriptors.xml + SwiftBindings.Apple.targets present, descriptor injection wired");
        Log.Information("  Apple assembly embedded resource: ILLink.Descriptors.xml present in all {Count} TFM-specific SwiftBindings.Apple.dll entries", dllEntries.Count);
    }

    // Item-injection assertion: under PublishAot=true, the buildTransitive .targets must
    // inject an IlcArg containing '--descriptor:.../ILLink.Descriptors.xml' AND a matching
    // TrimmerRootDescriptor item. Verified by spinning up a tiny consumer that
    // PackageReferences SwiftBindings.Runtime, then running `dotnet msbuild` against an
    // in-csproj target that prints the resolved item identities. Hermetic — no actual ILC
    // publish, no Apple workload, no codesign. The "ILC actually honors --descriptor" leg
    // of the contract is covered by RuntimeTestsApp on device (NativeAOT), which references
    // the same source descriptor file directly.
    static void AssertRuntimeAotDescriptorInjection(
        AbsolutePath scratch, AbsolutePath nupkgDir, string runtimeVersion)
    {
        var consumerDir = scratch / "aot-injection";
        if (Directory.Exists(consumerDir)) consumerDir.DeleteDirectory();
        consumerDir.CreateDirectory();

        WritePackGateConsumerNuGetConfig(consumerDir, nupkgDir);

        // Plain net10.0 (not workload TFM) keeps this hermetic — no Apple workload,
        // no codesign, no AOT runtime pack lookup. The buildTransitive .targets fire
        // during evaluation regardless of TFM, so this is sufficient to verify the
        // PublishAot conditional + item injection. The probe compiles nothing, so NuGet's audit of
        // the ILCompiler package PublishAot pulls in (an advisory against the SDK's own compiler
        // fails the restore under the repo's warnings-as-errors) is not what it tests.
        var csproj = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <PublishAot>true</PublishAot>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="SwiftBindings.Runtime" Version="{runtimeVersion}" />
              </ItemGroup>
              <Target Name="DumpInjectedItems">
                <Message Text="ILC_ARG_ITEM:%(IlcArg.Identity)" Importance="high" />
                <Message Text="TRIMMER_ROOT_ITEM:%(TrimmerRootDescriptor.Identity)" Importance="high" />
              </Target>
            </Project>
            """;
        File.WriteAllText(consumerDir / "AotInjection.csproj", csproj);

        DotNetRestore(s => s
            .SetProjectFile(consumerDir / "AotInjection.csproj")
            .SetVerbosity(DotNetVerbosity.quiet));

        var process = ProcessTasks.StartProcess(
                "dotnet",
                "msbuild AotInjection.csproj -t:DumpInjectedItems -p:PublishAot=true -nologo -v:minimal",
                workingDirectory: consumerDir, logOutput: false)
            .AssertWaitForExit();
        var output = process.Output.StdToText();

        if (process.ExitCode != 0)
        {
            Assert.Fail(
                $"PackGate (AOT injection): dotnet msbuild exited {process.ExitCode}.\n{output}");
        }

        var ilcArgLines = output.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Contains("ILC_ARG_ITEM:", StringComparison.Ordinal))
            .ToList();
        var trimmerRootLines = output.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Contains("TRIMMER_ROOT_ITEM:", StringComparison.Ordinal))
            .ToList();

        var ilcArgHasDescriptor = ilcArgLines.Any(l =>
            l.Contains("--descriptor:", StringComparison.Ordinal) &&
            l.Contains("ILLink.Descriptors.xml", StringComparison.Ordinal));
        var trimmerRootHasDescriptor = trimmerRootLines.Any(l =>
            l.Contains("ILLink.Descriptors.xml", StringComparison.Ordinal));

        if (!ilcArgHasDescriptor || !trimmerRootHasDescriptor)
        {
            Assert.Fail(
                $"PackGate (AOT injection): SwiftBindings.Runtime's buildTransitive targets is " +
                $"not injecting the descriptor under PublishAot=true. " +
                $"IlcArg with --descriptor:ILLink.Descriptors.xml present: {ilcArgHasDescriptor}. " +
                $"TrimmerRootDescriptor with ILLink.Descriptors.xml present: {trimmerRootHasDescriptor}. " +
                $"Without these, NativeAOT consumers silently strip ValueTuple constructors and " +
                $"core Swift.Runtime types — see ILLink.Descriptors.xml for the affected surface.\n" +
                $"IlcArg items found:\n  {(ilcArgLines.Count == 0 ? "(none)" : string.Join("\n  ", ilcArgLines))}\n" +
                $"TrimmerRootDescriptor items found:\n  {(trimmerRootLines.Count == 0 ? "(none)" : string.Join("\n  ", trimmerRootLines))}");
        }

        Log.Information("  Runtime AOT injection: IlcArg + TrimmerRootDescriptor wired correctly under PublishAot=true");
    }
}
