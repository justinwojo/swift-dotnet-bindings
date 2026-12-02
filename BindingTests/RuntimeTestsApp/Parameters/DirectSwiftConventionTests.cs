// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Linq;
using System.Runtime.CompilerServices;
using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Parameters;

/// <summary>
/// Pairs with <c>BindingTests/Sources/SwiftBindingsTestLib/Parameters/DirectSwiftConventionShapes.swift</c>.
/// Each <c>direct…</c> function declares its own generic parameter taken <c>inout</c>, so no @_cdecl
/// wrapper or native thunk can carry it and the binding calls Swift directly with the Swift calling
/// convention. The shapes are the ones whose Swift lowering differs from their C# type: a non-frozen
/// enum (by address in, indirect result out), a frozen enum (a one-byte tag), a zero-size one-case
/// enum (nothing at all) and a bare <c>Any</c> (by address in, indirect result out). The
/// <c>thunk…</c> functions are the same shapes on the native thunk. Every call checks the value
/// Swift computed from what it received, and the <c>inout</c> holder's step count, which Swift
/// increments, so a call that never reached Swift or reached it with shifted arguments fails.
///
/// <para>A direct call the executing engine mishandles is refused before it reaches Swift (see
/// <c>TransitionGuardTests</c>): the self register on Mono, and the shapes the CoreCLR interpreter
/// mishandles. Where the engine may refuse a call the test accepts a refusal for exactly those
/// shapes; everywhere else the call must run.</para>
/// </summary>
public class DirectSwiftConventionTests : TestBase
{
    public DirectSwiftConventionTests(TestResults results) : base(results) { }

    private static bool IsCoreClrInterpreter =>
        !SwiftRuntimeInfo.IsMonoRuntime && RuntimeFeature.IsDynamicCodeSupported && !RuntimeFeature.IsDynamicCodeCompiled;

    /// <summary>
    /// Runs a direct call. Only an engine that may refuse the call's shapes may refuse it, and then
    /// only the member under test (<paramref name="member"/>, a prefix of the member as the binding
    /// spells it) and only for a shape it is known to mishandle; any other refusal fails the test.
    /// </summary>
    private void RunDirect(string member, Action call, bool usesSelfRegister = false)
    {
        bool mayRefuse = IsCoreClrInterpreter || (usesSelfRegister && SwiftRuntimeInfo.IsMonoRuntime);
        try
        {
            call();
        }
        catch (SwiftTransitionUnsupportedException refusal) when (mayRefuse)
        {
            AssertTrue(refusal.Member.StartsWith(member, StringComparison.Ordinal), $"{member}: the refusal is the member's own, not {refusal.Member}'s");
            AssertTrue(refusal.RefusedFacts != SwiftTransitionFacts.None, $"{member}: a refusal names what it refused");
            if (SwiftRuntimeInfo.IsMonoRuntime)
                AssertEqual(SwiftTransitionFacts.SelfRegister, refusal.RefusedFacts & ~SwiftTransitionFacts.FunctionPointerSelfRegister,
                    $"{member}: Mono refuses only the self register");
        }
    }

    // MARK: Non-frozen enum

