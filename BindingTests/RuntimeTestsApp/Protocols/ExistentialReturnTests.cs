// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using SwiftBindingsTestLib.SwiftInterop;
using Swift;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Tests for protocol existential RETURN types — methods, properties, and statics
/// that return `any Protocol`. Covers the R3 regression where the emitter generates
/// SwiftMarshal.MarshalFromSwift&lt;IProtocol&gt;() instead of wrapping in a proxy class.
/// </summary>
public class ExistentialReturnTests : TestBase
{
    public ExistentialReturnTests(TestResults results) : base(results) { }

    public void TestDefaultItemPropertyReturnsExistential()
    {
        using var factory = new ERTestFactory();
        var item = factory.DefaultItem;
        using var itemOwner = item as IDisposable;
        AssertNotNull(item, "DefaultItem projects the returned existential");
        AssertEqual("default", item.Label, "DefaultItem.Label through the witness");
        AssertEqual("Item: default", item.GetDescribe(), "DefaultItem.GetDescribe() through the witness");
    }

    public void TestCreateItemReturnsExistential()
    {
        using var factory = new ERTestFactory();
        var item = factory.CreateItem("hello");
        using var itemOwner = item as IDisposable;
        AssertNotNull(item, "CreateItem projects the returned existential");
        AssertEqual("hello", item.Label, "CreateItem embeds the label argument");
        AssertEqual("Item: hello", item.GetDescribe(), "CreateItem result dispatches GetDescribe()");
    }

    public void TestSharedReturnsExistential()
    {
        var item = ERTestFactory.GetShared();
        using var itemOwner = item as IDisposable;
        AssertNotNull(item, "GetShared projects the returned existential");
        AssertEqual("shared", item.Label, "GetShared result label");
    }

    public void TestERTestHolderHeldLabel()
    {
        using var factory = new ERTestFactory();
        var item = factory.CreateItem("roundtrip");
        using var itemOwner = item as IDisposable;
        using var holder = new ERTestHolder(item);
        AssertEqual("roundtrip", holder.HeldLabel, "ERTestHolder keeps the label passed through the existential constructor");
    }

    public void TestERTestFilterFactoryCustomReturnsExistential()
    {
        var item = ERTestFilterFactory.Custom(s => s.Length > 3);
        using var itemOwner = item as IDisposable;
        AssertNotNull(item, "Custom filter factory projects the returned existential");
        AssertEqual("custom", item.Label, "Custom filter factory result label");
    }
}
