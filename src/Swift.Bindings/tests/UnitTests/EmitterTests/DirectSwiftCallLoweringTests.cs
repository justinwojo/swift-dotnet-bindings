// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Arguments and results of a direct Swift-convention import (<see cref="DirectSwiftCallLowering"/>).
/// The managed Swift convention lowers a parameter from its C# type alone, so two value kinds used
/// to cross wrong: a simple enum went as its C# integer (Swift takes a non-frozen one by address,
/// a frozen one as its tag, a one-case frozen one not at all), and a bare <c>Any</c> went as a
/// four-word struct in registers (Swift takes the opaque existential by address and returns it
/// through the indirect-result register). The shapes below were read off <c>swiftc -emit-ir</c>
/// on arm64 and x86_64.
/// </summary>
public class DirectSwiftCallLoweringTests
{
    #region Classification

    [Theory]
    // Non-frozen: resilient, so by address whatever its raw type.
    [InlineData(TypeRecordFlags.SimpleEnum, null, 0, 3, "Int32", false, "ByAddress")]
    [InlineData(TypeRecordFlags.SimpleEnum, null, 0, 3, null, false, "ByAddress")]
    // Frozen: the tag at its own width, measured or derived from the case count.
    [InlineData(TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, 1, 0, 3, "UInt8", false, "Tag")]
    [InlineData(TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, null, 3, 0, null, false, "Tag")]
    [InlineData(TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, 2, 0, 300, null, false, "Tag")]
    // Frozen one-case: no size, no argument, no result.
    [InlineData(TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, 0, 0, 1, null, false, "Absent")]
    [InlineData(TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, null, 1, 0, null, false, "Absent")]
    // An inout enum stored as its tag is the address of a buffer, frozen or not.
    [InlineData(TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, 1, 0, 3, null, true, "ByAddress")]
    [InlineData(TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, 0, 0, 1, null, true, "ByAddress")]
    // An option set's in-memory value is its raw value.
    [InlineData(TypeRecordFlags.SimpleEnum | TypeRecordFlags.OptionSet, null, 0, 0, "Int", false, "UnderlyingValue")]
    // Nothing known about a frozen enum's width: keep the historical crossing.
    [InlineData(TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, null, 0, 0, null, false, "UnderlyingValue")]
    public void ClassifySimpleEnum_FollowsSwiftsLowering(
        TypeRecordFlags flags, int? inlineSize, int crossingSlotCount, int caseTagCount, string? rawValueType,
        bool isInOut, string expected)
    {
        var record = EnumRecord("E", flags, inlineSize, rawValueType, crossesAsCaseTag: rawValueType != null,
            crossingSlotCount: crossingSlotCount, caseTagCount: caseTagCount);

        Assert.Equal(expected, DirectSwiftCallLowering.ClassifySimpleEnum(record, isInOut).ToString());
    }

    [Fact]
    public void ClassifySimpleEnum_ObjCEnumStoredAsRawValue_KeepsTheUnderlyingValue()
    {
        // An @objc enum is a C enum: its in-memory value is the raw value at the raw type's width.
        var record = EnumRecord("E", TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, 8, "Int",
            crossesAsCaseTag: false, crossingSlotCount: 0, caseTagCount: 0);

        Assert.Equal(DirectSimpleEnumCarrier.UnderlyingValue, DirectSwiftCallLowering.ClassifySimpleEnum(record));
        // Taken inout, it is the address of that raw value, which the C# enum itself holds.
        Assert.Equal(DirectSimpleEnumCarrier.UnderlyingValue, DirectSwiftCallLowering.ClassifySimpleEnum(record, isInOut: true));
        Assert.False(DirectSwiftCallLowering.IsZeroSizeFrozenSimpleEnum(record));
    }

    [Theory]
    [InlineData(1, "byte")]
    [InlineData(2, "ushort")]
    [InlineData(4, "uint")]
    [InlineData(8, null)]
    public void TagCarrierType_IsTheTagsWidth(int inlineSize, string? expected)
    {
        var record = EnumRecord("E", TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, inlineSize, null,
            crossesAsCaseTag: false, crossingSlotCount: 0, caseTagCount: 0);

        Assert.Equal(expected, DirectSwiftCallLowering.TagCarrierType(record));
    }

