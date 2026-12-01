// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

#pragma warning disable SB0001 // CallConvSwift P/Invoke warning

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// A builder-style protocol whose public surface lives in its extension, bound onto a class and a
/// struct conformer through the same marshalling an ordinary method of the conformer gets: String,
/// raw-value enum, payload enum, resilient struct and array arguments, optional callbacks, String,
/// array, struct and enum results, a throwing member, and Swift default arguments. Every value is
/// read back from the log the Swift side wrote, so each round trip proves the exact argument
/// crossed. A managed implementation of the protocol is driven through Swift as well.
/// </summary>
public class ProtocolExtensionOptionSetterTests : TestBase
{
    public ProtocolExtensionOptionSetterTests(TestResults results) : base(results) { }

    private const string Title = "héllo, wörld ✓ — a title long enough to leave small-string storage";

    // ─── Arguments ───────────────────────────────────────────────────

    public void TestClassConformerSettersRecordTheExactArguments()
    {
        using var options = new PoptImageOptions();
        using (options.Title(Title)) { }
        using (options.FitMode(PoptFitMode.Fill)) { }
        using (var retry = PoptRetry.Times(4))
        using (options.Retry(retry)) { }
        using (var insets = new PoptInsets(2.5, 7.25))
        using (options.Insets(insets)) { }
        using (options.Tags(new[] { "alpha", "βeta", "" })) { }

        using var log = options.Log;
        AssertEqual(Title, log.Title, "String argument");
        AssertEqual(2, log.FitRaw, "raw-value enum argument");
        AssertEqual(4, log.RetryCode, "payload enum argument");
        AssertEqual(2.5, log.InsetsTop, "resilient struct argument (top)");
        AssertEqual(7.25, log.InsetsLeft, "resilient struct argument (left)");
        AssertEqual(3, log.TagCount, "array argument count");
        AssertEqual("βeta", log.Tag(1), "array argument element");
        AssertEqual("", log.Tag(2), "array argument empty element");
    }

    public void TestStructConformerSettersRecordTheExactArguments()
    {
        using var options = new PoptOptionsValue();
        using (options.Title(Title)) { }
        using (options.FitMode(PoptFitMode.Center)) { }
        using (options.Retry(PoptRetry.Forever)) { }
        using (var insets = new PoptInsets(-1, 9))
        using (options.Insets(insets)) { }
        using (options.Tags(new[] { "one" })) { }

        using var log = options.Log;
        AssertEqual(Title, log.Title, "String argument");
        AssertEqual(3, log.FitRaw, "raw-value enum argument");
        AssertEqual(-1, log.RetryCode, "payload enum argument");
        AssertEqual(-1.0, log.InsetsTop, "resilient struct argument (top)");
        AssertEqual(9.0, log.InsetsLeft, "resilient struct argument (left)");
        AssertEqual(1, log.TagCount, "array argument count");
        AssertEqual("one", log.Tag(0), "array argument element");
    }

    public void TestSetterChainReturnsTheSameConformer()
    {
        using var options = new PoptImageOptions();
        using var chained = options.Title("first");
        using (chained.FitMode(PoptFitMode.Fit)) { }
        using var log = options.Log;
        AssertEqual("first", log.Title, "a chained call reaches the same Swift object");

        using var value = new PoptOptionsValue();
        using var copy = value.Title("copied");
        using var valueLog = copy.Log;
        AssertEqual("copied", valueLog.Title, "the struct result carries the shared log");
    }

    public void TestOptionalCallbacksAreStoredAndInvoked()
    {
        using var options = new PoptImageOptions();
        int received = 0;
        string? failure = null;
        using (options.OnSuccess(v => received = v)) { }
        using (options.OnFailure(message => failure = message)) { }

        using var log = options.Log;
        AssertTrue(log.HasSuccessHandler, "success callback stored");
        AssertTrue(log.HasFailureHandler, "failure callback stored");
        log.FireSuccess(42);
        log.FireFailure("timed out ✗");
        AssertEqual(42, received, "success callback argument");
        AssertEqual("timed out ✗", failure, "failure callback argument");

        using (options.OnSuccess(null)) { }
        AssertFalse(log.HasSuccessHandler, "a null callback clears the stored one");
    }

    public void TestStructConformerOptionalCallbackIsInvoked()
    {
        using var options = new PoptOptionsValue();
        int received = 0;
        using (options.OnSuccess(v => received = v * 2)) { }
        using var log = options.Log;
        log.FireSuccess(21);
        AssertEqual(42, received, "success callback argument through a struct conformer");
    }

