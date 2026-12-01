// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Text.RegularExpressions;

namespace BindingsGeneration;

public class GenericSignatureParser
{
    /// <summary>
    /// Parses a generic signature and its sugared signature into a list of GenericArgumentDecl.
    /// </summary>
    /// <param name="genericSignature">The generic signature to parse. </param>
    /// <param name="sugaredSignature">The sugared signature to parse. </param>
    /// <returns>A list of GenericArgumentDecl.</returns>
    public static List<GenericArgumentDecl> ParseGenericSignature(string? genericSignature, string? sugaredSignature)
    {
        if (string.IsNullOrWhiteSpace(genericSignature))
            return [];

        genericSignature = genericSignature[1..^1];

        // Fallback: if sugared signature is missing, use the generic signature itself
        // Type parameter names will be τ_0_0 style instead of T/U, but C# uses T0/T1 anyway
        if (string.IsNullOrWhiteSpace(sugaredSignature))
            sugaredSignature = genericSignature;
        else
            sugaredSignature = sugaredSignature[1..^1];

        var genericParams = ExtractGenericParams(genericSignature);
        var sugaredParams = NameOpaqueParameters(genericParams, ExtractGenericParams(sugaredSignature));

        var paramMap = genericParams.Zip(sugaredParams, (gen, sug) => (gen, sug)).ToDictionary(x => x.gen, x => x.sug);

        var (constraints, concretePinnedParams, markerConstrainedParams) = ExtractConstraints(genericSignature);

        return genericParams.Select(typeName =>
            new GenericArgumentDecl(
                typeName,
                paramMap[typeName],
                constraints.Where(c => c.Path[0] == typeName && c.Path.Length == 1).ToList(),
                constraints.Where(c => c.Path[0] == typeName && c.Path.Length > 1).ToList(),
                UnrepresentableConcreteSameTypePins: concretePinnedParams.TryGetValue(typeName, out var pins) ? pins : null,
                HasDroppedNominalMarkerConstraint: markerConstrainedParams.Contains(typeName)
            )
        ).ToList();
    }

    /// <summary>
    /// Pairs every parameter of the canonical signature with a name. An opaque parameter
    /// (<c>func measure(_ s: some Shape)</c>) is an implicit generic parameter the compiler appends
    /// at the declaration's own depth, after its explicit ones, and the digester's sugared signature
    /// names only the explicit ones: inside a generic context (where a sugared signature exists at
    /// all) <c>&lt;τ_0_0, τ_1_0 where τ_1_0 : M.Shape&gt;</c> arrives beside <c>&lt;T&gt;</c>. Such a
    /// parameter has no source name, so it keeps its canonical one, exactly as every parameter does
    /// when the digester writes no sugared signature. That name is a valid Swift identifier and
    /// names nothing else in the declaration.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The lists differ in a way opaque parameters do not explain: more names than parameters, or a
    /// nameless parameter at an outer depth (only the declaration's own depth can hold one).
    /// </exception>
    private static List<string> NameOpaqueParameters(List<string> genericParams, List<string> sugaredParams)
    {
        if (genericParams.Count == sugaredParams.Count)
            return sugaredParams;
        if (sugaredParams.Count > genericParams.Count)
            throw new InvalidOperationException("Generic and sugared parameter counts do not match.");

        var unnamed = genericParams.Skip(sugaredParams.Count).ToList();
        var innermostDepth = genericParams.Select(CanonicalDepth).Max();
        if (innermostDepth < 0 || unnamed.Any(p => CanonicalDepth(p) != innermostDepth))
            throw new InvalidOperationException("Generic and sugared parameter counts do not match.");

        return sugaredParams.Concat(unnamed).ToList();
    }

    /// <summary>The depth of a canonical generic parameter (<c>τ_1_0</c> → 1), or -1 for any other name.</summary>
    private static int CanonicalDepth(string parameter)
    {
        if (!parameter.StartsWith("τ_", StringComparison.Ordinal))
            return -1;
        var rest = parameter.AsSpan(2);
        var underscore = rest.IndexOf('_');
        return underscore > 0 && int.TryParse(rest[..underscore], out var depth) ? depth : -1;
    }

