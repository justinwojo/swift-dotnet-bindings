// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Properties;

/// <summary>
/// Property accessor wrappers were named by joining the type path and the property name with
/// underscores, so <c>WrapperSymbolOuter.Inner.label</c>, <c>WrapperSymbolOuter_Inner.label</c>
/// and <c>WrapperSymbolOuter.Inner_label</c> shared one wrapper and two of them called the first
/// one's getter. The colliding properties have the same type, so the calls agree on arity and
/// register widths and only the value shows which getter ran. Each marker differs, and the
/// getters fold it into what they return.
/// </summary>
public class WrapperSymbolCollisionTests : TestBase
{
    public WrapperSymbolCollisionTests(TestResults results) : base(results) { }

    public void TestStringPropertiesReadTheirOwnGetters()
    {
        using var outer = new WrapperSymbolOuter();
        using var inner = new WrapperSymbolOuter.Inner();
        using var sibling = new WrapperSymbolOuter_Inner();

        AssertEqual("outer.Inner_label:1", outer.Inner_label, "WrapperSymbolOuter.Inner_label");
        AssertEqual("outer.inner.label:2", inner.Label, "WrapperSymbolOuter.Inner.label");
        AssertEqual("outer_inner.label:3", sibling.Label, "WrapperSymbolOuter_Inner.label");
    }

    public void TestInt64PropertiesReadTheirOwnGetters()
    {
        using var outer = new WrapperSymbolOuter();
        using var inner = new WrapperSymbolOuter.Inner();
        using var sibling = new WrapperSymbolOuter_Inner();

        AssertEqual(101L, outer.Inner_code, "WrapperSymbolOuter.Inner_code");
        AssertEqual(202L, inner.Code, "WrapperSymbolOuter.Inner.code");
        AssertEqual(303L, sibling.Code, "WrapperSymbolOuter_Inner.code");
    }

    public void TestStoredMarkersReadAndWriteTheirOwnStorage()
    {
        // `WrapperSymbolOuter.Inner.marker` and `WrapperSymbolOuter_Inner.marker` shared their
        // getter and setter symbols too.
        using var inner = new WrapperSymbolOuter.Inner();
        using var sibling = new WrapperSymbolOuter_Inner();

        AssertEqual(2L, inner.Marker, "Inner.marker initial");
        AssertEqual(3L, sibling.Marker, "WrapperSymbolOuter_Inner.marker initial");

        inner.Marker = 20;
        sibling.Marker = 30;
        AssertEqual(20L, inner.Marker, "Inner.marker after write");
        AssertEqual(30L, sibling.Marker, "WrapperSymbolOuter_Inner.marker after write");
        AssertEqual("outer.inner.label:20", inner.Label, "Inner getter sees its own write");
        AssertEqual("outer_inner.label:30", sibling.Label, "sibling getter sees its own write");
    }
}
