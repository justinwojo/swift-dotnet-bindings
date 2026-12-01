// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

#pragma warning disable SB0001 // CallConvSwift P/Invoke warning

namespace RuntimeTestsApp.Patterns;

/// <summary>Exercises L8 with keypath enumeration, conversion, state, and frame queries.</summary>
public class HierarchyInspectionTests : TestBase
{
    public HierarchyInspectionTests(TestResults results) : base(results) { }

    private LayerContainer CreateTestHierarchy()
    {
        var container = new LayerContainer();
        var node1 = new LayerNode(
            name: "Background", isEnabled: true,
            x: 0, y: 0, width: 100, height: 100);
        var node2 = new LayerNode(
            name: "Shape Layer 1", isEnabled: true,
            x: 10, y: 20, width: 50, height: 50);
        var node3 = new LayerNode(
            name: "Fill 1", isEnabled: false,
            x: 15, y: 25, width: 30, height: 30);
        container.AddNode(node1, "**.Background");
        container.AddNode(node2, "**.Shape Layer 1");
        container.AddNode(node3, "**.Shape Layer 1.Fill 1");
        return container;
    }

    public void TestAllKeypathsPopulated()
    {
        using var container = CreateTestHierarchy();
        var keypaths = container.GetAllKeypaths();
        AssertEqual(3, keypaths.Count, "Enumerated keypath count");
        AssertEqual("**.Background", keypaths[0], "First enumerated keypath");
        AssertEqual("**.Shape Layer 1", keypaths[1], "Second enumerated keypath");
        AssertEqual("**.Shape Layer 1.Fill 1", keypaths[2], "Third enumerated keypath");

        var log = container.LogKeypaths();
        AssertTrue(log.Contains("**.Background"), "Logged Background keypath");
        AssertTrue(log.Contains("**.Shape Layer 1"), "Logged Shape Layer 1 keypath");
        AssertTrue(log.Contains("**.Shape Layer 1.Fill 1"), "Logged Fill 1 keypath");
    }

    public void TestConvertPointValid()
    {
        using var container = CreateTestHierarchy();
        var point = container.ConvertPoint(30, 40, "**.Shape Layer 1");
        AssertTrue(point.HasValue, "Point conversion for Shape Layer 1");
        AssertApproxEqual(20.0, point!.Value.X, message: "Shape Layer 1 converted point X");
        AssertApproxEqual(20.0, point!.Value.Y, message: "Shape Layer 1 converted point Y");
        AssertFalse(container.ConvertPoint(10, 10, "**.Nonexistent").HasValue,
            "Point conversion for missing keypath");
    }

    public void TestConvertRectValid()
    {
        using var container = CreateTestHierarchy();
        var rect = container.ConvertRect(25, 35, 40, 40, "**.Shape Layer 1");
        AssertTrue(rect.HasValue, "Rect conversion for Shape Layer 1");
        AssertApproxEqual(15.0, rect!.Value.X, message: "Shape Layer 1 converted rect X");
        AssertApproxEqual(15.0, rect!.Value.Y, message: "Shape Layer 1 converted rect Y");
        AssertApproxEqual(40.0, rect!.Value.Width, message: "Shape Layer 1 converted rect width");
        AssertApproxEqual(40.0, rect!.Value.Height, message: "Shape Layer 1 converted rect height");
        AssertFalse(container.ConvertRect(0, 0, 10, 10, "**.Missing").HasValue,
            "Rect conversion for missing keypath");
    }

    public void TestSetNodeEnabled()
    {
        using var container = CreateTestHierarchy();
        const string fill = "**.Shape Layer 1.Fill 1";
        const string background = "**.Background";
        AssertFalse(container.IsNodeEnabled(fill), "Fill 1 starts disabled");
        AssertTrue(container.IsNodeEnabled(background), "Background starts enabled");
        container.SetNodeEnabled(true, fill);
        AssertTrue(container.IsNodeEnabled(fill), "Fill 1 after enabling");
        container.SetNodeEnabled(false, background);
        AssertFalse(container.IsNodeEnabled(background), "Background after disabling");
        AssertTrue(container.IsNodeEnabled(fill), "Fill 1 remains enabled after disabling Background");
        AssertFalse(container.IsNodeEnabled("**.Missing"), "Missing keypath reports disabled");
    }

    public void TestGetValueAtFrame()
    {
        using var container = CreateTestHierarchy();
        var full = container.GetValueAtFrame("**.Background", 60.0);
        AssertTrue(full.HasValue, "Background returns a value at frame 60");
        AssertApproxEqual(10000.0, full!.Value, message: "Background area at frame 60");

        var halfway = container.GetValueAtFrame("**.Background", 30.0);
        AssertTrue(halfway.HasValue, "Background returns a value at frame 30");
        AssertApproxEqual(5000.0, halfway!.Value, message: "Background area at frame 30");

        AssertFalse(container.GetValueAtFrame("**.Missing", 30.0).HasValue,
            "Frame query for missing keypath");
    }
}
