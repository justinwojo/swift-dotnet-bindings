// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="RuntimePackageLayout"/>, the pack-time rule that the
/// <c>SwiftBindings.Runtime</c> nupkg hands a consuming app no content: no package content and no
/// bundle resource embedded in an Apple-TFM assembly. The generator's module databases once shipped
/// both ways, so every app bundled them and a package consumer warned MT7154 for each.
/// </summary>
public class RuntimePackageLayoutTests
{
    static readonly string[] Assemblies =
    {
        "lib/net10.0/Swift.Runtime.dll",
        "lib/net10.0-ios26.0/Swift.Runtime.dll",
        "lib/net10.0-macos26.0/Swift.Runtime.dll",
    };

    static readonly string[] Shipped =
    {
        "SwiftBindings.Runtime.nuspec", "README.md",
        "buildTransitive/SwiftBindings.Runtime.targets",
        "lib/net10.0-ios26.0/SwiftBindingsRuntime.xcframework/Info.plist",
        "lib/net10.0-ios26.0/Swift.Runtime.xml",
    };

    // What every assembly embeds on purpose: the trimmer's descriptor and the transition manifest.
    static IEnumerable<string> OwnResources(string _) =>
        ["ILLink.Descriptors.xml", "Swift.Runtime.HandWritten.swift-transition-manifest.json"];

    [Fact]
    public void NoContentAndNoBundleResources_Passes()
    {
        Assert.Empty(RuntimePackageLayout.Violations([.. Shipped, .. Assemblies], OwnResources));
    }

    [Fact]
    public void ModuleDatabasesPackedAsContent_AreNamed()
    {
        var violations = RuntimePackageLayout.Violations(
            [.. Shipped, .. Assemblies, "content/Swift/SwiftDatabase.xml", "contentFiles/any/net10.0-ios26.0/Swift/SwiftDatabase.xml"],
            OwnResources);

        Assert.Equal(2, violations.Count);
        Assert.Contains(violations, v => v.Contains("'content/Swift/SwiftDatabase.xml'", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("'contentFiles/any/net10.0-ios26.0/Swift/SwiftDatabase.xml'", StringComparison.Ordinal));
    }

    [Fact]
    public void BundleResourcesEmbeddedInAppleAssemblies_AreNamed()
    {
        // The manifest resource names the iOS and macOS workloads give a library's Content item.
        IEnumerable<string> Resources(string assembly) => assembly switch
        {
            "lib/net10.0-ios26.0/Swift.Runtime.dll" => [.. OwnResources(assembly), "__monotouch_content_Swift_sSwiftDatabase.xml"],
            "lib/net10.0-macos26.0/Swift.Runtime.dll" => [.. OwnResources(assembly), "__xammac_content_Swift_sSwiftDatabase.xml"],
            _ => OwnResources(assembly),
        };

        var violations = RuntimePackageLayout.Violations([.. Shipped, .. Assemblies], Resources);

        Assert.Equal(2, violations.Count);
        Assert.Contains(violations, v => v.Contains("'lib/net10.0-ios26.0/Swift.Runtime.dll' embeds the bundle resource '__monotouch_content_Swift_sSwiftDatabase.xml'", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("'lib/net10.0-macos26.0/Swift.Runtime.dll' embeds the bundle resource '__xammac_content_Swift_sSwiftDatabase.xml'", StringComparison.Ordinal));
    }

    [Fact]
    public void APackageWithNoRuntimeAssembly_FailsRatherThanPassingUnread()
    {
        var read = new List<string>();
        var violations = RuntimePackageLayout.Violations(Shipped, a => { read.Add(a); return OwnResources(a); });

        Assert.Empty(read);
        Assert.Single(violations);
        Assert.Contains("no lib/<tfm>/Swift.Runtime.dll", violations[0], StringComparison.Ordinal);
    }
}