    /// <summary>
    /// Extracts the generic parameters from a generic signature.
    /// </summary>
    /// <param name="signature">The generic signature to extract parameters from.</param>
    /// <returns>A list of generic parameters.</returns>
    private static List<string> ExtractGenericParams(string signature)
    {
        var whereIndex = signature.IndexOf("where", StringComparison.OrdinalIgnoreCase);
        if (whereIndex >= 0)
            signature = signature[..whereIndex];

        return signature.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    /// <summary>
    /// Extracts the constraints from a generic signature.
    /// </summary>
    /// <param name="signature">The generic signature to extract constraints from.</param>
    /// <returns>
    /// The representable constraints, plus — keyed by root generic-parameter name — the clause text
    /// of each dropped same-type concrete pin (see <see cref="ParseConstraint"/>). The pin map feeds
    /// <see cref="GenericArgumentDecl.UnrepresentableConcreteSameTypePins"/>.
    /// </returns>
    private static (List<GenericParameterConformance> Constraints, Dictionary<string, List<string>> ConcretePinnedParams, HashSet<string> MarkerConstrainedParams)
        ExtractConstraints(string signature)
    {
        var whereIndex = signature.IndexOf("where", StringComparison.OrdinalIgnoreCase);
        if (whereIndex == -1)
            return (new List<GenericParameterConformance>(), new Dictionary<string, List<string>>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));

        var constraintsSection = signature[(whereIndex + "where".Length)..];
        // Split at top-level commas only. A constructed-generic constraint target
        // (e.g. `KeyPath<Intent, Parameter>`) carries an inner comma that a naive
        // `Split(',')` would tear apart, producing fragments that throw downstream.
        var constraintClauses = SwiftTypeListText.SplitTopLevelCommas(constraintsSection);

        // The parameters this signature declares, used to tell a same-type target that names ONE
        // concrete type from one that relates parameters. Signatures arrive in both spellings —
        // desugared (`τ_0_0`) and sugared (`Value`, `Self`, `Entity`) — so a target cannot be
        // classified by looking for `τ_`; it has to be compared against the names actually
        // declared here.
        var declaredParams = new HashSet<string>(ExtractGenericParams(signature), StringComparer.Ordinal);

        // ParseConstraint returns null for constraints it cannot represent (constructed
        // generic / non-qualified targets) so a single unrepresentable constraint never
        // propagates a throw that would silently drop the whole enclosing decl. When the
        // dropped constraint is a same-type pin to a concrete type, the clause is recorded
        // under its root parameter so downstream admissibility gates still see the
        // single-specialization confinement the dropped constraint expressed — and can tell one
        // dropped pin from another, which a bare per-parameter flag could not.
        var parsed = new List<GenericParameterConformance>();
        var concretePinnedParams = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var markerConstrainedParams = new HashSet<string>(StringComparer.Ordinal);
        foreach (var clause in constraintClauses)
        {
            var pc = ParseConstraint(clause, declaredParams, out var droppedConcretePin, out var droppedNominalMarkerRoot);
            if (pc != null)
                parsed.Add(pc);
            else if (droppedConcretePin is { } pin)
            {
                if (!concretePinnedParams.TryGetValue(pin.Root, out var pins))
                    concretePinnedParams[pin.Root] = pins = new List<string>();
                pins.Add(pin.Clause);
            }
            else if (droppedNominalMarkerRoot != null)
                markerConstrainedParams.Add(droppedNominalMarkerRoot);
        }

        return (parsed, concretePinnedParams, markerConstrainedParams);
    }