    #endregion

    #region Emitted direct imports

    [Fact]
    public void NonFrozenEnumArgumentAndResult_CrossByAddressThroughTheCaseCodec()
    {
        var (cs, _) = EmitDirectMethod(new NamedTypeSpec("TestModule.Lane"), ("lane", new NamedTypeSpec("TestModule.Lane")));

        var pinvoke = PInvokeDeclaration(cs);
        Assert.Contains("SwiftIndirectResult", pinvoke);
        Assert.DoesNotContain("TestModule.Lane lane", pinvoke);
        Assert.DoesNotContain("int lane", pinvoke);
        Assert.Contains("MarshalToSwift", cs);
        // Moved out of the result buffer, so a case the binding does not name is destroyed with it.
        Assert.Matches(@"return SwiftMarshal\.MarshalMovedValueFromSlot<(global::)?TestModule\.Lane>\(swiftIndirectResult\.Value, returnMetadata\);", cs);
    }

    [Fact]
    public void InOutNonFrozenEnum_IsMovedBackOutOfItsBuffer()
    {
        var (cs, _) = EmitDirectMethod(new NamedTypeSpec("Swift.Int"), ("&lane", new NamedTypeSpec("TestModule.Lane")));

        Assert.Matches(@"IntPtr lane\b", PInvokeDeclaration(cs));
        Assert.Matches(@"lane = SwiftMarshal\.MarshalMovedValueFromSlot<(global::)?TestModule\.Lane>\(laneBuffer, laneMetadata\);", cs);
    }

    [Fact]
    public void FrozenEnumArgumentAndResult_CrossAsTheOneByteTag()
    {
        var (cs, _) = EmitDirectMethod(new NamedTypeSpec("TestModule.Phase"), ("phase", new NamedTypeSpec("TestModule.Phase")));

        var pinvoke = PInvokeDeclaration(cs);
        Assert.Matches(@"\bbyte\s+\w*\(", pinvoke);
        Assert.Matches(@"\bbyte phase\b", pinvoke);
        Assert.DoesNotContain("SwiftIndirectResult", pinvoke);
    }

    [Fact]
    public void InOutRawValueEnum_IsAReferenceToTheCSharpValue()
    {
        // An imported (NS_ENUM) or @objc enum has no metadata the generated code can look up, and
        // needs none: its memory is the raw value the C# enum holds.
        var (cs, _) = EmitDirectMethod(new NamedTypeSpec("Swift.Int"), ("&keys", new NamedTypeSpec("TestModule.Keys")));

        Assert.Matches(@"ref (global::)?TestModule\.Keys keys\b", PInvokeDeclaration(cs));
        Assert.DoesNotContain("GetTypeMetadataOrThrow<TestModule.Keys>", cs.Replace("global::", ""));
        Assert.Contains("ref keys", cs);
    }

    [Theory]
    // By address: a non-frozen enum by value, and any enum inout that is not stored as its raw value.
    [InlineData("FlooredLane", "lane")]
    [InlineData("FlooredLane", "&lane")]
    [InlineData("FlooredPhase", "&phase")]
    // A reference to the caller's own value: an inout enum stored as its raw value.
    [InlineData("FlooredKeys", "&keys")]
    // As its tag or raw value: the guard the by-value carrier already had.
    [InlineData("FlooredPhase", "phase")]
    [InlineData("FlooredKeys", "keys")]
    public void FlooredEnumArgument_PassesItsCaseFloorOnceBeforeTheCall(string enumName, string parameter)
    {
        // Every carrier a direct import gives a simple enum refuses a case newer than the running OS
        // before Swift sees it, as the @_cdecl wrapper does: the enum's own code traps on that case.
        var (cs, _) = EmitDirectMethod(new NamedTypeSpec("Swift.Int"), (parameter, new NamedTypeSpec($"TestModule.{enumName}")));

        var name = parameter.TrimStart('&');
        var guardCall = $"global::TestModule.__{enumName}CaseFloors.Require({name})";
        var guardAt = cs.IndexOf(guardCall, System.StringComparison.Ordinal);
        Assert.True(guardAt >= 0, $"no case-floor guard for {parameter}:\n{cs}");
        Assert.Equal(guardAt, cs.LastIndexOf(guardCall, System.StringComparison.Ordinal));
        var callAt = cs.IndexOf("PInvoke_", cs.IndexOf("unsafe", System.StringComparison.Ordinal), System.StringComparison.Ordinal);
        Assert.True(callAt >= 0 && guardAt < cs.IndexOf(';', callAt), $"the guard runs after the call:\n{cs}");
    }

