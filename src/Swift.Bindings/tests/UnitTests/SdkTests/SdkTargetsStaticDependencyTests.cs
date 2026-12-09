// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.IO;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests
{
    /// <summary>
    /// Who carries a dependency's native code into the app. A static dependency is linked into the
    /// binding's wrapper, so the binding's package carries it: it needs no owning package
    /// (SWIFTBIND040), the managed-reference guard must not steer the author into a second copy
    /// (SWIFTBIND081), a second copy from another reference is reported (SWIFTBIND147), and one found
    /// next to a non-SwiftBindings ProjectReference must be declared rather than silently left out of
    /// the wrapper link (SWIFTBIND146). A dynamic dependency is loaded from another package at runtime,
    /// so that package must be named and referenced. Each test drives the real Sdk.targets and the real
    /// generator's inspect-dependencies verb over real xcframework layouts.
    /// </summary>
    public sealed class SdkTargetsStaticDependencyTests : SdkTargetsBehaviorTestBase
    {
        private static readonly byte[] ArMagic = "!<arch>\n"u8.ToArray();

        private static byte[] Dylib()
        {
            var bytes = new byte[32];
            BitConverter.GetBytes(0xFEEDFACFu).CopyTo(bytes, 0);
            BitConverter.GetBytes(0x0100000Cu).CopyTo(bytes, 4);
            BitConverter.GetBytes(6u).CopyTo(bytes, 12);
            return bytes;
        }

        /// <summary>A library-type xcframework whose one slice is a static archive.</summary>
        private static string StaticLibraryXcframework(string directory, string name) =>
            Xcframework(directory, name, $"lib{name}.a", ArMagic);

        /// <summary>A framework-type xcframework whose one slice is a dynamic framework.</summary>
        private static string DynamicFrameworkXcframework(string directory, string name) =>
            Xcframework(directory, name, $"{name}.framework", Dylib());

        private static string Xcframework(string directory, string name, string libraryPath, byte[] binary)
        {
            var xcfw = Path.Combine(directory, name + ".xcframework");
            var slice = Path.Combine(xcfw, "ios-arm64");
            if (libraryPath.EndsWith(".framework", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(Path.Combine(slice, libraryPath));
                File.WriteAllBytes(Path.Combine(slice, libraryPath, name), binary);
            }
            else
            {
                Directory.CreateDirectory(slice);
                File.WriteAllBytes(Path.Combine(slice, libraryPath), binary);
            }
            File.WriteAllText(Path.Combine(xcfw, "Info.plist"), $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <plist version="1.0">
                <dict>
                    <key>AvailableLibraries</key>
                    <array>
                        <dict>
                            <key>LibraryIdentifier</key><string>ios-arm64</string>
                            <key>LibraryPath</key><string>{libraryPath}</string>
                            <key>SupportedArchitectures</key><array><string>arm64</string></array>
                            <key>SupportedPlatform</key><string>ios</string>
                        </dict>
                    </array>
                    <key>CFBundlePackageType</key><string>XFWK</string>
                    <key>XCFrameworkFormatVersion</key><string>1.0</string>
                </dict>
                </plist>
                """);
            return xcfw;
        }

        private static string SdkTargetsPath => Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.targets");

        private static void Isolate(string directory)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(directory, "Directory.Build.targets"), "<Project />");
        }

        /// <summary>
        /// Writes a project over the real Sdk.targets with the generation targets stubbed, runs
        /// <paramref name="target"/> (after <paramref name="dependsOn"/>), and returns the result.
        /// </summary>
        private (int ExitCode, string Output) RunProject(
            string directory, string itemsXml, string dependsOn, string propertiesXml = "", bool stubDiscovery = true)
        {
            var generatorDir = RealGeneratorDir.Value;
            SkipUnless(generatorDir != null, "built Swift.Bindings.dll not found");
            Isolate(directory);
            var discoveryStub = stubDiscovery ? """<Target Name="_DiscoverSwiftFrameworks" />""" : "";
            File.WriteAllText(Path.Combine(directory, "Test.csproj"), $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                {propertiesXml}
                  </PropertyGroup>
                  <ItemGroup>
                {itemsXml}
                  </ItemGroup>
                  <Import Project="{SdkTargetsPath}" />
                  <PropertyGroup>
                    <BuildingProject>true</BuildingProject>
                    <_SwiftBindingGeneratorDir>{generatorDir}</_SwiftBindingGeneratorDir>
                  </PropertyGroup>
                  <Target Name="_ComputeSwiftFingerprint" />
                  {discoveryStub}
                  <Target Name="_ValidateSwiftPackageItems" />
                  <Target Name="_GenerateSwiftBindings" />
                  <Target Name="TestRun" DependsOnTargets="{dependsOn}">
                    <Message Importance="High" Text="LINKED_AUTO=@(_SwiftForeignLinkedAutoDependency->'%(Filename)')" />
                    <Message Importance="High" Text="TEST_RAN" />
                  </Target>
                </Project>
                """);
            var result = RunDotnet($"msbuild \"{Path.Combine(directory, "Test.csproj")}\" -t:TestRun -nologo -v:n");
            return (result.ExitCode, result.StdOut + "\n" + result.StdErr);
        }

        // ── SWIFTBIND040: pack-time owning-package metadata ──

        [Fact]
        public void Pack_StaticDependencyWithoutPackageMetadata_NeedsNoOwningPackage()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var deps = Path.Combine(_tempDir, "deps");
            var registry = StaticLibraryXcframework(deps, "Registry");

            var (exitCode, output) = RunProject(Path.Combine(_tempDir, "Binding"),
                $"""    <SwiftFrameworkDependency Include="{registry}" ForceLoad="true" />""",
                "_ValidateSwiftDependencyMetadata",
                "    <IsPackable>true</IsPackable>");

            Assert.True(exitCode == 0, $"A static dependency must pack without PackageId/PackageVersion.\n{output}");
            Assert.DoesNotContain("SWIFTBIND040", output);
            Assert.Contains("TEST_RAN", output);
        }

        [Fact]
        public void Pack_DynamicDependencyWithoutPackageMetadata_FailsWithSwiftBind040NamingTheShippingPackage()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var deps = Path.Combine(_tempDir, "deps");
            var dynKit = DynamicFrameworkXcframework(deps, "DynKit");

            var (exitCode, output) = RunProject(Path.Combine(_tempDir, "Binding"),
                $"""    <SwiftFrameworkDependency Include="{dynKit}" />""",
                "_ValidateSwiftDependencyMetadata",
                "    <IsPackable>true</IsPackable>");

            Assert.True(exitCode != 0, $"Expected SWIFTBIND040.\n{output}");
            Assert.Contains("SWIFTBIND040", output);
            Assert.Contains("dynamic library", output);
            Assert.Contains("does not ship it", output);
        }

        // ── SWIFTBIND081: the managed-reference guard ──

        [Fact]
        public void ManagedReferenceGuard_StaticDependency_LeadsWithNativeOnlyAndInventsNoProjectPath()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var deps = Path.Combine(_tempDir, "deps");
            var common = StaticLibraryXcframework(deps, "MediaPipeTasksCommon");

            var (exitCode, output) = RunProject(Path.Combine(_tempDir, "Binding"),
                $"""    <SwiftFrameworkDependency Include="{common}" PackageId="MediaPipeTasksCommon.iOS" PackageVersion="1.2.3" />""",
                "_AssertSwiftFrameworkDependencyManagedReference");

            Assert.True(exitCode != 0, $"Expected SWIFTBIND081.\n{output}");
            Assert.Contains("SWIFTBIND081", output);
            Assert.Contains("static library", output);
            Assert.DoesNotContain("dynamic library", output);
            Assert.Contains("NativeOnly", output);
            Assert.Contains("SWIFTBIND147", output);
            // The old text invented "../{id}/{id}.Swift.<platform>.csproj", a project that never exists
            // for a package not built by this SDK.
            Assert.DoesNotContain(".Swift.&lt;platform&gt;", output);
            Assert.DoesNotContain("MediaPipeTasksCommon.iOS.Swift.", output);
            Assert.Contains("path to the project that packs MediaPipeTasksCommon.iOS", output);
        }

        [Fact]
        public void ManagedReferenceGuard_DynamicDependency_LeadsWithTheReference()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var deps = Path.Combine(_tempDir, "deps");
            var dynKit = DynamicFrameworkXcframework(deps, "DynKit");

            var (exitCode, output) = RunProject(Path.Combine(_tempDir, "Binding"),
                $"""    <SwiftFrameworkDependency Include="{dynKit}" PackageId="DynKit.Bindings" PackageVersion="2.0.0" />""",
                "_AssertSwiftFrameworkDependencyManagedReference");

            Assert.True(exitCode != 0, $"Expected SWIFTBIND081.\n{output}");
            Assert.Contains("SWIFTBIND081", output);
            Assert.Contains("dynamic library", output);
            Assert.Contains("<PackageReference Include=\"DynKit.Bindings\"", output.Replace("&lt;", "<").Replace("&quot;", "\""));
            Assert.DoesNotContain("static library", output);
        }

        /// <summary>
        /// The issue #51 shape: the referenced project's file name (MediaPipeTasksCommon.csproj) is not its
        /// PackageId (MediaPipeTasksCommon.iOS). NuGet pack names the reference by the PackageId recorded
        /// in the restore assets file, and the guard must read it from there.
        /// </summary>
        [Fact]
        public void ManagedReferenceGuard_ProjectReferenceWhosePackageIdDiffersFromItsFileName_IsAReference()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var deps = Path.Combine(_tempDir, "deps");
            var common = DynamicFrameworkXcframework(deps, "MediaPipeTasksCommon");
            var commonProject = Path.Combine(_tempDir, "Common", "MediaPipeTasksCommon.csproj");
            Isolate(Path.GetDirectoryName(commonProject)!);
            File.WriteAllText(commonProject, "<Project><Target Name=\"Build\" /></Project>");
            var bindingDir = Path.Combine(_tempDir, "Binding");
            Directory.CreateDirectory(Path.Combine(bindingDir, "obj"));
            var assets = Path.Combine(bindingDir, "obj", "test.assets.json");
            File.WriteAllText(assets, $$"""
                {
                  "version": 3,
                  "libraries": {
                    "MediaPipeTasksCommon.iOS/1.2.3": {
                      "type": "project",
                      "path": "../Common/MediaPipeTasksCommon.csproj",
                      "msbuildProject": "../Common/MediaPipeTasksCommon.csproj"
                    }
                  },
                  "project": { "restore": { "projectPath": "{{Path.Combine(bindingDir, "Test.csproj")}}" } }
                }
                """);
            var items = $"""
                    <SwiftFrameworkDependency Include="{common}" PackageId="MediaPipeTasksCommon.iOS" PackageVersion="1.2.3" />
                    <ProjectReference Include="../Common/MediaPipeTasksCommon.csproj" />
                """;

            var (exitCode, output) = RunProject(bindingDir, items,
                "_AssertSwiftFrameworkDependencyManagedReference",
                $"    <ProjectAssetsFile>{assets}</ProjectAssetsFile>");
            Assert.True(exitCode == 0, $"The assets file names the project MediaPipeTasksCommon.iOS.\n{output}");
            Assert.DoesNotContain("SWIFTBIND081", output);

            // Control: the assets file lists every target framework's projects; a project this build does
            // not reference (a ProjectReference conditioned to another platform) is no reference.
            var (otherExit, otherOutput) = RunProject(bindingDir,
                $"""    <SwiftFrameworkDependency Include="{common}" PackageId="MediaPipeTasksCommon.iOS" PackageVersion="1.2.3" />""",
                "_AssertSwiftFrameworkDependencyManagedReference",
                $"    <ProjectAssetsFile>{assets}</ProjectAssetsFile>");
            Assert.True(otherExit != 0, $"Expected SWIFTBIND081 for a project this build does not reference.\n{otherOutput}");
            Assert.Contains("SWIFTBIND081", otherOutput);

            // Control: without the assets file nothing names the project by its PackageId.
            File.Delete(assets);
            var (controlExit, controlOutput) = RunProject(bindingDir, items,
                "_AssertSwiftFrameworkDependencyManagedReference",
                $"    <ProjectAssetsFile>{assets}</ProjectAssetsFile>");
            Assert.True(controlExit != 0, $"Expected SWIFTBIND081 without the assets file.\n{controlOutput}");
            Assert.Contains("SWIFTBIND081", controlOutput);
        }

        // ── SWIFTBIND147: a second copy of a static dependency ──

        [Fact]
        public void StaticDependency_ShippedAgainByANativeReferenceOrABindingResourcePackage_WarnsSwiftBind147()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var deps = Path.Combine(_tempDir, "deps");
            var registry = StaticLibraryXcframework(deps, "Registry");
            var nugetCopy = StaticLibraryXcframework(Path.Combine(_tempDir, "nuget", "registry.native"), "Registry");
            // Package paths reach the check verbatim: a shell would expand this one.
            var classic = Path.Combine(_tempDir, "nuget", "registry.classic`echo x`$HOME", "lib");
            Directory.CreateDirectory(Path.Combine(classic, "Registry.Classic.resources"));
            File.WriteAllBytes(Path.Combine(classic, "Registry.Classic.dll"), Array.Empty<byte>());
            File.WriteAllBytes(Path.Combine(classic, "Registry.Classic.resources", "libRegistry.a"), ArMagic);

            var (exitCode, output) = RunProject(Path.Combine(_tempDir, "Binding"),
                $"""
                    <SwiftFrameworkDependency Include="{registry}" ForceLoad="true" />
                    <NativeReference Include="{registry}" Kind="Framework" />
                    <NativeReference Include="{nugetCopy}" Kind="Framework" />
                    <ReferencePath Include="{Path.Combine(classic, "Registry.Classic.dll")}" />
                """,
                "_WarnSwiftStaticDependencyShippedTwice");

            Assert.True(exitCode == 0, $"SWIFTBIND147 is a warning.\n{output}");
            Assert.Contains("SWIFTBIND147", output);
            // One warning per second carrier, each naming the carrier and the library it ships.
            var warnings = output.Split('\n').Where(l => l.Contains("warning SWIFTBIND147", StringComparison.Ordinal)).ToList();
            Assert.Contains(warnings, l => l.Contains($"'{nugetCopy}'", StringComparison.Ordinal) && l.Contains("'Registry.xcframework'", StringComparison.Ordinal));
            Assert.Contains(warnings, l => l.Contains($"'{Path.Combine(classic, "Registry.Classic.dll")}'", StringComparison.Ordinal) && l.Contains("'libRegistry.a'", StringComparison.Ordinal));
        }

        [Fact]
        public void StaticDependency_OnlyItsOwnNativeReference_DoesNotWarn()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var deps = Path.Combine(_tempDir, "deps");
            var registry = StaticLibraryXcframework(deps, "Registry");
            var unrelated = StaticLibraryXcframework(deps, "Unrelated");

            var (exitCode, output) = RunProject(Path.Combine(_tempDir, "Binding"),
                $"""
                    <SwiftFrameworkDependency Include="{registry}" />
                    <NativeReference Include="{registry}" Kind="Framework"><_SwiftBindingDependencyReference>true</_SwiftBindingDependencyReference></NativeReference>
                    <NativeReference Include="{unrelated}" Kind="Framework" />
                """,
                "_WarnSwiftStaticDependencyShippedTwice");

            Assert.True(exitCode == 0, output);
            Assert.DoesNotContain("SWIFTBIND147", output);
            Assert.Contains("TEST_RAN", output);
        }

        [Fact]
        public void StaticDependency_AuthorsOwnNativeReferenceToIt_WarnsSwiftBind147()
        {
            // The author also links the dependency into the app directly, as a classic binding would.
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var registry = StaticLibraryXcframework(Path.Combine(_tempDir, "deps"), "Registry");

            var (exitCode, output) = RunProject(Path.Combine(_tempDir, "Binding"),
                $"""
                    <SwiftFrameworkDependency Include="{registry}" ForceLoad="true" />
                    <NativeReference Include="{registry}" Kind="Static" ForceLoad="true" />
                """,
                "_WarnSwiftStaticDependencyShippedTwice");

            Assert.True(exitCode == 0, output);
            Assert.Contains("warning SWIFTBIND147", output);
        }

        // ── SWIFTBIND146: dependencies found next to a ProjectReference ──

        private string ClassicProject(string name, Func<string, string> xcframework)
        {
            var directory = Path.Combine(_tempDir, name);
            Isolate(directory);
            xcframework(directory);
            var project = Path.Combine(directory, name + ".csproj");
            File.WriteAllText(project, "<Project><Target Name=\"Build\" /></Project>");
            return project;
        }

        [Fact]
        public void ProjectReference_NotABinding_StaticXcframeworkBesideIt_FailsWithSwiftBind146()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var classic = ClassicProject("Common", d => StaticLibraryXcframework(d, "Registry"));

            var (exitCode, output) = RunProject(Path.Combine(_tempDir, "Binding"),
                $"""    <ProjectReference Include="{classic}" />""",
                "_InspectSwiftFrameworkDependencies");

            Assert.True(exitCode != 0, $"Expected SWIFTBIND146.\n{output}");
            Assert.Contains("SWIFTBIND146", output);
            Assert.Contains("Registry.xcframework", output);
            Assert.Contains("SwiftFrameworkDependency Include=", output.Replace("&lt;", "<"));

            // Control: a pure Objective-C binding compiles no wrapper, so there is nothing to link it into.
            var (objcExit, objcOutput) = RunProject(Path.Combine(_tempDir, "ObjCBinding"),
                $"""    <ProjectReference Include="{classic}" />""",
                "_InspectSwiftFrameworkDependencies",
                "    <SwiftFrameworkType>ObjC</SwiftFrameworkType>");
            Assert.True(objcExit == 0, objcOutput);
            Assert.DoesNotContain("SWIFTBIND146", objcOutput);
        }

        [Fact]
        public void ProjectReference_NotABinding_StaticXcframeworkDeclaredExplicitly_Passes()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            string? registry = null;
            var classic = ClassicProject("Common", d => registry = StaticLibraryXcframework(d, "Registry"));

            var (exitCode, output) = RunProject(Path.Combine(_tempDir, "Binding"),
                $"""
                    <ProjectReference Include="{classic}" />
                    <SwiftFrameworkDependency Include="{registry}" ForceLoad="true" />
                """,
                "_InspectSwiftFrameworkDependencies");

            Assert.True(exitCode == 0, $"The declared dependency replaces the discovered one.\n{output}");
            Assert.DoesNotContain("SWIFTBIND146", output);
            Assert.Contains("LINKED_AUTO=\n", output.Replace("\r", "") + "\n");
        }

        [Fact]
        public void ProjectReference_NotABinding_DynamicXcframeworkBesideIt_IsLinkedIntoTheWrapper()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var classic = ClassicProject("Common", d => DynamicFrameworkXcframework(d, "DynKit"));

            var (exitCode, output) = RunProject(Path.Combine(_tempDir, "Binding"),
                $"""    <ProjectReference Include="{classic}" />""",
                "_InspectSwiftFrameworkDependencies");

            Assert.True(exitCode == 0, output);
            Assert.DoesNotContain("SWIFTBIND146", output);
            Assert.Contains("LINKED_AUTO=DynKit", output);
        }

        [Fact]
        public void ProjectReference_NotABinding_XcframeworkWithAStaticAndADynamicSlice_FailsWithSwiftBind146()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // A static device slice and a dynamic simulator slice: linking it would put the device
            // slice's static code into the wrapper beside the project's own copy.
            var classic = ClassicProject("Common", d =>
            {
                var xcfw = StaticLibraryXcframework(d, "Mixed");
                var sim = Path.Combine(xcfw, "ios-arm64-simulator", "Mixed.framework");
                Directory.CreateDirectory(sim);
                File.WriteAllBytes(Path.Combine(sim, "Mixed"), Dylib());
                var plist = Path.Combine(xcfw, "Info.plist");
                File.WriteAllText(plist, File.ReadAllText(plist).Replace("""
                    </array>
                    <key>CFBundlePackageType</key>
                """, """
                        <dict>
                            <key>LibraryIdentifier</key><string>ios-arm64-simulator</string>
                            <key>LibraryPath</key><string>Mixed.framework</string>
                            <key>SupportedArchitectures</key><array><string>arm64</string></array>
                            <key>SupportedPlatform</key><string>ios</string>
                            <key>SupportedPlatformVariant</key><string>simulator</string>
                        </dict>
                    </array>
                    <key>CFBundlePackageType</key>
                """));
                Assert.Contains("ios-arm64-simulator", File.ReadAllText(plist));
                return xcfw;
            });

            var (exitCode, output) = RunProject(Path.Combine(_tempDir, "Binding"),
                $"""    <ProjectReference Include="{classic}" />""",
                "_InspectSwiftFrameworkDependencies");

            Assert.True(exitCode != 0, $"Expected SWIFTBIND146.\n{output}");
            Assert.Contains("SWIFTBIND146", output);
            Assert.Contains("Mixed.xcframework", output);
            // The mixed text asks for the owning package and keeps the reference; the static one does neither.
            Assert.Contains("PackageId=\"...\" PackageVersion=\"...\"", output.Replace("&quot;", "\""));
            Assert.Contains("keep the ProjectReference", output, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ProjectReference_SwiftBindingsBinding_StaticXcframeworkBesideIt_IsItsOwnAndPasses()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // A SwiftBindings sibling answers GetSwiftBindingProjectIdentity; its natives reach this
            // wrapper's link through GetSwiftFrameworkSearchPaths, so nothing here is foreign.
            var siblingDir = Path.Combine(_tempDir, "Core");
            Isolate(siblingDir);
            StaticLibraryXcframework(siblingDir, "Core");
            var sibling = Path.Combine(siblingDir, "Core.csproj");
            File.WriteAllText(sibling, $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <Import Project="{SdkTargetsPath}" />
                </Project>
                """);

            // A foreign project in the same directory finds the same xcframework; it is still the
            // SwiftBindings project's.
            var helper = Path.Combine(siblingDir, "Helper.csproj");
            File.WriteAllText(helper, "<Project><Target Name=\"Build\" /></Project>");

            var (exitCode, output) = RunProject(Path.Combine(_tempDir, "Binding"),
                $"""
                    <ProjectReference Include="{sibling}" />
                    <ProjectReference Include="{helper}" />
                """,
                "_InspectSwiftFrameworkDependencies");

            Assert.True(exitCode == 0, output);
            Assert.DoesNotContain("SWIFTBIND146", output);
            Assert.Contains("LINKED_AUTO=\n", output.Replace("\r", "") + "\n");
        }

        [Fact]
        public void ProjectReference_SwiftBindingsBindingAndAClassicProjectInOneDirectory_ClassicXcframeworkIsStillForeign()
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            // Core declares the xcframework it binds; the classic project beside it ships another one,
            // which Core never supplies, so it is linked like any foreign dynamic framework.
            var sharedDir = Path.Combine(_tempDir, "Shared");
            Isolate(sharedDir);
            StaticLibraryXcframework(sharedDir, "Core");
            DynamicFrameworkXcframework(sharedDir, "DynKit");
            var core = Path.Combine(sharedDir, "Core.csproj");
            File.WriteAllText(core, $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><SwiftFramework Include="Core.xcframework" /></ItemGroup>
                  <Import Project="{SdkTargetsPath}" />
                </Project>
                """);
            var classic = Path.Combine(sharedDir, "Classic.csproj");
            File.WriteAllText(classic, "<Project><Target Name=\"Build\" /></Project>");

            var (exitCode, output) = RunProject(Path.Combine(_tempDir, "Binding"),
                $"""
                    <ProjectReference Include="{core}" />
                    <ProjectReference Include="{classic}" />
                """,
                "_InspectSwiftFrameworkDependencies");

            Assert.True(exitCode == 0, output);
            Assert.DoesNotContain("SWIFTBIND146", output);
            Assert.Contains("LINKED_AUTO=DynKit\n", output.Replace("\r", "") + "\n");
        }

        // ── SWIFTBIND006: IsBindingProject on a Swift binding ──

        [Theory]
        [InlineData("", true)]
        [InlineData("    <SwiftFrameworkType>ObjC</SwiftFrameworkType>", false)]
        public void IsBindingProject_OnASwiftBinding_FailsWithSwiftBind006(string frameworkType, bool expectError)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var bindingDir = Path.Combine(_tempDir, "Binding");
            var library = DynamicFrameworkXcframework(bindingDir, "Decision");

            var (exitCode, output) = RunProject(bindingDir,
                $"""    <SwiftFramework Include="{library}" />""",
                "_DiscoverSwiftFrameworks",
                "    <IsBindingProject>true</IsBindingProject>\n" + frameworkType,
                stubDiscovery: false);

            if (expectError)
            {
                Assert.True(exitCode != 0, $"Expected SWIFTBIND006.\n{output}");
                Assert.Contains("SWIFTBIND006", output);
                Assert.Contains("Remove &lt;IsBindingProject&gt;", output.Replace("<IsBindingProject>", "&lt;IsBindingProject&gt;"));
            }
            else
            {
                Assert.True(exitCode == 0, output);
                Assert.DoesNotContain("SWIFTBIND006", output);
            }
        }
    }
}
