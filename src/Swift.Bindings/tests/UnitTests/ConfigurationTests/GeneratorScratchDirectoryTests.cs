// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

public class GeneratorScratchDirectoryTests
{
    [Fact]
    public void Path_IsStableAndKeepsDerivedInputsInTheProcessDirectory()
    {
        // Same-named derived inputs must stay under a process-specific directory, including
        // when unrelated projects resolve the same vendored framework at the same time.
        var scratch = GeneratorScratchDirectory.Path;
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var moduleFileName = $"ScratchProbe{Guid.NewGuid():N}.abi.json";
        var moduleNamedFile = Path.Combine(scratch, moduleFileName);

        Assert.True(Directory.Exists(scratch));
        Assert.NotEqual(tempRoot, Path.TrimEndingDirectorySeparator(scratch));
        Assert.Equal(tempRoot, Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(scratch)!));
        Assert.Contains(Environment.ProcessId.ToString(), Path.GetFileName(scratch));

        try
        {
            File.WriteAllText(moduleNamedFile, "{}");

            Assert.Equal(scratch, GeneratorScratchDirectory.Path);
            Assert.Equal("{}", File.ReadAllText(Path.Combine(GeneratorScratchDirectory.Path, moduleFileName)));
        }
        finally
        {
            File.Delete(moduleNamedFile);
        }
    }
}
