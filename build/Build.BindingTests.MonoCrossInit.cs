// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Build.BindingTests.MonoCrossInit.cs — opt-in Mono gate for a binding's module initializer that
// another assembly never triggers.
//
// A binding registers its simple enums' Swift metadata, case codecs and conformance symbols from
// its module initializer. Mono runs a module's initializer before code in that module first runs,
// and a C# enum has no code: another assembly that only uses the enum as a type argument
// (SwiftOptional<Mode>, SwiftArray<Mode>, a codec or conformance lookup), as a binding returning
// another binding's enum does, never runs it. The runtime's registries therefore run the owning
// module's initializer on a miss and look again, and SwiftArray/SwiftOptional/SwiftResult do not
// keep a failed metadata resolution. The single-assembly RuntimeTestsApp cannot reach this: there
// the binding's initializer always runs.
//
// The leg binds a one-enum Swift module (BindingTests/Fixtures/MonoCrossInit/Swift) through
// SwiftBindings.Sdk, so the enum and its registrations are exactly what the generator emits, packs
// it, and consumes it from a separate app assembly by PackageReference. The binding project also
// compiles a second [ModuleInitializer] that prints a line; the C# compiler folds both into the one
// module constructor, so the line marks when the generated registrations ran. The app
// (Fixtures/MonoCrossInit/App) prints a start line, then one line per lookup: the codec,
// conformance, Optional, Array and Result lookups of the binding's enum, then the same containers
// over enums of the app whose metadata is registered only after a first use failed. A module
// initializer runs once per process, so the app is launched once per binding lookup with that
// lookup first. MonoCrossInitVerdict requires every check line to carry exactly its expected value
// and the initializer to have run once, after the start line and before the first check line
// reported: a run whose initializer ran eagerly for some other reason fails as not reproducing the
// case instead of passing.
//
// Mono only: the iOS Simulator (the default), Mac Catalyst (--catalyst) and a phone under Mono
// full-AOT (--device --mono-aot). Every app is built before any runs.
//
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nuke.Common;
using Nuke.Common.IO;
using Nuke.Common.Tooling;
using Nuke.Common.Tools.DotNet;
using Serilog;
using static Nuke.Common.Tools.DotNet.DotNetTasks;

partial class Build
{
    [Parameter("Opt-in: bind a one-enum Swift module, pack it, and run a separate app assembly that uses the enum only as a type argument, asserting on Mono that the binding's registrations resolve and that the first registry lookup ran the binding's module initializer. --sim (the default), --catalyst, --device --mono-aot. Never part of the default run or --compile-only.")]
    readonly bool MonoCrossInit;

    const string CrossInitVersion = "0.0.0-crossinit";
    const string CrossInitModule = "SbCrossInit";
    const string CrossInitPackageId = "MonoCrossInitFixture.SbCrossInit";
    const string CrossInitAppName = "CrossInitApp";
    const string CrossInitBundleId = "com.swiftbindings.crossinit";
    const string CrossInitLeg = "--mono-crossinit";

    string CrossInitLaneVersion => MixedPackageLaneVersion(CrossInitVersion, RuntimeLane);
    string CrossInitLaneAppleVersion => MixedPackageAppleVersion("crossinit", RuntimeLane);
    AbsolutePath CrossInitScratch => RootDirectory / "artifacts" / "mono-crossinit";
    AbsolutePath CrossInitFixtureSources => RootDirectory / "BindingTests" / "Fixtures" / "MonoCrossInit";

    // Where an app of the leg runs. Each is a Mono runtime: the simulator's, Mac Catalyst's, and a
    // phone's full-AOT one.
    sealed record CrossInitPlatform(string Name, string TfmPlatform, string Rid, bool OnDevice, bool Catalyst);

    sealed record CrossInitRun(CrossInitPlatform Platform, IReadOnlyList<string> Failures);

