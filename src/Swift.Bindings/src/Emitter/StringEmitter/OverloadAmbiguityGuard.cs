// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Set-validity check over the generator's OWN synthesized overload set: two emitted overloads can
/// each be individually valid yet be mutually ambiguous under C# overload resolution, so a consumer
/// call site that reaches both fails with CS0121. The exact-projected-signature dedup
/// (<see cref="MethodEnvironment.EmittedProjectedSignatures"/>) is structurally blind to this — it
/// only catches two members that project to the SAME signature, not two DIFFERENT signatures that a
/// single argument list can satisfy equally well.
///
/// This is not a member-shape prediction gate: it never inspects a Swift input shape to guess whether
/// a binding would work. It compares synthesized candidates against the family's already-reserved
/// signatures and declines to write a candidate whose presence would make the set unusable.
///
/// <para><b>The applicability rule.</b> For two same-named candidates with projected parameter type
/// lists of lengths <c>n</c> and <c>m</c>, required (non-optional) counts <c>r</c> and <c>s</c>, and
/// <c>P</c> = the length of the longest prefix on which the two type lists agree, an argument list of
/// <c>k</c> positional arguments is applicable to both iff <c>max(r,s) &lt;= k &lt;= P</c>. C# breaks
/// such a tie in favor of a candidate whose parameters ALL have corresponding arguments (ECMA-334
/// §12.6.4.3), so a <c>k</c> equal to <c>n</c> or <c>m</c> resolves cleanly. What remains ambiguous is
/// <c>k &lt;= min(n,m) - 1</c>. Combining: the pair is CS0121-ambiguous iff
/// <c>max(r,s) &lt;= min(P, min(n,m) - 1)</c>. Equal arity does not exempt a pair — two same-length
/// lists that diverge at position <c>P</c> are still tied for every call shorter than that — but two
/// lists that agree at EVERY position are one signature written twice, which is the exact-key dedup's
/// job and is excluded here so a reservation cannot be found ambiguous with itself.
/// </para>
///
/// <para>A corollary worth stating because it bounds the blast radius: the tie-break means BOTH sides
/// must carry at least one C# optional parameter for the rule to fire. A candidate with no optional
/// parameters has <c>r == n</c>, and <c>n &gt; min(n,m) - 1</c> whenever <c>n &lt;= m</c>, so it can
/// never be the ambiguous partner of a shorter or equal-length candidate.
/// </para>
///
/// <para>The rule is deliberately conservative on the prefix: it requires the two type lists to agree
/// ORDINALLY on the shared prefix. Two candidates whose prefixes differ but admit a common argument
/// through implicit conversions can also be ambiguous; that shape is not detected here, because
/// deciding it needs a real conversion lattice over projected type NAMES (the key carries strings, not
/// resolved types) and a false suppression permanently removes public API surface. Under-detection
/// leaves today's behavior; over-detection deletes a working member.
/// </para>
///
/// <para><b>Accepted residual: the check is source-order asymmetric.</b> Only SYNTHESIZED candidates
/// consult it — a primary member reserves its projected signature unconditionally and is never itself
/// tested against what is already reserved. So a pair that is only ambiguous primary-against-primary
/// is not caught at all, and for a primary/synthesized pair the outcome depends on which side the
/// emitter reached first: the synthesized side yields when it comes second, and silently wins the
/// slot when it comes first. Closing this would mean either retracting an already-written member
/// (emission is immediate-write, so there is nothing to retract) or deferring every primary's
/// reservation until the whole family is enumerable, which is a restructuring of the emission order
/// rather than a change to this predicate. The residual is one-directional in the safe sense — it
/// only ever leaves a CS0121 pair in place, never deletes a member that would have compiled.
/// </para>
/// </summary>
internal static class OverloadAmbiguityGuard
{
    /// <summary>
    /// The C#-overload-resolution-relevant shape of one emitted member: the projected signature key
    /// split into its name, its parameter type list, and how many of those parameters a caller MUST
    /// supply (i.e. arity minus the trailing run of C# optional parameters).
    /// </summary>
    internal readonly record struct OverloadShape(
        string Name,
        IReadOnlyList<string> ParameterTypes,
        int RequiredCount);

