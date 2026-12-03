// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Actionability tier of a skipped item — the answer to "does a human need to look at this?".
/// Every <see cref="SkipReason"/> maps to exactly one tier via <see cref="SkipDispositionClassifier"/>,
/// so the flat per-item skip list rolls up into "N expected, M to review" without re-deriving each
/// reason's character by hand on every triage pass.
/// </summary>
/// <remarks>
/// Ordered least-actionable → most-actionable so the enum order doubles as display order:
/// nothing-to-do first, "look at this" last.
/// </remarks>
public enum SkipDisposition
{
    /// <summary>
    /// The skipped member is not actually lost: closed CSM projections recover its consumer surface
    /// (e.g. an open-generic <c>items : MusicItemCollection&lt;AnyType&gt;</c> property whose typed
    /// <c>Items()</c> getters are projected per conformer), or the trailing-default rescue emitted a
    /// trimmed form of a member the gate refused for a trailing defaulted parameter. Least actionable
    /// of all — the row exists only so the refused member is accounted for, and its
    /// <see cref="SkippedItem.RecoveredBy"/> annotation names the recovering projections. Determined
    /// from emission facts, never a name guess.
    /// </summary>
    Recovered,

    /// <summary>
    /// The declaration was never part of the module's public surface, so the consumer never had it
    /// and nothing was lost (module-internal / underscore-internal / on an internal parent type).
    /// </summary>
    ExpectedNonPublic,

    /// <summary>
    /// A correct-by-design skip: the declaration is pruned deliberately, provided by another package,
    /// requires an upstream Swift change to become bindable, or hits a structural limit of the binding
    /// model (e.g. static protocol requirements have no instance witness slot). Defensible; not a
    /// generator bug and not something a triage pass needs to act on.
    /// </summary>
    ExpectedStructural,

    /// <summary>
    /// A documented generator gap where the declaration could in principle be bound but is not yet —
    /// a Swift-wrapper workaround exists. These are the candidates for future generator work, and are
    /// consumer-visible losses, but each has a known cause.
    /// </summary>
    KnownLimitation,

    /// <summary>
    /// The tool cannot yet explain this skip: a missing handler, a stripped wrapper symbol, an
    /// unclassified reason, a protocol dropped for a cause the shape attribution did not identify, or
    /// any future <see cref="SkipReason"/> added without a disposition. This is exactly the set a human
    /// should look at — the "20% to investigate". Review == 0 means every skip has a defensible tier.
    /// </summary>
    Review,
}

