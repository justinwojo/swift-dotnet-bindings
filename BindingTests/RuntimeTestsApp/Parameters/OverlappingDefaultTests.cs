// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Threading.Tasks;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Parameters;

/// <summary>
/// Overload sets whose members are each valid on their own but whose C# optional tails overlap,
/// so a consumer call that stops inside both binds neither better (CS0121). Every test is written
/// as a CALL: the defect exists only at a consumer's call site, so the line compiling is the first
/// assertion, and the returned value proves which Swift declaration ran and which defaults Swift
/// applied. Swift resolves each of these calls to the declaration needing fewer defaults; the
/// binding must agree.
/// </summary>
public class OverlappingDefaultTests : TestBase
{
    public OverlappingDefaultTests(TestResults results) : base(results) { }

    #region Overlapping optional tails

    public void TestPick_ShortCallBindsShorterDeclaration()
    {
        using var picker = new OverlapPicker();

        AssertEqual("short v=1 scale=2", picker.Pick(1),
            "A one-argument call must bind the shorter declaration, as Swift's pick(1) does");
        AssertEqual("short v=1 scale=3", picker.Pick(1, 3),
            "A two-argument call must bind the shorter declaration, as Swift's pick(1, scale: 3) does");
        AssertEqual("long v=1 scale=3 offset=4", picker.Pick(1, 3, 4),
            "Passing offset must reach the longer declaration");
    }

    public async Task TestReadAsync_CancellationTokenTailDoesNotTie()
    {
        using var picker = new OverlapPicker();

        AssertEqual("plain id=7", await WithTimeout(picker.ReadAsync(7), DefaultAsyncTimeout),
            "A one-argument call must bind read(_:), whose only optional is the CancellationToken");
        AssertEqual("retries id=7 retries=5", await WithTimeout(picker.ReadAsync(7, 5), DefaultAsyncTimeout),
            "Passing retries must reach read(_:retries:)");
    }

    public async Task TestObserveAsync_OptionalHandlerTailDoesNotTie()
    {
        using var picker = new OverlapPicker();

        AssertEqual("plain id=8", await WithTimeout(picker.ObserveAsync(8), DefaultAsyncTimeout),
            "A request-only call must bind observe(_:)");

        int seen = 0;
        var handled = await WithTimeout(picker.ObserveAsync(8, value => seen = value), DefaultAsyncTimeout);
        AssertEqual("handler id=8 handled=true", handled, "Passing a handler must reach observe(_:onEvent:)");
        AssertEqual(8, seen, "The handler must be called with the id");
    }

    public void TestBlend_EqualArityOverloadsRequireTheDivergingArgument()
    {
        // Swift itself rejects blend(1) as ambiguous; C# requires the second argument of both.
        AssertEqual("weight a=1 weight=4", OverlapPicker.Blend(1, 4), "An Int32 second argument binds weight");
        AssertEqual("label a=1 label=y", OverlapPicker.Blend(1, "y"), "A string second argument binds label");
    }

    public void TestOverlapCounter_ShortConstructorCallBindsShorterInitializer()
    {
        using var shortForm = new OverlapCounter(5);
        AssertEqual(5, shortForm.Seed, "seed passes through");
        AssertEqual(1, shortForm.Step, "Swift applies step's default");
        AssertEqual(-1, shortForm.Limit, "A one-argument call must bind init(seed:step:)");

        using var twoArgs = new OverlapCounter(5, 2);
        AssertEqual(-1, twoArgs.Limit, "A two-argument call must bind init(seed:step:)");

        using var full = new OverlapCounter(5, 2, 30);
        AssertEqual(30, full.Limit, "Passing limit must reach init(seed:step:limit:)");
    }

    public void TestOverlapJoin_ShortFreeFunctionCallBindsShorterDeclaration()
    {
        AssertEqual("short a-", TestLibFunctions.OverlapJoin("a"), "A one-argument call binds the shorter function");
        AssertEqual("short a+", TestLibFunctions.OverlapJoin("a", "+"), "A two-argument call binds the shorter function");
        AssertEqual("long a+z", TestLibFunctions.OverlapJoin("a", "+", "z"), "Passing tail reaches the longer function");
    }

    #endregion

    #region A shorter call only one overlapping declaration takes

    // The two declarations of each pair share a byte-array first parameter and project their second
    // positions alike, so a two-argument call reaches both and needs a third argument. A
    // one-argument call reaches only the declaration that defaults everything after its first
    // parameter: it must stay callable and receive Swift's defaults.

    public void TestOverlapSealer_OneArgumentInitializerReceivesSwiftDefaults()
    {
        var nonce = new byte[] { 1, 2, 3 };

        using var shortForm = new OverlapSealer(nonce);
        AssertEqual("plain nonce=3 extra=nil size=16 mode=detached", shortForm.Summary,
            "A one-argument call must reach init(nonce:extra:size:mode:) with Swift's defaults");

        using var sized = new OverlapSealer(nonce, new byte[] { 9 }, 12);
        AssertEqual("plain nonce=3 extra=1 size=12 mode=detached", sized.Summary,
            "Passing a size must reach init(nonce:extra:size:mode:) and keep mode's default");

        using var full = new OverlapSealer(nonce, null, 8, OverlapSealMode.Combined);
        AssertEqual("plain nonce=3 extra=nil size=8 mode=combined", full.Summary,
            "The full call must reach init(nonce:extra:size:mode:)");

        using var tagged = new OverlapSealer(nonce, new byte[] { 7, 7 }, null);
        AssertEqual("tagged nonce=3 tag=2 extra=nil mode=detached", tagged.Summary,
            "A tag and an extra must reach init(nonce:tag:extra:mode:) and keep mode's default");

        using var taggedFull = new OverlapSealer(nonce, new byte[] { 7, 7 }, new byte[] { 5 }, OverlapSealMode.Combined);
        AssertEqual("tagged nonce=3 tag=2 extra=1 mode=combined", taggedFull.Summary,
            "The full call must reach init(nonce:tag:extra:mode:)");
    }

