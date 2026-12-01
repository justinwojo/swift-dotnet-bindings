// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// The <c>{namespace}.api-surface.md</c> member table exists so a consumer-facing README can derive
/// its member list from what the generator actually emitted — the API manifest — rather than a
/// hand-authored list transcribed from Swift source that drifts. These tests assert the doc is a
/// faithful, lossless view of the manifest: every manifest signature appears in the table exactly
/// once, grouped under its containing type, and nothing else does.
/// </summary>
public class ApiSurfaceDocEmitterTests
{
    /// <summary>
    /// Parses the rendered Markdown back into the set of full member signatures it lists, so a test
    /// can compare the doc against the manifest keys it was rendered from. Reconstructs each key as
    /// <c>{heading}.{member}</c> (or just <c>{member}</c> under the free-functions heading).
    /// </summary>
    private static HashSet<string> ParseListedSignatures(string markdown)
    {
        var result = new HashSet<string>();
        string? heading = null;
        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("## "))
            {
                heading = line.Substring(3).Trim();
                continue;
            }
            if (line.StartsWith("- `") && line.EndsWith("`"))
            {
                var member = line.Substring(3, line.Length - 4);
                Assert.NotNull(heading);
                result.Add(heading == ApiSurfaceDocEmitter.FreeFunctionsHeading
                    ? member
                    : $"{heading}.{member}");
            }
        }
        return result;
    }

    [Fact]
    public void SurfaceDoc_ExplainsAndGroupsTheExactManifestSurface()
    {
        // Drive the real manifest accumulator the doc derives from, then assert the doc lists
        // exactly the manifest's signatures — no drift in either direction.
        var ctx = new ModuleEmissionContext();
        ctx.RecordApiManifestEntry("OrderSheet.Configuration.SetMerchant(string)", "sym_a");
        ctx.RecordApiManifestEntry("OrderSheet.Configuration.SetAmount(int)", "sym_b");
        ctx.RecordApiManifestEntry("OrderSheet.Present(nint)", "sym_c");
        ctx.RecordApiManifestEntry("ConfigureGlobalDefaults()", "sym_d");
        ctx.RecordApiManifestEntry("MakeClient(string,int)", "sym_e");
        ctx.RecordApiManifestEntry("TopLevelHelper(int)", "sym_f");

        var manifestKeys = ctx.ApiManifestEntries.Keys.ToHashSet();
        var markdown = ApiSurfaceDocEmitter.Render("Checkout", ctx.ApiManifestEntries.Keys);
        var listed = ParseListedSignatures(markdown);

        Assert.Equal(manifestKeys, listed);

        // The nested-type members are grouped under their dotted containing-type heading, and the
        // member bullet carries only the member signature (the parent path lives in the heading).
        Assert.Contains("## OrderSheet.Configuration\n", markdown);
        Assert.Contains("- `SetMerchant(string)`", markdown);
        Assert.DoesNotContain("- `OrderSheet.Configuration.SetMerchant(string)`", markdown);
        // Free functions land under the sentinel heading.
        Assert.Contains($"## {ApiSurfaceDocEmitter.FreeFunctionsHeading}\n", markdown);
        Assert.Contains("- `TopLevelHelper(int)`", markdown);

        Assert.Contains("AUTO-GENERATED", markdown);
        Assert.Contains("do not hand-edit", markdown);
        Assert.Contains("properties and subscripts", markdown);
        Assert.Contains("without a parameter list is a property", markdown);
    }

    [Fact]
    public void SurfaceDoc_ListsPropertiesAndSubscripts()
    {
        // A property key carries no parameter list and a subscript key is an indexer; neither may be
        // rendered as a zero-argument method, which is what appending a bare "()" would produce.
        var markdown = ApiSurfaceDocEmitter.Render("Checkout", new[]
        {
            "OrderSheet.Amount",
            "OrderSheet.this[int]",
            "OrderSheet.Present(nint)",
        });

        Assert.Contains("- `Amount`\n", markdown);
        Assert.Contains("- `this[int]`\n", markdown);
        Assert.DoesNotContain("- `Amount()`", markdown);
        Assert.DoesNotContain("- `this[int]()`", markdown);
        // All three group under the containing type, not the free-function sentinel.
        Assert.DoesNotContain(ApiSurfaceDocEmitter.FreeFunctionsHeading, markdown);
    }

    [Fact]
    public void SurfaceDoc_MarksATombstoneAsDeclaredNotCallable()
    {
        // A closure-parameter tombstone throws on every call; the list must not present it as bound
        // surface beside the members a consumer can call.
        var ctx = new ModuleEmissionContext();
        ctx.RecordApiManifestEntry("Loader.Each(object?)", "sym_tomb");
        ctx.RecordApiManifestEntry("Loader.Fetch(nint)", "sym_fetch");
        ctx.MarkApiManifestEntryNotCallable("Loader.Each(object?)");

        var markdown = ApiSurfaceDocEmitter.Render("M", ctx.ApiManifestEntries.Keys, ctx.NotCallableMembers);

        Assert.Contains("- `Each(object?)` — declared, not callable (SB0005)\n", markdown);
        Assert.Contains("- `Fetch(nint)`\n", markdown);
    }

    [Fact]
    public void SurfaceDoc_SubscriptWithDottedIndexType_KeepsWholeIndexList()
    {
        // The member↔parent split must happen before the index list, or a namespace-qualified index
        // type's dot is mistaken for the parent separator and the heading swallows the member.
        var markdown = ApiSurfaceDocEmitter.Render("M", new[]
        {
            "Widget.this[global::System.IntPtr]",
        });

        Assert.Contains("## Widget\n", markdown);
        Assert.Contains("- `this[global::System.IntPtr]`\n", markdown);
    }

    [Fact]
    public void SurfaceDoc_DeclarationsDroppedAtIngestion_ListedApartFromTheSurface()
    {
        // A declaration the parser dropped is not surface, but its absence from the list must not
        // read as the module not declaring it.
        var markdown = ApiSurfaceDocEmitter.Render("M", new[] { "Widget.Present(nint)" }, null, new[]
        {
            new IngestDroppedDeclaration("M.Widget", BindingItemKind.Method, "measure", IngestionCause.ParseFault, "boom",
                PrintedName: "measure(_:)"),
            new IngestDroppedDeclaration(null, BindingItemKind.Method, "free", IngestionCause.ParseFault, "boom"),
        });

        Assert.Contains("## Not bound: dropped at ingestion (SWIFTBIND145)\n", markdown);
        Assert.Contains("- `M.Widget.measure(_:)` — Swift declaration, not part of the binding\n", markdown);
        Assert.Contains("- `free` — Swift declaration, not part of the binding\n", markdown);
        Assert.Contains("- `Present(nint)`\n", markdown);
    }

    [Fact]
    public void SurfaceDoc_DroppedOverloadsThatPrintAlike_EachListedWithItsSymbol()
    {
        // `measure(Int)` and `measure(String)` both print as `measure(_:)`; neither may hide the other.
        var markdown = ApiSurfaceDocEmitter.Render("M", new[] { "Widget.Present(nint)" }, null, new[]
        {
            new IngestDroppedDeclaration("M.Widget", BindingItemKind.Method, "measure", IngestionCause.ParseFault, "boom",
                Symbol: "$s_measure_Int", PrintedName: "measure(_:)"),
            new IngestDroppedDeclaration("M.Widget", BindingItemKind.Method, "measure", IngestionCause.ParseFault, "boom",
                Symbol: "$s_measure_String", PrintedName: "measure(_:)"),
        });

        Assert.Contains("- `M.Widget.measure(_:)` (`$s_measure_Int`) — Swift declaration", markdown);
        Assert.Contains("- `M.Widget.measure(_:)` (`$s_measure_String`) — Swift declaration", markdown);
    }

    [Fact]
    public void Emit_ModuleWhoseOnlyDeclarationsWereDropped_StillWritesTheDoc()
    {
        var dir = Path.Combine(Path.GetTempPath(), "api-surface-dropped-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var result = ApiSurfaceDocEmitter.Emit("M", "M", new ModuleEmissionContext(), dir, NullLogger.Instance, new[]
            {
                new IngestDroppedDeclaration(null, BindingItemKind.Method, "free", IngestionCause.ParseFault, "boom"),
            });

            Assert.NotNull(result);
            Assert.Contains("- `free`", File.ReadAllText(result!));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Emit_WritesSurfaceDocAndDeletesItWhenTheLastMemberIsRemoved()
    {
        var dir = Path.Combine(Path.GetTempPath(), "api-surface-write-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var ctx = new ModuleEmissionContext();
            ctx.RecordApiManifestEntry("OrderSheet.Present(nint)", "sym_a");

            var result = ApiSurfaceDocEmitter.Emit("Checkout", "Checkout", ctx, dir, new NullLogger<ApiSurfaceDocEmitterTests>());

            var expectedPath = Path.Combine(dir, "Checkout.api-surface.md");
            Assert.Equal(expectedPath, result);
            Assert.True(File.Exists(expectedPath));
            Assert.Contains("- `Present(nint)`", File.ReadAllText(expectedPath));

            var empty = new ModuleEmissionContext();
            Assert.Null(ApiSurfaceDocEmitter.Emit("Checkout", "Checkout", empty, dir, NullLogger.Instance));
            Assert.False(File.Exists(expectedPath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SurfaceDoc_ParamTypeWithParentheses_SplitsOnFirstParen()
    {
        // A projected parameter type can itself contain a '(' (e.g. a function-pointer type). The
        // name↔params split keys off the FIRST '(', so the containing type and member name survive.
        var markdown = ApiSurfaceDocEmitter.Render("M", new[]
        {
            "Widget.Configure(delegate*<int,void>)",
        });

        Assert.Contains("## Widget\n", markdown);
        Assert.Contains("- `Configure(delegate*<int,void>)`", markdown);
    }
}
