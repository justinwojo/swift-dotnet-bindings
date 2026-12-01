// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// A member a library ships only in its simulator slice (<c>#if targetEnvironment(simulator)</c>) is bound
/// from the simulator slice, and the one managed assembly serves the device too, where the wrapper has no
/// symbol for it. These tests pin the refusal: the member is found by symbol, flagged and documented, and
/// its generated body throws <see cref="System.PlatformNotSupportedException"/> off the simulator before
/// the native call.
/// </summary>
public class SimulatorOnlyMemberRefusalTests
{
    private const string Module = "TestModule";

    private static StructDecl Probe(ModuleDecl module) => new()
    {
        Name = "Probe",
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{Module}.Probe"),
        IsFrozen = true,
        MetadataAccessor = "$s10TestModule5ProbeVMa",
        MangledName = "$s10TestModule5ProbeV",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Conformances = new List<TypeConformance>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        ParentDecl = module,
        ModuleDecl = module,
    };

    private static ModuleDecl EmptyModule() => new()
    {
        Name = Module,
        Dependencies = new List<string>(),
        Types = new List<TypeDecl>(),
        Methods = new List<MethodDecl>(),
        Properties = new List<PropertyDecl>(),
        Protocols = new List<ProtocolDecl>(),
        ParentDecl = null,
        ModuleDecl = null,
    };

    [Fact]
    public void Apply_MarksTheSimulatorOnlyMembersAndDocumentsThem()
    {
        var module = EmptyModule();
        var probe = Probe(module);
        module.Types.Add(probe);
        var shared = TestDecls.Method("everywhere");
        var simulatorMethod = TestDecls.Method("simulatorOnly");
        var initializer = TestDecls.Method("init", isConstructor: true) with { MangledName = "$s10TestModule5ProbeVACycfC" };
        var simulatorProperty = TestDecls.Property("simulatorValue", hasSetter: true);
        var sharedProperty = TestDecls.Property("value");
        probe.Methods.AddRange([shared, simulatorMethod, initializer]);
        probe.Properties.AddRange([simulatorProperty, sharedProperty]);
        foreach (var decl in new BaseDecl[] { shared, simulatorMethod, initializer, simulatorProperty, sharedProperty })
            decl.ParentDecl = probe;

        // The ABI names an initializer with its non-allocating suffix; the detector adds both spellings.
        var symbols = new HashSet<string>(StringComparer.Ordinal)
        {
            simulatorMethod.MangledName,
            "$s10TestModule5ProbeVACycfc", "$s10TestModule5ProbeVACycfC",
            simulatorProperty.Accessors[0].Method.MangledName,
        };

        var marked = SimulatorOnlyMembers.Apply(module, symbols);

        Assert.True(simulatorMethod.IsSimulatorOnly);
        Assert.True(initializer.IsSimulatorOnly);
        // The device lacks the whole property, so its setter is refused with its getter.
        Assert.All(simulatorProperty.Accessors, a => Assert.True(a.Method.IsSimulatorOnly));
        Assert.False(shared.IsSimulatorOnly);
        Assert.All(sharedProperty.Accessors, a => Assert.False(a.Method.IsSimulatorOnly));

        Assert.Contains(SimulatorOnlyMembers.Remark, simulatorMethod.Documentation!.Remarks);
        Assert.Contains(SimulatorOnlyMembers.Remark, simulatorProperty.Documentation!.Remarks);
        Assert.Null(shared.Documentation);

        Assert.Equal(
            new[] { ("method", "TestModule.Probe.simulatorOnly"), ("initializer", "TestModule.Probe.init"), ("property", "TestModule.Probe.simulatorValue") },
            marked.Select(m => (m.Kind, m.Declaration)).ToArray());
    }

    [Fact]
    public void SimulatorOnlyMethod_RefusesTheCallOffTheSimulatorBeforeCallingSwift()
    {
        var cs = EmitMethod(simulatorOnly: true);

        var guardAt = cs.IndexOf(AvailabilityAttributeEmitter.NotOnSimulatorCondition, StringComparison.Ordinal);
        Assert.True(guardAt >= 0, cs);
        Assert.Contains("throw new global::System.PlatformNotSupportedException(\"Probe.increment is available only on the simulator", cs);
        // The refusal comes before the P/Invoke call in the body.
        var callAt = cs.IndexOf("PInvoke_", guardAt, StringComparison.Ordinal);
        Assert.True(callAt > guardAt, cs);
    }

    [Fact]
    public void MemberShippedOnBothSlices_HasNoSimulatorGuard()
    {
        var cs = EmitMethod(simulatorOnly: false);

        Assert.DoesNotContain("RuntimeIdentifier", cs);
    }

