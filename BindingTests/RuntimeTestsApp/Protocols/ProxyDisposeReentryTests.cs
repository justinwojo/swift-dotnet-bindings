// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Threading;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using SwiftBindingsTestLib.SwiftInterop;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Pairs with <c>BindingTests/Sources/SwiftBindingsTestLib/Protocols/ProxyDisposeReentry.swift</c>.
/// A proxy that owns a Swift-vended value releases it exactly once, whichever path gets there
/// first: a Dispose that a Swift deinit triggers in the middle of the proxy's own write-back, a
/// Dispose during Swift's store into the container, a Dispose from inside a mutating witness before
/// Swift stores its result, or two threads disposing at once. Each value
/// holds one shared Swift reference whose retain count must return to where it started, so a value
/// released twice (or never) fails the count instead of passing silently.
/// </summary>
public class ProxyDisposeReentryTests : TestBase
{
    public ProxyDisposeReentryTests(TestResults results) : base(results) { }

    private static readonly string[] Layouts = { "inline", "boxed", "object" };

    /// <summary>
    /// The inherited setter runs on a copy and writes the result back, destroying the old value;
    /// that destroy runs the old sentinel's deinit, whose hook disposes the child proxy. The old
    /// value used to still be in the container then, so the Dispose destroyed it a second time.
    /// </summary>
    public void TestDisposeFromDeinitDuringInheritedWriteBackReleasesOnce()
    {
        for (int kind = 0; kind < Layouts.Length; kind++)
        {
            var layout = Layouts[kind];
            var keptBefore = TestLibFunctions.GetProxyDisposeReentryKeptRetains();
            var deinitsBefore = TestLibFunctions.GetProxyDisposeReentrySentinelDeinitCount();
            var child = TestLibFunctions.MakeProxyDisposeReentryChild(kind, 5);
            AssertEqual(keptBefore + 1, TestLibFunctions.GetProxyDisposeReentryKeptRetains(), $"{layout}: the value holds the shared reference");
            AssertEqual(5, child.Generation, $"{layout}: inherited getter");

            TestLibFunctions.InstallProxyDisposeReentryHook(() => ((IDisposable)child).Dispose());
            try
            {
                child.Generation = 6;
            }
            finally
            {
                TestLibFunctions.RemoveProxyDisposeReentryHook();
            }

            AssertEqual(2, TestLibFunctions.GetProxyDisposeReentrySentinelDeinitCount() - deinitsBefore,
                $"{layout}: the replaced sentinel and the new one each deinit once");
            AssertThrows<ObjectDisposedException>(() => child.GetChildTag(), $"{layout}: the hook disposed the proxy");
            AssertEqual(keptBefore, TestLibFunctions.GetProxyDisposeReentryKeptRetains(),
                $"{layout}: the value was released exactly once");
        }
    }

    /// <summary>
    /// The base proxy's own setter stores into its container in Swift, which destroys the old value
    /// in place before it writes the new one; the old sentinel's deinit disposes the proxy in
    /// between. The release waits for the setter to return and then releases the new value, once:
    /// the Dispose used to destroy the old value a second time.
    /// </summary>
    public void TestDisposeFromDeinitDuringSwiftStoreReleasesOnce()
    {
        for (int kind = 0; kind < Layouts.Length; kind++)
        {
            var layout = Layouts[kind];
            var keptBefore = TestLibFunctions.GetProxyDisposeReentryKeptRetains();
            var deinitsBefore = TestLibFunctions.GetProxyDisposeReentrySentinelDeinitCount();
            var value = TestLibFunctions.MakeProxyDisposeReentryBase(kind, 7);

            TestLibFunctions.InstallProxyDisposeReentryHook(() => ((IDisposable)value).Dispose());
            try
            {
                value.Generation = 8;
            }
            finally
            {
                TestLibFunctions.RemoveProxyDisposeReentryHook();
            }

            AssertEqual(2, TestLibFunctions.GetProxyDisposeReentrySentinelDeinitCount() - deinitsBefore,
                $"{layout}: the replaced sentinel and the new one each deinit once");
            AssertThrows<ObjectDisposedException>(() => _ = value.Generation, $"{layout}: the hook disposed the proxy");
            AssertEqual(keptBefore, TestLibFunctions.GetProxyDisposeReentryKeptRetains(),
                $"{layout}: the value was released exactly once");
        }
    }

