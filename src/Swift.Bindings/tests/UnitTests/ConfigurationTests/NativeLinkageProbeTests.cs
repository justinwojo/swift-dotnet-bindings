// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests
{
    /// <summary>
    /// Tests for <see cref="NativeLinkageProbe"/>, the static-vs-dynamic classifier that
    /// drives Gap 2's force_load decision. The load-bearing asymmetry: only a genuine
    /// <c>ar</c> archive is <see cref="NativeLinkage.Static"/>; a dylib AND any non-binary
    /// (a TBD/JSON stub, a missing path) must be <see cref="NativeLinkage.Dynamic"/> so the
    /// wrapper never force-loads something that isn't an archive.
    /// </summary>
    public class NativeLinkageProbeTests
    {
        private static readonly NullLogger Logger = NullLogger.Instance;

        /// <summary>Creates a real temp file (so Detect's File.Exists passes) with given bytes.</summary>
        private sealed class TempFile : IDisposable
        {
            public string Path { get; }
            public TempFile(byte[]? content = null)
            {
                Path = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(), $"linkageprobe_{Guid.NewGuid():N}.bin");
                File.WriteAllBytes(Path, content ?? new byte[] { 0, 1, 2, 3 });
            }
            public void Dispose() { try { File.Delete(Path); } catch { /* best effort */ } }
        }

        [Fact]
        public void Detect_FileOutputAndMagicFallback_ClassifyArchiveAndNonArchivePayloads()
        {
            var archiveMagic = new byte[] { 0x21, 0x3C, 0x61, 0x72, 0x63, 0x68, 0x3E, 0x0A, 0xFF };
            var machOMagic = new byte[] { 0xCF, 0xFA, 0xED, 0xFE, 0x0C, 0x00, 0x00, 0x01, 0x00 };
            var cases = new (string Label, int Exit, string Output, byte[]? Bytes, NativeLinkage Expected)[]
            {
                ("dylib", 0, "Mach-O 64-bit dynamically linked shared library arm64", null, NativeLinkage.Dynamic),
                ("thin archive", 0, "current ar archive", null, NativeLinkage.Static),
                ("universal archive", 0, "Mach-O universal binary with 2 architectures: " +
                    "[x86_64:current ar archive] [arm64:current ar archive]", null, NativeLinkage.Static),
                ("text stub", 0, "JSON data", null, NativeLinkage.Dynamic),
                ("unavailable file command with archive magic", 1, "", archiveMagic, NativeLinkage.Static),
                ("unavailable file command with Mach-O magic", 1, "", machOMagic, NativeLinkage.Dynamic),
            };

            foreach (var (label, exit, output, bytes, expected) in cases)
            {
                using var fixture = new TempFile(bytes);
                var runner = new MockCommandRunner();
                runner.SetResponse(fixture.Path, exit, output, exit == 0 ? "" : "file: command failed");

                var actual = NativeLinkageProbe.Detect(fixture.Path, runner, Logger);

                Assert.True(expected == actual, $"{label}: expected {expected}, got {actual}.");
                Assert.Equal(("file", $"\"{fixture.Path}\""), Assert.Single(runner.Invocations));
            }
        }

        [Fact]
        public void Detect_Dynamic_ForMissingFile()
        {
            var missing = Path.Combine(Path.GetTempPath(), $"nope_{Guid.NewGuid():N}");
            Assert.Equal(NativeLinkage.Dynamic, NativeLinkageProbe.Detect(missing, new MockCommandRunner(), Logger));
        }

        [Fact]
        public void Detect_Dynamic_ForNullOrEmptyPath()
        {
            Assert.Equal(NativeLinkage.Dynamic, NativeLinkageProbe.Detect(null, new MockCommandRunner(), Logger));
            Assert.Equal(NativeLinkage.Dynamic, NativeLinkageProbe.Detect("", new MockCommandRunner(), Logger));
        }

        // ─────────────────────────────────────────────────────────────────────
        // Real-toolchain checks: the mocked fixture above assumes file(1) emits the
        // literal "current ar archive" / "dynamically linked shared library" strings.
        // The entire Gap 2 force_load decision rests on that assumption, so pin it
        // against the real `file`+`clang`+`ar` toolchain (macOS only).
        // ─────────────────────────────────────────────────────────────────────

        private static bool IsMacOS => RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        [SkippableFact]
        public void Detect_Static_ForRealArArchive_ViaSystemFile()
        {
            Skip.IfNot(IsMacOS, "macOS host tools are required");
            var runner = new SystemCommandRunner();

            var dir = Path.Combine(Path.GetTempPath(), $"linkage_real_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                // A real one-object static archive. `ar rcs` writes the "!<arch>\n" magic,
                // and file(1) reports it as "current ar archive".
                var objPath = Path.Combine(dir, "obj.o");
                var srcPath = Path.Combine(dir, "obj.c");
                File.WriteAllText(srcPath, "int gap2_probe_symbol(void){return 0;}\n");
                var (ccExit, _, _) = runner.Run("xcrun", $"clang -c \"{srcPath}\" -o \"{objPath}\"", timeoutMs: 60000);
                Skip.If(ccExit != 0 || !File.Exists(objPath), "xcrun clang is required");

                var archive = Path.Combine(dir, "libgap2.a");
                var (arExit, _, _) = runner.Run("xcrun", $"ar rcs \"{archive}\" \"{objPath}\"", timeoutMs: 30000);
                Skip.If(arExit != 0 || !File.Exists(archive), "xcrun ar is required");

                Assert.Equal(NativeLinkage.Static, NativeLinkageProbe.Detect(archive, runner, Logger));
            }
            finally { try { Directory.Delete(dir, true); } catch { /* best effort */ } }
        }

        [SkippableFact]
        public void Detect_Dynamic_ForRealDylib_ViaSystemFile()
        {
            Skip.IfNot(IsMacOS, "macOS host tools are required");
            var runner = new SystemCommandRunner();

            var dir = Path.Combine(Path.GetTempPath(), $"linkage_real_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                var srcPath = Path.Combine(dir, "lib.c");
                File.WriteAllText(srcPath, "int gap2_probe_symbol(void){return 0;}\n");
                var dylib = Path.Combine(dir, "libgap2.dylib");
                var (ccExit, _, _) = runner.Run("xcrun",
                    $"clang -dynamiclib \"{srcPath}\" -o \"{dylib}\"", timeoutMs: 60000);
                Skip.If(ccExit != 0 || !File.Exists(dylib), "xcrun clang is required");

                Assert.Equal(NativeLinkage.Dynamic, NativeLinkageProbe.Detect(dylib, runner, Logger));
            }
            finally { try { Directory.Delete(dir, true); } catch { /* best effort */ } }
        }
    }
}
