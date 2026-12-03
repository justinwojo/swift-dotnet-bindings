// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using Newtonsoft.Json;

namespace BindingsGeneration;

/// <summary>
/// Maps protocol constraints to known conforming types for concrete specialization.
/// When a Swift method has a generic parameter constrained to a protocol with associated types
/// or Self requirements (e.g., <c>func hash&lt;D: DataProtocol&gt;(data: D)</c>), C# cannot express
/// that constraint. This engine discovers concrete conformers and enables emitting one C# overload
/// per conformer.
///
/// Conformer sources:
/// 1. Module-local ABI — TypeConformance records on structs/classes/enums in the same module
/// 2. Specialization hints — manual protocol→conformer mappings in specialization-hints.json
///    for cross-module or standard library conformances
/// </summary>
public class ConcreteSpecializationEngine
{
    private readonly ITypeDatabase _typeDatabase;
    private readonly Dictionary<string, List<ConcreteConformer>> _hintConformers;
    private readonly Dictionary<string, List<ConcreteConformer>> _abiConformers;
    private readonly HashSet<string> _abiIndexedTypes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _wrapperInaccessibleAbiTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _abiDeclaredProtocolsByType =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProtocolDecl> _abiProtocols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypeDecl> _abiTypeDecls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _surfacedInterfacesByType = new(StringComparer.Ordinal);
    private readonly string? _currentModuleName;
    private ModuleDecl? _indexedModule;
    private string? _indexedModuleName;
    private HashSet<string>? _indexedModuleDependencies;
    // The conformance graph of the module currently being indexed — supplies associated-type
    // witnesses (Element → Swift.Int) that swiftc elided as redundant typealiases. Captured at
    // the top of IndexModuleConformances and consumed while building each ConcreteConformer.
    private ConformanceGraph? _indexedConformanceGraph;
    private readonly AssociatedTypePathResolver _associatedTypeScope = new();
    private bool _hintPathFactsRegistered;
    private readonly HashSet<CsmRejectedPairing> _rejectedPairings = new();

    /// <summary>
    /// Conformer pairings filtered out at the pairing step because the conformer fails
    /// a non-selected constraint on its generic parameter. Accumulates across all
    /// <see cref="FindSpecializableMethods"/> and <see cref="ResolveParentSpecializableParams"/>
    /// calls on this engine. Consumed by <see cref="EmissionReportEmitter.BuildReport"/>
    /// so audits and consumers can see which conformers were excluded and why.
    /// </summary>
    public IReadOnlyCollection<CsmRejectedPairing> RejectedPairings => _rejectedPairings;

    /// <summary>
    /// The emission state the type handlers validate protocol conformances against. A parent
    /// generic is only paired with conformers whose C# projection implements the interfaces the
    /// parent's <c>where</c> clause demands, and that projection is decided by the same
    /// conformance validator the type handlers build from this context.
    /// </summary>
    public ModuleEmissionContext? EmissionContext { get; set; }

    /// <summary>
    /// A concrete type that conforms to a protocol, usable for specialization.
    /// SwiftTypeName may be null for generic conformers (e.g., Array&lt;UInt8&gt;) that
    /// can't be represented as SwiftTypeName. Use SwiftQualifiedName for the full name.
    /// AssociatedTypes maps associated-type names (e.g., "Element") to their
    /// concrete Swift qualified type (e.g., "Swift.String"). Used to match conformers
    /// against same-type constraints like <c>T.Element == Swift.String</c>.
    /// </summary>
    public record ConcreteConformer(
        string SwiftQualifiedName,
        string CSharpType,
        SwiftTypeName? SwiftType = null,
        string? SwiftLiteral = null,
        IReadOnlyDictionary<string, string>? AssociatedTypes = null,
        IReadOnlyList<AvailabilityAnnotation>? AvailabilityAnnotations = null,
        IReadOnlyList<string>? AllowedModules = null)
    {
        internal AssociatedTypePathResolver? AssociatedTypeScope { get; init; }

        /// <summary>
        /// A standard-library scalar (<c>Swift.Int</c>, <c>Swift.Double</c>, …) or <c>Swift.String</c>
        /// the indexed module itself declares conforming to one of its protocols (<c>extension Int: P</c>,
        /// <see cref="StdlibPassedConformers"/>). Its C# projection is a .NET primitive or <c>string</c>
        /// the specialization passes by value, which it can name; one arriving any other way is still
        /// left out, see
        /// <see cref="IsUsableConformerProjection"/>.
        /// </summary>
        public bool IsModuleDeclaredStdlibConformer { get; init; }
    }

    /// <summary>
    /// A method that can be specialized, along with its specialization info.
    /// </summary>
    public record SpecializableMethod(
        MethodDecl Method,
        List<SpecializableParam> SpecializableParams);

    /// <summary>
    /// A read-only property on a generic parent whose getter returns a bound generic
    /// that mentions a parent generic parameter (e.g. <c>items: TypedBag&lt;Item&gt;</c> on
    /// <c>LibraryResponse&lt;Item&gt;</c>, the MusicKit <c>MusicItemCollection&lt;T&gt;</c> shape).
    /// <para>
    /// On the open generic shell the property type resolves the parent parameter to
    /// <c>Swift.AnyType</c>, so PropertyHandler skips it (AnyTypeFallback). The parent-CSM
    /// path projects it per conformer instead: <see cref="Getter"/> is a synthesized
    /// <see cref="MethodDecl"/> (Name = the property's Swift name, <c>IsExtensionPropertyGetter</c>
    /// = true) that the concrete-overload emitter renders as a closed extension getter.
    /// </para>
    /// <para>
    /// <see cref="ParentParams"/> carries the same all-parent-generic
    /// <see cref="SpecializableParam"/> list <see cref="ResolveParentSpecializableParams"/>
    /// produces, so a property-only generic parent (one with no specializable methods) can
    /// still enumerate its parent-conformer tuples.
    /// </para>
    /// </summary>
    public record SpecializableProperty(
        PropertyDecl Property,
        MethodDecl Getter,
        List<SpecializableParam> ParentParams);

    /// <summary>
    /// A generic parameter that can be concretely specialized.
    /// <para>
    /// <see cref="CouplingConstraints"/> captures cross-param same-type constraints like
    /// <c>S.Element == T</c>. Each entry reads: "this param's conformer's
    /// <c>AssociatedTypes[AssocName]</c> must equal the chosen conformer of
    /// <c>OtherParamName</c>." These are applied at cartesian pairing time because the
    /// other param's chosen conformer isn't known at conformer-filter time.
    /// </para>
    /// <para>
    /// <see cref="IsParentGeneric"/> discriminates parent-type generic params (e.g. the
    /// <c>H</c> in <c>HMAC&lt;H&gt;.update&lt;D&gt;</c>) from method-own generic params.
    /// Parent entries appear at the leading positions of a pairing array and drive the
    /// concrete parent type name in Swift wrappers plus the closed-receiver type of the
    /// emitted C# extension method.
    /// </para>
    /// </summary>
    public record SpecializableParam(
        GenericArgumentDecl GenericParam,
        SwiftTypeName ConstraintProtocol,
        List<ConcreteConformer> Conformers,
        IReadOnlyList<(string AssocName, string OtherParamName)>? CouplingConstraints = null,
        bool IsParentGeneric = false);

    /// <summary>
    /// A conformer pairing that was rejected at the pairing step because the conformer
    /// fails to satisfy a non-selected protocol constraint on its generic parameter.
    /// <para>
    /// Background: <see cref="FindSpecializableProtocolConstraint"/> picks ONE protocol
    /// per generic param (the first PAT/Self requirement, else the first protocol with
    /// known conformers). When the param carries multiple constraints
    /// (e.g. <c>&lt;T where T : Decodable, T : MusicRecentlyPlayedRequestable&gt;</c>)
    /// the selected protocol's conformer set is necessarily a superset of the legal
    /// intersection. Without an intersection filter, the engine emits CSM overloads
    /// for conformers of the selected protocol that fail the other constraints — the
    /// generated Swift wrapper passes them into a `where` clause they don't satisfy
    /// (CS0311 on the C# side, "type 'X' does not conform to 'Y'" on the Swift side).
    /// </para>
    /// <para>
    /// Pairing rejections feed <c>binding-emission-report.json</c> so consumers and
    /// audits can see which conformers were filtered out and why. The collection is
    /// scoped to the engine instance (one per module).
    /// </para>
    /// </summary>
    public sealed record CsmRejectedPairing(
        string ParentType,
        string GenericParamName,
        string SelectedProtocol,
        string ConformerSwiftType,
        string MissingConstraint,
        string Reason);

    // --- JSON Model for specialization-hints.json ---

    private sealed class HintsFile
    {
        [JsonProperty("protocols")]
        public List<ProtocolHint> Protocols { get; set; } = new();
    }

    private sealed class ProtocolHint
    {
        [JsonProperty("protocol")]
        public string Protocol { get; set; } = string.Empty;

        [JsonProperty("conformers")]
        public List<ConformerHint> Conformers { get; set; } = new();
    }

    private sealed class ConformerHint
    {
        [JsonProperty("swiftType")]
        public string SwiftType { get; set; } = string.Empty;

        [JsonProperty("csharpType")]
        public string CSharpType { get; set; } = string.Empty;

        [JsonProperty("swiftLiteral")]
        public string? SwiftLiteral { get; set; }

        [JsonProperty("associatedTypes")]
        public Dictionary<string, string>? AssociatedTypes { get; set; }

        /// <summary>
        /// Optional allow-list of module names. When set, the conformer only applies
        /// while generating bindings for one of the listed modules. Null/empty means
        /// the conformer is global (current behavior for hints without a module tag).
        /// </summary>
        [JsonProperty("modules")]
        public List<string>? Modules { get; set; }
    }

    // --- Shared hint data (loaded once) ---
    private static readonly Lazy<Dictionary<string, List<ConcreteConformer>>> _sharedHints =
        new(LoadHints);

    /// <summary>
    /// True when the embedded specialization registry declares <paramref name="swiftTypeName"/>
    /// as a protocol. The registry's top-level keys are protocol identities, not arbitrary type
    /// names, so they provide an identity proof for imported SDK protocols that are present in a
    /// member's generic signature but absent from the bound module's type database.
    /// </summary>
    internal static bool IsHintedProtocol(string swiftTypeName)
        => _sharedHints.Value.ContainsKey(swiftTypeName);

    public ConcreteSpecializationEngine(ITypeDatabase typeDatabase, string? currentModuleName = null)
    {
        _typeDatabase = typeDatabase;
        _hintConformers = _sharedHints.Value;
        _abiConformers = new Dictionary<string, List<ConcreteConformer>>(StringComparer.Ordinal);
        _currentModuleName = currentModuleName;
    }

