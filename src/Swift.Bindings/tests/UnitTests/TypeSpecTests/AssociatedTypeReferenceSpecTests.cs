// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for AssociatedTypeReferenceSpec.
/// </summary>
public class AssociatedTypeReferenceSpecTests
{
    [Theory]
    [InlineData("Self.Element", "Self", "Element", true)]
    [InlineData("τ_0_0.Iterator", "τ_0_0", "Iterator", false)]
    [InlineData("Self", "Self", "", true)]
    public void PathPreservesNameAndDynamicSelf(string path, string type, string member, bool dynamicSelf)
    {
        var spec = new AssociatedTypeReferenceSpec(path);

        Assert.Equal(type, spec.BaseType);
        Assert.Equal(member, spec.AssociatedTypeName);
        Assert.Equal(path, spec.ToString());
        Assert.Equal(dynamicSelf, spec.HasDynamicSelf);
        Assert.Equal(TypeSpecKind.Named, spec.Kind);
    }

    [Fact]
    public void ExplicitlyEmptyAssociatedTypeFormatsAsTheBaseName()
    {
        Assert.Equal("Self", new AssociatedTypeReferenceSpec("Self", string.Empty).ToString());
    }

    [Fact]
    public void Equals_ReturnsTrueForSameSpec()
    {
        var spec1 = new AssociatedTypeReferenceSpec("Self.Element");
        var spec2 = new AssociatedTypeReferenceSpec("Self.Element");

        Assert.Equal(spec1, spec2);
    }

    [Fact]
    public void Equals_ReturnsFalseForDifferentSpec()
    {
        var spec1 = new AssociatedTypeReferenceSpec("Self.Element");
        var spec2 = new AssociatedTypeReferenceSpec("Self.Index");

        Assert.NotEqual(spec1, spec2);
    }
}
