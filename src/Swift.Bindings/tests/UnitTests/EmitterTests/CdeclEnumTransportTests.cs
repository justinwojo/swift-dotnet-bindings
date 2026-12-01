// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for the single oracle that decides what a simple enum's value is when it crosses the
/// <c>@_cdecl</c> boundary: <see cref="CdeclParamMapper.HasCdeclScalarRawValue"/> and
/// <see cref="CdeclParamMapper.GetCdeclEnumTransportType"/>.
/// <para>
/// Three emitters read this — the wire type in <c>CdeclReturnMapping.Classify</c>, the conversion
/// in <c>CdeclReturnRenderer</c>, and the closure callback shape in <c>ClosureHandler</c>. When
/// they disagree, the wrapper declares one type and hands back another, which either fails to
/// compile (and silently withdraws the member) or reinterprets the bytes. So the rule is asserted
/// here directly rather than only through each consumer.
/// </para>
/// </summary>
public class CdeclEnumTransportTests
{
    // A throwing wrapper constructs its failure sentinel from this integer transport type.
    [Theory]
    [InlineData("Swift.Int", true, "Swift.Int")]
    [InlineData("Int", true, "Swift.Int")]
    [InlineData("Swift.UInt", true, "Swift.UInt")]
    [InlineData("Swift.Int8", true, "Swift.Int8")]
    [InlineData("UInt8", true, "Swift.UInt8")]
    [InlineData("Swift.Int16", true, "Swift.Int16")]
    [InlineData("UInt16", true, "Swift.UInt16")]
    [InlineData("Swift.Int32", true, "Swift.Int32")]
    [InlineData("Int32", true, "Swift.Int32")]
    [InlineData("Swift.UInt32", true, "Swift.UInt32")]
    [InlineData("Swift.Int64", true, "Swift.Int64")]
    [InlineData("UInt64", true, "Swift.UInt64")]
    [InlineData("Swift.String", false, "Swift.Int32")]
    [InlineData("String", false, "Swift.Int32")]
    [InlineData("Swift.Bool", false, "Swift.Int32")]
    [InlineData("Bool", false, "Swift.Int32")]
    [InlineData("Swift.Double", false, "Swift.Int32")]
    [InlineData("Double", false, "Swift.Int32")]
    [InlineData("Swift.Float", false, "Swift.Int32")]
    [InlineData("Float", false, "Swift.Int32")]
    [InlineData(null, false, "Swift.Int32")]
    [InlineData("", false, "Swift.Int32")]
    public void EnumTransport_UsesAnIntegralRawValueOrTheCaseOrdinal(
        string? rawName, bool crossesAsRawValue, string transportType)
    {
        Assert.Equal(crossesAsRawValue, CdeclParamMapper.HasCdeclScalarRawValue(rawName));
        Assert.Equal(transportType, CdeclParamMapper.GetCdeclEnumTransportType(rawName));
        if (crossesAsRawValue)
            Assert.Equal(CdeclParamMapper.GetSwiftRawValueType(rawName), transportType);
        else
            Assert.Equal(EnumHandler.GetSwiftScalarType(EnumHandler.GetCSharpEnumUnderlyingType(rawName)), transportType);
    }

    [Theory]
    [InlineData("Int", false, true, true)]
    [InlineData("Swift.Int32", false, true, true)]
    [InlineData("Int", true, true, false)]
    [InlineData("String", false, true, false)]
    [InlineData(null, false, true, false)]
    // A record demoted to a class projection passes `.RawValue`, whatever its tag flag says.
    [InlineData("Int", true, false, true)]
    public void CrossesAsRawValue_OnlyForAnIntegralRawValueNotCrossingAsTheTag(
        string? rawValueTypeName, bool crossesAsCaseTag, bool simpleEnum, bool expected)
    {
        var record = new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("M", "E"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("M.E"),
            MetadataAccessor = "$s1M1EOMa",
            Flags = simpleEnum ? TypeRecordFlags.SimpleEnum : TypeRecordFlags.None,
            Kind = TypeRecordKind.Enum,
            RawValueTypeName = rawValueTypeName,
            RawValueCrossesAsCaseTag = crossesAsCaseTag
        };
        Assert.Equal(expected, SimpleEnumCrossing.CrossesAsRawValue(record));
    }
}