/// <summary>
/// Maps each <see cref="SkipReason"/> to a <see cref="SkipDisposition"/>. This is the single table
/// that encodes "is this skip expected or worth a look" so triage never re-derives it per conversation.
/// </summary>
/// <remarks>
/// The map is exhaustive by test, not by compiler: <c>SkipDispositionClassifierTests</c> asserts every
/// <see cref="SkipReason"/> enum value has an explicit entry. A new reason added without one still
/// classifies (defaults to <see cref="SkipDisposition.Review"/>, so it is never silently called
/// "expected") but trips that test — forcing the disposition to be declared here, in one place.
/// </remarks>
public static class SkipDispositionClassifier
{
    private static readonly IReadOnlyDictionary<SkipReason, SkipDisposition> Dispositions =
        new Dictionary<SkipReason, SkipDisposition>
        {
            // ── Expected — never public surface ──────────────────────────────────────────────
            [SkipReason.ModuleInternal] = SkipDisposition.ExpectedNonPublic,
            [SkipReason.UnderscorePrefixInternal] = SkipDisposition.ExpectedNonPublic,
            [SkipReason.ParentModuleInternalNoFallback] = SkipDisposition.ExpectedNonPublic,

            // ── Expected — correct-by-design / structural / provided-elsewhere ────────────────
            [SkipReason.SynthesizedCodable] = SkipDisposition.ExpectedStructural,
            [SkipReason.SwiftUIView] = SkipDisposition.ExpectedStructural,
            [SkipReason.StaticProtocolMember] = SkipDisposition.ExpectedStructural,
            [SkipReason.ExtensionDefault] = SkipDisposition.ExpectedStructural,
            [SkipReason.OwnedByAppleSupplement] = SkipDisposition.ExpectedStructural,
            [SkipReason.AncestorSkipped] = SkipDisposition.ExpectedStructural,
            [SkipReason.Pattern2InternalTypeReach] = SkipDisposition.ExpectedStructural,
            // Retired: kept for total coverage; a consequence of proxy suppression, never "look at this".
            [SkipReason.SuppressedProxyMethodBody] = SkipDisposition.ExpectedStructural,
            // A property whose @_cdecl wrapper was declined still binds through the generator's
            // BASELINE mechanism — a direct CallConvSwift P/Invoke on the Swift accessor symbol. The
            // wrapper is an upgrade over that path, not a precondition for it, so the row records
            // which strategy a property ended up on rather than a loss. It is a row at all because
            // the fall-through was previously anonymous, and an anonymous fall-through is how a
            // mis-detected async getter reached a synchronous P/Invoke unnoticed.
            [SkipReason.PropertyWrapperDeclinedDirectPInvoke] = SkipDisposition.ExpectedStructural,

            // ── Known limitation — documented gap, Swift-wrapper workaround, consumer-visible ─
            [SkipReason.UnsupportedType] = SkipDisposition.KnownLimitation,
            [SkipReason.AnyTypeFallback] = SkipDisposition.KnownLimitation,
            [SkipReason.AsyncProperty] = SkipDisposition.KnownLimitation,
            [SkipReason.SwiftUIConstraint] = SkipDisposition.KnownLimitation,
            [SkipReason.CombineFramework] = SkipDisposition.KnownLimitation,
            [SkipReason.GenericProtocolConstraint] = SkipDisposition.KnownLimitation,
            [SkipReason.UnsatisfiedGenericConstraint] = SkipDisposition.KnownLimitation,
            [SkipReason.UnsupportedSignature] = SkipDisposition.KnownLimitation,
            [SkipReason.UnsupportedExistential] = SkipDisposition.KnownLimitation,
            [SkipReason.UnsupportedClosure] = SkipDisposition.KnownLimitation,
            [SkipReason.UnsupportedAsyncStream] = SkipDisposition.KnownLimitation,
            // Retired (AsyncThrowingStream now bound); classified with its async-stream family.
            [SkipReason.UnsupportedThrowingAsyncStream] = SkipDisposition.KnownLimitation,
            [SkipReason.DuplicateSignature] = SkipDisposition.KnownLimitation,
            [SkipReason.GenericTypeCallback] = SkipDisposition.KnownLimitation,
            [SkipReason.ActorIsolatedAsyncStream] = SkipDisposition.KnownLimitation,
            [SkipReason.ActorIsolatedConstructor] = SkipDisposition.KnownLimitation,
            [SkipReason.NonBlittableCallConvSwift] = SkipDisposition.KnownLimitation,
            [SkipReason.IndeterminatePwtShape] = SkipDisposition.KnownLimitation,
            [SkipReason.IndeterminateStructLayout] = SkipDisposition.KnownLimitation,
            // A ~Copyable struct that would project by value is a decided capability gap: C# has no
            // move-only value type to project it onto, so the binding refuses the type rather than
            // offer copy semantics for a value Swift permits one owner of. Documented with a reopen
            // trigger, so KnownLimitation rather than Review.
            [SkipReason.NonCopyableValueProjection] = SkipDisposition.KnownLimitation,
            // Dependent skip. Whether it is a limitation or a bug is decided by the referenced type's
            // own row, not here, so this one must not claim Review on its own account — that would
            // double-count a single blocked type as one review item per member that mentions it.
            [SkipReason.SkippedTypeReference] = SkipDisposition.KnownLimitation,
            // A decided capability boundary, not an open defect: the supported ~Copyable lane is a
            // directly named type, and widening it to nested slots needs a move-aware marshalling
            // path that does not exist yet. Documented with a reopen trigger, so KnownLimitation.
            [SkipReason.NonCopyableThroughGenericSlot] = SkipDisposition.KnownLimitation,
            [SkipReason.NonCopyableThroughCopyingLane] = SkipDisposition.KnownLimitation,
            [SkipReason.ProtocolExtensionUncarried] = SkipDisposition.KnownLimitation,
            // Same family, keyed on the route rather than the slot: the member's whole signature
            // declines the wrapper that would carry the move, and widening the wrapper's admission
            // rules to cover it is a separate capability, so this is a boundary rather than a defect.
            [SkipReason.NonCopyableWithoutMoveCapableRoute] = SkipDisposition.KnownLimitation,
            [SkipReason.CovariantReturnNotRepresentable] = SkipDisposition.KnownLimitation,
            [SkipReason.NetUnavailableType] = SkipDisposition.KnownLimitation,
            [SkipReason.AbsentFrameworkType] = SkipDisposition.KnownLimitation,
            // The wrapper would compile and call the wrong declaration; declining is the decided
            // outcome when no omitted default can be spelled out to pin the call.
            [SkipReason.AmbiguousSwiftOverloadCall] = SkipDisposition.KnownLimitation,
            [SkipReason.AmbiguousEnumCaseSymbol] = SkipDisposition.KnownLimitation,
            // Constrained-extension wrapper (same-name extension collision or narrower-than-parent
            // generic constraints) and generic-enum payload case constructors are decided, documented
            // gaps — conditional-conformance wrapper extensions / open-generic enum case wrappers are
            // not yet supported. Skipped honestly at planning time (no dangling SBW_ claim), so they
            // are attributed KnownLimitation, not the Review-tier MissingWrapperSymbol they replaced.
            [SkipReason.ConstrainedExtensionWrapper] = SkipDisposition.KnownLimitation,
            [SkipReason.GenericEnumCaseConstructor] = SkipDisposition.KnownLimitation,
            // A degraded reverse-dispatch member (throwing PRODUCE stub / consume-only / fail-fast
            // receiver) is a decided, documented capability gap — the {Protocol}Proxy could not be
            // synthesized, so C#-authored conformance to that protocol isn't possible. Consumer-visible
            // but attributed, so KnownLimitation, not Review. The per-site cause lives in Details.
            [SkipReason.SuppressedProxyMemberDegraded] = SkipDisposition.KnownLimitation,
            // A conformance the validator could not fully implement is a real consumer-visible loss
            // (the type can no longer be passed where the protocol is expected), but never an
            // unexplained one: the row carries the first unmet requirement by name, which is exactly
            // what a triage pass would otherwise have to re-derive. Attributed, so KnownLimitation.
            [SkipReason.ConformanceNotFullyImplementable] = SkipDisposition.KnownLimitation,
            // A PAT conformance whose associated types are not all concretely bound is the same
            // decided gap in a different shape: the closed generic base-list entry cannot be named,
            // the row says which binding stayed open, and the type is still boxable. Attributed.
            [SkipReason.ConformanceProtocolHasAssociatedTypes] = SkipDisposition.KnownLimitation,
            // A conformance to a protocol the run never loaded is a consumer-visible loss with a
            // fully known cause and a fix that needs no source change — pass the declaring module's
            // database. Not ExpectedStructural: nothing about this is correct-by-design, and burying
            // it in an "expected" tier is what let it go unreported in the first place.
            [SkipReason.ConformanceProtocolNotInTypeDatabase] = SkipDisposition.KnownLimitation,
            // A non-dispatchable witness is a documented lowering gap, and the least severe kind of
            // loss in this tier: the member is still declared and still callable on a concrete
            // instance, so only the protocol-typed call path is gone. The per-site shape reason is
            // in Details.
            [SkipReason.ProtocolWitnessNotDispatchable] = SkipDisposition.KnownLimitation,
            // A hollow reverse-dispatch vtable is a real consumer-visible loss — the C#-implements-the-
            // protocol direction is gone entirely — but a fully attributed one: the row enumerates each
            // requirement and the shape that kept its slot null, and the emitted interface carries the
            // matching SB0010 marker. Attributed, so KnownLimitation rather than Review.
            [SkipReason.ProtocolProxyVtableEmpty] = SkipDisposition.KnownLimitation,
            [SkipReason.ProtocolExtensionDefaultUnreachable] = SkipDisposition.KnownLimitation,
            [SkipReason.ObjCOptionalRequirementNotDispatched] = SkipDisposition.KnownLimitation,
            [SkipReason.AsyncRequirementCalledSynchronously] = SkipDisposition.KnownLimitation,
            [SkipReason.ActorIsolatedSetter] = SkipDisposition.KnownLimitation,

            // An emitter fault is the one skip that is never defensible: the generator threw on a
            // shape it was supposed to lower. Containment keeps the rest of the module shippable, but
            // every one of these is an open generator defect, so they belong in the tier a human is
            // required to work through rather than in any "expected" bucket.
            [SkipReason.EmitterFault] = SkipDisposition.Review,

            // ── ObjC binding path ─────────────────────────────────────────────────────────────
            // Dispositions mirror the Swift-side character of each cause: a type the registry
            // simply doesn't carry yet, an unsupported construct, a duplicate-signature collision,
            // and a variadic are consumer-visible documented gaps (KnownLimitation); a
            // deliberately-unavailable API, an accessibility/name-conflict resolution, an empty
            // category, a flattened duplicate selector, and an over-binding with no native symbol
            // are correct-by-design structural skips (ExpectedStructural). None are Review — every
            // ObjC drop the pipeline records has an attributed cause here.
            [SkipReason.ObjCUnresolvableType] = SkipDisposition.KnownLimitation,
            [SkipReason.ObjCUnsupportedConstruct] = SkipDisposition.KnownLimitation,
            [SkipReason.ObjCDuplicateSignature] = SkipDisposition.KnownLimitation,
            [SkipReason.ObjCVariadicFunction] = SkipDisposition.KnownLimitation,
            [SkipReason.ObjCUnavailableApi] = SkipDisposition.ExpectedStructural,
            [SkipReason.ObjCAccessibilityConflict] = SkipDisposition.ExpectedStructural,
            [SkipReason.ObjCEmptyCategory] = SkipDisposition.ExpectedStructural,
            [SkipReason.ObjCDuplicateSelector] = SkipDisposition.ExpectedStructural,
            [SkipReason.ObjCMissingNativeSymbol] = SkipDisposition.ExpectedStructural,
            // Nothing of the type is exported to bind, and the C declaration it wraps belongs to the
            // module's Objective-C surface, so the row is a fact about the input, not a gap to close.
            [SkipReason.ClangImporterSynthesizedType] = SkipDisposition.ExpectedStructural,

            // A member accounted for because its declaring type was suppressed as a whole is
            // context-dependent, like the EveryProtocol row below: a member of a never-public parent
            // was never public either, while a member of any other suppressed parent is a structural
            // loss. The per-item Classify(SkippedItem) overload refines this from the recorded cause;
            // the reason-only default is the structural tier, which is the conservative half (it
            // counts toward lost public surface rather than silently excusing itself).
            [SkipReason.ParentTypeSuppressed] = SkipDisposition.ExpectedStructural,

            // ── Review — the tool cannot (yet) explain the skip ───────────────────────────────
            [SkipReason.MissingHandler] = SkipDisposition.Review,
            [SkipReason.MissingWrapperSymbol] = SkipDisposition.Review,
            // EveryProtocol conformance skips are context-dependent: the reason alone cannot tell an
            // internal protocol (expected) from a genuinely-unexplained public one. The per-item
            // Classify(SkippedItem) overload refines this via the recorded shape cause; the reason-only
            // default is Review so an unattributed one always surfaces.
            [SkipReason.EveryProtocolConformanceSkipped] = SkipDisposition.Review,
            [SkipReason.Unknown] = SkipDisposition.Review,
        };

