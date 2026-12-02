// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace BindingsGeneration;

/// <summary>What the plan set says about one ledger transition.</summary>
public enum SwiftPlanStatus
{
    /// <summary>It has a plan; <see cref="SwiftPlanCoverageEntry.Symbol"/> names its bridge.</summary>
    Planned,

    /// <summary>It needs a bridge and the planner refused it; the refusals say why.</summary>
    Refused,

    /// <summary>It needs no bridge; the reason says why.</summary>
    NotBridged,
}

/// <summary>
/// One ledger transition's planning: its plan's bridge, or the refusals, or why it needs no bridge.
/// Keyed like the ledger entry it covers.
/// </summary>
public sealed record SwiftPlanCoverageEntry(
    SwiftTransitionKind Transition,
    string Member,
    string EntryPoint,
    SwiftPlanStatus Status)
{
    /// <summary>For a callback address: the callback whose plan it uses.</summary>
    public string? Target { get; init; }

    public string? FactsId { get; init; }

    /// <summary>The bridge symbol, when planned.</summary>
    public string? Symbol { get; init; }

    /// <summary>The plan hash, when planned.</summary>
    public string? Hash { get; init; }

    /// <summary>The conventions the plan was made under, from the facts, when planned.</summary>
    public SwiftPlanSemantics? Semantics { get; init; }

    /// <summary>Why it needs no bridge.</summary>
    public string? Reason { get; init; }

    public ImmutableArray<SwiftPlanRefusal> Refusals { get; init; } = ImmutableArray<SwiftPlanRefusal>.Empty;

    /// <summary>When planned, the callee's predicted physical signature (normalized IR), which the evidence is judged against.</summary>
    public string? Callee { get; init; }

    /// <summary>
    /// True only when the plan's target is shown, by swiftc evidence, to take exactly the predicted
    /// signature on every triple, and every argument it passes is read or shown benign. False by
    /// default: a plan nothing has checked against swiftc is never executed.
    /// </summary>
    public bool Executable { get; init; }

    /// <summary>When planned, why it is or is not executable.</summary>
    public string? Evidence { get; init; }

    /// <summary>When planned, what the managed caller of the twin must preserve around the call.</summary>
    public ImmutableArray<SwiftMarshallingObligation>? Obligations { get; init; }

    /// <summary>
    /// For an executable forward import: true when the emitted C# calls its bridge through a twin, false
    /// when it kept its Swift-convention import (<see cref="BridgeRefusal"/> says why). Null otherwise.
    /// </summary>
    public bool? Bridged { get; init; }

    /// <summary>When bridged, the twin's IL member: the C-convention import of the bridge.</summary>
    public string? Twin { get; init; }

    /// <summary>When an executable plan kept its direct import, why it could not be bridged.</summary>
    public string? BridgeRefusal { get; init; }

    /// <summary>
    /// For a forward plan, why a client of its module's public interface cannot name the target
    /// (<see cref="SwiftCallTarget.NotPublic"/>); null when it can. A consumer's receipt, read from
    /// such clients, never shows the target, so a judgement on one refuses the plan
    /// (<see cref="SwiftPlanRefusalKind.NotPublicFromInterface"/>) rather than leave it unproven.
    /// </summary>
    public string? NotPublic { get; init; }

    /// <summary>True when a judgement, not the planner, refused the plan: it is planned again before any other judgement.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsRefusedByJudgement =>
        Status == SwiftPlanStatus.Refused && Symbol is not null
        && Refusals.Length == 1 && Refusals[0].Kind == SwiftPlanRefusalKind.NotPublicFromInterface;

    /// <summary>This entry before any judgement: a plan a judgement refused is planned again, with no evidence.</summary>
    public SwiftPlanCoverageEntry Unjudged() => IsRefusedByJudgement
        ? this with { Status = SwiftPlanStatus.Planned, Refusals = ImmutableArray<SwiftPlanRefusal>.Empty, Executable = false, Evidence = SwiftCallPlanSet.NoEvidenceReason }
        : this;
}

/// <summary>Why a module's bridge routing was withdrawn after it was decided.</summary>
public enum SwiftBridgeWithdrawalCause
{
    /// <summary>
    /// The wrapper could not be relinked with its bridges (the relink failed or produced another
    /// wrapper than the first compile's build settings, or the receipt held no evidence to verify it
    /// against), and the wrapper the receipt describes was put back. The restored imports are
    /// generation's own, guarded by their shapes.
    /// </summary>
    RelinkFailed,

