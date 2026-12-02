// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// A top-level protocol and a protocol nested in a type share the simple name <c>ScopedTwin</c>.
/// The nested one has no proxy of its own; before the fix that suppression was keyed by the simple
/// name, so the top-level protocol lost its proxy too and neither direction reached the other side.
/// </summary>
public class SameSimpleNameProtocolTests : TestBase
{
    public SameSimpleNameProtocolTests(TestResults results) : base(results) { }

    public void TestTopLevelProtocolImplementedInCSharpIsCalledFromSwift()
    {
        AssertEqual(31, Functions.ScopedTwinRead(new CSharpScopedTwin(31)), "Swift calls the C# implementation of the top-level protocol");
    }

    public void TestTopLevelProtocolReturnedFromSwiftIsReadInCSharp()
    {
        var twin = Functions.ScopedTwinMake(37);
        AssertEqual(37, twin.GetTwinValue(), "the Swift value comes back wrapped in the top-level protocol's proxy");
        AssertEqual(37, Functions.ScopedTwinRead(twin), "the wrapped Swift value goes back to Swift");
    }

    public void TestNestedProtocolStillTakesASwiftValue()
    {
        using var box = new ScopedTwinHost.NestedBox();
        AssertEqual(11, Functions.ScopedTwinReadNested(box), "a Swift conformer of the nested protocol reaches Swift");
    }
}

internal sealed class CSharpScopedTwin(int value) : IScopedTwin
{
    public int GetTwinValue() => value;
}
