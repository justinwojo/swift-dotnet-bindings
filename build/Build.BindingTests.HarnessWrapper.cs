// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nuke.Common.IO;
using Nuke.Common.Tooling;
using Serilog;

// The harness wrapper (the SwiftBindings library the BindingTests C# binds) compiles the same Swift
// the generator's own wrapper compile does, under another module name, so the generator's library
// cannot stand in for it. It can start sooner, though: the generator logs the start of each of its
// wrapper compiles, and in the common case the sources it compiles then are the ones it ships. So
// the harness compiles a snapshot of them alongside the generator, and when its build step comes it
// keeps that result only if every input it would compile then — post-processed sources, thunk
// assembly, arguments, framework trees, toolchain — hashes to the snapshot's key. Anything else, a
// later recover iteration or a speculative compile that failed, falls back to the ordinary compile.
partial class Build
{
    /// <summary>
    /// One harness wrapper compile, fully determined: what it compiles, from where, with which
    /// arguments, and the <see cref="WrapperBuildKey"/> of all of it (null when an input could not be
    /// read for the key, which only makes the plan ineligible to stand for another). Its sources are
    /// staged in <see cref="PendingDir"/> and installed into <see cref="SourceDir"/> only when it
    /// compiles, so a plan can be made while another plan's compile is reading <see cref="SourceDir"/>.
    /// </summary>
    sealed record HarnessWrapperPlan(
        ApplePlatform Platform,
        AbsolutePath BuildDir,
        IReadOnlyList<string> SwiftNames,
        IReadOnlyList<string> AssemblyNames,
        SwiftCompilerSettings Settings,
        WrapperStripManifest Manifest,
        string? Key)
    {
        public AbsolutePath PendingDir => BuildDir / "pending";
        public AbsolutePath SourceDir => BuildDir / "src";
        public AbsolutePath ThunkObjectDir => BuildDir / "thunks";
        public AbsolutePath ObjectDir => BuildDir / "objects";
        public AbsolutePath Binary => (AbsolutePath)Settings.OutputPath;
    }

    /// <summary>A harness wrapper compile started ahead of its build step, and how it ended.</summary>
    sealed class HarnessWrapperSpeculation
    {
        readonly CancellationTokenSource cancel = new();
        IProcess? process;

        public HarnessWrapperSpeculation(HarnessWrapperSpeculation? previous) => Previous = previous;

        /// <summary>
        /// The speculation this one replaced. This one keeps its compile when it planned the same key
        /// (the generator compiling byte-identical inputs again), and stops it otherwise.
        /// </summary>
        public HarnessWrapperSpeculation? Previous { get; }

        /// <summary>Completes with the plan once its sources are installed (null if it could not plan).</summary>
        public TaskCompletionSource<HarnessWrapperPlan?> Planned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes with the kept-object build when the compile succeeded, null otherwise.</summary>
        public Task<SwiftObjectBuild?> Compiled { get; set; } = Task.FromResult<SwiftObjectBuild?>(null);

        /// <summary>What the compile printed, replayed into the log when its build is kept.</summary>
        public IReadOnlyCollection<Output> CompileOutput { get; set; } = Array.Empty<Output>();

        public CancellationToken Token => cancel.Token;

        public void Attach(IProcess started)
        {
            lock (this)
            {
                process = started;
                if (cancel.IsCancellationRequested)
                    KillQuietly(started);
            }
        }

        /// <summary>
        /// Stops the compile (if any), and the replaced speculation's, and waits for this speculation
        /// to end. Safe to call more than once.
        /// </summary>
        public void Cancel()
        {
            lock (this)
            {
                cancel.Cancel();
                if (process is { } running)
                    KillQuietly(running);
            }
            Planned.TrySetResult(null);
            Previous?.Cancel();
            try { Compiled.Wait(); }
            catch (AggregateException) { }
        }

        // The whole tree: killing only the driver would leave its frontends and linker writing into
        // the directories the build step's own compile reuses.
        static void KillQuietly(IProcess running)
        {
            try
            {
                if (running.HasExited)
                    return;
                using var tree = System.Diagnostics.Process.GetProcessById(running.Id);
                tree.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                                           or System.ComponentModel.Win32Exception or NotSupportedException) { }
        }
    }