    /// <summary>
    /// The relinked wrapper is not the one the receipt describes: two compiles of the same sources
    /// lowered differently, so the receipt no longer establishes the ABI the module's direct imports
    /// were judged against. A package and its consumers refuse such a binding.
    /// </summary>
    ReceiptMismatch,

    /// <summary>The routing could not be written over the C# it was planned over: a generator defect.</summary>
    RoutingDefect,
}

/// <summary>One transition a withdrawal moved back from its bridge onto its direct import.</summary>
/// <param name="Member">The import's IL member, as the coverage names it.</param>
/// <param name="EntryPoint">Its Swift entry point.</param>
/// <param name="Symbol">The bridge it no longer calls.</param>
/// <param name="Shapes">The register-convention shapes of the restored import, by name (<see cref="SwiftTransitionEngines.ShapeNames"/>).</param>
/// <param name="RefusesOn">The engines whose guard refuses those shapes (<see cref="SwiftTransitionEngines.Refusing"/>): where the member throws before Swift runs.</param>
public sealed record SwiftBridgeWithdrawnTransition(
    string Member,
    string EntryPoint,
    string Symbol,
    ImmutableArray<string> Shapes,
    ImmutableArray<string> RefusesOn);

/// <summary>
/// The disposition of a bridge routing that was decided and then withdrawn: why, the wrapper the
/// bridges would have been linked into, and every transition that went back to its direct import.
/// Recorded on the plan set the module ships, so a package and its consumers can tell a withdrawal
/// from a transition nothing routed. It explains a routing gap; it exempts nothing from any check.
/// </summary>
public sealed record SwiftBridgeWithdrawal(
    SwiftBridgeWithdrawalCause Cause,
    string Reason,
    string Library,
    ImmutableArray<SwiftBridgeWithdrawnTransition> Transitions);

/// <summary>
/// The plans of one module: one coverage entry per ledger transition, and the distinct plans they
/// use. Every transition that needs a bridge is planned or refused with a reason; identical plans
/// share one entry, named by their hash.
/// </summary>
/// <remarks>
/// <para>
/// A forward P/Invoke or <c>calli</c> whose managed signature carries only primitives (design
/// invariant I1) is placed identically by every runtime and needs no bridge; so does a C-convention
/// import, whose Swift register types are normalized away rather than bridged. Every other forward
/// transition and every Swift-convention callback is planned. A callback address uses its callback's
/// plan.
/// </para>
/// <para>
/// The plan set is deterministic: the coverage follows the ledger's order and the plans are sorted
/// by symbol, so two runs over the same input write the same bytes. Writing it changes nothing that
/// is emitted.
/// </para>
/// </remarks>
public sealed class SwiftCallPlanSet
{
    public const string PrimitiveOnlyReason = "primitive-only: every runtime places it identically (I1)";

    public const string CdeclSpecialReason = "a C-convention import that names a Swift register type: normalized, not bridged";

    /// <summary>Why a plan is not executable before any evidence is joined.</summary>
    public const string NoEvidenceReason = "no swiftc lowering evidence was joined";

    public required string Module { get; init; }

    /// <summary>The artifact scope and basis the coverage was judged under; null until evidence is joined.</summary>
    public SwiftPlanEvidenceScope? EvidenceScope { get; init; }

    public required ImmutableArray<SwiftPlanCoverageEntry> Coverage { get; init; }

    /// <summary>The distinct plans, by symbol.</summary>
    public required ImmutableArray<SwiftCallPlan> Plans { get; init; }

    /// <summary>When the wrapper compile withdrew the routing it decided, what it withdrew and why; null otherwise.</summary>
    public SwiftBridgeWithdrawal? BridgeWithdrawal { get; init; }

    public int Count(SwiftPlanStatus status) => Coverage.Count(e => e.Status == status);

    /// <summary>Plans every transition of <paramref name="ledger"/> with <paramref name="planner"/>.</summary>
    public static SwiftCallPlanSet Build(SwiftTransitionLedger ledger, SwiftCallPlanner planner)
    {
        var facts = ledger.Facts.ToDictionary(f => f.Id, StringComparer.Ordinal);
        SwiftCallFacts? FactsOf(SwiftTransitionLedgerEntry e) => e.FactsId is { } id && facts.TryGetValue(id, out var f) ? f : null;

        var outcomes = new List<(SwiftTransitionLedgerEntry Entry, SwiftPlanOutcome? Outcome, string? Reason)>();
        foreach (var entry in ledger.Entries)
        {
            switch (entry.Transition)
            {
                case SwiftTransitionKind.CdeclSpecialPInvoke:
                    outcomes.Add((entry, null, CdeclSpecialReason));
                    break;
                case SwiftTransitionKind.ForwardPInvoke or SwiftTransitionKind.ForwardCalli when entry.Carriers == SwiftTransitionCarriers.Primitive:
                    outcomes.Add((entry, null, PrimitiveOnlyReason));
                    break;
                case SwiftTransitionKind.CallbackAddress:
                    outcomes.Add((entry, null, null));
                    break;
                default:
                    var entryFacts = FactsOf(entry);
                    outcomes.Add((entry, Plan(entry, entryFacts, planner) with { NotPublic = entryFacts?.Target.NotPublic }, null));
                    break;
            }
        }
        return Assemble(ledger.Module, outcomes);
    }

