// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests
{
    #region A. Assembly File Collection Tests

    public class NativeThunkFileCollectionTests
    {
        [Fact]
        public void CollectAssemblyFiles_EmptyDirectory_ReturnsEmpty()
        {
            var dir = CreateTempDir();
            try
            {
                var files = NativeThunkCompiler.CollectAssemblyFiles(dir);
                Assert.Empty(files);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void CollectAssemblyFiles_NonexistentDirectory_ReturnsEmpty()
        {
            var files = NativeThunkCompiler.CollectAssemblyFiles("/nonexistent/path");
            Assert.Empty(files);
        }

        private static string CreateTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), $"thunk_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    #endregion

    #region B. Thunk Compilation Tests

    public class NativeThunkCompilationTests
    {
        [Fact]
        public void CompileThunkObjects_NoAssemblyFiles_ReturnsNull()
        {
            var dir = CreateTempDir();
            try
            {
                var result = NativeThunkCompiler.CompileThunkObjects(
                    dir, "arm64-apple-ios17.0-simulator", "/sdk/path",
                    NullLogger.Instance);
                Assert.Null(result);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void CompileThunkObjects_CollectsAndCompilesOnlyTargetAssemblyInOrder()
        {
            var dir = CreateTempDir();
            try
            {
                foreach (var name in new[] { "Zeta.arm64.s", "Alpha.x86_64.s", "Alpha.swift", "Alpha.cs", "Alpha.s", "Alpha.arm64.s" })
                    File.WriteAllText(Path.Combine(dir, name), "");

                var sources = new[] { Path.Combine(dir, "Alpha.arm64.s"), Path.Combine(dir, "Zeta.arm64.s") };
                var objects = new[] { Path.Combine(dir, "Alpha.arm64.o"), Path.Combine(dir, "Zeta.arm64.o") };
                Assert.Equal(sources, NativeThunkCompiler.CollectAssemblyFiles(dir));

                const string target = "arm64-apple-ios17.0-simulator";
                const string sdk = "/path with spaces/sdk";
                var runner = new MockCommandRunner();
                runner.SetResponse("clang -c", 0, "");

                var result = NativeThunkCompiler.CompileThunkObjects(dir, target, sdk, NullLogger.Instance, runner);

                Assert.NotNull(result);
                Assert.Equal(2, result!.CompiledFileCount);
                Assert.Equal(2, result.ThunkObjectCount);
                Assert.Equal(objects, result.ObjectFiles);
                Assert.Equal(
                    new[]
                    {
                        ("xcrun", $"clang -c \"{sources[0]}\" -o \"{objects[0]}\" -target {target} -isysroot \"{sdk}\""),
                        ("xcrun", $"clang -c \"{sources[1]}\" -o \"{objects[1]}\" -target {target} -isysroot \"{sdk}\""),
                    },
                    runner.Invocations);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void CompileThunkObjects_ThrowsOnClangFailure()
        {
            var dir = CreateTempDir();
            try
            {
                File.WriteAllText(Path.Combine(dir, "Bad.arm64.s"), "invalid asm");

                var mockRunner = new MockCommandRunner();
                mockRunner.SetResponse("clang -c", 1, "", "error: invalid instruction");

                var ex = Assert.Throws<InvalidOperationException>(() =>
                    NativeThunkCompiler.CompileThunkObjects(
                        dir, "arm64-apple-ios17.0-simulator", "/sdk/path",
                        NullLogger.Instance, mockRunner));

                Assert.Contains("Thunk assembly compilation failed", ex.Message);
                Assert.Contains("Bad.arm64.s", ex.Message);
            }
            finally { Directory.Delete(dir, true); }
        }

        private static string CreateTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), $"thunk_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    #endregion

    #region C. Clang Linking Tests

    public class NativeThunkLinkingTests
    {
        [Fact]
        public void LinkWithClang_InvokesClangShared()
        {
            var mockRunner = new MockCommandRunner();
            mockRunner.SetResponse("clang -shared", 0, "", "");

            NativeThunkCompiler.LinkWithClang(
                new[] { "/tmp/thunk1.o", "/tmp/thunk2.o" },
                "/tmp/output/binary",
                "TestSwiftBindings",
                "arm64-apple-ios17.0-simulator",
                "/sdk/path",
                mockRunner,
                NullLogger.Instance);

            var call = mockRunner.Invocations.First(i => i.Arguments.Contains("clang -shared"));
            Assert.Contains("-target arm64-apple-ios17.0-simulator", call.Arguments);
            Assert.Contains("-isysroot \"/sdk/path\"", call.Arguments);
            Assert.Contains("-install_name @rpath/TestSwiftBindings.framework/TestSwiftBindings", call.Arguments);
            Assert.Contains("-o \"/tmp/output/binary\"", call.Arguments);
            Assert.Contains("/tmp/thunk1.o", call.Arguments);
            Assert.Contains("/tmp/thunk2.o", call.Arguments);
            Assert.DoesNotContain("-force_load", call.Arguments);
        }

        [Fact]
        public void LinkWithClang_ThrowsOnFailure()
        {
            var mockRunner = new MockCommandRunner();
            mockRunner.SetResponse("clang -shared", 1, "", "ld: error: undefined symbols");

            var ex = Assert.Throws<InvalidOperationException>(() =>
                NativeThunkCompiler.LinkWithClang(
                    new[] { "/tmp/thunk.o" },
                    "/tmp/output/binary",
                    "TestSwiftBindings",
                    "arm64-apple-ios17.0-simulator",
                    "/sdk/path",
                    mockRunner,
                    NullLogger.Instance));

            Assert.Contains("Thunk linking failed", ex.Message);
        }

        [Fact]
        public void LinkWithClang_ForceLoadBinary_EmitsClangForceLoadFlag()
        {
            // Gap 2: the thunk-only (no Swift wrapper) link path must also force-load a
            // static-archive primary so the wrapper carries its ObjC classes. clang takes
            // the linker flag as `-Xlinker -force_load -Xlinker <path>`, one argument however the path
            // is spelled: clang splits a `-Wl,` value at every comma, so a path with one would reach ld
            // as two arguments. The binary must exist on disk.
            var archive = Path.Combine(Path.GetTempPath(), $"clang_forceload_{Guid.NewGuid():N},release.a");
            File.WriteAllBytes(archive, new byte[] { 0x21, 0x3C, 0x61, 0x72, 0x63, 0x68, 0x3E, 0x0A });
            try
            {
                var mockRunner = new MockCommandRunner();
                mockRunner.SetResponse("clang -shared", 0, "", "");

                NativeThunkCompiler.LinkWithClang(
                    new[] { "/tmp/thunk.o" },
                    "/tmp/output/binary",
                    "TestSwiftBindings",
                    "arm64-apple-ios17.0-simulator",
                    "/sdk/path",
                    mockRunner,
                    NullLogger.Instance,
                    forceLoadBinaries: new[] { archive });

                var call = mockRunner.Invocations.First(i => i.Arguments.Contains("clang -shared"));
                Assert.Contains($"-Xlinker -force_load -Xlinker \"{archive}\"", call.Arguments);
                Assert.DoesNotContain("-Wl,-force_load", call.Arguments);
            }
            finally
            {
                File.Delete(archive);
            }
        }

    }

    #endregion

    #region D. SwiftWrapperCompiler Thunk Integration Tests

    public class SwiftWrapperThunkIntegrationTests
    {
        [Fact]
        public void CompileSlice_WithThunkAssembly_CompilesThunksBeforeSwiftc()
        {
            // Verify that when .arm64.s files exist alongside .swift files,
            // both clang (thunk compile) and swiftc (wrapper compile) are invoked
            var dir = CreateTempDir();
            try
            {
                // Create Swift file + assembly file
                File.WriteAllText(Path.Combine(dir, "Wrapper.swift"), "import Foundation\n@_cdecl(\"test\") func test() {}");
                File.WriteAllText(Path.Combine(dir, "Module.arm64.s"), ".globl _thunk_test\n_thunk_test:\n  ret");

                // Create dylib with Info.plist for deployment target
                var dylibPath = Path.Combine(dir, "source.framework", "Source");
                Directory.CreateDirectory(Path.GetDirectoryName(dylibPath)!);
                File.WriteAllText(dylibPath, "");
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(dylibPath)!, "Info.plist"),
                    "<?xml version=\"1.0\"?><plist><dict><key>MinimumOSVersion</key><string>16.0</string></dict></plist>");

                var mockRunner = new MockCommandRunner();
                mockRunner.SetResponse("--show-sdk-path", 0, "/Applications/Xcode.app/Contents/Developer/Platforms/iPhoneSimulator.platform/Developer/SDKs/iPhoneSimulator.sdk");
                mockRunner.SetResponse("clang -c", 0, "", "");
                mockRunner.SetResponse("swiftc", 0, "", "");
                mockRunner.SetResponse("plutil", 0, "{\"MinimumOSVersion\":\"16.0\"}", "");
                // Simulate a successful compile so the post-compile slice-binary validation sees a real
                // Mach-O at swiftc's -o target (and lipo reports the expected arch).
                mockRunner.SynthesizeMachOOutputs = true;

                var slice = new SliceVariant
                {
                    Platform = ApplePlatform.iOS,
                    IsSimulator = true,
                    SdkName = "iphonesimulator",
                    SliceId = "ios-arm64-simulator",
                    PlistPlatformName = "iPhoneSimulator",
                    XCFrameworkPlatformString = "ios",
                    XCFrameworkPlatformVariant = "simulator"
                };

                var result = SwiftWrapperCompiler.CompileSlice(
                    dir, "Test",
                    dir, dylibPath,
                    slice, NullLogger.Instance,
                    commandRunner: mockRunner);

                Assert.NotNull(result);
                var clang = mockRunner.Invocations.FindIndex(i => i.Arguments.StartsWith("clang -c ", StringComparison.Ordinal));
                var swiftc = mockRunner.Invocations.FindIndex(i => i.Arguments.StartsWith("swiftc -emit-library ", StringComparison.Ordinal));
                Assert.True(clang >= 0 && swiftc > clang, "Thunk compilation must precede the Swift wrapper link.");
                Assert.Contains($"\"{Path.Combine(dir, "Module.arm64.o")}\"", mockRunner.Invocations[swiftc].Arguments);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void CompileSlice_NoSwiftNoThunks_ReturnsNull()
        {
            var dir = CreateTempDir();
            try
            {
                var result = SwiftWrapperCompiler.CompileSlice(
                    dir, "Test", dir, Path.Combine(dir, "dylib"),
                    new SliceVariant
                    {
                        Platform = ApplePlatform.iOS, IsSimulator = true,
                        SdkName = "iphonesimulator", SliceId = "ios-arm64-simulator",
                        PlistPlatformName = "iPhoneSimulator",
                        XCFrameworkPlatformString = "ios", XCFrameworkPlatformVariant = "simulator"
                    },
                    NullLogger.Instance);

                Assert.Null(result);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void CompileSlice_SkipThunkCompilation_IgnoresAssemblyFiles()
        {
            var dir = CreateTempDir();
            try
            {
                // Only assembly files, no Swift — with skipThunkCompilation=true, should return null
                File.WriteAllText(Path.Combine(dir, "Module.arm64.s"), ".globl _thunk\n_thunk:\n  ret");

                var result = SwiftWrapperCompiler.CompileSlice(
                    dir, "Test", dir, Path.Combine(dir, "dylib"),
                    new SliceVariant
                    {
                        Platform = ApplePlatform.iOS, IsSimulator = true,
                        SdkName = "iphonesimulator", SliceId = "ios-arm64-simulator",
                        PlistPlatformName = "iPhoneSimulator",
                        XCFrameworkPlatformString = "ios", XCFrameworkPlatformVariant = "simulator"
                    },
                    NullLogger.Instance,
                    skipThunkCompilation: true);

                Assert.Null(result);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void InvokeSwiftCompiler_WithThunkObjects_AppendsToFileArgs()
        {
            var mockRunner = new MockCommandRunner();
            mockRunner.SetResponse("swiftc", 0, "", "");

            var swiftFiles = new List<string> { "/tmp/wrapper.swift" };
            var thunkObjects = new List<string> { "/tmp/thunk1.o", "/tmp/thunk2.o" };

            SwiftWrapperCompiler.InvokeSwiftCompiler(
                swiftFiles, "/tmp/output/binary", "TestSwiftBindings",
                "arm64-apple-ios17.0-simulator",
                "/Applications/Xcode.app/SDKs/iPhoneSimulator.sdk",
                "/tmp/framework",
                mockRunner, NullLogger.Instance,
                thunkObjectFiles: thunkObjects);

            // The thunk objects go to the link, after the wrapper's own object; the source goes to the compile.
            var compile = mockRunner.Invocations.Single(i => i.Arguments.StartsWith("swiftc -c ", StringComparison.Ordinal));
            var call = mockRunner.Invocations.Single(i => i.Arguments.StartsWith("swiftc -emit-library ", StringComparison.Ordinal));
            Assert.Contains("/tmp/wrapper.swift", compile.Arguments);
            Assert.DoesNotContain(".o\"", compile.Arguments);
            Assert.Matches("/wrapper\\.o\" \"/tmp/thunk1\\.o\" \"/tmp/thunk2\\.o\"$", call.Arguments);
        }

        [Fact]
        public void InvokeSwiftCompiler_NoThunkObjects_WorksNormally()
        {
            var mockRunner = new MockCommandRunner();
            mockRunner.SetResponse("swiftc", 0, "", "");

            var swiftFiles = new List<string> { "/tmp/wrapper.swift" };

            SwiftWrapperCompiler.InvokeSwiftCompiler(
                swiftFiles, "/tmp/output/binary", "TestSwiftBindings",
                "arm64-apple-ios17.0-simulator",
                "/Applications/Xcode.app/SDKs/iPhoneSimulator.sdk",
                "/tmp/framework",
                mockRunner, NullLogger.Instance);

            // The link's only object is the wrapper's own.
            var call = mockRunner.Invocations.Single(i => i.Arguments.StartsWith("swiftc -emit-library ", StringComparison.Ordinal));
            Assert.Single(Regex.Matches(call.Arguments, "\\.o\""));
            Assert.EndsWith("/wrapper.o\"", call.Arguments);
        }

        private static string CreateTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), $"thunk_integ_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    #endregion

    #region E. Bare Static Archive Primary Link Tests

    /// <summary>
    /// A bound module that ships as a bare static archive (<c>lib&lt;Module&gt;.a</c> with <c>Modules/</c> at
    /// the slice root, no <c>.framework</c> bundle) is force-loaded into the wrapper by path. Neither link
    /// path may also name it with <c>-framework</c>: ld cannot find a framework that does not exist, and the
    /// wrapper link fails for every member whose thunk reaches the module.
    /// </summary>
    public class BareStaticArchiveLinkTests : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("bare-static-link-").FullName;

        public void Dispose() => Directory.Delete(_root, recursive: true);

        private string Archive(string relativePath)
        {
            var path = Path.Combine(_root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, "!<arch>\n"u8.ToArray());
            return path;
        }

        [Fact]
        public void SwiftWrapperLink_BareArchive_ForceLoadsItWithoutAFrameworkFlag()
        {
            var archive = Archive("ios-arm64-simulator/libStaticLib.a");
            var args = SwiftLink(archive);

            Assert.Contains($"-Xlinker -force_load -Xlinker \"{archive}\"", args);
            Assert.DoesNotContain("-framework -Xlinker StaticLib", args);
        }

        [Fact]
        public void SwiftWrapperLink_StaticFramework_KeepsItsFrameworkFlag()
        {
            var archive = Archive("ios-arm64-simulator/StaticLib.framework/StaticLib");
            var args = SwiftLink(archive);

            Assert.Contains($"-Xlinker -force_load -Xlinker \"{archive}\"", args);
            Assert.Contains("-Xlinker -framework -Xlinker StaticLib", args);
        }

        [Fact]
        public void ThunkOnlyLink_BareArchive_ForceLoadsItWithoutAFrameworkFlag()
        {
            var archive = Archive("ios-arm64-simulator/libStaticLib.a");
            var args = ClangLink(archive);

            Assert.Contains($"-Xlinker -force_load -Xlinker \"{archive}\"", args);
            Assert.DoesNotContain("-framework StaticLib", args);
        }

        [Fact]
        public void ThunkOnlyLink_StaticFramework_KeepsItsFrameworkFlag()
        {
            var archive = Archive("ios-arm64-simulator/StaticLib.framework/StaticLib");
            var args = ClangLink(archive);

            Assert.Contains("-framework StaticLib", args);
        }

        private string SwiftLink(string archive)
        {
            var runner = new MockCommandRunner();
            runner.SetResponse("swiftc", 0, "", "");
            SwiftWrapperCompiler.InvokeSwiftCompiler(
                new List<string> { "/tmp/wrapper.swift" }, "/tmp/output/binary", "StaticLibSwiftBindings",
                "arm64-apple-ios15.0-simulator", "/sdk/path", Path.Combine(_root, "ios-arm64-simulator"),
                runner, NullLogger.Instance,
                thunkObjectFiles: new List<string> { "/tmp/thunk.o" },
                originalModuleName: "StaticLib",
                forceLoadBinaries: new[] { archive });
            return runner.Invocations.Single(i => i.Arguments.StartsWith("swiftc -emit-library", StringComparison.Ordinal)).Arguments;
        }

        private string ClangLink(string archive)
        {
            var runner = new MockCommandRunner();
            runner.SetResponse("clang -shared", 0, "", "");
            NativeThunkCompiler.LinkWithClang(
                new[] { "/tmp/thunk.o" }, "/tmp/output/binary", "StaticLibSwiftBindings",
                "arm64-apple-ios15.0-simulator", "/sdk/path", runner, NullLogger.Instance,
                frameworkSearchPath: Path.Combine(_root, "ios-arm64-simulator"),
                originalModuleName: "StaticLib",
                forceLoadBinaries: new[] { archive });
            return runner.Invocations.First(i => i.Arguments.Contains("clang -shared")).Arguments;
        }
    }

    #endregion
}
