// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nuke.Common.IO;
using Nuke.Common.Tooling;
using Nuke.Common.Tools.DotNet;
using Serilog;
using static Nuke.Common.Tools.DotNet.DotNetTasks;

// The direct-mode BindingTests fixture: a small Swift module generated the way a consumer gets
// direct mode from an xcframework — metadata resolved from the device slice, the default simulator
// wrapper architecture, and no --async-library — so the generator compiles no Swift wrapper library
// and every P/Invoke must resolve in the module itself. The main fixture always has a wrapper
// library, so nothing else exercises the bindings this mode emits. Like the ObjC umbrella fixture it
// rides BuildXcframework and RegenerateBindings, is iOS-only, and lands in a sibling output directory
// (output-direct/, which RegenerateBindings' wipe of output/ never touches). Every regeneration
// compiles the binding project the generator emitted for it, as a consumer would build it; the
// RuntimeTestsApp compiles the same sources behind an Exists() gate and runs them. (CompileCheck does
// not take them: its transition gates judge the main fixture's ledgers, which this module is not in.)
partial class Build
{
    const string DirectModeModule = "DirectModeFixture";

    // Outside Sources/SwiftBindingsTestLib so GetMainSourceFiles never sweeps it into the main module.
    AbsolutePath BtDirectModeSourceDir => BindingTestsDir / "Sources" / DirectModeModule;
    AbsolutePath BtDirectModeXcframeworkDir => BtBuildDir / $"{DirectModeModule}.xcframework";
    AbsolutePath BtDirectModeOutputDir => BindingTestsDir / "output-direct";

    static bool DirectModeAppliesTo(ApplePlatform platform) => platform.Name == "ios";

    /// <summary>
    /// Builds DirectModeFixture.xcframework with a simulator and a device slice. Both are always
    /// built: the generator reads the device slice (that is what selects direct mode), and the app
    /// runs against the simulator slice.
    /// </summary>
    void BuildDirectModeXcframework(ApplePlatform platform)
    {
        if (!DirectModeAppliesTo(platform))
            return;

        Log.Information("=== Building {Module} (direct-mode fixture) ===", DirectModeModule);

        var sources = Directory.GetFiles(BtDirectModeSourceDir, "*.swift", SearchOption.AllDirectories).ToList();

        var simFrameworkDir = BtBuildDir / platform.SimulatorSliceId / DirectModeModule / $"{DirectModeModule}.framework";
        CompileModuleSlice(
            DirectModeModule, platform.SimulatorTarget, XcRun.GetSdkPath(platform.SimulatorSdkName),
            platform.SimulatorModuleSuffix, platform.MinOsVersion, platform.SimulatorPlistPlatform,
            simFrameworkDir, sources, frameworkSearchPaths: null);

        var deviceFrameworkDir = BtBuildDir / platform.DeviceSliceId! / DirectModeModule / $"{DirectModeModule}.framework";
        CompileModuleSlice(
            DirectModeModule, platform.DeviceTarget!, XcRun.GetSdkPath(platform.DeviceSdkName!),
            platform.DeviceModuleSuffix!, platform.MinOsVersion, platform.DevicePlistPlatform!,
            deviceFrameworkDir, sources, frameworkSearchPaths: null);

        if (Directory.Exists(BtDirectModeXcframeworkDir))
            BtDirectModeXcframeworkDir.DeleteDirectory();
        XcodeBuild.ExecuteCreateXcframework(new CreateXcframeworkSettings()
            .AddFrameworkPath(simFrameworkDir)
            .AddFrameworkPath(deviceFrameworkDir)
            .SetOutputPath(BtDirectModeXcframeworkDir));
        Log.Information("Direct-mode fixture xcframework: {Dir}", BtDirectModeXcframeworkDir);
    }

    /// <summary>
    /// Generates the direct-mode fixture's bindings into output-direct/. Fail-closed on any non-zero
    /// exit, and on any sign that a wrapper library was planned: the fixture exists to cover the mode
    /// without one, so a generator that quietly switched to wrapper mode would leave it testing nothing.
    /// </summary>
    void RegenerateDirectModeBindings(ApplePlatform platform, bool strict)
    {
        if (!DirectModeAppliesTo(platform))
            return;

        Log.Information("=== Regenerating {Module} bindings (direct mode) ===", DirectModeModule);

        if (Directory.Exists(BtDirectModeOutputDir))
            BtDirectModeOutputDir.DeleteDirectory();
        BtDirectModeOutputDir.CreateDirectory();

        var genArgs = new List<string>
        {
            $"\"{GeneratorDll}\"",
            $"--xcframework \"{BtDirectModeXcframeworkDir}\"",
            $"-o \"{BtDirectModeOutputDir}\"",
            // Device-slice metadata with the default simulator wrapper architecture and no
            // --async-library: the generator compiles no wrapper and binds in direct mode.
            "--platform-target device",
            $"--target-framework {platform.GetTfm(BtFramework)}",
        };
        if (strict)
            genArgs.Add("--strict-inputs");

        // Its C# verify-recover loop builds the emitted project against the in-tree runtime, which the
        // kitchen gates may be building at the same moment; serialize on the shared lock.
        IProcess proc;
        lock (InTreeManagedBuildLock)
        {
            proc = ProcessTasks.StartProcess(
                "dotnet", string.Join(" ", genArgs),
                workingDirectory: BindingTestsDir,
                logOutput: false);
            proc.WaitForExit();
        }

        if (proc.ExitCode != 0)
        {
            foreach (var line in proc.Output)
                Log.Information("[direct-generator] {Text}", line.Text);
            throw new Exception($"Direct-mode fixture generator exited with code {proc.ExitCode}");
        }

        var wrapperLibrary = $"{DirectModeModule}SwiftBindings";
        var emitted = Directory.GetFiles(BtDirectModeOutputDir, $"{DirectModeModule}*.cs");
        if (emitted.Length == 0)
            throw new Exception($"Direct-mode fixture generator emitted no C# into {BtDirectModeOutputDir}");
        if (Directory.Exists(BtDirectModeOutputDir / $"{wrapperLibrary}.xcframework")
            || emitted.Any(file => File.ReadAllText(file).Contains($"\"{wrapperLibrary}\"", StringComparison.Ordinal)))
            throw new Exception(
                $"Direct-mode fixture bound against a wrapper library ({wrapperLibrary}); the generator did not select direct mode.");

        Log.Information("Direct-mode fixture bindings: {Dir} ({Count} C# files)", BtDirectModeOutputDir, emitted.Length);

        // Compile the emitted binding project against the in-tree runtime, as a consumer builds it.
        lock (InTreeManagedBuildLock)
            DotNetBuild(s => s
                .SetProjectFile(BtDirectModeOutputDir / $"{DirectModeModule}.Swift.iOS.csproj")
                .SetProperty("SwiftBindingsRepoRoot", RootDirectory)
                .SetConfiguration("Debug")
                .SetVerbosity(DotNetVerbosity.quiet));
        Log.Information("Direct-mode fixture binding project compiled.");
    }
}
