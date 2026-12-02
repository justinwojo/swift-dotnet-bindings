// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Swift.Runtime.InteropServices;

namespace Swift.Runtime;

/// <summary>
/// Maps a Swift class object to the generated C# wrapper type that binds it, so a class-typed return
/// or callback argument can be wrapped as the instance's most-derived bound type instead of the
/// declared one. A <c>Base</c>-typed member that hands back a <c>Derived</c> instance then arrives as
/// the <c>Derived</c> wrapper, and <c>is Derived</c> holds.
/// <para>
/// <b>Population.</b> Each binding's module initializer registers every non-generic class it emits
/// (<see cref="SwiftMarshal.RegisterSwiftClass"/>), after that type's factory and metadata
/// registrations. The registration resolves the class's metadata once, there, so a lookup never
/// calls a metadata accessor. A binding generated before this registry existed registers nothing,
/// and its classes keep the declared-type behaviour.
/// </para>
/// <para>
/// <b>Lookup.</b> The instance's class comes from <c>object_getClass</c> (so a non-pointer isa or a
/// runtime-created subclass such as a key-value-observing one reads correctly), then the walk follows
/// <c>class_getSuperclass</c>. On Apple platforms a Swift class's metadata address is its Objective-C
/// class object, so one map serves pure-Swift and <c>NSObject</c>-rooted classes alike. The first
/// registered wrapper on the chain that is assignable to the declared type wins; a subclass the
/// binding never saw resolves to its nearest bound ancestor. Results are cached per dynamic class.
/// </para>
/// <para>
/// <b>Trimming.</b> The registry holds <see cref="Type"/> objects, and construction goes through the
/// concrete factory delegate <see cref="SwiftMarshal.RegisterSwiftObjectFactory{T}"/> registered for
/// the same type. Both are referenced from the module initializer, which NativeAOT always roots, so
/// the wrapper types and their constructors survive trimming without an app-side descriptor.
/// <see cref="Type.IsAssignableFrom"/> and <see cref="Type.BaseType"/> read the type's own runtime
/// type data and need no reflection metadata.
/// </para>
/// </summary>
internal static class SwiftClassRegistry
{
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";

    // An inheritance chain longer than this is not a real class hierarchy; stop rather than spin.
    private const int MaxChainDepth = 256;

    private static readonly ConcurrentDictionary<IntPtr, Type> _wrapperByClass = new();

    // Wrapper types with at least one registered C# descendant. A declared type absent here cannot
    // resolve to anything more derived, so the common leaf-class return skips the native walk.
    private static readonly ConcurrentDictionary<Type, byte> _hasRegisteredDescendant = new();

    // Dynamic class → registered wrappers on its superclass chain, most-derived first. Stamped with
    // the registration version it was computed under, so a later registration (another binding's
    // module initializer) is never shadowed by a stale entry.
    private static readonly ConcurrentDictionary<IntPtr, (int Version, Type[] Chain)> _chainCache = new();

    private static int _version;

    /// <summary>
    /// Registers <paramref name="wrapperType"/> as the binding of the Swift class whose metadata is
    /// <paramref name="metadata"/>. Returns false when the metadata is not a class's.
    /// </summary>
    internal static bool Register(Type wrapperType, TypeMetadata metadata)
    {
        if (!metadata.IsValid)
            return false;

        IntPtr classObject = ClassObjectOf(metadata);
        if (classObject == IntPtr.Zero)
            return false;

        // First registration wins, matching the factory dispatchers: a class bound twice (two load
        // contexts) keeps the wrapper its first binding registered.
        if (!_wrapperByClass.TryAdd(classObject, wrapperType))
            return false;

        for (var ancestor = wrapperType.BaseType; ancestor != null && ancestor != typeof(object); ancestor = ancestor.BaseType)
            _hasRegisteredDescendant.TryAdd(ancestor, 0);

        Interlocked.Increment(ref _version);
        return true;
    }

