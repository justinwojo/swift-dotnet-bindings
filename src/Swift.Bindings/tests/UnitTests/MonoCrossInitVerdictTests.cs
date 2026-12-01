// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="MonoCrossInitVerdict"/>, the judge of the <c>nuke binding-tests
/// --mono-crossinit</c> consumer's console. A correct runtime only ever produces the green console,
/// so every red arm (a missed registration, an initializer that never ran, ran eagerly, ran late
/// or twice, a reworded or missing line, another engine) is pinned here rather than left to a
/// broken runtime.
/// </summary>
public class MonoCrossInitVerdictTests
{
    private const string Binding = "SbCrossInit";
    private const string Prefix = "2026-12-01 04:28:07.034 CrossInitApp[98749:9100695] ";
    private const string MonoBanner = "Runtime flavor: IsMonoRuntime=True, IsNativeAotRuntime=False, Framework=.NETCoreApp,Version=v10.0, Runtime=.NET 10.0.7";

    // A green launch that ran the codec lookup first.
    private static readonly string[] GreenLines =
    [
        "XINIT START binding=SbCrossInit first=codec",
        "XINIT binding-module-initializer-ran",
        "XINIT CHECK codec found",
        "XINIT CHECK conformance found",
        "XINIT CHECK optional ok",
        "XINIT CHECK array ok",
        "XINIT CHECK result ok",
        "XINIT CHECK late-array ok",
        "XINIT CHECK late-optional ok",
        "XINIT CHECK late-result ok",
        "XINIT DONE failures=0",
    ];

    // What a launch printed with the runtime's on-miss initializer run and its retry of a failed
    // metadata resolution reverted: nothing ran the binding's initializer, so every lookup missed,
    // and the Optional of a late-registered enum stayed failed.
    private static readonly string[] RevertedRuntimeLines =
    [
        "XINIT START binding=SbCrossInit first=codec",
        "XINIT CHECK codec MISSING",
        "XINIT CHECK conformance MISSING",
        "XINIT CHECK optional THREW TypeInitializationException: The type initializer for 'Swift.SwiftOptional`1' threw an exception.",
        "XINIT CHECK array THREW SwiftRuntimeException: Unable to get type metadata for type CrossInitMode",
        "XINIT CHECK result THREW SwiftRuntimeException: Unable to get type metadata for type CrossInitMode",
        "XINIT CHECK late-array ok",
        "XINIT CHECK late-optional WRONG first use threw TypeInitializationException: Unable to get type metadata for type LateOptionalKind",
        "XINIT CHECK late-result ok",
        "XINIT DONE failures=6",
    ];

    private static string Console(string[] lines, string banner = MonoBanner) =>
        "Microsoft.iOS: Socket error while connecting to IDE on 127.0.0.1:10000: Connection refused\n"
        + Prefix + banner + "\n"
        + string.Join("\n", lines.Select(l => Prefix + l))
        + "\n" + Prefix + "RESULTS FLUSHED\n" + Prefix + "TEST SUCCESS\n";

    private static string[] Without(string[] lines, string line) => lines.Where(l => l != line).ToArray();

    private static string[] Replace(string[] lines, string from, string to) => lines.Select(l => l == from ? to : l).ToArray();

    [Fact]
    public void GreenConsolePasses()
    {
        Assert.Empty(MonoCrossInitVerdict.Problems(Console(GreenLines), Binding, "codec"));
    }

    [Fact]
    public void UnprefixedConsoleIsReadTheSame()
    {
        // A Mac Catalyst app run directly writes its lines without the simulator's log prefix.
        var console = string.Join("\r\n", GreenLines.Prepend(MonoBanner)) + "\r\n";

        Assert.Empty(MonoCrossInitVerdict.Problems(console, Binding, "codec"));
    }

    [Fact]
    public void EachLaunchRunsTheNamedCheckFirstThenTheRestThenTheLateChecks()
    {
        var names = MonoCrossInitVerdict.ExpectedChecks("array").Select(c => c.Name);

        Assert.Equal(["array", "result", "codec", "conformance", "optional", "late-array", "late-optional", "late-result"], names);
    }

