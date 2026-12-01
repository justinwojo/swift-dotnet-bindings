// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Swift;
using Swift.Runtime;
using Swift.Runtime.InteropServices;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// A binding registers its simple enums' metadata, case codecs and conformance symbols from its
/// module initializer. A C# enum has no code, so another binding that uses it (as an array element,
/// an optional payload, a conformance lookup) never calls into the enum's module, and Mono never runs
/// that initializer. Each test here loads a binding-shaped assembly whose initializer has provably
/// not run when its enum is first used, then checks the registry finds what the initializer
/// registers.
/// </summary>
public class UnrunModuleInitializerTests
{
    private const string SwiftCore = "/usr/lib/swift/libswiftCore.dylib";
    private const string IntHashableSymbol = "$sSiSHsMc";

    private static TypeMetadata Int32Metadata => TypeMetadata.GetTypeMetadataOrThrow<int>();

    [Fact]
    public void LoadedEnumDoesNotRunItsModuleInitializer()
    {
        // The precondition every other test relies on, pinned on its own: using the enum's type
        // runs nothing, and the runtime's explicit request does.
        var binding = UnrunBindingModule.Define(nameof(LoadedEnumDoesNotRunItsModuleInitializer));
        _ = binding.EnumType.GetEnumValuesAsUnderlyingType();
        Assert.Equal(0, binding.InitializerRuns);

        RuntimeHelpers.RunModuleConstructor(binding.EnumType.Module.ModuleHandle);
        Assert.Equal(1, binding.InitializerRuns);
    }

    [Fact]
    public void EnumMetadata_RegisteredByAnUnrunInitializer_Resolves()
    {
        var expected = Int32Metadata;
        var binding = UnrunBindingModule.Define(nameof(EnumMetadata_RegisteredByAnUnrunInitializer_Resolves),
            type => TypeMetadata.RegisterMetadata(type, expected));
        Assert.Equal(0, binding.InitializerRuns);

        Assert.True(TypeMetadata.TryGetTypeMetadata(binding.EnumType, out var metadata, out var failure), failure?.ToString());
        Assert.Equal(expected, metadata!.Value);
        Assert.Equal(1, binding.InitializerRuns);
    }

    // The container tests below pass on CoreCLR even without the registries' retry: CoreCLR runs
    // the initializer of every module a generic instantiation's arguments come from when the
    // instantiation is first used. Mono does not, which is the reported failure; on the host they
    // pin that the containers work end to end over another module's enum.
    [Fact]
    public void ArrayOfEnum_FromAnUnrunModule_RoundTrips()
    {
        var expected = Int32Metadata;
        var binding = UnrunBindingModule.Define(nameof(ArrayOfEnum_FromAnUnrunModule_RoundTrips),
            type => TypeMetadata.RegisterMetadata(type, expected));

        var arrayType = UnrunBindingModule.Close(typeof(SwiftArray<>), binding.EnumType);
        using var array = (IDisposable)Activator.CreateInstance(arrayType)!;
        var second = Enum.ToObject(binding.EnumType, 1);
        arrayType.GetMethod("Append", [binding.EnumType])!.Invoke(array, [second]);

        Assert.Equal(1, binding.InitializerRuns);
        Assert.Equal(1, (int)arrayType.GetProperty("Count")!.GetValue(array)!);
        Assert.Equal(second, arrayType.GetProperty("Item")!.GetValue(array, [0]));
    }

    [Fact]
    public void OptionalOfEnum_FromAnUnrunModule_RoundTrips()
    {
        var expected = Int32Metadata;
        var binding = UnrunBindingModule.Define(nameof(OptionalOfEnum_FromAnUnrunModule_RoundTrips),
            type => TypeMetadata.RegisterMetadata(type, expected));

        var optionalType = UnrunBindingModule.Close(typeof(SwiftOptional<>), binding.EnumType);
        var second = Enum.ToObject(binding.EnumType, 1);
        using var optional = (IDisposable)optionalType.GetMethod("NewSome")!.Invoke(null, [second])!;

        Assert.Equal(1, binding.InitializerRuns);
        Assert.Equal(second, optionalType.GetProperty("Some")!.GetValue(optional));
    }

