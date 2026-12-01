// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;

namespace BindingsGeneration
{
    /// <summary>
    /// Result of compiling native ARM64 thunk assembly files.
    /// </summary>
    public sealed class NativeThunkCompilationResult
    {
        /// <summary>
        /// Paths to the compiled .o object files.
        /// </summary>
        public required IReadOnlyList<string> ObjectFiles { get; init; }

        /// <summary>
        /// How many of <see cref="ObjectFiles"/> are thunks; the rest are the wrapper identity's data
        /// (<see cref="SwiftWrapperIdentityFormat"/>), which alone is no reason to link a wrapper.
        /// </summary>
        public int ThunkObjectCount { get; init; }

        /// <summary>
        /// Number of assembly files that were compiled.
        /// </summary>
        public int CompiledFileCount => ObjectFiles.Count;
    }

    /// <summary>
    /// Compiles generated ARM64 assembly thunk files (.arm64.s) into object files (.o).
    /// Does NOT link — the resulting .o files are passed to SwiftWrapperCompiler
    /// for linking into the wrapper xcframework binary.
    /// </summary>
    public static class NativeThunkCompiler
    {
        /// <summary>
        /// Compiles all <c>.{arch}.s</c> files in the output directory into .o object files.
        /// Returns null if no matching assembly files exist.
        /// </summary>
        /// <param name="outputDirectory">Directory containing generated <c>.{arch}.s</c> files.</param>
        /// <param name="targetTriple">Target triple (e.g., "arm64-apple-ios17.0-simulator").</param>
        /// <param name="sdkPath">Resolved SDK path from xcrun.</param>
        /// <param name="logger">Logger instance.</param>
        /// <param name="commandRunner">Optional command runner for testing.</param>
        /// <param name="arch">Architecture tag selecting the assembly files to compile ("arm64" or "x86_64").</param>
        /// <param name="includeThunks">False to compile only the wrapper identity (<c>--skip-thunk-compilation</c>).</param>
        public static NativeThunkCompilationResult? CompileThunkObjects(
            string outputDirectory,
            string targetTriple,
            string sdkPath,
            ILogger logger,
            ICommandRunner? commandRunner = null,
            string arch = "arm64",
            bool includeThunks = true)
        {
            var thunkFiles = includeThunks ? CollectAssemblyFiles(outputDirectory, arch) : new List<string>();
            // The wrapper identity holds only data, so its one file links into every architecture's slice.
            var identityFiles = CollectIdentityFiles(outputDirectory);
            var assemblyFiles = thunkFiles.Concat(identityFiles).ToList();
            if (assemblyFiles.Count == 0)
            {
                logger.LogDebug("No .{Arch}.s thunk files found in {Dir} — skipping thunk compilation.", arch, outputDirectory);
                return null;
            }

            commandRunner ??= new SystemCommandRunner();
            var objectFiles = new List<string>();

            logger.LogInformation("Compiling {Count} native thunk assembly file(s)...", assemblyFiles.Count);

            foreach (var asmFile in assemblyFiles)
            {
                var objectFile = Path.ChangeExtension(asmFile, ".o");
                CompileAssemblyFile(asmFile, objectFile, targetTriple, sdkPath, commandRunner, logger);
                objectFiles.Add(objectFile);
            }

            logger.LogInformation("Compiled {Count} thunk object file(s).", objectFiles.Count);

            return new NativeThunkCompilationResult
            {
                ObjectFiles = objectFiles,
                ThunkObjectCount = thunkFiles.Count,
            };
        }

