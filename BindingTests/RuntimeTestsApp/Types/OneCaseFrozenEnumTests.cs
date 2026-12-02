// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Types;

/// <summary>
/// A frozen enum with one case has no size: Swift passes nothing for it and stores nothing for it,
/// but its members still take <c>self</c> and an <c>inout</c> of it is still an address. Each call
/// here carries an integer after the enum, so an enum the binding passed where Swift expects none
/// would shift that integer and show in the result. Fixture: Enums/OneCaseFrozenEnum.swift.
/// </summary>
public class OneCaseFrozenEnumTests : TestBase
{
    public OneCaseFrozenEnumTests(TestResults results) : base(results) { }

    public void TestInstanceMembers()
    {
        AssertEqual(41, SoleCaseMarker.Only.GetCode(), "A computed property of the one case");
        AssertEqual(1207, SoleCaseMarker.Only.Combined(12, 7), "An instance method's arguments arrive in order");
        // The wrapper names its decoded case with a reserved local, so an argument named `value`
        // reaches the method instead of colliding with it.
        AssertEqual(21, SoleCaseMarker.Only.Scaled(7), "An argument named value reaches the method");
    }

    public void TestInOutThroughWrapper()
    {
        var marker = SoleCaseMarker.Only;
        AssertEqual(6, TestLibFunctions.SoleCaseMarkerTouch(ref marker, 5), "The argument after an inout one-case enum arrives intact");
        AssertEqual(SoleCaseMarker.Only, marker, "The inout one-case enum comes back as its case");
    }

#pragma warning disable SB0001 // the direct Swift-convention import is the shape under test
    public void TestInOutThroughDirectImport()
    {
        var holder = 3L;
        var marker = SoleCaseMarker.Only;
        AssertEqual(9, TestLibFunctions.SoleCaseMarkerTouchDirect(ref holder, ref marker, 7),
            "The argument after an inout one-case enum arrives intact on the direct import");
        AssertEqual(3L, holder, "The generic inout argument before it comes back unchanged");
        AssertEqual(SoleCaseMarker.Only, marker, "The inout one-case enum comes back as its case");
    }
#pragma warning restore SB0001
}
