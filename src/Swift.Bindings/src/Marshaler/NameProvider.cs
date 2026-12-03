// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.CodeAnalysis.CSharp;

namespace BindingsGeneration;


/// <summary>
/// Represents a generic parameter name mapping.
/// </summary>
/// <param name="TypeParameter">The name of the generic type parameter e.g. T0.</param>
public record struct GenericParameterCSName(string TypeParameter);

/// <summary>
/// The complete set of collision-shaping inputs to <see cref="NameProvider.GetPublicMethodName(in PublicMethodNameContext)"/>.
/// Bundling them into one value means a call site cannot silently drop one (e.g. <see cref="ParentTypeName"/>) —
/// the P1-21 root cause where a fresh name recomputation omitted an axis the authoritative emitted name folds in.
/// Build it from a <see cref="MethodDecl"/> via <see cref="ForMethod"/> so the derivation lives in one place.
/// </summary>
/// <param name="MethodName">The original Swift method name.</param>
/// <param name="IsAsync">Whether the method is async.</param>
/// <param name="HasReturnValue">Whether the method has a non-void return value (drives the noun→"Get" prefix).</param>
/// <param name="PropertyNames">Sibling property names in PascalCase (drives the Foo→FooMethod/WithFoo rename).</param>
/// <param name="IsSelfReturning">Whether the method returns Self (builder/fluent pattern).</param>
/// <param name="ParentTypeName">The enclosing type name (drives the CS0542 parent-name collision rename).</param>
/// <param name="ParameterCount">The parameter count of the Swift declaration the member stands for
/// (drives the "Get" prefix gate). A reduced-arity overload counts its full declaration's
/// parameters, not its own (see <see cref="MethodDecl.NamingDeclaration"/>), so the all-defaults
/// form of <c>serializingData(flag: Bool = true)</c> stays <c>SerializingData()</c> beside
/// <c>SerializingData(bool)</c> rather than reading as a getter <c>GetSerializingData()</c>.</param>
/// <param name="IsMutating">Whether the method is <c>mutating</c> — a mutating method advances/changes
/// state and is therefore not a getter, so it is excluded from the noun→"Get" prefix (e.g. an
/// <c>AsyncIteratorProtocol.next()</c> stays <c>NextAsync</c>, not <c>GetNextAsync</c>).</param>
/// <param name="ParentGenericParameterNames">The declaring type's OWN generic parameter C# names
/// (drives the CS0102 rename: a method `t(duration:)` on <c>AnimationDescription&lt;T&gt;</c>
/// PascalCases to <c>T</c>, identical to the type parameter, which C# rejects as a duplicate
/// definition). Null for non-generic parents and for protocol parents — protocol-interface
/// generic params derive from associated types via a different mapper, and the interface
/// emission sites shape names without this axis.</param>
public readonly record struct PublicMethodNameContext(
    string MethodName,
    bool IsAsync,
    bool HasReturnValue,
    IReadOnlySet<string>? PropertyNames,
    bool IsSelfReturning,
    string? ParentTypeName,
    int ParameterCount,
    bool IsMutating = false,
    IReadOnlySet<string>? ParentGenericParameterNames = null)
{
    /// <summary>
    /// Builds the context from a <see cref="MethodDecl"/> the same way the authoritative emitted name
    /// (<see cref="MethodEnvironment.CSharpMethodName"/>) derives its arguments, so every method-derived
    /// call site shapes the name identically instead of re-deriving the seven args inline (where one can
    /// be dropped). Callers that must diverge from a field do so explicitly via <c>with</c> (e.g. the
    /// protocol-interface key omits <see cref="ParentTypeName"/>).
    /// </summary>
    public static PublicMethodNameContext ForMethod(MethodDecl decl, IReadOnlySet<string>? siblingPropertyNames) => new(
        // The backing-accessor name applies only while the method IS an accessor; an async getter
        // lowered to a public method has been renamed from its property and is named from that.
        MethodName: decl.IsAccessor ? decl.CSharpAccessorNameInput ?? decl.Name : decl.Name,
        IsAsync: decl.IsAsync,
        HasReturnValue: !decl.IsAccessor && decl.CSSignature.Count > 0 && !decl.CSSignature.First().SwiftTypeSpec.IsEmptyTuple,
        PropertyNames: siblingPropertyNames,
        IsSelfReturning: MethodEnvironment.IsSelfReturningMethod(decl),
        ParentTypeName: NameProvider.GetEnclosingTypeCollisionName(decl.ParentDecl as TypeDecl),
        ParameterCount: CountNamingParameters(decl.NamingDeclaration),
        IsMutating: decl.IsMutating,
        ParentGenericParameterNames: GetParentGenericParameterNames(decl.ParentDecl as TypeDecl));

    /// <summary>
    /// The parameters of <paramref name="decl"/>'s own list that a C# signature declares: debug
    /// parameters (<c>#file</c>, <c>#line</c>) are always left to Swift and a Void parameter carries
    /// no value.
    /// </summary>
    internal static int CountNamingParameters(MethodDecl decl) =>
        decl.CSSignature.Skip(1).Count(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple);

    // The declaring type's own generic parameter C# names, projected exactly as the class
    // declaration emits them (GetCSharpGenericParameterName over GetTypeDeclOwnGenericParams) so
    // the CS0102 rename and the emitted `<T>` list can never disagree. Protocol parents are
    // excluded: protocol-interface generic params derive from associated types via
    // MapAssociatedTypeToGenericParam, and the interface emission sites shape names without this
    // axis — deriving it here would rename a requirement the interface never renames (CS0535).
    internal static IReadOnlySet<string>? GetParentGenericParameterNames(TypeDecl? parent)
    {
        if (parent == null || parent is ProtocolDecl || !parent.IsGeneric)
            return null;
        var ownParams = GenericTypeEmitter.GetTypeDeclOwnGenericParams(parent);
        if (ownParams.Count == 0)
            return null;
        return ownParams
            .Select((p, i) => NameProvider.GetCSharpGenericParameterName(p, i))
            .ToHashSet();
    }
}

/// <summary>
/// Provides a merged generic context combining type-level and method-level generic parameters.
/// This avoids C# name collisions when a method inside a generic type also has its own generic params.
/// Swift uses depth-indexed names (τ_0_0 = type-level, τ_1_0 = method-level) so dictionary keys don't collide,
/// but without an offset the C# output names would both be T0.
/// </summary>
public sealed class GenericContext
{
    public Dictionary<string, GenericParameterCSName> Mapping { get; }

    public GenericContext(Dictionary<string, GenericParameterCSName> mapping)
    {
        Mapping = mapping;
    }

    public static GenericContext Empty { get; } = new(new());

    /// <summary>
    /// Build a context for Self-requirement protocols: τ_0_0 → TSelf.
    /// </summary>
    public static GenericContext ForProtocolSelf() =>
        new(new Dictionary<string, GenericParameterCSName>
        {
            ["τ_0_0"] = new GenericParameterCSName("TSelf")
        });

    /// <summary>
    /// Build from a method (uses method's own GenericParameters).
    /// </summary>
    public static GenericContext FromMethod(MethodDecl methodDecl) =>
        new(NameProvider.GetGenericTypeMapping(methodDecl));

    /// <summary>
    /// Build from a type (uses type's GenericParameters).
    /// </summary>
    public static GenericContext FromType(TypeDecl typeDecl) =>
        new(NameProvider.GetGenericTypeMappingForType(typeDecl));

    /// <summary>
    /// Build merged context: type params + method params with offset C# names.
    /// Type params get T0, T1, ...; method-only params continue at T{N}, T{N+1}, ...
    /// Method params that duplicate type params (e.g., when parser copies type params to accessor methods)
    /// are skipped — the type-level mapping takes precedence.
    /// </summary>
    public static GenericContext FromMethodInType(MethodDecl methodDecl, TypeDecl? typeDecl)
    {
        var merged = new Dictionary<string, GenericParameterCSName>();
        int offset = 0;
        if (typeDecl?.IsGeneric == true)
        {
            foreach (var kvp in NameProvider.GetGenericTypeMappingForType(typeDecl))
                merged[kvp.Key] = kvp.Value;
            offset = typeDecl.GenericParameters.Count;
        }
        // Only add method params that are genuinely method-level (not duplicates of type params).
        // The parser copies type generic params to accessor methods, so we must skip those
        // to avoid overwriting τ_0_0 → T0 with τ_0_0 → T1.
        int methodOnlyIndex = 0;
        foreach (var param in methodDecl.GenericParameters)
        {
            if (!merged.ContainsKey(param.TypeName))
            {
                merged[param.TypeName] = new GenericParameterCSName(TypeParameter: NameProvider.GetCSharpGenericParameterName(param, offset + methodOnlyIndex));
                methodOnlyIndex++;
            }
        }
        return new(merged);
    }

    /// <summary>
    /// Tries to resolve a Swift generic parameter name to its C# type name.
    /// </summary>
    public bool TryResolve(string swiftParamName, out string csTypeName)
    {
        if (Mapping.TryGetValue(swiftParamName, out var csName))
        {
            csTypeName = csName.TypeParameter;
            return true;
        }
        csTypeName = "";
        return false;
    }

    public bool IsEmpty => Mapping.Count == 0;
}

/// <summary>
/// Provides methods for generating names.
/// <summary>
///
public static class NameProvider
{
    // Dictionary of Swift property names that need special renaming in C#.
    // Currently empty — historical StoreKit-specific overrides were removed once
    // ApplyNestedTypeRenames' kind-aware suffix cascade covered the same collisions.
    // Left in place as an extension point for any future unavoidable one-off renames.
    private static readonly Dictionary<string, string> PropertyNameMappings = new();

    /// <summary>
    /// Converts a camelCase or SCREAMING_CASE string to PascalCase.
    /// </summary>
    /// <param name="camelCase">The string to convert.</param>
    /// <returns>The PascalCase string.</returns>
    public static string ToPascalCase(string camelCase)
    {
        if (string.IsNullOrEmpty(camelCase))
            return camelCase;

        // Strip any remaining backticks (belt+suspenders — parser also strips them)
        camelCase = camelCase.Replace("`", "");
        if (string.IsNullOrEmpty(camelCase))
            return "_";

        // Sanitize characters that are invalid in C# identifiers (emoji, symbols, etc.)
        camelCase = SanitizeIdentifierChars(camelCase);
        if (string.IsNullOrEmpty(camelCase))
            return "_";

        // SCREAMING_CASE → PascalCase (e.g., "CAMERA_DIRECTION" → "CameraDirection")
        if (IsScreamingCase(camelCase))
            return ScreamingCaseToPascalCase(camelCase);

        // Already PascalCase
        if (char.IsUpper(camelCase[0]))
            return camelCase;

        return char.ToUpperInvariant(camelCase[0]) + camelCase.Substring(1);
    }