    /// <summary>
    /// The reasons that have an explicit disposition. A <see cref="SkipReason"/> absent from this set
    /// defaults to <see cref="SkipDisposition.Review"/> at runtime and fails the completeness test —
    /// so an unmapped reason is never silently treated as "expected".
    /// </summary>
    public static IReadOnlyCollection<SkipReason> ExplicitlyClassifiedReasons { get; } = Dispositions.Keys.ToHashSet();

    /// <summary>
    /// Whether a row of this reason describes a member whose C# declaration WAS written and is only
    /// degraded on some call path — as opposed to a member that is absent from the output. Rows like
    /// these are recorded through <see cref="ReportCollector.RecordMemberDegraded"/> so they stay
    /// countable by reason, but the surface they describe still exists, so anything that measures
    /// LOST surface has to exclude them or it reports shipped API as missing.
    /// </summary>
    public static bool IsDeclaredButDegraded(SkipReason reason) =>
        reason == SkipReason.ProtocolWitnessNotDispatchable
        // The interface AND the proxy are both emitted; only the reverse-dispatch direction is dead,
        // so counting this row as lost surface would report shipped API as missing.
        || reason == SkipReason.ProtocolProxyVtableEmpty
        // Declared on the interface and working for every C# implementation that supplies it; only
        // an implementation that omits it loses Swift's default (void: no-op, value: refused at wrap).
        || reason == SkipReason.ProtocolExtensionDefaultUnreachable
        // Declared on the interface as a no-op default; only the reverse direction never fires.
        || reason == SkipReason.ObjCOptionalRequirementNotDispatched
        // Declared and called; only the call blocks a Swift thread instead of suspending.
        || reason == SkipReason.AsyncRequirementCalledSynchronously
        // The property is fully declared and, on most shapes, fully working — only the wrapper
        // strategy differs. Counting it as lost surface would report shipped (and usually
        // perfectly functional) API as missing.
        || reason == SkipReason.PropertyWrapperDeclinedDirectPInvoke;

