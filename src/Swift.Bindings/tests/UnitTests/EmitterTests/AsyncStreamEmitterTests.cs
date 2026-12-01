// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.IO;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for AsyncStreamEmitter. Stream properties enumerate by pulling: the C# getter only builds a
/// <c>SwiftPullAsyncStream&lt;T&gt;</c>, the per-property Swift wrapper opens an iterator box over a
/// closure that reads the property (under its isolation: @MainActor, custom `actor`, or none), and
/// the module's step wrapper pulls one element per MoveNextAsync. Parameterized-protocol element
/// types stay rejected because the @_cdecl wrapper can't spell iOS 16+ parameterized-protocol types.
/// </summary>
public class AsyncStreamEmitterTests
{
    [Fact]
    public void UnisolatedStream_OpenWrapperBoxesAPropertyReadAndStartsNothing()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var classDecl = CreateClassDecl("Sensor", moduleDecl);

        var property = CreateAsyncStreamProperty("readings", classDecl, moduleDecl);
        var typeDatabase = new MockTypeDatabase();
        var skipReason = MemberEmissionValidator.CanEmitProperty(
            property, typeDatabase, out _, out var projectedTypeName);
        Assert.Null(skipReason);
        Assert.Equal("nint", projectedTypeName);

        var swift = EmitOpenWrapper(property, "SBW_StreamOpen_TestModule_Sensor_readings", "TestModule.Sensor");

