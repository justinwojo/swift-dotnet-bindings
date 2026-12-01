// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Async;

/// <summary>
/// Async members of a generic Swift class. An <c>[UnmanagedCallersOnly]</c> completion callback can't be
/// generic or live in a generic class, so these used to be skipped (GenericTypeCallback). The generic-parent
/// async bridge hosts the callbacks in the type's non-generic helper, keyed by the call's context, and the
/// generic member captures its instantiation in a <see cref="SwiftAsyncSlotCompletion{TResult}"/>. Every
/// member is awaited on two instantiations (<c>Int</c> and <c>String</c>) so a callback that read the
/// result with the wrong metadata would show up as a wrong value or a crash.
/// </summary>
public class AsyncGenericParentMemberTests : TestBase
{
    public AsyncGenericParentMemberTests(TestResults results) : base(results) { }

    public async Task TestAsyncMethod_TwoInstantiations()
    {
        using var ints = new AsyncGenericSource<long>(17);
        using var strings = new AsyncGenericSource<string>("seventeen");

        AssertEqual(17L, await WithTimeout(ints.LoadAsync(), DefaultAsyncTimeout), "Int instantiation");
        AssertEqual("seventeen", await WithTimeout(strings.LoadAsync(), DefaultAsyncTimeout), "String instantiation");
        AssertEqual(1, await WithTimeout(ints.ReadCountAsync(), DefaultAsyncTimeout), "the Int receiver counted its load");
        AssertEqual(1, await WithTimeout(strings.ReadCountAsync(), DefaultAsyncTimeout), "the String receiver counted its load");

        // Interleave the two instantiations' calls so their completions race through the same helper.
        // One call per receiver: the class counts its reads without synchronization.
        using var moreInts = new AsyncGenericSource<long>(17);
        var a = ints.LoadAsync();
        var b = strings.LoadAsync();
        var c = moreInts.LoadAsync();
        await WithTimeout(Task.WhenAll(a, b, c), DefaultAsyncTimeout);
        AssertEqual(17L, a.Result, "interleaved Int call");
        AssertEqual("seventeen", b.Result, "interleaved String call");
        AssertEqual(17L, c.Result, "second interleaved Int call");
    }

    public async Task TestAsyncMethod_DataResultOutlivesItsSource()
    {
        // Data is a bitwise view of its Swift value; a view of the completion slot would point at
        // storage that dies with the source.
        global::Swift.Foundation.Data data;
        using (var source = Functions.MakeAsyncDataSource(64))
            data = await WithTimeout(source.LoadAsync(), DefaultAsyncTimeout);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        using (var churn = Functions.MakeAsyncDataSource(64))
            await WithTimeout(churn.LoadAsync(), DefaultAsyncTimeout);

        var bytes = data.ToByteArray();
        AssertEqual(64, bytes.Length, "the Data result keeps its length");
        AssertTrue(bytes.All(b => b == 0xAB), "the Data result keeps its bytes");
    }

    public async Task TestAsyncProperty_TwoInstantiations()
    {
        using var ints = new AsyncGenericSource<long>(-5);
        using var strings = new AsyncGenericSource<string>("five");
        AssertEqual(-5L, await WithTimeout(ints.GetCurrentAsync(), DefaultAsyncTimeout), "async property, Int");
        AssertEqual("five", await WithTimeout(strings.GetCurrentAsync(), DefaultAsyncTimeout), "async property, String");
    }