        /// <summary>
        /// Links thunk .o files into a shared library using clang.
        /// Used when there are NO Swift wrapper files (all functions were thunked),
        /// so swiftc cannot be used (it requires at least one .swift input).
        /// </summary>
        /// <param name="objectFiles">Compiled .o files to link.</param>
        /// <param name="outputBinaryPath">Path for the output dylib.</param>
        /// <param name="wrapperModuleName">Module name for the install_name.</param>
        /// <param name="targetTriple">Target triple.</param>
        /// <param name="sdkPath">SDK path.</param>
        /// <param name="commandRunner">Command runner.</param>
        /// <param name="logger">Logger instance.</param>
        /// <param name="frameworkSearchPath">Search path for the original framework.</param>
        /// <param name="originalModuleName">Module name for -framework linking.</param>
        /// <param name="forceLoadBinaries">Static-archive primaries to force-load into the wrapper.</param>
        /// <param name="linkFrameworks">Author-declared system frameworks (--link-framework) to link.</param>
        /// <param name="linkLibraries">Author-declared system libraries (--link-library) to link.</param>
        /// <param name="transitiveFrameworks">
        /// Sibling framework-dependency names (pre-scanned by the caller from the genuine
        /// user-passed <c>--framework-dependency</c> search paths — NOT the internally-injected
        /// XCTest platform path) to emit as <c>-framework</c>. Mirrors the swiftc path's
        /// transitive framework flags (which scan the same raw set) so a thunk-only wrapper that
        /// references a companion framework's symbols carries the matching load commands.
        /// </param>
        /// <param name="transitiveFrameworkSearchPaths">
        /// The raw dependency search-path dirs the caller scanned to produce
        /// <paramref name="transitiveFrameworks"/>. Each is emitted as a <c>-F</c> so the linker
        /// can LOCATE those <c>-framework</c> names — a companion lives in a dep dir, not the
        /// primary source slice's <paramref name="frameworkSearchPath"/>, so without these the
        /// emitted <c>-framework Dep</c> would fail with ld "framework not found". Mirrors the
        /// swiftc path, which emits a <c>-F</c> for every effective dependency search path.
        /// </param>
        /// <param name="forceLoadDependencies">
        /// Library-type dependency xcframeworks (<c>--force-load-dependency</c>) whose static archives are
        /// linked in full rather than lazily, as on the swiftc path.
        /// </param>
        /// <param name="buildLinkFailureHint">
        /// Maps the linker stderr to actionable system-link guidance appended to the failure
        /// message (single source of truth: <c>SwiftWrapperCompiler.BuildSystemLinkDependencyHint</c>),
        /// so an undeclared system-framework/libc++ link failure on this path points at
        /// <c>--link-framework</c>/<c>&lt;SwiftLinkFramework&gt;</c> (or the library-only
        /// <c>--link-library</c>/<c>&lt;SwiftLinkLibrary&gt;</c> form) instead of an opaque wall.
        /// </param>
        internal static void LinkWithClang(
            IReadOnlyList<string> objectFiles,
            string outputBinaryPath,
            string wrapperModuleName,
            string targetTriple,
            string sdkPath,
            ICommandRunner commandRunner,
            ILogger logger,
            string? frameworkSearchPath = null,
            string? originalModuleName = null,
            IReadOnlyList<string>? forceLoadBinaries = null,
            IReadOnlyList<string>? linkFrameworks = null,
            IReadOnlyList<string>? linkLibraries = null,
            IReadOnlyList<string>? transitiveFrameworks = null,
            Func<string, string>? buildLinkFailureHint = null,
            IReadOnlyList<string>? transitiveFrameworkSearchPaths = null,
            IReadOnlyCollection<string>? forceLoadDependencies = null)
        {
            var objectArgs = string.Join(" ", objectFiles.Select(f => $"\"{f}\""));

            // Add framework search path and link against the original framework
            // so the linker can resolve thunk bl instructions targeting Swift symbols.
            // `seenFrameworks` is shared across the primary, transitive, and author-declared
            // `-framework` emissions so a name is never emitted twice (mirrors the swiftc path's
            // single `seenLinkedFrameworks`); seed it with the primary module up front so a
            // declared --link-framework matching the module name does not duplicate it.
            var frameworkFlags = "";
            var seenFrameworks = new HashSet<string>(StringComparer.Ordinal);
            var seenSearchPaths = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(frameworkSearchPath))
            {
                frameworkFlags += $"-F \"{frameworkSearchPath}\" ";
                seenSearchPaths.Add(frameworkSearchPath);
            }
            if (!string.IsNullOrEmpty(originalModuleName))
            {
                // A bare static archive is force-loaded by path below; ld cannot find it as a framework.
                if (!SwiftWrapperCompiler.IsBareLibraryLinkedByPath(forceLoadBinaries))
                    frameworkFlags += $"-framework {originalModuleName} ";
                seenFrameworks.Add(originalModuleName);
            }

