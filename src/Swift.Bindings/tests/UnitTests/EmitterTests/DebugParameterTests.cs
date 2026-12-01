// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for DefaultParameterOverloadEmitter.IsDebugParameter() —
/// detection of Swift compiler-injected #file, #line, #column, #function params.
/// </summary>
public class DebugParameterTests
{
    private static ArgumentDecl MakeArg(string name, string swiftTypeName, bool hasDefault = true) => new()
    {
        SwiftTypeSpec = new NamedTypeSpec(swiftTypeName),
        Name = name,
        PrivateName = name,
        IsInOut = false,
        IsGeneric = false,
        HasDefaultArg = hasDefault,
        ModuleDecl = null!,
        ParentDecl = null!
    };

    [Theory]
    [InlineData("file", "Swift.StaticString", true, true)]
    [InlineData("_file", "Swift.StaticString", true, true)]
    [InlineData("filePath", "Swift.StaticString", true, true)]
    [InlineData("line", "Swift.UInt", true, true)]
    [InlineData("_line", "Swift.UInt", true, true)]
    [InlineData("column", "Swift.UInt", true, true)]
    [InlineData("function", "Swift.StaticString", true, true)]
    [InlineData("file", "Swift.String", true, false)]
    [InlineData("line", "Swift.Int", true, false)]
    [InlineData("file", "Swift.StaticString", false, false)]
    [InlineData("label", "Swift.StaticString", true, false)]
    [InlineData("function", "Swift.String", true, false)]
    public void IsDebugParameter_RequiresTheCompilerInjectedNameTypeAndDefault(
        string name, string swiftTypeName, bool hasDefault, bool expected)
    {
        Assert.Equal(expected, DefaultParameterOverloadEmitter.IsDebugParameter(MakeArg(name, swiftTypeName, hasDefault)));
    }
}
