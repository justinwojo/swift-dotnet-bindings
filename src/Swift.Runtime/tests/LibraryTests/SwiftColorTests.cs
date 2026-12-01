// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Swift;
using Xunit;

namespace BindingsGeneration.Tests;

public class SwiftColorTests
{
    [Fact]
    public void Constructor_PreservesComponentsAndDefaultsAlphaToOne()
    {
        AssertComponents("default alpha", new SwiftColor(0.5, 0.6, 0.7), (0.5, 0.6, 0.7, 1));
        AssertComponents("explicit alpha", new SwiftColor(0.1, 0.2, 0.3, 0.4), (0.1, 0.2, 0.3, 0.4));
        AssertComponents("out of range", new SwiftColor(1.5, -0.5, 2, 3), (1.5, -0.5, 2, 3));
    }

    [Fact]
    public void FromHex_ParsesRgbAndDefaultsAlphaToOne()
    {
        AssertComponents("black", SwiftColor.FromHex(0x000000), (0, 0, 0, 1));
        AssertComponents("white", SwiftColor.FromHex(0xFFFFFF), (1, 1, 1, 1));
        AssertComponents("orange", SwiftColor.FromHex(0xFF8000), (1, 128.0 / 255.0, 0, 1));
    }

    [Fact]
    public void FromHex_WithAlpha()
    {
        var color = SwiftColor.FromHex(0x1A73E8, 0.5);
        Assert.Equal(26.0 / 255.0, color.R, precision: 10);
        Assert.Equal(115.0 / 255.0, color.G, precision: 10);
        Assert.Equal(232.0 / 255.0, color.B, precision: 10);
        Assert.Equal(0.5, color.A);
    }

    [Fact]
    public void NamedColors_MatchTheRgbaPalette()
    {
        AssertComponents("White", SwiftColor.White, (1, 1, 1, 1));
        AssertComponents("Black", SwiftColor.Black, (0, 0, 0, 1));
        AssertComponents("Clear", SwiftColor.Clear, (0, 0, 0, 0));
        AssertComponents("Red", SwiftColor.Red, (1, 0, 0, 1));
        AssertComponents("Green", SwiftColor.Green, (0, 1, 0, 1));
        AssertComponents("Blue", SwiftColor.Blue, (0, 0, 1, 1));
    }

    [Fact]
    public void RecordEquality_Works()
    {
        var a = new SwiftColor(0.1, 0.2, 0.3, 0.4);
        var b = new SwiftColor(0.1, 0.2, 0.3, 0.4);
        var c = new SwiftColor(0.1, 0.2, 0.3, 0.5);
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }

    private static void AssertComponents(string name, SwiftColor color, (double, double, double, double) expected)
    {
        var actual = (color.R, color.G, color.B, color.A);
        Assert.True(actual == expected, $"{name}: expected RGBA {expected}, got {actual}.");
    }
}
