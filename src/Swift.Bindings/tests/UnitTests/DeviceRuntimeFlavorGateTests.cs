// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// DeviceRuntimeFlavorGate carries its own `#nullable enable` (a null/absent banner is a real input),
// so the cases below need string? parameters; this project builds with Nullable=disable +
// warnings-as-errors, where the annotation would otherwise raise CS8632.
#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="DeviceRuntimeFlavorGate"/> — the check that a physical-device runtime-test
/// run really happened on the runtime its lane is named after.
///
/// <para><b>The defect these pin.</b> <c>--device</c> (NativeAOT) and <c>--device --mono-aot</c>
/// (Mono full-AOT, the .NET-for-iOS default and what a MAUI app ships on) share one bundle id, one
/// install path and one test suite; only an MSBuild property separates them. When that property
/// stops taking effect nothing downstream complains — the app builds, installs, launches and goes
/// green — so the harness would certify a second NativeAOT run as coverage of the Mono runtime.
/// A gate that can only ever pass is not a gate, so the mismatch arms are tested as first-class
/// cases here rather than being left to a phone that would have to be misconfigured to exercise
/// them.</para>
/// </summary>
public class DeviceRuntimeFlavorGateTests
{
    private const string MonoAotBanner =
        "Runtime flavor: IsMonoRuntime=True, IsNativeAotRuntime=False, IsMonoAot=True, Rid=ios-arm64";

    private const string NativeAotBanner =
        "Runtime flavor: IsMonoRuntime=False, IsNativeAotRuntime=True, IsMonoAot=False, Rid=ios-arm64";

    private const string SimulatorBanner =
        "Runtime flavor: IsMonoRuntime=True, IsNativeAotRuntime=False, IsMonoAot=False, Rid=iossimulator-arm64";

    private static string Console(string banner) =>
        "=== RUNTIME TESTS ===\nPlatform: DeviceMonoAot\n" + banner + "\nStarted at 10:00:00\n";

    [Theory]
    [InlineData(true, MonoAotBanner, DeviceRuntimeFlavorGate.Verdict.Match)]
    [InlineData(false, NativeAotBanner, DeviceRuntimeFlavorGate.Verdict.Match)]
    [InlineData(true, NativeAotBanner, DeviceRuntimeFlavorGate.Verdict.Mismatch)]
    [InlineData(false, MonoAotBanner, DeviceRuntimeFlavorGate.Verdict.Mismatch)]
    [InlineData(true, SimulatorBanner, DeviceRuntimeFlavorGate.Verdict.Mismatch)]
    public void JudgeDeviceLane_UsesAndReportsTheCapturedBanner(bool monoAotLane, string banner,
        DeviceRuntimeFlavorGate.Verdict expected)
    {
        var output = Console(banner);
        Assert.Equal(expected, DeviceRuntimeFlavorGate.Judge(output, monoAotLane));
        var recorded = DeviceRuntimeFlavorGate.ExtractBanner(output);
        Assert.Equal(banner["Runtime flavor: ".Length..], recorded);

        if (expected == DeviceRuntimeFlavorGate.Verdict.Mismatch)
        {
            var lane = monoAotLane ? "Device/MonoAOT" : "Device/NativeAOT";
            var message = DeviceRuntimeFlavorGate.MismatchMessage(lane, recorded!, monoAotLane);
            Assert.Contains(lane, message);
            Assert.Contains(recorded!, message);
            Assert.Contains(monoAotLane ? "SwiftBindingsDeviceMonoAot" : "must run on NativeAOT", message);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("=== RUNTIME TESTS ===\nPlatform: DeviceMonoAot\n")]
    public void NoBanner_YieldsNoEvidence(string? output)
    {
        // A launch that produced no banner is a launch/crash story the recovery loop classifies.
        // Reporting a flavor mismatch here would replace that diagnosis with a wrong one.
        Assert.Equal(
            DeviceRuntimeFlavorGate.Verdict.NoEvidence,
            DeviceRuntimeFlavorGate.Judge(output, monoAotLane: true));
        Assert.Equal(
            DeviceRuntimeFlavorGate.Verdict.NoEvidence,
            DeviceRuntimeFlavorGate.Judge(output, monoAotLane: false));
        Assert.Null(DeviceRuntimeFlavorGate.ExtractBanner(output));
    }


}
