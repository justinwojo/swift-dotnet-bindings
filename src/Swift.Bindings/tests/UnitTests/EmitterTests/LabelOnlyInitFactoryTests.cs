// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Initializers that differ only by argument label (<c>init(id: String)</c> beside
/// <c>init(customer: String)</c>) on structs the binding projects as classes: a non-frozen struct
/// and a frozen one that needs memory management. Both share one C# constructor signature, so the
/// second was dropped as a duplicate. The first keeps the constructor earlier releases emitted for
/// it, and each later sibling is reachable as a <c>CreateWith{Labels}</c> factory, the terminal a
/// class's label-only siblings already had.
/// </summary>
[Collection("ReportCollector")]
public class LabelOnlyInitFactoryTests
{
    [Fact]
    public void NonFrozenStruct_LabelOnlySibling_BecomesAFactory_FirstKeepsTheConstructor()
    {
        var (cs, report) = EmitWithLabelOnlyInits("CacheKey", isFrozen: false);

        Assert.Matches(@"public CacheKey\(\s*nint ", cs);
        Assert.Contains("public static CacheKey CreateWithB(", cs);
        Assert.DoesNotContain("CreateWithA(", cs);
        // The instance exists before the call, so the initializer writes straight into its payload.
        Assert.Contains("new CacheKey(new SwiftHandle(", cs);
        Assert.Contains("._payload.DangerousGetHandle()", cs);
        Assert.DoesNotContain(report.SkippedItems, i => i.Name == "init" && i.Reason == SkipReason.DuplicateSignature);
        Assert.Contains(report.OverloadRenames, r => r.EmittedName == "CreateWithB");
    }

    [Fact]
    public void ManagedFrozenStruct_LabelOnlySibling_BecomesAFactory_ThatReleasesItsSourceBuffer()
    {
        var (cs, report) = EmitWithLabelOnlyInits("Blob", isFrozen: true);

        Assert.Matches(@"public Blob\(\s*nint ", cs);
        Assert.Contains("public static Blob CreateWithB(", cs);
        Assert.DoesNotContain("CreateWithA(", cs);
        // The managed instance copies the initialized value, and the buffer the initializer wrote is
        // destroyed and freed, so the factory holds the only copy.
        var factory = cs[cs.IndexOf("public static Blob CreateWithB(", StringComparison.Ordinal)..];
        int next = factory.IndexOf(" public ", "public static".Length, StringComparison.Ordinal);
        if (next > 0)
            factory = factory[..next];
        Assert.Contains("new Blob(new SwiftHandle(", factory);
        Assert.Contains("Destroy(", factory);
        Assert.Contains("NativeMemory.Free(", factory);
        Assert.DoesNotContain(report.SkippedItems, i => i.Name == "init" && i.Reason == SkipReason.DuplicateSignature);
    }

    // A throwing initializer writes no result, and the constructor and the factory allocate the
    // result buffer before the call: the buffer is released without a value-witness Destroy before the
    // throw. Left to the payload handle, the Destroy would run over uninitialized memory on
    // finalization; a raw buffer would leak.
    [Theory]
    [InlineData(false, "CacheKey", "_payload.MarkContentsBorrowed();")]
    [InlineData(true, "Blob", "NativeMemory.Free((void*)")]
    public void ThrowingInitializer_ReleasesTheUnwrittenResultBuffer_BeforeItThrows(bool isFrozen, string name, string release)
    {
        var (cs, _) = EmitWithLabelOnlyInits(name, isFrozen, throws: true, parameterType: "Swift.String");

        foreach (var member in new[] { $"public {name}(", $"public static {name} CreateWithB(" })
        {
            var body = cs[cs.IndexOf(member, StringComparison.Ordinal)..];
            var call = body.IndexOf("PInvoke_", StringComparison.Ordinal);
            var released = body.IndexOf(release, call, StringComparison.Ordinal);
            Assert.True(released > call, $"{member} releases the buffer after the call");
            Assert.True(released < body.IndexOf("throw", call, StringComparison.OrdinalIgnoreCase), $"{member} releases the buffer before the throw");
            // A conversion that throws (a null string) must find no storage allocated yet.
            var converted = body.IndexOf("EphemeralSwiftString(", StringComparison.Ordinal);
            var allocated = body.IndexOf("NativeMemory.Alloc(", StringComparison.Ordinal);
            Assert.InRange(converted, 0, call);
            Assert.True(allocated > converted && allocated < call, $"{member} allocates the result storage after converting its arguments");
        }
    }

    [Fact]
    public void NonFrozenStruct_FactoryAdoptingItsResultBuffer_KeepsAnUnwrittenPayloadFromBeingDestroyed()
    {
        // The factory's instance owns the buffer from before the call, as the constructor's does, so an
        // exit before Swift writes it (an argument that fails to marshal, a Swift error) must leave the
        // buffer to be freed without a value-witness Destroy, in both members.
        var (cs, _) = EmitWithLabelOnlyInits("CacheKey", isFrozen: false, throws: true, parameterType: "Swift.String");

        int factoryStart = cs.IndexOf("public static CacheKey CreateWithB(", StringComparison.Ordinal);
        int constructorStart = cs.IndexOf("public CacheKey(", StringComparison.Ordinal);
        Assert.InRange(constructorStart, 0, factoryStart);
        foreach (var body in new[] { cs[constructorStart..factoryStart], cs[factoryStart..] })
        {
            var guarded = System.Text.RegularExpressions.Regex.Match(body,
                @"bool (\w+) = false;\s*try\s*\{\s*PInvoke_[\s\S]*?finally\s*\{\s*if \(!\1\)\s*([\w.]*)_payload\.MarkConsumed\(\);");
            Assert.True(guarded.Success, body);
        }
    }

