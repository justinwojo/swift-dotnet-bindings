// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using Swift.Runtime;
using Swift.Runtime.InteropServices;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// The class-to-wrapper map that lets a class-typed return arrive as the instance's most-derived
/// bound wrapper, and the managed-peer table that hands a C# subclass instance back as itself.
/// The map is keyed by class object and walked with the Objective-C runtime, so Objective-C class
/// clusters stand in for a Swift hierarchy here: a Swift class's metadata is its class object on
/// Apple platforms, which is exactly what the map stores. The wrapper types are plain C# stand-ins;
/// only their inheritance matters to the lookup.
/// </summary>
public class SwiftClassRegistryTests
{
    private class FakeArray { }
    private class FakeMutableArray : FakeArray { }
    private class FakeHiddenArray : FakeMutableArray { }
    private class FakeUnrelated { }

    private const string LibObjC = "/usr/lib/libobjc.A.dylib";

    [DllImport(LibObjC)] private static extern IntPtr objc_getClass(string name);
    [DllImport(LibObjC)] private static extern IntPtr objc_allocateClassPair(IntPtr superclass, string name, nuint extraBytes);
    [DllImport(LibObjC)] private static extern void objc_registerClassPair(IntPtr cls);
    [DllImport(LibObjC)] private static extern IntPtr class_createInstance(IntPtr cls, nuint extraBytes);
    [DllImport(LibObjC)] private static extern IntPtr object_dispose(IntPtr obj);

    // One hidden subclass per process: an Objective-C class pair cannot be registered twice.
    private static readonly Lazy<IntPtr> HiddenArrayClass = new(() =>
    {
        var name = "SBRegistryTestsHiddenArray";
        var existing = objc_getClass(name);
        if (existing != IntPtr.Zero)
            return existing;
        var cls = objc_allocateClassPair(objc_getClass("NSMutableArray"), name, 0);
        objc_registerClassPair(cls);
        return cls;
    });

    private static readonly object RegistrationLock = new();
    private static bool _registered;

    private static void EnsureBaseRegistrations()
    {
        lock (RegistrationLock)
        {
            if (_registered)
                return;
            // Through an Objective-C class wrapper (the metadata a binding gets for an Objective-C
            // class) and through a raw class object (what a Swift class accessor returns).
            SwiftClassRegistry.Register(typeof(FakeArray), ObjCInterop.GetTypeMetadata("NSArray"));
            SwiftClassRegistry.Register(typeof(FakeMutableArray), TypeMetadata.FromHandle(objc_getClass("NSMutableArray")));
            _registered = true;
        }
    }

    private static T WithInstanceOf<T>(IntPtr cls, Func<IntPtr, T> body)
    {
        var instance = class_createInstance(cls, 0);
        Assert.NotEqual(IntPtr.Zero, instance);
        try
        {
            return body(instance);
        }
        finally
        {
            object_dispose(instance);
        }
    }

    [Fact]
    public void BaseTypedInstanceResolvesToItsMostDerivedRegisteredWrapper()
    {
        EnsureBaseRegistrations();
        var resolved = WithInstanceOf(objc_getClass("NSMutableArray"),
            instance => SwiftClassRegistry.ResolveMoreDerived(instance, typeof(FakeArray)));
        Assert.Equal(typeof(FakeMutableArray), resolved);
    }

    [Fact]
    public void InstanceOfTheDeclaredClassResolvesToNothing()
    {
        EnsureBaseRegistrations();
        // Declared type equals the instance's own bound class: nothing more derived, so the caller
        // constructs the declared type.
        Assert.Null(WithInstanceOf(objc_getClass("NSMutableArray"),
            instance => SwiftClassRegistry.ResolveMoreDerived(instance, typeof(FakeMutableArray))));
        Assert.Null(WithInstanceOf(objc_getClass("NSArray"),
            instance => SwiftClassRegistry.ResolveMoreDerived(instance, typeof(FakeArray))));
    }

    [Fact]
    public void DeclaredTypeWithoutRegisteredDescendantSkipsTheLookup()
    {
        EnsureBaseRegistrations();
        Assert.Null(WithInstanceOf(objc_getClass("NSMutableArray"),
            instance => SwiftClassRegistry.ResolveMoreDerived(instance, typeof(FakeUnrelated))));
        Assert.Null(SwiftClassRegistry.ResolveMoreDerived(IntPtr.Zero, typeof(FakeArray)));
    }

