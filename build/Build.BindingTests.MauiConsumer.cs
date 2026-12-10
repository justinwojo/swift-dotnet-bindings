// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Build.BindingTests.MauiConsumer.cs — opt-in gate that an ordinary MAUI app can consume a binding.
//
// SwiftBindings.Runtime's consumer targets run in every app that references a binding package, over
// every package that app references. Runtime 11.0.0 to 11.1.2 took Microsoft.Maui.Core for a
// malformed binding package there and failed every MAUI 10 app with SWIFTBIND136 (issue #51), and
// nothing caught it, because every other consumer in the repo references only our own packages.
//
// The leg packs this tree's Runtime, Sdk and Apple supplement, packs a binding of the repo's own
// CaseOrder fixture with them, and consumes it by one PackageReference from the app `dotnet new maui`
// creates. The template belongs to the installed maui workload, so the app has the project file,
// target frameworks and Microsoft.Maui.Controls version a user of that workload gets. The leg changes
// three things in it: the PackageReference (for iOS and Mac Catalyst, the platforms the package
// supports), a probe source file, and an AppDelegate that runs the probe. Everything sits outside the
// repository, with its own NuGet cache, so the app inherits no Directory.Build.* and restores nothing
// another run left behind.
//
// Cells:
//   ios-sim-debug, ios-sim-release   build for iossimulator-arm64, install, launch, check the values
//   catalyst-debug                   build, launch, check the values
//   ios-device-release               build for ios-arm64, unsigned; never installed
//   android-debug                    build; the binding is not referenced there
//   control-<released version>       the same app and fixture, packed with the released SDK whose
//                                    check was broken: the simulator build must fail with SWIFTBIND136
//                                    naming Microsoft.Maui.Core
//
// MauiConsumerVerdict holds the judgements. --build-only stops before the first launch and records
// the builds; --skip-build runs exactly those. CI boots its simulator in between, and a shared host
// needs the simulator for the second half only.
//
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nuke.Common;
using Nuke.Common.IO;
using Serilog;

partial class Build
{
    [Parameter("Opt-in: pack a binding with this tree's packages and consume it from the installed maui workload's template app: iOS simulator Debug and Release and Mac Catalyst Debug (built and run), ios-arm64 Release and Android (built), plus the released runtime that refused MAUI as a control that must fail with SWIFTBIND136. --build-only and --skip-build split it at the first launch. Never part of the default run or --compile-only.")]
    readonly bool MauiConsumer;

    const string MauiLeg = "--maui-consumer";
    const string MauiLaneVersion = "0.0.0-mauiconsumer";
    const string MauiControlPackageVersion = "0.0.0-mauicontrol";
    // The last release whose copy check refuses MAUI. It is on nuget.org for good, so the control
    // always has a real broken package to fail on.
    const string MauiControlSdkVersion = "11.1.2";
    const string MauiControlCell = "control-" + MauiControlSdkVersion;
    const string MauiFixtureModule = "CaseOrder";
    const string MauiFixturePackageId = "MauiConsumerFixture.CaseOrder";
    const string MauiAppName = "MauiConsumer";
    const string MauiBundleId = "com.swiftbindings.mauiconsumer";
    const string MauiReceiptLane = "maui-consumer";
    static readonly TimeSpan MauiDotnetBound = TimeSpan.FromMinutes(45);

    AbsolutePath MauiReceipts => RootDirectory / "artifacts" / "maui-consumer";
    AbsolutePath MauiStatePath => MauiReceipts / "cells.json";

