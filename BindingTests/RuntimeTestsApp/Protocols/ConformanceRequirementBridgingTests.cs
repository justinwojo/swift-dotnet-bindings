// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

#pragma warning disable SB0003 // concrete conformers: each interface call reaches the type's own implementation; SB0003 concerns Swift-vended values

/// <summary>
/// A conforming type whose Swift witness the binding names differently from the protocol's
/// interface member keeps its conformance: the interface carries the protocol's name, the type
/// keeps its own public name, and an explicit interface implementation forwards one to the other.
/// Each test casts the conformer to the interface and calls through it, so the value checked is
/// what the Swift witness returned.
///
/// The shapes: an overload family the protocol folds onto label-derived names while the type
/// leaves one bare; a witness renamed for a collision with the type's own property (and moved again
/// because a sibling already holds that rename); a struct
/// witness renamed by the type's accessor-style naming; synchronous witnesses for async
/// requirements, one beside a protocol-extension default; and an @objc requirement returning an optional, witnessed by a non-optional
/// method. The last test pins the shape that stays refused: in a pure-Swift protocol a same-named
/// method returning the type non-optional is an overload, not the witness, so the conformance is
/// not declared and the overload is not reachable through the interface.
/// </summary>
public class ConformanceRequirementBridgingTests : TestBase
{
    public ConformanceRequirementBridgingTests(TestResults results) : base(results) { }

    public void TestOverloadFamilyReachesEachWitnessThroughTheInterface()
    {
        using var recorder = new BridgedStageRecorder();
        IBridgedStageObserver observer = recorder;

        AssertEqual(305, observer.StageDidBegin(3, 5), "didBegin witness: id*100+value");
        AssertEqual(3005, observer.StageDidEnd(3, 5), "didEnd witness: id*1000+value");
        AssertEqual(37, observer.StageDidFail(3, "timeout"), "didFail witness: id*10+reason.count");
        AssertEqual(37, recorder.Stage(3, "timeout"), "The type's own name for the didFail witness still works");
    }

    public void TestWitnessRenamedForAPropertyCollisionReachesSwift()
    {
        using var gauge = new BridgedGauge(7);
        IBridgedMeasuring measuring = gauge;

        AssertEqual(21, measuring.Reading(3), "Interface member reaches reading(scaledBy:), not the sibling readingMethod(_:)");
        AssertEqual(7, gauge.Reading, "The colliding property keeps its name");
        AssertEqual(-3, gauge.ReadingMethod(3), "The sibling keeps the collision-rename name");
    }

    public void TestStructWitnessReachesSwiftThroughTheInterface()
    {
        using var tally = new BridgedTally(40);
        IBridgedTallying tallying = tally;

        AssertEqual(42, tallying.BridgedTally(2), "Interface member reaches bridgedTally(adding:)");
    }

    public void TestSynchronousWitnessCompletesTheAsyncRequirement()
    {
        using var renderer = new BridgedSyncRenderer();
        IBridgedAsyncRendering rendering = renderer;

        var render = rendering.RenderAsync(21);
        AssertTrue(render.IsCompletedSuccessfully, "A synchronous witness completes the task before returning it");
        AssertEqual(42, WithTimeout(render, DefaultAsyncTimeout).GetAwaiter().GetResult(),
            "render witness: input*2, chosen by Swift over the protocol extension's async default");

        AssertEqual(6, WithTimeout(rendering.ValidateAsync(5), DefaultAsyncTimeout).GetAwaiter().GetResult(), "validate witness: input+1");

        AssertEqual(0, renderer.ResetCount, "No reset yet");
        WithTimeout(rendering.ResetAsync(), DefaultAsyncTimeout).GetAwaiter().GetResult();
        AssertEqual(1, renderer.ResetCount, "reset witness ran once through the interface");
    }

    public void TestSynchronousWitnessErrorFaultsTheTask()
    {
        using var renderer = new BridgedSyncRenderer();
        IBridgedAsyncRendering rendering = renderer;

        var validate = rendering.ValidateAsync(-1);
        AssertTrue(validate.IsFaulted, "A thrown Swift error faults the task instead of escaping the call");
        AssertTrue(validate.Exception?.InnerException is SwiftException,
            $"The fault carries the Swift error; got {validate.Exception?.InnerException?.GetType().Name ?? "none"}");
    }

    public void TestCancelledTokenSkipsTheSynchronousWitness()
    {
        using var renderer = new BridgedSyncRenderer();
        IBridgedAsyncRendering rendering = renderer;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var reset = rendering.ResetAsync(cancellation.Token);
        AssertTrue(reset.IsCanceled, "A token cancelled before the call cancels the task");
        AssertEqual(0, renderer.ResetCount, "The witness did not run");
    }

    public void TestObjCNonOptionalWitnessSatisfiesTheOptionalRequirement()
    {
        using var captions = new BridgedObjCFixedCaptions();
        object boxed = captions;

        AssertTrue(boxed is IBridgedObjCCaptionProviding, "The type declares the @objc protocol's interface");
        AssertEqual("caption:title", ((IBridgedObjCCaptionProviding)boxed).Caption("title"), "Interface member reaches the witness");
    }

    public void TestPureSwiftOptionalityOverloadIsNotBoundToTheRequirement()
    {
        using var captions = new BridgedLegacyCaptions();
        object boxed = captions;

        AssertFalse(boxed is IBridgedCaptionProviding,
            "A non-optional same-named method is an overload in Swift, so the interface is not declared");
        AssertEqual("own:k", captions.Caption("k"), "The overload stays callable under its own name");
        AssertEqual("legacy:k", SwiftBindingsTestLib.Functions.BridgedCaptionThroughProtocol(captions, "k"),
            "Swift dispatches the requirement to the protocol-extension default, not the overload");
    }
}