    /// <summary>
    /// Replaces characters that are invalid in C# identifiers with underscores.
    /// Valid C# identifier characters: letters, digits, and underscores.
    /// Unicode letters (e.g., CJK characters) are allowed by C#, but emoji and
    /// other non-letter/non-digit Unicode characters are not.
    /// </summary>
    public static string SanitizeIdentifierChars(string name)
    {
        bool needsSanitization = false;
        foreach (var c in name)
        {
            if (!char.IsLetterOrDigit(c) && c != '_')
            {
                needsSanitization = true;
                break;
            }
        }

        if (!needsSanitization)
            return name;

        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c) || c == '_')
                sb.Append(c);
            else
                sb.Append('_');
        }

        var result = sb.ToString();

        // Ensure starts with letter or underscore
        if (result.Length > 0 && char.IsDigit(result[0]))
            result = "_" + result;

        return result;
    }

    /// <summary>
    /// Detects SCREAMING_CASE: 2+ chars, all uppercase letters/digits/underscores, at least one letter.
    /// </summary>
    private static bool IsScreamingCase(string s)
    {
        if (s.Length < 2) return false;
        bool hasLetter = false;
        foreach (var c in s)
        {
            if (char.IsLetter(c))
            {
                if (!char.IsUpper(c)) return false;
                hasLetter = true;
            }
            else if (c != '_' && !char.IsDigit(c))
            {
                return false;
            }
        }
        return hasLetter;
    }

    /// <summary>
    /// Converts SCREAMING_CASE to PascalCase by splitting on underscores and title-casing each segment.
    /// <para>
    /// Pure-letter word segments are title-cased and their underscore joins collapse
    /// (<c>CAMERA_DIRECTION</c> → <c>CameraDirection</c>). A segment carrying a digit is treated as an
    /// acronym/designator and preserved verbatim rather than lower-cased into an unreadable form
    /// (<c>SHA3</c> stays <c>SHA3</c>, not <c>Sha3</c>; <c>MP3</c> stays <c>MP3</c>, not <c>Mp3</c>).
    /// The underscore boundary between two adjacent digit-bearing designators is preserved so the
    /// emitted identifier matches the original Swift name (<c>SHA3_256</c> → <c>SHA3_256</c>,
    /// <c>X9_63</c> → <c>X9_63</c>); an underscore adjacent to a pure-letter word still collapses
    /// (<c>MAX_SIZE_2</c> → <c>MaxSize2</c>).
    /// </para>
    /// </summary>
    private static string ScreamingCaseToPascalCase(string s)
    {
        var parts = s.Split('_', StringSplitOptions.RemoveEmptyEntries);
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            bool partHasDigit = HasDigit(part);
            // Keep the separating underscore only between two digit-bearing designator segments
            // so digit-boundary names (SHA3_256) survive; drop it for ordinary word joins.
            if (i > 0 && partHasDigit && HasDigit(parts[i - 1]))
                sb.Append('_');
            if (partHasDigit)
            {
                // Digit-bearing acronym/designator — preserve verbatim (SHA3, 256, MP3).
                sb.Append(part);
            }
            else
            {
                sb.Append(char.ToUpperInvariant(part[0]));
                if (part.Length > 1)
                    sb.Append(part.Substring(1).ToLowerInvariant());
            }
        }
        return sb.ToString();
    }

    /// <summary>Returns true if the string contains at least one decimal digit.</summary>
    private static bool HasDigit(string s)
    {
        foreach (var c in s)
            if (char.IsDigit(c)) return true;
        return false;
    }

    /// <summary>
    /// Converts a type name segment to PascalCase for C# output.
    /// Only converts true SCREAMING_CASE names (with underscores and multi-letter segments,
    /// e.g. THING_KEY → ThingKey) and camelCase names (starts lowercase, e.g. pixelFormat → PixelFormat).
    /// Leaves abbreviations and short patterns unchanged (e.g. URL, F9S1, F0_S1).
    /// </summary>
    public static string ToPascalCaseForTypeName(string segment)
    {
        if (string.IsNullOrEmpty(segment))
            return segment;
        // Has underscores → convert only if it's true SCREAMING_CASE (not abbreviation patterns like F0_S1)
        if (segment.Contains('_') && HasMultiLetterUpperSegment(segment))
            return ToPascalCase(segment);
        // Starts lowercase → camelCase, capitalize first letter
        if (char.IsLower(segment[0]))
            return ToPascalCase(segment);
        // Already PascalCase, abbreviation (URL, F9S1), or short pattern (F0_S1) → leave unchanged
        return segment;
    }

    /// <summary>
    /// The leaf C# declares a type under before any collision rename: the type-name PascalCase of
    /// its Swift spelling. A type whose Swift name is a C# keyword is held as <c>_event</c>
    /// (<see cref="SwiftDeclSpelling"/>) but registered and declared as <c>Event</c>, and a
    /// lowercase Swift type (<c>struct vec</c>) is declared <c>Vec</c>; every check of a member
    /// name against its type's name has to read this, not the stored <see cref="BaseDecl.Name"/>.
    /// For an ordinary PascalCase Swift type it is the stored name unchanged. A rename applied by
    /// the nested-type or case-only pre-passes lives on the type record, not here.
    /// </summary>
    public static string GetNaturalTypeLeafName(TypeDecl typeDecl)
        => ToPascalCaseForTypeName(SwiftDeclSpelling.SwiftSpelledName(typeDecl));

    /// <summary>
    /// Names a type-side rename of <paramref name="typeDecl"/> must not give it: the C# names its
    /// own members project to (CS0542, a member named like its enclosing type), and the natural and
    /// emitted leaves of its emitted nested types (a nested type renamed off the type's own name). A member keeps its name when its type is renamed (the
    /// member-side enclosing-type rule reads the natural leaf), so the rename has to step around
    /// it. Deliberately a superset: a method contributes its PascalCase base name whether or not
    /// the name shaping later prefixes it, and an unemittable member still counts. Reserving a
    /// name nothing emits only costs the rename a numeric step; missing one is a CS0542.
    /// <c>@_spi</c> declarations are excluded: they are not emitted, so they cannot collide, and
    /// one a newer SDK adds must not move a name an older copy shipped. The exception is an
    /// <c>@_spi</c> enum case the enum's projection still emits as a member
    /// (<see cref="EmitsSpiCaseAsMember"/>).
    /// </summary>
    public static HashSet<string> GetTypeRenameExclusions(TypeDecl typeDecl, ITypeDatabase typeDatabase)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var nested in typeDecl.Types)
        {
            if (!nested.IsSpiProtected)
            {
                names.Add(GetNaturalTypeLeafName(nested));
                names.Add(GetRegisteredNestedTypeLeafName(nested, typeDatabase));
            }
        }
        foreach (var property in typeDecl.Properties)
        {
            if (!property.IsSpiProtected)
                names.Add(GetPropertyName(property, typeDecl));
        }
        foreach (var method in typeDecl.Methods)
        {
            if (!method.IsSpiProtected && !method.IsConstructor && method.Name.Length > 0)
                names.Add(ToPascalCase(method.Name));
        }
        if (typeDecl is EnumDecl enumDecl)
        {
            // A case emits under its case-only-disambiguated name (`AudioKind2`), not its plain
            // PascalCase, so the exclusion holds the name the case actually takes.
            var caseNameMap = ComputeCaseNameMap(enumDecl.Cases);
            foreach (var enumCase in CasesEmittingMembers(enumDecl, typeDatabase))
                names.Add(GetCaseName(enumCase, caseNameMap));
        }
        return names;
    }

    /// <summary>
    /// Whether an <c>@_spi</c> case of <paramref name="enumDecl"/> still emits a member of the C#
    /// type. A simple enum (a C# <c>enum</c>) skips it. An enum projected as a class emits every
    /// payload case's factory, and a payload-free case unless the RawRepresentable surface, which
    /// skips SPI cases, carries it; the enum-tag path emits every one.
    /// </summary>
    private static bool EmitsSpiCaseAsMember(EnumDecl enumDecl, EnumCaseDecl enumCase, bool simpleEnum)
        => !simpleEnum && (enumCase.HasAssociatedValues || !enumDecl.IsRawRepresentable);

    /// <summary>
    /// The cases of <paramref name="enumDecl"/> that emit a member of its C# type, and so hold a name
    /// a sibling member must step around: every case but one unavailable on the binding's platform
    /// and an <c>@_spi</c> case the projection skips (<see cref="EmitsSpiCaseAsMember"/>).
    /// </summary>
    public static IEnumerable<EnumCaseDecl> CasesEmittingMembers(EnumDecl enumDecl, ITypeDatabase typeDatabase)
    {
        var simpleEnum = IsSimpleEnumRecord(enumDecl, typeDatabase);
        return enumDecl.Cases.Where(c => !c.IsUnavailable && (!c.IsSpiProtected || EmitsSpiCaseAsMember(enumDecl, c, simpleEnum)));
    }

    /// <summary>
    /// The name a member of <paramref name="containingType"/> must not take (CS0542, a member named
    /// like its enclosing type): the type's natural C# leaf (<see cref="GetNaturalTypeLeafName"/>).
    /// A protocol keeps its stored name: it projects as <c>I{Name}</c>, so its members cannot
    /// collide with it, and the rule only ever applied to it as written.
    /// </summary>
    public static string? GetEnclosingTypeCollisionName(TypeDecl? containingType) => containingType switch
    {
        null => null,
        ProtocolDecl protocolDecl => protocolDecl.Name,
        _ => GetNaturalTypeLeafName(containingType),
    };

    /// <summary>
    /// The leaf C# declares <paramref name="nestedType"/> under inside its container's C# type,
    /// after every type rename so far: its registered leaf when its record places it directly
    /// inside the container's record, otherwise (no record, or a nested type the projection lifts
    /// out of its container) its natural leaf.
    /// </summary>
    internal static string GetRegisteredNestedTypeLeafName(TypeDecl nestedType, ITypeDatabase? typeDatabase)
    {
        if (typeDatabase == null || nestedType.ParentDecl is not TypeDecl container
            || !typeDatabase.TryGetTypeRecord(nestedType.SwiftTypeName, out var record)
            || !typeDatabase.TryGetTypeRecord(container.SwiftTypeName, out var containerRecord))
            return GetNaturalTypeLeafName(nestedType);
        var name = record.CSharpTypeName.Name;
        var prefix = containerRecord.CSharpTypeName.Name + ".";
        return name.StartsWith(prefix, StringComparison.Ordinal) && name.IndexOf('.', prefix.Length) < 0
            ? name.Substring(prefix.Length)
            : GetNaturalTypeLeafName(nestedType);
    }

    /// <summary>
    /// Returns the emitted C# leaf name of a nested type for member-collision detection — the
    /// renamed name when the nested-type-rename pre-pass disambiguated it (e.g. a sibling `entry`
    /// property forced <c>Entry</c> → <c>EntryInfo</c>, or <c>Format</c> → <c>FormatKind</c>),
    /// otherwise the natural PascalCase leaf. Method/subscript collision sets must reserve THIS
    /// name, not the raw Swift-name PascalCase: after a rename the C# type is <c>EntryInfo</c>, so a
    /// sibling method projecting to <c>EntryInfo</c> (from <c>entryInfo()</c>) — not one projecting
    /// to <c>Entry</c> — is the CS0102 duplicate that must force the method to <c>EntryInfoMethod</c>.
    /// Behavior-preserving for non-renamed types: the override fires only when the registered C#
    /// leaf actually differs from the natural type-name PascalCase, so a non-renamed type's
    /// collision name stays exactly the <see cref="ToPascalCase(string)"/> it has always been.
    /// </summary>
    internal static string GetEmittedNestedTypeLeafName(TypeDecl nestedType, ITypeDatabase? typeDatabase)
    {
        if (typeDatabase != null
            && typeDatabase.TryGetTypeRecord(nestedType.SwiftTypeName, out var record))
        {
            var csName = record.CSharpTypeName.Name;
            var lastDot = csName.LastIndexOf('.');
            var leaf = lastDot >= 0 ? csName.Substring(lastDot + 1) : csName;
            if (leaf != GetNaturalTypeLeafName(nestedType))
                return leaf;
        }
        return ToPascalCase(SwiftDeclSpelling.SwiftSpelledName(nestedType));
    }

    /// <summary>
    /// Returns true if any underscore-separated segment has 2+ consecutive uppercase letters.
    /// This distinguishes true SCREAMING_CASE (THING_KEY → segments with multi-letter words)
    /// from abbreviation patterns (F0_S1 → segments with single letters + digits).
    /// </summary>
    private static bool HasMultiLetterUpperSegment(string s)
    {
        foreach (var part in s.Split('_', StringSplitOptions.RemoveEmptyEntries))
        {
            int consecutiveUpperLetters = 0;
            foreach (var c in part)
            {
                if (char.IsUpper(c))
                {
                    consecutiveUpperLetters++;
                    if (consecutiveUpperLetters >= 2) return true;
                }
                else
                    consecutiveUpperLetters = 0;
            }
        }
        return false;
    }

    /// <summary>
    /// Provides the name of the PInvoke method.
    /// Uses a hash of the mangled name to ensure uniqueness for method overloads
    /// that have different Swift parameter types but marshal to the same C# types.
    /// </summary>
    /// <param name="methodDecl">The method declaration.</param>
    /// <returns>The name of the PInvoke method.</returns>
    public static string GetPInvokeName(MethodDecl methodDecl)
        => GetPInvokeName(methodDecl.MangledName, methodDecl);

    /// <summary>
    /// AF13 (Finding 13): hashes an explicit <paramref name="baseSymbol"/> (the promoted emission
    /// symbol) instead of the decl's <see cref="MethodDecl.MangledName"/>, so the C# extern method
    /// name stays keyed on the wrapper symbol that disambiguates overloads while the decl keeps its
    /// immutable silgen symbol. Callers with a <c>MethodEnvironment</c> pass <c>env.EmissionSymbol</c>.
    /// </summary>
    public static string GetPInvokeName(string baseSymbol, MethodDecl methodDecl)
    {
        // Use last 8 chars of mangled name hash to disambiguate overloads
        // whose parameters marshal to the same C# types (e.g., URL and ImageRequest both become SafeHandle)
        var mangledHash = EmitterUtility.DeterministicHash8(baseSymbol);
        // Sanitize the method name: strip backticks (Swift keyword escaping) and
        // invalid C# identifier chars (emoji like 🚫 used in ObjC compatibility shims)
        var sanitizedName = SanitizeIdentifierChars(methodDecl.Name.Replace("`", ""));
        if (string.IsNullOrEmpty(sanitizedName))
            sanitizedName = "unnamed";
        return $"PInvoke_{sanitizedName}_{mangledHash}";
    }


    /// <summary>
    /// Provides the mangled name of the PInvoke method.
    /// </summary>
    /// <param name="methodDecl">The method declaration.</param>
    /// <returns>The mangled name of the PInvoke method.</returns>
    public static string GetMangledName(MethodDecl methodDecl)
        => GetMangledName(methodDecl.MangledName, methodDecl);

    /// <summary>
    /// AF13 (Finding 13): the suffix-ladder reconstruction over an explicit <paramref name="baseSymbol"/>
    /// (the promoted emission symbol) rather than the decl's <see cref="MethodDecl.MangledName"/>, so
    /// callers can source the base from <c>MethodEnvironment.EmissionSymbol</c> while the decl keeps its
    /// immutable silgen symbol. The wrapper-kind flags that select which suffix applies stay on the decl.
    /// <see cref="GetMangledName(MethodDecl)"/> is the (silgen-base) special case.
    /// </summary>
    public static string GetMangledName(string baseSymbol, MethodDecl methodDecl)
    {
        if (methodDecl.IsAsync)
            return $"{baseSymbol}_async";

        // Opaque return types (some Protocol) need a @_silgen_name wrapper with a unique symbol
        // to avoid self-recursion when the wrapper calls the original function.
        // When a @_cdecl wrapper handles the return (boxing `some Protocol` → `any Protocol`),
        // the base symbol already points to the @_cdecl symbol — no suffix needed.
        if (methodDecl.CSSignature.Count > 0 &&
            methodDecl.CSSignature.First().SwiftTypeSpec is ProtocolListTypeSpec { IsOpaque: true } &&
            !methodDecl.UsesCdeclMethodWrapper && !methodDecl.UsesCdeclPropertyWrapper)
            return $"{baseSymbol}_opaque";

        // Optional pointer wrappers need a unique symbol because the wrapper function takes
        // UnsafeRawPointer where the original takes Optional<String> by value.
        if (methodDecl.HasOptionalPointerWrapper)
            return $"{baseSymbol}_optbuf";

        // Closure Cdecl wrappers need a unique symbol because the wrapper function has
        // different parameter types (UnsafeMutableRawPointer pairs) than the original
        // Swift function (native closure types). @_silgen_name with the original symbol
        // would cause a function type mismatch error.
        if (methodDecl.HasClosureCdeclWrapper)
            return $"{baseSymbol}_cdecl";

        // Generic closure bridge wrappers specialize T=UnsafeMutableRawPointer and use
        // cdecl callback pairs, requiring a unique symbol distinct from the original.
        if (methodDecl.HasGenericClosureBridge)
            return $"{baseSymbol}_XC";

        return baseSymbol;
    }

    /// <summary>
    /// Provides the name of the interface based on a protocol name.
    /// </summary>
    /// <param name="protocolName">The protocol name.</param>
    /// <param name="typeName">The C# type name including generic parameters (used by Equatable).</param>
    /// <param name="moduleName">The protocol's source module.</param>
    /// <param name="currentModuleName">
    /// The consumer module emitting the reference. When supplied and different from
    /// <paramref name="moduleName"/>, the result is qualified with the protocol's namespace
    /// so cross-module protocol references (e.g. RealityKit referring to RealityFoundation.IEvent)
    /// resolve through the C# namespace path that matches how cross-module classes are emitted.
    /// </param>
    /// <returns>The name of the interface.</returns>
    public static string GetInterfaceName(string protocolName, string typeName = "", string moduleName = "", string currentModuleName = "")
    {
        var specialCases = new Dictionary<string, string>
        {
            { "Equatable", $"IEquatable<{typeName}>" },
        };

        if (specialCases.TryGetValue(protocolName, out var specialCase))
            return specialCase;

        // Runtime-defined interfaces keep the ISwift prefix — these are hardcoded
        // in src/Swift.Runtime/ and not generated by the binding generator.
        // Only apply for Swift stdlib protocols; user-defined protocols with the same
        // name (e.g., "Collection" in a custom module) get the standard I prefix.
        if (_runtimeProtocols.Contains(protocolName) &&
            (string.IsNullOrEmpty(moduleName) || moduleName == "Swift"))
            return $"ISwift{protocolName}";

        // Avoid collision with well-known System namespace interfaces (e.g., System.IDisposable).
        // Unlike _runtimeProtocols these are generator-emitted, not runtime-defined,
        // so no module gate — the collision applies regardless of source module.
        if (_systemCollisionNames.Contains(protocolName))
            return $"ISwift{protocolName}";

        // Apply the I prefix to the LEAF component only. For a nested protocol like
        // `Parent.Nested` (the parent path lands here as `Parent.Nested`), the C# nested
        // layout is `Parent.INested` —
        // the parent type names stay un-prefixed and the I attaches to the protocol's
        // leaf name. Without this, `I + Parent.Nested` produces the nonexistent type `IParent.Nested`.
        var lastDot = protocolName.LastIndexOf('.');
        var interfaceName = lastDot >= 0
            ? protocolName.Substring(0, lastDot + 1) + "I" + protocolName.Substring(lastDot + 1)
            : $"I{protocolName}";

        // Cross-module qualification: when a binding references a protocol declared in another
        // module (umbrella re-export, dep DB), the bare `IFoo` is unresolvable in C#. Mirror
        // the cross-module namespace path that classes/structs already follow.
        // Swift stdlib is brought in via `using Swift;` so it never needs explicit qualification.
        if (!string.IsNullOrEmpty(moduleName) &&
            !string.IsNullOrEmpty(currentModuleName) &&
            moduleName != currentModuleName &&
            moduleName != "Swift")
        {
            return $"{moduleName}.{interfaceName}";
        }

        return interfaceName;
    }

    /// <summary>
    /// Converts a Swift sugared generic parameter name to idiomatic C#.
    /// "T" → "T", "U" → "TU", "Key" → "TKey", "Element" → "TElement", etc.
    /// Falls back to "T{index}" for τ_N_M names (no sugared sig available).
    /// </summary>
    public static string GetCSharpGenericParameterName(GenericArgumentDecl param, int index)
    {
        var sugared = param.SugaredTypeName;
        if (string.IsNullOrEmpty(sugared) || sugared.StartsWith("τ_", StringComparison.Ordinal))
            return $"T{index}";
        // Single uppercase letter: use as-is (T, U, V, W — standard C# convention)
        if (sugared.Length == 1 && char.IsUpper(sugared[0]))
            return sugared;
        // Multi-character: prefix with T (Key → TKey, Element → TElement)
        return $"T{sugared}";
    }

    /// <summary>
    /// Provides the mapping of generic type parameters.
    /// </summary>
    /// <param name="methodDecl">The method declaration.</param>
    /// <returns>The mapping of generic type parameters.</returns>
    public static Dictionary<string, GenericParameterCSName> GetGenericTypeMapping(MethodDecl methodDecl) =>
        methodDecl.GenericParameters
            .Select((param, i) => (param, i))
            .ToDictionary(x => x.param.TypeName, x => new GenericParameterCSName(
                TypeParameter: GetCSharpGenericParameterName(x.param, x.i)
            ));

    /// <summary>
    /// Provides the mapping of generic type parameters for a type declaration.
    /// </summary>
    /// <param name="typeDecl">The type declaration.</param>
    /// <returns>The mapping of generic type parameters.</returns>
    public static Dictionary<string, GenericParameterCSName> GetGenericTypeMappingForType(TypeDecl typeDecl) =>
        typeDecl.GenericParameters
            .Select((param, i) => (param, i))
            .ToDictionary(x => x.param.TypeName, x => new GenericParameterCSName(
                TypeParameter: GetCSharpGenericParameterName(x.param, x.i)
            ));

    /// <summary>
    /// Gets the C# parameter name for an argument declaration.
    /// Prefers the internal Swift name (PrivateName) from swiftinterface data.
    /// For generated names (arg0, arg1), derives a meaningful name from the type.
    ///
    /// Uses @ verbatim identifiers for C# keywords (e.g., @event, @string).
    /// This is safe in string interpolation: $"{name}Handle" produces "@eventHandle"
    /// which is a valid C# identifier (redundant @ is harmless).
    /// </summary>
    /// <param name="arg">The argument declaration.</param>
    /// <returns>A valid C# parameter name.</returns>
    public static string GetCSharpParameterName(ArgumentDecl arg) =>
        // If a deduplicated name has been precomputed, use it
        arg.CSharpName ?? UndeduplicatedParameterName(arg);

    /// <summary>
    /// The C# names <see cref="DeduplicateParameterNames"/> gives these parameters, computed without
    /// storing them, for a reader that must see a declaration's emitted names before the declaration
    /// is emitted.
    /// </summary>
    internal static IReadOnlyList<string> PlanDeduplicatedParameterNames(IEnumerable<ArgumentDecl> parameters)
    {
        var names = new List<string>();
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var arg in parameters)
        {
            var baseName = UndeduplicatedParameterName(arg);
            var name = baseName;
            for (int suffix = 2; !usedNames.Add(name); suffix++)
                name = $"{baseName}{suffix}";
            names.Add(name);
        }
        return names;
    }

    /// <summary>A parameter's C# name before deduplication against its siblings.</summary>
    private static string UndeduplicatedParameterName(ArgumentDecl arg)
    {
        // 1. If PrivateName is populated, prefer it (internal Swift name from swiftinterface).
        //    Treat a literal "_" PrivateName as not-set: Swift's `_` is the
        //    "no internal name" marker, not a usable identifier. Falling
        //    through lets the external label or role-derived name win and
        //    avoids emitting the discard-pattern symbol as a C# parameter.
        if (!string.IsNullOrEmpty(arg.PrivateName) && arg.PrivateName != "_")
            return SanitizeForCSharp(arg.PrivateName);

        // Swift unnamed parameter labels can arrive as literal "_" and should be
        // converted to an identifier that can be deduplicated.
        if (arg.Name == "_")
        {
            var derived = DeriveParameterNameFromType(arg.SwiftTypeSpec);
            return derived ?? "param";
        }

        // 2. If Name is a generated name (arg0, arg1), derive from the type
        if (IsGeneratedArgName(arg.Name))
        {
            var derived = DeriveParameterNameFromType(arg.SwiftTypeSpec);
            if (derived != null)
            {
                // Append index suffix for arg1+ to reduce collision risk
                var argIndex = arg.Name.Substring(3);
                return argIndex == "0" ? derived : $"{derived}{argIndex}";
            }
            return arg.Name;
        }

        // 3. Handle keyword-escaped names from the parser (_object, _event, _string)
        if (arg.Name.Length > 1 && arg.Name[0] == '_' && IsCSharpKeyword(arg.Name.Substring(1)))
        {
            // "value" is a contextual keyword — safe as parameter name
            if (arg.Name == "_value")
                return "value";

            // Use @ verbatim identifier for C# keywords.
            // @event, @string, @object are valid C# parameter names and
            // work in all reference positions. For derived variable names
            // (e.g., __{name}Swift), use StripVerbatimPrefix to get the bare name.
            return $"@{arg.Name.Substring(1)}";
        }

        return arg.Name;
    }

    /// <summary>
    /// Pre-computes deduplicated C# parameter names for all arguments in a method.
    /// When two parameters normalize to the same name, appends numeric suffixes (value, value2, value3).
    /// Stores results in ArgumentDecl.CSharpName so all consumers see consistent names.
    /// </summary>
    /// <param name="arguments">The method's CSSignature (first element is return type, skipped).</param>
    public static void DeduplicateParameterNames(IList<ArgumentDecl> arguments)
    {
        DeduplicateParameterNamesCore(arguments.Skip(1));
    }

    /// <summary>
    /// Pre-computes deduplicated C# parameter names for parameter-only lists (no return slot).
    /// </summary>
    public static void DeduplicateParameterNamesForParameterList(IEnumerable<ArgumentDecl> parameters)
    {
        DeduplicateParameterNamesCore(parameters);
    }

    private static void DeduplicateParameterNamesCore(IEnumerable<ArgumentDecl> parameters)
    {
        var materialized = parameters as IList<ArgumentDecl> ?? parameters.ToList();
        var names = PlanDeduplicatedParameterNames(materialized);
        for (int i = 0; i < materialized.Count; i++)
        {
            materialized[i].CSharpName = names[i];
            materialized[i].MarshallingBaseName = null;
        }

        AssignMarshallingBaseNames(materialized);
    }

    /// <summary>
    /// Resolves each parameter's <see cref="ArgumentDecl.MarshallingBaseName"/> — the identifier the
    /// emitters suffix when naming that parameter's generated scratch locals.
    /// <para>
    /// Deduplication above only compares parameters against each other. It cannot see the other half
    /// of the wrapper body's identifier space: the locals the marshalling paths derive from ONE
    /// parameter's name by appending a suffix (<c>{p}Buffer</c>, <c>{p}Swift</c>, <c>{p}Handle</c>,
    /// <c>{p}NSArray</c>, <c>{p}Converted</c>, …). Those land in the same scope as the parameters, so
    /// a signature whose second parameter is named exactly like the first parameter's scratch local
    /// redeclares it and the emitted C# does not compile.
    /// </para>
    /// <para>
    /// Rather than enumerate the suffix vocabulary — it is large, spread across every projection and
    /// wrapper emitter, and grows — the test is structural: a sibling name that extends this
    /// parameter's name and continues with an upper-case letter or an underscore is exactly the shape
    /// a derived local takes, so this parameter's derived names are moved aside. The escaped base must
    /// itself clear the same test, so escaping cannot manufacture a new collision.
    /// </para>
    /// </summary>
    private static void AssignMarshallingBaseNames(IList<ArgumentDecl> parameters)
    {
        var names = new List<string>(parameters.Count);
        foreach (var arg in parameters)
        {
            var name = GetCSharpParameterName(arg);
            if (!string.IsNullOrEmpty(name))
                names.Add(StripVerbatimPrefix(name));
        }

        foreach (var arg in parameters)
            arg.MarshallingBaseName = ResolveMarshallingBaseName(GetCSharpParameterName(arg), names);
    }

    /// <summary>
    /// Returns <paramref name="csName"/> unchanged unless one of <paramref name="siblingNames"/> is
    /// spelled like a scratch local derived from it, in which case an escaped base is returned.
    /// Pure in its inputs, so every phase re-derives the same answer without shared state.
    /// </summary>
    internal static string ResolveMarshallingBaseName(string csName, IReadOnlyList<string> siblingNames)
    {
        if (string.IsNullOrEmpty(csName))
            return csName;

        var bare = StripVerbatimPrefix(csName);
        if (!IsShadowedByDerivedLocal(bare, siblingNames))
            return csName;

        var candidate = "__" + bare;
        for (var suffix = 2; ; suffix++)
        {
            if (!siblingNames.Contains(candidate, StringComparer.Ordinal) &&
                !IsShadowedByDerivedLocal(candidate, siblingNames))
            {
                return candidate;
            }
            candidate = $"__{bare}{suffix}";
        }
    }

    /// <summary>
    /// True when some sibling parameter name extends <paramref name="bare"/> and continues with the
    /// upper-case letter or underscore every generated suffix starts with — i.e. that sibling already
    /// occupies an identifier a scratch local derived from this parameter would want.
    /// </summary>
    private static bool IsShadowedByDerivedLocal(string bare, IReadOnlyList<string> siblingNames)
    {
        foreach (var sibling in siblingNames)
        {
            if (sibling.Length <= bare.Length || !sibling.StartsWith(bare, StringComparison.Ordinal))
                continue;

            var continuation = sibling[bare.Length];
            if (char.IsUpper(continuation) || continuation == '_')
                return true;
        }

        return false;
    }

    /// <summary>
    /// The identifier emitters suffix when naming a scratch local derived from this parameter.
    /// Falls back to the plain C# parameter name for arguments that never went through the
    /// deduplication pass (helper paths that build an ArgumentDecl inline).
    /// </summary>
    public static string GetMarshallingBaseName(ArgumentDecl arg)
        => arg.MarshallingBaseName ?? GetCSharpParameterName(arg);

    /// <summary>
    /// Name of the cancellation token an asynchronous member carries as the trailing parameter of
    /// its own emitted signature. That parameter is added by the emitter rather than declared by
    /// the Swift signature, so a Swift parameter spelling it the same way would put two parameters
    /// of one name on the member — a declaration error, and one that stops the whole compilation
    /// before any method body is bound, hiding every other diagnostic in it. Resolving the added
    /// name (never the user's) against the parameters already on the signature keeps them distinct;
    /// with no collision the plain spelling comes back, so emitted signatures are unchanged.
    /// <para>Both spellings of each parameter are reserved. When a sibling shadows one of a
    /// parameter's derived locals the body opens with a <c>ref</c> alias under the escaped
    /// marshalling base, and that alias is a live identifier in the same scope as the added
    /// token — so resolving against the public names alone could hand the token the very name the
    /// alias holds.</para>
    /// </summary>
    public static string ResolveCancellationTokenName(MethodDecl method)
        => new SyntheticNameScope(GetEmittedParameterNames(method)).Reserve("cancellationToken");

    /// <summary>
    /// Every identifier a member's parameters occupy in its emitted body — the projected C# name of
    /// each parameter the member actually emits, plus the marshalling base name that names its
    /// scratch locals (and, when the two differ, a <c>ref</c> alias local). Declared parameters the
    /// signature builders drop (compiler-supplied debug arguments and zero-sized <c>()</c>
    /// parameters) contribute neither.
    /// </summary>
    internal static IEnumerable<string> GetEmittedParameterNames(MethodDecl method)
        => method.CSSignature.Skip(1)
            .Where(p => !DefaultParameterOverloadEmitter.IsDebugParameter(p) && !p.SwiftTypeSpec.IsEmptyTuple)
            .SelectMany(p => new[] { GetCSharpParameterName(p), GetMarshallingBaseName(p) });

    /// <summary>
    /// The suffixes the marshalling emitters append to a parameter's name to spell the scratch
    /// locals that parameter spawns in the wrapper body — <c>{param}Ptr</c> for a pinned pointer,
    /// <c>{param}Buffer</c> for a payload copy, and so on. Nothing consults this list at the sites
    /// that write those locals; they are string-composed there and read back the same way. It exists
    /// so the synthetic-local scope can know which identifiers the parameters will occupy before it
    /// resolves names of its own.
    /// <para>
    /// It is deliberately an over-approximation: a parameter contributes every suffix here whether
    /// or not its type actually allocates that local. Over-reserving costs nothing — the synthetic
    /// spelling only moves when it would have collided, and a spelling nothing claims comes back
    /// unchanged. Under-approximating is what fails, and fails as a redeclaration error in the
    /// emitted C#. Suffixes the generated code prefixes with <c>_</c> or <c>__</c> are absent on
    /// purpose: those cannot collide with an unprefixed synthetic in the first place.
    /// </para>
    /// </summary>
    private static readonly string[] _parameterDerivedLocalSuffixes =
    {
        "Box", "Buf", "Buffer", "Bytes", "Closure", "Constant", "Container", "Context",
        "CopyBuffer", "CopyBufferWrapper", "Disposable", "FuncPtr", "Handle", "Heap",
        "HeapBuffer", "KeepAlive", "Len", "Metadata", "NonCopyablePayload", "NonCopyablePin",
        "Owns", "Pin", "PinnedPtr", "Ptr", "SelfPtr", "Span", "StartFunc", "Swift",
        "SwiftTemp", "Transferred", "TupleMeta", "Utf8Len", "Utf8Ptr", "Val",
    };

    /// <summary>
    /// How many indexed <c>{param}Container{i}</c> locals one parameter is credited with. The
    /// existential-container emitters index a container per composed protocol, so the count is a
    /// property of the parameter's type rather than a constant; this is a ceiling generous enough to
    /// cover the compositions the marshaler admits at all.
    /// </summary>
    private const int ParameterDerivedIndexedLocalCeiling = 8;

    /// <summary>
    /// Every identifier the member's parameters will occupy in its emitted body once the marshalling
    /// emitters have spelled their derived locals — <c>{param}{suffix}</c> over
    /// <see cref="_parameterDerivedLocalSuffixes"/>, under both spellings of each parameter.
    /// <para>
    /// This is the other half of what a synthetic local has to avoid. The parameter's own name is not
    /// enough: a parameter named <c>result</c> spells <c>resultPtr</c>, which is also the preferred
    /// spelling of the indirect-result buffer, and the two land in one method body. Neither side can
    /// resolve that at its own emission site — the derived local is composed and read back as a bare
    /// string by the signature builder, so it is the SYNTHETIC name that has to move, which it can
    /// only do if the scope was told about the derived family up front.
    /// </para>
    /// </summary>
    internal static IEnumerable<string> GetParameterDerivedLocalNames(MethodDecl method)
    {
        foreach (var name in GetEmittedParameterNames(method))
        {
            if (string.IsNullOrEmpty(name))
                continue;

            var bare = StripVerbatimPrefix(name);
            foreach (var suffix in _parameterDerivedLocalSuffixes)
                yield return bare + suffix;

            for (var i = 0; i < ParameterDerivedIndexedLocalCeiling; i++)
                yield return $"{bare}Container{i}";
        }
    }

    /// <summary>
    /// Derives a meaningful parameter name from a Swift type specification.
    /// Strips module prefixes and common type prefixes (UI, NS) to produce
    /// short, idiomatic camelCase names.
    /// </summary>
    internal static string? DeriveParameterNameFromType(TypeSpec typeSpec)
    {
        if (typeSpec is not NamedTypeSpec namedType)
            return "value";

        var typeName = namedType.NameWithoutModule;

        // For nested types (e.g., "ImageRequest.ThumbnailOptions"), use only the
        // leaf type name to avoid dots in the derived parameter name.
        var lastDot = typeName.LastIndexOf('.');
        if (lastDot >= 0)
            typeName = typeName.Substring(lastDot + 1);

        // Optional<T> → derive from inner type
        if (typeName == "Optional" && namedType.GenericParameters.Count == 1)
            return DeriveParameterNameFromType(namedType.GenericParameters[0]);

        // Array<T> → "items"
        if (typeName == "Array" && namedType.GenericParameters.Count >= 1)
            return "items";

        // Dictionary<K,V> → "dictionary"
        if (typeName == "Dictionary" && namedType.GenericParameters.Count >= 2)
            return "dictionary";

        // Generic placeholders (τ_0_0, τ_0_1, etc.) → "value" to avoid leaking ABI names
        if (typeName.StartsWith("τ_", StringComparison.Ordinal))
            return "value";

        // Primitives → generic "value"
        if (_primitiveTypeNames.Contains(typeName))
            return "value";

        // Bool → "flag"
        if (typeName == "Bool")
            return "flag";

        // Types ending in Error → "error"
        if (typeName.EndsWith("Error") && typeName.Length > 5)
            return "error";

        // Strip common Apple prefixes
        if (typeName.Length > 2 && typeName.StartsWith("UI") && char.IsUpper(typeName[2]))
            typeName = typeName.Substring(2);
        else if (typeName.Length > 2 && typeName.StartsWith("NS") && char.IsUpper(typeName[2]))
            typeName = typeName.Substring(2);

        // camelCase — handle all-caps words like URL, ID
        string result;
        if (typeName.All(char.IsUpper))
            result = typeName.ToLowerInvariant();
        else
            result = char.ToLowerInvariant(typeName[0]) + typeName.Substring(1);
        return SanitizeForCSharp(result);
    }

    /// <summary>
    /// Primitive Swift type names that should produce generic "value" parameter names.
    /// Includes Apple numeric typealiases (CGFloat, TimeInterval, NSInteger, …) that
    /// are semantically primitive doubles/ints. Without this, Swift `_: CGFloat`
    /// parameters would camelcase to nonsense names like `cGFloat`.
    /// </summary>
    private static readonly HashSet<string> _primitiveTypeNames = new()
    {
        "Int", "Int8", "Int16", "Int32", "Int64",
        "UInt", "UInt8", "UInt16", "UInt32", "UInt64",
        "Float", "Float16", "Float32", "Float64", "Double",
        "String", "Character",
        // Apple numeric primitive aliases (CoreGraphics / Foundation / ObjC bridging)
        "CGFloat", "TimeInterval", "NSTimeInterval",
        "NSInteger", "NSUInteger",
        "CFTimeInterval", "CFAbsoluteTime", "CFIndex",
    };

    /// <summary>
    /// Sanitizes a Swift internal parameter name for use as a C# identifier.
    /// Uses @ verbatim prefix for C# keywords. This is safe in string interpolation:
    /// $"{name}Handle" produces "@eventHandle" which is a valid C# identifier
    /// (redundant @ is harmless).
    /// </summary>
    private static string SanitizeForCSharp(string name)
    {
        if (string.IsNullOrEmpty(name))
            return name;

        // CX-2: Strip characters illegal in C# identifiers (e.g., '<', '>' from existential annotations).
        // Some libraries produce params like "retryStrategy>" from "any RetryStrategy" type annotations.
        name = StripIllegalIdentifierChars(name);

        if (string.IsNullOrEmpty(name))
            return "_param";

        // "value" is a contextual keyword — valid as a parameter name in all positions
        // we generate (method params, not property setters).
        if (name == "value")
            return name;

        // C# keywords — use @ verbatim prefix
        if (IsCSharpKeyword(name))
            return $"@{name}";

        // Handle names starting with digits (rare but possible)
        if (char.IsDigit(name[0]))
            return $"_{name}";

        return name;
    }

    /// <summary>
    /// Strips characters that are illegal in C# identifiers.
    /// Keeps only letters, digits, and underscores.
    /// </summary>
    private static string StripIllegalIdentifierChars(string name)
    {
        if (name.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '@'))
            return name;

        var cleaned = new string(name.Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '@').ToArray());
        return cleaned;
    }

    /// <summary>
    /// Checks if a parameter name was auto-generated (arg0, arg1, etc.)
    /// These are created by the parser when Swift has "_" (no external label).
    /// </summary>
    public static bool IsGeneratedArgName(string? name)
    {
        if (string.IsNullOrEmpty(name) || !name.StartsWith("arg"))
            return false;
        return name.Length > 3 && name.Substring(3).All(char.IsDigit);
    }

    /// <summary>
    /// Recovers the raw Swift argument label for <paramref name="arg"/> — the label that has to
    /// appear at a Swift call site and in a wrapper's own signature, as opposed to
    /// <see cref="BaseDecl.Name"/>, which is the C#-safe spelling.
    ///
    /// <para>The single recovery used by every Swift-label emission path. It prefers the
    /// parser-captured <see cref="BaseDecl.OriginalSwiftName"/>, and when that is absent it
    /// undoes exactly the transform that could have produced the C# name: the parser prefixes an
    /// underscore only when the label is a C# keyword, so only <c>_</c> + keyword is stripped.
    /// An unconditional leading-underscore strip is what this replaces — it rewrites a Swift label
    /// that genuinely begins with an underscore (<c>_box_0</c>, <c>_self</c>) into a different
    /// label, and swiftc rejects the resulting call, taking the whole wrapper library down with
    /// it. Not every <see cref="ArgumentDecl"/> reaches emission with provenance attached (several
    /// are synthesized by emitters, and the subscript index path fills the field only for a
    /// keyword rename), so the fallback has to be label-faithful on its own.</para>
    /// </summary>
    public static string RecoverSwiftArgumentLabel(ArgumentDecl arg)
    {
        ArgumentNullException.ThrowIfNull(arg);
        return arg.OriginalSwiftName ?? StripParserKeywordPrefix(arg.Name);
    }

    /// <summary>
    /// Inverse of the parser's C#-keyword escape: strips a leading underscore only when what
    /// remains is a C# keyword, which is the only case the parser adds one. Uses the same
    /// <see cref="SyntaxFacts"/> predicate the escape does, so the two cannot drift.
    /// </summary>
    public static string StripParserKeywordPrefix(string name)
    {
        if (name.Length > 1 && name[0] == '_'
            && SyntaxFacts.GetKeywordKind(name.Substring(1)) != SyntaxKind.None)
            return name.Substring(1);
        return name;
    }

    /// <summary>
    /// The parser's C#-keyword escape: the name the ABI parser stores for a Swift method
    /// (<c>lock</c> → <c>_lock</c>) with the Swift spelling kept apart when the two differ, so
    /// <see cref="BaseDecl.GetSwiftName"/> recovers it. A C# method name derives from the stored
    /// name, so a method a pass builds from interface text has to be named this way too, or the same
    /// Swift member takes another C# name on that path (<c>Lock</c> beside <c>_lock</c>).
    /// <see cref="StripParserKeywordPrefix"/> is the inverse; both use the same predicate.
    /// </summary>
    public static (string Name, string? OriginalSwiftName) ToParserMethodName(string swiftName)
    {
        if (swiftName.Length >= 2 && swiftName[0] == '`' && swiftName[^1] == '`')
            swiftName = swiftName[1..^1];
        return SyntaxFacts.GetKeywordKind(swiftName) != SyntaxKind.None
            ? ($"_{swiftName}", swiftName)
            : (swiftName, null);
    }

    /// <summary>
    /// Strips the underscore prefix added by the parser for C# keywords.
    /// e.g., "_for" -> "for", "_in" -> "in"
    /// </summary>
    public static string StripCSharpKeywordPrefix(string name)
    {
        if (name.Length > 1 && name[0] == '_' && IsCSharpKeyword(name.Substring(1)))
            return name.Substring(1);
        return name;
    }

    /// <summary>
    /// Checks if a name is a C# keyword.
    /// </summary>
    private static bool IsCSharpKeyword(string name)
    {
        return _csharpKeywords.Contains(name);
    }

    private static readonly HashSet<string> _csharpKeywords = new()
    {
        "for", "in", "is", "as", "if", "else", "do", "while", "return",
        "break", "continue", "switch", "case", "default", "try", "catch",
        "finally", "throw", "new", "this", "base", "null", "true", "false",
        "class", "struct", "enum", "interface", "public", "private", "protected",
        "internal", "static", "readonly", "const", "override", "virtual",
        "abstract", "sealed", "async", "await", "var", "object", "string",
        "int", "uint", "long", "ulong", "short", "ushort", "byte", "sbyte",
        "float", "double", "decimal", "bool", "char", "void", "ref", "out",
        "params", "event", "delegate", "operator", "implicit", "explicit",
        "where", "get", "set", "value", "partial", "using", "namespace",
        "typeof", "sizeof", "checked", "unchecked", "foreach", "goto",
        "lock", "fixed", "stackalloc", "volatile", "extern", "unsafe"
    };

    /// <summary>
    /// Swift keywords that require backtick escaping when used as identifiers in generated Swift code.
    /// </summary>
    private static readonly HashSet<string> _swiftKeywords = new()
    {
        "as", "associatedtype", "break", "case", "catch", "class", "continue", "default", "defer",
        "deinit", "do", "else", "enum", "extension", "fallthrough", "false", "fileprivate", "for", "func",
        "guard", "if", "import", "in", "init", "inout", "internal", "is", "let",
        "nil", "operator", "precedencegroup", "private", "protocol", "public", "repeat", "rethrows",
        "return", "self", "Self", "static", "struct", "subscript", "super",
        "switch", "throw", "throws", "true", "try", "typealias", "var", "where", "while"
    };

    /// <summary>
    /// Checks if a name is a Swift keyword.
    /// </summary>
    public static bool IsSwiftKeyword(string name) => _swiftKeywords.Contains(name);

    /// <summary>The Swift keywords <see cref="IsSwiftKeyword"/> recognizes.</summary>
    public static IReadOnlyCollection<string> SwiftKeywords => _swiftKeywords;

    /// <summary>
    /// Applies the C# verbatim identifier prefix (@) if the name is a C# keyword.
    /// GetCSharpParameterName already returns @-prefixed names, so this is mainly
    /// useful for names from other sources (e.g., type-derived names).
    /// </summary>
    public static string EscapeForCSharpSignature(string name)
        => IsCSharpKeyword(name) && name != "value" ? $"@{name}" : name;

    /// <summary>
    /// Strips the C# verbatim identifier prefix (@) from a name.
    /// Use when building compound variable names (e.g., __{name}Swift) where
    /// the @ prefix would appear mid-identifier and be invalid.
    /// Also use when passing C# parameter names into Swift code generation.
    /// </summary>
    public static string StripVerbatimPrefix(string name)
        => name.StartsWith("@") ? name.Substring(1) : name;

    /// <summary>
    /// Escapes a name with backticks if it is a Swift keyword.
    /// Use for names NOT from the ABI parser (e.g., swiftinterface method names,
    /// parameter names, enum case names). For parser-escaped names, use
    /// <see cref="ParserNameToSwift"/> instead.
    /// </summary>
    public static string EscapeSwiftKeyword(string name)
        => IsSwiftKeyword(name) ? $"`{name}`" : name;

    /// <summary>
    /// Swift keywords that still require backtick escaping when they appear as an argument LABEL
    /// at a call site (<c>f(label: x)</c>, <c>obj[label: x]</c>) as opposed to a declaration.
    /// </summary>
    /// <remarks>
    /// Argument-label position is one of the places the Swift grammar admits a bare keyword, so
    /// nearly every entry in <see cref="_swiftKeywords"/> parses fine there unescaped — and
    /// escaping one anyway draws <c>warning: keyword 'X' does not need to be escaped in argument
    /// list</c> from swiftc, once per emitted call. <c>inout</c> is the sole exception: it is
    /// parsed as the parameter modifier before the label rule gets a chance, so
    /// <c>f(inout: 1)</c> is a hard <c>expected expression in list of expressions</c> error while
    /// <c>f(`inout`: 1)</c> compiles.
    /// <para>
    /// This set is EVIDENCE-BACKED, not grammar-inferred: 108 Swift keywords (every declaration,
    /// statement, expression and contextual keyword, plus the ownership/concurrency additions —
    /// <c>borrowing</c>, <c>consuming</c>, <c>each</c>, <c>isolated</c>, <c>macro</c>,
    /// <c>package</c>, <c>any</c>) were each compiled with <c>swiftc -typecheck</c> in isolation,
    /// declared as <c>func probe(`K` x: Int)</c> and called both bare (<c>probe(K: 1)</c>) and
    /// escaped (<c>probe(`K`: 1)</c>). Exactly one — <c>inout</c> — failed bare and compiled
    /// escaped; the other 107 compiled bare, and none was unrepresentable in both forms. Widening
    /// this set needs that same probe re-run, not a grammar argument: escaping a keyword that does
    /// not need it is not harmless, it emits a swiftc warning per call site.
    /// </para>
    /// </remarks>
    private static readonly HashSet<string> _argumentLabelKeywordsNeedingEscape = new()
    {
        "inout",
    };

    /// <summary>
    /// Escapes a name for use as an argument LABEL at a call site. Prefer this over
    /// <see cref="EscapeSwiftKeyword"/> whenever the emitted text is the label of an actual call —
    /// see <see cref="_argumentLabelKeywordsNeedingEscape"/> for why the two differ. Declaration
    /// positions (parameter lists, <c>subscript</c> signatures, property/member names) still want
    /// <see cref="EscapeSwiftKeyword"/>, where a bare keyword really is invalid.
    /// </summary>
    public static string EscapeSwiftArgumentLabel(string name)
        => _argumentLabelKeywordsNeedingEscape.Contains(name) ? $"`{name}`" : name;

    /// <summary>
    /// Returns the external Swift argument label to emit for a subscript index parameter,
    /// keyword-escaped for a DECLARATION position. Returns <c>_</c> when the source had no external
    /// label (i.e. <c>subscript(name: T)</c> / <c>subscript(_ name: T)</c>), driven by
    /// <see cref="ArgumentDecl.IsUnlabeledSubscriptIndex"/> — never by a string pattern, since
    /// real user labels can spell <c>index0</c>, <c>default</c>, etc. and would collide with
    /// either the synthetic sentinel or a Swift keyword.
    /// Recovers the raw Swift label via <see cref="ParserNameToSwift"/>, so keywords mangled to
    /// C#-safe form (<c>default</c> → <c>_default</c>) are restored before backtick escaping.
    /// For the bracket-CALL label, use <see cref="GetSubscriptCallArgLabel"/>.
    /// </summary>
    public static string GetSubscriptExternalLabel(ArgumentDecl param)
    {
        if (HasNoExternalSubscriptLabel(param))
            return "_";
        return ParserNameToSwift(param);
    }

    /// <summary>
    /// Returns the bracket-call argument label for a subscript index parameter — <c>"label: "</c>,
    /// or <c>""</c> for an unlabeled position. The declaration counterpart is
    /// <see cref="GetSubscriptExternalLabel"/>; the two share the same label recovery and differ
    /// only in escaping, because a keyword is legal bare in call-argument position.
    /// </summary>
    /// <remarks>
    /// Recovery is deliberately <see cref="BaseDecl.GetSwiftName"/> alone rather than the shared
    /// <see cref="RecoverSwiftArgumentLabel"/>, because the declaration sibling
    /// <see cref="GetSubscriptExternalLabel"/> recovers that way too and the two subscript sides
    /// must agree byte for byte: a label recovered differently on the call side desynchronizes
    /// <c>subscript(_foo x:)</c> from <c>obj[foo: x]</c>, a hard error in the emitted wrapper. The
    /// two differ only in the escaping rule. On the live parser path the two recoveries agree
    /// anyway — a subscript index label is renamed only when it collides with a C# keyword, and
    /// that rename always records <see cref="BaseDecl.OriginalSwiftName"/>, which both recoveries
    /// prefer.
    /// </remarks>
    public static string GetSubscriptCallArgLabel(ArgumentDecl param)
    {
        if (HasNoExternalSubscriptLabel(param))
            return "";
        return $"{EscapeSwiftArgumentLabel(param.GetSwiftName())}: ";
    }

    /// <remarks>
    /// The recovered-name <c>"_"</c> arm is defensive parity, not a live parser path: both subscript
    /// index paths in the ABI parser rewrite a literal <c>_</c> label to <c>indexN</c> and set
    /// <see cref="ArgumentDecl.IsUnlabeledSubscriptIndex"/>, so the flag normally fires first. It is
    /// kept because <see cref="ArgumentDecl"/> is constructed outside the parser too, and because the
    /// sibling call-label builder (<c>CdeclParamMapper.BuildSwiftCallArgLabel</c>) guards the same
    /// value — dropping it here would emit <c>obj[_: x]</c>, which does not parse.
    /// </remarks>
    /// <summary>
    /// The PascalCase join of a subscript's external argument labels (<c>subscript(attributes key:)</c>
    /// gives <c>Attributes</c>, <c>subscript(row r:, column c:)</c> gives <c>RowColumn</c>), or empty
    /// when every index position is unlabeled. A C# indexer cannot carry labels, so two subscripts
    /// that differ only by them project to one indexer signature; the labeled one is reached through
    /// accessors named from these labels instead (<c>GetAttributes</c> / <c>SetAttributes</c>).
    /// </summary>
    public static string GetSubscriptLabelToken(SubscriptDecl subscriptDecl)
        => string.Concat(subscriptDecl.IndexParameters
            .Where(p => !HasNoExternalSubscriptLabel(p))
            .Select(p => ToPascalCase(p.GetSwiftName())));

    /// <summary>
    /// A subscript's Swift spelling with its argument labels: <c>subscript(attributes:)</c>,
    /// <c>subscript(_:)</c> for an unlabeled position.
    /// </summary>
    public static string GetSubscriptSwiftSignature(SubscriptDecl subscriptDecl)
        => "subscript(" + string.Concat(subscriptDecl.IndexParameters
            .Select(p => (HasNoExternalSubscriptLabel(p) ? "_" : p.GetSwiftName()) + ":")) + ")";

    private static bool HasNoExternalSubscriptLabel(ArgumentDecl param)
        => param.IsUnlabeledSubscriptIndex
            || string.IsNullOrEmpty(param.Name)
            || param.GetSwiftName() == "_";

    /// <summary>
    /// Gets the correct Swift identifier for a declaration, with backtick escaping
    /// if it is a Swift keyword. Uses <see cref="BaseDecl.OriginalSwiftName"/> when
    /// available (set by the parser when the name was modified for C# safety),
    /// eliminating ambiguity between parser-escaped names and genuine leading-underscore
    /// identifiers.
    /// </summary>
    public static string ParserNameToSwift(BaseDecl decl)
    {
        var swiftName = decl.GetSwiftName();
        return EscapeSwiftKeyword(swiftName);
    }

    /// <summary>
    /// Overload for cases where only the string name is available (e.g., derived names
    /// from accessor stripping). Falls back to <see cref="StripCSharpKeywordPrefix"/>
    /// heuristic which cannot distinguish parser-escaped names from genuine underscore-prefixed
    /// identifiers. Prefer <see cref="ParserNameToSwift(BaseDecl)"/> (provenance-aware) or
    /// <see cref="EscapeSwiftKeyword"/> (for raw Swift names) instead.
    /// </summary>
    [Obsolete("Ambiguous without provenance. Use ParserNameToSwift(BaseDecl) or EscapeSwiftKeyword(string) instead.")]
    public static string ParserNameToSwift(string name)
    {
        var stripped = StripCSharpKeywordPrefix(name);
        return IsSwiftKeyword(stripped) ? $"`{stripped}`" : stripped;
    }

    /// <summary>
    /// Protocol names whose C# interfaces are defined in the runtime (ISwift{Name})
    /// rather than generated by the binding generator (I{Name}).
    /// These correspond to hardcoded interfaces in src/Swift.Runtime/ and must not be renamed.
    /// </summary>
    private static readonly HashSet<string> _runtimeProtocols = new()
    {
        "Hashable",       // ISwiftHashable (SwiftSet.cs)
        "Collection",     // ISwiftCollection (SwiftArray.cs)
        "DataProtocol",   // ISwiftDataProtocol (Data.cs)
        "ContiguousBytes", // ISwiftContiguousBytes (Data.cs)
        "Encoder",        // ISwiftEncoder (ISwiftEncoder.cs)
        "Decoder",        // ISwiftDecoder (ISwiftEncoder.cs)
        "Encodable",      // ISwiftEncodable (SwiftSet.cs) — members-free marker a coding conformer declares
        "Decodable",      // ISwiftDecodable (SwiftSet.cs)
    };

    /// <summary>
    /// Protocol names that collide with well-known System namespace interfaces
    /// when the standard I{Name} prefix is applied. For example, a Swift protocol
    /// named "Disposable" would produce "IDisposable", colliding with System.IDisposable.
    /// These get the ISwift{Name} prefix instead (same as runtime protocols, but
    /// applied regardless of source module since the collision is with the System namespace).
    /// </summary>
    private static readonly HashSet<string> _systemCollisionNames = new()
    {
        "Disposable",     // IDisposable → ISwiftDisposable (avoids collision with System.IDisposable)
    };

    /// <summary>
    /// Method names that collide with well-known .NET base class methods inherited by
    /// generated C# classes (e.g., IDisposable.Dispose() from SafeHandle, plus the
    /// System.Object virtuals every class inherits). Swift methods with these
    /// PascalCase names get a "Swift" suffix to avoid CS0111 / CS0114, and to keep
    /// the inherited System.Object semantics intact for callers that rely on
    /// patterns like `instance.GetType().Name` inside generated code.
    /// </summary>
    private static readonly HashSet<string> _inheritedMethodCollisions = new()
    {
        "Dispose",        // IDisposable.Dispose() from SafeHandle
        // NSObject's reference-count methods: an ObjC-rooted binding's constructors call the
        // inherited DangerousRelease() on themselves, so a Swift method projecting onto one of these
        // names would capture that call.
        "DangerousRelease",
        "DangerousRetain",
        "DangerousAutorelease",
        "Finalize",       // Object.Finalize() (C# destructor) — Swift type has a finalize() member
        "GetType",        // Object.GetType() — Firestore Expression.type() shadows it and breaks GetType().Name
        "ToString",       // Object.ToString()
        "Equals",         // Object.Equals(object)
        "GetHashCode",    // Object.GetHashCode()
    };

    /// <summary>
    /// C#-surfaced NSObject instance <b>property</b> names inherited by every binding rooted in
    /// Microsoft.iOS's NSObject. A Swift method projected to one of these names (e.g. a Swift
    /// <c>handle(_:)</c> → C# <c>Handle(...)</c>) shadows the inherited property (CS0108) and makes
    /// later reads of that property resolve the method group instead (CS0428 — the reported FBAEMKit
    /// crash). These are fed into the existing sibling-property rename axis — but only for ObjC-rooted
    /// classes, since a non-rooted Swift class does not inherit them.
    ///
    /// <para>This is the full set of public instance properties on <c>Foundation.NSObject</c> in the
    /// Microsoft.iOS ref assembly, plus the <c>protected internal</c> <c>IsDirectBinding</c> (a public
    /// Swift method projecting to it would still hide it). The reflection-driven drift test
    /// (<c>ObjCRootedInheritedPropertyDriftTests</c>) reads the installed ref assembly and fails if the
    /// SDK adds a property not covered here, so this hand-maintained set stays in sync without any
    /// installed-workload dependency leaking into generation. <c>Hash</c> is intentionally absent:
    /// .NET surfaces it as the method <c>GetNativeHash</c>, not a property, so seeding it would
    /// spuriously rename a legitimate Swift <c>hash()</c>.</para>
    /// </summary>
    private static readonly HashSet<string> _objCRootedInheritedPropertyNames = new()
    {
        // Public instance properties of Foundation.NSObject (Microsoft.iOS).
        "Handle",                                  // NativeHandle — the reported FBAEMKit collision
        "SuperHandle",                             // NativeHandle
        "ClassHandle",                             // NativeHandle
        "Class",                                   // Class
        "Description",                             // string
        "DebugDescription",                        // string
        "Zone",                                    // NSZone
        "Self",                                    // NSObject
        "Superclass",                              // Class
        "RetainCount",                             // nuint
        "IsProxy",                                 // bool
        "AccessibilityAttributedUserInputLabels",  // NSAttributedString[]
        "AccessibilityRespondsToUserInteraction",  // bool
        "AccessibilityTextualContext",             // string
        "AccessibilityUserInputLabels",            // string[]
        // protected internal (not public, but a public projected method still hides it).
        "IsDirectBinding",
    };

    /// <summary>
    /// Curated entries that are <b>not</b> public instance properties of NSObject (so the drift test's
    /// "no stale entries" check must allow them). Currently just the <c>protected internal</c>
    /// <c>IsDirectBinding</c>.
    /// </summary>
    public static IReadOnlyCollection<string> ObjCRootedInheritedNonPublicPropertyNames { get; } =
        new[] { "IsDirectBinding" };

    /// <summary>
    /// The curated NSObject instance-property names whose C# accessors collide with a same-named
    /// projected method on an ObjC-rooted binding. Exposed for the reflection drift test;
    /// <see cref="_objCRootedInheritedPropertyNames"/> stays private. Emission and conformance
    /// code must NOT union this set by hand — go through
    /// <see cref="SeedObjCRootedInheritedPropertyNames"/>.
    /// </summary>
    public static IReadOnlyCollection<string> ObjCRootedInheritedPropertyNames => _objCRootedInheritedPropertyNames;

    /// <summary>
    /// Seeds <paramref name="propertyNames"/> with the NSObject instance-property names an
    /// ObjC-rooted class inherits — the single fact behind every "which sibling names does this
    /// concrete type's method-name shaping have to dodge?" decision.
    ///
    /// Two planes ask that question and MUST get the same answer. The emitting plane renames a
    /// method that projects onto an inherited name (<c>handle(url:)</c> → <c>HandleMethod</c>) so it
    /// cannot shadow the inherited property (CS0108, and CS0428 at later property reads). The
    /// conformance plane predicts that same emitted name to decide whether the class still fills an
    /// interface slot. A plane that builds this set from the type's OWN declared properties alone
    /// predicts <c>Handle</c>, keeps a conformance the emitter then contradicts by emitting
    /// <c>HandleMethod</c>, and the class is left declaring an interface member it never defines
    /// (CS0535). Seeding both planes from here is what keeps the prediction and the emission from
    /// drifting apart.
    ///
    /// Non-ObjC-rooted types inherit no such properties, so they are left untouched and keep
    /// projecting the unrenamed name.
    /// </summary>
    /// <param name="propertyNames">The sibling-name set being assembled for <paramref name="concreteType"/>.</param>
    /// <param name="concreteType">The type whose methods are being named, or whose emitted names are being predicted.</param>
    public static void SeedObjCRootedInheritedPropertyNames(ISet<string> propertyNames, TypeDecl? concreteType)
    {
        if (concreteType is ClassDecl { IsObjCRooted: true })
            propertyNames.UnionWith(_objCRootedInheritedPropertyNames);
    }

    public static string GetMetadataName(string typeName) => $"{typeName}Metadata";
    public static string GetPayloadName(string argumentName) => $"{argumentName}Payload";

    /// <summary>
    /// The local holding the reference a class-bound generic argument's payload holds, which a
    /// Swift-convention call passes in place of the payload's address.
    /// </summary>
    public static string GetGenericReferenceName(string payloadName) => $"{payloadName}Reference";
    public static string GetProtocolWitnessTableName(string typeName, string protocolName) => $"{typeName}{protocolName}PWT";

    /// <summary>
    /// Finding 48: maps the synthesized-accessor bit to a C# access modifier keyword. A
    /// synthesized accessor (a stored-property/subscript getter or setter) emits as a
    /// <c>private</c> helper behind the public property/indexer; every other method emits as
    /// <c>public</c>. This is the only distinction the old <c>Visibility</c> enum ever drew —
    /// its <c>Internal</c> arm was never assigned (module-internal-ness lives on
    /// <c>IsModuleInternal</c>), so it is gone.
    /// </summary>
    public static string GetAccessModifier(bool isSynthesizedAccessor) =>
        isSynthesizedAccessor ? "private" : "public";

    /// <summary>
    /// The simple C# name a declaration's parent type is emitted under — the name a constructor
    /// on that type is written with. Reads the type database's record rather than the Swift name
    /// so a type renamed to avoid a nested-type collision is honoured, and takes only the last
    /// segment because a nested record's name is qualified (e.g. <c>NestedOuter.InnerInfo</c>).
    /// </summary>
    public static string GetEmittedParentTypeName(BaseDecl parentDecl, ITypeDatabase typeDatabase)
    {
        if (parentDecl is TypeDecl typeDecl && typeDatabase.TryGetTypeRecord(typeDecl.SwiftTypeName, out var record))
        {
            var name = record.CSharpTypeName.Name;
            var lastDot = name.LastIndexOf('.');
            return lastDot >= 0 ? name.Substring(lastDot + 1) : name;
        }
        return parentDecl is TypeDecl unregistered ? GetNaturalTypeLeafName(unregistered) : parentDecl.Name;
    }

    /// <summary>
    /// Gets the C# property name for a given Swift property name, converting to PascalCase
    /// and handling reserved keywords and CS0542 (property vs. containing-type) collisions.
    /// Sibling nested-type collisions (CS0102) are resolved via the
    /// <see cref="ApplyNestedTypeRenames"/> pre-pass (which renames the nested type with a
    /// kind-aware semantic suffix — enum→"Kind", struct/class→"Info") plus
    /// <see cref="ComputePropertyRenamesForNestedTypeCollisions"/> +
    /// <see cref="GetFinalMemberName"/> for cases where the nested type isn't renamed.
    /// </summary>
    /// <param name="swiftPropertyName">The original Swift property name.</param>
    /// <param name="containingTypeName">Optional name of the containing type, used for collision detection (CS0542).</param>
    /// <returns>The appropriate C# property name in PascalCase.</returns>
    public static string GetPropertyName(string swiftPropertyName, string? containingTypeName = null)
        => ApplyEnclosingTypeCollisionRule(GetPropertyBaseName(swiftPropertyName), containingTypeName);

    /// <summary>
    /// The C# property name for a property DECLARATION. Prefer this overload at every emission and
    /// name-prediction site: it is the only one that sees a case-only sibling collision
    /// (<see cref="NameCollisionScheme.CaseOnlyMemberCollision"/>), whose decision is stamped on the
    /// declaration by <see cref="CaseOnlyCollisionPass"/>. The string overload cannot — two Swift
    /// names differing only by case are indistinguishable once collapsed to a single C# identifier,
    /// so a site that passes <c>decl.Name</c> instead of <c>decl</c> silently reverts to the
    /// pre-disambiguation name and disagrees with what the property was actually emitted as.
    /// Reserve the string overload for SYNTHESIZED property names with no declaration behind them.
    /// </summary>
    public static string GetPropertyName(PropertyDecl propertyDecl, TypeDecl? containingType = null)
    {
        var containingTypeName = GetEnclosingTypeCollisionName(containingType);
        var name = ApplyEnclosingTypeCollisionRule(GetPropertyBaseName(propertyDecl), containingTypeName);
        // An Objective-C-rooted class inherits NSObject's C# properties. A Swift property that is
        // not an override of one but projects onto its name (a stored `handle` → `Handle`) would
        // hide it, and the binding's own members read `Handle` for the receiver pointer: hidden by
        // an `int Handle`, every call in the class would pass the property's value as self (and the
        // property's own getter would recurse into itself). Rename it off the inherited name.
        // An override is named like the declaration it overrides: a Swift ancestor's property (which
        // had this rename applied to it) or, failing that, NSObject's own member when NSObject
        // declares it virtual (`description` → `Description`). Anything else overrides a renamed
        // declaration in another module, and gets the same rename here.
        if (propertyDecl.ParentDecl is ClassDecl { IsObjCRooted: true } objCRootedParent
            && _objCRootedInheritedPropertyNames.Contains(name))
        {
            if (propertyDecl.IsOverride)
            {
                if (FindOverriddenAncestorProperty(objCRootedParent, propertyDecl) is { } overridden)
                    return GetPropertyName(overridden, containingType is null ? null : overridden.ParentDecl as TypeDecl);
                if (ObjCInheritedMemberSurface.Properties.Any(p => p.Name == name && p.IsVirtual))
                    return name;
            }

            var siblings = objCRootedParent.Properties
                .Where(p => !ReferenceEquals(p, propertyDecl))
                .Select(p => ApplyEnclosingTypeCollisionRule(GetPropertyBaseName(p), containingTypeName))
                .ToHashSet(StringComparer.Ordinal);
            name = NameCollisionPolicy.ResolveMemberValueName(
                name, n => _objCRootedInheritedPropertyNames.Contains(n) || siblings.Contains(n));
        }
        // C# forbids a member named like a type parameter of its declaring type (CS0102): a stored
        // `var t: T` on `Box<T>` PascalCases to `T`. The method namer applies the same axis from the
        // same parameter set; protocol parents carry none (see GetParentGenericParameterNames).
        // The replacement must also miss every sibling property's name, or `t` and a declared
        // `tValue` would both emit as `TValue` and the first-wins dedup would drop one of them.
        var parent = propertyDecl.ParentDecl as TypeDecl;
        var parentGenerics = PublicMethodNameContext.GetParentGenericParameterNames(parent);
        if (parentGenerics == null || !parentGenerics.Contains(name))
            return name;
        var siblingNames = parent!.Properties
            .Where(p => !ReferenceEquals(p, propertyDecl))
            .Select(p => ApplyEnclosingTypeCollisionRule(GetPropertyBaseName(p), containingTypeName))
            .ToHashSet(StringComparer.Ordinal);
        return NameCollisionPolicy.ResolveMemberValueName(name, n => parentGenerics.Contains(n) || siblingNames.Contains(n));
    }

    /// <summary>The nearest same-module ancestor's instance property that <paramref name="propertyDecl"/> overrides.</summary>
    private static PropertyDecl? FindOverriddenAncestorProperty(ClassDecl parent, PropertyDecl propertyDecl)
    {
        for (var ancestor = parent.ResolvedSuperclass; ancestor != null; ancestor = ancestor.ResolvedSuperclass)
        {
            var match = ancestor.Properties.FirstOrDefault(p => p.Name == propertyDecl.Name && !p.IsStatic);
            if (match != null)
                return match;
        }
        return null;
    }

    /// <summary>
    /// The property's PascalCase base name — explicit mapping, property-wrapper sanitization and
    /// case-only disambiguation applied, but NOT the enclosing-type (CS0542) rule. Sites that
    /// deliberately want the bare projected name (extension getters, async accessor method names)
    /// call this rather than <see cref="ToPascalCase"/> so they still honour a case-only rename.
    /// </summary>
    public static string GetPropertyBaseName(PropertyDecl propertyDecl)
        => propertyDecl.StaticRequirementDisambiguatedName
           ?? propertyDecl.CaseDisambiguatedName
           ?? GetPropertyBaseName(propertyDecl.Name);

    internal static string GetPropertyBaseName(string swiftPropertyName)
    {
        // Check for explicit mappings first
        if (PropertyNameMappings.TryGetValue(swiftPropertyName, out var mappedName))
            return mappedName;

        // Sanitize property wrapper projected values (e.g., $volume -> ProjectedVolume)
        var sanitizedName = SanitizePropertyWrapperName(swiftPropertyName);

        return ToPascalCase(sanitizedName);
    }

    // Check for collision with containing type name (CS0542: member names cannot be same as enclosing type)
    // Example: class Foo { var Foo: Foo? } -> property Foo collides with class name (CS0542)
    private static string ApplyEnclosingTypeCollisionRule(string pascalName, string? containingTypeName)
        => !string.IsNullOrEmpty(containingTypeName) && pascalName == containingTypeName
            ? NameCollisionPolicy.ResolveMemberValueName(pascalName, static _ => false)
            : pascalName;

    /// <summary>
    /// Applies a property rename if one exists, otherwise returns the original name.
    /// Use this at every site that emits or tracks a member name that could be renamed.
    /// </summary>
    public static string GetFinalMemberName(string name, IReadOnlyDictionary<string, string>? renames)
        => renames?.TryGetValue(name, out var renamed) == true ? renamed : name;

    /// <summary>
    /// Computes a case-insensitive-collision-safe mapping from Swift enum case names to unique
    /// C# PascalCase identifiers. Swift is case-sensitive (M vs m are distinct), but C# is not —
    /// both become "M" via ToPascalCase. This method detects such collisions and appends numeric
    /// suffixes to later occurrences (e.g., M → "M", m → "M2").
    /// <para>Public cases claim their names first, in declaration order, and <c>@_spi</c> cases
    /// then take what is left. A simple enum (a C# <c>enum</c>) does not emit an <c>@_spi</c> case
    /// at all, and an enum projected as a class emits it after the public cases have their names,
    /// so a public case's C# name is a function of the public cases alone: an <c>@_spi</c> case a
    /// newer SDK inserts ahead of it cannot move it, nor, through the type-rename exclusions, a
    /// sibling type named after it. A case unavailable on the binding's platform emits no member and
    /// takes its name last for the same reason.</para>
    /// <para>The map is keyed by the case itself, not its Swift base name: Swift lets cases share a
    /// base name when their argument labels differ (<c>case circle(radius: Double)</c> beside
    /// <c>case circle(diameter: Double)</c>), and a name-keyed map gave both the same C# name. In
    /// such a family the case without labels (a payload-free case, or else the single case whose
    /// payload is unlabeled) keeps the base name, and every other case is named by its labels
    /// (<c>CircleRadius</c>, <c>CircleDiameter</c>), or by its payload types when its labels do not
    /// separate it (<c>CircleWithInt</c>), the same rungs the method overload ladder walks. Each
    /// name is a function of the case's own declaration, so a case added upstream cannot rename
    /// another.</para>
    /// Returns null if no collisions exist (caller can use ToPascalCase directly).
    /// </summary>
    public static EnumCaseNameMap? ComputeCaseNameMap(IReadOnlyList<EnumCaseDecl> declaredCases)
    {
        var cases = declaredCases.OrderBy(CaseNamingTier).ToList();
        var natural = CaseFamilies(declaredCases).ToDictionary(
            f => f.Case, f => f.Name, (IEqualityComparer<EnumCaseDecl>)ReferenceEqualityComparer.Instance);
        // First pass: detect if any collisions exist (fast path — most enums have none)
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasCollision = false;
        foreach (var caseDecl in cases)
        {
            var pascalName = natural.TryGetValue(caseDecl, out var familyName) ? familyName : ToPascalCase(caseDecl.Name);
            if (!seen.Add(pascalName) || familyName != null)
            {
                hasCollision = true;
                break;
            }
        }

        if (!hasCollision)
            return null;

        // Second pass: build collision-free mapping. Every case that keeps its plain PascalCase name
        // claims it first, so a label-derived name never displaces a case literally named that way
        // (`case circleRadius` beside `case circle(radius:)`). Each tier (see CaseNamingTier) takes
        // every name it emits under before the next takes any.
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var map = new EnumCaseNameMap();
        foreach (var tier in cases.Select(CaseNamingTier).Distinct())
        foreach (var pass in new[] { false, true })
        {
            foreach (var caseDecl in cases)
            {
                if (CaseNamingTier(caseDecl) != tier)
                    continue;
                bool familyNamed = natural.TryGetValue(caseDecl, out var familyName);
                if (familyNamed != pass)
                    continue;
                var pascalName = familyName ?? ToPascalCase(caseDecl.Name);
                // Collision: append numeric suffix
                var candidate = usedNames.Contains(pascalName)
                    ? NameCollisionPolicy.ResolveCaseOnlyMemberName(pascalName, usedNames.Contains)
                    : pascalName;
                usedNames.Add(candidate);
                map.Add(caseDecl, candidate);
            }
        }
        return map;
    }

    /// <summary>
    /// The order cases are named in: the nameable cases, then the available <c>@_spi</c> cases (which
    /// may still emit a factory), then the cases unavailable on the binding's platform (which emit
    /// nothing). A case is named against its own tier and the tiers before it, so a later tier never
    /// makes a family of an earlier tier's case or holds a name it would take.
    /// </summary>
    private static int CaseNamingTier(EnumCaseDecl caseDecl)
        => caseDecl.IsNameable ? 0 : caseDecl.IsUnavailable ? 2 : 1;

    /// <summary>
    /// The label- or type-derived names of the cases that share a Swift base name with a sibling.
    /// Cases with a base name of their own, and the one case of a family that keeps the bare name,
    /// are absent. A case's family and the names it must step around are the cases of its own tier and
    /// the tiers before it (<see cref="CaseNamingTier"/>), so an <c>@_spi</c> or unavailable case never
    /// makes a family of an emitted case or holds a name it would take.
    /// </summary>
    private static IEnumerable<(EnumCaseDecl Case, string Name, OverloadNameOutcome Outcome)> CaseFamilies(IReadOnlyList<EnumCaseDecl> declaredCases)
        => Enumerable.Range(0, 3).SelectMany(tier =>
            BaseNameFamilies(declaredCases.Where(c => CaseNamingTier(c) <= tier).ToList())
                .Where(f => CaseNamingTier(f.Case) == tier));

    private static List<(EnumCaseDecl Case, string Name, OverloadNameOutcome Outcome)> BaseNameFamilies(IReadOnlyList<EnumCaseDecl> cases)
    {
        var names = new List<(EnumCaseDecl Case, string Name, OverloadNameOutcome Outcome)>();
        // A derived name must not land on a case that is literally called that (`case circleRadius`).
        var plainNames = new HashSet<string>(cases.Select(c => ToPascalCase(c.Name)), StringComparer.OrdinalIgnoreCase);
        foreach (var family in cases.GroupBy(c => c.Name, StringComparer.Ordinal))
        {
            var members = family.ToList();
            if (members.Count < 2)
                continue;
            // The bare name belongs to the member with nothing else to be called by: a payload-free
            // case, or failing one, the single case whose payload carries no label.
            var owner = members.FirstOrDefault(c => !c.HasAssociatedValues);
            if (owner == null)
            {
                var unlabeled = members.Where(c => CaseLabelSuffix(c).Length == 0).ToList();
                owner = unlabeled.Count == 1 ? unlabeled[0] : null;
            }
            var discriminands = members.Where(c => !ReferenceEquals(c, owner)).ToList();
            var labelNames = discriminands.Select(c => ToPascalCase(c.Name) + CaseLabelSuffix(c)).ToList();
            bool labelsSeparate = Separate(labelNames);
            var chosen = labelsSeparate
                ? labelNames
                : discriminands.Select((c, i) => labelNames[i] + CasePayloadTypeSuffix(c)).ToList();
            // The same labels and types in other positions (`indexed(row: Int, Int)` beside
            // `indexed(Int, row: Int)`): each position is named in order, by its label or else its type,
            // and when a label spells a type (`indexed(int: Int, Int)` beside `indexed(Int, int: Int)`),
            // by its label and its type.
            if (!labelsSeparate && !Separate(chosen))
            {
                var positional = discriminands.Select((c, i) => CasePositionalName(c, withLabeledTypes: false) ?? chosen[i]).ToList();
                chosen = Separate(positional)
                    ? positional
                    : discriminands.Select((c, i) => CasePositionalName(c, withLabeledTypes: true) ?? chosen[i]).ToList();
            }
            for (int i = 0; i < discriminands.Count; i++)
                names.Add((discriminands[i], chosen[i], labelsSeparate ? OverloadNameOutcome.LabelDerived : OverloadNameOutcome.TypeDerived));
        }
        return names;

        bool Separate(List<string> candidates)
            => candidates.Distinct(StringComparer.OrdinalIgnoreCase).Count() == candidates.Count
               && candidates.All(n => !plainNames.Contains(n));
    }

    /// <summary>
    /// <c>{Case}With{Position}[And{Position}]</c>, each position named by its label or, unlabeled, its
    /// Swift type (<c>indexed(Int, row: Int)</c> → <c>IndexedWithIntAndRow</c>), and a labeled position
    /// by its label and its type when <paramref name="withLabeledTypes"/> is set
    /// (<c>indexed(Int, int: Int)</c> → <c>IndexedWithIntAndIntInt</c>); null for a payload that is
    /// one value, which has a single position.
    /// </summary>
    private static string? CasePositionalName(EnumCaseDecl caseDecl, bool withLabeledTypes)
    {
        if (!string.IsNullOrEmpty(caseDecl.OuterTupleLabel) || caseDecl.IsSingleTuplePayload || caseDecl.AssociatedValues.Count < 2)
            return null;
        var sb = new System.Text.StringBuilder(ToPascalCase(caseDecl.Name));
        for (int i = 0; i < caseDecl.AssociatedValues.Count; i++)
        {
            var value = caseDecl.AssociatedValues[i];
            sb.Append(i == 0 ? "With" : "And").Append(string.IsNullOrEmpty(value.TypeLabel) || value.TypeLabel == "_"
                ? OverloadNameDisambiguator.BuildSwiftTypeToken(value)
                : withLabeledTypes
                    ? ToPascalCase(value.TypeLabel) + OverloadNameDisambiguator.BuildSwiftTypeToken(value)
                    : ToPascalCase(value.TypeLabel));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Publishes the label- and type-derived names of an enum's same-base-name case families to the
    /// overload-rename ledger the ship gate reads. Called once per emitted enum, not from
    /// <see cref="ComputeCaseNameMap"/>, which every name consumer calls again.
    /// </summary>
    public static void RecordCaseFamilyRenames(EnumDecl enumDecl, EnumCaseNameMap? caseNameMap)
    {
        if (caseNameMap is null)
            return;
        foreach (var (caseDecl, _, outcome) in CaseFamilies(enumDecl.Cases))
        {
            ReportCollector.RecordOverloadRenamed(
                enumDecl.Name, caseDecl.FullSwiftName, ToPascalCase(caseDecl.Name), GetCaseName(caseDecl, caseNameMap), outcome.ToString());
        }
    }

    /// <summary>The capitalized argument labels of a case's payload (<c>circle(radius:)</c> → <c>Radius</c>).</summary>
    private static string CaseLabelSuffix(EnumCaseDecl caseDecl)
    {
        var sb = new System.Text.StringBuilder();
        if (!string.IsNullOrEmpty(caseDecl.OuterTupleLabel))
            AppendLabel(sb, caseDecl.OuterTupleLabel);
        else
        {
            foreach (var value in caseDecl.AssociatedValues)
                AppendLabel(sb, value.TypeLabel);
        }
        return sb.ToString();

        static void AppendLabel(System.Text.StringBuilder sb, string? label)
        {
            if (string.IsNullOrEmpty(label) || label == "_")
                return;
            sb.Append(ToPascalCase(label));
        }
    }

    /// <summary><c>With{Type}[And{Type}]</c> from a case's Swift payload types.</summary>
    private static string CasePayloadTypeSuffix(EnumCaseDecl caseDecl)
    {
        // A single tuple payload (`pair((Int, Int))`) is one value, not the two of `pair(Int, Int)`.
        var sb = new System.Text.StringBuilder(caseDecl.IsSingleTuplePayload ? "WithTuple" : "");
        for (int i = 0; i < caseDecl.AssociatedValues.Count; i++)
            sb.Append(caseDecl.IsSingleTuplePayload ? "" : i == 0 ? "With" : "And").Append(OverloadNameDisambiguator.BuildSwiftTypeToken(caseDecl.AssociatedValues[i]));
        return sb.ToString();
    }

    /// <summary>
    /// Gets the PascalCase name for an enum case, using the collision map if available.
    /// </summary>
    public static string GetCaseName(EnumCaseDecl caseDecl, EnumCaseNameMap? caseNameMap)
        => caseNameMap?.TryGetValue(caseDecl, out var mapped) == true ? mapped : ToPascalCase(caseDecl.Name);

    /// <summary>
    /// Computes property/member renames needed to avoid property/nested-type name collisions.
    /// When a member name collides with a nested type name, the member is renamed with a "Value" suffix.
    /// Exception: when a property's return type IS the colliding nested type, the nested type is renamed
    /// instead (with a kind-aware semantic suffix — enum→"Kind", struct/class→"Info"), keeping the
    /// property name clean for better consumer ergonomics.
    /// </summary>
    /// <param name="memberNames">PascalCase member names (properties, enum cases).</param>
    /// <param name="nestedTypeNames">Nested type names.</param>
    /// <param name="typeRenameNames">Member names where the nested type should be renamed instead of the property.</param>
    /// <param name="reservedNames">Names of other members that a rename must not take.</param>
    /// <param name="synthesizedMemberNames">Members the generator adds to the type itself, which a
    /// member of the same name always yields to: unlike a nested type, they are never renamed.</param>
    /// <returns>A dictionary mapping original member name → renamed name.</returns>
    public static Dictionary<string, string> ComputePropertyRenamesForNestedTypeCollisions(
        IEnumerable<string> memberNames, IEnumerable<string> nestedTypeNames,
        ISet<string>? typeRenameNames = null, IEnumerable<string>? reservedNames = null,
        IEnumerable<string>? synthesizedMemberNames = null)
    {
        var synthesizedNameSet = new HashSet<string>(synthesizedMemberNames ?? Array.Empty<string>());
        var typeNameSet = new HashSet<string>(nestedTypeNames);
        typeNameSet.UnionWith(synthesizedNameSet);
        var memberNameSet = new HashSet<string>(memberNames);
        if (reservedNames != null)
            memberNameSet.UnionWith(reservedNames);
        var renames = new Dictionary<string, string>();
        foreach (var memberName in memberNames)
        {
            // A case and a property can share a name (`case payload` beside `var payload`); the
            // rename is per name, and a second visit would only push it past its own first result.
            if (renames.ContainsKey(memberName))
                continue;
            if (typeNameSet.Contains(memberName))
            {
                // When the property's return type IS the colliding nested type, the nested type
                // is renamed instead (handled by the caller via TypeDatabase update), so skip
                // the property rename here — unless a synthesized member holds the name too.
                if (typeRenameNames?.Contains(memberName) == true && !synthesizedNameSet.Contains(memberName))
                    continue;

                renames[memberName] = NameCollisionPolicy.ResolveMemberValueName(memberName,
                    c => memberNameSet.Contains(c) || typeNameSet.Contains(c) || renames.ContainsValue(c));
            }
        }
        return renames;
    }

    /// <summary>
    /// The emitted names a type's properties and nested types occupy — the set the method dedup loop
    /// threads into the projected-key builders so a method projecting to a property's name takes the
    /// <c>Foo</c>→<c>FooMethod</c> rename, and the set any other member-naming decision (a recovered
    /// constructor factory, a protocol-extension forwarder) must clear as well. A C# type cannot hold
    /// a method and a property or nested type of one name (CS0102), so a candidate method name that
    /// only cleared the sibling METHODS' projected signatures would still collide here. Properties
    /// contribute their final name after <see cref="ComputePropertyRenames"/>; nested types contribute
    /// their EMITTED leaf (a renamed <c>Entry</c>→<c>EntryInfo</c> reserves <c>EntryInfo</c>).
    /// </summary>
    public static IReadOnlySet<string> BuildSiblingMemberNames(TypeDecl typeDecl, ITypeDatabase typeDatabase)
    {
        var propertyRenames = ComputePropertyRenames(typeDecl, typeDatabase);
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in typeDecl.Properties)
            set.Add(GetFinalMemberName(GetPropertyName(property, typeDecl), propertyRenames));
        foreach (var nestedType in typeDecl.Types)
            set.Add(GetEmittedNestedTypeLeafName(nestedType, typeDatabase));
        AddNativeWidthCompanionNames(typeDecl, set);
        AddSynthesizedMemberNames(typeDecl, typeDatabase, set);
        return set;
    }

    /// <summary>
    /// Adds the native-width companion accessors already placed on <paramref name="typeDecl"/>'s
    /// narrowed properties to <paramref name="names"/>. A companion is a public property like any
    /// other, so a method projecting onto its name is a CS0102 duplicate; feeding it into the
    /// sibling set is what makes the existing <c>Foo</c>→<c>FooMethod</c> rename cover it.
    /// </summary>
    /// <remarks>
    /// Reads the emission-time stamp rather than re-deriving a name, so it only reports companions
    /// the property pass actually wrote — one it declined to place (because every candidate name was
    /// taken) reserves nothing. Callers must therefore build their sibling set after that pass.
    /// </remarks>
    public static void AddNativeWidthCompanionNames(TypeDecl typeDecl, HashSet<string> names)
    {
        foreach (var property in typeDecl.Properties)
        {
            if (property.EmittedNativeWidthCSharpName is { Length: > 0 } companion)
                names.Add(companion);
        }
    }

    /// <summary>
    /// Computes property renames for a type declaration to resolve property/nested-type name collisions.
    /// Returns a dictionary mapping original member name → renamed name.
    /// When a property's return type IS the colliding nested type, the nested type is renamed instead
    /// (with a kind-aware semantic suffix — enum→"Kind", struct/class→"Info") via TypeDatabase
    /// CSharpTypeName update, keeping the property name clean.
    /// </summary>
    /// <param name="typeDecl">The type declaration containing properties and nested types.</param>
    /// <param name="typeDatabase">The type database for type resolution and nested type renames.</param>
    /// <returns>A dictionary mapping original member name → renamed name.</returns>
    public static Dictionary<string, string> ComputePropertyRenames(TypeDecl typeDecl, ITypeDatabase typeDatabase)
    {
        // Only include properties whose types can be resolved — properties with unsupported types
        // (AnyType, SwiftUI references, etc.) are skipped by the emitter and should not trigger
        // property renames. Without this filter, a skipped property named "priority" would cause
        // a nested type "Priority" to unnecessarily rename the property to "PriorityValue".
        // We use a lightweight type-resolution check rather than the full CanEmitProperty() which
        // also rejects properties for structural reasons (no accessors, etc.) that don't affect naming.
        var emittableProperties = typeDecl.Properties
            .Where(p => !MemberEmissionValidator.HasUnsupportedPropertyType(p, typeDatabase))
            .ToList();
        var memberNames = emittableProperties
            .Select(p => GetPropertyName(p, typeDecl));

        // Also include AsyncStream properties that will be emitted as IAsyncEnumerable<T>.
        // HasUnsupportedPropertyType excludes these (AsyncStream is from _Concurrency module),
        // but the emitter does emit them as properties, so they must participate in collision detection.
        var asyncStreamHandler = new AsyncStreamHandler(typeDatabase);
        var asyncStreamPropertyNames = typeDecl.Properties
            .Where(p => asyncStreamHandler.IsAsyncStream(p.SwiftTypeSpec) && asyncStreamHandler.IsSupportedAsyncStream(p.SwiftTypeSpec))
            .Select(p => GetPropertyName(p, typeDecl));
        memberNames = memberNames.Concat(asyncStreamPropertyNames);

        // For enums, include collision-safe case names in the collision set.
        // Enum cases produce factory methods (e.g., case "pong" → static method "Pong()"),
        // which collide with nested types of the same PascalCase name (CS0102).
        // An @_spi case the projection skips, or a case unavailable on the binding's platform, emits
        // no member, so it must not push a public one.
        if (typeDecl is EnumDecl enumDecl)
        {
            var caseNameMap = ComputeCaseNameMap(enumDecl.Cases);
            var caseNames = CasesEmittingMembers(enumDecl, typeDatabase).Select(c => GetCaseName(c, caseNameMap));
            memberNames = memberNames.Concat(caseNames);
        }

        // A nested type renamed off its natural leaf (by the pre-pass's enclosing-type rule, or the
        // property rule) holds its new leaf too, so a member projecting onto it yields to it.
        var nestedTypeNames = typeDecl.Types.Select(GetNaturalTypeLeafName)
            .Concat(typeDecl.Types.Select(t => GetRegisteredNestedTypeLeafName(t, typeDatabase)))
            .Distinct(StringComparer.Ordinal);

        // Check which nested types were already renamed by the PrecomputeNestedTypeRenames pre-pass.
        // These don't need property renames — the type rename resolves the collision.
        var typeRenameNames = new HashSet<string>();
        foreach (var nestedType in typeDecl.Types)
        {
            if (typeDatabase.TryGetTypeRecord(nestedType.SwiftTypeName, out var nestedRecord))
            {
                var csLeaf = nestedRecord.CSharpTypeName.Name;
                var lastDot = csLeaf.LastIndexOf('.');
                var leafName = lastDot >= 0 ? csLeaf.Substring(lastDot + 1) : csLeaf;
                if (leafName != GetNaturalTypeLeafName(nestedType))
                    typeRenameNames.Add(GetNaturalTypeLeafName(nestedType));
            }
        }

        // An enum that projects as a C# class carries each case as a member (a factory method, or
        // a static property for a payload-free case), so a case named like the enum itself
        // (`enum implicit { case implicit(Int) }` → class `Implicit`) is a CS0542 duplicate of the
        // enclosing type, renamed on the member side like a property is. Properties already had the
        // enclosing-type rule applied by GetPropertyName. A simple enum projects as a C# `enum`,
        // whose members may share its name, and never reaches this rename map for its cases.
        // Such a case was a CS0542 error, withdrawn, until this rename bound it, so it yields to
        // the case discriminator of a class named `Tag`, which has always shipped as `TagValue`.
        // The enclosing name never yields: a nested type named like the enum was renamed off it
        // (ApplyEnclosingTypeNestedRenames), so that type rename must not exempt the case.
        string[]? reservedNames = null;
        string? enclosingMemberName = null;
        if (typeDecl is EnumDecl && !IsSimpleEnumRecord(typeDecl, typeDatabase)
            && GetEnclosingTypeCollisionName(typeDecl) is { } enclosingName)
        {
            enclosingMemberName = enclosingName;
            if (enclosingName == CaseDiscriminatorName)
                reservedNames = new[] { CaseDiscriminatorFallbackName };
        }

        // The same class also carries members the generator synthesizes, whatever the Swift enum
        // declares: the payload handle, Dispose, the nested CaseTag enum and the case discriminator.
        // They never yield, so a case or property projecting onto one of them (`case payload(Int)`
        // → factory `Payload`) takes the member-side Value rename, as a case named like the enum
        // does, even when a nested type of that name was renamed instead (`var payload: Payload`).
        // A struct or a Swift class carries its own such members, by its projection.
        IEnumerable<string>? synthesizedMemberNames = SynthesizedMemberNames(typeDecl, typeDatabase);
        if (enclosingMemberName != null)
            synthesizedMemberNames = (synthesizedMemberNames ?? Array.Empty<string>()).Append(enclosingMemberName);

        return ComputePropertyRenamesForNestedTypeCollisions(memberNames, nestedTypeNames,
            typeRenameNames.Count > 0 ? typeRenameNames : null, reservedNames, synthesizedMemberNames);
    }

    /// <summary>The case-discriminator property of an enum projected as a class.</summary>
    internal const string CaseDiscriminatorName = "Tag";

    /// <summary>
    /// Public members every enum projected as a class carries regardless of its Swift declaration
    /// (EnumHandler's class path): the <c>Payload</c> handle, <c>Dispose()</c>, the nested
    /// <c>CaseTag</c> enum and the <see cref="CaseDiscriminatorName"/> property.
    /// </summary>
    internal static readonly IReadOnlyList<string> ClassEnumInfrastructureMemberNames =
        new[] { "Payload", "Dispose", "CaseTag", CaseDiscriminatorName };

    /// <summary>
    /// Public members a frozen struct projected as a class over a <c>Buffer</c> carries: the
    /// <c>Payload</c> handle, the <c>PayloadBuffer</c> view, the nested <c>Buffer</c> struct and
    /// <c>Dispose()</c> (FrozenStructHandler's class path).
    /// </summary>
    internal static readonly IReadOnlyList<string> BufferStructInfrastructureMemberNames =
        new[] { "Payload", "PayloadBuffer", "Buffer", "Dispose" };

    /// <summary>
    /// Public members a Swift class (not rooted in NSObject) and a struct projected as a class over
    /// an opaque payload carry: the <c>Payload</c> handle and <c>Dispose()</c>. A derived class
    /// inherits them from its root.
    /// </summary>
    internal static readonly IReadOnlyList<string> HandleInfrastructureMemberNames = new[] { "Payload", "Dispose" };

    /// <summary>Public members a frozen struct projected as a C# struct carries: <c>Dispose()</c>.</summary>
    internal static readonly IReadOnlyList<string> ValueStructInfrastructureMemberNames = new[] { "Dispose" };

    /// <summary>
    /// The public members the generator adds to <paramref name="typeDecl"/>'s C# type whatever the
    /// Swift type declares, by the shape it is projected as, or null when it adds none a Swift
    /// member could project onto. A Swift member of the same name yields to them.
    /// </summary>
    internal static IReadOnlyList<string>? SynthesizedMemberNames(TypeDecl typeDecl, ITypeDatabase typeDatabase)
    {
        // This module's extension of another module's type is emitted as extension members, beside
        // none of these.
        if (typeDecl is not EnumDecl && IsForeignExtension(typeDecl))
            return null;
        switch (typeDecl)
        {
            case EnumDecl { IsNamespaceEnum: false } when !IsSimpleEnumRecord(typeDecl, typeDatabase):
                return ClassEnumInfrastructureMemberNames;
            case ClassDecl classDecl:
                return classDecl.IsObjCRooted ? null : HandleInfrastructureMemberNames;
            case StructDecl structDecl:
                if (!typeDatabase.TryGetTypeRecord(structDecl.SwiftTypeName, out var record) || record.Kind != TypeRecordKind.Struct)
                    return null;
                if (MarshallingHelpers.IsFrozenStructProjectedAsClass(record))
                    return BufferStructInfrastructureMemberNames;
                return structDecl.IsFrozen && MarshallingHelpers.IsTypeFrozen(record)
                    ? ValueStructInfrastructureMemberNames
                    : HandleInfrastructureMemberNames;
            default:
                return null;
        }
    }

    /// <summary>A top-level declaration of a type another module owns: an extension of it.</summary>
    private static bool IsForeignExtension(TypeDecl typeDecl)
        => typeDecl.ParentDecl is ModuleDecl
           && !string.IsNullOrEmpty(typeDecl.SwiftTypeName.Module)
           && typeDecl.ModuleDecl is { } module
           && !string.Equals(typeDecl.SwiftTypeName.Module, module.Name, StringComparison.Ordinal);

    /// <summary>
    /// Adds the members the generator synthesizes on <paramref name="typeDecl"/>'s C# type to the
    /// sibling names a method must clear, so a Swift method projecting onto one (<c>payload()</c>
    /// beside the <c>Payload</c> handle) takes the method-side rename. <c>Dispose</c> is left out:
    /// a method projecting onto it already takes the inherited-method rename.
    /// </summary>
    public static void AddSynthesizedMemberNames(TypeDecl typeDecl, ITypeDatabase typeDatabase, HashSet<string> names)
    {
        if (typeDecl is not (StructDecl or ClassDecl) || SynthesizedMemberNames(typeDecl, typeDatabase) is not { } synthesized)
            return;
        foreach (var name in synthesized)
        {
            if (name != "Dispose")
                names.Add(name);
        }
    }

    /// <summary>The discriminator's name in a class that is itself named <c>Tag</c> (CS0542).</summary>
    internal const string CaseDiscriminatorFallbackName = "TagValue";

    private static bool IsSimpleEnumRecord(TypeDecl typeDecl, ITypeDatabase typeDatabase)
        => typeDatabase.TryGetTypeRecord(typeDecl.SwiftTypeName, out var record)
           && record.Flags.HasFlag(TypeRecordFlags.SimpleEnum);

    /// <summary>
    /// Pre-pass that walks all types in a module and applies CSharpTypeName renames for
    /// nested type/property name collisions. Must be called BEFORE any emission so that
    /// protocol interfaces and other early-emitted code use the correct renamed types.
    /// </summary>
    public static void PrecomputeNestedTypeRenames(ModuleDecl moduleDecl, ITypeDatabase typeDatabase)
    {
        ApplySynthesizedMemberTypeRenames(null, moduleDecl.Types, typeDatabase);
        foreach (var typeDecl in moduleDecl.Types)
            PrecomputeNestedTypeRenamesRecursive(typeDecl, typeDatabase);
        foreach (var protocolDecl in moduleDecl.Protocols)
            PrecomputeNestedTypeRenamesRecursive(protocolDecl, typeDatabase);
    }

    private static void PrecomputeNestedTypeRenamesRecursive(TypeDecl typeDecl, ITypeDatabase typeDatabase)
    {
        // Apply renames for this type's nested type collisions
        ApplyNestedTypeRenames(typeDecl, typeDatabase);
        ApplyEnclosingTypeNestedRenames(typeDecl, typeDatabase);
        if (typeDecl is not ProtocolDecl)
            ApplySynthesizedMemberTypeRenames(typeDecl, typeDecl.Types, typeDatabase);

        // Recurse into nested types
        foreach (var nestedType in typeDecl.Types)
            PrecomputeNestedTypeRenamesRecursive(nestedType, typeDatabase);
    }

    /// <summary>
    /// Detects and applies CSharpTypeName renames for property/nested-type name collisions
    /// where the property's return type IS the colliding nested type. In these cases, the
    /// nested TYPE is renamed (with a kind-aware semantic suffix — enum→"Kind", struct/class→"Info")
    /// instead of the property.
    /// </summary>
    private static void ApplyNestedTypeRenames(TypeDecl typeDecl, ITypeDatabase typeDatabase)
    {
        if (typeDecl.Types.Count == 0 || typeDecl.Properties.Count == 0)
            return;

        // A caseless enum is a static class in every copy of a binding, whatever members an SDK
        // gives it, so its nested types must keep one CLR name too. A newer SDK adding
        // `static var easel: Easel` would otherwise move `Studio+Easel` to `Studio+EaselInfo`,
        // a type every consumer of the older copy no longer finds, and the merge would refuse the
        // package. The added property yields instead (`EaselValue`, ComputePropertyRenames). A
        // struct facade has no properties, so it never reaches this pass as a facade.
        if (typeDecl is EnumDecl { IsNamespaceEnum: true })
            return;

        // An @_spi property is not emitted, so it cannot force a public nested type to move.
        var emittableProperties = typeDecl.Properties
            .Where(p => !p.IsSpiProtected && !MemberEmissionValidator.HasUnsupportedPropertyType(p, typeDatabase))
            .ToList();

        // Deliberately the stored Swift names: this pass renames a TYPE, and a nested type whose
        // Swift name is not already its PascalCase C# leaf (`struct entry`, or the keyword-named
        // `struct object` held as `_object`) has always shipped under its natural leaf. Its
        // same-named property is renamed on the member side instead (ComputePropertyRenames).
        var nestedTypeNameSet = new HashSet<string>(typeDecl.Types.Select(t => t.Name));
        var parentFullName = typeDecl.SwiftTypeName.ToString();

        // Build the set of names that are already taken in this container, so we can avoid
        // creating a new collision when we append the kind-aware suffix. Includes:
        //   - Emitted C# nested type leaf names — PascalCased to match emission. A Swift type
        //     identifier may be lowercase (`struct entryInfo {}`), which emits as `EntryInfo`;
        //     seeding the raw Swift name would let a rename target (`Entry` → `EntryInfo`) land
        //     on that sibling's emitted leaf without the numeric-fallback guard firing → CS0102.
        //   - Pascal-cased property/member names
        // Updated as we apply renames so a later rename can detect collisions with an
        // earlier rename's chosen name.
        var takenNames = new HashSet<string>(typeDecl.Types.Where(t => !t.IsSpiProtected).Select(GetNaturalTypeLeafName));
        foreach (var prop in emittableProperties)
            takenNames.Add(GetPropertyName(prop, typeDecl));

        foreach (var p in emittableProperties)
        {
            var csPropertyName = GetPropertyName(p, typeDecl);
            if (!nestedTypeNameSet.Contains(csPropertyName))
                continue;

            var typeSpecToCheck = UnwrapOptionalTypeSpec(p.SwiftTypeSpec);
            if (typeSpecToCheck == null)
                continue;

            // Compare the full qualified name: property type must be "Parent.NestedType" exactly
            var expectedFullName = $"{parentFullName}.{csPropertyName}";
            var propTypeFullName = typeSpecToCheck.ToString();
            if (propTypeFullName == expectedFullName)
            {
                // Rename the nested type instead of the property.
                var nestedType = typeDecl.Types.FirstOrDefault(t => t.Name == csPropertyName);
                if (nestedType != null && typeDatabase.TryGetTypeRecord(nestedType.SwiftTypeName, out var nestedRecord))
                {
                    // Pick a new leaf name by appending the kind-aware suffix chosen below until it
                    // does not collide with any existing member name, original nested type name, or
                    // earlier rename in this loop. Without the takenNames guard, two sibling
                    // properties that each force a rename onto the same base leaf (e.g. a struct
                    // `Transaction.Offer` → OfferInfo and a later sibling that would also land on
                    // OfferInfo) would emit duplicate C# type names — yielding CS0102 / CS0542.
                    // Also reject collision with the renamed type's OWN child names — a child
                    // sharing the new leaf name trips CS0542 ("member names cannot be the
                    // same as their enclosing type"), e.g. Swift `Card.Wallet` renamed to
                    // `WalletInfo` while it already contains a nested type `WalletInfo` (or a
                    // lowercase `walletInfo`, which emits as `WalletInfo`). PascalCase the child
                    // names so the guard compares against the emitted C# leaf, not the raw Swift name.
                    // The renamed type's own members guard the same CS0542 (a `walletInfo` property
                    // inside a type renamed `WalletInfo`), so GetTypeRenameExclusions holds both.
                    var ownChildNames = GetTypeRenameExclusions(nestedType, typeDatabase);
                    // Disambiguate the nested type from the colliding property with a kind-aware
                    // semantic suffix: an enum is a closed case-set → "Kind" (idiomatic .NET:
                    // SyntaxKind, DateTimeKind); a struct/class is a data aggregate → "Info"
                    // (FileInfo, ProcessStartInfo). The emitted name still contains the full Swift
                    // leaf (OfferType → OfferTypeKind), so a consumer grepping the Swift name still
                    // finds it, and the multi-collision cascade resolves without noise: a sibling
                    // `Offer` struct → OfferInfo and `OfferType` enum → OfferTypeKind are obviously
                    // distinct, where the old numeric scheme produced the misleading, family-looking
                    // OfferType2/OfferType3.
                    // Anti-stutter and the numeric fallback (fires only when the semantic name is
                    // itself already taken by a sibling, an earlier rename in this loop, or the
                    // renamed type's own child — the CS0542 ownChildNames guard) both live in the
                    // shared type-side resolver, so this scheme and the case-only namespace scheme
                    // cannot drift apart on either.
                    var newLeafName = NameCollisionPolicy.ResolveTypeSideName(
                        csPropertyName,
                        NameCollisionPolicy.TypeSuffixFor(nestedType),
                        n => takenNames.Contains(n) || ownChildNames.Contains(n));

                    var oldCSharpName = nestedRecord.CSharpTypeName.Name;
                    var @namespace = nestedRecord.CSharpTypeName.Namespace;
                    // Replace only the trailing segment (leaf name), not all occurrences.
                    // e.g., "Parent.Configuration" → "Parent.ConfigurationInfo",
                    // NOT "Configuration.Configuration" → "ConfigurationInfo.ConfigurationInfo"
                    var lastDot = oldCSharpName.LastIndexOf('.');
                    var newCSharpName = lastDot >= 0
                        ? oldCSharpName.Substring(0, lastDot + 1) + newLeafName
                        : newLeafName;
                    // Finding 47: route the emission-time rename through the sanctioned
                    // emission-mutation API rather than mutating the stored record in place
                    // (the registry is frozen by the time the main module is emitted).
                    typeDatabase.ApplyEmissionResult(nestedType.SwiftTypeName, new TypeEmissionResult
                    {
                        CSharpTypeName = CSharpTypeName.FromNamespaceAndName(@namespace, newCSharpName),
                    });

                    // Reserve the chosen name so a subsequent rename in this loop sees it.
                    takenNames.Add(newLeafName);

                    // Cascade rename to all descendant types in the TypeDatabase.
                    CascadeTypeRename(nestedType, oldCSharpName, newCSharpName,
                        @namespace, typeDatabase);
                }
            }
        }
    }

    /// <summary>
    /// Renames a type whose emitted C# leaf is the name of a member the generator synthesizes
    /// (<see cref="SynthesizedMemberNames"/>), on its container or on itself: a <c>struct Payload</c>
    /// nested in a payload enum lands on the enum's <c>Payload</c> handle (CS0102), an
    /// <c>enum Tag</c> there on its case discriminator, a <c>struct Buffer</c> in a buffer-backed
    /// struct on its <c>Buffer</c> view, and any class-projected <c>Payload</c> or <c>Dispose</c>
    /// on its own handle or <c>Dispose()</c> (CS0542). The synthesized members never yield, so the
    /// type takes the kind-aware suffix (<c>PayloadInfo</c>, <c>TagKind</c>), as a nested type
    /// named like a property of its type does.
    /// <para>The new leaf depends only on the type's own leaf and kind, the projection shapes of it
    /// and its container, and the leaves of its siblings and its own members: a member an SDK adds
    /// to the container cannot move it. A protocol and an <c>@_spi</c> type are left alone, and a
    /// type the projection lifts out of its container (registered under another leaf) does not
    /// collide.</para>
    /// </summary>
    private static void ApplySynthesizedMemberTypeRenames(TypeDecl? container, IReadOnlyList<TypeDecl> types, ITypeDatabase typeDatabase)
    {
        if (types.Count == 0)
            return;
        var containerNames = container is null ? null : SynthesizedMemberNames(container, typeDatabase);
        string? containerLeaf = container is not null && typeDatabase.TryGetTypeRecord(container.SwiftTypeName, out var containerRecord)
            ? LeafOfTypeName(containerRecord.CSharpTypeName.Name)
            : null;
        foreach (var type in types)
        {
            if (type.IsSpiProtected || type is ProtocolDecl
                || !typeDatabase.TryGetTypeRecord(type.SwiftTypeName, out var record))
                continue;
            var oldCSharpName = record.CSharpTypeName.Name;
            var lastDot = oldCSharpName.LastIndexOf('.');
            var leaf = LeafOfTypeName(oldCSharpName);
            // Only a type C# declares directly inside this container can meet its members.
            var containerCollision = containerNames is not null && containerNames.Contains(leaf)
                && lastDot >= 0 && LeafOfTypeName(oldCSharpName.Substring(0, lastDot)) == containerLeaf;
            var ownNames = SynthesizedMemberNames(type, typeDatabase);
            // An enum named Tag keeps its name: its discriminator dodges to TagValue instead, as it
            // has always shipped (EnumHandler.GetTagPropertyName).
            var selfCollision = ownNames is not null && ownNames.Contains(leaf)
                && !(type is EnumDecl && leaf == CaseDiscriminatorName);
            if (!containerCollision && !selfCollision)
                continue;

            var taken = new HashSet<string>(StringComparer.Ordinal);
            foreach (var sibling in types)
            {
                if (!ReferenceEquals(sibling, type) && !sibling.IsSpiProtected)
                {
                    taken.Add(GetNaturalTypeLeafName(sibling));
                    if (typeDatabase.TryGetTypeRecord(sibling.SwiftTypeName, out var siblingRecord))
                        taken.Add(LeafOfTypeName(siblingRecord.CSharpTypeName.Name));
                }
            }
            taken.UnionWith(GetTypeRenameExclusions(type, typeDatabase));
            if (containerNames is not null)
                taken.UnionWith(containerNames);
            if (ownNames is not null)
                taken.UnionWith(ownNames);
            if (containerLeaf is not null)
                taken.Add(containerLeaf);
            var newLeaf = NameCollisionPolicy.ResolveTypeSideName(leaf, NameCollisionPolicy.TypeSuffixFor(type), taken.Contains);

            var @namespace = record.CSharpTypeName.Namespace;
            var newCSharpName = oldCSharpName.Substring(0, lastDot + 1) + newLeaf;
            typeDatabase.ApplyEmissionResult(type.SwiftTypeName, new TypeEmissionResult
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(@namespace, newCSharpName),
            });
            CascadeTypeRename(type, oldCSharpName, newCSharpName, @namespace, typeDatabase);
        }
    }

    private static string LeafOfTypeName(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot >= 0 ? name.Substring(dot + 1) : name;
    }

    /// <summary>
    /// Renames a nested type whose emitted C# leaf equals its container's (<c>struct Outer {
    /// final class outer {} }</c> → <c>Outer.Outer</c>): C# forbids a member named like its
    /// enclosing type (CS0542), and every container that holds a nested type projects as a C#
    /// class (a struct or class, an enum projected as a class, a caseless enum and a member-less
    /// struct facade, both static classes), so the shape would otherwise not compile. The nested
    /// type takes the kind-aware suffix (<c>OuterInfo</c>, <c>OuterKind</c>); the container keeps
    /// its name, since every other type nested in it and every cross-module reference is spelled
    /// under it.
    /// <para>The rule is stable across SDK copies: the new leaf depends only on the container's
    /// leaf, the nested type's kind, the emitted leaves of its sibling nested types and its own
    /// members and nested types (CS0542 again). The container's members are not consulted: one
    /// that projects onto the new leaf yields to it (<see cref="ComputePropertyRenames"/>, the
    /// method namer's emitted nested leaves), so a member a newer SDK adds cannot move the type.
    /// An <c>@_spi</c> nested type is not emitted, so it neither moves nor reserves a leaf. A
    /// protocol's nested types are skipped: the protocol projects as <c>I{Name}</c>.</para>
    /// </summary>
    private static void ApplyEnclosingTypeNestedRenames(TypeDecl typeDecl, ITypeDatabase typeDatabase)
    {
        if (typeDecl.Types.Count == 0 || typeDecl is ProtocolDecl
            || !typeDatabase.TryGetTypeRecord(typeDecl.SwiftTypeName, out var containerRecord))
            return;
        var containerLeaf = LeafOf(containerRecord.CSharpTypeName.Name);

        foreach (var nestedType in typeDecl.Types)
        {
            if (nestedType.IsSpiProtected
                || !typeDatabase.TryGetTypeRecord(nestedType.SwiftTypeName, out var nestedRecord))
                continue;
            var oldCSharpName = nestedRecord.CSharpTypeName.Name;
            // Read off the registered names, not the Swift ones: only a nested type C# declares
            // inside the container under the container's own leaf is the CS0542. A nested type
            // the projection lifts out of its container (`Outer.Outer` registered as `OuterOuter`)
            // or one an earlier rename already moved does not collide.
            var lastDot = oldCSharpName.LastIndexOf('.');
            if (lastDot < 0 || oldCSharpName.Substring(lastDot + 1) != containerLeaf
                || LeafOf(oldCSharpName.Substring(0, lastDot)) != containerLeaf)
                continue;

            var siblingLeaves = new HashSet<string>(StringComparer.Ordinal);
            foreach (var sibling in typeDecl.Types)
            {
                if (!ReferenceEquals(sibling, nestedType) && !sibling.IsSpiProtected)
                {
                    siblingLeaves.Add(GetNaturalTypeLeafName(sibling));
                    siblingLeaves.Add(GetRegisteredNestedTypeLeafName(sibling, typeDatabase));
                }
            }
            var ownNames = GetTypeRenameExclusions(nestedType, typeDatabase);
            var newLeaf = NameCollisionPolicy.ResolveTypeSideName(
                containerLeaf,
                NameCollisionPolicy.TypeSuffixFor(nestedType),
                n => n == containerLeaf || siblingLeaves.Contains(n) || ownNames.Contains(n));

            var @namespace = nestedRecord.CSharpTypeName.Namespace;
            var newCSharpName = oldCSharpName.Substring(0, lastDot + 1) + newLeaf;
            typeDatabase.ApplyEmissionResult(nestedType.SwiftTypeName, new TypeEmissionResult
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(@namespace, newCSharpName),
            });
            CascadeTypeRename(nestedType, oldCSharpName, newCSharpName, @namespace, typeDatabase);
        }

        static string LeafOf(string name)
        {
            var dot = name.LastIndexOf('.');
            return dot >= 0 ? name.Substring(dot + 1) : name;
        }
    }

    /// <summary>
    /// Gets the leaf (innermost) type name from a TypeSpec, for "Color Color" pattern detection.
    /// For "Module.Parent.Nested", returns "Nested". For "Optional&lt;Module.Parent.Nested&gt;",
    /// unwraps the Optional and returns "Nested".
    /// </summary>
    internal static string? GetTypeSpecLeafName(TypeSpec typeSpec)
    {
        var unwrapped = UnwrapOptionalTypeSpec(typeSpec);
        if (unwrapped is not NamedTypeSpec namedType)
            return null;

        // Traverse InnerType chain to get the leaf
        var current = namedType;
        while (current.InnerType != null)
            current = current.InnerType;

        // Return the last component of the name (after the last '.')
        var name = current.Name;
        var lastDotIndex = name.LastIndexOf('.');
        return lastDotIndex >= 0 ? name.Substring(lastDotIndex + 1) : name;
    }

    /// <summary>
    /// Unwraps Optional&lt;T&gt; to return the inner TypeSpec. Returns the input if not Optional.
    /// Returns null if the input is not a NamedTypeSpec.
    /// </summary>
    private static TypeSpec? UnwrapOptionalTypeSpec(TypeSpec typeSpec)
    {
        if (typeSpec is not NamedTypeSpec namedType)
            return null;

        var nameWithoutModule = namedType.Name.Contains('.')
            ? namedType.Name.Substring(namedType.Name.LastIndexOf('.') + 1)
            : namedType.Name;
        if (nameWithoutModule == "Optional" && namedType.GenericParameters.Count == 1)
            return UnwrapOptionalTypeSpec(namedType.GenericParameters[0]);

        return namedType;
    }

    /// <summary>
    /// Cascades a CSharpTypeName rename to all descendant types in the TypeDatabase.
    /// When a parent type is renamed (e.g., "Module.Cache" → "Module.CacheInfo"),
    /// all nested types must also be updated (e.g., "Module.Cache.Caches" → "Module.CacheInfo.Caches").
    /// </summary>
    internal static void CascadeTypeRename(TypeDecl parentType, string oldPrefix, string newPrefix,
        string @namespace, ITypeDatabase typeDatabase)
    {
        foreach (var childType in parentType.Types)
        {
            if (typeDatabase.TryGetTypeRecord(childType.SwiftTypeName, out var childRecord))
            {
                var childOldName = childRecord.CSharpTypeName.Name;
                if (childOldName.StartsWith(oldPrefix))
                {
                    var childNewName = newPrefix + childOldName.Substring(oldPrefix.Length);
                    // Finding 47: sanctioned emission-mutation path (see PrecomputeNestedTypeRenames).
                    typeDatabase.ApplyEmissionResult(childType.SwiftTypeName, new TypeEmissionResult
                    {
                        CSharpTypeName = CSharpTypeName.FromNamespaceAndName(@namespace, childNewName),
                    });
                    // Recurse into grandchildren
                    CascadeTypeRename(childType, childOldName, childNewName, @namespace, typeDatabase);
                }
            }
        }
    }

    /// <summary>
    /// Sanitizes property wrapper projected value names.
    /// Swift uses $ prefix for projected values (e.g., $volume), but $ is not valid in C# identifiers.
    /// This converts them to a valid C# name (e.g., $volume -> projectedVolume).
    /// </summary>
    /// <param name="swiftName">The original Swift property or method name.</param>
    /// <returns>A sanitized name with $ prefix converted to "projected" prefix.</returns>
    public static string SanitizePropertyWrapperName(string swiftName)
    {
        if (string.IsNullOrEmpty(swiftName))
            return swiftName;

        if (swiftName.StartsWith("$"))
            return "projected" + swiftName.Substring(1);

        return swiftName;
    }

    /// <summary>
    /// Gets the C# variable name for the buffer of a bound generic type.
    /// </summary>
    public static string GetBoundGenericBufferName(string typeName) => $"{StripVerbatimPrefix(typeName)}Buffer";

    /// <summary>
    /// Gets the name of the async callback delegate field for a method.
    /// Uses a hash to ensure uniqueness for method overloads.
    /// </summary>
    public static string GetAsyncCallbackFieldName(MethodDecl methodDecl)
        => GetAsyncCallbackFieldName(methodDecl.MangledName, methodDecl);

    /// <summary>
    /// AF13: emission-scoped overload — hashes the supplied <paramref name="baseSymbol"/>
    /// (the caller's <c>env.EmissionSymbol</c>) instead of <c>methodDecl.MangledName</c>, so the
    /// callback name tracks the promoted cdecl/wrapper symbol once the parsed model stops mutating.
    /// </summary>
    public static string GetAsyncCallbackFieldName(string baseSymbol, MethodDecl methodDecl)
    {
        var mangledHash = EmitterUtility.DeterministicHash8(baseSymbol);
        return $"s_{methodDecl.Name}Callback_{mangledHash}";
    }

    /// <summary>
    /// Gets the name of the async callback method for a method.
    /// Uses a hash to ensure uniqueness for method overloads.
    /// </summary>
    public static string GetAsyncCallbackMethodName(MethodDecl methodDecl)
        => GetAsyncCallbackMethodName(methodDecl.MangledName, methodDecl);

    /// <summary>
    /// AF13: emission-scoped overload — see <see cref="GetAsyncCallbackFieldName(string, MethodDecl)"/>.
    /// </summary>
    public static string GetAsyncCallbackMethodName(string baseSymbol, MethodDecl methodDecl)
    {
        var mangledHash = EmitterUtility.DeterministicHash8(baseSymbol);
        return $"{methodDecl.Name}OnComplete_{mangledHash}";
    }

    /// <summary>
    /// Gets the name of the async error callback delegate field for a method.
    /// Uses a hash to ensure uniqueness for method overloads.
    /// </summary>
    public static string GetAsyncErrorCallbackFieldName(MethodDecl methodDecl)
        => GetAsyncErrorCallbackFieldName(methodDecl.MangledName, methodDecl);

    /// <summary>
    /// AF13: emission-scoped overload — see <see cref="GetAsyncCallbackFieldName(string, MethodDecl)"/>.
    /// </summary>
    public static string GetAsyncErrorCallbackFieldName(string baseSymbol, MethodDecl methodDecl)
    {
        var mangledHash = EmitterUtility.DeterministicHash8(baseSymbol);
        return $"s_{methodDecl.Name}ErrorCallback_{mangledHash}";
    }

    /// <summary>
    /// Gets the name of the async error callback method for a method.
    /// Uses a hash to ensure uniqueness for method overloads.
    /// </summary>
    public static string GetAsyncErrorCallbackMethodName(MethodDecl methodDecl)
        => GetAsyncErrorCallbackMethodName(methodDecl.MangledName, methodDecl);

    /// <summary>
    /// AF13: emission-scoped overload — see <see cref="GetAsyncCallbackFieldName(string, MethodDecl)"/>.
    /// </summary>
    public static string GetAsyncErrorCallbackMethodName(string baseSymbol, MethodDecl methodDecl)
    {
        var mangledHash = EmitterUtility.DeterministicHash8(baseSymbol);
        return $"{methodDecl.Name}OnError_{mangledHash}";
    }

    /// <summary>
    /// Gets the C# method name, converting to PascalCase and resolving any collisions with property names.
    /// In Swift, a type can have both a property and a method with the same name,
    /// but C# does not allow this. Methods that collide with properties are suffixed.
    /// </summary>
    /// <param name="methodName">The original method name.</param>
    /// <param name="propertyNames">Set of property names in the same type (already in PascalCase).</param>
    /// <returns>A method name in PascalCase that doesn't collide with any property names.</returns>
    /// <summary>
    /// The private C# backing method a property accessor is emitted as (<c>Mode_Get</c>), as its
    /// declaration spells it through <see cref="PublicMethodNameContext.ForMethod"/>. Every
    /// <c>get =&gt; Mode_Get()</c> delegation reads it here, so the two cannot disagree when the
    /// property took a C# name its Swift name does not predict.
    /// </summary>
    public static string GetAccessorBackingName(MethodDecl accessorMethod)
        => GetMethodName(accessorMethod.CSharpAccessorNameInput ?? accessorMethod.Name, null);

    public static string GetMethodName(string methodName, IReadOnlySet<string>? propertyNames)
    {
        var pascalName = ToPascalCase(methodName);
        if (propertyNames != null && propertyNames.Contains(pascalName))
        {
            // Append "Method" suffix to disambiguate from property
            return NameCollisionPolicy.ResolveMethodCollisionName(pascalName, isSelfReturning: false);
        }
        return pascalName;
    }

    /// <summary>
    /// Common English verbs used as method name prefixes in .NET APIs.
    /// Used to detect whether a PascalCase method name already starts with a verb,
    /// so we can avoid adding a redundant "Get" prefix.
    /// </summary>
    private static readonly HashSet<string> _verbPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Get", "Set", "Create", "Make", "Build", "Load", "Fetch", "Find",
        "Remove", "Delete", "Clear", "Reset", "Start", "Stop", "Open", "Close",
        "Read", "Write", "Send", "Process", "Validate", "Check", "Is", "Has",
        "Can", "Add", "Update", "Refresh", "Store", "Save", "Encode", "Decode",
        "Register", "Sort", "Filter", "Format", "Render", "Configure",
        "Initialize", "Dispose", "Cancel", "Resume", "Invalidate", "Prefetch",
        "Cache", "Purge", "Run", "Execute", "Perform", "Apply", "Try",
        "Flush", "Notify", "Log", "Parse", "Merge", "Split", "Map",
        "Reduce", "Transform", "Convert", "Extract", "Insert", "Append",
        "Prepend", "Push", "Pop", "Enqueue", "Dequeue", "Show", "Hide",
        "Enable", "Disable", "Connect", "Disconnect", "Subscribe", "Unsubscribe",
        "Publish", "Emit", "Trigger", "Handle", "Observe", "Wait", "Resolve",
        "Reject", "Throw", "Catch", "Retry", "Abort", "Suspend", "Yield",
        "Allocate", "Deallocate", "Release", "Retain", "Copy", "Clone", "Move",
        "Swap", "Compare", "Contains", "Equals", "Hash", "Print", "Dump",
        "To", "From", "With", "Decompose", "Compose", "Compute", "Calculate",
        "Flatten", "Normalize", "Serialize", "Deserialize", "Marshal", "Unmarshal",
        "Dispatch", "Invoke", "Call", "Request", "Respond", "Receive",
        "Destroy", "Finalize", "Verify", "Assert", "Ensure", "Require",
        "Supply", "Provide", "Produce", "Consume", "Generate", "Derive",
        "Wrap", "Unwrap", "Pack", "Unpack", "Zip", "Unzip",
        "Attach", "Detach", "Bind", "Unbind", "Link", "Unlink",
        "Lock", "Unlock", "Acquire", "Relinquish",
        "Traverse", "Visit", "Iterate", "Enumerate", "Scan", "Seek",
        "Interpolate", "Animate", "Layout", "Measure", "Draw", "Paint",
        "Scroll", "Navigate", "Route", "Redirect",
        "Authorize", "Authenticate", "Revoke", "Grant", "Deny",
        "Increment", "Decrement", "Negate", "Invert", "Reverse", "Rotate",
        "Compress", "Decompress", "Encrypt", "Decrypt", "Sign",
        "Queue", "Schedule", "Postpone", "Defer", "Delay",
        "Broadcast", "Multicast", "Relay", "Forward",
        "Put", "Patch", "Post",
        "Accept", "Accepts", "Pass", "Passes", "Sum", "Sums",
        "Confirm", "Present", "Dismiss", "Select", "Deselect",
        "Submit", "Complete", "Finish", "Collect",
        // A zero-arg `analyze()` beside `analyze(for:)` would otherwise split one action across
        // GetAnalyzeAsync and AnalyzeAsync. Recognised as a verb rather than through a
        // sibling-overload rule so a member's name stays a function of its own signature.
        "Analyze", "Analyse",
    };

    /// <summary>
    /// Checks whether a PascalCase method name starts with a recognized verb.
    /// The verb must be followed by an uppercase letter or end of string to avoid
    /// false positives (e.g., "Caching" should not match "Cache").
    /// </summary>
    private static bool StartsWithVerb(string pascalName)
    {
        foreach (var verb in _verbPrefixes)
        {
            if (pascalName.StartsWith(verb, StringComparison.Ordinal) &&
                (pascalName.Length == verb.Length || char.IsUpper(pascalName[verb.Length])))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Strips a leading "async" or "Async" prefix from a Swift method name.
    /// Swift methods like "asyncGetString" or "AsyncData" have the async semantics
    /// expressed in the suffix ("Async") in .NET conventions, not as a prefix.
    /// </summary>
    private static string StripAsyncPrefix(string methodName)
    {
        if (methodName.Length > 5 && methodName.StartsWith("async", StringComparison.OrdinalIgnoreCase))
        {
            var rest = methodName.Substring(5);
            // "asyncGetString" → "getString", "AsyncData" → "Data"
            // Only strip if the next char is uppercase (avoids stripping from words like "asyncify")
            if (char.IsUpper(rest[0]))
                return rest;
            // "asyncGetString" (camelCase) — next char is uppercase after conversion
            // Actually for camelCase "asyncGetString", rest = "GetString" which starts uppercase. Good.
        }
        return methodName;
    }

    /// <summary>
    /// Gets the public C# method name with PascalCase, property collision resolution,
    /// verb prefix for noun-only names, async prefix stripping, and Async suffix
    /// for async methods (per .NET naming conventions).
    /// </summary>
    /// <param name="methodName">The original Swift method name.</param>
    /// <param name="isAsync">Whether the method is async.</param>
    /// <param name="hasReturnValue">Whether the method has a non-void return value.</param>
    /// <param name="propertyNames">Set of property names in the same type (already in PascalCase).</param>
    /// <returns>The public-facing method name.</returns>
    public static string GetPublicMethodName(string methodName, bool isAsync, bool hasReturnValue = false, IReadOnlySet<string>? propertyNames = null, bool isSelfReturning = false, string? parentTypeName = null, int parameterCount = 0, bool isMutating = false)
        => GetPublicMethodName(new PublicMethodNameContext(methodName, isAsync, hasReturnValue, propertyNames, isSelfReturning, parentTypeName, parameterCount, isMutating));

    /// <summary>
    /// Context-object overload of <see cref="GetPublicMethodName(string, bool, bool, IReadOnlySet{string}, bool, string, int)"/>.
    /// Holds the actual name-shaping logic; the positional overload is a thin shim. Building the context once
    /// (via <see cref="PublicMethodNameContext.ForMethod"/>) makes it impossible for a method-derived call site
    /// to silently drop a collision-shaping arg.
    /// </summary>
    public static string GetPublicMethodName(in PublicMethodNameContext ctx)
    {
        // 1. Strip leading async/Async prefix (Swift convention → .NET suffix convention)
        //    Only strip for actual async methods — a sync property named "asyncInstance"
        //    should keep its prefix to avoid getter name collisions (e.g., Instance_Get).
        var strippedName = ctx.IsAsync ? StripAsyncPrefix(ctx.MethodName) : ctx.MethodName;

        // 2. PascalCase
        var name = ToPascalCase(strippedName);

        // 3. Add "Get" prefix for noun-only names with a return value — for sync AND async, so a
        //    zero-arg async getter reads `GetWeatherAsync` rather than `WeatherAsync`, matching the
        //    sync `count() -> Int` → GetCount rule. Doing this BEFORE the property-collision check
        //    also resolves the async-getter-vs-property case cleanly (`status() async` colliding
        //    with a `status` property becomes GetStatusAsync, not StatusMethodAsync).
        //    Skip for self-returning methods (fluent/builder pattern: EqualTo(), Accessibility(), etc.)
        //    and for any method that takes arguments (the Get prefix reads as a getter, not a call).
        //    Skip mutating methods too: they advance/change state and are not getters, so a mutating
        //    `next() async -> Element?` (AsyncIteratorProtocol) stays NextAsync, not GetNextAsync —
        //    the async-sequence bridge dispatches the iterator's advance through that fixed name.
        if (ctx.HasReturnValue && !StartsWithVerb(name) && !ctx.IsSelfReturning && ctx.ParameterCount == 0 && !ctx.IsMutating)
            name = NameCollisionPolicy.ResolveGetPrefixedName(name);

        // 4. Property collision resolution (only if still colliding after verb prefix)
        if (ctx.PropertyNames != null && ctx.PropertyNames.Contains(name))
            name = NameCollisionPolicy.ResolveMethodCollisionName(name, ctx.IsSelfReturning);

        // 4b. Inherited method collision: generated C# classes inherit Dispose() from
        // IDisposable/SafeHandle. A Swift method named "dispose" PascalCase's to "Dispose",
        // colliding with the inherited method (CS0111). Suffix with "Swift" to disambiguate.
        if (_inheritedMethodCollisions.Contains(name))
        {
            name = NameCollisionPolicy.ResolveInheritedCollisionName(name);
            // The suffixed name can be a property's in turn (`disposeSwift` beside `dispose(_:)`).
            if (ctx.PropertyNames != null && ctx.PropertyNames.Contains(name))
                name = NameCollisionPolicy.ResolveMethodCollisionName(name, ctx.IsSelfReturning);
        }

        // 4c. Type name collision: C# forbids member names identical to the enclosing type (CS0542).
        // This can happen when a Swift type has a method whose PascalCase name matches the type name
        // (e.g., `DatabaseRegion.databaseRegion(_:)` → `DatabaseRegion.DatabaseRegion(Database)`).
        if (ctx.ParentTypeName != null && name == ctx.ParentTypeName)
            name = NameCollisionPolicy.ResolveGetPrefixedName(name);

        // 5. Append "Async" suffix for async methods (per .NET convention)
        if (ctx.IsAsync && !name.EndsWith("Async"))
            name = $"{name}Async";

        // 5b. Property collision on the suffixed name: step 4 checks the name before the suffix, so
        // a sibling property spelling the suffixed one (`getCountAsync` → `GetCountAsync` beside an
        // async `count`) is a CS0102 duplicate step 4 cannot see. The method yields, as it does there.
        if (ctx.IsAsync && ctx.PropertyNames != null && ctx.PropertyNames.Contains(name))
            name = $"{NameCollisionPolicy.ResolveMethodCollisionName(name[..^"Async".Length], ctx.IsSelfReturning)}Async";

        // 6. Generic-parameter collision: C# forbids a member named identically to a type parameter
        // of its declaring type (CS0102: `AnimationDescription<T>` + Swift method `t(duration:)` →
        // member `T`). Mirror the property-collision shapes so fluent members stay fluent. This
        // check runs on the FINAL name (after the Async suffix): an async `t()` on `Box<T>` is
        // already disambiguated to `TAsync` by the suffix and needs no rename, while a type
        // parameter literally named `TAsync` collides only with the suffixed form — checking the
        // pre-suffix name would miss it (CS0102) and rename the already-unique one.
        if (ctx.ParentGenericParameterNames != null && ctx.ParentGenericParameterNames.Contains(name))
            name = NameCollisionPolicy.ResolveMethodCollisionName(name, ctx.IsSelfReturning);

        return name;
    }

    /// <summary>
    /// Returns a synthetic emitter-local name that does not collide with any reserved in-scope
    /// identifier.
    /// <para>
    /// Emitters hardcode local names in their generated method bodies — <c>tag</c>, <c>result</c>,
    /// <c>resultPtr</c>, <c>handle</c>, <c>session</c>, <c>userData</c>, and similar. When a user's
    /// projected parameter or member name happens to spell the same identifier, the emitted C#
    /// fails to compile: <c>CS0136</c> (a local may not shadow an enclosing local/parameter of the
    /// same name) or <c>CS0100</c> (duplicate parameter name). This guard resolves the collision by
    /// escaping the SYNTHETIC name — never the user-facing name, which the consumer sees and must be
    /// preserved — with a <c>__</c> prefix (the convention already used for derived emitter locals
    /// such as <c>__{name}Swift</c>), escalating with a numeric suffix if the prefixed form is also
    /// taken (a user identifier can legitimately spell <c>__result</c>).
    /// </para>
    /// <para>
    /// Comparison is done on the C# verbatim-stripped form (<see cref="StripVerbatimPrefix"/>), so a
    /// reserved <c>@event</c> and a desired <c>event</c> are treated as the same identifier. The
    /// returned name is never <c>@</c>-prefixed.
    /// </para>
    /// </summary>
    /// <param name="desiredName">The synthetic local name the emitter wants to use.</param>
    /// <param name="reservedNames">In-scope identifiers (projected user parameter/member names, and
    /// any synthetic locals already allocated) that the result must not collide with.</param>
    /// <returns>The verbatim-stripped <paramref name="desiredName"/> if free, otherwise a
    /// <c>__</c>-prefixed (and, if needed, numeric-suffixed) variant guaranteed absent from
    /// <paramref name="reservedNames"/>. The result is never <c>@</c>-prefixed.</returns>
    public static string MakeNonCollidingSyntheticName(string desiredName, IReadOnlySet<string> reservedNames)
    {
        if (string.IsNullOrEmpty(desiredName))
            throw new ArgumentException("Synthetic name must be non-empty.", nameof(desiredName));

        // Normalize to the verbatim-stripped form up front and return THAT, never the raw
        // desiredName. The contract is that the result is never "@"-prefixed: synthetic emitter
        // locals are bare identifiers, and the consumer re-adds "@" only for user-facing keyword
        // names. Returning the raw desiredName on the free/empty paths would leak a "@" prefix that
        // the collision path already strips, so every return point uses the bare form.
        var bare = StripVerbatimPrefix(desiredName);
        if (string.IsNullOrEmpty(bare))
            throw new ArgumentException(
                "Synthetic name must contain an identifier after the verbatim prefix.", nameof(desiredName));
        if (reservedNames == null || reservedNames.Count == 0)
            return bare;

        // Normalize the reserved set to verbatim-stripped form once. User names may carry the C#
        // "@" verbatim prefix (e.g. "@event"); synthetic names never do, so all comparisons happen
        // on the bare identifier.
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in reservedNames)
        {
            if (!string.IsNullOrEmpty(r))
                reserved.Add(StripVerbatimPrefix(r));
        }

        if (!reserved.Contains(bare))
            return bare;

        var prefixed = "__" + bare;
        if (!reserved.Contains(prefixed))
            return prefixed;

        int suffix = 2;
        while (reserved.Contains($"{prefixed}{suffix}"))
            suffix++;
        return $"{prefixed}{suffix}";
    }

    /// <summary>
    /// The synthetic Swift parameter binding names that wrapper emitters inject into a generated
    /// <c>@_cdecl</c>/<c>@_silgen_name</c> function's flat parameter list — alongside the
    /// user-derived parameter bindings. These are the names against which a colliding user binding
    /// must be escaped (see <see cref="EscapeReservedSwiftWrapperLabel"/>).
    /// <para>
    /// The set is the union of every synthetic an emitter can add to the same signature as a user
    /// param: the indirect-result buffer pointer (<c>resultPtr</c>, <c>__resultPtr</c>), the throwing
    /// error out-param (<c>errorOut</c>, <c>errorPtr</c>), the instance-self pointer in its several
    /// spellings (<c>self_</c>, <c>_self</c>, <c>__self</c>, <c>selfObj</c>), the large-Optional /
    /// failable result buffer (<c>_resultBuf</c>), the decomposed-Optional flag pointer
    /// (<c>hasValuePtr</c>, <c>hasValue</c>), the enum discriminator (<c>tag</c>), the collection
    /// parent metadata (<c>parentMetaPtr</c>), the setter value (<c>newValue</c>), the key-path
    /// applicator (<c>_by</c>), the closure-bridge locals (<c>cdecl</c>, <c>innerError</c>), and the
    /// async-trampoline completion pair (<c>completionFn</c>, <c>completionCtx</c>), and the
    /// rebuilt receiver locals (<c>obj</c> on the ordinary member lanes, <c>__sbwSelf</c> on the
    /// protocol-extension lane): a body local of that name shadows a parameter of the same name, so
    /// the forwarded call would read the receiver for the argument.
    /// </para>
    /// <para>
    /// Over-reserving is output-safe: <see cref="EscapeReservedSwiftWrapperLabel"/> only renames a
    /// user binding that spells one of these EXACTLY, and the rename is source-local (a wrapper that
    /// does not inject the synthetic still compiles and forwards identically). Add a name here when a
    /// new emitter introduces a synthetic Swift wrapper binding that shares a signature with a user
    /// param.
    /// </para>
    /// </summary>
    public static readonly IReadOnlySet<string> ReservedSwiftWrapperParamNames =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "resultPtr", "__resultPtr",
            "errorOut", "errorPtr",
            "self_", "_self", "__self", "selfObj",
            "_resultBuf",
            "hasValuePtr", "hasValue",
            "tag",
            "parentMetaPtr",
            "newValue",
            "_by",
            "cdecl", "innerError",
            "completionFn", "completionCtx",
            "obj", "__sbwSelf",
        };

    /// <summary>
    /// Escapes a USER-derived Swift wrapper parameter's INTERNAL binding name when it would collide
    /// with a synthetic binding the emitter injects into the same <c>@_cdecl</c>/<c>@_silgen_name</c>
    /// function signature. Swift requires unique internal parameter names within one function; a
    /// duplicate makes <c>swiftc</c> reject the wrapper, which is then silently dropped from the
    /// compiled dylib — the binding compiles (generator exits 0) but crashes at runtime when the
    /// missing entry point is called (the wrapper-param-name collision class).
    /// <para>
    /// Unlike the user-FACING name (which the consumer sees and must be preserved), a wrapper's
    /// internal binding name is SOURCE-LOCAL: it is not part of the <c>@_cdecl</c> symbol (a
    /// positional C ABI), and the forwarded Swift call's EXTERNAL argument label is computed
    /// separately from <c>arg.Name</c>/<c>OriginalSwiftName</c> via <c>BuildSwiftCallArgLabel</c> —
    /// never from this binding. Renaming the internal binding is therefore output-safe, the same
    /// rationale as the Swift-keyword rename in <c>CdeclParamMapper.Map</c> (<c>{label}</c> →
    /// <c>{label}Param</c>). The bare name is returned unchanged when there is no collision, so
    /// generated Swift is byte-identical in the common (non-colliding) case.
    /// </para>
    /// </summary>
    /// <param name="label">The user-derived internal binding name the emitter is about to emit.</param>
    /// <returns><paramref name="label"/> unchanged when free, otherwise a <c>__</c>-prefixed (and, if
    /// needed, numeric-suffixed) variant guaranteed absent from
    /// <see cref="ReservedSwiftWrapperParamNames"/>.</returns>
    public static string EscapeReservedSwiftWrapperLabel(string label)
        => EscapeReservedSwiftWrapperLabel(label, reservedSiblings: null);

    /// <summary>
    /// Sibling-aware overload of <see cref="EscapeReservedSwiftWrapperLabel(string)"/>: escapes
    /// <paramref name="label"/> against the union of <see cref="ReservedSwiftWrapperParamNames"/> AND
    /// <paramref name="reservedSiblings"/> — the OTHER internal binding names emitted into the same
    /// <c>@_cdecl</c> wrapper signature (the user params' post-keyword/sanitize forms, plus any
    /// hand-emitted generic-pointer binding).
    /// <para>
    /// The global set alone closed only user-vs-synthetic collisions. It missed
    /// user-vs-SIBLING: a user param <c>tag</c> escapes to <c>__tag</c> against the global set, but a
    /// SIBLING user param literally named <c>__tag</c> is not in that set, so the two bindings still
    /// duplicate — <c>swiftc</c> rejects the wrapper and it is silently stripped from the dylib
    /// (runtime-missing entry point). Reserving the siblings here makes the escape pick <c>__tag2</c>.
    /// </para>
    /// <para>
    /// The CALLER is responsible for ensuring <paramref name="reservedSiblings"/> does not contain
    /// <paramref name="label"/>'s own binding (a param must never be escaped against itself). The
    /// per-param <c>Map</c>/<c>MapInout</c> chokepoint strips the current label before calling; a
    /// hand-emit site whose emitted binding (e.g. <c>_{label}</c>) is not itself in the sibling set
    /// passes the set unchanged. Over-reserving a name that does not equal the escape target is
    /// harmless; output stays byte-identical when there is no collision.
    /// </para>
    /// </summary>
    public static string EscapeReservedSwiftWrapperLabel(string label, IReadOnlySet<string>? reservedSiblings)
    {
        if (string.IsNullOrEmpty(label))
            return label;
        if (reservedSiblings == null || reservedSiblings.Count == 0)
            return MakeNonCollidingSyntheticName(label, ReservedSwiftWrapperParamNames);

        var combined = new HashSet<string>(ReservedSwiftWrapperParamNames, StringComparer.Ordinal);
        foreach (var sibling in reservedSiblings)
        {
            if (!string.IsNullOrEmpty(sibling))
                combined.Add(StripVerbatimPrefix(sibling));
        }
        return MakeNonCollidingSyntheticName(label, combined);
    }
}

