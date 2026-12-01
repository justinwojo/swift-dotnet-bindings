// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using Swift.Runtime;

namespace RuntimeTestsApp.Async;

/// <summary>
/// Tests instance, static and throwing async methods, including mutating value receivers.
/// </summary>
public class AsyncMethodTests : TestBase
{
    public AsyncMethodTests(TestResults results) : base(results) { }

    public async Task TestAsyncReturnMethod()
    {
        var worker = new AsyncWorker("Bob");
        await WithTimeout(worker.VoidMethodAsync(), DefaultAsyncTimeout);
        var number = await WithTimeout(worker.GetReturnMethodAsync(), DefaultAsyncTimeout);
        AssertEqual(42, number, "AsyncWorker.GetReturnMethodAsync returns 42");

        var greeting = await WithTimeout(worker.GetStringMethodAsync(), DefaultAsyncTimeout);
        AssertEqual("Hello from Bob", greeting, "AsyncWorker.GetStringMethodAsync uses the receiver name");
    }

    public async Task TestAsyncStaticReturn()
    {
        await WithTimeout(AsyncWorker.StaticVoidAsync(), DefaultAsyncTimeout);
        var result = await WithTimeout(AsyncWorker.GetStaticReturnAsync(), DefaultAsyncTimeout);
        AssertEqual(99, result, "AsyncWorker.GetStaticReturnAsync returns 99");
    }

    public async Task TestAsyncAdd()
    {
        var worker = new AsyncWorker("adder");
        var sum = await WithTimeout(worker.AddAsync(17, 25), DefaultAsyncTimeout);
        AssertEqual(42, sum, "AsyncWorker.AddAsync(17, 25)");

        var zero = await WithTimeout(worker.AddAsync(0, 0), DefaultAsyncTimeout);
        AssertEqual(0, zero, "AsyncWorker.AddAsync(0, 0)");
    }

    public async Task TestAsyncThrowingMethodSuccess()
    {
        var worker = new AsyncThrowingWorker("thrower");
        var result = await WithTimeout(worker.ThrowingMethodAsync(false), DefaultAsyncTimeout);
        AssertEqual(42, result, "ThrowingMethodAsync(false) returns 42");

        try
        {
            await WithTimeout(worker.ThrowingMethodAsync(true), DefaultAsyncTimeout);
            throw new AssertionException("ThrowingMethodAsync(true) should throw SwiftException");
        }
        catch (SwiftException)
        {
            // Expected: Swift threw AsyncError.requestedThrow.
        }
    }

    public async Task TestAsyncThrowingVoidSuccess()
    {
        var worker = new AsyncThrowingWorker("void-thrower");
        await WithTimeout(worker.ThrowingVoidAsync(false), DefaultAsyncTimeout);
        try
        {
            await WithTimeout(worker.ThrowingVoidAsync(true), DefaultAsyncTimeout);
            throw new AssertionException("ThrowingVoidAsync(true) should throw SwiftException");
        }
        catch (SwiftException)
        {
            // Expected: Swift threw AsyncError.requestedThrow.
        }
    }

    public async Task TestAsyncStaticThrowingSuccess()
    {
        var result = await WithTimeout(AsyncThrowingWorker.StaticThrowingAsync(false), DefaultAsyncTimeout);
        AssertEqual("success", result, "StaticThrowingAsync(false) returns 'success'");

        try
        {
            await WithTimeout(AsyncThrowingWorker.StaticThrowingAsync(true), DefaultAsyncTimeout);
            throw new AssertionException("StaticThrowingAsync(true) should throw SwiftException");
        }
        catch (SwiftException)
        {
            // Expected: Swift threw AsyncError.requestedThrow.
        }
    }

    #region AsyncMutatingCounter - Mutating async receiver

    /// Successive `mutating async` calls on the same value-type instance must
    /// observe the previous mutation. Regression test for the wrapper emitter
    /// binding `__self` as `let` on async paths — that pattern silently lost
    /// every mutation across the await boundary, breaking the AsyncIteratorProtocol
    /// shape (`mutating func next() async`).
    public async Task TestAsyncMutatingCounterAdvancesAcrossCalls()
    {
        var counter = new AsyncMutatingCounter(10);
        var first = await WithTimeout(counter.BumpAsync(), DefaultAsyncTimeout);
        AssertEqual(11, first, "First BumpAsync should return start + 1");

        var second = await WithTimeout(counter.BumpAsync(), DefaultAsyncTimeout);
        AssertEqual(12, second, "Second BumpAsync must observe the prior mutation");

        var third = await WithTimeout(counter.BumpAsync(), DefaultAsyncTimeout);
        AssertEqual(13, third, "Third BumpAsync must observe both prior mutations");
    }

    #endregion
}
