// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="MauiConsumerVerdict"/>, the judge of <c>nuke binding-tests --maui-consumer</c>.
/// A correct tree only ever produces the green log, the green console and the red control, so every
/// other outcome is pinned here.
/// </summary>
public class MauiConsumerVerdictTests
{
    private const string Package = "MauiConsumerFixture.CaseOrder";
    private const string MauiVersion = "10.0.20";

    private const string CopyLine =
        "  SwiftBindings copy: MauiConsumerFixture.CaseOrder 0.0.0-mauiconsumer -> net10.0-ios26.0 (built on .NET 10.0.107 + Xcode 26.3)";

    private const string GreenBuild = CopyLine + "\n  MauiConsumer -> /tmp/app/MauiConsumer.dll\n\nBuild succeeded.\n    0 Error(s)\n";

    // What SwiftBindings.Runtime 11.1.2 says about every MAUI app; MSBuild prints an error twice.
    private const string MauiRefused =
        "/cache/swiftbindings.runtime/11.1.2/buildTransitive/SwiftBindings.Runtime.targets(330,5): error SWIFTBIND136: Microsoft.Maui.Core 10.0.20: this build (net10.0-ios) resolved Microsoft.Maui.dll from '/cache/microsoft.maui.core/10.0.20/lib/net10.0-ios26.0/', but NuGet chose none of the package's buildTransitive/ copies [/tmp/app/MauiConsumer.csproj::TargetFramework=net10.0-ios]";

    private const string RedBuild = CopyLine + "\n" + MauiRefused + "\n\nBuild FAILED.\n\n" + MauiRefused + "\n    1 Error(s)\n";

    private static string GreenConsole(string configuration = "Debug", string prefix = "") =>
        "com.swiftbindings.mauiconsumer: 4242\n"
        + string.Concat(MauiConsumerVerdict.ExpectedChecks.Select(c => $"CHECK {c.Name} {c.Value}")
            .Prepend($"START config={configuration}")
            .Append($"DONE checks={MauiConsumerVerdict.ExpectedChecks.Count} threw=0")
            .Select(l => $"{prefix}MAUICONSUMER {l}\n"))
        + $"{prefix}RESULTS FLUSHED\n{prefix}TEST SUCCESS\n";

    [Fact]
    public void ABuildThatSelectedTheBindingsCopyPasses()
    {
        Assert.Empty(MauiConsumerVerdict.BuildProblems(0, GreenBuild, Package));
    }

