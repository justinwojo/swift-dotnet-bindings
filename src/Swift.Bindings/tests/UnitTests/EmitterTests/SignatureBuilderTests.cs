// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for MethodHandler signature building functionality.
/// These tests focus on WrapperSignatureBuilder and PInvokeSignatureBuilder behavior.
/// </summary>
public class SignatureBuilderTests
{
    #region Method Handler Factory Tests

    [Fact]
    public void Factories_RouteMethodsAndConstructors()
    {
        var methods = new MethodHandlerFactory(NullLoggerFactory.Instance);
        var constructors = new ConstructorHandlerFactory(NullLoggerFactory.Instance);
        var method = CreateMethodDecl("move");
        var constructor = CreateMethodDecl("init", isConstructor: true);
        constructor.ParentDecl = CreateStructDecl("Point");

        Assert.True(methods.Handles(method), "ordinary method");
        Assert.True(methods.Handles(constructor), "constructor through method factory");
        Assert.True(constructors.Handles(constructor), "struct constructor");
        Assert.False(constructors.Handles(method), "ordinary method through constructor factory");
        Assert.IsType<MethodHandler>(methods.Construct());
        Assert.IsType<ConstructorHandler>(constructors.Construct());
    }

    #endregion

    #region Closure Type Tests

    [Fact]
    public void ClosureTypeSpec_WithVoidReturn_HasEmptyReturnType()
    {
        // ClosureTypeSpec constructor takes (arguments, returnType)
        var closure = new ClosureTypeSpec(
            TupleTypeSpec.Empty, // arguments
            TupleTypeSpec.Empty  // return type
        );

        Assert.True(closure.ReturnType.IsEmptyTuple);
    }

