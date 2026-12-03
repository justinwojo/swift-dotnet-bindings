// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BindingsGeneration.Producers;

/// <summary>
/// AOT-safe deserialization context for the SwiftInterfaceParser JSON contract.
/// System.Text.Json's reflection-based path is gated by IL2026/IL3050; declaring the
/// shape here lets the source generator produce trim/AOT-safe metadata.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    ReadCommentHandling = JsonCommentHandling.Disallow)]
[JsonSerializable(typeof(InterfaceFactsJson))]
[JsonSerializable(typeof(InterfaceFactsJsonPayload))]
[JsonSerializable(typeof(SourcePositionJson))]
[JsonSerializable(typeof(AvailabilityAnnotationJson))]
[JsonSerializable(typeof(ProtocolExtensionMethodJson))]
[JsonSerializable(typeof(ExtensionMemberCandidateJson))]
internal partial class InterfaceFactsJsonContext : JsonSerializerContext
{
}

/// <summary>
/// JSON contract between the SwiftSyntax host program (tools/SwiftInterfaceParser) and the
/// .NET aggregator. Property names are lowerCamelCase to match
/// <c>JsonNamingPolicy.CamelCase</c>; the deserializer rejects unknown properties so a host
/// binary that drifts from the .NET schema fails fast instead of silently dropping data.
/// <para/>
/// SCHEMA VERSIONING: <see cref="SchemaVersion"/> on the host output must match
/// <see cref="ExpectedSchemaVersion"/> on the .NET side. The host binary is vendored in the
/// NuGet package alongside the .NET generator, so both sides ship and update in lockstep —
/// there is no in-the-wild "older .NET reading newer host output" path under normal use.
/// Policy:
/// <list type="bullet">
/// <item><b>Additive evolution stays at the current version.</b> Adding a new optional fact field
///   (new property on <see cref="InterfaceFactsJsonPayload"/>, plus the matching field on
///   <see cref="Facts"/> in <c>tools/SwiftInterfaceParser/Sources/SwiftInterfaceParser/Output.swift</c>,
///   plus a new <see cref="InterfaceFactKind"/> enum value when applicable) does NOT need
///   a version bump as long as both ends move together in the same commit. The
///   <c>UnmappedMemberHandling.Disallow</c> check still catches accidental one-sided drift
///   at deserialize time.</item>
/// <item><b>Bump to the next version on shape change.</b> Renaming a property, changing a
///   property type, removing a property, or changing the meaning of an existing field is
///   breaking; that's when <see cref="ExpectedSchemaVersion"/> moves.</item>
/// </list>
/// Version history:
/// <list type="bullet">
/// <item><b>v1</b> — initial wire format.</item>
/// <item><b>v2</b> — <c>availabilityAnnotations</c> and
///   <c>availabilityAnnotationPositions</c> keys redefined from "bare
///   <c>Type.printedName</c>" to "bare key OR <c>Type.printedName|paramSig</c>
///   disambiguation key" so per-overload availability stops broadcasting across siblings.
///   A v1 producer's bare-key-only output silently mis-maps under the v2 consumer's
///   disamb lookup; pinning the version makes a stale host binary fail fast with the
///   "rebuild the host binary" error rather than emit incorrect <c>[Obsolete]</c>
///   attributes on every overload.</item>
/// <item><b>v3</b> — <c>enumCaseRawValues</c> redefined from "string-literal raw values
///   only" to "string OR integer raw values" (integers normalized to a base-10 string).
///   A v2 host omits integer raw values, so a v3 consumer would silently fall back to
///   declaration-order ordinals for integer-backed enums (e.g. emitting
///   <c>WrongPassword = 7</c> instead of the real <c>= 17009</c>) rather than mis-map;
///   pinning the version makes a stale host binary fail fast instead.</item>
/// <item><b>v4</b> — <c>asyncAccessorMembers</c> added. This one bumps despite being an
///   ADDITIVE field, because the additive-stays-put rule rests on
///   <c>UnmappedMemberHandling.Disallow</c> catching drift — and that check only fires on an
///   UNEXPECTED key, never on a MISSING one. A v3 host paired with a v4 consumer emits no
///   <c>asyncAccessorMembers</c> and declares no coverage for it, so the consumer silently
///   falls back to the single TBD-symbol oracle for accessor async-ness: exactly the
///   single-point-of-failure the fact exists to remove, and invisible in the output. Pinning
///   the version makes a stale host binary fail fast instead.</item>
/// <item><b>v5</b> — <c>asyncAccessorMembers</c> key shape redefined. A type-level
///   (<c>static</c>/<c>class</c>) property's key now carries a <c>"static "</c> prefix so it
///   stops colliding with an instance property of the same name, and backticked identifiers
///   are unescaped instead of dropping the member. A v4 host emits <c>Analyzer.label</c>
///   where a v5 consumer asks for <c>static Analyzer.label</c>: the pairing deserializes
///   cleanly and falls back to the single TBD-symbol oracle, which is precisely the silent
///   mismatch the handshake exists to reject.</item>
/// <item><b>v6</b> — <c>asyncAccessorMembers</c> now also carries subscript keys, spelled
///   <c>Type.Path.subscript(label:…)</c> (with the <c>"static "</c> prefix for a type-level
///   subscript). A subscript getter has the same async blind spot a property getter has, and
///   a v5 host paired with a v6 consumer emits no subscript keys at all — every
///   <c>subscript { get async }</c> would silently fall back to the single TBD-symbol oracle
///   and, when that is silent too, be emitted as a synchronous indexer over an async entry
///   point. Pinning the version makes the stale host binary fail fast instead.</item>
/// <item><b>v7</b> — <c>typedThrowsErrors</c> preserves full nested owner paths and
///   uses parameter-signature keys for overloads, including plain-throws siblings in
///   disambiguation. A v6 host can silently select another declaration's error type.</item>
/// <item><b>v8</b> — Swift 6.4 module selectors are parsed structurally and rendered
///   as dotted ABI names. Older hosts silently corrupt scopes and signatures on
///   these interfaces; rejecting a stale helper prevents partial public facts.</item>
/// <item><b>v9</b> — <c>extensionMemberCandidates</c> also carries <c>class func</c> members (as
///   static), and <c>droppedExtensionCandidates</c> records every public extension declaration the
///   host did not take as a candidate. A v8 host drops those with no record, so a member of a
///   foreign receiver no other path reports vanishes from the binding silently.</item>
/// <item><b>v10</b> — <c>publicMemberNames</c>, the signature facts and the availability facts
///   follow a declaration's access level instead of an allow-list of the modifiers that may
///   follow it, key keyword-named members by their unescaped name, and scope the members of a
///   type whatever modifiers it carries (<c>public indirect enum</c>). A v9 host leaves
///   <c>public __consuming func</c> and <c>func `repeat`</c> out of <c>publicMemberNames</c>,
///   which the parser reads as negative space, so those public members are withdrawn as
///   module-internal.</item>
/// <item><b>v11</b> — the <c>availabilityAnnotations</c> disambiguation key of a function or
///   initializer marks each <c>inout</c> parameter (<c>inout String</c>), so an overload pair that
///   differs only in <c>inout</c> keeps a key per overload instead of sharing one and losing both
///   floors. A v9 host keys the <c>inout</c> overload unmarked, where a v10 consumer no longer
///   looks, and its floor would detach silently.</item>
/// <item><b>v12</b> — that key ends an <c>async</c> declaration's signature with <c>@async</c>,
///   so a sync and an async overload (<c>init(rawValue:)</c> beside <c>init(rawValue:) async</c>)
///   keep a key each instead of the sync one taking the async one's floor. A v11 host keys the
///   async overload unmarked, where a v12 consumer no longer looks.</item>
/// <item><b>v13</b> — an overload's signature refinement keys spell each typealias as the type
///   it names, beside the written spelling, and a family whose overloads disagree under one
///   signature carries a <c>|*</c> key, whose parameter names are the ones every overload of
///   the family agrees on. A v12 host leaves such a family unmarked, and its
///   label-only entry (the last overload's names and defaults) would reach every overload that
///   misses a refinement.</item>
/// <item><b>v14</b> — <c>internalMemberKeys</c> and <c>publicMemberNames</c> key a member by its
///   owner's full nesting path below the module (<c>AES.GCM.SealedBox.init(combined:)</c>) instead
///   of the innermost type name, so two types sharing a leaf name (<c>AES.GCM.SealedBox</c>,
///   <c>ChaChaPoly.SealedBox</c>) no longer share keys, and <c>internalMemberKeys</c> leaves out
///   <c>@usableFromInline</c> members, whose ABI <c>UsableFromInline</c> attribute already marks
///   them internal. A v13 host keys the innermost name, where a v14 consumer no longer looks, and
///   every member of a nested type would be withdrawn as module-internal.</item>
/// <item><b>v15</b> — <c>classInheritedTypes</c> added: the inheritance clause of every class and
///   extension, the only record of a class's conformance to a protocol declared in Objective-C
///   (the ABI descriptor omits it). Bumped despite being additive, as v4 was: a v14 host emits no
///   such key and declares no coverage, so every such conformance would drop out of the binding
///   silently.</item>
/// <item><b>v16</b> — an overload family whose declarations share a parameter-type signature and
///   differ only in their own generic requirements enters each overload's per-parameter facts
///   under <c>bareKey|signature@where:requirements</c>
///   (<see cref="MemberSignatureNormalizer.WithRequirements"/>) instead of marking the family
///   <c>|*</c>. A v15 host marks such a family ambiguous, and every overload would take the
///   family's shared label as its parameter name.</item>
/// <item><b>v17</b> — an extension property's <c>isMutating</c> also records a <c>mutating get</c>,
///   where it had covered only <c>mutating func</c>. A v16 host reports such a getter as
///   non-mutating, and its wrapper would reach the getter through an immutable receiver, which
///   swiftc rejects for the whole wrapper module.</item>
/// <item><b>v18</b> — <c>enumCaseLabels</c> leaves out a key that two or more cases of one enum
///   share (<c>case rect(Int)</c> beside <c>case rect(width: Int)</c>). A v17 host records the last
///   case's labels under it, and the parser gives them to every case of the family the ABI printed
///   unlabeled, so <c>rect(_:)</c> would be named and called as <c>rect(width:)</c>.</item>
/// <item><b>v19</b> — <c>implicitlyUnwrappedInitializers</c> records each <c>init!</c>, keyed like
///   availability (<c>inout</c> and <c>async</c> marked). The ABI descriptor prints <c>init?</c> and <c>init!</c> alike, so a
///   v18 host, which emits no such key, would leave every <c>init!</c> read as an <c>init?</c>
///   with nothing to show the fact went missing.</item>
/// <item><b>v20</b> — the actor-isolation member keys (<c>actorIsolatedMembers</c>,
///   <c>mainActorIsolatedMembers</c>, <c>nonisolatedMembers</c>) carry a <c>static </c> prefix for a
///   type's own members and tell overloads apart by their parameter signature (a <c>key|*</c>
///   family marker, then <c>key|&lt;sig&gt;</c> and <c>key|!&lt;sig&gt;</c>). A v19 host keys
///   <c>Type.member</c> alone, so an instance member's isolation lifts a plain static namesake and a
///   <c>nonisolated</c> overload keeps its isolated sibling synchronous.</item>
/// <item><b>v21</b> — <c>conformanceClauses</c> added: for each nominal type, every declaration
///   naming conformances (its own clause and each extension's) with the condition the extension
///   attaches. The ABI descriptor drops a conformance's where-clause, so a v20 host, which emits no
///   such key, would leave <c>extension Box: Equatable {}</c> indistinguishable from
///   <c>extension Box: Equatable where T: Equatable {}</c>.</item>
/// <item><b>v22</b> — an isolation family member its parameter signature cannot place, and an
///   availability overload whose signature merges written types that disagree, is entered again
///   under its qualified signature (<c>key|=&lt;sig&gt;</c>, <c>key|!=&lt;sig&gt;</c>: <c>inout</c>,
///   type qualifiers and optionality kept). The isolation keys also cover subscripts and
///   module-level variables, and a <c>nonisolated</c> free function enters
///   <c>nonisolatedMembers</c>. A v21 host leaves such a member unplaced, so a plain overload beside
///   an isolated <c>inout</c> namesake binds async, and an isolated subscript binds sync.</item>
/// <item><b>v23</b> — <c>openDeclarations</c> added: each class and class member the interface
///   declares <c>open</c>. The ABI descriptor's <c>isOpen</c> marks plain <c>public</c> members of an
///   open class too, so openness is read from this fact alone. A v22 host emits no such key, and a
///   v23 consumer would read every member as not open and override nothing.</item>
/// </list>
/// </summary>
internal sealed class InterfaceFactsJson
{
    /// <summary>Bump in lockstep with <c>kSchemaVersion</c> in
    /// <c>tools/SwiftInterfaceParser/Sources/SwiftInterfaceParser/Output.swift</c>.</summary>
    public const int ExpectedSchemaVersion = 23;

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    /// <summary>Names of <see cref="InterfaceFactKind"/> values the producer populated.
    /// Authoritative coverage signal for the aggregator. Empty string entries or unknown
    /// names cause hard error during conversion.</summary>
    [JsonPropertyName("coveredFacts")]
    public List<string> CoveredFacts { get; set; } = new();

