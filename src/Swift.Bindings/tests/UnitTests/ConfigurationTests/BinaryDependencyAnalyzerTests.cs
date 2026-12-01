// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BindingsGeneration.Tests
{
    // ═══════════════════════════════════════════════════════════════════════
    // Section A: otool Output Parsing
    // ═══════════════════════════════════════════════════════════════════════

    public class OtoolParsingTests
    {
        [Fact]
        public void ParseOtoolOutput_MixedLinkage_KeepsFirstSeenFrameworks()
        {
            var output = """
                /path/to/Primary.framework/Primary:
                    @rpath/RenderSupport.framework/RenderSupport (compatibility version 0.0.0, current version 0.0.0)
                    /usr/lib/libobjc.A.dylib (compatibility version 1.0.0, current version 228.0.0)
                    @rpath/Primary.framework/Primary (compatibility version 0.0.0, current version 0.0.0)
                    /usr/lib/libSystem.B.dylib (compatibility version 1.0.0, current version 1311.0.0)
                    @rpath/BaseSupport.framework/BaseSupport (compatibility version 0.0.0, current version 0.0.0)
                    @rpath/RenderSupport.framework/RenderSupport (compatibility version 0.0.0, current version 0.0.0, weak)
                    /usr/lib/swift/libswiftCore.dylib (compatibility version 1.0.0, current version 5.9.0)
                    @rpath/CacheSupport.framework/CacheSupport (compatibility version 0.0.0, current version 0.0.0)
                    /usr/lib/swift/libswiftFoundation.dylib (compatibility version 1.0.0, current version 5.9.0)
                    @rpath/libLocal.dylib (compatibility version 0.0.0, current version 0.0.0)
                """;

            var dependencies = BinaryDependencyAnalyzer.ParseOtoolOutput(output, "Primary");

            Assert.Equal(
                new[]
                {
                    ("RenderSupport", "@rpath/RenderSupport.framework/RenderSupport"),
                    ("BaseSupport", "@rpath/BaseSupport.framework/BaseSupport"),
                    ("CacheSupport", "@rpath/CacheSupport.framework/CacheSupport"),
                },
                dependencies.Select(dep => (dep.FrameworkName, dep.InstallName)));
        }

        [Fact]
        public void ParseOtoolOutput_EmptyOutput_ReturnsEmpty()
        {
            Assert.Empty(BinaryDependencyAnalyzer.ParseOtoolOutput("", "Test"));
        }

    }

    // ═══════════════════════════════════════════════════════════════════════
    // Section B: Framework Name Extraction
    // ═══════════════════════════════════════════════════════════════════════

    public class FrameworkNameExtractionTests
    {
        [Fact]
        public void ExtractFrameworkName_HandlesFrameworksAndNonFrameworkInstallNames()
        {
            (string InstallName, string? Framework)[] cases =
            {
                ("@rpath/RenderSupport.framework/RenderSupport", "RenderSupport"),
                ("/usr/lib/libobjc.A.dylib", null),
                ("@rpath/libLocal.dylib", null),
                ("", null),
            };

            foreach (var (installName, framework) in cases)
            {
                var actual = BinaryDependencyAnalyzer.ExtractFrameworkName(installName);
                Assert.True(framework == actual,
                    $"Install name '{installName}' expected framework '{framework ?? "<none>"}', got '{actual ?? "<none>"}'.");
            }
        }

    }

    // ═══════════════════════════════════════════════════════════════════════
    // Section C: Sibling XCFramework Search
    // ═══════════════════════════════════════════════════════════════════════

    public class SiblingSearchTests : IDisposable
    {
        private readonly string _tempDir;

        public SiblingSearchTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"sibling_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        [Fact]
        public void FindSiblingXCFramework_UsesNearestCandidateAcrossSearchLocations()
        {
            var anchorDir = Path.Combine(_tempDir, "Anchor");
            var primary = Directory.CreateDirectory(Path.Combine(anchorDir, "Primary.xcframework")).FullName;
            var same = Directory.CreateDirectory(Path.Combine(anchorDir, "Dep.xcframework")).FullName;
            var parent = Directory.CreateDirectory(Path.Combine(_tempDir, "Dep.xcframework")).FullName;
            var peer = Directory.CreateDirectory(Path.Combine(_tempDir, "Dep", "Dep.xcframework")).FullName;

            Assert.Equal(same, BinaryDependencyAnalyzer.FindSiblingXCFramework(primary, "Dep"));
            Directory.Delete(same);
            Assert.Equal(parent, BinaryDependencyAnalyzer.FindSiblingXCFramework(primary, "Dep"));
            Directory.Delete(parent);
            Assert.Equal(peer, BinaryDependencyAnalyzer.FindSiblingXCFramework(primary, "Dep"));
            Assert.Null(BinaryDependencyAnalyzer.FindSiblingXCFramework(primary, "Missing"));
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Section D: Full Analysis
    // ═══════════════════════════════════════════════════════════════════════

    public class FullAnalysisTests
    {
        private readonly ILogger _logger = NullLogger.Instance;

        [Fact]
        public void Analyze_OtoolFails_ReturnsNull()
        {
            var runner = new MockCommandRunner();
            runner.SetResponse("otool", 1, "", "error: file not found");

            var result = BinaryDependencyAnalyzer.Analyze(
                "/nonexistent/dylib", "/nonexistent.xcframework",
                "Test", XCFrameworkPlatformTarget.Simulator, "simulator",
                _logger, runner);

            Assert.Null(result);
        }

        [Fact]
        public void Analyze_NoDeps_ReturnsEmptyResult()
        {
            var runner = new MockCommandRunner();
            runner.SetResponse("otool", 0, """
                /path/to/Test.framework/Test:
                	/usr/lib/libobjc.A.dylib (compatibility version 1.0.0, current version 228.0.0)
                """);

            var result = BinaryDependencyAnalyzer.Analyze(
                "/path/to/Test", "/path/to/Test.xcframework",
                "Test", XCFrameworkPlatformTarget.Simulator, "simulator",
                _logger, runner);

            Assert.NotNull(result);
            Assert.Empty(result!.ResolvedDependencies);
            Assert.Empty(result.UnresolvedDependencies);
            Assert.Empty(result.AllDetected);
        }

        [Fact]
        public void Analyze_ObjCOnlyDep_DylibPathIsNull_GraphSkipsIt()
        {
            // Verify that BuildDependencyGraph handles null DylibPath gracefully
            var runner = new MockCommandRunner();
            runner.SetResponse("otool", 0, """
                /path/to/Primary.framework/Primary:
                	/usr/lib/libobjc.A.dylib (compatibility version 1.0.0)
                """);

            var deps = new List<FrameworkDependencyInfo>
            {
                new FrameworkDependencyInfo
                {
                    XCFrameworkPath = "/path/to/ObjCLib.xcframework",
                    ModuleName = "ObjCLib",
                    IsObjCOnly = true,
                    DylibPath = null // ObjC-only
                }
            };

            var (graph, warnings) = BinaryDependencyAnalyzer.BuildDependencyGraph(
                "Primary", "/path/to/Primary", deps, runner);

            Assert.True(graph.ContainsKey("ObjCLib"));
            Assert.Empty(graph["ObjCLib"]); // No deps analyzed (null dylib)
            Assert.Empty(warnings);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Slice-Demotion Tests
    // Verify that auto-detected deps with missing required slices are
    // demoted to unresolved instead of kept with incomplete search paths.
    // ═══════════════════════════════════════════════════════════════════════

    public class SliceDemotionTests : IDisposable
    {
        private readonly ILogger _logger = NullLogger.Instance;
        private readonly string _tempDir;

        // Plist template for simulator-only xcframeworks
        private static string SimOnlyPlist(string name) => $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
                <key>AvailableLibraries</key>
                <array>
                    <dict>
                        <key>BinaryPath</key><string>{{name}}.framework/{{name}}</string>
                        <key>LibraryIdentifier</key><string>ios-arm64-simulator</string>
                        <key>LibraryPath</key><string>{{name}}.framework</string>
                        <key>SupportedArchitectures</key><array><string>arm64</string></array>
                        <key>SupportedPlatform</key><string>ios</string>
                        <key>SupportedPlatformVariant</key><string>simulator</string>
                    </dict>
                </array>
            </dict>
            </plist>
            """;

        // Plist template for device-only xcframeworks
        private static string DeviceOnlyPlist(string name) => $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
                <key>AvailableLibraries</key>
                <array>
                    <dict>
                        <key>BinaryPath</key><string>{{name}}.framework/{{name}}</string>
                        <key>LibraryIdentifier</key><string>ios-arm64</string>
                        <key>LibraryPath</key><string>{{name}}.framework</string>
                        <key>SupportedArchitectures</key><array><string>arm64</string></array>
                        <key>SupportedPlatform</key><string>ios</string>
                    </dict>
                </array>
            </dict>
            </plist>
            """;

        public SliceDemotionTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"demotion_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        /// <summary>
        /// Creates a minimal valid xcframework fixture for Analyze tests.
        /// </summary>
        private (string xcfwPath, string dylibPath) CreateXCFramework(
            string name, string sliceId, string plistContent, bool isSimulator)
        {
            var xcfwPath = Path.Combine(_tempDir, $"{name}.xcframework");
            Directory.CreateDirectory(xcfwPath);
            File.WriteAllText(Path.Combine(xcfwPath, "Info.plist"), plistContent);

            var fwDir = Path.Combine(xcfwPath, sliceId, $"{name}.framework");
            Directory.CreateDirectory(fwDir);
            var dylibPath = Path.Combine(fwDir, name);
            File.WriteAllText(dylibPath, ""); // stub binary

            var moduleDir = Path.Combine(fwDir, "Modules", $"{name}.swiftmodule");
            Directory.CreateDirectory(moduleDir);

            var archPrefix = isSimulator ? "arm64-apple-ios-simulator" : "arm64-apple-ios";
            File.WriteAllText(Path.Combine(moduleDir, $"{archPrefix}.abi.json"), "{}");
            File.WriteAllText(Path.Combine(moduleDir, $"{name}.tbd"), "--- !tapi-tbd");

            return (xcfwPath, dylibPath);
        }

        [Theory]
        [InlineData(XCFrameworkPlatformTarget.Simulator, "all", "SimDep")]
        [InlineData(XCFrameworkPlatformTarget.Simulator, "device", "SimDep")]
        [InlineData(XCFrameworkPlatformTarget.Device, "simulator", "DeviceDep")]
        public void Analyze_SingleSliceDependencies_ReportDemotionSeparatelyFromMissingFrameworks(
            XCFrameworkPlatformTarget platform, string architectures, string dependency)
        {
            var (primaryXcfw, primaryDylib) = CreateXCFramework(
                "Primary", "ios-arm64-simulator", SimOnlyPlist("Primary"), isSimulator: true);
            CreateXCFramework("SimDep", "ios-arm64-simulator", SimOnlyPlist("SimDep"), isSimulator: true);
            CreateXCFramework("DeviceDep", "ios-arm64", DeviceOnlyPlist("DeviceDep"), isSimulator: false);

            var runner = new MockCommandRunner();
            runner.SetResponse("otool", 0, $"""
                {primaryDylib}:
                    @rpath/{dependency}.framework/{dependency} (compatibility version 0.0.0)
                    @rpath/Missing.framework/Missing (compatibility version 0.0.0)
                """);
            runner.SetResponse("file", 0, "dynamically linked shared library");

            var result = BinaryDependencyAnalyzer.Analyze(
                primaryDylib, primaryXcfw, "Primary", platform, architectures, _logger, runner);

            Assert.NotNull(result);
            Assert.Empty(result.ResolvedDependencies);
            Assert.Equal(new[] { dependency, "Missing" }, result.AllDetected.Select(dep => dep.FrameworkName));
            Assert.Collection(result.UnresolvedDependencies,
                dep => Assert.Equal((dependency, "missing-slice"), (dep.FrameworkName, dep.UnresolvedReason)),
                dep => Assert.Equal(("Missing", "no-xcframework"), (dep.FrameworkName, dep.UnresolvedReason)));
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Section E: Dependency Manifest Emission
    // ═══════════════════════════════════════════════════════════════════════

    public class DependencyManifestTests : IDisposable
    {
        private readonly string _outputDir;
        private readonly ILogger _logger = NullLogger.Instance;

        public DependencyManifestTests()
        {
            _outputDir = Path.Combine(Path.GetTempPath(), $"manifest_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_outputDir);
        }

        [Fact]
        public void Emit_NoDependencies_MinimalManifest()
        {
            var runner = new MockCommandRunner();
            runner.SetResponse("otool", 0, """
                /path/to/ImagePipeline.framework/ImagePipeline:
                	/usr/lib/libobjc.A.dylib (compatibility version 1.0.0)
                """);

            DependencyManifestEmitter.Emit(
                _outputDir, "ImagePipeline", "/path/to/ImagePipeline.xcframework",
                "/path/to/ImagePipeline", null, null, null, _logger, runner);

            var manifestPath = Path.Combine(_outputDir, "dependency-manifest.json");
            Assert.True(File.Exists(manifestPath));

            var json = JObject.Parse(File.ReadAllText(manifestPath));
            Assert.Equal("ImagePipeline", json["primary"]!["moduleName"]!.ToString());
            Assert.Empty(json["effectiveDependencies"]!);
            Assert.Empty(json["detectedButUnresolved"]!);
            Assert.Empty(json["detectedButOverridden"]!);
            Assert.Equal(new[] { "ImagePipeline" }, json["buildOrder"]!.Values<string>());
            Assert.Empty(json["graphWarnings"]!);
        }

        [Fact]
        public void Emit_MixedDependencies_RecordsResolutionOverrideAndBuildOrder()
        {
            const string primaryPath = "/path/to/ZPrimary.xcframework";
            const string overridePath = "/explicit/path/ZOverride.xcframework";
            const string missingInstallName = "@rpath/MissingLib.framework/MissingLib";
            const string overrideInstallName = "@rpath/ZOverride.framework/ZOverride";
            var runner = new MockCommandRunner();
            runner.SetResponse("-L \"/path/to/ZPrimary\"", 0, $"""
                /path/to/ZPrimary:
                    @rpath/AutoDep.framework/AutoDep (compatibility version 0.0.0)
                    {overrideInstallName} (compatibility version 0.0.0)
                    {missingInstallName} (compatibility version 0.0.0)
                """);
            runner.SetResponse("-L \"/path/to/AutoDep\"", 0, $"""
                /path/to/AutoDep:
                    {overrideInstallName} (compatibility version 0.0.0)
                """);
            runner.SetResponse("-L \"/explicit/path/ZOverride\"", 0, """
                /explicit/path/ZOverride:
                    /usr/lib/libobjc.A.dylib (compatibility version 1.0.0)
                """);

            var auto = new FrameworkDependencyInfo
            {
                XCFrameworkPath = "/path/to/AutoDep.xcframework",
                ModuleName = "AutoDep",
                PackageVersion = "2.0.0",
                DylibPath = "/path/to/AutoDep",
            };
            var manual = new FrameworkDependencyInfo
            {
                XCFrameworkPath = overridePath,
                ModuleName = "ZOverride",
                PackageVersion = "1.0.0",
                DylibPath = "/explicit/path/ZOverride",
            };
            var missing = new DetectedDependency { FrameworkName = "MissingLib", InstallName = missingInstallName };
            var analysis = new DependencyAnalysisResult
            {
                ResolvedDependencies = new List<FrameworkDependencyInfo> { auto },
                UnresolvedDependencies = new List<DetectedDependency> { missing },
                AllDetected = new List<DetectedDependency>
                {
                    new DetectedDependency { FrameworkName = "AutoDep", InstallName = "@rpath/AutoDep.framework/AutoDep" },
                    new DetectedDependency { FrameworkName = "ZOverride", InstallName = overrideInstallName },
                    missing,
                },
            };

            DependencyManifestEmitter.Emit(_outputDir, "ZPrimary", primaryPath, "/path/to/ZPrimary",
                analysis, new List<FrameworkDependencyInfo> { auto, manual }, new[] { overridePath }, _logger, runner);

            var json = JObject.Parse(File.ReadAllText(Path.Combine(_outputDir, "dependency-manifest.json")));
            Assert.Equal("ZPrimary", (string?)json["primary"]!["moduleName"]);
            Assert.Equal(primaryPath, (string?)json["primary"]!["xcframeworkPath"]);
            Assert.Equal(
                new (string?, string?, string?, string?)[]
                {
                    ("AutoDep", "binary-linkage", "2.0.0", "AutoDep.Swift.iOS"),
                    ("ZOverride", "manual", "1.0.0", "ZOverride.Swift.iOS")
                },
                json["effectiveDependencies"]!.Select(dep => ((string?)dep["moduleName"], (string?)dep["source"],
                    (string?)dep["version"], (string?)dep["packageId"])));
            var unresolved = Assert.Single(json["detectedButUnresolved"]!);
            Assert.Equal("MissingLib", (string?)unresolved["frameworkName"]);
            Assert.Equal(missingInstallName, (string?)unresolved["installName"]);
            var overridden = Assert.Single(json["detectedButOverridden"]!);
            Assert.Equal("ZOverride", (string?)overridden["frameworkName"]);
            Assert.Equal(overrideInstallName, (string?)overridden["installName"]);
            Assert.Equal(overridePath, (string?)overridden["overriddenByPath"]);
            Assert.Equal(new[] { "ZOverride", "AutoDep", "ZPrimary" }, json["buildOrder"]!.Values<string>());
            Assert.Empty(json["graphWarnings"]!);
        }

        public void Dispose()
        {
            try { Directory.Delete(_outputDir, true); } catch { }
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Section F: Topological Sort
    // ═══════════════════════════════════════════════════════════════════════

    public class TopologicalSortTests
    {
        [Fact]
        public void Sort_EmptyGraph_ReturnsEmpty()
        {
            var result = TopologicalSort.Sort(new Dictionary<string, List<string>>());
            Assert.Empty(result);
        }

        [Fact]
        public void Sort_LinearChain_CorrectOrder()
        {
            // A→B→C: A depends on B, B depends on C
            var graph = new Dictionary<string, List<string>>
            {
                ["A"] = new List<string> { "B" },
                ["B"] = new List<string> { "C" },
                ["C"] = new List<string>()
            };

            var result = TopologicalSort.Sort(graph);
            Assert.Equal(new[] { "C", "B", "A" }, result);
        }

        [Fact]
        public void Sort_Diamond_CorrectOrder()
        {
            // A→B,C; B→D; C→D: D first, A last
            var graph = new Dictionary<string, List<string>>
            {
                ["A"] = new List<string> { "B", "C" },
                ["B"] = new List<string> { "D" },
                ["C"] = new List<string> { "D" },
                ["D"] = new List<string>()
            };

            var result = TopologicalSort.Sort(graph);
            Assert.Equal("D", result[0]); // D must be first
            Assert.Equal("A", result[3]); // A must be last
            // B and C can be in either order but both before A
            Assert.Contains("B", result.GetRange(1, 2));
            Assert.Contains("C", result.GetRange(1, 2));
        }

        [Fact]
        public void Sort_CycleDetected_Throws()
        {
            var graph = new Dictionary<string, List<string>>
            {
                ["A"] = new List<string> { "B" },
                ["B"] = new List<string> { "A" }
            };

            Assert.Throws<InvalidOperationException>(() => TopologicalSort.Sort(graph));
        }

        [Fact]
        public void Sort_DeterministicTieBreaking()
        {
            // A→C; B→C: C first, then A before B (lexical)
            var graph = new Dictionary<string, List<string>>
            {
                ["A"] = new List<string> { "C" },
                ["B"] = new List<string> { "C" },
                ["C"] = new List<string>()
            };

            var result = TopologicalSort.Sort(graph);
            Assert.Equal(new[] { "C", "A", "B" }, result);
        }

        [Fact]
        public void Sort_SingleNode_ReturnsSelf()
        {
            var graph = new Dictionary<string, List<string>>
            {
                ["A"] = new List<string>()
            };

            var result = TopologicalSort.Sort(graph);
            Assert.Equal(new[] { "A" }, result);
        }

        [Fact]
        public void Sort_NodesOnlyInValues_IncludedInResult()
        {
            // B is only referenced as a dependency, not a key
            var graph = new Dictionary<string, List<string>>
            {
                ["A"] = new List<string> { "B" }
            };

            var result = TopologicalSort.Sort(graph);
            Assert.Equal(2, result.Count);
            Assert.Equal("B", result[0]); // dependency first
            Assert.Equal("A", result[1]);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Section F2: Cycle Fallback at Emitter Level
    // ═══════════════════════════════════════════════════════════════════════

    public class CycleFallbackTests : IDisposable
    {
        private readonly string _outputDir;
        private readonly ILogger _logger = NullLogger.Instance;

        public CycleFallbackTests()
        {
            _outputDir = Path.Combine(Path.GetTempPath(), $"cycle_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_outputDir);
        }

        [Fact]
        public void Emit_CycleInGraph_FallsBackToAlphabetical_WithWarning()
        {
            // Create a mock runner that reports cyclic deps
            var runner = new MockCommandRunner();

            // Primary depends on DepA
            runner.SetResponse("Primary", 0, """
                /path/to/Primary.framework/Primary:
                	@rpath/DepA.framework/DepA (compatibility version 0.0.0)
                """);

            // DepA depends on Primary (cycle!)
            runner.SetResponse("DepA", 0, """
                /path/to/DepA.framework/DepA:
                	@rpath/Primary.framework/Primary (compatibility version 0.0.0)
                """);

            var deps = new List<FrameworkDependencyInfo>
            {
                new FrameworkDependencyInfo
                {
                    XCFrameworkPath = "/path/to/DepA.xcframework",
                    ModuleName = "DepA",
                    DylibPath = "/path/to/DepA"
                }
            };

            DependencyManifestEmitter.Emit(
                _outputDir, "Primary", "/path/to/Primary.xcframework",
                "/path/to/Primary", null, deps, null, _logger, runner);

            var json = JObject.Parse(File.ReadAllText(Path.Combine(_outputDir, "dependency-manifest.json")));

            // Build order should be alphabetical fallback
            var buildOrder = json["buildOrder"]!.Select(t => t.ToString()).ToList();
            Assert.Equal(new[] { "DepA", "Primary" }, buildOrder);

            // Should have a warning about the cycle
            var warnings = json["graphWarnings"]!.Select(t => t.ToString()).ToList();
            Assert.Single(warnings);
            Assert.Contains("cycle", warnings[0], StringComparison.OrdinalIgnoreCase);
        }

        public void Dispose()
        {
            try { Directory.Delete(_outputDir, true); } catch { }
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Section G: CLI + SDK
    // ═══════════════════════════════════════════════════════════════════════

    [Collection("ConsoleCapture")]
    public class AutoDetectCliTests
    {
        [Fact]
        public void Help_IncludesNoAutoDetectOption()
        {
            using (var capture = ConsoleCapture.Begin())
            {
                BindingsGenerator.Main(new[] { "-h" });
                var output = capture.Out;
                Assert.Contains("--no-auto-detect", output);
            }
        }
    }

    public class AutoDetectSdkTests
    {
        [Fact]
        public void SdkProps_DefaultsSwiftAutoDetectDependencies()
        {
            var repoRoot = FindRepoRoot();
            var propsPath = Path.Combine(repoRoot, "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.props");
            var content = File.ReadAllText(propsPath);
            Assert.Contains("<SwiftAutoDetectDependencies Condition=", content);
            Assert.Contains(">true</SwiftAutoDetectDependencies>", content);
        }

        [Fact]
        public void SdkTargets_AutoDetectOption_ControlsFingerprintAndGeneratorFlag()
        {
            var repoRoot = FindRepoRoot();
            var targetsPath = Path.Combine(repoRoot, "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");
            var content = File.ReadAllText(targetsPath);
            Assert.Contains("$(SwiftGenerateDocComments) $(SwiftAutoDetectDependencies) $(SwiftAppleSupplementPrototypeDir)", content);
            Assert.Contains(
                """Condition="!$([System.String]::Equals('$(SwiftAutoDetectDependencies)', 'true', StringComparison.OrdinalIgnoreCase))">$(_SwiftGenCmd) --no-auto-detect""",
                content);
        }

        private static string FindRepoRoot()
        {
            var dir = AppDomain.CurrentDomain.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "CLAUDE.md")))
                dir = Path.GetDirectoryName(dir);
            return dir ?? throw new InvalidOperationException("Could not find repo root");
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Section H: Build Dependency Graph
    // ═══════════════════════════════════════════════════════════════════════

    public class BuildDependencyGraphTests
    {
        [Fact]
        public void BuildDependencyGraph_TransitiveEdges_DiscoveredCorrectly()
        {
            var runner = new MockCommandRunner();

            // Primary depends on A
            runner.SetResponse("Primary", 0, """
                /path/to/Primary.framework/Primary:
                	@rpath/A.framework/A (compatibility version 0.0.0)
                """);

            // A depends on B
            runner.SetResponse("path/to/A", 0, """
                /path/to/A.framework/A:
                	@rpath/B.framework/B (compatibility version 0.0.0)
                """);

            // B has no deps
            runner.SetResponse("path/to/B", 0, """
                /path/to/B.framework/B:
                	/usr/lib/libobjc.A.dylib (compatibility version 1.0.0)
                """);

            var deps = new List<FrameworkDependencyInfo>
            {
                new FrameworkDependencyInfo
                {
                    XCFrameworkPath = "/path/to/A.xcframework",
                    ModuleName = "A",
                    DylibPath = "/path/to/A"
                },
                new FrameworkDependencyInfo
                {
                    XCFrameworkPath = "/path/to/B.xcframework",
                    ModuleName = "B",
                    DylibPath = "/path/to/B"
                }
            };

            var (graph, warnings) = BinaryDependencyAnalyzer.BuildDependencyGraph(
                "Primary", "/path/to/Primary", deps, runner);

            Assert.Contains("A", graph["Primary"]);
            Assert.Contains("B", graph["A"]);
            Assert.Empty(graph["B"]);
            Assert.Empty(warnings);
        }

        [Fact]
        public void BuildDependencyGraph_OtoolFailsOnDep_WarningAdded()
        {
            var runner = new MockCommandRunner();

            // Primary OK
            runner.SetResponse("Primary", 0, """
                /path/to/Primary.framework/Primary:
                	/usr/lib/libobjc.A.dylib (compatibility version 1.0.0)
                """);

            var deps = new List<FrameworkDependencyInfo>
            {
                new FrameworkDependencyInfo
                {
                    XCFrameworkPath = "/path/to/Broken.xcframework",
                    ModuleName = "Broken",
                    DylibPath = "/path/to/Broken"
                }
            };

            // Broken dep fails
            runner.SetResponse("Broken", 1, "", "error");

            var (graph, warnings) = BinaryDependencyAnalyzer.BuildDependencyGraph(
                "Primary", "/path/to/Primary", deps, runner);

            Assert.Single(warnings);
            Assert.Contains("Broken", warnings[0]);
            Assert.Empty(graph["Broken"]); // Empty deps due to failure
        }

        [Fact]
        public void BuildDependencyGraph_NoDeps_PrimaryOnly()
        {
            var runner = new MockCommandRunner();
            runner.SetResponse("otool", 0, """
                /path/to/Primary.framework/Primary:
                	/usr/lib/libobjc.A.dylib (compatibility version 1.0.0)
                """);

            var (graph, warnings) = BinaryDependencyAnalyzer.BuildDependencyGraph(
                "Primary", "/path/to/Primary", null, runner);

            Assert.Single(graph);
            Assert.True(graph.ContainsKey("Primary"));
            Assert.Empty(graph["Primary"]);
            Assert.Empty(warnings);
        }

        [Fact]
        public void BuildDependencyGraph_FrameworkNameDiffersFromModuleName_EdgeResolvesCorrectly()
        {
            // Framework binary name differs from module name — otool reports the binary name
            // but the graph must record the module name for correct edge resolution.
            var runner = new MockCommandRunner();

            runner.SetResponse("Primary", 0, """
                /path/to/Primary.framework/Primary:
                	@rpath/PaymentSdkCore.framework/PaymentSdkCore (compatibility version 0.0.0)
                """);

            runner.SetResponse("path/to/PaymentSdkPayments", 0, """
                /path/to/PaymentSdkPayments.framework/PaymentSdkPayments:
                	/usr/lib/libobjc.A.dylib (compatibility version 1.0.0)
                """);

            var deps = new List<FrameworkDependencyInfo>
            {
                new FrameworkDependencyInfo
                {
                    // xcframework name differs from module name
                    XCFrameworkPath = "/path/to/PaymentSdkCore.xcframework",
                    ModuleName = "PaymentSdkPayments",
                    DylibPath = "/path/to/PaymentSdkPayments"
                }
            };

            var (graph, warnings) = BinaryDependencyAnalyzer.BuildDependencyGraph(
                "Primary", "/path/to/Primary", deps, runner);

            // The edge should use module name, not framework name
            Assert.Contains("PaymentSdkPayments", graph["Primary"]);
            Assert.DoesNotContain("PaymentSdkCore", graph["Primary"]);
            Assert.Empty(warnings);
        }

        [Fact]
        public void BuildDependencyGraph_PrimaryFrameworkNameDiffersFromModule_EdgeResolvesCorrectly()
        {
            // Primary xcframework is "AppUI.xcframework" but module is "AppUIModule"
            // Dep links back to @rpath/AppUI.framework/AppUI — should resolve to "AppUIModule"
            var runner = new MockCommandRunner();

            runner.SetResponse("path/to/AppUIModule", 0, """
                /path/to/AppUI.framework/AppUI:
                	/usr/lib/libobjc.A.dylib (compatibility version 1.0.0)
                """);

            runner.SetResponse("path/to/DepLib", 0, """
                /path/to/DepLib.framework/DepLib:
                	@rpath/AppUI.framework/AppUI (compatibility version 0.0.0)
                """);

            var deps = new List<FrameworkDependencyInfo>
            {
                new FrameworkDependencyInfo
                {
                    XCFrameworkPath = "/path/to/DepLib.xcframework",
                    ModuleName = "DepLib",
                    DylibPath = "/path/to/DepLib"
                }
            };

            var (graph, warnings) = BinaryDependencyAnalyzer.BuildDependencyGraph(
                "AppUIModule", "/path/to/AppUIModule", deps, runner,
                primaryXCFrameworkPath: "/path/to/AppUI.xcframework");

            // DepLib's edge should resolve @rpath/AppUI.framework/AppUI → module "AppUIModule"
            Assert.Contains("AppUIModule", graph["DepLib"]);
            Assert.Empty(warnings);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Section I: Name-Mismatch Override Detection
    // ═══════════════════════════════════════════════════════════════════════

    public class NameMismatchOverrideTests : IDisposable
    {
        private readonly string _outputDir;
        private readonly ILogger _logger = NullLogger.Instance;

        public NameMismatchOverrideTests()
        {
            _outputDir = Path.Combine(Path.GetTempPath(), $"mismatch_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_outputDir);
        }

        [Fact]
        public void Emit_OverrideDetected_WhenFrameworkNameDiffersFromModuleName()
        {
            // Detected framework binary name differs from the manually-specified module name;
            // xcframework path is derived from the binary name.
            var runner = new MockCommandRunner();
            runner.SetResponse("otool", 0, """
                /path/to/Primary.framework/Primary:
                	/usr/lib/libobjc.A.dylib (compatibility version 1.0.0)
                """);

            // Mock for dep's otool
            runner.SetResponse("PaymentSdkPayments", 0, """
                /path/to/PaymentSdkPayments.framework/PaymentSdkPayments:
                	/usr/lib/libobjc.A.dylib (compatibility version 1.0.0)
                """);

            var analysisResult = new DependencyAnalysisResult
            {
                ResolvedDependencies = new List<FrameworkDependencyInfo>(),
                UnresolvedDependencies = new List<DetectedDependency>(),
                AllDetected = new List<DetectedDependency>
                {
                    new DetectedDependency
                    {
                        FrameworkName = "PaymentSdkCore", // binary name differs from module
                        InstallName = "@rpath/PaymentSdkCore.framework/PaymentSdkCore"
                    }
                }
            };

            var effectiveDeps = new List<FrameworkDependencyInfo>
            {
                new FrameworkDependencyInfo
                {
                    // xcframework name differs from module name
                    XCFrameworkPath = "/explicit/PaymentSdkCore.xcframework",
                    ModuleName = "PaymentSdkPayments",
                    PackageVersion = "1.0.0",
                    DylibPath = "/explicit/PaymentSdkPayments"
                }
            };

            DependencyManifestEmitter.Emit(
                _outputDir, "Primary", "/path/to/Primary.xcframework",
                "/path/to/Primary", analysisResult, effectiveDeps,
                new[] { "/explicit/PaymentSdkCore.xcframework" }, _logger, runner);

            var json = JObject.Parse(File.ReadAllText(Path.Combine(_outputDir, "dependency-manifest.json")));

            // Override should be detected via xcframework-derived framework name
            var overridden = json["detectedButOverridden"]!;
            Assert.Single(overridden);
            Assert.Equal("PaymentSdkCore", overridden[0]!["frameworkName"]!.ToString());
        }

        public void Dispose()
        {
            try { Directory.Delete(_outputDir, true); } catch { }
        }
    }
}
