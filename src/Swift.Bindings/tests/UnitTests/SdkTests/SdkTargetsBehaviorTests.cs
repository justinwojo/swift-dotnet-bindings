// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Diagnostics;
using System.Linq;
using System.Xml.Linq;
using Xunit;
namespace BindingsGeneration.Tests
{
    /// <summary>
    /// Behavioral tests that verify the actual shell commands and MSBuild patterns
    /// used by Sdk.targets work correctly at runtime — not just that the XML is present.
    ///
    /// The tests are split across several sealed classes over this base because xUnit runs one
    /// class's tests one after another and different classes side by side: each test builds its
    /// own project in its own temporary directory, so the classes are independent, and one class
    /// would be the longest serial run in the suite. The base holds the per-test directory and the
    /// shared helpers; it declares no tests, since every derived class would run them again.
    /// </summary>
    public abstract partial class SdkTargetsBehaviorTestBase : IDisposable
    {
        private protected readonly string _tempDir;

        /// <summary>
        /// Lazy one-time check: can we invoke <c>dotnet msbuild</c>?
        /// Tests that require MSBuild use <c>Assert.SkipUnless</c> when this is false,
        /// but assert non-zero exit as a real failure when MSBuild IS available.
        /// </summary>
        private protected static readonly Lazy<bool> MsbuildAvailable = new(() =>
        {
            try
            {
                var (exitCode, _, _) = RunProcess("dotnet", "msbuild --version");
                return exitCode == 0;
            }
            catch { return false; }
        });

        /// <summary>
        /// Lazy one-time build of a stub Swift.Bindings.dll that writes received args
        /// to stderr and exits 0. Used by tests that exercise the REAL _GenerateSwiftBindings
        /// target (which invokes <c>dotnet exec Swift.Bindings.dll</c>).
        /// </summary>
        private protected static readonly Lazy<string?> StubGeneratorDir = new(() =>
        {
            if (!MsbuildAvailable.Value) return null;

            try
            {
                // Versioned: the stub persists across runs, so a change to its program needs a new directory.
                var stubDir = Path.Combine(Path.GetTempPath(), "swift-bindings-stub-generator-v2");
                var publishDir = Path.Combine(stubDir, "out");

                // Reuse if already built (persists across test runs)
                if (File.Exists(Path.Combine(publishDir, "Swift.Bindings.dll")))
                    return publishDir + "/";

                Directory.CreateDirectory(stubDir);

                File.WriteAllText(Path.Combine(stubDir, "Stub.csproj"), """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <OutputType>Exe</OutputType>
                        <TargetFramework>net10.0</TargetFramework>
                        <AssemblyName>Swift.Bindings</AssemblyName>
                      </PropertyGroup>
                    </Project>
                    """);
                // The dependency inspection query (--inspect-dependencies) runs on every build that
                // declares a dependency, before the fingerprint decides whether to generate. The stub
                // answers it with no records (every dependency reads as not static) and stays silent,
                // so STUB_RECEIVED_ARGS keeps meaning "generation ran".
                File.WriteAllText(Path.Combine(stubDir, "Program.cs"), """
                    if (System.Array.IndexOf(args, "--inspect-dependencies") >= 0) return;
                    System.Console.Error.WriteLine("STUB_RECEIVED_ARGS:" + string.Join(" ", args));
                    """);
                // Prevent repo-level build files from interfering
                File.WriteAllText(Path.Combine(stubDir, "Directory.Build.props"), "<Project />");
                File.WriteAllText(Path.Combine(stubDir, "Directory.Build.targets"), "<Project />");

                var (exitCode, _, _) = RunProcess("dotnet",
                    $"publish \"{Path.Combine(stubDir, "Stub.csproj")}\" -o \"{publishDir}\" --nologo -v:q");

                if (exitCode != 0 || !File.Exists(Path.Combine(publishDir, "Swift.Bindings.dll")))
                    return null;

                return publishDir + "/";
            }
            catch { return null; }
        });

        /// <summary>
        /// Locates the REAL built generator (a runnable Swift.Bindings.dll with its
        /// runtimeconfig.json) under the repo's bin output. Targets that were migrated off
        /// inline shell onto a generator verb — e.g. _ResolveSwiftAutoDetectedDependencies's
        /// --resolve-auto-deps — must run against the
        /// real generator, not the args-echoing stub. Probes Debug then Release.
        /// </summary>
        private protected static readonly Lazy<string?> RealGeneratorDir = new(() =>
        {
            var repoRoot = FindRepoRoot();
            foreach (var config in new[] { "Debug", "Release" })
            {
                var dir = Path.Combine(repoRoot, "src", "Swift.Bindings", "src", "bin", config, "net10.0")
                          + Path.DirectorySeparatorChar;
                if (File.Exists(Path.Combine(dir, "Swift.Bindings.dll"))
                    && File.Exists(Path.Combine(dir, "Swift.Bindings.runtimeconfig.json")))
                    return dir;
            }
            return null;
        });

        private protected SdkTargetsBehaviorTestBase()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"swift-sdk-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
    }

    /// <summary>xcframework discovery, the second-slice swap, output paths, module databases, the fingerprint stamp, the TargetFramework gate and the one-lane rule.</summary>
    public sealed class SdkTargetsBehaviorTests : SdkTargetsBehaviorTestBase
    {
        // ── find -type d discovers xcframework directories ──