        Assert.Contains("@_cdecl(\"SBW_StreamOpen_TestModule_Sensor_readings\")", swift);
        Assert.Contains("(_ self_: Swift.UnsafeMutableRawPointer) -> Swift.UnsafeMutableRawPointer", swift);
        Assert.Contains("return _sbwOpenStreamPull { __self.readings }", swift);
        // The open wrapper starts no task and iterates nothing; that is the step wrapper's job.
        Assert.DoesNotContain("Task", swift);
        Assert.DoesNotContain("for await", swift);
        Assert.DoesNotContain("@MainActor", swift);
    }

    [Theory]
    [InlineData("Camera", "sampleBuffer", true, false, false, false, false)]
    [InlineData("DataStream", "events", false, false, true, false, false)]
    [InlineData("DataProcessor", "results", false, true, false, false, false)]
    [InlineData("DataProcessor", "results", false, true, false, true, false)]
    [InlineData("Camera", "globalUpdates", true, false, false, false, true)]
    [InlineData("Camera", "statusUpdates", true, false, false, true, false)]
    public void MemberEmissionValidator_AllowsAsyncStreamAcrossActorContexts(
        string className, string propertyName, bool mainActor, bool customActor,
        bool memberActor, bool nonisolated, bool isStatic)
    {
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var parent = CreateClassDecl(className, module);
        parent.IsMainActorIsolated = mainActor;
        parent.IsActor = customActor;
        var property = CreateAsyncStreamProperty(propertyName, parent, module);
        property.IsActorIsolated = memberActor;
        property.IsNonisolated = nonisolated;
        property.IsStatic = isStatic;

        var skipReason = MemberEmissionValidator.CanEmitProperty(
            property, new MockTypeDatabase(), out _, out var projectedTypeName);

        Assert.Null(skipReason);
        Assert.Equal("nint", projectedTypeName);
    }

    [Fact]
    public void EmitSwiftWrapper_CustomActorIsolated_AwaitsThePropertyRead()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var actorDecl = CreateClassDecl("DataProcessor", moduleDecl);
        actorDecl.IsActor = true;
        var property = CreateAsyncStreamProperty("results", actorDecl, moduleDecl);

        var swift = EmitOpenWrapper(property, "SBW_StreamOpen_TestModule_DataProcessor_results", "TestModule.DataProcessor");

        Assert.DoesNotContain("@MainActor", swift);
        // Actor-isolated property: the read hops to the actor's executor inside the first step.
        Assert.Contains("_sbwOpenStreamPull { await __self.results }", swift);
    }

    [Fact]
    public void EmitSwiftWrapper_CustomActorNonisolated_ReadsWithoutAwait()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var actorDecl = CreateClassDecl("DataProcessor", moduleDecl);
        actorDecl.IsActor = true;
        var property = CreateAsyncStreamProperty("results", actorDecl, moduleDecl);
        property.IsNonisolated = true;

        var swift = EmitOpenWrapper(property, "SBW_StreamOpen_TestModule_DataProcessor_results", "TestModule.DataProcessor");

        Assert.DoesNotContain("@MainActor", swift);
        // Nonisolated property access is synchronous: an `await` would draw a Swift warning.
        Assert.DoesNotContain("await", swift);
        Assert.Contains("_sbwOpenStreamPull { __self.results }", swift);
    }

    [Fact]
    public void EmitSwiftWrapper_MainActorProperty_ReadsInAMainActorClosure_AndTheWrapperStaysCallableAnywhere()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var classDecl = CreateClassDecl("Camera", moduleDecl);
        classDecl.IsMainActorIsolated = true;
        var property = CreateAsyncStreamProperty("frames", classDecl, moduleDecl);

        var swift = EmitOpenWrapper(property, "SBW_StreamOpen_TestModule_Camera_frames", "TestModule.Camera");

        Assert.Contains("_sbwOpenStreamPull { @MainActor in await __self.frames }", swift);
        // The open wrapper is called from whichever thread starts the enumeration, so it must not be
        // main-actor isolated itself; only the read is.
        Assert.DoesNotContain("@MainActor\n@_cdecl", swift.Replace("\r\n", "\n"));
    }

    [Fact]
    public void EmitSwiftWrapper_StaticProperty_TakesNoReceiver()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var classDecl = CreateClassDecl("Clock", moduleDecl);
        var property = CreateAsyncStreamProperty("ticks", classDecl, moduleDecl);
        property.IsStatic = true;

        var swift = EmitOpenWrapper(property, "SBW_StreamOpen_TestModule_Clock_ticks", "TestModule.Clock");

        Assert.Contains("SBW_StreamOpen_TestModule_Clock_ticks() -> Swift.UnsafeMutableRawPointer", swift);
        Assert.Contains("_sbwOpenStreamPull { TestModule.Clock.ticks }", swift);
        Assert.DoesNotContain("self_", swift);
    }

    [Fact]
    public void PullInfrastructure_RunsOneRegisteredTaskPerStep_WithExactlyOneTerminalCallback()
    {
        var swiftOutput = new StringWriter();
        var context = ModuleEmissionContext.CreateImplicitFallback();

        Assert.True(AsyncStreamEmitter.EmitPullInfrastructureIfNeeded(new SwiftWriter(swiftOutput), "TestModule", context));
        Assert.False(AsyncStreamEmitter.EmitPullInfrastructureIfNeeded(new SwiftWriter(swiftOutput), "TestModule", context));

        var swift = swiftOutput.ToString();
        Assert.Contains("@_cdecl(\"SBW_StreamPullNext_TestModule\")", swift);
        // One registered task per step, cancellable through the shared registry.
        Assert.Contains("_sbwRegisterTask(cancelKey, _sbwEntry)", swift);
        Assert.Contains("defer { _sbwUnregisterTask(cancelKey) }", swift);
        Assert.Contains("if _sbwAssignTask(_sbwEntry, _sbwTask) { _sbwTask.cancel() }", swift);
        // Element, end or error: the end callback runs only when no element was delivered, and the
        // error callback only from the catch.
        Assert.Contains("let delivered = try await pull.next { elementCallback($0, context) }", swift);
        Assert.Contains("if !delivered { endCallback(context) }", swift);
        Assert.Contains("errorCallback(context, $0)", swift);
        // The property is read lazily, in the first step, and only one element is taken per step.
        Assert.Contains("iterator = await source().makeAsyncIterator()", swift);
        Assert.DoesNotContain("for await", swift);
        // The box is handed out retained; the managed side releases it.
        Assert.Contains("passRetained(", swift);
    }

    [Fact]
    public void EmitElementCallback_DeliversToTheStep_AndNeverUnwindsIntoSwift()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var classDecl = CreateClassDecl("Sensor", moduleDecl);
        var property = CreateAsyncStreamProperty("readings", classDecl, moduleDecl);
        var asyncStreamHandler = new AsyncStreamHandler(new MockTypeDatabase());

        var csOutput = new StringWriter();
        AsyncStreamEmitter.EmitElementCallback(new CSharpWriter(csOutput), property, asyncStreamHandler, "readings_AsyncStream");

        var cs = csOutput.ToString();
        Assert.Contains("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(", cs);
        Assert.Contains("private static unsafe void readings_AsyncStream_OnElement(void* elementPtr, long context)", cs);
        Assert.Contains("global::Swift.SwiftPullAsyncStream<nint>.DeliverElement(context, new IntPtr(elementPtr));", cs);
        Assert.Contains("catch (global::System.Exception", cs);
    }

    [Fact]
    public void PInvokeDeclarations_MatchTheSwiftWrappers()
    {
        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        AsyncStreamEmitter.EmitPInvokeDeclaration(csWriter, "SBW_StreamOpen_TestModule_Sensor_readings", "libSensor", isStatic: false);
        AsyncStreamEmitter.EmitPInvokeDeclaration(csWriter, "SBW_StreamOpen_TestModule_Clock_ticks", "libSensor", isStatic: true);
        AsyncStreamEmitter.EmitPullNextPInvokeDeclaration(csWriter, "TestModule", "libSensor");

        var cs = csOutput.ToString();
        Assert.Contains("private static unsafe partial IntPtr PInvoke_SBW_StreamOpen_TestModule_Sensor_readings(void* self);", cs);
        Assert.Contains("private static unsafe partial IntPtr PInvoke_SBW_StreamOpen_TestModule_Clock_ticks();", cs);
        Assert.Contains("EntryPoint = \"SBW_StreamPullNext_TestModule\"", cs);
        Assert.Contains(
            "SBW_StreamPullNext(IntPtr box, delegate* unmanaged[Cdecl]<void*, long, void> elementCallback, " +
            "delegate* unmanaged[Cdecl]<long, void> endCallback, delegate* unmanaged[Cdecl]<long, byte*, void> errorCallback, " +
            "long cancelKey, long context);", cs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitPropertyGetter_BuildsAPullStream_AndCallsNothingInSwift(bool throwing)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var classDecl = CreateClassDecl("Sensor", moduleDecl);
        var property = throwing
            ? CreateAsyncThrowingStreamProperty("readings", classDecl, moduleDecl)
            : CreateAsyncStreamProperty("readings", classDecl, moduleDecl);
        var asyncStreamHandler = new AsyncStreamHandler(new MockTypeDatabase());

        var csOutput = new StringWriter();
        AsyncStreamEmitter.EmitPropertyGetter(new CSharpWriter(csOutput), property, asyncStreamHandler,
            "SBW_StreamOpen_TestModule_Sensor_readings", "readings_AsyncStream", classDecl);

        var cs = csOutput.ToString();
        // Nothing reaches Swift before the getter returns: the getter used to start the producer here.
        var beforeReturn = cs.Substring(0, cs.IndexOf("return ", System.StringComparison.Ordinal));
        Assert.DoesNotContain("PInvoke_", beforeReturn);
        Assert.Contains("return new global::Swift.SwiftPullAsyncStream<nint>(", cs);
        // The open call sits inside the lambda the first MoveNextAsync runs, never in the getter body.
        Assert.Contains("() => { var __box = PInvoke_SBW_StreamOpen_TestModule_Sensor_readings((void*)", cs);
        Assert.Contains("global::System.GC.KeepAlive(this); return __box; }", cs);
        Assert.Contains("SBW_StreamPullNext(__box, &readings_AsyncStream_OnElement, global::Swift.SwiftPullAsyncStream.EndCallback, global::Swift.SwiftPullAsyncStream.ErrorCallback, __cancelKey, __context)", cs);
        Assert.Contains("static __k => SBW_CancelTask(__k)", cs);
        Assert.Contains("static __k => SBW_UnregisterTask(__k)", cs);
        Assert.DoesNotContain("SwiftAsyncStream<", cs);
    }

    private static string EmitOpenWrapper(PropertyDecl property, string wrapperName, string parentTypeName)
    {
        var swiftOutput = new StringWriter();
        AsyncStreamEmitter.EmitSwiftWrapper(new SwiftWriter(swiftOutput), property, wrapperName, parentTypeName);
        return swiftOutput.ToString();
    }

    [Fact]
    public void MemberEmissionValidator_AllowsAsyncThrowingStream()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var classDecl = CreateClassDecl("Feed", moduleDecl);
        var property = CreateAsyncThrowingStreamProperty("events", classDecl, moduleDecl);

        var skipReason = MemberEmissionValidator.CanEmitProperty(
            property, new MockTypeDatabase(), out _, out var projectedTypeName);

        Assert.Null(skipReason);
        Assert.Equal("nint", projectedTypeName);
    }

    #region Helpers

    private static ClassDecl CreateClassDecl(string name, ModuleDecl moduleDecl)
    {
        return new ClassDecl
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
            ModuleDecl = moduleDecl,
        };
    }

    private static PropertyDecl CreateAsyncStreamProperty(string name, TypeDecl parentDecl, ModuleDecl moduleDecl)
    {
        // AsyncStream<Element> type spec — use _Concurrency.AsyncStream as the handler expects
        var asyncStreamType = new NamedTypeSpec("_Concurrency.AsyncStream",
            new TypeSpec[] { new NamedTypeSpec("Swift.Int") });

        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = asyncStreamType,
            IsStatic = false,
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Accessors = new List<AccessorDecl>(),
            HasStorage = false,
        };
    }

    private static PropertyDecl CreateAsyncThrowingStreamProperty(string name, TypeDecl parentDecl, ModuleDecl moduleDecl)
    {
        // AsyncThrowingStream<Element, any Error> — the handler keys off the type name, so the
        // element type is enough to exercise the throwing-stream rejection path.
        var asyncThrowingStreamType = new NamedTypeSpec("_Concurrency.AsyncThrowingStream",
            new TypeSpec[] { new NamedTypeSpec("Swift.Int") });

        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = asyncThrowingStreamType,
            IsStatic = false,
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Accessors = new List<AccessorDecl>(),
            HasStorage = false,
        };
    }

    /// <summary>
    /// Mock type database with Swift.Int registered so AsyncStream element type resolves.
    /// </summary>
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
                }
            };
        }

        public bool IsTypeProcessed(SwiftTypeName swiftTypeName) => _types.ContainsKey(swiftTypeName.ModuleQualifiedName);

        public bool TryGetTypeRecord(SwiftTypeName swiftTypeName, out TypeRecord record)
        {
            return _types.TryGetValue(swiftTypeName.ModuleQualifiedName, out record);
        }

        public string GetLibraryPath(string moduleName) => "";

        public void UpdateTypeRecord(SwiftTypeName name, TypeRecord record) { }
    }

    #endregion
}