            // `-F` for every transitive dependency search-path dir so the linker can LOCATE the
            // `-framework` names emitted below. The companions scanned into transitiveFrameworks
            // live in these dep dirs, NOT the primary source slice's frameworkSearchPath; without
            // a matching `-F`, `-framework Dep` fails with ld "framework not found". Mirrors the
            // swiftc path, which emits `-F` for every effective dependency search path. Emitted
            // unconditionally per dir (an extra `-F` over a dir with no framework is harmless),
            // deduped against the primary path and each other.
            if (transitiveFrameworkSearchPaths != null)
            {
                foreach (var path in transitiveFrameworkSearchPaths)
                {
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    if (seenSearchPaths.Add(path))
                        frameworkFlags += $"-F \"{path}\" ";
                }
            }

            // Mac Catalyst's iOS frameworks live under the SDK's iOSSupport tree, which the sysroot alone
            // does not search; the swiftc path adds the same -F (SwiftWrapperCompiler.InvokeSwiftCompiler).
            var catalystIOSSupportPath = SwiftWrapperCompiler.TryGetMacCatalystIOSSupportFrameworkPath(targetTriple, sdkPath);
            if (catalystIOSSupportPath != null && seenSearchPaths.Add(catalystIOSSupportPath))
                frameworkFlags += $"-F \"{catalystIOSSupportPath}\" ";

            // Transitive `-framework` flags for sibling framework-dependency xcframeworks, scanned
            // by the caller from the genuine user-passed `--framework-dependency` search paths (the
            // same raw set the swiftc path scans, excluding the internally-injected XCTest platform
            // path). A thunk-only wrapper that references a companion framework's symbols needs these
            // load commands just as the swiftc path emits them via transitiveFrameworkLinkerFlags.
            if (transitiveFrameworks != null)
            {
                foreach (var fw in transitiveFrameworks)
                {
                    if (string.IsNullOrWhiteSpace(fw)) continue;
                    var name = fw.Trim();
                    if (seenFrameworks.Add(name))
                        frameworkFlags += $"-framework {name} ";
                }
            }
            // Library-type dependency slices (a bare .a or .dylib) from the same scanned dirs, by path,
            // exactly as the swiftc path links them (DependencyLinkInputs). -Xlinker, not -Wl, because clang splits a
            // -Wl, value at every comma, path included.
            foreach (var library in DependencyLinkInputs.CollectLibraryLinkInputs(transitiveFrameworkSearchPaths, forceLoadDependencies))
                frameworkFlags += library.ForceLoad ? $"-Xlinker -force_load -Xlinker \"{library.Binary}\" " : $"\"{library.Binary}\" ";

            // Gap 2: force-load a static-archive primary so this thunk-only wrapper carries
            // the framework's ObjC classes (a bare `-framework` against a static archive
            // pulls only lazily-referenced members). Same rationale as the swiftc path.
            if (forceLoadBinaries != null)
            {
                foreach (var binary in forceLoadBinaries)
                {
                    if (!string.IsNullOrEmpty(binary) && File.Exists(binary))
                        frameworkFlags += $"-Xlinker -force_load -Xlinker \"{binary}\" ";
                }
            }

