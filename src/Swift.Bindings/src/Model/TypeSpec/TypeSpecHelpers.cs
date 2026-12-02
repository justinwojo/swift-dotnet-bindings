// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Helper methods for working with TypeSpec instances.
/// </summary>
public static class TypeSpecHelpers
{
    /// <summary>
    /// Checks if a type name represents a generic type parameter.
    /// Swift generic type parameters appear as:
    /// - Internal notation: τ_0_0, τ_0_1, τ_1_0, etc.
    /// - Simple names: T, U, V, Element, Key, Value, etc.
    /// </summary>
    /// <param name="typeName">The type name to check.</param>
    /// <returns>True if the type name represents a generic type parameter.</returns>
    public static bool IsGenericTypeParameter(string typeName)
    {
        // Swift internal generic parameter notation: τ_0_0, τ_0_1, τ_1_0, etc.
        // This is the canonical form in Swift ABI JSON for generic type parameters.
        // Ordinal: a culture-aware prefix test of a non-ASCII prefix costs an ICU collation per call,
        // and this runs for nearly every type name the generator looks at.
        if (typeName.StartsWith("τ_", StringComparison.Ordinal))
            return true;

        // Check for simple generic parameter names without module qualifier
        if (!typeName.Contains('.') && typeName.Length <= 3)
        {
            // Common single-letter generic parameters (T, U, V, etc.)
            if (typeName is "T" or "U" or "V" or "W" or "E" or "K" or "R" or "S")
                return true;

            // Type parameters often follow naming patterns like T0, T1, T2
            // These appear in generated C# output names from GenericContext.
            if (typeName.Length >= 2 &&
                char.IsUpper(typeName[0]) && typeName.Skip(1).All(char.IsDigit))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Normalizes an enum raw-value type name to its unqualified stdlib spelling
    /// (e.g. "Swift.Int32" → "Int32", "Swift.String" → "String").
    ///
    /// Enum raw value types are always Swift stdlib types (the integer/float families,
    /// String, Character), and the Swift ABI digester emits them unqualified — so in
    /// practice this is already bare. But <c>RawValueTypeName</c> drives a family of
    /// bare-only classification switches (<see cref="EnumDecl.IsIntegralRawValue"/>,
    /// <c>EnumDecl.IsStringRawValue</c>, the SwiftUI <c>MapEnumRawValueType</c> bridge,
    /// and assorted direct <c>== "String"</c> / <c>== "Int32"</c> checks) that select the
    /// emission strategy and public surface for the enum and all its members. A qualified
    /// spelling slipping in from any registration source (XML re-read, cross-module
    /// pre-registration, hand-written test records) would silently mis-route those.
    /// Normalizing at the two carriers' assignment sites (the <see cref="EnumDecl"/>
    /// setter and the <c>TypeRecord</c> init accessor) makes the documented "always
    /// unqualified" invariant true by construction for every entry path, so the
    /// classifiers stay correct without cascading both-spelling checks across them.
    /// </summary>
    /// <param name="rawValueTypeName">The raw value type name (may be null/empty/qualified).</param>
    /// <returns>The unqualified spelling, or the input unchanged when null/empty/non-Swift.</returns>
    public static string? NormalizeRawValueTypeName(string? rawValueTypeName)
    {
        const string swiftPrefix = "Swift.";
        if (!string.IsNullOrEmpty(rawValueTypeName) && rawValueTypeName.StartsWith(swiftPrefix, StringComparison.Ordinal))
            return rawValueTypeName.Substring(swiftPrefix.Length);
        return rawValueTypeName;
    }

    /// <summary>
    /// The spelling of a bare scalar type name (a normalized enum raw-value type, a hand-authored
    /// ABI type) for splicing into emitted Swift: standard-library names get their <c>Swift.</c>
    /// prefix, because the wrapper writes into extension bodies of the bound types, where a bound
    /// member named <c>Int</c> or <c>String</c> outranks the bare stdlib name. Anything else
    /// (<c>CGFloat</c>, an already-qualified name) is returned unchanged.
    /// </summary>
    public static string? QualifyStdlibScalarName(string? typeName)
        => typeName switch
        {
            "Int" or "Int8" or "Int16" or "Int32" or "Int64" or
            "UInt" or "UInt8" or "UInt16" or "UInt32" or "UInt64" or
            "Float" or "Float16" or "Float80" or "Double" or
            "String" or "Character" or "Bool" => "Swift." + typeName,
            _ => typeName,
        };

    /// <summary>
    /// Checks if a TypeSpec represents a generic type parameter.
    /// </summary>
    /// <param name="typeSpec">The type specification to check.</param>
    /// <returns>True if the TypeSpec represents a generic type parameter.</returns>
    public static bool IsGenericTypeParameter(TypeSpec typeSpec)
    {
        if (typeSpec is NamedTypeSpec namedType)
            return IsGenericTypeParameter(namedType.Name);
        return false;
    }

    /// <summary>
    /// Checks if a type name is a protocol-level (depth 0) generic type parameter like τ_0_0 (Self).
    /// Returns false for method-level generic parameters (τ_1_0, τ_1_1, etc.) which are independent
    /// of the conforming type and can be satisfied by EveryProtocol with stub implementations.
    /// </summary>
    public static bool IsProtocolLevelGenericParam(string typeName)
    {
        // τ_0_0, τ_0_1, etc. are depth-0 (protocol-level) params including Self
        if (typeName.StartsWith("τ_0_", StringComparison.Ordinal))
            return true;

        // Simple names (T, U, etc.) could be either — treat as Self conservatively
        // since we can't distinguish from naming alone
        if (!typeName.Contains('.') && typeName.Length <= 3)
        {
            if (typeName is "T" or "U" or "V" or "W" or "E" or "K" or "R" or "S")
                return true;
            if (typeName.Length >= 2 &&
                char.IsUpper(typeName[0]) && typeName.Skip(1).All(char.IsDigit))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Checks if a TypeSpec tree contains any reference to the given type names.
    /// Used to detect whether a method's return type references parent generic type parameters.
    /// </summary>
    /// <param name="typeSpec">The type specification to check.</param>
    /// <param name="names">Set of type names to look for (e.g., parent generic param names like τ_0_0).</param>
    /// <returns>True if any node in the TypeSpec tree matches a name in the set.</returns>
    public static bool ContainsAnyTypeName(TypeSpec typeSpec, HashSet<string> names)
    {
        return typeSpec switch
        {
            NamedTypeSpec ns => names.Contains(ns.Name)
                || ns.GenericParameters.Any(p => ContainsAnyTypeName(p, names))
                || (ns.InnerType != null && ContainsAnyTypeName(ns.InnerType, names)),
            TupleTypeSpec ts => ts.Elements.Any(e => ContainsAnyTypeName(e, names)),
            ClosureTypeSpec cs => ContainsAnyTypeName(cs.Arguments, names)
                || ContainsAnyTypeName(cs.ReturnType, names),
            _ => false
        };
    }

    /// <summary>
    /// Collects the module-qualified name of every nominal type named anywhere in a TypeSpec tree:
    /// the spec itself, its generic arguments, tuple elements, closure argument and return positions,
    /// protocol-composition members, and nested inner types.
    /// </summary>
    /// <remarks>
    /// Names come out composed the way <c>SwiftTypeName.ModuleQualifiedName</c> composes them
    /// (<c>Module.Type</c>, or <c>Module.Outer.Inner</c> for a nested type), so the result can be
    /// joined directly against type keys. Unqualified names (generic parameters, and any spec the
    /// parser could not attribute to a module) are dropped — they never denote a nominal type key.
    /// </remarks>
    public static void CollectNominalTypeNames(TypeSpec? typeSpec, ICollection<string> into)
    {
        ArgumentNullException.ThrowIfNull(into);

        switch (typeSpec)
        {
            case null:
                return;
            case NamedTypeSpec named:
                if (named.HasModule() && !IsGenericTypeParameter(named))
                    into.Add(ComposeNominalName(named));
                foreach (var generic in named.GenericParameters)
                    CollectNominalTypeNames(generic, into);
                // The inner chain is folded into the composed name above, but each link can carry
                // generic arguments of its own that name further types.
                for (var inner = named.InnerType; inner is not null; inner = inner.InnerType)
                {
                    foreach (var generic in inner.GenericParameters)
                        CollectNominalTypeNames(generic, into);
                }
                return;
            case TupleTypeSpec tuple:
                foreach (var element in tuple.Elements)
                    CollectNominalTypeNames(element, into);
                return;
            case ClosureTypeSpec closure:
                CollectNominalTypeNames(closure.Arguments, into);
                CollectNominalTypeNames(closure.ReturnType, into);
                return;
            case ProtocolListTypeSpec protocols:
                foreach (var protocol in protocols.Protocols.Keys)
                    CollectNominalTypeNames(protocol, into);
                return;
            default:
                return;
        }
    }

    private static string ComposeNominalName(NamedTypeSpec named)
    {
        if (named.InnerType is null)
            return named.Name;

        var builder = new System.Text.StringBuilder(named.Name);
        for (var inner = named.InnerType; inner is not null; inner = inner.InnerType)
            builder.Append('.').Append(inner.NameWithoutModule);
        return builder.ToString();
    }
}
