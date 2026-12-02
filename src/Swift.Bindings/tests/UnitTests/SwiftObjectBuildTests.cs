// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace BindingsGeneration.Tests;

public sealed class SwiftObjectBuildTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"swift-object-build-{Guid.NewGuid():N}");

    public SwiftObjectBuildTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string ObjectDir => Path.Combine(_root, "objects");

    private string Source(string name, string directory = "src") => Path.Combine(_root, directory, name);

    private SwiftCompilerSettings Library(params string[] inputs) =>
        new SwiftCompilerSettings()
            .SetEmitLibrary()
            .SetModuleName("Wrapper")
            .SetOutputPath(Path.Combine(_root, "Wrapper"))
            .AddSourceFiles(inputs);

    private static void WriteObjects(SwiftObjectBuild build)
    {
        foreach (var obj in build.ObjectBySource.Values)
            File.WriteAllText(obj, "object");
    }

    [Fact]
    public void Compile_IsTheSettingsPlusTheOutputFileMap()
    {
        var a = Source("A.swift");
        var b = Source("B.swift");
        var settings = Library(a, b).AddExtraArgument("-enable-testing");
        var build = new SwiftObjectBuild(settings, ObjectDir);

        var compile = build.CompileSettings();

        Assert.Equal(new[] { a, b }, compile.SourceFiles);
        Assert.Equal(new[] { "-enable-testing", "-output-file-map", build.OutputFileMapPath }, compile.ExtraArguments);
        Assert.Equal(Path.Combine(ObjectDir, "output-file-map.json"), build.OutputFileMapPath);
        // Nothing else about the command line moves: the same command with the map appended.
        var expected = new SwiftCompilerSettings()
            .SetEmitLibrary()
            .SetModuleName("Wrapper")
            .SetOutputPath(Path.Combine(_root, "Wrapper"))
            .AddSourceFiles(new[] { a, b })
            .AddExtraArgument("-enable-testing")
            .AddExtraArgument("-output-file-map")
            .AddExtraArgument(build.OutputFileMapPath);
        Assert.Equal(expected.BuildArguments(), compile.BuildArguments());
    }

    [Fact]
    public void Relink_ReplacesEachSwiftSourceInPlace_AndKeepsOtherInputsWhereTheyWere()
    {
        var a = Source("A.swift");
        var thunks = Path.Combine(_root, "thunks.o");
        var b = Source("B.swift");
        var build = new SwiftObjectBuild(Library(a, thunks, b), ObjectDir);
        build.Prepare();
        WriteObjects(build);

        var relink = build.RelinkSettings(new[] { "-Xlinker", "-weak_framework", "-Xlinker", "SwiftUI" });

        Assert.Equal(new[] { build.ObjectBySource[a], thunks, build.ObjectBySource[b] }, relink.SourceFiles);
        Assert.All(relink.SourceFiles, input => Assert.False(input.EndsWith(".swift", StringComparison.Ordinal)));
        Assert.Equal(new[] { "-Xlinker", "-weak_framework", "-Xlinker", "SwiftUI" }, relink.ExtraArguments);
        Assert.Equal("Wrapper", relink.ModuleName);
        Assert.True(relink.EmitLibrary);
    }

    [Fact]
    public void RelinkArguments_NeverReachTheCompile()
    {
        var a = Source("A.swift");
        var build = new SwiftObjectBuild(Library(a), ObjectDir);
        build.Prepare();
        WriteObjects(build);

        build.RelinkSettings(new[] { "-Xlinker", "-weak_framework" });

        Assert.DoesNotContain("-weak_framework", build.CompileSettings().ExtraArguments);
        Assert.DoesNotContain("-weak_framework", build.RelinkSettings(Array.Empty<string>()).ExtraArguments);
    }

    [Fact]
    public void Settings_AreSnapshotted_SoLaterChangesToTheCallersSettingsDoNotLeakIn()
    {
        var a = Source("A.swift");
        var settings = Library(a);
        var build = new SwiftObjectBuild(settings, ObjectDir);

        settings.AddSourceFile(Source("Late.swift")).AddExtraArgument("-late");

        Assert.Equal(new[] { a }, build.CompileSettings().SourceFiles);
        Assert.DoesNotContain("-late", build.CompileSettings().ExtraArguments);
        Assert.Single(build.ObjectBySource);
    }

    [Fact]
    public void Relink_RefusesWhenAnObjectIsMissing()
    {
        var a = Source("A.swift");
        var b = Source("B.swift");
        var build = new SwiftObjectBuild(Library(a, b), ObjectDir);
        build.Prepare();
        File.WriteAllText(build.ObjectBySource[a], "object");

        var error = Assert.Throws<InvalidOperationException>(() => build.RelinkSettings(Array.Empty<string>()));
        Assert.Contains(build.ObjectBySource[b], error.Message);
    }

    [Fact]
    public void Prepare_DiscardsObjectsAnEarlierCompileLeft()
    {
        var a = Source("A.swift");
        var build = new SwiftObjectBuild(Library(a), ObjectDir);
        build.Prepare();
        WriteObjects(build);
        var stray = Path.Combine(ObjectDir, "stray.o");
        File.WriteAllText(stray, "stale");
        Assert.NotNull(build.RelinkSettings(Array.Empty<string>()));

        // A new compile into the same directory starts empty: a relink can only see what it wrote.
        build.Prepare();

        Assert.False(File.Exists(stray));
        Assert.False(File.Exists(build.ObjectBySource[a]));
        Assert.True(File.Exists(build.OutputFileMapPath));
        Assert.Throws<InvalidOperationException>(() => build.RelinkSettings(Array.Empty<string>()));
    }

    [Fact]
    public void Prepare_CreatesAMissingDirectory_AndWritesTheMap()
    {
        var a = Source("A.swift");
        var build = new SwiftObjectBuild(Library(a), Path.Combine(ObjectDir, "nested"));

        build.Prepare();

        Assert.Equal(build.OutputFileMapJson(), File.ReadAllText(build.OutputFileMapPath));
    }

    [Fact]
    public void SameFileNameInTwoDirectories_GetsTwoObjects()
    {
        var first = Source("Shared.swift", "one");
        var second = Source("Shared.swift", "two");
        var build = new SwiftObjectBuild(Library(first, second), ObjectDir);

        Assert.NotEqual(build.ObjectBySource[first], build.ObjectBySource[second]);
        Assert.All(build.ObjectBySource.Values, obj => Assert.Equal(ObjectDir, Path.GetDirectoryName(obj)));
    }

    [Fact]
    public void OutputFileMap_NamesEachSwiftSourcesObject_ByTheSpellingTheCommandLineUses()
    {
        var plain = Source("A.swift");
        var awkward = Source("Quote\" Back\\slash Ünïcode.swift", "dir with space");
        var thunks = Path.Combine(_root, "thunks.o");
        var build = new SwiftObjectBuild(Library(plain, thunks, awkward), ObjectDir);

        using var map = JsonDocument.Parse(build.OutputFileMapJson());
        var entries = map.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetProperty("object").GetString());

        Assert.Equal(new Dictionary<string, string?>
        {
            [plain] = build.ObjectBySource[plain],
            [awkward] = build.ObjectBySource[awkward],
        }, entries);
    }

    public static IEnumerable<object[]> Refusals()
    {
        yield return new object[] { "not a library", (Func<string, SwiftCompilerSettings>)(r =>
            new SwiftCompilerSettings().AddSourceFile(Path.Combine(r, "A.swift"))) };
        yield return new object[] { "emits a module", (Func<string, SwiftCompilerSettings>)(r =>
            new SwiftCompilerSettings().SetEmitLibrary().SetEmitModule().AddSourceFile(Path.Combine(r, "A.swift"))) };
        yield return new object[] { "emits an interface", (Func<string, SwiftCompilerSettings>)(r =>
            new SwiftCompilerSettings().SetEmitLibrary().SetEmitModuleInterface().AddSourceFile(Path.Combine(r, "A.swift"))) };
        yield return new object[] { "names a module path", (Func<string, SwiftCompilerSettings>)(r =>
            new SwiftCompilerSettings().SetEmitLibrary().SetModulePath(Path.Combine(r, "M.swiftmodule")).AddSourceFile(Path.Combine(r, "A.swift"))) };
        yield return new object[] { "names an interface path", (Func<string, SwiftCompilerSettings>)(r =>
            new SwiftCompilerSettings().SetEmitLibrary().SetModuleInterfacePath(Path.Combine(r, "M.swiftinterface")).AddSourceFile(Path.Combine(r, "A.swift"))) };
        yield return new object[] { "relative source", (Func<string, SwiftCompilerSettings>)(_ =>
            new SwiftCompilerSettings().SetEmitLibrary().AddSourceFile("A.swift")) };
        yield return new object[] { "duplicate source", (Func<string, SwiftCompilerSettings>)(r =>
            new SwiftCompilerSettings().SetEmitLibrary().AddSourceFile(Path.Combine(r, "A.swift")).AddSourceFile(Path.Combine(r, "A.swift"))) };
        yield return new object[] { "no Swift source", (Func<string, SwiftCompilerSettings>)(r =>
            new SwiftCompilerSettings().SetEmitLibrary().AddSourceFile(Path.Combine(r, "thunks.o"))) };
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public void Constructor_RefusesABuildItCannotRelink(string why, Func<string, SwiftCompilerSettings> settings)
    {
        Assert.False(string.IsNullOrEmpty(why));
        Assert.Throws<ArgumentException>(() => new SwiftObjectBuild(settings(_root), ObjectDir));
    }

    [Fact]
    public void Constructor_RefusesARelativeObjectDirectory()
    {
        Assert.Throws<ArgumentException>(() => new SwiftObjectBuild(Library(Source("A.swift")), "objects"));
    }

    [Fact]
    public void Clone_IsIndependentOfItsOriginal()
    {
        var original = new SwiftCompilerSettings()
            .SetEmitLibrary()
            .SetModuleName("M")
            .AddFrameworkSearchPath("/f")
            .AddIncludeSearchPath("/i")
            .AddLibrarySearchPath("/l")
            .AddLinkedLibrary("z")
            .AddSourceFile("/a.swift")
            .AddExtraArgument("-x");

        var copy = original.Clone();
        Assert.Equal(original.BuildArguments(), copy.BuildArguments());

        copy.SetModuleName("N").AddFrameworkSearchPath("/f2").AddIncludeSearchPath("/i2").AddLibrarySearchPath("/l2")
            .AddLinkedLibrary("y").AddSourceFile("/b.swift").AddExtraArgument("-y");
        original.AddExtraArgument("-o2");

        Assert.Equal("M", original.ModuleName);
        Assert.Equal(new[] { "/f" }, original.FrameworkSearchPaths);
        Assert.Equal(new[] { "/i" }, original.IncludeSearchPaths);
        Assert.Equal(new[] { "/l" }, original.LibrarySearchPaths);
        Assert.Equal(new[] { "z" }, original.LinkedLibraries);
        Assert.Equal(new[] { "/a.swift" }, original.SourceFiles);
        Assert.Equal(new[] { "-x", "-o2" }, original.ExtraArguments);
        Assert.Equal(new[] { "-x", "-y" }, copy.ExtraArguments);
    }

    [Fact]
    public void ReplaceSourceFiles_ReplacesTheWholeInputListInOrder()
    {
        var settings = new SwiftCompilerSettings().AddSourceFile("/a.swift").AddSourceFile("/b.swift");

        settings.ReplaceSourceFiles(new[] { "/b.o", "/a.o" });

        Assert.Equal(new[] { "/b.o", "/a.o" }, settings.SourceFiles);
    }
}
