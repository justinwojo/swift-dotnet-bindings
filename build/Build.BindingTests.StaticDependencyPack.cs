// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Build.BindingTests.StaticDependencyPack.cs — opt-in gate for a binding whose dependency is a
// static library, as it is packed and consumed (issue #51).
//
// A static dependency is linked into the binding's wrapper: the wrapper carries the code it uses
// (all of it with ForceLoad), so the binding's package carries the library and the app needs nothing
// else for it. Anything else that ships the same library into the app is a second copy, with its own
// Objective-C classes and its own static state. This leg proves the SDK's side of that on the iOS
// Simulator, with the --static-dependency-force-load fixture (a static Swift framework reading a
// registry whose components register from static initializers, plus a SwiftUI bridge):
//
//   pack       the binding declares the library as a SwiftFrameworkDependency with ForceLoad and no
//              PackageId/PackageVersion. It packs (no SWIFTBIND040), its nuspec depends on nothing but
//              SwiftBindings packages, and it ships neither the library nor the static primary.
//   package    an app with one PackageReference to the binding: every archive and primary global is
//              defined by exactly one image, the bundle carries no copy of the archive, and on the
//              simulator every component registers exactly once. The app also references a package
//              that is no binding but is laid out like Microsoft.Maui.Core (lib/<platform tfm>/, an
//              ordinary buildTransitive/<platform tfm>/<id>.props, a native/<platform tfm>/ folder),
//              which SwiftBindings.Runtime's copy check must leave alone (no SWIFTBIND136).
//   projectref the same with a ProjectReference to the binding project, whose natives reach the app
//              through GetNativeManifest (the static dependency is listed there with Kind=Framework;
//              the checks prove that entry inert).
//   controls   a classic Objective-C binding project that ships the same library from its directory
//              (the issue's MediaPipeTasksCommon shape, whose PackageId differs from its file name):
//              a binding that only references it fails early with SWIFTBIND146; one that also declares
//              the library builds, with SWIFTBIND147 naming the second copy and no SWIFTBIND081; and an
//              app consuming both packages is caught by the single-copy checks (a symbol in two
//              images, components registered twice), so those checks can fail.
//
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using Nuke.Common;
using Nuke.Common.IO;
using Serilog;

partial class Build
{
    [Parameter("Opt-in: pack a binding whose static library dependency is declared with no owning package, consume it as a PackageReference and as a ProjectReference on the iOS Simulator, and require one copy of the library with every static initializer run once; includes the SWIFTBIND146/147 controls. Never part of the default run or --compile-only.")]
    readonly bool StaticDependencyPack;

    const string StaticPackVersion = "0.0.0-staticpack";
    const string StaticPackBindingId = "SbFlPack.Binding";
    const string StaticPackClassicId = "SbFlPack.Classic";
    const string StaticPackClassicProject = "SbFlClassic";
    const string StaticPackForeignId = "SbFlPack.Foreign";
    // Prerelease: the package depends on the prerelease SwiftBindings feed (NU5104 otherwise).
    const string StaticPackFixtureVersion = "1.0.0-staticpack";

    string StaticPackLaneVersion => MixedPackageLaneVersion(StaticPackVersion, RuntimeLane);
    string StaticPackLaneAppleVersion => MixedPackageAppleVersion("staticpack", RuntimeLane);
    AbsolutePath StaticPackScratch => RootDirectory / "artifacts" / ("static-dependency-pack" + MixedPackageLaneSuffix(RuntimeLane));

