// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

#pragma warning disable SB0001 // CallConvSwift P/Invoke warning

namespace RuntimeTestsApp.Patterns;

/// <summary>Exercises L6 with inherited control behavior and optional animation names.</summary>
public class ControlHierarchyTests : TestBase
{
    public ControlHierarchyTests(TestResults results) : base(results) { }

    public void TestAnimatedControlBaseDefaultConstruction()
    {
        using var control = new AnimatedControlBase();
        AssertNull(control.AnimationName, "Default control animation name");
        AssertApproxEqual(1.0, control.Speed, message: "Default control speed");
        AssertFalse(control.IsAnimating, "Default control starts stopped");

        control.Speed = 2.5;
        AssertApproxEqual(2.5, control.Speed, message: "Control speed after setter");
        control.Play();
        AssertTrue(control.IsAnimating, "Default control after Play");
        control.Stop();
        AssertFalse(control.IsAnimating, "Default control after Stop");
    }

    public void TestAnimatedControlBaseNamedConstruction()
    {
        using var control = new AnimatedControlBase(animationName: "fade");
        AssertEqual("fade", control.AnimationName, "Named control animation");
        var description = control.GetStateDescription();
        AssertTrue(description.Contains("fade"), "Named control description includes animation name");
        AssertTrue(description.Contains("false"), "Named control description shows stopped state");
    }

    public void TestToggleSwitchDefaultState()
    {
        using var toggle = new ToggleSwitch();
        AssertFalse(toggle.IsOn, "Default toggle is off");
        AssertEqual(0, toggle.ChangeCount, "Default toggle has no recorded changes");

        toggle.SetIsOn(false, false);
        AssertEqual(0, toggle.ChangeCount, "Setting the same off state records no change");

        toggle.IsOn = true;
        AssertTrue(toggle.IsOn, "Toggle after direct property set to on");
        AssertEqual(0, toggle.ChangeCount, "Direct property set records no change");
        toggle.IsOn = false;
        AssertFalse(toggle.IsOn, "Toggle after direct property set back to off");

        toggle.SetIsOn(true, false);
        AssertTrue(toggle.IsOn, "Toggle after first unanimated transition to on");
        AssertEqual(1, toggle.ChangeCount, "Count after first unanimated transition");
        AssertFalse(toggle.IsAnimating, "Animation stays stopped after unanimated transition");

        toggle.SetIsOn(false, false);
        AssertFalse(toggle.IsOn, "Toggle after second unanimated transition to off");
        AssertEqual(2, toggle.ChangeCount, "Count after second unanimated transition");

        toggle.SetIsOn(true, false);
        AssertTrue(toggle.IsOn, "Toggle after third unanimated transition to on");
        AssertEqual(3, toggle.ChangeCount, "Count after three unanimated transitions");
    }

    public void TestToggleSwitchInitialState()
    {
        using var toggle = new ToggleSwitch(animationName: "switch", initialState: true);
        AssertTrue(toggle.IsOn, "Toggle constructed with initial state on");
        AssertEqual("switch", toggle.AnimationName, "Name on toggle constructed with initial state on");
    }

    public void TestToggleSwitchSetIsOnAnimated()
    {
        using var toggle = new ToggleSwitch();
        toggle.SetIsOn(true, true);
        AssertTrue(toggle.IsOn, "Toggle after an animated transition to on");
        AssertTrue(toggle.IsAnimating, "Animation plays after animated transition");

        var onRange = toggle.SetProgressForState(0.0, 0.5, true);
        AssertTrue(onRange.Contains("on"), "Progress range for on state");
        var offRange = toggle.SetProgressForState(0.5, 1.0, false);
        AssertTrue(offRange.Contains("off"), "Progress range for off state");
    }

    public void TestTapButtonDefaultConstruction()
    {
        using var defaultButton = new TapButton();
        AssertEqual(0, defaultButton.TapCount, "Button without animation starts with zero taps");
        AssertFalse(defaultButton.IsEnabled, "Button without animation starts disabled");

        using var button = new TapButton(animationName: "tap-effect");
        AssertTrue(button.IsEnabled, "Button with named animation starts enabled");
        AssertEqual("tap-effect", button.AnimationName, "Button preserves its animation name");
        button.Play();
        AssertTrue(button.IsAnimating, "Button after inherited Play");
        button.Stop();
        AssertFalse(button.IsAnimating, "Button after inherited Stop");
    }

    public void TestTapButtonPerformTap()
    {
        using var button = new TapButton(animationName: "tap");
        button.PerformTap();
        AssertEqual(1, button.TapCount, "Button count after first tap");
        AssertTrue(button.IsAnimating, "Animation plays after first tap");
        button.PerformTap();
        AssertEqual(2, button.TapCount, "Button count after second tap");
        button.PerformTap();
        AssertEqual(3, button.TapCount, "Button count after third tap");
    }
}
