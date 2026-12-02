// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

/// <summary>
/// A one-step <c>swiftc -emit-library</c> build that keeps every Swift source's object file, so the same
/// library can be relinked with extra linker arguments (the load-safety weak-link pass) from those
/// objects instead of recompiling every source.
///
/// The compile is the caller's settings plus an <c>-output-file-map</c> naming each Swift source's
/// object. The map changes where the driver leaves the objects, not what it compiles or links. The
/// relink is the same settings with each Swift source replaced, in place, by its object; linker
/// arguments never reach a frontend job, so the objects a full recompile would produce for the relink
/// are the ones already on disk.
///
/// The constructor takes a snapshot of the settings. <see cref="Prepare"/> empties the object directory
/// before the compile, so a relink can only ever see objects that compile wrote.
/// </summary>
public sealed class SwiftObjectBuild
{
    readonly SwiftCompilerSettings _settings;
    readonly Dictionary<string, string> _objectBySource;

    public SwiftObjectBuild(SwiftCompilerSettings settings, string objectDirectory)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(objectDirectory);
        if (!settings.EmitLibrary)
            throw new ArgumentException("SwiftObjectBuild relinks a library: the settings must emit one.", nameof(settings));
        // A relink from objects has no sources to emit a module or an interface from.
        if (settings.EmitModule || settings.EmitModuleInterface || settings.ModulePath != null || settings.ModuleInterfacePath != null)
            throw new ArgumentException("SwiftObjectBuild cannot relink a build that also emits a module or module interface.", nameof(settings));
        if (!Path.IsPathRooted(objectDirectory))
            throw new ArgumentException($"The object directory must be an absolute path: {objectDirectory}", nameof(objectDirectory));

        _settings = settings.Clone();
        ObjectDirectory = objectDirectory;
        _objectBySource = MapObjects(_settings.SourceFiles, objectDirectory);
    }

    /// <summary>
    /// Names an object in <paramref name="objectDirectory"/> for every Swift source among
    /// <paramref name="inputs"/>, keyed by the source exactly as the command line spells it. Throws when
    /// a source is relative or listed twice, or when there is no Swift source.
    /// </summary>
    internal static Dictionary<string, string> MapObjects(IEnumerable<string> inputs, string objectDirectory)
    {
        var objectBySource = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var source in inputs.Where(IsSwiftSource))
        {
            // The driver looks a source up in the map by the spelling it was given on the command
            // line, so the map key is that spelling, and it has to be absolute to mean one file.
            if (!Path.IsPathRooted(source))
                throw new ArgumentException($"Swift source must be an absolute path to be mapped to an object: {source}", nameof(inputs));
            if (objectBySource.ContainsKey(source))
                throw new ArgumentException($"Swift source listed twice: {source}", nameof(inputs));
            // The index keeps two sources with one file name, from different directories, apart.
            objectBySource.Add(source, Path.Combine(objectDirectory, $"{index++}-{Path.GetFileNameWithoutExtension(source)}.o"));
        }
        if (objectBySource.Count == 0)
            throw new ArgumentException("An output-file map needs at least one Swift source.", nameof(inputs));
        return objectBySource;
    }

    /// <summary>Where the compile leaves the objects (and the output-file map).</summary>
    public string ObjectDirectory { get; }

    public string OutputFileMapPath => Path.Combine(ObjectDirectory, "output-file-map.json");

    /// <summary>Each Swift source's object, keyed by the source path exactly as the settings list it.</summary>
    public IReadOnlyDictionary<string, string> ObjectBySource => _objectBySource;

    /// <summary>The compile: the snapshot settings plus the output-file map.</summary>
    public SwiftCompilerSettings CompileSettings() =>
        _settings.Clone().AddExtraArgument("-output-file-map").AddExtraArgument(OutputFileMapPath);

    /// <summary>
    /// The relink: the snapshot settings with every Swift source replaced in place by its object (other
    /// inputs, such as prebuilt thunk objects, keep their position) and <paramref name="extraArguments"/>
    /// appended. Throws when an object is missing, which only a compile that did not run or did not
    /// finish leaves behind.
    /// </summary>
    public SwiftCompilerSettings RelinkSettings(IEnumerable<string> extraArguments)
    {
        ArgumentNullException.ThrowIfNull(extraArguments);
        var missing = _objectBySource.Values.Where(o => !File.Exists(o)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"Cannot relink from objects: {missing.Count} object(s) the compile should have written are missing, first {missing[0]}.");
        var relink = _settings.Clone()
            .ReplaceSourceFiles(_settings.SourceFiles.Select(s => _objectBySource.TryGetValue(s, out var o) ? o : s));
        foreach (var arg in extraArguments)
            relink.AddExtraArgument(arg);
        return relink;
    }

    /// <summary>Empties (or creates) the object directory and writes the output-file map into it.</summary>
    public void Prepare()
    {
        if (Directory.Exists(ObjectDirectory))
            Directory.Delete(ObjectDirectory, recursive: true);
        Directory.CreateDirectory(ObjectDirectory);
        File.WriteAllText(OutputFileMapPath, OutputFileMapJson());
    }

    /// <summary>The driver's output-file map: <c>{"&lt;source&gt;": {"object": "&lt;object&gt;"}}</c> per Swift source.</summary>
    public string OutputFileMapJson() => OutputFileMapJson(_settings.SourceFiles, _objectBySource);

    /// <summary>The output-file map naming <paramref name="objectBySource"/>, in the order of <paramref name="inputs"/>.</summary>
    internal static string OutputFileMapJson(IEnumerable<string> inputs, IReadOnlyDictionary<string, string> objectBySource)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            foreach (var source in inputs.Where(objectBySource.ContainsKey))
            {
                writer.WriteStartObject(source);
                writer.WriteString("object", objectBySource[source]);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static bool IsSwiftSource(string path) => path.EndsWith(".swift", StringComparison.OrdinalIgnoreCase);
}
