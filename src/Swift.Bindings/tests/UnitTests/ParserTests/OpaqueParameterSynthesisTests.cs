// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for SynthesizeOpaqueParameter — verifies that parameter-position opaque types
/// (`some P`, `some P1 & P2`) are lowered into synthetic generic parameters with
/// the correct conformance set.
/// </summary>
public class OpaqueParameterSynthesisTests
{
    [Theory]
    [InlineData("some TestModule.MyProtocol", new[] { "TestModule.MyProtocol" })]
    [InlineData("some TestModule.P1 & TestModule.P2", new[] { "TestModule.P1", "TestModule.P2" })]
    [InlineData("some TestModule.P1 & TestModule.P2 & TestModule.P3", new[] { "TestModule.P1", "TestModule.P2", "TestModule.P3" })]
    public void Constraint_AddsOneConformancePerProtocol(string printedName, string[] expectedProtocols)
    {
        var (parser, capture) = CreateParserWithOpaqueCapture();
        var node = CreateNode("TypeNominal", "GenericTypeParam", printedName);

        var named = Assert.IsType<NamedTypeSpec>(parser.CreateTypeSpec(node));
        Assert.StartsWith("τ_opaque_", named.Name);
        var synth = Assert.Single(capture);
        // The generated where clause needs every protocol in the composition.
        Assert.Equal(expectedProtocols,
            synth.GenericConformances.Select(c => c.ConformanceTarget.ModuleQualifiedName).OrderBy(n => n, StringComparer.Ordinal));
        Assert.All(synth.GenericConformances, c => Assert.Equal(ConformanceKind.Protocol, c.Kind));
    }

    [Fact]
    public void RepeatedOpaqueParameters_GetUniqueSyntheticNames()
    {
        // Multiple `some` parameters in the same signature must not collide.
        var (parser, capture) = CreateParserWithOpaqueCapture();
        var node1 = CreateNode("TypeNominal", "GenericTypeParam", "some TestModule.P1");
        var node2 = CreateNode("TypeNominal", "GenericTypeParam", "some TestModule.P2");

        var result1 = (NamedTypeSpec)parser.CreateTypeSpec(node1);
        var result2 = (NamedTypeSpec)parser.CreateTypeSpec(node2);

        Assert.NotEqual(result1.Name, result2.Name);
        Assert.Equal(2, capture.Count);
    }

    #region Helpers

    private static (SwiftABIParser parser, List<GenericArgumentDecl> capture) CreateParserWithOpaqueCapture()
    {
        var parser = CreateMinimalParser();
        var capture = new List<GenericArgumentDecl>();

        // _opaqueParamCapture is private — set it via reflection so CreateTypeSpec
        // routes parameter-position opaque types into SynthesizeOpaqueParameter.
        var field = typeof(SwiftABIParser).GetField(
            "_opaqueParamCapture",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        field!.SetValue(parser, capture);

        return (parser, capture);
    }

    private static SwiftABIParser CreateMinimalParser()
    {
        var abiJson = JsonConvert.SerializeObject(new
        {
            ABIRoot = new
            {
                Kind = "Root",
                Name = "Root",
                PrintedName = "Root",
                Children = new object[]
                {
                    new
                    {
                        Kind = "TypeDecl",
                        DeclKind = "Module",
                        Name = "TestModule",
                        MangledName = "",
                        PrintedName = "TestModule",
                        ModuleName = "TestModule",
                        DeclAttributes = new string[0],
                        @static = false,
                        IsInternal = false,
                        GenericSig = "",
                        sugared_genericSig = "",
                        throwing = false,
                        AccessorKind = "",
                        EnumRawTypeName = "",
                        paramValueOwnership = "",
                        hasDefaultArg = false,
                        Children = new object[0],
                        Conformances = new object[0],
                        Accessors = new object[0]
                    }
                }
            }
        });

        var filePath = Path.GetTempFileName();
        File.WriteAllText(filePath, abiJson);

        var parser = new SwiftABIParser(
            filePath,
            new TypeDatabase(),
            CreateEmptyDemanglingResults(),
            NullLogger.Instance,
            SwiftInterfaceFacts.Empty);

        File.Delete(filePath);

        return parser;
    }

    private static Node CreateNode(string kind, string name, string printedName)
    {
        return new Node
        {
            Kind = kind,
            DeclKind = "",
            Name = name,
            MangledName = "",
            PrintedName = printedName,
            ModuleName = "",
            DeclAttributes = Array.Empty<string>(),
            @static = null,
            IsInternal = null,
            GenericSig = null,
            sugared_genericSig = null,
            throwing = null,
            AccessorKind = null,
            EnumRawTypeName = null,
            paramValueOwnership = null,
            hasDefaultArg = null,
            Children = Enumerable.Empty<Node>(),
            Conformances = Enumerable.Empty<Node>(),
            Accessors = Enumerable.Empty<Node>()
        };
    }

    private static BindingsGeneration.Demangling.DemanglingResults CreateEmptyDemanglingResults()
    {
        var ctor = typeof(BindingsGeneration.Demangling.DemanglingResults).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            new[] { typeof(BindingsGeneration.Demangling.IReduction[]), typeof(HashSet<string>) },
            modifiers: null);
        if (ctor == null)
            throw new InvalidOperationException("Could not find DemanglingResults constructor");
        return (BindingsGeneration.Demangling.DemanglingResults)ctor.Invoke(
            new object[] { Array.Empty<BindingsGeneration.Demangling.IReduction>(), new HashSet<string>() });
    }

    #endregion
}
