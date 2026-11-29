// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text;
using Microsoft.Extensions.Logging;
using Swift.Runtime;

namespace BindingsGeneration.AppleTypesManifest;

// Emits C# source files for SwiftBindings.Apple from an AppleTypesManifestModel.
//
// Default path: VWT-backed opaque storage. Modeled on the hand-rolled
// `Swift.Runtime/src/Swift/URL.cs` — `sealed class` + `SwiftSafeHandle<T>` + metadata
// accessor P/Invoke + `NativeMemory.Alloc`-backed heap copy in NewFromPayload, with
// Dispose flowing through the safe handle.
//
// Gated path: `[StructLayout(LayoutKind.Sequential)]` emission for frozen trivially-
// copyable types that pass the whitelist gate. See `SequentialLayoutWhitelist.cs`
// and the gate below; refused unless size + alignment have been validated against
// the live SDK via the live-SDK validation pass.
//
// Determinism: the emitter sorts modules + entries and produces byte-identical
// output for the same input. Filenames are `<Module>/<DeclPath joined by '.'>.cs`.
public sealed class AppleTypesCsEmitter
{
    private readonly SequentialLayoutWhitelist _whitelist;
    private readonly ILogger _logger;

    // Files we emitted during this run. Tracked so idempotent regeneration can
    // delete stale files from previous manifest revisions (but only under an
    // explicit "clean" policy owned by the caller, not the emitter).
    public IReadOnlyList<string> EmittedFiles => _emittedFiles;
    private readonly List<string> _emittedFiles = new();

    // Benign skips — entries intentionally omitted because another component owns
    // them (e.g. TypeOwnerRegistry routes `Foundation.Date` to Swift.Runtime). These
    // are NOT errors; the CLI reports their count but does not fail on them.
    public IReadOnlyList<SkippedEntry> SkippedEntries => _skipped;
    private readonly List<SkippedEntry> _skipped = new();

    // Structural skips — entries the emitter refused to emit because the manifest
    // itself is malformed (blank metadata accessor symbol/library, missing accessor,
    // …). The type is silently dropped to keep the run producing partial output for
    // diagnosis, but these MUST fail the command: shipping a manifest that drops
    // types at emit time is exactly the fail-closed case guarded here.
    public IReadOnlyList<SkippedEntry> StructuralSkips => _structuralSkips;
    private readonly List<SkippedEntry> _structuralSkips = new();

    // Whitelist opt-ins that failed the evidence/structural gate. These entries ARE
    // still emitted (via the safe VWT-opaque fallback) so consumers don't lose the
    // type entirely — but the list is non-empty iff the manifest is shipping a
    // broken opt-in, and the CLI must translate that into a non-zero exit so the
    // regression cannot slip into a release build.
    public IReadOnlyList<RefusedWhitelistEntry> RefusedWhitelistEntries => _refused;
    private readonly List<RefusedWhitelistEntry> _refused = new();

    /// <summary>The assembly the emitted files compile into; its transition ledger is named after it.</summary>
    public const string LedgerModule = "SwiftBindings.Apple";

    // The Swift transitions the emitted files contain, with the facts of each, and the emitted
    // sources the ledger reads them back from.
    private readonly List<SwiftTransitionRecord> _transitionRecords = new();
    private readonly List<string> _emittedSources = new();

    /// <summary>
    /// The transition ledger of every file emitted so far: each metadata-accessor import, read back
    /// from the emitted C#, with the accessor's facts.
    /// </summary>
    public SwiftTransitionLedger BuildTransitionLedger() =>
        SwiftTransitionLedger.Build(LedgerModule, _emittedSources, _transitionRecords);

    public sealed record SkippedEntry(string SwiftIdentity, string Reason);
    public sealed record RefusedWhitelistEntry(string SwiftIdentity, string Reason);

    // The runtime contract epoch the supplement's module initializer asserts.
    private readonly int _runtimeContractEpoch;

    /// <param name="whitelist">The sequential-layout opt-ins.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="runtimeContractEpoch">
    /// The runtime contract epoch the module initializer passes to <c>RuntimeContract.AssertCompatible</c>:
    /// that of the runtime version the supplement is packed against. Omitted, it is this generator's
    /// own baked epoch, which is 0 (a development build) in a source build.
    /// </param>
    public AppleTypesCsEmitter(SequentialLayoutWhitelist whitelist, ILogger logger, int? runtimeContractEpoch = null)
    {
        _whitelist = whitelist;
        _logger = logger;
        _runtimeContractEpoch = runtimeContractEpoch ?? ModuleHandler.EmittedRuntimeContractVersion;
    }

