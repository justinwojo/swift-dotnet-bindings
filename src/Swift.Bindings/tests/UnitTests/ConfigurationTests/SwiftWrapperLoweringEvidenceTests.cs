// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// The lowering receipt a wrapper compile collects (<c>--collect-swift-lowering-evidence</c>): read from
/// the IR of the same post-processed wrapper the link compiled, with the same frontend flags; written
/// whole, only for a wrapper that shipped and whose every slice was observed; and stale as soon as any
/// of its inputs (compiler, SDK, flags, wrapper, imported interfaces, contract) changes.
/// </summary>
public sealed class SwiftWrapperLoweringEvidenceTests : IDisposable
{
    private const string Artifact = "Swift.Runtime";
    private const string Compiler = "Apple Swift version 6.2.4 (swiftlang-6.2.4.1.4 clang-1700.6.4.2)";

    // Two of the runtime sidecar's forward targets: one the canned IR declares, one it never mentions.
    private const string Declared = "$sSayxSicig";
    private const string Absent = "$sSDyq_Sgxcig";

    private static readonly string DeclaredIr = $"declare swiftcc void @\"{Declared}\"(ptr noalias sret(%swift.opaque) captures(none), i64, ptr, ptr) #0";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"swle_{Guid.NewGuid():N}");

    public SwiftWrapperLoweringEvidenceTests()
    {
        Directory.CreateDirectory(_dir);
        File.Copy(
            Path.Combine(SwiftCallPlanTests.RepoRoot, "build", "baselines", "swift-call-plans", "Swift.Runtime.swift-call-plans.json"),
            Path.Combine(_dir, "Swift.Runtime.swift-call-plans.json"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static string? Sdk(string sdk) => $"{sdk} 26.2 (23C53)";

    private SwiftWrapperLoweringEvidence Collection(string platform = "ios") =>
        SwiftWrapperLoweringEvidence.ForOutput(_dir, Artifact, platform, Compiler, NullLogger.Instance, Sdk)
        ?? throw new InvalidOperationException("no collection");

    private static IReadOnlyList<SwiftIrModule> Ir(params string[] lines) =>
        SwiftIrModule.ParseModules(new StringReader(string.Join("\n", lines)));

    private static readonly IReadOnlyList<SwiftEvidenceSource> SomeSources =
        [new(SwiftEvidenceSource.WrapperRole, "Swift.RuntimeSwiftBindings", "sha256:aa", SwiftWrapperLoweringEvidence.WrapperFlags("arm64-apple-ios16.0-simulator"))];

    // ---- the IR reader, now shipped ----

    [Fact]
    public void ParseModules_KeepsEachModuleOfAMultiFileCompile_AndADisagreementIsAConflict()
    {
        var modules = Ir(
            "; ModuleID = 'A.swift'",
            "declare swiftcc i64 @f(i64)",
            "; ModuleID = 'B.swift'",
            "declare swiftcc i32 @f(i32)",
            "define swiftcc void @g() {");

        Assert.Equal(2, modules.Count);
        Assert.Equal("i64 (i64)", modules[0].Declarations["f"].Signature);
        Assert.True(modules[1].Functions.ContainsKey("g"));
        var signatures = SwiftLoweringEvidenceCollector.Signatures(["f", "g"], modules);
        Assert.StartsWith("conflict: ", signatures["f"]);
        Assert.Equal("swiftcc void ()", signatures["g"]);
    }

    [Fact]
    public void ParseModules_OneModule_MatchesParse()
    {
        const string ir = "; ModuleID = 'A.swift'\ndefine swiftcc i64 @f(i64 %0) {\ndeclare ccc void @h()";
        var one = Assert.Single(SwiftIrModule.ParseModules(new StringReader(ir)));
        var parsed = SwiftIrModule.Parse(ir);
        Assert.Equal(parsed.Functions.Keys, one.Functions.Keys);
        Assert.Equal(parsed.Declarations.Keys, one.Declarations.Keys);
    }

    // ---- compiled triple -> evidence slice ----

    [Theory]
    [InlineData("ios", "arm64-apple-ios16.0", "arm64-apple-ios15.0")]
    [InlineData("ios", "arm64-apple-ios16.0-simulator", "arm64-apple-ios15.0-simulator")]
    [InlineData("ios", "x86_64-apple-ios15.0-simulator", "x86_64-apple-ios15.0-simulator")]
    [InlineData("tvos", "arm64-apple-tvos17.0", "arm64-apple-tvos15.0")]
    [InlineData("tvos", "x86_64-apple-tvos15.0-simulator", "x86_64-apple-tvos15.0-simulator")]
    [InlineData("maccatalyst", "arm64-apple-ios15.0-macabi", "arm64-apple-ios15.0-macabi")]
    [InlineData("macos", "arm64-apple-macos14.0", "arm64-apple-macosx12.0")]
    [InlineData("macos", "x86_64-apple-macosx12.0", "x86_64-apple-macosx12.0")]
    public void EvidenceSliceOf_KeysACompileByArchitectureOsAndEnvironment(string platform, string compiled, string slice) =>
        Assert.Equal(slice, SwiftArtifactScope.EvidenceSliceOf(platform, compiled));

    [Theory]
    [InlineData("ios", "arm64-apple-tvos15.0")]          // another OS
    [InlineData("ios", "x86_64-apple-ios15.0")]          // no Intel device
    [InlineData("tvos", "arm64-apple-tvos15.0-macabi")]  // another environment
    [InlineData("macos", "arm64-apple-ios15.0-macabi")]
    [InlineData("ios", "arm64-unknown-linux")]
    public void EvidenceSliceOf_IsNull_ForASliceThePlatformDoesNotClaim(string platform, string compiled) =>
        Assert.Null(SwiftArtifactScope.EvidenceSliceOf(platform, compiled));

    // ---- what a pass observes ----

    [Fact]
    public void Observe_RecordsTheShownTarget_AndAReasonForEveryOther()
    {
        var collection = Collection();
        var pass = collection.BeginPass(null);

        var slice = pass.Observe("arm64-apple-ios16.0-simulator", Ir(DeclaredIr), SomeSources);

        Assert.NotNull(slice);
        Assert.Equal("swiftcc void (ptr noalias sret, i64, ptr, ptr)", slice!.Symbols[Declared]);
        Assert.Equal(collection.Targets.Count - 1, slice.Unobserved!.Count);
        Assert.Equal(SwiftWrapperLoweringEvidence.NotInWrapperReason, slice.Unobserved[Absent]);
        Assert.Equal("iphonesimulator 26.2 (23C53)", slice.Sdk);
        Assert.Equal("arm64-apple-ios15.0-simulator", Assert.Single(pass.Slices).Triple);
    }

    [Fact]
    public void Observe_ATargetThePostProcessorStripped_IsUnobservedForThatReason()
    {
        var pass = Collection().BeginPass(null);

        var slice = pass.Observe("arm64-apple-ios16.0", Ir(DeclaredIr), SomeSources, new HashSet<string> { Absent });

        Assert.Equal(SwiftWrapperLoweringEvidence.StrippedReason, slice!.Unobserved![Absent]);
    }

    private static SwiftLoweringProbe.Result ProbeResult(IReadOnlyList<SwiftIrModule> modules, IDictionary<string, string> unseen, SwiftEvidenceSource? source) =>
        new(modules.Select(m => m.DeclarationsOnly()).ToList(), unseen.ToImmutableSortedDictionary(StringComparer.Ordinal), source, 1, 1, TimeSpan.Zero);

    [Fact]
    public void Observe_WithAProbe_ShowsWhatEitherIrDeclares_AndTheProbesReasonForWhatNeitherDoes()
    {
        var pass = Collection().BeginPass(null);
        var probeSource = new SwiftEvidenceSource(SwiftEvidenceSource.ProbeRole, "Swift.RuntimeSwiftBindingsLoweringProbe", "sha256:bb",
            SwiftWrapperLoweringEvidence.WrapperFlags("arm64-apple-ios16.0-simulator"));
        var someOther = pass.Targets.First(t => t != Declared && t != Absent);
        var probe = ProbeResult(Ir(DeclaredIr), new Dictionary<string, string> { [Absent] = SwiftLoweringProbe.InlinedReason }, probeSource);

        // The wrapper shows nothing; the post-processor stripped both unseen targets.
        var slice = pass.Observe("arm64-apple-ios16.0-simulator", Ir("; ModuleID = 'w'"), [.. SomeSources, probeSource],
            new HashSet<string> { Absent, someOther }, probe);

        Assert.Equal("swiftcc void (ptr noalias sret, i64, ptr, ptr)", slice!.Symbols[Declared]);
        // The probe asked for it, so its reason is why the target cannot be shown at all.
        Assert.Equal(SwiftLoweringProbe.InlinedReason, slice.Unobserved![Absent]);
        // The probe did not ask for it, so only the wrapper's account remains.
        Assert.Equal(SwiftWrapperLoweringEvidence.StrippedReason, slice.Unobserved[someOther]);
        Assert.Contains(slice.Sources, s => s.Role == SwiftEvidenceSource.ProbeRole);
    }

    [Fact]
    public void Observe_AWrapperAndAProbeThatDisagree_RecordTheConflict_WhichNoPlanCanMatch()
    {
        var pass = Collection().BeginPass(null);
        var probe = ProbeResult(Ir("declare swiftcc i64 @\"" + Declared + "\"(i64)"), new Dictionary<string, string>(), null);

        var slice = pass.Observe("arm64-apple-ios16.0-simulator", Ir(DeclaredIr), SomeSources, null, probe);

        Assert.StartsWith("conflict: ", slice!.Symbols[Declared]);
    }

    [Fact]
    public void Observe_ASliceThePlatformDoesNotClaim_IsAFailure()
    {
        var collection = Collection("tvos");
        var pass = collection.BeginPass(null);

        Assert.Null(pass.Observe("arm64-apple-ios16.0", Ir(DeclaredIr), SomeSources));

        Assert.Contains("claims no evidence slice", Assert.Single(pass.Failures));
        Assert.Null(collection.Receipt([], out var why));
        Assert.Contains("arm64-apple-ios16.0", why);
    }

    [Fact]
    public void Observe_AnUnidentifiedSdk_IsAFailure()
    {
        var collection = SwiftWrapperLoweringEvidence.ForOutput(_dir, Artifact, "ios", Compiler, NullLogger.Instance, _ => null)!;
        var pass = collection.BeginPass(null);

        Assert.Null(pass.Observe("arm64-apple-ios16.0", Ir(DeclaredIr), SomeSources));

        Assert.Contains("could not be identified", Assert.Single(pass.Failures));
    }

    // ---- the receipt is the shipped wrapper's ----

    [Fact]
    public void Receipt_CoversTheFirstPassAndEveryMergedExtraPass()
    {
        var collection = Collection();
        var primary = collection.BeginPass("arm64");
        primary.Observe("arm64-apple-ios16.0", Ir(DeclaredIr), SomeSources);
        primary.Observe("arm64-apple-ios16.0-simulator", Ir(DeclaredIr), SomeSources);
        collection.BeginPass("x86_64").Observe("x86_64-apple-ios16.0-simulator", Ir(DeclaredIr), SomeSources);

        var receipt = Assert.Single(collection.Receipt([], out var why)!.Receipts);

        Assert.Null(why);
        Assert.Equal(Artifact, receipt.Artifact);
        Assert.Equal(Compiler, receipt.Compiler);
        Assert.Equal(SwiftLoweringContract.Current, receipt.Contract);
        Assert.Equal(SwiftArtifactScope.PlatformSlices("ios").Order(StringComparer.Ordinal), receipt.Slices.Keys);
    }

    [Fact]
    public void Receipt_LeavesOutAPassThatWasNotMerged_EvenWhenItFailed()
    {
        var collection = Collection();
        collection.BeginPass("arm64").Observe("arm64-apple-ios16.0-simulator", Ir(DeclaredIr), SomeSources);
        collection.BeginPass("x86_64").Fail("x86_64-apple-ios16.0-simulator", "swiftc -emit-ir exited 1");

        var receipt = Assert.Single(collection.Receipt(["x86_64"], out _)!.Receipts);

        Assert.Equal(new[] { "arm64-apple-ios15.0-simulator" }, receipt.Slices.Keys);
    }

    [Fact]
    public void Receipt_IsNotWritten_WhenAnyShippedSliceWasNotObserved()
    {
        var collection = Collection();
        var primary = collection.BeginPass(null);
        primary.Observe("arm64-apple-ios16.0", Ir(DeclaredIr), SomeSources);
        primary.Fail("arm64-apple-ios16.0-simulator", SwiftWrapperCompiler.NoWrapperSourceReason);

        Assert.Null(collection.Receipt([], out var why));
        Assert.Contains(SwiftWrapperCompiler.NoWrapperSourceReason, why);
    }

    [Fact]
    public void Receipt_ASliceTwoPassesBuilt_KeepsTheFirstPasssEvidence()
    {
        var collection = Collection();
        collection.BeginPass("arm64").Observe("arm64-apple-ios16.0", Ir(DeclaredIr), SomeSources);
        collection.BeginPass("x86_64").Observe("arm64-apple-ios16.0", Ir("declare swiftcc i64 @\"" + Declared + "\"(i64)"), SomeSources);

        var receipt = Assert.Single(collection.Receipt([], out _)!.Receipts);

        Assert.Equal("swiftcc void (ptr noalias sret, i64, ptr, ptr)", receipt.Slices["arm64-apple-ios15.0"].Symbols[Declared]);
    }

    [Fact]
    public void Receipt_IsNull_WhenNoPassRan()
    {
        Assert.Null(Collection().Receipt([], out var why));
        Assert.Contains("no wrapper compile pass ran", why);
    }

    // ---- verifying a relinked wrapper against its receipt ----

    private static readonly SwiftEvidenceSource ProbeSource =
        new(SwiftEvidenceSource.ProbeRole, "Swift.RuntimeSwiftBindingsLoweringProbe.arm64-apple-ios16.0-simulator.swift", "sha256:pp",
            SwiftWrapperLoweringEvidence.WrapperFlags("arm64-apple-ios16.0-simulator"));

    /// <summary>The receipt a compile of the arm64 device and simulator slices collects, with a probe on each.</summary>
    private SwiftLoweringReceipt Collected() => Assert.Single(CollectedEvidence().Receipts);

    private SwiftLoweringEvidence CollectedEvidence()
    {
        var collection = Collection();
        var pass = collection.BeginPass("arm64");
        pass.Observe("arm64-apple-ios16.0", Ir(DeclaredIr), [.. SomeSources, ProbeSource]);
        pass.Observe("arm64-apple-ios16.0-simulator", Ir(DeclaredIr), [.. SomeSources, ProbeSource]);
        return collection.Receipt([], out _)!;
    }

    [Fact]
    public void Verification_OfSlicesCompiledFromTheReceiptsInputs_IsTheReceipt()
    {
        var collected = CollectedEvidence();
        var receipt = Assert.Single(collected.Receipts);
        var verification = SwiftWrapperLoweringEvidence.ForVerification(receipt, "ios", Sdk);
        Assert.True(verification.Verifies);
        // It searches for every target the receipt answers for, shown or not.
        Assert.Equal(Collection().Targets, verification.Targets);

        var pass = verification.BeginPass("arm64");
        Assert.True(pass.Verifies);
        // The probe is not compiled again: the slice reads the wrapper and interface sources only.
        Assert.True(pass.Verify("arm64-apple-ios16.0", SomeSources));
        Assert.True(pass.Verify("arm64-apple-ios16.0-simulator", SomeSources));

        var verified = verification.Receipt([], out var why);
        Assert.Null(why);
        // The very receipt the first compile collected, probe sources included.
        Assert.Equal(collected.ToJson(), verified!.ToJson());
        Assert.Contains("sha256:pp", verified.ToJson());
    }

    [Fact]
    public void Verification_OfASliceCompiledFromOtherInputs_IsAFailure_AndNoReceipt()
    {
        var verification = SwiftWrapperLoweringEvidence.ForVerification(Collected(), "ios", Sdk);
        var pass = verification.BeginPass("arm64");
        Assert.True(pass.Verify("arm64-apple-ios16.0", SomeSources));
        var otherWrapper = SomeSources.Select(s => s with { Digest = "sha256:cc" }).ToList();

        Assert.False(pass.Verify("arm64-apple-ios16.0-simulator", otherWrapper));

        Assert.Null(verification.Receipt([], out var why));
        Assert.Contains("sha256:aa", why);
        Assert.Contains("which this compile did not read", why);
        Assert.Contains("which the receipt does not record", why);
    }

    [Fact]
    public void Verification_UnderAnotherSdk_IsAFailure()
    {
        var verification = SwiftWrapperLoweringEvidence.ForVerification(Collected(), "ios", sdk => $"{sdk} 26.4 (23E200)");

        Assert.False(verification.BeginPass("arm64").Verify("arm64-apple-ios16.0", SomeSources));

        Assert.Null(verification.Receipt([], out var why));
        Assert.Contains("was collected against iphoneos 26.2 (23C53)", why);
    }

    [Fact]
    public void Verification_OfASliceTheReceiptDoesNotHave_IsAFailure()
    {
        var collection = Collection();
        collection.BeginPass("arm64").Observe("arm64-apple-ios16.0-simulator", Ir(DeclaredIr), SomeSources);
        var simulatorOnly = Assert.Single(collection.Receipt([], out _)!.Receipts);
        var verification = SwiftWrapperLoweringEvidence.ForVerification(simulatorOnly, "ios", Sdk);
        var pass = verification.BeginPass("arm64");

        Assert.True(pass.Verify("arm64-apple-ios16.0-simulator", SomeSources));
        Assert.False(pass.Verify("arm64-apple-ios16.0", SomeSources));

        Assert.Null(verification.Receipt([], out var why));
        Assert.Contains("has no evidence for arm64-apple-ios15.0", why);
    }

    [Fact]
    public void Verify_IsOnlyForAVerification()
    {
        Assert.False(Collection().Verifies);
        Assert.Throws<InvalidOperationException>(() => Collection().BeginPass("arm64").Verify("arm64-apple-ios16.0", SomeSources));
    }

    // ---- collection lifecycle ----

    [Fact]
    public void Begin_RemovesThePreviousReceipt_BeforeAnythingIsCompiled()
    {
        var path = Path.Combine(_dir, "receipt.json");
        File.WriteAllText(path, "an earlier wrapper's receipt");

        var collection = SwiftWrapperLoweringEvidence.Begin(path, _dir, Artifact, "ios", NullLogger.Instance, () => Compiler, Sdk);

        Assert.NotNull(collection);
        Assert.False(File.Exists(path));
        Assert.Equal(Compiler, collection!.Compiler);
    }

    [Theory]
    [InlineData("Apple Swift version 6.3.1 (swiftlang-6.3.1.1.2 clang-1800.0.1.1)")]
    [InlineData("Swift version 6.2.4 (swift-6.2.4-RELEASE)")]
    [InlineData(null)]
    public void Begin_CollectsNothing_UnderACompilerWhoseReceiptCouldAuthorizeNothing(string? compiler)
    {
        var path = Path.Combine(_dir, "receipt.json");
        File.WriteAllText(path, "an earlier wrapper's receipt");

        Assert.Null(SwiftWrapperLoweringEvidence.Begin(path, _dir, Artifact, "ios", NullLogger.Instance, () => compiler, Sdk));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Begin_CollectsNothing_ForAModuleWithNoPlanSidecar()
    {
        Assert.Null(SwiftWrapperLoweringEvidence.Begin(
            Path.Combine(_dir, "receipt.json"), _dir, "SomeOtherModule", "ios", NullLogger.Instance, () => Compiler, Sdk));
        Assert.Null(SwiftWrapperLoweringEvidence.ForOutput(_dir, Artifact, "watchos", Compiler, NullLogger.Instance, Sdk));
    }

    [Fact]
    public void Begin_AnUnreadablePlanSidecar_ReturnsWhyNothingIsCollected()
    {
        var sidecar = Path.Combine(_dir, "Broken" + SwiftCallPlanSet.FileName(string.Empty));
        File.WriteAllText(sidecar, "{ not json");

        var collection = SwiftWrapperLoweringEvidence.Begin(
            Path.Combine(_dir, "receipt.json"), _dir, Artifact, "ios", NullLogger.Instance, out var notCollected, () => Compiler, Sdk);

        Assert.Null(collection);
        Assert.Contains(sidecar, notCollected);
        Assert.Contains("could not be read", notCollected);
    }

    [Fact]
    public void Commit_WritesTheWholeReceipt_AndLeavesNoTemporaryFile()
    {
        var path = Path.Combine(_dir, "obj", "receipt.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var collection = Collection();
        collection.BeginPass(null).Observe("arm64-apple-ios16.0-simulator", Ir(DeclaredIr), SomeSources);

        Assert.True(collection.Commit(path, [], NullLogger.Instance));

        var written = SwiftLoweringEvidence.Load(path);
        Assert.Equal(collection.Receipt([], out _)!.ToJson(), written.ToJson());
        Assert.Equal(new[] { "receipt.json" }, Directory.GetFiles(Path.GetDirectoryName(path)!).Select(f => Path.GetFileName(f)));
    }

    [Fact]
    public void Commit_WritesNothing_WhenTheReceiptCannotBeBuilt()
    {
        var path = Path.Combine(_dir, "receipt.json");
        var collection = Collection();
        collection.BeginPass(null).Fail("arm64-apple-ios16.0-simulator", "swiftc -emit-ir exited 1");

        Assert.False(collection.Commit(path, [], NullLogger.Instance));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Commit_AFailedWrite_LeavesNoReceiptAndNoPartialFile()
    {
        var collection = Collection();
        collection.BeginPass(null).Observe("arm64-apple-ios16.0-simulator", Ir(DeclaredIr), SomeSources);
        // The receipt's path is a directory, so the rename onto it fails after the temporary is written.
        var path = Path.Combine(_dir, "receipt.json");
        Directory.CreateDirectory(path);

        Assert.False(collection.Commit(path, [], NullLogger.Instance));
        Assert.Empty(Directory.GetFiles(_dir, "receipt.json*"));
    }

    // ---- invalidation: every input the receipt records ----

    public static IEnumerable<object[]> Inputs => new[]
    {
        "compiler", "sdk", "flags", "wrapper", "peer", "dependency", "contract",
    }.Select(i => new object[] { i });

    /// <summary>
    /// A receipt collected from real files, judged by an expectation built the way a consumer build
    /// would build it from its own inputs: it authorizes when nothing changed, and any one changed
    /// input makes it stale.
    /// </summary>
    [Theory]
    [MemberData(nameof(Inputs))]
    public void AChangedInput_MakesTheReceiptStale(string input)
    {
        const string compiled = "arm64-apple-ios16.0-simulator";
        const string slice = "arm64-apple-ios15.0-simulator";
        var wrapper = Path.Combine(_dir, "Swift.Runtime.Wrapper.swift");
        File.WriteAllText(wrapper, "public func f() {}\n");
        var boundSearch = Path.Combine(_dir, "slice");
        var dependencySearch = Path.Combine(_dir, "deps");
        WriteFramework(boundSearch, Artifact, "public func f()");
        var peerInterface = WriteFramework(boundSearch, "Peer", "public struct P {}");
        var dependencyInterface = WriteFramework(dependencySearch, "Dep", "public struct D {}");

        IReadOnlyList<SwiftEvidenceSource> SourcesNow(string triple) =>
        [
            new(SwiftEvidenceSource.WrapperRole, "Swift.RuntimeSwiftBindings", SwiftEvidenceSource.DigestOf([wrapper]),
                SwiftWrapperLoweringEvidence.WrapperFlags(triple)),
            .. SwiftWrapperLoweringEvidence.InterfaceSources(Artifact, boundSearch, [dependencySearch]),
        ];

        var collection = Collection();
        collection.BeginPass(null).Observe(compiled, Ir(DeclaredIr), SourcesNow(compiled));
        var receipt = collection.Receipt([], out _)!;
        Assert.Equal(4, receipt.Receipts.Single().Slices[slice].Sources.Length);

        var scope = new SwiftArtifactScope(Artifact, [slice]);
        SwiftEvidenceExpectation Expected(string compilerNow, string sdkNow, SwiftLoweringContract contractNow, string tripleNow) =>
            new(scope, compilerNow, contractNow,
                new Dictionary<string, string> { [slice] = sdkNow }.ToImmutableSortedDictionary(StringComparer.Ordinal),
                new Dictionary<string, ImmutableArray<SwiftEvidenceSource>> { [slice] = SourcesNow(tripleNow).ToImmutableArray() }
                    .ToImmutableSortedDictionary(StringComparer.Ordinal));

        var sdk = Sdk("iphonesimulator")!;
        var unchanged = SwiftLoweringAuthorization.Authorize(Expected(Compiler, sdk, SwiftLoweringContract.Current, compiled), receipt);
        Assert.True(unchanged.Authorizes, unchanged.Refusal);
        Assert.True(unchanged.Judge(Declared, "void (ptr noalias sret, i64, ptr, ptr)").Executable);

        var current = SwiftLoweringContract.Current;
        var expected = input switch
        {
            "compiler" => Expected("Apple Swift version 6.2.5 (swiftlang-6.2.5.1.1 clang-1700.6.5.1)", sdk, current, compiled),
            "sdk" => Expected(Compiler, "iphonesimulator 26.2 (23C54)", current, compiled),
            "flags" => Expected(Compiler, sdk, current, "arm64-apple-ios17.0-simulator"),
            "contract" => Expected(Compiler, sdk, current with { CollectorVersion = current.CollectorVersion + 1 }, compiled),
            _ => null,
        };
        if (input == "wrapper")
            File.AppendAllText(wrapper, "public func g() {}\n");
        if (input == "peer")
            File.AppendAllText(peerInterface, "public struct Q {}\n");
        if (input == "dependency")
            File.AppendAllText(dependencyInterface, "public struct E {}\n");
        expected ??= Expected(Compiler, sdk, current, compiled);

        var judgement = SwiftLoweringAuthorization.Authorize(expected, receipt);
        Assert.False(judgement.Authorizes, $"a changed {input} still authorizes");
        Assert.False(judgement.Judge(Declared, "void (ptr noalias sret, i64, ptr, ptr)").Executable);
    }

    [Fact]
    public void InterfaceSources_DigestWhatSwiftcImports_TheFirstFrameworkOfEachName()
    {
        var bound = Path.Combine(_dir, "slice");
        var first = Path.Combine(_dir, "deps-a");
        var second = Path.Combine(_dir, "deps-b");
        WriteFramework(bound, Artifact, "public func f()");
        // A peer framework beside the bound one is searched before the dependency paths, as swiftc's -F order does.
        WriteFramework(bound, "Peer", "public struct P {}");
        WriteFramework(first, "Peer", "public struct ShadowedPeer {}");
        WriteFramework(first, "Dep", "public struct D {}");
        WriteFramework(second, "Dep", "public struct Shadowed {}");
        // A framework binary is not what swiftc imports, so it does not change the interface digest.
        var before = SwiftWrapperLoweringEvidence.InterfaceSources(Artifact, bound, [first, second]);
        File.WriteAllText(Path.Combine(first, "Dep.framework", "Dep"), "a rebuilt binary");
        var after = SwiftWrapperLoweringEvidence.InterfaceSources(Artifact, bound, [first, second]);

        Assert.Equal(new[] { Artifact, "Peer", "Dep" }, before.Select(s => s.Name));
        Assert.All(before, s => Assert.Equal(SwiftEvidenceSource.InterfaceRole, s.Role));
        Assert.All(before, s => Assert.Empty(s.Flags));
        Assert.Equal(before, after);
        Assert.Equal(SwiftWrapperLoweringEvidence.InterfaceSources("Peer", bound, null)[0], before[1]);
        Assert.Equal(SwiftWrapperLoweringEvidence.InterfaceSources("Dep", first, null)[0], before[2]);
    }

    /// <summary>
    /// An Apple framework, bound or imported, sits in the SDK the slice compiles against, whose identity
    /// the receipt already records; its interface is not digested again, whether the SDK is reached
    /// through its versioned directory or the platform's unversioned link. A framework outside the SDK
    /// still is, and an SDK framework still shadows a later framework of its name.
    /// </summary>
    [Fact]
    public void InterfaceSources_LeaveOutTheFrameworksTheSdkOwns()
    {
        var sdk = Path.Combine(_dir, "Platforms", "iPhoneSimulator26.2.sdk");
        var frameworks = Path.Combine(sdk, "System", "Library", "Frameworks");
        var deps = Path.Combine(_dir, "deps");
        WriteFramework(frameworks, "AppleKit", "public func f()");
        WriteFramework(frameworks, "AppleBase", "public struct B {}");
        WriteFramework(deps, "AppleBase", "public struct ShadowedBase {}");
        WriteFramework(deps, "Dep", "public struct D {}");
        var link = Path.Combine(_dir, "Platforms", "iPhoneSimulator.sdk");
        Directory.CreateSymbolicLink(link, "iPhoneSimulator26.2.sdk");
        var linkedFrameworks = Path.Combine(link, "System", "Library", "Frameworks");

        var sources = SwiftWrapperLoweringEvidence.InterfaceSources("AppleKit", frameworks, [deps], sdk);

        Assert.Equal(new[] { "Dep" }, sources.Select(s => s.Name));
        Assert.Equal(sources, SwiftWrapperLoweringEvidence.InterfaceSources("AppleKit", linkedFrameworks, [deps], sdk));
        Assert.Equal(sources, SwiftWrapperLoweringEvidence.InterfaceSources("AppleKit", frameworks, [deps], link));
        // Without the SDK named, every framework is digested, as for a framework bound from an xcframework.
        Assert.Equal(new[] { "AppleKit", "AppleBase", "Dep" },
            SwiftWrapperLoweringEvidence.InterfaceSources("AppleKit", frameworks, [deps]).Select(s => s.Name));
        Assert.False(SwiftWrapperLoweringEvidence.IsInside(Path.Combine(_dir, "Platforms", "iPhoneSimulator26.2.sdk-other"), sdk));
    }

    [Fact]
    public void ACollection_GivesEveryPassTheBoundDescriptorItWasGiven()
    {
        var descriptor = new SwiftLoweringProbe.ExplicitDescriptor(Path.Combine(_dir, "AppleKit.abi.json"), Path.Combine(_dir, "AppleKit.swiftinterface"));
        var collection = SwiftWrapperLoweringEvidence.ForOutput(_dir, Artifact, "ios", Compiler, NullLogger.Instance, Sdk, descriptor)!;

        Assert.Equal(descriptor, collection.BeginPass(null).BoundDescriptor);
        Assert.Equal(descriptor, collection.BeginPass("x86_64").BoundDescriptor);
        Assert.Null(Collection().BeginPass(null).BoundDescriptor);
    }

    private static string WriteFramework(string searchPath, string name, string declaration)
    {
        var modules = Path.Combine(searchPath, name + ".framework", "Modules", name + ".swiftmodule");
        Directory.CreateDirectory(modules);
        var path = Path.Combine(modules, "arm64-apple-ios-simulator.swiftinterface");
        File.WriteAllText(path, $"// swift-module-flags: -module-name {name}\n{declaration}\n");
        File.WriteAllText(Path.Combine(searchPath, name + ".framework", name), "binary");
        return path;
    }

    // ---- the IR pass inside the wrapper compile ----

    /// <summary>
    /// Answers the wrapper compile as a successful toolchain would, and the IR pass with canned IR
    /// written where it asks (or a failure).
    /// </summary>
    private sealed class IrRunner : ICommandRunner
    {
        private readonly MockCommandRunner _inner = new() { SynthesizeMachOOutputs = true };
        private readonly string _ir;
        private readonly int _irExit;
        private readonly string? _probeIr;

        public IrRunner(string ir, int irExit = 0, string? probeIr = null)
        {
            _ir = ir;
            _irExit = irExit;
            _probeIr = probeIr;
            _inner.SetResponse("--show-sdk-path", 0, "/sdk/path");
        }

        public List<string> Swiftc { get; } = new();

        /// <summary>Each probe source as swiftc was given it.</summary>
        public List<string> ProbeSources { get; } = new();

        public (int ExitCode, string StdOut, string StdErr) Run(string command, string arguments, int timeoutMs = 30000)
        {
            if (arguments.StartsWith("swiftc ", StringComparison.Ordinal))
                Swiftc.Add(arguments);
            if (!arguments.Contains("-emit-ir", StringComparison.Ordinal))
                return _inner.Run(command, arguments, timeoutMs);
            var output = Regex.Match(arguments, "-o \"([^\"]+)\"");
            if (arguments.Contains("LoweringProbe", StringComparison.Ordinal))
            {
                ProbeSources.Add(File.ReadAllText(Regex.Match(arguments, "\"([^\"]+\\.swift)\"$").Groups[1].Value));
                File.WriteAllText(output.Groups[1].Value, _probeIr ?? "; ModuleID = 'probe'\n");
                return (0, "", "");
            }
            if (_irExit != 0)
                return (_irExit, "", "wrapper.swift:1:1: error: something the link did not hit");
            // As swiftc does: several primary files outside a whole-module compile refuse -o and
            // write each file's module to standard error, among their diagnostics.
            var files = Regex.Matches(arguments, "\"[^\"]+\\.swift\"").Count;
            if (files > 1 && !arguments.Contains(" -wmo ", StringComparison.Ordinal))
                return output.Success
                    ? (1, "", "error: cannot specify -o when generating multiple output files")
                    : (0, "", _ir + "\nwrapper.swift:1:1: warning: a diagnostic between modules\n" + _ir);
            if (!output.Success)
                return (0, _ir, "");
            File.WriteAllText(output.Groups[1].Value, _ir);
            return (0, "", "");
        }
    }

    private string WriteWrapperSources()
    {
        var framework = Path.Combine(_dir, "source-fw");
        Directory.CreateDirectory(framework);
        File.WriteAllText(Path.Combine(framework, "Info.plist"),
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\"><dict><key>MinimumOSVersion</key><string>16.0</string></dict></plist>\n");
        var dylib = Path.Combine(framework, "TestLib");
        File.WriteAllText(dylib, "");
        File.WriteAllText(Path.Combine(_dir, "Swift.TestLib.swift"), """
            import Foundation
            @_silgen_name("good_func")
            public func good_func(_self: UnsafeMutableRawPointer) {
                let x = 1
            }
            """);
        return dylib;
    }

    [Fact]
    public void Compile_EmitsTheIrOfTheLinkedWrapper_WithTheLinkCompilesFrontendFlags()
    {
        var dylib = WriteWrapperSources();
        var runner = new IrRunner("; ModuleID = 'Swift.TestLib.swift'\n" + DeclaredIr + "\n");
        var collection = Collection();

        var result = SwiftWrapperCompiler.Compile(_dir, "TestLib", "/fw/search", dylib, NullLogger.Instance, runner,
            lowering: collection.BeginPass(null));

        Assert.NotNull(result);
        var link = Assert.Single(runner.Swiftc, a => a.Contains("-emit-library", StringComparison.Ordinal));
        var ir = Assert.Single(runner.Swiftc, a => a.Contains("-emit-ir", StringComparison.Ordinal));
        Assert.True(runner.Swiftc.IndexOf(ir) > runner.Swiftc.IndexOf(link), "the IR pass runs only after the link");
        // Everything that decides how swiftc reads and lowers the wrapper is the link's own.
        const string moduleName = "-module-name TestLibSwiftBindings ";
        var frontend = link["swiftc -emit-library ".Length..(link.IndexOf(moduleName, StringComparison.Ordinal) + moduleName.Length)];
        Assert.StartsWith("swiftc -emit-ir -parse-as-library " + frontend, ir);
        Assert.Contains("-target arm64-apple-ios16.0-simulator ", frontend);
        Assert.Contains("-sdk \"/sdk/path\" ", frontend);
        Assert.DoesNotContain("-Xlinker", ir);
        // The same post-processed source the wrapper's compile step compiled for that link.
        var compile = Assert.Single(runner.Swiftc, a => a.StartsWith("swiftc -c ", StringComparison.Ordinal));
        Assert.DoesNotContain(".swift\"", link);
        var linkedFile = Regex.Match(compile, "\"([^\"]+\\.swift)\"").Groups[1].Value;
        Assert.EndsWith($"\"{linkedFile}\"", ir);

        var receipt = Assert.Single(collection.Receipt([], out var why)!.Receipts);
        Assert.Null(why);
        var slice = receipt.Slices["arm64-apple-ios15.0-simulator"];
        Assert.Equal("swiftcc void (ptr noalias sret, i64, ptr, ptr)", slice.Symbols[Declared]);
        // The bound framework ships no ABI descriptor here, so the probe has nothing to write a call from.
        Assert.Equal(SwiftLoweringProbe.NoDescriptorReason("TestLib"), slice.Unobserved![Absent]);
        Assert.Empty(runner.ProbeSources);
        var source = Assert.Single(slice.Sources);
        Assert.Equal((SwiftEvidenceSource.WrapperRole, "TestLibSwiftBindings"), (source.Role, source.Name));
        Assert.Equal(SwiftWrapperLoweringEvidence.WrapperFlags("arm64-apple-ios16.0-simulator").ToArray(), source.Flags.ToArray());
        Assert.StartsWith("sha256:", source.Digest);
    }

    /// <summary>
    /// A bound framework whose slice ships an ABI descriptor is probed after the wrapper IR pass, with the
    /// link's frontend flags under the probe's own module name, and the probe's IR shows what the
    /// wrapper's does not, recorded with the probe as a source.
    /// </summary>
    [Fact]
    public void Compile_ProbesTheTargetsTheWrapperDoesNotDefine_WithTheLinksFrontendFlags()
    {
        var dylib = WriteWrapperSources();
        var search = Path.Combine(_dir, "slice");
        var modules = Path.Combine(search, "TestLib.framework", "Modules", "TestLib.swiftmodule");
        Directory.CreateDirectory(modules);
        // The descriptor declares the dictionary subscript getter the runtime sidecar targets.
        File.WriteAllText(Path.Combine(modules, "arm64-apple-ios-simulator.abi.json"), $$$"""
            {"ABIRoot": {"kind": "Root", "name": "TopLevel", "children": [
              {"kind": "TypeDecl", "name": "Dictionary", "printedName": "Dictionary", "declKind": "Struct", "moduleName": "Swift",
               "genericSig": "<τ_0_0, τ_0_1 where τ_0_0 : Swift.Hashable>", "children": [
                {"kind": "Subscript", "name": "subscript", "printedName": "subscript(_:)", "declKind": "Subscript", "moduleName": "Swift",
                 "children": [{"kind": "TypeNominal", "name": "Optional", "printedName": "τ_0_1?"}, {"kind": "TypeNominal", "name": "GenericTypeParam", "printedName": "τ_0_0"}],
                 "accessors": [{"kind": "Accessor", "name": "Get", "printedName": "Get()", "declKind": "Accessor", "accessorKind": "get",
                                "mangledName": "{{{Absent}}}", "children": [{"kind": "TypeNominal", "name": "Optional", "printedName": "τ_0_1?"}]}]}]}]}}
            """);
        var probeIr = $"; ModuleID = 'probe'\ndeclare swiftcc void @\"{Absent}\"(ptr noalias sret(%swift.opaque), ptr, ptr, ptr, ptr, ptr) #0\n";
        var runner = new IrRunner("; ModuleID = 'Swift.TestLib.swift'\n" + DeclaredIr + "\n", probeIr: probeIr);
        var collection = Collection();

        Assert.NotNull(SwiftWrapperCompiler.Compile(_dir, "TestLib", search, dylib, NullLogger.Instance, runner,
            lowering: collection.BeginPass(null)));

        var link = Assert.Single(runner.Swiftc, a => a.Contains("-emit-library", StringComparison.Ordinal));
        var irs = runner.Swiftc.Where(a => a.Contains("-emit-ir", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, irs.Count);
        Assert.DoesNotContain("LoweringProbe", irs[0]);
        // Everything the link reads the wrapper with but its module name.
        var shared = link["swiftc -emit-library ".Length..link.IndexOf("-module-name ", StringComparison.Ordinal)];
        Assert.StartsWith("swiftc -emit-ir -parse-as-library " + shared + "-module-name TestLibSwiftBindingsLoweringProbe ", irs[1]);
        Assert.Contains("import TestLib", Assert.Single(runner.ProbeSources));

        var slice = collection.Receipt([], out _)!.Receipts.Single().Slices["arm64-apple-ios15.0-simulator"];
        Assert.Equal("swiftcc void (ptr noalias sret, i64, ptr, ptr)", slice.Symbols[Declared]);
        Assert.Equal("swiftcc void (ptr noalias sret, ptr, ptr, ptr, ptr, ptr)", slice.Symbols[Absent]);
        var probe = Assert.Single(slice.Sources, s => s.Role == SwiftEvidenceSource.ProbeRole);
        Assert.Equal("TestLibSwiftBindingsLoweringProbe", probe.Name);
        Assert.Equal(SwiftWrapperLoweringEvidence.WrapperFlags("arm64-apple-ios16.0-simulator").ToArray(), probe.Flags.ToArray());
        // The probe's source and IR are removed with the compile.
        Assert.Empty(Directory.GetFiles(_dir, "*LoweringProbe*", SearchOption.AllDirectories));
    }

    /// <summary>
    /// A wrapper of two source files (the generated wrapper and a hand-written <c>*.Wrapper.swift</c>
    /// shim staged beside it) still collects its receipt: the IR pass compiles both as one module into
    /// one IR file, with the link's frontend flags, and reads the generated wrapper's targets from it.
    /// </summary>
    [Fact]
    public void Compile_AWrapperOfSeveralSourceFiles_StillCollectsItsReceipt()
    {
        var dylib = WriteWrapperSources();
        File.WriteAllText(Path.Combine(_dir, "TestLibShims.Wrapper.swift"), """
            import Foundation
            @_cdecl("testlib_shim")
            public func testlib_shim() -> Int { 1 }
            """);
        var runner = new IrRunner("; ModuleID = 'TestLibSwiftBindings'\n" + DeclaredIr + "\n");
        var collection = Collection();

        Assert.NotNull(SwiftWrapperCompiler.Compile(_dir, "TestLib", "/fw/search", dylib, NullLogger.Instance, runner,
            lowering: collection.BeginPass(null)));

        var compile = Assert.Single(runner.Swiftc, a => a.StartsWith("swiftc -c ", StringComparison.Ordinal));
        var ir = Assert.Single(runner.Swiftc, a => a.Contains("-emit-ir", StringComparison.Ordinal));
        Assert.Equal(2, Regex.Matches(compile, "\"[^\"]+\\.swift\"").Count);
        Assert.Equal(2, Regex.Matches(ir, "\"[^\"]+\\.swift\"").Count);
        Assert.Contains(" -wmo ", ir);
        var receipt = collection.Receipt([], out var why);
        Assert.Null(why);
        Assert.Equal("swiftcc void (ptr noalias sret, i64, ptr, ptr)",
            receipt!.Receipts.Single().Slices["arm64-apple-ios15.0-simulator"].Symbols[Declared]);
    }

    /// <summary>
    /// The IR pass's arguments against the selected swiftc: a single file and several files each come
    /// back as one IR module in the named file, holding every file's definitions.
    /// </summary>
    [SkippableTheory]
    [InlineData(1)]
    [InlineData(2)]
    public void IrPassArguments_WriteOneIrModuleOfEverySourceFile_UnderTheSelectedSwiftc(int fileCount)
    {
        Skip.IfNot(SwiftLoweringOracle.IsAvailable, "xcrun and an iOS simulator SDK are required");
        var files = Enumerable.Range(0, fileCount).Select(i =>
        {
            var path = Path.Combine(_dir, $"Part{i}.Wrapper.swift");
            File.WriteAllText(path, $"public func part{i}() -> Int {{ {i} }}\n");
            return path;
        }).ToList();
        var irPath = Path.Combine(_dir, "Parts.ll");

        var (exit, _, stderr) = new SystemCommandRunner().Run("xcrun",
            SwiftWrapperCompiler.IrPassArguments("-module-name Parts ", files, irPath), timeoutMs: 120_000);

        Assert.True(exit == 0, stderr);
        var modules = SwiftIrModule.ParseModules(new StringReader(File.ReadAllText(irPath)));
        var module = Assert.Single(modules);
        for (var i = 0; i < fileCount; i++)
            Assert.Contains(module.Functions.Keys, k => k.Contains($"part{i}", StringComparison.Ordinal));
    }

    // ---- a routing request that wrote no receipt (SWIFTBIND134) ----

    private void WriteGuards(bool pending, string module = Artifact)
    {
        var document = new SwiftTransitionGuardDocument
        {
            Schema = SwiftTransitionGuardDocument.SchemaVersion,
            Module = module,
            Namespace = module,
            Transitions = [new SwiftTransitionGuardTransition("T0", "Import", "Kit::Make", Declared, (ulong)SwiftTransitionFacts.LoweredSignature, "LoweredSignature", "no swiftc lowering evidence was joined", pending)],
            Sites = [new SwiftTransitionGuardSite("Kit::Make", "Kit.Make()", "Method", "Make", "Kit", true, true, ["T0"])],
        };
        File.WriteAllText(Path.Combine(_dir, SwiftTransitionGuardDocument.FileName(module)), document.ToJson());
    }

    private BindingsGenerator.WrapperRoutingRequest Routing(SwiftWrapperLoweringEvidence? lowering, bool route = true, string? notCollected = null) =>
        new(_dir, Artifact, route, lowering, Path.Combine(_dir, "swift-lowering-receipt.json"), "ios",
            WrapperBuildOutcome.From(null, new InvalidOperationException("unused")), [],
            _ => throw new InvalidOperationException("no relink"), () => { }, notCollected);

    /// <summary>
    /// A build asked to route its bridges whose IR pass wrote no receipt, while a member is still only
    /// waiting on a receipt to be routed, names why and the member it leaves guarded.
    /// </summary>
    [Fact]
    public void UnroutedBridgesCause_AReceiptThatWasNotWritten_WithAPendingMember_NamesWhy()
    {
        WriteGuards(pending: true);
        var collection = Collection();
        collection.BeginPass(null).Fail("arm64-apple-ios16.0-simulator", "swiftc -emit-ir wrote no IR");
        var logger = new ListLogger();

        var why = BindingsGenerator.UnroutedBridgesCause(Routing(collection), logger);

        Assert.Contains("swiftc -emit-ir wrote no IR", why);
        var error = Assert.Single(logger.Errors);
        Assert.Contains(BindingsGenerator.UnroutedBridgesCode, error);
        Assert.Contains("Kit.Make()", error);
        Assert.Contains("SwiftRouteBridges", error);
    }

    [Fact]
    public void UnroutedBridgesCause_ACollectionThatNeverStarted_NamesItsReason()
    {
        WriteGuards(pending: true);

        var why = BindingsGenerator.UnroutedBridgesCause(
            Routing(null, notCollected: "its wrapper's slices cannot all be resolved (no device SDK)"), new ListLogger(), () => Compiler);

        Assert.Equal("its wrapper's slices cannot all be resolved (no device SDK)", why);
    }

    [Theory]
    [InlineData(false, true, true)]   // routing not asked for
    [InlineData(true, false, true)]   // nothing waits on a receipt
    [InlineData(true, true, false)]   // an unqualified compiler: no receipt could route anything
    public void UnroutedBridgesCause_IsNull_WhenNoMemberWasLeftRoutable(bool route, bool pending, bool qualified)
    {
        WriteGuards(pending);
        var logger = new ListLogger();

        var why = BindingsGenerator.UnroutedBridgesCause(
            Routing(null, route), logger, () => qualified ? Compiler : "Apple Swift version 5.9 (swiftlang-5.9.0.128.108)");

        Assert.Null(why);
        Assert.Empty(logger.Errors);
    }

    [Fact]
    public void UnroutedBridgesCause_ReadsOnlyTheModulesOwnGuards()
    {
        WriteGuards(pending: true, module: "OtherKit");

        Assert.Null(BindingsGenerator.UnroutedBridgesCause(Routing(null), new ListLogger(), () => Compiler));
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Errors { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Error)
                Errors.Add(formatter(state, exception));
        }
    }

    [Fact]
    public void Compile_AFailedIrPass_StillShipsTheWrapper_ButLeavesNoReceipt()
    {
        var dylib = WriteWrapperSources();
        var collection = Collection();

        var result = SwiftWrapperCompiler.Compile(_dir, "TestLib", "/fw/search", dylib, NullLogger.Instance, new IrRunner("", irExit: 1),
            lowering: collection.BeginPass(null));

        Assert.NotNull(result);
        Assert.True(Directory.Exists(result!.XCFrameworkPath));
        Assert.Null(collection.Receipt([], out var why));
        Assert.Contains("swiftc -emit-ir exited 1: wrapper.swift:1:1: error: something the link did not hit", why);
    }

    [Fact]
    public void Compile_IrThatShowsNoModule_LeavesNoReceipt()
    {
        var dylib = WriteWrapperSources();
        var collection = Collection();

        SwiftWrapperCompiler.Compile(_dir, "TestLib", "/fw/search", dylib, NullLogger.Instance, new IrRunner(""),
            lowering: collection.BeginPass(null));

        Assert.Null(collection.Receipt([], out var why));
        Assert.Contains("wrote no IR", why);
    }

    [Fact]
    public void Compile_WithoutCollection_RunsNoIrPass()
    {
        var dylib = WriteWrapperSources();
        var runner = new IrRunner(DeclaredIr);

        Assert.NotNull(SwiftWrapperCompiler.Compile(_dir, "TestLib", "/fw/search", dylib, NullLogger.Instance, runner));

        Assert.Contains(runner.Swiftc, a => a.Contains("-emit-library", StringComparison.Ordinal));
        Assert.DoesNotContain(runner.Swiftc, a => a.Contains("-emit-ir", StringComparison.Ordinal));
    }
}
