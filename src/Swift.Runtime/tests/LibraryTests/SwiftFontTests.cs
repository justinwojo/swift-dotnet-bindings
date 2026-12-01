// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Swift;
using Xunit;

namespace BindingsGeneration.Tests;

public class SwiftFontTests
{
    [Fact]
    public void Custom_SetsNameAndSize()
    {
        var font = SwiftFont.Custom("Helvetica", 14);
        Assert.Equal("Helvetica", font.FontName);
        Assert.Equal(14.0, font.Size);
        Assert.Equal(SwiftFontWeight.Regular, font.Weight);
        Assert.Equal(SwiftFontDesign.Default, font.Design);
        Assert.False(font.IsSystem);
    }

    [Fact]
    public void System_DefaultWeightAndDesign()
    {
        var font = SwiftFont.System(16);
        Assert.Null(font.FontName);
        Assert.Equal(16.0, font.Size);
        Assert.Equal(SwiftFontWeight.Regular, font.Weight);
        Assert.Equal(SwiftFontDesign.Default, font.Design);
        Assert.True(font.IsSystem);
    }

    [Fact]
    public void System_WithWeightAndDesign()
    {
        var font = SwiftFont.System(20, SwiftFontWeight.Bold, SwiftFontDesign.Rounded);
        Assert.Null(font.FontName);
        Assert.Equal(20.0, font.Size);
        Assert.Equal(SwiftFontWeight.Bold, font.Weight);
        Assert.Equal(SwiftFontDesign.Rounded, font.Design);
    }

    [Fact]
    public void Presets_HaveTheirExpectedSystemSizesAndWeights()
    {
        var presets = new (string Name, SwiftFont Font, double Size, SwiftFontWeight Weight)[]
        {
            ("Body", SwiftFont.Body, 17, SwiftFontWeight.Regular),
            ("Headline", SwiftFont.Headline, 17, SwiftFontWeight.Semibold),
            ("LargeTitle", SwiftFont.LargeTitle, 34, SwiftFontWeight.Regular),
            ("Title", SwiftFont.Title, 28, SwiftFontWeight.Regular),
            ("Caption", SwiftFont.Caption, 12, SwiftFontWeight.Regular),
            ("Caption2", SwiftFont.Caption2, 11, SwiftFontWeight.Regular),
        };
        foreach (var (name, font, size, weight) in presets)
        {
            Assert.True(font.IsSystem && font.Size == size && font.Weight == weight,
                $"{name}: expected a {size}-point {weight} system font, got {font}.");
        }
    }

    [Fact]
    public void FontWeightAndDesign_RetainTheirRawCodes()
    {
        Assert.Equal(0, (int)SwiftFontWeight.UltraLight);
        Assert.Equal(3, (int)SwiftFontWeight.Regular);
        Assert.Equal(5, (int)SwiftFontWeight.Semibold);
        Assert.Equal(6, (int)SwiftFontWeight.Bold);
        Assert.Equal(8, (int)SwiftFontWeight.Black);

        Assert.Equal(0, (int)SwiftFontDesign.Default);
        Assert.Equal(1, (int)SwiftFontDesign.Rounded);
        Assert.Equal(2, (int)SwiftFontDesign.Monospaced);
        Assert.Equal(3, (int)SwiftFontDesign.Serif);
    }
}
