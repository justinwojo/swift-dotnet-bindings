// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Tests projected option sets, their raw values, and Swift observation of synthesized operators.
/// </summary>
public class OptionSetTests : TestBase
{
    public OptionSetTests(TestResults results) : base(results) { }

    public void TestTextStyleBoldRawValue()
    {
        var bold = TextStyle.Bold;
        var italic = TextStyle.Italic;
        AssertEqual(1, bold.RawValue, "TextStyle.Bold raw value");
        AssertEqual(2, italic.RawValue, "TextStyle.Italic raw value");
        AssertEqual(4, TextStyle.Underline.RawValue, "TextStyle.Underline raw value");
        AssertEqual(8, TextStyle.Strikethrough.RawValue, "TextStyle.Strikethrough raw value");

        var otherBold = TextStyle.Bold;
        AssertTrue(bold == otherBold, "TextStyle.Bold == another Bold");
        AssertFalse(bold != otherBold, "TextStyle.Bold != another Bold is false");
        AssertTrue(bold != italic, "TextStyle.Bold != Italic");
        AssertFalse(bold == italic, "TextStyle.Bold == Italic is false");
    }

    public void TestTextStyleCustomRawValue()
    {
        var empty = new TextStyle(0);
        AssertEqual(0, empty.RawValue, "TextStyle(0) raw value");

        var bold = TextStyle.Bold;
        var italic = TextStyle.Italic;
        AssertEqual("bold", TestLibFunctions.DescribeTextStyle(bold), "DescribeTextStyle(Bold)");
        AssertEqual("italic", TestLibFunctions.DescribeTextStyle(italic), "DescribeTextStyle(Italic)");

        var combined = new TextStyle(bold.RawValue | italic.RawValue);
        AssertEqual(bold.RawValue | italic.RawValue, combined.RawValue, "TextStyle constructed from Bold and Italic raw bits");
        AssertEqual("bold, italic", TestLibFunctions.DescribeTextStyle(combined), "DescribeTextStyle constructed from Bold and Italic raw bits");
    }

    public void TestImageRequestOptionsDisableCacheRawValue()
    {
        var disableCache = ImageRequest.OptionsInfo.DisableCache;
        var lowPriority = ImageRequest.OptionsInfo.LowPriority;
        AssertEqual(1, disableCache.RawValue, "ImageRequest.OptionsInfo.DisableCache raw value");
        AssertEqual(2, ImageRequest.OptionsInfo.ReturnCached.RawValue, "ImageRequest.OptionsInfo.ReturnCached raw value");
        AssertEqual(4, lowPriority.RawValue, "ImageRequest.OptionsInfo.LowPriority raw value");

        var otherDisableCache = ImageRequest.OptionsInfo.DisableCache;
        AssertTrue(disableCache == otherDisableCache, "ImageRequest.OptionsInfo.DisableCache == another DisableCache");
        AssertTrue(disableCache != lowPriority, "ImageRequest.OptionsInfo.DisableCache != LowPriority");
    }

    public void TestImageRequestConstruction()
    {
        var disableCache = ImageRequest.OptionsInfo.DisableCache;
        var request = new ImageRequest(disableCache);
        AssertEqual(disableCache.RawValue, request.Options.RawValue, "ImageRequest(DisableCache).Options initial raw value");

        var lowPriority = ImageRequest.OptionsInfo.LowPriority;
        request.Options = lowPriority;
        AssertEqual(lowPriority.RawValue, request.Options.RawValue, "ImageRequest.Options raw value after setting LowPriority");
    }

    // Swift observes the option membership of each synthesized C# bitwise operation.
    public void TestTextStyleUnionOperatorRoundTripsThroughSwift()
    {
        var combined = TextStyle.Bold | TextStyle.Italic;
        AssertEqual("bold, italic", TestLibFunctions.DescribeTextStyle(combined), "DescribeTextStyle(Bold | Italic)");
        AssertTrue(combined.Contains(TextStyle.Bold), "TextStyle.Bold | Italic contains Bold");
        AssertTrue(combined.Contains(TextStyle.Italic), "TextStyle.Bold | Italic contains Italic");
        AssertFalse(combined.Contains(TextStyle.Underline), "TextStyle.Bold | Italic omits Underline");
        AssertTrue(combined.Contains(combined), "TextStyle.Bold | Italic contains itself");
    }

