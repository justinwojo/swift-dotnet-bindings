// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;

namespace BindingsGeneration;

/// <summary>
/// Decides whether a generic Swift type's <c>Equatable</c> / <c>Hashable</c> conformance can
/// safely be projected to C# as a typed <c>IEquatable&lt;T&gt;</c> interface plus
/// <c>Equals(T?)</c> / <c>GetHashCode</c> / <c>operator ==</c> emission.
///
/// <para>The Swift ABI JSON does not preserve the conditional <c>where T : Equatable</c> /
/// <c>where T : Hashable</c> clause from <c>extension Foo : Equatable where T : Equatable</c>.
/// All conformances arrive as flat protocol entries. For non-generic types that's fine — every
/// conformance is unconditional. For generic types, however, Swift's stdlib and Apple frameworks
/// universally express Equatable/Hashable on collection-shaped generics conditionally
/// (<c>MusicKit.MusicItemCollection&lt;T&gt;</c>, <c>WeatherKit.Forecast&lt;T&gt;</c>, etc.), so
/// emitting <c>IEquatable&lt;Foo&lt;T&gt;&gt;</c> + the bound-witness P/Invoke unconditionally is a
/// runtime trap: Swift's protocol-witness lookup expects <c>T</c>'s Equatable witness table at
/// the call site and segfaults / traps when the consumer instantiates with a non-Equatable
/// <c>T</c>.</para>
///
/// <para>Rule: a generic type's Equatable/Hashable conformance is treated as <em>unconditional
/// in C# terms</em> only when every generic parameter has at least one declared protocol
/// constraint that transitively conforms to the same protocol — i.e. the C# type system
/// already prevents the consumer from instantiating with a witness-less <c>T</c>. We walk
/// each generic parameter's <see cref="GenericParameterConformance"/> entries and follow
/// <see cref="TypeRecord.ProtocolConformances"/> edges through the <see cref="ITypeDatabase"/>
/// to find direct or refining matches. Any generic parameter without such a constraint
/// flips the conformance to <em>conditional</em>, and the emitter drops the typed
/// <c>IEquatable</c> / <c>Equals(T?)</c> / <c>GetHashCode</c> / <c>operator ==</c> surface so
/// reference equality is inherited from <c>object</c> instead.</para>
///
/// <para>The swiftinterface does carry the where-clause. When the module was read with one, its
/// conformance clauses (<see cref="ModuleDecl.ConformanceClauses"/>) decide first: a declaration
/// naming the protocol (or a protocol that refines it) with no condition proves the conformance
/// holds for every generic argument, and one whose every such declaration carries a condition
/// proves it conditional, with the condition quoted in the report row
/// (<see cref="TryGetInterfaceCondition"/>). The generic-parameter rule still applies on top, so a
/// condition the type's own constraints already guarantee stays bindable.</para>
///
/// <para>This is intentionally conservative: when the parser cannot prove the conformance is
/// safe, we drop typed equality. Consumers that genuinely need value equality on a generic
/// type whose witnesses are conditional are pushed to <c>Equals(object?)</c>, which still
/// boxes-and-compares but never traps.</para>
/// </summary>
internal static class EquatableConformanceHelper
{
    public const string SwiftEquatableModuleQualifiedName = "Swift.Equatable";
    public const string SwiftHashableModuleQualifiedName = "Swift.Hashable";

    /// <summary>
    /// Convenience wrapper for the Hashable case used by struct/class/enum equality emitters
    /// when deciding whether a synthetically-Hashable Equatable type can route through
    /// <c>SwiftHashable.GetHashCode</c>. Non-generic types always pass; generic types pass only
    /// when every type parameter carries a constraint that transitively guarantees Hashable.
    /// </summary>
    public static bool IsTypeHashableUnconditional(TypeDecl typeDecl, ITypeDatabase? typeDatabase) =>
        IsConformanceUnconditionalForCSharp(typeDecl, typeDatabase, SwiftHashableModuleQualifiedName);

    /// <summary>
    /// Returns <c>true</c> when the type's conformance to <paramref name="protocolModuleQualifiedName"/>
    /// can be safely projected to C# typed equality / hashing (i.e. is unconditional, or every
    /// generic parameter is C#-constrained to a protocol that transitively refines the target).
    ///
    /// Returns <c>false</c> when the type is generic and at least one generic parameter has no
    /// constraint that demonstrably guarantees the witness table — the conformance is treated
    /// as conditional and the typed surface is dropped.
    /// </summary>
    /// <param name="typeDecl">The conforming type.</param>
    /// <param name="typeDatabase">Type database used to walk protocol-refinement edges. May be null in tests; null is treated as "cannot prove refinement" and falls back to direct-match only.</param>
    /// <param name="protocolModuleQualifiedName">Module-qualified protocol name (e.g. <c>"Swift.Equatable"</c>).</param>
    public static bool IsConformanceUnconditionalForCSharp(
        TypeDecl typeDecl,
        ITypeDatabase? typeDatabase,
        string protocolModuleQualifiedName)
    {
        var genericParameters = typeDecl.GenericParameters;
        if (genericParameters == null || genericParameters.Count == 0)
        {
            // Non-generic types cannot have conditional conformances — the Swift ABI carries
            // them only on extensions of generic types.
            return true;
        }

        if (ClassifyFromInterface(typeDecl, typeDatabase, protocolModuleQualifiedName, out _)
            == InterfaceConformanceCondition.Unconditional)
            return true;

        foreach (var param in genericParameters)
        {
            if (!ParameterGuaranteesProtocol(param, typeDatabase, protocolModuleQualifiedName))
                return false;
        }

        return true;
    }

