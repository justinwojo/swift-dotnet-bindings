// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// A throwing member that takes a generic argument <c>inout</c> writes the argument back after the
/// call and before it checks for Swift's error, so a value Swift wrote reaches the caller even when
/// Swift threw. The write-back can itself throw. When Swift threw too, Swift's error is still the
/// call's outcome: it is raised from the write-back's exit, which is what releases the error Swift
/// handed over. Rethrowing the write-back's exception instead would orphan it.
/// </summary>
public class GenericInoutWritebackErrorTests
{
    [Theory]
    [InlineData("Swift.Int32")]
    [InlineData("TestModule.Holder")]
    public void ThrowingWriteback_AfterASwiftError_RaisesSwiftsError(string resultType)
    {
        var (moduleDecl, typeDb) = CreateEnvironment();
        var parent = CreateGenericClass(moduleDecl);
        var value = Param("value", new NamedTypeSpec("τ_0_0"));
        value.IsInOut = true;
        var method = CreateMethod("check", parent, moduleDecl, new NamedTypeSpec(resultType), value);
        method.Throws = true;

        var body = Emit(method, typeDb);

        var writeback = body.IndexOf("MarshalBorrowedValueFromSlot<", StringComparison.Ordinal);
        Assert.True(writeback > 0, body);
        // Some exit of the write-back raises Swift's error, which releases it, before the write-back's
        // own exception would leave. (A class result's exit also releases the unread instance.)
        bool raisesSwiftError = false;
        for (var catchStart = body.IndexOf("catch", writeback, StringComparison.Ordinal);
             catchStart > 0;
             catchStart = body.IndexOf("catch", catchStart + 1, StringComparison.Ordinal))
        {
            var rethrow = body.IndexOf("throw;", catchStart, StringComparison.Ordinal);
            var errorRaised = body.IndexOf("SBW_ReleaseError", catchStart, StringComparison.Ordinal);
            raisesSwiftError |= rethrow > 0 && errorRaised > catchStart && errorRaised < rethrow;
        }
        Assert.True(raisesSwiftError, body);
    }

    [Fact]
    public void NonThrowingMember_KeepsAPlainWriteback()
    {
        var (moduleDecl, typeDb) = CreateEnvironment();
        var parent = CreateGenericClass(moduleDecl);
        var value = Param("value", new NamedTypeSpec("τ_0_0"));
        value.IsInOut = true;
        var method = CreateMethod("touch", parent, moduleDecl, new NamedTypeSpec("Swift.Int32"), value);

        var body = Emit(method, typeDb);

        Assert.Contains("MarshalBorrowedValueFromSlot<", body);
        Assert.DoesNotContain("catch", body);
    }

    private static string Emit(MethodDecl method, TypeDatabase typeDb)
    {
        var env = (MethodEnvironment)new MethodHandler(new NullLogger<MethodHandler>()).Marshal(method, typeDb);
        var bodyText = new StringWriter();
        var bodyWriter = new CSharpWriter(bodyText);
        new WrapperEmitter(env, new SignatureHandler(env)).EmitMethod(bodyWriter, new SwiftWriter(new StringWriter()));
        bodyWriter.Flush();
        return bodyText.ToString();
    }

    private static ArgumentDecl Param(string name, NamedTypeSpec type) => new()
    {
        SwiftTypeSpec = type,
        Name = name,
        PrivateName = name,
        IsInOut = false,
        IsGeneric = TypeSpecHelpers.IsGenericTypeParameter(type.Name),
        ParentDecl = null,
        ModuleDecl = null,
    };

    private static ClassDecl CreateGenericClass(ModuleDecl moduleDecl)
    {
        var decl = new ClassDecl
        {
            Name = "Holder",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Holder"),
            MangledName = "$s10TestModule6HolderCN",
            IsFinal = true,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_0_0", "V", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
            },
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
        };
        moduleDecl.Types.Add(decl);
        return decl;
    }

    private static MethodDecl CreateMethod(string name, TypeDecl parent, ModuleDecl moduleDecl, NamedTypeSpec returnType, params ArgumentDecl[] parameters)
    {
        var signature = new List<ArgumentDecl> { Param("", returnType) };
        foreach (var parameter in parameters)
        {
            parameter.ModuleDecl = moduleDecl;
            signature.Add(parameter);
        }
        signature[0].ModuleDecl = moduleDecl;
        var method = new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule6HolderC{name.Length}{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(parent.GenericParameters),
            ParentDecl = parent,
            ModuleDecl = moduleDecl,
        };
        parent.Methods.Add(method);
        return method;
    }

    private static (ModuleDecl ModuleDecl, TypeDatabase TypeDb) CreateEnvironment()
    {
        var typeDb = new TypeDatabase { AsyncLibraryName = "TestModuleSwiftBindings" };
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Int32"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
                MetadataAccessor = "$ss5Int32VMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
            });
        typeDb.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Holder"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Holder"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Holder"),
                MetadataAccessor = "$s10TestModule6HolderCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class,
            });
        typeDb.AddModuleDatabase(testModule);

        var moduleDecl = new ModuleDecl
        {
            Name = "TestModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        };
        return (moduleDecl, typeDb);
    }
}
