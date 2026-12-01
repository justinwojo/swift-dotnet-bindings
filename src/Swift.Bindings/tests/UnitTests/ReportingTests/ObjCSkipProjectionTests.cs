// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using BindingsGeneration.ObjC;
using Xunit;

namespace BindingsGeneration.Tests;

public class ObjCSkipProjectionTests
{
    [Fact]
    public void ToSkipReason_MapsTheCompleteObjCVocabularyOneToOne()
    {
        (ObjCSkipReason Source, SkipReason Report)[] expected =
        [
            (ObjCSkipReason.UnresolvableType, SkipReason.ObjCUnresolvableType),
            (ObjCSkipReason.UnavailableApi, SkipReason.ObjCUnavailableApi),
            (ObjCSkipReason.UnsupportedConstruct, SkipReason.ObjCUnsupportedConstruct),
            (ObjCSkipReason.AccessibilityConflict, SkipReason.ObjCAccessibilityConflict),
            (ObjCSkipReason.DuplicateSignature, SkipReason.ObjCDuplicateSignature),
            (ObjCSkipReason.VariadicFunction, SkipReason.ObjCVariadicFunction),
            (ObjCSkipReason.EmptyCategory, SkipReason.ObjCEmptyCategory),
            (ObjCSkipReason.MissingNativeSymbol, SkipReason.ObjCMissingNativeSymbol),
            (ObjCSkipReason.DuplicateSelector, SkipReason.ObjCDuplicateSelector),
        ];
        Assert.Equal(Enum.GetValues<ObjCSkipReason>().Order(), expected.Select(entry => entry.Source).Order());
        Assert.Equal(expected.Length, expected.Select(entry => entry.Report).Distinct().Count());
        Assert.All(expected, entry =>
        {
            var actual = ObjCSkipProjection.ToSkipReason(entry.Source);
            Assert.Equal(entry.Report, actual);
            Assert.StartsWith("ObjC", actual.ToString(), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void ToItemKind_MapsKnownSpellingsAndTreatsUnknownKindsAsTypes()
    {
        (string Kind, BindingItemKind Expected)[] expected =
        [
            ("Method", BindingItemKind.Method),
            ("method", BindingItemKind.Method),
            ("Function", BindingItemKind.Method),
            ("Property", BindingItemKind.Property),
            ("constant", BindingItemKind.Property),
            ("class", BindingItemKind.Type),
            ("Class", BindingItemKind.Type),
            ("category", BindingItemKind.Type),
            ("Struct", BindingItemKind.Type),
            ("Delegate", BindingItemKind.Type),
            ("somethingUnknown", BindingItemKind.Type),
            ("field", BindingItemKind.Property),
            ("subscript", BindingItemKind.Subscript),
            ("Initializer", BindingItemKind.Method),
            ("init", BindingItemKind.Method),
        ];
        Assert.All(expected, entry => Assert.Equal(entry.Expected, ObjCSkipProjection.ToItemKind(entry.Kind)));
    }

    [Fact]
    public void ToSkipReason_RejectsUnmappedValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ObjCSkipProjection.ToSkipReason((ObjCSkipReason)9999));
    }

    [Fact]
    public void ToSkippedItem_CarriesNameDetailAndRecommendation()
    {
        var symbol = new ObjCSkippedSymbol(
            "Method", "FixtureTypeUtility.jsonObjectWithData",
            ObjCSkipReason.UnresolvableType, "NSJSONReadingOptions not in registry");

        var item = ObjCSkipProjection.ToSkippedItem(symbol);

        Assert.Equal(BindingItemKind.Method, item.Kind);
        Assert.Equal("FixtureTypeUtility.jsonObjectWithData", item.Name);
        Assert.Equal(SkipReason.ObjCUnresolvableType, item.Reason);
        Assert.Equal("NSJSONReadingOptions not in registry", item.Details);
        // The recommendation is populated from the shared WorkaroundRecommendations table for the
        // mapped reason — so a report consumer sees an actionable hint on every ObjC drop.
        Assert.False(string.IsNullOrEmpty(item.RecommendedWorkaround));
        Assert.Equal(WorkaroundRecommendations.GetRecommendation(SkipReason.ObjCUnresolvableType),
            item.RecommendedWorkaround);
    }
}
