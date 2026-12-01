// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests
{
    #region A. SymbolGraphExtractor Tests

    public class SymbolGraphExtractorTests : IDisposable
    {
        private static readonly ILogger Logger = NullLogger.Instance;
        private readonly string _tempDir;
        private readonly string _outputDir;

        public SymbolGraphExtractorTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"sgx_test_{Guid.NewGuid():N}");
            _outputDir = Path.Combine(_tempDir, "output");
            Directory.CreateDirectory(_outputDir);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, true); } catch { }
            }
        }

        private XCFrameworkResolution CreateResolution(bool isSimulator = true, string arch = "arm64")
        {
            // Create a minimal framework directory structure for ResolveDeploymentTarget
            var frameworkDir = Path.Combine(_tempDir, "TestLib.framework");
            Directory.CreateDirectory(frameworkDir);
            var dylibPath = Path.Combine(frameworkDir, "TestLib");
            File.WriteAllText(dylibPath, ""); // stub

            return new XCFrameworkResolution
            {
                AbiJsonPath = Path.Combine(_tempDir, "test.abi.json"),
                DylibPath = dylibPath,
                TbdPath = Path.Combine(_tempDir, "test.tbd"),
                ModuleName = "TestLib",
                XCFrameworkPath = Path.Combine(_tempDir, "TestLib.xcframework"),
                FrameworkSearchPath = Path.Combine(_tempDir, "ios-arm64-simulator"),
                LibraryIdentifier = isSimulator ? "ios-arm64-simulator" : "ios-arm64",
                IsSimulatorSlice = isSimulator,
                SelectedArchitecture = arch,
                SupportedArchitectures = new[] { arch }
            };
        }

        [Fact]
        public void Extract_UsesSliceSdkAndTriple_AndReplacesStaleOutput()
        {
            const string sdkPath = "/path with spaces/SDK";
            const string plist = "<plist><dict><key>MinimumOSVersion</key><string>16.0</string></dict></plist>";
            var output = Path.Combine(_outputDir, "symbolgraph");
            var staleFile = Path.Combine(output, "OldModule.symbols.json");
            var generatedFile = Path.Combine(output, "TestLib.symbols.json");

            foreach (var (isSimulator, sdkName, triple) in new[]
            {
                (true, "iphonesimulator", "arm64-apple-ios16.0-simulator"),
                (false, "iphoneos", "arm64-apple-ios16.0"),
            })
            {
                Directory.CreateDirectory(output);
                File.WriteAllText(staleFile, "stale");
                var resolution = CreateResolution(isSimulator);
                var plistPath = Path.Combine(Path.GetDirectoryName(resolution.DylibPath)!, "Info.plist");
                File.WriteAllText(plistPath, plist);
                var runner = new MockCommandRunner();
                runner.SetResponse("--show-sdk-path", 0, sdkPath);
                runner.SetResponse("plutil", 0, plist);
                runner.SetResponse("swift-symbolgraph-extract", 0, "");
                var sideEffects = new SideEffectCommandRunner(runner, (_, args) =>
                {
                    if (args.StartsWith("swift-symbolgraph-extract ", StringComparison.Ordinal))
                    {
                        Assert.False(File.Exists(staleFile), $"Stale symbol graph survived the {sdkName} cleanup.");
                        File.WriteAllText(generatedFile, "{}");
                    }
                });

                var result = SymbolGraphExtractor.Extract(resolution, _outputDir, Logger, sideEffects);

                Assert.Equal(output, result);
                Assert.Equal(generatedFile, Assert.Single(Directory.GetFiles(output)));
                Assert.Contains(("xcrun", $"--sdk {sdkName} --show-sdk-path"), runner.Invocations);
                var extract = Assert.Single(runner.Invocations,
                    call => call.Arguments.StartsWith("swift-symbolgraph-extract ", StringComparison.Ordinal));
                Assert.Equal("xcrun", extract.Command);
                Assert.Contains("-module-name TestLib", extract.Arguments);
                Assert.Contains($"-target {triple} -sdk \"{sdkPath}\"", extract.Arguments);
                Assert.Contains($"-F \"{resolution.FrameworkSearchPath}\" -output-dir \"{output}\"", extract.Arguments);
                Assert.Contains("-minimum-access-level public", extract.Arguments);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Extract_SearchesASliceRootModulesDirectory_OnlyWhenTheModuleLivesThere(bool bareLibrarySlice)
        {
            // A bare-library slice (lib<Module>.a) keeps Modules/<Module>.swiftmodule at the slice root,
            // where -F finds nothing; a framework slice keeps it inside the bundle.
            var resolution = CreateResolution();
            var modulesDir = Path.Combine(resolution.FrameworkSearchPath, "Modules");
            if (bareLibrarySlice)
                Directory.CreateDirectory(Path.Combine(modulesDir, "TestLib.swiftmodule"));
            var output = Path.Combine(_outputDir, "symbolgraph");
            var runner = new MockCommandRunner();
            runner.SetResponse("--show-sdk-path", 0, "/path/to/sdk");
            runner.SetResponse("plutil", 0, "{\"MinimumOSVersion\":\"15.0\"}");
            runner.SetResponse("swift-symbolgraph-extract", 0, "");
            var sideEffects = new SideEffectCommandRunner(runner, (_, args) =>
            {
                if (args.StartsWith("swift-symbolgraph-extract ", StringComparison.Ordinal))
                    File.WriteAllText(Path.Combine(output, "TestLib.symbols.json"), "{}");
            });

            Assert.Equal(output, SymbolGraphExtractor.Extract(resolution, _outputDir, Logger, sideEffects));

            var extract = Assert.Single(runner.Invocations,
                call => call.Arguments.StartsWith("swift-symbolgraph-extract ", StringComparison.Ordinal));
            Assert.Equal(bareLibrarySlice, extract.Arguments.Contains($"-I \"{modulesDir}\"", StringComparison.Ordinal));
        }

        [Fact]
        public void Extract_CommandFails_ReturnsNull_LogsWarning()
        {
            var runner = new MockCommandRunner();
            runner.SetResponse("--show-sdk-path", 0, "/path/to/sdk");
            runner.SetResponse("swift-symbolgraph-extract", 1, "", "error: module not found");
            runner.SetResponse("plutil", 0, "{\"MinimumOSVersion\":\"15.0\"}");

            var resolution = CreateResolution();

            var result = SymbolGraphExtractor.Extract(resolution, _outputDir, Logger, runner);

            Assert.Null(result);
        }

        [Fact]
        public void Extract_XcrunNotFound_ReturnsNull()
        {
            var runner = new ThrowingCommandRunner();

            var resolution = CreateResolution();

            var result = SymbolGraphExtractor.Extract(resolution, _outputDir, Logger, runner);

            Assert.Null(result);
        }

        [Fact]
        public void Extract_NoSymbolsJsonOutput_ReturnsNull()
        {
            var runner = new MockCommandRunner();
            runner.SetResponse("--show-sdk-path", 0, "/path/to/sdk");
            runner.SetResponse("swift-symbolgraph-extract", 0, ""); // Succeeds but produces no files
            runner.SetResponse("plutil", 0, "{\"MinimumOSVersion\":\"15.0\"}");

            var resolution = CreateResolution();

            var result = SymbolGraphExtractor.Extract(resolution, _outputDir, Logger, runner);

            Assert.Null(result);
        }

        [Fact]
        public void Extract_SdkResolutionFails_ReturnsNull()
        {
            var runner = new MockCommandRunner();
            runner.SetResponse("--show-sdk-path", 1, "", "xcrun: error: unable to find sdk");

            var resolution = CreateResolution();

            var result = SymbolGraphExtractor.Extract(resolution, _outputDir, Logger, runner);

            Assert.Null(result);
        }
    }

    /// <summary>
    /// Command runner that delegates to an inner runner but triggers side effects
    /// (e.g., creating output files) to simulate real tool behavior.
    /// </summary>
    internal sealed class SideEffectCommandRunner : ICommandRunner
    {
        private readonly MockCommandRunner _inner;
        private readonly Action<string, string> _sideEffect;

        public SideEffectCommandRunner(MockCommandRunner inner, Action<string, string> sideEffect)
        {
            _inner = inner;
            _sideEffect = sideEffect;
        }

        public (int ExitCode, string StdOut, string StdErr) Run(string command, string arguments, int timeoutMs = 30000)
        {
            _sideEffect(command, arguments);
            return _inner.Run(command, arguments, timeoutMs);
        }
    }

    /// <summary>
    /// Command runner that throws on any invocation, simulating a missing tool.
    /// </summary>
    internal sealed class ThrowingCommandRunner : ICommandRunner
    {
        public (int ExitCode, string StdOut, string StdErr) Run(string command, string arguments, int timeoutMs = 30000)
        {
            throw new InvalidOperationException($"Command not found: {command}");
        }
    }

    #endregion

    #region B. ResolveSymbolGraphPath Tests

    [Trait("Category", "ResolveSymbolGraphPath")]
    public class ResolveSymbolGraphPathTests
    {
        private static readonly ILogger Logger = NullLogger.Instance;

        [Fact]
        public void ResolveSymbolGraphPath_ExplicitSymbolGraph_AlwaysReturned_EvenWithNoDocs()
        {
            var result = BindingsGenerator.ResolveSymbolGraphPath(
                explicitSymbolGraph: "/path/to/symbolgraph",
                noDocs: true,
                resolution: null,
                outputDirectory: "/output",
                Logger);

            Assert.Equal("/path/to/symbolgraph", result);
        }

        [Fact]
        public void ResolveSymbolGraphPath_NoDocs_NoExplicitPath_ReturnsNull()
        {
            var result = BindingsGenerator.ResolveSymbolGraphPath(
                explicitSymbolGraph: null,
                noDocs: true,
                resolution: null,
                outputDirectory: "/output",
                Logger);

            Assert.Null(result);
        }

        [Fact]
        public void ResolveSymbolGraphPath_XcframeworkMode_NoFlags_AutoExtracts()
        {
            // Create a minimal resolution that will trigger extraction
            var tempDir = Path.Combine(Path.GetTempPath(), $"rsgp_test_{Guid.NewGuid():N}");
            var outputDir = Path.Combine(tempDir, "output");
            Directory.CreateDirectory(outputDir);

            try
            {
                var frameworkDir = Path.Combine(tempDir, "TestLib.framework");
                Directory.CreateDirectory(frameworkDir);
                var dylibPath = Path.Combine(frameworkDir, "TestLib");
                File.WriteAllText(dylibPath, "");

                var resolution = new XCFrameworkResolution
                {
                    AbiJsonPath = Path.Combine(tempDir, "test.abi.json"),
                    DylibPath = dylibPath,
                    TbdPath = Path.Combine(tempDir, "test.tbd"),
                    ModuleName = "TestLib",
                    XCFrameworkPath = Path.Combine(tempDir, "TestLib.xcframework"),
                    FrameworkSearchPath = Path.Combine(tempDir, "ios-arm64-simulator"),
                    LibraryIdentifier = "ios-arm64-simulator",
                    IsSimulatorSlice = true,
                    SelectedArchitecture = "arm64",
                    SupportedArchitectures = new[] { "arm64" }
                };

                var runner = new MockCommandRunner();
                runner.SetResponse("--show-sdk-path", 0, "/path/to/sdk");
                runner.SetResponse("swift-symbolgraph-extract", 0, "");
                runner.SetResponse("plutil", 0, "{\"MinimumOSVersion\":\"15.0\"}");

                var sideEffectRunner = new SideEffectCommandRunner(runner, (cmd, args) =>
                {
                    if (args.Contains("swift-symbolgraph-extract"))
                    {
                        var sgDir = Path.Combine(outputDir, "symbolgraph");
                        Directory.CreateDirectory(sgDir);
                        File.WriteAllText(Path.Combine(sgDir, "TestLib.symbols.json"), "{}");
                    }
                });

                var result = BindingsGenerator.ResolveSymbolGraphPath(
                    explicitSymbolGraph: null,
                    noDocs: false,
                    resolution: resolution,
                    outputDirectory: outputDir,
                    Logger,
                    commandRunner: sideEffectRunner);

                Assert.NotNull(result);
                Assert.Contains("symbolgraph", result);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, true); } catch { }
                }
            }
        }

        [Fact]
        public void ResolveSymbolGraphPath_ManualMode_NoResolution_ReturnsNull()
        {
            var result = BindingsGenerator.ResolveSymbolGraphPath(
                explicitSymbolGraph: null,
                noDocs: false,
                resolution: null,
                outputDirectory: "/output",
                Logger);

            Assert.Null(result);
        }
    }

    #endregion
}