    /// <summary>
    /// Indexes module-local conformances from a ModuleDecl's type declarations.
    /// Call once per module before querying specializable methods.
    /// </summary>
    public void IndexModuleConformances(ModuleDecl moduleDecl)
    {
        // Capture the indexed module's identity + dependency list so the plausibility
        // check in VerifyHintAgainstAbi can honor cross-module refinement chains for
        // imported protocols (e.g. a user type refining Swift.Sequence through a
        // local but unindexed helper protocol).
        //
        // Union both ModuleDecl dependency fields: `Dependencies` is the ABI parser's
        // nominal list (currently initialized empty in production — the parser never
        // adds to it), while `DependencyModuleNames` is the resolved
        // --framework-dependency list populated by Program.cs before IndexModuleConformances
        // runs and consumed by ModuleHandler for wrapper imports. Using only one
        // yields false negatives: Dependencies is empty in real runs, and
        // DependencyModuleNames is empty in ABI-parser unit tests. Merging is the
        // single source of truth for "modules this module imports".
        _indexedModule = moduleDecl;
        _indexedModuleName = moduleDecl.Name;
        _indexedModuleDependencies = new HashSet<string>(
            moduleDecl.Dependencies, StringComparer.Ordinal);
        foreach (var dep in moduleDecl.DependencyModuleNames)
            _indexedModuleDependencies.Add(dep);
        _indexedConformanceGraph = moduleDecl.ConformanceGraph;

        // First pass: index protocol declarations so transitive-conformance checks at
        // query time can walk ProtocolDecl.InheritedProtocols. Types may appear before
        // their declared protocols in the module, so we index protocols up front.
        foreach (var typeDecl in moduleDecl.Types)
            IndexProtocolDecls(typeDecl);
        foreach (var typeDecl in moduleDecl.Types)
            IndexTypeConformances(typeDecl);
        foreach (var conformance in moduleDecl.ForeignTypeConformances)
            IndexForeignTypeConformance(conformance);
    }

    /// <summary>
    /// Indexes a conformance the module declares on a foreign type it keeps no declaration for
    /// (<see cref="ModuleDecl.ForeignTypeConformances"/>). Only a standard-library conformer a
    /// specialization can pass (<see cref="IsModuleDeclaredStdlibConformance"/>) becomes a
    /// conformer; the others have no C# projection a specialization could name.
    /// </summary>
    private void IndexForeignTypeConformance(TypeConformance conformance)
    {
        if (!IsModuleDeclaredStdlibConformance(conformance))
            return;
        var typeKey = conformance.ConformingType.ToString();
        var protocolKey = conformance.Protocol.ToString();
        _abiIndexedTypes.Add(typeKey);
        if (!_abiDeclaredProtocolsByType.TryGetValue(typeKey, out var declaredSet))
        {
            declaredSet = new HashSet<string>(StringComparer.Ordinal);
            _abiDeclaredProtocolsByType[typeKey] = declaredSet;
        }
        declaredSet.Add(protocolKey);
        // A specialization passes a String conformer as the C# `string` it is projected as in every
        // public signature, not as the Swift.SwiftString its type record names inside generics.
        var csName = string.Equals(typeKey, "Swift.String", StringComparison.Ordinal)
            ? "string"
            : ResolveCSharpName(conformance.ConformingType);
        if (csName is null)
            return;

        Dictionary<string, string>? assocMap = null;
        if (_indexedConformanceGraph is { } graph)
        {
            foreach (var (assocName, resolved) in graph.WitnessesFor(typeKey, protocolKey))
            {
                var witnessName = resolved.ToString(true);
                if (string.IsNullOrEmpty(witnessName)) continue;
                assocMap ??= new Dictionary<string, string>(StringComparer.Ordinal);
                assocMap.TryAdd(assocName, witnessName);
            }
            if (assocMap != null)
                _associatedTypeScope.AddFacts(typeKey, assocMap);
        }
        if (!_abiConformers.TryGetValue(protocolKey, out var conformers))
            _abiConformers[protocolKey] = conformers = new List<ConcreteConformer>();
        conformers.Add(new ConcreteConformer(typeKey, csName, conformance.ConformingType, AssociatedTypes: assocMap)
        {
            IsModuleDeclaredStdlibConformer = true,
        });
    }

    /// <summary>
    /// Whether <paramref name="conformance"/> is a standard-library scalar's conformance to a
    /// protocol of the indexed module. Only the indexed module can declare such a conformance
    /// (<c>extension Int: P</c>): the model keeps the extended standard-library type as the host
    /// of the module's extension members, and its conformance to the module's protocol is the
    /// module's own.
    /// </summary>
    private bool IsModuleDeclaredStdlibConformance(TypeConformance conformance)
        => _indexedModuleName is { } module
            && StdlibPassedConformers.Contains(conformance.ConformingType.ToString())
            && string.Equals(conformance.Protocol.Module, module, StringComparison.Ordinal);

    /// <summary>
    /// The standard-library scalars a specialization passes by value: each projects to a .NET
    /// primitive of its own size, so the wrapper reads it from the argument's address. A C#
    /// <c>bool</c> is one byte holding 0 or 1, as a Swift <c>Bool</c> is.
    /// </summary>
    internal static readonly IReadOnlySet<string> StdlibScalarConformers = new HashSet<string>(StringComparer.Ordinal)
    {
        "Swift.Bool", "Swift.Int", "Swift.UInt", "Swift.Int8", "Swift.Int16", "Swift.Int32", "Swift.Int64",
        "Swift.UInt8", "Swift.UInt16", "Swift.UInt32", "Swift.UInt64", "Swift.Double", "Swift.Float",
    };

    /// <summary>
    /// The standard-library types a specialization can pass for a conformer the module declares
    /// (<c>extension String: P</c>): the scalars of <see cref="StdlibScalarConformers"/>, read by
    /// value, and <c>Swift.String</c>, which crosses as its UTF-8 bytes and is rebuilt in Swift.
    /// </summary>
    internal static readonly IReadOnlySet<string> StdlibPassedConformers =
        new HashSet<string>(StdlibScalarConformers.Append("Swift.String"), StringComparer.Ordinal);

    private void IndexProtocolDecls(TypeDecl typeDecl)
    {
        // A type quarantined at ingestion is withheld from the binding and tombstoned by the
        // ingestion-withdrawal poison seed. Never index it (or anything nested under it) as a
        // protocol or specialization conformer, or a synthesized specialized API could reference a
        // type the emitter is about to withdraw — a compile-clean/runtime-wrong hazard the closure
        // proof cannot see, because synthesis happens off the retained decl graph.
        if (typeDecl.IsIngestionQuarantined)
            return;
        if (typeDecl is ProtocolDecl pd && pd.SwiftTypeName is { } name)
            _abiProtocols[name.ToString()] = pd;
        foreach (var nested in typeDecl.Types)
            IndexProtocolDecls(nested);
    }

    private void IndexTypeConformances(TypeDecl typeDecl)
    {
        // See IndexProtocolDecls: a quarantined type never seeds a synthesized specialization.
        if (typeDecl.IsIngestionQuarantined)
            return;

        // Skip generic types — we can't use them as concrete specializers
        // because the generated Swift wrapper would have unresolved type parameters
        // (e.g., ArraySection<Model, Element>.self without concrete type arguments)
        if (typeDecl.IsGeneric)
        {
            // Still recurse into nested types (a non-generic nested type is valid)
            foreach (var nested in typeDecl.Types)
                IndexTypeConformances(nested);
            return;
        }

        IEnumerable<TypeConformance> conformances = typeDecl switch
        {
            StructDecl sd => sd.Conformances,
            ClassDecl cd => cd.Conformances,
            EnumDecl ed => ed.Conformances,
            _ => Enumerable.Empty<TypeConformance>()
        };

        var wrapperInaccessible = _indexedModuleName is { } indexedModuleName &&
            WrapperValidation.IsTypeOrEnclosingUnavailableToWrapper(typeDecl, indexedModuleName);

        if (typeDecl.SwiftTypeName is { } indexedTypeName)
        {
            var indexedKey = indexedTypeName.ToString();
            _abiIndexedTypes.Add(indexedKey);
            _abiTypeDecls.TryAdd(indexedKey, typeDecl);
            if (wrapperInaccessible)
                _wrapperInaccessibleAbiTypes.Add(indexedKey);
            if (!_abiDeclaredProtocolsByType.TryGetValue(indexedKey, out var declaredSet))
            {
                declaredSet = new HashSet<string>(StringComparer.Ordinal);
                _abiDeclaredProtocolsByType[indexedKey] = declaredSet;
            }
            foreach (var c in conformances)
                declaredSet.Add(c.Protocol.ToString());
        }

        if (typeDecl.SwiftTypeName is { } ownerName && typeDecl.Typealiases.Count > 0)
            _associatedTypeScope.AddFacts(ownerName.ToString(), typeDecl.Typealiases);

        foreach (var conformance in conformances)
        {
            var protocolKey = conformance.Protocol.ToString();
            if (!_abiConformers.ContainsKey(protocolKey))
                _abiConformers[protocolKey] = new List<ConcreteConformer>();

            if (_indexedConformanceGraph is { } witnessGraph)
            {
                var witnesses = witnessGraph.WitnessesFor(conformance.ConformingType.ToString(), protocolKey)
                    .ToDictionary(w => w.AssociatedTypeName, w => w.ResolvedType.ToString(true), StringComparer.Ordinal);
                _associatedTypeScope.AddFacts(conformance.ConformingType.ToString(), witnesses);
            }

            // Resolve C# type name
            var csName = ResolveCSharpName(conformance.ConformingType);
            // A concrete specialization wrapper names its conformer from a separate client
            // module. Keep inaccessible declarations in the ABI verification index above so
            // stale hints are still disproved, but never offer them as wrapper conformers.
            if (csName != null && !wrapperInaccessible)
            {
                // Surface this conformer's associated-type resolution map. Route C's bag
                // walker uses it to find the per-conformer protocol/struct that satisfies a
                // parent generic's PAT (e.g. `Album.LibrarySortProperties →
                // MusicKit.LibraryAlbumSortProperties`), and ParentTupleSatisfiesMethodConstraints
                // uses it to gate constrained-extension inits (`where Value.Element == Int`).
                //
                // Explicit `typealias` decls are the primary source, but swiftc ELIDES
                // typealiases it can infer (a struct whose `Element` is fixed by a stored
                // property emits no TypeAlias node). For those, merge the conformance's
                // TypeWitness entries — scoped to THIS conformance's protocol so identically
                // named associated types from different protocols never bleed together, and
                // never overriding an explicit typealias. Empty dict ≡ null downstream.
                var assocMap = typeDecl.Typealiases.Count > 0
                    ? new Dictionary<string, string>(typeDecl.Typealiases, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);
                if (_indexedConformanceGraph is { } graph)
                {
                    foreach (var (assocName, resolved) in
                             graph.WitnessesFor(conformance.ConformingType.ToString(), protocolKey))
                    {
                        if (assocMap.ContainsKey(assocName)) continue;
                        var witnessName = resolved.ToString(true);
                        if (!string.IsNullOrEmpty(witnessName))
                            assocMap[assocName] = witnessName;
                    }
                }
                IReadOnlyDictionary<string, string>? assocTypes = assocMap.Count > 0 ? assocMap : null;
                _abiConformers[protocolKey].Add(new ConcreteConformer(
                    conformance.ConformingType.ToString(),
                    csName,
                    conformance.ConformingType,
                    AssociatedTypes: assocTypes,
                    AvailabilityAnnotations: CollectAvailability(typeDecl))
                {
                    IsModuleDeclaredStdlibConformer = IsModuleDeclaredStdlibConformance(conformance),
                });
            }
        }

        // Recurse into nested types
        foreach (var nested in typeDecl.Types)
            IndexTypeConformances(nested);
    }

    private static IReadOnlyList<AvailabilityAnnotation>? CollectAvailability(TypeDecl typeDecl)
    {
        List<AvailabilityAnnotation>? merged = null;
        BaseDecl? current = typeDecl;
        while (current is TypeDecl td)
        {
            if (td.AvailabilityAnnotations is { Count: > 0 } parentAnnotations)
            {
                merged ??= new List<AvailabilityAnnotation>();
                merged.AddRange(parentAnnotations);
            }
            current = td.ParentDecl;
        }
        return merged;
    }

