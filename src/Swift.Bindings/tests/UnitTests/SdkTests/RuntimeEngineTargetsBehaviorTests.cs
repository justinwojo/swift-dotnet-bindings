// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Xml.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Executes the packaged Runtime target after workload evaluation, without requiring
/// an installed mobile workload. The fixture pins the engine-resolution excerpt from
/// macios dotnet-11.0.1xx-rc2-12212 Xamarin.Shared.Sdk.props (lines 37-47); the legacy
/// excerpt is identical except its UseMonoRuntime defaults (macOS/AOT false, else true).
/// Both versions disable the generic native publish hook and select runtime-pack AOT
/// (net11 lines 287-292, net10 lines 196-201); Apple's targets invoke IlcCompile directly.
/// These are integration-contract tests, not qualification of the mobile runtime.
/// </summary>
public sealed class RuntimeEngineTargetsBehaviorTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "swift-runtime-engine-" + Guid.NewGuid().ToString("N"));

    public RuntimeEngineTargetsBehaviorTests() => Directory.CreateDirectory(tempDir);

    public void Dispose() => Directory.Delete(tempDir, recursive: true);

    [Fact]
    public void ResolvedMonoEngine_FollowsBuildPublishAndWorkloadFacts() =>
        AssertEngineBatch("Mono",
            new("net10.0-ios", false, false, "Auto"),
            new("net10.0-ios", true, false, "Auto"),
            new("net10.0-ios", false, false, "Direct"),
            new("net10.0-maccatalyst", false, false, "Safe"),
            new("net10.0-ios", true, false, "Direct", Variant: "iossimulator-arm64",
                ExtraProperties: "<RuntimeIdentifier>iossimulator-arm64</RuntimeIdentifier>"));

    [Fact]
    public void ResolvedNativeAOTEngine_FollowsBuildPublishAndWorkloadFacts() =>
        AssertEngineBatch("NativeAOT",
            new("net10.0-ios", true, true, "Auto"),
            new("net10.0-ios", true, true, "Safe"),
            new("net11.0-ios", true, true, "Auto"),
            new("net11.0-ios", true, true, "Safe"),
            new("net11.0-macos", true, true, "Safe"),
            new("net10.0", true, true, "Safe", OmitWorkloadDefaults: true),
            new("net11.0", true, true, "Safe", OmitWorkloadDefaults: true));

    [Fact]
    public void ResolvedCoreCLREngine_FollowsBuildPublishAndWorkloadFacts() =>
        AssertEngineBatch("CoreCLR",
            new("net10.0-macos", false, false, "Direct"),
            new("net11.0-ios", false, false, "Auto"),
            new("net11.0-ios", true, false, "Auto"),
            new("net11.0-ios", false, false, "Direct"),
            new("net11.0-ios", true, false, "Direct"),
            new("net11.0-tvos", false, true, "Direct"),
            new("net11.0-maccatalyst", false, false, "Safe"),
            new("net10.0", false, false, "Safe", OmitWorkloadDefaults: true),
            new("net10.0", true, false, "Safe", OmitWorkloadDefaults: true),
            new("net11.0", false, false, "Safe", OmitWorkloadDefaults: true),
            new("net11.0", true, false, "Safe", OmitWorkloadDefaults: true),
            new("net11.0-ios", true, false, "Auto", Variant: "no-dynamic-code",
                ExtraProperties: "<DynamicCodeSupport>false</DynamicCodeSupport>"),
            new("net11.0-ios", true, false, "Safe", Variant: "no-dynamic-code",
                ExtraProperties: "<DynamicCodeSupport>false</DynamicCodeSupport>"),
            new("net11.0-ios", true, false, "Direct", Variant: "no-dynamic-code",
                ExtraProperties: "<DynamicCodeSupport>false</DynamicCodeSupport>"),
            new("net11.0-ios", true, false, "Direct", Variant: "iossimulator-arm64",
                ExtraProperties: "<RuntimeIdentifier>iossimulator-arm64</RuntimeIdentifier>"));

    [Fact]
    public void MissingResolvedAppleProperties_FailsExplicitly()
    {
        var result = Run("net11.0-ios", false, false, "Safe", omitWorkloadDefaults: true);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("SWIFTBIND124", result.Output);
    }

    [Fact]
    public void Net11Mono_FailsEvenWhenExplicitlySelected()
    {
        var result = Run("net11.0-ios", false, false, "Safe", extraProperties: "<UseMonoRuntime>true</UseMonoRuntime>");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("SWIFTBIND125", result.Output);
    }

    [Theory]
    [InlineData("<_UseNativeAot>true</_UseNativeAot>", false, false)]
    [InlineData("<_UseNativeAot>true</_UseNativeAot>", true, false)]
    [InlineData("<_UseNativeAot>false</_UseNativeAot>", true, true)]
    public void ContradictoryPublishFacts_Fail(string extraProperties, bool publishAot, bool publishing)
    {
        var result = Run("net11.0-ios", publishAot, publishing, "Safe", extraProperties: extraProperties);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("SWIFTBIND126", result.Output);
    }

    [Fact]
    public void Net10MonoAndNativeAotConflict_Fails()
    {
        var result = Run("net10.0-ios", true, true, "Direct", extraProperties: "<UseMonoRuntime>true</UseMonoRuntime>");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("SWIFTBIND126", result.Output);
    }

    [Theory]
    [InlineData("net10.0")]
    [InlineData("net11.0")]
    public void NeutralMonoAndNativeAotConflict_Fails(string tfm)
    {
        var result = Run(tfm, true, true, "Direct", omitWorkloadDefaults: true,
            extraProperties: "<UseMonoRuntime>true</UseMonoRuntime>");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("SWIFTBIND126", result.Output);
    }

    [Theory]
    [InlineData("net10.0", "")]
    [InlineData("net11.0", "")]
    [InlineData("net11.0", "<UsingAppleNETSdk>true</UsingAppleNETSdk><PublishAotUsingRuntimePack>true</PublishAotUsingRuntimePack>")]
    [InlineData("net10.0-ios", "<UsingAppleNETSdk>false</UsingAppleNETSdk>")]
    [InlineData("net11.0-ios", "<UsingAppleNETSdk>false</UsingAppleNETSdk>")]
    [InlineData("net10.0-ios", "<PublishAotUsingRuntimePack>false</PublishAotUsingRuntimePack>")]
    [InlineData("net11.0-ios", "<PublishAotUsingRuntimePack>false</PublishAotUsingRuntimePack>")]
    public void SuppressedNativeCompilation_WithoutAppleWorkloadAotPath_Fails(string tfm, string extraProperties)
    {
        var result = Run(tfm, true, true, "Direct", omitWorkloadDefaults: !tfm.Contains("-ios", StringComparison.Ordinal),
            extraProperties: "<NativeCompilationDuringPublish>false</NativeCompilationDuringPublish>" + extraProperties);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("SWIFTBIND126", result.Output);
    }

    [Fact]
    public void LibraryProducer_DoesNotStampItsEngine()
    {
        var result = Run("net11.0-ios", false, false, "Safe", extraProperties: "<OutputType>Library</OutputType>");
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(File.ReadAllLines(Path.Combine(tempDir, "engine.txt")));
    }

    [Fact]
    public void AppExtension_ReceivesItsOwnEngine()
    {
        var result = Run("net11.0-ios", false, false, "Safe", extraProperties: "<OutputType>Library</OutputType><IsAppExtension>true</IsAppExtension>");
        Assert.Equal(0, result.ExitCode);
        AssertEngine("CoreCLR");
    }

    [Fact]
    public void ManuallySuppliedEngine_DoesNotOverrideResolvedFacts()
    {
        var result = Run("net11.0-ios", false, false, "Safe", extraItems:
            "<RuntimeHostConfigurationOption Include=\"Swift.Runtime.Engine.Mono\" Value=\"true\" />");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("SWIFTBIND127", result.Output);
    }

    [Fact]
    public void OldPolicySwitch_IsReplacedWithActualEngine()
    {
        var result = Run("net11.0-ios", false, false, "Direct", extraItems:
            "<RuntimeHostConfigurationOption Include=\"Swift.Runtime.IsNativeAot\" Value=\"true\" />");
        Assert.Equal(0, result.ExitCode);
        AssertEngine("CoreCLR");
    }

    private void AssertEngine(string expected) => AssertEngine(tempDir, expected);

    private static void AssertEngine(string directory, string expected)
    {
        var lines = File.ReadAllLines(Path.Combine(directory, "engine.txt"));
        foreach (string engine in new[] { "Mono", "CoreCLR", "NativeAOT" })
            Assert.Equal($"Swift.Runtime.Engine.{engine}={string.Equals(engine, expected, StringComparison.Ordinal).ToString().ToLowerInvariant()}",
                Assert.Single(lines, line => line.StartsWith($"Swift.Runtime.Engine.{engine}=", StringComparison.Ordinal)));
        Assert.Equal($"Swift.Runtime.IsNativeAot={(expected == "NativeAOT").ToString().ToLowerInvariant()}",
            Assert.Single(lines, line => line.StartsWith("Swift.Runtime.IsNativeAot=", StringComparison.Ordinal)));
    }

    private sealed record EngineCase(string Tfm, bool PublishAot, bool Publishing, string Policy,
        bool OmitWorkloadDefaults = false, string ExtraProperties = "", string? Variant = null);

    private void AssertEngineBatch(string expected, params EngineCase[] cases)
    {
        var projects = cases.Select(scenario =>
        {
            var name = $"{scenario.Tfm}-aot{scenario.PublishAot}-publish{scenario.Publishing}-{scenario.Policy}";
            if (scenario.Variant is not null)
                name += "-" + scenario.Variant;
            var directory = Directory.CreateDirectory(Path.Combine(tempDir, name)).FullName;
            return (Directory: directory, Project: WriteProject(directory, scenario.Tfm,
                scenario.PublishAot, scenario.Publishing, scenario.Policy, scenario.OmitWorkloadDefaults,
                scenario.ExtraProperties));
        }).ToArray();

        var driver = Path.Combine(tempDir, "batch.proj");
        new XDocument(new XElement("Project",
            new XElement("ItemGroup", projects.Select(item =>
                new XElement("Case", new XAttribute("Include", item.Project)))),
            new XElement("Target", new XAttribute("Name", "RunCases"),
                new XElement("MSBuild", new XAttribute("Projects", "@(Case)"),
                    new XAttribute("Targets", "GenerateRuntimeConfigurationFiles"),
                    new XAttribute("ContinueOnError", "ErrorAndContinue"))))).Save(driver);

        var result = RunMsbuild(driver, "RunCases");
        Assert.All(projects.Select(project => project.Directory), directory =>
        {
            var receipt = Path.Combine(directory, "engine.txt");
            Assert.True(File.Exists(receipt), $"Missing engine receipt '{receipt}'.\n{result.Output}");
            AssertEngine(directory, expected);
        });
        var expectedReceipts = projects.Select(project => Path.Combine(project.Directory, "engine.txt")).Order();
        Assert.Equal(expectedReceipts, Directory.EnumerateFiles(tempDir, "engine.txt", SearchOption.AllDirectories).Order());
        Assert.True(result.ExitCode == 0, result.Output);
    }

    private (int ExitCode, string Output) Run(string tfm, bool publishAot, bool publishing,
        string policy, bool omitWorkloadDefaults = false, string extraProperties = "", string extraItems = "") =>
        RunMsbuild(WriteProject(tempDir, tfm, publishAot, publishing, policy, omitWorkloadDefaults, extraProperties, extraItems),
            "GenerateRuntimeConfigurationFiles");

    private static string WriteProject(string directory, string tfm, bool publishAot, bool publishing,
        string policy, bool omitWorkloadDefaults, string extraProperties, string extraItems = "")
    {
        string target = Path.Combine(FindRepoRoot(), "src/Swift.Runtime/src/build/SwiftBindings.Runtime.targets");
        // Import before workload property resolution deliberately: generation-time values must win.
        string workloadDefaults = omitWorkloadDefaults ? "" : $"""
            <UsingAppleNETSdk>true</UsingAppleNETSdk>
            <NativeCompilationDuringPublish Condition="'$(PublishAot)' == 'true'">false</NativeCompilationDuringPublish>
            <PublishAotUsingRuntimePack Condition="'$(PublishAot)' == 'true'">true</PublishAotUsingRuntimePack>
            <_UseNativeAot Condition="'$(PublishAot)' == 'true' And '$(_IsPublishing)' == 'true'">true</_UseNativeAot>
            <UseMonoRuntime Condition="'$(UseMonoRuntime)' == ''">{(tfm.StartsWith("net10", StringComparison.Ordinal) && !tfm.Contains("macos", StringComparison.Ordinal) && !(publishAot && publishing) ? "true" : "false")}</UseMonoRuntime>
            """;
        string project = Path.Combine(directory, "engine.proj");
        File.WriteAllText(project, $"""
            <Project>
              <PropertyGroup><TargetFramework>{tfm}</TargetFramework><TargetPlatformIdentifier>$([MSBuild]::GetTargetPlatformIdentifier('$(TargetFramework)'))</TargetPlatformIdentifier></PropertyGroup>
              <Import Project="{SecurityElement.Escape(target)}" />
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <PublishAot>{publishAot.ToString().ToLowerInvariant()}</PublishAot>
                <_IsPublishing>{publishing.ToString().ToLowerInvariant()}</_IsPublishing>
                <SwiftBindingsInteropMode>{policy}</SwiftBindingsInteropMode>
                {workloadDefaults}
                {extraProperties}
              </PropertyGroup>
              <ItemGroup>{extraItems}</ItemGroup>
              <Target Name="GenerateBuildRuntimeConfigurationFiles">
                <WriteLinesToFile File="{SecurityElement.Escape(Path.Combine(directory, "engine.txt"))}"
                    Lines="@(RuntimeHostConfigurationOption->'%(Identity)=%(Value)')" Overwrite="true" />
              </Target>
              <Target Name="GenerateRuntimeConfigurationFiles" DependsOnTargets="GenerateBuildRuntimeConfigurationFiles" />
            </Project>
            """);
        return project;
    }

    private static (int ExitCode, string Output) RunMsbuild(string project, string target)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[] { "msbuild", project, "-nologo", "-v:quiet", $"-t:{target}" })
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Runtime engine MSBuild fixture timed out.");
        }
        return (process.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
    }

    private static string FindRepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "src/Swift.Runtime/src/build/SwiftBindings.Runtime.targets")))
                return directory.FullName;
        throw new InvalidOperationException("Could not locate Runtime buildTransitive targets.");
    }
}
