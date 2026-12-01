// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Swift;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

public class ProtocolConformanceDescriptorTests : IClassFixture<ProtocolConformanceDescriptorTests.TestFixture>
{
    private readonly TestFixture _fixture;

    public ProtocolConformanceDescriptorTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    public class TestFixture
    {
        static TestFixture()
        {
        }

        private static void InitializeResources()
        {
        }
    }

    [Fact]
    public static void LoadsDirectAndConditionalHashableConformances()
    {
        var descriptor = ProtocolConformanceDescriptor.LoadFromSymbol("/usr/lib/swift/libswiftCore.dylib", "$sSiSHsMc");
        Assert.True(descriptor.IsValid, "Int's Hashable conformance descriptor did not resolve.");
        var conditional = ProtocolConformanceDescriptor.LoadFromSymbol(
            "/usr/lib/swift/libswiftCore.dylib", "$ss6ResultOyxq_GSHsSHRzSHR_rlMc");
        Assert.True(conditional.IsValid, "Result's conditional Hashable conformance descriptor did not resolve.");
    }

    [Fact]
    public static void FailsToRetrieveNonExistentProtocolConformanceDescriptor()
    {
        Assert.Throws<SwiftRuntimeException>(() => ProtocolConformanceDescriptor.LoadFromSymbol("/usr/lib/swift/libswiftCore.dylib", "nonExistentSymbol"));
    }

    [Fact]
    public static void FailsToRetrieveFromNonExistentLibrary()
    {
        Assert.Throws<SwiftRuntimeException>(() => ProtocolConformanceDescriptor.LoadFromSymbol("nonExistentLibrary", "$sSiSHsMc"));
    }

    [Fact]
    public static void FailsToRetrieveProtocolConformanceDescriptorUsingStaticAccessorWhenTypeDoesNotConformToProtocol()
    {
        var result = ProtocolConformanceDescriptor.TryGet<TypeNotImplementingAnyProtocols, ISwiftHashable>(out var _);
        Assert.False(result);
    }

    [Fact]
    public static void TryGetDirect_ReturnsFalseForInvalidDescriptor()
    {
        // AnyTypeMock returns ProtocolConformanceDescriptor.Zero (invalid)
        var result = ProtocolConformanceDescriptor.TryGetDirect<AnyTypeMock, ISwiftHashable>(out var descriptor);
        Assert.False(result);
        Assert.Null(descriptor);
    }

    [Fact]
    public static void TryGetDirect_MatchesTryGetResult()
    {
        // Both paths should return the same descriptor for the same type/protocol pair.
        var reflected = ProtocolConformanceDescriptor.TryGet<SwiftIntMock, ISwiftHashable>(out var reflectionResult);
        var direct = ProtocolConformanceDescriptor.TryGetDirect<SwiftIntMock, ISwiftHashable>(out var directResult);

        Assert.True(reflected && reflectionResult is { IsValid: true }, "The ordinary descriptor lookup failed.");
        Assert.True(direct && directResult is { IsValid: true }, "The direct descriptor lookup failed.");
        Assert.Equal(reflectionResult, directResult);
    }

    [Fact]
    public static void HashableConformanceRegistry_ResolvesScalarTypes()
    {
        // Registry should resolve known scalar types without MakeGenericType reflection
        var witnessTable = HashableConformanceRegistry.GetHashableWitnessTable<short>();
        Assert.True(witnessTable.IsValid);
    }

    [Theory]
    [InlineData("Bool", "$sSbSHsMc")]
    [InlineData("Int32", "$ss5Int32VSHsMc")]
    [InlineData("Int64", "$ss5Int64VSHsMc")]
    [InlineData("Float", "$sSfSHsMc")]
    [InlineData("Double", "$sSdSHsMc")]
    public static void HashableConformanceRegistry_KnownTypeSymbolsAreValid(string type, string symbol)
    {
        var descriptor = ProtocolConformanceDescriptor.LoadFromSymbol("/usr/lib/swift/libswiftCore.dylib", symbol);
        Assert.True(descriptor.IsValid, $"{type}: no valid descriptor at {symbol}.");
    }

    [Fact]
    public static void HashableConformanceRegistry_CachesResults()
    {
        // Calling twice should return the same witness table (cached)
        var first = HashableConformanceRegistry.GetHashableWitnessTable<nint>();
        var second = HashableConformanceRegistry.GetHashableWitnessTable<nint>();
        Assert.Equal(first.Handle, second.Handle);
    }

    [Fact]
    public static void HashableConformanceRegistry_ISwiftObjectFallback()
    {
        // SwiftIntMock implements ISwiftObject — registry should resolve via the standard path
        var witnessTable = HashableConformanceRegistry.GetHashableWitnessTable<SwiftIntMock>();
        Assert.True(witnessTable.IsValid);
    }
}
