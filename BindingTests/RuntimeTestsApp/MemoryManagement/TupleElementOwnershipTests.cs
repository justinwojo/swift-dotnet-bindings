// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.MemoryManagement;

/// <summary>
/// Tuple results whose elements Swift hands over at +1: a non-frozen struct, an existential with a
/// witness table (a class and a struct conformer), a bare <c>Any</c>, a String and a Data, through
/// the <c>@_cdecl</c> wrapper and through the async bridge. Every element holds a
/// <see cref="LifetimeTracker"/>-counted <c>TrackedRef</c>, so a probe can tell a tuple whose
/// elements were all released from one that orphaned one. The mixed tuples put an <c>Any</c> C#
/// cannot read (a struct no binding projects) before and after owned elements, so the read throws
/// with owned elements outstanding, and the probe checks that every one was released all the same.
/// The direct Swift-convention spellings of these functions are refused at generation, so they have
/// no member here. Fixture: Tuples/TupleElementOwnership.swift.
/// </summary>
public class TupleElementOwnershipTests : TestBase
{
    public TupleElementOwnershipTests(TestResults results) : base(results) { }

    private static void DrainFinalizers()
    {
        for (int i = 0; i < 4; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        GC.Collect();
    }

    private void AssertNoLeaksAfter(Action churn, string context)
    {
        DrainFinalizers();
        LifetimeTracker.Reset();
        LifetimeTracker.RunIsolated(churn);
        DrainFinalizers();
        LifetimeTracker.AssertNoLeaks(context);
    }

    private void AssertNoLeaksAfterAsync(Func<Task> churn, string context)
    {
        DrainFinalizers();
        LifetimeTracker.Reset();
        LifetimeTracker.RunIsolated(churn);
        DrainFinalizers();
        LifetimeTracker.AssertNoLeaks(context);
    }

    private void AssertLabel(TupleTrackedLabel label, string text, int tag, string message)
    {
        try
        {
            AssertEqual(text, label.Text, $"{message}: the struct's String");
            AssertEqual(tag, label.Tag, $"{message}: the struct's TrackedRef");
        }
        finally
        {
            label.Dispose();
        }
    }

    private void AssertTagged(ITupleTagged tagged, int tag, string message)
    {
        try
        {
            AssertEqual(tag, tagged.Tag, $"{message}: the conformer Swift stored");
        }
        finally
        {
            (tagged as IDisposable)?.Dispose();
        }
    }

    private void AssertTrackedRef(object? value, int tag, string message)
    {
        var tracked = value as TrackedRef;
        try
        {
            AssertNotNull(tracked, $"{message}: reads back as TrackedRef, got {value?.GetType().FullName ?? "null"}");
            AssertEqual(tag, tracked!.Tag, $"{message}: the instance Swift stored");
        }
        finally
        {
            (value as IDisposable)?.Dispose();
        }
    }

    private static bool NamesHiddenBox(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is NotSupportedException && e.Message.Contains("TupleHiddenBox", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private void AssertRefusesHidden(Action read, string message)
    {
        try
        {
            read();
        }
        catch (Exception ex) when (NamesHiddenBox(ex))
        {
            return;
        }
        throw new AssertionException($"{message}: expected a NotSupportedException naming TupleHiddenBox");
    }

    private async Task AssertRefusesHiddenAsync(Func<Task> read, string message)
    {
        try
        {
            await read();
        }
        catch (Exception ex) when (NamesHiddenBox(ex))
        {
            return;
        }
        throw new AssertionException($"{message}: expected a NotSupportedException naming TupleHiddenBox");
    }

    /// <summary>A non-frozen struct element reads back and is released with its carrier.</summary>
    public void TestNonFrozenStructElement()
    {
        AssertNoLeaksAfter(() => ReadLabelPairs(10),
            "a non-frozen struct tuple element must be released once its carrier is disposed");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReadLabelPairs(int iterations)
    {
        for (int i = 0; i < iterations; i++)
        {
            var (label, doubled) = TestLibFunctions.MakeTrackedLabelPair($"l{i}", i);
            AssertEqual(i * 2, doubled, "the plain element beside the struct reads back");
            AssertLabel(label, $"l{i}", i, "a non-frozen struct tuple element");
        }
    }

    /// <summary>
    /// An existential element with a witness table reads into its proxy, which takes the container
    /// over and releases it, whether the conformer is a class or a struct stored in the buffer.
    /// </summary>
    public void TestExistentialElement()
    {
        AssertNoLeaksAfter(() => ReadTaggedPairs(10),
            "an any P tuple element must be released once its proxy is disposed");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReadTaggedPairs(int iterations)
    {
        for (int i = 0; i < iterations; i++)
        {
            var (byRef, refNext) = TestLibFunctions.MakeTaggedRefPair(i);
            AssertEqual((nint)(i + 1), refNext, "the Int beside a class conformer reads back");
            AssertTagged(byRef, i, "a class conformer as a tuple's any P element");

            var (byValue, valueNext) = TestLibFunctions.MakeTaggedValuePair(i);
            AssertEqual((nint)(i + 1), valueNext, "the Int beside a struct conformer reads back");
            AssertTagged(byValue, i, "a struct conformer as a tuple's any P element");
        }
    }

    /// <summary>A Data element reads back its bytes, inline and past the inline threshold.</summary>
    public void TestDataElement()
    {
        foreach (var count in new[] { 4, 200 })
        {
            for (int i = 0; i < 10; i++)
            {
                var (bytes, echoed) = TestLibFunctions.MakeDataTagPair(count);
                AssertEqual(count, echoed, "the plain element beside the Data reads back");
                AssertEqual(count, bytes.Length, "the Data element's length");
                for (int b = 0; b < bytes.Length; b++)
                    AssertEqual((byte)b, bytes[b], $"the Data element's byte {b}");
            }
        }
    }

    /// <summary>
    /// The async bridge passes each element as a copy it destroys after the callback, so the read
    /// copies it out: a non-frozen struct, an any P, an Any holding a class and an Any holding a String.
    /// </summary>
    public async Task TestAsyncElements()
    {
        var (text, length) = await TestLibFunctions.MakeStringAnyPairAsync("pair");
        AssertEqual("pair", text as string, "an async tuple's Any element unboxes the string Swift returned");
        AssertEqual(4, length, "the plain element beside it reads back");

        AssertNoLeaksAfterAsync(() => ReadAsyncPairs(10),
            "reading an async tuple's elements must leave no instance behind once the carriers are disposed");
    }

    private async Task ReadAsyncPairs(int iterations)
    {
        for (int i = 0; i < iterations; i++)
        {
            var (label, doubled) = await TestLibFunctions.MakeTrackedLabelPairAsync($"a{i}", i);
            AssertEqual(i * 2, doubled, "the plain element beside an async struct reads back");
            AssertLabel(label, $"a{i}", i, "a non-frozen struct as an async tuple element");

            var (tagged, next) = await TestLibFunctions.MakeTaggedRefPairAsync(i);
            AssertEqual((nint)(i + 1), next, "the Int beside an async any P reads back");
            AssertTagged(tagged, i, "a class conformer as an async tuple's any P element");

            var (value, tag) = await TestLibFunctions.MakeTrackedAnyPairAsync(i);
            AssertEqual(i, tag, "the plain element beside an async Any reads back");
            AssertTrackedRef(value, i, "a class as an async tuple's Any element");
        }
    }

    /// <summary>
    /// A String too long to be stored inline crosses the async bridge as a copy Swift destroys after
    /// the callback. Taking its storage over instead of copying it would release that storage a second
    /// time once the C# string's carrier is finalized.
    /// </summary>
    public async Task TestAsyncLongStringElement()
    {
        var expectedPrefix = string.Concat(Enumerable.Repeat("long-", 8));
        for (int i = 0; i < 20; i++)
        {
            var (text, tag) = await TestLibFunctions.MakeLongStringPairAsync(i);
            AssertEqual(expectedPrefix + i, text, "the long String element reads back");
            AssertEqual(i, tag, "the plain element beside it reads back");
            DrainFinalizers();
        }
    }

    /// <summary>
    /// An Any C# cannot read, first or last, refuses the tuple by name, and every element Swift
    /// handed over is released all the same: those read before it with their carriers, the rest in
    /// their slots.
    /// </summary>
    public void TestRefusedElementReleasesTheOthers()
    {
        AssertNoLeaksAfter(() =>
        {
            for (int i = 0; i < 10; i++)
            {
                AssertRefusesHidden(() => _ = TestLibFunctions.MakeHiddenFirstTuple(i),
                    "an unreadable Any before a class and an Any holding a class");
                AssertRefusesHidden(() => _ = TestLibFunctions.MakeHiddenLastTuple(i),
                    "an unreadable Any after a String, a non-frozen struct and an any P");
            }
        }, "a refused tuple read must release every element Swift returned at +1");
    }

    /// <summary>An async tuple with an unreadable Any faults its task by name and releases its elements.</summary>
    public async Task TestAsyncRefusedElementReleasesTheOthers()
    {
        await AssertRefusesHiddenAsync(() => TestLibFunctions.MakeHiddenLastTupleAsync(1),
            "an async unreadable Any after a String and a non-frozen struct");

        AssertNoLeaksAfterAsync(async () =>
        {
            for (int i = 0; i < 10; i++)
                await AssertRefusesHiddenAsync(() => TestLibFunctions.MakeHiddenLastTupleAsync(i),
                    "an async unreadable Any after a String and a non-frozen struct");
        }, "a refused async tuple read must leave no element behind");

        AssertNoLeaksAfterAsync(async () =>
        {
            for (int i = 0; i < 10; i++)
                await AssertRefusesHiddenAsync(() => TestLibFunctions.MakeHiddenFirstTupleAsync(i),
                    "an async unreadable Any before a retained class");
        }, "a refused async tuple read must release a class element it had not read yet");
    }
}
