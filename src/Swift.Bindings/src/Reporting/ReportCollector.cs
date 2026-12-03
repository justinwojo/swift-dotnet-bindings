// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// In-process collector for binding generation report data.
/// </summary>
/// <remarks>
/// <para>
/// A report "session" is scoped to the current async control flow (<see cref="AsyncLocal{T}"/>).
/// <see cref="Start"/> installs a fresh <see cref="ReportSession"/> that owns ALL report state —
/// the <see cref="BindingReport"/>, every dedup collection, and the lock — and <see cref="Reset"/>
/// clears it. Previously only an <c>AsyncLocal&lt;bool&gt;</c> "is active" flag flowed with the
/// async context while the report and its collections were process-global static fields, so two
/// concurrent emission runs (or two parallel unit tests) each saw <c>IsActive == true</c> yet shared
/// one report — and either run's <c>Start()</c> silently wiped the other's data. Moving the whole
/// session onto the AsyncLocal gives each control flow its own isolated report, and a sequential run
/// in the same flow is cleanly superseded by the next <see cref="Start"/>. The static surface is a
/// deliberate facade over that flow-scoped state so ambient call sites that carry no emission context
/// (e.g. the class-ancestor skip walk reaching <see cref="IsTypeSkipped(string)"/>) keep working
/// without threading a context through every site.
/// </para>
/// <para>
/// Member dedup is keyed on <see cref="MemberDiagnosticIdentity"/>, which is
/// overload-stable: two distinct overloads (e.g. <c>foo(_:Int)</c> vs
/// <c>foo(_:String)</c>) skipped for different reasons each record their own
/// <see cref="SkippedItem"/> entry. Legacy callers that pass only
/// <c>(kind, name, containingDecl)</c> still produce a valid identity, but
/// without parameter labels/types — overloads collapse on those paths until
/// the call site is migrated to a decl-aware overload.
/// </para>
/// </remarks>
public static class ReportCollector
{
    /// <summary>
    /// The report state for the current async control flow. Null when no session is active.
    /// </summary>
    private static readonly AsyncLocal<ReportSession?> Session = new();

    private static ReportSession? Current => Session.Value;

    /// <summary>
    /// All per-session report state. Owned by a single async control flow at a time so nothing
    /// bleeds across concurrent or sequential emission runs.
    /// </summary>
    private sealed class ReportSession
    {
        internal readonly object Sync = new();
        internal readonly BindingReport Report;

        /// <summary>
        /// The module the totals were computed from, kept so the post-emission reconciliation can
        /// walk the same declarations again and account for members that whole-type suppression
        /// meant were never enumerated. Read only after emission finishes, so it cannot influence
        /// what is emitted.
        /// </summary>
        internal readonly ModuleDecl Module;

        internal readonly HashSet<string> EmittedTypeKeys = new(StringComparer.Ordinal);
        internal readonly HashSet<string> SkippedTypeKeys = new(StringComparer.Ordinal);

        /// <summary>
        /// Why each skipped type was skipped, keyed the same way as <see cref="SkippedTypeKeys"/>.
        /// The reconciliation needs the parent's reason to decide whether its unenumerated members
        /// were ever public surface, and recovering that by scanning the flat skip list would be a
        /// name match rather than the recorded fact.
        /// </summary>
        internal readonly Dictionary<string, SkipReason> SkippedTypeReasons = new(StringComparer.Ordinal);
        internal readonly HashSet<MemberDiagnosticIdentity> EmittedMemberIdentities = new();
        internal readonly HashSet<MemberDiagnosticIdentity> SkippedMemberIdentities = new();
        internal readonly HashSet<MemberDiagnosticIdentity> SynthesizedMemberIdentities = new();

        /// <summary>
        /// The DeclIds of the rows published for declarations dropped at ingestion (SWIFTBIND145).
        /// Such a declaration never reached emission, so a same-named sibling's recovery cannot speak
        /// for it: the name-keyed recovery join skips these rows.
        /// </summary>
        internal readonly HashSet<string> IngestDroppedDeclIds = new(StringComparer.Ordinal);

        /// <summary>
        /// Members with no parsed declaration (those a module adds to another module's type, or to
        /// its own Objective-C class) that this session accounts for. The totals walk parsed
        /// declarations only, so these are added to <see cref="BindingReport.TotalMembers"/> at
        /// completion, once each, however many emitted or skipped facts name them.
        /// </summary>
        internal readonly HashSet<MemberDiagnosticIdentity> UndeclaredMemberIdentities = new();

        // Finding 53: ambient accumulators for the two previously-silent degradation mechanisms.
        // They live on the session (not on ModuleEmissionContext like SWIFTBIND023) because their
        // emission sites — the `// Unsupported:` comment chokepoint and the scattered closure
        // `?? "object"` fallbacks — have no ModuleEmissionContext in scope, but the flow-scoped
        // ReportCollector session is the ambient sink they all reach without threading. Dedup keeps
        // the loud diagnostic to one warning per distinct drop / degraded type.
        internal readonly HashSet<string> UnsupportedCommentDropEntries = new(StringComparer.Ordinal);
        internal readonly HashSet<string> ObjectDegradationEntries = new(StringComparer.Ordinal);

        // Canonical DeclId per comment-drop description, when the emitting site had a declaration
        // in scope. Keyed by the same description that drives the dedup set above, so the two
        // stay in lockstep; first writer wins, which is deterministic because the description is
        // itself derived from the decl.
        internal readonly Dictionary<string, string> UnsupportedCommentDropDeclIds = new(StringComparer.Ordinal);

        // F10 Stage 20: Apple-framework reference types bridged to their ObjC class purely by the
        // naming-convention heuristic (no database record) — see MarshallingHelpers.IsObjCPrefixBridgeCandidate.
        // Unlike the two degradation sets above, this is a SUCCESSFUL bridge, so it is recorded for
        // observability only (binding-report.json) and never surfaced as a loud warning.
        internal readonly HashSet<string> ObjCPrefixBridgeEntries = new(StringComparer.Ordinal);

        // CSM "recovered" facts: a skipped open-generic member (keyed by its containing-type + name, the
        // same identity the skip row carries) whose consumer surface a closed CSM projection actually
        // emitted. Accumulated during emission — the property skip is recorded in-body while the CSM
        // projection is a post-body hook — then joined onto the matching SkippedItem in Complete(). This
        // is an emission fact (a projection was emitted), not a name-pattern guess, so a skip row without
        // a RecoveredBy annotation genuinely is unreachable.
        internal readonly Dictionary<(string? ContainingType, string Name), List<string>> RecoveredMembers = new();

        // Recovered facts keyed by the canonical DeclId of the skipped declaration itself, for a recovery
        // that names exactly one declaration (a gate-reduced overload recovers the one member it was
        // trimmed from, never a same-named sibling). Joined onto the skip row whose own DeclId matches,
        // so two overloads that share (ContainingType, Name) are told apart.
        internal readonly Dictionary<string, List<string>> RecoveredMembersByDeclId = new(StringComparer.Ordinal);

        /// <summary>
        /// Dedup key set for degradation rows — members that WERE emitted but whose surface is
        /// limited in a way worth counting (see <see cref="RecordMemberDegraded"/>). Deliberately
        /// separate from <see cref="EmittedMemberIdentities"/> / <see cref="SkippedMemberIdentities"/>:
        /// a degraded member is emitted, so it must stay in the emitted set, and the emitted/skipped
        /// sets are mutually exclusive by design. Keyed by reason as well as identity so one member
        /// hitting two distinct degradations records both, and hitting the same one twice records once.
        /// </summary>
        internal readonly HashSet<(MemberDiagnosticIdentity Identity, SkipReason Reason)> DegradedMemberEntries = new();

        /// <summary>
        /// Module-qualified names of types that appear in the signature of at least one
        /// closure-tombstoned member. Accumulated at the tombstone sites because that is the only
        /// place the member's parameter/return specs are in scope; consumed at completion to compute
        /// <see cref="BindingReport.ClosureOrphanShellTypeCount"/>.
        /// </summary>
        internal readonly HashSet<string> ClosureTombstoneReferencedTypeKeys = new(StringComparer.Ordinal);

        /// <summary>
        /// (containing type, kind, name) of every closure-parameter tombstone, recorded by
        /// <see cref="RecordClosureParamTombstone"/>. A tombstone is reported as a skip, so it is not
        /// in the emitted set; the orphan-shell computation still excludes it by this grain.
        /// </summary>
        internal readonly HashSet<(string ContainingType, BindingItemKind Kind, string Name)> ClosureTombstonedMembers = new();

        /// <summary>
        /// Members that had a safety marker written onto them, keyed so the row can be WITHDRAWN
        /// again. Withdrawal is not hypothetical: a member whose produce path throws has its
        /// already-written <c>[Obsolete]</c> line stripped and replaced by the error-level marker,
        /// so a row recorded at marker-emission time would otherwise claim a marker that is not in
        /// the emitted C#. A dictionary rather than a list because that removal must be exact.
        ///
        /// <para>Keyed by (DeclId, emitted C# name, diagnostic id): the DeclId separates overloads,
        /// the emitted name separates a primary method from the Task-returning overload generated
        /// from it — both carry the marker and a consumer meets them as two members.</para>
        /// </summary>
        internal readonly Dictionary<(string DeclId, string EmittedName, string DiagnosticId), SafetyMarkedRecord>
            SafetyMarkedMembers = new();

        /// <summary>
        /// Dedup key set for dropped-conformance rows, keyed by (conforming type, protocol). The
        /// same conformance is evaluated from several emission paths (the direct-interface loop, the
        /// closed-PAT projection loop, the cross-module interface gate), so without this the identical
        /// drop would be reported once per path.
        /// </summary>
        internal readonly HashSet<(string TypeKey, string Protocol)> DroppedConformanceEntries = new();

        /// <summary>
        /// Module-qualified names of protocols already reported as having no reverse-dispatchable
        /// requirement. The verdict is reached once per protocol at interface-emission time, but the
        /// same protocol is emitted again for each fallback pass, so the row is deduped here.
        /// </summary>
        internal readonly HashSet<string> ReverseDispatchUnavailableProtocols = new(StringComparer.Ordinal);

        internal ReportSession(BindingReport report, ModuleDecl module)
        {
            Report = report;
            Module = module;
        }
    }

    /// <summary>
    /// A recorded safety marker plus the identity it was recorded under. The identity is kept
    /// because prominence ranking asks a question the public row cannot answer — "does this type
    /// expose another, unmarked member of the same name" — and that comparison has to be made
    /// against the Swift declaration identities the emitted-member set is keyed by, not against
    /// projected C# names.
    /// </summary>
    private sealed record SafetyMarkedRecord(MemberDiagnosticIdentity Identity, DegradedMemberItem Item);

    public static bool IsActive => Current != null;

