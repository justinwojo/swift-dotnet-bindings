// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// Runs a many-source <c>swiftc</c> compile in the driver's batch mode. Without it the driver starts one
/// frontend per Swift source, and every one of them parses every source of the module again, so a
/// fixture of a few hundred files spends minutes parsing. Batch mode hands each frontend a share of
/// the sources as primaries; each source still compiles to its own object, which is why the library,
/// module and interface come out byte-identical to an unbatched build.
///
/// The compile also names every source's object through an <c>-output-file-map</c> in a scratch
/// directory. Batch mode without one has been seen to link temporary object names its frontends never
/// wrote, and with the map the driver has no temporary names to choose. The map changes where the
/// objects are left, not what is compiled or linked.
/// </summary>
public sealed class SwiftBatchCompile
{
    readonly SwiftCompilerSettings _settings;
    readonly Dictionary<string, string> _objectBySource;

    public SwiftBatchCompile(SwiftCompilerSettings settings, string objectDirectory)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(objectDirectory);
        if (!Path.IsPathRooted(objectDirectory))
            throw new ArgumentException($"The object directory must be an absolute path: {objectDirectory}", nameof(objectDirectory));
        _settings = settings.Clone();
        ObjectDirectory = objectDirectory;
        _objectBySource = SwiftObjectBuild.MapObjects(_settings.SourceFiles, objectDirectory);
    }

    /// <summary>Where the compile leaves the objects (and the output-file map).</summary>
    public string ObjectDirectory { get; }

    public string OutputFileMapPath => Path.Combine(ObjectDirectory, "output-file-map.json");

    /// <summary>Each Swift source's object, keyed by the source path exactly as the settings list it.</summary>
    public IReadOnlyDictionary<string, string> ObjectBySource => _objectBySource;

    /// <summary>The compile: the snapshot settings plus batch mode and the output-file map.</summary>
    public SwiftCompilerSettings CompileSettings() =>
        _settings.Clone()
            .AddExtraArgument("-enable-batch-mode")
            .AddExtraArgument("-output-file-map").AddExtraArgument(OutputFileMapPath);

    /// <summary>Empties (or creates) the object directory and writes the output-file map into it.</summary>
    public void Prepare()
    {
        Cleanup();
        Directory.CreateDirectory(ObjectDirectory);
        File.WriteAllText(OutputFileMapPath, SwiftObjectBuild.OutputFileMapJson(_settings.SourceFiles, _objectBySource));
    }

    /// <summary>Removes the object directory. The library, module and interface are written outside it.</summary>
    public void Cleanup()
    {
        if (Directory.Exists(ObjectDirectory))
            Directory.Delete(ObjectDirectory, recursive: true);
    }
}