    /// <summary>Plans one transition the ledger lists.</summary>
    public static SwiftPlanOutcome Plan(SwiftTransitionLedgerEntry entry, SwiftCallFacts? facts, SwiftCallPlanner planner)
    {
        if (entry.Signature is not { } signature)
            return SwiftPlanOutcome.Refused(new SwiftPlanRefusal(SwiftPlanRefusalKind.Facts, "the transition's managed signature was not read"));
        // Refused for missing facts, a transition is still checked for an automatically laid out
        // carrier, which no facts could make right.
        if (facts is null)
        {
            var why = entry.Candidates is { } candidates
                ? $"{candidates.Length} closures of different Swift types share its pointer type"
                : entry.Reasons.IsDefaultOrEmpty ? "the transition has no facts" : string.Join("; ", entry.Reasons);
            return planner.WithAutoLayout(SwiftPlanOutcome.Refused(new SwiftPlanRefusal(SwiftPlanRefusalKind.Facts, why)), signature);
        }
        // The ledger's reasons cover more than the facts' own unknowns (two producers disagreeing).
        if (entry.Status != SwiftTransitionLedgerStatus.Complete)
            return planner.WithAutoLayout(SwiftPlanOutcome.Refused(new SwiftPlanRefusal(SwiftPlanRefusalKind.Facts, string.Join("; ", entry.Reasons))), signature);
        return entry.Transition switch
        {
            SwiftTransitionKind.ForwardPInvoke => planner.PlanForward(facts, signature, entry.EntryPoint),
            SwiftTransitionKind.ForwardCalli => planner.PlanForward(facts, signature, null),
            SwiftTransitionKind.ReverseCallback => planner.PlanReverse(facts, signature),
            _ => planner.WithAutoLayout(SwiftPlanOutcome.Refused(new SwiftPlanRefusal(SwiftPlanRefusalKind.Facts, $"a {entry.Transition} is not planned on its own")), signature),
        };
    }

    private static SwiftPlanCoverageEntry Covered(SwiftTransitionLedgerEntry entry, SwiftPlanStatus status) =>
        new(entry.Transition, entry.Member, entry.EntryPoint, status) { Target = entry.Target, FactsId = entry.FactsId };

    internal static SwiftCallPlanSet Assemble(
        string module, List<(SwiftTransitionLedgerEntry Entry, SwiftPlanOutcome? Outcome, string? Reason)> outcomes)
    {
        // A bridge is named by a prefix of its hash: two different plans whose prefixes collide
        // cannot both be emitted under one name, so every transition using either is refused.
        var collisions = outcomes.Where(o => o.Outcome?.Plan is not null)
            .Select(o => o.Outcome!.Plan!)
            .GroupBy(p => p.Symbol, StringComparer.Ordinal)
            .Where(g => g.Select(p => p.Hash).Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);

        var plans = new SortedDictionary<string, SwiftCallPlan>(StringComparer.Ordinal);
        var coverage = new List<SwiftPlanCoverageEntry>();
        var byCallback = new Dictionary<string, SwiftPlanCoverageEntry>(StringComparer.Ordinal);
        foreach (var (entry, outcome, reason) in outcomes)
        {
            if (outcome is null)
                continue;
            SwiftPlanCoverageEntry covered;
            if (outcome.Plan is { } plan && collisions.Contains(plan.Symbol))
            {
                covered = Covered(entry, SwiftPlanStatus.Refused) with
                {
                    Refusals = [new SwiftPlanRefusal(SwiftPlanRefusalKind.HashCollision, $"two different plans share the bridge name {plan.Symbol}")],
                };
            }
            else if (outcome.Plan is { } planned)
            {
                plans.TryAdd(planned.Symbol, planned);
                covered = Covered(entry, SwiftPlanStatus.Planned) with
                {
                    Symbol = planned.Symbol, Hash = planned.Hash, Semantics = outcome.Semantics,
                    Callee = outcome.Callee, Evidence = NoEvidenceReason, Obligations = outcome.Obligations,
                    NotPublic = planned.Body.Kind == SwiftPlanKind.Forward ? outcome.NotPublic : null,
                };
            }
            else
            {
                covered = Covered(entry, SwiftPlanStatus.Refused) with { Refusals = outcome.Refusals };
            }
            if (entry.Transition == SwiftTransitionKind.ReverseCallback)
                byCallback.TryAdd(entry.Member, covered);
            coverage.Add(covered);
        }

        foreach (var (entry, outcome, reason) in outcomes)
        {
            if (outcome is not null)
                continue;
            if (reason is not null)
            {
                coverage.Add(Covered(entry, SwiftPlanStatus.NotBridged) with { Reason = reason });
                continue;
            }
            // A callback address uses its callback's plan.
            if (entry.Target is { } target && byCallback.TryGetValue(target, out var callback))
            {
                coverage.Add(Covered(entry, callback.Status) with
                {
                    Symbol = callback.Symbol, Hash = callback.Hash, Semantics = callback.Semantics, Refusals = callback.Refusals,
                    Callee = callback.Callee, Evidence = callback.Evidence, Obligations = callback.Obligations,
                });
            }
            else
            {
                coverage.Add(Covered(entry, SwiftPlanStatus.Refused) with
                {
                    Refusals = [new SwiftPlanRefusal(SwiftPlanRefusalKind.Facts, $"no callback '{entry.Target}' is listed for this address")],
                });
            }
        }

        return new SwiftCallPlanSet
        {
            Module = module,
            Coverage = coverage
                .OrderBy(e => e.Transition)
                .ThenBy(e => e.Member, StringComparer.Ordinal)
                .ThenBy(e => e.EntryPoint, StringComparer.Ordinal)
                .ThenBy(e => e.Target, StringComparer.Ordinal)
                .ToImmutableArray(),
            Plans = plans.Values.ToImmutableArray(),
        };
    }