    /// <summary>
    /// Where the harness wrapper is compiled: outside the generator's output tree (a speculative
    /// compile runs while the generator still writes and checks that tree) and outside the fixture
    /// cache's tree, at a fixed path, since the compiled library embeds its sources' paths.
    /// </summary>
    AbsolutePath BtHarnessWrapperBuildDir => BindingTestsDir / "output-harness-wrapper";

    readonly object harnessWrapperSpeculationGate = new();
    bool harnessWrapperSpeculationExitHook;
    HarnessWrapperSpeculation? harnessWrapperSpeculation;

    /// <summary>
    /// The generator's log line that opens its compile of <see cref="ModuleName"/>'s wrapper
    /// (<c>SwiftWrapperCompiler</c>): its sources are written and stay put while it compiles.
    /// </summary>
    string GeneratorWrapperCompileStartLine => $"Compiling wrapper into {ModuleName}{WrapperModule}.xcframework (";

    /// <summary>
    /// Returns an output-line observer for the main generator that starts a harness wrapper compile
    /// of <paramref name="outputDir"/> each time the generator starts compiling its own wrapper. It
    /// replaces the earlier one, which it keeps running only when it plans exactly its inputs.
    /// </summary>
    Action<string> SpeculateHarnessWrapperOnGeneratorCompile(ApplePlatform platform, AbsolutePath outputDir)
    {
        var trigger = GeneratorWrapperCompileStartLine;
        return line =>
        {
            if (line.Contains(trigger, StringComparison.Ordinal))
                StartHarnessWrapperSpeculation(platform, outputDir);
        };
    }

    void StartHarnessWrapperSpeculation(ApplePlatform platform, AbsolutePath outputDir)
    {
        lock (harnessWrapperSpeculationGate)
        {
            if (!harnessWrapperSpeculationExitHook)
            {
                // A step that fails before the wrapper build takes the speculation must not leave
                // its compiler running after the build exits.
                AppDomain.CurrentDomain.ProcessExit += (_, _) => CancelHarnessWrapperSpeculation();
                harnessWrapperSpeculationExitHook = true;
            }
            var speculation = new HarnessWrapperSpeculation(harnessWrapperSpeculation);
            // Started before it is published, so whoever replaces or takes it waits for this very task.
            // Never on the generator's output thread: that thread must keep draining its pipe.
            speculation.Compiled = Task.Run(() => Speculate(speculation, platform, outputDir));
            harnessWrapperSpeculation = speculation;
        }
    }

    SwiftObjectBuild? Speculate(HarnessWrapperSpeculation speculation, ApplePlatform platform, AbsolutePath outputDir)
    {
        var previous = speculation.Previous;
        try
        {
            // The replaced speculation is done with the pending directory once it has planned.
            var previousPlan = previous?.Planned.Task.GetAwaiter().GetResult();
            if (speculation.Token.IsCancellationRequested)
                return null;
            var plan = PlanHarnessWrapper(platform, outputDir, $"{platform.Name}-speculative");
            if (plan?.Key is null || speculation.Token.IsCancellationRequested)
            {
                previous?.Cancel();
                speculation.Planned.TrySetResult(null);
                return null;
            }
            if (previous is not null && previousPlan?.Key == plan.Key)
            {
                // The generator compiles byte-identical wrapper inputs again (its verify pass): the
                // compile already running is this one. Cancelling this speculation cancels it too.
                speculation.Planned.TrySetResult(previousPlan);
                var kept = previous.Compiled.GetAwaiter().GetResult();
                speculation.CompileOutput = previous.CompileOutput;
                return speculation.Token.IsCancellationRequested ? null : kept;
            }
            // Other inputs: the replaced compile must be gone before this one reuses its directories.
            previous?.Cancel();
            var (objectBuild, process) = StartHarnessWrapperCompile(plan, logOutput: false, speculation.Token);
            speculation.Attach(process);
            speculation.Planned.TrySetResult(plan);
            process.WaitForExit();
            speculation.CompileOutput = process.Output;
            return process.ExitCode == 0 && !speculation.Token.IsCancellationRequested ? objectBuild : null;
        }
        catch (Exception ex)
        {
            // A speculation only ever saves time; whatever stopped it, the build step compiles.
            Log.Debug("Harness wrapper speculation stopped: {Message}", ex.Message);
            previous?.Cancel();
            speculation.Planned.TrySetResult(null);
            return null;
        }
    }

