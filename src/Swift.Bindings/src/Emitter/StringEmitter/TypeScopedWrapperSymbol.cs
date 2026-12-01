// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;

namespace BindingsGeneration;

/// <summary>
/// Builds wrapper export symbols keyed by a type and an optional member name rather than by
/// a mangled-name hash: property accessor wrappers, Objective-C override accessor wrappers and the
/// per-type Optional tag helper.
/// </summary>
/// <remarks>
/// These symbols are <c>{prefix}_{module}_{type}_{member}</c>, with the type spelled by its path
/// inside the module (<c>'.'</c> → <c>'_'</c>) or, for the families that always spelled it so, by its
/// own name alone. Neither spelling is injective: <c>Outer.Inner.label</c>, <c>Outer_Inner.label</c>
/// and <c>Outer.Inner_label</c> share a path spelling, and <c>First.Status</c> and
/// <c>Second.Status</c> share a name spelling. Registration is first-wins, so the later
/// declarations silently bound the first one's wrapper and called the wrong member — with the same
/// signature nothing at the call boundary notices; with a different one the call writes through the
/// wrong layout.
///
/// A declaration keeps that spelling unless another declaration of its module spells the same
/// symbol, it needs a disambiguator, or the spelling itself ends the way a suffixed one does. Those
/// get <c>__</c> plus an 8-hex hash of the declaration's full identity appended. Kept spellings are
/// unique within the module by construction and never end in <c>__</c> plus eight uppercase hex
/// digits, which every suffixed one does, so the two families cannot meet; and two suffixed
/// spellings meet only when both their spelling and their identity hash agree. Every declaration
/// sharing a spelling is suffixed, so the result does not depend on emission order.
/// </remarks>
public static class TypeScopedWrapperSymbol
{
    private static readonly ConditionalWeakTable<ModuleDecl, SharedSpellings> s_sharedSpellings = new();

    /// <summary>
    /// Builds the symbol.
    /// </summary>
    /// <param name="prefix">The symbol family, e.g. <c>SBW_Get</c>.</param>
    /// <param name="moduleName">The Swift module the type belongs to.</param>
    /// <param name="typePath">The type's path inside its module, dotted for nested types.</param>
    /// <param name="memberName">The member's Swift name, or null for a per-type symbol.</param>
    /// <param name="disambiguator">
    /// Extra identity for two members the type path and name alone cannot tell apart (a static
    /// property beside an instance property of the same name). Forces the suffixed spelling.
    /// </param>
    /// <param name="spellingShared">
    /// Whether another declaration of the module spells the same unsuffixed symbol
    /// (<see cref="IsSpellingShared(PropertyDecl, bool)"/>, <see cref="IsSpellingShared(TypeDecl)"/>).
    /// Forces the suffixed spelling.
    /// </param>
    /// <param name="spelledTypeName">
    /// The type's own name, for a family that spells the type by name rather than by path; null
    /// spells the path. The identity hash always reads the path.
    /// </param>
    public static string Build(string prefix, string moduleName, string typePath, string? memberName,
        string? disambiguator = null, bool spellingShared = false, string? spelledTypeName = null)
    {
        var legacy = Spelling(prefix, moduleName, (spelledTypeName ?? typePath).Split('.'), memberName);
        if (disambiguator == null && !spellingShared && !EndsLikeSuffix(legacy))
            return legacy;

        var identity = $"{moduleName}\u0001{typePath}\u0001{memberName}\u0001{disambiguator}";
        return $"{legacy}{SuffixSeparator}{EmitterUtility.DeterministicHash8(identity)}";
    }

    /// <summary>
    /// The path of <paramref name="typeDecl"/> inside its module (<c>Outer.Inner</c>), the part of the
    /// module-qualified name after the module.
    /// </summary>
    public static string TypePath(TypeDecl typeDecl)
    {
        var qualified = typeDecl.SwiftTypeName.ModuleQualifiedName;
        var module = typeDecl.SwiftTypeName.Module;
        return !string.IsNullOrEmpty(module) && qualified.StartsWith(module + ".", StringComparison.Ordinal)
            ? qualified.Substring(module.Length + 1)
            : qualified;
    }

    /// <summary>
    /// The disambiguator for a property accessor symbol: a static property that shares its name with
    /// an instance property of the same type (Swift allows both) gets one, so their accessors do not
    /// share a symbol. The instance property keeps the plain spelling.
    /// </summary>
    public static string? PropertyDisambiguator(PropertyDecl propertyDecl)
        => propertyDecl.IsStatic
            && propertyDecl.ParentDecl is TypeDecl parent
            && parent.Properties.Any(p => !p.IsStatic && p.Name == propertyDecl.Name)
                ? "static"
                : null;

