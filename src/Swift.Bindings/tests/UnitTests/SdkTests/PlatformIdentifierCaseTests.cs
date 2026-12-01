// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Apple target frameworks are case-insensitive (<c>net10.0-macOS</c> is <c>net10.0-macos</c>), and
/// the SDK's own platform detection treats them so. Every platform decision the shipped targets
/// make, in the Runtime package and in the consumer targets the generator emits, must agree: a
/// hand-written mixed-case TFM must embed the runtime framework, deepen Mac frameworks, run the
/// consumer transition check and keep the UIKit-only bridge off native macOS exactly as the
/// lower-case spelling does. The fixtures set <c>TargetPlatformIdentifier</c> the way the .NET SDK
/// does, from the TFM as written.
/// </summary>
public sealed class PlatformIdentifierCaseTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "swift-tpi-case-" + Guid.NewGuid().ToString("N"));

    public PlatformIdentifierCaseTests() => Directory.CreateDirectory(tempDir);

    public void Dispose()
    {
        try { Directory.Delete(tempDir, recursive: true); }
        catch { /* best-effort cleanup */ }
    }

    [Theory]
    [InlineData("net10.0-macos", "SwiftBindingsRuntime", "true", "false")]
    [InlineData("net10.0-macOS", "SwiftBindingsRuntime", "true", "false")]
    [InlineData("net10.0-MacCatalyst", "SwiftBindingsRuntime", "true", "true")]
    [InlineData("net10.0-iOS", "SwiftBindingsRuntime", "", "true")]
    [InlineData("net10.0-tvOS", "SwiftBindingsRuntime", "", "true")]
    [InlineData("net10.0", "", "", "false")]
    public void RuntimeTargets_DecidePlatformCaseInsensitively(
        string tfm, string nativeReference, string deepensMacFrameworks, string checksTransitions)
    {
        // The packaged layout: buildTransitive/*.targets beside native/SwiftBindingsRuntime.xcframework.
        var package = Path.Combine(tempDir, "package");
        var build = Directory.CreateDirectory(Path.Combine(package, "buildTransitive")).FullName;
        Directory.CreateDirectory(Path.Combine(package, "native", "SwiftBindingsRuntime.xcframework"));
        var source = Path.Combine(FindRepoRoot(), "src", "Swift.Runtime", "src", "build");
        foreach (var file in new[] { "SwiftBindings.Runtime.targets", "SwiftBindings.MacFrameworkAnatomy.targets" })
            File.Copy(Path.Combine(source, file), Path.Combine(build, file), overwrite: true);

        var project = Path.Combine(tempDir, "App.proj");
        File.WriteAllText(project, $"""
            <Project>
              <PropertyGroup>
                <TargetFramework>{tfm}</TargetFramework>
                <TargetPlatformIdentifier>$([MSBuild]::GetTargetPlatformIdentifier('$(TargetFramework)'))</TargetPlatformIdentifier>
                <OutputType>Exe</OutputType>
                <UseMonoRuntime>true</UseMonoRuntime>
                <Configuration>Debug</Configuration>
              </PropertyGroup>
              <Import Project="{SecurityElement.Escape(Path.Combine(build, "SwiftBindings.Runtime.targets"))}" />
              <Target Name="Probe" DependsOnTargets="_SwiftBindingsResolveTransitionCheckEngine">
                <Message Importance="high" Text="NATIVE=[@(NativeReference->'%(Filename)')] DEEPEN=[$(_SwiftBindingsMacFrameworkAnatomyApplies)] CHECK=[$(_SwiftTransitionCheckPlatform)]" />
              </Target>
            </Project>
            """);

        var output = RunMsbuild(project, "Probe");
        Assert.Contains($"NATIVE=[{nativeReference}] DEEPEN=[{deepensMacFrameworks}] CHECK=[{checksTransitions}]", output);
    }

    [Theory]
    [InlineData("net10.0-macos", false)]
    [InlineData("net10.0-macOS", false)]
    [InlineData("net10.0-MACOS26.0", false)]
    [InlineData("net10.0-maccatalyst", true)]
    [InlineData("net10.0-MacCatalyst", true)]
    [InlineData("net10.0-iOS", true)]
    public void EmittedConsumerTargets_KeepTheBridgeOffNativeMacOSInAnyCase(string consumerTfm, bool expectsBridge)
    {
        // The UIKit-only bridge's macOS slice is an empty Mach-O: referencing it fails a native
        // macOS app with MT158. Both emitted consumer targets must exclude it for every spelling.
        foreach (var projectReference in new[] { false, true })
        {
            // The packaged layout: buildTransitive/<tfm>/{PackageId}.targets resolves the bridge at
            // ../../native/<tfm>/; the ProjectReference targets resolve it beside themselves.
            var pi = PlatformInfoFactory.Create(ApplePlatform.macOS);
            var root = Path.Combine(tempDir, projectReference ? "projectref" : "package");
            var dir = Directory.CreateDirectory(Path.Combine(root, "buildTransitive", pi.PackTfm)).FullName;
            ConsumerTargetsEmitter.Emit(new ConsumerTargetsEmitterOptions
            {
                OutputDirectory = dir,
                ModuleName = "Example",
                PackageId = "Example.Swift.MacOS",
                EffectiveMinimumOSVersion = "12.0",
                HasWrapperXCFramework = false,
                HasBridgeXCFramework = true,
                PlatformInfo = pi,
            }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Directory.CreateDirectory(projectReference
                ? Path.Combine(dir, "ExampleBridge.xcframework")
                : Path.Combine(root, pi.NativePackRoot, "ExampleBridge.xcframework"));
            var targets = Path.Combine(dir, "Example.Swift.MacOS" + (projectReference ? ".ProjectReference.targets" : ".targets"));

            var project = Path.Combine(root, "Consumer.proj");
            File.WriteAllText(project, $"""
                <Project>
                  <PropertyGroup>
                    <TargetFramework>{consumerTfm}</TargetFramework>
                    <TargetPlatformIdentifier>$([MSBuild]::GetTargetPlatformIdentifier('$(TargetFramework)'))</TargetPlatformIdentifier>
                  </PropertyGroup>
                  <Import Project="{SecurityElement.Escape(targets)}" />
                  <Target Name="ResolveProjectReferences" />
                  <Target Name="ResolveNativeReferences" />
                  <Target Name="Probe" DependsOnTargets="ResolveNativeReferences">
                    <Message Importance="high" Text="BRIDGE=[@(NativeReference->WithMetadataValue('Filename', 'ExampleBridge')->'%(Filename)')]" />
                  </Target>
                </Project>
                """);
            var output = RunMsbuild(project, "Probe");
            Assert.Contains(expectsBridge ? "BRIDGE=[ExampleBridge]" : "BRIDGE=[]", output);
        }
    }

    private static string RunMsbuild(string project, string target)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "msbuild", project, "-nologo", "-v:n", $"-t:{target}" })
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("MSBuild fixture timed out.");
        }
        var output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
        Assert.True(process.ExitCode == 0, output);
        return output;
    }

    private static string FindRepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "src/Swift.Runtime/src/build/SwiftBindings.Runtime.targets")))
                return directory.FullName;
        throw new InvalidOperationException("Could not locate the repository root.");
    }
}
