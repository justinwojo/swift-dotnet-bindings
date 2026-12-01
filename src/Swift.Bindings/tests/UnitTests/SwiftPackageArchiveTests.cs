// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// `nuke fetch` archives a package-only library by declaring its product dynamic, because the
/// MACH_O_TYPE=mh_dylib override links the package's object-file target without libSystem. The
/// declaration is appended to the manifest and proven by SwiftPM's own reading of it.
/// </summary>
public class SwiftPackageArchiveTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "spm-archive-" + Guid.NewGuid().ToString("N"));

    public SwiftPackageArchiveTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void AppendDynamicProductDeclaration_SwiftPmReadsOnlyTheSelectedProductAsDynamic()
    {
        const string original = """
            // swift-tools-version:5.7
            import PackageDescription

            /* .library(name: "Player", type: /* static, for now */ .static, targets: ["Player"]), */
            func linkage() -> Product.Library.LibraryType? { .static }
            let productName = "Player"
            let manifest = Package(
                name: "Player",
                products: [
                    .library(name: productName, type: linkage(), targets: [productName]),
                    .library(name: "PlayerExtras", type: nil, targets: ["PlayerExtras"]),
                    .library(name: "StaticExtras", type: Product.Library.LibraryType.static, targets: ["PlayerExtras"]),
                ],
                targets: [.target(name: "Player"), .target(name: "PlayerExtras")]
            )
            """;
        var patched = SwiftPackageArchive.AppendDynamicProductDeclaration(original, "Player");
        Assert.StartsWith(original, patched);
        WritePackage(patched);

        var dump = DumpPackage();
        var products = new[]
        {
            ("Player", "dynamic"), ("PlayerExtras", "automatic"), ("StaticExtras", "static"),
        };
        Assert.All(products, item =>
        {
            var (product, expected) = item;
            var actual = SwiftPackageArchive.LibraryTypeOf(dump, product);
            Assert.True(actual == expected, $"{product}: expected {expected}, got {actual}");
        });
    }

    [Fact]
    public void LibraryTypeOf_AnUndeclaredProductIsAbsent()
    {
        Assert.Null(SwiftPackageArchive.LibraryTypeOf("""{"products":[{"name":"Other","type":{"library":["automatic"]}}]}""", "Player"));
        Assert.Null(SwiftPackageArchive.LibraryTypeOf("""{"products":[{"name":"Player","type":{"executable":null}}]}""", "Player"));
    }

    [Theory]
    [InlineData("let manifest = PackageDescription.Package(name: \"P\")", "manifest")]
    [InlineData("/*\nlet wrong = Package(name: \"P\")\n*/\nlet package = Package(name: \"P\")", "package")]
    [InlineData("// let wrong = Package(name: \"P\")\nlet pkg: Package = .init(name: \"P\")", "pkg")]
    [InlineData("let opening = \"/*\"\nlet manifest = Package(name: \"P\")\n/* note */", "manifest")]
    [InlineData("let manifest = Package(name: \"P\")\nfunc helper() {\n    let package = Package(name: \"Q\")\n}", "manifest")]
    [InlineData("/*\nlet wrong = Package(name: \"P\")\n*/\nlet manifest = Package(name: \"P\")", "manifest")]
    [InlineData("/* outer /* nested */\nlet wrong = Package(name: \"P\")\n*/\nlet manifest = Package(name: \"P\")", "manifest")]
    [InlineData("let note = \"\"\"\n/*\n\"\"\"\nlet manifest = Package(name: \"P\")", "manifest")]
    [InlineData("let note = #\"\\\"/*\"#\nlet manifest = Package(name: \"P\")", "manifest")]
    [InlineData("let note = #\"a\\#\"#/* b\"#\nlet manifest = Package(name: \"P\")", "manifest")]
    [InlineData("let note = \"\\(\"/*\")\"\nlet manifest = Package(name: \"P\")", "manifest")]
    [InlineData("let note = #\"\\#(f(\"/*\"))\"#\nlet manifest = Package(name: \"P\")", "manifest")]
    [InlineData("let note = \"\\(1 /* ( */)\"\nlet manifest = Package(name: \"P\")", "manifest")]
    public void PackageVariableName_ReadsTheBindingOutsideComments(string manifest, string expected)
        => Assert.Equal(expected, SwiftPackageArchive.PackageVariableName(manifest));

    [Fact]
    public void AppendDynamicProductDeclaration_EscapesTheProductName()
    {
        var patched = SwiftPackageArchive.AppendDynamicProductDeclaration("", "Pla\"y\\er");
        Assert.Contains("product.name == \"Pla\\\"y\\\\er\"", patched);
    }

    void WritePackage(string manifest)
    {
        File.WriteAllText(Path.Combine(_dir, "Package.swift"), manifest);
        foreach (var target in new[] { "Player", "PlayerExtras" })
        {
            Directory.CreateDirectory(Path.Combine(_dir, "Sources", target));
            File.WriteAllText(Path.Combine(_dir, "Sources", target, "a.swift"), "public func f() {}\n");
        }
    }

    string DumpPackage()
    {
        var psi = new System.Diagnostics.ProcessStartInfo("xcrun", "swift package dump-package")
        {
            WorkingDirectory = _dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var process = System.Diagnostics.Process.Start(psi)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"dump-package failed: {stderr.Result}");
        return stdout;
    }

    [Fact]
    public void IsPackageBuild_OnlyAManifestAtTheRoot()
    {
        Assert.False(SwiftPackageArchive.IsPackageBuild(_dir, project: null));
        File.WriteAllText(Path.Combine(_dir, "Package.swift"), "let package = Package(name: \"Player\")\n");
        // An example app's project below the root is not what xcodebuild builds.
        Directory.CreateDirectory(Path.Combine(_dir, "Example", "Example.xcodeproj"));
        Assert.True(SwiftPackageArchive.IsPackageBuild(_dir, project: null));
        Assert.False(SwiftPackageArchive.IsPackageBuild(_dir, project: "Player.xcodeproj"));
        Directory.CreateDirectory(Path.Combine(_dir, "Player.xcodeproj"));
        Assert.False(SwiftPackageArchive.IsPackageBuild(_dir, project: null));
    }

    [Fact]
    public void Manifests_IncludeVersionSpecificVariantsOnly()
    {
        foreach (var name in new[] { "Package.swift", "Package@swift-5.9.swift", "PackageHelpers.swift" })
            File.WriteAllText(Path.Combine(_dir, name), "");
        var names = SwiftPackageArchive.Manifests(_dir);
        Assert.Equal(new[] { "Package.swift", "Package@swift-5.9.swift" }, names.Select(Path.GetFileName));
    }
}
