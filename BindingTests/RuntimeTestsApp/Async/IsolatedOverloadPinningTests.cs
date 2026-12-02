// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Threading.Tasks;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Async;

/// <summary>
/// A synchronous member isolated to an actor binds as an async member: its wrapper awaits it from an
/// async body, where Swift prefers a declared-<c>async</c> overload. Each fixture pairs a synchronous
/// <c>bump(_:)</c> returning <c>value + 1</c> with an async <c>bump(_:extra:)</c> whose defaulted
/// <c>extra</c> (100) would let it accept the same call, so the result says which body ran: the
/// one-argument C# member must run the synchronous Swift member, and the two-argument one the async
/// member. Fixture: Async/IsolatedOverloadPinning.swift.
/// </summary>
public class IsolatedOverloadPinningTests : TestBase
{
    public IsolatedOverloadPinningTests(TestResults results) : base(results) { }

    public async Task TestActorMemberRunsTheSynchronousOverload()
    {
        using var actor = new IsolatedPinActor();
        AssertEqual(6, await WithTimeout(actor.BumpAsync(5), DefaultAsyncTimeout),
            "the synchronous actor method runs, not its async sibling");
        AssertEqual(12, await WithTimeout(actor.BumpAsync(5, 7), DefaultAsyncTimeout),
            "the async sibling still binds under its own signature");
        AssertEqual(6, await WithTimeout(actor.BumpThrowingAsync(5), DefaultAsyncTimeout),
            "the synchronous throwing actor method runs, not its async sibling");
        AssertEqual(12, await WithTimeout(actor.BumpThrowingAsync(5, 7), DefaultAsyncTimeout),
            "the async throwing sibling still binds under its own signature");
    }

    public async Task TestGlobalActorInstanceAndStaticMembersRunTheSynchronousOverload()
    {
        using var box = new IsolatedPinGlobalActorBox();
        AssertEqual(6, await WithTimeout(Task.Run(() => box.BumpAsync(5)), DefaultAsyncTimeout),
            "the isolated instance method runs, not its async sibling");
        AssertEqual(12, await WithTimeout(box.BumpAsync(5, 7), DefaultAsyncTimeout),
            "the async instance sibling still binds");
        AssertEqual(6, await WithTimeout(Task.Run(() => IsolatedPinGlobalActorBox.BumpStaticAsync(5)), DefaultAsyncTimeout),
            "the isolated static method runs, not its async sibling");
        AssertEqual(12, await WithTimeout(IsolatedPinGlobalActorBox.BumpStaticAsync(5, 7), DefaultAsyncTimeout),
            "the async static sibling still binds");
        AssertEqual(6, await WithTimeout(Task.Run(() => Functions.IsolatedPinFreeBumpAsync(5)), DefaultAsyncTimeout),
            "the isolated free function runs, not its async sibling");
        AssertEqual(12, await WithTimeout(Functions.IsolatedPinFreeBumpAsync(5, 7), DefaultAsyncTimeout),
            "the async free-function sibling still binds");
    }

    public async Task TestGenericParentMembersRunTheSynchronousOverload()
    {
        AssertEqual(6, await WithTimeout(Task.Run(() => IsolatedPinGenericValue<int>.BumpAsync(5)), DefaultAsyncTimeout),
            "the isolated static of a generic struct runs, not its async sibling");
        AssertEqual(12, await WithTimeout(IsolatedPinGenericValue<string>.BumpAsync(5, 7), DefaultAsyncTimeout),
            "the async static sibling of a generic struct still binds");

        using var box = new IsolatedPinGenericBox<long>();
        AssertEqual(6, await WithTimeout(Task.Run(() => box.BumpAsync(5)), DefaultAsyncTimeout),
            "the isolated instance method of a generic class runs, not its async sibling");
        AssertEqual(12, await WithTimeout(box.BumpAsync(5, 7), DefaultAsyncTimeout),
            "the async instance sibling of a generic class still binds");
    }

    public async Task TestEnumMemberRunsTheSynchronousOverload()
    {
        AssertEqual(6, await WithTimeout(Task.Run(() => IsolatedPinTier.High.BumpAsync(5)), DefaultAsyncTimeout),
            "the isolated method of an enum with cases runs, not its async sibling");
        AssertEqual(12, await WithTimeout(IsolatedPinTier.Low.BumpAsync(5, 7), DefaultAsyncTimeout),
            "the async sibling of the enum still binds");
    }

    public async Task TestIsolatedInitializerRunsTheSynchronousOverload()
    {
        using var created = await WithTimeout(Task.Run(() => IsolatedPinCreated.CreateAsync(5)), DefaultAsyncTimeout);
        AssertEqual(6, await WithTimeout(created.GetOriginAsync(), DefaultAsyncTimeout),
            "the synchronous isolated initializer runs, not its async sibling");
        using var createdAsync = await WithTimeout(IsolatedPinCreated.CreateAsync(5, 7), DefaultAsyncTimeout);
        AssertEqual(12, await WithTimeout(createdAsync.GetOriginAsync(), DefaultAsyncTimeout),
            "the async initializer still binds");
    }

    /// <summary>
    /// A synchronous isolated member and an async one under the same full name cannot be told apart
    /// by any call the wrapper can write from an async body: the synchronous one is withheld, and the
    /// C# member is the async one.
    /// </summary>
    public async Task TestSameNameAsyncTwinBindsTheAsyncMember()
    {
        using var actor = new IsolatedPinTwinActor();
        AssertEqual(105, await WithTimeout(actor.TwinAsync(5), DefaultAsyncTimeout),
            "the C# member is the async twin");
    }
}
