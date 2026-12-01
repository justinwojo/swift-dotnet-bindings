// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Collections;

/// <summary>
/// Exercises dictionary constructor, lookup and property get/set crossings.
/// </summary>
public class DictionaryConstructorTests : TestBase
{
    public DictionaryConstructorTests(TestResults results) : base(results) { }

    public void TestHeaderMapConstruction()
    {
        var headers = new Dictionary<string, string>
        {
            { "Content-Type", "application/json" },
            { "Accept", "text/html" },
            { "X-Custom", "value" },
        };
        using var map = new HeaderMap(headers);
        AssertNotNull(map, "HeaderMap constructed from a populated dictionary");
        AssertEqual(3, map.GetCount(), "HeaderMap constructed with three headers");
        AssertEqual("application/json", map.Get("Content-Type"), "HeaderMap constructor stores Content-Type");
        AssertEqual("text/html", map.Get("Accept"), "HeaderMap constructor stores Accept");
        AssertEqual("value", map.Get("X-Custom"), "HeaderMap constructor stores X-Custom");
        AssertNull(map.Get("X-Missing"), "HeaderMap.Get returns null for the absent X-Missing key");
    }

    public void TestHeaderMapSetAndGet()
    {
        var headers = new Dictionary<string, string> { { "Content-Type", "text/plain" } };
        using var map = new HeaderMap(headers);
        AssertEqual(1, map.GetCount(), "HeaderMap constructed with one header");

        map.Set("X-New-Header", "new-value");
        AssertEqual("new-value", map.Get("X-New-Header"), "HeaderMap.Set stores the new header value");
        AssertEqual("text/plain", map.Get("Content-Type"), "HeaderMap.Set preserves the constructor's Content-Type");
    }

    public void TestHeaderMapEmptyDictionary()
    {
        using var map = new HeaderMap(new Dictionary<string, string>());
        AssertEqual(0, map.GetCount(), "Empty dictionary creates an empty HeaderMap");
    }

    public void TestPropertyBagCreation()
    {
        using var bag = new PropertyBag(new Dictionary<string, string> { { "color", "red" }, { "size", "large" } });
        AssertNotNull(bag, "PropertyBag constructed from a populated dictionary");
        AssertEqual(2, bag.GetCount(), "PropertyBag constructor stores two entries");

        var props = bag.Properties;
        AssertEqual(2, props.Count, "PropertyBag getter returns both constructor entries");
        AssertEqual("red", props["color"], "PropertyBag getter returns the constructor's color");
        AssertEqual("large", props["size"], "PropertyBag getter returns the constructor's size");
    }

    public void TestPropertyBagEmptyCreation()
    {
        using var bag = new PropertyBag();
        AssertNotNull(bag, "PropertyBag default constructor creates an instance");
        AssertEqual(0, bag.GetCount(), "PropertyBag default constructor initializes an empty dictionary");

        bag.Properties = new Dictionary<string, string> { { "a", "1" }, { "b", "2" }, { "c", "3" } };
        AssertEqual(3, bag.GetCount(), "PropertyBag setter writes three entries");
        var props = bag.Properties;
        AssertEqual("1", props["a"], "PropertyBag getter returns key a after assignment");
        AssertEqual("2", props["b"], "PropertyBag getter returns key b after assignment");
        AssertEqual("3", props["c"], "PropertyBag getter returns key c after assignment");
    }
}