    public async Task TestAsyncProperty_BoundGenericResult()
    {
        // `response` used to be misreported as an AnyType fallback; its type is the generic struct
        // AsyncGenericSourceResponse<Value>, read back with the instantiation's metadata.
        using var ints = new AsyncGenericSource<long>(9);
        using var first = await WithTimeout(ints.GetResponseAsync(), DefaultAsyncTimeout);
        using var second = await WithTimeout(ints.GetResponseAsync(), DefaultAsyncTimeout);
        AssertEqual(9L, first.Value, "response value, Int");
        AssertEqual(1, first.Attempt, "first response attempt");
        AssertEqual(2, second.Attempt, "second response attempt");

        using var strings = new AsyncGenericSource<string>("nine");
        using var response = await WithTimeout(strings.GetResponseAsync(), DefaultAsyncTimeout);
        AssertEqual("nine", response.Value, "response value, String");
        AssertEqual(1, response.Attempt, "String receiver's own count");
    }

    public async Task TestAsyncOptional_TwoInstantiations()
    {
        using var ints = new AsyncGenericSource<long>(0);
        AssertEqual(0L, await WithTimeout(ints.LoadOptionalAsync(false), DefaultAsyncTimeout), "Some(0)");
        var (hasValue, value) = await WithTimeout(ints.TryLoadOptionalAsync(false), DefaultAsyncTimeout);
        AssertTrue(hasValue, "Some(0) is a value");
        AssertEqual(0L, value, "Some(0) round-trips");
        (hasValue, _) = await WithTimeout(ints.TryLoadOptionalAsync(true), DefaultAsyncTimeout);
        AssertFalse(hasValue, "nil through the nil-capable companion");

        using var strings = new AsyncGenericSource<string>("s");
        AssertEqual("s", await WithTimeout(strings.LoadOptionalAsync(false), DefaultAsyncTimeout), "Some(\"s\")");
        AssertNull(await WithTimeout(strings.LoadOptionalAsync(true), DefaultAsyncTimeout), "nil reads as null for a reference instantiation");
    }

    public async Task TestAsyncThrowing_TypedErrorThenSuccess()
    {
        using var ints = new AsyncGenericSource<long>(3);
        SwiftException<AsyncGenericSourceError>? caught = null;
        try
        {
            await WithTimeout(ints.LoadOrThrowAsync(true), DefaultAsyncTimeout);
        }
        catch (SwiftException<AsyncGenericSourceError> ex)
        {
            caught = ex;
        }
        AssertTrue(caught is not null, "the thrown Swift error faults the task with its typed exception");
        AssertTrue(caught!.Error == AsyncGenericSourceError.Requested, "the error case round-trips");

        AssertEqual(3L, await WithTimeout(ints.LoadOrThrowAsync(false), DefaultAsyncTimeout), "success after a throw, Int");

        using var strings = new AsyncGenericSource<string>("ok");
        AssertEqual("ok", await WithTimeout(strings.LoadOrThrowAsync(false), DefaultAsyncTimeout), "success, String");
    }

    public async Task TestAsyncCancellation_BeforeStart()
    {
        using var ints = new AsyncGenericSource<long>(1);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var task = ints.LoadAsync(cts.Token);
        try
        {
            await WithTimeout(task, DefaultAsyncTimeout);
        }
        catch (OperationCanceledException)
        {
        }
        AssertTrue(task.IsCanceled, "a pre-cancelled token cancels the task");
        AssertEqual(1L, await WithTimeout(ints.LoadAsync(), DefaultAsyncTimeout), "the receiver still answers");
    }

    public async Task TestAsyncGenericContainer_PreviouslySkippedMembers()
    {
        var container = new AsyncGenericContainer<long>(5);
        AssertEqual(42, await WithTimeout(container.ProcessAsync(), DefaultAsyncTimeout), "ProcessAsync");
        AssertEqual(77, await WithTimeout(container.FetchOrThrowAsync(false), DefaultAsyncTimeout), "FetchOrThrowAsync success");
        SwiftException? caught = null;
        try
        {
            await WithTimeout(container.FetchOrThrowAsync(true), DefaultAsyncTimeout);
        }
        catch (SwiftException ex)
        {
            caught = ex;
        }
        AssertTrue(caught is not null, "FetchOrThrowAsync(true) faults the task");
    }
}
