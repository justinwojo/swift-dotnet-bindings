// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The layout rule of the <c>SwiftBindings.Runtime</c> nupkg: it hands a consuming app no content
/// files, neither as package content nor as bundle resources embedded in its assemblies.
/// </summary>
/// <remarks>
/// The runtime's built-in module databases (<c>Swift/*Database.xml</c>) are generator input. A
/// <c>Content</c> item packs under <c>content/</c> and <c>contentFiles/any/&lt;tfm&gt;/</c>, which
/// NuGet adds to the consuming project, and on an Apple TFM the same item is also embedded in the
/// library as a bundle resource the app build extracts. A consumer then bundled every database it
/// never reads, and a package consumer got each twice and warned MT7154 per file. Kept
/// dependency-free (no Nuke types) so it can be link-compiled into the unit-test project.
/// </remarks>
public static class RuntimePackageLayout
{
    /// <summary>The runtime assembly's file name in the package's <c>lib/&lt;tfm&gt;/</c> folders.</summary>
    public const string AssemblyName = "Swift.Runtime.dll";

    // The Apple workloads' manifest-resource names for a library's bundle resources: content
    // (iOS, tvOS, Mac Catalyst; macOS), and the page and item kinds the same tasks embed.
    static readonly string[] BundleResourcePrefixes =
        ["__monotouch_content_", "__monotouch_page_", "__monotouch_item_", "__xammac_content_", "__xammac_page_", "__xammac_item_"];

    /// <summary>
    /// Returns one line per violation in the given nupkg entry names (forward-slash paths as a zip
    /// reports them), reading each <c>lib/&lt;tfm&gt;/Swift.Runtime.dll</c>'s manifest resource names
    /// through <paramref name="manifestResourcesOf"/>; empty when the package ships no content and
    /// no assembly embeds a bundle resource. A package with no runtime assembly is a violation, so
    /// the check cannot pass without reading one.
    /// </summary>
    public static IReadOnlyList<string> Violations(IEnumerable<string> entryNames, Func<string, IEnumerable<string>> manifestResourcesOf)
    {
        var entries = entryNames.ToList();
        var violations = new List<string>();

        foreach (var entry in entries.Where(e => e.StartsWith("content/", StringComparison.Ordinal) || e.StartsWith("contentFiles/", StringComparison.Ordinal)))
            violations.Add($"'{entry}' is package content, which NuGet adds to every consuming project");

        var assemblies = entries
            .Where(e => e.StartsWith("lib/", StringComparison.Ordinal)
                        && e.EndsWith("/" + AssemblyName, StringComparison.Ordinal)
                        && e.Count(c => c == '/') == 2)
            .ToList();
        if (assemblies.Count == 0)
            violations.Add($"no lib/<tfm>/{AssemblyName} was found to check for embedded bundle resources");
        foreach (var assembly in assemblies)
        {
            foreach (var resource in manifestResourcesOf(assembly))
            {
                if (BundleResourcePrefixes.Any(p => resource.StartsWith(p, StringComparison.Ordinal)))
                    violations.Add($"'{assembly}' embeds the bundle resource '{resource}', which every consuming app extracts into its bundle");
            }
        }

        return violations;
    }
}
