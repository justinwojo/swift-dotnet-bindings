// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

// Reflection JSON is fine in the Nuke host; the unit-test project link-compiles this file
// under its AOT analyzers.
#pragma warning disable IL2026, IL3050

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Nuke.Common.IO;

/// <summary>
/// Typed model for build/baselines/validation-baseline.json.
/// Tracks compile gate results per library for regression detection.
/// </summary>
public record ValidationBaseline
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; init; }
    [JsonPropertyName("git_sha")] public string GitSha { get; init; } = "";

    [JsonPropertyName("compile_gate")]
    public CompileGate Gate { get; init; } = new();

    [JsonPropertyName("skip_metrics")]
    public SkipMetricsBaseline SkipMetrics { get; init; } = new();

    [JsonPropertyName("runtime_tests")]
    public RuntimeTestsBaseline? RuntimeTests { get; init; }

    [JsonPropertyName("unit_tests")]
    public UnitTestsBaseline? UnitTests { get; init; }

    public record CompileGate
    {
        [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; init; }
        [JsonPropertyName("libraries")]
        public IDictionary<string, LibraryResult> Libraries { get; init; }
            = new Dictionary<string, LibraryResult>();
    }

    public record LibraryResult
    {
        [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; init; }
        [JsonPropertyName("withdrawal_policy")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public WithdrawalPolicy? WithdrawalPolicy { get; init; }
        [JsonPropertyName("withdrawal_policy_alternatives")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public WithdrawalPolicy[]? WithdrawalPolicyAlternatives { get; init; }
        [JsonPropertyName("compile")] public string Compile { get; init; } = "unknown";
        [JsonPropertyName("errors")] public int Errors { get; init; }
        [JsonPropertyName("lines")] public int Lines { get; init; }
        [JsonPropertyName("dep_compile")] public string DepCompile { get; init; } = "none";
        [JsonPropertyName("swift_compile")] public string SwiftCompile { get; init; } = "unknown";
    }

    public record RuntimeTestsBaseline
    {
        [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; init; }
        [JsonPropertyName("simulator")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RuntimeTestsPlatformCounts? Simulator { get; init; }

        [JsonPropertyName("device")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RuntimeTestsPlatformCounts? Device { get; init; }

        // Physical-device Mono full-AOT cell (the .NET-for-iOS default runtime, built by
        // `nuke binding-tests --device --mono-aot`). Tracked separately from the NativeAOT
        // "device" key because the two lanes have different skip sets — the runtime-detected
        // Mono skips apply here and the NativeAOT-Release-shaped ones do not — so a shared
        // floor would either under-gate one lane or false-regress the other.
        [JsonPropertyName("device_monoaot")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RuntimeTestsPlatformCounts? DeviceMonoAot { get; init; }

        [JsonPropertyName("macos")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RuntimeTestsPlatformCounts? MacOS { get; init; }

        // Intel/x86_64 macOS-workload cell (run under Rosetta). Tracked separately
        // from the arm64 "macos" key so the auto-update on a green run never
        // overwrites the arm64 floor with the x64 count (or vice versa).
        [JsonPropertyName("macos_x64")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RuntimeTestsPlatformCounts? MacOSX64 { get; init; }

        [JsonPropertyName("maccatalyst")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RuntimeTestsPlatformCounts? MacCatalyst { get; init; }

        [JsonPropertyName("maccatalyst_x64")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RuntimeTestsPlatformCounts? MacCatalystX64 { get; init; }

        [JsonPropertyName("tvos_simulator")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RuntimeTestsPlatformCounts? TvOSSimulator { get; init; }
    }

    public record RuntimeTestsPlatformCounts
    {
        [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; init; }
        [JsonPropertyName("pass")] public int Pass { get; init; }
        [JsonPropertyName("fail")] public int Fail { get; init; }
        [JsonPropertyName("skip")] public int Skip { get; init; }
        [JsonPropertyName("crash")] public int Crash { get; init; }
    }

    /// <summary>
    /// Pass-count floor for the unit-test layer (Finding 28's "unit tests have no baseline at all").
    /// Keyed on <c>Swift.Bindings.Unit.Tests</c> ONLY: <c>Swift.Analyzers.Tests</c> is deliberately
    /// excluded because its reference-pack download fails in the sandbox (environmental — see memory
    /// <c>feedback_analyzer_tests_need_refpack</c>), so flooring it would red the gate spuriously.
    /// </summary>
    public record UnitTestsBaseline
    {
        [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; init; }
        [JsonPropertyName("swift_bindings_unit_pass_floor")]
        public int SwiftBindingsUnitPassFloor { get; init; }
    }

    public record SkipMetricsBaseline
    {
        [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; init; }
        [JsonPropertyName("total_emitted_members")] public int TotalEmittedMembers { get; init; }
        [JsonPropertyName("total_skipped_members")] public int TotalSkippedMembers { get; init; }
        [JsonPropertyName("skip_rate_pct")] public double SkipRatePct { get; init; }
        [JsonPropertyName("skip_reasons")]
        public IDictionary<string, int> SkipReasons { get; init; }
            = new Dictionary<string, int>();

        /// <summary>
        /// Aggregate per-sub-cause counts from <c>SwiftWrapperPostProcessor</c> across all
        /// validated libraries. <c>InternalType</c> and <c>NSInvocation</c> are historical,
        /// schema-compatible buckets that remain zero; compiler recovery owns those failures.
        /// </summary>
        [JsonPropertyName("post_processor_sub_causes")]
        public IDictionary<string, int> PostProcessorSubCauses { get; init; }
            = new Dictionary<string, int>();
    }

    public static ValidationBaseline Load(AbsolutePath path)
    {
        if (!File.Exists(path)) return new();
        var json = File.ReadAllText(path);
        using var document = JsonDocument.Parse(json);
        WithdrawalGate.RejectDuplicateProperties(document.RootElement);
        return JsonSerializer.Deserialize<ValidationBaseline>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException($"Null validation baseline: {path}");
    }

    /// <summary>
    /// The one write format for this file, shared by every writer. The baseline carries
    /// hand-authored withdrawal records whose identities and diagnostics are full of Swift
    /// generic brackets, quotes and non-ASCII opaque-type names; the default encoder's HTML-safe
    /// escaping turned those into <c><</c> runs, so a hand edit and the next automated
    /// write disagreed on every such character. The file is never embedded in HTML.
    /// </summary>
    public static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Writes this baseline to <paramref name="path"/>, changing only the values that differ. The
    /// file has two writers that order keys differently (a promotion edits the JSON tree in place
    /// and appends new keys; this model serializes in declaration order), so reserializing the whole
    /// record for one moved count reordered every library entry. A file that already holds these
    /// values is not written, whatever its layout. Otherwise the existing file keeps its key order, a
    /// new key follows the existing ones, and a key the model no longer writes is dropped. Returns
    /// whether the file changed.
    /// </summary>
    public bool Save(AbsolutePath path)
    {
        JsonNode updated = JsonSerializer.SerializeToNode(this, WriteOptions)!;
        if (File.Exists(path))
        {
            var existing = JsonNode.Parse(File.ReadAllText(path))
                ?? throw new InvalidDataException($"Null validation baseline: {path}");
            if (JsonNode.DeepEquals(existing, updated))
                return false;
            updated = MergePreservingLayout(existing, updated);
        }
        File.WriteAllText(path, updated.ToJsonString(WriteOptions) + Environment.NewLine);
        return true;
    }

    /// <summary>
    /// <paramref name="updated"/>'s content laid out like <paramref name="existing"/>: object keys
    /// in the existing order with new keys after them, array elements merged by position, and any
    /// subtree equal to the existing one taken from it verbatim.
    /// </summary>
    static JsonNode MergePreservingLayout(JsonNode existing, JsonNode updated)
    {
        if (JsonNode.DeepEquals(existing, updated))
            return existing.DeepClone();
        switch (existing, updated)
        {
            case (JsonObject before, JsonObject after):
            {
                var merged = new JsonObject();
                foreach (var (key, value) in before)
                {
                    if (!after.TryGetPropertyValue(key, out var next))
                        continue;
                    merged[key] = value is not null && next is not null ? MergePreservingLayout(value, next) : next?.DeepClone();
                }
                foreach (var (key, value) in after)
                {
                    if (!before.ContainsKey(key))
                        merged[key] = value?.DeepClone();
                }
                return merged;
            }
            case (JsonArray before, JsonArray after):
            {
                var merged = new JsonArray();
                for (var i = 0; i < after.Count; i++)
                    merged.Add(i < before.Count && before[i] is { } value && after[i] is { } next
                        ? MergePreservingLayout(value, next)
                        : after[i]?.DeepClone());
                return merged;
            }
            default:
                return updated.DeepClone();
        }
    }

    /// <summary>
    /// Compares current results against baseline, returns regressions and improvements.
    /// A library "passes" if it compiles standalone (ok/known_errors) OR via dep gate (dep_compile=ok).
    /// Matches the bash regression detector in validate-libraries.sh.
    /// </summary>
    public (IReadOnlyList<string> Regressions, IReadOnlyList<string> Improvements,
            IReadOnlyList<string> Drift) Compare(
        IDictionary<string, LibraryResult> currentResults, bool isFullRun)
    {
        var regressions = new List<string>();
        var improvements = new List<string>();
        var drift = new List<string>();

        foreach (var (name, prev) in Gate.Libraries)
        {
            if (!currentResults.TryGetValue(name, out var curr))
            {
                if (isFullRun)
                    regressions.Add($"{name}: {prev.Compile}(present) -> MISSING");
                continue;
            }

            bool prevOk = prev.Compile is "ok" or "known_errors" || prev.DepCompile == "ok";
            bool currOk = curr.Compile is "ok" or "known_errors" || curr.DepCompile == "ok";

            if (prevOk && !currOk)
                regressions.Add($"{name}: {prev.Compile}({prev.Errors}) -> {curr.Compile}({curr.Errors})");
            else if (!prevOk && currOk)
                improvements.Add($"{name}: {prev.Compile}({prev.Errors}) -> {curr.Compile}({curr.Errors})");
            else if (prevOk && currOk && prev.Errors == 0 && curr.Errors > 0)
                regressions.Add($"{name}: ok(0) -> {curr.Compile}({curr.Errors})");
            else if (prevOk && currOk && prev.Errors > 0 && curr.Errors == 0)
                improvements.Add($"{name}: {prev.Compile}({prev.Errors}) -> ok(0)");

            // Swift wrapper regression
            if (prev.SwiftCompile == "ok" && curr.SwiftCompile == "fail")
                regressions.Add($"{name}: swift:ok -> swift:fail");
            else if (prev.SwiftCompile == "fail" && curr.SwiftCompile == "ok")
                improvements.Add($"{name}: swift:fail -> swift:ok");

            // Line drift (>10% change)
            if (prev.Lines > 0)
            {
                double pct = Math.Abs(curr.Lines - prev.Lines) / (double)prev.Lines * 100;
                if (pct > 10)
                    drift.Add($"{name}: {prev.Lines} -> {curr.Lines} ({pct:F0}%)");
            }
        }

        return (regressions, improvements, drift);
    }
}