    /// <summary>
    /// This plan set judged by <paramref name="judgement"/>: each planned entry's executable flag and
    /// why, and the scope and basis it was judged under. Only a judgement of this set's own module
    /// applies: another artifact's receipts say nothing about these plans.
    /// </summary>
    public SwiftCallPlanSet WithEvidence(SwiftLoweringJudgement judgement)
    {
        if (judgement.Scope.Artifact != Module)
            throw new ArgumentException($"a judgement of {judgement.Scope.Artifact} cannot judge the plans of {Module}", nameof(judgement));
        return new()
        {
            Module = Module,
            EvidenceScope = judgement.Record,
            Coverage = judgement.Join(Coverage, Plans),
            Plans = Plans,
        };
    }

    /// <summary>
    /// This plan set as generation records it with no evidence joined: no evidence scope, no entry
    /// executable, no route. Judging the result (<see cref="WithEvidence"/>) gives what generation
    /// would have recorded under that judgement.
    /// </summary>
    public SwiftCallPlanSet WithoutEvidence() => new()
    {
        Module = Module,
        EvidenceScope = null,
        Coverage = Coverage.Select(e => e.Unjudged()).Select(e => e with
        {
            Executable = false,
            Evidence = e.Status == SwiftPlanStatus.Planned ? NoEvidenceReason : null,
            Bridged = null,
            Twin = null,
            BridgeRefusal = null,
        }).ToImmutableArray(),
        Plans = Plans,
    };

    // ---- the sidecar ----

    /// <summary>Reads a plan sidecar back; every plan's hash is checked against its body.</summary>
    public static SwiftCallPlanDocument Read(string path)
    {
        var document = JsonSerializer.Deserialize(File.ReadAllText(path), SwiftCallPlanJsonContext.Default.SwiftCallPlanDocument)
            ?? throw new InvalidDataException($"{path} holds no plan set");
        if (document.PlanVersion != SwiftCallPlan.Version)
            throw new InvalidDataException($"{path} has plan version {document.PlanVersion}; this generator reads {SwiftCallPlan.Version}");
        foreach (var plan in document.Plans)
        {
            var again = SwiftCallPlan.Of(plan.Body);
            if (again.Hash != plan.Hash || again.Symbol != plan.Symbol)
                throw new InvalidDataException($"{path}: the plan {plan.Symbol} does not hash to its name ({again.Symbol}); the sidecar was edited or is of another schema");
        }
        return document;
    }

    /// <summary>A read plan sidecar as a plan set.</summary>
    public static SwiftCallPlanSet From(SwiftCallPlanDocument document) => new()
    {
        Module = document.Module,
        EvidenceScope = document.EvidenceScope,
        Coverage = document.Coverage,
        Plans = document.Plans,
        BridgeWithdrawal = document.BridgeWithdrawal,
    };

