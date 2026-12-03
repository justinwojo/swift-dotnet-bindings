// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using Xunit;

namespace BindingsGeneration.Tests;

public class SkipDispositionClassifierTests
{
    /// <summary>
    /// The completeness guard: every <see cref="SkipReason"/> must have an explicit disposition. A new
    /// reason added without one still classifies (defaults to Review) but trips this test — forcing the
    /// triage knowledge to stay complete and in one place.
    /// </summary>
    [Fact]
    public void EverySkipReason_HasExplicitDisposition()
    {
        foreach (SkipReason reason in Enum.GetValues<SkipReason>())
        {
            Assert.Contains(reason, SkipDispositionClassifier.ExplicitlyClassifiedReasons);
        }
    }

    [Fact]
    public void Classify_Reason_MapsToExpectedTier()
    {
        (SkipDisposition Tier, SkipReason[] Reasons)[] expected =
        [
            (SkipDisposition.ExpectedNonPublic,
            [
                SkipReason.ModuleInternal,
                SkipReason.UnderscorePrefixInternal,
                SkipReason.ParentModuleInternalNoFallback,
            ]),
            (SkipDisposition.ExpectedStructural,
            [
                SkipReason.SynthesizedCodable,
                SkipReason.StaticProtocolMember,
                SkipReason.SwiftUIView,
                SkipReason.Pattern2InternalTypeReach,
                SkipReason.OwnedByAppleSupplement,
                SkipReason.AncestorSkipped,
                SkipReason.ObjCUnavailableApi,
                SkipReason.ObjCAccessibilityConflict,
                SkipReason.ObjCEmptyCategory,
                SkipReason.ObjCDuplicateSelector,
                SkipReason.ObjCMissingNativeSymbol,
                SkipReason.ClangImporterSynthesizedType,
            ]),
            (SkipDisposition.KnownLimitation,
            [
                SkipReason.UnsupportedExistential,
                SkipReason.AnyTypeFallback,
                SkipReason.NetUnavailableType,
                SkipReason.AbsentFrameworkType,
                SkipReason.ConstrainedExtensionWrapper,
                SkipReason.GenericEnumCaseConstructor,
                SkipReason.SuppressedProxyMemberDegraded,
                SkipReason.DuplicateSignature,
                SkipReason.ObjCUnresolvableType,
                SkipReason.ObjCUnsupportedConstruct,
                SkipReason.ObjCDuplicateSignature,
                SkipReason.ObjCVariadicFunction,
            ]),
            (SkipDisposition.Review,
            [
                SkipReason.MissingHandler,
                SkipReason.MissingWrapperSymbol,
                SkipReason.EveryProtocolConformanceSkipped,
                SkipReason.Unknown,
            ]),
        ];

        var rows = expected.SelectMany(entry => entry.Reasons.Select(reason => (Reason: reason, entry.Tier)));
        Assert.All(rows, row =>
        {
            var actual = SkipDispositionClassifier.Classify(row.Reason);
            Assert.True(actual == row.Tier, $"Classify({row.Reason}) returned {actual}, expected {row.Tier}.");
        });
    }

    [Fact]
    public void Classify_UnmappedReasonValue_DefaultsToReview()
    {
        // A value outside the defined enum stands in for a future reason added without a disposition:
        // it must fail loud (Review), never be silently called "expected".
        Assert.Equal(SkipDisposition.Review, SkipDispositionClassifier.Classify((SkipReason)9999));
    }

    [Fact]
    public void Classify_NonEveryProtocolItem_UsesReasonAndIgnoresDetails()
    {
        var item = new SkippedItem
        {
            Kind = BindingItemKind.Method,
            Name = "Foo",
            Reason = SkipReason.ModuleInternal,
            // Details that would map to Review under the EveryProtocol path — must be ignored here.
            Details = "no decision recorded",
        };

        Assert.Equal(SkipDisposition.ExpectedNonPublic, SkipDispositionClassifier.Classify(item));
    }

