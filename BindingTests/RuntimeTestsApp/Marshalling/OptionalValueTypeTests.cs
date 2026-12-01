// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Tests for optional value-type marshalling: frozen struct, non-frozen struct,
/// enum, and bool optional parameters and returns.
/// Covers value-type vs reference-type optional distinction in WrapperValidation.
/// </summary>
public class OptionalValueTypeTests : TestBase
{
    public OptionalValueTypeTests(TestResults results) : base(results) { }

    #region Optional Frozen Struct

    public void TestAcceptOptionalFrozenPoint()
    {
        var point = new FrozenPoint(3.0, 4.0);
        AssertEqual("(3.0, 4.0)", TestLibFunctions.AcceptOptionalFrozenPoint(point),
            "AcceptOptionalFrozenPoint Some preserves both coordinates");
        AssertEqual("nil", TestLibFunctions.AcceptOptionalFrozenPoint(null), "AcceptOptionalFrozenPoint None");
    }

    public void TestMakeOptionalFrozenPoint()
    {
        var point = TestLibFunctions.MakeOptionalFrozenPoint(5.0, 6.0, false);
        AssertTrue(point.HasValue, "MakeOptionalFrozenPoint Some has a payload");
        AssertEqual(5.0, point!.Value.X, "MakeOptionalFrozenPoint Some preserves X");
        AssertEqual(6.0, point!.Value.Y, "MakeOptionalFrozenPoint Some preserves Y");
        AssertFalse(TestLibFunctions.MakeOptionalFrozenPoint(0, 0, true).HasValue,
            "MakeOptionalFrozenPoint None has no payload");
    }

    #endregion

    #region Optional Non-Frozen Struct

    public void TestAcceptOptionalNonFrozenPoint()
    {
        using var point = new NonFrozenPoint(7.0, 8.0);
        AssertEqual("(7.0, 8.0)", TestLibFunctions.AcceptOptionalNonFrozenPoint(point),
            "AcceptOptionalNonFrozenPoint Some preserves both coordinates");
        AssertEqual("nil", TestLibFunctions.AcceptOptionalNonFrozenPoint(null), "AcceptOptionalNonFrozenPoint None");
    }

    #endregion

    #region Optional Enum

    public void TestAcceptOptionalColor()
    {
        AssertEqual("red", TestLibFunctions.AcceptOptionalColor(Color.Red), "AcceptOptionalColor Some(Red)");
        AssertEqual("green", TestLibFunctions.AcceptOptionalColor(Color.Green), "AcceptOptionalColor Some(Green)");
        AssertEqual("nil", TestLibFunctions.AcceptOptionalColor(null), "AcceptOptionalColor None");
    }

    public void TestMakeOptionalColor()
    {
        var color = TestLibFunctions.MakeOptionalColor(0, false);
        AssertTrue(color.HasValue, "MakeOptionalColor Some has a payload");
        AssertEqual(Color.Red, color!.Value, "MakeOptionalColor Some preserves Red");
        AssertFalse(TestLibFunctions.MakeOptionalColor(0, true).HasValue, "MakeOptionalColor None has no payload");
    }

    #endregion

    #region Optional Bool

    public void TestAcceptOptionalBool()
    {
        AssertEqual("true", TestLibFunctions.AcceptOptionalBool(true), "AcceptOptionalBool Some(true)");
        AssertEqual("false", TestLibFunctions.AcceptOptionalBool(false), "AcceptOptionalBool Some(false)");
        AssertEqual("nil", TestLibFunctions.AcceptOptionalBool(null), "AcceptOptionalBool None");
    }

    public void TestMakeOptionalBool()
    {
        var whenTrue = TestLibFunctions.MakeOptionalBool(true, false);
        AssertTrue(whenTrue.HasValue, "MakeOptionalBool Some(true) has a payload");
        AssertTrue(whenTrue!.Value, "MakeOptionalBool Some(true) preserves true");

        var whenFalse = TestLibFunctions.MakeOptionalBool(false, false);
        AssertTrue(whenFalse.HasValue, "MakeOptionalBool Some(false) has a payload");
        AssertFalse(whenFalse!.Value, "MakeOptionalBool Some(false) preserves false");

        AssertFalse(TestLibFunctions.MakeOptionalBool(false, true).HasValue, "MakeOptionalBool None has no payload");
    }

    #endregion
}
