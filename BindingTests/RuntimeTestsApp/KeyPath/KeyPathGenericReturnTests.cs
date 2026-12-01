// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.KeyPath;

/// <summary>
/// Runtime coverage for the AppIntents 0.12.0 EntityQuerySort&lt;Entity&gt;.by shape:
/// a generic host type whose instance accessor returns
/// <see cref="global::Swift.PartialKeyPath{TRoot}"/> parameterised by the host's
/// own generic argument. Two surfaces exercised end-to-end:
///
/// <list type="bullet">
///   <item><c>KeyPathGenericSort&lt;TElement&gt;</c> — generic struct host;
///     mirrors <c>EntityQuerySort</c> exactly (non-frozen struct → C# class with
///     SafeHandle).</item>
///   <item><c>KeyPathGenericContainer&lt;TElement&gt;</c> — generic class host.</item>
/// </list>
///
/// <para>Both hosts ship a <c>by:</c> stored property + <c>lookup</c> computed
/// accessor returning <c>PartialKeyPath&lt;TElement&gt;</c>. The constructors
/// previously routed through the <c>[Obsolete(SB0001)]</c> direct-<c>CallConvSwift</c>
/// fallback and seeded heap corruption that crashed the second call to
/// <c>KeyPathFactory.MakeReferenceWritableBoxNPath()</c>; the static-factory dispatch
/// path now widened in <c>GenericDispatchEmitter.CanEmitStaticDispatch</c> for the
/// KeyPath family routes the construction through a normalized
/// <c>(resultPtr, by: UnsafeRawPointer, T_metadata)</c> @_cdecl wrapper, eliminating
/// the SB0001 warning and the runtime corruption.</para>
/// </summary>
public class KeyPathGenericReturnTests : TestBase
{
    public KeyPathGenericReturnTests(TestResults results) : base(results) { }

    public void TestKeyPathGenericSort_ByAccessorReturnsTypedPartialKeyPath()
    {
        using var seed = KeyPathFactory.MakeReferenceWritableBoxNPath();
        using var sort = new KeyPathGenericSort<BoxKP>(seed);
        using var stored = sort.By;
        using var computed = sort.Lookup;
        AssertTrue(stored is global::Swift.PartialKeyPath<BoxKP>, "GenericSort.By: typed non-null path");
        AssertTrue(computed is global::Swift.PartialKeyPath<BoxKP>, "GenericSort.Lookup: typed non-null path");

        using var container = new KeyPathGenericContainer<BoxKP>(seed);
        using var containerStored = container.By;
        using var containerComputed = container.Lookup;
        AssertTrue(containerStored is global::Swift.PartialKeyPath<BoxKP>, "GenericContainer.By: typed non-null path");
        AssertTrue(containerComputed is global::Swift.PartialKeyPath<BoxKP>, "GenericContainer.Lookup: typed non-null path");
    }

    public void TestKeyPathGenericSettableSort_SetterStoresIncomingKeyPath()
    {
        // The getter alone cannot distinguish a setter that stored the incoming key path from one
        // that stored garbage the getter happens to hand back, so the read-back goes through
        // IntValue — a separate member that actually applies the stored key path to a value.
        using var xPath = KeyPathFactory.MakePartialPointXPath();
        using var sort = new KeyPathGenericSettableSort<PointKP>(xPath);
        var point = new PointKP(3, 7);
        AssertEqual(3, (int)sort.IntValue(point), "seeded key path projects PointKP.x");

        using var yPath = KeyPathFactory.MakePartialPointYPath();
        sort.By = yPath;
        AssertEqual(7, (int)sort.IntValue(point), "setter stored the key path it was handed");
    }

    public void TestKeyPathGenericTypedSort_KeyPathArityTwoCtor()
    {
        using var readPath = KeyPathFactory.MakePointXPath();
        using var typed = new KeyPathGenericTypedSort<PointKP>(readPath);
        using var typedResult = typed.Kp;
        AssertTrue(typedResult is global::Swift.KeyPath<PointKP, nint>, "TypedSort.Kp: non-null KeyPath<PointKP, nint>");

        using var writePath = KeyPathFactory.MakeWritablePointXPath();
        using var writable = new KeyPathGenericWritableSort<PointKP>(writePath);
        using var writableResult = writable.Kp;
        AssertTrue(writableResult is global::Swift.WritableKeyPath<PointKP, nint>,
            "WritableSort.Kp: non-null WritableKeyPath<PointKP, nint>");
    }

    public void TestKeyPathGenericRefSort_ReferenceWritableKeyPathArityTwoCtor()
    {
        using var seedPath = KeyPathFactory.MakeReferenceWritableBoxNPath();
        using var sort = new KeyPathGenericRefSort<BoxKP>(seedPath);
        using var kp = sort.Kp;
        AssertNotNull(kp, "RefSort.Kp returns non-null ReferenceWritableKeyPath");
        AssertTrue(kp is global::Swift.ReferenceWritableKeyPath<BoxKP, nint>, "RefSort.Kp is typed ReferenceWritableKeyPath<BoxKP, nint>");
    }
}
