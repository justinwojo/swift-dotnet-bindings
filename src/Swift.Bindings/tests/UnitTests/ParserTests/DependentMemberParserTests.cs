// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for DependentMember parsing fix — verifies that CreateTypeSpec correctly
/// produces AssociatedTypeReferenceSpec for TypeNominal nodes with Name="DependentMember".
/// </summary>
public class DependentMemberParserTests
{
    [Theory]
    [InlineData("τ_0_0.Element", "τ_0_0", "Element")]
    [InlineData("Self.Iterator", "Self", "Iterator")]
    public void CreateTypeSpec_DependentMember_ProducesAssociatedTypeReferenceSpec(
        string printedName, string root, string associatedType)
    {
        var parser = CreateMinimalParser();
        var node = Nominal("DependentMember", printedName);

        var spec = Assert.IsType<AssociatedTypeReferenceSpec>(parser.CreateTypeSpec(node));
        Assert.Equal(root, spec.BaseType);
        Assert.Equal(associatedType, spec.AssociatedTypeName);
    }

    [Fact]
    public void CreateTypeSpec_RegularNominal_StillProducesNamedTypeSpec()
    {
        // Regular nominal types should still work as before
        var node = Nominal("String", "Swift.String");
        var parser = CreateMinimalParser();

        var result = parser.CreateTypeSpec(node);

        var namedSpec = Assert.IsType<NamedTypeSpec>(result);
        Assert.Equal("Swift.String", namedSpec.Name);
    }

    [Fact]
    public void CreateTypeSpec_OpaqueTypeArchetype_StillHandled()
    {
        // OpaqueTypeArchetype should still take its dedicated code path
        var node = Nominal("OpaqueTypeArchetype", "some TestModule.MyProtocol");
        var parser = CreateMinimalParser();

        var result = parser.CreateTypeSpec(node);

        // OpaqueTypeArchetype produces a ProtocolListTypeSpec with IsOpaque
        var protocolList = Assert.IsType<ProtocolListTypeSpec>(result);
        Assert.True(protocolList.IsOpaque);
    }

    [Theory]
    [InlineData("some Swift.Sendable & _Concurrency.AsyncSequence<TestModule.Level, any Swift.Error>", "TestModule.Level")]
    [InlineData("some _Concurrency.AsyncSequence<any TestModule.Gauge & Swift.Sendable, Swift.Never> & Swift.Sendable", "TestModule.Gauge")]
    public void CreateTypeSpec_OpaqueTypeArchetype_KeepsThePrimaryAssociatedTypeArguments(string printedName, string elementName)
    {
        // The archetype's children name AsyncSequence without its arguments; the printed name is
        // the only place the element and failure types survive.
        var node = Nominal("OpaqueTypeArchetype", printedName);
        node.Children = new[]
        {
            Nominal("Sendable", "Swift.Sendable"),
            Nominal("AsyncSequence", "_Concurrency.AsyncSequence"),
        };
        var parser = CreateMinimalParser();

        var protocolList = Assert.IsType<ProtocolListTypeSpec>(parser.CreateTypeSpec(node));

        Assert.True(protocolList.IsOpaque);
        Assert.All(protocolList.Protocols.Keys, p => Assert.Empty(p.GenericParameters));
        var constraint = Assert.Single(protocolList.OpaqueParameterizedConstraints);
        Assert.Equal("_Concurrency.AsyncSequence", constraint.Name);
        Assert.Equal(2, constraint.GenericParameters.Count);
        Assert.Contains(elementName, constraint.GenericParameters[0].ToString());
    }

    [Fact]
    public void CreateTypeSpec_OpaqueTypeArchetype_WithoutArguments_RecordsNoConstraint()
    {
        var node = Nominal("OpaqueTypeArchetype", "some TestModule.MyProtocol & Swift.Sendable");
        var parser = CreateMinimalParser();

        var protocolList = Assert.IsType<ProtocolListTypeSpec>(parser.CreateTypeSpec(node));

        Assert.Empty(protocolList.OpaqueParameterizedConstraints);
    }

    #region Helpers

    private static SwiftABIParser CreateMinimalParser()
    {
        var root = new RootNode
        {
            Kind = "Root",
            Name = "Root",
            PrintedName = "Root",
            Children = [Nominal("TestModule", "TestModule") with
            {
                Kind = "TypeDecl",
                DeclKind = "Module",
                ModuleName = "TestModule"
            }]
        };

        var filePath = Path.GetTempFileName();
        try
        {
            File.WriteAllText(filePath, JsonConvert.SerializeObject(new ABIRootNode { ABIRoot = root }));
            return new SwiftABIParser(filePath, new TypeDatabase(), CreateEmptyDemanglingResults(),
                NullLogger.Instance, SwiftInterfaceFacts.Empty);
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    private static Node Nominal(string name, string printedName) => new()
    {
        Kind = "TypeNominal",
        DeclKind = "",
        Name = name,
        MangledName = "",
        PrintedName = printedName,
        ModuleName = "",
        DeclAttributes = [],
        @static = null,
        IsInternal = null,
        GenericSig = null,
        sugared_genericSig = null,
        throwing = null,
        AccessorKind = null,
        EnumRawTypeName = null,
        paramValueOwnership = null,
        hasDefaultArg = null,
        Children = [],
        Conformances = [],
        Accessors = []
    };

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
