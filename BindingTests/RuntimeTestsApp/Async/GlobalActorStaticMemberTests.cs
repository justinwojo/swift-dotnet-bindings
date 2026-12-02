// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Async;

/// <summary>
/// Static members isolated to a global actor, called from C#. Swift requires an <c>await</c> for each
/// from another module, so the binding exposes an isolated static property as <c>Get{Name}Async</c>
/// and an isolated static method as an async method, each of which runs on the actor's executor, as
/// isolated instance members do. A static that Swift does not isolate (nonisolated, an actor's own
/// static, an unannotated static on a plain type) stays synchronous, and so does a <c>@MainActor</c>
/// static, as <c>@MainActor</c> instance members do.
///
/// The fixture's global actor runs on the main actor's executor, so a member that reports it ran on
/// the main thread proves the call hopped onto the actor. Each such call is made from a thread-pool
/// thread, where a synchronous entry point would run the member on that thread instead.
/// </summary>
public class GlobalActorStaticMemberTests : TestBase
{
    public GlobalActorStaticMemberTests(TestResults results) : base(results) { }

    public async Task TestIsolatedStaticMethodRunsOnTheActorWhenCalledOffTheMainThread()
    {
        var onActor = await WithTimeout(Task.Run(async () =>
        {
            AssertFalse(Foundation.NSThread.IsMain, "the call must start off the main thread");
            return await GlobalActorStaticRegistry.GetRunsOnActorExecutorAsync();
        }), DefaultAsyncTimeout);
        AssertTrue(onActor, "an isolated static method must run on the actor's executor, not the caller's thread");

        AssertTrue(await WithTimeout(Task.Run(() => GlobalActorStaticNamespace.GetRunsOnActorExecutorAsync()), DefaultAsyncTimeout),
            "an isolated static of a caseless enum must run on the actor's executor");
        AssertTrue(await WithTimeout(Task.Run(() => GlobalActorAttributedStatics.GetRunsOnActorExecutorAsync()), DefaultAsyncTimeout),
            "a static carrying the actor's attribute on a plain type must run on the actor's executor");
    }

    public async Task TestIsolatedStaticPropertiesReadThroughTheActor()
    {
        await WithTimeout(GlobalActorStaticRegistry.ResetAsync(), DefaultAsyncTimeout);
        AssertEqual(0, await WithTimeout(Task.Run(() => GlobalActorStaticRegistry.GetRegisteredCountAsync()), DefaultAsyncTimeout),
            "the stored static var starts at zero");
        AssertEqual("static registry", await WithTimeout(GlobalActorStaticRegistry.GetRegistryNameAsync(), DefaultAsyncTimeout),
            "the stored static let reads through the actor");

        AssertEqual(4, await WithTimeout(Task.Run(() => GlobalActorStaticRegistry.RegisterAsync(4)), DefaultAsyncTimeout),
            "the isolated static method returns the new count");
        AssertEqual(4, await WithTimeout(GlobalActorStaticRegistry.GetRegisteredCountAsync(), DefaultAsyncTimeout),
            "the read observes the isolated method's write");
        AssertEqual("static registry holds 4", await WithTimeout(GlobalActorStaticRegistry.GetSummaryAsync(), DefaultAsyncTimeout),
            "the computed static property reads through the actor");

        var ticket = await WithTimeout(GlobalActorStaticNamespace.GetTakeTicketAsync(), DefaultAsyncTimeout);
        AssertEqual(ticket, await WithTimeout(GlobalActorStaticNamespace.GetNextTicketAsync(), DefaultAsyncTimeout),
            "the namespace's stored static reads the value its isolated method wrote");

        var tally = await WithTimeout(GlobalActorAttributedStatics.GetBumpTallyAsync(), DefaultAsyncTimeout);
        AssertEqual(tally, await WithTimeout(GlobalActorAttributedStatics.GetTallyAsync(), DefaultAsyncTimeout),
            "an attributed static reads the value its isolated method wrote");
    }