    public void TestOverlapSealer_OneArgumentMethodReceivesSwiftDefaults()
    {
        using var sealer = new OverlapSealer(new byte[] { 1 });
        var nonce = new byte[] { 1, 2 };

        AssertEqual("plain nonce=2 extra=nil size=16 mode=detached", sealer.Seal(nonce),
            "A one-argument call must reach seal(_:extra:size:mode:) with Swift's defaults");
        AssertEqual("plain nonce=2 extra=1 size=4 mode=detached", sealer.Seal(nonce, new byte[] { 9 }, 4),
            "Passing a size must reach seal(_:extra:size:mode:)");
        AssertEqual("tagged nonce=2 tag=1 extra=nil mode=combined",
            sealer.Seal(nonce, new byte[] { 7 }, null, OverlapSealMode.Combined),
            "A tag must reach seal(_:tag:extra:mode:)");
    }

    public async Task TestOverlapSealer_OneArgumentAsyncMethodReceivesSwiftDefaults()
    {
        using var sealer = new OverlapSealer(new byte[] { 1 });
        var nonce = new byte[] { 1, 2, 3, 4 };

        AssertEqual("plain nonce=4 extra=nil size=16", await WithTimeout(sealer.UnsealAsync(nonce), DefaultAsyncTimeout),
            "A one-argument call must reach unseal(_:extra:size:) with Swift's defaults");
        AssertEqual("plain nonce=4 extra=1 size=6", await WithTimeout(sealer.UnsealAsync(nonce, new byte[] { 9 }, 6), DefaultAsyncTimeout),
            "Passing a size must reach unseal(_:extra:size:)");
        AssertEqual("tagged nonce=4 tag=1 extra=nil", await WithTimeout(sealer.UnsealAsync(nonce, new byte[] { 7 }, null), DefaultAsyncTimeout),
            "A tag must reach unseal(_:tag:extra:)");
    }

    public void TestOverlapSeal_OneArgumentFreeFunctionReceivesSwiftDefaults()
    {
        var nonce = new byte[] { 1 };

        AssertEqual("plain nonce=1 extra=nil size=16", TestLibFunctions.OverlapSeal(nonce),
            "A one-argument call must reach overlapSeal(_:extra:size:) with Swift's defaults");
        AssertEqual("plain nonce=1 extra=nil size=2", TestLibFunctions.OverlapSeal(nonce, null, 2),
            "Passing a size must reach overlapSeal(_:extra:size:)");
        AssertEqual("tagged nonce=1 tag=2 extra=1", TestLibFunctions.OverlapSeal(nonce, new byte[] { 7, 7 }, new byte[] { 5 }),
            "A tag must reach overlapSeal(_:tag:extra:)");
    }

    #endregion

    #region Trimmed initializers beside same-arity initializers

    public void TestOverlapCanvas_TrimmedInitializerBesideUnrelatedStructInitializer()
    {
        using var model = new OverlapModel("m");
        using var fromModel = new OverlapCanvas(model);
        AssertEqual("model m level=4", fromModel.Summary,
            "The trimmed init(model:) must be emitted beside init(frame:) and let Swift apply options' default");

        using var frame = new OverlapFrame(3);
        using var fromFrame = new OverlapCanvas(frame);
        AssertEqual("frame w=3", fromFrame.Summary, "init(frame:) must stay reachable");
    }

    public void TestOverlapCanvas_TrimmedSetInitializerBesideStringArrayInitializer()
    {
        using var fromTones = new OverlapCanvas(new HashSet<OverlapTone> { OverlapTone.Warm, OverlapTone.Cool });
        AssertEqual("tones 2 level=4", fromTones.Summary,
            "The trimmed init(tones:) must be emitted beside init(names:)");

        using var fromNames = new OverlapCanvas(new[] { "a", "b" });
        AssertEqual("names a,b", fromNames.Summary, "init(names:) must stay reachable");
    }

    #endregion

    #region Overload cap

    public void TestTune_DeclinedTrimsDoNotUseUpTheCap()
    {
        using var ladder = new OverlapLadder();
        using var step = new OverlapStep(9);

        AssertEqual("tune 1 9 0 0 0 0 0", ladder.Tune(1, step),
            "The one-configuration form must be emitted although two shallower trims were declined");
        AssertEqual("tune 1 0 0 0 0 0 0", ladder.Tune(1), "The all-defaults form must stay");
        AssertEqual("five 1", ladder.Tune(1, step, step, step, step, step), "The five-step sibling must stay");
    }

    #endregion
}