/// <summary>
/// Allocates emitter-local "synthetic" names (e.g. <c>tag</c>, <c>result</c>, <c>resultPtr</c>,
/// <c>handle</c>, <c>session</c>, <c>userData</c>) that are guaranteed not to collide with any
/// in-scope user identifier OR with a previously allocated synthetic name in the same scope.
/// <para>
/// Emitters hardcode these local names in their generated method bodies. When a user's projected
/// parameter or member name spells the same identifier, the emitted C# fails to compile (CS0136 /
/// CS0100). This scope resolves the collision by escaping the SYNTHETIC name — never the
/// user-facing name — via <see cref="NameProvider.MakeNonCollidingSyntheticName"/>.
/// </para>
/// <para>
/// Seed the scope with the in-scope user identifiers, then call <see cref="Reserve"/> for each
/// synthetic local. Each reservation is recorded so subsequent reservations also avoid it:
/// <code>
///   var names     = new SyntheticNameScope(
///       method.CSSignature.Skip(1).Select(NameProvider.GetCSharpParameterName));
///   var result    = names.Reserve("result");     // "result"    if free, else "__result"
///   var resultPtr = names.Reserve("resultPtr");   // distinct from result AND from user params
/// </code>
/// </para>
/// </summary>
public sealed class SyntheticNameScope
{
    // Stored in verbatim-stripped form so "@event" and "event" collide as one identifier.
    private readonly HashSet<string> _reserved;