    public async Task TestDeclaredAsyncIsolatedStaticMethodStillBinds()
    {
        // A static the fixture declares `async` was async before the lift; it must keep binding.
        await WithTimeout(GlobalActorStaticRegistry.ResetAsync(), DefaultAsyncTimeout);
        AssertEqual(3, await WithTimeout(Task.Run(() => GlobalActorStaticRegistry.AdvanceAsync(3)), DefaultAsyncTimeout),
            "the declared-async isolated static returns the count it reached");
        AssertEqual(3, await WithTimeout(GlobalActorStaticRegistry.GetRegisteredCountAsync(), DefaultAsyncTimeout),
            "the read observes the declared-async static's writes");
    }

    public void TestIsolatedStaticStoredVarHasNoSetter()
    {
        // Only code isolated to the actor can write an isolated static var, so no synchronous property
        // (and so no setter) is declared for it; the getter is the async method.
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        AssertNull(typeof(GlobalActorStaticRegistry).GetProperty("RegisteredCount", flags), "RegisteredCount must not be a synchronous property");
        AssertNull(typeof(GlobalActorStaticNamespace).GetProperty("NextTicket", flags), "NextTicket must not be a synchronous property");
        AssertNull(typeof(GlobalActorAttributedStatics).GetProperty("Tally", flags), "Tally must not be a synchronous property");
        AssertNull(typeof(GlobalActorStaticRegistry).GetMethod("Register", flags), "Register must not have a synchronous overload");
    }

    public async Task TestStaticsSwiftDoesNotIsolateStaySynchronous()
    {
        // Called off the main thread on purpose: none of these is isolated, so none needs a hop.
        await WithTimeout(Task.Run(() =>
        {
            AssertEqual("GlobalActorStaticRegistry", GlobalActorStaticRegistry.Kind, "a nonisolated static property stays synchronous");
            AssertEqual("GlobalActorStaticRegistry/x", GlobalActorStaticRegistry.DescribeKind("x"), "a nonisolated static method stays synchronous");
            AssertEqual(14, GlobalActorAttributedStatics.PlainDouble(7), "an unannotated static on a plain type stays synchronous");
            AssertEqual(7, GlobalActorStaticPeer.DefaultLimit, "an actor's static property is not isolated to the actor");
            AssertEqual(10, GlobalActorStaticPeer.Doubled(5), "an actor's static method is not isolated to the actor");
        }), DefaultAsyncTimeout);
    }

    public void TestMainActorStaticsBindSynchronouslyOnTheMainThread()
    {
        // Like @MainActor instance members, a @MainActor static binds synchronously for a caller on the
        // main thread. The runner calls this test on the main thread.
        var before = MainActorAttributedStatics.MainTally;
        AssertEqual(before + 1, MainActorAttributedStatics.GetBumpMainTally(), "the @MainActor static method reaches Swift");
        AssertEqual(before + 1, MainActorAttributedStatics.MainTally, "the @MainActor static property reads the write");
    }

    public void TestMainActorStaticMethodOffTheMainThreadTripsTheDebugGuard()
    {
#if DEBUG
        Exception? captured = null;
        var worker = new Thread(() =>
        {
            try { _ = MainActorAttributedStatics.GetBumpMainTally(); }
            catch (Exception ex) { captured = ex; }
        });
        worker.Start();
        worker.Join();
        AssertTrue(captured is InvalidOperationException,
            $"a @MainActor static method off the main thread should throw InvalidOperationException from the Debug guard, got {captured?.GetType().Name ?? "no exception"}");
#endif
    }

