// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for ProtocolHandler and ProtocolHandlerFactory.
/// </summary>
public class ProtocolHandlerTests
{
    #region Factory Tests

    [Fact]
    public void Factory_RoutesOnlyProtocolsAndConstructsTheirHandler()
    {
        var factory = new ProtocolHandlerFactory(NullLoggerFactory.Instance);
        Assert.True(factory.Handles(CreateProtocolDecl("Loadable")), "protocol");
        Assert.False(factory.Handles(CreateStructDecl("Point")), "struct");
        Assert.False(factory.Handles(CreateClassDecl("Object")), "class");
        Assert.False(factory.Handles(CreateEnumDecl("Mode")), "enum");
        Assert.IsType<ProtocolHandler>(factory.Construct());
    }

    #endregion

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public void CanBeExistential_RequiresNoSelfOrAssociatedTypeRequirements(
        bool hasSelfRequirement, bool hasAssociatedType, bool expected)
    {
        var protocol = CreateProtocolDecl("ValueSource");
        protocol.HasSelfRequirement = hasSelfRequirement;
        if (hasAssociatedType)
            protocol.AssociatedTypes.Add(new AssociatedTypeDecl { Name = "Element" });

        Assert.Equal(expected, protocol.CanBeExistential);
    }

    #region Unsupported Module Skip Tests

    [Theory]
    [InlineData("SwiftUI.Color", false, true)]
    [InlineData("Swift.Int", false, false)]
    [InlineData("SwiftUI.Color", true, false)]
    [InlineData("Combine.AnyPublisher", false, true)]
    public void HasMembersReferencingUnsupportedModule_ChecksInstancePropertyType(
        string swiftType, bool isStatic, bool expected)
    {
        var protocol = CreateProtocolDecl("ValueSource");
        protocol.Properties.Add(CreatePropertyDecl("value", swiftType, isStatic));

        Assert.Equal(expected, ModuleHandler.HasMembersReferencingUnsupportedModule(protocol));
    }

    [Fact]
    public void HasMembersReferencingUnsupportedModule_MethodWithSwiftUIArg_ReturnsTrue()
    {
        var protocolDecl = CreateProtocolDecl("Renderer");
        protocolDecl.Methods.Add(CreateMethodWithNamedParameter("render", "color", "SwiftUI.Color"));

        Assert.True(ModuleHandler.HasMembersReferencingUnsupportedModule(protocolDecl));
    }

    [Fact]
    public void HasMembersReferencingUnsupportedModule_EmptyProtocol_ReturnsFalse()
    {
        var protocolDecl = CreateProtocolDecl("EmptyProtocol");

        Assert.False(ModuleHandler.HasMembersReferencingUnsupportedModule(protocolDecl));
    }

    #endregion

    #region Default interface overloads

    [Fact]
    public void DimOverload_EmitsImplicitlyPublicIntForwarder()
    {
        var method = CreateMethodWithNamedParameter("skip", "count", "Swift.Int");
        var output = EmitDimOverload(method);

        Assert.Contains("void Skip(int count) => Skip((nint)count);", output);

        Assert.DoesNotContain("public ", output);
        Assert.DoesNotContain("private ", output);
    }

    [Fact]
    public void DimOverload_NuintParam_EmitsUintDim()
    {
        var method = CreateMethodWithNamedParameter("index", "position", "Swift.UInt");
        var output = EmitDimOverload(method);

        Assert.Contains("void Index(uint position) => Index((nuint)position);", output);
    }

    [Theory]
    [InlineData("Swift.Int", "int", "nint", "setLimit", "limit")]
    [InlineData("Swift.UInt", "uint", "nuint", "setIndex", "position")]
    public void DimOverload_OptionalNativeInt_ForwardsUsingNullableCarrier(
        string swiftType, string narrowed, string native, string name, string parameter)
    {
        var optional = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec(swiftType));
        var method = CreateMethodDeclWithTypeSpecParam(name, parameter, optional);
        var output = EmitDimOverload(method);

