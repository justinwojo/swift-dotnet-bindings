// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Types;

/// <summary>
/// A mutating member of an enum with cases binds as a <c>ref this</c> extension: the receiver variable
/// holds, after the call, the case the Swift member left in <c>self</c>, as a Swift variable does after
/// <c>value.toggle()</c>. Fixture: Enums/MutatingCasedEnums.swift.
/// </summary>
public class MutatingEnumMemberTests : TestBase
{
    public MutatingEnumMemberTests(TestResults results) : base(results) { }

    public void TestMutationReachesTheReceiver()
    {
        var value = MutatingCasedSwitch.Off;
        value.Toggle();
        AssertEqual(MutatingCasedSwitch.On, value, "toggle leaves the receiver on");
        value.Toggle();
        AssertEqual(MutatingCasedSwitch.Off, value, "a second toggle leaves it off");

        value.Set(true);
        AssertEqual(MutatingCasedSwitch.On, value, "an argument decides the case the receiver takes");
    }

    public void TestResultAndMutationBothCross()
    {
        var value = MutatingCasedSwitch.On;
        AssertTrue(value.ToggleReturningPrevious(), "the member returns the case it saw");
        AssertEqual(MutatingCasedSwitch.Off, value, "and the receiver holds the case it left");
        AssertFalse(value.ToggleReturningPrevious(), "the next call sees the new case");
        AssertEqual(MutatingCasedSwitch.On, value, "and leaves the receiver on again");
    }

    public void TestNameKeyedEnumMutation()
    {
        var phase = MutatingCasedPhase.Early;
        phase.Advance();
        AssertEqual(MutatingCasedPhase.Middle, phase, "advance moves early to middle");
        phase.Advance();
        phase.Advance();
        AssertEqual(MutatingCasedPhase.Early, phase, "and wraps from late to early");
    }

    public void TestMutationBeforeAThrowIsKept()
    {
        var value = MutatingCasedSwitch.Off;
        Exception? caught = null;
        try
        {
            value.SwitchOnThenFail();
        }
        catch (Exception e)
        {
            caught = e;
        }
        AssertTrue(caught != null, "the Swift error surfaces");
        AssertEqual(MutatingCasedSwitch.On, value, "the mutation made before the throw is kept, as Swift keeps it");
    }
}