    [JsonPropertyName("facts")]
    public InterfaceFactsJsonPayload Facts { get; set; } = new();
}

/// <summary>Mirror of <see cref="PartialSwiftInterfaceFacts"/>'s wire shape. Every fact
/// is nullable; nullness alone is NOT the coverage signal — the aggregator combines
/// <see cref="InterfaceFactsJson.CoveredFacts"/> with the payload to merge correctly.
/// New fact fields are additive (see schema-versioning policy above); pair every new
/// field here with the matching field in <c>Output.swift</c>'s <c>Facts</c> struct and
/// the matching <see cref="InterfaceFactKind"/> enum entry.</summary>
internal sealed class InterfaceFactsJsonPayload
{
    [JsonPropertyName("mainActorTypes")]
    public List<string>? MainActorTypes { get; set; }

    [JsonPropertyName("mainActorTypePositions")]
    public Dictionary<string, SourcePositionJson>? MainActorTypePositions { get; set; }

    // Actor isolation cluster (5 facts).
    [JsonPropertyName("actorIsolatedMembers")]
    public List<string>? ActorIsolatedMembers { get; set; }

    [JsonPropertyName("mainActorIsolatedMembers")]
    public List<string>? MainActorIsolatedMembers { get; set; }

    [JsonPropertyName("nonisolatedMembers")]
    public List<string>? NonisolatedMembers { get; set; }

