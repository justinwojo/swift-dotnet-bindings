// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Unit coverage for the single-source-of-truth availability rules in
/// <see cref="AvailabilityHelpers"/>: the numeric OS-version comparer and the macCatalyst→iOS
/// floor lift shared by the Swift <c>@available</c> collector and every C#
/// <c>[SupportedOSPlatform]</c> emitter. The lift keeps the C# attribute floor in agreement with
/// the floor the force-lifted <c>@_cdecl</c> wrapper is exported at — without it a Mac Catalyst
/// consumer between the declared macCatalyst floor and the iOS floor orphans the native symbol.
/// </summary>
public class AvailabilityHelpersTests
{
    private static AvailabilityAnnotation Ann(string platform, string? introduced,
        string? deprecated = null, string? obsoleted = null) =>
        new(platform, introduced, deprecated, obsoleted, false, false, null, null);

    private static string? CatalystIntroduced(IReadOnlyList<AvailabilityAnnotation>? result) =>
        result?.FirstOrDefault(a => a.Platform == "macCatalyst")?.IntroducedVersion;

    // --- CompareOsVersions: numeric, not lexicographic ---

    [Theory]
    [InlineData("13.0", "26.0", -1)]
    [InlineData("26.0", "13.0", 1)]
    [InlineData("9.0", "10.0", -1)]   // lexicographic would flip this
    [InlineData("13", "13.0", 0)]     // missing components treated as 0
    [InlineData("17.4", "17.4", 0)]
    public void CompareOsVersions_IsComponentWiseNumeric(string left, string right, int expectedSign)
    {
        var actual = AvailabilityHelpers.CompareOsVersions(left, right);
        Assert.Equal(expectedSign, System.Math.Sign(actual));
    }

    // --- LiftMacCatalystFloorToIOS: the lift fires ---

    [Fact]
    public void Lift_RaisesExplicitCatalystFloorToIOS()
    {
        var input = new List<AvailabilityAnnotation> { Ann("iOS", "18.0"), Ann("macCatalyst", "17.0") };
        var result = AvailabilityHelpers.LiftMacCatalystFloorToIOS(input);
        Assert.Equal("18.0", CatalystIntroduced(result));
        // iOS entry is untouched.
        Assert.Equal("18.0", result!.First(a => a.Platform == "iOS").IntroducedVersion);
    }

    [Fact]
    public void Lift_UsesMaxIOSAcrossStackedAnnotations()
    {
        // Stacked parent+method+conformer floors: the lift must target the strictest iOS.
        var input = new List<AvailabilityAnnotation>
        {
            Ann("iOS", "16.0"), Ann("iOS", "26.0"), Ann("macCatalyst", "17.0"),
        };
        var result = AvailabilityHelpers.LiftMacCatalystFloorToIOS(input);
        Assert.Equal("26.0", CatalystIntroduced(result));
    }

    // --- LiftMacCatalystFloorToIOS: the lift correctly does NOT fire ---

    [Theory]
    [InlineData("18.0", null)]
    [InlineData("18.0", "20.0")]
    [InlineData("12.0", "11.0")]
    public void Lift_LeavesAbsentCatalystOrAlreadySufficientFloorsAlone(string ios, string? catalyst)
    {
        var input = new List<AvailabilityAnnotation> { Ann("iOS", ios) };
        if (catalyst is not null)
            input.Add(Ann("macCatalyst", catalyst));

        var result = AvailabilityHelpers.LiftMacCatalystFloorToIOS(input);

        Assert.Same(input, result);
        Assert.Equal(catalyst, CatalystIntroduced(result));
    }

    [Fact]
    public void Lift_NullOrEmpty_ReturnsInput()
    {
        Assert.Null(AvailabilityHelpers.LiftMacCatalystFloorToIOS(null));
        var empty = new List<AvailabilityAnnotation>();
        Assert.Same(empty, AvailabilityHelpers.LiftMacCatalystFloorToIOS(empty));
    }

    [Fact]
    public void Lift_DoesNotMutateInput()
    {
        var input = new List<AvailabilityAnnotation> { Ann("iOS", "18.0"), Ann("macCatalyst", "17.0") };
        AvailabilityHelpers.LiftMacCatalystFloorToIOS(input);
        // Original list + record are untouched (pure projection).
        Assert.Equal("17.0", input[1].IntroducedVersion);
    }

    // --- LiftMacCatalystFloorToIOS: vacuous-deprecation clamp ---

    [Theory]
    [InlineData("17.5", "17.5", null)]
    [InlineData("26.0", null, "26.0")]
    [InlineData("18.0", null, "18.0")]
    public void Lift_ClearsDeprecationOnlyBelowTheRaisedFloor(string deprecated, string? obsoleted, string? expected)
    {
        var input = new List<AvailabilityAnnotation>
        {
            Ann("iOS", "18.0"), Ann("macCatalyst", "17.0", deprecated: deprecated, obsoleted: obsoleted),
        };
        var result = AvailabilityHelpers.LiftMacCatalystFloorToIOS(input);
        var catalyst = result!.First(a => a.Platform == "macCatalyst");
        Assert.Equal("18.0", catalyst.IntroducedVersion);
        Assert.Equal(expected, catalyst.DeprecatedVersion);
        Assert.Null(catalyst.ObsoletedVersion);
    }

    // --- SelectSetterAnnotations: the one rule the Swift and C# setter walks share ---

    private static PropertyDecl Property(
        List<AvailabilityAnnotation>? propertyAnnotations,
        IReadOnlyList<AvailabilityAnnotation>? setterAnnotations) =>
        new()
        {
            Name = "value",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            AvailabilityAnnotations = propertyAnnotations,
            SetterAvailabilityAnnotations = setterAnnotations
        };

    [Theory]
    [InlineData("16.0", "17.0")]
    [InlineData("16.0", null)]
    [InlineData(null, null)]
    public void SelectSetterAnnotations_PrefersTheSetterAndFallsBackToTheProperty(
        string? propertyVersion, string? setterVersion)
    {
        var property = propertyVersion is null ? null : new List<AvailabilityAnnotation> { Ann("iOS", propertyVersion) };
        var setter = setterVersion is null ? null : new List<AvailabilityAnnotation> { Ann("iOS", setterVersion) };
        var selected = AvailabilityHelpers.SelectSetterAnnotations(Property(property, setter));

        // The parser merges the property floors into a nonempty setter list before this selection.
        if (setter is not null)
        {
            Assert.Same(setter, selected);
        }
        else if (property is not null)
        {
            Assert.Same(property, selected);
            Assert.Same(property, AvailabilityHelpers.SelectSetterAnnotations(
                Property(property, new List<AvailabilityAnnotation>())));
        }
        else
        {
            Assert.Null(selected);
        }
    }
}