    /// <summary>
    /// A mutating witness replaces the sentinel and calls back into C# before it returns, and the
    /// callback disposes the proxy. Swift stores the mutated value over the container only after the
    /// witness returns, so the release waits for that store: the proxy used to release the old value
    /// in the Dispose and the store released it again.
    /// </summary>
    public void TestDisposeFromInsideMutatingWitnessReleasesOnce()
    {
        for (int kind = 0; kind < Layouts.Length; kind++)
        {
            foreach (var inherited in new[] { false, true })
            {
                var label = $"{Layouts[kind]}{(inherited ? ", inherited" : "")}";
                var keptBefore = TestLibFunctions.GetProxyDisposeReentryKeptRetains();
                var deinitsBefore = TestLibFunctions.GetProxyDisposeReentrySentinelDeinitCount();
                IProxyDisposeReentryBase value = inherited
                    ? TestLibFunctions.MakeProxyDisposeReentryChild(kind, 10)
                    : TestLibFunctions.MakeProxyDisposeReentryBase(kind, 10);

                TestLibFunctions.InstallProxyDisposeReentryHook(() => ((IDisposable)value).Dispose());
                try
                {
                    value.Replace(11);
                }
                finally
                {
                    TestLibFunctions.RemoveProxyDisposeReentryHook();
                }

                AssertEqual(2, TestLibFunctions.GetProxyDisposeReentrySentinelDeinitCount() - deinitsBefore,
                    $"{label}: the replaced sentinel and the new one each deinit once");
                AssertThrows<ObjectDisposedException>(() => _ = value.Generation, $"{label}: the hook disposed the proxy");
                AssertEqual(keptBefore, TestLibFunctions.GetProxyDisposeReentryKeptRetains(),
                    $"{label}: the value was released exactly once");
            }
        }
    }

    /// <summary>
    /// A class-bound proxy's setter: the witness replaces the instance's sentinel and disposes the
    /// proxy before Swift stores the instance back. The instance stays the same, and the copy Swift
    /// stores holds its own reference to it, so the Dispose and the store each give up one reference.
    /// </summary>
    public void TestDisposeFromInsideClassBoundSetterReleasesOnce()
    {
        var keptBefore = TestLibFunctions.GetProxyDisposeReentryKeptRetains();
        var deinitsBefore = TestLibFunctions.GetProxyDisposeReentrySentinelDeinitCount();
        var value = TestLibFunctions.MakeProxyDisposeReentryClassBound(12);
        AssertEqual(12, value.Generation, "getter");

        TestLibFunctions.InstallProxyDisposeReentryHook(() => ((IDisposable)value).Dispose());
        try
        {
            value.Generation = 13;
        }
        finally
        {
            TestLibFunctions.RemoveProxyDisposeReentryHook();
        }

        AssertEqual(2, TestLibFunctions.GetProxyDisposeReentrySentinelDeinitCount() - deinitsBefore,
            "the replaced sentinel and the new one each deinit once");
        AssertThrows<ObjectDisposedException>(() => _ = value.Generation, "the hook disposed the proxy");
        AssertEqual(keptBefore, TestLibFunctions.GetProxyDisposeReentryKeptRetains(), "the instance was released exactly once");
    }

    /// <summary>
    /// Two threads dispose the same owning proxy at the same moment, many times over. Exactly one
    /// of them may release the value.
    /// </summary>
    public void TestConcurrentDisposeReleasesOnce()
    {
        const int count = 2000;
        var keptBefore = TestLibFunctions.GetProxyDisposeReentryKeptRetains();
        var deinitsBefore = TestLibFunctions.GetProxyDisposeReentrySentinelDeinitCount();
        var values = new IDisposable[count];
        for (int i = 0; i < count; i++)
            values[i] = (IDisposable)TestLibFunctions.MakeProxyDisposeReentryBase(0, i);
        AssertEqual(keptBefore + count, TestLibFunctions.GetProxyDisposeReentryKeptRetains(), "every value holds the shared reference");

        using var barrier = new Barrier(2);
        void DisposeAll()
        {
            for (int i = 0; i < count; i++)
            {
                barrier.SignalAndWait();
                values[i].Dispose();
            }
        }
        var other = new Thread(DisposeAll);
        other.Start();
        DisposeAll();
        other.Join();

        AssertEqual(count, TestLibFunctions.GetProxyDisposeReentrySentinelDeinitCount() - deinitsBefore, "each value's sentinel deinits once");
        AssertEqual(keptBefore, TestLibFunctions.GetProxyDisposeReentryKeptRetains(), "each value was released exactly once");
    }

    /// <summary>A second Dispose releases nothing more.</summary>
    public void TestRepeatedDisposeReleasesOnce()
    {
        var keptBefore = TestLibFunctions.GetProxyDisposeReentryKeptRetains();
        var value = (IDisposable)TestLibFunctions.MakeProxyDisposeReentryBase(1, 3);
        value.Dispose();
        value.Dispose();
        AssertEqual(keptBefore, TestLibFunctions.GetProxyDisposeReentryKeptRetains(), "the value was released exactly once");
    }
}
