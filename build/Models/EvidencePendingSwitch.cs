// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The local-only <c>--evidence-pending</c> switch of <c>nuke binding-tests</c>. A member a branch
/// adds can plan a bridged transition that the committed lowering record
/// (<c>build/baselines/swift-lowering-evidence.json</c>) does not show yet; the generator then keeps
/// its guarded direct import, and the transition ledger cross-check fails on the evidence gap until
/// the receipts are re-recorded under every toolchain profile. The switch lets such a branch iterate
/// before that: it demotes exactly those gaps, the ones whose only reason is a receipt that does not
/// show the target, to warnings that list every member. A receipt that contradicts a plan, a recorded
/// reason a target is not shown, a missing slice, and every other check stay failures. It refuses to
/// run under CI, and nothing in a release or a pack reads it, so the default and every published
/// verdict stay fail-closed.
/// </summary>
public static class EvidencePendingSwitch
{
    /// <summary>The environment variables whose presence means a CI run (GitHub Actions sets both).</summary>
    public static readonly IReadOnlyList<string> CiVariables = new[] { "CI", "GITHUB_ACTIONS" };

    /// <summary>
    /// Whether the switch is in effect: false unless <paramref name="requested"/>; when requested,
    /// throws if any <see cref="CiVariables"/> variable is set, since a CI verdict is never pending.
    /// </summary>
    public static bool Resolve(bool requested, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (!requested)
            return false;
        foreach (var name in CiVariables)
        {
            if (environment(name) is { Length: > 0 } value)
                throw new InvalidOperationException(
                    $"--evidence-pending is local-only and refuses to run under CI ({name}={value}). " +
                    "Record the lowering receipts instead: run `swift-lowering-oracle` under each toolchain profile " +
                    "after a compile-only regeneration.");
        }
        return true;
    }

    /// <summary>
    /// Splits the evidence gaps of one check into those that still fail and those the switch demotes.
    /// Only a gap that is also in <paramref name="missingReceiptGaps"/> is ever demoted, and only when
    /// <paramref name="active"/>.
    /// </summary>
    public static (IReadOnlyList<string> Failing, IReadOnlyList<string> Pending) Split(
        IReadOnlyList<string> gaps, IReadOnlyCollection<string> missingReceiptGaps, bool active)
    {
        ArgumentNullException.ThrowIfNull(gaps);
        ArgumentNullException.ThrowIfNull(missingReceiptGaps);
        if (!active)
            return (gaps, Array.Empty<string>());
        var missing = new HashSet<string>(missingReceiptGaps, StringComparer.Ordinal);
        return (gaps.Where(g => !missing.Contains(g)).ToList(), gaps.Where(missing.Contains).ToList());
    }
}
