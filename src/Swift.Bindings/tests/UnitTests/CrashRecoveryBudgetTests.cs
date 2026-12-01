// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Generic;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="CrashRecoveryBudget"/> — how many attempts a resume-on-crash loop gets, and
/// whose failures pay for them.
///
/// <para><b>The defect these pin.</b> The simulator and device loops budget two kinds of failed
/// attempt separately. An attempt in which the app RAN and crashed consumes a crash-recovery retry.
/// An attempt the LAUNCHER aborted before the app's process started produced no test signal at all,
/// so it must not: it extends the loop by one and is capped by its own launcher-abort budget. Both
/// loops widened their bound to <c>maxRetries + launchAbortCount</c> accordingly — but every stop
/// condition inside them compared the bare attempt index against <c>maxRetries</c>, so the widening
/// bought nothing. One launcher abort followed by five recoverable product crashes gave up after four
/// product attempts instead of five, leaving real test classes unrun and reporting a flaky deploy as
/// a product failure.</para>
///
/// <para>The load-bearing assertion is therefore the one with a NON-ZERO abort count: a case that
/// only exercises <c>launchAbortCount == 0</c> passes against the buggy code and proves nothing.</para>
/// </summary>
public class CrashRecoveryBudgetTests
{
    // The value both loops use.
    const int MaxRetries = 5;

    [Fact]
    public void LimitsAndLoopDecisionsAgreeAtEveryAttempt()
    {
        for (int aborts = 0; aborts <= 3; aborts++)
        {
            var last = MaxRetries + aborts;
            Assert.True(last == CrashRecoveryBudget.LastAttemptIndex(MaxRetries, aborts), $"aborts={aborts}: last index");
            Assert.True(last + 1 == CrashRecoveryBudget.TotalAttempts(MaxRetries, aborts), $"aborts={aborts}: total attempts");

            for (int attempt = 0; attempt <= last + 7; attempt++)
            {
                var canAttempt = CrashRecoveryBudget.CanAttempt(attempt, MaxRetries, aborts);
                var exhausted = CrashRecoveryBudget.IsExhausted(attempt, MaxRetries, aborts);
                Assert.True(canAttempt == (attempt <= last) && exhausted == (attempt >= last),
                    $"aborts={aborts}, attempt={attempt}, last={last}: canAttempt={canAttempt}, exhausted={exhausted}");
            }
        }
    }

    // ===================================================================
    //  End-to-end: the sequence the defect was found on
    // ===================================================================

    /// <summary>
    /// Replays the loop the way both legs drive it — the launcher aborts once, then the app runs and
    /// crashes recoverably every time — and asserts the run still gets its full complement of PRODUCT
    /// attempts. Against the old bare-<c>maxRetries</c> stop condition this yields 5, not 6: the
    /// aborted attempt silently consumed a crash-recovery retry and a real test class went unrun.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ProductAttemptCountIsUnaffectedByHowManyTimesTheLauncherAborted(int abortsUpFront)
    {
        var launchAbortCount = 0;
        var productAttempts = new List<int>();

        for (int attempt = 0; CrashRecoveryBudget.CanAttempt(attempt, MaxRetries, launchAbortCount); attempt++)
        {
            // The launcher aborts on the first `abortsUpFront` attempts: no app output, no results,
            // nothing to recover. The loop settles and re-attempts the LAUNCH without touching
            // crash-recovery state.
            if (attempt < abortsUpFront)
            {
                launchAbortCount++;
                continue;
            }

            // From here the app runs and crashes in a way recovery can make progress on.
            productAttempts.Add(attempt);

            if (CrashRecoveryBudget.IsExhausted(attempt, MaxRetries, launchAbortCount))
                break;
        }

        // First attempt + MaxRetries retries, every time — the aborts cost the product nothing.
        Assert.Equal(MaxRetries + 1, productAttempts.Count);
        Assert.Equal(abortsUpFront, launchAbortCount);
    }
}