            // Author-declared link inputs (--link-framework / --link-library, surfaced by the SDK
            // as <SwiftLinkFramework> / <SwiftLinkLibrary>). A force-loaded static-archive source
            // drags in objects that reference Apple system frameworks (CoreVideo, Metal, OpenGLES,
            // Accelerate, …) and libc++ with no autolink hints, so the author must declare them;
            // here they become real clang `-framework`/`-l` flags so the wrapper dylib carries the
            // matching LC_LOAD_DYLIB load commands. Mirrors InvokeSwiftCompiler's explicitLinkFlags
            // so the thunk-only wrapper (no .swift inputs) gets the same linkage as the swiftc path.
            if (linkFrameworks != null)
            {
                foreach (var fw in linkFrameworks)
                {
                    if (string.IsNullOrWhiteSpace(fw)) continue;
                    var name = fw.Trim();
                    if (seenFrameworks.Add(name))
                        frameworkFlags += $"-framework {name} ";
                }
            }
            var seenLibraries = new HashSet<string>(StringComparer.Ordinal);
            if (linkLibraries != null)
            {
                foreach (var lib in linkLibraries)
                {
                    if (string.IsNullOrWhiteSpace(lib)) continue;
                    // Accept bare names ("c++") or already-prefixed ("-lc++"); normalize to -l<name>.
                    var name = lib.Trim();
                    if (name.StartsWith("-l", StringComparison.Ordinal))
                        name = name.Substring(2);
                    if (name.Length > 0 && seenLibraries.Add(name))
                        frameworkFlags += $"-l{name} ";
                }
            }
            // A static dependency archive's module-map link declarations, as on the swiftc path.
            var dependencyAutolinks = DependencyLinkInputs.CollectStaticArchiveAutolinks(
                transitiveFrameworkSearchPaths, sdkPath, targetTriple);
            foreach (var fw in dependencyAutolinks.Frameworks)
            {
                if (seenFrameworks.Add(fw))
                    frameworkFlags += $"-framework {fw} ";
            }
            foreach (var lib in dependencyAutolinks.Libraries)
            {
                if (seenLibraries.Add(lib))
                    frameworkFlags += $"-l{lib} ";
            }

            // P1: weak-link every OS-resident framework the link loads, exactly as the swiftc path does
            // (OsFrameworkWeakLinking): link, read the load commands back, relink once if any OS framework
            // came out strong, and fail if one still is.
            var weakFrameworks = OsFrameworkWeakLinking.Predict(wrapperModuleName, originalModuleName, frameworkSearchPath, sdkPath);
            string LinkArgs() =>
                $"clang -shared -target {targetTriple} " +
                $"-isysroot \"{sdkPath}\" " +
                $"{frameworkFlags}" +
                OsFrameworkWeakLinking.ClangFlags(weakFrameworks) +
                $"-install_name @rpath/{wrapperModuleName}.framework/{wrapperModuleName} " +
                $"-o \"{outputBinaryPath}\" " +
                objectArgs;

            var args = LinkArgs();
            logger.LogDebug("Invoking: xcrun {Args}", args);

            var (exitCode, stdout, stderr) = commandRunner.Run("xcrun", args, timeoutMs: 60000);

            if (exitCode == 0)
            {
                var (strong, other) = OsFrameworkWeakLinking.StrongOsResident(outputBinaryPath, commandRunner);
                if (other.Count > 0)
                    throw new InvalidOperationException(OsFrameworkWeakLinking.StillStrongMessage(wrapperModuleName, outputBinaryPath, other));
                var missing = strong.Where(f => !weakFrameworks.Contains(f)).ToList();
                if (missing.Count > 0)
                {
                    logger.LogInformation(
                        "Relinking {Wrapper} to weak-link the OS framework(s) it loaded strongly: {Frameworks}",
                        wrapperModuleName, string.Join(", ", missing));
                    weakFrameworks.UnionWith(missing);
                    args = LinkArgs();
                    logger.LogDebug("Relinking: xcrun {Args}", args);
                    (exitCode, stdout, stderr) = commandRunner.Run("xcrun", args, timeoutMs: 60000);
                }
                if (exitCode == 0 && strong.Count > 0)
                {
                    // A load the linker keeps strong (an umbrella re-exporting a restricted library) is
                    // safe only with every import from it weak.
                    var unsafeLoads = OsFrameworkWeakLinking.UnsafeStrongOsResident(outputBinaryPath, sdkPath, commandRunner);
                    if (unsafeLoads.Count > 0)
                        throw new InvalidOperationException(
                            OsFrameworkWeakLinking.StillStrongMessage(wrapperModuleName, outputBinaryPath, unsafeLoads));
                }
                if (exitCode == 0)
                    OsFrameworkWeakLinking.Learn(wrapperModuleName, weakFrameworks);
            }

