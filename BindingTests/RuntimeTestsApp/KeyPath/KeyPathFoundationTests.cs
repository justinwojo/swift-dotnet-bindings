// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.KeyPath;

/// <summary>
/// End-to-end opaque pass-through tests for the five-class Swift KeyPath family
/// (AnyKeyPath, PartialKeyPath, KeyPath, WritableKeyPath, ReferenceWritableKeyPath).
///
/// <para>What this exercises:</para>
/// <list type="bullet">
///   <item>OUT path — Swift factory returns +1 retained class pointer; C# SafeHandle adopts.</item>
///   <item>IN path — C# borrows handle to Swift; read via <c>subscript(keyPath:)</c>.</item>
///   <item>Optional and array composition: <c>KeyPath?</c> and <c>[KeyPath]</c>.</item>
///   <item>Round-trip identity — value-equality (AnyKeyPath.==) is preserved, NOT pointer identity.</item>
///   <item>Subclass identity — declared static type drives the C# wrapper class.</item>
///   <item>Disposal — explicit Dispose runs through Arc.Release without crashing.</item>
/// </list>
///
/// <para>Pointer identity is intentionally NOT asserted: cross-module compilation can
/// emit two distinct AnyKeyPath instances for the same logical path. Value-equality
/// via Swift's <c>AnyKeyPath.==</c> (dispatched through SBW_AnyKeyPath_Equals) is the
/// contract; assertions check that.</para>
/// </summary>
public class KeyPathFoundationTests : TestBase
{
    public KeyPathFoundationTests(TestResults results) : base(results) { }

    // ---------------------------------------------------------------------------------------
    // OUT path
    // ---------------------------------------------------------------------------------------

    public void TestMakePartialPointXPath_TypeErasedValue()
    {
        using var partial = KeyPathFactory.MakePartialPointXPath();
        AssertNotNull(partial, "MakePartialPointXPath: partial erasure preserves the root type");
        AssertTrue(partial is global::Swift.PartialKeyPath<PointKP>, "MakePartialPointXPath: PartialKeyPath<PointKP>");
        AssertTrue(partial is global::Swift.AnyKeyPath, "MakePartialPointXPath: inherits AnyKeyPath");

        using var any = KeyPathFactory.MakeAnyPointXPath();
        AssertNotNull(any, "MakeAnyPointXPath: fully erased path");
        AssertTrue(any is global::Swift.AnyKeyPath, "MakeAnyPointXPath: AnyKeyPath");
    }

    public void TestMaybePath_NoneReturnsNull()
    {
        AssertNull(KeyPathFactory.MaybePath(false), "MaybePath(false): nil");
        using var some = KeyPathFactory.MaybePath(true);
        AssertNotNull(some, "MaybePath(true): a typed path");
    }

    public void TestGetAllPointPaths_ReturnsTwoTypedPaths()
    {
        var paths = KeyPathFactory.GetAllPointPaths();
        AssertNotNull(paths, "GetAllPointPaths returns non-null list");
        AssertEqual(2, paths.Count, "List has 2 elements");
        foreach (var kp in paths)
        {
            AssertNotNull(kp, "Each element is non-null");
            AssertTrue(kp is global::Swift.KeyPath<PointKP, nint>, "Each is KeyPath<PointKP, nint>");
            kp.Dispose();
        }
    }

    // ---------------------------------------------------------------------------------------
    // IN path
    // ---------------------------------------------------------------------------------------

    public void TestReadInt_DistinctPathsReadDistinctFields()
    {
        using var x = KeyPathFactory.MakePointXPath();
        AssertNotNull(x, "MakePointXPath: non-null KeyPath");
        AssertFalse(x.IsInvalid, "MakePointXPath: valid handle");
        AssertTrue(x is global::Swift.KeyPath<PointKP, nint>, "MakePointXPath: KeyPath<PointKP, nint>");
        using var y = KeyPathFactory.MakePointYPath();

        var point = new PointKP(11, 22);
        AssertEqual<nint>(11, KeyPathConsumer.ReadInt(point, x), "ReadInt through PointKP.x");
        AssertEqual<nint>(22, KeyPathConsumer.ReadInt(point, y), "ReadInt through PointKP.y");
    }

    public void TestWriteInt_MutatesValueTypeViaWritableKeyPath()
    {
        using var wkp = KeyPathFactory.MakeWritablePointXPath();
        AssertNotNull(wkp, "MakeWritablePointXPath: non-null path");
        AssertTrue(wkp is global::Swift.WritableKeyPath<PointKP, nint>, "MakeWritablePointXPath: WritableKeyPath");
        AssertTrue(wkp is global::Swift.KeyPath<PointKP, nint>, "MakeWritablePointXPath: inherits KeyPath");
        AssertTrue(wkp is global::Swift.PartialKeyPath<PointKP>, "MakeWritablePointXPath: inherits PartialKeyPath");
        AssertTrue(wkp is global::Swift.AnyKeyPath, "MakeWritablePointXPath: inherits AnyKeyPath");
        using var kpX = KeyPathFactory.MakePointXPath();
        var p = new PointKP(0, 0);

        var pMut = KeyPathConsumer.WriteInt(p, wkp, 99);
        AssertEqual<nint>(99, pMut.X, "WritableKeyPath subscript assignment is reflected in returned PointKP");
        AssertEqual<nint>(99, KeyPathConsumer.ReadInt(pMut, kpX), "Read-back of returned value via KeyPath also returns 99");
        AssertEqual<nint>(0, p.X, "Original value-type p is untouched (Swift took a copy)");
    }

