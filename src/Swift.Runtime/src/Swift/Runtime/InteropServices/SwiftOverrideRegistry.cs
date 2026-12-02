// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

#nullable enable

namespace Swift.Runtime.InteropServices;

/// <summary>
/// Registration of the C# objects whose overrides of <c>open</c> Swift members Swift reaches.
/// Generated bindings call this; it is not meant for application code.
/// </summary>
/// <remarks>
/// <para>
/// A generated constructor that allocates the Swift bridge subclass registers the object under
/// construction and receives a registration id, which it hands to the Swift instance as the last
/// step of construction. Swift passes the id back on every call of an overridden member, and the
/// generated receiver turns it into the C# object with <see cref="TryAdmit"/> and, once the
/// override returns, ends the call with <see cref="EndCall"/>.
/// </para>
/// <para>
/// The registry holds an object weakly, so an object the application stops referencing is
/// collected as usual. Swift calling it after that is a lifetime error the registry reports by
/// terminating the process with a message naming the member and the remedy, rather than silently
/// running Swift's own implementation in place of the override. <see cref="SwiftOverrides.KeepAliveUntilDisposed"/>
/// holds the object strongly until it is disposed. Disposing the object revokes the registration
/// (see <see cref="SwiftClassHandle{T}.Dispose()"/>): Swift's calls then run Swift's implementation.
/// An override that is running when the object is disposed keeps its object's handle open until it
/// returns, so its own calls on the object, its base implementation included, still reach Swift.
/// </para>
/// <para>
/// Ids are never reused, so a stale id can never reach a different object. Admission is a lookup
/// in a concurrent map and a reference taken on the handle, and revocation a removal from the map,
/// so no lock is held while any user code runs: a <c>Dispose</c> from inside an override neither
/// deadlocks nor waits, and the Swift instance is released once the override returns.
/// </para>
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class SwiftOverrideRegistry
{
    private sealed class Entry
    {
        public Entry(object peer)
        {
            Weak = new WeakReference<object>(peer);
            TypeName = peer.GetType().FullName ?? peer.GetType().Name;
        }

        public readonly WeakReference<object> Weak;
        public readonly string TypeName;
        public object? Strong;
        public volatile bool Revoked;
    }

    private static readonly ConcurrentDictionary<long, Entry> s_entries = new();
    private static readonly ConditionalWeakTable<object, Entry> s_byPeer = new();
    // Keyed by the object, so the registry never keeps the handle (and through it the object) alive.
    private static readonly ConditionalWeakTable<object, ISwiftClassHandle> s_owners = new();
    private static long s_nextId;
    private static int s_pruneThreshold = 256;

    /// <summary>
    /// Test seam: when set, receives the lifetime-error message instead of the process being
    /// terminated, and the call then runs Swift's implementation.
    /// </summary>
    internal static Action<string>? CollectedPeerDiagnosticForTesting;

    /// <summary>
    /// Registers <paramref name="peer"/>, a C# object whose Swift instance dispatches overridden
    /// members back to it, and returns its registration id (never zero, never reused).
    /// <paramref name="owner"/> is the handle each admitted call holds open until it ends.
    /// </summary>
    internal static long Register(object peer, ISwiftClassHandle? owner = null)
    {
        ArgumentNullException.ThrowIfNull(peer);
        var id = Interlocked.Increment(ref s_nextId);
        var entry = new Entry(peer);
        if (owner is not null)
            s_owners.AddOrUpdate(peer, owner);
        s_entries[id] = entry;
        s_byPeer.AddOrUpdate(peer, entry);
        if (s_entries.Count > Volatile.Read(ref s_pruneThreshold))
            PruneCollected();
        return id;
    }

    /// <summary>
    /// The last step of a generated constructor that allocated a Swift bridge instance: registers
    /// <paramref name="peer"/>, ties the registration to <paramref name="handle"/> so that disposing
    /// the object ends it, and then activates the slots in <paramref name="mask"/> on the Swift
    /// instance. Until this call every slot runs Swift's implementation.
    /// </summary>
    /// <param name="peer">The C# object under construction.</param>
    /// <param name="handle">The handle that adopted the bridge instance.</param>
    /// <param name="mask">The slots <paramref name="peer"/>'s type overrides, one bit each.</param>
    /// <param name="activate">Stores the registration id and the mask on the Swift instance.</param>
    /// <param name="deactivate">Clears them again, when the object is disposed.</param>
    public static unsafe void Activate<TRoot>(object peer, SwiftClassHandle<TRoot> handle, ulong mask,
        delegate*<IntPtr, long, ulong, void> activate, delegate*<IntPtr, void> deactivate)
        where TRoot : ISwiftObject
    {
        ArgumentNullException.ThrowIfNull(peer);
        ArgumentNullException.ThrowIfNull(handle);
        handle.StartOverrideDispatch(peer, mask, activate, deactivate);
    }

    /// <summary>
    /// Resolves the C# object a Swift call of an overridden member is for. Returns true with the
    /// object when the registration is live, holding the object's handle open for the call: the
    /// caller then runs the override and ends the call with <see cref="EndCall"/>, whatever the
    /// override does. Returns false when the object was disposed, in which case the caller runs
    /// Swift's implementation. Terminates the process when the object was garbage-collected while
    /// Swift still dispatches to it.
    /// </summary>
    /// <param name="id">The registration id Swift passed.</param>
    /// <param name="self">The Swift instance, borrowed.</param>
    /// <param name="currentId">Reads the registration id the Swift instance carries now.</param>
    /// <param name="member">The Swift member being called, for the lifetime-error message.</param>
    /// <param name="peer">The registered object.</param>
    public static unsafe bool TryAdmit(long id, IntPtr self, delegate*<IntPtr, long> currentId, string member,
        [NotNullWhen(true)] out object? peer)
    {
        Interlocked.MemoryBarrier();
        if (s_entries.TryGetValue(id, out var entry))
        {
            var target = entry.Strong;
            if (target is not null || entry.Weak.TryGetTarget(out target))
            {
                // Disposed since the lookup, or while another call was running: Swift's implementation runs.
                if (s_owners.TryGetValue(target, out var owner) && !owner.TryEnterOverrideCall())
                {
                    peer = null;
                    return false;
                }
                peer = target;
                return true;
            }
            // Disposed, then collected while this call was on its way: Swift's implementation runs.
            if (!entry.Revoked)
                ReportCollected(member, entry.TypeName);
            peer = null;
            return false;
        }

        // No entry: either Dispose revoked it (the Swift instance no longer carries the id) or the
        // object was collected and its entry pruned (the instance still carries it).
        if (currentId(self) == id)
            ReportCollected(member, typeName: null);
        peer = null;
        return false;
    }

    /// <summary>
    /// Ends a call <see cref="TryAdmit"/> admitted, once the override returned, releasing the
    /// reference it held on the object's handle. When the object was disposed during the call and
    /// that was the last reference, the Swift instance is released now.
    /// </summary>
    /// <param name="peer">The object <see cref="TryAdmit"/> returned.</param>
    public static void EndCall(object peer)
    {
        if (s_owners.TryGetValue(peer, out var owner))
            owner.ExitOverrideCall();
    }

    /// <summary>Ends the registration: later calls from Swift run Swift's implementation.</summary>
    internal static void Revoke(long id)
    {
        // Marked before it is removed, so a call that already holds the entry sees the revocation.
        if (s_entries.TryGetValue(id, out var entry))
        {
            entry.Revoked = true;
            Volatile.Write(ref entry.Strong, null);
            s_entries.TryRemove(id, out _);
        }
    }

    internal static bool KeepAlive(object instance)
    {
        if (!s_byPeer.TryGetValue(instance, out var entry) || entry.Revoked)
            return false;
        Volatile.Write(ref entry.Strong, instance);
        // A Dispose that ran between the check and the write must not leave the object rooted.
        if (entry.Revoked)
            Volatile.Write(ref entry.Strong, null);
        return !entry.Revoked;
    }

    /// <summary>
    /// True when <paramref name="actual"/>, a C# subclass of the generated class
    /// <paramref name="allocating"/> whose constructor is running, overrides the bound member
    /// <paramref name="name"/>(<paramref name="parameterTypes"/>) declared on
    /// <paramref name="declaring"/>. Overrides the bindings themselves declare (on
    /// <paramref name="allocating"/> or its generated ancestors) do not count.
    /// </summary>
    public static bool IsOverridden(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] Type actual,
        Type allocating,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] Type declaring,
        string name,
        Type[] parameterTypes)
    {
        // Generic arity 0: a consumer's generic helper of the same name and parameters is not the slot.
        var slot = Exact(declaring.GetMethod(name, genericParameterCount: 0, BindingFlags.Public | BindingFlags.Instance, binder: null, parameterTypes, modifiers: null), parameterTypes)
            ?? throw new InvalidOperationException(
                $"The bound member {declaring.FullName}.{name} was not found; its override cannot be dispatched.");
        var baseDefinition = slot.GetBaseDefinition();
        // Each class from the actual type up, by its own declarations. Below the allocating class,
        // an override of the slot counts, even under a `new` member of the same signature. A
        // covariant-return override is a new slot that C# marks; it overrides the nearest
        // declaration above it, so it counts when that one does.
        var covariantBelow = false;
        var consumer = true;
        for (Type? type = actual; type is not null; type = type.BaseType)
        {
            if (type == allocating)
                consumer = false;
            if (!consumer && !covariantBelow)
                break;
            var declared = Exact(type.GetMethod(name, genericParameterCount: 0,
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                binder: null, parameterTypes, modifiers: null), parameterTypes);
            if (declared is null)
                continue;
            if (declared.GetBaseDefinition().Equals(baseDefinition))
                return true;
            var covariant = declared.IsVirtual
                && declared.IsDefined(typeof(System.Runtime.CompilerServices.PreserveBaseOverridesAttribute), inherit: false);
            // Anything else ends a covariant chain: a `new` slot is not the bound one.
            covariantBelow = covariant && (consumer || covariantBelow);
        }
        return false;
    }

    /// <summary>
    /// <paramref name="method"/> when its parameter types are exactly <paramref name="parameterTypes"/>:
    /// the default binder also accepts an overload a primitive argument widens to.
    /// </summary>
    private static MethodInfo? Exact(MethodInfo? method, Type[] parameterTypes)
    {
        if (method is null)
            return null;
        var parameters = method.GetParameters();
        if (parameters.Length != parameterTypes.Length)
            return null;
        for (var i = 0; i < parameters.Length; i++)
        {
            if (parameters[i].ParameterType != parameterTypes[i])
                return null;
        }
        return method;
    }

    private static void ReportCollected(string member, string? typeName)
    {
        var who = typeName is null ? "a C# subclass" : $"the C# subclass {typeName}";
        var message =
            $"Swift called {member}, which {who} overrides, after that C# object was garbage-collected " +
            "without being disposed. Keep a reference to the object for as long as Swift may call it, " +
            "or call Swift.Runtime.SwiftOverrides.KeepAliveUntilDisposed on it and dispose it when Swift is done with it.";
        var diagnostic = CollectedPeerDiagnosticForTesting;
        if (diagnostic is not null)
        {
            diagnostic(message);
            return;
        }
        Environment.FailFast(message);
    }

    private static void PruneCollected()
    {
        foreach (var pair in s_entries)
        {
            var entry = pair.Value;
            if (Volatile.Read(ref entry.Strong) is null && !entry.Weak.TryGetTarget(out _))
                s_entries.TryRemove(pair);
        }
        Volatile.Write(ref s_pruneThreshold, Math.Max(256, s_entries.Count * 2));
    }
}