    public void Emit(Manifest manifest, string outputDir)
    {
        Directory.CreateDirectory(outputDir);

        var opaqueRegistrations = new List<OpaqueTypeRegistration>();

        foreach (var (moduleName, module) in manifest.Modules)
        {
            foreach (var entry in module.Types.OrderBy(t => t.SwiftIdentity, StringComparer.Ordinal))
            {
                try
                {
                    var registration = EmitEntry(moduleName, entry, outputDir);
                    if (registration is not null)
                        opaqueRegistrations.Add(registration);
                }
                catch (EmitterGateException ex)
                {
                    // A true structural failure (blank metadata accessor, malformed
                    // manifest) — skip the type and record to StructuralSkips so the
                    // CLI fails. Distinct from benign _skipped (Runtime-owned) and
                    // distinct from the whitelist refusal flow in EmitEntry which
                    // emits VWT-opaque instead of skipping.
                    _logger.LogError(
                        "Refusing to emit '{Identity}': {Reason}",
                        entry.SwiftIdentity, ex.Message);
                    _structuralSkips.Add(new SkippedEntry(entry.SwiftIdentity, ex.Message));
                }
            }
        }

        EmitFrameworkResolverRegistration(outputDir, opaqueRegistrations);

        // Beside the C#, not among it: the project compiles only the emitted .cs files.
        var ledger = BuildTransitionLedger();
        ledger.Write(outputDir, LedgerModule, _logger);
        var plans = SwiftCallPlanSet
            .Build(ledger, new SwiftCallPlanner(ledger.Types, SwiftArchitectureModel.Default(UnknownSwiftValueLowering.Instance)));
        plans.Write(outputDir, LedgerModule, _logger);
        // The transition manifest the supplement embeds (its attribute file is among the emitted C#).
        // The metadata accessors route through no bridge, so it names no native image.
        SwiftTransitionManifestWriter.Write(outputDir, LedgerModule,
            SwiftTransitionManifestWriter.Compose(LedgerModule, LedgerModule, library: null, plans.ToJson(), guards: null));
    }

