// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Xml.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// The packaged Runtime targets give a .NET 10 tvOS Mono app the P/Invoke binding iOS gives it by
/// default. The workload's bundler resolves a non-SDK assembly's P/Invokes through dlsym on iOS and
/// Mac Catalyst but links them directly on tvOS (dotnet-linker <c>Application.UseDlsym</c>), so an
/// AOT-compiled tvOS app references symbols such as <c>$sS2ayxGycfC</c> in libswiftCore that nothing
/// links. The fixture stands in for the workload in a Rebuild's order: the bundler options are
/// parsed during Clean, references resolve afterwards, and <c>_ComputeLinkerInputs</c> then writes
/// one <c>Dlsym=</c> line per <c>_BundlerDlsym</c> item into the linker's options.
/// </summary>
public sealed class RuntimeTvosDlsymTargetsTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "swift-runtime-dlsym-" + Guid.NewGuid().ToString("N"));

    public RuntimeTvosDlsymTargetsTests() => Directory.CreateDirectory(tempDir);

    public void Dispose() => Directory.Delete(tempDir, recursive: true);

    [Fact]
    public void TvosMonoApp_ResolvesEveryNonSdkAssemblyThroughDlsym()
    {
        Assert.Equal(
            ["Dlsym=+Swift.Runtime.dll", "Dlsym=+SwiftBindings.Apple.dll", "Dlsym=+My Binding.dll", "Dlsym=+ConsumerApp.dll"],
            Run("net10.0-tvos", useMonoRuntime: true));
    }

    [Fact]
    public void OtherPlatformsAndEngines_AreLeftAlone()
    {
        (string Tfm, bool UseMonoRuntime)[] cases =
        [
            ("net10.0-ios", true),
            ("net10.0-maccatalyst", true),
            ("net10.0-tvos", false),
            ("net11.0-tvos", false),
        ];
        var projects = cases.Select(scenario =>
        {
            var directory = Directory.CreateDirectory(Path.Combine(tempDir, $"{scenario.Tfm}-{scenario.UseMonoRuntime}")).FullName;
            return (Directory: directory, Project: WriteProject(directory, scenario.Tfm, scenario.UseMonoRuntime));
        }).ToArray();
        var driver = Path.Combine(tempDir, "batch.proj");
        new XDocument(new XElement("Project",
            new XElement("ItemGroup", projects.Select(item =>
                new XElement("Case", new XAttribute("Include", item.Project)))),
            new XElement("Target", new XAttribute("Name", "RunCases"),
                new XElement("MSBuild", new XAttribute("Projects", "@(Case)"), new XAttribute("Targets", RebuildTargets)))))
            .Save(driver);

        RunMsbuild(driver, "RunCases");

        var receipts = Directory.EnumerateFiles(tempDir, "linker-options.txt", SearchOption.AllDirectories).Order();
        Assert.Equal(projects.Select(project => Path.Combine(project.Directory, "linker-options.txt")).Order(), receipts);
        Assert.All(projects, project => Assert.Empty(ReadOptions(project.Directory)));
    }

    [Fact]
    public void MixedCaseTvosTargetFramework_ResolvesThroughDlsym() =>
        Assert.Equal(
            ["Dlsym=+Swift.Runtime.dll", "Dlsym=+SwiftBindings.Apple.dll", "Dlsym=+My Binding.dll", "Dlsym=+ConsumerApp.dll"],
            Run("net10.0-tvOS", useMonoRuntime: true));

    // The bundler reads each option as a global value first (Driver.TryParseBool, on the whole
    // option): that is a choice for every assembly, and a per-assembly entry would override it.
    [Theory]
    [InlineData("false")]
    [InlineData("No")]
    [InlineData("true")]
    [InlineData("Enable")]
    [InlineData("0")]
    [InlineData("DISABLE")]
    public void AppThatChoosesDlsymForEveryAssembly_IsLeftAlone(string appDlsym) =>
        Assert.Equal([$"Dlsym={appDlsym}"], Run("net10.0-tvos", useMonoRuntime: true, appDlsym: appDlsym));

    // The bundler lower-cases invariantly; a build running under a culture with other casing
    // rules (Turkish: I is not the capital of i) must read the option the same way.
    [Fact]
    public void GlobalValue_IsReadTheSameUnderAnyBuildCulture() =>
        Assert.Equal(["Dlsym=DISABLE"], Run("net10.0-tvos", useMonoRuntime: true, appDlsym: "DISABLE", culture: "tr_TR.UTF-8"));

    // Anything else is a comma list of assemblies. The bundler takes the first entry that names an
    // assembly, by its own reading of the name (no trimming, ordinal case), so the app's options
    // stay ahead of the defaults: whatever they name keeps the app's choice, and an entry the
    // bundler would not match (another case, a space after the comma) still leaves the default.
    [Theory]
    [InlineData("-Other.dll")]
    [InlineData("+Other.dll,disable")]
    [InlineData("01")]
    [InlineData("-My Binding.dll")]
    [InlineData("+Other.dll, -Swift.Runtime.dll,-swiftbindings.apple.dll")]
    public void AppsOwnOptions_StayAheadOfTheDefaults(string appDlsym) =>
        Assert.Equal(
            [$"Dlsym={appDlsym}", "Dlsym=+Swift.Runtime.dll", "Dlsym=+SwiftBindings.Apple.dll", "Dlsym=+My Binding.dll", "Dlsym=+ConsumerApp.dll"],
            Run("net10.0-tvos", useMonoRuntime: true, appDlsym: appDlsym));

    [Fact]
    public void LibraryProducer_IsLeftAlone() =>
        Assert.Empty(Run("net10.0-tvos", useMonoRuntime: true, outputType: "Library"));

    // Running in this order models a Rebuild, which parses bundler arguments during Clean.
    private const string RebuildTargets = "_ParseBundlerArguments;ResolveAssemblyReferences;_ComputeLinkerInputs";

    private string[] Run(string tfm, bool useMonoRuntime, string appDlsym = "", string outputType = "Exe", string? culture = null)
    {
        RunMsbuild(WriteProject(tempDir, tfm, useMonoRuntime, appDlsym, outputType), RebuildTargets, culture);
        return ReadOptions(tempDir);
    }

    private static string[] ReadOptions(string directory)
    {
        var lines = File.ReadAllLines(Path.Combine(directory, "linker-options.txt"));
        Assert.Equal("Project=dlsym", lines.FirstOrDefault());
        return lines.Skip(1).ToArray();
    }

    private static string WriteProject(string directory, string tfm, bool useMonoRuntime,
        string appDlsym = "", string outputType = "Exe")
    {
        string target = Path.Combine(FindRepoRoot(), "src/Swift.Runtime/src/build/SwiftBindings.Runtime.targets");
        string optionsFile = Path.Combine(directory, "linker-options.txt");
        string project = Path.Combine(directory, "dlsym.proj");
        File.WriteAllText(project, $"""
            <Project>
              <PropertyGroup>
                <TargetFramework>{tfm}</TargetFramework>
                <TargetPlatformIdentifier>$([MSBuild]::GetTargetPlatformIdentifier('$(TargetFramework)'))</TargetPlatformIdentifier>
              </PropertyGroup>
              <Import Project="{SecurityElement.Escape(target)}" />
              <PropertyGroup>
                <OutputType>{outputType}</OutputType>
                <AssemblyName>ConsumerApp</AssemblyName>
                <UseMonoRuntime>{useMonoRuntime.ToString().ToLowerInvariant()}</UseMonoRuntime>
              </PropertyGroup>
              <Target Name="_ParseBundlerArguments">
                {(appDlsym == "" ? "" : $"<ItemGroup><_BundlerDlsym Include=\"{SecurityElement.Escape(appDlsym)}\" /></ItemGroup>")}
              </Target>
              <Target Name="ResolveAssemblyReferences">
                <ItemGroup>
                  <ReferencePath Include="/refs/System.Runtime.dll" FrameworkReferenceName="Microsoft.NETCore.App" />
                  <ReferencePath Include="/refs/Microsoft.tvOS.dll" FrameworkReferenceName="Microsoft.tvOS" />
                  <ReferencePath Include="/packages/Swift.Runtime.dll" NuGetPackageId="SwiftBindings.Runtime" />
                  <ReferencePath Include="/packages/SwiftBindings.Apple.dll" NuGetPackageId="SwiftBindings.Apple" />
                  <ReferencePath Include="/projects/My Binding.dll" />
                </ItemGroup>
              </Target>
              <Target Name="_ComputeLinkerInputs">
                <WriteLinesToFile File="{SecurityElement.Escape(optionsFile)}" Lines="Project=$(MSBuildProjectName);@(_BundlerDlsym->'Dlsym=%(Identity)')" Overwrite="true" />
              </Target>
            </Project>
            """);
        return project;
    }

    private static void RunMsbuild(string project, string targets, string? culture = null)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (culture != null)
        {
            info.Environment["LANG"] = culture;
            info.Environment["LC_ALL"] = culture;
            info.Environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "false";
        }
        foreach (string arg in new[] { "msbuild", project, "-nologo", "-v:quiet", "-nodeReuse:false", $"-t:{targets}" })
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Runtime dlsym MSBuild fixture timed out.");
        }
        Assert.True(process.ExitCode == 0, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
    }

    private static string FindRepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "src/Swift.Runtime/src/build/SwiftBindings.Runtime.targets")))
                return directory.FullName;
        throw new InvalidOperationException("Could not locate Runtime buildTransitive targets.");
    }
}