    void RunStaticDependencyPackLeg()
    {
        Log.Information("====================================================");
        Log.Information(" BindingTests — static library dependency, packed and consumed");
        Log.Information("====================================================");
        EnsureGeneratorBuilt();

        var scratch = StaticPackScratch;
        if (Directory.Exists(scratch)) scratch.DeleteDirectory();
        var nupkgDir = scratch / "packages";
        var fixtureFeed = scratch / "fixture-packages";
        nupkgDir.CreateDirectory();
        fixtureFeed.CreateDirectory();

        using var scope = new VersionScope(StaticPackLaneVersion, RootDirectory, StaticPackLaneAppleVersion);
        BuildSdkDirectFeed(nupkgDir, scope, "static-dependency-pack", StaticPackLaneVersion, StaticPackLaneAppleVersion);
        ClearStaticPackFixtureCache();
        File.WriteAllText(scratch / "NuGet.config", MixedPackNuGetConfig(nupkgDir, fixtureFeed, "SbFlPack.*"));

        var registry = BuildForceLoadRegistryXcframework(scratch / "build" / "registry");
        var primary = BuildForceLoadPrimaryXcframework(scratch / "build" / "primary", registry);
        var platform = new ForceLoadPlatform(OnDevice: false, MonoAot: false);
        var failures = new List<string>();
        var receipt = new List<string>();

        // ── pack ──
        var bindingDir = scratch / "binding";
        bindingDir.CreateDirectory();
        WriteStaticPackBindingProject(bindingDir, "SbFlPackBinding", StaticPackBindingId, primary,
            $"""<SwiftFrameworkDependency Include="{registry}" ForceLoad="true" />""", projectReference: null);
        var pack = RunStaticPackDotnet(bindingDir, $"pack SbFlPackBinding.csproj -c Release -o \"{fixtureFeed}\" -nologo");
        if (pack.ExitCode != 0)
            Assert.Fail($"--static-dependency-pack: the binding with a static dependency and no owning package did not pack (exit {pack.ExitCode}).\n{Tail(pack.Output)}");
        if (pack.Output.Contains("SWIFTBIND040", StringComparison.Ordinal))
            failures.Add("pack: SWIFTBIND040 was reported for a static dependency, which needs no owning package.");
        var nupkg = fixtureFeed / $"{StaticPackBindingId}.{StaticPackFixtureVersion}.nupkg";
        failures.AddRange(StaticPackNupkgFailures(nupkg));
        receipt.Add($"pack: {nupkg.Name} {new FileInfo(nupkg).Length} bytes, dependencies=[{string.Join(",", NuspecDependencies(nupkg))}]");

        // ── package and projectref consumers ──
        var foreignDir = scratch / "foreign";
        var foreignLib = PackStaticPackForeignPackage(foreignDir, fixtureFeed);
        var packageApp = BuildStaticPackConsumer(scratch / "package-app", "SbFlPackageApp", "com.swiftbindings.staticpack.package",
            $"""
                <PackageReference Include="{StaticPackBindingId}" Version="{StaticPackFixtureVersion}" />
                    <PackageReference Include="{StaticPackForeignId}" Version="{StaticPackFixtureVersion}" />
            """, registry, primary, platform);
        // The foreign package reached the copy check only if NuGet selected its lib/ assembly as a compile asset of the app.
        var foreignResolved = StaticPackCompileAssets(packageApp.AppDir / "obj" / "project.assets.json", StaticPackForeignId).Contains(foreignLib);
        if (!foreignResolved)
            failures.Add($"package: the app did not compile against {StaticPackForeignId}'s {foreignLib}, so the copy check never saw the foreign package.");
        receipt.Add($"package: {StaticPackForeignId} ({foreignLib}, buildTransitive/{RuntimeLane.Framework}-windows10.0.17763.0/{StaticPackForeignId}.props) "
                    + (foreignResolved ? "resolved, no SWIFTBIND136" : "NOT a compile asset of the app"));
        var projectApp = BuildStaticPackConsumer(scratch / "projectref-app", "SbFlProjectRefApp", "com.swiftbindings.staticpack.projectref",
            $"""<ProjectReference Include="{bindingDir / "SbFlPackBinding.csproj"}" />""", registry, primary, platform);

        // ── controls: a classic Objective-C binding of the same library ──
        var classicDir = scratch / "classic";
        var classicRegistry = WriteStaticPackClassicProject(classicDir, registry);
        var classicPack = RunStaticPackDotnet(classicDir, $"pack {StaticPackClassicProject}.csproj -c Release -o \"{fixtureFeed}\" -nologo");
        if (classicPack.ExitCode != 0)
            Assert.Fail($"--static-dependency-pack: the classic binding control did not pack (exit {classicPack.ExitCode}).\n{Tail(classicPack.Output)}");

        var onlyReference = scratch / "control-146";
        onlyReference.CreateDirectory();
        WriteStaticPackBindingProject(onlyReference, "SbFlRefOnly", "SbFlPack.RefOnly", primary, dependencyItem: "",
            projectReference: classicDir / $"{StaticPackClassicProject}.csproj");
        var refOnly = RunStaticPackDotnet(onlyReference, "build SbFlRefOnly.csproj -nologo");
        receipt.Add($"control-146: exit={refOnly.ExitCode} SWIFTBIND146={refOnly.Output.Contains("SWIFTBIND146", StringComparison.Ordinal)}");
        if (refOnly.ExitCode == 0 || !refOnly.Output.Contains("error SWIFTBIND146", StringComparison.Ordinal))
            failures.Add($"control-146: a binding whose only route to the static library is a ProjectReference to the classic binding must fail with SWIFTBIND146 (exit {refOnly.ExitCode}).\n{Tail(refOnly.Output)}");
        else if (refOnly.Output.Contains("Undefined symbols", StringComparison.Ordinal) || refOnly.Output.Contains("SWIFTBIND051", StringComparison.Ordinal))
            failures.Add("control-146: the build reached the wrapper link before failing; SWIFTBIND146 must stop it before generation.");

        var both = scratch / "control-147";
        both.CreateDirectory();
        WriteStaticPackBindingProject(both, "SbFlBoth", "SbFlPack.Both", primary,
            $"""<SwiftFrameworkDependency Include="{classicRegistry}" ForceLoad="true" PackageId="{StaticPackClassicId}" PackageVersion="{StaticPackFixtureVersion}" />""",
            projectReference: classicDir / $"{StaticPackClassicProject}.csproj");
        var bothBuild = RunStaticPackDotnet(both, "build SbFlBoth.csproj -nologo");
        receipt.Add($"control-147: exit={bothBuild.ExitCode} SWIFTBIND147={bothBuild.Output.Contains("SWIFTBIND147", StringComparison.Ordinal)} SWIFTBIND081={bothBuild.Output.Contains("SWIFTBIND081", StringComparison.Ordinal)}");
        if (bothBuild.ExitCode != 0)
            failures.Add($"control-147: declaring the library and keeping the ProjectReference must build (exit {bothBuild.ExitCode}).\n{Tail(bothBuild.Output)}");
        if (!bothBuild.Output.Contains($"warning SWIFTBIND147", StringComparison.Ordinal)
            || !bothBuild.Output.Split('\n').Any(l => l.Contains("warning SWIFTBIND147", StringComparison.Ordinal)
                                                   && l.Contains($"{StaticPackClassicProject}.dll'", StringComparison.Ordinal)))
            failures.Add($"control-147: no SWIFTBIND147 naming {StaticPackClassicProject}.dll as a second carrier of the static library.\n{Tail(bothBuild.Output)}");
        if (bothBuild.Output.Contains("SWIFTBIND081", StringComparison.Ordinal))
            failures.Add($"control-147: SWIFTBIND081 fired although the ProjectReference's PackageId ({StaticPackClassicId}, file {StaticPackClassicProject}.csproj) is the declared one.");

        var duplicateApp = BuildStaticPackConsumer(scratch / "duplicate-app", "SbFlDuplicateApp", "com.swiftbindings.staticpack.duplicate",
            $"""
                <PackageReference Include="{StaticPackBindingId}" Version="{StaticPackFixtureVersion}" />
                    <PackageReference Include="{StaticPackClassicId}" Version="{StaticPackFixtureVersion}" />
            """, registry, primary, platform);

        // ── run ──
        var expected = string.Join(",", ForceLoadComponents.OrderBy(c => c, StringComparer.Ordinal));
        foreach (var app in new[] { packageApp, projectApp })
        {
            failures.AddRange(app.Failures.Select(f => $"{app.Label}: {f}"));
            var (registered, registrations, runFailures) = RunStaticPackConsumer(app);
            failures.AddRange(runFailures.Select(f => $"{app.Label}: {f}"));
            if (registered is not null && registered != expected)
                failures.Add($"{app.Label}: the wrapper's registry holds [{registered}], expected [{expected}].");
            receipt.Add($"{app.Label}: registered=[{registered ?? "<not run>"}] registrations=[{registrations ?? "<not run>"}] wrapper={app.WrapperBytes} bytes structural={(app.Failures.Count == 0 ? "ok" : "FAILED")}");
        }

        // The duplicate control must be caught both structurally and at runtime.
        var (dupRegistered, dupRegistrations, dupRunFailures) = RunStaticPackConsumer(duplicateApp);
        receipt.Add($"{duplicateApp.Label}: registrations=[{dupRegistrations ?? "<not run>"}] structural-findings={duplicateApp.Failures.Count} runtime-findings={dupRunFailures.Count}");
        if (!duplicateApp.Failures.Any(f => f.Contains("images (", StringComparison.Ordinal)))
            failures.Add($"{duplicateApp.Label}: an app carrying the binding and the classic package defines no archive symbol in two images; the single-copy check cannot see a second copy.");
        if (dupRegistered is null || !dupRunFailures.Any(f => f.Contains("registered 2 time(s)", StringComparison.Ordinal)))
            failures.Add($"{duplicateApp.Label}: the runtime check did not report a component registered twice ({string.Join("; ", dupRunFailures)}).");

        File.WriteAllText(scratch / "receipt.txt", string.Join(Environment.NewLine, receipt) + Environment.NewLine);
        Log.Information("--static-dependency-pack receipt:{NewLine}{Receipt}", Environment.NewLine, string.Join(Environment.NewLine, receipt));
        if (failures.Count > 0)
            Assert.Fail("--static-dependency-pack:" + Environment.NewLine + string.Join(Environment.NewLine, failures));

        foreach (var dir in new[] { bindingDir, packageApp.AppDir, projectApp.AppDir, duplicateApp.AppDir, classicDir, onlyReference, both, foreignDir })
            foreach (var output in new[] { dir / "bin", dir / "obj" })
                if (Directory.Exists(output)) output.DeleteDirectory();
        nupkgDir.DeleteDirectory();
        Log.Information("--static-dependency-pack OK — the package carries the static library once, its consumers hold one copy and register each component once, and the controls fail as designed");
    }

