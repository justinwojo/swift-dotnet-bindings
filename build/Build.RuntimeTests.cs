// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Build.RuntimeTests.cs — per-platform runtime test execution (sim/device/macOS/catalyst/tvOS).
//
// DESIGN DECISION: Skip modes vs target dependencies
//
// Problem: --skip-regen means "don't rebuild bindings, just build app + run" (~17s).
// --skip-build means "don't even rebuild the .NET app, just install + run" (~5s).
// If the runtime test path unconditionally depended on the binding pipeline via
// Nuke's DependsOn, Nuke would always run the full pipeline before the body
// executes — the skip flags could never take effect.
//
// Solution: The consolidated BindingTests target (Build.BindingTests.cs) dispatches
// to per-platform helpers (RunSimulatorPlatform, RunDevicePlatform, RunMacOSPlatform,
// RunCatalystPlatform, RunTvOSSimulatorPlatform) which manage the pipeline imperatively:
//   - Default (no skip flags): helper calls the binding pipeline methods directly,
//     then builds the app, then runs tests.
//   - --skip-regen: skips binding pipeline, just builds app + runs tests.
//   - --skip-build: skips everything, just installs + runs.
//   - Staleness detection: if --skip-regen but Swift sources are newer than bindings,
//     refuse to run (prevents confusing stale-binding failures).

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Nuke.Common;
using Nuke.Common.IO;
using Nuke.Common.Tooling;
using Nuke.Common.Tools.DotNet;
using Serilog;
using static Nuke.Common.Tools.DotNet.DotNetTasks;

partial class Build
{
    [Parameter("Managed BindingTests target: net10.0 (default) or net11.0")]
    readonly string? BindingTestFramework;
    [Parameter(".NET 11 CoreCLR app configuration: Debug (default) or Release")]
    readonly string? BindingTestConfiguration;
    [Parameter("Run the .NET 11 physical-device app on CoreCLR instead of NativeAOT")]
    readonly bool CoreClr;
    [Parameter("Permit a .NET 11 functional run without a reviewed runtime baseline; reports UNQUALIFIED")]
    readonly bool AllowUnqualifiedRuntime;
    [Parameter("Run the RuntimeTestsApp as the ordinary Debug .NET 11 app on the CoreCLR interpreter (simulator, tvOS and device)")]
    readonly bool CoreClrInterp;

    RuntimeTestLane? runtimeLane;
    RuntimeTestLane RuntimeLane => runtimeLane ??= RuntimeTestLane.Create(BindingTestFramework,
        Environment.GetEnvironmentVariable("SWIFT_BINDINGS_MANAGED_FRAMEWORK"), BindingTestConfiguration,
        CoreClr, Device, MonoAot, CoreClrInterp);
    string BtFramework => RuntimeLane.Framework;
    string BtConfiguration => RuntimeLane.Configuration;
    AbsolutePath RuntimeAppBin(string project, bool device = false) =>
        BindingTestsDir / project / RuntimeLane.AppBinDirectory(device);

    void ValidateRuntimeLaneSelection()
    {
        _ = RuntimeLane;
        if (RuntimeLane.AuxiliaryGateRefusal(AbiGrid, GetActiveSmokeFlags().Count > 0,
                ActivityKitPushToken, CatalystX64Jit) is { } refusal)
            throw new InvalidOperationException(refusal);
        if (AllowUnqualifiedRuntime && !RuntimeLane.IsNet11)
            throw new InvalidOperationException("--allow-unqualified-runtime applies only to .NET 11 bring-up lanes.");
    }

    void AssertLiveRuntimeLane(LaunchResult result, bool device = false)
    {
        if (!RuntimeLane.IsNet11 || LaunchDiagnostics.LauncherNeverStartedApp(result))
            return;
        var banner = DeviceRuntimeFlavorGate.ExtractBanner(result.Output);
        if ((banner != null || result.Result == TestResult.Success) && !RuntimeLane.MatchesLiveIdentity(result.Output, device))
            throw new InvalidOperationException($"Wrong or missing live .NET 11 {RuntimeLane.Engine(device)} identity: {banner ?? "<none>"}.");
    }

    string RuntimeEvidenceSuffix(bool device = false) => RuntimeLane.IsNet11
        ? $"-{BtFramework}-{RuntimeLane.Engine(device)}-{RuntimeLane.BuildConfiguration(device, MonoAot)}" : "";

    /// <summary>
    /// Records a freshly built app's receipt, or, under <c>--skip-build</c>, checks the receipt of
    /// the app about to be reused. A receipt for another lane or toolchain, or none at all, refuses
    /// the reuse. A matching one also decides whether this lane's results are graded: see
    /// <see cref="ReusedAppUngraded"/>. Call it once per lane, after the bundle is final and before
    /// the lane's results are reported.
    /// </summary>
    void StampOrCheckRuntimeApp(string appPath, bool device = false, bool interpreter = false)
    {
        var lane = RuntimeAppLane(device) + (interpreter ? "+INTERPRETER" : "");
        var source = AppBuildSourceFingerprint();
        if (!SkipBuild)
        {
            reusedAppVerified = false;
            new AppBuildReceipt(lane, ToolchainFingerprint, source, AppBuildReceipt.BundleDigest(appPath),
                DateTimeOffset.UtcNow).Save(appPath);
            return;
        }
        if (!Directory.Exists(appPath))
            throw new InvalidOperationException($"--skip-build: no app at {appPath}. Build it first (drop --skip-build, or run --build-only).");
        var recorded = AppBuildReceipt.Load(appPath);
        if (AppBuildReceipt.Refusal(recorded, lane, ToolchainFingerprint) is { } refusal)
            throw new InvalidOperationException(
                $"--skip-build cannot reuse {appPath}: {refusal}. Rerun without --skip-build.");
        var stale = recorded!.StaleReason(source, () => AppBuildReceipt.BundleDigest(appPath));
        reusedAppVerified = stale == null;
        if (stale == null)
            Log.Information("--skip-build: reusing the {Lane} build of {BuiltAt:u}; its receipt matches the toolchain, source and bundle.",
                lane, recorded.BuiltAt);
        else
            Log.Warning("--skip-build: reusing {App} as a partial run because {Reason}; its results are not graded.",
                appPath, stale);
    }

    /// <summary>True when the lane that last ran <see cref="StampOrCheckRuntimeApp"/> reuses an app whose receipt proves it is the current build.</summary>
    bool reusedAppVerified;

    /// <summary>
    /// A <c>--skip-build</c> run whose app the receipt could not prove current. Its results are
    /// partial: they may describe older source, so no baseline is graded, seeded or updated from
    /// them. A verified reuse (typically the app <c>--build-only</c> just built) is graded like a
    /// fresh build.
    /// </summary>
    bool ReusedAppUngraded => SkipBuild && !reusedAppVerified;

    string RuntimeAppLane(bool device)
    {
        var lane = RuntimeLane.AppIdentity(device, MonoAot);
        // Opt-in test classes are compiled in, so an app built with them is a different test set.
        foreach (var flag in GetActiveSmokeFlags())
            lane += "+" + flag.Define;
        if (device && ActivityKitPushToken)
            lane += "+ACTIVITYKIT_PUSH_TOKEN";
        return lane;
    }

