// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BindingsGeneration.AppleTypesManifest;

// Walks one-or-more Apple Xcode SDK ABI JSON dumps and emits a merged manifest entry
// set per included Swift identity. Intentionally reuses `ABIRootNode`/`RootNode`/`Node`
// so the schema stays single-sourced with `SwiftABIParser`.
//
// Platform availability comes from one dump per platform. A `swift-api-digester` dump
// prints every platform's `intro_*` keys, but it leaves out declarations that are
// unavailable on its own `-target`, and Swift 6.4's umbrella `intro_anyAppleOS` cannot be
// placed without knowing which platforms that excludes. So each dump contributes only the
// column of the platform it was dumped for: the version that platform resolves to (its
// own record, the iOS record for Mac Catalyst, else the umbrella). The builder unions the
// columns per swift_identity. A platform no dump covered stays null, which the emitter
// treats as unsupported.
//
// The digester prints no `intro_macCatalyst` key, even for an explicit `macCatalyst N`
// record, so a Mac Catalyst floor later than the iOS one cannot be read here. A Mac
// Catalyst dump does leave out a type marked `@available(macCatalyst, unavailable)`, so
// that case still reaches null. `tools/apple-types-manifest/verify-availability.py` checks
// every column of a regenerated manifest against swiftc and catches the later floor.
//
// Size/alignment/stride and conformance descriptor symbols require live-SDK probing and
// are deliberately left unset here (null / empty). The live-SDK validation step fills them
// in; the builder's contract is the static ABI-JSON view only.
public sealed class AppleTypesManifestBuilder
{
    private static readonly HashSet<string> NominalDeclKinds = new(StringComparer.Ordinal)
    {
        "Struct",
        "Enum",
        "Class",
        "Actor",
        "Protocol",
    };

    private readonly ILogger _logger;
    private readonly IncludeFilter _filter;
    private readonly Dictionary<string, TypeEntry> _typesByIdentity = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (TypeAliasEntry Entry, string Module)> _aliasesByIdentity = new(StringComparer.Ordinal);

    public AppleTypesManifestBuilder(IncludeFilter filter, ILogger logger)
    {
        _filter = filter;
        _logger = logger;
    }

    // Union of nominal-type and typealias identities. Callers use this to assert that the
    // include filter matched at least one entry; typealiases carry their own swift_identity
    // and count toward that contract even though they live in a separate dictionary.
    public IReadOnlyCollection<string> MatchedIdentities =>
        _typesByIdentity.Keys.Concat(_aliasesByIdentity.Keys).ToHashSet(StringComparer.Ordinal);

    public void IngestAbiJson(string path)
    {
        var json = File.ReadAllText(path);
        var root = JsonConvert.DeserializeObject<ABIRootNode>(json)
            ?? throw new InvalidDataException($"ABI JSON at '{path}' did not deserialize to ABIRootNode.");
        var module = root.ABIRoot.Name;
        if (string.IsNullOrEmpty(module))
            throw new InvalidDataException($"ABI JSON at '{path}' has empty module name.");
        // swift-api-digester exits 0 and writes this placeholder root when it cannot load the
        // module for the target. Ingesting it would silently drop that platform's column.
        if (string.Equals(module, "NO_MODULE", StringComparison.Ordinal))
            throw new InvalidDataException(
                $"ABI JSON at '{path}' is swift-api-digester's NO_MODULE placeholder: the module " +
                "did not load for that target, so the dump describes nothing.");
        var platform = ReadDumpPlatform(root.ABIRoot, path);

        foreach (var child in root.ABIRoot.Children)
            Walk(child, module, platform, declarationPath: new List<string>(), inherited: new Availability());
    }

    // The manifest column a dump fills, from the `-target` triple its digester invocation
    // recorded. A dump without one cannot be placed, so ingestion fails rather than guess.
    private static AbiApplePlatform ReadDumpPlatform(RootNode root, string path)
    {
        var args = root.tool_arguments;
        string? triple = null;
        if (args is not null)
        {
            var index = Array.IndexOf(args, "-target");
            if (index >= 0 && index + 1 < args.Length)
                triple = args[index + 1];
        }
        if (triple is null)
            throw new InvalidDataException(
                $"ABI JSON at '{path}' records no -target in tool_arguments, so the platform it " +
                "describes is unknown. Produce it with `swift-api-digester -dump-sdk -target <triple>`.");

        var platform = AbiIntroducedAvailability.FromTargetTriple(triple)
            ?? throw new InvalidDataException(
                $"ABI JSON at '{path}' was dumped for '{triple}', which names no Apple OS.");
        if (platform is not (AbiApplePlatform.iOS or AbiApplePlatform.macCatalyst
            or AbiApplePlatform.tvOS or AbiApplePlatform.macOS))
            throw new InvalidDataException(
                $"ABI JSON at '{path}' was dumped for '{triple}' ({platform}); the manifest has " +
                "columns only for iOS, Mac Catalyst, tvOS and macOS.");
        return platform;
    }

