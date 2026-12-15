// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace BindingsGeneration.Tests
{
    /// <summary>
    /// A project may supply its own xcframework during the build, from a target hooked on BeforeBuild
    /// (a download, an unzip). The SDK must not read the xcframework before that target ran, nor read a
    /// sibling project's folder before the sibling was built. The Apple workload resolves references
    /// ahead of BeforeBuild, so only a real workload build shows the order: these tests run the real
    /// Sdk.props, Sdk.targets and iOS workload on clean trees, with a stub in place of the generator.
    /// </summary>
    public sealed class SdkTargetsBuildOrderTests : SdkTargetsBehaviorTestBase
    {
        private const string Downloaded = "DOWNLOAD_RAN";
        private const string Generated = "STUB_RECEIVED_ARGS:";

        private static string SdkDir => Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk");

        private static string FixtureXcframework => Path.Combine(
            FindRepoRoot(), "BindingTests", "Fixtures", "StaticSwift", "StaticSwiftLib.xcframework");

        /// <summary>A task pair that puts the fixture where the project expects its xcframework.</summary>
        private static string Download(string name) => $"""
                <Message Importance="High" Text="{Downloaded}" />
                <Exec Command="cp -R &quot;{FixtureXcframework}&quot; &quot;{name}.xcframework&quot;" />
            """;

        private static string DownloadTarget(string hook, string name) => $"""
              <Target Name="DownloadFile" BeforeTargets="{hook}" Condition="!Exists('{name}.xcframework')">
            {Download(name)}
              </Target>
            """;

        /// <summary>Writes a SwiftBindings project over the real SDK files and returns its path.</summary>
        private string WriteBinding(string name, string items, string targets = "", string properties = "", string afterSdk = "")
        {
            var generatorDir = StubGeneratorDir.Value;
            SkipUnless(generatorDir != null, "stub generator could not be built");
            return WriteProject(name, $"""
                <Project>
                  <Import Project="{SdkDir}/Sdk.props" />
                  <PropertyGroup>
                    <TargetFramework>net10.0-ios</TargetFramework>
                    <DisableImplicitSwiftRuntimeReference>true</DisableImplicitSwiftRuntimeReference>
                    <DisableImplicitSwiftAppleReference>true</DisableImplicitSwiftAppleReference>
                    <_SwiftBindingGeneratorDir>{generatorDir}</_SwiftBindingGeneratorDir>
                    {properties}
                  </PropertyGroup>
                  <ItemGroup>
                    {items}
                  </ItemGroup>
                {targets}
                  <Import Project="{SdkDir}/Sdk.targets" />
                {afterSdk}
                </Project>
                """);
        }

        private string WriteProject(string name, string content, string? fileName = null)
        {
            var directory = Path.Combine(_tempDir, name);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(directory, "Directory.Build.targets"), "<Project />");
            var project = Path.Combine(directory, fileName ?? name + ".csproj");
            File.WriteAllText(project, content);
            return project;
        }

        private static (int ExitCode, string Output) Dotnet(string verb, string project)
        {
            SkipUnless(MsbuildAvailable.Value, "dotnet msbuild not available");
            var result = RunDotnet($"{verb} \"{project}\" -nologo -v:n");
            return (result.ExitCode, result.StdOut + "\n" + result.StdErr);
        }

        private static int Count(string output, string marker) => Regex.Matches(output, Regex.Escape(marker)).Count;

        // ── The project's own xcframework ──

        [Theory]
        // The standard hook, with the xcframework declared and with it discovered in the project folder.
        [InlineData("BeforeBuild", true)]
        [InlineData("BeforeBuild", false)]
        // The workload's own first step, the workaround for SDKs that read the inputs too early.
        [InlineData("MaciOSPrepareForBuild", true)]
        public void Library_XcframeworkSuppliedByABuildHook_IsThereBeforeTheSdkReadsIt(string hook, bool declared)
        {
            var project = WriteBinding("Binding",
                declared ? """<SwiftFramework Include="./Own.xcframework" />""" : "",
                DownloadTarget(hook, "Own"));

            var (exitCode, output) = Dotnet("build", project);

            Assert.True(exitCode == 0, output);
            Assert.Equal(1, Count(output, Downloaded));
            Assert.Contains("Own.xcframework", GeneratorCall(output, "Binding"));
        }

        [Fact]
        public void Library_BeforeBuildOverride_SuppliesTheXcframework()
        {
            var project = WriteBinding("Binding", """<SwiftFramework Include="./Own.xcframework" />""",
                afterSdk: $"""
                  <Target Name="BeforeBuild">
                {Download("Own")}
                  </Target>
                """);

            var (exitCode, output) = Dotnet("build", project);

            Assert.True(exitCode == 0, output);
            Assert.Equal(1, Count(output, Downloaded));
        }

        [Theory]
        [InlineData("BeforeBuild", "<RuntimeIdentifier>iossimulator-arm64</RuntimeIdentifier>")]
        [InlineData("MaciOSPrepareForBuild", "<RuntimeIdentifier>iossimulator-arm64</RuntimeIdentifier>")]
        // The outer build of an app with several RuntimeIdentifiers reads the inputs before it starts a
        // build per RID, and the workload gives it no BeforeBuild of its own.
        [InlineData("BeforeBuild", "<RuntimeIdentifiers>iossimulator-arm64;iossimulator-x64</RuntimeIdentifiers>")]
        public void SdkDirectApp_XcframeworkSuppliedByABuildHook_IsThereBeforeTheSdkReadsIt(string hook, string runtimeIdentifiers)
        {
            // Everything under test happens up to the generator call. The app build ends there, since
            // linking an app adds only time.
            var project = WriteBinding("App", """<SwiftFramework Include="./Own.xcframework" />""",
                DownloadTarget(hook, "Own"),
                $"<OutputType>Exe</OutputType><IsPackable>false</IsPackable><ApplicationId>com.example.app</ApplicationId>{runtimeIdentifiers}",
                """
                  <Target Name="StopAfterGeneration" AfterTargets="_GenerateSwiftBindings">
                    <Error Text="STOPPED_AFTER_GENERATION" />
                  </Target>
                """);

            var (_, output) = Dotnet("build", project);

            Assert.Contains("STOPPED_AFTER_GENERATION", output);
            Assert.DoesNotContain("SWIFTBIND", output);
            Assert.Equal(1, Count(output, Downloaded));
            Assert.Contains("Own.xcframework", GeneratorCall(output, "App"));
        }

        [Theory]
        [InlineData("restore")]
        [InlineData("clean")]
        public void OtherVerbs_DoNotRunTheUsersBuildStep(string verb)
        {
            var project = WriteBinding("Binding", """<SwiftFramework Include="./Own.xcframework" />""",
                DownloadTarget("BeforeBuild", "Own"));

            var (exitCode, output) = Dotnet(verb, project);

            Assert.True(exitCode == 0, output);
            Assert.DoesNotContain(Downloaded, output);
        }

        // ── A sibling project's xcframework ──

        private const string SiblingXcframework = """<SwiftFrameworkDependency Include="../Common/Common.xcframework" />""";

        private const string BuiltMarker = """
              <Target Name="MarkBuilt" AfterTargets="Build"><Message Importance="High" Text="SIBLING_BUILT" /></Target>
            """;

        /// <summary>Reports whether the sibling's xcframework exists when each reader starts.</summary>
        private const string ReaderProbes = """
              <Target Name="ProbeInspection" BeforeTargets="_InspectSwiftFrameworkDependencies">
                <Message Importance="High" Text="AT_INSPECTION=$([System.IO.Directory]::Exists('$(MSBuildProjectDirectory)/../Common/Common.xcframework'))" />
              </Target>
              <Target Name="ProbeFingerprint" BeforeTargets="_ComputeSwiftFingerprint">
                <Message Importance="High" Text="AT_FINGERPRINT=$([System.IO.Directory]::Exists('$(MSBuildProjectDirectory)/../Common/Common.xcframework'))" />
              </Target>
            """;

        private void WriteSiblingBinding() =>
            WriteBinding("Common", """<SwiftFramework Include="./Common.xcframework" />""",
                DownloadTarget("BeforeBuild", "Common") + "\n" + BuiltMarker);

        /// <summary>
        /// A classic Objective-C binding project, with the name the SDK otherwise reserves for the
        /// companion it generates.
        /// </summary>
        private void WriteForeignSibling(string? targets = null) =>
            WriteProject("Common", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0-ios</TargetFramework>
                  </PropertyGroup>
                {targets ?? DownloadTarget("BeforeBuild", "Common")}
                {BuiltMarker}
                </Project>
                """, "Common.ObjC.iOS.csproj");

        private string WriteDependent(string items, string properties = "")
        {
            var project = WriteBinding("Dependent", $"""<SwiftFramework Include="./Own.xcframework" />{items}""", ReaderProbes, properties);
            CopyFixture("Dependent", "Own");
            return project;
        }

        private void CopyFixture(string project, string name)
        {
            var copy = RunProcess("cp", $"-R \"{FixtureXcframework}\" \"{Path.Combine(_tempDir, project, name + ".xcframework")}\"");
            Assert.Equal(0, copy.ExitCode);
        }

        [Theory]
        // Found in the referenced binding's folder.
        [InlineData(false, """<ProjectReference Include="../Common/Common.csproj" />""")]
        // Declared as well.
        [InlineData(false, """<ProjectReference Include="../Common/Common.csproj" />""" + SiblingXcframework)]
        // A project that only supplies the xcframework: a build-order reference, which adds no managed
        // reference and no second copy of the native library.
        [InlineData(true, BuildOrderReference + SiblingXcframework)]
        public void Dependent_SiblingXcframeworkSuppliedByItsBeforeBuild_IsThereBeforeTheFirstGeneration(bool foreign, string items)
        {
            if (foreign)
                WriteForeignSibling();
            else
                WriteSiblingBinding();
            var project = WriteDependent(items);

            var (exitCode, output) = Dotnet("build", project);

            Assert.True(exitCode == 0, output);
            Assert.Matches(@"--framework-dependency \S*Common\.xcframework", GeneratorCall(output, "Dependent"));
            Assert.Contains("AT_INSPECTION=True", output);
            Assert.Contains("AT_FINGERPRINT=True", output);
            Assert.DoesNotContain("AT_INSPECTION=False", output);
            Assert.DoesNotContain("AT_FINGERPRINT=False", output);
            Assert.Equal(1, Count(output, Downloaded));
            Assert.Equal(1, Count(output, "SIBLING_BUILT"));
        }

        [Fact]
        public void Dependent_MissingXcframeworkWithNoReferenceToItsProject_NamesTheBuildOrderReference()
        {
            WriteForeignSibling();
            var project = WriteDependent(SiblingXcframework);

            var (exitCode, output) = Dotnet("build", project);

            Assert.NotEqual(0, exitCode);
            Assert.Contains("SWIFTBIND148", output);
            Assert.Contains("'../Common/Common.xcframework'", output);
            Assert.Contains("""ReferenceOutputAssembly="false" />""", output);
            Assert.DoesNotContain(Downloaded, output);
            Assert.DoesNotContain(Generated, output);
        }

        // ── A build-order reference supplies nothing but the build ──

        private const string BuildOrderReference =
            """<ProjectReference Include="../Common/Common.ObjC.iOS.csproj" ReferenceOutputAssembly="false" />""";

        [Fact]
        public void BuildOrderReference_UndeclaredXcframeworkInItsFolder_IsLeftAlone()
        {
            WriteForeignSibling();
            CopyFixture("Common", "Undeclared");
            var project = WriteDependent(BuildOrderReference + SiblingXcframework);

            var (exitCode, output) = Dotnet("build", project);

            Assert.True(exitCode == 0, output);
            Assert.Contains("Common.xcframework", GeneratorCall(output, "Dependent"));
            Assert.DoesNotContain("Undeclared.xcframework", output);
        }

        [Theory]
        // An ordinary reference: the control that shows the dependent asks every question.
        [InlineData("", true)]
        [InlineData("ReferenceOutputAssembly=\"false\"", false)]
        [InlineData("ReferenceOutputAssembly=\"False\"", false)]
        // Also referenced without the attribute: the project is then more than a build-order reference.
        [InlineData("ReferenceOutputAssembly=\"false\" /><ProjectReference Include=\"../Sibling/Sibling.csproj\"", true)]
        public void BuildOrderReference_IsBuiltButAskedForNothing(string metadata, bool asked)
        {
            // Everything a dependent can take from a referenced binding, each behind its own target.
            string[] questions =
            [
                "GetSwiftModuleDatabases", "GetSwiftTransitiveFrameworkDependencies",
                "GetSwiftFrameworkSearchPaths", "GetSwiftObjCCompanionAssembly",
            ];
            WriteProject("Sibling", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0-ios</TargetFramework></PropertyGroup>
                {string.Join("\n", questions.Select(q => $"""<Target Name="{q}"><Message Importance="High" Text="ASKED_{q}" /></Target>"""))}
                {BuiltMarker}
                </Project>
                """);
            // The stub generator compiles no wrapper; naming one is what makes the SDK collect the
            // wrapper's search paths.
            var project = WriteDependent($"""<ProjectReference Include="../Sibling/Sibling.csproj" {metadata} />""", """
                <_SwiftBindingWrapperModuleName>DependentSwiftBindings</_SwiftBindingWrapperModuleName>
                <SwiftWrapperRequired>false</SwiftWrapperRequired>
                """);

            var (exitCode, output) = Dotnet("build", project);

            Assert.True(exitCode == 0, output);
            Assert.Equal(1, Count(output, "SIBLING_BUILT"));
            Assert.All(questions, q => Assert.Equal(asked, output.Contains("ASKED_" + q, StringComparison.Ordinal)));
        }

        [Fact]
        public void BuildOrderReference_IsNoManagedReferenceForADynamicDependency()
        {
            // The stub generator reports no linkage, which the SDK treats as dynamic.
            WriteForeignSibling();
            var project = WriteDependent(BuildOrderReference
                + """<SwiftFrameworkDependency Include="../Common/Common.xcframework" PackageId="Common" PackageVersion="1.0.0" />""");

            var (exitCode, output) = Dotnet("build", project);

            Assert.NotEqual(0, exitCode);
            Assert.Contains("error SWIFTBIND081", output);
        }

        [Fact]
        public void Dependent_ReferencedProjectFailsToSupplyTheXcframework_PointsAtItsBuildOutput()
        {
            WriteForeignSibling("""
                  <Target Name="DownloadFile" BeforeTargets="BeforeBuild"><Error Text="DOWNLOAD_FAILED" /></Target>
                """);
            var project = WriteDependent(BuildOrderReference + SiblingXcframework);

            var (exitCode, output) = Dotnet("build", project);

            Assert.NotEqual(0, exitCode);
            Assert.Matches(@"Common\.ObjC\.iOS\.csproj.* error .*DOWNLOAD_FAILED", output);
            Assert.Contains("error SWIFTBIND148", output);
            Assert.Contains("If the ProjectReference is already there, check the build output for errors from that project.", output);
            Assert.DoesNotContain(Generated, output);
        }

        [Theory]
        [InlineData("Swift", true)]
        // An Objective-C binding reads its dependencies only as header search paths and may miss one.
        [InlineData("ObjC", false)]
        public void MissingDeclaredDependency_IsAnErrorOnlyForASwiftBinding(string frameworkType, bool isError)
        {
            var project = WriteBinding("Dependent", SiblingXcframework,
                properties: $"<SwiftFrameworkType>{frameworkType}</SwiftFrameworkType>");

            var (exitCode, output) = Dotnet("msbuild -t:_ValidateSwiftFrameworkDependencyPaths", project);

            Assert.True(exitCode != 0 == isError, output);
            Assert.Equal(isError, output.Contains("SWIFTBIND148", StringComparison.Ordinal));
        }

        /// <summary>The arguments of the generator call made for <paramref name="assemblyName"/>.</summary>
        private static string GeneratorCall(string output, string assemblyName)
        {
            var calls = output.Split('\n')
                .Where(l => l.Contains(Generated, StringComparison.Ordinal)
                    && l.Contains($"--assembly-name {assemblyName} ", StringComparison.Ordinal))
                .ToList();
            Assert.True(calls.Count > 0, $"The generator did not run for {assemblyName}.\n{output}");
            return calls[0];
        }
    }
}
