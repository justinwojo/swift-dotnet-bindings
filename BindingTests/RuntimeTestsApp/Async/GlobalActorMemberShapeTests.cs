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
/// Isolation on the member shapes beyond plain methods and properties: subscripts, overloads told
/// apart only by <c>inout</c> or by a type's qualification, statics of generic structs, async instance
/// members of an enum with cases, async members named by a keyword, and an async getter whose method
/// name a sibling property already takes. An isolated member binds as an async member that runs on
/// the actor; a member Swift does not isolate stays synchronous.
///
/// The fixture's global actor runs on the main actor's executor, so a member that reports it ran on
/// the main thread proves the call hopped onto the actor; each such call starts on a thread-pool
/// thread.
/// </summary>
public class GlobalActorMemberShapeTests : TestBase
{
    public GlobalActorMemberShapeTests(TestResults results) : base(results) { }

    public async Task TestNonisolatedSubscriptBindsAndTheIsolatedOneIsWithheld()
    {
        using var box = new GlobalActorSubscriptBox();
        var read = await WithTimeout(Task.Run(() =>
        {
            AssertFalse(Foundation.NSThread.IsMain, "the read must start off the main thread");
            return box["x"];
        }), DefaultAsyncTimeout);
        AssertEqual("label:x", read, "a nonisolated subscript of an isolated type reads synchronously");

        // Reading the isolated subscript takes an await, which an indexer cannot express.
        AssertNull(typeof(GlobalActorSubscriptBox).GetProperty("Item", new[] { typeof(int) }),
            "the isolated Int32 subscript must not bind as a synchronous indexer");
    }

    public void TestMainActorSubscriptReadsOnTheMainThread()
    {
        // The runner calls this test on the main thread.
        using var box = new MainActorSubscriptBox();
        AssertEqual(12, box[4], "the @MainActor subscript reads on the main thread");
    }

    public void TestMainActorSubscriptOffTheMainThreadTripsTheDebugGuard()
    {
#if DEBUG
        using var box = new MainActorSubscriptBox();
        Exception? captured = null;
        var worker = new Thread(() =>
        {
            try { _ = box[4]; }
            catch (Exception ex) { captured = ex; }
        });
        worker.Start();
        worker.Join();
        AssertTrue(captured is InvalidOperationException,
            $"a @MainActor subscript read off the main thread should throw InvalidOperationException from the Debug guard, got {captured?.GetType().Name ?? "no exception"}");
#endif
    }

    public async Task TestOverloadsDifferingOnlyByInoutKeepTheirOwnIsolation()
    {
        using var overloads = new GlobalActorInoutOverloads();
        AssertTrue(await WithTimeout(Task.Run(() => overloads.ScaleAsync(1)), DefaultAsyncTimeout),
            "the isolated overload runs on the actor's executor");
        var tripled = await WithTimeout(Task.Run(() =>
        {
            int value = 5;
            overloads.Scale(ref value);
            return value;
        }), DefaultAsyncTimeout);
        AssertEqual(15, tripled, "the nonisolated inout overload stays synchronous and writes back");

        AssertTrue(await WithTimeout(Task.Run(() => Functions.GlobalActorFreeScaleAsync(1)), DefaultAsyncTimeout),
            "the isolated free-function overload runs on the actor's executor");
        var freeTripled = await WithTimeout(Task.Run(() =>
        {
            int value = 7;
            Functions.GlobalActorFreeScale(ref value);
            return value;
        }), DefaultAsyncTimeout);
        AssertEqual(21, freeTripled, "the nonisolated inout free function stays synchronous and writes back");
    }

    public async Task TestOverloadsDifferingOnlyByQualificationKeepTheirOwnIsolation()
    {
        using var overloads = new GlobalActorQualifiedOverloads();
        AssertTrue(await WithTimeout(Task.Run(() => overloads.PickAsync(IsolationShapeOuter.Kind.High)), DefaultAsyncTimeout),
            "the overload taking the isolated type's Kind runs on the actor's executor");
        AssertEqual(20, await WithTimeout(Task.Run(() => overloads.Pick(IsolationShapeOther.Kind.High)), DefaultAsyncTimeout),
            "the overload taking the other type's Kind stays synchronous");
    }

