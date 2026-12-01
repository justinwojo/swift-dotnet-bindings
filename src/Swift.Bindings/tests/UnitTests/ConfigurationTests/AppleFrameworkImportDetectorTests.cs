// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Linq;

using Xunit;

namespace BindingsGeneration.Tests
{
    // Detection of cross-Apple-framework dep edges from .swiftinterface `import` lines.
    // Used by apple-framework-mode (SwiftAppleFrameworkTarget) so the SDK can auto-inject
    // <PackageReference> items for transitive Apple binding-package deps.
    //
    // Behavior cliff: registry lookup is the gate. Modules without a registered packageId
    // (markers like Swift, _Concurrency, simd, and Apple SDK modules that don't ship as
    // a standalone binding package) MUST be silently dropped — only modules with a known
    // SwiftBindings.Apple.<Module> package emit a dep edge.

    public class AppleFrameworkImportDetectorExtractImportsTests
    {
        private const string InterfacePath = "/tmp/Test.swiftinterface";

        [Fact]
        public void ImportProjections_PreserveSourceEdgesAndFilterByAccess()
        {
            var text = """
                // swift-interface-format-version: 1.0
                // swift-compiler-version: Apple Swift version 6.2
                // swift-module-flags: -target arm64e-apple-ios26.2 -enable-objc-interop
                import ARKit
                import Combine
                import CoreGraphics
                import struct Foundation.URL
                @_exported import RealityFoundation
                import Swift
                import UIKit
                import _Concurrency
                import _StringProcessing
                import simd

                  private import PrivateSupport
                internal import InternalSupport
                fileprivate import FileSupport
                package import PackageSupport
                @_implementationOnly import ImplementationSupport
                open import OpenSupport
                @_spi(Internal) import SpiSupport
                public import PencilKit.PKDrawing
                @_exported public import ImagePlayground
                public @_exported import PublicExport
                @_spi(Internal) public import PublicSpi
                import class ObjCSupport.View
                import enum PublisherSupport.Publishers
                import ARKit
                """;

            var edges = AppleFrameworkImportDetector.ExtractImportEdges(text, InterfacePath);
            Assert.All(edges, edge => Assert.Equal(InterfacePath, edge.InterfacePath));
            Assert.Equal(
                new[]
                {
                    (4, "ARKit", ImportAccess.Plain, false, false, false),
                    (5, "Combine", ImportAccess.Plain, false, false, false),
                    (6, "CoreGraphics", ImportAccess.Plain, false, false, false),
                    (7, "Foundation", ImportAccess.Plain, false, false, false),
                    (8, "RealityFoundation", ImportAccess.Plain, true, false, false),
                    (9, "Swift", ImportAccess.Plain, false, false, false),
                    (10, "UIKit", ImportAccess.Plain, false, false, false),
                    (11, "_Concurrency", ImportAccess.Plain, false, false, false),
                    (12, "_StringProcessing", ImportAccess.Plain, false, false, false),
                    (13, "simd", ImportAccess.Plain, false, false, false),
                    (15, "PrivateSupport", ImportAccess.Private, false, false, true),
                    (16, "InternalSupport", ImportAccess.Internal, false, false, true),
                    (17, "FileSupport", ImportAccess.FilePrivate, false, false, true),
                    (18, "PackageSupport", ImportAccess.Package, false, false, true),
                    (19, "ImplementationSupport", ImportAccess.Plain, false, true, true),
                    (20, "OpenSupport", ImportAccess.Public, false, false, false),
                    (21, "SpiSupport", ImportAccess.Plain, false, false, false),
                    (22, "PencilKit", ImportAccess.Public, false, false, false),
                    (23, "ImagePlayground", ImportAccess.Public, true, false, false),
                    (24, "PublicExport", ImportAccess.Public, true, false, false),
                    (25, "PublicSpi", ImportAccess.Public, false, false, false),
                    (26, "ObjCSupport", ImportAccess.Plain, false, false, false),
                    (27, "PublisherSupport", ImportAccess.Plain, false, false, false),
                    (28, "ARKit", ImportAccess.Plain, false, false, false),
                },
                edges.Select(edge => (edge.Line, edge.ModuleName, edge.Access, edge.IsExported,
                    edge.IsImplementationOnly, edge.IsNonPublic)));
            Assert.Equal(
                edges.Take(edges.Count - 1).Select(edge => edge.ModuleName),
                AppleFrameworkImportDetector.ExtractImports(text));
            Assert.Equal(
                new[] { "FileSupport", "ImplementationSupport", "InternalSupport", "PackageSupport", "PrivateSupport" },
                AppleFrameworkImportDetector.ExtractNonPublicImports(text).OrderBy(name => name, StringComparer.Ordinal));
        }