    [Fact]
    public void DeviceSliceReadForTheComparison_LeavesTheInputResolutionReportAlone()
    {
        // The device slice ships no .swiftinterface, which resolving it as a generation input would
        // record as a degradation and fail under --strict-inputs. Read only for the comparison, it
        // must leave the report exactly as the simulator generation recorded it.
        using var fixture = new XCFrameworkFixture("Lib.xcframework");
        fixture.WriteInfoPlist(TwoSlicePlist);
        var simulatorModule = Slice(fixture, "ios-arm64-simulator", "arm64-apple-ios-simulator",
            """{"ABIRoot":{"kind":"Root","children":[{"kind":"TypeDecl","name":"Probe","children":[{"kind":"Function","name":"shared","mangledName":"$s_shared"},{"kind":"Function","name":"simOnly","mangledName":"$s_simOnly"}]}]}}""");
        fixture.CreateSwiftInterface(simulatorModule, "arm64-apple-ios-simulator");
        Slice(fixture, "ios-arm64", "arm64-apple-ios",
            """{"ABIRoot":{"kind":"Root","children":[{"kind":"TypeDecl","name":"Probe","children":[{"kind":"Function","name":"shared","mangledName":"$s_shared"}]}]}}""");
        var runner = new MockCommandRunner();
        runner.SetResponse("file", 0, "dynamically linked shared library");
        InputResolutionReport.Reset();
        var simulator = XCFrameworkResolver.Resolve(fixture.RootPath, fixture.OutputPath,
            XCFrameworkPlatformTarget.Simulator, NullLogger.Instance, runner);
        var recorded = InputResolutionReport.Decisions.ToArray();

        var symbols = BindingsGeneratorCommand.DetectSimulatorOnlySymbols(fixture.RootPath, simulator,
            PlatformInfoFactory.Create(ApplePlatform.iOS), null, NullLogger.Instance, runner);

        Assert.Equal(new[] { "$s_simOnly" }, symbols!.ToArray());
        Assert.Equal(recorded, InputResolutionReport.Decisions);
        Assert.False(InputResolutionReport.HasDegradations);
        InputResolutionReport.Reset();

        static string Slice(XCFrameworkFixture fixture, string identifier, string triple, string abi)
        {
            var sliceDir = fixture.CreateSlice(identifier, "Lib.framework", "Lib.framework/Lib");
            var moduleDir = fixture.CreateSwiftModule(sliceDir, "Lib.framework", "Lib");
            File.WriteAllText(Path.Combine(moduleDir, $"{triple}.abi.json"), abi);
            fixture.CreateTbd(moduleDir, "Lib");
            return moduleDir;
        }
    }

    private const string TwoSlicePlist = """
        <?xml version="1.0" encoding="UTF-8"?>
        <plist version="1.0">
        <dict>
            <key>AvailableLibraries</key>
            <array>
                <dict>
                    <key>BinaryPath</key><string>Lib.framework/Lib</string>
                    <key>LibraryIdentifier</key><string>ios-arm64-simulator</string>
                    <key>LibraryPath</key><string>Lib.framework</string>
                    <key>SupportedArchitectures</key><array><string>arm64</string></array>
                    <key>SupportedPlatform</key><string>ios</string>
                    <key>SupportedPlatformVariant</key><string>simulator</string>
                </dict>
                <dict>
                    <key>BinaryPath</key><string>Lib.framework/Lib</string>
                    <key>LibraryIdentifier</key><string>ios-arm64</string>
                    <key>LibraryPath</key><string>Lib.framework</string>
                    <key>SupportedArchitectures</key><array><string>arm64</string></array>
                    <key>SupportedPlatform</key><string>ios</string>
                </dict>
            </array>
        </dict>
        </plist>
        """;

    /// <summary>
    /// The C# a sync, Int-returning instance method on a frozen struct emits through
    /// <see cref="MethodHandler"/>, as the ordinary member path does.
    /// </summary>
    private static string EmitMethod(bool simulatorOnly)
    {
        var module = EmptyModule();
        var probe = Probe(module);
        module.Types.Add(probe);

        var method = new MethodDecl
        {
            Name = "increment",
            MangledName = "$s10TestModule5ProbeV9incrementSiyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = probe,
                    ModuleDecl = module,
                },
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = probe,
            ModuleDecl = module,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
        };
        probe.Methods.Add(method);
        if (simulatorOnly)
            SimulatorOnlyMembers.Apply(module, new HashSet<string>(StringComparer.Ordinal) { method.MangledName });

        var typeDatabase = new TypeDatabase();
        var testModule = new ModuleTypeDatabase(Module, "/fake/path");
        testModule.RegisterType(probe.SwiftTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName(Module, "Probe"),
            SwiftTypeName = probe.SwiftTypeName,
            MetadataAccessor = probe.MetadataAccessor,
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct,
        });
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(SwiftTypeName.FromModuleQualifiedName("Swift.Int"), new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.NIntType,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            MetadataAccessor = "$sSiMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct,
        });
        typeDatabase.AddModuleDatabase(swiftModule);
        typeDatabase.AddModuleDatabase(testModule);

        var csText = new StringWriter();
        var handler = new MethodHandler(new NullLogger<MethodHandler>());
        var env = handler.Marshal(method, typeDatabase);
        handler.Emit(new CSharpWriter(csText), new SwiftWriter(new StringWriter()), env,
            new Conductor(new NullLoggerFactory()), TypeHandlerContext.Empty);
        return csText.ToString();
    }
}