    /// <summary>
    /// Classifies a skip reason in isolation. For <see cref="SkipReason.EveryProtocolConformanceSkipped"/>
    /// prefer <see cref="Classify(SkippedItem)"/>, which refines the tier from the recorded shape cause.
    /// </summary>
    public static SkipDisposition Classify(SkipReason reason) =>
        Dispositions.TryGetValue(reason, out var disposition) ? disposition : SkipDisposition.Review;

    /// <summary>
    /// Classifies a single skipped item. Identical to <see cref="Classify(SkipReason)"/> except for
    /// <see cref="SkipReason.EveryProtocolConformanceSkipped"/>, whose actionability depends on the
    /// dropped protocol's shape (recorded into <see cref="SkippedItem.Details"/> by
    /// <see cref="EveryProtocolSkipCause"/>), and <see cref="SkipReason.ParentTypeSuppressed"/>,
    /// whose actionability follows the declaring type's own tier (recorded by
    /// <see cref="SuppressedParentSkipCause"/>).
    /// </summary>
    public static SkipDisposition Classify(SkippedItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        // A row whose surface another emission produced (a closed CSM projection, a rescued trimmed
        // form) is not a loss, regardless of the raw skip reason — the annotation is an emission fact,
        // so it overrides the reason-only tier.
        if (item.RecoveredBy is { Count: > 0 })
            return SkipDisposition.Recovered;
        return item.Reason switch
        {
            SkipReason.EveryProtocolConformanceSkipped => EveryProtocolSkipCause.ClassifyDisposition(item.Details),
            SkipReason.ParentTypeSuppressed => SuppressedParentSkipCause.ClassifyDisposition(item.Details),
            _ => Classify(item.Reason),
        };
    }
}