    [JsonPropertyName("customActorTypes")]
    public List<string>? CustomActorTypes { get; set; }

    [JsonPropertyName("customActorIsolatorMap")]
    public Dictionary<string, string>? CustomActorIsolatorMap { get; set; }

    // Availability cluster (2 facts).
    [JsonPropertyName("availabilityAnnotations")]
    public Dictionary<string, List<AvailabilityAnnotationJson>>? AvailabilityAnnotations { get; set; }

    [JsonPropertyName("availabilityAnnotationPositions")]
    public Dictionary<string, SourcePositionJson>? AvailabilityAnnotationPositions { get; set; }

    // Typed throws.
    [JsonPropertyName("typedThrowsErrors")]
    public Dictionary<string, string>? TypedThrowsErrors { get; set; }

    // Initializers declared `init!`.
    [JsonPropertyName("implicitlyUnwrappedInitializers")]
    public List<string>? ImplicitlyUnwrappedInitializers { get; set; }

    // Classes and class members declared `open`.
    [JsonPropertyName("openDeclarations")]
    public List<string>? OpenDeclarations { get; set; }

    // Type & member collection.
    [JsonPropertyName("publicTypeNames")]
    public List<string>? PublicTypeNames { get; set; }

    [JsonPropertyName("internalMemberKeys")]
    public List<string>? InternalMemberKeys { get; set; }

