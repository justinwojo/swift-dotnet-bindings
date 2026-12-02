// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Unrelated protocols that cannot share one carrier class: a property and a same-named method
/// (<c>var carrierReading</c> beside <c>func carrierReading()</c>), one property name with two
/// types, and a property named like another protocol's method. Before the fix the carrier
/// conformed to only one side and the other protocol lost its proxy, so a C# implementation could
/// not reach Swift. Each protocol now has a carrier of its own, and Swift calls every C#
/// implementation below; a call routed to the wrong carrier or the wrong witness reads the wrong
/// value.
/// </summary>
public class CarrierMemberClashTests : TestBase
{
    public CarrierMemberClashTests(TestResults results) : base(results) { }

    public void TestPropertySideOfTheClashDispatchesFromSwift()
    {
        AssertEqual(41, Functions.CarrierClashReadGauge(new ClashGauge(41)), "Swift reads the property from the C# conformer");
    }

    public void TestMethodSideOfTheClashDispatchesFromSwift()
    {
        AssertEqual(43, Functions.CarrierClashReadProbe(new ClashProbe(43)), "Swift calls the same-named method on the C# conformer");
    }

    public void TestRefinementSharesItsParentsCarrier()
    {
        var probe = new ClashScaledProbe(5, 9);
        AssertEqual(45, Functions.CarrierClashReadScaledProbe(probe), "Swift calls the inherited and the refinement's own requirement");
        AssertEqual(5, Functions.CarrierClashReadScaledAsProbe(probe), "Swift reads the refinement as its parent through the shared carrier");
    }

    public void TestBothSidesInOneObject()
    {
        var both = new ClashGaugeAndProbe();
        AssertEqual(1, Functions.CarrierClashReadGauge(both), "the property side of an object implementing both protocols");
        AssertEqual(2, Functions.CarrierClashReadProbe(both), "the method side of an object implementing both protocols");
    }

    public void TestOnePropertyNameWithTwoTypesDispatchesFromSwift()
    {
        AssertEqual(17, Functions.CarrierClashReadCount(new ClashCount(17)), "Swift reads the Int32 property");
        AssertEqual("seventeen", Functions.CarrierClashReadLabel(new ClashLabel("seventeen")), "Swift reads the String property of the same name");
    }

    public void TestPropertyNamedLikeAnotherProtocolsMethodDispatchesFromSwift()
    {
        AssertEqual((nint)23, Functions.CarrierClashReadLevel(new ClashLevelHolder(23)), "Swift reads the level property beside another protocol's level()");
    }

    public void TestSwiftConformerStillReachesCSharpAndBack()
    {
        var probe = Functions.GetCarrierClashMakeProbe();
        AssertEqual(7, probe.GetCarrierScale(), "the refinement's own requirement of a Swift conformer");
        AssertEqual(42, Functions.CarrierClashReadScaledProbe(probe), "the Swift conformer goes back to Swift through its proxy");
    }
}

internal sealed class ClashGauge(int value) : ICarrierClashGauge
{
    public int CarrierReading => value;
}

internal sealed class ClashProbe(int value) : ICarrierClashProbe
{
    public int GetCarrierReading() => value;
}

internal sealed class ClashScaledProbe(int reading, int scale) : ICarrierClashScaledProbe
{
    public int GetCarrierReading() => reading;
    public int GetCarrierScale() => scale;
}

internal sealed class ClashGaugeAndProbe : ICarrierClashGauge, ICarrierClashProbe
{
    public int CarrierReading => 1;
    public int GetCarrierReading() => 2;
}

internal sealed class ClashCount(int value) : ICarrierClashCount
{
    public int CarrierValue => value;
}

internal sealed class ClashLabel(string value) : ICarrierClashLabel
{
    public string CarrierValue => value;
}

internal sealed class ClashLevelHolder(int value) : ICarrierClashLevelHolder
{
    public int Level => value;
}
