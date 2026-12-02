// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace BindingsGeneration.Tests;

public sealed class SwiftBatchCompileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"swift-batch-compile-{Guid.NewGuid():N}");

    public SwiftBatchCompileTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string ObjectDir => Path.Combine(_root, "Fixture.framework.objects");

    private string Source(string name, string directory = "src") => Path.Combine(_root, directory, name);

    private SwiftCompilerSettings ModuleSlice(params string[] inputs) =>
        new SwiftCompilerSettings()
            .SetEmitLibrary()
            .SetEmitModule()
            .SetEnableLibraryEvolution()
            .SetEmitModuleInterface()
            .SetModuleName("Fixture")
            .SetOutputPath(Path.Combine(_root, "Fixture.framework", "Fixture"))
            .SetModulePath(Path.Combine(_root, "Fixture.framework", "Modules", "Fixture.swiftmodule"))
            .SetModuleInterfacePath(Path.Combine(_root, "Fixture.framework", "Modules", "Fixture.swiftinterface"))
            .AddSourceFiles(inputs);

    [Fact]
    public void Compile_IsTheSettingsPlusBatchModeAndTheOutputFileMap()
    {
        var a = Source("A.swift");
        var b = Source("B.swift");
        var settings = ModuleSlice(a, b).AddExtraArgument("-D").AddExtraArgument("SMOKE");
        var batch = new SwiftBatchCompile(settings, ObjectDir);

        var compile = batch.CompileSettings();

        // Nothing else about the command line moves: the same command with batch mode and the map appended.
        var expected = settings.Clone()
            .AddExtraArgument("-enable-batch-mode")
            .AddExtraArgument("-output-file-map").AddExtraArgument(Path.Combine(ObjectDir, "output-file-map.json"));
        Assert.Equal(expected.BuildArguments(), compile.BuildArguments());
        Assert.Equal(new[] { a, b }, compile.SourceFiles);
    }

    [Fact]
    public void Compile_KeepsTheModuleAndInterfaceOutputs()
    {
        // Unlike a relink from objects, a batch compile emits the module and its interface too.
        var settings = ModuleSlice(Source("A.swift"));

        var compile = new SwiftBatchCompile(settings, ObjectDir).CompileSettings();

        Assert.True(compile.EmitModule);
        Assert.True(compile.EmitModuleInterface);
        Assert.Equal(settings.ModulePath, compile.ModulePath);
        Assert.Equal(settings.ModuleInterfacePath, compile.ModuleInterfacePath);
        Assert.Equal(settings.OutputPath, compile.OutputPath);
    }

    [Fact]
    public void Settings_AreSnapshotted()
    {
        var settings = ModuleSlice(Source("A.swift"));
        var batch = new SwiftBatchCompile(settings, ObjectDir);

        settings.AddExtraArgument("-later");
        settings.AddSourceFiles(new[] { Source("Late.swift") });

        var compile = batch.CompileSettings();
        Assert.DoesNotContain("-later", compile.ExtraArguments);
        Assert.Equal(new[] { Source("A.swift") }, compile.SourceFiles);
    }

    [Fact]
    public void Map_NamesAnObjectPerSwiftSource_AndLeavesOtherInputsOut()
    {
        var a = Source("Same.swift", "one");
        var b = Source("Same.swift", "two");
        var sentinel = Path.Combine(_root, "sentinel.o");
        var batch = new SwiftBatchCompile(ModuleSlice(a, sentinel, b), ObjectDir);

        batch.Prepare();

        using var map = JsonDocument.Parse(File.ReadAllText(batch.OutputFileMapPath));
        var entries = map.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetProperty("object").GetString());
        Assert.Equal(new[] { a, b }, entries.Keys);
        // Two sources sharing a file name still get distinct objects, both in the object directory.
        Assert.Equal(2, entries.Values.Distinct().Count());
        Assert.All(entries.Values, o => Assert.Equal(ObjectDir, Path.GetDirectoryName(o)));
        Assert.Equal(batch.ObjectBySource[a], entries[a]);
    }

    [Fact]
    public void Prepare_EmptiesTheObjectDirectory_AndCleanupRemovesIt()
    {
        var batch = new SwiftBatchCompile(ModuleSlice(Source("A.swift")), ObjectDir);
        Directory.CreateDirectory(ObjectDir);
        var stale = Path.Combine(ObjectDir, "stale.o");
        File.WriteAllText(stale, "from an earlier build");

        batch.Prepare();

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(batch.OutputFileMapPath));

        batch.Cleanup();
        Assert.False(Directory.Exists(ObjectDir));
        batch.Cleanup(); // idempotent
    }

    [Fact]
    public void RelativeObjectDirectory_Throws()
    {
        Assert.Throws<ArgumentException>(() => new SwiftBatchCompile(ModuleSlice(Source("A.swift")), "objects"));
    }
}
