// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Collisions;

/// <summary>
/// Subscripts that differ only by argument labels project to one C# indexer signature. The unlabeled
/// subscript keeps the indexer; a labeled sibling is reached through <c>Get{Labels}</c> /
/// <c>Set{Labels}</c> methods. Each Swift subscript computes a different value, so the assertions show
/// which subscript each C# member reaches.
/// </summary>
public class LabeledSubscriptCollisionTests : TestBase
{
    public LabeledSubscriptCollisionTests(TestResults results) : base(results) { }

    public void TestLabeledSubscriptIsReachedThroughNamedAccessors()
    {
        using var store = new LabeledSubscriptStore();

        store["color"] = "blue";
        store.SetAttributes("color", 7);

        AssertEqual("blue", store["color"], "the indexer reads the unlabeled subscript");
        AssertEqual(7, (int)store.GetAttributes("color"), "GetAttributes reads the attributes: subscript");
        AssertEqual(0, (int)store.GetAttributes("missing"), "GetAttributes reaches the labeled getter for an absent key");
        AssertEqual(null, store["missing"], "the two subscripts keep separate storage");
    }

    public void TestLabeledMultiIndexSubscriptIsReachedThroughANamedGetter()
    {
        using var store = new LabeledSubscriptStore();

        AssertEqual(5, (int)store[2, 3], "the indexer reads the unlabeled (row, column) subscript");
        AssertEqual(23, (int)store.GetRowColumn(2, 3), "GetRowColumn reads the row:column: subscript");
    }

    public void TestUnlabeledSubscriptKeepsTheIndexerWhenDeclaredSecond()
    {
        using var value = new LabeledFirstSubscripts();

        AssertEqual(4, (int)value[4], "the indexer reads the unlabeled subscript");
        AssertEqual(400, (int)value.GetScaled(4), "GetScaled reads the scaled: subscript");
    }
}
