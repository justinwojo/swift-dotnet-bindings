// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// What a BindingTests fixture build recorded about itself, written into its build directory once
/// every artifact is in place: the key of its inputs and every entry it produced, with each file's
/// content hash. A later build with the same key reuses the directory instead of compiling the
/// fixture again, but only when every recorded entry is still there with the recorded content.
/// </summary>
/// <remarks>
/// <para>The key is the caller's: it has to cover everything that decides the fixture's bytes (the
/// sources, the build recipe, the toolchain and SDKs, the platform, the slices and the defines). A
/// missing input makes reuse wrong, so the caller hashes generously.</para>
/// <para>Reuse restores the directory to exactly what the recorded build left: entries other steps
/// added later (a device runtime slice staged into it, say) are removed, as the wipe that starts a
/// fresh build would remove them. Anything short of a complete match — no stamp, another key, an
/// entry missing, changed or of another kind — is a miss, and the caller wipes and rebuilds.</para>
/// </remarks>
public sealed class FixtureBuildStamp
{
    public const string FileName = ".fixture-build-stamp.json";
    const int FormatVersion = 1;

    public string Key { get; }

    /// <summary>Relative path (forward slashes) to "d" for a directory or "f:&lt;sha256&gt;" for a file.</summary>
    public IReadOnlyDictionary<string, string> Entries { get; }

    FixtureBuildStamp(string key, IReadOnlyDictionary<string, string> entries)
    {
        Key = key;
        Entries = entries;
    }

    /// <summary>Records the directory as the build for <paramref name="key"/> left it.</summary>
    public static FixtureBuildStamp Record(string root, string key)
    {
        var stamp = new FixtureBuildStamp(key, Snapshot(root, hashFiles: true));
        var entries = new JsonObject();
        foreach (var (path, value) in stamp.Entries)
            entries[path] = value;
        File.WriteAllText(Path.Combine(root, FileName), new JsonObject
        {
            ["format"] = FormatVersion,
            ["key"] = key,
            ["entries"] = entries,
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return stamp;
    }

    /// <summary>The recorded stamp, or null when there is none or it cannot be read.</summary>
    public static FixtureBuildStamp? Load(string root)
    {
        var path = Path.Combine(root, FileName);
        if (!File.Exists(path))
            return null;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject json ||
                json["format"] is not JsonValue format || !format.TryGetValue<int>(out var version) || version != FormatVersion ||
                json["key"] is not JsonValue keyValue || !keyValue.TryGetValue<string>(out var key) ||
                json["entries"] is not JsonObject entries)
                return null;
            var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (entryPath, entryValue) in entries)
            {
                if (entryValue is not JsonValue v || !v.TryGetValue<string>(out var text))
                    return null;
                map[entryPath] = text;
            }
            return map.Count == 0 ? null : new FixtureBuildStamp(key, map);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException
                                       or IOException or UnauthorizedAccessException)
        {
            // Malformed (a duplicate property throws ArgumentException on access) or unreadable.
            return null;
        }
    }

    /// <summary>
    /// Why the directory cannot be reused for <paramref name="key"/>, or null when it can: when null,
    /// every entry outside the record has been removed and the directory is exactly what the
    /// recorded build left.
    /// </summary>
    public static string? TryReuse(string root, string key)
    {
        try
        {
            return TryReuseCore(root, key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An entry that cannot be read or removed is a miss: the caller wipes and rebuilds.
            return $"the previous build could not be checked ({ex.Message})";
        }
    }

    static string? TryReuseCore(string root, string key)
    {
        if (!Directory.Exists(root))
            return "there is no previous build";
        var recorded = Load(root);
        if (recorded == null)
            return "the previous build left no readable stamp";
        if (!string.Equals(recorded.Key, key, StringComparison.Ordinal))
            return "its inputs changed";

        var current = Snapshot(root, hashFiles: false);
        foreach (var (path, value) in recorded.Entries)
        {
            if (!current.TryGetValue(path, out var kind))
                return $"{path} is missing";
            if (value == "d" ? kind != "d" : kind != "f")
                return $"{path} changed kind";
            if (value != "d" && value != "f:" + HashFile(Path.Combine(root, path)))
                return $"{path} changed";
        }

        // Remove what later steps added, deepest first, so the directory matches a fresh build.
        foreach (var path in current.Keys.Where(p => !recorded.Entries.ContainsKey(p))
                     .OrderByDescending(p => p.Length).ThenBy(p => p, StringComparer.Ordinal))
        {
            var full = Path.Combine(root, path);
            if (current[path] == "d")
            {
                if (Directory.Exists(full))
                    Directory.Delete(full, recursive: true);
            }
            else if (File.Exists(full) || IsLink(full))
            {
                File.Delete(full);
            }
        }
        return null;
    }

    /// <summary>
    /// Every entry under <paramref name="root"/> except the stamp: "d" for a directory, "l" for a
    /// symbolic link (recorded builds never contain one, so a link always fails reuse), otherwise
    /// "f" or, when hashing, "f:&lt;sha256&gt;". Links are not followed.
    /// </summary>
    static SortedDictionary<string, string> Snapshot(string root, bool hashFiles)
    {
        var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                var relative = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (relative == FileName)
                    continue;
                if (entry.LinkTarget != null)
                    entries[relative] = "l";
                else if (entry is DirectoryInfo)
                {
                    entries[relative] = "d";
                    pending.Push(entry.FullName);
                }
                else
                    entries[relative] = hashFiles ? "f:" + HashFile(entry.FullName) : "f";
            }
        }
        return entries;
    }

    static bool IsLink(string path) => new FileInfo(path).LinkTarget != null;

    static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
