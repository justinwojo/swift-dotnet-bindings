// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests
{
    public class PlatformInfoFactoryTests
    {
        [Theory]
        [InlineData(ApplePlatform.iOS, "net10.0-ios", "ios-arm64", "iOS", "ios", "15.0", true)]
        [InlineData(ApplePlatform.macOS, "net10.0-macos", "osx-arm64", "macOS", "macos", "12.0", false)]
        [InlineData(ApplePlatform.tvOS, "net10.0-tvos", "tvos-arm64", "tvOS", "tvos", "15.0", true)]
        [InlineData(ApplePlatform.MacCatalyst, "net10.0-maccatalyst", "maccatalyst-arm64", "MacCatalyst", "ios", "15.0", false)]
        public void Create_ProvidesPlatformPackageValues(
            ApplePlatform platform, string tfm, string nugetRid, string packagePlatform,
            string plistPlatform, string minimumOS, bool hasSimulator)
        {
            var info = PlatformInfoFactory.Create(platform);
            const string expectedDefaultVersion = "26.0";
            var packTfm = tfm + expectedDefaultVersion;

            Assert.Equal(platform, info.Platform);
            Assert.Equal(tfm, info.Tfm);
            Assert.Equal(expectedDefaultVersion, info.PlatformVersion);
            Assert.Equal(expectedDefaultVersion, PlatformInfo.DefaultPlatformVersion);
            Assert.Equal(packTfm, info.PackTfm);
            Assert.Equal(nugetRid, info.NuGetRid);
            Assert.Equal(plistPlatform, info.PlistPlatformString);
            Assert.Equal(minimumOS, info.DefaultMinimumOS);
            Assert.Equal(hasSimulator, info.HasSimulatorVariant);
            Assert.Equal($".Swift.{packagePlatform}", info.SwiftPackageIdSuffix);
            Assert.Equal($".ObjC.{packagePlatform}", info.ObjCPackageIdSuffix);
            Assert.Equal($"TestLibrary.Swift.{packagePlatform}", info.GetDefaultSwiftPackageId("TestLibrary"));
            Assert.Equal($"TestLibrary.ObjC.{packagePlatform}", info.GetDefaultObjCPackageId("TestLibrary"));
            Assert.Equal($"native/{packTfm}/TestLibrary.xcframework/", info.GetNativePackPath("TestLibrary.xcframework"));
            Assert.Equal($"buildTransitive/{packTfm}/", info.GetBuildTransitivePath());

            Assert.Same(info.DeviceSlice, info.GetSlice(false));
            if (hasSimulator)
            {
                Assert.NotNull(info.SimulatorSlice);
                Assert.Same(info.SimulatorSlice, info.GetSlice(true));
                Assert.Collection(info.AllSlices,
                    slice => Assert.Same(info.SimulatorSlice, slice),
                    slice => Assert.Same(info.DeviceSlice, slice));
            }
            else
            {
                Assert.Null(info.SimulatorSlice);
                Assert.Same(info.DeviceSlice, info.GetSlice(true));
                Assert.Same(info.DeviceSlice, Assert.Single(info.AllSlices));
            }
        }

        [Theory]
        [InlineData(ApplePlatform.iOS, true, "iphonesimulator", "ios-arm64-simulator", "iPhoneSimulator", "ios",
            "simulator", "iOS Simulator", "17.0", "15.0", "arm64-apple-ios17.0-simulator", "arm64-apple-ios15.0-simulator")]
        [InlineData(ApplePlatform.iOS, false, "iphoneos", "ios-arm64", "iPhoneOS", "ios",
            null, "iOS Device", "17.0", "15.0", "arm64-apple-ios17.0", "arm64-apple-ios15.0")]
        [InlineData(ApplePlatform.macOS, false, "macosx", "macos-arm64", "MacOSX", "macos",
            null, "macOS Device", "14.0", "12.0", "arm64-apple-macos14.0", "arm64-apple-macos12.0")]
        [InlineData(ApplePlatform.tvOS, true, "appletvsimulator", "tvos-arm64-simulator", "AppleTVSimulator", "tvos",
            "simulator", "tvOS Simulator", "17.0", "15.0", "arm64-apple-tvos17.0-simulator", "arm64-apple-tvos15.0-simulator")]
        [InlineData(ApplePlatform.tvOS, false, "appletvos", "tvos-arm64", "AppleTVOS", "tvos",
            null, "tvOS Device", "17.0", "15.0", "arm64-apple-tvos17.0", "arm64-apple-tvos15.0")]
        [InlineData(ApplePlatform.MacCatalyst, false, "macosx", "ios-arm64-maccatalyst", "MacOSX", "ios",
            "maccatalyst", "MacCatalyst Device", "17.0", "15.0", "arm64-apple-ios17.0-macabi", "arm64-apple-ios15.0-macabi")]
        public void Create_ProvidesSliceValues(
            ApplePlatform platform, bool isSimulator, string sdk, string sliceId, string plistName,
            string frameworkPlatform, string? variant, string displayName, string raisedMinimum, string defaultMinimum,
            string raisedTriple, string defaultTriple)
        {
            var slice = PlatformInfoFactory.Create(platform).GetSlice(isSimulator);
            Assert.Equal(platform, slice.Platform);
            Assert.Equal(isSimulator, slice.IsSimulator);
            Assert.Equal(sdk, slice.SdkName);
            Assert.Equal(sliceId, slice.SliceId);
            Assert.Equal(plistName, slice.PlistPlatformName);
            Assert.Equal(frameworkPlatform, slice.XCFrameworkPlatformString);
            Assert.Equal(variant, slice.XCFrameworkPlatformVariant);
            Assert.Equal("arm64", slice.Architecture);
            Assert.Equal(displayName, slice.DisplayName);
            Assert.Equal(raisedTriple, slice.GetTargetTriple(raisedMinimum));
            Assert.Equal(defaultTriple, slice.GetTargetTriple(defaultMinimum));
        }

        #region ParsePlatform() — valid + invalid inputs

        [Theory]
        [InlineData("IOS", ApplePlatform.iOS)]
        [InlineData(null, ApplePlatform.iOS)]
        [InlineData("macos", ApplePlatform.macOS)]
        [InlineData("tvos", ApplePlatform.tvOS)]
        [InlineData("maccatalyst", ApplePlatform.MacCatalyst)]
        [InlineData("mac-catalyst", ApplePlatform.MacCatalyst)]
        public void ParsePlatform_ValidInputs(string? input, ApplePlatform expected)
        {
            var result = PlatformInfoFactory.ParsePlatform(input);
            Assert.NotNull(result);
            Assert.Equal(expected, result!.Value);
        }

        [Theory]
        [InlineData("windows")]
        [InlineData("")]
        [InlineData("visionos")]
        public void ParsePlatform_InvalidInputs_ReturnsNull(string input)
        {
            var result = PlatformInfoFactory.ParsePlatform(input);
            Assert.Null(result);
        }

        #endregion

        #region DetectFromPlistPlatform()

        [Theory]
        [InlineData("ios", null, ApplePlatform.iOS)]
        [InlineData("ios", "simulator", ApplePlatform.iOS)]
        [InlineData("ios", "maccatalyst", ApplePlatform.MacCatalyst)]
        [InlineData("macos", null, ApplePlatform.macOS)]
        [InlineData("tvos", null, ApplePlatform.tvOS)]
        [InlineData("tvos", "simulator", ApplePlatform.tvOS)]
        public void DetectFromPlistPlatform_CorrectPlatform(
            string supportedPlatform, string? variant, ApplePlatform expected)
        {
            var result = PlatformInfoFactory.DetectFromPlistPlatform(supportedPlatform, variant);
            Assert.Equal(expected, result);
        }

        #endregion

        [Theory]
        [InlineData(ApplePlatform.iOS, "26.2", "net10.0-ios26.2", "buildTransitive/net10.0-ios26.2/")]
        [InlineData(ApplePlatform.iOS, "27.0", "net10.0-ios27.0", "buildTransitive/net10.0-ios27.0/")]
        [InlineData(ApplePlatform.macOS, "26.4", "net10.0-macos26.4", "buildTransitive/net10.0-macos26.4/")]
        [InlineData(ApplePlatform.tvOS, "26.2", "net10.0-tvos26.2", "buildTransitive/net10.0-tvos26.2/")]
        [InlineData(ApplePlatform.MacCatalyst, "26.2", "net10.0-maccatalyst26.2", "buildTransitive/net10.0-maccatalyst26.2/")]
        public void Create_WithPlatformVersionOverride_FlowsToPackTfmAndBuildTransitive(
            ApplePlatform platform, string overrideVersion, string expectedPackTfm, string expectedBuildTransitive)
        {
            // Pin the --platform-version flag plumbing: the override must reach BOTH
            // PackTfm (used by the generator-emitted <TargetFramework>) and the
            // buildTransitive/ pack path. Both must come from the same source so they
            // cannot drift on multi-workload machines. The default DefaultPlatformVersion
            // value must NOT leak through when an override is supplied.
            var pi = PlatformInfoFactory.Create(platform, overrideVersion);
            Assert.Equal(overrideVersion, pi.PlatformVersion);
            Assert.Equal(expectedPackTfm, pi.PackTfm);
            Assert.Equal(expectedBuildTransitive, pi.GetBuildTransitivePath());
            Assert.DoesNotContain(PlatformInfo.DefaultPlatformVersion, pi.PackTfm);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("\t")]
        public void Create_WithNullEmptyOrWhitespacePlatformVersion_FallsBackToDefault(string? overrideVersion)
        {
            // Null/empty/whitespace overrides must fall back to DefaultPlatformVersion
            // so (a) callers that don't pass --platform-version see today's behavior
            // unchanged, and (b) a poorly-quoted shell invocation that passes "   " can't
            // produce <TargetFramework>net10.0-ios   </TargetFramework>. The factory uses
            // string.IsNullOrWhiteSpace specifically to handle the whitespace case.
            var pi = PlatformInfoFactory.Create(ApplePlatform.iOS, overrideVersion);
            var piDefault = PlatformInfoFactory.Create(ApplePlatform.iOS);

            Assert.Equal(PlatformInfo.DefaultPlatformVersion, pi.PlatformVersion);
            Assert.Equal(piDefault.PackTfm, pi.PackTfm);
        }

    }

    public class XCFrameworkResolverPlatformTests
    {
        private static readonly ILogger Logger = NullLogger.Instance;

        /// <summary>
        /// Builds a minimal xcframework Info.plist XML with the given slices.
        /// </summary>
        private static string BuildPlistXml(params (string platform, string? variant, string identifier)[] slices)
        {
            var entries = string.Join("\n", slices.Select(s =>
            {
                var variantEntry = s.variant != null
                    ? $@"
                <key>SupportedPlatformVariant</key>
                <string>{s.variant}</string>"
                    : "";
                return $@"
            <dict>
                <key>BinaryPath</key>
                <string>Test.framework/Test</string>
                <key>LibraryIdentifier</key>
                <string>{s.identifier}</string>
                <key>LibraryPath</key>
                <string>Test.framework</string>
                <key>SupportedArchitectures</key>
                <array><string>arm64</string></array>
                <key>SupportedPlatform</key>
                <string>{s.platform}</string>{variantEntry}
            </dict>";
            }));

            return $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<!DOCTYPE plist PUBLIC ""-//Apple//DTD PLIST 1.0//EN"" ""http://www.apple.com/DTDs/PropertyList-1.0.dtd"">
<plist version=""1.0"">
<dict>
    <key>AvailableLibraries</key>
    <array>{entries}
    </array>
</dict>
</plist>";
        }

        [Fact]
        public void SelectSlice_MixedPlatforms_ChoosesTheRequestedVariant()
        {
            var plistXml = BuildPlistXml(
                ("ios", "simulator", "ios-arm64-simulator"),
                ("ios", null, "ios-arm64"),
                ("macos", null, "macos-arm64"),
                ("tvos", "simulator", "tvos-arm64-simulator"),
                ("tvos", null, "tvos-arm64"),
                ("ios", "maccatalyst", "ios-arm64-maccatalyst"));

            var tempDir = Path.Combine(Path.GetTempPath(), $"plist_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var plistPath = Path.Combine(tempDir, "Info.plist");
                File.WriteAllText(plistPath, plistXml);
                var slices = XCFrameworkResolver.ParseInfoPlist(plistPath);

                CheckSlice(ApplePlatform.macOS, XCFrameworkPlatformTarget.Device, "macos", null, "macos-arm64");
                CheckSlice(ApplePlatform.MacCatalyst, XCFrameworkPlatformTarget.Device,
                    "ios", "maccatalyst", "ios-arm64-maccatalyst");
                CheckSlice(ApplePlatform.tvOS, XCFrameworkPlatformTarget.Simulator,
                    "tvos", "simulator", "tvos-arm64-simulator");
                CheckSlice(null, XCFrameworkPlatformTarget.Simulator, "ios", "simulator", "ios-arm64-simulator");

                void CheckSlice(ApplePlatform? platform, XCFrameworkPlatformTarget target,
                    string expectedPlatform, string? expectedVariant, string expectedId)
                {
                    var info = platform.HasValue ? PlatformInfoFactory.Create(platform.Value) : null;
                    var selected = XCFrameworkResolver.SelectSlice(slices, target, Logger, info);

                    Assert.Equal((expectedPlatform, expectedVariant, expectedId),
                        (selected.SupportedPlatform, selected.SupportedPlatformVariant, selected.LibraryIdentifier));
                }
            }
            finally
            {
                Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public void SelectSlice_macOS_NoMacSlice_Throws()
        {
            var plistXml = BuildPlistXml(
                ("ios", "simulator", "ios-arm64-simulator"),
                ("ios", null, "ios-arm64"));

            var tempDir = Path.Combine(Path.GetTempPath(), $"plist_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var plistPath = Path.Combine(tempDir, "Info.plist");
                File.WriteAllText(plistPath, plistXml);
                var slices = XCFrameworkResolver.ParseInfoPlist(plistPath);

                var macInfo = PlatformInfoFactory.Create(ApplePlatform.macOS);
                var ex = Assert.Throws<InvalidOperationException>(
                    () => XCFrameworkResolver.SelectSlice(slices, XCFrameworkPlatformTarget.Device, Logger, macInfo));

                Assert.Contains("macOS", ex.Message);
                Assert.Contains("No", ex.Message);
            }
            finally
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    public class BindingProjectEmitterPlatformTests
    {
        private static readonly ILogger Logger = NullLogger.Instance;

        [Theory]
        [InlineData(ApplePlatform.iOS, "ImagePipeline.Swift.iOS")]
        [InlineData(ApplePlatform.macOS, "ImagePipeline.Swift.macOS")]
        [InlineData(ApplePlatform.tvOS, "ImagePipeline.Swift.tvOS")]
        [InlineData(ApplePlatform.MacCatalyst, "ImagePipeline.Swift.MacCatalyst")]
        public void Emit_CorrectTfmAndPackageId_PerPlatform(ApplePlatform platform, string expectedPackageId)
        {
            var pi = PlatformInfoFactory.Create(platform);
            var tempDir = Path.Combine(Path.GetTempPath(), $"emitter_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var xcfwDir = Path.Combine(tempDir, "ImagePipeline.xcframework");
            Directory.CreateDirectory(xcfwDir);

            try
            {
                BindingProjectEmitter.Emit(new BindingProjectEmitterOptions
                {
                    OutputDirectory = tempDir,
                    ModuleName = "ImagePipeline",
                    Metadata = new XCFrameworkMetadata
                    {
                        PackageVersion = "1.0.0",
                        IsVersionPlaceholder = false,
                        EffectiveMinimumOSVersion = "15.0",
                        ModuleName = "ImagePipeline",
                        Platforms = new List<string> { "ios" },
                    },
                    SourceXCFrameworkPath = xcfwDir,
                    PlatformInfo = pi,
                }, Logger);

                var csprojPath = Path.Combine(tempDir, $"{expectedPackageId}.csproj");
                Assert.True(File.Exists(csprojPath), $"Expected {expectedPackageId}.csproj to exist");

                var content = File.ReadAllText(csprojPath);
                // <TargetFramework> and buildTransitive/ both source from pi.PackTfm so they
                // cannot drift on multi-workload machines. Test asserts both directly off pi
                // (not a hardcoded string) so future bumps to DefaultPlatformVersion don't
                // cascade into per-platform inline-data updates.
                Assert.Contains($"<TargetFramework>{pi.PackTfm}</TargetFramework>", content);
                Assert.Contains($"<PackageId>{expectedPackageId}</PackageId>", content);
                Assert.Contains($"native/{pi.PackTfm}/", content);
                Assert.DoesNotContain("runtimes/", content);
                Assert.Contains($"buildTransitive/{pi.PackTfm}/", content);
            }
            finally
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    public class ConsumerTargetsEmitterPlatformTests
    {
        private static readonly ILogger Logger = NullLogger.Instance;

        [Theory]
        [InlineData(ApplePlatform.iOS, "ios-arm64")]
        [InlineData(ApplePlatform.macOS, "osx-arm64")]
        [InlineData(ApplePlatform.tvOS, "tvos-arm64")]
        [InlineData(ApplePlatform.MacCatalyst, "maccatalyst-arm64")]
        public void Emit_NativePathsKeyedByCopyTfm_PerPlatform(ApplePlatform platform, string expectedRid)
        {
            var pi = PlatformInfoFactory.Create(platform);
            var tempDir = Path.Combine(Path.GetTempPath(), $"targets_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var packageId = pi.GetDefaultSwiftPackageId("Test");

            try
            {
                ConsumerTargetsEmitter.Emit(new ConsumerTargetsEmitterOptions
                {
                    OutputDirectory = tempDir,
                    ModuleName = "Test",
                    PackageId = packageId,
                    EffectiveMinimumOSVersion = "15.0",
                    HasWrapperXCFramework = true,
                    PlatformInfo = pi,
                }, Logger);

                var targetsPath = Path.Combine(tempDir, $"{packageId}.targets");
                Assert.True(File.Exists(targetsPath));

                var content = File.ReadAllText(targetsPath);
                Assert.Contains($"../../native/{pi.PackTfm}/Test.xcframework", content);
                Assert.Contains($"../../native/{pi.PackTfm}/TestSwiftBindings.xcframework", content);
                Assert.DoesNotContain($"runtimes/{expectedRid}", content);
            }
            finally
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    /// <summary>
    /// Tests that ShouldCompileWrapper is platform-aware: no-simulator platforms always compile.
    /// </summary>
    public class ShouldCompileWrapperPlatformTests
    {
        [Theory]
        [InlineData(ApplePlatform.macOS)]
        [InlineData(ApplePlatform.MacCatalyst)]
        public void NoSimulatorPlatform_CompilesForSimulatorOrDeviceRequest(ApplePlatform platform)
        {
            // macOS and Mac Catalyst have no simulator variant.
            // Even when wrapperArchitectures is "simulator" (the default) and the slice is device-only,
            // ShouldCompileWrapper must return true so the wrapper gets compiled.
            var pi = PlatformInfoFactory.Create(platform);
            Assert.True(BindingsGenerator.ShouldCompileWrapper(
                isSimulatorSlice: false, wrapperArchitectures: "simulator", platformInfo: pi));

            Assert.True(BindingsGenerator.ShouldCompileWrapper(
                isSimulatorSlice: false, wrapperArchitectures: "device", platformInfo: pi));
        }

        [Fact]
        public void iOS_DeviceSlice_SimulatorArch_NoPlatformInfo_ReturnsFalse()
        {
            // Backward compat: without platformInfo, device + simulator = false (existing behavior)
            Assert.False(BindingsGenerator.ShouldCompileWrapper(
                isSimulatorSlice: false, wrapperArchitectures: "simulator"));
        }

        [Fact]
        public void iOS_DeviceSlice_SimulatorArch_WithPlatformInfo_ReturnsFalse()
        {
            var pi = PlatformInfoFactory.Create(ApplePlatform.iOS);
            Assert.False(BindingsGenerator.ShouldCompileWrapper(
                isSimulatorSlice: false, wrapperArchitectures: "simulator", platformInfo: pi));
        }

        [Fact]
        public void DirectModeFallback_DeviceSliceDefaultArchNoLibrary_Warns()
        {
            // The accidental direct-mode cell: device-slice metadata, the default simulator wrapper
            // architecture, no --async-library. The warning names the cause and both remedies.
            var pi = PlatformInfoFactory.Create(ApplePlatform.iOS);
            var wouldCompile = BindingsGenerator.ShouldCompileWrapper(
                isSimulatorSlice: false, wrapperArchitectures: "simulator", platformInfo: pi);

            var warning = BindingsGenerator.DirectModeFallbackWarning(wouldCompile, asyncLibrary: null);

            Assert.NotNull(warning);
            Assert.Contains("direct mode", warning);
            Assert.Contains("--wrapper-architectures device", warning);
            Assert.Contains("--async-library", warning);
            // `all` needs a simulator slice this resolution lacks, so it is not offered as a remedy.
            Assert.DoesNotContain("or all", warning);
            Assert.DoesNotContain("architectures all", warning);
        }

        [Theory]
        [InlineData(true, null)]          // a wrapper will be compiled (now, or by the SDK's deferred pass)
        [InlineData(false, "FooBindings")] // no wrapper compiled here, but the caller names one
        public void DirectModeFallback_WrapperCompiledOrNamed_DoesNotWarn(bool wouldCompileWrapper, string? asyncLibrary)
        {
            Assert.Null(BindingsGenerator.DirectModeFallbackWarning(wouldCompileWrapper, asyncLibrary));
        }
    }

    /// <summary>
    /// Tests that BinaryDependencyAnalyzer.Analyze threads platformInfo to resolver calls.
    /// </summary>
    public class BinaryDependencyAnalyzerPlatformTests
    {
        private static readonly ILogger Logger = NullLoggerFactory.Instance.CreateLogger("test");

        [Fact]
        public void Analyze_AcceptsPlatformInfo_WithoutError()
        {
            // Verifies the method signature accepts platformInfo and doesn't throw
            // when no dependencies are detected (empty otool output).
            var runner = new MockCommandRunner();
            runner.SetResponse("-L", 0, "/path/to/lib:\n");

            var result = BinaryDependencyAnalyzer.Analyze(
                "/tmp/test.dylib", "/tmp/Test.xcframework", "Test",
                XCFrameworkPlatformTarget.Device, "simulator", Logger, runner,
                platformInfo: PlatformInfoFactory.Create(ApplePlatform.macOS));

            Assert.NotNull(result);
            Assert.Empty(result!.ResolvedDependencies);
            Assert.Empty(result.UnresolvedDependencies);
        }

        [Fact]
        public void Analyze_NullPlatformInfo_DefaultsToiOS()
        {
            // Backward compat: null platformInfo should not throw
            var runner = new MockCommandRunner();
            runner.SetResponse("-L", 0, "/path/to/lib:\n");

            var result = BinaryDependencyAnalyzer.Analyze(
                "/tmp/test.dylib", "/tmp/Test.xcframework", "Test",
                XCFrameworkPlatformTarget.Simulator, "simulator", Logger, runner);

            Assert.NotNull(result);
        }
    }

    /// <summary>
    /// Tests that SymbolGraphExtractor uses resolution.SelectedArchitecture for the target triple.
    /// </summary>
    public class SymbolGraphExtractorPlatformTests
    {
        private static readonly ILogger Logger = NullLoggerFactory.Instance.CreateLogger("test");

        [Fact]
        public void Extract_UsesSelectedArchitecture_InTargetTriple()
        {
            // When the resolved architecture differs from the SliceVariant default (arm64),
            // the target triple should use the resolved architecture.
            var runner = new MockCommandRunner();
            runner.SetResponse("--show-sdk-path", 0, "/path/to/sdk");
            // ResolveDeploymentTarget uses otool -l and falls back to default "15.0"
            runner.SetResponse("otool", 0, "");
            runner.SetResponse("swift-symbolgraph-extract", 0, "");

            var resolution = new XCFrameworkResolution
            {
                AbiJsonPath = "/tmp/abi.json",
                DylibPath = "/tmp/test.dylib",
                TbdPath = "/tmp/test.tbd",
                ModuleName = "Test",
                XCFrameworkPath = "/tmp/Test.xcframework",
                FrameworkSearchPath = "/tmp/fw",
                LibraryIdentifier = "ios-arm64_x86_64-simulator",
                IsSimulatorSlice = true,
                SelectedArchitecture = "x86_64",
                SupportedArchitectures = new[] { "arm64", "x86_64" }
            };

            var pi = PlatformInfoFactory.Create(ApplePlatform.iOS);
            // Extract will return null (no .symbols.json files created), but the important
            // thing is the xcrun arguments contain x86_64 in the target triple.
            SymbolGraphExtractor.Extract(resolution, "/tmp/out", Logger, runner, pi);

            var xcrunCalls = runner.Invocations
                .Where(i => i.Arguments.Contains("swift-symbolgraph-extract"))
                .ToList();
            Assert.NotEmpty(xcrunCalls);
            Assert.Contains("x86_64-apple-ios", xcrunCalls[0].Arguments);
        }

        [Fact]
        public void Extract_DefaultArchitecture_UsesArm64()
        {
            var runner = new MockCommandRunner();
            runner.SetResponse("--show-sdk-path", 0, "/path/to/sdk");
            runner.SetResponse("otool", 0, "");
            runner.SetResponse("swift-symbolgraph-extract", 0, "");

            var resolution = new XCFrameworkResolution
            {
                AbiJsonPath = "/tmp/abi.json",
                DylibPath = "/tmp/test.dylib",
                TbdPath = "/tmp/test.tbd",
                ModuleName = "Test",
                XCFrameworkPath = "/tmp/Test.xcframework",
                FrameworkSearchPath = "/tmp/fw",
                LibraryIdentifier = "ios-arm64-simulator",
                IsSimulatorSlice = true,
                SelectedArchitecture = "arm64",
                SupportedArchitectures = new[] { "arm64" }
            };

            var pi = PlatformInfoFactory.Create(ApplePlatform.iOS);
            SymbolGraphExtractor.Extract(resolution, "/tmp/out", Logger, runner, pi);

            var xcrunCalls = runner.Invocations
                .Where(i => i.Arguments.Contains("swift-symbolgraph-extract"))
                .ToList();
            Assert.NotEmpty(xcrunCalls);
            Assert.Contains("arm64-apple-ios", xcrunCalls[0].Arguments);
        }

        [Fact]
        public void Extract_macOS_UsesCorrectSdkAndTriple()
        {
            var runner = new MockCommandRunner();
            runner.SetResponse("--show-sdk-path", 0, "/path/to/macos-sdk");
            runner.SetResponse("otool", 0, "");
            runner.SetResponse("swift-symbolgraph-extract", 0, "");

            var resolution = new XCFrameworkResolution
            {
                AbiJsonPath = "/tmp/abi.json",
                DylibPath = "/tmp/test.dylib",
                TbdPath = "/tmp/test.tbd",
                ModuleName = "Test",
                XCFrameworkPath = "/tmp/Test.xcframework",
                FrameworkSearchPath = "/tmp/fw",
                LibraryIdentifier = "macos-arm64",
                IsSimulatorSlice = false,
                SelectedArchitecture = "arm64",
                SupportedArchitectures = new[] { "arm64" }
            };

            var pi = PlatformInfoFactory.Create(ApplePlatform.macOS);
            SymbolGraphExtractor.Extract(resolution, "/tmp/out", Logger, runner, pi);

            // Should use macosx SDK
            var sdkCalls = runner.Invocations
                .Where(i => i.Arguments.Contains("--show-sdk-path"))
                .ToList();
            Assert.NotEmpty(sdkCalls);
            Assert.Contains("macosx", sdkCalls[0].Arguments);

            // Should use macos triple
            var extractCalls = runner.Invocations
                .Where(i => i.Arguments.Contains("swift-symbolgraph-extract"))
                .ToList();
            Assert.NotEmpty(extractCalls);
            Assert.Contains("arm64-apple-macos", extractCalls[0].Arguments);
        }
    }

    public class FrameworkDependencyInfoPlatformTests
    {
        [Theory]
        [InlineData(ApplePlatform.iOS, "ImagePipeline.Swift.iOS")]
        [InlineData(ApplePlatform.macOS, "ImagePipeline.Swift.macOS")]
        [InlineData(ApplePlatform.tvOS, "ImagePipeline.Swift.tvOS")]
        [InlineData(ApplePlatform.MacCatalyst, "ImagePipeline.Swift.MacCatalyst")]
        public void GetEffectivePackageId_PlatformAware(ApplePlatform platform, string expected)
        {
            var pi = PlatformInfoFactory.Create(platform);
            var dep = new FrameworkDependencyInfo
            {
                XCFrameworkPath = "/tmp/ImagePipeline.xcframework",
                ModuleName = "ImagePipeline",
            };

            Assert.Equal(expected, dep.GetEffectivePackageId(pi));
        }

        [Fact]
        public void EffectivePackageId_Property_DefaultsToiOS()
        {
            var dep = new FrameworkDependencyInfo
            {
                XCFrameworkPath = "/tmp/ImagePipeline.xcframework",
                ModuleName = "ImagePipeline",
            };

            Assert.Equal("ImagePipeline.Swift.iOS", dep.EffectivePackageId);
        }

        [Fact]
        public void GetEffectivePackageId_ExplicitOverride_IgnoresPlatform()
        {
            var pi = PlatformInfoFactory.Create(ApplePlatform.macOS);
            var dep = new FrameworkDependencyInfo
            {
                XCFrameworkPath = "/tmp/ImagePipeline.xcframework",
                ModuleName = "ImagePipeline",
                PackageId = "MyCustom.PackageId",
            };

            Assert.Equal("MyCustom.PackageId", dep.GetEffectivePackageId(pi));
        }
    }
}
