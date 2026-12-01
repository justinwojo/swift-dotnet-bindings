// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static BindingsGeneration.Tests.ProtocolExtensionTestHelpers;

namespace BindingsGeneration.Tests;

/// <summary>
/// An <c>Optional</c> closure parameter on a protocol-extension default implementation crosses as
/// the two C ABI words a closure occupies everywhere — a function pointer and a context — on both
/// sides of the wrapper.
///
/// The C# P/Invoke synthesized for an extension member renders an optional closure as that two-word
/// pair, because its closure classifier looks through <c>Optional</c>. The wrapper once rendered it
/// as a one-word <c>UnsafeRawPointer</c> read as <c>Optional&lt;…&gt;</c>, so the argument after the
/// callback, and the receiver behind it, shifted by a register; the member was refused for that
/// reason. It now rides the ordinary method wrapper, whose closure lowering is the same two-word
/// pair, so the words line up and the member binds.
///
/// The positive controls below keep the shapes around it bound: an Optional whose payload is not a
/// closure, and a bare closure on its own bridge.
/// </summary>
public class ProtocolExtensionOptionalClosureParamTests
{
    private static readonly ILogger Logger = NullLogger.Instance;

    [Fact]
    public void OptionalClosureParam_CrossesAsTwoWordsBeforeTheNextArgument()
    {
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyClass", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("notify",
                "public func notify(_ callback: Swift.Optional<(TestModule.MyClass) -> ()>, trailing: Swift.Int32)"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        var method = Assert.Single(conformingType.Methods);
        Assert.True(method.HasClosureParams);
        var signature = Assert.Single(ctx.ProtocolExtSwiftWrapperLines, l => l.Contains("func SBW_") && l.Contains("self_"));
        var funcPtr = signature.IndexOf("FuncPtr: Swift.UnsafeMutableRawPointer?", System.StringComparison.Ordinal);
        var context = signature.IndexOf("Context: Swift.UnsafeMutableRawPointer?", System.StringComparison.Ordinal);
        var trailing = signature.IndexOf("Swift.Int32", System.StringComparison.Ordinal);
        Assert.True(funcPtr >= 0 && funcPtr < context && context < trailing, signature);
        // Never the one-word read of the closure's storage.
        Assert.DoesNotContain("assumingMemoryBound(to: Swift.Optional<(", string.Join("\n", ctx.ProtocolExtSwiftWrapperLines));
    }

    [Fact]
    public void OptionalClassParam_StillInjected()
    {
        // Positive control: the gate keys on the closure payload, not on Optional-ness.
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyClass", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("setTarget", "public func setTarget(_ target: Swift.Optional<TestModule.MyClass>)"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        Assert.Single(conformingType.Methods);
    }

    [Fact]
    public void BareClosureParam_StillInjected()
    {
        // Positive control: the bare closure keeps its existing bridge.
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyClass", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("run", "public func run(_ callback: @escaping (TestModule.MyClass) -> ())"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        Assert.Single(conformingType.Methods);
    }
}
