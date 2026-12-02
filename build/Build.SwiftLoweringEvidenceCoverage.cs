// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Host-only: whether the committed lowering record still covers a routed platform's corpus. The
// oracle that writes the record (`swift-lowering-oracle`) needs each qualified Xcode in turn, which no
// release job selects, so the release instead proves the record is not stale: each member the
// platform's generation plans through a bridge must have a receipt, from every qualified compiler
// family on every slice the platform claims, that shows its target as the plan predicts it. That is
// the lowering-evidence half of the transition ledger cross-check, which fails on any planned member
// the record does not make executable. The compile-only gate runs it on the iOS corpus and the tvOS
// lane on the tvOS corpus; nothing in a release regenerates the Mac Catalyst corpus, so this target
// regenerates it (or the tvOS corpus) exactly as its lane does and runs the same gates, with no app.

using System;
using Nuke.Common;
using Serilog;

partial class Build
{
    Target SwiftLoweringEvidenceCoverage => _ => _
        .OnlyWhenStatic(() => OperatingSystem.IsMacOS())
        .Description("Regenerate the Mac Catalyst (--platform maccatalyst) or tvOS (--platform tvos) corpus as its lane does and " +
                     "run its compile check and transition ledger cross-check, which fails when the committed lowering record " +
                     "has no current receipt for a member the generation plans through a bridge. The iOS corpus is the compile-only gate's.")
        // Ordering only: a standalone sink must join the sinks' total order, or Nuke --strict rejects
        // every plan ("Incomplete target definition order").
        .After(MultiToolchainPackageTests)
        .Executes(() =>
        {
            var platform = ResolvedPlatform;
            if (platform.Name == ApplePlatform.MacCatalyst.Name)
            {
                Log.Information("=== Lowering-evidence coverage of the Mac Catalyst corpus ===");
                RegenerateAndGateCatalystCorpus(platform);
            }
            else if (platform.Name == ApplePlatform.TvOS.Name)
            {
                Log.Information("=== Lowering-evidence coverage of the tvOS corpus ===");
                RegenerateAndGateTvosCorpus(platform);
            }
            else
            {
                Assert.Fail("swift-lowering-evidence-coverage: pass --platform maccatalyst or --platform tvos" +
                            (platform.Name == ApplePlatform.IOS.Name
                                ? "; the iOS corpus is judged by `nuke binding-tests --compile-only`"
                                : $"; {platform.Name}'s corpus does not route through bridges"));
            }
        });
}
