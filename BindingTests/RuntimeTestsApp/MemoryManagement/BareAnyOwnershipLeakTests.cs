// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.MemoryManagement;

/// <summary>
/// Reads of a bare Swift <c>Any</c>, which crosses as an <c>ExistentialContainer0</c> that C#
/// unboxes into a plain value. Wherever Swift hands the container over at +1 (a return, an
/// Optional return, an async result, a stored property, a tuple element) or C# copies it out of a
/// value it owns (an enum payload), the read must destroy that container once the value is out.
///
/// Each probe stores a <see cref="LifetimeTracker"/>-counted <c>TrackedRef</c> in the <c>Any</c>.
/// A class instance reads back as its C# wrapper, which holds a reference of its own, so the probe
/// disposes the wrapper and checks that the container's reference was released too. A value with
/// no C# reading (a struct no binding projects) throws <see cref="NotSupportedException"/> naming
/// its Swift type, and the probe checks that the container was released all the same. The string
/// reads are the positive controls of the same shapes.
/// </summary>
public class BareAnyOwnershipLeakTests : TestBase
{
    public BareAnyOwnershipLeakTests(TestResults results) : base(results) { }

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

    /// <summary>
    /// Asserts <paramref name="value"/> is the <c>TrackedRef</c> tagged <paramref name="tag"/> and
    /// disposes it, releasing the reference the read took.
    /// </summary>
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

    /// <summary>
    /// Runs <paramref name="read"/>, which must refuse with <see cref="NotSupportedException"/>, and
    /// asserts the message names the hidden Swift type.
    /// </summary>
    private void AssertRefusesHidden(Action read, string message)
    {
        try
        {
            read();
        }
        catch (NotSupportedException ex)
        {
            AssertTrue(ex.Message.Contains("HiddenTrackedBox", StringComparison.Ordinal),
                $"{message}: the refusal names the Swift type, got \"{ex.Message}\"");
            return;
        }
        throw new AssertionException($"{message}: expected NotSupportedException");
    }

