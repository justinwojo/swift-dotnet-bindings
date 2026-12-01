// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Tests for basic blittable type round-trips.
/// Tier 1: Fast smoke tests for PR gate.
/// </summary>
public class BlittableRoundTripTests : TestBase
{
    public BlittableRoundTripTests(TestResults results) : base(results) { }

    public void TestFrozenPointCreation()
    {
        var origin = TestLibFunctions.MakeOrigin();
        AssertEqual(0.0, origin.X, "MakeOrigin: X");
        AssertEqual(0.0, origin.Y, "MakeOrigin: Y");

        var point = new FrozenPoint { X = 3.14, Y = 2.71 };
        var description = TestLibFunctions.DescribePoint(point);
        AssertNotNull(description, "DescribePoint(3.14, 2.71): result");
        AssertTrue(description.Contains("3.14") || description.Contains("3,14"), "DescribePoint(3.14, 2.71): X");
        AssertTrue(description.Contains("2.71") || description.Contains("2,71"), "DescribePoint(3.14, 2.71): Y");

        foreach (var (label, x, y) in new[] { ("small", 1e-10, -1e-10), ("large", 1e10, -1e10), ("zero", 0.0, 0.0) })
        {
            var edgePoint = new FrozenPoint { X = x, Y = y };
            AssertNotNull(TestLibFunctions.DescribePoint(edgePoint), $"DescribePoint({label}): result");
        }
    }

    public void TestFrozenPointMethodWithStructParam()
    {
        var first = new FrozenPoint { X = 2.0, Y = 4.0 };
        var second = new FrozenPoint { X = 6.0, Y = 8.0 };
        var midpoint = first.Midpoint(second);
        AssertEqual(4.0, midpoint.X, "FrozenPoint.Midpoint: X");
        AssertEqual(6.0, midpoint.Y, "FrozenPoint.Midpoint: Y");

        var point = new FrozenPoint { X = 1.0, Y = 2.0 };
        var translated = point.Translated(3.0, 4.0);
        AssertEqual(4.0, translated.X, "FrozenPoint.Translated: X");
        AssertEqual(6.0, translated.Y, "FrozenPoint.Translated: Y");
    }

    #region Direction Enum Tests

    public void TestEnumUsage()
    {
        // Test direction enum (cases: North, South, East, West)
        var eastIsHorizontal = TestLibFunctions.IsHorizontal(Direction.East);
        AssertTrue(eastIsHorizontal, "East is horizontal");

        var northIsNotHorizontal = !TestLibFunctions.IsHorizontal(Direction.North);
        AssertTrue(northIsNotHorizontal, "North is not horizontal");

        TestLogger.Info("Enum tests passed");
    }

    #endregion

    public void TestCreateRect()
    {
        var point = TestLibFunctions.CreatePoint(10.0, 20.0);
        AssertEqual(10.0, point.X, "CreatePoint(10, 20): X");
        AssertEqual(20.0, point.Y, "CreatePoint(10, 20): Y");

        var size = TestLibFunctions.CreateSize(100.0, 200.0);
        AssertEqual(100.0, size.Width, "CreateSize(100, 200): width");
        AssertEqual(200.0, size.Height, "CreateSize(100, 200): height");

        var rect = TestLibFunctions.CreateRect(1.0, 2.0, 3.0, 4.0);
        AssertEqual(1.0, rect.Origin.X, "CreateRect(1, 2, 3, 4): origin X");
        AssertEqual(2.0, rect.Origin.Y, "CreateRect(1, 2, 3, 4): origin Y");
        AssertEqual(3.0, rect.Size.Width, "CreateRect(1, 2, 3, 4): width");
        AssertEqual(4.0, rect.Size.Height, "CreateRect(1, 2, 3, 4): height");
        AssertEqual(12.0, TestLibFunctions.RectArea(rect), "RectArea(3 by 4)");
        var description = TestLibFunctions.DescribeRect(rect);
        AssertTrue(description.Contains("1.0"), "DescribeRect: includes origin X");
        AssertTrue(description.Contains("3.0"), "DescribeRect: includes width");
    }

    public void TestFloatHolderCreation()
    {
        var holder = new FloatHolder(2.5f, 0.5f);
        AssertEqual(2.5f, holder.Radius, "FloatHolder: 32-bit radius");
        AssertEqual(0.5f, holder.Opacity, "FloatHolder: 32-bit opacity");
        var description = holder.GetDescribe();
        AssertTrue(description.Contains("2.5"), "FloatHolder description: radius");
        AssertTrue(description.Contains("0.5"), "FloatHolder description: opacity");
    }

    public void TestConverterInt()
    {
        using var converter = new Converter();
        AssertEqual("int:42", converter.Convert(42), "Converter.Convert(int)");
        AssertTrue(converter.Convert(3.14).StartsWith("double:3.14"), "Converter.Convert(double)");
        AssertEqual("bool:true", converter.Convert(true), "Converter.Convert(bool)");
        AssertEqual("string:hello", converter.Convert("hello"), "Converter.Convert(string)");
    }
}
