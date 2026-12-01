// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Tests for Scope (class with static singleton properties), TreeNode (self-referencing
/// class with optional parent), and Dog (class inheritance with base property access).
/// </summary>
public class ClassSingletonTests : TestBase
{
    public ClassSingletonTests(TestResults results) : base(results) { }

    #region Scope Singletons

    public void TestScopeTransientAccess()
    {
        using var transient = Scope.Transient;
        using var graph = Scope.Graph;
        using var container = Scope.Container;
        using var weak = Scope.Weak;
        AssertNotNull(transient, "Scope.Transient: result");
        AssertNotNull(graph, "Scope.Graph: result");
        AssertNotNull(container, "Scope.Container: result");
        AssertNotNull(weak, "Scope.Weak: result");
        AssertEqual("transient", transient.Name, "Scope.Transient: name");
        AssertEqual("graph", graph.Name, "Scope.Graph: name");
        AssertEqual("container", container.Name, "Scope.Container: name");
        AssertEqual("weak", weak.Name, "Scope.Weak: name");
        AssertEqual("Scope: transient", transient.GetDescribe(), "Scope.Transient: description");
    }

    public void TestScopeSingletonIdentity()
    {
        // Accessing the same static property twice should return the same Swift object
        using var first = Scope.Transient;
        using var second = Scope.Transient;
        var firstHandle = first.Payload.DangerousGetHandle();
        AssertTrue(firstHandle != IntPtr.Zero, "Scope.Transient: native object is live");
        AssertEqual(firstHandle, second.Payload.DangerousGetHandle(), "Scope.Transient: repeated access returns the same Swift object");
        AssertEqual(first.Name, second.Name, "Scope.Transient: stable name on repeated access");
    }

    #endregion

    #region TreeNode Optional Parent and Ancestry

    public void TestTreeNodeRootNode()
    {
        using var root = new TreeNode("root", null);
        AssertEqual("root", root.Label, "TreeNode root: label");
        AssertNull(root.Parent, "TreeNode root: nil parent");
        AssertEqual(0, root.GetDepth(), "TreeNode root: depth");
        AssertEqual("root", root.GetRootLabel(), "TreeNode root: root label is its own label");
    }

    public void TestTreeNodeChildNode()
    {
        using var root = new TreeNode("parent-node", null);
        using var child = new TreeNode("child-node", root);
        AssertEqual("child-node", child.Label, "TreeNode child: label");
        using var parent = child.Parent;
        AssertNotNull(parent, "TreeNode child: parent");
        AssertEqual(1, child.GetDepth(), "TreeNode child: depth");
        AssertEqual("parent-node", child.GetRootLabel(), "TreeNode child: root label is its parent's label");
    }

    public void TestTreeNodeDeepChain()
    {
        var root = new TreeNode("level0", null);
        var mid = new TreeNode("level1", root);
        var leaf = new TreeNode("level2", mid);

        AssertEqual(2, leaf.GetDepth(), "Leaf depth is 2");
        AssertEqual("level0", leaf.GetRootLabel(), "Leaf GetRootLabel returns root's label");
        TestLogger.Info($"TreeNode deep chain: Depth={leaf.GetDepth()}, RootLabel={leaf.GetRootLabel()}");
    }

    #endregion

    #region Dog Inherited and Declared Members

    public void TestDogNameProperty()
    {
        using var dog = new Dog("Rex", "Labrador");
        AssertEqual("Rex", dog.Name, "Dog.Name inherited from Animal");
        AssertEqual("Woof", dog.Sound, "Dog.Sound set by the base initializer");
        AssertEqual("Labrador", dog.Breed, "Dog.Breed declared on Dog");

        var description = dog.GetDescribe();
        AssertTrue(description.Contains("Rex"), "Dog.GetDescribe: name");
        AssertTrue(description.Contains("Labrador"), "Dog.GetDescribe: breed");
    }

    #endregion
}
