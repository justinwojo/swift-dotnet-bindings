// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="GeneratorExitGate"/> — the policy a runtime-test leg applies to a NON-ZERO
/// generator exit.
///
/// <para><b>The defect these pin.</b> The desktop regeneration path logged a non-zero generator exit
/// as a warning ("this is expected if the test library includes features beyond current generator
/// support") and then built the app against bindings that were never written. One generator error
/// surfaced as roughly two thousand <c>CS0246</c>s naming binding types, so the failure read as a
/// broken binding rather than a broken generation.</para>
///
/// <para>The load-bearing assertion is the DEFAULT: a non-zero exit is fatal unless
/// <c>--permissive</c> is passed. Warn-by-default is precisely the old behaviour, so a change that
/// flips the default back must turn one of these red.</para>
/// </summary>
public class GeneratorExitGateTests
{
    [Theory]
    [InlineData(7, false, false, "macos", "SwiftBindingsTestLib", true, false)]
    [InlineData(-1, true, true, null, "SwiftBindingsTestLibDependency", true, false)]
    [InlineData(1, false, true, "maccatalyst", "SwiftBindingsTestLib", false, true)]
    public void NonZeroExit_GradesAndExplainsTheOutcome(int exitCode, bool strict, bool permissive,
        string platform, string module, bool fail, bool warn)
    {
        Assert.Equal(fail, GeneratorExitGate.ShouldFail(exitCode, strict, permissive));
        Assert.Equal(warn, GeneratorExitGate.ShouldWarn(exitCode, strict, permissive));

        var leg = GeneratorExitGate.LegLabel(platform);
        Assert.Equal($"the {platform ?? "ios"} binding-tests leg", leg);
        var message = fail ? GeneratorExitGate.FailureMessage(leg, module, exitCode)
            : GeneratorExitGate.WarningMessage(leg, module, exitCode);

        Assert.Contains(leg, message);
        Assert.Contains(module, message);
        Assert.Contains(exitCode.ToString(), message);
        Assert.Contains("--permissive", message);
        Assert.Contains(fail ? "CS0246" : "NOT trustworthy", message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SuccessfulPartialOrCompleteGeneration_NeitherFailsNorWarns(bool strict, bool permissive)
    {
        Assert.False(GeneratorExitGate.ShouldFail(exitCode: 0, strict, permissive));
        Assert.False(GeneratorExitGate.ShouldWarn(exitCode: 0, strict, permissive));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void LegLabel_FallsBackToIosWhenThePlatformOverrideIsBlank(string platform)
    {
        Assert.Equal("the ios binding-tests leg", GeneratorExitGate.LegLabel(platform));
    }

}
