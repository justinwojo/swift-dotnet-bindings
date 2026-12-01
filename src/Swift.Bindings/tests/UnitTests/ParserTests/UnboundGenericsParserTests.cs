// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for parsing unbound generic types.
/// </summary>
public class UnboundGenericsParserTests
{
    [Fact]
    public void GenericParameters_Parsed_ForStructWithSingleTypeParameter()
    {
        var signature = "<T>";
        var sugared = "<T>";

        var result = GenericSignatureParser.ParseGenericSignature(signature, sugared);

        Assert.Single(result);
        Assert.Equal("T", result[0].TypeName);
        Assert.Equal("T", result[0].SugaredTypeName);
    }
}
