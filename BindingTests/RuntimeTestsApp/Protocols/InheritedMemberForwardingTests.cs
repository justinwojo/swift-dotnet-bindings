// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;
using SwiftBindingsTestLib.SwiftInterop;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Pairs with <c>BindingTests/Sources/SwiftBindingsTestLib/Protocols/InheritedMemberForwarding.swift</c>.
/// A Swift-vended <c>any InheritedForwardChild</c> arrives as the child's proxy, and a C# caller
/// holding <see cref="IInheritedForwardChild"/> calls the base's members on it. Those members used to
/// throw <see cref="NotSupportedException"/> ("dispatch via parent protocol proxy"); each now answers
/// through the base's proxy over the same value. Every layout is covered (a value inline in the
/// existential buffer, one boxed out of line, a class instance, and the two-word class-bound
/// container, and a class-bound child of an opaque base), each mutation is read back through Swift
/// so a write that landed on a copy fails, and two parents whose distinct requirements share one C#
/// signature each reach their own witness. A value Swift lends to a closure is mutated only in
/// C#'s own copy.
/// </summary>
public class InheritedMemberForwardingTests : TestBase
{
    public InheritedMemberForwardingTests(TestResults results) : base(results) { }

    private static readonly string[] Layouts = { "inline", "boxed", "object" };
    private static readonly int[] FixedCounts = { 3, 4, 5 };

    public void TestInheritedMethodsAndGettersReadSwift()
    {
        for (int kind = 0; kind < Layouts.Length; kind++)
        {
            var child = TestLibFunctions.MakeInheritedForwardChild(kind, 20);
            using (child as IDisposable)
            {
                var layout = Layouts[kind];
                AssertEqual(41, child.GetBaseValue(), $"{layout}: GetBaseValue() through the base's witness");
                AssertEqual($"p-{layout}-20", child.Describe("p"), $"{layout}: Describe round-trips a string");
                AssertEqual(FixedCounts[kind], child.FixedCount, $"{layout}: get-only property");
                AssertEqual(20, child.Counter, $"{layout}: settable property's getter");
                AssertEqual(1020, child.GetChildValue(), $"{layout}: the child's own member still dispatches");
                // Through the base interface as a caller typed on the parent sees it.
                IInheritedForwardBase asBase = child;
                AssertEqual(41, asBase.GetBaseValue(), $"{layout}: through IInheritedForwardBase");
            }
        }
    }

    public void TestInheritedSetterAndMutatingMethodReachTheValue()
    {
        for (int kind = 0; kind < Layouts.Length; kind++)
        {
            var child = TestLibFunctions.MakeInheritedForwardChild(kind, 10);
            using (child as IDisposable)
            {
                var layout = Layouts[kind];
                child.Counter = 15;
                AssertEqual(15, child.Counter, $"{layout}: setter, read back through C#");
                AssertEqual(15, TestLibFunctions.ReadInheritedForwardChildCounter(child), $"{layout}: setter, read back through Swift");
                child.Bump(7);
                AssertEqual(22, child.Counter, $"{layout}: mutating method, read back through C#");
                AssertEqual(22, TestLibFunctions.ReadInheritedForwardChildCounter(child), $"{layout}: mutating method, read back through Swift");
                AssertEqual(45, child.GetBaseValue(), $"{layout}: a later call sees the mutation");
            }
        }
    }

    public void TestInheritedThrowingMethodReturnsAndThrows()
    {
        for (int kind = 0; kind < Layouts.Length; kind++)
        {
            var child = TestLibFunctions.MakeInheritedForwardChild(kind, 4);
            using (child as IDisposable)
            {
                var layout = Layouts[kind];
                AssertEqual(9, child._checked(5), $"{layout}: the throwing method's result");
                AssertThrows<SwiftException>(() => child._checked(-1), $"{layout}: Swift's error surfaces");
                AssertEqual(10, child._checked(6), $"{layout}: the value is intact after the error");
            }
        }
    }

    public void TestGrandchildForwardsThroughEachAncestor()
    {
        for (int kind = 0; kind < Layouts.Length; kind++)
        {
            var grandchild = TestLibFunctions.MakeInheritedForwardGrandchild(kind, 3);
            using (grandchild as IDisposable)
            {
                var layout = Layouts[kind];
                AssertEqual(layout, grandchild.Tag, $"{layout}: the grandchild's own member");
                AssertEqual(1003, grandchild.GetChildValue(), $"{layout}: the child's member, one level up");
                AssertEqual(7, grandchild.GetBaseValue(), $"{layout}: the base's member, two levels up");
                grandchild.Bump(2);
                grandchild.Counter += 1;
                AssertEqual(6, grandchild.Counter, $"{layout}: mutations two levels up, read through C#");
                AssertEqual(6, TestLibFunctions.ReadInheritedForwardGrandchildCounter(grandchild), $"{layout}: read through Swift");
                AssertEqual(1006, grandchild.GetChildValue(), $"{layout}: the child's member sees the mutation");
            }
        }
    }

