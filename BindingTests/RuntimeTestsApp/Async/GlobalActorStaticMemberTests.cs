// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using RuntimeTestsApp.Infrastructure;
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
}
