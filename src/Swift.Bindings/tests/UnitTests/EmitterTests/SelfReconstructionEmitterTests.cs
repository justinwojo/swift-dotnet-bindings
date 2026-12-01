// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.IO;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for SelfReconstructionEmitter — shared self-reconstruction patterns for @_cdecl wrappers.
/// </summary>
public class SelfReconstructionEmitterTests
{
    [Theory]
    [InlineData(false, "TestModule.MyClass")]
    [InlineData(true, "TestModule.MyClass")]
    [InlineData(false, "TestModule.Outer.Inner.Priority")]
    public void Emit_Class_BorrowsQualifiedReceiverRegardlessOfMutatingFlag(bool isMutating, string swiftType)
    {
        var output = new StringWriter();
        var swiftWriter = new SwiftWriter(output);

        SelfReconstructionEmitter.Emit(swiftWriter, isClass: true, isMutating, swiftType);

        var result = output.ToString();
        Assert.Contains($"let obj = Swift.Unmanaged<{swiftType}>.fromOpaque(self_).takeUnretainedValue()", result);
    }

    [Fact]
    public void Emit_StructImmutable_EmitsAssumingMemoryBoundWithLet()
    {
        var output = new StringWriter();
        var swiftWriter = new SwiftWriter(output);

        SelfReconstructionEmitter.Emit(swiftWriter, isClass: false, isMutating: false, "TestModule.MyStruct");

        var result = output.ToString();
        Assert.Contains("let obj = self_.assumingMemoryBound(to: TestModule.MyStruct.self).pointee", result);
    }

    [Fact]
    public void Emit_StructMutating_EmitsNothing()
    {
        var output = new StringWriter();
        var swiftWriter = new SwiftWriter(output);

        SelfReconstructionEmitter.Emit(swiftWriter, isClass: false, isMutating: true, "TestModule.MyStruct");

        var result = output.ToString();
        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void EmitProtocolCast_Immutable_EmitsLetWithAnyObjectCast()
    {
        var output = new StringWriter();
        var swiftWriter = new SwiftWriter(output);

        SelfReconstructionEmitter.EmitProtocolCast(swiftWriter, "_SBW_MyProtocol", isMutable: false);

        var result = output.ToString();
        Assert.Contains("let obj = Swift.Unmanaged<Swift.AnyObject>.fromOpaque(self_).takeUnretainedValue() as! any _SBW_MyProtocol", result);
    }

    [Fact]
    public void EmitProtocolCast_Mutable_EmitsVarWithAnyObjectCast()
    {
        var output = new StringWriter();
        var swiftWriter = new SwiftWriter(output);

        SelfReconstructionEmitter.EmitProtocolCast(swiftWriter, "_SBW_SetterProtocol", isMutable: true);

        var result = output.ToString();
        Assert.Contains("var obj = Swift.Unmanaged<Swift.AnyObject>.fromOpaque(self_).takeUnretainedValue() as! any _SBW_SetterProtocol", result);
    }

    [Fact]
    public void EmitProtocolCast_DefaultImmutable()
    {
        // Default isMutable parameter should be false (let)
        var output = new StringWriter();
        var swiftWriter = new SwiftWriter(output);

        SelfReconstructionEmitter.EmitProtocolCast(swiftWriter, "_SBW_Proto");

        var result = output.ToString();
        Assert.StartsWith("let ", result.TrimStart());
    }

}