    /// <summary>Stops a speculative harness wrapper compile, if one is running, and forgets it.</summary>
    void CancelHarnessWrapperSpeculation()
    {
        HarnessWrapperSpeculation? speculation;
        lock (harnessWrapperSpeculationGate)
        {
            speculation = harnessWrapperSpeculation;
            harnessWrapperSpeculation = null;
        }
        speculation?.Cancel();
    }

    /// <summary>
    /// Plans the harness wrapper compile of <paramref name="outputDir"/> for its build step, and
    /// returns the speculative compile's kept objects when that compile had exactly this plan's key
    /// and succeeded (null otherwise, with any speculation stopped). The plan is null when the output
    /// holds no wrapper.
    /// </summary>
    (HarnessWrapperPlan? Plan, SwiftObjectBuild? Speculated) PlanHarnessWrapperBuild(ApplePlatform platform, AbsolutePath outputDir)
    {
        HarnessWrapperSpeculation? speculation;
        lock (harnessWrapperSpeculationGate)
        {
            speculation = harnessWrapperSpeculation;
            harnessWrapperSpeculation = null;
        }

        HarnessWrapperPlan? speculated, plan;
        try
        {
            // The speculation is done with the pending directory once it has planned.
            speculated = speculation?.Planned.Task.GetAwaiter().GetResult();
            plan = PlanHarnessWrapper(platform, outputDir, platform.Name);
        }
        catch
        {
            // Nothing will take the speculation now; stop it before the failure is reported.
            speculation?.Cancel();
            throw;
        }
        if (speculation is null)
            return (plan, null);
        if (plan?.Key is null || speculated is null || speculated.Key != plan.Key)
        {
            if (speculated is not null)
                Log.Information("{Module}: the speculative wrapper compile had other inputs than the final wrapper; compiling.",
                    WrapperModule);
            speculation.Cancel();
            return (plan, null);
        }
        var built = speculation.Compiled.GetAwaiter().GetResult();
        if (built is null)
            Log.Information("{Module}: the speculative wrapper compile of the final inputs did not succeed; compiling.",
                WrapperModule);
        else
        {
            // The log reads as if the build step had compiled it: the compiler's output, then the verdict.
            foreach (var line in speculation.CompileOutput)
                ProcessTasks.DefaultLogger(line.Type, line.Text);
            Log.Information("{Module}: keeping the wrapper compiled alongside the generator (inputs key {Key}).",
                WrapperModule, plan.Key[..16]);
        }
        return (plan, built);
    }

