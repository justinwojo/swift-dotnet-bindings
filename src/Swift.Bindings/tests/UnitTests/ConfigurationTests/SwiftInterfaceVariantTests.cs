// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Classifies public vs access-qualified <c>.swiftinterface</c> path variants.
/// Only the unqualified public surface is valid input for parsing and precompile.
/// </summary>
public class SwiftInterfaceVariantTests
{
    [Theory]
    [InlineData("/path/to/Module.swiftmodule/arm64-apple-ios.swiftinterface", true)]
    [InlineData("arm64-apple-ios-simulator.SWIFTINTERFACE", true)]
    [InlineData("arm64-apple-ios.PRIVATE.swiftinterface", false)]
    [InlineData("arm64-apple-ios.PACKAGE.SWIFTINTERFACE", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("arm64-apple-ios.swiftinterface.bak", false)]
    public void IsPublic_ClassifiesInterfacePath(string? path, bool expected)
    {
        Assert.Equal(expected, SwiftInterfaceVariant.IsPublic(path!));
    }
}
