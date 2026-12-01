// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

#nullable enable

namespace Swift.Runtime;

/// <summary>
/// Refuses, at wrap time, a C# implementation that leaves a Swift-defaulted requirement of a protocol
/// from another binding to that interface's default body.
/// </summary>
/// <remarks>
/// <para>A protocol that inherits a protocol of another module reaches the parent's requirements
/// through witnesses its own module's wrapper writes, and those witnesses cannot ask the parent's
/// binding whether the implementation implements a member: Swift calls C# for every one. A member the
/// implementation leaves to the parent interface's default body would then fail inside a Swift
/// callback. The parent's proxy registers a refusal here from its type initializer, and the child's
/// proxy runs it for the parent interface before it hands the implementation to Swift.</para>
/// <para>The child names only the parent interface, so a parent binding generated without this
/// registration still compiles against it; its implementations are then not checked.</para>
/// </remarks>
public static class InheritedDefaultsRefusal
{
    private static readonly ConcurrentDictionary<Type, Action<object>?> s_refusals = new();

    /// <summary>Registers the refusal of <typeparamref name="TInterface"/>'s proxy.</summary>
    public static void Register<TInterface>(Action<TInterface> refuse) where TInterface : class
    {
        ArgumentNullException.ThrowIfNull(refuse);
        s_refusals[typeof(TInterface)] = implementation => refuse((TInterface)implementation);
    }

    /// <summary>
    /// Runs <typeparamref name="TInterface"/>'s registered refusal on <paramref name="implementation"/>,
    /// first running the type initializer of the interface's proxy so it has registered.
    /// </summary>
    /// <exception cref="NotSupportedException">The implementation omits a defaulted requirement.</exception>
    public static void Refuse<TInterface>(TInterface implementation) where TInterface : class
    {
        ArgumentNullException.ThrowIfNull(implementation);
        if (!s_refusals.TryGetValue(typeof(TInterface), out var refuse))
        {
            // The proxy is registered by its module's initializer, and registers its refusal from
            // its own type initializer.
            RuntimeHelpers.RunModuleConstructor(typeof(TInterface).Module.ModuleHandle);
            if (SwiftProtocolRegistry.ProxyTypeOf(typeof(TInterface)) is { } proxyType)
                RuntimeHelpers.RunClassConstructor(proxyType.TypeHandle);
            // A proxy with no defaulted requirement registers nothing: remember that.
            refuse = s_refusals.GetOrAdd(typeof(TInterface), (Action<object>?)null);
        }
        refuse?.Invoke(implementation);
    }
}
