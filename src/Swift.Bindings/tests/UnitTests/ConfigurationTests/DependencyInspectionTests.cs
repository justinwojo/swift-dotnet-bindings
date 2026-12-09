// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests
{
    /// <summary>
    /// The <c>--inspect-dependencies</c> verb decides, for the SDK, which dependency xcframeworks the
    /// wrapper carries (static) and which another package must ship (dynamic), which static ones a second
    /// carrier would also put into the app, and the package id NuGet gives each referenced project. A wrong
    /// verdict here turns into either a missing native image or two copies of the same code, so each fact is
    /// pinned against real file shapes.
    /// </summary>
    [Collection("ConsoleCapture")]
    public class DependencyInspectionTests : IDisposable
    {
        private static readonly byte[] ArMagic = "!<arch>\n"u8.ToArray();
        private static readonly byte[] Dylib = MachO(fileType: 6);
        private static readonly byte[] RelocatableObject = MachO(fileType: 1);

        private readonly string _root = Path.Combine(Path.GetTempPath(), $"depinspect_{Guid.NewGuid():N}");

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch { /* best effort */ }
        }

        private static byte[] MachO(uint fileType)
        {
            var bytes = new byte[32];
            BitConverter.GetBytes(0xFEEDFACFu).CopyTo(bytes, 0);
            BitConverter.GetBytes(0x0100000Cu).CopyTo(bytes, 4);
            BitConverter.GetBytes(fileType).CopyTo(bytes, 12);
            return bytes;
        }

        // A universal binary of one architecture wrapping the given thin payload.
        private static byte[] Fat(byte[] thin)
        {
            var header = new byte[4096];
            void Big(uint v, int at) { header[at] = (byte)(v >> 24); header[at + 1] = (byte)(v >> 16); header[at + 2] = (byte)(v >> 8); header[at + 3] = (byte)v; }
            Big(0xCAFEBABE, 0);
            Big(1, 4);
            Big(0x0100000C, 8);
            Big(0, 12);
            Big(4096, 16);
            Big((uint)thin.Length, 20);
            return header.Concat(thin).ToArray();
        }

        /// <summary>An xcframework with one slice per (identifier, file name, binary).</summary>
        private string Xcframework(string name, params (string Identifier, string LibraryPath, byte[] Binary)[] slices)
        {
            var xcfw = Path.Combine(_root, name + ".xcframework");
            var entries = new List<string>();
            foreach (var (identifier, libraryPath, binary) in slices)
            {
                var slice = Path.Combine(xcfw, identifier);
                if (libraryPath.EndsWith(".framework", StringComparison.Ordinal))
                {
                    var framework = Path.Combine(slice, libraryPath);
                    Directory.CreateDirectory(framework);
                    File.WriteAllBytes(Path.Combine(framework, Path.GetFileNameWithoutExtension(libraryPath)), binary);
                }
                else
                {
                    Directory.CreateDirectory(slice);
                    File.WriteAllBytes(Path.Combine(slice, libraryPath), binary);
                }
                var variant = identifier.EndsWith("-simulator", StringComparison.Ordinal)
                    ? "<key>SupportedPlatformVariant</key><string>simulator</string>"
                    : "";
                entries.Add($"""
                    <dict>
                        <key>LibraryIdentifier</key><string>{identifier}</string>
                        <key>LibraryPath</key><string>{libraryPath}</string>
                        <key>SupportedArchitectures</key><array><string>arm64</string></array>
                        <key>SupportedPlatform</key><string>ios</string>
                        {variant}
                    </dict>
                    """);
            }
            File.WriteAllText(Path.Combine(xcfw, "Info.plist"), $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <plist version="1.0">
                <dict>
                    <key>AvailableLibraries</key>
                    <array>
                    {string.Join("\n", entries)}
                    </array>
                    <key>CFBundlePackageType</key><string>XFWK</string>
                    <key>XCFrameworkFormatVersion</key><string>1.0</string>
                </dict>
                </plist>
                """);
            return xcfw;
        }

        [Fact]
        public void Classify_LibrarySlicesOfArchives_IsStatic()
        {
            var xcfw = Xcframework("Registry",
                ("ios-arm64", "libRegistry.a", ArMagic),
                ("ios-arm64_x86_64-simulator", "libRegistry.a", Fat(ArMagic.Concat(new byte[64]).ToArray())));
            Assert.Equal(DependencyInspection.Linkage.Static, DependencyInspection.Classify(xcfw));
        }

        [Fact]
        public void Classify_StaticFrameworkOrRelocatableObject_IsStatic()
        {
            Assert.Equal(DependencyInspection.Linkage.Static, DependencyInspection.Classify(
                Xcframework("StaticKit", ("ios-arm64", "StaticKit.framework", ArMagic))));
            Assert.Equal(DependencyInspection.Linkage.Static, DependencyInspection.Classify(
                Xcframework("ObjectKit", ("ios-arm64", "ObjectKit.framework", Fat(RelocatableObject)))));
        }

        [Fact]
        public void Classify_DynamicFrameworkOrDylib_IsDynamic()
        {
            Assert.Equal(DependencyInspection.Linkage.Dynamic, DependencyInspection.Classify(
                Xcframework("DynKit", ("ios-arm64", "DynKit.framework", Dylib),
                    ("ios-arm64-simulator", "DynKit.framework", Fat(Dylib)))));
            Assert.Equal(DependencyInspection.Linkage.Dynamic, DependencyInspection.Classify(
                Xcframework("DynLib", ("ios-arm64", "libDynLib.dylib", Dylib))));
        }

        [Fact]
        public void Classify_MixedMissingOrUnreadable_IsUnknown()
        {
            // A static device slice beside a dynamic simulator slice cannot be called either.
            Assert.Equal(DependencyInspection.Linkage.Unknown, DependencyInspection.Classify(
                Xcframework("Mixed", ("ios-arm64", "libMixed.a", ArMagic),
                    ("ios-arm64-simulator", "Mixed.framework", Dylib))));
            Assert.Equal(DependencyInspection.Linkage.Unknown,
                DependencyInspection.Classify(Path.Combine(_root, "Absent.xcframework")));
            var garbage = Xcframework("Garbage", ("ios-arm64", "libGarbage.a", new byte[] { 1, 2, 3 }));
            Assert.Equal(DependencyInspection.Linkage.Unknown, DependencyInspection.Classify(garbage));
            var noBinary = Xcframework("NoBinary", ("ios-arm64", "libNoBinary.a", ArMagic));
            File.Delete(Path.Combine(noBinary, "ios-arm64", "libNoBinary.a"));
            Assert.Equal(DependencyInspection.Linkage.Unknown, DependencyInspection.Classify(noBinary));
        }

        [Fact]
        public void ShippedNames_CoverTheXcframeworkItsSlicesAndItsBindingWrapper()
        {
            var library = Xcframework("MediaPipeCommon", ("ios-arm64", "libMediaPipeCommon_device.a", ArMagic));
            var names = DependencyInspection.ShippedNames(library);
            Assert.Contains("MediaPipeCommon.xcframework", names);
            Assert.Contains("libMediaPipeCommon_device.a", names);
            Assert.Contains("MediaPipeCommonSwiftBindings.xcframework", names);

            var framework = Xcframework("Outer", ("ios-arm64", "Inner.framework", ArMagic));
            var frameworkNames = DependencyInspection.ShippedNames(framework);
            Assert.Contains("Inner.framework", frameworkNames);
            Assert.Contains("InnerSwiftBindings.xcframework", frameworkNames);
        }

        [Fact]
        public void FindCarriers_NamesNativeReferencesAndResourcePackages_IncludingTheDependencyItself()
        {
            var dependency = Xcframework("Registry", ("ios-arm64", "libRegistry.a", ArMagic));
            var copy = Path.Combine(_root, "elsewhere", "Registry.xcframework");
            Directory.CreateDirectory(copy);

            // A classic binding assembly whose sidecar zip holds the same archive.
            var assemblies = Path.Combine(_root, "lib");
            Directory.CreateDirectory(assemblies);
            var zipped = Path.Combine(assemblies, "Registry.Binding.dll");
            File.WriteAllBytes(zipped, Array.Empty<byte>());
            using (var zip = ZipFile.Open(Path.Combine(assemblies, "Registry.Binding.resources.zip"), ZipArchiveMode.Create))
            {
                zip.CreateEntry("manifest");
                zip.CreateEntry("Registry.xcframework/Info.plist");
                zip.CreateEntry("Registry.xcframework/ios-arm64/libRegistry.a");
            }
            // The directory form of the sidecar, carrying the bare archive.
            var unzipped = Path.Combine(assemblies, "Other.Binding.dll");
            File.WriteAllBytes(unzipped, Array.Empty<byte>());
            Directory.CreateDirectory(Path.Combine(assemblies, "Other.Binding.resources"));
            File.WriteAllBytes(Path.Combine(assemblies, "Other.Binding.resources", "libRegistry.a"), ArMagic);
            // An unrelated assembly with no sidecar, and an unrelated native reference.
            var plain = Path.Combine(assemblies, "Plain.dll");
            File.WriteAllBytes(plain, Array.Empty<byte>());
            var unrelated = Path.Combine(_root, "Unrelated.xcframework");

            var found = DependencyInspection.FindCarriers(
                new[] { dependency },
                new[] { dependency + "/", copy, zipped, unzipped, plain, unrelated }).ToList();

            // A reference to the dependency's own path links it into the app a second time too; the SDK
            // leaves its own reference out of the carriers it passes.
            Assert.Equal(4, found.Count);
            Assert.Contains((dependency, dependency + "/", "Registry.xcframework"), found);
            Assert.Contains((dependency, copy, "Registry.xcframework"), found);
            Assert.Contains((dependency, zipped, "Registry.xcframework"), found);
            Assert.Contains((dependency, unzipped, "libRegistry.a"), found);
        }

        [Fact]
        public void ReadProjectPackageIds_UsesTheLibraryKeyIdAndResolvesPathsAgainstTheProject()
        {
            var projectDir = Path.Combine(_root, "Decision");
            Directory.CreateDirectory(Path.Combine(projectDir, "obj"));
            var assets = Path.Combine(projectDir, "obj", "project.assets.json");
            File.WriteAllText(assets, $$"""
                {
                  "version": 3,
                  "libraries": {
                    "MediaPipeTasksCommon.iOS/1.2.3": {
                      "type": "project",
                      "path": "../Common/MediaPipeTasksCommon.csproj",
                      "msbuildProject": "../Common/MediaPipeTasksCommon.csproj"
                    },
                    "Newtonsoft.Json/13.0.3": { "type": "package", "path": "newtonsoft.json/13.0.3" }
                  },
                  "project": {
                    "restore": { "projectPath": "{{Path.Combine(projectDir, "Decision.csproj").Replace("\\", "\\\\")}}" }
                  }
                }
                """);

            var projects = DependencyInspection.ReadProjectPackageIds(assets);

            var (project, packageId) = Assert.Single(projects);
            Assert.Equal(Path.GetFullPath(Path.Combine(_root, "Common", "MediaPipeTasksCommon.csproj")), project);
            Assert.Equal("MediaPipeTasksCommon.iOS", packageId);
            Assert.Empty(DependencyInspection.ReadProjectPackageIds(Path.Combine(_root, "missing.json")));
            File.WriteAllText(assets, "{ not json");
            Assert.Empty(DependencyInspection.ReadProjectPackageIds(assets));
        }

        [Fact]
        public void InspectDependencies_Cli_StdoutIsOnlyTheFrozenGrammar()
        {
            var staticDep = Xcframework("Registry", ("ios-arm64", "libRegistry.a", ArMagic));
            var dynamicDep = Xcframework("DynKit", ("ios-arm64", "DynKit.framework", Dylib));
            var carrier = Path.Combine(_root, "nuget", "Registry.xcframework");
            Directory.CreateDirectory(carrier);

            var list = Path.Combine(_root, "carriers.txt");
            File.WriteAllLines(list, new[] { carrier, "" });

            using var capture = ConsoleCapture.Begin();
            var exitCode = BindingsGenerator.Main(new[]
            {
                "--inspect-dependencies",
                "--framework-dependency", staticDep,
                "--framework-dependency", dynamicDep,
                "--native-carrier-list", list,
                "--assets-file", Path.Combine(_root, "absent.json"),
            });

            Assert.Equal(0, exitCode);
            var lines = capture.Out.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToArray();
            Assert.Equal(new[]
            {
                $"LINKAGE|{staticDep}|static",
                $"LINKAGE|{dynamicDep}|dynamic",
                $"CARRIER|{staticDep}|{carrier}|Registry.xcframework",
            }, lines);
        }
    }
}
