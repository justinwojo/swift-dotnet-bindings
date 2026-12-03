// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

public class WorkaroundRecommendationsTests
{
    [Fact]
    public void PublishedReasons_ProvideGuidanceAndAConsoleDescription()
    {
        SkipReason[] expected =
        [
            SkipReason.UnsupportedExistential,
            SkipReason.AnyTypeFallback,
            SkipReason.UnsupportedSignature,
            SkipReason.AsyncProperty,
            SkipReason.SwiftUIConstraint,
            SkipReason.CombineFramework,
            SkipReason.GenericProtocolConstraint,
            SkipReason.UnsatisfiedGenericConstraint,
            SkipReason.UnsupportedClosure,
            SkipReason.UnsupportedAsyncStream,
            SkipReason.DuplicateSignature,
            SkipReason.SwiftUIView,
            SkipReason.StaticProtocolMember,
            SkipReason.GenericTypeCallback,
            SkipReason.ActorIsolatedAsyncStream,
            SkipReason.SynthesizedCodable,
            SkipReason.UnderscorePrefixInternal,
            SkipReason.MissingHandler,
            SkipReason.UnsupportedType,
            SkipReason.ClangImporterSynthesizedType,
            SkipReason.Unknown,
        ];
        Assert.All(expected, reason =>
        {
            Assert.False(string.IsNullOrWhiteSpace(WorkaroundRecommendations.GetRecommendation(reason)), $"recommendation for {reason}");
            Assert.False(string.IsNullOrWhiteSpace(WorkaroundRecommendations.GetDescription(reason)), $"description for {reason}");
        });

        // Unknown has its own text. Reasons without specific guidance use null.
        Assert.Null(WorkaroundRecommendations.GetRecommendation(SkipReason.ModuleInternal));
        Assert.Null(WorkaroundRecommendations.GetDescription(SkipReason.ModuleInternal));
        Assert.Null(WorkaroundRecommendations.GetRecommendation((SkipReason)9999));
        Assert.Null(WorkaroundRecommendations.GetDescription((SkipReason)9999));
    }

    [Fact]
    public void GetRecommendation_UnsupportedExistential_ContainsSwiftWrapper()
    {
        var recommendation = WorkaroundRecommendations.GetRecommendation(SkipReason.UnsupportedExistential);

        Assert.Contains("Swift wrapper", recommendation);
    }

    [Fact]
    public void GetRecommendation_AsyncProperty_SuggestsAsyncMethod()
    {
        var recommendation = WorkaroundRecommendations.GetRecommendation(SkipReason.AsyncProperty);

        Assert.Contains("async method", recommendation);
    }

    [Fact]
    public void GetRecommendation_AbsentFrameworkType_DisclosesTheAuthorityBoundary()
    {
        // The absence verdict comes from authorities that cannot see sibling binding packages the
        // consuming project references, so the recommendation must say so — otherwise a reader takes
        // a false absence (the type exists, in a package the generator never inspected) as fact and
        // goes looking for a binding they already have.
        var recommendation = WorkaroundRecommendations.GetRecommendation(SkipReason.AbsentFrameworkType);

        Assert.Contains("sibling binding packages", recommendation);
        Assert.Contains("false absence", recommendation);
    }

    [Fact]
    public void GetRecommendation_DuplicateSignature_SuggestsRename()
    {
        var recommendation = WorkaroundRecommendations.GetRecommendation(SkipReason.DuplicateSignature);

        Assert.Contains("Rename", recommendation);
    }

}
