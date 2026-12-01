// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Judges the console of one launch of the <c>--mono-crossinit</c> consumer app (see
/// <c>BindingTests/Fixtures/MonoCrossInit/App/Program.cs</c>).
///
/// <para>The app uses a generated binding's enum only as a type argument, from another assembly,
/// and reports one <c>XINIT CHECK</c> line per lookup; the binding's module initializer reports its
/// own <c>XINIT binding-module-initializer-ran</c> line. A module initializer runs once per process,
/// so each launch names the cross-assembly check that runs first (<see cref="CrossChecks"/>, rotated
/// to start there) and only that lookup meets the registrations missing; the build launches the app
/// once per check. The <see cref="LateChecks"/> follow, on enums of the app whose metadata is
/// registered only after a first use failed.</para>
///
/// <para>A pass needs the Mono runtime banner, every check in the expected order reporting exactly
/// its expected value, the run finishing with <c>XINIT DONE failures=0</c>, and the initializer
/// having run exactly once, after the start line and before the first check line: that is, the
/// first lookup ran it. An initializer that ran before the app reached its checks would make every
/// check pass whether or not the runtime runs it on a miss, so that run fails as not reproducing
/// the case rather than passing.</para>
///
/// <para>Every <c>XINIT</c> line is matched as a whole value after the marker; a line the app does
/// not print fails the run, so a renamed or reworded line cannot drop out of the judgement.</para>
/// </summary>
public static class MonoCrossInitVerdict
{
    /// <summary>The token every line the gate judges carries; a console prefix may precede it.</summary>
    public const string Marker = "XINIT ";

    /// <summary>The line the binding's module initializer prints.</summary>
    public const string InitializerRan = "binding-module-initializer-ran";

    /// <summary>The prefix of the app's runtime banner line.</summary>
    public const string BannerPrefix = "Runtime flavor: ";

    /// <summary>
    /// The binding's lookups, each through its own registry path, in the app's order, with the one
    /// value each must report. A launch runs them rotated to start at the one it names.
    /// </summary>
    public static IReadOnlyList<(string Name, string Expected)> CrossChecks { get; } =
    [
        ("codec", "found"),
        ("conformance", "found"),
        ("optional", "ok"),
        ("array", "ok"),
        ("result", "ok"),
    ];

    /// <summary>The checks every launch runs after the cross-assembly ones, in order.</summary>
    public static IReadOnlyList<(string Name, string Expected)> LateChecks { get; } =
    [
        ("late-array", "ok"),
        ("late-optional", "ok"),
        ("late-result", "ok"),
    ];

    /// <summary>The checks a launch whose first check is <paramref name="first"/> must report, in order.</summary>
    public static IReadOnlyList<(string Name, string Expected)> ExpectedChecks(string first)
    {
        var at = CrossChecks.Select(c => c.Name).ToList().IndexOf(first);
        if (at < 0)
            throw new ArgumentException($"'{first}' is not a cross-assembly check.", nameof(first));
        return [.. CrossChecks.Skip(at), .. CrossChecks.Take(at), .. LateChecks];
    }