    void RunMonoCrossInitLeg(bool sim, bool catalyst, bool device)
    {
        Log.Information("====================================================");
        Log.Information(" BindingTests — cross-assembly module initializer (Mono)");
        Log.Information("   sim: {Sim}   catalyst: {Catalyst}   device (Mono full-AOT): {Device}", sim, catalyst, device);
        Log.Information("====================================================");

        // The SDK package ships SwiftInterfaceParser and the binding build runs it; a fresh profile
        // workspace has not built it yet.
        EnsureGeneratorBuilt();
        var stagedBinary = SwiftInterfaceParserStagingDir / "SwiftInterfaceParser";
        if (!File.Exists(stagedBinary))
            throw new InvalidOperationException($"{CrossInitLeg}: SwiftInterfaceParser is missing at '{stagedBinary}'.");

        var platforms = new List<CrossInitPlatform>();
        if (sim) platforms.Add(new CrossInitPlatform("simulator", "ios", "iossimulator-arm64", OnDevice: false, Catalyst: false));
        if (catalyst) platforms.Add(new CrossInitPlatform("catalyst", "maccatalyst", ApplePlatform.MacCatalyst.Rid!, OnDevice: false, Catalyst: true));
        if (device) platforms.Add(new CrossInitPlatform("device-monoaot", "ios", "ios-arm64", OnDevice: true, Catalyst: false));

        var scratch = CrossInitScratch;
        if (Directory.Exists(scratch)) scratch.DeleteDirectory();
        var nupkgDir = scratch / "packages";
        var bindingDir = scratch / "binding";
        var bindingOut = scratch / "binding-output";
        var receipts = scratch / "receipts";
        foreach (var dir in new[] { nupkgDir, bindingDir, bindingOut, receipts })
            dir.CreateDirectory();

        using var scope = new VersionScope(CrossInitLaneVersion, RootDirectory, CrossInitLaneAppleVersion);
        BuildLocalPackageFeed(nupkgDir, scope, CrossInitLeg, CrossInitLaneVersion, CrossInitLaneAppleVersion, CrossInitPackageId);

        var withIos = sim || device;
        var xcframework = BuildCrossInitXcframework(scratch / "swift", withIos, catalyst);
        var tfms = new List<string>();
        if (withIos) tfms.Add($"{RuntimeLane.Framework}-ios");
        if (catalyst) tfms.Add($"{RuntimeLane.Framework}-maccatalyst");
        WriteCrossInitBinding(bindingDir, nupkgDir, xcframework, tfms, CrossInitLaneVersion);
        File.Copy(CrossInitFixtureSources / "Binding" / "ModuleInitializerMarker.cs", bindingDir / "ModuleInitializerMarker.cs");

        Log.Information("=== {Leg}: packing the binding ===", CrossInitLeg);
        DotNetPack(s => s
            .SetProject(bindingDir / $"{CrossInitModule}.csproj")
            .SetConfiguration("Release")
            .SetOutputDirectory(bindingOut)
            .EnableNoLogo()
            .SetVerbosity(DotNetVerbosity.quiet));
        var nupkg = bindingOut / $"{CrossInitPackageId}.{CrossInitLaneVersion}.nupkg";
        if (!File.Exists(nupkg))
            Assert.Fail($"{CrossInitLeg}: the binding package was not produced at {nupkg}.");

        var builds = new List<(CrossInitPlatform Platform, AbsolutePath AppDir, AbsolutePath AppPath)>();
        foreach (var platform in platforms)
        {
            var appDir = scratch / $"app-{platform.Name}";
            appDir.CreateDirectory();
            WriteCrossInitApp(appDir, platform, RuntimeLane, CrossInitLaneVersion);
            File.WriteAllText(appDir / "NuGet.config", MixedPackNuGetConfig(nupkgDir, bindingOut, "MonoCrossInitFixture.*"));
            var appPath = platform.Catalyst
                ? BuildCrossInitCatalystApp(appDir, platform)
                : BuildPackageConsumer(appDir, CrossInitAppName, platform.OnDevice, CrossInitLeg, platform.Name, monoAot: platform.OnDevice, rid: platform.Rid);
            builds.Add((platform, appDir, appPath));
        }

        var runs = builds.Select(b => RunCrossInitApp(b.Platform, b.AppPath, receipts)).ToList();

        var receipt = string.Join(Environment.NewLine, runs.Select(r =>
            $"{r.Platform.Name}: {(r.Failures.Count == 0 ? "ok" : $"FAILED ({r.Failures.Count})")}"));
        File.WriteAllText(receipts / "receipt.txt", receipt + Environment.NewLine);
        Log.Information("{Leg} receipt:{NewLine}{Receipt}", CrossInitLeg, Environment.NewLine, receipt);

        var failures = runs.SelectMany(r => r.Failures.Select(f => $"{r.Platform.Name}: {f}")).ToList();
        if (failures.Count > 0)
            Assert.Fail($"{CrossInitLeg}:" + Environment.NewLine + string.Join(Environment.NewLine, failures));

        // Scratch apps and packages are large; keep the receipts.
        foreach (var dir in builds.Select(b => b.AppDir).Append(bindingDir))
            foreach (var output in new[] { dir / "bin", dir / "obj" })
                if (Directory.Exists(output)) output.DeleteDirectory();
        foreach (var dir in new[] { nupkgDir, bindingOut, scratch / "swift" })
            if (Directory.Exists(dir)) dir.DeleteDirectory();
        Log.Information("{Leg} OK — the binding's enum resolved from another assembly on every platform, and the first lookup ran its module initializer", CrossInitLeg);
    }