    [JsonPropertyName("publicMemberNames")]
    public List<string>? PublicMemberNames { get; set; }

    [JsonPropertyName("markerProtocolConformances")]
    public Dictionary<string, List<string>>? MarkerProtocolConformances { get; set; }

    // Enum facts.
    [JsonPropertyName("enumCaseLabels")]
    public Dictionary<string, List<string?>>? EnumCaseLabels { get; set; }

    [JsonPropertyName("enumCaseRawValues")]
    public Dictionary<string, string>? EnumCaseRawValues { get; set; }

    // Signature facts.
    [JsonPropertyName("parameterNames")]
    public Dictionary<string, List<string>>? ParameterNames { get; set; }

    [JsonPropertyName("defaultParameterValues")]
    public Dictionary<string, List<string?>>? DefaultParameterValues { get; set; }

    [JsonPropertyName("autoclosureParameters")]
    public Dictionary<string, List<bool>>? AutoclosureParameters { get; set; }

    // 0.12.0 — per-parameter `_const` annotation (compile-time constant requirement).
    // Additive field, populated by the SwiftSyntax host (SignatureFactsWalker).
    // See InterfaceFactsJson schema-versioning policy: adding optional fields stays at the
    // current version as long as both ends move together.
    [JsonPropertyName("constLiteralParameters")]
    public Dictionary<string, List<bool>>? ConstLiteralParameters { get; set; }