    // Preferred spelling -> the name this scope handed out for it, so repeated Mint calls agree.
    // Keyed verbatim-stripped, like _reserved: "@event" and "event" are one C# identifier, so two
    // callers asking under different spellings must get one answer. Keying the raw spelling instead
    // would reserve the identifier for the first caller and then escape the second away from it.
    private readonly Dictionary<string, string> _minted = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Creates a scope seeded with the in-scope user identifiers the synthetic names must avoid.
    /// Null or empty entries are ignored; names are normalized via
    /// <see cref="NameProvider.StripVerbatimPrefix"/>.
    /// </summary>
    public SyntheticNameScope(IEnumerable<string>? reservedUserNames = null)
    {
        _reserved = new HashSet<string>(StringComparer.Ordinal);
        if (reservedUserNames != null)
        {
            foreach (var name in reservedUserNames)
            {
                if (!string.IsNullOrEmpty(name))
                    _reserved.Add(NameProvider.StripVerbatimPrefix(name));
            }
        }
    }

    /// <summary>
    /// Returns a non-colliding name for the requested synthetic local and reserves it so later
    /// calls in this scope avoid it too.
    /// </summary>
    public string Reserve(string desiredName)
    {
        var chosen = NameProvider.MakeNonCollidingSyntheticName(desiredName, _reserved);
        _reserved.Add(NameProvider.StripVerbatimPrefix(chosen));
        return chosen;
    }