    public Manifest Build(ManifestOptions options)
    {
        var manifest = new Manifest
        {
            GeneratedBy = options.GeneratedBy,
            GeneratedAt = options.GeneratedAt,
            SdkTrain = new SdkTrain
            {
                Major = options.SdkTrainMajor,
                Label = options.SdkTrainLabel,
                Platforms = options.Platforms ?? new Availability(),
            },
        };

        foreach (var entry in _typesByIdentity.Values.OrderBy(e => e.SwiftIdentity, StringComparer.Ordinal))
        {
            var module = ExtractModuleName(entry.SwiftIdentity);
            if (!manifest.Modules.TryGetValue(module, out var bucket))
            {
                bucket = new Module();
                manifest.Modules[module] = bucket;
            }
            bucket.Types.Add(entry);
        }

        foreach (var (aliasEntry, module) in _aliasesByIdentity.Values
            .OrderBy(v => v.Entry.AliasIdentity, StringComparer.Ordinal))
        {
            if (!manifest.Modules.TryGetValue(module, out var bucket))
            {
                bucket = new Module();
                manifest.Modules[module] = bucket;
            }
            bucket.Typealiases.Add(aliasEntry);
        }

        foreach (var bucket in manifest.Modules.Values)
        {
            bucket.Types = bucket.Types.OrderBy(t => t.SwiftIdentity, StringComparer.Ordinal).ToList();
            bucket.Typealiases = bucket.Typealiases.OrderBy(a => a.AliasIdentity, StringComparer.Ordinal).ToList();
        }

        return manifest;
    }

    private void Walk(Node node, string module, AbiApplePlatform platform, List<string> declarationPath, Availability inherited)
    {
        if (node.Kind != "TypeDecl")
            return;

        // Nested name guard: for a few imported ObjC members the digester emits a compound
        // `name` like "Foo.Bar" even at a single nesting level. Normalize by taking the last
        // dotted segment — the full path is already accumulated via `declarationPath`.
        var leafName = LastDotSegment(node.Name);
        var currentPath = new List<string>(declarationPath) { leafName };
        var swiftIdentity = module + "." + string.Join(".", currentPath);

        // Effective availability = max(inherited parent minimum, this node's own floor on
        // the dump's platform). Nested Swift types inherit their parent's `@available` floor —
        // e.g., `CryptoKit.P256.Signing.ECDSASignature` is only reachable where P256 is
        // (intro_iOS=13), even though the nested type has no intro_* of its own. Both an
        // outer floor and an inner `anyAppleOS` umbrella constrain, so the umbrella is
        // resolved per node before the max.
        var effective = Clone(inherited);
        MaxMergeNodeAvailability(node, platform, effective);

        if (node.DeclKind == "TypeAlias")
        {
            TryRecordTypealias(node, module, swiftIdentity, effective);
            return;
        }

        if (!NominalDeclKinds.Contains(node.DeclKind ?? string.Empty))
        {
            // Still recurse — nested nominals may hang under non-nominal declarations.
            foreach (var child in node.Children ?? Enumerable.Empty<Node>())
                Walk(child, module, platform, currentPath, effective);
            return;
        }

        if (_filter.Matches(swiftIdentity))
            RecordOrMergeType(node, module, swiftIdentity, currentPath, effective);

        foreach (var child in node.Children ?? Enumerable.Empty<Node>())
            Walk(child, module, platform, currentPath, effective);
    }

