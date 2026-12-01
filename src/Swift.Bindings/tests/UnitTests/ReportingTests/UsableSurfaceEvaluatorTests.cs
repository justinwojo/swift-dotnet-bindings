// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Pins the D-R6 usable-surface predicate: a degenerate binding that still exposes something callable
/// ships; one exposing nothing usable fails closed. Both arms (usable member OR non-tombstone type) and
/// the tombstone-netting are exercised, since a tombstone-only type-set reads as usable if not netted out.
/// </summary>
public class UsableSurfaceEvaluatorTests
{
    private static BindingReport Report(int emittedTypes, int emittedMembers) => new()
    {
        ModuleName = "Test",
        EmittedTypes = emittedTypes,
        EmittedMembers = emittedMembers,
    };

    [Fact]
    public void Evaluate_AcceptsMembersOrAnyRemainingNonTombstoneType()
    {
        (string Case, int Types, int Members, int Tombstones)[] usable =
        [
            ("free functions only", 0, 4, 0),
            ("value types without members", 2, 0, 0),
            ("one usable type alongside tombstones", 3, 0, 2),
            ("usable members with tombstone-only types", 1, 2, 1),
        ];

        Assert.All(usable, entry => Assert.True(
            UsableSurfaceEvaluator.Evaluate(Report(entry.Types, entry.Members), entry.Tombstones).HasUsableSurface,
            entry.Case));
    }

    [Fact]
    public void Evaluate_AllTypesAreTombstones_NoMembers_FailsClosed()
    {
        // Every emitted type degraded to an opaque tombstone (zero usable members) and nothing else was
        // emitted → nothing callable → fail closed.
        var result = UsableSurfaceEvaluator.Evaluate(Report(emittedTypes: 3, emittedMembers: 0), silentTombstoneCount: 3);
        Assert.False(result.HasUsableSurface);
        Assert.Contains("tombstone", result.Reason);
    }

    [Fact]
    public void Evaluate_NothingEmitted_FailsClosed()
    {
        var result = UsableSurfaceEvaluator.Evaluate(Report(emittedTypes: 0, emittedMembers: 0), silentTombstoneCount: 0);
        Assert.False(result.HasUsableSurface);
        Assert.Contains("no types or members", result.Reason);
    }

}
