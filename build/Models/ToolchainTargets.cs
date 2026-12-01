// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
/// The targets a toolchain pairing's users build: the managed framework of the profile's .NET
/// major and the Apple platform version of its workload. A gate that builds a consumer, or
/// generates an Apple framework the way the SDK does for a user on that pairing, reads them here
/// instead of hard-coding the .NET 10 + Xcode 26 values.
/// </summary>
/// <remarks>
/// Outside a profile (the unprofiled lane, which is the .NET 10 + Xcode 26.3 pairing) the
/// framework is net10.0 and the platform version is whatever the caller pinned, so that lane
/// keeps its exact arguments. Under a profile the framework comes from the launcher
/// (<c>SWIFT_BINDINGS_MANAGED_FRAMEWORK</c>) and the platform version from the profile's
/// <c>applePlatformVersion</c>: the version of the Apple reference packs the profile's workload
/// installs, the one a consumer on that toolchain targets.
/// </remarks>
public sealed record ToolchainTargets(string? Profile, string ManagedFramework, string? ApplePlatformVersion)
{
    public const string DefaultFramework = "net10.0";
    public const string ProfileVariable = "SWIFT_BINDINGS_TOOLCHAIN_PROFILE";
    public const string FrameworkVariable = "SWIFT_BINDINGS_MANAGED_FRAMEWORK";
    /// <summary>The profile whose pairing the unprofiled lane is (global .NET 10 install, Xcode 26.3).</summary>
    public const string UnprofiledLaneProfile = "net10-xcode26";
    /// <summary>Names the unprofiled lane's pairing for Directory.Build.props; set by Nuke, never by a profile.</summary>
    public const string LaneVariable = "SWIFT_BINDINGS_TOOLCHAIN_LANE";
    /// <summary>The advisory URLs Directory.Build.props turns into NuGetAuditSuppress items.</summary>
    public const string AuditSuppressVariable = "SWIFT_BINDINGS_NUGET_AUDIT_SUPPRESS";

    static readonly Regex AdvisoryPattern = new(@"\Ahttps://github\.com/advisories/GHSA(-[23456789cfghjmpqrvwx]{4}){3}\z");

    static readonly Regex PlatformVersionPattern = new(@"\A[0-9]+\.[0-9]+\z");

    public bool IsProfiled => Profile != null;

    /// <summary>
    /// Resolves the targets of the active lane. <paramref name="readProfile"/> returns the
    /// profile manifest's text (build/toolchains/&lt;profile&gt;.json), or null when it is missing.
    /// </summary>
    public static ToolchainTargets Resolve(string? profile, string? managedFramework, Func<string, string?> readProfile)
    {
        if (string.IsNullOrWhiteSpace(profile))
            return new(null, DefaultFramework, null);
        var framework = string.IsNullOrWhiteSpace(managedFramework) ? DefaultFramework : managedFramework;
        if (framework is not ("net10.0" or "net11.0"))
            throw new InvalidDataException($"Toolchain profile {profile} selects unsupported managed framework '{framework}'.");
        var text = readProfile(profile) ?? throw new InvalidDataException($"Toolchain profile manifest for {profile} is missing.");
        using var document = JsonDocument.Parse(text);
        if (!document.RootElement.TryGetProperty("applePlatformVersion", out var version) ||
            version.ValueKind != JsonValueKind.String || !PlatformVersionPattern.IsMatch(version.GetString() ?? ""))
            throw new InvalidDataException($"Toolchain profile {profile} must declare applePlatformVersion as <major>.<minor>.");
        var declared = document.RootElement.TryGetProperty("managedFramework", out var fw) ? fw.GetString() : DefaultFramework;
        if (declared != framework)
            throw new InvalidDataException($"Toolchain profile {profile} declares {declared} but the launcher selected {framework}.");
        return new(profile, framework, version.GetString());
    }

    public static ToolchainTargets FromEnvironment(string profilesDirectory) => Resolve(
        Environment.GetEnvironmentVariable(ProfileVariable),
        Environment.GetEnvironmentVariable(FrameworkVariable),
        name =>
        {
            var path = Path.Combine(profilesDirectory, name + ".json");
            return File.Exists(path) ? File.ReadAllText(path) : null;
        });