    /// <summary>
    /// Query whether a type is known to be skipped. Populated by <see cref="RecordTypeSkipped"/>
    /// and by a pre-emission pass that runs the skip predicates upfront so member gates
    /// can prune signatures referencing types that will never be declared. The key is the
    /// module-qualified name (e.g., "MusicKit.MusicRelationshipProperty"). Returns false
    /// when no session is active.
    /// </summary>
    public static bool IsTypeSkipped(string moduleQualifiedTypeName)
    {
        var session = Current;
        if (session == null)
            return false;
        lock (session.Sync)
            return session.SkippedTypeKeys.Contains(moduleQualifiedTypeName);
    }

    /// <summary>
    /// Same as <see cref="IsTypeSkipped(string)"/> but convenient at the <see cref="SwiftTypeName"/>
    /// level. Uses <see cref="SwiftTypeName.ModuleQualifiedName"/> as the key.
    /// </summary>
    public static bool IsTypeSkipped(SwiftTypeName typeName) =>
        IsTypeSkipped(typeName.ModuleQualifiedName);

    public static void Start(ModuleDecl moduleDecl)
    {
        ArgumentNullException.ThrowIfNull(moduleDecl);

        var report = new BindingReport
        {
            ModuleName = moduleDecl.Name,
        };
        (report.TotalTypes, report.TotalMembers) = CalculateTotals(moduleDecl);

        // Installing a fresh session supersedes any prior one on this flow without touching
        // another flow's session — the old cross-run wipe is gone.
        var session = new ReportSession(report, moduleDecl);
        Session.Value = session;

        ProjectIngestDroppedDeclarations(session, moduleDecl);
        ProjectClangImporterSynthesizedTypes(session, moduleDecl);
    }

    /// <summary>
    /// Publishes the types the parser skipped because the Swift compiler synthesizes them in each
    /// client from a C declaration (parked on <see cref="ModuleDecl.ClangImporterSynthesizedTypes"/>)
    /// as skip rows, and counts each in the type total: a Swift client sees the type, so the binding
    /// reports it rather than leaving it out of the denominator. The type key is recorded as skipped
    /// so a signature that names it is pruned like one naming any other skipped type.
    /// </summary>
    private static void ProjectClangImporterSynthesizedTypes(ReportSession session, ModuleDecl moduleDecl)
    {
        var report = session.Report;
        lock (session.Sync)
        {
            foreach (var synthesized in moduleDecl.ClangImporterSynthesizedTypes)
            {
                var containing = synthesized.ContainingTypeQualifiedName;
                var key = containing is null ? $"{moduleDecl.Name}.{synthesized.Name}" : $"{containing}.{synthesized.Name}";
                // A Swift declaration of the same name that the parser kept owns the name: it is
                // counted and reported as itself, and marking its key skipped would prune it.
                if (FindType(moduleDecl.Types, key) is not null || !session.SkippedTypeKeys.Add(key))
                    continue;
                report.TotalTypes++;
                // The identity a parsed type of the same name would carry (DeclIdFactory.ForType), so
                // a consumer keyed on type identity finds this row where it would find the type.
                var firstDot = containing?.IndexOf('.') ?? -1;
                var (module, declPath) = containing is null ? (moduleDecl.Name, string.Empty)
                    : firstDot < 0 ? (containing, string.Empty)
                    : (containing[..firstDot], containing[(firstDot + 1)..]);
                report.SkippedItems.Add(new SkippedItem
                {
                    Kind = BindingItemKind.Type,
                    Name = synthesized.Name,
                    ContainingType = containing,
                    Reason = SkipReason.ClangImporterSynthesizedType,
                    Details = synthesized.Details,
                    RecommendedWorkaround = WorkaroundRecommendations.GetRecommendation(SkipReason.ClangImporterSynthesizedType),
                    DeclId = DeclId.Create(module, declPath, BindingItemKind.Type, synthesized.Name).Canonical,
                });
            }
        }
    }