    /// <summary>
    /// Builds the most-derived registered wrapper of <paramref name="instance"/> that is a strict
    /// subtype of <typeparamref name="T"/>, adopting the <c>+1</c> that <paramref name="instance"/>
    /// carries. Returns false, without touching the reference, when there is none: the instance's
    /// class is the declared one, no bound class sits between them, or no factory is registered.
    /// </summary>
    internal static bool TryCreateMoreDerived<T>(IntPtr instance, out T? result) where T : class
    {
        result = null;
        var declared = typeof(T);
        var target = ResolveMoreDerived(instance, declared);
        if (target is null)
            return false;

        // The factory is the derived type's own NewFromPayload, which adopts the +1. Its result is
        // an instance of the derived wrapper (or that wrapper's existing peer), so it is a T.
        var created = NewFromPayloadDispatcher.TryCreate(target, instance);
        if (created is null)
            return false;
        result = (T)created;
        return true;
    }

    /// <summary>
    /// The most-derived registered wrapper on <paramref name="instance"/>'s class chain that is a
    /// strict subtype of <paramref name="declared"/>, or null.
    /// </summary>
    internal static Type? ResolveMoreDerived(IntPtr instance, Type declared)
    {
        if (instance == IntPtr.Zero || !_hasRegisteredDescendant.ContainsKey(declared))
            return null;

        var dynamicClass = object_getClass(instance);
        if (dynamicClass == IntPtr.Zero)
            return null;

        foreach (var candidate in ChainOf(dynamicClass))
        {
            if (candidate == declared)
                return null; // reached the declared class: everything further up is an ancestor
            if (declared.IsAssignableFrom(candidate))
                return candidate;
        }
        return null;
    }

    /// <summary>
    /// Wraps a <b>borrowed</b> class instance reference (one held by a container the caller still
    /// owns) as the instance's most-derived registered wrapper, which takes its own <c>+1</c>. A C#
    /// subclass instance comes back as its tracked managed peer. Returns false, leaving the
    /// reference's count unchanged, when no bound class sits on the instance's class chain.
    /// </summary>
    internal static bool TryWrapBorrowedInstance(IntPtr instance, out object? wrapper)
    {
        wrapper = null;
        if (instance == IntPtr.Zero)
            return false;
        if (SwiftManagedPeerTable.TryGet(instance, out var peer) && peer is not null)
        {
            wrapper = peer;
            return true;
        }

        var dynamicClass = object_getClass(instance);
        if (dynamicClass == IntPtr.Zero)
            return false;

        foreach (var candidate in ChainOf(dynamicClass))
        {
            if (!NewFromPayloadDispatcher.Contains(candidate))
                continue;
            // The factory adopts a +1, and the caller's reference stays the caller's.
            Arc.UnknownObjectRetain(instance);
            var created = NewFromPayloadDispatcher.TryCreate(candidate, instance);
            if (created is not null)
            {
                wrapper = created;
                return true;
            }
            Arc.UnknownObjectRelease(instance);
        }
        return false;
    }

    private static Type[] ChainOf(IntPtr dynamicClass)
    {
        int version = Volatile.Read(ref _version);
        if (_chainCache.TryGetValue(dynamicClass, out var cached) && cached.Version == version)
            return cached.Chain;

        var chain = new List<Type>();
        var cls = dynamicClass;
        for (int depth = 0; cls != IntPtr.Zero && depth < MaxChainDepth; depth++)
        {
            if (_wrapperByClass.TryGetValue(cls, out var wrapper))
                chain.Add(wrapper);
            cls = class_getSuperclass(cls);
        }

        var result = chain.ToArray();
        _chainCache[dynamicClass] = (version, result);
        return result;
    }