        [Fact]
        public void ExtractImports_EmptyOrWhitespace_ReturnsEmpty()
        {
            foreach (var (label, text) in new[] { ("empty", string.Empty), ("whitespace", "   \n\t  "), ("null", null!) })
            {
                Assert.Equal((label, 0), (label, AppleFrameworkImportDetector.ExtractImports(text).Count));
                Assert.Equal((label, 0), (label, AppleFrameworkImportDetector.ExtractImportEdges(text, InterfacePath).Count));
                Assert.Equal((label, 0), (label, AppleFrameworkImportDetector.ExtractNonPublicImports(text).Count));
            }
        }

        [Fact]
        public void ExtractImports_NoImportsInBody_ReturnsEmpty()
        {
            // `import` appearing inside a body (not at start of line) must not match.
            // Without the multiline anchor, we'd accidentally pick up things like
            // `imports: [...]` in a comment.
            var text = """
                public func process(imports: [String]) {
                  // some import-related work
                }
                """;

            var result = AppleFrameworkImportDetector.ExtractImports(text);

            Assert.Empty(result);
        }
    }

    public class AppleFrameworkImportDetectorResolveDependenciesTests
    {
        [Fact]
        public void ResolveDependencies_RealityKitImports_OnlyEmitsRealityFoundation()
        {
            // RealityKit keeps the edge to its source module and excludes self imports,
            // repeated edges, markers and modules without a binding package.
            var imports = new[]
            {
                "ARKit", "Combine", "CoreGraphics", "Foundation", "GameController",
                "GroupActivities", "Metal", "MultipeerConnectivity", "RealityFoundation",
                "Swift", "UIKit", "_Concurrency", "_StringProcessing", "_SwiftConcurrencyShims",
                "simd", "__ObjC", "UnregisteredSupport", "RealityKit", "RealityFoundation",
            };

            var result = AppleFrameworkImportDetector.ResolveDependencies(imports, "RealityKit", "26.2.1");

            Assert.Single(result);
            Assert.Equal("RealityFoundation", result[0].ModuleName);
            Assert.Equal("SwiftBindings.Apple.RealityFoundation", result[0].PackageId);
            Assert.Equal("[26.2.1,26.3.0)", result[0].VersionRange);
        }

        [Fact]
        public void ResolveDependencies_FiltersUmbrellaOfCurrentModule()
        {
            // RealityFoundation is declared @_implementationOnly through RealityKit
            // (compileImportModule="RealityKit"), so the canonical Swift names in its OWN ABI JSON
            // wear the umbrella prefix — its `Entity` is spelled `RealityKit.Entity`. Those are not
            // cross-framework references, so no PackageReference is owed. Emitting one would point
            // RealityFoundation's package at the framework it is a facet of, and since RealityKit's
            // package legitimately depends on RealityFoundation's, NuGet fails the restore on the
            // resulting cycle.
            var imports = new[] { "RealityKit", "ARKit", "Foundation" };

            var result = AppleFrameworkImportDetector.ResolveDependencies(imports, "RealityFoundation", "26.2.1");

            Assert.DoesNotContain(result, d => d.ModuleName == "RealityKit");
        }

        [Fact]
        public void ResolveDependencies_SortsAlphabeticallyForDeterminism()
        {
            // ResolveDependencies sorts by module name so the emitted stdout (and the
            // injected PackageReference items, and the nuspec dependencies group) is
            // deterministic regardless of swiftinterface line order.
            var imports = new[] { "RealityFoundation", "RealityKit" };

            var result = AppleFrameworkImportDetector.ResolveDependencies(imports, "Other", "26.2.1");

            Assert.Equal(2, result.Count);
            Assert.Equal("RealityFoundation", result[0].ModuleName);
            Assert.Equal("RealityKit", result[1].ModuleName);
        }

        [Fact]
        public void ResolveDependencies_EmptyImports_ReturnsEmpty()
        {
            var result = AppleFrameworkImportDetector.ResolveDependencies(
                System.Array.Empty<string>(), "RealityKit", "26.2.1");
            Assert.Empty(result);
        }
    }

