// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.ErrorHandling;

/// <summary>
/// A synchronous <c>throws(E)</c> member whose error embeds a tracked reference. The typed
/// payload is copied out of the Swift error box, and the box is released before the exception
/// reaches the caller, so the payload must own its reference: while the caller holds it the
/// reference stays live and its value reads back, and once the caller drops it every reference is
/// released exactly once. One test per ownership arm: a class error (a retained object pointer), a
/// complex enum (a carrier buffer the wrapper adopts) and a frozen struct with a reference field (a
/// carrier buffer the wrapper copies from).
/// </summary>
public class TypedThrowsPayloadOwnershipTests : TestBase
{
    public TypedThrowsPayloadOwnershipTests(TestResults results) : base(results) { }

    public void TestClassErrorPayloadOwnsItsReference()
        => AssertPayloadOwnership(TestLibFunctions.TypedThrowTrackedClassError, (TypedThrowsTrackedClassError e) => e.Code);

    public void TestEnumErrorPayloadOwnsItsReference()
        => AssertPayloadOwnership(TestLibFunctions.TypedThrowTrackedEnumError, (TypedThrowsTrackedEnumError e) => e.Code);

    public void TestFrozenStructErrorPayloadOwnsItsReference()
        => AssertPayloadOwnership(TestLibFunctions.TypedThrowTrackedFrozenError, (TypedThrowsTrackedFrozenError e) => e.Code);

    public void TestPlatformErrorArrivesAsItsPlatformObject()
    {
        var thrower = new PlatformTypedErrorThrower();
        for (int i = 1; i <= 25; i++)
        {
            var error = Caught<Foundation.NSError>(() => thrower.Fail(i)).Error!;
            AssertEqual(PlatformTypedErrorThrower.Domain, error.Domain, "the error's domain");
            AssertEqual((nint)i, error.Code, "the error's code");
        }
        ForceGC();
    }

    public async Task TestPlatformErrorArrivesAsItsPlatformObjectAsync()
    {
        var thrower = new PlatformTypedErrorThrower();
        for (int i = 1; i <= 25; i++)
        {
            Foundation.NSError? error = null;
            try
            {
                await WithTimeout(thrower.FailLaterAsync(i), DefaultAsyncTimeout);
            }
            catch (SwiftException<Foundation.NSError> ex)
            {
                error = ex.Error;
            }
            AssertNotNull(error, "the async call throws the typed error with its payload");
            AssertEqual(PlatformTypedErrorThrower.Domain, error!.Domain, "the error's domain");
            AssertEqual((nint)i, error.Code, "the error's code");
        }
        ForceGC();
    }

    private void AssertPayloadOwnership<TError>(Func<int, int> throwing, Func<TError, int> codeOf)
        where TError : class, IDisposable
    {
        // Held: the box is gone, so the payload's own reference is the only one left.
        LifetimeTracker.Reset();
        RunOnFinishedThread(() =>
        {
            using var payload = Caught<TError>(() => throwing(41)).Error!;
            ForceGC();
            LifetimeTracker.AssertLiveCount(1, $"a held {typeof(TError).Name} keeps its reference");
            AssertEqual(41, codeOf(payload), "the payload reads back");
        });
        LifetimeTracker.AssertNoLeaks($"a dropped {typeof(TError).Name} releases its reference");

        // Churn: every throw's reference is released exactly once.
        LifetimeTracker.RunWithLeakCheck(() =>
        {
            for (int i = 0; i < 25; i++)
            {
                using var payload = Caught<TError>(() => throwing(i)).Error!;
                AssertEqual(i, codeOf(payload), "each payload carries its thrown value");
            }
        }, $"sync typed throw of {typeof(TError).Name}");
        var stats = LifetimeTracker.GetStats();
        AssertEqual(25, stats.allocations, "every throw allocated a tracked reference");
        AssertEqual(25, stats.deallocations, "every tracked reference was released exactly once");
    }

    // The typed exception a call throws, with its payload present.
    private static SwiftException<TError> Caught<TError>(Func<int> call)
    {
        try
        {
            var value = call();
            throw new AssertionException($"expected SwiftException<{typeof(TError).Name}>, got {value}");
        }
        catch (SwiftException<TError> ex) when (ex.Error is not null)
        {
            return ex;
        }
    }
}
