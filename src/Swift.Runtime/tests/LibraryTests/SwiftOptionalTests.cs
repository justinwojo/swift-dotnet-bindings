// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Reflection;
using System.Runtime.InteropServices;
using Swift;
using Swift.Runtime;
using Swift.Runtime.InteropServices;
using Xunit;

namespace BindingsGeneration.Tests;

public class SwiftOptionalTests : IClassFixture<SwiftOptionalTests.TestFixture>
{
    private readonly TestFixture _fixture;

    public SwiftOptionalTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    public class TestFixture
    {
        static TestFixture()
        {
            // Register test enum metadata for SwiftOptional<TestColor> tests.
            // In production, the generated module initializer does this via P/Invoke
            // to a @_cdecl Swift wrapper. In unit tests, we use Int32's metadata
            // since tests don't cross the Swift boundary.
            if (TypeMetadata.TryGetTypeMetadata<int>(out var intMd))
            {
                TypeMetadata.RegisterMetadata(typeof(TestColor), intMd.Value);
                TypeMetadata.RegisterMetadata(typeof(TestSparse), intMd.Value);
            }
        }
    }

    [Fact]
    public static void IntOptional_SomeExposesItsValue()
    {
        using var optional = SwiftOptional<int>.NewSome(42);
        Assert.Equal(SwiftOptionalCases.Some, optional.Case);
        Assert.Equal(42, optional.Some);
        Assert.True(optional.HasValue);
        Assert.Equal(42, optional.Value);
        Assert.Equal(42, optional.ToNullable());
    }

    [Fact]
    public static void IntOptional_NoneExposesTheDefault()
    {
        using var optional = SwiftOptional<int>.NewNone();
        Assert.Equal(SwiftOptionalCases.None, optional.Case);
        Assert.False(optional.HasValue);
        Assert.Equal(0, optional.Value);
        Assert.Equal(0, optional.ToNullable());
    }

    [Fact]
    public static void TestOptionIntOptionSome()
    {
        var opt0 = SwiftOptional<int>.NewSome(42);
        var opt1 = SwiftOptional<SwiftOptional<int>>.NewSome(opt0);
        Assert.Equal(SwiftOptionalCases.Some, opt1.Case);
        Assert.True(opt1.HasValue);
        var opt2 = opt1.Value;
        Assert.NotNull(opt2);
        Assert.Equal(SwiftOptionalCases.Some, opt2?.Case);
        Assert.Equal(42, opt2?.Some);
    }