/// <summary>
/// The controlled vocabulary for a <see cref="SkipReason.ParentTypeSuppressed"/> row, shared between
/// the writer (the post-emission reconciliation in <c>ReportCollector</c>) and the reader
/// (<see cref="ClassifyDisposition"/>). A member accounted for this way carries no cause of its own —
/// the cause is the declaring type's suppression — so the only thing the row has to encode is whether
/// that type was public surface at all, which is what decides whether the member counts as lost.
/// </summary>
/// <remarks>
/// The token is a fixed substring rather than the parent's <see cref="SkipReason"/> name so the reader
/// never has to parse an enum out of prose: the two tiers are decided once, at record time, from the
/// parent's own disposition.
/// </remarks>
public static class SuppressedParentSkipCause
{
    /// <summary>
    /// The declaring type was never part of the module's public surface (module-internal,
    /// underscore-internal, <c>@_spi</c>), so its members were never visible to a consumer and
    /// nothing was lost by not binding them.
    /// </summary>
    public const string NeverPublicParent = "declaring type was never public surface";

    /// <summary>
    /// The declaring type was public but suppressed as a whole, so the member has no C# type to be
    /// declared on. A real consumer-visible loss with an attributed structural cause.
    /// </summary>
    public const string SuppressedParent = "declaring type is suppressed and emits no C# declaration";