    [Fact]
    public void ZeroSizeEnumArgument_IsLeftOut()
    {
        var (cs, _) = EmitDirectMethod(new NamedTypeSpec("Swift.Int"),
            ("first", new NamedTypeSpec("Swift.Int")),
            ("unit", new NamedTypeSpec("TestModule.Unit")),
            ("second", new NamedTypeSpec("Swift.Int")));

        var pinvoke = PInvokeDeclaration(cs);
        Assert.Contains("first", pinvoke);
        Assert.Contains("second", pinvoke);
        Assert.DoesNotContain("unit", pinvoke);
    }

    [Fact]
    public void ZeroSizeEnumResult_IsVoidAndTheOneCase()
    {
        var (cs, _) = EmitDirectMethod(new NamedTypeSpec("TestModule.Unit"), ("seed", new NamedTypeSpec("Swift.Int")));

        var pinvoke = PInvokeDeclaration(cs);
        Assert.Matches(@"\bvoid\s+\w+\(", pinvoke);
        Assert.Matches(@"return \((global::)?TestModule\.Unit\)0;", cs);
    }

    [Fact]
    public void BareAnyArgument_CrossesByAddressThroughALease()
    {
        var (cs, _) = EmitDirectMethod(new NamedTypeSpec("Swift.Int"), ("value", AnyExistential()));

        var pinvoke = PInvokeDeclaration(cs);
        Assert.Matches(@"IntPtr value\b", pinvoke);
        Assert.DoesNotContain("ExistentialContainer0 value", pinvoke);
        Assert.Contains("OpaqueExistentialArgument.Begin(value)", cs);
        Assert.Contains(".Pointer", cs);
    }

    [Fact]
    public void BareAnyResult_ComesBackThroughTheIndirectResultAndTheCleanupDestroysIt()
    {
        var (cs, _) = EmitDirectMethod(AnyExistential(), ("seed", new NamedTypeSpec("Swift.Int")));

        var pinvoke = PInvokeDeclaration(cs);
        Assert.Contains("SwiftIndirectResult", pinvoke);
        Assert.DoesNotMatch(@"ExistentialContainer0\s+\w+\(", pinvoke);
        // The return borrows the container; the finally destroys it once the call has written it,
        // so a throw between the call and the read cannot leak it.
        Assert.Contains("ExistentialContainer0.Unbox(", cs);
        Assert.DoesNotContain("UnboxOwned", cs);
        Assert.Matches(@"_cdeclResultLive = true;", cs);
        Assert.Matches(@"if \(_cdeclResultLive\) \{ [^}]*DestroyWireBufferRetains\(\(IntPtr\)_cdeclBuf, TypeMetadata\.GetExistentialTypeMetadata\(0\)\); \}", cs);
    }

    #endregion

    #region Direct operators

    /// <summary>
    /// An operator body stages no by-address operand buffer and reads its result as the C# type, so
    /// a direct operator with a shape the Swift convention moves otherwise is refused, not emitted
    /// naming an undeclared local or reading the wrong value.
    /// </summary>
    [Theory]
    [InlineData("TestModule.Lane", "Swift.Int")]
    [InlineData("TestModule.Counter", "TestModule.Unit")]
    [InlineData("TestModule.Counter", "Any")]
    public void DirectOperator_WithAShapeItsBodyDoesNotStage_IsRefused(string rightType, string returnType)
    {
        var (emitted, cs) = EmitDirectOperator(returnType, rightType);

        Assert.False(emitted);
        Assert.DoesNotContain("operator +", cs);
    }

    [Fact]
    public void DirectOperator_FrozenEnumOperandAndNonFrozenEnumResult_AreCarried()
    {
        var (emitted, cs) = EmitDirectOperator("TestModule.Lane", "TestModule.Phase");

        Assert.True(emitted, cs);
        Assert.Matches(@"\bbyte right\b", PInvokeDeclaration(cs));
        Assert.Matches(@"return SwiftMarshal\.MarshalMovedValueFromSlot<(global::)?TestModule\.Lane>\(swiftIndirectResult\.Value, returnMetadata\);", cs);
    }

