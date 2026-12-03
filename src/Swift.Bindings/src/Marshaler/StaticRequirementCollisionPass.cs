// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;

namespace BindingsGeneration;

/// <summary>
/// Pre-emission pass for <see cref="NameCollisionScheme.StaticRequirementPrefix"/>: a protocol that
/// declares a static and an instance property requirement under one Swift identifier
/// (<c>static var mode</c> beside <c>var mode</c>).
///
/// <para>Swift tells the two apart by staticness. A C# interface, and the proxy class that implements
/// it, has one member namespace, so spelling both under the natural name declares the member twice
/// (CS0102). Arbitrating by declaration order instead keeps one and drops the other, which is worse
/// than it looks: the interface and every emitter downstream of it (proxy, vtable fill, conformance
/// validator) then have to agree on which one survived, and when the static one wins, a protocol-typed
/// value loses the instance member it actually dispatches.</para>
///
/// <para>So the decision is made once, here, from the protocol's declarations alone: the instance
/// requirement keeps the natural name and the static requirement is stamped <c>Static{Name}</c>
/// (<see cref="PropertyDecl.StaticRequirementDisambiguatedName"/>), which every name-prediction site
/// reads through <see cref="NameProvider.GetPropertyBaseName(PropertyDecl)"/>. The rule is
/// structural — it does not consult the emission gates — so the name a static requirement ships
/// under cannot move when a later generator learns to bind its instance sibling's type.</para>
///
/// <para><b>Conforming types adopt it.</b> A conformer typically declares only the static side and
/// takes the instance side from a protocol-extension default. Left to its own naming it emits a
/// static <c>Mode</c>, and a static member under the name of an instance interface requirement cannot
/// implement it (CS0736), so the conformance would have to be withdrawn. A conformer's static property
/// that matches one of these requirements therefore takes the protocol's name: same module from this
/// run, a raw-ABI dependency from its live declarations (decided by this same process), a published
/// dependency from its rename ledger.</para>
///
/// <para>Runs at the end of <see cref="CaseOnlyCollisionPass.Precompute"/>, after the case-only arm
/// has settled every base name, and is idempotent: it derives each name from the case-settled name,
/// never from its own earlier stamp.</para>
/// </summary>
public static class StaticRequirementCollisionPass
{
    public static void Precompute(ModuleDecl moduleDecl, ITypeDatabase typeDatabase)
    {
        var decisions = new Dictionary<SwiftTypeName, IReadOnlyDictionary<string, string>>();

        // A dependency supplied as a raw ABI was decided by this same process on its own ModuleDecl;
        // read those decisions from its live decls, as the case-only arm does.
        foreach (var dependencyModule in typeDatabase.GetDependencyModuleDecls())
        {
            foreach (var dependencyProtocol in AllProtocols(dependencyModule))
            {
                var dependencyDecisions = CollectDecisions(dependencyProtocol);
                if (dependencyDecisions.Count > 0)
                    decisions[dependencyProtocol.SwiftTypeName] = dependencyDecisions;
            }
        }

        foreach (var protocolDecl in AllProtocols(moduleDecl))
        {
            DecideProtocol(protocolDecl);
            var protocolDecisions = CollectDecisions(protocolDecl);
            if (protocolDecisions.Count > 0)
                decisions[protocolDecl.SwiftTypeName] = protocolDecisions;
        }

        foreach (var typeDecl in moduleDecl.Types)
            AdoptRecursive(typeDecl, typeDatabase, decisions);
    }

    /// <summary>
    /// Stamps a published dependency's decisions onto its freshly parsed declarations — the
    /// protocols' own statics and every conformer's adopted static — from the rename ledger its
    /// generator wrote. Re-deciding here could only agree or name a member that was never emitted.
    /// </summary>
    public static void AdoptPublishedDecisions(ModuleDecl dependencyModule, ITypeDatabase typeDatabase)
    {
        foreach (var protocolDecl in dependencyModule.Protocols)
            AdoptPublishedRecursive(protocolDecl, typeDatabase);
        foreach (var typeDecl in dependencyModule.Types)
            AdoptPublishedRecursive(typeDecl, typeDatabase);
    }

    /// <summary>
    /// Every protocol the module declares: the top-level ones and those nested in a type
    /// (<c>Outer.Listener</c>), which bind to their own interface and proxy just the same.
    /// </summary>
    private static IEnumerable<ProtocolDecl> AllProtocols(ModuleDecl moduleDecl)
    {
        var seen = new HashSet<ProtocolDecl>(ReferenceEqualityComparer.Instance);
        foreach (var protocolDecl in moduleDecl.Protocols)
        {
            if (seen.Add(protocolDecl))
                yield return protocolDecl;
        }
        var pending = new Stack<TypeDecl>(moduleDecl.Types);
        while (pending.Count > 0)
        {
            var typeDecl = pending.Pop();
            if (typeDecl is ProtocolDecl nested && seen.Add(nested))
                yield return nested;
            foreach (var child in typeDecl.Types)
                pending.Push(child);
        }
    }

    /// <summary>
    /// The name a property has before this pass: the case-only decision, else the natural
    /// projection. Never this pass's own stamp, so a rerun reaches the same answer.
    /// </summary>
    private static string SettledBaseName(PropertyDecl property)
        => property.CaseDisambiguatedName ?? NameProvider.GetPropertyBaseName(property.Name);

    private static void DecideProtocol(ProtocolDecl protocolDecl)
    {
        if (protocolDecl.Properties.Count < 2)
            return;

        // Every requirement counts, @_spi ones included: whether one is emitted is an emission-gate
        // question, and the rule stays structural so a name never moves with a gate.
        var instanceNames = new HashSet<string>(StringComparer.Ordinal);
        var takenNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in protocolDecl.Properties)
        {
            var settled = SettledBaseName(property);
            takenNames.Add(settled);
            if (!property.IsStatic)
                instanceNames.Add(settled);
        }
        if (instanceNames.Count == 0)
            return;

