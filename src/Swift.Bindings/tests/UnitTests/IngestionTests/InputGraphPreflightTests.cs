// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

// ---------------------------------------------------------------------------------------------
// Input inventory — the receipt-neutral description of what a run was handed.
// ---------------------------------------------------------------------------------------------
public class InputInventoryTests
{
    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ingestion-inv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void DeriveFrameworkSearchPath_FrameworkWrapped_ReturnsSliceDir()
    {
        // <slice>/Foo.framework/Foo  ->  slice dir is the .framework's parent.
        var dylib = Path.Combine("/root", "ios-arm64", "Foo.framework", "Foo");
        var slice = InputInventory.DeriveFrameworkSearchPath(dylib);
        Assert.Equal(Path.Combine("/root", "ios-arm64"), slice);
    }

    [Fact]
    public void DeriveFrameworkSearchPath_BareBinary_ReturnsDylibDirectory()
    {
        // <slice>/libFoo.dylib  ->  slice dir is the dylib's own directory (NOT dirname(dirname)).
        var dylib = Path.Combine("/root", "ios-arm64", "libFoo.dylib");
        var slice = InputInventory.DeriveFrameworkSearchPath(dylib);
        Assert.Equal(Path.Combine("/root", "ios-arm64"), slice);
    }

    [Fact]
    public void DeriveFrameworkSearchPath_Null_ReturnsNull()
    {
        Assert.Null(InputInventory.DeriveFrameworkSearchPath(null));
        Assert.Null(InputInventory.DeriveFrameworkSearchPath(""));
    }

