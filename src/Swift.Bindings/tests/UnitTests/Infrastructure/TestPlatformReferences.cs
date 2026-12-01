// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;

namespace BindingsGeneration.Tests;

internal static class TestPlatformReferences
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> HostReferences =
        new(() => ReadReferences(include: static _ => true));

    private static readonly Lazy<ImmutableArray<MetadataReference>> FrameworkReferences =
        new(() =>
        {
            var directory = RuntimeEnvironment.GetRuntimeDirectory();
            return ReadReferences(path => path.StartsWith(directory, StringComparison.Ordinal));
        });

    public static ImmutableArray<MetadataReference> Host => HostReferences.Value;
    public static ImmutableArray<MetadataReference> Framework => FrameworkReferences.Value;

    private static ImmutableArray<MetadataReference> ReadReferences(Func<string, bool> include) =>
        ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(path) && include(path))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToImmutableArray();
}
