// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace BindingsGeneration.Tests
{
    /// <summary>
    /// A binding project in a repository that uses Central Package Management restores and packs.
    /// The SDK adds the <c>SwiftBindings.Runtime</c> and <c>SwiftBindings.Apple</c> references
    /// itself, with versions, and under CPM a <c>PackageReference</c> that carries a version is
    /// NU1008 unless it is implicitly defined. The packed nuspec must still carry the bounded
    /// Runtime range and the Apple floor, since that is what keeps consumers inside a minor.
    /// </summary>
    /// <remarks>
    /// Hermetic: stub packages in a per-test feed, a <c>&lt;clear /&gt;</c> NuGet.config and a
    /// per-test packages folder, so neither nuget.org nor the machine's global cache is touched.
    /// </remarks>
    public sealed class CentralPackageManagementRestoreTests : IDisposable
    {
        private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"swift-cpm-restore-{Guid.NewGuid():N}");

        public CentralPackageManagementRestoreTests() => Directory.CreateDirectory(_tempDir);

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); }
            catch { /* best-effort cleanup */ }
        }

        [Fact]
        public void BindingProjectUnderCentralPackageManagement_RestoresAndPacksTheBoundedRanges()
        {
            var feed = Path.Combine(_tempDir, "feed");
            WriteStubPackage("SwiftBindings.Runtime", "0.0.0-dev", feed);
            WriteStubPackage("SwiftBindings.Apple", "0.0.0-dev", feed);
            var project = Path.Combine(_tempDir, "app", "Binding.csproj");
            Directory.CreateDirectory(Path.GetDirectoryName(project)!);
            var dir = Path.GetDirectoryName(project)!;
            File.WriteAllText(Path.Combine(dir, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(dir, "Directory.Build.targets"), "<Project />");
            File.WriteAllText(Path.Combine(dir, "Directory.Packages.props"), """
                <Project>
                  <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(dir, "NuGet.config"), $"""
                <?xml version="1.0" encoding="utf-8"?>
                <configuration>
                  <packageSources><clear /><add key="local" value="{feed}" /></packageSources>
                </configuration>
                """);
            var sdkProps = Path.Combine(FindRepoRoot(), "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.props");
            // The real SDK props, with the plain .NET targets: restore and pack are what is under
            // test, not the Apple build the SDK's own targets drive (Sdk.props registers the SDK's
            // per-TFM pack hook, stubbed here). The project targets the running SDK's own framework,
            // whose reference pack ships inside the SDK: the feed is cleared, so the reference pack of
            // an older framework, which would have to be downloaded, cannot restore.
            File.WriteAllText(project, $"""
                <Project>
                  <Import Project="{sdkProps}" />
                  <PropertyGroup>
                    <TargetFramework>net$(BundledNETCoreAppTargetFrameworkVersion)</TargetFramework>
                    <PackageId>Example.Binding</PackageId>
                    <Version>1.0.0</Version>
                    <Authors>test</Authors>
                  </PropertyGroup>
                  <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
                  <Target Name="_ConfigureSwiftBindingPack" />
                </Project>
                """);
            var packages = Path.Combine(_tempDir, "packages");
            var output = Path.Combine(_tempDir, "out");

            var restore = Run($"restore \"{project}\" --packages \"{packages}\" --nologo");
            Assert.True(restore.ExitCode == 0, "CPM restore of a binding project failed:\n" + restore.Output);
            Assert.DoesNotContain("NU1008", restore.Output);

            var pack = Run($"pack \"{project}\" --no-restore -o \"{output}\" --nologo -p:RestorePackagesPath=\"{packages}\"");
            Assert.True(pack.ExitCode == 0, "Pack failed:\n" + pack.Output);
            using var nupkg = ZipFile.OpenRead(Path.Combine(output, "Example.Binding.1.0.0.nupkg"));
            using var nuspecStream = nupkg.GetEntry("Example.Binding.nuspec")!.Open();
            var dependencies = XDocument.Load(nuspecStream).Descendants()
                .Where(e => e.Name.LocalName == "dependency")
                .ToDictionary(e => (string)e.Attribute("id")!, e => (string)e.Attribute("version")!);
            Assert.Equal("[0.0.0-dev, 0.1.0)", dependencies["SwiftBindings.Runtime"]);
            Assert.Equal("0.0.0-dev", dependencies["SwiftBindings.Apple"]);
        }

        private static void WriteStubPackage(string id, string version, string feed)
        {
            Directory.CreateDirectory(feed);
            using var package = ZipFile.Open(Path.Combine(feed, $"{id}.{version}.nupkg"), ZipArchiveMode.Create);
            using (var nuspec = new StreamWriter(package.CreateEntry($"{id}.nuspec").Open()))
                nuspec.Write($"""
                    <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
                      <metadata>
                        <id>{id}</id>
                        <version>{version}</version>
                        <authors>test</authors>
                        <description>CPM restore fixture</description>
                      </metadata>
                    </package>
                    """);
            package.CreateEntry("lib/net10.0/_._");
        }

        private static (int ExitCode, string Output) Run(string arguments)
        {
            var psi = new ProcessStartInfo("dotnet", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var process = Process.Start(psi)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(180_000))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("dotnet " + arguments);
            }
            return (process.ExitCode, stdout.GetAwaiter().GetResult() + "\n" + stderr.GetAwaiter().GetResult());
        }

        private static string FindRepoRoot()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "src", "Swift.Bindings.Sdk", "Sdk", "Sdk.props")))
                    return directory.FullName;
            throw new InvalidOperationException("Could not locate the repository root.");
        }
    }
}
