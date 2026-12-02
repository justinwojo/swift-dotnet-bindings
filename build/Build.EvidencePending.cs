// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using Nuke.Common;
using Serilog;

partial class Build
{
    // Local iteration only (EvidencePendingSwitch): demotes a lowering-evidence gap whose only reason
    // is a receipt the committed record does not hold yet. Refused under CI; no release path passes it.
    [Parameter("LOCAL ONLY: report a planned bridge whose only lowering-evidence gap is a missing receipt as a warning " +
               "instead of failing the transition ledger cross-check. Refused under CI.")]
    readonly bool EvidencePending;

    bool? evidencePendingActive;

    /// <summary>Settles the switch up front: refused under CI before any step runs, announced otherwise.</summary>
    void AnnounceEvidencePending()
    {
        if (EvidencePendingActive)
            Log.Debug("--evidence-pending is in effect for this run.");
    }

    /// <summary>Whether <c>--evidence-pending</c> is in effect; throws under CI. Announced once, loudly.</summary>
    bool EvidencePendingActive
    {
        get
        {
            if (evidencePendingActive is { } known)
                return known;
            var active = EvidencePendingSwitch.Resolve(EvidencePending, Environment.GetEnvironmentVariable);
            if (active)
                Log.Warning("--evidence-pending: a planned bridge with no lowering receipt is reported, not failed. " +
                            "This run is not a qualifying pass; record the receipts before the batch gate.");
            evidencePendingActive = active;
            return active;
        }
    }
}