    // Per-parameter closure type-level attributes (@MainActor / @Sendable) on protocol
    // requirements. Additive field, populated by the SwiftSyntax host; no schema bump
    // (both ends move together).
    [JsonPropertyName("closureParameterAttributes")]
    public Dictionary<string, List<List<string>>>? ClosureParameterAttributes { get; set; }

    // Qualified keys of properties whose `get` accessor is async. Populated by the SwiftSyntax
    // host (AsyncAccessorWalker). Schema-bumping field (v4) — see the version history above:
    // a stale host silently omits it and the consumer falls back to the single TBD oracle.
    [JsonPropertyName("asyncAccessorMembers")]
    public List<string>? AsyncAccessorMembers { get; set; }

    // SPI-only conformances read from the sibling `*.private.swiftinterface` (the host's
    // `--private-input`). Each entry is `"QualifiedType::UnqualifiedProtocol"`. Additive
    // field, populated by the SwiftSyntax host (SpiOnlyConformancesScanner); covered-but-empty
    // when no private interface exists. No schema bump (both ends move together).
    [JsonPropertyName("spiOnlyConformances")]
    public List<string>? SpiOnlyConformances { get; set; }

    // Qualified-type-path → explicit `@objc(CustomName)` runtime name. Additive field,
    // populated by the SwiftSyntax host (ObjCRuntimeNamesWalker); the ABI JSON drops the ObjC
    // selector argument, so the swiftinterface is the only source. No schema bump (both ends
    // move together).
    [JsonPropertyName("objcRuntimeNames")]
    public Dictionary<string, string>? ObjCRuntimeNames { get; set; }

    // Qualified-type-path → inheritance-clause entries of a class or extension. Additive field,
    // populated by the SwiftSyntax host (ClassInheritanceWalker). No schema bump (both ends move
    // together).
    [JsonPropertyName("classInheritedTypes")]
    public Dictionary<string, List<string>>? ClassInheritedTypes { get; set; }

    // Qualified-type-path → each declaration naming conformances, with its condition. Populated by
    // the SwiftSyntax host (ConformanceClauseWalker); schema v21.
    [JsonPropertyName("conformanceClauses")]
    public Dictionary<string, List<ConformanceClauseJson>>? ConformanceClauses { get; set; }

    [JsonPropertyName("subscriptLabels")]
    public Dictionary<string, List<string>>? SubscriptLabels { get; set; }

    [JsonPropertyName("variadicMembers")]
    public List<string>? VariadicMembers { get; set; }

    // Protocol-level facts.
    [JsonPropertyName("conventionCProtocols")]
    public List<string>? ConventionCProtocols { get; set; }

    [JsonPropertyName("conventionCProtocolPositions")]
    public Dictionary<string, SourcePositionJson>? ConventionCProtocolPositions { get; set; }

    [JsonPropertyName("hiddenRequirementProtocols")]
    public Dictionary<string, List<string>>? HiddenRequirementProtocols { get; set; }

    // Non-fact methods migrated behind the producer abstraction.
    [JsonPropertyName("protocolNames")]
    public List<string>? ProtocolNames { get; set; }

    [JsonPropertyName("protocolExtensionMethods")]
    public Dictionary<string, List<ProtocolExtensionMethodJson>>? ProtocolExtensionMethods { get; set; }

    [JsonPropertyName("extensionMemberCandidates")]
    public List<ExtensionMemberCandidateJson>? ExtensionMemberCandidates { get; set; }

    [JsonPropertyName("droppedExtensionCandidates")]
    public List<DroppedExtensionCandidateJson>? DroppedExtensionCandidates { get; set; }
}

/// <summary>Wire shape for <see cref="DroppedExtensionCandidate"/>.</summary>
internal sealed class DroppedExtensionCandidateJson
{
    [JsonPropertyName("extendedTypeName")]
    public string ExtendedTypeName { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("printedName")]
    public string PrintedName { get; set; } = string.Empty;

    [JsonPropertyName("rawSignature")]
    public string RawSignature { get; set; } = string.Empty;

    [JsonPropertyName("isStatic")]
    public bool IsStatic { get; set; }

    [JsonPropertyName("whereClause")]
    public string WhereClause { get; set; } = string.Empty;

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;
}