    public async Task TestAStaticKeepsItsOwnIsolationBesideAnIsolatedInstanceNamesake()
    {
        // Each member carries its own isolation, whatever its namesake of the other staticness does.
        using var namesakes = new GlobalActorStaticNamesakes();
        await WithTimeout(Task.Run(() =>
        {
            AssertEqual(9, GlobalActorStaticNamesakes.Level, "the plain static var stays a synchronous property");
            AssertEqual("instance", namesakes.GetOrigin(), "the plain instance method stays synchronous");
        }), DefaultAsyncTimeout);
        AssertEqual(3, await WithTimeout(Task.Run(() => namesakes.GetLevelAsync()), DefaultAsyncTimeout),
            "the isolated instance var reads through the actor");
        AssertTrue(await WithTimeout(Task.Run(() => GlobalActorStaticNamesakes.GetOriginAsync()), DefaultAsyncTimeout),
            "the isolated static method runs on the actor's executor");

        GlobalActorStaticNamesakes.Level = 11;
        try
        {
            AssertEqual(11, GlobalActorStaticNamesakes.Level, "the plain static var's setter reaches Swift");
        }
        finally
        {
            GlobalActorStaticNamesakes.Level = 9;
        }
    }

    public async Task TestOverloadsKeepTheirOwnIsolation()
    {
        // The Bool overloads are isolated and the Int32 ones are not: each binds by its own isolation.
        AssertTrue(await WithTimeout(Task.Run(() => GlobalActorOverloadIsolation.ProbeAsync(true)), DefaultAsyncTimeout),
            "the isolated static overload runs on the actor's executor");
        using var instance = new GlobalActorInstanceOverloads();
        AssertTrue(await WithTimeout(Task.Run(() => instance.ProbeAsync(true)), DefaultAsyncTimeout),
            "the isolated instance overload runs on the actor's executor");
        await WithTimeout(Task.Run(() =>
        {
            AssertEqual(15, GlobalActorOverloadIsolation.Probe(5), "the nonisolated static overload stays synchronous");
            AssertEqual(21, instance.Probe(7), "the plain instance overload stays synchronous");
        }), DefaultAsyncTimeout);
    }

    public async Task TestIsolatedStaticsOfAGenericClassRunOnTheActor()
    {
        AssertEqual(4, await WithTimeout(Task.Run(() => GlobalActorGenericBox<int>.GetCapacityAsync()), DefaultAsyncTimeout),
            "the isolated static property of a generic class reads on the actor's executor");
        AssertTrue(await WithTimeout(Task.Run(() => GlobalActorGenericBox<string>.GetRunsOnActorExecutorAsync()), DefaultAsyncTimeout),
            "the isolated static method of a generic class runs on the actor's executor");
        AssertEqual(42, await WithTimeout(GlobalActorGenericBox<long>.DoubledAsync(21), DefaultAsyncTimeout),
            "an argument reaches the static");
        AssertEqual("Int32", await WithTimeout(GlobalActorGenericBox<int>.GetValueTypeNameAsync(), DefaultAsyncTimeout),
            "the static sees the Int32 instantiation's generic metadata");
        AssertEqual("String", await WithTimeout(GlobalActorGenericBox<string>.GetValueTypeNameAsync(), DefaultAsyncTimeout),
            "the static sees the String instantiation's generic metadata");

        AssertEqual(5, await WithTimeout(GlobalActorGenericBox<int>.ValidatedAsync(5), DefaultAsyncTimeout),
            "the throwing static returns its value");
        SwiftException? caught = null;
        try
        {
            await WithTimeout(GlobalActorGenericBox<int>.ValidatedAsync(-1), DefaultAsyncTimeout);
        }
        catch (SwiftException ex)
        {
            caught = ex;
        }
        AssertTrue(caught is not null, "the throwing static faults its task with the Swift error");

        using var box = new GlobalActorGenericBox<int>(8);
        AssertEqual(8, await WithTimeout(box.GetValueAsync(), DefaultAsyncTimeout), "the instance member still binds beside the statics");
    }

    public async Task TestDeclaredAsyncStaticsOfAGenericClassBind()
    {
        AssertEqual(7, await WithTimeout(GenericAsyncStatics<int>.EchoAsync(7), DefaultAsyncTimeout),
            "a declared-async static of a generic class returns its value");
        AssertEqual("Double", await WithTimeout(GenericAsyncStatics<double>.GetElementTypeNameAsync(), DefaultAsyncTimeout),
            "a declared-async static sees its instantiation's generic metadata");
    }

