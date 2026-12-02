// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using DependencyPoint = SwiftBindingsTestLibDependency.DependencyPoint;
using DependencyService = SwiftBindingsTestLibDependency.DependencyService;

namespace RuntimeTestsApp.CrossModule;

/// <summary>
/// Members this module adds to a dependency module's types that Swift tells apart by argument label
/// alone project onto one C# extension signature. The first of each pair keeps its own name and the
/// second is named by its labels, and each name reaches its own Swift member: the Swift side returns
/// a different value from each, so a call that reaches the other overload fails.
/// </summary>
public class CrossModuleExtensionOverloadTests : TestBase
{
    public CrossModuleExtensionOverloadTests(TestResults results) : base(results) { }

    public void TestLabelOnlyOverloadsOnAClassReachTheirOwnMember()
    {
        using var service = new DependencyService("Worker", true);
        AssertEqual(105, service.Shifted(5), "Shifted is shifted(up:)");
        AssertEqual(195, service.ShiftedDown(5), "ShiftedDown is shifted(down:)");
    }

    public void TestThrowingAndPlainOverloadsOfOneSignatureReachTheirOwnMember()
    {
        using var service = new DependencyService("Worker", true);
        AssertEqual(305, service.Scored(5), "Scored is the throwing scored(base:)");
        AssertEqual(405, service.ScoredBonus(5), "ScoredBonus is scored(bonus:)");

        global::Swift.Runtime.SwiftException? thrown = null;
        try { _ = service.Scored(-1); }
        catch (global::Swift.Runtime.SwiftException ex) { thrown = ex; }
        AssertNotNull(thrown, "Scored keeps the throwing member's error");
    }

    public void TestOverloadDifferingOnlyByReturnTypeKeepsTheFirst()
    {
        using var service = new DependencyService("Worker", true);
        AssertEqual(10, service.Measure(5), "Measure is the first-declared measure(_:), returning Int32");
    }

    public void TestLabelOnlyOverloadsOnAStructReachTheirOwnMember()
    {
        var point = new DependencyPoint(3.0, 4.0);
        AssertEqual(4.5, point.Nudged(1.5), "Nudged is nudged(alongX:)");
        AssertEqual(5.5, point.NudgedAlongY(1.5), "NudgedAlongY is nudged(alongY:)");
    }
}
