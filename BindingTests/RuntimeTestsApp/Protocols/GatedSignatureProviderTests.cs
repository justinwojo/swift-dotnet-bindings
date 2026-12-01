// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.Versioning;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Dispatch tests for protocol requirements whose SIGNATURE TYPES are newer than the
/// protocol that declares them.
///
/// <para>Sibling to <see cref="StaggeredAvailabilityDelegateTests"/>, and a different
/// failure. There the requirement carried the later floor while its signature was made of
/// universally-available types, so an under-annotated forwarder still compiled and merely
/// mis-dispatched. Here the parameter and return types are themselves gated above the
/// protocol's floor, so an under-annotated witness does not compile at all — and because
/// the reverse-dispatch conformance extension carries no <c>@_cdecl</c> symbol, that error
/// attributes to module scope and costs the entire binding rather than the one member.</para>
///
/// <para>The compile gate is therefore the primary observer for this shape. These tests add
/// what compiling cannot show: that the witnesses the fix emits actually dispatch into the
/// C# conformer, across all three emission paths (method, property, subscript), rather than
/// compiling into something that silently reaches nothing.</para>
/// </summary>
public class GatedSignatureProviderTests : TestBase
{
    public GatedSignatureProviderTests(TestResults results) : base(results) { }

    /// <summary>
    /// Control: the requirement at the protocol's own floor, whose signature names no gated
    /// type. It must keep dispatching exactly as it did before the fix — the fix annotates
    /// the gated members only, so a failure here means the delta emitter widened something
    /// it should have left alone.
    /// </summary>
    [SupportedOSPlatform("ios16.0")]
    public void TestBaselineRequirementDispatchesFromSwift()
    {
        var impl = new GatedSignatureProviderImpl();
        using var harness = new GatedSignatureHarness();
        harness.Provider = impl;

        AssertEqual(GatedSignatureProviderImpl.BaselineConstant, harness.InvokeBaselineFromSwift(),
            "the ungated requirement must dispatch into the C# implementation.");
        AssertEqual(1, impl.BaselineCount, "the C# implementation must have been reached exactly once.");

        GC.KeepAlive(impl);
    }

    /// <summary>
    /// The newer signature types cross each distinct method, property, and subscript witness.
    /// Per-member counts verify each forwarder reaches the intended C# implementation.
    /// </summary>
    [SupportedOSPlatform("ios17.0")]
    public void TestGatedMethodsRoundTripThroughWitnessTable()
    {
        var impl = new GatedSignatureProviderImpl();
        using var harness = new GatedSignatureHarness();
        harness.Provider = impl;

        AssertEqual(84, harness.RoundTripGatedFromSwift(42), "Gated methods: payload round-trips through make and consume");
        AssertEqual(GatedSignatureProviderImpl.PropertySeed * 2, harness.ReadGatedPayloadFromSwift(),
            "Gated property: Swift reads the C# getter's payload");
        AssertEqual(18, harness.ReadGatedSubscriptFromSwift(9), "Gated subscript: Swift reads the payload at index 9");

        AssertEqual(1, impl.MakeCount, "Gated return method: exactly one callback");
        AssertEqual(1, impl.ConsumeCount, "Gated parameter method: exactly one callback");
        AssertEqual(1, impl.PropertyReadCount, "Gated property getter: exactly one callback");
        AssertEqual(1, impl.SubscriptCount, "Gated subscript: exactly one callback");
        AssertEqual(9, impl.LastSubscriptIndex, "Gated subscript: C# receives index 9");
        GC.KeepAlive(impl);
    }

    /// <summary>
    /// The gated payload type itself, constructed and read on the C# side. It isolates the
    /// type's own availability floor from the protocol dispatch above, so a failure in the
    /// dispatch tests can be attributed to the witness rather than to the payload.
    /// </summary>
    [SupportedOSPlatform("ios17.0")]
    public void TestGatedPayloadConstructsAndReadsOnItsOwn()
    {
        using var payload = new GatedPayload(21);

        AssertEqual(21, payload.Seed, "the seed must round-trip through the Swift initializer.");
        AssertEqual(42, payload.Doubled, "the initializer's derived field must be readable.");
    }
}

/// <summary>
/// Plain C# conformer. Counts each requirement separately so a test can tell which of the
/// three emission paths actually ran.
/// </summary>
[SupportedOSPlatform("ios16.0")]
public class GatedSignatureProviderImpl : IGatedSignatureProvider
{
    public const int BaselineConstant = 101;

    public const int PropertySeed = 63;

    public int BaselineCount { get; private set; }

    public int MakeCount { get; private set; }

    public int ConsumeCount { get; private set; }

    public int PropertyReadCount { get; private set; }

    public int SubscriptCount { get; private set; }

    public int LastSubscriptIndex { get; private set; }

    public int GetBaselineValue()
    {
        BaselineCount++;
        return BaselineConstant;
    }

    [SupportedOSPlatform("ios17.0")]
    public GatedPayload MakeGatedPayload(int seed)
    {
        MakeCount++;
        return new GatedPayload(seed);
    }

    [SupportedOSPlatform("ios17.0")]
    public int ConsumeGatedPayload(GatedPayload payload)
    {
        ConsumeCount++;
        return payload.Doubled;
    }

    [SupportedOSPlatform("ios17.0")]
    public GatedPayload CurrentGatedPayload
    {
        get
        {
            PropertyReadCount++;
            return new GatedPayload(PropertySeed);
        }
    }

    [SupportedOSPlatform("ios17.0")]
    public GatedPayload this[int gatedIndex]
    {
        get
        {
            SubscriptCount++;
            LastSubscriptIndex = gatedIndex;
            return new GatedPayload(gatedIndex);
        }
    }
}