    public void TestNonFrozenEnumCrossesByAddressAndComesBackIndirectly()
    {
        RunDirect("Functions.DirectAdvanceLane<", () =>
        {
            using var holder = new DirectLaneCounter(0);
            var counter = holder;
            AssertEqual(DirectLane.Busy, TestLibFunctions.DirectAdvanceLane(ref counter, DirectLane.Idle), "idle advances to busy");
            AssertEqual(DirectLane.Done, TestLibFunctions.DirectAdvanceLane(ref counter, DirectLane.Busy), "busy advances to done");
            AssertEqual(DirectLane.Idle, TestLibFunctions.DirectAdvanceLane(ref counter, DirectLane.Done), "done wraps to idle");
            AssertEqual(3, counter.Steps, "Swift incremented the inout holder once per call");
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
    }

    public void TestNonFrozenEnumArgumentArrivesAsItsCase()
    {
        // The raw values (10, 20, 30) are neither the cases' indices nor their C# constants, so a
        // value that crossed as an integer would name another case or none.
        RunDirect("Functions.DirectLaneRawValue<", () =>
        {
            using var holder = new DirectLaneCounter(5);
            var counter = holder;
            AssertEqual(10, TestLibFunctions.DirectLaneRawValue(ref counter, DirectLane.Idle), "idle's raw value");
            AssertEqual(20, TestLibFunctions.DirectLaneRawValue(ref counter, DirectLane.Busy), "busy's raw value");
            AssertEqual(30, TestLibFunctions.DirectLaneRawValue(ref counter, DirectLane.Done), "done's raw value");
            AssertEqual(8, counter.Steps, "Swift incremented the inout holder once per call");
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
    }

    // MARK: Frozen enums

    public void TestFrozenByteEnumRoundTrips()
    {
        RunDirect("Functions.DirectAdvanceByteLane<", () =>
        {
            using var holder = new DirectLaneCounter(0);
            var counter = holder;
            AssertEqual(DirectByteLane.Mid, TestLibFunctions.DirectAdvanceByteLane(ref counter, DirectByteLane.Low), "low advances to mid");
            AssertEqual(DirectByteLane.High, TestLibFunctions.DirectAdvanceByteLane(ref counter, DirectByteLane.Mid), "mid advances to high");
            AssertEqual(DirectByteLane.Low, TestLibFunctions.DirectAdvanceByteLane(ref counter, DirectByteLane.High), "high wraps to low");
            AssertEqual(3, counter.Steps, "Swift incremented the inout holder once per call");
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
    }

    public void TestFrozenEnumWithIntUnderlyingTypeReadsOnlyTheTagByte()
    {
        // Swift returns the one-byte tag; the upper bits of the return register are not part of it.
        RunDirect("Functions.DirectAdvancePhase<", () =>
        {
            using var holder = new DirectLaneCounter(0);
            var counter = holder;
            for (int i = 0; i < 4; i++)
            {
                AssertEqual(DirectPhase.Middle, TestLibFunctions.DirectAdvancePhase(ref counter, DirectPhase.Early), $"call {i}: early advances to middle");
                AssertEqual(DirectPhase.Late, TestLibFunctions.DirectAdvancePhase(ref counter, DirectPhase.Middle), $"call {i}: middle advances to late");
                AssertEqual(DirectPhase.Early, TestLibFunctions.DirectAdvancePhase(ref counter, DirectPhase.Late), $"call {i}: late wraps to early");
            }
            AssertEqual(12, counter.Steps, "Swift incremented the inout holder once per call");
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
    }

    // MARK: inout enum

    public void TestInOutNonFrozenEnumIsWrittenBackThroughItsCase()
    {
        // Swift reads and writes the enum through the address; the binding writes the C# value in
        // and reads Swift's back, both through the case codec, not as the raw or C# integer.
        RunDirect("Functions.DirectCycleLane<", () =>
        {
            using var holder = new DirectLaneCounter(0);
            var counter = holder;
            var lane = DirectLane.Idle;
            TestLibFunctions.DirectCycleLane(ref counter, ref lane);
            AssertEqual(DirectLane.Busy, lane, "idle advances to busy in place");
            TestLibFunctions.DirectCycleLane(ref counter, ref lane);
            AssertEqual(DirectLane.Done, lane, "busy advances to done in place");
            TestLibFunctions.DirectCycleLane(ref counter, ref lane);
            AssertEqual(DirectLane.Idle, lane, "done wraps to idle in place");
            AssertEqual(3, counter.Steps, "Swift incremented the inout holder once per call");
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
    }

    public void TestInOutFrozenEnumIsWrittenBackAsItsTag()
    {
        RunDirect("Functions.DirectCyclePhase<", () =>
        {
            using var holder = new DirectLaneCounter(0);
            var counter = holder;
            var phase = DirectPhase.Middle;
            TestLibFunctions.DirectCyclePhase(ref counter, ref phase);
            AssertEqual(DirectPhase.Late, phase, "middle advances to late in place");
            TestLibFunctions.DirectCyclePhase(ref counter, ref phase);
            AssertEqual(DirectPhase.Early, phase, "late wraps to early in place");
            AssertEqual(2, counter.Steps, "Swift incremented the inout holder once per call");
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
    }

    // MARK: Floored enum case

    /// <summary>
    /// A case floored above the running OS (iOS 99) is refused in managed code before the direct
    /// call, on each carrier that hands Swift the value by address or by reference; a refused
    /// <c>inout</c> value is left as it was and Swift never ran. The floored constant is reached
    /// through <see cref="Enum.Parse{TEnum}(string)"/> (see <c>FlooredEnumCaseTests</c>).
    /// </summary>
    public void TestFlooredEnumCaseIsRefusedBeforeTheDirectCall()
    {
        var future = Enum.Parse<FlooredCaseMode>("Future");
        var objcFuture = Enum.Parse<FlooredObjCLevel>("Future");
        RunDirect("Functions.DirectFloored", () =>
        {
            using var holder = new DirectLaneCounter(0);
            var counter = holder;
            AssertRefusedFloor(() => TestLibFunctions.DirectFlooredCaseModeRawValue(ref counter, future), "A non-frozen enum by value");
            var mode = future;
            AssertRefusedFloor(() => TestLibFunctions.DirectFlooredCaseModeInOutRawValue(ref counter, ref mode), "An inout Swift enum");
            AssertEqual(future, mode, "A refused inout Swift enum is left as it was");
            var level = objcFuture;
            AssertRefusedFloor(() => TestLibFunctions.DirectFlooredObjCLevelInOutRawValue(ref counter, ref level), "An inout @objc enum");
            AssertEqual(objcFuture, level, "A refused inout @objc enum is left as it was");
            AssertEqual(0, counter.Steps, "Swift ran for none of the refused calls");
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
    }

    public void TestAvailableEnumCasePassesTheDirectCallsFloor()
    {
        var enhanced = Enum.Parse<FlooredCaseMode>("Enhanced");
        RunDirect("Functions.DirectFloored", () =>
        {
            using var holder = new DirectLaneCounter(0);
            var counter = holder;
            AssertEqual(1, TestLibFunctions.DirectFlooredCaseModeRawValue(ref counter, enhanced), "A met case by value reaches Swift");
            var mode = enhanced;
            AssertEqual(1, TestLibFunctions.DirectFlooredCaseModeInOutRawValue(ref counter, ref mode), "A met inout case reaches Swift");
            AssertEqual(FlooredCaseMode.Standard, mode, "Swift's write to the inout Swift enum comes back");
            var level = FlooredObjCLevel.Low;
            AssertEqual((nint)0, TestLibFunctions.DirectFlooredObjCLevelInOutRawValue(ref counter, ref level), "An inout @objc enum reaches Swift");
            AssertEqual(FlooredObjCLevel.Mid, level, "Swift's write to the inout @objc enum comes back");
            AssertEqual(3, counter.Steps, "Swift incremented the inout holder once per call");
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
    }

    private void AssertRefusedFloor(Action call, string what)
    {
        try
        {
            call();
            AssertTrue(false, $"{what} reached Swift with a case the OS lacks");
        }
        catch (PlatformNotSupportedException e)
        {
            AssertTrue(e.Message.Contains("99.0", StringComparison.Ordinal), $"{what} names the case's floor: {e.Message}");
        }
    }

    // MARK: Zero-size enum

    public void TestZeroSizeEnumTakesNoRegisterOnTheDirectCall()
    {
        RunDirect("Functions.DirectUnitBe", () =>
        {
            using var holder = new DirectLaneCounter(0);
            var counter = holder;
            AssertEqual((nint)102, TestLibFunctions.DirectUnitBetween(ref counter, 1, DirectUnit.Only, 2),
                "the integer after the zero-size enum arrives as the second integer");
            AssertEqual((nint)(-700 + 9), TestLibFunctions.DirectUnitBetween(ref counter, -7, DirectUnit.Only, 9),
                "both integers arrive in their own places");

            using var box = new DirectLaneBox(41);
            AssertEqual((nint)41, TestLibFunctions.DirectUnitBeforeBox(ref counter, DirectUnit.Only, box),
                "the class reference after the zero-size enum arrives as the reference");
            AssertEqual(3, counter.Steps, "Swift incremented the inout holder once per call");
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
    }

    public void TestZeroSizeEnumResultIsItsOnlyCase()
    {
        RunDirect("Functions.DirectUnitResult<", () =>
        {
            using var holder = new DirectLaneCounter(1);
            var counter = holder;
            AssertEqual(DirectUnit.Only, TestLibFunctions.DirectUnitResult(ref counter, 4), "the result is the enum's only case");
            AssertEqual(DirectUnit.Only, TestLibFunctions.DirectUnitResult(ref counter, 5), "and again");
            AssertEqual(10, counter.Steps, "Swift read the integer argument in its place");
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
    }

    public void TestZeroSizeEnumTakesNoRegisterOnTheNativeThunk()
    {
        AssertEqual((nint)102, TestLibFunctions.ThunkUnitBetween(1, DirectUnit.Only, 2),
            "the integer after the zero-size enum arrives as the second integer");
        AssertEqual((nint)(-300 + 8), TestLibFunctions.ThunkUnitBetween(-3, DirectUnit.Only, 8),
            "both integers arrive in their own places");
        using var box = new DirectLaneBox(17);
        AssertEqual((nint)17, TestLibFunctions.ThunkUnitBeforeBox(DirectUnit.Only, box),
            "the class reference after the zero-size enum arrives as the reference");
        AssertEqual(DirectUnit.Only, TestLibFunctions.ThunkUnitResult(6), "the result is the enum's only case");
    }

    public void TestFrozenEnumOnTheNativeThunkRoundTrips()
    {
        AssertEqual(DirectByteLane.High, TestLibFunctions.ThunkAdvanceByteLane(DirectByteLane.Mid), "mid advances to high");
        AssertEqual(DirectByteLane.Low, TestLibFunctions.ThunkAdvanceByteLane(DirectByteLane.High), "high wraps to low");
    }

    // MARK: Bare Any

    public void TestBareAnyArgumentCrossesByAddress()
    {
        RunDirect("Functions.DirectDescribeAny<", () =>
        {
            using var holder = new DirectLaneCounter(0);
            var counter = holder;
            AssertEqual("String:hello#7", TestLibFunctions.DirectDescribeAny(ref counter, "hello", 7), "a small string and the tag after it");
            var text = new string('q', 64);
            AssertEqual($"String:{text}#8", TestLibFunctions.DirectDescribeAny(ref counter, text, 8), "a heap string");
            AssertEqual("Int:42#9", TestLibFunctions.DirectDescribeAny(ref counter, 42L, 9), "a long boxes as Swift Int");
            AssertEqual("Int32:5#10", TestLibFunctions.DirectDescribeAny(ref counter, 5, 10), "an int boxes as Swift Int32");
            AssertEqual("Bool:true#11", TestLibFunctions.DirectDescribeAny(ref counter, true, 11), "a bool boxes as Swift Bool");
            AssertEqual(5, counter.Steps, "Swift incremented the inout holder once per call");
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
    }

    public void TestBareAnyArgumentReleasesTheBoxedClass()
    {
        int baseline = DirectLaneBox.LiveCount;
        RunDirect("Functions.DirectDescribeAny<", () =>
        {
            using var holder = new DirectLaneCounter(0);
            var counter = holder;
            using (var box = new DirectLaneBox(23))
            {
                for (int i = 0; i < 8; i++)
                    AssertEqual($"Box:23#{i}", TestLibFunctions.DirectDescribeAny(ref counter, box, i), $"call {i}: a class instance arrives as itself");
                AssertEqual(baseline + 1, DirectLaneBox.LiveCount, "only the C# wrapper keeps the box alive");
            }
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
        ForceGC();
        AssertEqual(baseline, DirectLaneBox.LiveCount, "the box is freed once its wrapper is disposed");
    }

    public void TestBareAnyResultComesBackIndirectly()
    {
        RunDirect("Functions.DirectMakeAny<", () =>
        {
            using var holder = new DirectLaneCounter(0);
            var counter = holder;
            for (int seed = 0; seed < 4; seed++)
            {
                var made = TestLibFunctions.DirectMakeAny(ref counter, 20 + seed);
                AssertNotNull(made, $"seed {seed}: Swift returned a value");
                AssertEqual(2L * (20 + seed), Convert.ToInt64(made), $"seed {seed}: the Int Swift returned");
            }
            AssertEqual(4, counter.Steps, "Swift incremented the inout holder once per call");
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
    }

    public void TestBareAnyInitializerArgumentIsConsumedOnce()
    {
        // The initializer consumes its Any: Swift takes over the container it is handed, so the
        // caller must neither destroy it afterwards (an over-release) nor keep its own count (a leak).
        int baseline = DirectLaneBox.LiveCount;
        RunDirect("DirectAnyEnvelope<TFailure>(object)", () =>
        {
            using (var text = new DirectAnyEnvelope<DirectTransitionFailure>("sealed"))
                AssertEqual("String:sealed", TestLibFunctions.GetDirectAnyEnvelopeLastSummary(), "the initializer read the string");
            using (var number = new DirectAnyEnvelope<DirectTransitionFailure>(64L))
                AssertEqual("Int:64", TestLibFunctions.GetDirectAnyEnvelopeLastSummary(), "the initializer read the Int");
            using (var box = new DirectLaneBox(31))
            {
                for (int i = 0; i < 8; i++)
                {
                    using var envelope = new DirectAnyEnvelope<DirectTransitionFailure>(box);
                    AssertEqual("Box:31", TestLibFunctions.GetDirectAnyEnvelopeLastSummary(), $"iter {i}: the initializer read the box");
                }
                AssertEqual(baseline + 1, DirectLaneBox.LiveCount, "the disposed envelopes released their copies of the box");
            }
        });
        ForceGC();
        AssertEqual(baseline, DirectLaneBox.LiveCount, "the box is freed once its wrapper is disposed");
    }

    public void TestBareAnyArgumentOfAMethodWithSelf()
    {
        RunDirect("DirectAnyRecord.Hydrate<", () =>
        {
            using var record = new DirectAnyRecord("primary");
            using var holder = new DirectLaneCounter(0);
            var counter = holder;
            AssertEqual("String:primary|Int:3", record.Hydrate(ref counter, 3L), "the method read self and its Any argument");
            AssertEqual("String:primary|String:backup", record.Hydrate(ref counter, "backup"), "and again with a string");
            AssertEqual(2, counter.Steps, "Swift incremented the inout holder once per call");
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        }, usesSelfRegister: true);

        // The initializer runs first and an engine may refuse it too, so either member may refuse.
        RunDirect("DirectAnyEnvelope<TFailure>", () =>
        {
            using var envelope = new DirectAnyEnvelope<DirectTransitionFailure>("first");
            AssertEqual("String:first|Bool:false", envelope.Hydrate(false), "the method read self and its Any argument");
        }, usesSelfRegister: true);
    }

    // MARK: Opaque existential arguments beyond bare Any
    //
    // Pairs with Parameters/DirectOpaqueExistentialArguments.swift. A marker-only existential has no
    // witness table, so it is the same four-word container as Any, and Swift takes it by address; an
    // Any property's new value is consumed by address. An Optional<Any> and an inout Any have no
    // direct-call carrier and are refused.

    public void TestMarkerOnlyExistentialArgumentCrossesByAddress()
    {
        RunDirect("Functions.DirectDescribeSendable<", () =>
        {
            using var holder = new DirectLaneCounter(0);
            var counter = holder;
            AssertEqual("String:sent#3", TestLibFunctions.DirectDescribeSendable(ref counter, "sent", 3), "a small string and the tag after it");
            var text = new string('s', 48);
            AssertEqual($"String:{text}#4", TestLibFunctions.DirectDescribeSendable(ref counter, text, 4), "a heap string");
            AssertEqual("Int:77#5", TestLibFunctions.DirectDescribeSendable(ref counter, 77L, 5), "a long boxes as Swift Int");
            AssertEqual(3, counter.Steps, "Swift incremented the inout holder once per call");
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
    }

    public void TestMarkerOnlyExistentialArgumentReleasesTheBoxedClass()
    {
        int baseline = DirectLaneBox.LiveCount;
        RunDirect("Functions.DirectDescribeSendable<", () =>
        {
            using var holder = new DirectLaneCounter(0);
            var counter = holder;
            using (var box = new DirectLaneBox(37))
            {
                for (int i = 0; i < 8; i++)
                    AssertEqual($"Box:37#{i}", TestLibFunctions.DirectDescribeSendable(ref counter, box, i), $"call {i}: a class instance arrives as itself");
                AssertEqual(baseline + 1, DirectLaneBox.LiveCount, "the borrowed container left no copy of the box behind");
            }
            if (!ReferenceEquals(counter, holder))
                counter.Dispose();
        });
        ForceGC();
        AssertEqual(baseline, DirectLaneBox.LiveCount, "the box is freed once its wrapper is disposed");
    }

    public void TestAnyPropertyNewValueIsConsumedOnce()
    {
        // The setter consumes its new value: Swift takes over the container, and the value it
        // replaces is Swift's to destroy, so the box count moves only with the C# wrappers.
        int baseline = DirectLaneBox.LiveCount;
        // The closed specialization constructs through the C wrapper, which every engine calls.
        RunDirect("DirectAnySlot<TFailure>.", () =>
        {
            using var slot = DirectAnySlotSwiftBindingsTestLib_DirectTransitionFailureCsmExtensions
                .FromSwiftBindingsTestLibDirectTransitionFailure(12);
            AssertEqual(12L, Convert.ToInt64(slot.Value), "the getter returns the seeded Int");
            slot.Value = "stored";
            AssertEqual("String:stored", slot.Summary, "Swift read the string the setter stored");
            using (var box = new DirectLaneBox(53))
            {
                for (int i = 0; i < 8; i++)
                {
                    slot.Value = box;
                    AssertEqual("Box:53", slot.Summary, $"iter {i}: Swift read the stored box");
                }
                AssertEqual(baseline + 1, DirectLaneBox.LiveCount, "the slot holds the box, the C# wrapper its own reference");
                slot.Value = 0L;
                AssertEqual("Int:0", slot.Summary, "replacing the box stores the Int");
            }
        }, usesSelfRegister: true);
        ForceGC();
        AssertEqual(baseline, DirectLaneBox.LiveCount, "the replaced box was released exactly once");
    }

    public void TestOptionalAndInOutAnyArgumentsAreNotBound()
    {
        var names = typeof(TestLibFunctions).GetMethods().Select(m => m.Name).ToHashSet();
        AssertTrue(!names.Contains("DirectDescribeOptionalAny"),
            "directDescribeOptionalAny must not be bound: an Optional<Any> beside a generic inout has no direct-call carrier");
        AssertTrue(!names.Contains("DirectReplaceAny"),
            "directReplaceAny must not be bound: an inout Any has no direct-call carrier");
        AssertTrue(names.Contains("DirectDescribeSendable"), "the marker-only sibling is bound, so the checks above read a real surface");
    }
}
