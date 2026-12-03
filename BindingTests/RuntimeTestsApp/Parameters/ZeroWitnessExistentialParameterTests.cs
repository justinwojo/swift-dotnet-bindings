// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Parameters;

/// <summary>
/// Pairs with <c>BindingTests/Sources/SwiftBindingsTestLib/Parameters/ZeroWitnessExistentialParameters.swift</c>.
/// A bare <c>Any</c> or <c>any Sendable</c> parameter of an @_cdecl-wrapped method takes a plain C#
/// value typed <c>object</c>. Swift describes what it received as <c>&lt;type&gt;:&lt;value&gt;</c>, so
/// each assertion checks both that the call reached Swift and that the value arrived with the Swift
/// type it boxes to.
/// </summary>
public class ZeroWitnessExistentialParameterTests : TestBase
{
    public ZeroWitnessExistentialParameterTests(TestResults results) : base(results) { }

    public void TestAnyParameterTakesPlainString()
    {
        using var sink = new ZeroWitnessParameterSink();
        AssertEqual("String:hello", sink.AcceptAny("hello"), "Any receives a small Swift String");
        AssertEqual("String:hello", sink.LastDescription, "Any small-string call records the same value");
        AssertEqual("Int:42", sink.AcceptAny(42L), "Any boxes long as Swift Int");
        AssertEqual("Int32:7", sink.AcceptAny(7), "Any boxes int as Swift Int32");
        AssertEqual("Double:2.5", sink.AcceptAny(2.5), "Any boxes double as Swift Double");
        AssertEqual("Bool:true", sink.AcceptAny(true), "Any boxes bool as Swift Bool");

        using var point = new ZeroWitnessParamPoint(3, 4);
        AssertEqual("ZeroWitnessParamPoint:ZeroWitnessParamPoint(x: 3, y: 4)", sink.AcceptAny(point),
            "Any preserves the dynamic type and fields of a Swift struct");
    }

    public void TestAnyParameterTakesHeapString()
    {
        // Longer than the 15-byte small-string form, so the boxed container holds a retained buffer.
        var text = new string('z', 80);
        using var sink = new ZeroWitnessParameterSink();
        for (int i = 0; i < 32; i++)
            AssertEqual($"String:{text}", sink.AcceptAny(text), $"iter {i}: heap string round-trips");
    }

    public void TestAnyParameterReleasesBoxedClassReference()
    {
        // Boxing a class instance retains it for the call. The caller owns that retain and must drop
        // it afterwards: a leak keeps the token alive after the C# wrapper is disposed, and a double
        // release crashes.
        int baseline = ZeroWitnessParamToken.LiveCount;
        using (var sink = new ZeroWitnessParameterSink())
        using (var token = new ZeroWitnessParamToken(5))
        {
            for (int i = 0; i < 16; i++)
                AssertEqual("ZeroWitnessParamToken:token#5", sink.AcceptAny(token), $"iter {i}: class instance round-trips");
            AssertEqual(baseline + 1, ZeroWitnessParamToken.LiveCount, "only the C# wrapper keeps the token alive");
        }
        ForceGC();
        AssertEqual(baseline, ZeroWitnessParamToken.LiveCount, "token is freed once the wrapper is disposed");
    }

    public void TestSendableParameterTakesPlainValues()
    {
        using var sink = new ZeroWitnessParameterSink();
        AssertEqual("String:sent", sink.AcceptSendable("sent"), "string arrives through any Sendable");
        AssertEqual("Int:9", sink.AcceptSendable(9L), "long arrives through any Sendable");
        AssertEqual("Double:0.25", sink.AcceptSendable(0.25), "double arrives through any Sendable");
    }

    public void TestZeroWitnessParameterBetweenOrdinaryParameters()
    {
        using var sink = new ZeroWitnessParameterSink();
        AssertEqual("pre|String:mid|3", sink.AcceptLabeled("pre", "mid", 3),
            "AcceptLabeled preserves the positions around its Any argument");

        sink.Store(11L);
        AssertEqual("Int:11", sink.LastDescription, "Void Store records its boxed Swift Int");
    }

    public async Task TestAsyncAnyParameterTakesPlainString()
    {
        using (var sink = new ZeroWitnessParameterSink())
        {
            var text = new string('a', 40);
            AssertEqual($"String:{text}", await sink.AcceptAnyAsync(text), "Async Any preserves the heap-backed string");
        }

        using (var sink = new ZeroWitnessParameterSink())
            AssertEqual("Int:21", await sink.AcceptSendableAsync(21L), "Async any Sendable preserves the Swift Int");
    }

    public async Task TestAsyncAnyParameterReleasesBoxedClassReference()
    {
        int baseline = ZeroWitnessParamToken.LiveCount;
        using (var sink = new ZeroWitnessParameterSink())
        using (var token = new ZeroWitnessParamToken(8))
        {
            for (int i = 0; i < 8; i++)
                AssertEqual("ZeroWitnessParamToken:token#8", await sink.AcceptAnyAsync(token), $"iter {i}: async class instance round-trips");
        }
        // Each call's Swift task drops its copy when it is torn down, which can land after the
        // awaited result reached C#; the drain waits for those releases and nothing else.
        LifetimeTracker.AssertCounterDrainsTo(() => ZeroWitnessParamToken.LiveCount, baseline,
            "async call releases its boxed retain");
    }
}