    [Fact]
    public void DirectOperator_InOutRawValueEnumOperand_PassesItsCaseFloorBeforeTheCall()
    {
        // The operand crosses as a reference to the caller's value, which no call-site guard covers.
        var (emitted, cs) = EmitDirectOperator("Swift.Int", "TestModule.FlooredKeys", rightIsInOut: true);

        Assert.True(emitted, cs);
        Assert.Matches(@"ref (global::)?TestModule\.FlooredKeys right\b", PInvokeDeclaration(cs));
        const string guardCall = "global::TestModule.__FlooredKeysCaseFloors.Require(right);";
        var guardAt = cs.IndexOf(guardCall, System.StringComparison.Ordinal);
        Assert.True(guardAt >= 0, cs);
        Assert.Equal(guardAt, cs.LastIndexOf(guardCall, System.StringComparison.Ordinal));
        Assert.True(guardAt < cs.IndexOf("PInvoke_", guardAt, System.StringComparison.Ordinal), cs);
    }

    #endregion

    #region Helpers

    private static string PInvokeDeclaration(string cs)
    {
        var match = Regex.Match(cs, @"(static extern|static partial)[^;]*;", RegexOptions.Singleline);
        Assert.True(match.Success, "a P/Invoke is emitted:\n" + cs);
        Assert.Contains("CallConvSwift", cs);
        return match.Value;
    }

    private static ProtocolListTypeSpec AnyExistential() => new(System.Array.Empty<NamedTypeSpec>());

    private static (string csOutput, string swiftOutput) EmitDirectMethod(TypeSpec returnType, params (string Name, TypeSpec Type)[] parameters)
    {
        // No wrapper library: nothing can route the member off the direct Swift-convention import.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var parentDecl = CreateClassDecl("Loader", moduleDecl);

        var signature = new List<ArgumentDecl> { CreateArg(string.Empty, returnType, moduleDecl) };
        // A name starting with '&' declares an inout parameter.
        foreach (var (name, type) in parameters)
            signature.Add(name.StartsWith('&')
                ? CreateArg(name.Substring(1), type, moduleDecl) with { IsInOut = true }
                : CreateArg(name, type, moduleDecl));

        var method = new MethodDecl
        {
            Name = "handle",
            MangledName = "$s10TestModule6LoaderC6handleyyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
        };
        parentDecl.Methods.Add(method);

        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var handler = new MethodHandler(new NullLogger<MethodHandler>());
        var env = new MethodEnvironment(method, typeDatabase);
        var conductor = new Conductor(new NullLoggerFactory());
        handler.Emit(new CSharpWriter(csOutput), new SwiftWriter(swiftOutput), env, conductor, TypeHandlerContext.Empty);

        return (csOutput.ToString(), swiftOutput.ToString());
    }

    /// <summary>
    /// Emits <c>static func + (lhs: Counter, rhs: {rightType}) -> {returnType}</c> on the
    /// non-frozen struct <c>Counter</c>, which has no operator wrapper: a direct operator.
    /// </summary>
    private static (bool emitted, string csOutput) EmitDirectOperator(string returnType, string rightType, bool rightIsInOut = false)
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = CreateModuleDecl("TestModule");
        var parentDecl = new StructDecl
        {
            Name = "Counter",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Counter"),
            MangledName = "$s10TestModule7CounterVN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            IsFrozen = false,
            MetadataAccessor = "$s10TestModule7CounterVMa",
        };
        moduleDecl.Types.Add(parentDecl);

        TypeSpec Spec(string name) => name == "Any" ? AnyExistential() : new NamedTypeSpec(name);
        var method = new MethodDecl
        {
            Name = "+",
            MangledName = "$s10TestModule7CounterV1poiySiAC_ACtFZ",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateArg(string.Empty, Spec(returnType), moduleDecl),
                CreateArg("left", new NamedTypeSpec("TestModule.Counter"), moduleDecl),
                CreateArg("right", Spec(rightType), moduleDecl) with { IsInOut = rightIsInOut },
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
        };
        var op = new OperatorDecl
        {
            Name = "+",
            OperatorSymbol = "+",
            Kind = OperatorKind.Binary,
            IsPrefix = false,
            UnderlyingMethod = method,
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
        };

