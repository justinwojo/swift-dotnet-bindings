// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// A protocol nested in a class (<c>NestedDelegateHost.Observer</c>) implemented in C# and called
/// from Swift, exactly as a top-level protocol is. Before nested protocols had a reverse-dispatch
/// proxy, a C# observer passed here was never called and every member taking one carried the SB0008
/// marker.
/// </summary>
public class NestedDelegateDispatchTests : TestBase
{
    public NestedDelegateDispatchTests(TestResults results) : base(results) { }

    private sealed class Tripler : NestedDelegateHost.IObserver
    {
        public int Calls;

        public int HostDidReport(int value)
        {
            Calls++;
            return value * 3;
        }
    }

    public void TestStoredObserverIsCalledFromSwift()
    {
        var tripler = new Tripler();
        using var host = new NestedDelegateHost("named", tripler);
        AssertEqual(12, host.Report(4), "Swift should call the C# observer stored by the initializer");
        AssertEqual(1, tripler.Calls, "the C# implementation ran once");
    }

    public void TestObserverLessInitializer()
    {
        using var host = new NestedDelegateHost("alone");
        AssertEqual(-1, host.Report(4), "no observer: Swift takes its own fallback");
        AssertEqual("alone", host.Name, "the initializer still ran");
    }

    public void TestObserverPassedDirectlyIsCalledFromSwift()
    {
        var tripler = new Tripler();
        using var host = new NestedDelegateHost((NestedDelegateHost.IObserver?)null);
        AssertEqual(21, host.ReportTo(tripler, 7), "Swift should call a C# observer passed as an argument");
    }

    public void TestNestedNonClassBoundProtocolIsCalledFromSwift()
    {
        using var outer = TestLibFunctions.MakeNestedProtoOuter("outer");
        var listener = new EchoListener();
        AssertEqual("heard 9", outer.Notify(listener, 9), "Swift should call a C# conformer of a nested protocol");
    }

    private sealed class EchoListener : NestedProtoOuter.IListener
    {
        public string OnEvent(int value) => $"heard {value}";
    }
}