    /// <summary>An enum payload typed <c>Any</c>, alone, labeled and Optional, releases its copy when read.</summary>
    public void TestEnumAnyPayloadReadsReleaseTheContainer()
    {
        AssertNoLeaksAfter(() => BuildTrackedAnyPayloads(10),
            "making and disposing Any-payload enums releases every payload (control)");
        AssertNoLeaksAfter(() => ReadTrackedAnyPayloads(10),
            "reading an Any enum payload must destroy the payload copy it unboxed");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void BuildTrackedAnyPayloads(int iterations)
    {
        for (int i = 0; i < iterations; i++)
        {
            using var single = TestLibFunctions.MakeTrackedAnyPayloadSingle(i);
            using var labeled = TestLibFunctions.MakeTrackedAnyPayloadLabeled(i);
            using var optional = TestLibFunctions.MakeTrackedAnyPayloadOptional(i);
            AssertEqual(TrackedAnyPayload.CaseTag.Single, single.Tag, "single case");
            AssertEqual(TrackedAnyPayload.CaseTag.Labeled, labeled.Tag, "labeled case");
            AssertEqual(TrackedAnyPayload.CaseTag.Optional, optional.Tag, "optional case");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReadTrackedAnyPayloads(int iterations)
    {
        for (int i = 0; i < iterations; i++)
        {
            using var single = TestLibFunctions.MakeTrackedAnyPayloadSingle(i);
            using var labeled = TestLibFunctions.MakeTrackedAnyPayloadLabeled(i);
            using var optional = TestLibFunctions.MakeTrackedAnyPayloadOptional(i);
            AssertTrue(single.TryGetSingle(out var singleValue), "the single case reads");
            AssertTrackedRef(singleValue, i, "a class in an Any payload");
            AssertTrue(labeled.TryGetLabeled(out var name, out var labeledValue), "the labeled case reads");
            AssertEqual($"n{i}", name, "the label beside the Any reads back");
            AssertTrackedRef(labeledValue, i, "a class in a labeled Any payload");
            AssertTrue(optional.TryGetOptional(out var optionalValue), "the optional case reads");
            AssertTrackedRef(optionalValue, i, "a class in an Optional Any payload");
        }
    }

    /// <summary>The value an Any enum payload holds reads back.</summary>
    public void TestEnumAnyPayloadReadsTheValue()
    {
        using var fromSwift = TestLibFunctions.MakeStringAnyPayloadOptional("swift");
        AssertTrue(fromSwift.TryGetOptional(out var swiftValue), "the optional case reads");
        AssertEqual("swift", swiftValue as string, "the Optional Any payload unboxes the string Swift stored");

        using var fromCSharp = TrackedAnyPayload.Single("csharp");
        AssertTrue(fromCSharp.TryGetSingle(out var csharpValue), "the single case reads");
        AssertEqual("csharp", csharpValue as string, "the Any payload unboxes the string C# stored");

        using var labeled = TrackedAnyPayload.Labeled("name", 42L);
        AssertTrue(labeled.TryGetLabeled(out var name, out var labeledValue), "the labeled case reads");
        AssertEqual("name", name, "the label beside the Any reads back");
        AssertEqual(42L, labeledValue is long l ? l : -1L, "the labeled Any payload unboxes the Int");
    }

    /// <summary>
    /// A class instance C# put in an <c>Any</c> reads back as the same Swift instance, in a wrapper
    /// of its own.
    /// </summary>
    public void TestEnumAnyPayloadRoundTripsAClass()
    {
        AssertNoLeaksAfter(() =>
        {
            using var stored = new TrackedRef(5);
            using var payload = TrackedAnyPayload.Single(stored);
            AssertTrue(payload.TryGetSingle(out var value), "the single case reads");
            AssertTrackedRef(value, 5, "a class C# stored in an Any payload");
        }, "a class round-tripped through an Any payload is released with its wrappers");
    }

    /// <summary>A returned <c>Any</c> and <c>Any?</c> are released when read.</summary>
    public void TestReturnedAnyReleasesTheContainer()
    {
        AssertNoLeaksAfter(() => ReadReturnedTrackedAny(10),
            "reading a returned Any or Any? must destroy the container Swift returned at +1");
        AssertEqual("text", TestLibFunctions.MakeStringOptionalAny("text") as string,
            "a returned Any? unboxes the string Swift returned");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReadReturnedTrackedAny(int iterations)
    {
        for (int i = 0; i < iterations; i++)
        {
            AssertTrackedRef(TestLibFunctions.MakeTrackedAny(i), i, "a class returned as Any");
            AssertTrackedRef(TestLibFunctions.MakeTrackedOptionalAny(i), i, "a class returned as Any?");
        }
    }

    /// <summary>
    /// A value with no C# reading is refused by name, and the container Swift returned is
    /// released all the same.
    /// </summary>
    public void TestReturnedUnreadableAnyIsRefusedAndReleased()
    {
        AssertNoLeaksAfter(() =>
        {
            for (int i = 0; i < 10; i++)
            {
                AssertRefusesHidden(() => _ = TestLibFunctions.MakeHiddenTrackedAny(i),
                    "a hidden struct returned as Any");
                AssertRefusesHidden(() => _ = TestLibFunctions.MakeHiddenTrackedOptionalAny(i),
                    "a hidden struct returned as Any?");
            }
        }, "a refused Any read must still destroy the container Swift returned at +1");
    }

    /// <summary>A bare <c>Any</c> tuple element is released when the tuple is read.</summary>
    public void TestTupleAnyElementReleasesTheContainer()
    {
        var (text, length) = TestLibFunctions.MakeStringAnyPair("pair");
        AssertEqual("pair", text as string, "a tuple's Any element unboxes the string Swift returned");
        AssertEqual(4, length, "the plain element beside it reads back");

        AssertNoLeaksAfter(() =>
        {
            for (int i = 0; i < 10; i++)
            {
                var (value, tag) = TestLibFunctions.MakeTrackedAnyPair(i);
                AssertEqual(i, tag, "the plain element beside the Any reads back");
                AssertTrackedRef(value, i, "a class returned as a tuple's Any element");
            }
        }, "reading a tuple's Any element must destroy the container Swift returned at +1");
    }

    /// <summary>Each fixed-width Swift number in an <c>Any</c> reads back as its C# counterpart.</summary>
    public void TestFixedWidthNumbersReadBackFromAny()
    {
        AssertEqual((byte)0xFE, TestLibFunctions.MakeUInt8Any(0xFE) is byte u8 ? u8 : (byte)0, "UInt8 reads back as byte");
        AssertEqual((sbyte)-7, TestLibFunctions.MakeInt8Any(-7) is sbyte i8 ? i8 : (sbyte)0, "Int8 reads back as sbyte");
        AssertEqual((short)-1234, TestLibFunctions.MakeInt16Any(-1234) is short i16 ? i16 : (short)0, "Int16 reads back as short");
        AssertEqual((ushort)0xFEDC, TestLibFunctions.MakeUInt16Any(0xFEDC) is ushort u16 ? u16 : (ushort)0, "UInt16 reads back as ushort");
        AssertEqual(0xFEDCBA98u, TestLibFunctions.MakeUInt32Any(0xFEDCBA98u) is uint u32 ? u32 : 0u, "UInt32 reads back as uint");
        AssertEqual(long.MinValue + 3, TestLibFunctions.MakeInt64Any(long.MinValue + 3) is long i64 ? i64 : 0L, "Int64 reads back as long");
        AssertEqual(ulong.MaxValue - 5, TestLibFunctions.MakeUInt64Any(ulong.MaxValue - 5) is ulong u64 ? u64 : 0UL, "UInt64 reads back as ulong");
        AssertEqual(ulong.MaxValue - 9, TestLibFunctions.MakeUIntAny(unchecked((nuint)(ulong.MaxValue - 9))) is ulong u ? u : 0UL, "UInt reads back as ulong");
        AssertEqual(-2.5f, TestLibFunctions.MakeFloatAny(-2.5f) is float f ? f : 0f, "Float reads back as float");
    }

    /// <summary>A stored <c>Any</c> read through its getter is released.</summary>
    public void TestStoredAnyGetterReleasesTheContainer()
    {
        AssertNoLeaksAfter(() => BuildTrackedAnyHolders(10),
            "making and disposing an Any holder releases its value (control)");
        AssertNoLeaksAfter(() => ReadTrackedAnyHolders(10),
            "reading a stored Any must destroy the copy its getter returned");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void BuildTrackedAnyHolders(int iterations)
    {
        for (int i = 0; i < iterations; i++)
        {
            using var holder = new TrackedAnyHolder(i);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReadTrackedAnyHolders(int iterations)
    {
        for (int i = 0; i < iterations; i++)
        {
            using var holder = new TrackedAnyHolder(i);
            AssertTrackedRef(holder.Value, i, "a class stored as Any");
        }
    }

    /// <summary>
    /// An async <c>Any?</c> result is unboxed, not handed to the awaiter as a raw container, and
    /// both async <c>Any</c> shapes release the container Swift returned.
    /// </summary>
    public async Task TestAsyncAnyResultsUnboxAndReleaseTheContainer()
    {
        AssertEqual("text", await TestLibFunctions.MakeStringOptionalAnyAsync("text") as string,
            "an async Any? unboxes the string Swift returned");
        AssertNull(await TestLibFunctions.MakeNoOptionalAnyAsync(), "an async Any? nil is null");

        AssertNoLeaksAfterAsync(() => ReadAsyncTrackedAny(10),
            "reading an async Any or Any? result must destroy the container Swift returned at +1");
    }

    private async Task ReadAsyncTrackedAny(int iterations)
    {
        for (int i = 0; i < iterations; i++)
        {
            AssertTrackedRef(await TestLibFunctions.MakeTrackedAnyAsync(i), i, "a class returned as async Any");
            AssertTrackedRef(await TestLibFunctions.MakeTrackedOptionalAnyAsync(i), i, "a class returned as async Any?");
        }
    }
}