/// <summary>Wire shape for <see cref="ProtocolExtensionMethodDecl"/>. Mirrors the
/// model's required fields. <c>protocolQualifiedName</c> is excluded from the wire
/// because it's redundant with the dictionary key — the .NET-side conversion fills
/// it from the key when materializing the decl.</summary>
internal sealed class ProtocolExtensionMethodJson
{
    [JsonPropertyName("methodName")]
    public string MethodName { get; set; } = string.Empty;

    [JsonPropertyName("rawSignature")]
    public string RawSignature { get; set; } = string.Empty;

    [JsonPropertyName("printedName")]
    public string PrintedName { get; set; } = string.Empty;

    [JsonPropertyName("returnsSelf")]
    public bool ReturnsSelf { get; set; }

    [JsonPropertyName("isMainActorIsolated")]
    public bool IsMainActorIsolated { get; set; }

    [JsonPropertyName("isStatic")]
    public bool IsStatic { get; set; }

    [JsonPropertyName("isProperty")]
    public bool IsProperty { get; set; }

    [JsonPropertyName("hasSetter")]
    public bool HasSetter { get; set; }

    [JsonPropertyName("isDeprecated")]
    public bool IsDeprecated { get; set; }

    [JsonPropertyName("isMutating")]
    public bool IsMutating { get; set; }

    [JsonPropertyName("whereConstraints")]
    public List<string> WhereConstraints { get; set; } = new();
}

/// <summary>Wire shape for <see cref="ExtensionMemberCandidate"/>. Same payload as
/// <see cref="ProtocolExtensionMethodJson"/> plus the verbatim
/// <c>extendedTypeName</c> (no module-context partitioning happens host-side).</summary>
internal sealed class ExtensionMemberCandidateJson
{
    [JsonPropertyName("extendedTypeName")]
    public string ExtendedTypeName { get; set; } = string.Empty;

    [JsonPropertyName("methodName")]
    public string MethodName { get; set; } = string.Empty;

    [JsonPropertyName("rawSignature")]
    public string RawSignature { get; set; } = string.Empty;

    [JsonPropertyName("printedName")]
    public string PrintedName { get; set; } = string.Empty;

    [JsonPropertyName("returnsSelf")]
    public bool ReturnsSelf { get; set; }

    [JsonPropertyName("isMainActorIsolated")]
    public bool IsMainActorIsolated { get; set; }

    [JsonPropertyName("isStatic")]
    public bool IsStatic { get; set; }

    [JsonPropertyName("isProperty")]
    public bool IsProperty { get; set; }

    [JsonPropertyName("hasSetter")]
    public bool HasSetter { get; set; }

    [JsonPropertyName("isDeprecated")]
    public bool IsDeprecated { get; set; }

    [JsonPropertyName("isMutating")]
    public bool IsMutating { get; set; }

    [JsonPropertyName("whereConstraints")]
    public List<string> WhereConstraints { get; set; } = new();
}

/// <summary>Wire shape for <see cref="ConformanceClause"/>.</summary>
internal sealed class ConformanceClauseJson
{
    [JsonPropertyName("inheritedTypes")]
    public List<string> InheritedTypes { get; set; } = new();

    [JsonPropertyName("condition")]
    public string Condition { get; set; } = string.Empty;
}

internal sealed class SourcePositionJson
{
    [JsonPropertyName("filePath")]
    public string FilePath { get; set; } = string.Empty;

    [JsonPropertyName("line")]
    public int Line { get; set; }

    [JsonPropertyName("column")]
    public int Column { get; set; }
}

/// <summary>Wire shape for <see cref="AvailabilityAnnotation"/>. Mirrors the record
/// fields exactly; conversion is a 1:1 copy in <see cref="SwiftSyntaxInterfaceFactsProducer"/>.</summary>
internal sealed class AvailabilityAnnotationJson
{
    [JsonPropertyName("platform")]
    public string? Platform { get; set; }

    [JsonPropertyName("introducedVersion")]
    public string? IntroducedVersion { get; set; }

    [JsonPropertyName("deprecatedVersion")]
    public string? DeprecatedVersion { get; set; }

    [JsonPropertyName("obsoletedVersion")]
    public string? ObsoletedVersion { get; set; }

    [JsonPropertyName("isUnconditionallyDeprecated")]
    public bool IsUnconditionallyDeprecated { get; set; }

    [JsonPropertyName("isUnconditionallyUnavailable")]
    public bool IsUnconditionallyUnavailable { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("renamed")]
    public string? Renamed { get; set; }
}