    [Fact]
    public void LocateModuleSwiftInterface_PrefersPublicOverPrivateAndPackage()
    {
        var root = MakeTempDir();
        try
        {
            var modulesDir = Path.Combine(root, "Foo.framework", "Modules", "Foo.swiftmodule");
            Directory.CreateDirectory(modulesDir);
            var pub = Path.Combine(modulesDir, "arm64-apple-ios.swiftinterface");
            File.WriteAllText(Path.Combine(modulesDir, "arm64-apple-ios.private.swiftinterface"), "private");
            File.WriteAllText(Path.Combine(modulesDir, "arm64-apple-ios.package.swiftinterface"), "package");
            File.WriteAllText(pub, "public");

            var located = InputInventory.LocateModuleSwiftInterface(root, "Foo");
            Assert.Equal(pub, located);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void LocateModuleSwiftInterface_BareBinarySliceRootModulesDir()
    {
        var root = MakeTempDir();
        try
        {
            var modulesDir = Path.Combine(root, "Modules", "Foo.swiftmodule");
            Directory.CreateDirectory(modulesDir);
            var pub = Path.Combine(modulesDir, "x.swiftinterface");
            File.WriteAllText(pub, "public");

            Assert.Equal(pub, InputInventory.LocateModuleSwiftInterface(root, "Foo"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void LocateModuleSwiftInterface_MissingOrNull_ReturnsNull()
    {
        Assert.Null(InputInventory.LocateModuleSwiftInterface(null, "Foo"));
        Assert.Null(InputInventory.LocateModuleSwiftInterface("/does/not/exist", "Foo"));
    }

    [Fact]
    public void FromCliInvocation_NoDependencies_PopulatesPrimary()
    {
        var inv = InputInventory.FromCliInvocation(
            "MyModule", primarySwiftInterfacePath: null, primaryDylibPath: null,
            primaryAbiJsonPath: null, primaryTbdPath: null, primaryXcframeworkPath: null,
            resolvedDependencies: null);

        Assert.Equal("MyModule", inv.Primary.ModuleName);
        Assert.Equal(InputSource.Primary, inv.Primary.Source);
        Assert.Empty(inv.Dependencies);
        Assert.Single(inv.AllModules());
    }

    [Fact]
    public void WithConverterProvenance_IsAdvisoryOnly_AttachesIdentityWithoutTouchingArtifacts()
    {
        var inv = InputInventory.FromCliInvocation(
            "MyModule", null, null, null, null, null, resolvedDependencies: null);

        var overlaid = inv.WithConverterProvenance(new Dictionary<string, string>
        {
            ["MyModule"] = "converter-run-42",
            ["Absent"] = "ignored",
        });

        Assert.Equal("converter-run-42", overlaid.Primary.ProvenanceIdentity);
        // Advisory only: no artifact path was invented.
        Assert.Null(overlaid.Primary.SwiftInterfacePath);
        Assert.Null(overlaid.Primary.BinaryPath);
        // The original is unchanged (records are immutable).
        Assert.Null(inv.Primary.ProvenanceIdentity);
    }

    [Fact]
    public void FindModule_ReturnsPrimaryOrDependencyOrNull()
    {
        var inv = new InputInventory
        {
            Primary = new InputModuleArtifacts { ModuleName = "P", Source = InputSource.Primary },
            Dependencies = new[] { new InputModuleArtifacts { ModuleName = "D", Source = InputSource.ExplicitDependency } },
        };

        Assert.Equal("P", inv.FindModule("P")!.ModuleName);
        Assert.Equal("D", inv.FindModule("D")!.ModuleName);
        Assert.Null(inv.FindModule("Missing"));
    }
}

// ---------------------------------------------------------------------------------------------
// Binding input graph — closure verdicts over the module-compilation-import edges.
// ---------------------------------------------------------------------------------------------
public class BindingInputGraphTests
{
    private static InputModuleArtifacts Mod(string name, InputSource src, string? binary = null, string? pkg = null) =>
        new() { ModuleName = name, Source = src, BinaryPath = binary, ManagedPackageId = pkg };

    private static ImportEdge Import(string module, bool exported = false, bool implOnly = false,
        ImportAccess access = ImportAccess.Plain) =>
        new() { ModuleName = module, Access = access, IsExported = exported, IsImplementationOnly = implOnly,
                InterfacePath = "/tmp/x.swiftinterface", Line = 1 };

    private static BindingInputGraph Build(
        InputInventory inv,
        Dictionary<string, IReadOnlyList<ImportEdge>> importsByModule,
        Func<string, InputSource?>? classify = null) =>
        BindingInputGraph.Build(
            inv,
            readImportEdges: m => importsByModule.TryGetValue(m.ModuleName, out var e) ? e : Array.Empty<ImportEdge>(),
            classifyUnsupplied: classify ?? (_ => null));

    [Fact]
    public void ClosedGraph_SuppliedImportTarget_NoUnresolvedCandidates()
    {
        var inv = new InputInventory
        {
            Primary = Mod("Bridge", InputSource.Primary),
            Dependencies = new[] { Mod("Base", InputSource.ExplicitDependency) },
        };
        var graph = Build(inv, new() { ["Bridge"] = new[] { Import("Base", exported: true) } });

        Assert.Empty(graph.UnresolvedPublicCompileImports());
    }

    [Fact]
    public void MixedGraph_ReportsReachablePublicGapsAndOrdersSuppliedModules()
    {
        var inventory = new InputInventory
        {
            Primary = Mod("App", InputSource.Primary),
            Dependencies =
            [
                Mod("Middle", InputSource.ExplicitDependency),
                Mod("ZLeaf", InputSource.ExplicitDependency),
                Mod("Unused", InputSource.ExplicitDependency, pkg: "SwiftBindings.Unused"),
                Mod("Hidden", InputSource.ExplicitDependency),
                Mod("HelperBeta", InputSource.ExplicitDependency),
                Mod("HelperAlpha", InputSource.ExplicitDependency),
            ],
        };
        var graph = Build(inventory, new()
        {
            ["App"] =
            [
                Import("App"), Import("Middle"),
                Import("MissingDirect"), Import("MissingDirect", exported: true), Import("MissingExported", exported: true),
                Import("UIKit"), Import("MissingImplementation", implOnly: true),
                Import("MissingInternal", access: ImportAccess.Internal),
                Import("MissingPackage", access: ImportAccess.Package),
                Import("Hidden", implOnly: true), Import("HelperBeta"), Import("HelperAlpha"),
            ],
            ["Middle"] = [Import("ZLeaf", exported: true)],
            ["ZLeaf"] = [Import("MissingTransitive")],
            ["Hidden"] = [Import("MissingBehindPrivateImport")],
            ["Unused"] = [Import("ZLeaf"), Import("MissingFromUnused")],
        }, classify: name => name == "UIKit" ? InputSource.AppleSdk : null);

        Assert.Equal(new[] { ("App", "MissingDirect"), ("App", "MissingExported"), ("ZLeaf", "MissingTransitive") },
            graph.UnresolvedPublicCompileImports().Select(edge => (edge.FromModule, edge.ToModule)));
        Assert.DoesNotContain(graph.CompileImportEdges, edge => edge.FromModule == edge.ToModule);
        Assert.Contains(graph.Edges, edge => edge.Kind == BindingInputEdgeKind.ManagedBindingPackageReference
            && edge.FromModule == "App" && edge.ToModule == "Unused");

        var expectedImports = new Dictionary<string, string[]>
        {
            ["App"] = ["HelperAlpha", "HelperBeta", "Hidden", "Middle"],
            ["HelperAlpha"] = [],
            ["HelperBeta"] = [],
            ["Hidden"] = [],
            ["Middle"] = ["ZLeaf"],
            ["Unused"] = ["ZLeaf"],
            ["ZLeaf"] = [],
        };
        var imports = graph.SuppliedImportDependencies();
        Assert.Equal(expectedImports.Keys.Order(StringComparer.Ordinal), imports.Keys.Order(StringComparer.Ordinal));
        foreach (var (module, expected) in expectedImports)
        {
            Assert.True(expected.SequenceEqual(imports[module]),
                $"{module}: expected dependency receipts [{string.Join(", ", expected)}], got [{string.Join(", ", imports[module])}].");
        }

        Assert.Equal(
            new[] { "HelperAlpha", "HelperBeta", "Hidden", "ZLeaf", "Middle", "Unused", "App" },
            graph.TopologicalOrder());
    }

    [Fact]
    public void PrimaryToDependency_NativeLinkAndManagedRefEdges_ArePopulated()
    {
        var inv = new InputInventory
        {
            Primary = Mod("Bridge", InputSource.Primary),
            Dependencies = new[] { Mod("Base", InputSource.ExplicitDependency, binary: "/tmp/libBase.dylib", pkg: "SwiftBindings.Base") },
        };
        var graph = Build(inv, new Dictionary<string, IReadOnlyList<ImportEdge>>());

        Assert.Contains(graph.Edges, e => e.Kind == BindingInputEdgeKind.NativeRuntimeLink
            && e.FromModule == "Bridge" && e.ToModule == "Base");
        Assert.Contains(graph.Edges, e => e.Kind == BindingInputEdgeKind.ManagedBindingPackageReference
            && e.FromModule == "Bridge" && e.ToModule == "Base");
    }

    [Fact]
    public void TopologicalOrder_LonePrimary_OrdersToItself()
    {
        // A lone primary with no dependencies is the only supplied module, so it orders to just itself
        // and has no import dependencies.
        var graph = BindingInputGraph.Build(
            new InputInventory
            {
                Primary = Mod("Solo", InputSource.Primary),
                Dependencies = Array.Empty<InputModuleArtifacts>(),
            },
            readImportEdges: _ => Array.Empty<ImportEdge>(),
            classifyUnsupplied: _ => null);

        Assert.Equal(new[] { "Solo" }, graph.TopologicalOrder());
        Assert.Empty(graph.SuppliedImportDependencies()["Solo"]);
    }

    [Fact]
    public void TopologicalOrder_ImportCycle_FallsBackToLexicalOrder()
    {
        // A real Swift import graph cannot cycle, but the fallback must stay deterministic and total if
        // one ever appears: primary Alef imports Bet, supplied dep Bet imports Alef back. No dependency-
        // first order exists, so TopologicalOrder degrades to the lexical order of all supplied modules
        // (every module present exactly once) rather than throwing or dropping one.
        var inv = new InputInventory
        {
            Primary = Mod("Alef", InputSource.Primary),
            Dependencies = new[] { Mod("Bet", InputSource.ExplicitDependency) },
        };
        var graph = Build(inv, new()
        {
            ["Alef"] = new[] { Import("Bet") },
            ["Bet"] = new[] { Import("Alef") },
        });

        Assert.Equal(new[] { "Alef", "Bet" }, graph.TopologicalOrder());
    }
}

// ---------------------------------------------------------------------------------------------
// Closure preflight — adjudication of unresolved candidates via an injectable probe.
// ---------------------------------------------------------------------------------------------
public class BindingInputClosurePreflightTests
{
    private sealed class FakeProbe : IModuleImportProbe
    {
        private readonly Func<string, ImportProbeOutcome> _f;
        public FakeProbe(Func<string, ImportProbeOutcome> f) => _f = f;
        public ImportProbeOutcome Probe(string moduleName, IReadOnlyList<string> roots) => _f(moduleName);
    }

    // Builds an inventory whose primary swiftinterface (on disk) declares `@_exported import <missing>`.
    private static (InputInventory Inv, string Dir) PrimaryImporting(string missingModule, string? provenance = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ingestion-pf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var iface = Path.Combine(dir, "Bridge.swiftinterface");
        File.WriteAllText(iface, "// header\n@_exported import " + missingModule + "\n");

        var inv = new InputInventory
        {
            Primary = new InputModuleArtifacts
            {
                ModuleName = "Bridge",
                Source = InputSource.Primary,
                SwiftInterfacePath = iface,
                ProvenanceIdentity = provenance,
            },
            Dependencies = Array.Empty<InputModuleArtifacts>(),
        };
        return (inv, dir);
    }

    private static bool NoSdkModules(string _) => false;

    [Fact]
    public void ClassifyUnsupplied_RuntimeBuiltin_And_Sdk_And_Unresolved()
    {
        Assert.Equal(InputSource.RuntimeBuiltin, BindingInputClosurePreflight.ClassifyUnsupplied("Swift", _ => false));
        Assert.Equal(InputSource.RuntimeBuiltin, BindingInputClosurePreflight.ClassifyUnsupplied("_Concurrency", _ => false));
        Assert.Equal(InputSource.AppleSdk, BindingInputClosurePreflight.ClassifyUnsupplied("UIKit", m => m == "UIKit"));
        Assert.Null(BindingInputClosurePreflight.ClassifyUnsupplied("TotallyUnknown", _ => false));
    }

    [Fact]
    public void ProbeConfirmsMissing_ProducesObligationWithAllFields()
    {
        var (inv, dir) = PrimaryImporting("IngestionBase");
        try
        {
            var probe = new FakeProbe(m => ImportProbeOutcome.Missing(m)); // confirms the same name
            var verdict = BindingInputClosurePreflight.Run(inv, NoSdkModules, probe, NullLogger.Instance);

            Assert.False(verdict.IsClosed);
            var ob = Assert.Single(verdict.Obligations);
            Assert.Equal("IngestionBase", ob.MissingModule);
            Assert.Equal("Bridge", ob.ImporterModule);
            Assert.EndsWith("Bridge.swiftinterface", ob.InterfacePath);
            Assert.Equal(2, ob.Line);

            var report = ob.Format();
            Assert.Contains("IngestionBase", report);
            Assert.Contains("Bridge", report);
            Assert.Contains("required module not supplied; conversion provenance unavailable", report);
            Assert.Contains("@_exported", report);
            Assert.DoesNotContain("conversion failed to produce", report);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void ProbeResolvable_DropsCandidate_GraphIsClosed()
    {
        var (inv, dir) = PrimaryImporting("SomeUncataloguedSdkModule");
        try
        {
            var probe = new FakeProbe(_ => ImportProbeOutcome.Resolvable);
            var verdict = BindingInputClosurePreflight.Run(inv, NoSdkModules, probe, NullLogger.Instance);

            Assert.True(verdict.IsClosed);
            Assert.Empty(verdict.Obligations);
            Assert.False(verdict.HadUnadjudicatedCandidates);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void ProbeInconclusive_DefersToCompile_ClosedButUnadjudicated()
    {
        var (inv, dir) = PrimaryImporting("Mystery");
        try
        {
            var probe = new FakeProbe(_ => ImportProbeOutcome.Inconclusive);
            var verdict = BindingInputClosurePreflight.Run(inv, NoSdkModules, probe, NullLogger.Instance);

            Assert.True(verdict.IsClosed);
            Assert.Empty(verdict.Obligations);
            Assert.True(verdict.HadUnadjudicatedCandidates);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void ProbeMissingDifferentName_DoesNotMisattribute()
    {
        // The probe reports a DIFFERENT (transitive) module missing than the candidate we asked about —
        // reporting the candidate would misattribute, so defer to the compile (advisory), no obligation.
        var (inv, dir) = PrimaryImporting("IngestionBase");
        try
        {
            var probe = new FakeProbe(_ => ImportProbeOutcome.Missing("SomeDeepTransitive"));
            var verdict = BindingInputClosurePreflight.Run(inv, NoSdkModules, probe, NullLogger.Instance);

            Assert.True(verdict.IsClosed);
            Assert.Empty(verdict.Obligations);
            Assert.True(verdict.HadUnadjudicatedCandidates);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void NoProbe_DefersToCompile_ClosedButUnadjudicated()
    {
        var (inv, dir) = PrimaryImporting("IngestionBase");
        try
        {
            var verdict = BindingInputClosurePreflight.Run(inv, NoSdkModules, probe: null, NullLogger.Instance);

            Assert.True(verdict.IsClosed);
            Assert.True(verdict.HadUnadjudicatedCandidates);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Obligation_WithProvenanceIdentity_IncludesItReceiptNeutrally()
    {
        var (inv, dir) = PrimaryImporting("IngestionBase", provenance: "converter-run-7");
        try
        {
            var probe = new FakeProbe(m => ImportProbeOutcome.Missing(m));
            var verdict = BindingInputClosurePreflight.Run(inv, NoSdkModules, probe, NullLogger.Instance);

            var ob = Assert.Single(verdict.Obligations);
            Assert.Contains("converter-run-7", ob.Provenance);
            Assert.DoesNotContain("conversion failed to produce", ob.Provenance);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void RunOrFail_ClosedGraph_ReturnsTrue()
    {
        var (inv, dir) = PrimaryImporting("IngestionBase");
        try
        {
            var probe = new FakeProbe(_ => ImportProbeOutcome.Resolvable);
            Assert.True(BindingInputClosurePreflight.RunOrFail(inv, NoSdkModules, probe, NullLogger.Instance));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void RunOrFail_ProvenMissing_ReturnsFalse()
    {
        var (inv, dir) = PrimaryImporting("IngestionBase");
        try
        {
            var probe = new FakeProbe(m => ImportProbeOutcome.Missing(m));
            Assert.False(BindingInputClosurePreflight.RunOrFail(inv, NoSdkModules, probe, NullLogger.Instance));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void RunOrFail_NoPrimarySwiftInterface_SkipsAdvisoryReturnsTrue()
    {
        var inv = new InputInventory
        {
            Primary = new InputModuleArtifacts { ModuleName = "Bridge", Source = InputSource.Primary, SwiftInterfacePath = null },
            Dependencies = Array.Empty<InputModuleArtifacts>(),
        };
        var probe = new FakeProbe(m => ImportProbeOutcome.Missing(m));
        Assert.True(BindingInputClosurePreflight.RunOrFail(inv, NoSdkModules, probe, NullLogger.Instance));
    }

    [Theory]
    [InlineData(null)]                 // no probe at all
    [InlineData("inconclusive")]       // probe cannot decide
    [InlineData("different-name")]     // probe reports a DIFFERENT transitive missing
    public void UnadjudicatedDeferral_RecordsInfoNotDegradation(string? mode)
    {
        // The fail-open contract: a candidate the preflight could NOT prove absent is deferred to the
        // wrapper compile. That deferral must NOT be recorded as a degradation — under --strict-inputs a
        // degradation escalates to a fatal SWIFTBIND027, which would turn the deliberate deferral into a
        // false early failure. Only a probe confirming the SAME module absent is a hard failure, and that
        // path is the SWIFTBIND119 obligation (never this one).
        var (inv, dir) = PrimaryImporting("IngestionBase");
        try
        {
            InputResolutionReport.Reset();
            IModuleImportProbe? probe = mode switch
            {
                null => null,
                "inconclusive" => new FakeProbe(_ => ImportProbeOutcome.Inconclusive),
                _ => new FakeProbe(_ => ImportProbeOutcome.Missing("SomeDeepTransitive")),
            };

            var verdict = BindingInputClosurePreflight.Run(inv, NoSdkModules, probe, NullLogger.Instance);

            Assert.True(verdict.IsClosed);
            Assert.True(verdict.HadUnadjudicatedCandidates);
            Assert.False(InputResolutionReport.HasDegradations);
            Assert.Contains(InputResolutionReport.Decisions,
                d => d.Severity == InputResolutionSeverity.Info && d.Category == InputResolutionCategory.Dependency);
        }
        finally
        {
            InputResolutionReport.Reset();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ProvenMissingObligation_DoesNotRecordDegradation()
    {
        // The hard-failure path surfaces via the SWIFTBIND119 log, not the input-resolution report, so it
        // must not leave a --strict-inputs degradation behind that would double-fail as SWIFTBIND027.
        var (inv, dir) = PrimaryImporting("IngestionBase");
        try
        {
            InputResolutionReport.Reset();
            var probe = new FakeProbe(m => ImportProbeOutcome.Missing(m));
            var verdict = BindingInputClosurePreflight.Run(inv, NoSdkModules, probe, NullLogger.Instance);

            Assert.False(verdict.IsClosed);
            Assert.False(InputResolutionReport.HasDegradations);
        }
        finally
        {
            InputResolutionReport.Reset();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void CollectFrameworkSearchRoots_IncludesSliceParentAndNestedFrameworks()
    {
        // The probe's -F roots must be a generous SUPERSET of the wrapper compile's: the slice dir, its
        // parent (sibling co-location), and each <slice>/*.framework/Frameworks nested dir.
        var root = Path.Combine(Path.GetTempPath(), "ingestion-roots-" + Guid.NewGuid().ToString("N"));
        var slice = Path.Combine(root, "ios-arm64-simulator");
        var nested = Path.Combine(slice, "Bridge.framework", "Frameworks");
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(Path.Combine(slice, "Base.framework")); // a sibling co-located under the slice
        try
        {
            var inv = new InputInventory
            {
                Primary = new InputModuleArtifacts
                {
                    ModuleName = "Bridge",
                    Source = InputSource.Primary,
                    FrameworkSearchPath = slice,
                },
                Dependencies = Array.Empty<InputModuleArtifacts>(),
            };

            var roots = BindingInputClosurePreflight.CollectFrameworkSearchRoots(inv);

            Assert.Contains(Path.GetFullPath(slice), roots);
            Assert.Contains(Path.GetFullPath(root), roots);   // slice parent (sibling co-location)
            Assert.Contains(Path.GetFullPath(nested), roots); // nested framework Frameworks dir
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
