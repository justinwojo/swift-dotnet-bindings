// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Build.BindingTests.ResilienceKitchen.cs — the durable BindingTests gate for the wrapper
// verify-recover loop. UNLIKE the opt-in --partial-success-kitchen leg, this runs UNCONDITIONALLY
// inside `nuke binding-tests --compile-only`, so CI's fail-closed compile gate exercises the loop
// on every invocation.
//
// The fixture (BindingTests/Sources/ResilienceKitchen/) interleaves STRUCTURALLY HOSTILE members —
// implicitly-unwrapped-optional properties and constrained-extension methods whose synthesized
// witness conformances do not compile — with HEALTHY siblings inside the same types. The
// verify-recover loop must withdraw ONLY the broken accessor/leaf units and keep every healthy sibling
// intact. These are LOOP-CONTAINED families: their roots deliberately stay compiler-owned, so natural
// compile → attribute → withdraw shapes remain exercised (a predictive skip would bypass the loop).
//
// The gate builds the fixture TWICE from one source tree: a HOSTILE slice (with the RESILIENCE_HOSTILE
// Swift define) and a hostile-free CONTROL slice. It then asserts:
//   1. generation of the hostile fixture exits 0 (a module with a broken shape still generates);
//   2. the emitted C# compiles (a real dotnet build);
//   3. every hostile member carries a withdrawal row — Reason=EmitterFault, the withdrawal wording in
//      Details, RecoveryStage=SwiftCompile, CauseOwner=Generator, an accessor-group root cause, and no
//      false cascade parent;
//   4. the healthy siblings survive with names and collision suffixes IDENTICAL to the control run
//      (the withdrawal must not perturb the surviving surface);
//   5. no dangling P/Invoke — the hostile names appear only inside `// Unsupported:` comments, never as
//      a live concrete member/entry point; same-named retained protocol requirements stay valid. The generator log
//      never emitted SWIFTBIND108;
//   6. the positive-control type is emitted (the binding is a genuine PARTIAL success, not a shell);
//   7. the SDK's two-pass shape (render with --skip-wrapper-compilation, then --compile-wrapper-only)
//      withdraws the same Swift-plane members in the render pass and the deferred compile succeeds.
//
// It also encodes the localized-construct RATCHET directly: a library may degrade only via localized
// (leaf/accessor) withdrawals and may never be turned whole-binding-red by a localized construct. So the
// gate asserts the loop ENGAGED and contained the hostile members (SWIFTBIND112 present in the log) and
// NEVER escalated to a module-scoped fail-closed cause (no SWIFTBIND111), and that EVERY recovery-loop
// withdrawal in the report — from ANY of the four planes (Swift-wrapper, C#, typed ABI validation, or
// bounded bisection) — resolved to a localized (leaf-api / accessor-group) scope, never a coarser one. The
// SWIFTBIND112-present check is what
// makes the SWIFTBIND111-absent check non-vacuous: it proves the generator's diagnostic channel is
// captured here, so an escalation genuinely could not slip through unread.
//
// One coarse withdrawal is declared rather than forbidden: KitchenConfiguration refines a protocol of a
// module the generator does not load whose requirement takes a type with no projection, so the generator
// cannot add that requirement to the child and its EveryProtocol conformance is left to the wrapper compile.
// In the hostile slice that conformance fails and the loop withdraws its managed-conformance unit (the
// conformance, its witness-table getters and the C# proxy). The gate asserts exactly that unit and that
// row, and that the control slice binds the same conformance; any other coarse withdrawal still fails.
//
// It is fail-closed on all of the above.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nuke.Common.IO;
using Nuke.Common.Tooling;
using Nuke.Common.Tools.DotNet;
using Serilog;
using static Nuke.Common.Tools.DotNet.DotNetTasks;

partial class Build
{
    const string ResilienceModule = "ResilienceKitchen";
    const string ResilienceWrapperModule = "ResilienceKitchenSwiftBindings";
    const string ResilienceHostileDefine = "RESILIENCE_HOSTILE";

    // The members the emitter binds wrong (IUO-on-generic-class plus constrained-extension
    // generic-instance dispatch); the loop must withdraw exactly
    // these and nothing else. Swift member names — the withdrawal rows and `// Unsupported:` comments
    // key off them, and their C# projection (HostileWidget/HostileSecond) is caught by the same
    // case-insensitive dangling scan.
    static readonly string[] ResilienceHostileMembers =
        { "hostileWidget", "hostileSecond", "bitwiseOnly", "unitOnly" };

    // Members whose emitted C# (not their Swift wrapper) fails to compile, keyed by declaring type and
    // projected C# name. The loop must withdraw each as its own leaf-api unit on the C# plane. A case
    // factory is the shape here: before it owned its own fragment, its compile error landed on the enum's
    // type surface, which the loop cannot withdraw.
    static readonly (string Owner, string Member)[] ResilienceCSharpHostileMembers =
    {
        ("KitchenSignal", "MaybePair"),
    };

    // Fully-bindable type with no hostile members: its presence proves a genuine PARTIAL binding.
    static readonly string[] ResiliencePositiveControls = { "KitchenPlain" };

    // Every healthy sibling that shares a type with a hostile member (KitchenBox / KitchenPair). Each
    // MUST survive the withdrawal and stay bound. Asserting these ABSOLUTELY — not just that the hostile
    // and control surfaces agree — is what stops a shared regression that drops the same siblings from
    // BOTH slices (e.g. "skip every property on a generic class") from passing false-green. These are the
    // PROJECTED C# member names (properties keep their PascalCased Swift name; a nullary value-returning
    // method like describeTag() picks up the noun→Get prefix → GetDescribeTag). Matched with word
    // boundaries so `Count`/`Tag` hit the standalone property, not the substring inside GetPeekCount/
    // GetDescribeTag — each name must be independently present on its concrete owner, not a proxy.
    static readonly (string Owner, string Member)[] ResilienceHealthySiblings =
    {
        ("KitchenBox", "Tag"), ("KitchenBox", "HealthyWidget"), ("KitchenBox", "GetDescribeTag"),
        ("KitchenBox", "Transform"), ("KitchenBox", "Adjust"),
        ("KitchenPair", "First"), ("KitchenPair", "Count"), ("KitchenPair", "GetPeekCount"),
        ("KitchenConstraintBox", "GetControl"),
        ("KitchenSignal", "Level"), ("KitchenSignal", "TryGetLevel"), ("KitchenSignal", "MakeLevel"),
    };

    const string ResilienceBoxFile = ResilienceModule + ".Types.KitchenBox.cs";
    const string ResilienceBoxAccessor = "public global::ResilienceKitchen.KitchenWidget? HostileWidget";
    const string ResilienceBoxDeclaration = "public partial class KitchenBox<TElement> : global::Swift.Runtime.ISwiftObject, global::System.IDisposable, global::Swift.Runtime.IExistentialBoxable";
    const string ResilienceControlBoxDeclaration = "public partial class KitchenBox<TElement> : global::Swift.Runtime.ISwiftObject, global::System.IDisposable, IKitchenValue, global::Swift.Runtime.IExistentialBoxable";
    const string ResilienceBoxHostileSymbol = "KitchenBox_hostileWidget";
    const string ResilienceBoxHostileOrigin = "|KitchenBox|Property|hostileWidget|";