    /// <summary>
    /// The Objective-C class object a class metadata record stands for: the record itself for a Swift
    /// class (its metadata address point is the class object), or the wrapped class for an
    /// Objective-C class wrapper. Zero for any other kind.
    /// </summary>
    private static unsafe IntPtr ClassObjectOf(TypeMetadata metadata)
    {
        switch (metadata.Kind)
        {
            case TypeMetadataKind.Class:
                return metadata.Handle;
            case TypeMetadataKind.ObjCClassWrapper:
                // ObjCClassWrapperMetadata { Kind; const ClassMetadata *Class; }
                return *(IntPtr*)(metadata.Handle + IntPtr.Size);
            default:
                return IntPtr.Zero;
        }
    }

    [DllImport(LibObjC)]
    private static extern IntPtr object_getClass(IntPtr obj);

    [DllImport(LibObjC)]
    private static extern IntPtr class_getSuperclass(IntPtr cls);
}

/// <summary>
/// The managed objects whose identity a Swift class instance must keep: instances of a C# subclass
/// of a generated wrapper. Such an object carries state and type the Swift side cannot see, so when
/// Swift hands its instance back the caller must receive that same object, not a fresh wrapper of
/// the bound class. Generated wrappers register here from their public constructors only when the
/// object being constructed is of a type other than the wrapper itself.
/// <para>
/// Entries are weak: the table never keeps a managed subclass alive. An entry whose object was
/// collected or disposed is ignored and pruned, so a later Swift object at a reused address is
/// never mistaken for it. A generated-type instance is not tracked, so its returns keep producing a
/// new wrapper per crossing as before.
/// </para>
/// </summary>
internal static class SwiftManagedPeerTable
{
    // The peer and the handle it owns, both weak. The peer's own field keeps the handle alive as long
    // as the peer is; holding the handle strongly here would keep its finalizer from ever releasing.
    private sealed class Entry
    {
        internal readonly WeakReference<object> Peer;
        internal readonly WeakReference<SafeHandle> Handle;

        internal Entry(object peer, SafeHandle handle)
        {
            Peer = new WeakReference<object>(peer);
            Handle = new WeakReference<SafeHandle>(handle);
        }
    }

    private static readonly ConcurrentDictionary<IntPtr, Entry> _peers = new();
    private static int _pruneThreshold = 64;

    internal static void Track(object peer, SafeHandle handle)
    {
        if (handle.IsInvalid || handle.IsClosed)
            return;
        _peers[handle.DangerousGetHandle()] = new Entry(peer, handle);
        if (_peers.Count >= Volatile.Read(ref _pruneThreshold))
            Prune();
    }

    /// <summary>
    /// The live, undisposed managed peer tracked for <paramref name="instance"/>, if any.
    /// </summary>
    internal static bool TryGet(IntPtr instance, out object? peer)
    {
        peer = null;
        if (instance == IntPtr.Zero)
            return false;
        if (!_peers.TryGetValue(instance, out var entry))
            return false;
        if (TryGetLive(entry, instance, out var target))
        {
            peer = target;
            return true;
        }
        // Collected or disposed: the address no longer names this peer's object.
        _peers.TryRemove(new KeyValuePair<IntPtr, Entry>(instance, entry));
        return false;
    }

    private static bool TryGetLive(Entry entry, IntPtr instance, out object? peer)
    {
        peer = null;
        if (!entry.Peer.TryGetTarget(out var target) || !entry.Handle.TryGetTarget(out var handle))
            return false;
        // A disposed peer whose handle a call in progress still holds open is no longer the binding.
        if (handle.IsClosed || handle is ISwiftClassHandle { IsDisposeRequested: true }
            || handle.DangerousGetHandle() != instance)
            return false;
        peer = target;
        return true;
    }

    private static void Prune()
    {
        foreach (var pair in _peers)
        {
            if (!TryGetLive(pair.Value, pair.Key, out _))
                _peers.TryRemove(pair);
        }
        Volatile.Write(ref _pruneThreshold, Math.Max(64, _peers.Count * 2));
    }
}
