// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Threading.Tasks;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Async;

/// <summary>
/// A protocol isolated to a global actor makes its requirements isolated, so the binding awaits a
/// conformer's witness; an extension of the protocol declares same-named <c>async</c> members that
/// accept the same calls through a defaulted <c>extra</c> (100), which Swift would prefer from that
/// async body. The witnesses return <c>value + 1</c>, the extension's members <c>value + extra</c>, so
/// the result says which body ran. <c>ping()</c> has no argument to spell a full name with, so it is
/// withheld with a report row. Fixture: Async/IsolatedRequirementPinning.swift.
/// </summary>
public class IsolatedRequirementPinningTests : TestBase
{
    public IsolatedRequirementPinningTests(TestResults results) : base(results) { }

    public async Task TestIsolatedWitness_RunsTheSynchronousBody()
    {
        using var counter = new IsolatedPinCounterImpl();
        AssertEqual(6, await WithTimeout(Task.Run(() => counter.BumpAsync(5)), DefaultAsyncTimeout),
            "the isolated witness runs, not the protocol extension's async member");
        AssertEqual(7, counter.GetSeed(), "the nonisolated requirement's extension default runs synchronously");
    }

    /// <summary>
    /// <c>IsolatedPinMeasurer.measure(_:)</c> is a generic actor method beside an <c>async</c>
    /// <c>measure(_: Int32)</c>. It binds through one specialization per conformer, and no conformer is
    /// an <c>Int32</c>, so the async sibling can take no specialized call: each specialization binds
    /// and runs the generic body (<c>shapeValue + 1</c>), and the async member keeps its own
    /// (<c>value + 100</c>).
    /// </summary>
    public async Task TestGenericIsolatedMember_BindsPerConformerAndRunsItsOwnBody()
    {
        using var measurer = new IsolatedPinMeasurer();
        using var square = new IsolatedPinSquare(3);
        using var line = new IsolatedPinLine(4);
        AssertEqual(10, await WithTimeout(measurer.MeasureAsync(square), DefaultAsyncTimeout),
            "the square's specialization runs the generic member");
        AssertEqual(5, await WithTimeout(measurer.MeasureAsync(line), DefaultAsyncTimeout),
            "the line's specialization runs the generic member");
        AssertEqual(105, await WithTimeout(measurer.MeasureAsync(5), DefaultAsyncTimeout),
            "the async sibling still binds under its own signature");
    }
}