    /// <summary>
    /// True when <paramref name="target"/> names any of the signature's own generic parameters,
    /// which makes a same-type target a FAMILY relationship (`== Foo&lt;Value&gt;`, one open form
    /// per specialization) rather than a pin to a single concrete type
    /// (`== Measurement&lt;UnitDuration&gt;`).
    /// </summary>
    /// <remarks>
    /// Two things narrow the match, and both exist to stop a concrete pin from being misread as a
    /// family (which would let a confined member reach the open-erasure path again):
    /// <list type="bullet">
    ///   <item>Matching is whole-identifier, not substring — a signature declaring <c>Unit</c> must
    ///     not read <c>Measurement&lt;UnitDuration&gt;</c> as referencing it.</item>
    ///   <item>A dot-qualified segment is skipped. <c>Foundation.Measurement</c> names a nominal
    ///     type; a generic parameter is always referenced unqualified (<c>Value</c>, <c>τ_0_1</c>),
    ///     optionally followed by a member path. Without this, a signature that happens to declare
    ///     a parameter named <c>Measurement</c> would read the fully-concrete
    ///     <c>Foundation.Measurement&lt;Foundation.UnitDuration&gt;</c> as a family.</item>
    /// </list>
    /// </remarks>
    private static bool ReferencesDeclaredParameter(string target, HashSet<string> declaredParams)
    {
        if (declaredParams.Count == 0)
            return false;

        var start = -1;
        for (int i = 0; i <= target.Length; i++)
        {
            bool isIdentChar = i < target.Length && (char.IsLetterOrDigit(target[i]) || target[i] == '_');
            if (isIdentChar)
            {
                if (start < 0) start = i;
                continue;
            }
            if (start >= 0)
            {
                bool isQualifiedSegment = start > 0 && target[start - 1] == '.';
                if (!isQualifiedSegment && declaredParams.Contains(target[start..i]))
                    return true;
                start = -1;
            }
        }
        return false;
    }