        var csOutput = new StringWriter();
        var emitted = new OperatorHandler(new NullLogger<OperatorHandler>()).EmitOperator(new CSharpWriter(csOutput), op, typeDatabase);
        return (emitted, csOutput.ToString());
    }

    private static TypeRecord EnumRecord(string name, TypeRecordFlags flags, int? inlineSize, string? rawValueType,
        bool crossesAsCaseTag, int crossingSlotCount, int caseTagCount) => new()
    {
        CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", name),
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
        MetadataAccessor = $"$s10TestModule{name.Length}{name}OMa",
        Flags = flags,
        Kind = TypeRecordKind.Enum,
        InlineSize = inlineSize,
        RawValueTypeName = rawValueType,
        RawValueCrossesAsCaseTag = crossesAsCaseTag,
        CrossingSlotCount = crossingSlotCount,
        CaseTagCount = caseTagCount,
    };

    private static ArgumentDecl CreateArg(string name, TypeSpec typeSpec, ModuleDecl moduleDecl) => new()
    {
        Name = name,
        PrivateName = name,
        SwiftTypeSpec = typeSpec,
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = moduleDecl,
    };

    private static ModuleDecl CreateModuleDecl(string name) => new()
    {
        Name = name,
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Dependencies = new List<string>(),
        Protocols = new List<ProtocolDecl>(),
        ParentDecl = null,
        ModuleDecl = null,
    };

    private static ClassDecl CreateClassDecl(string name, ModuleDecl moduleDecl)
    {
        var classDecl = new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
            MangledName = $"$s{moduleDecl.Name.Length}{moduleDecl.Name}{name.Length}{name}CN",
            IsFinal = true,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
        };
        moduleDecl.Types.Add(classDecl);
        return classDecl;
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
                Kind = TypeRecordKind.Struct,
                InlineSize = 8,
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
                Kind = TypeRecordKind.Class,
            });
        module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Counter"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Counter"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Counter"),
                MetadataAccessor = "$s10TestModule7CounterVMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct,
            });
        // Non-frozen, raw values 10/20/30: by address, through the case codec.
        Register(module, EnumRecord("Lane", TypeRecordFlags.SimpleEnum, null, "Int32", crossesAsCaseTag: true,
            crossingSlotCount: 3, caseTagCount: 3));
        // Frozen three-case enum with no raw type: a one-byte tag.
        Register(module, EnumRecord("Phase", TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, 1, null,
            crossesAsCaseTag: false, crossingSlotCount: 3, caseTagCount: 0));
        // Frozen one-case enum: no size.
        Register(module, EnumRecord("Unit", TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, 0, null,
            crossesAsCaseTag: false, crossingSlotCount: 1, caseTagCount: 0));
        // An @objc / NS_ENUM enum: stored as its raw value.
        Register(module, EnumRecord("Keys", TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, 8, "Int",
            crossesAsCaseTag: false, crossingSlotCount: 0, caseTagCount: 0));
        // The same three shapes, each with a case floored above the deployment target.
        Register(module, EnumRecord("FlooredLane", TypeRecordFlags.SimpleEnum, null, "Int32", crossesAsCaseTag: true,
            crossingSlotCount: 3, caseTagCount: 3) with { HasCaseFloorGuard = true });
        Register(module, EnumRecord("FlooredPhase", TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, 1, null,
            crossesAsCaseTag: false, crossingSlotCount: 3, caseTagCount: 0) with { HasCaseFloorGuard = true });
        Register(module, EnumRecord("FlooredKeys", TypeRecordFlags.SimpleEnum | TypeRecordFlags.Frozen, 8, "Int",
            crossesAsCaseTag: false, crossingSlotCount: 0, caseTagCount: 0) with { HasCaseFloorGuard = true });
        typeDatabase.AddModuleDatabase(module);

        return typeDatabase;
    }

    private static void Register(ModuleTypeDatabase module, TypeRecord record)
        => module.RegisterType(record.SwiftTypeName, record);

    #endregion
}