    /// <summary>
    /// The exact advisory URLs a profile manifest suppresses (<c>nugetAuditSuppress</c>), validated
    /// as the profile launcher validates them: each entry is one GitHub advisory URL with a
    /// non-empty reason, and none is listed twice.
    /// </summary>
    public static IReadOnlyList<string> NuGetAuditSuppressions(string manifestJson)
    {
        using var document = JsonDocument.Parse(manifestJson);
        if (!document.RootElement.TryGetProperty("nugetAuditSuppress", out var entries))
            return Array.Empty<string>();
        if (entries.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("nugetAuditSuppress must be a list.");
        var urls = new List<string>();
        foreach (var entry in entries.EnumerateArray())
        {
            var names = entry.ValueKind == JsonValueKind.Object ? entry.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray() : [];
            if (!names.SequenceEqual(["advisory", "reason"])
                || entry.GetProperty("advisory").ValueKind != JsonValueKind.String
                || !AdvisoryPattern.IsMatch(entry.GetProperty("advisory").GetString()!)
                || entry.GetProperty("reason").ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(entry.GetProperty("reason").GetString()))
                throw new InvalidDataException($"Each nugetAuditSuppress entry needs exactly one GitHub advisory URL and a non-empty reason: {entry}");
            urls.Add(entry.GetProperty("advisory").GetString()!);
        }
        if (urls.Distinct(StringComparer.Ordinal).Count() != urls.Count)
            throw new InvalidDataException("nugetAuditSuppress lists an advisory twice.");
        return urls;
    }

    /// <summary>
    /// The audit environment of the unprofiled lane. That lane is the <see cref="UnprofiledLaneProfile"/>
    /// pairing, so its restores meet the same Microsoft packages and carry the same declared
    /// suppressions; the lane variable lets Directory.Build.props honour them, which it refuses for an
    /// advisory list that arrives without a profile or lane. A value of null removes the variable.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> UnprofiledLaneAuditEnvironment(Func<string, string?> readProfile)
    {
        var text = readProfile(UnprofiledLaneProfile)
            ?? throw new InvalidDataException($"Toolchain profile manifest for {UnprofiledLaneProfile} is missing.");
        var advisories = NuGetAuditSuppressions(text);
        return new Dictionary<string, string?>
        {
            [LaneVariable] = UnprofiledLaneProfile,
            [AuditSuppressVariable] = advisories.Count == 0 ? null : string.Join(";", advisories),
        };
    }

    /// <summary>The unversioned consumer TFM for a platform suffix (ios, macos, tvos, maccatalyst).</summary>
    public string ConsumerTfm(string tfmSuffix) => $"{ManagedFramework}-{tfmSuffix}";

    /// <summary>
    /// The copy TFM an Apple-framework binding packed on this pairing carries: the profile's
    /// framework and SDK version (<c>net10.0-ios27.2</c>, <c>net11.0-ios27.2</c>), except that the
    /// Xcode 26 copy, and the unprofiled lane's, is the .NET 10 floor <c>26.0</c>, the label a
    /// versionless .NET 10 library restores. The pack refuses an Apple-framework copy labelled
    /// below its SDK's major (SWIFTBIND137), so a fixture that packs one names this TFM.
    /// </summary>
    public string AppleFrameworkCopyTfm(string tfmSuffix)
    {
        var version = ApplePlatformVersion is { Length: > 0 } v && !v.StartsWith("26.", StringComparison.Ordinal) ? v : "26.0";
        return $"{ManagedFramework}-{tfmSuffix}{version}";
    }

    /// <summary>
    /// Generator arguments that select the managed target of an Apple-framework binding:
    /// the pinned platform version outside a profile, the profile's own version and framework
    /// under one. net10.0 is the generator's default framework, so it is not spelled out.
    /// </summary>
    public IReadOnlyList<string> AppleFrameworkGeneratorArguments(string tfmSuffix, string? pinnedPlatformVersion)
    {
        var version = IsProfiled ? ApplePlatformVersion : pinnedPlatformVersion;
        var arguments = new List<string>();
        if (!string.IsNullOrWhiteSpace(version))
            arguments.Add($"--platform-version {version}");
        if (ManagedFramework != DefaultFramework)
            arguments.Add($"--target-framework {ConsumerTfm(tfmSuffix)}");
        return arguments;
    }
}