    // Outside the repository, and one per checkout so two worktrees never share it.
    AbsolutePath MauiScratch => (AbsolutePath)Path.Combine(Path.GetTempPath(), "swift-bindings-maui-consumer-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(RootDirectory)))[..8].ToLowerInvariant());

    // One app build. Runs says where a built app is launched; null means the cell ends with its build.
    sealed record MauiCellSpec(string Name, string Platform, string Configuration, string[] Arguments, string? Runs, bool ReferencesBinding);

    const string MauiRunsOnSimulator = "simulator";
    const string MauiRunsOnHost = "host";

    static readonly MauiCellSpec[] MauiCells =
    [
        new("ios-sim-debug", "ios", "Debug", ["-r", "iossimulator-arm64"], MauiRunsOnSimulator, ReferencesBinding: true),
        new("ios-sim-release", "ios", "Release", ["-r", "iossimulator-arm64"], MauiRunsOnSimulator, ReferencesBinding: true),
        new("catalyst-debug", "maccatalyst", "Debug", [], MauiRunsOnHost, ReferencesBinding: true),
        // Unsigned: a build host has no signing identity to rely on, and nothing installs this app.
        new("ios-device-release", "ios", "Release", ["-r", "ios-arm64", "-p:EnableCodeSigning=false"], Runs: null, ReferencesBinding: true),
        new("android-debug", "android", "Debug", [], Runs: null, ReferencesBinding: false),
    ];

    // What the receipt says about one cell. App is the bundle a later launch installs.
    sealed record MauiCellResult(string Name, string Verdict, string Detail, string? App, IReadOnlyList<string> Problems);

    sealed record MauiLegState(string MauiVersion, string SdkVersion, string Xcode, List<MauiCellResult> Cells);

    const string MauiPassed = "PASS";
    const string MauiFailed = "FAIL";
    const string MauiBuilt = "BUILT";

    void RunMauiConsumerLeg()
    {
        Log.Information("====================================================");
        Log.Information(" BindingTests — MAUI app consuming a binding package");
        Log.Information("   {Half}", BuildOnly ? "build half (--build-only)" : SkipBuild ? "run half (--skip-build)" : "build and run");
        Log.Information("====================================================");

        var state = SkipBuild ? LoadMauiState() : BuildMauiCells();
        if (!BuildOnly)
            foreach (var cell in MauiCells.Where(c => c.Runs != null))
            {
                var at = state.Cells.FindIndex(r => r.Name == cell.Name);
                if (state.Cells[at].Verdict == MauiBuilt)
                    state.Cells[at] = RunMauiCell(cell, state.Cells[at]);
            }

        File.WriteAllText(MauiStatePath, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        var receipt = MauiReceipt(state);
        File.WriteAllText(MauiReceipts / "receipt.txt", receipt);
        Log.Information("{Leg} receipt:{NewLine}{Receipt}", MauiLeg, Environment.NewLine, receipt);

        var accepted = BuildOnly ? new[] { MauiPassed, MauiBuilt } : [MauiPassed];
        var failures = state.Cells.Where(c => !accepted.Contains(c.Verdict)).ToList();
        if (failures.Count > 0)
            Assert.Fail($"{MauiLeg}: {failures.Count} cell(s) failed; logs in {MauiReceipts}, scratch kept in {MauiScratch}." + Environment.NewLine +
                string.Join(Environment.NewLine, failures.SelectMany(c => c.Problems.DefaultIfEmpty("no verdict").Select(p => $"{c.Name}: {p}"))));
        if (BuildOnly)
        {
            Log.Information("{Leg}: every app is built and the control failed as it must; launch them with {Leg} --skip-build.", MauiLeg, MauiLeg);
            return;
        }
        MauiScratch.DeleteDirectory();
        Log.Information("{Leg} OK — the MAUI app builds for every platform it targets and calls Swift through the binding, and the released copy check still fails the same app", MauiLeg);
    }

    string MauiReceipt(MauiLegState state)
    {
        var text = new StringBuilder();
        text.AppendLine($"maui-consumer receipt{(BuildOnly ? " (build half; the BUILT cells have not run yet)" : "")}");
        text.AppendLine($".NET SDK {state.SdkVersion}, {state.Xcode}");
        text.AppendLine($"Microsoft.Maui.Controls {state.MauiVersion} (the version the installed maui workload brings)");
        text.AppendLine($"binding {MauiFixturePackageId} {MauiLaneVersion} with SwiftBindings {MauiLaneVersion} packed from this tree; control with SwiftBindings {MauiControlSdkVersion} from nuget.org");
        text.AppendLine();
        foreach (var cell in state.Cells)
        {
            text.AppendLine($"{cell.Name,-20} {cell.Verdict,-6} {cell.Detail}");
            foreach (var problem in cell.Problems)
                text.AppendLine($"{"",-27} {problem}");
        }
        return text.ToString();
    }

    // MARK: - The build half

    MauiLegState BuildMauiCells()
    {
        // Before the long part: the one prerequisite no build error would name plainly.
        var androidSdk = RequireAndroidSdk();

        var scratch = MauiScratch;
        foreach (var dir in new[] { scratch, MauiReceipts })
        {
            if (Directory.Exists(dir)) dir.DeleteDirectory();
            dir.CreateDirectory();
        }
        RequireNoInheritedBuildFiles(scratch);
        // The repository's SDK and workload pin does not reach an app outside it, and the gate must
        // build with the toolchain it reports.
        File.Copy(RootDirectory / "global.json", scratch / "global.json");

        EnsureGeneratorBuilt();
        var nupkgDir = scratch / "packages";
        nupkgDir.CreateDirectory();
        var appleVersion = MixedPackageAppleVersion("maui", RuntimeLane);
        using (var scope = new VersionScope(MauiLaneVersion, RootDirectory, appleVersion))
            BuildLocalPackageFeed(nupkgDir, scope, MauiLeg, MauiLaneVersion, appleVersion, MauiFixturePackageId);
        var xcframework = BuildMauiFixtureXcframework(scratch / "swift");

        var candidateFeed = PackMauiBinding(scratch / "candidate", xcframework, MauiLaneVersion, MauiLaneVersion,
            feed => MixedPackNuGetConfig(nupkgDir, feed, "MauiConsumerFixture.*"));
        var candidate = CreateMauiApp(scratch / "candidate", MauiLaneVersion,
            MixedPackNuGetConfig(nupkgDir, candidateFeed, "MauiConsumerFixture.*"));
        var controlFeed = PackMauiBinding(scratch / "control", xcframework, MauiControlSdkVersion, MauiControlPackageVersion, MauiControlNuGetConfig);
        var control = CreateMauiApp(scratch / "control", MauiControlPackageVersion, MauiControlNuGetConfig(controlFeed));

        // The workload defines it per target platform, so not in the app's outer evaluation.
        var mauiVersion = ReadMauiProperty(candidate, "MauiVersion", $"-p:TargetFramework={RuntimeLane.Framework}-ios");
        if (mauiVersion.Length == 0)
            Assert.Fail($"{MauiLeg}: the maui workload defines no MauiVersion, so the app's Microsoft.Maui.Controls reference has no version.");
        var frameworks = ReadMauiProperty(candidate, "TargetFrameworks").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var missing = MauiCells.Select(c => $"{RuntimeLane.Framework}-{c.Platform}").Distinct().Except(frameworks).ToList();
        if (missing.Count > 0)
            Assert.Fail($"{MauiLeg}: the template app targets [{string.Join(", ", frameworks)}], not {string.Join(", ", missing)}; update the cells to the platforms the template targets.");
        Log.Information("  app: {Frameworks}; Microsoft.Maui.Controls {Version}", string.Join(", ", frameworks), mauiVersion);

        var state = new MauiLegState(mauiVersion, RunMauiDotnet(candidate, "sdk-version", "--version").Output.Trim(), MauiXcodeVersion(), []);
        foreach (var cell in MauiCells)
            state.Cells.Add(BuildMauiCell(cell, candidate, mauiVersion,
                cell.Platform == "android" ? [$"-p:AndroidSdkDirectory={androidSdk}"] : []));
        state.Cells.Add(BuildMauiControl(control, mauiVersion));
        return state;
    }

    MauiCellResult BuildMauiCell(MauiCellSpec cell, AbsolutePath appDir, string mauiVersion, string[] extraArguments)
    {
        Log.Information("=== {Leg} ({Cell}): building ===", MauiLeg, cell.Name);
        var (exitCode, output) = RunMauiDotnet(appDir, $"{cell.Name}.build",
            ["build", "-f", $"{RuntimeLane.Framework}-{cell.Platform}", "-c", cell.Configuration, "-nologo", .. cell.Arguments, .. extraArguments]);
        var problems = MauiConsumerVerdict.BuildProblems(exitCode, output, cell.ReferencesBinding ? MauiFixturePackageId : null).ToList();
        problems.AddRange(MauiResolutionProblems(appDir, cell.Platform, mauiVersion, cell.ReferencesBinding ? MauiLaneVersion : null));
        if (problems.Count > 0)
            return MauiCell(cell.Name, MauiFailed, "build failed", problems);
        if (cell.Runs == null)
            return MauiCell(cell.Name, MauiPassed, cell.ReferencesBinding ? "built" : "restored and built", []);

        var bundles = Directory.GetDirectories(appDir / "bin" / cell.Configuration / $"{RuntimeLane.Framework}-{cell.Platform}", "*.app", SearchOption.AllDirectories)
            .Where(d => cell.Runs == MauiRunsOnHost || d.Contains($"{Path.DirectorySeparatorChar}iossimulator-arm64{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();
        if (bundles.Count != 1)
            return MauiCell(cell.Name, MauiFailed, "no app to run", [$"expected one app bundle, found [{string.Join(", ", bundles)}]."]);
        // The run half installs this bundle only while it is still the one this tree built.
        new AppBuildReceipt($"{MauiReceiptLane}/{cell.Name}", ToolchainFingerprint, AppBuildSourceFingerprint(),
            AppBuildReceipt.BundleDigest(bundles[0]), DateTimeOffset.UtcNow).Save(bundles[0]);
        return MauiCell(cell.Name, MauiBuilt, "built, not run yet", [], bundles[0]);
    }

    MauiCellResult BuildMauiControl(AbsolutePath appDir, string mauiVersion)
    {
        Log.Information("=== {Leg} ({Cell}): building; this one must fail ===", MauiLeg, MauiControlCell);
        var (exitCode, output) = RunMauiDotnet(appDir, $"{MauiControlCell}.build",
            "build", "-f", $"{RuntimeLane.Framework}-ios", "-c", "Debug", "-nologo", "-r", "iossimulator-arm64");
        var problems = MauiConsumerVerdict.ControlProblems(exitCode, output, mauiVersion).ToList();
        problems.AddRange(MauiResolutionProblems(appDir, "ios", mauiVersion, MauiControlSdkVersion));
        return problems.Count == 0
            ? MauiCell(MauiControlCell, MauiPassed, $"red as it must be (exit {exitCode}): {MauiConsumerVerdict.ControlEvidence(output, mauiVersion)}", [])
            : MauiCell(MauiControlCell, MauiFailed, "the control did not fail as it must", problems);
    }

    static MauiCellResult MauiCell(string name, string verdict, string detail, IReadOnlyList<string> problems, string? app = null)
    {
        Log.Information("  {Cell}: {Verdict} ({Detail})", name, verdict, detail);
        foreach (var problem in problems)
            Log.Error("    {Problem}", problem);
        return new MauiCellResult(name, verdict, detail, app, problems);
    }

    // What the app restored for the cell's platform: the workload's own MAUI, and the SwiftBindings
    // runtime the cell is about, or none where the app does not reference the binding.
    IEnumerable<string> MauiResolutionProblems(AbsolutePath appDir, string platform, string mauiVersion, string? runtimeVersion)
    {
        var assets = appDir / "obj" / "project.assets.json";
        if (!File.Exists(assets))
        {
            yield return "the app did not restore (no project.assets.json).";
            yield break;
        }
        using var json = JsonDocument.Parse(File.ReadAllText(assets));
        // Keys are "net10.0-ios26.2" and, per runtime identifier, "net10.0-ios26.2/iossimulator-arm64".
        var resolved = json.RootElement.GetProperty("targets").EnumerateObject()
            .Where(t => t.Name.StartsWith($"{RuntimeLane.Framework}-{platform}", StringComparison.Ordinal))
            .SelectMany(t => t.Value.EnumerateObject()).Select(l => l.Name).Distinct(StringComparer.Ordinal).ToList();
        foreach (var (package, version) in new (string, string?)[]
                 {
                     ("Microsoft.Maui.Controls", mauiVersion), (MauiConsumerVerdict.MauiCorePackage, mauiVersion), ("SwiftBindings.Runtime", runtimeVersion),
                 })
        {
            var versions = resolved.Where(l => l.StartsWith(package + "/", StringComparison.OrdinalIgnoreCase)).Select(l => l[(package.Length + 1)..]).ToList();
            if (!versions.SequenceEqual(version == null ? [] : [version]))
                yield return $"the app resolved {package} [{string.Join(", ", versions)}] for {platform}, not {version ?? "none"}.";
        }
    }

    // MARK: - The run half

    MauiLegState LoadMauiState()
    {
        if (!File.Exists(MauiStatePath) || JsonSerializer.Deserialize<MauiLegState>(File.ReadAllText(MauiStatePath)) is not { } state)
            throw new InvalidOperationException($"{MauiLeg} --skip-build: no recorded build at {MauiStatePath}. Run {MauiLeg} --build-only first, or drop --skip-build.");
        var expected = MauiCells.Select(c => c.Name).Append(MauiControlCell).ToList();
        if (!state.Cells.Select(c => c.Name).SequenceEqual(expected))
            throw new InvalidOperationException($"{MauiLeg} --skip-build: {MauiStatePath} records [{string.Join(", ", state.Cells.Select(c => c.Name))}], not this build's cells. Run {MauiLeg} --build-only again.");

        var source = AppBuildSourceFingerprint();
        // A cell an earlier run half already launched is launched again; its app is still there only
        // if that run failed.
        foreach (var cell in MauiCells.Where(c => c.Runs != null))
        {
            var at = state.Cells.FindIndex(r => r.Name == cell.Name);
            if (state.Cells[at].App is not { } app)
                continue;
            var recorded = Directory.Exists(app) ? AppBuildReceipt.Load(app) : null;
            var refusal = AppBuildReceipt.Refusal(recorded, $"{MauiReceiptLane}/{cell.Name}", ToolchainFingerprint)
                ?? recorded!.StaleReason(source, () => AppBuildReceipt.BundleDigest(app));
            if (refusal != null)
                throw new InvalidOperationException($"{MauiLeg} --skip-build cannot run {app}: {refusal}. Run {MauiLeg} --build-only again.");
            state.Cells[at] = state.Cells[at] with { Verdict = MauiBuilt, Problems = [] };
        }
        return state;
    }

    MauiCellResult RunMauiCell(MauiCellSpec cell, MauiCellResult built)
    {
        var app = (AbsolutePath)built.App!;
        Log.Information("=== {Leg} ({Cell}): launching ===", MauiLeg, cell.Name);
        LaunchResult launch;
        string? appProcess = null;
        try
        {
            if (cell.Runs == MauiRunsOnHost)
            {
                launch = LaunchHostApp(app / "Contents" / "MacOS" / MauiAppName, [], underRosetta: false, TimeSpan.FromSeconds(Timeout));
                if (launch.Result == TestResult.Timeout)
                    appProcess = $"the app process existed (pid {launch.HungStacks?.Pid?.ToString() ?? "?"})";
            }
            else
                (launch, appProcess) = RunMauiOnSimulator(cell, app);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return MauiCell(cell.Name, MauiFailed, "not launched", [$"could not install or launch the app, so nothing ran: {e.Message}"], built.App);
        }
        var console = MauiReceipts / $"{cell.Name}.console.txt";
        File.WriteAllText(console, launch.Output + (appProcess == null ? "" : $"{Environment.NewLine}[launch budget of {Timeout} s ran out: {appProcess}]{Environment.NewLine}"));
        foreach (var line in launch.Output.Split('\n').Where(l => l.Contains(MauiConsumerVerdict.Marker, StringComparison.Ordinal)))
            Log.Information("  {Line}", line.TrimEnd());

        var problems = new List<string>();
        if (LaunchDiagnostics.LauncherNeverStartedApp(launch))
            problems.Add($"the launcher never started the app, so nothing was measured; see {console}.");
        else
            problems.AddRange(MauiConsumerVerdict.ConsoleProblems(launch.Output, cell.Configuration));
        if (launch.Result != TestResult.Success)
            problems.Add($"the app did not report TEST SUCCESS (result {launch.Result}, exit {launch.ExitCode?.ToString() ?? "?"}{(launch.CrashLogPath is { } crash ? $", crash report {crash}" : "")}).");
        if (appProcess != null)
            problems.Add($"the launch ran out of its {Timeout} s budget; {appProcess}.");
        if (launch.HungStacks is { } stacks)
            for (var i = 0; i < stacks.Samples.Count; i++)
                File.WriteAllText(MauiReceipts / $"{cell.Name}.hung-stacks-{i + 1}.txt", stacks.Samples[i].Text);
        return problems.Count == 0
            ? MauiCell(cell.Name, MauiPassed, $"built, launched, {MauiConsumerVerdict.ExpectedChecks.Count} values correct", [], built.App)
            : MauiCell(cell.Name, MauiFailed, "ran and failed", problems, built.App);
    }

    (LaunchResult Launch, string? AppProcess) RunMauiOnSimulator(MauiCellSpec cell, AbsolutePath app)
    {
        var udid = SimulatorUdidFor($"{MauiLeg} ({cell.Name})") is { Length: > 0 } pinned ? pinned : SimCtl.EnsureBootedDevice().Udid;
        string? appProcess = null;
        var launch = LaunchUntilAppRuns(() =>
        {
            // Debug and Release share one bundle ID.
            SimCtl.Uninstall(udid, MauiBundleId);
            SimCtl.Install(udid, app);
            var launchedAt = DateTime.Now;
            var result = SimCtl.Launch(udid, MauiBundleId, [], TimeSpan.FromSeconds(Timeout), MauiAppName);
            appProcess = result.Result == TestResult.Timeout
                ? SimCtl.DescribeAppProcess(udid, MauiBundleId, MauiAppName, result, launchedAt)
                : null;
            return result;
        }, $"{MauiLeg} ({cell.Name})");
        try { SimCtl.Uninstall(udid, MauiBundleId); }
        catch (InvalidOperationException e) { Log.Warning("Could not remove the app from the simulator: {Message}", e.Message); }
        return (launch, appProcess);
    }

    // MARK: - The app and the binding

    // The workload's own template, plus the package reference and the probe.
    AbsolutePath CreateMauiApp(AbsolutePath root, string packageVersion, string nugetConfig)
    {
        var appDir = root / MauiAppName;
        File.WriteAllText(root / "NuGet.config", nugetConfig);
        var (exitCode, output) = RunMauiDotnet(root, $"{root.Name}.template",
            "new", "maui", "-n", MauiAppName, "-o", appDir, "--applicationId", MauiBundleId, "--no-restore");
        var csproj = appDir / $"{MauiAppName}.csproj";
        if (exitCode != 0 || !File.Exists(csproj))
            Assert.Fail($"{MauiLeg}: `dotnet new maui` failed (exit {exitCode}). The template comes with the maui workload; install it with `dotnet workload install maui`.\n{output}");

        const string end = "</Project>";
        var project = File.ReadAllText(csproj);
        var at = project.LastIndexOf(end, StringComparison.Ordinal);
        File.WriteAllText(csproj, project[..at] + $"""
            	<ItemGroup Condition="$([MSBuild]::GetTargetPlatformIdentifier('$(TargetFramework)')) == 'ios' Or $([MSBuild]::GetTargetPlatformIdentifier('$(TargetFramework)')) == 'maccatalyst'">
            		<PackageReference Include="{MauiFixturePackageId}" Version="{packageVersion}" />
            	</ItemGroup>

            """ + project[at..]);

        var fixture = RootDirectory / "BindingTests" / "Fixtures" / "MauiConsumer";
        File.Copy(fixture / "MauiConsumerProbe.cs", appDir / "MauiConsumerProbe.cs");
        foreach (var platform in new[] { "iOS", "MacCatalyst" })
            File.Copy(fixture / "AppDelegate.cs", appDir / "Platforms" / platform / "AppDelegate.cs", overwrite: true);
        return appDir;
    }

    AbsolutePath PackMauiBinding(AbsolutePath root, AbsolutePath xcframework, string sdkVersion, string packageVersion, Func<AbsolutePath, string> nugetConfig)
    {
        var bindingDir = root / "binding";
        var feed = root / "binding-output";
        bindingDir.CreateDirectory();
        feed.CreateDirectory();
        File.WriteAllText(bindingDir / "NuGet.config", nugetConfig(feed));
        File.WriteAllText(bindingDir / $"{MauiFixtureModule}.csproj", $"""
            <Project Sdk="SwiftBindings.Sdk/{sdkVersion}">
              <PropertyGroup>
                <TargetFrameworks>{RuntimeLane.Framework}-ios;{RuntimeLane.Framework}-maccatalyst</TargetFrameworks>
                <PackageId>{MauiFixturePackageId}</PackageId>
                <PackageVersion>{packageVersion}</PackageVersion>
              </PropertyGroup>
              <ItemGroup>
                <SwiftFramework Include="{xcframework}" />
              </ItemGroup>
            </Project>
            """);
        Log.Information("=== {Leg}: packing the fixture binding with SwiftBindings.Sdk {Version} ===", MauiLeg, sdkVersion);
        var (exitCode, output) = RunMauiDotnet(bindingDir, $"{root.Name}.binding", "pack", $"{MauiFixtureModule}.csproj", "-c", "Release", "-o", feed, "-nologo");
        if (exitCode != 0 || !File.Exists(feed / $"{MauiFixturePackageId}.{packageVersion}.nupkg"))
            Assert.Fail($"{MauiLeg}: the fixture binding did not pack with SwiftBindings.Sdk {sdkVersion} (exit {exitCode}); log in {MauiReceipts}.\n" +
                string.Join(Environment.NewLine, MauiConsumerVerdict.ErrorLines(output)));
        return feed;
    }

    static string MauiControlNuGetConfig(AbsolutePath feed) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <configuration>
          <packageSources>
            <clear />
            <add key="maui-control-fixture" value="{feed}" />
            <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
          </packageSources>
          <packageSourceMapping>
            <packageSource key="maui-control-fixture">
              <package pattern="MauiConsumerFixture.*" />
            </packageSource>
            <packageSource key="nuget.org">
              <package pattern="*" />
            </packageSource>
          </packageSourceMapping>
        </configuration>
        """;

    // The library the multi-toolchain package gate binds, built for a device, the simulator and Mac
    // Catalyst (universal there, so the app may take either architecture).
    AbsolutePath BuildMauiFixtureXcframework(AbsolutePath root)
    {
        var sources = new[] { (RootDirectory / "build" / "scripts" / "multi-toolchain-fixtures" / $"{MauiFixtureModule}.swift").ToString() };
        var ios = ApplePlatform.IOS;
        var catalyst = ApplePlatform.MacCatalyst;
        var create = new CreateXcframeworkSettings();
        foreach (var (slice, target, sdk, suffix, plist) in new[]
                 {
                     (ios.DeviceSliceId!, ios.DeviceTarget!, ios.DeviceSdkName!, ios.DeviceModuleSuffix!, ios.DevicePlistPlatform!),
                     (ios.SimulatorSliceId, ios.SimulatorTarget, ios.SimulatorSdkName, ios.SimulatorModuleSuffix, ios.SimulatorPlistPlatform),
                 })
        {
            var framework = root / slice / $"{MauiFixtureModule}.framework";
            CompileModuleSlice(MauiFixtureModule, target, XcRun.GetSdkPath(sdk).ToString(), suffix, ios.MinOsVersion, plist,
                framework, sources, frameworkSearchPaths: null);
            create = create.AddFrameworkPath(framework);
        }
        create = create.AddFrameworkPath(BuildFatFrameworkSlice(root, "maccatalyst", sources,
            armTarget: catalyst.SimulatorTarget, armSuffix: catalyst.SimulatorModuleSuffix,
            x64Target: ApplePlatform.MacCatalystX64.SimulatorTarget, x64Suffix: ApplePlatform.MacCatalystX64.SimulatorModuleSuffix,
            sdkName: catalyst.SimulatorSdkName, minOs: catalyst.MinOsVersion, plistPlatform: catalyst.SimulatorPlistPlatform,
            module: MauiFixtureModule));
        var xcframework = root / $"{MauiFixtureModule}.xcframework";
        XcodeBuild.ExecuteCreateXcframework(create.SetOutputPath(xcframework));
        return xcframework;
    }

    // MARK: - Host

    static AbsolutePath RequireAndroidSdk()
    {
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("ANDROID_HOME"),
            Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Android", "sdk"),
        };
        var found = candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && Directory.Exists(Path.Combine(c, "platforms")));
        if (found == null)
            Assert.Fail($"{MauiLeg}: no Android SDK in ANDROID_HOME, ANDROID_SDK_ROOT or ~/Library/Android/sdk, and the app's Android target needs one. " +
                "Install it from any .NET Android or MAUI project with `dotnet build -t:InstallAndroidDependencies -f net10.0-android " +
                "-p:AndroidSdkDirectory=<dir> -p:AcceptAndroidSDKLicenses=true`, then set ANDROID_HOME to that directory.");
        return (AbsolutePath)found!;
    }

    // An app under a directory holding any of these would build with settings no user has.
    static void RequireNoInheritedBuildFiles(AbsolutePath scratch)
    {
        for (var dir = new DirectoryInfo(scratch); dir != null; dir = dir.Parent)
            foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "Directory.Build.rsp" })
                if (File.Exists(Path.Combine(dir.FullName, name)))
                    Assert.Fail($"{MauiLeg}: the app would inherit {Path.Combine(dir.FullName, name)}; point TMPDIR at a directory outside any such tree.");
    }

    string ReadMauiProperty(AbsolutePath appDir, string property, params string[] arguments)
    {
        var (exitCode, output) = RunMauiDotnet(appDir, $"property-{property}", ["msbuild", $"{MauiAppName}.csproj", $"-getProperty:{property}", .. arguments]);
        if (exitCode != 0)
            Assert.Fail($"{MauiLeg}: could not evaluate {property} of the MAUI app (exit {exitCode}).\n{output}");
        return output.Trim();
    }

    static string MauiXcodeVersion()
    {
        var run = HungProcessSampler.RunBounded(new HungProcessSampler.Command("xcodebuild", ["-version"]), TimeSpan.FromMinutes(2));
        return run.TimedOut ? "Xcode version unknown" : string.Join(" ", run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    // Runs dotnet as a user of the app would, except for a private package cache: the gate's
    // throwaway versions never enter the shared one, and a package cached by an earlier run cannot
    // stand in for this run's.
    (int ExitCode, string Output) RunMauiDotnet(AbsolutePath workingDirectory, string log, params string[] arguments)
    {
        Log.Information("  dotnet {Arguments}  (in {Dir})", string.Join(" ", arguments), workingDirectory);
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        info.Environment["NUGET_PACKAGES"] = MauiScratch / "nuget-cache";
        // No idle build node outlives the run holding files of the scratch tree.
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        var clock = Stopwatch.StartNew();
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit((int)MauiDotnetBound.TotalMilliseconds))
        {
            try { process.Kill(entireProcessTree: true); }
            catch { /* Best-effort */ }
            Assert.Fail($"{MauiLeg}: dotnet {string.Join(" ", arguments)} did not finish within {MauiDotnetBound.TotalMinutes:0} minutes.");
        }
        var output = stdout.Result + stderr.Result;
        File.WriteAllText(MauiReceipts / $"{log}.log", output);
        Log.Information("    exit {ExitCode} after {Elapsed:0} s", process.ExitCode, clock.Elapsed.TotalSeconds);
        return (process.ExitCode, output);
    }
}