    [Fact]
    public void ABuildThatRefusesMauiFailsWithTheRefusalOnce()
    {
        var problems = MauiConsumerVerdict.BuildProblems(1, RedBuild, Package);

        Assert.Single(problems, p => p.Contains("SWIFTBIND136", StringComparison.Ordinal) && p.Contains("Microsoft.Maui.Core", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("warning SWIFTBIND136: Microsoft.Maui.Core 10.0.20: suppressed")]
    [InlineData("message SWIFTBIND139: MauiConsumerFixture.CaseOrder was built for an older SDK")]
    public void ACopyCheckDiagnosticFailsABuildThatSucceeded(string line)
    {
        Assert.Contains(line, MauiConsumerVerdict.BuildProblems(0, GreenBuild + line + "\n", Package));
    }

    [Fact]
    public void ABuildInWhichTheCopyCheckNeverRanFails()
    {
        var log = GreenBuild.Replace(CopyLine, "");

        Assert.NotEmpty(MauiConsumerVerdict.BuildProblems(0, log, Package));
        // Android references no binding, so there is no copy to announce.
        Assert.Empty(MauiConsumerVerdict.BuildProblems(0, log, bindingPackage: null));
    }

    [Fact]
    public void AFailedBuildWithNoErrorCodeStillFails()
    {
        Assert.NotEmpty(MauiConsumerVerdict.BuildProblems(134, "Abort trap: 6\n", bindingPackage: null));
    }

    [Fact]
    public void TheControlPassesOnlyOnTheRefusalOfMaui()
    {
        Assert.Empty(MauiConsumerVerdict.ControlProblems(1, RedBuild, MauiVersion));
        Assert.Contains("Microsoft.Maui.Core 10.0.20", MauiConsumerVerdict.ControlEvidence(RedBuild, MauiVersion), StringComparison.Ordinal);
    }

    [Fact]
    public void AControlThatBuildsFails()
    {
        Assert.NotEmpty(MauiConsumerVerdict.ControlProblems(0, GreenBuild, MauiVersion));
        // A warning is not the break: the app a user shipped did not build.
        Assert.NotEmpty(MauiConsumerVerdict.ControlProblems(0, GreenBuild + MauiRefused.Replace("error ", "warning "), MauiVersion));
    }

    [Theory]
    [InlineData("Microsoft.Maui.Core 10.0.20", "Microsoft.Maui.Core 10.0.110")]
    [InlineData("Microsoft.Maui.Core 10.0.20", "Contoso.Widgets 10.0.20")]
    [InlineData("SWIFTBIND136", "SWIFTBIND132")]
    public void AControlThatFailsOnSomethingElseFails(string from, string to)
    {
        Assert.NotEmpty(MauiConsumerVerdict.ControlProblems(1, RedBuild.Replace(from, to), MauiVersion));
    }

    [Theory]
    [InlineData("/tmp/app/MauiConsumer.csproj : error NU1101: Unable to find package MauiConsumerFixture.CaseOrder.")]
    [InlineData("SwiftBindings.Runtime.targets(330,5): error SWIFTBIND136: MauiConsumerFixture.CaseOrder 0.0.0-mauicontrol: this build resolved no copy")]
    public void AControlThatAlsoFailsForAnotherReasonFails(string unrelated)
    {
        Assert.Contains(MauiConsumerVerdict.ControlProblems(1, RedBuild + unrelated + "\n", MauiVersion),
            p => p.Contains(unrelated, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("2026-12-10 15:02:11.123 MauiConsumer[4242:99] ")]
    public void AConsoleWithEveryValuePassesWithOrWithoutTheSimulatorsPrefix(string prefix)
    {
        Assert.Empty(MauiConsumerVerdict.ConsoleProblems(GreenConsole(prefix: prefix), "Debug"));
        Assert.Empty(MauiConsumerVerdict.ConsoleProblems(GreenConsole(prefix: prefix).Replace("\n", "\r\n"), "Debug"));
    }

    [Theory]
    [InlineData("CHECK payload 7", "CHECK payload 0")]
    [InlineData("CHECK payload 7", "CHECK payload 70")]
    [InlineData("CHECK payload 7", "CHECK payload THREW DllNotFoundException: CaseOrder")]
    [InlineData("MAUICONSUMER CHECK plain-enum calm\n", "")]
    [InlineData("MAUICONSUMER DONE checks=7 threw=0\n", "")]
    [InlineData("threw=0", "threw=1")]
    [InlineData("CHECK maui-app MauiConsumer.App", "CHECK maui-app (none)")]
    public void AWrongMissingOrThrownValueFails(string from, string to)
    {
        var console = GreenConsole();
        Assert.Contains(from, console, StringComparison.Ordinal);

        Assert.NotEmpty(MauiConsumerVerdict.ConsoleProblems(console.Replace(from, to), "Debug"));
    }

    [Fact]
    public void AnotherConfigurationsAppFails()
    {
        Assert.NotEmpty(MauiConsumerVerdict.ConsoleProblems(GreenConsole("Debug"), "Release"));
    }

    [Fact]
    public void AppOutputWithoutAMarkerFails()
    {
        Assert.Single(MauiConsumerVerdict.ConsoleProblems("com.swiftbindings.mauiconsumer: 4242\nTEST SUCCESS\n", "Debug"));
    }
}