    private void RecordOrMergeType(Node node, string module, string swiftIdentity, List<string> declarationPath, Availability effectiveAvailability)
    {
        // A `~Copyable` type has no manifest projection. Every entry this builder writes is
        // `vwt_opaque`, and the C# carrier emitted from it copies through the value witness —
        // whose `initializeWithCopy` slot for a non-copyable type is
        // `__swift_cannot_copy_noncopyable_type`, an unconditional runtime trap rather than a
        // compile error. Fail the manifest build instead of shipping a carrier that traps on
        // first use; the include list is hand-authored, so this is a typo/scope check.
        if (DeclaresNonCopyable(node))
        {
            throw new InvalidOperationException(
                $"Include-listed type '{swiftIdentity}' is ~Copyable (its ABI conformances name " +
                "Escapable without Copyable). The manifest lane projects every type through its " +
                "value witness, whose copy for a non-copyable type traps at runtime. Remove it " +
                "from the include list.");
        }

        if (!_typesByIdentity.TryGetValue(swiftIdentity, out var entry))
        {
            var managed = new ManagedRef
            {
                Namespace = "Swift." + module,
                DeclarationPath = new List<string>(declarationPath),
            };
            entry = new TypeEntry
            {
                SwiftIdentity = swiftIdentity,
                ManagedProjection = managed,
                AbiCarrier = new ManagedRef
                {
                    Namespace = managed.Namespace,
                    DeclarationPath = new List<string>(managed.DeclarationPath),
                },
                Kind = LowerKind(node.DeclKind),
                Frozen = HasAttribute(node.DeclAttributes, "Frozen"),
                StorageStrategy = "vwt_opaque",
                SequentialLayoutWhitelisted = false,
                Status = "generated",
                ProjectedMembers = new List<string>(_filter.ProjectedMembersFor(swiftIdentity)),
                MetadataAccessor = BuildMetadataAccessor(node, module),
                ValueWitness = new ValueWitness
                {
                    Source = "metadata",
                    Trivial = false,
                },
            };
            _typesByIdentity[swiftIdentity] = entry;
        }
        else
        {
            entry.Frozen |= HasAttribute(node.DeclAttributes, "Frozen");
        }

        // Merge per-platform availability across ABI JSON inputs. Each input fills only its
        // own platform's column; unioning the columns yields the full grid. Within one input,
        // `effectiveAvailability` already carries the ancestor-propagated floor. Between
        // inputs for the same platform, take the minimum known version.
        var mergedAvailability = entry.MetadataAccessor?.Availability ?? new Availability();
        MinMergeAvailability(effectiveAvailability, mergedAvailability);
        if (entry.MetadataAccessor is not null)
        {
            entry.MetadataAccessor.Availability = mergedAvailability;
            entry.MetadataAccessor.WeakLink = WeakLinkHeuristic(mergedAvailability);
        }
    }

    private void TryRecordTypealias(Node node, string module, string aliasIdentity, Availability effectiveAvailability)
    {
        var target = ExtractTypealiasTarget(node);
        if (target is null)
        {
            _logger.LogDebug("Skipping typealias '{Alias}' in '{Module}' — target type not resolvable from ABI JSON.", aliasIdentity, module);
            return;
        }

        if (!_filter.IncludeAliases(aliasIdentity, target))
            return;

        if (_aliasesByIdentity.TryGetValue(aliasIdentity, out var existing))
        {
            var merged = existing.Entry.Availability ?? new Availability();
            MinMergeAvailability(effectiveAvailability, merged);
            existing.Entry.Availability = merged.IsEmpty ? null : merged;
            return;
        }

        var availability = Clone(effectiveAvailability);
        _aliasesByIdentity[aliasIdentity] = (new TypeAliasEntry
        {
            AliasIdentity = aliasIdentity,
            TargetIdentity = target,
            Availability = availability.IsEmpty ? null : availability,
        }, module);
    }

    private static string? ExtractTypealiasTarget(Node node)
    {
        // ABI JSON TypeAlias nodes expose the underlying identity via `printedName` which
        // carries the Swift sugared form (e.g. `Token<Application>`). That survives round-trip
        // better than trying to reconstruct from the single child TypeNominal node, which
        // requires resolving `usr`s the pipeline doesn't know yet.
        var printed = node.PrintedName?.Trim();
        if (string.IsNullOrEmpty(printed))
            return null;
        return printed;
    }

    private static MetadataAccessor BuildMetadataAccessor(Node node, string module)
    {
        // Canonical Swift mangling rule: type metadata accessor symbol = `$s<type-mangled>Ma`.
        // ABI JSON already carries the type's mangled name on the TypeDecl. A missing or
        // empty mangledName means the dump is malformed (missing usr, non-nominal TypeDecl,
        // ABI JSON bug) — there is no sensible fallback. The schema's `required` gate only
        // checks presence, not emptiness, so the build must fail loud here instead of
        // silently writing an empty accessor that would [DllImport(..., EntryPoint="")]
        // and crash at runtime, or sneak past downstream validators.
        var mangled = node.MangledName;
        if (string.IsNullOrWhiteSpace(mangled))
        {
            var identity = string.IsNullOrWhiteSpace(node.PrintedName)
                ? $"module={module} usr={node.usr ?? "<null>"}"
                : node.PrintedName;
            throw new InvalidOperationException(
                $"Missing or empty mangledName on TypeDecl for {identity}. " +
                "Cannot construct metadata accessor symbol — refusing to emit a blank " +
                "[DllImport] EntryPoint. Fix the ABI dump or add the type to an exclude list.");
        }
        if (string.IsNullOrWhiteSpace(module))
        {
            throw new InvalidOperationException(
                $"Missing or empty module for TypeDecl {node.PrintedName ?? node.usr ?? "<unknown>"}. " +
                "Metadata accessor library must be a concrete framework/dylib name.");
        }
        return new MetadataAccessor
        {
            Symbol = mangled + "Ma",
            Library = module,
            Availability = new Availability(),
        };
    }

