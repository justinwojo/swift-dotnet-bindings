// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.IO;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for StringReturnEmitter — shared SBW_Utf8Slice string return pattern for @_cdecl wrappers.
/// </summary>
public class StringReturnEmitterTests
{
    [Theory]
    [InlineData("obj.name")]
    [InlineData("TestModule.MyClass.staticName")]
    public void EmitGetterBody_StoresEmptySliceOrAllocatedUtf8(string access)
    {
        var output = new StringWriter();
        var swiftWriter = new SwiftWriter(output);

        StringReturnEmitter.EmitGetterBody(swiftWriter, access);

        var result = output.ToString();
        Assert.Contains($"let result = {access}", result);
        Assert.DoesNotContain("let result: String", result);
        Assert.Contains("if utf8.isEmpty {", result);
        Assert.Contains("resultPtr.storeBytes(of: SBW_Utf8Slice(ptr: &_sbw_emptyBuffer, len: 0), as: SBW_Utf8Slice.self)", result);
        Assert.Contains("return", result);
        Assert.Contains("SBW_Utf8Slice", result);
        Assert.Contains("utf8.isEmpty", result);
        Assert.Contains("_sbw_emptyBuffer", result);
        Assert.Contains("Swift.UnsafeMutablePointer<Swift.UInt8>.allocate(capacity: utf8.count)", result);
    }

    [Fact]
    public void EmitReturnBody_StoresTypedStringAsUtf8Slice()
    {
        var output = new StringWriter();
        var swiftWriter = new SwiftWriter(output);

        StringReturnEmitter.EmitReturnBody(swiftWriter, "obj.encode(value)");

        var result = output.ToString();
        Assert.Contains("let result: Swift.String = obj.encode(value)", result);
        Assert.Contains("SBW_Utf8Slice", result);
        Assert.Contains("utf8.isEmpty", result);
        Assert.Contains("_sbw_emptyBuffer", result);
        Assert.Contains("let ptr = Swift.UnsafeMutablePointer<Swift.UInt8>.allocate(capacity: utf8.count)", result);
        Assert.Contains("ptr.initialize(from: utf8, count: utf8.count)", result);
        Assert.Contains("resultPtr.storeBytes(of: SBW_Utf8Slice(ptr: ptr, len: utf8.count), as: SBW_Utf8Slice.self)", result);
    }

    [Fact]
    public void EmitReturnBody_TryExpression()
    {
        // Throwing methods pass "try obj.method()" as the callExpr
        var output = new StringWriter();
        var swiftWriter = new SwiftWriter(output);

        StringReturnEmitter.EmitReturnBody(swiftWriter, "try obj.throwingMethod()");

        var result = output.ToString();
        Assert.Contains("let result: Swift.String = try obj.throwingMethod()", result);
    }
}
