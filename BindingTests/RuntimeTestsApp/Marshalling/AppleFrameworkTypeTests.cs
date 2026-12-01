// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Tests for Apple framework type marshalling: optional CoreGraphics types,
/// Foundation.Date patterns, CGFloat scaling, and mixed framework type structs.
/// </summary>
public class AppleFrameworkTypeTests : TestBase
{
    public AppleFrameworkTypeTests(TestResults results) : base(results) { }

    #region Optional CoreGraphics Types

    public void TestProcessOptionalPoint()
    {
        var point = new Swift.CGPoint { X = 1.5, Y = 2.5 };
        AssertEqual("(1.5, 2.5)", TestLibFunctions.ProcessOptionalPoint(point),
            "ProcessOptionalPoint Some preserves X and Y");
        AssertEqual("nil", TestLibFunctions.ProcessOptionalPoint(null), "ProcessOptionalPoint None");
    }

    public void TestProcessOptionalRect()
    {
        var rect = new Swift.CGRect
        {
            Origin = new Swift.CGPoint { X = 10.0, Y = 20.0 },
            Size = new Swift.CGSize { Width = 100.0, Height = 50.0 }
        };
        AssertEqual("10.0,20.0 100.0x50.0", TestLibFunctions.ProcessOptionalRect(rect),
            "ProcessOptionalRect Some preserves the origin and dimensions");
        AssertEqual("nil", TestLibFunctions.ProcessOptionalRect(null), "ProcessOptionalRect None");
    }

    public void TestScaleCGFloat()
    {
        AssertEqual(15.0, TestLibFunctions.ScaleCGFloat(5.0, 3.0), "ScaleCGFloat positive scale produces 15");
        AssertEqual(0.0, TestLibFunctions.ScaleCGFloat(100.0, 0.0), "ScaleCGFloat zero scale produces zero");
    }

    #endregion

    #region Foundation.Date Patterns

    public void TestDateFromEpoch()
    {
        var date = TestLibFunctions.DateFromEpoch(0);
        AssertEqual(1970, date.Year, "DateFromEpoch(0) returns the year 1970");
        AssertTrue(TestLibFunctions.IsDateInPast(date), "IsDateInPast returns true for the Unix epoch");
    }

    public void TestProcessOptionalDate()
    {
        var date = TestLibFunctions.DateFromEpoch(1_000_000);
        var result = TestLibFunctions.ProcessOptionalDate(date);
        AssertTrue(result.Contains("1000000"), "ProcessOptionalDate Some preserves the epoch seconds");
        AssertEqual("nil", TestLibFunctions.ProcessOptionalDate(null), "ProcessOptionalDate None");
    }

    public void TestDateInTuple()
    {
        // A5 regression: Foundation.Date tuple elements use the scalar Date epoch conversion.
        var zero = TestLibFunctions.DateEpochPair(0);
        AssertEqual(0, zero.epoch, "DateEpochPair zero input preserves the epoch element");
        AssertEqual(1970, zero.date.Year, "DateEpochPair zero input resolves to 1970");
        AssertEqual(0L, zero.date.ToUnixTimeSeconds(), "DateEpochPair zero input round-trips the date");

        // A non-zero epoch distinguishes valid projection from a default value.
        var nonZero = TestLibFunctions.DateEpochPair(1_000_000_000);
        AssertEqual(1_000_000_000, nonZero.epoch, "DateEpochPair nonzero input preserves the epoch element");
        AssertEqual(1_000_000_000L, nonZero.date.ToUnixTimeSeconds(), "DateEpochPair nonzero input round-trips the date");
        AssertEqual(2001, nonZero.date.Year, "DateEpochPair nonzero input resolves to 2001");
    }

    #endregion

    #region Optional TimeInterval (Double)

    public void TestProcessOptionalTimeInterval()
    {
        AssertEqual("42.5", TestLibFunctions.ProcessOptionalTimeInterval(42.5),
            "ProcessOptionalTimeInterval Some(42.5)");
        AssertEqual("nil", TestLibFunctions.ProcessOptionalTimeInterval(null), "ProcessOptionalTimeInterval None");
    }

    #endregion

    #region Mixed Framework Type Struct

    public void TestMakeFrameworkTypeHolder()
    {
        using var holder = TestLibFunctions.MakeFrameworkTypeHolder(10.0, 20.0, "test", 12345.0);
        var desc = holder.GetDescribe();
        AssertTrue(desc.Contains("test"), "FrameworkTypeHolder contains label");
        AssertTrue(desc.Contains("10.0"), "FrameworkTypeHolder contains X");
        TestLogger.Info($"FrameworkTypeHolder.Describe() = \"{desc}\"");
    }

    #endregion
}
