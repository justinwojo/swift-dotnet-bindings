// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Pins the ABI width-consistency contract between the two enum-tag transport helpers:
/// <see cref="EnumHandler.GetCSharpEnumUnderlyingType"/> (the C# P/Invoke parameter/return
/// type) and <see cref="CdeclParamMapper.GetSwiftRawValueType"/> (the Swift <c>@_cdecl</c>
/// wrapper parameter/return type). For the SAME enum raw-value-type input, both sides must
/// describe a scalar of the SAME byte width — otherwise the C# caller and the Swift wrapper
/// disagree on the size of the value crossing the boundary.
///
/// Regression guard for the latent <c>int</c>↔<c>Int</c> mismatch on tag-only (no-raw-value)
/// enums: C# emitted 32-bit <c>int</c> while the Swift wrapper declared pointer-width <c>Int</c>
/// (64-bit). It only survived because arm64 zero-extends a 32-bit argument register into the
/// 64-bit one; on a spilled argument or a differently-sized convention it would corrupt the
/// call frame. The two helpers must agree by construction.
/// </summary>
public class EnumAbiWidthConsistencyTests
{
    // Exact scalar types pin signedness and width on each side independently. The tag-only
    // transport uses 32 bits; tuple metadata without a known raw type uses NSInteger width.
    [Theory]
    [InlineData("Int8", "sbyte", "Swift.Int8", "sbyte")]
    [InlineData("UInt8", "byte", "Swift.UInt8", "byte")]
    [InlineData("Int16", "short", "Swift.Int16", "short")]
    [InlineData("UInt16", "ushort", "Swift.UInt16", "ushort")]
    [InlineData("Int32", "int", "Swift.Int32", "int")]
    [InlineData("UInt32", "uint", "Swift.UInt32", "uint")]
    [InlineData("Int64", "long", "Swift.Int64", "long")]
    [InlineData("UInt64", "ulong", "Swift.UInt64", "ulong")]
    [InlineData("Int", "long", "Swift.Int", "nint")]
    [InlineData("UInt", "ulong", "Swift.UInt", "nuint")]
    [InlineData("Swift.Int8", "sbyte", "Swift.Int8", "sbyte")]
    [InlineData("Swift.UInt8", "byte", "Swift.UInt8", "byte")]
    [InlineData("Swift.Int16", "short", "Swift.Int16", "short")]
    [InlineData("Swift.UInt16", "ushort", "Swift.UInt16", "ushort")]
    [InlineData("Swift.Int32", "int", "Swift.Int32", "int")]
    [InlineData("Swift.UInt32", "uint", "Swift.UInt32", "uint")]
    [InlineData("Swift.Int64", "long", "Swift.Int64", "long")]
    [InlineData("Swift.UInt64", "ulong", "Swift.UInt64", "ulong")]
    [InlineData("Swift.Int", "long", "Swift.Int", "nint")]
    [InlineData("Swift.UInt", "ulong", "Swift.UInt", "nuint")]
    [InlineData(null, "int", "Swift.Int32", "nint")]
    [InlineData("", "int", "Swift.Int32", "nint")]
    [InlineData("Some.Unrecognized.RawType", "int", "Swift.Int32", "nint")]
    public void EnumRawValue_UsesMatchingTransportScalarsAndSwiftAbiMetadata(
        string? rawName, string managedTransport, string swiftTransport, string metadata)
    {
        Assert.Equal(managedTransport, EnumHandler.GetCSharpEnumUnderlyingType(rawName));
        Assert.Equal(swiftTransport, CdeclParamMapper.GetSwiftRawValueType(rawName));
        Assert.Equal(metadata, EnumHandler.GetSwiftAbiMetadataType(rawName));
    }
}
