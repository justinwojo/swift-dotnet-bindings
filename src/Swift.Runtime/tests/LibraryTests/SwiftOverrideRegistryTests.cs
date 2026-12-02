// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using Swift.Runtime.InteropServices;
using Xunit;

namespace Swift.Runtime.Tests;

/// <summary>
/// The registration behind C# override dispatch: ids, admission of a live object, revocation by
/// Dispose, the lifetime-error report for a collected object, KeepAliveUntilDisposed, and which
/// C# declarations count as overriding a bound member.
/// </summary>
[Collection(nameof(SwiftOverrideRegistryTests))]
public unsafe class SwiftOverrideRegistryTests
{
    private static long s_currentId;

    private static long CurrentId(IntPtr self) => s_currentId;

    private static bool Admit(long id, out object? peer) =>
        SwiftOverrideRegistry.TryAdmit(id, IntPtr.Zero, &CurrentId, "Module.Host.member(_:)", out peer);

    [Fact]
    public void Ids_AreNonZeroAndNeverReused()
    {
        var ids = Enumerable.Range(0, 100).Select(_ => SwiftOverrideRegistry.Register(new object())).ToList();

        Assert.DoesNotContain(0L, ids);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal(ids.OrderBy(i => i), ids);
    }

    [Fact]
    public void LiveRegistration_AdmitsTheSameObject()
    {
        var peer = new object();
        var id = SwiftOverrideRegistry.Register(peer);

        Assert.True(Admit(id, out var admitted));
        Assert.Same(peer, admitted);
        GC.KeepAlive(peer);
    }

    [Fact]
    public void RevokedRegistration_IsRefusedWithoutAReport()
    {
        var reports = new List<string>();
        SwiftOverrideRegistry.CollectedPeerDiagnosticForTesting = reports.Add;
        try
        {
            var peer = new object();
            var id = SwiftOverrideRegistry.Register(peer);
            // Dispose clears the id on the Swift instance before revoking.
            s_currentId = 0;
            SwiftOverrideRegistry.Revoke(id);

            Assert.False(Admit(id, out var admitted));
            Assert.Null(admitted);
            Assert.Empty(reports);
            GC.KeepAlive(peer);
        }
        finally
        {
            SwiftOverrideRegistry.CollectedPeerDiagnosticForTesting = null;
        }
    }

    [Fact]
    public void CollectedObject_IsReportedNamingMemberTypeAndRemedy()
    {
        var reports = new List<string>();
        SwiftOverrideRegistry.CollectedPeerDiagnosticForTesting = reports.Add;
        try
        {
            var (id, weak) = RegisterUnreferenced();
            CollectUntilDead(weak);
            Assert.False(weak.IsAlive);

            Assert.False(Admit(id, out _));

            var report = Assert.Single(reports);
            Assert.Contains("Module.Host.member(_:)", report);
            Assert.Contains(nameof(Overriding), report);
            Assert.Contains("KeepAliveUntilDisposed", report);
        }
        finally
        {
            SwiftOverrideRegistry.CollectedPeerDiagnosticForTesting = null;
        }
    }

    [Fact]
    public void UnknownIdTheInstanceStillCarries_IsReportedAsCollected()
    {
        // An entry pruned after its object was collected: the Swift instance still carries the id.
        var reports = new List<string>();
        SwiftOverrideRegistry.CollectedPeerDiagnosticForTesting = reports.Add;
        try
        {
            const long prunedId = long.MaxValue - 7;
            s_currentId = prunedId;

            Assert.False(Admit(prunedId, out _));
            Assert.Single(reports);
        }
        finally
        {
            s_currentId = 0;
            SwiftOverrideRegistry.CollectedPeerDiagnosticForTesting = null;
        }
    }

    [Fact]
    public void KeepAlive_HoldsTheObjectUntilRevoked()
    {
        var (id, weak) = RegisterUnreferenced(keepAlive: true);
        CollectUntilDead(weak);
        Assert.True(weak.IsAlive);
        Assert.True(Admit(id, out var admitted));
        Assert.NotNull(admitted);
        admitted = null;

        SwiftOverrideRegistry.Revoke(id);
        CollectUntilDead(weak);
        Assert.False(weak.IsAlive);
    }

    [Fact]
    public void KeepAlive_RefusesAnUnregisteredOrRevokedObject()
    {
        Assert.False(SwiftOverrideRegistry.KeepAlive(new object()));

        var peer = new object();
        var id = SwiftOverrideRegistry.Register(peer);
        SwiftOverrideRegistry.Revoke(id);
        Assert.False(SwiftOverrideRegistry.KeepAlive(peer));
    }

    // ==================== Override detection ====================

    public class Bound
    {
        public virtual int Transform(int x) => x;
        public virtual int Transform(long x) => (int)x;
        public virtual int Adjust(int x) => x;
        public virtual Bound Make() => this;
        public virtual Bound Make(int seed) => this;
        public virtual Bound Make(long seed) => this;
    }

    public class BoundChild : Bound
    {
        // A generated override: declared on the bound side, so not a consumer override.
        public override int Adjust(int x) => x + 1;
    }