    // The protocol whose managed conformance the hostile slice withdraws (see the fixture header), the
    // proxy the withdrawal takes with it, and the unit the emission report must name.
    const string ResilienceConformanceProtocol = "KitchenConfiguration";
    const string ResilienceConformanceProxy = ResilienceConformanceProtocol + "Proxy";
    const string ResilienceConformanceUnit =
        ResilienceModule + "||Type|" + ResilienceConformanceProtocol + "||None|||!managed-protocol-conformance";

    AbsolutePath ResilienceSourceDir => BindingTestsDir / "Sources" / ResilienceModule;
    AbsolutePath ResilienceScratch => RootDirectory / "artifacts" / "resilience-kitchen";

    // Runs on every --compile-only invocation (see the CompileOnly branch in Build.BindingTests.cs).
    void RunResilienceKitchenGate()
    {
        Log.Information("=================================================");
        Log.Information(" BindingTests — wrapper verify-recover resilience gate");
        Log.Information("=================================================");

        EnsureGeneratorBuilt();

        var scratch = ResilienceScratch;
        if (Directory.Exists(scratch)) scratch.DeleteDirectory();
        scratch.CreateDirectory();

        // Build both slices from the one source tree: HOSTILE (with the define) and CONTROL (without).
        var hostileXcframework = BuildResilienceKitchenXcframework(scratch / "hostile-build", hostile: true);
        var controlXcframework = BuildResilienceKitchenXcframework(scratch / "control-build", hostile: false);

        // Generate both. The hostile run's exit code is the primary product signal.
        var hostileOut = scratch / "hostile-output";
        var controlOut = scratch / "control-output";
        hostileOut.CreateDirectory();
        controlOut.CreateDirectory();

        var (hostileExit, hostileLog) = RunResilienceKitchenGenerator(hostileXcframework, hostileOut);
        if (hostileExit != 0)
        {
            Log.Error("resilience-kitchen: generator exited {ExitCode} (expected 0). A module with a broken shape must "
                + "still generate a clean partial binding via the verify-recover loop.", hostileExit);
            foreach (var line in hostileLog) Log.Error("  [generator] {Line}", line);
            throw new Exception($"resilience-kitchen: hostile generator exit {hostileExit} ≠ 0 (fail-closed).");
        }

        var (controlExit, _) = RunResilienceKitchenGenerator(controlXcframework, controlOut);
        if (controlExit != 0)
            throw new Exception($"resilience-kitchen: control generator exit {controlExit} ≠ 0 — the hostile-free fixture must generate cleanly.");

        // SWIFTBIND108 (dangling wrapper EntryPoint) is a hard integrity failure; exit 0 already implies
        // it did not fire, but assert on the log too so a future demotion can never slip one through.
        if (hostileLog.Any(l => l.Contains("SWIFTBIND108", StringComparison.Ordinal)))
            throw new Exception("resilience-kitchen: generator log contains SWIFTBIND108 (dangling wrapper EntryPoint) — integrity must stay hard.");

        // Ratchet — the loop must have ENGAGED and contained the hostile members: SWIFTBIND112 (the
        // verify-recover leaf/accessor withdrawal signal) must be present. This is also what makes the
        // no-escalation check below non-vacuous — it proves the generator's diagnostic channel is captured
        // in `hostileLog`, so an absence check reads a real, populated stream rather than an empty one.
        if (!hostileLog.Any(l => l.Contains("SWIFTBIND112", StringComparison.Ordinal)))
            throw new Exception("resilience-kitchen: generator log has no SWIFTBIND112 — the verify-recover loop did not "
                + "record a leaf/accessor withdrawal, so this gate is not actually exercising the loop (the hostile members "
                + "must be withdrawn by the loop, not predicted-skipped before emission or silently dropped).");

        // Ratchet — a localized construct must NEVER escalate the whole binding to red: SWIFTBIND111
        // (verify-recover did not converge; the module-scoped fail-closed cause) must be absent. Generator
        // exit 0 already implies non-escalation (SWIFTBIND111 returns false → non-zero exit), but assert the
        // log too so a future refactor that decouples the escalation signal from the exit code can never slip
        // a whole-binding failure past this gate — the same defense-in-depth rationale as the SWIFTBIND108
        // check above.
        if (hostileLog.Any(l => l.Contains("SWIFTBIND111", StringComparison.Ordinal)))
            throw new Exception("resilience-kitchen: generator log contains SWIFTBIND111 (verify-recover did not converge) — "
                + "a localized hostile member escalated to a module-scoped fail-closed cause. The ratchet forbids a localized "
                + "construct turning the whole binding red; it must be contained at leaf/accessor scope.");

        // (2) The emitted C# of the hostile fixture must compile.
        AssertResilienceKitchenCompiles(hostileOut);

        // (3) Every hostile member carries a correct withdrawal row.
        AssertResilienceWithdrawalRows(hostileOut / "binding-report.json");

        // (3b) Ratchet — EVERY verify-recover withdrawal in the report (Swift-wrapper plane OR C# plane)
        //      must resolve to a localized (leaf-api / accessor-group) scope, never a coarser one.
        AssertResilienceWithdrawalsAllLocalized(hostileOut / "binding-report.json");

        // A lost concrete witness must remove its managed conformance without shrinking the
        // independent protocol's complete reverse capability or another protocol's shared carrier.
        AssertResilienceProtocolClosure(hostileOut, controlOut);

        // A conformance whose parent lives in an unloaded module binds when it compiles (control) and is
        // withdrawn as its own managed-conformance unit, with an attributable row, when it does not.
        AssertResilienceConformanceWithdrawal(hostileOut, controlOut);

        // (4) Healthy siblings survive with names + collision suffixes identical to the control run.
        AssertResilienceHealthySiblingsStable(hostileOut, controlOut);

        // (5) No dangling P/Invoke: hostile names appear only in `// Unsupported:` comments, and the
        //     final wrapper carries no hostile symbol.
        AssertResilienceNoDanglingWrapper(hostileOut, controlOut);

        // (6) The positive control is emitted — the binding is a genuine partial success.
        AssertResiliencePositiveControls(hostileOut);

        // (7) The same hostile slice through the SDK's two-pass shape.
        AssertResilienceSdkTwoPassRecovers(hostileXcframework, scratch / "hostile-sdk-output");

        Log.Information("resilience-kitchen PASSED — generator exit 0, C# compiles, {Count} hostile member(s) withdrawn "
            + "(EmitterFault/SwiftCompile), healthy siblings stable, no dangling wrapper.", ResilienceHostileMembers.Length);
    }

