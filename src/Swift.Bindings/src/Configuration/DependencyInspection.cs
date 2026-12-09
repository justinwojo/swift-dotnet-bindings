// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace BindingsGeneration
{
    /// <summary>
    /// The facts the SDK needs about a binding's dependency xcframeworks to decide who carries their code,
    /// read by the <c>--inspect-dependencies</c> verb.
    /// <para/>
    /// A <b>static</b> dependency (a library-type xcframework of <c>.a</c> archives, or a framework whose
    /// binary is an archive) is linked into the binding's wrapper: the wrapper carries the code it uses (all
    /// of it with ForceLoad), and the app needs nothing else for it. A <b>dynamic</b> dependency is an image
    /// of its own that the wrapper loads at runtime, so something other than this binding must ship it into
    /// the app. Anything else (slices of both kinds, an unreadable or missing xcframework) is
    /// <b>unknown</b>, which the SDK treats like dynamic.
    /// <para/>
    /// The verb writes one record per line, in a frozen grammar the SDK parses
    /// (<c>_InspectSwiftFrameworkDependencies</c> and <c>_WarnSwiftStaticDependencyShippedTwice</c>):
    /// <list type="bullet">
    /// <item><c>LINKAGE|&lt;dependency as given&gt;|static|dynamic|unknown</c> for each dependency.</item>
    /// <item><c>CARRIER|&lt;dependency as given&gt;|&lt;carrier as given&gt;|&lt;name it ships&gt;</c> for each
    /// static dependency that another carrier also ships into the app: a native reference of the same
    /// xcframework, framework or archive, the SwiftBindings wrapper of a binding of it, or a referenced
    /// assembly whose binding resource package (<c>.resources.zip</c> or <c>.resources/</c>) holds it.</item>
    /// <item><c>PROJECT|&lt;absolute project path&gt;|&lt;package id&gt;</c> for each project the restore
    /// assets file lists, the id NuGet pack gives that project reference.</item>
    /// </list>
    /// </summary>
    internal static class DependencyInspection
    {
        internal enum Linkage { Static, Dynamic, Unknown }

        /// <summary>
        /// Whether every slice the xcframework's Info.plist declares ships a static archive (static), a
        /// dynamic library (dynamic), or neither consistently (unknown).
        /// </summary>
        internal static Linkage Classify(string xcframeworkPath)
        {
            var slices = ReadSlices(xcframeworkPath);
            if (slices == null || slices.Count == 0)
                return Linkage.Unknown;
            var kinds = new HashSet<Linkage>();
            foreach (var slice in slices)
            {
                var binary = SliceBinary(xcframeworkPath, slice);
                if (binary == null || !File.Exists(binary))
                    return Linkage.Unknown;
                kinds.Add(DependencyLinkInputs.IsStaticArchive(binary)
                    ? Linkage.Static
                    : MachOFileType(binary) switch
                    {
                        MachObject => Linkage.Static,
                        MachDylib => Linkage.Dynamic,
                        _ => Linkage.Unknown,
                    });
            }
            return kinds.Count == 1 ? kinds.Single() : Linkage.Unknown;
        }

        /// <summary>
        /// The names under which <paramref name="xcframeworkPath"/>'s code can reach an app: the xcframework
        /// itself, each slice's framework or library file, and the wrapper a SwiftBindings binding of it
        /// would ship (<c>{Name}SwiftBindings.xcframework</c>, which carries a static source in full).
        /// </summary>
        internal static IReadOnlySet<string> ShippedNames(string xcframeworkPath)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var xcframeworkName = Path.GetFileName(Path.TrimEndingDirectorySeparator(xcframeworkPath));
            names.Add(xcframeworkName);
            var moduleNames = new HashSet<string>(StringComparer.Ordinal)
            {
                Path.GetFileNameWithoutExtension(xcframeworkName),
            };
            foreach (var slice in ReadSlices(xcframeworkPath) ?? new List<XCFrameworkSlice>())
            {
                if (string.IsNullOrEmpty(slice.LibraryPath))
                    continue;
                names.Add(Path.GetFileName(slice.LibraryPath));
                if (slice.LibraryPath.EndsWith(".framework", StringComparison.Ordinal))
                    moduleNames.Add(Path.GetFileNameWithoutExtension(slice.LibraryPath));
            }
            foreach (var module in moduleNames)
                names.Add(module + "SwiftBindings.xcframework");
            return names;
        }

        /// <summary>
        /// The names a carrier ships into an app. A native reference (an <c>.xcframework</c>,
        /// <c>.framework</c>, <c>.a</c> or <c>.dylib</c> path) ships itself. A referenced assembly ships what
        /// its binding resource package next to it holds: the top-level entries of <c>{name}.resources.zip</c>
        /// and of a <c>{name}.resources/</c> directory, the two forms the .NET Apple workloads write.
        /// </summary>
        internal static IReadOnlyList<string> CarriedNames(string carrierPath)
        {
            var trimmed = Path.TrimEndingDirectorySeparator(carrierPath);
            var extension = Path.GetExtension(trimmed);
            if (!extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                && !extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                return new[] { Path.GetFileName(trimmed) };

            var names = new List<string>();
            var stem = Path.Combine(Path.GetDirectoryName(trimmed) ?? ".", Path.GetFileNameWithoutExtension(trimmed));
            var zip = stem + ".resources.zip";
            if (File.Exists(zip))
            {
                try
                {
                    using var archive = ZipFile.OpenRead(zip);
                    foreach (var entry in archive.Entries)
                    {
                        var top = entry.FullName.Replace('\\', '/').Split('/', 2)[0];
                        if (top.Length > 0 && !names.Contains(top, StringComparer.OrdinalIgnoreCase))
                            names.Add(top);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
            }
            var directory = stem + ".resources";
            if (Directory.Exists(directory))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    var name = Path.GetFileName(entry);
                    if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
                        names.Add(name);
                }
            }
            return names;
        }

        /// <summary>
        /// Each (static dependency, carrier, shipped name) where the carrier ships a name the dependency's code
        /// reaches an app under. A carrier at the dependency's own path is a second carrier too (an author's
        /// NativeReference to it links it into the app again); the SDK leaves out the reference it adds itself.
        /// </summary>
        internal static IEnumerable<(string Dependency, string Carrier, string Name)> FindCarriers(
            IReadOnlyList<string> staticDependencies, IReadOnlyList<string> carriers)
        {
            var carried = carriers
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => (Carrier: c, Names: CarriedNames(c)))
                .ToList();
            foreach (var dependency in staticDependencies.Where(d => !string.IsNullOrWhiteSpace(d)))
            {
                var shipped = ShippedNames(dependency);
                foreach (var (carrier, names) in carried)
                {
                    var match = names.FirstOrDefault(shipped.Contains);
                    if (match != null)
                        yield return (dependency, carrier, match);
                }
            }
        }

        /// <summary>
        /// The (absolute project path, package id) of every project the restore assets file lists, as NuGet
        /// pack names a project reference: the library key's id half. Paths in the file are relative to the
        /// restored project's directory. Empty when the file is missing or unreadable.
        /// </summary>
        internal static IReadOnlyList<(string Project, string PackageId)> ReadProjectPackageIds(string? assetsFile)
        {
            var result = new List<(string, string)>();
            if (string.IsNullOrEmpty(assetsFile) || !File.Exists(assetsFile))
                return result;
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(assetsFile));
                var root = json.RootElement;
                string? projectDir = null;
                if (root.TryGetProperty("project", out var project)
                    && project.TryGetProperty("restore", out var restore)
                    && restore.TryGetProperty("projectPath", out var projectPath)
                    && projectPath.GetString() is { Length: > 0 } path)
                    projectDir = Path.GetDirectoryName(path);
                if (projectDir == null || !root.TryGetProperty("libraries", out var libraries))
                    return result;
                foreach (var library in libraries.EnumerateObject())
                {
                    if (!library.Value.TryGetProperty("type", out var type) || type.GetString() != "project")
                        continue;
                    var slash = library.Name.IndexOf('/');
                    var id = slash > 0 ? library.Name[..slash] : library.Name;
                    var relative = library.Value.TryGetProperty("msbuildProject", out var msbuildProject)
                        ? msbuildProject.GetString()
                        : library.Value.TryGetProperty("path", out var libraryPath) ? libraryPath.GetString() : null;
                    if (string.IsNullOrEmpty(relative) || id.Length == 0)
                        continue;
                    result.Add((Path.GetFullPath(Path.Combine(projectDir, relative.Replace('\\', '/'))), id));
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { }
            return result;
        }

        /// <summary>
        /// Reads a carrier list (one path per line, blank lines ignored). A missing or unreadable file
        /// yields no carriers: the check is a warning and never fails a build.
        /// </summary>
        internal static IReadOnlyList<string> ReadCarrierList(string? path)
        {
            if (string.IsNullOrEmpty(path))
                return Array.Empty<string>();
            try
            {
                return File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Array.Empty<string>();
            }
        }

        /// <summary>Writes every record of the verb's frozen grammar for the given inputs.</summary>
        internal static void Run(
            IReadOnlyList<string>? dependencies, IReadOnlyList<string>? carriers, string? assetsFile, TextWriter output)
        {
            var staticDependencies = new List<string>();
            foreach (var dependency in dependencies ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(dependency))
                    continue;
                var linkage = Classify(dependency);
                if (linkage == Linkage.Static)
                    staticDependencies.Add(dependency);
                output.WriteLine($"LINKAGE|{dependency}|{linkage.ToString().ToLowerInvariant()}");
            }
            if (carriers is { Count: > 0 })
            {
                foreach (var (dependency, carrier, name) in FindCarriers(staticDependencies, carriers))
                    output.WriteLine($"CARRIER|{dependency}|{carrier}|{name}");
            }
            foreach (var (project, packageId) in ReadProjectPackageIds(assetsFile))
                output.WriteLine($"PROJECT|{project}|{packageId}");
        }

        private static List<XCFrameworkSlice>? ReadSlices(string xcframeworkPath)
        {
            var plist = Path.Combine(xcframeworkPath, "Info.plist");
            if (!File.Exists(plist))
                return null;
            try { return XCFrameworkResolver.ParseInfoPlist(plist, null, NullLogger.Instance); }
            catch (Exception) { return null; }
        }

        // A slice's linkable binary: a library slice's file, or a framework slice's executable (Info.plist
        // BinaryPath when present, else the framework's own name inside it).
        private static string? SliceBinary(string xcframeworkPath, XCFrameworkSlice slice)
        {
            if (string.IsNullOrEmpty(slice.LibraryPath))
                return null;
            var sliceDir = Path.Combine(xcframeworkPath, slice.LibraryIdentifier);
            if (!slice.LibraryPath.EndsWith(".framework", StringComparison.Ordinal))
                return Path.Combine(sliceDir, slice.LibraryPath);
            if (!string.IsNullOrEmpty(slice.BinaryPath))
                return Path.Combine(sliceDir, slice.BinaryPath);
            return Path.Combine(sliceDir, slice.LibraryPath, Path.GetFileNameWithoutExtension(slice.LibraryPath));
        }

        private const uint MachObject = 0x1;
        private const uint MachDylib = 0x6;

        // The Mach-O file type (MH_OBJECT, MH_DYLIB, ...) of a thin binary, or of the first architecture of
        // a universal one; 0 when the file is not Mach-O. A relocatable object linked into the wrapper is
        // static like an archive; only a dylib is an image of its own.
        internal static uint MachOFileType(string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                Span<byte> header = stackalloc byte[16];
                if (stream.Read(header) < 16)
                    return 0;
                var magic = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header);
                if (magic is 0xFEEDFACF or 0xFEEDFACE)
                    return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(12, 4));
                var bigMagic = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header);
                if (bigMagic is not (0xCAFEBABE or 0xCAFEBABF))
                    return 0;
                var fat64 = bigMagic == 0xCAFEBABF;
                stream.Position = 8;
                Span<byte> arch = stackalloc byte[32];
                if (stream.Read(arch[..(fat64 ? 32 : 20)]) < (fat64 ? 32 : 20))
                    return 0;
                var offset = fat64
                    ? (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(arch.Slice(8, 8))
                    : System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(arch.Slice(8, 4));
                if (offset <= 0 || offset + 16 > stream.Length)
                    return 0;
                stream.Position = offset;
                if (stream.Read(header) < 16)
                    return 0;
                magic = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header);
                return magic is 0xFEEDFACF or 0xFEEDFACE
                    ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(12, 4))
                    : 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return 0;
            }
        }

    }
}
