// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Collections;

/// <summary>
/// Tests for SwiftArray with simple enum elements. Exercises the SwiftMarshal
/// simple enum narrowing path (C# enum : int = 4 bytes, Swift enum = 1 byte).
/// </summary>
public class EnumArrayTests : TestBase
{
    public EnumArrayTests(TestResults results) : base(results) { }

    public void TestCountDirections()
    {
        using var directions = new SwiftArray<Direction>();
        directions.Append(Direction.North);
        directions.Append(Direction.South);
        directions.Append(Direction.East);
        AssertEqual(3, Functions.CountDirections(directions), "Swift counts three enum array elements");
        AssertTrue(Functions.DirectionsContain(directions, Direction.South), "Swift finds South in [North, South, East]");
        AssertFalse(Functions.DirectionsContain(directions, Direction.West), "Swift misses West in [North, South, East]");

        using var westFirst = new SwiftArray<Direction>();
        westFirst.Append(Direction.West);
        westFirst.Append(Direction.East);
        AssertEqual(Direction.West, Functions.FirstDirection(westFirst), "FirstDirection([West, East]) returns West");
    }

    public void TestAllDirectionsReturn()
    {
        var arr = Functions.GetAllDirections();
        AssertEqual(4, arr.Count, "GetAllDirections returns all four enum values");
        AssertEqual(Direction.North, arr[0], "GetAllDirections()[0] is North");
        AssertEqual(Direction.South, arr[1], "GetAllDirections()[1] is South");
        AssertEqual(Direction.East, arr[2], "GetAllDirections()[2] is East");
        AssertEqual(Direction.West, arr[3], "GetAllDirections()[3] is West");
    }
}