    // Launches the app once per cross-assembly check, each launch running that check first: a module
    // initializer runs once per process, so only a launch's first lookup meets the binding's
    // registrations missing.
    CrossInitRun RunCrossInitApp(CrossInitPlatform platform, AbsolutePath appPath, AbsolutePath receipts)
    {
        var failures = new List<string>();
        foreach (var (first, _) in MonoCrossInitVerdict.CrossChecks)
        {
            var label = $"{platform.Name} first={first}";
            string[] arguments = ["--xinit-first", first];
            LaunchResult result;
            try
            {
                if (platform.Catalyst)
                {
                    Log.Information("=== {Leg} ({Label}): launching ===", CrossInitLeg, label);
                    result = LaunchHostApp(appPath / "Contents" / "MacOS" / CrossInitAppName, arguments, underRosetta: false, TimeSpan.FromSeconds(Timeout));
                }
                else
                    result = LaunchPackageConsumer(appPath, CrossInitAppName, CrossInitBundleId, platform.OnDevice, CrossInitLeg, label, arguments);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ProcessException)
            {
                failures.Add($"first={first}: could not deploy or launch the app, so nothing ran: {ex.Message}");
                continue;
            }
            File.WriteAllText(receipts / $"{platform.Name}-{first}-console.txt", result.Output);
            Log.Information("=== CONSUMER OUTPUT ({Label}) ==={NewLine}{Output}", label, Environment.NewLine, result.Output);

            if (LaunchDiagnostics.LauncherNeverStartedApp(result))
            {
                failures.Add($"first={first}: the launcher never started the app, so nothing was measured.");
                continue;
            }
            var problems = MonoCrossInitVerdict.Problems(result.Output, CrossInitModule, first);
            failures.AddRange(problems.Select(p => $"first={first}: {p}"));
            if (result.Result != TestResult.Success)
                failures.Add($"first={first}: the app did not report TEST SUCCESS (result={result.Result}).");
        }
        return new CrossInitRun(platform, failures);
    }

    // The bound module: one dynamic framework slice per platform the run needs. iOS ships both the
    // device and the simulator slice, which the SDK's default wrapper build expects.
    AbsolutePath BuildCrossInitXcframework(AbsolutePath root, bool ios, bool catalyst)
    {
        if (Directory.Exists(root)) root.DeleteDirectory();
        root.CreateDirectory();
        var sources = new[] { (CrossInitFixtureSources / "Swift" / "CrossInitMode.swift").ToString() };
        var slices = new List<(string Target, string SdkName, string Suffix, string MinOs, string PlistPlatform, string SliceId)>();
        if (ios)
        {
            var p = ApplePlatform.IOS;
            slices.Add((p.DeviceTarget!, p.DeviceSdkName!, p.DeviceModuleSuffix!, p.MinOsVersion, p.DevicePlistPlatform!, p.DeviceSliceId!));
            slices.Add((p.SimulatorTarget, p.SimulatorSdkName, p.SimulatorModuleSuffix, p.MinOsVersion, p.SimulatorPlistPlatform, p.SimulatorSliceId));
        }
        if (catalyst)
        {
            var p = ApplePlatform.MacCatalyst;
            slices.Add((p.SimulatorTarget, p.SimulatorSdkName, p.SimulatorModuleSuffix, p.MinOsVersion, p.SimulatorPlistPlatform, p.SimulatorSliceId));
        }

        var settings = new CreateXcframeworkSettings().SetOutputPath(root / $"{CrossInitModule}.xcframework");
        foreach (var slice in slices)
        {
            var framework = root / slice.SliceId / $"{CrossInitModule}.framework";
            CompileModuleSlice(CrossInitModule, slice.Target, XcRun.GetSdkPath(slice.SdkName).ToString(), slice.Suffix, slice.MinOs,
                slice.PlistPlatform, framework, sources, frameworkSearchPaths: null);
            settings = settings.AddFrameworkPath(framework);
        }
        XcodeBuild.ExecuteCreateXcframework(settings);
        Log.Information("  built {Module}.xcframework ({Slices})", CrossInitModule, string.Join(", ", slices.Select(s => s.SliceId)));
        return root / $"{CrossInitModule}.xcframework";
    }