    /// <summary>
    /// Mints — or hands back the already-minted — name for a generated local whose preferred
    /// spelling is <paramref name="desiredName"/>. Unlike <see cref="Reserve"/>, asking twice for
    /// the same spelling yields the same name, so independent emission steps that each need "the
    /// local called <c>resultPtr</c>" agree without threading the resolved string between them.
    /// </summary>
    public string Mint(string desiredName)
    {
        if (string.IsNullOrEmpty(desiredName))
            return desiredName;
        var key = NameProvider.StripVerbatimPrefix(desiredName);
        if (_minted.TryGetValue(key, out var existing))
            return existing;
        var chosen = Reserve(desiredName);
        _minted[key] = chosen;
        return chosen;
    }

    /// <summary>
    /// Mints a name whose preferred spelling was built by concatenating a suffix onto a
    /// possibly-verbatim (<c>@</c>-prefixed) user identifier. The <c>@</c> only means anything when
    /// the whole identifier is a C# keyword, and a suffixed one no longer is — but the emitters
    /// have always carried it through, so dropping it would rewrite the spelling of every such name
    /// whether or not anything collided. A name that does not have to move therefore comes back
    /// exactly as asked; one that does comes back in the escaped (non-verbatim) form.
    /// </summary>
    public string MintComposed(string desiredName)
    {
        if (string.IsNullOrEmpty(desiredName))
            return desiredName;
        var minted = Mint(desiredName);
        return minted == NameProvider.StripVerbatimPrefix(desiredName) ? desiredName : minted;
    }

