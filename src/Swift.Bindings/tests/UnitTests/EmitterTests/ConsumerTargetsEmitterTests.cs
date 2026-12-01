// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests
{
    #region A2. Copy Declaration Tests

    /// <summary>
    /// The copy declaration the generator writes beside the consumer targets: one package copy keyed
    /// by the full pack TFM, whose lib/ and native/ directories are that copy's own.
    /// </summary>
    public class ConsumerTargetsCopyDeclarationTests
    {
        [Theory]
        [InlineData(ApplePlatform.iOS)]
        [InlineData(ApplePlatform.macOS)]
        [InlineData(ApplePlatform.MacCatalyst)]
        [InlineData(ApplePlatform.tvOS)]
        public void Emit_WritesTheCopyDeclaration_KeyedByThePackTfm(ApplePlatform platform)
        {
            var pi = PlatformInfoFactory.Create(platform);
            var dir = ConsumerTargetsTestHelper.CreateTempDir();
            try
            {
                ConsumerTargetsEmitter.Emit(new ConsumerTargetsEmitterOptions
                {
                    OutputDirectory = dir,
                    ModuleName = "Kit",
                    PackageId = "Acme.Kit",
                    EffectiveMinimumOSVersion = "15.0",
                    HasWrapperXCFramework = true,
                    PlatformInfo = pi,
                }, NullLogger.Instance);

                var props = XDocument.Load(Path.Combine(dir, "Acme.Kit.props"));
                var copy = Assert.Single(props.Descendants("SwiftBindingPackageCopy"));
                Assert.Equal("Acme.Kit", copy.Attribute("Include")?.Value);
                Assert.Equal(pi.PackTfm, copy.Element("CopyTfm")?.Value);
                Assert.Equal($"$(MSBuildThisFileDirectory)../../lib/{pi.PackTfm}/", copy.Element("LibDirectory")?.Value);
                Assert.Equal($"$(MSBuildThisFileDirectory)../../native/{pi.PackTfm}/", copy.Element("NativeDirectory")?.Value);
                Assert.Equal("$(MSBuildThisFileDirectory)Acme.Kit.targets", copy.Element("TargetsFile")?.Value);

                // Every native the targets name is under this copy's native/<tfm>/.
                var targets = File.ReadAllText(Path.Combine(dir, "Acme.Kit.targets"));
                Assert.Empty(SwiftBindings.Tasks.PackageCopyRules.CheckTargetsReferences(pi.PackTfm, targets));
            }
            finally { Directory.Delete(dir, true); }
        }
    }

    #endregion

    #region B. Target Structure Tests

    public class ConsumerTargetsStructureTests
    {
        [Fact]
        public void Emit_SourceOnlyTargets_InjectOnceRegisterTheFrameworkAndCheckMinimumVersion()
        {
            var dir = CreateTempDir();
            try
            {
                var content = EmitAndRead(dir, "ImagePipeline", "ImagePipeline.Swift.iOS", "15.0", hasWrapper: false);
                Assert.Contains("_SwiftBinding_ImagePipeline_Injected", content);
                Assert.Contains("Condition=\"'$(_SwiftBinding_ImagePipeline_Injected)' != 'true'\"", content);
                Assert.Contains("<SwiftBindingFramework Include=\"ImagePipeline\">", content);
                Assert.Contains("<SourcePackage>ImagePipeline.Swift.iOS</SourcePackage>", content);
                Assert.Contains("SWIFTBIND011", content);
                Assert.Contains("System.Version", content);
                Assert.Contains("BeforeTargets=\"ResolveNativeReferences\"", content);
                Assert.Contains("BeforeTargets=\"Build\"", content);
                // Must use CompareTo(...) < 0 (numeric), NOT < between Version objects (lexicographic)
                Assert.Contains(".CompareTo(", content);
                Assert.Contains("&lt; 0", content);
                Assert.Contains("$([System.Version]::Parse('$(SupportedOSPlatformVersion)').CompareTo(", content);
                Assert.Contains("$([System.Version]::Parse('15.0')", content);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void Emit_PlatformVersionWarning_UsesEffectiveMinOS()
        {
            var dir = CreateTempDir();
            try
            {
                var content = EmitAndRead(dir, "DocScan", "DocScan.Swift.iOS", "16.0", hasWrapper: false);
                Assert.Contains("16.0", content);
                Assert.Contains("requires iOS 16.0+", content);
                Assert.Contains("DocScan.xcframework", content);
            }
            finally { Directory.Delete(dir, true); }
        }

        /// <summary>
        /// Validates that the Version.CompareTo logic the emitted condition relies on
        /// produces correct results for edge-case version pairs. This catches the
        /// lexicographic-vs-numeric ordering bug (e.g., "15.10" vs "15.2").
        /// </summary>
        [Theory]
        [InlineData("13.0", "15.0", true)]   // below minimum → should warn
        [InlineData("15.0", "15.0", false)]   // exactly at minimum → no warn
        [InlineData("16.0", "15.0", false)]   // above minimum → no warn
        [InlineData("15.2", "15.10", true)]   // 15.2 < 15.10 numerically → should warn
        [InlineData("15.10", "15.2", false)]  // 15.10 > 15.2 numerically → no warn
        [InlineData("14.99", "15.0", true)]   // just below → should warn
        [InlineData("15.0", "16.4", true)]    // below higher minimum → should warn
        [InlineData("18.0", "16.4", false)]   // well above → no warn
        public void VersionCompareTo_ProducesCorrectOrdering(
            string consumerVersion, string minimumVersion, bool shouldWarn)
        {
            // This mirrors the MSBuild condition:
            // Version.Parse(consumer).CompareTo(Version.Parse(minimum)) < 0
            var consumer = Version.Parse(consumerVersion);
            var minimum = Version.Parse(minimumVersion);
            var wouldWarn = consumer.CompareTo(minimum) < 0;

            Assert.Equal(shouldWarn, wouldWarn);
        }

        private static string CreateTempDir() => ConsumerTargetsTestHelper.CreateTempDir();
        private static string EmitAndRead(string dir, string module, string packageId, string minOS, bool hasWrapper)
            => ConsumerTargetsTestHelper.EmitAndRead(dir, module, packageId, minOS, hasWrapper);
    }

    #endregion

    #region C. Module Name Sanitization Tests

    public class ConsumerTargetsSanitizationTests
    {
        [Fact]
        public void SanitizeModuleName_DotsReplacedWithUnderscores()
        {
            Assert.Equal("My_Module", ConsumerTargetsEmitter.SanitizeModuleName("My.Module"));
        }

        [Fact]
        public void SanitizeModuleName_HyphensReplacedWithUnderscores()
        {
            Assert.Equal("My_Module", ConsumerTargetsEmitter.SanitizeModuleName("My-Module"));
        }

        [Fact]
        public void SanitizeModuleName_SimpleNameUnchanged()
        {
            Assert.Equal("ImagePipeline", ConsumerTargetsEmitter.SanitizeModuleName("ImagePipeline"));
        }

        [Fact]
        public void Emit_SanitizedModuleName_InTargetNames()
        {
            var dir = CreateTempDir();
            try
            {
                var content = EmitAndRead(dir, "My.Module", "My.Module.Swift.iOS", "15.0", hasWrapper: false);
                Assert.Contains("_ResolveMy_ModuleNativeReferences", content);
                Assert.Contains("_ValidateMy_ModulePlatformVersion", content);
                Assert.Contains("_SwiftBinding_My_Module_Injected", content);
            }
            finally { Directory.Delete(dir, true); }
        }

        private static string CreateTempDir() => ConsumerTargetsTestHelper.CreateTempDir();
        private static string EmitAndRead(string dir, string module, string packageId, string minOS, bool hasWrapper)
            => ConsumerTargetsTestHelper.EmitAndRead(dir, module, packageId, minOS, hasWrapper);
    }

    #endregion

    #region C2. SwiftBindingsInteropMode Tests

    public class ConsumerTargetsInteropModeTests
    {
        [Fact]
        public void Emit_InteropMode_AutoSelectsByAotAndKeepsUncallableAndMissingSymbolDiagnostics()
        {
            var dir = CreateTempDir();
            try
            {
                var content = EmitAndRead(dir, "ImagePipeline", "ImagePipeline.Swift.iOS", "15.0", hasWrapper: false);
                Assert.Contains("SwiftBindingsInteropMode", content);
                Assert.Contains("Auto", content);
                Assert.Contains("$(PublishAot)", content);
                Assert.Contains("'true'", content);
                Assert.Contains("SB0001", content);
                Assert.Contains("<NoWarn>$(NoWarn);SB0001</NoWarn>", content);
                // SB0009 marks a member whose body is a throw — it has no sound call route on ANY
                // runtime, so the reasoning that lets the NativeAOT-oriented mode suppress the
                // direct-CallConvSwift caution does not reach it. Suppressing it would remove the only
                // compile-time notice a consumer gets before calling something that cannot work.
                var suppressions = content
                    .Split('\n')
                    .Where(l => l.Contains("<NoWarn>", StringComparison.Ordinal))
                    .ToList();
                Assert.NotEmpty(suppressions);
                Assert.DoesNotContain(suppressions, l => l.Contains("SB0009", StringComparison.Ordinal));
                // SB0002 (missing symbol) should never be suppressed — always relevant regardless of runtime
                Assert.DoesNotContain("SB0002", content);
                Assert.Contains("'$(SwiftBindingsInteropMode)' == 'Direct'", content);
                // Second PropertyGroup: when still Auto (PublishAot != true), resolves to Safe
                Assert.Contains("'$(SwiftBindingsInteropMode)' == 'Auto'", content);
                Assert.Contains(">Safe<", content);
            }
            finally { Directory.Delete(dir, true); }
        }

        private static string CreateTempDir() => ConsumerTargetsTestHelper.CreateTempDir();
        private static string EmitAndRead(string dir, string module, string packageId, string minOS, bool hasWrapper)
            => ConsumerTargetsTestHelper.EmitAndRead(dir, module, packageId, minOS, hasWrapper);
    }

    #endregion

    #region D. NativeReference Exists() Guard Tests

    public class ConsumerTargetsExistsGuardTests
    {
        [Fact]
        public void Emit_NativeRefPaths_UseRelativeFromBuildTransitive()
        {
            var dir = CreateTempDir();
            try
            {
                var content = EmitAndRead(dir, "TestLib", "TestLib.Swift.iOS", "15.0", hasWrapper: true);
                Assert.Contains("../../native/net10.0-ios26.0/TestLib.xcframework", content);
                Assert.Contains("../../native/net10.0-ios26.0/TestLibSwiftBindings.xcframework", content);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void Emit_WrapperNativeRef_ContainsSwiftBindingsSuffix()
        {
            var dir = CreateTempDir();
            try
            {
                var content = EmitAndRead(dir, "VectorAnimation", "VectorAnimation.Swift.iOS", "15.0", hasWrapper: true);
                Assert.Contains("VectorAnimationSwiftBindings.xcframework", content);
            }
            finally { Directory.Delete(dir, true); }
        }

        private static string CreateTempDir() => ConsumerTargetsTestHelper.CreateTempDir();
        private static string EmitAndRead(string dir, string module, string packageId, string minOS, bool hasWrapper)
            => ConsumerTargetsTestHelper.EmitAndRead(dir, module, packageId, minOS, hasWrapper);
    }

    #endregion

    #region E. SwiftModuleDatabase Tests

    public class ConsumerTargetsModuleDatabaseTests
    {
        [Fact]
        public void Emit_SwiftModuleDatabase_RegistersExistingDatabaseWithModuleAndPackageIdentity()
        {
            var dir = CreateTempDir();
            try
            {
                var content = EmitAndRead(dir, "ImagePipeline", "ImagePipeline.Swift.iOS", "15.0", hasWrapper: false);
                Assert.Contains("<SwiftModuleDatabase Include=", content);
                Assert.Contains("<ModuleName>ImagePipeline</ModuleName>", content);
                Assert.Contains("<SourcePackage>ImagePipeline.Swift.iOS</SourcePackage>", content);
                Assert.Contains("Condition=\"Exists('$(MSBuildThisFileDirectory)ImagePipelineDatabase.xml')\"", content);
                Assert.Contains("ImagePipelineDatabase.xml", content);
            }
            finally { Directory.Delete(dir, true); }
        }

        private static string CreateTempDir() => ConsumerTargetsTestHelper.CreateTempDir();
        private static string EmitAndRead(string dir, string module, string packageId, string minOS, bool hasWrapper)
            => ConsumerTargetsTestHelper.EmitAndRead(dir, module, packageId, minOS, hasWrapper);
    }

    #endregion

    #region G. MacCatalyst-x64 Mono Interpreter Auto-Workaround (upstream-issue-04)

    public class ConsumerTargetsMacCatalystX64WorkaroundTests
    {
        [Fact]
        public void Emit_MacCatalystX64Workaround_DefaultsAndAnnouncesOnceAcrossImports()
        {
            const string packageId = "ImagePipeline.Swift.MacCatalyst";
            var dir = ConsumerTargetsTestHelper.CreateTempDir();
            try
            {
                ConsumerTargetsTestHelper.EmitTargets(dir, "ImagePipeline", packageId, "15.0", hasWrapper: true);
                var packed = XDocument.Load(Path.Combine(dir, packageId + ".targets"));
                var local = XDocument.Load(Path.Combine(dir, packageId + ".ProjectReference.targets"));
                var other = XDocument.Parse(ConsumerTargetsTestHelper.EmitAndRead(
                    dir, "VectorAnimation", "VectorAnimation.Swift.MacCatalyst", "15.0", hasWrapper: true));

                const string targetName = "_SwiftBindingsAnnounceMacCatalystX64Workaround";
                const string guardName = "_SwiftBindingsMacCatalystX64WorkaroundAnnounced";
                foreach (var document in new[] { packed, local, other })
                {
                    var properties = Assert.Single(document.Root!.Elements("PropertyGroup"),
                        group => group.Element("MtouchInterpreter") != null);
                    var propertyCondition = (string)properties.Attribute("Condition")!;
                    Assert.Contains("'$(RuntimeIdentifier)' == 'maccatalyst-x64'", propertyCondition);
                    Assert.Contains("'$(SwiftBindingsMacCatalystX64UseJit)' != 'true'", propertyCondition);
                    var mtouch = Assert.Single(properties.Elements("MtouchInterpreter"));
                    var useInterpreter = Assert.Single(properties.Elements("UseInterpreter"));
                    Assert.Equal("all", mtouch.Value);
                    Assert.Equal("'$(MtouchInterpreter)' == ''", (string?)mtouch.Attribute("Condition"));
                    Assert.Equal("true", useInterpreter.Value);
                    Assert.Equal("'$(UseInterpreter)' == ''", (string?)useInterpreter.Attribute("Condition"));

                    var target = Assert.Single(document.Root.Elements("Target"),
                        candidate => (string?)candidate.Attribute("Name") == targetName);
                    Assert.Contains($"'$({guardName})' != 'true'", (string)target.Attribute("Condition")!);
                    Assert.Equal("true", Assert.Single(target.Descendants(guardName)).Value);
                    var message = Assert.Single(target.Elements("Message"));
                    Assert.Equal("high", (string?)message.Attribute("Importance"));
                    var text = (string)message.Attribute("Text")!;
                    Assert.Contains("upstream-issue-04", text);
                    Assert.Contains("defaults MtouchInterpreter and UseInterpreter", text);
                    Assert.DoesNotContain("forcing Mono interpreter", text);
                    Assert.Contains("$(MtouchInterpreter)", text);
                    Assert.Contains("$(UseInterpreter)", text);
                    Assert.Contains("https://github.com/justinwojo/swift-dotnet-bindings/wiki/Known-Limitations", text);
                }
            }
            finally { Directory.Delete(dir, true); }
        }

        // A universal Mac Catalyst app builds each RID separately and merges the bundles, and the
        // merge refuses any non-binary file that differs between slices. The platform gives a JIT
        // build DynamicCodeSupport=false, and that lands in the bundle's runtime configuration; turning
        // the interpreter on for x64 alone used to drop it from the x64 slice only, so every universal
        // app consuming a binding failed to merge. The x64 slice must evaluate to what arm64 gets.
        [Theory]
        // No consumer preset: the workaround turns the interpreter on and keeps the JIT build's value.
        [InlineData("", "false", "all", "true")]
        // The consumer chose the interpreter for every slice: the platform leaves the value unset on
        // every slice, so the workaround must too.
        [InlineData("<MtouchInterpreter>all</MtouchInterpreter>", "", "all", "true")]
        [InlineData("<UseInterpreter>true</UseInterpreter>", "", "all", "true")]
        // A consumer's own value always wins.
        [InlineData("<DynamicCodeSupport>true</DynamicCodeSupport>", "true", "all", "true")]
        public void Emit_MacCatalystX64Workaround_KeepsJitDynamicCodeSupport(
            string consumerProperties, string dynamicCode, string mtouchInterpreter, string useInterpreter)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var dir = ConsumerTargetsTestHelper.CreateTempDir();
            try
            {
                ConsumerTargetsTestHelper.EmitTargets(
                    dir, "ImagePipeline", "ImagePipeline.Swift.MacCatalyst", "15.0", hasWrapper: true);
                foreach (var targets in new[] { "ImagePipeline.Swift.MacCatalyst.targets", "ImagePipeline.Swift.MacCatalyst.ProjectReference.targets" })
                {
                    var values = EvaluateConsumer(dir, targets, "net10.0-maccatalyst", "maccatalyst-x64", consumerProperties);
                    Assert.Equal(dynamicCode, values["DynamicCodeSupport"]);
                    Assert.Equal(mtouchInterpreter, values["MtouchInterpreter"]);
                    Assert.Equal(useInterpreter, values["UseInterpreter"]);
                }
            }
            finally { Directory.Delete(dir, true); }
        }

        // The arm64 slice, and an x64 slice that opted back into the JIT, are left to the platform.
        [Theory]
        [InlineData("maccatalyst-arm64", "")]
        [InlineData("maccatalyst-x64", "<SwiftBindingsMacCatalystX64UseJit>true</SwiftBindingsMacCatalystX64UseJit>")]
        public void Emit_MacCatalystX64Workaround_LeavesOtherSlicesToThePlatform(string rid, string consumerProperties)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var dir = ConsumerTargetsTestHelper.CreateTempDir();
            try
            {
                ConsumerTargetsTestHelper.EmitTargets(
                    dir, "ImagePipeline", "ImagePipeline.Swift.MacCatalyst", "15.0", hasWrapper: true);
                var values = EvaluateConsumer(dir, "ImagePipeline.Swift.MacCatalyst.targets", "net10.0-maccatalyst", rid, consumerProperties);
                Assert.Equal("", values["DynamicCodeSupport"]);
                Assert.Equal("", values["MtouchInterpreter"]);
                Assert.Equal("", values["UseInterpreter"]);
            }
            finally { Directory.Delete(dir, true); }
        }

        // The SDK writes the packed {PackageId}.targets itself, from a heredoc in Sdk.targets; its
        // workaround properties must be the emitter's, so both consumption paths agree.
        [Fact]
        public void SdkTargetsPackedWorkaround_MatchesEmitter()
        {
            var sdkTargets = XDocument.Load(Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets"));
            var command = sdkTargets.Descendants()
                .Where(e => e.Name.LocalName == "Exec")
                .Select(e => (string?)e.Attribute("Command") ?? "")
                .Single(c => c.Contains("TARGETSEOF", StringComparison.Ordinal) && c.Contains("maccatalyst-x64", StringComparison.Ordinal));
            // The heredoc escapes MSBuild's `$(` from both MSBuild and the shell.
            var packed = Normalize(command.Replace("\\%24", "$").Replace("%24", "$"));

            var emitter = ConsumerTargetsEmitter.MacCatalystX64Workaround;
            var start = emitter.IndexOf("<PropertyGroup", StringComparison.Ordinal);
            var end = emitter.IndexOf("</PropertyGroup>", start, StringComparison.Ordinal) + "</PropertyGroup>".Length;
            var properties = Normalize(emitter[start..end]);

            Assert.Contains("DynamicCodeSupport", properties);
            Assert.Contains(properties, packed);
        }

        static string Normalize(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");

        // Evaluates `targets` the way a consumer project imports it, after the consumer's own
        // properties, and returns the properties the workaround governs.
        static Dictionary<string, string> EvaluateConsumer(string dir, string targets, string targetFramework, string rid, string consumerProperties)
        {
            var project = Path.Combine(dir, $"Consumer-{Guid.NewGuid():N}.proj");
            File.WriteAllText(project, $"""
                <Project>
                  <PropertyGroup>
                    <TargetFramework>{targetFramework}</TargetFramework>
                    <RuntimeIdentifier>{rid}</RuntimeIdentifier>
                    {consumerProperties}
                  </PropertyGroup>
                  <Import Project="{targets}" />
                </Project>
                """);
            string[] names = ["DynamicCodeSupport", "MtouchInterpreter", "UseInterpreter"];
            var (exitCode, stdOut, stdErr) = RunProcess("dotnet",
                $"msbuild \"{project}\" -nologo {string.Join(' ', names.Select(n => $"-getProperty:{n}"))}");
            Assert.True(exitCode == 0, $"msbuild evaluation failed.\nStdOut: {stdOut}\nStdErr: {stdErr}");
            using var json = System.Text.Json.JsonDocument.Parse(stdOut);
            var properties = json.RootElement.GetProperty("Properties");
            return names.ToDictionary(n => n, n => properties.GetProperty(n).GetString() ?? "");
        }

        static readonly Lazy<bool> MsbuildAvailable = new(() =>
        {
            try { return RunProcess("dotnet", "msbuild --version").ExitCode == 0; }
            catch { return false; }
        });

        static void SkipUnless(bool condition, string reason)
        {
            if (!condition)
                throw Xunit.Sdk.SkipException.ForSkip(reason);
        }

        static (int ExitCode, string StdOut, string StdErr) RunProcess(string fileName, string arguments)
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = System.Diagnostics.Process.Start(psi)!;
            var stdOutTask = process.StandardOutput.ReadToEndAsync();
            var stdErr = process.StandardError.ReadToEnd();
            process.WaitForExit(60_000);
            return (process.ExitCode, stdOutTask.Result, stdErr);
        }

        static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets")))
                dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("repository root not found above the test assembly");
        }
    }

    #endregion

    #region H. Static-Linkage Source Wrapper-Absent Fallback (Gap 2)

    /// <summary>
    /// When the source framework's native binary is a static <c>ar</c> archive, the wrapper
    /// force-loads it and becomes the sole carrier of its ObjC classes — so referencing the
    /// source xcframework while the wrapper is present would duplicate-register every class.
    /// But these consumer targets are frozen before the wrapper is compiled and evaluated later
    /// on the consumer's machine, so they must NOT bake a drop decision (a soft-failed/skipped
    /// wrapper compile would then leave no carrier at all). Instead the source is referenced as a
    /// wrapper-absent fallback (<c>!Exists(wrapper) AND Exists(source)</c>): inert while the
    /// wrapper is present, the sole carrier when it is not. Dynamic sources and a static source
    /// with no wrapper are referenced unconditionally (<c>Exists(source)</c>).
    /// </summary>
    public class ConsumerTargetsStaticLinkageTests
    {
        [Fact]
        public void Emit_NupkgTargets_StaticSource_ReferencesSourceAsWrapperAbsentFallback()
        {
            var dir = CreateTempDir();
            try
            {
                var content = EmitNupkg(dir, "ImagePipeline", "ImagePipeline.Swift.iOS", NativeLinkage.Static, hasWrapper: true);
                // Wrapper (force-load carrier) is referenced...
                Assert.Contains("native/net10.0-ios26.0/ImagePipelineSwiftBindings.xcframework", content);
                // ...and the source is kept, but only as a fallback gated on the wrapper's absence,
                // so it self-heals to the sole carrier if the wrapper compile soft-failed.
                Assert.Contains("native/net10.0-ios26.0/ImagePipeline.xcframework", content);
                Assert.Contains(
                    "!Exists('$(MSBuildThisFileDirectory)../../native/net10.0-ios26.0/ImagePipelineSwiftBindings.xcframework') "
                    + "AND Exists('$(MSBuildThisFileDirectory)../../native/net10.0-ios26.0/ImagePipeline.xcframework')",
                    content);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void Emit_NupkgTargets_DynamicSource_ReferencesSourceUnconditionally()
        {
            var dir = CreateTempDir();
            try
            {
                var content = EmitNupkg(dir, "ImagePipeline", "ImagePipeline.Swift.iOS", NativeLinkage.Dynamic, hasWrapper: true);
                // Dynamic source is always carried by the source xcframework — plain Exists, no
                // wrapper-absent fallback (the wrapper and source coexist).
                Assert.Contains(
                    "Condition=\"Exists('$(MSBuildThisFileDirectory)../../native/net10.0-ios26.0/ImagePipeline.xcframework')\"",
                    content);
                Assert.DoesNotContain("!Exists(", content);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void Emit_NupkgTargets_StaticSourceNoWrapper_ReferencesSoleCarrierUnconditionally()
        {
            var dir = CreateTempDir();
            try
            {
                // Static source but no wrapper to carry it: the source IS the sole carrier and
                // must be referenced unconditionally — dropping it would link no native at all.
                var content = EmitNupkg(dir, "ImagePipeline", "ImagePipeline.Swift.iOS", NativeLinkage.Static, hasWrapper: false);
                Assert.Contains(
                    "Condition=\"Exists('$(MSBuildThisFileDirectory)../../native/net10.0-ios26.0/ImagePipeline.xcframework')\"",
                    content);
                Assert.DoesNotContain("ImagePipelineSwiftBindings.xcframework", content);
                Assert.DoesNotContain("!Exists(", content);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void Emit_ProjectReferenceTargets_StaticSource_ReferencesSourceAsWrapperAbsentFallback()
        {
            var dir = CreateTempDir();
            try
            {
                var sourceXcfw = Path.Combine(dir, "ImagePipeline.xcframework");
                Directory.CreateDirectory(sourceXcfw);

                ConsumerTargetsEmitter.Emit(new ConsumerTargetsEmitterOptions
                {
                    OutputDirectory = dir,
                    ModuleName = "ImagePipeline",
                    PackageId = "ImagePipeline.Swift.iOS",
                    EffectiveMinimumOSVersion = "15.0",
                    HasWrapperXCFramework = true,
                    XcframeworkPath = sourceXcfw,
                    SourceNativeLinkage = NativeLinkage.Static,
                }, NullLogger.Instance);

                var prContent = File.ReadAllText(
                    Path.Combine(dir, "ImagePipeline.Swift.iOS.ProjectReference.targets"));
                // The local source archive always exists on disk here, so the !Exists(wrapper)
                // guard is what keeps it inert while the wrapper is present and active when not.
                Assert.Contains("ImagePipelineSwiftBindings.xcframework", prContent);
                Assert.Contains(
                    "!Exists('$(MSBuildThisFileDirectory)ImagePipelineSwiftBindings.xcframework') "
                    + "AND Exists('$(MSBuildThisFileDirectory)ImagePipeline.xcframework')",
                    prContent);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void Emit_ProjectReferenceTargets_DynamicSource_ReferencesSourceUnconditionally()
        {
            var dir = CreateTempDir();
            try
            {
                var sourceXcfw = Path.Combine(dir, "ImagePipeline.xcframework");
                Directory.CreateDirectory(sourceXcfw);

                ConsumerTargetsEmitter.Emit(new ConsumerTargetsEmitterOptions
                {
                    OutputDirectory = dir,
                    ModuleName = "ImagePipeline",
                    PackageId = "ImagePipeline.Swift.iOS",
                    EffectiveMinimumOSVersion = "15.0",
                    HasWrapperXCFramework = true,
                    XcframeworkPath = sourceXcfw,
                    SourceNativeLinkage = NativeLinkage.Dynamic,
                }, NullLogger.Instance);

                var prContent = File.ReadAllText(
                    Path.Combine(dir, "ImagePipeline.Swift.iOS.ProjectReference.targets"));
                Assert.Contains("ImagePipeline.xcframework\"", prContent);
                Assert.DoesNotContain("!Exists(", prContent);
            }
            finally { Directory.Delete(dir, true); }
        }

        private static string EmitNupkg(
            string dir, string module, string packageId, NativeLinkage linkage, bool hasWrapper)
        {
            ConsumerTargetsEmitter.Emit(new ConsumerTargetsEmitterOptions
            {
                OutputDirectory = dir,
                ModuleName = module,
                PackageId = packageId,
                EffectiveMinimumOSVersion = "15.0",
                HasWrapperXCFramework = hasWrapper,
                SourceNativeLinkage = linkage,
            }, NullLogger.Instance);
            return File.ReadAllText(Path.Combine(dir, $"{packageId}.targets"));
        }

        private static string CreateTempDir() => ConsumerTargetsTestHelper.CreateTempDir();
    }

    /// <summary>
    /// A mixed (ObjC+Swift) framework ships ONE xcframework as ONE NuGet package: the ObjC
    /// companion's managed assembly is embedded in the Swift binding's lib/, never packed as a
    /// separate package. The standalone Swift csproj references that companion with
    /// PrivateAssets="all" (to block both nuspec promotion and transitive compile-asset flow), so a
    /// local ProjectReference consumer's own C# can't see the ObjC types unless the
    /// .ProjectReference.targets injects an explicit assembly <c>&lt;Reference&gt;</c> to the
    /// companion's built output. These tests pin that injection on/off by
    /// <see cref="ConsumerTargetsEmitterOptions.ObjCCompanionProjectFileName"/>.
    /// </summary>
    public class ConsumerTargetsMixedCompanionTests
    {
        [Fact]
        public void Emit_ProjectReferenceTargets_MixedFramework_InjectsCompanionReference()
        {
            var dir = CreateTempDir();
            try
            {
                ConsumerTargetsEmitter.Emit(new ConsumerTargetsEmitterOptions
                {
                    OutputDirectory = dir,
                    ModuleName = "ImagePipeline",
                    PackageId = "ImagePipeline.Swift.iOS",
                    EffectiveMinimumOSVersion = "15.0",
                    HasWrapperXCFramework = true,
                    ObjCCompanionProjectFileName = "ImagePipeline.ObjC.iOS.csproj",
                }, NullLogger.Instance);

                var targets = XDocument.Load(
                    Path.Combine(dir, "ImagePipeline.Swift.iOS.ProjectReference.targets"));
                var resolve = Assert.Single(targets.Root!.Elements("Target"),
                    target => (string?)target.Attribute("Name") == "_ResolveLocalImagePipelineObjCCompanionReference");

                // Path c needs an explicit managed reference before ResolveAssemblyReferences.
                Assert.Equal("ResolveAssemblyReferences", (string?)resolve.Attribute("BeforeTargets"));
                var build = Assert.Single(resolve.Elements("MSBuild"));
                Assert.Equal("$(MSBuildThisFileDirectory)ImagePipeline.ObjC.iOS.csproj", (string?)build.Attribute("Projects"));
                Assert.Equal("GetTargetPath", (string?)build.Attribute("Targets"));
                // The managed-only companion is RID-agnostic, including for global properties.
                Assert.Equal("TargetFramework;RuntimeIdentifier", (string?)build.Attribute("RemoveProperties"));
                var reference = Assert.Single(resolve.Descendants("Reference"));
                Assert.Equal("@(_SwiftBindingImagePipelineObjCCompanionAssembly)", (string?)reference.Attribute("Include"));

                // An existing companion project must produce its assembly or fail closed.
                var error = Assert.Single(resolve.Elements("Error"));
                Assert.Equal("SWIFTBIND042", (string?)error.Attribute("Code"));
                Assert.Equal("'@(_SwiftBindingImagePipelineObjCCompanionAssembly)' == ''", (string?)error.Attribute("Condition"));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void Emit_ProjectReferenceTargets_PureSwift_OmitsCompanionReference()
        {
            var dir = CreateTempDir();
            try
            {
                // No companion: a pure-Swift binding has no ObjC companion to surface.
                ConsumerTargetsEmitter.Emit(new ConsumerTargetsEmitterOptions
                {
                    OutputDirectory = dir,
                    ModuleName = "ImagePipeline",
                    PackageId = "ImagePipeline.Swift.iOS",
                    EffectiveMinimumOSVersion = "15.0",
                    HasWrapperXCFramework = true,
                    ObjCCompanionProjectFileName = null,
                }, NullLogger.Instance);

                var prContent = File.ReadAllText(
                    Path.Combine(dir, "ImagePipeline.Swift.iOS.ProjectReference.targets"));

                Assert.DoesNotContain("ObjCCompanionReference", prContent);
                Assert.DoesNotContain("GetTargetPath", prContent);
                Assert.DoesNotContain("ObjCCompanionAssembly", prContent);
            }
            finally { Directory.Delete(dir, true); }
        }

        private static string CreateTempDir() => ConsumerTargetsTestHelper.CreateTempDir();
    }

    #endregion

    #region I. NativeAOT Trimmer-Descriptor Delivery (Defect J)

    /// <summary>
    /// Defect J: a binding package that emits an open-generic ISwiftObject ships
    /// <c>ILLink.Descriptors.xml</c>, but ILC does NOT auto-discover a descriptor embedded in
    /// a referenced assembly — it must be rooted explicitly on the consumer. So the consumer
    /// <c>.targets</c> (packed in buildTransitive/, imported by a downstream PackageReference)
    /// must root the loose descriptor packed beside it via BOTH <c>TrimmerRootDescriptor</c>
    /// (the IL-trimmer path) and <c>IlcArg --descriptor</c> (the NativeAOT/ILC path), gated on
    /// PublishAot and Exists() so non-AOT builds and descriptor-less bindings no-op. The
    /// .ProjectReference.targets (local path-c consumers) must do the same, but from INSIDE
    /// the deferred resolve target because the descriptor is generated late.
    /// </summary>
    public class ConsumerTargetsDescriptorDeliveryTests
    {
        [Fact]
        public void Emit_BothConsumptionPathsDeliverGatedNativeAotDescriptorRoots()
        {
            const string packageId = "ImagePipeline.Swift.iOS";
            const string descriptor = "$(MSBuildThisFileDirectory)ILLink.Descriptors.xml";
            const string guard = "'$(PublishAot)' == 'true' AND Exists('" + descriptor + "')";
            var dir = ConsumerTargetsTestHelper.CreateTempDir();
            try
            {
                ConsumerTargetsTestHelper.EmitTargets(dir, "ImagePipeline", packageId, "15.0", hasWrapper: true);
                var packed = XDocument.Load(Path.Combine(dir, packageId + ".targets"));
                var local = XDocument.Load(Path.Combine(dir, packageId + ".ProjectReference.targets"));

                var packageTrimmer = Assert.Single(packed.Descendants("TrimmerRootDescriptor"));
                var packageIlc = Assert.Single(packed.Descendants("IlcArg"));
                Assert.Same(packageTrimmer.Parent, packageIlc.Parent);
                Assert.Same(packed.Root, packageTrimmer.Parent!.Parent);
                Assert.Equal("ItemGroup", packageTrimmer.Parent.Name.LocalName);
                Assert.Equal(guard, (string?)packageTrimmer.Parent.Attribute("Condition"));
                Assert.Equal(descriptor, (string?)packageTrimmer.Attribute("Include"));
                Assert.Equal("--descriptor:" + descriptor, (string?)packageIlc.Attribute("Include"));

                // The local descriptor is written by the binding build. Its roots must run
                // inside the deferred target and carry independent condition checks.
                var resolve = Assert.Single(local.Root!.Elements("Target"),
                    target => (string?)target.Attribute("Name") == "_ResolveLocalImagePipelineNativeReferences");
                Assert.Equal("ResolveProjectReferences", (string?)resolve.Attribute("DependsOnTargets"));
                var localTrimmer = Assert.Single(local.Descendants("TrimmerRootDescriptor"));
                var localIlc = Assert.Single(local.Descendants("IlcArg"));
                Assert.Same(resolve, localTrimmer.Parent!.Parent);
                Assert.Same(resolve, localIlc.Parent!.Parent);
                Assert.Equal(descriptor, (string?)localTrimmer.Attribute("Include"));
                Assert.Equal("--descriptor:" + descriptor, (string?)localIlc.Attribute("Include"));
                Assert.Equal(guard, (string?)localTrimmer.Attribute("Condition"));
                Assert.Equal(guard, (string?)localIlc.Attribute("Condition"));
            }
            finally { Directory.Delete(dir, true); }
        }
    }

    #endregion

    #region H. Emitted-targets XML well-formedness (--in-comment guard)

    /// <summary>
    /// Both emitted consumer-targets files are imported by a downstream consumer's build,
    /// so any malformed XML in them breaks every consumer with MSB4024. The recurring hazard
    /// is a CLI-flag token (e.g. "--descriptor") written into an XML COMMENT: a "--" inside
    /// "&lt;!-- ... --&gt;" is illegal per the XML spec. XDocument.Parse throws on such a defect,
    /// so parsing the emitted output across the wrapper/bridge matrix locks the class out at the
    /// emitter unit layer — far earlier than the PackGate consumer build that would otherwise
    /// be the first to surface it.
    /// </summary>
    public class ConsumerTargetsWellFormednessTests
    {
        [Theory]
        [InlineData(false, false, "ImagePipeline")]
        [InlineData(true, false, "ImagePipeline")]
        [InlineData(false, true, "ImagePipeline")]
        [InlineData(true, true, "ImagePipeline")]
        [InlineData(true, true, "VectorAnimation")]
        public void EmittedTargets_DeclareTheExpectedNativeReferences(bool hasWrapper, bool hasBridge, string module)
        {
            var packageId = module + ".Swift.iOS";
            var dir = ConsumerTargetsTestHelper.CreateTempDir();
            try
            {
                ConsumerTargetsEmitter.Emit(new ConsumerTargetsEmitterOptions
                {
                    OutputDirectory = dir,
                    ModuleName = module,
                    PackageId = packageId,
                    EffectiveMinimumOSVersion = "15.0",
                    HasWrapperXCFramework = hasWrapper,
                    HasBridgeXCFramework = hasBridge,
                }, NullLogger.Instance);

                // Load both documents so every shape also guards against invalid XML comments.
                var packed = XDocument.Load(Path.Combine(dir, packageId + ".targets"));
                var local = XDocument.Load(Path.Combine(dir, packageId + ".ProjectReference.targets"));
                const string packedRoot = "$(MSBuildThisFileDirectory)../../native/net10.0-ios26.0/";
                const string localRoot = "$(MSBuildThisFileDirectory)";

                var source = Assert.Single(packed.Descendants("NativeReference"),
                    item => (string?)item.Attribute("Include") == packedRoot + module + ".xcframework");
                Assert.Equal("Framework", (string?)source.Element("Kind"));
                Assert.Equal($"Exists('{packedRoot}{module}.xcframework')", (string?)source.Attribute("Condition"));

                AssertNativeReference(packed, packedRoot + module + "SwiftBindings.xcframework", hasWrapper);
                AssertNativeReference(local, localRoot + module + "SwiftBindings.xcframework", hasWrapper);
                // SwiftUI's bridge cannot link on native macOS. The wrapper remains eligible.
                AssertNativeReference(packed, packedRoot + module + "Bridge.xcframework", hasBridge, bridge: true);
                AssertNativeReference(local, localRoot + module + "Bridge.xcframework", hasBridge, bridge: true);
            }
            finally { Directory.Delete(dir, true); }
        }

        private static void AssertNativeReference(XDocument targets, string path, bool expected, bool bridge = false)
        {
            var items = targets.Descendants("NativeReference")
                .Where(item => (string?)item.Attribute("Include") == path);
            if (!expected)
            {
                Assert.Empty(items);
                return;
            }

            var item = Assert.Single(items);
            var macOSExclusion = bridge ? " AND '$(TargetPlatformIdentifier)' != 'macos'" : "";
            Assert.Equal($"Exists('{path}'){macOSExclusion}", (string?)item.Attribute("Condition"));
        }

    }

    #endregion

    #region Test Helper

    internal static class ConsumerTargetsTestHelper
    {
        public static string CreateTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), $"cte_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static void EmitTargets(string dir, string module, string packageId, string minOS, bool hasWrapper)
        {
            ConsumerTargetsEmitter.Emit(new ConsumerTargetsEmitterOptions
            {
                OutputDirectory = dir,
                ModuleName = module,
                PackageId = packageId,
                EffectiveMinimumOSVersion = minOS,
                HasWrapperXCFramework = hasWrapper
            }, NullLogger.Instance);
        }

        public static string EmitAndRead(string dir, string module, string packageId, string minOS, bool hasWrapper)
        {
            EmitTargets(dir, module, packageId, minOS, hasWrapper);
            return File.ReadAllText(Path.Combine(dir, $"{packageId}.targets"));
        }
    }

    #endregion
}
