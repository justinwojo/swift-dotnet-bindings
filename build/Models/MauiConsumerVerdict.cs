// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// The judgements of <c>nuke binding-tests --maui-consumer</c>: a MAUI app's build against this
/// tree's packages, the same app's build against the released package whose copy check refused MAUI
/// (issue #51), and the console of a launched app. Each returns every reason the cell fails, and
/// nothing when it passes.
/// </summary>
public static class MauiConsumerVerdict
{
    /// <summary>The package the broken copy check took for a SwiftBindings binding.</summary>
    public const string MauiCorePackage = "Microsoft.Maui.Core";

    /// <summary>The token every line of the app's probe carries; a console prefix may precede it.</summary>
    public const string Marker = "MAUICONSUMER ";

    /// <summary>
    /// What the probe must report, in order (<c>BindingTests/Fixtures/MauiConsumer/MauiConsumerProbe.cs</c>).
    /// Every value but the first was produced or read by Swift.
    /// </summary>
    public static IReadOnlyList<(string Name, string Value)> ExpectedChecks { get; } =
    [
        ("maui-app", "MauiConsumer.App"),
        ("raw-value-enum", "late"),
        ("enum-result", "Late"),
        ("payload", "7"),
        ("payload-argument", "solid 7"),
        ("plain-enum", "calm"),
        ("nested-class", "easel"),
    ];

    static readonly Regex ErrorCode = new(@"\berror [A-Z]+[0-9]+\s*:", RegexOptions.CultureInvariant);
    static readonly Regex CopyCheckCode = new(@"\bSWIFTBIND(136|139)\b", RegexOptions.CultureInvariant);

    /// <summary>The distinct <c>error CODE:</c> lines of a build log, trimmed, in order.</summary>
    public static IReadOnlyList<string> ErrorLines(string log) =>
        Lines(log).Where(l => ErrorCode.IsMatch(l)).Select(l => l.Trim()).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// A build that must succeed. For an app that references the binding, <paramref name="bindingPackage"/>
    /// names the package whose copy the check must have announced: a build in which the copy check never
    /// ran would otherwise pass without testing anything. Null for an app that references none (Android).
    /// </summary>
    public static IReadOnlyList<string> BuildProblems(int exitCode, string log, string? bindingPackage)
    {
        var problems = new List<string>();
        var errors = ErrorLines(log);
        if (exitCode != 0)
            problems.Add($"the build failed (exit {exitCode}){(errors.Count == 0 ? " and printed no error code" : "")}.");
        problems.AddRange(errors);
        foreach (var line in Lines(log).Where(l => CopyCheckCode.IsMatch(l)).Select(l => l.Trim()).Distinct(StringComparer.Ordinal))
            if (!problems.Contains(line))
                problems.Add(line);
        if (bindingPackage != null && exitCode == 0 && !Lines(log).Any(l => l.TrimStart().StartsWith($"SwiftBindings copy: {bindingPackage} ", StringComparison.Ordinal)))
            problems.Add($"the build never announced the copy of {bindingPackage} it selected, so the package copy check did not run.");
        return problems;
    }

    /// <summary>
    /// The negative control: the same app against the released runtime whose copy check took MAUI for a
    /// SwiftBindings package. It must fail, with SWIFTBIND136 naming Microsoft.Maui.Core at the version
    /// the app resolved, and for no other reason.
    /// </summary>
    public static IReadOnlyList<string> ControlProblems(int exitCode, string log, string mauiVersion)
    {
        var problems = new List<string>();
        if (exitCode == 0)
            problems.Add("the control build succeeded; it must fail with SWIFTBIND136.");
        var evidence = ControlEvidence(log, mauiVersion);
        if (evidence is null)
            problems.Add($"no 'error SWIFTBIND136: {MauiCorePackage} {mauiVersion}:' line, so the control did not reproduce the break.");
        foreach (var line in ErrorLines(log).Where(l => l != evidence))
            problems.Add($"the control failed for another reason as well: {line}");
        return problems;
    }

    /// <summary>The line that shows the control red for the right reason, or null.</summary>
    public static string? ControlEvidence(string log, string mauiVersion) =>
        ErrorLines(log).FirstOrDefault(l => l.Contains($"error SWIFTBIND136: {MauiCorePackage} {mauiVersion}:", StringComparison.Ordinal));

    /// <summary>
    /// One launch's console. The app must have started in <paramref name="configuration"/>, reported
    /// every check in order with exactly its expected value, and finished.
    /// </summary>
    public static IReadOnlyList<string> ConsoleProblems(string output, string configuration)
    {
        var lines = Lines(output)
            .Select(l => (Line: l, At: l.IndexOf(Marker, StringComparison.Ordinal)))
            .Where(l => l.At >= 0)
            .Select(l => l.Line[(l.At + Marker.Length)..].TrimEnd())
            .ToList();
        var expected = new List<string> { $"START config={configuration}" };
        expected.AddRange(ExpectedChecks.Select(c => $"CHECK {c.Name} {c.Value}"));
        expected.Add($"DONE checks={ExpectedChecks.Count} threw=0");

        if (lines.Count == 0)
            return ["the app printed no MAUICONSUMER line, so it never reached the Swift calls."];
        var problems = new List<string>();
        for (var i = 0; i < Math.Max(lines.Count, expected.Count); i++)
        {
            var want = i < expected.Count ? $"'{expected[i]}'" : "nothing more";
            var got = i < lines.Count ? $"'{lines[i]}'" : "nothing";
            if (want != got)
                problems.Add($"marker line {i + 1}: expected {want}, got {got}.");
        }
        return problems;
    }

    static IEnumerable<string> Lines(string text) => text.Split('\n').Select(l => l.TrimEnd('\r'));
}