    /// <summary>
    /// True if the (verbatim-normalized) name is already reserved in this scope — either seeded as
    /// a user identifier or previously returned by <see cref="Reserve"/>.
    /// </summary>
    public bool IsReserved(string name)
        => !string.IsNullOrEmpty(name) && _reserved.Contains(NameProvider.StripVerbatimPrefix(name));
}

/// <summary>
/// Resolved, collision-safe names for the synthetic locals that the sync-wrapper emission path
/// hardcodes into the generated C# wrapper body and P/Invoke call: the indirect-result buffer
/// pointer (<c>resultPtr</c>), the decomposed-optional flag pointer (<c>hasValuePtr</c>), the
/// non-cdecl indirect-result register (<c>swiftIndirectResult</c>), the constructor buffer
/// pointer (<c>bufferPtr</c>), and the return/inner type-metadata temporaries
/// (<c>returnMetadata</c>, <c>innerMetadata</c>).
/// <para>
/// These names are referenced by string convention across three phases that must agree:
/// the synthetic P/Invoke parameter added by <c>PInvokeSignatureBuilder</c> (which drives the
/// positional call argument through <c>CallArgumentsString</c>), the allocation snippets built by
/// <c>MethodMarshalPlanBuilder</c>, and the return-value marshalling in <c>WrapperEmitter.Return</c>.
/// A user parameter that projects to the same C# identifier would shadow the body local (CS0136).
/// Resolving the names once here — seeded from the same projected parameter names that
/// <c>ResolveReturnLocalName</c> uses — and sharing them via <see cref="MethodEnvironment"/> keeps
/// all three phases consistent while escaping the SYNTHETIC name (never the user-facing one).
/// </para>
/// <para>
/// Each name is resolved eagerly in a fixed order so the result is independent of which phase
/// reads it first. <see cref="SyntheticNameScope.Reserve"/> returns the bare spelling unless a user
/// parameter collides, so generated output is byte-identical for the overwhelmingly common
/// non-colliding case. The <c>_</c>-prefixed internal temporaries (<c>_cdeclBuf</c>,
/// <c>_cdeclResultLive</c>, <c>_bufSize</c>, <c>_innerSize</c>, <c>_cdeclResult</c>, and the
/// asynchronous lanes' <c>_tcs</c>, <c>_asyncCallHolder</c>, <c>_asyncDeferredList</c>,
/// <c>_sbwCancelKey</c>, <c>_cancelRegistration</c>) and the indexed <c>tupleResult{i}Ptr</c> family
/// are NOT resolved here — a public Swift API parameter spelling one of those is not a realistic
/// collision, and they remain string literals in their emitters. Every spelling WITHOUT that prefix
/// is resolved here, because nothing about it marks it as belonging to the generated code.
/// </para>
/// </summary>
public sealed class SyntheticLocalNames
{
    /// <summary>Indirect-result / @_cdecl payload buffer pointer (most common synthetic local).</summary>
    public string ResultPtr { get; }

