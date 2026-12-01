// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Tests for optional existential property patterns.
/// Exercises ExistentialHandler optional existential getter/setter paths
/// and factory functions returning classes with optional protocol properties.
///
/// Pattern: classes with `var prop: (any Protocol)?` stored properties.
/// </summary>
public class OptionalExistentialPropertyTests : TestBase
{
    public OptionalExistentialPropertyTests(TestResults results) : base(results) { }

    public void TestPrimaryGetterRenderRoundTrip()
    {
        using var holder = TestLibFunctions.MakeRenderableHolder("round-trip");
        AssertEqual("SimpleRenderable(round-trip)", holder.GetPrimaryDescription(),
            "EC1 factory: Swift description of the present value");
        var primary = holder.Primary;
        using var primaryOwner = primary as IDisposable;
        AssertNotNull(primary, "EC1 factory: Primary getter returns an existential");
        AssertEqual("SimpleRenderable(round-trip)", primary!.Render(), "EC1 factory: Primary.Render() via proxy");
    }

    public void TestPrimaryGetterReturnsNullForEmpty()
    {
        using var holder = TestLibFunctions.MakeEmptyRenderableHolder();
        AssertEqual("none", holder.GetPrimaryDescription(), "EC1 empty factory: Swift description");
        AssertNull(holder.Primary, "EC1 empty factory: Primary getter");
    }

    public void TestSimpleRenderableRender()
    {
        using var renderable = new SimpleRenderable(name: "test");
        AssertEqual("SimpleRenderable(test)", renderable.Render(), "Direct SimpleRenderable.Render()");
    }

    public void TestPrimarySetterAssignRenderable()
    {
        using var holder = new RenderableHolder();
        AssertNull(holder.Primary, "EC1 default constructor: Primary getter");
        AssertEqual("none", holder.GetPrimaryDescription(), "EC1 default constructor: Swift description");

        using var renderable = new SimpleRenderable(name: "assigned");
        holder.Primary = renderable;
        AssertEqual("SimpleRenderable(assigned)", holder.GetPrimaryDescription(), "EC1 present setter: Swift description");
        {
            var readBack = holder.Primary;
            using var readBackOwner = readBack as IDisposable;
            AssertNotNull(readBack, "EC1 present setter: Primary getter");
            AssertEqual("SimpleRenderable(assigned)", readBack!.Render(), "EC1 present setter: getter witness call");
        }

        holder.Primary = null;
        AssertEqual("none", holder.GetPrimaryDescription(), "EC1 nil setter: Swift description after clearing");
        AssertNull(holder.Primary, "EC1 nil setter: Primary getter after clearing");
    }

    public void TestItemGetterReturnsNonNull()
    {
        using var holder = TestLibFunctions.MakeLabelableRenderableHolder("hello");
        AssertEqual("Render(hello)+Label(hello)", holder.GetItemDescription(),
            "EC2 factory: Swift description of both requirements");
        var item = holder.Item;
        using var itemOwner = item as IDisposable;
        AssertNotNull(item, "EC2 factory: Item getter returns the composition");
    }

    public void TestItemGetterReturnsNullForEmpty()
    {
        using var holder = TestLibFunctions.MakeEmptyLabelableRenderableHolder();
        AssertEqual("none", holder.GetItemDescription(), "EC2 empty factory: Swift description");
        AssertNull(holder.Item, "EC2 empty factory: Item getter");
    }

    public void TestLabelableRenderableRender()
    {
        using var renderable = new LabelableRenderable(name: "test");
        AssertEqual("Render(test)", renderable.Render(), "Direct LabelableRenderable.Render()");
        AssertEqual("Label(test)", renderable.GetLabel(), "Direct LabelableRenderable.GetLabel()");
    }

    public void TestItemSetterFromSwiftExistential()
    {
        using var target = new LabelableRenderableHolder();
        AssertEqual("none", target.GetItemDescription(), "EC2 default constructor: Swift description");
        {
            // Composition proxies acquire their container from Swift.
            using var source = TestLibFunctions.MakeLabelableRenderableHolder("transfer");
            var item = source.Item;
            using var itemOwner = item as IDisposable;
            AssertNotNull(item, "EC2 transfer: source Item getter");
            target.Item = item;
            AssertEqual("Render(transfer)+Label(transfer)", target.GetItemDescription(),
                "EC2 transfer: target dispatches both requirements");
        }

        target.Item = null;
        AssertEqual("none", target.GetItemDescription(), "EC2 nil setter: Swift description after clearing");
        AssertNull(target.Item, "EC2 nil setter: Item getter after clearing");
    }
}
