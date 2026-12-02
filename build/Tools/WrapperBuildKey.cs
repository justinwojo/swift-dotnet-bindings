// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// The identity of a wrapper compile: everything that decides the library it links. Two compiles
/// with the same key read byte-identical sources from the same paths, with the same arguments,
/// against the same framework trees and toolchain, so either one's library stands for the other.
/// Every field is length-prefixed, so no two different input sets can spell the same byte stream.
/// </summary>
public static class WrapperBuildKey
{
    /// <param name="swiftSources">Each Swift source, by file name, with its text, in compile order.</param>
    /// <param name="assemblySources">Each native thunk assembly source, by file name, with its bytes, in link order.</param>
    /// <param name="compileArguments">The compile's full argument string; it names every input and output path.</param>
    /// <param name="searchTreeHashes">A content hash of each framework tree the compile searches.</param>
    /// <param name="toolchain">The compiler that runs (its path and the selected developer directory).</param>
    public static string Compute(
        IReadOnlyList<(string Name, string Content)> swiftSources,
        IReadOnlyList<(string Name, byte[] Content)> assemblySources,
        string compileArguments,
        IReadOnlyList<string> searchTreeHashes,
        string toolchain)
    {
        ArgumentNullException.ThrowIfNull(swiftSources);
        ArgumentNullException.ThrowIfNull(assemblySources);
        ArgumentNullException.ThrowIfNull(compileArguments);
        ArgumentNullException.ThrowIfNull(searchTreeHashes);
        ArgumentNullException.ThrowIfNull(toolchain);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Field(ReadOnlySpan<byte> bytes)
        {
            Span<byte> length = stackalloc byte[8];
            BitConverter.TryWriteBytes(length, (long)bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        void Text(string text) => Field(Encoding.UTF8.GetBytes(text));
        void Section(string name, int count)
        {
            Text(name);
            Text(count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        Section("swift", swiftSources.Count);
        foreach (var (name, content) in swiftSources)
        {
            Text(name);
            Text(content);
        }
        Section("assembly", assemblySources.Count);
        foreach (var (name, content) in assemblySources)
        {
            Text(name);
            Field(content);
        }
        Section("arguments", 1);
        Text(compileArguments);
        Section("search", searchTreeHashes.Count);
        foreach (var tree in searchTreeHashes)
            Text(tree);
        Section("toolchain", 1);
        Text(toolchain);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
