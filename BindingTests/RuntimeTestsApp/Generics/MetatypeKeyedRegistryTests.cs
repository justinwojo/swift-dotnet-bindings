// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// <c>T.Type</c> parameters of a method-generic member. The C# signature drops the metatype
/// argument and passes the generic's own metadata in its place, so a Swift
/// <c>register(_: Service.Type, instance:)</c> / <c>resolve(_: Service.Type)</c> pair becomes
/// <c>Register&lt;TService&gt;(instance)</c> / <c>Resolve&lt;TService&gt;()</c>. The registry keys
/// its entries by <c>ObjectIdentifier(type)</c>, so a wrong or mismatched metadata pointer shows up
/// as a lookup miss, not a crash.
/// </summary>
public class MetatypeKeyedRegistryTests : TestBase
{
    public MetatypeKeyedRegistryTests(TestResults results) : base(results) { }

    public void TestRegisterResolve_KeyedByInstantiation()
    {
        using var registry = new MetatypeKeyedRegistry();
        AssertFalse(registry.IsRegistered<long>(), "nothing is registered yet");

        registry.Register<long>(41);
        registry.Register<string>("forty-one");
        registry.Register<NilCapablePoint>(new NilCapablePoint(4, 1));

        AssertEqual(3, registry.Count, "three distinct metatype keys");
        AssertEqual(41L, registry.Resolve<long>(), "Int entry resolves through its own metadata");
        AssertEqual("forty-one", registry.Resolve<string>(), "String entry resolves");
        AssertEqual(new NilCapablePoint(4, 1), registry.Resolve<NilCapablePoint>(), "struct entry resolves");

        // A different instantiation is a different key.
        AssertFalse(registry.IsRegistered<bool>(), "Bool was never registered");
        AssertFalse(registry.TryResolve<bool>(out _), "TryResolve<bool> reports a miss");
    }

    public void TestRegister_ReplacesSameKey()
    {
        using var registry = new MetatypeKeyedRegistry();
        registry.Register<long>(1);
        registry.Register<long>(2);
        AssertEqual(1, registry.Count, "re-registering the same metatype replaces the entry");
        AssertTrue(registry.TryResolve<long>(out var value), "TryResolve<long> hits");
        AssertEqual(2L, value, "the latest registration wins");
    }

    public void TestTryResolve_ZeroValueIsAHit()
    {
        // Resolve<long>() reads both "missing" and "registered 0" as 0; TryResolve tells them apart.
        using var registry = new MetatypeKeyedRegistry();
        AssertEqual(0L, registry.Resolve<long>(), "a miss reads as default through the lossy member");
        AssertFalse(registry.TryResolve<long>(out _), "a miss is a miss");
        registry.Register<long>(0);
        AssertTrue(registry.TryResolve<long>(out var zero), "a registered 0 is a hit");
        AssertEqual(0L, zero, "the 0 round-trips");
    }

    public void TestRemove()
    {
        using var registry = new MetatypeKeyedRegistry();
        registry.Register<string>("x");
        AssertTrue(registry.Remove<string>(), "Remove<string> removes the entry");
        AssertFalse(registry.Remove<string>(), "a second Remove<string> finds nothing");
        AssertEqual(0, registry.Count, "the registry is empty");
        AssertNull(registry.Resolve<string>(), "a removed reference entry resolves to null");
    }

    public void TestTypeName_NamesTheSwiftType()
    {
        using var registry = new MetatypeKeyedRegistry();
        AssertEqual("Int", registry.TypeName<nint>(), "nint passes Swift.Int metadata");
        AssertEqual("Int64", registry.TypeName<long>(), "long passes Swift.Int64 metadata");
        AssertEqual("Bool", registry.TypeName<bool>(), "bool passes Swift.Bool metadata");
        AssertEqual("String", registry.TypeName<string>(), "string passes Swift.String metadata");
        AssertEqual("NilCapablePoint", registry.TypeName<NilCapablePoint>(), "a bound struct passes its own metadata");
    }

    public void TestFreeFunction_MetatypeOnlyParameter()
    {
        AssertEqual((nint)8, Functions.MetatypeKeyedSize<long>(), "MemoryLayout<Int64>.size");
        AssertEqual((nint)1, Functions.MetatypeKeyedSize<bool>(), "MemoryLayout<Bool>.size");
        AssertEqual((nint)8, Functions.MetatypeKeyedSize<NilCapablePoint>(), "MemoryLayout<NilCapablePoint>.size");
    }
}
