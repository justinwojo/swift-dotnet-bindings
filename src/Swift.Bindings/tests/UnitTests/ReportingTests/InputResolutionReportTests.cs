// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Finding 50: behavior of the ambient <see cref="InputResolutionReport"/> collector — the
/// chronological record of input-edge decisions (slice/arch/artifact selection, dependency loads)
/// that drives both the artifact manifest's input-resolution section and the
/// <c>--strict-inputs</c> fail-closed gate.
/// </summary>
public class InputResolutionReportTests
{
    [Fact]
    public void DecisionLifecycle_RetainsOrderedSnapshotsUntilReset()
    {
        InputResolutionReport.Reset();
        InputResolutionReport.RecordInfo(InputResolutionCategory.SliceSelection, "preferred slice");
        InputResolutionReport.RecordInfo(InputResolutionCategory.AbiJson, "arch-specific abi");

        Assert.False(InputResolutionReport.HasDegradations);
        var snapshot = InputResolutionReport.Decisions;
        Assert.Equal(2, snapshot.Count);
        Assert.All(snapshot, entry => Assert.Equal(InputResolutionSeverity.Info, entry.Severity));

        InputResolutionReport.RecordDegradation(InputResolutionCategory.SwiftInterface, "preferred interface absent");
        Assert.True(InputResolutionReport.HasDegradations);
        Assert.Equal(2, snapshot.Count);
        Assert.Collection(InputResolutionReport.Decisions,
            slice =>
            {
                Assert.Equal("preferred slice", slice.Detail);
                Assert.Equal(InputResolutionCategory.SliceSelection, slice.Category);
            },
            abi => Assert.Equal("arch-specific abi", abi.Detail),
            missing =>
            {
                Assert.Equal("preferred interface absent", missing.Detail);
                Assert.Equal(InputResolutionSeverity.Degradation, missing.Severity);
            });

        InputResolutionReport.Reset();
        Assert.Empty(InputResolutionReport.Decisions);
        Assert.False(InputResolutionReport.HasDegradations);
        Assert.Equal(2, snapshot.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Record_EmptyOrNullDetail_IsIgnored(string? detail)
    {
        InputResolutionReport.Reset();
        InputResolutionReport.RecordInfo(InputResolutionCategory.Tbd, detail!);
        InputResolutionReport.RecordDegradation(InputResolutionCategory.Tbd, detail!);

        Assert.Empty(InputResolutionReport.Decisions);
        Assert.False(InputResolutionReport.HasDegradations);
    }

    private static IngestionLedgerEntry LedgerEntry(string symbol, IngestionStatus status) =>
        new(
            Input: new IngestionInputIdentity("Demo", "Struct", symbol),
            Parent: null,
            Plane: IngestionPlane.Ingest,
            Cause: IngestionCause.MalformedTypeRecord,
            Referenced: null,
            Disposition: status == IngestionStatus.Quarantined
                ? IngestionDisposition.QuarantineType
                : IngestionDisposition.ReportOnly,
            ClosureEvidence: "closure proven complete",
            Status: status);

    [Fact]
    public void Escalation_UpdatesBothQuarantinesAndPreservesOtherLedgerEntries()
    {
        InputResolutionReport.Reset();
        var dropped = LedgerEntry("Dropped", IngestionStatus.Dropped);
        InputResolutionReport.RecordLedgerEntry(dropped);
        InputResolutionReport.RecordLedgerEntry(LedgerEntry("QuarantinedRoot", IngestionStatus.Quarantined));
        InputResolutionReport.RecordLedgerEntry(LedgerEntry("QuarantinedDependent", IngestionStatus.Quarantined));
        Assert.True(InputResolutionReport.HasQuarantines);

        const string escalation = "SWIFTBIND120: closure unprovable";
        InputResolutionReport.EscalateQuarantinesToFatal(escalation);

        Assert.False(InputResolutionReport.HasQuarantines);
        Assert.Equal(3, InputResolutionReport.Ledger.Count);
        Assert.Equal(dropped, InputResolutionReport.Ledger[0]);
        Assert.All(InputResolutionReport.Ledger.Skip(1), entry =>
        {
            Assert.Equal(IngestionStatus.Fatal, entry.Status);
            Assert.Equal(IngestionDisposition.ReportOnlyFatal, entry.Disposition);
            Assert.Contains(escalation, entry.ClosureEvidence);
        });
    }

    [Fact]
    public void EscalateQuarantinesToFatal_EmptyLedger_IsNoOp()
    {
        InputResolutionReport.Reset();
        InputResolutionReport.EscalateQuarantinesToFatal("reason");
        Assert.Empty(InputResolutionReport.Ledger);
    }
}