    /// <summary>
    /// Every file git would carry, tracked or new and non-ignored, except the baselines a test run
    /// may rewrite. Build products are ignored, so they never enter it.
    /// </summary>
    string AppBuildSourceFingerprint()
    {
        var files = ProcessTasks.StartProcess("git", "-c core.quotepath=off ls-files --cached --others --exclude-standard",
                workingDirectory: RootDirectory, logOutput: false).AssertZeroExitCode().Output
            .Select(line => line.Text).Where(path => !path.StartsWith("build/baselines/", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return WithdrawalProvenance.HashText(string.Join("\n", files.Select(path => path + ":" +
            (File.Exists(RootDirectory / path) ? WithdrawalProvenance.HashFile(RootDirectory / path) : "deleted"))));
    }

    [Parameter("Skip all builds, just install + run")] readonly bool SkipBuild;
    // Splits a simulator run into its two halves so CI can build before it boots a simulator: a
    // booted simulator slows builds on the hosted runners two- to three-fold.
    [Parameter("iOS and tvOS Simulator only: regenerate (unless --skip-regen), build the app and inject its frameworks, then stop. A later --skip-build run installs and runs exactly that build.")]
    readonly bool BuildOnly;
    [Parameter("Pre-booted simulator or device UDID. With --device it identifies the physical device; simulator legs then resolve their own booted simulator.")]
    readonly string? DeviceUdid;

    /// <summary>
    /// The UDID a SIMULATOR leg should pin, or null to let it resolve its own booted simulator.
    /// Every simulator-family leg routes through this instead of reading <see cref="DeviceUdid"/>
    /// directly: the parameter is shared with the physical-device leg, and when both legs run in one
    /// invocation the UDID is the device's. See <see cref="SharedUdidRouting"/>.
    /// </summary>
    string? SimulatorUdidFor(string legLabel)
    {
        if (SharedUdidRouting.BelongsToDeviceLeg(DeviceUdid, Device))
            Log.Information("{Notice}", SharedUdidRouting.DiscardNotice(legLabel, DeviceUdid!));

        return SharedUdidRouting.SimulatorUdid(DeviceUdid, Device);
    }

    // Establishes (or re-establishes) the per-test-identity floor for the platform(s) run this
    // invocation, instead of comparing against it. Used for the initial seed and to bless a
    // newly-added intentional `[Skip]`. For shared lanes this one write replaces both the count and
    // identity views. Only ever writes on a full, freshly-built, otherwise-green run — the same
    // predicate the comparison and count auto-update require.
    [Parameter("Seed/refresh runtime-identity-baseline.json from this run instead of comparing")]
    readonly bool SeedRuntimeIdentityBaseline;

    // A Debug .NET 11 seed that would lower its floor below the lane's previous Debug floor or its
    // Release sibling is refused unless the run says why; the reason is written into the entry.
    [Parameter("With --seed-runtime-identity-baseline on a Debug .NET 11 lane: why the seeded floor may be lower than the lane's previous Debug floor or its Release floor. Written into the seeded entry.")]
    readonly string? IdentityFloorJustification;

    // The single count + per-test-identity authority for shared arm64 runtime lanes. The two x64
    // lanes have no identity counterpart and retain their scalar floors in validation-baseline.json.
    // A separate file (a plain dictionary keyed by platform) lets the unit-test project
    // link-compile RuntimeIdentityBaseline and test its validation/Compare logic without dragging
    // in the whole ValidationBaseline shape.
    AbsolutePath RuntimeIdentityBaselinePath => BaselinesDir / "runtime-identity-baseline.json";

    // Platform selection for the consolidated `binding-tests` target. When none of these
    // flags are passed and --compile-only is not set, the target defaults to running the
    // iOS Simulator suite (the common developer inner loop). Multiple flags compose, so
    // `--sim --device` runs both pipelines back to back.
    [Parameter("Compile-check generated bindings only; skip app build and test execution")]
    readonly bool CompileOnly;
    [Parameter("Run in iOS Simulator (Mono JIT) — default when no platform flag is set")]
    readonly bool Sim;
    [Parameter("Run on physical iOS device (NativeAOT)")]
    readonly bool Device;
    [Parameter("Opt in to the entitlement-qualified ActivityKit usePushToken:true physical-device arm")]
    readonly bool ActivityKitPushToken;
    [Parameter("Provisioning profile name/UUID for --activitykit-push-token (or set ACTIVITYKIT_PROVISIONING_PROFILE)")]
    readonly string? ActivityKitProvisioningProfile;
    // The .NET-for-iOS DEFAULT device runtime is Mono full-AOT, not NativeAOT: a plain
    // `dotnet build -c Debug -r ios-arm64` (no PublishAot) is what a MAUI app ships unless the
    // author opts into PublishAot. That is the runtime most real consumers are on, and until this
    // flag existed no gate in this repo ran it — the device lane only ever exercised NativeAOT.
    // Composes with --device; opt-in because it is a second full device build + install + run.
    [Parameter("With --device: build the device app under Mono full-AOT (the .NET-for-iOS default) instead of NativeAOT")]
    readonly bool MonoAot;
    // Proves the launchers' hung-app capture: the app blocks forever in its first test, the launch
    // budget runs out, and the lane must fail as a timeout naming the stacks it took. Only this flag
    // passes the app argument, and only to a lane's first launch; nothing else can stall the app.
    [Parameter("Test the harness: make the app stall in its first test so the launch times out and its hung-process stacks are captured (the run fails by design; pair with --timeout and --class-filter)")]
    readonly bool HarnessStallProbe;
    const string HarnessStallArgument = "--harness-stall";
    [Parameter("Run on macOS")]
    readonly bool Macos;
    [Parameter("Run on macOS for x86_64 under Rosetta (Mono-x64 proof on Apple Silicon)")]
    readonly bool MacosX64;
    [Parameter("Run on Mac Catalyst")]
    readonly bool Catalyst;
    [Parameter("Run on Mac Catalyst for x86_64 under Rosetta (Mono-x64 proof on Apple Silicon)")]
    readonly bool CatalystX64;
    // The maccatalyst-x64 Mono JIT has four confirmed upstream crash classes
    // (upstream-issue-04). Interpreter mode (MtouchInterpreter=all) is therefore
    // the implicit default for --catalyst-x64 and gives a fully-green suite
    // (parity with osx-x64). This opt-out flag forces the JIT path back on so
    // future .NET SDK / iOS workload bumps can be re-tested for upstream-fix
    // verification — expect crashes until upstream fixes land.
    [Parameter("Force the Mono JIT on Catalyst-x64 (default is interpreter). Expect crashes — used to verify upstream JIT fixes.")]
    readonly bool CatalystX64Jit;
    bool CatalystUsesInterpreter(ApplePlatform platform) =>
        !RuntimeLane.IsNet11 && platform == ApplePlatform.MacCatalystX64 && !CatalystX64Jit;
    [Parameter("Run on tvOS Simulator")]
    readonly bool Tvos;

    // Opt-in to the StoreKit 2 Apple-framework smoke tests. Off by default so
    // the Apple-framework path never runs silently — the smoke test exercises
    // a code path that is intentionally not part of the default validation gate.
    // When enabled, the StoreKit snapshot under BindingTests/obj/StoreKit2Snapshot/
    // is regenerated (or skipped if fresh) before the app build. See
    // RegenerateStoreKit2Snapshot() below for the pipeline.
    [Parameter("Opt in to the StoreKit 2 smoke tests (regenerates BindingTests/obj/StoreKit2Snapshot/ in-tree)")]
    readonly bool EnableStoreKitSmoke;

    // Opt-in to the CryptoKit Apple-framework smoke tests. Off by default for the
    // same reason as StoreKit: the direct-mode pipeline regenerates an in-tree
    // snapshot against the active Xcode SDK and runs a hermetic, metadata-only
    // assertion chain that has no business in the default validation gate.
    [Parameter("Opt in to the CryptoKit smoke tests (regenerates BindingTests/obj/CryptoKitSnapshot/ in-tree)")]
    readonly bool EnableCryptoKitSmoke;

    // Opt-in to the WeatherKit Apple-framework smoke tests. Off by default for
    // the same reasons as StoreKit/CryptoKit. WeatherKit's smoke assertions are
    // strictly metadata-only — no WeatherService calls, no entitlement usage —
    // so the test can run in any environment where the framework dylib is
    // reachable by dyld.
    [Parameter("Opt in to the WeatherKit smoke tests (regenerates BindingTests/obj/WeatherKitSnapshot/ in-tree)")]
    readonly bool EnableWeatherKitSmoke;

    // Opt-in to the TipKit Apple-framework smoke tests. Off by default for the
    // same reasons as StoreKit/CryptoKit/WeatherKit. TipKit's smoke fixture is
    // a synthetic Swift `Tip`-conforming type guarded by `#if TIPKIT_SMOKE`,
    // exercised through an `any Tip` parameter — the real-framework pin of
    // fix #7 (PAT fallback to `object` at parameter position).
    [Parameter("Opt in to the TipKit smoke tests (regenerates BindingTests/obj/TipKitSnapshot/ in-tree)")]
    readonly bool EnableTipKitSmoke;

    // Opt-in to the MusicKit Apple-framework smoke tests. Off by default for
    // the same reasons as the other Apple-framework smokes. MusicKit's smoke
    // assertions are strictly metadata-only — no MusicCatalog network calls,
    // no MusicAuthorization.request() sheet — so the test can run in any
    // environment where the framework dylib is reachable by dyld. Pins the
    // property / per-case `@available` propagation path (fix #2) on a real
    // Tier-A framework via reflection-only assertions.
    [Parameter("Opt in to the MusicKit smoke tests (regenerates BindingTests/obj/MusicKitSnapshot/ in-tree)")]
    readonly bool EnableMusicKitSmoke;

    // Opt-in to the WorkoutKit Apple-framework smoke tests. Off by default.
    // WorkoutKit is iOS 17.0+, metadata-only assertions (no HealthKit authorization).
    [Parameter("Opt in to the WorkoutKit smoke tests (regenerates BindingTests/obj/WorkoutKitSnapshot/ in-tree)")]
    readonly bool EnableWorkoutKitSmoke;

    // Opt-in to the RoomPlan Apple-framework smoke tests. Off by default.
    // RoomPlan is iOS 17.0+, metadata-only assertions (no LiDAR/ARSession).
    [Parameter("Opt in to the RoomPlan smoke tests (regenerates BindingTests/obj/RoomPlanSnapshot/ in-tree)")]
    readonly bool EnableRoomPlanSmoke;

    // Opt-in to the ProximityReader Apple-framework smoke tests. Off by default.
    // ProximityReader is iOS 17.4+, metadata-only assertions (no NFC hardware).
    // Known bug: MobileDocumentReaderError.errorDescription is skipped.
    [Parameter("Opt in to the ProximityReader smoke tests (regenerates BindingTests/obj/ProximityReaderSnapshot/ in-tree)")]
    readonly bool EnableProximityReaderSmoke;

    // Opt-in to the LiveCommunicationKit Apple-framework smoke tests. Off by default.
    // LiveCommunicationKit requires iOS 26.0+ (SupportedOSPlatformVersion=26.0).
    // Metadata-only assertions (no VoIP/CallKit session).
    [Parameter("Opt in to the LiveCommunicationKit smoke tests (regenerates BindingTests/obj/LiveCommunicationKitSnapshot/ in-tree)")]
    readonly bool EnableLiveCommunicationKitSmoke;

    // Opt-in to the VisionKit Apple-framework smoke tests. Off by default.
    // VisionKit is the multi-document `.tbd` case: the framework re-exports the private
    // DocumentCamera framework, so its stub file carries two `--- !tapi-tbd` documents.
    // Reading only one of them loses the async-accessor and protocol-method-descriptor
    // evidence for everything in the other, which silently changes what gets emitted —
    // this smoke pins the resulting shape. Metadata-only assertions (no camera session).
    [Parameter("Opt in to the VisionKit smoke tests (regenerates BindingTests/obj/VisionKitSnapshot/ in-tree)")]
    readonly bool EnableVisionKitSmoke;

    /// <summary>
    /// A single opt-in smoke flag. <see cref="FlagName"/> is the user-visible
    /// CLI option (used in error messages and log lines); <see cref="Define"/>
    /// is the Swift / C# conditional-compilation symbol threaded through
    /// <c>swiftc -D</c>, <c>swift-frontend -D</c>, and the generated bindings'
    /// <c>#if</c> gates. Every new <c>Enable&lt;Framework&gt;Smoke</c>
    /// parameter MUST be registered in <see cref="GetActiveSmokeFlags"/> so
    /// the build-infra plumbing (SkipBuild rejection, `-D` threading through
    /// <c>CompileModuleSlice</c>, `.smoke-flags` staleness stamping) picks it
    /// up automatically.
    /// </summary>
    readonly record struct SmokeFlag(string FlagName, string Define);

    /// <summary>
    /// Collects the smoke flags the caller enabled on this invocation. This is
    /// the single registration point for every <c>Enable&lt;Framework&gt;Smoke</c>
    /// parameter — add one line here when a new smoke test lands and the rest
    /// of the build-infra plumbing picks it up for free.
    /// </summary>
    IReadOnlyList<SmokeFlag> GetActiveSmokeFlags()
    {
        var flags = new List<SmokeFlag>();
        if (EnableStoreKitSmoke)
            flags.Add(new SmokeFlag("--enable-storekit-smoke", "STOREKIT_SMOKE"));
        if (EnableCryptoKitSmoke)
            flags.Add(new SmokeFlag("--enable-cryptokit-smoke", "CRYPTOKIT_SMOKE"));
        if (EnableWeatherKitSmoke)
            flags.Add(new SmokeFlag("--enable-weatherkit-smoke", "WEATHERKIT_SMOKE"));
        if (EnableTipKitSmoke)
            flags.Add(new SmokeFlag("--enable-tipkit-smoke", "TIPKIT_SMOKE"));
        if (EnableMusicKitSmoke)
            flags.Add(new SmokeFlag("--enable-musickit-smoke", "MUSICKIT_SMOKE"));
        if (EnableWorkoutKitSmoke)
            flags.Add(new SmokeFlag("--enable-workoutkit-smoke", "WORKOUTKIT_SMOKE"));
        if (EnableRoomPlanSmoke)
            flags.Add(new SmokeFlag("--enable-roomplan-smoke", "ROOMPLAN_SMOKE"));
        if (EnableProximityReaderSmoke)
            flags.Add(new SmokeFlag("--enable-proximityreader-smoke", "PROXIMITYREADER_SMOKE"));
        if (EnableLiveCommunicationKitSmoke)
            flags.Add(new SmokeFlag("--enable-livecommunicationkit-smoke", "LIVECOMMUNICATIONKIT_SMOKE"));
        if (EnableVisionKitSmoke)
            flags.Add(new SmokeFlag("--enable-visionkit-smoke", "VISIONKIT_SMOKE"));
        // Sort by Define at the source so every downstream consumer — log
        // messages, `-D` compiler args, the `.smoke-flags` sidecar — observes
        // the same stable order. Without this the log could print
        // `STOREKIT_SMOKE, CRYPTOKIT_SMOKE` while the sidecar stores
        // `CRYPTOKIT_SMOKE\nSTOREKIT_SMOKE`, which makes "flag set drifted"
        // error messages needlessly confusing.
        return flags.OrderBy(f => f.Define, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Rejects <c>--skip-build</c> in combination with any active
    /// <c>Enable&lt;Framework&gt;Smoke</c> flag. Per-framework snapshots are
    /// regenerated and consumed as part of the app build; honoring
    /// <c>--skip-build</c> with smoke enabled would run the previous session's
    /// app bundle (pinned to whatever Swift.Runtime version built it) against
    /// the current in-tree Swift.Runtime — the stale-AOT footgun. Every new
    /// smoke flag registered in <see cref="GetActiveSmokeFlags"/> is covered
    /// automatically — callers do not need to update this guard.
    /// </summary>
    void RejectSkipBuildWithActiveSmokeFlags()
    {
        if (!SkipBuild)
            return;

        var active = GetActiveSmokeFlags();
        if (active.Count == 0)
            return;

        var names = string.Join(", ", active.Select(f => f.FlagName));
        throw new Exception(
            $"--skip-build and {names} are mutually incompatible: " +
            "per-framework smoke snapshots are regenerated and consumed as part of the app " +
            "build, so skipping the build would leave the previous app bundle pinned to " +
            "whatever Swift.Runtime version built it. That is the stale-AOT footgun " +
            "Drop --skip-build or " +
            "drop the smoke flag and rerun.");
    }

    // ------------------------------------------------------------------
    // Smoke-flag staleness sidecar
    //
    // AssertBindingsNotStale only compares Swift source mtimes against the
    // generated .cs output, so a `--skip-regen` run after the Enable*Smoke
    // flag set has changed would happily reuse a Swift xcframework that was
    // compiled with a different set of `-D FOO_SMOKE` defines — and the smoke
    // fixture would be missing from (or stuck in) the dylib. To close that
    // hole, every regen stamps the active flag set into this sidecar, and
    // AssertBindingsNotStale rejects `--skip-regen` when the current set
    // doesn't match. Loud failure, same principle as the snapshot freshness
    // fingerprint above.
    // ------------------------------------------------------------------
    const string SmokeFlagsSidecarName = ".smoke-flags";

    // Sibling of .smoke-flags — stamps the generator --platform used for the
    // last regen, so AssertBindingsNotStale can reject --skip-regen across
    // platform boundaries (e.g. running `nuke binding-tests --tvos --skip-regen`
    // after a previous iOS regen would otherwise silently reuse iOS-flavored
    // bindings).
    const string TargetPlatformSidecarName = ".target-platform";

    static string FormatSmokeFlagsForSidecar(IReadOnlyList<SmokeFlag> flags)
    {
        // Sort by Define so the stamp is insensitive to registration order in
        // GetActiveSmokeFlags — renaming or reordering entries shouldn't force
        // a regen as long as the enabled set is the same.
        return string.Join(
            "\n",
            flags.Select(f => f.Define).OrderBy(d => d, StringComparer.Ordinal));
    }

    /// <summary>
    /// Writes the active smoke-flag set to a sidecar file alongside the
    /// generated bindings. Called by every regen path (iOS, device, macOS) as
    /// the last step after bindings have been successfully regenerated. The
    /// sidecar is later consulted by <see cref="AssertBindingsNotStale"/> to
    /// detect flag-set drift under <c>--skip-regen</c>.
    /// </summary>
    void StampSmokeFlagsSidecar(AbsolutePath outputDir)
    {
        var sidecar = outputDir / SmokeFlagsSidecarName;
        outputDir.CreateDirectory();
        File.WriteAllText(sidecar, FormatSmokeFlagsForSidecar(GetActiveSmokeFlags()));
    }

    /// <summary>
    /// Writes the generator --platform used for the last regen into a sidecar
    /// alongside the generated bindings. Same loud-failure invariant as
    /// <see cref="StampSmokeFlagsSidecar"/> — just a different axis (platform
    /// instead of smoke-flag set).
    /// </summary>
    void StampTargetPlatformSidecar(AbsolutePath outputDir, ApplePlatform platform)
    {
        var sidecar = outputDir / TargetPlatformSidecarName;
        outputDir.CreateDirectory();
        File.WriteAllText(sidecar, platform.Name);
        File.WriteAllText(outputDir / ".target-framework", BtFramework);
        StampToolchainEvidence(outputDir);
    }

    // --skip-build implies --skip-regen (matches run-runtime-tests.sh line 56-59).
    bool EffectiveSkipRegen => SkipRegen || SkipBuild;

    const string RuntimeTestsBundleId = "com.swiftbindings.runtimetestsapp";

    // ------------------------------------------------------------------
    // StoreKit 2 snapshot — in-tree, first-class path.
    //
    // Lives under BindingTests/obj/StoreKit2Snapshot/ which is git-ignored
    // via the top-level `[Oo]bj/` rule, so nothing gets committed. Regenerated
    // by the `RegenerateStoreKit2Snapshot()` helper below (exposed as the
    // `nuke regenerate-storekit-snapshot` target, and called automatically
    // as a prerequisite of `binding-tests --enable-storekit-smoke`).
    //
    // Why in-tree: the previous out-of-repo path consumed the snapshot DLL via
    // a raw `<Reference HintPath=...>` pointing at /tmp/storekit2-session4,
    // which MSBuild cannot invalidate when Swift.Runtime.dll changes —
    // producing the "stale-AOT footgun" that SIGABRTs during
    // xamarin_bridge_initialize. With the snapshot in-tree, RuntimeTestsApp.csproj
    // uses a real ProjectReference + conditional Import of the generator-emitted
    // `.ProjectReference.targets`, and the whole incremental-build graph stays
    // coherent across Swift.Runtime rebuilds.
    // ------------------------------------------------------------------
    // StoreKit predates the generalized Apple-snapshot path and keeps its
    // original directory name ("StoreKit2Snapshot") because RuntimeTestsApp.csproj
    // hardcodes it. New frameworks use the canonical <Framework>Snapshot layout
    // produced by the shared RegenerateAppleFrameworkSnapshot helper below.
    AbsolutePath StoreKitSnapshotDir => BindingTestsDir / "obj" / "StoreKit2Snapshot";
    AbsolutePath StoreKitSnapshotAbiJson => StoreKitSnapshotDir / "StoreKit.abi.json";
    AbsolutePath StoreKitSnapshotCsproj => StoreKitSnapshotDir / "StoreKit.Swift.iOS.csproj";
    AbsolutePath StoreKitSnapshotProjectRefTargets =>
        StoreKitSnapshotDir / "StoreKit.Swift.iOS.ProjectReference.targets";
    AbsolutePath StoreKitTvOSSnapshotDir => BindingTestsDir / "obj" / "StoreKit2Snapshot-tvOS";

    // CryptoKit snapshot — canonical <Framework>Snapshot layout produced by the
    // generalized RegenerateAppleFrameworkSnapshot helper. No legacy path quirks
    // like StoreKit2Snapshot.
    AbsolutePath CryptoKitSnapshotDir => BindingTestsDir / "obj" / "CryptoKitSnapshot";
    AbsolutePath CryptoKitSnapshotCsproj => CryptoKitSnapshotDir / "CryptoKit.Swift.iOS.csproj";
    AbsolutePath CryptoKitSnapshotProjectRefTargets =>
        CryptoKitSnapshotDir / "CryptoKit.Swift.iOS.ProjectReference.targets";

    // WeatherKit snapshot — same canonical <Framework>Snapshot layout as CryptoKit.
    AbsolutePath WeatherKitSnapshotDir => BindingTestsDir / "obj" / "WeatherKitSnapshot";
    AbsolutePath WeatherKitSnapshotCsproj => WeatherKitSnapshotDir / "WeatherKit.Swift.iOS.csproj";
    AbsolutePath WeatherKitSnapshotProjectRefTargets =>
        WeatherKitSnapshotDir / "WeatherKit.Swift.iOS.ProjectReference.targets";

    // TipKit snapshot — same canonical <Framework>Snapshot layout as CryptoKit/WeatherKit.
    AbsolutePath TipKitSnapshotDir => BindingTestsDir / "obj" / "TipKitSnapshot";
    AbsolutePath TipKitSnapshotCsproj => TipKitSnapshotDir / "TipKit.Swift.iOS.csproj";
    AbsolutePath TipKitSnapshotProjectRefTargets =>
        TipKitSnapshotDir / "TipKit.Swift.iOS.ProjectReference.targets";

    // MusicKit snapshot — same canonical <Framework>Snapshot layout as CryptoKit/WeatherKit/TipKit.
    AbsolutePath MusicKitSnapshotDir => BindingTestsDir / "obj" / "MusicKitSnapshot";
    AbsolutePath MusicKitSnapshotCsproj => MusicKitSnapshotDir / "MusicKit.Swift.iOS.csproj";
    AbsolutePath MusicKitSnapshotProjectRefTargets =>
        MusicKitSnapshotDir / "MusicKit.Swift.iOS.ProjectReference.targets";

    // WorkoutKit snapshot — iOS 17.0+.
    AbsolutePath WorkoutKitSnapshotDir => BindingTestsDir / "obj" / "WorkoutKitSnapshot";
    AbsolutePath WorkoutKitSnapshotCsproj => WorkoutKitSnapshotDir / "WorkoutKit.Swift.iOS.csproj";
    AbsolutePath WorkoutKitSnapshotProjectRefTargets =>
        WorkoutKitSnapshotDir / "WorkoutKit.Swift.iOS.ProjectReference.targets";

    // RoomPlan snapshot — iOS 17.0+.
    AbsolutePath RoomPlanSnapshotDir => BindingTestsDir / "obj" / "RoomPlanSnapshot";
    AbsolutePath RoomPlanSnapshotCsproj => RoomPlanSnapshotDir / "RoomPlan.Swift.iOS.csproj";
    AbsolutePath RoomPlanSnapshotProjectRefTargets =>
        RoomPlanSnapshotDir / "RoomPlan.Swift.iOS.ProjectReference.targets";

    // ProximityReader snapshot — iOS 17.4+.
    AbsolutePath ProximityReaderSnapshotDir => BindingTestsDir / "obj" / "ProximityReaderSnapshot";
    AbsolutePath ProximityReaderSnapshotCsproj => ProximityReaderSnapshotDir / "ProximityReader.Swift.iOS.csproj";
    AbsolutePath ProximityReaderSnapshotProjectRefTargets =>
        ProximityReaderSnapshotDir / "ProximityReader.Swift.iOS.ProjectReference.targets";

    // LiveCommunicationKit snapshot — iOS 26.0+ (SupportedOSPlatformVersion=26.0).
    AbsolutePath LiveCommunicationKitSnapshotDir => BindingTestsDir / "obj" / "LiveCommunicationKitSnapshot";
    AbsolutePath LiveCommunicationKitSnapshotCsproj => LiveCommunicationKitSnapshotDir / "LiveCommunicationKit.Swift.iOS.csproj";
    AbsolutePath LiveCommunicationKitSnapshotProjectRefTargets =>
        LiveCommunicationKitSnapshotDir / "LiveCommunicationKit.Swift.iOS.ProjectReference.targets";

    // VisionKit snapshot — the multi-document `.tbd` framework (re-exports DocumentCamera).
    AbsolutePath VisionKitSnapshotDir => BindingTestsDir / "obj" / "VisionKitSnapshot";
    AbsolutePath VisionKitSnapshotCsproj => VisionKitSnapshotDir / "VisionKit.Swift.iOS.csproj";
    AbsolutePath VisionKitSnapshotProjectRefTargets =>
        VisionKitSnapshotDir / "VisionKit.Swift.iOS.ProjectReference.targets";

    // CryptoKit macOS snapshot — same framework as iOS, different platform target.
    // Snapshot dir uses the "-macOS" suffix to coexist with the iOS snapshot.
    AbsolutePath CryptoKitMacOSSnapshotDir => BindingTestsDir / "obj" / "CryptoKitSnapshot-macOS";

    // WeatherKit macOS snapshot — same layout as CryptoKit macOS.
    AbsolutePath WeatherKitMacOSSnapshotDir => BindingTestsDir / "obj" / "WeatherKitSnapshot-macOS";

    const string AppleSnapshotSwiftRuntimeVersion = "0.0.0-dev";
    // Name of the fingerprint stamp file written at the end of every successful
    // snapshot regeneration. Read during the freshness check in
    // IsAppleFrameworkSnapshotFresh to detect generator / tooling drift that a
    // plain mtime comparison would miss.
    const string AppleSnapshotFingerprintStampName = ".snapshot-fingerprint";

    // ============================================================
    // Apple-framework snapshot regeneration (generalized)
    // ============================================================

    [Parameter("Apple framework name for regen-apple-snapshot (e.g. CryptoKit)")]
    readonly string? Framework;

    /// <summary>
    /// Exposes <see cref="RegenerateAppleFrameworkSnapshot"/> as a manually
    /// invokable nuke target so contributors can rebuild an in-tree Apple
    /// framework snapshot on demand. Requires <c>--framework &lt;name&gt;</c>;
    /// the snapshot directory is derived as
    /// <c>BindingTests/obj/&lt;Framework&gt;Snapshot/</c>.
    /// </summary>
    // Matches the canonical Apple framework-name shape (e.g. StoreKit, CryptoKit,
    // WeatherKit). Deliberately narrow: the name is interpolated into filesystem
    // paths AND into command-line arguments for xcrun / the generator, so any
    // whitespace, path separator, or shell-significant character could escape
    // the snapshot dir or corrupt the tool invocation. Framework names in the
    // Apple SDK are all PascalCase identifiers, so this is not a real restriction.
    static readonly Regex AppleFrameworkNameRegex =
        new("^[A-Za-z][A-Za-z0-9_]*$", RegexOptions.Compiled);

    static void ValidateAppleFrameworkName(string frameworkName)
    {
        if (!AppleFrameworkNameRegex.IsMatch(frameworkName))
            throw new Exception(
                $"Invalid Apple framework name '{frameworkName}'. Expected a PascalCase " +
                "identifier (letters / digits / underscore, leading letter) — e.g. " +
                "CryptoKit, WeatherKit, StoreKit. This restriction exists because the " +
                "name is interpolated directly into filesystem paths and command-line " +
                "arguments for swift-api-digester and the generator.");
    }

    Target RegenerateAppleSnapshot => _ => _
        .After(SmokeTest, BindingTests, PackGate)
        .Description("Regenerate an in-tree Apple framework snapshot under BindingTests/obj/<Framework>Snapshot/. Requires --framework <name>.")
        .Executes(() =>
        {
            if (string.IsNullOrWhiteSpace(Framework))
                throw new Exception(
                    "nuke regen-apple-snapshot requires --framework <name>. " +
                    "Example: nuke regen-apple-snapshot --framework CryptoKit");
            ValidateAppleFrameworkName(Framework);

            var snapshotDir = BindingTestsDir / "obj" / $"{Framework}Snapshot";
            RegenerateAppleFrameworkSnapshot(Framework, snapshotDir, force: true);
        });

    /// <summary>
    /// Exposes <see cref="RegenerateStoreKit2Snapshot"/> as a manually invokable
    /// nuke target. StoreKit keeps its own top-level target (instead of asking
    /// contributors to remember the <c>--framework StoreKit</c> + custom dir
    /// combo) because <c>RuntimeTestsApp.csproj</c> hardcodes the
    /// <c>StoreKit2Snapshot/</c> path and the runtime test pipeline calls
    /// <see cref="RegenerateStoreKit2Snapshot"/> directly during
    /// <c>--enable-storekit-smoke</c> runs.
    /// </summary>
    // .After(Validate) is a pure ordering edge: without it, this target and Validate are
    // both final sinks in the declared-target graph and Nuke --strict rejects the plan.
    Target RegenerateStoreKitSnapshot => _ => _
        .After(RegenerateAppleSnapshot, BindingTests, PackGate, Validate)
        .Description("Regenerate the in-tree StoreKit 2 snapshot from the active Xcode SDK (--platform ios|tvos; default ios).")
        .Executes(() =>
        {
            var platform = string.IsNullOrWhiteSpace(Platform)
                ? ApplePlatform.IOS
                : ApplePlatform.FromName(Platform);
            if (platform != ApplePlatform.IOS && platform != ApplePlatform.TvOS)
                throw new Exception("StoreKit snapshot regeneration supports only --platform ios or --platform tvos.");
            RegenerateStoreKit2Snapshot(force: true, platform);
        });

    /// <summary>
    /// Thin wrapper around <see cref="RegenerateAppleFrameworkSnapshot"/> that
    /// preserves StoreKit's non-canonical snapshot directory name
    /// (<c>StoreKit2Snapshot</c>, hardcoded in <c>RuntimeTestsApp.csproj</c>)
    /// while routing through the shared generalized path. All other frameworks
    /// should call <see cref="RegenerateAppleFrameworkSnapshot"/> directly or
    /// go through the <c>regen-apple-snapshot</c> nuke target.
    /// </summary>
    void RegenerateStoreKit2Snapshot(bool force, ApplePlatform? platform = null)
    {
        platform ??= ApplePlatform.IOS;
        var snapshotDir = platform == ApplePlatform.TvOS
            ? StoreKitTvOSSnapshotDir
            : StoreKitSnapshotDir;
        RegenerateAppleFrameworkSnapshot("StoreKit", snapshotDir, force, platform);
    }

    /// <summary>
    /// Regenerates an in-tree snapshot of the public ABI of a Swift-first
    /// Apple framework. Used by the per-framework smoke tests to produce a
    /// fresh set of C# bindings + Swift wrapper against the currently-selected
    /// Xcode SDK. Pipeline: (1) resolve the iphonesimulator SDK via xcrun,
    /// (2) locate the framework's swiftinterface and tbd under the SDK,
    /// (3) incremental freshness gate against the tooling fingerprint,
    /// (4) wipe the output dir, (5) dump ABI JSON via swift-api-digester,
    /// (6) invoke the generator in manual mode, (7) drop a snapshot-local
    /// Directory.Build.targets to disable TreatWarningsAsErrors for the
    /// Apple-SDK full-surface binding, (8) verify required outputs exist,
    /// (9) stamp the fingerprint file.
    /// </summary>
    /// <param name="frameworkName">
    /// Apple framework to regenerate (e.g. <c>StoreKit</c>, <c>CryptoKit</c>).
    /// Drives the digester module, the generator <c>-l @rpath</c> arg, the
    /// canonical swiftinterface/tbd lookup paths under the iPhoneSimulator
    /// SDK, and the expected generator output filenames.
    /// </param>
    /// <param name="snapshotDir">
    /// Output directory for the ABI JSON and all generator artifacts. Must be
    /// under <c>BindingTests/obj/</c> so the top-level <c>[Oo]bj/</c> gitignore
    /// rule keeps it out of the repo. The StoreKit wrapper above passes a
    /// non-canonical path (<c>StoreKit2Snapshot</c>) for backwards compatibility
    /// with <c>RuntimeTestsApp.csproj</c>; new frameworks use the canonical
    /// <c>&lt;Framework&gt;Snapshot</c> layout from the
    /// <see cref="RegenerateAppleSnapshot"/> target.
    /// </param>
    /// <param name="force">
    /// When <c>true</c>, always regenerate regardless of output staleness.
    /// When <c>false</c>, skip regeneration if every output file exists, the
    /// stamped fingerprint matches the current (generator + runtime + tooling)
    /// fingerprint, and every output file is at least as new as every Xcode
    /// SDK input file. This makes repeat smoke-enabled runs effectively free.
    /// </param>
    /// <remarks>
    /// Failure modes are loud: missing Xcode install throws pointing at
    /// <c>xcode-select --switch</c>; missing swiftinterface/tbd throws with the
    /// resolved SDK root; non-zero digester or generator exit throws. This is
    /// NOT the same permissive "generator may exit non-zero for unsupported
    /// features" path used by <see cref="RunRegenerateBindings"/> — Apple-SDK
    /// targets must always generate cleanly for the smoke tests to mean
    /// anything.
    /// </remarks>
    void RegenerateAppleFrameworkSnapshot(string frameworkName, AbsolutePath snapshotDir, bool force,
        ApplePlatform? platform = null)
    {
        platform ??= ApplePlatform.IOS;
        ValidateAppleFrameworkName(frameworkName);
        Log.Information("--- Regenerating {Framework} snapshot ({Platform}) ---", frameworkName, platform.Name);
        Log.Information("    Output: {Dir}", snapshotDir);

        var platformSuffix = platform.PackageSuffix; // "iOS", "macOS", etc.
        var abiJsonPath = snapshotDir / $"{frameworkName}.abi.json";
        var csprojPath = snapshotDir / $"{frameworkName}.Swift.{platformSuffix}.csproj";
        var projRefTargetsPath = snapshotDir / $"{frameworkName}.Swift.{platformSuffix}.ProjectReference.targets";
        var csFilePath = snapshotDir / $"{frameworkName}.cs";
        var wrapperSwiftPath = snapshotDir / $"{frameworkName}.Wrapper.swift";
        var fingerprintStampPath = snapshotDir / AppleSnapshotFingerprintStampName;

        // The backslash is the System.CommandLine escape for the response-file
        // prefix `@`. Without it, System.CommandLine interprets `@rpath/...`
        // as a path to a response file (and emits "Error reading response
        // file"). The backslash is stripped by the parser before the value
        // reaches BindingsGeneratorCommand, so IsSystemFrameworkTarget still
        // sees a plain "@rpath/<Framework>.framework/<Framework>" and enables
        // the csproj + wrapper compilation branch. Documented by the
        // generator's -l help text.
        var libraryNameArg = $@"\@rpath/{frameworkName}.framework/{frameworkName}";

        // Step A: resolve the SDK root via xcrun. We shell out instead of
        // hardcoding /Applications/Xcode.app because a contributor may have
        // xcode-select pointed at a non-default Xcode install.
        var sdkName = platform.SimulatorSdkName; // "iphonesimulator", "macosx", etc.
        var sdkPath = RunXcrunCapture($"--sdk {sdkName} --show-sdk-path");
        if (string.IsNullOrWhiteSpace(sdkPath))
        {
            throw new Exception(
                $"xcrun --sdk {sdkName} --show-sdk-path returned an empty path. " +
                "Is Xcode installed and selected via `xcode-select --switch`?");
        }

        var swiftinterfacePath = (AbsolutePath)sdkPath /
            "System" / "Library" / "Frameworks" / $"{frameworkName}.framework" /
            "Modules" / $"{frameworkName}.swiftmodule" /
            $"{platform.SimulatorModuleSuffix}.swiftinterface";
        var tbdPath = (AbsolutePath)sdkPath /
            "System" / "Library" / "Frameworks" / $"{frameworkName}.framework" / $"{frameworkName}.tbd";

        if (!File.Exists(swiftinterfacePath))
        {
            throw new Exception(
                $"{frameworkName} swiftinterface not found at {swiftinterfacePath}. " +
                $"SDK root was {sdkPath} (from xcrun --sdk {sdkName}). Check your Xcode install.");
        }
        if (!File.Exists(tbdPath))
        {
            throw new Exception(
                $"{frameworkName}.tbd not found at {tbdPath}. SDK root was {sdkPath}.");
        }

        // Directory.Build.targets is part of the snapshot contract (it turns off
        // TreatWarningsAsErrors for the Apple-SDK full-surface build) and is
        // written deterministically by this method on every regen. Include it in
        // the freshness gate so a hand-deletion invalidates the cache; otherwise
        // the next run would silently compile the snapshot against the repo-wide
        // warnings-as-errors rules and fail in a confusing way far from the
        // snapshot code.
        var directoryBuildTargetsPath = snapshotDir / "Directory.Build.targets";
        var requiredOutputs = new (string Label, AbsolutePath Path)[]
        {
            ("C# bindings", csFilePath),
            ("generated csproj", csprojPath),
            ("ProjectReference.targets", projRefTargetsPath),
            ("Swift wrapper source", wrapperSwiftPath),
            ("Directory.Build.targets", directoryBuildTargetsPath),
        };

        // Step B: incremental skip check. Both the ABI JSON (digester output)
        // and the generator outputs must exist AND be at least as new as the
        // Xcode SDK inputs. If any input is newer than any output, regenerate
        // everything — we don't bother trying to skip just one of the two
        // phases because the cost of a full regen is ~10s and the logic of
        // partial staleness is far more error-prone than the savings.
        if (!force && IsAppleFrameworkSnapshotFresh(
                requiredOutputs.Select(r => r.Path).Append(abiJsonPath).ToArray(),
                fingerprintStampPath,
                swiftinterfacePath, tbdPath))
        {
            Log.Information("    Snapshot is up to date relative to Xcode SDK inputs — skipping regeneration");
            return;
        }

        // Ensure a clean output directory. We deliberately wipe and recreate
        // rather than merging into existing output: the generator writes a
        // mix of .cs, .swift, .csproj, .targets, and .xcframework artifacts,
        // and a stale file from a previous generator version (e.g. a file the
        // generator no longer emits) would silently survive an in-place regen.
        if (Directory.Exists(snapshotDir))
            snapshotDir.DeleteDirectory();
        snapshotDir.CreateDirectory();

        // Step C: dump the framework ABI via swift-api-digester. The
        // -dump-sdk command emits a JSON description of the module's public
        // API surface that the generator consumes as its -a input in manual
        // mode.
        Log.Information("    Dumping {Framework} ABI via swift-api-digester ({Platform})", frameworkName, platform.Name);
        var digesterTarget = platform.SimulatorTarget; // e.g. "arm64-apple-ios15.0-simulator" or "arm64-apple-macos12.0"
        var digesterArgs = string.Join(" ", new[]
        {
            "swift-api-digester",
            "-dump-sdk",
            "-module", frameworkName,
            "-target", digesterTarget,
            "-sdk", $"\"{sdkPath}\"",
            "-o", $"\"{abiJsonPath}\"",
        });
        var digesterProc = ProcessTasks.StartProcess(
            "xcrun", digesterArgs,
            workingDirectory: snapshotDir,
            logOutput: true);
        digesterProc.WaitForExit();
        if (digesterProc.ExitCode != 0)
        {
            throw new Exception(
                $"swift-api-digester exited with code {digesterProc.ExitCode}. " +
                $"Arguments: {digesterArgs}");
        }
        if (!File.Exists(abiJsonPath))
        {
            throw new Exception(
                $"swift-api-digester exited successfully but did not produce {abiJsonPath}.");
        }

        var abiJsonSize = new FileInfo(abiJsonPath).Length;
        Log.Information("    ABI JSON: {Path} ({Size:N0} bytes)", abiJsonPath, abiJsonSize);

        // Step D: run the generator in manual mode against the digester dump.
        // The generator is shared with BindingTests, so EnsureGeneratorBuilt()
        // is a no-op when it's already compiled.
        EnsureGeneratorBuilt();

        Log.Information("    Running generator (manual mode, -a/-d/-t/-s)");
        var genArgsList = new List<string>
        {
            $"\"{GeneratorDll}\"",
            $"-a \"{abiJsonPath}\"",
            $"-d \"{tbdPath}\"",
            $"-t \"{tbdPath}\"",
            $"-s \"{swiftinterfacePath}\"",
            $"-l \"{libraryNameArg}\"",
            $"--platform {platform.Name}",
        };
        // macOS has no simulator/device distinction — omit --platform-target.
        // iOS/tvOS must specify "simulator" so the generator resolves the
        // correct xcframework slice and emits the right RID.
        if (platform.HasSimulatorPlistVariant)
            genArgsList.Add("--platform-target simulator");
        genArgsList.Add($"--swift-runtime-version {AppleSnapshotSwiftRuntimeVersion}");
        genArgsList.Add($"-o \"{snapshotDir}\"");
        var genArgs = string.Join(" ", genArgsList);
        var genProc = ProcessTasks.StartProcess(
            "dotnet", genArgs,
            workingDirectory: snapshotDir,
            logOutput: true);
        genProc.WaitForExit();
        if (genProc.ExitCode != 0)
        {
            throw new Exception(
                $"Generator exited with code {genProc.ExitCode} regenerating the {frameworkName} snapshot. " +
                $"Unlike BindingTests, Apple-framework targets must always generate cleanly — " +
                $"investigate the generator output above.");
        }

        // Step E (prep): drop a snapshot-local Directory.Build.targets that
        // disables TreatWarningsAsErrors for the snapshot csproj. The repo-wide
        // Directory.Build.props (/Directory.Build.props, root) turns warnings
        // into errors, which is the right default for first-party source but
        // the wrong default for a reflection of an Apple framework's full
        // public API surface. Binding every public entry point legitimately
        // surfaces CA1416 (platform availability), CA1422 (obsoleted APIs),
        // CS0436 (type collisions with Microsoft.iOS ObjC bindings), CS8604
        // (nullable-annotation noise in async completion bridges), and a long
        // tail of similar codes. None of those block the smoke tests — the
        // tests only dereference runtime-safe entry points — but under
        // warnings-as-errors they all become hard failures and turn the
        // snapshot build into a whack-a-mole session of NoWarn codes. Keeping
        // this OFF is the right scope: the snapshot is test scaffolding, not
        // a shipping package, so "any compile error ≠ warning" is the right
        // gate.
        //
        // Why Directory.Build.targets and NOT Directory.Build.props: the
        // generator-emitted csproj sets explicit PropertyGroup values in its
        // body. Directory.Build.props imports BEFORE the project body, so
        // overrides there are clobbered by the csproj's literal assignments.
        // Directory.Build.targets imports AFTER the body, so assignments here
        // take effect AT the time MSBuild starts invoking targets (post-
        // PropertyGroup evaluation). This is exactly the override window we
        // need for TreatWarningsAsErrors.
        //
        // Regenerated on every run because the regen step wipes the directory
        // first. Do NOT hand-edit the emitted file.
        File.WriteAllText(snapshotDir / "Directory.Build.targets",
            """
            <Project>
              <PropertyGroup>
                <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
                <MSBuildTreatWarningsAsErrors>false</MSBuildTreatWarningsAsErrors>
              </PropertyGroup>
            </Project>
            """);

        // Step E: verify the key output files exist. These are the files that
        // RuntimeTestsApp.csproj will reference, so if the generator silently
        // produced a partial output (e.g. dropped the .ProjectReference.targets
        // file because of a regression) we want to know now, not at app-build
        // time with a confusing MSBuild error.
        foreach (var (label, path) in requiredOutputs)
        {
            if (!File.Exists(path))
            {
                throw new Exception(
                    $"Generator succeeded but {label} is missing: {path}. " +
                    $"This is a generator regression — the snapshot cannot be consumed as-is.");
            }
        }

        // Step F: write the freshness stamp. This is the LAST step so a partial
        // failure (e.g. generator throws mid-emit) leaves no stamp behind and
        // the next run will see the snapshot as stale and re-regenerate.
        File.WriteAllText(fingerprintStampPath, ComputeAppleSnapshotFingerprint());

        Log.Information("    {Framework} snapshot regenerated: {Dir}", frameworkName, snapshotDir);
    }

    /// <summary>
    /// Returns <c>true</c> when every required snapshot output file exists,
    /// the recorded snapshot fingerprint matches the current (generator +
    /// runtime + tooling) fingerprint, AND every output file is at least as
    /// new as every Xcode SDK input file. Any missing output, fingerprint
    /// drift, or newer input means "regenerate."
    /// </summary>
    /// <remarks>
    /// The mtime check by itself is not sufficient. A generator edit, a tweak
    /// to one of the snapshot constants, or a change to the inline
    /// <c>Directory.Build.targets</c> template would all leave the snapshot
    /// files older than the SDK inputs — and the freshness check would
    /// happily reuse the stale generated bindings against the new generator.
    /// The fingerprint stamp closes that hole by hashing the generator +
    /// runtime source tree (via <see cref="ComputeSourceFingerprint"/>) AND
    /// the snapshot tooling source itself (<c>Build.RuntimeTests.cs</c>), so
    /// any of those changes invalidates the snapshot.
    /// </remarks>
    bool IsAppleFrameworkSnapshotFresh(
        IReadOnlyList<AbsolutePath> requiredOutputs,
        AbsolutePath fingerprintStampPath,
        AbsolutePath swiftinterfacePath,
        AbsolutePath tbdPath)
    {
        foreach (var outputPath in requiredOutputs)
        {
            if (!File.Exists(outputPath))
                return false;
        }

        // Fingerprint gate: the stamp must exist AND match the current
        // generator/runtime/tooling fingerprint. A missing stamp indicates a
        // partially-completed previous regen; a mismatched stamp indicates a
        // generator or tooling change since the snapshot was last written.
        if (!File.Exists(fingerprintStampPath))
            return false;
        var recordedFingerprint = File.ReadAllText(fingerprintStampPath).Trim();
        var currentFingerprint = ComputeAppleSnapshotFingerprint();
        if (recordedFingerprint != currentFingerprint)
            return false;

        var oldestOutputUtc = requiredOutputs.Min(p => File.GetLastWriteTimeUtc(p));
        var newestInputUtc = new[]
        {
            File.GetLastWriteTimeUtc(swiftinterfacePath),
            File.GetLastWriteTimeUtc(tbdPath),
        }.Max();

        return oldestOutputUtc >= newestInputUtc;
    }

    /// <summary>
    /// Combines <see cref="ComputeSourceFingerprint"/> (generator + runtime
    /// source tree) with a SHA256 hash of <c>Build.RuntimeTests.cs</c> itself.
    /// The latter covers the shared snapshot tooling: the digester args, the
    /// generator CLI flags, the inline <c>Directory.Build.targets</c>
    /// template, and the snapshot path constants — anything that, if changed,
    /// should force a regen of every in-tree Apple framework snapshot.
    /// </summary>
    string ComputeAppleSnapshotFingerprint()
    {
        var sourceFingerprint = ComputeSourceFingerprint();
        var toolingFile = RootDirectory / "build" / "Build.RuntimeTests.cs";
        var toolingBytes = File.Exists(toolingFile)
            ? File.ReadAllBytes(toolingFile)
            : Array.Empty<byte>();
        var toolingHash = Convert.ToHexString(SHA256.HashData(toolingBytes)).ToLowerInvariant();
        return $"{sourceFingerprint}.{toolingHash}";
    }

    /// <summary>
    /// Invokes <c>xcrun</c> with <paramref name="args"/> and returns stdout
    /// trimmed of trailing whitespace. Used for SDK path resolution. Throws
    /// with a message suggesting an Xcode install check if xcrun exits
    /// non-zero.
    /// </summary>
    static string RunXcrunCapture(string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "xcrun",
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi)
            ?? throw new Exception($"Failed to start xcrun {args}");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new Exception(
                $"xcrun {args} exited with code {proc.ExitCode}. " +
                $"stderr: {stderr.Trim()}. Is Xcode installed?");
        }
        return stdout.Trim();
    }

    // ============================================================
    // iOS Simulator runtime gate (Mono JIT).
    // Invoked by the consolidated BindingTests target when --sim is set or
    // no platform flag is provided (default).
    // ============================================================

    // Set only by a successful fresh simulator fixture build in a combined iOS invocation.
    private bool _combinedIosFixturesBuilt;

    void RunSimulatorPlatform()
    {
            Log.Information("=========================================");
            Log.Information(" BindingTests Runtime Tests (Simulator)");
            Log.Information("=========================================");
            Log.Information("Skip regeneration: {SkipRegen}", EffectiveSkipRegen);
            Log.Information("Skip build: {SkipBuild}", SkipBuild);
            Log.Information("Timeout: {Timeout}s", Timeout);
            if (!string.IsNullOrEmpty(ClassFilter))
                Log.Information("Class filter: {ClassFilter}", ClassFilter);
            if (FlakeDetect)
                Log.Information("Flake detection: enabled");
            if (Lifetime)
                Log.Information("Lifetime mode: enabled (extended Lifetime/ assertions)");

            // Step 1: Conditionally run binding pipeline
            if (!EffectiveSkipRegen)
            {
                var combinedIosRun = Device && ResolvedPlatform == ApplePlatform.IOS;
                RunBuildXcframework(includeDeviceOverride: combinedIosRun ? true : null);
                _combinedIosFixturesBuilt = combinedIosRun;
                RunRegenerateBindings(strict: Strict, speculateHarnessWrapper: true);
                var (compileCheck, wrapperBuild, bridgeBuild) = StartGeneratedArtifactBuilds();
                try
                {
                    compileCheck.GetAwaiter().GetResult();
                    AssertAsyncWrapperBuilt(wrapperBuild.GetAwaiter().GetResult(), "iOS Simulator / device");
                    bridgeBuild.GetAwaiter().GetResult();
                }
                finally
                {
                    WaitQuietly(compileCheck, wrapperBuild, bridgeBuild);
                }
            }
            else
            {
                AssertBindingsNotStale(expectedPlatform: ApplePlatform.IOS);
            }

            // Step 2: Build RuntimeTestsApp (unless --skip-build)
            if (!SkipBuild)
            {
                AssertLaneNativeSlices("iOS Simulator", ApplePlatform.IOS.SimulatorSliceId);

                // In-tree StoreKit 2 snapshot regeneration. Runs the generator against
                // the active Xcode SDK and drops the output at
                // BindingTests/obj/StoreKit2Snapshot/, which RuntimeTestsApp.csproj
                // references via ProjectReference + conditional Import of
                // StoreKit.Swift.iOS.ProjectReference.targets. Incremental: skips the
                // regen when inputs haven't changed (force: false). Called
                // unconditionally here — NOT as a DependsOn — because we need to gate
                // on EnableStoreKitSmoke at runtime, and DependsOn is a static graph
                // edge that would run on every target invocation.
                if (EnableStoreKitSmoke)
                    RegenerateStoreKit2Snapshot(force: false);
                if (EnableCryptoKitSmoke)
                    RegenerateAppleFrameworkSnapshot("CryptoKit", CryptoKitSnapshotDir, force: false);
                if (EnableWeatherKitSmoke)
                    RegenerateAppleFrameworkSnapshot("WeatherKit", WeatherKitSnapshotDir, force: false);
                if (EnableTipKitSmoke)
                    RegenerateAppleFrameworkSnapshot("TipKit", TipKitSnapshotDir, force: false);
                if (EnableMusicKitSmoke)
                    RegenerateAppleFrameworkSnapshot("MusicKit", MusicKitSnapshotDir, force: false);
                if (EnableWorkoutKitSmoke)
                    RegenerateAppleFrameworkSnapshot("WorkoutKit", WorkoutKitSnapshotDir, force: false);
                if (EnableRoomPlanSmoke)
                    RegenerateAppleFrameworkSnapshot("RoomPlan", RoomPlanSnapshotDir, force: false);
                if (EnableProximityReaderSmoke)
                    RegenerateAppleFrameworkSnapshot("ProximityReader", ProximityReaderSnapshotDir, force: false);
                if (EnableLiveCommunicationKitSmoke)
                    RegenerateAppleFrameworkSnapshot("LiveCommunicationKit", LiveCommunicationKitSnapshotDir, force: false);
                if (EnableVisionKitSmoke)
                    RegenerateAppleFrameworkSnapshot("VisionKit", VisionKitSnapshotDir, force: false);

                Log.Information("--- Building RuntimeTestsApp ---");
                if (EnableStoreKitSmoke)
                    Log.Information("    StoreKit 2 smoke tests: ENABLED (--enable-storekit-smoke)");
                if (EnableCryptoKitSmoke)
                    Log.Information("    CryptoKit smoke tests: ENABLED (--enable-cryptokit-smoke)");
                if (EnableWeatherKitSmoke)
                    Log.Information("    WeatherKit smoke tests: ENABLED (--enable-weatherkit-smoke)");
                if (EnableTipKitSmoke)
                    Log.Information("    TipKit smoke tests: ENABLED (--enable-tipkit-smoke)");
                if (EnableMusicKitSmoke)
                    Log.Information("    MusicKit smoke tests: ENABLED (--enable-musickit-smoke)");
                if (EnableWorkoutKitSmoke)
                    Log.Information("    WorkoutKit smoke tests: ENABLED (--enable-workoutkit-smoke)");
                if (EnableRoomPlanSmoke)
                    Log.Information("    RoomPlan smoke tests: ENABLED (--enable-roomplan-smoke)");
                if (EnableProximityReaderSmoke)
                    Log.Information("    ProximityReader smoke tests: ENABLED (--enable-proximityreader-smoke)");
                if (EnableLiveCommunicationKitSmoke)
                    Log.Information("    LiveCommunicationKit smoke tests: ENABLED (--enable-livecommunicationkit-smoke)");
                if (EnableVisionKitSmoke)
                    Log.Information("    VisionKit smoke tests: ENABLED (--enable-visionkit-smoke)");
                DotNetBuild(s =>
                {
                    var built = s
                        .SetProjectFile(BindingTestsDir / "RuntimeTestsApp")
                        .SetConfiguration(BtConfiguration)
                        .SetProperty("BtTargetFramework", BtFramework)
                        .SetProperty("BtRuntimeEngine", "coreclr")
                        .SetVerbosity(DotNetVerbosity.quiet);
                    // Any smoke flag needs SwiftBindingsRepoRoot so the snapshot csproj
                    // resolves SwiftBindings.Runtime via the in-tree ProjectReference
                    // fallback instead of the [0.0.0-dev] sentinel PackageReference.
                    if (EnableStoreKitSmoke || EnableCryptoKitSmoke || EnableWeatherKitSmoke || EnableTipKitSmoke || EnableMusicKitSmoke || EnableWorkoutKitSmoke || EnableRoomPlanSmoke || EnableProximityReaderSmoke || EnableLiveCommunicationKitSmoke || EnableVisionKitSmoke)
                        built = built.SetProperty("SwiftBindingsRepoRoot", RootDirectory.ToString());
                    if (EnableCryptoKitSmoke)
                        built = built.SetProperty("EnableCryptoKitSmoke", "true");
                    if (EnableWeatherKitSmoke)
                        built = built.SetProperty("EnableWeatherKitSmoke", "true");
                    if (EnableTipKitSmoke)
                        built = built.SetProperty("EnableTipKitSmoke", "true");
                    if (EnableMusicKitSmoke)
                        built = built.SetProperty("EnableMusicKitSmoke", "true");
                    if (EnableWorkoutKitSmoke)
                        built = built.SetProperty("EnableWorkoutKitSmoke", "true");
                    if (EnableRoomPlanSmoke)
                        built = built.SetProperty("EnableRoomPlanSmoke", "true");
                    if (EnableProximityReaderSmoke)
                        built = built.SetProperty("EnableProximityReaderSmoke", "true");
                    if (EnableLiveCommunicationKitSmoke)
                        built = built.SetProperty("EnableLiveCommunicationKitSmoke", "true");
                    if (EnableVisionKitSmoke)
                        built = built.SetProperty("EnableVisionKitSmoke", "true");
                    // SwiftBindingsRepoRoot above is what lets the generator-emitted
                    // <Framework>.Swift.iOS.csproj resolve SwiftBindings.Runtime via the
                    // in-tree ProjectReference fallback (see the snapshot csproj's
                    // Condition="'$(SwiftBindingsRepoRoot)' != ''" ProjectReference line).
                    // Without it, the csproj falls through to the `[0.0.0-dev]` sentinel
                    // PackageReference which has no matching NuGet and fails with NU1102.
                    // IncludeSwiftBindingsRuntimeNative=false is not forced here as a
                    // global property — the snapshot ProjectReferences in RuntimeTestsApp.csproj
                    // set it via <AdditionalProperties> so it cascades through to the
                    // transitive Swift.Runtime ProjectReference without polluting the
                    // non-smoke build's global property bag.
                    if (EnableStoreKitSmoke)
                        built = built.SetProperty("EnableStoreKitSmoke", "true");
                    return built;
                });

                var appFrameworks = BindingTestsDir / "RuntimeTestsApp" / RuntimeLane.AppBinDirectory(false) / BtConfiguration /
                    $"{BtFramework}-ios" / "iossimulator-arm64" / "RuntimeTestsApp.app" / "Frameworks";

                if (!Directory.Exists(BindingTestsDir / "RuntimeTestsApp" / RuntimeLane.AppBinDirectory(false) / BtConfiguration /
                    $"{BtFramework}-ios" / "iossimulator-arm64" / "RuntimeTestsApp.app"))
                    throw new Exception("Build failed - app bundle not found");

                Log.Information("Build successful.");

                // Inject all 4 native artifacts into app bundle Frameworks/
                InjectRuntimeDylib(appFrameworks);
                InjectAsyncWrapper(appFrameworks);
                InjectDependencyFramework(appFrameworks);
                InjectDependencyWrapper(appFrameworks);
            }
            else
            {
                Log.Information("--- Steps 1-2: Skipped (--skip-build) ---");
            }

            var appPath = SimulatorAppPath;
            StampOrCheckRuntimeApp(appPath);
            if (BuildOnly)
            {
                Log.Information("--build-only: {App} is built and its receipt recorded; " +
                    "install and run it with --skip-build.", appPath);
                return;
            }

            // Step 3: Install + run on simulator
            RunOnSimulator(appPath);
    }

    AbsolutePath SimulatorAppPath => BindingTestsDir / "RuntimeTestsApp" / RuntimeLane.AppBinDirectory(false) / BtConfiguration /
        $"{BtFramework}-ios" / "iossimulator-arm64" / "RuntimeTestsApp.app";

    // ============================================================
    // Physical iOS device runtime gate.
    //
    // Two runtimes share this pipeline — they need byte-identical native inputs (device-slice
    // xcframework, device wrappers, device bridge), so only the managed app build and the app
    // bundle we install differ:
    //
    //   * default        — NativeAOT: `dotnet publish -c Release -r ios-arm64` (PublishAot=true),
    //                      bundle at bin/Release/net10.0-ios/ios-arm64/.
    //   * --mono-aot     — Mono full-AOT: `dotnet build -c Debug -r ios-arm64` with PublishAot
    //                      suppressed, bundle at bin/Debug/net10.0-ios/ios-arm64/. This is the
    //                      .NET-for-iOS default device runtime (what a MAUI app ships) and mirrors
    //                      the swift-dotnet-packages `build-test-app --device` (no --aot) lane.
    //
    // The two lanes therefore never share a bin/ or obj/ tree, and AssertDeviceAppFlavor checks the
    // bundle we are about to install structurally so a stale artifact from the other lane cannot
    // masquerade as this one.
    //
    // Device path has its OWN wrapper build step, separate from simulator.
    // Invoked by the consolidated BindingTests target when --device is set.
    // ============================================================

    /// <summary>MSBuild property that suppresses PublishAot on the ios-arm64 device build.</summary>
    const string DeviceMonoAotProperty = "SwiftBindingsDeviceMonoAot";

    void RunDevicePlatform()
    {
            var monoAot = MonoAot;
            var laneLabel = RuntimeLane.DeviceCoreClr ? "Device/CoreCLR" : monoAot ? "Device/MonoAOT" : "Device/NativeAOT";

            Log.Information("=========================================");
            Log.Information(" BindingTests Runtime Tests (Device — {Lane})", RuntimeLane.DeviceCoreClr ? "CoreCLR" : monoAot ? "Mono full-AOT" : "NativeAOT");
            Log.Information("=========================================");

            // Step 0: Find connected device
            PhysicalDeviceInfo device;
            if (!string.IsNullOrEmpty(DeviceUdid))
            {
                device = new PhysicalDeviceInfo(DeviceUdid, "specified");
                Log.Information("Using specified device: {Udid}", DeviceUdid);
            }
            else
            {
                var found = DeviceCtl.ListDevices().FirstOrDefault()
                    ?? throw new InvalidOperationException(
                        "No connected iOS device found. Connect your iPhone and try again, or use --device-udid UDID.");
                device = new PhysicalDeviceInfo(found.Udid, found.Name);
                Log.Information("Device: {Name} ({Udid})", device.Name, device.Udid);
            }

            var activityKitProfile = ActivityKitPushToken
                ? RequireActivityKitProvisioningProfile(
                    ResolveActivityKitProvisioningDeviceUdid(device.Udid))
                : null;

            if (!EffectiveSkipRegen)
            {
                if (_combinedIosFixturesBuilt)
                    Log.Information("Reusing the two-slice iOS fixtures built earlier in this invocation.");
                else
                    RunBuildXcframework(includeDeviceOverride: true);

                RunRegenerateBindings(strict: Strict);
                // Build device-specific wrappers
                RunBuildDeviceWrappers();
                RunBuildBridge(target: "device");
            }
            else
            {
                AssertBindingsNotStale(expectedPlatform: ApplePlatform.IOS);
            }

            // Configuration is the lane separator: NativeAOT publishes Release, Mono full-AOT builds
            // Debug, so the two lanes never share a bin/ or obj/ tree for the same RID.
            var configuration = RuntimeLane.BuildConfiguration(device: true, monoAot);

            if (!SkipBuild)
            {
                AssertLaneNativeSlices(laneLabel, ApplePlatform.IOS.DeviceSliceId!);
                if (monoAot || RuntimeLane.DeviceCoreClr)
                {
                    // Mono full-AOT: a plain device BUILD with PublishAot suppressed. Property choice
                    // is taken from swift-dotnet-packages `BuildTestAppDevice` (build/Build.TestApp.cs)
                    // so the two repos exercise the same runtime: `dotnet build -c Debug
                    // -p:RuntimeIdentifier=ios-arm64` and nothing else — no MtouchUseLlvm, no
                    // UseInterpreter, no explicit AOT switch. .NET for iOS AOT-compiles a device build
                    // by default (the platform forbids JIT), so the default IS Mono full-AOT.
                    // SwiftBindingsDeviceMonoAot is ours: it tells RuntimeTestsApp.csproj not to turn
                    // the ios-arm64 RID into a NativeAOT build, and it feeds the runtime-flavor
                    // AppContext switch the SDK injects for real consumers.
                    Log.Information("--- Building RuntimeTestsApp ({Engine}, ios-arm64) ---", RuntimeLane.DeviceCoreClr ? "CoreCLR" : "Mono full-AOT");
                    Log.Information("This may take several minutes (Mono AOT + code signing)...");
                    DotNetBuild(s =>
                    {
                        var settings = s
                            .SetProjectFile(BindingTestsDir / "RuntimeTestsApp")
                            .SetConfiguration(configuration)
                            .SetProperty("RuntimeIdentifier", "ios-arm64")
                            .SetProperty(DeviceMonoAotProperty, monoAot ? "true" : "false")
                            .SetProperty("BtDeviceCoreClr", RuntimeLane.DeviceCoreClr ? "true" : "false")
                            .SetProperty("BtTargetFramework", BtFramework)
                            .SetProperty("BtRuntimeEngine", "coreclr")
                            .SetVerbosity(DotNetVerbosity.quiet);
                        if (ActivityKitPushToken)
                            settings = settings.SetProperty("EnableActivityKitPushToken", "true");
                        if (activityKitProfile is not null)
                            settings = settings.SetProperty("CodesignProvision", activityKitProfile.Uuid);
                        return settings;
                    });
                }
                else
                {
                    // Publish NativeAOT (takes several minutes)
                    // Uses the unified RuntimeTestsApp project with -r ios-arm64 (activates device conditionals)
                    Log.Information("--- Publishing RuntimeTestsApp (NativeAOT, ios-arm64) ---");
                    Log.Information("This may take several minutes (ILCompiler + code signing)...");
                    DotNetPublish(s =>
                    {
                        var settings = s
                            .SetProject(BindingTestsDir / "RuntimeTestsApp")
                            .SetConfiguration(configuration)
                            .SetRuntime("ios-arm64")
                            .SetProperty("BtTargetFramework", BtFramework)
                            .SetProperty("BtRuntimeEngine", "nativeaot")
                            .SetVerbosity(DotNetVerbosity.quiet);
                        if (ActivityKitPushToken)
                            settings = settings.SetProperty("EnableActivityKitPushToken", "true");
                        if (activityKitProfile is not null)
                            settings = settings.SetProperty("CodesignProvision", activityKitProfile.Uuid);
                        return settings;
                    });
                }
            }

            // Locate app bundle. Both lanes produce `RuntimeTestsApp.app` under an `ios-arm64` RID
            // directory; the configuration segment is what tells them apart, so it is part of the
            // filter rather than an afterthought.
            var appPath = RuntimeAppBin("RuntimeTestsApp", device: true) / configuration /
                $"{BtFramework}-ios" / "ios-arm64" / "RuntimeTestsApp.app";
            if (!Directory.Exists(appPath))
                throw new Exception($"Expected device app bundle not found at {appPath}.");
            Log.Information("App bundle: {Path}", appPath);

            AssertDeviceAppFlavor(appPath, monoAot || RuntimeLane.DeviceCoreClr, RuntimeLane.DeviceCoreClr);
            StampOrCheckRuntimeApp(appPath, device: true);
            VerifyActivityKitPushTokenCapability(appPath, device.Udid);

            // Install + run on device
            RunOnDevice(device, appPath, monoAot, laneLabel);
    }

    /// <summary>
    /// Structural anti-masquerade check on the device app bundle we are about to install: a Mono
    /// full-AOT bundle ships its managed assemblies (the runtime loads IL/AOT images at launch), a
    /// NativeAOT bundle does not (everything is compiled into the native executable). Both lanes
    /// build to the same bundle id, so without this a stale bundle — or a lane whose PublishAot
    /// suppression silently stopped working — would install, run, and be reported under the wrong
    /// runtime's name. Cheap, and it fails the run before the device is touched.
    /// </summary>
    void AssertDeviceAppFlavor(string appPath, bool monoAot, bool coreClr = false)
    {
        var managedAssembly = Path.Combine(appPath, "RuntimeTestsApp.dll");
        var hasManagedAssemblies = File.Exists(managedAssembly);
        var expectedFlavor = coreClr ? "CoreCLR" : monoAot ? "Mono full-AOT" : "NativeAOT";

        if (monoAot && !hasManagedAssemblies)
            throw new Exception(
                $"The {expectedFlavor} lane built {appPath} but the bundle carries no managed RuntimeTestsApp.dll — " +
                "that is a NativeAOT bundle shape. The PublishAot suppression " +
                $"(-p:{DeviceMonoAotProperty}=true) did not take effect; refusing to report a " +
                $"NativeAOT run as {expectedFlavor}.");

        if (!monoAot && hasManagedAssemblies)
            throw new Exception(
                $"The NativeAOT device lane produced {appPath} with a managed RuntimeTestsApp.dll — " +
                "that is a Mono bundle shape. Refusing to report a Mono run as NativeAOT.");

        Log.Information("Device app flavor verified: {Flavor} (managed assemblies {Present})",
            expectedFlavor, hasManagedAssemblies ? "present" : "absent");
    }

    /// <summary>
    /// Reads the app's own "Runtime flavor: …" banner back out of the device console output and
    /// fails when it disagrees with the lane that was launched. The banner reports what
    /// <c>SwiftRuntimeInfo</c> resolved in-process, which is the value that actually selects the
    /// interop dispatch path — so this is the check that the Mono lane really ran Mono. A run that
    /// never printed the banner is left alone: that is a launch/crash story the surrounding
    /// recovery loop already classifies, and failing here would mask it.
    /// </summary>
    static void AssertDeviceRuntimeFlavorMatchesLane(string output, bool monoAot, string laneLabel)
    {
        var verdict = DeviceRuntimeFlavorGate.Judge(output, monoAot);
        var banner = DeviceRuntimeFlavorGate.ExtractBanner(output);

        switch (verdict)
        {
            case DeviceRuntimeFlavorGate.Verdict.NoEvidence:
                return;
            case DeviceRuntimeFlavorGate.Verdict.Mismatch:
                throw new Exception(
                    DeviceRuntimeFlavorGate.MismatchMessage(laneLabel, banner!, monoAot));
            default:
                Log.Information("{Lane}: live runtime flavor confirmed ({Body})", laneLabel, banner);
                return;
        }
    }

    // Simple record to avoid depending on DeviceCtl.PhysicalDevice in the target body
    record PhysicalDeviceInfo(string Udid, string Name);

    // ============================================================
    // macOS runtime gate.
    // macOS has its own xcframework build and generates macOS-specific bindings.
    // Invoked by the consolidated BindingTests target when --macos is set.
    // ============================================================

    void RunMacOSPlatform(ApplePlatform? platformOverride = null)
    {
            var platform = platformOverride ?? ApplePlatform.MacOS;
            var label = platform.RunUnderRosetta ? "macOS x64 (Rosetta)" : "macOS";
            Log.Information("=========================================");
            Log.Information(" BindingTests Runtime Tests ({Label})", label);
            Log.Information("=========================================");

            if (platform.RunUnderRosetta)
            {
                // The Intel/x64 cell builds x86_64-only frameworks and runs under
                // Rosetta; the Apple-framework smoke snapshots are arm64-only, so
                // reject every smoke flag rather than silently skip.
                var anySmoke = GetActiveSmokeFlags();
                if (anySmoke.Count > 0)
                    throw new Exception(
                        $"{string.Join(", ", anySmoke.Select(f => f.FlagName))}: smoke flags are not " +
                        "supported by --macos-x64 (the Apple-framework snapshots are arm64-only). " +
                        "Drop the flag and use --macos for smoke coverage.");
            }
            else
            {
                // macOS only supports CryptoKit and WeatherKit smokes — reject everything else.
                var unsupported = GetActiveSmokeFlags()
                    .Where(f => f.Define is not ("CRYPTOKIT_SMOKE" or "WEATHERKIT_SMOKE"))
                    .ToList();
                if (unsupported.Count > 0)
                {
                    var names = string.Join(", ", unsupported.Select(f => f.FlagName));
                    throw new Exception(
                        $"{names}: smoke flags are not supported by --macos. " +
                        "Only --enable-cryptokit-smoke and --enable-weatherkit-smoke are wired for macOS. " +
                        "Drop the flag and rerun, or use --sim instead.");
                }
            }

            if (!EffectiveSkipRegen)
            {
                RunBuildXcframework(platformOverride: platform);
                RunRegenerateMacOSBindings(strict: Strict, platformOverride: platform);
                AssertAsyncWrapperBuilt(RunBuildAsyncWrapper(platformOverride: platform), "macOS");
                // macOS regenerates without lowering evidence, so nothing is bridged: a member a bridge
                // carries on the routed platforms keeps its @_cdecl wrapper or its direct import here.
                // The compile check and the ledger and residual-guard cross-check prove on the binding
                // this lane built that every such direct import is guarded, rather than inferring it
                // from the routed platforms' gates.
                RunCompileCheck(platform.Name);
                RunTransitionLedgerCrossCheck(platform.Name);
            }
            else
            {
                AssertBindingsNotStale(expectedPlatform: platform);
            }

            if (!SkipBuild)
            {
                AssertLaneNativeSlices(label, platform.SimulatorSliceId);

                // Regenerate Apple-framework macOS snapshots before building.
                // Same pattern as iOS (RunSimulatorPlatform) — the regen is
                // gated on the same Enable*Smoke CLI parameters and uses the
                // macOS-specific snapshot directories that coexist alongside
                // the iOS snapshots under BindingTests/obj/.
                if (EnableCryptoKitSmoke)
                    RegenerateAppleFrameworkSnapshot("CryptoKit", CryptoKitMacOSSnapshotDir, force: false, ApplePlatform.MacOS);
                if (EnableWeatherKitSmoke)
                    RegenerateAppleFrameworkSnapshot("WeatherKit", WeatherKitMacOSSnapshotDir, force: false, ApplePlatform.MacOS);

                Log.Information("--- Building RuntimeTestsApp.Mac ---");
                if (EnableCryptoKitSmoke)
                    Log.Information("    CryptoKit smoke tests: ENABLED (--enable-cryptokit-smoke)");
                if (EnableWeatherKitSmoke)
                    Log.Information("    WeatherKit smoke tests: ENABLED (--enable-weatherkit-smoke)");

                // Clean previous app bundle to avoid codesign "unsealed contents"
                // errors from previously injected dylibs. The RID dir differs per
                // arch (osx-arm64 vs osx-x64), so the x64 cell never clobbers the
                // arm64 bundle and vice versa.
                var macBuildDir = BindingTestsDir / "RuntimeTestsApp.Mac" / RuntimeLane.AppBinDirectory(false) / BtConfiguration /
                    $"{BtFramework}-macos" / platform.Rid!;
                var appBundle = macBuildDir / "RuntimeTestsApp.Mac.app";
                if (Directory.Exists(appBundle))
                {
                    appBundle.DeleteDirectory();
                    Log.Information("Cleaned previous app bundle.");
                }

                DotNetBuild(s =>
                {
                    var built = s
                        .SetProjectFile(BindingTestsDir / "RuntimeTestsApp.Mac")
                        .SetConfiguration(BtConfiguration)
                        .SetProperty("BtTargetFramework", BtFramework)
                        .SetProperty("BtRuntimeEngine", "coreclr")
                        .SetVerbosity(DotNetVerbosity.quiet)
                        // Select an app-local RID so restore does not apply it to every TFM
                        // of multi-targeted library references. Gate the wrapper NativeReference
                        // on this cell's wrapper slice id (macos-arm64 vs macos-x86_64).
                        .SetProperty("BtRuntimeIdentifier", platform.Rid!)
                        .SetProperty("BtNativeWrapperSlice", platform.SimulatorSliceId);
                    if (EnableCryptoKitSmoke || EnableWeatherKitSmoke)
                        built = built.SetProperty("SwiftBindingsRepoRoot", RootDirectory.ToString());
                    if (EnableCryptoKitSmoke)
                        built = built.SetProperty("EnableCryptoKitSmoke", "true");
                    if (EnableWeatherKitSmoke)
                        built = built.SetProperty("EnableWeatherKitSmoke", "true");
                    return built;
                });

                if (!Directory.Exists(appBundle))
                    throw new Exception($"Build failed - macOS app bundle not found at {appBundle}");

                // Inject native libs that NativeReference doesn't cover.
                var monoBundle = appBundle / "Contents" / "MonoBundle";
                InjectMacOSNativeLibraries(monoBundle, platform);

                // Re-sign the .app bundle after dylib injection. The build
                // produces a linker-signed binary, but injecting dylibs into
                // MonoBundle/Frameworks invalidates the sealed-resource hash.
                // macOS kills unsigned/invalid bundles with SIGKILL on Apple
                // Silicon. Bottom-up signing: dylibs → frameworks → exe → bundle.
                CodesignMacOSApp(appBundle);

                Log.Information("Build successful.");
            }

            // Run natively on macOS via the .app bundle's native executable
            RunOnMacOS(platform);

            // One managed owner per process for every native callback registration, proven on this
            // lane's generated binding loaded into extra load contexts (Build.LoadContextHost.cs).
            // A --class-filter run asked for one suite class, so it skips this leg.
            if (string.IsNullOrEmpty(ClassFilter))
                RunLoadContextOwnershipLeg(platform);
            else
                Log.Information("--class-filter set: skipping the load-context ownership leg.");
    }

    // ============================================================
    // Mac Catalyst runtime gate.
    //
    // Mirror of RunMacOSPlatform but targets net10.0-maccatalyst. Catalyst
    // apps produce macOS .app bundles and run directly on the host — same
    // deployment mechanism as macOS. The xcframework uses the
    // ios-arm64-maccatalyst slice (macOS SDK, -macabi target triple).
    //
    // No smoke wiring: Catalyst shares the same test matrix as macOS and
    // the primary goal is verifying the Catalyst binding/runtime path works.
    // Invoked by the consolidated BindingTests target when --catalyst is set.
    // ============================================================

    /// <summary>
    /// Regenerates the Mac Catalyst corpus and gates it. Catalyst routes through bridges as iOS does,
    /// so its output gets the same transition gates the compile-only path runs on iOS: a compile check
    /// for the Catalyst framework, then the ledger, R3, residual-guard and lowering-evidence
    /// cross-check over it. The Catalyst lane and <c>swift-lowering-evidence-coverage</c> share it.
    /// </summary>
    void RegenerateAndGateCatalystCorpus(ApplePlatform platform)
    {
        RunBuildXcframework(platformOverride: platform);
        RunRegenerateMacOSBindings(strict: Strict, platformOverride: platform);
        AssertAsyncWrapperBuilt(RunBuildAsyncWrapper(platformOverride: platform), "Mac Catalyst");
        RunCompileCheck(platform.Name);
        RunTransitionLedgerCrossCheck(platform.Name);
    }

    void RunCatalystPlatform(ApplePlatform? platformOverride = null)
    {
            var platform = platformOverride ?? ApplePlatform.MacCatalyst;
            var label = platform.RunUnderRosetta ? "Mac Catalyst x64 (Rosetta)" : "Mac Catalyst";
            Log.Information("=========================================");
            Log.Information(" BindingTests Runtime Tests ({Label})", label);
            Log.Information("=========================================");

            // Catalyst has no smoke wiring — reject any active smoke flags.
            var activeSmoke = GetActiveSmokeFlags();
            if (activeSmoke.Count > 0)
            {
                var names = string.Join(", ", activeSmoke.Select(f => f.FlagName));
                throw new Exception(
                    $"{names}: smoke flags are not supported by --catalyst. " +
                    "Per-framework smoke wiring is not implemented for Catalyst. " +
                    "Drop the flag and rerun, or use --sim instead.");
            }

            if (!EffectiveSkipRegen)
            {
                RegenerateAndGateCatalystCorpus(platform);
            }
            else
            {
                AssertBindingsNotStale(expectedPlatform: platform);
            }

            if (!SkipBuild)
            {
                AssertLaneNativeSlices(label, platform.SimulatorSliceId);
                Log.Information("--- Building RuntimeTestsApp.MacCatalyst ---");

                // Clean previous app bundle to avoid codesign "unsealed contents"
                // errors from previously injected dylibs. The RID dir differs per
                // arch (maccatalyst-arm64 vs maccatalyst-x64), so the cells never
                // clobber each other.
                var catalystBuildDir = BindingTestsDir / "RuntimeTestsApp.MacCatalyst" / RuntimeLane.AppBinDirectory(false) / BtConfiguration /
                    $"{BtFramework}-maccatalyst" / platform.Rid!;
                var appBundle = catalystBuildDir / "RuntimeTestsApp.MacCatalyst.app";
                if (Directory.Exists(appBundle))
                {
                    appBundle.DeleteDirectory();
                    Log.Information("Cleaned previous app bundle.");
                }

                // Mono interpreter is the implicit default for Catalyst-x64
                // (upstream-issue-04 — the JIT has four confirmed crash classes
                // on this RID). Setting --catalyst-x64-jit opts back into the
                // JIT path purely so future .NET SDK / iOS workload bumps can
                // be re-tested for upstream fix verification. MtouchInterpreter
                // is the iOS-workload knob (Catalyst inherits the iOS workload);
                // UseInterpreter is the newer alias added in .NET 9+. Set both
                // for resilience across workload versions.
                var useInterp = CatalystUsesInterpreter(platform);
                if (useInterp)
                    Log.Information("--- Mono interpreter mode (MtouchInterpreter=all) — Catalyst-x64 default; bypasses upstream-issue-04 JIT crashes ---");
                else if (!RuntimeLane.IsNet11 && platform == ApplePlatform.MacCatalystX64)
                    Log.Warning("--- Catalyst-x64 JIT path enabled (--catalyst-x64-jit) — expect crashes; see upstream-issue-04 ---");

                DotNetBuild(s =>
                {
                    var b = s
                        .SetProjectFile(BindingTestsDir / "RuntimeTestsApp.MacCatalyst")
                        .SetConfiguration(BtConfiguration)
                        .SetProperty("BtTargetFramework", BtFramework)
                        .SetProperty("BtRuntimeEngine", "coreclr")
                        .SetVerbosity(DotNetVerbosity.quiet)
                        // Select an app-local RID so restore does not apply it to every TFM
                        // of multi-targeted library references. Gate the wrapper NativeReference
                        // on this cell's wrapper slice id.
                        .SetProperty("BtRuntimeIdentifier", platform.Rid!)
                        .SetProperty("BtNativeWrapperSlice", platform.SimulatorSliceId);
                    if (useInterp)
                        b = b
                            .SetProperty("MtouchInterpreter", "all")
                            .SetProperty("UseInterpreter", "true");
                    else if (!RuntimeLane.IsNet11 && platform == ApplePlatform.MacCatalystX64)
                        // --catalyst-x64-jit: override the SDK's auto-applied
                        // maccatalyst-x64 interpreter workaround so the JIT path
                        // is actually exercised (consumer .targets default to
                        // interpreter for end-user safety per upstream-issue-04).
                        b = b.SetProperty("SwiftBindingsMacCatalystX64UseJit", "true");
                    return b;
                });

                if (!Directory.Exists(appBundle))
                    throw new Exception($"Build failed - Catalyst app bundle not found at {appBundle}");

                // Inject native libs that NativeReference doesn't cover.
                var monoBundle = appBundle / "Contents" / "MonoBundle";
                InjectCatalystNativeLibraries(monoBundle, platform);

                // The Catalyst apphost is linked with only @executable_path/../Frameworks/,
                // whereas the macOS SDK also gives the apphost @executable_path/../MonoBundle/.
                // The dependency-wrapper .framework injected above lives in MonoBundle: a bare
                // dylib there resolves via .NET's app-base native probing, but a .framework only
                // resolves through the runtime resolver's @rpath/X.framework/X search path, so
                // dyld needs a MonoBundle rpath to find it. Without it the cross-module dependency
                // wrapper fails to load (DllNotFoundException). Add it before re-signing.
                AddRpathIfMissing(
                    appBundle / "Contents" / "MacOS" / "RuntimeTestsApp.MacCatalyst",
                    "@executable_path/../MonoBundle/");

                // Re-sign the .app bundle after dylib injection.
                CodesignMacOSApp(appBundle, exeNameOverride: "RuntimeTestsApp.MacCatalyst");

                Log.Information("Build successful.");
            }

            // Run natively on macOS via the .app bundle's native executable
            RunOnCatalyst(platform);
    }

    // ============================================================
    // tvOS Simulator runtime gate.
    //
    // Mirror of RunSimulatorPlatform but targets the tvOS simulator. Shares
    // the same binding output directory, xcframework, and runtime-test sources
    // as the iOS target; the iOS and tvOS regen paths clobber each other's
    // xcframeworks in BindingTests/.build/ by design — each target rebuilds
    // from scratch. We intentionally do NOT share state across targets, and
    // smoke flags are rejected up front because there is no tvOS snapshot
    // wiring.
    //
    // Per the design doc: no tvOS device runner (NativeAOT), no per-framework
    // smoke gating. The tvOS csproj excludes SmokeTests/ at the Compile-item
    // level for the same reason.
    //
    // Invoked by the consolidated BindingTests target when --tvos is set.
    // ============================================================

    /// <summary>
    /// Regenerates the tvOS corpus and gates it: tvOS routes through bridges as iOS does, so its
    /// output gets the same transition gates the compile-only path runs on iOS, a compile check for
    /// the tvOS framework, then the ledger, R3, residual-guard and lowering-evidence cross-check over
    /// it. The tvOS lane and <c>swift-lowering-evidence-coverage</c> share it.
    /// </summary>
    void RegenerateAndGateTvosCorpus(ApplePlatform platform)
    {
        RunBuildXcframework(platformOverride: platform);
        RunRegenerateBindings(strict: Strict, platformOverride: platform, speculateHarnessWrapper: true);
        AssertAsyncWrapperBuilt(RunBuildAsyncWrapper(platformOverride: platform), "tvOS Simulator");
        RunBuildBridge(platformOverride: platform);
        RunCompileCheck(platform.Name);
        RunTransitionLedgerCrossCheck(platform.Name);
    }

    void RunTvOSSimulatorPlatform()
    {
            Log.Information("=========================================");
            Log.Information(" BindingTests Runtime Tests (tvOS Simulator)");
            Log.Information("=========================================");
            Log.Information("Skip regeneration: {SkipRegen}", EffectiveSkipRegen);
            Log.Information("Skip build: {SkipBuild}", SkipBuild);
            Log.Information("Timeout: {Timeout}s", Timeout);
            if (!string.IsNullOrEmpty(ClassFilter))
                Log.Information("Class filter: {ClassFilter}", ClassFilter);
            if (FlakeDetect)
                Log.Information("Flake detection: enabled");
            if (Lifetime)
                Log.Information("Lifetime mode: enabled (extended Lifetime/ assertions)");

            // StoreKit has an explicit tvOS Sandbox qualification. Other Apple-framework
            // smokes remain iOS-only and must not disappear silently on this lane.
            var activeSmoke = GetActiveSmokeFlags();
            var unsupportedSmoke = activeSmoke
                .Where(flag => flag.Define != "STOREKIT_SMOKE")
                .ToList();
            if (unsupportedSmoke.Count > 0)
            {
                var names = string.Join(", ", unsupportedSmoke.Select(f => f.FlagName));
                throw new Exception(
                    $"{names}: smoke flags are not supported by --tvos. " +
                    "Only --enable-storekit-smoke has tvOS Sandbox wiring. " +
                    "Drop the flag and rerun, or use --sim instead.");
            }

            var platform = ApplePlatform.TvOS;

            // Step 1: Conditionally run binding pipeline (tvOS-flavored).
            // RunRegenerateBindings needs the platform so the generator emits
            // tvOS-correct availability attributes and filters out bindings whose
            // Swift types don't exist on tvOS (e.g. AuthenticationServices.
            // ASAuthorizationPublicKeyCredentialParameters is iOS/macOS only).
            //
            // tvOS routes through bridges as iOS does, so its output gets the same
            // transition gates the compile-only path runs on iOS
            // (RegenerateAndGateTvosCorpus). The dotnet build of RuntimeTestsApp.tvOS
            // below stays the compile gate for the app itself.
            if (!EffectiveSkipRegen)
            {
                RegenerateAndGateTvosCorpus(platform);
            }
            else
            {
                AssertBindingsNotStale(expectedPlatform: platform);
            }

            // Step 2: Build RuntimeTestsApp.tvOS (unless --skip-build)
            if (!SkipBuild)
            {
                AssertLaneNativeSlices("tvOS Simulator", platform.SimulatorSliceId);
                if (EnableStoreKitSmoke)
                    RegenerateStoreKit2Snapshot(force: false, platform);
                Log.Information("--- Building RuntimeTestsApp.tvOS ---");
                DotNetBuild(s =>
                {
                    var built = s
                    .SetProjectFile(BindingTestsDir / "RuntimeTestsApp.tvOS")
                    .SetConfiguration(BtConfiguration)
                    .SetProperty("BtTargetFramework", BtFramework)
                    .SetProperty("BtRuntimeEngine", "coreclr")
                    .SetVerbosity(DotNetVerbosity.quiet);
                    if (EnableStoreKitSmoke)
                        built = built
                            .SetProperty("EnableStoreKitSmoke", "true")
                            .SetProperty("SwiftBindingsRepoRoot", RootDirectory);
                    return built;
                });

                var appFrameworks = BindingTestsDir / "RuntimeTestsApp.tvOS" / RuntimeLane.AppBinDirectory(false) / BtConfiguration /
                    $"{BtFramework}-tvos" / "tvossimulator-arm64" / "RuntimeTestsApp.tvOS.app" / "Frameworks";

                if (!Directory.Exists(BindingTestsDir / "RuntimeTestsApp.tvOS" / RuntimeLane.AppBinDirectory(false) / BtConfiguration /
                    $"{BtFramework}-tvos" / "tvossimulator-arm64" / "RuntimeTestsApp.tvOS.app"))
                    throw new Exception("Build failed - tvOS app bundle not found");

                Log.Information("Build successful.");

                // Inject all 4 native artifacts into app bundle Frameworks/
                InjectRuntimeDylib(appFrameworks, nativeSubdir: "tvossimulator");
                InjectAsyncWrapper(appFrameworks, platformOverride: platform);
                InjectDependencyFramework(appFrameworks, platformOverride: platform);
                InjectDependencyWrapper(appFrameworks, platformOverride: platform);
            }
            else
            {
                Log.Information("--- Steps 1-2: Skipped (--skip-build) ---");
            }

            var appPath = BindingTestsDir / "RuntimeTestsApp.tvOS" / RuntimeLane.AppBinDirectory(false) / BtConfiguration /
                $"{BtFramework}-tvos" / "tvossimulator-arm64" / "RuntimeTestsApp.tvOS.app";
            StampOrCheckRuntimeApp(appPath);
            if (BuildOnly)
            {
                Log.Information("--build-only: {App} is built and its receipt recorded; " +
                    "install and run it with --tvos --skip-build.", appPath);
                return;
            }

            // Step 3: Install + run on tvOS simulator
            RunOnTvOSSimulator(appPath);
    }

    // ============================================================
    // Shared Helpers: Run-identity tokens
    //
    // Every launch of a runtime-test host is stamped with a fresh opaque token, passed to the app
    // as `--run-token` and written by the app as the first line of its JSONL results file. On
    // recovery the harness requires the file to carry the token of the launch it just attempted.
    //
    // Without this, a launch that never started the process still "recovers" results: the app's
    // data container is PERSISTENT and survives reinstall on both simulator and device, so the copy
    // succeeds and yields the PREVIOUS run's file. That was observed for real — six consecutive
    // `devicectl` launch failures (CoreDeviceError 10002 / NSPOSIXErrorDomain 22 EINVAL), each of
    // which logged a full "3264 pass, 0 fail (done=True)" summary parsed out of one byte-identical
    // stale artifact. The run only went red by luck: the stale file predated a newly-added test
    // class, so the inventory diff kept the retry loop alive. Had it covered every class, the gate
    // would have certified a green device run that executed nothing.
    //
    // Validation (rather than blanking the on-device file before launch) is deliberate: a push/
    // delete that silently fails leaves stale data behind indistinguishably, whereas a token check
    // also catches the case where the file simply never got overwritten.
    // ============================================================

    /// <summary>
    /// Mints a fresh opaque per-launch identity token. Hex-only, so it needs no quoting through
    /// `simctl launch` / `devicectl process launch` argv.
    /// </summary>
    static string NewRunToken() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// Gates host-side (macOS / Mac Catalyst) JSONL on the launch token, returning null — the
    /// same "no results artifact" signal a missing file produces — when the file cannot be proved
    /// to belong to this launch. ReportRuntimeTestResult already refuses to certify a green run
    /// with null results (absent --permissive), so a stale artifact degrades to an honest red
    /// rather than a false green.
    /// </summary>
    static JsonlTestResults? ValidateRunToken(JsonlTestResults results, string expectedRunToken, string platform)
    {
        // Fail closed: a file with NO run_token is rejected too, not tolerated. A token-less file is
        // exactly what a stale pre-token artifact looks like, so trusting it would reopen the hole.
        if (results.MatchesRunToken(expectedRunToken))
            return results;

        Log.Error("Discarding {Platform} JSONL: run-token mismatch (expected {Expected}, file carries {Actual}). " +
            "The results file was not written by this launch — treating it as no results recovered.",
            platform, expectedRunToken, results.RunToken ?? "<none>");
        return null;
    }

    // ============================================================
    // Shared Helpers: Build-step gates
    // ============================================================

    /// <summary>
    /// Honours <c>RunBuildAsyncWrapper</c>'s return value: hard-fail by default, warn and proceed
    /// under <c>--permissive</c>. See <see cref="AsyncWrapperGate"/> for why ignoring it produced
    /// 1296 unexplained test failures on a Mac Catalyst leg.
    /// </summary>
    void AssertAsyncWrapperBuilt(bool wrapperOk, string legLabel)
    {
        if (AsyncWrapperGate.ShouldFail(wrapperOk, Permissive))
            throw new Exception(AsyncWrapperGate.FailureMessage(legLabel));

        if (AsyncWrapperGate.ShouldWarn(wrapperOk, Permissive))
            Log.Warning("{Message}", AsyncWrapperGate.WarningMessage(legLabel));
    }

    // ============================================================
    // Shared Helpers: Launcher-abort classification
    //
    // A launch the LAUNCHER aborted is not a test outcome and must not be recovered like a crash.
    // The resume-on-crash loops used to lump TestResult.LaunchFailure in with Crash and Timeout, so
    // a failure no test caused drove the class-exclusion machinery: with no JSONL and no console
    // markers to parse, the loop fell through to its blind-skip fallback and excluded an arbitrary
    // test class per attempt. Six device attempts in sixteen seconds excluded five real classes and
    // then reported a test-level verdict for a run in which nothing ever executed.
    //
    // The split is on the evidence: a started app that dies without a summary is a product
    // failure. Only LaunchDiagnostics.LauncherNeverStartedApp permits this launcher-only retry;
    // incomplete product termination goes through the separate inventory-validated recovery plan.
    //
    // Scope note: callers classify the abort; this helper paces the retry. It does NOT try to make the post-install
    // launch succeed — that abort is a known, accepted environmental condition.
    // ============================================================

    /// <summary>
    /// Paces an already-classified prestart abort inside a resume-on-crash loop. Callers retain
    /// the no-results receipt before entering this branch, then retry the launch without changing
    /// crash-recovery state (aggregated results, excluded classes).
    /// Throws when the launcher-abort budget is spent — loudly, specifically, and never as a
    /// test-level verdict.
    /// </summary>
    static void RetryKnownLauncherAbort(LaunchResult result, string legLabel, ref int launchAbortCount)
    {
        launchAbortCount++;

        if (LaunchDiagnostics.LauncherAbortBudgetExhausted(launchAbortCount))
        {
            Log.Error(
                "{Leg}: prestart-abort budget exhausted after {Max} aborted launches. Launcher output:\n{Output}",
                legLabel, LaunchDiagnostics.MaxLauncherAbortAttempts, result.Output);

            throw new Exception(
                $"{legLabel}: prestart-abort budget exhausted. The launcher aborted before the app started on " +
                $"{LaunchDiagnostics.MaxLauncherAbortAttempts} launch attempts. Those attempts carry no test verdict; " +
                "any earlier observed product failure remains a failed gate. " +
                "Check the device/simulator state (connected, unlocked, developer mode, booted) and the app's " +
                "code signature. Do not read any recovered results as evidence: the app's data container is " +
                "persistent, so anything still in it belongs to an earlier run.");
        }

        var settle = LaunchDiagnostics.SettleDelayAfterAbort(launchAbortCount);
        Log.Warning(
            "{Leg}: the launcher aborted before the app started (abort {Count}/{Max}) — no app output, so this " +
            "attempt carries no test verdict. Re-attempting the launch after {Seconds}s; test-class recovery " +
            "state is left untouched.",
            legLabel, launchAbortCount, LaunchDiagnostics.MaxLauncherAbortAttempts, settle.TotalSeconds);
        Thread.Sleep(settle);
    }

    // ============================================================
    // Shared Helpers: Simulator Execution
    // ============================================================

    void RunOnSimulator(AbsolutePath appPath)
    {
        Log.Information("--- Running on iOS Simulator ---");

        var simUdid = SimulatorUdidFor("iOS Simulator");
        var device = !string.IsNullOrEmpty(simUdid)
            ? new SimCtl.SimDevice(simUdid, "pre-booted", "Booted", true, "")
            : SimCtl.EnsureBootedDevice();
        Log.Information("Using simulator: {Name} ({Udid})", device.Name, device.Udid);
        var storeKitConfiguration = EnableStoreKitSmoke
            ? RequireStoreKitSandboxConfiguration("ios")
            : null;
        if (storeKitConfiguration is not null)
            RunStoreKitSandboxNativeControl(storeKitConfiguration, device.Udid);

        var crashLogsBefore = 0;
        RunRecoveringSuite(new RecoveringSuite(
            LaneLabel: "Simulator", Project: "RuntimeTestsApp", AppName: "RuntimeTestsApp",
            RuntimeIdentifier: "iossimulator-arm64", Device: false,
            PlatformArgs: storeKitConfiguration is null
                ? ["--platform", "simulator"]
                : ["--platform", "simulator", StoreKitSandboxReadiness.ProductIdArgument, storeKitConfiguration.ProductId],
            Launch: args =>
            {
                crashLogsBefore = SimCtl.CountCrashLogs("RuntimeTestsApp");
                SimCtl.Install(device.Udid, appPath);
                Log.Information("Launching app (timeout: {Timeout}s)...", Timeout);
                return SimCtl.Launch(device.Udid, RuntimeTestsBundleId, args, TimeSpan.FromSeconds(Timeout),
                    appName: "RuntimeTestsApp");
            },
            CopyResults: (runToken, appOutput) => SimCtl.CopyResultsFromSandbox(device.Udid, RuntimeTestsBundleId, runToken, appOutput),
            AfterAppStarted: result => HandleCrashDiagnostics(result, device.Udid, crashLogsBefore, appName: "RuntimeTestsApp")));
    }

    // ============================================================
    // Shared Helpers: tvOS Simulator Execution
    //
    // Same resume-on-crash loop as iOS (RunRecoveringSuite), over the tvOS app's own class
    // inventory: a crashing class must not hide the classes after it, and one shared loop keeps
    // the recovery plumbing in one place.
    // ============================================================

    void RunOnTvOSSimulator(AbsolutePath appPath)
    {
        Log.Information("--- Running on tvOS Simulator ---");

        SimCtl.SimDevice device;
        var tvUdid = SimulatorUdidFor("tvOS Simulator");
        if (!string.IsNullOrEmpty(tvUdid))
        {
            // Loud-fail on family mismatch: a caller passing an iOS UDID here
            // would otherwise hit a confusing install-time error. Validate
            // against simctl's own device family listing before touching install.
            // Only reached when the UDID is genuinely meant for a simulator — a UDID that
            // belongs to a concurrently-requested device leg was already routed away above,
            // so this no longer rejects the documented --tvos --device combination.
            var tvDevices = SimCtl.ListDevices(SimCtl.TvOSAppleTVFamily.RuntimeFilter);
            if (!tvDevices.Any(d => string.Equals(d.Udid, tvUdid, StringComparison.OrdinalIgnoreCase)))
            {
                throw new Exception(
                    $"--device-udid {tvUdid} is not a tvOS simulator. " +
                    $"`binding-tests --tvos` only accepts tvOS devices; " +
                    $"drop the flag or pass a tvOS UDID from `xcrun simctl list devices tvOS`.");
            }
            device = new SimCtl.SimDevice(tvUdid, "pre-booted", "Booted", true, "");
        }
        else
        {
            device = SimCtl.EnsureBootedDevice(SimCtl.TvOSAppleTVFamily);
        }
        Log.Information("Using simulator: {Name} ({Udid})", device.Name, device.Udid);
        var storeKitConfiguration = EnableStoreKitSmoke
            ? RequireStoreKitSandboxConfiguration("tvos")
            : null;
        if (storeKitConfiguration is not null)
            RunStoreKitSandboxNativeControl(storeKitConfiguration, device.Udid);

        var crashLogsBefore = 0;
        RunRecoveringSuite(new RecoveringSuite(
            LaneLabel: "tvOS Simulator", Project: "RuntimeTestsApp.tvOS", AppName: "RuntimeTestsApp.tvOS",
            RuntimeIdentifier: "tvossimulator-arm64", Device: false,
            PlatformArgs: storeKitConfiguration is null
                ? ["--platform", "simulator"]
                : ["--platform", "simulator", StoreKitSandboxReadiness.ProductIdArgument, storeKitConfiguration.ProductId],
            Launch: args =>
            {
                crashLogsBefore = SimCtl.CountCrashLogs("RuntimeTestsApp.tvOS");
                SimCtl.Install(device.Udid, appPath);
                Log.Information("Launching app (timeout: {Timeout}s)...", Timeout);
                return SimCtl.Launch(device.Udid, RuntimeTestsBundleId, args, TimeSpan.FromSeconds(Timeout),
                    appName: "RuntimeTestsApp.tvOS");
            },
            CopyResults: (runToken, appOutput) => SimCtl.CopyResultsFromSandbox(device.Udid, RuntimeTestsBundleId, runToken, appOutput),
            AfterAppStarted: result => HandleCrashDiagnostics(result, device.Udid, crashLogsBefore, appName: "RuntimeTestsApp.tvOS")));
    }

    // ============================================================
    // Shared Helpers: Device Execution
    // ============================================================

    /// <param name="monoAot">
    /// True for the Mono full-AOT lane. It selects the <c>--platform</c> value handed to the app,
    /// which is what decides whether the NativeAOT-specific skips apply — they must NOT apply here,
    /// this process is Mono. See <c>TestPlatform.DeviceMonoAot</c>.
    /// </param>
    /// <param name="laneLabel">
    /// Result/report label ("Device/NativeAOT" or "Device/MonoAOT"). The label is what
    /// <c>RuntimeBaselinePlatformKey.Resolve</c> maps to a baseline key, and the two lanes map to
    /// SEPARATE keys — <c>device</c> and <c>device_monoaot</c> — in the identity baseline, so each
    /// is graded and auto-ratcheted against its own count-and-identity floor and neither can move
    /// the other's. Their skip sets differ (the CLI-flag-keyed NativeAOT skips do not apply to the
    /// Mono lane), which is why they cannot share one. The ABI grid still declares the NativeAOT
    /// lane only.
    /// </param>
    void RunOnDevice(PhysicalDeviceInfo device, string appPath, bool monoAot = false,
        string laneLabel = "Device/NativeAOT")
    {
        Log.Information("--- Running on physical device ({Lane}) ---", laneLabel);

        var runtimeTestsBundleId = ActivityKitPushToken
            ? ActivityKitPushTokenBundleId
            : RuntimeTestsBundleId;

        // Unified project: the same class inventory serves simulator and device.
        RunRecoveringSuite(new RecoveringSuite(
            LaneLabel: laneLabel, Project: "RuntimeTestsApp", AppName: "RuntimeTestsApp",
            RuntimeIdentifier: "ios-arm64", Device: true,
            PlatformArgs: ["--platform", RuntimeLane.DeviceCoreClr ? "device-coreclr" : monoAot ? "device-monoaot" : "device"],
            Launch: args =>
            {
                DeviceCtl.Install(device.Udid, appPath);
                Log.Information("Launching app on device (timeout: {Timeout}s)...", Timeout);
                // A stall's capture names the app's frames from this build's unstripped images.
                return DeviceCtl.Launch(device.Udid, runtimeTestsBundleId, args, TimeSpan.FromSeconds(Timeout),
                    () => DeviceCtl.UnstrippedAppImages(appPath, DeviceCtl.SymbolSearchBudget));
            },
            CopyResults: (runToken, _) => DeviceCtl.CopyResultsFromSandbox(device.Udid, runtimeTestsBundleId, runToken),
            // The app got far enough to print its banner — cross-check the runtime it actually
            // resolved against the lane we asked for. The structural bundle check
            // (AssertDeviceAppFlavor) proves what we built; this proves what dyld+the runtime did
            // with it on the phone, which is the claim the report ultimately makes.
            AfterAppStarted: result =>
            {
                if (!RuntimeLane.DeviceCoreClr) AssertDeviceRuntimeFlavorMatchesLane(result.Output, monoAot, laneLabel);
            }));
    }

    /// <summary>One platform's resume-on-crash run of a RuntimeTestsApp.</summary>
    /// <param name="LaneLabel">The report label; also the baseline key's source (see <see cref="ReportRuntimeTestResult"/>).</param>
    /// <param name="Project">The app project directory, which holds its <c>TestClasses.g.txt</c> inventory.</param>
    /// <param name="AppName">The app's assembly and executable name.</param>
    /// <param name="PlatformArgs">The leading app arguments (<c>--platform</c> and anything platform-specific).</param>
    /// <param name="Launch">Installs and launches the app with the full argument list.</param>
    /// <param name="CopyResults">Retrieves the JSONL results carrying the given run token, or null. The app's
    /// output is passed so the simulator lane can recover results from the path the app announced.</param>
    /// <param name="AfterAppStarted">Platform checks on a launch that started the app.</param>
    sealed record RecoveringSuite(
        string LaneLabel, string Project, string AppName, string RuntimeIdentifier, bool Device,
        string[] PlatformArgs, Func<string[], LaunchResult> Launch, Func<string, string, string?> CopyResults,
        Action<LaunchResult> AfterAppStarted);

    /// <summary>
    /// Runs the suite, relaunching after a crash or timeout with the interrupted classes excluded
    /// (see <see cref="RuntimeTestAttempts.PlanRecovery"/>), then proves the run's execution lane
    /// per class on .NET 11 and reports. The first product failure stays the run's verdict.
    /// </summary>
    void RunRecoveringSuite(RecoveringSuite suite)
    {
        var inventory = TestClassInventory.Load(BindingTestsDir / suite.Project / "TestClasses.g.txt");

        // Compute eligible class set: full inventory or just the filtered class
        var eligibleClasses = inventory.ClassNames.ToHashSet();
        if (!string.IsNullOrEmpty(ClassFilter))
        {
            var match = eligibleClasses.FirstOrDefault(c =>
                c.Equals(ClassFilter, StringComparison.OrdinalIgnoreCase));
            eligibleClasses = match != null ? new HashSet<string> { match } : new HashSet<string>();
        }

        // On the interpreter lane, the classes that reproduce a runtime defect on purpose run apart,
        // each alone in its own process after the suite, and are graded against their expected
        // outcomes rather than counted: a raw transition the interpreter mishandles can leave state
        // that a later class would inherit. Every other lane runs them as ordinary classes.
        // The set is the interpreter architecture's: a class whose probes are fatal on that engine is
        // excluded outright, and is checked against the inventory instead of run.
        var interpreterControls = RuntimeLane.ExecutionLane(suite.Device) == RuntimeExecutionLane.Interpreter
            ? InterpreterNegativeControls.For(suite.RuntimeIdentifier)
            : null;
        var negativeControls = interpreterControls?.Classes.Where(c => eligibleClasses.Contains(c.ClassName)).ToList() ?? [];
        var exclusions = interpreterControls?.Excluded.Where(e => eligibleClasses.Contains(e.ClassName)).ToList() ?? [];
        var excludeClasses = new HashSet<string>();
        foreach (var className in negativeControls.Select(c => c.ClassName).Concat(exclusions.Select(e => e.ClassName)))
        {
            eligibleClasses.Remove(className);
            excludeClasses.Add(className);
        }
        if (negativeControls.Count > 0)
            Log.Information("{Lane}: running {Classes} as isolated negative controls after the suite.",
                suite.LaneLabel, string.Join(", ", negativeControls.Select(c => c.ClassName)));
        foreach (var exclusion in exclusions)
            Log.Information("{Lane}: not running {Class}: {Reason}.", suite.LaneLabel, exclusion.ClassName, exclusion.Reason);

        // Each resume excludes at least one class that started, so a budget of one relaunch per
        // eligible class (the .NET 11 lanes) always reaches the end of the inventory.
        var maxRetries = RuntimeLane.CrashRecoveryRetries(eligibleClasses.Count);
        var aggregated = new JsonlTestResults();
        var interruptions = new List<RuntimeLaneInterruption>();
        LaunchResult? lastResult = null;

        // Launcher aborts are budgeted SEPARATELY from crash recovery (see RetryKnownLauncherAbort)
        // and extend the loop bound, so an attempt in which the app never started does not consume a
        // crash-recovery retry. Bounded: the abort budget throws well before this can run away.
        // Every stop condition below reads that budget through CrashRecoveryBudget so the loop bound
        // and the give-up points cannot disagree about how many attempts remain.
        var launchAbortCount = 0;
        var stallPending = HarnessStallProbe;
        var attemptDirectory = Path.Combine(Path.GetTempPath(), "swift-bindings-runtime-attempts" + RuntimeEvidenceSuffix(suite.Device), Guid.NewGuid().ToString("N"));
        var attempts = new RuntimeTestAttempts(attemptDirectory);
        Log.Information("Retaining launch attempts in {Directory}", attemptDirectory);

        try
        {
            // A class filter that names only a negative control (or an excluded class) leaves no suite to run.
            var suiteSelected = eligibleClasses.Count > 0 || (negativeControls.Count == 0 && exclusions.Count == 0);
            for (int attempt = 0; suiteSelected && CrashRecoveryBudget.CanAttempt(attempt, maxRetries, launchAbortCount); attempt++)
            {
                if (attempt > 0)
                    Log.Information("--- Resume-on-crash ({Lane}): attempt {Attempt}/{MaxAttempts} (excluding {Count} classes) ---",
                        suite.LaneLabel, attempt + 1, CrashRecoveryBudget.TotalAttempts(maxRetries, launchAbortCount), excludeClasses.Count);

                // Fresh identity token per launch ATTEMPT: the app stamps it into its JSONL, and
                // recovery below refuses any file that doesn't carry it. Per-attempt (not per-run) so
                // a resume attempt that never wrote results cannot be scored using the prior attempt's
                // file — the data container persists across install. This is the site the device
                // false-green was proved on: `devicectl` can fail every launch (CoreDeviceError
                // 10002 / EINVAL) while the sandbox copy keeps returning the previous run's JSONL.
                var runToken = NewRunToken();
                var args = new List<string>(suite.PlatformArgs) { "--run-token", runToken };
                if (FlakeDetect) args.Add("--flake-detect");
                if (Lifetime) args.Add("--lifetime");
                if (RuntimeLane.IsNet11) args.Add("--lane-identity");
                // The deliberate stall goes to the first launch that starts the app (a launcher abort
                // before it does not use it up), so the resumed launches prove the rest of the suite
                // still runs and the stall stays the run's verdict.
                if (stallPending) args.Add(HarnessStallArgument);
                if (!string.IsNullOrEmpty(ClassFilter)) args.AddRange(["--class", ClassFilter]);
                if (excludeClasses.Count > 0)
                    args.AddRange(["--exclude-classes", string.Join(",", excludeClasses)]);

                var attemptEvidence = attempts.RecordLaunch(attempt, runToken, suite.Launch(args.ToArray()));
                var result = attemptEvidence.Launch;
                lastResult = result;
                AssertLiveRuntimeLane(result, suite.Device);

                // Show output
                Log.Information("");
                Log.Information("=== APP OUTPUT ===");
                Log.Information(result.Output);

                // Classify BEFORE any recovery: a launch the launcher aborted produced no test signal at
                // all, so only the separate launcher-abort budget applies.
                if (LaunchDiagnostics.LauncherNeverStartedApp(result))
                {
                    RuntimeTestAttempts.RecordResults(attemptEvidence, null, "not-retrieved-known-prestart-abort");
                    RetryKnownLauncherAbort(result, suite.LaneLabel, ref launchAbortCount);
                    continue;
                }
                stallPending = false;

                suite.AfterAppStarted(result);

                // Try to retrieve JSONL results from the app's sandbox
                JsonlTestResults? runResults = null;
                var jsonlContent = suite.CopyResults(runToken, result.Output);
                RuntimeTestAttempts.RecordResults(attemptEvidence, jsonlContent,
                    jsonlContent == null ? "unavailable-or-token-rejected" : "token-validated");
                if (jsonlContent != null)
                {
                    runResults = JsonlTestResults.Parse(jsonlContent);
                    Log.Information("JSONL results (run {Run}): {Summary}", attempt + 1, runResults.ToString());
                }
                else
                {
                    Log.Debug("JSONL retrieval failed for run {Run}", attempt + 1);
                }

                // Keep only app-emitted JSONL rows in the aggregate. Interrupted-test attribution
                // is derived attempt evidence, not a synthetic app result or a green-recovery claim.
                if (runResults != null) aggregated.Merge(runResults);
                var recovery = RuntimeTestAttempts.PlanRecovery(result, runResults, inventory,
                    eligibleClasses, excludeClasses, attempt, maxRetries, launchAbortCount);
                RuntimeTestAttempts.RecordRecovery(attemptEvidence, recovery);
                Log.Information("Attempt recovery: {Reason}", recovery.Reason);
                if (result.Result is TestResult.Crash or TestResult.Timeout
                    || LaunchDiagnostics.IsIncompleteProductFailure(result.Result, result.Output))
                    interruptions.Add(new RuntimeLaneInterruption(attempt, result.Result.ToString(),
                        recovery.ActiveTest?.ClassName, recovery.ActiveTest?.TestName, attemptEvidence.Directory));
                if (recovery.ActiveTest is { } interrupted)
                    Log.Warning("Interrupted invocation: {Class}.{Test} ({Result}); derived evidence: {Directory}.",
                        interrupted.ClassName, interrupted.TestName, result.Result, attemptEvidence.Directory);
                if (!recovery.Resume) break;
                foreach (var cls in recovery.ClassesToExclude) excludeClasses.Add(cls);
                Log.Warning("Continuing independent classes after {Interrupted}; the original {Result} remains in the final gate.",
                    recovery.ActiveTest is { } t ? $"{t.ClassName}.{t.TestName}" : "an interruption outside any test", result.Result);
            }
        }
        finally
        {
            if (attempts.FirstProductFailure is { } failure)
                Log.Error("Observed product {Result} remains a failed gate; attempt evidence directory: {Directory}.",
                    failure.Result, attemptDirectory);
        }

        var controls = RunNegativeControls(suite, inventory, negativeControls, exclusions, attemptDirectory);

        // The controls' witnesses and rows join the lane-identity proof and the lane report, which
        // shows each class as it ran; they stay out of the suite's verdict below.
        var laneResults = new JsonlTestResults();
        laneResults.Merge(aggregated);
        laneResults.Merge(controls.Results);
        var laneClasses = eligibleClasses.Concat(negativeControls.Select(c => c.ClassName)).ToHashSet(StringComparer.Ordinal);

        if (lastResult is null && controls.LastLaunch is null && exclusions.Count > 0)
        {
            // The filter named only a class this engine excludes: its inventory check is graded,
            // and nothing ran, which the run says rather than passing on.
            ThrowOnNegativeControlProblems(suite, controls);
            throw new InvalidOperationException(
                $"{suite.LaneLabel}: nothing ran: " + string.Join("; ", exclusions.Select(e => $"{e.ClassName} is not run on this engine ({e.Reason})")));
        }

        if (lastResult is null)
        {
            if (HarnessStallProbe)
                throw new InvalidOperationException(
                    $"--harness-stall-probe: {suite.LaneLabel} ran only negative controls, which never stall; pick a --class-filter from the suite.");
            // Only negative controls were selected: their grade is the run's verdict.
            VerifyRuntimeLaneIdentity(suite, inventory, laneClasses, laneResults, interruptions,
                controls.LastLaunch ?? throw new InvalidOperationException($"{suite.LaneLabel}: nothing was selected to run."),
                attemptDirectory);
            ThrowOnNegativeControlProblems(suite, controls);
            return;
        }

        var finalResult = attempts.FinalResult(lastResult);
        var provenLane = VerifyRuntimeLaneIdentity(suite, inventory, laneClasses, laneResults, interruptions, finalResult, attemptDirectory);

        // Report final aggregated result. The run fails on a control problem only after this, so a
        // seed reads the lane proof and the control grades from here, before it writes anything.
        var finalJsonl = aggregated.Tests.Count > 0 ? aggregated : null;
        ReportRuntimeTestResult(finalResult, suite.LaneLabel, finalJsonl,
            new RuntimeIdentitySeedProof(provenLane, inventory.ClassNames, controls.Grades));
        ThrowOnNegativeControlProblems(suite, controls);
    }

    /// <summary>The graded runs of a lane's negative controls.</summary>
    /// <param name="Results">Every control's rows and lane witnesses, for the lane-identity proof.</param>
    /// <param name="Grades">Each control that ran, by class, with the problems its grade found.</param>
    /// <param name="LastLaunch">The last control launch, or null when there were none.</param>
    sealed record NegativeControlRuns(JsonlTestResults Results, IReadOnlyList<string> Problems,
        IReadOnlyDictionary<string, IReadOnlyList<string>> Grades, string? Report, LaunchResult? LastLaunch);

    /// <summary>
    /// Runs each negative control alone in a fresh process and grades it against its expected
    /// outcomes; the attempts are retained under the run's attempt directory and the grades are
    /// written beside the lane report.
    /// </summary>
    NegativeControlRuns RunNegativeControls(RecoveringSuite suite, TestClassInventory inventory,
        IReadOnlyList<NegativeControlClass> controls, IReadOnlyList<NegativeControlExclusion> exclusions, string attemptDirectory)
    {
        var all = new JsonlTestResults();
        var problems = new List<string>();
        var grades = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var lines = new List<string>();
        LaunchResult? last = null;
        if (controls.Count == 0 && exclusions.Count == 0)
            return new NegativeControlRuns(all, problems, grades, null, null);

        foreach (var exclusion in exclusions)
        {
            var grade = InterpreterNegativeControls.GradeExclusion(exclusion, inventory.GetMethods(exclusion.ClassName));
            problems.AddRange(grade);
            grades[exclusion.ClassName] = grade;
            lines.Add($"{exclusion.ClassName}: excluded, {exclusion.Tests.Count} test(s) not run ({exclusion.Reason})" +
                      (grade.Count == 0 ? "" : $"; {grade.Count} problem(s)"));
            foreach (var problem in grade)
                lines.Add($"  PROBLEM {problem}");
        }

        var attempts = new RuntimeTestAttempts(Path.Combine(attemptDirectory, "negative-controls"));
        var launch = 0;
        foreach (var control in controls)
        {
            Log.Information("--- Negative control ({Lane}): {Class}, alone, expected per {Defect} ---",
                suite.LaneLabel, control.ClassName, control.Defect);
            JsonlTestResults? results = null;
            LaunchResult result;
            var launchAbortCount = 0;
            while (true)
            {
                var runToken = NewRunToken();
                var args = new List<string>(suite.PlatformArgs) { "--run-token", runToken, "--class", control.ClassName };
                if (RuntimeLane.IsNet11) args.Add("--lane-identity");
                var evidence = attempts.RecordLaunch(launch++, runToken, suite.Launch(args.ToArray()));
                result = evidence.Launch;
                last = result;
                AssertLiveRuntimeLane(result, suite.Device);
                Log.Information("=== NEGATIVE CONTROL OUTPUT ({Class}) ===", control.ClassName);
                Log.Information(result.Output);
                if (LaunchDiagnostics.LauncherNeverStartedApp(result))
                {
                    RuntimeTestAttempts.RecordResults(evidence, null, "not-retrieved-known-prestart-abort");
                    RetryKnownLauncherAbort(result, $"{suite.LaneLabel} negative control {control.ClassName}", ref launchAbortCount);
                    continue;
                }
                suite.AfterAppStarted(result);
                var jsonl = suite.CopyResults(runToken, result.Output);
                RuntimeTestAttempts.RecordResults(evidence, jsonl, jsonl == null ? "unavailable-or-token-rejected" : "token-validated");
                results = jsonl == null ? null : JsonlTestResults.Parse(jsonl);
                break;
            }
            if (results != null)
                all.Merge(results);

            var grade = InterpreterNegativeControls.Grade(control, inventory.GetMethods(control.ClassName), results, result.Result);
            if (grade.Count > 0 && result.HungStacks is { } hung)
                grade = [.. grade.Take(grade.Count - 1), $"{grade[^1]}; {hung.Describe()}"];
            problems.AddRange(grade);
            grades[control.ClassName] = grade;
            lines.Add($"{control.ClassName} ({control.Defect}): {(grade.Count == 0 ? "as expected" : $"{grade.Count} problem(s)")}, process {result.Result}");
            foreach (var expectation in control.Tests)
            {
                var row = results?.Tests.LastOrDefault(t => t.ClassName == control.ClassName && t.TestName == expectation.TestName);
                lines.Add($"  {expectation.TestName}: expected {expectation.Status}, recorded {row?.Status ?? "nothing"}" +
                          (row?.Error is { } error ? $" ({error})" : ""));
            }
            foreach (var problem in grade)
                lines.Add($"  PROBLEM {problem}");
        }

        string? report = null;
        if (RuntimeLane.ExecutionLane(suite.Device) is { } claimed)
        {
            var engine = RuntimeLane.Engine(suite.Device);
            var configuration = RuntimeLane.BuildConfiguration(suite.Device, false);
            var reportDir = RootDirectory / "artifacts" / "runtime-lanes" /
                RuntimeLaneReport.Slug(suite.LaneLabel, BtFramework, engine, configuration);
            Directory.CreateDirectory(reportDir);
            report = reportDir / "negative-controls.txt";
            File.WriteAllLines(report, new[] { $"Negative controls on {suite.LaneLabel} ({claimed}); attempts: {Path.Combine(attemptDirectory, "negative-controls")}" }.Concat(lines));
        }
        foreach (var line in lines)
            Log.Information("{Line}", line);
        return new NegativeControlRuns(all, problems, grades, report, last);
    }

    static void ThrowOnNegativeControlProblems(RecoveringSuite suite, NegativeControlRuns controls)
    {
        if (controls.Problems.Count == 0)
            return;
        foreach (var problem in controls.Problems)
            Log.Error("Negative control: {Problem}", problem);
        throw new InvalidOperationException(
            $"{suite.LaneLabel}: {controls.Problems.Count} negative-control problem(s); see {controls.Report ?? "the lines above"}.");
    }

    /// <summary>
    /// Proves, per test class, that a .NET 11 lane ran the way it claims (interpreter, ReadyToRun or
    /// NativeAOT), writes the lane report, and fails the run on any disagreement. Runs before the
    /// result is graded, so a mislabeled run can never move a baseline.
    /// </summary>
    /// <returns>The lane every class proved, or null when there was nothing to prove: a .NET 10 lane,
    /// or a run in which no class started.</returns>
    RuntimeExecutionLane? VerifyRuntimeLaneIdentity(RecoveringSuite suite, TestClassInventory inventory, IReadOnlySet<string> eligible,
        JsonlTestResults aggregated, IReadOnlyList<RuntimeLaneInterruption> interruptions, LaunchResult finalResult,
        string attemptDirectory)
    {
        if (RuntimeLane.ExecutionLane(suite.Device) is not { } claimed)
            return null;
        var engine = RuntimeLane.Engine(suite.Device);
        var configuration = RuntimeLane.BuildConfiguration(suite.Device, false);

        // The crossgen2 map of this app build, if it ran crossgen2. Only CoreCLR builds do; a map
        // beside a NativeAOT build is itself a contradiction the verdict reports.
        var objRoot = BindingTestsDir / suite.Project / "obj" / engine / configuration;
        var maps = Directory.Exists(objRoot)
            ? Directory.GetFiles(objRoot, $"{suite.AppName}.r2r.map.csv", SearchOption.AllDirectories)
                .Where(p => p.Split(Path.DirectorySeparatorChar).Contains(suite.RuntimeIdentifier)).ToArray()
            : [];
        if (maps.Length > 1)
            throw new InvalidOperationException($"{suite.LaneLabel}: {maps.Length} crossgen2 maps for {suite.AppName} under {objRoot}; expected at most one.");
        var mapPath = maps.SingleOrDefault();
        var map = mapPath == null ? null : SwiftBindings.InterpIdentity.ReadyToRunInventory.ParseMapCsv(File.ReadAllText(mapPath));

        var inventoryClasses = inventory.ClassNames.ToHashSet(StringComparer.Ordinal);
        var classesWithResults = aggregated.Tests.Select(t => RuntimeLaneReport.AttributedClass(t, inventoryClasses.Contains))
            .Where(inventoryClasses.Contains).Distinct(StringComparer.Ordinal).ToList();
        var witnesses = RuntimeLaneIdentity.Symbolicate(aggregated.LaneWitnesses,
            image => UnstrippedImageSymbols(objRoot, suite.RuntimeIdentifier, image));
        var evidence = new RuntimeLaneEvidence(suite.AppName, classesWithResults, witnesses, map);
        var verdict = RuntimeLaneIdentity.Verify(claimed, evidence);
        var mislabels = RuntimeLaneIdentity.Mislabels(claimed, evidence).Where(v => v.Accepted).Select(v => v.Claimed).ToList();

        var report = RuntimeLaneReport.Build(suite.LaneLabel, $"{BtFramework}/{engine}/{configuration}", claimed, verdict,
            mislabels, mapPath, map?.BodiesFor(suite.AppName), eligible, aggregated, interruptions, finalResult.Result.ToString(),
            attemptDirectory, witnesses);
        var reportDir = RootDirectory / "artifacts" / "runtime-lanes" /
            RuntimeLaneReport.Slug(suite.LaneLabel, BtFramework, engine, configuration);
        Directory.CreateDirectory(reportDir);
        File.WriteAllText(reportDir / "lane-report.json", report.ToJson());
        File.WriteAllText(reportDir / "lane-report.txt", report.ToText());
        File.WriteAllText(Path.Combine(attemptDirectory, "lane-report.json"), report.ToJson());
        Log.Information("Lane report: {Path}", reportDir / "lane-report.txt");

        // A run that died before any class started has no lane evidence; its crash or launch
        // failure is the verdict, reported below.
        if (classesWithResults.Count == 0 && aggregated.LaneWitnesses.Count == 0 && finalResult.Result != TestResult.Success)
        {
            Log.Warning("{Lane}: no class ran, so there is no lane evidence to verify.", suite.LaneLabel);
            return null;
        }

        if (mislabels.Count > 0)
            throw new InvalidOperationException(
                $"{suite.LaneLabel}: the lane evidence is also accepted as {string.Join(", ", mislabels)}, so it cannot tell the lanes apart. Report: {reportDir}.");
        if (!verdict.Accepted)
        {
            foreach (var problem in verdict.Problems)
                Log.Error("Lane identity: {Problem}", problem);
            throw new InvalidOperationException(
                $"{suite.LaneLabel}: the run did not prove it ran {claimed} ({verdict.Problems.Count} problem(s)). Report: {reportDir}.");
        }
        Log.Information("Lane identity: {Count} classes proved {Lane}; app bodies in the composite: {Bodies}.",
            verdict.ByClass.Count, claimed, map?.BodiesFor(suite.AppName).ToString() ?? "no crossgen2 map");
        return claimed;
    }

    /// <summary>
    /// The symbol table of the build's unstripped copy of a bundled image, or null when there is none.
    /// The SDK wraps each runtime dylib of a device app in a framework under <c>dylibtoframework/</c>
    /// and the ReadyToRun composite under <c>r2rframework/</c>, before packaging strips the app.
    /// A simulator app bundles <c>libcoreclr.dylib</c> loose and unstripped, so its own lookup stands.
    /// </summary>
    static IReadOnlyList<ImageSymbol>? UnstrippedImageSymbols(AbsolutePath objRoot, string runtimeIdentifier, string image)
    {
        if (!Directory.Exists(objRoot) || image.Contains(Path.DirectorySeparatorChar) || image is "?" or "")
            return null;
        var copies = Directory.GetFiles(objRoot, image, SearchOption.AllDirectories).Where(p =>
        {
            var segments = p.Split(Path.DirectorySeparatorChar);
            return segments.Length >= 3 && segments.Contains(runtimeIdentifier)
                && segments[^2] == image + ".framework"
                && segments[^3] is "dylibtoframework" or "r2rframework";
        }).ToArray();
        if (copies.Length != 1)
        {
            if (copies.Length > 1)
                Log.Warning("Lane identity: {Count} unstripped copies of {Image} under {Root}; not resolving its symbols.", copies.Length, image, objRoot);
            return null;
        }
        var nm = ProcessTasks.StartProcess("/usr/bin/xcrun", $"nm -n --defined-only \"{copies[0]}\"", logOutput: false);
        nm.AssertZeroExitCode();
        return RuntimeLaneIdentity.ParseNmSymbols(string.Join('\n',
            nm.Output.Where(o => o.Type == OutputType.Std).Select(o => o.Text)));
    }

    // ============================================================
    // Shared Helpers: macOS Execution
    // ============================================================

    void RunOnMacOS(ApplePlatform platform)
    {
        Log.Information("--- Running on {Label} ---", platform.RunUnderRosetta ? "macOS x64 (Rosetta)" : "macOS");

        // Desktop hosts use the simulator skip policy; the live banner identifies the engine.
        // Pass --results-path so JSONL is written outside the .app bundle
        // (writing inside would invalidate the code signature seal).
        var macResultsDir = (AbsolutePath)Path.GetTempPath() / $"swift-bindings-macos-results-{platform.Rid}{RuntimeEvidenceSuffix()}";
        Directory.CreateDirectory(macResultsDir);
        // Remove stale JSONL so a crash doesn't report a previous run's results.
        var staleJsonl = macResultsDir / "test-results.jsonl";
        if (File.Exists(staleJsonl)) File.Delete(staleJsonl);
        // Belt-and-braces alongside the delete above: the delete is on a host-local path and throws
        // loudly if it fails, but the token check below is what actually proves the file we read was
        // written by THIS launch rather than left behind.
        var runToken = NewRunToken();
        var argList = new List<string>
            { "--platform", "simulator", "--results-path", macResultsDir.ToString(), "--run-token", runToken };
        if (FlakeDetect) argList.Add("--flake-detect");
        if (Lifetime) argList.Add("--lifetime");
        if (HarnessStallProbe) argList.Add(HarnessStallArgument);
        if (!string.IsNullOrEmpty(ClassFilter)) { argList.Add("--class"); argList.Add(ClassFilter); }

        Log.Information("Launching RuntimeTestsApp.Mac{Mode} (timeout: {Timeout}s)...",
            platform.RunUnderRosetta ? " under Rosetta (arch -x86_64)" : "", Timeout);

        // net10.0-macos produces a .app bundle — launch the native executable
        // directly instead of `dotnet run`.
        var macExe = BindingTestsDir / "RuntimeTestsApp.Mac" / RuntimeLane.AppBinDirectory(false) / BtConfiguration /
            $"{BtFramework}-macos" / platform.Rid! / "RuntimeTestsApp.Mac.app" /
            "Contents" / "MacOS" / "RuntimeTestsApp.Mac";
        StampOrCheckRuntimeApp(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(macExe)!, "../..")));
        var macAttempts = new RuntimeTestAttempts(Path.Combine(Path.GetTempPath(),
            "swift-bindings-runtime-attempts" + RuntimeEvidenceSuffix(), Guid.NewGuid().ToString("N")));
        var result = macAttempts.RecordLaunch(0, runToken,
            LaunchHostApp(macExe, argList, platform.RunUnderRosetta, TimeSpan.FromSeconds(Timeout))).Launch;

        Log.Information("");
        Log.Information("=== APP OUTPUT ===");
        Log.Information(result.Output);

        // JSONL is written to --results-path (temp dir outside the .app bundle).
        JsonlTestResults? jsonlResults = null;
        var macJsonlPath = macResultsDir / "test-results.jsonl";
        if (File.Exists(macJsonlPath))
        {
            jsonlResults = ValidateRunToken(JsonlTestResults.ParseFile(macJsonlPath), runToken, "macOS");
            if (jsonlResults != null)
                Log.Information("JSONL results: {Summary}", jsonlResults.ToString());
        }

        ReportRuntimeTestResult(result, platform.RunUnderRosetta ? "macOS x64" : "macOS", jsonlResults);
    }

