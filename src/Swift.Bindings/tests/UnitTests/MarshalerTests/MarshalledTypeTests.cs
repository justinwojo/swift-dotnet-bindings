// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for Swift placeholder detection and the public type names selected by the marshalled type.
/// </summary>
public class MarshalledTypeTests
{
    #region ContainsAnyTypePlaceholder

    [Fact]
    public void ContainsAnyTypePlaceholder_SimpleWithAnyType_ReturnsTrue()
    {
        var anyTypeName = TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
        var type = new MarshalledType.Simple(anyTypeName);
        Assert.True(type.ContainsAnyTypePlaceholder());
    }

    [Fact]
    public void ContainsAnyTypePlaceholder_SimpleWithGenericAnyType_ReturnsTrue()
    {
        var anyTypeName = TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
        var type = new MarshalledType.Simple($"List<{anyTypeName}>");
        Assert.True(type.ContainsAnyTypePlaceholder());
    }

    [Fact]
    public void ContainsAnyTypePlaceholder_SimpleNormal_ReturnsFalse()
    {
        var type = new MarshalledType.Simple("int");
        Assert.False(type.ContainsAnyTypePlaceholder());
    }

    [Fact]
    public void ContainsAnyTypePlaceholder_NonSimple_ReturnsFalse()
    {
        MarshalledType type = MarshalledType.Bool;
        Assert.False(type.ContainsAnyTypePlaceholder());
    }

    #endregion

    #region PublicTypeName

    [Fact]
    public void PublicTypeName_Simple_ReturnsInnerType()
    {
        Assert.Equal("int", new MarshalledType.Simple("int").PublicTypeName);
    }

    [Fact]
    public void PublicTypeName_Existential_ReturnsPublicType()
    {
        Assert.Equal("IProto", new MarshalledType.Existential("Container", "IProto").PublicTypeName);
    }

    [Fact]
    public void PublicTypeName_SimpleEnum_ReturnsEnumName()
    {
        Assert.Equal("Direction", new MarshalledType.SimpleEnum("int", "Direction").PublicTypeName);
    }

    [Fact]
    public void PublicTypeName_Bool_ReturnsBool()
    {
        Assert.Equal("bool", MarshalledType.Bool.PublicTypeName);
    }

    [Fact]
    public void PublicTypeName_FrozenBuffer_ReturnsBufferType()
    {
        Assert.Equal("Point.Buffer", new MarshalledType.FrozenBuffer("Point").PublicTypeName);
    }

    #endregion
}