    [Theory]
    [InlineData("Protocol proxy skipped: EveryProtocol conformance was not emitted (module-internal protocol).", SkipDisposition.ExpectedNonPublic)]
    [InlineData("Protocol proxy skipped: EveryProtocol conformance was not emitted (associated-type or Self-constrained protocol).", SkipDisposition.ExpectedStructural)]
    [InlineData("Protocol proxy skipped: EveryProtocol conformance was not emitted (StaticMethodRequirements).", SkipDisposition.ExpectedStructural)]
    [InlineData("Protocol proxy skipped: EveryProtocol conformance was not emitted (ClassSuperclassRequired).", SkipDisposition.ExpectedStructural)]
    [InlineData("Protocol proxy skipped: EveryProtocol conformance was not emitted (no decision recorded).", SkipDisposition.Review)]
    public void Classify_EveryProtocolItem_RefinesFromDetails(string details, SkipDisposition expected)
    {
        var item = new SkippedItem
        {
            Kind = BindingItemKind.Type,
            Name = "SomeProxy",
            Reason = SkipReason.EveryProtocolConformanceSkipped,
            Details = details,
        };

        Assert.Equal(expected, SkipDispositionClassifier.Classify(item));
    }

    [Fact]
    public void Classify_ItemWithRecoveredBy_IsRecovered_OverridingReason()
    {
        // An AnyTypeFallback skip (normally KnownLimitation) whose typed surface was recovered by CSM
        // concrete-specialization projections must classify as Recovered — the least-actionable tier.
        var item = new SkippedItem
        {
            Kind = BindingItemKind.Property,
            Name = "items",
            ContainingType = "MusicItemCollection",
            Reason = SkipReason.AnyTypeFallback,
            RecoveredBy = new System.Collections.Generic.List<string> { "MusicItemCollection<Song>.Items" },
        };

        Assert.Equal(SkipDisposition.Recovered, SkipDispositionClassifier.Classify(item));
    }

    [Fact]
    public void Classify_ItemWithEmptyRecoveredBy_FallsBackToReason()
    {
        // An empty (or absent) recovery list is NOT a recovery — the row stays a plain skip so the
        // reader-facing invariant holds: "a row that says skipped with no annotation really is unreachable."
        var item = new SkippedItem
        {
            Kind = BindingItemKind.Property,
            Name = "items",
            ContainingType = "MusicItemCollection",
            Reason = SkipReason.AnyTypeFallback,
            RecoveredBy = new System.Collections.Generic.List<string>(),
        };

        Assert.Equal(SkipDisposition.KnownLimitation, SkipDispositionClassifier.Classify(item));
    }

    [Fact]
    public void Classify_EveryProtocolItem_NullDetails_IsReview()
    {
        var item = new SkippedItem
        {
            Kind = BindingItemKind.Type,
            Name = "SomeProxy",
            Reason = SkipReason.EveryProtocolConformanceSkipped,
            Details = null,
        };

        Assert.Equal(SkipDisposition.Review, SkipDispositionClassifier.Classify(item));
    }

    // ── EveryProtocolSkipCause: writer/reader vocabulary ─────────────────────────────────────

    [Fact]
    public void DroppedProtocolCause_UsesPriorityAndRoundTripsToTheExpectedTier()
    {
        (bool Internal, bool HasSelf, int AssociatedTypes, string Cause, SkipDisposition Tier)[] expected =
        [
            (true, true, 1, EveryProtocolSkipCause.ModuleInternal, SkipDisposition.ExpectedNonPublic),
            (true, false, 0, EveryProtocolSkipCause.ModuleInternal, SkipDisposition.ExpectedNonPublic),
            (false, false, 1, EveryProtocolSkipCause.AssociatedTypeOrSelf, SkipDisposition.ExpectedStructural),
            (false, true, 0, EveryProtocolSkipCause.AssociatedTypeOrSelf, SkipDisposition.ExpectedStructural),
            (false, false, 0, EveryProtocolSkipCause.NoDecisionRecorded, SkipDisposition.Review),
        ];
        Assert.All(expected, entry =>
        {
            var cause = EveryProtocolSkipCause.ForDroppedProtocol(Protocol(entry.Internal, entry.HasSelf, entry.AssociatedTypes));
            Assert.Equal(entry.Cause, cause);
            var details = $"Protocol proxy skipped: EveryProtocol conformance was not emitted ({cause}).";
            Assert.Equal(entry.Tier, EveryProtocolSkipCause.ClassifyDisposition(details));
        });
    }

