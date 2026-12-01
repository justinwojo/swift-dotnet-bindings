// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using BindingsGeneration.ObjC;
using Xunit;
using static BindingsGeneration.Tests.ObjCTests.ObjCTestHelpers;

namespace BindingsGeneration.Tests.ObjCTests;

public class ObjCModuleBuilderTests
{
    [Fact]
    public void Build_MixedDeclarationsReachTheirBindingArtifacts()
    {
        var module = ObjCModuleBuilder.Create()
            .WithClass("MyWidget", configure: c => c
                .Method("doWork", "void")
                .Property("name", "NSString", isPointer: true, isReadonly: true))
            .WithProtocol("MyDelegate", p => p.Method("didFinish", "void", instance: true))
            .WithConstant("kMaxRetries", "int")
            .WithEnum("TLStatus", e => e
                .UnderlyingType("NSInteger")
                .Case("TLStatusIdle", 0)
                .Case("TLStatusActive", 1))
            .WithStruct("TLPoint", ("x", "CGFloat"), ("y", "CGFloat"))
            .WithFunction("TLCompute", "double", ("x", "double"), ("y", "double"))
            .Build();

        var api = EmitApiDefinition(module);
        Assert.Contains("partial interface MyWidget", api);
        Assert.Contains("[Export(\"doWork\")]", api);
        Assert.Contains("string Name", api);
        Assert.Contains("partial interface MyDelegate", api);
        Assert.Contains("[Export(\"didFinish\")]", api);
        Assert.Contains("int KMaxRetries", api);

        var native = EmitStructsAndEnums(module);
        Assert.Contains("[Native]", native);
        Assert.Contains("public enum TLStatus : long", native);
        Assert.Contains("Idle = 0", native);
        Assert.Contains("Active = 1", native);
        Assert.Contains("public struct TLPoint", native);
        Assert.Contains("public nfloat X;", native);
        Assert.Contains("public nfloat Y;", native);
        Assert.Contains("static extern double TLCompute(double x, double y)", native);
    }

    [Fact]
    public void Build_ComplexModule_HasAllDeclarations()
    {
        var module = ObjCModuleBuilder.Create("ComplexLib")
            .WithClass("Widget")
            .WithProtocol("WidgetDelegate")
            .WithEnum("WidgetState", e => e.Case("WidgetStateIdle"))
            .WithStruct("WidgetSize", ("width", "CGFloat"), ("height", "CGFloat"))
            .WithFunction("CreateWidget", "void")
            .WithConstant("kVersion", "int")
            .Build();

        Assert.Equal("ComplexLib", module.ModuleName);
        Assert.Single(module.Classes);
        Assert.Single(module.Protocols);
        Assert.Single(module.Enums);
        Assert.Single(module.Structs);
        Assert.Single(module.Functions);
        Assert.Single(module.Constants);
    }
}