    /// <summary>Decomposed-Optional has-value flag pointer.</summary>
    public string HasValuePtr { get; }

    /// <summary>Non-cdecl indirect-result register struct.</summary>
    public string SwiftIndirectResult { get; }

    /// <summary>Constructor frozen-with-ref-field buffer pointer (aliased to <see cref="ResultPtr"/>).</summary>
    public string BufferPtr { get; }

    /// <summary>Return-type metadata temporary used to size the result buffer.</summary>
    public string ReturnMetadata { get; }

    /// <summary>Inner-type metadata temporary for decomposed Optional returns.</summary>
    public string InnerMetadata { get; }

    /// <summary>Self-type metadata temporary in the failable-initializer factory.</summary>
    public string SelfMetadata { get; }

    /// <summary>Optional-of-Self metadata temporary in the failable-initializer factory.</summary>
    public string OptionalMetadata { get; }

    /// <summary>Heap buffer the failable-initializer factory receives <c>Optional&lt;Self&gt;</c> into.</summary>
    public string ResultBuffer { get; }

    /// <summary>Optional discriminator byte read out of the failable-initializer result buffer.</summary>
    public string Tag { get; }

    /// <summary>Payload buffer carved out of the failable-initializer result buffer.</summary>
    public string PayloadBuffer { get; }

