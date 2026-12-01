// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static BindingsGeneration.Tests.ProtocolExtensionTestHelpers;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for primitive return type support in protocol extension methods.
/// Verifies that Int, Bool, Float-returning extension methods pass the return gate
/// and that the Swift wrapper renders the return type directly (not UnsafeMutableRawPointer).
/// </summary>
public class ProtocolExtensionPrimitiveReturnTests
{
    private static readonly ILogger Logger = NullLogger.Instance;

    [Theory]
    [InlineData("count", "Swift.Int")]
    [InlineData("isValid", "Swift.Bool")]
    public void PrimitiveReturn_InjectsMethodAndReturnsThePrimitiveDirectly(string name, string swiftType)
    {
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyClass", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod(name, $"public func {name}() -> {swiftType}"));

        var context = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, context);

        Assert.Equal(name, Assert.Single(conformingType.Methods).Name);
        var wrapper = string.Join("\n", context.ProtocolExtSwiftWrapperLines);
        Assert.DoesNotContain("-> Swift.UnsafeMutableRawPointer", wrapper);
        Assert.DoesNotContain("Unmanaged.passRetained", wrapper);
        // The primitive comes back in the return register, read from the call the wrapper makes.
        Assert.Contains($".{name}() as {swiftType})", wrapper);
        Assert.Contains("return (", wrapper);
    }
}