    /// <summary>
    /// Parses a constraint clause into a Conformance object.
    /// </summary>
    /// <param name="clause">The constraint clause to parse.</param>
    /// <param name="droppedConcretePin">
    /// Set when this clause is a dropped same-type (<c>==</c>) constraint pinning a parameter to a
    /// concrete target — either a non-nominal one (<c>RowDecoder == ()</c>) or a fully-concrete
    /// constructed generic (<c>RowDecoder == Measurement&lt;UnitDuration&gt;</c>). Such a clause
    /// confines the owning member to a single specialization; the target is unrepresentable so the
    /// constraint itself is dropped, but the confinement must survive for the open-constructor-erasure
    /// admissibility gate. <c>Root</c> is the parameter the clause is rooted at; <c>Clause</c> is the
    /// clause's own <c>subject.path==target</c> text, which lets a consumer tell a pin the parent type
    /// declared from one an extension added. Null for representable constraints, protocol/layout
    /// constraints, and constructed-generic targets that name a declared parameter (family
    /// relationships, not single-specialization pins).
    /// </param>
    /// <returns>
    /// A Conformance object, or null when the clause cannot be represented as a nominal
    /// conformance — specifically when the constraint target is a constructed generic
    /// (e.g. <c>ParameterKeyPath : KeyPath&lt;Intent, Parameter&gt;</c>).
    /// <see cref="GenericParameterConformance.ConformanceTarget"/> is a non-generic
    /// <see cref="SwiftTypeName"/>; stripping the generic to its outer name would record
    /// a weaker (and wrong) constraint, so the unrepresentable constraint is dropped
    /// instead. Returning null here is preferable to throwing: the throw propagates up to
    /// <c>SwiftABIParser.HandleNode</c>, which swallows it and silently discards the entire
    /// enclosing decl rather than just the one constraint.
    /// </returns>
    private static GenericParameterConformance? ParseConstraint(
        string clause,
        HashSet<string> declaredParams,
        out (string Root, string Clause)? droppedConcretePin,
        out string? droppedNominalMarkerRoot)
    {
        droppedConcretePin = null;
        droppedNominalMarkerRoot = null;

        // The operator is the first top-level `==` or `:`. A target can hold either character inside
        // its own brackets — a labelled tuple (`(a: Swift.Int, b: Swift.Int)`), a dictionary
        // (`[Swift.String : Swift.Int]`) — so a plain split on every occurrence would tear it.
        var sameTypeIndex = IndexOfTopLevel(clause, "==");
        var conformanceIndex = sameTypeIndex >= 0 ? -1 : IndexOfTopLevel(clause, ":");
        bool isSameType = sameTypeIndex >= 0;
        var operatorIndex = isSameType ? sameTypeIndex : conformanceIndex;
        var parts = operatorIndex < 0
            ? Array.Empty<string>()
            : new[] { clause[..operatorIndex].Trim(), clause[(operatorIndex + (isSameType ? 2 : 1))..].Trim() };
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
        {
            throw new InvalidOperationException($"Invalid constraint clause: {clause}");
        }

        var target = parts[0].Split('.');
        var conformanceTarget = parts[1];

        // A same-type (`==`) constraint pinning a parameter to a concrete, non-constructed-generic
        // target (`RowDecoder == ()`) confines the owning member to one specialization. The target
        // is dropped as unrepresentable below, but `droppedConcretePin` carries the confinement
        // forward so the open-ctor-erasure gate refuses a `_SBW_CI_`/GSF wrapper that would not
        // compile against the unconstrained type. Constructed-generic same-type targets
        // (`== Foo<τ_0_1>`) are excluded: they relate parameters (a family), and that open form
        // already compiles, so flagging them would drop currently-working constructors. A
        // constructed-generic target that names NO declared parameter
        // (`== Measurement<UnitDuration>`) is not a family — it is one fully-concrete type, so it
        // pins exactly like `== ()` does.
        bool isSameTypeConcretePin = isSameType
            && (!conformanceTarget.Contains('<') || !ReferencesDeclaredParameter(conformanceTarget, declaredParams));

        // A constructed-generic target carries angle brackets and is not a nominal type.
        // Drop the constraint rather than feeding it to FromModuleQualifiedName (which
        // throws on '<') or stripping it to a misleading outer-name conformance. The pin
        // must still be recorded on the way out: this return precedes every other drop site,
        // so leaving it unset loses a fully-concrete pin without a trace and the open-erasure
        // gate then admits a constructor whose emitted conformance cannot compile.
        if (conformanceTarget.Contains('<'))
        {
            if (isSameTypeConcretePin) droppedConcretePin = (target[0], $"{parts[0]}=={conformanceTarget}");
            return null;
        }

        // Layout/marker keyword constraints (AnyObject, Sendable, Any, Copyable, ...) are not
        // representable as a nominal SwiftTypeName. They appear EITHER unqualified (a bare keyword,
        // which would make FromModuleQualifiedName throw — it requires a '.') OR qualified by the
        // standard library module (`Swift.Sendable`). Any non-module-qualified target that reached
        // FromModuleQualifiedName would throw and propagate to SwiftABIParser.HandleNode, which
        // discards the ENTIRE enclosing decl instead of just this one constraint. Drop the
        // constraint (return null) — the soft loss of one constraint is preferable to losing the decl.
        //
        // The match is module-qualified, mirroring IsStdlibMarkerProtocol everywhere else: a
        // protocol from a NON-stdlib module that merely shares one of these names
        // (`SomeModule.Sendable`) is a real user protocol carrying a witness table, so it must NOT
        // be dropped — it falls through to the nominal-conformance path below, which both keeps the
        // conformance and (via GenericConformances.Count) feeds the enum-demotion gate naturally.
        var lastDot = conformanceTarget.LastIndexOf('.');
        var simpleTarget = lastDot >= 0 ? conformanceTarget[(lastDot + 1)..] : conformanceTarget;
        var markerModule = lastDot >= 0 ? conformanceTarget[..lastDot] : null;
        // The protocol-kind markers match IsStdlibMarkerProtocol (Sendable/Escapable/Copyable/
        // SendableMetatype/BitwiseCopyable); AnyObject and Any are added here because they are
        // unrepresentable layout/keyword constraints the parser must also drop, not nominal protocols.
        var isStdlibMarkerName = simpleTarget is "AnyObject" or "Sendable" or "Escapable"
            or "Copyable" or "SendableMetatype" or "BitwiseCopyable" or "Any";
        if (isStdlibMarkerName && markerModule is null or "Swift")
        {
            if (isSameTypeConcretePin) droppedConcretePin = (target[0], $"{parts[0]}=={conformanceTarget}");
            // A module-qualified protocol-kind marker (e.g. `Swift.Sendable`) was a nominal
            // GenericParameterConformance before this drop existed; the enum-demotion gate keys
            // off "param has any conformance", so record the root to preserve that signal.
            else if (!isSameType && conformanceTarget.Contains('.')) droppedNominalMarkerRoot = target[0];
            return null;
        }
        if (!conformanceTarget.Contains('.'))
        {
            if (isSameTypeConcretePin) droppedConcretePin = (target[0], $"{parts[0]}=={conformanceTarget}");
            return null;
        }

        // The guards above cover the '<' and missing-dot shapes the factory throws on, but not a
        // target that is all separators around one segment (`.Foo`, `Foo.`): it contains a dot, so it
        // reaches the factory, which splits away the empties and throws on the single segment left.
        // That throw propagates to SwiftABIParser.HandleNode, which discards the ENTIRE enclosing decl
        // rather than this one clause, so check the same condition here and drop like the shapes above.
        if (conformanceTarget.Split('.', StringSplitOptions.RemoveEmptyEntries).Length < 2)
        {
            if (isSameTypeConcretePin) droppedConcretePin = (target[0], $"{parts[0]}=={conformanceTarget}");
            return null;
        }

        // Deliberately the throwing factory rather than its Try* counterpart, which additionally
        // refuses a target rooted at an unsubstituted generic parameter (`τ_1_0.Element`). That
        // refusal is right where a name is meant to identify a type, and wrong here: a cross-parameter
        // same-type clause is stored with the OTHER parameter in Module and its associated type in
        // Name, and the concrete-specialization engine decodes exactly that pair to reject conformer
        // pairings whose associated types do not line up. Dropping the clause loses the coupling, and
        // the specialization planner then emits the full cartesian — including pairings whose Swift
        // wrapper bodies cannot compile.
        //
        // A structural same-type target (a tuple, an array or dictionary in sugar, a function type)
        // takes this path too. Its Module and Name are fragments, but every reader of a concrete
        // target compares or prints its full text (ToString / ModuleQualifiedName), which is what
        // keeps a conformer whose associated type is a different type out of the specializations.
        ConformanceKind kind = isSameType ? ConformanceKind.ConcreteType : ConformanceKind.Protocol;
        return new GenericParameterConformance(target, SwiftTypeName.FromModuleQualifiedName(conformanceTarget), kind);
    }