    public async Task TestIsolatedFreeFunctionsRunOnTheActor()
    {
        AssertTrue(await WithTimeout(Task.Run(() => Functions.GetGlobalActorFreeRunsOnExecutorAsync()), DefaultAsyncTimeout),
            "an isolated free function runs on the actor's executor");
        AssertTrue(await WithTimeout(Task.Run(() => Functions.GlobalActorFreeProbeAsync(true)), DefaultAsyncTimeout),
            "the isolated free-function overload runs on the actor's executor");
        AssertEqual(12, await WithTimeout(Task.Run(() => Functions.GlobalActorFreeProbe(4)), DefaultAsyncTimeout),
            "the plain free-function overload stays synchronous");
    }

    public async Task TestIsolatedStaticsOfAnEnumWithCasesRunOnTheActor()
    {
        AssertEqual(GlobalActorCasedEnum.Second,
            await WithTimeout(Task.Run(() => GlobalActorCasedEnumExtensions.GetPreferredAsync()), DefaultAsyncTimeout),
            "the isolated static property of an enum with cases reads on the actor's executor");
        var before = await WithTimeout(GlobalActorCasedEnumExtensions.GetCallCountAsync(), DefaultAsyncTimeout);
        AssertTrue(await WithTimeout(Task.Run(() => GlobalActorCasedEnumExtensions.GetRunsOnActorExecutorAsync()), DefaultAsyncTimeout),
            "the isolated static method of an enum with cases runs on the actor's executor");
        AssertEqual(before + 1, await WithTimeout(GlobalActorCasedEnumExtensions.GetCallCountAsync(), DefaultAsyncTimeout),
            "the stored static reads the isolated method's write");
        AssertEqual(GlobalActorCasedEnum.Second, await WithTimeout(GlobalActorCasedEnumExtensions.PickAsync(2), DefaultAsyncTimeout),
            "an argument reaches the static and the enum result round-trips");
        AssertEqual(12, await WithTimeout(Task.Run(() => GlobalActorCasedEnumExtensions.Tripled(4)), DefaultAsyncTimeout),
            "a nonisolated static of the enum stays synchronous");
    }

    public void TestMainActorStaticPropertyOffTheMainThreadTripsTheDebugGuard()
    {
#if DEBUG
        // A @MainActor property's accessors carry the same Debug guard as its methods.
        Exception? captured = null;
        var worker = new Thread(() =>
        {
            try { _ = MainActorAttributedStatics.MainTally; }
            catch (Exception ex) { captured = ex; }
        });
        worker.Start();
        worker.Join();
        AssertTrue(captured is InvalidOperationException,
            $"a @MainActor static property read off the main thread should throw InvalidOperationException from the Debug guard, got {captured?.GetType().Name ?? "no exception"}");
#endif
    }

    public async Task TestNonisolatedUnsafeVariablesBindSynchronouslyOffTheMainThread()
    {
        // `nonisolated(unsafe)` opts the variable out of its type's isolation, so a background caller
        // reads and writes it directly: no async getter, and no Debug main-thread guard.
        using var counter = new GlobalActorUnsafeCounter();
        using var tally = new UnsafeTallyActor();
        await WithTimeout(Task.Run(() =>
        {
            AssertFalse(Foundation.NSThread.IsMain, "the accesses must run off the main thread");
            MainActorUnsafeCounter.Hits = 5;
            AssertEqual(5, MainActorUnsafeCounter.Hits, "a @MainActor type's nonisolated(unsafe) static reads its write");
            GlobalActorUnsafeCounter.Hits = 6;
            AssertEqual(6, GlobalActorUnsafeCounter.Hits, "a global actor type's nonisolated(unsafe) static reads its write");
            counter.Count = 7;
            AssertEqual(7, counter.Count, "a global actor type's nonisolated(unsafe) instance var reads its write");
            tally.Tally = 8;
            AssertEqual(8, tally.Tally, "an actor's nonisolated(unsafe) var reads its write");
        }), DefaultAsyncTimeout);
    }
}
