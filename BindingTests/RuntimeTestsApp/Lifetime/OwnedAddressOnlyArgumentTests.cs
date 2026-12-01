// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Lifetime;

/// <summary>
/// A consumed address-only struct argument is handed to Swift as a copy, and the caller's own
/// value comes back from the call unchanged.
///
/// <para>A callee that takes an address-only value <c>@in</c> owns the memory it is handed: it
/// destroys it, moves out of it, or mutates it in place. Each value here holds a weak reference,
/// and destroying or moving a weak reference clears its slot, so a callee handed the caller's own
/// storage leaves the caller's value reading nil (-1 here). A value the callee mutates shows the
/// same hand-over through its number. The referents are kept alive on the Swift side until the
/// test releases them, so a -1 before that point can only be a cleared slot.</para>
///
/// <para>The class initializer and setters reach Swift's own symbols and are the hand-over
/// cases. The explicit <c>consuming</c> functions, the mutating initializer and the struct
/// initializer cross through generated wrappers that borrow; they are controls for the same
/// shapes on that route.</para>
/// </summary>
public class OwnedAddressOnlyArgumentTests : TestBase
{
    public OwnedAddressOnlyArgumentTests(TestResults results) : base(results) { }

    public void TestClassInitializerLeavesCallerValuesIntact()
    {
        try
        {
            using var native = new OwnedWeakNativeValue(targetId: 11, number: 1);
            using var objc = new OwnedWeakObjCValue(targetId: 12, number: 2);
            using var holder = new OwnedWeakValueHolder(native, objc);

            AssertEqual(11, native.TargetId, "the native weak field of the caller's value survives the initializer");
            AssertEqual(12, objc.TargetId, "the Objective-C weak field of the caller's value survives the initializer");
            AssertEqual(1, native.Number, "the caller's native value keeps its number");
            AssertEqual(11, holder.StoredNativeTargetId, "the holder stored the native value");
            AssertEqual(12, holder.StoredObjCTargetId, "the holder stored the Objective-C value");

            ReleaseTargetsAndExpectClearedSlots(native, objc, holder);
        }
        finally
        {
            TestLibFunctions.ReleaseOwnedWeakTargets();
        }
    }

    public void TestClassSettersLeaveCallerValuesIntact()
    {
        try
        {
            using var seedNative = new OwnedWeakNativeValue(targetId: 21, number: 1);
            using var seedObjC = new OwnedWeakObjCValue(targetId: 22, number: 2);
            using var holder = new OwnedWeakValueHolder(seedNative, seedObjC);
            using var native = new OwnedWeakNativeValue(targetId: 23, number: 3);
            using var objc = new OwnedWeakObjCValue(targetId: 24, number: 4);

            holder.Native = native;
            holder.Objc = objc;

            AssertEqual(23, native.TargetId, "the native weak field of the assigned value survives the setter");
            AssertEqual(24, objc.TargetId, "the Objective-C weak field of the assigned value survives the setter");
            AssertEqual(23, holder.StoredNativeTargetId, "the setter stored the native value");
            AssertEqual(24, holder.StoredObjCTargetId, "the setter stored the Objective-C value");

            using (var readBack = holder.Native)
                AssertEqual(23, readBack.TargetId, "the stored native value reads back through the getter");

            using var frozen = new OwnedWeakFrozenValue(targetId: 25, number: 5);
            holder.Frozen = frozen;
            AssertEqual(25, frozen.TargetId, "the weak field of a frozen address-only value survives the setter");
            AssertEqual(5, frozen.Number, "the frozen value keeps its number");
            AssertEqual(25, holder.StoredFrozenTargetId, "the setter stored the frozen value");

            ReleaseTargetsAndExpectClearedSlots(native, objc, holder);
        }
        finally
        {
            TestLibFunctions.ReleaseOwnedWeakTargets();
        }
    }