            if (exitCode != 0)
            {
                // Surface the same actionable system-link guidance the swiftc path emits when an
                // undeclared system framework / libc++ dependency of a force-loaded static archive
                // leaves undefined symbols. Computed on the FULL stderr (before truncation) so a
                // needle past the 2000-char preview boundary is still detected.
                var hint = buildLinkFailureHint?.Invoke(stderr) ?? string.Empty;
                var errorPreview = stderr.Length > 2000 ? stderr.Substring(0, 2000) + "..." : stderr;
                throw new InvalidOperationException(
                    $"Thunk linking failed (exit code {exitCode}): {errorPreview}{hint}");
            }
        }

        /// <summary>
        /// Collects <c>.{arch}.s</c> assembly files from the output directory.
        /// </summary>
        /// <param name="outputDirectory">Directory to search.</param>
        /// <param name="arch">Architecture tag ("arm64" or "x86_64"). Defaults to "arm64".</param>
        internal static List<string> CollectAssemblyFiles(string outputDirectory, string arch = "arm64")
        {
            if (!Directory.Exists(outputDirectory))
                return new List<string>();

            return Directory.GetFiles(outputDirectory, $"*.{arch}.s")
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// Collects the wrapper identity's assembly files (<see cref="SwiftWrapperIdentityFormat.AssemblyFileSuffix"/>)
        /// from the output directory. They are not thunks: <see cref="CollectAssemblyFiles"/> does not return them.
        /// </summary>
        internal static bool IsIdentityObject(string objectFile) =>
            objectFile.EndsWith(Path.ChangeExtension(SwiftWrapperIdentityFormat.AssemblyFileSuffix, ".o"), StringComparison.Ordinal);

        /// <summary>The wrapper identity's assembly files in <paramref name="outputDirectory"/>.</summary>
        internal static List<string> CollectIdentityFiles(string outputDirectory)
        {
            if (!Directory.Exists(outputDirectory))
                return new List<string>();

            return Directory.GetFiles(outputDirectory, "*" + SwiftWrapperIdentityFormat.AssemblyFileSuffix)
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// Compiles a single .arm64.s file to a .o object file using xcrun clang.
        /// </summary>
        private static void CompileAssemblyFile(
            string assemblyFile,
            string objectFile,
            string targetTriple,
            string sdkPath,
            ICommandRunner commandRunner,
            ILogger logger)
        {
            var args = $"clang -c \"{assemblyFile}\" -o \"{objectFile}\" " +
                       $"-target {targetTriple} -isysroot \"{sdkPath}\"";

            logger.LogDebug("Invoking: xcrun {Args}", args);

            var (exitCode, stdout, stderr) = commandRunner.Run("xcrun", args, timeoutMs: 60000);

            if (exitCode != 0)
            {
                var errorPreview = stderr.Length > 2000 ? stderr.Substring(0, 2000) + "..." : stderr;
                throw new InvalidOperationException(
                    $"Thunk assembly compilation failed for '{Path.GetFileName(assemblyFile)}' " +
                    $"(exit code {exitCode}): {errorPreview}");
            }

            logger.LogDebug("Compiled thunk: {Source} -> {Object}",
                Path.GetFileName(assemblyFile), Path.GetFileName(objectFile));
        }
    }
}