        // Keyed by Swift name: the ABI can list one requirement more than once, and every copy has
        // to carry the same name or the duplicate check downstream compares unlike names.
        var chosenBySwiftName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in protocolDecl.Properties)
        {
            if (!property.IsStatic)
                continue;
            if (!chosenBySwiftName.TryGetValue(property.Name, out var chosen))
            {
                var settled = SettledBaseName(property);
                if (!instanceNames.Contains(settled))
                    continue;
                chosen = NameCollisionPolicy.ResolveStaticRequirementName(settled, takenNames.Contains);
                takenNames.Add(chosen);
                chosenBySwiftName[property.Name] = chosen;
            }
            property.MarkStaticRequirementDisambiguated(chosen);
        }
    }

    /// <summary>The static requirements this protocol renamed, keyed by Swift name.</summary>
    private static IReadOnlyDictionary<string, string> CollectDecisions(ProtocolDecl protocolDecl)
    {
        Dictionary<string, string>? decisions = null;
        foreach (var property in protocolDecl.Properties)
        {
            if (!property.IsStatic || property.StaticRequirementDisambiguatedName is not { } chosen)
                continue;
            decisions ??= new Dictionary<string, string>(StringComparer.Ordinal);
            decisions.TryAdd(property.Name, chosen);
        }
        return decisions ?? EmptyDecisions;
    }

    private static void AdoptRecursive(
        TypeDecl typeDecl,
        ITypeDatabase typeDatabase,
        IReadOnlyDictionary<SwiftTypeName, IReadOnlyDictionary<string, string>> decisions)
    {
        if (typeDecl is not ProtocolDecl)
        {
            var adopted = ResolveAdopted(typeDecl, typeDatabase, decisions);
            if (adopted.Count > 0)
            {
                foreach (var property in typeDecl.Properties)
                {
                    if (property.IsStatic && adopted.TryGetValue(property.Name, out var chosen))
                        property.MarkStaticRequirementDisambiguated(chosen);
                }
            }
        }

        foreach (var nestedType in typeDecl.Types)
            AdoptRecursive(nestedType, typeDatabase, decisions);
    }

    /// <summary>
    /// The static-requirement names <paramref name="typeDecl"/> inherits from the protocols it
    /// conforms to. First conformance wins, as in the case-only arm: two protocols naming one static
    /// differently conflict whatever this type does.
    /// </summary>
    private static IReadOnlyDictionary<string, string> ResolveAdopted(
        TypeDecl typeDecl,
        ITypeDatabase typeDatabase,
        IReadOnlyDictionary<SwiftTypeName, IReadOnlyDictionary<string, string>> decisions)
    {
        var conformances = typeDecl switch
        {
            ClassDecl classDecl => classDecl.Conformances,
            StructDecl structDecl => structDecl.Conformances,
            EnumDecl enumDecl => enumDecl.Conformances,
            _ => null,
        };
        if (conformances is null || conformances.Count == 0)
            return EmptyDecisions;

        Dictionary<string, string>? adopted = null;
        foreach (var conformance in conformances)
        {
            var fromProtocol = LookupDecisions(conformance.Protocol, typeDatabase, decisions);
            if (fromProtocol is null)
                continue;
            foreach (var (swiftName, csharpName) in fromProtocol)
            {
                adopted ??= new Dictionary<string, string>(StringComparer.Ordinal);
                adopted.TryAdd(swiftName, csharpName);
            }
        }
        return adopted ?? EmptyDecisions;
    }

    private static IReadOnlyDictionary<string, string>? LookupDecisions(
        SwiftTypeName protocolName,
        ITypeDatabase typeDatabase,
        IReadOnlyDictionary<SwiftTypeName, IReadOnlyDictionary<string, string>> decisions)
    {
        if (decisions.TryGetValue(protocolName, out var live))
            return live;

        if (!typeDatabase.TryGetTypeRecord(protocolName, out var record) ||
            record.RenamedMembers is not { Count: > 0 } ledger)
            return null;

        Dictionary<string, string>? fromLedger = null;
        foreach (var entry in ledger)
        {
            if (!IsStaticRequirementEntry(entry))
                continue;
            fromLedger ??= new Dictionary<string, string>(StringComparer.Ordinal);
            fromLedger.TryAdd(entry.SwiftName, entry.CSharpName);
        }
        return fromLedger;
    }

    private static void AdoptPublishedRecursive(TypeDecl typeDecl, ITypeDatabase typeDatabase)
    {
        if (typeDatabase.TryGetTypeRecord(typeDecl.SwiftTypeName, out var record) &&
            record.RenamedMembers is { Count: > 0 } ledger)
        {
            foreach (var entry in ledger)
            {
                if (!IsStaticRequirementEntry(entry))
                    continue;
                foreach (var property in typeDecl.Properties)
                {
                    if (property.IsStatic && property.Name == entry.SwiftName)
                        property.MarkStaticRequirementDisambiguated(entry.CSharpName);
                }
            }
        }

        foreach (var nestedType in typeDecl.Types)
            AdoptPublishedRecursive(nestedType, typeDatabase);
    }

    private static bool IsStaticRequirementEntry(RenamedMember entry)
        => entry.Kind == RenamedMemberKind.Property
           && entry.IsStatic
           && entry.Scheme == nameof(NameCollisionScheme.StaticRequirementPrefix);

    private static readonly IReadOnlyDictionary<string, string> EmptyDecisions =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
