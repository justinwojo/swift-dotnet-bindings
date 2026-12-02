// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// <c>any Encodable</c> and <c>any Decodable</c> have no generated proxy, since no C# type can
/// implement their requirements; the runtime's carriers stand where a proxy class would, so every
/// position that wraps or constructs a proxy (returns, optionals, witnesses, pass-back) reaches a
/// class that exists. A composition naming either protocol still has no class.
/// </summary>
public class CodingExistentialCarrierTests
{
    [Theory]
    [InlineData("Swift.Encodable", "global::Swift.Runtime.SwiftEncodableExistential")]
    [InlineData("Swift.Decodable", "global::Swift.Runtime.SwiftDecodableExistential")]
    public void CodingExistential_IsCarriedByTheRuntimeCarrier(string protocol, string carrier)
    {
        var handler = new ExistentialHandler(CreateTypeDatabase()) { CurrentModuleName = "TestModule" };
        var existential = new ProtocolListTypeSpec(new[] { new NamedTypeSpec(protocol) });

        Assert.True(handler.TryGetRuntimeCodingCarrier(existential, out var resolved));
        Assert.Equal(carrier, resolved);
        Assert.Equal(carrier, handler.GetProxyClassName(existential));
        Assert.Equal(carrier, handler.GetQualifiedProxyClassName(existential));
        Assert.True(handler.TryGetFilteredProxyClassName(existential, out var filtered));
        Assert.Equal(carrier, filtered);
        Assert.False(handler.IsProxyStructurallyNeverEmitted(existential));

        // A pure read projects to the protocol's interface, the carrier's base, not `object`.
        var readType = handler.GetPublicExistentialType(existential, allowUnionProjection: true);
        Assert.NotEqual("object", readType);
        Assert.Equal(handler.GetPublicExistentialType(existential), readType);
    }

    [Fact]
    public void CompositionNamingACodingProtocol_HasNoCarrier()
    {
        var handler = new ExistentialHandler(CreateTypeDatabase()) { CurrentModuleName = "TestModule" };
        var composition = new ProtocolListTypeSpec(new[]
        {
            new NamedTypeSpec("Swift.Encodable"),
            new NamedTypeSpec("TestModule.Tagged"),
        });

        Assert.False(handler.TryGetRuntimeCodingCarrier(composition, out _));
        Assert.True(handler.IsProxyStructurallyNeverEmitted(composition));
    }

    [Theory]
    [InlineData("Swift.Encodable")]
    [InlineData("Swift.Decodable")]
    public void CompositionWithAnObjectiveCProtocol_HasNoCarrier(string protocol)
    {
        // The Objective-C protocol has no C# interface to name, but it still makes the existential
        // class-bound, so the carrier's opaque one-witness-table container would not match it.
        var handler = new ExistentialHandler(CreateTypeDatabase()) { CurrentModuleName = "TestModule" };
        var composition = new ProtocolListTypeSpec(new[]
        {
            new NamedTypeSpec(protocol),
            new NamedTypeSpec("Foundation.NSCopying"),
        });

        Assert.True(TypeDatabaseExtensions.IsObjCExistentialBridgedProtocol(new NamedTypeSpec("Foundation.NSCopying")));
        Assert.False(handler.IsStdlibCodingExistential(composition));
        Assert.False(handler.TryGetRuntimeCodingCarrier(composition, out _));
        Assert.NotEqual("global::Swift.Runtime.SwiftEncodableExistential", handler.GetProxyClassName(composition));
        Assert.NotEqual("global::Swift.Runtime.SwiftDecodableExistential", handler.GetProxyClassName(composition));
    }

    private static TypeDatabase CreateTypeDatabase()
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        foreach (var (swiftName, csharpName) in new[] { ("Encodable", "ISwiftEncodable"), ("Decodable", "ISwiftDecodable") })
        {
            swiftModule.RegisterType(
                SwiftTypeName.FromModuleQualifiedName($"Swift.{swiftName}"),
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", csharpName),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"Swift.{swiftName}"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.None,
                    Kind = TypeRecordKind.Protocol,
                });
        }
        typeDatabase.AddModuleDatabase(swiftModule);
        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Tagged"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "ITagged"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Tagged"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol,
            });
        typeDatabase.AddModuleDatabase(testModule);
        return typeDatabase;
    }
}
