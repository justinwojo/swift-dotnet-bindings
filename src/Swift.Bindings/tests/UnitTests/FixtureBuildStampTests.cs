// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable
using System;
using System.IO;
using Xunit;

namespace BindingsGeneration.Tests;

public sealed class FixtureBuildStampTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "fixture-build-stamp-" + Guid.NewGuid().ToString("N"));

    public FixtureBuildStampTests()
    {
        Directory.CreateDirectory(Path.Combine(root, "Lib.xcframework", "ios-arm64-simulator", "Lib.framework"));
        Directory.CreateDirectory(Path.Combine(root, "symbolgraph"));
        File.WriteAllText(Path.Combine(root, "Lib.xcframework", "Info.plist"), "plist");
        File.WriteAllText(Path.Combine(root, "Lib.xcframework", "ios-arm64-simulator", "Lib.framework", "Lib"), "binary");
        File.WriteAllText(Path.Combine(root, "symbolgraph", "Lib.symbols.json"), "{}");
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    string At(params string[] parts) => Path.Combine([root, .. parts]);

    [Fact]
    public void UnchangedBuildWithTheSameKeyIsReused()
    {
        FixtureBuildStamp.Record(root, "key");
        Assert.Null(FixtureBuildStamp.TryReuse(root, "key"));
        Assert.Equal("binary", File.ReadAllText(At("Lib.xcframework", "ios-arm64-simulator", "Lib.framework", "Lib")));
    }

    [Fact]
    public void ChangedInputsRefuseReuse()
    {
        FixtureBuildStamp.Record(root, "key");
        Assert.Equal("its inputs changed", FixtureBuildStamp.TryReuse(root, "other-key"));
    }

    [Fact]
    public void NoBuildOrNoReadableStampRefusesReuse()
    {
        Assert.NotNull(FixtureBuildStamp.TryReuse(At("absent"), "key"));
        Assert.NotNull(FixtureBuildStamp.TryReuse(root, "key"));

        File.WriteAllText(At(FixtureBuildStamp.FileName), "{ not json");
        Assert.NotNull(FixtureBuildStamp.TryReuse(root, "key"));

        File.WriteAllText(At(FixtureBuildStamp.FileName), """{"format":99,"key":"key","entries":{"a":"d"}}""");
        Assert.NotNull(FixtureBuildStamp.TryReuse(root, "key"));
    }

    [Fact]
    public void AnEmptyRecordIsNeverReused()
    {
        var empty = At("empty");
        Directory.CreateDirectory(empty);
        FixtureBuildStamp.Record(empty, "key");
        Assert.NotNull(FixtureBuildStamp.TryReuse(empty, "key"));
    }

    [SkippableFact]
    public void AnUnreadableStampOrEntryRefusesReuseInsteadOfThrowing()
    {
        if (OperatingSystem.IsWindows())
            throw new SkipException("Unix file modes are required");
        FixtureBuildStamp.Record(root, "key");
        var stamp = At(FixtureBuildStamp.FileName);
        var binary = At("Lib.xcframework", "ios-arm64-simulator", "Lib.framework", "Lib");
        try
        {
            File.SetUnixFileMode(binary, UnixFileMode.None);
            if (CanStillRead(binary))
                throw new SkipException("a superuser reads regardless of mode bits");
            Assert.NotNull(FixtureBuildStamp.TryReuse(root, "key"));

            File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(stamp, UnixFileMode.None);
            Assert.NotNull(FixtureBuildStamp.TryReuse(root, "key"));
        }
        finally
        {
            File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(stamp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    static bool CanStillRead(string path)
    {
        try
        {
            using var _ = File.OpenRead(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Fact]
    public void AStampWithADuplicatePropertyRefusesReuseInsteadOfThrowing()
    {
        FixtureBuildStamp.Record(root, "key");
        File.WriteAllText(At(FixtureBuildStamp.FileName),
            """{"format":1,"format":1,"key":"key","entries":{"symbolgraph":"d"}}""");
        Assert.NotNull(FixtureBuildStamp.TryReuse(root, "key"));
    }

    [Fact]
    public void ChangedContentRefusesReuseEvenWithTheSameSize()
    {
        FixtureBuildStamp.Record(root, "key");
        File.WriteAllText(At("Lib.xcframework", "ios-arm64-simulator", "Lib.framework", "Lib"), "BINARY");
        Assert.Contains("changed", FixtureBuildStamp.TryReuse(root, "key"));
    }

    [Fact]
    public void MissingFileOrDirectoryRefusesReuse()
    {
        FixtureBuildStamp.Record(root, "key");
        File.Delete(At("symbolgraph", "Lib.symbols.json"));
        Assert.Contains("missing", FixtureBuildStamp.TryReuse(root, "key"));

        FixtureBuildStamp.Record(root, "key");
        Directory.Delete(At("symbolgraph"));
        Assert.Contains("missing", FixtureBuildStamp.TryReuse(root, "key"));
    }

    [Fact]
    public void AnEntryOfAnotherKindRefusesReuse()
    {
        FixtureBuildStamp.Record(root, "key");
        File.Delete(At("symbolgraph", "Lib.symbols.json"));
        Directory.CreateDirectory(At("symbolgraph", "Lib.symbols.json"));
        Assert.Contains("kind", FixtureBuildStamp.TryReuse(root, "key"));
    }

    [Fact]
    public void ARecordedFileReplacedByALinkRefusesReuse()
    {
        File.WriteAllText(At("target"), "binary");
        FixtureBuildStamp.Record(root, "key");
        var lib = At("Lib.xcframework", "ios-arm64-simulator", "Lib.framework", "Lib");
        File.Delete(lib);
        File.CreateSymbolicLink(lib, At("target"));
        Assert.Contains("kind", FixtureBuildStamp.TryReuse(root, "key"));
    }

    [Fact]
    public void EntriesAddedAfterTheBuildAreRemovedOnReuse()
    {
        FixtureBuildStamp.Record(root, "key");
        Directory.CreateDirectory(At("Runtime.xcframework", "ios-arm64", "Runtime.framework"));
        File.WriteAllText(At("Runtime.xcframework", "ios-arm64", "Runtime.framework", "Runtime"), "staged later");
        File.WriteAllText(At("Lib.xcframework", "extra.txt"), "added");
        File.WriteAllText(At("outside-target"), "x");
        File.CreateSymbolicLink(At("symbolgraph", "link"), At("outside-target"));

        Assert.Null(FixtureBuildStamp.TryReuse(root, "key"));

        Assert.False(Directory.Exists(At("Runtime.xcframework")));
        Assert.False(File.Exists(At("Lib.xcframework", "extra.txt")));
        Assert.False(File.Exists(At("outside-target")));
        Assert.Null(new FileInfo(At("symbolgraph", "link")).LinkTarget);
        Assert.False(File.Exists(At("symbolgraph", "link")));
        Assert.True(File.Exists(At("symbolgraph", "Lib.symbols.json")));
        // Still reusable afterwards: the directory is exactly the recorded build.
        Assert.Null(FixtureBuildStamp.TryReuse(root, "key"));
    }

    [Fact]
    public void ARejectedReuseLeavesTheDirectoryUntouched()
    {
        FixtureBuildStamp.Record(root, "key");
        File.WriteAllText(At("added-later"), "x");
        File.WriteAllText(At("symbolgraph", "Lib.symbols.json"), "changed");
        Assert.NotNull(FixtureBuildStamp.TryReuse(root, "key"));
        Assert.True(File.Exists(At("added-later")));
    }
}