    [Fact]
    public void LaunchThatRanTheNamedCheckFirstPasses()
    {
        var checks = MonoCrossInitVerdict.ExpectedChecks("conformance").Select(c => $"XINIT CHECK {c.Name} {c.Expected}");
        string[] lines = ["XINIT START binding=SbCrossInit first=conformance", "XINIT binding-module-initializer-ran", .. checks, "XINIT DONE failures=0"];

        Assert.Empty(MonoCrossInitVerdict.Problems(Console(lines), Binding, "conformance"));
    }

    [Fact]
    public void LaunchThatRanAnotherCheckFirstFails()
    {
        // The app ignored the requested first check and ran its default order.
        var problems = MonoCrossInitVerdict.Problems(
            Console(Replace(GreenLines, "XINIT START binding=SbCrossInit first=codec", "XINIT START binding=SbCrossInit first=optional")),
            Binding, "optional");

        Assert.Contains(problems, p => p.StartsWith("expected check lines [optional, array, result, codec, conformance,"));
    }

    [Fact]
    public void UnknownFirstCheckIsRefused()
    {
        Assert.Throws<ArgumentException>(() => MonoCrossInitVerdict.ExpectedChecks("optional-1"));
    }

    [Fact]
    public void RevertedRuntimeReportsEveryMissAndTheUnrunInitializer()
    {
        var problems = MonoCrossInitVerdict.Problems(Console(RevertedRuntimeLines), Binding, "codec");

        Assert.Contains(problems, p => p.Contains("never ran"));
        foreach (var (name, _) in MonoCrossInitVerdict.CrossChecks)
            Assert.Contains(problems, p => p.StartsWith($"check {name} reported"));
        Assert.Contains(problems, p => p.StartsWith("check late-optional reported 'WRONG first use threw TypeInitializationException"));
        Assert.Contains(problems, p => p.Contains("'DONE failures=6'"));
    }

    [Fact]
    public void InitializerThatRanBeforeTheAppStartedFailsAsNotReproducing()
    {
        string[] eager = ["XINIT binding-module-initializer-ran", .. Without(GreenLines, "XINIT binding-module-initializer-ran")];

        var problems = MonoCrossInitVerdict.Problems(Console(eager), Binding, "codec");

        Assert.Single(problems);
        Assert.Contains("no longer reproduces", problems[0]);
    }

    [Fact]
    public void InitializerThatRanOnlyAfterTheFirstCheckFails()
    {
        var late = Without(GreenLines, "XINIT binding-module-initializer-ran").ToList();
        late.Insert(late.IndexOf("XINIT CHECK codec found") + 1, "XINIT binding-module-initializer-ran");

        var problems = MonoCrossInitVerdict.Problems(Console(late.ToArray()), Binding, "codec");

        Assert.Single(problems);
        Assert.Contains("only after the first check (codec)", problems[0]);
    }

    [Fact]
    public void InitializerReportedTwiceFails()
    {
        var twice = GreenLines.ToList();
        twice.Insert(2, "XINIT binding-module-initializer-ran");

        Assert.Contains(MonoCrossInitVerdict.Problems(Console(twice.ToArray()), Binding, "codec"), p => p.Contains("2 times"));
    }

    [Theory]
    [InlineData("XINIT CHECK codec found", "XINIT CHECK codec found (cached)")]
    [InlineData("XINIT CHECK codec found", "XINIT CHECK codec found ")]
    [InlineData("XINIT CHECK optional ok", "XINIT CHECK optional okay")]
    [InlineData("XINIT CHECK conformance found", "XINIT CHECK conformance ok")]
    [InlineData("XINIT CHECK array ok", "XINIT CHECK array WRONG count=1 first=Second")]
    [InlineData("XINIT CHECK late-result ok", "XINIT CHECK late-result WRONG first use reported 'ok' before LateResultKind's metadata was registered")]
    public void CheckValueIsMatchedWhole(string line, string reported)
    {
        var problems = MonoCrossInitVerdict.Problems(Console(Replace(GreenLines, line, reported)), Binding, "codec");

        Assert.Single(problems);
        Assert.StartsWith($"check {line.Split(' ')[2]} reported", problems[0]);
    }

    [Theory]
    [InlineData("XINIT CHECK conformance found")]
    [InlineData("XINIT CHECK late-optional ok")]
    public void MissingCheckLineFails(string line)
    {
        Assert.Contains(MonoCrossInitVerdict.Problems(Console(Without(GreenLines, line)), Binding, "codec"),
            p => p.StartsWith("expected check lines"));
    }

