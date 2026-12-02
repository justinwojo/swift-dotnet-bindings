// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using SwiftTaskStatus = SwiftBindingsTestLib.TaskStatus;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Protocol interface projection tests — verifies that generated C# types
/// implement the correct protocol interfaces and that method/property dispatch
/// works through interface casts to concrete types.
/// </summary>
public class BasicProtocolDispatchTests : TestBase
{
    public BasicProtocolDispatchTests(TestResults results) : base(results) { }

    public void TestSimpleItemConformance()
    {
        using var item = new SimpleItem(id: "s1", label: "Widget");
        AssertTrue(item is IDescribable, "SimpleItem conforms to IDescribable");
        AssertTrue(item is ITestIdentifiable, "SimpleItem conforms to ITestIdentifiable");

        var describable = (IDescribable)item;
        var description = describable.GetDescribe();
        AssertTrue(description.Contains("s1"), "SimpleItem.GetDescribe includes the id");
        AssertTrue(description.Contains("Widget"), "SimpleItem.GetDescribe includes the label");
        AssertTrue(describable.Description.ToString().Contains("s1"), "SimpleItem.Description includes the id");
        AssertEqual("s1", ((ITestIdentifiable)item).Id.ToString(), "SimpleItem.Id through ITestIdentifiable");
    }

    public void TestMutableItemConformance()
    {
        using var item = new MutableItem(value: 42);
        AssertTrue(item is IHasValue, "MutableItem conforms to IHasValue");

        var value = (IHasValue)item;
        AssertEqual(42, value.Value, "MutableItem initial IHasValue.Value");
        AssertEqual(42, value.GetValue(), "MutableItem initial IHasValue.GetValue()");
        value.Value = 99;
        AssertEqual(99, value.Value, "MutableItem IHasValue.Value after property set");
        value.SetValue(55);
        AssertEqual(55, value.GetValue(), "MutableItem IHasValue.GetValue() after SetValue(55)");
    }

    public void TestDisplayItemConformance()
    {
        using var item = new DisplayItem(text: "Hello");
        AssertTrue(item is IDisplayable, "DisplayItem conforms to IDisplayable");
        AssertTrue(item is IDescribable, "DisplayItem conforms to inherited IDescribable");
        // Swift's Displayable inherits Describable, and this receiver exercises both interface methods.
        AssertEqual("Display: Hello", ((IDisplayable)item).GetDisplay(), "DisplayItem.GetDisplay through IDisplayable");
        AssertEqual("Describe: Hello", ((IDescribable)item).GetDescribe(), "DisplayItem.GetDescribe through IDescribable");
    }

    public void TestMultiConformingValueConformance()
    {
        AssertTrue(typeof(IAddable).IsAssignableFrom(typeof(MultiConformingValue)),
            "MultiConformingValue implements IAddable");
        AssertTrue(typeof(ISubtractable).IsAssignableFrom(typeof(MultiConformingValue)),
            "MultiConformingValue implements ISubtractable");
        AssertTrue(typeof(IMultipliable).IsAssignableFrom(typeof(MultiConformingValue)),
            "MultiConformingValue implements IMultipliable");
        AssertTrue(typeof(IDividable).IsAssignableFrom(typeof(MultiConformingValue)),
            "MultiConformingValue implements IDividable");

        using var value = new MultiConformingValue(value: 20);
        AssertEqual(25, ((IAddable)value).Add(5), "MultiConformingValue IAddable.Add(5)");
        AssertEqual(15, ((ISubtractable)value).Subtract(5), "MultiConformingValue ISubtractable.Subtract(5)");
        AssertEqual(60, ((IMultipliable)value).Multiply(3), "MultiConformingValue IMultipliable.Multiply(3)");
        AssertEqual(5, ((IDividable)value).Divide(4), "MultiConformingValue IDividable.Divide(4)");
    }

    public void TestPersonConformance()
    {
        using var person = new Person(name: "Charlie", age: 40);
        AssertTrue(person is INameable, "Person conforms to INameable");
        AssertTrue(person is IAgeable, "Person conforms to IAgeable");

        AssertEqual("Charlie", ((INameable)person).Name.ToString(), "Person.Name through INameable");
        AssertEqual(40, ((IAgeable)person).Age, "Person.Age through IAgeable");
    }

