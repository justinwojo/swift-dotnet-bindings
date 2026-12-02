// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;

namespace BindingsGeneration;

/// <summary>
/// Finds a module's struct or enum declaration by its module-qualified Swift name without walking
/// the module's whole type tree on every question. <see cref="WrapperValidation.IsNonCopyableType"/>
/// asks this for every named type in every signature it checks, and the walk it did per question
/// was one of the generator's larger single costs on a large module.
/// <para>
/// The answer is exactly the walk's: the first struct or enum in pre-order (each type before its
/// nested types, siblings in list order) whose module-qualified name matches. The index is built
/// once per type list and rebuilt when the list it was built from is replaced or changes length.
/// The parser fills every nested <see cref="TypeDecl.Types"/> list before it assigns the module's
/// list, and the only later change to the tree (<c>UnderscoreProtocolSynthesizer</c>) appends to the
/// module's own list, so those two checks see every change the generator makes.
/// </para>
/// </summary>
public static class ModuleValueTypeIndex
{
    sealed class Index(int count, Dictionary<string, TypeDecl> byName)
    {
        public int Count { get; } = count;
        public Dictionary<string, TypeDecl> ByName { get; } = byName;
    }

    static readonly ConditionalWeakTable<List<TypeDecl>, Index> s_indexes = new();

    /// <summary>
    /// The first struct or enum in pre-order over <paramref name="moduleTypes"/> and their nested
    /// types whose module-qualified name is <paramref name="moduleQualifiedName"/>, or null.
    /// </summary>
    public static TypeDecl? Find(List<TypeDecl> moduleTypes, string moduleQualifiedName)
    {
        ArgumentNullException.ThrowIfNull(moduleTypes);
        ArgumentNullException.ThrowIfNull(moduleQualifiedName);

        Index index;
        lock (s_indexes)
        {
            if (!s_indexes.TryGetValue(moduleTypes, out index!) || index.Count != moduleTypes.Count)
            {
                index = Build(moduleTypes);
                s_indexes.AddOrUpdate(moduleTypes, index);
            }
        }
        return index.ByName.TryGetValue(moduleQualifiedName, out var decl) ? decl : null;
    }

    static Index Build(List<TypeDecl> moduleTypes)
    {
        var byName = new Dictionary<string, TypeDecl>(StringComparer.Ordinal);
        void Visit(List<TypeDecl> types)
        {
            foreach (var t in types)
            {
                // First match wins, as in the walk this replaces.
                if (t is StructDecl or EnumDecl)
                    byName.TryAdd(t.SwiftTypeName.ModuleQualifiedName, t);
                Visit(t.Types);
            }
        }
        Visit(moduleTypes);
        return new Index(moduleTypes.Count, byName);
    }
}
