// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

#pragma warning disable SB0001 // CallConvSwift P/Invoke warning

namespace RuntimeTestsApp.Wrappers;

/// <summary>
/// Maximum-case round-trips for the `@_cdecl` wrapper cohesion gates that broke
/// downstream in 0.11.0. Two symptoms covered here:
///
///   * <see cref="WrapperCohesionBase"/> exposes an instance method that takes
///     and returns an <c>Optional&lt;WrapperCohesionBase&gt;</c>. Two subclasses
///     inherit the method, so the wrapper-emit path runs the same Optional-class
///     param/return shape three times. Without the wrapper rendering it as
///     <c>UnsafeMutableRawPointer?</c>, swiftc would reject the wrapper file with
///     "type is not representable in Objective-C" and the BindingTests Swift
///     compile step would fail before this test even runs.
///
///   * <see cref="WrapperCohesionBuildable"/> ships a default Bool-bearing
///     extension method that <c>ProtocolExtensionEmitter</c> synthesises onto
///     the conforming class, after which <c>MethodHandler</c> would also emit a
///     wrapper for the same method. Reaching the runtime check proves the
///     cross-emitter dedup gate runs and the symbol was emitted exactly once.
/// </summary>
public class CdeclWrapperCohesionTests : TestBase
{
    public CdeclWrapperCohesionTests(TestResults results) : base(results) { }

    public void TestSubclassOptionalChildLifecycle()
    {
        using var left = new WrapperCohesionLeft(nodeId: 11);
        using var right = new WrapperCohesionRight(nodeId: 22);

        AssertTrue(left.Attach(right), "Left.Attach(Right): returns true");
        AssertEqual(22, left.LastSeenChildId, "Left.Attach(Right): records the sibling's nodeId");
        AssertFalse(right.Attach(null), "Right.Attach(nil): returns false");
        AssertEqual(-1, right.LastSeenChildId, "Right.Attach(nil): leaves the sentinel");

        AssertNull(left.Detach(), "Left.Detach before Stash: returns nil");
        left.Stash(right);
        using var recovered = left.Detach();
        AssertNotNull(recovered, "Left.Detach after Stash: returns the sibling");
        AssertEqual(22, recovered!.NodeId, "Left.Detach after Stash: preserves the sibling's nodeId");
        AssertNull(left.Detach(), "Left.Detach after recovery: has cleared the slot");
    }

    public void TestProtocolExtensionStepOverloadsDispatch()
    {
        using var builder = new WrapperCohesionBuilder();
        AssertEqual(0, builder.StepCounter, "stepCounter starts at zero");

        AssertTrue(builder.Step(true), "Step echoes its argument");
        AssertEqual(1, builder.StepCounter, "Step increments stepCounter when enabled");

        AssertTrue(!builder.Step(false), "Step echoes its argument (false)");
        AssertEqual(1, builder.StepCounter, "Step leaves stepCounter unchanged when disabled");

        // Same external label, distinct parameter type — proves both @_cdecl
        // wrappers survived dedup. A labels-only source key would have collapsed
        // step(Bool) and step(Int32) to the same identity and silently dropped
        // one of the two wrappers; we'd land here with a missing symbol at
        // P/Invoke time.
        var first = builder.Step(3);
        AssertEqual(3, first, "Step(Int32) returns the running total");
        AssertEqual(3, builder.StrideCounter, "Step(Int32) strideCounter mirrors the running total");

        var second = builder.Step(4);
        AssertEqual(7, second, "Step(Int32) accumulates");
        AssertEqual(7, builder.StrideCounter, "Step(Int32) strideCounter accumulates");
    }

    public void TestProtocolExtensionRemainingOptionalLayouts()
    {
        using var holder = new WrapperCohesionRemainingHolder();

        AssertEqual(-1.0, holder.RemainingTime(stateDuration: null), "RemainingTime(nil): sentinel return");
        AssertEqual(-1.0, holder.ObservedDouble, "RemainingTime(nil): sentinel stored");
        AssertEqual(25.0, holder.RemainingTime(stateDuration: 12.5), "RemainingTime(12.5): decoded return");
        AssertEqual(12.5, holder.ObservedDouble, "RemainingTime(12.5): Double payload stored");

        AssertEqual(-1, holder.RemainingCount(null), "RemainingCount(nil): sentinel return");
        AssertEqual(-1, holder.ObservedInt32, "RemainingCount(nil): sentinel stored");
        AssertEqual(21, holder.RemainingCount(7), "RemainingCount(7): decoded return");
        AssertEqual(7, holder.ObservedInt32, "RemainingCount(7): Int32 payload stored");

        AssertEqual(-1, holder.RemainingFlag(null), "RemainingFlag(nil): sentinel return");
        AssertEqual(-1, holder.ObservedBoolByte, "RemainingFlag(nil): sentinel stored");
        AssertEqual(1, holder.RemainingFlag(true), "RemainingFlag(true): decoded return");
        AssertEqual(1, holder.ObservedBoolByte, "RemainingFlag(true): stored as one");
        AssertEqual(0, holder.RemainingFlag(false), "RemainingFlag(false): decoded return");
        AssertEqual(0, holder.ObservedBoolByte, "RemainingFlag(false): stored as zero");
    }

    public void TestExistentialBypassPairBothMethodsReachable()
    {
        // S5 Tier A widening: both methods on the same class go through the
        // ExistentialBypassEmitter claim-then-emit guard, with structural
        // sourceKeys anchored to their distinct Swift mangled names. If the
        // sourceKeys collapsed (e.g. an emitter regression that dropped the
        // mangled-name anchor), the second method's wrapper would be silently
        // skipped and the second P/Invoke would throw at runtime.
        using var pair = new WrapperCohesionExistentialPair("alpha", "beta");

        var primary = pair.DescribePrimary();
        AssertNotNull(primary, "Primary existential return is non-null");

        var secondary = pair.DescribeSecondary();
        AssertNotNull(secondary, "Secondary existential return is non-null — proves the second wrapper survived dedup");
    }

    public void TestExistentialBypassSameNameOverloadsBothReachable()
    {
        // The describeBy(Int32) and describeBy(String) overloads share the same
        // (typeName, methodName) at the structural-identity tuple level — only
        // the mangled-name-anchored sourceKey distinguishes them. Reaching both
        // P/Invokes proves the bypass sourceKey discriminator is load-bearing,
        // not just a redundant tag (which Round-1 fixture's distinct method
        // names couldn't prove because methodName already differed).
        using var pair = new WrapperCohesionExistentialPair("alpha", "beta");

        var bySlot = pair.DescribeBy(0);
        AssertNotNull(bySlot, "describeBy(Int32) overload is reachable");

        var byLabel = pair.DescribeBy("primary");
        AssertNotNull(byLabel, "describeBy(String) overload is reachable — proves the second mangled-name discriminator survived");
    }
}
