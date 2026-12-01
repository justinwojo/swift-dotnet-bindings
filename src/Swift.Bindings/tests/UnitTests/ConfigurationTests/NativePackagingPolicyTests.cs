// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests
{
    /// <summary>
    /// Tests for <see cref="NativePackagingPolicy"/>, the single source of truth for the
    /// "reference the source xcframework's native?" decision (Gap 2). This formula was
    /// previously inlined at every emitter/pack site, which is how the carrier term drifted
    /// (one site requiring a wrapper, others not). The contract: drop the source ONLY for a
    /// static archive that has a wrapper carrier; keep it for everything else — including a
    /// static source with no wrapper (the source is then the sole carrier and dropping it
    /// would leave the binding with no native at all).
    /// </summary>
    public class NativePackagingPolicyTests
    {
        [Theory]
        [InlineData(NativeLinkage.Static, true, false, SourceReferenceMode.WrapperAbsentFallback)]
        [InlineData(NativeLinkage.Static, false, true, SourceReferenceMode.Always)]
        [InlineData(NativeLinkage.Dynamic, true, true, SourceReferenceMode.Always)]
        [InlineData(NativeLinkage.Dynamic, false, true, SourceReferenceMode.Always)]
        public void SourcePackaging_AccountsForLinkageAndWrapperCarrier(
            NativeLinkage linkage, bool wrapperCarrierPresent, bool expectedInclude, SourceReferenceMode expectedMode)
        {
            Assert.Equal(expectedInclude,
                NativePackagingPolicy.ShouldIncludeSourceXcframework(linkage, wrapperCarrierPresent));
            Assert.Equal(expectedMode,
                NativePackagingPolicy.ResolveConsumerSourceReferenceMode(linkage, wrapperCarrierPresent));
        }
    }
}