    private static Availability Clone(Availability a) => new()
    {
        Ios = a.Ios,
        Maccatalyst = a.Maccatalyst,
        Tvos = a.Tvos,
        Macos = a.Macos,
    };

    // Walk a child type. Its effective minimum on the dump's platform is the MAXIMUM of its
    // ancestors' minimum and its own resolved floor (Swift's @available inheritance).
    private static void MaxMergeNodeAvailability(Node node, AbiApplePlatform platform, Availability target)
    {
        var own = AbiIntroducedAvailability.Resolve(node, platform);
        switch (platform)
        {
            case AbiApplePlatform.iOS: target.Ios = MaxVersion(target.Ios, own); break;
            case AbiApplePlatform.macCatalyst: target.Maccatalyst = MaxVersion(target.Maccatalyst, own); break;
            case AbiApplePlatform.tvOS: target.Tvos = MaxVersion(target.Tvos, own); break;
            case AbiApplePlatform.macOS: target.Macos = MaxVersion(target.Macos, own); break;
            default: throw new ArgumentOutOfRangeException(nameof(platform), platform, null);
        }
    }

    // Cross-input merge: several ABI JSON dumps may each see the same type. When both set
    // a platform version, take the LOWEST (most permissive) — that's the minimum version
    // the symbol is provably available on. When only one sets it, keep that value.
    private static void MinMergeAvailability(Availability source, Availability target)
    {
        target.Ios = MinVersion(target.Ios, source.Ios);
        target.Maccatalyst = MinVersion(target.Maccatalyst, source.Maccatalyst);
        target.Tvos = MinVersion(target.Tvos, source.Tvos);
        target.Macos = MinVersion(target.Macos, source.Macos);
    }

    private static string? MaxVersion(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a)) return string.IsNullOrEmpty(b) ? null : b;
        if (string.IsNullOrEmpty(b)) return a;
        return CompareVersionStrings(a, b) >= 0 ? a : b;
    }

    private static string? MinVersion(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a)) return string.IsNullOrEmpty(b) ? null : b;
        if (string.IsNullOrEmpty(b)) return a;
        return CompareVersionStrings(a, b) <= 0 ? a : b;
    }

    private static int CompareVersionStrings(string a, string b)
    {
        var pa = ParseVersionTuple(a);
        var pb = ParseVersionTuple(b);
        for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var va = i < pa.Length ? pa[i] : 0;
            var vb = i < pb.Length ? pb[i] : 0;
            if (va != vb) return va.CompareTo(vb);
        }
        return 0;
    }

    private static int[] ParseVersionTuple(string s)
    {
        var parts = s.Split('.');
        var result = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            result[i] = int.TryParse(parts[i], out var v) ? v : 0;
        return result;
    }

    private static bool WeakLinkHeuristic(Availability a)
    {
        // Any per-platform minimum OR a platform-absence (null) implies an `@available` gate
        // exists in source; emitters must weak-link the metadata accessor. The supplement's
        // own SupportedOSPlatformVersion floor is separate.
        return !a.IsEmpty;
    }

    /// <summary>
    /// The ABI dump's spelling of `~Copyable`: since Swift 6 every nominal type lists an explicit
    /// `Copyable` conformance, so a type that conforms to `Escapable` but NOT `Copyable` is the
    /// move-only one. (Both are checked — a node with neither is a producer that predates the
    /// implicit-conformance dump and must not be read as move-only.)
    /// </summary>
    internal static bool DeclaresNonCopyable(Node node)
    {
        var conformances = node.Conformances;
        if (conformances is null) return false;
        bool escapable = false, copyable = false;
        foreach (var c in conformances)
        {
            if (string.Equals(c.Name, "Escapable", StringComparison.Ordinal)) escapable = true;
            else if (string.Equals(c.Name, "Copyable", StringComparison.Ordinal)) copyable = true;
        }
        return escapable && !copyable;
    }

    private static bool HasAttribute(string[]? attrs, string attr)
    {
        if (attrs is null) return false;
        for (int i = 0; i < attrs.Length; i++)
            if (string.Equals(attrs[i], attr, StringComparison.Ordinal))
                return true;
        return false;
    }

    private static string LowerKind(string declKind) => declKind?.ToLowerInvariant() switch
    {
        "struct" => "struct",
        "enum" => "enum",
        "class" => "class",
        "actor" => "actor",
        "protocol" => "protocol",
        _ => throw new InvalidDataException(
            $"AppleTypesManifestBuilder: unexpected declKind '{declKind}' — expected one of " +
            "struct/enum/class/actor/protocol. Extend the manifest schema before emitting this kind."),
    };

    private static string LastDotSegment(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        var idx = name.LastIndexOf('.');
        return idx < 0 ? name : name.Substring(idx + 1);
    }

    private static string ExtractModuleName(string swiftIdentity)
    {
        var idx = swiftIdentity.IndexOf('.');
        return idx < 0 ? swiftIdentity : swiftIdentity.Substring(0, idx);
    }
}

