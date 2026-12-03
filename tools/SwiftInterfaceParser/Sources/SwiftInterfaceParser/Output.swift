// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

/// JSON contract version. Bump only on shape-change (rename / type change / removal /
/// semantic redefinition). Additive evolution — new optional fact fields, new map
/// dictionaries — stays at the current version because the host binary is vendored in
/// the NuGet package alongside the .NET generator and both sides ship in lockstep. The
/// .NET-side `UnmappedMemberHandling.Disallow` setting still catches accidental
/// one-sided drift at deserialize time, so additive evolution does not require a
/// version bump but does require updating both `Facts` here and
/// `InterfaceFactsJsonPayload` on the .NET side in the same commit.
///
/// v2: `availabilityAnnotations` and `availabilityAnnotationPositions` keys were
/// redefined from "bare `Type.printedName`" to "bare key OR `Type.printedName|paramSig`
/// disambiguation key" so per-overload availability stops broadcasting across siblings.
/// A v1 producer's bare-key-only output silently mis-maps under the v2 consumer's disamb
/// lookup, which is exactly the failure mode the schema check exists to catch — pinning
/// the version forces a clear "rebuild the host binary" error rather than mis-emitted
/// `[Obsolete]` attributes on every overload.
///
/// v3: `enumCaseRawValues` redefined from "string-literal raw values only" to "string
/// OR integer raw values (integers normalized to a base-10 string)". A v2 host omits
/// integer raw values, so a v3 consumer pairing with it would silently fall back to
/// declaration-order ordinals for integer-backed enums (the pre-fix bug) instead of the
/// real Swift raw value; pinning the version forces a "rebuild the host binary" error.
///
/// v4: `asyncAccessorMembers` added as the second oracle for "this property's getter
/// is async". This one DOES bump despite being an additive field, because the
/// additive-stays-put rule rests on `UnmappedMemberHandling.Disallow` catching drift —
/// and that check only fires on an UNEXPECTED key, never on a MISSING one. A v3 host
/// paired with a v4 consumer emits no `asyncAccessorMembers` and declares no coverage,
/// so the consumer silently falls back to the single TBD-symbol oracle: exactly the
/// single-point-of-failure this fact exists to remove, and invisible in the output. A
/// pinned version turns that into a "rebuild the host binary" error instead.
///
/// v5: `asyncAccessorMembers` key shape redefined. A type-level (`static`/`class`)
/// property's key now carries a `"static "` prefix so it no longer collides with an
/// instance property of the same name, and backticks are unescaped rather than causing
/// the member to be dropped. A v4 host emits `Analyzer.label` where a v5 consumer asks
/// for `static Analyzer.label`; the pairing would deserialize cleanly and fall back to
/// the single TBD-symbol oracle, which is the mismatch the handshake exists to reject.
///
/// v6: `asyncAccessorMembers` now also carries subscript keys, spelled
/// `Type.Path.subscript(label:…)` (with the `"static "` prefix for a type-level
/// subscript). A subscript getter has the same async blind spot a property getter has,
/// and a v5 host paired with a v6 consumer emits no subscript keys at all — so every
/// `subscript { get async }` would silently fall back to the single TBD-symbol oracle
/// and, when that is silent too, be emitted as a synchronous indexer over an async entry
/// point. Pinning the version turns the stale host into a "rebuild the host binary" error.
///
/// v7: `typedThrowsErrors` preserves full nested owner paths and stages all
/// overloads (including plain throws) before emitting parameter-signature keys.
/// A v6 host can silently select a different declaration's error type.
///
/// On the .NET side, see `InterfaceFactsJson.SchemaVersion` — values must match.
// v8: Swift 6.4 module selectors are parsed structurally and canonicalized to
// dotted ABI fact names. Older helpers silently corrupt declaration scopes on
// these interfaces; reject a stale binary instead of accepting incomplete facts.
// v9: `extensionMemberCandidates` carries `class func` members (as static) and
// `droppedExtensionCandidates` records every public extension declaration the host did not take.
// A v8 host drops those with no record, so a foreign receiver's member can vanish silently.
// v10: public member, signature and availability facts follow the access level, not an
// allow-list of modifiers; keyword-named members key unescaped. A v9 host leaves
// `public __consuming func` and `func \`repeat\`` out of `publicMemberNames`, and the
// parser withdraws them as module-internal.
// v11: a function's or initializer's availability disambiguation key marks each `inout`
// parameter, so overloads differing only in `inout` keep their own floors. A v9 host keys the
// `inout` overload unmarked, where a v10 consumer no longer looks.
// v12: a function's or initializer's availability disambiguation key ends an `async`
// declaration's signature with `@async`, so a sync and an async overload keep their own floors.
// A v11 host keys the async overload unmarked, where a v12 consumer no longer looks.
// v13: an overload's signature refinement keys spell each typealias as the type it names (beside
// the written spelling), and a family whose overloads disagree under one signature carries a
// `|*` key, whose parameter names are the ones every overload of the family agrees on. A v12
// host leaves such a family unmarked, and a v13 consumer would read its label-only entry, the
// last overload's names and defaults, for every overload that misses a refinement.
// v14: `internalMemberKeys` and `publicMemberNames` key a member by its owner's full nesting
// path (`AES.GCM.SealedBox.init(combined:)`, extension targets minus the module), not the
// innermost type name, and `internalMemberKeys` leaves out `@usableFromInline` members, whose
// ABI attribute already marks them internal. A v13 host keys `SealedBox.init(combined:)`, where
// a v14 consumer no longer looks: every nested type's members would read as absent from the
// public interface and be withdrawn as module-internal.
// v15: `classInheritedTypes` carries each class's and extension's inheritance clause, the only
// record of a conformance to a protocol declared in Objective-C. A v14 host emits no such key and
// declares no coverage, so every such conformance would vanish from the binding silently.
// v16: an overload family whose declarations share a parameter-type signature and differ only in
// their own generic requirements (`signature<D>(for data: D) where D: DataProtocol` beside
// `signature<D>(for digest: D) where D: Digest`) enters each overload's per-parameter facts under
// `bareKey|signature@where:requirements` instead of marking the family `|*`. A v15 host marks it
// ambiguous, and a v16 consumer would give each overload the label shared by the family rather
// than its own parameter name.
// v17: an extension property's `isMutating` also records a `mutating get`. A v16 host reports
// such a getter as non-mutating, and its wrapper would reach the getter through an immutable
// receiver, which swiftc rejects for the whole wrapper module.
// v18: `enumCaseLabels` leaves out a key that two or more cases of one enum share (`case
// rect(Int)` beside `case rect(width: Int)`). A v17 host records the last case's labels under it,
// and the consumer gives them to every case of the family the ABI printed unlabeled, so the
// binding names and calls `rect(_:)` as `rect(width:)`.
// v19: `implicitlyUnwrappedInitializers` records each `init!`, keyed like availability (`inout` and `async` marked). The
// ABI descriptor prints `init?` and `init!` alike, so a v18 host, which emits no such key, would
// leave every `init!` read as an `init?` with nothing to show the fact went missing.
// v20: the actor-isolation member keys carry a `static ` prefix for a type's own members and
// tell overloads apart by their parameter signature (`key|*` family marker, `key|<sig>`,
// `key|!<sig>`). A v19 host keys `Type.member` alone, so one declaration's isolation reaches a
// static or instance namesake and its overloads.
// v21: `conformanceClauses` records, per nominal type, each declaration that names conformances
// (the type's own clause and each extension) with the condition the extension attaches. The ABI
// descriptor lists a generic type's conformances without their where-clauses, so a v20 host,
// which emits no such key, leaves the consumer unable to tell `extension Box: Equatable {}` from
// `extension Box: Equatable where T: Equatable {}`.
// v22: an isolation family member its parameter signature cannot place, and an availability
// overload whose signature merges written types that disagree, is entered again under its
// qualified signature (`key|=<sig>`, `key|!=<sig>`: `inout`, type qualifiers and optionality
// kept). The isolation keys also cover subscripts and module-level variables, and a `nonisolated`
// free function enters `nonisolatedMembers`. A v21 host leaves such a member unplaced, so a plain
// overload beside an isolated `inout` namesake binds async, and an isolated subscript binds sync.
// v23: `openDeclarations` records each class and class member declared `open`. The ABI descriptor's
// `isOpen` marks plain `public` members of an open class too in some builds, and a consumer that
// trusts it overrides members swiftc refuses to let another module override. A v22 host emits no
// such key, so the consumer would read every member as not open and bridge nothing; pinning the
// version makes the stale host fail fast instead.
let kSchemaVersion = 23

