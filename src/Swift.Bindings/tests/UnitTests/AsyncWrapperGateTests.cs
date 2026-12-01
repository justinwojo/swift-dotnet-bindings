// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="AsyncWrapperGate"/> — the policy every leg applies to a FAILED async-wrapper
/// build.
///
/// <para><b>The defect these pin.</b> <c>RunBuildAsyncWrapper</c> returns a success flag, and four of
/// its five callers (the iOS/device, macOS, Mac Catalyst and tvOS runtime-test legs) discarded it and
/// carried on. A Mac Catalyst leg soft-failed its wrapper build, ran against the stale wrapper, and
/// reported <c>121 passed / 1296 failed, Done: False</c> — 1296 failures produced by one missing
/// artifact. The same leg re-run after the wrapper compiled gave <c>2587 / 0 / 37</c>.</para>
///
/// <para>The load-bearing assertion is the DEFAULT: a wrapper failure is fatal unless
/// <c>--permissive</c> is passed. Warn-by-default is precisely the old behaviour, so a change that
/// flips the default must turn one of these red.</para>
/// </summary>
public class AsyncWrapperGateTests
{
    [Theory]
    [InlineData("iOS Simulator / device", false)]
    [InlineData("Mac Catalyst", false)]
    [InlineData("tvOS Simulator", false)]
    [InlineData("macOS", true)]
    public void WrapperFailure_FailsClosedUnlessPermissiveAndExplainsTheOutcome(string leg, bool permissive)
    {
        Assert.Equal(!permissive, AsyncWrapperGate.ShouldFail(wrapperOk: false, permissive));
        Assert.Equal(permissive, AsyncWrapperGate.ShouldWarn(wrapperOk: false, permissive));

        var message = permissive ? AsyncWrapperGate.WarningMessage(leg) : AsyncWrapperGate.FailureMessage(leg);
        Assert.Contains(leg, message);
        Assert.Contains("--permissive", message);
        Assert.Contains(permissive ? "NOT trustworthy" : "not a test result", message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SuccessfulWrapperBuild_NeitherFailsNorWarns(bool permissive)
    {
        Assert.False(AsyncWrapperGate.ShouldFail(wrapperOk: true, permissive));
        Assert.False(AsyncWrapperGate.ShouldWarn(wrapperOk: true, permissive));
    }

}
