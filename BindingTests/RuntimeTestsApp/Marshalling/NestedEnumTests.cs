// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Tests nested enums, their enclosing types, and enum-typed associated values.
/// </summary>
public class NestedEnumTests : TestBase
{
    public NestedEnumTests(TestResults results) : base(results) { }

    public void TestCodecFormatValues()
    {
        // The non-frozen enum is keyed by case name.
        AssertEqual(Codec.FormatKind.Json, (Codec.FormatKind)NameKeyedCase.Of("json"), "Codec.FormatKind.Json name key");
        AssertEqual(Codec.FormatKind.Xml, (Codec.FormatKind)NameKeyedCase.Of("xml"), "Codec.FormatKind.Xml name key");
        AssertEqual(Codec.FormatKind.Binary, (Codec.FormatKind)NameKeyedCase.Of("binary"), "Codec.FormatKind.Binary name key");
    }

    public void TestSHA2VariantValues()
    {
        AssertEqual(SHA2Variant.Sha224, (SHA2Variant)NameKeyedCase.Of("sha224"), "SHA2Variant.Sha224 name key");
        AssertEqual(SHA2Variant.Sha256, (SHA2Variant)NameKeyedCase.Of("sha256"), "SHA2Variant.Sha256 name key");
        AssertEqual(SHA2Variant.Sha384, (SHA2Variant)NameKeyedCase.Of("sha384"), "SHA2Variant.Sha384 name key");
        AssertEqual(SHA2Variant.Sha512, (SHA2Variant)NameKeyedCase.Of("sha512"), "SHA2Variant.Sha512 name key");
    }

    public void TestCodecEncodingFromRawValueUtf8()
    {
        var cases = new[]
        {
            ("utf-8", Codec.EncodingKind.CaseTag.Utf8),
            ("ascii", Codec.EncodingKind.CaseTag.Ascii),
            ("latin-1", Codec.EncodingKind.CaseTag.Latin1)
        };
        foreach (var (rawValue, expectedTag) in cases)
        {
            using var encoding = Codec.EncodingKind.FromRawValue(rawValue);
            AssertNotNull(encoding, $"Codec.EncodingKind.FromRawValue({rawValue}) returns a value");
            AssertEqual(expectedTag, encoding!.Tag, $"Codec.EncodingKind.FromRawValue({rawValue}) case tag");
            AssertEqual(rawValue, encoding.RawValue.ToString(), $"Codec.EncodingKind {rawValue} raw value");
        }

        AssertNull(Codec.EncodingKind.FromRawValue("bogus"), "Codec.EncodingKind.FromRawValue(bogus) returns null");
    }

    public void TestCodecConstructionJson()
    {
        using var utf8 = Codec.EncodingKind.FromRawValue("utf-8");
        AssertNotNull(utf8, "Codec.EncodingKind.FromRawValue(utf-8) returns a value for Json");

        using (var json = new Codec(Codec.FormatKind.Json, utf8!))
        {
            AssertEqual(Codec.FormatKind.Json, json.Format, "Codec(Json, utf-8).Format");
            AssertTrue(json.GetDescribe().Contains("utf-8"), "Codec(Json, utf-8).GetDescribe() includes utf-8");
        }

        using var ascii = Codec.EncodingKind.FromRawValue("ascii");
        AssertNotNull(ascii, "Codec.EncodingKind.FromRawValue(ascii) returns a value for Xml");

        using (var xml = new Codec(Codec.FormatKind.Xml, ascii!))
        {
            AssertEqual(Codec.FormatKind.Xml, xml.Format, "Codec(Xml, ascii).Format");
        }

        using var binary = new Codec(Codec.FormatKind.Binary, utf8!);
        using var encoding = binary.Encoding;
        AssertEqual(Codec.EncodingKind.CaseTag.Utf8, encoding.Tag, "Codec(Binary, utf-8).Encoding case tag");
    }

    public void TestCompressionLevelCustom()
    {
        var none = Codec.CompressionLevel.None;
        var fast = Codec.CompressionLevel.Fast;
        var best = Codec.CompressionLevel.Best;
        using var custom = Codec.CompressionLevel.Custom(7);

        var noneTag = none.Tag;
        var fastTag = fast.Tag;
        var bestTag = best.Tag;
        var customTag = custom.Tag;
        AssertEqual(Codec.CompressionLevel.CaseTag.None, noneTag, "Codec.CompressionLevel.None case tag");
        AssertEqual(Codec.CompressionLevel.CaseTag.Fast, fastTag, "Codec.CompressionLevel.Fast case tag");
        AssertEqual(Codec.CompressionLevel.CaseTag.Best, bestTag, "Codec.CompressionLevel.Best case tag");
        AssertEqual(Codec.CompressionLevel.CaseTag.Custom, customTag, "Codec.CompressionLevel.Custom(7) case tag");
        AssertEqual(4, new[] { noneTag, fastTag, bestTag, customTag }.Distinct().Count(),
            "Codec.CompressionLevel None, Fast, Best and Custom have distinct tags");

        AssertTrue(custom.TryGetCustom(out var value), "Codec.CompressionLevel.Custom(7).TryGetCustom succeeds");
        AssertEqual(7, value, "Codec.CompressionLevel.Custom(7) extracted payload");
        AssertFalse(none.TryGetCustom(out _), "Codec.CompressionLevel.None.TryGetCustom fails");
    }

