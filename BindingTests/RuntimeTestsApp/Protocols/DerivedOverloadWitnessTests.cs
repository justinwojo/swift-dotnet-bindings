// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Pairs with <c>BindingTests/Sources/SwiftBindingsTestLib/Protocols/DerivedOverloadWitness.swift</c>.
/// A subclass declares a method with the base's name and argument types under another argument
/// label: an overload in Swift, not the witness of the protocol the base conforms to. Projected under
/// the base's C# name it would hide the inherited witness, so the subclass's method takes its label,
/// and the protocol call through C# reaches what Swift dispatches to.
/// </summary>
public class DerivedOverloadWitnessTests : TestBase
{
    public DerivedOverloadWitnessTests(TestResults results) : base(results) { }

    public void TestTheSubclassOverloadDoesNotHideTheInheritedWitness()
    {
        using var child = new DerivedOverloadChild();
        for (int i = 1; i <= 8; i++)
        {
            AssertEqual(10 * i, child.Scale(i), $"iter {i}: the inherited scale(by:)");
            AssertEqual(2 * i, child.ScaleTimes(i), $"iter {i}: the subclass's own scale(times:)");
            AssertEqual(10 * i, ((IDerivedOverloadScaling)child).Scale(i), $"iter {i}: through the interface");
            AssertEqual(10 * i, TestLibFunctions.DerivedOverloadScaleThroughProtocol(child, factor: i),
                $"iter {i}: what Swift dispatches through the protocol");
        }
    }

    public void TestTheSubclassOverloadDoesNotHideAnInheritedDefault()
    {
        using var child = new DerivedOverloadDefaultedChild();
        for (int i = 1; i <= 8; i++)
        {
            AssertEqual(i + 100, child.Shift(i), $"iter {i}: the extension default the base inherits");
            AssertEqual(3 * i, child.ShiftTimes(i), $"iter {i}: the subclass's own shift(times:)");
            AssertEqual(i + 100, ((IDerivedOverloadDefaulted)child).Shift(i), $"iter {i}: through the interface");
            AssertEqual(i + 100, TestLibFunctions.DerivedOverloadShiftThroughProtocol(child, amount: i),
                $"iter {i}: what Swift dispatches through the protocol");
        }
    }
}
