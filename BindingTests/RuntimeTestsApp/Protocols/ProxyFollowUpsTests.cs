// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Follow-ups to the protocol proxies. See
/// <c>BindingTests/Sources/SwiftBindingsTestLib/Protocols/ProxyFollowUps.swift</c>.
///
/// <para>A child of a protocol with a factory or initializer requirement inherits the reason C#
/// cannot implement it. Only the declaring protocol was recognised as forward-only, so each child's
/// proxy was suppressed and every <c>any Child</c> Swift returned was an SB0006 stub.</para>
///
/// <para>A member whose only SB0008 position is a defaulted existential gets an unmarked overload
/// without it, for a nested protocol as for a top-level one, so a call that never passes a conformer
/// does not warn.</para>
///
/// <para>Protocols whose names differ only by case named one vtable global, so the second carrier
/// conformance failed the wrapper compile and was withdrawn. A renamed subclass overload hid an
/// inherited property of its new name.</para>
/// </summary>
public class ProxyFollowUpsTests : TestBase
{
    public ProxyFollowUpsTests(TestResults results) : base(results) { }

    // Each check below reads a member of the protocol the value was vended as. Swift's own reads of
    // the parent's members (Combined, Doubled) show the whole witness table came across. (A child
    // proxy's inherited members are covered by InheritedMemberForwardingTests.)
    public void TestRefinementOfAFactoryProtocolReadsSwiftValues()
    {
        var child = TestLibFunctions.MakeInheritedFactoryChild(4, 6);
        using (child as IDisposable)
        {
            AssertEqual(6, child.ChildValue, "ChildValue through the witness table");
            AssertEqual(463, child.Combined(3), "Combined(3) through the witness table");
#pragma warning disable SB0008 // a Swift-vended value passes back; a C# conformer would not
            AssertEqual(463, TestLibFunctions.ReadInheritedFactoryChild(child), "Swift reads the value it handed out");
#pragma warning restore SB0008
        }

        var grandchild = TestLibFunctions.MakeInheritedFactoryGrandchild(2, 3);
        using (grandchild as IDisposable)
            AssertEqual("value 2/3", grandchild.Label, "Label through the witness table");
    }

    public void TestRefinementOfAnInitializerProtocolReadsSwiftValues()
    {
        var child = TestLibFunctions.MakeInheritedInitChild(9);
        using (child as IDisposable)
            AssertEqual(18, child.GetDoubled(), "GetDoubled() through the witness table");
    }

    public void TestRefinementOfAFactoryOnlyProtocolReadsSwiftValues()
    {
        var child = TestLibFunctions.MakeTypeOnlyFactoryChild(5, 7);
        using (child as IDisposable)
            AssertEqual(12, child.Reading, "Reading through the witness table");
    }

    public void TestDefaultedForwardOnlyParameterHasAnUnmarkedOverload()
    {
        AssertUnmarked(typeof(ForwardOnlyTopTrackerHost).GetConstructor(new[] { typeof(string) }), "top-level host init(name:)");
        AssertUnmarked(typeof(ForwardOnlyTopTrackerHost).GetMethod("Measure", new[] { typeof(int) }), "top-level host Measure(int)");
        AssertUnmarked(typeof(ForwardOnlyTrackerHost).GetConstructor(new[] { typeof(string) }), "nested host init(name:)");
        AssertUnmarked(typeof(ForwardOnlyTrackerHost).GetMethod("Measure", new[] { typeof(int) }), "nested host Measure(int)");

        using var top = new ForwardOnlyTopTrackerHost("top");
        AssertEqual(5, top.Measure(5), "top-level Measure without a tracker");
        using var nested = new ForwardOnlyTrackerHost("nested");
        AssertEqual(5, nested.Measure(5), "nested Measure without a tracker");
    }

