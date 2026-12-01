// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

#pragma warning disable SB0001 // CallConvSwift P/Invoke warning

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Tests the ValueProvider pattern:
/// - Protocol with required members + extension defaults
/// - Concrete types implementing the protocol interface at compile time
/// - SetValueProvider pattern: passing concrete types through protocol-typed parameters
/// - GradientProvider construction with array properties
///
/// Exercises the phantom defaults fix (L1) and GradientValueProvider coverage (L3).
/// </summary>
public class ValueProviderPatternTests : TestBase
{
    public ValueProviderPatternTests(TestResults results) : base(results) { }

    public void TestGradientProviderConstruction()
    {
        using var colors = new Swift.SwiftArray<double>(new double[] { 1.0, 0.0, 0.0, 0.0, 1.0, 0.0 });
        using var locations = new Swift.SwiftArray<double>(new double[] { 0.0, 1.0 });
        using var provider = new GradientProvider(colors: colors, locations: locations);
        AssertTrue(typeof(IValueProviding).IsAssignableFrom(typeof(GradientProvider)),
            "GradientProvider implements IValueProviding");
        AssertEqual(2, provider.StopCount(), "GradientProvider stop count");
        AssertEqual("gradient", provider.ValueKind, "GradientProvider.ValueKind");
        AssertFalse(provider.HasUpdate(frame: 0.0), "GradientProvider default HasUpdate");

        using var container = new AnimationContainer();
        using var keypath = new AnimKeypath(keypath: "**.Gradient Fill.Colors");
        container.SetProvider(provider, keypath: keypath);
        AssertEqual("gradient", container.ValueKindForKeypath("**.Gradient Fill.Colors"),
            "GradientProvider resolves from container keypath");
    }

    public void TestFloatProviderConstruction()
    {
        using var provider = new FloatProvider(floatValue: 42.5);
        AssertTrue(typeof(IValueProviding).IsAssignableFrom(typeof(FloatProvider)),
            "FloatProvider implements IValueProviding");
        AssertEqual("float", provider.ValueKind, "FloatProvider.ValueKind concrete getter");
        AssertTrue(provider.HasUpdate(frame: 0.0), "FloatProvider concrete HasUpdate override");

        var iface = (IValueProviding)provider;
        AssertEqual("float", iface.ValueKind, "FloatProvider.ValueKind via IValueProviding");
        AssertTrue(iface.HasUpdate(frame: 0.0), "FloatProvider HasUpdate override via IValueProviding");

        using var container = new AnimationContainer();
        using var keypath = new AnimKeypath(keypath: "**.Opacity");
        container.SetProvider(provider, keypath: keypath);
        AssertEqual(1, container.GetProviderCount(), "Container holds one FloatProvider");
        AssertEqual("float", container.ValueKindForKeypath("**.Opacity"), "FloatProvider resolves from container keypath");
    }

    public void TestColorProviderConstruction()
    {
        using var provider = new ColorProvider(r: 1.0, g: 0.5, b: 0.25, a: 1.0);
        AssertTrue(typeof(IValueProviding).IsAssignableFrom(typeof(ColorProvider)),
            "ColorProvider implements IValueProviding");
        AssertEqual("color", provider.ValueKind, "ColorProvider.ValueKind");
        AssertFalse(provider.HasUpdate(frame: 0.0), "ColorProvider concrete extension default");
        AssertFalse(((IValueProviding)provider).HasUpdate(frame: 0.0),
            "ColorProvider injected HasUpdate default via IValueProviding");

        using var container = new AnimationContainer();
        using var keypath = new AnimKeypath(keypath: "**.Fill 1.Color");
        container.SetProvider(provider, keypath: keypath);
        AssertEqual("color", container.ValueKindForKeypath("**.Fill 1.Color"),
            "ColorProvider resolves from container keypath");
    }

    public void TestMultipleProviders()
    {
        using var container = new AnimationContainer();
        using var floatProvider = new FloatProvider(floatValue: 1.0);
        using var colorProvider = new ColorProvider(r: 0.0, g: 1.0, b: 0.0, a: 1.0);
        using var colors = new Swift.SwiftArray<double>(new double[] { 0.5, 0.5, 0.5 });
        using var locations = new Swift.SwiftArray<double>(new double[] { 0.0, 0.5, 1.0 });
        using var gradientProvider = new GradientProvider(colors: colors, locations: locations);
        using var opacity = new AnimKeypath(keypath: "**.Opacity");
        using var fill = new AnimKeypath(keypath: "**.Fill.Color");
        using var gradient = new AnimKeypath(keypath: "**.Gradient");

        container.SetProvider(floatProvider, keypath: opacity);
        container.SetProvider(colorProvider, keypath: fill);
        container.SetProvider(gradientProvider, keypath: gradient);
        AssertEqual(3, container.GetProviderCount(), "Container keeps all three provider registrations");
        AssertEqual("float", container.ValueKindForKeypath("**.Opacity"), "Opacity keypath resolves to FloatProvider");
        AssertEqual("color", container.ValueKindForKeypath("**.Fill.Color"), "Fill keypath resolves to ColorProvider");
        AssertEqual("gradient", container.ValueKindForKeypath("**.Gradient"), "Gradient keypath resolves to GradientProvider");
        AssertTrue(container.HasUpdateForKeypath("**.Opacity", frame: 0.0), "FloatProvider override through the container");
        AssertFalse(container.HasUpdateForKeypath("**.Fill.Color", frame: 0.0), "ColorProvider default through the container");
    }

    public void TestGetProviderKindFreeFunction()
    {
        using var colors = new Swift.SwiftArray<double>(new double[] { 1.0 });
        using var locations = new Swift.SwiftArray<double>(new double[] { 0.0 });
        using var provider = new GradientProvider(colors: colors, locations: locations);
        AssertEqual("gradient", Functions.GetProviderKind(provider), "GetProviderKind through a GradientProvider existential");
    }

    public void TestCheckProviderUpdateFreeFunction()
    {
        using var fp = new FloatProvider(floatValue: 1.0);
        using var cp = new ColorProvider(r: 0.0, g: 0.0, b: 0.0, a: 1.0);
        AssertTrue(Functions.CheckProviderUpdate(fp, frame: 30.0),
            "checkProviderUpdate(FloatProvider) should be true");
        AssertFalse(Functions.CheckProviderUpdate(cp, frame: 30.0),
            "checkProviderUpdate(ColorProvider) should be false");
        TestLogger.Info("checkProviderUpdate dispatches correctly");
    }

    // Native conformers supply the HasUpdate slot, including those using the Swift extension default.
    // The fallback body must stay unpoisoned so callers can use their interface dispatch.

    public void TestHasUpdateDIMDefaultCarriesNoObsoletePoison()
    {
        var method = typeof(IValueProviding).GetMethod("HasUpdate");
        AssertTrue(method is not null, "IValueProviding.HasUpdate resolves");
        var obsolete = method!.GetCustomAttribute<System.ObsoleteAttribute>();
        AssertTrue(obsolete is null, "HasUpdate DIM default carries no [Obsolete] poison");
        // A default interface method has a body, so it is virtual but NOT abstract.
        AssertFalse(method!.IsAbstract, "HasUpdate is a DIM default (has a body), not an abstract requirement");
        TestLogger.Info("IValueProviding.HasUpdate is a bare, unpoisoned DIM default");
    }
}
