// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace BindingsGeneration
{
    /// <summary>
    /// Where the wrapper compile step writes its objects, and the objects of every compile this process
    /// has already run, keyed by everything the compile reads, so a compile of byte-identical inputs
    /// links the objects it already has instead of compiling the wrapper again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The generator compiles one slice's wrapper more than once in a process: the verify-recover loop
    /// compiles the settled source, and the post-loop compile builds the shipped slice from that same
    /// source. Compiling the wrapper is the costly half of building it, and the swiftc frontend is
    /// deterministic, so the second compile can reuse the first one's objects: the link that follows
    /// still runs, with whatever link options that compile asked for.
    /// </para>
    /// <para>
    /// The key is the compile command (every frontend option and source path) plus the bytes of what the
    /// frontend reads from disk that can change while the process runs: every source file, and every
    /// file under each framework search path outside the SDK (the precompiled shadow frameworks, the
    /// bound framework's slice, the dependencies' slices), symbolic links followed and their targets
    /// recorded. The SDK and toolchain are fixed for the life of the process. The key is taken again
    /// once the compile succeeds, and the objects are remembered only when it has not moved, so a
    /// compile that read inputs changing under it is never served later. A key that cannot be computed
    /// (an input that cannot be read, a link cycle too deep to walk) is no key: that compile runs and is
    /// not remembered. An entry whose objects are no longer all on disk is a miss.
    /// </para>
    /// <para>
    /// Objects live under one directory per process in the system temporary directory, removed when the
    /// process exits; a compile that fails discards its own directory at once.
    /// </para>
    /// </remarks>
    internal static partial class SwiftWrapperObjectCache
    {
        private static readonly ConcurrentDictionary<string, string[]> s_objects = new(StringComparer.Ordinal);
        private static readonly Lazy<string> s_root = new(CreateRoot, LazyThreadSafetyMode.ExecutionAndPublication);

        private static string CreateRoot()
        {
            var root = Path.Combine(Path.GetTempPath(), $"swift-bindings-wrapper-objects-{Environment.ProcessId}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { Directory.Delete(root, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best-effort */ }
            };
            return root;
        }

        /// <summary>A new, empty directory for one compile's objects.</summary>
        internal static string NewObjectDirectory()
        {
            var directory = Path.Combine(s_root.Value, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            return directory;
        }

        /// <summary>Removes a compile's object directory (a compile that failed).</summary>
        internal static void Discard(string objectDirectory)
        {
            try { Directory.Delete(objectDirectory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best-effort */ }
        }

        /// <summary>
        /// The object each source compiles to, in source order, inside <paramref name="objectDirectory"/>:
        /// the source's file name with <c>.o</c>, numbered only where two sources share a name.
        /// </summary>
        internal static string[] ObjectPaths(IReadOnlyList<string> swiftFiles, string objectDirectory)
        {
            // Compared ignoring case: the object directory may be on a case-insensitive volume.
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var objects = new string[swiftFiles.Count];
            for (var i = 0; i < swiftFiles.Count; i++)
            {
                var stem = Path.GetFileNameWithoutExtension(swiftFiles[i]);
                var name = stem + ".o";
                for (var n = 1; !used.Add(name); n++)
                    name = $"{stem}-{n}.o";
                objects[i] = Path.Combine(objectDirectory, name);
            }
            return objects;
        }

        /// <summary>
        /// Writes the swiftc output file map that sends each source's object to its path in
        /// <paramref name="objects"/>, and returns the map's path.
        /// </summary>
        internal static string WriteOutputFileMap(IReadOnlyList<string> swiftFiles, IReadOnlyList<string> objects, string objectDirectory)
        {
            var path = Path.Combine(objectDirectory, "output-file-map.json");
            using var stream = File.Create(path);
            using var writer = new System.Text.Json.Utf8JsonWriter(stream);
            writer.WriteStartObject();
            for (var i = 0; i < swiftFiles.Count; i++)
            {
                writer.WriteStartObject(swiftFiles[i]);
                writer.WriteString("object", objects[i]);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            return path;
        }

        /// <summary>
        /// The key of a compile: <paramref name="command"/> plus the bytes it reads from disk (see the
        /// type's remarks), or null when an input cannot be read.
        /// </summary>
        internal static string? Key(
            string command,
            IEnumerable<string> swiftFiles,
            IEnumerable<string?> inputDirectories)
        {
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                void Add(string text)
                {
                    hash.AppendData(Encoding.UTF8.GetBytes(text));
                    hash.AppendData(new byte[] { 0 });
                }
                void AddContent(string path)
                {
                    using var stream = File.OpenRead(path);
                    hash.AppendData(SHA256.HashData(stream));
                }

                Add(command);
                foreach (var file in swiftFiles)
                {
                    Add("source:" + file);
                    AddContent(file);
                }
                foreach (var directory in inputDirectories.OfType<string>().Where(d => d.Length > 0).Distinct(StringComparer.Ordinal))
                {
                    Add("directory:" + directory);
                    if (!Directory.Exists(directory))
                        continue;
                    // The real directories this walk has entered through a link, the search path itself
                    // among them, so a link back up the tree ends there.
                    var entered = new HashSet<string>(StringComparer.Ordinal) { RealPath(directory) };
                    AddTree(directory, "", 0);

                    // Each entry by its path under the search path; a link also by its target and the
                    // real path it reaches, then followed: a file's bytes, a directory's entries. A
                    // directory link is entered once per real directory, and a walk deeper than any real
                    // framework layout has no key.
                    void AddTree(string current, string relative, int depth)
                    {
                        if (depth > MaxWalkDepth)
                            throw new IOException($"'{current}' is nested too deep to key the compile on it.");
                        foreach (var entry in Directory.EnumerateFileSystemEntries(current).Order(StringComparer.Ordinal))
                        {
                            var path = relative.Length == 0 ? Path.GetFileName(entry) : relative + "/" + Path.GetFileName(entry);
                            var info = new FileInfo(entry);
                            if (info.LinkTarget is { } target)
                            {
                                var real = Directory.Exists(entry) || File.Exists(entry) ? RealPath(entry) : "";
                                Add($"link:{path}|{target}|{real}");
                                if (Directory.Exists(entry))
                                {
                                    if (entered.Add(real))
                                        AddTree(entry, path, depth + 1);
                                    continue;
                                }
                            }
                            if (Directory.Exists(entry))
                            {
                                Add("dir:" + path);
                                AddTree(entry, path, depth + 1);
                            }
                            else if (File.Exists(entry))
                            {
                                Add("file:" + path);
                                AddContent(entry);
                            }
                            else
                            {
                                Add("dangling:" + path);
                            }
                        }
                    }
                }
                return Convert.ToHexString(hash.GetHashAndReset());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private const int MaxWalkDepth = 32;

        // realpath(3): every component's link resolved against the file system, `..` included, which a
        // lexical normalization of a link's target would resolve against the link's own path instead.
        private static string RealPath(string path)
        {
            var resolved = realpath(path, IntPtr.Zero);
            if (resolved == IntPtr.Zero)
                throw new IOException($"Could not resolve '{path}' (errno {Marshal.GetLastPInvokeError()}).");
            try { return Marshal.PtrToStringUTF8(resolved)!; }
            finally { free(resolved); }
        }

        [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        private static partial IntPtr realpath(string path, IntPtr resolvedPath);

        [LibraryImport("libc")]
        private static partial void free(IntPtr pointer);

        /// <summary>The objects of an earlier compile with this key, when every one is still on disk.</summary>
        internal static bool TryGet(string key, out string[] objects)
        {
            if (s_objects.TryGetValue(key, out var found) && found.All(File.Exists))
            {
                objects = found;
                return true;
            }
            objects = Array.Empty<string>();
            return false;
        }

        /// <summary>
        /// Remembers the objects a successful compile with this key wrote. Remembers nothing unless the
        /// compile wrote every one of them.
        /// </summary>
        internal static void Store(string key, string[] objects)
        {
            if (objects.Length > 0 && objects.All(File.Exists))
                s_objects[key] = objects;
        }
    }
}
