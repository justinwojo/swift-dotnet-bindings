// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Generic;

namespace BindingsGeneration;

/// <summary>
/// Stateless walk over a type-projection tree that collects the distinct proxy names at its existential
/// leaves that have no reverse carrier (the proxy class was suppressed, or it is emitted forward-only). A
/// collection-element consume site (a <c>[any P]</c> array/set/dict or an <c>(any P)?</c> optional
/// parameter/setter) degrades that leaf inside the <see cref="ExistentialProjection"/>, which has no handle
/// on the owning member decl. The handler that DOES own the decl (method/property/subscript/receiver) calls
/// this helper right after building the projection, then records one classified consume-degrade row per
/// distinct proxy — so the same per-member decline the scalar sites already record is no longer silent for
/// the collection surface. A bare degraded-existential <b>root</b> is collected too (not only nested
/// leaves): the reverse-dispatch receiver getter hands a scalar <c>any P</c> projection here and relies on
/// the root being reported.
///
/// The walk is keyed strictly on <see cref="ExistentialProjection.ConsumeDegradedProxyName"/>, never on
/// "is an existential": a live proxy, a well-known / <c>object</c> leaf, and an existential-union leaf all
/// yield null and contribute nothing, so this does not re-enter the ExistentialUnion inert-engine path. It
/// is purely additive — it emits no C# and does not touch the projection — so it cannot change generated
/// output.
/// </summary>
internal static class SuppressedProxyProjectionWalk
{
    /// <summary>
    /// Returns the distinct consume-degraded proxy names (order preserved) at the projection root and at
    /// every existential leaf reachable through the <see cref="ArrayProjection"/> / <see cref="SetProjection"/>
    /// / <see cref="DictionaryProjection"/> / <see cref="OptionalProjection"/> / <see cref="TupleProjection"/>
    /// sub-projection accessors, including nesting. A leaf counts when its proxy has no reverse carrier
    /// (<see cref="ExistentialProjection.ConsumeDegradedProxyName"/>): the class was suppressed, or it is
    /// emitted forward-only and keeps a wrap fallback whose C#-implementation constructor throws. Either
    /// way a C#-authored conformer cannot reach Swift. Empty when the tree carries no such leaf (a live
    /// proxy, an <c>object</c> / well-known leaf, a union, or a non-existential container); a bare
    /// degraded-existential root yields that one name.
    /// </summary>
    public static IReadOnlyList<string> CollectConsumeDegradedProxyNames(ITypeProjection? projection)
    {
        var names = new List<string>();
        Collect(projection, names);
        return names;
    }

    private static void Collect(ITypeProjection? projection, List<string> names)
    {
        switch (projection)
        {
            case null:
                return;
            case ExistentialProjection existential:
                if (existential.ConsumeDegradedProxyName is { } name && !names.Contains(name))
                    names.Add(name);
                return;
            case ArrayProjection array:
                Collect(array.ElementProjection, names);
                return;
            case SetProjection set:
                Collect(set.ElementProjection, names);
                return;
            case OptionalProjection optional:
                Collect(optional.InnerProjection, names);
                return;
            case DictionaryProjection dictionary:
                Collect(dictionary.KeyProjection, names);
                Collect(dictionary.ValueProjection, names);
                return;
            case TupleProjection tuple:
                foreach (var element in tuple.ElementProjections)
                    Collect(element, names);
                return;
            default:
                return;
        }
    }
}
