// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for generic method emission including where clauses.
/// </summary>
public class GenericMethodEmitterTests
{
    #region NameProvider.GetGenericTypeMapping Tests

    [Fact]
    public void GetGenericTypeMapping_SingleParameter_ReturnsT0()
    {
        var methodDecl = CreateGenericMethodDecl(new[] { "τ_0_0" });

        var mapping = NameProvider.GetGenericTypeMapping(methodDecl);

        Assert.True(methodDecl.IsGeneric);
        Assert.Single(mapping);
        Assert.True(mapping.ContainsKey("τ_0_0"));
        Assert.Equal("T0", mapping["τ_0_0"].TypeParameter);
    }

    [Fact]
    public void GetGenericTypeMapping_MultipleParameters_ReturnsT0T1T2()
    {
        var methodDecl = CreateGenericMethodDecl(new[] { "τ_0_0", "τ_0_1", "τ_0_2" });

        var mapping = NameProvider.GetGenericTypeMapping(methodDecl);

        Assert.Equal(3, mapping.Count);
        Assert.Equal("T0", mapping["τ_0_0"].TypeParameter);
        Assert.Equal("T1", mapping["τ_0_1"].TypeParameter);
        Assert.Equal("T2", mapping["τ_0_2"].TypeParameter);
    }

    [Fact]
    public void GetGenericTypeMapping_EmptyParameters_ReturnsEmptyMapping()
    {
        var methodDecl = CreateGenericMethodDecl(Array.Empty<string>());

        var mapping = NameProvider.GetGenericTypeMapping(methodDecl);

        Assert.False(methodDecl.IsGeneric);
        Assert.Empty(mapping);
    }

    #endregion

    [Theory]
    [InlineData("ImageProcessing", "", "", "IImageProcessing")]
    [InlineData("Equatable", "MyType", "", "IEquatable<MyType>")]
    [InlineData("Sendable", "", "", "ISendable")]
    [InlineData("Hashable", "", "Swift", "ISwiftHashable")]
    [InlineData("Collection", "", "Swift", "ISwiftCollection")]
    [InlineData("Collection", "", "MyModule", "ICollection")]
    [InlineData("Encodable", "", "Swift", "ISwiftEncodable")]
    [InlineData("Decodable", "", "Swift", "ISwiftDecodable")]
    [InlineData("Encodable", "", "MyModule", "IEncodable")]
    [InlineData("DataProtocol", "", "NetworkLib", "IDataProtocol")]
    public void GetInterfaceName_ProjectsTheProtocolInItsModule(
        string protocol, string typeName, string module, string expected)
    {
        Assert.Equal(expected, NameProvider.GetInterfaceName(protocol, typeName, module));
    }

    #region NameProvider Protocol Witness Table Tests

    [Fact]
    public void GetProtocolWitnessTableName_ReturnsCorrectFormat()
    {
        var result = NameProvider.GetProtocolWitnessTableName("T0", "ImageProcessing");

        Assert.Equal("T0ImageProcessingPWT", result);
    }

    [Fact]
    public void GetMetadataName_ReturnsCorrectFormat()
    {
        var result = NameProvider.GetMetadataName("T0");

        Assert.Equal("T0Metadata", result);
    }

    #endregion

    #region Helper Methods

    private static MethodDecl CreateGenericMethodDecl(string[] genericParamNames)
    {
        var genericParams = genericParamNames.Select(name =>
            new GenericArgumentDecl(
                name,
                name,
                new List<GenericParameterConformance>(),
                new List<GenericParameterConformance>()
            )
        ).ToList();

        return new MethodDecl
        {
            Name = "TestMethod",
            MangledName = "$s10TestModule10TestMethodyxxlF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = new TupleTypeSpec(new List<TypeSpec>()),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = genericParams,
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static MethodDecl CreateGenericMethodDeclWithConformances(
        string[] genericParamNames,
        Dictionary<string, string[]> conformances)
    {
        var genericParams = genericParamNames.Select(name =>
        {
            var paramConformances = conformances.TryGetValue(name, out var protos)
                ? protos.Select(p => new GenericParameterConformance(
                    new[] { name },
                    SwiftTypeName.FromModuleQualifiedName(p),
                    ConformanceKind.Protocol
                )).ToList()
                : new List<GenericParameterConformance>();

            return new GenericArgumentDecl(
                name,
                name,
                paramConformances,
                new List<GenericParameterConformance>()
            );
        }).ToList();

        return new MethodDecl
        {
            Name = "TestMethod",
            MangledName = "$s10TestModule10TestMethodyxxlF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = new TupleTypeSpec(new List<TypeSpec>()),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = genericParams,
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    #endregion
}