    [Fact]
    public void CaseCodec_RegisteredByAnUnrunInitializer_IsFound()
    {
        var codec = new NeverCalledCodec();
        var binding = UnrunBindingModule.Define(nameof(CaseCodec_RegisteredByAnUnrunInitializer_IsFound),
            type => SimpleEnumCaseCodecs.Register(type, codec));
        Assert.Equal(0, binding.InitializerRuns);

        Assert.True(SimpleEnumCaseCodecs.TryGet(binding.EnumType, out var found));
        Assert.Same(codec, found);
        Assert.Equal(1, binding.InitializerRuns);
    }

    [Fact]
    public void CaseCodec_AbsentAfterTheInitializerRan_StaysAbsentUntilRegistered()
    {
        var binding = UnrunBindingModule.Define(nameof(CaseCodec_AbsentAfterTheInitializerRan_StaysAbsentUntilRegistered));

        Assert.False(SimpleEnumCaseCodecs.TryGet(binding.EnumType, out _));
        Assert.False(SimpleEnumCaseCodecs.TryGet(binding.EnumType, out _));
        Assert.Equal(1, binding.InitializerRuns);

        // A codec registered afterwards is still found: the remembered miss sits behind the
        // registered codecs, never in front of them.
        var codec = new NeverCalledCodec();
        SimpleEnumCaseCodecs.Register(binding.EnumType, codec);
        Assert.True(SimpleEnumCaseCodecs.TryGet(binding.EnumType, out var found));
        Assert.Same(codec, found);
    }

    [Fact]
    public void CaseCodec_MissedInsideItsOwnInitializer_IsStillFoundByAnotherThread()
    {
        // The initializer looks its own enum up before registering the codec (a miss, since the
        // codec is not registered yet), then lets another thread look it up while it is still
        // running. That thread must wait for the initializer, not take the first thread's miss.
        var codec = new NeverCalledCodec();
        var otherStarted = new ManualResetEventSlim();
        bool? otherFound = null;
        Thread? other = null;
        var binding = UnrunBindingModule.Define(nameof(CaseCodec_MissedInsideItsOwnInitializer_IsStillFoundByAnotherThread),
            type =>
            {
                Assert.False(SimpleEnumCaseCodecs.TryGet(type, out _));
                other = new Thread(() =>
                {
                    otherStarted.Set();
                    otherFound = SimpleEnumCaseCodecs.TryGet(type, out _);
                });
                other.Start();
                otherStarted.Wait();
                Thread.Sleep(200);
                SimpleEnumCaseCodecs.Register(type, codec);
            });

        Assert.True(SimpleEnumCaseCodecs.TryGet(binding.EnumType, out var found));
        Assert.Same(codec, found);
        other!.Join();
        Assert.True(otherFound);
    }

    [Fact]
    public void ConformanceSymbol_DeclaredByAnUnrunInitializer_Resolves()
    {
        var binding = UnrunBindingModule.Define(nameof(ConformanceSymbol_DeclaredByAnUnrunInitializer_Resolves),
            type => SwiftMarshal.RegisterConformanceSymbol(type, typeof(ISwiftHashable), SwiftCore, IntHashableSymbol));
        Assert.Equal(0, binding.InitializerRuns);

        Assert.True(ConformanceSymbolRegistry.TryResolve(binding.EnumType, typeof(ISwiftHashable), out var descriptor));
        Assert.True(descriptor.IsValid);
        Assert.Equal(1, binding.InitializerRuns);
    }