        Assert.Contains($"{narrowed}? {parameter}", output);
        Assert.Contains($"({native}?){parameter}", output);
    }

    [Fact]
    public void DimOverload_NoNintParams_EmitsNothing()
    {
        var method = CreateMethodWithNamedParameter("getName", "id", "Swift.String");
        var output = EmitDimOverload(method);

        Assert.Equal(string.Empty, output);
    }

    [Fact]
    public void DimOverload_AsyncMethod_Skipped()
    {
        var method = CreateMethodWithNamedParameter("fetch", "count", "Swift.Int");
        method.IsAsync = true;
        var output = EmitDimOverload(method);

        Assert.Equal(string.Empty, output);
    }

    [Fact]
    public void DimOverload_ReturnTypeNotNarrowed()
    {
        // DIM return types stay as nint/nuint — same overload resolution safety
        var method = CreateMethodWithNamedParameter("getCount", "offset", "Swift.Int",
            returnType: new NamedTypeSpec("Swift.Int"));
        var output = EmitDimOverload(method);

        // Return type should resolve to nint (not narrowed to int)
        Assert.Contains("GetCount(int offset) => GetCount((nint)offset);", output);
        Assert.DoesNotContain("(int)GetCount", output);
    }

    [Fact]
    public void DimOverload_DuplicateKey_SkipsSecond()
    {
        var method = CreateMethodWithNamedParameter("process", "count", "Swift.Int");
        var typeDb = CreateDimTypeDatabase();
        var keys = new HashSet<string>();
        var handler = new ProtocolHandler(NullLogger.Instance);

        // First emission
        var writer1 = new StringWriter();
        var csWriter1 = new CSharpWriter(writer1);
        handler.TryEmitInterfaceMethodNintOverload(csWriter1, method, typeDb, null, keys);
        var firstOutput = writer1.ToString();

        // Second emission with same method
        var writer2 = new StringWriter();
        var csWriter2 = new CSharpWriter(writer2);
        handler.TryEmitInterfaceMethodNintOverload(csWriter2, method, typeDb, null, keys);
        var secondOutput = writer2.ToString();

        Assert.NotEmpty(firstOutput);
        Assert.Equal(string.Empty, secondOutput);
    }

    [Fact]
    public void DimOverload_NullableRefParamNormalized_CollidesWithNonNullable()
    {
        // C# overload identity ignores nullable annotations on reference types:
        // Method(int, string?) ≡ Method(int, string) for overload resolution.
        // DIM key must normalize nullable ref params to match normal protocol dedup.
        var typeDb = CreateDimTypeDatabase();
        var keys = new HashSet<string>();
        var handler = new ProtocolHandler(NullLogger.Instance);

        // Pre-populate with the non-nullable signature (as if EmitInterfaceMethod already emitted it)
        keys.Add("SetItem(int,string)");

        // Method with nint param + Optional<String> param → DIM key should normalize to SetItem(int,string)
        var optString = new NamedTypeSpec("Swift.Optional");
        optString.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        var method = CreateMethodDeclWithTwoParams("setItem",
            ("index", new NamedTypeSpec("Swift.Int")),
            ("name", optString));

        var writer = new StringWriter();
        var csWriter = new CSharpWriter(writer);
        handler.TryEmitInterfaceMethodNintOverload(csWriter, method, typeDb, null, keys);

        // DIM should be skipped because normalized key "SetItem(int,string)" already exists
        Assert.Equal(string.Empty, writer.ToString());
    }

    [Fact]
    public void DimOverload_InOutNativeIntParam_IsNotNarrowed()
    {
        // An inout native-int param cannot take the narrowed view: it carries a value back out, so a
        // 32-bit window would truncate the result, and `ref` cannot bind the `(nint)x` rvalue the
        // forwarder would have to pass. With a narrowable sibling present the DIM is still worth
        // emitting — the sibling narrows, the inout param stays `ref nint` and is forwarded as-is.
        var method = CreateMethodDeclWithTwoParams("advance",
            ("cursor", new NamedTypeSpec("Swift.Int")),
            ("step", new NamedTypeSpec("Swift.Int")));
        method.CSSignature[1].IsInOut = true;

        var output = EmitDimOverload(method);

        // The test database spells the native int as System.IntPtr, which is the same type `nint`
        // names; what matters is that the parameter keeps its pointer width and its `ref`.
        Assert.Contains("ref System.IntPtr cursor", output);
        Assert.Contains("ref cursor", output);
        Assert.Contains("int step", output);
        Assert.Contains("(nint)step", output);
        Assert.DoesNotContain("(nint)cursor", output);
    }

    [Fact]
    public void DimOverload_OnlyNarrowableParamIsInOut_EmitsNothing()
    {
        // Nothing left to narrow once the inout param is excluded, so there is no convenience
        // overload to offer — the same outcome the concrete-type emitter reaches.
        var method = CreateMethodWithNamedParameter("advance", "cursor", "Swift.Int");
        method.CSSignature[1].IsInOut = true;

        var output = EmitDimOverload(method);

        Assert.Equal(string.Empty, output);
    }

    private string EmitDimOverload(MethodDecl method)
    {
        var typeDb = CreateDimTypeDatabase();
        var keys = new HashSet<string>();
        var handler = new ProtocolHandler(NullLogger.Instance);
        var writer = new StringWriter();
        var csWriter = new CSharpWriter(writer);
        handler.TryEmitInterfaceMethodNintOverload(csWriter, method, typeDb, null, keys);
        return writer.ToString();
    }

    private static TypeDatabase CreateDimTypeDatabase()
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "IntPtr"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.UInt"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "UIntPtr"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.UInt"),
                MetadataAccessor = "$sSuMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "String"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        return typeDatabase;
    }

    private static MethodDecl CreateMethodWithNamedParameter(
        string name, string paramName, string paramSwiftType,
        TypeSpec? returnType = null)
    {
        var csSignature = new List<ArgumentDecl>
        {
            new()
            {
                SwiftTypeSpec = returnType ?? TupleTypeSpec.Empty,
                Name = "",
                PrivateName = "",
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null
            },
            new()
            {
                SwiftTypeSpec = new NamedTypeSpec(paramSwiftType),
                Name = paramName,
                PrivateName = paramName,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null
            }
        };

        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static MethodDecl CreateMethodDeclWithTypeSpecParam(
        string name, string paramName, TypeSpec paramType)
    {
        var csSignature = new List<ArgumentDecl>
        {
            new()
            {
                SwiftTypeSpec = TupleTypeSpec.Empty,
                Name = "",
                PrivateName = "",
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null
            },
            new()
            {
                SwiftTypeSpec = paramType,
                Name = paramName,
                PrivateName = paramName,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null
            }
        };

        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static MethodDecl CreateMethodDeclWithTwoParams(
        string name,
        (string name, TypeSpec type) param1,
        (string name, TypeSpec type) param2)
    {
        var csSignature = new List<ArgumentDecl>
        {
            new()
            {
                SwiftTypeSpec = TupleTypeSpec.Empty,
                Name = "",
                PrivateName = "",
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null
            },
            new()
            {
                SwiftTypeSpec = param1.type,
                Name = param1.name,
                PrivateName = param1.name,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null
            },
            new()
            {
                SwiftTypeSpec = param2.type,
                Name = param2.name,
                PrivateName = param2.name,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null
            }
        };

        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    #endregion

    #region Helper Methods

    private static ProtocolDecl CreateProtocolDecl(string name, string moduleName = "TestModule")
    {
        return new ProtocolDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{name}"),
            MangledName = $"$s{moduleName.Length}{moduleName}{name.Length}{name}P",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            AssociatedTypes = new List<AssociatedTypeDecl>(),
            InheritedProtocols = new List<NamedTypeSpec>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    private static StructDecl CreateStructDecl(string name, string moduleName = "TestModule")
    {
        return new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{name}"),
            MangledName = $"$s{moduleName.Length}{moduleName}{name.Length}{name}VN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsFrozen = true,
            MetadataAccessor = ""
        };
    }

    private static ClassDecl CreateClassDecl(string name, string moduleName = "TestModule")
    {
        return new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{name}"),
            MangledName = $"$s{moduleName.Length}{moduleName}{name.Length}{name}CN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    private static EnumDecl CreateEnumDecl(string name, string moduleName = "TestModule")
    {
        return new EnumDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{name}"),
            MangledName = $"$s{moduleName.Length}{moduleName}{name.Length}{name}ON",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            Cases = new List<EnumCaseDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsFrozen = false,
            MetadataAccessor = ""
        };
    }

    private static PropertyDecl CreatePropertyDecl(
        string name,
        string typeName,
        bool isStatic)
    {
        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = new NamedTypeSpec(typeName),
            IsStatic = isStatic,
            HasStorage = false,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    #endregion
}
