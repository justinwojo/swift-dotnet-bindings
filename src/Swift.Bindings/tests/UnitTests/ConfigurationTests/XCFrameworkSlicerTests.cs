// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Xml;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests
{
    public class XCFrameworkSlicerTests : IClassFixture<XCFrameworkSlicerTests.SourceFixture>, IDisposable
    {
        private static readonly ILogger _logger = NullLogger.Instance;
        private readonly List<string> _tempDirs = new();

        public void Dispose()
        {
            foreach (var dir in _tempDirs)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }

        private string MakeTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), $"slicer_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            _tempDirs.Add(dir);
            return dir;
        }

        // Synthetic 7-slice xcframework covering all standard Apple platform/variant combinations:
        // ios-arm64, ios-arm64-simulator, ios-arm64-maccatalyst, tvos-arm64,
        // tvos-arm64-simulator, macos-arm64, watchos-arm64
        private static readonly (string id, string platform, string? variant)[] SevenSlices = new (string, string, string?)[]
        {
            ("ios-arm64",                "ios",   null),
            ("ios-arm64-simulator",      "ios",   "simulator"),
            ("ios-arm64-maccatalyst",    "ios",   "maccatalyst"),
            ("tvos-arm64",               "tvos",  null),
            ("tvos-arm64-simulator",     "tvos",  "simulator"),
            ("macos-arm64",              "macos", null),
            ("watchos-arm64",            "watchos", null),
        };

        private readonly SourceFixture _source;

        public XCFrameworkSlicerTests(SourceFixture source) => _source = source;

        public sealed class SourceFixture : IDisposable
        {
            private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("slicer-source-");
            private string? _sevenSliceSource;

            public string SevenSliceSource => _sevenSliceSource ??= CreateFakeXcframework(_root.FullName);

            public void Dispose() => _root.Delete(recursive: true);
        }

        private static string CreateFakeXcframework(
            string rootDir, string moduleName = "Lib", IEnumerable<(string id, string platform, string? variant)>? slices = null) =>
            CreateFakeXcframeworkWithArchs(rootDir, moduleName,
                (slices ?? SevenSlices).Select(slice => (slice.id, slice.platform, slice.variant, new[] { "arm64" })));

        private static string CreateFakeXcframeworkWithArchs(
            string rootDir, string moduleName,
            IEnumerable<(string id, string platform, string? variant, string[] archs)> slices)
        {
            var xcfwPath = Path.Combine(rootDir, $"{moduleName}.xcframework");
            Directory.CreateDirectory(xcfwPath);

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
            sb.AppendLine("<plist version=\"1.0\">");
            sb.AppendLine("<dict>");
            sb.AppendLine("  <key>AvailableLibraries</key>");
            sb.AppendLine("  <array>");
            foreach (var (id, platform, variant, archs) in slices)
            {
                sb.AppendLine("    <dict>");
                sb.AppendLine($"      <key>BinaryPath</key><string>{moduleName}.framework/{moduleName}</string>");
                sb.AppendLine($"      <key>LibraryIdentifier</key><string>{id}</string>");
                sb.AppendLine($"      <key>LibraryPath</key><string>{moduleName}.framework</string>");
                sb.AppendLine("      <key>SupportedArchitectures</key><array>");
                foreach (var a in archs)
                    sb.AppendLine($"        <string>{a}</string>");
                sb.AppendLine("      </array>");
                sb.AppendLine($"      <key>SupportedPlatform</key><string>{platform}</string>");
                if (variant != null)
                    sb.AppendLine($"      <key>SupportedPlatformVariant</key><string>{variant}</string>");
                sb.AppendLine("    </dict>");

                var sliceFx = Path.Combine(xcfwPath, id, $"{moduleName}.framework");
                Directory.CreateDirectory(sliceFx);
                File.WriteAllText(Path.Combine(sliceFx, moduleName), "stub-mach-o");
                File.WriteAllText(Path.Combine(sliceFx, $"{id}-marker.txt"), id);
            }
            sb.AppendLine("  </array>");
            sb.AppendLine("  <key>CFBundlePackageType</key><string>XFWK</string>");
            sb.AppendLine("  <key>XCFrameworkFormatVersion</key><string>1.0</string>");
            sb.AppendLine("</dict>");
            sb.AppendLine("</plist>");
            File.WriteAllText(Path.Combine(xcfwPath, "Info.plist"), sb.ToString());
            return xcfwPath;
        }

        private static List<string> ReadSliceIdentifiers(string slicedXcfwPath)
        {
            var slices = XCFrameworkResolver.ParseInfoPlist(Path.Combine(slicedXcfwPath, "Info.plist"));
            return slices.Select(s => s.LibraryIdentifier).OrderBy(s => s).ToList();
        }

        private static List<string> ListSliceDirs(string xcfwPath)
        {
            return Directory.EnumerateDirectories(xcfwPath)
                .Select(Path.GetFileName)
                .Cast<string>()
                .OrderBy(s => s)
                .ToList();
        }

        // ─────────────────────────────────────────────────────────────────────
        // Predicate tests (pure, no I/O)
        // ─────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("ios-arm64")]
        [InlineData("tvos-arm64")]
        [InlineData("osx-arm64")]
        [InlineData("maccatalyst-arm64")]
        [InlineData("osx-x64")]
        [InlineData("maccatalyst-x64")]
        [InlineData("iossimulator-x64")]
        [InlineData("tvossimulator-x64")]
        public void MatchesRid_RequiresThePlatformVariantAndArchitecture(string rid)
        {
            (string Platform, string? Variant, string Archs, bool Expected)[] cases = rid switch
            {
                "ios-arm64" => [
                    ("ios", null, "arm64", true),
                    ("ios", "simulator", "arm64", true),
                    ("ios", "maccatalyst", "arm64", false),
                    ("tvos", null, "arm64", false),
                    ("macos", null, "arm64", false)],
                "tvos-arm64" => [
                    ("tvos", null, "arm64", true),
                    ("tvos", "simulator", "arm64", true),
                    ("ios", null, "arm64", false)],
                "osx-arm64" => [
                    ("macos", null, "arm64", true),
                    ("ios", null, "arm64", false),
                    ("macos", "simulator", "arm64", false),
                    ("macos", null, "arm64,x86_64", true)],
                "maccatalyst-arm64" => [
                    ("ios", "maccatalyst", "arm64", true),
                    ("ios", null, "arm64", false),
                    ("macos", null, "arm64", false)],
                "osx-x64" => [
                    ("macos", null, "arm64,x86_64", true),
                    ("macos", null, "x86_64", true),
                    ("macos", null, "arm64", false),
                    ("ios", null, "arm64,x86_64", false)],
                "maccatalyst-x64" => [
                    ("ios", "maccatalyst", "arm64,x86_64", true),
                    ("ios", "maccatalyst", "arm64", false),
                    ("ios", null, "arm64,x86_64", false)],
                "iossimulator-x64" => [
                    ("ios", "simulator", "arm64,x86_64", true),
                    ("ios", null, "arm64,x86_64", false),
                    ("ios", "simulator", "arm64", false)],
                "tvossimulator-x64" => [
                    ("tvos", "simulator", "arm64,x86_64", true),
                    ("tvos", null, "arm64,x86_64", false)],
                _ => throw new ArgumentOutOfRangeException(nameof(rid))
            };

            foreach (var (platform, variant, archs, expected) in cases)
            {
                var slice = new XCFrameworkSlice
                {
                    BinaryPath = "Lib.framework/Lib",
                    LibraryIdentifier = "test",
                    LibraryPath = "Lib.framework",
                    SupportedArchitectures = archs.Split(',').ToList(),
                    SupportedPlatform = platform,
                    SupportedPlatformVariant = variant
                };
                Assert.True(expected == XCFrameworkSlicer.MatchesRid(slice, rid),
                    $"{rid}: expected match={expected} for {platform}/{variant ?? "none"} ({archs})");
            }
        }

        // The RID a generation run may pack for: a supported RID of the --platform it generates for.
        [Theory]
        [InlineData(ApplePlatform.MacCatalyst)]
        [InlineData(ApplePlatform.macOS)]
        [InlineData(ApplePlatform.iOS)]
        [InlineData(ApplePlatform.tvOS)]
        public void IsRidOf_AcceptsOnlyTheSupportedRidsOfThePlatform(ApplePlatform platform)
        {
            (string Rid, bool Expected)[] cases = platform switch
            {
                ApplePlatform.MacCatalyst => [("maccatalyst-arm64", true), ("maccatalyst-x64", true), ("osx-x64", false), ("ios-arm64", false), ("maccatalyst-arm", false)],
                ApplePlatform.macOS => [("osx-x64", true), ("linux-x64", false)],
                ApplePlatform.iOS => [("ios-arm64", true), ("iossimulator-x64", true), ("maccatalyst-x64", false), ("tvos-arm64", false)],
                ApplePlatform.tvOS => [("tvossimulator-x64", true)],
                _ => throw new ArgumentOutOfRangeException(nameof(platform))
            };

            foreach (var (rid, expected) in cases)
                Assert.True(expected == XCFrameworkSlicer.IsRidOf(rid, platform),
                    $"{platform}: expected {rid} support to be {expected}");
        }

        [Fact]
        public void WritePrunedInfoPlist_PreservesWideRootInteger_AsInteger()
        {
            // ParsePlistValue boxes every parsed <integer> as long, so a preserved root-level
            // integer key arrives here as long. The writer must still emit <integer>, not fall
            // through to the default string path — otherwise read→prune→write corrupts the type.
            var rootDict = new Dictionary<string, object>
            {
                ["CFBundlePackageType"] = "XFWK",
                ["BuildMachineOSBuild"] = 9999999999L, // > int.MaxValue
                ["AvailableLibraries"] = new List<object>(),
            };
            var keptSlices = new List<XCFrameworkSlice>
            {
                new XCFrameworkSlice
                {
                    BinaryPath = "Lib.framework/Lib",
                    LibraryIdentifier = "ios-arm64",
                    LibraryPath = "Lib.framework",
                    SupportedArchitectures = new List<string> { "arm64" },
                    SupportedPlatform = "ios",
                    SupportedPlatformVariant = null,
                },
            };

            var dir = MakeTempDir();
            var plistPath = Path.Combine(dir, "Info.plist");
            XCFrameworkSlicer.WritePrunedInfoPlist(rootDict, keptSlices, plistPath);

            var doc = new XmlDocument();
            doc.Load(plistPath);
            var valueNode = doc.SelectSingleNode(
                "/plist/dict/key[text()='BuildMachineOSBuild']/following-sibling::*[1]");
            Assert.NotNull(valueNode);
            Assert.Equal("integer", valueNode!.Name);
            Assert.Equal("9999999999", valueNode.InnerText);
        }

        [Fact]
        public void WritePrunedInfoPlist_LibrarySlice_RoundTripsHeadersPath()
        {
            // A library-type slice (bare archive + headers directory) names its headers with
            // HeadersPath; a sliced copy that drops it leaves consumers looking in the wrong place.
            var dir = MakeTempDir();
            var plistPath = Path.Combine(dir, "Info.plist");
            XCFrameworkSlicer.WritePrunedInfoPlist(
                new Dictionary<string, object> { ["CFBundlePackageType"] = "XFWK" },
                new List<XCFrameworkSlice>
                {
                    new XCFrameworkSlice
                    {
                        BinaryPath = "libLib.a",
                        HeadersPath = "include",
                        LibraryIdentifier = "ios-arm64",
                        LibraryPath = "libLib.a",
                        SupportedArchitectures = new List<string> { "arm64" },
                        SupportedPlatform = "ios",
                    },
                },
                plistPath);

            var reparsed = XCFrameworkResolver.ParseInfoPlist(plistPath);

            Assert.Equal("include", Assert.Single(reparsed).HeadersPath);
        }

        [Theory]
        [InlineData("osx-x64", "x86_64")]
        [InlineData("maccatalyst-x64", "x86_64")]
        [InlineData("iossimulator-x64", "x86_64")]
        [InlineData("osx-arm64", "arm64")]
        [InlineData("ios-arm64", "arm64")]
        public void RequiredArchitecture_MapsSuffix(string rid, string expectedArch)
        {
            Assert.Equal(expectedArch, XCFrameworkSlicer.RequiredArchitecture(rid));
        }

        [Fact]
        public void RequiredArchitecture_NoArchSuffix_Throws()
        {
            Assert.Throws<ArgumentException>(() => XCFrameworkSlicer.RequiredArchitecture("osx"));
        }

        [Fact]
        public void MatchesRid_UnsupportedRid_Throws()
        {
            var slice = new XCFrameworkSlice
            {
                BinaryPath = "", LibraryIdentifier = "x", LibraryPath = "x",
                SupportedArchitectures = new List<string>(), SupportedPlatform = "ios"
            };
            Assert.Throws<ArgumentException>(() => XCFrameworkSlicer.MatchesRid(slice, "linux-x64"));
        }

        // ─────────────────────────────────────────────────────────────────────
        // End-to-end Slice() tests (require real ditto on macOS)
        // ─────────────────────────────────────────────────────────────────────

        private static bool IsMacOS => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        [SkippableTheory]
        [InlineData("ios-arm64",          new[] { "ios-arm64", "ios-arm64-simulator" })]
        [InlineData("tvos-arm64",         new[] { "tvos-arm64", "tvos-arm64-simulator" })]
        [InlineData("osx-arm64",          new[] { "macos-arm64" })]
        [InlineData("maccatalyst-arm64",  new[] { "ios-arm64-maccatalyst" })]
        public void Slice_FilteredCorrectlyPerRid(string rid, string[] expectedSliceIds)
        {
            Skip.IfNot(IsMacOS, "macOS host tools are required");

            var root = MakeTempDir();
            var src = _source.SevenSliceSource;
            var dst = Path.Combine(root, $"sliced-{rid}", "Lib.xcframework");

            XCFrameworkSlicer.Slice(src, rid, dst, _logger);

            Assert.Equal(expectedSliceIds.OrderBy(s => s).ToList(), ListSliceDirs(dst));
            Assert.Equal(expectedSliceIds.OrderBy(s => s).ToList(), ReadSliceIdentifiers(dst));

            // Pruned Info.plist preserves CFBundlePackageType and XCFrameworkFormatVersion.
            var doc = new XmlDocument();
            doc.Load(Path.Combine(dst, "Info.plist"));
            Assert.NotNull(doc.SelectSingleNode("/plist/dict/key[text()='CFBundlePackageType']"));
            Assert.NotNull(doc.SelectSingleNode("/plist/dict/key[text()='XCFrameworkFormatVersion']"));
        }

        [SkippableFact]
        public void Slice_ZeroMatch_ThrowsSwiftBind050()
        {
            Skip.IfNot(IsMacOS, "macOS host tools are required");

            var root = MakeTempDir();
            // Build an xcframework with only watchOS slices — none of our 4 RIDs match.
            var src = CreateFakeXcframework(root, slices: new (string, string, string?)[]
            {
                ("watchos-arm64",         "watchos", null),
                ("watchos-arm64-simulator", "watchos", "simulator"),
            });
            var dst = Path.Combine(root, "sliced", "Lib.xcframework");

            var ex = Assert.Throws<InvalidOperationException>(
                () => XCFrameworkSlicer.Slice(src, "ios-arm64", dst, _logger));
            Assert.Contains("SWIFTBIND050", ex.Message);
            Assert.Contains("ios-arm64", ex.Message);
        }

        [SkippableFact]
        public void Slice_FatMacOSSource_RetainedForBothOsxRids()
        {
            Skip.IfNot(IsMacOS, "macOS host tools are required");

            var root = MakeTempDir();
            // A typical desktop lib: one fat macOS slice carrying arm64 + x86_64.
            var src = CreateFakeXcframeworkWithArchs(root, "Lib", new (string, string, string?, string[])[]
            {
                ("macos-arm64", "macos", null, new[] { "arm64", "x86_64" }),
                ("watchos-arm64", "watchos", null, new[] { "arm64" }),
            });

            // The SAME fat slice serves osx-arm64 AND osx-x64 — no per-arch duplication needed.
            foreach (var rid in new[] { "osx-arm64", "osx-x64" })
            {
                var dst = Path.Combine(root, $"sliced-{rid}", "Lib.xcframework");
                XCFrameworkSlicer.Slice(src, rid, dst, _logger);
                Assert.Equal(new[] { "macos-arm64" }, ListSliceDirs(dst));
            }
        }

        [SkippableFact]
        public void Slice_OsxX64_ArmOnlyMacOSSource_ThrowsSwiftBind051()
        {
            Skip.IfNot(IsMacOS, "macOS host tools are required");

            var root = MakeTempDir();
            // macOS slice exists but carries ONLY arm64 — osx-x64 must fail loud, not fall back.
            var src = CreateFakeXcframeworkWithArchs(root, "Lib", new (string, string, string?, string[])[]
            {
                ("macos-arm64", "macos", null, new[] { "arm64" }),
            });
            var dst = Path.Combine(root, "sliced", "Lib.xcframework");

            var ex = Assert.Throws<InvalidOperationException>(
                () => XCFrameworkSlicer.Slice(src, "osx-x64", dst, _logger));
            Assert.Contains("SWIFTBIND051", ex.Message);
            Assert.Contains("x86_64", ex.Message);
        }

        [SkippableFact]
        public void Slice_IdempotentOnAlreadySliced()
        {
            Skip.IfNot(IsMacOS, "macOS host tools are required");

            var root = MakeTempDir();
            // Pre-sliced source: only contains the slices ios-arm64 expects.
            var src = CreateFakeXcframework(root, slices: new (string, string, string?)[]
            {
                ("ios-arm64",           "ios", null),
                ("ios-arm64-simulator", "ios", "simulator"),
            });
            var dst = Path.Combine(root, "sliced", "Lib.xcframework");

            XCFrameworkSlicer.Slice(src, "ios-arm64", dst, _logger);
            Assert.Equal(new[] { "ios-arm64", "ios-arm64-simulator" }.OrderBy(s => s).ToList(), ListSliceDirs(dst));
            Assert.Equal(new[] { "ios-arm64", "ios-arm64-simulator" }.OrderBy(s => s).ToList(), ReadSliceIdentifiers(dst));

            // Slice second time → same result, still valid.
            XCFrameworkSlicer.Slice(src, "ios-arm64", dst, _logger);
            Assert.Equal(new[] { "ios-arm64", "ios-arm64-simulator" }.OrderBy(s => s).ToList(), ListSliceDirs(dst));
        }

        [SkippableFact]
        public void Slice_PreservesSymlinksAndExecBits()
        {
            // A platform guard the CA1416 flow analysis reads, unlike Skip.IfNot.
            if (!OperatingSystem.IsMacOS())
                throw new SkipException("macOS host tools are required");

            var root = MakeTempDir();
            var src = CreateFakeXcframework(root);

            // Inside macos-arm64/Lib.framework/, add Versions/A/Lib + Lib symlink to Versions/A/Lib.
            var fxDir = Path.Combine(src, "macos-arm64", "Lib.framework");
            // wipe stub binary — we'll rebuild with a Versions structure
            File.Delete(Path.Combine(fxDir, "Lib"));
            var versionsA = Path.Combine(fxDir, "Versions", "A");
            Directory.CreateDirectory(versionsA);
            var realBinary = Path.Combine(versionsA, "Lib");
            File.WriteAllText(realBinary, "stub-mach-o");
            File.SetUnixFileMode(realBinary, File.GetUnixFileMode(realBinary) |
                UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            Directory.CreateSymbolicLink(Path.Combine(fxDir, "Versions", "Current"), "A");
            File.CreateSymbolicLink(Path.Combine(fxDir, "Lib"), "Versions/Current/Lib");

            var dst = Path.Combine(root, "sliced-osx", "Lib.xcframework");
            XCFrameworkSlicer.Slice(src, "osx-arm64", dst, _logger);

            var dstFx = Path.Combine(dst, "macos-arm64", "Lib.framework");
            var copiedMode = File.GetUnixFileMode(Path.Combine(dstFx, "Versions", "A", "Lib"));
            Assert.True(copiedMode.HasFlag(UnixFileMode.OtherExecute), $"Expected copied exec bit, mode = {copiedMode}");
            Assert.Equal("A", new DirectoryInfo(Path.Combine(dstFx, "Versions", "Current")).LinkTarget);
            Assert.Equal("Versions/Current/Lib", new FileInfo(Path.Combine(dstFx, "Lib")).LinkTarget);
        }

        [SkippableFact]
        public void Slice_BinaryPlistInput_ParsesViaPlutil()
        {
            Skip.IfNot(IsMacOS, "macOS host tools are required");

            var root = MakeTempDir();
            var src = CreateFakeXcframework(root);
            // Convert the XML Info.plist to binary in-place via plutil
            var plistPath = Path.Combine(src, "Info.plist");
            var (code, _, err) = RunCapture("plutil", $"-convert binary1 \"{plistPath}\"");
            Assert.True(code == 0, $"plutil convert failed: {err}");


            var dst = Path.Combine(root, "sliced-bin", "Lib.xcframework");
            XCFrameworkSlicer.Slice(src, "ios-arm64", dst, _logger);

            Assert.Equal(new[] { "ios-arm64", "ios-arm64-simulator" }.OrderBy(s => s).ToList(),
                ListSliceDirs(dst));
        }

        [Fact]
        public void Slice_MissingSourceXcframework_Throws()
        {
            var ex = Assert.Throws<DirectoryNotFoundException>(
                () => XCFrameworkSlicer.Slice("/nonexistent/Lib.xcframework", "ios-arm64",
                    Path.Combine(MakeTempDir(), "out"), _logger));
            Assert.Contains("Lib.xcframework", ex.Message);
        }

        [Fact]
        public void Slice_MissingInfoPlist_Throws()
        {
            var root = MakeTempDir();
            var emptyXcfw = Path.Combine(root, "Lib.xcframework");
            Directory.CreateDirectory(emptyXcfw);
            Assert.Throws<FileNotFoundException>(
                () => XCFrameworkSlicer.Slice(emptyXcfw, "ios-arm64",
                    Path.Combine(root, "out"), _logger));
        }

        // ─────────────────────────────────────────────────────────────────────
        // Helpers
        // ─────────────────────────────────────────────────────────────────────

        private static (int Code, string Out, string Err) RunCapture(string cmd, string args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = cmd,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd();
            string e = p.StandardError.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, o, e);
        }
    }
}