    [Fact]
    public void UnregisteredSubclassResolvesToNearestRegisteredAncestorUntilItIsRegistered()
    {
        EnsureBaseRegistrations();
        var hidden = HiddenArrayClass.Value;

        lock (RegistrationLock)
        {
            // A subclass the binding never saw arrives as its nearest bound ancestor, and that answer
            // is cached for the dynamic class.
            Assert.Equal(typeof(FakeMutableArray), WithInstanceOf(hidden,
                instance => SwiftClassRegistry.ResolveMoreDerived(instance, typeof(FakeArray))));

            // A later registration (another binding's module initializer) must not be shadowed by
            // the cached answer.
            Assert.True(SwiftClassRegistry.Register(typeof(FakeHiddenArray), TypeMetadata.FromHandle(hidden)));
            Assert.Equal(typeof(FakeHiddenArray), WithInstanceOf(hidden,
                instance => SwiftClassRegistry.ResolveMoreDerived(instance, typeof(FakeArray))));
            Assert.Equal(typeof(FakeHiddenArray), WithInstanceOf(hidden,
                instance => SwiftClassRegistry.ResolveMoreDerived(instance, typeof(FakeMutableArray))));
        }
    }

    [Fact]
    public void FirstRegistrationOfAClassWins()
    {
        EnsureBaseRegistrations();
        Assert.False(SwiftClassRegistry.Register(typeof(FakeUnrelated), TypeMetadata.FromHandle(objc_getClass("NSMutableArray"))));
        Assert.Equal(typeof(FakeMutableArray), WithInstanceOf(objc_getClass("NSMutableArray"),
            instance => SwiftClassRegistry.ResolveMoreDerived(instance, typeof(FakeArray))));
    }

    [Fact]
    public void NonClassMetadataIsNotRegistered()
    {
        Assert.False(SwiftClassRegistry.Register(typeof(FakeUnrelated), TypeMetadata.Zero));
    }

    [Fact]
    public void RegisterSwiftClass_RefusesATypeWithoutAFactory()
    {
        // The module initializer registers the factory first; a type whose factory registration
        // failed must stay unmapped rather than resolve to a wrapper nobody can construct.
        Assert.False(SwiftMarshal.RegisterSwiftClass(typeof(FakeUnrelated)));
    }

    // --- Managed peers ---

    private sealed class FakeHandle : SafeHandle
    {
        public FakeHandle(IntPtr value) : base(IntPtr.Zero, ownsHandle: true) => SetHandle(value);
        public override bool IsInvalid => handle == IntPtr.Zero;
        protected override bool ReleaseHandle() => true;
    }

    private class FakeWrapper { }
    private sealed class FakeManagedSubclass : FakeWrapper { }

    private static IntPtr UniqueAddress() => (IntPtr)(0x7f00_0000_0000 + Random.Shared.NextInt64(1, 1L << 30) * 16);

    [Fact]
    public void ManagedSubclassPeerIsReturnedWhileItsHandleIsOpen()
    {
        var address = UniqueAddress();
        var peer = new FakeManagedSubclass();
        using var handle = new FakeHandle(address);

        SwiftMarshal.TrackManagedSubclassPeer(peer, typeof(FakeWrapper), handle);

        Assert.True(SwiftManagedPeerTable.TryGet(address, out var found));
        Assert.Same(peer, found);
    }

    [Fact]
    public void DisposedManagedSubclassPeerIsNotReturned()
    {
        var address = UniqueAddress();
        var peer = new FakeManagedSubclass();
        var handle = new FakeHandle(address);
        SwiftMarshal.TrackManagedSubclassPeer(peer, typeof(FakeWrapper), handle);

        handle.Dispose();

        // The address may now name a different Swift object; the closed peer must not answer for it.
        Assert.False(SwiftManagedPeerTable.TryGet(address, out var found));
        Assert.Null(found);
        GC.KeepAlive(peer);
    }

    [Fact]
    public void InstanceOfTheGeneratedTypeItselfIsNotTracked()
    {
        var address = UniqueAddress();
        var instance = new FakeWrapper();
        using var handle = new FakeHandle(address);

        SwiftMarshal.TrackManagedSubclassPeer(instance, typeof(FakeWrapper), handle);

        Assert.False(SwiftManagedPeerTable.TryGet(address, out _));
    }
}
