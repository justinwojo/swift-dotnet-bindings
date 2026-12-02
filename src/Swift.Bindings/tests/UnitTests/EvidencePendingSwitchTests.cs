// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

public class EvidencePendingSwitchTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] set) =>
        name => set.FirstOrDefault(v => v.Name == name).Value;

    private static readonly string[] Gaps = { "A: new member, missing receipt", "A: contradicted member" };
    private static readonly string[] Missing = { "A: new member, missing receipt" };

    [Fact]
    public void ByDefault_EveryEvidenceGapFails()
    {
        var active = EvidencePendingSwitch.Resolve(requested: false, Env());
        var (failing, pending) = EvidencePendingSwitch.Split(Gaps, Missing, active);

        Assert.False(active);
        Assert.Equal(Gaps, failing);
        Assert.Empty(pending);
    }

    [Fact]
    public void Requested_DemotesOnlyTheMissingReceiptGaps()
    {
        var active = EvidencePendingSwitch.Resolve(requested: true, Env());
        var (failing, pending) = EvidencePendingSwitch.Split(Gaps, Missing, active);

        Assert.True(active);
        Assert.Equal(new[] { "A: contradicted member" }, failing);
        Assert.Equal(Missing, pending);
    }

    [Theory]
    [InlineData("CI", "true")]
    [InlineData("GITHUB_ACTIONS", "true")]
    [InlineData("CI", "1")]
    public void Requested_UnderCi_IsRefused(string variable, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => EvidencePendingSwitch.Resolve(requested: true, Env((variable, value))));
        Assert.Contains("refuses to run under CI", error.Message);
        Assert.Contains(variable, error.Message);
    }

    [Fact]
    public void NotRequested_UnderCi_IsSimplyOff() =>
        Assert.False(EvidencePendingSwitch.Resolve(requested: false, Env(("CI", "true"), ("GITHUB_ACTIONS", "true"))));

    [Fact]
    public void NoWorkflowOrCiScriptPassesTheSwitch()
    {
        // The release and PR pipelines stay fail-closed: nothing they run names the switch.
        var root = RepoRoot();
        var pipelineFiles = Directory.GetFiles(Path.Combine(root, ".github", "workflows"), "*.yml")
            .Concat(Directory.GetFiles(Path.Combine(root, "build", "scripts", "ci"), "*", SearchOption.AllDirectories))
            .ToList();
        Assert.NotEmpty(pipelineFiles);
        Assert.Contains(pipelineFiles, f => Path.GetFileName(f) == "release.yml");
        foreach (var file in pipelineFiles)
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("evidence-pending", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("EvidencePending", text, StringComparison.Ordinal);
        }
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".github", "workflows")) && Directory.Exists(Path.Combine(dir.FullName, "build")))
                return dir.FullName;
        }
        throw new InvalidOperationException("repository root not found");
    }
}