    /// <summary>
    /// Packs <see cref="StaticPackForeignId"/> into <paramref name="feed"/>: a package that is no SwiftBindings
    /// binding but is laid out like Microsoft.Maui.Core 10.0.110 (issue #51), with its assembly under a
    /// platform-versioned <c>lib/</c> folder, an ordinary per-TFM props file named for the package under a
    /// platform-versioned <c>buildTransitive/</c> folder no iOS build selects, and a <c>native/</c> folder
    /// of a platform-versioned TFM. Returns the assembly's path in the package (<c>lib/&lt;tfm&gt;/&lt;name&gt;.dll</c>).
    /// </summary>
    string PackStaticPackForeignPackage(AbsolutePath dir, AbsolutePath feed)
    {
        dir.CreateDirectory();
        var libTfm = $"{RuntimeLane.Framework}-ios26.0";
        var windowsTfm = $"{RuntimeLane.Framework}-windows10.0.17763.0";
        File.WriteAllText(dir / "Foreign.cs", "namespace SbFlForeign { public static class Marker { public static int Value => 51; } }\n");
        File.WriteAllText(dir / "foreign.props", "<Project><PropertyGroup><SbFlForeignWindows>true</SbFlForeignWindows></PropertyGroup></Project>\n");
        File.WriteAllText(dir / "README.txt", "A native/ folder of a package that is no SwiftBindings binding.\n");
        File.WriteAllText(dir / "SbFlForeign.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>{RuntimeLane.Framework}</TargetFramework>
                <PackageId>{StaticPackForeignId}</PackageId>
                <Version>{StaticPackFixtureVersion}</Version>
                <Authors>SwiftBindings</Authors>
                <Description>A package laid out like Microsoft.Maui.Core, for the copy check.</Description>
                <IncludeBuildOutput>false</IncludeBuildOutput>
                <NoWarn>$(NoWarn);NU5100;NU5128;NU5130</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <None Include="foreign.props" Pack="true" PackagePath="buildTransitive/{windowsTfm}/{StaticPackForeignId}.props" />
                <None Include="README.txt" Pack="true" PackagePath="native/{libTfm}/README.txt" />
              </ItemGroup>
              <Target Name="_SbFlForeignLib" BeforeTargets="_GetPackageFiles" DependsOnTargets="Build">
                <ItemGroup>
                  <None Include="$(TargetPath)" Pack="true" PackagePath="lib/{libTfm}/" />
                </ItemGroup>
              </Target>
            </Project>
            """);
        var pack = RunStaticPackDotnet(dir, $"pack SbFlForeign.csproj -c Release -o \"{feed}\" -nologo");
        if (pack.ExitCode != 0)
            Assert.Fail($"--static-dependency-pack: the foreign fixture package did not pack (exit {pack.ExitCode}).\n{Tail(pack.Output)}");
        var nupkg = feed / $"{StaticPackForeignId}.{StaticPackFixtureVersion}.nupkg";
        using var zip = ZipFile.OpenRead(nupkg);
        var entries = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
        var lib = $"lib/{libTfm}/SbFlForeign.dll";
        foreach (var expected in new[] { lib, $"buildTransitive/{windowsTfm}/{StaticPackForeignId}.props", $"native/{libTfm}/README.txt" })
            if (!entries.Contains(expected))
                Assert.Fail($"--static-dependency-pack: the foreign fixture package lacks {expected} ({string.Join(", ", entries.Order(StringComparer.Ordinal))}).");
        return lib;
    }

    /// <summary>The compile assets NuGet selected for <paramref name="packageId"/> in any target of the restore at <paramref name="assetsFile"/>.</summary>
    static HashSet<string> StaticPackCompileAssets(AbsolutePath assetsFile, string packageId)
    {
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(assetsFile));
        var assets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in document.RootElement.GetProperty("targets").EnumerateObject())
            foreach (var library in target.Value.EnumerateObject())
                if (library.Name.StartsWith(packageId + "/", StringComparison.OrdinalIgnoreCase)
                    && library.Value.TryGetProperty("compile", out var compile))
                    foreach (var asset in compile.EnumerateObject())
                        assets.Add(asset.Name);
        return assets;
    }

    sealed record StaticPackApp(string Label, AbsolutePath AppDir, string AppName, AbsolutePath AppPath, string BundleId,
        long WrapperBytes, IReadOnlyList<string> Failures);

    StaticPackApp BuildStaticPackConsumer(AbsolutePath appDir, string appName, string bundleId, string references,
        AbsolutePath registry, AbsolutePath primary, ForceLoadPlatform platform)
    {
        appDir.CreateDirectory();
        File.WriteAllText(appDir / $"{appName}.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>{RuntimeLane.Framework}-ios</TargetFramework>
                <RuntimeIdentifier>{platform.Rid}</RuntimeIdentifier>
                {MixedConsumerRuntimeProperties(RuntimeLane, platform.OnDevice, platform.MonoAot)}
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <ApplicationId>{bundleId}</ApplicationId>
                <ApplicationDisplayVersion>1.0</ApplicationDisplayVersion>
                <ApplicationVersion>1</ApplicationVersion>
                <SupportedOSPlatformVersion>15.0</SupportedOSPlatformVersion>
                <MtouchLink>None</MtouchLink>
                <NoWarn>$(NoWarn);CA1416;CA1422</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <None Include="Info.plist" />
                {references}
              </ItemGroup>
            </Project>
            """);
        WriteForceLoadAppSources(appDir, appName);
        var label = appName;
        var appPath = BuildPackageConsumer(appDir, appName, platform.OnDevice, "--static-dependency-pack", label, rid: platform.Rid);

        var wrapperName = $"{ForceLoadModule}SwiftBindings";
        var wrapperBinary = appPath / "Frameworks" / $"{wrapperName}.framework" / wrapperName;
        var bridgeBinary = appPath / "Frameworks" / $"{ForceLoadModule}Bridge.framework" / $"{ForceLoadModule}Bridge";
        if (!File.Exists(wrapperBinary) || !File.Exists(bridgeBinary))
            Assert.Fail($"--static-dependency-pack: the {label} app embeds no wrapper ({wrapperBinary}) or no SwiftUI bridge ({bridgeBinary}).");
        var failures = ForceLoadSingleCarrierFailures(registry, primary, platform.SliceId, forceLoad: true,
            new[] { ("app executable", appPath / appName), ("wrapper", wrapperBinary), ("bridge", bridgeBinary) },
            wrapperName).ToList();
        // No copy of the archive or of the static primary rides in the bundle as a file of its own.
        foreach (var entry in Directory.EnumerateFileSystemEntries(appPath, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(entry);
            if (name.EndsWith(".a", StringComparison.Ordinal) || name.StartsWith(ForceLoadRegistry, StringComparison.Ordinal)
                || name == $"{ForceLoadModule}.framework")
                failures.Add($"the bundle carries {Path.GetRelativePath(appPath, entry)}, a copy of the static library or primary outside the wrapper.");
        }
        return new StaticPackApp(label, appDir, appName, appPath, bundleId, new FileInfo(wrapperBinary).Length, failures);
    }

    (string? Registered, string? Registrations, List<string> Failures) RunStaticPackConsumer(StaticPackApp app)
    {
        var failures = new List<string>();
        LaunchResult result;
        try
        {
            result = LaunchPackageConsumer(app.AppPath, app.AppName, app.BundleId, onDevice: false,
                "--static-dependency-pack", app.Label, []);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Nuke.Common.Tooling.ProcessException)
        {
            failures.Add($"could not deploy or launch the app: {ex.Message}");
            return (null, null, failures);
        }
        Log.Information("=== CONSUMER OUTPUT ({Label}) ==={NewLine}{Output}", app.Label, Environment.NewLine, result.Output);
        if (RuntimeLane.IsNet11)
        {
            try { AssertLiveRuntimeLane(result, false); }
            catch (InvalidOperationException ex) { failures.Add(ex.Message); }
        }
        else if (ForceLoadNet10FlavorProblem(result.Output, new ForceLoadPlatform(false, false)) is { } flavor)
            failures.Add(flavor);
        if (result.Result != TestResult.Success)
        {
            failures.Add($"the app did not report TEST SUCCESS (result={result.Result}).\n{result.Output}");
            return (null, null, failures);
        }
        var (registered, registrations) = ParseForceLoadOutput(result.Output, app.Label, forceLoad: true, failures);
        return (registered, registrations, failures);
    }

    // The pack half: only SwiftBindings dependencies (no owning package for the static library), the
    // wrapper shipped, and neither the static library nor the static primary shipped beside it.
    static IEnumerable<string> StaticPackNupkgFailures(AbsolutePath nupkg)
    {
        if (!File.Exists(nupkg))
        {
            yield return $"pack: {nupkg} was not produced.";
            yield break;
        }
        foreach (var id in NuspecDependencies(nupkg).Where(id => !id.StartsWith("SwiftBindings.", StringComparison.Ordinal)))
            yield return $"pack: the nuspec depends on '{id}'; a static dependency's code is in the wrapper and needs no owning package.";
        using var zip = ZipFile.OpenRead(nupkg);
        var entries = zip.Entries.Select(e => e.FullName).ToList();
        if (!entries.Any(e => e.Contains($"{ForceLoadModule}SwiftBindings.xcframework/", StringComparison.Ordinal)))
            yield return $"pack: the package ships no {ForceLoadModule}SwiftBindings.xcframework.";
        foreach (var entry in entries.Where(e => e.Contains(ForceLoadRegistry, StringComparison.Ordinal)
                     || e.Contains($"{ForceLoadModule}.xcframework/", StringComparison.Ordinal)
                     || e.EndsWith(".a", StringComparison.Ordinal)))
            yield return $"pack: the package ships {entry}; the wrapper already carries that static code.";
    }

    static IReadOnlyList<string> NuspecDependencies(AbsolutePath nupkg)
    {
        if (!File.Exists(nupkg))
            return Array.Empty<string>();
        using var zip = ZipFile.OpenRead(nupkg);
        var nuspec = zip.Entries.Single(e => e.FullName.EndsWith(".nuspec", StringComparison.Ordinal));
        using var stream = nuspec.Open();
        var document = XDocument.Load(stream);
        return document.Descendants().Where(e => e.Name.LocalName == "dependency")
            .Select(e => (string?)e.Attribute("id") ?? "").Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
    }

    void WriteStaticPackBindingProject(AbsolutePath dir, string projectName, string packageId, AbsolutePath primary,
        string dependencyItem, AbsolutePath? projectReference)
    {
        var reference = projectReference is null ? "" : $"""<ProjectReference Include="{projectReference}" />""";
        File.WriteAllText(dir / $"{projectName}.csproj", $"""
            <Project Sdk="SwiftBindings.Sdk/{StaticPackLaneVersion}">
              <PropertyGroup>
                <TargetFramework>{RuntimeLane.Framework}-ios</TargetFramework>
                <PackageId>{packageId}</PackageId>
                <PackageVersion>{StaticPackFixtureVersion}</PackageVersion>
                <NoWarn>$(NoWarn);CA1416;CA1422;CS0649;CS0114;CS8604</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <SwiftFramework Include="{primary}" />
                {dependencyItem}
                {reference}
              </ItemGroup>
            </Project>
            """);
    }

    // A classic .NET Objective-C binding of the registry: the library sits in the project directory and
    // is force-loaded into whatever app references it, and the project's PackageId is not its file name.
    AbsolutePath WriteStaticPackClassicProject(AbsolutePath dir, AbsolutePath registry)
    {
        dir.CreateDirectory();
        var local = dir / registry.Name;
        CopyDirectory(registry, local);
        File.WriteAllText(dir / $"{StaticPackClassicProject}.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>{RuntimeLane.Framework}-ios</TargetFramework>
                <IsBindingProject>true</IsBindingProject>
                <PackageId>{StaticPackClassicId}</PackageId>
                <PackageVersion>{StaticPackFixtureVersion}</PackageVersion>
                <Nullable>disable</Nullable>
              </PropertyGroup>
              <ItemGroup>
                <ObjcBindingApiDefinition Include="ApiDefinition.cs" />
                <NativeReference Include="{registry.Name}">
                  <Kind>Static</Kind>
                  <SmartLink>False</SmartLink>
                  <ForceLoad>True</ForceLoad>
                  <Frameworks>Foundation</Frameworks>
                </NativeReference>
                <None Remove="*.xcframework/**/*" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(dir / "ApiDefinition.cs", $$"""
            using Foundation;

            namespace {{StaticPackClassicProject}}
            {
                [BaseType(typeof(NSObject))]
                interface {{ForceLoadObjCClass}}
                {
                }
            }
            """);
        return local;
    }

    static void CopyDirectory(AbsolutePath source, AbsolutePath destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    static void ClearStaticPackFixtureCache()
    {
        var cache = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        foreach (var id in new[] { StaticPackBindingId, StaticPackClassicId, StaticPackForeignId })
        {
            var dir = Path.Combine(cache, id.ToLowerInvariant(), StaticPackFixtureVersion);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    static (int ExitCode, string Output) RunStaticPackDotnet(AbsolutePath workingDirectory, string arguments)
    {
        Log.Information("  dotnet {Arguments}  (in {Dir})", arguments, workingDirectory);
        var info = new ProcessStartInfo("dotnet", arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(info)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var output = stdout + stderr.Result;
        File.WriteAllText(workingDirectory / $"dotnet-{arguments.Split(' ')[0]}.log", output);
        return (process.ExitCode, output);
    }

    static string Tail(string output) =>
        string.Join(Environment.NewLine, output.Split('\n').Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)
            || l.Contains("warning SWIFTBIND", StringComparison.Ordinal)).Take(40));
}
