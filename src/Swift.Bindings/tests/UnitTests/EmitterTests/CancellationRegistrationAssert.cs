// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Checks the callback an async projection registers on its <c>CancellationToken</c>. The token
/// only requests cancellation of the launched Swift task: the callback must reach the cancel
/// registry and must never settle the <c>TaskCompletionSource</c> itself, because the Swift
/// function's own outcome (a committed value, <c>CancellationError</c>, another error) settles
/// the Task through the completion callbacks. A callback that set the Task Canceled would drop a
/// value Swift committed after the request.
/// </summary>
internal static class CancellationRegistrationAssert
{
    /// <summary>
    /// Asserts every <c>{token}.Register(...)</c> in <paramref name="csOutput"/> calls
    /// <paramref name="cancelCall"/> and writes no Task outcome. Returns the registrations found.
    /// </summary>
    public static IReadOnlyList<string> RequestsCancellationOnly(string csOutput, string tokenName, string cancelCall = "SBW_CancelTask(")
    {
        var registrations = ExtractRegistrations(csOutput, tokenName);
        Assert.True(registrations.Count > 0, $"expected a {tokenName}.Register(...) in the generated output");
        foreach (var registration in registrations)
        {
            Assert.Contains(cancelCall, registration);
            Assert.DoesNotContain("TrySetCanceled", registration);
            Assert.DoesNotContain("SetCanceled", registration);
            Assert.DoesNotContain("TrySetResult", registration);
            Assert.DoesNotContain("TrySetException", registration);
            // Nothing that could settle the Task rides into the callback as state.
            Assert.DoesNotContain("tcs", registration, StringComparison.OrdinalIgnoreCase);
        }
        return registrations;
    }

    /// <summary>
    /// Asserts a Swift-reported cancellation attaches the caller's own token: the callback context
    /// carries <paramref name="tokenName"/> itself, and no token is read back off a
    /// <c>CancellationTokenRegistration</c>. A token that fires between the pre-cancel check and
    /// <c>Register</c> runs the callback inline and yields a default registration whose
    /// <c>Token</c> is <c>None</c>, so reading it back would lose the caller's token.
    /// </summary>
    public static void CarriesCallerToken(string csOutput, string tokenName)
    {
        Assert.Matches($@"new object\[\] \{{[^}}]*\b{tokenName} \}}", csOutput);
        Assert.DoesNotMatch(@"CancellationTokenRegistration \w+\) \w+ = \w+\.Token;", csOutput);
    }

    /// <summary>The full argument list of each <c>{token}.Register(</c> call, parentheses balanced.</summary>
    private static List<string> ExtractRegistrations(string csOutput, string tokenName)
    {
        var results = new List<string>();
        var marker = $"{tokenName}.Register(";
        int start = 0;
        while ((start = csOutput.IndexOf(marker, start, StringComparison.Ordinal)) >= 0)
        {
            int open = start + marker.Length - 1;
            int depth = 0;
            int end = open;
            for (; end < csOutput.Length; end++)
            {
                if (csOutput[end] == '(') depth++;
                else if (csOutput[end] == ')' && --depth == 0) break;
            }
            Assert.True(end < csOutput.Length, $"unbalanced {marker} in the generated output");
            results.Add(csOutput.Substring(open + 1, end - open - 1));
            start = end;
        }
        return results;
    }
}