    public class Overriding : BoundChild
    {
        public override int Transform(int x) => 1;
    }

    public class OverridingDeeper : Overriding
    {
        public override int Adjust(int x) => 2;
    }

    public class Hiding : Bound
    {
        public new int Transform(int x) => 3;
    }

    // A helper of the same name and parameters, generic, beside the override.
    public class OverridingWithGenericHelper : BoundChild
    {
        public override int Transform(int x) => 5;
        public int Transform<T>(int x) => 6;
    }

    // A covariant-return override of a class result.
    public class CovariantOverriding : BoundChild
    {
        public override CovariantOverriding Make() => this;
    }

    // A covariant override of one overload: Make(int) widens to it but is not overridden.
    public class CovariantOverridingAWiderOverload : BoundChild
    {
        public override CovariantOverridingAWiderOverload Make(long seed) => this;
    }

    // A covariant override of a covariant override.
    public class CovariantOverridingAgain : CovariantOverriding
    {
        public override CovariantOverridingAgain Make() => this;
    }

    // A covariant override of the consumer's own new slot, not of the bound one.
    public class NewMakeSlot : BoundChild
    {
        public new virtual Bound Make() => this;
    }

    public class CovariantOverridingANewSlot : NewMakeSlot
    {
        public override CovariantOverridingANewSlot Make() => this;
    }

    // Overriding's override is still what a Bound-typed call reaches, under a leaf's new member.
    public class OverridingThenHiding : Overriding
    {
        public new int Transform(int x) => 4;
    }

    [Theory]
    [InlineData(typeof(Overriding), typeof(BoundChild), "Transform", typeof(int), true)]
    [InlineData(typeof(Overriding), typeof(BoundChild), "Transform", typeof(long), false)]
    [InlineData(typeof(Overriding), typeof(BoundChild), "Adjust", typeof(int), false)]
    [InlineData(typeof(OverridingDeeper), typeof(BoundChild), "Adjust", typeof(int), true)]
    [InlineData(typeof(BoundChild), typeof(Bound), "Adjust", typeof(int), true)]
    [InlineData(typeof(BoundChild), typeof(BoundChild), "Adjust", typeof(int), false)]
    [InlineData(typeof(Hiding), typeof(Bound), "Transform", typeof(int), false)]
    [InlineData(typeof(OverridingThenHiding), typeof(BoundChild), "Transform", typeof(int), true)]
    [InlineData(typeof(OverridingWithGenericHelper), typeof(BoundChild), "Transform", typeof(int), true)]
    public void IsOverridden_CountsOnlyOverridesBelowTheAllocatingClass(
        [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)] Type actual,
        Type allocating, string name, Type parameter, bool expected)
    {
        Assert.Equal(expected, SwiftOverrideRegistry.IsOverridden(actual, allocating, typeof(Bound), name, new[] { parameter }));
    }

    [Fact]
    public void IsOverridden_CountsACovariantReturnOverride()
    {
        Assert.True(SwiftOverrideRegistry.IsOverridden(typeof(CovariantOverriding), typeof(BoundChild), typeof(Bound), "Make", Type.EmptyTypes));
        Assert.False(SwiftOverrideRegistry.IsOverridden(typeof(Overriding), typeof(BoundChild), typeof(Bound), "Make", Type.EmptyTypes));
        Assert.True(SwiftOverrideRegistry.IsOverridden(typeof(CovariantOverridingAgain), typeof(BoundChild), typeof(Bound), "Make", Type.EmptyTypes));
    }

    [Fact]
    public void IsOverridden_CountsACovariantOverrideOnlyForTheSlotItOverrides()
    {
        Assert.True(SwiftOverrideRegistry.IsOverridden(typeof(CovariantOverridingAWiderOverload), typeof(BoundChild), typeof(Bound), "Make", new[] { typeof(long) }));
        Assert.False(SwiftOverrideRegistry.IsOverridden(typeof(CovariantOverridingAWiderOverload), typeof(BoundChild), typeof(Bound), "Make", new[] { typeof(int) }));
        Assert.False(SwiftOverrideRegistry.IsOverridden(typeof(CovariantOverridingANewSlot), typeof(BoundChild), typeof(Bound), "Make", Type.EmptyTypes));
    }

    [Fact]
    public void IsOverridden_ThrowsWhenTheBoundMemberIsMissing()
    {
        Assert.Throws<InvalidOperationException>(() =>
            SwiftOverrideRegistry.IsOverridden(typeof(Overriding), typeof(Bound), typeof(Bound), "Missing", Type.EmptyTypes));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (long Id, WeakReference Weak) RegisterUnreferenced(bool keepAlive = false)
    {
        long id = 0;
        WeakReference? weak = null;
        var thread = new Thread(() =>
        {
            var peer = new Overriding();
            id = SwiftOverrideRegistry.Register(peer);
            if (keepAlive)
                Assert.True(SwiftOverrideRegistry.KeepAlive(peer));
            weak = new WeakReference(peer);
        });
        thread.Start();
        thread.Join();
        return (id, weak!);
    }

    private static void CollectUntilDead(WeakReference weak)
    {
        for (var i = 0; i < 10 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }
}
