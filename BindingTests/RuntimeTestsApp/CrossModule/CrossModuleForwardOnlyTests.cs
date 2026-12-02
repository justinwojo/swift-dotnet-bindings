// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.CrossModule;

/// <summary>
/// Another module's forward-only protocol. See
/// <c>BindingTests/Sources/SwiftBindingsTestLib/CrossModule/CrossModuleForwardOnly.swift</c>.
///
/// <para>The dependency's forward-only state was not known to this module's generation, so a member
/// taking <c>any DependencyForwardOnly</c> carried no SB0008 marker, though a C# conformer passed to
/// it cannot reach Swift. The dependency's binding now records it and this one reads it, for a
/// protocol nested in a type as for a top-level one.</para>
/// </summary>
public class CrossModuleForwardOnlyTests : TestBase
{
    public CrossModuleForwardOnlyTests(TestResults results) : base(results) { }

    public void TestSwiftVendedValueRoundTrips()
    {
        var value = TestLibFunctions.MakeCrossModuleForwardOnly(4);
        using (value as IDisposable)
        {
            AssertEqual(4, value.DependencyValue, "DependencyValue through the witness table");
#pragma warning disable SB0008 // a Swift-vended value passes back; a C# conformer would not
            AssertEqual(8, TestLibFunctions.ReadCrossModuleForwardOnly(value), "Swift reads the value it handed out");
#pragma warning restore SB0008
        }
    }

    public void TestSwiftVendedNestedValueRoundTrips()
    {
        var value = TestLibFunctions.MakeCrossModuleNestedForwardOnly();
        using (value as IDisposable)
        {
            AssertEqual(6, value.NestedValue, "NestedValue through the witness table");
#pragma warning disable SB0008 // a Swift-vended value passes back; a C# conformer would not
            AssertEqual(18, TestLibFunctions.ReadCrossModuleNestedForwardOnly(value), "Swift reads the value it handed out");
#pragma warning restore SB0008
        }
    }

    public void TestConsumersOfTheDependencysProtocolsCarryTheMarker()
    {
        foreach (var name in new[] { "ReadCrossModuleForwardOnly", "ReadCrossModuleNestedForwardOnly" })
        {
            var method = typeof(TestLibFunctions).GetMethod(name);
            AssertNotNull(method, name + " exists");
            var marker = method!.GetCustomAttribute<ObsoleteAttribute>();
            AssertNotNull(marker, name + " carries the consumer marker");
            AssertEqual("SB0008", marker!.DiagnosticId, name + "'s marker is SB0008");
        }
    }
}
