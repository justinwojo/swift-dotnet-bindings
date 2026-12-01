// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Swift;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Regression tests for SwiftOptional.ComputePayloadSpanSize — ensures the NewSome()
/// span is sized by the inner type (not Optional.Size - 1) to handle extra-inhabitant types.
/// </summary>
public class SwiftOptionalSpanSizeTests
{
    [Theory]
    [InlineData("String extra inhabitants", 16, 16)]
    [InlineData("reference extra inhabitants", 8, 8)]
    [InlineData("Int32 discriminator", 5, 4)]
    [InlineData("Bool extra inhabitants", 1, 1)]
    [InlineData("Int64 discriminator", 9, 8)]
    public void PayloadSpan_UsesInnerSize(string caseName, int optionalSize, int innerSize)
    {
        // Subtracting a tag byte would undersize the extra-inhabitant payloads.
        var span = SwiftOptional<int>.ComputePayloadSpanSize(optionalSize, innerSize);
        Assert.True(span == innerSize, $"{caseName}: expected a span of {innerSize}, got {span}.");
    }
}

/// <summary>
/// Tests for the generalized VWT bypass in SwiftOptional — GetTagByteOffset returns the
/// tag byte position for types without extra inhabitants, enabling direct byte read/write
/// instead of VWT operations that produce incorrect results on Mono.
///
/// For blittable primitives: GetTagByteOffset delegates to the compile-time fast path.
/// For complex types (enums, non-frozen structs): uses metadata size comparison
/// (optionalSize > innerSize => tag byte at innerSize).
/// </summary>
public class SwiftOptionalTagByteOffsetTests
{
    [Fact]
    public void GetTagByteOffset_Int32_Returns4()
    {
        // Optional<Int32>: tag byte at offset 4 (sizeof(Int32))
        var offset = SwiftOptional<int>.GetTagByteOffset();
        Assert.Equal(4, offset);
    }

    [Fact]
    public void GetTagByteOffset_Int64_Returns8()
    {
        // Optional<Int64>: tag byte at offset 8 (sizeof(Int64))
        var offset = SwiftOptional<long>.GetTagByteOffset();
        Assert.Equal(8, offset);
    }

    [Fact]
    public void GetTagByteOffset_Bool_ReturnsNegative1_ExtraInhabitants()
    {
        // Optional<Bool> uses extra inhabitants (size 1 == Optional size 1), not a tag byte.
        // Bool only uses values 0/1, so 2+ encode nil within the same byte.
        var offset = SwiftOptional<bool>.GetTagByteOffset();
        Assert.Equal(-1, offset);
    }

    [Fact]
    public void GetTagByteOffset_Byte_Returns1()
    {
        // Optional<UInt8>: tag byte at offset 1
        var offset = SwiftOptional<byte>.GetTagByteOffset();
        Assert.Equal(1, offset);
    }

    [Fact]
    public void GetTagByteOffset_Short_Returns2()
    {
        // Optional<Int16>: tag byte at offset 2
        var offset = SwiftOptional<short>.GetTagByteOffset();
        Assert.Equal(2, offset);
    }

    [Fact]
    public void GetTagByteOffset_Float_Returns4()
    {
        // Optional<Float>: tag byte at offset 4
        var offset = SwiftOptional<float>.GetTagByteOffset();
        Assert.Equal(4, offset);
    }

    [Fact]
    public void GetTagByteOffset_Double_Returns8()
    {
        // Optional<Double>: tag byte at offset 8
        var offset = SwiftOptional<double>.GetTagByteOffset();
        Assert.Equal(8, offset);
    }

    [Fact]
    public void GetTagByteOffset_Nint_ReturnsIntPtrSize()
    {
        // Optional<nint>: tag byte at offset IntPtr.Size (8 on arm64)
        var offset = SwiftOptional<nint>.GetTagByteOffset();
        Assert.Equal(IntPtr.Size, offset);
    }

    [Fact]
    public void GetTagByteOffset_UInt_Returns4()
    {
        // Optional<UInt32>: tag byte at offset 4
        var offset = SwiftOptional<uint>.GetTagByteOffset();
        Assert.Equal(4, offset);
    }

}