    /// <summary>
    /// The declaring type is deliberately left to the Apple supplement package, and the member is
    /// one the supplement's manifest entry records as projected, so it ships there with the type —
    /// nothing is lost. A member the entry does not record gets <see cref="SupplementUnprojected"/>
    /// instead. Rows carrying this text also carry
    /// <see cref="SkipReason.OwnedByAppleSupplement"/> as their own reason (not
    /// <see cref="SkipReason.ParentTypeSuppressed"/>), so <see cref="ClassifyDisposition"/> never
    /// reads it; it exists so the human-facing report tells the same story the reason does.
    /// </summary>
    public const string SupplementOwnedParent =
        "declaring type is owned by the Apple supplement and its surface ships with the supplement projection";

    /// <summary>
    /// The declaring type is owned by the Apple supplement, but the supplement projects only the
    /// type (a value-witness handle) and the members its manifest entry records, and this member is
    /// not one of them. Unlike <see cref="SupplementOwnedParent"/> the member is missing from every
    /// package, so the row keeps <see cref="SkipReason.ParentTypeSuppressed"/> as its reason (it is
    /// counted as lost surface) and this token selects <see cref="SkipDisposition.KnownLimitation"/>:
    /// the gap is the supplement's, closed by projecting the member there.
    /// </summary>
    public const string SupplementUnprojected =
        "declaring type is owned by the Apple supplement, which does not project this member";

