// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for EnumHandler and EnumHandlerFactory.
/// </summary>
public class EnumHandlerTests
{
    #region Factory Tests

    [Fact]
    public void Factory_DispatchesEnumDeclarationsToTheEnumHandler()
    {
        var factory = new EnumHandlerFactory(NullLoggerFactory.Instance);
        var enumDecl = CreateEnumDecl("Direction");

        Assert.True(factory.Handles(enumDecl));
        Assert.IsType<EnumHandler>(factory.Construct());
    }

    [Fact]
    public void Factory_Handles_StructDecl_ReturnsFalse()
    {
        var factory = new EnumHandlerFactory(NullLoggerFactory.Instance);
        var structDecl = CreateStructDecl("Point");

        Assert.False(factory.Handles(structDecl));
    }

    [Fact]
    public void Factory_Handles_ClassDecl_ReturnsFalse()
    {
        var factory = new EnumHandlerFactory(NullLoggerFactory.Instance);
        var classDecl = CreateClassDecl("MyClass");

        Assert.False(factory.Handles(classDecl));
    }

    [Fact]
    public void Factory_Handles_ProtocolDecl_ReturnsFalse()
    {
        var factory = new EnumHandlerFactory(NullLoggerFactory.Instance);
        var protocolDecl = CreateProtocolDecl("MyProtocol");

        Assert.False(factory.Handles(protocolDecl));
    }

    #endregion

    #region Simple Enum P/Invoke in Case Factory