    public class AppleFrameworkImportDetectorComputeBoundedVersionRangeTests
    {
        // Each Apple SDK train (Xcode minor release) produces a coordinated set of
        // SwiftBindings.Apple.<Module> packages at the same Y.Z; the bounded range
        // [X.Y.Z, X.(Y+1).0) ensures cross-framework deps within a train resolve
        // to a consistent set without floating into the next train.

        [Theory]
        [InlineData("26.2.1", "[26.2.1,26.3.0)")]
        [InlineData("26.0.0", "[26.0.0,26.1.0)")]
        [InlineData("26.9.5", "[26.9.5,26.10.0)")]
        [InlineData("27.0.0", "[27.0.0,27.1.0)")]
        // Two-component input ("major.minor") is permitted — the lower bound is taken
        // verbatim (NuGet treats "26.2" as "26.2.0") and the upper bound increments minor.
        [InlineData("26.2", "[26.2,26.3.0)")]
        public void ComputeBoundedVersionRange_ValidVersion_ReturnsExpected(
            string appleVersion, string expectedRange)
        {
            Assert.Equal(expectedRange, AppleFrameworkImportDetector.ComputeBoundedVersionRange(appleVersion));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("26")]              // single component
        [InlineData("notaversion")]     // no dots
        [InlineData("notaversion.beta")] // no numeric prefix
        [InlineData("26.notnumeric")]   // non-numeric minor
        public void ComputeBoundedVersionRange_InvalidVersion_Throws(string appleVersion)
        {
            Assert.Throws<System.ArgumentException>(() =>
                AppleFrameworkImportDetector.ComputeBoundedVersionRange(appleVersion));
        }
    }

    public class AppleFrameworkImportDetectorDetectTests
    {
        // The Detect convenience wrapper round-trips the file → text → imports →
        // dep-edges pipeline. Use a temp file so the test doesn't depend on a live
        // Apple SDK install (CI runs Linux; only the MSBuild target shells out on Mac).

        [Fact]
        public void Detect_RealityKitShapedSwiftinterface_EmitsRealityFoundationDep()
        {
            var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "apple-import-detector-tests-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tempDir);
            try
            {
                var path = System.IO.Path.Combine(tempDir, "test.swiftinterface");
                System.IO.File.WriteAllText(path, """
                    // swift-interface-format-version: 1.0
                    import ARKit
                    import Foundation
                    @_exported import RealityFoundation
                    import Swift
                    import simd
                    """);

                var result = AppleFrameworkImportDetector.Detect(path, "RealityKit", "26.2.1");

                Assert.Single(result);
                Assert.Equal("RealityFoundation", result[0].ModuleName);
                Assert.Equal("SwiftBindings.Apple.RealityFoundation", result[0].PackageId);
                Assert.Equal("[26.2.1,26.3.0)", result[0].VersionRange);
            }
            finally
            {
                System.IO.Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void Detect_NonPublicImportOfRegisteredModule_StillEmitsDep()
        {
            // DELIBERATE BEHAVIOR LOCK: a non-public import (@_implementationOnly /
            // private / internal import) of a REGISTERED module must STILL produce a
            // dep edge. Unlike the wrapper re-emission path (ModuleHandler, which drops
            // non-public imports via ExtractNonPublicImports so swiftc doesn't try to
            // `import` a C++-only sibling), dependency detection must keep them: this
            // binding's compiled dylib links the module at runtime regardless of import
            // visibility, so the consumer's package must transitively pull its binding
            // package or hit DllNotFound. If this test ever "fixes" non-public imports
            // out of the dep set, it has reintroduced that shipping hazard.
            var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "apple-import-detector-tests-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tempDir);
            try
            {
                var path = System.IO.Path.Combine(tempDir, "test.swiftinterface");
                System.IO.File.WriteAllText(path, """
                    // swift-interface-format-version: 1.0
                    import Foundation
                    @_implementationOnly import RealityFoundation
                    import Swift
                    """);

                var result = AppleFrameworkImportDetector.Detect(path, "RealityKit", "26.2.1");

                Assert.Single(result);
                Assert.Equal("RealityFoundation", result[0].ModuleName);
                Assert.Equal("SwiftBindings.Apple.RealityFoundation", result[0].PackageId);
            }
            finally
            {
                System.IO.Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void Detect_NonexistentFile_Throws()
        {
            var bogusPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "definitely-does-not-exist-" + System.Guid.NewGuid().ToString("N") + ".swiftinterface");

            Assert.Throws<System.IO.FileNotFoundException>(() =>
                AppleFrameworkImportDetector.Detect(bogusPath, "RealityKit", "26.2.1"));
        }
    }
}