public sealed class ManifestOptions
{
    public int SdkTrainMajor { get; init; } = 26;
    public string? SdkTrainLabel { get; init; }
    public Availability? Platforms { get; init; }
    public string? GeneratedBy { get; init; }
    public string? GeneratedAt { get; init; }
}

// Filters which Swift identities land in the manifest. Kept minimal: one JSON file shape,
// hand-maintained and expanded over time. Excluding hand-rolled canonicals (Date, Data,
// URL, Decimal, Measurement<T>, AnyError, ManagedSettings.Token<T>, SwiftUI.Text — all
// compiled directly into Swift.Bindings.Apple/Sources/) is the caller's responsibility —
// the filter is positive-list only so the manifest-driven emitter cannot accidentally
// shadow a hand-rolled type.
public sealed class IncludeFilter
{
    private readonly HashSet<string> _identities;

    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _projectedMembers;

    public IncludeFilter(
        IEnumerable<string> identities,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? projectedMembers = null)
    {
        _identities = new HashSet<string>(identities, StringComparer.Ordinal);
        _projectedMembers = projectedMembers ?? new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var identity in _projectedMembers.Keys)
        {
            // A member list for a type the manifest does not carry would never reach a report;
            // a typo here would silently turn shipped surface into a reported loss.
            if (!_identities.Contains(identity))
                throw new InvalidDataException(
                    $"projected_members names '{identity}', which is not an include-listed type.");
        }
    }

    /// <summary>
    /// The Swift printed names of the members the supplement's hand-written sources project
    /// for <paramref name="swiftIdentity"/>; empty when it projects none.
    /// </summary>
    public IReadOnlyList<string> ProjectedMembersFor(string swiftIdentity) =>
        _projectedMembers.TryGetValue(swiftIdentity, out var members) ? members : Array.Empty<string>();

    /// <summary>
    /// Swift identities the caller asked for. Exposed so the regen command can diff
    /// this set against <see cref="AppleTypesManifestBuilder.MatchedIdentities"/> and
    /// fail loud on any unmatched identity — otherwise a typo in include-types.json
    /// (or a type the ABI dump silently dropped) would ship a manifest missing the
    /// expected entry and nobody would notice until a consumer crashed.
    /// </summary>
    public IReadOnlyCollection<string> RequestedIdentities => _identities;

    public bool Matches(string swiftIdentity) => _identities.Contains(swiftIdentity);

    public bool IncludeAliases(string aliasIdentity, string targetIdentity)
        => _identities.Contains(aliasIdentity);

    public static IncludeFilter FromFile(string path)
    {
        var json = File.ReadAllText(path);
        var payload = JsonConvert.DeserializeObject<IncludeFilterFile>(json)
            ?? throw new InvalidDataException($"Include-types file at '{path}' did not deserialize.");
        var ids = payload.Types ?? new List<string>();
        if (payload.Typealiases is not null)
            ids.AddRange(payload.Typealiases);
        var projected = (payload.ProjectedMembers ?? new Dictionary<string, List<string>>())
            .ToDictionary(p => p.Key, p => (IReadOnlyList<string>)p.Value, StringComparer.Ordinal);
        return new IncludeFilter(ids, projected);
    }

    private sealed class IncludeFilterFile
    {
        [JsonProperty("types")] public List<string>? Types { get; set; }
        [JsonProperty("typealiases")] public List<string>? Typealiases { get; set; }
        [JsonProperty("projected_members")] public Dictionary<string, List<string>>? ProjectedMembers { get; set; }
    }
}