/// Top-level JSON document. Mirrors the .NET-side `InterfaceFactsJson` contract.
///
/// `coveredFacts` is the explicit "this producer populated these facts" signal — the
/// aggregator merges per fact based on this set, so a fact that's covered-but-empty
/// (`mainActorTypes: []`) is distinct from a fact that's not produced at all (key
/// absent from `facts`).
struct ParserOutput: Encodable {
    let schemaVersion: Int
    let coveredFacts: [String]
    let facts: Facts

    init(coveredFacts: [String], facts: Facts) {
        self.schemaVersion = kSchemaVersion
        self.coveredFacts = coveredFacts
        self.facts = facts
    }
}

/// The fact bag. Every field is Optional — an absent (null) field means
/// "this producer did not populate this fact"; an empty collection means
/// "this producer populated it and found nothing." The .NET aggregator
/// uses `coveredFacts` (not nullness) as the authoritative coverage signal,
/// but nullable fields prevent silent data loss if `coveredFacts` and the
/// `facts` payload disagree.
///
/// Covers the complete SwiftInterfaceFacts set. Field names are lowerCamelCase to match
/// System.Text.Json's default `PropertyNamingPolicy.CamelCase` on the .NET side.
struct Facts: Encodable {
    var mainActorTypes: [String]?
    var mainActorTypePositions: [String: SourcePositionJson]?