    /// <summary>
    /// Builds the <see cref="SkippedItem.Details"/> text for a member accounted for against a
    /// suppressed declaring type. <paramref name="parentNeverPublic"/> selects the tier token;
    /// <paramref name="parentReason"/> is echoed for the human reading the report so the row points
    /// at the declaring type's own entry instead of dead-ending.
    /// </summary>
    public static string Format(string parentQualifiedName, SkipReason parentReason, bool parentNeverPublic)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentQualifiedName);
        var tier = parentNeverPublic ? NeverPublicParent : SuppressedParent;
        return $"'{parentQualifiedName}' — {tier} ({parentReason}); the member was never reached by a member gate.";
    }

    /// <summary>
    /// Builds the <see cref="SkippedItem.Details"/> text for a member accounted for against a
    /// supplement-owned declaring type — the arm of the reconciliation whose rows inherit
    /// <see cref="SkipReason.OwnedByAppleSupplement"/> instead of the generic parent-suppression
    /// reason, and whose wording must match: the surface exists in the supplement, it is not a hole.
    /// </summary>
    public static string FormatSupplementOwned(string parentQualifiedName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentQualifiedName);
        return $"'{parentQualifiedName}' — {SupplementOwnedParent}; the member was never reached by a member gate.";
    }

    /// <summary>
    /// Builds the <see cref="SkippedItem.Details"/> text for a member of a supplement-owned
    /// declaring type that the supplement does not project (<see cref="SupplementUnprojected"/>).
    /// </summary>
    public static string FormatSupplementUnprojected(string parentQualifiedName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentQualifiedName);
        return $"'{parentQualifiedName}' — {SupplementUnprojected}; no package declares it.";
    }

    /// <summary>
    /// Maps a recorded parent-suppressed <see cref="SkippedItem.Details"/> string to a disposition.
    /// A never-public parent yields <see cref="SkipDisposition.ExpectedNonPublic"/> (the member was
    /// never consumer-visible); any other suppressed parent yields
    /// <see cref="SkipDisposition.ExpectedStructural"/> — the loss is real and counts toward lost
    /// public surface, but it is attributed and the actionable row is the declaring type's, not one
    /// copy of it per member. Details the writer did not stamp fall through to
    /// <see cref="SkipDisposition.Review"/> rather than being excused by default.
    /// </summary>
    public static SkipDisposition ClassifyDisposition(string? details)
    {
        if (details == null)
            return SkipDisposition.Review;
        if (details.Contains(NeverPublicParent, StringComparison.Ordinal))
            return SkipDisposition.ExpectedNonPublic;
        if (details.Contains(SupplementUnprojected, StringComparison.Ordinal))
            return SkipDisposition.KnownLimitation;
        if (details.Contains(SuppressedParent, StringComparison.Ordinal))
            return SkipDisposition.ExpectedStructural;
        return SkipDisposition.Review;
    }
}

/// <summary>
/// The controlled vocabulary of causes for an <see cref="SkipReason.EveryProtocolConformanceSkipped"/>
/// skip, shared between the writer (<c>ProtocolHandler</c>, which stamps the cause into the skip
/// <see cref="SkippedItem.Details"/>) and the reader (<see cref="ClassifyDisposition"/>, which buckets
/// it). Keeping the tokens in one place is what lets the classifier read <c>Details</c> without a
/// fragile magic-string contract.
/// </summary>
public static class EveryProtocolSkipCause
{
    /// <summary>The dropped protocol is module-internal — never public surface.</summary>
    public const string ModuleInternal = "module-internal protocol";

    /// <summary>
    /// The dropped protocol has associated types or a <c>Self</c> requirement — a structural limit of
    /// instance-witness reverse dispatch, not an internal-visibility case.
    /// </summary>
    public const string AssociatedTypeOrSelf = "associated-type or Self-constrained protocol";

    /// <summary>
    /// The protocol was dropped before any conformance decision was recorded and its shape did not
    /// identify a specific cause — the genuinely-unexplained case that a human should look at.
    /// </summary>
    public const string NoDecisionRecorded = "no decision recorded";

    // ── Dropped-from-candidacy structural causes ─────────────────────────────────────────
    // A protocol filtered out of `suitableProtocols` (dropped candidacy) BEFORE any
    // RecordConformanceDecision call reaches ProtocolHandler with GetConformanceSkipReason==null
    // and falls back to ForDroppedProtocol, which — for a public, non-Self, non-associated-type
    // protocol — can only report `NoDecisionRecorded` (Review-tier noise). The
    // EmitEveryProtocolConformances post-step attributes each such drop to the specific structural
    // filter that fired (mirroring the suitableProtocols .Where chain in order) and records THIS
    // token, so the skip classifies as ExpectedStructural instead of Review. None of these tokens
    // contain the `NoDecisionRecorded` / `ModuleInternal` substrings, so ClassifyDisposition buckets
    // them structural by exclusion.