    // ─── Results ─────────────────────────────────────────────────────

    public void TestStringInStringOut()
    {
        using var options = new PoptImageOptions();
        using (options.Title("t")) { }
        AssertEqual("done:t", options.Finish("done"), "String result built from the String argument");
        using var log = options.Log;
        AssertEqual("done", log.LastFinish, "String argument observed");

        using var value = new PoptOptionsValue();
        using (value.Title(Title)) { }
        AssertEqual($"ok:{Title}", value.Finish("ok"), "String result through a struct conformer");
    }

    public void TestArrayStructAndEnumResults()
    {
        using var options = new PoptImageOptions();
        using (options.Tags(new[] { "x", "y" })) { }
        using (options.FitMode(PoptFitMode.Fill)) { }
        using (var retry = PoptRetry.Times(6))
        using (options.Retry(retry)) { }
        using (var insets = new PoptInsets(3, 4))
        using (options.Insets(insets)) { }

        var tags = options.GetCollectedTags();
        AssertEqual(2, tags.Count, "array result count");
        AssertEqual("y", tags[1], "array result element");
        AssertEqual(PoptFitMode.Fill, options.GetCurrentFit(), "raw-value enum result");
        using var currentRetry = options.GetCurrentRetry();
        AssertTrue(currentRetry.TryGetTimes(out var times), "payload enum result case");
        AssertEqual(6, times, "payload enum result payload");
        using var currentInsets = options.GetCurrentInsets();
        AssertEqual(3.0, currentInsets.Top, "struct result");
    }

    public void TestThrowingMemberReturnsItsResultOrThrows()
    {
        using var options = new PoptImageOptions();
        using (options.Tags(new[] { "a", "b" })) { }
        var sealedTags = options.SealTags("!");
        AssertEqual(2, sealedTags.Count, "throwing member result count");
        AssertEqual("b!", sealedTags[1], "throwing member result element");

        AssertThrows<SwiftException<PoptFinishError>>(() => options.SealTags(""),
            "an empty suffix surfaces the Swift error");

        using var value = new PoptOptionsValue();
        AssertThrows<SwiftException<PoptFinishError>>(() => value.SealTags(""),
            "the struct conformer surfaces the Swift error");
    }

    // ─── Swift default arguments ─────────────────────────────────────

    public void TestDefaultedBoolIsObservedWithAndWithoutTheArgument()
    {
        using var options = new PoptImageOptions();
        using var log = options.Log;
        AssertEqual(1, options.AddChild("first", true), "first child");
        AssertTrue(log.LastPreserving, "an explicit argument is observed");
        AssertEqual(2, options.AddChild("second"), "second child");
        AssertFalse(log.LastPreserving, "the omitted argument takes the Swift default (false)");
    }

    public void TestTwoTrailingDefaultsAreObserved()
    {
        using var options = new PoptOptionsValue();
        using var log = options.Log;
        AssertEqual("p3", options.Describe("p"), "both defaults");
        AssertEqual(3, log.LastCount, "the count default is 3");
        AssertFalse(log.LastUppercase, "the uppercase default is false");

        AssertEqual("Q5", options.Describe("q", 5, true), "both arguments given");
        AssertEqual(5, log.LastCount, "explicit count observed");
        AssertTrue(log.LastUppercase, "explicit uppercase observed");
    }

    public void TestDefaultWithoutAManagedLiteralIsForwarded()
    {
        using var options = new PoptImageOptions();
        AssertEqual("0|x|0", options.Pad("x"), "the omitted struct argument takes the Swift default (.zero)");
        using var insets = new PoptInsets(2, 3);
        AssertEqual("2|x|3", options.Pad("x", insets), "an explicit struct argument is observed");
    }

    // ─── Managed implementation ──────────────────────────────────────

    private sealed class ManagedSetter : IPoptOptionSetter
    {
        public PoptOptionLog Log { get; } = new PoptOptionLog();
    }

    public void TestManagedImplementationIsDrivenThroughTheExtension()
    {
        var setter = new ManagedSetter();
        AssertEqual("applied:managed", TestLibFunctions.PoptApplyTitle(setter, "managed"),
            "the extension chain reads the managed log through its callback slot");
        AssertEqual("managed", setter.Log.Title, "the extension wrote the managed implementation's log");
        AssertEqual("applied", setter.Log.LastFinish, "the chained String member observed its argument");
    }
}
