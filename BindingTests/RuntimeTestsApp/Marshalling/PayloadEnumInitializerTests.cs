// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Enums that declare their own initializers, and enum cases whose associated values have
/// defaults. An enum bound as a class binds its initializers as a struct does: a constructor per
/// initializer, a <c>TryCreate…</c> factory for a failable one, a Swift error surfacing as an
/// exception from a throwing one. An enum bound as a C# enum binds them as static factories on its
/// extension class. A case factory takes a defaulted associated value as an optional parameter,
/// or, where C# cannot spell the default, gets a shorter overload that leaves it to Swift.
/// Fixture: Enums/PayloadEnumInitializers.swift.
/// </summary>
public class PayloadEnumInitializerTests : TestBase
{
    public PayloadEnumInitializerTests(TestResults results) : base(results) { }

    // ── Resilient payload enum ──────────────────────────────────────────────────────────

    public void TestTheCaseFactoriesStillBuildEveryCase()
    {
        using var tagged = PayloadInitEvent.Tagged("door");
        AssertEqual("tagged:door", TestLibFunctions.PayloadInitEventSummary(tagged), "Tagged factory");
        using var count = PayloadInitEvent.Count(3);
        AssertEqual("count:3", TestLibFunctions.PayloadInitEventSummary(count), "Count factory");
        AssertEqual("empty", TestLibFunctions.PayloadInitEventSummary(PayloadInitEvent.Empty), "Empty constant");
    }

    public void TestInitializersBuildTheCaseSwiftChose()
    {
        using (var e = new PayloadInitEvent("door"))
            AssertEqual("tagged:door", TestLibFunctions.PayloadInitEventSummary(e), "init(rawValue:) with text");
        using (var e = new PayloadInitEvent(""))
            AssertEqual("empty", e.Summary, "init(rawValue:) with empty text");
        using (var e = new PayloadInitEvent(42))
            AssertEqual("count:42", e.Summary, "init(_:)");
        using (var e = new PayloadInitEvent("ab", 3))
            AssertEqual("tagged:ababab", e.Summary, "init(repeating:times:)");
        using (var e = new PayloadInitEvent())
            AssertEqual("empty", e.Summary, "init()");
    }

    public void TestFailableInitializerReturnsNilAsFalse()
    {
        AssertTrue(PayloadInitEvent.TryCreateWithCode(7, out var built), "a code Swift accepts");
        using (built)
            AssertEqual("count:7", built.Summary, "the case the failable initializer built");
        AssertFalse(PayloadInitEvent.TryCreateWithCode(-1, out var none), "Swift returned nil");
        AssertNull(none, "no value comes out of a nil initializer");
    }

    public void TestThrowingInitializerSurfacesTheSwiftError()
    {
        using (var e = new PayloadInitEvent("12", true))
            AssertEqual("count:12", e.Summary, "the throwing initializer's success path");
        var error = CatchTyped(() => new PayloadInitEvent("twelve", false));
        using (var payload = error.Error!)
        {
            AssertTrue(payload.TryGetNotANumber(out var text), "the thrown case");
            AssertEqual("twelve", text, "the thrown case's payload");
        }
        CatchTyped(() => new PayloadInitEvent("-3", true)).Error!.Dispose();
    }

    // ── Frozen payload enum ─────────────────────────────────────────────────────────────

    public void TestFrozenEnumInitializers()
    {
        using (var s = new FrozenInitShape())
            AssertEqual("point", TestLibFunctions.FrozenInitShapeSummary(s), "init()");
        using (var s = new FrozenInitShape(2.5))
            AssertEqual("circle:2.5", s.Summary, "init(_:)");
        using (var s = new FrozenInitShape("hi"))
            AssertEqual("label:hi", s.Summary, "init(text:)");
        AssertTrue(FrozenInitShape.TryCreate(0, out var point), "init?(sides:) accepts 0");
        using (point)
            AssertEqual("point", point.Summary, "the case the failable initializer built");
        AssertFalse(FrozenInitShape.TryCreate(3, out var none), "init?(sides:) returns nil");
        AssertNull(none, "no value comes out of a nil initializer");
        using (var s = new FrozenInitShape("1.5", true))
            AssertEqual("circle:1.5", s.Summary, "the throwing initializer's success path");
        using (var error = CatchTyped(() => new FrozenInitShape("wide", false)).Error!)
            AssertTrue(error.TryGetNotANumber(out var text) && text == "wide", "the thrown case and its payload");
    }

    // ── Raw-value enum bound as a class ─────────────────────────────────────────────────

