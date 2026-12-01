// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Reflection;

#nullable enable

namespace Swift.Runtime;

/// <summary>
/// Tells a generated protocol proxy which of a protocol's Swift-defaulted requirements a C#
/// implementation actually implements, as opposed to inheriting the interface's default body.
/// </summary>
/// <remarks>
/// <para>A Swift protocol requirement with a protocol-extension default is emitted on the C# interface
/// as a default interface member. That body cannot run Swift's default, so the Swift witness asks
/// this type, through the proxy, before calling C#: when the implementation leaves the member to the
/// interface, Swift runs its own default (or, for a void member whose default cannot be reached,
/// returns), and when no Swift path exists the proxy refuses the implementation before it reaches
/// Swift.</para>
/// <para>Each probe binds a delegate to the member through the interface, which resolves virtually
/// to whatever the implementation's type supplies. The member is implemented unless that target is
/// the default body declared on the interface (or one it extends) in the binding's own assembly. On NativeAOT a delegate
/// whose target has no reflection metadata throws from <see cref="Delegate.Method"/>; the interface's
/// default body always has metadata (the probe names it), so that exception means the target is the
/// implementation's own member. Any other failure is read as "implemented", which keeps the previous
/// behaviour of calling C#.</para>
/// <para>The answer is computed once per implementation type and cached.</para>
/// </remarks>
/// <typeparam name="TInterface">The generated interface of the protocol.</typeparam>
public sealed class DefaultedRequirementProbes<TInterface> where TInterface : class
{
    private readonly Func<TInterface, Delegate?>?[] _probes;
    private readonly ConcurrentDictionary<Type, bool[]> _implementedByType = new();

    /// <summary>
    /// Creates the probe set. Entry <c>i</c> binds defaulted requirement ordinal <c>i</c>; a null entry
    /// is a requirement the interface does not declare, which no implementation can implement.
    /// </summary>
    public DefaultedRequirementProbes(Func<TInterface, Delegate?>?[] probes)
    {
        _probes = probes ?? throw new ArgumentNullException(nameof(probes));
    }

    /// <summary>
    /// True when <paramref name="implementation"/>'s type implements defaulted requirement
    /// <paramref name="ordinal"/>; false when it inherits the interface's default body or the
    /// interface does not declare the member. An ordinal outside the probe set reads as implemented.
    /// </summary>
    public bool IsImplemented(TInterface implementation, int ordinal)
    {
        if (implementation is null)
            throw new ArgumentNullException(nameof(implementation));
        if ((uint)ordinal >= (uint)_probes.Length)
            return true;
        var implemented = _implementedByType.GetOrAdd(
            implementation.GetType(),
            static (_, state) => Compute(state.Implementation, state.Probes),
            (Implementation: implementation, Probes: _probes));
        return implemented[ordinal];
    }

    /// <summary>
    /// Throws <see cref="NotSupportedException"/> when the interface declares defaulted requirement
    /// <paramref name="ordinal"/> and <paramref name="implementation"/> leaves it to the interface's
    /// default body. Used for requirements whose Swift default no Swift path can run for a C#
    /// implementation: refusing the implementation before Swift holds it is the only outcome that
    /// cannot end in a failed callback.
    /// </summary>
    public void ThrowIfNotImplemented(TInterface implementation, int ordinal, string memberName)
    {
        if ((uint)ordinal >= (uint)_probes.Length || _probes[ordinal] is null)
            return;
        if (IsImplemented(implementation, ordinal))
            return;
        throw new NotSupportedException(
            $"{implementation.GetType().FullName} does not implement {typeof(TInterface).Name}.{memberName}, " +
            "which Swift gives a protocol-extension default that cannot run for a C# implementation. " +
            "Implement the member to pass this object to Swift.");
    }

    /// <summary>
    /// Throws <see cref="NotSupportedException"/> when <paramref name="implementation"/> leaves any
    /// declared defaulted requirement to the interface's default body. Entry <c>i</c> of
    /// <paramref name="memberNames"/> names ordinal <c>i</c> for the message.
    /// </summary>
    public void ThrowIfAnyNotImplemented(TInterface implementation, string?[] memberNames)
    {
        ArgumentNullException.ThrowIfNull(memberNames);
        for (int ordinal = 0; ordinal < _probes.Length; ordinal++)
        {
            if (_probes[ordinal] is null || IsImplemented(implementation, ordinal))
                continue;
            var name = ordinal < memberNames.Length ? memberNames[ordinal] : null;
            throw new NotSupportedException(
                $"{implementation.GetType().FullName} does not implement {typeof(TInterface).Name}.{name ?? ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture)}, " +
                "which Swift gives a protocol-extension default. A protocol of another module that inherits " +
                $"{typeof(TInterface).Name} cannot run that default for a C# implementation. " +
                "Implement the member to pass this object to Swift.");
        }
    }

    private static bool[] Compute(TInterface implementation, Func<TInterface, Delegate?>?[] probes)
    {
        var result = new bool[probes.Length];
        for (int i = 0; i < probes.Length; i++)
        {
            var probe = probes[i];
            if (probe is null)
                continue;
            Delegate? bound;
            try
            {
                bound = probe(implementation);
            }
            catch (Exception)
            {
                result[i] = true;
                continue;
            }
            result[i] = bound is null || IsImplementationMember(bound);
        }
        return result;
    }

    private static bool IsImplementationMember(Delegate bound)
    {
        MethodInfo method;
        try
        {
            method = bound.Method;
        }
        catch (NotSupportedException)
        {
            // NativeAOT: no reflection metadata for the target, so it is not the interface's
            // default body (see the type remarks).
            return true;
        }
        var declaring = method.DeclaringType;
        if (declaring is null)
            return true;
        // The generated default body sits on the interface itself (or an interface it extends). A
        // default on an interface that extends it is an implementation, even in the same assembly
        // (an SDK-direct app compiles its own interfaces into the binding's assembly).
        return !(declaring.IsInterface
            && declaring.Assembly == typeof(TInterface).Assembly
            && declaring.IsAssignableFrom(typeof(TInterface)));
    }
}
