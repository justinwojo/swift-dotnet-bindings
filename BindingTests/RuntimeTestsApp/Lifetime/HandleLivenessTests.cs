// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Foundation;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Lifetime;

/// <summary>
/// Objects whose bare pointer crosses into Swift while nothing else in .NET holds them: an argument
/// passed inline, and the result a C# closure hands back. Each is read after a collection has had
/// the chance to run the object's finalizer, and every Swift object C# made is accounted for after
/// its last owner lets go, so a reference the call took too few or too many of shows up as a wrong
/// value, a crash, or a node that outlives its owners.
/// </summary>
public class HandleLivenessTests : TestBase
{
    public HandleLivenessTests(TestResults results) : base(results) { }

    static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>
    /// One collection for a collector running beside a worker, then a pause: a collector that never
    /// pauses holds every managed thread at its safe point, and an interpreted worker barely runs.
    /// </summary>
    static void CollectAndYield()
    {
        Collect();
        Thread.Sleep(2);
    }

    static string Names(int count, Func<int, string>? name = null)
        => string.Join(",", Enumerable.Range(0, count).Select(i => name?.Invoke(i) ?? $"n{i}"));

    // ── Arguments passed inline ───────────────────────────────────────────────────────────

    public void TestSwiftReadsAnInlineArgumentAfterACollection()
    {
        AssertEqual("y", TestLibFunctions.LivenessDescribeObjectAfter(new NSString("y"), Collect), "an Objective-C object read after a collection");
        AssertEqual("z", TestLibFunctions.LivenessNodeNameAfter(new LivenessNode("z"), Collect), "a Swift object read after a collection");
    }