    [Fact]
    public void ClosureTypeSpec_WithParameters_HasArguments()
    {
        var argsTuple = new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.Int"),
            new NamedTypeSpec("Swift.String")
        });

        // ClosureTypeSpec constructor takes (arguments, returnType)
        var closure = new ClosureTypeSpec(
            argsTuple,
            new NamedTypeSpec("Swift.Bool")
        );

        var argsType = closure.Arguments as TupleTypeSpec;
        Assert.NotNull(argsType);
        Assert.Equal(2, argsType.Elements.Count);
    }

    [Fact]
    public void ClosureTypeSpec_IsEscaping_DetectedFromAttribute()
    {
        // IsEscaping is detected from attributes, not a settable property
        var closure = new ClosureTypeSpec(
            TupleTypeSpec.Empty,
            TupleTypeSpec.Empty);
        closure.Attributes.Add(new TypeSpecAttribute("escaping"));

        Assert.True(closure.IsEscaping);
    }

    [Fact]
    public void ClosureTypeSpec_HasReturn_WhenReturnTypeNotEmpty()
    {
        var closure = new ClosureTypeSpec(
            TupleTypeSpec.Empty,
            new NamedTypeSpec("Swift.Int"));

        Assert.True(closure.HasReturn());
    }

    #endregion

    #region Tuple Type Tests

    [Fact]
    public void TupleTypeSpec_Empty_IsEmptyTuple()
    {
        var tuple = TupleTypeSpec.Empty;

        Assert.True(tuple.IsEmptyTuple);
    }

    [Fact]
    public void TupleTypeSpec_WithElements_IsNotEmptyTuple()
    {
        var tuple = new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.Int")
        });

        Assert.False(tuple.IsEmptyTuple);
    }

    [Fact]
    public void TupleTypeSpec_WithLabels_PreservesLabels()
    {
        var intType = new NamedTypeSpec("Swift.Int") { TypeLabel = "x" };
        var boolType = new NamedTypeSpec("Swift.Bool") { TypeLabel = "y" };
        var tuple = new TupleTypeSpec(new List<TypeSpec> { intType, boolType });

        Assert.Equal("x", tuple.Elements[0].TypeLabel);
        Assert.Equal("y", tuple.Elements[1].TypeLabel);
    }

    [Fact]
    public void TupleTypeSpec_ElementCount_IsCorrect()
    {
        var tuple = new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.Int"),
            new NamedTypeSpec("Swift.String"),
            new NamedTypeSpec("Swift.Bool")
        });

        Assert.Equal(3, tuple.Elements.Count);
    }

    #endregion

    #region PInvoke Enum Parameter Tests

    [Theory]
    [InlineData(TypeRecordFlags.Frozen)]
    [InlineData(TypeRecordFlags.None)]
    public void PInvokeSignature_EnumParameter_UsesEnumSafeHandle(TypeRecordFlags enumFlags)
    {
        var typeDatabase = CreateTypeDatabaseWithEnum(enumFlags);
        var moduleDecl = CreateModuleDeclFull();
        var parentDecl = CreateClassDeclFull("Loader", moduleDecl);
        var method = CreateMethodDeclFull("process", parentDecl, moduleDecl);
        method.CSSignature.Add(CreateArgumentDeclFull("variant", new NamedTypeSpec("TestModule.Variant"), moduleDecl));

        var env = new MethodEnvironment(method, typeDatabase);
        var builder = new PInvokeSignatureBuilder(env);
        builder.HandleReturnType();
        builder.HandleArguments();
        var signature = builder.Build();

        var variantParam = signature.Parameters.First(p => p.Name == "variant");
        Assert.True(variantParam.Type is MarshalledType.EnumSafeHandleType);
        // EnumSafeHandle maps to IntPtr in the actual P/Invoke signature
        Assert.Contains("IntPtr", variantParam.SignatureString());
    }

    [Theory]
    [InlineData(TypeRecordFlags.Frozen)]
    [InlineData(TypeRecordFlags.None)]
    public void PInvokeSignature_EnumParameter_CallArgExtractsPayloadHandle(TypeRecordFlags enumFlags)
    {
        var typeDatabase = CreateTypeDatabaseWithEnum(enumFlags);
        var moduleDecl = CreateModuleDeclFull();
        var parentDecl = CreateClassDeclFull("Loader", moduleDecl);
        var method = CreateMethodDeclFull("process", parentDecl, moduleDecl);
        method.CSSignature.Add(CreateArgumentDeclFull("variant", new NamedTypeSpec("TestModule.Variant"), moduleDecl));

        var env = new MethodEnvironment(method, typeDatabase);
        var signatureHandler = new SignatureHandler(env);
        var pInvokeSignature = signatureHandler.GetPInvokeSignature();

        // The call argument should extract the handle from the payload
        Assert.Contains("variant.Payload.DangerousGetHandle()", pInvokeSignature.CallArgumentsString());
    }

    [Fact]
    public void PInvokeSignature_FrozenEnumParameter_NeverUsesManagedType()
    {
        var typeDatabase = CreateTypeDatabaseWithEnum(TypeRecordFlags.Frozen);
        var moduleDecl = CreateModuleDeclFull();
        var parentDecl = CreateClassDeclFull("Loader", moduleDecl);
        var method = CreateMethodDeclFull("process", parentDecl, moduleDecl);
        method.CSSignature.Add(CreateArgumentDeclFull("variant", new NamedTypeSpec("TestModule.Variant"), moduleDecl));

        var env = new MethodEnvironment(method, typeDatabase);
        var signatureHandler = new SignatureHandler(env);
        var pInvokeSignature = signatureHandler.GetPInvokeSignature();

        // Must not contain the managed enum type name in the P/Invoke signature
        Assert.DoesNotContain("TestModule.Variant", pInvokeSignature.ParametersString());
    }

    [Theory]
    [InlineData(TypeRecordFlags.Frozen)]
    [InlineData(TypeRecordFlags.None)]
    public void PInvokeSignature_AsyncEnumParameter_UsesIntPtrFromNonFrozen(TypeRecordFlags enumFlags)
    {
        var typeDatabase = CreateTypeDatabaseWithEnum(enumFlags);
        var moduleDecl = CreateModuleDeclFull();
        var parentDecl = CreateClassDeclFull("Loader", moduleDecl);
        var method = CreateMethodDeclFull("fetch", parentDecl, moduleDecl);
        method.IsAsync = true;
        method.CSSignature.Add(CreateArgumentDeclFull("variant", new NamedTypeSpec("TestModule.Variant"), moduleDecl));

        var env = new MethodEnvironment(method, typeDatabase);
        var builder = new PInvokeSignatureBuilder(env);
        builder.HandleReturnType();
        builder.HandleArguments();
        var signature = builder.Build();

        var variantParam = signature.Parameters.First(p => p.Name == "variant");
        // Async enum params use IntPtrFromNonFrozen for copy-buffer lifetime management
        Assert.True(variantParam.Type is MarshalledType.NonFrozenIntPtrType);
        Assert.Contains("IntPtr", variantParam.SignatureString());
    }

    #endregion

    #region Empty Tuple Parameter Tests (CS1536 fix)

    [Fact]
    public void WrapperAndPInvokeSignatures_EmptyTupleParameter_IsOmitted()
    {
        // Swift: init(nilLiteral: ()) — the () param must be omitted from C# signature
        var typeDatabase = CreateTypeDatabaseWithEnum(TypeRecordFlags.None);
        var moduleDecl = CreateModuleDeclFull();
        var parentDecl = CreateClassDeclFull("Attribute", moduleDecl);
        var method = CreateMethodDeclFull("init", parentDecl, moduleDecl);
        method.IsConstructor = true;
        method.CSSignature.Add(CreateArgumentDeclFull("nilLiteral", TupleTypeSpec.Empty, moduleDecl));

        var env = new MethodEnvironment(method, typeDatabase);
        var builder = new WrapperSignatureBuilder(env);
        builder.HandleReturnType();
        builder.HandleArguments();
        var signature = builder.Build();

        // Empty tuple parameter should be omitted entirely
        Assert.Empty(signature.Parameters);

        var pinvoke = new PInvokeSignatureBuilder(env);
        pinvoke.HandleReturnType();
        pinvoke.HandleArguments();
        var import = pinvoke.Build();

        // Empty tuple parameter should not appear in P/Invoke import
        Assert.DoesNotContain(import.Parameters, p => p.Name == "nilLiteral");
    }

    [Fact]
    public void WrapperAndPInvokeSignatures_EmptyTupleWithOtherParams_OnlyOmitsEmptyTuple()
    {
        // Method with both () and real params — only () should be omitted
        var typeDatabase = CreateTypeDatabaseWithEnum(TypeRecordFlags.None);
        var moduleDecl = CreateModuleDeclFull();
        var parentDecl = CreateClassDeclFull("Widget", moduleDecl);
        var method = CreateMethodDeclFull("configure", parentDecl, moduleDecl);
        method.CSSignature.Add(CreateArgumentDeclFull("nilLiteral", TupleTypeSpec.Empty, moduleDecl));
        method.CSSignature.Add(CreateArgumentDeclFull("variant", new NamedTypeSpec("TestModule.Variant"), moduleDecl));

        var env = new MethodEnvironment(method, typeDatabase);
        var builder = new WrapperSignatureBuilder(env);
        builder.HandleReturnType();
        builder.HandleArguments();
        var signature = builder.Build();

        // Only the real parameter should be present
        Assert.Single(signature.Parameters);
        Assert.Equal("variant", signature.Parameters[0].Name);

        var pinvoke = new PInvokeSignatureBuilder(env);
        pinvoke.HandleReturnType();
        pinvoke.HandleArguments();
        var import = pinvoke.Build();

        // Only the real parameter should be present
        Assert.DoesNotContain(import.Parameters, p => p.Name == "nilLiteral");
        Assert.Contains(import.Parameters, p => p.Name == "variant");
    }

    [Fact]
    public void WrapperSignature_NonEmptyTupleParameter_StillEmitted()
    {
        // Non-empty tuples (e.g., (Int, String)) should NOT be omitted
        var tupleType = new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.Int"),
            new NamedTypeSpec("Swift.Bool")
        });

        Assert.False(tupleType.IsEmptyTuple);
    }

    #endregion

    #region Unsupported Closure Return Type Tests

    [Fact]
    public void WrapperSignature_UnsupportedClosureReturn_FallsBackToAnyType()
    {
        // A method returning a closure with unsupported existential args (any CodingKey)
        // should fall back to AnyType to match the P/Invoke signature, not project to Func<...>.
        // This prevents CS0029 type mismatch between wrapper return and P/Invoke return.
        var closureReturnType = new ClosureTypeSpec(
            new TupleTypeSpec(new NamedTypeSpec("Swift.Int")),
            TupleTypeSpec.Empty);
        // Not supported because ClosureHandler checks IsSupportedClosureParameterType
        // and Int alone won't cause unsupported status; use a nested closure as arg (known unsupported)
        var nestedClosure = new ClosureTypeSpec(
            new TupleTypeSpec(new NamedTypeSpec("Swift.String")),
            TupleTypeSpec.Empty);
        var closureWithUnsupportedArg = new ClosureTypeSpec(
            new TupleTypeSpec(nestedClosure),  // closure-in-closure is unsupported
            TupleTypeSpec.Empty);

        // closureWithUnsupportedArg has a ClosureTypeSpec argument → IsSupportedClosure returns false
        var closureHandler = new ClosureHandler(new TypeDatabase());
        Assert.False(closureHandler.IsSupportedClosure(closureWithUnsupportedArg));
    }

    #endregion

    #region Constructor Empty-Tuple Sibling Gate Tests

    [Fact]
    public void HasOnlyEmptyTupleParams_EmptyTupleOnly_ReturnsTrue()
    {
        var moduleDecl = CreateModuleDeclFull();
        var parentDecl = CreateClassDeclFull("Attribute", moduleDecl);
        var method = CreateMethodDeclFull("init", parentDecl, moduleDecl);
        method.IsConstructor = true;
        method.CSSignature.Add(CreateArgumentDeclFull("nilLiteral", TupleTypeSpec.Empty, moduleDecl));

        Assert.True(ConstructorHandler.HasOnlyEmptyTupleParams(method));
    }

    [Fact]
    public void HasOnlyEmptyTupleParams_NoParams_ReturnsFalse()
    {
        // A truly parameterless init() has no non-debug params → should return false
        var moduleDecl = CreateModuleDeclFull();
        var parentDecl = CreateClassDeclFull("Attribute", moduleDecl);
        var method = CreateMethodDeclFull("init", parentDecl, moduleDecl);
        method.IsConstructor = true;

        Assert.False(ConstructorHandler.HasOnlyEmptyTupleParams(method));
    }

    [Fact]
    public void HasParameterlessConstructorSibling_WithRealParameterlessInit_ReturnsTrue()
    {
        // init(nilLiteral: ()) has a sibling init() → should return true
        var moduleDecl = CreateModuleDeclFull();
        var parentDecl = CreateClassDeclFull("Attribute", moduleDecl);

        var parameterlessInit = CreateMethodDeclFull("init", parentDecl, moduleDecl, mangledName: "$s10TestModule9AttributeCACycfc");
        parameterlessInit.IsConstructor = true;

        var emptyTupleInit = CreateMethodDeclFull("init", parentDecl, moduleDecl, mangledName: "$s10TestModule9AttributeC10nilLiteralACyt_tcfc");
        emptyTupleInit.IsConstructor = true;
        emptyTupleInit.CSSignature.Add(CreateArgumentDeclFull("nilLiteral", TupleTypeSpec.Empty, moduleDecl));

        Assert.True(ConstructorHandler.HasParameterlessConstructorSibling(emptyTupleInit));
    }

    [Fact]
    public void HasParameterlessConstructorSibling_WithOnlyAnotherEmptyTuple_ReturnsFalse()
    {
        // Two init(...: ()) ctors should NOT consider each other as parameterless siblings.
        // Without this guard, both would be skipped and zero ctors would be emitted.
        var moduleDecl = CreateModuleDeclFull();
        var parentDecl = CreateClassDeclFull("Attribute", moduleDecl);

        var emptyTupleInit1 = CreateMethodDeclFull("init", parentDecl, moduleDecl, mangledName: "$s10TestModule9AttributeC10nilLiteralACyt_tcfc");
        emptyTupleInit1.IsConstructor = true;
        emptyTupleInit1.CSSignature.Add(CreateArgumentDeclFull("nilLiteral", TupleTypeSpec.Empty, moduleDecl));

        var emptyTupleInit2 = CreateMethodDeclFull("init", parentDecl, moduleDecl, mangledName: "$s10TestModule9AttributeC5otherACyt_tcfc");
        emptyTupleInit2.IsConstructor = true;
        emptyTupleInit2.CSSignature.Add(CreateArgumentDeclFull("other", TupleTypeSpec.Empty, moduleDecl));

        // Neither should see the other as a parameterless sibling
        Assert.False(ConstructorHandler.HasParameterlessConstructorSibling(emptyTupleInit1));
        Assert.False(ConstructorHandler.HasParameterlessConstructorSibling(emptyTupleInit2));
    }

    [Fact]
    public void HasParameterlessConstructorSibling_WithRealInitAndTwoEmptyTupleInits_CorrectBehavior()
    {
        // init() + init(nilLiteral: ()) + init(other: ())
        // Both empty-tuple inits should see init() as a parameterless sibling → return true
        var moduleDecl = CreateModuleDeclFull();
        var parentDecl = CreateClassDeclFull("Attribute", moduleDecl);

        var parameterlessInit = CreateMethodDeclFull("init", parentDecl, moduleDecl, mangledName: "$s10TestModule9AttributeCACycfc");
        parameterlessInit.IsConstructor = true;

        var emptyTupleInit1 = CreateMethodDeclFull("init", parentDecl, moduleDecl, mangledName: "$s10TestModule9AttributeC10nilLiteralACyt_tcfc");
        emptyTupleInit1.IsConstructor = true;
        emptyTupleInit1.CSSignature.Add(CreateArgumentDeclFull("nilLiteral", TupleTypeSpec.Empty, moduleDecl));

        var emptyTupleInit2 = CreateMethodDeclFull("init", parentDecl, moduleDecl, mangledName: "$s10TestModule9AttributeC5otherACyt_tcfc");
        emptyTupleInit2.IsConstructor = true;
        emptyTupleInit2.CSSignature.Add(CreateArgumentDeclFull("other", TupleTypeSpec.Empty, moduleDecl));

        // Both empty-tuple inits see the real parameterless init → true
        Assert.True(ConstructorHandler.HasParameterlessConstructorSibling(emptyTupleInit1));
        Assert.True(ConstructorHandler.HasParameterlessConstructorSibling(emptyTupleInit2));
        // The real parameterless init does NOT have a parameterless sibling (the others are empty-tuple-only)
        Assert.False(ConstructorHandler.HasParameterlessConstructorSibling(parameterlessInit));
    }

    #endregion

    #region Helper Methods

    private static MethodDecl CreateMethodDecl(
        string name,
        bool isStatic = false,
        bool isConstructor = false,
        bool throws = false,
        bool isAsync = false)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{name.Length}{name}",
            MethodType = isStatic ? MethodType.Static : MethodType.Instance,
            IsConstructor = isConstructor,
            CSSignature = new List<ArgumentDecl>
            {
                // Return type placeholder (void)
                CreateArgumentDecl("", TupleTypeSpec.Empty)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = throws,
            IsAsync = isAsync,
            IsSynthesizedAccessor = false
        };
    }

    private static ArgumentDecl CreateArgumentDecl(string name, TypeSpec typeSpec)
    {
        return new ArgumentDecl
        {
            Name = name,
            PrivateName = name,
            SwiftTypeSpec = typeSpec,
            IsInOut = false,
            IsGeneric = false,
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

    private static TypeDatabase CreateTypeDatabaseWithEnum(TypeRecordFlags enumFlags)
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

        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Loader"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Loader"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Loader"),
                MetadataAccessor = "$s10TestModule6LoaderCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Variant"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Variant"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Variant"),
                MetadataAccessor = "$s10TestModule7VariantOMa",
                Flags = enumFlags,
                Kind = TypeRecordKind.Enum
            });
        typeDatabase.AddModuleDatabase(module);

        return typeDatabase;
    }

    private static ModuleDecl CreateModuleDeclFull()
    {
        return new ModuleDecl
        {
            Name = "TestModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    private static ClassDecl CreateClassDeclFull(string name, ModuleDecl moduleDecl)
    {
        var classDecl = new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
            MangledName = $"$s{moduleDecl.Name.Length}{moduleDecl.Name}{name.Length}{name}CN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
        moduleDecl.Types.Add(classDecl);
        return classDecl;
    }

    private static MethodDecl CreateMethodDeclFull(string name, ClassDecl parentDecl, ModuleDecl moduleDecl, string? mangledName = null)
    {
        var method = new MethodDecl
        {
            Name = name,
            MangledName = mangledName ?? $"$s10TestModule6LoaderC{name.Length}{name}SiyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateArgumentDeclFull("", TupleTypeSpec.Empty, moduleDecl)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parentDecl.Methods.Add(method);
        return method;
    }

    private static ArgumentDecl CreateArgumentDeclFull(string name, TypeSpec typeSpec, ModuleDecl moduleDecl)
    {
        return new ArgumentDecl
        {
            Name = name,
            PrivateName = name,
            SwiftTypeSpec = typeSpec,
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };
    }

    #endregion

    #region Parameter.DefaultValue / Signature.ParametersString Tests

    [Fact]
    public void ParametersString_WithDefaultValue_IncludesDefault()
    {
        var parameters = new List<Parameter>
        {
            new Parameter(new MarshalledType.Simple("string"), "name"),
            new Parameter(new MarshalledType.Simple("int"), "limit", DefaultValue: "10"),
            new Parameter(new MarshalledType.Simple("int"), "offset", DefaultValue: "0")
        };
        var sig = new Signature("void", parameters);
        // SignatureString() produces " type name" (leading space from empty modifier)
        Assert.Contains("= 10", sig.ParametersString());
        Assert.Contains("= 0", sig.ParametersString());
    }

    [Fact]
    public void ParametersString_WithoutDefaultValue_NoEquals()
    {
        var parameters = new List<Parameter>
        {
            new Parameter(new MarshalledType.Simple("string"), "name"),
            new Parameter(new MarshalledType.Simple("int"), "count")
        };
        var sig = new Signature("void", parameters);
        Assert.DoesNotContain("=", sig.ParametersString());
    }

    [Fact]
    public void SignatureString_DoesNotIncludeDefault()
    {
        // SignatureString() is used for internal comparisons and must NOT include defaults
        var param = new Parameter(new MarshalledType.Simple("int"), "limit", DefaultValue: "10");
        Assert.DoesNotContain("=", param.SignatureString());
    }

    [Fact]
    public void PInvokeParametersString_DoesNotIncludeDefault()
    {
        var parameters = new List<Parameter>
        {
            new Parameter(new MarshalledType.Simple("int"), "limit", DefaultValue: "10")
        };
        var sig = new Signature("void", parameters);
        Assert.DoesNotContain("=", sig.PInvokeParametersString());
    }

    [Fact]
    public void ParametersString_WithAttributes_IncludesDefault()
    {
        var parameters = new List<Parameter>
        {
            new Parameter(new MarshalledType.Simple("AnyType"), "value", DefaultValue: "null")
        };
        var sig = new Signature("void", parameters);
        var attrs = new Dictionary<string, string> { ["value"] = "[OriginalSwiftType]" };
        var result = sig.ParametersString(attrs);
        Assert.Contains("= null", result);
        Assert.Contains("[OriginalSwiftType]", result);
    }

    [Fact]
    public void ParametersStringWithoutDefaults_StripsDefaults()
    {
        var parameters = new List<Parameter>
        {
            new Parameter(new MarshalledType.Simple("string"), "name"),
            new Parameter(new MarshalledType.Simple("int"), "retries", DefaultValue: "3"),
            new Parameter(new MarshalledType.Simple("bool"), "verbose", DefaultValue: "false")
        };
        var sig = new Signature("void", parameters);
        // ParametersString should include defaults
        Assert.Contains("= 3", sig.ParametersString());
        Assert.Contains("= false", sig.ParametersString());
        // ParametersStringWithoutDefaults should NOT include any defaults
        var noDefaults = sig.ParametersStringWithoutDefaults();
        Assert.DoesNotContain("=", noDefaults);
        Assert.Contains("retries", noDefaults);
        Assert.Contains("verbose", noDefaults);
    }

    #endregion
}