    // Emits a single file with a `[ModuleInitializer]` that validates the Runtime
    // dispatch contract, registers `SwiftFrameworkResolver`, and roots every emitted
    // VWT-opaque supplement type through concrete generic/type references. Without the
    // resolver, bare-name
    // DllImports ("CryptoKit", "ManagedSettings", …) would fail to load because the
    // .NET default resolver can't find them — there's no `.framework/` in the path
    // for the macios linker to expand at build time, and no rpath covers
    // `/System/Library/Frameworks/` by default.
    private void EmitFrameworkResolverRegistration(
        string outputDir,
        IReadOnlyList<OpaqueTypeRegistration> opaqueRegistrations)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated>");
        sb.AppendLine("//   Generated by Swift.Bindings --emit-apple-types-cs.");
        sb.AppendLine("//   Registers SwiftFrameworkResolver so bare library names in");
        sb.AppendLine("//   supplement DllImports (CryptoKit, ManagedSettings, …) resolve to");
        sb.AppendLine("//   system-framework paths at runtime. Bare names are used to avoid");
        sb.AppendLine("//   the macios linker's `.framework/` substring scan from force-adding");
        sb.AppendLine("//   `-framework X` for unused modules (BlastRadius FINDINGS #9).");
        sb.AppendLine("// </auto-generated>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("namespace Swift;");
        sb.AppendLine();
        sb.AppendLine("internal static class AppleSupplementRegistration");
        sb.AppendLine("{");
        sb.AppendLine("#pragma warning disable CA2255 // ModuleInitializer is intentional — supplement needs self-registration");
        sb.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine("#pragma warning restore CA2255");
        sb.AppendLine("    internal static void Initialize()");
        sb.AppendLine("    {");
        sb.AppendLine("        // Fail loudly before best-effort registrations if the loaded Runtime cannot");
        sb.AppendLine("        // speak the dispatch contract this supplement was generated against.");
        sb.AppendLine($"        RuntimeContract.AssertCompatible({_runtimeContractEpoch});");
        sb.AppendLine("        SwiftFrameworkResolver.RegisterForAssembly(typeof(AppleSupplementRegistration).Assembly);");

        foreach (var registration in opaqueRegistrations
            .OrderBy(r => r.CSharpTypeName, StringComparer.Ordinal))
        {
            var factoryAndMetadata =
                $"try {{ global::Swift.Runtime.InteropServices.SwiftMarshal.RegisterSwiftObjectFactory<{registration.CSharpTypeName}>(); " +
                $"global::Swift.Runtime.SwiftObjectHelper<{registration.CSharpTypeName}>.GetTypeMetadata(); }} catch {{ }}";
            var payloadSemantics =
                $"try {{ global::Swift.Runtime.InteropServices.SwiftMarshal.RegisterPayloadSemantics(typeof({registration.CSharpTypeName}), " +
                "global::Swift.Runtime.PayloadConstructionSemantics.Copy); } catch { }";
            var body = factoryAndMetadata + " " + payloadSemantics;
            var guard = BuildIsAvailableCondition(registration.Availability);
            sb.AppendLine(guard is null
                ? $"        {body}"
                : $"        if ({guard}) {{ {body} }}");
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");

        var outputPath = Path.Combine(outputDir, "_AppleSupplementRegistration.cs");
        File.WriteAllText(outputPath, QualifyGenerated(sb.ToString()));
        _emittedFiles.Add(outputPath);
    }

    /// <summary>
    /// Spells every namespace-rooted name from <c>global::</c>. The files carry no usings, so a
    /// member of a projected type can never capture a name the file relies on.
    /// </summary>
    private static string QualifyGenerated(string source)
        => CSharpGlobalQualifier.Qualify(source, CSharpGlobalQualifier.BuildRoots(Array.Empty<string>()));

    private OpaqueTypeRegistration? EmitEntry(string moduleName, TypeEntry entry, string outputDir)
    {
        // TypeOwnerRegistry guard: the supplement must not shadow Runtime-owned canonicals
        // (`Foundation.Date`, `Foundation.URL`, …). The registry is authoritative; if the
        // resolver says Runtime owns a type, skip it regardless of the manifest.
        var owner = TypeOwnerRegistry.Resolve(entry.SwiftIdentity);
        if (owner.Kind == TypeOwnerKind.Runtime)
        {
            _logger.LogInformation(
                "Skipping '{Identity}': owned by SwiftBindings.Runtime per TypeOwnerRegistry.",
                entry.SwiftIdentity);
            _skipped.Add(new SkippedEntry(entry.SwiftIdentity, "owned by SwiftBindings.Runtime"));
            return null;
        }

        if (entry.MetadataAccessor is null)
            throw new EmitterGateException($"no metadata_accessor in manifest entry");
        var accessor = entry.MetadataAccessor;

        // Defense in depth against a manifest that survived schema validation (e.g. hand-
        // edited, or produced by an older builder without the fail-loud check). Emitting
        // a [DllImport(..., EntryPoint = "")] would bind to an arbitrary exported symbol
        // at load time — silent, undetectable runtime corruption.
        if (string.IsNullOrWhiteSpace(entry.MetadataAccessor.Symbol))
            throw new EmitterGateException(
                $"blank metadata_accessor.symbol for '{entry.SwiftIdentity}' — " +
                "manifest is malformed. Regenerate via apple-types-manifest and re-validate.");
        if (string.IsNullOrWhiteSpace(entry.MetadataAccessor.Library))
            throw new EmitterGateException(
                $"blank metadata_accessor.library for '{entry.SwiftIdentity}' — " +
                "manifest is malformed. Regenerate via apple-types-manifest and re-validate.");

        var useSequential = ShouldUseSequentialLayout(entry);

        var source = useSequential
            ? EmitSequentialLayout(moduleName, entry)
            : EmitVwtOpaque(moduleName, entry);

        var relativeDir = moduleName;
        var fileName = string.Join('.', entry.ManagedProjection.DeclarationPath) + ".cs";
        var moduleDir = Path.Combine(outputDir, relativeDir);
        Directory.CreateDirectory(moduleDir);
        var outputPath = Path.Combine(moduleDir, fileName);

        var emitted = QualifyGenerated(source);
        File.WriteAllText(outputPath, emitted);
        _emittedFiles.Add(outputPath);
        _emittedSources.Add(emitted);
        _transitionRecords.Add(new SwiftTransitionRecord
        {
            MethodName = MetadataAccessorMethod,
            EntryPoint = accessor.Symbol,
            Library = ResolveLibraryPath(accessor.Library),
            Facts = SwiftCallFactsBuilder.ForMetadataAccessorSymbol(
                accessor.Symbol, moduleName, entry.SwiftIdentity, AvailabilityFloorsOf(accessor.Availability)),
            Source = SwiftCallFactsSource.Declared,
        });

        return useSequential
            ? null
            : new OpaqueTypeRegistration(GetCSharpTypeName(entry.ManagedProjection), accessor.Availability);
    }

    private static string GetCSharpTypeName(ManagedRef managedProjection)
        => "global::" + managedProjection.Namespace + "." +
            string.Join('.', managedProjection.DeclarationPath);

    private static string? BuildIsAvailableCondition(Availability availability)
    {
        if (availability is null || availability.IsEmpty)
            return null;

        var conditions = new List<string>();
        AddAvailabilityCondition(conditions, "ios", availability.Ios);
        AddAvailabilityCondition(conditions, "maccatalyst", availability.Maccatalyst);
        AddAvailabilityCondition(conditions, "tvos", availability.Tvos);
        AddAvailabilityCondition(conditions, "macos", availability.Macos);
        return conditions.Count == 0 ? "false" : string.Join(" || ", conditions);
    }

    private static void AddAvailabilityCondition(
        ICollection<string> conditions,
        string platform,
        string? version)
    {
        if (version is null)
            return;

        var parts = version.Split('.');
        if (!int.TryParse(parts[0], out var major))
            throw new EmitterGateException($"invalid availability version '{version}'");
        var minor = parts.Length > 1 && int.TryParse(parts[1], out var parsedMinor)
            ? parsedMinor
            : 0;
        var patch = parts.Length > 2 && int.TryParse(parts[2], out var parsedPatch)
            ? parsedPatch
            : 0;

        // The convenience IsIOSVersionAtLeast API intentionally returns true on Mac Catalyst.
        // Generated supplement guards must instead match the exact manifest platform before
        // checking its version, otherwise an ios-only entry can be warmed despite carrying
        // [UnsupportedOSPlatform("maccatalyst")].
        conditions.Add(
            $"(global::System.OperatingSystem.IsOSPlatform(\"{platform}\") && " +
            $"global::System.OperatingSystem.IsOSPlatformVersionAtLeast(\"{platform}\", {major}, {minor}, {patch}))");
    }

    private sealed record OpaqueTypeRegistration(string CSharpTypeName, Availability Availability);

    // The whitelist gate. ALL conditions must hold:
    //   1. `storage_strategy == "sequential"` OR `sequential_layout_whitelisted == true`
    //      in the manifest (either one counts as a request for the sequential path).
    //   2. Swift identity is in the external whitelist file.
    //   3. frozen=true.
    //   4. non-generic (`<` absent from identity).
    //   5. size + alignment both non-null (validated against live SDK).
    //   6. `sequential_layout_evidence` present, with:
    //      - `stored_fields_known` true,
    //      - `copy_destroy_handling` one of "trivial" / "explicit_vwt",
    //      - `roundtrip_validated` true.
    //
    // Refusal semantics: if the manifest *requested* the sequential path but any gate
    // fails, we DO NOT throw and we DO NOT silently ship the sequential layout. Instead
    // we log an error, add the identity to `_refused`, and fall back to the VWT-opaque
    // emission so consumers never lose the type entirely. The CLI then turns a non-empty
    // `_refused` list into a non-zero exit — the whitelist opt-in has to travel with its
    // evidence or the build fails.
    private bool ShouldUseSequentialLayout(TypeEntry entry)
    {
        var requestedSequential =
            string.Equals(entry.StorageStrategy, "sequential", StringComparison.Ordinal)
            || entry.SequentialLayoutWhitelisted;

        if (!requestedSequential)
            return false;

        string? refusalReason = null;

        if (!_whitelist.Contains(entry.SwiftIdentity))
            refusalReason =
                "sequential_layout_whitelisted=true (or storage_strategy=\"sequential\") " +
                "but identity is not in the external sequential-layout-whitelist.json.";
        else if (!entry.Frozen)
            refusalReason = "frozen=false; sequential layout is only permitted for frozen types.";
        else if (entry.SwiftIdentity.Contains('<'))
            refusalReason = "type appears generic; the whitelist path does not support generics.";
        else if (entry.Size is null || entry.Alignment is null)
            refusalReason =
                "size/alignment are null in the manifest; the sequential path requires both " +
                "to be validated against the live Apple SDK.";
        else if (entry.SequentialLayoutEvidence is null)
            refusalReason =
                "sequential_layout_whitelisted=true but sequential_layout_evidence is missing. " +
                "Evidence (stored_fields_known, copy_destroy_handling, roundtrip_validated) " +
                "must travel with the whitelist opt-in.";
        else if (!entry.SequentialLayoutEvidence.StoredFieldsKnown)
            refusalReason = "sequential_layout_evidence.stored_fields_known=false.";
        else if (entry.SequentialLayoutEvidence.CopyDestroyHandling is not ("trivial" or "explicit_vwt"))
            refusalReason =
                $"sequential_layout_evidence.copy_destroy_handling=" +
                $"'{entry.SequentialLayoutEvidence.CopyDestroyHandling}' " +
                "must be one of \"trivial\" or \"explicit_vwt\".";
        else if (!entry.SequentialLayoutEvidence.RoundtripValidated)
            refusalReason = "sequential_layout_evidence.roundtrip_validated=false.";

        if (refusalReason is null)
            return true;

        _logger.LogError(
            "Refused sequential-layout opt-in for '{Identity}' — falling back to VWT-opaque: {Reason}",
            entry.SwiftIdentity, refusalReason);
        _refused.Add(new RefusedWhitelistEntry(entry.SwiftIdentity, refusalReason));
        return false;
    }

    // ---------- VWT-backed opaque path (default) ----------

    private static string EmitVwtOpaque(string moduleName, TypeEntry entry)
    {
        var ns = entry.ManagedProjection.Namespace;
        var path = entry.ManagedProjection.DeclarationPath;
        var leaf = path[^1];
        var outer = path.Take(path.Count - 1).ToList();
        var accessor = entry.MetadataAccessor!;
        var libraryPath = ResolveLibraryPath(accessor.Library);

        var sb = new StringBuilder();
        AppendFileHeader(sb, entry);
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine($"namespace {ns};");
        sb.AppendLine();

        var indent = 0;
        // Emit outer partial struct wrappers. The outer types in the supplement are pure
        // namespace-like containers — they never project a real Swift value themselves.
        foreach (var segment in outer)
        {
            AppendAvailabilityAttributes(sb, accessor.Availability, indent);
            sb.Append(new string(' ', indent * 4));
            sb.AppendLine($"public readonly partial struct {segment}");
            sb.Append(new string(' ', indent * 4));
            sb.AppendLine("{");
            indent++;
        }

        AppendAvailabilityAttributes(sb, accessor.Availability, indent);
        var pad = new string(' ', indent * 4);
        sb.Append(pad); sb.AppendLine($"public sealed partial class {leaf} : ISwiftObject, ISwiftStruct, IDisposable");
        sb.Append(pad); sb.AppendLine("{");
        var bodyPad = new string(' ', (indent + 1) * 4);
        sb.Append(bodyPad); sb.AppendLine($"private SwiftSafeHandle<{leaf}> _payload = SwiftSafeHandle<{leaf}>.Zero;");
        sb.Append(bodyPad); sb.AppendLine("private bool _disposed;");
        sb.Append(bodyPad); sb.AppendLine("private static TypeMetadata? _cachedMetadata;");
        sb.AppendLine();
        sb.Append(bodyPad); sb.AppendLine($"public SwiftSafeHandle<{leaf}> Payload => _payload;");
        sb.AppendLine();
        sb.Append(bodyPad); sb.AppendLine("IntPtr ISwiftObject.SwiftHandle => _payload.DangerousGetHandle();");
        sb.Append(bodyPad); sb.AppendLine(FinalizerSeamEmitter.SuppressPayloadFinalizerLine("_payload", qualifyGc: true));
        sb.AppendLine();
        sb.Append(bodyPad); sb.AppendLine("static TypeMetadata ISwiftObject.GetTypeMetadata()");
        sb.Append(bodyPad); sb.AppendLine("    => _cachedMetadata ??= PInvoke_GetMetadata(TypeMetadataRequest.Complete);");
        sb.AppendLine();
        sb.Append(bodyPad); sb.AppendLine("static ISwiftObject ISwiftObject.NewFromPayload(IntPtr handle)");
        sb.Append(bodyPad); sb.AppendLine("{");
        sb.Append(bodyPad); sb.AppendLine("    var metadata = _cachedMetadata ??= PInvoke_GetMetadata(TypeMetadataRequest.Complete);");
        sb.Append(bodyPad); sb.AppendLine("    unsafe");
        sb.Append(bodyPad); sb.AppendLine("    {");
        sb.Append(bodyPad); sb.AppendLine("        var size = (int)metadata.Size;");
        sb.Append(bodyPad); sb.AppendLine("        var heapCopy = NativeMemory.Alloc((nuint)size);");
        sb.Append(bodyPad); sb.AppendLine("        metadata.ValueWitnessTable->InitializeWithCopy(heapCopy, (void*)handle, metadata);");
        sb.Append(bodyPad); sb.AppendLine($"        return new {leaf}((IntPtr)heapCopy);");
        sb.Append(bodyPad); sb.AppendLine("    }");
        sb.Append(bodyPad); sb.AppendLine("}");
        sb.AppendLine();
        // VWT-opaque supplement types Alloc + InitializeWithCopy a fresh +1 (Copy semantics).
        sb.Append(bodyPad); sb.AppendLine("static global::Swift.Runtime.PayloadConstructionSemantics ISwiftObject.PayloadConstructionSemantics => global::Swift.Runtime.PayloadConstructionSemantics.Copy;");
        sb.AppendLine();
        sb.Append(bodyPad); sb.AppendLine("int ISwiftObject.MarshalToSwift(ref Span<byte> swiftDestSpan)");
        sb.Append(bodyPad); sb.AppendLine("{");
        sb.Append(bodyPad); sb.AppendLine("    var metadata = _cachedMetadata ??= PInvoke_GetMetadata(TypeMetadataRequest.Complete);");
        sb.Append(bodyPad); sb.AppendLine("    if ((int)metadata.Size > swiftDestSpan.Length)");
        sb.Append(bodyPad); sb.AppendLine("        throw new ArgumentException($\"Span size mismatch: expected {(int)metadata.Size}, got {swiftDestSpan.Length}\");");
        sb.Append(bodyPad); sb.AppendLine("    unsafe");
        sb.Append(bodyPad); sb.AppendLine("    {");
        sb.Append(bodyPad); sb.AppendLine("        fixed (void* dest = swiftDestSpan)");
        sb.Append(bodyPad); sb.AppendLine("        {");
        sb.Append(bodyPad); sb.AppendLine("            bool success = false;");
        sb.Append(bodyPad); sb.AppendLine("            _payload.DangerousAddRef(ref success);");
        sb.Append(bodyPad); sb.AppendLine("            try");
        sb.Append(bodyPad); sb.AppendLine("            {");
        sb.Append(bodyPad); sb.AppendLine("                metadata.ValueWitnessTable->InitializeWithCopy(dest, (void*)_payload.DangerousGetHandle(), metadata);");
        sb.Append(bodyPad); sb.AppendLine("                return (int)metadata.Size;");
        sb.Append(bodyPad); sb.AppendLine("            }");
        sb.Append(bodyPad); sb.AppendLine("            finally");
        sb.Append(bodyPad); sb.AppendLine("            {");
        sb.Append(bodyPad); sb.AppendLine("                if (success) _payload.DangerousRelease();");
        sb.Append(bodyPad); sb.AppendLine("            }");
        sb.Append(bodyPad); sb.AppendLine("        }");
        sb.Append(bodyPad); sb.AppendLine("    }");
        sb.Append(bodyPad); sb.AppendLine("}");
        sb.AppendLine();
        sb.Append(bodyPad); sb.AppendLine("static ProtocolConformanceDescriptor ISwiftObject.GetProtocolConformanceDescriptor<TProtocol>()");
        sb.Append(bodyPad); sb.AppendLine($"    => throw new SwiftRuntimeException($\"Protocol conformance not implemented for {leaf} and {{typeof(TProtocol).Name}}\");");
        sb.AppendLine();
        sb.Append(bodyPad); sb.AppendLine($"private {leaf}(IntPtr handle) => _payload = new SwiftSafeHandle<{leaf}>(handle);");
        sb.AppendLine();
        sb.Append(bodyPad); sb.AppendLine(PInvokeEmitHelper.CallConvAttributeLine(PInvokeCallingConvention.Swift));
        sb.Append(bodyPad); sb.AppendLine($"[global::System.Runtime.InteropServices.DllImport(\"{libraryPath}\", EntryPoint = \"{accessor.Symbol}\")]");
        sb.Append(bodyPad); sb.AppendLine($"private static extern TypeMetadata {MetadataAccessorMethod}(TypeMetadataRequest request);");
        sb.AppendLine();
        sb.Append(bodyPad); sb.AppendLine("public void Dispose()");
        sb.Append(bodyPad); sb.AppendLine("{");
        sb.Append(bodyPad); sb.AppendLine("    if (!_disposed)");
        sb.Append(bodyPad); sb.AppendLine("    {");
        sb.Append(bodyPad); sb.AppendLine("        _payload.Dispose();");
        sb.Append(bodyPad); sb.AppendLine("        _disposed = true;");
        sb.Append(bodyPad); sb.AppendLine("    }");
        sb.Append(bodyPad); sb.AppendLine("}");
        sb.Append(pad); sb.AppendLine("}");

        for (var i = outer.Count - 1; i >= 0; i--)
        {
            var closePad = new string(' ', i * 4);
            sb.Append(closePad);
            sb.AppendLine("}");
        }

        return sb.ToString();
    }

    // ---------- Sequential-layout path (whitelist-gated) ----------

    private static string EmitSequentialLayout(string moduleName, TypeEntry entry)
    {
        var ns = entry.ManagedProjection.Namespace;
        var path = entry.ManagedProjection.DeclarationPath;
        var leaf = path[^1];
        var outer = path.Take(path.Count - 1).ToList();
        var accessor = entry.MetadataAccessor!;
        var libraryPath = ResolveLibraryPath(accessor.Library);
        var size = entry.Size!.Value;
        var alignment = entry.Alignment!.Value;

        var sb = new StringBuilder();
        AppendFileHeader(sb, entry);
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine($"namespace {ns};");
        sb.AppendLine();

        var indent = 0;
        foreach (var segment in outer)
        {
            AppendAvailabilityAttributes(sb, accessor.Availability, indent);
            sb.Append(new string(' ', indent * 4));
            sb.AppendLine($"public readonly partial struct {segment}");
            sb.Append(new string(' ', indent * 4));
            sb.AppendLine("{");
            indent++;
        }

        AppendAvailabilityAttributes(sb, accessor.Availability, indent);
        var pad = new string(' ', indent * 4);
        sb.Append(pad); sb.AppendLine($"[global::System.Runtime.InteropServices.StructLayout(global::System.Runtime.InteropServices.LayoutKind.Sequential, Size = {size}, Pack = {alignment})]");
        sb.Append(pad); sb.AppendLine($"public partial struct {leaf}");
        sb.Append(pad); sb.AppendLine("{");
        var bodyPad = new string(' ', (indent + 1) * 4);
        sb.Append(bodyPad); sb.AppendLine("// Opaque inline storage. Real field projection requires structural");
        sb.Append(bodyPad); sb.AppendLine("// ABI information that the current manifest does not carry; the");
        sb.Append(bodyPad); sb.AppendLine("// [StructLayout] Size attribute enforces the ABI footprint so the");
        sb.Append(bodyPad); sb.AppendLine("// struct round-trips through Swift calls by value correctly.");
        sb.AppendLine();
        sb.Append(bodyPad); sb.AppendLine("private static TypeMetadata? _cachedMetadata;");
        sb.AppendLine();
        sb.Append(bodyPad); sb.AppendLine("public static TypeMetadata Metadata => _cachedMetadata ??= PInvoke_GetMetadata(TypeMetadataRequest.Complete);");
        sb.AppendLine();
        sb.Append(bodyPad); sb.AppendLine(PInvokeEmitHelper.CallConvAttributeLine(PInvokeCallingConvention.Swift));
        sb.Append(bodyPad); sb.AppendLine($"[global::System.Runtime.InteropServices.DllImport(\"{libraryPath}\", EntryPoint = \"{accessor.Symbol}\")]");
        sb.Append(bodyPad); sb.AppendLine($"private static extern TypeMetadata {MetadataAccessorMethod}(TypeMetadataRequest request);");
        sb.Append(pad); sb.AppendLine("}");

        for (var i = outer.Count - 1; i >= 0; i--)
        {
            var closePad = new string(' ', i * 4);
            sb.Append(closePad);
            sb.AppendLine("}");
        }

        return sb.ToString();
    }

    // ---------- Shared helpers ----------

    private static void AppendFileHeader(StringBuilder sb, TypeEntry entry)
    {
        sb.AppendLine("// <auto-generated>");
        sb.AppendLine("//   Generated by Swift.Bindings --emit-apple-types-cs.");
        sb.AppendLine("//   Do NOT edit by hand — regenerate from");
        sb.AppendLine("//   src/Swift.Bindings.Sdk/tools/apple-types-manifest/manifest.json.");
        sb.AppendLine($"//   Swift identity: {entry.SwiftIdentity}");
        sb.AppendLine("// </auto-generated>");
        // The C# compiler's `<auto-generated>` heuristic suppresses analyzer warnings but
        // NOT the CS1591 doc-comment warning when GenerateDocumentationFile=true. The
        // supplement treats warnings as errors, so we must explicitly disable CS1591 for
        // generated files — adding XML docs to every emitted Payload/Dispose member would
        // bloat the output without meaningfully documenting the opaque VWT plumbing.
        sb.AppendLine("#pragma warning disable CS1591");
    }

    private static void AppendAvailabilityAttributes(StringBuilder sb, Availability availability, int indent)
    {
        if (availability is null || availability.IsEmpty)
            return;

        var pad = new string(' ', indent * 4);
        AppendOne(sb, pad, "ios", availability.Ios);
        AppendOne(sb, pad, "maccatalyst", availability.Maccatalyst);
        AppendOne(sb, pad, "tvos", availability.Tvos);
        AppendOne(sb, pad, "macos", availability.Macos);
    }

    private static void AppendOne(StringBuilder sb, string pad, string platformToken, string? version)
    {
        if (version is null)
        {
            // Null means "not available on this platform" per the manifest's availability
            // encoding. Emit [UnsupportedOSPlatform] so the C# analyzer rejects consumer
            // code that invokes the type on the missing platform. A non-null minimum is
            // emitted as [SupportedOSPlatform("{platform}{version}")] so CA1416 fires on
            // any call site below that floor.
            sb.AppendLine($"{pad}[UnsupportedOSPlatform(\"{platformToken}\")]");
        }
        else
        {
            // CA1418 rejects a bare major ("ios16"); require "<major>.<minor>". Pad a missing
            // minor with ".0" so the manifest can store the canonical form ("16") while the
            // emitted attribute stays analyzer-clean.
            var normalized = version.Contains('.') ? version : version + ".0";
            sb.AppendLine($"{pad}[SupportedOSPlatform(\"{platformToken}{normalized}\")]");
        }
    }

    // Map manifest `library` module names to the DllImport string the emitter uses.
    //
    // Apple system frameworks emit the BARE library name (e.g. `"CryptoKit"`) rather than
    // an absolute `/System/Library/Frameworks/X.framework/X` path. The reason is the
    // .NET macios linker: `tools/common/Assembly.cs::ComputeLinkerFlags` scans every
    // referenced assembly's ModuleReferences for strings containing `.framework/` and
    // force-adds `-framework X` to the native linker line — regardless of whether the
    // P/Invoke is ever called. That scan is what caused a `Locale.Language`-only consumer
    // to end up linking CryptoKit and ManagedSettings. Bare names don't match the scanner,
    // so no framework is auto-linked.
    //
    // At runtime, `SwiftFrameworkResolver` (registered via a per-assembly ModuleInitializer)
    // maps the bare name to a system-framework search path and dlopens the framework only
    // when a supplement P/Invoke is actually invoked.
    //
    // Swift stdlib paths stay absolute (no `.framework/` substring so they don't trigger
    // the scanner, and they're already canonical dyld paths).
    /// <summary>The name every emitted type gives its metadata-accessor import.</summary>
    private const string MetadataAccessorMethod = "PInvoke_GetMetadata";

    /// <summary>A manifest availability as the call facts spell platform floors.</summary>
    private static ImmutableArray<SwiftAvailabilityFloor> AvailabilityFloorsOf(Availability availability) =>
        new (string Platform, string? Version)[]
        {
            ("iOS", availability.Ios), ("macCatalyst", availability.Maccatalyst), ("macOS", availability.Macos), ("tvOS", availability.Tvos),
        }
        .Where(p => !string.IsNullOrEmpty(p.Version))
        .OrderBy(p => p.Platform, StringComparer.Ordinal)
        .Select(p => new SwiftAvailabilityFloor(p.Platform, p.Version!))
        .ToImmutableArray();

    private static string ResolveLibraryPath(string library)
    {
        return library switch
        {
            "Swift" or "SwiftCore" => "/usr/lib/swift/libswiftCore.dylib",
            "Dispatch" => "/usr/lib/swift/libswiftDispatch.dylib",
            _ => library,
        };
    }

    private sealed class EmitterGateException : Exception
    {
        public EmitterGateException(string message) : base(message) { }
    }
}