    public static string FileName(string @namespace) => $"{@namespace}.swift-call-plans.json";

    public SwiftCallPlanDocument ToDocument() => new()
    {
        PlanVersion = SwiftCallPlan.Version,
        FactsVersion = SwiftCallFacts.CurrentVersion,
        Module = Module,
        EvidenceScope = EvidenceScope,
        Totals = new SwiftCallPlanTotals
        {
            Transitions = Coverage.Length,
            Planned = Count(SwiftPlanStatus.Planned),
            Refused = Count(SwiftPlanStatus.Refused),
            NotBridged = Count(SwiftPlanStatus.NotBridged),
            Plans = Plans.Length,
            Executable = Coverage.Count(e => e.Executable),
            Bridged = Coverage.Count(e => e.Bridged == true),
            ByTransition = Coverage.GroupBy(e => $"{e.Transition}/{e.Status}")
                .ToImmutableSortedDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
            ByPlanKind = Plans.GroupBy(p => p.Body.Kind.ToString())
                .ToImmutableSortedDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
            ByRefusal = Coverage.SelectMany(e => e.Refusals.Select(r => r.Kind).Distinct())
                .GroupBy(k => k.ToString())
                .ToImmutableSortedDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
        },
        Coverage = Coverage,
        Plans = Plans,
        BridgeWithdrawal = BridgeWithdrawal,
    };

    public string ToJson() =>
        JsonSerializer.Serialize(ToDocument(), SwiftCallPlanJsonContext.Default.SwiftCallPlanDocument) + "\n";

    /// <summary>
    /// Writes the plan set next to the module's C#. A diagnostic artifact, like the ledger: a failure
    /// to write it is logged and never fails generation.
    /// </summary>
    public void Write(string outputDirectory, string @namespace, ILogger logger)
    {
        try
        {
            File.WriteAllText(Path.Combine(outputDirectory, FileName(@namespace)), ToJson());
            var refused = Count(SwiftPlanStatus.Refused);
            if (refused > 0)
                logger.LogInformation(
                    "Swift call plans for {Module}: {Refused} of {Total} transitions refused a bridge plan",
                    Module, refused, Coverage.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
        {
            logger.LogWarning("Could not write the Swift call plans for {Module}: {Message}", Module, ex.Message);
        }
    }
}

/// <summary>The serialized form of <see cref="SwiftCallPlanSet"/>.</summary>
public sealed record SwiftCallPlanDocument
{
    public required int PlanVersion { get; init; }
    public required int FactsVersion { get; init; }
    public required string Module { get; init; }

    /// <summary>The artifact scope and basis the coverage was judged under; absent when no evidence was joined.</summary>
    public SwiftPlanEvidenceScope? EvidenceScope { get; init; }

    public required SwiftCallPlanTotals Totals { get; init; }
    public required ImmutableArray<SwiftPlanCoverageEntry> Coverage { get; init; }
    public required ImmutableArray<SwiftCallPlan> Plans { get; init; }

    /// <summary>The withdrawal of a routing the wrapper compile decided; absent when none was withdrawn.</summary>
    public SwiftBridgeWithdrawal? BridgeWithdrawal { get; init; }
}

/// <summary>The plan set's counts.</summary>
public sealed record SwiftCallPlanTotals
{
    public required int Transitions { get; init; }
    public required int Planned { get; init; }
    public required int Refused { get; init; }
    public required int NotBridged { get; init; }

    /// <summary>Distinct plans: one per bridge.</summary>
    public required int Plans { get; init; }

    /// <summary>Planned entries whose evidence makes them executable.</summary>
    public int Executable { get; init; }

    /// <summary>Executable entries the emitted C# calls through their bridge.</summary>
    public int Bridged { get; init; }

    /// <summary>Coverage entries per transition kind and status (<c>ForwardPInvoke/Planned</c>).</summary>
    public required ImmutableSortedDictionary<string, int> ByTransition { get; init; }

    public required ImmutableSortedDictionary<string, int> ByPlanKind { get; init; }

    /// <summary>Refused entries per refusal kind (an entry counts once per kind).</summary>
    public required ImmutableSortedDictionary<string, int> ByRefusal { get; init; }
}

/// <summary>Source-generated, trim-safe serialization of the plan set.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(SwiftCallPlanDocument))]
internal partial class SwiftCallPlanJsonContext : JsonSerializerContext
{
}

/// <summary>The canonical form a plan's hash is computed over: compact, in declaration order, enums by name.</summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(SwiftCallPlanBody))]
internal partial class SwiftCallPlanCanonicalJsonContext : JsonSerializerContext
{
}
