// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.MemoryManagement;

/// <summary>
/// Leak probe for the async <b>success-path</b> result-carrier hand-off on forward-only proxy
/// existential returns. The Swift fixtures live in
/// <c>BindingTests/Sources/SwiftBindingsTestLib/MemoryManagement/ForwardOnlyProxyAsyncCarrierLeak.swift</c>.
///
/// <para>
/// <c>Boxable</c> / <c>TrackedClassBoxable</c> have an <c>init()</c> requirement, so their proxies are
/// forward-only: an async return of <c>any Boxable</c> (or a container of them) succeeds. The Swift async
/// wrapper writes the result into the carrier (a value-witness +1 on the payload), and the completion
/// callback must transfer that +1 to the C# result exactly once before <c>SBW_Free</c> reclaims the
/// allocation. Each conformer embeds a <see cref="LifetimeTracker"/>-counted TrackedRef, so a carrier
/// that is copied instead of adopted leaves a non-zero live count after the results are disposed and the
/// GC drains; an adopt-and-destroy over-release would crash or corrupt the read-back values.
/// </para>
///
/// <para>
/// Every iteration asserts the value Swift put in the result before disposing it, so a probe that
/// silently faulted (the suppressed-proxy behaviour) or returned the wrong payload fails rather than
/// passing vacuously. The suppressed-proxy fault-path twin is
/// <see cref="SuppressedProxyAsyncCarrierLeakProbeTests"/>.
/// </para>
/// </summary>
public class ForwardOnlyProxyAsyncCarrierLeakProbeTests : TestBase
{
    public ForwardOnlyProxyAsyncCarrierLeakProbeTests(TestResults results) : base(results) { }

    private const int Iterations = 50;
    private const int ElementsPerCall = 5;

    private static void DrainFinalizers()
    {
        for (int i = 0; i < 4; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        GC.Collect();
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
            throw new AssertionException(message);
    }

    private static void ExpectValues(IReadOnlyList<IBoxable>? list, int count, string context)
    {
        Expect(list != null, $"{context}: the collection must be materialized, not null.");
        Expect(list!.Count == count, $"{context}: expected {count} elements, got {list.Count}.");
        for (int i = 0; i < count; i++)
        {
            var value = list[i].GetBoxedValue();
            Expect(value == i, $"{context}: element {i} must read back {i}, got {value}.");
        }
    }

    private static void DisposeAll(IEnumerable<object?>? values)
    {
        if (values == null)
            return;
        foreach (var v in values)
            (v as IDisposable)?.Dispose();
    }

    private void ProbeNoLeaks(Func<Task> body, string leakMessage, string summary)
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        LifetimeTracker.RunIsolated(body);
        DrainFinalizers();

        LifetimeTracker.AssertNoLeaks(leakMessage);
        TestLogger.Info(summary);
    }

