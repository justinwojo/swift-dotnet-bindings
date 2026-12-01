// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// An unconstrained generic <c>T?</c> instantiated with a C# value type. The C# signature of such a
/// member says <c>TValue?</c>, which for an unconstrained <c>TValue</c> is just <c>TValue</c>: Swift's
/// <c>nil</c> arrives as <c>default(TValue)</c> and can't be told apart from a real zero, <c>false</c>
/// or an all-zero struct. The existing members keep that shape (binary compatibility); the nil-capable
/// companions (<c>Try…(out TValue)</c> for methods and property getters, <c>Set…(SwiftOptional&lt;TValue&gt;)</c>
/// for setters, <c>Try…Async</c> returning <c>(bool HasValue, TValue Value)</c> for async members) carry
/// the nil. Each test proves the loss on the existing member and the round-trip on the companion, for
/// <c>Int?</c>, <c>Bool?</c> and a frozen struct.
/// <para>
/// The property companions call the property's own accessors, a direct Swift transition with the
/// receiver in the self register. They work wherever the existing property does and refuse, before
/// Swift runs, wherever the existing property refuses.
/// </para>
/// </summary>
public class UnconstrainedOptionalGenericsTests : TestBase
{
    public UnconstrainedOptionalGenericsTests(TestResults results) : base(results) { }

    private const SwiftTransitionFacts PropertyShapes = SwiftTransitionFacts.SelfRegister | SwiftTransitionFacts.LoweredSignature;

    /// <summary>
    /// Runs <paramref name="call"/>, which reaches the <c>current</c> property's accessors: it must
    /// work wherever a bridge carries them or the engine runs their transition, and refuse naming the
    /// member everywhere else.
    /// </summary>
    private void RunPropertyAccess(Action call)
    {
        if (ImportRoutes.BridgesRouted || SwiftTransitionGuard.IsSupported(PropertyShapes))
        {
            call();
            return;
        }
        SwiftTransitionUnsupportedException? refusal = null;
        try
        {
            call();
        }
        catch (SwiftTransitionUnsupportedException ex)
        {
            refusal = ex;
        }
        AssertNotNull(refusal, "the current property's accessors must refuse on an engine that mishandles their transition");
        AssertTrue(refusal!.Member.Contains("Current", StringComparison.Ordinal), $"refusal names the member: {refusal.Member}");
    }

    #region Int? (long)

    public void TestInt_MethodCompanion_DistinguishesNilFromZero()
    {
        using var slot = new NilCapableSlot<long>(0);

        AssertTrue(slot.TryPeek(false, out var zero), "a stored 0 is a value");
        AssertEqual(0L, zero, "the stored 0 round-trips");
        AssertFalse(slot.TryPeek(true, out var forced), "forced nil reports no value");
        AssertEqual(0L, forced, "the out value is default on nil");

        // The existing member is lossy by design: both answers read 0.
        AssertEqual(0L, slot.Peek(false), "existing member, value 0");
        AssertEqual(0L, slot.Peek(true), "existing member, nil reads as default");

        AssertTrue(slot.TryGetPeek(out var peeked), "parameterless companion: value");
        AssertEqual(0L, peeked, "parameterless companion round-trips 0");
        slot.Clear();
        AssertFalse(slot.TryGetPeek(out _), "parameterless companion: nil after Clear()");
        AssertTrue(slot.IsEmpty, "Swift agrees the slot is empty");
    }

    public void TestInt_PropertyCompanions_RoundTripNil()
    {
        using var slot = new NilCapableSlot<long>(42);
        RunPropertyAccess(() =>
        {
            AssertTrue(slot.TryGetCurrent(out var current), "TryGetCurrent: value");
            AssertEqual(42L, current, "TryGetCurrent reads the stored value");

            using (var none = global::Swift.SwiftOptional<long>.NewNone())
                slot.SetCurrent(none);
            AssertTrue(slot.IsEmpty, "SetCurrent(None) stores nil on the Swift side");
            AssertFalse(slot.TryGetCurrent(out _), "TryGetCurrent: nil");
            AssertEqual(0L, slot.Current, "the existing getter reads nil as default");

            using (var some = global::Swift.SwiftOptional<long>.NewSome(0))
                slot.SetCurrent(some);
            AssertFalse(slot.IsEmpty, "SetCurrent(Some(0)) stores a value, not nil");
            AssertTrue(slot.TryGetCurrent(out var zero), "TryGetCurrent: Some(0)");
            AssertEqual(0L, zero, "Some(0) round-trips");

            // The existing setter still works and still writes a value.
            slot.Current = 7;
            AssertTrue(slot.TryGetCurrent(out var seven) && seven == 7, "existing setter writes Some(7)");
        });
    }

