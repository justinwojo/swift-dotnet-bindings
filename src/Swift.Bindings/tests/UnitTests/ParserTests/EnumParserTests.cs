// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for EnumDecl and enum-related parsing functionality.
/// </summary>
public class EnumParserTests
{
    [Theory]
    [InlineData(null, null, false)]
    [InlineData("", "", false)]
    [InlineData("Int", "Int", true)]
    [InlineData("Swift.String", "String", true)]
    public void RawValueType_NormalizesSwiftNamesAndDeterminesRawRepresentability(
        string rawType, string expectedName, bool expectedRawRepresentable)
    {
        var declaration = CreateEnumDecl("RawValues");
        declaration.RawValueTypeName = rawType;

        Assert.Equal(expectedName, declaration.RawValueTypeName);
        Assert.Equal(expectedRawRepresentable, declaration.IsRawRepresentable);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 0)]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    public void AssociatedValues_ClassifyCasesAndContainingEnum(int plainCases, int payloadWidth)
    {
        var declaration = CreateEnumDecl("Cases");
        for (var i = 0; i < plainCases; i++)
            declaration.Cases.Add(CreateEnumCaseDecl($"plain{i}"));
        if (payloadWidth > 0)
        {
            var payload = CreateEnumCaseDecl("payload");
            for (var i = 0; i < payloadWidth; i++)
                payload.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
            declaration.Cases.Add(payload);
        }

        Assert.Equal(payloadWidth > 0, declaration.HasAssociatedValueCases);
        for (var index = 0; index < declaration.Cases.Count; index++)
        {
            var item = declaration.Cases[index];
            var expectedWidth = index < plainCases ? 0 : payloadWidth;
            Assert.True(item.HasAssociatedValues == (expectedWidth > 0)
                && item.AssociatedValues.Count == expectedWidth,
                $"{item.Name}: expected {expectedWidth} associated values");
        }
    }

    #region Single-Tuple-Payload Detection

    [Theory]
    // Single UNLABELED tuple-typed associated value → double paren around the param clause.
    [InlineData("((Swift.Int32, SwiftBindingsTestLib.BoxedCounter)) -> SwiftBindingsTestLib.TaggedDelivery", true)]
    [InlineData("((Swift.Int, Swift.Bool)) -> Module.Pair", true)]
    // N separate values → single paren.
    [InlineData("(Swift.Int32, Swift.String) -> Module.NetworkResponse", false)]
    // Single non-tuple value → single paren, single element.
    [InlineData("(Swift.Int32) -> Module.Boxed", false)]
    // Labeled single tuple → handled by OuterTupleLabel, not this detector (label breaks the
    // leading-paren shape, so this returns false by design).
    [InlineData("(label: (a: Swift.Int, b: Swift.Int)) -> Module.Labeled", false)]
    // Two values where the FIRST is a tuple → not a single tuple payload.
    [InlineData("((Swift.Int, Swift.Int), Swift.Bool) -> Module.Mixed", false)]
    // No associated values.
    [InlineData("Module.Plain.Type -> Module.Plain", false)]
    [InlineData("", false)]
    public void IsSingleTupleAssociatedValueParam_ClassifiesByParenNesting(string funcPrintedName, bool expected)
    {
        Assert.Equal(expected, SwiftABIParser.IsSingleTupleAssociatedValueParam(funcPrintedName));
    }

    #endregion

    #region Helper Methods

    private static EnumDecl CreateEnumDecl(string name)
    {
        return new EnumDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}O",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Cases = new List<EnumCaseDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsFrozen = true,
            MetadataAccessor = string.Empty
        };
    }

    private static EnumCaseDecl CreateEnumCaseDecl(string name)
    {
        return new EnumCaseDecl
        {
            Name = name,
            MangledName = $"$s10TestModule9TestEnumO{name.Length}{name}yA2CmF",
            AssociatedValues = new List<TypeSpec>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    #endregion
}