    /// <summary>
    /// Whether another property of <paramref name="propertyDecl"/>'s module spells the same
    /// unsuffixed member symbol (<c>Outer.Inner.label</c> beside <c>Outer_Inner.label</c>; by name,
    /// <c>First.Status.label</c> beside <c>Second.Status.label</c>). Properties that carry a
    /// <see cref="PropertyDisambiguator"/> are suffixed anyway and do not count.
    /// </summary>
    /// <param name="propertyDecl">The property.</param>
    /// <param name="byTypeName">Whether the family spells the type by its own name rather than its path.</param>
    public static bool IsSpellingShared(PropertyDecl propertyDecl, bool byTypeName = false)
        => propertyDecl.ParentDecl is TypeDecl parent
            && FindModule(propertyDecl) is { } module
            && s_sharedSpellings.GetValue(module, Collect).Members.Contains(
                Spelling("", parent.SwiftTypeName.Module, TypeSegments(parent, byTypeName), propertyDecl.Name));

    /// <summary>
    /// Whether another type of <paramref name="typeDecl"/>'s module spells the same unsuffixed
    /// per-type symbol. The per-type family (the Optional tag helper) spells a type by its own name,
    /// so <c>First.Status</c> and <c>Second.Status</c> share a spelling.
    /// </summary>
    public static bool IsSpellingShared(TypeDecl typeDecl)
        => FindModule(typeDecl) is { } module
            && s_sharedSpellings.GetValue(module, Collect).Types.Contains(
                Spelling("", typeDecl.SwiftTypeName.Module, TypeSegments(typeDecl, byTypeName: true), null));

    private const string SuffixSeparator = "__";

    // A suffixed spelling ends in the separator and the hash's eight uppercase hex digits.
    private static bool EndsLikeSuffix(string spelling)
    {
        const int hashLength = 8;
        int separatorAt = spelling.Length - hashLength - SuffixSeparator.Length;
        if (separatorAt < 0 || string.CompareOrdinal(spelling, separatorAt, SuffixSeparator, 0, SuffixSeparator.Length) != 0)
            return false;
        for (int i = spelling.Length - hashLength; i < spelling.Length; i++)
        {
            if (!char.IsAsciiHexDigitUpper(spelling[i]))
                return false;
        }
        return true;
    }

    // Member spellings are counted in both forms in one table; they cannot meet, because a
    // name-form key carries a marker. Per-type spellings are counted by name only.
    private static string[] TypeSegments(TypeDecl typeDecl, bool byTypeName)
        => byTypeName
            ? new[] { NameMarker }.Concat(typeDecl.Name.Split('.')).ToArray()
            : TypePath(typeDecl).Split('.');

    private const string NameMarker = "\u0001name";

    private static string Spelling(string prefix, string moduleName, string[] segments, string? memberName)
    {
        var spelling = $"{prefix}_{moduleName}_{string.Join("_", segments)}";
        return memberName == null ? spelling : $"{spelling}_{memberName}";
    }

    private static ModuleDecl? FindModule(BaseDecl decl)
    {
        if (decl.ModuleDecl != null)
            return decl.ModuleDecl;
        for (var current = decl.ParentDecl; current != null; current = current.ParentDecl)
        {
            if (current is ModuleDecl module)
                return module;
            if (current.ModuleDecl != null)
                return current.ModuleDecl;
        }
        return null;
    }

    private static SharedSpellings Collect(ModuleDecl module)
    {
        var typeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var memberCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        void Visit(TypeDecl type)
        {
            var moduleName = type.SwiftTypeName.Module;
            Count(typeCounts, Spelling("", moduleName, TypeSegments(type, byTypeName: true), null));
            foreach (var segments in new[] { TypeSegments(type, byTypeName: false), TypeSegments(type, byTypeName: true) })
            {
                foreach (var property in type.Properties)
                {
                    if (PropertyDisambiguator(property) == null)
                        Count(memberCounts, Spelling("", moduleName, segments, property.Name));
                }
            }
            foreach (var nested in type.Types)
                Visit(nested);
        }

        foreach (var type in module.Types)
            Visit(type);

        return new SharedSpellings(
            typeCounts.Where(kv => kv.Value > 1).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal),
            memberCounts.Where(kv => kv.Value > 1).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal));

        static void Count(Dictionary<string, int> counts, string key)
            => counts[key] = counts.TryGetValue(key, out var n) ? n + 1 : 1;
    }

    private sealed record SharedSpellings(HashSet<string> Types, HashSet<string> Members);
}
