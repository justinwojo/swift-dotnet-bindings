// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static BindingsGeneration.Tests.ProtocolExtensionTestHelpers;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for Swift.Array parameter support in protocol extension methods.
/// Verifies: Int/class array params injected, wrapper uses unsafeBitCast,
/// Optional&lt;Array&gt; blocked, Optional&lt;Class&gt; still accepted.
/// </summary>
public class ProtocolExtensionArrayParamTests
{
    private static readonly ILogger Logger = NullLogger.Instance;

    // ─── Int array param injected ──────────────────────────────────────

    [Fact]
    public void ArrayParam_IntArrayInjectionPreservesTypeAndLoadsItsCarrier()
    {
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyClass", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("setItems", "public func setItems(_ items: Swift.Array<Swift.Int>)"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        Assert.Single(conformingType.Methods);
        Assert.Equal("setItems", conformingType.Methods[0].Name);

        // CSSignature[1] is the first param (CSSignature[0] is return type)
        var paramTypeSpec = conformingType.Methods[0].CSSignature[1].SwiftTypeSpec;
        Assert.IsType<NamedTypeSpec>(paramTypeSpec);
        var namedParam = (NamedTypeSpec)paramTypeSpec;
        Assert.Equal("Swift.Array", namedParam.Name);
        Assert.Single(namedParam.GenericParameters);

        var wrapperLines = string.Join("\n", ctx.ProtocolExtSwiftWrapperLines);
        // The C# side of this C-convention wrapper passes the address of the array value it owns,
        // which the wrapper reads as the module-qualified Swift.Array<Swift.Int>, as it reads an
        // ordinary method's array argument.
        Assert.Contains("@_cdecl(", wrapperLines);
        Assert.Contains("Swift.UnsafeRawPointer", wrapperLines);
        Assert.Contains("assumingMemoryBound(to: Swift.Array<Swift.Int>.self).pointee", wrapperLines);
        Assert.DoesNotContain("unsafeBitCast(", wrapperLines);
    }

    // ─── Array of an Objective-C-bridged element ──────────────────────

    [Fact]
    public async System.Threading.Tasks.Task ArrayParam_OfAnObjCBridgedElement_CastsTheBridgedCollectionBack()
    {
        // The C# side bridges such an array whole and passes the NSArray's handle, which the
        // wrapper casts back to the typed array rather than reading as Swift array storage.
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyClass", "TestProtocol");
        // Foundation's records as the generator loads them: the member gates judge the bridged
        // element exactly as they judge it on an ordinary method.
        await typeDatabase.LoadModuleDatabaseFromFile(
            System.IO.Path.Combine(System.AppContext.BaseDirectory, "Swift", "FoundationDatabase.xml"));
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("open", "public func open(_ links: Swift.Array<Foundation.URL>) -> Swift.Int32"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        Assert.Single(conformingType.Methods);
        var wrapperLines = string.Join("\n", ctx.ProtocolExtSwiftWrapperLines);
        Assert.Contains(".takeUnretainedValue() as! Swift.Array<Foundation.URL>", wrapperLines);
        Assert.DoesNotContain(".load(as:", wrapperLines);
    }

    // ─── Class array param injected ────────────────────────────────────

    [Fact]
    public void ArrayParam_ClassArray_MethodInjected()
    {
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyClass", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("setItems", "public func setItems(_ items: Swift.Array<TestModule.MyClass>)"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        Assert.Single(conformingType.Methods);
    }

    // ─── Optional<Array<Int>> bound as an ordinary method's is ─────────

    [Fact]
    public void OptionalArray_IsReadAsTheOptionalTheManagedSidePasses()
    {
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyClass", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("setItems", "public func setItems(_ items: Swift.Optional<Swift.Array<Swift.Int>>)"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        Assert.Single(conformingType.Methods);
        Assert.Contains("assumingMemoryBound(to: Swift.Optional<Swift.Array<Swift.Int>>.self).pointee",
            string.Join("\n", ctx.ProtocolExtSwiftWrapperLines));
    }

    // ─── Optional<Class> still accepted (regression check) ─────────────

    [Fact]
    public void OptionalClass_StillAccepted()
    {
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyClass", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("setTarget", "public func setTarget(_ target: Swift.Optional<TestModule.MyClass>)"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        Assert.Single(conformingType.Methods);
    }

    // ─── Array + throws combo ──────────────────────────────────────────

    [Fact]
    public void ArrayParam_WithThrows_Injected()
    {
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyClass", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("setItems", "public func setItems(_ items: Swift.Array<Swift.Int>) throws"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        Assert.Single(conformingType.Methods);
        Assert.True(conformingType.Methods[0].Throws);
    }

    // ─── Unlabeled array param uses "items" not malformed type name ────

    [Fact]
    public void ArrayParam_Unlabeled_GenericSyntax_WrapperUsesArray()
    {
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyClass", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("process", "public func process(_ selection: Swift.Array<Swift.Int>)"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        var wrapperLines = string.Join("\n", ctx.ProtocolExtSwiftWrapperLines);
        // With generic syntax "Swift.Array<Int>", leaf type name "Array" → param name "array"
        Assert.Contains("_ array:", wrapperLines);
        Assert.DoesNotContain("]:", wrapperLines);
    }

    // ─── Labeled array param keeps its label ──────────────────────────

    [Fact]
    public void ArrayParam_Labeled_WrapperKeepsLabel()
    {
        var (moduleDecl, conformingType, typeDatabase) = CreateSetup("TestModule", "MyClass", "TestProtocol");
        var extMethods = CreateExtensionMethodDict("TestModule.TestProtocol",
            CreateExtMethod("select", "public func select(columns items: Swift.Array<Swift.Int>)"));

        var ctx = new ModuleEmissionContext();
        ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);

        var wrapperLines = string.Join("\n", ctx.ProtocolExtSwiftWrapperLines);
        Assert.Contains("_ columns:", wrapperLines);
    }
}