    // The SDK builds a package in two passes: `_GenerateSwiftBindings` renders the binding with
    // `--sdk-mode --skip-wrapper-compilation`, and `_CompileSwiftWrapper` compiles the wrapper later with
    // `--compile-wrapper-only`. The render pass once had no verify-recover loop, so one member whose
    // wrapper did not compile failed the later compile and the whole package with it (SWIFTBIND051).
    // This leg runs both passes on the hostile slice and requires: the render pass withdraws each
    // Swift-plane hostile member with its row (SWIFTBIND112, no SWIFTBIND111), leaves none of its probe
    // compile's products in the SDK's intermediate directory, and the deferred compile then succeeds.
    // The C# plane stays off in this pass (the consuming project compiles the C#), so the C#-plane
    // hostile member is not asserted here.
    void AssertResilienceSdkTwoPassRecovers(AbsolutePath xcframework, AbsolutePath outputDir)
    {
        if (Directory.Exists(outputDir)) outputDir.DeleteDirectory();
        outputDir.CreateDirectory();

        var (renderExit, renderLog) = RunGeneratorProcess(new[]
        {
            $"\"{GeneratorDll}\"", $"--xcframework \"{xcframework}\"", $"-o \"{outputDir}\"",
            "--platform ios", "--wrapper-architectures all", "--sdk-mode", "--skip-wrapper-compilation",
        });
        if (renderExit != 0)
        {
            foreach (var line in renderLog) Log.Error("  [generator] {Line}", line);
            throw new Exception($"resilience-kitchen (SDK): render pass exit {renderExit} ≠ 0 — one broken member sank the package.");
        }
        if (!renderLog.Any(l => l.Contains("SWIFTBIND112", StringComparison.Ordinal)))
            throw new Exception("resilience-kitchen (SDK): render pass log has no SWIFTBIND112 — the SDK render pass did not run verify-recover.");
        if (renderLog.Any(l => l.Contains("SWIFTBIND111", StringComparison.Ordinal)))
            throw new Exception("resilience-kitchen (SDK): render pass log contains SWIFTBIND111 — a localized member escalated to a module failure.");

        AssertResilienceWithdrawalRows(outputDir / "binding-report.json", includeCSharpPlane: false);

        // The probe compiles in a scratch directory. A wrapper product here would make the deferred
        // compile's skip and fingerprint logic, or the consumer metadata, see a wrapper this pass did not ship.
        var leaked = new[] { $"{ResilienceWrapperModule}.xcframework", ".wrapper-build" }
            .Where(name => Directory.Exists(outputDir / name)).ToList();
        if (leaked.Count > 0)
            throw new Exception($"resilience-kitchen (SDK): the render pass left wrapper build products in its output: {string.Join(", ", leaked)}.");

        var (compileExit, compileLog) = RunGeneratorProcess(new[]
        {
            $"\"{GeneratorDll}\"", "--compile-wrapper-only", $"--xcframework \"{xcframework}\"", $"-o \"{outputDir}\"",
            "--platform ios", "--wrapper-architectures all",
        });
        if (compileExit != 0 || !Directory.Exists(outputDir / $"{ResilienceWrapperModule}.xcframework"))
        {
            foreach (var line in compileLog) Log.Error("  [compile-wrapper-only] {Line}", line);
            throw new Exception($"resilience-kitchen (SDK): the deferred wrapper compile failed (exit {compileExit}) on the settled source.");
        }

        Log.Information("  ✓ SDK two-pass: render pass withdrew the hostile members, deferred wrapper compile succeeded");
    }

    (int ExitCode, IReadOnlyList<string> Log) RunGeneratorProcess(IEnumerable<string> args)
    {
        // Both kitchens run their generators through here: the generator's C# verify-recover loop
        // builds against the in-tree runtime project.
        lock (InTreeManagedBuildLock)
        {
            var proc = ProcessTasks.StartProcess("dotnet", string.Join(" ", args),
                workingDirectory: BindingTestsDir, logOutput: false);
            proc.WaitForExit();
            return (proc.ExitCode, proc.Output.Select(o => o.Text).ToList());
        }
    }

    // Builds a single simulator-slice xcframework from the fixture source, optionally with the
    // RESILIENCE_HOSTILE define (which conditionally compiles the hostile IUO members). Reuses the
    // shared CompileModuleSlice recipe so the generator sees exactly the artifact shape it consumes
    // for the main test lib.
    AbsolutePath BuildResilienceKitchenXcframework(AbsolutePath buildRoot, bool hostile)
    {
        if (Directory.Exists(buildRoot)) buildRoot.DeleteDirectory();
        buildRoot.CreateDirectory();

        var ios = ApplePlatform.IOS;
        var sdkPath = XcRun.GetSdkPath(ios.SimulatorSdkName);
        var simBuildDir = buildRoot / ios.SimulatorSliceId;
        var frameworkDir = simBuildDir / $"{ResilienceModule}.framework";

        var sources = Directory.GetFiles(ResilienceSourceDir, "*.swift", SearchOption.AllDirectories).ToList();
        if (sources.Count == 0)
            throw new Exception($"resilience-kitchen: no Swift sources found under {ResilienceSourceDir}.");

        Log.Information("=== resilience-kitchen: building {Module} simulator slice ({Variant}) ===",
            ResilienceModule, hostile ? "hostile" : "control");
        CompileModuleSlice(
            ResilienceModule, ios.SimulatorTarget, sdkPath,
            ios.SimulatorModuleSuffix, ios.MinOsVersion, ios.SimulatorPlistPlatform,
            frameworkDir, sources, frameworkSearchPaths: new[] { simBuildDir.ToString() },
            swiftDefines: hostile ? new[] { ResilienceHostileDefine } : null);

        var xcframeworkPath = buildRoot / $"{ResilienceModule}.xcframework";
        if (Directory.Exists(xcframeworkPath)) xcframeworkPath.DeleteDirectory();
        XcodeBuild.ExecuteCreateXcframework(new CreateXcframeworkSettings()
            .AddFrameworkPath(frameworkDir)
            .SetOutputPath(xcframeworkPath));

        return xcframeworkPath;
    }

    (int ExitCode, IReadOnlyList<string> Log) RunResilienceKitchenGenerator(AbsolutePath xcframework, AbsolutePath outputDir)
    {
        var genArgs = new List<string>
        {
            $"\"{GeneratorDll}\"",
            $"--xcframework \"{xcframework}\"",
            $"-o \"{outputDir}\"",
            $"--async-library {ResilienceWrapperModule}",
            // The lane's framework, like the main regeneration: the verify-recover loop builds the
            // emitted csproj, and that build must be the one the compile check below repeats.
            $"--target-framework {ApplePlatform.IOS.GetTfm(BtFramework)}",
        };

        return RunGeneratorProcess(genArgs);
    }