    public void TestRawValueClassEnumInitializers()
    {
        using (var p = new RawInitPermission("user_friends"))
            AssertEqual("user_friends", TestLibFunctions.RawInitPermissionName(p), "init(_:) with a raw value");
        using (var p = new RawInitPermission("nobody"))
            AssertEqual("email", TestLibFunctions.RawInitPermissionName(p), "init(_:) falls back");
        using (var p = new RawInitPermission(1))
            AssertEqual("public_profile", TestLibFunctions.RawInitPermissionName(p), "init(index:)");
        using (var p = new RawInitPermission())
            AssertEqual("public_profile", TestLibFunctions.RawInitPermissionName(p), "init()");
        AssertTrue(RawInitPermission.TryCreateWithCode(2, out var friends), "init?(code:) accepts 2");
        using (friends)
            AssertEqual("user_friends", TestLibFunctions.RawInitPermissionName(friends), "the failable initializer's case");
        AssertFalse(RawInitPermission.TryCreateWithCode(9, out var none), "init?(code:) returns nil");
        AssertNull(none, "no value comes out of a nil initializer");
    }

    // ── Raw-value enum bound as a C# enum ───────────────────────────────────────────────

    public void TestCSharpEnumInitializerFactories()
    {
        AssertEqual(RawInitLevel.Medium, RawInitLevelExtensions.Create(), "init()");
        AssertEqual(RawInitLevel.High, RawInitLevelExtensions.Create("high"), "init(_:)");
        AssertEqual(RawInitLevel.Low, RawInitLevelExtensions.Create("other"), "init(_:) falls back");
        AssertEqual(RawInitLevel.Medium, RawInitLevelExtensions.CreateWithIndex(1), "init(index:)");
        AssertEqual(RawInitLevel.High, RawInitLevelExtensions.CreateWithScore(80), "init(score:)");
        AssertEqual(RawInitLevel.Low, RawInitLevelExtensions.CreateWithScore(10), "init(score:) low");
        AssertEqual(RawInitLevel.High, RawInitLevelExtensions.Create(RawInitLevel.Medium, true), "init(raising:enabled:)");
        AssertEqual(RawInitLevel.Medium, RawInitLevelExtensions.Create(RawInitLevel.Medium, false), "the enum argument reached Swift as itself");
        AssertEqual(30L, RawInitLevelExtensions.Create(RawInitLevel.High, false).ToRawValue(), "the factory's case has Swift's raw value");
    }

    public void TestCSharpEnumFailableFactoryReturnsNilAsFalse()
    {
        AssertTrue(RawInitLevelExtensions.TryCreate(2, out var high), "init?(code:) accepts 2");
        AssertEqual(RawInitLevel.High, high, "the failable initializer's case");
        AssertFalse(RawInitLevelExtensions.TryCreate(5, out _), "init?(code:) returns nil");
    }

    // ── Case associated-value defaults ──────────────────────────────────────────────────

    public void TestCaseFactoriesApplyLiteralDefaults()
    {
        using (var e = DefaultedPayloadEvent.Setup())
            AssertEqual("setup:usd:100", TestLibFunctions.DefaultedPayloadEventSummary(e), "both defaults");
        using (var e = DefaultedPayloadEvent.Setup("eur"))
            AssertEqual("setup:eur:100", e.Summary, "the trailing default");
        using (var e = DefaultedPayloadEvent.Setup("gbp", 5))
            AssertEqual("setup:gbp:5", e.Summary, "no default");
    }

    public void TestShorterCaseFactoriesLeaveDefaultsToSwift()
    {
        using (var e = DefaultedPayloadEvent.Origin())
            AssertEqual("origin:0.0", e.Summary, "a member default (.zero)");
        using (var e = DefaultedPayloadEvent.Origin(1.5))
            AssertEqual("origin:1.5", e.Summary, "the full factory");
        using (var e = DefaultedPayloadEvent.Stamped("l"))
            AssertEqual("stamped:l:42", e.Summary, "a static-property default");
        using (var e = DefaultedPayloadEvent.Stamped("l", 3))
            AssertEqual("stamped:l:3", e.Summary, "the full factory");
        using (var e = DefaultedPayloadEvent.Seeded())
            AssertEqual("seeded:7", e.Summary, "a function-call default");
        using (var e = DefaultedPayloadEvent.Callback("n"))
            AssertEqual("callback:n:10", e.Summary, "a closure default, where the full factory cannot be bound");
    }

    private SwiftException<PayloadInitEventError> CatchTyped(Func<IDisposable> construct)
    {
        try
        {
            construct().Dispose();
        }
        catch (SwiftException<PayloadInitEventError> ex)
        {
            AssertNotNull(ex.Error, "the typed error's payload");
            return ex;
        }
        throw new InvalidOperationException("the initializer returned instead of throwing");
    }
}