    /// <summary>
    /// The end-to-end contract: the cause string the writer stamps into Details must classify to the
    /// intended tier when read back. Internal → nothing-to-do; a plain public protocol dropped for an
    /// unidentified cause → look at it.
    /// </summary>
    /// <summary>
    /// Every dropped-from-candidacy structural cause (mechanism D) must round-trip through the Details
    /// template to <see cref="SkipDisposition.ExpectedStructural"/> — the whole point of attributing the
    /// drop instead of falling back to "no decision recorded" (Review). A cause that accidentally
    /// contained the "no decision recorded" or "module-internal protocol" substring would misclassify,
    /// so this doubles as a guard on the token vocabulary.
    /// </summary>
    [Fact]
    public void DroppedCandidacyCauses_AllClassifyAsStructural()
    {
        string[] causes =
        [
            EveryProtocolSkipCause.DroppedForeignProtocol,
            EveryProtocolSkipCause.DroppedClassIdentity,
            EveryProtocolSkipCause.DroppedClassSuperclass,
            EveryProtocolSkipCause.DroppedInheritsUnsatisfiable,
            EveryProtocolSkipCause.DroppedInternalTypeReach,
            EveryProtocolSkipCause.DroppedPropertyTypeConflict,
            EveryProtocolSkipCause.DroppedMemberKindConflict,
            EveryProtocolSkipCause.DroppedCandidacyStructural,
        ];
        Assert.All(causes, cause =>
        {
            var details = $"Protocol proxy skipped: EveryProtocol conformance was not emitted ({cause}).";
            Assert.Equal(SkipDisposition.ExpectedStructural, EveryProtocolSkipCause.ClassifyDisposition(details));
        });
    }

    // ── SuppressedParentSkipCause: writer/reader vocabulary ──────────────────────────────────

    /// <summary>
    /// A member accounted for because its declaring type was suppressed inherits the parent's tier:
    /// a never-public parent means nothing public was lost, any other suppressed parent means the
    /// member has no C# type left to live on. Both halves have to survive the Details round-trip, or
    /// the accounting rows land in the wrong bucket and the "lost public surface" figure moves in a
    /// direction the suppression never justified.
    /// </summary>
    [Theory]
    [InlineData(true, SkipDisposition.ExpectedNonPublic)]
    [InlineData(false, SkipDisposition.ExpectedStructural)]
    public void SuppressedParentCause_RoundTripsThroughDetails(bool parentNeverPublic, SkipDisposition expected)
    {
        var details = SuppressedParentSkipCause.Format("Demo.Widget", SkipReason.SwiftUIView, parentNeverPublic);
        Assert.Equal(expected, SuppressedParentSkipCause.ClassifyDisposition(details));
    }

    /// <summary>
    /// The reader is fail-loud: details it cannot recognise mean the tier was never recorded, which is
    /// exactly the "someone needs to look at this" case — silently guessing a benign tier would hide a
    /// broken writer behind a clean report.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("some unrelated explanation")]
    public void SuppressedParentCause_UnrecognizedDetails_ClassifyReview(string? details)
    {
        Assert.Equal(SkipDisposition.Review, SuppressedParentSkipCause.ClassifyDisposition(details));
    }

    /// <summary>
    /// The per-item overload is what the report actually calls; it must consult the recorded cause
    /// rather than the reason-only table, which cannot tell the two tiers apart.
    /// </summary>
    [Fact]
    public void ClassifyItem_ParentTypeSuppressed_PrefersTheRecordedCauseOverTheReasonDefault()
    {
        var item = new SkippedItem
        {
            Kind = BindingItemKind.Method,
            Name = "doWork",
            ContainingType = "Demo.Widget",
            Reason = SkipReason.ParentTypeSuppressed,
            Details = SuppressedParentSkipCause.Format("Demo.Widget", SkipReason.ModuleInternal, parentNeverPublic: true),
        };

        Assert.Equal(SkipDisposition.ExpectedNonPublic, SkipDispositionClassifier.Classify(item));
        Assert.Equal(SkipDisposition.ExpectedStructural, SkipDispositionClassifier.Classify(item.Reason));
    }

    private static ProtocolDecl Protocol(bool isModuleInternal, bool hasSelf, int associatedTypes)
    {
        var associated = new System.Collections.Generic.List<AssociatedTypeDecl>();
        for (int i = 0; i < associatedTypes; i++)
            associated.Add(new AssociatedTypeDecl { Name = $"T{i}" });

        return new ProtocolDecl
        {
            Name = "P",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Demo.P"),
            MangledName = "$s4Demo1PP",
            Properties = new System.Collections.Generic.List<PropertyDecl>(),
            Methods = new System.Collections.Generic.List<MethodDecl>(),
            Types = new System.Collections.Generic.List<TypeDecl>(),
            Operators = new System.Collections.Generic.List<OperatorDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsModuleInternal = isModuleInternal,
            HasSelfRequirement = hasSelf,
            AssociatedTypes = associated,
        };
    }
}
