// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.MemoryManagement;

/// <summary>
/// Accounting probes for an <c>Optional</c> of a generic parameter read through a property getter.
/// Two getter routes reach this shape, and each owned a value it did not release:
/// <list type="bullet">
/// <item>A getter on the direct Swift-convention import returns the <c>SwiftOptional&lt;T&gt;</c>
/// carrier, which holds a <c>+1</c> of the payload. Reading the public <c>T?</c> property copied the
/// value out of the carrier and left the carrier to its finalizer, so the payload stayed alive until
/// a GC ran. The probe reads the live count without collecting.</item>
/// <item>A decomposed <c>@_cdecl</c> getter writes the payload into a buffer and its flag into a
/// separate byte. The read assumed every non-class carrier adopts that buffer; a carrier that copies
/// out of it (a frozen struct holding a reference) left the buffer and its <c>+1</c> behind on every
/// read, which no GC recovers.</item>
/// </list>
/// The Swift fixtures record into the counters <see cref="LifetimeTracker"/> reads, so a leaked
/// reference shows as a live <c>TrackedRef</c> that should have been deallocated.
/// </summary>
public class GenericOptionalAccessorLifetimeTests : TestBase
{
    public GenericOptionalAccessorLifetimeTests(TestResults results) : base(results) { }

    private const int Reads = 50;

    private static void DrainFinalizers()
    {
        for (int i = 0; i < 4; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        GC.Collect();
    }

    /// <summary>
    /// Direct-convention getter (<c>StaticChoice&lt;Value&gt;.boxed</c>): once every value the test
    /// holds is disposed, nothing may still reference the payload. The count is read before any
    /// collection, so a carrier waiting on its finalizer shows up as one live <c>TrackedRef</c>.
    /// </summary>
    public void TestDirectGenericOptionalGetterReleasesCarrierOnReturn()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        var (value, liveAfterDispose) = LifetimeTracker.RunIsolated(() =>
        {
            int read;
            using (var seed = TestLibFunctions.MakeTrackedRefStruct(7))
            using (var choice = StaticChoice<TrackedRefStruct>.Wrapping(seed))
            {
                using var boxed = choice.Boxed;
                read = boxed?.Value ?? -1;
            }
            return (read, LifetimeTracker.GetStats().live);
        });

        AssertEqual(7, value, "StaticChoice<TrackedRefStruct>.Boxed returns the wrapped payload");
        AssertEqual(0, liveAfterDispose,
            "the getter's SwiftOptional carrier must be released when the getter returns, not at finalization");

        DrainFinalizers();
        LifetimeTracker.AssertNoLeaks("direct generic Optional getter");
    }

    /// <summary>
    /// The direct-convention getter's None case still reads as null and owns nothing.
    /// </summary>
    public void TestDirectGenericOptionalGetterNoneIsNull()
    {
        using var empty = StaticChoice<TrackedRefStruct>.GetEmpty();
        AssertNull(empty.Boxed, "StaticChoice<TrackedRefStruct>.GetEmpty().Boxed is nil");
    }

    /// <summary>
    /// Decomposed getter, copying carrier: <c>FrozenTrackedRefStruct</c> copies its payload out of
    /// the result buffer, so the buffer still holds the <c>+1</c> Swift wrote. Every read must
    /// release it; the leak this guards against survives any number of collections.
    /// </summary>
    public void TestDecomposedGenericOptionalGetterReleasesCopyingCarrier()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        int lastRead = LifetimeTracker.RunIsolated(() =>
        {
            int read = -1;
            using var seed = TestLibFunctions.MakeFrozenTrackedRefStruct(11);
            using var holder = new OptionalGenericHolder<FrozenTrackedRefStruct>(seed);
            for (int i = 0; i < Reads; i++)
            {
                using var stored = holder.Stored;
                read = stored?.Value ?? -1;
            }
            return read;
        });

        AssertEqual(11, lastRead, "OptionalGenericHolder<FrozenTrackedRefStruct>.Stored returns the stored payload");
        DrainFinalizers();
        LifetimeTracker.AssertNoLeaks("decomposed generic Optional getter, copying carrier");
    }

    /// <summary>
    /// Decomposed getter, adopting carrier: <c>TrackedRefStruct</c> takes the buffer over, so the
    /// getter must neither free nor destroy it. A cleanup that did would double-release here.
    /// </summary>
    public void TestDecomposedGenericOptionalGetterBalancesAdoptingCarrier()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        int lastRead = LifetimeTracker.RunIsolated(() =>
        {
            int read = -1;
            using var seed = TestLibFunctions.MakeTrackedRefStruct(13);
            using var holder = new OptionalGenericHolder<TrackedRefStruct>(seed);
            for (int i = 0; i < Reads; i++)
            {
                using var stored = holder.Stored;
                read = stored?.Value ?? -1;
            }
            return read;
        });

        AssertEqual(13, lastRead, "OptionalGenericHolder<TrackedRefStruct>.Stored returns the stored payload");
        DrainFinalizers();
        LifetimeTracker.AssertNoLeaks("decomposed generic Optional getter, adopting carrier");
    }

    /// <summary>
    /// Decomposed getter, Swift class: the buffer holds the instance pointer at <c>+1</c>, which
    /// the returned wrapper adopts. Reads balance once the wrappers are gone.
    /// </summary>
    public void TestDecomposedGenericOptionalGetterBalancesClass()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        int lastRead = LifetimeTracker.RunIsolated(() =>
        {
            int read = -1;
            using var seed = new TrackedRef(17);
            using var holder = new OptionalGenericHolder<TrackedRef>(seed);
            for (int i = 0; i < Reads; i++)
            {
                using var stored = holder.Stored;
                read = stored?.Tag ?? -1;
            }
            return read;
        });

        AssertEqual(17, lastRead, "OptionalGenericHolder<TrackedRef>.Stored returns the stored instance");
        DrainFinalizers();
        LifetimeTracker.AssertNoLeaks("decomposed generic Optional getter, class");
    }

    /// <summary>
    /// Decomposed getter, None: Swift writes no payload, so the cleanup must not destroy the
    /// zeroed buffer as though it held one.
    /// </summary>
    public void TestDecomposedGenericOptionalGetterNoneOwnsNothing()
    {
        using var holder = new OptionalGenericHolder<FrozenTrackedRefStruct>(null);
        for (int i = 0; i < Reads; i++)
            AssertNull(holder.Stored, "OptionalGenericHolder<FrozenTrackedRefStruct>(nil).Stored is nil");
    }
}
