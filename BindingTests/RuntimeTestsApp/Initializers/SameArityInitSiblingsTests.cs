// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Initializers;

/// <summary>
/// Runtime gate for a trimmed default-parameter constructor beside a sibling initializer
/// of the same arity but different parameter types (<c>SameArityInitSiblings</c>).
///
/// <c>init(url:label:config:)</c> trims to <c>(url, label)</c>, which has the arity of the
/// sibling <c>init(data:config:)</c>. No call binds both (<c>NSUrl</c>/<c>string?</c> against
/// <c>byte[]</c>/<c>SameArityInitConfig</c>), so the trimmed constructor must be emitted; it
/// once was suppressed on arity alone, and this file then failed to compile. Each call must
/// reach its own initializer and let Swift fill the defaults it leaves out.
/// </summary>
public class SameArityInitSiblingsTests : TestBase
{
    public SameArityInitSiblingsTests(TestResults results) : base(results) { }

    static global::Foundation.NSUrl ReportUrl() =>
        global::Foundation.NSUrl.FromString("https://example.com/files/report.pdf")!;

    public void TestTrimmedUrlLabelConstructorFillsTheConfigDefault()
    {
        using var url = ReportUrl();
        using var named = new SameArityInitSiblings(url, "named");
        AssertEqual("url:report.pdf", named.Source, "(url, label) reaches the URL initializer");
        AssertEqual("named", named.Label, "(url, label) passes the label");
        AssertEqual(3, (int)named.Scale, "(url, label) uses the default scale");

        using var defaulted = new SameArityInitSiblings(url);
        AssertEqual("url:report.pdf", defaulted.Source, "(url) reaches the URL initializer");
        AssertEqual("none", defaulted.Label, "(url) uses the default nil label");
        AssertEqual(3, (int)defaulted.Scale, "(url) uses the default scale");

        using var full = new SameArityInitSiblings(url, null, new SameArityInitConfig(scale: 7));
        AssertEqual("url:report.pdf", full.Source, "(url, nil, config) reaches the URL initializer");
        AssertEqual("none", full.Label, "(url, nil, config) passes nil");
        AssertEqual(7, (int)full.Scale, "(url, nil, config) passes the scale");
    }

    public void TestSameAritySiblingReachesTheDataInitializer()
    {
        using var full = new SameArityInitSiblings(new byte[] { 1, 2, 3, 4, 5 }, new SameArityInitConfig(scale: 9));
        AssertEqual("data:5", full.Source, "(data, config) reaches the Data initializer");
        AssertEqual("none", full.Label, "(data, config) sets no label");
        AssertEqual(9, (int)full.Scale, "(data, config) passes the scale");

        using var trimmed = new SameArityInitSiblings(new byte[] { 1, 2 });
        AssertEqual("data:2", trimmed.Source, "(data) reaches the Data initializer");
        AssertEqual(3, (int)trimmed.Scale, "(data) uses the default scale");
    }

    public void TestFailableTrimAndAnEmptyTupleSiblingEachReachTheirInitializer()
    {
        AssertTrue(FailableTrimSiblingGauge.TryCreate(7, out var trimmed), "(reading) builds");
        using (trimmed)
        {
            AssertEqual("reading", trimmed!.Source, "TryCreate(int) reaches init?(reading:config:)");
            AssertEqual(21, (int)trimmed.Reading, "(reading) leaves config to Swift's default (scale 3)");
        }
        AssertTrue(FailableTrimSiblingGauge.TryCreateWithFallback(5, out var fallback), "(fallback) builds");
        using (fallback)
        {
            AssertEqual("fallback", fallback!.Source, "TryCreateWithFallback reaches init?(fallback:unused:)");
            AssertEqual(5, (int)fallback.Reading, "(fallback) passes its argument");
        }
        AssertFalse(FailableTrimSiblingGauge.TryCreate(-1, out _), "a failing init returns false");
    }
}