    /// <summary>
    /// Splits a projected signature key (<c>"Name(T1,T2)"</c>, optionally suffixed with a
    /// <c>`N</c> generic arity and/or prefixed with a <c>failable-factory:</c> namespace) into a
    /// shape. The name component keeps the arity suffix and the namespace prefix so two candidates
    /// only ever compare when they would emit under the same C# name AND the same method-generic
    /// arity — a generic-arity mismatch is not an overload tie in C#.
    /// </summary>
    internal static OverloadShape ParseKey(string projectedKey, int requiredCount)
    {
        int open = projectedKey.IndexOf('(');
        int close = projectedKey.LastIndexOf(')');
        if (open <= 0 || close < open)
            return new OverloadShape(projectedKey, Array.Empty<string>(), requiredCount);

        var name = projectedKey.Substring(0, open) + projectedKey.Substring(close + 1);
        var inner = projectedKey.Substring(open + 1, close - open - 1);
        var types = SplitTopLevel(inner);
        // Clamp: a caller that mis-reports the optional tail must never widen the ambiguous set.
        var required = Math.Clamp(requiredCount, 0, types.Count);
        return new OverloadShape(name, types, required);
    }

    /// <summary>
    /// Splits a comma-separated projected type list at TOP-LEVEL commas only — generic arguments
    /// (<c>IReadOnlyDictionary&lt;string,int&gt;</c>), tuples and array ranks all carry interior
    /// commas that are part of a single parameter type.
    /// </summary>
    private static List<string> SplitTopLevel(string inner)
    {
        var parts = new List<string>();
        if (string.IsNullOrEmpty(inner))
            return parts;

        int depth = 0;
        int start = 0;
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (c is '<' or '(' or '[')
                depth++;
            else if (c is '>' or ')' or ']')
                depth--;
            else if (c == ',' && depth == 0)
            {
                parts.Add(inner.Substring(start, i - start));
                start = i + 1;
            }
        }
        parts.Add(inner.Substring(start));
        return parts;
    }

    /// <summary>
    /// True when a consumer call site exists that binds neither candidate better than the other.
    /// See the type doc for the derivation.
    /// </summary>
    internal static bool AreAmbiguous(in OverloadShape a, in OverloadShape b)
    {
        if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal))
            return false;

        int n = a.ParameterTypes.Count;
        int m = b.ParameterTypes.Count;
        int shared = Math.Min(n, m);
        int prefix = SharedPrefixLength(a.ParameterTypes, b.ParameterTypes);

        // Same arity AND the same types throughout is one signature written twice — the exact-key
        // dedup owns that, and reporting it here would let a member collide with its own reservation.
        // Same arity with a type that DIFFERS somewhere is still a real tie whenever a short-enough
        // argument list stops before the difference, so it is NOT excluded.
        if (n == m && prefix == n)
            return false;

        int ceiling = Math.Min(prefix, shared - 1);
        return Math.Max(a.RequiredCount, b.RequiredCount) <= ceiling;
    }

    /// <summary>How many leading positions two projected type lists agree on, ordinally.</summary>
    internal static int SharedPrefixLength(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        int shared = Math.Min(a.Count, b.Count);
        int prefix = 0;
        while (prefix < shared && string.Equals(a[prefix], b[prefix], StringComparison.Ordinal))
            prefix++;
        return prefix;
    }

    /// <summary>
    /// True when two parameter lists of the SAME length are provably told apart by every call
    /// that supplies all arguments: some position's two types admit no common argument. Only
    /// types whose conversions are closed and known by name decide a position — numeric
    /// primitives (one family: a constant converts to any of them), <c>bool</c>, <c>string</c>
    /// and arrays of those, against each other or against a plain named class (<c>NSUrl</c>
    /// against <c>byte[]</c>). Two named types, a numeric type against a named type (which may be
    /// an enum, which a <c>0</c> converts to), interfaces, generics, pointers and
    /// <c>object</c> may all share an argument, so they never separate the pair.
    ///
    /// <para>The <c>null</c> and untyped <c>default</c> literals are not counted: they fit
    /// every reference type (and <c>default</c> every type), so counting them would refuse every
    /// pair of overloads of equal arity, which C# APIs declare routinely and callers
    /// disambiguate with a cast or a typed argument.</para>
    /// </summary>
    internal static bool AreSeparated(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count != b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (AdmitNoCommonArgument(a[i], b[i]))
                return true;
        }
        return false;
    }

    /// <summary>
    /// <see cref="AreSeparated(IReadOnlyList{string}, IReadOnlyList{string})"/> with what the type
    /// database knows about each position's Swift type. A projected name alone cannot tell a
    /// generated struct from a class, an enum or an interface, so two named types never separate by
    /// name; resolved, most of them do. A position separates the pair when its two resolved kinds
    /// admit no common argument:
    /// <list type="bullet">
    /// <item>a generated value type (a Swift struct or payload enum) against any other value type, a
    /// class, an enum or a primitive: generated types declare no conversions, so only the type
    /// itself is its argument;</item>
    /// <item>a pure Swift class against another one that is neither its ancestor nor its descendant,
    /// or against a value type, an enum or a primitive;</item>
    /// <item>an Objective-C class (or a Swift value projected as one, <c>URL</c> as <c>NSUrl</c>)
    /// against a generated value type, a pure Swift class or an enum. Against a primitive or a string
    /// it never separates (<c>NSNumber</c> and <c>NSString</c> take those), nor against another
    /// Objective-C class, whose hierarchy is not all in the database;</item>
    /// <item>a runtime value type (<c>Swift.CGRect</c>, which converts from the platform's
    /// <c>CGRect</c>) against a generated value type, a class or an enum, never against another
    /// runtime type or a primitive, which its conversions may take;</item>
    /// <item>two Swift collections (arrays, sets and dictionaries project to collection interfaces)
    /// when their element types separate, and a collection against a primitive other than a string,
    /// an enum, a generated value type or a pure Swift class: the generator implements a collection
    /// interface only on a generic struct's projection.</item>
    /// </list>
    /// A protocol, a generic parameter, a bound generic other than a collection, a closure or a
    /// tuple never separates. As with the <c>null</c> literal, an argument type the CONSUMER
    /// declares to straddle both overloads (its own implicit conversions to both types, or one
    /// class implementing two collection interfaces over unrelated elements) is not counted: the
    /// caller who builds that type disambiguates with a cast.
    ///
    /// <para>A call can pass an argument by name as well as by position. Given names, the pair is
    /// separated only when no call that fills <paramref name="a"/>'s parameters fits
    /// <paramref name="b"/>: for every split into leading positional and trailing named arguments,
    /// some argument finds no parameter of <paramref name="b"/> (the same position, or the parameter of
    /// the same name, which may sit past the end of <paramref name="a"/> when <paramref name="b"/> is
    /// the longer list) or one whose type it cannot convert to. With no names given, both lists are
    /// taken to name their positions alike and must be equally long.</para>
    /// </summary>
    internal static bool AreSeparated(
        IReadOnlyList<string> a,
        IReadOnlyList<string> b,
        IReadOnlyList<TypeSpec?>? aSpecs,
        IReadOnlyList<TypeSpec?>? bSpecs,
        ITypeDatabase? typeDatabase,
        IReadOnlyList<string?>? aNames = null,
        IReadOnlyList<string?>? bNames = null)
    {
        bool named = aNames != null && bNames != null && aNames.Count == a.Count && bNames.Count == b.Count;
        // Without names a call fills both lists position by position, so they must be equally long.
        // With names, b may be longer: a call that fills a's parameters reaches b's later ones only
        // by naming them.
        if (named ? a.Count > b.Count : a.Count != b.Count)
            return false;
        bool resolved = typeDatabase != null && aSpecs != null && bSpecs != null
            && aSpecs.Count == a.Count && bSpecs.Count == b.Count;
        var kinds = resolved ? new ResolvedKinds(typeDatabase!) : null;
        bool Disjoint(int i, int j) => AdmitNoCommonArgument(a[i], b[j])
            || kinds != null && aSpecs![i] is { } left && bSpecs![j] is { } right
                && ResolvedKinds.Disjoint(kinds.Of(left, a[i]), kinds.Of(right, b[j]));
        if (!named)
        {
            for (int i = 0; i < a.Count; i++)
            {
                if (Disjoint(i, i))
                    return true;
            }
            return false;
        }

        // A call passes its first `positional` arguments by position, into the same positions of b,
        // and names the rest, each into b's parameter of that name. It fits b only when every named
        // argument finds a parameter of b that no positional argument filled and every argument can
        // convert to its parameter. The lists are separated when no such split fits.
        var byName = new int[a.Count];
        for (int i = 0; i < a.Count; i++)
            byName[i] = aNames![i] is { } name ? IndexOf(bNames!, name) : -1;
        for (int positional = 0; positional <= a.Count; positional++)
        {
            bool fits = true;
            for (int i = 0; i < a.Count && fits; i++)
            {
                int j = i < positional ? i : byName[i];
                fits = j >= 0 && (i < positional || j >= positional) && !Disjoint(i, j);
            }
            if (fits)
                return false;
        }
        return true;

        // A verbatim prefix is not part of a C# name: a call names `@for2` as `for2:`.
        static int IndexOf(IReadOnlyList<string?> names, string name)
        {
            var bare = NameProvider.StripVerbatimPrefix(name);
            for (int k = 0; k < names.Count; k++)
            {
                if (names[k] is { } candidate
                    && string.Equals(NameProvider.StripVerbatimPrefix(candidate), bare, StringComparison.Ordinal))
                    return k;
            }
            return -1;
        }
    }

    /// <summary>
    /// The Swift type behind each position of a projected key, in key order: the declaration's
    /// parameters with the ones the projection drops (caller-location and empty-tuple parameters)
    /// left out, as <see cref="ProtocolSignatureHelper.BuildProjectedMethodKey"/> leaves them out.
    /// Positions the declaration does not supply (the trailing <c>CancellationToken</c> of an async
    /// member) are null; a declaration that supplies more positions than the key holds yields all
    /// nulls, which separates nothing.
    /// </summary>
    internal static IReadOnlyList<TypeSpec?> ProjectedPositionSpecs(MethodDecl decl, int keyArity)
    {
        var specs = decl.CSSignature.Skip(1)
            .Where(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple)
            .Select(a => (TypeSpec?)a.SwiftTypeSpec)
            .ToList();
        if (specs.Count > keyArity)
            return new TypeSpec?[keyArity];
        while (specs.Count < keyArity)
            specs.Add(null);
        return specs;
    }

    /// <summary>
    /// The C# parameter name behind each position of a projected key, in the order of
    /// <see cref="ProjectedPositionSpecs"/>; null where the declaration does not supply the position.
    /// </summary>
    internal static IReadOnlyList<string?> ProjectedPositionNames(MethodDecl decl, int keyArity)
    {
        // The names emission gives the parameters: deduplicated across the whole signature (as
        // MethodSignature.HandleArguments does) before the projection drops debug and Void positions.
        var parameters = decl.CSSignature.Skip(1).ToList();
        var planned = NameProvider.PlanDeduplicatedParameterNames(parameters);
        var names = parameters
            .Select((a, i) => (Arg: a, Name: (string?)planned[i]))
            .Where(p => !DefaultParameterOverloadEmitter.IsDebugParameter(p.Arg) && !p.Arg.SwiftTypeSpec.IsEmptyTuple)
            .Select(p => p.Name)
            .ToList();
        if (names.Count > keyArity)
            return new string?[keyArity];
        while (names.Count < keyArity)
            names.Add(null);
        return names;
    }

    /// <summary>What the type database says a parameter position's Swift type is, for separation.</summary>
    private sealed class ResolvedKinds(ITypeDatabase typeDatabase)
    {
        internal enum Tag { Open, Numeric, Bool, String, Enum, Value, RuntimeValue, SwiftClass, ObjCClass, Collection }

        internal sealed record Kind(Tag Tag, string Identity = "", IReadOnlySet<string>? Lineage = null,
            IReadOnlyList<Kind>? Elements = null, TypeRecord? Record = null);

        private static readonly Kind OpenKind = new(Tag.Open);

        private static readonly HashSet<string> NumericNames = new(StringComparer.Ordinal)
        {
            "Swift.Int", "Swift.Int8", "Swift.Int16", "Swift.Int32", "Swift.Int64",
            "Swift.UInt", "Swift.UInt8", "Swift.UInt16", "Swift.UInt32", "Swift.UInt64",
            "Swift.Float", "Swift.Double", "Swift.Float16", "Swift.Float80",
            "CoreGraphics.CGFloat", "CoreFoundation.CGFloat", "Swift.CGFloat", "Foundation.CGFloat",
        };

        /// <summary>
        /// The kind of <paramref name="spec"/>, as the projected parameter text
        /// <paramref name="projected"/> shows it. A database type counts only where that text names
        /// its C# type: a projection that substitutes another type (<c>Data</c> as <c>byte[]</c>,
        /// <c>UUID</c> as <c>Guid</c>) declares that type's conversions, not the record's.
        /// </summary>
        public Kind Of(TypeSpec spec, string projected, int depth = 0)
        {
            var kind = Classify(spec, projected, depth);
            return kind.Record is { } record && !NamesRecordType(projected, record) ? OpenKind : kind;
        }

        private Kind Classify(TypeSpec spec, string projected, int depth)
        {
            if (depth > 8)
                return OpenKind;
            while (spec is NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 } optional)
                spec = optional.GenericParameters[0];
            if (spec is not NamedTypeSpec named || named.IsProtocolList || named.IsAny
                || named.Name.Contains("τ_", StringComparison.Ordinal) || !named.Name.Contains('.'))
                return OpenKind;

            var name = named.Name;
            if (named.GenericParameters.Count > 0)
            {
                if ((name is "Swift.Array" or "Swift.Set" && named.GenericParameters.Count == 1)
                    || (name is "Swift.Dictionary" && named.GenericParameters.Count == 2))
                {
                    return new Kind(Tag.Collection, name,
                        Elements: named.GenericParameters.Select(p => Of(p, projected, depth + 1)).ToList());
                }
                return OpenKind;
            }
            if (NumericNames.Contains(name))
                return new Kind(Tag.Numeric, name);
            if (name == "Swift.Bool")
                return new Kind(Tag.Bool, name);
            if (name == "Swift.String")
                return new Kind(Tag.String, name);

            if (!typeDatabase.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName(name), out var record))
                return OpenKind;
            if (record.Kind is TypeRecordKind.Protocol or TypeRecordKind.Existential)
                return OpenKind;
            var flags = record.Flags;
            if ((flags & (TypeRecordFlags.SimpleEnum | TypeRecordFlags.OptionSet | TypeRecordFlags.AppleTypedEnum)) != 0)
                return new Kind(Tag.Enum, name, Record: record);
            if ((flags & (TypeRecordFlags.ObjCBridged | TypeRecordFlags.ObjCBridgeable | TypeRecordFlags.ObjCRooted)) != 0)
                return new Kind(Tag.ObjCClass, (record.NativeTypeName ?? record.CSharpTypeName).FullyQualifiedName, Record: record);
            if ((flags & (TypeRecordFlags.Unemittable | TypeRecordFlags.AbsentAppleProjection)) != 0)
                return OpenKind;
            switch (record.Kind)
            {
                case TypeRecordKind.Class:
                    return Lineage(record) is { } lineage ? new Kind(Tag.SwiftClass, name, lineage, Record: record) : OpenKind;
                case TypeRecordKind.Struct or TypeRecordKind.Enum:
                    // A projection the runtime supplies (Swift.CGRect) may declare conversions from
                    // platform or primitive types; one the generator writes declares none.
                    return string.Equals(record.EffectiveManagedProjection.Namespace, "Swift", StringComparison.Ordinal)
                        || string.IsNullOrEmpty(record.EffectiveManagedProjection.Namespace)
                        || record.EffectiveManagedProjection.Namespace.StartsWith("System", StringComparison.Ordinal)
                        ? new Kind(Tag.RuntimeValue, name, Record: record)
                        : new Kind(Tag.Value, name, Record: record);
                default:
                    return OpenKind;
            }
        }

        /// <summary>
        /// The class and every superclass, when the whole chain is pure Swift and in the database;
        /// null when any link is missing or Objective-C rooted.
        /// </summary>
        private IReadOnlySet<string>? Lineage(TypeRecord record)
        {
            var lineage = new HashSet<string>(StringComparer.Ordinal) { record.SwiftTypeName.ModuleQualifiedName };
            var current = record;
            while (current.SuperclassTypeName is { } super)
            {
                if (!lineage.Add(super.ModuleQualifiedName) || lineage.Count > 64)
                    return null;
                if (!typeDatabase.TryGetTypeRecord(super, out var next) || next.Kind != TypeRecordKind.Class
                    || (next.Flags & (TypeRecordFlags.ObjCBridged | TypeRecordFlags.ObjCRooted)) != 0)
                    return null;
                current = next;
            }
            return lineage;
        }

        /// <summary>
        /// True when <paramref name="projected"/> names one of the record's C# types as a whole
        /// type name (not as a prefix or suffix of a longer one).
        /// </summary>
        private static bool NamesRecordType(string projected, TypeRecord record)
        {
            foreach (var candidate in new[] { record.EffectiveManagedProjection, record.CSharpTypeName, record.NativeTypeName })
            {
                if (candidate?.FullyQualifiedName is not { Length: > 0 } name)
                    continue;
                for (int at = projected.IndexOf(name, StringComparison.Ordinal); at >= 0;
                     at = projected.IndexOf(name, at + 1, StringComparison.Ordinal))
                {
                    bool startOk = at == 0 || projected[at - 1] is '<' or ',' or ' ' or ':' or '(';
                    int end = at + name.Length;
                    bool endOk = end == projected.Length || projected[end] is '>' or ',' or '?' or '[' or ' ' or ')';
                    if (startOk && endOk)
                        return true;
                }
            }
            return false;
        }

        public static bool Disjoint(Kind x, Kind y)
        {
            if (x.Tag == Tag.Open || y.Tag == Tag.Open)
                return false;
            if (x.Tag == Tag.Collection || y.Tag == Tag.Collection)
            {
                if (x.Tag != y.Tag)
                {
                    // The generator implements a collection interface only on a generic struct's
                    // projection (CollectionProjectionEmitter), never on a class, an enum or a
                    // non-generic value type, and a primitive implements none. A string is a
                    // sequence of characters, and an Objective-C or runtime type may be enumerable.
                    var other = x.Tag == Tag.Collection ? y.Tag : x.Tag;
                    return other is Tag.Numeric or Tag.Bool or Tag.Enum or Tag.Value or Tag.SwiftClass;
                }
                if (x.Elements!.Count != y.Elements!.Count)
                    return false;
                for (int i = 0; i < x.Elements.Count; i++)
                {
                    if (Disjoint(x.Elements[i], y.Elements[i]))
                        return true;
                }
                return false;
            }
            if (x.Tag == y.Tag)
            {
                return x.Tag switch
                {
                    Tag.Value => !string.Equals(x.Identity, y.Identity, StringComparison.Ordinal),
                    Tag.SwiftClass => !x.Lineage!.Contains(y.Identity) && !y.Lineage!.Contains(x.Identity),
                    // Numeric constants convert across the family; two enums share the constant 0;
                    // runtime types may share a conversion source; Objective-C hierarchies are open.
                    _ => false,
                };
            }
            // The constant 0 converts to every numeric type and every enum.
            if (x.Tag is Tag.Numeric or Tag.Enum && y.Tag is Tag.Numeric or Tag.Enum)
                return false;
            // An Objective-C class or a runtime value type may take a primitive or a string
            // through a conversion it declares (NSNumber, NSString, SwiftString).
            if ((x.Tag is Tag.ObjCClass or Tag.RuntimeValue && y.Tag is Tag.Numeric or Tag.Bool or Tag.String)
                || (y.Tag is Tag.ObjCClass or Tag.RuntimeValue && x.Tag is Tag.Numeric or Tag.Bool or Tag.String))
                return false;
            return true;
        }
    }

    private enum ClosedFamily { None, Numeric, Bool, String, Array, PlainNamed }

    private static bool AdmitNoCommonArgument(string left, string right)
    {
        var l = Classify(left, out var leftElement);
        var r = Classify(right, out var rightElement);
        if (l == ClosedFamily.None || r == ClosedFamily.None)
            return false;
        if (l == ClosedFamily.PlainNamed && r == ClosedFamily.PlainNamed)
            return false;
        // A numeric argument may convert to a named enum (the constant 0).
        if (l == ClosedFamily.Numeric && r == ClosedFamily.PlainNamed || r == ClosedFamily.Numeric && l == ClosedFamily.PlainNamed)
            return false;
        if (l == ClosedFamily.Array && r == ClosedFamily.Array)
            return AdmitNoCommonArgument(leftElement!, rightElement!) && IsValueFamily(leftElement!) && IsValueFamily(rightElement!);
        return l != r;
    }

    private static bool IsValueFamily(string typeName) =>
        Classify(typeName, out _) is ClosedFamily.Numeric or ClosedFamily.Bool;

    private static ClosedFamily Classify(string typeName, out string? arrayElement)
    {
        arrayElement = null;
        var name = typeName.Trim();
        if (name.StartsWith("global::", StringComparison.Ordinal))
            name = name["global::".Length..];
        if (name.EndsWith('?'))
            name = name[..^1];
        if (name.EndsWith("[]", StringComparison.Ordinal))
        {
            arrayElement = name[..^2];
            return Classify(arrayElement, out _) is ClosedFamily.Numeric or ClosedFamily.Bool or ClosedFamily.String
                ? ClosedFamily.Array
                : ClosedFamily.None;
        }
        if (name.StartsWith("System.", StringComparison.Ordinal))
            name = name["System.".Length..];
        switch (name)
        {
            case "sbyte" or "byte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong"
                or "nint" or "nuint" or "float" or "double" or "decimal" or "char"
                or "SByte" or "Byte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64"
                or "IntPtr" or "UIntPtr" or "Single" or "Double" or "Decimal" or "Char":
                return ClosedFamily.Numeric;
            case "bool" or "Boolean":
                return ClosedFamily.Bool;
            case "string" or "String":
                return ClosedFamily.String;
        }
        // A plain class name: no generic arguments, pointer, tuple or array, not object, not an
        // interface by .NET naming, and outside System (whose types carry conversions and
        // interfaces arrays and strings implement).
        if (name.Length == 0 || name is "object" or "Object" or "dynamic" || typeTextHasStructure(name)
            || typeName.TrimStart().StartsWith("System.", StringComparison.Ordinal)
            || typeName.TrimStart().StartsWith("global::System.", StringComparison.Ordinal)
            || name.EndsWith("NSString", StringComparison.Ordinal))
        {
            return ClosedFamily.None;
        }
        var simple = name[(name.LastIndexOf('.') + 1)..];
        return simple.Length > 1 && simple[0] == 'I' && char.IsUpper(simple[1]) ? ClosedFamily.None : ClosedFamily.PlainNamed;

        static bool typeTextHasStructure(string n) => n.IndexOfAny(['<', '>', '*', '(', ')', ',', '[', ']', ' ']) >= 0;
    }

    /// <summary>
    /// Records the resolution-relevant shape of a projected signature that was just reserved into
    /// <see cref="MethodEnvironment.EmittedProjectedSignatures"/>. A reservation with no recorded
    /// shape is read back as fully-required (no optional parameters), which can only ever make the
    /// check MORE permissive — an unrecorded producer degrades to today's behavior rather than to a
    /// spurious suppression.
    /// </summary>
    internal static void RecordReservation(
        IDictionary<string, int>? reservedShapes, string projectedKey, int requiredCount)
    {
        if (reservedShapes == null || string.IsNullOrEmpty(projectedKey))
            return;
        reservedShapes[projectedKey] = requiredCount;
    }

    /// <summary>
    /// Returns the already-reserved projected key that <paramref name="candidateKey"/> would be
    /// CS0121-ambiguous with, or null when the candidate is safe to write.
    /// </summary>
    internal static string? FindAmbiguousReservation(
        IReadOnlySet<string>? reservedKeys,
        IReadOnlyDictionary<string, int>? reservedShapes,
        string candidateKey,
        int candidateRequiredCount)
    {
        if (reservedKeys == null || reservedKeys.Count == 0 || string.IsNullOrEmpty(candidateKey))
            return null;

        var candidate = ParseKey(candidateKey, candidateRequiredCount);
        // A candidate with no optional parameters cannot be the ambiguous partner of anything
        // (see the corollary in the type doc) — skip the scan entirely.
        if (candidate.RequiredCount >= candidate.ParameterTypes.Count)
            return null;

        foreach (var reservedKey in reservedKeys)
        {
            int reservedRequired;
            if (reservedShapes == null || !reservedShapes.TryGetValue(reservedKey, out reservedRequired))
                reservedRequired = int.MaxValue; // unrecorded ⇒ treated as fully required

            var reserved = ParseKey(reservedKey, reservedRequired);
            if (AreAmbiguous(candidate, reserved))
                return reservedKey;
        }

        return null;
    }

    /// <summary>
    /// How many trailing C# parameters of <paramref name="decl"/> will be emitted as OPTIONAL.
    ///
    /// Mirrors the emitted signature exactly, and must move with it: the signature builder applies
    /// mapped Swift defaults only within the maximal trailing suffix where every defaulted parameter
    /// also has a C#-expressible constant (a defaulted parameter whose expression does not map ends
    /// the suffix), and the async path appends one more optional parameter — the trailing
    /// <c>CancellationToken cancellationToken = default</c> — after all of them.
    /// </summary>
    internal static int CountOptionalTail(MethodDecl decl, ITypeDatabase typeDatabase)
    {
        int optional = CountNaturalOptionalTail(decl, typeDatabase);
        int floor = OverloadDefaultFloor.RequiredFloor(decl, typeDatabase);
        if (floor == 0)
            return optional;
        int arity = decl.IsAccessor ? 0 : decl.CSSignature.Skip(1)
            .Count(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple);
        // The floor never reaches the CancellationToken, which stays optional.
        int asyncTail = decl.IsAsync ? 1 : 0;
        return Math.Min(optional, Math.Max(asyncTail, arity + asyncTail - floor));
    }

    /// <summary>
    /// <see cref="CountOptionalTail"/> before <see cref="OverloadDefaultFloor"/> makes any of an
    /// overlapping member's defaults required: the tail the Swift defaults alone would give.
    /// </summary>
    internal static int CountNaturalOptionalTail(MethodDecl decl, ITypeDatabase typeDatabase)
    {
        int optional = decl.IsAsync ? 1 : 0;

        // Accessors never carry user-facing parameter defaults.
        if (decl.IsAccessor)
            return optional;

        var args = decl.CSSignature.Skip(1)
            .Where(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple)
            .ToList();

        var visibleGenericNames = BaseHandler.CollectVisibleGenericParamNames(decl);
        for (int i = args.Count - 1; i >= 0; i--)
        {
            if (!args[i].HasDefaultArg || args[i].SwiftDefaultExpression == null)
                break;
            var mapped = SwiftDefaultValueMapper.TryMapToCSharpDefault(
                args[i].SwiftDefaultExpression!, args[i].SwiftTypeSpec, typeDatabase, visibleGenericNames);
            if (mapped == null)
                break;
            optional++;
        }

        return optional;
    }

    /// <summary>
    /// Convenience for the common call: how many parameters a caller MUST supply for
    /// <paramref name="decl"/>'s emitted C# signature, derived from the projected key's arity minus
    /// the optional tail. A primary's reservation passes its <paramref name="emissionContext"/>, so an
    /// async SB0008 member records the defaults <see cref="OverloadDefaultFloor.DegradedTrimFloor"/>
    /// made required.
    /// </summary>
    internal static int RequiredCountFor(MethodDecl decl, ITypeDatabase typeDatabase, string projectedKey,
        ModuleEmissionContext? emissionContext = null)
    {
        var shape = ParseKey(projectedKey, int.MaxValue);
        int required = Math.Max(0, shape.ParameterTypes.Count - CountOptionalTail(decl, typeDatabase));
        return Math.Max(required, OverloadDefaultFloor.DegradedTrimFloor(decl, typeDatabase, emissionContext));
    }
}