    /// <summary>
    /// The async member's unmarked overload. Both it and the marked member end in an optional
    /// CancellationToken, so the marked member requires the tracker in C# (Swift still defaults it)
    /// and a call without one binds the unmarked overload instead of tying with it.
    /// </summary>
    public async Task TestDefaultedForwardOnlyParameterHasAnUnmarkedAsyncOverload()
    {
        var token = typeof(System.Threading.CancellationToken);
        AssertUnmarked(typeof(ForwardOnlyTopTrackerHost).GetMethod("RunAsync", new[] { typeof(int), token }), "top-level host RunAsync(int, CancellationToken)");
        AssertUnmarked(typeof(ForwardOnlyTrackerHost).GetMethod("RunAsync", new[] { typeof(int), token }), "nested host RunAsync(int, CancellationToken)");

        using var top = new ForwardOnlyTopTrackerHost("top");
        AssertEqual(5, await WithTimeout(top.RunAsync(5), DefaultAsyncTimeout), "top-level RunAsync without a tracker");
        using var nested = new ForwardOnlyTrackerHost("nested");
        AssertEqual(6, await WithTimeout(nested.RunAsync(6), DefaultAsyncTimeout), "nested RunAsync without a tracker");

        var topTracker = TestLibFunctions.MakeSwiftForwardOnlyTracker();
        var nestedTracker = TestLibFunctions.MakeSwiftNestedForwardOnlyTracker();
        using (topTracker as IDisposable)
        using (nestedTracker as IDisposable)
        {
#pragma warning disable SB0008 // the trackers are Swift-vended
            AssertEqual(12, await WithTimeout(top.RunAsync(5, topTracker), DefaultAsyncTimeout), "top-level RunAsync with a Swift tracker");
            AssertEqual(13, await WithTimeout(nested.RunAsync(6, nestedTracker), DefaultAsyncTimeout), "nested RunAsync with a Swift tracker");
#pragma warning restore SB0008
        }
    }

    public void TestDefaultedForwardOnlyParameterStillTakesASwiftValue()
    {
        var topTracker = TestLibFunctions.MakeSwiftForwardOnlyTracker();
        var nestedTracker = TestLibFunctions.MakeSwiftNestedForwardOnlyTracker();
        using (topTracker as IDisposable)
        using (nestedTracker as IDisposable)
        {
            using var top = new ForwardOnlyTopTrackerHost("top");
            using var nested = new ForwardOnlyTrackerHost("nested");
#pragma warning disable SB0008 // the trackers are Swift-vended
            AssertEqual(12, top.Measure(5, topTracker), "top-level Measure with a Swift tracker");
            AssertEqual(12, nested.Measure(5, nestedTracker), "nested Measure with a Swift tracker");
#pragma warning restore SB0008
        }
    }

    public void TestProtocolsDifferingOnlyByCaseBothDispatchACSharpConformer()
    {
        AssertEqual(31, TestLibFunctions.ReadCaseNamedProbe(new UpperProbe()), "Swift calls the C# CaseNamedProbe");
        AssertEqual(47, TestLibFunctions.ReadLowerCaseNamedProbe(new LowerProbe()), "Swift calls the C# caseNamedProbe");
    }

    public void TestRenamedOverloadDoesNotHideTheInheritedProperty()
    {
        using var child = new RenamedOverloadPropertyChild();
        AssertEqual(41, child.ScaleTimes, "the inherited property reads on the subclass");
        AssertEqual(6, child.ScaleTimesMethod(3), "the renamed overload");
        AssertEqual(40, child.Scale(4), "the inherited method");
    }

    private void AssertUnmarked(MemberInfo? member, string what)
    {
        AssertNotNull(member, what + " exists");
        AssertNull(member!.GetCustomAttribute<ObsoleteAttribute>(), what + " carries no marker");
    }

    private sealed class UpperProbe : ICaseNamedProbe
    {
        public int GetUpperValue() => 31;
    }

    private sealed class LowerProbe : IcaseNamedProbe
    {
        public int GetLowerValue() => 47;
    }
}
