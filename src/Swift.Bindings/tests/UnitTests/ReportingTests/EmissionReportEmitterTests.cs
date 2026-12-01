// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Linq;

using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests that EmissionReportEmitter produces correct report structure from ModuleEmissionContext.
/// </summary>
public class EmissionReportEmitterTests
{
    [Fact]
    public void BuildReport_EmptyContext_ProducesEmptyReport()
    {
        var ctx = new ModuleEmissionContext();
        var report = EmissionReportEmitter.BuildReport(ctx, "TestModule");

        Assert.Equal("TestModule", report.Module);
        Assert.Empty(report.WrapperStrategyCounts);
        Assert.Empty(report.SkipReasons);
        Assert.Equal(0, report.ConformanceDecisions.EmittedInSource);
        Assert.Equal(0, report.ConformanceDecisions.SkippedAtEmission);
        Assert.Empty(report.SilentTombstones);
        Assert.Empty(report.WithdrawnUnits);
        Assert.Empty(report.PublicationObligations);
        Assert.Empty(report.DegradedExistentials);
        Assert.Empty(report.DegradedReverseDispatchReceivers);
        EmissionReportEmitter.AssertSilentTombstoneInvariant(ctx, "TestModule");
    }

    [Fact]
    public void Emit_PublishesAggregatedEvidenceAndWarnsOncePerDegradation()
    {
        var ctx = new ModuleEmissionContext();
        ctx.IncrementWrapperStrategy("CdeclMethod");
        ctx.IncrementWrapperStrategy("CdeclMethod");
        ctx.IncrementWrapperStrategy("CdeclProperty");
        ctx.IncrementWrapperSkipReason("methodLevelGenerics");
        ctx.IncrementWrapperSkipReason("methodLevelGenerics");
        ctx.IncrementWrapperSkipReason("inoutParams");
        ctx.RecordConformanceDecision("ProtoA", true, null);
        ctx.RecordConformanceDecision("ProtoB", true, null);
        ctx.RecordConformanceDecision("ProtoC", false, "HasSelfRequirement");

        ctx.AddSilentTombstone("WeatherKit.Forecast");
        ctx.AddSilentTombstone("StoreKit.VerificationResult");
        ctx.AddSilentTombstone("WeatherKit.Forecast");
        ctx.AddSilentTombstone("");
        ctx.AddSilentTombstone(null!);
        ctx.AddEmittedOpaqueType("WeatherKit.Forecast");
        ctx.AddEmittedOpaqueType("StoreKit.VerificationResult");
        ctx.AddEmittedOpaqueType("TestModule.AdditionalOpaqueType");

        // A PAT existential that falls back to object must trigger SWIFTBIND023 once per type, across emission sites.
        Assert.True(ctx.TryRecordExistentialDegradation("any Shape"), "first occurrence of any Shape");
        Assert.True(ctx.TryRecordExistentialDegradation("any AttributeKind"), "first occurrence of any AttributeKind");
        Assert.False(ctx.TryRecordExistentialDegradation("any Shape"), "repeated occurrence of any Shape");
        Assert.False(ctx.TryRecordExistentialDegradation(""), "empty existential");
        Assert.False(ctx.TryRecordExistentialDegradation(null!), "null existential");
        Assert.Equal(2, ctx.DegradedExistentials.Count);

        // A suppressed proxy leaves a fail-fast receiver stub, with one SWIFTBIND061 per affected member.
        const string setter = "BoxableSink.boxable setter";
        const string method = "BoxableAccepting.consume()";
        Assert.True(ctx.TryRecordDegradedReverseDispatchReceiver(setter), setter);
        Assert.True(ctx.TryRecordDegradedReverseDispatchReceiver(method), method);
        Assert.False(ctx.TryRecordDegradedReverseDispatchReceiver(setter), $"repeated {setter}");
        Assert.False(ctx.TryRecordDegradedReverseDispatchReceiver(""), "empty receiver");
        Assert.False(ctx.TryRecordDegradedReverseDispatchReceiver(null!), "null receiver");
        Assert.Equal(2, ctx.DegradedReverseDispatchReceivers.Count);

        var units = System.Collections.Immutable.ImmutableArray.Create(
            DeclId.Create("TestModule", "T", BindingItemKind.Method, "foo").Unit(RecoveryScope.LeafApi),
            DeclId.Create("TestModule", "T", BindingItemKind.Property, "bar").Unit(RecoveryScope.AccessorGroup));
        var evidence = WithdrawalEvidence.FromController(new Diagnostics.WrapperRecoveryResult
        {
            Converged = true, Cause = Diagnostics.WrapperRecoveryFailureCause.None, Rounds = 2, Denylist = units,
        }, swiftConfigured: true, csharpConfigured: false);
        var ledger = PublicationObligationLedgerBuilder.Build(new PublicationEvidence
        {
            HasWrapperSurface = true,
            WrapperVerifySliceCompiledClean = true,
            CSharpVerified = true,
            AbiContractValidated = true,
            InputGraphClosed = true,
            RetainedDeclarationsFullyParsed = true,
        });
        var logger = new CapturingLogger();
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            EmissionReportEmitter.Emit(ctx, "TestModule", directory, logger, evidence, ledger);
            var json = JObject.Parse(File.ReadAllText(Path.Combine(directory, "binding-emission-report.json")));
            Assert.Equal("TestModule", json.Value<string>("module"));
            (string Section, string Key, int Count)[] expectedCounts =
            [
                ("wrapperStrategyCounts", "CdeclMethod", 2),
                ("wrapperStrategyCounts", "CdeclProperty", 1),
                ("skipReasons", "methodLevelGenerics", 2),
                ("skipReasons", "inoutParams", 1),
                ("conformanceDecisions", "emittedInSource", 2),
                ("conformanceDecisions", "skippedAtEmission", 1),
            ];
            Assert.All(expectedCounts, entry =>
                Assert.Equal(entry.Count, json[entry.Section]!.Value<int>(entry.Key)));
            var conformances = json["conformanceDecisions"]!;
            Assert.Contains("Pattern 1", conformances.Value<string>("note"));
            Assert.Contains("EveryProtocol", conformances.Value<string>("note"));
            Assert.Equal(new[] { "StoreKit.VerificationResult", "WeatherKit.Forecast" }, json["silentTombstones"]!.Values<string>());
            Assert.Equal(new[] { "TestModule.T.bar (accessor-group)", "TestModule.T.foo (leaf-api)" },
                json["withdrawnUnits"]!.Values<string>());
            var obligations = Assert.IsType<JArray>(json["publicationObligations"]);
            Assert.Equal(Enumerable.Range(1, 15), obligations.Select(entry => entry.Value<int>("Number")));
            Assert.Contains(obligations, entry => entry.Value<string>("Verdict") == "ProvenByConstruction");
            Assert.All(obligations, entry => Assert.Equal(JTokenType.String, entry["Verdict"]!.Type));

            var existentials = new[] { "any AttributeKind", "any Shape" };
            var receivers = new[] { method, setter };
            Assert.Equal(existentials, json["degradedExistentials"]!.Values<string>());
            Assert.Equal(receivers, json["degradedReverseDispatchReceivers"]!.Values<string>());
            AssertWarnings(logger, "SWIFTBIND023", existentials);
            AssertWarnings(logger, "SWIFTBIND061", receivers);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void AssertWarnings(CapturingLogger logger, string code, string[] subjects)
    {
        var warnings = logger.Entries.Where(entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains(code, StringComparison.Ordinal)).ToArray();
        Assert.True(warnings.Length == subjects.Length, $"{code} expected {subjects.Length} warnings, got {warnings.Length}");
        Assert.All(subjects, subject => Assert.Single(warnings, entry => entry.Message.Contains(subject, StringComparison.Ordinal)));
    }

    [Fact]
    public void IsSilentTombstone_ReturnsTrueForRegisteredType()
    {
        var ctx = new ModuleEmissionContext();
        ctx.AddSilentTombstone("WeatherKit.Forecast");

        Assert.True(ctx.IsSilentTombstone("WeatherKit.Forecast"));
        Assert.False(ctx.IsSilentTombstone("WeatherKit.Weather"));
        Assert.False(ctx.IsSilentTombstone(""));
    }

    [Fact]
    public void AssertSilentTombstoneInvariant_RegisteredButNotEmitted_Throws()
    {
        var ctx = new ModuleEmissionContext();
        ctx.AddSilentTombstone("MusicKit.MusicAttributeProperty");
        ctx.AddSilentTombstone("MusicKit.RegisteredButNotEmitted");
        ctx.AddEmittedOpaqueType("MusicKit.MusicAttributeProperty");

        var ex = Assert.Throws<InvalidOperationException>(
            () => EmissionReportEmitter.AssertSilentTombstoneInvariant(ctx, "MusicKit"));
        Assert.Contains("MusicKit.RegisteredButNotEmitted", ex.Message);
        Assert.Contains("Silent tombstone invariant violated", ex.Message);
        Assert.Contains("module 'MusicKit'", ex.Message);
    }

    [Fact]
    public void EmitDegradationDiagnostics_ReportsEachCommentDropAndObjectDegradation()
    {
        var report = new BindingReport { ModuleName = "TestModule" };
        report.UnsupportedCommentDrops.Add("Unsupported: type 'Widget' — unsupported type");
        report.UnsupportedCommentDrops.Add("Unsupported: method 'Fetch' — unsupported existential");
        report.ObjectDegradations.Add("any AttributeKind");
        report.ObjectDegradations.Add("any Shape");
        var logger = new CapturingLogger();

        EmissionReportEmitter.EmitDegradationDiagnostics(report, logger);

        // Every Unsupported comment-drop gets one warning naming the dropped declaration.
        AssertWarnings(logger, "SWIFTBIND025", ["type 'Widget'", "method 'Fetch'"]);
        // Every bare-object degradation gets one warning naming the original Swift type.
        AssertWarnings(logger, "SWIFTBIND026", ["any AttributeKind", "any Shape"]);
    }

    [Fact]
    public void EmitDegradationDiagnostics_EmptyReport_LogsNothing()
    {
        // No degradations recorded → no SB025/SB026 noise.
        var report = new BindingReport { ModuleName = "TestModule" };
        var logger = new CapturingLogger();

        EmissionReportEmitter.EmitDegradationDiagnostics(report, logger);

        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("SWIFTBIND025"));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("SWIFTBIND026"));
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