    // Builds the ProcessStartInfo to launch a host test exe, optionally wrapping
    // it in `arch -x86_64` so the Mono-x86_64 slice runs under Rosetta on an
    // Apple Silicon host. ArgumentList (not a flat Arguments string) keeps paths
    // with spaces correct across both the direct and Rosetta-wrapped forms.
    static ProcessStartInfo BuildHostLaunchStartInfo(AbsolutePath exe, List<string> args, bool underRosetta)
    {
        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (underRosetta)
        {
            psi.FileName = "arch";
            psi.ArgumentList.Add("-x86_64");
            psi.ArgumentList.Add(exe.ToString());
        }
        else
        {
            psi.FileName = exe;
        }
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        return psi;
    }

    void RunOnCatalyst(ApplePlatform platform)
    {
        var laneLabel = platform.RunUnderRosetta ? "Mac Catalyst x64" : "Mac Catalyst";
        Log.Information("--- Running on {Label} ---", platform.RunUnderRosetta ? "Mac Catalyst x64 (Rosetta)" : "Mac Catalyst");

        // Catalyst uses the simulator skip policy; the live banner identifies the engine.
        // Pass --results-path so JSONL is written outside the .app bundle.
        var catalystResultsDir = (AbsolutePath)Path.GetTempPath() / $"swift-bindings-catalyst-results-{platform.Rid}{RuntimeEvidenceSuffix()}";
        Directory.CreateDirectory(catalystResultsDir);
        var jsonlPath = catalystResultsDir / "test-results.jsonl";

        // net10.0-maccatalyst produces a .app bundle — launch the native executable
        // directly instead of `dotnet run`.
        var catalystExe = BindingTestsDir / "RuntimeTestsApp.MacCatalyst" / RuntimeLane.AppBinDirectory(false) / BtConfiguration /
            $"{BtFramework}-maccatalyst" / platform.Rid! / "RuntimeTestsApp.MacCatalyst.app" /
            "Contents" / "MacOS" / "RuntimeTestsApp.MacCatalyst";
        StampOrCheckRuntimeApp(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(catalystExe)!, "../..")),
            interpreter: CatalystUsesInterpreter(platform));

        // The same resume-on-crash suite as the simulator and device: on the interpreter lane the
        // negative controls run apart and are graded, and .NET 11 proves its lane per class.
        RunRecoveringSuite(new RecoveringSuite(
            LaneLabel: laneLabel, Project: "RuntimeTestsApp.MacCatalyst", AppName: "RuntimeTestsApp.MacCatalyst",
            RuntimeIdentifier: platform.Rid!, Device: false,
            PlatformArgs: ["--platform", "simulator", "--results-path", catalystResultsDir.ToString()],
            Launch: args =>
            {
                // A launch that writes nothing must not be scored from a previous launch's file.
                if (File.Exists(jsonlPath)) File.Delete(jsonlPath);
                Log.Information("Launching RuntimeTestsApp.MacCatalyst{Mode} (timeout: {Timeout}s)...",
                    platform.RunUnderRosetta ? " under Rosetta (arch -x86_64)" : "", Timeout);
                return LaunchHostApp(catalystExe, args, platform.RunUnderRosetta, TimeSpan.FromSeconds(Timeout));
            },
            CopyResults: (runToken, _) => ReadHostResults(jsonlPath, runToken, laneLabel),
            AfterAppStarted: _ => { }));
    }

    /// <summary>
    /// The JSONL a host-launched app wrote, when it carries this launch's run token; null otherwise.
    /// </summary>
    static string? ReadHostResults(AbsolutePath jsonlPath, string runToken, string laneLabel)
    {
        if (!File.Exists(jsonlPath))
            return null;
        var content = File.ReadAllText(jsonlPath);
        if (JsonlTestResults.HasMatchingRunToken(content, runToken))
            return content;
        Log.Warning("{Lane}: {Path} does not carry this launch's run token; ignoring it.", laneLabel, jsonlPath);
        return null;
    }

    /// <summary>
    /// Launches a host executable (the binary inside a Mac Catalyst or macOS .app), natively or
    /// under Rosetta, and waits until it has flushed its results and reported, exits, or times out.
    /// </summary>
    static LaunchResult LaunchHostApp(AbsolutePath exe, IReadOnlyList<string> args, bool underRosetta, TimeSpan timeout)
    {
        var output = new ConcurrentQueue<string>();
        using var process = new Process();
        process.StartInfo = BuildHostLaunchStartInfo(exe, args.ToList(), underRosetta);
        process.OutputDataReceived += (_, e) => { if (e.Data != null) output.Enqueue(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) output.Enqueue(e.Data); };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var sw = Stopwatch.StartNew();
        var testResult = TestResult.Timeout;
        bool resultsFlushed = false;

        while (sw.Elapsed < timeout)
        {
            if (process.HasExited)
            {
                Thread.Sleep(100);
                var text = string.Join("\n", output);
                resultsFlushed = text.Contains("RESULTS FLUSHED");
                // Final classification runs after redirected readers have drained.
                testResult = TestResult.LaunchFailure;
                break;
            }

            var currentText = string.Join("\n", output);
            if (currentText.Contains("RESULTS FLUSHED"))
            {
                resultsFlushed = true;
                if (currentText.Contains("TEST SUCCESS")) { testResult = TestResult.Success; break; }
                if (currentText.Contains("TEST FAILURE")) { testResult = TestResult.Failure; break; }
            }

            Thread.Sleep(250);
        }

        // Out of budget with the app still running: take its stacks before the kill. Under
        // Rosetta `arch` execs the app in place, so the PID is the app's either way.
        HungProcessStacks? hungStacks = null;
        if (testResult == TestResult.Timeout && !process.HasExited)
        {
            Log.Warning("Launch budget ran out with {App} (pid {Pid}) still running; taking its stacks before the kill...",
                exe.Name, process.Id);
            hungStacks = HungProcessSampler.CaptureHost($"{exe.Name}{(underRosetta ? " under Rosetta" : "")}", process.Id);
            Log.Warning("Hung-app stacks: {Outcomes}",
                string.Join(", ", hungStacks.Samples.Select(s => $"#{s.Index} {s.Outcome}")));
        }

        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); }
            catch { }
        }

        // Match simulator/device: bound process exit, then drain redirected async callbacks.
        try
        {
            if (process.WaitForExit(5000)) process.WaitForExit();
        }
        catch { /* Best-effort drain; preserve the observed stop reason. */ }
        var finalOutput = string.Join("\n", output);
        resultsFlushed |= finalOutput.Contains("RESULTS FLUSHED", StringComparison.Ordinal);
        testResult = LaunchDiagnostics.ClassifyFinalOutput(testResult, finalOutput);
        int? exitCode = null;
        try { if (process.HasExited) exitCode = process.ExitCode; } catch { }

        return new LaunchResult(testResult, finalOutput, exitCode, null, resultsFlushed, hungStacks);
    }

    // ============================================================
    // Crash Diagnostics
    // ============================================================

    // appName identifies which app's crash logs to look at. CountCrashLogs and
    // FindLatestCrashLog glob `{appName}*.ips`, which is a prefix match — so
    // "RuntimeTestsApp" cross-contaminates with "RuntimeTestsApp.tvOS". Callers
    // MUST pass the exact basename of the app they launched.
    void HandleCrashDiagnostics(LaunchResult result, string simulatorUdid, int crashLogsBefore, string appName)
    {
        if (!LaunchDiagnostics.ShouldInspectTermination(result.Result, result.Output))
            return;

        // Check crash log count delta
        var crashLogsAfter = SimCtl.CountCrashLogs(appName);
        if (crashLogsAfter > crashLogsBefore)
        {
            var crashLog = SimCtl.FindLatestCrashLog(appName);
            if (crashLog != null)
            {
                Log.Error("Crash log detected: {Path}", crashLog);
                try
                {
                    var crashContent = File.ReadAllLines(crashLog).Take(30);
                    foreach (var line in crashContent)
                        Log.Error("  {Line}", line);
                }
                catch { }
            }
        }

        // Read device log for crash evidence
        var deviceLog = SimCtl.ReadLog(simulatorUdid, TimeSpan.FromMinutes(3), appName);
        if (!string.IsNullOrEmpty(deviceLog))
        {
            var isMonoJitCrash = SimCtl.IsMonoJitCrash(deviceLog) ||
                SimCtl.IsMonoJitCrash(result.Output);

            if (isMonoJitCrash)
            {
                Log.Error("");
                Log.Error("=== DEVICE LOG (crash evidence) ===");
                var crashLines = deviceLog.Split('\n')
                    .Where(l => l.Contains("crash", StringComparison.OrdinalIgnoreCase) ||
                                l.Contains("assert", StringComparison.OrdinalIgnoreCase) ||
                                l.Contains("abort", StringComparison.OrdinalIgnoreCase) ||
                                l.Contains("exc_bad", StringComparison.OrdinalIgnoreCase) ||
                                l.Contains("jit-info", StringComparison.OrdinalIgnoreCase) ||
                                l.Contains("ReleaseHandle") ||
                                l.Contains("SIGABRT") ||
                                l.Contains("fatal", StringComparison.OrdinalIgnoreCase))
                    .TakeLast(10);
                foreach (var line in crashLines)
                    Log.Error("  {Line}", line);

                var passCount = result.Output.Split('\n')
                    .Count(l => l.Contains("[PASS]"));
                Log.Error("");
                Log.Error("Mono JIT crash detected on simulator ({PassCount} tests passed before crash).", passCount);
                Log.Error("This crash is a regression — diagnose the root cause.");
            }
            else if (deviceLog.Contains("EXC_BAD_ACCESS") || deviceLog.Contains("SIGABRT"))
            {
                Log.Warning("");
                Log.Warning("=== DEVICE LOG (last 3 min, {AppName}) ===", appName);
                var logLines = deviceLog.Split('\n').TakeLast(30);
                foreach (var line in logLines)
                    Log.Warning("  {Line}", line);
            }
        }

        // Extract partial results from output before crash
        var failCount = result.Output.Split('\n')
            .Count(l => l.Contains("[FAIL]") && l.Contains("ms)"));
        var passCountFinal = result.Output.Split('\n')
            .Count(l => l.Contains("[PASS]"));

        if (failCount > 0)
        {
            Log.Error("{FailCount} test(s) failed before crash ({PassCount} passed).", failCount, passCountFinal);
            var failingTests = result.Output.Split('\n')
                .Where(l => l.Contains("[FAIL]") && l.Contains("ms)"));
            foreach (var test in failingTests)
                Log.Error("  {Test}", test.Trim());
        }
    }

    // ============================================================
    // Result Reporting
    // ============================================================

    /// <param name="seedProof">What the run proved about its lane and its negative controls; null for
    /// a lane that proves neither (macOS). Read only by a .NET 11 seed.</param>
    void ReportRuntimeTestResult(LaunchResult result, string platform, JsonlTestResults? jsonlResults = null,
        RuntimeIdentitySeedProof? seedProof = null)
    {
        AssertLiveRuntimeLane(result, device: platform.StartsWith("Device/", StringComparison.Ordinal));
        if (RuntimeLane.IsNet11)
            Log.Information("Runtime lane: {Framework}/{Engine}/{Configuration} ({Platform})", BtFramework,
                RuntimeLane.Engine(platform.StartsWith("Device/", StringComparison.Ordinal)),
                RuntimeLane.BuildConfiguration(platform.StartsWith("Device/", StringComparison.Ordinal), MonoAot), platform);
        // Log JSONL-derived counts if available
        if (jsonlResults != null)
        {
            Log.Information("");
            Log.Information("=== JSONL TEST COUNTS ({Platform}) ===", platform);
            Log.Information("  Pass:  {Pass}", jsonlResults.PassCount);
            Log.Information("  Fail:  {Fail}", jsonlResults.FailCount);
            Log.Information("  Skip:  {Skip}", jsonlResults.SkipCount);
            Log.Information("  Crash: {Crash}", jsonlResults.CrashCount);
            Log.Information("  Done:  {Done}", jsonlResults.Done);

            // Report explicit crash rows if supplied; current app recovery does not synthesize them.
            var crashedClasses = jsonlResults.CrashedClasses;
            if (crashedClasses.Count > 0)
            {
                Log.Warning("  Crashed classes ({Count}):", crashedClasses.Count);
                foreach (var cls in crashedClasses)
                {
                    var crashCount = jsonlResults.Tests.Count(t => t.ClassName == cls && t.Status == "crash");
                    Log.Warning("    - {Class} ({Count} methods crashed)", cls, crashCount);
                }
            }
        }

        // ABI coverage grid: stash this platform's results under its runtime key. The merged grid
        // (sim+device) is rendered + gated once after the full platform loop in the BindingTests
        // target (RunMergedAbiGridReport), not per-platform — so a cell is green only when it
        // passes on every declared+exercised runtime. Stashing here (before the verdict switch
        // that throws on Failure/Crash) captures crash-recovery-merged results for the grid.
        if (AbiGrid)
            StashAbiGridResults(platform, jsonlResults);

        // Live interruptions are retained in RuntimeTestAttempts, independently of JSONL rows.
        // The current app emits pass/fail/skip only. Keep the defensive rejection of an explicit
        // crash row if supplied, but do not describe those rows as current recovery output or
        // replace the observed Crash/Timeout disposition with a synthetic aggregate verdict.
        var effectiveResult = result.Result;
        if (effectiveResult == TestResult.Success && jsonlResults != null && jsonlResults.CrashCount > 0)
        {
            Log.Error("{Crash} crashed test(s) recorded — a crash is never a passing result (Finding 27).",
                jsonlResults.CrashCount);
            effectiveResult = TestResult.Failure;
        }

        // App-emitted failure rows in an aggregate remain positive failure evidence even if a
        // later launch reports success. Interrupted-run console evidence is retained separately
        // by RuntimeTestAttempts; its first product failure also survives without any JSONL row.
        // There is no --permissive escape for a recorded failure.
        if (effectiveResult == TestResult.Success && jsonlResults != null && jsonlResults.FailCount > 0)
        {
            Log.Error("{Fail} failed test(s) recorded — refusing to certify a green run with a recorded failure.",
                jsonlResults.FailCount);
            effectiveResult = TestResult.Failure;
        }

        // Finding 27: a green verdict with no JSONL artifact rests on the console "TEST SUCCESS"
        // string alone — exactly the channel a teardown crash after the marker would still print.
        // Require the structured results to certify a green run, unless the operator explicitly
        // opted into --permissive (local exploration only).
        if (effectiveResult == TestResult.Success && jsonlResults == null && (!Permissive || RuntimeLane.IsNet11))
        {
            Log.Error("Runtime tests reported success for {Platform} but produced no JSONL results artifact; " +
                "refusing to certify a green run on the console marker alone (only legacy lanes allow --permissive to override).",
                platform);
            effectiveResult = TestResult.Failure;
        }

        // A retrieved prefix can contain only passes while the completed console reports
        // success. Without the structured done record it cannot qualify or seed a baseline.
        if (effectiveResult == TestResult.Success && jsonlResults != null && !jsonlResults.Done)
        {
            Log.Error("Runtime tests reported success for {Platform} but the JSONL results are incomplete; " +
                "refusing to certify or record a baseline from a partial artifact.", platform);
            effectiveResult = TestResult.Failure;
        }

        // The probe proves the capture only through a stall. Any other ending, a pass above all
        // (a filtered class whose tests all skip never reaches the stall), fails the run.
        // An app that crashed while it was being sampled did stall; its stacks are named, and the
        // run still fails, since the stall exit was never observed.
        if (HarnessStallProbe && effectiveResult != TestResult.Timeout)
            throw new Exception(result.HungStacks is { } probeStacks
                ? $"--harness-stall-probe: the {platform} run ended as {effectiveResult} after its stacks were taken, " +
                  $"not as a stall; {probeStacks.Describe()}"
                : $"--harness-stall-probe: the {platform} run ended as {effectiveResult}, not as a stall, " +
                  "so the hung-app capture was not exercised; pick a --class-filter whose first test runs.");
        // A stall proves the capture only when the capture read the threads: a sample that ran but
        // took no backtrace is not a proof, and the probe says which samples fell short.
        if (HarnessStallProbe && HungProcessSampler.StallProbeShortfall(result.HungStacks) is { } shortfall)
            throw new Exception($"--harness-stall-probe: the {platform} run stalled, but the capture is not a proof: {shortfall}");

        Log.Information("");
        Log.Information("=========================================");
        switch (effectiveResult)
        {
            case TestResult.Success:
                Log.Information(" RUNTIME TESTS PASSED ({Platform})", platform);
                Log.Information("=========================================");
                if (jsonlResults != null)
                    CompareRuntimeBaseline(platform, jsonlResults, seedProof);
                break;

            case TestResult.Failure:
                Log.Information(" RUNTIME TESTS FAILED ({Platform})", platform);
                Log.Information("=========================================");
                // An interrupted run may have only pass rows, even after recovery. Its
                // product failure must neither write baselines nor be masked by a floor error.
                throw new Exception($"Runtime tests failed ({platform})");

            case TestResult.Crash:
                Log.Information(" RUNTIME TESTS CRASHED ({Platform})", platform);
                Log.Information("=========================================");
                // A launch can stall, have its stacks taken, then crash before the kill.
                throw new Exception($"Runtime tests crashed ({platform})" +
                    (result.HungStacks is { } stacks ? $"; {stacks.Describe()}" : ""));

            case TestResult.LaunchFailure:
                Log.Information(" RUNTIME TESTS LAUNCH FAILURE ({Platform})", platform);
                Log.Information("=========================================");
                throw new Exception($"Runtime tests launch failure ({platform})");

            case TestResult.Timeout:
                Log.Information(" RUNTIME TESTS TIMEOUT ({Platform})", platform);
                Log.Information("=========================================");
                throw new Exception($"Runtime tests timed out ({platform}); " +
                    (result.HungStacks?.Describe() ?? "no hung-process stacks were taken"));
        }

        // The ABI grid gate is enforced once after the full platform loop (FinalizeAbiGridGate in
        // the BindingTests target), not per-platform — the merged sim+device grid can only be
        // graded after every requested runtime has run and stashed its results.
    }

    /// <summary>
    /// Compares JSONL results against the runtime tests baseline.
    /// Fails if pass count drops, warns + auto-updates if pass count increases.
    /// Skipped entirely for smoke-enabled runs (see the early return) — their pass count
    /// includes opt-in Apple-framework classes and is not comparable to the no-smoke baseline.
    /// </summary>
    void CompareNet11RuntimeBaseline(string platform, JsonlTestResults results, RuntimeIdentitySeedProof? seedProof)
    {
        var (platformKey, rid, device) = platform switch
        {
            "Simulator" => ("simulator", "iossimulator-arm64", false),
            "Device/NativeAOT" => ("device", "ios-arm64", true),
            "Device/CoreCLR" => ("device", "ios-arm64", true),
            "macOS" => ("macos", "osx-arm64", false),
            "macOS x64" => ("macos", "osx-x64", false),
            "Mac Catalyst" => ("maccatalyst", "maccatalyst-arm64", false),
            "Mac Catalyst x64" => ("maccatalyst", "maccatalyst-x64", false),
            "tvOS Simulator" => ("tvos_simulator", "tvossimulator-arm64", false),
            _ => throw new InvalidOperationException($"Unknown .NET 11 runtime lane: {platform}.")
        };
        var key = RuntimeLane.BaselineKey(platformKey, rid, device);
        var path = BaselinesDir / RuntimeLane.IdentityBaselineFile;
        if (SeedRuntimeIdentityBaseline)
        {
            SeedNet11RuntimeBaseline(platform, key, RuntimeLane.ReleaseSiblingKey(platformKey, rid, device), rid, path,
                results, device, platformKey == "macos", seedProof);
            return;
        }
        if (ReusedAppUngraded || !string.IsNullOrEmpty(ClassFilter))
        {
            Log.Warning("UNQUALIFIED runtime lane {Key}: partial or unverified reused-app run; no runtime baseline was graded.", key);
            return;
        }
        var baseline = RuntimeIdentityBaseline.Load(path);
        if (!baseline.Platforms.ContainsKey(key))
        {
            var message = $"UNQUALIFIED runtime lane {key}: no reviewed .NET 11 identity baseline in {path}. " +
                "The .NET 10/Mono baselines cannot qualify this lane.";
            if (!AllowUnqualifiedRuntime)
                throw new InvalidOperationException(message + " Use --allow-unqualified-runtime only for explicit functional bring-up.");
            Log.Warning("{Message}", message);
            return;
        }
        baseline.GetRequiredCounts(key);
        var comparison = baseline.Compare(key, results.Tests.Select(t =>
            new RuntimeIdentityBaseline.TestRecord(t.ClassName, t.TestName, t.Status, t.Error ?? "")).ToList());
        if (comparison.Regressions.Count > 0)
            throw new InvalidOperationException($".NET 11 runtime identity regression for {key}: {string.Join("; ", comparison.Regressions)}");
        Log.Information("Qualified runtime baseline matched: {Key} (read-only).", key);
    }

    /// <summary>
    /// Writes one .NET 11 lane's identity floor from a full, freshly built, green run. Same
    /// replacement semantics as the .NET 10 seed: the entry is the lane's whole count and skip set.
    /// A Debug (interpreter) lane must also carry the run's proof and may not lower its floor without
    /// a justification (<see cref="RuntimeIdentitySeedPolicy"/>). Every check runs before the write.
    /// The profile launcher copies the file back to the checkout once Nuke succeeds.
    /// </summary>
    /// <param name="releaseKey">The lane's Release floor, the reference a Debug floor is checked against.</param>
    void SeedNet11RuntimeBaseline(string platform, string key, string releaseKey, string rid, string path, JsonlTestResults results,
        bool device, bool macOS, RuntimeIdentitySeedProof? proof)
    {
        var configuration = RuntimeLane.BuildConfiguration(device, MonoAot);
        if (RuntimeLane.IdentitySeedRefusal(ProfileContext.IsIsolated, configuration, macOS) is { } refusal)
            throw new InvalidOperationException($"Cannot seed {key}: {refusal}");
        if (ReusedAppUngraded || !string.IsNullOrEmpty(ClassFilter))
            throw new InvalidOperationException(
                $"Cannot seed {key} from a partial or unverified reused-app run; drop --class-filter and --skip-build.");
        if (results.CrashCount != 0 || results.FailCount != 0)
            throw new InvalidOperationException($"Cannot seed runtime identity baseline for {platform} from a failing run.");
        var interpreterControls = InterpreterNegativeControls.For(rid);
        if (RuntimeIdentitySeedPolicy.ProofRefusals(configuration, proof, interpreterControls) is { Count: > 0 } unproven)
        {
            foreach (var reason in unproven)
                Log.Error("Seed proof ({Key}): {Reason}", key, reason);
            throw new InvalidOperationException($"Cannot seed {key}: the run does not qualify a Debug floor: {string.Join("; ", unproven)}.");
        }

        var baseline = RuntimeIdentityBaseline.Load(path);
        var entry = RuntimeIdentityBaseline.FromResults(results.Tests
            .Select(t => new RuntimeIdentityBaseline.TestRecord(t.ClassName, t.TestName, t.Status, t.Error ?? ""))
            .ToList());
        var justification = string.IsNullOrWhiteSpace(IdentityFloorJustification) ? null : IdentityFloorJustification.Trim();
        if (configuration == "Debug")
        {
            if (!baseline.Platforms.ContainsKey(releaseKey))
                throw new InvalidOperationException(
                    $"Cannot seed {key}: a Debug floor is checked against its Release floor, and {releaseKey} has none; seed the Release lane first.");
            var lowerings = RuntimeIdentitySeedPolicy.Lowerings(entry, baseline.Platforms.GetValueOrDefault(key),
                baseline.Platforms.GetValueOrDefault(releaseKey), interpreterControls.TestsOutsideSuite);
            foreach (var lowering in lowerings)
                Log.Warning("Floor lowering ({Key}): {Lowering}", key, lowering);
            if (lowerings.Count > 0 && justification == null)
                throw new InvalidOperationException(
                    $"Cannot seed {key}: the floor would be lower than the floors it is checked against ({lowerings.Count} lowering(s): " +
                    $"{string.Join("; ", lowerings)}). Resolve them, or pass --identity-floor-justification \"<why>\" to record why this lane's floor is lower.");
            // The reason is recorded only where it explains a lowering, so a lane that lowers nothing
            // in a run seeding several lanes carries no stale reason.
            if (lowerings.Count > 0)
                entry = entry with { Justification = justification };
            else if (justification != null)
                Log.Warning("--identity-floor-justification: the {Key} floor lowers nothing, so it records no justification.", key);
        }
        else if (justification != null)
            Log.Warning("--identity-floor-justification applies to Debug floors only; the {Key} floor ignores it.", key);

        var seeded = baseline.WithPlatform(key, entry) with { GitSha = ReadHeadShaShort() };
        seeded.Save(path);
        Log.Information("Seeded .NET 11 runtime identity baseline {Key}: pass={Pass}, {Skips} skip(s).",
            key, entry.PassCount, entry.Skips.Count);
    }

    void CompareRuntimeBaseline(string platform, JsonlTestResults jsonlResults, RuntimeIdentitySeedProof? seedProof)
    {
        if (RuntimeLane.IsNet11)
        {
            CompareNet11RuntimeBaseline(platform, jsonlResults, seedProof);
            return;
        }
        // This opt-in arm compiles one additional device-only test into the otherwise
        // canonical suite. Its result is authoritative for ActivityKit, but its count
        // and identity set must never ratchet the default device baseline.
        if (ActivityKitPushToken)
        {
            Log.Information(
                "Skipping runtime baseline comparison for {Platform}: --activitykit-push-token adds an opt-in test identity.",
                platform);
            return;
        }

        // The committed baseline reflects the DEFAULT no-smoke test set. A smoke run
        // (`--enable-*-smoke`) compiles in extra Apple-framework test classes under
        // `#if FOO_SMOKE`, so its pass count is not comparable to the baseline in either
        // direction: the surplus passes always read as an "improvement" (and would inflate
        // the canonical baseline the default gate enforces — which, since auto-update only
        // ever raises, never self-heals), and they simultaneously mask any real core-test
        // regression. Core failures/crashes are already caught upstream by the effectiveResult
        // switch (Failure/Crash/Timeout throw regardless of this comparison), so skipping the
        // pass-count comparison for smoke runs loses no regression protection.
        var activeSmokeFlags = GetActiveSmokeFlags();
        if (activeSmokeFlags.Count > 0)
        {
            Log.Information(
                "Skipping runtime baseline comparison for {Platform}: smoke flags active ({Flags}).",
                platform, string.Join(", ", activeSmokeFlags.Select(f => f.FlagName)));
            return;
        }

        // Partial runs are not comparable to the canonical full-suite baseline, so skip the WHOLE
        // comparison — both the scalar pass-count floor and the per-identity ratchet below.
        //   * --class-filter runs a strict subset: its pass count is a fraction of the baseline
        //     (the scalar floor would false-regress) and every other class's pass/skip identity is
        //     absent (the identity ratchet would read mass "regressions").
        //   * --skip-build reuses a possibly-stale installed app, whose results may not reflect
        //     current source — comparing identities against it can both false-regress and false-green.
        //     The exception is a reuse whose build receipt proves it is the current build (the
        //     --build-only then --skip-build split CI uses), which is graded like a fresh build.
        // This is the same conservative stance AbiGrid takes for partial runs (Build.AbiGrid.cs).
        // NOTE: --skip-regen alone is deliberately NOT partial here. It reuses only the generated
        // bindings; the app is still rebuilt and the FULL test suite runs, so every pass/skip
        // identity is present and the comparison is valid (this is the documented runtime-change
        // gate flow, `nuke binding-tests --skip-regen`).
        if (!string.IsNullOrEmpty(ClassFilter) || ReusedAppUngraded)
        {
            Log.Information(
                "Skipping runtime baseline comparison for {Platform}: partial run ({Reason}).",
                platform, !string.IsNullOrEmpty(ClassFilter) ? $"--class-filter {ClassFilter}" : "--skip-build of an unverified app");
            return;
        }

        // Determine which platform baseline to compare. The label⇒key mapping lives in a BCL-only
        // model so the unit tests can prove every shipping lane resolves to a seeded baseline entry
        // — an unmapped label falls through to the early return below, which is a silent pass.
        var platformKey = RuntimeBaselinePlatformKey.Resolve(platform);

        if (platformKey == null)
        {
            Log.Information("No runtime test baseline for {Platform} — skipping comparison", platform);
            return;
        }

        var identityBacked = RuntimeBaselinePlatformKey.IsIdentityBacked(platformKey);
        var identityBaseline = RuntimeIdentityBaseline.Load(RuntimeIdentityBaselinePath);
        var baseline = ValidationBaseline.Load(BaselinePath);
        var runtimeBaseline = baseline.RuntimeTests;

        ValidationBaseline.RuntimeTestsPlatformCounts? baselineCounts;
        if (identityBacked)
        {
            var derived = identityBaseline.GetRequiredCounts(platformKey);
            baselineCounts = new ValidationBaseline.RuntimeTestsPlatformCounts
            {
                Pass = derived.Pass,
                Skip = derived.Skip,
                Fail = derived.Fail,
                Crash = derived.Crash,
            };
        }
        else
        {
            baselineCounts = platformKey switch
            {
                "macos_x64" => runtimeBaseline?.MacOSX64,
                "maccatalyst_x64" => runtimeBaseline?.MacCatalystX64,
                _ => null,
            };
        }

        if (baselineCounts == null)
        {
            Log.Information("No runtime test baseline for {Platform} — skipping comparison", platform);
            return;
        }

        var currentPass = jsonlResults.PassCount;
        var baselinePass = baselineCounts.Pass;

        Log.Information("");
        Log.Information("=== RUNTIME BASELINE COMPARISON ({Platform}) ===", platform);
        Log.Information("  Authority:     {Authority}",
            identityBacked ? RuntimeIdentityBaselinePath.Name : BaselinePath.Name);
        Log.Information("  Baseline pass: {Baseline}", baselinePass);
        Log.Information("  Current pass:  {Current}", currentPass);

        // Explicit identity seeding is a deliberate replacement operation, not a comparison.
        // It must run before the pass-count floor: adding an intentional [Skip] lowers the pass
        // count by one, and requiring the old floor first would make the documented one-write
        // reseed workflow impossible. Shared lanes alone take this path; x64 scalar floors retain
        // the normal regression gate even when the command-line seed flag is present.
        if (identityBacked && SeedRuntimeIdentityBaseline)
        {
            ProfileContext.AssertBaselineWriteAllowed("--seed-runtime-identity-baseline");
            if (jsonlResults.CrashCount != 0 || jsonlResults.FailCount != 0)
                throw new InvalidOperationException(
                    $"Cannot seed runtime identity baseline for {platform} from a failing run.");

            var identityRecords = jsonlResults.Tests
                .Select(t => new RuntimeIdentityBaseline.TestRecord(
                    t.ClassName, t.TestName, t.Status, t.Error ?? ""))
                .ToList();
            var seeded = (identityBaseline
                .WithPlatform(platformKey, RuntimeIdentityBaseline.FromResults(identityRecords)))
                with { GitSha = ReadHeadShaShort() };
            seeded.Save(RuntimeIdentityBaselinePath);
            Log.Information(
                "Seeded runtime identity baseline for {Platform}: {Skips} skip(s), pass={Pass} " +
                "(replaced prior pass floor {PriorPass}).",
                platform, seeded.Platforms[platformKey].Skips.Count, currentPass, baselinePass);
            return;
        }

        if (currentPass < baselinePass)
        {
            var delta = baselinePass - currentPass;
            Log.Error("REGRESSION: {Platform} pass count dropped by {Delta} (baseline={Baseline}, current={Current})",
                platform, delta, baselinePass, currentPass);
            throw new Exception(
                $"Runtime test regression on {platform}: pass count dropped from {baselinePass} to {currentPass} (-{delta})");
        }

        // ---------------------------------------------------------------------------------------
        // Per-test-identity ratchet (Finding 28). The pass-count view above nets out per-test churn:
        // a test that flips pass→skip while a sibling flips →pass leaves the pass count unchanged
        // and stays green. The identity view from the same runtime-identity-baseline.json entry
        // closes that hole by gating on the identity of each non-pass test. It runs for both the
        // unchanged-count and increased-count cases (a net-zero swap reaches here and is caught).
        //
        // Only meaningful on a clean-green run: a run with live fails/crashes already hard-fails
        // upstream (the effectiveResult switch throws regardless), so comparing identities there
        // would only add confusing dual diagnostics. A `skip → fail/crash` therefore still goes red
        // via that upstream throw — it is simply not also diagnosed here. (Passes are stored by
        // count only, not by name, so a 1:1 rename-with-replacement that holds the pass count
        // constant is the accepted residual blind spot — see RuntimeIdentityBaseline's remarks.)
        if (identityBacked && jsonlResults.CrashCount == 0 && jsonlResults.FailCount == 0)
        {
            var identityRecords = jsonlResults.Tests
                .Select(t => new RuntimeIdentityBaseline.TestRecord(
                    t.ClassName, t.TestName, t.Status, t.Error ?? ""))
                .ToList();

            var (idRegressions, idImprovements) =
                identityBaseline.Compare(platformKey, identityRecords);

            foreach (var improvement in idImprovements)
                Log.Warning("IDENTITY IMPROVEMENT ({Platform}): {Detail}", platform, improvement);

            if (idRegressions.Count > 0)
            {
                foreach (var regression in idRegressions)
                    Log.Error("IDENTITY REGRESSION ({Platform}): {Detail}", platform, regression);
                throw new Exception(
                    $"Runtime test identity regression on {platform}: {idRegressions.Count} test(s) " +
                    "changed status with no matching baseline entry. If intentional, re-seed with " +
                    "`nuke binding-tests --skip-regen --seed-runtime-identity-baseline`.");
            }

            Log.Information("Identity baseline OK ({Platform}): no per-test status regressions.", platform);
        }

        if (currentPass > baselinePass)
        {
            var delta = currentPass - baselinePass;
            Log.Warning("IMPROVEMENT: {Platform} pass count increased by {Delta} (baseline={Baseline}, current={Current})",
                platform, delta, baselinePass, currentPass);

            if (!ProfileContext.CanWriteBaselines)
            {
                Log.Information("Runtime baseline auto-update suppressed for toolchain profile {Profile}.", ProfileContext.Profile);
                return;
            }

            // Auto-update the owning baseline only on unfiltered, fully-green runs. Otherwise a
            // partially-failing run with a net pass-count increase would persist
            // `fail > 0` into the committed baseline, silently masking a regression.
            // (Smoke-enabled runs are excluded earlier — see the early return at the top
            // of this method.)
            if (string.IsNullOrEmpty(ClassFilter) && jsonlResults.CrashCount == 0 && jsonlResults.FailCount == 0)
            {
                if (identityBacked)
                {
                    // The identity entry owns both count and identity views, so one replacement
                    // ratchets them together. Explicit seed runs returned before comparison.
                    var refreshed = identityBaseline.WithPlatform(
                        platformKey,
                        RuntimeIdentityBaseline.FromResults(jsonlResults.Tests
                            .Select(t => new RuntimeIdentityBaseline.TestRecord(
                                t.ClassName, t.TestName, t.Status, t.Error ?? ""))
                            .ToList()))
                        with { GitSha = ReadHeadShaShort() };
                    refreshed.Save(RuntimeIdentityBaselinePath);
                    Log.Information(
                        "Identity baseline refreshed for {Platform} (green improvement).", platform);
                }
                else
                {
                    var newCounts = new ValidationBaseline.RuntimeTestsPlatformCounts
                    {
                        Pass = currentPass,
                        Fail = 0,
                        Skip = jsonlResults.SkipCount,
                        Crash = 0
                    };

                    var newRuntimeBaseline = platformKey switch
                    {
                        "macos_x64" => runtimeBaseline! with { MacOSX64 = newCounts },
                        "maccatalyst_x64" => runtimeBaseline! with { MacCatalystX64 = newCounts },
                        _ => runtimeBaseline,
                    };

                    var newBaseline = baseline with { RuntimeTests = newRuntimeBaseline };
                    newBaseline.Save(BaselinePath);
                    Log.Information("Scalar baseline auto-updated for {Platform}: pass={Pass}",
                        platform, currentPass);
                }
            }
        }
        else
        {
            Log.Information("Baseline matches: {Platform} pass count = {Pass}", platform, currentPass);
        }
    }


    // ============================================================
    // Staleness Detection
    // ============================================================

    void AssertBindingsNotStale(AbsolutePath? outputDirOverride = null, ApplePlatform? expectedPlatform = null)
    {
        var outputDir = outputDirOverride ?? BtOutputDir;
        var toolchainSidecar = outputDir / ToolchainEvidenceSidecar;
        ProfileContext.AssertEvidenceCompatible(File.Exists(toolchainSidecar) ? File.ReadAllText(toolchainSidecar).Trim() : null);
        var frameworkSidecar = outputDir / ".target-framework";
        RuntimeTestLane.AssertFrameworkStamp(BtFramework,
            File.Exists(frameworkSidecar) ? File.ReadAllText(frameworkSidecar).Trim() : null);
        var bindingsFile = outputDir / $"{ModuleName}.cs";

        if (!File.Exists(bindingsFile))
            throw new InvalidOperationException(
                $"Bindings not found at {bindingsFile}. Run without --skip-regen first.");

        // Reject --skip-regen when the set of Enable<Framework>Smoke flags
        // has changed since the last regeneration. The Swift xcframework was
        // compiled with a specific set of `-D FOO_SMOKE` defines, and reusing
        // those artifacts against a different flag set would either miss the
        // smoke fixture entirely (flag added since last regen) or carry it
        // when the caller no longer wants it (flag removed). Same loud-failure
        // principle as the snapshot freshness fingerprint: the user rerun
        // without `--skip-regen` so the full pipeline sees the new flag set.
        var sidecar = outputDir / SmokeFlagsSidecarName;
        var currentFlags = FormatSmokeFlagsForSidecar(GetActiveSmokeFlags());
        var stampedFlags = File.Exists(sidecar) ? File.ReadAllText(sidecar) : string.Empty;
        if (stampedFlags != currentFlags)
        {
            throw new InvalidOperationException(
                "The smoke flag set has changed since bindings were last regenerated; " +
                $"rerun without --skip-regen. Stamped={FormatSidecarForMessage(stampedFlags)}, " +
                $"current={FormatSidecarForMessage(currentFlags)}. Sidecar: {sidecar}.");
        }

        // Same loud-failure invariant for --platform: if the caller is asking
        // for tvOS bindings but the last regen stamped "ios", the generated
        // output is platform-wrong and --skip-regen must be rejected. Missing
        // sidecar is treated as "ios" for back-compat with bindings produced
        // before this sidecar existed.
        if (expectedPlatform != null)
        {
            var platformSidecar = outputDir / TargetPlatformSidecarName;
            var stampedPlatform = File.Exists(platformSidecar)
                ? File.ReadAllText(platformSidecar).Trim()
                : "ios";
            if (stampedPlatform != expectedPlatform.Name)
            {
                throw new InvalidOperationException(
                    "The target platform has changed since bindings were last regenerated; " +
                    $"rerun without --skip-regen. Stamped={stampedPlatform}, " +
                    $"current={expectedPlatform.Name}. Sidecar: {platformSidecar}.");
            }
        }

        var bindingsTime = File.GetLastWriteTimeUtc(bindingsFile);
        var swiftSourceDir = BindingTestsDir / "Sources" / "SwiftBindingsTestLib";

        if (!Directory.Exists(swiftSourceDir)) return;

        var newerSource = Directory.GetFiles(swiftSourceDir, "*.swift", SearchOption.AllDirectories)
            .FirstOrDefault(f => File.GetLastWriteTimeUtc(f) > bindingsTime);

        if (newerSource != null)
            throw new InvalidOperationException(
                $"Bindings are stale. Swift source newer than bindings: {newerSource}. " +
                "Run without --skip-regen to regenerate.");

        Log.Information("Staleness check passed: bindings are up to date.");
    }

    static string FormatSidecarForMessage(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return "(none)";
        return raw.Replace("\n", ",");
    }

    /// <summary>
    /// Fails before the app build when the lane's xcframework slice is missing from any native
    /// input the app loads. The app projects and the injection helpers skip such an input rather
    /// than fail, so without this a reused regen from another lane ships an app with no wrapper.
    /// </summary>
    void AssertLaneNativeSlices(string lane, string sliceId)
    {
        var required = LaneNativeSlices.Required(BindingTestsDir, sliceId, ModuleName, DepModuleName, WrapperModule);
        var failure = LaneNativeSlices.Failure(lane, sliceId, LaneNativeSlices.Missing(required), reusedBindings: SkipRegen);
        if (failure != null)
            throw new InvalidOperationException(failure);
        Log.Information("Native inputs carry the {Slice} slice for {Lane}.", sliceId, lane);
    }

    // ============================================================
    // Native Artifact Injection (Simulator)
    // ============================================================

    /// <summary>
    /// Injects the native SwiftBindingsRuntime into the app bundle. The runtime ships as a
    /// signed dynamic framework inside SwiftBindingsRuntime.xcframework (Apple TN2435; see
    /// the runtime-framework packaging note in CLAUDE.md Known Issues), so the source is now a per-slice
    /// SwiftBindingsRuntime.framework rather than a loose per-platform dylib.
    ///
    /// For the simulator runtimes the caller passes the app's Frameworks/ dir, and the
    /// resolver loads @rpath/SwiftBindingsRuntime.framework/SwiftBindingsRuntime (its first
    /// candidate, where @rpath resolves to Frameworks/), so we inject the whole signed bundle
    /// (binary + Info.plist + _CodeSignature) — the exact production shape: iOS installd
    /// rejects an embedded framework that lacks an Info.plist at its root, and the simulator
    /// app is not re-signed, so copying the committed slice verbatim keeps it self-consistent.
    /// For the desktop runtimes (macOS / Mac Catalyst) the caller passes the executable dir and
    /// the resolver loads @executable_path/libSwiftBindingsRuntime.dylib, so we drop the slice
    /// binary next to the executable under that loose name — preserving the established desktop
    /// load path (dlopen uses the explicit search-path string, not the binary's install_name).
    ///
    /// Defaults to the iOS simulator slice; pass "tvossimulator"/"macos"/"maccatalyst" for the others.
    /// </summary>
    void InjectRuntimeDylib(AbsolutePath appFrameworks, string nativeSubdir = "iossimulator")
    {
        var sliceId = nativeSubdir switch
        {
            "iossimulator" => "ios-arm64_x86_64-simulator",
            "tvossimulator" => "tvos-arm64_x86_64-simulator",
            "macos" => "macos-arm64_x86_64",
            "maccatalyst" => "ios-arm64_x86_64-maccatalyst",
            _ => throw new ArgumentException(
                $"Unknown runtime native subdir '{nativeSubdir}'.", nameof(nativeSubdir)),
        };

        var sliceFwDir = RootDirectory / "src" / "Swift.Runtime" / "native" /
            "SwiftBindingsRuntime.xcframework" / sliceId / "SwiftBindingsRuntime.framework";
        var sliceBinary = sliceFwDir / "SwiftBindingsRuntime";

        if (!File.Exists(sliceBinary))
        {
            Log.Warning("SwiftBindingsRuntime framework binary not found at {Path}", sliceBinary);
            Log.Warning("Existential metadata tests will fail.");
            return;
        }

        appFrameworks.CreateDirectory();

        if (nativeSubdir is "iossimulator" or "tvossimulator")
        {
            // Copy the whole signed .framework bundle (binary + Info.plist + _CodeSignature),
            // not just the binary: iOS installd rejects an embedded framework with no Info.plist
            // at its root. The simulator app is not re-signed, so the committed slice's bundle
            // stays internally consistent when copied verbatim.
            var fwDir = appFrameworks / "SwiftBindingsRuntime.framework";
            if (Directory.Exists(fwDir)) fwDir.DeleteDirectory();
            sliceFwDir.Copy(fwDir);
            Log.Information("Injected SwiftBindingsRuntime.framework into app bundle Frameworks/.");
        }
        else
        {
            File.Copy(sliceBinary, appFrameworks / "libSwiftBindingsRuntime.dylib", overwrite: true);
            Log.Information("Injected libSwiftBindingsRuntime.dylib (from {Slice} slice) next to the executable.", sliceId);
        }
    }

    /// <summary>
    /// Injects the SwiftBindings async wrapper framework into the app bundle.
    /// The resolver uses @rpath/SwiftBindings.framework/SwiftBindings.
    /// </summary>
    void InjectAsyncWrapper(AbsolutePath appFrameworks, ApplePlatform? platformOverride = null)
    {
        var platform = platformOverride ?? ResolvedPlatform;
        var wrapperSlice = BtOutputDir / $"{WrapperModule}.xcframework" /
            platform.SimulatorSliceId / $"{WrapperModule}.framework" / WrapperModule;

        if (File.Exists(wrapperSlice))
        {
            var targetDir = appFrameworks / $"{WrapperModule}.framework";
            targetDir.CreateDirectory();
            File.Copy(wrapperSlice, targetDir / WrapperModule, overwrite: true);
            Log.Information("Injected {Module} wrapper dylib into app bundle.", WrapperModule);
        }
        else
        {
            Log.Information("Note: {Module} wrapper dylib not found — wrapper-dependent tests will be skipped.",
                WrapperModule);
        }
    }

    /// <summary>
    /// Injects the SwiftBindingsTestLibDependency framework into the app bundle.
    /// </summary>
    void InjectDependencyFramework(AbsolutePath appFrameworks, ApplePlatform? platformOverride = null)
    {
        var platform = platformOverride ?? ResolvedPlatform;
        var depFwDir = BtDepXcframeworkDir / platform.SimulatorSliceId /
            $"{DepModuleName}.framework";

        if (Directory.Exists(depFwDir))
        {
            var targetDir = appFrameworks / $"{DepModuleName}.framework";
            targetDir.CreateDirectory();
            File.Copy(depFwDir / DepModuleName, targetDir / DepModuleName, overwrite: true);

            // Copy or generate Info.plist
            var plistSource = depFwDir / "Info.plist";
            if (File.Exists(plistSource))
                File.Copy(plistSource, targetDir / "Info.plist", overwrite: true);
            else
                PlistGenerator.WriteFrameworkPlist(
                    targetDir / "Info.plist",
                    $"com.test.{DepModuleName}", DepModuleName, DepModuleName,
                    platform.MinOsVersion, platform.SimulatorPlistPlatform);

            Log.Information("Injected {Module} framework into app bundle.", DepModuleName);
        }
        else
        {
            Log.Information("Note: {Module} framework not found — cross-module tests may fail.", DepModuleName);
        }
    }

    /// <summary>
    /// Injects the dependency wrapper framework into the app bundle.
    /// </summary>
    void InjectDependencyWrapper(AbsolutePath appFrameworks, ApplePlatform? platformOverride = null)
    {
        var platform = platformOverride ?? ResolvedPlatform;
        var depWrapperName = $"{DepModuleName}SwiftBindings";
        var depWrapperDir = BtOutputDir / $"{depWrapperName}.xcframework" /
            platform.SimulatorSliceId / $"{depWrapperName}.framework";

        if (Directory.Exists(depWrapperDir))
        {
            var targetDir = appFrameworks / $"{depWrapperName}.framework";
            targetDir.CreateDirectory();
            File.Copy(depWrapperDir / depWrapperName, targetDir / depWrapperName, overwrite: true);

            // Copy or generate Info.plist
            var plistSource = depWrapperDir / "Info.plist";
            if (File.Exists(plistSource))
                File.Copy(plistSource, targetDir / "Info.plist", overwrite: true);
            else
                PlistGenerator.WriteFrameworkPlist(
                    targetDir / "Info.plist",
                    $"com.test.{depWrapperName}", depWrapperName, depWrapperName,
                    platform.MinOsVersion, platform.SimulatorPlistPlatform);

            Log.Information("Injected {Module} wrapper into app bundle.", depWrapperName);
        }
        else
        {
            Log.Information("Note: {Module} wrapper not found — dependency wrapper tests may fail.", depWrapperName);
        }
    }

    // ============================================================
    // macOS Binding Generation
    // ============================================================

    /// <summary>
    /// Generates the desktop-class (macOS / Mac Catalyst) bindings into the shared output dir
    /// (BtOutputDir), plus the dependency module's bindings. The emitted Swift wrappers are compiled
    /// separately by RunBuildAsyncWrapper.
    ///
    /// <para>A non-zero generator exit aborts the leg by default — see <see cref="GeneratorExitGate"/>
    /// for why continuing turns one real error into an avalanche of unrelated compile errors.</para>
    /// </summary>
    void RunRegenerateMacOSBindings(bool strict = false, ApplePlatform? platformOverride = null)
    {
        var platform = platformOverride ?? ApplePlatform.MacOS;
        Log.Information("=== Generating {Platform} bindings for {Module} ===", platform.Name, ModuleName);

        EnsureGeneratorBuilt();

        if (Directory.Exists(BtOutputDir))
            ((AbsolutePath)BtOutputDir).DeleteDirectory();
        BtOutputDir.CreateDirectory();

        var genArgs = new List<string>
        {
            $"\"{GeneratorDll}\"",
            $"--xcframework \"{BtXcframeworkDir}\"",
            $"--platform {platform.Name}",
            $"--target-framework {platform.GetTfm(BtFramework)}",
            $"-o \"{BtOutputDir}\"",
            // Name the wrapper library the same thing RunBuildAsyncWrapper actually compiles.
            // Omitting the flag lets the generator fall back to its "{Module}SwiftBindings"
            // default, which then has to be textually patched back out of the emitted C# — and a
            // rewrite that runs after generation cannot repair a binding the generator already
            // refused to emit for that very mismatch.
            $"--async-library {WrapperModule}",
        };

        // An x86_64 cell builds x86_64-only frameworks, so the emitted project must stage and pack
        // them for its own RID; the generator's default for the platform is the arm64 RID, whose
        // slice such an xcframework does not have (SWIFTBIND051).
        if (platform.SliceArchitecture == "x86_64")
            genArgs.Add($"--rid {platform.Rid}");

        // The RuntimeTestsApp build below is the real C# compile gate here, so opt out of the
        // generator's in-process C# verification build. Beyond being a redundant per-regen dotnet
        // build, that verification cannot restore: the emitted csproj carries a PackageReference on
        // the auto-detected sibling dependency, which nothing packs into a feed, so the verify build
        // fails at restore (NU1101) and — once the loop has withdrawn anything — escalates the whole
        // module fail-closed on a verdict it never actually reached.
        genArgs.Add("--no-verify-csharp");

        // Route every transition the SDK's lowering qualification record qualifies through its native
        // bridge, as the iOS regeneration does: the record holds the corpus's Mac Catalyst receipts,
        // so a Catalyst regeneration routes, and macOS, which it does not cover, keeps its direct imports.
        if (BridgeEvidenceApplies(platform))
        {
            genArgs.Add($"--swift-lowering-qualification \"{SwiftLoweringEvidencePath}\"");
            genArgs.AddRange(SwiftBridgeProbeRoutes.Select(symbol => $"--swift-bridge-route \"{symbol}\""));
        }

        // Fail-closed on a degraded input edge in strict mode — a device→sim slice fallback, a
        // missing swiftinterface, an ABI-JSON fallback, an ambiguous TBD, or a degraded
        // auto-detected dependency (see the iOS RunRegenerateBindings path for the rationale).
        if (strict)
            genArgs.Add("--strict-inputs");

        // --framework-dependency and --symbolgraph are still intentionally not passed for the
        // desktop-class platforms. Without --framework-dependency, cross-module APIs (e.g.
        // functions accepting dependency-module types) are emitted as unsupported placeholders;
        // that is acceptable here because the desktop runners don't include the CrossModule tests.
        // The wrapper compilation, which does need the dependency search paths, is handled
        // separately by RunBuildAsyncWrapper.

        var genProcess = ProcessTasks.StartProcess(
            "dotnet", string.Join(" ", genArgs),
            workingDirectory: BindingTestsDir,
            logOutput: false);
        genProcess.WaitForExit();
        var exitCode = genProcess.ExitCode;

        File.WriteAllText(BtOutputDir / "generator-exit-code", exitCode.ToString());

        if (exitCode != 0)
        {
            // The generator runs with logOutput:false so a passing run stays quiet, but that also
            // hides WHY it failed. StartProcess still captured the stream, so replay it here —
            // without this the hard-fail below is opaque and the reason never reaches the log.
            foreach (var line in genProcess.Output)
                Log.Information("[generator] {Text}", line.Text);

            var legLabel = GeneratorExitGate.LegLabel(platform.Name);
            if (GeneratorExitGate.ShouldFail(exitCode, strict, Permissive))
                throw new Exception(GeneratorExitGate.FailureMessage(legLabel, ModuleName, exitCode));
            if (GeneratorExitGate.ShouldWarn(exitCode, strict, Permissive))
                Log.Warning("{Message}", GeneratorExitGate.WarningMessage(legLabel, ModuleName, exitCode));
        }

        // Generate dependency module bindings
        if (Directory.Exists(BtDepXcframeworkDir))
        {
            Log.Information("=== Generating dependency bindings for {Module} ===", DepModuleName);
            var depOutputDir = BtOutputDir / "dep";
            depOutputDir.CreateDirectory();

            var depArgs = new List<string>
            {
                $"\"{GeneratorDll}\"",
                $"--xcframework \"{BtDepXcframeworkDir}\"",
                $"--platform {platform.Name}",
                $"--target-framework {platform.GetTfm(BtFramework)}",
                $"-o \"{depOutputDir}\"",
            };
            if (platform.SliceArchitecture == "x86_64")
                depArgs.Add($"--rid {platform.Rid}");
            depArgs.AddRange(DependencyRegenSharedArgs(platform, strict));

            var depProcess = ProcessTasks.StartProcess(
                "dotnet", string.Join(" ", depArgs),
                workingDirectory: BindingTestsDir,
                logOutput: false);
            depProcess.WaitForExit();

            var depExitCode = depProcess.ExitCode;
            if (depExitCode != 0)
            {
                foreach (var line in depProcess.Output)
                    Log.Information("[dep-generator] {Text}", line.Text);

                // Same policy as the main module: the dependency bindings are compiled into the
                // same app, so a dependency generator that emitted nothing produces the same
                // CS0246 avalanche.
                var depLegLabel = GeneratorExitGate.LegLabel(platform.Name);
                if (GeneratorExitGate.ShouldFail(depExitCode, strict, Permissive))
                    throw new Exception(GeneratorExitGate.FailureMessage(depLegLabel, DepModuleName, depExitCode));
                if (GeneratorExitGate.ShouldWarn(depExitCode, strict, Permissive))
                    Log.Warning("{Message}", GeneratorExitGate.WarningMessage(depLegLabel, DepModuleName, depExitCode));
            }

            // Consolidate dependency CS files to root output dir
            foreach (var csFile in Directory.GetFiles(depOutputDir, "*.cs"))
            {
                var dest = BtOutputDir / Path.GetFileName(csFile);
                File.Copy(csFile, dest, overwrite: true);
            }

            // Its transition sidecars travel with its C#: they describe transitions compiled from
            // BtOutputDir, where the transition gates and the lowering oracle read them.
            foreach (var sidecar in SwiftTransitionSidecarNames(DepModuleName))
            {
                var depSidecar = depOutputDir / sidecar;
                if (File.Exists(depSidecar))
                    File.Copy(depSidecar, BtOutputDir / sidecar, overwrite: true);
            }

            // Consolidate dependency Swift wrappers to dep-swift/ for RunBuildAsyncWrapper.
            // Also preserve thunk-assembly files; the device dep wrapper rebuild
            // (BuildDependencyWrapperDevice) needs them or P/Invokes targeting
            // `thunk_<DepModule>_<hash>` symbols fail with EntryPointNotFound on device.
            var depSwiftDir = BtOutputDir / "dep-swift";
            depSwiftDir.CreateDirectory();
            foreach (var swiftFile in Directory.GetFiles(depOutputDir, "*.swift"))
            {
                var dest = depSwiftDir / Path.GetFileName(swiftFile);
                File.Copy(swiftFile, dest, overwrite: true);
            }
            // Carry both arm64 and x86_64 thunk assembly (*.s) so the dep wrapper
            // can be rebuilt for either CPU arch — the device rebuild needs the
            // arm64 thunks, the Rosetta/x64 cells need the x86_64 ones.
            foreach (var asmFile in Directory.GetFiles(depOutputDir, "*.s"))
            {
                var dest = depSwiftDir / Path.GetFileName(asmFile);
                File.Copy(asmFile, dest, overwrite: true);
            }
            // Preserve the dep's wrapper-context.json so BuildDependencyWrapperDevice can scrub
            // with the dependency module's own internalTypeNames.
            var depContextFile = depOutputDir / "wrapper-context.json";
            if (File.Exists(depContextFile))
                File.Copy(depContextFile, depSwiftDir / "wrapper-context.json", overwrite: true);

            // Consolidate dependency wrapper xcframework
            foreach (var dir in Directory.GetDirectories(depOutputDir, "*.xcframework"))
            {
                var destDir = BtOutputDir / Path.GetFileName(dir);
                if (Directory.Exists(destDir))
                    ((AbsolutePath)destDir).DeleteDirectory();
                Directory.Move(dir, destDir);
            }
        }

        var csCount = Directory.GetFiles(BtOutputDir, "*.cs", SearchOption.AllDirectories).Length;
        var swiftCount = Directory.GetFiles(BtOutputDir, "*.swift", SearchOption.AllDirectories).Length;
        Log.Information("Generated ({Platform}): {CsCount} C# files, {SwiftCount} Swift wrapper files", platform.Name, csCount, swiftCount);

        StampSmokeFlagsSidecar(BtOutputDir);
        StampTargetPlatformSidecar(BtOutputDir, platform);
    }

    // ============================================================
    // Native Artifact Injection (macOS)
    // ============================================================

    /// <summary>
    /// Injects native libraries into the macOS app output.
    /// With net10.0-macos, NativeReference in the csproj handles xcframeworks
    /// (SwiftBindingsTestLib, dependency, async wrapper). This function injects
    /// the runtime dylib and dependency wrapper which don't have NativeReference.
    /// </summary>
    void InjectMacOSNativeLibraries(AbsolutePath outputBin, ApplePlatform? platformOverride = null)
    {
        var platform = platformOverride ?? ApplePlatform.MacOS;
        // The macos runtime dylib is universal (arm64 + x86_64), so both the arm64
        // and Rosetta/x64 cells load the same file; only the dep-wrapper slice id
        // is arch-specific (macos-arm64 vs macos-x86_64).
        InjectRuntimeDylib(outputBin, nativeSubdir: "macos");
        InjectDependencyWrapper(outputBin, platformOverride: platform);
    }

    /// <summary>
    /// Injects native libraries into the Mac Catalyst app output.
    /// Same pattern as macOS: NativeReference handles xcframeworks, this injects
    /// the runtime dylib and dependency wrapper.
    /// </summary>
    void InjectCatalystNativeLibraries(AbsolutePath outputBin, ApplePlatform? platformOverride = null)
    {
        var platform = platformOverride ?? ApplePlatform.MacCatalyst;
        // The maccatalyst runtime dylib is universal (arm64 + x86_64); the
        // dep-wrapper slice id is arch-specific (ios-arm64-maccatalyst vs
        // ios-x86_64-maccatalyst).
        InjectRuntimeDylib(outputBin, nativeSubdir: "maccatalyst");
        InjectDependencyWrapper(outputBin, platformOverride: platform);
    }

    // ============================================================
    // macOS Code Signing
    // ============================================================

    /// <summary>
    /// Ensures <paramref name="binary"/> carries an <c>LC_RPATH</c> for
    /// <paramref name="rpath"/>, adding it with <c>install_name_tool</c> when absent.
    /// Idempotent because <c>install_name_tool -add_rpath</c> hard-fails on a duplicate:
    /// we read the existing load commands first and skip if the rpath is already present.
    /// </summary>
    void AddRpathIfMissing(AbsolutePath binary, string rpath)
    {
        var loadCommands = XcRunTool($"otool -l \"{binary}\"", logOutput: false);
        if (loadCommands.Any(o => o.Text.Contains($"path {rpath} (offset", StringComparison.Ordinal)))
            return;

        XcRunTool($"install_name_tool -add_rpath {rpath} \"{binary}\"");
        Log.Information("Added LC_RPATH {Rpath} to {Binary}", rpath, binary.Name);
    }

    /// <summary>
    /// Re-signs the macOS .app bundle after native library injection.
    /// net10.0-macos builds produce a linker-signed binary, but injecting
    /// dylibs post-build invalidates the sealed-resource hashes. macOS on
    /// Apple Silicon kills binaries with invalid signatures (SIGKILL / exit 137).
    /// Signs bottom-up: dylibs → frameworks → main exe → bundle.
    /// </summary>
    void CodesignMacOSApp(AbsolutePath appBundle, string? exeNameOverride = null)
    {
        Log.Information("Re-signing .app bundle after native library injection...");

        // Sign all dylibs in MonoBundle
        var monoBundle = appBundle / "Contents" / "MonoBundle";
        foreach (var dylib in Directory.GetFiles(monoBundle, "*.dylib"))
        {
            ProcessTasks.StartProcess("codesign", $"--force -s - \"{dylib}\"")
                .AssertZeroExitCode();
        }

        // Sign frameworks injected into MonoBundle (e.g. dependency wrapper
        // framework placed there by InjectDependencyWrapper).
        foreach (var fw in Directory.GetDirectories(monoBundle, "*.framework"))
        {
            ProcessTasks.StartProcess("codesign", $"--force -s - \"{fw}\"")
                .AssertZeroExitCode();
        }

        // Sign frameworks under Contents/Frameworks (NativeReference items)
        var frameworks = appBundle / "Contents" / "Frameworks";
        if (Directory.Exists(frameworks))
        {
            foreach (var fw in Directory.GetDirectories(frameworks, "*.framework"))
            {
                ProcessTasks.StartProcess("codesign", $"--force -s - \"{fw}\"")
                    .AssertZeroExitCode();
            }
        }

        // Sign the main executable
        var exeName = exeNameOverride ?? "RuntimeTestsApp.Mac";
        var mainExe = appBundle / "Contents" / "MacOS" / exeName;
        ProcessTasks.StartProcess("codesign", $"--force -s - \"{mainExe}\"")
            .AssertZeroExitCode();

        // Sign the bundle itself
        ProcessTasks.StartProcess("codesign", $"--force -s - \"{appBundle}\"")
            .AssertZeroExitCode();

        Log.Information(".app bundle re-signed successfully.");
    }

    // ============================================================
    // Device Wrapper Build
    // ============================================================

    /// <summary>
    /// Builds the Swift wrapper and SwiftBindingsRuntime for device (ios-arm64).
    /// Ports build-wrapper-device.sh: strips broken code, compiles for device target,
    /// creates framework structure, also builds SwiftBindingsRuntime device xcframework.
    /// </summary>
    void RunBuildDeviceWrappers()
    {
        var platform = ResolvedPlatform;
        if (!platform.HasDeviceSlice)
        {
            Log.Information("No device slice for {Platform} — skipping device wrappers.", platform.Name);
            return;
        }

        var deviceTarget = platform.DeviceTarget!;
        var deviceSdkName = platform.DeviceSdkName!;
        var deviceSliceId = platform.DeviceSliceId!;
        var devicePlistPlatform = platform.DevicePlistPlatform!;

        var xcfwSliceDir = BtXcframeworkDir / deviceSliceId;
        var depXcfwSliceDir = BtDepXcframeworkDir / deviceSliceId;

        // Verify device slice exists
        if (!Directory.Exists(xcfwSliceDir))
            throw new Exception($"Device slice missing: {xcfwSliceDir}. Run build-xcframework with --include-device.");

        Log.Information("=== Building {Module} wrapper (device) ===", WrapperModule);

        // Collect Swift wrapper files
        var swiftFiles = Directory.GetFiles(BtOutputDir, "*.swift")
            .Where(f => !f.EndsWith(".SwiftUIBridge.swift"))
            .ToList();

        if (swiftFiles.Count == 0)
        {
            Log.Information("No Swift wrapper files found — skipping device wrapper build.");
            return;
        }

        // Post-process with the generator's OWN scrub oracle (shared with the generator-own compile).
        var cleanedDir = BtOutputDir / ".wrapper-build-device";
        if (Directory.Exists(cleanedDir))
            ((AbsolutePath)cleanedDir).DeleteDirectory();
        cleanedDir.CreateDirectory();

        var internalTypeNames = LoadInternalTypeNames(BtOutputDir / "wrapper-context.json");
        var manifest = RunWrapperPostProcess(swiftFiles, cleanedDir, internalTypeNames, ModuleName, "device-main");
        manifest.Save(BtOutputDir / "wrapper-strip-manifest-device.json");

        // Fail closed if the generator emitted MORE uncompilable wrappers than the committed baseline.
        EnforceWrapperStripTripwire(manifest, LoadWrapperStripBaseline(), "device-main");

        var cleanedFiles = Directory.GetFiles(cleanedDir, "*.swift").ToList();
        if (cleanedFiles.Count == 0)
        {
            Log.Information("No cleaned Swift files to compile for device.");
            return;
        }

        // Compile native ARM64 thunk assembly files (if any)
        var thunkObjects = new List<string>();
        // The wrapper identity's data-only file links into the device slice with them.
        foreach (var asmFile in Directory.GetFiles(BtOutputDir, "*.arm64.s")
                     .Concat(Directory.GetFiles(BtOutputDir, "*" + BindingsGeneration.SwiftWrapperIdentityFormat.AssemblyFileSuffix)))
        {
            var objFile = Path.ChangeExtension(asmFile, ".device.o");
            XcRunTool($"clang -c {asmFile} -o {objFile} -target {deviceTarget}");
            thunkObjects.Add(objFile);
        }

        // Create device framework output
        var wrapperXcfDir = BtOutputDir / $"{WrapperModule}.xcframework";
        var outputFwDir = wrapperXcfDir / deviceSliceId / $"{WrapperModule}.framework";
        outputFwDir.CreateDirectory();

        var sdkPath = XcRun.GetSdkPath(deviceSdkName);

        // Single-shot compile of the post-processed wrapper (the tripwire above already
        // confirmed its strip count is within the committed baseline) — no strip-and-retry fallback.
        var allSourceFiles = cleanedFiles.Concat(thunkObjects).ToList();

        var settings = new SwiftCompilerSettings()
            .SetEmitLibrary()
            .SetTarget(deviceTarget)
            .SetSdk(sdkPath)
            .AddFrameworkSearchPath(xcfwSliceDir + "/")
            .SetModuleName(WrapperModule)
            .SetStrictConcurrency("minimal")
            .SetInstallName($"@rpath/{WrapperModule}.framework/{WrapperModule}")
            .SetOutputPath(outputFwDir / WrapperModule)
            .AddSourceFiles(allSourceFiles);

        if (Directory.Exists(depXcfwSliceDir))
            settings.AddFrameworkSearchPath(depXcfwSliceDir + "/");

        // Keep the objects (under the scratch directory, removed with it) so the weak-link relink
        // below links them again rather than recompiling the whole wrapper.
        var objectBuild = new SwiftObjectBuild(settings, cleanedDir / ".objects");
        objectBuild.Prepare();
        var process = SwiftCompiler.Run(objectBuild.CompileSettings());
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            var compileLog = string.Join("\n", process.Output.Select(o => o.Text));
            var errorLines = compileLog.Split('\n').Where(l => l.Contains("error:")).Take(20);
            Log.Warning("Device wrapper compilation failed:");
            foreach (var line in errorLines)
                Log.Warning("  {Error}", line);
            Log.Information("Continuing without device wrapper.");
            CleanupWrapperBuild(cleanedDir);
            return;
        }

        Log.Information("Device wrapper compilation succeeded.");

        // Load safety (P1): weak-link every OS framework the device wrapper loads.
        WeakLinkOsFrameworks(WrapperModule, outputFwDir / WrapperModule, extra => SwiftCompiler.Relink(objectBuild, extra));

        CleanupWrapperBuild(cleanedDir);

        // Create framework Info.plist
        PlistGenerator.WriteFrameworkPlist(
            outputFwDir / "Info.plist",
            $"com.swiftbindings.{WrapperModule}", WrapperModule, WrapperModule,
            platform.MinOsVersion, devicePlistPlatform);

        // Update xcframework Info.plist to include both simulator and device slices
        WriteDeviceXcframeworkPlist(wrapperXcfDir / "Info.plist", WrapperModule, platform);

        // Migration oracle: the device harness wrapper must export the identical EveryProtocol
        // witness-getter set as the generator's own strip-free wrapper (getter names are
        // arch-independent, so the generator-own sim slice is a valid reference).
        EnforceWrapperGetterParity(BtOutputDir, WrapperModule, $"{ModuleName}{WrapperModule}", "device-main");

        Log.Information("{Module} device wrapper framework built successfully.", WrapperModule);

        // --- Part 2: Build dependency wrapper device xcframework ---
        BuildDependencyWrapperDevice(platform, deviceTarget, deviceSdkName, deviceSliceId, devicePlistPlatform);

        // --- Part 3: Build SwiftBindingsRuntime device xcframework ---
        BuildRuntimeDeviceXcframework(platform);
    }

    /// <summary>
    /// Builds the dependency module's Swift wrapper for device (ios-arm64).
    /// Uses preserved Swift sources from RunRegenerateBindings (dep-swift/ directory).
    /// </summary>
    void BuildDependencyWrapperDevice(ApplePlatform platform, string deviceTarget, string deviceSdkName,
        string deviceSliceId, string devicePlistPlatform)
    {
        var depWrapperName = $"{DepModuleName}SwiftBindings";
        var depSwiftDir = BtOutputDir / "dep-swift";

        if (!Directory.Exists(depSwiftDir))
        {
            Log.Information("No dependency wrapper Swift sources — skipping device dependency wrapper build.");
            return;
        }

        var swiftFiles = Directory.GetFiles(depSwiftDir, "*.swift").ToList();
        if (swiftFiles.Count == 0)
        {
            Log.Information("No dependency wrapper Swift files found.");
            return;
        }

        // Thunk-assembly files preserved by RunRegenerateBindings. Each .arm64.s defines
        // `thunk_<DepModule>_<hash>` trampolines that P/Invokes target. Without them the
        // device dep framework is missing the symbols and runtime calls EntryPointNotFound.
        var asmFiles = Directory.GetFiles(depSwiftDir, "*.arm64.s")
            .Concat(Directory.GetFiles(depSwiftDir, "*" + BindingsGeneration.SwiftWrapperIdentityFormat.AssemblyFileSuffix)).ToList();

        Log.Information("=== Building {Module} (device) ===", depWrapperName);

        var xcfwSliceDir = BtXcframeworkDir / deviceSliceId;
        var depXcfwSliceDir = BtDepXcframeworkDir / deviceSliceId;
        var sdkPath = XcRun.GetSdkPath(deviceSdkName);

        var depWrapperXcf = BtOutputDir / $"{depWrapperName}.xcframework";
        var outputFwDir = depWrapperXcf / deviceSliceId / $"{depWrapperName}.framework";
        outputFwDir.CreateDirectory();

        // Post-process with the generator's OWN scrub oracle (same pattern as main wrapper). The
        // dependency module's internalTypeNames come from its own persisted wrapper-context.json.
        var cleanedDir = BtOutputDir / ".dep-wrapper-build-device";
        if (Directory.Exists(cleanedDir))
            ((AbsolutePath)cleanedDir).DeleteDirectory();
        cleanedDir.CreateDirectory();

        var depInternalTypeNames = LoadInternalTypeNames(depSwiftDir / "wrapper-context.json");
        var manifest = RunWrapperPostProcess(swiftFiles, cleanedDir, depInternalTypeNames, DepModuleName, "device-dep");
        manifest.Save(BtOutputDir / "wrapper-strip-manifest-device-dep.json");

        // Fail closed on ANY dep strip. The committed `wrapper_stripped_count` baseline is now 0
        // (Step 8a closed the main leg's sync InternalHolder strip at emission via arm 2b), and the
        // dependency module has no internal-receiver member, so its expected strip count is also 0.
        // Pinning an explicit 0 here keeps the dep leg independent: if the shared main baseline is
        // ever bumped for a sanctioned async/closure/operator strip, that bump must not silently hand
        // the dep leg slack. A legitimate future dep strip is an emission defect to fix, or bump this 0.
        EnforceWrapperStripTripwire(manifest, 0, "device-dep");

        var cleanedFiles = Directory.GetFiles(cleanedDir, "*.swift").ToList();
        if (cleanedFiles.Count == 0)
        {
            Log.Information("No cleaned dependency wrapper Swift files to compile.");
            CleanupWrapperBuild(cleanedDir);
            return;
        }

        // Compile each .arm64.s into a .o the Swift driver can pick up via -Xlinker.
        // Mirrors the simulator path in NativeThunkCompiler / RunBuildAsyncWrapper.
        var thunkObjects = new List<string>();
        foreach (var asmFile in asmFiles)
        {
            var objFile = Path.Combine(cleanedDir, Path.GetFileNameWithoutExtension(asmFile) + ".o");
            try
            {
                XcRunTool($"clang -c {asmFile} -o {objFile} -target {deviceTarget}");
                thunkObjects.Add(objFile);
            }
            catch (Exception ex)
            {
                Log.Warning("Failed to compile dep thunk assembly {File}: {Message}", asmFile, ex.Message);
            }
        }

        // Single-shot compile of the verbatim dependency wrapper. The tripwire above already
        // proved the generator emitted no strippable getters — every witness-table getter
        // (DependencyProtocol etc.) the cross-module tests reverse-dispatch is exported by
        // construction, so there is no compile-error retry oracle.
        bool compiled;
        {
            var allSourceFiles = cleanedFiles.Concat(thunkObjects).ToList();

            var settings = new SwiftCompilerSettings()
                .SetEmitLibrary()
                .SetTarget(deviceTarget)
                .SetSdk(sdkPath)
                .AddFrameworkSearchPath(depXcfwSliceDir + "/")
                .SetModuleName(depWrapperName)
                .SetStrictConcurrency("minimal")
                .SetInstallName($"@rpath/{depWrapperName}.framework/{depWrapperName}")
                .SetOutputPath(outputFwDir / depWrapperName)
                .AddSourceFiles(allSourceFiles);

            // Also need main library search path for cross-module references
            if (Directory.Exists(xcfwSliceDir))
                settings.AddFrameworkSearchPath(xcfwSliceDir + "/");

            // Keep the objects (under the scratch directory, removed with it) so the weak-link relink
            // below links them again rather than recompiling the whole wrapper.
            var objectBuild = new SwiftObjectBuild(settings, cleanedDir / ".objects");
            objectBuild.Prepare();
            var process = SwiftCompiler.Run(objectBuild.CompileSettings());
            process.WaitForExit();

            compiled = process.ExitCode == 0;
            if (compiled)
            {
                Log.Information("Dependency wrapper device compilation succeeded.");
                // Load safety (P1): weak-link every OS framework the device dependency wrapper loads.
                WeakLinkOsFrameworks(depWrapperName, outputFwDir / depWrapperName, extra => SwiftCompiler.Relink(objectBuild, extra));
            }
            else
            {
                var compileLog = string.Join("\n", process.Output.Select(o => o.Text));
                var errorLines = compileLog.Split('\n').Where(l => l.Contains("error:")).Take(20);
                Log.Warning("Dependency wrapper device compilation failed. Cross-module tests will be skipped on device:");
                foreach (var line in errorLines)
                    Log.Warning("  {Error}", line);
            }
        }

        CleanupWrapperBuild(cleanedDir);

        if (!compiled)
            return;

        PlistGenerator.WriteFrameworkPlist(
            outputFwDir / "Info.plist",
            $"com.swiftbindings.{depWrapperName}", depWrapperName, depWrapperName,
            platform.MinOsVersion, devicePlistPlatform);

        WriteDeviceXcframeworkPlist(depWrapperXcf / "Info.plist", depWrapperName, platform);

        // No getter-parity oracle for the dependency leg. Unlike the main module — where the
        // harness wrapper "SwiftBindings" and the generator-own wrapper "<Module>SwiftBindings"
        // are two distinct artifacts the oracle can diff — the dependency module's consumer C#
        // references the qualified wrapper name "<DepModule>SwiftBindings", which IS the
        // generator-own name ({DepModuleName}{WrapperModule}). There is a SINGLE dep wrapper
        // artifact, so a harness-vs-generator-own getter diff is structurally N/A (it would
        // compare the artifact to itself). The wrapper-strip tripwire above is this leg's gate.

        Log.Information("{Module} device wrapper built successfully.", depWrapperName);
    }

    void BuildRuntimeDeviceXcframework(ApplePlatform platform)
    {
        Log.Information("=== Staging SwiftBindingsRuntime device slice (from committed xcframework) ===");

        // The runtime ships prebuilt as SwiftBindingsRuntime.xcframework (Apple TN2435; see
        // the runtime-framework packaging note in CLAUDE.md Known Issues). Its ios-arm64 slice already carries the
        // correct install_name (@rpath/SwiftBindingsRuntime.framework/SwiftBindingsRuntime)
        // and an ad-hoc signature, so the device test app just consumes that slice instead of
        // rebuilding it from a loose dylib (the old native/ios/libSwiftBindingsRuntime.dylib
        // no longer exists). The device app NativeReferences .build/SwiftBindingsRuntime.xcframework
        // (gated on its ios-arm64 slice existing), so we stage the slice there.
        var committedBinary = RootDirectory / "src" / "Swift.Runtime" / "native" /
            "SwiftBindingsRuntime.xcframework" / "ios-arm64" / "SwiftBindingsRuntime.framework" /
            "SwiftBindingsRuntime";

        if (!File.Exists(committedBinary))
        {
            Log.Warning("Committed device runtime slice not found at {Path}. Skipping.", committedBinary);
            return;
        }

        var runtimeXcfw = BtBuildDir / "SwiftBindingsRuntime.xcframework";
        var runtimeFwDir = runtimeXcfw / "ios-arm64" / "SwiftBindingsRuntime.framework";
        runtimeFwDir.CreateDirectory();

        File.Copy(committedBinary, runtimeFwDir / "SwiftBindingsRuntime", overwrite: true);

        // The copied binary keeps its @rpath install_name and ad-hoc signature; the .NET
        // workload re-signs the framework on embed. Stamp the per-slice and xcframework
        // Info.plists for this device platform.
        PlistGenerator.WriteFrameworkPlist(
            runtimeFwDir / "Info.plist",
            "com.swiftbindings.SwiftBindingsRuntime", "SwiftBindingsRuntime", "SwiftBindingsRuntime",
            platform.MinOsVersion, platform.DevicePlistPlatform!);

        // Create xcframework Info.plist with device slice (preserve simulator if exists)
        WriteDeviceXcframeworkPlist(runtimeXcfw / "Info.plist", "SwiftBindingsRuntime", platform);

        Log.Information("SwiftBindingsRuntime device slice staged successfully.");
    }

    /// <summary>
    /// Writes an xcframework Info.plist that includes both simulator and device slices
    /// when both exist. Used for device wrapper and runtime xcframeworks.
    /// </summary>
    void WriteDeviceXcframeworkPlist(string outputPath, string moduleName, ApplePlatform platform)
    {
        var xcfwDir = Path.GetDirectoryName(outputPath)!;
        var libraries = new List<string>();

        // Add simulator slice if it exists
        if (Directory.Exists(Path.Combine(xcfwDir, platform.SimulatorSliceId)))
        {
            var variantXml = platform.SimulatorPlistVariant != null
                ? $@"
            <key>SupportedPlatformVariant</key>
            <string>{platform.SimulatorPlistVariant}</string>"
                : "";

            libraries.Add($"""
                    <dict>
                        <key>LibraryIdentifier</key>
                        <string>{platform.SimulatorSliceId}</string>
                        <key>LibraryPath</key>
                        <string>{moduleName}.framework</string>
                        <key>SupportedArchitectures</key>
                        <array>
                            <string>arm64</string>
                        </array>
                        <key>SupportedPlatform</key>
                        <string>{platform.SupportedPlatform}</string>{variantXml}
                    </dict>
            """);
        }

        // Add device slice if it exists
        if (platform.HasDeviceSlice && Directory.Exists(Path.Combine(xcfwDir, platform.DeviceSliceId!)))
        {
            libraries.Add($"""
                    <dict>
                        <key>LibraryIdentifier</key>
                        <string>{platform.DeviceSliceId}</string>
                        <key>LibraryPath</key>
                        <string>{moduleName}.framework</string>
                        <key>SupportedArchitectures</key>
                        <array>
                            <string>arm64</string>
                        </array>
                        <key>SupportedPlatform</key>
                        <string>{platform.SupportedPlatform}</string>
                    </dict>
            """);
        }

        var content = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN"
                "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>AvailableLibraries</key>
                <array>
            {string.Join("\n", libraries)}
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
}