    /// <summary>
    /// Plans the harness wrapper compile of <paramref name="outputDir"/>'s generated wrapper:
    /// post-processes the Swift sources with the generator's own oracle and copies this platform's
    /// thunk assembly into the plan's pending directory, and keys the compile. Null when the output
    /// holds no wrapper.
    /// </summary>
    HarnessWrapperPlan? PlanHarnessWrapper(ApplePlatform platform, AbsolutePath outputDir, string site)
    {
        var swiftFiles = Directory.GetFiles(outputDir, "*.swift")
            .Where(f => !f.EndsWith(".SwiftUIBridge.swift"))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (swiftFiles.Count == 0)
            return null;

        var buildDir = BtHarnessWrapperBuildDir / platform.Name;
        var pending = buildDir / "pending";
        if (Directory.Exists(pending))
            pending.DeleteDirectory();
        pending.CreateDirectory();

        var manifest = RunWrapperPostProcess(swiftFiles, pending, LoadInternalTypeNames(outputDir / "wrapper-context.json"),
            ModuleName, site);
        var swiftNames = Directory.GetFiles(pending, "*.swift").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToList();

        // The native thunk assembly for this platform's CPU, and the wrapper identity's data-only file,
        // which links into every architecture's slice with them.
        var assemblyNames = new List<string>();
        foreach (var asmFile in Directory.GetFiles(outputDir, $"*.{platform.SliceArchitecture}.s")
                     .Concat(Directory.GetFiles(outputDir, "*" + BindingsGeneration.SwiftWrapperIdentityFormat.AssemblyFileSuffix))
                     .Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(asmFile);
            File.Copy(asmFile, pending / name);
            assemblyNames.Add(name);
        }

        var sliceId = platform.SimulatorSliceId;
        var searchDirs = new List<AbsolutePath> { BtXcframeworkDir / sliceId };
        if (Directory.Exists(BtDepXcframeworkDir / sliceId))
            searchDirs.Add(BtDepXcframeworkDir / sliceId);

        var sourceDir = buildDir / "src";
        var thunkDir = buildDir / "thunks";
        var sdkPath = XcRun.GetSdkPath(platform.SimulatorSdkName);
        var settings = new SwiftCompilerSettings()
            .SetEmitLibrary()
            .SetTarget(platform.SimulatorTarget)
            .SetSdk(sdkPath)
            .SetModuleName(WrapperModule)
            .SetStrictConcurrency("minimal")
            .SetInstallName($"@rpath/{WrapperModule}.framework/{WrapperModule}")
            .SetOutputPath(buildDir / $"{WrapperModule}.framework" / WrapperModule)
            .AddSourceFiles(swiftNames.Select(n => (string)(sourceDir / n))
                .Concat(assemblyNames.Select(n => (string)(thunkDir / Path.ChangeExtension(n, ".o")))));
        foreach (var dir in searchDirs)
            settings.AddFrameworkSearchPath(dir + "/");

        // The wrapper `import`s the fixture module, so compiling it re-resolves every framework
        // the fixture's .swiftinterface names. On Mac Catalyst that means the same iOSSupport
        // search paths the fixture compile needed: without them `import StoreKit` picks up the
        // macOS headers, dies on the missing UIKit include, and the wrapper library is silently
        // skipped — which surfaces later as DllNotFoundException on every wrapper P/Invoke
        // rather than as a compile error here. No-op on every other target.
        foreach (var arg in GetCatalystSearchPathArgs(platform.SimulatorTarget, sdkPath))
            settings.AddExtraArgument(arg);

        // The key only decides whether a speculative compile may stand for this one, so an input it
        // cannot read (a file under a search tree the compile never opens, say) leaves the plan
        // without a key, and the build step compiles, rather than failing a build that would pass.
        string? key;
        try
        {
            key = WrapperBuildKey.Compute(
                swiftNames.Select(n => (n, File.ReadAllText(pending / n))).ToList(),
                assemblyNames.Select(n => (n, File.ReadAllBytes(pending / n))).ToList(),
                settings.BuildArguments(),
                searchDirs.Select(d => WithdrawalProvenance.HashTree(d)).ToList(),
                XcRun.FindTool("swiftc") + "\n" + Environment.GetEnvironmentVariable("DEVELOPER_DIR"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug("{Module}: no inputs key for the {Site} wrapper plan ({Message}).", WrapperModule, site, ex.Message);
            key = null;
        }
        return new HarnessWrapperPlan(platform, buildDir, swiftNames, assemblyNames, settings, manifest, key);
    }

    /// <summary>
    /// Installs <paramref name="plan"/>'s pending sources, assembles its thunks and starts its
    /// compile, keeping the objects so the weak-link pass can relink them.
    /// </summary>
    (SwiftObjectBuild ObjectBuild, IProcess Process) StartHarnessWrapperCompile(HarnessWrapperPlan plan, bool logOutput,
        CancellationToken cancellation = default)
    {
        foreach (var dir in new[] { plan.SourceDir, plan.ThunkObjectDir, plan.Binary.Parent })
        {
            if (Directory.Exists(dir))
                dir.DeleteDirectory();
        }
        Directory.Move(plan.PendingDir, plan.SourceDir);
        plan.ThunkObjectDir.CreateDirectory();
        plan.Binary.Parent.CreateDirectory();

        foreach (var name in plan.AssemblyNames)
        {
            cancellation.ThrowIfCancellationRequested();
            XcRunTool($"clang -c \"{plan.SourceDir / name}\" -o \"{plan.ThunkObjectDir / Path.ChangeExtension(name, ".o")}\" -target {plan.Platform.SimulatorTarget}",
                logOutput: logOutput, logInvocation: logOutput);
        }

        cancellation.ThrowIfCancellationRequested();
        var objectBuild = new SwiftObjectBuild(plan.Settings, plan.ObjectDir);
        objectBuild.Prepare();
        var settings = objectBuild.CompileSettings();
        var process = logOutput
            ? SwiftCompiler.Run(settings)
            : ProcessTasks.StartProcess(XcRun.FindTool("swiftc"), settings.BuildArguments(),
                workingDirectory: settings.WorkingDirectory, logOutput: false, logInvocation: false);
        return (objectBuild, process);
    }
}