    /// <summary>Scalar OPAQUE existential <c>async -&gt; any Boxable</c> (ExistentialContainer1).</summary>
    public void TestAsyncScalarExistentialSuccessReleasesCarrier()
    {
        ProbeNoLeaks(ScalarAsync,
            "async -> any Boxable success path must hand the ExistentialContainer1 carrier's +1 to the " +
            "returned BoxableProxy exactly once; a leak pins one TrackedRef per call",
            $"async -> any Boxable: {Iterations} awaits, values read back, all carrier refs released");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ScalarAsync()
    {
        for (int i = 0; i < Iterations; i++)
        {
            var b = await WithTimeout(TestLibFunctions.FetchTrackedBoxableScalarAsync(i), DefaultAsyncTimeout);
            try
            {
                Expect(b != null, "FetchTrackedBoxableScalar must return a usable forward proxy.");
                Expect(b!.GetBoxedValue() == i, $"FetchTrackedBoxableScalar({i}) must read back {i}.");
            }
            finally { (b as IDisposable)?.Dispose(); }
        }
    }

    /// <summary>COLLECTION existential <c>async -&gt; [any Boxable]</c> (SwiftArray carrier).</summary>
    public void TestAsyncCollectionExistentialSuccessReleasesCarrier()
    {
        ProbeNoLeaks(ArrayAsync,
            "async -> [any Boxable] success path must transfer the SwiftArray carrier's retain on the CoW " +
            "storage to the returned list exactly once; a leak pins every element per call",
            $"async -> [any Boxable]: {Iterations} awaits x {ElementsPerCall} elements, all released");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ArrayAsync()
    {
        for (int i = 0; i < Iterations; i++)
        {
            var list = await WithTimeout(TestLibFunctions.FetchTrackedBoxableArrayAsync(ElementsPerCall), DefaultAsyncTimeout);
            try { ExpectValues(list, ElementsPerCall, "FetchTrackedBoxableArray"); }
            finally
            {
                DisposeAll(list);
                (list as IDisposable)?.Dispose();
            }
        }
    }

    /// <summary>DICTIONARY existential <c>async -&gt; [Int32: any Boxable]</c> (SwiftDictionary carrier).</summary>
    public void TestAsyncDictionaryExistentialSuccessReleasesCarrier()
    {
        ProbeNoLeaks(DictionaryAsync,
            "async -> [int, any Boxable] success path must transfer the SwiftDictionary carrier's retain to " +
            "the returned dictionary exactly once; a leak pins every value per call",
            $"async -> [int, any Boxable]: {Iterations} awaits x {ElementsPerCall} entries, all released");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task DictionaryAsync()
    {
        for (int i = 0; i < Iterations; i++)
        {
            var dict = await WithTimeout(TestLibFunctions.FetchTrackedBoxableDictionaryAsync(ElementsPerCall), DefaultAsyncTimeout);
            try
            {
                Expect(dict != null, "FetchTrackedBoxableDictionary must return a materialized dictionary.");
                Expect(dict!.Count == ElementsPerCall,
                    $"FetchTrackedBoxableDictionary must hold {ElementsPerCall} entries, got {dict.Count}.");
                for (int k = 0; k < ElementsPerCall; k++)
                {
                    Expect(dict.TryGetValue(k, out var v) && v != null, $"FetchTrackedBoxableDictionary must contain key {k}.");
                    Expect(v!.GetBoxedValue() == k, $"FetchTrackedBoxableDictionary[{k}] must read back {k}.");
                }
            }
            finally
            {
                if (dict != null)
                    DisposeAll(dict.Values);
                (dict as IDisposable)?.Dispose();
            }
        }
    }

    /// <summary>OPTIONAL-of-COLLECTION existential <c>async -&gt; [any Boxable]?</c>.</summary>
    public void TestAsyncOptionalCollectionExistentialSuccessReleasesCarrier()
    {
        ProbeNoLeaks(OptionalArrayAsync,
            "async -> [any Boxable]? success path must transfer the carrier's retain on the inner array's " +
            "CoW storage exactly once; a leak pins every element per call",
            $"async -> [any Boxable]?: {Iterations} awaits x {ElementsPerCall} elements, all released");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task OptionalArrayAsync()
    {
        for (int i = 0; i < Iterations; i++)
        {
            var list = await WithTimeout(TestLibFunctions.FetchTrackedBoxableArrayOptionalAsync(ElementsPerCall), DefaultAsyncTimeout);
            try { ExpectValues(list, ElementsPerCall, "FetchTrackedBoxableArrayOptional"); }
            finally
            {
                DisposeAll(list);
                (list as IDisposable)?.Dispose();
            }
        }
        var none = await WithTimeout(TestLibFunctions.FetchTrackedBoxableArrayOptionalAsync(-1), DefaultAsyncTimeout);
        Expect(none == null, "FetchTrackedBoxableArrayOptional(-1) is nil in Swift and must read back null.");
    }

    /// <summary>Scalar CLASS-BOUND existential <c>async -&gt; any TrackedClassBoxable</c>.</summary>
    public void TestAsyncClassBoundExistentialSuccessReleasesCarrier()
    {
        ProbeNoLeaks(ClassBoundScalarAsync,
            "async -> any TrackedClassBoxable success path must hand the class existential carrier's " +
            "reference to the returned proxy exactly once; a leak pins one TrackedRef per call",
            $"async -> any TrackedClassBoxable: {Iterations} awaits, values read back, all carrier refs released");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ClassBoundScalarAsync()
    {
        for (int i = 0; i < Iterations; i++)
        {
            var b = await WithTimeout(TestLibFunctions.FetchTrackedClassBoxableScalarAsync(i), DefaultAsyncTimeout);
            try
            {
                Expect(b != null, "FetchTrackedClassBoxableScalar must return a usable forward proxy.");
                Expect(b!.GetTrackedTag() == i, $"FetchTrackedClassBoxableScalar({i}) must read back {i}.");
            }
            finally { (b as IDisposable)?.Dispose(); }
        }
    }
}
