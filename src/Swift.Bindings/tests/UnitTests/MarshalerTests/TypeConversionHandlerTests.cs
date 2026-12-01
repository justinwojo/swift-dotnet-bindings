// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Diagnostics.CodeAnalysis;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for the TypeConversionHandler which handles type detection, disposal helpers,
/// and native type remapping (URL → NSUrl, Data → NSData).
/// </summary>
public class TypeConversionHandlerTests
{
    private readonly TypeConversionHandler _handler;
    private readonly MockTypeDatabase _mockDatabase;

    public TypeConversionHandlerTests()
    {
        _mockDatabase = new MockTypeDatabase();
        _handler = new TypeConversionHandler(_mockDatabase);
    }

    [Theory]
    [InlineData("Swift.String", true, false, false, true)]
    [InlineData("Swift.Array", false, true, false, true)]
    [InlineData("Swift.Optional", false, false, true, true)]
    [InlineData("Swift.Set", false, false, false, true)]
    [InlineData("Swift.Int", false, false, false, false)]
    public void ClassifiesNamedType(
        string swiftName, bool isString, bool isArray, bool isOptional, bool isConvertible)
    {
        var type = swiftName is "Swift.Array" or "Swift.Optional" or "Swift.Set"
            ? new NamedTypeSpec(swiftName, new NamedTypeSpec("Swift.Int"))
            : new NamedTypeSpec(swiftName);

        Assert.Equal(isString, _handler.IsSwiftString(type));
        Assert.Equal(isArray, _handler.IsSwiftArray(type));
        Assert.Equal(isOptional, _handler.IsSwiftOptional(type));
        Assert.Equal(isConvertible, _handler.IsConvertibleType(type));
    }

    [Fact]
    public void NullAndNonNamedTypesAreNotConvertible()
    {
        Assert.False(_handler.IsSwiftString(null));
        Assert.False(_handler.IsSwiftArray(null));
        Assert.False(_handler.IsSwiftOptional(null));

        var emptyTuple = TupleTypeSpec.Empty;
        Assert.False(_handler.IsSwiftString(emptyTuple));
        Assert.False(_handler.IsConvertibleType(emptyTuple));
    }

    #region MockTypeDatabase

    private class MockTypeDatabase : ITypeDatabase
    {
        private readonly Dictionary<string, TypeRecord> _types;

        public string AsyncLibraryName => null!;

        public MockTypeDatabase()
        {
            _types = new Dictionary<string, TypeRecord>
            {
                ["Swift.Int"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.NIntType,
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct
                },
                ["Swift.Bool"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Boolean"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct
                },
                ["Swift.String"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Struct
                },
                ["Swift.Array"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftArray"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Array"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Struct
                },
                ["Swift.Optional"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftOptional"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Enum
                }
            };
        }

        public string GetLibraryPath(string moduleName) => $"lib{moduleName}.dylib";

        public bool IsTypeProcessed(SwiftTypeName swiftTypeName) =>
            _types.ContainsKey(swiftTypeName.ModuleQualifiedName);

        public bool TryGetTypeRecord(SwiftTypeName swiftTypeName, [NotNullWhen(true)] out TypeRecord? record)
        {
            if (_types.TryGetValue(swiftTypeName.ModuleQualifiedName, out var typeRecord))
            {
                record = typeRecord;
                return true;
            }
            record = null;
            return false;
        }

        public void UpdateTypeRecord(SwiftTypeName name, TypeRecord record) { }
    }

    #endregion
}
