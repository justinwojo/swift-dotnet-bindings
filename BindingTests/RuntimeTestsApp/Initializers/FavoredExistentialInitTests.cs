// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Initializers;

/// <summary>
/// <c>TipPopoverHost</c>'s favored <c>init(_: any PopoverTip, anchor:actionHandler:)</c> binds with
/// its unbindable defaults trimmed, so the type is constructible; the <c>some PopoverTip</c> twin's
/// specializations, whose calls Swift resolves to the favored declaration, are refused rather than
/// bound to it. The route each initializer records proves the favored one ran, for a Swift
/// conformer, the type-erased conformer and a C# implementation, and that Swift filled the
/// defaults (no anchor).
/// </summary>
public class FavoredExistentialInitTests : TestBase
{
    public FavoredExistentialInitTests(TestResults results) : base(results) { }

    sealed class ManagedTip : IPopoverTip
    {
        public string Title => "managed";
    }

    public void TestConcreteTipTypesUseFavoredPopoverInitializer()
    {
        using var swift = new BasicPopoverTip("basic");
        using var erasedSource = new BasicPopoverTip("erased");
        using var erased = new AnyPopoverTip(erasedSource);
        var managed = new ManagedTip();
        // Preserve the concrete argument types so a reintroduced specialization can win overload resolution.
        var cases = new (string Name, Func<TipPopoverHost> Create)[]
        {
            ("basic", () => new TipPopoverHost(swift)),
            ("erased", () => new TipPopoverHost(erased)),
            ("managed", () => new TipPopoverHost(managed)),
        };
        foreach (var (name, create) in cases)
        {
            using var host = create();
            AssertEqual($"any:{name}", host.Route, $"TipPopoverHost({name}): favored existential initializer");
            AssertFalse(host.Anchored, $"TipPopoverHost({name}): default anchor is nil");
        }
    }

    public void TestFailableClass_RunsTheFavoredInit()
    {
        using var tip = new BasicPopoverTip("gated");
        AssertTrue(TipGateHost.TryCreate(tip, out var host), "init?(_: any PopoverTip, …) succeeded");
        using (host)
        {
            AssertEqual("any:gated", host.Route, "the favored failable init ran");
            AssertFalse(host.Anchored, "anchor defaulted to nil");
        }

        using var empty = new BasicPopoverTip("");
        AssertFalse(TipGateHost.TryCreate(empty, out _), "TipGateHost(empty title): reports Swift nil");
    }

    public void TestFailableClassBesideALabelledConstructor_RunsTheFavoredInit()
    {
        using var tip = new BasicPopoverTip("labelled");
        AssertTrue(TipGateLabelledHost.TryCreate(tip, out var host), "init?(_: any PopoverTip, …) succeeded beside init(fallback:)");
        using (host)
        {
            AssertEqual("any:labelled", host.Route, "the favored failable init ran");
        }
        using var fallback = new TipGateLabelledHost(tip);
        AssertEqual("fallback:labelled", fallback.Route, "init(fallback:) is still the constructor");
        using var empty = new BasicPopoverTip("");
        AssertFalse(TipGateLabelledHost.TryCreate(empty, out _), "init? returned nil for an empty title");
    }

    public void TestTrailingLineDefault_RunsTheFavoredInit()
    {
        using var tip = new BasicPopoverTip("lined");
        using var host = new TipLineHost(tip);
        AssertEqual("any:lined", host.Route, "init(_: any PopoverTip, anchor:line:) ran");
        AssertFalse(host.Anchored, "anchor defaulted to nil");
        AssertTrue(host.Line > 0, "Swift filled #line");
    }

    public void TestConcreteTipTypesUseFavoredEdgeInitializer()
    {
        using var swift = new BasicPopoverTip("edge");
        using var erasedSource = new BasicPopoverTip("erased");
        using var erased = new AnyPopoverTip(erasedSource);
        var managed = new ManagedTip();
        var cases = new (string Name, Func<TipEdgeHost> Create)[]
        {
            ("edge", () => new TipEdgeHost(swift)),
            ("erased", () => new TipEdgeHost(erased)),
            ("managed", () => new TipEdgeHost(managed)),
        };
        foreach (var (name, create) in cases)
        {
            using var host = create();
            AssertEqual($"any:{name}", host.Route, $"TipEdgeHost({name}): favored existential initializer");
            AssertFalse(host.Edged, $"TipEdgeHost({name}): default arrow edge is nil");
        }
    }
}
