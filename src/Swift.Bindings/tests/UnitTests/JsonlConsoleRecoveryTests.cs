// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for the console-output fallback in <see cref="JsonlTestResults"/> — the recovery path the
/// resume-on-crash loop uses when JSONL retrieval fails. Two behaviors are load-bearing for the
/// green-signal integrity gate:
///   1. The status markers are matched anywhere in a line, because real output is timestamped
///      (<c>[0.123s] [PASS] Class.Method (5ms)</c>); a leading-bracket match sees only the
///      timestamp and recovers nothing.
///   2. A console <c>[FAIL]</c> is carried out as a failure (not collapsed into "this class ran"),
///      so a failure whose JSONL was lost in the same crash cannot be excluded-as-done and then
///      certified green by a later all-pass attempt.
/// The model logic is pure, so each test feeds a synthetic console string straight into
/// <see cref="JsonlTestResults.ParseClassesFromConsole"/> / <see cref="JsonlTestResults.AddConsoleFailure"/>.
/// </summary>
public class JsonlConsoleRecoveryTests
{
    // A faithful per-test line as TestLogger emits it: "[<elapsed>s] [TAG] Class.Method ...".
    private static string Pass(string id, int ms = 5) => $"[0.123s] [PASS] {id} ({ms}ms)";
    private static string Fail(string id, string reason = "boom", int ms = 5)
        => $"[1.500s] [FAIL] {id}: {reason} ({ms}ms)";
    private static string Skip(string id, string reason = "unsupported")
        => $"[0.250s] [WARN] SKIP: {id}: {reason}";

    [Fact]
    public void MixedTranscript_RecoversTimestampedResultsAndIgnoresBanners()
    {
        var output = string.Join("\n",
            Pass("AlphaTests.One"),
            Fail("BetaTests.Two", "kaboom"),
            Fail("BetaTests.Two", "kaboom"),
            "[0.100s] [FAIL] BareTests.NoReason",
            Skip("GammaTests.Three"),
            "[0.100s] [PASS] === ALL TESTS PASSED ===",
            "[0.100s] [FAIL] === SOME TESTS FAILED ===",
            "[0.100s] [FAIL]   - FooTests.Bar: earlier failure");

        var result = JsonlTestResults.ParseClassesFromConsole(output);

        Assert.Equal(new[] { "AlphaTests", "BareTests", "BetaTests", "GammaTests" },
            result.CompletedClasses.Order(StringComparer.Ordinal));
        Assert.Equal(new[] { ("BareTests", "NoReason"), ("BetaTests", "Two") },
            result.Failures.OrderBy(failure => failure.Item1, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void EmptyOrNullInput_ReturnsEmpty(string input)
    {
        var result = JsonlTestResults.ParseClassesFromConsole(input);

        Assert.Empty(result.CompletedClasses);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public void RecoveredFailure_TaintsAnOtherwiseGreenAggregateExactlyOnce()
    {
        var aggregate = JsonlTestResults.Parse(
            """{"class":"PassingTests","test":"Ok","status":"pass","ms":1}""");
        Assert.Equal(0, aggregate.FailCount);
        var failures = JsonlTestResults.ParseClassesFromConsole(Fail("LostTests.Gone")).Failures;
        Assert.Equal(("LostTests", "Gone"), Assert.Single(failures));

        for (var replay = 0; replay < 2; replay++)
        {
            foreach (var (cls, test) in failures)
                aggregate.AddConsoleFailure(cls, test);
        }

        Assert.Equal(1, aggregate.PassCount);
        Assert.Equal(1, aggregate.FailCount);
        Assert.Equal(new[] { ("LostTests", "Gone", "fail"), ("PassingTests", "Ok", "pass") },
            aggregate.Tests.OrderBy(test => test.ClassName, StringComparer.Ordinal)
                .Select(test => (test.ClassName, test.TestName, test.Status)));
    }
}