    static void WriteCrossInitBinding(AbsolutePath bindingDir, AbsolutePath nupkgDir, AbsolutePath xcframework,
        IReadOnlyList<string> tfms, string packageVersion)
    {
        // A single target framework stays unsuffixed in TargetFramework, the shape the SDK detects
        // its platform from; two go in TargetFrameworks.
        var frameworks = tfms.Count == 1
            ? $"<TargetFramework>{tfms[0]}</TargetFramework>"
            : $"<TargetFrameworks>{string.Join(";", tfms)}</TargetFrameworks>";
        File.WriteAllText(bindingDir / $"{CrossInitModule}.csproj", $"""
            <Project Sdk="SwiftBindings.Sdk/{packageVersion}">
              <PropertyGroup>
                {frameworks}
                <PackageId>{CrossInitPackageId}</PackageId>
                <PackageVersion>{packageVersion}</PackageVersion>
                <IsPackable>true</IsPackable>
                <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
                <NoWarn>$(NoWarn);CS0649;CS0114;CA1416;CS8604</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <SwiftFramework Include="{xcframework}" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(bindingDir / "NuGet.config", MixedPackNuGetConfig(nupkgDir, fixtureNupkgDir: null));
    }

    void WriteCrossInitApp(AbsolutePath appDir, CrossInitPlatform platform, RuntimeTestLane lane, string packageVersion)
    {
        File.WriteAllText(appDir / $"{CrossInitAppName}.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>{lane.Framework}-{platform.TfmPlatform}</TargetFramework>
                <RuntimeIdentifier>{platform.Rid}</RuntimeIdentifier>
                {MixedConsumerRuntimeProperties(lane, platform.OnDevice, monoAot: platform.OnDevice)}
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <IsPackable>false</IsPackable>
                <ApplicationId>{CrossInitBundleId}</ApplicationId>
                <ApplicationDisplayVersion>1.0</ApplicationDisplayVersion>
                <ApplicationVersion>1</ApplicationVersion>
                <SupportedOSPlatformVersion>15.0</SupportedOSPlatformVersion>
                <NoWarn>$(NoWarn);CA1416;CA1422{(platform.OnDevice ? ";IL2121" : "")}</NoWarn>
              </PropertyGroup>
              <PropertyGroup Condition="'$(RuntimeIdentifier)' == 'iossimulator-arm64' OR $(TargetFramework.EndsWith('-maccatalyst'))">
                <MtouchLink>None</MtouchLink>
              </PropertyGroup>
              <!-- Device code signing (the development identity RuntimeTestsApp uses). -->
              <PropertyGroup Condition="'$(RuntimeIdentifier)' == 'ios-arm64'">
                <CodesignKey>Apple Development: Justin Wojciechowski (2YJ2TQ6Q7Q)</CodesignKey>
                <CodesignProvision>Swift Bindings Dev</CodesignProvision>
                <TeamIdentifierPrefix>HM68F9PH26</TeamIdentifierPrefix>
              </PropertyGroup>
              <ItemGroup>
                <None Include="Info.plist" />
                <PackageReference Include="{CrossInitPackageId}" Version="{packageVersion}" />
              </ItemGroup>
            </Project>
            """);
        File.Copy(CrossInitFixtureSources / "App" / "Program.cs", appDir / "Program.cs");
        File.WriteAllText(appDir / "Info.plist",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
            "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
            "<plist version=\"1.0\">\n<dict>\n" +
            "    <key>UIApplicationSceneManifest</key>\n" +
            "    <dict>\n" +
            "        <key>UIApplicationSupportsMultipleScenes</key>\n" +
            "        <false/>\n" +
            "        <key>UISceneConfigurations</key>\n" +
            "        <dict/>\n" +
            "    </dict>\n" +
            "</dict>\n</plist>\n");
    }

    // A single-RID Mac Catalyst app; its bundle sits under the configuration and RID it was built for.
    AbsolutePath BuildCrossInitCatalystApp(AbsolutePath appDir, CrossInitPlatform platform)
    {
        var config = RuntimeLane.BuildConfiguration(device: false, monoAot: false);
        Log.Information("=== {Leg} ({Label}): building the consumer ===", CrossInitLeg, platform.Name);
        DotNetBuild(s => s
            .SetProjectFile(appDir / $"{CrossInitAppName}.csproj")
            .SetConfiguration(config)
            .EnableNoLogo()
            .SetVerbosity(DotNetVerbosity.quiet));
        var bundles = Directory.GetDirectories(appDir / "bin", $"{CrossInitAppName}.app", SearchOption.AllDirectories)
            .Where(d => d.Split(Path.DirectorySeparatorChar).Contains(config) && d.Split(Path.DirectorySeparatorChar).Contains(platform.Rid))
            .ToList();
        if (bundles.Count != 1)
            throw new Exception($"{CrossInitLeg} ({platform.Name}): expected one {CrossInitAppName}.app under {appDir / "bin"}, found [{string.Join(", ", bundles)}].");
        Log.Information("    app bundle: {Path}", bundles[0]);
        return (AbsolutePath)bundles[0];
    }
}