    [Fact]
    public void ReorderedOrExtraCheckLinesFail()
    {
        var reordered = Replace(Replace(GreenLines, "XINIT CHECK codec found", "XINIT CHECK tmp found"),
            "XINIT CHECK conformance found", "XINIT CHECK codec found");
        reordered = Replace(reordered, "XINIT CHECK tmp found", "XINIT CHECK conformance found");
        Assert.Contains(MonoCrossInitVerdict.Problems(Console(reordered), Binding, "codec"), p => p.StartsWith("expected check lines"));

        string[] extra = [.. GreenLines[..^1], "XINIT CHECK dictionary ok", GreenLines[^1]];
        Assert.Contains(MonoCrossInitVerdict.Problems(Console(extra), Binding, "codec"), p => p.StartsWith("expected check lines"));
    }

    [Fact]
    public void RunThatStoppedMidwayFails()
    {
        // A crash in a later check leaves no further lines.
        var problems = MonoCrossInitVerdict.Problems(Console(GreenLines[..4]), Binding, "codec");

        Assert.Contains(problems, p => p.StartsWith("expected check lines"));
        Assert.Contains(problems, p => p.Contains("expected one XINIT DONE line, got 0"));
    }

    [Fact]
    public void DoneBeforeTheLastCheckFails()
    {
        string[] early = [.. GreenLines[..^2], GreenLines[^1], GreenLines[^2]];

        Assert.Contains(MonoCrossInitVerdict.Problems(Console(early), Binding, "codec"), p => p.Contains("before the last check line"));
    }

    [Fact]
    public void NoStartLineFailsWithoutJudgingChecks()
    {
        var problems = MonoCrossInitVerdict.Problems(Prefix + MonoBanner + "\nTEST FAILURE: boom\n", Binding, "codec");

        Assert.Single(problems);
        Assert.Contains("no XINIT START line", problems[0]);
    }

    [Theory]
    [InlineData("XINIT START binding=CrossInitApp first=codec")]
    [InlineData("XINIT START binding=SbCrossInit first=")]
    [InlineData("XINIT START binding=SbCrossInit")]
    public void StartLineMustNameTheBindingAssemblyAndTheFirstCheck(string start)
    {
        var problems = MonoCrossInitVerdict.Problems(
            Console(Replace(GreenLines, "XINIT START binding=SbCrossInit first=codec", start)), Binding, "codec");

        Assert.Single(problems);
        Assert.Contains("START binding=SbCrossInit first=codec", problems[0]);
    }

    [Fact]
    public void UnrecognizedMarkerLineFails()
    {
        var reworded = Replace(GreenLines, "XINIT binding-module-initializer-ran", "XINIT binding-initializer-ran");

        var problems = MonoCrossInitVerdict.Problems(Console(reworded), Binding, "codec");

        Assert.Contains(problems, p => p.Contains("never ran"));
        Assert.Contains(problems, p => p == "unrecognized line 'XINIT binding-initializer-ran'.");
    }

    [Theory]
    [InlineData("Runtime flavor: IsMonoRuntime=False, IsNativeAotRuntime=False, Framework=.NETCoreApp,Version=v10.0")]
    [InlineData("Runtime flavor: IsMonoRuntime=True, IsNativeAotRuntime=True, Framework=.NETCoreApp,Version=v10.0")]
    [InlineData("Runtime flavor: IsMonoRuntime=Trueish, IsNativeAotRuntime=False")]
    [InlineData("Runtime flavor: IsMonoRuntime=True")]
    [InlineData("Runtime flavor: IsMonoRuntime=True, IsNativeAotRuntime=False, IsMonoRuntime=False")]
    public void RunOnAnotherEngineFails(string banner)
    {
        var problems = MonoCrossInitVerdict.Problems(Console(GreenLines, banner), Binding, "codec");

        Assert.Single(problems);
        Assert.Contains("expected IsMonoRuntime=True and IsNativeAotRuntime=False", problems[0]);
    }

    [Fact]
    public void RunWithoutABannerFails()
    {
        var console = string.Join("\n", GreenLines);

        Assert.Contains(MonoCrossInitVerdict.Problems(console, Binding, "codec"), p => p.Contains("got 0, so the engine the app ran on is unproven"));
    }
}