    [Theory]
    [InlineData(false, "CacheKey")]
    [InlineData(true, "Blob")]
    public void FlooredEnumArgument_IsRefusedBeforeTheResultStorageIsAllocated(bool isFrozen, string name)
    {
        // The call passes a simple enum through its guard inside the argument list, after the result
        // storage exists; a refused case would leave that storage holding no value.
        var (cs, _) = EmitWithLabelOnlyInits(name, isFrozen, throws: true, parameterType: "TestModule.Mode", flooredEnum: true);

        foreach (var member in new[] { $"public {name}(", $"public static {name} CreateWithB(" })
        {
            var body = cs[cs.IndexOf(member, StringComparison.Ordinal)..];
            var call = body.IndexOf("PInvoke_", StringComparison.Ordinal);
            var guarded = body.IndexOf("Require(", StringComparison.Ordinal);
            var allocated = body.IndexOf("NativeMemory.Alloc(", StringComparison.Ordinal);
            Assert.True(guarded < allocated && allocated < call, $"{member} refuses a floored case before it allocates");
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SupportsInitFactoryRecovery_CoversStructsProjectedAsClasses(bool isFrozen, bool expected)
    {
        var typeDatabase = CreateTypeDatabase();
        var module = CreateModuleDecl();
        var structDecl = CreateStructDecl(isFrozen ? "Blob" : "CacheKey", module, isFrozen);
        Register(typeDatabase, structDecl, managed: true);

        Assert.Equal(expected, OverloadNameDisambiguator.SupportsInitFactoryRecovery(structDecl, typeDatabase));
    }

    private static (string Cs, BindingReport Report) EmitWithLabelOnlyInits(string name, bool isFrozen, bool throws = false,
        string parameterType = "Swift.Int", bool flooredEnum = false)
    {
        var typeDatabase = CreateTypeDatabase();
        if (throws)
            typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings"; // a throwing initializer binds through its wrapper
        var module = CreateModuleDecl();
        var structDecl = CreateStructDecl(name, module, isFrozen);
        Register(typeDatabase, structDecl, managed: true, flooredEnum);
        AddInit(structDecl, module, "a", throws, parameterType);
        AddInit(structDecl, module, "b", throws, parameterType);

        ReportCollector.Reset();
        ReportCollector.Start(module);
        try
        {
            ITypeHandler handler = isFrozen
                ? new FrozenStructHandler(NullLogger<FrozenStructHandler>.Instance)
                : new NonFrozenStructHandler(NullLogger<NonFrozenStructHandler>.Instance);
            var csOutput = new StringWriter();
            var env = handler.Marshal(structDecl, typeDatabase);
            handler.Emit(new CSharpWriter(csOutput), new SwiftWriter(new StringWriter()), env,
                new Conductor(new NullLoggerFactory()), TypeHandlerContext.Empty);
            var report = ReportCollector.Complete();
            Assert.NotNull(report);
            return (csOutput.ToString(), report!);
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    private static void AddInit(StructDecl parent, ModuleDecl module, string label, bool throws, string parameterType)
    {
        var init = new MethodDecl
        {
            Name = "init",
            MangledName = $"$s10TestModule{parent.Name.Length}{parent.Name}V{label}ACSi_tcfC",
            MethodType = MethodType.Static,
            IsConstructor = true,
            CSSignature = new List<ArgumentDecl>
            {
                Arg(string.Empty, $"TestModule.{parent.Name}", module),
                Arg(label, parameterType, module),
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent,
            ModuleDecl = module,
            Throws = throws,
            IsAsync = false,
            IsSynthesizedAccessor = false,
        };
        parent.Methods.Add(init);
    }

    private static ArgumentDecl Arg(string name, string type, ModuleDecl module) => new()
    {
        Name = name,
        PrivateName = name,
        SwiftTypeSpec = new NamedTypeSpec(type),
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = module,
    };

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
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        return typeDatabase;
    }

    private static void Register(TypeDatabase typeDatabase, StructDecl structDecl, bool managed, bool flooredEnum = false)
    {
        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        if (flooredEnum)
        {
            // `enum Mode: Int { case now; @available(iOS 99, *) case future }`
            module.RegisterType(
                SwiftTypeName.FromModuleQualifiedName("TestModule.Mode"),
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Mode"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Mode"),
                    MetadataAccessor = "$s10TestModule4ModeOMa",
                    Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
                    Kind = TypeRecordKind.Enum,
                    HasCaseFloorGuard = true,
                });
        }
        module.RegisterType(
            structDecl.SwiftTypeName,
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", structDecl.Name),
                SwiftTypeName = structDecl.SwiftTypeName,
                MetadataAccessor = structDecl.MetadataAccessor,
                Flags = (structDecl.IsFrozen ? TypeRecordFlags.Frozen : TypeRecordFlags.None)
                    | (managed ? TypeRecordFlags.RequiresMemoryManagement : TypeRecordFlags.None),
                Kind = TypeRecordKind.Struct,
            });
        typeDatabase.AddModuleDatabase(module);
    }

    private static ModuleDecl CreateModuleDecl() => new()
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

    private static StructDecl CreateStructDecl(string name, ModuleDecl moduleDecl, bool isFrozen)
    {
        var structDecl = new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}VN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            IsFrozen = isFrozen,
            MetadataAccessor = $"$s10TestModule{name.Length}{name}VMa",
        };
        moduleDecl.Types.Add(structDecl);
        return structDecl;
    }
}