        [Fact]
        public void FindTypeD_ReturnsExactlyTheTopLevelXCFrameworkDirectoriesAsAbsolutePaths()
        {
            var first = Path.Combine(_tempDir, "First.xcframework");
            var second = Path.Combine(_tempDir, "Second.xcframework");
            Directory.CreateDirectory(first);
            Directory.CreateDirectory(second);
            Directory.CreateDirectory(Path.Combine(_tempDir, "UnrelatedDirectory"));
            Directory.CreateDirectory(Path.Combine(_tempDir, "subdir", "Nested.xcframework"));
            File.WriteAllText(Path.Combine(_tempDir, "Fake.xcframework"), "not a directory");

            var result = RunFind(_tempDir);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(new[] { first, second }, result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
        }

        [Fact]
        public void FindTypeD_ReturnsEmptyForNoXCFrameworks()
        {
            var result = RunFind(_tempDir);

            Assert.Equal(0, result.ExitCode);
            Assert.Empty(result.StdOut.Trim());
        }

        // ── Second-slice park-aside swap + interrupted-swap recovery ──
        //
        // These exercise the EXACT shell commands Sdk.targets uses to commit a merged
        // fat xcframework and to heal a swap that a SIGKILL interrupted mid-commit. The
        // commit parks the live tree at a '.superseded' sibling, moves the merged tree
        // in, rolls back on failure, then drops the aside; recovery (run every build,
        // before the presence probe) restores a wrapper or cleans a bridge aside.

        // The wrapper/bridge commit Exec, verbatim from Sdk.targets (X = live xcframework
        // path, M = staging merged.xcframework path).
        private static string SwapCommand(string x, string m) =>
            $"set -e; rm -rf \"{x}.superseded\"; mv \"{x}\" \"{x}.superseded\"; " +
            $"mv \"{m}\" \"{x}\" || {{ mv \"{x}.superseded\" \"{x}\"; exit 1; }}; rm -rf \"{x}.superseded\"";

        // The wrapper recovery Exec, verbatim from Sdk.targets: restore if the primary is
        // missing, else clear a stale aside.
        private static string WrapperRecoveryCommand(string x) =>
            $"if [ ! -d \"{x}\" ]; then mv \"{x}.superseded\" \"{x}\"; else rm -rf \"{x}.superseded\"; fi";

        private static string MarkerOf(string dir) =>
            File.Exists(Path.Combine(dir, "marker")) ? File.ReadAllText(Path.Combine(dir, "marker")) : "<none>";

        private static void MakeTree(string dir, string marker)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "marker"), marker);
        }

        [Fact]
        public void SecondSliceSwap_ParkAsideCommit_ReplacesLiveTreeAndLeavesNoAside()
        {
            var live = Path.Combine(_tempDir, "Foo.xcframework");
            var merged = Path.Combine(_tempDir, "_merge_slices", "merged.xcframework");
            MakeTree(live, "ORIGINAL");
            MakeTree(merged, "MERGED");

            var result = RunShell(SwapCommand(live, merged));

            Assert.Equal(0, result.ExitCode);
            Assert.True(Directory.Exists(live), "live tree must exist after commit");
            Assert.Equal("MERGED", MarkerOf(live));               // merged content swapped in
            Assert.False(Directory.Exists(live + ".superseded"), "aside must be dropped");
            Assert.False(Directory.Exists(merged), "staging merged must be consumed");
        }

        [Fact]
        public void SecondSliceSwap_KillBetweenMoves_LeavesCompleteOriginalAtSuperseded()
        {
            // Simulate a SIGKILL after the park-aside mv but before the move-in: only the
            // first two steps of the swap ran.
            var live = Path.Combine(_tempDir, "Foo.xcframework");
            MakeTree(live, "ORIGINAL");

            var interrupted = RunShell($"set -e; rm -rf \"{live}.superseded\"; mv \"{live}\" \"{live}.superseded\"");

            Assert.Equal(0, interrupted.ExitCode);
            Assert.False(Directory.Exists(live), "primary path is empty in the interrupted window");
            Assert.True(Directory.Exists(live + ".superseded"), "the complete original survives at .superseded");
            Assert.Equal("ORIGINAL", MarkerOf(live + ".superseded"));

            // Next build's recovery restores it before the presence probe.
            var recovered = RunShell(WrapperRecoveryCommand(live));

            Assert.Equal(0, recovered.ExitCode);
            Assert.True(Directory.Exists(live), "wrapper restored");
            Assert.Equal("ORIGINAL", MarkerOf(live));
            Assert.False(Directory.Exists(live + ".superseded"), "aside cleared after restore");
        }

        [Fact]
        public void WrapperRecovery_PrimaryAlreadyPresent_ClearsStaleAsideOnly()
        {
            // The swap completed (primary present) but a stale aside lingers (e.g. a kill
            // after move-in, before the final rm). Recovery must NOT clobber the live tree.
            var live = Path.Combine(_tempDir, "Foo.xcframework");
            MakeTree(live, "MERGED");
            MakeTree(live + ".superseded", "ORIGINAL");

            var result = RunShell(WrapperRecoveryCommand(live));

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("MERGED", MarkerOf(live));                  // live tree untouched
            Assert.False(Directory.Exists(live + ".superseded"), "stale aside cleared");
        }

        [Fact]
        public void SecondSliceSwap_MoveInFails_RollsBackOriginalWithoutDataLoss()
        {
            // The staging merged tree does not exist, so the move-in fails; the rollback
            // arm must restore the original from .superseded and fail non-zero (no data loss).
            var live = Path.Combine(_tempDir, "Foo.xcframework");
            var missingMerged = Path.Combine(_tempDir, "_merge_slices", "merged.xcframework");
            MakeTree(live, "ORIGINAL");

            var result = RunShell(SwapCommand(live, missingMerged));

            Assert.NotEqual(0, result.ExitCode);                    // surfaces the failure
            Assert.True(Directory.Exists(live), "original rolled back into place");
            Assert.Equal("ORIGINAL", MarkerOf(live));
            Assert.False(Directory.Exists(live + ".superseded"), "no aside left after rollback");
        }

        [Fact]
        public void BridgeRecovery_RemovesSupersededWithoutRestoring()
        {
            // The bridge recovery is a RemoveDir of the '.superseded' aside (NOT an mv-back):
            // a single-slice bridge would be dropped by SWIFTBIND052 anyway, so the bridge is
            // left missing to degrade per contract and only the orphan is cleaned. Encodes the
            // wrapper/bridge asymmetry as a `rm -rf` of the aside.
            var live = Path.Combine(_tempDir, "FooBridge.xcframework");
            MakeTree(live + ".superseded", "ORIGINAL");             // primary missing, aside present

            var result = RunShell($"rm -rf \"{live}.superseded\"");

            Assert.Equal(0, result.ExitCode);
            Assert.False(Directory.Exists(live), "bridge stays missing — NOT restored");
            Assert.False(Directory.Exists(live + ".superseded"), "orphan aside cleaned");
        }

        // ── IntermediateOutputPath resolution ──

        [Fact]
        public void IntermediateOutputPath_EmptyInPropsContext_PopulatedInTargetsContext()
        {
            // Demonstrates WHY _SwiftBindingIntermediateDir must be in .targets, not .props:
            // $(IntermediateOutputPath) is set by Microsoft.NET.Sdk's targets, so it's empty
            // when .props files and the project body are evaluated, but populated when
            // .targets files (like Directory.Build.targets) are evaluated.
            //
            // _PropsDir is defined in the project body (same timing as .props) → empty prefix.
            // _TargetsDir is defined in Directory.Build.targets (after SDK targets) → has obj/.
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var projectContent = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <_PropsDir>$(IntermediateOutputPath)swift-binding/</_PropsDir>
                  </PropertyGroup>
                </Project>
                """;
            var targetsContent = """
                <Project>
                  <PropertyGroup>
                    <_TargetsDir>$(IntermediateOutputPath)swift-binding/</_TargetsDir>
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), projectContent);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), targetsContent);
            // Prevent inheriting repo-level Directory.Build.props/targets
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");

            var propsResult = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -getProperty:_PropsDir -nologo");
            var targetsResult = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -getProperty:_TargetsDir -nologo");

            Assert.True(propsResult.ExitCode == 0,
                $"MSBuild -getProperty:_PropsDir failed.\nStdErr: {propsResult.StdErr}");
            Assert.True(targetsResult.ExitCode == 0,
                $"MSBuild -getProperty:_TargetsDir failed.\nStdErr: {targetsResult.StdErr}");

            var propsDir = propsResult.StdOut.Trim();
            var targetsDir = targetsResult.StdOut.Trim();

            // Props context: $(IntermediateOutputPath) is empty → just "swift-binding/"
            Assert.Equal("swift-binding/", propsDir);

            // Targets context: $(IntermediateOutputPath) resolved → contains "obj/"
            Assert.Contains("obj", targetsDir);
            Assert.EndsWith("swift-binding/", targetsDir);
        }

        // ── Module database collection behavioral tests ──
        // These verify _CollectSwiftModuleDatabases actually collects items at MSBuild
        // execution time (not just that the XML looks correct).

        [Fact]
        public void CollectModuleDatabases_CollectsFromNuGetSource()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var dbPath = Path.Combine(_tempDir, "DepModuleDatabase.xml");
            File.WriteAllText(dbPath, "<TypeDatabase />");

            var project = CreateCollectionTestProject(
                swiftModuleDatabases: $"""
                    <SwiftModuleDatabase Include="{dbPath}">
                      <ModuleName>DepModule</ModuleName>
                      <SourcePackage>DepModule.Swift.iOS</SourcePackage>
                    </SwiftModuleDatabase>
                    """);
            WriteTestProject(project);

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"_CollectSwiftModuleDatabases target failed (NuGet source).\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            Assert.Contains("DepModuleDatabase.xml", result.StdOut);
        }

        [Fact]
        public void CollectModuleDatabases_CollectsFromLocalModuleDatabasePath()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var dbPath = Path.Combine(_tempDir, "LocalDatabase.xml");
            File.WriteAllText(dbPath, "<TypeDatabase />");

            var project = CreateCollectionTestProject(
                swiftFrameworkDependencies: $"""
                    <SwiftFrameworkDependency Include="/fake.xcframework"
                                              ModuleDatabasePath="{dbPath}" />
                    """);
            WriteTestProject(project);

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"_CollectSwiftModuleDatabases target failed (local path).\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            Assert.Contains("LocalDatabase.xml", result.StdOut);
        }

        [Fact]
        public void CollectModuleDatabases_EmitsSWIFTBIND073ForMissingPath()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var project = CreateCollectionTestProject(
                swiftFrameworkDependencies: """
                    <SwiftFrameworkDependency Include="/fake.xcframework"
                                              ModuleDatabasePath="/nonexistent/path/Database.xml" />
                    """);
            WriteTestProject(project);

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"_CollectSwiftModuleDatabases target failed (SWIFTBIND073 test).\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            var output = result.StdOut + "\n" + result.StdErr;
            Assert.Contains("SWIFTBIND073", output);
            Assert.Contains("Module database not found", output);
        }

        [Fact]
        public void CollectModuleDatabases_AsksEachBindingReferenceForItsOwnDatabases()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Each sibling binding moves its intermediate directory away from obj/<cfg>/<tfm>/ and
            // names its database after a custom namespace, so only the sibling itself knows where
            // the database is. One sibling is unpinned (queried under this project's
            // TargetFramework), the other pinned to a slice with SetTargetFramework/SetConfiguration.
            var sdkTargetsPath = Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            string WriteSibling(string name, string directoryBuildProps, string targetFrameworks)
            {
                var dir = Path.Combine(_tempDir, name);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "Directory.Build.props"), directoryBuildProps);
                File.WriteAllText(Path.Combine(dir, "Directory.Build.targets"), "<Project />");
                var csproj = Path.Combine(dir, name + ".csproj");
                File.WriteAllText(csproj, $"""
                    <Project>
                      <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                      <PropertyGroup><TargetFrameworks>{targetFrameworks}</TargetFrameworks></PropertyGroup>
                      <Import Project="{sdkTargetsPath}" />
                    </Project>
                    """);
                return csproj;
            }
            string PlantDatabase(string csproj, string properties, string database)
            {
                var query = RunDotnet($"msbuild \"{csproj}\" -getProperty:_SwiftBindingIntermediateDir {properties}");
                Assert.True(query.ExitCode == 0, query.StdOut + query.StdErr);
                var dir = Path.GetFullPath(query.StdOut.Trim(), Path.GetDirectoryName(csproj)!);
                Assert.DoesNotContain(Path.Combine("obj", "Debug", "net10.0"), dir);
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, database);
                File.WriteAllText(path, "<TypeDatabase />");
                return path;
            }
            var artifacts = WriteSibling("Artifacts.Swift", """
                <Project><PropertyGroup><UseArtifactsOutput>true</UseArtifactsOutput></PropertyGroup></Project>
                """, "net10.0");
            var pinned = WriteSibling("Pinned.Swift", """
                <Project><PropertyGroup><BaseIntermediateOutputPath>$(MSBuildProjectDirectory)/build-int/</BaseIntermediateOutputPath></PropertyGroup></Project>
                """, "net9.0;net10.0");
            var artifactsDb = PlantDatabase(artifacts, "-p:TargetFramework=net10.0", "AcmeArtifactsDatabase.xml");
            var pinnedDb = PlantDatabase(pinned, "-p:TargetFramework=net9.0 -p:Configuration=Release", "AcmePinnedDatabase.xml");

            WriteTestProject($"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="{artifacts}" />
                    <ProjectReference Include="{pinned}" SetTargetFramework="TargetFramework=net9.0" SetConfiguration="Configuration=Release" />
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_DetectAppleFrameworkCrossModuleDeps" />
                  <Target Name="_BuildSiblingSwiftBindingDeps" />
                  <Target Name="TestDump" DependsOnTargets="_CollectSwiftModuleDatabases">
                    <Message Importance="High" Text="DB_ITEM:%(_SwiftModuleDatabaseFile.Identity)" />
                  </Target>
                </Project>
                """);

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            Assert.True(result.ExitCode == 0, result.StdOut + result.StdErr);
            var collected = result.StdOut.Split('\n').Where(line => line.Contains("DB_ITEM:"))
                .Select(line => line[(line.IndexOf("DB_ITEM:", StringComparison.Ordinal) + "DB_ITEM:".Length)..].Trim())
                .ToHashSet();
            Assert.Equal(new HashSet<string> { artifactsDb, pinnedDb }, collected);
        }

        [Fact]
        public void CollectModuleDatabases_FeedsModuleDatabaseArgsToGenerator()
        {
            // Exercises the REAL _GenerateSwiftBindings target from Sdk.targets by pointing
            // _SwiftBindingGeneratorDir at a stub DLL. The stub writes received args to stderr
            // (which MSBuild surfaces at StandardErrorImportance="high"). This validates:
            // 1. _CollectSwiftModuleDatabases fires via BeforeTargets="_GenerateSwiftBindings"
            // 2. The real PropertyGroup conditions (@(SwiftFramework), up-to-date gate) pass
            // 3. The real @(_SwiftModuleDatabaseFile) item transform produces --module-database args
            // 4. The Exec actually runs and receives the constructed command
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var stubDir = StubGeneratorDir.Value;
            SkipUnless(stubDir != null, "Could not build stub generator DLL");

            var dbPath = Path.Combine(_tempDir, "CoreDatabase.xml");
            File.WriteAllText(dbPath, "<TypeDatabase />");

            // Fake xcframework directory (gates the PropertyGroup in _GenerateSwiftBindings:
            // Condition="'@(SwiftFramework)' != '' AND '$(_SwiftBindingUpToDate)' != 'true'")
            var fakeXcfw = Path.Combine(_tempDir, "Fake.xcframework");
            Directory.CreateDirectory(fakeXcfw);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // Import real Sdk.targets. Override only targets that require real xcframework
            // content. The REAL _CollectSwiftModuleDatabases and _GenerateSwiftBindings run.
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <_SwiftBindingGeneratorDir>{stubDir}</_SwiftBindingGeneratorDir>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftFramework Include="{fakeXcfw}" />
                  </ItemGroup>
                  <ItemGroup>
                    <SwiftModuleDatabase Include="{dbPath}">
                      <ModuleName>Core</ModuleName>
                    </SwiftModuleDatabase>
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_GenerateSwiftBindings -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"_GenerateSwiftBindings with stub generator failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            // Stub writes "STUB_RECEIVED_ARGS:..." to stderr; MSBuild surfaces it at
            // StandardErrorImportance="high" in build output (stdout of dotnet msbuild process)
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.Contains("STUB_RECEIVED_ARGS:", output);
            Assert.Contains("--module-database", output);
            Assert.Contains("CoreDatabase.xml", output);
        }

        // ── Fingerprint stamp discipline: written only after a successful generate ──
        // A failed generate must NOT leave a fresh fingerprint stamp behind, or the
        // next build with unchanged inputs sees the stamp as current and skips
        // regeneration — certifying the partial/failed output as up to date.

        private static string? FindStamp(string projectDir)
        {
            var objDir = Path.Combine(projectDir, "obj");
            if (!Directory.Exists(objDir)) return null;
            return Directory.GetFiles(objDir, "swift-binding.stamp", SearchOption.AllDirectories)
                .FirstOrDefault();
        }

        // Builds a temp project that imports the real SDK and runs the REAL
        // _ComputeSwiftFingerprint + _GenerateSwiftBindings targets against a stubbed
        // SwiftFramework. Discovery/validation are stubbed so the explicit item survives,
        // but the fingerprint target is left REAL (it is what used to write the stamp early).
        private void WriteFingerprintStampProbeProject(string generatorDir)
        {
            var fakeXcfw = Path.Combine(_tempDir, "Fake.xcframework");
            Directory.CreateDirectory(fakeXcfw);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <_SwiftBindingGeneratorDir>{generatorDir}</_SwiftBindingGeneratorDir>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftFramework Include="{fakeXcfw}" />
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                </Project>
                """;
            WriteTestProject(project);
        }

        [Fact]
        public void FailedGenerate_DoesNotWriteFingerprintStamp()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // Generator dir with NO Swift.Bindings.dll -> `dotnet exec` fails, so the
            // generate Exec returns non-zero and the build fails.
            var brokenGenDir = Path.Combine(_tempDir, "no-generator") + "/";
            Directory.CreateDirectory(brokenGenDir);
            WriteFingerprintStampProbeProject(brokenGenDir);

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_GenerateSwiftBindings -nologo -v:n");

            // The generate must fail...
            Assert.True(result.ExitCode != 0,
                $"Expected a failing generate.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");
            // ...and it must NOT have left a stamp, so the next build regenerates.
            var stamp = FindStamp(_tempDir);
            Assert.True(stamp == null,
                $"A failed generate wrote a fingerprint stamp ({stamp}); the next build would skip regeneration.");
        }

        [Fact]
        public void SuccessfulGenerate_WritesFingerprintStamp()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var stubDir = StubGeneratorDir.Value;
            SkipUnless(stubDir != null, "Could not build stub generator DLL");

            WriteFingerprintStampProbeProject(stubDir!);

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_GenerateSwiftBindings -nologo -v:n");

            Assert.True(result.ExitCode == 0,
                $"Generate with passing stub failed.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");
            var stamp = FindStamp(_tempDir);
            Assert.True(stamp != null,
                "A successful generate did not write the fingerprint stamp; incremental builds would always regenerate.");
        }

        [Fact]
        public void GenerateSwiftBindings_ForwardsResolvedPlatformVersion_AndInvalidatesFingerprint()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var stubDir = StubGeneratorDir.Value;
            SkipUnless(stubDir != null, "Could not build stub generator DLL");
            WriteFingerprintStampProbeProject(stubDir!);
            var projectPath = Path.Combine(_tempDir, "Test.csproj");
            File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace("</Project>", """
                  <Target Name="_SetProbePlatformVersion" BeforeTargets="_ComputeSwiftFingerprint">
                    <PropertyGroup>
                      <TargetPlatformVersion>$(ProbePlatformVersion)</TargetPlatformVersion>
                    </PropertyGroup>
                  </Target>
                </Project>
                """, StringComparison.Ordinal));

            // Supply the workload-resolved property at target execution, after the
            // platform-neutral probe's SDK imports have evaluated. Setting it globally
            // would ask Microsoft.Common.targets to locate an SDK with no platform ID.
            // The real generator target and fingerprint shell execute; only native discovery and
            // the generator executable are substituted by this existing harness.
            // Keep the TFM/output directory fixed so a platform-version-only change must
            // invalidate the same stamp, rather than accidentally get a fresh obj folder.
            string Generate(string platformVersion)
            {
                var result = RunDotnet(
                    $"msbuild \"{projectPath}\" -t:_GenerateSwiftBindings -nologo -v:n " +
                    $"-p:ProbePlatformVersion={platformVersion} -p:SwiftRuntimeVersion=0.0.0-platform-probe");
                Assert.True(result.ExitCode == 0,
                    $"Platform-version probe failed.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");
                return result.StdOut + "\n" + result.StdErr;
            }

            var first = Generate("26.2");
            var firstArgs = first.Split('\n').First(line => line.Contains("STUB_RECEIVED_ARGS:", StringComparison.Ordinal));
            Assert.Contains("--platform-version 26.2", firstArgs);
            Assert.Contains("--swift-runtime-version 0.0.0-platform-probe", firstArgs);
            var stamp = FindStamp(_tempDir);
            Assert.NotNull(stamp);
            var firstFingerprint = File.ReadAllText(stamp!);

            var second = Generate("26.2");
            Assert.DoesNotContain("STUB_RECEIVED_ARGS:", second);
            Assert.Equal(firstFingerprint, File.ReadAllText(stamp!));

            var changed = Generate("26.0");
            var changedArgs = changed.Split('\n').First(line => line.Contains("STUB_RECEIVED_ARGS:", StringComparison.Ordinal));
            Assert.Contains("--platform-version 26.0", changedArgs);
            Assert.Contains("--swift-runtime-version 0.0.0-platform-probe", changedArgs);
            Assert.NotEqual(firstFingerprint, File.ReadAllText(stamp!));
        }

        [Fact]
        public void ForceLoadDependency_ReachesGeneration_AndTogglingItRegenerates()
        {
            // ForceLoad changes what the wrapper links, so it is passed to the generator and is part of
            // the fingerprint: turning it on or off must regenerate, with the flag only while it is on.
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var stubDir = StubGeneratorDir.Value;
            SkipUnless(stubDir != null, "Could not build stub generator DLL");
            WriteFingerprintStampProbeProject(stubDir!);
            var forced = Path.Combine(_tempDir, "Forced_library.xcframework");
            var lazy = Path.Combine(_tempDir, "Lazy_library.xcframework");
            Directory.CreateDirectory(forced);
            Directory.CreateDirectory(lazy);
            var projectPath = Path.Combine(_tempDir, "Test.csproj");
            var baseProject = File.ReadAllText(projectPath);
            void Declare(string forceLoad) => File.WriteAllText(projectPath, baseProject.Replace("</Project>", $"""
                  <ItemGroup>
                    <SwiftFrameworkDependency Include="{forced}" ForceLoad="{forceLoad}" />
                    <SwiftFrameworkDependency Include="{lazy}" />
                  </ItemGroup>
                </Project>
                """, StringComparison.Ordinal));
            string? Generate()
            {
                var result = RunDotnet($"msbuild \"{projectPath}\" -t:_GenerateSwiftBindings -nologo -v:n");
                Assert.True(result.ExitCode == 0, $"Generate failed.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");
                var output = result.StdOut + result.StdErr;
                return output.Contains("STUB_RECEIVED_ARGS:", StringComparison.Ordinal) ? output : null;
            }

            Declare("False");
            var off = Generate();
            Assert.NotNull(off);
            Assert.DoesNotContain("--force-load-dependency", off);

            Declare("True");
            var on = Generate();
            Assert.True(on != null, "Turning ForceLoad on did not regenerate.");
            Assert.Contains($"--force-load-dependency {forced}", on);
            Assert.DoesNotContain($"--force-load-dependency {lazy}", on);
            Assert.Null(Generate());

            Declare("");
            Assert.True(Generate() is { } cleared && !cleared.Contains("--force-load-dependency"),
                "Turning ForceLoad off did not regenerate without the flag.");
        }

        [Theory]
        [InlineData("full")]
        [InlineData("1")]
        public void ForceLoadDependency_UnrecognizedValue_FailsWithSwiftbind141BeforeGenerating(string value)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var stubDir = StubGeneratorDir.Value;
            SkipUnless(stubDir != null, "Could not build stub generator DLL");
            WriteFingerprintStampProbeProject(stubDir!);
            var dep = Path.Combine(_tempDir, "Dep_library.xcframework");
            Directory.CreateDirectory(dep);
            var projectPath = Path.Combine(_tempDir, "Test.csproj");
            File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace("</Project>", $"""
                  <ItemGroup>
                    <SwiftFrameworkDependency Include="{dep}" ForceLoad="{value}" />
                  </ItemGroup>
                </Project>
                """, StringComparison.Ordinal));

            var result = RunDotnet($"msbuild \"{projectPath}\" -t:_GenerateSwiftBindings -nologo -v:n");

            var output = result.StdOut + result.StdErr;
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("SWIFTBIND141", output);
            Assert.Contains($"ForceLoad=\"{value}\"", output);
            Assert.Contains("Dep_library.xcframework", output);
            Assert.DoesNotContain("STUB_RECEIVED_ARGS:", output);
        }

        [Theory]
        [InlineData("_CompileSwiftWrapper", "--compile-wrapper-only")]
        [InlineData("_CompileSwiftUIBridge", "--compile-bridge-only")]
        public void ForceLoadDependencyAndSystemLinks_ReachTheWrapperAndBridgeLinks(string target, string mode)
        {
            // The wrapper link copies a library-type dependency's archive members, so it takes the flag,
            // and only for the dependency that asked for it. The bridge links the wrapper ahead of the
            // archive and binds to its copy, so ForceLoad never reaches its link: a full copy there would
            // run every static initializer a second time. Both links take the declared system frameworks
            // and libraries, for their own code.
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var stubDir = StubGeneratorDir.Value;
            SkipUnless(stubDir != null, "Could not build stub generator DLL");

            var bindingDir = Path.Combine(_tempDir, "Forced.Swift.iOS");
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);
            var sourceXcfw = Path.Combine(bindingDir, "Forced.xcframework");
            Directory.CreateDirectory(sourceXcfw);
            var forced = Path.Combine(_tempDir, "Graph_library.xcframework");
            var lazy = Path.Combine(_tempDir, "Other_library.xcframework");
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingWrapperModuleName>ForcedSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingHasBridgeSwift>True</_SwiftBindingHasBridgeSwift>
                    <_SwiftBindingBridgeModuleName>ForcedBridge</_SwiftBindingBridgeModuleName>
                  </PropertyGroup>
                </Project>
                """);
            var sdkTargetsPath = Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var bridgeStubs = target == "_CompileSwiftUIBridge"
                ? """<Target Name="_ImportSwiftBindingMetadata" /><Target Name="_UpdateSwiftWrapperMetadata" />"""
                : "";
            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <_SwiftBindingGeneratorDir>{stubDir}</_SwiftBindingGeneratorDir>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                    <_SwiftBindingWrapperModuleName>ForcedSwiftBindings</_SwiftBindingWrapperModuleName>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftFramework Include="{sourceXcfw}" />
                    <SwiftFrameworkDependency Include="{forced}" ForceLoad="true" />
                    <SwiftFrameworkDependency Include="{lazy}" ForceLoad="false" />
                    <SwiftLinkFramework Include="Metal" />
                    <SwiftLinkLibrary Include="sqlite3" />
                  </ItemGroup>
                  <Target Name="_DiscoverSwiftFrameworks" />
                  {bridgeStubs}
                </Project>
                """);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:{target} -nologo -v:n");
            Assert.True(result.ExitCode == 0, $"{target} failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            var output = result.StdOut + "\n" + result.StdErr;
            Assert.Contains("STUB_RECEIVED_ARGS:", output);
            Assert.Contains(mode, output);
            if (target == "_CompileSwiftUIBridge")
                Assert.DoesNotContain("--force-load-dependency", output);
            else
                Assert.Contains($"--force-load-dependency {forced}", output);
            Assert.DoesNotContain($"--force-load-dependency {lazy}", output);
            Assert.Contains($"--framework-dependency {forced}", output);
            Assert.Contains($"--framework-dependency {lazy}", output);
            Assert.Contains("--link-framework Metal", output);
            Assert.Contains("--link-library sqlite3", output);
        }

        [Fact]
        public void StaticDependencyArchiveOrModuleMapChange_InvalidatesFingerprint()
        {
            // The wrapper link copies a library-type dependency's archive members in and applies a
            // static dependency's module-map link declarations, so changing any of them must regenerate.
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var stubDir = StubGeneratorDir.Value;
            SkipUnless(stubDir != null, "Could not build stub generator DLL");
            WriteFingerprintStampProbeProject(stubDir!);
            var dep = Path.Combine(_tempDir, "Dep.xcframework");
            var headers = Path.Combine(dep, "ios-arm64", "Headers", "Dep");
            Directory.CreateDirectory(headers);
            File.WriteAllText(Path.Combine(dep, "Info.plist"), "<plist/>");
            var archive = Path.Combine(dep, "ios-arm64", "libDep.a");
            File.WriteAllText(archive, "!<arch>\nv1");
            var modulemap = Path.Combine(headers, "module.modulemap");
            File.WriteAllText(modulemap, "module Dep { link framework \"Metal\" }");
            var fwDep = Path.Combine(_tempDir, "FwDep.xcframework");
            var fwModules = Path.Combine(fwDep, "ios-arm64", "FwDep.framework", "Modules");
            Directory.CreateDirectory(fwModules);
            File.WriteAllText(Path.Combine(fwDep, "Info.plist"), "<plist/>");
            File.WriteAllText(Path.Combine(fwDep, "ios-arm64", "FwDep.framework", "FwDep"), "!<arch>\nfw");
            var fwModulemap = Path.Combine(fwModules, "module.modulemap");
            File.WriteAllText(fwModulemap, "framework module FwDep { link framework \"Metal\" }");
            var projectPath = Path.Combine(_tempDir, "Test.csproj");
            File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace("</Project>", $"""
                  <ItemGroup>
                    <SwiftFrameworkDependency Include="{dep}" />
                    <SwiftFrameworkDependency Include="{fwDep}" />
                  </ItemGroup>
                </Project>
                """, StringComparison.Ordinal));

            bool Regenerated()
            {
                var result = RunDotnet($"msbuild \"{projectPath}\" -t:_GenerateSwiftBindings -nologo -v:n");
                Assert.True(result.ExitCode == 0, $"Generate failed.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");
                return (result.StdOut + result.StdErr).Contains("STUB_RECEIVED_ARGS:", StringComparison.Ordinal);
            }

            Assert.True(Regenerated());
            Assert.False(Regenerated());
            File.WriteAllText(archive, "!<arch>\nv2");
            Assert.True(Regenerated(), "Replacing the dependency archive did not regenerate.");
            File.WriteAllText(modulemap, "module Dep { link framework \"OpenGLES\" }");
            Assert.True(Regenerated(), "Editing the dependency module map did not regenerate.");
            File.WriteAllText(fwModulemap, "framework module FwDep { link framework \"OpenGLES\" }");
            Assert.True(Regenerated(), "Editing a static framework dependency's module map did not regenerate.");

            // A versioned bundle (the macOS layout) keeps the module map under Versions/A behind links.
            var versioned = Path.Combine(fwDep, "macos-arm64", "FwDep.framework");
            var versionedModules = Path.Combine(versioned, "Versions", "A", "Modules");
            Directory.CreateDirectory(versionedModules);
            File.CreateSymbolicLink(Path.Combine(versioned, "Versions", "Current"), "A");
            File.CreateSymbolicLink(Path.Combine(versioned, "Modules"), "Versions/Current/Modules");
            var versionedModulemap = Path.Combine(versionedModules, "module.modulemap");
            File.WriteAllText(versionedModulemap, "framework module FwDep { link framework \"Metal\" }");
            Assert.True(Regenerated());
            File.WriteAllText(versionedModulemap, "framework module FwDep { link framework \"OpenGLES\" }");
            Assert.True(Regenerated(), "Editing a versioned framework dependency's module map did not regenerate.");
        }

        [Fact]
        public void PrimaryLibraryArchiveOrModuleMapChange_InvalidatesFingerprint()
        {
            // A library-type primary xcframework ships its code as a bare archive (or dylib) beside
            // its module directory, outside any *.framework bundle. The wrapper is that archive's
            // sole carrier (-force_load), so a vendor update that swaps only the archive must
            // regenerate and relink; the public interface alone does not change.
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var stubDir = StubGeneratorDir.Value;
            SkipUnless(stubDir != null, "Could not build stub generator DLL");
            WriteFingerprintStampProbeProject(stubDir!);
            var slice = Path.Combine(_tempDir, "Fake.xcframework", "ios-arm64-simulator");
            var swiftmodule = Path.Combine(slice, "Lib.swiftmodule");
            Directory.CreateDirectory(swiftmodule);
            Directory.CreateDirectory(Path.Combine(slice, "Headers"));
            File.WriteAllText(Path.Combine(_tempDir, "Fake.xcframework", "Info.plist"), "<plist/>");
            File.WriteAllText(Path.Combine(swiftmodule, "arm64-apple-ios-simulator.swiftinterface"), "public func f() -> Int");
            var archive = Path.Combine(slice, "libLib.a");
            File.WriteAllText(archive, "!<arch>\nmov w0, #0x2a");
            var dylib = Path.Combine(slice, "libLibShared.dylib");
            File.WriteAllText(dylib, "dylib v1");
            var modulemap = Path.Combine(slice, "Headers", "module.modulemap");
            File.WriteAllText(modulemap, "module LibC { link \"z\" }");
            var projectPath = Path.Combine(_tempDir, "Test.csproj");

            bool Regenerated()
            {
                var result = RunDotnet($"msbuild \"{projectPath}\" -t:_GenerateSwiftBindings -nologo -v:n");
                Assert.True(result.ExitCode == 0, $"Generate failed.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");
                return (result.StdOut + result.StdErr).Contains("STUB_RECEIVED_ARGS:", StringComparison.Ordinal);
            }

            Assert.True(Regenerated());
            Assert.False(Regenerated());
            File.WriteAllText(archive, "!<arch>\nmov w0, #0x2b");
            Assert.True(Regenerated(), "Replacing only the primary static archive did not regenerate.");
            Assert.False(Regenerated());
            File.WriteAllText(dylib, "dylib v2");
            Assert.True(Regenerated(), "Replacing only the primary bare dylib did not regenerate.");
            File.WriteAllText(modulemap, "module LibC { link \"sqlite3\" }");
            Assert.True(Regenerated(), "Editing the primary slice's module map did not regenerate.");
        }

        // ── SWIFTBIND010: the TargetFramework gate ──
        // The SDK and CLI support the same complete net10/net11 Apple TFM grammar.
        // Malformed prefixes and suffixes must fail before discovery or generation.
        // These tests drive the REAL _ValidateSwiftPackageItems target from Sdk.targets.

        /// <summary>
        /// Runs the real <c>_ValidateSwiftPackageItems</c> over a temp project whose only
        /// interesting property is <paramref name="targetFramework"/>. The target has no
        /// DependsOnTargets, so nothing else in the SDK runs — no discovery, restore, or
        /// generation — and the TFM gate is the only thing under test.
        /// </summary>
        private (string Output, int ExitCode) RunTargetFrameworkGate(
            string? bodyTargetFramework,
            string? bodyTargetFrameworks = null,
            string? innerBuildTargetFramework = null,
            string items = "")
        {
            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var tfmProperties = string.Concat(
                bodyTargetFramework is null ? "" : $"<TargetFramework>{bodyTargetFramework}</TargetFramework>",
                bodyTargetFrameworks is null ? "" : $"<TargetFrameworks>{bodyTargetFrameworks}</TargetFrameworks>");

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    {tfmProperties}
                  </PropertyGroup>
                  <ItemGroup>{items}</ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            // A multi-TFM inner build reaches the SDK as a GLOBAL TargetFramework, which is
            // exactly how MSBuild dispatches one slice of a <TargetFrameworks> project.
            var innerBuildArg = innerBuildTargetFramework is null
                ? ""
                : $" -p:TargetFramework={innerBuildTargetFramework}";

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_ValidateSwiftPackageItems -nologo -v:n{innerBuildArg}");
            return (result.StdOut + "\n" + result.StdErr, result.ExitCode);
        }

        [Theory]
        [InlineData("net9.0-ios")]
        [InlineData("net9.0-macos")]
        [InlineData("net9.0-tvos")]
        [InlineData("net9.0-maccatalyst")]
        [InlineData("net8.0-ios")]
        public void TargetFrameworkGate_RejectsAppleTfmBelowTheDotNetFloor(string targetFramework)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var (output, exitCode) = RunTargetFrameworkGate(targetFramework);

            Assert.True(exitCode != 0,
                $"Expected the TFM gate to fail '{targetFramework}'.\n{output}");
            Assert.Contains("SWIFTBIND010", output);
            // A declined user's first error must name the floor they are below.
            Assert.Contains("net10.0", output);
        }

        [Fact]
        public void TargetFrameworkGate_AcceptsSupportedAppleTargetFrameworks() =>
            AssertTargetFrameworkGateAccepts(
                new("net10.0-ios", "ios", "15.0"),
                new("net10.0-macos", "macos", "12.0"),
                new("net10.0-tvos", "tvos", "15.0"),
                new("net10.0-maccatalyst", "maccatalyst", "15.0"),
                new("net11.0-ios", "ios", "15.0"),
                new("net11.0-macos", "macos", "14.0"),
                new("net11.0-tvos", "tvos", "15.0"),
                new("net11.0-maccatalyst", "maccatalyst", "17.0"));

        [Theory]
        [InlineData("net10.0")]
        [InlineData("net10.0-android")]
        [InlineData("net11.0-android")]
        [InlineData("net12.0-ios")]
        [InlineData("net10.00-ios")]
        [InlineData("net10.0-iossimulator")]
        [InlineData("net11.0-ios27.2-preview")]
        [InlineData("net11.0-ios27.2.1")]
        [InlineData("net11.0-ios27")]
        [InlineData("net11.0-ios27.2garbage")]
        public void TargetFrameworkGate_RejectsNonAppleTargetFrameworks(string targetFramework)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var (output, exitCode) = RunTargetFrameworkGate(targetFramework);

            Assert.True(exitCode != 0,
                $"Expected the TFM gate to fail '{targetFramework}'.\n{output}");
            Assert.Contains("SWIFTBIND010", output);
            Assert.Contains("net10.0", output);
        }

        // A platform-versioned TFM is a first-class spelling here — SWIFTBIND016 tells
        // Apple-framework consumers to reach for one to pin the SDK version — and a
        // casing variant is a spelling the platform half of the gate already tolerated.
        // Both must stay accepted: this gate turns a project away for its .NET version
        // and for nothing else.
        [Fact]
        public void TargetFrameworkGate_AcceptsVersionedAndCaseVariantAppleTargetFrameworks() =>
            AssertTargetFrameworkGateAccepts(
                new("net10.0-ios26.0", "ios", "15.0"),
                new("net10.0-macos15.0", "macos", "12.0"),
                new("net10.0-tvos26.0", "tvos", "15.0"),
                new("net10.0-maccatalyst18.0", "maccatalyst", "15.0"),
                new("NET10.0-ios", "ios", "15.0"),
                new("net11.0-ios27.2", "ios", "15.0"),
                new("net11.0-macos27.2", "macos", "14.0"),
                new("net11.0-tvos27.2", "tvos", "15.0"),
                new("net11.0-maccatalyst27.2", "maccatalyst", "17.0"),
                new("NET11.0-IOS27.2", "ios", "15.0"));

        // ── SWIFTBIND143: one binding lane per project ──
        // An Apple-framework target and an xcframework cannot share a project. The error has its
        // own code: SWIFTBIND011 is the consumer-side minimum-OS warning the synthesized and
        // generator-emitted consumer targets raise.

        [Fact]
        public void AppleFrameworkTargetWithSwiftFramework_FailsWithSwiftbind143()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var (output, exitCode) = RunTargetFrameworkGate("net10.0-ios", items:
                """<SwiftAppleFrameworkTarget Include="StoreKit" /><SwiftFramework Include="Vendor.xcframework" />""");

            Assert.True(exitCode != 0, $"Expected both lanes in one project to fail.\n{output}");
            Assert.Contains("error SWIFTBIND143", output);
            Assert.Contains("separate binding project", output);
            Assert.DoesNotContain("SWIFTBIND011", output);
        }

        [Theory]
        [InlineData("""<SwiftAppleFrameworkTarget Include="StoreKit" />""")]
        [InlineData("""<SwiftFramework Include="Vendor.xcframework" />""")]
        public void AppleFrameworkTargetOrSwiftFrameworkAlone_PassesTheLaneCheck(string items)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var (output, exitCode) = RunTargetFrameworkGate("net10.0-ios", items: items);

            Assert.True(exitCode == 0, $"Expected one binding lane to pass.\n{output}");
            Assert.DoesNotContain("SWIFTBIND143", output);
        }

        // The shipped Apple-framework template multi-targets all four Apple TFMs, so the
        // gate's real input for that shape is the per-slice global property, not the
        // <TargetFrameworks> list in the body.
        [Fact]
        public void TargetFrameworkGate_MultiTargeting_AcceptsSupportedInnerSlices() =>
            AssertTargetFrameworkGateAccepts(
                new("net10.0-ios", "ios", "15.0", InnerBuild: true),
                new("net11.0-maccatalyst27.2", "maccatalyst", "17.0", InnerBuild: true));

        [Fact]
        public void TargetFrameworkGate_MultiTargeting_RejectsAnInnerSliceBelowTheDotNetFloor()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var (output, exitCode) = RunTargetFrameworkGate(
                bodyTargetFramework: null,
                bodyTargetFrameworks: "net9.0-ios;net10.0-ios",
                innerBuildTargetFramework: "net9.0-ios");

            Assert.True(exitCode != 0, $"Expected the TFM gate to fail the inner slice.\n{output}");
            Assert.Contains("SWIFTBIND010", output);
            Assert.Contains("net10.0", output);
        }

        [Fact]
        public void TargetFrameworkGate_SelectsTargetSpecificDeploymentFloors() =>
            AssertTargetFrameworkGateAccepts(
                new("net10.0-macos26.0", "macos", "12.0"),
                new("net11.0-macos27.2", "macos", "14.0"),
                new("net10.0-maccatalyst26.0", "maccatalyst", "15.0"),
                new("net11.0-maccatalyst27.2", "maccatalyst", "17.0"),
                new("net11.0-ios27.2", "ios", "15.0"),
                new("net11.0-tvos27.2", "tvos", "15.0"));

        private sealed record TargetFrameworkCase(string Framework, string Platform, string Floor, bool InnerBuild = false);

        private void AssertTargetFrameworkGateAccepts(params TargetFrameworkCase[] cases)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var sdkTargets = Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var children = new XElement("ItemGroup");
            var expected = new List<string>();
            foreach (var testCase in cases)
            {
                var id = $"Case{expected.Count}-{testCase.Framework}";
                var directory = Directory.CreateDirectory(Path.Combine(_tempDir, id)).FullName;
                var child = Path.Combine(directory, id + ".proj");
                var frameworkProperty = testCase.InnerBuild
                    ? new XElement("TargetFrameworks", "net10.0-ios;net11.0-maccatalyst27.2")
                    : new XElement("TargetFramework", testCase.Framework);
                new XDocument(new XElement("Project",
                    new XElement("Import", new XAttribute("Project", "Sdk.props"), new XAttribute("Sdk", "Microsoft.NET.Sdk")),
                    new XElement("PropertyGroup", frameworkProperty),
                    new XElement("Import", new XAttribute("Project", sdkTargets)),
                    new XElement("Target", new XAttribute("Name", "Probe"),
                        new XAttribute("DependsOnTargets", "_ValidateSwiftPackageItems"),
                        new XElement("Message", new XAttribute("Importance", "high"),
                            new XAttribute("Text", "TFM_GATE|$(MSBuildProjectName)|$(TargetFramework)|$(_SwiftBindingPlatform)|$(SwiftAppleFrameworkMinDeploymentVersion)")))))
                    .Save(child);

                var projectItem = new XElement("Cases", new XAttribute("Include", child));
                if (testCase.InnerBuild)
                    projectItem.Add(new XElement("AdditionalProperties", $"TargetFramework={testCase.Framework}"));
                children.Add(projectItem);
                expected.Add($"TFM_GATE|{id}|{testCase.Framework}|{testCase.Platform}|{testCase.Floor}");
            }

            var driver = Path.Combine(_tempDir, "Driver.proj");
            new XDocument(new XElement("Project", children,
                new XElement("Target", new XAttribute("Name", "RunCases"),
                    new XElement("MSBuild", new XAttribute("Projects", "@(Cases)"), new XAttribute("Targets", "Probe"),
                        new XAttribute("ContinueOnError", "ErrorAndContinue")))))
                .Save(driver);

            var result = RunDotnet($"msbuild \"{driver}\" -t:RunCases -nologo -v:m");
            var output = result.StdOut + "\n" + result.StdErr;
            var receipts = result.StdOut.Split('\n').Select(line => line.Trim())
                .Where(line => line.StartsWith("TFM_GATE|", StringComparison.Ordinal)).ToArray();
            Assert.All(expected, receipt =>
                Assert.True(receipts.Contains(receipt, StringComparer.Ordinal), $"Missing receipt '{receipt}'.\n{output}"));
            Assert.Equal(expected.Order(StringComparer.Ordinal), receipts.Order(StringComparer.Ordinal));
            Assert.True(result.ExitCode == 0, output);
            Assert.DoesNotContain("SWIFTBIND010", output);
        }

        /// <summary>
        /// Every iOS, Mac Catalyst and tvOS binding (net10.0 and net11.0) collects its lowering receipt
        /// and routes its bridges from it by default, and every net11 binding collects one; other net10 targets neither pay for
        /// the extra swiftc pass nor gain toolchain lines in their fingerprint unless they ask. Routing
        /// needs a collected receipt and stands down when the project hands generation its own
        /// evidence. The toolchain joins the fingerprint whenever a receipt is collected or read.
        /// </summary>
        [Theory]
        [InlineData("net10.0-ios26.0", "", "", "", true, true, true)]
        [InlineData("net10.0-maccatalyst26.0", "", "", "", true, true, true)]
        [InlineData("net11.0-maccatalyst27.2", "", "", "", true, true, true)]
        [InlineData("net10.0-macos26.0", "", "", "", false, false, false)]
        [InlineData("net10.0-tvos26.0", "", "", "", true, true, true)]
        [InlineData("net11.0-ios27.2", "", "", "", true, true, true)]
        [InlineData("net11.0-tvos27.2", "", "", "", true, true, true)]
        [InlineData("net11.0-macos27.2", "", "", "", true, true, false)]
        [InlineData("net11.0-ios27.2", "false", "", "", false, false, false)]
        [InlineData("net10.0-ios26.0", "false", "", "", false, false, false)]
        [InlineData("net10.0-ios26.0", "True", "", "", true, true, true)]
        [InlineData("net10.0-ios26.0", "", "false", "", true, true, false)]
        [InlineData("net10.0-maccatalyst26.0", "", "false", "", true, true, false)]
        [InlineData("net10.0-maccatalyst26.0", "false", "", "", false, false, false)]
        [InlineData("net10.0-tvos26.0", "", "false", "", true, true, false)]
        [InlineData("net10.0-tvos26.0", "false", "", "", false, false, false)]
        [InlineData("net11.0-tvos27.2", "", "false", "", true, true, false)]
        [InlineData("net10.0-tvos26.0", "", "", "/evidence/receipt.json", true, true, false)]
        [InlineData("net10.0-macos26.0", "true", "true", "", true, true, true)]
        [InlineData("net10.0-ios26.0", "", "", "/evidence/receipt.json", true, true, false)]
        public void LoweringReceipt_IsCollectedAndRoutedForIosCatalystAndTvosByDefault_AndTheToolchainFingerprintedOnlyWhenOneIsUsed(
            string framework, string collect, string route, string evidence, bool collected, bool toolchain, bool routed)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var sdkTargetsPath = Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var project = Path.Combine(_tempDir, "Receipt.proj");
            File.WriteAllText(project, $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>{framework}</TargetFramework>
                    <SwiftCollectLoweringEvidence>{collect}</SwiftCollectLoweringEvidence>
                    <SwiftRouteBridges>{route}</SwiftRouteBridges>
                    <SwiftLoweringEvidence>{evidence}</SwiftLoweringEvidence>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="Probe"><Message Importance="high" Text="COLLECT=[$(_SwiftCollectLoweringEvidence)] TOOLCHAIN=[$(_SwiftFingerprintToolchain)] ROUTE=[$(_SwiftRouteBridges)] RECEIPT=[$(_SwiftLoweringReceipt)]" /></Target>
                </Project>
                """);
            var result = RunDotnet($"msbuild \"{project}\" -t:Probe -nologo -v:n");
            Assert.True(result.ExitCode == 0, result.StdOut + result.StdErr);
            Assert.Contains($"COLLECT=[{(collected ? "true" : "")}]", result.StdOut);
            Assert.Contains($"TOOLCHAIN=[{(toolchain ? "true" : "")}]", result.StdOut);
            Assert.Contains($"ROUTE=[{(routed ? "true" : "")}]", result.StdOut);
            Assert.Matches(@"RECEIPT=\[[^\]]*obj[/\\][^\]]*swift-binding/swift-lowering-receipt\.json\]", result.StdOut);
        }

        [Theory]
        [InlineData("net10.0-maccatalyst26.0", false, "all", "true")]
        [InlineData("net11.0-maccatalyst27.2", false, "", "")]
        [InlineData("net10.0-maccatalyst26.0", true, "all", "true")]
        [InlineData("net11.0-maccatalyst27.2", true, "", "")]
        public void EmittedConsumerTargets_ApplyMonoWorkaroundOnlyToNet10Consumers(
            string consumerFramework, bool projectReference, string interpreter, string useInterpreter)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Produce a legacy package and consume it from each framework. The consumer's
            // framework controls the engine workaround, independent of the producer's target.
            ConsumerTargetsEmitter.Emit(new ConsumerTargetsEmitterOptions
            {
                OutputDirectory = _tempDir,
                ModuleName = "Example",
                PackageId = "Example.Swift.MacCatalyst",
                EffectiveMinimumOSVersion = "15.0",
                HasWrapperXCFramework = false,
                PlatformInfo = PlatformInfoFactory.Create(ApplePlatform.MacCatalyst),
            }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            var targets = Path.Combine(_tempDir, "Example.Swift.MacCatalyst" +
                (projectReference ? ".ProjectReference.targets" : ".targets"));
            var project = Path.Combine(_tempDir, "Consumer.proj");
            File.WriteAllText(project, $"""
                <Project>
                  <PropertyGroup>
                    <TargetFramework>{consumerFramework}</TargetFramework>
                    <RuntimeIdentifier>maccatalyst-x64</RuntimeIdentifier>
                  </PropertyGroup>
                  <Import Project="{targets}" />
                  <Target Name="Probe"><Message Importance="high" Text="INTERPRETER=[$(MtouchInterpreter)] USE=[$(UseInterpreter)]" /></Target>
                </Project>
                """);
            var result = RunDotnet($"msbuild \"{project}\" -t:Probe -nologo -v:n");
            Assert.True(result.ExitCode == 0, result.StdOut + result.StdErr);
            Assert.Contains($"INTERPRETER=[{interpreter}] USE=[{useInterpreter}]", result.StdOut);
        }

        [Fact]
        public void Template_FrameworkChoiceScaffoldsSelectedTargetsAndKeepsNet10Default()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var template = Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Templates", "content", "swift-binding");
            var hive = Path.Combine(_tempDir, "template-hive");
            var installed = RunDotnet($"new install \"{template}\" --debug:custom-hive \"{hive}\"");
            Assert.True(installed.ExitCode == 0, installed.StdOut + installed.StdErr);
            var cases = new[]
            {
                (Arguments: "", Expected: "net10.0-ios"),
                (Arguments: "--framework net11.0 --platform ios", Expected: "net11.0-ios"),
                (Arguments: "--framework net11.0 --platform macos", Expected: "net11.0-macos"),
                (Arguments: "--framework net11.0 --platform tvos", Expected: "net11.0-tvos"),
                (Arguments: "--framework net11.0 --platform maccatalyst", Expected: "net11.0-maccatalyst"),
                (Arguments: "--appleFramework StoreKit", Expected: "net10.0-ios;net10.0-macos;net10.0-maccatalyst;net10.0-tvos"),
                (Arguments: "--framework net11.0 --appleFramework StoreKit", Expected: "net11.0-ios;net11.0-macos;net11.0-maccatalyst;net11.0-tvos"),
                // A framework that is not on every platform keeps only the ones named, in the
                // template's canonical order whatever order they were given in.
                (Arguments: "--appleFramework HealthKit --platform maccatalyst --platform ios", Expected: "net10.0-ios;net10.0-maccatalyst"),
                (Arguments: "--appleFramework CoreNFC --platform ios", Expected: "net10.0-ios"),
                (Arguments: "--framework net11.0 --platform tvos --platform macos", Expected: "net11.0-macos;net11.0-tvos"),
            };
            for (var index = 0; index < cases.Length; index++)
            {
                var destination = Path.Combine(_tempDir, "template-output-" + index);
                var created = RunDotnet($"new swift-binding -n Example -o \"{destination}\" {cases[index].Arguments} --debug:custom-hive \"{hive}\"");
                Assert.True(created.ExitCode == 0, created.StdOut + created.StdErr);
                var project = System.Xml.Linq.XDocument.Load(Path.Combine(destination, "Example.csproj"));
                var framework = project.Descendants().Single(e => e.Name.LocalName is "TargetFramework" or "TargetFrameworks");
                Assert.Equal(cases[index].Expected, framework.Value);
                // One target framework is TargetFramework; TargetFrameworks makes every build an
                // outer build.
                Assert.Equal(cases[index].Expected.Contains(';') ? "TargetFrameworks" : "TargetFramework", framework.Name.LocalName);
                Assert.Equal(cases[index].Arguments.Contains("--appleFramework"),
                    project.Descendants().Any(e => e.Name.LocalName == "SwiftAppleFrameworkTarget"));
            }
        }

        [Fact]
        public void Template_PlatformLimitedAppleFramework_ScaffoldsOnlyThePlatformsItIsOn()
        {
            // An Apple framework on iOS and tvOS only. Scaffolded for every platform, the macOS and
            // Mac Catalyst target frameworks would fail the build (SWIFTBIND013: not in that SDK), so
            // --platform must keep exactly the platforms named and drop the rest.
            const string appleFramework = "DeviceDiscoveryUI";
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            if (OperatingSystem.IsMacOS())
                AssertFrameworkIsOnlyOnIosAndTvos(appleFramework);

            var template = Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Templates", "content", "swift-binding");
            var hive = Path.Combine(_tempDir, "template-hive");
            var installed = RunDotnet($"new install \"{template}\" --debug:custom-hive \"{hive}\"");
            Assert.True(installed.ExitCode == 0, installed.StdOut + installed.StdErr);
            var cases = new[]
            {
                (Arguments: "--platform tvos", Element: "TargetFramework", Expected: "net10.0-tvos"),
                (Arguments: "--platform tvos --platform ios", Element: "TargetFrameworks", Expected: "net10.0-ios;net10.0-tvos"),
                (Arguments: "--framework net11.0 --platform ios --platform tvos", Element: "TargetFrameworks", Expected: "net11.0-ios;net11.0-tvos"),
            };
            for (var index = 0; index < cases.Length; index++)
            {
                var destination = Path.Combine(_tempDir, "platform-limited-" + index);
                var created = RunDotnet($"new swift-binding -n Example -o \"{destination}\" --appleFramework {appleFramework} {cases[index].Arguments} --debug:custom-hive \"{hive}\"");
                Assert.True(created.ExitCode == 0, created.StdOut + created.StdErr);
                var path = Path.Combine(destination, "Example.csproj");
                var project = System.Xml.Linq.XDocument.Load(path);

                var framework = Assert.Single(project.Descendants(), e => e.Name.LocalName is "TargetFramework" or "TargetFrameworks");
                Assert.Equal(cases[index].Element, framework.Name.LocalName);
                Assert.Equal(cases[index].Expected, framework.Value);
                var target = Assert.Single(project.Descendants(), e => e.Name.LocalName == "SwiftAppleFrameworkTarget");
                Assert.Equal(appleFramework, target.Attribute("Include")?.Value);

                // The dropped platforms leave no target framework behind anywhere in the project,
                // conditions included.
                var text = File.ReadAllText(path);
                Assert.DoesNotContain("-macos", text);
                Assert.DoesNotContain("-maccatalyst", text);
            }
        }

        // The test's premise, read from whichever SDKs are installed rather than assumed: the
        // framework ships in the iOS and tvOS SDKs and in neither the macOS SDK nor its Mac Catalyst
        // overlay. The template does not read the SDKs, so a missing one only narrows this check.
        private static void AssertFrameworkIsOnlyOnIosAndTvos(string name)
        {
            string? SdkPath(string sdk)
            {
                var result = RunProcess("xcrun", $"--sdk {sdk} --show-sdk-path");
                return result.ExitCode == 0 && result.StdOut.Trim().Length > 0 ? result.StdOut.Trim() : null;
            }
            bool Ships(string root) => Directory.Exists(Path.Combine(root, "System", "Library", "Frameworks", name + ".framework"));

            if (SdkPath("iphoneos") is { } ios)
                Assert.True(Ships(ios), $"{name} is in the iOS SDK");
            if (SdkPath("appletvos") is { } tvos)
                Assert.True(Ships(tvos), $"{name} is in the tvOS SDK");
            if (SdkPath("macosx") is { } mac)
            {
                Assert.False(Ships(mac), $"{name} is not in the macOS SDK");
                Assert.False(Ships(Path.Combine(mac, "System", "iOSSupport")), $"{name} is not in the Mac Catalyst SDK");
            }
        }

        [Fact]
        public void AppleFrameworkMissingFromThePlatformSdk_NamesTheTargetFrameworkToRemove()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            SkipUnless(OperatingSystem.IsMacOS(), "xcrun is macOS-only");
            var sdkTargetsPath = Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            // The real path resolution against the real macOS SDK, for a framework no SDK ships;
            // the target kind and platform are planted so the plain .NET SDK can evaluate it.
            WriteTestProject($"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftAppleFrameworkTarget Include="NoSuchPlatformKit" />
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftBindingTargetKind>AppleFramework</_SwiftBindingTargetKind>
                      <_SwiftBindingPlatform>macos</_SwiftBindingPlatform>
                    </PropertyGroup>
                  </Target>
                </Project>
                """);

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_ResolveAppleFrameworkPaths -nologo -v:n");

            Assert.NotEqual(0, result.ExitCode);
            // MSBuild repeats the error in its summary.
            var error = result.StdOut.Split('\n').First(line => line.Contains("error SWIFTBIND013"));
            Assert.Contains("'NoSuchPlatformKit' is not in the macos SDK", error);
            Assert.Contains("remove the 'net10.0' target framework from the project", error);
            Assert.Contains("--platform", error);
        }

        [Fact]
        public void RecordPlatformSdk_StampsTheSelectedSdkOnTheAssembly_AsACompileItem()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            SkipUnless(OperatingSystem.IsMacOS(), "xcrun is macOS-only");
            var expected = RunProcess("xcrun", "--sdk iphoneos --show-sdk-version");
            SkipUnless(expected.ExitCode == 0 && expected.StdOut.Trim().Length > 0, "no iOS SDK");
            var sdkTargetsPath = Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            // The platform is set directly so the plain .NET SDK evaluates the project without the iOS
            // workload; the target under test reads only it and the intermediate path.
            WriteTestProject($"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <_SwiftBindingPlatform>ios</_SwiftBindingPlatform>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="TestDump" DependsOnTargets="_RecordSwiftBindingPlatformSdk">
                    <Message Importance="high" Text="COMPILE=@(Compile->'%(Filename)%(Extension)')" />
                  </Target>
                </Project>
                """);

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");

            Assert.True(result.ExitCode == 0, result.StdOut + result.StdErr);
            Assert.Contains("Test.SwiftBindingsPlatformSdk.g.cs", result.StdOut);
            var record = Directory.GetFiles(_tempDir, "Test.SwiftBindingsPlatformSdk.g.cs", SearchOption.AllDirectories).Single();
            Assert.Contains($"AssemblyMetadataAttribute(\"SwiftBindings.PlatformSdk\", \"{expected.StdOut.Trim()}\")", File.ReadAllText(record));
            var image = SwiftTransitionManifestTests.Compile("Kit", File.ReadAllText(record) + "\npublic static class Kit { }");
            Assert.Equal(expected.StdOut.Trim(), Assert.Single(SwiftBindings.TransitionGate.SwiftWrapperIdentityCheck.ReadPlatformSdks(image)));
        }
    }

    /// <summary>The empty-DLL trap and the pure-ObjC pack shape.</summary>
    public sealed class SdkTargetsPackShapeTests : SdkTargetsBehaviorTestBase
    {
        // ── SWIFTBIND005: the empty-DLL trap (issue #43) ──
        // A project that carries an @(ObjcBindingApiDefinition) item but omits
        // <IsBindingProject>true</IsBindingProject> ships an empty (0-type) binding
        // assembly because bgen (engaged solely by IsBindingProject) never runs.
        // _ValidateObjCBindingProjectMode fails the build before CoreCompile so the
        // empty assembly is never produced. These tests exercise the REAL guard target
        // from Sdk.targets against temp projects that import Sdk.props/Sdk.targets.

        // Writes a temp project importing the real SDK with a configurable ObjC-binding
        // shape. Machinery-heavy targets are left untouched — the tests invoke only the
        // guard (or a stubbed CoreCompile), so discovery/generation never run.
        private void WriteObjcBindingModeProject(
            bool declareApiDefinition, bool isBindingProject, bool stubCoreCompile = false)
        {
            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var apiDefItem = declareApiDefinition
                ? """<ItemGroup><ObjcBindingApiDefinition Include="ApiDefinition.cs" /></ItemGroup>"""
                : "";
            var isBindingProp = isBindingProject
                ? "<IsBindingProject>true</IsBindingProject>"
                : "";
            // Wiring test only: no-op the real CoreCompile (which drops its restore/RAR
            // dependency chain, so no NuGet restore is needed) and the sibling pre-compile
            // hook _AssertSwiftBindingHookWiring (which would otherwise fire SWIFTBIND062
            // because _GenerateSwiftBindings never stamped here). What remains wired
            // BeforeTargets="CoreCompile" is the guard under test.
            var stubs = stubCoreCompile
                ? "<Target Name=\"CoreCompile\" />\n  <Target Name=\"_AssertSwiftBindingHookWiring\" />"
                : "";

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    {isBindingProp}
                  </PropertyGroup>
                  {apiDefItem}
                  <Import Project="{sdkTargetsPath}" />
                  {stubs}
                </Project>
                """;
            WriteTestProject(project);
        }

        [Fact]
        public void ObjCBindingApiDefinitionWithoutIsBindingProject_FailsWithSWIFTBIND005()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            WriteObjcBindingModeProject(declareApiDefinition: true, isBindingProject: false);

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingProjectMode -p:BuildingProject=true -nologo -v:n");

            Assert.NotEqual(0, result.ExitCode);
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.Contains("SWIFTBIND005", output);
            Assert.Contains("IsBindingProject", output);
        }

        [Fact]
        public void ObjCBindingApiDefinitionWithIsBindingProject_Passes()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // The healthy binding-project shape — and the exact shape of the mixed ObjC
            // companion (ObjcBindingApiDefinition present, IsBindingProject=true, no
            // SwiftFrameworkType). The guard must NOT fire here.
            WriteObjcBindingModeProject(declareApiDefinition: true, isBindingProject: true);

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingProjectMode -p:BuildingProject=true -nologo -v:n");

            Assert.True(result.ExitCode == 0,
                $"Guard fired for a valid binding project.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");
            Assert.DoesNotContain("SWIFTBIND005", result.StdOut + "\n" + result.StdErr);
        }

        [Fact]
        public void NoObjCBindingApiDefinition_Passes()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // No ObjC ApiDefinition at all (a plain Swift-ABI binding, minus IsBindingProject):
            // the guard keys off the item's presence, so it must stay inert.
            WriteObjcBindingModeProject(declareApiDefinition: false, isBindingProject: false);

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingProjectMode -p:BuildingProject=true -nologo -v:n");

            Assert.True(result.ExitCode == 0,
                $"Guard fired without an ObjcBindingApiDefinition item.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");
            Assert.DoesNotContain("SWIFTBIND005", result.StdOut + "\n" + result.StdErr);
        }

        [Fact]
        public void ObjCBindingApiDefinitionWithoutIsBindingProject_DesignTimeBuild_DoesNotFire()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // The misconfigured shape, but under a design-time build. The guard is gated on
            // the real-build idiom (DesignTimeBuild != true AND BuildingProject == true), so
            // it must stay silent — an IDE design-time build never ships the empty assembly.
            WriteObjcBindingModeProject(declareApiDefinition: true, isBindingProject: false);

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingProjectMode -p:BuildingProject=true -p:DesignTimeBuild=true -nologo -v:n");

            Assert.True(result.ExitCode == 0,
                $"Guard fired during a design-time build.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");
            Assert.DoesNotContain("SWIFTBIND005", result.StdOut + "\n" + result.StdErr);
        }

        [Fact]
        public void ObjCBindingApiDefinitionWithoutIsBindingProject_FiresBeforeCoreCompile()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // Wiring proof: with a no-op CoreCompile, requesting CoreCompile must still run
            // the guard (BeforeTargets="CoreCompile") and fail — so the empty assembly is
            // never produced. Catches a future rename of the CoreCompile anchor.
            WriteObjcBindingModeProject(declareApiDefinition: true, isBindingProject: false, stubCoreCompile: true);

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:CoreCompile -p:BuildingProject=true -nologo -v:n");

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("SWIFTBIND005", result.StdOut + "\n" + result.StdErr);
        }

        // ── SWIFTBIND074: pure-ObjC pack shape (the sidecar is the only native carrier) ──
        // A pure-ObjC binding ($(SwiftFrameworkType) == 'ObjC') packs no native/<tfm>/ and emits
        // no buildTransitive consumer .targets — the classic Microsoft.iOS binding sidecar
        // lib/<tfm>/$(AssemblyName).resources[.zip] carries the whole native payload, and the
        // consumer's ResolveNativeReferences extracts/embeds/signs it. That makes the sidecar
        // load-bearing and invisible: a pack whose sidecar is missing, or which lost a slice
        // the source xcframework had, restores clean and fails at the CONSUMER's link/dyld.
        // _ValidateObjCBindingPackShape fails the pack instead. SWIFTBIND038 cannot cover this
        // lane (it is gated on _SwiftBindingHasWrapperXCFramework, never true for pure-ObjC).
        //
        // The assertion is a MATCH against the source, not a fixed minimum: a vendor that ships
        // a device-only xcframework packs faithfully and must not trip the guard. These tests
        // pin both directions (lost slice fails; genuinely-partial source passes).
        // See src/docs/Design/objc-binding-consumption.md.

        // Writes a temp project that exercises the REAL guard: an ObjC-lane pack with one
        // bound xcframework. Discovery/metadata-import are stubbed to no-ops (the guard only
        // needs @(SwiftFramework), which is declared inline), so no generation ever runs.
        private void WriteObjCPackShapeProject(
            string frameworkName = "FixtureMap",
            string swiftFrameworkType = "ObjC",
            string targetFramework = "net10.0-ios",
            params string[] dependencyFrameworkNames)
        {
            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var deps = string.Concat(dependencyFrameworkNames.Select(d =>
                "\n                    <SwiftFrameworkDependency Include=\""
                + Path.Combine(_tempDir, d + ".xcframework") + "\" />"));

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>{targetFramework}</TargetFramework>
                    <SwiftFrameworkType>{swiftFrameworkType}</SwiftFrameworkType>
                    <IsPackable>true</IsPackable>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftFramework Include="{Path.Combine(_tempDir, frameworkName + ".xcframework")}" />{deps}
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ImportSwiftBindingMetadata" />
                </Project>
                """;
            WriteTestProject(project);
        }

        // $(TargetDir) for the temp project — where the build would drop Test.dll and,
        // next to it, the binding resource package the guard looks for.
        private string ObjCPackShapeOutputDir(string targetFramework = "net10.0-ios")
            => Path.Combine(_tempDir, "bin", "Debug", targetFramework);

        // The SOURCE xcframework the project binds, at the path WriteObjCPackShapeProject
        // declares. Its slice directories are what the sidecar is matched against.
        private void StageSourceXcframework(string frameworkName, params string[] sliceIds)
        {
            var root = Path.Combine(_tempDir, frameworkName + ".xcframework");
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "Info.plist"), "<plist/>");   // must be ignored: not a slice
            foreach (var slice in sliceIds)
            {
                var sliceDir = Path.Combine(root, slice, frameworkName + ".framework");
                Directory.CreateDirectory(sliceDir);
                File.WriteAllText(Path.Combine(sliceDir, frameworkName), "not-a-real-macho");
            }
        }

        // Empties the sidecar staging dir (one sidecar can carry several xcframeworks —
        // _CreateBindingResourcePackage packs every @(NativeReference) into the same one).
        private string ResetSidecarStaging()
        {
            var staging = Path.Combine(_tempDir, "sidecar-staging");
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            Directory.CreateDirectory(staging);
            return staging;
        }

        // Lays out <framework>.xcframework/<slice>/... under an existing staging dir.
        private void AddSidecarFramework(string staging, string frameworkName, params string[] sliceIds)
        {
            foreach (var slice in sliceIds)
            {
                var sliceDir = Path.Combine(
                    staging, frameworkName + ".xcframework", slice, frameworkName + ".framework");
                Directory.CreateDirectory(sliceDir);
                File.WriteAllText(Path.Combine(sliceDir, frameworkName), "not-a-real-macho");
            }
        }

        // Single-framework convenience: reset + add, returning the staging dir.
        private string StageSidecarPayload(string frameworkName, params string[] sliceIds)
        {
            var staging = ResetSidecarStaging();
            AddSidecarFramework(staging, frameworkName, sliceIds);
            return staging;
        }

        private void ZipSidecar(string staging, string targetFramework)
        {
            var outDir = ObjCPackShapeOutputDir(targetFramework);
            Directory.CreateDirectory(outDir);
            var zip = Path.Combine(outDir, "Test.resources.zip");
            if (File.Exists(zip)) File.Delete(zip);
            System.IO.Compression.ZipFile.CreateFromDirectory(staging, zip);
        }

        private void WriteSidecarZip(string targetFramework, string frameworkName, params string[] sliceIds)
            => ZipSidecar(StageSidecarPayload(frameworkName, sliceIds), targetFramework);

        [Fact]
        public void ObjCPack_WithoutBindingResourcePackage_FailsWithSWIFTBIND074()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // No sidecar at all: the nupkg would ship managed-only.
            WriteObjCPackShapeProject();
            StageSourceXcframework("FixtureMap", "ios-arm64", "ios-arm64_x86_64-simulator");

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingPackShape -nologo -v:n");

            Assert.NotEqual(0, result.ExitCode);
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.Contains("SWIFTBIND074", output);
            Assert.Contains("missing its native payload", output);
        }

        [Fact]
        public void ObjCPack_SidecarCarriesEverySourceSlice_Passes()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // The healthy vendor shape. The simulator slice carries the VENDOR spelling
            // (ios-arm64_x86_64-simulator), never the wrapper convention ios-arm64-simulator —
            // the guard compares slice ids verbatim against the source and assumes no shape.
            WriteObjCPackShapeProject();
            StageSourceXcframework("FixtureMap", "ios-arm64", "ios-arm64_x86_64-simulator");
            WriteSidecarZip("net10.0-ios", "FixtureMap", "ios-arm64", "ios-arm64_x86_64-simulator");

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingPackShape -nologo -v:n");

            Assert.True(result.ExitCode == 0,
                $"Guard fired on a healthy sidecar.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");
            Assert.DoesNotContain("SWIFTBIND074", result.StdOut + "\n" + result.StdErr);
        }

        [Fact]
        public void ObjCPack_SidecarLostASourceSlice_FailsWithSWIFTBIND074()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // The defect this guard exists for: the source has both slices, the packed copy
            // kept only one. Names the exact slice so the copy step is findable.
            WriteObjCPackShapeProject();
            StageSourceXcframework("FixtureMap", "ios-arm64", "ios-arm64_x86_64-simulator");
            WriteSidecarZip("net10.0-ios", "FixtureMap", "ios-arm64");

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingPackShape -nologo -v:n");

            Assert.NotEqual(0, result.ExitCode);
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.Contains("SWIFTBIND074", output);
            Assert.Contains("FixtureMap/ios-arm64_x86_64-simulator:missing-from-sidecar", output);
        }

        [Fact]
        public void ObjCPack_DeviceOnlySourceXcframework_Passes()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // A vendor legitimately shipping a device-only (or otherwise partial) xcframework
            // is packed faithfully. The guard asserts a MATCH, never a two-slice minimum, so
            // this must not fire — the same reasoning covers macOS/Mac Catalyst, which have
            // no simulator slice to lose.
            WriteObjCPackShapeProject();
            StageSourceXcframework("FixtureMap", "ios-arm64");
            WriteSidecarZip("net10.0-ios", "FixtureMap", "ios-arm64");

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingPackShape -nologo -v:n");

            Assert.True(result.ExitCode == 0,
                $"Guard demanded slices the source xcframework never had.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");
            Assert.DoesNotContain("SWIFTBIND074", result.StdOut + "\n" + result.StdErr);
        }

        [Fact]
        public void ObjCPack_SidecarMissingTheBoundFramework_FailsWithSWIFTBIND074()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // A sidecar exists but carries a different xcframework — the per-framework
            // check is what catches a partially-wired @(NativeReference) set.
            WriteObjCPackShapeProject();
            StageSourceXcframework("FixtureMap", "ios-arm64", "ios-arm64_x86_64-simulator");
            WriteSidecarZip("net10.0-ios", "SomethingElse", "ios-arm64", "ios-arm64_x86_64-simulator");

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingPackShape -nologo -v:n");

            Assert.NotEqual(0, result.ExitCode);
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.Contains("SWIFTBIND074", output);
            Assert.Contains("FixtureMap:absent", output);
        }

        [Fact]
        public void ObjCPack_UnreadableSourceXcframework_ChecksPresenceOnly()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // No source xcframework on disk at pack time: there is nothing to match against,
            // so the per-slice comparison is skipped rather than guessed. Sidecar presence is
            // still asserted (the framework IS in the sidecar here, so this passes).
            WriteObjCPackShapeProject();
            WriteSidecarZip("net10.0-ios", "FixtureMap", "ios-arm64");

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingPackShape -nologo -v:n");

            Assert.True(result.ExitCode == 0,
                $"Guard fired with no source xcframework to compare against.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");
            Assert.DoesNotContain("SWIFTBIND074", result.StdOut + "\n" + result.StdErr);
        }

        [Fact]
        public void ObjCPack_UncompressedSidecarDirectory_Passes()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // $(CompressBindingResourcePackage) defaults to 'auto', so the workload may emit
            // a .resources DIRECTORY instead of a .resources.zip. Both shapes must validate.
            WriteObjCPackShapeProject();
            StageSourceXcframework("FixtureMap", "ios-arm64", "ios-arm64_x86_64-simulator");
            var staging = StageSidecarPayload("FixtureMap", "ios-arm64", "ios-arm64_x86_64-simulator");
            var resourcesDir = Path.Combine(ObjCPackShapeOutputDir(), "Test.resources");
            Directory.CreateDirectory(Path.GetDirectoryName(resourcesDir)!);
            Directory.Move(staging, resourcesDir);

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingPackShape -nologo -v:n");

            Assert.True(result.ExitCode == 0,
                $"Guard fired on a healthy uncompressed sidecar.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");
            Assert.DoesNotContain("SWIFTBIND074", result.StdOut + "\n" + result.StdErr);
        }

        [Fact]
        public void ObjCPack_DependencyXcframeworkMissingFromSidecar_FailsWithSWIFTBIND074()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // _CreateBindingResourcePackage packs EVERY @(NativeReference) into one sidecar,
            // and _ResolveSwiftNativeReferences promotes each existing @(SwiftFrameworkDependency)
            // to a NativeReference. So the guard must check the dependency frameworks too —
            // checking only the primary would let a multi-native pack drop one and stay green.
            WriteObjCPackShapeProject(dependencyFrameworkNames: new[] { "Extra" });
            StageSourceXcframework("FixtureMap", "ios-arm64", "ios-arm64_x86_64-simulator");
            StageSourceXcframework("Extra", "ios-arm64");
            var staging = StageSidecarPayload("FixtureMap", "ios-arm64", "ios-arm64_x86_64-simulator");
            ZipSidecar(staging, "net10.0-ios");   // Extra deliberately not staged

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingPackShape -nologo -v:n");

            Assert.NotEqual(0, result.ExitCode);
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.Contains("SWIFTBIND074", output);
            Assert.Contains("Extra:absent", output);
        }

        [Fact]
        public void ObjCPack_FrameworkNameWithDots_IsMatchedLiterally()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // The framework name is a plain string, never a regex: 'Foo.Bar' must not be
            // satisfied by a sidecar entry 'FooXBar.xcframework/…'. (A grep-based matcher
            // treated the '.' as "any character" and passed this.)
            WriteObjCPackShapeProject(frameworkName: "Foo.Bar");
            StageSourceXcframework("Foo.Bar", "ios-arm64");
            WriteSidecarZip("net10.0-ios", "FooXBar", "ios-arm64");

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingPackShape -nologo -v:n");

            Assert.NotEqual(0, result.ExitCode);
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.Contains("SWIFTBIND074", output);
            Assert.Contains("Foo.Bar:absent", output);
        }

        [Fact]
        public void ObjCPack_FrameworkNameWithSpaces_IsNotWordSplit()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // Paths and slice ids are quoted/globbed in the guard's shell pass, so a space
            // anywhere in the path cannot split into two bogus "frameworks". The lost slice
            // must still be reported with the full name.
            WriteObjCPackShapeProject(frameworkName: "My Framework");
            StageSourceXcframework("My Framework", "ios-arm64", "ios-arm64_x86_64-simulator");
            WriteSidecarZip("net10.0-ios", "My Framework", "ios-arm64");

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingPackShape -nologo -v:n");

            Assert.NotEqual(0, result.ExitCode);
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.Contains("SWIFTBIND074", output);
            Assert.Contains("My Framework/ios-arm64_x86_64-simulator:missing-from-sidecar", output);
        }

        [Fact]
        public void ObjCPack_StaleEmptyZipBesideHealthyDirectory_Passes()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // $(CompressBindingResourcePackage) can flip between builds, and an interrupted
            // compress can leave an empty Test.resources.zip next to a healthy
            // Test.resources/. Both shapes are read and unioned, so the real payload wins —
            // preferring the zip would fail a pack that is fine.
            WriteObjCPackShapeProject();
            StageSourceXcframework("FixtureMap", "ios-arm64", "ios-arm64_x86_64-simulator");
            var staging = StageSidecarPayload("FixtureMap", "ios-arm64", "ios-arm64_x86_64-simulator");
            var outDir = ObjCPackShapeOutputDir();
            Directory.CreateDirectory(outDir);
            Directory.Move(staging, Path.Combine(outDir, "Test.resources"));
            var emptyStaging = ResetSidecarStaging();
            System.IO.Compression.ZipFile.CreateFromDirectory(
                emptyStaging, Path.Combine(outDir, "Test.resources.zip"));

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingPackShape -nologo -v:n");

            Assert.True(result.ExitCode == 0,
                $"Stale empty zip masked a healthy sidecar directory.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");
            Assert.DoesNotContain("SWIFTBIND074", result.StdOut + "\n" + result.StdErr);
        }

        [Fact]
        public void ObjCPack_EmptySidecarZip_FailsAsMissingPayload()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // An empty sidecar carries no native at all — same consumer outcome as no
            // sidecar, so it takes the missing-payload message rather than a per-framework one.
            WriteObjCPackShapeProject();
            StageSourceXcframework("FixtureMap", "ios-arm64");
            var outDir = ObjCPackShapeOutputDir();
            Directory.CreateDirectory(outDir);
            System.IO.Compression.ZipFile.CreateFromDirectory(
                ResetSidecarStaging(), Path.Combine(outDir, "Test.resources.zip"));

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingPackShape -nologo -v:n");

            Assert.NotEqual(0, result.ExitCode);
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.Contains("SWIFTBIND074", output);
            Assert.Contains("missing its native payload", output);
        }

        [Fact]
        public void SwiftLanePack_ObjCPackShapeGuard_StaysInert()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // Swift/mixed packs carry their native under native/<tfm>/ and wire it through a
            // packed consumer .targets — they have no sidecar and must not trip this guard.
            WriteObjCPackShapeProject(swiftFrameworkType: "Swift");
            StageSourceXcframework("FixtureMap", "ios-arm64", "ios-arm64_x86_64-simulator");

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" " +
                "-t:_ValidateObjCBindingPackShape -nologo -v:n");

            Assert.True(result.ExitCode == 0,
                $"ObjC-lane guard fired on the Swift lane.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");
            Assert.DoesNotContain("SWIFTBIND074", result.StdOut + "\n" + result.StdErr);
        }
    }

    /// <summary>Dependency resolution, the declared-dependency guard, cross-module ObjC companions and the wiring tripwires.</summary>
    public sealed class SdkTargetsDependencyTests : SdkTargetsBehaviorTestBase
    {
        // ── Auto-detected dependency resolution behavioral tests ──

        [Theory]
        [InlineData(false, false, false)]
        // The user references the sibling only for build order: an ordinary reference is not added beside it.
        [InlineData(true, false, true)]
        // The sibling supplies a declared dependency whose file name is not the module name.
        [InlineData(true, true, false)]
        public void ResolveAutoDetectedDeps_FindsSiblingProject_InjectsProjectReference(
            bool buildOrderOnly, bool declared, bool warns)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Resolution now runs in the generator's --resolve-auto-deps verb (Finding 1),
            // so this is an end-to-end test of verb + SDK wiring and needs the real generator.
            var generatorDir = RealGeneratorDir.Value;
            SkipUnless(generatorDir != null, "built Swift.Bindings.dll not found");

            // Create a "dependency" sibling project directory
            var siblingDir = Path.Combine(_tempDir, "PaymentSdkCore.Swift.iOS");
            Directory.CreateDirectory(siblingDir);
            File.WriteAllText(Path.Combine(siblingDir, "PaymentSdkCore.Swift.iOS.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");

            // Create fake xcframework inside a "binding project" directory
            var bindingDir = Path.Combine(_tempDir, "PaymentSdkSheet.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var fakeXcfw = Path.Combine(bindingDir, "PaymentSdkSheet.xcframework");
            Directory.CreateDirectory(fakeXcfw);

            // Create binding-metadata.props with dependency pointing near the sibling
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            // The xcframework path is inside bindingDir, so grandparent is _tempDir,
            // and peer subdirectory search will find _tempDir/PaymentSdkCore.Swift.iOS/PaymentSdkCore.Swift.iOS.csproj
            var depsValue = $"PaymentSdkCore|PaymentSdkCore.Swift.iOS|25.6.2|{fakeXcfw}";
            var metadataProps = $"""
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingPackageVersion>1.0.0</_SwiftBindingPackageVersion>
                    <_SwiftBindingMinimumOSVersion>15.0</_SwiftBindingMinimumOSVersion>
                    <_SwiftBindingModuleName>PaymentSdkSheet</_SwiftBindingModuleName>
                    <_SwiftBindingIsVersionPlaceholder>False</_SwiftBindingIsVersionPlaceholder>
                    <_SwiftBindingHasWrapperXCFramework>False</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingWrapperModuleName>PaymentSdkSheetSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingWrapperSliceCount>0</_SwiftBindingWrapperSliceCount>
                    <_SwiftBindingDependencies>{depsValue}</_SwiftBindingDependencies>
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), metadataProps);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // Project imports real Sdk.targets, overrides targets that need real xcframework,
            // and has a TestDump target that outputs ProjectReference items.
            // _SwiftBindingIntermediateDir must be set AFTER the Sdk.targets import because
            // Sdk.targets redefines it from $(IntermediateOutputPath) which would overwrite our value.
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  {(buildOrderOnly ? """<ItemGroup><ProjectReference Include="../PaymentSdkCore.Swift.iOS/PaymentSdkCore.Swift.iOS.csproj" ReferenceOutputAssembly="false" /></ItemGroup>""" : "")}
                  {(declared ? """<ItemGroup><SwiftFrameworkDependency Include="../PaymentSdkCore.Swift.iOS/VendorCore.xcframework" /></ItemGroup>""" : "")}
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                    <_SwiftBindingGeneratorDir>{generatorDir}</_SwiftBindingGeneratorDir>
                  </PropertyGroup>
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_GenerateSwiftBindings" />
                  <Target Name="TestDump"
                          DependsOnTargets="_ImportSwiftBindingMetadata;_ResolveSwiftAutoDetectedDependencies">
                    <Message Importance="High" Text="PROJREF_ITEM:%(ProjectReference.Identity)" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"_ResolveSwiftAutoDetectedDependencies test failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            var output = result.StdOut + "\n" + result.StdErr;
            var injected = "PROJREF_ITEM:" + Path.Combine(siblingDir, "PaymentSdkCore.Swift.iOS.csproj");
            Assert.Equal(!buildOrderOnly, output.Contains(injected, StringComparison.Ordinal));
            Assert.Equal(warns, output.Contains("warning SWIFTBIND080", StringComparison.Ordinal));
        }

        [Fact]
        public void ResolveAutoDetectedDeps_NoSibling_EmitsSwiftBind080()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var generatorDir = RealGeneratorDir.Value;
            SkipUnless(generatorDir != null, "built Swift.Bindings.dll not found");

            // No sibling project exists anywhere — the verb must emit a WARN| record, which
            // the SDK surfaces as SWIFTBIND080. Exercises the FROZEN WARN branch end-to-end.
            var bindingDir = Path.Combine(_tempDir, "PaymentSdkSheet.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var fakeXcfw = Path.Combine(bindingDir, "PaymentSdkSheet.xcframework");
            Directory.CreateDirectory(fakeXcfw);
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            var depsValue = $"MissingCore|MissingCore.Swift.iOS|9.9.9|{fakeXcfw}";
            var metadataProps = $"""
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingPackageVersion>1.0.0</_SwiftBindingPackageVersion>
                    <_SwiftBindingMinimumOSVersion>15.0</_SwiftBindingMinimumOSVersion>
                    <_SwiftBindingModuleName>PaymentSdkSheet</_SwiftBindingModuleName>
                    <_SwiftBindingIsVersionPlaceholder>False</_SwiftBindingIsVersionPlaceholder>
                    <_SwiftBindingHasWrapperXCFramework>False</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingWrapperModuleName>PaymentSdkSheetSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingWrapperSliceCount>0</_SwiftBindingWrapperSliceCount>
                    <_SwiftBindingDependencies>{depsValue}</_SwiftBindingDependencies>
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), metadataProps);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                    <_SwiftBindingGeneratorDir>{generatorDir}</_SwiftBindingGeneratorDir>
                  </PropertyGroup>
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_GenerateSwiftBindings" />
                  <Target Name="TestDump"
                          DependsOnTargets="_ImportSwiftBindingMetadata;_ResolveSwiftAutoDetectedDependencies">
                    <Message Importance="High" Text="PROJREF_ITEM:%(ProjectReference.Identity)" />
                  </Target>
                </Project>
                """;
            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            // SWIFTBIND080 is a Warning, not an Error, so the build still succeeds.
            var result = RunDotnet($"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.True(result.ExitCode == 0,
                $"WARN-path test failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");
            Assert.Contains("SWIFTBIND080", output);

            // The guidance names the OBSERVED module, and must NOT name the SYNTHESIZED package id.
            // `MissingCore.Swift.iOS` is what `GetEffectivePackageId` invents when an auto-detected
            // dependency has no PackageId of its own — telling the user to PackageReference it sends
            // them after a package that was never published. Assert on the warning's own line so the
            // MSBuild echo of the --auto-dep-spec Exec command line (which does carry the raw record)
            // cannot make this vacuously pass or fail.
            var warningLine = (result.StdOut + "\n" + result.StdErr)
                .Split('\n')
                .FirstOrDefault(l => l.Contains("SWIFTBIND080", StringComparison.Ordinal));
            Assert.NotNull(warningLine);
            Assert.Contains("Swift module 'MissingCore'", warningLine!);
            Assert.DoesNotContain("MissingCore.Swift.iOS", warningLine!);
            Assert.Contains("id of the package that ships MissingCore", output);
        }

        // ── Declared-dependency managed-reference guard (SWIFTBIND081) ──
        // SwiftFrameworkDependency is native-only: it resolves the dependency's xcframework
        // for generation and injects no managed reference. SWIFTBIND080 covers the
        // auto-detected half of the problem but is deduped against explicit declarations,
        // so a declared dependency whose C# types reach the generated code failed with a
        // bare CS0246 in code the consumer never wrote. These pin the guard that replaces it.

        /// <summary>
        /// Runs the declared-dependency guard over a hand-written SwiftFrameworkDependency set
        /// and returns (exitCode, combined output).
        /// </summary>
        private (int ExitCode, string Output) RunDeclaredDependencyGuard(string itemsXml, string dirName)
        {
            // The guard asks the generator's inspect-dependencies verb for each dependency's
            // linkage and each referenced project's package id, so it needs the real generator.
            var generatorDir = RealGeneratorDir.Value;
            SkipUnless(generatorDir != null, "built Swift.Bindings.dll not found");
            var bindingDir = Path.Combine(_tempDir, dirName);
            Directory.CreateDirectory(bindingDir);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                {itemsXml}
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <!-- Common.CurrentVersion.targets resets BuildingProject to false at
                         evaluation; the real value is set by the BuildOnlySettings target,
                         which a direct -t: invocation never reaches. Set it AFTER the import
                         so the guard sees the real-build value it gates on. -->
                    <BuildingProject>true</BuildingProject>
                    <_SwiftBindingGeneratorDir>{generatorDir}</_SwiftBindingGeneratorDir>
                  </PropertyGroup>
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_GenerateSwiftBindings" />
                  <Target Name="TestGuard"
                          DependsOnTargets="_AssertSwiftFrameworkDependencyManagedReference">
                    <Message Importance="High" Text="GUARD_RAN" />
                  </Target>
                </Project>
                """;
            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:TestGuard -nologo -v:n");
            return (result.ExitCode, result.StdOut + "\n" + result.StdErr);
        }

        [Fact]
        public void DeclaredDependency_NoManagedReference_FailsWithSwiftBind081()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var (exitCode, output) = RunDeclaredDependencyGuard(
                """    <SwiftFrameworkDependency Include="/tmp/PaymentSdkCore.xcframework" PackageId="PaymentSdkCore" PackageVersion="1.2.3" />""",
                "GuardMissingRef");

            Assert.True(exitCode != 0, $"Expected SWIFTBIND081 failure.\n{output}");
            Assert.Contains("SWIFTBIND081", output);
            Assert.Contains("PaymentSdkCore", output);
        }

        [Theory]
        // A PackageReference on the declared PackageId is the NuGet-consumption pairing.
        [InlineData("""    <PackageReference Include="PaymentSdkCore" Version="1.2.3" />""", "GuardPackageRef")]
        // A local source build references the generated binding project, whose file name is
        // {PackageId}.Swift.{Platform} — the guard must accept the leading segment.
        [InlineData("""    <ProjectReference Include="../PaymentSdkCore/PaymentSdkCore.Swift.iOS.csproj" />""", "GuardProjectRef")]
        // A ProjectReference named exactly for the package id also satisfies it.
        [InlineData("""    <ProjectReference Include="../PaymentSdkCore/PaymentSdkCore.csproj" />""", "GuardPlainProjectRef")]
        public void DeclaredDependency_WithManagedReference_Passes(string managedRefXml, string dirName)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var (exitCode, output) = RunDeclaredDependencyGuard(
                """    <SwiftFrameworkDependency Include="/tmp/PaymentSdkCore.xcframework" PackageId="PaymentSdkCore" PackageVersion="1.2.3" />"""
                    + "\n" + managedRefXml,
                dirName);

            Assert.True(exitCode == 0, $"Guard should accept a satisfied dependency.\n{output}");
            Assert.DoesNotContain("SWIFTBIND081", output);
            Assert.Contains("GUARD_RAN", output);
        }

        [Theory]
        // A DOTTED PackageId is the normal shape for the Apple supplement family, and it breaks
        // both of the guard's original identities: the generated binding project is still
        // {PackageId}.Swift.{Platform}, so the whole file name carries an extra tail and the
        // leading dot segment ("SwiftBindings") is only the first of three id segments. Neither
        // equals the id, so a correctly-wired project failed with SWIFTBIND081.
        [InlineData("""    <ProjectReference Include="../Matter/SwiftBindings.Apple.Matter.Swift.iOS.csproj" />""", "GuardDottedProjectRef")]
        // Exact-name ProjectReference and PackageReference are unaffected by the segment count;
        // pinned alongside so a future narrowing of the match cannot pass on the generated-name
        // case alone.
        [InlineData("""    <ProjectReference Include="../Matter/SwiftBindings.Apple.Matter.csproj" />""", "GuardDottedPlainProjectRef")]
        [InlineData("""    <PackageReference Include="SwiftBindings.Apple.Matter" Version="1.2.3" />""", "GuardDottedPackageRef")]
        public void DeclaredDependency_DottedPackageId_WithManagedReference_Passes(string managedRefXml, string dirName)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var (exitCode, output) = RunDeclaredDependencyGuard(
                """    <SwiftFrameworkDependency Include="/tmp/Matter.xcframework" PackageId="SwiftBindings.Apple.Matter" PackageVersion="1.2.3" />"""
                    + "\n" + managedRefXml,
                dirName);

            Assert.True(exitCode == 0, $"Guard should accept a satisfied dotted-id dependency.\n{output}");
            Assert.DoesNotContain("SWIFTBIND081", output);
            Assert.Contains("GUARD_RAN", output);
        }

        /// <summary>
        /// The dotted-id acceptance above must come from matching the id, not from the widened
        /// identity set accepting anything: an unrelated managed reference still fails.
        /// </summary>
        [Fact]
        public void DeclaredDependency_DottedPackageId_UnrelatedReference_StillFailsWithSwiftBind081()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var (exitCode, output) = RunDeclaredDependencyGuard(
                """    <SwiftFrameworkDependency Include="/tmp/Matter.xcframework" PackageId="SwiftBindings.Apple.Matter" PackageVersion="1.2.3" />"""
                    + "\n" + """    <ProjectReference Include="../Other/SwiftBindings.Apple.HomeKit.Swift.iOS.csproj" />""",
                "GuardDottedUnrelatedRef");

            Assert.True(exitCode != 0, $"Expected SWIFTBIND081 failure.\n{output}");
            Assert.Contains("SWIFTBIND081", output);
            Assert.Contains("SwiftBindings.Apple.Matter", output);
        }

        [Theory]
        // NativeOnly is the documented opt-out for a dependency that only needs linkage.
        [InlineData("""    <SwiftFrameworkDependency Include="/tmp/PaymentSdkCore.xcframework" PackageId="PaymentSdkCore" NativeOnly="true" />""", "GuardNativeOnly")]
        // Without a PackageId the item declares no NuGet identity to pair with, so the
        // guard has nothing to assert — the auto-detection path owns that case.
        [InlineData("""    <SwiftFrameworkDependency Include="/tmp/PaymentSdkCore.xcframework" />""", "GuardNoPackageId")]
        public void DeclaredDependency_OutOfScope_Passes(string dependencyXml, string dirName)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var (exitCode, output) = RunDeclaredDependencyGuard(dependencyXml, dirName);

            Assert.True(exitCode == 0, $"Guard should not fire for an out-of-scope declaration.\n{output}");
            Assert.DoesNotContain("SWIFTBIND081", output);
            Assert.Contains("GUARD_RAN", output);
        }

        // ── Cross-module ObjC companion surfacing behavioral tests ──
        // A mixed (ObjC+Swift) binding builds a separate ObjC companion assembly that does not
        // flow transitively across a ProjectReference. GetSwiftObjCCompanionAssembly exposes it
        // and _ReferenceCrossModuleObjCCompanions injects it into a dependent's compile.

        [Fact]
        public void GetSwiftObjCCompanionAssembly_MixedBinding_ReturnsCompanionAssemblyPath()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // A mixed binding's GetSwiftObjCCompanionAssembly must run the real
            // _BuildMixedObjCCompanion and return the built companion assembly path. Plant a
            // buildable companion csproj + a Mixed binding-metadata.props in the intermediate
            // dir, then query the target.
            var intermediateDir = Path.Combine(_tempDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            File.WriteAllText(Path.Combine(intermediateDir, "Companion.ObjC.iOS.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <AssemblyName>Companion.ObjC.iOS</AssemblyName>
                    <GenerateAssemblyInfo>false</GenerateAssemblyInfo>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(intermediateDir, "Companion.cs"),
                "namespace Companion { public class Marker { } }");
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingFrameworkType>Mixed</_SwiftBindingFrameworkType>
                    <_SwiftBindingObjCProjectName>Companion.ObjC.iOS.csproj</_SwiftBindingObjCProjectName>
                  </PropertyGroup>
                </Project>
                """);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            // _SwiftBindingIntermediateDir is set AFTER the Sdk.targets import because Sdk.targets
            // redefines it from $(IntermediateOutputPath), which would overwrite our value.
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="DumpCompanion" DependsOnTargets="GetSwiftObjCCompanionAssembly">
                    <Message Importance="high" Text="COMPANIONLIST:[@(_SwiftBindingCompanionBuildOutput)]" />
                  </Target>
                </Project>
                """;
            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:DumpCompanion -nologo -v:n");
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.True(result.ExitCode == 0,
                $"GetSwiftObjCCompanionAssembly (mixed) failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");
            Assert.Contains("Companion.ObjC.iOS.dll", output);
        }

        [Fact]
        public void GetSwiftObjCCompanionAssembly_NonMixedBinding_ReturnsNoCompanion()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // A pure-Swift binding declares no companion: _BuildMixedObjCCompanion sets
            // HasCompanion=false and skips its MSBuild calls, so GetSwiftObjCCompanionAssembly
            // returns an empty item set (no spurious cross-module Reference downstream).
            var intermediateDir = Path.Combine(_tempDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingFrameworkType>Swift</_SwiftBindingFrameworkType>
                  </PropertyGroup>
                </Project>
                """);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="DumpCompanion" DependsOnTargets="GetSwiftObjCCompanionAssembly">
                    <Message Importance="high" Text="COMPANIONLIST:[@(_SwiftBindingCompanionBuildOutput)]" />
                  </Target>
                </Project>
                """;
            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:DumpCompanion -nologo -v:n");
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.True(result.ExitCode == 0,
                $"GetSwiftObjCCompanionAssembly (non-mixed) failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");
            Assert.Contains("COMPANIONLIST:[]", output);
        }

        [Fact]
        public void ReferenceCrossModuleObjCCompanions_MixedSiblingProjectReference_InjectsPrivateReference()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // A consumer with a ProjectReference to a mixed sibling must surface that sibling's
            // ObjC companion as a private (copy-local) managed Reference. The sibling exposes
            // GetSwiftObjCCompanionAssembly (a lightweight stand-in returning a known path);
            // _ReferenceCrossModuleObjCCompanions queries it and injects <Reference Private=true>.
            // A '.ObjC.'-named ProjectReference (a companion csproj itself) must be excluded and
            // never queried. ResolveProjectReferences and the Swift codegen hooks are stubbed so
            // the test exercises only the injection logic without a full sibling build.
            var companionDll = Path.Combine(_tempDir, "XModCompanion.ObjC.iOS.dll");
            File.WriteAllText(companionDll, "");

            var producerDir = Path.Combine(_tempDir, "Producer");
            Directory.CreateDirectory(producerDir);
            var producerCsproj = Path.Combine(producerDir, "Producer.csproj");
            // No-op Build/GetTargetPath so the SDK's sibling-prep MSBuild calls
            // (_BuildSiblingSwiftBindingDeps) succeed against this mock project.
            File.WriteAllText(producerCsproj, $"""
                <Project>
                  <Target Name="Build" />
                  <Target Name="GetTargetPath" />
                  <Target Name="GetSwiftObjCCompanionAssembly" Returns="@(_Out)">
                    <ItemGroup><_Out Include="{companionDll}" /></ItemGroup>
                  </Target>
                </Project>
                """);

            var excludedDir = Path.Combine(_tempDir, "Excluded");
            Directory.CreateDirectory(excludedDir);
            var excludedCsproj = Path.Combine(excludedDir, "Producer.ObjC.iOS.csproj");
            File.WriteAllText(excludedCsproj, """
                <Project>
                  <Target Name="Build" />
                  <Target Name="GetTargetPath" />
                  <Target Name="GetSwiftObjCCompanionAssembly" Returns="@(_Out)">
                    <ItemGroup><_Out Include="SHOULD_NOT_APPEAR.dll" /></ItemGroup>
                  </Target>
                </Project>
                """);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="{producerCsproj}" />
                    <ProjectReference Include="{excludedCsproj}" />
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="ResolveProjectReferences" />
                  <Target Name="_GenerateSwiftBindings" />
                  <Target Name="_ResolveSwiftAutoDetectedDependencies" />
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="_BuildMixedObjCCompanion" />
                  <Target Name="_ReferenceMixedObjCCompanion" />
                  <Target Name="_CompileSwiftWrapper" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="TestDump" DependsOnTargets="_ReferenceCrossModuleObjCCompanions">
                    <Message Importance="high" Text="REF:%(Reference.Identity)|PRIV:%(Reference.Private)" />
                  </Target>
                </Project>
                """;
            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.True(result.ExitCode == 0,
                $"_ReferenceCrossModuleObjCCompanions failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");
            Assert.Contains("XModCompanion.ObjC.iOS.dll|PRIV:true", output);
            Assert.DoesNotContain("SHOULD_NOT_APPEAR", output);
        }

        [Fact]
        public void ReferenceCrossModuleObjCCompanions_TwoSiblingsReturnSameCompanion_DedupesToOneReference()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // Two ProjectReferences resolving to the SAME companion assembly must inject exactly
            // ONE Reference (path-deduped via ->Distinct()), not a duplicate compile item.
            var companionDll = Path.Combine(_tempDir, "XModDup.ObjC.iOS.dll");
            File.WriteAllText(companionDll, "");

            var p1 = Path.Combine(_tempDir, "P1"); Directory.CreateDirectory(p1);
            var p2 = Path.Combine(_tempDir, "P2"); Directory.CreateDirectory(p2);
            var p1Csproj = Path.Combine(p1, "P1.csproj");
            var p2Csproj = Path.Combine(p2, "P2.csproj");
            var producerBody = $"""
                <Project>
                  <Target Name="Build" />
                  <Target Name="GetTargetPath" />
                  <Target Name="GetSwiftObjCCompanionAssembly" Returns="@(_Out)">
                    <ItemGroup><_Out Include="{companionDll}" /></ItemGroup>
                  </Target>
                </Project>
                """;
            File.WriteAllText(p1Csproj, producerBody);
            File.WriteAllText(p2Csproj, producerBody);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="{p1Csproj}" />
                    <ProjectReference Include="{p2Csproj}" />
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="ResolveProjectReferences" />
                  <Target Name="_GenerateSwiftBindings" />
                  <Target Name="_ResolveSwiftAutoDetectedDependencies" />
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="_BuildMixedObjCCompanion" />
                  <Target Name="_ReferenceMixedObjCCompanion" />
                  <Target Name="_CompileSwiftWrapper" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="TestDump" DependsOnTargets="_ReferenceCrossModuleObjCCompanions">
                    <ItemGroup>
                      <_DupRef Include="@(Reference)"
                               Condition="$([System.String]::Copy('%(Identity)').Contains('XModDup.ObjC.iOS.dll'))" />
                    </ItemGroup>
                    <Message Importance="high" Text="DUP:%(_DupRef.Identity)" />
                  </Target>
                </Project>
                """;
            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.True(result.ExitCode == 0,
                $"_ReferenceCrossModuleObjCCompanions (dedup) failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");
            var dupLines = output.Split('\n').Count(l => l.Contains("DUP:") && l.Contains("XModDup.ObjC.iOS.dll"));
            Assert.Equal(1, dupLines);
        }

        // ── Finding 62: wiring-tripwire behavioral tests ──

        [Fact]
        public void GenerateSwiftBindingsHook_StampsWiringFlag()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // _GenerateSwiftBindings is unconditional and stamps _SwiftHookRan_GenerateSwiftBindings
            // whenever it fires — even with no SwiftFramework items (the generator Exec is gated
            // off, but the stamp is not). No generator needed.
            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_CheckStamp" DependsOnTargets="_GenerateSwiftBindings">
                    <Message Importance="high" Text="GENSTAMP:[$(_SwiftHookRan_GenerateSwiftBindings)]" />
                  </Target>
                </Project>
                """;
            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_CheckStamp -nologo -v:n");
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.True(result.ExitCode == 0, $"Build failed.\n{output}");
            Assert.Contains("GENSTAMP:[true]", output);
        }

        [Fact]
        public void ResolveAutoDepsHook_StampsWiringFlag()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // _ResolveSwiftAutoDetectedDependencies stamps unconditionally; with empty
            // _SwiftBindingDependencies the verb Exec is skipped but the stamp still sets.
            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_CheckStamp" DependsOnTargets="_ResolveSwiftAutoDetectedDependencies">
                    <Message Importance="high" Text="RESOLVESTAMP:[$(_SwiftHookRan_ResolveSwiftAutoDetectedDependencies)]" />
                  </Target>
                </Project>
                """;
            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_CheckStamp -nologo -v:n");
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.True(result.ExitCode == 0, $"Build failed.\n{output}");
            Assert.Contains("RESOLVESTAMP:[true]", output);
        }

        [Fact]
        public void HookWiringAssertion_PassesWhenBothStampsPresent()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var (exit, output) = RunHookWiringAssertion(
                genStamp: true, resolveStamp: true, metadataPresent: true, designTimeBuild: false);
            Assert.True(exit == 0, $"Expected pass with both stamps present.\n{output}");
            Assert.DoesNotContain("SWIFTBIND062", output);
            Assert.DoesNotContain("SWIFTBIND063", output);
            Assert.DoesNotContain("SWIFTBIND064", output);
            Assert.DoesNotContain("SWIFTBIND065", output);
        }

        [Fact]
        public void HookWiringAssertion_FailsSwiftBind062_WhenGenerateHookDisconnected()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Generate stamp missing => the generate hook is silently disconnected.
            var (exit, output) = RunHookWiringAssertion(
                genStamp: false, resolveStamp: true, metadataPresent: true, designTimeBuild: false);
            Assert.True(exit != 0, $"Expected SWIFTBIND062 failure.\n{output}");
            Assert.Contains("SWIFTBIND062", output);
            Assert.Contains("_GenerateSwiftBindings", output);
        }

        [Fact]
        public void HookWiringAssertion_FailsSwiftBind063_WhenResolveHookDisconnectedAndMetadataPresent()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Metadata was produced but the resolve stamp is missing => resolve/import hook
            // is silently disconnected.
            var (exit, output) = RunHookWiringAssertion(
                genStamp: true, resolveStamp: false, metadataPresent: true, designTimeBuild: false);
            Assert.True(exit != 0, $"Expected SWIFTBIND063 failure.\n{output}");
            Assert.Contains("SWIFTBIND063", output);
            Assert.Contains("_ResolveSwiftAutoDetectedDependencies", output);
        }

        [Fact]
        public void HookWiringAssertion_NoSwiftBind063_WhenNoMetadata()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Resolve stamp missing AND no binding-metadata.props: the 063 check is gated on
            // metadata presence, so it must NOT false-positive here.
            var (exit, output) = RunHookWiringAssertion(
                genStamp: true, resolveStamp: false, metadataPresent: false, designTimeBuild: false);
            Assert.True(exit == 0, $"Expected pass — 063 is gated on metadata presence.\n{output}");
            Assert.DoesNotContain("SWIFTBIND063", output);
        }

        [Fact]
        public void HookWiringAssertion_SkippedUnderDesignTimeBuild()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // No stamps at all, but a design-time build: the assertion target's Condition is
            // false, so it is skipped entirely — IDEs run a restricted target subset.
            var (exit, output) = RunHookWiringAssertion(
                genStamp: false, resolveStamp: false, metadataPresent: true, designTimeBuild: true,
                importStamp: false, appleGenStamp: false, appleFrameworkMode: true);
            Assert.True(exit == 0, $"Expected skip under design-time build.\n{output}");
            Assert.DoesNotContain("SWIFTBIND062", output);
            Assert.DoesNotContain("SWIFTBIND063", output);
            Assert.DoesNotContain("SWIFTBIND064", output);
            Assert.DoesNotContain("SWIFTBIND065", output);
        }

        [Fact]
        public void HookWiringAssertion_SkippedUnderStandaloneCoreCompile()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // R4-C1 regression guard. A standalone `dotnet build -t:CoreCompile` enters CoreCompile
            // WITHOUT the real Build graph, so BuildOnlySettings never runs and BuildingProject stays
            // 'false' — and ResolveProjectReferences is skipped, so _GenerateSwiftBindings's stamp is
            // legitimately absent. DesignTimeBuild is empty in both that misfire and a real full build,
            // so the old DesignTimeBuild-only gate could not tell them apart and the assert would
            // false-positive SWIFTBIND062. The fix adds the canonical `AND BuildingProject == 'true'`
            // companion: with BuildingProject 'false' (modeled here) the assert must SKIP entirely —
            // no SWIFTBIND062 even though every stamp is missing and metadata is present.
            var (exit, output) = RunHookWiringAssertion(
                genStamp: false, resolveStamp: false, metadataPresent: true, designTimeBuild: false,
                importStamp: false, appleGenStamp: false, appleFrameworkMode: true,
                buildingProject: false);
            Assert.True(exit == 0, $"Expected skip under standalone CoreCompile (BuildingProject=false).\n{output}");
            Assert.DoesNotContain("SWIFTBIND062", output);
            Assert.DoesNotContain("SWIFTBIND063", output);
            Assert.DoesNotContain("SWIFTBIND064", output);
            Assert.DoesNotContain("SWIFTBIND065", output);
        }

        [Fact]
        public void HookWiringAssertion_FailsSwiftBind064_WhenImportHookDisconnectedAndMetadataPresent()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Metadata was produced and the resolver stamped, but the import stamp is missing =>
            // _ImportSwiftBindingMetadata is silently disconnected (its AfterTargets anchor is
            // independent of the resolver's, so the resolver stamping does NOT cover the import).
            var (exit, output) = RunHookWiringAssertion(
                genStamp: true, resolveStamp: true, metadataPresent: true, designTimeBuild: false,
                importStamp: false);
            Assert.True(exit != 0, $"Expected SWIFTBIND064 failure.\n{output}");
            Assert.Contains("SWIFTBIND064", output);
            Assert.Contains("_ImportSwiftBindingMetadata", output);
            // The resolver stamped, so the 063 check must NOT also fire — 064 isolates the import hook.
            Assert.DoesNotContain("SWIFTBIND063", output);
        }

        [Fact]
        public void HookWiringAssertion_NoSwiftBind064_WhenNoMetadata()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Import stamp missing AND no binding-metadata.props: the 064 check is gated on
            // metadata presence, so it must NOT false-positive here.
            var (exit, output) = RunHookWiringAssertion(
                genStamp: true, resolveStamp: true, metadataPresent: false, designTimeBuild: false,
                importStamp: false);
            Assert.True(exit == 0, $"Expected pass — 064 is gated on metadata presence.\n{output}");
            Assert.DoesNotContain("SWIFTBIND064", output);
        }

        [Fact]
        public void HookWiringAssertion_FailsSwiftBind065_WhenAppleGenerateHookDisconnectedInAppleMode()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // AppleFramework mode with the Apple-generate stamp missing => that hook (the real
            // codegen hook in Apple mode) is silently disconnected. No metadata, so 063/064 stay off.
            var (exit, output) = RunHookWiringAssertion(
                genStamp: true, resolveStamp: true, metadataPresent: false, designTimeBuild: false,
                appleGenStamp: false, appleFrameworkMode: true);
            Assert.True(exit != 0, $"Expected SWIFTBIND065 failure.\n{output}");
            Assert.Contains("SWIFTBIND065", output);
            Assert.Contains("_GenerateSwiftBindingsAppleFramework", output);
        }

        [Fact]
        public void HookWiringAssertion_NoSwiftBind065_WhenNotAppleMode()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Apple-generate stamp missing but the binding is NOT AppleFramework kind: the 065
            // check is gated on AppleFramework mode (in xcframework mode the generic hook does the
            // codegen and the Apple hook is a no-op), so it must NOT false-positive.
            var (exit, output) = RunHookWiringAssertion(
                genStamp: true, resolveStamp: true, metadataPresent: false, designTimeBuild: false,
                appleGenStamp: false, appleFrameworkMode: false);
            Assert.True(exit == 0, $"Expected pass — 065 is gated on AppleFramework mode.\n{output}");
            Assert.DoesNotContain("SWIFTBIND065", output);
        }

        [Fact]
        public void AppleFrameworkGenerateHook_StampsWiringFlag()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // _GenerateSwiftBindingsAppleFramework is unconditional and stamps
            // _SwiftHookRan_GenerateSwiftBindingsAppleFramework whenever it fires (the codegen
            // PropertyGroup is gated on AppleFramework+Swift mode, but the stamp is not). Stub its
            // DependsOnTargets so no real Apple xcframework/ABI work runs.
            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_BuildSiblingSwiftBindingDeps" />
                  <Target Name="_SynthesizeAppleFrameworkXcframework" />
                  <Target Name="_DumpAppleFrameworkAbi" />
                  <Target Name="_CollectSwiftModuleDatabases" />
                  <Target Name="_CheckStamp" DependsOnTargets="_GenerateSwiftBindingsAppleFramework">
                    <Message Importance="high" Text="APPLEGENSTAMP:[$(_SwiftHookRan_GenerateSwiftBindingsAppleFramework)]" />
                  </Target>
                </Project>
                """;
            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_CheckStamp -nologo -v:n");
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.True(result.ExitCode == 0, $"Build failed.\n{output}");
            Assert.Contains("APPLEGENSTAMP:[true]", output);
        }

        [Fact]
        public void ImportMetadataHook_StampsWiringFlag()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // _ImportSwiftBindingMetadata is gated on binding-metadata.props existing; when it
            // does and the hook fires, it stamps _SwiftHookRan_ImportSwiftBindingMetadata. Plant a
            // minimal metadata file so the target's Condition is satisfied.
            var intermediateDir = Path.Combine(_tempDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"),
                "<Project><PropertyGroup><_SwiftBindingModuleName>Probe</_SwiftBindingModuleName></PropertyGroup></Project>");

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                  <Target Name="_CheckStamp" DependsOnTargets="_ImportSwiftBindingMetadata">
                    <Message Importance="high" Text="IMPORTSTAMP:[$(_SwiftHookRan_ImportSwiftBindingMetadata)]" />
                  </Target>
                </Project>
                """;
            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_CheckStamp -nologo -v:n");
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.True(result.ExitCode == 0, $"Build failed.\n{output}");
            Assert.Contains("IMPORTSTAMP:[true]", output);
        }

        /// <summary>
        /// Drives the Finding-62 tripwire target (_AssertSwiftBindingHookWiring) in isolation.
        /// Hook stamps, the binding kind, and DesignTimeBuild are supplied as global properties
        /// (which the SDK targets do not override); binding-metadata.props is created on disk only
        /// when <paramref name="metadataPresent"/> is set. Returns the exit code and merged output.
        ///
        /// The <paramref name="importStamp"/>, <paramref name="appleGenStamp"/>, and
        /// <paramref name="appleFrameworkMode"/> params default to "wired / not-Apple" so callers
        /// that only exercise the generic-generate (062) and resolve (063) checks are unaffected:
        /// the import (064) check sees its stamp present and the Apple-generate (065) check is
        /// gated off outside AppleFramework mode.
        ///
        /// <paramref name="buildingProject"/> defaults to true: the tripwire is gated on
        /// <c>BuildingProject == 'true'</c> (the canonical "real-build-only" idiom), but invoking
        /// <c>-t:_AssertSwiftBindingHookWiring</c> in isolation leaves BuildingProject 'false'
        /// (BuildOnlySettings, which flips it true, only runs inside a real Build graph). The
        /// failure-expecting cases therefore force <c>-p:BuildingProject=true</c> to faithfully
        /// model the real-build context in which the assert actually fires; the R4-C1 case passes
        /// false to model a standalone <c>-t:CoreCompile</c>, where the assert must SKIP.
        /// </summary>
        private (int ExitCode, string Output) RunHookWiringAssertion(
            bool genStamp, bool resolveStamp, bool metadataPresent, bool designTimeBuild,
            bool importStamp = true, bool appleGenStamp = true, bool appleFrameworkMode = false,
            bool buildingProject = true)
        {
            var intermediateDir = Path.Combine(_tempDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);
            if (metadataPresent)
                File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), "<Project />");

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var props = "";
            if (genStamp) props += " -p:_SwiftHookRan_GenerateSwiftBindings=true";
            if (resolveStamp) props += " -p:_SwiftHookRan_ResolveSwiftAutoDetectedDependencies=true";
            if (importStamp) props += " -p:_SwiftHookRan_ImportSwiftBindingMetadata=true";
            if (appleGenStamp) props += " -p:_SwiftHookRan_GenerateSwiftBindingsAppleFramework=true";
            if (appleFrameworkMode) props += " -p:_SwiftBindingTargetKind=AppleFramework";
            if (designTimeBuild) props += " -p:DesignTimeBuild=true";
            if (buildingProject) props += " -p:BuildingProject=true";

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_AssertSwiftBindingHookWiring -nologo -v:n{props}");
            return (result.ExitCode, result.StdOut + "\n" + result.StdErr);
        }

        // Actual optional-discovery MSBuild tasks from all five SDK call sites,
        // both metadata branches. No fake Swift protocol is added to Managed.csproj.
        public static System.Collections.Generic.IEnumerable<object[]> OptionalSwiftQueryCases()
        {
            foreach (var owner in new[] { "_CollectTransitiveFrameworkDependencies", "GetSwiftFrameworkSearchPaths",
                "GetSwiftTransitiveFrameworkDependencies", "_ReferenceCrossModuleObjCCompanions", "_CompileSwiftWrapper" })
                foreach (var pinned in new[] { false, true })
                    foreach (var outcome in new[] { "missing", "present", "failure", "dependency-failure" })
                        yield return new object[] { owner, pinned, outcome };
            foreach (var pinned in new[] { false, true })
                yield return new object[] { "_CollectTransitiveFrameworkDependencies", pinned, "missing-project" };
        }

        [Theory]
        [MemberData(nameof(OptionalSwiftQueryCases))]
        public void OptionalSwiftQuery_OrdinaryManagedProjectAndPresentProtocol(
            string owner, bool pinned, string outcome)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var sdk = System.Xml.Linq.XDocument.Load(Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets"));
            var sourceTask = Assert.Single(sdk.Descendants("Target")
                .Where(t => (string?)t.Attribute("Name") == owner)
                .SelectMany(t => t.Elements("MSBuild"))
                .Where(t => ((string?)t.Attribute("Targets"))?.StartsWith("GetSwift", StringComparison.Ordinal) == true),
                t => ((string?)t.Attribute("Condition"))!
                    .Contains("SetTargetFramework)' != ''", StringComparison.Ordinal) == pinned);
            var task = new System.Xml.Linq.XElement(sourceTask);
            var itemName = ((string)task.Attribute("Projects")!)[2..^1];
            var protocol = (string)task.Attribute("Targets")!;
            // Retain the actual task's conditions, properties and failure policy.
            // Only capture its output under one test-local name for assertion.
            foreach (var output in task.Elements("Output"))
                output.SetAttributeValue("ItemName", "ProbeQueryResults");
            var managed = Path.Combine(_tempDir, "Managed.csproj");
            File.WriteAllText(managed, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            var references = new System.Xml.Linq.XElement("ItemGroup");
            void AddReference(string path)
            {
                var item = new System.Xml.Linq.XElement(itemName,
                    new System.Xml.Linq.XAttribute("Include", path),
                    new System.Xml.Linq.XElement("SetConfiguration", "Configuration=Qualification"));
                if (pinned)
                    item.Add(new System.Xml.Linq.XElement("SetTargetFramework", "TargetFramework=net10.0"));
                references.Add(item);
            }
            AddReference(managed);
            if (outcome == "missing-project")
                AddReference(Path.Combine(_tempDir, "Missing.csproj"));
            if (outcome != "missing" && outcome != "missing-project")
            {
                var provider = Path.Combine(_tempDir, "Provider.csproj");
                var target = new System.Xml.Linq.XElement("Target",
                    new System.Xml.Linq.XAttribute("Name", protocol),
                    new System.Xml.Linq.XAttribute("Returns", "@(_ProbePayload)"));
                if (outcome == "failure")
                    target.Add(new System.Xml.Linq.XElement("Error",
                        new System.Xml.Linq.XAttribute("Text", "PRESENT_PROTOCOL_FAILED")));
                else
                    target.Add(new System.Xml.Linq.XElement("ItemGroup",
                        new System.Xml.Linq.XElement("_ProbePayload",
                            new System.Xml.Linq.XAttribute("Include", "VALID_$(Configuration)_$(TargetFramework)"))));
                var providerProject = new System.Xml.Linq.XElement("Project",
                    new System.Xml.Linq.XAttribute("Sdk", "Microsoft.NET.Sdk"),
                    new System.Xml.Linq.XElement("PropertyGroup",
                        new System.Xml.Linq.XElement("TargetFramework", "net10.0")), target);
                if (outcome == "dependency-failure")
                {
                    target.SetAttributeValue("DependsOnTargets", "FailProtocolPrerequisite");
                    providerProject.Add(new System.Xml.Linq.XElement("Target",
                        new System.Xml.Linq.XAttribute("Name", "FailProtocolPrerequisite"),
                        new System.Xml.Linq.XElement("Error",
                            new System.Xml.Linq.XAttribute("Text", "PRESENT_PROTOCOL_DEPENDENCY_FAILED"))));
                }
                new System.Xml.Linq.XDocument(providerProject).Save(provider);
                AddReference(provider);
            }
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");
            var host = Path.Combine(_tempDir, "Query.proj");
            new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement("Project", references,
                new System.Xml.Linq.XElement("Target", new System.Xml.Linq.XAttribute("Name", "Probe"), task,
                    new System.Xml.Linq.XElement("Message",
                        new System.Xml.Linq.XAttribute("Importance", "high"),
                        new System.Xml.Linq.XAttribute("Text", "QUERY_RESULTS:@(ProbeQueryResults)"))))).Save(host);
            var result = RunDotnet($"msbuild \"{host}\" -t:Probe -nologo -v:n");
            var text = result.StdOut + "\n" + result.StdErr;
            if (outcome == "failure" || outcome == "dependency-failure" || outcome == "missing-project")
            {
                Assert.NotEqual(0, result.ExitCode);
                Assert.Contains(outcome == "failure" ? "PRESENT_PROTOCOL_FAILED"
                    : outcome == "dependency-failure" ? "PRESENT_PROTOCOL_DEPENDENCY_FAILED" : "MSB3202", text);
            }
            else
            {
                Assert.True(result.ExitCode == 0, text);
                Assert.DoesNotContain("MSB4057", text);
                // Configuration differs from the provider default and proves forwarding.
                // net10.0 matches the provider default; it does not independently prove TFM forwarding.
                if (outcome == "present")
                    Assert.Contains("VALID_Qualification_net10.0", text);
                else
                    Assert.DoesNotContain("VALID_", text);
            }
        }
    }

    /// <summary>Multi-framework build order, search paths, source-xcframework inclusion, bridge validation and the mixed ObjC companion.</summary>
    public sealed class SdkTargetsWiringTests : SdkTargetsBehaviorTestBase
    {
        // ── Multi-framework first-build ordering (Gap #7): _BuildSiblingSwiftBindingDeps
        //    pre-builds user-declared sibling ProjectReferences before the database scan +
        //    generate. (Sibling Apple-framework deps need no in-tree pre-build — they are
        //    always a restored PackageReference feeding _CollectSwiftModuleDatabases Source 1.) ──

        [Fact]
        public void BuildSiblingSwiftBindingDeps_PreBuildsSiblingProjectReference()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var (output, exitCode) = RunSiblingPreBuildDump();
            Assert.True(exitCode == 0, $"_CollectSwiftModuleDatabases (sibling pre-build) failed.\nOutput: {output}");
            Assert.Contains("SIBLING_PREBUILT", output);
        }

        [Fact]
        public void BuildSiblingSwiftBindingDeps_OuterNoBuild_SiblingPreBuildDoesNotInheritNoBuild()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Same global-NoBuild hazard as the companion (see
            // BuildMixedObjCCompanion_OuterNoBuild_CompanionBuildDoesNotInheritNoBuild): a
            // pack-with-no-build outer sets NoBuild=true as a GLOBAL property which the
            // <MSBuild> task forwards to this out-of-band sibling pre-build. Here ContinueOnError
            // would SWALLOW the resulting NETSDK1085 into a skipped pre-build — silently leaving a
            // stale module database (the very failure mode _BuildSiblingSwiftBindingDeps exists to
            // prevent) instead of a hard error. _BuildSiblingSwiftBindingDeps must therefore
            // neutralize the inherited NoBuild so the sibling actually pre-builds.
            //
            // Neutralization is by RemoveProperties="NoBuild", not Properties="NoBuild=false":
            // the guard (_CheckForBuildWithNoBuild) fires only on '$(NoBuild)' == 'true', so an
            // absent NoBuild is equally safe, AND removing keeps the pre-build's global-property
            // set identical to the authoritative ResolveProjectReferences build (see
            // BuildSiblingSwiftBindingDeps_SharedSiblingBuildsExactlyOnce). Assert the BEHAVIOR —
            // the sibling never sees a NoBuild that would trip the guard — not the literal value.
            var (output, exitCode) = RunSiblingPreBuildDump(noBuild: true);
            Assert.True(exitCode == 0, $"_CollectSwiftModuleDatabases (sibling pre-build) failed under outer NoBuild.\nOutput: {output}");
            Assert.Contains("SIBLING_PREBUILT", output);
            Assert.Contains("SIBLING_PREBUILT_NOBUILD:[", output);
            Assert.DoesNotContain("SIBLING_PREBUILT_NOBUILD:[true]", output);
        }

        /// <summary>
        /// Drives the REAL _CollectSwiftModuleDatabases chain so its DependsOn
        /// _BuildSiblingSwiftBindingDeps pre-builds a stub sibling ProjectReference. The stub's
        /// Build target echoes <c>SIBLING_PREBUILT</c> and the inherited <c>$(NoBuild)</c> so a
        /// caller can assert both that the pre-build fired and the value it received. When
        /// <paramref name="noBuild"/> is true, <c>-p:NoBuild=true</c> models a `dotnet pack --no-build`
        /// outer (NoBuild as a forwarded GLOBAL property).
        /// </summary>
        private (string Output, int ExitCode) RunSiblingPreBuildDump(bool noBuild = false)
        {
            // On a CLEAN first build a multi-framework library's lower binding (a sibling
            // ProjectReference) hasn't been built yet when _CollectSwiftModuleDatabases /
            // _GenerateSwiftBindings run — ResolveProjectReferences builds siblings AFTER
            // generate — so cross-module type resolution degrades to a CS0234 and the wrapper
            // -F path misses the sibling, self-healing only on the 2nd build.
            // _BuildSiblingSwiftBindingDeps closes that by pre-building the sibling first.
            //
            // Drive the REAL _CollectSwiftModuleDatabases chain (not the pre-build target in
            // isolation), so the test also holds the dependency that puts the pre-build ahead of
            // the database scan.

            // A sibling "binding" project: a plain MSBuild project whose Build target echoes
            // a marker (a non-SDK <Project> so Targets="Build" hits our marker, not the MS default).
            // It also echoes the forwarded $(NoBuild); a real SDK sibling would trip NETSDK1085 here
            // if NoBuild=true rode in, so the SDK-less stub asserts on the propagated value instead.
            var siblingDir = Path.Combine(_tempDir, "Sibling.Swift.iOS");
            Directory.CreateDirectory(siblingDir);
            var siblingCsproj = Path.Combine(siblingDir, "Sibling.Swift.iOS.csproj");
            File.WriteAllText(siblingCsproj, """
                <Project>
                  <Target Name="Restore" />
                  <Target Name="Build">
                    <Message Importance="High" Text="SIBLING_PREBUILT" />
                    <Message Importance="High" Text="SIBLING_PREBUILT_NOBUILD:[$(NoBuild)]" />
                  </Target>
                </Project>
                """);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // Keep the REAL _CaptureUserProjectReferences (populates _UserProjectReference),
            // _DetectSwiftBindingTargetKind (sets the non-Apple kind), and _BuildSiblingSwiftBindingDeps.
            // Override the targets whose real bodies need an xcframework or reject the test TFM:
            //   _ComputeSwiftFingerprint — would hash an xcframework that is not there.
            //   _DiscoverSwiftFrameworks — would error SWIFTBIND001 with no xcframework.
            //   _ValidateSwiftPackageItems — fires SWIFTBIND010 on the net10.0 test TFM.
            //   _DetectAppleFrameworkCrossModuleDeps — a _CollectSwiftModuleDatabases dep that
            //     would otherwise resolve Apple framework paths / shell the generator.
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="{siblingCsproj}" />
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_DetectAppleFrameworkCrossModuleDeps" />
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            // Drive the real _CollectSwiftModuleDatabases entry: it DependsOn
            // _BuildSiblingSwiftBindingDeps, and its earlier _ComputeSwiftFingerprint dep pulls
            // in the BeforeTargets-scheduled discovery that populates _UserProjectReference first.
            var noBuildArg = noBuild ? " -p:NoBuild=true" : "";
            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_CollectSwiftModuleDatabases -nologo -v:n{noBuildArg}");
            return (result.StdOut + "\n" + result.StdErr, result.ExitCode);
        }

        [Fact]
        public void BuildSiblingSwiftBindingDeps_ForwardsPinnedConfigurationAndTargetFramework()
        {
            // When a sibling ProjectReference pins a CROSS-config/cross-TFM slice via
            // SetConfiguration/SetTargetFramework, _BuildSiblingSwiftBindingDeps must pre-build it
            // under THAT slice — the same one _CollectSwiftModuleDatabases Source 3 and the wrapper
            // -F query later scan (obj/<cfg>/<tfm>/). Forwarding only the parent Configuration (as
            // the pre-build did before this fix) builds the sibling into obj/Debug/ while a
            // Release-pinned discovery scans obj/Release/ → the database + wrapper xcframework are
            // missed on a clean first build. SetConfiguration is MSBuild's canonical
            // `Configuration=<cfg>` form and is passed verbatim — the SAME metadata, with the same
            // precedence, that ResolveProjectReferences itself forwards. This mirrors the reported
            // repro shape (both pins set).
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // Sibling echoes the active Configuration/TargetFramework it was actually built under.
            var siblingDir = Path.Combine(_tempDir, "Sibling.Swift.iOS");
            Directory.CreateDirectory(siblingDir);
            var siblingCsproj = Path.Combine(siblingDir, "Sibling.Swift.iOS.csproj");
            File.WriteAllText(siblingCsproj, """
                <Project>
                  <Target Name="Restore" />
                  <Target Name="Build">
                    <Message Importance="High" Text="SIBLING_CFG=$(Configuration)" />
                    <Message Importance="High" Text="SIBLING_TFM=$(TargetFramework)" />
                  </Target>
                </Project>
                """);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // Parent defaults to Debug (Microsoft.NET.Sdk's Configuration default). The pin forces
            // the sibling onto Release, so a leaked-parent-config bug shows as SIBLING_CFG=Debug.
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="{siblingCsproj}"
                                      SetConfiguration="Configuration=Release"
                                      SetTargetFramework="TargetFramework=net10.0" />
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_DetectAppleFrameworkCrossModuleDeps" />
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_CollectSwiftModuleDatabases -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"_CollectSwiftModuleDatabases (pinned sibling pre-build) failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            var output = result.StdOut + "\n" + result.StdErr;
            // The pin won: the sibling built under Release/net10.0, not the parent's Debug.
            Assert.Contains("SIBLING_CFG=Release", output);
            Assert.Contains("SIBLING_TFM=net10.0", output);
            Assert.DoesNotContain("SIBLING_CFG=Debug", output);
        }

        [Theory]
        // Configuration is a GLOBAL property only when the outer command passes it; a plain
        // `dotnet build` leaves it a normal (non-global) property. Both shapes must coalesce, so
        // both are exercised: forwarding Configuration=$(Configuration) unconditionally diverged
        // the first shape, forwarding nothing would have diverged had it been global-only.
        [InlineData("", "")]
        [InlineData(" -p:Configuration=Debug", "")]
        // A pinned reference: the prep-build must still land on exactly the instance
        // ResolveProjectReferences creates for the pin.
        [InlineData("", " SetConfiguration=\"Configuration=Debug\" SetTargetFramework=\"TargetFramework=net10.0\"")]
        [InlineData(" -p:Configuration=Debug", " SetConfiguration=\"Configuration=Debug\" SetTargetFramework=\"TargetFramework=net10.0\"")]
        // RuntimeIdentifier / SelfContained: the authoritative call undefines BOTH for any reference
        // that is not explicitly IsRidAgnostic=false, so the prep-build must too. These fail
        // differently — SelfContained forks two instances into the SAME obj dir (tear-capable),
        // RuntimeIdentifier forks the prep instance into a RID-scoped obj dir the database scan
        // never looks at (silent discovery miss) — but both are the same identity bug.
        [InlineData(" -p:RuntimeIdentifier=osx-arm64", "")]
        [InlineData(" -p:SelfContained=true", "")]
        // SetPlatform is the third pin ResolveProjectReferences forwards; omitting it left the prep
        // instance on the inherited Platform while the authoritative one honoured the pin.
        [InlineData("", " SetPlatform=\"Platform=x64\"")]
        // A user-authored per-item removal: the authoritative call applies %(GlobalPropertiesToRemove),
        // so a global the user asked to be stripped must be stripped on both sides or they diverge.
        [InlineData(" -p:SwiftSiblingProbe=outer", " GlobalPropertiesToRemove=\"SwiftSiblingProbe\"")]
        public void BuildSiblingSwiftBindingDeps_SharedSiblingBuildsExactlyOnce(string extraArgs, string refMetadata)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // An MSBuild build request is keyed on (project, GLOBAL PROPERTY SET, targets). When
            // the out-of-band sibling pre-build passes a global set that does not match the one
            // ResolveProjectReferences uses, MSBuild does not dedupe them: it creates TWO project
            // instances and runs Build fully on each — potentially on different nodes, in parallel.
            //
            // For a binding project that is ProjectReferenced by a SIBLING binding, that is not
            // merely 2x wasted work. Both instances run the whole build, including out-of-process
            // generators writing into the RID-less obj/<cfg>/<tfm>/ intermediate dir. Two concurrent
            // writers on one output path produce a TORN file; the observed failure was Microsoft's
            // ObjC binding generator emitting a truncated .g.cs (`error CS1513: } expected`) that a
            // later rebuild produced intact. We cannot make third-party tooling's writes atomic, so
            // the fix is upstream of it: never fork the second instance.
            //
            // The tear itself is a timing race and is deliberately NOT what this asserts. This
            // asserts the deterministic upstream condition that enables it: the shared sibling is
            // built exactly ONCE across the pre-build and the authoritative reference build.
            //
            // The sibling must be a real Microsoft.NET.Sdk project, not the stub <Project> the
            // other sibling tests use: _GetProjectReferenceTargetFrameworkProperties drops a
            // reference whose GetTargetFrameworks returns nothing, so a stub never reaches the
            // authoritative leg and the double build could not be observed at all.
            var siblingDir = Path.Combine(_tempDir, "Sibling.Swift.iOS");
            Directory.CreateDirectory(siblingDir);
            var siblingCsproj = Path.Combine(siblingDir, "Sibling.Swift.iOS.csproj");
            File.WriteAllText(siblingCsproj, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Platforms>AnyCPU;x64</Platforms>
                    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
                  </PropertyGroup>
                  <!-- Echo every global on an axis under test, so a count of 2 shows WHICH one diverged. -->
                  <Target Name="_SiblingBuildMarker" AfterTargets="Build">
                    <Message Importance="High" Text="SIBLING_BUILD_INSTANCE NoBuild=[$(NoBuild)] RID=[$(RuntimeIdentifier)] SelfContained=[$(SelfContained)] Platform=[$(Platform)] Probe=[$(SwiftSiblingProbe)]" />
                  </Target>
                </Project>
                """);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // Neutralize the SDK targets whose real bodies need an xcframework or shell the
            // generator. Everything on the path under test stays real:
            // _CaptureUserProjectReferences (populates _UserProjectReference),
            // _BuildSiblingSwiftBindingDeps (the pre-build), and the stock
            // ResolveProjectReferences (the authoritative build).
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="{siblingCsproj}"{refMetadata} />
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_DetectAppleFrameworkCrossModuleDeps" />
                  <Target Name="_GenerateSwiftBindings" />
                  <Target Name="_GenerateSwiftBindingsAppleFramework" />
                  <Target Name="_SynthesizeAppleFrameworkXcframework" />
                  <Target Name="_CompileSwiftWrapper" />
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="_SynthesizeAppleFrameworkConsumerTargets" />
                  <Target Name="_ValidateSwiftBindingPackSlices" />
                  <Target Name="_ResolveSwiftFrameworkDependencies" />
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            // Both legs in ONE build so the two requests can dedupe (or not) exactly as they do in
            // a real build: _CollectSwiftModuleDatabases pulls the pre-build, ResolveProjectReferences
            // is the authoritative one. -restore is needed for the real SDK sibling's assets file.
            var result = RunDotnet(
                $"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -restore " +
                $"-t:_CollectSwiftModuleDatabases -t:ResolveProjectReferences -nologo -v:n{extraArgs}");

            var output = result.StdOut + "\n" + result.StdErr;
            Assert.True(result.ExitCode == 0, $"Sibling pre-build + ResolveProjectReferences failed.\nOutput: {output}");

            var builds = System.Text.RegularExpressions.Regex.Matches(output, "SIBLING_BUILD_INSTANCE").Count;
            Assert.True(builds == 1,
                $"Shared sibling built {builds} time(s); expected exactly 1. More than one means the " +
                $"pre-build's global-property set diverged from ResolveProjectReferences' and forked a " +
                $"second concurrent build instance over the same intermediate output dir.\nOutput: {output}");
        }

        // ── SwiftUI bridge -F search path must mirror the wrapper's (include BOTH the resolved
        //    ProjectReference xcframeworks AND every explicit SwiftFrameworkDependency). ──

        [Fact]
        public void CompileSwiftUIBridge_IncludesFrameworkDependencyAlongsideProjectRefDep()
        {
            // A bare SwiftFrameworkDependency (a framework with no binding project) must still
            // reach the bridge compile even when a ProjectReference dep (_ResolvedDepXCFramework)
            // is ALSO present. Previously it was dropped whenever _ResolvedDepXCFramework was
            // non-empty, failing bridge compilation (SWIFTBIND052) so bridge views threw
            // DllNotFound. The bridge now mirrors _CompileSwiftWrapper exactly.
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var stubDir = StubGeneratorDir.Value;
            SkipUnless(stubDir != null, "Could not build stub generator DLL");

            var bindingDir = Path.Combine(_tempDir, "Bridge.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);
            var sourceXcfw = Path.Combine(bindingDir, "Bridged.xcframework");
            Directory.CreateDirectory(sourceXcfw);

            // Bridge skip is keyed on _SwiftBindingHasBridgeSwift (peeked from props by the target).
            var metadataProps = """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingHasBridgeSwift>True</_SwiftBindingHasBridgeSwift>
                    <_SwiftBindingBridgeModuleName>BridgedBridge</_SwiftBindingBridgeModuleName>
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), metadataProps);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var resolvedDep = Path.Combine(_tempDir, "ResolvedSibling.xcframework");
            var explicitDep = Path.Combine(_tempDir, "PaymentSdk3DS2.xcframework");

            // _ResolvedDepXCFramework is normally produced by _CompileSwiftWrapper; inject it
            // directly since we invoke the bridge target in isolation. SwiftFrameworkDependency is
            // the bare (no binding project) dep that the buggy condition used to drop.
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <_SwiftBindingGeneratorDir>{stubDir}</_SwiftBindingGeneratorDir>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftFramework Include="{sourceXcfw}" />
                    <SwiftFrameworkDependency Include="{explicitDep}" />
                    <_ResolvedDepXCFramework Include="{resolvedDep}" />
                  </ItemGroup>
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="_UpdateSwiftWrapperMetadata" />
                </Project>
                """;

            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:_CompileSwiftUIBridge -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"_CompileSwiftUIBridge failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            var output = result.StdOut + "\n" + result.StdErr;
            Assert.Contains("STUB_RECEIVED_ARGS:", output);
            Assert.Contains("--compile-bridge-only", output);
            // Both deps must be on the bridge -F path simultaneously.
            Assert.Contains("ResolvedSibling.xcframework", output);
            Assert.Contains("PaymentSdk3DS2.xcframework", output);
        }

        // ── GetSwiftFrameworkSearchPaths must expose a project's OWN declared
        //    SwiftFrameworkDependency roots, and recurse through its own swift-binding
        //    ProjectReferences, so a consumer's wrapper compile sees the TRANSITIVE Swift
        //    framework closure. A dependency's textual .swiftinterface can `import` a module
        //    the dependency declares but the consumer does not (e.g. CoreKit imports FXAEMKit);
        //    under compiler skew swiftc rebuilds the dependency from its interface and needs
        //    that module on -F, or it fails "no such module 'FXAEMKit'". ──

        [Fact]
        public void GetSwiftFrameworkSearchPaths_ReturnsOwnFrameworkDependencyRootsAsAbsolutePaths()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var bindingDir = Path.Combine(_tempDir, "Consumer.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var sourceXcfw = Path.Combine(bindingDir, "Consumer.xcframework");
            Directory.CreateDirectory(sourceXcfw);
            // Declared RELATIVE in the csproj, as a sibling of the project directory.
            var depXcfw = Path.Combine(_tempDir, "DeclaredDep.xcframework");
            Directory.CreateDirectory(depXcfw);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <ItemGroup>
                    <SwiftFramework Include="{sourceXcfw}" />
                    <SwiftFrameworkDependency Include="../DeclaredDep.xcframework" />
                  </ItemGroup>
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="TestDump" DependsOnTargets="GetSwiftFrameworkSearchPaths">
                    <Message Importance="High" Text="SEARCHPATH:%(_SwiftBindingFrameworkSearchPath.Identity)" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"TestDump failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            var output = result.StdOut + "\n" + result.StdErr;
            // The declared dependency is surfaced…
            Assert.Contains("DeclaredDep.xcframework", output);
            // …as an ABSOLUTE path: the relative '../' form was resolved against the declaring
            // project's directory, so a consumer in a different directory still gets a valid -F entry.
            Assert.DoesNotContain("../DeclaredDep.xcframework", output);
        }

        [Fact]
        public void GetSwiftFrameworkSearchPaths_RecursesProjectReferenceDependencies()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // Dependency project A (the "CoreKit" of the graph). A declares a transitive
            // framework dependency (the "FXAEMKit") that the consumer never names directly.
            var depProjDir = Path.Combine(_tempDir, "CoreDep.Swift.iOS");
            Directory.CreateDirectory(depProjDir);
            var depSourceXcfw = Path.Combine(depProjDir, "CoreDep.xcframework");
            Directory.CreateDirectory(depSourceXcfw);
            var transitiveXcfw = Path.Combine(_tempDir, "TransitiveDep.xcframework");
            Directory.CreateDirectory(transitiveXcfw);

            var depProject = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <ItemGroup>
                    <SwiftFramework Include="{depSourceXcfw}" />
                    <SwiftFrameworkDependency Include="../TransitiveDep.xcframework" />
                  </ItemGroup>
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="_ValidateSwiftPackageItems" />
                </Project>
                """;
            File.WriteAllText(Path.Combine(depProjDir, "CoreDep.Swift.iOS.csproj"), depProject);
            File.WriteAllText(Path.Combine(depProjDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(depProjDir, "Directory.Build.targets"), "<Project />");

            // Consumer project B (the "ShareKit"). It ProjectReferences A only; it never
            // declares the transitive dependency.
            var bindingDir = Path.Combine(_tempDir, "ConsumerB.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var sourceXcfw = Path.Combine(bindingDir, "ConsumerB.xcframework");
            Directory.CreateDirectory(sourceXcfw);

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <ItemGroup>
                    <SwiftFramework Include="{sourceXcfw}" />
                    <ProjectReference Include="../CoreDep.Swift.iOS/CoreDep.Swift.iOS.csproj" />
                  </ItemGroup>
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="TestDump" DependsOnTargets="GetSwiftFrameworkSearchPaths">
                    <Message Importance="High" Text="SEARCHPATH:%(_SwiftBindingFrameworkSearchPath.Identity)" />
                  </Target>
                </Project>
                """;
            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"TestDump failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            var output = result.StdOut + "\n" + result.StdErr;
            // The dependency's own source xcframework flows up (already worked before)…
            Assert.Contains("CoreDep.xcframework", output);
            // …and so does the TRANSITIVE dependency the consumer never named — reached by
            // recursing the dependency's own declared SwiftFrameworkDependency closure.
            Assert.Contains("TransitiveDep.xcframework", output);
        }

        // ── Author-declared SwiftLinkFramework/SwiftLinkLibrary must reach the WRAPPER compile
        //    (the pass that actually links), so a force-loaded static-archive source that depends
        //    on an autolink-hint-free system framework (static-archive-no-autolink shape) resolves. ──

        [Fact]
        public void CompileSwiftWrapper_ForwardsLinkFrameworkAndLibraryToGenerator()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var stubDir = StubGeneratorDir.Value;
            SkipUnless(stubDir != null, "Could not build stub generator DLL");

            var bindingDir = Path.Combine(_tempDir, "Linked.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);
            var sourceXcfw = Path.Combine(bindingDir, "Linked.xcframework");
            Directory.CreateDirectory(sourceXcfw);

            // The wrapper target's Condition keys off _SwiftBindingWrapperModuleName. MSBuild
            // evaluates a target Condition BEFORE its DependsOnTargets (_ImportSwiftBindingMetadata)
            // run, so in a full build the property is already project-global by the time the wrapper
            // target is reached. In this isolated invocation we set it as a project property (and in
            // binding-metadata.props, so the dependency's XmlPeek re-affirms the same value rather
            // than clobbering it to empty). No xcframework on disk => _SwiftWrapperSkip stays false,
            // so the wrapper Exec actually fires against the stub generator.
            var metadataProps = """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingWrapperModuleName>LinkedSwiftBindings</_SwiftBindingWrapperModuleName>
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), metadataProps);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <_SwiftBindingGeneratorDir>{stubDir}</_SwiftBindingGeneratorDir>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                    <_SwiftBindingWrapperModuleName>LinkedSwiftBindings</_SwiftBindingWrapperModuleName>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftFramework Include="{sourceXcfw}" />
                    <SwiftLinkFramework Include="CoreVideo" />
                    <SwiftLinkLibrary Include="c++" />
                  </ItemGroup>
                  <Target Name="_DiscoverSwiftFrameworks" />
                </Project>
                """;

            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:_CompileSwiftWrapper -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"_CompileSwiftWrapper failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            var output = result.StdOut + "\n" + result.StdErr;
            // End-to-end: the wrapper compile actually executed and reached the generator. The
            // compile now runs under the obj-dir lock (scripts/compile-wrapper-locked.sh), which
            // executes the generator via a persisted command file rather than inline in the Exec.
            Assert.Contains("STUB_RECEIVED_ARGS:", output);
            Assert.Contains("--compile-wrapper-only", output);
            // The author-declared link flags reach that real wrapper-compile invocation. The stub
            // echoes its received argv (STUB_RECEIVED_ARGS: + space-joined args), so asserting on the
            // shell-parsed tokens proves the generator was actually CALLED with the flags — stronger
            // than inspecting the persisted command file (which is now per-context GUID-named and
            // removed by the lock script's exit trap).
            Assert.Contains("--link-framework CoreVideo", output);
            Assert.Contains("--link-library c++", output);
        }

        // ── Source-native-linkage is read solely by _ComputeSwiftBindingSourceXcframeworkInclusion
        //    (it self-peeks binding-metadata.props so the generator-free GetNativeManifest path can
        //    depend on it). Its read + absent→Dynamic default are covered by the
        //    ComputeSourceXcframeworkInclusion_* tests below; there is no separate import-side peek. ──

        // ── Source-xcframework inclusion decision (Gap 2): the single
        //    _ComputeSwiftBindingSourceXcframeworkInclusion target derives
        //    $(_SwiftBindingIncludeSourceXcframework) once, read by all three SDK consumers.
        //    The decision must be Static-AND-wrapper-on-disk for a drop; everything else keeps. ──

        [Fact]
        public void ComputeSourceXcframeworkInclusion_StaticWithWrapperOnDisk_DropsSource()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var output = RunComputeInclusionDump(
                "<_SwiftBindingSourceNativeLinkage>Static</_SwiftBindingSourceNativeLinkage>",
                wrapperOnDisk: true);
            Assert.Contains("INCLUDE:false", output);
        }

        [Fact]
        public void ComputeSourceXcframeworkInclusion_StaticWithoutWrapper_KeepsSoleCarrier()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // No wrapper carrier on disk (compile failure / skipped pass): the static source is
            // the only native, so it must be kept or the binding ships with no carrier at all.
            var output = RunComputeInclusionDump(
                "<_SwiftBindingSourceNativeLinkage>Static</_SwiftBindingSourceNativeLinkage>",
                wrapperOnDisk: false);
            Assert.Contains("INCLUDE:true", output);
        }

        [Fact]
        public void ComputeSourceXcframeworkInclusion_DynamicWithWrapper_KeepsSource()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // A dynamic source is never force-loaded into the wrapper, so it is always referenced
            // even when a wrapper carrier exists.
            var output = RunComputeInclusionDump(
                "<_SwiftBindingSourceNativeLinkage>Dynamic</_SwiftBindingSourceNativeLinkage>",
                wrapperOnDisk: true);
            Assert.Contains("INCLUDE:true", output);
        }

        [Fact]
        public void ComputeSourceXcframeworkInclusion_AbsentLinkage_DefaultsToKeep()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Pre-Gap-2 metadata omits the linkage property; the compute target must default it
            // to Dynamic (keep the source) — the conservative, never-drop default.
            var output = RunComputeInclusionDump(linkageNode: "", wrapperOnDisk: true);
            Assert.Contains("INCLUDE:true", output);
        }

        // ── End-to-end wiring: the compute tests above verify the PROPERTY value; these verify
        //    _ResolveSwiftNativeReferences actually GATES the source NativeReference item on it,
        //    so the source ref drops/keeps in lockstep with the decision (not just the property). ──

        [Fact]
        public void ResolveNativeReferences_StaticWithWrapperOnDisk_DropsSourceNativeReference()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Static archive + wrapper carrier on disk: the source NativeReference must NOT be
            // injected (the wrapper force-loads it and is the sole carrier).
            var (nref, exitCode) = RunResolveNativeReferencesDump(wrapperOnDisk: true);
            Assert.True(exitCode == 0, $"_ResolveSwiftNativeReferences failed.\nOutput: {nref}");
            Assert.DoesNotContain("Mixed.xcframework", nref);
            Assert.Contains("MixedSwiftBindings.xcframework", nref);
        }

        [Fact]
        public void ResolveNativeReferences_StaticWithoutWrapper_KeepsSourceNativeReference()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // No wrapper on disk (compile soft-failed / skipped): the static source is the sole
            // carrier and the source NativeReference must be injected, or the consumer links no
            // native at all.
            var (nref, exitCode) = RunResolveNativeReferencesDump(wrapperOnDisk: false);
            Assert.True(exitCode == 0, $"_ResolveSwiftNativeReferences failed.\nOutput: {nref}");
            Assert.Contains("Mixed.xcframework", nref);
            Assert.DoesNotContain("MixedSwiftBindings.xcframework", nref);
        }

        [Fact]
        public void ResolveNativeReferences_SourceDroppedButWrapperMetadataFalse_FailsClosedSWIFTBIND040()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // The source-drop/wrapper-ref divergence: _ComputeSwiftBindingSourceXcframeworkInclusion
            // drops the source NativeReference off live disk (Static linkage + a wrapper dir present),
            // but the wrapper NativeReference is gated on the PERSISTED _SwiftBindingHasWrapperXCFramework
            // metadata — recorded False here (a metadata-refresh gap against the stale wrapper dir). The
            // two readers disagree, so BOTH the source and the wrapper are skipped and no native carrier
            // is referenced. _ResolveSwiftNativeReferences must fail closed with SWIFTBIND040 rather than
            // build an SDK-direct app that DllNotFoundExceptions at runtime (the non-pack sibling of the
            // pack-time SWIFTBIND040).
            var (output, exitCode) = RunResolveNativeReferencesDump(
                wrapperOnDisk: true, hasWrapperMetadata: "False");

            Assert.True(exitCode != 0, $"Expected SWIFTBIND040 to fail the build.\nOutput: {output}");
            Assert.Contains("SWIFTBIND040", output);
        }

        [Fact]
        public void GetNativeManifest_SourceDroppedButWrapperMetadataFalse_FailsClosedSWIFTBIND040()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // The path-c (ProjectReference) sibling of the _ResolveSwiftNativeReferences divergence:
            // GetNativeManifest drops the source off live disk (Static + wrapper dir present) but reads
            // the persisted _GNM_HasWrapper=False, so it flows NEITHER source NOR wrapper through the
            // manifest — a ProjectReference consumer would build with no native carrier and
            // DllNotFoundException at runtime. GetNativeManifest must fail closed with SWIFTBIND040.
            var result = RunGetNativeManifestDump(
                wrapperOnDisk: true, hasWrapperMetadata: "False");

            Assert.True(result.ExitCode != 0, $"Expected SWIFTBIND040 to fail GetNativeManifest.\nOutput: {result.Output}");
            Assert.Contains("SWIFTBIND040", result.Output);
        }

        [Theory]
        [InlineData("absolute")]
        [InlineData("relative")]
        [InlineData("artifacts")]
        public void GetNativeManifest_SourceDroppedWithWrapperMetadataTrue_FlowsExactExistingPaths(string intermediateMode)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Good state (no divergence): source dropped (Static + wrapper on disk) AND the persisted
            // _GNM_HasWrapper=True, so the wrapper and bridge xcframeworks flow through the
            // ProjectReference manifest. Exact equality + existence is the contract: a filename
            // substring alone stayed green when an absolute intermediate path was corruptly
            // prefixed with the project directory.
            var result = RunGetNativeManifestDump(
                wrapperOnDisk: true, hasWrapperMetadata: "True", bridgeOnDisk: true,
                intermediateMode: intermediateMode);

            Assert.True(result.ExitCode == 0,
                $"GetNativeManifest should succeed in the good state.\nOutput: {result.Output}");
            Assert.DoesNotContain("SWIFTBIND040", result.Output);
            Assert.Equal(
                new[] { Path.GetFullPath(result.WrapperPath), Path.GetFullPath(result.BridgePath) }
                    .OrderBy(path => path, StringComparer.Ordinal).ToArray(),
                result.ManifestPaths.OrderBy(path => path, StringComparer.Ordinal).ToArray());
            Assert.All(result.ManifestPaths, path => Assert.True(Directory.Exists(path),
                $"GetNativeManifest returned a nonexistent path: {path}"));
            Assert.DoesNotContain(Path.GetFullPath(result.SourcePath), result.ManifestPaths);
            if (intermediateMode == "artifacts")
            {
                Assert.True(Path.IsPathFullyQualified(result.IntermediatePath));
                Assert.StartsWith(Path.GetFullPath(Path.Combine(_tempDir, "artifacts-output")),
                    result.IntermediatePath, StringComparison.Ordinal);
            }
        }

        [Theory]
        [InlineData("absolute")]
        [InlineData("relative")]
        [InlineData("artifacts")]
        public void GetSwiftFrameworkSearchPaths_WrapperPathIsExactAndExists(string intermediateMode)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var fixture = RunGetNativeManifestDump(
                wrapperOnDisk: true, hasWrapperMetadata: "True", intermediateMode: intermediateMode,
                relativeSource: true);
            Assert.True(fixture.ExitCode == 0, fixture.Output);

            // Query across a project boundary: relative source entries must be resolved
            // by the producer before the consumer receives framework-dependency paths.
            var consumerDir = Path.Combine(_tempDir, "SearchConsumer");
            Directory.CreateDirectory(consumerDir);
            var consumerManifest = Path.Combine(consumerDir, "search-paths.txt");
            var consumerPath = Path.Combine(consumerDir, "Consumer.proj");
            File.WriteAllText(consumerPath, $"""
                <Project>
                  <ItemGroup><ProjectReference Include="{fixture.ProjectPath}" /></ItemGroup>
                  <Target Name="TestConsume">
                    <MSBuild Projects="@(ProjectReference)" Targets="GetSwiftFrameworkSearchPaths">
                      <Output TaskParameter="TargetOutputs" ItemName="_SearchPaths" />
                    </MSBuild>
                    <WriteLinesToFile File="{consumerManifest}" Lines="@(_SearchPaths)" Overwrite="true" />
                  </Target>
                </Project>
                """);
            var result = RunDotnet($"msbuild \"{consumerPath}\" -t:TestConsume -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"GetSwiftFrameworkSearchPaths failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            var searchPaths = File.ReadAllLines(consumerManifest)
                .Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
            Assert.Equal(new[] { Path.GetFullPath(fixture.SourcePath), Path.GetFullPath(fixture.WrapperPath) }
                .OrderBy(path => path, StringComparer.Ordinal), searchPaths.OrderBy(path => path, StringComparer.Ordinal));
            Assert.All(searchPaths, path => Assert.True(Path.IsPathFullyQualified(path) && Directory.Exists(path), path));
        }

        [Theory]
        [InlineData("absolute")]
        [InlineData("relative")]
        [InlineData("artifacts")]
        public void GetNativeManifest_ProjectReferenceConsumerReceivesExactExistingPaths(string intermediateMode)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var fixture = RunGetNativeManifestDump(
                wrapperOnDisk: true, hasWrapperMetadata: "True", bridgeOnDisk: true,
                intermediateMode: intermediateMode);
            Assert.True(fixture.ExitCode == 0, fixture.Output);

            var consumerDir = Path.Combine(_tempDir, "Consumer");
            Directory.CreateDirectory(consumerDir);
            var consumerManifest = Path.Combine(consumerDir, "consumed-native-manifest.txt");
            var consumerProject = $"""
                <Project>
                  <ItemGroup>
                    <ProjectReference Include="{fixture.ProjectPath}" />
                  </ItemGroup>
                  <Target Name="TestConsume">
                    <MSBuild Projects="@(ProjectReference)" Targets="GetNativeManifest">
                      <Output TaskParameter="TargetOutputs" ItemName="_ConsumedNativeManifest" />
                    </MSBuild>
                    <WriteLinesToFile File="{consumerManifest}" Lines="@(_ConsumedNativeManifest)" Overwrite="true" />
                  </Target>
                </Project>
                """;
            var consumerProjectPath = Path.Combine(consumerDir, "Consumer.csproj");
            File.WriteAllText(consumerProjectPath, consumerProject);
            File.WriteAllText(Path.Combine(consumerDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(consumerDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{consumerProjectPath}\" -t:TestConsume -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"ProjectReference consumer failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            var consumedPaths = File.ReadAllLines(consumerManifest)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(
                new[] { Path.GetFullPath(fixture.WrapperPath), Path.GetFullPath(fixture.BridgePath) }
                    .OrderBy(path => path, StringComparer.Ordinal).ToArray(),
                consumedPaths);
            Assert.All(consumedPaths, path => Assert.True(Directory.Exists(path),
                $"ProjectReference consumer received a nonexistent path: {path}"));
        }

        [Fact]
        public void ValidateWrapperCompilation_UnmetArchContractPersisted_FailsClosedSWIFTBIND056()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Fix #4 SDK-side enforcement: the generator restored the working primary (HasWrapper=True)
            // and exited non-zero on an unmet EXPLICIT-arch contract, but ContinueOnError on the
            // compile-wrapper Exec swallows that exit code. _UpdateSwiftWrapperMetadata re-peeks the
            // persisted _SwiftBindingWrapperUnmetContractArchitectures element and
            // _ValidateSwiftWrapperCompilation must turn the non-empty value into a build-failing
            // SWIFTBIND056 — never silently shipping a wrapper narrower than the caller demanded.
            var (output, exitCode) = RunValidateWrapperContractDump("x86_64");

            Assert.True(exitCode != 0, $"Expected SWIFTBIND056 to fail the build.\nOutput: {output}");
            Assert.Contains("SWIFTBIND056", output);
            Assert.Contains("x86_64", output);
        }

        [Fact]
        public void ValidateWrapperCompilation_ContractSatisfiedEmptyElement_DoesNotFire()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Negative control: a satisfied contract persists an EMPTY _SwiftBindingWrapperUnmetContract-
            // Architectures element. The re-peek's text() query matches no non-empty node, so the
            // property stays unset and SWIFTBIND056 must NOT misfire — the fat-fold delivered every
            // requested arch (or the caller asked for 'auto'), and the build proceeds.
            var (output, exitCode) = RunValidateWrapperContractDump("");

            Assert.True(exitCode == 0, $"SWIFTBIND056 must not fire on a satisfied contract.\nOutput: {output}");
            Assert.DoesNotContain("SWIFTBIND056", output);
        }

        [Fact]
        public void ValidateWrapperCompilation_UnroutedBridgesPersisted_FailsSWIFTBIND134NamingTheCause()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // The generator exits non-zero when a compile asked to route wrote no receipt, and the
            // compile Exec swallows that exit, so the persisted cause is what fails the build.
            var (output, exitCode) = RunValidateWrapperContractDump("", "swiftc -emit-ir wrote no IR");

            Assert.True(exitCode != 0, $"Expected SWIFTBIND134 to fail the build.\nOutput: {output}");
            Assert.Contains("SWIFTBIND134", output);
            Assert.Contains("swiftc -emit-ir wrote no IR", output);
        }

        [Fact]
        public void ValidateWrapperCompilation_NoWrapperProduced_DefaultRequiredFailsClosedSWIFTBIND051()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // SwiftWrapperRequired defaults to true (Sdk.props), and the severity split it drives is
            // the whole point of the property — yet nothing exercised either arm. The default arm:
            // wrapper metadata says no usable wrapper, so the members that route through it would
            // throw DllNotFoundException at runtime, and the build must stop rather than ship that.
            var (output, exitCode) = RunValidateWrapperRequiredDump(wrapperRequired: null);

            Assert.True(exitCode != 0, $"Expected SWIFTBIND051 to fail the build by default.\nOutput: {output}");
            Assert.Contains("SWIFTBIND051", output);
            Assert.Contains("MixedSwiftBindings", output);
        }

        [Theory]
        [InlineData("true")]
        [InlineData("TRUE")]
        public void ValidateWrapperCompilation_NoWrapperProduced_ExplicitlyRequired_FailsClosed(string requested)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // The comparison is case-insensitive on purpose — a hand-written csproj saying TRUE must
            // not silently fall through to the warning arm.
            var (output, exitCode) = RunValidateWrapperRequiredDump(requested);

            Assert.True(exitCode != 0, $"Expected SWIFTBIND051 to fail the build.\nOutput: {output}");
            Assert.Contains("SWIFTBIND051", output);
        }

        [Fact]
        public void ValidateWrapperCompilation_NoWrapperProduced_NotRequired_WarnsAndBuildSucceeds()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // The opt-out arm. A module that needs no wrapper still has to SAY that a wrapper is
            // missing — demoting to silence would leave a genuinely broken binding indistinguishable
            // from one that never needed a wrapper at all.
            var (output, exitCode) = RunValidateWrapperRequiredDump("false");

            Assert.True(exitCode == 0, $"SwiftWrapperRequired=false must not fail the build.\nOutput: {output}");
            Assert.Contains("SWIFTBIND051", output);
            Assert.Contains("warning", output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("error SWIFTBIND051", output);
        }

        [Fact]
        public void ValidateWrapperCompilation_WrapperPresent_NeitherArmFires()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Negative control for both arms: with a usable wrapper recorded, the gate is silent
            // regardless of what SwiftWrapperRequired says.
            var (requiredOut, requiredExit) =
                RunValidateWrapperRequiredDump("true", hasWrapperXcframework: "True");
            Assert.True(requiredExit == 0, $"Expected success with a wrapper present.\nOutput: {requiredOut}");
            Assert.DoesNotContain("SWIFTBIND051", requiredOut);

            var (optOutOut, optOutExit) =
                RunValidateWrapperRequiredDump("false", hasWrapperXcframework: "True");
            Assert.True(optOutExit == 0, $"Expected success with a wrapper present.\nOutput: {optOutOut}");
            Assert.DoesNotContain("SWIFTBIND051", optOutOut);
        }

        // ── _ValidateSwiftBridgeCompilation: the bridge's severity split. The bridge Exec runs
        //    under ContinueOnError, so a swiftc failure leaves the generated *.SwiftUIBridge.cs
        //    session types in the assembly with no native behind them and the build otherwise
        //    green — the shape that ships a public API throwing DllNotFoundException on first use.
        //    These run the REAL targets over a simulated failed compile (metadata says no bridge
        //    xcframework was produced) rather than asserting on target text.

        [Fact]
        public void ValidateBridgeCompilation_NoBridgeProduced_DefaultRequiredFailsClosedSWIFTBIND052()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // The default arm. Nothing else in a build notices a failed bridge: the emitted consumer
            // targets wrap the bridge NativeReference in Exists(), so a permanently missing native
            // silently no-ops at the consumer's build instead of failing it.
            var (output, exitCode) = RunValidateBridgeRequiredDump(bridgeRequired: null);

            Assert.True(exitCode != 0, $"Expected SWIFTBIND052 to fail the build by default.\nOutput: {output}");
            Assert.Contains("SWIFTBIND052", output);
            Assert.Contains("MixedBridge", output);
        }

        [Theory]
        [InlineData("true")]
        [InlineData("TRUE")]
        public void ValidateBridgeCompilation_NoBridgeProduced_ExplicitlyRequired_FailsClosed(string requested)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Case-insensitive on purpose, matching the wrapper gate: a hand-written csproj saying
            // TRUE must not fall through to the warning arm.
            var (output, exitCode) = RunValidateBridgeRequiredDump(requested);

            Assert.True(exitCode != 0, $"Expected SWIFTBIND052 to fail the build.\nOutput: {output}");
            Assert.Contains("SWIFTBIND052", output);
        }

        [Fact]
        public void ValidateBridgeCompilation_NoBridgeProduced_NotRequired_WarnsAndBuildSucceeds()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // The documented escape hatch: ship a bridge-less binding knowingly. It must still say
            // so — demoting to silence would make a broken bridge look like a module that never had
            // one, which is exactly the state that shipped.
            var (output, exitCode) = RunValidateBridgeRequiredDump("false");

            Assert.True(exitCode == 0, $"SwiftBridgeRequired=false must not fail the build.\nOutput: {output}");
            Assert.Contains("SWIFTBIND052", output);
            Assert.Contains("warning", output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("error SWIFTBIND052", output);
        }

        [Fact]
        public void ValidateBridgeCompilation_BridgePresent_NeitherArmFires()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Negative control for both arms, and the guard on the generated-output-diff promise:
            // a healthy bridge must be untouched by the severity change no matter how the property
            // is set. A gate that fired here would fail every binding that builds correctly.
            var (requiredOut, requiredExit) =
                RunValidateBridgeRequiredDump("true", hasBridgeXcframework: "True");
            Assert.True(requiredExit == 0, $"Expected success with a bridge present.\nOutput: {requiredOut}");
            Assert.DoesNotContain("SWIFTBIND052", requiredOut);

            var (optOutOut, optOutExit) =
                RunValidateBridgeRequiredDump("false", hasBridgeXcframework: "True");
            Assert.True(optOutExit == 0, $"Expected success with a bridge present.\nOutput: {optOutOut}");
            Assert.DoesNotContain("SWIFTBIND052", optOutOut);
        }

        [Fact]
        public void ValidateBridgeCompilation_NoBridgeSwiftGenerated_GateIsInert()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Blast-radius boundary. The overwhelming majority of bindings generate no SwiftUI
            // bridge at all, and for them _SwiftBindingHasBridgeSwift is never True — so promoting
            // the severity must not reach them. Without this, "defaults to error" would read as a
            // risk to every consumer rather than to the narrow set with a broken bridge.
            var (output, exitCode) =
                RunValidateBridgeRequiredDump("true", hasBridgeXcframework: "False", hasBridgeSwift: "False");

            Assert.True(exitCode == 0, $"A binding with no bridge must build.\nOutput: {output}");
            Assert.DoesNotContain("SWIFTBIND052", output);
        }

        // ── _CompileAppleFrameworkSecondBridgeSlice: the OTHER SWIFTBIND052 site. The Apple-direct
        //    pipeline can leave a bridge with only its primary slice, which is worse than no bridge
        //    (a device consumer gets a build-time "no matching framework slice" instead of the
        //    intended runtime degradation), so the target drops it. These assert the severity split
        //    AND the ordering it depends on: MSBuild abandons a target's remaining tasks once a task
        //    errors, so the cleanup has to precede the diagnostic or the error would preserve the
        //    very artifact it fires about.

        [Fact]
        public void SecondBridgeSlice_IncompleteBridge_DefaultRequired_ErrorsAfterDroppingArtifact()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var (output, exitCode, bridgeStillExists, metadata) = RunSecondBridgeSliceDump(bridgeRequired: null, sliceCount: 1);

            Assert.True(exitCode != 0, $"An incomplete bridge must fail the build by default.\nOutput: {output}");
            Assert.Contains("SWIFTBIND052", output);
            // The ordering proof. If the Error were raised above the RemoveDir/sed, the build would
            // still stop here — but it would stop with the primary-only xcframework on disk and
            // metadata claiming the bridge is usable, so a forced continue would pack it.
            Assert.False(bridgeStillExists,
                $"The incomplete bridge must be deleted even though the build errors.\nOutput: {output}");
            Assert.Contains("<_SwiftBindingHasBridgeXCFramework>False<", metadata);
            Assert.Contains("<_SwiftBindingBridgeSliceCount>0<", metadata);
        }

        [Fact]
        public void SecondBridgeSlice_IncompleteBridge_NotRequired_WarnsAndDropsArtifact()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var (output, exitCode, bridgeStillExists, metadata) = RunSecondBridgeSliceDump("false", sliceCount: 1);

            Assert.True(exitCode == 0, $"SwiftBridgeRequired=false must not fail the build.\nOutput: {output}");
            Assert.Contains("SWIFTBIND052", output);
            Assert.DoesNotContain("error SWIFTBIND052", output);
            Assert.False(bridgeStillExists, $"The incomplete bridge must be dropped either way.\nOutput: {output}");
            Assert.Contains("<_SwiftBindingHasBridgeXCFramework>False<", metadata);
        }

        [Fact]
        public void SecondBridgeSlice_CompleteBridge_NeitherArmFiresAndArtifactSurvives()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Negative control. A device+simulator bridge is complete and must be left alone — a
            // gate that fired here would delete every healthy Apple-direct bridge.
            var (output, exitCode, bridgeStillExists, metadata) = RunSecondBridgeSliceDump("true", sliceCount: 2);

            Assert.True(exitCode == 0, $"A complete bridge must build.\nOutput: {output}");
            Assert.DoesNotContain("SWIFTBIND052", output);
            Assert.True(bridgeStillExists, "A complete bridge must not be deleted.");
            Assert.Contains("<_SwiftBindingHasBridgeXCFramework>True<", metadata);
        }

        // ── _BuildMixedObjCCompanion: when the source framework is Mixed, the SDK builds the
        //    emitted ObjC companion (Restore → Build → GetTargetPath) so its managed assembly
        //    can be EMBEDDED into the Swift binding's single nupkg (one xcframework → one
        //    package; no separate companion package, no nuspec <dependency>). These run the
        //    REAL target with a stub companion whose Restore/Build/GetTargetPath are markers
        //    (so no real NuGet restore/build is needed). ──

        [Fact]
        public void BuildMixedObjCCompanion_MixedFramework_RestoresThenBuildsCompanion()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Mixed + companion present: the target must Restore the companion (it is generated
            // during build, so it is not in the parent's restore graph) BEFORE Build, then
            // GetTargetPath to capture the assembly to embed.
            var (output, exitCode) = RunBuildMixedObjCCompanionDump(
                frameworkType: "Mixed", companionPresent: true);

            Assert.True(exitCode == 0, $"_BuildMixedObjCCompanion failed.\nOutput: {output}");
            Assert.Contains("COMPANION_RESTORE", output);
            Assert.Contains("COMPANION_BUILD", output);
            Assert.Contains("COMPANION_GETTARGETPATH", output);
            // Restore must precede Build — the whole point of the explicit restore.
            Assert.True(
                output.IndexOf("COMPANION_RESTORE", StringComparison.Ordinal)
                    < output.IndexOf("COMPANION_BUILD", StringComparison.Ordinal),
                $"Restore must run before Build.\nOutput: {output}");
        }

        [Fact]
        public void BuildMixedObjCCompanion_NonMixedFramework_DoesNotBuildCompanion()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // A pure-Swift binding has no companion. Even with a companion csproj present on
            // disk (defensive — stale artifact), the FrameworkType gate must keep the build
            // from firing so a non-mixed binding never builds a spurious companion.
            var (output, exitCode) = RunBuildMixedObjCCompanionDump(
                frameworkType: "Swift", companionPresent: true);

            Assert.True(exitCode == 0, $"_BuildMixedObjCCompanion failed.\nOutput: {output}");
            Assert.DoesNotContain("COMPANION_RESTORE", output);
            Assert.DoesNotContain("COMPANION_BUILD", output);
        }

        [Fact]
        public void BuildMixedObjCCompanion_MixedButCompanionMissing_IsCleanNoOp()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Metadata says Mixed and names a companion, but the csproj is absent: this build
            // hook is a clean no-op (the fail-closed guard lives at pack time in
            // _ConfigureSwiftBindingPack as SWIFTBIND039, where a missing companion would
            // otherwise ship an ObjC-less package). It must not hard-fail an ordinary build.
            var (output, exitCode) = RunBuildMixedObjCCompanionDump(
                frameworkType: "Mixed", companionPresent: false);

            Assert.True(exitCode == 0, $"_BuildMixedObjCCompanion should no-op, not fail.\nOutput: {output}");
            Assert.DoesNotContain("COMPANION_RESTORE", output);
            Assert.DoesNotContain("COMPANION_BUILD", output);
        }

        [Fact]
        public void BuildMixedObjCCompanion_OuterNoBuild_CompanionBuildDoesNotInheritNoBuild()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Regression (surfaced in SDK 0.14.0): pack-with-no-build sets NoBuild=true as a
            // GLOBAL property, which the <MSBuild> task forwards by default to the out-of-band
            // companion build. With Targets="Build", a real SDK companion's _CheckForBuildWithNoBuild
            // guard then raises NETSDK1085 and the package is never produced. _BuildMixedObjCCompanion
            // must neutralize the inherited NoBuild so the companion builds regardless of how the
            // outer command was launched.
            //
            // Neutralization is by RemoveProperties="NoBuild": the guard fires only on
            // '$(NoBuild)' == 'true', so an absent NoBuild is equally safe, and removing keeps all
            // three companion invocations (Restore/Build/GetTargetPath) on ONE global-property set
            // — differing sets would fork the companion into multiple concurrent build instances.
            // Assert the BEHAVIOR (never a NoBuild that trips the guard), not the literal value.
            var (output, exitCode) = RunBuildMixedObjCCompanionDump(
                frameworkType: "Mixed", companionPresent: true, noBuild: true);

            Assert.True(exitCode == 0, $"_BuildMixedObjCCompanion failed under outer NoBuild.\nOutput: {output}");
            Assert.Contains("COMPANION_BUILD:Config=", output);
            Assert.Contains("COMPANION_BUILD_NOBUILD:[", output);
            Assert.DoesNotContain("COMPANION_BUILD_NOBUILD:[true]", output);
        }

        [Fact]
        public void ConfigureSwiftBindingPack_MixedButNoCompanionCaptured_FailsClosedSWIFTBIND039()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Pack-time fail-closed (the partner to _BuildMixedObjCCompanion's clean no-op at build):
            // metadata says Mixed and names a companion, but the companion csproj is absent so nothing
            // was captured to embed. _ConfigureSwiftBindingPack MUST raise SWIFTBIND039 rather than
            // silently ship a Swift-only package whose consumers hit TypeLoadException on the ObjC types.
            var (output, exitCode) = RunConfigurePackDump(
                frameworkType: "Mixed", companionPresent: false);

            Assert.True(exitCode != 0, $"Expected SWIFTBIND039 to fail the pack.\nOutput: {output}");
            Assert.Contains("SWIFTBIND039", output);
        }

        [Fact]
        public void ConfigureSwiftBindingPack_MixedWithCompanionCaptured_DoesNotFailClosed()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Happy path: a companion csproj is present, so _BuildMixedObjCCompanion captures its
            // assembly (GetTargetPath) and SWIFTBIND039's "nothing captured" condition is false.
            // Pack proceeds — the guard must not misfire when the companion was embedded.
            var (output, exitCode) = RunConfigurePackDump(
                frameworkType: "Mixed", companionPresent: true);

            Assert.True(exitCode == 0, $"Pack should not fail when the companion was captured.\nOutput: {output}");
            Assert.DoesNotContain("SWIFTBIND039", output);
        }

        // The copy TFM is the lib/ folder NuGet packs the managed assembly under: lowercase, with the
        // workload's platform version appended to a versionless TargetFramework. The Apple-framework
        // SDK override selects the surface the generator reads and never relabels the copy, or
        // buildTransitive/ and native/ would land beside another lib/ folder than the assembly's.
        [Theory]
        [InlineData("net10.0-ios", "26.0", "", "", "net10.0-ios26.0")]
        [InlineData("NET10.0-ios", "26.0", "", "", "net10.0-ios26.0")]
        [InlineData("NET11.0-IOS27.2", "27.2", "", "", "net11.0-ios27.2")]
        [InlineData("net10.0-ios", "26.0", "WeatherKit", "27.2", "net10.0-ios26.0")]
        [InlineData("net10.0-maccatalyst27.2", "27.2", "WeatherKit", "", "net10.0-maccatalyst27.2")]
        // With the monikers a .NET SDK build computes, NuGet's own folder name: an alias whose version
        // disagrees with the platform version, or that NuGet normalizes, still lands beside lib/.
        [InlineData("net10.0-ios26.2", "26.0", "WeatherKit", "26.2", "net10.0-ios26.0", ".NETCoreApp,Version=v10.0", "iOS,Version=26.0")]
        [InlineData("net10-ios", "26.0", "", "", "net10.0-ios26.0", ".NETCoreApp,Version=v10.0", "iOS,Version=26.0")]
        public void ComputeSwiftBindingPackTfm_IsTheLibFolderNuGetPacks(string targetFramework, string platformVersion,
            string appleFramework, string sdkOverride, string expected, string frameworkMoniker = "", string platformMoniker = "")
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var dir = Path.Combine(_tempDir, "PackTfm");
            Directory.CreateDirectory(dir);
            var sdkTargetsPath = Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var apple = appleFramework.Length == 0 ? "" : $"<ItemGroup><SwiftAppleFrameworkTarget Include=\"{appleFramework}\" /></ItemGroup>";
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>{targetFramework}</TargetFramework>
                    <TargetPlatformVersion>{platformVersion}</TargetPlatformVersion>
                    <SwiftAppleFrameworkPlatformVersion>{sdkOverride}</SwiftAppleFrameworkPlatformVersion>
                    <TargetFrameworkMoniker>{frameworkMoniker}</TargetFrameworkMoniker>
                    <TargetPlatformMoniker>{platformMoniker}</TargetPlatformMoniker>
                  </PropertyGroup>
                  {apple}
                  <Import Project="$(MSBuildSDKsPath)/Microsoft.NET.Sdk/targets/Microsoft.NET.Sdk.Common.targets" />
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="DumpPackTfm" DependsOnTargets="_ComputeSwiftBindingPackTfm">
                    <Message Importance="high" Text="PACKTFM:[$(_SwiftBindingPackTfm)] NATIVE:[$(_SwiftBindingNativePackRoot)]" />
                  </Target>
                </Project>
                """;
            File.WriteAllText(Path.Combine(dir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(dir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(dir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(dir, "Test.csproj")}\" -t:DumpPackTfm -nologo -v:n");
            var output = result.StdOut + "\n" + result.StdErr;
            Assert.True(result.ExitCode == 0, output);
            Assert.Contains($"PACKTFM:[{expected}] NATIVE:[native/{expected}/]", output);
        }

        [Fact]
        public void ConfigureSwiftBindingPack_SwiftOnly_DoesNotFailClosed()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // A pure-Swift binding has no companion and FrameworkType != Mixed, so SWIFTBIND039's
            // guard is inert. Pack must proceed even though no companion was captured.
            var (output, exitCode) = RunConfigurePackDump(
                frameworkType: "Swift", companionPresent: false);

            Assert.True(exitCode == 0, $"Swift-only pack must not trip the mixed guard.\nOutput: {output}");
            Assert.DoesNotContain("SWIFTBIND039", output);
        }

        [Fact]
        public void ConfigureSwiftBindingPack_SourceDroppedButWrapperMetadataFalse_FailsClosedSWIFTBIND040()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Pack-time source-drop/wrapper divergence: the source xcframework was dropped
            // (_SwiftBindingIncludeSourceXcframework=false, the static-source-with-wrapper decision)
            // but the persisted _SwiftBindingHasWrapperXCFramework is False, so the wrapper is NOT
            // packed either — the nupkg would ship with no native payload. SWIFTBIND038 cannot catch
            // this (it is gated on HasWrapper=='True'), so _ConfigureSwiftBindingPack must fail closed
            // with SWIFTBIND040. Swift-only + no companion keeps SWIFTBIND039 inert so the failure is
            // unambiguously the native-carrier guard.
            var (output, exitCode) = RunConfigurePackDump(
                frameworkType: "Swift", companionPresent: false, includeSourceXcframework: "false");

            Assert.True(exitCode != 0, $"Expected SWIFTBIND040 to fail the pack.\nOutput: {output}");
            Assert.Contains("SWIFTBIND040", output);
            Assert.DoesNotContain("SWIFTBIND039", output);
        }

        // ── _ReferenceMixedObjCCompanion: an SDK-direct consumer (path b) IS the binding and
        //    compiles its own C# against the ObjC types, so it needs an explicit assembly
        //    Reference to the companion _BuildMixedObjCCompanion built out-of-band. A <Reference>
        //    (not a <ProjectReference>) never promotes to a nuspec <dependency>, so the
        //    one-xcframework → one-package contract is preserved. ──

        [Fact]
        public void ReferenceMixedObjCCompanion_MixedFramework_InjectsCompanionReference()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Mixed + companion present: _BuildMixedObjCCompanion captures the companion assembly
            // and _ReferenceMixedObjCCompanion must inject it as a <Reference> so the SDK-direct
            // consumer's own C# sees the ObjC types (otherwise CS0246 / TypeLoadException).
            var (output, exitCode) = RunReferenceMixedObjCCompanionDump(
                frameworkType: "Mixed", companionPresent: true);

            Assert.True(exitCode == 0, $"_ReferenceMixedObjCCompanion failed.\nOutput: {output}");
            Assert.Contains("REF:", output);
            Assert.Contains("stub-companion.dll", output);
        }

        [Fact]
        public void ReferenceMixedObjCCompanion_NonMixedFramework_InjectsNothing()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // A pure-Swift binding has no companion: nothing was captured, so the gated ItemGroup
            // must stay inert and inject no companion Reference.
            var (output, exitCode) = RunReferenceMixedObjCCompanionDump(
                frameworkType: "Swift", companionPresent: true);

            Assert.True(exitCode == 0, $"_ReferenceMixedObjCCompanion failed.\nOutput: {output}");
            Assert.DoesNotContain("stub-companion.dll", output);
        }

        [Fact]
        public void ReferenceMixedObjCCompanion_NonPackableMixedNoCompanion_FailsClosedSWIFTBIND041()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // SDK-direct shape (path b): a non-packable project IS the binding and compiles its own C#
            // against the ObjC types, but the companion was not captured (csproj absent). There is no
            // later pack step to fail closed (SWIFTBIND039 only runs at pack), so the silent no-op would
            // surface as a confusing CS0246. _ReferenceMixedObjCCompanion must fail closed with
            // SWIFTBIND041 instead.
            var (output, exitCode) = RunReferenceMixedObjCCompanionDump(
                frameworkType: "Mixed", companionPresent: false, isPackable: "false");

            Assert.True(exitCode != 0, $"Expected SWIFTBIND041 to fail the build.\nOutput: {output}");
            Assert.Contains("SWIFTBIND041", output);
        }

        [Fact]
        public void ReferenceMixedObjCCompanion_PackableMixedNoCompanion_DefersToPack()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Packable binding (path a) with the same missing-companion state: SWIFTBIND041 is scoped to
            // non-packable projects, so the build must stay a clean no-op and defer the fail-closed to
            // pack time (SWIFTBIND039). This locks in that the new path-b guard does NOT regress the
            // documented build-no-op behavior for a packable mixed binding.
            var (output, exitCode) = RunReferenceMixedObjCCompanionDump(
                frameworkType: "Mixed", companionPresent: false, isPackable: "true");

            Assert.True(exitCode == 0, $"Packable build should no-op, not fail.\nOutput: {output}");
            Assert.DoesNotContain("SWIFTBIND041", output);
        }

        [Fact]
        public void ReferenceMixedObjCCompanion_ProducerHookDidNotFire_StillInjectsCompanionReference()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // _ReferenceMixedObjCCompanion must not depend on its producer having been pulled in by
            // an AfterTargets hook — that hook does NOT fire in every request that runs this target,
            // and when it doesn't the companion reference is silently lost for the whole project.
            //
            // How that happens in a real build: MSBuild runs a target at most once per project
            // CONFIGURATION, and one configuration serves a separate build request per requester —
            // the app's ResolveProjectReferences and, for a binding a sibling binding also
            // references, that sibling's out-of-band prep-build (_BuildSiblingSwiftBindingDeps,
            // Targets="Build"). A request that blocks inside a nested <MSBuild> call yields its
            // node and the scheduler starts another queued request against the SAME configuration.
            // _BuildMixedObjCCompanion is exactly such a call — it restores, builds and queries the
            // ObjC companion out of band, which takes seconds. The request that gets scheduled in
            // that window skips _GenerateSwiftBindings (already built configuration-wide), so
            // _BuildMixedObjCCompanion — reachable only through that target's AfterTargets hook —
            // is never scheduled in it, while _ReferenceMixedObjCCompanion still runs off its own
            // BeforeTargets="ResolveProjectReferences" trigger. It injects nothing, MSBuild caches
            // that empty result for the configuration, and the original request never gets to run
            // it either.
            //
            // This models that request's state directly rather than trying to win a scheduler race:
            // _GenerateSwiftBindings is replaced by a hook-less no-op, so its AfterTargets chain
            // cannot fire, and ResolveProjectReferences is driven as the entry target. That is the
            // exact precondition — "this request reaches ResolveProjectReferences without the
            // producer chain having fired in it" — and it is deterministic. Naming the producer in
            // DependsOnTargets is what makes the injection survive it; with only AfterTargets this
            // dump comes back empty, which is the ~70x CS0234 that a real mixed binding shows (no
            // diagnostic, because SWIFTBIND041 is deliberately scoped to non-packable projects).
            var bindingDir = Path.Combine(_tempDir, "HookMixed.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingPackageVersion>1.0.0</_SwiftBindingPackageVersion>
                    <_SwiftBindingModuleName>Mixed</_SwiftBindingModuleName>
                    <_SwiftBindingFrameworkType>Mixed</_SwiftBindingFrameworkType>
                    <_SwiftBindingObjCProjectName>Mixed.ObjC.iOS.csproj</_SwiftBindingObjCProjectName>
                  </PropertyGroup>
                </Project>
                """);

            File.WriteAllText(Path.Combine(intermediateDir, "Mixed.ObjC.iOS.csproj"), """
                <Project>
                  <Target Name="Restore" />
                  <Target Name="Build" />
                  <Target Name="GetTargetPath" Returns="@(_StubCompanionOutput)">
                    <ItemGroup>
                      <_StubCompanionOutput Include="$(MSBuildProjectDirectory)/stub-companion.dll" />
                    </ItemGroup>
                  </Target>
                </Project>
                """);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // IsPackable=true is the shape that hides the bug: SWIFTBIND041 is scoped to
            // non-packable projects, so a packable binding that loses the reference fails only at
            // csc. TestDump hangs off ResolveProjectReferences so it observes @(Reference) exactly
            // as the compile would.
            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <IsPackable>true</IsPackable>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                  <Target Name="_GenerateSwiftBindings" />
                  <Target Name="_GenerateSwiftBindingsAppleFramework" />
                  <Target Name="_SynthesizeAppleFrameworkXcframework" />
                  <Target Name="_CompileSwiftWrapper" />
                  <Target Name="_ResolveSwiftFrameworkDependencies" />
                  <Target Name="TestDump" AfterTargets="ResolveProjectReferences">
                    <Message Importance="high" Text="REF:%(Reference.Identity)" Condition="'@(Reference)' != ''" />
                  </Target>
                </Project>
                """);

            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -restore -t:ResolveProjectReferences -nologo -v:n");
            var output = result.StdOut + "\n" + result.StdErr;

            Assert.True(result.ExitCode == 0, $"ResolveProjectReferences failed.\nOutput: {output}");
            Assert.Contains("stub-companion.dll", output);
        }

        /// <summary>
        /// Runs the REAL _ComputeSwiftBindingSourceXcframeworkInclusion target against a
        /// binding-metadata.props carrying <paramref name="linkageNode"/>, optionally with the
        /// wrapper xcframework present on disk, and returns build output containing
        /// <c>INCLUDE:$(_SwiftBindingIncludeSourceXcframework)</c>.
        /// </summary>
        private string RunComputeInclusionDump(string linkageNode, bool wrapperOnDisk)
        {
            var bindingDir = Path.Combine(_tempDir, "Mixed.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            // The compute target checks Exists($(_SwiftBindingIntermediateDir)<WrapperModule>.xcframework).
            if (wrapperOnDisk)
                Directory.CreateDirectory(Path.Combine(intermediateDir, "MixedSwiftBindings.xcframework"));

            var metadataProps = $"""
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingPackageVersion>1.0.0</_SwiftBindingPackageVersion>
                    <_SwiftBindingMinimumOSVersion>15.0</_SwiftBindingMinimumOSVersion>
                    <_SwiftBindingModuleName>Mixed</_SwiftBindingModuleName>
                    <_SwiftBindingIsVersionPlaceholder>False</_SwiftBindingIsVersionPlaceholder>
                    <_SwiftBindingHasWrapperXCFramework>True</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingWrapperModuleName>MixedSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingWrapperSliceCount>1</_SwiftBindingWrapperSliceCount>
                    {linkageNode}
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), metadataProps);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                  <Target Name="TestDump" DependsOnTargets="_ComputeSwiftBindingSourceXcframeworkInclusion">
                    <Message Importance="High" Text="INCLUDE:$(_SwiftBindingIncludeSourceXcframework)" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"_ComputeSwiftBindingSourceXcframeworkInclusion test failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");
            return result.StdOut + "\n" + result.StdErr;
        }

        /// <summary>
        /// Runs the REAL _ResolveSwiftNativeReferences target (the live-disk SDK consumer of the
        /// inclusion decision) over a static-linkage binding with a single source xcframework, and
        /// returns the dumped <c>@(NativeReference)</c> identities. The generator/wrapper-compile
        /// dependency targets are stubbed empty so only _ComputeSwiftBindingSourceXcframeworkInclusion
        /// does real work; <paramref name="wrapperOnDisk"/> drives the carrier's presence.
        /// </summary>
        private (string Output, int ExitCode) RunResolveNativeReferencesDump(
            bool wrapperOnDisk,
            string hasWrapperMetadata = "True")
        {
            var bindingDir = Path.Combine(_tempDir, "MixedResolve.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            var sourceXcfw = Path.Combine(bindingDir, "Mixed.xcframework");
            Directory.CreateDirectory(sourceXcfw);
            if (wrapperOnDisk)
                Directory.CreateDirectory(Path.Combine(intermediateDir, "MixedSwiftBindings.xcframework"));

            // The compute target self-peeks linkage + wrapper module name from this props file.
            var metadataProps = """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingSourceNativeLinkage>Static</_SwiftBindingSourceNativeLinkage>
                    <_SwiftBindingWrapperModuleName>MixedSwiftBindings</_SwiftBindingWrapperModuleName>
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), metadataProps);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // Stub the heavy DependsOnTargets of _ResolveSwiftNativeReferences so it runs without the
            // generator/wrapper compile; the source/wrapper metadata it reads is set directly here.
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                    <_SwiftBindingWrapperModuleName>MixedSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingHasWrapperXCFramework>{hasWrapperMetadata}</_SwiftBindingHasWrapperXCFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftFramework Include="{sourceXcfw}" />
                  </ItemGroup>
                  <!-- Stub the generator/validation deps so only _ResolveSwiftNativeReferences and
                       _ComputeSwiftBindingSourceXcframeworkInclusion do real work. Overriding
                       _ValidateSwiftPackageItems also drops its BeforeTargets hook, so the net10.0
                       TFM guard (SWIFTBIND010) does not fire in this non-Apple-TFM harness. -->
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_GenerateSwiftBindings" />
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="_UpdateSwiftWrapperMetadata" />
                  <Target Name="_UpdateSwiftBridgeMetadata" />
                  <Target Name="TestDump" DependsOnTargets="_ResolveSwiftNativeReferences">
                    <Message Importance="High" Text="NREF:@(NativeReference)" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            return (result.StdOut + "\n" + result.StdErr, result.ExitCode);
        }

        /// <summary>
        /// Runs the REAL _UpdateSwiftWrapperMetadata + _ValidateSwiftWrapperCompilation pair over a
        /// binding-metadata.props whose <c>_SwiftBindingWrapperUnmetContractArchitectures</c> element
        /// carries <paramref name="unmetContractArchs"/>. This is the SDK-side half of fix #4 that a
        /// generator exit code alone cannot enforce: the compile-wrapper Exec runs with
        /// ContinueOnError="WarnAndContinue", so the generator's non-zero exit on an unmet explicit-arch
        /// contract is swallowed — the violation only fails the build because _UpdateSwiftWrapperMetadata
        /// re-peeks the persisted element and _ValidateSwiftWrapperCompilation turns a non-empty value
        /// into a SWIFTBIND056 error. An empty element (a satisfied contract) leaves the property unset.
        /// </summary>
        private (string Output, int ExitCode) RunValidateWrapperContractDump(string unmetContractArchs, string unroutedBridgesCause = "")
        {
            var bindingDir = Path.Combine(_tempDir, "ContractValidate.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            // The working primary is on disk and recorded present (HasWrapper=True) — the contract
            // violation is purely the unmet EXTRA arch, persisted in its own element (non-empty here).
            var metadataProps = $"""
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingHasWrapperXCFramework>True</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingWrapperModuleName>MixedSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingWrapperSliceCount>1</_SwiftBindingWrapperSliceCount>
                    <_SwiftBindingWrapperUnmetContractArchitectures>{unmetContractArchs}</_SwiftBindingWrapperUnmetContractArchitectures>
                    <_SwiftBindingUnroutedBridgesCause>{unroutedBridgesCause}</_SwiftBindingUnroutedBridgesCause>
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), metadataProps);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // Stub every other AfterTargets="_UpdateSwiftWrapperMetadata" hook and the heavy deps so only
            // _UpdateSwiftWrapperMetadata (re-peek) and _ValidateSwiftWrapperCompilation (the gate) run.
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                    <_SwiftBindingWrapperModuleName>MixedSwiftBindings</_SwiftBindingWrapperModuleName>
                  </PropertyGroup>
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_GenerateSwiftBindings" />
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="_CompileSwiftUIBridge" />
                  <Target Name="TestDump" DependsOnTargets="_UpdateSwiftWrapperMetadata">
                    <Message Importance="High" Text="VALIDATED" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            return (result.StdOut + "\n" + result.StdErr, result.ExitCode);
        }

        /// <summary>
        /// Runs the REAL _UpdateSwiftWrapperMetadata + _ValidateSwiftWrapperCompilation pair over a
        /// binding-metadata.props whose <c>_SwiftBindingHasWrapperXCFramework</c> element carries
        /// <paramref name="hasWrapperXcframework"/>, with <c>SwiftWrapperRequired</c> set to
        /// <paramref name="wrapperRequired"/> (left unset — i.e. taking the Sdk.props default — when
        /// null). Sibling of <see cref="RunValidateWrapperContractDump"/>: same target pair, but it
        /// drives the SWIFTBIND051 severity split rather than the arch contract, so the unmet-arch
        /// element is always empty here.
        /// </summary>
        private (string Output, int ExitCode) RunValidateWrapperRequiredDump(
            string? wrapperRequired,
            string hasWrapperXcframework = "False")
        {
            var bindingDir = Path.Combine(_tempDir, $"RequiredValidate{wrapperRequired ?? "default"}{hasWrapperXcframework}.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            var metadataProps = $"""
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingHasWrapperXCFramework>{hasWrapperXcframework}</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingWrapperModuleName>MixedSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingWrapperSliceCount>1</_SwiftBindingWrapperSliceCount>
                    <_SwiftBindingWrapperUnmetContractArchitectures></_SwiftBindingWrapperUnmetContractArchitectures>
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), metadataProps);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var sdkPropsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.props");

            // Null means "say nothing" so the Sdk.props default is what the gate reads — writing an
            // explicit true here would test the literal rather than the default.
            var requiredProperty = wrapperRequired is null
                ? string.Empty
                : $"<SwiftWrapperRequired>{wrapperRequired}</SwiftWrapperRequired>";

            // Imports the REAL Sdk.props (which itself pulls in Microsoft.NET.Sdk's) rather than
            // Microsoft's alone: the default this helper exercises is declared there, so a harness
            // that skipped it would report "unset" and take the warn arm no matter what ships.
            var project = $"""
                <Project>
                  <Import Project="{sdkPropsPath}" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    {requiredProperty}
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                    <_SwiftBindingWrapperModuleName>MixedSwiftBindings</_SwiftBindingWrapperModuleName>
                  </PropertyGroup>
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_GenerateSwiftBindings" />
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="_CompileSwiftUIBridge" />
                  <Target Name="TestDump" DependsOnTargets="_UpdateSwiftWrapperMetadata">
                    <Message Importance="High" Text="VALIDATED" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            return (result.StdOut + "\n" + result.StdErr, result.ExitCode);
        }

        /// <summary>
        /// Runs the REAL _UpdateSwiftBridgeMetadata + _ValidateSwiftBridgeCompilation pair over a
        /// binding-metadata.props whose <c>_SwiftBindingHasBridgeXCFramework</c> element carries
        /// <paramref name="hasBridgeXcframework"/>, with <c>SwiftBridgeRequired</c> set to
        /// <paramref name="bridgeRequired"/> (left unset — i.e. taking the Sdk.props default — when
        /// null). <paramref name="hasBridgeSwift"/> drives the target's own Condition, which is what
        /// keeps the gate inert for bindings that generate no bridge at all.
        ///
        /// <c>_CompileSwiftUIBridge</c> is stubbed to an empty target that KEEPS its
        /// <c>AfterTargets</c> — replacing it outright would also drop the hook, and then
        /// _UpdateSwiftBridgeMetadata (anchored on it) would never run, leaving the gate unreached
        /// and every assertion here vacuously green. The stub stands in for the real Exec, whose
        /// ContinueOnError is precisely why the metadata flag is the only signal that survives.
        /// </summary>
        private (string Output, int ExitCode) RunValidateBridgeRequiredDump(
            string? bridgeRequired,
            string hasBridgeXcframework = "False",
            string hasBridgeSwift = "True")
        {
            var bindingDir = Path.Combine(_tempDir,
                $"BridgeValidate{bridgeRequired ?? "default"}{hasBridgeXcframework}{hasBridgeSwift}.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            // The wrapper flag is True so the sibling SWIFTBIND051 gate stays silent — this helper
            // must observe the bridge arm alone, not a wrapper failure wearing a bridge's name.
            var metadataProps = $"""
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingHasWrapperXCFramework>True</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingWrapperModuleName>MixedSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingWrapperSliceCount>1</_SwiftBindingWrapperSliceCount>
                    <_SwiftBindingWrapperUnmetContractArchitectures></_SwiftBindingWrapperUnmetContractArchitectures>
                    <_SwiftBindingHasBridgeXCFramework>{hasBridgeXcframework}</_SwiftBindingHasBridgeXCFramework>
                    <_SwiftBindingBridgeSliceCount>0</_SwiftBindingBridgeSliceCount>
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), metadataProps);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var sdkPropsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.props");

            var requiredProperty = bridgeRequired is null
                ? string.Empty
                : $"<SwiftBridgeRequired>{bridgeRequired}</SwiftBridgeRequired>";

            var project = $"""
                <Project>
                  <Import Project="{sdkPropsPath}" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    {requiredProperty}
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                    <_SwiftBindingHasBridgeSwift>{hasBridgeSwift}</_SwiftBindingHasBridgeSwift>
                    <_SwiftBindingBridgeModuleName>MixedBridge</_SwiftBindingBridgeModuleName>
                  </PropertyGroup>
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_GenerateSwiftBindings" />
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="_CompileSwiftUIBridge" AfterTargets="_UpdateSwiftWrapperMetadata" />
                  <Target Name="TestDump" DependsOnTargets="_UpdateSwiftWrapperMetadata">
                    <Message Importance="High" Text="VALIDATED" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            return (result.StdOut + "\n" + result.StdErr, result.ExitCode);
        }

        /// <summary>
        /// Runs the REAL _CompileAppleFrameworkSecondBridgeSlice over a synthesized bridge
        /// xcframework carrying <paramref name="sliceCount"/> slice directories, and reports what
        /// survived: build output, exit code, whether the bridge directory still exists, and the
        /// post-run binding-metadata.props text.
        ///
        /// The target's compile/merge Execs all gate on <c>_AFB_NeedsSecondSlice</c>, which stays
        /// false while <c>_AFW_OtherSdk</c> is empty — so nothing invokes swiftc and only the
        /// incomplete-bridge tail block runs. That tail block is what the tests are about, and it
        /// deliberately runs regardless of whether a second-slice attempt happened this build (it
        /// also repairs a bridge left primary-only by an interrupted earlier build).
        /// </summary>
        private (string Output, int ExitCode, bool BridgeExists, string Metadata) RunSecondBridgeSliceDump(
            string? bridgeRequired,
            int sliceCount)
        {
            var bindingDir = Path.Combine(_tempDir, $"SecondBridge{bridgeRequired ?? "default"}{sliceCount}.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            // A bridge xcframework is a directory of per-platform slice directories; the target
            // counts children matching '*-*'. One slice is the primary-only shape it must drop.
            var bridgePath = Path.Combine(intermediateDir, "MixedBridge.xcframework");
            Directory.CreateDirectory(bridgePath);
            var sliceNames = new[] { "ios-arm64_x86_64-simulator", "ios-arm64" };
            for (var i = 0; i < sliceCount; i++)
                Directory.CreateDirectory(Path.Combine(bridgePath, sliceNames[i]));

            var metadataPath = Path.Combine(intermediateDir, "binding-metadata.props");
            File.WriteAllText(metadataPath, """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingHasBridgeXCFramework>True</_SwiftBindingHasBridgeXCFramework>
                    <_SwiftBindingBridgeSliceCount>1</_SwiftBindingBridgeSliceCount>
                  </PropertyGroup>
                </Project>
                """);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var sdkPropsPath = Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.props");

            var requiredProperty = bridgeRequired is null
                ? string.Empty
                : $"<SwiftBridgeRequired>{bridgeRequired}</SwiftBridgeRequired>";

            // The stub keeps AfterTargets="_CompileAppleFrameworkSecondWrapperSlice" off the real
            // target, so the harness drives it through TestDump instead of the Apple-direct chain.
            var project = $"""
                <Project>
                  <Import Project="{sdkPropsPath}" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    {requiredProperty}
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                    <_SwiftBindingTargetKind>AppleFramework</_SwiftBindingTargetKind>
                    <_SwiftBindingHasSimulatorSlice>true</_SwiftBindingHasSimulatorSlice>
                    <_AFW_BridgePath>{bridgePath}</_AFW_BridgePath>
                    <_AFW_BridgeModule>MixedBridge</_AFW_BridgeModule>
                    <_AFW_OtherSdk></_AFW_OtherSdk>
                  </PropertyGroup>
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_GenerateSwiftBindings" />
                  <Target Name="_GenerateSwiftBindingsAppleFramework" />
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="_CompileAppleFrameworkSecondWrapperSlice" />
                  <Target Name="TestDump" DependsOnTargets="_CompileAppleFrameworkSecondBridgeSlice">
                    <Message Importance="High" Text="VALIDATED" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            return (result.StdOut + "\n" + result.StdErr, result.ExitCode,
                    Directory.Exists(bridgePath), File.ReadAllText(metadataPath));
        }

        /// <summary>
        /// Runs the REAL GetNativeManifest target (the ProjectReference-consumer path, path c) via a
        /// TestDump that depends on it, then dumps the resolved <c>@(_SwiftBindingNativeManifest)</c>
        /// into a manifest file. Mirrors <see cref="RunResolveNativeReferencesDump"/> but exercises the
        /// distinct manifest path: GetNativeManifest peeks <c>_GNM_HasWrapper</c> from the PROPS file
        /// (not the project property), so <paramref name="hasWrapperMetadata"/> is written into
        /// binding-metadata.props here. Static linkage + <paramref name="wrapperOnDisk"/> drive
        /// _ComputeSwiftBindingSourceXcframeworkInclusion (the real DependsOnTarget) to drop the source.
        /// </summary>
        private (string Output, int ExitCode, string ProjectPath, string SourcePath, string IntermediatePath,
            string WrapperPath, string BridgePath, string[] ManifestPaths, string SearchManifestPath)
            RunGetNativeManifestDump(
            bool wrapperOnDisk,
            string hasWrapperMetadata = "True",
            bool bridgeOnDisk = false,
            string intermediateMode = "absolute",
            bool relativeSource = false)
        {
            var bindingDir = Path.Combine(_tempDir, "GetManifest.Swift.iOS");
            Directory.CreateDirectory(bindingDir);

            var sourceXcfw = Path.Combine(bindingDir, "Mixed.xcframework");
            Directory.CreateDirectory(sourceXcfw);
            var sourceInclude = relativeSource ? Path.GetRelativePath(bindingDir, sourceXcfw) : sourceXcfw;

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var configuredIntermediate = intermediateMode switch
            {
                "absolute" => Path.Combine(bindingDir, "absolute-obj", "swift-binding") + "/",
                "relative" => "relative-obj/swift-binding/",
                "artifacts" => string.Empty,
                _ => throw new ArgumentOutOfRangeException(nameof(intermediateMode), intermediateMode, null),
            };
            var artifactsPath = Path.Combine(_tempDir, "artifacts-output");
            var manifestPath = Path.Combine(bindingDir, "native-manifest.txt");
            var searchManifestPath = Path.Combine(bindingDir, "framework-search-manifest.txt");
            var intermediateReceiptPath = Path.Combine(bindingDir, "intermediate-path.txt");
            var artifactsProperties = intermediateMode == "artifacts"
                ? $"""
                    <UseArtifactsOutput>true</UseArtifactsOutput>
                    <ArtifactsPath>{artifactsPath}</ArtifactsPath>
                    """
                : string.Empty;
            var intermediateOverride = intermediateMode == "artifacts"
                ? string.Empty
                : $"<_SwiftBindingIntermediateDir>{configuredIntermediate}</_SwiftBindingIntermediateDir>";

            // Stub _DiscoverSwiftFrameworks (GetNativeManifest's other DependsOnTarget) but let
            // _ComputeSwiftBindingSourceXcframeworkInclusion run for real so the source-drop decision
            // is the genuine on-disk one.
            var project = $"""
                <Project>
                  <PropertyGroup>
                    {artifactsProperties}
                  </PropertyGroup>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    {intermediateOverride}
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftFramework Include="{sourceInclude}" />
                  </ItemGroup>
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="TestIntermediate">
                    <WriteLinesToFile File="{intermediateReceiptPath}" Lines="$(_SwiftBindingIntermediateDir)" Overwrite="true" />
                  </Target>
                  <Target Name="TestDump" DependsOnTargets="GetNativeManifest">
                    <WriteLinesToFile File="{manifestPath}" Lines="@(_SwiftBindingNativeManifest)" Overwrite="true" />
                  </Target>
                  <Target Name="TestSearchDump" DependsOnTargets="GetSwiftFrameworkSearchPaths">
                    <WriteLinesToFile File="{searchManifestPath}" Lines="@(_SwiftBindingFrameworkSearchPath)" Overwrite="true" />
                  </Target>
                </Project>
                """;

            var projectPath = Path.Combine(bindingDir, "Test.csproj");
            File.WriteAllText(projectPath, project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var intermediateResult = RunDotnet($"msbuild \"{projectPath}\" -t:TestIntermediate -nologo -v:n");
            Assert.True(intermediateResult.ExitCode == 0,
                $"Failed to evaluate _SwiftBindingIntermediateDir.\nStdErr: {intermediateResult.StdErr}\nStdOut: {intermediateResult.StdOut}");
            var evaluatedIntermediate = File.ReadAllText(intermediateReceiptPath).Trim();
            var intermediateDir = Path.IsPathFullyQualified(evaluatedIntermediate)
                ? evaluatedIntermediate
                : Path.GetFullPath(evaluatedIntermediate, bindingDir);
            Directory.CreateDirectory(intermediateDir);

            var wrapperPath = Path.Combine(intermediateDir, "MixedSwiftBindings.xcframework");
            var bridgePath = Path.Combine(intermediateDir, "MixedBridge.xcframework");
            if (wrapperOnDisk)
                Directory.CreateDirectory(wrapperPath);
            if (bridgeOnDisk)
                Directory.CreateDirectory(bridgePath);

            // GetNativeManifest self-peeks linkage (via _ComputeSwiftBindingSourceXcframeworkInclusion),
            // module names, and presence signals from this props file. These persisted signals are
            // deliberately distinct from the on-disk source-drop decision.
            var metadataProps = $"""
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingSourceNativeLinkage>Static</_SwiftBindingSourceNativeLinkage>
                    <_SwiftBindingWrapperModuleName>MixedSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingHasWrapperXCFramework>{hasWrapperMetadata}</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingBridgeModuleName>MixedBridge</_SwiftBindingBridgeModuleName>
                    <_SwiftBindingHasBridgeXCFramework>{bridgeOnDisk}</_SwiftBindingHasBridgeXCFramework>
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), metadataProps);

            var result = RunDotnet($"msbuild \"{projectPath}\" -t:TestDump -nologo -v:n");
            var manifestPaths = File.Exists(manifestPath)
                ? File.ReadAllLines(manifestPath).Where(path => !string.IsNullOrWhiteSpace(path)).ToArray()
                : Array.Empty<string>();
            return (result.StdOut + "\n" + result.StdErr, result.ExitCode, projectPath, sourceXcfw, intermediateDir,
                wrapperPath, bridgePath, manifestPaths, searchManifestPath);
        }

        /// <summary>
        /// Runs the REAL _BuildMixedObjCCompanion target directly. A binding-metadata.props is
        /// planted with the given <paramref name="frameworkType"/> and an ObjC companion project
        /// name. When <paramref name="companionPresent"/> is true a STUB companion csproj is
        /// written at that name: a plain (SDK-less) project exposing marker <c>Restore</c>,
        /// <c>Build</c>, and <c>GetTargetPath</c> targets, so the <c>&lt;MSBuild&gt;</c> calls
        /// under test run without a real NuGet restore/build. Each marker echoes a token so the
        /// test can assert Restore-then-Build fired (and the assembly was captured). Returns
        /// build output + exit code.
        /// </summary>
        private (string Output, int ExitCode) RunBuildMixedObjCCompanionDump(
            string frameworkType,
            bool companionPresent,
            string objCProjectName = "Mixed.ObjC.iOS.csproj",
            bool noBuild = false)
        {
            var bindingDir = Path.Combine(_tempDir, "Mixed.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            var metadataProps = $"""
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingPackageVersion>1.0.0</_SwiftBindingPackageVersion>
                    <_SwiftBindingModuleName>Mixed</_SwiftBindingModuleName>
                    <_SwiftBindingFrameworkType>{frameworkType}</_SwiftBindingFrameworkType>
                    <_SwiftBindingObjCProjectName>{objCProjectName}</_SwiftBindingObjCProjectName>
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), metadataProps);

            if (companionPresent)
            {
                // Stub companion: a plain (SDK-less) project exposing marker Restore/Build/
                // GetTargetPath. The real companion would `<Import>` Microsoft.NET.Sdk and run
                // NuGet restore + a real build; here we only need to prove the SDK target invokes
                // them (Restore before Build) and captures the assembly path via GetTargetPath, so
                // the markers echo back and GetTargetPath returns a stand-in assembly path.
                File.WriteAllText(Path.Combine(intermediateDir, objCProjectName), """
                    <Project>
                      <Target Name="Restore">
                        <Message Importance="high" Text="COMPANION_RESTORE:Config=$(Configuration)" />
                      </Target>
                      <Target Name="Build">
                        <Message Importance="high" Text="COMPANION_BUILD:Config=$(Configuration)" />
                        <!-- Echo the NoBuild the parent <MSBuild> task forwarded. A real SDK companion
                             would trip NETSDK1085 here if NoBuild=true rode in; this SDK-less stub can't
                             import that guard, so the test asserts on the propagated value instead. -->
                        <Message Importance="high" Text="COMPANION_BUILD_NOBUILD:[$(NoBuild)]" />
                      </Target>
                      <Target Name="GetTargetPath" Returns="@(_StubCompanionOutput)">
                        <Message Importance="high" Text="COMPANION_GETTARGETPATH" />
                        <ItemGroup>
                          <_StubCompanionOutput Include="$(MSBuildProjectDirectory)/stub-companion.dll" />
                        </ItemGroup>
                      </Target>
                    </Project>
                    """);
            }

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // _SwiftBindingIntermediateDir is set AFTER the Sdk.targets import because
            // Sdk.targets redefines it from $(IntermediateOutputPath), which would overwrite us.
            // IsPackable=true models a packable Library binding (path a): _ReferenceMixedObjCCompanion
            // fires via AfterTargets even under a bare -t:_BuildMixedObjCCompanion, and its SWIFTBIND041
            // guard is scoped to non-packable (path b) projects. Setting it true here keeps the
            // "Mixed + companion absent" build a clean no-op that defers to pack-time SWIFTBIND039.
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <IsPackable>true</IsPackable>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                </Project>
                """;

            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            // -p:NoBuild=true models `dotnet pack --no-build`, which sets NoBuild as a GLOBAL
            // property that the MSBuild task forwards to the out-of-band companion build.
            var noBuildArg = noBuild ? " -p:NoBuild=true" : "";
            var result = RunDotnet(
                $"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:_BuildMixedObjCCompanion -nologo -v:n{noBuildArg}");
            return (result.StdOut + "\n" + result.StdErr, result.ExitCode);
        }

        /// <summary>
        /// Runs the REAL _ReferenceMixedObjCCompanion target via a TestDump target that depends on
        /// _BuildMixedObjCCompanion (so the companion is built/captured first and the AfterTargets
        /// hook fires), then dumps the project-wide <c>@(Reference)</c> items as <c>REF:</c> lines.
        /// Uses the same stub companion as <see cref="RunBuildMixedObjCCompanionDump"/> (GetTargetPath
        /// returns stub-companion.dll), so a Mixed binding's dump contains the companion path and a
        /// non-mixed one does not. Returns build output + exit code.
        /// </summary>
        private (string Output, int ExitCode) RunReferenceMixedObjCCompanionDump(
            string frameworkType,
            bool companionPresent,
            string objCProjectName = "Mixed.ObjC.iOS.csproj",
            string isPackable = "true")
        {
            var bindingDir = Path.Combine(_tempDir, "RefMixed.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            var metadataProps = $"""
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingPackageVersion>1.0.0</_SwiftBindingPackageVersion>
                    <_SwiftBindingModuleName>Mixed</_SwiftBindingModuleName>
                    <_SwiftBindingFrameworkType>{frameworkType}</_SwiftBindingFrameworkType>
                    <_SwiftBindingObjCProjectName>{objCProjectName}</_SwiftBindingObjCProjectName>
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), metadataProps);

            if (companionPresent)
            {
                // Same stub as the build-companion dump: marker Restore/Build and a GetTargetPath
                // that returns a stand-in assembly path captured into _SwiftBindingCompanionBuildOutput.
                File.WriteAllText(Path.Combine(intermediateDir, objCProjectName), """
                    <Project>
                      <Target Name="Restore" />
                      <Target Name="Build" />
                      <Target Name="GetTargetPath" Returns="@(_StubCompanionOutput)">
                        <ItemGroup>
                          <_StubCompanionOutput Include="$(MSBuildProjectDirectory)/stub-companion.dll" />
                        </ItemGroup>
                      </Target>
                    </Project>
                    """);
            }

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // TestDump depends on _BuildMixedObjCCompanion so it runs first; its AfterTargets hook
            // (_ReferenceMixedObjCCompanion) then injects @(Reference) before TestDump's body dumps it.
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <IsPackable>{isPackable}</IsPackable>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                  <Target Name="TestDump" DependsOnTargets="_BuildMixedObjCCompanion">
                    <Message Importance="high" Text="REF:%(Reference.Identity)" Condition="'@(Reference)' != ''" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            return (result.StdOut + "\n" + result.StdErr, result.ExitCode);
        }

        /// <summary>
        /// Runs the REAL _ConfigureSwiftBindingPack target (the pack-time inner-graph target that
        /// stages TfmSpecificPackageFile entries and hosts the SWIFTBIND039 fail-closed guard) with
        /// Mixed metadata. The heavy DependsOnTargets and BeforeTargets hooks (framework discovery,
        /// slicing, validation, generation) are stubbed empty so only _BuildMixedObjCCompanion —
        /// which captures the companion assembly, or not — and the guard logic do real work. When
        /// <paramref name="companionPresent"/> is false NO companion csproj is on disk, so nothing is
        /// captured to embed and SWIFTBIND039 must fire. _SwiftBindingHasWrapperXCFramework=False
        /// keeps the sibling SWIFTBIND038 guard from firing first and masking SWIFTBIND039.
        /// </summary>
        private (string Output, int ExitCode) RunConfigurePackDump(
            string frameworkType,
            bool companionPresent,
            string objCProjectName = "Mixed.ObjC.iOS.csproj",
            string includeSourceXcframework = "")
        {
            var bindingDir = Path.Combine(_tempDir, "MixedPack.Swift.iOS");
            Directory.CreateDirectory(bindingDir);
            var intermediateDir = Path.Combine(bindingDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            var metadataProps = $"""
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingPackageVersion>1.0.0</_SwiftBindingPackageVersion>
                    <_SwiftBindingModuleName>Mixed</_SwiftBindingModuleName>
                    <_SwiftBindingFrameworkType>{frameworkType}</_SwiftBindingFrameworkType>
                    <_SwiftBindingObjCProjectName>{objCProjectName}</_SwiftBindingObjCProjectName>
                  </PropertyGroup>
                </Project>
                """;
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), metadataProps);

            if (companionPresent)
            {
                // Stub companion exposing the marker Restore/Build/GetTargetPath targets
                // _BuildMixedObjCCompanion drives; GetTargetPath returns a stand-in assembly path so
                // _SwiftBindingCompanionBuildOutput is populated (SWIFTBIND039's guard sees a capture).
                File.WriteAllText(Path.Combine(intermediateDir, objCProjectName), """
                    <Project>
                      <Target Name="Restore" />
                      <Target Name="Build" />
                      <Target Name="GetTargetPath" Returns="@(_StubCompanionOutput)">
                        <ItemGroup>
                          <_StubCompanionOutput Include="$(MSBuildProjectDirectory)/stub-companion.dll" />
                        </ItemGroup>
                      </Target>
                    </Project>
                    """);
            }

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // _ConfigureSwiftBindingPack has three guards ahead of SWIFTBIND039 that this harness
            // must satisfy so the test reaches (and isolates) the mixed-companion guard:
            //  • SWIFTBIND035 (platform version): set _SwiftBindingPlatform to a value net10.0 does
            //    NOT end with, so TargetFramework.EndsWith(platform) is false and the guard is inert
            //    (keeps the harness on a plain net10.0 TFM — no Apple workload needed).
            //  • SWIFTBIND037 (managed output present): point TargetPath at a real file on disk.
            //  • SWIFTBIND038 (sibling native guard): _SwiftBindingHasWrapperXCFramework=False.
            var dummyTargetPath = Path.Combine(bindingDir, "dummy-output.dll");
            File.WriteAllText(dummyTargetPath, "stub-managed-assembly");

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <IsPackable>true</IsPackable>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                    <_SwiftBindingHasWrapperXCFramework>False</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingPlatform>ios</_SwiftBindingPlatform>
                    <_SwiftBindingIncludeSourceXcframework>{includeSourceXcframework}</_SwiftBindingIncludeSourceXcframework>
                    <TargetPath>{dummyTargetPath}</TargetPath>
                    <!-- The copy declaration's task (PrepareSwiftBindingPackageCopy), built beside the tests. -->
                    <_SwiftBindingsSdkTasksAssembly>{System.IO.Path.Combine(AppContext.BaseDirectory, "SwiftBindings.Tasks.dll")}</_SwiftBindingsSdkTasksAssembly>
                  </PropertyGroup>
                  <!-- Stub everything in _ConfigureSwiftBindingPack's DependsOnTargets and BeforeTargets
                       graph EXCEPT _BuildMixedObjCCompanion, which must run to (not) capture the companion. -->
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ImportSwiftBindingMetadata" />
                  <Target Name="_SetSlicePaths" />
                  <Target Name="_ComputeSwiftBindingSourceXcframeworkInclusion" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_ValidateSwiftDependencyMetadata" />
                  <Target Name="_ValidateSwiftBindingPackSlices" />
                  <Target Name="_SliceSourceXcframework" />
                  <Target Name="_GenerateSwiftBindings" />
                </Project>
                """;

            File.WriteAllText(Path.Combine(bindingDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(bindingDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet(
                $"msbuild \"{Path.Combine(bindingDir, "Test.csproj")}\" -t:_ConfigureSwiftBindingPack -nologo -v:n");
            return (result.StdOut + "\n" + result.StdErr, result.ExitCode);
        }

        [Fact]
        public void ManagedReferences_UseTargetingAssetsWithoutResolvingProjectReferences()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var reference = Path.Combine(_tempDir, "ResolvedReference.dll");
            File.WriteAllText(reference, "targeting-pack metadata");
            var output = Path.Combine(_tempDir, "refs") + "/";
            var sdkTargets = Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            WriteTestProject($"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0-ios26.2</TargetFramework>
                    <TargetPlatformIdentifier>iOS</TargetPlatformIdentifier>
                    <TargetPlatformVersion>26.2</TargetPlatformVersion>
                  </PropertyGroup>
                  <Import Project="{sdkTargets}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{output}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                  <Target Name="ResolveTargetingPackAssets">
                    <ItemGroup><Reference Include="{reference}" /><Reference Include="UnresolvedName" /></ItemGroup>
                  </Target>
                  <Target Name="ResolveProjectReferences"><Error Text="Must not resolve project references" /></Target>
                </Project>
                """);
            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_ResolveSwiftManagedReferences -nologo -v:n");
            Assert.True(result.ExitCode == 0, result.StdOut + result.StdErr);
            var lines = File.ReadAllLines(Path.Combine(output, "managed-references.txt"));
            Assert.Contains("msbuild-target-framework=net10.0-ios26.2", lines);
            Assert.Contains("msbuild-target-platform-version=26.2", lines);
            Assert.Contains(reference, lines);
            Assert.DoesNotContain("UnresolvedName", lines);
        }
    }

    /// <summary>The Apple supplement, ObjC Apple-framework synthesis and link-with, and the Apple-framework second slice.</summary>
    public sealed class SdkTargetsAppleFrameworkTests : SdkTargetsBehaviorTestBase
    {
        // ── _InjectAppleSupplementPrototype: supplement signals reach the target via
        //    both binding-metadata.props (xcframework path, inlined) and apple-supplement.props
        //    (direct Apple-framework path, sibling file). XmlPeek reads raw XML and does NOT
        //    evaluate `<Import>`, so the target must query both files.

        [Fact]
        public void InjectAppleSupplementPrototype_ReadsFromBindingMetadataProps_XcframeworkPath()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var intermediateDir = Path.Combine(_tempDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            // Xcframework path: supplement signals are inlined directly into binding-metadata.props.
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingPackageVersion>1.0.0</_SwiftBindingPackageVersion>
                    <_SwiftBindingMinimumOSVersion>15.0</_SwiftBindingMinimumOSVersion>
                    <_SwiftBindingModuleName>TestModule</_SwiftBindingModuleName>
                    <_SwiftBindingIsVersionPlaceholder>False</_SwiftBindingIsVersionPlaceholder>
                    <_SwiftBindingHasWrapperXCFramework>False</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingWrapperModuleName>TestModuleSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingWrapperSliceCount>0</_SwiftBindingWrapperSliceCount>
                    <_SwiftBindingNeedsAppleSupplement>True</_SwiftBindingNeedsAppleSupplement>
                    <_SwiftBindingAppleSupplementVersion>26.0.0</_SwiftBindingAppleSupplementVersion>
                  </PropertyGroup>
                </Project>
                """);

            RunInjectSupplementTarget(intermediateDir, out var output, out var exitCode);

            Assert.True(exitCode == 0, $"Target failed.\nOutput: {output}");
            // Open-ended floor range: the supplement is cross-major additive-only so
            // diamond graphs across iOS majors unify at the higher supplement version.
            Assert.Contains("SUPPLEMENT_PKG:SwiftBindings.Apple|[26.0.0,)", output);
            // The target uses `Update=` to refine the props-side reference rather than
            // adding a second `Include=` (that would trip NU1504). Confirm exactly one
            // PackageReference for SwiftBindings.Apple survives.
            Assert.Equal(1, CountOccurrences(output, "SUPPLEMENT_PKG:SwiftBindings.Apple|"));
            // The placeholder version planted by RunInjectSupplementTarget (mirroring the
            // Sdk.props default) must have been overwritten by Update.
            Assert.DoesNotContain("SUPPLEMENT_PKG:SwiftBindings.Apple|[0.0.0-placeholder,)", output);
        }

        [Fact]
        public void InjectAppleSupplementPrototype_ReadsFromAppleSupplementProps_DirectPath()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var intermediateDir = Path.Combine(_tempDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            // Direct Apple-framework path: binding-metadata.props lacks supplement signals
            // (the heredoc in Sdk.targets has no visibility into generator state). Signals
            // live in a sibling apple-supplement.props. XmlPeek must fall back to it.
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingPackageVersion>1.0.0</_SwiftBindingPackageVersion>
                    <_SwiftBindingMinimumOSVersion>15.0</_SwiftBindingMinimumOSVersion>
                    <_SwiftBindingModuleName>TestModule</_SwiftBindingModuleName>
                    <_SwiftBindingIsVersionPlaceholder>False</_SwiftBindingIsVersionPlaceholder>
                    <_SwiftBindingHasWrapperXCFramework>False</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingWrapperModuleName>TestModuleSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingWrapperSliceCount>0</_SwiftBindingWrapperSliceCount>
                    <Import Project="apple-supplement.props" Condition="Exists('apple-supplement.props')" />
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(intermediateDir, "apple-supplement.props"), """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingNeedsAppleSupplement>True</_SwiftBindingNeedsAppleSupplement>
                    <_SwiftBindingAppleSupplementVersion>26.0.0</_SwiftBindingAppleSupplementVersion>
                  </PropertyGroup>
                </Project>
                """);

            RunInjectSupplementTarget(intermediateDir, out var output, out var exitCode);

            Assert.True(exitCode == 0, $"Target failed.\nOutput: {output}");
            // Open-ended floor range: the supplement is cross-major additive-only so
            // diamond graphs across iOS majors unify at the higher supplement version.
            Assert.Contains("SUPPLEMENT_PKG:SwiftBindings.Apple|[26.0.0,)", output);
            // Same NU1504 guard as the xcframework-path test.
            Assert.Equal(1, CountOccurrences(output, "SUPPLEMENT_PKG:SwiftBindings.Apple|"));
            Assert.DoesNotContain("SUPPLEMENT_PKG:SwiftBindings.Apple|[0.0.0-placeholder,)", output);
        }

        [Fact]
        public void InjectAppleSupplementPrototype_NoSupplement_EmitsNoReference()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var intermediateDir = Path.Combine(_tempDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            // Consumer that resolved no supplement types: binding-metadata.props has no
            // supplement signals and apple-supplement.props either is absent or records
            // a comment body. Target must not inject any reference.
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingPackageVersion>1.0.0</_SwiftBindingPackageVersion>
                    <_SwiftBindingMinimumOSVersion>15.0</_SwiftBindingMinimumOSVersion>
                    <_SwiftBindingModuleName>TestModule</_SwiftBindingModuleName>
                    <_SwiftBindingIsVersionPlaceholder>False</_SwiftBindingIsVersionPlaceholder>
                    <_SwiftBindingHasWrapperXCFramework>False</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingWrapperModuleName>TestModuleSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingWrapperSliceCount>0</_SwiftBindingWrapperSliceCount>
                  </PropertyGroup>
                </Project>
                """);

            RunInjectSupplementTarget(intermediateDir, out var output, out var exitCode);

            Assert.True(exitCode == 0, $"Target failed.\nOutput: {output}");
            // No supplement signals: the target's Update guard fails, so the placeholder
            // PackageReference planted by RunInjectSupplementTarget (mirroring the props-side
            // default) survives untouched. We assert the placeholder version remains AND that
            // no refined "[26.0.0,)" reference appears.
            Assert.Contains("SUPPLEMENT_PKG:SwiftBindings.Apple|[0.0.0-placeholder,)", output);
            Assert.DoesNotContain("SUPPLEMENT_PKG:SwiftBindings.Apple|[26.0.0,)", output);
            // Still exactly one item — Update did not run, but it also did not duplicate.
            Assert.Equal(1, CountOccurrences(output, "SUPPLEMENT_PKG:SwiftBindings.Apple|"));
            Assert.DoesNotContain("SUPPLEMENT_PROJ:", output);
        }

        [Fact]
        public void InjectAppleSupplementPrototype_OptOut_NoReferenceInjected()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var intermediateDir = Path.Combine(_tempDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            // The supplement IS needed (generator detected types), but the consumer opted
            // out of the implicit SwiftBindings.Apple PackageReference (e.g. by setting
            // DisableImplicitSwiftAppleReference=true, or because SwiftFrameworkType=ObjC).
            // Because the targets-side now uses `Update=`, it must NOT re-add the reference
            // — opt-out wins by design. This locks in the behavior change vs. the previous
            // `Include=` form, which would have injected the reference regardless of opt-out.
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingPackageVersion>1.0.0</_SwiftBindingPackageVersion>
                    <_SwiftBindingMinimumOSVersion>15.0</_SwiftBindingMinimumOSVersion>
                    <_SwiftBindingModuleName>TestModule</_SwiftBindingModuleName>
                    <_SwiftBindingIsVersionPlaceholder>False</_SwiftBindingIsVersionPlaceholder>
                    <_SwiftBindingHasWrapperXCFramework>False</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingWrapperModuleName>TestModuleSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingWrapperSliceCount>0</_SwiftBindingWrapperSliceCount>
                    <_SwiftBindingNeedsAppleSupplement>True</_SwiftBindingNeedsAppleSupplement>
                    <_SwiftBindingAppleSupplementVersion>26.0.0</_SwiftBindingAppleSupplementVersion>
                  </PropertyGroup>
                </Project>
                """);

            // plantImplicitSwiftAppleReference: false models the props-side skip caused by
            // an opt-out; the target's `Update=` should be a no-op against an absent item.
            RunInjectSupplementTarget(intermediateDir, out var output, out var exitCode,
                plantImplicitSwiftAppleReference: false);

            Assert.True(exitCode == 0, $"Target failed.\nOutput: {output}");
            Assert.DoesNotContain("SUPPLEMENT_PKG:SwiftBindings.Apple", output);
            Assert.DoesNotContain("SUPPLEMENT_PROJ:", output);
        }

        [Fact]
        public void InjectAppleSupplementPrototype_OptOutWithManualReference_PreservesUserVersion()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var intermediateDir = Path.Combine(_tempDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            // Consumer set DisableImplicitSwiftAppleReference=true (so Sdk.props skipped its
            // implicit reference) and then manually pinned `SwiftBindings.Apple` to a sentinel
            // version. The targets-side `Update=` must respect the same opt-out conditions
            // as the props-side `Include=` — otherwise it would silently rewrite the user's
            // pinned version to the generator-detected floor.
            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingPackageVersion>1.0.0</_SwiftBindingPackageVersion>
                    <_SwiftBindingMinimumOSVersion>15.0</_SwiftBindingMinimumOSVersion>
                    <_SwiftBindingModuleName>TestModule</_SwiftBindingModuleName>
                    <_SwiftBindingIsVersionPlaceholder>False</_SwiftBindingIsVersionPlaceholder>
                    <_SwiftBindingHasWrapperXCFramework>False</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingWrapperModuleName>TestModuleSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingWrapperSliceCount>0</_SwiftBindingWrapperSliceCount>
                    <_SwiftBindingNeedsAppleSupplement>True</_SwiftBindingNeedsAppleSupplement>
                    <_SwiftBindingAppleSupplementVersion>26.0.0</_SwiftBindingAppleSupplementVersion>
                  </PropertyGroup>
                </Project>
                """);

            RunInjectSupplementTarget(intermediateDir, out var output, out var exitCode,
                plantImplicitSwiftAppleReference: true,
                disableImplicitSwiftAppleReference: true,
                plantedReferenceVersion: "[5.0.0,)");

            Assert.True(exitCode == 0, $"Target failed.\nOutput: {output}");
            // The user's manually-pinned version must survive — Update was suppressed by the
            // opt-out condition. The generator-detected floor "[26.0.0,)" must NOT appear.
            Assert.Contains("SUPPLEMENT_PKG:SwiftBindings.Apple|[5.0.0,)", output);
            Assert.DoesNotContain("SUPPLEMENT_PKG:SwiftBindings.Apple|[26.0.0,)", output);
            Assert.Equal(1, CountOccurrences(output, "SUPPLEMENT_PKG:SwiftBindings.Apple|"));
        }

        // Regression: <PackageReference Update="X" Version="Y" /> inside a target body
        // (execution-time) does NOT actually filter to identity X — MSBuild applies the
        // Version metadata to every PackageReference in scope, including unrelated ones
        // (SwiftBindings.Runtime, the SDK-injected Microsoft.NET.ILLink.Tasks). The
        // resulting nuspec / dgspec then declares the wrong version range for those deps,
        // surfacing downstream as NU1605 package-downgrade restore failures (e.g. the
        // SwiftWrapperRequired=false libraries hit this once the
        // generator's binding-metadata.props existed on disk from a prior build).
        //
        // The fix is the per-item `Condition="'%(Identity)' == 'SwiftBindings.Apple'"` on
        // the Update line in `_InjectAppleSupplementPrototype`. This test asserts that an
        // unrelated sibling PackageReference (SwiftBindings.Runtime here, modelling the
        // implicit reference Sdk.props injects at evaluation time) survives the supplement
        // Update with its sentinel version intact.
        [Fact]
        public void InjectAppleSupplementPrototype_UpdateDoesNotStompUnrelatedPackageReferences()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var intermediateDir = Path.Combine(_tempDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            File.WriteAllText(Path.Combine(intermediateDir, "binding-metadata.props"), """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingPackageVersion>1.0.0</_SwiftBindingPackageVersion>
                    <_SwiftBindingMinimumOSVersion>15.0</_SwiftBindingMinimumOSVersion>
                    <_SwiftBindingModuleName>TestModule</_SwiftBindingModuleName>
                    <_SwiftBindingIsVersionPlaceholder>False</_SwiftBindingIsVersionPlaceholder>
                    <_SwiftBindingHasWrapperXCFramework>False</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingWrapperModuleName>TestModuleSwiftBindings</_SwiftBindingWrapperModuleName>
                    <_SwiftBindingWrapperSliceCount>0</_SwiftBindingWrapperSliceCount>
                    <_SwiftBindingNeedsAppleSupplement>True</_SwiftBindingNeedsAppleSupplement>
                    <_SwiftBindingAppleSupplementVersion>26.0.0</_SwiftBindingAppleSupplementVersion>
                  </PropertyGroup>
                </Project>
                """);

            // Plant a sibling SwiftBindings.Runtime PackageReference with a sentinel version
            // distinct from the supplement's [26.0.0,). If the Update bug regresses, the
            // sibling's Version will be rewritten to [26.0.0,) and the assertion below will
            // catch it.
            const string runtimeSentinel = "[0.0.0-runtime-placeholder,0.1.0)";
            RunInjectSupplementTarget(intermediateDir, out var output, out var exitCode,
                plantSiblingPackageReferenceWithVersion: runtimeSentinel);

            Assert.True(exitCode == 0, $"Target failed.\nOutput: {output}");
            // Apple ref refined as expected.
            Assert.Contains("SUPPLEMENT_PKG:SwiftBindings.Apple|[26.0.0,)", output);
            Assert.Equal(1, CountOccurrences(output, "SUPPLEMENT_PKG:SwiftBindings.Apple|"));
            // Runtime ref must keep its sentinel version — Update must not stomp it.
            Assert.Contains($"SIBLING_PKG:SwiftBindings.Runtime|{runtimeSentinel}", output);
            Assert.DoesNotContain("SIBLING_PKG:SwiftBindings.Runtime|[26.0.0,)", output);
            Assert.Equal(1, CountOccurrences(output, "SIBLING_PKG:SwiftBindings.Runtime|"));
        }

        // ── ObjC AppleFramework synthesis: _SynthesizeAppleFrameworkXcframework ──
        // Apple system frameworks like Matter ship as a single .framework per slice
        // under the SDK with a .tbd link stub and no Mach-O binary. xcodebuild
        // -create-xcframework refuses to package those, so the SDK hand-builds a
        // single-slice xcframework into $(IntermediateOutputPath). These tests
        // override _ResolveAppleFrameworkPaths to plant fake state and assert
        // the synthesis target produces the exact directory + plist layout that
        // XCFrameworkResolver later consumes. The contract is load-bearing for
        // issue #38 (SwiftBindings.Apple.Matter, SwiftBindings.Apple.MatterSupport).

        [Fact]
        public void SynthesizeAppleFrameworkXcframework_ObjcMode_BuildsSliceWithInfoPlist()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // Plant a fake SDK framework dir: Foo.framework/Modules/module.modulemap + Foo.tbd.
            // This models the layout cp -R will copy from the real Xcode SDK.
            var fakeSdk = Path.Combine(_tempDir, "fake-sdk");
            var fakeFrameworkDir = Path.Combine(fakeSdk, "Foo.framework");
            Directory.CreateDirectory(Path.Combine(fakeFrameworkDir, "Modules"));
            Directory.CreateDirectory(Path.Combine(fakeFrameworkDir, "Headers"));
            File.WriteAllText(Path.Combine(fakeFrameworkDir, "Modules", "module.modulemap"),
                "framework module Foo {\n  umbrella header \"Foo.h\"\n}\n");
            File.WriteAllText(Path.Combine(fakeFrameworkDir, "Foo.tbd"), "--- !tapi-tbd");
            File.WriteAllText(Path.Combine(fakeFrameworkDir, "Headers", "Foo.h"), "// public header");

            var intermediateDir = Path.Combine(_tempDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // The strategy: import real Sdk.targets, then override _ResolveAppleFrameworkPaths
            // and _DetectSwiftBindingTargetKind with stubs that bypass xcrun and plant the
            // resolved state directly (last-Target-wins replaces the SDK's definitions).
            // This isolates the synthesis target so we can test its directory/plist output
            // without needing a real Xcode SDK with the Matter framework installed.
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftAppleFrameworkTarget Include="Foo" />
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                  <!-- Override the SDK's xcrun-dependent path resolution. We plant the
                       AppleFramework state directly so the synthesis target can run in
                       isolation against our fake framework dir. -->
                  <Target Name="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftBindingTargetKind>AppleFramework</_SwiftBindingTargetKind>
                      <_SwiftBindingPlatform>ios</_SwiftBindingPlatform>
                      <_SwiftBindingDeviceSliceId>ios-arm64</_SwiftBindingDeviceSliceId>
                      <_SwiftBindingSimulatorSliceId>ios-arm64-simulator</_SwiftBindingSimulatorSliceId>
                    </PropertyGroup>
                  </Target>
                  <Target Name="_ResolveAppleFrameworkPaths" DependsOnTargets="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftAppleFrameworkModule>Foo</_SwiftAppleFrameworkModule>
                      <_SwiftAppleFrameworkDir>{fakeFrameworkDir}</_SwiftAppleFrameworkDir>
                      <_SwiftAppleFrameworkModulemap>{fakeFrameworkDir}/Modules/module.modulemap</_SwiftAppleFrameworkModulemap>
                      <_SwiftAppleFrameworkType>ObjC</_SwiftAppleFrameworkType>
                    </PropertyGroup>
                  </Target>
                  <Target Name="_ComputeSwiftFingerprint" />
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_SynthesizeAppleFrameworkXcframework -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"_SynthesizeAppleFrameworkXcframework failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            // The synthesized xcframework should appear under the intermediate dir
            // with the exact name convention the SDK's downstream targets expect.
            var synthXcfw = Path.Combine(intermediateDir, "Foo.xcframework");
            Assert.True(Directory.Exists(synthXcfw),
                $"Synthesized xcframework not created at {synthXcfw}");

            // Device slice dir (ios-arm64) must be present with the copied framework.
            // SDK uses _SwiftBindingDeviceSliceId="ios-arm64" for iOS device.
            var sliceDir = Path.Combine(synthXcfw, "ios-arm64");
            Assert.True(Directory.Exists(sliceDir), $"Slice dir not found at {sliceDir}");
            var copiedFramework = Path.Combine(sliceDir, "Foo.framework");
            Assert.True(Directory.Exists(copiedFramework),
                $"Copied Foo.framework missing under slice dir {sliceDir}");
            Assert.True(File.Exists(Path.Combine(copiedFramework, "Modules", "module.modulemap")),
                "modulemap not copied into synthesized slice");
            Assert.True(File.Exists(Path.Combine(copiedFramework, "Foo.tbd")),
                ".tbd link stub not copied into synthesized slice");

            // Info.plist must validate as an XCFramework Info.plist and parse via
            // XCFrameworkResolver — that's the actual downstream contract.
            var plistPath = Path.Combine(synthXcfw, "Info.plist");
            Assert.True(File.Exists(plistPath), "Synthesized Info.plist missing");
            var plistContent = File.ReadAllText(plistPath);
            Assert.Contains("AvailableLibraries", plistContent);
            Assert.Contains("<string>ios-arm64</string>", plistContent);
            Assert.Contains("<string>Foo.framework</string>", plistContent);
            Assert.Contains("<string>arm64</string>", plistContent);
            Assert.Contains("<string>ios</string>", plistContent);
            Assert.Contains("XFWK", plistContent);
            // SupportedPlatformVariant MUST be omitted for a plain device slice
            // — Apple's convention, and XCFrameworkResolver.SelectSlice treats
            // missing as device. A stray variant key would cause the device
            // path to be misclassified.
            Assert.DoesNotContain("SupportedPlatformVariant", plistContent);
        }

        [Fact]
        public void SynthesizeAppleFrameworkXcframework_ObjcMode_SimulatorEmitsVariant()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            // Mirror of the device test, but with SwiftPlatformTarget=simulator.
            // The plist MUST carry SupportedPlatformVariant=simulator so
            // XCFrameworkResolver routes through the simulator path.
            var fakeFrameworkDir = Path.Combine(_tempDir, "fake-sdk", "Foo.framework");
            Directory.CreateDirectory(Path.Combine(fakeFrameworkDir, "Modules"));
            File.WriteAllText(Path.Combine(fakeFrameworkDir, "Modules", "module.modulemap"),
                "framework module Foo {}\n");
            File.WriteAllText(Path.Combine(fakeFrameworkDir, "Foo.tbd"), "--- !tapi-tbd");

            var intermediateDir = Path.Combine(_tempDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <SwiftPlatformTarget>simulator</SwiftPlatformTarget>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftAppleFrameworkTarget Include="Foo" />
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                  <Target Name="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftBindingTargetKind>AppleFramework</_SwiftBindingTargetKind>
                      <_SwiftBindingPlatform>ios</_SwiftBindingPlatform>
                      <_SwiftBindingDeviceSliceId>ios-arm64</_SwiftBindingDeviceSliceId>
                      <_SwiftBindingSimulatorSliceId>ios-arm64-simulator</_SwiftBindingSimulatorSliceId>
                    </PropertyGroup>
                  </Target>
                  <Target Name="_ResolveAppleFrameworkPaths" DependsOnTargets="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftAppleFrameworkModule>Foo</_SwiftAppleFrameworkModule>
                      <_SwiftAppleFrameworkDir>{fakeFrameworkDir}</_SwiftAppleFrameworkDir>
                      <_SwiftAppleFrameworkModulemap>{fakeFrameworkDir}/Modules/module.modulemap</_SwiftAppleFrameworkModulemap>
                      <_SwiftAppleFrameworkType>ObjC</_SwiftAppleFrameworkType>
                    </PropertyGroup>
                  </Target>
                  <Target Name="_ComputeSwiftFingerprint" />
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_SynthesizeAppleFrameworkXcframework -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"_SynthesizeAppleFrameworkXcframework (simulator) failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            var synthXcfw = Path.Combine(intermediateDir, "Foo.xcframework");
            var sliceDir = Path.Combine(synthXcfw, "ios-arm64-simulator");
            Assert.True(Directory.Exists(sliceDir),
                $"Simulator slice dir not found at {sliceDir}");

            var plistContent = File.ReadAllText(Path.Combine(synthXcfw, "Info.plist"));
            Assert.Contains("<string>ios-arm64-simulator</string>", plistContent);
            // Simulator MUST emit SupportedPlatformVariant=simulator so
            // XCFrameworkResolver picks the simulator slice when requested.
            Assert.Contains("SupportedPlatformVariant", plistContent);
            Assert.Contains("<string>simulator</string>", plistContent);
        }

        [Fact]
        public void SynthesizeAppleFrameworkXcframework_SwiftMode_NoOps()
        {
            // When the framework is a Swift framework (e.g. CryptoKit), the
            // synthesis target's task-level conditions must all evaluate false
            // and produce NO xcframework. The Swift binding pipeline uses the
            // direct .swiftinterface path, not a synthesized xcframework.
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var intermediateDir = Path.Combine(_tempDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftAppleFrameworkTarget Include="Foo" />
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                  <Target Name="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftBindingTargetKind>AppleFramework</_SwiftBindingTargetKind>
                      <_SwiftBindingPlatform>ios</_SwiftBindingPlatform>
                      <_SwiftBindingDeviceSliceId>ios-arm64</_SwiftBindingDeviceSliceId>
                      <_SwiftBindingSimulatorSliceId>ios-arm64-simulator</_SwiftBindingSimulatorSliceId>
                    </PropertyGroup>
                  </Target>
                  <Target Name="_ResolveAppleFrameworkPaths" DependsOnTargets="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftAppleFrameworkModule>Foo</_SwiftAppleFrameworkModule>
                      <!-- Swift type — synthesis must be a no-op -->
                      <_SwiftAppleFrameworkType>Swift</_SwiftAppleFrameworkType>
                    </PropertyGroup>
                  </Target>
                  <Target Name="_ComputeSwiftFingerprint" />
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_SynthesizeAppleFrameworkXcframework -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"_SynthesizeAppleFrameworkXcframework (Swift no-op) failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            // No synthesized xcframework should have been created.
            Assert.False(Directory.Exists(Path.Combine(intermediateDir, "Foo.xcframework")),
                "Synthesis target must NOT produce an xcframework for Swift-type AppleFramework mode");
        }

        [Fact]
        public void SynthesizeAppleFrameworkXcframework_ObjcMode_TvosSimulatorEmitsCorrectPlatform()
        {
            // Synthesis must emit the tvOS platform string in the plist when
            // _SwiftBindingPlatform=tvos, plus SupportedPlatformVariant=simulator
            // for SwiftPlatformTarget=simulator. The platform mapping at
            // Sdk.targets:365-368 has three branches (ios/maccatalyst, tvos, macos)
            // and the iOS path was the only one covered by behavioral tests until now.
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var fakeFrameworkDir = Path.Combine(_tempDir, "fake-sdk", "Foo.framework");
            Directory.CreateDirectory(Path.Combine(fakeFrameworkDir, "Modules"));
            File.WriteAllText(Path.Combine(fakeFrameworkDir, "Modules", "module.modulemap"),
                "framework module Foo {}\n");
            File.WriteAllText(Path.Combine(fakeFrameworkDir, "Foo.tbd"), "--- !tapi-tbd");

            var intermediateDir = Path.Combine(_tempDir, "obj", "swift-binding") + "/";
            Directory.CreateDirectory(intermediateDir);

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <SwiftPlatformTarget>simulator</SwiftPlatformTarget>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftAppleFrameworkTarget Include="Foo" />
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                  <Target Name="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftBindingTargetKind>AppleFramework</_SwiftBindingTargetKind>
                      <_SwiftBindingPlatform>tvos</_SwiftBindingPlatform>
                      <_SwiftBindingDeviceSliceId>tvos-arm64</_SwiftBindingDeviceSliceId>
                      <_SwiftBindingSimulatorSliceId>tvos-arm64-simulator</_SwiftBindingSimulatorSliceId>
                    </PropertyGroup>
                  </Target>
                  <Target Name="_ResolveAppleFrameworkPaths" DependsOnTargets="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftAppleFrameworkModule>Foo</_SwiftAppleFrameworkModule>
                      <_SwiftAppleFrameworkDir>{fakeFrameworkDir}</_SwiftAppleFrameworkDir>
                      <_SwiftAppleFrameworkModulemap>{fakeFrameworkDir}/Modules/module.modulemap</_SwiftAppleFrameworkModulemap>
                      <_SwiftAppleFrameworkType>ObjC</_SwiftAppleFrameworkType>
                    </PropertyGroup>
                  </Target>
                  <Target Name="_ComputeSwiftFingerprint" />
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:_SynthesizeAppleFrameworkXcframework -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"_SynthesizeAppleFrameworkXcframework (tvOS simulator) failed.\nStdErr: {result.StdErr}\nStdOut: {result.StdOut}");

            var synthXcfw = Path.Combine(intermediateDir, "Foo.xcframework");
            var sliceDir = Path.Combine(synthXcfw, "tvos-arm64-simulator");
            Assert.True(Directory.Exists(sliceDir),
                $"tvOS simulator slice dir not found at {sliceDir}");

            var plistContent = File.ReadAllText(Path.Combine(synthXcfw, "Info.plist"));
            // tvos platform string (not ios) — checks the SwiftBindingPlatform mapping branch
            Assert.Contains("<string>tvos</string>", plistContent);
            Assert.DoesNotContain("<string>ios</string>", plistContent);
            // Simulator variant must still be emitted on tvOS
            Assert.Contains("SupportedPlatformVariant", plistContent);
            Assert.Contains("<string>simulator</string>", plistContent);
            Assert.Contains("<string>tvos-arm64-simulator</string>", plistContent);
        }

        // ── _EmitObjCAppleFrameworkLinkWith ──
        // ObjC AppleFramework mode has no Swift wrapper xcframework Mach-O to carry the
        // framework dependency through LC_LINKER_OPTION load commands. Without an explicit
        // signal, the consumer's mtouch/mlaunch native link step never adds `-framework Foo`
        // and the app build fails with "Undefined symbols: _MTRAttributePathKey, ...".
        // The SDK fix emits `[assembly: ObjCRuntime.LinkWithAttribute(Frameworks="Foo")]`
        // into the binding DLL so every consumer (direct or transitive) inherits the flag.
        //
        // A companion AssemblyMetadata("SwiftBindings.LinkWith.Module", "<Module>") is also
        // emitted as a cache-invalidation sentinel. The upstream
        // CreateGeneratedAssemblyInfoInputsCacheFile only hashes _Parameter1..8 of each
        // AssemblyAttribute, not named metadata like Frameworks — so without the sentinel
        // putting Module into _Parameter2, renaming Module on an existing project would
        // leave the previous Frameworks value baked into the generated AssemblyInfo on
        // incremental rebuilds. These tests assert both attributes are emitted, only for
        // ObjC mode, and carrying the right Module name.

        [Fact]
        public void EmitObjCAppleFrameworkLinkWith_ObjcMode_AddsLinkWithAttribute()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // Plant ObjC AppleFramework state directly via stubbed resolver targets
            // (mirrors SynthesizeAppleFrameworkXcframework_ObjcMode_* tests), then run
            // a TestDump target that depends on _EmitObjCAppleFrameworkLinkWith and
            // echoes back @(AssemblyAttribute) items batched by Frameworks metadata.
            // The real _ResolveAppleFrameworkPaths defaults Module to %(Identity), so
            // the stub must do the same to model the real flow.
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftAppleFrameworkTarget Include="Matter" />
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftBindingTargetKind>AppleFramework</_SwiftBindingTargetKind>
                    </PropertyGroup>
                  </Target>
                  <Target Name="_ResolveAppleFrameworkPaths" DependsOnTargets="_DetectSwiftBindingTargetKind">
                    <ItemGroup>
                      <SwiftAppleFrameworkTarget Update="@(SwiftAppleFrameworkTarget)">
                        <Module Condition="'%(SwiftAppleFrameworkTarget.Module)' == ''">%(Identity)</Module>
                      </SwiftAppleFrameworkTarget>
                    </ItemGroup>
                    <PropertyGroup>
                      <_SwiftAppleFrameworkType>ObjC</_SwiftAppleFrameworkType>
                    </PropertyGroup>
                  </Target>
                  <Target Name="TestDump" DependsOnTargets="_EmitObjCAppleFrameworkLinkWith">
                    <Message Importance="High" Text="LINKWITH:%(AssemblyAttribute.Identity)|Frameworks=%(AssemblyAttribute.Frameworks)" />
                    <Message Importance="High" Text="SENTINEL:%(AssemblyAttribute.Identity)|P1=%(AssemblyAttribute._Parameter1)|P2=%(AssemblyAttribute._Parameter2)" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"TestDump failed.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");

            // The SDK target must add the LinkWithAttribute item with Frameworks==module name…
            Assert.Contains("LINKWITH:ObjCRuntime.LinkWithAttribute|Frameworks=Matter", result.StdOut);
            // …and the cache-invalidation sentinel (AssemblyMetadata) carrying Module in _Parameter2,
            // so the upstream GenerateAssemblyInfo hash changes when Module changes.
            Assert.Contains("SENTINEL:System.Reflection.AssemblyMetadataAttribute|P1=SwiftBindings.LinkWith.Module|P2=Matter", result.StdOut);
        }

        [Fact]
        public void EmitObjCAppleFrameworkLinkWith_ObjcMode_HonorsCustomModuleMetadata()
        {
            // When the user explicitly overrides <Module> on SwiftAppleFrameworkTarget,
            // the LinkWith attribute must use the override, not Identity. This matters
            // for the rare case where Identity is a logical alias and Module is the actual
            // framework name on disk.
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftAppleFrameworkTarget Include="LogicalAlias">
                      <Module>RealFramework</Module>
                    </SwiftAppleFrameworkTarget>
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftBindingTargetKind>AppleFramework</_SwiftBindingTargetKind>
                    </PropertyGroup>
                  </Target>
                  <Target Name="_ResolveAppleFrameworkPaths" DependsOnTargets="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftAppleFrameworkType>ObjC</_SwiftAppleFrameworkType>
                    </PropertyGroup>
                  </Target>
                  <Target Name="TestDump" DependsOnTargets="_EmitObjCAppleFrameworkLinkWith">
                    <Message Importance="High" Text="LINKWITH:%(AssemblyAttribute.Identity)|Frameworks=%(AssemblyAttribute.Frameworks)" />
                    <Message Importance="High" Text="SENTINEL:%(AssemblyAttribute.Identity)|P1=%(AssemblyAttribute._Parameter1)|P2=%(AssemblyAttribute._Parameter2)" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"TestDump failed.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");

            Assert.Contains("LINKWITH:ObjCRuntime.LinkWithAttribute|Frameworks=RealFramework", result.StdOut);
            // Negative: Identity must NOT leak into Frameworks when an explicit Module is set.
            Assert.DoesNotContain("Frameworks=LogicalAlias", result.StdOut);
            // The cache-invalidation sentinel must also pick up the override, not Identity —
            // otherwise the upstream hash would be wrong-but-stable for projects that use
            // an Identity != Module pattern.
            Assert.Contains("SENTINEL:System.Reflection.AssemblyMetadataAttribute|P1=SwiftBindings.LinkWith.Module|P2=RealFramework", result.StdOut);
            Assert.DoesNotContain("P2=LogicalAlias", result.StdOut);
        }

        [Fact]
        public void EmitObjCAppleFrameworkLinkWith_SwiftMode_NoOps()
        {
            // Swift AppleFramework mode produces a wrapper xcframework whose Mach-O carries
            // the framework dependency via LC_LINKER_OPTION load commands. Emitting LinkWith
            // here would double-link the framework — at best harmless, at worst a duplicate
            // dependency warning. The target must early-out for Swift type.
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftAppleFrameworkTarget Include="CryptoKit" />
                  </ItemGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftBindingTargetKind>AppleFramework</_SwiftBindingTargetKind>
                    </PropertyGroup>
                  </Target>
                  <Target Name="_ResolveAppleFrameworkPaths" DependsOnTargets="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftAppleFrameworkType>Swift</_SwiftAppleFrameworkType>
                    </PropertyGroup>
                  </Target>
                  <Target Name="TestDump" DependsOnTargets="_EmitObjCAppleFrameworkLinkWith">
                    <Message Importance="High" Text="LINKWITH:%(AssemblyAttribute.Identity)|Frameworks=%(AssemblyAttribute.Frameworks)" />
                    <Message Importance="High" Text="SENTINEL:%(AssemblyAttribute.Identity)|P1=%(AssemblyAttribute._Parameter1)|P2=%(AssemblyAttribute._Parameter2)" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"TestDump failed.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");

            // Neither the LinkWithAttribute nor its cache-invalidation sentinel may be emitted
            // in Swift AppleFramework mode — both belong to the ObjC-only fix.
            Assert.DoesNotContain("LinkWithAttribute", result.StdOut);
            Assert.DoesNotContain("SwiftBindings.LinkWith.Module", result.StdOut);
        }

        [Fact]
        public void EmitObjCAppleFrameworkLinkWith_XCFrameworkMode_NoOps()
        {
            // Non-AppleFramework projects (the normal xcframework binding flow) already get
            // their native dependencies via NativeReference items pointing at the wrapper
            // xcframework. Adding LinkWith there would be wrong — there's no system framework
            // to link, just the user's library inside the xcframework.
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_DetectSwiftBindingTargetKind" />
                  <Target Name="_ResolveAppleFrameworkPaths" DependsOnTargets="_DetectSwiftBindingTargetKind" />
                  <Target Name="TestDump" DependsOnTargets="_EmitObjCAppleFrameworkLinkWith">
                    <Message Importance="High" Text="LINKWITH:%(AssemblyAttribute.Identity)|Frameworks=%(AssemblyAttribute.Frameworks)" />
                    <Message Importance="High" Text="SENTINEL:%(AssemblyAttribute.Identity)|P1=%(AssemblyAttribute._Parameter1)|P2=%(AssemblyAttribute._Parameter2)" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            Assert.True(result.ExitCode == 0,
                $"TestDump failed.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");

            Assert.DoesNotContain("LinkWithAttribute", result.StdOut);
            // The cache-invalidation sentinel is also ObjC-only — must not appear here.
            Assert.DoesNotContain("SwiftBindings.LinkWith.Module", result.StdOut);
        }

        [Fact]
        public void EmitObjCAppleFrameworkLinkWith_CacheHashVariesWithModule()
        {
            // Upstream CreateGeneratedAssemblyInfoInputsCacheFile hashes @(AssemblyAttribute)
            // by `%(Identity)%(_Parameter1)…%(_Parameter8)` only — named metadata like
            // `Frameworks` is NOT in the hash. The cache-invalidation sentinel (an
            // AssemblyMetadata attribute with Module in _Parameter2) is what makes the
            // hash actually change when Module changes. This test runs MSBuild's Hash task
            // — the same task GenerateAssemblyInfo uses to build the cache key — against
            // the @(AssemblyAttribute) set produced for two different Module values, and
            // asserts the two hashes are not equal. If the sentinel were ever removed (or
            // the upstream cache contract changed and we updated the SDK to match), this
            // test would catch the silent reversion to "incremental rebuilds keep stale
            // Frameworks after a Module rename".
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            string MakeProject(string moduleName) => $$"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftAppleFrameworkTarget Include="{{moduleName}}" />
                  </ItemGroup>
                  <Import Project="{{sdkTargetsPath}}" />
                  <Target Name="_DetectSwiftBindingTargetKind">
                    <PropertyGroup>
                      <_SwiftBindingTargetKind>AppleFramework</_SwiftBindingTargetKind>
                    </PropertyGroup>
                  </Target>
                  <Target Name="_ResolveAppleFrameworkPaths" DependsOnTargets="_DetectSwiftBindingTargetKind">
                    <ItemGroup>
                      <SwiftAppleFrameworkTarget Update="@(SwiftAppleFrameworkTarget)">
                        <Module Condition="'%(SwiftAppleFrameworkTarget.Module)' == ''">%(Identity)</Module>
                      </SwiftAppleFrameworkTarget>
                    </ItemGroup>
                    <PropertyGroup>
                      <_SwiftAppleFrameworkType>ObjC</_SwiftAppleFrameworkType>
                    </PropertyGroup>
                  </Target>
                  <Target Name="HashAttrs" DependsOnTargets="_EmitObjCAppleFrameworkLinkWith">
                    <!-- Identical to the upstream CreateGeneratedAssemblyInfoInputsCacheFile expression. -->
                    <Hash ItemsToHash="@(AssemblyAttribute->'%(Identity)%(_Parameter1)%(_Parameter2)%(_Parameter3)%(_Parameter4)%(_Parameter5)%(_Parameter6)%(_Parameter7)%(_Parameter8)')">
                      <Output TaskParameter="HashResult" PropertyName="_AttrsHash" />
                    </Hash>
                    <Message Importance="High" Text="HASH:$(_AttrsHash)" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            // Build A: Module=Matter
            var projectA = Path.Combine(_tempDir, "TestA.csproj");
            File.WriteAllText(projectA, MakeProject("Matter"));
            var resultA = RunDotnet($"msbuild \"{projectA}\" -t:HashAttrs -nologo -v:n");
            Assert.True(resultA.ExitCode == 0, $"Build A failed: {resultA.StdOut}\n{resultA.StdErr}");

            // Build B: Module=MatterRenamed
            var projectB = Path.Combine(_tempDir, "TestB.csproj");
            File.WriteAllText(projectB, MakeProject("MatterRenamed"));
            var resultB = RunDotnet($"msbuild \"{projectB}\" -t:HashAttrs -nologo -v:n");
            Assert.True(resultB.ExitCode == 0, $"Build B failed: {resultB.StdOut}\n{resultB.StdErr}");

            // Extract the hash lines.
            string ExtractHash(string stdout)
            {
                var line = stdout.Split('\n').FirstOrDefault(l => l.Contains("HASH:"))
                    ?? throw new Xunit.Sdk.XunitException($"No HASH: line in output:\n{stdout}");
                return line.Substring(line.IndexOf("HASH:", StringComparison.Ordinal) + "HASH:".Length).Trim();
            }
            var hashA = ExtractHash(resultA.StdOut);
            var hashB = ExtractHash(resultB.StdOut);

            Assert.False(string.IsNullOrEmpty(hashA), "Empty hash for build A");
            Assert.False(string.IsNullOrEmpty(hashB), "Empty hash for build B");
            // The hashes must differ — proves the upstream cache key tracks Module changes.
            Assert.NotEqual(hashA, hashB);
        }

        // Regression guard against re-introducing custom-metadata-in-Condition patterns
        // anywhere in Sdk.props. The original failure: an ItemGroup at evaluation time
        // declared a PackageReference with a Condition that referenced qualified custom
        // metadata
        //   `Condition="'%(SwiftFrameworkDependency.PackageId)' != '' AND ..."`
        // which passes during normal restore but fails MSB4191 ("custom metadata not
        // allowed in this condition") under introspection paths like
        // `dotnet msbuild -getItem:PackageReference`, which IDE/CI tools invoke for
        // project introspection. The failure surfaces even when the project declares
        // no SwiftFrameworkDependency items (the inner Condition is parsed regardless
        // of the outer ItemGroup Condition's evaluation), which is why pure-binding
        // csprojs hit it. The buggy block has been removed entirely (it was dead code
        // for the typical `<Project Sdk="SwiftBindings.Sdk/...">` flow because Sdk.props
        // auto-imports before the project body); this test plants SwiftFrameworkDependency
        // items and runs `-getItem:PackageReference` to ensure no equivalent pattern
        // creeps back into Sdk.props or its imports.
        [Fact]
        public void SdkProps_GetItemPackageReference_DoesNotEmitMsb4191()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");

            var sdkPropsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.props");

            // Manual import order: Microsoft.NET.Sdk first establishes evaluation
            // context, user SwiftFrameworkDependency items are declared in the project
            // body, then the repo Sdk.props is imported by path so it sees those items
            // (the inverse of real `Sdk="SwiftBindings.Sdk/..."` order, but irrelevant
            // for what this test asserts: MSB4191 fires regardless of whether the items
            // exist or are visible at the import point, so any ordering exercises the
            // bug. The benign MSB4011 "Microsoft.NET.Sdk Sdk.props re-imported" warning
            // is expected and ignored.)
            var project = $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <SwiftFrameworkDependency Include="/path/A.xcframework"
                                              PackageId="My.PackageA"
                                              PackageVersion="1.2.3" />
                  </ItemGroup>
                  <Import Project="{sdkPropsPath}" />
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -getItem:PackageReference -nologo");
            var combined = result.StdOut + "\n" + result.StdErr;

            Assert.True(result.ExitCode == 0,
                $"-getItem:PackageReference failed.\nStdOut: {result.StdOut}\nStdErr: {result.StdErr}");
            Assert.DoesNotContain("MSB4191", combined);
        }

        private static int CountOccurrences(string haystack, string needle)
        {
            if (string.IsNullOrEmpty(needle)) return 0;
            int count = 0, idx = 0;
            while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) != -1)
            {
                count++;
                idx += needle.Length;
            }
            return count;
        }

        private void RunInjectSupplementTarget(string intermediateDir, out string output, out int exitCode,
            bool plantImplicitSwiftAppleReference = true,
            bool disableImplicitSwiftAppleReference = false,
            string plantedReferenceVersion = "[0.0.0-placeholder,)",
            string? plantSiblingPackageReferenceWithVersion = null)
        {
            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            // The placeholder PackageReference (when planted) mirrors the implicit
            // declaration in Sdk.props (line ~140): the real consumer flow declares
            // `PackageReference Include="SwiftBindings.Apple"` at evaluation time so NuGet
            // restore picks it up before targets run, and `_InjectAppleSupplementPrototype`
            // then refines its version metadata via `PackageReference Update=` once
            // generator metadata is available. This test fixture imports only the
            // Microsoft.NET.Sdk Sdk.props (not the Swift Sdk.props), so we plant the
            // placeholder here to model that pre-existing item — without it, the Update
            // would be a no-op and we'd be testing a non-representative scenario. The
            // sentinel version `[0.0.0-placeholder,)` lets assertions distinguish "Update
            // refined the version" (becomes `[26.0.0,)`) from "Update did not fire" (stays
            // `[0.0.0-placeholder,)`). Set plantImplicitSwiftAppleReference=false to model
            // the opt-out path (DisableImplicitSwiftAppleReference=true or
            // SwiftFrameworkType=ObjC) where Sdk.props skips the implicit Include.
            // To model "consumer opted out AND manually pinned a version", combine
            // plantImplicitSwiftAppleReference=true (their hand-rolled item),
            // disableImplicitSwiftAppleReference=true (suppresses the props-side Include),
            // and a distinct plantedReferenceVersion to detect rewrites.
            var implicitItemGroup = plantImplicitSwiftAppleReference
                ? $"""
                  <ItemGroup>
                    <PackageReference Include="SwiftBindings.Apple" Version="{plantedReferenceVersion}" />
                  </ItemGroup>
                """
                : "";
            // Optional sibling PackageReference. Used by tests that need to assert the
            // supplement Update only modifies SwiftBindings.Apple and leaves unrelated
            // PackageReferences (Runtime, ILLink.Tasks, …) untouched. The siblingmust
            // have a distinct sentinel version so a wildcard-matching Update — the
            // exact bug being regression-tested — would visibly stomp it.
            var siblingItemGroup = plantSiblingPackageReferenceWithVersion is { } siblingVersion
                ? $"""
                  <ItemGroup>
                    <PackageReference Include="SwiftBindings.Runtime" Version="{siblingVersion}" />
                  </ItemGroup>
                """
                : "";
            var optOutPropertyGroup = disableImplicitSwiftAppleReference
                ? """
                  <PropertyGroup>
                    <DisableImplicitSwiftAppleReference>true</DisableImplicitSwiftAppleReference>
                  </PropertyGroup>
                """
                : "";
            var project = $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                {optOutPropertyGroup}
                {implicitItemGroup}
                {siblingItemGroup}
                  <Import Project="{sdkTargetsPath}" />
                  <PropertyGroup>
                    <_SwiftBindingIntermediateDir>{intermediateDir}</_SwiftBindingIntermediateDir>
                  </PropertyGroup>
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_GenerateSwiftBindings" />
                  <Target Name="_GenerateSwiftBindingsAppleFramework" />
                  <Target Name="TestDump" DependsOnTargets="_InjectAppleSupplementPrototype">
                    <Message Importance="High" Text="SUPPLEMENT_PKG:%(PackageReference.Identity)|%(PackageReference.Version)"
                             Condition="'%(PackageReference.Identity)' == 'SwiftBindings.Apple'" />
                    <Message Importance="High" Text="SIBLING_PKG:%(PackageReference.Identity)|%(PackageReference.Version)"
                             Condition="'%(PackageReference.Identity)' == 'SwiftBindings.Runtime'" />
                    <Message Importance="High" Text="SUPPLEMENT_PROJ:%(ProjectReference.Identity)"
                             Condition="$([System.String]::Copy('%(ProjectReference.Identity)').Contains('SwiftBindings.Apple'))" />
                  </Target>
                </Project>
                """;

            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), project);
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");

            var result = RunDotnet($"msbuild \"{Path.Combine(_tempDir, "Test.csproj")}\" -t:TestDump -nologo -v:n");
            output = result.StdOut + "\n" + result.StdErr;
            exitCode = result.ExitCode;
        }

        // ── Apple-framework second wrapper slice: a generator run that compiled both slices (it
        //    collected the lowering receipt) names the simulator slice after its primary
        //    architecture, so the SDK must not add a slice of its own over it. ──

        [Theory]
        [InlineData("device", "ios", new[] { "ios-arm64", "ios-x86_64-simulator" }, false)]
        [InlineData("device", "ios", new[] { "ios-arm64", "ios-arm64-simulator" }, false)]
        [InlineData("device", "tvos", new[] { "tvos-arm64", "tvos-x86_64-simulator" }, false)]
        [InlineData("device", "ios", new[] { "ios-arm64" }, true)]
        [InlineData("device", "ios", new[] { "ios-arm64", "tvos-arm64-simulator" }, true)]
        [InlineData("simulator", "ios", new[] { "ios-arm64-simulator", "ios-arm64" }, false)]
        [InlineData("simulator", "ios", new[] { "ios-x86_64-simulator", "ios-arm64" }, false)]
        [InlineData("simulator", "ios", new[] { "ios-x86_64-simulator" }, true)]
        public void AppleFrameworkSecondSlice_IsAddedOnlyWhenNoSliceOfThatKindShips(
            string platformTarget, string platform, string[] slices, bool expected)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var sdk = System.Xml.Linq.XDocument.Load(Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets"));
            var second = Assert.Single(sdk.Descendants("Target"),
                t => (string?)t.Attribute("Name") == "_CompileAppleFrameworkSecondWrapperSlice");
            // The slice-id properties with their own and their group's conditions, then the
            // decision exactly as the target declares it.
            var ids = second.Descendants("_AFW_OtherSliceGlob").First().Parent!;
            var idGroup = new System.Xml.Linq.XElement("PropertyGroup", ids.Attribute("Condition"),
                ids.Elements().Where(e => e.Name.LocalName is "_AFW_OtherSliceId" or "_AFW_OtherSliceGlob"));
            var decision = Assert.Single(second.Elements("PropertyGroup"),
                g => g.Elements("_AFW_NeedsSecondSlice").Any(e => e.Attribute("Condition") is not null));

            var xcf = Path.Combine(_tempDir, "Wrapper.xcframework");
            foreach (var slice in slices)
            {
                var binary = Path.Combine(xcf, slice, "Wrapper.framework", "Wrapper");
                Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
                File.WriteAllText(binary, slice);
            }
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");
            var host = Path.Combine(_tempDir, "Slices.proj");
            new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement("Project",
                new System.Xml.Linq.XElement("Target", new System.Xml.Linq.XAttribute("Name", "Probe"),
                    new System.Xml.Linq.XElement("PropertyGroup",
                        new System.Xml.Linq.XElement("_AFW_NeedsSecondSlice", "false")),
                    idGroup, new System.Xml.Linq.XElement(decision),
                    new System.Xml.Linq.XElement("Message",
                        new System.Xml.Linq.XAttribute("Importance", "high"),
                        new System.Xml.Linq.XAttribute("Text", "NEEDS_SECOND_SLICE=$(_AFW_NeedsSecondSlice) found=$(_AFW_OtherSliceDirs)"))))).Save(host);
            var result = RunDotnet($"msbuild \"{host}\" -t:Probe -nologo -v:n"
                + $" -p:_AFW_HasFirstSlice=true -p:_AFW_XCF=\"{xcf}\" -p:SwiftPlatformTarget={platformTarget}"
                + $" -p:_SwiftBindingDeviceSliceId={platform}-arm64 -p:_SwiftBindingSimulatorSliceId={platform}-arm64-simulator");
            var text = result.StdOut + "\n" + result.StdErr;
            Assert.True(result.ExitCode == 0, text);
            Assert.True(text.Contains($"NEEDS_SECOND_SLICE={(expected ? "true" : "false")} ", StringComparison.Ordinal), text);
        }
    }

    public abstract partial class SdkTargetsBehaviorTestBase
    {
        // ── Helpers ──

        /// <summary>
        /// Creates a minimal project that imports the real Sdk.targets and overrides
        /// targets that would fail without a real xcframework. The TestDump target
        /// dumps collected _SwiftModuleDatabaseFile items via Message tasks.
        /// </summary>
        private protected string CreateCollectionTestProject(
            string? swiftModuleDatabases = null,
            string? swiftFrameworkDependencies = null)
        {
            var sdkTargetsPath = Path.Combine(FindRepoRoot(),
                "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

            var smdItems = swiftModuleDatabases != null
                ? $"<ItemGroup>{swiftModuleDatabases}</ItemGroup>"
                : "";
            var sfdItems = swiftFrameworkDependencies != null
                ? $"<ItemGroup>{swiftFrameworkDependencies}</ItemGroup>"
                : "";

            return $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  {smdItems}
                  {sfdItems}
                  <Import Project="{sdkTargetsPath}" />
                  <Target Name="_ComputeSwiftFingerprint" />
                  <Target Name="_DiscoverSwiftFrameworks" />
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="TestDump" DependsOnTargets="_CollectSwiftModuleDatabases">
                    <Message Importance="High" Text="DB_ITEM:%(_SwiftModuleDatabaseFile.Identity)" />
                  </Target>
                </Project>
                """;
        }

        private protected void WriteTestProject(string projectContent)
        {
            // These target-only probes import Sdk.props without Sdk.targets, so framework
            // resolution is normally absent. Supply its seam unless the probe exercises it.
            if (!projectContent.Contains("Name=\"ResolveTargetingPackAssets\"", StringComparison.Ordinal))
                projectContent = projectContent.Replace("</Project>",
                    "<Target Name=\"ResolveTargetingPackAssets\" /></Project>", StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(_tempDir, "Test.csproj"), projectContent);
            // Prevent repo-level Directory.Build files from interfering
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(_tempDir, "Directory.Build.targets"), "<Project />");
        }

        private protected static string FindRepoRoot()
        {
            var dir = AppDomain.CurrentDomain.BaseDirectory;
            while (dir != null)
            {
                var gitPath = Path.Combine(dir, ".git");
                if (Directory.Exists(gitPath) || File.Exists(gitPath))
                    return dir;
                dir = Path.GetDirectoryName(dir);
            }
            throw new InvalidOperationException("Cannot find repo root.");
        }


        /// <summary>
        /// Marks the test as skipped (via <see cref="Xunit.Sdk.SkipException"/>) when the
        /// condition is false. The xUnit runner (2.8+) reports these as "Skipped" rather than "Passed".
        /// </summary>
        private protected static void SkipUnless(bool condition, string reason)
        {
            if (!condition)
                throw Xunit.Sdk.SkipException.ForSkip(reason);
        }

        /// <summary>
        /// Runs the exact same find command used in Sdk.targets _DiscoverSwiftFrameworks.
        /// </summary>
        private protected static (int ExitCode, string StdOut, string StdErr) RunFind(string searchDir)
        {
            return RunShell($"find \"{searchDir}\" -maxdepth 1 -type d -name '*.xcframework' 2>/dev/null || true");
        }

        private protected static (int ExitCode, string StdOut, string StdErr) RunDotnet(string args)
        {
            return RunProcess("dotnet", args);
        }

        private protected static (int ExitCode, string StdOut, string StdErr) RunShell(string command)
        {
            return RunProcess("/bin/sh", $"-c \"{command.Replace("\"", "\\\"")}\"");
        }

        private protected static (int ExitCode, string StdOut, string StdErr) RunProcess(string fileName, string arguments)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi)!;
            var stdOut = process.StandardOutput.ReadToEnd();
            var stdErr = process.StandardError.ReadToEnd();
            process.WaitForExit(30_000);
            return (process.ExitCode, stdOut, stdErr);
        }
    }



    /// <summary>
    /// Drives the real <c>Sdk/scripts/compile-wrapper-locked.sh</c> — the obj-dir mutex that
    /// serializes wrapper-xcframework compilation across concurrent MSBuild ProjectInstances
    /// sharing one obj/.../swift-binding/ tree (the reported parallel fan-in shape). The bug it
    /// fixes: a second context observes the producer's EARLY-created partial .xcframework dir,
    /// skips its own compile, and validates the still-False binding-metadata.props → spurious
    /// SWIFTBIND051. These tests assert the lock's two guarantees — mutual exclusion, and an
    /// in-lock completeness recheck that makes followers no-op once a peer has published.
    /// </summary>
    public class CompileWrapperLockTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _script;

        public CompileWrapperLockTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "swiftbind-lock-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _script = Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk", "scripts", "compile-wrapper-locked.sh");
            Assert.True(File.Exists(_script), $"lock script not found at {_script}");
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { /* best effort */ }
        }

        private string WriteProps(bool hasWrapper)
        {
            var props = Path.Combine(_tempDir, "binding-metadata.props");
            File.WriteAllText(props, $"""
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingHasWrapperXCFramework>{hasWrapper}</_SwiftBindingHasWrapperXCFramework>
                  </PropertyGroup>
                </Project>
                """);
            return props;
        }

        // A synthetic stand-in for the generator's --compile-wrapper-only invocation. Appends its
        // PID to a runs-log so concurrency is observable; optionally simulates a SUCCESSFUL compile
        // by creating the xcframework dir and flipping the props to True (what the real generator's
        // UpdateMetadataPropsWrapperStatus does), or a NON-completing one to exercise pure mutex.
        private string WriteCmdFile(string runsLog, string props, string xcfw, bool markComplete, double sleepSeconds)
        {
            var cmd = Path.Combine(_tempDir, "compile-wrapper-cmd-" + Guid.NewGuid().ToString("N") + ".sh");
            var complete = markComplete
                ? $"""
                   mkdir -p "{xcfw}"
                   printf '%s' '<Project><PropertyGroup><_SwiftBindingHasWrapperXCFramework>True</_SwiftBindingHasWrapperXCFramework></PropertyGroup></Project>' > "{props}"
                   """
                : "";
            File.WriteAllText(cmd, $"""
                #!/bin/bash
                echo "START $$" >> "{runsLog}"
                sleep {sleepSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}
                {complete}
                echo "END $$" >> "{runsLog}"
                """);
            return cmd;
        }

        private Process StartLock(string props, string xcfw, string cmdFile)
        {
            var lockBase = Path.Combine(_tempDir, "wrapper-compile.lock");
            var psi = new ProcessStartInfo
            {
                FileName = "/bin/bash",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(_script);
            psi.ArgumentList.Add(lockBase);
            psi.ArgumentList.Add(props);
            psi.ArgumentList.Add(xcfw);
            psi.ArgumentList.Add(cmdFile);
            return Process.Start(psi)!;
        }

        [Fact]
        public void ConcurrentContexts_OnlyOneCompiles_RestSkipAfterPeerPublishes()
        {
            // Fresh obj dir: no wrapper, props False. The first context to take the lock "compiles"
            // (marks complete); the others must observe the published wrapper and no-op.
            var props = WriteProps(hasWrapper: false);
            var xcfw = Path.Combine(_tempDir, "FooSwiftBindings.xcframework");
            var runs = Path.Combine(_tempDir, "runs.log");
            File.WriteAllText(runs, "");

            const int N = 5;
            var procs = Enumerable.Range(0, N)
                .Select(_ => StartLock(props, xcfw, WriteCmdFile(runs, props, xcfw, markComplete: true, sleepSeconds: 0.3)))
                .ToList();
            foreach (var p in procs) { p.WaitForExit(30_000); Assert.Equal(0, p.ExitCode); }

            // Exactly one context ran the (completing) compile; the rest skipped via the in-lock recheck.
            var startLines = File.ReadAllLines(runs).Count(l => l.StartsWith("START"));
            Assert.Equal(1, startLines);
            Assert.True(Directory.Exists(xcfw), "the single compile must have produced the wrapper");
        }

        [Fact]
        public void ConcurrentContexts_NonCompletingCompile_RunSerially_NeverOverlap()
        {
            // The compile never marks complete, so every context that takes the lock runs it. The
            // lock must still serialize them — no two run at once (asserted by non-interleaved
            // START/END pairs in the shared log).
            var props = WriteProps(hasWrapper: false);
            var xcfw = Path.Combine(_tempDir, "FooSwiftBindings.xcframework");
            var runs = Path.Combine(_tempDir, "runs.log");
            File.WriteAllText(runs, "");

            const int N = 4;
            var procs = Enumerable.Range(0, N)
                .Select(_ => StartLock(props, xcfw, WriteCmdFile(runs, props, xcfw, markComplete: false, sleepSeconds: 0.2)))
                .ToList();
            foreach (var p in procs) { p.WaitForExit(30_000); Assert.Equal(0, p.ExitCode); }

            var lines = File.ReadAllLines(runs).Where(l => l.Length > 0).ToList();
            Assert.Equal(N * 2, lines.Count);                 // every context ran (no recheck-skip)
            // Strict serialization: lines must alternate START,END,START,END … with each END
            // matching the immediately-preceding START's PID. Any overlap interleaves a second
            // START before the first END.
            for (int i = 0; i < lines.Count; i += 2)
            {
                Assert.StartsWith("START ", lines[i]);
                Assert.StartsWith("END ", lines[i + 1]);
                Assert.Equal(lines[i].Substring("START ".Length), lines[i + 1].Substring("END ".Length));
            }
        }

        [Fact]
        public void AlreadyComplete_SkipsCompile_WithoutRunningGenerator()
        {
            // Pre-published wrapper: props True + xcframework on disk. The lock body must no-op.
            var props = WriteProps(hasWrapper: true);
            var xcfw = Path.Combine(_tempDir, "FooSwiftBindings.xcframework");
            Directory.CreateDirectory(xcfw);
            var runs = Path.Combine(_tempDir, "runs.log");
            File.WriteAllText(runs, "");

            using var p = StartLock(props, xcfw, WriteCmdFile(runs, props, xcfw, markComplete: true, sleepSeconds: 0.0));
            p.WaitForExit(30_000);

            Assert.Equal(0, p.ExitCode);
            Assert.Equal("", File.ReadAllText(runs).Trim());   // generator never ran
        }

        [Fact]
        public void UnroutedBridgesPersisted_IsNotComplete_RunsTheCompileAgain()
        {
            // A compile that failed with SWIFTBIND134 leaves its wrapper on disk and recorded present.
            // The persisted cause must send the next build back through the compile, which can write
            // the receipt once the cause is gone, instead of failing on the stale cause for ever.
            var props = Path.Combine(_tempDir, "binding-metadata.props");
            File.WriteAllText(props, """
                <Project>
                  <PropertyGroup>
                    <_SwiftBindingHasWrapperXCFramework>True</_SwiftBindingHasWrapperXCFramework>
                    <_SwiftBindingUnroutedBridgesCause>swiftc -emit-ir exited 1</_SwiftBindingUnroutedBridgesCause>
                  </PropertyGroup>
                </Project>
                """);
            var xcfw = Path.Combine(_tempDir, "FooSwiftBindings.xcframework");
            Directory.CreateDirectory(xcfw);
            var runs = Path.Combine(_tempDir, "runs.log");
            File.WriteAllText(runs, "");

            using var p = StartLock(props, xcfw, WriteCmdFile(runs, props, xcfw, markComplete: true, sleepSeconds: 0.0));
            p.WaitForExit(30_000);

            Assert.Equal(0, p.ExitCode);
            Assert.Single(File.ReadAllLines(runs), line => line.StartsWith("START", StringComparison.Ordinal));
        }

        [Fact]
        public void Incomplete_RunsGeneratorOnce_AndPropagatesExitCode()
        {
            // props False, no xcframework → not complete → the generator runs. A non-zero generator
            // exit must propagate (so MSBuild's ContinueOnError=WarnAndContinue + the downstream
            // SWIFTBIND051 validation see a real failure).
            var props = WriteProps(hasWrapper: false);
            var xcfw = Path.Combine(_tempDir, "FooSwiftBindings.xcframework");
            var cmd = Path.Combine(_tempDir, "failing-cmd.sh");
            File.WriteAllText(cmd, "#!/bin/bash\nexit 7\n");

            using var p = StartLock(props, xcfw, cmd);
            p.WaitForExit(30_000);

            Assert.Equal(7, p.ExitCode);
        }

        [Fact]
        public void WrongArgCount_FailsFast_DoesNotProceed()
        {
            // The Exec site hardcodes exactly four args; a drift to fewer must fail loudly rather
            // than run with empty positionals (LOCKDIR=".d", bash "" …) and silently misbehave.
            var psi = new ProcessStartInfo
            {
                FileName = "/bin/bash",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(_script);
            psi.ArgumentList.Add(Path.Combine(_tempDir, "wrapper-compile.lock"));
            psi.ArgumentList.Add(WriteProps(hasWrapper: false));   // only 2 of the 4 required args
            using var p = Process.Start(psi)!;
            p.WaitForExit(30_000);

            Assert.Equal(2, p.ExitCode);
        }

        [Fact]
        public void Release_DoesNotRemoveLock_WhenOwnershipChangedUnderUs()
        {
            // Ownership fence: if the lock is stolen and handed to a different live holder while we
            // were compiling, our cleanup() exit trap must NOT remove it (doing so would drop that
            // holder's lock and let a third context enter the critical section concurrently — Codex/Grok
            // review). Modelled by externally rewriting the lock's pid to a foreign value before we exit;
            // cleanup() compares on-disk pid to $$ and must leave the lockdir intact.
            var props = WriteProps(hasWrapper: false);
            var xcfw = Path.Combine(_tempDir, "FooSwiftBindings.xcframework");
            var runs = Path.Combine(_tempDir, "runs.log");
            File.WriteAllText(runs, "");
            var lockDir = Path.Combine(_tempDir, "wrapper-compile.lock") + ".d";
            var pidFile = Path.Combine(lockDir, "pid");

            // Non-completing compile with enough runtime to overwrite the pid mid-flight.
            using var p = StartLock(props, xcfw, WriteCmdFile(runs, props, xcfw, markComplete: false, sleepSeconds: 1.0));

            // Wait for the lock to be acquired (pid file present), then simulate the steal handing
            // ownership to a foreign holder by rewriting the pid to a value that is not our process.
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!File.Exists(pidFile) && DateTime.UtcNow < deadline) { Thread.Sleep(20); }
            Assert.True(File.Exists(pidFile), "lock was never acquired");
            File.WriteAllText(pidFile, "2147483647");   // a pid the lock script's process never has

            p.WaitForExit(30_000);

            // The exit trap saw pid != $$ and left the (now foreign-owned) lockdir in place.
            Assert.True(Directory.Exists(lockDir),
                "ownership fence must not delete a lock that was stolen out from under us");
        }

        [Fact]
        public void DeadHolderLock_IsStolenAtomically_AndRecovers()
        {
            // A prior build was killed (SIGKILL) and left a lockdir whose stamped pid no longer
            // refers to a live process. A fresh context must reclaim it (via the atomic capture
            // steal) and go on to compile — not deadlock waiting on the abandoned holder.
            var props = WriteProps(hasWrapper: false);
            var xcfw = Path.Combine(_tempDir, "FooSwiftBindings.xcframework");
            var runs = Path.Combine(_tempDir, "runs.log");
            File.WriteAllText(runs, "");

            // Pre-seed an abandoned lock: pid that refers to no live process (out of macOS's
            // default pid range → kill -0 yields ESRCH → treated as dead).
            var lockDir = Path.Combine(_tempDir, "wrapper-compile.lock") + ".d";
            Directory.CreateDirectory(lockDir);
            File.WriteAllText(Path.Combine(lockDir, "pid"), "999999");

            using var p = StartLock(props, xcfw, WriteCmdFile(runs, props, xcfw, markComplete: true, sleepSeconds: 0.1));
            p.WaitForExit(30_000);

            Assert.Equal(0, p.ExitCode);
            Assert.Equal(1, File.ReadAllLines(runs).Count(l => l.StartsWith("START")));   // it compiled
            Assert.True(Directory.Exists(xcfw), "the recovered context must have produced the wrapper");
        }

        [Fact]
        public void StaleLockWithNoStampedPid_IsStolenAfterThreshold_AndRecovers()
        {
            // A holder died in the mkdir→pid-write window: a lockdir exists but no pid was ever
            // stamped. Once it ages past the staleness threshold, a fresh context must reclaim it
            // (the gated mtime steal) and compile. Backdate the dir's mtime so `find -mmin +20`
            // fires immediately rather than waiting 20 real minutes.
            var props = WriteProps(hasWrapper: false);
            var xcfw = Path.Combine(_tempDir, "FooSwiftBindings.xcframework");
            var runs = Path.Combine(_tempDir, "runs.log");
            File.WriteAllText(runs, "");

            var lockDir = Path.Combine(_tempDir, "wrapper-compile.lock") + ".d";
            Directory.CreateDirectory(lockDir);   // NO pid file written → empty holder
            Backdate(lockDir, "200001010000");    // long past STALE_MINUTES

            using var p = StartLock(props, xcfw, WriteCmdFile(runs, props, xcfw, markComplete: true, sleepSeconds: 0.1));
            p.WaitForExit(30_000);

            Assert.Equal(0, p.ExitCode);
            Assert.Equal(1, File.ReadAllLines(runs).Count(l => l.StartsWith("START")));
            Assert.True(Directory.Exists(xcfw), "the recovered context must have produced the wrapper");
        }

        [Fact]
        public void StaleLockWithLivePid_IsNotPreempted_EvenPastThreshold()
        {
            // The mtime gate must NEVER preempt a genuinely-live holder: an old lockdir whose stamped
            // pid is still alive is a slow compile, not an abandoned lock. Seed an old lockdir owned
            // by a real live process; a fresh context must keep waiting (no compile) until that holder
            // goes away — proving the stale steal does not fire on a non-empty live pid.
            var props = WriteProps(hasWrapper: false);
            var xcfw = Path.Combine(_tempDir, "FooSwiftBindings.xcframework");
            var runs = Path.Combine(_tempDir, "runs.log");
            File.WriteAllText(runs, "");

            // A real, live holder process (sleeps well past the test window).
            var holder = Process.Start(new ProcessStartInfo { FileName = "/bin/sleep", ArgumentList = { "30" }, UseShellExecute = false })!;
            try
            {
                var lockDir = Path.Combine(_tempDir, "wrapper-compile.lock") + ".d";
                Directory.CreateDirectory(lockDir);
                File.WriteAllText(Path.Combine(lockDir, "pid"), holder.Id.ToString());
                Backdate(lockDir, "200001010000");   // old mtime, but holder is alive

                using var p = StartLock(props, xcfw, WriteCmdFile(runs, props, xcfw, markComplete: true, sleepSeconds: 0.1));
                // Give the waiter ample time to (wrongly) steal if the gate were broken.
                bool exited = p.WaitForExit(4_000);

                Assert.False(exited, "the live holder must not be preempted — the waiter should still be blocking");
                Assert.Equal("", File.ReadAllText(runs).Trim());   // no compile ran

                // Now release the live holder; the waiter must then reclaim (dead-pid path) and finish.
                holder.Kill();
                holder.WaitForExit(5_000);
                Assert.True(p.WaitForExit(30_000), "waiter must proceed once the holder is gone");
                Assert.Equal(0, p.ExitCode);
                Assert.Equal(1, File.ReadAllLines(runs).Count(l => l.StartsWith("START")));
            }
            finally
            {
                try { if (!holder.HasExited) holder.Kill(); } catch { /* best effort */ }
            }
        }

        // Backdate a path's mtime via `touch -t [[CC]YY]MMDDhhmm` so `find -mmin +N` treats the lock
        // as stale without waiting real minutes.
        private static void Backdate(string path, string stamp)
        {
            using var t = Process.Start(new ProcessStartInfo
            {
                FileName = "/usr/bin/touch",
                ArgumentList = { "-t", stamp, path },
                UseShellExecute = false,
            })!;
            t.WaitForExit(5_000);
        }

        private static string FindRepoRoot()
        {
            var dir = AppDomain.CurrentDomain.BaseDirectory;
            while (dir != null)
            {
                if (Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git")))
                    return dir;
                dir = Path.GetDirectoryName(dir);
            }
            throw new InvalidOperationException("Cannot find repo root.");
        }
    }
}
