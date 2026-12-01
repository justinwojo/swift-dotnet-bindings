// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.ObjCInterop;

/// <summary>
/// Tests for NSObject subclasses, @objc attributes, and @objc enums.
/// Exercises Objective-C interop emission patterns.
/// </summary>
public class ObjCInteropTests : TestBase
{
    public ObjCInteropTests(TestResults results) : base(results) { }

    #region SimpleNSObject

    public void TestSimpleNSObjectCreation()
    {
        using var obj = TestLibFunctions.CreateSimpleNSObject("test-label");
        AssertEqual("test-label", obj.Label.ToString(), "CreateSimpleNSObject: label getter");
        AssertTrue(obj.GetDescribe().Contains("test-label"), "SimpleNSObject.GetDescribe: observes the label");
    }

    #endregion

    #region LabeledItem (NSObject with Properties)

    public void TestLabeledItemCreation()
    {
        using var item = new LabeledItem("Widget", 5);
        AssertEqual("Widget", item.Name.ToString(), "LabeledItem(Widget, 5): name");
        AssertEqual(5, item.Tag, "LabeledItem(Widget, 5): tag");
        var display = item.DisplayName.ToString();
        AssertTrue(display.Contains("Widget"), "LabeledItem(Widget, 5): display name includes name");
        AssertTrue(display.Contains("5"), "LabeledItem(Widget, 5): display name includes tag");
    }

    public void TestLabeledItemStaticFactory()
    {
        using var item = LabeledItem.Create("Factory", 7);
        AssertEqual("Factory", item.Name.ToString(), "Static factory creates item");
        AssertEqual(7, item.Tag, "Static factory sets tag");
    }

    #endregion

    #region SpecialItem (NSObject Subclass Inheritance)

    public void TestSpecialItemCreation()
    {
        using var item = new SpecialItem("Special", 1, 10);
        AssertEqual("Special", item.Name.ToString(), "SpecialItem: inherited name");
        AssertEqual(1, item.Tag, "SpecialItem: inherited tag");
        AssertEqual(10, item.Priority, "SpecialItem: own priority");
        var display = item.DisplayName.ToString();
        AssertTrue(display.Contains("Special"), "SpecialItem.DisplayName override: name");
        AssertTrue(display.Contains("P10"), "SpecialItem.DisplayName override: priority");
    }

    #endregion

    #region ObjCAnnotated

    public void TestObjCAnnotatedCreation()
    {
        using var annotated = TestLibFunctions.CreateObjCAnnotated("Test");
        AssertEqual("Test", annotated.Title.ToString(), "CreateObjCAnnotated(Test): title");
        AssertTrue(annotated.GetObjcMethod().Contains("Test"), "ObjCAnnotated.GetObjcMethod: uses title");
        AssertEqual(4, annotated.GetSwiftOnlyMethod(), "ObjCAnnotated.GetSwiftOnlyMethod: title length");
    }

    #endregion

    #region FullyObjCExposed

    public void TestFullyObjCExposedCreation()
    {
        using var exposed = new FullyObjCExposed("test-id", 42);
        AssertEqual("test-id", exposed.Identifier.ToString(), "FullyObjCExposed: identifier");
        AssertEqual(42, exposed.Value, "FullyObjCExposed: value");
        var summary = exposed.GetSummary();
        AssertTrue(summary.Contains("test-id"), "FullyObjCExposed.GetSummary: includes identifier");
        AssertTrue(summary.Contains("42"), "FullyObjCExposed.GetSummary: includes value");
        AssertEqual(84, exposed.GetDoubleValue(), "FullyObjCExposed.GetDoubleValue: twice stored value");
    }

    public void TestFullyObjCExposedDefaultItem()
    {
        using var item = FullyObjCExposed.GetDefaultItem();
        AssertEqual("default", item.Identifier.ToString(), "Default item has default identifier");
        AssertEqual(0, item.Value, "Default item has zero value");
    }

    #endregion

    #region ObjCPriority Enum

    public void TestObjCPriorityValues()
    {
        AssertEqual(0, (int)ObjCPriority.Low, "Low = 0");
        AssertEqual(1, (int)ObjCPriority.Medium, "Medium = 1");
        AssertEqual(2, (int)ObjCPriority.High, "High = 2");
        AssertEqual(3, (int)ObjCPriority.Critical, "Critical = 3");

        AssertEqual("Low", TestLibFunctions.PriorityLabel(ObjCPriority.Low), "Low label");
        AssertEqual("Critical", TestLibFunctions.PriorityLabel(ObjCPriority.Critical), "Critical label");
    }

    #endregion

    #region Selectors

    public void TestSelectorNames()
    {
        using var target = TestLibFunctions.CreateSelectorTarget();
        var action = target.GetActionSelector();
        var actionWithSender = target.GetActionWithSenderSelector();
        AssertEqual("handleAction", TestLibFunctions.SelectorName(action), "Action selector: Objective-C spelling");
        AssertEqual("handleActionWithSender:", TestLibFunctions.SelectorName(actionWithSender),
            "Action with sender selector: Objective-C spelling preserves the colon");

        AssertTrue(TestLibFunctions.ObjectRespondsTo(target, action), "SelectorTarget: responds to handleAction");
        var missing = new ObjCRuntime.Selector("nonExistentMethod").Handle;
        AssertFalse(TestLibFunctions.ObjectRespondsTo(target, missing), "SelectorTarget: rejects nonExistentMethod");
    }

    public void TestHandleActionWithSenderTakesPlainString()
    {
        // The sender parameter is a bare `Any`: a plain C# string has to be boxed into a container
        // of its own, since it implements none of the existential-convertible interfaces.
        using var target = TestLibFunctions.CreateSelectorTarget();
        target.HandleActionWithSender("x");
        AssertEqual("handleActionWithSender", target.LastAction, "the action ran in Swift");
    }

    #endregion

    #region Singleton patterns on @objc NSObject classes

    public void TestStoredSingletonOnObjCClass()
    {
        // `static let shared` on an @objcMembers NSObject subclass.
        using var instance = StoredSingleton.Shared;
        AssertNotNull(instance, "StoredSingleton.Shared is non-null");
        AssertEqual("stored", instance.Label.ToString(), "StoredSingleton.Shared: label");

        using var computed = ComputedSingleton.Shared;
        AssertNotNull(computed, "ComputedSingleton.Shared: result");
        AssertEqual("computed", computed.Label.ToString(), "ComputedSingleton.Shared: label");
    }

    public void TestPlainSwiftSingletonControl()
    {
        // Same shape on a plain Swift class — control case to isolate ObjC-specific bugs.
        using var instance = PlainSwiftSingleton.Shared;
        AssertNotNull(instance, "PlainSwiftSingleton.Shared is non-null");
        AssertEqual("plain", instance.Label.ToString(), "PlainSwiftSingleton label round-trips");
    }

    public void TestExplicitObjcSingletonStaticLet()
    {
        // First call triggers swift_once-driven init of a stored static let
        // on an `@objc public class` (per-member @objc, not @objcMembers).
        using var instance = ExplicitObjcSingleton.Shared;
        AssertNotNull(instance, "ExplicitObjcSingleton.Shared is non-null");

        // Sibling `@objc public static let` of a different type on the same class.
        var s = ExplicitObjcSingleton.ErrorDomain.ToString();
        AssertTrue(s.Contains("errordomain"), "errorDomain round-trips");
    }

    #endregion
}