    public void TestTextStyleIntersectionOperatorRoundTripsThroughSwift()
    {
        var left = TextStyle.Bold | TextStyle.Italic;
        var right = TextStyle.Italic | TextStyle.Underline;
        AssertEqual("italic", TestLibFunctions.DescribeTextStyle(left & right),
            "DescribeTextStyle((Bold | Italic) & (Italic | Underline))");
        AssertEqual("bold, underline", TestLibFunctions.DescribeTextStyle(left ^ right),
            "DescribeTextStyle((Bold | Italic) ^ (Italic | Underline))");
        AssertEqual("italic, underline, strikethrough", TestLibFunctions.DescribeTextStyle(~TextStyle.Bold),
            "DescribeTextStyle(~Bold)");
    }

    public void TestAccessFlagsUnionRoundTripsThroughSwift()
    {
        // AccessFlags stores a UInt8, so complement must wrap back to a byte.
        var readWrite = AccessFlags.Read | AccessFlags.Write;
        AssertEqual("read, write", TestLibFunctions.DescribeAccessFlags(readWrite), "DescribeAccessFlags(Read | Write)");

        var complement = ~AccessFlags.Read;
        AssertEqual((byte)0xFE, complement.RawValue, "AccessFlags ~Read wraps to a byte");
        AssertFalse(complement.Contains(AccessFlags.Read), "AccessFlags ~Read omits Read");
        AssertTrue(complement.Contains(AccessFlags.Write), "AccessFlags ~Read contains Write");
        AssertEqual("write, execute", TestLibFunctions.DescribeAccessFlags(complement), "DescribeAccessFlags(~Read)");

        var all = AccessFlags.Read | AccessFlags.Write | AccessFlags.Execute;
        var withoutExecute = all & ~AccessFlags.Execute;
        AssertTrue(withoutExecute.Contains(AccessFlags.Read), "AccessFlags all & ~Execute contains Read");
        AssertTrue(withoutExecute.Contains(AccessFlags.Write), "AccessFlags all & ~Execute contains Write");
        AssertFalse(withoutExecute.Contains(AccessFlags.Execute), "AccessFlags all & ~Execute omits Execute");
        AssertEqual("read, write", TestLibFunctions.DescribeAccessFlags(withoutExecute), "DescribeAccessFlags(all & ~Execute)");
    }

    public void TestPermissionMaskUnionOverPlatformWidthRawValue()
    {
        // PermissionMask uses Swift Int for its raw value and constructor.
        var mask = PermissionMask.ReadData | PermissionMask.Share;
        AssertTrue(mask.Contains(PermissionMask.ReadData), "PermissionMask ReadData | Share contains ReadData");
        AssertTrue(mask.Contains(PermissionMask.Share), "PermissionMask ReadData | Share contains Share");
        AssertFalse(mask.Contains(PermissionMask.WriteData), "PermissionMask ReadData | Share omits WriteData");
        AssertEqual("readData, share", TestLibFunctions.DescribePermissionMask(mask), "DescribePermissionMask(ReadData | Share)");
    }

    public void TestPermissionMaskComplementAndIntersection()
    {
        var all = PermissionMask.ReadData | PermissionMask.WriteData | PermissionMask.Share;
        var withoutShare = all & ~PermissionMask.Share;
        AssertTrue(withoutShare.Contains(PermissionMask.ReadData), "PermissionMask all & ~Share contains ReadData");
        AssertFalse(withoutShare.Contains(PermissionMask.Share), "PermissionMask all & ~Share omits Share");
        AssertEqual("readData, writeData", TestLibFunctions.DescribePermissionMask(withoutShare),
            "DescribePermissionMask((ReadData | WriteData | Share) & ~Share)");
    }
}