    public async Task TestInt_AsyncCompanion_RoundTripsNil()
    {
        using var slot = new NilCapableSlot<long>(0);
        var (hasValue, value) = await WithTimeout(slot.TryGetPeekAsync(), DefaultAsyncTimeout);
        AssertTrue(hasValue, "async companion: a stored 0 is a value");
        AssertEqual(0L, value, "async companion: 0 round-trips");

        slot.Clear();
        (hasValue, _) = await WithTimeout(slot.TryGetPeekAsync(), DefaultAsyncTimeout);
        AssertFalse(hasValue, "async companion: nil");
        AssertEqual(0L, await WithTimeout(slot.GetPeekAsync(), DefaultAsyncTimeout),
            "the existing async member reads nil as default");
    }

    #endregion

    #region Bool?

    public void TestBool_CompanionsDistinguishNilFromFalse()
    {
        using var slot = new NilCapableSlot<bool>(false);
        AssertTrue(slot.TryPeek(false, out var stored), "a stored false is a value");
        AssertFalse(stored, "false round-trips");
        AssertFalse(slot.TryPeek(true, out _), "forced nil reports no value");
        AssertFalse(slot.Peek(true), "existing member reads nil as false");

        RunPropertyAccess(() =>
        {
            using (var none = global::Swift.SwiftOptional<bool>.NewNone())
                slot.SetCurrent(none);
            AssertFalse(slot.TryGetCurrent(out _), "TryGetCurrent: nil");
            AssertTrue(slot.IsEmpty, "Swift agrees the slot is empty");
        });

        slot.Put(true);
        AssertTrue(slot.TryPeek(false, out var t) && t, "TryPeek after Put(true)");
        RunPropertyAccess(() => AssertTrue(slot.TryGetCurrent(out var c) && c, "TryGetCurrent after Put(true)"));
    }

    #endregion

    #region Frozen struct

    public void TestStruct_CompanionsDistinguishNilFromZeroStruct()
    {
        var origin = new NilCapablePoint(0, 0);
        using var slot = new NilCapableSlot<NilCapablePoint>(origin);

        AssertTrue(slot.TryPeek(false, out var stored), "the origin is a value");
        AssertEqual(origin, stored, "the origin round-trips");
        AssertFalse(slot.TryPeek(true, out _), "forced nil reports no value");
        AssertEqual(origin, slot.Peek(true), "existing member reads nil as the all-zero struct");

        slot.Put(new NilCapablePoint(3, -4));
        AssertTrue(slot.TryPeek(false, out var put), "TryPeek after Put: value");
        AssertEqual(new NilCapablePoint(3, -4), put, "the struct Put stored round-trips");
        RunPropertyAccess(() =>
        {
            AssertTrue(slot.TryGetCurrent(out var moved), "TryGetCurrent: value");
            AssertEqual(3, moved.X, "struct X round-trips");
            AssertEqual(-4, moved.Y, "struct Y round-trips");

            using (var none = global::Swift.SwiftOptional<NilCapablePoint>.NewNone())
                slot.SetCurrent(none);
            AssertTrue(slot.IsEmpty, "SetCurrent(None) stores nil");
            AssertFalse(slot.TryGetCurrent(out _), "TryGetCurrent: nil");
        });
    }

    public async Task TestStruct_AsyncCompanion()
    {
        using var slot = new NilCapableSlot<NilCapablePoint>(new NilCapablePoint(5, 6));
        var (hasValue, value) = await WithTimeout(slot.TryGetPeekAsync(), DefaultAsyncTimeout);
        AssertTrue(hasValue, "async companion: value");
        AssertEqual(new NilCapablePoint(5, 6), value, "async struct round-trips");
        slot.Clear();
        (hasValue, _) = await WithTimeout(slot.TryGetPeekAsync(), DefaultAsyncTimeout);
        AssertFalse(hasValue, "async companion: nil");
    }

    public void TestGenericStruct_MethodCompanion()
    {
        // A generic STRUCT parent: its `current` getter goes through a decomposed @_cdecl wrapper
        // that has no nil-capable carrier, so the nil-capable read is the method companion.
        using var cell = new NilCapableCell<long>(0, "zero");
        AssertEqual("zero", cell.Label, "the struct's other members still work");
        AssertTrue(cell.TryPeek(false, out var zero), "a stored 0 is a value");
        AssertEqual(0L, zero, "0 round-trips");
        AssertFalse(cell.TryPeek(true, out _), "forced nil reports no value");
        AssertFalse(cell.IsEmpty, "Swift agrees the cell holds a value");
    }

    #endregion

    #region Reference type (lossless already)

    public void TestString_ExistingMemberAlreadyCarriesNil()
    {
        using var slot = new NilCapableSlot<string>("");
        AssertEqual("", slot.Peek(false), "an empty string is a value");
        AssertNull(slot.Peek(true), "a reference-type instantiation reads nil as null");
        AssertTrue(slot.TryPeek(false, out var empty) && empty == "", "the companion agrees: value");
        AssertFalse(slot.TryPeek(true, out _), "the companion agrees: nil");
    }

    #endregion
}