    public void TestClassBoundChildForwardsToTheInstance()
    {
        var child = TestLibFunctions.MakeInheritedForwardBoundChild(8);
        using (child as IDisposable)
        {
            AssertEqual(24, child.GetBaseValue(), "GetBaseValue() through the base's witness");
            AssertEqual(2008, child.GetChildValue(), "the child's own member");
            child.Counter = 11;
            AssertEqual(11, child.Counter, "setter, read back through C#");
            AssertEqual(11, TestLibFunctions.ReadInheritedForwardBoundChildCounter(child), "setter, read back through Swift");
            AssertEqual(33, child.GetBaseValue(), "a later call sees the instance's new state");
        }
    }

    public void TestClashingParentRequirementsReachTheirOwnWitness()
    {
        // `pick(left:)` and `pick(right:)` both project to `Pick(int)`, and the two `mark`s to
        // `Mark(int)`; each parent's interface must reach its own requirement, not whichever the
        // child proxy's public member answers.
        var both = TestLibFunctions.MakeInheritedForwardBoth();
        using (both as IDisposable)
        {
            IInheritedForwardLeft left = both;
            IInheritedForwardRight right = both;
            AssertEqual(101, left.Pick(1), "IInheritedForwardLeft reaches pick(left:)");
            AssertEqual(202, right.Pick(2), "IInheritedForwardRight reaches pick(right:)");
            AssertEqual(1003, left.Mark(3), "IInheritedForwardLeft reaches mark(left:)");
            AssertEqual("right-4", right.Mark(4), "IInheritedForwardRight reaches mark(right:), which returns another type");
            AssertEqual(300, both.GetBoth(), "the child's own member");
        }
    }

    public void TestClassBoundChildOfAnOpaqueParentWritesThrough()
    {
        // The parent's opaque container holds the child's instance inline; its setter and mutating
        // method store the instance back, which must leave the child holding a live instance.
        var child = TestLibFunctions.MakeInheritedForwardClassChild(5);
        using (child as IDisposable)
        {
            child.Counter = 9;
            AssertEqual(9, child.Counter, "setter, read back through C#");
            AssertEqual(9, TestLibFunctions.ReadInheritedForwardClassChildCounter(child), "setter, read back through Swift");
            child.Bump(4);
            AssertEqual(13, child.Counter, "mutating method, read back through C#");
            AssertEqual(13, TestLibFunctions.ReadInheritedForwardClassChildCounter(child), "mutating method, read back through Swift");
            AssertEqual(3013, child.GetChildValue(), "the child's own member on the same instance");
        }
    }

    public void TestMutatingALentValueChangesOnlyACopy()
    {
        // Swift lends the same boxed value to each call; C# mutates what it was lent.
        var seen = new List<int>();
        var kept = TestLibFunctions.LendInheritedForwardBoxed(5, lent =>
        {
            lent.Counter = 9;
            lent.Bump(1);
            seen.Add(lent.Counter);
        });
        AssertEqual(5, kept, "the caller's value is unchanged");
        AssertEqual("10,10", string.Join(",", seen), "each call mutates its own copy of the lent value");
    }

    /// <summary>
    /// The base's proxy cannot call an async requirement on a Swift value (SB0003), so neither can the
    /// child's: the call throws the base's own NotSupportedException rather than the old inherited
    /// stub's. A C# implementation wrapped in the child's proxy answers every inherited member.
    /// </summary>
    public async Task TestInheritedAsyncMethod()
    {
        var child = TestLibFunctions.MakeInheritedForwardChild(0, 2);
        using (child as IDisposable)
        {
#pragma warning disable SB0003 // the refusal is what this checks
            try
            {
                await child.DelayedAsync(3);
                throw new AssertionException("DelayedAsync on a Swift value must refuse");
            }
            catch (NotSupportedException e)
            {
                AssertFalse(e.Message.Contains("dispatch via parent protocol proxy"), "the base proxy's refusal, not the inherited stub: " + e.Message);
            }
#pragma warning restore SB0003
        }

        var impl = new ManagedChild { Counter = 4 };
        using var proxy = new InheritedForwardChildProxy(impl);
        IInheritedForwardChild wrapped = proxy;
#pragma warning disable SB0003 // a C# implementation answers
        AssertEqual(34, await WithTimeout(wrapped.DelayedAsync(3), DefaultAsyncTimeout), "async member of a C# implementation");
#pragma warning restore SB0003
        wrapped.Bump(1);
        wrapped.Counter += 2;
        AssertEqual(7, impl.Counter, "mutations reach the C# implementation");
        AssertEqual(15, wrapped.GetBaseValue(), "a method of a C# implementation");
        AssertEqual("m-managed-7", wrapped.Describe("m"), "a string method of a C# implementation");
    }

    private sealed class ManagedChild : IInheritedForwardChild
    {
        public int Counter { get; set; }
        public int FixedCount => 6;
        public int GetBaseValue() => Counter * 2 + 1;
        public string Describe(string prefix) => $"{prefix}-managed-{Counter}";
        public void Bump(int amount) => Counter += amount;
        public int _checked(int value) => value + Counter;
        public Task<int> DelayedAsync(int value, CancellationToken cancellationToken = default) => Task.FromResult(value * 10 + Counter);
        public int GetChildValue() => Counter + 1000;
    }
}
