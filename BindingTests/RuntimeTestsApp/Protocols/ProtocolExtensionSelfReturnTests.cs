// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// A protocol-extension member returning <c>Self</c>, called on a non-frozen struct conformer.
/// The managed side calls it like any method returning that struct: it passes a result buffer
/// first, then self, then the arguments. The wrapper used to take self first and return a heap
/// buffer instead, so Swift read the empty result buffer as the receiver and the managed side read
/// a buffer nothing had written. The conformer stores a String, so a mis-read receiver is not a
/// harmless bit pattern. The class conformer of the same protocol is the reference-return control.
/// </summary>
public class ProtocolExtensionSelfReturnTests : TestBase
{
    public ProtocolExtensionSelfReturnTests(TestResults results) : base(results) { }

    public void TestStructSelfReturnWithArgument()
    {
        using var clip = new OrbitLoopClip("orbit", 3);
        using var repeated = clip.Repeated(4);

        AssertEqual("orbitx4", repeated.ClipName, "result built from the receiver and the argument");
        AssertEqual(12L, repeated.Turns, "turns multiplied by the argument");
        AssertEqual("orbit", clip.ClipName, "non-mutating member leaves the receiver alone");
        AssertEqual(3L, clip.Turns, "receiver turns unchanged");
    }

    public void TestStructSelfReturnWithoutArguments()
    {
        using var clip = new OrbitLoopClip("drift", 2);
        using var forever = clip.RepeatingForever();

        AssertEqual("drift-forever", forever.ClipName, "result of a member with no arguments");
        AssertEqual(-1L, forever.Turns, "turns of a member with no arguments");
    }

    public void TestStructSelfReturnRepeatedCallsKeepValues()
    {
        // Each call copies the stored String into a fresh result; a retain or release out of
        // balance on either side shows up as a wrong or unreadable name within a few rounds.
        using var clip = new OrbitLoopClip("loop", 1);
        for (var i = 1; i <= 64; i++)
        {
            using var repeated = clip.Repeated(i);
            AssertEqual($"loopx{i}", repeated.ClipName, $"round {i} name");
            AssertEqual((long)i, repeated.Turns, $"round {i} turns");
        }
        AssertEqual("loop", clip.ClipName, "receiver intact after repeated calls");
    }

    public void TestMutatingStructSelfReturnWritesBackAndReturns()
    {
        using var clip = new OrbitLoopClip("spin", 5);
        using var bumped = clip.Bumped();

        AssertEqual("spin+", bumped.ClipName, "returned value is the renamed one");
        AssertEqual(6L, bumped.Turns, "returned turns incremented");
        AssertEqual("spin+", clip.ClipName, "mutation written back to the receiver");
        AssertEqual(6L, clip.Turns, "receiver turns written back");
    }

    public void TestClosureBearingStructSelfReturn()
    {
        // The closure bridge passes self first and reads the struct Swift returns; a wrapper that
        // took a result pointer first would read the closure's function pointer as self.
        using var clip = new OrbitLoopClip("cue", 7);
        int calls = 0;
        for (var i = 1; i <= 16; i++)
        {
            using var cued = clip.Cued(() => calls++);
            AssertEqual("cue-cued", cued.ClipName, $"round {i} name");
            AssertEqual(8L, cued.Turns, $"round {i} turns");
        }
        AssertEqual(16, calls, "the closure ran once per call");
        AssertEqual("cue", clip.ClipName, "receiver unchanged");
    }

    public void TestClassConformerSelfReturnControl()
    {
        using var group = new GroupLoopClip("group", 2);
        using var repeated = group.Repeated(3);
        using var forever = group.RepeatingForever();

        AssertEqual("groupx3", repeated.ClipName, "class conformer result name");
        AssertEqual(6L, repeated.Turns, "class conformer result turns");
        AssertEqual("group-forever", forever.ClipName, "class conformer no-argument result");
        AssertEqual("group", group.ClipName, "class receiver unchanged");
    }
}
