// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;

/// <summary>
/// Fluent settings builder for xcrun swiftc invocations.
/// Mirrors the flags used across build-xcframework.sh, build-async-wrapper.sh, and build-bridge.sh.
/// </summary>
public class SwiftCompilerSettings
{
    public string? Target { get; private set; }
    public string? Sdk { get; private set; }
    public string? ModuleName { get; private set; }
    public bool EmitModule { get; private set; }
    public bool EmitLibrary { get; private set; }
    public bool EnableLibraryEvolution { get; private set; }
    public bool EmitModuleInterface { get; private set; }
    public string? OutputPath { get; private set; }
    public string? ModulePath { get; private set; }
    public string? ModuleInterfacePath { get; private set; }
    public string? InstallName { get; private set; }
    public string? StrictConcurrency { get; private set; }
    // Preserve the pre-Xcode-27 Swift 5 language mode. Xcode 27 requires an
    // explicit mode for textual interfaces, and changing to Swift 6 would also
    // opt these fixtures/wrappers into stricter concurrency semantics.
    public string? SwiftVersion { get; private set; } = "5";
    public string? WorkingDirectory { get; private set; }

    private List<string> _frameworkSearchPaths = new();
    private List<string> _includeSearchPaths = new();
    private List<string> _librarySearchPaths = new();
    private List<string> _linkedLibraries = new();
    private List<string> _sourceFiles = new();
    private List<string> _extraArguments = new();

    public IReadOnlyList<string> FrameworkSearchPaths => _frameworkSearchPaths;
    public IReadOnlyList<string> IncludeSearchPaths => _includeSearchPaths;
    public IReadOnlyList<string> LibrarySearchPaths => _librarySearchPaths;
    public IReadOnlyList<string> LinkedLibraries => _linkedLibraries;
    public IReadOnlyList<string> SourceFiles => _sourceFiles;
    public IReadOnlyList<string> ExtraArguments => _extraArguments;

    public SwiftCompilerSettings SetTarget(string value) { Target = value; return this; }
    public SwiftCompilerSettings SetSdk(string value) { Sdk = value; return this; }
    public SwiftCompilerSettings SetModuleName(string value) { ModuleName = value; return this; }
    public SwiftCompilerSettings SetEmitModule(bool value = true) { EmitModule = value; return this; }
    public SwiftCompilerSettings SetEmitLibrary(bool value = true) { EmitLibrary = value; return this; }
    public SwiftCompilerSettings SetEnableLibraryEvolution(bool value = true) { EnableLibraryEvolution = value; return this; }
    public SwiftCompilerSettings SetEmitModuleInterface(bool value = true) { EmitModuleInterface = value; return this; }
    public SwiftCompilerSettings SetOutputPath(string value) { OutputPath = value; return this; }
    public SwiftCompilerSettings SetModulePath(string value) { ModulePath = value; return this; }
    public SwiftCompilerSettings SetModuleInterfacePath(string value) { ModuleInterfacePath = value; return this; }
    public SwiftCompilerSettings SetInstallName(string value) { InstallName = value; return this; }
    public SwiftCompilerSettings SetStrictConcurrency(string value) { StrictConcurrency = value; return this; }
    public SwiftCompilerSettings SetSwiftVersion(string value) { SwiftVersion = value; return this; }
    public SwiftCompilerSettings SetWorkingDirectory(string value) { WorkingDirectory = value; return this; }

    public SwiftCompilerSettings AddFrameworkSearchPath(string path) { _frameworkSearchPaths.Add(path); return this; }
    public SwiftCompilerSettings AddFrameworkSearchPaths(params string[] paths) { _frameworkSearchPaths.AddRange(paths); return this; }
    public SwiftCompilerSettings AddIncludeSearchPath(string path) { _includeSearchPaths.Add(path); return this; }
    public SwiftCompilerSettings AddLibrarySearchPath(string path) { _librarySearchPaths.Add(path); return this; }
    public SwiftCompilerSettings AddLinkedLibrary(string lib) { _linkedLibraries.Add(lib); return this; }
    public SwiftCompilerSettings AddSourceFile(string path) { _sourceFiles.Add(path); return this; }
    public SwiftCompilerSettings AddSourceFiles(IEnumerable<string> paths) { _sourceFiles.AddRange(paths); return this; }
    public SwiftCompilerSettings AddExtraArgument(string arg) { _extraArguments.Add(arg); return this; }

    /// <summary>A copy of these settings that later changes to either one leave the other untouched.</summary>
    public SwiftCompilerSettings Clone()
    {
        var copy = (SwiftCompilerSettings)MemberwiseClone();
        copy._frameworkSearchPaths = new List<string>(_frameworkSearchPaths);
        copy._includeSearchPaths = new List<string>(_includeSearchPaths);
        copy._librarySearchPaths = new List<string>(_librarySearchPaths);
        copy._linkedLibraries = new List<string>(_linkedLibraries);
        copy._sourceFiles = new List<string>(_sourceFiles);
        copy._extraArguments = new List<string>(_extraArguments);
        return copy;
    }

    /// <summary>Replaces the input list (Swift sources and objects alike) with <paramref name="paths"/>, in order.</summary>
    public SwiftCompilerSettings ReplaceSourceFiles(IEnumerable<string> paths)
    {
        _sourceFiles = new List<string>(paths);
        return this;
    }

    /// <summary>
    /// Builds the argument string for xcrun swiftc.
    /// </summary>
    public string BuildArguments()
    {
        if (_sourceFiles.Count == 0 && !EmitModule)
            throw new ArgumentException("SwiftCompilerSettings requires at least one source file or -emit-module mode.");

        var args = new List<string>();

        if (EmitLibrary) args.Add("-emit-library");
        if (EmitModule) args.Add("-emit-module");
        if (EnableLibraryEvolution) args.Add("-enable-library-evolution");
        if (EmitModuleInterface) args.Add("-emit-module-interface");

        if (Target != null) { args.Add("-target"); args.Add(Target); }
        if (Sdk != null) { args.Add("-sdk"); args.Add(Sdk); }
        if (ModuleName != null) { args.Add("-module-name"); args.Add(ModuleName); }
        if (OutputPath != null) { args.Add("-o"); args.Add(OutputPath); }
        if (ModulePath != null) { args.Add("-emit-module-path"); args.Add(ModulePath); }
        if (ModuleInterfacePath != null) { args.Add("-emit-module-interface-path"); args.Add(ModuleInterfacePath); }
        if (StrictConcurrency != null) { args.Add($"-strict-concurrency={StrictConcurrency}"); }
        if (SwiftVersion != null) { args.Add("-swift-version"); args.Add(SwiftVersion); }

        if (InstallName != null)
        {
            args.Add("-Xlinker"); args.Add("-install_name");
            args.Add("-Xlinker"); args.Add(InstallName);
        }

        foreach (var path in _frameworkSearchPaths) { args.Add("-F"); args.Add(path); }
        foreach (var path in _includeSearchPaths) { args.Add("-I"); args.Add(path); }
        foreach (var path in _librarySearchPaths) { args.Add("-L"); args.Add(path); }
        foreach (var lib in _linkedLibraries) { args.Add("-l"); args.Add(lib); }

        args.AddRange(_extraArguments);
        args.AddRange(_sourceFiles);

        return ArgumentEscaper.Join(args);
    }
}
