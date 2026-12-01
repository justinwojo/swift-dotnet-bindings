// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// A Swift class conformer of a class-bound (<c>AnyObject</c>) protocol, held in C# and passed
/// back to Swift where the protocol existential is expected. Swift reads a class-bound existential
/// as <c>[reference][witness table]</c>, so every requirement call below goes through the witness
/// table the binding placed next to the reference.
/// </summary>
public class ClassBoundSwiftConformerPassBackTests : TestBase
{
    public ClassBoundSwiftConformerPassBackTests(TestResults results) : base(results) { }

    public void TestSwiftConformerPassedAsExistential()
    {
        using var counter = new SwiftPassBackCounter(5);
        AssertEqual(5, Functions.PassBackRead(counter), "Swift conformer round-trips as a plain existential");
        AssertTrue(Functions.PassBackIsSame(counter, counter), "The plain existential preserves Swift object identity");
        AssertEqual(5, Functions.PassBackReadOptional(counter), "Optional existential carrying a Swift conformer");
        AssertEqual(-1, Functions.PassBackReadOptional(null), "Optional existential without a value");
    }

    public void TestCSharpConformerPassedAsOptionalExistential()
    {
        var counter = new CSharpPassBackCounter(9);
        AssertEqual(9, Functions.PassBackReadOptional(counter), "optional existential carrying a C# conformer");
        AssertEqual(9, Functions.PassBackRead(counter), "the same C# conformer as a plain existential");
    }

    public void TestSwiftConformerStoredInExistentialProperty()
    {
        using var counter = new SwiftPassBackCounter(6);
        using var holder = new PassBackHolder();
        holder.Held = counter;
        AssertEqual(6, holder.ReadHeld(), "Swift reads the stored existential");

        AssertEqual(9, holder.Bump(counter, 3), "The method parameter updates the Swift conformer");
        AssertEqual(9, counter.Total, "The method parameter update reaches the concrete C# wrapper");
        AssertEqual(9, holder.ReadHeld(), "The property and method parameter refer to the same conformer");

        counter.PassBackBump(1);
        AssertEqual(10, holder.ReadHeld(), "Direct mutation is visible through the stored existential");
        holder.Held = null;
        AssertEqual(-1, holder.ReadHeld(), "Clearing the stored existential");
    }

    public void TestSwiftReturnedConformerPassedBack()
    {
        var returned = Functions.MakePassBackCounter(11);
        AssertEqual(11, returned.PassBackValue(), "C# calls the requirement on the returned existential");
        AssertEqual(11, Functions.PassBackRead(returned), "the returned existential passed back to Swift");
        using var holder = new PassBackHolder();
        AssertEqual(13, holder.Bump(returned, 2), "the returned existential mutated through a method parameter");
        (returned as IDisposable)?.Dispose();
    }
}

/// <summary>A C# conformer of the class-bound protocol, reached from Swift through its proxy.</summary>
sealed class CSharpPassBackCounter : IPassBackCounter
{
    private int _total;
    public CSharpPassBackCounter(int start) => _total = start;
    public int PassBackValue() => _total;
    public void PassBackBump(int amount) => _total += amount;
}