    public void TestEchoProcessorProcessThroughInterface()
    {
        using var processor = new EchoProcessor(prefix: "Echo");
        var iface = (IStringProcessor)processor;
        AssertEqual("Echo: test", iface.Process(input: "test"), "EchoProcessor.Process through IStringProcessor");
        AssertEqual("Echo: ready", iface.GetOutput(), "EchoProcessor.GetOutput through IStringProcessor");
    }

#pragma warning disable SB0003 // a concrete conformer: the interface call reaches its own implementation; SB0003 concerns Swift-vended values
    public void TestStatusHandlerGetCurrentStatus()
    {
        using var handler = new SimpleStatusHandler(initialStatus: SwiftTaskStatus.Pending);
        var iface = (IStatusHandler)handler;
        AssertEqual(SwiftTaskStatus.Pending, iface.GetCurrentStatus(), "SimpleStatusHandler initial Pending status");
        AssertEqual(SwiftTaskStatus.Running, iface.TransitionStatus(from: SwiftTaskStatus.Pending),
            "SimpleStatusHandler transition from Pending to Running");
        iface.HandleStatus(SwiftTaskStatus.Running);
        AssertEqual(SwiftTaskStatus.Running, iface.GetCurrentStatus(), "SimpleStatusHandler after HandleStatus(Running)");
        AssertTrue((int)SwiftTaskStatus.Running != (int)SwiftTaskStatus.Pending, "TaskStatus Running and Pending raw values differ");
    }

#pragma warning disable SB0001 // the direct Swift-convention import is the shape under test
    /// <summary>
    /// A frozen simple enum returned across the direct Swift-convention import: Swift returns its
    /// one-byte tag, so a binding that reads a wider integer reads bits Swift never set.
    /// </summary>
    public void TestStatusEnumReturnedFromDirectImport()
    {
        using var seed = new SimpleStatusHandler(initialStatus: SwiftTaskStatus.Pending);
        var handler = seed;
        AssertEqual(SwiftTaskStatus.Running, TestLibFunctions.AdvanceStatus(ref handler), "Pending advances to Running");
        AssertEqual(SwiftTaskStatus.Running, handler.GetCurrentStatus(), "The inout handler comes back holding Running");
        var advanced = handler;
        AssertEqual(SwiftTaskStatus.Completed, TestLibFunctions.AdvanceStatus(ref handler), "Running advances to Completed");
        AssertEqual(SwiftTaskStatus.Completed, handler.GetCurrentStatus(), "The inout handler comes back holding Completed");
        advanced.Dispose();
        handler.Dispose();
    }
#pragma warning restore SB0001

    public void TestPriorityHandlerGetPriority()
    {
        using var handler = new SimplePriorityHandler(initialPriority: TaskPriority.High);
        var iface = (IPriorityHandler)handler;
        using (var initial = iface.GetPriority())
            AssertEqual(TaskPriority.CaseTag.High, initial.Tag, "SimplePriorityHandler initial High priority");
        AssertTrue(iface.IsHigherPriority(other: TaskPriority.Low), "SimplePriorityHandler High > Low");
        AssertFalse(iface.IsHigherPriority(other: TaskPriority.Critical), "SimplePriorityHandler High < Critical");
        iface.SetPriority(TaskPriority.Critical);
        using (var updated = iface.GetPriority())
            AssertEqual(TaskPriority.CaseTag.Critical, updated.Tag, "SimplePriorityHandler after SetPriority(Critical)");
    }

    public void TestPrioritizedPropertyGetThroughInterface()
    {
        var item = new PrioritizedItem(priority: TaskPriority.Medium);
        var iface = (IPrioritized)item;
        AssertEqual(TaskPriority.CaseTag.Medium, iface.Priority.Tag, "IPrioritized.Priority");
    }

    public void TestMutablePrioritizedPropertySetThroughInterface()
    {
        var item = new MutablePrioritizedItem(priority: TaskPriority.Low);
        var iface = (IMutablePrioritized)item;
        AssertEqual(TaskPriority.CaseTag.Low, iface.Priority.Tag, "Initial priority Low");
        iface.Priority = TaskPriority.High;
        AssertEqual(TaskPriority.CaseTag.High, iface.Priority.Tag, "After set to High");
    }
#pragma warning restore SB0003

    public void TestNamedPropertyGetThroughInterface()
    {
        var item = new NamedItem(name: "TestItem");
        var iface = (INamed)item;
        var name = iface.Name.ToString();
        AssertEqual("TestItem", name, "INamed.Name");
        TestLogger.Info($"INamed.Name = \"{name}\"");
    }

    public void TestMutableNamedPropertySetThroughInterface()
    {
        var item = new MutableNamedItem(name: "Original");
        var iface = (IMutableNamed)item;
        var origName = iface.Name.ToString();
        AssertEqual("Original", origName, "Initial name");
        iface.Name = new Swift.SwiftString("Updated");
        var newName = iface.Name.ToString();
        AssertEqual("Updated", newName, "After name set");
        TestLogger.Info($"IMutableNamed.Name: \"{origName}\" -> \"{newName}\"");
    }
}