    // Actor isolation cluster.
    var actorIsolatedMembers: [String]?
    var mainActorIsolatedMembers: [String]?
    var nonisolatedMembers: [String]?
    var customActorTypes: [String]?
    var customActorIsolatorMap: [String: String]?

    // Availability cluster.
    var availabilityAnnotations: [String: [AvailabilityAnnotationJson]]?
    var availabilityAnnotationPositions: [String: SourcePositionJson]?

    // Typed throws.
    var typedThrowsErrors: [String: String]?

    // Initializers declared `init!`, keyed like typed throws.
    var implicitlyUnwrappedInitializers: [String]?

    // Classes and class members declared `open`, keyed by owner path (see OpenDeclarationsWalker).
    var openDeclarations: [String]?

    // Type & member collection.
    var publicTypeNames: [String]?
    var internalMemberKeys: [String]?
    var publicMemberNames: [String]?
    var markerProtocolConformances: [String: [String]]?

    // Enum facts.
    var enumCaseLabels: [String: [String?]]?
    var enumCaseRawValues: [String: String]?

    // Signature facts.
    var parameterNames: [String: [String]]?
    var defaultParameterValues: [String: [String?]]?
    var autoclosureParameters: [String: [Bool]]?
    var subscriptLabels: [String: [String]]?
    var variadicMembers: [String]?
    var constLiteralParameters: [String: [Bool]]?
    var closureParameterAttributes: [String: [[String]]]?

    // Async-accessor fact: qualified keys of properties whose `get` accessor is async.
    var asyncAccessorMembers: [String]?

    // SPI-only conformances (read from the sibling `.private.swiftinterface`).
    var spiOnlyConformances: [String]?

    // Qualified-type-path → explicit `@objc(CustomName)` runtime name.
    var objcRuntimeNames: [String: String]?

    // Qualified-type-path → inheritance-clause entries of a class or extension.
    var classInheritedTypes: [String: [String]]?

    // Qualified-type-path → each declaration naming conformances, with its condition.
    var conformanceClauses: [String: [ConformanceClauseJson]]?

    // Protocol-level facts.
    var conventionCProtocols: [String]?
    var conventionCProtocolPositions: [String: SourcePositionJson]?
    var hiddenRequirementProtocols: [String: [String]]?

    // Non-fact methods behind the producer abstraction.
    var protocolNames: [String]?
    var protocolExtensionMethods: [String: [ProtocolExtensionMethodInfo]]?
    var extensionMemberCandidates: [ExtensionMemberCandidateInfo]?
    var droppedExtensionCandidates: [DroppedExtensionCandidateInfo]?
}

/// Wire shape for `DroppedExtensionCandidate`: a public extension declaration the host saw and did
/// not take as an extension member candidate, with the reason.
struct DroppedExtensionCandidateInfo: Encodable {
    let extendedTypeName: String
    let kind: String
    let name: String
    let printedName: String
    let rawSignature: String
    let isStatic: Bool
    /// The enclosing extension's `where` clause, or "".
    let whereClause: String
    let reason: String
}

/// Wire shape for one declaration's conformance clause: the inherited entries it names, and the
/// condition it attaches (an extension's generic arguments and `where` clause; "" for none).
struct ConformanceClauseJson: Encodable {
    let inheritedTypes: [String]
    let condition: String
}

struct SourcePositionJson: Encodable {
    let filePath: String
    let line: Int
    let column: Int
}

/// Mirrors .NET's `AvailabilityAnnotation` record. All fields nullable except the booleans;
/// matches what the regex parser's `ParseAvailableClause` constructs.
struct AvailabilityAnnotationJson: Encodable, Equatable {
    let platform: String?
    let introducedVersion: String?
    let deprecatedVersion: String?
    let obsoletedVersion: String?
    let isUnconditionallyDeprecated: Bool
    let isUnconditionallyUnavailable: Bool
    let message: String?
    let renamed: String?
}

/// Wire shape for `ProtocolExtensionMethodDecl`. Mirrors the model's required
/// fields. `protocolQualifiedName` is excluded from the wire because it's
/// redundant with the dictionary key — the .NET-side conversion fills it from
/// the key when materializing the decl.
struct ProtocolExtensionMethodInfo: Encodable {
    let methodName: String
    let rawSignature: String
    let printedName: String
    let returnsSelf: Bool
    let isMainActorIsolated: Bool
    let isStatic: Bool
    let isProperty: Bool
    let hasSetter: Bool
    let isDeprecated: Bool
    let isMutating: Bool
    let whereConstraints: [String]
}

/// Wire shape for `ExtensionMemberCandidate`. Same payload as
/// `ProtocolExtensionMethodInfo` plus the verbatim `extendedTypeName` (no
/// module-context partitioning happens host-side).
struct ExtensionMemberCandidateInfo: Encodable {
    let extendedTypeName: String
    let methodName: String
    let rawSignature: String
    let printedName: String
    let returnsSelf: Bool
    let isMainActorIsolated: Bool
    let isStatic: Bool
    let isProperty: Bool
    let hasSetter: Bool
    let isDeprecated: Bool
    let isMutating: Bool
    let whereConstraints: [String]
}
