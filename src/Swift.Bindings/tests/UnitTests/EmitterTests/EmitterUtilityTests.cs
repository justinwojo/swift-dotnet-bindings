// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for EmitterUtility — DeterministicHash8 and FindLastTopLevelComma.
/// </summary>
public class EmitterUtilityTests
{
    #region DeterministicHash8 Tests

    [Fact]
    public void DeterministicHash8_ProducesStableDistinctHexHashes()
    {
        const string handle = "TestModule.Loader.handle";
        var first = EmitterUtility.DeterministicHash8(handle);
        var second = EmitterUtility.DeterministicHash8("TestModule.Loader.process");

        Assert.Equal(first, EmitterUtility.DeterministicHash8(handle));
        Assert.NotEqual(first, second);
        Assert.Matches("^[0-9A-F]{8}$", first);
        Assert.Matches("^[0-9A-F]{8}$", second);
    }

    [Fact]
    public void DeterministicHash8_EmptyString_DoesNotThrow()
    {
        var hash = EmitterUtility.DeterministicHash8("");

        Assert.Equal(8, hash.Length);
        Assert.True(hash.All(c => "0123456789ABCDEF".Contains(c)));
    }

    #endregion

    #region FindLastTopLevelComma Tests

    [Theory]
    [InlineData("<int, string, void>", 12)]
    [InlineData("<SwiftOptional<int>, void>", 19)]
    [InlineData("<Dict<string, int>, void>", 18)]
    [InlineData("<void>", -1)]
    public void FindLastTopLevelComma_SelectsOnlyTheLastOuterComma(string input, int expected)
    {
        Assert.Equal(expected, EmitterUtility.FindLastTopLevelComma(input, input.Length - 1));
    }

    #endregion
}
