// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Closures;

/// <summary>
/// Pairs with <c>BindingTests/Sources/SwiftBindingsTestLib/Closures/AutoclosureLowering.swift</c>.
/// An <c>@autoclosure () -> Any</c> parameter binds as an eager <c>object</c> parameter: the value is
/// passed to Swift, which wraps it into the autoclosure. These members used to be tombstones that
/// threw on every call.
/// </summary>
public class AutoclosureLoweringTests : TestBase
{
    public AutoclosureLoweringTests(TestResults results) : base(results) { }

    public void TestAutoclosureLowering_StaticMemberWithDefaults()
    {
        AssertEqual("info|String:hello|true|0", AutoclosureLogSink.Info("hello"),
            "the message reached Swift and the caller-location and context defaults were Swift's");
        AssertEqual("info|Int32:7|true|0", AutoclosureLogSink.Info(7),
            "a boxed int reaches the autoclosure as Swift Int32");
    }

    public void TestAutoclosureLowering_InstanceMember()
    {
        using var sink = new AutoclosureLogSink();

        AssertEqual("W|String:careful", sink.Warn("careful"), "the default prefix was Swift's");
        AssertEqual("E|Double:2.5", sink.Warn(2.5, "E"), "the passed prefix reached Swift");
        AssertEqual("E|Double:2.5", sink.LastLine, "the call ran on the instance");
    }

    public void TestAutoclosureLowering_ValueIsEager()
    {
        using var sink = new AutoclosureLogSink();

        AssertEqual("String:on", sink.Debug(true, "on"), "an enabled call describes the value");
        AssertEqual("skipped", sink.Debug(false, "off"), "a disabled call never asks for the value");
    }

    public void TestAutoclosureLowering_FreeFunction()
    {
        AssertEqual("1|String:x", TestLibFunctions.AutoclosureLoweringLine("x"), "the default level was Swift's");
        AssertEqual("4|Bool:true", TestLibFunctions.AutoclosureLoweringLine(true, 4), "the passed level reached Swift");
    }

    /// <summary>
    /// The subclass's <c>route(_: @autoclosure () -> Any)</c> is not lowered: Swift would bind the
    /// eager call to the inherited <c>route&lt;T&gt;(_:)</c>, so the member stays a tombstone rather than
    /// silently running the base. Its sibling <c>tag(_:)</c>, with no rival, is lowered.
    /// </summary>
    public void TestAutoclosureLowering_InheritedValueOverloadKeepsTheTombstone()
    {
        using var derived = new AutoclosureLoweringDerived();

        AssertEqual("tag|Int32:3", derived.Tag(3), "a member with no rival is lowered");
#pragma warning disable SB0005
        AssertThrows<NotSupportedException>(() => derived.Route((object?)"x"),
            "the member an inherited overload would capture stays a tombstone");
#pragma warning restore SB0005
    }

    /// <summary>
    /// <c>record(to: @autoclosure () -> some RegionLabeled)</c> binds as a generic eager parameter;
    /// the value reaches Swift as the conformer it is. It used to be marshalled as a concrete type and
    /// the member was withdrawn.
    /// </summary>
    public void TestAutoclosureLowering_OpaqueResultIsAGenericValue()
    {
        using var recorder = new RegionRecorder();
        using var region = new RecordedRegion("north");

        recorder.Record(region);

        AssertEqual("region:north", recorder.LastLabel, "Swift read the value through its protocol");
    }
}
