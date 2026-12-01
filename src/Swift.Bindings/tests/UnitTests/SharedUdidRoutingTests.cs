// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// SharedUdidRouting carries its own `#nullable enable` (a null UDID means "none supplied"), so the
// null cases below need string? parameters; this project builds with Nullable=disable +
// warnings-as-errors, where the annotation would otherwise raise CS8632.
#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="SharedUdidRouting"/> — which leg owns <c>--device-udid</c>.
///
/// <para><b>The defect these pin.</b> One parameter is read by two families: the physical-device legs
/// hand it to <c>devicectl</c>, the simulator legs to <c>simctl</c>. Following two separately
/// documented instructions at once — the flag table advertises <c>--mixed-pack --sim --device</c> as
/// the both-platforms form, and device runs are documented as needing <c>--device-udid</c> — gave the
/// simulator leg a physical iPhone's UDID and a <c>simctl install</c> failure that pointed at the
/// simulator instead of at argument routing.</para>
///
/// <para>The other half of the contract is just as load-bearing: without <c>--device</c> the simulator
/// legs must pin exactly the UDID they always did. Those are the cases that keep this change inert
/// for every single-platform invocation, so a regression that widened the discard would turn one of
/// them red.</para>
/// </summary>
public class SharedUdidRoutingTests
{
    const string PhoneUdid = "559479FD-3C60-51E4-8B2C-872D8CBA8B54";
    const string SimUdid = "A1B2C3D4-0000-1111-2222-333344445555";

    [Theory]
    [InlineData(null, false, null, false)]
    [InlineData(null, true, null, false)]
    [InlineData("", false, null, false)]
    [InlineData("", true, null, false)]
    [InlineData(SimUdid, false, SimUdid, false)]
    [InlineData(PhoneUdid, false, PhoneUdid, false)]
    [InlineData(PhoneUdid, true, null, true)]
    public void UdidRouting_TheDeviceLegOwnsAnySuppliedUdidWhenRequested(
        string? supplied, bool deviceRequested, string? expectedSimulatorUdid, bool expectDevice)
    {
        Assert.Equal(expectDevice, SharedUdidRouting.BelongsToDeviceLeg(supplied, deviceRequested));
        Assert.Equal(expectedSimulatorUdid, SharedUdidRouting.SimulatorUdid(supplied, deviceRequested));
    }

    [Theory]
    [InlineData("iOS Simulator")]
    [InlineData("--mixed-pack (sim)")]
    [InlineData("tvOS Simulator")]
    public void DiscardNotice_ExplainsRoutingToTheDevice(string leg)
    {
        var notice = SharedUdidRouting.DiscardNotice(leg, PhoneUdid);

        Assert.Contains(leg, notice);
        Assert.Contains(PhoneUdid, notice);
        Assert.Contains("--device", notice);
    }

}