    /// <summary>
    /// The condition the swiftinterface attaches to the generic <paramref name="typeDecl"/>'s
    /// conformance to <paramref name="protocolModuleQualifiedName"/>, when the interface shows the
    /// conformance declared only under conditions (every declaration naming the protocol, or a
    /// protocol refining it, carries a <c>where</c> clause or generic arguments). Several
    /// conditions are joined with <c>" or "</c>. False when the interface was not read, does not
    /// name the conformance, or declares it unconditionally.
    /// </summary>
    public static bool TryGetInterfaceCondition(
        TypeDecl typeDecl,
        ITypeDatabase? typeDatabase,
        string protocolModuleQualifiedName,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? condition)
    {
        condition = null;
        if (typeDecl.GenericParameters is not { Count: > 0 })
            return false;
        if (ClassifyFromInterface(typeDecl, typeDatabase, protocolModuleQualifiedName, out var found)
            != InterfaceConformanceCondition.Conditional)
            return false;
        condition = found!;
        return true;
    }

    private enum InterfaceConformanceCondition { Unknown, Unconditional, Conditional }

    /// <summary>
    /// Whether the swiftinterface shows no unconditional conformance of <paramref name="typeDecl"/> to
    /// <paramref name="protocolModuleQualifiedName"/> while one of the type's <c>where</c>-clause
    /// declarations names an entry the type databases cannot resolve, most often a type alias
    /// (<c>extension Box: TagAlias where T == Int</c>). That declaration may be the conformance, so
    /// it cannot be proven unconditional. False when the interface was not read.
    /// </summary>
    public static bool MayBeDeclaredOnlyUnderAnUnreadClause(
        TypeDecl typeDecl,
        ITypeDatabase? typeDatabase,
        string protocolModuleQualifiedName,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? clause)
    {
        clause = null;
        if (typeDecl.GenericParameters is not { Count: > 0 })
            return false;
        var clauses = typeDecl.ModuleDecl?.ConformanceClauses;
        if (clauses == null || !clauses.TryGetValue(TypePathBelowModule(typeDecl), out var declared))
            return false;
        if (ClassifyFromInterface(typeDecl, typeDatabase, protocolModuleQualifiedName, out _)
            == InterfaceConformanceCondition.Unconditional)
            return false;
        foreach (var conditional in declared.Where(c => !c.IsUnconditional))
        {
            var unresolved = conditional.InheritedTypes.FirstOrDefault(entry => !EntryResolves(entry, typeDecl, typeDatabase));
            if (unresolved == null)
                continue;
            clause = $"{unresolved} {conditional.Condition}";
            return true;
        }
        return false;
    }

