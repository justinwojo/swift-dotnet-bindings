// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

public class ReportCollectorTests
{
    [Fact]
    public void RecordTypeSkipped_AfterRecordTypeEmitted_IsSilentlySuppressed()
    {
        // Regression: ReportCollector.RecordTypeSkipped silently bails out when
        // the type is already in EmittedTypeKeys (RecordTypeEmitted -> ... -> RecordTypeSkipped
        // is a no-op). Handlers therefore MUST call any "skip gate" check BEFORE
        // RecordTypeEmitted, otherwise skipped types are double-counted as emitted and
        // never make it onto the SkippedItems list.
        //
        // This test pins the suppression behaviour so any future change to RecordTypeSkipped
        // is forced to also revisit handler ordering. The fix on the handler side lives in
        // ClassHandler / FrozenStructHandler / NonFrozenStructHandler / EnumHandler, where
        // TypeMetadataAccessorSkipGate.ShouldSkip now runs before RecordTypeEmitted.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeEmitted(classDecl);
        // Subsequent skip is suppressed because the type is already in EmittedTypeKeys.
        ReportCollector.RecordTypeSkipped(classDecl, SkipReason.UnsupportedType, "should be suppressed");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Equal(1, report!.EmittedTypes);
        Assert.Equal(0, report.SkippedTypes);
        Assert.Empty(report.SkippedItems);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordObjCPrefixBridge_FlowsOntoReport_SortedAndDeduped()
    {
        // F10 Stage 20: an ObjC-prefix bridge guess (a SUCCESSFUL heuristic bridge, not a
        // degradation) is recorded for observability. Distinct entries flow onto the report sorted;
        // duplicates collapse. No loud diagnostic is emitted for these — unlike SWIFTBIND025/026.
        var moduleDecl = CreateModuleDecl();

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordObjCPrefixBridge("UIKit.UIImage");
        ReportCollector.RecordObjCPrefixBridge("Foundation.NSURL");
        ReportCollector.RecordObjCPrefixBridge("UIKit.UIImage"); // duplicate collapses

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Equal(new[] { "Foundation.NSURL", "UIKit.UIImage" }, report!.ObjCPrefixBridges);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordObjCPrefixBridge_OutsideSession_IsNoOp()
    {
        // No active report session: the record is silently dropped, mirroring RecordObjectDegradation.
        ReportCollector.Reset();
        ReportCollector.RecordObjCPrefixBridge("UIKit.UIImage");

        var moduleDecl = CreateModuleDecl();
        ReportCollector.Start(moduleDecl);
        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Empty(report!.ObjCPrefixBridges);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordTypeSkipped_BeforeRecordTypeEmitted_TakesPrecedence()
    {
        // Mirror of the test above: when ShouldSkip runs FIRST (the new handler ordering),
        // the skip is recorded correctly and the subsequent RecordTypeEmitted call is itself
        // suppressed by the skip-set. This is the path the handlers should hit with the
        // correct ordering; if a handler regresses to recording emit before checking the gate,
        // the test above will fire but this one will keep passing — the asymmetry is the
        // signal that a regression is in the handler, not in the collector.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeSkipped(classDecl, SkipReason.UnsupportedType, "skip wins");
        // Subsequent RecordTypeEmitted is suppressed because SkippedTypeKeys already contains the key.
        ReportCollector.RecordTypeEmitted(classDecl);

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Equal(0, report!.EmittedTypes);
        Assert.Equal(1, report.SkippedTypes);
        // One row for the type itself, plus one per member the suppression meant was never
        // enumerated (Loader.State, Loader.Fetch, and Loader.Payload.Read under the suppressed
        // parent) — those members are counted in TotalMembers, so leaving them unrecorded would
        // make the report claim less was lost than actually was.
        Assert.Single(report.SkippedItems, i => i.Kind == BindingItemKind.Type);
        Assert.Equal(3, report.SkippedItems.Count(i => i.Reason == SkipReason.ParentTypeSuppressed));

        ReportCollector.Reset();
    }

    [Fact]
    public void StartAndComplete_ComputesTotalsAndRecordedCounts()
    {
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var nestedStruct = (StructDecl)classDecl.Types[0];
        var protocolDecl = moduleDecl.Protocols[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeEmitted(classDecl);
        ReportCollector.RecordTypeSkipped(nestedStruct, SkipReason.UnsupportedType, "test");
        ReportCollector.RecordTypeEmitted(protocolDecl);
        ReportCollector.RecordMemberEmitted(BindingItemKind.Method, "Fetch", classDecl);
        ReportCollector.RecordMemberSkipped(BindingItemKind.Property, "State", classDecl, SkipReason.AnyTypeFallback, "test");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Equal("TestModule", report.ModuleName);
        Assert.Equal(3, report.TotalTypes);
        Assert.Equal(6, report.TotalMembers);
        Assert.Equal(2, report.EmittedTypes);
        Assert.Equal(1, report.SkippedTypes);
        Assert.Equal(1, report.EmittedMembers);
        // State (recorded directly) plus Payload.Read, which is only reachable through the
        // suppressed nested struct and so is accounted for against that suppression.
        Assert.Equal(2, report.SkippedMembers);
        Assert.Equal(0, report.SynthesizedMembers);
        Assert.Equal(3, report.SkippedItems.Count);

        ReportCollector.Reset();
    }

    // ==================== Dropped conformances ====================

    [Fact]
    public void RecordConformanceDropped_AddsARowNamingTheProtocolAndTheConformingType()
    {
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeEmitted(classDecl);
        ReportCollector.RecordConformanceDropped(classDecl, "IThing", "first unmet requirement: method 'DoWork' — no matching method");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);

        var row = Assert.Single(
            report!.SkippedItems, i => i.Reason == SkipReason.ConformanceNotFullyImplementable);
        Assert.Equal("IThing", row.Name);
        Assert.Equal("TestModule.Loader", row.ContainingType);
        Assert.Contains("DoWork", row.Details);
        Assert.NotNull(row.RecommendedWorkaround);
        // The type is emitted, so the row must not make it look skipped.
        Assert.Equal(0, report.SkippedTypes);
        Assert.Equal(1, report.EmittedTypes);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordConformanceDropped_SameConformanceTwice_RecordsOneRow()
    {
        // The same conformance is evaluated from several emission paths; each is entitled to report.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordConformanceDropped(classDecl, "IThing", "first path");
        ReportCollector.RecordConformanceDropped(classDecl, "IThing", "second path");
        ReportCollector.RecordConformanceDropped(classDecl, "IOther", "a different protocol");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);

        var rows = report!.SkippedItems
            .Where(i => i.Reason == SkipReason.ConformanceNotFullyImplementable)
            .ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal("first path", rows.Single(r => r.Name == "IThing").Details);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordConformanceDropped_TriagesAsAKnownLimitationRatherThanForReview()
    {
        // A dropped conformance is explained, so it must not land in the "the tool cannot explain
        // this" review list — that list is asserted empty by the partial-success product gate.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordConformanceDropped(classDecl, "IThing", "first unmet requirement: method 'DoWork'");
        var report = ReportCollector.Complete();
        Assert.NotNull(report);

        var triage = SkipTriageBuilder.Build(report!.SkippedItems);
        Assert.Equal(0, triage.ReviewCount);
        Assert.Equal(1, triage.ByReason[nameof(SkipReason.ConformanceNotFullyImplementable)]);

        ReportCollector.Reset();
    }

    // ==================== Degraded (declared-but-limited) members ====================

    [Fact]
    public void RecordMemberDegraded_RecordsARowWithoutMovingTheEmittedOrSkippedCounts()
    {
        // The member IS emitted — the row exists so the degradation is countable, not to claim the
        // declaration is missing. Emitted/skipped member counts must stay exactly as emission left them.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var method = classDecl.Methods[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberEmitted(method, classDecl);
        ReportCollector.RecordMemberDegraded(
            method, classDecl, SkipReason.ProtocolWitnessNotDispatchable, "method is not dispatchable via witness table");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);

        Assert.Equal(1, report!.EmittedMembers);
        Assert.Equal(0, report.SkippedMembers);
        var row = Assert.Single(
            report.SkippedItems, i => i.Reason == SkipReason.ProtocolWitnessNotDispatchable);
        Assert.Equal("Fetch", row.Name);
        Assert.Equal(BindingItemKind.Method, row.Kind);
        Assert.Contains("witness table", row.Details);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordMemberDegraded_IsExcludedFromPublicSurfaceLost()
    {
        // The C# declaration was written; counting it as lost surface would report provided API as
        // missing. DeclaredButDegradedCount is what makes that subtraction visible.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var method = classDecl.Methods[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberEmitted(method, classDecl);
        ReportCollector.RecordMemberDegraded(
            method, classDecl, SkipReason.ProtocolWitnessNotDispatchable, "not dispatchable");
        var report = ReportCollector.Complete();
        Assert.NotNull(report);

        var triage = SkipTriageBuilder.Build(report!.SkippedItems);
        Assert.Equal(1, triage.DeclaredButDegradedCount);
        Assert.Equal(triage.Total - 1, triage.PublicSurfaceLost);
        Assert.DoesNotContain(report.SkippedItems, SkipAttributionLinker.IsLoss);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordMemberDegraded_SameMemberAndReasonTwice_RecordsOneRow()
    {
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var method = classDecl.Methods[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberDegraded(method, classDecl, SkipReason.ProtocolWitnessNotDispatchable, "once");
        ReportCollector.RecordMemberDegraded(method, classDecl, SkipReason.ProtocolWitnessNotDispatchable, "twice");
        var report = ReportCollector.Complete();
        Assert.NotNull(report);

        Assert.Single(report!.SkippedItems, i => i.Reason == SkipReason.ProtocolWitnessNotDispatchable);

        ReportCollector.Reset();
    }

    [Fact]
    public void PropertyWrapperDeclinedDirectPInvoke_NamesTheFallThroughWithoutClaimingALoss()
    {
        // A WrapperEligibility rejection on a property does NOT drop the property: emission falls
        // through to a direct CallConvSwift P/Invoke. Before this row existed the rejection showed
        // up only as an anonymous count in the emission histogram, so a reader of binding-report.json
        // could not tell WHICH property took the unwrapped path. The row makes it named — while
        // staying out of every count that measures lost surface, because nothing was lost.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var property = classDecl.Properties[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberEmitted(property, AccessorKind.None, classDecl);
        ReportCollector.RecordMemberDegraded(
            property, classDecl, SkipReason.PropertyWrapperDeclinedDirectPInvoke,
            "SWIFTBIND107: throwing property getter takes the direct CallConvSwift path");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);

        Assert.Equal(1, report!.EmittedMembers);
        Assert.Equal(0, report.SkippedMembers);

        var row = Assert.Single(
            report.SkippedItems, i => i.Reason == SkipReason.PropertyWrapperDeclinedDirectPInvoke);
        Assert.Equal("State", row.Name);
        Assert.Equal(BindingItemKind.Property, row.Kind);
        Assert.Contains("SWIFTBIND107", row.Details);

        var triage = SkipTriageBuilder.Build(report.SkippedItems);
        Assert.Equal(1, triage.DeclaredButDegradedCount);
        Assert.Equal(triage.Total - 1, triage.PublicSurfaceLost);
        Assert.Equal(0, triage.ReviewCount);
        Assert.DoesNotContain(report.SkippedItems, SkipAttributionLinker.IsLoss);

        ReportCollector.Reset();
    }

    // ==================== Orphan closure shells ====================

    [Fact]
    public void ClosureOrphanShells_TypeWhoseOnlyMemberIsTombstoned_IsReported()
    {
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var method = classDecl.Methods[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeEmitted(classDecl);
        ReportCollector.RecordMemberEmitted(method, classDecl);
        ReportCollector.RecordMemberWrapped(
            BindingItemKind.Method, method.Name, method.MangledName, classDecl,
            ReportCollector.ClosureParamTombstoneWrapperKind, "tombstoned");
        ReportCollector.RecordClosureTombstoneTypeReferences(new[] { "TestModule.Loader" });

        var report = ReportCollector.Complete();
        Assert.NotNull(report);

        Assert.Equal(1, report!.ClosureOrphanShellTypeCount);
        Assert.Equal(new[] { "TestModule.Loader" }, report.ClosureOrphanShellTypes);

        ReportCollector.Reset();
    }

    [Fact]
    public void ClosureParamTombstone_IsReportedSkippedNotBound()
    {
        // A tombstone is declared but throws on every call: it is a skip with its own reason and
        // details, never a wrapped (bound) member, and it still counts as no callable surface for
        // the orphan-shell computation.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var method = classDecl.Methods[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeEmitted(classDecl);
        ReportCollector.RecordClosureParamTombstone(method);
        ReportCollector.RecordClosureTombstoneTypeReferences(new[] { "TestModule.Loader" });

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Empty(report!.WrappedItems);
        Assert.Equal(0, report.EmittedMembers);
        Assert.Equal(1, report.SkippedMembers);
        var row = Assert.Single(report.SkippedItems);
        Assert.Equal(SkipReason.UnsupportedClosure, row.Reason);
        Assert.Equal(ReportCollector.ClosureParamTombstoneDetails, row.Details);
        Assert.Equal(new[] { "TestModule.Loader" }, report.ClosureOrphanShellTypes);

        ReportCollector.Reset();
    }

    [Fact]
    public void ClosureOrphanShells_TypeWithAnUntombstonedMember_IsNotReported()
    {
        // One callable member is enough: the type is reachable surface, not a shell.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var tombstoned = classDecl.Methods[0];
        var callable = classDecl.Properties[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeEmitted(classDecl);
        ReportCollector.RecordMemberEmitted(tombstoned, classDecl);
        ReportCollector.RecordMemberEmitted(callable, AccessorKind.None, classDecl);
        ReportCollector.RecordMemberWrapped(
            BindingItemKind.Method, tombstoned.Name, tombstoned.MangledName, classDecl,
            ReportCollector.ClosureParamTombstoneWrapperKind, "tombstoned");
        ReportCollector.RecordClosureTombstoneTypeReferences(new[] { "TestModule.Loader" });

        var report = ReportCollector.Complete();
        Assert.NotNull(report);

        Assert.Equal(0, report!.ClosureOrphanShellTypeCount);
        Assert.Empty(report.ClosureOrphanShellTypes);

        ReportCollector.Reset();
    }

    [Fact]
    public void ClosureOrphanShells_TypeThatWasNeverEmitted_IsNotReported()
    {
        // Referenced-but-absent is an ordinary unresolved type, not an orphan shell.
        var moduleDecl = CreateModuleDecl();

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordClosureTombstoneTypeReferences(new[] { "OtherModule.NeverEmitted" });
        var report = ReportCollector.Complete();
        Assert.NotNull(report);

        Assert.Equal(0, report!.ClosureOrphanShellTypeCount);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordClosureTombstoneTypeReferences_FromAMethod_WalksTheWholeSignature()
    {
        // The decl-aware overload is what the tombstone sites call; it has to reach nested positions,
        // not just the top-level parameter types.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var method = CreateMethod("Configure", classDecl);
        method.CSSignature.Add(new ArgumentDecl
        {
            SwiftTypeSpec = new NamedTypeSpec(
                "Swift.Optional", new NamedTypeSpec("TestModule.Loader")),
            Name = "loader",
            PrivateName = "loader",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = classDecl,
            ModuleDecl = moduleDecl
        });

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeEmitted(classDecl);
        ReportCollector.RecordClosureTombstoneTypeReferences(method);
        var report = ReportCollector.Complete();
        Assert.NotNull(report);

        // Loader has no recorded members at all, so the generic argument is picked up and lands as a shell.
        Assert.Contains("TestModule.Loader", report!.ClosureOrphanShellTypes);

        ReportCollector.Reset();
    }

    [Fact]
    public void MixedReport_EmitsCountsTriageWorkaroundsAndWrappedMemberIdentity()
    {
        var module = CreateModuleDecl();
        var type = (ClassDecl)module.Types[0];
        const string initializer = "$s10TestModule6LoaderCACycfc";
        var directory = Directory.CreateTempSubdirectory("swift-bindings-report-").FullName;
        try
        {
            ReportCollector.Start(module);
            ReportCollector.RecordTypeEmitted(type);
            ReportCollector.RecordMemberWrapped(
                BindingItemKind.Method, "init", initializer, type, "ExistentialBypass", "Existential parameter omitted");
            ReportCollector.RecordMemberEmitted(BindingItemKind.Method, "Load", type);
            ReportCollector.RecordMemberEmitted(BindingItemKind.Property, "Name", type);
            ReportCollector.RecordMemberSynthesized(BindingItemKind.Method, "get_value", type);
            ReportCollector.RecordMemberSkipped(BindingItemKind.Method, "Fetch", type, SkipReason.UnsupportedExistential, "protocol detail");
            ReportCollector.RecordMemberSkipped(BindingItemKind.Property, "State", type, SkipReason.AsyncProperty, "async detail");

            var report = ReportCollector.Complete();
            Assert.NotNull(report);
            (string Counter, int Expected, int Actual)[] memberCounts =
            [
                ("emitted", 3, report.EmittedMembers),
                ("skipped", 2, report.SkippedMembers),
                ("synthesized", 1, report.SynthesizedMembers),
                ("methods emitted", 2, report.EmittedMembersByKind[BindingItemKind.Method]),
                ("properties emitted", 1, report.EmittedMembersByKind[BindingItemKind.Property]),
                ("methods skipped", 1, report.SkippedMembersByKind[BindingItemKind.Method]),
                ("properties skipped", 1, report.SkippedMembersByKind[BindingItemKind.Property]),
            ];
            Assert.All(memberCounts, entry => Assert.Equal(entry.Expected, entry.Actual));
            Assert.False(report.EmittedMembersByKind.ContainsKey(BindingItemKind.Operator));
            Assert.Contains("Swift wrapper", Assert.Single(report.SkippedItems, item => item.Name == "Fetch").RecommendedWorkaround);

            var wrapped = Assert.Single(report.WrappedItems);
            Assert.Equal("init", wrapped.Name);
            Assert.Equal(initializer, wrapped.MangledName);
            Assert.Equal("ExistentialBypass", wrapped.WrapperKind);

            var logger = new CapturingLogger();
            ReportEmitter.Emit(report, directory, logger);
            var json = JObject.Parse(File.ReadAllText(Path.Combine(directory, "binding-report.json")));
            Assert.Equal("TestModule", json.Value<string>("ModuleName"));
            var wrappedRow = Assert.Single(Assert.IsType<JArray>(json["WrappedItems"]));
            Assert.Equal(initializer, wrappedRow.Value<string>("MangledName"));
            Assert.Equal("ExistentialBypass", wrappedRow.Value<string>("WrapperKind"));
            var skipped = Assert.IsType<JArray>(json["SkippedItems"]);
            var asyncProperty = Assert.Single(skipped, item => item.Value<string>("Name") == "State");
            Assert.Contains("async method", asyncProperty.Value<string>("RecommendedWorkaround"));
            var triage = SkipTriageBuilder.Build(report.SkippedItems);
            Assert.Equal(2, triage.Total);
            Assert.Equal(2, triage.PublicSurfaceLost);

            var messages = string.Join("\n", logger.Messages);
            Assert.Contains("Binding Generation Summary", messages);
            Assert.Contains("bound", messages);
            Assert.Contains("excluded from C# output", messages);
            Assert.Contains("binding-report.json", messages);
            Assert.Contains("protocol-typed parameter/return not yet projected", messages);
            Assert.Contains("Method", messages);
            Assert.Contains("Property", messages);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
            ReportCollector.Reset();
        }
    }

    [Fact]
    public void RecordMemberWrapped_OverloadedInits_GetDistinctEntries()
    {
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberWrapped(
            BindingItemKind.Method, "init", "$s10TestModule6LoaderCACycfc",
            classDecl, "ExistentialBypass");
        ReportCollector.RecordMemberWrapped(
            BindingItemKind.Method, "init", "$s10TestModule6LoaderCACSi_tcfc",
            classDecl, "ExistentialBypass");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        // Both overloads share the simple key "Method:TestModule.Loader:init"
        Assert.Equal(1, report.EmittedMembers);
        Assert.Equal(2, report.WrappedItems.Count);

        ReportCollector.Reset();
    }

    [Fact]
    public void ReportEmitter_NoSkippedItems_NoReassuranceMessage()
    {
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeEmitted(classDecl);

        var report = ReportCollector.Complete();
        Assert.NotNull(report);

        var outputDir = Path.Combine(Path.GetTempPath(), $"swift-bindings-report-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputDir);

        try
        {
            var logger = new CapturingLogger();
            ReportEmitter.Emit(report, outputDir, logger);
            var allMessages = string.Join("\n", logger.Messages);
            Assert.DoesNotContain("excluded from C# output", allMessages);
        }
        finally
        {
            Directory.Delete(outputDir, true);
            ReportCollector.Reset();
        }
    }

    [Fact]
    public void RecordMemberSkipped_DistinctMethodOverloads_RecordEachAsSeparateSkip()
    {
        // Previously RecordMemberSkipped dedup'd on "Kind:ContainingType:Name"
        // and refused to record any skip beyond the first whenever the same
        // triple was already in the skip-or-emit set, which collapsed all
        // overloads of foo(...) into one entry. After the identity fix, two
        // overloads with the same base name but different parameter signatures
        // must each appear in SkippedItems.
        //
        // Pre-fix behavior would have asserted Single(report.SkippedItems)
        // here — the assertion below would have failed with one entry. That's
        // the regression guard.
        var moduleDecl = TestModelFactory.CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var fooInt = TestModelFactory.CreateMethod(
            "foo",
            parent: classDecl,
            args: new[] { ("_", "Swift.Int") },
            mangledName: "$s10TestModule6LoaderC3fooyySiF");
        var fooString = TestModelFactory.CreateMethod(
            "foo",
            parent: classDecl,
            args: new[] { ("_", "Swift.String") },
            mangledName: "$s10TestModule6LoaderC3fooyySSF");

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(fooInt, SkipReason.UnsupportedSignature, "Int overload skipped");
        ReportCollector.RecordMemberSkipped(fooString, SkipReason.UnsupportedExistential, "String overload skipped");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Equal(2, report!.SkippedMembers);
        Assert.Equal(2, report.SkippedItems.Count);
        // Both overloads share the same display name + containing type — only
        // the reason and details (driven from the per-overload identity) tell
        // them apart in the report list.
        Assert.All(report.SkippedItems, item =>
        {
            Assert.Equal("foo", item.Name);
            Assert.Equal("TestModule.Loader", item.ContainingType);
        });
        Assert.Contains(report.SkippedItems, i => i.Reason == SkipReason.UnsupportedSignature && i.Details == "Int overload skipped");
        Assert.Contains(report.SkippedItems, i => i.Reason == SkipReason.UnsupportedExistential && i.Details == "String overload skipped");

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordMemberSkipped_SameMethodTwice_DedupsToOneEntry()
    {
        // The dedup contract still holds for genuinely-equal skips: calling
        // RecordMemberSkipped twice for the same MethodDecl with the same
        // identity records a single SkippedItems entry. This is the safety
        // check on the M1 identity rewrite — distinguishing overloads must
        // not also un-dedup repeated calls for the same overload.
        var moduleDecl = TestModelFactory.CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var foo = TestModelFactory.CreateMethod(
            "foo",
            parent: classDecl,
            args: new[] { ("_", "Swift.Int") },
            mangledName: "$s10TestModule6LoaderC3fooyySiF");

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(foo, SkipReason.UnsupportedSignature, "first call");
        ReportCollector.RecordMemberSkipped(foo, SkipReason.UnsupportedSignature, "second call should be deduped");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Equal(1, report!.SkippedMembers);
        Assert.Single(report.SkippedItems);
        Assert.Equal("first call", report.SkippedItems[0].Details);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordMemberEmitted_DistinctMethodOverloads_BothCount()
    {
        // Mirror of the skip test on the emit path — overload-stable identity
        // means the per-kind emitted count tracks each overload, not the
        // distinct base-name count.
        var moduleDecl = TestModelFactory.CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var fooInt = TestModelFactory.CreateMethod(
            "foo",
            parent: classDecl,
            args: new[] { ("_", "Swift.Int") },
            mangledName: "$s10TestModule6LoaderC3fooyySiF");
        var fooString = TestModelFactory.CreateMethod(
            "foo",
            parent: classDecl,
            args: new[] { ("_", "Swift.String") },
            mangledName: "$s10TestModule6LoaderC3fooyySSF");

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberEmitted(fooInt);
        ReportCollector.RecordMemberEmitted(fooString);

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Equal(2, report!.EmittedMembers);
        Assert.Equal(2, report.EmittedMembersByKind[BindingItemKind.Method]);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordMemberSkipped_PropertyGetterAndSetter_RecordedAsDistinctEntries()
    {
        // The EnumHandler.SimpleEnum migration relies on AccessorKind.Setter to
        // distinguish setter-only skips from getter-or-property-level skips on
        // the same property name. Pre-fix, the synthetic "{name}_set" base name
        // carried the distinction; the M1 identity rewrite moves it onto the
        // explicit AccessorKind field. Both per-accessor skips must produce
        // separate SkippedItem entries.
        var moduleDecl = TestModelFactory.CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var prop = TestModelFactory.CreateProperty("value", parent: classDecl);

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(prop, SkipReason.UnsupportedSignature, "getter rejected", AccessorKind.Getter);
        ReportCollector.RecordMemberSkipped(prop, SkipReason.UnsupportedSignature, "setter rejected", AccessorKind.Setter);

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Equal(2, report!.SkippedMembers);
        Assert.Equal(2, report.SkippedItems.Count);
        Assert.Contains(report.SkippedItems, i => i.Details == "getter rejected");
        Assert.Contains(report.SkippedItems, i => i.Details == "setter rejected");

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordUnsupportedCommentDrop_FlowsOntoReport_DedupedAndSorted()
    {
        // Finding 53: every // Unsupported: comment-drop emitted by UnsupportedCommentEmitter is
        // recorded on the ambient session and surfaces on the report (the SWIFTBIND025 channel),
        // deduplicated by comment text and emitted in Ordinal order.
        var moduleDecl = CreateModuleDecl();
        ReportCollector.Start(moduleDecl);

        var writer = new CSharpWriter(new StringWriter());
        UnsupportedCommentEmitter.EmitTypeSkipped(writer, "Widget", SkipReason.UnsupportedType);
        UnsupportedCommentEmitter.EmitMemberSkipped(writer, "Fetch", BindingItemKind.Method, SkipReason.UnsupportedExistential);
        // Re-emitting the identical type-skip must not produce a second entry.
        UnsupportedCommentEmitter.EmitTypeSkipped(writer, "Widget", SkipReason.UnsupportedType);

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Equal(2, report!.UnsupportedCommentDrops.Count);
        // Entries are the comment text minus the leading "// " (so they begin with "Unsupported:").
        Assert.All(report.UnsupportedCommentDrops, d => Assert.StartsWith("Unsupported:", d));
        Assert.Contains(report.UnsupportedCommentDrops, d => d.Contains("type 'Widget'"));
        Assert.Contains(report.UnsupportedCommentDrops, d => d.Contains("'Fetch'"));
        // Sorted Ordinal.
        var sorted = report.UnsupportedCommentDrops.OrderBy(d => d, StringComparer.Ordinal).ToList();
        Assert.Equal(sorted, report.UnsupportedCommentDrops);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordObjectDegradation_FlowsOntoReport_DedupedAndSorted()
    {
        // Finding 53: a Swift type that degraded to bare `object` (no [UnsupportedSwiftType] marker)
        // is recorded once per distinct type on the ambient session, surfacing the SWIFTBIND026 channel.
        var moduleDecl = CreateModuleDecl();
        ReportCollector.Start(moduleDecl);

        ReportCollector.RecordObjectDegradation("any Shape");
        ReportCollector.RecordObjectDegradation("any AttributeKind");
        ReportCollector.RecordObjectDegradation("any Shape"); // duplicate — dedup
        ReportCollector.RecordObjectDegradation(""); // ignored

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Equal(new[] { "any AttributeKind", "any Shape" }, report!.ObjectDegradations);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordUnsupportedCommentDrop_SameMemberNameDifferentTypes_RecordedDistinctly()
    {
        // Finding 53 (Codex Low): the SWIFTBIND025 dedup key is the comment text. A member's simple
        // name is not unique across types, so two distinct types each dropping a same-named member for
        // the same reason must produce TWO entries — collapsing them would under-count drops in a
        // diagnostic whose whole purpose is "never silent". The qualified Type.member name keeps them apart.
        var moduleDecl = CreateModuleDecl();
        ReportCollector.Start(moduleDecl);

        var writer = new CSharpWriter(new StringWriter());
        var typeA = new BaseDecl { Name = "Alpha", ParentDecl = null, ModuleDecl = null };
        var typeB = new BaseDecl { Name = "Beta", ParentDecl = null, ModuleDecl = null };
        UnsupportedCommentEmitter.EmitMemberSkipped(writer, "configure", BindingItemKind.Method, SkipReason.UnsupportedSignature, containingDecl: typeA);
        UnsupportedCommentEmitter.EmitMemberSkipped(writer, "configure", BindingItemKind.Method, SkipReason.UnsupportedSignature, containingDecl: typeB);
        // Same type + same member emitted twice still dedups to one entry.
        UnsupportedCommentEmitter.EmitMemberSkipped(writer, "configure", BindingItemKind.Method, SkipReason.UnsupportedSignature, containingDecl: typeA);

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Equal(2, report!.UnsupportedCommentDrops.Count);
        Assert.Contains(report.UnsupportedCommentDrops, d => d.Contains("'Alpha.configure'"));
        Assert.Contains(report.UnsupportedCommentDrops, d => d.Contains("'Beta.configure'"));

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordDegradations_OutsideActiveSession_AreNoOps()
    {
        // No ambient session: both Finding 53 recorders must be silent no-ops (no throw), and a
        // subsequent clean session must not inherit anything.
        ReportCollector.RecordUnsupportedCommentDrop("Unsupported: stray");
        ReportCollector.RecordObjectDegradation("any Stray");

        var moduleDecl = CreateModuleDecl();
        ReportCollector.Start(moduleDecl);
        var report = ReportCollector.Complete();

        Assert.NotNull(report);
        Assert.Empty(report!.UnsupportedCommentDrops);
        Assert.Empty(report.ObjectDegradations);

        ReportCollector.Reset();
    }

    [Fact]
    public void Complete_RecoveredMember_StampsRecoveredByAndClassifiesRecovered()
    {
        // A skipped open-generic property whose typed surface was recovered by CSM concrete
        // specializations: RecordMemberRecovered accumulates the closed projections, and Complete()
        // joins them onto the matching skip row by (ContainingType, Name). The row keeps its skip
        // reason but carries RecoveredBy (sorted, deduped) and reclassifies to Recovered.
        var moduleDecl = TestModelFactory.CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var items = TestModelFactory.CreateProperty("items", parent: classDecl);

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(items, SkipReason.AnyTypeFallback, "open-generic collection projected to AnyType");
        ReportCollector.RecordMemberRecovered(items, "Loader<Song>.Items");
        ReportCollector.RecordMemberRecovered(items, "Loader<Album>.Items");
        ReportCollector.RecordMemberRecovered(items, "Loader<Song>.Items"); // dedup

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        var row = Assert.Single(report!.SkippedItems);
        Assert.NotNull(row.RecoveredBy);
        Assert.Equal(new[] { "Loader<Album>.Items", "Loader<Song>.Items" }, row.RecoveredBy);
        // Reason is unchanged (the base member really was AnyType-skipped) but disposition softens.
        Assert.Equal(SkipReason.AnyTypeFallback, row.Reason);
        Assert.Equal(SkipDisposition.Recovered, SkipDispositionClassifier.Classify(row));

        ReportCollector.Reset();
    }

    [Fact]
    public void Complete_WithdrawnMember_IsNotMarkedRecoveredBySameNamedSibling()
    {
        // Two overloads share a name; recovery withdrew one (EmitterFault) while the other's closed
        // projection emitted. The recovery facts are keyed by name, so without the exclusion the
        // withdrawn overload's row would read as recovered and drop out of the reported loss.
        var moduleDecl = TestModelFactory.CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var append = TestModelFactory.CreateProperty("append", parent: classDecl);

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(append, SkipReason.EmitterFault, "withdrawn by recovery");
        ReportCollector.RecordMemberRecovered(append, "Box<Song>.Append");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        var row = Assert.Single(report!.SkippedItems);
        Assert.Null(row.RecoveredBy);
        Assert.True(SkipAttributionLinker.IsLoss(row));

        ReportCollector.Reset();
    }

    [Fact]
    public void Complete_RefusedSpecialization_IsNotMarkedRecoveredBySiblingPairing()
    {
        // The call pin refused one pairing's specialization of `init` and another pairing's emitted.
        // The recovery fact is keyed by (type, name), so without the exclusion the refused pairing's
        // row would read as recovered by its sibling.
        var moduleDecl = TestModelFactory.CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var init = TestModelFactory.CreateMethod("init", parent: classDecl, isConstructor: true);
        var refused = DeclIdFactory.ForSpecialization(DeclIdFactory.ForMethod(init), "Value=M.Transform");

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(refused, classDecl, SkipReason.AmbiguousSwiftOverloadCall, "refused");
        ReportCollector.RecordMemberRecovered(init, "Box<Scalar>.init");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        var row = Assert.Single(report!.SkippedItems);
        Assert.Equal(refused.Canonical, row.DeclId);
        Assert.Null(row.RecoveredBy);
        Assert.NotEqual(SkipDisposition.Recovered, SkipDispositionClassifier.Classify(row));

        ReportCollector.Reset();
    }

    [Fact]
    public void Complete_SkippedMemberWithNoProjection_StaysPlainSkip()
    {
        // The control: an AnyType skip with NO recorded recovery keeps RecoveredBy null and stays a
        // plain KnownLimitation. This preserves the reader-facing invariant — "a row that says skipped
        // with no annotation really is unreachable" — so only genuinely-recovered rows soften.
        var moduleDecl = TestModelFactory.CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var items = TestModelFactory.CreateProperty("items", parent: classDecl);

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(items, SkipReason.AnyTypeFallback, "open-generic collection projected to AnyType");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        var row = Assert.Single(report!.SkippedItems);
        Assert.Null(row.RecoveredBy);
        Assert.Equal(SkipDisposition.KnownLimitation, SkipDispositionClassifier.Classify(row));

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordMemberRecovered_OutsideSession_IsNoOp()
    {
        // No active session: the recovery record is silently dropped, and a subsequent clean session
        // must not inherit it (mirrors the other ambient recorders).
        ReportCollector.Reset();
        var strayModule = TestModelFactory.CreateModuleDecl();
        var strayClass = (ClassDecl)strayModule.Types[0];
        ReportCollector.RecordMemberRecovered(TestModelFactory.CreateProperty("items", parent: strayClass), "Loader<Song>.Items");

        var moduleDecl = TestModelFactory.CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var items = TestModelFactory.CreateProperty("items", parent: classDecl);
        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(items, SkipReason.AnyTypeFallback, "open-generic");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Null(Assert.Single(report!.SkippedItems).RecoveredBy);

        ReportCollector.Reset();
    }

    [Fact]
    public void Complete_DeclIdRecovery_MarksOnlyTheOverloadItNames()
    {
        // Two same-named initializers are both refused: one is recovered by a trimmed form of
        // itself, its twin is really lost. Both rows key as (type, init), so only the declaration
        // identity can tell them apart; the twin must stay a loss.
        var moduleDecl = TestModelFactory.CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var favored = TestModelFactory.CreateMethod(
            "init", parent: classDecl, isConstructor: true,
            args: new[] { ("", "Swift.Void"), ("tip", "TestModule.AnyTip"), ("edge", "SwiftUI.Edge") },
            mangledName: "$s10TestModule4HostC3tip4edgeAcA6AnyTipV_7SwiftUI4EdgeOtcfc");
        var twin = TestModelFactory.CreateMethod(
            "init", parent: classDecl, isConstructor: true,
            args: new[] { ("", "Swift.Void"), ("tip", "τ_0_0"), ("edge", "SwiftUI.Edge") },
            mangledName: "$s10TestModule4HostC3tip4edgeACx_7SwiftUI4EdgeOtcAA3TipRzlufc");

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(favored, SkipReason.UnsupportedType, "trailing SwiftUI.Edge");
        ReportCollector.RecordMemberSkipped(twin, SkipReason.UnsupportedType, "trailing SwiftUI.Edge");
        ReportCollector.RecordMemberRecovered(DeclIdFactory.ForMethod(favored), "TestModule.Host.init(tip:)");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Equal(2, report!.SkippedItems.Count);
        var favoredRow = Assert.Single(report.SkippedItems, i => i.DeclId == DeclIdFactory.ForMethod(favored).Canonical);
        var twinRow = Assert.Single(report.SkippedItems, i => i.DeclId == DeclIdFactory.ForMethod(twin).Canonical);

        Assert.Equal(new[] { "TestModule.Host.init(tip:)" }, favoredRow.RecoveredBy);
        Assert.Equal(SkipDisposition.Recovered, SkipDispositionClassifier.Classify(favoredRow));
        Assert.False(SkipAttributionLinker.IsLoss(favoredRow));

        Assert.Null(twinRow.RecoveredBy);
        Assert.NotEqual(SkipDisposition.Recovered, SkipDispositionClassifier.Classify(twinRow));
        Assert.True(SkipAttributionLinker.IsLoss(twinRow));

        ReportCollector.Reset();
    }

    [Fact]
    public void Complete_DeclIdRecovery_JoinsWithANameKeyedProjectionOnTheSameRow()
    {
        // A member recovered both by an exact-identity emission and by a closed projection keyed by
        // name carries both annotations, sorted and deduplicated, on one row.
        var moduleDecl = TestModelFactory.CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var load = TestModelFactory.CreateMethod(
            "load", parent: classDecl, args: new[] { ("", "Swift.Void"), ("count", "Swift.Int") });

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(load, SkipReason.AnyTypeFallback, "open generic");
        ReportCollector.RecordMemberRecovered(load, "Loader<Song>.load");
        ReportCollector.RecordMemberRecovered(DeclIdFactory.ForMethod(load), "TestModule.Host.load()");
        ReportCollector.RecordMemberRecovered(DeclIdFactory.ForMethod(load), "TestModule.Host.load()"); // dedup

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        var row = Assert.Single(report!.SkippedItems);
        Assert.Equal(new[] { "Loader<Song>.load", "TestModule.Host.load()" }, row.RecoveredBy);

        ReportCollector.Reset();
    }

    [Fact]
    public void Complete_DeclIdRecovery_IsNotNarrowedByTheNameKeyExclusions()
    {
        // The name key declines a withdrawn row and a specialization row because it cannot tell them
        // from the siblings that emitted. An exact identity can, so a recovery recorded for exactly that
        // row still applies.
        var moduleDecl = TestModelFactory.CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var init = TestModelFactory.CreateMethod("init", parent: classDecl, isConstructor: true);
        var specialization = DeclIdFactory.ForSpecialization(DeclIdFactory.ForMethod(init), "Value=M.Transform");

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(specialization, classDecl, SkipReason.AmbiguousSwiftOverloadCall, "refused");
        ReportCollector.RecordMemberRecovered(specialization, "Box<Transform>.init()");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        var row = Assert.Single(report!.SkippedItems);
        Assert.Equal(new[] { "Box<Transform>.init()" }, row.RecoveredBy);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordMemberRecovered_ByDeclId_OutsideSession_IsNoOp()
    {
        ReportCollector.Reset();
        var strayModule = TestModelFactory.CreateModuleDecl();
        var strayClass = (ClassDecl)strayModule.Types[0];
        var strayInit = TestModelFactory.CreateMethod("init", parent: strayClass, isConstructor: true);
        ReportCollector.RecordMemberRecovered(DeclIdFactory.ForMethod(strayInit), "Host.init()");

        var moduleDecl = TestModelFactory.CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var init = TestModelFactory.CreateMethod("init", parent: classDecl, isConstructor: true);
        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(init, SkipReason.UnsupportedType, "unbound");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        Assert.Null(Assert.Single(report!.SkippedItems).RecoveredBy);

        ReportCollector.Reset();
    }

    // ==================== Degraded surface ====================

    [Fact]
    public void RecordMemberSafetyMarked_CarriesTheGiveUpReasonAndItsSentence()
    {
        // The token alone is an internal name; the report has to carry the sentence too, or a
        // consumer reading binding-report.json sees a reason they cannot act on.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var method = CreateMethod("Fetch", classDecl);

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSafetyMarked(
            method, classDecl, "Fetch", "SB0001", "closure_params", isDeprecated: false, isStatic: false);

        var report = ReportCollector.Complete();
        Assert.NotNull(report);
        var item = Assert.Single(report!.DegradedMembers);
        Assert.Equal("Fetch", item.Name);
        Assert.Equal("TestModule.Loader", item.ContainingType);
        Assert.Equal("SB0001", item.DiagnosticId);
        Assert.Equal("closure_params", item.WrapperReason);
        Assert.Equal(
            WrapperRejectionReasons.Describe("closure_params"), item.WrapperReasonDescription);
        Assert.Equal(1, report.DegradedSurface!.Total);
        Assert.Equal(1, report.DegradedSurface.ByDiagnosticId["SB0001"]);
        Assert.Equal(1, report.DegradedSurface.ByWrapperReason["closure_params"]);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordMemberSafetyMarked_NoWrapperReason_LeavesBothReasonFieldsNull()
    {
        // SB0002 is orthogonal to wrapper eligibility. A token invented for it would be true of
        // the member and unrelated to why it is marked, so both fields stay empty — and the
        // by-reason histogram must not gain a bucket for it.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var method = CreateMethod("Fetch", classDecl);

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSafetyMarked(
            method, classDecl, "Fetch", "SB0002", wrapperReason: null, isDeprecated: false, isStatic: false);

        var report = ReportCollector.Complete();
        var item = Assert.Single(report!.DegradedMembers);
        Assert.Null(item.WrapperReason);
        Assert.Null(item.WrapperReasonDescription);
        Assert.Empty(report.DegradedSurface!.ByWrapperReason);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordMemberSafetyMarked_SameMemberTwoEmittedNames_AreSeparateRows()
    {
        // An async method surfaces as two public members — the sync name and the Task-returning
        // overload — each carrying its own attribute. Collapsing them on the decl alone would
        // undercount the degraded surface a consumer actually sees.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var method = CreateMethod("Load", classDecl);

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSafetyMarked(
            method, classDecl, "Load", "SB0001", "closure_params", isDeprecated: false, isStatic: false);
        ReportCollector.RecordMemberSafetyMarked(
            method, classDecl, "LoadAsync", "SB0001", "closure_params", isDeprecated: false, isStatic: false);
        // Exact repeat of the first — same decl, same emitted name, same id — collapses.
        ReportCollector.RecordMemberSafetyMarked(
            method, classDecl, "Load", "SB0001", "closure_params", isDeprecated: false, isStatic: false);

        var report = ReportCollector.Complete();
        Assert.Equal(2, report!.DegradedSurface!.Total);
        Assert.Equal(new[] { "Load", "LoadAsync" }, report.DegradedMembers.Select(m => m.Name).Order());

        ReportCollector.Reset();
    }

    [Fact]
    public void WithdrawMemberSafetyMarked_RemovesARowWhoseMarkerWasStripped()
    {
        // The suppressed-proxy path removes the advisory attribute and writes its own error-level
        // one. Leaving the withdrawn row behind would report a marker that is not in the file.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var withdrawn = CreateMethod("Fetch", classDecl);
        var kept = CreateMethod("Load", classDecl);

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSafetyMarked(
            withdrawn, classDecl, "Fetch", "SB0001", "closure_params", isDeprecated: false, isStatic: false);
        ReportCollector.RecordMemberSafetyMarked(
            kept, classDecl, "Load", "SB0001", "closure_params", isDeprecated: false, isStatic: false);
        ReportCollector.WithdrawMemberSafetyMarked(withdrawn, classDecl, "Fetch");

        var report = ReportCollector.Complete();
        Assert.Equal("Load", Assert.Single(report!.DegradedMembers).Name);
        Assert.Equal(1, report.DegradedSurface!.Total);

        ReportCollector.Reset();
    }

    [Fact]
    public void DegradedSurface_RanksByProminenceAndExplainsEveryScore()
    {
        // Ordering is the whole point of the section: a consumer scanning it should meet the
        // member whose loss actually removes a capability first. Each contributing signal has to
        // be named on the row, so the ranking can be argued with rather than trusted blind.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var start = CreateMethod("start", classDecl);
        var tweak = CreateMethod("tweak", classDecl);
        var legacy = CreateMethod("legacy", classDecl);

        ReportCollector.Start(moduleDecl);
        // Front-door type ("Loader" does not end in a front-door suffix, so the type signal is
        // off for all three) + entry-point verb + static + sole member of its name.
        ReportCollector.RecordMemberSafetyMarked(
            start, classDecl, "Start", "SB0001", "closure_params", isDeprecated: false, isStatic: true);
        // Sole member of its name only.
        ReportCollector.RecordMemberSafetyMarked(
            tweak, classDecl, "Tweak", "SB0001", "closure_params", isDeprecated: false, isStatic: false);
        // Sole member of its name, but deprecated — net below the others and excluded from the
        // highlighted list however it ranks.
        ReportCollector.RecordMemberSafetyMarked(
            legacy, classDecl, "Legacy", "SB0001", "closure_params", isDeprecated: true, isStatic: false);

        var report = ReportCollector.Complete();
        Assert.Equal(
            new[] { "Start", "Tweak", "Legacy" }, report!.DegradedMembers.Select(m => m.Name));

        var ranked = report.DegradedMembers[0];
        Assert.Equal(6, ranked.ProminenceScore);
        Assert.Contains("no unmarked member of the same name on this type", ranked.ProminenceFactors);
        Assert.Contains("name reads as an entry point", ranked.ProminenceFactors);
        Assert.Contains("static, so it is reachable without constructing anything", ranked.ProminenceFactors);
        Assert.Equal(3, report.DegradedMembers[1].ProminenceScore);
        Assert.Equal(1, report.DegradedMembers[2].ProminenceScore);
        Assert.Contains("already deprecated by the library", report.DegradedMembers[2].ProminenceFactors);

        Assert.Equal(
            new[] { "Start", "Tweak" },
            report.DegradedSurface!.TopDegradedMembers.Select(m => m.Name));

        ReportCollector.Reset();
    }

    [Fact]
    public void DegradedSurface_UnmarkedSiblingOfTheSameName_SuppressesTheStrongestSignal()
    {
        // A marker on one of several same-named overloads still leaves the consumer a working
        // call, so it must not rank alongside a marker that removes the name outright. The
        // sibling is matched on the emitted-member identity, not on the name string. The name is
        // deliberately not an entry-point verb, so the suppressed signal is the only one in play.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var marked = CreateMethod("Tweak", classDecl);
        var sibling = CreateMethod("Tweak", classDecl) with
        {
            MangledName = "$s4Test5TweakyySiF",
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = classDecl,
                    ModuleDecl = moduleDecl,
                },
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    Name = "count",
                    PrivateName = "count",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = classDecl,
                    ModuleDecl = moduleDecl,
                },
            },
        };

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberEmitted(sibling, classDecl);
        ReportCollector.RecordMemberSafetyMarked(
            marked, classDecl, "Tweak", "SB0001", "closure_params", isDeprecated: false, isStatic: false);

        var report = ReportCollector.Complete();
        var item = Assert.Single(report!.DegradedMembers);
        Assert.Equal(0, item.ProminenceScore);
        Assert.DoesNotContain(
            "no unmarked member of the same name on this type", item.ProminenceFactors);
        // Score of zero means no signal fired — nothing to highlight, but the row still ships.
        Assert.Empty(report.DegradedSurface!.TopDegradedMembers);

        ReportCollector.Reset();
    }

    [Fact]
    public void DegradedSurface_NoMarkedMembers_LeavesTheSectionAbsent()
    {
        // Absent, not an empty summary: a zero-filled section reads as "measured and found none",
        // which is the same thing a run predating the section would claim.
        var moduleDecl = CreateModuleDecl();

        ReportCollector.Start(moduleDecl);
        var report = ReportCollector.Complete();

        Assert.Empty(report!.DegradedMembers);
        Assert.Null(report.DegradedSurface);

        ReportCollector.Reset();
    }

    /// <summary>
    /// A declaration the parser dropped because binding it threw is a skip row (SWIFTBIND145, the
    /// review tier) and counts in the coverage totals, which the parsed tree alone cannot, since the
    /// declaration never reached it. A dropped overload whose name a parsed sibling already
    /// contributes adds a row but no name.
    /// </summary>
    [Fact]
    public void Start_IngestDroppedDeclarations_BecomeSkipRowsAndCountInTotals()
    {
        var moduleDecl = CreateModuleDecl();
        var baseline = new ModuleDecl
        {
            Name = moduleDecl.Name, Properties = moduleDecl.Properties, Methods = moduleDecl.Methods,
            Types = moduleDecl.Types, Dependencies = moduleDecl.Dependencies, Protocols = moduleDecl.Protocols,
            ParentDecl = null, ModuleDecl = null,
        };
        ReportCollector.Start(baseline);
        var before = ReportCollector.Complete()!;
        ReportCollector.Reset();

        moduleDecl.IngestDroppedDeclarations.Add(new IngestDroppedDeclaration(
            "TestModule.Loader", BindingItemKind.Method, "measure", IngestionCause.ParseFault,
            "Generic and sugared parameter counts do not match.", Symbol: "$s_measure", PrintedName: "measure(_:)"));
        // An overload of a name the parsed type already declares.
        moduleDecl.IngestDroppedDeclarations.Add(new IngestDroppedDeclaration(
            "TestModule.Loader", BindingItemKind.Method, "Fetch", IngestionCause.ParseFault, "boom", Symbol: "$s_fetch2"));
        moduleDecl.IngestDroppedDeclarations.Add(new IngestDroppedDeclaration(
            null, BindingItemKind.Method, "freeFunction", IngestionCause.UnhandledDeclaration, "not implemented", Symbol: "$s_free"));
        // A dropped type and what it took with it: two overloads of one name, a subscript (not
        // counted on a struct), a nested type and its member.
        moduleDecl.IngestDroppedDeclarations.Add(new IngestDroppedDeclaration(
            null, BindingItemKind.Type, "Broken", IngestionCause.ParseFault, "boom", Symbol: "$s_broken"));
        foreach (var (containing, kind, name, symbol, counts) in new[]
        {
            ("TestModule.Broken", BindingItemKind.Method, "read", "$s_read1", true),
            ("TestModule.Broken", BindingItemKind.Method, "read", "$s_read2", true),
            ("TestModule.Broken", BindingItemKind.Subscript, "subscript", "$s_sub", false),
            ("TestModule.Broken", BindingItemKind.Type, "Inner", "$s_inner", true),
            ("TestModule.Broken.Inner", BindingItemKind.Property, "count", "$s_count", true),
        })
        {
            moduleDecl.IngestDroppedDeclarations.Add(new IngestDroppedDeclaration(
                containing, kind, name, IngestionCause.ParseFault, "boom", Symbol: symbol,
                DroppedWithType: "TestModule.Broken", CountsTowardTotals: counts));
        }

        ReportCollector.Start(moduleDecl);
        var report = ReportCollector.Complete()!;
        ReportCollector.Reset();

        // The dropped type and the type nested in it.
        Assert.Equal(before.TotalTypes + 2, report.TotalTypes);
        // measure, freeFunction, Broken.read (one name) and Broken.Inner.count; Fetch was already
        // counted and a struct's subscript never is.
        Assert.Equal(before.TotalMembers + 4, report.TotalMembers);
        // Every declaration has its own row: overloads apart, the subscript included.
        Assert.Equal(7, report.SkippedMembers);
        Assert.Equal(2, report.SkippedTypes);
        Assert.All(report.SkippedItems, item =>
        {
            Assert.Equal(SkipReason.MissingHandler, item.Reason);
            Assert.StartsWith("SWIFTBIND145: ", item.Details);
            Assert.Equal(SkipDisposition.Review, SkipDispositionClassifier.Classify(item.Reason));
        });
        var measure = Assert.Single(report.SkippedItems, i => i.Name == "measure");
        Assert.Equal("TestModule.Loader", measure.ContainingType);
        Assert.Equal(BindingItemKind.Method, measure.Kind);
        Assert.Contains("measure(_:)", measure.Details);
        Assert.Equal("TestModule", Assert.Single(report.SkippedItems, i => i.Name == "freeFunction").ContainingType);
        var inner = Assert.Single(report.SkippedItems, i => i.Name == "Inner");
        Assert.Equal("TestModule.Broken", inner.ContainingType);
        Assert.Contains("with its declaring type 'TestModule.Broken'", inner.Details);
        Assert.Equal("TestModule.Broken.Inner", Assert.Single(report.SkippedItems, i => i.Name == "count").ContainingType);
    }

    /// <summary>
    /// A declaration this module adds to a foreign receiver that faulted at ingestion went with the
    /// receiver, so it counts in the coverage totals (its row comes from the foreign-extension
    /// emitter). One parked for a non-fault decline is unchanged: it is not counted here.
    /// </summary>
    [Fact]
    public void Start_MembersOfForeignReceiverDroppedAtIngestion_CountInTotals()
    {
        var moduleDecl = CreateModuleDecl();
        ReportCollector.Start(moduleDecl);
        var before = ReportCollector.Complete()!;
        ReportCollector.Reset();

        moduleDecl.UnboundForeignReceiverMembers.Add(new UnboundForeignReceiverMember(
            "Foundation.AttributeScopes", BindingItemKind.Property, "myScope", "SWIFTBIND145: not bound",
            Symbol: "$s_scope", DroppedAtIngestion: IngestionCause.ParseFault));
        moduleDecl.UnboundForeignReceiverMembers.Add(new UnboundForeignReceiverMember(
            "Foundation.AttributeScopes", BindingItemKind.Method, "decode", "SWIFTBIND145: not bound",
            Symbol: "$s_decode1", DroppedAtIngestion: IngestionCause.ParseFault));
        moduleDecl.UnboundForeignReceiverMembers.Add(new UnboundForeignReceiverMember(
            "Foundation.AttributeScopes", BindingItemKind.Method, "decode", "SWIFTBIND145: not bound",
            Symbol: "$s_decode2", DroppedAtIngestion: IngestionCause.ParseFault));
        moduleDecl.UnboundForeignReceiverMembers.Add(new UnboundForeignReceiverMember(
            "Foundation.AttributeScopes", BindingItemKind.Type, "MyAttributes", "SWIFTBIND145: not bound",
            Symbol: "$s_attrs", DroppedAtIngestion: IngestionCause.ParseFault));
        moduleDecl.UnboundForeignReceiverMembers.Add(new UnboundForeignReceiverMember(
            "OtherLib.Widget", BindingItemKind.Method, "spin", "Not bound: re-exported", Symbol: "$s_spin"));

        ReportCollector.Start(moduleDecl);
        var report = ReportCollector.Complete()!;
        ReportCollector.Reset();

        Assert.Equal(before.TotalTypes + 1, report.TotalTypes);
        // myScope and decode (one name for two overloads).
        Assert.Equal(before.TotalMembers + 2, report.TotalMembers);
    }

    /// <summary>
    /// A declaration dropped at ingestion never reached emission, so a same-named sibling's recovery
    /// (keyed by type and name, which cannot tell overloads apart) does not mark its row recovered.
    /// </summary>
    [Fact]
    public void Complete_IngestDroppedOverload_IsNotMarkedRecoveredBySameNamedSibling()
    {
        var moduleDecl = TestModelFactory.CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var read = TestModelFactory.CreateProperty("read", parent: classDecl);
        moduleDecl.IngestDroppedDeclarations.Add(new IngestDroppedDeclaration(
            classDecl.SwiftTypeName.ModuleQualifiedName, BindingItemKind.Property, "read", IngestionCause.ParseFault,
            "boom", Symbol: "$s_read_dropped"));

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(read, SkipReason.AnyTypeFallback, "open-generic projected to AnyType");
        ReportCollector.RecordMemberRecovered(read, "Loader<Song>.Read");

        var report = ReportCollector.Complete()!;
        ReportCollector.Reset();

        // The sibling's own row is recovered (the name key matches)...
        Assert.Single(report.SkippedItems, i => i.Reason == SkipReason.AnyTypeFallback && i.RecoveredBy is { Count: > 0 });
        // ...and the dropped declaration's row is still a loss.
        var dropped = Assert.Single(report.SkippedItems, i => i.Reason == SkipReason.MissingHandler);
        Assert.Null(dropped.RecoveredBy);
        Assert.True(SkipAttributionLinker.IsLoss(dropped));
    }

    private static ModuleDecl CreateModuleDecl()
    {
        var moduleDecl = new ModuleDecl
        {
            Name = "TestModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl> { CreateMethod("TopLevel") },
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var classDecl = new ClassDecl
        {
            Name = "Loader",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Loader"),
            MangledName = "$s10TestModule6LoaderCN",
            Properties = new List<PropertyDecl> { CreateProperty("State", moduleDecl) },
            Methods = new List<MethodDecl> { CreateMethod("Fetch", moduleDecl) },
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };

        var nestedStruct = new StructDecl
        {
            Name = "Payload",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Loader.Payload"),
            MangledName = "$s10TestModule6LoaderV7PayloadV",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl> { CreateMethod("Read", classDecl) },
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            IsFrozen = true,
            MetadataAccessor = "$s10TestModule6LoaderV7PayloadVMa",
            ParentDecl = classDecl,
            ModuleDecl = moduleDecl
        };

        classDecl.Types.Add(nestedStruct);
        moduleDecl.Types.Add(classDecl);

        var protocolDecl = new ProtocolDecl
        {
            Name = "IThing",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.IThing"),
            MangledName = "$s10TestModule6IThingP",
            Properties = new List<PropertyDecl> { CreateProperty("Value", moduleDecl) },
            Methods = new List<MethodDecl> { CreateMethod("DoWork", moduleDecl) },
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            AssociatedTypes = new List<AssociatedTypeDecl>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
        // ProtocolDecl : TypeDecl, so the parser's OfType<TypeDecl>() puts protocols
        // in both moduleDecl.Types and moduleDecl.Protocols.
        moduleDecl.Types.Add(protocolDecl);
        moduleDecl.Protocols.Add(protocolDecl);

        return moduleDecl;
    }

    private static MethodDecl CreateMethod(string name, BaseDecl? parent = null) => new()
    {
        Name = name,
        MangledName = $"$s4Test{name.Length}{name}yyF",
        MethodType = MethodType.Instance,
        IsConstructor = false,
        CSSignature = new List<ArgumentDecl>
        {
            new()
            {
                SwiftTypeSpec = TupleTypeSpec.Empty,
                Name = string.Empty,
                PrivateName = string.Empty,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = parent,
                ModuleDecl = parent?.ModuleDecl
            }
        },
        Throws = false,
        IsAsync = false,
        GenericParameters = new List<GenericArgumentDecl>(),
        IsSynthesizedAccessor = false,
        ParentDecl = parent,
        ModuleDecl = parent?.ModuleDecl
    };

    private static PropertyDecl CreateProperty(string name, ModuleDecl moduleDecl) => new()
    {
        Name = name,
        SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
        HasStorage = false,
        IsStatic = false,
        Accessors = new List<AccessorDecl>(),
        ParentDecl = moduleDecl,
        ModuleDecl = moduleDecl
    };

    // ==================== DeclId on report rows ====================

    [Fact]
    public void RecordTypeSkipped_StampsTheTypesDeclIdOnTheRow()
    {
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeSkipped(classDecl, SkipReason.UnsupportedType, "test");

        var report = ReportCollector.Complete();
        // The type's own row; its members are separately accounted for against the suppression.
        var row = Assert.Single(report!.SkippedItems, i => i.Kind == BindingItemKind.Type);
        Assert.Equal(DeclIdFactory.ForType(classDecl).Canonical, row.DeclId);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordMemberSkipped_StampsTheMembersDeclIdOnTheRow()
    {
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(
            BindingItemKind.Method, "Fetch", classDecl, SkipReason.UnsupportedExistential, "test");

        var report = ReportCollector.Complete();
        var row = Assert.Single(report!.SkippedItems);
        Assert.Equal(
            DeclIdFactory.ForMember(BindingItemKind.Method, "Fetch", classDecl).Canonical,
            row.DeclId);

        ReportCollector.Reset();
    }

    [Fact]
    public void RecordUnsupportedCommentDrop_ProjectsDescriptionsWithTheirDeclIds()
    {
        // The drop list has always carried descriptions; the detail list pairs each one with the
        // declaration it came from so a "why is this member missing?" question is answerable.
        var moduleDecl = CreateModuleDecl();
        var classDecl = (ClassDecl)moduleDecl.Types[0];
        var declId = DeclIdFactory.ForType(classDecl);

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordUnsupportedCommentDrop("Loader: unsupported type", declId);
        ReportCollector.RecordUnsupportedCommentDrop("Loader: unsupported type", declId); // dedups
        ReportCollector.RecordUnsupportedCommentDrop("anonymous drop");                   // no owner

        var report = ReportCollector.Complete();
        Assert.Equal(2, report!.UnsupportedCommentDropDetails.Count);

        var owned = report.UnsupportedCommentDropDetails
            .Single(d => d.Description == "Loader: unsupported type");
        Assert.Equal(declId.Canonical, owned.DeclId);

        var unowned = report.UnsupportedCommentDropDetails
            .Single(d => d.Description == "anonymous drop");
        Assert.Null(unowned.DeclId);

        // The pre-existing description list is unchanged in content.
        Assert.Equal(
            report.UnsupportedCommentDropDetails.Select(d => d.Description),
            report.UnsupportedCommentDrops);

        ReportCollector.Reset();
    }

    // ==================== Members of a suppressed parent type ====================
    //
    // Whole-type suppression short-circuits before the member loop, so the members of a suppressed
    // type used to be counted in TotalMembers yet recorded as neither emitted nor skipped — silently
    // absent from every roll-up computed off the skip list, and most absent exactly where suppression
    // removes the most surface. The fixture below is that shape: a public parent type whose entire
    // member surface, including the members of the types nested inside it, is reachable only through
    // the parent's declaration.

    [Fact]
    public void SuppressedParentType_AccountsForEveryMemberCountedInTheTotals()
    {
        var moduleDecl = CreateSuppressedParentModule();
        var parent = moduleDecl.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeSkipped(parent, SkipReason.SwiftUIView, "Type conforms to SwiftUI.View.");

        var report = ReportCollector.Complete();
        Assert.NotNull(report);

        // Nothing emitted, so the whole counted member surface has to appear on the skip side —
        // this is the arithmetic that used to be short by every unenumerated member.
        Assert.Equal(0, report!.EmittedMembers);
        Assert.Equal(report.TotalMembers, report.EmittedMembers + report.SkippedMembers);

        // Every one of them is attributed to the suppression rather than left reason-less.
        Assert.Equal(
            report.TotalMembers,
            report.SkippedItems.Count(i => i.Reason == SkipReason.ParentTypeSuppressed));

        // Including the members that only exist under the nested types, which the suppressed
        // parent's declaration is the only route to.
        Assert.Contains(
            report.SkippedItems,
            i => i.Reason == SkipReason.ParentTypeSuppressed && i.ContainingType == "ToastModule.Toast.Style");

        ReportCollector.Reset();
    }

    [Fact]
    public void SuppressedPublicParent_MembersAreStructuralLosses_NotReviewItems()
    {
        // A public type suppressed by design still cost the consumer its members, so they count as
        // lost surface — but the cause is attributed and lives on the parent's own row, so none of
        // them may land in the tier that means "nobody can explain this".
        var moduleDecl = CreateSuppressedParentModule();
        var parent = moduleDecl.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeSkipped(parent, SkipReason.SwiftUIView, "Type conforms to SwiftUI.View.");
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        var memberRows = report!.SkippedItems.Where(i => i.Reason == SkipReason.ParentTypeSuppressed).ToList();
        Assert.NotEmpty(memberRows);
        Assert.All(memberRows, row =>
            Assert.Equal(SkipDisposition.ExpectedStructural, SkipDispositionClassifier.Classify(row)));

        var triage = SkipTriageBuilder.Build(report.SkippedItems);
        Assert.Equal(0, triage.ReviewCount);
        // Public surface that a consumer could have seen and didn't get now includes them.
        Assert.Equal(triage.Total, triage.PublicSurfaceLost);
    }

    [Fact]
    public void SuppressedNeverPublicParent_MembersAreNotCountedAsLostSurface()
    {
        // The mirror case: members of a type that was never public surface (module-internal, @_spi,
        // underscore-internal) were never visible to a consumer, so accounting for them must not
        // start reporting a public-surface loss that never existed.
        var moduleDecl = CreateSuppressedParentModule();
        var parent = moduleDecl.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeSkipped(parent, SkipReason.ModuleInternal, "@_spi type suppressed from bindings.");
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        var memberRows = report!.SkippedItems.Where(i => i.Reason == SkipReason.ParentTypeSuppressed).ToList();
        Assert.NotEmpty(memberRows);
        Assert.All(memberRows, row =>
            Assert.Equal(SkipDisposition.ExpectedNonPublic, SkipDispositionClassifier.Classify(row)));

        var triage = SkipTriageBuilder.Build(report.SkippedItems);
        Assert.Equal(0, triage.ReviewCount);
        Assert.Equal(0, triage.PublicSurfaceLost);
    }

    [Fact]
    public void SupplementOwnedParent_MembersItDoesNotProject_AreReportedLosses()
    {
        // The supplement ships a type it owns as a bare value-witness handle unless its hand-written
        // sources project members, which its manifest entry records. A member it does not project
        // exists in no package, so calling it "ships with the supplement" (and exempting it from the
        // loss count) hid real gaps: the signature type of an ECDSA curve shipped with no way to
        // read or rebuild its bytes while the report counted every member as provided.
        var moduleDecl = CreateSuppressedParentModule();
        var parent = moduleDecl.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeSkipped(
            parent, SkipReason.OwnedByAppleSupplement, "Type is provided by the Apple supplement package.");
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        // The accounting arithmetic is unchanged.
        Assert.Equal(0, report!.EmittedMembers);
        Assert.Equal(report.TotalMembers, report.EmittedMembers + report.SkippedMembers);

        // No manifest entry records a member of this type, so every member row (nested types'
        // included) is a parent-suppressed loss that names the supplement as where the gap is.
        var memberRows = report.SkippedItems.Where(i => i.Kind != BindingItemKind.Type).ToList();
        Assert.NotEmpty(memberRows);
        Assert.Contains(memberRows, i => i.ContainingType == "ToastModule.Toast.Style");
        Assert.All(memberRows, row =>
        {
            Assert.Equal(SkipReason.ParentTypeSuppressed, row.Reason);
            Assert.Contains(SuppressedParentSkipCause.SupplementUnprojected, row.Details!, StringComparison.Ordinal);
            Assert.DoesNotContain(SuppressedParentSkipCause.SupplementOwnedParent, row.Details!, StringComparison.Ordinal);
            Assert.Equal(SkipDisposition.KnownLimitation, SkipDispositionClassifier.Classify(row));
            Assert.True(SkipAttributionLinker.IsLoss(row));
        });

        // The type's own row still ships with the supplement and stays out of the loss set.
        var typeRow = Assert.Single(report.SkippedItems, i => i.Kind == BindingItemKind.Type);
        Assert.Equal(SkipReason.OwnedByAppleSupplement, typeRow.Reason);
        Assert.False(SkipAttributionLinker.IsLoss(typeRow));
        Assert.Equal(0, SkipTriageBuilder.Build(report.SkippedItems).ReviewCount);
    }

    [Fact]
    public void SupplementOwnedParent_MembersTheManifestRecordsAsProjected_ShipWithTheSupplement()
    {
        // The supplement projects the signature's representations and the initializers from them;
        // its manifest entry records them by Swift printed name. Those rows keep the supplement
        // reason and the loss exemption. withUnsafeBytes is not projected and stays a loss.
        var (moduleDecl, signature) = CreateSignatureModule("P256");

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeSkipped(
            signature, SkipReason.OwnedByAppleSupplement, "Type is provided by the Apple supplement package.");
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        var rows = report!.SkippedItems
            .Where(i => i.Kind != BindingItemKind.Type && i.ContainingType == "CryptoKit.P256.Signing.ECDSASignature")
            .ToDictionary(i => i.Name, StringComparer.Ordinal);
        Assert.Equal(["derRepresentation", "init", "rawRepresentation", "withUnsafeBytes"], rows.Keys.Order(StringComparer.Ordinal));

        foreach (var shipped in new[] { "init", "rawRepresentation", "derRepresentation" })
        {
            Assert.Equal(SkipReason.OwnedByAppleSupplement, rows[shipped].Reason);
            Assert.Contains(SuppressedParentSkipCause.SupplementOwnedParent, rows[shipped].Details!, StringComparison.Ordinal);
            Assert.False(SkipAttributionLinker.IsLoss(rows[shipped]));
        }

        var lost = rows["withUnsafeBytes"];
        Assert.Equal(SkipReason.ParentTypeSuppressed, lost.Reason);
        Assert.Equal(SkipDisposition.KnownLimitation, SkipDispositionClassifier.Classify(lost));
        Assert.True(SkipAttributionLinker.IsLoss(lost));
        Assert.Contains("does not project this member", lost.RecommendedWorkaround, StringComparison.Ordinal);
        Assert.DoesNotContain("declaring type's own skip row", lost.RecommendedWorkaround, StringComparison.Ordinal);
        Assert.Equal(1, report.SkippedItems.Count(SkipAttributionLinker.IsLoss));

        // The triage roll-up agrees with IsLoss: shipped rows are not lost public surface.
        var triage = SkipTriageBuilder.Build(report.SkippedItems);
        Assert.Equal(report.SkippedItems.Count(SkipAttributionLinker.IsLoss), triage.PublicSurfaceLost);
    }

    [Fact]
    public void SupplementOwnedParent_ANameIsProjectedOnlyWhenEveryOverloadIs()
    {
        // Rows collapse overloads by name, so one unprojected overload makes the whole row a loss:
        // reporting it as shipped would hide the overload the supplement does not carry.
        var (moduleDecl, signature) = CreateSignatureModule("P384");
        signature.Methods.Add(CreateLabeledMethod("init", signature, isConstructor: true, "compactRepresentation"));

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeSkipped(
            signature, SkipReason.OwnedByAppleSupplement, "Type is provided by the Apple supplement package.");
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        var init = Assert.Single(report!.SkippedItems, i => i.Kind == BindingItemKind.Method && i.Name == "init");
        Assert.Equal(SkipReason.ParentTypeSuppressed, init.Reason);
        Assert.Contains(SuppressedParentSkipCause.SupplementUnprojected, init.Details!, StringComparison.Ordinal);
        Assert.True(SkipAttributionLinker.IsLoss(init));
    }

    [Theory]
    [InlineData("init", new[] { "rawRepresentation" }, "init(rawRepresentation:)")]
    [InlineData("withUnsafeBytes", new[] { "_" }, "withUnsafeBytes(_:)")]
    [InlineData("sign", new[] { "for", "arg1" }, "sign(for:_:)")]
    [InlineData("reset", new string[0], "reset()")]
    [InlineData("move", new[] { "_in" }, "move(in:)")]
    public void SwiftPrintedName_SpellsTheSelectorTheManifestRecords(string name, string[] labels, string expected)
    {
        // "_in" is the parser's C#-keyword escape of the Swift label `in`; "arg1" is its name for an
        // unlabeled parameter.
        var method = CreateLabeledMethod(name, parent: null, isConstructor: name == "init", labels);
        Assert.Equal(expected, ReportCollector.SwiftPrintedName(method));
    }

    private static (ModuleDecl Module, StructDecl Signature) CreateSignatureModule(string curve)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = "CryptoKit",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        };
        var curveDecl = NewStruct(curve, $"CryptoKit.{curve}", moduleDecl, moduleDecl);
        var signing = NewStruct("Signing", $"CryptoKit.{curve}.Signing", curveDecl, moduleDecl);
        var signature = NewStruct("ECDSASignature", $"CryptoKit.{curve}.Signing.ECDSASignature", signing, moduleDecl);
        signature.Methods.Add(CreateLabeledMethod("init", signature, isConstructor: true, "rawRepresentation"));
        signature.Methods.Add(CreateLabeledMethod("init", signature, isConstructor: true, "derRepresentation"));
        signature.Methods.Add(CreateLabeledMethod("withUnsafeBytes", signature, isConstructor: false, "_"));
        foreach (var name in new[] { "rawRepresentation", "derRepresentation" })
        {
            var property = CreateProperty(name, moduleDecl);
            property.ParentDecl = signature;
            signature.Properties.Add(property);
        }
        signing.Types.Add(signature);
        curveDecl.Types.Add(signing);
        moduleDecl.Types.Add(curveDecl);
        return (moduleDecl, signature);
    }

    private static MethodDecl CreateLabeledMethod(string name, BaseDecl? parent, bool isConstructor, params string[] labels)
    {
        var method = CreateMethod(name, parent);
        method.IsConstructor = isConstructor;
        foreach (var label in labels)
        {
            method.CSSignature.Add(new ArgumentDecl
            {
                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                Name = label,
                PrivateName = label,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = parent,
                ModuleDecl = parent?.ModuleDecl,
            });
        }
        return method;
    }

    [Fact]
    public void SupplementOwnedTypeUnderANeverPublicParent_MembersStayOnTheNeverPublicTier()
    {
        // The sticky never-public verdict wins over the supplement exemption: members under a
        // never-public chain were never consumer-visible, so they keep the generic parent-suppression
        // reason whose details token routes them to ExpectedNonPublic — not the supplement reason,
        // whose reason-tier classification would move them into the lost-public-surface arithmetic.
        var moduleDecl = CreateSuppressedParentModule();
        var parent = moduleDecl.Types[0];
        var nested = parent.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeSkipped(parent, SkipReason.ModuleInternal, "@_spi type suppressed from bindings.");
        ReportCollector.RecordTypeSkipped(
            nested, SkipReason.OwnedByAppleSupplement, "Type is provided by the Apple supplement package.");
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        var nestedRows = report!.SkippedItems
            .Where(i => i.Reason == SkipReason.ParentTypeSuppressed && i.ContainingType == "ToastModule.Toast.Style")
            .ToList();
        Assert.NotEmpty(nestedRows);
        Assert.All(nestedRows, row =>
            Assert.Equal(SkipDisposition.ExpectedNonPublic, SkipDispositionClassifier.Classify(row)));

        // The nested type's OWN row keeps its supplement reason, which the lost-surface count leaves
        // out as IsLoss does, and no member row reaches it either: nothing here is lost surface.
        var triage = SkipTriageBuilder.Build(report.SkippedItems);
        Assert.Equal(0, triage.PublicSurfaceLost);
        Assert.False(SkipAttributionLinker.IsLoss(Assert.Single(report.SkippedItems, i => i.Name == "Style")));
    }

    [Fact]
    public void NestedTypeUnderANeverPublicParent_StaysNeverPublic_WhateverItsOwnSkipReason()
    {
        // A type nested inside a never-public one is unreachable from outside the module however it
        // was skipped itself, so its members were never public surface either. Deriving the tier from
        // the nested type's own reason alone would call them a structural loss and report public
        // surface disappearing from a module that never exposed any.
        var moduleDecl = CreateSuppressedParentModule();
        var parent = moduleDecl.Types[0];
        var nested = parent.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeSkipped(parent, SkipReason.ModuleInternal, "@_spi type suppressed from bindings.");
        ReportCollector.RecordTypeSkipped(nested, SkipReason.IndeterminateStructLayout, "layout not determinable");
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        var nestedRows = report!.SkippedItems
            .Where(i => i.Reason == SkipReason.ParentTypeSuppressed && i.ContainingType == "ToastModule.Toast.Style")
            .ToList();
        Assert.NotEmpty(nestedRows);
        Assert.All(nestedRows, row =>
            Assert.Equal(SkipDisposition.ExpectedNonPublic, SkipDispositionClassifier.Classify(row)));

        // The nested type's own reason still owns the attribution, even though it does not decide the tier.
        Assert.All(nestedRows, row => Assert.Contains("IndeterminateStructLayout", row.Details!, StringComparison.Ordinal));

        var triage = SkipTriageBuilder.Build(report.SkippedItems);
        Assert.Equal(0, triage.ReviewCount);
        Assert.Equal(
            0,
            SkipTriageBuilder.Build(
                report.SkippedItems.Where(i => i.Reason == SkipReason.ParentTypeSuppressed).ToList()).PublicSurfaceLost);
    }

    [Fact]
    public void SuppressedParentType_DoesNotRestateMembersThatWereAlreadyRecorded()
    {
        // Some members of a suppressed type do get recorded on their own — the gate that fired for
        // them ran before the type-level suppression. Those keep their specific reason, and only the
        // ones nothing claimed are accounted for against the parent, so the arithmetic still closes
        // with no member counted twice.
        var moduleDecl = CreateSuppressedParentModule();
        var parent = moduleDecl.Types[0];
        var parentMethod = parent.Methods[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberSkipped(parentMethod, SkipReason.UnsupportedSignature, "already attributed");
        ReportCollector.RecordTypeSkipped(parent, SkipReason.SwiftUIView, "Type conforms to SwiftUI.View.");
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        Assert.Equal(report!.TotalMembers, report.EmittedMembers + report.SkippedMembers);
        Assert.Single(report.SkippedItems, i => i.Reason == SkipReason.UnsupportedSignature);
        Assert.DoesNotContain(
            report.SkippedItems,
            i => i.Reason == SkipReason.ParentTypeSuppressed && i.Name == parentMethod.Name);
    }

    [Fact]
    public void SuppressedParentType_DoesNotRestateMembersThatWereEmitted()
    {
        // A member with a real C# surface is not lost, whatever the type-level bookkeeping says.
        var moduleDecl = CreateSuppressedParentModule();
        var parent = moduleDecl.Types[0];
        var parentProperty = parent.Properties[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordMemberEmitted(parentProperty);
        ReportCollector.RecordTypeSkipped(parent, SkipReason.SwiftUIView, "Type conforms to SwiftUI.View.");
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        Assert.Equal(1, report!.EmittedMembers);
        Assert.Equal(report.TotalMembers, report.EmittedMembers + report.SkippedMembers);
        Assert.DoesNotContain(
            report.SkippedItems,
            i => i.Reason == SkipReason.ParentTypeSuppressed && i.Name == parentProperty.Name);
    }

    [Fact]
    public void EmittedTypeWithUnrecordedMembers_ProducesNoParentSuppressedRows()
    {
        // Scope guard: this accounts for members lost to a SUPPRESSED type. A member that went
        // unrecorded under a type that emitted is a different question entirely, and attributing it
        // to a parent suppression that never happened would be a lie.
        var moduleDecl = CreateSuppressedParentModule();
        var parent = moduleDecl.Types[0];
        var nested = parent.Types[0];

        ReportCollector.Start(moduleDecl);
        ReportCollector.RecordTypeEmitted(parent);
        ReportCollector.RecordTypeSkipped(nested, SkipReason.UnsupportedType, "nested only");
        var report = ReportCollector.Complete();
        ReportCollector.Reset();

        Assert.DoesNotContain(
            report!.SkippedItems,
            i => i.Reason == SkipReason.ParentTypeSuppressed && i.ContainingType == "ToastModule.Toast");
        Assert.Contains(
            report.SkippedItems,
            i => i.Reason == SkipReason.ParentTypeSuppressed && i.ContainingType == "ToastModule.Toast.Style");
    }

    /// <summary>
    /// A public parent type carrying member surface of its own plus two nested types that carry
    /// theirs — the shape a SwiftUI <c>View</c> with nested configuration enums has, and the shape
    /// whole-type suppression makes wholly unreachable in one step. The module carries no top-level
    /// members so <c>TotalMembers</c> is exactly this tree's member surface.
    /// </summary>
    private static ModuleDecl CreateSuppressedParentModule()
    {
        var moduleDecl = new ModuleDecl
        {
            Name = "ToastModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        };

        var parent = NewStruct("Toast", "ToastModule.Toast", moduleDecl, moduleDecl);
        parent.Methods.Add(CreateMethod("init", parent));
        parent.Properties.Add(CreateProperty("body", moduleDecl));
        parent.Properties[0].ParentDecl = parent;

        var style = NewStruct("Style", "ToastModule.Toast.Style", parent, moduleDecl);
        style.Methods.Add(CreateMethod("hash", style));
        style.Methods.Add(CreateMethod("equals", style));

        var display = NewStruct("Display", "ToastModule.Toast.Display", parent, moduleDecl);
        display.Methods.Add(CreateMethod("hash", display));

        parent.Types.Add(style);
        parent.Types.Add(display);
        moduleDecl.Types.Add(parent);
        return moduleDecl;
    }

    private static StructDecl NewStruct(string name, string qualified, BaseDecl parent, ModuleDecl moduleDecl) => new()
    {
        Name = name,
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(qualified),
        MangledName = $"$s{qualified.Length}{name}V",
        MetadataAccessor = $"$s{qualified.Length}{name}VMa",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        Subscripts = new List<SubscriptDecl>(),
        GenericParameters = new List<GenericArgumentDecl>(),
        Conformances = new List<TypeConformance>(),
        IsFrozen = true,
        ParentDecl = parent,
        ModuleDecl = moduleDecl,
    };

    /// <summary>
    /// Simple ILogger that captures log messages for assertions.
    /// </summary>
    private sealed class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }
}
