// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="SupplementContractEpoch"/>, the pack-time rule that every <c>lib/</c> copy of the
/// packed Apple supplement asserts the runtime contract epoch of the version being packed. The fixtures
/// are compiled supplements whose module initializer is the generator's.
/// </summary>
public class SupplementContractEpochTests
{
    static readonly byte[] Runtime = TransitionCheckTasksTests.ContractRuntime("11.0.0");

    static byte[] Supplement(int? epoch, string? argument = null) =>
        TransitionCheckTasksTests.GeneratedBinding(Runtime, epoch, "AppleSupplementRegistration", argument, ns: "Swift");

    static (string, byte[])[] Copies(byte[] image, params string[] tfms) =>
        tfms.Select(t => ($"lib/{t}/SwiftBindings.Apple.dll", image)).ToArray();

    [Fact]
    public void EveryCopyAssertingThePackEpoch_Passes()
    {
        var entries = Copies(Supplement(11000), "net10.0-ios26.0", "net10.0-macos26.0");
        Assert.Empty(SupplementContractEpoch.Violations(entries, "11.0.0"));
        Assert.Empty(SupplementContractEpoch.Violations(entries, "11.0.3-rc.1"));
    }

    [Fact]
    public void ACopyAssertingTheDevelopmentEpoch_IsRefused()
    {
        // The shape of each supplement published before 11.0 with the handshake: the generator ran unversioned.
        var entries = Copies(Supplement(11000), "net10.0-ios26.0").Concat(Copies(Supplement(0), "net10.0-tvos26.0"));
        var violation = Assert.Single(SupplementContractEpoch.Violations(entries, "11.0.0"));
        Assert.Contains("lib/net10.0-tvos26.0/SwiftBindings.Apple.dll asserts runtime contract epoch 0 (a development build), expected 11000 (11.0) for version 11.0.0", violation);
    }

    [Theory]
    // Another release's epoch.
    [InlineData(11001, "asserts runtime contract epoch 11001 (11.1), expected 11000 (11.0)")]
    // An initializer from before the handshake.
    [InlineData(null, "never calls RuntimeContract.AssertCompatible")]
    public void ACopyAssertingAnotherEpochOrNone_IsRefused(int? epoch, string expected)
    {
        var violation = Assert.Single(SupplementContractEpoch.Violations(Copies(Supplement(epoch), "net10.0-ios26.0"), "11.0.0"));
        Assert.Contains(expected, violation);
    }

    [Fact]
    public void ACopyWhoseEpochCannotBeRead_IsRefused()
    {
        var entries = Copies(Supplement(null, "global::Swift.Runtime.RuntimeContract.Version"), "net10.0-ios26.0");
        Assert.Contains("is not a constant", Assert.Single(SupplementContractEpoch.Violations(entries, "11.0.0")));
    }

    [Fact]
    public void AnAssemblyWithoutTheGeneratedInitializer_IsRefused()
    {
        var entries = Copies(TransitionCheckTasksTests.GeneratedBinding(Runtime, 11000, "Startup", ns: "Swift"), "net10.0-ios26.0");
        Assert.Contains("has no generated module initializer", Assert.Single(SupplementContractEpoch.Violations(entries, "11.0.0")));
    }

    [Fact]
    public void APackageWithNoLibCopy_IsRefused()
    {
        // A copy elsewhere in the package is not one a consumer compiles against.
        var entries = new[] { ("ref/net10.0-ios26.0/SwiftBindings.Apple.dll", Supplement(11000)) };
        Assert.Contains("has no lib/<tfm>/SwiftBindings.Apple.dll", Assert.Single(SupplementContractEpoch.Violations(entries, "11.0.0")));
    }

    [Fact]
    public void AnUnversionedPack_IsRefused()
    {
        var violations = SupplementContractEpoch.Violations(Copies(Supplement(0), "net10.0-ios26.0"), "0.0.0-dev");
        Assert.Contains(violations, v => v.Contains("has no runtime contract epoch"));
    }
}
