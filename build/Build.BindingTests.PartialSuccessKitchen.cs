// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Build.BindingTests.PartialSuccessKitchen.cs — opt-in "partial-success kitchen" product gate.
//
// Proves the day-1 product promise for a third-party consumer: a tiny pure-Swift library that
// intentionally contains a few hard, unsupported shapes still yields a CLEAN PARTIAL binding —
// the generator exits 0, the emitted C# compiles, and the skip report honestly accounts for every
// dropped shape with a defensible disposition (no Review-tier surprises, no dangling wrapper
// symbols). The fixture lives at BindingTests/Sources/PartialSuccessKitchen/ and deliberately mixes
// must-emit "positive control" types with a dozen skip shapes (SwiftUI View, PATs/existentials,
// closure-bearing members, parameter packs, internal-parent members, Codable synthesis, …).
//
// This is a compile-gate-shaped leg (host-only: build a standalone simulator-slice xcframework,
// generate, compile-check the generated C#, build one default-trimmed consumer app, assert the
// report) with NO sim/device run — so it is fast and hermetic, but it is OPT-IN and never part of
// the default `nuke binding-tests` run or `--compile-only`. It is fail-closed on all of its
// assertions: a non-zero generator exit, a C# compile failure, an IL trim warning in the consumer
// app's build, an unmet design floor, or drift against the frozen
// build/baselines/partial-success-kitchen-baseline.json all fail the gate.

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
    [Parameter("Opt-in: build the PartialSuccessKitchen fixture, generate + compile it, and assert the skip report against build/baselines/partial-success-kitchen-baseline.json. Host-only; never part of the default run or --compile-only.")]
    readonly bool PartialSuccessKitchen;

    const string KitchenModule = "PartialSuccessKitchen";
    const string KitchenWrapperModule = "PartialSuccessKitchenSwiftBindings";

    // The must-emit positive controls (§5 of the fixture design). Their presence in the generated
    // C# is what proves the binding is a genuine PARTIAL success, not an empty shell. The proxy of
    // a protocol whose parent lives in an SDK module the run never loads
    // (InheritedForeignRequirement.swift) proves that parent's requirements were read and bound
    // rather than the conformance withdrawn.
    static readonly string[] KitchenPositiveControls = { "KitchenOk", "KitchenOkClass", "KitchenForeignChildConfigurationProxy" };

    AbsolutePath KitchenSourceDir => BindingTestsDir / "Sources" / KitchenModule;
    AbsolutePath KitchenScratch => RootDirectory / "artifacts" / "partial-success-kitchen";
    AbsolutePath KitchenBaselinePath => BaselinesDir / "partial-success-kitchen-baseline.json";

    void RunPartialSuccessKitchenGate()
    {
        Log.Information("=================================================");
        Log.Information(" BindingTests — partial-success kitchen gate");
        Log.Information("=================================================");

        EnsureGeneratorBuilt();

        var scratch = KitchenScratch;
        if (Directory.Exists(scratch)) scratch.DeleteDirectory();
        scratch.CreateDirectory();

        // 1. Build a standalone simulator-slice xcframework from the kitchen source. One slice is
        //    enough: generation reads the swiftinterface + ABI JSON, and this gate never links or
        //    runs the binding on a device.
        var xcframework = BuildKitchenXcframework(scratch / "build");

        // 2. Generate — capture the live process exit code (the primary product signal).
        var outputDir = scratch / "output";
        outputDir.CreateDirectory();
        var (exitCode, generatorLog) = RunKitchenGenerator(xcframework, outputDir);

        if (exitCode != 0)
        {
            Log.Error("--partial-success-kitchen: generator exited {ExitCode} (expected 0). A module of intentionally-"
                + "unsupported shapes must still generate a clean partial binding.", exitCode);
            foreach (var line in generatorLog) Log.Error("  [generator] {Line}", line);
            throw new Exception($"--partial-success-kitchen: generator exit {exitCode} ≠ 0 (fail-closed).");
        }

        // SWIFTBIND108 (dangling wrapper EntryPoint) is a hard generation-time integrity failure, so
        // exit 0 already implies it did not fire — assert on the captured log too so a future change
        // that demotes it can never slip a dangling symbol through this gate silently.
        if (generatorLog.Any(l => l.Contains("SWIFTBIND108", StringComparison.Ordinal)))
            throw new Exception("--partial-success-kitchen: generator log contains SWIFTBIND108 (dangling wrapper EntryPoint) — integrity must stay hard.");

        // 3. Compile-check the generated C# — a real `dotnet build`, not a string assert.
        AssertKitchenCompiles(outputDir);

        // 4. Positive controls must be present in the emitted C# (the "partial" is not an empty shell).
        AssertKitchenPositiveControls(outputDir);

        // 4b. An ordinary app that consumes the binding builds with no trim warning from it or the
        //     runtime under the platform's default trimming.
        AssertKitchenConsumerTrimClean(outputDir);

        // 5. Parse the skip report and enforce the design floors + exact drift against the baseline.
        var reportPath = outputDir / "binding-report.json";
        if (!File.Exists(reportPath))
            throw new Exception($"--partial-success-kitchen: binding-report.json missing at {reportPath} — cannot verify the skip report.");
        var report = KitchenReportProjection.ParseReport(File.ReadAllText(reportPath));

        var floorFailures = PartialSuccessKitchenBaseline.CheckFloors(report);
        if (floorFailures.Count > 0)
        {
            foreach (var f in floorFailures) Log.Error("  ✗ floor: {Failure}", f);
            throw new Exception($"--partial-success-kitchen: {floorFailures.Count} design floor(s) violated — see log.");
        }
        LogKitchenReport(report);

        var baseline = PartialSuccessKitchenBaseline.Load(KitchenBaselinePath);
        var baselineEmpty = baseline.ByReason.Count == 0 && baseline.ByDisposition.Count == 0;
        if (baselineEmpty)
        {
            ProfileContext.AssertBaselineWriteAllowed("Seeding the partial-success kitchen baseline");
            // First green run seeds the frozen budget. Floors already passed above, so the seed can
            // never capture a degenerate report. Commit the emitted baseline alongside the fixture.
            var seeded = PartialSuccessKitchenBaseline.FromReport(report, ReadHeadShaShort());
            seeded.Save(KitchenBaselinePath);
            Log.Warning("--partial-success-kitchen: no committed baseline found — SEEDED {Path} from this run. "
                + "Review and commit it; subsequent runs compare exactly against it.", KitchenBaselinePath);
        }
        else
        {
            var drift = baseline.Compare(report);
            if (drift.Count > 0)
            {
                foreach (var d in drift) Log.Error("  ✗ drift: {Drift}", d);
                throw new Exception($"--partial-success-kitchen: {drift.Count} report drift(s) vs {KitchenBaselinePath.Name}. "
                    + "Either the generator regressed on these shapes, or the change is intentional and the baseline must be "
                    + "reseeded in the same commit.");
            }
            Log.Information("--partial-success-kitchen: report matches frozen baseline (git_sha {Sha}).", baseline.GitSha);
        }

        Log.Information("--partial-success-kitchen PASSED — generator exit 0, C# compiles, {Controls} positive controls emitted, "
            + "ReviewCount 0, report honest.", KitchenPositiveControls.Length);
    }

    // Builds a single simulator-slice xcframework from the kitchen Swift source, reusing the shared
    // CompileModuleSlice recipe (dylib + swiftinterface + ABI JSON + TBD + plist) so the generator
    // sees exactly the artifact shape it consumes for the main test lib.
    AbsolutePath BuildKitchenXcframework(AbsolutePath buildRoot)
    {
        if (Directory.Exists(buildRoot)) buildRoot.DeleteDirectory();
        buildRoot.CreateDirectory();

        var ios = ApplePlatform.IOS;
        var sdkPath = XcRun.GetSdkPath(ios.SimulatorSdkName);
        var simBuildDir = buildRoot / ios.SimulatorSliceId;
        var frameworkDir = simBuildDir / $"{KitchenModule}.framework";

        var sources = Directory.GetFiles(KitchenSourceDir, "*.swift", SearchOption.AllDirectories).ToList();
        if (sources.Count == 0)
            throw new Exception($"--partial-success-kitchen: no Swift sources found under {KitchenSourceDir}.");

        Log.Information("=== partial-success-kitchen: building {Module} simulator slice ({Count} source file(s)) ===",
            KitchenModule, sources.Count);
        CompileModuleSlice(
            KitchenModule, ios.SimulatorTarget, sdkPath,
            ios.SimulatorModuleSuffix, ios.MinOsVersion, ios.SimulatorPlistPlatform,
            frameworkDir, sources, frameworkSearchPaths: new[] { simBuildDir.ToString() });

        var xcframeworkPath = buildRoot / $"{KitchenModule}.xcframework";
        if (Directory.Exists(xcframeworkPath)) xcframeworkPath.DeleteDirectory();
        XcodeBuild.ExecuteCreateXcframework(new CreateXcframeworkSettings()
            .AddFrameworkPath(frameworkDir)
            .SetOutputPath(xcframeworkPath));

        Log.Information("  built kitchen xcframework: {Path}", xcframeworkPath);
        return xcframeworkPath;
    }

    // Runs the generator against the kitchen xcframework and returns its exit code + captured output.
    // --strict-inputs is intentionally OFF: the kitchen proves the DEFAULT product path (a plain
    // consumer generate), where unsupported shapes are honest skips, not degraded-input hard fails.
    (int ExitCode, IReadOnlyList<string> Log) RunKitchenGenerator(AbsolutePath xcframework, AbsolutePath outputDir)
    {
        var genArgs = new List<string>
        {
            $"\"{GeneratorDll}\"",
            $"--xcframework \"{xcframework}\"",
            $"-o \"{outputDir}\"",
            $"--async-library {KitchenWrapperModule}",
            // The lane's framework, matching the compile check below and the main regeneration.
            $"--target-framework {ApplePlatform.IOS.GetTfm(BtFramework)}",
        };

        Log.Information("=== partial-success-kitchen: generating bindings ===");
        var proc = ProcessTasks.StartProcess("dotnet", string.Join(" ", genArgs),
            workingDirectory: BindingTestsDir, logOutput: false);
        proc.WaitForExit();
        File.WriteAllText(outputDir / "generator-exit-code", proc.ExitCode.ToString());
        return (proc.ExitCode, proc.Output.Select(o => o.Text).ToList());
    }

    // Compile-checks the generated C# with a hermetic csproj that references only Swift.Runtime +
    // Swift.Bindings.Apple (the SwiftUI bridge stubs) — the same shape as CompileCheck.csproj, but
    // scoped to the kitchen output so a compile error here is unambiguously the kitchen binding.
    // It targets the selected lane's framework: the generator and its report are framework-neutral,
    // so a .NET 11 consumer's compile is the only part of this gate that differs.
    void AssertKitchenCompiles(AbsolutePath outputDir)
    {
        var csprojDir = outputDir / ".compile-check";
        if (Directory.Exists(csprojDir)) csprojDir.DeleteDirectory();
        csprojDir.CreateDirectory();
        var csprojPath = csprojDir / "KitchenCompileCheck.csproj";

        var csproj = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <TargetFramework>{BtFramework}-ios</TargetFramework>
                <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
                <Nullable>enable</Nullable>
                <NoWarn>CS0169;CS0649;CA1418;CA1420</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <AssemblyAttribute Include="System.Runtime.CompilerServices.DisableRuntimeMarshallingAttribute" />
              </ItemGroup>
              <ItemGroup>
                <ProjectReference Include="{SourceDir / "Swift.Runtime" / "src" / "Swift.Runtime.csproj"}" />
                <ProjectReference Include="{SourceDir / "Swift.Bindings.Apple" / "Swift.Bindings.Apple.csproj"}" />
              </ItemGroup>
              <ItemGroup>
                <Compile Include="{outputDir / $"{KitchenModule}.cs"}" />
                <Compile Include="{outputDir / $"{KitchenModule}.Types.*.cs"}" />
                <Compile Include="{outputDir / $"{KitchenModule}.SwiftUIBridge.cs"}"
                         Condition="Exists('{outputDir / $"{KitchenModule}.SwiftUIBridge.cs"}')" />
              </ItemGroup>
            </Project>
            """;
        File.WriteAllText(csprojPath, csproj);

        Log.Information("=== partial-success-kitchen: compile-checking generated C# ===");
        DotNetBuild(s => s
            .SetProjectFile(csprojPath)
            .SetConfiguration("Debug")
            .SetVerbosity(DotNetVerbosity.quiet));
        Log.Information("  generated C# compiled cleanly.");
    }

    // Confirms each positive-control type is DECLARED in the emitted C# — a partial binding that
    // dropped its must-emit surface would be a false "success". Match a real declaration, not a
    // stray reference, by anchoring on `class {Name}` / `struct {Name}`.
    void AssertKitchenPositiveControls(AbsolutePath outputDir)
    {
        var emitted = string.Concat(Directory
            .EnumerateFiles(outputDir, $"{KitchenModule}*.cs", SearchOption.TopDirectoryOnly)
            .Select(File.ReadAllText));

        // Boundary-anchored so one control name being a prefix of another (KitchenOk vs
        // KitchenOkClass) can't make a dropped type pass via a substring hit on its sibling.
        var missing = KitchenPositiveControls
            .Where(t => !System.Text.RegularExpressions.Regex.IsMatch(
                emitted, $@"\b(class|struct)\s+{System.Text.RegularExpressions.Regex.Escape(t)}\b"))
            .ToList();

        if (missing.Count > 0)
            throw new Exception($"--partial-success-kitchen: positive-control type(s) not emitted: {string.Join(", ", missing)}. "
                + "The must-emit surface was lost — this is not a partial success.");
        Log.Information("  positive controls emitted: {Controls}", string.Join(", ", KitchenPositiveControls));
    }

    // An app on the iOS simulator (arm64, Mono) trims by default (SdkOnly), and ILLink analyzes
    // every member it keeps of the runtime, the Apple supplement and the generated binding (all
    // three are trimmable). A trim warning in a kept member, including an
    // UnconditionalSuppressMessage that suppresses nothing (IL2121), reaches the consumer's build as
    // a warning, rolled up per assembly into IL2104, and fails any consumer that treats warnings as
    // errors. Which members a consumer keeps depends on what it calls, so this app roots the three
    // SwiftBindings assemblies whole: every member any consumer could reach is analyzed here, not
    // just the few this app calls. Every app in this repository hides that family (MtouchLink None
    // or NoWarn), so this app is otherwise written the way a consumer writes one: outside the
    // repository, so it inherits no Directory.Build.* file, with no NoWarn and no
    // TreatWarningsAsErrors, and the build's own output is read for IL warnings. It overrides the
    // link mode only on .NET 11, whose simulator default (CoreCLR) does not trim: there it takes
    // SdkOnly, the default of the same runtime on a device.
    void AssertKitchenConsumerTrimClean(AbsolutePath outputDir)
    {
        const string appName = "KitchenTrimConsumer";
        const string rid = "iossimulator-arm64";
        // Named for this checkout too, so runs from two worktrees never share the app.
        var checkoutTag = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(RootDirectory.ToString())))[..8];
        var appDir = (AbsolutePath)Path.Combine(Path.GetTempPath(),
            $"swift-bindings-kitchen-trim-consumer-{BtFramework}-{checkoutTag}");
        if (Directory.Exists(appDir)) appDir.DeleteDirectory();
        appDir.CreateDirectory();
        // The temporary directory sits under the /var -> /private/var link, and NuGet records a
        // project's transitive references relative to the unresolved path, which then miss. Build
        // from the resolved one.
        appDir = (AbsolutePath)ProcessTasks.StartProcess("/bin/pwd", "-P", workingDirectory: appDir, logOutput: false)
            .AssertZeroExitCode().Output.Single().Text.Trim();
        // The binding library is the generated C# the compile check above already built; the app
        // takes it the way a consumer takes its own binding project.
        var bindingProject = outputDir / ".compile-check" / "KitchenCompileCheck.csproj";

        File.WriteAllText(appDir / $"{appName}.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>{BtFramework}-ios</TargetFramework>
                <RuntimeIdentifier>{rid}</RuntimeIdentifier>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <ApplicationId>com.swiftbindings.kitchentrimconsumer</ApplicationId>
                <SupportedOSPlatformVersion>15.0</SupportedOSPlatformVersion>{(RuntimeLane.IsNet11 ? "\n    <MtouchLink>SdkOnly</MtouchLink>" : "")}
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="{bindingProject}" />
                <TrimmerRootAssembly Include="Swift.Runtime" />
                <TrimmerRootAssembly Include="SwiftBindings.Apple" />
                <TrimmerRootAssembly Include="{bindingProject.NameWithoutExtension}" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(appDir / "Program.cs", $$"""
            using Swift.Runtime;

            public static class Program
            {
                public static void Main(string[] args)
                {
                    using var value = new {{KitchenModule}}.KitchenOk(args.Length);
                    using var instance = new {{KitchenModule}}.KitchenOkClass();
                    Console.WriteLine($"{value.X} {instance.GetPing()} {SwiftObjectHelper<{{KitchenModule}}.KitchenOkClass>.GetTypeMetadata().Size}");
                }
            }
            """);

        // The iOS 27 SDK fails the build (MT7199) without a scene manifest. The app is only built,
        // never launched, so it names no scene configuration.
        File.WriteAllText(appDir / "Info.plist", """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>UIApplicationSceneManifest</key>
                <dict>
                    <key>UIApplicationSupportsMultipleScenes</key>
                    <false/>
                </dict>
            </dict>
            </plist>
            """);

        Log.Information("=== partial-success-kitchen: building a default-trimmed consumer app ({Rid} Debug) ===", rid);
        var warnings = BuildKitchenTrimConsumer(appDir, appName, extraArgs: "");

        // Positive control: the runtime was analyzed only if ILLink rewrote it. ILLink also writes
        // an assembly it merely copies (link mode None) into linked/, byte for byte, so the copy
        // there must differ from the runtime the app took: the iOS build of the runtime project
        // (whichever framework's build the app's framework selected). A build that stopped
        // trimming would otherwise pass vacuously.
        var obj = appDir / "obj";
        var runtimeBin = RootDirectory / "src" / "Swift.Runtime" / "src" / "bin" / "Debug";
        var runtimeInputs = Directory.Exists(runtimeBin)
            ? Directory.GetDirectories(runtimeBin, "*-ios")
                .Select(dir => Path.Combine(dir, "Swift.Runtime.dll"))
                .Where(File.Exists)
                .ToList()
            : new List<string>();
        var linked = Directory.Exists(obj)
            ? Directory.GetFiles(obj, "Swift.Runtime.dll", SearchOption.AllDirectories)
                .Where(path => Path.GetFileName(Path.GetDirectoryName(path)) == "linked")
                .ToList()
            : new List<string>();
        if (linked.Count == 0 || runtimeInputs.Count == 0)
            throw new Exception("--partial-success-kitchen: the consumer app's build never ran ILLink on the runtime (no " +
                $"linked/Swift.Runtime.dll under {obj}, or no iOS build of the runtime under {runtimeBin}), so it analyzed nothing.");
        var inputs = runtimeInputs.Select(File.ReadAllBytes).ToList();
        if (linked.Any(path => File.ReadAllBytes(path) is var bytes && inputs.Any(input => bytes.AsSpan().SequenceEqual(input))))
            throw new Exception("--partial-success-kitchen: ILLink copied Swift.Runtime.dll into the consumer app unchanged, so it " +
                $"analyzed nothing. The {rid} Debug build is expected to trim (SdkOnly).");

        if (warnings.Count > 0)
        {
            // A rooted assembly reports each warning itself; any other reports one IL2104 for all
            // of its warnings. Then rebuild from scratch with the per-warning view so the failure
            // names each member.
            var detail = new List<string>();
            if (warnings.Any(line => line.Contains("IL2104", StringComparison.Ordinal)))
            {
                foreach (var dir in new[] { appDir / "bin", obj })
                    if (Directory.Exists(dir)) dir.DeleteDirectory();
                detail = BuildKitchenTrimConsumer(appDir, appName, extraArgs: "-p:TrimmerSingleWarn=false");
            }
            foreach (var line in warnings.Union(detail, StringComparer.Ordinal)) Log.Error("  ✗ {Line}", line);
            throw new Exception($"--partial-success-kitchen: a default-trimmed consumer of the binding gets {warnings.Count} " +
                "trim warning(s) (see log). Fix the member each one names; never NoWarn it in a shipped targets file.");
        }
        Log.Information("  consumer app trimmed with no IL warning ({Count} linked Swift.Runtime.dll).", linked.Count);
        appDir.DeleteDirectory();
    }

    // Builds the consumer app and returns its distinct IL diagnostics (warning or error).
    static List<string> BuildKitchenTrimConsumer(AbsolutePath appDir, string appName, string extraArgs)
    {
        var proc = ProcessTasks.StartProcess("dotnet",
            $"build \"{appDir / $"{appName}.csproj"}\" -c Debug -nologo {extraArgs}",
            workingDirectory: appDir, logOutput: false);
        proc.WaitForExit();
        var output = proc.Output.Select(o => o.Text).ToList();
        if (proc.ExitCode != 0)
        {
            foreach (var line in output) Log.Error("  [consumer] {Line}", line);
            throw new Exception($"--partial-success-kitchen: the consumer app build exited {proc.ExitCode}.");
        }
        return output
            .Select(line => System.Text.RegularExpressions.Regex.Match(line, @"\b(?:warning|error) IL\d{4}:[^\[]*"))
            .Where(m => m.Success)
            .Select(m => m.Value.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    static void LogKitchenReport(KitchenReportProjection report)
    {
        Log.Information("  kitchen skip report: ReviewCount={Review}", report.ReviewCount);
        foreach (var kv in report.ByDisposition.OrderBy(k => k.Key, StringComparer.Ordinal))
            Log.Information("    disposition {Key}: {Count}", kv.Key, kv.Value);
        foreach (var kv in report.ByReason.OrderBy(k => k.Key, StringComparer.Ordinal))
            Log.Information("    reason {Key}: {Count}", kv.Key, kv.Value);
    }
}
