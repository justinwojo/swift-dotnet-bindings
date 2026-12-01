// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using Swift;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Tests for FORWARD-ONLY (read-only) protocol proxies whose protocol cannot host an
/// EveryProtocol reverse-dispatch conformance but whose <c>any P</c> existential is a valid
/// READ target through its own witness table.
///
/// Reproduces RealityFoundation <c>ModelComponent.materials -&gt; [any Material]</c>: the
/// <c>Material</c> proxy was fully suppressed (it can't host a reverse conformance — an
/// <c>__</c>-prefixed hidden requirement is stripped from the framework ABI), so the getter
/// emitted <c>throw new NotSupportedException("Protocol proxy not available...")</c>. The
/// fix admits these protocols as forward-only proxies, so the getter projects the existential.
///
/// The hidden-requirement shape is not reproducible on this test library's toolchain (the
/// digester keeps <c>__</c> names here), so the IDENTICAL forward-read mechanism is exercised
/// through the deterministic <c>InheritsUnsatisfiedStdlibProtocol</c> shape:
/// <c>ForwardReadableTrait: CustomStringConvertible</c> and the literal PhysicsJoint shape
/// <c>ForwardReadableJoint: Equatable</c>. Before the fix every getter below threw
/// <see cref="NotSupportedException"/>.
/// </summary>
public class ForwardOnlyProxyTests : TestBase
{
    public ForwardOnlyProxyTests(TestResults results) : base(results) { }

    public void TestScalarExistentialGetterRoundTrips()
    {
        using var vendor = new ForwardReadableVendor();
        {
            var primary = vendor.Primary;
            using var primaryOwner = primary as IDisposable;
            AssertNotNull(primary, "Primary projects the forward-only existential");
            AssertEqual("solo", primary.DisplayName, "Primary.DisplayName through its witness");
            AssertEqual("summary(solo)", primary.GetSummary(), "Primary.GetSummary() through its witness");
        }

        {
            var made = vendor.MakePrimary();
            using var madeOwner = made as IDisposable;
            AssertNotNull(made, "MakePrimary projects the forward-only existential");
            AssertEqual("solo", made.DisplayName, "MakePrimary().DisplayName through its witness");
        }

        {
            var maybe = vendor.Maybe;
            using var maybeOwner = maybe as IDisposable;
            AssertNotNull(maybe, "Maybe projects the optional forward-only existential");
            AssertEqual("solo", maybe!.DisplayName, "Maybe.DisplayName through its witness");
        }
    }

    public void TestExistentialArrayGetterRoundTrips()
    {
        using var vendor = new ForwardReadableVendor();
        var all = vendor.All;
        AssertNotNull(all, "All projects the forward-only existential array");
        try
        {
            AssertEqual(2, all.Count, "All contains two forward-only proxies");
            AssertEqual("alpha", all[0].DisplayName, "All[0].DisplayName through its witness");
            AssertEqual("beta", all[1].DisplayName, "All[1].DisplayName through its witness");
            AssertEqual("summary(alpha)", all[0].GetSummary(), "All[0].GetSummary() through its witness");
        }
        finally
        {
            foreach (var item in all)
                (item as IDisposable)?.Dispose();
        }
    }

    public void TestEquatableConstrainedExistentialGetterRoundTrips()
    {
        using var vendor = new ForwardReadableJointVendor();
        // The Equatable-constrained protocol's non-Self requirement remains forward-readable.
        var joint = vendor.PrimaryJoint;
        using var jointOwner = joint as IDisposable;
        AssertNotNull(joint, "PrimaryJoint projects the Equatable-constrained existential");
        AssertEqual("hinge", joint.JointLabel, "PrimaryJoint.JointLabel through its witness");
    }
}