    /// <summary>
    /// Arguments of every kind are created inline on a worker while a collector runs beside it: each
    /// value Swift reads is the one C# passed.
    /// </summary>
    public void TestInlineArgumentsSurviveACollectorRunningBeside()
    {
        using var stop = new CancellationTokenSource();
        var collector = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
                CollectAndYield();
        });
        try
        {
            var worker = Task.Run(() =>
            {
                for (int i = 0; i < 40; i++)
                {
                    using (new NSAutoreleasePool())
                    {
                        var name = $"v{i}";
                        string[] read =
                        {
                            TestLibFunctions.LivenessDescribeObject(new NSString(name)),
                            TestLibFunctions.LivenessDescribeOptionalObject(new NSString(name)),
                            TestLibFunctions.LivenessNodeName(new LivenessNode(name)),
                            TestLibFunctions.LivenessOptionalNodeName(new LivenessNode(name)),
                            TestLibFunctions.LivenessURLName(new NSUrl($"https://example.com/{name}")),
                        };
                        foreach (var value in read)
                            if (value != name)
                                return $"iteration {i}: read {value}";
                        using var reader = new LivenessReader(new LivenessNode(name));
                        if (reader.First != name)
                            return $"iteration {i}: initializer read {reader.First}";
                        var both = reader.Read(new LivenessNode(name), new NSString(name));
                        if (both != $"{name}|{name}")
                            return $"iteration {i}: method read {both}";
                        var indexed = reader[new LivenessNode(name)];
                        if (indexed != name)
                            return $"iteration {i}: subscript read {indexed}";
                    }
                }
                return "ok";
            });
            AssertEqual("ok", worker.GetAwaiter().GetResult(), "every argument Swift read is the one C# passed");
        }
        finally
        {
            stop.Cancel();
            collector.GetAwaiter().GetResult();
        }
    }

    // ── Results a C# closure hands back ───────────────────────────────────────────────────
    //
    // The nodes a closure returns that C# does not keep are released by their wrappers'
    // finalizers, so these tests count them the way the leak probes count tracked objects: each
    // starts only once every node an earlier test made has been drained, the nodes are made on a
    // thread that has exited before they are counted, and the count is drained with the
    // tracker's conservative-root eviction before it is compared. Under Mono's conservative scan
    // a stale word on the test thread or in a parked pool worker can otherwise pin one dead
    // wrapper past a plain collection, and the node it owns would be counted against this test
    // or, once released, against the next one.

    static int LiveNodes() => LivenessNode.Live;

    /// <summary>
    /// Drains the nodes earlier tests made and requires none left, so a node released late can
    /// neither fail this test's count nor cancel out a node this test leaks.
    /// </summary>
    static void AssertNoEarlierNodes()
    {
        var left = LifetimeTracker.DrainCounter(LiveNodes);
        if (left != 0)
            throw new AssertionException($"{left} node(s) an earlier test made are still alive; that test leaked them");
    }

    /// <summary>
    /// Swift keeps every node a C# closure returns, though a collection runs after each and C# kept
    /// none of them; once Swift is done, no node is left behind.
    /// </summary>
    public void TestSwiftKeepsTheNodesAClosureReturns()
    {
        const int count = 20;
        AssertNoEarlierNodes();
        var (kept, escaping) = LifetimeTracker.RunIsolated(() =>
        {
            using var first = new LivenessNode("r");
            using var reader = new LivenessReader(first);
            return (reader.MakeNodes(count, name => new LivenessNode(name), Collect),
                reader.MakeEscapingNodes(count, name => new LivenessNode(name), Collect));
        });
        AssertEqual(Names(count), kept, "every node Swift kept");
        AssertEqual(Names(count), escaping, "every node an escaping closure returned");
        LifetimeTracker.AssertCounterDrainsTo(LiveNodes, 0, "no node outlives its last owner");
    }

    /// <summary>
    /// The nodes C# keeps and disposes after Swift is done are released exactly once each: the
    /// reference the closure handed Swift is Swift's own.
    /// </summary>
    public void TestNodesAClosureReturnsAreReleasedOnce()
    {
        const int count = 20;
        foreach (var escaping in new[] { false, true })
        {
            AssertNoEarlierNodes();
            var made = new List<LivenessNode>();
            using (var first = new LivenessNode("r"))
            using (var reader = new LivenessReader(first))
            {
                Func<string, LivenessNode> make = name =>
                {
                    var node = new LivenessNode(name);
                    made.Add(node);
                    return node;
                };
                var names = escaping ? reader.MakeEscapingNodes(count, make, Collect) : reader.MakeNodes(count, make, Collect);
                AssertEqual(Names(count), names, $"every node Swift kept (escaping: {escaping})");
            }
            AssertEqual(count, LivenessNode.Live, $"C# still holds every node it made (escaping: {escaping})");
            foreach (var node in made)
                node.Dispose();
            AssertEqual(0, LivenessNode.Live, $"disposing C#'s wrappers releases the last reference (escaping: {escaping})");
        }
    }

    /// <summary>The closures' results are read on a worker while a collector runs beside it.</summary>
    public void TestClosureResultsSurviveACollectorRunningBeside()
    {
        AssertNoEarlierNodes();
        // The isolated thread is the worker, so every node is made on a thread that has exited
        // before the count is drained.
        var result = LifetimeTracker.RunIsolated(() =>
        {
            using var stop = new CancellationTokenSource();
            var collector = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                    CollectAndYield();
            });
            try
            {
                using var first = new LivenessNode("r");
                using var reader = new LivenessReader(first);
                for (int i = 0; i < 20; i++)
                {
                    using (new NSAutoreleasePool())
                    {
                        var nodes = reader.MakeNodes(4, name => new LivenessNode(name), () => { });
                        if (nodes != Names(4))
                            return $"iteration {i}: nodes {nodes}";
                        var escaping = reader.MakeEscapingNodes(4, name => new LivenessNode(name), () => { });
                        if (escaping != Names(4))
                            return $"iteration {i}: escaping nodes {escaping}";
                    }
                }
                return "ok";
            }
            finally
            {
                stop.Cancel();
                collector.GetAwaiter().GetResult();
            }
        });
        AssertEqual("ok", result, "every result Swift kept is the one C# returned");
        LifetimeTracker.AssertCounterDrainsTo(LiveNodes, 0, "no node outlives its last owner");
    }
}