    [Fact]
    public static void TestSome_ThrowsOnNone()
    {
        var optional = SwiftOptional<int>.NewNone();
        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = optional.Some;
        });
    }

    [Fact]
    public static void FromNullable_ValueType_ReturnsSome()
    {
        var value = 42;
        var optional = SwiftOptional<int>.FromNullable(value);
        Assert.Equal(SwiftOptionalCases.Some, optional.Case);
        Assert.Equal(42, optional.Some);
    }

    [Fact]
    public static void ImplicitConversions_RoundTrip()
    {
        SwiftOptional<int> optional = 7;
        Assert.Equal(SwiftOptionalCases.Some, optional.Case);
        int? roundTrip = optional;
        Assert.Equal(7, roundTrip);
    }

    [Fact]
    public static void ImplicitConversion_NullOptional_ValueType_ReturnsDefault()
    {
        SwiftOptional<int>? optional = null;
        int? value = optional!;
        Assert.Equal(0, value);
    }

    [Fact]
    public static void BoolOptional_DistinguishesFalseTrueAndNone()
    {
        // In the one-byte carrier, 0 and 1 are values and 2 encodes None.
        foreach (var expected in new[] { false, true })
        {
            using var some = SwiftOptional<bool>.NewSome(expected);
            Assert.True(some.Case == SwiftOptionalCases.Some && some.HasValue,
                $"Some({expected}) was read as {some.Case}.");
            Assert.True(some.Some == expected, $"Some({expected}) read back as {some.Some}.");

            using var fromNullable = SwiftOptional<bool>.FromNullable(expected);
            Assert.True(fromNullable.ToNullable() == expected,
                $"FromNullable({expected}) read back as {fromNullable.ToNullable()}.");
        }

        using var none = SwiftOptional<bool>.NewNone();
        Assert.Equal(SwiftOptionalCases.None, none.Case);
        Assert.False(none.HasValue);
    }

    // Simple enum optional tests

    private enum TestColor : int
    {
        Red = 0,
        Green = 1,
        Blue = 2,
    }

    [Fact]
    public static void TestEnumOptionalSome()
    {
        var optional = SwiftOptional<TestColor>.NewSome(TestColor.Green);
        Assert.Equal(SwiftOptionalCases.Some, optional.Case);
        Assert.True(optional.HasValue);
        Assert.Equal(TestColor.Green, optional.Some);
    }

    [Fact]
    public static void TestEnumOptionalNone()
    {
        var optional = SwiftOptional<TestColor>.NewNone();
        Assert.Equal(SwiftOptionalCases.None, optional.Case);
        Assert.False(optional.HasValue);
    }

    [Fact]
    public static void TestEnumOptionalFromNullable_RoundTrip()
    {
        var some = SwiftOptional<TestColor>.FromNullable(TestColor.Blue);
        Assert.Equal(TestColor.Blue, some.ToNullable());

        var none = SwiftOptional<TestColor>.NewNone();
        Assert.False(none.HasValue);
    }

    [Fact]
    public static void TestEnumOptional_AnUnnamedValueFromTheTopOfTheRangeRoundTrips()
    {
        // Generated Swift hands a case the binding does not name back as a value counted down from
        // the top of the underlying type's range; its carrier byte sign-extends back to it.
        var optional = SwiftOptional<TestColor>.NewSome((TestColor)(-2));
        Assert.True(optional.HasValue);
        Assert.Equal((TestColor)(-2), optional.Some);
    }

    [Theory]
    [InlineData(3)]    // the carrier's nil byte
    [InlineData(254)]  // low byte 0xFE, which reads back as -2
    [InlineData(257)]  // low byte 0x01, which reads back as Green
    [InlineData(100)]  // a byte between the case count and 0x80, which reads back as nil
    public static void TestEnumOptional_AValueTheCarrierCannotHoldIsRefused(int value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SwiftOptional<TestColor>.NewSome((TestColor)value));
    }

    private enum TestSparse : int
    {
        Off = 0,
        On = 42,
    }

    [Fact]
    public static unsafe void TestEnumOptional_ADeclaredRawValueConstantIsNotRefused()
    {
        // A raw-value enum's constant is its raw value, which the carrier rule does not describe;
        // its wrapper reads Swift's own Optional layout, whose first byte this still writes.
        using var optional = SwiftOptional<TestSparse>.NewSome(TestSparse.On);
        Assert.Equal(42, *(byte*)optional.Payload.DangerousGetHandle());
    }

    // Class type optional fast-path guard tests.
    // The full NewSome/NewNone round-trip for class types requires real Swift metadata
    // (VWT with valid size/stride/InitializeWithCopy). That coverage lives in BindingTests
    // (NodeWithParent roundtrip). These tests verify the TYPE DETECTION conditions that
    // gate the fast path: non-value-type + ISwiftObject + Class metadata kind.

    /// <summary>
    /// Verifies that TypeMetadata with pointer value > 0x7ff reports Kind == Class,
    /// matching the Swift ABI convention for class metadata pointers.
    /// </summary>
    [Fact]
    public unsafe void ClassMetadataKind_PointerAboveDiscriminator_ReportsClass()
    {
        // Allocate a buffer with a value > kMaxDiscriminator (0x7ff)
        var ptr = (IntPtr)NativeMemory.AllocZeroed((nuint)(IntPtr.Size * 4));
        try
        {
            *(nint*)ptr = 0x1000; // > 0x7ff → TypeMetadataKind.Class
            var md = TypeMetadata.FromHandle(ptr);
            Assert.Equal(TypeMetadataKind.Class, md.Kind);
        }
        finally
        {
            NativeMemory.Free((void*)ptr);
        }
    }
}
