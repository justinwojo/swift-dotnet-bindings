// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace BindingsGeneration.Diagnostics;

/// <summary>
/// Joins compiler locations to captured compile inputs. Only producer-registered paths are aliases;
/// sharing a basename never establishes identity. Conflicting aliases resolve to nothing.
/// </summary>
/// <remarks>
/// An absolute path is compared by its physical spelling: the deepest existing ancestor is resolved
/// through realpath(3). A compiler can report a file under a different spelling of the directory it
/// was handed: MSBuild reports C# diagnostics under the resolved path, so an output directory reached
/// through a symlinked parent (macOS's <c>/var/folders</c> temp directory is
/// <c>/private/var/folders</c>) would otherwise never match the published input, and every C#
/// diagnostic there would be unattributable.
/// </remarks>
public sealed partial class CompileInputIdentity
{
    private readonly Dictionary<string, string?> _files = new(StringComparer.Ordinal);
    private readonly string _workingDirectory = Directory.GetCurrentDirectory();

    public CompileInputIdentity(IReadOnlyDictionary<string, IReadOnlyList<string>> pathsByFile)
    {
        ArgumentNullException.ThrowIfNull(pathsByFile);
        foreach (var (file, paths) in pathsByFile)
        {
            foreach (var path in paths)
            {
                var normalized = Normalize(path);
                if (normalized == null)
                    continue;
                if (_files.TryGetValue(normalized, out var existing) && existing != file)
                    _files[normalized] = null;
                else
                    _files[normalized] = file;
            }
        }
    }

    /// <summary>
    /// Registers published inputs, their absolute locations, and explicit project-relative spellings.
    /// A supplied directory is the producer's actual output location, including when it is relative
    /// to the current working directory. Without a directory, names remain literal input aliases.
    /// </summary>
    public static CompileInputIdentity ForFiles(IEnumerable<string> files, string? directory = null)
    {
        var publishedDirectory = directory == null ? null : Path.GetFullPath(directory);
        return new(files.ToDictionary(file => file,
            file => (IReadOnlyList<string>)(directory == null
                ? new[] { file }
                : new[] { file, Path.Combine(directory, file), Path.Combine(publishedDirectory!, file) }),
            StringComparer.Ordinal));
    }

    public bool TryResolve(string? path, out string file)
    {
        file = null!;
        var normalized = Normalize(path);
        if (normalized == null || !_files.TryGetValue(normalized, out var found) || found == null)
            return false;
        file = found;
        return true;
    }

    private string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile)
            path = uri.LocalPath;
        try
        {
            // A project-relative spelling is an explicit alias, not an absolute path in the
            // generator's working directory. Keep those identity domains separate.
            return Path.IsPathRooted(path)
                ? PhysicalSpelling(Path.GetFullPath(path))
                : "relative:" + Path.GetRelativePath(_workingDirectory, Path.GetFullPath(path, _workingDirectory));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// <paramref name="fullPath"/> with its deepest existing ancestor resolved through realpath(3) and
    /// the rest appended as written. A path with no existing ancestor but the root keeps its spelling.
    /// </summary>
    private static string PhysicalSpelling(string fullPath)
    {
        var existing = fullPath;
        var suffix = new List<string>();
        while (!Directory.Exists(existing) && !File.Exists(existing))
        {
            var parent = Path.GetDirectoryName(existing);
            if (parent == null)
                return fullPath;
            suffix.Add(Path.GetFileName(existing));
            existing = parent;
        }
        var resolved = realpath(existing, IntPtr.Zero);
        if (resolved == IntPtr.Zero)
            return fullPath;
        string physical;
        try { physical = Marshal.PtrToStringUTF8(resolved)!; }
        finally { free(resolved); }
        suffix.Reverse();
        return suffix.Count == 0 ? physical : Path.Combine(physical, Path.Combine(suffix.ToArray()));
    }

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr realpath(string path, IntPtr resolvedPath);

    [LibraryImport("libc")]
    private static partial void free(IntPtr pointer);
}