    public void TestWriteIntRef_MutatesReferenceTypePropertyInPlace()
    {
        using var rwkp = KeyPathFactory.MakeReferenceWritableBoxNPath();
        AssertNotNull(rwkp, "MakeReferenceWritableBoxNPath: non-null path");
        AssertTrue(rwkp is global::Swift.ReferenceWritableKeyPath<BoxKP, nint>, "MakeReferenceWritableBoxNPath: ReferenceWritableKeyPath");
        AssertTrue(rwkp is global::Swift.WritableKeyPath<BoxKP, nint>, "MakeReferenceWritableBoxNPath: inherits WritableKeyPath");
        AssertTrue(rwkp is global::Swift.KeyPath<BoxKP, nint>, "MakeReferenceWritableBoxNPath: inherits KeyPath");
        AssertTrue(rwkp is global::Swift.PartialKeyPath<BoxKP>, "MakeReferenceWritableBoxNPath: inherits PartialKeyPath");
        AssertTrue(rwkp is global::Swift.AnyKeyPath, "MakeReferenceWritableBoxNPath: inherits AnyKeyPath");
        using var b = new BoxKP();
        AssertEqual(0, b.N, "Initial N = 0");

        KeyPathConsumer.WriteIntRef(b, rwkp, 1234);
        AssertEqual(1234, (int)b.N, "After WriteIntRef, N = 1234");
    }

    public void TestReadOrDefault_WithOptionalKeyPathNull()
    {
        var point = new PointKP(5, 6);
        AssertEqual<nint>(-1, KeyPathConsumer.ReadOrDefault(point, null, -1), "ReadOrDefault(nil): fallback");
        using var y = KeyPathFactory.MakePointYPath();
        AssertEqual<nint>(6, KeyPathConsumer.ReadOrDefault(point, y, -1), "ReadOrDefault(some y path): field value");
    }

    // ---------------------------------------------------------------------------------------
    // Round-trip + equality
    // ---------------------------------------------------------------------------------------

    public void TestRoundTrip_PreservesValueEquality()
    {
        using var original = KeyPathFactory.MakePointXPath();
        using var roundTripped = KeyPathConsumer.RoundTrip(original);
        AssertNotNull(roundTripped, "RoundTrip(PointKP.x): returns a path");
        AssertTrue(original.Equals(roundTripped), "RoundTrip(PointKP.x): equal to its input");
        AssertEqual(original.GetHashCode(), roundTripped.GetHashCode(), "RoundTrip(PointKP.x): preserves hash");

        using var sameField = KeyPathFactory.MakePointXPath();
        AssertTrue(original.Equals(sameField), "Independent PointKP.x paths compare equal");
        AssertEqual(original.GetHashCode(), sameField.GetHashCode(), "Independent PointKP.x paths hash equally");

        using var differentField = KeyPathFactory.MakePointYPath();
        AssertFalse(original.Equals(differentField), "PointKP.x and PointKP.y compare unequal");
    }

    public void TestSamePath_SwiftEqualityRoundTrips()
    {
        using var a = KeyPathFactory.MakeAnyPointXPath();
        using var b = KeyPathFactory.MakeAnyPointXPath();
        AssertTrue(KeyPathConsumer.SamePath(a, b), "Swift-side AnyKeyPath.== agrees with C# Equals");
    }

    // ---------------------------------------------------------------------------------------
    // Disposal & finalizer
    // ---------------------------------------------------------------------------------------

    public void TestDispose_IsIdempotent()
    {
        var kp = KeyPathFactory.MakePointXPath();
        kp.Dispose();
        kp.Dispose();
        AssertTrue(kp.IsClosed || kp.IsInvalid, "After Dispose, handle is closed/invalid");
    }

    public void TestFinalizer_NoCrashUnderGCPressure()
    {
        // Allocate, drop the reference, force GC. Finalizer routes through
        // SwiftReleaseTrampoline.Release; this must not crash on either Mono JIT
        // (simulator) or NativeAOT (device).
        for (int i = 0; i < 200; i++)
        {
            _ = KeyPathFactory.MakePointXPath();
        }
        ForceGC();
        // If we reach here without segfaulting, the finalizer path is sound.
    }

    public void TestRepeatedRoundTrip_NoLeakOrCrash()
    {
        // Stress the @guaranteed inbound + +1 retained outbound path. If the round-trip
        // wrapper mishandles ARC (e.g. by NOT retaining the returned argument), the
        // caller eventually receives a dangling pointer.
        using var seed = KeyPathFactory.MakePointXPath();
        for (int i = 0; i < 500; i++)
        {
            using var trip = KeyPathConsumer.RoundTrip(seed);
            AssertTrue(seed.Equals(trip), $"Iteration {i}: round-trip preserves equality");
        }
    }
}
