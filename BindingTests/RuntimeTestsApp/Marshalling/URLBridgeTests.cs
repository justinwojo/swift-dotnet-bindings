// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Foundation;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Exercises bridging Swift URL values as ObjC pointers through methods and properties.
/// </summary>
public class URLBridgeTests : TestBase
{
    public URLBridgeTests(TestResults results) : base(results) { }

    public void TestScalarURLMethods()
    {
        const string original = "https://example.com/path";
        const string updated = "https://changed.com";
        using var helper = new URLTestHelper(NSUrl.FromString(original)!);
        AssertNotNull(helper, "URLTestHelper constructed with a scalar URL");

        var result = helper.GetURL();
        AssertNotNull(result, "GetURL after construction returns a URL");
        AssertEqual(original, result!.AbsoluteString, "GetURL after construction preserves the path");

        helper.SetURL(NSUrl.FromString(updated)!);
        AssertEqual(updated, helper.GetURL()!.AbsoluteString, "GetURL after SetURL returns the updated URL");
    }

    public void TestOptionalURLMethods()
    {
        const string original = "https://example.com/optional";
        const string updated = "https://updated.com";
        using var helper = new URLTestHelper(NSUrl.FromString(original)!);

        var result = helper.GetOptionalURL();
        AssertNotNull(result, "GetOptionalURL for a stored URL returns Some");
        AssertEqual(original, result!.AbsoluteString, "GetOptionalURL Some preserves the path");

        AssertFalse(helper.AcceptOptionalURL(null), "AcceptOptionalURL None returns false");
        AssertEqual(original, helper.GetURL()!.AbsoluteString, "AcceptOptionalURL None preserves the original URL");

        AssertTrue(helper.AcceptOptionalURL(NSUrl.FromString(updated)!), "AcceptOptionalURL Some returns true");
        AssertEqual(updated, helper.GetURL()!.AbsoluteString, "AcceptOptionalURL Some updates the stored URL");
    }

    public void TestURLPropertyRoundTrip()
    {
        const string original = "https://example.com/prop";
        const string updated = "https://setter.com";
        using var helper = new URLTestHelper(NSUrl.FromString(original)!);

        var result = helper.Url;
        AssertNotNull(result, "Url getter before assignment returns a URL");
        AssertEqual(original, result!.AbsoluteString, "Url getter before assignment preserves the path");

        helper.Url = NSUrl.FromString(updated)!;
        AssertEqual(updated, helper.Url!.AbsoluteString, "Url setter updates the stored URL");
    }

    public void TestOptionalURLPropertyGetter()
    {
        var url = NSUrl.FromString("https://example.com/optprop")!;
        using var helper = new URLTestHelper(url);
        var result = helper.OptionalURL;
        AssertNotNull(result, "Optional URL property returns non-null");
        AssertEqual("https://example.com/optprop", result!.AbsoluteString, "Optional URL property preserves URL");
    }

    public void TestMutableOptionalURLRoundTrip()
    {
        // Regression 68926ecd: the @_cdecl setter reconstructs the Swift URL from a
        // nullable borrowed ObjC pointer using takeUnretainedValue().
        var url = NSUrl.FromString("https://example.com")!;
        const string optional = "https://optional.com";
        using (var withValue = new URLTestHelper(url, NSUrl.FromString(optional)!))
        {
            var initial = withValue.MutableOptionalURL;
            AssertNotNull(initial, "MutableOptionalURL begins at Some when constructed with a URL");
            AssertEqual(optional, initial!.AbsoluteString, "MutableOptionalURL initially preserves the constructor URL");

            withValue.MutableOptionalURL = null;
            AssertNull(withValue.MutableOptionalURL, "MutableOptionalURL clears a URL supplied to the constructor");
        }

        using var withoutValue = new URLTestHelper(url, null);
        AssertNull(withoutValue.MutableOptionalURL, "MutableOptionalURL begins at None when constructed with null");

        const string first = "https://first.com";
        withoutValue.MutableOptionalURL = NSUrl.FromString(first)!;
        var firstResult = withoutValue.MutableOptionalURL;
        AssertNotNull(firstResult, "MutableOptionalURL becomes Some on the first assignment");
        AssertEqual(first, firstResult!.AbsoluteString, "MutableOptionalURL preserves the first assignment");

        const string second = "https://second.com";
        withoutValue.MutableOptionalURL = NSUrl.FromString(second)!;
        AssertEqual(second, withoutValue.MutableOptionalURL!.AbsoluteString, "MutableOptionalURL preserves the replacement URL");

        withoutValue.MutableOptionalURL = null;
        AssertNull(withoutValue.MutableOptionalURL, "MutableOptionalURL clears a URL supplied to the setter");
    }
}
