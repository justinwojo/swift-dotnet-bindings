// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#if SWIFTUI_BRIDGE

using System.Reflection;
using RuntimeTestsApp.Infrastructure;

namespace RuntimeTestsApp.SwiftUIBridge;

/// <summary>
/// The theme bridge of a <c>@MainActor</c> singleton. Its setter and getter bodies touch the
/// singleton inside the bridge's main-thread helper, which only compiles when that helper runs its
/// block on the main actor; at run time each call must reach the singleton's own property. The
/// runner calls these on the main thread, the helper's direct path.
/// </summary>
public class MainActorThemeBridgeTests : TestBase
{
    public MainActorThemeBridgeTests(TestResults results) : base(results) { }

    public void TestColorSetterReachesTheSingletonAndTheGetterReadsItBack()
    {
        var original = global::SwiftBindingsTestLib.MainActorBridgeTheme.GetAccent();
        AssertApproxEqual(0.1, original.R, 1e-3, "The getter read the singleton's initial red");
        AssertApproxEqual(0.3, original.B, 1e-3, "The getter read the singleton's initial blue");
        try
        {
            global::SwiftBindingsTestLib.MainActorBridgeTheme.SetAccent(new Swift.SwiftColor(0.25, 0.5, 0.75, 1.0));
            var read = global::SwiftBindingsTestLib.MainActorBridgeTheme.GetAccent();
            AssertApproxEqual(0.25, read.R, 1e-3, "red round-trips through the singleton");
            AssertApproxEqual(0.5, read.G, 1e-3, "green round-trips through the singleton");
            AssertApproxEqual(0.75, read.B, 1e-3, "blue round-trips through the singleton");
            AssertApproxEqual(1.0, read.A, 1e-3, "alpha round-trips through the singleton");
        }
        finally
        {
            global::SwiftBindingsTestLib.MainActorBridgeTheme.SetAccent(original);
        }
    }

    public void TestColorNamedInitReachesItsOwnProperty()
    {
        var original = global::SwiftBindingsTestLib.MainActorBridgeTheme.GetInit();
        AssertApproxEqual(0.6, original.R, 1e-3, "The getter read init's initial red, not accent's");
        AssertApproxEqual(0.4, original.B, 1e-3, "The getter read init's initial blue");
        try
        {
            global::SwiftBindingsTestLib.MainActorBridgeTheme.SetInit(new Swift.SwiftColor(0.2, 0.4, 0.8, 1.0));
            var read = global::SwiftBindingsTestLib.MainActorBridgeTheme.GetInit();
            AssertApproxEqual(0.2, read.R, 1e-3, "red round-trips through init");
            AssertApproxEqual(0.8, read.B, 1e-3, "blue round-trips through init");
            var accent = global::SwiftBindingsTestLib.MainActorBridgeTheme.GetAccent();
            AssertTrue(System.Math.Abs(accent.R - 0.2) > 1e-3, "writing init left accent alone");
        }
        finally
        {
            global::SwiftBindingsTestLib.MainActorBridgeTheme.SetInit(original);
        }
    }

    public void TestFontSetterReachesTheSingleton()
    {
        // Font has no getter in the bridge, so this is a smoke test: each call must complete on the
        // main actor without trapping in MainActor.assumeIsolated.
        global::SwiftBindingsTestLib.MainActorBridgeTheme.SetHeadline(Swift.SwiftFont.System(21));
        global::SwiftBindingsTestLib.MainActorBridgeTheme.SetHeadline(Swift.SwiftFont.Custom("Menlo", 13));
    }

    /// <summary>
    /// The bridge is a module of its own and reaches the theme through its public interface, so a
    /// property outside it (<c>@usableFromInline internal</c>, <c>@_spi</c>) gets no accessor: one
    /// would not compile. The public properties beside them keep theirs (the tests above).
    /// </summary>
    public void TestPropertiesOutsideThePublicInterfaceGetNoAccessor()
    {
        var theme = typeof(global::SwiftBindingsTestLib.MainActorBridgeTheme);
        foreach (var name in new[] { "SetHiddenAccent", "GetHiddenAccent", "SetSpiAccent", "GetSpiAccent" })
            AssertTrue(theme.GetMethod(name, BindingFlags.Public | BindingFlags.Static) == null,
                $"{name} is not bridged");
    }

    /// <summary>
    /// Every accessor reaches its theme through the singleton, so a theme whose singleton is internal
    /// gets no accessors at all, though its own <c>accent</c> is public.
    /// </summary>
    public void TestThemeWithAnInternalSingletonGetsNoAccessor()
    {
        var theme = typeof(global::SwiftBindingsTestLib.InternalSingletonBridgeTheme);
        AssertTrue(theme.GetMethod("SetAccent", BindingFlags.Public | BindingFlags.Static) == null, "SetAccent is not bridged");
        AssertTrue(theme.GetMethod("GetAccent", BindingFlags.Public | BindingFlags.Static) == null, "GetAccent is not bridged");
    }
}

#endif
