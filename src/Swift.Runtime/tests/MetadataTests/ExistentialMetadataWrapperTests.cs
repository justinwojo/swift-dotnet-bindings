// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Swift;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

public class ExistentialMetadataWrapperTests : IClassFixture<WrapperAvailabilityFixture>
{
    [MacOSFact]
    public void GetExistentialTypeMetadata_ZeroProtocols_ReturnsValidMetadata()
    {
        var metadata = TypeMetadata.GetExistentialTypeMetadata(0);
        Assert.True(metadata.IsValid, "Zero-protocol existential metadata should be valid");
        Assert.Equal(TypeMetadataKind.Existential, metadata.Kind);
    }

    [MacOSFact]
    public void TryGetTypeMetadata_ExistentialContainer0_Succeeds()
    {
        var success = TypeMetadata.TryGetTypeMetadata<ExistentialContainer0>(out var result);
        Assert.True(success, "TryGetTypeMetadata<ExistentialContainer0> should succeed");
        Assert.True(result!.Value.IsValid, "ExistentialContainer0 metadata should be valid");
    }

    [MacOSTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void GetExistentialTypeMetadata_NonZeroProtocols_ReturnsValidMetadata(int numProtocols)
    {
        var metadata = TypeMetadata.GetExistentialTypeMetadata(numProtocols);
        Assert.True(metadata.IsValid, $"Existential metadata for {numProtocols} protocol(s) should be valid");
        Assert.Equal(TypeMetadataKind.Existential, metadata.Kind);
    }
}
