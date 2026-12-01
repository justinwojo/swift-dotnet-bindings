// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Reflection;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for enum case associated value type resolution (GetCSharpTypeNameForEnumCase).
/// Exercises the IsBoundGeneric guard added to prevent NotSupportedException for
/// non-bound generic types like UnsafePointer{T}.
/// </summary>
public class EnumCaseAssociatedValueTests
{
    [Theory]
    [InlineData("Swift.UnsafePointer", "Swift.UInt8")]
    [InlineData("Swift.UnsafeMutablePointer", "Swift.Int")]
    [InlineData("Swift.Optional", "Swift.Int")]
    public void GetCSharpTypeNameForEnumCase_ResolvesPointerAndOptionalPayloads(string type, string payload)
    {
        var typeDatabase = CreateTypeDatabase();
        var boundGenericsHandler = new BoundGenericsHandler(typeDatabase);
        var spec = new NamedTypeSpec(type);
        spec.GenericParameters.Add(new NamedTypeSpec(payload));

        // Pointer specs take the fallback despite containing generic parameters. The
        // Optional is a genuine bound generic and takes the other path.
        var result = InvokeGetCSharpTypeNameForEnumCase(spec, typeDatabase, boundGenericsHandler);
        Assert.NotNull(result);
        Assert.NotEmpty(result);
    }

    /// <summary>
    /// Invokes the private static GetCSharpTypeNameForEnumCase via reflection.
    /// </summary>
    private static string InvokeGetCSharpTypeNameForEnumCase(
        TypeSpec typeSpec, ITypeDatabase typeDatabase, BoundGenericsHandler boundGenericsHandler)
    {
        var method = typeof(EnumHandler).GetMethod(
            "GetCSharpTypeNameForEnumCase",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        return (string)method!.Invoke(null, new object?[] { typeSpec, typeDatabase, boundGenericsHandler, null, null })!;
    }

    private static TypeDatabase CreateTypeDatabase()
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        typeDatabase.AddModuleDatabase(testModule);
        return typeDatabase;
    }
}
