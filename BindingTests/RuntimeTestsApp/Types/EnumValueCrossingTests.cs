// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Types;

/// <summary>
/// Enum values crossing to Swift that name no case. An <c>@objc</c> enum crosses as its raw value and
/// the wrapper rebuilds the case with <c>init(rawValue:)</c>, which has nothing to return for a value
/// naming no case, and Swift stops the process; the binding asks Swift first and throws
/// <see cref="ArgumentOutOfRangeException"/> instead. A C# callback returning such a value to a
/// throwing Swift closure throws it there, and Swift catches it as an error. (A non-throwing closure
/// has no error to throw: the process ends with a message naming the type and the value, which no
/// in-process test can observe.) Fixture: Enums/EnumValueCrossings.swift.
/// </summary>
public class EnumValueCrossingTests : TestBase
{
    public EnumValueCrossingTests(TestResults results) : base(results) { }

    private void AssertRefused(Action call, int value, string what)
    {
        try
        {
            call();
            AssertTrue(false, $"{what} reached Swift with a value that names no case");
        }
        catch (ArgumentOutOfRangeException e)
        {
            AssertTrue(e.Message.Contains("ObjcSignalLevel", StringComparison.Ordinal), $"{what} names the enum type: {e.Message}");
            AssertTrue(e.Message.Contains($"value {value} names no case", StringComparison.Ordinal), $"{what} names the value {value}: {e.Message}");
        }
    }

    public void TestObjcEnumValueNamingNoCase_ThrowsBeforeSwift()
    {
        using var meter = new ObjcSignalMeter();
        AssertRefused(() => meter.Weight((ObjcSignalLevel)3), 3, "a method argument");
        AssertRefused(() => ObjcSignalMeter.Describe((ObjcSignalLevel)3), 3, "a static method argument");
        AssertRefused(() => Functions.ObjcSignalWeight((ObjcSignalLevel)3), 3, "a free function argument");
        AssertRefused(() => Functions.ObjcSignalWeight(default), 0, "the default value");
    }

    public void TestObjcEnumCases_PassThrough()
    {
        using var meter = new ObjcSignalMeter();
        AssertEqual(10, meter.Weight(ObjcSignalLevel.Quiet), "a case reaches a method");
        AssertEqual(50, meter.Weight(ObjcSignalLevel.Loud), "the other case reaches a method");
        AssertEqual(55, ObjcSignalMeter.Describe(ObjcSignalLevel.Loud), "a case reaches a static method");
        AssertEqual(100, Functions.ObjcSignalWeight(ObjcSignalLevel.Quiet), "a case reaches a free function");
    }

    public void TestCallbackReturningACase_ReachesSwift()
    {
        AssertEqual(5, Functions.PickObjcSignalLevel(_ => ObjcSignalLevel.Loud), "an @objc case a callback returns");
        AssertEqual(1, Functions.PickObjcSignalLevelThrowing(_ => ObjcSignalLevel.Quiet), "an @objc case a throwing callback returns");
        AssertEqual(2, Functions.PickCallbackMode(_ => CallbackPickedMode.Second), "a case a callback returns");
        AssertEqual(1, Functions.PickCallbackModeThrowing(_ => CallbackPickedMode.First), "a case a throwing callback returns");
    }

    public void TestThrowingCallbackReturningAValueNamingNoCase_ThrowsToSwift()
    {
        AssertEqual(-1, Functions.PickObjcSignalLevelThrowing(_ => (ObjcSignalLevel)3),
            "the @objc value naming no case reaches Swift as an error, which the fixture catches");
        AssertEqual(-1, Functions.PickCallbackModeThrowing(_ => (CallbackPickedMode)0),
            "the case-tag value naming no case reaches Swift as an error, which the fixture catches");
    }

    public void TestSettableEnumProperty_GetterReadsTheCase()
    {
        // The setter mutates `self`, which a C# enum value cannot receive back; it is withheld with a
        // report row, and the getter binds.
        AssertEqual(2, SettableDial.Mid.GetStep(), "the getter reads the case's step");
        AssertEqual(3, SettableDial.High.GetStep(), "the getter reads another case's step");
    }
}
