// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SwiftBindings.TestDiscovery;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Drives <see cref="TestDiscoveryGenerator"/> through a real <see cref="CSharpGeneratorDriver"/>
/// and asserts on the discovery near-miss diagnostics — the false-green footguns a convention-based
/// discovery generator must surface at build time because nothing else will:
/// <list type="bullet">
/// <item>SBTD001 — a <c>Test*</c> method declared <c>async void</c> (detaches post-await asserts).</item>
/// <item>SBTD002 — a <c>Test*</c> method on a <c>TestBase</c> class that discovery silently drops
/// (non-public / static / parameterized).</item>
/// <item>SBTD003 — a <c>*Tests</c>-named class with a discoverable-shape <c>Test*</c> method that
/// forgot <c>: TestBase</c>, so the whole class never runs.</item>
/// </list>
/// Each fixture is compiled against the live runtime's reference assemblies (sourced from
/// <c>TRUSTED_PLATFORM_ASSEMBLIES</c> so the helper stays AOT/trim-clean — no <c>Assembly.Location</c>)
/// plus an in-source <c>TestBase</c> stub, which is all the generator's semantic pass needs.
/// </summary>
public class TestDiscoveryDiagnosticsTests
{
    // Minimal scaffold every fixture is wrapped in: a TestBase the generator's inheritance walk
    // can resolve from source, in the namespace the real test app uses.
    private const string Preamble = @"
using RuntimeTestsApp.Infrastructure;
using System.Threading.Tasks;
namespace RuntimeTestsApp.Infrastructure { public abstract class TestBase { protected TestBase(object results) {} } }
";

    private static ImmutableArray<Diagnostic> RunGenerator(string fixture)
    {
        var tree = CSharpSyntaxTree.ParseText(Preamble + fixture);

        var compilation = CSharpCompilation.Create(
            "TestDiscoveryFixture",
            new[] { tree },
            TestPlatformReferences.Host,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(new TestDiscoveryGenerator().AsSourceGenerator());
        return driver.RunGenerators(compilation).GetRunResult().Diagnostics;
    }

    [Fact]
    public void UndiscoverableTests_ReportExactDiagnostics()
    {
        var diagnostics = RunGenerator("""
            public class FeatureTests : TestBase
            {
                public FeatureTests(object results) : base(results) {}
                public async void TestDetached() { await Task.Yield(); }
                void TestHidden() {}
                public static void TestStatic() {}
                public void TestWithArgument(int value) {}
            }

            public class OrphanTests
            {
                public void TestRuns() {}
            }
            """);

        AssertDiagnostics(diagnostics,
            ("SBTD001", "FeatureTests.TestDetached", "async void"),
            ("SBTD002", "FeatureTests.TestHidden", "non-public"),
            ("SBTD002", "FeatureTests.TestStatic", "static"),
            ("SBTD002", "FeatureTests.TestWithArgument", "parameterized"),
            ("SBTD003", "OrphanTests", "does not derive"));
    }

    [Fact]
    public void DiscoverableTestsAndExcludedHelpers_ReportNoDiagnostics()
    {
        Assert.Empty(RunGenerator("""
            public class FeatureTests : TestBase
            {
                public FeatureTests(object results) : base(results) {}
                public void TestRuns() {}
            }

            public class OrphanTests
            {
                void TestHidden() {}
            }

            public class PlainHelper
            {
                public void TestRuns() {}
            }
            """));
    }

    [Fact]
    public void PartialClassNearMiss_ReportedExactlyOnce()
    {
        var diagnostics = RunGenerator("""
            public partial class SplitTests : TestBase
            {
                public SplitTests(object results) : base(results) {}
                void TestHidden() {}
            }

            public partial class SplitTests {}
            """);

        AssertDiagnostics(diagnostics, ("SBTD002", "SplitTests.TestHidden", "non-public"));
    }

    private static void AssertDiagnostics(ImmutableArray<Diagnostic> diagnostics,
        params (string Id, string Subject, string Reason)[] expected)
    {
        foreach (var (id, subject, reason) in expected)
        {
            var matches = diagnostics.Where(d => d.GetMessage().Contains($"'{subject}'")).ToArray();
            Assert.True(matches.Length == 1,
                $"{subject}: expected one diagnostic, got {matches.Length}. All diagnostics: {string.Join("\n", diagnostics)}");
            var diagnostic = matches[0];
            Assert.True(diagnostic.Id == id && diagnostic.Severity == DiagnosticSeverity.Error &&
                        diagnostic.Location == Location.None && diagnostic.GetMessage().Contains(reason),
                $"{subject}: expected locationless error {id} ({reason}), got {diagnostic}");
        }

        Assert.Equal(expected.Select(item => item.Id).Order(), diagnostics.Select(d => d.Id).Order());
    }
}