    /// <summary>
    /// Returns true if the conformer is allowed to apply while generating bindings for
    /// <paramref name="moduleFilter"/>. A conformer with no <see cref="ConcreteConformer.AllowedModules"/>
    /// set is global — it always applies. A conformer with a non-empty allow-list only applies
    /// when <paramref name="moduleFilter"/> is non-null and listed. Scoped conformers FAIL
    /// CLOSED when the caller passes no module context: without a filter we cannot prove the
    /// conformer belongs to the module being generated, so we refuse to apply it. The previous
    /// behavior (null = let-every-hint-through) leaked scoped conformers into unrelated
    /// consumer modules.
    /// </summary>
    internal static bool IsConformerAllowedForModule(ConcreteConformer conformer, string? moduleFilter)
    {
        if (conformer.AllowedModules is null || conformer.AllowedModules.Count == 0) return true;
        if (moduleFilter is null) return false;
        foreach (var allowed in conformer.AllowedModules)
        {
            if (string.Equals(allowed, moduleFilter, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// Checks whether the specialization hints registry has any conformer for the protocol
    /// that is allowed in <paramref name="moduleFilter"/>. Scoped hints require a matching
    /// module filter; a null filter only matches unscoped (global) hints.
    /// </summary>
    public static bool HasKnownHintConformers(string protocolQualifiedName, string? moduleFilter = null)
    {
        if (!_sharedHints.Value.TryGetValue(protocolQualifiedName, out var list) || list.Count == 0)
            return false;
        foreach (var c in list)
        {
            if (IsConformerAllowedForModule(c, moduleFilter)) return true;
        }
        return false;
    }

    /// <summary>
    /// Returns hint-registered conformers for a protocol, filtered to those that apply while
    /// generating bindings for <paramref name="moduleFilter"/>. Scoped conformers fail closed
    /// when no filter is passed (see <see cref="IsConformerAllowedForModule"/>).
    /// </summary>
    public static IReadOnlyList<ConcreteConformer> GetHintConformers(string protocolQualifiedName, string? moduleFilter = null)
    {
        if (!_sharedHints.Value.TryGetValue(protocolQualifiedName, out var list))
            return Array.Empty<ConcreteConformer>();
        var filtered = new List<ConcreteConformer>(list.Count);
        foreach (var c in list)
        {
            if (IsConformerAllowedForModule(c, moduleFilter))
                filtered.Add(c);
        }
        return filtered;
    }

    /// <summary>
    /// Returns known concrete conformers for a protocol, combining hints and ABI sources.
    /// Hint conformers with an allow-list are filtered against the engine's current module
    /// name (set at construction). ABI conformers are always included — they come from the
    /// module being generated, so module scoping is implicit.
    /// </summary>
    public List<ConcreteConformer> GetConformers(SwiftTypeName protocolName)
    {
        var result = new List<ConcreteConformer>();

        var key = protocolName.ToString();

        _abiConformers.TryGetValue(key, out var abiList);

        if (_hintConformers.TryGetValue(key, out var hintList))
        {
            foreach (var c in hintList)
            {
                if (!IsConformerAllowedForModule(c, _currentModuleName))
                    continue;

                if (_wrapperInaccessibleAbiTypes.Contains(c.SwiftQualifiedName))
                    continue;

                // Cross-check hint-declared conformers against the current module's ABI.
                // If the conformer type was indexed from this module but none of its
                // declared conformances is `protocolName` or inherits it, the hint is a
                // false positive (common when a hint outlives an SDK change or was wrong
                // from the start — e.g. MusicKit.MusicVideo wrongly listed under
                // PlayableMusicItem). Trusting the hint produces an uncompilable Swift
                // wrapper. The check walks ProtocolDecl.InheritedProtocols transitively
                // so hints remain valid when the type declares a refining protocol.
                //
                // Conformers not indexed in this module, or whose refinement chain walks
                // into a protocol from another module, yield Uncertain — the hint is
                // kept because we have no ground truth to disprove it.
                if (VerifyHintAgainstAbi(c.SwiftQualifiedName, key) == AbiVerification.Disproved)
                    continue;

                result.Add(c);
            }
        }

        if (abiList is not null)
        {
            // Availability augmentation: hints do not carry @available floors (hints are
            // authored by hand in specialization-hints.json with no platform data). When
            // the same conformer is indexed from the current module's ABI, copy its
            // availability annotations onto the hint result so CSM wrappers emit the
            // correct @available floor. Without this, hint-declared conformers like
            // CryptoKit.SHA3_256 (iOS 26 / macOS 15) get specialized with the containing
            // HMAC type's iOS 13 floor, producing Swift compiler "only available in iOS
            // 26" errors at wrapper compile time.
            for (int i = 0; i < result.Count; i++)
            {
                bool needAvail = result[i].AvailabilityAnnotations is not { Count: > 0 };
                bool needAssoc = result[i].AssociatedTypes is null || result[i].AssociatedTypes!.Count == 0;
                if (!needAvail && !needAssoc) continue;
                ConcreteConformer? match = null;
                foreach (var a in abiList)
                {
                    if (string.Equals(a.SwiftQualifiedName, result[i].SwiftQualifiedName, StringComparison.Ordinal))
                    {
                        match = a;
                        break;
                    }
                }
                if (match is null) continue;
                if (needAvail && match.AvailabilityAnnotations is { Count: > 0 } matchAvail)
                {
                    result[i] = result[i] with { AvailabilityAnnotations = matchAvail };
                }
                // Hint conformers in specialization-hints.json don't carry typealias
                // resolutions, but Route C's bag walker needs them to map an associated-
                // type name (e.g. `LibrarySortProperties`) onto the conformer's chosen
                // bag protocol/struct. When the same conformer is indexed in the
                // current module's ABI, fold its `Typealiases` onto the hint result —
                // same pattern as the availability augmentation above.
                if (needAssoc && match.AssociatedTypes is { Count: > 0 } matchAssoc)
                {
                    result[i] = result[i] with { AssociatedTypes = matchAssoc };
                }
            }

            // Dedup: don't add ABI conformers that are already in hints
            var existingTypes = new HashSet<string>(result.Select(c => c.SwiftQualifiedName));
            foreach (var conformer in abiList)
            {
                if (!existingTypes.Contains(conformer.SwiftQualifiedName))
                    result.Add(conformer);
            }
        }

        if (!_hintPathFactsRegistered)
        {
            _hintPathFactsRegistered = true;
            foreach (var hints in _hintConformers.Values)
            {
                foreach (var hint in hints)
                {
                    if (!_abiIndexedTypes.Contains(hint.SwiftQualifiedName) &&
                        IsConformerAllowedForModule(hint, _currentModuleName) && hint.AssociatedTypes is { } facts)
                        _associatedTypeScope.AddFacts(hint.SwiftQualifiedName, facts);
                }
            }
        }
        return result.Select(c => c with { AssociatedTypeScope = _associatedTypeScope }).ToList();
    }

    private enum AbiVerification
    {
        Confirmed,
        Disproved,
        Uncertain,
    }

    /// <summary>
    /// Checks whether <paramref name="conformerQualifiedName"/> is known, from the current
    /// module's ABI, to conform to <paramref name="protocolKey"/>. Walks the declared
    /// protocols' <see cref="ProtocolDecl.InheritedProtocols"/> chains transitively so
    /// a type declaring a refining protocol still verifies for the refined one.
    /// Returns <see cref="AbiVerification.Uncertain"/> whenever the conformer is not
    /// indexed in our module (no ground truth), or when an indexed chain reaches an
    /// unindexed protocol that could plausibly refine the target (same-module
    /// plausibility). Unrelated external conformances — e.g. Swift.Hashable /
    /// Swift.Sendable declared on a user type against a user protocol target — do NOT
    /// preserve uncertainty: a protocol in module X can only refine a protocol in
    /// module Y if X imports Y, so cross-module refinement of an arbitrary external
    /// protocol to a user target is implausible.
    /// </summary>
    private AbiVerification VerifyHintAgainstAbi(string conformerQualifiedName, string protocolKey)
    {
        if (!_abiIndexedTypes.Contains(conformerQualifiedName))
            return AbiVerification.Uncertain;

        if (!_abiDeclaredProtocolsByType.TryGetValue(conformerQualifiedName, out var declared)
            || declared.Count == 0)
        {
            return AbiVerification.Disproved;
        }

        bool anyUncertain = false;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var declaredProtocol in declared)
        {
            switch (ProtocolChainContains(declaredProtocol, protocolKey, visited))
            {
                case AbiVerification.Confirmed:
                    return AbiVerification.Confirmed;
                case AbiVerification.Uncertain:
                    anyUncertain = true;
                    break;
            }
        }
        return anyUncertain ? AbiVerification.Uncertain : AbiVerification.Disproved;
    }

    private AbiVerification ProtocolChainContains(string protocolKey, string targetKey, HashSet<string> visited)
    {
        if (string.Equals(protocolKey, targetKey, StringComparison.Ordinal))
            return AbiVerification.Confirmed;
        if (!visited.Add(protocolKey))
            return AbiVerification.Disproved;
        if (!_abiProtocols.TryGetValue(protocolKey, out var pd))
        {
            // Unindexed protocol — we cannot walk its InheritedProtocols. Preserve
            // uncertainty only when refinement to the target is plausible. A protocol
            // P in module M can refine a protocol Q in module N only if M imports N
            // (directly or transitively). We approximate "M imports N" as:
            //   - M == N (same-module refinement, always plausible), OR
            //   - M is the current indexed module AND N is Swift stdlib OR a listed
            //     dependency (ModuleDecl.Dependencies gives at least partial ground
            //     truth for what the current module imports).
            // Otherwise Disproved — this prevents unrelated conformances
            // (Swift.Hashable, Sendable, Codable) from masking false-positive hints
            // against user protocols, while still allowing a local unparsed helper
            // protocol to refine an imported target like Swift.Sequence.
            return IsPlausibleRefiner(protocolKey, targetKey)
                ? AbiVerification.Uncertain
                : AbiVerification.Disproved;
        }

        bool anyUncertain = false;
        foreach (var inherited in pd.InheritedProtocols)
        {
            switch (ProtocolChainContains(inherited.Name, targetKey, visited))
            {
                case AbiVerification.Confirmed:
                    return AbiVerification.Confirmed;
                case AbiVerification.Uncertain:
                    anyUncertain = true;
                    break;
            }
        }
        return anyUncertain ? AbiVerification.Uncertain : AbiVerification.Disproved;
    }

    private bool IsPlausibleRefiner(string refinerQualifiedName, string targetQualifiedName)
    {
        var refinerModule = ModuleOf(refinerQualifiedName);
        var targetModule = ModuleOf(targetQualifiedName);
        if (refinerModule is null || targetModule is null) return false;

        // Same-module refinement is always plausible — the refiner's module can see
        // the target declaration directly.
        if (string.Equals(refinerModule, targetModule, StringComparison.Ordinal))
            return true;

        // Cross-module: only plausible when the refiner's module imports the target's.
        // We only have ground truth for the module currently being indexed, so we can
        // only answer plausibility when the refiner lives in the indexed module.
        if (_indexedModuleName is null
            || !string.Equals(refinerModule, _indexedModuleName, StringComparison.Ordinal))
            return false;

        // Swift stdlib is implicitly imported by every Swift module.
        if (string.Equals(targetModule, "Swift", StringComparison.Ordinal)) return true;

        // Otherwise defer to the indexed module's declared dependency list.
        return _indexedModuleDependencies is not null
            && _indexedModuleDependencies.Contains(targetModule);
    }

    private static string? ModuleOf(string qualifiedName)
    {
        var dot = qualifiedName.IndexOf('.');
        return dot <= 0 ? null : qualifiedName.Substring(0, dot);
    }

    /// <summary>
    /// Finds methods on a type that can be concretely specialized.
    /// A method is specializable if it has method-own generic parameters constrained
    /// to protocols with associated types or Self requirements, AND all such protocols
    /// have at least one known conformer.
    /// </summary>
    public List<SpecializableMethod> FindSpecializableMethods(TypeDecl typeDecl)
    {
        var result = new List<SpecializableMethod>();

        // Resolve parent-generic specializable params when the parent is
        // generic. All parent generics MUST have hint-resolved conformers — partial
        // resolution would produce half-specialized Swift wrappers whose `self_`
        // conversion references unresolved type parameters. When any parent generic is
        // unresolvable, fall through to the existing path which skips CSM entirely for
        // this type (no method-own specializable params will be emitted either, because
        // the emitter's generic-parent gate still catches them defensively).
        List<SpecializableParam>? parentSpecializableParams = null;
        if (typeDecl.IsGeneric)
        {
            parentSpecializableParams = ResolveParentSpecializableParams(typeDecl);
        }

        // Collect parent type generic parameter names
        var parentParamNames = typeDecl.IsGeneric
            ? new HashSet<string>(typeDecl.GenericParameters.Select(p => p.TypeName))
            : new HashSet<string>();

        foreach (var method in typeDecl.Methods)
        {
            // CSM wrappers call the Swift declaration by source name from a separate
            // wrapper module. An ABI-visible member that the public swiftinterface marks
            // module-internal is therefore not callable, even when its generic signature
            // otherwise has concrete conformers. The ordinary member pipeline already
            // suppresses this visibility class; discovery must not resurrect it on the
            // independent specialization plane.
            if (method.IsModuleInternal || method.IsSpiProtected)
                continue;

            // Find method-own generic params (not inherited from parent type). Methods
            // on a generic parent may carry parent-inherited entries in their
            // GenericParameters list (see cross-level coupling at the bottom of the
            // method-own block) so we filter explicitly rather than gating on
            // method.IsGeneric — that gate would mis-classify a plain sync method on
            // a PAT-constrained generic parent as ineligible for parent-only CSM.
            var ownParams = method.GenericParameters
                .Where(p => !parentParamNames.Contains(p.TypeName))
                .ToList();

            // Parent-only path: method has no own generics but the parent is generic
            // and every parent generic resolved cleanly. Build a SpecializableMethod
            // whose only specializable dimension is the parent-conformer cartesian.
            // The emitter's methodParams.Count == 0 branch in
            // EmitConcreteSpecializationsForGenericParent emits one overload per
            // parent tuple; the sync-eligibility predicate already handles the
            // ownParamCount==0 case (parity check 0 != 0 is false). Sync-only for
            // session 2 — async/static/accessor/constructor are filtered at the
            // emitter and predicate sites, so it's harmless to register them here.
            if (ownParams.Count == 0)
            {
                if (parentSpecializableParams is null) continue;
                result.Add(new SpecializableMethod(method,
                    new List<SpecializableParam>(parentSpecializableParams)));
                continue;
            }

            // Original path requires at least one method-own generic. method.IsGeneric
            // is implied here (ownParams.Count > 0 forces GenericParameters.Count > 0).

            var ownParamNames = new HashSet<string>(
                ownParams.Select(p => p.TypeName), StringComparer.Ordinal);

            // Discover cross-param same-type couplings like `S.Element == T`. These
            // come in two ABI forms:
            //   LHS: stored on S's AssosiatedTypeConformances with Path=["Element",...]
            //        and ConformanceTarget = bare param name (module="", name="T").
            //   RHS: stored on T's GenericConformances with Path.Length==1 and
            //        ConformanceTarget = module-qualified member ("S.Element").
            // Either form produces the same logical coupling on S:
            //   (AssocName="Element", OtherParamName="T").
            // We record them on the param that owns the associated type (S), and
            // enforce them at cartesian pairing time in ConformerPairingSatisfiesCoupling.
            var couplingsByParam = new Dictionary<string, List<(string AssocName, string OtherParamName)>>(
                StringComparer.Ordinal);

            void AddCoupling(string paramName, string assocName, string otherParamName)
            {
                if (!couplingsByParam.TryGetValue(paramName, out var list))
                {
                    list = new List<(string, string)>();
                    couplingsByParam[paramName] = list;
                }
                var entry = (assocName, otherParamName);
                if (!list.Contains(entry))
                    list.Add(entry);
            }

            // Coupling targets can name either a method-own generic or a parent-generic
            // param. Restricting to method-own names misses `D.Element == T` style
            // constraints where T is the parent's generic — leaving that coupling
            // unenforced and producing invalid Swift cross-paired specializations.
            var couplingTargetNames = new HashSet<string>(ownParamNames, StringComparer.Ordinal);
            if (parentSpecializableParams is not null)
            {
                foreach (var pp in parentSpecializableParams)
                    couplingTargetNames.Add(pp.GenericParam.TypeName);
            }

            foreach (var param in ownParams)
            {
                var paramName = param.TypeName;

                foreach (var c in param.AssosiatedTypeConformances)
                {
                    if (c.Kind != ConformanceKind.ConcreteType) continue;
                    if (c.Path.Length < 2) continue;
                    var target = c.ConformanceTarget;
                    if (!string.IsNullOrEmpty(target.Module)) continue;
                    if (!couplingTargetNames.Contains(target.Name)) continue;
                    if (target.Name == paramName) continue;
                    AddCoupling(paramName, string.Join(".", c.Path.Skip(1)), target.Name);
                }

                foreach (var c in param.GenericConformances)
                {
                    if (c.Kind != ConformanceKind.ConcreteType) continue;
                    if (c.Path.Length != 1) continue;
                    var target = c.ConformanceTarget;
                    if (string.IsNullOrEmpty(target.Module)) continue;
                    if (!couplingTargetNames.Contains(target.Module)) continue;
                    if (target.Module == paramName) continue;
                    AddCoupling(target.Module, target.ModuleQualifiedName.Substring(target.Module.Length + 1), paramName);
                }
            }

            // Cross-level coupling: `τ_0_0 == τ_1_0.Element` (parent T constrained to S's
            // associated type) lives on the METHOD-LEVEL GenericArgumentDecl for τ_0_0
            // (not the struct's τ_0_0, whose generic signature only carries the struct's
            // own where-clause). It's stored on GenericConformances with Path=["τ_0_0"]
            // and ConformanceTarget="τ_1_0.Element" (Module="τ_1_0", Name="Element").
            // Neither ResolveParentSpecializableParams (sees only struct-level conformances)
            // nor the method-own loops above (iterate ownParams only) pick it up, so
            // without this block the coupling goes unrecorded and the cartesian emits
            // invalid pairings (e.g. T=SongItem with S=Data whose Element is UInt8, not
            // SongItem) that Swift then rejects with "requires the types 'SongItem' and
            // 'Data.Element' (aka 'UInt8') be equivalent". Record the coupling on the
            // method-own param (S) so ConformerPairingSatisfiesCoupling can enforce it.
            foreach (var methodLevelParam in method.GenericParameters)
            {
                var methodLevelName = methodLevelParam.TypeName;
                if (!parentParamNames.Contains(methodLevelName)) continue;

                foreach (var c in methodLevelParam.GenericConformances)
                {
                    if (c.Kind != ConformanceKind.ConcreteType) continue;
                    if (c.Path.Length != 1) continue;
                    var target = c.ConformanceTarget;
                    if (string.IsNullOrEmpty(target.Module)) continue;
                    if (!ownParamNames.Contains(target.Module)) continue;
                    if (target.Module == methodLevelName) continue;
                    AddCoupling(target.Module, target.ModuleQualifiedName.Substring(target.Module.Length + 1), methodLevelName);
                }
            }

            var specializableParams = new List<SpecializableParam>();

            foreach (var param in ownParams)
            {
                // Collect same-type constraints on the param's associated types
                // (e.g., τ_0_0.Element == Swift.String). Targets that point at another
                // coupled generic param (own OR parent — bare name, no module) are
                // couplings and filtered out here; they're enforced after cartesian
                // pairing is known via CouplingConstraints. Filtering only on
                // ownParamNames would leave `D.Element == T` (parent T) surviving as
                // a literal "T" concrete constraint and empty usableConformers.
                var associatedConstraints = param.AssosiatedTypeConformances
                    .Where(c => c.Kind == ConformanceKind.ConcreteType && c.Path.Length >= 2)
                    .Where(c =>
                    {
                        var t = c.ConformanceTarget;
                        if (!string.IsNullOrEmpty(t.Module)) return true;
                        return !couplingTargetNames.Contains(t.Name);
                    })
                    .Select(c => (Name: string.Join(".", c.Path.Skip(1)), Target: c.ConformanceTarget.ToString()))
                    .ToList();

                // Find the first protocol constraint with known conformers.
                // Checks both "unsupported" protocols (PAT/Self) and any protocol
                // that has conformers in the hints or ABI — this enables specialization
                // for module-local protocols that may not be in the type database.
                var protocolConstraint = FindSpecializableProtocolConstraint(param);
                if (protocolConstraint == null) continue;

                var conformers = GetConformers(protocolConstraint);
                if (conformers.Count == 0) continue;

                // Multi-constraint intersection: FindSpecializableProtocolConstraint picks
                // ONE protocol per param. When the param carries additional constraints
                // (e.g. `<T : Decodable, T : MusicRecentlyPlayedRequestable>`) we must
                // intersect against the others or we leak conformers of the selected
                // protocol that fail the rest — emitting CSM overloads the Swift wrapper
                // cannot compile. Rejected pairings are recorded so the emission report
                // can surface them.
                var allConstraints = CollectAllProtocolConstraints(param);

                // Filter conformers to those whose types are resolvable
                var usableConformers = new List<ConcreteConformer>(conformers.Count);
                foreach (var c in conformers)
                {
                    if (!IsUsableConformerProjection(c)) continue;
                    if (!ConformerSatisfiesAssociatedTypes(c, associatedConstraints)) continue;
                    if (!ConformerSatisfiesAllConstraints(c, allConstraints, protocolConstraint, out var missingConstraint))
                    {
                        RecordRejection(typeDecl, param, protocolConstraint, c, missingConstraint!);
                        continue;
                    }
                    usableConformers.Add(c);
                }

                if (usableConformers.Count == 0) continue;

                couplingsByParam.TryGetValue(param.TypeName, out var paramCouplings);

                specializableParams.Add(new SpecializableParam(
                    param, protocolConstraint, usableConformers, paramCouplings));
            }

            // Only specializable if at least one method-own param has conformers.
            // When the parent is generic, prepend parent-specializable params so the
            // pairing drives both parent and method concretization in one cartesian
            // product. When parent generics were not resolvable (parentSpecializableParams
            // is null), skip — the emitter's gate catches this as a defensive second line
            // but ignoring here avoids wasted cartesian expansion on hopeless pairings.
            if (specializableParams.Count > 0)
            {
                if (typeDecl.IsGeneric && parentSpecializableParams is null)
                    continue;

                var combined = parentSpecializableParams is null
                    ? specializableParams
                    : new List<SpecializableParam>(parentSpecializableParams.Count + specializableParams.Count);
                if (parentSpecializableParams is not null)
                {
                    combined.AddRange(parentSpecializableParams);
                    combined.AddRange(specializableParams);
                }

                result.Add(new SpecializableMethod(method, combined));
            }
        }

        PublishDiscovery(typeDecl, result);
        s_publishedEngine.AddOrUpdate(typeDecl, this);
        return result;
    }

    // The engine that made the latest discovery per type, so a family that names constructor
    // factories can ask the same per-method where-clause question the emission walk asks.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TypeDecl, ConcreteSpecializationEngine> s_publishedEngine = new();

    /// <summary>
    /// Whether the emission walk would emit <paramref name="method"/> for the parent-generic
    /// conformers in <paramref name="pairing"/>: the per-method where-clause check
    /// (<see cref="ParentTupleSatisfiesMethodConstraints"/>) run by the engine that discovered the
    /// type. True when the pairing binds no parent generic or no engine has discovered the type.
    /// </summary>
    internal static bool PublishedParentTupleSatisfiesMethodConstraints(
        MethodDecl method,
        TypeDecl typeDecl,
        IReadOnlyList<(SpecializableParam Param, ConcreteConformer Conformer)> pairing)
    {
        var parentTuple = pairing.Where(p => p.Param.IsParentGeneric).ToList();
        if (parentTuple.Count == 0 || !s_publishedEngine.TryGetValue(typeDecl, out var engine))
            return true;
        return engine.ParentTupleSatisfiesMethodConstraints(method, typeDecl, parentTuple);
    }

    // The latest discovery per type, so the CSM emitter can tell which same-named siblings a
    // conformer is really specialized for when it names an overload family. Every pairing the
    // emitter builds comes from a FindSpecializableMethods call on the same type, so the entry is
    // always the discovery that pairing came from; a rebuilt engine re-discovers before it emits.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TypeDecl, IReadOnlyList<SpecializableMethod>> s_publishedDiscovery = new();

    /// <summary>Records <paramref name="methods"/> as <paramref name="typeDecl"/>'s discovery.</summary>
    internal static void PublishDiscovery(TypeDecl typeDecl, IReadOnlyList<SpecializableMethod> methods)
        => s_publishedDiscovery.AddOrUpdate(typeDecl, methods);

    /// <summary>
    /// The methods the latest <see cref="FindSpecializableMethods"/> call found specializable on
    /// <paramref name="typeDecl"/>, with their filtered conformer lists, or null before any call.
    /// </summary>
    internal static IReadOnlyList<SpecializableMethod>? PublishedDiscovery(TypeDecl typeDecl)
        => s_publishedDiscovery.TryGetValue(typeDecl, out var methods) ? methods : null;

    /// <summary>
    /// Finds read-only properties on a generic parent whose getter returns a bound generic
    /// that mentions a parent generic parameter (e.g. <c>items: TypedBag&lt;Item&gt;</c> on
    /// <c>LibraryResponse&lt;Item&gt;</c>). These are AnyTypeFallback-skipped on the open shell
    /// — the parent parameter resolves to <c>Swift.AnyType</c> — and must instead project per
    /// conformer through the concrete-overload emitter's getter extension.
    /// <para>
    /// Property getters live under <see cref="PropertyDecl.Accessors"/>, NOT in
    /// <c>typeDecl.Methods</c>, so <see cref="FindSpecializableMethods"/> never sees them. Each
    /// discovered property carries a synthesized getter <see cref="MethodDecl"/> re-keyed onto
    /// the property's Swift name (so the emitter renders <c>Items</c>, not <c>Items_Get</c>) with
    /// <c>IsExtensionPropertyGetter</c> set (so the Swift wrapper reads <c>__self.items</c>).
    /// </para>
    /// </summary>
    public List<SpecializableProperty> FindSpecializableProperties(TypeDecl typeDecl)
    {
        var result = new List<SpecializableProperty>();
        if (!typeDecl.IsGeneric) return result;

        // Every parent generic must resolve to usable conformers (all-or-nothing), the same
        // gate the parent-only method path uses. A property-only generic parent still needs
        // this to enumerate parent-conformer tuples in the emitter.
        var parentSpecializableParams = ResolveParentSpecializableParams(typeDecl);
        if (parentSpecializableParams is null) return result;

        var parentParamNames = new HashSet<string>(
            typeDecl.GenericParameters.Select(p => p.TypeName), StringComparer.Ordinal);

        foreach (var property in typeDecl.Properties)
        {
            // Accessibility / SPI gates the MethodDecl-only CSM preflight can't see: they live
            // on the PropertyDecl, not on the synthesized getter MethodDecl, so they'd be
            // silently dropped if we relied on the getter's own admissibility alone.
            if (property.IsModuleInternal || property.IsSpiProtected) continue;
            if (property.IsStatic) continue;

            var getter = property.Accessors.OfType<GetAccessorDecl>().FirstOrDefault()?.Method;
            if (getter is null) continue;
            // The CSM getter body is a plain instance read (`__self.name`) — reject static,
            // async, throwing and mutating getters (no @_cdecl form for those here).
            if (getter.MethodType == MethodType.Static) continue;
            if (getter.IsAsync || getter.Throws || getter.IsMutating) continue;

            if (getter.CSSignature.FirstOrDefault()?.SwiftTypeSpec is not NamedTypeSpec returnSpec)
                continue;

            // A constrained-extension property whose pin cannot close the parent over a SINGLE type
            // argument — the multi-parameter parent shape — has no open-shell form at all: the
            // member exists only for the instantiations its `where` clause admits, so declaring it
            // on the open generic would require an unsatisfiable conformance. CSM is the only
            // emitter that spells a closed parent with N type arguments, so it is the only place
            // such a property can bind, whatever its return type. That includes a plain concrete
            // return, which for an UNCONSTRAINED property really does emit on the open shell and is
            // rejected below. Single-argument pins are excluded here on purpose: those close fine
            // and ConstrainedExtensionEmitter already surfaces them, so admitting them would emit a
            // second, shadowing extension for one Swift property.
            if (ConstrainedExtensionEmitter.HasUnclosableDirectParentPin(property))
            {
                result.Add(new SpecializableProperty(
                    property,
                    BuildSyntheticPropertyGetter(property, getter),
                    new List<SpecializableParam>(parentSpecializableParams)));
                continue;
            }

            // Only a BOUND generic (a container) that MENTIONS a parent generic parameter is in
            // scope — the AnyTypeFallback shape. A bare parent-param return is already served by
            // the method-CSM returnsGenericParam path, and a concrete return emits on the open
            // shell as-is. The parent-param name set is exactly the set the emitter's pairing
            // substitution replaces, so discovery and emission agree by construction.
            if (returnSpec.GenericParameters.Count == 0) continue;
            if (!TypeSpecHelpers.ContainsAnyTypeName(returnSpec, parentParamNames)) continue;
            // A stdlib container of the parent param (e.g. `[Item]` → Swift.Array) is NOT the
            // AnyTypeFallback shape: it already projects on the open generic shell as
            // IReadOnlyList<TItem> (the factory routes it through a real ArrayProjection with the
            // parent's C# type param, no AnyType leak). CSM-projecting it too would emit a second,
            // shadowed `Items()` extension alongside the working property getter. Only USER-defined
            // bound generics (which the factory returns null for → Empty context → AnyType tombstone)
            // are the target; IsStdlibContainer is that exact null-vs-projection boundary.
            if (TypeProjectionFactory.IsStdlibContainer(returnSpec.Name)) continue;

            result.Add(new SpecializableProperty(
                property,
                BuildSyntheticPropertyGetter(property, getter),
                new List<SpecializableParam>(parentSpecializableParams)));
        }

        return result;
    }

    /// <summary>
    /// Re-keys a parser-created property getter (<c>{field}_Get</c>) onto the property's own
    /// Swift name and flags it as a property read, producing the <see cref="MethodDecl"/> the
    /// concrete-overload emitter renders as a closed extension getter. The <c>with</c> yields a
    /// FRESH <see cref="MethodDecl"/> reference (the emission-symbol side table is keyed by
    /// reference identity, so the synthetic never collides with the live accessor's promoted
    /// symbol), and the copied signature/generic lists give it independent mutable containers so
    /// a later structural edit can't alias back into the live accessor decl.
    /// <para>
    /// <see cref="BaseDecl.OriginalSwiftName"/> is carried from the PROPERTY: emission reads the
    /// Swift member via the getter's <see cref="BaseDecl.GetSwiftName"/>, so a keyword-escaped
    /// property (C# <c>_internal</c> ← Swift <c>internal</c>) must resolve to the property's Swift
    /// identifier, not the synthetic re-keyed <see cref="BaseDecl.Name"/>.
    /// </para>
    /// </summary>
    private static MethodDecl BuildSyntheticPropertyGetter(PropertyDecl property, MethodDecl getter)
    {
        return getter with
        {
            Name = property.Name,
            OriginalSwiftName = property.OriginalSwiftName,
            IsExtensionPropertyGetter = true,
            IsSynthesizedAccessor = false,
            CSSignature = new List<ArgumentDecl>(getter.CSSignature),
            GenericParameters = new List<GenericArgumentDecl>(getter.GenericParameters),
        };
    }

    /// <summary>
    /// Resolves parent-type generic parameters into <see cref="SpecializableParam"/>
    /// entries when every parent generic has at least one usable hint-resolved conformer.
    /// Returns null if any parent generic lacks resolvable conformers — all-or-nothing
    /// semantics prevent emitting half-specialized wrappers.
    /// </summary>
    private List<SpecializableParam>? ResolveParentSpecializableParams(TypeDecl typeDecl)
    {
        var parentParamNames = new HashSet<string>(
            typeDecl.GenericParameters.Select(p => p.TypeName), StringComparer.Ordinal);

        // Discover parent↔parent same-type couplings (e.g. `S.Element == T` where both
        // S and T are parent generics). Same two ABI forms as the method-own path:
        // LHS on AssosiatedTypeConformances (bare-name target), RHS on GenericConformances
        // (module-qualified member). Enforced at cartesian pairing time by
        // ConformerPairingSatisfiesCoupling via CouplingConstraints.
        var parentCouplings = new Dictionary<string, List<(string AssocName, string OtherParamName)>>(
            StringComparer.Ordinal);

        void AddCoupling(string paramName, string assocName, string otherParamName)
        {
            if (!parentCouplings.TryGetValue(paramName, out var list))
            {
                list = new List<(string, string)>();
                parentCouplings[paramName] = list;
            }
            var entry = (assocName, otherParamName);
            if (!list.Contains(entry))
                list.Add(entry);
        }

        foreach (var parentParam in typeDecl.GenericParameters)
        {
            var paramName = parentParam.TypeName;

            foreach (var c in parentParam.AssosiatedTypeConformances)
            {
                if (c.Kind != ConformanceKind.ConcreteType) continue;
                if (c.Path.Length < 2) continue;
                var target = c.ConformanceTarget;
                if (!string.IsNullOrEmpty(target.Module)) continue;
                if (!parentParamNames.Contains(target.Name)) continue;
                if (target.Name == paramName) continue;
                AddCoupling(paramName, string.Join(".", c.Path.Skip(1)), target.Name);
            }

            foreach (var c in parentParam.GenericConformances)
            {
                if (c.Kind != ConformanceKind.ConcreteType) continue;
                if (c.Path.Length != 1) continue;
                var target = c.ConformanceTarget;
                if (string.IsNullOrEmpty(target.Module)) continue;
                if (!parentParamNames.Contains(target.Module)) continue;
                if (target.Module == paramName) continue;
                AddCoupling(target.Module, target.ModuleQualifiedName.Substring(target.Module.Length + 1), paramName);
            }
        }

        // A closed `Parent<Conformer>` only compiles when the conformer's C# projection implements
        // every interface the parent's where clause places on that parameter. A Swift conformance
        // whose interface the conformer could not implement in C# is dropped from its base list,
        // so it must not be offered here either.
        var whereClauseInterfaces = GenericTypeEmitter.GetWhereClauseInterfaceConstraints(typeDecl, _typeDatabase);

        var resolved = new List<SpecializableParam>();
        foreach (var parentParam in typeDecl.GenericParameters)
        {
            var protocol = FindSpecializableProtocolConstraint(parentParam);
            if (protocol is null) return null;

            var conformers = GetConformers(protocol);
            if (conformers.Count == 0) return null;

            // Mirror the method-own path: same-type constraints on the parent generic's
            // associated types (e.g. `T.Element == Swift.String`) narrow the usable
            // conformer set. Targets that name another parent-generic param (bare name,
            // no module) are cross-param couplings and filtered out here — they're
            // enforced at cartesian pairing time via CouplingConstraints.
            var associatedConstraints = parentParam.AssosiatedTypeConformances
                .Where(c => c.Kind == ConformanceKind.ConcreteType && c.Path.Length >= 2)
                .Where(c =>
                {
                    var t = c.ConformanceTarget;
                    if (!string.IsNullOrEmpty(t.Module)) return true;
                    return !parentParamNames.Contains(t.Name);
                })
                .Select(c => (Name: string.Join(".", c.Path.Skip(1)), Target: c.ConformanceTarget.ToString()))
                .ToList();

            // Multi-constraint intersection at the parent-generic pairing step. Same
            // mechanism as the method-own path in FindSpecializableMethods: a parent
            // generic param with multiple protocol constraints needs its conformer set
            // filtered against every constraint, not just the one
            // FindSpecializableProtocolConstraint selected.
            var allParentConstraints = CollectAllProtocolConstraints(parentParam);

            var usable = new List<ConcreteConformer>(conformers.Count);
            foreach (var c in conformers)
            {
                if (!IsUsableConformerProjection(c)) continue;
                if (!ConformerSatisfiesAssociatedTypes(c, associatedConstraints)) continue;
                if (!ConformerSatisfiesAllConstraints(c, allParentConstraints, protocol, out var missingConstraint))
                {
                    RecordRejection(typeDecl, parentParam, protocol, c, missingConstraint!);
                    continue;
                }
                // A conformer no specialization can render is refused here, once for every member of
                // the parent, so the refusal is recorded once, beside the others this filter makes:
                // the emission report then says why the closed receiver over it is absent. Per-member
                // rows would restate it for each member of the parent, whose open generic form is
                // still emitted.
                var structuralReject = ConcreteProtocolSpecializationEmitter.ClassifyConformerStructurally(c, _typeDatabase);
                if (ConcreteProtocolSpecializationEmitter.DescribeStructuralConformerRefusal(c, structuralReject) is { } refusal)
                {
                    _rejectedPairings.Add(new CsmRejectedPairing(
                        ParentType: typeDecl.SwiftTypeName?.ToString() ?? typeDecl.Name,
                        GenericParamName: parentParam.TypeName,
                        SelectedProtocol: protocol.ToString(),
                        ConformerSwiftType: c.SwiftQualifiedName,
                        MissingConstraint: structuralReject.ToString(),
                        Reason: refusal.Details));
                    continue;
                }
                if (whereClauseInterfaces.TryGetValue(parentParam.TypeName, out var requiredInterfaces)
                    && FindUnimplementedInterface(c, requiredInterfaces) is { } unimplemented)
                {
                    _rejectedPairings.Add(new CsmRejectedPairing(
                        ParentType: typeDecl.SwiftTypeName?.ToString() ?? typeDecl.Name,
                        GenericParamName: parentParam.TypeName,
                        SelectedProtocol: protocol.ToString(),
                        ConformerSwiftType: c.SwiftQualifiedName,
                        MissingConstraint: unimplemented,
                        Reason: "conformer's C# projection does not implement an interface the parent's where clause requires"));
                    continue;
                }
                usable.Add(c);
            }
            if (usable.Count == 0) return null;

            parentCouplings.TryGetValue(parentParam.TypeName, out var couplings);

            resolved.Add(new SpecializableParam(
                parentParam,
                protocol,
                usable,
                CouplingConstraints: couplings,
                IsParentGeneric: true));
        }
        return resolved;
    }

    /// <summary>
    /// Returns the first of <paramref name="requiredInterfaces"/> the conformer's C# projection
    /// does not implement, or null when it implements them all. Only a conformer declared in the
    /// indexed module can be checked; one from another module keeps the conformances its own
    /// binding declared.
    /// </summary>
    private string? FindUnimplementedInterface(ConcreteConformer conformer, IReadOnlyList<string> requiredInterfaces)
    {
        if (_indexedModule is null || !_abiTypeDecls.TryGetValue(conformer.SwiftQualifiedName, out var conformerDecl))
            return null;

        if (!_surfacedInterfacesByType.TryGetValue(conformer.SwiftQualifiedName, out var surfaced))
        {
            var validator = new ProtocolConformanceValidator(
                _indexedModule, _typeDatabase, EmissionContext?.ExtensionDefaultsIndex, EmissionContext);
            var implemented = ProtocolConformanceHelper.GetImplementedInterfaces(
                conformerDecl, conformerDecl.Name, _indexedModule.Name, _typeDatabase, validator);
            surfaced = new HashSet<string>(implemented.Select(InterfaceSimpleName), StringComparer.Ordinal);
            _surfacedInterfacesByType[conformer.SwiftQualifiedName] = surfaced;
        }

        return requiredInterfaces.FirstOrDefault(i => !surfaced.Contains(InterfaceSimpleName(i)));
    }

    // The where clause and the base list qualify an interface differently (a nested protocol's
    // interface is qualified by its parent only in the base list), so compare unqualified names.
    private static string InterfaceSimpleName(string interfaceName)
    {
        var genericStart = interfaceName.IndexOf('<');
        var name = genericStart >= 0 ? interfaceName.Substring(0, genericStart) : interfaceName;
        return name.Substring(name.LastIndexOf('.') + 1);
    }

    // --- Private helpers ---

    /// <summary>
    /// Finds a protocol constraint on a generic param that has known conformers.
    /// First prefers "unsupported" protocols (PAT/Self) as those block normal emission.
    /// Falls back to any protocol with known conformers.
    /// </summary>
    private SwiftTypeName? FindSpecializableProtocolConstraint(GenericArgumentDecl param)
    {
        SwiftTypeName? anyProtocolWithConformers = null;

        foreach (var conformance in param.GenericConformances)
        {
            if (conformance.Kind != ConformanceKind.Protocol) continue;

            // Prefer unsupported protocols (these block normal emission)
            if (MethodValidationGates.IsUnsupportedProtocolConstraint(
                conformance.ConformanceTarget, _typeDatabase))
            {
                return conformance.ConformanceTarget;
            }

            // Track any protocol that has known conformers as fallback
            if (anyProtocolWithConformers == null && GetConformers(conformance.ConformanceTarget).Count > 0)
            {
                anyProtocolWithConformers = conformance.ConformanceTarget;
            }
        }

        return anyProtocolWithConformers;
    }

    private string? ResolveCSharpName(SwiftTypeName swiftTypeName)
    {
        if (_typeDatabase.TryGetTypeRecord(swiftTypeName, out var record))
            return record.CSharpTypeName.FullyQualifiedName;
        // Don't fall back to raw name — types not in the database may not have
        // C# bindings (e.g., suppressed nested types like CS.BigUInt.Words).
        return null;
    }

    /// <summary>
    /// Returns true if the conformer's declared AssociatedTypes match the given
    /// same-type constraints. A conformer with no declared AssociatedTypes is
    /// accepted only when the constraint list is empty (we can't verify otherwise).
    /// </summary>
    private static bool ConformerSatisfiesAssociatedTypes(
        ConcreteConformer conformer,
        List<(string Name, string Target)> constraints)
    {
        if (constraints.Count == 0) return true;
        foreach (var (name, target) in constraints)
        {
            var resolution = AssociatedTypePathResolver.Resolve(conformer, name);
            if (AssociatedTypePathResolver.DeferToCompiler(resolution, name)) continue;
            if (resolution.Kind != AssociatedTypePathResolver.ResolutionKind.Resolved) return false;
            var conformerTarget = resolution.TypeName!;
            // The two sides come from different printings of the same type: the
            // conformer value is a typealias PrintedName or a canonical conformance
            // witness (`Swift.Array<Swift.UInt8>`), while the constraint target is
            // the ABI's sugared printing (`[Swift.UInt8]`). Normalize both through
            // the type-spec parser so equal types compare equal; an ordinal compare
            // falsely rejects the conformer and silently drops the specialization.
            if (!string.Equals(
                    NormalizeTypeForComparison(conformerTarget),
                    NormalizeTypeForComparison(target),
                    StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Whether a specialization can name the conformer's C# projection. A conformer with no C#
    /// type cannot be named; a .NET primitive or <c>string</c> is admitted only for a
    /// standard-library scalar or string the module declares conforming to its own protocol
    /// (<see cref="ConcreteConformer.IsModuleDeclaredStdlibConformer"/>), which the emitter passes
    /// by value.
    /// </summary>
    internal static bool IsUsableConformerProjection(ConcreteConformer c)
        => c.CSharpType != null && (!IsCSharpPrimitiveType(c.CSharpType) || c.IsModuleDeclaredStdlibConformer);

    private static bool IsCSharpPrimitiveType(string typeName)
    {
        return typeName switch
        {
            "int" or "uint" or "long" or "ulong" or "short" or "ushort" or
            "byte" or "sbyte" or "float" or "double" or "bool" or "char" or
            "nint" or "nuint" or "decimal" or "string" => true,
            _ => false
        };
    }

    /// <summary>
    /// Collects every protocol the generic param is constrained to (the full PAT bag),
    /// returning the qualified protocol names in declaration order.
    /// <see cref="FindSpecializableProtocolConstraint"/> selects only one — we need the
    /// rest here so the pairing filter can intersect the conformer set against every
    /// constraint, not just the selected one. Same-type constraints (Kind != Protocol)
    /// and reflexive parent-Self-reference rows produced by the parser are skipped.
    /// </summary>
    private static List<SwiftTypeName> CollectAllProtocolConstraints(GenericArgumentDecl param)
    {
        var protocols = new List<SwiftTypeName>();
        foreach (var conformance in param.GenericConformances)
        {
            if (conformance.Kind != ConformanceKind.Protocol) continue;
            // Skip same-type couplings encoded with empty target (defensive — the public
            // ABI shape always carries Module/Name on Protocol-kind conformances, but
            // a malformed entry must not poison the constraint list).
            var target = conformance.ConformanceTarget;
            if (string.IsNullOrEmpty(target.Name)) continue;
            protocols.Add(target);
        }
        return protocols;
    }

    /// <summary>
    /// Returns true when <paramref name="conformer"/> satisfies every protocol in
    /// <paramref name="allConstraints"/> per current-module ABI knowledge. The
    /// selected protocol — the one returned by
    /// <see cref="FindSpecializableProtocolConstraint"/> and used to populate
    /// <paramref name="conformer"/> — is skipped because membership in its conformer
    /// list is the precondition for arriving here.
    /// <para>
    /// Each non-selected constraint is checked with <see cref="IsKnownConformerOfConstraint"/>
    /// — the conformer satisfies it only when it is a known conformer of the constraint per
    /// the same hint+ABI discovery <see cref="GetConformers"/> performs for the selected
    /// protocol (ABI-declared, OR curated-hint-listed and not ABI-disproved). This is the
    /// F20 fail-closed flip: the prior implementation accepted any verdict that was not
    /// ABI-Disproved, so an Uncertain conformer (no ABI ground truth) that no curated hint
    /// listed under the constraint leaked through and produced a CSM overload whose
    /// <c>conformer : constraint</c> requirement the Swift wrapper cannot satisfy. The
    /// ledger's "hint-backed cross-module conformance → Yes" is preserved — the conformer
    /// stays in <see cref="GetConformers"/> unless the ABI disproves it.
    /// </para>
    /// <para>
    /// When the conformer is rejected, <paramref name="missingConstraint"/> receives
    /// the qualified name of the failing constraint; otherwise it is set to <c>null</c>.
    /// The caller is expected to record the rejection on
    /// <see cref="_rejectedPairings"/> so the emission report can surface it.
    /// </para>
    /// </summary>
    private bool ConformerSatisfiesAllConstraints(
        ConcreteConformer conformer,
        IReadOnlyList<SwiftTypeName> allConstraints,
        SwiftTypeName selectedProtocol,
        out string? missingConstraint)
    {
        missingConstraint = null;
        var selectedKey = selectedProtocol.ToString();
        foreach (var constraint in allConstraints)
        {
            var constraintKey = constraint.ToString();
            if (string.Equals(constraintKey, selectedKey, StringComparison.Ordinal)) continue;

            // Fail-closed (F20): a non-selected constraint is satisfied only when the
            // conformer is a KNOWN conformer of it — exactly the hint+ABI discovery
            // GetConformers performs for the selected protocol. The prior code accepted any
            // verdict that was not ABI-Disproved, so an Uncertain conformer (no ABI ground
            // truth) that no curated hint listed under the constraint leaked through and
            // emitted a CSM overload the Swift wrapper cannot compile.
            if (!IsKnownConformerOfConstraint(conformer.SwiftQualifiedName, constraint))
            {
                missingConstraint = constraintKey;
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// True when <paramref name="conformerQualifiedName"/> is a known conformer of
    /// <paramref name="constraint"/> per the same hint+ABI discovery <see cref="GetConformers"/>
    /// performs for a selected protocol — i.e. the conformer is ABI-declared for the
    /// constraint, or curated-hint-listed under it and not ABI-disproved. Used to verify
    /// non-selected and method-level conformance constraints fail-closed: a conformer that is
    /// neither ABI-known nor hint-backed for the constraint is rejected rather than emitted
    /// against a requirement the Swift wrapper cannot satisfy.
    /// </summary>
    private bool IsKnownConformerOfConstraint(string conformerQualifiedName, SwiftTypeName constraint)
    {
        foreach (var c in GetConformers(constraint))
        {
            if (string.Equals(c.SwiftQualifiedName, conformerQualifiedName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private void RecordRejection(
        TypeDecl parentTypeDecl,
        GenericArgumentDecl param,
        SwiftTypeName selectedProtocol,
        ConcreteConformer conformer,
        string missingConstraint)
    {
        var parentKey = parentTypeDecl.SwiftTypeName?.ToString() ?? parentTypeDecl.Name;
        _rejectedPairings.Add(new CsmRejectedPairing(
            ParentType: parentKey,
            GenericParamName: param.TypeName,
            SelectedProtocol: selectedProtocol.ToString(),
            ConformerSwiftType: conformer.SwiftQualifiedName,
            MissingConstraint: missingConstraint,
            Reason: "conformer does not satisfy non-selected protocol constraint per current-module ABI"));
    }

    private void RecordMethodWhereRejection(
        TypeDecl parentTypeDecl,
        MethodDecl method,
        GenericArgumentDecl param,
        SwiftTypeName selectedProtocol,
        ConcreteConformer conformer,
        string missingConstraint)
    {
        var parentKey = parentTypeDecl.SwiftTypeName?.ToString() ?? parentTypeDecl.Name;
        _rejectedPairings.Add(new CsmRejectedPairing(
            ParentType: parentKey,
            GenericParamName: param.TypeName,
            SelectedProtocol: selectedProtocol.ToString(),
            ConformerSwiftType: conformer.SwiftQualifiedName,
            MissingConstraint: missingConstraint,
            Reason: $"method '{method.Name}' where-clause adds {param.TypeName}:{missingConstraint} not satisfied by parent specialization"));
    }

    /// <summary>
    /// Returns true when every parent-generic conformer in <paramref name="parentTuple"/>
    /// satisfies the method-level where-clause constraints declared on its corresponding
    /// parent generic param. Returns false (and records a rejection) when any conformer
    /// fails a per-method constraint.
    /// <para>
    /// Background: parent-only CSM emits one overload per parent tuple per method. Some
    /// methods carry stricter constraints than the parent type (e.g.
    /// <c>MusicCatalogResourceRequest.init() where MusicItemType : MusicCatalogTopLevelResourceRequesting</c>
    /// or <c>ResponsePublisher.init(_:queue:) where Value == Data?</c>).
    /// The parent-tuple resolution checks parent-type-level constraints only; per-method
    /// strictness lives in <see cref="MethodDecl.RawGenericSig"/>. Without this gate, the
    /// generated Swift wrapper emits <c>MusicCatalogResourceRequest&lt;Album&gt;()</c> or
    /// <c>ResponsePublisher&lt;ParameterEncoder&gt;(...)</c> against constraints the chosen
    /// conformer does not satisfy, producing a hard Swift compile error.
    /// </para>
    /// <para>
    /// Both conformance (<c>:</c>) and same-type (<c>==</c>) clauses are checked.
    /// Conformance clauses already declared at the parent-type level are skipped (the
    /// parent-tuple resolution already enforced them). Same-type clauses always apply —
    /// they're never expressible at the parent-type declaration on a single generic param,
    /// so any <c>τ == SpecificType</c> in the method sig must be verified against the
    /// conformer's Swift name.
    /// </para>
    /// </summary>
    public bool ParentTupleSatisfiesMethodConstraints(
        MethodDecl method,
        TypeDecl parentTypeDecl,
        IReadOnlyList<(SpecializableParam Param, ConcreteConformer Conformer)> parentTuple)
    {
        if (string.IsNullOrEmpty(method.RawGenericSig)) return true;
        var perParam = ParseMethodLevelConstraints(method.RawGenericSig);
        if (perParam.Count == 0) return true;

        foreach (var entry in parentTuple)
        {
            if (!entry.Param.IsParentGeneric) continue;
            var paramName = entry.Param.GenericParam.TypeName;
            if (!perParam.TryGetValue(paramName, out var methodClauses)) continue;

            // Skip protocols already declared at the parent-type level — those were
            // checked at parent-tuple resolution. Only check constraints strictly stricter
            // than the parent type's declaration.
            var parentLevelNames = new HashSet<string>(
                CollectAllProtocolConstraints(entry.Param.GenericParam).Select(p => p.ToString()),
                StringComparer.Ordinal);

            foreach (var (kind, memberPath, target) in methodClauses)
            {
                // Dependent-member clause from a constrained extension
                // (`where Value.Element == Int` / `where Value.Element : CtorAdmCollectionish`,
                // parsed to memberPath="Element"). Evaluate against the chosen parent
                // conformer's associated-type resolution: satisfy-when-provable, else
                // skip-with-tombstone (fail-closed) so CSM never emits a closed form whose
                // `where` clause the conformer fails.
                if (memberPath.Length > 0)
                {
                    if (DependentMemberClauseSatisfied(kind, memberPath, target, entry.Conformer, parentTuple))
                        continue;
                    RecordMethodWhereRejection(
                        parentTypeDecl, method, entry.Param.GenericParam,
                        entry.Param.ConstraintProtocol, entry.Conformer,
                        $"{memberPath} {(kind == MethodConstraintKind.Conformance ? ":" : "==")} {target}");
                    return false;
                }

                if (kind == MethodConstraintKind.Conformance)
                {
                    if (parentLevelNames.Contains(target)) continue;
                    // The generic-sig reader is lossless — it keeps a conformance target
                    // verbatim even when it is a protocol composition (`A & B`), an
                    // unqualified marker (`AnyObject`/`Sendable`/`Any`), or a constructed
                    // generic. FromModuleQualifiedName throws on all of those (no module
                    // dot, or an angle bracket). An unbuildable target is one this gate
                    // cannot prove the conformer satisfies, so fail-closed: decline the
                    // tuple rather than let the throw crash the generator.
                    SwiftTypeName constraintTypeName;
                    try
                    {
                        constraintTypeName = SwiftTypeName.FromModuleQualifiedName(target);
                    }
                    catch (ArgumentException)
                    {
                        RecordMethodWhereRejection(
                            parentTypeDecl, method, entry.Param.GenericParam,
                            entry.Param.ConstraintProtocol, entry.Conformer, target);
                        return false;
                    }
                    // Fail-closed (F20): same shape as ConformerSatisfiesAllConstraints. A
                    // method-level conformance constraint stricter than the parent's
                    // declaration is satisfied only when the chosen parent conformer is a
                    // KNOWN conformer of it (ABI-declared OR hint-backed and not ABI-disproved).
                    // The prior code admitted any non-Disproved verdict, so an Uncertain
                    // conformer with no hint backing emitted a closed-form CSM whose method
                    // `where` clause the conformer fails to satisfy.
                    if (IsKnownConformerOfConstraint(
                            entry.Conformer.SwiftQualifiedName,
                            constraintTypeName))
                        continue;
                    RecordMethodWhereRejection(
                        parentTypeDecl, method, entry.Param.GenericParam,
                        entry.Param.ConstraintProtocol, entry.Conformer, target);
                    return false;
                }
                else // SameType: τ == ConcreteType — conformer must equal target
                {
                    // A method-own dependent-member RHS is checked by coupling
                    // once the complete pairing binds that root. Parent-parent and
                    // bare-placeholder equalities still use their own checks.
                    if (IsCouplingDeferredSameTypeTarget(target, parentTuple)) continue;

                    // Compare the conformer's Swift name (and its literal expression, when
                    // present) against the target by canonicalizing both through the
                    // type-spec parser. The conformer name and the raw generic-sig target
                    // can spell the SAME Swift type in different printed forms — sugar vs
                    // desugared (`Data?` vs `Swift.Optional<Foundation.Data>`), nested-type
                    // qualification, etc. An ordinal compare false-rejects those spellings
                    // and silently skips a legal member (undercount). Normalization is
                    // strictly more-admitting; a genuine type mismatch still fails the
                    // canonical compare and rejects (fail-closed direction preserved).
                    var normalizedTarget = NormalizeTypeForComparison(target);
                    if (string.Equals(
                            NormalizeTypeForComparison(entry.Conformer.SwiftQualifiedName),
                            normalizedTarget,
                            StringComparison.Ordinal)) continue;
                    if (!string.IsNullOrEmpty(entry.Conformer.SwiftLiteral) &&
                        string.Equals(
                            NormalizeTypeForComparison(entry.Conformer.SwiftLiteral!),
                            normalizedTarget,
                            StringComparison.Ordinal)) continue;
                    if (IsOriginalModuleSpellingOf(entry.Conformer, normalizedTarget)) continue;
                    RecordMethodWhereRejection(
                        parentTypeDecl, method, entry.Param.GenericParam,
                        entry.Param.ConstraintProtocol, entry.Conformer,
                        $"== {target}");
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Evaluates a constrained-extension dependent-member clause (e.g.
    /// <c>Value.Element == Swift.Int</c> or <c>Value.Element : Collection</c>, parsed to
    /// memberPath="Element") against the chosen parent <paramref name="conformer"/>.
    /// Returns true when the clause is provably satisfied; false (skip-with-tombstone)
    /// when unprovable or contradicted, so CSM emits a closed form ONLY for conformers
    /// the extension's <c>where</c> clause actually admits.
    /// <list type="bullet">
    /// <item>SameType: the conformer's <c>AssociatedTypes[memberPath]</c> must equal the
    /// target. A target that is itself a generic-parameter placeholder (<c>τ_…</c>) is a
    /// cross-level coupling enforced at cartesian pairing time by
    /// <c>ConformerPairingSatisfiesCoupling</c> — deferred (treated satisfied) here.</item>
    /// <item>Conformance: the resolved associated type must be ABI-CONFIRMED to conform to
    /// the target protocol. Uncertain and Disproved both skip — a runtime CSM wrapper whose
    /// associated-type bound cannot be shown to hold must not be emitted. This is stricter
    /// (fail-closed) than the direct-conformance policy on the parent param itself, which
    /// fails open because the parent param was already validated against its declared
    /// protocols at parent-tuple resolution; an associated-type bound introduced by a
    /// constrained extension has had no such prior check.</item>
    /// </list>
    /// Complete member paths resolve through the conformer’s associated-type scope.
    /// Unknown multi-hop facts defer to compiler verification; resolved mismatches reject.
    /// </summary>
    private bool DependentMemberClauseSatisfied(
        MethodConstraintKind kind,
        string memberPath,
        string target,
        ConcreteConformer conformer,
        IReadOnlyList<(SpecializableParam Param, ConcreteConformer Conformer)> parentTuple)
    {
        // A same-type RHS naming a generic-parameter placeholder needs care. When it names a
        // METHOD-OWN param, the coupling `τ_<parent>.member == τ_own` is registered (RHS-form,
        // see AddCoupling ~lines 702-711) and enforced at cartesian pairing time by
        // ConformerPairingSatisfiesCoupling — the parent-tuple filter cannot bind the method-own
        // side yet, so defer (treat satisfied here). But when the RHS names ANOTHER PARENT param
        // (parent-parent, e.g. `τ_0_0.Element == τ_0_1`), NO coupling path registers it —
        // AddCoupling requires a method-own endpoint — so deferring would be a false-acceptance
        // that lets CSM emit a closed form Swift then rejects. The other parent IS already bound
        // in parentTuple: rebind the target to that conformer's Swift name and prove the equality
        // through the normal resolution below; fail-closed (skip-with-tombstone) if unprovable.
        if (kind == MethodConstraintKind.SameType &&
            target.StartsWith("τ_", StringComparison.Ordinal))
        {
            ConcreteConformer? boundParentConformer = null;
            foreach (var entry in parentTuple)
            {
                if (entry.Param.IsParentGeneric &&
                    string.Equals(entry.Param.GenericParam.TypeName, target, StringComparison.Ordinal))
                {
                    boundParentConformer = entry.Conformer;
                    break;
                }
            }
            if (boundParentConformer is null)
                return true; // method-own RHS — coupling enforces at pairing time
            target = boundParentConformer.SwiftQualifiedName; // parent-parent — prove against the bound conformer
        }

        var resolution = AssociatedTypePathResolver.Resolve(conformer, memberPath);
        if (AssociatedTypePathResolver.DeferToCompiler(resolution, memberPath)) return true;
        if (resolution.Kind != AssociatedTypePathResolver.ResolutionKind.Resolved) return false;
        var resolvedMemberType = resolution.TypeName!;

        if (kind == MethodConstraintKind.SameType)
        {
            // Normalize both sides through the type-spec parser so printed sugar matches the
            // canonical form (e.g. `Data?` vs `Swift.Optional<Foundation.Data>`).
            return string.Equals(
                NormalizeTypeForComparison(resolvedMemberType),
                NormalizeTypeForComparison(target),
                StringComparison.Ordinal);
        }

        // Conformance: require ABI-confirmed conformance of the resolved associated type.
        return VerifyHintAgainstAbi(resolvedMemberType, target) == AbiVerification.Confirmed;
    }

    /// <summary>
    /// Canonicalizes a type string for same-type comparison by round-tripping it through the
    /// type-spec parser (<c>ToString(useFullNames: true)</c>). Collapses printed sugar to its
    /// canonical spelling so a witness and a raw generic-sig target that name the same type
    /// compare equal. Falls back to the raw string when parsing fails.
    /// </summary>
    /// <summary>
    /// True when <paramref name="normalizedTarget"/> names <paramref name="conformer"/> by the module
    /// that first defined it. The ABI spells a type moved by <c>@_originallyDefinedIn</c> with that
    /// module everywhere it appears in a signature (a <c>where Value == RealityKit.Transform</c>
    /// clause on a RealityFoundation extension), while the conformer is named by its current module,
    /// so the two spellings of one type would otherwise read as different types and every member of
    /// such a constrained extension would be withdrawn. The conformer's own declaration records the
    /// original module in its stable mangled name, so the match is by the type's identity, never by
    /// an unqualified name alone.
    /// </summary>
    private bool IsOriginalModuleSpellingOf(ConcreteConformer conformer, string normalizedTarget)
    {
        if (conformer.SwiftType is not { } currentName
            || !_abiTypeDecls.TryGetValue(conformer.SwiftQualifiedName, out var conformerDecl)
            || !ManglingProbes.TryGetModuleFromMangledName(conformerDecl.MangledName, out var originalModule)
            || string.Equals(originalModule, currentName.Module, StringComparison.Ordinal)
            || !conformer.SwiftQualifiedName.StartsWith(currentName.Module + ".", StringComparison.Ordinal))
            return false;
        var originalSpelling = originalModule + conformer.SwiftQualifiedName[currentName.Module.Length..];
        return string.Equals(NormalizeTypeForComparison(originalSpelling), normalizedTarget, StringComparison.Ordinal);
    }

    internal static string NormalizeTypeForComparison(string raw)
    {
        try
        {
            return TypeSpecParser.Parse(raw)?.ToString(true) ?? raw;
        }
        catch (Exception)
        {
            // TypeSpecParser.Parse signals an unparseable type by THROWING (not by
            // returning null), e.g. a dependent-member/placeholder fragment such as a
            // leading-`.` segment that reaches here from a constrained-extension
            // same-type clause. Fall back to the raw string — the documented contract.
            // A raw-vs-canonical mismatch makes the same-type compare return false
            // (skip-with-tombstone), which is the fail-closed direction: CSM declines
            // to emit the specialization rather than emitting one Swift would reject.
            return raw;
        }
    }

    /// <summary>
    /// Canonical method-own dependent-member RHS deferred until full pairing binds
    /// its root. Coupling retains every path segment and uses the shared resolver.
    /// Bare placeholders and parent-parent RHS remain separate cases.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex s_couplingDeferredSameTypePattern =
        new(@"^τ_[0-9]+_[0-9]+(?:\.[A-Za-z_][A-Za-z0-9_]*)+$",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    private static bool IsCouplingDeferredSameTypeTarget(
        string target,
        IReadOnlyList<(SpecializableParam Param, ConcreteConformer Conformer)> parentTuple)
    {
        if (!target.StartsWith("τ_", StringComparison.Ordinal)) return false;
        if (!s_couplingDeferredSameTypePattern.IsMatch(target)) return false;
        var dotIdx = target.IndexOf('.');
        var rhsRoot = target.Substring(0, dotIdx);
        foreach (var entry in parentTuple)
        {
            if (string.Equals(entry.Param.GenericParam.TypeName, rhsRoot, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private enum MethodConstraintKind { Conformance, SameType }

    /// <summary>
    /// Parses <c>MethodDecl.RawGenericSig</c> (format
    /// <c>&lt;τ_0_0, τ_0_1 where τ_0_0 : Module.Protocol, τ_0_1 == Module.ConcreteType&gt;</c>)
    /// into a map of parameter-name → list of (kind, member-path, target) tuples. Both conformance
    /// (<c>:</c>) and same-type (<c>==</c>) clauses are captured. Used by
    /// <see cref="ParentTupleSatisfiesMethodConstraints"/> to detect when a per-method
    /// where-clause adds requirements beyond the parent type's declaration.
    /// <para>
    /// Finding 19: the clause grammar (top-level-comma split, <c>==</c>-before-<c>:</c> operator
    /// detection, root/dependent-member LHS split) now lives in
    /// <see cref="GenericSignatureParser.ParseSignature"/>; this keys the parsed requirements by
    /// their root generic param. The member path is empty for a direct constraint (<c>τ_0_0 : P</c>)
    /// and carries the associated-type path for a constrained-extension clause
    /// (<c>τ_0_0.Element == Swift.Int</c> → member path <c>Element</c>), which drives associated-type
    /// resolution against the chosen conformer downstream.
    /// </para>
    /// </summary>
    private static Dictionary<string, List<(MethodConstraintKind Kind, string MemberPath, string Target)>> ParseMethodLevelConstraints(string rawGenericSig)
    {
        var result = new Dictionary<string, List<(MethodConstraintKind, string, string)>>(StringComparer.Ordinal);
        foreach (var r in GenericSignatureParser.ParseSignature(rawGenericSig).Requirements)
        {
            var rootParam = r.SubjectRoot;
            if (rootParam.Length == 0) continue;
            var kind = r.Kind == GenericRequirementKind.SameType
                ? MethodConstraintKind.SameType
                : MethodConstraintKind.Conformance;

            if (!result.TryGetValue(rootParam, out var list))
            {
                list = new List<(MethodConstraintKind, string, string)>();
                result[rootParam] = list;
            }
            var entry = (kind, r.MemberPath, r.Target);
            if (!list.Contains(entry))
                list.Add(entry);
        }
        return result;
    }

    private static Dictionary<string, List<ConcreteConformer>> LoadHints()
    {
        var result = new Dictionary<string, List<ConcreteConformer>>(StringComparer.Ordinal);

        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("specialization-hints.json", StringComparison.Ordinal));

        if (resourceName == null) return result;

        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null) return result;

        using var reader = new StreamReader(stream);
        var json = reader.ReadToEnd();
        var file = JsonConvert.DeserializeObject<HintsFile>(json);
        if (file == null) return result;

        foreach (var protocol in file.Protocols)
        {
            var conformers = new List<ConcreteConformer>();
            foreach (var c in protocol.Conformers)
            {
                SwiftTypeName? typeName = null;
                try { typeName = SwiftTypeName.FromModuleQualifiedName(c.SwiftType); }
                catch (ArgumentException) { /* Generic types like Swift.Array<Swift.UInt8> */ }

                IReadOnlyDictionary<string, string>? associatedTypes = c.AssociatedTypes is { Count: > 0 }
                    ? new Dictionary<string, string>(c.AssociatedTypes, StringComparer.Ordinal)
                    : null;

                IReadOnlyList<string>? allowedModules = c.Modules is { Count: > 0 }
                    ? c.Modules.ToArray()
                    : null;

                conformers.Add(new ConcreteConformer(
                    c.SwiftType,
                    c.CSharpType,
                    typeName,
                    c.SwiftLiteral,
                    associatedTypes,
                    AvailabilityAnnotations: null,
                    AllowedModules: allowedModules));
            }
            result[protocol.Protocol] = conformers;
        }

        return result;
    }

    /// <summary>
    /// Exposes hint-based conformers for testing.
    /// </summary>
    internal static IReadOnlyDictionary<string, List<ConcreteConformer>> LoadedHints => _sharedHints.Value;

    /// <summary>
    /// Test-only view of the indexed module's plausibility-dependency set — the union
    /// of <see cref="ModuleDecl.Dependencies"/> and <see cref="ModuleDecl.DependencyModuleNames"/>
    /// captured during <see cref="IndexModuleConformances"/>. Exposed so tests can assert
    /// both lists are merged; production code reads the private field directly.
    /// </summary>
    internal IReadOnlySet<string> IndexedModuleDependenciesForTesting
        => _indexedModuleDependencies ?? (IReadOnlySet<string>)new HashSet<string>();
}
