// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// <c>ValidationBaseline.Save</c> is called by gates that move one value (the unit-test pass floor,
/// a scalar runtime-lane floor) in a file whose other writer, the validation promotion, edits the
/// JSON tree in place. A save must change only what moved: same key order, unchanged lines left
/// alone, and no write at all when nothing moved, so a gate run does not dirty the baseline of
/// every working tree it runs in.
/// </summary>
public sealed class ValidationBaselineSaveTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"validation-baseline-save-{Guid.NewGuid():N}");

    public ValidationBaselineSaveTests() => Directory.CreateDirectory(directory);

    public void Dispose()
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    private string CommittedBaselineCopy()
    {
        var copy = Path.Combine(directory, "validation-baseline.json");
        File.Copy(Path.Combine(LocateRepoRoot(), "build", "baselines", "validation-baseline.json"), copy);
        return copy;
    }

    [Fact]
    public void SavingTheCommittedBaselineUnchangedLeavesTheFileAlone()
    {
        var path = CommittedBaselineCopy();
        var before = File.ReadAllBytes(path);

        var wrote = ValidationBaseline.Load(path).Save(path);

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(wrote);
    }

    [Fact]
    public void AFileHoldingTheSameValuesIsNotRewrittenWhateverItsLayout()
    {
        var path = CommittedBaselineCopy();
        var compact = JsonNode.Parse(File.ReadAllText(path))!.ToJsonString();
        File.WriteAllText(path, compact);

        var wrote = ValidationBaseline.Load(path).Save(path);

        Assert.False(wrote);
        Assert.Equal(compact, File.ReadAllText(path));
    }

    [Fact]
    public void RaisingTheUnitFloorChangesOnlyThatLine()
    {
        var path = CommittedBaselineCopy();
        var beforeLines = File.ReadAllLines(path);
        var baseline = ValidationBaseline.Load(path);
        var floor = baseline.UnitTests!.SwiftBindingsUnitPassFloor;

        var wrote = (baseline with
        {
            UnitTests = new ValidationBaseline.UnitTestsBaseline { SwiftBindingsUnitPassFloor = floor + 17 },
        }).Save(path);

        var afterLines = File.ReadAllLines(path);
        Assert.True(wrote);
        Assert.Equal(beforeLines.Length, afterLines.Length);
        var changed = Enumerable.Range(0, beforeLines.Length).Where(i => beforeLines[i] != afterLines[i]).ToList();
        var line = Assert.Single(changed);
        Assert.Contains("\"swift_bindings_unit_pass_floor\"", afterLines[line], StringComparison.Ordinal);
        Assert.Contains((floor + 17).ToString(), afterLines[line], StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingKeyOrderSurvivesAndNewKeysFollowIt()
    {
        var path = Path.Combine(directory, "validation-baseline.json");
        File.WriteAllText(path, """
            {
              "unit_tests": { "swift_bindings_unit_pass_floor": 1 },
              "git_sha": "abc",
              "compile_gate": {
                "libraries": {
                  "Kept": { "swift_compile": "ok", "lines": 1, "compile": "ok", "errors": 0, "dep_compile": "none" },
                  "Dropped": { "compile": "fail", "errors": 2, "lines": 1, "dep_compile": "none", "swift_compile": "ok" }
                }
              },
              "hand_authored": { "note": "Swift.Array<any P> 'τ_opaque_0'" }
            }
            """);
        var baseline = ValidationBaseline.Load(path);
        var libraries = baseline.Gate.Libraries.Where(l => l.Key == "Kept")
            .ToDictionary(l => l.Key, l => l.Value with { Lines = 9 });
        libraries["Added"] = new ValidationBaseline.LibraryResult { Compile = "ok", SwiftCompile = "ok" };

        var wrote = (baseline with
        {
            Gate = baseline.Gate with { Libraries = libraries },
            UnitTests = new ValidationBaseline.UnitTestsBaseline { SwiftBindingsUnitPassFloor = 2 },
        }).Save(path);

        Assert.True(wrote);
        var text = File.ReadAllText(path);
        var root = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(new[] { "unit_tests", "git_sha", "compile_gate", "hand_authored" }, root.Select(p => p.Key).Take(4));
        Assert.Equal(2, (int)root["unit_tests"]!["swift_bindings_unit_pass_floor"]!);
        var written = root["compile_gate"]!["libraries"]!.AsObject();
        Assert.Equal(new[] { "Kept", "Added" }, written.Select(p => p.Key));
        Assert.Equal(new[] { "swift_compile", "lines", "compile", "errors", "dep_compile" }, written["Kept"]!.AsObject().Select(p => p.Key));
        Assert.Equal(9, (int)written["Kept"]!["lines"]!);
        Assert.Contains("Swift.Array<any P> 'τ_opaque_0'", text, StringComparison.Ordinal);

        Assert.False(ValidationBaseline.Load(path).Save(path));
    }

    [Fact]
    public void ANewFileIsWrittenWhole()
    {
        var path = Path.Combine(directory, "fresh.json");

        var wrote = new ValidationBaseline
        {
            GitSha = "abc",
            UnitTests = new ValidationBaseline.UnitTestsBaseline { SwiftBindingsUnitPassFloor = 3 },
        }.Save(path);

        Assert.True(wrote);
        var reloaded = ValidationBaseline.Load(path);
        Assert.Equal("abc", reloaded.GitSha);
        Assert.Equal(3, reloaded.UnitTests!.SwiftBindingsUnitPassFloor);
        Assert.EndsWith("}" + Environment.NewLine, File.ReadAllText(path), StringComparison.Ordinal);
    }

    private static string LocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SwiftBindings.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