    public void TestHashAlgorithmMd5()
    {
        var md5 = HashAlgorithm.Md5;
        AssertEqual(HashAlgorithm.CaseTag.Md5, md5.Tag, "HashAlgorithm.Md5 case tag");
        AssertEqual("MD5", TestLibFunctions.DescribeAlgorithm(md5), "DescribeAlgorithm(Md5)");
        AssertFalse(md5.TryGetSha2(out _), "HashAlgorithm.Md5.TryGetSha2 fails");
        AssertFalse(md5.TryGetCustom(out _), "HashAlgorithm.Md5.TryGetCustom fails");
        AssertEqual(HashAlgorithm.CaseTag.Sha1, HashAlgorithm.Sha1.Tag, "HashAlgorithm.Sha1 case tag");
    }

    public void TestHashAlgorithmSha2AllVariants()
    {
        var cases = new[] { SHA2Variant.Sha224, SHA2Variant.Sha256, SHA2Variant.Sha384, SHA2Variant.Sha512 };
        foreach (var variant in cases)
        {
            using var algorithm = HashAlgorithm.Sha2(variant);
            AssertEqual(HashAlgorithm.CaseTag.Sha2, algorithm.Tag, $"HashAlgorithm.Sha2({variant}) case tag");
            AssertTrue(algorithm.TryGetSha2(out var extracted), $"HashAlgorithm.Sha2({variant}).TryGetSha2 succeeds");
            AssertEqual(variant, extracted, $"HashAlgorithm.Sha2({variant}) extracted variant");
        }

        using var sha256 = HashAlgorithm.Sha2(SHA2Variant.Sha256);
        AssertEqual("SHA2-1", TestLibFunctions.DescribeAlgorithm(sha256), "DescribeAlgorithm(Sha2(Sha256))");
    }

    public void TestHashAlgorithmCustom()
    {
        using (var custom = HashAlgorithm.Custom(42))
        {
            AssertEqual(HashAlgorithm.CaseTag.Custom, custom.Tag, "HashAlgorithm.Custom(42) case tag");
            AssertTrue(custom.TryGetCustom(out var rounds), "HashAlgorithm.Custom(42).TryGetCustom succeeds");
            AssertEqual(42, rounds, "HashAlgorithm.Custom(42) extracted rounds");
        }

        using var described = HashAlgorithm.Custom(99);
        AssertEqual("Custom-99", TestLibFunctions.DescribeAlgorithm(described), "DescribeAlgorithm(Custom(99))");
    }

    public void TestCreateHashAlgorithm()
    {
        using var algorithm = TestLibFunctions.CreateHashAlgorithm(SHA2Variant.Sha512);
        AssertEqual(HashAlgorithm.CaseTag.Sha2, algorithm.Tag, "CreateHashAlgorithm(Sha512) case tag");
        AssertTrue(algorithm.TryGetSha2(out var variant), "CreateHashAlgorithm(Sha512).TryGetSha2 succeeds");
        AssertEqual(SHA2Variant.Sha512, variant, "CreateHashAlgorithm(Sha512) extracted variant");
    }

    public void TestPlaybackModePlaying()
    {
        using (var playing = PlaybackMode.Playing(2.0))
        {
            AssertEqual(PlaybackMode.CaseTag.Playing, playing.Tag, "PlaybackMode.Playing(2.0) case tag");
            AssertEqual("Playing at 2.0x", TestLibFunctions.DescribePlaybackMode(playing), "DescribePlaybackMode(Playing(2.0))");
        }

        var stopped = PlaybackMode.Stopped;
        AssertEqual(PlaybackMode.CaseTag.Stopped, stopped.Tag, "PlaybackMode.Stopped case tag");
        AssertEqual("Stopped", TestLibFunctions.DescribePlaybackMode(stopped), "DescribePlaybackMode(Stopped)");
    }

    public void TestCodecAlignmentCases()
    {
        var cases = new[]
        {
            (Codec.Alignment.Left, Codec.Alignment.CaseTag.Left, "left"),
            (Codec.Alignment.Center, Codec.Alignment.CaseTag.Center, "center"),
            (Codec.Alignment.Right, Codec.Alignment.CaseTag.Right, "right")
        };
        foreach (var (alignment, tag, rawValue) in cases)
        {
            AssertEqual(tag, alignment.Tag, $"Codec.Alignment {rawValue} case tag");
            AssertEqual(rawValue, alignment.RawValue.ToString(), $"Codec.Alignment {rawValue} raw value");
        }
    }

    public void TestNestedClassRename_FullRoundTrip()
    {
        // AnimatorInfo disambiguates the nested class from the Animator property.
        using (var active = new ImageTransitionTest.AnimatorInfo(true))
        {
            AssertTrue(active != null, "ImageTransitionTest.AnimatorInfo(true) is constructible");
            AssertEqual("active", active!.GetStatus(), "ImageTransitionTest.AnimatorInfo(true).GetStatus()");

            using var activeTransition = new ImageTransitionTest(active);
            var result = activeTransition.Animator;
            AssertNotNull(result, "ImageTransitionTest(active).Animator returns a value");
        }

        using var inactive = new ImageTransitionTest.AnimatorInfo(false);
        using var inactiveTransition = new ImageTransitionTest(inactive);
        AssertEqual("Transition with inactive animator", inactiveTransition.GetDescribe(), "ImageTransitionTest(inactive).GetDescribe()");
    }
}
