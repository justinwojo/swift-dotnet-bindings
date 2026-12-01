// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="ApiCompatBaselineSelector"/> — the pack-time choice of which shipped
/// <c>SwiftBindings.Runtime</c> the new pack's public surface must be additive over. The
/// load-bearing invariants: the baseline is the highest STABLE release strictly below the pack
/// version (so a removed member is caught against what consumers actually compiled against),
/// prerelease tags never serve as baselines, and a pack cannot run against itself.
/// </summary>
public class ApiCompatBaselineSelectorTests
{
    static readonly string[] ReleaseTags =
    {
        "sdk-v0.19.4", "sdk-v0.9.0", "sdk-v0.10.0", "  sdk-v0.18.0  ", "sdk-v0.19.3",
        "sdk-v0.20.0-preview.1", "sdk-v0.20.0-rc.2", "apple-v0.20.0", "apple-v26.2.8",
        "v0.19.9", "sdk-v0.19", "sdk-vlatest",
    };

    [Theory]
    [InlineData("0.20.1", "0.19.4")]
    [InlineData("0.19.4", "0.19.3")]
    [InlineData("0.19.3", "0.18.0")]
    [InlineData("0.20.0-preview.1", "0.19.4")]
    [InlineData("0.20.0+build.7", "0.19.4")]
    [InlineData("0.19.0", "0.18.0")]
    public void Select_HighestStableSdkReleaseStrictlyBelowPack(string packVersion, string expected)
    {
        Assert.Equal(expected, ApiCompatBaselineSelector.Select(ReleaseTags, packVersion));
    }

    [Fact]
    public void NoQualifyingTag_ReturnsNull_SoTheCallerFailsLoudly()
    {
        Assert.Null(ApiCompatBaselineSelector.Select(Array.Empty<string>(), "0.20.0"));
        Assert.Null(ApiCompatBaselineSelector.Select(new[] { "sdk-v0.20.0", "sdk-v0.21.0" }, "0.20.0"));
    }

    [Theory]
    [InlineData("0.20")]
    [InlineData("0.20.0.0")]
    [InlineData("latest")]
    public void MalformedPackVersion_Throws(string packVersion)
    {
        Assert.Throws<InvalidOperationException>(() => ApiCompatBaselineSelector.Select(ReleaseTags, packVersion));
    }

    [Theory]
    [InlineData("0.20.0", "0.20.0")]
    [InlineData("0.20.0-preview.1", "0.20.0")]
    [InlineData("0.20.0+build.7", "0.20.0")]
    public void ParseReleaseCore_DropsPrereleaseAndBuildSuffixes(string version, string expectedCore)
    {
        Assert.Equal(Version.Parse(expectedCore), ApiCompatBaselineSelector.ParseReleaseCore(version));
    }
}
