// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Foundation;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Exercises the ObjC collection bridge for array, dictionary, set and nested URL containers.
/// </summary>
public class URLContainerBridgeTests : TestBase
{
    public URLContainerBridgeTests(TestResults results) : base(results) { }

    public void TestGetURLArray()
    {
        using var helper = new URLContainerTestHelper();
        var urls = helper.GetURLArray();
        AssertNotNull(urls, "GetURLArray returns a non-null collection");
        AssertEqual(2, urls!.Count, "GetURLArray preserves the element count");
        AssertEqual("https://example.com", urls[0]!.AbsoluteString, "GetURLArray preserves the first URL");
        AssertEqual("https://test.com", urls[1]!.AbsoluteString, "GetURLArray preserves the second URL");

        var empty = helper.GetEmptyURLArray();
        AssertNotNull(empty, "GetEmptyURLArray returns a non-null collection");
        AssertEqual(0, empty!.Count, "GetEmptyURLArray returns zero elements");
    }

    public void TestDescribeURLOverloads()
    {
        using var helper = new URLContainerTestHelper();
        // The additive string overload and the NSUrl primary both reach the Swift entry point.
        AssertEqual("https://example.com", helper.DescribeURL("https://example.com"),
            "DescribeURL string overload preserves the absolute URL");

        var url = NSUrl.FromString("https://primary.example.com")!;
        AssertEqual("https://primary.example.com", helper.DescribeURL(url),
            "DescribeURL NSUrl primary overload preserves the absolute URL");
    }

    public void TestAcceptURLArray()
    {
        using var helper = new URLContainerTestHelper();
        var urls = new[]
        {
            NSUrl.FromString("https://one.com")!,
            NSUrl.FromString("https://two.com")!,
            NSUrl.FromString("https://three.com")!
        };
        AssertEqual(3, helper.AcceptURLArray(urls), "AcceptURLArray receives three managed-built elements");
        AssertEqual(0, helper.AcceptEmptyURLArray(Array.Empty<NSUrl>()), "AcceptEmptyURLArray receives zero elements");
    }

    public void TestGetURLDictionary()
    {
        using var helper = new URLContainerTestHelper();
        var dict = helper.GetURLDictionary();
        AssertNotNull(dict, "GetURLDictionary returns a non-null collection");
        AssertEqual(2, dict!.Count, "GetURLDictionary returns two entries");
        AssertTrue(dict.ContainsKey("home"), "GetURLDictionary preserves the home key");
        AssertTrue(dict.ContainsKey("api"), "GetURLDictionary preserves the api key");
        AssertEqual("https://example.com", dict["home"]!.AbsoluteString, "GetURLDictionary preserves the home URL");
        AssertEqual("https://api.example.com", dict["api"]!.AbsoluteString, "GetURLDictionary preserves the api URL");

        // Regression #20: NSDictionary stores the Int keys as NSNumber. The generated
        // projection must unbox via NIntValue instead of trying to cast NSObject to nint.
        var bySample = helper.GetURLsBySample();
        AssertNotNull(bySample, "GetURLsBySample returns a non-null collection");
        AssertEqual(2, bySample!.Count, "GetURLsBySample returns two entries");
        AssertTrue(bySample.ContainsKey(10), "GetURLsBySample preserves the NSNumber key 10");
        AssertTrue(bySample.ContainsKey(42), "GetURLsBySample preserves the NSNumber key 42");
        AssertEqual("https://sample-10.example.com", bySample[10]!.AbsoluteString, "GetURLsBySample preserves the URL for key 10");
        AssertEqual("https://sample-42.example.com", bySample[42]!.AbsoluteString, "GetURLsBySample preserves the URL for key 42");
    }

    public void TestURLSetBridging()
    {
        using var helper = new URLContainerTestHelper();
        var set = helper.GetURLSet();
        AssertNotNull(set, "GetURLSet returns a non-null set");
        AssertEqual(2, set!.Count, "GetURLSet returns two URLs");

        // Regression Bundle-04 #9: the parameter projects as IReadOnlySet<NSUrl>.
        IReadOnlySet<NSUrl> input = new HashSet<NSUrl>
        {
            NSUrl.FromString("https://one.com")!,
            NSUrl.FromString("https://two.com")!
        };
        AssertEqual(2, helper.AcceptURLSet(input), "AcceptURLSet receives two managed-built URLs");
    }

    public void TestNestedURLArrayBridging()
    {
        using var helper = new URLContainerTestHelper();
        var input = new IEnumerable<NSUrl>[]
        {
            new[] { NSUrl.FromString("https://a.com")! },
            new[] { NSUrl.FromString("https://b.com")!, NSUrl.FromString("https://c.com")! }
        };
        AssertEqual(3, helper.AcceptNestedURLArray(input), "AcceptNestedURLArray receives all three managed-built URLs");

        var nested = helper.GetNestedURLArray();
        AssertNotNull(nested, "GetNestedURLArray returns a non-null outer array");
        AssertEqual(2, nested!.Count, "GetNestedURLArray returns two inner arrays");
        AssertEqual(1, nested[0]!.Count, "GetNestedURLArray returns one URL in the first inner array");
        AssertEqual(2, nested[1]!.Count, "GetNestedURLArray returns two URLs in the second inner array");
        AssertEqual("https://a.com", nested[0][0]!.AbsoluteString, "GetNestedURLArray preserves URL a.com");
        AssertEqual("https://b.com", nested[1][0]!.AbsoluteString, "GetNestedURLArray preserves URL b.com");
        AssertEqual("https://c.com", nested[1][1]!.AbsoluteString, "GetNestedURLArray preserves URL c.com");
    }
}