    /// <summary>
    /// Publishes the declarations the parser dropped because binding them threw (SWIFTBIND145,
    /// parked on <see cref="ModuleDecl.IngestDroppedDeclarations"/>) as skip rows, and adds them to
    /// the coverage totals the parsed tree could not count, since they never reached it. Runs at
    /// session start: nothing has been emitted yet, and no emission can claim a declaration the
    /// parser never produced.
    /// </summary>
    private static void ProjectIngestDroppedDeclarations(ReportSession session, ModuleDecl moduleDecl)
    {
        var report = session.Report;
        var countedMembers = new HashSet<(string? Container, BindingItemKind Kind, string Name)>();
        lock (session.Sync)
        {
            // A declaration this module adds to a foreign receiver that faulted at ingestion went with
            // the receiver. Its row is published by the foreign-extension emitter with the receiver's
            // other unbound members; here it is only counted, since the parsed tree never held it.
            var countedForeignTypes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var foreign in moduleDecl.UnboundForeignReceiverMembers)
            {
                if (foreign.DroppedAtIngestion is null)
                    continue;
                if (foreign.Kind == BindingItemKind.Type)
                {
                    if (countedForeignTypes.Add($"{foreign.ForeignTypeQualifiedName}.{foreign.Name}"))
                        report.TotalTypes++;
                }
                else if (foreign.Kind != BindingItemKind.Subscript
                         && countedMembers.Add((foreign.ForeignTypeQualifiedName, foreign.Kind, foreign.Name)))
                {
                    report.TotalMembers++;
                }
            }

            foreach (var dropped in moduleDecl.IngestDroppedDeclarations)
            {
                var containing = dropped.ContainingTypeQualifiedName;
                if (dropped.Kind == BindingItemKind.Type)
                {
                    var key = containing is null ? $"{moduleDecl.Name}.{dropped.Name}" : $"{containing}.{dropped.Name}";
                    if (!session.SkippedTypeKeys.Add(key))
                        continue;
                    report.TotalTypes++;
                    session.SkippedTypeReasons[key] = SkipReason.MissingHandler;
                    report.SkippedItems.Add(new SkippedItem
                    {
                        Kind = BindingItemKind.Type,
                        Name = dropped.Name,
                        ContainingType = containing,
                        Reason = SkipReason.MissingHandler,
                        Details = dropped.Details,
                        RecommendedWorkaround = WorkaroundRecommendations.GetRecommendation(SkipReason.MissingHandler),
                        DeclId = IngestDropDeclId(moduleDecl, containing, BindingItemKind.Type, dropped).Canonical,
                    });
                    session.IngestDroppedDeclIds.Add(report.SkippedItems[^1].DeclId!);
                    continue;
                }

                // The totals count distinct member names per declaring type; a dropped overload whose
                // name a parsed sibling already contributes adds no name.
                if (dropped.CountsTowardTotals
                    && countedMembers.Add((containing, dropped.Kind, dropped.Name))
                    && !ParsedContainerDeclares(moduleDecl, containing, dropped.Kind, dropped.Name))
                    report.TotalMembers++;

                var identity = MemberDiagnosticIdentity.FromDeclId(
                    IngestDropDeclId(moduleDecl, containing, dropped.Kind, dropped));
                if (!session.SkippedMemberIdentities.Add(identity))
                    continue;
                report.SkippedItems.Add(new SkippedItem
                {
                    Kind = dropped.Kind,
                    Name = dropped.Name,
                    ContainingType = containing ?? moduleDecl.Name,
                    Reason = SkipReason.MissingHandler,
                    Details = dropped.Details,
                    RecommendedWorkaround = WorkaroundRecommendations.GetRecommendation(SkipReason.MissingHandler),
                    DeclId = identity.ToDeclId().Canonical,
                });
                session.IngestDroppedDeclIds.Add(report.SkippedItems[^1].DeclId!);
            }
        }
    }

    /// <summary>
    /// The identity of a dropped declaration: its declaring type's module and path (the module itself
    /// for a module-scope declaration), its kind and name, and its symbol, which keeps overloads apart.
    /// </summary>
    private static DeclId IngestDropDeclId(ModuleDecl moduleDecl, string? containing, BindingItemKind kind, IngestDroppedDeclaration dropped)
    {
        var firstDot = containing?.IndexOf('.') ?? -1;
        return DeclId.Create(
            containing is null ? moduleDecl.Name : firstDot < 0 ? string.Empty : containing[..firstDot],
            containing is null ? string.Empty : firstDot < 0 ? containing : containing[(firstDot + 1)..],
            kind,
            dropped.Name,
            symbol: dropped.Symbol);
    }

    /// <summary>Whether the parsed tree already counts a member of this kind and name on its declaring type.</summary>
    private static bool ParsedContainerDeclares(ModuleDecl moduleDecl, string? containing, BindingItemKind kind, string name)
    {
        BaseDecl? container = containing is null ? moduleDecl : FindType(moduleDecl.Types, containing);
        var (methods, properties, operators) = container switch
        {
            ModuleDecl m => (m.Methods, m.Properties, m.Operators),
            TypeDecl t => (t.Methods, t.Properties, t.Operators),
            _ => (null, null, null),
        };
        return kind switch
        {
            BindingItemKind.Method => methods?.Any(m => !m.IsAccessor && m.Name == name) == true,
            BindingItemKind.Property => properties?.Any(p => p.Name == name) == true,
            BindingItemKind.Operator => operators?.Any(o => o.Name == name) == true,
            BindingItemKind.Subscript => container is ProtocolDecl { Subscripts.Count: > 0 },
            _ => false,
        };
    }

    /// <summary>The parsed type with this module-qualified name, searching nested types; null when none.</summary>
    private static TypeDecl? FindType(IEnumerable<TypeDecl> types, string qualifiedName)
    {
        foreach (var type in types)
        {
            if (type.SwiftTypeName.ModuleQualifiedName == qualifiedName)
                return type;
            if (FindType(type.Types, qualifiedName) is { } nested)
                return nested;
        }
        return null;
    }

    public static BindingReport? Complete()
    {
        var session = Current;
        if (session == null)
            return null;

        lock (session.Sync)
        {
            var report = session.Report;

            // Account for members that whole-type suppression meant were never enumerated. This has
            // to run before the counts below are read, and it deliberately runs at completion rather
            // than at each suppression site: by now every emitted/skipped fact is settled, so the
            // pass adds a row only where nothing else claimed the member — and because emission has
            // already finished, nothing it records can feed back into what was generated.
            ReconcileSuppressedParentMembers(session);

            report.EmittedTypes = session.EmittedTypeKeys.Count;
            report.SkippedTypes = session.SkippedTypeKeys.Count;
            report.TotalMembers += session.UndeclaredMemberIdentities.Count;
            report.EmittedMembers = session.EmittedMemberIdentities.Count;
            report.SkippedMembers = session.SkippedMemberIdentities.Count;
            report.SynthesizedMembers = session.SynthesizedMemberIdentities.Count;

            // Finding 53: flow the ambient degradation accumulators onto the report (sorted for
            // deterministic output) so they survive Reset() and drive the loud SWIFTBIND025/026
            // diagnostics emitted from the report block.
            report.UnsupportedCommentDrops.AddRange(
                session.UnsupportedCommentDropEntries.OrderBy(x => x, StringComparer.Ordinal));
            // Parallel identity-carrying view of the same drops, in the same order.
            report.UnsupportedCommentDropDetails.AddRange(
                session.UnsupportedCommentDropEntries
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .Select(description => new UnsupportedCommentDropItem
                    {
                        Description = description,
                        DeclId = session.UnsupportedCommentDropDeclIds.GetValueOrDefault(description),
                    }));
            report.ObjectDegradations.AddRange(
                session.ObjectDegradationEntries.OrderBy(x => x, StringComparer.Ordinal));
            // F10 Stage 20: flow the ObjC-prefix bridge guesses onto the report (sorted) so they
            // survive Reset() and round-trip into binding-report.json via the manifest.
            report.ObjCPrefixBridges.AddRange(
                session.ObjCPrefixBridgeEntries.OrderBy(x => x, StringComparer.Ordinal));

            // Join the accumulated recovery facts onto their skip rows: a skipped member whose consumer
            // surface another emission actually produced is annotated (and reclassified to
            // SkipDisposition.Recovered by the item-aware classifier) instead of reading as a plain,
            // unreachable skip. Two keys feed the join. A CSM projection records the open member's
            // (ContainingType, Name), which cannot separate overloads, so it is withheld from rows a
            // same-named sibling's projection cannot speak for. A recovery that names one declaration
            // records that declaration's DeclId and matches only the row carrying the same DeclId, with
            // no such exclusions: the identity already separates overloads, accessors and pairings.
            if (session.RecoveredMembers.Count > 0 || session.RecoveredMembersByDeclId.Count > 0)
            {
                foreach (var item in report.SkippedItems)
                {
                    List<string>? byName = null;
                    // A member recovery withdrew is a loss whatever its same-named siblings emitted: the
                    // name key cannot tell overloads apart, and the withdrawn member's own projection was
                    // denied with it. A row keyed to one specialization names one closed pairing, and the
                    // name key cannot tell it from the sibling pairings that did emit.
                    if (item.Reason != SkipReason.EmitterFault && !DeclIdFactory.IsSpecialization(item.DeclId)
                        && !(item.DeclId is { } ingestDeclId && session.IngestDroppedDeclIds.Contains(ingestDeclId)))
                        session.RecoveredMembers.TryGetValue((item.ContainingType, item.Name), out byName);

                    List<string>? byDeclId = null;
                    if (item.DeclId is { Length: > 0 } declId)
                        session.RecoveredMembersByDeclId.TryGetValue(declId, out byDeclId);

                    if (byName is null && byDeclId is null)
                        continue;
                    item.RecoveredBy = (byName ?? Enumerable.Empty<string>())
                        .Concat(byDeclId ?? Enumerable.Empty<string>())
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(x => x, StringComparer.Ordinal)
                        .ToList();
                }
            }

            // Per-kind breakdown: read directly from each identity's Kind field.
            ComputePerKindCounts(session, report);

            // Types that exist in the binding only as the signature of something uncallable. Like the
            // reconciliation above this is derived state computed once emission has settled — it needs
            // the final emitted-member set, and computing it here keeps it unable to influence output.
            ComputeClosureOrphanShellTypes(session, report);

            // Rank the safety-marked surface. Also derived-once-settled, and for a second reason
            // beyond the usual one: ranking asks whether a marked member has an unmarked sibling,
            // which is only answerable after every member of the type has been through emission.
            ComputeDegradedSurface(session, report);

            // Compute BridgeSummary if there are bridged views
            if (report.BridgedViews.Count > 0)
                report.BridgeSummary = ComputeBridgeSummary(report);

            return report;
        }
    }

    public static void Reset()
    {
        // Discarding the session is a full clear for this flow; another flow's session is untouched.
        Session.Value = null;
    }

    /// <summary>
    /// Whether this run declared the type (<see cref="RecordTypeEmitted"/>), keyed like
    /// <see cref="IsTypeSkipped(string)"/>; <c>null</c> when no session is active.
    /// </summary>
    public static bool? IsTypeEmitted(string moduleQualifiedTypeName)
    {
        var session = Current;
        if (session == null)
            return null;
        lock (session.Sync)
            return session.EmittedTypeKeys.Contains(moduleQualifiedTypeName);
    }

    public static void RecordTypeEmitted(TypeDecl typeDecl)
    {
        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            var key = GetTypeKey(typeDecl);
            if (session.SkippedTypeKeys.Contains(key))
                return;

            session.EmittedTypeKeys.Add(key);
        }
    }

    public static void RecordTypeSkipped(
        TypeDecl typeDecl,
        SkipReason reason,
        string? details = null,
        SourcePosition? position = null)
    {
        var session = Current;
        if (session == null)
            return;

        // Best-effort: when the caller did not supply an explicit override, fall back to
        // whatever swiftinterface position the parser stamped on the decl.
        position ??= typeDecl.Position;

        lock (session.Sync)
        {
            var key = GetTypeKey(typeDecl);
            if (session.EmittedTypeKeys.Contains(key) || !session.SkippedTypeKeys.Add(key))
                return;

            session.SkippedTypeReasons[key] = reason;
            session.Report.SkippedItems.Add(new SkippedItem
            {
                Kind = BindingItemKind.Type,
                Name = typeDecl.Name,
                ContainingType = typeDecl.ParentDecl is TypeDecl parentType ? parentType.SwiftTypeName.ModuleQualifiedName : null,
                Reason = reason,
                Details = details,
                RecommendedWorkaround = WorkaroundRecommendations.GetRecommendation(reason),
                Position = position,
                DeclId = DeclIdFactory.ForType(typeDecl).Canonical,
            });
        }
    }

    /// <summary>
    /// Legacy entry point — builds a coarse <see cref="MemberDiagnosticIdentity"/>
    /// from <c>(kind, name, containingDecl)</c>. Overloads with the same base
    /// name share an identity here. Migrate to a decl-aware overload
    /// (<see cref="RecordMemberEmitted(MethodDecl, BaseDecl?)"/> etc.) when the
    /// caller has the full declaration in scope.
    /// </summary>
    public static void RecordMemberEmitted(BindingItemKind kind, string name, BaseDecl? containingDecl)
        => RecordMemberEmittedInternal(MemberDiagnosticIdentity.FromMember(kind, name, containingDecl));

    /// <summary>
    /// Decl-aware entry point — captures the full method signature so
    /// overloaded methods record distinctly.
    /// </summary>
    public static void RecordMemberEmitted(MethodDecl methodDecl, BaseDecl? containingDecl = null)
    {
        ArgumentNullException.ThrowIfNull(methodDecl);
        RecordMemberEmittedInternal(MemberDiagnosticIdentity.FromMethod(methodDecl, containingDecl));
    }

    /// <summary>
    /// Decl-aware entry point for emitted properties. Pairs with
    /// <see cref="RecordMemberSkipped(PropertyDecl, SkipReason, string?, AccessorKind)"/>
    /// so emitted/skipped identities match when both sides use the decl-aware path.
    /// </summary>
    public static void RecordMemberEmitted(
        PropertyDecl propertyDecl,
        AccessorKind accessor = AccessorKind.None,
        BaseDecl? containingDecl = null)
    {
        ArgumentNullException.ThrowIfNull(propertyDecl);
        RecordMemberEmittedInternal(MemberDiagnosticIdentity.FromProperty(propertyDecl, accessor, containingDecl));
    }

    /// <summary>
    /// Decl-aware entry point for emitted subscripts. Pairs with
    /// <see cref="RecordMemberSkipped(SubscriptDecl, SkipReason, string?, AccessorKind)"/>.
    /// Captures index parameter labels/types so overloaded subscripts record distinctly.
    /// </summary>
    public static void RecordMemberEmitted(
        SubscriptDecl subscriptDecl,
        AccessorKind accessor = AccessorKind.None,
        BaseDecl? containingDecl = null)
    {
        ArgumentNullException.ThrowIfNull(subscriptDecl);
        RecordMemberEmittedInternal(MemberDiagnosticIdentity.FromSubscript(subscriptDecl, accessor, containingDecl));
    }

    /// <summary>
    /// Decl-aware entry point for emitted operators. Pairs with
    /// <see cref="RecordMemberSkipped(OperatorDecl, SkipReason, string?)"/>.
    /// Captures the underlying method's parameter signature so overloaded
    /// operators record distinctly.
    /// </summary>
    public static void RecordMemberEmitted(OperatorDecl operatorDecl, BaseDecl? containingDecl = null)
    {
        ArgumentNullException.ThrowIfNull(operatorDecl);
        RecordMemberEmittedInternal(MemberDiagnosticIdentity.FromOperator(operatorDecl, containingDecl));
    }

    /// <summary>
    /// Id-keyed entry point for an emitted member with no parsed declaration (one a module adds to
    /// another module's type). Pairs with <see cref="RecordMemberSkipped(DeclId, BaseDecl?, SkipReason, string?)"/>,
    /// so a member emitted and then reported under the same id is accounted once.
    /// </summary>
    public static void RecordMemberEmitted(DeclId memberId)
        => RecordMemberEmittedInternal(MemberDiagnosticIdentity.FromDeclId(memberId));

    /// <summary>
    /// Counts the member <paramref name="memberId"/> names, which has no parsed declaration, in
    /// <see cref="BindingReport.TotalMembers"/>: the totals are computed from the module's parsed
    /// declarations, which never include it. Call it beside the emitted or skipped fact for the same
    /// id; repeated calls count the member once. A member a parsed declaration already stands for
    /// (one the cross-module path also reads from the ABI) must not be counted again. An accessor's
    /// id counts its property: the total is of members, as the parsed totals are.
    /// </summary>
    public static void CountUndeclaredMember(DeclId memberId)
    {
        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            session.UndeclaredMemberIdentities.Add(
                MemberDiagnosticIdentity.FromDeclId(memberId with { Accessor = AccessorKind.None }));
        }
    }

    /// <summary>
    /// Legacy entry point — see <see cref="RecordMemberEmitted(BindingItemKind, string, BaseDecl?)"/>
    /// for overload-collapse caveats.
    /// </summary>
    public static void RecordMemberSkipped(
        BindingItemKind kind,
        string name,
        BaseDecl? containingDecl,
        SkipReason reason,
        string? details = null,
        SourcePosition? position = null,
        RecoveryUnitId? recoveryUnit = null)
        => RecordMemberSkippedInternal(
            MemberDiagnosticIdentity.FromMember(kind, name, containingDecl),
            displayName: name,
            containingDecl,
            reason,
            details,
            // Legacy entry: caller passes the containing decl, not the member, so the best
            // available source is the parent's position (member-line positions belong on the
            // member decl itself, which this entry doesn't have access to).
            position ?? containingDecl?.Position,
            recoveryUnit: recoveryUnit);

    /// <summary>
    /// Id-keyed entry point, for a member with no parsed declaration (one a module adds to another
    /// module's type): <paramref name="memberId"/> is the identity its recovery unit was denied under,
    /// so overloads and same-named members of different receivers each keep their own row.
    /// </summary>
    public static void RecordMemberSkipped(
        DeclId memberId,
        BaseDecl? containingDecl,
        SkipReason reason,
        string? details = null)
        => RecordMemberSkippedInternal(
            MemberDiagnosticIdentity.FromDeclId(memberId),
            displayName: memberId.Name ?? string.Empty,
            containingDecl,
            reason,
            details,
            containingDecl?.Position,
            // The id names the receiver the member extends, which is not the declaring module.
            containingTypeName: string.IsNullOrEmpty(memberId.DeclPath)
                ? null
                : string.IsNullOrEmpty(memberId.Module) ? memberId.DeclPath : $"{memberId.Module}.{memberId.DeclPath}");

    /// <summary>
    /// Decl-aware entry point — captures the full method signature so two
    /// overloads of <c>foo(_ x: Int)</c> and <c>foo(_ s: String)</c> skipped
    /// for different reasons each land in <see cref="BindingReport.SkippedItems"/>.
    /// </summary>
    public static void RecordMemberSkipped(
        MethodDecl methodDecl,
        SkipReason reason,
        string? details = null,
        SourcePosition? position = null)
    {
        ArgumentNullException.ThrowIfNull(methodDecl);
        RecordMemberSkippedInternal(
            MemberDiagnosticIdentity.FromMethod(methodDecl),
            displayName: methodDecl.Name,
            methodDecl.ParentDecl,
            reason,
            details,
            position ?? methodDecl.Position);
    }

    /// <summary>
    /// Decl-aware entry point for properties. Pass an explicit
    /// <paramref name="accessor"/> when distinguishing per-accessor skips
    /// (e.g. setter rejected but getter emitted).
    /// </summary>
    public static void RecordMemberSkipped(
        PropertyDecl propertyDecl,
        SkipReason reason,
        string? details = null,
        AccessorKind accessor = AccessorKind.None,
        SourcePosition? position = null)
    {
        ArgumentNullException.ThrowIfNull(propertyDecl);
        RecordMemberSkippedInternal(
            MemberDiagnosticIdentity.FromProperty(propertyDecl, accessor),
            // A property-wrapper projection is named as Swift spells it (`$url`), not by the C#-safe
            // name the parser gives it (`projectedurl`), which names no declaration a reader can find.
            displayName: propertyDecl.OriginalSwiftName is { Length: > 1 } original && original[0] == '$'
                ? original
                : propertyDecl.Name,
            propertyDecl.ParentDecl,
            reason,
            details,
            position ?? propertyDecl.Position);
    }

    /// <summary>
    /// Decl-aware entry point for subscripts. Pass
    /// <see cref="AccessorKind.SubscriptGetter"/> /
    /// <see cref="AccessorKind.SubscriptSetter"/> to distinguish per-accessor
    /// skips on the same subscript shape.
    /// </summary>
    public static void RecordMemberSkipped(
        SubscriptDecl subscriptDecl,
        SkipReason reason,
        string? details = null,
        AccessorKind accessor = AccessorKind.None,
        SourcePosition? position = null)
    {
        ArgumentNullException.ThrowIfNull(subscriptDecl);
        RecordMemberSkippedInternal(
            MemberDiagnosticIdentity.FromSubscript(subscriptDecl, accessor),
            displayName: subscriptDecl.Name,
            subscriptDecl.ParentDecl,
            reason,
            details,
            position ?? subscriptDecl.Position);
    }

    /// <summary>
    /// Decl-aware entry point for operators. Captures the parameter
    /// signature from the underlying method so overloaded operators record
    /// distinctly.
    /// </summary>
    public static void RecordMemberSkipped(
        OperatorDecl operatorDecl,
        SkipReason reason,
        string? details = null,
        SourcePosition? position = null)
    {
        ArgumentNullException.ThrowIfNull(operatorDecl);
        RecordMemberSkippedInternal(
            MemberDiagnosticIdentity.FromOperator(operatorDecl),
            displayName: operatorDecl.OperatorSymbol,
            operatorDecl.ParentDecl,
            reason,
            details,
            position ?? operatorDecl.Position);
    }

    /// <param name="emittedName">
    /// The C# name the member surfaces under, when the caller has it. The projection reconciles these
    /// rows against a co-gated list read back out of the generated C#, which can only name members as
    /// C# spells them, so a row recorded with only its Swift name is unmatchable there.
    /// </param>
    public static void RecordMemberWrapped(
        BindingItemKind kind, string name, string? mangledName,
        BaseDecl? containingDecl, string wrapperKind, string? details = null,
        string? emittedName = null)
    {
        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            // RecordMemberWrapped intentionally uses the legacy coarse identity
            // (no parameter info) so overloaded wrapped inits dedup to one
            // emitted entry — matching the distinct-name counting in
            // CalculateTotals. The WrappedItems list itself records each
            // overload distinctly via the mangled name.
            var identity = MemberDiagnosticIdentity.FromMember(kind, name, containingDecl);
            session.EmittedMemberIdentities.Add(identity);

            session.Report.WrappedItems.Add(new WrappedItem
            {
                Kind = kind,
                Name = name,
                EmittedName = string.IsNullOrEmpty(emittedName) ? null : emittedName,
                MangledName = mangledName,
                ContainingType = GetContainingTypeName(containingDecl),
                WrapperKind = wrapperKind,
                Details = details,
            });
        }
    }

    /// <summary>
    /// Records a closure-parameter tombstone (SB0005): a C# member the binding declares whose every
    /// call throws, because a closure parameter has a shape no bridge carries. It is reported as a
    /// skipped member — declared, not callable — and never as bound surface, so a consumer reading
    /// the report does not count on it.
    /// </summary>
    public static void RecordClosureParamTombstone(MethodDecl methodDecl)
    {
        ArgumentNullException.ThrowIfNull(methodDecl);
        var session = Current;
        if (session == null)
            return;
        lock (session.Sync)
        {
            if (GetContainingTypeName(methodDecl.ParentDecl) is { } owner)
                session.ClosureTombstonedMembers.Add((owner, BindingItemKind.Method, methodDecl.Name));
        }
        RecordMemberSkipped(methodDecl, SkipReason.UnsupportedClosure, ClosureParamTombstoneDetails);
    }

    /// <summary>The skip-row details of a closure-parameter tombstone.</summary>
    public const string ClosureParamTombstoneDetails =
        "Declared, not callable: a closure parameter has a shape no bridge carries, so the C# member exists but throws (SB0005) on every call.";

    /// <summary>
    /// Records a member that WAS emitted but whose surface is degraded — the C# declaration exists,
    /// yet some call path through it cannot work (today: a protocol requirement whose proxy witness
    /// is not dispatchable, SB0003). The row lands in <see cref="BindingReport.SkippedItems"/> so it
    /// is countable by <see cref="SkipReason"/> alongside every other loss, and shows up in the skip
    /// triage roll-up with a disposition of its own.
    /// </summary>
    /// <remarks>
    /// This is deliberately NOT <see cref="RecordMemberSkipped(MethodDecl, SkipReason, string?, SourcePosition?)"/>.
    /// That path is mutually exclusive with emission — it returns without recording anything for a
    /// member already in the emitted set — which is correct for a true skip and exactly wrong here,
    /// where the member is emitted first and degraded later. So this method touches neither identity
    /// set: <see cref="BindingReport.EmittedMembers"/> and <see cref="BindingReport.SkippedMembers"/>
    /// keep their meanings ("a C# declaration was / was not written"), and the consequence to own is
    /// that <c>SkippedItems.Count</c> can now exceed <c>SkippedMembers</c>.
    /// </remarks>
    public static void RecordMemberDegraded(
        MethodDecl methodDecl, BaseDecl? containingDecl, SkipReason reason, string? details = null)
    {
        ArgumentNullException.ThrowIfNull(methodDecl);
        RecordMemberDegradedInternal(
            MemberDiagnosticIdentity.FromMethod(methodDecl, containingDecl),
            methodDecl.Name, containingDecl, reason, details, methodDecl.Position);
    }

    /// <inheritdoc cref="RecordMemberDegraded(MethodDecl, BaseDecl?, SkipReason, string?)"/>
    public static void RecordMemberDegraded(
        PropertyDecl propertyDecl, BaseDecl? containingDecl, SkipReason reason, string? details = null)
    {
        ArgumentNullException.ThrowIfNull(propertyDecl);
        RecordMemberDegradedInternal(
            MemberDiagnosticIdentity.FromProperty(propertyDecl, AccessorKind.None, containingDecl),
            propertyDecl.Name, containingDecl, reason, details, propertyDecl.Position);
    }

    /// <inheritdoc cref="RecordMemberDegraded(MethodDecl, BaseDecl?, SkipReason, string?)"/>
    public static void RecordMemberDegraded(
        SubscriptDecl subscriptDecl, BaseDecl? containingDecl, SkipReason reason, string? details = null)
    {
        ArgumentNullException.ThrowIfNull(subscriptDecl);
        RecordMemberDegradedInternal(
            MemberDiagnosticIdentity.FromSubscript(subscriptDecl, AccessorKind.None, containingDecl),
            subscriptDecl.Name, containingDecl, reason, details, subscriptDecl.Position);
    }

    private static void RecordMemberDegradedInternal(
        MemberDiagnosticIdentity identity, string displayName, BaseDecl? containingDecl,
        SkipReason reason, string? details, SourcePosition? position)
    {
        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            if (!session.DegradedMemberEntries.Add((identity, reason)))
                return;

            session.Report.SkippedItems.Add(new SkippedItem
            {
                Kind = identity.Kind,
                Name = displayName,
                ContainingType = GetContainingTypeName(containingDecl),
                Reason = reason,
                Details = details,
                RecommendedWorkaround = WorkaroundRecommendations.GetRecommendation(reason),
                Position = position,
                DeclId = identity.ToDeclId().Canonical,
            });
        }
    }

    /// <summary>
    /// Records that a safety marker (SB0001 / SB0002 / SB0009) was written onto an emitted member.
    /// Called from the marker-emission sites themselves rather than recomputed later, because the
    /// question the row answers is "which attribute is in the generated C#", and only the emitter
    /// knows that — a later walk that re-evaluates the predicate would agree with the emitter only
    /// by luck, and would silently disagree wherever a downstream path rewrites the attribute.
    /// </summary>
    /// <param name="methodDecl">The Swift declaration the marker was written for.</param>
    /// <param name="containingDecl">Its declaring type, or null at module scope.</param>
    /// <param name="emittedName">
    /// The C# name a consumer sees. Not the Swift name: a failable initializer surfaces as
    /// <c>TryCreate…</c>, and an async method also produces a Task-returning overload — each is a
    /// separate member on the public surface and each carries its own marker.
    /// </param>
    /// <param name="diagnosticId">The id actually stamped.</param>
    /// <param name="wrapperReason">
    /// The wrapper-eligibility guard token when the marker has a wrapper cause, else null. SB0002
    /// (missing symbol / silent-tombstone return) has none — it is orthogonal to eligibility, and a
    /// re-evaluated token there would be true-but-unrelated.
    /// </param>
    /// <param name="isDeprecated">Whether the library itself also deprecates the member.</param>
    /// <param name="isStatic">Whether the member is reachable without an instance.</param>
    public static void RecordMemberSafetyMarked(
        MethodDecl methodDecl,
        BaseDecl? containingDecl,
        string emittedName,
        string diagnosticId,
        string? wrapperReason,
        bool isDeprecated,
        bool isStatic)
    {
        ArgumentNullException.ThrowIfNull(methodDecl);
        ArgumentException.ThrowIfNullOrEmpty(diagnosticId);

        var session = Current;
        if (session == null)
            return;

        var identity = MemberDiagnosticIdentity.FromMethod(methodDecl, containingDecl);
        var key = (identity.ToDeclId().Canonical, emittedName ?? methodDecl.Name, diagnosticId);

        lock (session.Sync)
        {
            if (session.SafetyMarkedMembers.ContainsKey(key))
                return;

            session.SafetyMarkedMembers[key] = new SafetyMarkedRecord(
                identity,
                new DegradedMemberItem
                {
                    Kind = identity.Kind,
                    Name = key.Item2,
                    ContainingType = GetContainingTypeName(containingDecl),
                    DiagnosticId = diagnosticId,
                    DeclId = identity.ToDeclId().Canonical,
                    WrapperReason = string.IsNullOrWhiteSpace(wrapperReason) ? null : wrapperReason,
                    WrapperReasonDescription = string.IsNullOrWhiteSpace(wrapperReason)
                        ? null
                        : WrapperRejectionReasons.Describe(wrapperReason),
                    IsDeprecated = isDeprecated,
                    IsStatic = isStatic,
                });
        }
    }

    /// <summary>
    /// Withdraws a row recorded by <see cref="RecordMemberSafetyMarked"/> because the marker it
    /// described was removed from the emitted member. The error-level suppressed-proxy path strips
    /// the warning-level marker and writes its own — the member is still degraded, but it is no
    /// longer degraded for the reason recorded here, and that path records its own row.
    /// </summary>
    public static void WithdrawMemberSafetyMarked(
        MethodDecl methodDecl, BaseDecl? containingDecl, string emittedName)
    {
        ArgumentNullException.ThrowIfNull(methodDecl);

        var session = Current;
        if (session == null)
            return;

        var declId = MemberDiagnosticIdentity.FromMethod(methodDecl, containingDecl).ToDeclId().Canonical;
        var name = emittedName ?? methodDecl.Name;

        lock (session.Sync)
        {
            foreach (var key in session.SafetyMarkedMembers.Keys
                         .Where(k => k.DeclId == declId && k.EmittedName == name)
                         .ToList())
            {
                session.SafetyMarkedMembers.Remove(key);
            }
        }
    }

    /// <summary>
    /// Records a protocol conformance the Swift type declares but the emitted C# type does not carry:
    /// the type is bound, the interface is silently absent from its implements list. Every drop site
    /// answers "can this conformance be fully implemented in C#" with a plain false, so without this
    /// the conformance simply disappears — nothing in the generated source or the report names it.
    /// </summary>
    /// <param name="conformingType">The type whose conformance was dropped; the type itself is emitted.</param>
    /// <param name="protocolName">Printed name of the dropped protocol, as a consumer would look for it.</param>
    /// <param name="details">
    /// Why it was dropped — for the requirement-validation sites, the first unmet requirement
    /// (see <c>ConformanceGap</c>), which is the one fact that turns "not implementable" into
    /// something actionable.
    /// </param>
    /// <param name="reason">
    /// Which taxonomy row the drop reports under. Conformances are dropped for causes that share
    /// nothing but their effect — a requirement the validator could not implement, a protocol the run
    /// never loaded, an associated type left unbound — and each carries a different recommended
    /// action, so they must not collapse onto one reason. Defaults to the validator's cause, which is
    /// what the majority of call sites report.
    /// </param>
    /// <param name="workaround">
    /// The row's recommended action when the reason's general one would mislead for this protocol
    /// (a Foundation error protocol has no database to pass); null takes the reason's.
    /// </param>
    /// <remarks>
    /// Deduplicated per <c>(conforming type, protocol)</c>, first write wins. A site that may be
    /// superseded by a more specific later verdict on the same pair must therefore defer its record
    /// until the more specific one has had its chance — recording early makes the coarser reason
    /// permanent and there is no withdrawal.
    /// </remarks>
    public static void RecordConformanceDropped(
        TypeDecl conformingType,
        string protocolName,
        string details,
        SkipReason reason = SkipReason.ConformanceNotFullyImplementable,
        string? workaround = null)
    {
        ArgumentNullException.ThrowIfNull(conformingType);
        ArgumentException.ThrowIfNullOrWhiteSpace(protocolName);

        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            if (!session.DroppedConformanceEntries.Add((GetTypeKey(conformingType), protocolName)))
                return;

            session.Report.SkippedItems.Add(new SkippedItem
            {
                Kind = BindingItemKind.Type,
                Name = protocolName,
                ContainingType = conformingType.SwiftTypeName.ModuleQualifiedName,
                Reason = reason,
                Details = details,
                RecommendedWorkaround = workaround ?? WorkaroundRecommendations.GetRecommendation(reason),
                Position = conformingType.Position,
                // Intentionally id-less. A dropped conformance is a relationship, not a declaration:
                // stamping the conforming type's id would enter this row into the attribution linker's
                // enclosing-type index, where it could be named as the ancestor cause of an unrelated
                // member row inside that same (emitted) type. The type name lives in ContainingType.
                DeclId = null,
            });
        }
    }

    /// <summary>
    /// Records a protocol whose emitted <c>I{Protocol}</c> interface cannot be implemented to any
    /// effect: the proxy declares reverse-dispatch obligations but wires none of them, so no callback
    /// table is registered with Swift. Nothing else in the report names this — every individual
    /// requirement may have its own perfectly ordinary row (or none at all, when the requirement is
    /// still declared on the interface), and only their intersection is the failure.
    /// </summary>
    /// <param name="protocolDecl">The protocol; both its interface and its proxy ARE emitted.</param>
    /// <param name="details">Per-requirement dispositions — which shape kept each slot null.</param>
    public static void RecordReverseDispatchUnavailable(ProtocolDecl protocolDecl, string details)
    {
        ArgumentNullException.ThrowIfNull(protocolDecl);

        var session = Current;
        if (session == null)
            return;

        var name = protocolDecl.SwiftTypeName?.ModuleQualifiedName ?? protocolDecl.Name;
        lock (session.Sync)
        {
            if (!session.ReverseDispatchUnavailableProtocols.Add(name))
                return;

            session.Report.SkippedItems.Add(new SkippedItem
            {
                Kind = BindingItemKind.Type,
                Name = protocolDecl.Name,
                ContainingType = protocolDecl.ModuleDecl?.Name,
                Reason = SkipReason.ProtocolProxyVtableEmpty,
                Details = details,
                RecommendedWorkaround = WorkaroundRecommendations.GetRecommendation(
                    SkipReason.ProtocolProxyVtableEmpty),
                Position = protocolDecl.Position,
                // Intentionally id-less, for the same reason RecordConformanceDropped is: the protocol
                // type itself IS emitted, and stamping its id would enter this row into the attribution
                // linker's enclosing-type index as a candidate ancestor cause for unrelated member rows
                // inside it.
                DeclId = null,
            });
        }
    }

    /// <summary>
    /// Records every nominal type named in a closure-tombstoned member's signature — the return slot
    /// and every parameter, walking generic arguments and closure argument/return positions. The
    /// tombstone site is the only place those specs are in scope.
    /// Accumulated for the orphan-shell metric computed at completion; see
    /// <see cref="BindingReport.ClosureOrphanShellTypeCount"/>. Recording a type here says nothing
    /// about it on its own — only its intersection with "emitted and has no callable member" is
    /// reported.
    /// </summary>
    public static void RecordClosureTombstoneTypeReferences(MethodDecl methodDecl)
    {
        ArgumentNullException.ThrowIfNull(methodDecl);
        if (Current == null)
            return;

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var argument in methodDecl.CSSignature)
            TypeSpecHelpers.CollectNominalTypeNames(argument.SwiftTypeSpec, names);

        RecordClosureTombstoneTypeReferences(names);
    }

    /// <inheritdoc cref="RecordClosureTombstoneTypeReferences(MethodDecl)"/>
    public static void RecordClosureTombstoneTypeReferences(IEnumerable<string> moduleQualifiedTypeNames)
    {
        ArgumentNullException.ThrowIfNull(moduleQualifiedTypeNames);
        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            foreach (var name in moduleQualifiedTypeNames)
            {
                if (!string.IsNullOrEmpty(name))
                    session.ClosureTombstoneReferencedTypeKeys.Add(name);
            }
        }
    }

    public static void RecordBridgedView(string viewName, string moduleName, string initClassification, string bridgeStatus)
    {
        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            session.Report.BridgedViews.Add(new BridgedViewItem
            {
                ViewName = viewName,
                ModuleName = moduleName,
                InitClassification = initClassification,
                BridgeStatus = bridgeStatus,
            });
        }
    }

    /// <summary>
    /// Records one overload-disambiguation decision. Duplicate records for the same member are
    /// harmless — the disambiguation maps are memoized per declaring type, but a member reachable
    /// from more than one emission walk can report twice, and the gate that reads these is a
    /// per-record invariant, not a count.
    /// </summary>
    public static void RecordOverloadRenamed(
        string declaringName, string swiftSignature, string naturalName, string emittedName, string scheme)
    {
        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            session.Report.OverloadRenames.Add(new OverloadRenameItem
            {
                DeclaringName = declaringName,
                SwiftSignature = swiftSignature,
                NaturalName = naturalName,
                EmittedName = emittedName,
                Scheme = scheme,
            });
        }
    }

    /// <summary>
    /// Records one case-only member rename. Duplicates for the same member are harmless for the
    /// same reason the overload records tolerate them: a member reachable from more than one walk
    /// can report twice, and every consumer of this channel reads a per-record fact rather than a
    /// count. Deliberately a separate channel from
    /// <see cref="RecordOverloadRenamed(string, string, string, string, string)"/> — this arm
    /// assigns numeric suffixes by design, and the overload channel's contract is that none of its
    /// records may.
    /// </summary>
    public static void RecordCaseOnlyRenamed(
        string declaringName, string swiftName, string naturalName, string emittedName, string scheme)
    {
        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            session.Report.CaseOnlyRenames.Add(new CaseOnlyRenameItem
            {
                DeclaringName = declaringName,
                SwiftName = swiftName,
                NaturalName = naturalName,
                EmittedName = emittedName,
                Scheme = scheme,
            });
        }
    }

    /// <summary>Records the floors <see cref="OsSymbolFloorInference"/> inferred for the module.</summary>
    public static void RecordInferredOsFloors(IEnumerable<InferredOsFloor> floors, string source)
    {
        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            foreach (var f in floors)
            {
                session.Report.InferredOsFloors.Add(new InferredOsFloorItem
                {
                    Kind = f.Kind,
                    Declaration = f.Declaration,
                    Symbol = f.Symbol,
                    Platform = f.Platform,
                    Floor = f.Floor,
                    InventoryOsVersion = f.InventoryOsVersion,
                    Source = source,
                    Symbols = f.Symbols.ToList(),
                    Raised = f.Raised,
                });
            }
        }
    }

    /// <summary>Records the members <see cref="SimulatorOnlyMembers"/> marked for the module.</summary>
    public static void RecordSimulatorOnlyMembers(IEnumerable<SimulatorOnlyMember> members)
    {
        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            foreach (var m in members)
            {
                session.Report.SimulatorOnlyMembers.Add(new SimulatorOnlyMemberItem
                {
                    Kind = m.Kind,
                    Declaration = m.Declaration,
                    Symbol = m.Symbol,
                });
            }
        }
    }

    public static void RecordThemeBridged(string className, string propertyName, string propertyType)
    {
        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            session.Report.ThemeBridgedProperties.Add(new ThemeBridgedItem
            {
                ClassName = className,
                PropertyName = propertyName,
                PropertyType = propertyType,
            });
        }
    }

    /// <summary>
    /// Legacy entry point — see <see cref="RecordMemberEmitted(BindingItemKind, string, BaseDecl?)"/>
    /// for overload-collapse caveats.
    /// </summary>
    public static void RecordMemberSynthesized(BindingItemKind kind, string name, BaseDecl? containingDecl)
        => RecordMemberSynthesizedInternal(MemberDiagnosticIdentity.FromMember(kind, name, containingDecl));

    /// <summary>
    /// Decl-aware entry point — captures the full method signature so
    /// overloaded synthesized methods record distinctly.
    /// </summary>
    public static void RecordMemberSynthesized(MethodDecl methodDecl, BaseDecl? containingDecl = null)
    {
        ArgumentNullException.ThrowIfNull(methodDecl);
        RecordMemberSynthesizedInternal(MemberDiagnosticIdentity.FromMethod(methodDecl, containingDecl));
    }

    /// <summary>
    /// Decl-aware entry point for synthesized properties.
    /// </summary>
    public static void RecordMemberSynthesized(
        PropertyDecl propertyDecl,
        AccessorKind accessor = AccessorKind.None,
        BaseDecl? containingDecl = null)
    {
        ArgumentNullException.ThrowIfNull(propertyDecl);
        RecordMemberSynthesizedInternal(MemberDiagnosticIdentity.FromProperty(propertyDecl, accessor, containingDecl));
    }

    /// <summary>
    /// Decl-aware entry point for synthesized operators.
    /// </summary>
    public static void RecordMemberSynthesized(OperatorDecl operatorDecl, BaseDecl? containingDecl = null)
    {
        ArgumentNullException.ThrowIfNull(operatorDecl);
        RecordMemberSynthesizedInternal(MemberDiagnosticIdentity.FromOperator(operatorDecl, containingDecl));
    }

    private static void RecordMemberEmittedInternal(MemberDiagnosticIdentity identity)
    {
        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            if (session.SkippedMemberIdentities.Contains(identity))
                return;

            session.EmittedMemberIdentities.Add(identity);
        }
    }

    private static void RecordMemberSkippedInternal(
        MemberDiagnosticIdentity identity,
        string displayName,
        BaseDecl? containingDecl,
        SkipReason reason,
        string? details,
        SourcePosition? position = null,
        string? containingTypeName = null,
        RecoveryUnitId? recoveryUnit = null,
        string? workaround = null)
    {
        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            if (session.EmittedMemberIdentities.Contains(identity) || !session.SkippedMemberIdentities.Add(identity))
                return;

            session.Report.SkippedItems.Add(new SkippedItem
            {
                Kind = identity.Kind,
                Name = displayName,
                ContainingType = containingTypeName ?? GetContainingTypeName(containingDecl),
                Reason = reason,
                Details = details,
                RecommendedWorkaround = workaround ?? WorkaroundRecommendations.GetRecommendation(reason),
                Position = position,
                DeclId = identity.ToDeclId().Canonical,
                RecoveryUnit = recoveryUnit?.Canonical,
            });
        }
    }

    /// <summary>
    /// Records that a skipped member's consumer surface was recovered by a closed CSM projection.
    /// <paramref name="baseMember"/> is the ORIGINAL open-generic decl whose handler skipped it — a
    /// property skipped by PropertyHandler, or a method the member-validation pipeline withdrew — so its
    /// containing-type + name key matches the recorded skip row exactly; <paramref name="projection"/>
    /// names the closed typed projection that recovers it (e.g. <c>MusicLibraryResponse&lt;Album&gt;.items</c>).
    /// Typed as <see cref="BaseDecl"/> rather than a member-kind subtype because the key is built from the
    /// containing type and the member name, which every decl kind carries; a method and a property recover
    /// through the same closed receiver and belong on the same row.
    /// Called once per emitted projection; the annotations accumulate and are joined onto the skip row in
    /// <see cref="Complete"/>. No-op outside an active session. Never call this from a name heuristic — only
    /// from the emission site that actually produced the projection. The key reaches every same-named
    /// overload of the type; a recovery that speaks for one declaration only records through
    /// <see cref="RecordMemberRecovered(DeclId, string)"/> instead.
    /// </summary>
    public static void RecordMemberRecovered(BaseDecl baseMember, string projection)
    {
        ArgumentNullException.ThrowIfNull(baseMember);
        ArgumentException.ThrowIfNullOrWhiteSpace(projection);

        var session = Current;
        if (session == null)
            return;

        var key = (GetContainingTypeName(baseMember.ParentDecl), baseMember.Name);
        lock (session.Sync)
        {
            if (!session.RecoveredMembers.TryGetValue(key, out var list))
            {
                list = new List<string>();
                session.RecoveredMembers[key] = list;
            }
            if (!list.Contains(projection, StringComparer.Ordinal))
                list.Add(projection);
        }
    }

    /// <summary>
    /// Records that the skipped declaration whose identity is <paramref name="skippedMember"/> had its
    /// consumer surface recovered by <paramref name="projection"/>. Unlike
    /// <see cref="RecordMemberRecovered(BaseDecl, string)"/>, whose (containing type, name) key reaches
    /// every same-named overload, this joins only the skip row whose <see cref="SkippedItem.DeclId"/> is
    /// <paramref name="skippedMember"/>'s canonical form, so a refused same-named sibling stays a loss.
    /// Pass the identity the skip row was recorded under (for a method, <see cref="DeclIdFactory.ForMethod"/>
    /// of the declaration the gate refused). Call only from the emission site that actually produced the
    /// recovering surface; no-op outside an active session.
    /// </summary>
    public static void RecordMemberRecovered(DeclId skippedMember, string projection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projection);

        var session = Current;
        if (session == null)
            return;

        var key = skippedMember.Canonical;
        lock (session.Sync)
        {
            if (!session.RecoveredMembersByDeclId.TryGetValue(key, out var list))
            {
                list = new List<string>();
                session.RecoveredMembersByDeclId[key] = list;
            }
            if (!list.Contains(projection, StringComparer.Ordinal))
                list.Add(projection);
        }
    }

    private static void RecordMemberSynthesizedInternal(MemberDiagnosticIdentity identity)
    {
        var session = Current;
        if (session == null)
            return;

        lock (session.Sync)
        {
            if (session.SkippedMemberIdentities.Contains(identity))
                return;

            session.SynthesizedMemberIdentities.Add(identity);
        }
    }

    /// <summary>
    /// Records a <c>// Unsupported:</c> comment-drop (Finding 53): a type/member that could not be
    /// bound and was left as a comment in the generated C#. <paramref name="description"/> is the
    /// comment text minus its leading <c>// </c>, used as the dedup key so the loud SWIFTBIND025
    /// diagnostic fires once per distinct drop. No-op outside an active report session.
    /// </summary>
    public static void RecordUnsupportedCommentDrop(string description, DeclId? declId = null)
    {
        var session = Current;
        if (session == null || string.IsNullOrEmpty(description))
            return;

        lock (session.Sync)
        {
            session.UnsupportedCommentDropEntries.Add(description);
            if (declId is { } id)
                session.UnsupportedCommentDropDeclIds.TryAdd(description, id.Canonical);
        }
    }

    /// <summary>
    /// Records a Swift type that degraded to bare <c>object</c> with no <c>[UnsupportedSwiftType]</c>
    /// marker (Finding 53) — e.g. an existential the resolver could not project at a closure
    /// parameter/return position. Surfaced as one loud SWIFTBIND026 per distinct type. No-op outside
    /// an active report session.
    /// </summary>
    public static void RecordObjectDegradation(string swiftType)
    {
        var session = Current;
        if (session == null || string.IsNullOrEmpty(swiftType))
            return;

        lock (session.Sync)
        {
            session.ObjectDegradationEntries.Add(swiftType);
        }
    }

    /// <summary>
    /// Records an Apple-framework reference type that was bridged to its ObjC class purely by the
    /// naming-convention heuristic (<see cref="MarshallingHelpers.IsObjCPrefixBridgeCandidate"/>) —
    /// i.e. it had NO database record and was recognized as an ObjC class by module + prefix alone
    /// (F10 Stage 20). Unlike SWIFTBIND025/026 this is a SUCCESSFUL bridge, not a degradation, so it
    /// is recorded for observability — it surfaces under <c>objcPrefixBridges</c> in
    /// binding-report.json — but is NOT emitted as a loud per-type warning, since the heuristic is
    /// correct and ubiquitous (every <c>UIImage?</c>/<c>NSURL?</c>) and a warning would cry wolf.
    /// No-op outside an active report session.
    /// </summary>
    public static void RecordObjCPrefixBridge(string swiftType)
    {
        var session = Current;
        if (session == null || string.IsNullOrEmpty(swiftType))
            return;

        lock (session.Sync)
        {
            session.ObjCPrefixBridgeEntries.Add(swiftType);
        }
    }

    private static (int totalTypes, int totalMembers) CalculateTotals(ModuleDecl moduleDecl)
    {
        var totalTypes = 0;
        var totalMembers = moduleDecl.Methods.Where(m => !m.IsAccessor).Select(m => m.Name).Distinct().Count()
                        + moduleDecl.Properties.Select(p => p.Name).Distinct().Count()
                        + moduleDecl.Operators.Select(o => o.Name).Distinct().Count();

        // moduleDecl.Types already includes ProtocolDecl instances (ProtocolDecl : TypeDecl),
        // so we don't separately iterate moduleDecl.Protocols to avoid double-counting.
        foreach (var typeDecl in moduleDecl.Types)
            CountTypeAndMembers(typeDecl, ref totalTypes, ref totalMembers);

        return (totalTypes, totalMembers);
    }

    private static void CountTypeAndMembers(TypeDecl typeDecl, ref int totalTypes, ref int totalMembers)
    {
        totalTypes++;
        // Count distinct member names per kind. Legacy callers (those still
        // using the (kind, name, containingDecl) overloads) collapse overloads
        // under the coarse identity; this distinct-name count keeps the
        // totals comparable to those legacy emitted/skipped counts. Decl-aware
        // callers populate per-overload identities — for those paths the
        // emitted/skipped counts can exceed the totals reported here, which
        // is the expected outcome of the overload-stable identity fix.
        // Protocol subscripts are all recorded under the single name "subscript",
        // so overloads share one HashSet key when invoked through the legacy path.
        totalMembers += typeDecl.Methods.Where(m => !m.IsAccessor).Select(m => m.Name).Distinct().Count()
                      + typeDecl.Properties.Select(p => p.Name).Distinct().Count()
                      + typeDecl.Operators.Select(o => o.Name).Distinct().Count()
                      + (typeDecl is ProtocolDecl && typeDecl.Subscripts.Count > 0 ? 1 : 0);

        // Protocol nested types are not currently emitted by ProtocolHandler.
        if (typeDecl is ProtocolDecl)
            return;

        foreach (var nestedType in typeDecl.Types)
        {
            CountTypeAndMembers(nestedType, ref totalTypes, ref totalMembers);
        }
    }

    /// <summary>
    /// The declaring type whose suppression a member row is being attributed to, together with the
    /// one fact that decides the row's tier: whether that type was public surface at all.
    /// </summary>
    private readonly record struct SuppressedParentType(string QualifiedName, SkipReason Reason, bool NeverPublic);

    /// <summary>
    /// Name-level key for "this member already has an accounting event". Coarser than
    /// <see cref="MemberDiagnosticIdentity"/> on purpose: emitted and skipped rows are recorded
    /// through a mix of per-overload (decl-aware) and per-name (legacy) entry points, so matching on
    /// the full identity would miss an overload-keyed row and re-record the member. The totals this
    /// reconciliation closes against are themselves per-name, so per-name is also the right grain.
    /// </summary>
    private readonly record struct MemberNameKey(string Module, string DeclPath, BindingItemKind Kind, string BaseName);

    /// <summary>
    /// Accounts for every member the emission walk never reached because the type declaring it was
    /// suppressed as a whole. Whole-type suppression short-circuits before the member loop at every
    /// site that records one (SwiftUI <c>View</c>, <c>@_spi</c>, underscore-internal,
    /// supplement-owned, emitter-faulted, missing-handler, and the shared
    /// <c>TypeSkipConditions</c> set), so those members are counted in
    /// <see cref="BindingReport.TotalMembers"/> yet recorded as neither emitted nor skipped —
    /// invisible to every roll-up computed from the skip list, and most invisible exactly where
    /// suppression removes the most surface.
    /// </summary>
    /// <remarks>
    /// Runs at completion, after every emitted/skipped fact is settled, so a row is added only where
    /// nothing else claimed the member. Purely additive to the report — no emission decision reads
    /// any of this state by the time it runs.
    /// </remarks>
    private static void ReconcileSuppressedParentMembers(ReportSession session)
    {
        if (session.SkippedTypeKeys.Count == 0)
            return;

        var accounted = BuildAccountedMemberKeys(session);
        foreach (var typeDecl in session.Module.Types)
            ReconcileType(session, typeDecl, accounted, suppressedBy: null);
    }

    /// <summary>
    /// Every member that already has an accounting event, at the per-name grain described on
    /// <see cref="MemberNameKey"/>. Synthesized members count as accounted: a synthesized member has
    /// a C# surface, so recording it as lost would be false.
    /// </summary>
    private static HashSet<MemberNameKey> BuildAccountedMemberKeys(ReportSession session)
    {
        var accounted = new HashSet<MemberNameKey>();
        foreach (var identity in session.EmittedMemberIdentities)
            accounted.Add(KeyOf(identity));
        foreach (var identity in session.SkippedMemberIdentities)
            accounted.Add(KeyOf(identity));
        foreach (var identity in session.SynthesizedMemberIdentities)
            accounted.Add(KeyOf(identity));
        return accounted;
    }

    private static MemberNameKey KeyOf(MemberDiagnosticIdentity identity) =>
        new(identity.Module ?? string.Empty, identity.DeclPath ?? string.Empty, identity.Kind, identity.BaseName ?? string.Empty);

    /// <summary>
    /// Walks the declaration tree exactly the way <see cref="CountTypeAndMembers"/> does — same
    /// nesting rule, so the reconciliation cannot visit a type the totals did not count, or miss one
    /// they did.
    /// </summary>
    private static void ReconcileType(
        ReportSession session,
        TypeDecl typeDecl,
        HashSet<MemberNameKey> accounted,
        SuppressedParentType? suppressedBy)
    {
        var key = GetTypeKey(typeDecl);
        if (session.SkippedTypeReasons.TryGetValue(key, out var ownReason))
        {
            // A type's own suppression is a more precise attribution for its members than an
            // ancestor's, so it supersedes any inherited one — but only the attribution. Visibility
            // does not come back: a type nested inside a never-public one is itself unreachable from
            // outside the module whatever its own skip reason says, so the never-public verdict is
            // sticky down the chain. Recomputing it from the nested reason alone would route those
            // members to a structural loss and report public surface that never existed.
            var neverPublic = suppressedBy is { NeverPublic: true }
                || SkipDispositionClassifier.Classify(ownReason) == SkipDisposition.ExpectedNonPublic;
            suppressedBy = new SuppressedParentType(key, ownReason, neverPublic);
        }

        if (suppressedBy is { } parent)
            RecordUnaccountedMembers(session, typeDecl, accounted, parent);

        // Protocol nested types are neither emitted nor counted in the totals; mirror that here.
        if (typeDecl is ProtocolDecl)
            return;

        foreach (var nested in typeDecl.Types)
            ReconcileType(session, nested, accounted, suppressedBy);
    }

    /// <summary>
    /// Adds one skip row per counted member of <paramref name="typeDecl"/> that nothing else claimed.
    /// The enumeration mirrors <see cref="CountTypeAndMembers"/> kind for kind, including its
    /// distinct-name collapse, so a fully suppressed type contributes exactly as many rows as it
    /// contributed to <see cref="BindingReport.TotalMembers"/>.
    /// </summary>
    private static void RecordUnaccountedMembers(
        ReportSession session,
        TypeDecl typeDecl,
        HashSet<MemberNameKey> accounted,
        SuppressedParentType parent)
    {
        // A supplement-owned type ships with the supplement package as a value-witness handle; its
        // members ship there only when the supplement's hand-written sources project them, which its
        // manifest entry records by Swift printed name. A projected member inherits the type's reason
        // — and with it the loss exemption keyed on that reason — and the supplement wording, so
        // surface that exists in the supplement is not counted as lost. Any other member exists in no
        // package: it stays a parent-suppressed loss whose token names the supplement as the place the
        // gap closes. Only the TYPE being reconciled is consulted: a nested type inheriting the
        // suppression from a supplement-owned ancestor has no entry, so all its members are losses.
        // A never-public chain keeps the generic reason and wording: those members were never
        // consumer-visible and must stay on the ExpectedNonPublic tier its token selects.
        var supplementOwned = parent is { Reason: SkipReason.OwnedByAppleSupplement, NeverPublic: false };
        var projected = supplementOwned
            ? AppleSupplementResolver.ProjectedMembers(GetTypeKey(typeDecl))
            : NoProjectedMembers;
        var suppressedDetails = SuppressedParentSkipCause.Format(parent.QualifiedName, parent.Reason, parent.NeverPublic);
        var projectedDetails = SuppressedParentSkipCause.FormatSupplementOwned(parent.QualifiedName);
        var unprojectedDetails = SuppressedParentSkipCause.FormatSupplementUnprojected(parent.QualifiedName);

        // An unprojected supplement member keeps the parent-suppressed reason but not its generic
        // advice: the declaring type's own row says the supplement ships it, so there is nothing to
        // act on there.
        (SkipReason Reason, string Details, string? Workaround) Attribution(bool isProjected) =>
            !supplementOwned ? (SkipReason.ParentTypeSuppressed, suppressedDetails, null)
            : isProjected ? (SkipReason.OwnedByAppleSupplement, projectedDetails, null)
            : (SkipReason.ParentTypeSuppressed, unprojectedDetails, SupplementUnprojectedWorkaround);

        // One row per distinct name (the totals' collapse), so the row is projected only when every
        // overload sharing the name is: one unprojected overload is a loss the row has to report.
        foreach (var group in typeDecl.Methods.Where(m => !m.IsAccessor).GroupBy(m => m.Name, StringComparer.Ordinal))
        {
            var method = group.First();
            var (reason, details, workaround) = Attribution(group.All(m => projected.Contains(SwiftPrintedName(m))));
            TryRecordUnaccountedMember(session, accounted, BindingItemKind.Method, method.Name, typeDecl, reason, details, method.Position, workaround);
        }

        foreach (var property in typeDecl.Properties.DistinctBy(p => p.Name, StringComparer.Ordinal))
        {
            var (reason, details, workaround) = Attribution(projected.Contains(property.Name));
            TryRecordUnaccountedMember(session, accounted, BindingItemKind.Property, property.Name, typeDecl, reason, details, property.Position, workaround);
        }

        // Operators and subscripts are never projected by the supplement's hand-written sources.
        var (memberReason, memberDetails, memberWorkaround) = Attribution(isProjected: false);

        foreach (var op in typeDecl.Operators.DistinctBy(o => o.Name, StringComparer.Ordinal))
        {
            // An operator is recorded under its SYMBOL by the decl-aware path but counted under its
            // declaration NAME, so both spellings have to be checked before calling it unaccounted.
            if (accounted.Contains(KeyFor(BindingItemKind.Operator, op.OperatorSymbol, typeDecl)))
                continue;
            TryRecordUnaccountedMember(
                session, accounted, BindingItemKind.Operator, op.Name, typeDecl, memberReason, memberDetails, op.Position, memberWorkaround);
        }

        // The totals give a protocol's whole subscript family a single slot regardless of overload
        // count, so this contributes at most one row for it.
        if (typeDecl is ProtocolDecl && typeDecl.Subscripts.Count > 0)
        {
            var subscript = typeDecl.Subscripts[0];
            TryRecordUnaccountedMember(
                session, accounted, BindingItemKind.Subscript, subscript.Name, typeDecl, memberReason, memberDetails, subscript.Position,
                memberWorkaround);
        }
    }

    private static void TryRecordUnaccountedMember(
        ReportSession session,
        HashSet<MemberNameKey> accounted,
        BindingItemKind kind,
        string name,
        TypeDecl typeDecl,
        SkipReason reason,
        string details,
        SourcePosition? position,
        string? workaround)
    {
        // Add() doubles as the guard: false means the member is already emitted, already skipped, or
        // already recorded by this pass.
        if (!accounted.Add(KeyFor(kind, name, typeDecl)))
            return;

        RecordMemberSkippedInternal(
            MemberDiagnosticIdentity.FromMember(kind, name, typeDecl),
            name,
            typeDecl,
            reason,
            details,
            position,
            workaround: workaround);
    }

    private static readonly IReadOnlySet<string> NoProjectedMembers = new HashSet<string>(StringComparer.Ordinal);

    private const string SupplementUnprojectedWorkaround =
        "The Apple supplement ships the declaring type as a value-witness handle but does not project this member. " +
        "Call it from a Swift wrapper you own, or ask for it to be projected in the supplement.";

    /// <summary>
    /// A method's Swift printed name (<c>init(rawRepresentation:)</c>, <c>sign(for:)</c>,
    /// <c>reset()</c>), the spelling the Apple supplement manifest records projected members by.
    /// </summary>
    internal static string SwiftPrintedName(MethodDecl method)
    {
        var labels = method.CSSignature
            .Skip(1) // the first entry is the return type
            .Select(arg =>
            {
                var label = NameProvider.RecoverSwiftArgumentLabel(arg);
                return string.IsNullOrEmpty(label) || label == "_" || SwiftBuilder.IsAutoGeneratedArgName(label)
                    ? "_:"
                    : label + ":";
            });
        return $"{method.Name}({string.Concat(labels)})";
    }

    private static MemberNameKey KeyFor(BindingItemKind kind, string name, TypeDecl typeDecl) =>
        KeyOf(MemberDiagnosticIdentity.FromMember(kind, name, typeDecl));

    private static string GetTypeKey(TypeDecl typeDecl) =>
        typeDecl.SwiftTypeName.ModuleQualifiedName;

    /// <summary>
    /// Computes <see cref="BindingReport.ClosureOrphanShellTypeCount"/>: emitted types that a
    /// closure-tombstoned member's signature named and that have no callable member of their own.
    /// </summary>
    /// <remarks>
    /// "Callable" is every emitted member of the type EXCEPT those matching a
    /// <c>ClosureParamTombstone</c> wrap row on the same type — a tombstone is a declaration that
    /// throws on every call, so counting it as surface would hide exactly the shells this is looking
    /// for. The match is by (kind, name) rather than full identity because a tombstoned member is
    /// recorded twice under two identity grains (coarse from the wrap, parameter-aware from the
    /// emit), and (kind, name) is the only key both share. The cost of that grain: a type where one
    /// overload is tombstoned and a same-named sibling is not reads as having no callable surface
    /// from that name — visible in <see cref="BindingReport.ClosureOrphanShellTypes"/>, which is why
    /// the names ship alongside the count.
    /// </remarks>
    private static void ComputeClosureOrphanShellTypes(ReportSession session, BindingReport report)
    {
        if (session.ClosureTombstoneReferencedTypeKeys.Count == 0)
            return;

        var tombstonedMembers = new HashSet<(string ContainingType, BindingItemKind Kind, string Name)>(
            session.ClosureTombstonedMembers);
        foreach (var wrapped in report.WrappedItems)
        {
            if (wrapped.WrapperKind == ClosureParamTombstoneWrapperKind && wrapped.ContainingType is { } owner)
                tombstonedMembers.Add((owner, wrapped.Kind, wrapped.Name));
        }

        var typesWithCallableMembers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var identity in session.EmittedMemberIdentities)
        {
            if (string.IsNullOrEmpty(identity.DeclPath))
                continue;
            // Rebuilt the same way SwiftTypeName.ModuleQualifiedName composes it, which is what both
            // EmittedTypeKeys and the referenced-type set are keyed by.
            var typeKey = $"{identity.Module}.{identity.DeclPath}";
            if (tombstonedMembers.Contains((typeKey, identity.Kind, identity.BaseName)))
                continue;
            typesWithCallableMembers.Add(typeKey);
        }

        var orphans = session.ClosureTombstoneReferencedTypeKeys
            .Where(key => session.EmittedTypeKeys.Contains(key) && !typesWithCallableMembers.Contains(key))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();

        report.ClosureOrphanShellTypes.AddRange(orphans);
        report.ClosureOrphanShellTypeCount = orphans.Count;
    }

    /// <summary>
    /// The <see cref="WrappedItem.WrapperKind"/> the closure-parameter tombstone path records (SB0005).
    /// Shared with the emitter side so the orphan-shell join can't drift from the producer.
    /// </summary>
    public const string ClosureParamTombstoneWrapperKind = "ClosureParamTombstone";

    /// <summary>
    /// Name stems that a library's own entry points overwhelmingly start with. Matched as a
    /// case-insensitive prefix on the emitted C# name.
    /// </summary>
    private static readonly string[] EntryPointVerbs =
    {
        "Authenticate", "Begin", "Configure", "Connect", "Create", "Fetch", "Initialize", "Load",
        "Login", "LogIn", "Open", "Present", "Request", "Run", "Setup", "Show", "Start",
    };

    /// <summary>
    /// Suffixes that mark a type as a library's front door rather than one of its data shapes.
    /// </summary>
    private static readonly string[] EntryPointTypeSuffixes =
    {
        "Client", "Controller", "Kit", "Manager", "SDK", "Service", "Session", "View",
    };

    /// <summary>
    /// Ranks the safety-marked surface so a reader can tell a footnote from a broken library.
    ///
    /// <para>A count of markers says nothing about severity: the same marker is trivia on a leaf
    /// convenience overload and fatal on the one method a library is used through. The score below
    /// approximates "is this a way in", using only facts already recorded during emission. It is
    /// report-only — nothing consumes it to decide what to emit — and every contributing signal is
    /// written out beside the number so a reader can disagree with it.</para>
    /// </summary>
    private static void ComputeDegradedSurface(ReportSession session, BindingReport report)
    {
        if (session.SafetyMarkedMembers.Count == 0)
            return;

        // Base names that are still reachable on each type through some OTHER member: an emitted
        // member of the same Swift base name that is not itself marked. Keyed exactly as the
        // emitted-identity set is, so this is a declaration match rather than a name-string guess.
        var markedIdentities = session.SafetyMarkedMembers.Values.Select(r => r.Identity).ToHashSet();
        var alternativesAvailable = new HashSet<(string DeclPath, string BaseName)>();
        foreach (var identity in session.EmittedMemberIdentities)
        {
            if (!markedIdentities.Contains(identity))
                alternativesAvailable.Add((identity.DeclPath, identity.BaseName));
        }

        var summary = new DegradedSurfaceSummary { Total = session.SafetyMarkedMembers.Count };

        foreach (var record in session.SafetyMarkedMembers.Values)
        {
            var item = record.Item;
            ScoreProminence(item, record.Identity, alternativesAvailable);

            summary.ByDiagnosticId[item.DiagnosticId] =
                summary.ByDiagnosticId.GetValueOrDefault(item.DiagnosticId) + 1;
            if (item.WrapperReason is { } reason)
                summary.ByWrapperReason[reason] = summary.ByWrapperReason.GetValueOrDefault(reason) + 1;
        }

        // The full list always ships; the ranking below orders it rather than trimming it, so a
        // reader who distrusts the heuristic still has every row.
        report.DegradedMembers.AddRange(session.SafetyMarkedMembers.Values
            .Select(r => r.Item)
            .OrderByDescending(m => m.ProminenceScore)
            .ThenBy(m => m.ContainingType ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(m => m.Name, StringComparer.Ordinal));

        // A member the library itself already tells consumers not to call is not a headline, however
        // it scores, and a zero-or-below score means no signal fired at all.
        summary.TopDegradedMembers.AddRange(report.DegradedMembers
            .Where(m => !m.IsDeprecated && m.ProminenceScore > 0)
            .Take(TopDegradedMemberCount));

        report.DegradedSurface = summary;
    }

    /// <summary>
    /// How many rows the ranked section highlights. The full list is always present. Shared with the
    /// manifest projection, which rebuilds the same section after co-gating shrinks the list.
    /// </summary>
    internal const int TopDegradedMemberCount = 10;

    private static void ScoreProminence(
        DegradedMemberItem item,
        MemberDiagnosticIdentity identity,
        HashSet<(string DeclPath, string BaseName)> alternativesAvailable)
    {
        var score = 0;

        // The strongest signal by design. A marker on one of several same-named overloads leaves a
        // working call; a marker where nothing else answers to that name removes the capability.
        if (!alternativesAvailable.Contains((identity.DeclPath, identity.BaseName)))
        {
            score += 3;
            item.ProminenceFactors.Add("no unmarked member of the same name on this type");
        }

        if (EntryPointVerbs.Any(verb => item.Name.StartsWith(verb, StringComparison.OrdinalIgnoreCase)))
        {
            score += 2;
            item.ProminenceFactors.Add("name reads as an entry point");
        }

        if (item.ContainingType is { } containingType && LooksLikeEntryPointType(containingType))
        {
            score += 2;
            item.ProminenceFactors.Add("declared on a type that reads as a front door");
        }

        if (item.IsStatic)
        {
            score += 1;
            item.ProminenceFactors.Add("static, so it is reachable without constructing anything");
        }

        if (item.IsDeprecated)
        {
            score -= 2;
            item.ProminenceFactors.Add("already deprecated by the library");
        }

        item.ProminenceScore = score;
    }

    private static bool LooksLikeEntryPointType(string containingType)
    {
        var simpleName = containingType[(containingType.LastIndexOf('.') + 1)..];
        return EntryPointTypeSuffixes.Any(suffix =>
            simpleName.EndsWith(suffix, StringComparison.Ordinal) && simpleName.Length > suffix.Length);
    }

    private static void ComputePerKindCounts(ReportSession session, BindingReport report)
    {
        foreach (var identity in session.EmittedMemberIdentities)
        {
            report.EmittedMembersByKind[identity.Kind] = report.EmittedMembersByKind.GetValueOrDefault(identity.Kind) + 1;
        }
        foreach (var identity in session.SkippedMemberIdentities)
        {
            report.SkippedMembersByKind[identity.Kind] = report.SkippedMembersByKind.GetValueOrDefault(identity.Kind) + 1;
        }
    }

    private static BridgeSummary ComputeBridgeSummary(BindingReport report)
    {
        var views = report.BridgedViews;
        var generated = views.Count(v => v.BridgeStatus == "Generated");
        var template = views.Count(v => v.BridgeStatus == "TemplatePending");
        var hintSkipped = views.Count(v => v.BridgeStatus == "HintSkipped");
        var skipped = views.Count(v => v.BridgeStatus == "Skipped");
        var total = views.Count;

        return new BridgeSummary
        {
            TotalViews = total,
            Generated = generated,
            Template = template,
            HintSkipped = hintSkipped,
            Skipped = skipped,
            GeneratedPercent = total > 0 ? Math.Round(100.0 * generated / total, 1) : 0,
        };
    }

    private static string? GetContainingTypeName(BaseDecl? containingDecl) =>
        containingDecl switch
        {
            TypeDecl typeDecl => typeDecl.SwiftTypeName.ModuleQualifiedName,
            ModuleDecl moduleDecl => moduleDecl.Name,
            null => null,
            _ => containingDecl.Name
        };
}
