// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for CdeclMarshallingHelper — verifies correct pointer extraction decisions
/// for @_cdecl wrapper marshalling. These tests protect against the DangerousGetHandle vs
/// PayloadBuffer confusion that caused bugs MJ-02, MJ-07, and MJ-08.
/// </summary>
public class CdeclMarshallingHelperTests
{
    #region NeedsCdeclPointerOverride

    [Theory]
    [InlineData("array", false, true)]
    [InlineData("dictionary", false, true)]
    [InlineData("set", false, true)]
    [InlineData("array", true, true)]
    [InlineData("dictionary", true, true)]
    [InlineData("set", true, true)]
    [InlineData("blittable", true, true)]
    [InlineData("class", true, false)]
    [InlineData("bridgedObjC", true, false)]
    [InlineData("rootedObjC", true, false)]
    // Resilient optional structs already prepare a pointer; overriding it would redeclare the buffer.
    [InlineData("resilientStruct", true, false)]
    [InlineData("blittable", false, false)]
    [InlineData("class", false, false)]
    public void NeedsCdeclPointerOverride_MatchesTheProjectedParameterAbi(string shape, bool optional, bool expected)
    {
        var integer = new BlittableProjection("int");
        ITypeProjection projection = shape switch
        {
            "array" => new ArrayProjection(integer, isParameter: true),
            "dictionary" => new DictionaryProjection(new BlittableProjection("string"), integer, isParameter: true),
            "set" => new SetProjection(integer, isParameter: true),
            "blittable" => integer,
            "class" => new ClassProjection("MyClass"),
            "bridgedObjC" => new ObjCBridgedProjection("UIView"),
            "rootedObjC" => new ObjCRootedClassProjection("MyObjCClass"),
            "resilientStruct" => new NonFrozenStructProjection("MyStruct"),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };

        Assert.Equal(expected,
            CdeclMarshallingHelper.NeedsCdeclPointerOverride(optional ? new OptionalProjection(projection) : projection));
    }

    #endregion

    #region RenderWithHandleOverride

    [Fact]
    public void RenderWithHandleOverride_SkipsPayloadBufferAndEmitsDangerousGetHandle()
    {
        var plan = new MarshalPlan
        {
            SetupStatements = new List<MarshalStatement>
            {
                new MarshalStatement.Using("SwiftArray<int>", "valueSwift", "SwiftArray<int>.FromArray(value)"),
                new MarshalStatement.Using("PayloadBuffer<IntPtr>", "valueDisposable", "valueSwift.PayloadBuffer"),
                new MarshalStatement.Line("IntPtr valueBuffer = valueDisposable.Buffer;"),
            },
            PInvokeExpression = "valueBuffer"
        };

        var output = RenderOverride(plan, "value");

        // Should keep the SwiftArray using statement
        Assert.Contains("using var valueSwift = SwiftArray<int>.FromArray(value);", output);
        // Should skip PayloadBuffer using statement
        Assert.DoesNotContain("PayloadBuffer", output);
        Assert.DoesNotContain("Disposable.Buffer", output);
        // Should emit DangerousGetHandle instead
        Assert.Contains("IntPtr valueBuffer = valueSwift.Payload.DangerousGetHandle();", output);
    }

    [Fact]
    public void RenderWithHandleOverride_PreservesNonPayloadStatements()
    {
        var plan = new MarshalPlan
        {
            SetupStatements = new List<MarshalStatement>
            {
                new MarshalStatement.Line("var tempVar = SomeSetup();"),
                new MarshalStatement.Using("SwiftDictionary<string, int>", "paramSwift", "new SwiftDictionary<string, int>()"),
                new MarshalStatement.Using("PayloadBuffer<IntPtr>", "paramDisposable", "paramSwift.PayloadBuffer"),
                new MarshalStatement.Line("IntPtr paramBuffer = paramDisposable.Buffer;"),
            },
            PInvokeExpression = "paramBuffer"
        };

        var output = RenderOverride(plan, "param");

        Assert.Contains("var tempVar = SomeSetup();", output);
        Assert.Contains("using var paramSwift = new SwiftDictionary<string, int>();", output);
        Assert.DoesNotContain("PayloadBuffer", output);
        Assert.Contains("IntPtr paramBuffer = paramSwift.Payload.DangerousGetHandle();", output);
    }

    #endregion

    #region Helpers

    private static string RenderOverride(MarshalPlan plan, string variableName)
    {
        using var sw = new StringWriter();
        var writer = new CSharpWriter(sw);
        CdeclMarshallingHelper.RenderWithHandleOverride(writer, plan, variableName);
        writer.Flush();
        return sw.ToString();
    }

    #endregion
}