    [Fact]
    public void GenericClosedOverAnUnrunModulesType_RunsThatModulesInitializer()
    {
        // A binding registers a runtime generic closed over its own type (a carrier such as
        // SwiftObjectKey<TIdentity>), whose own module is not the binding's.
        var expected = Int32Metadata;
        Type? carrier = null;
        var binding = UnrunBindingModule.Define(nameof(GenericClosedOverAnUnrunModulesType_RunsThatModulesInitializer),
            _ => TypeMetadata.RegisterMetadata(carrier!, expected));
        carrier = UnrunBindingModule.Close(typeof(StrongBox<>), binding.EnumType);
        Assert.NotEqual(binding.EnumType.Module, carrier.Module);

        Assert.True(TypeMetadata.TryGetTypeMetadata(carrier, out var metadata, out var failure), failure?.ToString());
        Assert.Equal(expected, metadata!.Value);
        Assert.Equal(1, binding.InitializerRuns);
    }

    [Fact]
    public void FailingInitializer_IsSurfacedNotSwallowed()
    {
        var binding = UnrunBindingModule.Define(nameof(FailingInitializer_IsSurfacedNotSwallowed),
            _ => throw new InvalidOperationException("contract refused"));

        // Metadata reports it as the cause, which GetTypeMetadataOrThrow attaches.
        Assert.False(TypeMetadata.TryGetTypeMetadata(binding.EnumType, out _, out var failure));
        var initFailure = Assert.IsType<TypeInitializationException>(failure);
        Assert.Equal("contract refused", initFailure.InnerException?.Message);

        // The other registries let it escape rather than answer as if the binding had loaded.
        Assert.Throws<TypeInitializationException>(() => SimpleEnumCaseCodecs.TryGet(binding.EnumType, out _));
        Assert.Throws<TypeInitializationException>(() =>
            ConformanceSymbolRegistry.TryResolve(binding.EnumType, typeof(ISwiftHashable), out _));
    }

    private sealed class NeverCalledCodec : ISimpleEnumCaseCodec
    {
        public long Load(IntPtr source) => throw new NotSupportedException();

        public bool Store(long value, IntPtr destination) => throw new NotSupportedException();

        public bool LoadOptional(IntPtr source, out long value) => throw new NotSupportedException();

        public bool StoreOptional(bool hasValue, long value, IntPtr destination) => throw new NotSupportedException();
    }
}

/// <summary>
/// A generic Swift container whose type argument's metadata is missing on first use must not keep
/// failing once that metadata is registered: the failure is not kept for the life of the process
/// (and a type initializer that throws would also leave the type unusable, a second touch of which
/// asserts inside Mono).
/// </summary>
public class LateRegisteredMetadataTests
{
    private enum LateArrayKind : int { First = 0, Second = 1 }

    private enum LateOptionalKind : int { First = 0, Second = 1 }

    private enum LateResultKind : int { First = 0, Second = 1 }

    [Fact]
    public void SwiftArray_ResolvesElementMetadataRegisteredAfterAFailedUse()
    {
        Assert.ThrowsAny<Exception>(() =>
        {
            using var missing = new SwiftArray<LateArrayKind>();
            missing.Append(LateArrayKind.Second);
        });

        TypeMetadata.RegisterMetadata(typeof(LateArrayKind), TypeMetadata.GetTypeMetadataOrThrow<int>());

        using var array = new SwiftArray<LateArrayKind>();
        array.Append(LateArrayKind.Second);
        Assert.Equal(LateArrayKind.Second, array[0]);
    }

    [Fact]
    public void SwiftOptional_ResolvesMetadataRegisteredAfterAFailedUse()
    {
        var first = Assert.ThrowsAny<Exception>(() => SwiftOptional<LateOptionalKind>.NewSome(LateOptionalKind.Second).Dispose());
        Assert.IsNotType<TypeInitializationException>(first);

        TypeMetadata.RegisterMetadata(typeof(LateOptionalKind), TypeMetadata.GetTypeMetadataOrThrow<int>());

        using var optional = SwiftOptional<LateOptionalKind>.NewSome(LateOptionalKind.Second);
        Assert.Equal(LateOptionalKind.Second, optional.Some);
    }