    /// <summary>
    /// Parses a raw generic signature into a faithful, lossless <see cref="GenericSignatureModel"/>
    /// (Finding 19). Every conformance (<c>:</c>) and same-type (<c>==</c>) clause survives with its
    /// target text intact — nothing is dropped — so this one parse is the single grammar that every
    /// downstream predicate queries, replacing the per-site substring scans and bespoke regexes.
    ///
    /// <para>
    /// Constraints are read from BOTH the parameter section and the <c>where</c> section. Swift's
    /// api-digester renders protocol inheritance inline (<c>&lt;τ_0_0 : AnyObject&gt;</c>, no
    /// <c>where</c>), while method/function constraints use a <c>where</c> clause
    /// (<c>&lt;τ_0_0 where τ_0_0 : Swift.Equatable&gt;</c>); both are the same kind of requirement, so
    /// <c> where </c> is treated as a clause separator and the whole signature flows through one
    /// top-level comma split.
    /// </para>
    ///
    /// <para>
    /// Unlike <see cref="ParseGenericSignature"/>, this does NOT throw or drop on
    /// constructed-generic / unqualified / marker targets: it is a read-only structural view used by
    /// emitter/parser predicates, never a source of <see cref="GenericParameterConformance"/> records
    /// (whose careful drop semantics gate downstream admissibility). The two are intentionally
    /// separate.
    /// </para>
    /// </summary>
    public static GenericSignatureModel ParseSignature(string? rawSignature)
    {
        if (string.IsNullOrWhiteSpace(rawSignature))
            return GenericSignatureModel.Empty;

        var sig = rawSignature.Trim();
        // Strip the single outer <...> wrapper. Strip exactly one bracket each end — a greedy trim
        // would eat the closing bracket of a generic same-type target like `== Dictionary<K, V>`.
        if (sig.StartsWith("<", StringComparison.Ordinal) && sig.EndsWith(">", StringComparison.Ordinal))
            sig = sig[1..^1];

        // Fold the where-section into the parameter section: constraints can live in either, and
        // both are the same kind of requirement (protocols inline them, methods use `where`).
        sig = sig.Replace(" where ", ", ", StringComparison.Ordinal);

        var parameters = new List<string>();
        var requirements = new List<GenericRequirement>();

        foreach (var rawClause in SwiftTypeListText.SplitTopLevelCommas(sig))
        {
            var clause = rawClause.Trim();
            if (clause.Length == 0)
                continue;

            // Same-type (`==`) takes precedence: the operator never appears inside a LHS path, so the
            // first top-level occurrence is the real operator. A naive `IndexOf` would also be wrong
            // for a target carrying angle-bracketed inner punctuation, hence the depth-aware scan.
            var eqIdx = IndexOfTopLevel(clause, "==");
            if (eqIdx >= 0)
            {
                var lhs = clause[..eqIdx].Trim();
                var rhs = clause[(eqIdx + 2)..].Trim();
                if (lhs.Length > 0 && rhs.Length > 0)
                    requirements.Add(new GenericRequirement(SplitPath(lhs), rhs, GenericRequirementKind.SameType));
                continue;
            }

            var colonIdx = IndexOfTopLevel(clause, ":");
            if (colonIdx >= 0)
            {
                var lhs = clause[..colonIdx].Trim();
                var rhs = clause[(colonIdx + 1)..].Trim();
                if (lhs.Length > 0 && rhs.Length > 0)
                    requirements.Add(new GenericRequirement(SplitPath(lhs), rhs, GenericRequirementKind.Conformance));
                continue;
            }

            // No operator: a bare parameter declaration (τ_0_0, τ_1_0, Self).
            parameters.Add(clause);
        }

        return new GenericSignatureModel(parameters, requirements);
    }

    /// <summary>Splits a requirement LHS into its dotted path (<c>τ_0_0.Element</c> → <c>["τ_0_0", "Element"]</c>).</summary>
    private static IReadOnlyList<string> SplitPath(string lhs)
        => lhs.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Index of the first occurrence of <paramref name="op"/> in <paramref name="s"/> at nesting
    /// depth 0, or -1. Keeps an operator that appears inside a target — the label colon of a tuple
    /// (<c>(a: Swift.Int, b: Swift.Int)</c>) or the key colon of a dictionary — from being mistaken
    /// for the clause operator.
    /// </summary>
    private static int IndexOfTopLevel(string s, string op)
    {
        int depth = 0;
        for (int i = 0; i + op.Length <= s.Length; i++)
        {
            char c = s[i];
            if (c is '<' or '(' or '[') { depth++; continue; }
            // The `>` of a function arrow (`->`) closes nothing.
            if (c == '>' && !(i > 0 && s[i - 1] == '-')) { if (depth > 0) depth--; continue; }
            if (c is ')' or ']') { if (depth > 0) depth--; continue; }
            if (depth == 0 && string.CompareOrdinal(s, i, op, 0, op.Length) == 0)
                return i;
        }
        return -1;
    }
}
