// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Tests blittable and string returns from projected Swift enum extension methods.
/// </summary>
public class EnumExtensionTests : TestBase
{
    public EnumExtensionTests(TestResults results) : base(results) { }

    public void TestColorRedComplementary()
    {
        AssertEqual(3, Color.Red.Complementary(), "Color.Red.Complementary()");
        AssertEqual(4, Color.Green.Complementary(), "Color.Green.Complementary()");
        AssertEqual(5, Color.Blue.Complementary(), "Color.Blue.Complementary()");
        AssertEqual(0, Color.Alpha.Complementary(), "Color.Alpha.Complementary()");
    }

    public void TestColorRedHexDescription()
    {
        AssertEqual("#FF0000", Color.Red.GetHexDescription(), "Color.Red.GetHexDescription()");
        AssertEqual("#00FF00", Color.Green.GetHexDescription(), "Color.Green.GetHexDescription()");
        AssertEqual("#0000FF", Color.Blue.GetHexDescription(), "Color.Blue.GetHexDescription()");
        AssertEqual("#000000FF", Color.Alpha.GetHexDescription(), "Color.Alpha.GetHexDescription()");
    }

    public void TestDirectionNorthDescription()
    {
        AssertEqual("North", Direction.North.GetDescription(), "Direction.North.GetDescription()");
        AssertEqual("South", Direction.South.GetDescription(), "Direction.South.GetDescription()");
        AssertEqual("East", Direction.East.GetDescription(), "Direction.East.GetDescription()");
        AssertEqual("West", Direction.West.GetDescription(), "Direction.West.GetDescription()");
    }
}