    /// <summary>
    /// Every reason one launch's console fails the gate; empty when it passes.
    /// <paramref name="bindingAssembly"/> is the assembly the app must name as the binding's on its
    /// start line, and <paramref name="first"/> the check the launch asked to run first.
    /// </summary>
    public static IReadOnlyList<string> Problems(string output, string bindingAssembly, string first)
    {
        var problems = new List<string>();
        problems.AddRange(RuntimeProblems(output));

        var lines = Lines(output);
        var start = $"START binding={bindingAssembly} first={first}";
        var starts = Indexes(lines, l => l.StartsWith("START", StringComparison.Ordinal));
        if (starts.Count != 1 || lines[starts[0]] != start)
        {
            problems.Add(starts.Count == 0
                ? "the app printed no XINIT START line, so it never reached its checks."
                : $"expected one XINIT START line '{start}', got [{string.Join(" | ", starts.Select(i => lines[i]))}].");
            return problems;
        }
        var startAt = starts[0];

        var expected = ExpectedChecks(first);
        var checkAt = Indexes(lines, l => l.StartsWith("CHECK ", StringComparison.Ordinal));
        var reported = checkAt.Select(i => SplitCheck(lines[i])).ToList();
        if (!reported.Select(r => r.Name).SequenceEqual(expected.Select(c => c.Name), StringComparer.Ordinal))
            problems.Add($"expected check lines [{string.Join(", ", expected.Select(c => c.Name))}] in that order, got [{string.Join(", ", reported.Select(r => r.Name))}].");
        foreach (var (name, value) in expected)
        {
            var found = reported.Where(r => r.Name == name).ToList();
            if (found.Count == 1 && found[0].Outcome != value)
                problems.Add($"check {name} reported '{found[0].Outcome}', expected '{value}'.");
        }

        var ranAt = Indexes(lines, l => l == InitializerRan);
        var firstCheckAt = checkAt.Count > 0 ? checkAt[0] : int.MaxValue;
        if (ranAt.Count == 0)
            problems.Add("the binding's module initializer never ran: no registry lookup ran it on a miss.");
        else if (ranAt.Count > 1)
            problems.Add($"the binding's module initializer reported running {ranAt.Count} times; a module initializer runs once.");
        else if (ranAt[0] < startAt)
            problems.Add("the binding's module initializer ran before the app reached its checks, so nothing here depended on a lookup running it: the fixture no longer reproduces the cross-assembly case.");
        else if (ranAt[0] > firstCheckAt)
            problems.Add($"the binding's module initializer ran only after the first check ({reported[0].Name}) reported: that lookup did not run it.");

        var done = Indexes(lines, l => l.StartsWith("DONE", StringComparison.Ordinal));
        if (done.Count != 1)
            problems.Add($"expected one XINIT DONE line, got {done.Count}: the app did not finish its checks.");
        else if (lines[done[0]] != "DONE failures=0")
            problems.Add($"the app reported '{lines[done[0]]}', expected 'DONE failures=0'.");
        else if (checkAt.Count > 0 && done[0] < checkAt[^1])
            problems.Add("the XINIT DONE line came before the last check line.");

        foreach (var line in lines.Where(l => !(l.StartsWith("START", StringComparison.Ordinal) || l.StartsWith("CHECK ", StringComparison.Ordinal)
                     || l.StartsWith("DONE", StringComparison.Ordinal) || l == InitializerRan)))
            problems.Add($"unrecognized line 'XINIT {line}'.");
        return problems;
    }

    // The case is Mono's: a run on another engine proves nothing about it. The banner's fields are
    // read as whole values.
    static IEnumerable<string> RuntimeProblems(string output)
    {
        var banners = output.Split('\n')
            .Select(l => l.IndexOf(BannerPrefix, StringComparison.Ordinal) is var at and >= 0 ? l[(at + BannerPrefix.Length)..].TrimEnd('\r') : null)
            .OfType<string>()
            .ToList();
        if (banners.Count != 1)
        {
            yield return $"expected one runtime-flavor banner, got {banners.Count}, so the engine the app ran on is unproven.";
            yield break;
        }
        var fields = banners[0].Split(", ")
            .Select(f => f.Split('=', 2))
            .Where(kv => kv.Length == 2)
            .GroupBy(kv => kv[0], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(kv => kv[1]).ToList(), StringComparer.Ordinal);
        if (!(fields.TryGetValue("IsMonoRuntime", out var mono) && mono is ["True"]
              && fields.TryGetValue("IsNativeAotRuntime", out var nativeAot) && nativeAot is ["False"]))
            yield return $"the app reported '{banners[0]}', expected IsMonoRuntime=True and IsNativeAotRuntime=False.";
    }

    // The text after the marker on each line that carries it, in console order.
    static List<string> Lines(string output)
    {
        var result = new List<string>();
        foreach (var raw in output.Split('\n'))
        {
            var at = raw.IndexOf(Marker, StringComparison.Ordinal);
            if (at >= 0)
                result.Add(raw[(at + Marker.Length)..].TrimEnd('\r'));
        }
        return result;
    }

    static List<int> Indexes(List<string> lines, Func<string, bool> match) =>
        Enumerable.Range(0, lines.Count).Where(i => match(lines[i])).ToList();

    static (string Name, string Outcome) SplitCheck(string line)
    {
        var rest = line["CHECK ".Length..];
        var space = rest.IndexOf(' ');
        return space < 0 ? (rest, "") : (rest[..space], rest[(space + 1)..]);
    }
}
