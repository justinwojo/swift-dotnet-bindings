// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable annotations

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for SwiftBuilder — type maps, identifier sanitization, and scope blocks.
/// </summary>
public class SwiftBuilderTests
{
    #region Type Map Tests

    [Theory]
    [InlineData("Swift.Int", "nint", true)]
    [InlineData("Swift.UInt", "nuint", true)]
    [InlineData("Swift.Int8", "sbyte", false)]
    [InlineData("Swift.UInt8", "byte", false)]
    [InlineData("Swift.Int16", "short", false)]
    [InlineData("Swift.UInt16", "ushort", false)]
    [InlineData("Swift.Int32", "int", true)]
    [InlineData("Swift.UInt32", "uint", false)]
    [InlineData("Swift.Int64", "long", true)]
    [InlineData("Swift.UInt64", "ulong", false)]
    [InlineData("Swift.Float", "float", true)]
    [InlineData("Swift.Double", "double", true)]
    [InlineData("Swift.Bool", "bool", true)]
    public void PrimitiveTypeMapping_PreservesManagedWidthAndRoundTripsKnownSpellings(
        string swiftType, string managedType, bool checkReverse)
    {
        Assert.Equal(managedType, SwiftBuilder.SwiftToCSharpType[swiftType]);
        if (checkReverse)
            Assert.Equal(swiftType, SwiftBuilder.CSharpToSwiftType[managedType]);
    }

    [Theory]
    [InlineData("System.Boolean", "Swift.Bool")]
    [InlineData("System.IntPtr", "Swift.Int")]
    public void CSharpToSwiftType_RecognizesQualifiedAliases(string managedType, string expectedSwift) =>
        Assert.Equal(expectedSwift, SwiftBuilder.CSharpToSwiftType[managedType]);

    [Fact]
    public void SwiftToCSharpType_UnknownKey_ReturnsFalse()
    {
        Assert.False(SwiftBuilder.SwiftToCSharpType.TryGetValue("Swift.Unknown", out _));
    }

    [Fact]
    public void CSharpToSwiftType_UnknownKey_ReturnsFalse()
    {
        Assert.False(SwiftBuilder.CSharpToSwiftType.TryGetValue("decimal", out _));
    }

    #endregion

    #region GetSwiftCdeclParamType Tests

    [Theory]
    [InlineData("Swift.Bool", "Swift.UInt8")]
    [InlineData("Swift.Int", "Swift.Int")]
    [InlineData("Swift.UInt", "Swift.UInt")]
    [InlineData("Swift.Float", "Swift.Float")]
    [InlineData("Swift.Double", "Swift.Double")]
    [InlineData("Swift.Int32", "Swift.Int32")]
    [InlineData("Swift.UnsafeRawPointer", "Swift.UnsafeRawPointer")]
    [InlineData("Swift.UnsafeMutableRawPointer", "Swift.UnsafeMutableRawPointer")]
    [InlineData("Swift.OpaquePointer", "Swift.OpaquePointer")]
    [InlineData("MyModule.MyStruct", "Swift.UnsafeMutableRawPointer")]
    [InlineData("MyModule.MyClass", "Swift.UnsafeMutableRawPointer")]
    public void GetSwiftCdeclParamType_MapsNamedParametersInBothOverloads(string swiftTypeName, string expectedCdecl)
    {
        var named = new NamedTypeSpec(swiftTypeName);
        Assert.Equal(expectedCdecl, SwiftBuilder.GetSwiftCdeclParamType(named));
        Assert.Equal(expectedCdecl, SwiftBuilder.GetSwiftCdeclParamType((TypeSpec)named));
    }

    [Fact]
    public void GetSwiftCdeclParamType_TypeSpec_EmptyTuple_ReturnsVoid()
    {
        Assert.Equal("Swift.Void", SwiftBuilder.GetSwiftCdeclParamType(TupleTypeSpec.Empty));
    }

    [Fact]
    public void GetSwiftCdeclParamType_TypeSpec_NonNamedNonTuple_ReturnsPointer()
    {
        // A closure type spec is neither NamedTypeSpec nor empty tuple
        var closureSpec = new ClosureTypeSpec(
            new NamedTypeSpec("Swift.Int"),
            new NamedTypeSpec("Swift.Int"));
        Assert.Equal("Swift.UnsafeMutableRawPointer", SwiftBuilder.GetSwiftCdeclParamType(closureSpec));
    }

    #endregion

    #region SanitizeIdentifier Tests

    [Theory]
    [InlineData("myParam", "myParam")]
    [InlineData("foo[bar]", "foobar")]
    [InlineData("foo(bar)", "foobar")]
    [InlineData("Array<Int>", "ArrayInt")]
    [InlineData("a<b>c[d]e(f)", "abcdef")]
    [InlineData("", "")]
    [InlineData(null, null)]
    [InlineData("my_param_name", "my_param_name")]
    public void SanitizeIdentifier_RemovesTypeSyntaxAndPreservesIdentifierCharacters(string? input, string? expected)
    {
        Assert.Equal(expected, SwiftBuilder.SanitizeIdentifier(input!));
    }

    #endregion

    #region Scope Block Tests

    [Fact]
    public void FunctionBlock_WritesSignatureAndBraces()
    {
        var stringWriter = new StringWriter();
        var writer = new SwiftWriter(stringWriter);

        using (SwiftBuilder.FunctionBlock(writer, "public func test()"))
        {
            writer.WriteLine("// body");
        }

        var output = stringWriter.ToString();
        Assert.Contains("public func test() {", output);
        Assert.Contains("// body", output);
        Assert.Contains("}", output);
    }

    [Fact]
    public void FunctionBlock_WithAttribute_WritesAttributeFirst()
    {
        var stringWriter = new StringWriter();
        var writer = new SwiftWriter(stringWriter);

        using (SwiftBuilder.FunctionBlock(writer, "public func test()", "@_cdecl(\"sym\")"))
        {
            writer.WriteLine("return 0");
        }

        var output = stringWriter.ToString();
        var attrIndex = output.IndexOf("@_cdecl");
        var funcIndex = output.IndexOf("public func test()");
        Assert.True(attrIndex < funcIndex, "Attribute should appear before function signature");
    }

    [Fact]
    public void ExtensionBlock_WritesExtensionAndBraces()
    {
        var stringWriter = new StringWriter();
        var writer = new SwiftWriter(stringWriter);

        using (SwiftBuilder.ExtensionBlock(writer, "MyModule.MyType"))
        {
            writer.WriteLine("var x: Int { 0 }");
        }

        var output = stringWriter.ToString();
        Assert.Contains("extension MyModule.MyType {", output);
        Assert.Contains("}", output);
    }

    [Fact]
    public void IfBlock_WritesConditionAndBraces()
    {
        var stringWriter = new StringWriter();
        var writer = new SwiftWriter(stringWriter);

        using (SwiftBuilder.IfBlock(writer, "x > 0"))
        {
            writer.WriteLine("print(x)");
        }

        var output = stringWriter.ToString();
        Assert.Contains("if x > 0 {", output);
        Assert.Contains("}", output);
    }

    [Fact]
    public void FunctionBlock_IndentIncrementsAndDecrements()
    {
        var stringWriter = new StringWriter();
        var writer = new SwiftWriter(stringWriter);
        Assert.Equal(0, writer.Indent);

        using (SwiftBuilder.FunctionBlock(writer, "func f()"))
        {
            Assert.Equal(1, writer.Indent);
        }

        Assert.Equal(0, writer.Indent);
    }

    #endregion
}
