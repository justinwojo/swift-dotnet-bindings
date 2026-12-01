// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Collisions;

/// <summary>
/// Every C# overload emitted for one Swift declaration with trailing defaults takes the name the full
/// declaration decides. The spelling a reduced form had before stays callable as an obsolete
/// forwarder, except where another Swift member owns that name.
/// </summary>
public class ReducedArityNameTests : TestBase
{
    public ReducedArityNameTests(TestResults results) : base(results) { }

    public void TestEveryArityOfAMethodSharesOneName()
    {
        using var naming = new ReducedArityNaming();

        AssertEqual(3, (int)naming.SerializingData(true, 3), "the full form passes both arguments");
        AssertEqual(-7, (int)naming.SerializingData(false), "the one-argument form lets Swift supply count");
        AssertEqual(7, (int)naming.SerializingData(), "the zero-argument form lets Swift supply both defaults");
    }

#pragma warning disable CS0618 // The old spelling is obsolete by design; this test pins that it still works.
    public void TestTheOldSpellingForwardsToTheRenamedForm()
    {
        using var naming = new ReducedArityNaming();

        AssertEqual(7, (int)naming.GetSerializingData(), "GetSerializingData() forwards to SerializingData()");
        AssertEqual(8, (int)TestLibFunctions.GetReducedArityTotal(), "GetReducedArityTotal() forwards to ReducedArityTotal()");
    }
#pragma warning restore CS0618

    public void TestTheOldSpellingStaysWithTheMemberThatOwnsIt()
    {
        using var naming = new ReducedArityNaming();

        AssertEqual(7, (int)naming.Report(), "the zero-argument form of report(detail:) is Report()");
        AssertEqual(4, (int)naming.Report(4), "the full form of report(detail:)");
        AssertEqual(99, (int)naming.GetReport(), "GetReport() is getReport(), not a forwarder to Report()");
    }

    public void TestAFreeFunctionsZeroArgumentFormSharesItsName()
    {
        AssertEqual(8, (int)TestLibFunctions.ReducedArityTotal(), "the zero-argument form lets Swift supply extra");
        AssertEqual(3, (int)TestLibFunctions.ReducedArityTotal(2), "the full form passes extra");
    }
}
