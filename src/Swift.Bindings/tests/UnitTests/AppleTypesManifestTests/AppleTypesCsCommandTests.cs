// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using BindingsGeneration.AppleTypesManifest;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

// Command-level coverage for --emit-apple-types-cs. Unit tests on AppleTypesCsEmitter
// verify per-entry emission; these tests lock down the exit-code contract the build
// relies on (structural failures must fail the command, not silently drop types).
public class AppleTypesCsCommandTests
{
    [Fact]
    public void Run_BlankMetadataAccessorSymbol_FailsWithNonZeroExit()
    {
        // The JSON schema rejects `minLength: 1` on metadata_accessor.symbol at the
        // generator, but a stale or hand-edited manifest can still reach the emitter.
        // The emitter already skips the type (defense in depth) — this test locks in
        // the CLI behavior: the run must fail, not print a skip and exit 0.
        var manifestJson = """
            {
              "schema_version": "1",
              "sdk_train": { "major": 26 },
              "modules": {
                "Foundation": {
                  "types": [
                    {
                      "swift_identity": "Foundation.Locale.Language",
                      "kind": "struct",
                      "frozen": false,
                      "storage_strategy": "vwt_opaque",
                      "managed_projection": {
                        "namespace": "Swift.Foundation",
                        "declaration_path": ["Locale", "Language"]
                      },
                      "abi_carrier": {
                        "namespace": "Swift.Foundation",
                        "declaration_path": ["Locale", "Language"]
                      },
                      "metadata_accessor": {
                        "symbol": "",
                        "library": "Foundation",
                        "availability": {}
                      }
                    }
                  ]
                }
              }
            }
            """;

        var exitCode = RunWithManifest(manifestJson);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public void Run_BlankMetadataAccessorLibrary_FailsWithNonZeroExit()
    {
        var manifestJson = """
            {
              "schema_version": "1",
              "sdk_train": { "major": 26 },
              "modules": {
                "Foundation": {
                  "types": [
                    {
                      "swift_identity": "Foundation.Locale.Language",
                      "kind": "struct",
                      "frozen": false,
                      "storage_strategy": "vwt_opaque",
                      "managed_projection": {
                        "namespace": "Swift.Foundation",
                        "declaration_path": ["Locale", "Language"]
                      },
                      "abi_carrier": {
                        "namespace": "Swift.Foundation",
                        "declaration_path": ["Locale", "Language"]
                      },
                      "metadata_accessor": {
                        "symbol": "$s10Foundation6LocaleV8LanguageVMa",
                        "library": "",
                        "availability": {}
                      }
                    }
                  ]
                }
              }
            }
            """;

        var exitCode = RunWithManifest(manifestJson);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public void Run_WellFormedManifest_ExitsZero()
    {
        // Baseline: a single valid entry emits successfully. Guards against regressions
        // in the new structural-skip gate that would fail runs on benign input.
        var manifestJson = """
            {
              "schema_version": "1",
              "sdk_train": { "major": 26 },
              "modules": {
                "Foundation": {
                  "types": [
                    {
                      "swift_identity": "Foundation.Locale.Language",
                      "kind": "struct",
                      "frozen": false,
                      "storage_strategy": "vwt_opaque",
                      "managed_projection": {
                        "namespace": "Swift.Foundation",
                        "declaration_path": ["Locale", "Language"]
                      },
                      "abi_carrier": {
                        "namespace": "Swift.Foundation",
                        "declaration_path": ["Locale", "Language"]
                      },
                      "metadata_accessor": {
                        "symbol": "$s10Foundation6LocaleV8LanguageVMa",
                        "library": "Foundation",
                        "availability": {}
                      }
                    }
                  ]
                }
              }
            }
            """;

        var exitCode = RunWithManifest(manifestJson);

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void Run_RuntimeOwnedTypeSkipped_DoesNotFail()
    {
        // Foundation.Date is owned by Swift.Runtime per TypeOwnerRegistry. The emitter
        // records it in the benign _skipped list. That MUST NOT fail the command — the
        // structural-skip gate only covers malformed entries.
        var manifestJson = """
            {
              "schema_version": "1",
              "sdk_train": { "major": 26 },
              "modules": {
                "Foundation": {
                  "types": [
                    {
                      "swift_identity": "Foundation.Date",
                      "kind": "struct",
                      "frozen": false,
                      "storage_strategy": "vwt_opaque",
                      "managed_projection": {
                        "namespace": "Swift.Foundation",
                        "declaration_path": ["Date"]
                      },
                      "abi_carrier": {
                        "namespace": "Swift.Foundation",
                        "declaration_path": ["Date"]
                      },
                      "metadata_accessor": {
                        "symbol": "$s10Foundation4DateVMa",
                        "library": "Foundation",
                        "availability": {}
                      }
                    }
                  ]
                }
              }
            }
            """;

        var exitCode = RunWithManifest(manifestJson);

        Assert.Equal(0, exitCode);
    }

    // ---- the runtime contract epoch the supplement asserts ---------------------------------------

    private const string MinimalManifest = """
        { "schema_version": "1", "sdk_train": { "major": 26 }, "modules": {} }
        """;

    [Theory]
    // The supplement's build passes the version it is packed at: its epoch is what loads are judged on.
    [InlineData("11.0.0", 11000)]
    [InlineData("11.2.1-rc.1", 11002)]
    // A plain build passes the development sentinel, consistent with the in-tree runtime, and a
    // gate's throwaway 0.0.0-* version is epoch 0 too, like the runtime packed beside it.
    [InlineData("0.0.0-dev", 0)]
    [InlineData("0.0.0-packgate", 0)]
    public void Run_SwiftRuntimeVersion_IsTheEpochTheModuleInitializerAsserts(string version, int epoch)
    {
        var exitCode = RunWithManifest(MinimalManifest, version, out var registration);
        Assert.Equal(0, exitCode);
        Assert.Contains($"RuntimeContract.AssertCompatible({epoch});", registration);
    }

    [Fact]
    public void Run_NoSwiftRuntimeVersion_AssertsTheGeneratorsOwnEpoch()
    {
        var exitCode = RunWithManifest(MinimalManifest, null, out var registration);
        Assert.Equal(0, exitCode);
        Assert.Contains($"RuntimeContract.AssertCompatible({BindingsGeneration.ModuleHandler.EmittedRuntimeContractVersion});", registration);
    }

    [Fact]
    public void SupplementProject_PassesThePackVersion_AndRegeneratesWhenItChanges()
    {
        // The generator runs in a `dotnet run` child, which does not inherit the pack's global
        // SwiftBindingsSdkVersion, so the project must hand it over explicitly, and key the stamp on
        // it so a same-tree repack at another version cannot reuse code asserting the old epoch.
        var csproj = System.Xml.Linq.XDocument.Load(Path.Combine(SwiftCallPlanTests.RepoRoot, "src/Swift.Bindings.Apple/Swift.Bindings.Apple.csproj"));
        var generate = csproj.Descendants("Target").Single(t => (string?)t.Attribute("Name") == "_GenerateAppleTypeSources");
        var command = (string)generate.Descendants("Exec").Single().Attribute("Command")!;
        Assert.Contains("--emit-apple-types-cs", command);
        Assert.Contains("--swift-runtime-version \"$(SwiftBindingsSdkVersion)\"", command);
        Assert.Contains("$(_AppleTypesRuntimeVersionFile)", (string)generate.Attribute("Inputs")!);
        var record = csproj.Descendants("WriteLinesToFile").Single(w => (string?)w.Attribute("File") == "$(_AppleTypesRuntimeVersionFile)");
        Assert.Equal("$(SwiftBindingsSdkVersion)", (string?)record.Attribute("Lines"));
        Assert.Equal("true", (string?)record.Attribute("WriteOnlyWhenDifferent"));
    }

    private static int RunWithManifest(string manifestJson) => RunWithManifest(manifestJson, null, out _);

    private static int RunWithManifest(string manifestJson, string? swiftRuntimeVersion, out string? registration)
    {
        registration = null;
        var tempDir = Path.Combine(Path.GetTempPath(), "apple-cs-cmd-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var manifestPath = Path.Combine(tempDir, "manifest.json");
            var outputDir = Path.Combine(tempDir, "out");
            Directory.CreateDirectory(outputDir);
            File.WriteAllText(manifestPath, manifestJson);

            var exitCode = AppleTypesCsCommand.Run(
                manifestPath,
                whitelistPath: null,
                outputDir,
                NullLogger.Instance,
                swiftRuntimeVersion);
            var registrationPath = Path.Combine(outputDir, "_AppleSupplementRegistration.cs");
            if (File.Exists(registrationPath))
                registration = File.ReadAllText(registrationPath);
            return exitCode;
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
