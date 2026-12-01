// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.IO;
using Xunit;

namespace BindingsGeneration.Tests
{
    /// <summary>
    /// Ranking behaviour of the probe's ref-pack version parse. The probe picks the newest installed
    /// pack with a strict "greater-than" walk, so the parsed version must order packs the way SemVer
    /// does: a stable pack outranks a prerelease of the same numeric core, and a higher numeric core
    /// outranks any lower core regardless of prerelease status. This is a probe-only heuristic (not the
    /// publication gate), but a mis-order silently binds the wrong reference assemblies and interop
    /// generator, so the ordering is pinned here.
    /// </summary>
    public class CSharpProbeReferenceSetVersionTests
    {
        // Reproduces the on-disk shape the parser climbs: {pack}/{version}/ref/{tfm}/System.Runtime.dll.
        private static Version Parse(string versionSegment)
        {
            var path = Path.Combine(
                Path.GetTempPath(), "packs", "Microsoft.NETCore.App.Ref",
                versionSegment, "ref", "net10.0", "System.Runtime.dll");
            return CSharpProbeReferenceSet.VersionFromRefPath(path);
        }

        [Theory]
        // Stable packs outrank any prerelease of the same core.
        [InlineData("10.0.0", "10.0.0-rc.1", "10.0.0", "10.0.0-preview.3.24")]
        [InlineData("10.0.7", "10.0.0", "10.0.0", "9.0.5")]
        // The numeric core dominates the prerelease rank.
        [InlineData("10.1.0-rc.1", "10.0.9")]
        [InlineData("10.0.0-rc.1", "not-a-version")]
        public void ReferencePackVersions_SortInSelectionOrder(params string[] comparisons)
        {
            for (var i = 0; i < comparisons.Length; i += 2)
            {
                var newer = comparisons[i];
                var older = comparisons[i + 1];
                Assert.True(Parse(newer) > Parse(older), $"Expected {newer} to outrank {older}.");
            }
        }
    }
}