    [Fact]
    public void EmitEnumCaseFactory_SimpleEnumAssociatedValue_UsesCastNotPayload()
    {
        // Enum case factory with a simple enum associated value
        // used .Payload.DangerousGetHandle() which fails for C# enum types.
        // Fix: Check TypeRecordFlags.SimpleEnum and use cast to underlying type.
        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");

        // Register the outer enum (non-simple, has associated values)
        module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.VariantInfo"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "VariantInfo"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.VariantInfo"),
                MetadataAccessor = "$s10TestModule11VariantInfoOMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Enum,
                RawValueTypeName = null
            });

        // Register the simple enum (Int32 raw value, SimpleEnum flag)
        module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Variant"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Variant"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Variant"),
                MetadataAccessor = "$s10TestModule7VariantOMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
                Kind = TypeRecordKind.Enum,
                RawValueTypeName = "Int32"
            });

        typeDatabase.AddModuleDatabase(module);

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();

        var enumDecl = CreateEnumDecl("VariantInfo");
        enumDecl.ParentDecl = moduleDecl;
        enumDecl.ModuleDecl = moduleDecl;
        moduleDecl.Types.Add(enumDecl);

        var caseDecl = CreateEnumCaseDecl("info");
        caseDecl.AssociatedValues.Add(new NamedTypeSpec("TestModule.Variant"));
        caseDecl.ParentDecl = enumDecl;
        caseDecl.ModuleDecl = moduleDecl;
        enumDecl.Cases.Add(caseDecl);

        var handler = new EnumHandler(NullLogger.Instance);
        var env = handler.Marshal(enumDecl, typeDatabase);
        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(swiftOutput);
        var conductor = new Conductor(NullLoggerFactory.Instance);
        handler.Emit(csWriter, swiftWriter, env, conductor, TypeHandlerContext.Empty);

        var output = csOutput.ToString();

        // Simple enum should use cast, not .Payload.DangerousGetHandle()
        Assert.Contains("(int)variant", output);
        var import = Assert.Single(AbiContractChecker.ExtractPInvokes(output, "TestModule"),
            candidate => candidate.MethodName == "PInvoke_Info");
        Assert.Equal("int", Assert.Single(import.Parameters, parameter => parameter.Name == "variant").CSharpType);
        Assert.DoesNotContain(".Payload.DangerousGetHandle()", output);
    }

    [Fact]
    public void EmitEnumCaseFactory_SimpleEnumUInt8_UsesByteCast()
    {
        // Verify non-Int32 underlying types work: UInt8 → byte
        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");

        module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Container"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Container"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Container"),
                MetadataAccessor = "$s10TestModule9ContainerOMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Enum,
                RawValueTypeName = null
            });

        module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Priority"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Priority"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Priority"),
                MetadataAccessor = "$s10TestModule8PriorityOMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
                Kind = TypeRecordKind.Enum,
                RawValueTypeName = "UInt8"
            });

        typeDatabase.AddModuleDatabase(module);

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();

        var enumDecl = CreateEnumDecl("Container");
        enumDecl.ParentDecl = moduleDecl;
        enumDecl.ModuleDecl = moduleDecl;
        moduleDecl.Types.Add(enumDecl);

        var caseDecl = CreateEnumCaseDecl("item");
        caseDecl.AssociatedValues.Add(new NamedTypeSpec("TestModule.Priority"));
        caseDecl.ParentDecl = enumDecl;
        caseDecl.ModuleDecl = moduleDecl;
        enumDecl.Cases.Add(caseDecl);

        var handler = new EnumHandler(NullLogger.Instance);
        var env = handler.Marshal(enumDecl, typeDatabase);
        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(swiftOutput);
        var conductor = new Conductor(NullLoggerFactory.Instance);
        handler.Emit(csWriter, swiftWriter, env, conductor, TypeHandlerContext.Empty);

        var output = csOutput.ToString();

        // UInt8 underlying type → byte cast
        Assert.Contains("(byte)priority", output);
        var import = Assert.Single(AbiContractChecker.ExtractPInvokes(output, "TestModule"),
            candidate => candidate.MethodName == "PInvoke_Item");
        Assert.Equal("byte", Assert.Single(import.Parameters, parameter => parameter.Name == "priority").CSharpType);
        Assert.DoesNotContain(".Payload.DangerousGetHandle()", output);
    }

    #endregion

    #region Helper Methods

    private static EnumDecl CreateEnumDecl(
        string name,
        string moduleName = "TestModule",
        bool isFrozen = false,
        string? rawValueTypeName = null)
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
            IsFrozen = isFrozen,
            MetadataAccessor = "",
            RawValueTypeName = rawValueTypeName
        };
    }

    private static EnumCaseDecl CreateEnumCaseDecl(string name)
    {
        return new EnumCaseDecl
        {
            Name = name,
            MangledName = $"$s{name}",
            AssociatedValues = new List<TypeSpec>(),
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

    #endregion

    #region Simple enum discriminator read width (sourced from SwiftValueLayout oracle)

    [Theory]
    [InlineData(1, "(*ptr)", "(*(ptr + (int)off))")]
    [InlineData(2, "(*(short*)ptr)", "(*(short*)(ptr + (int)off))")]
    [InlineData(4, "(*(int*)ptr)", "(*(int*)(ptr + (int)off))")]
    [InlineData(8, "(*(long*)ptr)", "(*(long*)(ptr + (int)off))")]
    [InlineData(null, "(*ptr)", "(*(ptr + (int)off))")]
    public void SimpleEnumPayload_ReadsTheStoredWidthWithOrWithoutAnOffset(
        int? inlineSize, string expected, string expectedWithOffset)
    {
        var record = SimpleEnumRecord(inlineSize);

        Assert.Equal(expected, EnumHandler.GetSimpleEnumReadExpression(record, "ptr"));
        Assert.Equal(expectedWithOffset, EnumHandler.GetSimpleEnumReadExpressionWithOffset(record, "ptr", "off"));
    }

    private static TypeRecord SimpleEnumRecord(int? inlineSize) =>
        new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "SomeEnum"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.SomeEnum"),
            MetadataAccessor = "",
            Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
            Kind = TypeRecordKind.Enum,
            InlineSize = inlineSize,
        };

    #endregion
}