    public void TestMutatingInitializerMutatesOnlyItsCopy()
    {
        try
        {
            using var value = new OwnedWeakNativeValue(targetId: 31, number: 5);
            using var holder = new OwnedMutatingValueHolder(value);

            AssertEqual(5, value.Number, "the initializer's mutation must not reach the caller's value");
            AssertEqual(31, value.TargetId, "the caller's weak field survives the initializer");
            AssertEqual(105, holder.StoredNumber, "the initializer mutated and stored its own copy");
            AssertEqual(31, holder.StoredTargetId, "the stored copy names the same referent");
        }
        finally
        {
            TestLibFunctions.ReleaseOwnedWeakTargets();
        }
    }

    public void TestStructInitializerLeavesCallerValueIntact()
    {
        try
        {
            using var value = new OwnedWeakObjCValue(targetId: 41, number: 1);
            using var box = new OwnedWeakValueBox(value);

            AssertEqual(41, value.TargetId, "the Objective-C weak field survives a struct initializer");
            AssertEqual(41, box.StoredTargetId, "the struct stored the value");
        }
        finally
        {
            TestLibFunctions.ReleaseOwnedWeakTargets();
        }
    }

    public void TestConsumingFunctionsLeaveCallerValuesIntact()
    {
        try
        {
            using var native = new OwnedWeakNativeValue(targetId: 51, number: 5);
            using var objc = new OwnedWeakObjCValue(targetId: 52, number: 6);
            using var frozen = new OwnedWeakFrozenValue(targetId: 53, number: 7);

            AssertEqual(51, OwnedWeakValueSink.Consume(native), "the callee sees the native referent");
            AssertEqual(51, native.TargetId, "the native weak field survives a consuming parameter");
            AssertEqual(52, OwnedWeakValueSink.ConsumeObjC(objc), "the callee sees the Objective-C referent");
            AssertEqual(52, objc.TargetId, "the Objective-C weak field survives a consuming parameter");
            AssertEqual(53, OwnedWeakValueSink.ConsumeFrozen(frozen), "the callee sees the frozen value's referent");
            AssertEqual(53, frozen.TargetId, "the frozen address-only value's weak field survives a consuming parameter");

            AssertEqual(105, OwnedWeakValueSink.ConsumeAndMutate(native), "the callee mutated its own copy");
            AssertEqual(5, native.Number, "a consuming callee's mutation must not reach the caller's value");
            AssertEqual(51, native.TargetId, "the caller's weak field survives the mutating callee");
        }
        finally
        {
            TestLibFunctions.ReleaseOwnedWeakTargets();
        }
    }

    public void TestRepeatedHandOversStayBalanced()
    {
        // Each hand-over registers a copy's weak slot; a copy freed without its destroy would leave
        // a stale weak-table entry that the referent's deallocation then writes through.
        try
        {
            using var objc = new OwnedWeakObjCValue(targetId: 61, number: 1);
            using var native = new OwnedWeakNativeValue(targetId: 62, number: 2);
            for (int i = 0; i < 64; i++)
            {
                using var holder = new OwnedWeakValueHolder(native, objc);
                holder.Objc = objc;
                holder.Native = native;
                AssertEqual(61, OwnedWeakValueSink.ConsumeObjC(objc), $"iteration {i}: the callee sees the referent");
            }
            AssertEqual(61, objc.TargetId, "the Objective-C weak field survives every hand-over");
            AssertEqual(62, native.TargetId, "the native weak field survives every hand-over");

            TestLibFunctions.ReleaseOwnedWeakTargets();
            AssertEqual(-1, objc.TargetId, "the caller's Objective-C slot clears with its referent");
            AssertEqual(-1, native.TargetId, "the caller's native slot clears with its referent");
        }
        finally
        {
            TestLibFunctions.ReleaseOwnedWeakTargets();
        }
    }

    private void ReleaseTargetsAndExpectClearedSlots(
        OwnedWeakNativeValue native, OwnedWeakObjCValue objc, OwnedWeakValueHolder holder)
    {
        TestLibFunctions.ReleaseOwnedWeakTargets();
        AssertEqual(-1, native.TargetId, "the caller's native slot clears once its referent is released");
        AssertEqual(-1, objc.TargetId, "the caller's Objective-C slot clears once its referent is released");
        AssertEqual(-1, holder.StoredNativeTargetId, "the stored native slot clears once its referent is released");
        AssertEqual(-1, holder.StoredObjCTargetId, "the stored Objective-C slot clears once its referent is released");
    }
}