    /// <summary>
    /// Whether an inheritance-clause entry names a type the type databases know (or <c>Codable</c>).
    /// </summary>
    private static bool EntryResolves(string entry, TypeDecl typeDecl, ITypeDatabase? typeDatabase)
    {
        if (typeDatabase == null)
            return false;
        foreach (var candidate in EntryCandidates(entry, typeDecl))
        {
            if (candidate == "Swift.Codable"
                || typeDatabase.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName(candidate), out _))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Reads the module's swiftinterface conformance clauses for <paramref name="typeDecl"/>. A clause
    /// reaches the target when one of its entries is the target or a protocol refining it
    /// (<c>Codable</c> counts for <c>Encodable</c> and <c>Decodable</c>; refinement edges come from the
    /// type database). Any reaching clause without a condition makes the conformance unconditional;
    /// reaching clauses that all carry one make it conditional. Unknown when the module was read
    /// without an interface or no clause reaches the target (it may arrive through a path the clauses
    /// do not spell, such as a protocol that refines it from another module).
    /// </summary>
    private static InterfaceConformanceCondition ClassifyFromInterface(
        TypeDecl typeDecl,
        ITypeDatabase? typeDatabase,
        string protocolModuleQualifiedName,
        out string? condition)
    {
        condition = null;
        var clauses = typeDecl.ModuleDecl?.ConformanceClauses;
        if (clauses == null || !clauses.TryGetValue(TypePathBelowModule(typeDecl), out var declared))
            return InterfaceConformanceCondition.Unknown;

        var conditions = new List<string>();
        foreach (var clause in declared)
        {
            if (!clause.InheritedTypes.Any(entry => EntryReaches(entry, protocolModuleQualifiedName, typeDecl, typeDatabase)))
                continue;
            if (clause.IsUnconditional)
                return InterfaceConformanceCondition.Unconditional;
            if (!conditions.Contains(clause.Condition))
                conditions.Add(clause.Condition);
        }

        if (conditions.Count == 0)
            return InterfaceConformanceCondition.Unknown;
        condition = string.Join(" or ", conditions);
        return InterfaceConformanceCondition.Conditional;
    }

    /// <summary>
    /// The key <see cref="ModuleDecl.ConformanceClauses"/> uses: the type's Swift-spelled path below
    /// its module (<c>Outer.Inner</c>).
    /// </summary>
    private static string TypePathBelowModule(TypeDecl typeDecl)
    {
        var parts = new List<string>();
        for (BaseDecl? current = typeDecl; current is TypeDecl td; current = td.ParentDecl)
            parts.Add(SwiftDeclSpelling.SwiftSpelledName(td));
        parts.Reverse();
        return string.Join(".", parts);
    }

    /// <summary>
    /// Whether an inheritance-clause entry, spelled as the interface writes it (<c>Swift.Equatable</c>,
    /// <c>Kit.Shape</c>, or unqualified), names <paramref name="targetModuleQualifiedName"/> or a protocol
    /// that refines it.
    /// </summary>
    private static bool EntryReaches(string entry, string targetModuleQualifiedName, TypeDecl typeDecl, ITypeDatabase? typeDatabase)
    {
        foreach (var candidate in EntryCandidates(entry, typeDecl))
        {
            if (candidate == targetModuleQualifiedName)
                return true;
            // `Codable` is the stdlib typealias for `Encodable & Decodable`, not a protocol record.
            if (candidate == "Swift.Codable"
                && targetModuleQualifiedName is "Swift.Encodable" or "Swift.Decodable")
                return true;
            if (ProtocolRefines(SwiftTypeName.FromModuleQualifiedName(candidate), targetModuleQualifiedName, typeDatabase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The module-qualified names an entry may mean: itself when qualified, else the type's own
    /// module's declaration, then the standard library's.
    /// </summary>
    private static List<string> EntryCandidates(string entry, TypeDecl typeDecl)
    {
        var candidates = new List<string>();
        // An entry the interface spells as something other than a dotted name (the parser keeps one
        // only under a condition) names no type record; it reads as unresolved, never as a name.
        if (!IsDottedName(entry))
            return candidates;
        if (entry.Contains('.'))
        {
            candidates.Add(entry);
        }
        else
        {
            if (!string.IsNullOrEmpty(typeDecl.SwiftTypeName.Module))
                candidates.Add($"{typeDecl.SwiftTypeName.Module}.{entry}");
            candidates.Add($"Swift.{entry}");
        }
        return candidates;
    }

    private static bool IsDottedName(string entry)
        => entry.Length > 0 && entry.All(c => c == '.' || c == '_' || char.IsLetterOrDigit(c));

    /// <summary>
    /// Whether <paramref name="protocol"/> is, or transitively refines, <paramref name="targetModuleQualifiedName"/>.
    /// </summary>
    public static bool ProtocolRefines(SwiftTypeName protocol, string targetModuleQualifiedName, ITypeDatabase? typeDatabase)
        => TransitivelyConformsTo(protocol, targetModuleQualifiedName, typeDatabase, new HashSet<string>());

    private static bool ParameterGuaranteesProtocol(
        GenericArgumentDecl param,
        ITypeDatabase? typeDatabase,
        string protocolModuleQualifiedName)
    {
        if (param.GenericConformances == null) return false;

        var visited = new HashSet<string>();
        foreach (var conformance in param.GenericConformances)
        {
            if (conformance.Kind != ConformanceKind.Protocol) continue;
            if (TransitivelyConformsTo(conformance.ConformanceTarget, protocolModuleQualifiedName, typeDatabase, visited))
                return true;
        }

        return false;
    }

    private static bool TransitivelyConformsTo(
        SwiftTypeName candidate,
        string targetModuleQualifiedName,
        ITypeDatabase? typeDatabase,
        HashSet<string> visited)
    {
        if (candidate.ModuleQualifiedName == targetModuleQualifiedName) return true;

        // Hashable refines Equatable in Swift's stdlib. Recognize the well-known refinement
        // even when a TypeRecord isn't loaded for Swift.Hashable (small frameworks may not
        // pull the full stdlib type-record graph).
        if (targetModuleQualifiedName == SwiftEquatableModuleQualifiedName
            && candidate.ModuleQualifiedName == SwiftHashableModuleQualifiedName)
            return true;

        if (typeDatabase == null) return false;
        if (!visited.Add(candidate.ModuleQualifiedName)) return false;
        if (!typeDatabase.TryGetTypeRecord(candidate, out var record)) return false;
        if (record.ProtocolConformances == null) return false;

        foreach (var refined in record.ProtocolConformances)
        {
            if (TransitivelyConformsTo(refined, targetModuleQualifiedName, typeDatabase, visited))
                return true;
        }

        return false;
    }
}