    public async Task TestStaticsOfAGenericStructBindAsAsync()
    {
        AssertEqual(8, await WithTimeout(Task.Run(() => GlobalActorGenericValue<int>.GetCapacityAsync()), DefaultAsyncTimeout),
            "the isolated static property of a generic struct reads on the actor's executor");
        AssertEqual(42, await WithTimeout(Task.Run(() => GlobalActorGenericValue<string>.DoubledAsync(21)), DefaultAsyncTimeout),
            "the isolated static method of a generic struct runs on the actor's executor");
        AssertEqual(9, await WithTimeout(GenericAsyncValueStatics<long>.EchoAsync(9), DefaultAsyncTimeout),
            "a declared-async static of a generic struct returns its value");
    }

    public async Task TestAsyncInstanceMembersOfAnEnumWithCasesBind()
    {
        AssertEqual(12, await WithTimeout(Task.Run(() => AsyncCasedTier.Gold.ScaledAsync(4)), DefaultAsyncTimeout),
            "the receiver's case reaches the async method");
        AssertEqual(4, await WithTimeout(AsyncCasedTier.Bronze.ScaledAsync(4), DefaultAsyncTimeout),
            "each case is its own receiver");
        AssertTrue(await WithTimeout(Task.Run(() => AsyncCasedTier.Bronze.RunsOnActorExecutorAsync()), DefaultAsyncTimeout),
            "an isolated instance method of the enum runs on the actor's executor");
        AssertEqual("gold", await WithTimeout(AsyncCasedTier.Gold.GetLabelAsync(), DefaultAsyncTimeout),
            "the async getter reads the receiver's case");
        AssertEqual("bronze", await WithTimeout(AsyncCasedTier.Bronze.GetLabelAsync(), DefaultAsyncTimeout),
            "the async getter reads the other case");

        AssertEqual(3, await WithTimeout(AsyncCasedTier.Gold.ValidatedLevelAsync(), DefaultAsyncTimeout),
            "the throwing member returns its value");
        Exception? caught = null;
        try
        {
            await WithTimeout(AsyncCasedTier.Bronze.ValidatedLevelAsync(), DefaultAsyncTimeout);
        }
        catch (Exception ex)
        {
            caught = ex;
        }
        AssertTrue(caught is not null && caught is not TimeoutException,
            $"the throwing member faults its task with the Swift error, got {caught?.GetType().Name ?? "no exception"}");
    }

    public async Task TestAsyncInstanceMemberOfAnEnumHonoursCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var task = AsyncCasedTier.Gold.ScaledAsync(2, cts.Token);
        AssertTrue(task.IsCanceled, "an already-cancelled token cancels the task before the call starts");
        await Task.CompletedTask;
    }

    public async Task TestAsyncMembersNamedByAKeywordReachTheirSwiftMember()
    {
        using var members = new AsyncKeywordMembers();
        AssertEqual(6, await WithTimeout(members._checkedAsync(5), DefaultAsyncTimeout),
            "the member named `checked` is called by its Swift name");
        AssertTrue(await WithTimeout(members._isAsync(1), DefaultAsyncTimeout),
            "the member named `is` is called by its Swift name");
    }

    public async Task TestAnAsyncGetterYieldsItsNameToASiblingProperty()
    {
        using var collision = new AsyncGetterNameCollision();
        AssertEqual(3, await WithTimeout(collision.GetCountMethodAsync(), DefaultAsyncTimeout),
            "the async getter binds under the method's collision name");
        AssertEqual(4, collision.GetCountAsync, "the sibling property keeps its own name");

        AssertEqual(3, await WithTimeout(Task.Run(() => GlobalActorCollidingCasedEnumExtensions.GetCountMethodAsync()), DefaultAsyncTimeout),
            "the isolated static getter of an enum with cases binds under the collision name");
        AssertEqual(4, GlobalActorCollidingCasedEnumExtensions.GetCountAsync,
            "the nonisolated static property keeps its own name");
    }
}
