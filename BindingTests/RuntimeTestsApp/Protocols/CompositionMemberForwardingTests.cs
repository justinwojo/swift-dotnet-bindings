// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Threading;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using SwiftBindingsTestLib.SwiftInterop;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Pairs with <c>BindingTests/Sources/SwiftBindingsTestLib/Protocols/CompositionMemberForwarding.swift</c>.
/// A Swift-vended <c>any CompositionForwardCounter &amp; CompositionForwardLabel</c> answers every
/// member from Swift: each member protocol's proxy runs over the same value with that protocol's
/// witness table. Its members used to throw NotSupportedException. A mutation runs on a copy and is
/// written back, so Swift reads it when the value comes back, and the composition releases its value
/// exactly once: each value holds one shared Swift reference whose retain count must return to
/// where it started.
/// </summary>
public class CompositionMemberForwardingTests : TestBase
{
    public CompositionMemberForwardingTests(TestResults results) : base(results) { }

    private static readonly string[] Layouts = { "inline", "boxed", "object" };

    /// <summary>
    /// A method, a property get and set and a mutating method of one member protocol, a property and
    /// a method of the other, and a method the other inherits, on each layout.
    /// </summary>
    public void TestEveryMemberShapeReachesSwift()
    {
        for (int kind = 0; kind < Layouts.Length; kind++)
        {
            var layout = Layouts[kind];
            var keptBefore = TestLibFunctions.GetCompositionForwardKeptRetains();
            var value = TestLibFunctions.MakeCompositionForward(kind, 5);
            AssertEqual(keptBefore + 1, TestLibFunctions.GetCompositionForwardKeptRetains(), $"{layout}: the value holds the shared reference");

            AssertEqual(5, value.Count, $"{layout}: property get");
            AssertEqual(10, value.GetDoubled(), $"{layout}: method");
            AssertEqual($"{layout}-5", value.Label, $"{layout}: the other member's property");
            AssertEqual(layout.Length + 2, value.GetLabelLength(), $"{layout}: the other member's method");
            AssertEqual((kind + 1) * 10, value.GetRootTag(), $"{layout}: a method the other member inherits");

            value.Count = 8;
            AssertEqual(8, value.Count, $"{layout}: property set");
            AssertEqual($"8:{layout}-8:{(kind + 1) * 10}", TestLibFunctions.ReadCompositionForward(value),
                $"{layout}: Swift reads the set value back");

            value.Bump(3);
            AssertEqual(11, value.Count, $"{layout}: mutating method");
            AssertEqual(22, value.GetDoubled(), $"{layout}: the method sees the mutation");
            AssertEqual($"11:{layout}-11:{(kind + 1) * 10}", TestLibFunctions.ReadCompositionForward(value),
                $"{layout}: Swift reads the mutated value back");

            ((IDisposable)value).Dispose();
            AssertThrows<ObjectDisposedException>(() => _ = value.Count, $"{layout}: a disposed composition refuses its members");
            AssertEqual(keptBefore, TestLibFunctions.GetCompositionForwardKeptRetains(), $"{layout}: the value was released exactly once");
        }
    }

    /// <summary>
    /// The setter runs on a copy and the write-back destroys the old value; that destroy runs the old
    /// sentinel's deinit, whose hook disposes the composition. The composition then holds the new
    /// value, and releases it once. (For a class instance the setter replaces the sentinel in place,
    /// so the hook runs during the call and the write-back finds the composition disposed.)
    /// </summary>
    public void TestDisposeFromDeinitDuringWriteBackReleasesOnce()
    {
        for (int kind = 0; kind < Layouts.Length; kind++)
        {
            foreach (var mutating in new[] { false, true })
            {
                var label = $"{Layouts[kind]}{(mutating ? ", mutating" : ", setter")}";
                var keptBefore = TestLibFunctions.GetCompositionForwardKeptRetains();
                var value = TestLibFunctions.MakeCompositionForward(kind, 5);

                TestLibFunctions.InstallCompositionForwardHook(() => ((IDisposable)value).Dispose());
                try
                {
                    if (mutating)
                        value.Bump(1);
                    else
                        value.Count = 6;
                }
                finally
                {
                    TestLibFunctions.RemoveCompositionForwardHook();
                }

                AssertThrows<ObjectDisposedException>(() => _ = value.Label, $"{label}: the hook disposed the composition");
                AssertEqual(keptBefore, TestLibFunctions.GetCompositionForwardKeptRetains(), $"{label}: the value was released exactly once");
            }
        }
    }

    /// <summary>
    /// Two threads dispose the same owning composition at the same moment, many times over. Exactly
    /// one of them may release the value.
    /// </summary>
    public void TestConcurrentDisposeReleasesOnce()
    {
        const int count = 2000;
        var keptBefore = TestLibFunctions.GetCompositionForwardKeptRetains();
        var values = new IDisposable[count];
        for (int i = 0; i < count; i++)
            values[i] = (IDisposable)TestLibFunctions.MakeCompositionForward(i % Layouts.Length, i);
        AssertEqual(keptBefore + count, TestLibFunctions.GetCompositionForwardKeptRetains(), "every value holds the shared reference");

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

        AssertEqual(keptBefore, TestLibFunctions.GetCompositionForwardKeptRetains(), "each value was released exactly once");
    }

    /// <summary>
    /// <c>IndependentReturnLeft.reading(at:) -> Int32</c> and <c>IndependentReturnRight.reading(at:)
    /// -> String</c> project to one C# signature. Each interface slot reaches its own protocol's
    /// witness: the slot the public member does not answer used to throw, since neither return is
    /// assignable to the other.
    /// </summary>
    public void TestIndependentParentsWithOneRequirementEachReachTheirWitness()
    {
        var both = TestLibFunctions.MakeIndependentReturnBoth(3);
        try
        {
            AssertEqual(7, ((IIndependentReturnLeft)both).Reading(4), "Left's witness");
            AssertEqual("right-7", ((IIndependentReturnRight)both).Reading(4), "Right's witness");
            AssertEqual(7, both.GetOwnTag(), "the child's own member");
        }
        finally
        {
            ((IDisposable)both).Dispose();
        }
    }
}