    /// <summary>Existential container read back from a wrapper's existential return.</summary>
    public string ExistentialResult { get; }

    /// <summary>Converted native value a <c>Result</c>-returning member marshals through.</summary>
    public string SwiftResult { get; }

    /// <summary>Converted native value the direct-return marshalling path reads back through.</summary>
    public string SwiftResultValue { get; }

    /// <summary>Flag the wrapper body pins the receiver's native handle through.</summary>
    public string Success { get; }

    /// <summary>GC handle an asynchronous member hands to the native call as its callback context.</summary>
    public string AsyncHandle { get; }

    // One name per preferred spelling, so the site that DECLARES a local and every site that READS
    // it get the same answer no matter which asks first.
    private readonly SyntheticNameScope _scope;

    private SyntheticLocalNames(SyntheticNameScope scope)
    {
        _scope = scope;
        // Fixed resolution order → access-order independent. Reserve records each chosen name so
        // the (vanishingly unlikely) case where two synthetics escape into the same identifier is
        // still kept distinct.
        ResultPtr = Local("resultPtr");
        HasValuePtr = Local("hasValuePtr");
        SwiftIndirectResult = Local("swiftIndirectResult");
        BufferPtr = Local("bufferPtr");
        ReturnMetadata = Local("returnMetadata");
        InnerMetadata = Local("innerMetadata");
        SelfMetadata = Local("selfMetadata");
        OptionalMetadata = Local("optionalMetadata");
        ResultBuffer = Local("resultBuffer");
        Tag = Local("tag");
        PayloadBuffer = Local("payloadBuffer");
        ExistentialResult = Local("existentialResult");
        SwiftResult = Local("_swiftResult");
        SwiftResultValue = Local("swiftResult");
        Success = Local("success");
        AsyncHandle = Local("handle");
    }

    /// <summary>
    /// Mints — or hands back the already-minted — collision-safe name for a generated body local
    /// whose preferred spelling is <paramref name="preferredSpelling"/>. The spelling comes back
    /// unchanged unless a parameter of this member (or another local minted here) already holds it,
    /// so generated output is unchanged for the non-colliding case. Asking twice for the same
    /// spelling within one member always yields the same name.
    /// </summary>
    public string Local(string preferredSpelling) => _scope.Mint(preferredSpelling);

    /// <summary>
    /// <see cref="Local"/> for a spelling the emitter composed by suffixing a possibly-verbatim
    /// (<c>@</c>-prefixed) parameter name — see <see cref="SyntheticNameScope.MintComposed"/>. A
    /// name that need not move keeps the exact spelling asked for, verbatim marker and all.
    /// </summary>
    public string LocalComposed(string preferredSpelling) => _scope.MintComposed(preferredSpelling);

    /// <summary>
    /// Resolves the synthetic-local bundle for a method, seeded from every identifier the member's
    /// parameters occupy in its body — both spellings of each emitted parameter, the public one and
    /// the marshalling base that also lives there as a <c>ref</c> alias when a sibling shadows one
    /// of its derived locals, AND the scratch locals those parameters spawn by suffixing
    /// (<see cref="NameProvider.GetParameterDerivedLocalNames"/>). Declared parameters the signature
    /// builders drop contribute none of the three, so a name only a dropped parameter holds cannot
    /// move a body local.
    /// <para>
    /// The derived family belongs in the seed rather than being minted at its own emission site: the
    /// emitters compose those names as bare strings and the signature builder reads them back the
    /// same way, so minting them here would only hand back the synthetic name they collide with —
    /// <see cref="SyntheticNameScope.Mint"/> answers one name per spelling. Seeding instead moves the
    /// synthetic, which every reader already reaches through these properties.
    /// </para>
    /// </summary>
    public static SyntheticLocalNames Resolve(MethodDecl method)
        => new SyntheticLocalNames(new SyntheticNameScope(
            NameProvider.GetEmittedParameterNames(method)
                .Concat(NameProvider.GetParameterDerivedLocalNames(method))));
}

/// <summary>
/// The C# names <see cref="NameProvider.ComputeCaseNameMap"/> gives an enum's cases, keyed by the
/// case declaration itself: two cases may share a Swift base name, so the name cannot be the key.
/// </summary>
public sealed class EnumCaseNameMap
{
    private readonly Dictionary<EnumCaseDecl, string> _names = new(ReferenceEqualityComparer.Instance);

    internal void Add(EnumCaseDecl caseDecl, string name) => _names[caseDecl] = name;

    /// <summary>The C# name of <paramref name="caseDecl"/>.</summary>
    public string this[EnumCaseDecl caseDecl] => _names[caseDecl];

    /// <summary>Whether the map names <paramref name="caseDecl"/>, and its C# name if so.</summary>
    public bool TryGetValue(EnumCaseDecl caseDecl, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? name)
        => _names.TryGetValue(caseDecl, out name);

    /// <summary>Every case's C# name.</summary>
    public IEnumerable<string> Values => _names.Values;
}