    [Fact]
    public unsafe void SwiftResult_ResolvesMetadataRegisteredAfterAFailedUse()
    {
        // Zeroed memory is Result<Int32-layout enum, any Error>.success of the first case: tag 0,
        // payload 0, nothing to retain.
        var source = (IntPtr)NativeMemory.AllocZeroed(64);
        try
        {
            Assert.ThrowsAny<Exception>(() =>
                ((IDisposable)SwiftObjectHelper<SwiftResult<LateResultKind, ExistentialContainer1>>.NewFromPayload(source)).Dispose());

            TypeMetadata.RegisterMetadata(typeof(LateResultKind), TypeMetadata.GetTypeMetadataOrThrow<int>());

            using var result = (SwiftResult<LateResultKind, ExistentialContainer1>)
                SwiftObjectHelper<SwiftResult<LateResultKind, ExistentialContainer1>>.NewFromPayload(source);
            Assert.True(result.IsSuccess);
            Assert.Equal(LateResultKind.First, result.Success);
        }
        finally
        {
            NativeMemory.Free((void*)source);
        }
    }
}

/// <summary>
/// Builds and loads an assembly shaped like a generated binding: one public C# enum and a module
/// initializer (<c>&lt;Module&gt;..cctor</c>) that registers it. Loading the assembly and using the enum
/// runs no code in it, so the initializer runs only when something asks the runtime to run it.
/// </summary>
public sealed class UnrunBindingModule
{
    private static readonly ConcurrentDictionary<string, UnrunBindingModule> s_modules = new();

    private readonly Action<Type>? _registrations;
    private int _runs;

    private UnrunBindingModule(Action<Type>? registrations) => _registrations = registrations;

    /// <summary>The binding's enum.</summary>
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)]
    public Type EnumType { get; private set; } = null!;

    /// <summary>How many times the module initializer has run.</summary>
    public int InitializerRuns => Volatile.Read(ref _runs);

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Host-only test helper; the test host is CoreCLR with dynamic code.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Host-only test helper; nothing is trimmed.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Host-only test helper; nothing is trimmed.")]
    public static UnrunBindingModule Define(string name, Action<Type>? registrations = null)
    {
        var result = new UnrunBindingModule(registrations);
        if (!s_modules.TryAdd(name, result))
            throw new InvalidOperationException($"{name} is already defined.");

        var assemblyName = new AssemblyName($"UnrunBinding_{name}_{Guid.NewGuid():N}");
        var builder = new PersistedAssemblyBuilder(assemblyName, typeof(object).Assembly);
        var module = builder.DefineDynamicModule(assemblyName.Name!);
        var enumBuilder = module.DefineEnum($"UnrunBinding.{name}", TypeAttributes.Public, typeof(int));
        enumBuilder.DefineLiteral("First", 0);
        enumBuilder.DefineLiteral("Second", 1);
        enumBuilder.CreateType();

        var initializer = module.DefineGlobalMethod(".cctor",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            typeof(void), Type.EmptyTypes);
        var il = initializer.GetILGenerator();
        il.Emit(OpCodes.Ldstr, name);
        il.Emit(OpCodes.Call, typeof(UnrunBindingModule).GetMethod(nameof(RunInitializer))!);
        il.Emit(OpCodes.Ret);
        module.CreateGlobalFunctions();

        using var image = new MemoryStream();
        builder.Save(image);
        image.Position = 0;
        var loaded = System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromStream(image);
        result.EnumType = loaded.GetType($"UnrunBinding.{name}", throwOnError: true)!;
        return result;
    }

    /// <summary>Closes <paramref name="definition"/> over <paramref name="argument"/>.</summary>
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Host-only test helper; the test host is CoreCLR with dynamic code.")]
    [UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "Host-only test helper; nothing is trimmed.")]
    [UnconditionalSuppressMessage("Trimming", "IL2068", Justification = "Host-only test helper; nothing is trimmed.")]
    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)]
    public static Type Close(Type definition, Type argument) => definition.MakeGenericType(argument);

    /// <summary>The module initializer's body, called from the emitted <c>&lt;Module&gt;..cctor</c>.</summary>
    public static void RunInitializer(string name)
    {
        var module = s_modules[name];
        Interlocked.Increment(ref module._runs);
        module._registrations?.Invoke(module.EnumType);
    }
}