    // Compile-checks the generated C# with a hermetic csproj referencing only Swift.Runtime +
    // Swift.Bindings.Apple — the same shape as the partial-success-kitchen gate, scoped to this output.
    void AssertResilienceKitchenCompiles(AbsolutePath outputDir)
    {
        var csprojDir = outputDir / ".compile-check";
        if (Directory.Exists(csprojDir)) csprojDir.DeleteDirectory();
        csprojDir.CreateDirectory();
        var csprojPath = csprojDir / "ResilienceCompileCheck.csproj";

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
                <Compile Include="{outputDir / $"{ResilienceModule}.cs"}" />
                <Compile Include="{outputDir / $"{ResilienceModule}.Types.*.cs"}" />
              </ItemGroup>
            </Project>
            """;
        File.WriteAllText(csprojPath, csproj);

        Log.Information("=== resilience-kitchen: compile-checking generated C# ===");
        lock (InTreeManagedBuildLock)
            DotNetBuild(s => s
                .SetProjectFile(csprojPath)
                .SetConfiguration("Debug")
                .SetVerbosity(DotNetVerbosity.quiet));
        Log.Information("  generated C# compiled cleanly.");
    }

    // (3) Each hostile member must carry a wrapper-withdrawal row with the right attribution.
    void AssertResilienceWithdrawalRows(AbsolutePath reportPath, bool includeCSharpPlane = true)
    {
        if (!File.Exists(reportPath))
            throw new Exception($"resilience-kitchen: binding-report.json missing at {reportPath}.");

        using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
        var root = doc.RootElement;
        if (!root.TryGetProperty("SkippedItems", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new Exception("resilience-kitchen: binding-report.json has no SkippedItems array — the loop produced no withdrawal rows.");

        foreach (var member in ResilienceHostileMembers)
        {
            var declaringType = member switch
            {
                "hostileWidget" => "KitchenBox",
                "hostileSecond" => "KitchenPair",
                _ => "KitchenConstraintBox",
            };
            var row = items.EnumerateArray().FirstOrDefault(it =>
                it.TryGetProperty("Name", out var n) && n.GetString() == member &&
                it.TryGetProperty("ContainingType", out var t) && t.GetString() == $"{ResilienceModule}.{declaringType}");
            if (row.ValueKind != JsonValueKind.Object)
                throw new Exception($"resilience-kitchen: no SkippedItems row for hostile member '{member}' — it must be withdrawn, not silently dropped or (worse) emitted.");

            string Str(string prop) => row.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

            var reason = Str("Reason");
            if (reason != "EmitterFault")
                throw new Exception($"resilience-kitchen: hostile member '{member}' Reason='{reason}' (expected EmitterFault). The withdrawal must be attributed to the emitter.");

            var details = Str("Details");
            if (!details.Contains("Withdrawn by wrapper verify-recover", StringComparison.Ordinal))
                throw new Exception($"resilience-kitchen: hostile member '{member}' Details missing the withdrawal wording — got: {details}");

            var stage = Str("RecoveryStage");
            if (stage != "SwiftCompile")
                throw new Exception($"resilience-kitchen: hostile member '{member}' RecoveryStage='{stage}' (expected SwiftCompile — the wrapper failed to compile).");

            var owner = Str("CauseOwner");
            if (owner != "Generator")
                throw new Exception($"resilience-kitchen: hostile member '{member}' CauseOwner='{owner}' (expected Generator).");

            var rootCauseId = Str("RootCauseId");
            var expectedScope = member is "hostileWidget" or "hostileSecond" ? "!accessor-group" : "!leaf-api";
            if (!rootCauseId.EndsWith(expectedScope, StringComparison.Ordinal))
                throw new Exception($"resilience-kitchen: hostile member '{member}' RootCauseId='{rootCauseId}' "
                    + $"(expected an '{expectedScope}' root — the compiler diagnostic must be attributed to the narrow owning unit).");

            // These withdrawals are their OWN root cause, not cascade victims of another unit.
            if (row.TryGetProperty("CascadeFrom", out var cascade) && cascade.ValueKind != JsonValueKind.Null)
                throw new Exception($"resilience-kitchen: hostile member '{member}' has a non-null CascadeFrom='{cascade}' — it is a root withdrawal, not a cascade.");

            Log.Information("  ✓ withdrawal row: {Member} — {Reason}/{Stage}, root {Root}", member, reason, stage, rootCauseId);
        }

        foreach (var (owner, member) in includeCSharpPlane ? ResilienceCSharpHostileMembers : [])
        {
            var row = items.EnumerateArray().FirstOrDefault(it =>
                it.TryGetProperty("Name", out var n) && n.GetString() == member &&
                it.TryGetProperty("ContainingType", out var t) && t.GetString() == $"{ResilienceModule}.{owner}");
            if (row.ValueKind != JsonValueKind.Object)
                throw new Exception($"resilience-kitchen: no SkippedItems row for C#-plane hostile member '{owner}.{member}' — it must be withdrawn, not silently dropped or emitted.");

            string Str(string prop) => row.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            if (Str("Reason") != "EmitterFault")
                throw new Exception($"resilience-kitchen: C#-plane hostile member '{owner}.{member}' Reason='{Str("Reason")}' (expected EmitterFault).");
            if (!Str("Details").Contains("Withdrawn by C# verify-recover", StringComparison.Ordinal))
                throw new Exception($"resilience-kitchen: C#-plane hostile member '{owner}.{member}' Details missing the C# withdrawal wording — got: {Str("Details")}");
            if (Str("RecoveryStage") != "CSharpCompile")
                throw new Exception($"resilience-kitchen: C#-plane hostile member '{owner}.{member}' RecoveryStage='{Str("RecoveryStage")}' (expected CSharpCompile).");
            if (Str("CauseOwner") != "Generator")
                throw new Exception($"resilience-kitchen: C#-plane hostile member '{owner}.{member}' CauseOwner='{Str("CauseOwner")}' (expected Generator).");
            var rootCauseId = Str("RootCauseId");
            if (!rootCauseId.EndsWith($"|{owner}|Method|{member}||None|||!leaf-api", StringComparison.Ordinal))
                throw new Exception($"resilience-kitchen: C#-plane hostile member '{owner}.{member}' RootCauseId='{rootCauseId}' "
                    + "(expected the member's own '!leaf-api' unit — not the enclosing type's surface).");
            if (row.TryGetProperty("CascadeFrom", out var cascade) && cascade.ValueKind != JsonValueKind.Null)
                throw new Exception($"resilience-kitchen: C#-plane hostile member '{owner}.{member}' has a non-null CascadeFrom='{cascade}'.");

            Log.Information("  ✓ withdrawal row: {Owner}.{Member} — EmitterFault/CSharpCompile, root {Root}", owner, member, rootCauseId);
        }
    }

    // Localized (recoverable) recovery-scope tokens: the RootCauseId of any verify-recover withdrawal ends
    // in `!<scope-token>`; only these two are the leaf-grained scopes the loop actuates. A withdrawal that
    // resolved to any coarser scope (conformance-edge, shared-helper-bundle, type-surface, module, …) would
    // be a degradation the loop must NOT have performed at this scope — the ratchet forbids it.
    static readonly string[] ResilienceLocalizedScopeSuffixes = { "!leaf-api", "!accessor-group" };

    // The Details wordings the verify-recover loop stamps on a withdrawal row — one per recovery plane: the
    // Swift-wrapper compile, the C# compile, typed ABI plan-vs-descriptor validation, and bounded-bisection
    // isolation. A row is a recovery-loop withdrawal iff its Details carry one of these. Matching only the
    // bare "verify-recover" substring would recognize the wrapper and C# planes but MISS the ABI and
    // bisection planes (whose wordings don't contain that word), letting a future coarse-scoped withdrawal on
    // either of those planes slip past the scope invariant below — so the invariant spans all four wordings.
    static readonly string[] ResilienceWithdrawalDetailsMarkers =
    {
        "Withdrawn by wrapper verify-recover",
        "Withdrawn by C# verify-recover",
        "Withdrawn by ABI validation",
        "Isolated by bounded bisection",
    };

    // (3b) Ratchet at the binding level: EVERY recovery-loop withdrawal in the report must be localized.
    //      Assertion (3) checks the two NAMED hostile members; this asserts the GENERAL invariant over the
    //      whole report — that the binding degraded ONLY through localized (leaf/accessor) withdrawals and
    //      that at least one such withdrawal exists. It spans all four withdrawal channels — the Swift-wrapper
    //      loop, the wave-2 C# plane, typed ABI plan-vs-descriptor validation, and bounded-bisection isolation
    //      (see ResilienceWithdrawalDetailsMarkers) — so a future regression where ANY channel emits a COARSER
    //      withdrawal (escalating past leaf/accessor scope) is caught here rather than shipping a wrongly-scoped drop.
    void AssertResilienceWithdrawalsAllLocalized(AbsolutePath reportPath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
        var root = doc.RootElement;
        if (!root.TryGetProperty("SkippedItems", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new Exception("resilience-kitchen: binding-report.json has no SkippedItems array — cannot verify withdrawal scopes.");

        int recoveryWithdrawalRows = 0;
        foreach (var row in items.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            string Str(string prop) => row.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

            // A recovery-loop withdrawal is an EmitterFault row whose Details carry one of the loop's four
            // withdrawal wordings (wrapper compile / C# compile / ABI validation / bounded bisection). Non-loop
            // skips (unsupported signatures, by-design suppressions) are out of scope for this scope-invariant.
            if (Str("Reason") != "EmitterFault") continue;
            if (!ResilienceWithdrawalDetailsMarkers.Any(m => Str("Details").Contains(m, StringComparison.Ordinal))) continue;

            recoveryWithdrawalRows++;
            var name = Str("Name");
            var rootCauseId = Str("RootCauseId");
            // The declared conformance withdrawal: its row names the proxy it removed, and its root
            // must be that conformance's managed-conformance unit, the one the withdrawal evidence
            // records (AssertResilienceConformanceWithdrawal). Nothing else may be coarser than a leaf.
            if (IsResilienceConformanceWithdrawalRow(name, Str("ContainingType"), Str("Details")))
            {
                if (!rootCauseId.EndsWith("!managed-protocol-conformance", StringComparison.Ordinal))
                    throw new Exception($"resilience-kitchen: the conformance withdrawal row '{name}' names root "
                        + $"'{rootCauseId}', not its protocol's managed-conformance unit, so it cannot be joined to "
                        + "the withdrawal evidence.");
                continue;
            }
            if (!ResilienceLocalizedScopeSuffixes.Any(s => rootCauseId.EndsWith(s, StringComparison.Ordinal)))
                throw new Exception($"resilience-kitchen: recovery-loop withdrawal '{name}' resolved to a NON-localized scope "
                    + $"(RootCauseId='{rootCauseId}'; expected a '!leaf-api' or '!accessor-group' root). The ratchet requires "
                    + "every degradation to be a localized leaf/accessor withdrawal — a coarser withdrawal means the loop "
                    + "dropped more than a single member/accessor to keep the binding compiling.");
        }

        if (recoveryWithdrawalRows == 0)
            throw new Exception("resilience-kitchen: no recovery-loop withdrawal rows found in the report — the scope invariant "
                + "asserted nothing (the loop must have withdrawn the hostile members).");

        Log.Information("  ✓ all {Count} recovery-loop withdrawal(s) resolved to a localized (leaf/accessor) scope.", recoveryWithdrawalRows);
    }

    // (4) The healthy surviving surface must be byte-for-byte the same set of public declarations as a
    //     hostile-free control run — proving the withdrawal perturbs neither names nor collision suffixes.
    void AssertResilienceHealthySiblingsStable(AbsolutePath hostileOut, AbsolutePath controlOut)
    {
        var hostilePublic = CollectPublicMemberLines(hostileOut);
        var controlPublic = CollectPublicMemberLines(controlOut);

        var onlyInControl = controlPublic.Except(hostilePublic)
            .OrderBy(s => s.File, StringComparer.Ordinal).ThenBy(s => s.Declaration, StringComparer.Ordinal).ToList();
        var onlyInHostile = hostilePublic.Except(controlPublic)
            .OrderBy(s => s.File, StringComparer.Ordinal).ThenBy(s => s.Declaration, StringComparer.Ordinal).ToList();

        if (onlyInControl.Count > 0 || onlyInHostile.Count > 0)
        {
            foreach (var l in onlyInControl) Log.Error("  ✗ healthy surface LOST in hostile run: {Line}", l);
            foreach (var l in onlyInHostile) Log.Error("  ✗ surface ADDED only in hostile run: {Line}", l);
            throw new Exception($"resilience-kitchen: the emitted public surface differs between the hostile and control runs "
                + $"({onlyInControl.Count} lost, {onlyInHostile.Count} added). Withdrawal must not perturb healthy siblings' "
                + "names or collision suffixes (and must not leave a dangling member).");
        }

        // ABSOLUTE positive control: relative equality above only proves the two slices AGREE. Assert each
        // named healthy sibling is genuinely PRESENT as a public member in BOTH — otherwise a shared
        // regression that drops the same siblings from both surfaces would leave the sets equal and slip
        // through green.
        foreach (var (label, surface) in new[] { ("hostile", hostilePublic), ("control", controlPublic) })
        {
            var absent = ResilienceHealthySiblings
                .Where(sibling => !surface.Any(line =>
                    line.File == $"{ResilienceModule}.Types.{sibling.Owner}.cs" &&
                    System.Text.RegularExpressions.Regex.IsMatch(line.Declaration,
                        $@"\b{System.Text.RegularExpressions.Regex.Escape(sibling.Member)}(?:\s*\(|\s*$|\s*=>)")))
                .Select(sibling => $"{sibling.Owner}.{sibling.Member}")
                .ToList();
            if (absent.Count > 0)
                throw new Exception($"resilience-kitchen: the {label} surface is missing healthy sibling(s) "
                    + $"[{string.Join(", ", absent)}] that must survive the withdrawal — a regression dropped a member "
                    + "the loop was supposed to keep. Relative hostile≡control equality alone would not have caught this.");
        }

        Log.Information("  ✓ healthy siblings stable: {Count} public declaration(s) identical to the control run; "
            + "all {Named} named siblings present in both slices.", hostilePublic.Count, ResilienceHealthySiblings.Length);
    }

    static string NormalizeResilienceDeclaration(string line)
        => System.Text.RegularExpressions.Regex.Replace(line.Trim(), @"\s+", " ");

    // Normalized set of every emitted `public` declaration across the module's generated C#. Nested
    // P/Invoke declarations are `internal static partial`, so they are naturally excluded.
    static HashSet<(string File, string Declaration)> CollectPublicMemberLines(AbsolutePath outputDir)
    {
        var lines = new HashSet<(string File, string Declaration)>();
        foreach (var file in Directory.EnumerateFiles(outputDir, $"{ResilienceModule}*.cs", SearchOption.TopDirectoryOnly))
        {
            // The conformance proxy exists only in the control; AssertResilienceConformanceWithdrawal
            // proves its presence there and its absence in the hostile run.
            foreach (var raw in WithoutResilienceConformanceProxy(File.ReadLines(file)))
            {
                var trimmed = raw.Trim();
                if (!trimmed.StartsWith("public ", StringComparison.Ordinal)) continue;
                // Collapse interior whitespace so cosmetic spacing can't spoof a diff.
                var normalized = NormalizeResilienceDeclaration(trimmed);
                // The closure assertion independently proves these two deliberate differences:
                // only the control retains the concrete accessor and its IKitchenValue conformance.
                // Keep the original whole-surface equality check for every other declaration.
                if (Path.GetFileName(file) == ResilienceBoxFile)
                {
                    if (normalized == ResilienceBoxAccessor)
                        continue;
                    if (normalized == ResilienceControlBoxDeclaration)
                        normalized = ResilienceBoxDeclaration;
                }
                // Keep the declaring file in the key: an identically named protocol/proxy member
                // or member on another type must not cover the loss of a concrete sibling.
                lines.Add((Path.GetFileName(file), normalized));
            }
        }
        return lines;
    }

    // (5) No dangling concrete wrapper; same-named independent protocol requirements remain valid.
    void AssertResilienceNoDanglingWrapper(AbsolutePath outputDir, AbsolutePath controlOut)
    {
        // These are the owner spellings used by the negative scans below. Require their actual
        // source/managed producer forms in the control so a renamed marker cannot turn the scan
        // into an always-green assertion while same-named protocol members remain legitimate.
        var controlBox = File.ReadAllLines(controlOut / ResilienceBoxFile).Select(line => line.TrimStart()).ToArray();
        var controlSwift = File.ReadAllLines(controlOut / $"{ResilienceModule}.Wrapper.swift").Select(line => line.TrimStart()).ToArray();
        foreach (var accessor in new[] { "Get", "Set" })
        {
            var symbol = $"SBW_{accessor}_{ResilienceModule}_{ResilienceBoxHostileSymbol}";
            if (!controlBox.Any(line => line.StartsWith("[global::System.Runtime.InteropServices.LibraryImport(", StringComparison.Ordinal) &&
                    line.Contains($"EntryPoint = \"{symbol}\"", StringComparison.Ordinal)) ||
                !controlSwift.Contains($"@_cdecl(\"{symbol}\")", StringComparer.Ordinal))
                throw new Exception($"resilience-kitchen: control is missing the concrete {accessor} owner marker '{symbol}' — dangling scan would be unqualified.");
        }
        if (!controlSwift.Any(line => line.StartsWith($"// SBW-ORIGIN: {ResilienceModule}{ResilienceBoxHostileOrigin}", StringComparison.Ordinal)))
            throw new Exception("resilience-kitchen: control is missing the concrete property origin marker — dangling scan would be unqualified.");

        foreach (var file in Directory.EnumerateFiles(outputDir, $"{ResilienceModule}*.cs", SearchOption.TopDirectoryOnly))
        {
            foreach (var raw in File.ReadLines(file))
            {
                foreach (var member in ResilienceHostileMembers)
                {
                    if (raw.IndexOf(member, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (raw.TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
                    // KitchenValue's public requirement and reverse callback remain valid. The
                    // withdrawn owner is KitchenBox, not every occurrence of the same member name.
                    if (member == "hostileWidget" &&
                        Path.GetFileName(file) != ResilienceBoxFile &&
                        !raw.Contains(ResilienceBoxHostileSymbol, StringComparison.OrdinalIgnoreCase))
                        continue;
                    throw new Exception($"resilience-kitchen: dangling reference to withdrawn member '{member}' in a live "
                        + $"(non-comment) line of {Path.GetFileName(file)}:\n    {raw.Trim()}");
                }
            }
        }

        // A withdrawn C#-plane member must leave no live declaration or P/Invoke behind. Its case tag
        // (`CaseTag.MaybePair`) is the enum's discriminator, not the member, so the scan looks for the
        // member's own declaration and its P/Invoke import.
        foreach (var (owner, member) in ResilienceCSharpHostileMembers)
        {
            var ownerFile = outputDir / $"{ResilienceModule}.Types.{owner}.cs";
            if (!File.Exists(ownerFile))
                throw new Exception($"resilience-kitchen: '{ownerFile.Name}' is missing — the withdrawal took out the whole type, not one member.");
            foreach (var raw in File.ReadLines(ownerFile))
            {
                if (raw.TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
                if (System.Text.RegularExpressions.Regex.IsMatch(raw, $@"\b{owner}\s+{member}\s*\(") ||
                    raw.Contains($"PInvoke_{member}(", StringComparison.Ordinal))
                    throw new Exception($"resilience-kitchen: dangling live reference to withdrawn C#-plane member '{owner}.{member}' in {ownerFile.Name}:\n    {raw.Trim()}");
            }
        }

        // The healthy siblings emit `@_cdecl` wrappers, so this file MUST exist — treat its absence as a
        // hard failure rather than skipping the leak scan (a fail-open `if (File.Exists)` would let a
        // vanished wrapper pass this claim silently).
        var wrapper = outputDir / $"{ResilienceModule}.Wrapper.swift";
        if (!File.Exists(wrapper))
            throw new Exception($"resilience-kitchen: expected wrapper Swift '{wrapper.Name}' is missing — the healthy "
                + "siblings' @_cdecl wrappers must be re-emitted after the withdrawal.");
        var wrapperText = File.ReadAllText(wrapper);
        var leaked = ResilienceHostileMembers.Where(m => m == "hostileWidget"
            ? wrapperText.Contains(ResilienceBoxHostileSymbol, StringComparison.Ordinal) ||
              wrapperText.Contains(ResilienceBoxHostileOrigin, StringComparison.Ordinal)
            : wrapperText.Contains(m, StringComparison.Ordinal)).ToList();
        // A withdrawn case factory's @_cdecl wrapper shares its leaf, so it must leave with it.
        leaked.AddRange(ResilienceCSharpHostileMembers
            .Select(h => $"SBW_{ResilienceModule}_{h.Owner}_{char.ToLowerInvariant(h.Member[0])}{h.Member[1..]}_")
            .Where(symbol => wrapperText.Contains(symbol, StringComparison.Ordinal)));
        if (leaked.Count > 0)
            throw new Exception($"resilience-kitchen: the final wrapper still carries withdrawn symbol(s): {string.Join(", ", leaked)}. "
                + "The verify-recover loop must re-emit the wrapper without the withdrawn units.");
        Log.Information("  ✓ no dangling wrapper: withdrawn concrete members have no live accessor/entry point; retained protocol requirements remain valid.");
    }

    // Artifact gate only: actual native reverse calls, retained existential use, nil/some callbacks,
    // insertion order and repeat generation require a separate native consumer qualification.
    void AssertResilienceProtocolClosure(AbsolutePath hostileOut, AbsolutePath controlOut)
    {
        var expected = new Dictionary<string, string[]>
        {
            ["KitchenValue"] = new[] { "func_hostileWidget_get", "func_hostileWidget_set", "func_transform_0", "func_adjust_1" },
            ["KitchenEcho"] = new[] { "func_echo_0" },
        };
        foreach (var (label, directory, hostile) in new[] { ("hostile", hostileOut, true), ("control", controlOut, false) })
        {
            var boxLines = File.ReadLines(directory / ResilienceBoxFile)
                .Select(NormalizeResilienceDeclaration).ToArray();
            var expectedDeclaration = hostile ? ResilienceBoxDeclaration : ResilienceControlBoxDeclaration;
            if (boxLines.Count(line => line.StartsWith("public partial class KitchenBox<", StringComparison.Ordinal)) != 1 ||
                !boxLines.Contains(expectedDeclaration, StringComparer.Ordinal))
                throw new Exception($"resilience-kitchen: {label} concrete conformance declaration does not match witness availability.");
            if (boxLines.Count(line => line == ResilienceBoxAccessor) != (hostile ? 0 : 1))
                throw new Exception($"resilience-kitchen: {label} exact concrete accessor does not match the expected withdrawal.");

            using var report = JsonDocument.Parse(File.ReadAllText(directory / "binding-report.json"));
            var losses = report.RootElement.GetProperty("SkippedItems").EnumerateArray().Where(row =>
                row.GetProperty("Reason").GetString() == "ConformanceNotFullyImplementable" &&
                row.GetProperty("ContainingType").GetString() == $"{ResilienceModule}.KitchenBox").ToArray();
            if (losses.Length != (hostile ? 1 : 0) || hostile &&
                (losses[0].GetProperty("Name").GetString() != $"{ResilienceModule}.KitchenValue" ||
                 !losses[0].GetProperty("Details").GetString()!.Contains("hostileWidget", StringComparison.Ordinal) ||
                 !losses[0].GetProperty("Details").GetString()!.Contains("EmitterFault", StringComparison.Ordinal)))
                throw new Exception($"resilience-kitchen: {label} conformance report disagrees with the concrete witness withdrawal.");

            var swift = File.ReadAllText(directory / $"{ResilienceModule}.Wrapper.swift");
            var managed = File.ReadAllText(directory / $"{ResilienceModule}.cs");
            foreach (var (protocol, fields) in expected)
            {
                string Body(string text, string declaration)
                {
                    var match = System.Text.RegularExpressions.Regex.Match(text,
                        System.Text.RegularExpressions.Regex.Escape(declaration) + @"\s*\{(?<body>.*?)\r?\n\s*\}",
                        System.Text.RegularExpressions.RegexOptions.Singleline);
                    if (!match.Success) throw new Exception($"resilience-kitchen: {label} missing {declaration}.");
                    return match.Groups["body"].Value;
                }
                var swiftFields = System.Text.RegularExpressions.Regex.Matches(
                    Body(swift, $"fileprivate struct {protocol}_vtable"), @"var (func_\w+)")
                    .Select(m => m.Groups[1].Value).ToArray();
                var managedFields = System.Text.RegularExpressions.Regex.Matches(
                    Body(managed, $"private struct {protocol}SwiftVTable"), @"public global::System.IntPtr (func_\w+);")
                    .Select(m => m.Groups[1].Value).ToArray();
                if (!swiftFields.SequenceEqual(fields) || !managedFields.SequenceEqual(fields))
                    throw new Exception($"resilience-kitchen: {label} {protocol} ordered native/managed vtable fields disagree.");
                foreach (var field in fields)
                {
                    var suffix = field["func_".Length..];
                    if (!managed.Contains($"Func_{suffix} = &Receive_{suffix}", StringComparison.Ordinal) ||
                        !managed.Contains($"{field} = (global::System.IntPtr)_localVTable.Func_{suffix}", StringComparison.Ordinal) ||
                        !SwiftDispatchesThroughGuardedSlot(swift, field))
                        throw new Exception($"resilience-kitchen: {label} {protocol}.{field} has no matching callback wiring.");
                }
                if (!swift.Contains($"extension EveryProtocol: {ResilienceModule}.{protocol}", StringComparison.Ordinal) ||
                    !swift.Contains($"SBW_Set{protocol}_vtable", StringComparison.Ordinal) ||
                    !managed.Contains($"SBW_Set{protocol}_vtable", StringComparison.Ordinal) ||
                    !swift.Contains($"SBW_Get_EveryProtocol_{protocol}_WitnessTable", StringComparison.Ordinal) ||
                    !managed.Contains($"SBW_Get_EveryProtocol_{protocol}_WitnessTable", StringComparison.Ordinal))
                    throw new Exception($"resilience-kitchen: {label} {protocol} lost its complete reverse capability.");
            }
            var dependent = File.ReadAllText(directory / $"{ResilienceModule}.Types.KitchenRetained.cs");
            if (!dependent.Contains("IKitchenValue", StringComparison.Ordinal) ||
                !dependent.Contains("KitchenValueProxy", StringComparison.Ordinal) ||
                !System.Text.RegularExpressions.Regex.IsMatch(dependent, @"public[^\r\n]+\bEvaluate\("))
                throw new Exception($"resilience-kitchen: {label} lost the retained reverse-capability dependent.");
        }
        Log.Information("  ✓ concrete conformance withdrawal agrees with report; both reverse layouts, callbacks, shared carrier and retained dependent survive.");
    }

    /// <summary>
    /// True when the wrapper calls the vtable slot from a witness body and never unwraps it unchecked:
    /// a single-branch body tests the slot against nil (stopping with a refusal) before it calls it,
    /// and a sibling fan-out binds it with <c>if let</c>. Any call shape passes; an unguarded unwrap
    /// fails.
    /// </summary>
    static bool SwiftDispatchesThroughGuardedSlot(string swift, string field)
    {
        var escaped = System.Text.RegularExpressions.Regex.Escape(field);
        var unwraps = System.Text.RegularExpressions.Regex.Matches(swift, $@"(?<slot>\b\w+_vtable\.{escaped})!\(");
        foreach (System.Text.RegularExpressions.Match unwrap in unwraps)
        {
            var slot = unwrap.Groups["slot"].Value;
            var guardAt = swift.LastIndexOf($"guard {slot} != nil else {{", unwrap.Index, StringComparison.Ordinal);
            if (guardAt < 0)
                return false;
            var stopAt = swift.IndexOf("Swift.fatalError(", guardAt, StringComparison.Ordinal);
            if (stopAt < 0 || stopAt > unwrap.Index)
                return false;
            // The guard must sit in the same body as the unwrap, not in an earlier witness: no brace
            // between them closes at a shallower indent than the guard's own line.
            if (LeavesGuardBody(swift, guardAt, unwrap.Index))
                return false;
        }
        // A fan-out branch binds the slot with `if let fn =` and must call it inside that branch.
        var bindings = System.Text.RegularExpressions.Regex.Matches(swift, $@"let fn = \w+_vtable\.{escaped}\b");
        foreach (System.Text.RegularExpressions.Match binding in bindings)
        {
            if (!BranchCallsBoundSlot(swift, binding.Index))
                return false;
        }
        return unwraps.Count > 0 || bindings.Count > 0;
    }

    // The lines after the binding up to the brace that closes its branch (at the binding line's
    // indent or shallower) call `fn(`.
    static bool BranchCallsBoundSlot(string swift, int bindingAt)
    {
        var lineStart = swift.LastIndexOf('\n', bindingAt) + 1;
        var indent = swift.Length - lineStart - swift[lineStart..].TrimStart(' ').Length;
        var lineEnd = swift.IndexOf('\n', bindingAt);
        if (lineEnd < 0)
            return false;
        foreach (var line in swift[(lineEnd + 1)..].Split('\n'))
        {
            var trimmed = line.TrimStart(' ');
            if (trimmed.StartsWith('}') && line.Length - trimmed.Length <= indent)
                return false;
            if (System.Text.RegularExpressions.Regex.IsMatch(line, @"\bfn\("))
                return true;
        }
        return false;
    }

    static bool LeavesGuardBody(string swift, int guardAt, int end)
    {
        var lineStart = swift.LastIndexOf('\n', guardAt) + 1;
        var guardIndent = guardAt - lineStart;
        foreach (var line in swift[guardAt..end].Split('\n').Skip(1))
        {
            var trimmed = line.TrimStart(' ');
            if (trimmed.StartsWith('}') && line.Length - trimmed.Length < guardIndent)
                return true;
        }
        return false;
    }

    static bool IsResilienceConformanceWithdrawalRow(string name, string containingType, string details)
        => name == ResilienceConformanceProxy
            && containingType == $"{ResilienceModule}.{ResilienceConformanceProtocol}"
            && details.StartsWith("Withdrawn by wrapper verify-recover", StringComparison.Ordinal)
            && details.Contains("(managed-protocol-conformance)", StringComparison.Ordinal);

    // Yields the lines of a generated file without the conformance proxy's class block (the class line
    // through its matching close brace). Fails closed on an unbalanced block.
    static IEnumerable<string> WithoutResilienceConformanceProxy(IEnumerable<string> lines)
    {
        var depth = 0;
        var inProxy = false;
        var opened = false;
        foreach (var line in lines)
        {
            if (!inProxy && System.Text.RegularExpressions.Regex.IsMatch(line, $@"\bclass {ResilienceConformanceProxy}\b"))
            {
                inProxy = true;
                opened = false;
                depth = 0;
            }
            if (!inProxy)
            {
                yield return line;
                continue;
            }
            foreach (var c in line)
            {
                if (c == '{') { depth++; opened = true; }
                else if (c == '}') depth--;
            }
            if (opened && depth == 0)
                inProxy = false;
        }
        if (inProxy)
            throw new Exception($"resilience-kitchen: unbalanced {ResilienceConformanceProxy} class block in a generated file.");
    }

    void AssertResilienceConformanceWithdrawal(AbsolutePath hostileOut, AbsolutePath controlOut)
    {
        var extensionHead = $"extension EveryProtocol: {ResilienceModule}.{ResilienceConformanceProtocol}";
        var witnessGetter = $"SBW_Get_EveryProtocol_{ResilienceConformanceProtocol}_WitnessTable";
        var interfaceFile = $"{ResilienceModule}.Types.I{ResilienceConformanceProtocol}.cs";

        foreach (var (label, directory, hostile) in new[] { ("hostile", hostileOut, true), ("control", controlOut, false) })
        {
            string Live(string text) => string.Join("\n", text.Split('\n')
                .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            var swift = Live(File.ReadAllText(directory / $"{ResilienceModule}.Wrapper.swift"));
            var managed = Live(string.Concat(Directory
                .EnumerateFiles(directory, $"{ResilienceModule}*.cs", SearchOption.TopDirectoryOnly)
                .Select(File.ReadAllText)));

            // The protocol's own interface is not part of the withdrawal.
            if (!File.Exists(directory / interfaceFile) ||
                !File.ReadAllText(directory / interfaceFile).Contains($"public interface I{ResilienceConformanceProtocol}", StringComparison.Ordinal))
                throw new Exception($"resilience-kitchen: {label} lost the I{ResilienceConformanceProtocol} interface — only the conformance may be withdrawn.");

            var bound = new[]
            {
                swift.Contains(extensionHead, StringComparison.Ordinal),
                swift.Contains(witnessGetter, StringComparison.Ordinal),
                managed.Contains(witnessGetter, StringComparison.Ordinal),
                System.Text.RegularExpressions.Regex.IsMatch(managed, $@"\bclass {ResilienceConformanceProxy}\b"),
                managed.Contains($"typeof(global::{ResilienceModule}.SwiftInterop.{ResilienceConformanceProxy})", StringComparison.Ordinal),
            };
            if (hostile ? bound.Any(b => b) : !bound.All(b => b))
                throw new Exception($"resilience-kitchen: {label} {ResilienceConformanceProtocol} conformance artifacts "
                    + $"[extension, Swift getter, C# getter, proxy, registration] = [{string.Join(", ", bound)}]; expected all "
                    + (hostile ? "absent (withdrawn by the wrapper compile)." : "present (the conformance compiles and must bind)."));

            using var report = JsonDocument.Parse(File.ReadAllText(directory / "binding-report.json"));
            var rows = report.RootElement.GetProperty("SkippedItems").EnumerateArray()
                .Where(row => row.GetProperty("ContainingType").GetString() == $"{ResilienceModule}.{ResilienceConformanceProtocol}")
                .ToArray();
            if (!hostile)
            {
                if (rows.Length != 0)
                    throw new Exception($"resilience-kitchen: control reports {rows.Length} skip row(s) under {ResilienceConformanceProtocol}; the bound conformance must lose nothing.");
                continue;
            }

            string Str(JsonElement row, string prop) => row.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            if (rows.Length != 1 ||
                !IsResilienceConformanceWithdrawalRow(Str(rows[0], "Name"), Str(rows[0], "ContainingType"), Str(rows[0], "Details")) ||
                Str(rows[0], "Reason") != "EmitterFault" ||
                Str(rows[0], "RecoveryStage") != "SwiftCompile" ||
                Str(rows[0], "CauseOwner") != "Generator")
                throw new Exception($"resilience-kitchen: hostile {ResilienceConformanceProtocol} withdrawal is not one attributable row "
                    + "(expected the proxy, EmitterFault, wrapper withdrawal wording naming the managed-protocol-conformance unit, "
                    + $"SwiftCompile, Generator); got {rows.Length} row(s): {string.Join(" | ", rows.Select(r => r.GetRawText()))}");

            using var emission = JsonDocument.Parse(File.ReadAllText(directory / "binding-emission-report.json"));
            var unitIds = emission.RootElement.GetProperty("withdrawalEvidence").GetProperty("unitIds")
                .EnumerateArray().Select(u => u.GetString()).ToArray();
            if (!unitIds.Contains(ResilienceConformanceUnit, StringComparer.Ordinal))
                throw new Exception($"resilience-kitchen: hostile withdrawal evidence lacks '{ResilienceConformanceUnit}' "
                    + $"(units: {string.Join(", ", unitIds)}).");
            var coarse = unitIds.Where(u => u is not null &&
                !ResilienceLocalizedScopeSuffixes.Any(sfx => u.EndsWith(sfx, StringComparison.Ordinal)) &&
                u != ResilienceConformanceUnit).ToArray();
            if (coarse.Length > 0)
                throw new Exception($"resilience-kitchen: hostile withdrawal evidence holds undeclared coarse unit(s): {string.Join(", ", coarse)}.");
        }
        Log.Information("  ✓ {Protocol}: conformance bound in the control, withdrawn as {Unit} with one attributable row in the hostile run.",
            ResilienceConformanceProtocol, ResilienceConformanceUnit);
    }

    void AssertResiliencePositiveControls(AbsolutePath outputDir)
    {
        var emitted = string.Concat(Directory
            .EnumerateFiles(outputDir, $"{ResilienceModule}*.cs", SearchOption.TopDirectoryOnly)
            .Select(File.ReadAllText));

        var missing = ResiliencePositiveControls
            .Where(t => !System.Text.RegularExpressions.Regex.IsMatch(
                emitted, $@"\b(class|struct)\s+{System.Text.RegularExpressions.Regex.Escape(t)}\b"))
            .ToList();

        if (missing.Count > 0)
            throw new Exception($"resilience-kitchen: positive-control type(s) not emitted: {string.Join(", ", missing)} — "
                + "the withdrawal took out more than the hostile members.");
        Log.Information("  ✓ positive controls emitted: {Controls}", string.Join(", ", ResiliencePositiveControls));
    }
}