    /// <summary>Re-exported stdlib/foreign protocol — its requirements are not defined in this module.</summary>
    public const string DroppedForeignProtocol = "re-exported protocol not defined in this module";

    /// <summary>Class-bound protocol requiring NSObject/AnyObject identity semantics EveryProtocol can't provide.</summary>
    public const string DroppedClassIdentity = "class-bound protocol requiring NSObject/AnyObject identity semantics";

    /// <summary>Protocol requires a concrete class superclass EveryProtocol (a plain class) does not inherit.</summary>
    public const string DroppedClassSuperclass = "protocol requires a concrete class-superclass constraint";

    /// <summary>Inherits a protocol EveryProtocol can't witness (CaseIterable / associated-type / unsatisfied stdlib).</summary>
    public const string DroppedInheritsUnsatisfiable = "inherits a protocol EveryProtocol cannot witness";

    /// <summary>A member signature reaches a module-internal type EveryProtocol can't implement against.</summary>
    public const string DroppedInternalTypeReach = "member signature reaches a module-internal type";

    /// <summary>Sibling protocols require a same-named property at conflicting types — both are dropped.</summary>
    public const string DroppedPropertyTypeConflict = "sibling-protocol property-type conflict";

    /// <summary>A sibling protocol requires a property whose name collides with this protocol's same-named method.</summary>
    public const string DroppedMemberKindConflict = "sibling-protocol member-kind conflict (property vs same-named method)";

    /// <summary>
    /// A protocol nested in a type shares its simple name with another protocol of the module. The
    /// reverse-dispatch artifacts (the C# proxy class, the Swift vtable struct and its registration
    /// entry point) are named by the simple name, so only a uniquely named nested protocol gets them.
    /// </summary>
    public const string DroppedNestedNameCollision = "nested protocol shares its simple name with another protocol of the module, which its reverse-dispatch proxy name would collide with";

    /// <summary>Dropped from EveryProtocol candidacy by a structural filter with no more-specific attribution.</summary>
    public const string DroppedCandidacyStructural = "dropped from EveryProtocol candidacy (structural)";

    /// <summary>
    /// Shape-based cause for a protocol dropped from <c>suitableProtocols</c> before any
    /// <c>RecordConformanceDecision</c> call (so <c>GetConformanceSkipReason</c> returns null).
    /// Internal wins over associated-type/Self so the most-expected tier is reported when both hold.
    /// </summary>
    public static string ForDroppedProtocol(ProtocolDecl protocolDecl)
    {
        ArgumentNullException.ThrowIfNull(protocolDecl);
        if (protocolDecl.IsModuleInternal)
            return ModuleInternal;
        if (protocolDecl.HasSelfRequirement || protocolDecl.AssociatedTypes.Count > 0)
            return AssociatedTypeOrSelf;
        return NoDecisionRecorded;
    }

    /// <summary>
    /// Maps a recorded EveryProtocol skip <see cref="SkippedItem.Details"/> string to a disposition.
    /// Only two cases are special: a module-internal protocol was never public
    /// (<see cref="SkipDisposition.ExpectedNonPublic"/>), and a genuinely-unattributed drop is worth a
    /// look (<see cref="SkipDisposition.Review"/>). Every other cause — the associated-type/Self shape
    /// above, or any specific emit-time decline recorded by <c>EveryProtocolEmitter</c>
    /// (HasSelfRequirement, StaticMethodRequirements, ClassSuperclassRequired, …) — is a defensible
    /// structural limit (<see cref="SkipDisposition.ExpectedStructural"/>).
    /// </summary>
    public static SkipDisposition ClassifyDisposition(string? details)
    {
        if (details == null)
            return SkipDisposition.Review;
        if (details.Contains(ModuleInternal, StringComparison.Ordinal))
            return SkipDisposition.ExpectedNonPublic;
        if (details.Contains(NoDecisionRecorded, StringComparison.Ordinal))
            return SkipDisposition.Review;
        return SkipDisposition.ExpectedStructural;
    }
}
